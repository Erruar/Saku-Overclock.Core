using System.Globalization;
using System.Text;

namespace Saku_Overclock.Core.Adaptive.Features.Undervolting;

public enum AdaptiveUndervoltPhase : byte
{
    /// <summary>
    ///     All cores of a silicon group step together (fast pass through the safe region)
    /// </summary>
    Group,

    /// <summary>
    ///     One core at a time, -1 per step
    /// </summary>
    Refine,

    /// <summary>
    ///     Every core reached its floor or the platform limit, only monitoring
    /// </summary>
    Converged,

    /// <summary>
    ///     Repeated unexplained instability: stock values, no stepping until the suspension ends
    /// </summary>
    Suspended
}

/// <summary>
///     Crash safe calibration journal. Written (flushed to disk) BEFORE every deeper step is applied, so after
///     a crash the next session knows exactly which level was under test.
///     Results are bound to the codename generation and the enabled core slots of the CPU
/// </summary>
public sealed class AdaptiveUndervoltJournal
{
    public const int FormatVersion = 1;
    private const int MaxEvents = 30;

    /// <summary>
    ///     Slot -1 is the all-core pseudo slot
    /// </summary>
    public sealed class SlotState
    {
        public int Slot { get; init; }
        public int Group { get; set; }

        /// <summary>
        ///     Last confirmed stable margin
        /// </summary>
        public int Stable { get; set; }

        /// <summary>
        ///     Shallowest margin that failed (never tested again), null if unknown
        /// </summary>
        public int? Floor { get; set; }

        /// <summary>
        ///     No deeper steps for this slot
        /// </summary>
        public bool Done { get; set; }

        public int Failures { get; set; }
    }

    /// <param name="Group">Group step (all slots of <paramref name="Target" /> group) or single slot step</param>
    /// <param name="Target">Group id or slot</param>
    /// <param name="Level">Margin under test</param>
    /// <param name="StartedUtc">Step start</param>
    public sealed record PendingStep(bool Group, int Target, int Level, DateTime StartedUtc);

