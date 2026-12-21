using System.Globalization;
using System.Text;

namespace Saku_Overclock.Core.Adaptive.Features.Power;

/// <summary>
///     Learned Smart TDP results (cooling model and sweet spot) kept between sessions. They are properties of the
///     hardware, not of a preset: one file for all presets, bound to the CPU and the chassis. A preset rewritten by the
///     app (template regeneration, an older copy saved by the UI) cannot lose them
/// </summary>
public sealed class AdaptivePowerStore
{
    public const int FormatVersion = 1;

    public string CpuName { get; set; } = string.Empty;
    public string Generation { get; set; } = string.Empty;
    public int Chassis { get; set; }
    public DateTime SavedUtc { get; set; }

    public AdaptiveThermalModel.State Thermal { get; set; }

    public double SweetSpot { get; set; } = double.NaN;
    public bool SweetSpotOpen { get; set; }

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Saku Overclock", "Settings", "AdaptivePower.state");

    /// <summary>
    ///     Results of another CPU or another device (CPU moved into another chassis) are not reused
    /// </summary>
    public bool Matches(AdaptivePowerPlatformInfo platform) =>
        CpuName == Normalize(platform.CpuName)
        && Generation == platform.Generation.ToString()
        && Chassis == platform.ChassisType;

    public static AdaptivePowerStore Create(AdaptivePowerPlatformInfo platform) => new()
    {
        CpuName = Normalize(platform.CpuName),
        Generation = platform.Generation.ToString(),
        Chassis = platform.ChassisType
    };

    public static AdaptivePowerStore? Load(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var store = new AdaptivePowerStore();
            return Parse(store, path) == FormatVersion ? store : null;
        }
        catch
        {
            return null; // A damaged file means "nothing learned", the feature learns again
        }
    }

    private static int Parse(AdaptivePowerStore store, string path)
    {
        var c = CultureInfo.InvariantCulture;
        var version = 0;
        var thermal = new AdaptiveThermalModel.State(double.NaN, double.NaN, double.NaN, 0, double.NaN, 0, 0, 0);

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
                case "cpu": store.CpuName = value; break;
                case "generation": store.Generation = value; break;
                case "chassis": store.Chassis = int.Parse(value, c); break;
                case "saved": store.SavedUtc = new DateTime(long.Parse(value, c), DateTimeKind.Utc); break;
                case "idle_temp": thermal = thermal with { IdleTemperature = ParseDouble(value) }; break;
                case "idle_power": thermal = thermal with { IdlePower = ParseDouble(value) }; break;
                case "resistance": thermal = thermal with { Resistance = ParseDouble(value) }; break;
                case "samples": thermal = thermal with { Samples = int.Parse(value, c) }; break;
                case "tau": thermal = thermal with { TimeConstant = ParseDouble(value) }; break;
                case "tau_samples": thermal = thermal with { TauSamples = int.Parse(value, c) }; break;
                case "tau_sxx": thermal = thermal with { TauSxx = ParseDouble(value) }; break;
                case "tau_sxy": thermal = thermal with { TauSxy = ParseDouble(value) }; break;
                case "sweet_spot": store.SweetSpot = ParseDouble(value); break;
                case "sweet_spot_open": store.SweetSpotOpen = value == "1"; break;
            }
        }

        store.Thermal = thermal;
        return version;
    }

    /// <summary>
    ///     Atomic: temp file written through to disk, then replaces the old one
    /// </summary>
    public void Save(string path)
    {
        var c = CultureInfo.InvariantCulture;
        var t = Thermal;
        var sb = new StringBuilder(512);
        sb.Append("version=").Append(FormatVersion).Append('\n');
        sb.Append("cpu=").Append(CpuName).Append('\n');
        sb.Append("generation=").Append(Generation).Append('\n');
        sb.Append("chassis=").Append(Chassis.ToString(c)).Append('\n');
        sb.Append("saved=").Append(SavedUtc.Ticks.ToString(c)).Append('\n');
        sb.Append("idle_temp=").Append(Format(t.IdleTemperature)).Append('\n');
        sb.Append("idle_power=").Append(Format(t.IdlePower)).Append('\n');
        sb.Append("resistance=").Append(Format(t.Resistance)).Append('\n');
        sb.Append("samples=").Append(t.Samples.ToString(c)).Append('\n');
        sb.Append("tau=").Append(Format(t.TimeConstant)).Append('\n');
        sb.Append("tau_samples=").Append(t.TauSamples.ToString(c)).Append('\n');
        sb.Append("tau_sxx=").Append(Format(t.TauSxx)).Append('\n');
        sb.Append("tau_sxy=").Append(Format(t.TauSxy)).Append('\n');
        sb.Append("sweet_spot=").Append(Format(SweetSpot)).Append('\n');
        sb.Append("sweet_spot_open=").Append(SweetSpotOpen ? '1' : '0').Append('\n');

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

    private static string Normalize(string name) => name.Replace('\n', ' ').Replace('\r', ' ').Trim();

    private static string Format(double value)
        => double.IsFinite(value) ? value.ToString("R", CultureInfo.InvariantCulture) : "-";

    private static double ParseDouble(string value)
        => value == "-" ? double.NaN : double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
}