    public string Generation { get; set; } = string.Empty;
    public string CodeName { get; set; } = string.Empty;
    public string CpuName { get; set; } = string.Empty;
    public string Mode { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
    public AdaptiveUndervoltPhase Phase { get; set; } = AdaptiveUndervoltPhase.Group;

    /// <summary>
    ///     Undervolt was active and the session was not closed cleanly yet
    /// </summary>
    public bool SessionOpen { get; set; }

    public int UnexplainedCrashes { get; set; }
    /// <summary>
    ///     WHEA processor errors seen while running confirmed stable values (monitoring)
    /// </summary>
    public int StableWhea { get; set; }
    public DateTime SuspendedUntilUtc { get; set; }
    public PendingStep? Pending { get; set; }
    public SortedDictionary<int, SlotState> Slots { get; } = new();
    public List<string> Events { get; } = new();

    public int TotalFailures => Slots.Values.Sum(s => s.Failures);

    public void AddEvent(string text)
    {
        Events.Add(string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}"));
        if (Events.Count > MaxEvents)
        {
            Events.RemoveRange(0, Events.Count - MaxEvents);
        }
    }

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Saku Overclock", "Settings", "AdaptiveUndervolt.journal");

    public static AdaptiveUndervoltJournal? Load(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var journal = new AdaptiveUndervoltJournal();
        try
        {
            if (Parse(journal, path) != FormatVersion)
            {
                return null; // Written by another version of the feature
            }
        }
        catch
        {
            return null; // A damaged journal means "no results", the calibration starts from stock
        }

        return journal;
    }

    private static int Parse(AdaptiveUndervoltJournal journal, string path)
    {
        var c = CultureInfo.InvariantCulture;
        var version = 0;
        foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
        {
            var separator = raw.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var key = raw[..separator];
            var value = raw[(separator + 1)..];
            switch (key)
            {
                case "version": version = int.Parse(value, c); break;
                case "generation": journal.Generation = value; break;
                case "codename": journal.CodeName = value; break;
                case "cpu": journal.CpuName = value; break;
                case "mode": journal.Mode = value; break;
                case "signature": journal.Signature = value; break;
                case "phase": journal.Phase = Enum.Parse<AdaptiveUndervoltPhase>(value); break;
                case "session": journal.SessionOpen = value == "open"; break;
                case "crashes": journal.UnexplainedCrashes = int.Parse(value, c); break;
                case "whea": journal.StableWhea = int.Parse(value, c); break;
                case "suspended": journal.SuspendedUntilUtc = new DateTime(long.Parse(value, c), DateTimeKind.Utc); break;
                case "pending":
                {
                    var p = value.Split(',');
                    journal.Pending = new PendingStep(p[0] == "G", int.Parse(p[1], c), int.Parse(p[2], c),
                        new DateTime(long.Parse(p[3], c), DateTimeKind.Utc));
                    break;
                }
                case "slot":
                {
                    var p = value.Split(',');
                    var slot = new SlotState
                    {
                        Slot = int.Parse(p[0], c),
                        Group = int.Parse(p[1], c),
                        Stable = int.Parse(p[2], c),
                        Floor = p[3] == "-" ? null : int.Parse(p[3], c),
                        Done = p[4] == "1",
                        Failures = int.Parse(p[5], c)
                    };
                    journal.Slots[slot.Slot] = slot;
                    break;
                }
                case "event": journal.Events.Add(value); break;
            }
        }

        return version;
    }

    /// <summary>
    ///     Results of the same generation with the same core layout are reusable, of a different CPU are not
    /// </summary>
    public bool Matches(AdaptiveUndervoltCapabilities caps) =>
        Signature == caps.Signature && Generation == caps.Generation.ToString();

    /// <summary>
    ///     Atomic and durable: temp file written through to disk, then replaces the journal
    /// </summary>
    public void Save(string path)
    {
        var c = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(1024);
        sb.Append("version=").Append(FormatVersion).Append('\n');
        sb.Append("generation=").Append(Generation).Append('\n');
        sb.Append("codename=").Append(CodeName).Append('\n');
        sb.Append("cpu=").Append(CpuName.Replace('\n', ' ')).Append('\n');
        sb.Append("mode=").Append(Mode).Append('\n');
        sb.Append("signature=").Append(Signature).Append('\n');
        sb.Append("phase=").Append(Phase).Append('\n');
        sb.Append("session=").Append(SessionOpen ? "open" : "closed").Append('\n');
        sb.Append("crashes=").Append(UnexplainedCrashes.ToString(c)).Append('\n');
        sb.Append("whea=").Append(StableWhea.ToString(c)).Append('\n');
        sb.Append("suspended=").Append(SuspendedUntilUtc.Ticks.ToString(c)).Append('\n');
        if (Pending is { } p)
        {
            sb.Append("pending=").Append(p.Group ? 'G' : 'S').Append(',')
                .Append(p.Target.ToString(c)).Append(',').Append(p.Level.ToString(c)).Append(',')
                .Append(p.StartedUtc.Ticks.ToString(c)).Append('\n');
        }

        foreach (var s in Slots.Values)
        {
            sb.Append("slot=").Append(s.Slot.ToString(c)).Append(',').Append(s.Group.ToString(c)).Append(',')
                .Append(s.Stable.ToString(c)).Append(',').Append(s.Floor?.ToString(c) ?? "-").Append(',')
                .Append(s.Done ? '1' : '0').Append(',').Append(s.Failures.ToString(c)).Append('\n');
        }

        foreach (var e in Events)
        {
            sb.Append("event=").Append(e.Replace('\n', ' ')).Append('\n');
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096,
                   FileOptions.WriteThrough))
        {
            stream.Write(bytes);
            stream.Flush(true);
        }

        File.Move(temp, path, true);
    }
}
