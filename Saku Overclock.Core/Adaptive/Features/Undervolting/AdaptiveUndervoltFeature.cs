using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Saku_Overclock.Core.Adaptive.Features.Power;
using Saku_Overclock.Core.Adaptive.Models;
using Saku_Overclock.Core.Helpers;
using Saku_Overclock.Shared.Models;

namespace Saku_Overclock.Core.Adaptive.Features.Undervolting;

/// <summary>
///     Automatic Curve Optimizer undervolting. The riskiest adaptive feature, so the design is built around
///     the safety of the user's system:
///     <list type="number">
///         <item>Availability is probed first (SMU commands, OC caps, Set + Get readback). Am4V1 and platforms
///             where the write is not confirmed are never touched</item>
///         <item>A durable journal is written to disk BEFORE every deeper step. After a crash the next session
///             knows exactly which level was under test and marks it as failed</item>
///         <item>Every step is confirmed by WHEA processor errors, by a pinned computation self-test of the
///             tested core and by real exposure at boost and at low frequencies</item>
///         <item>One step at a time, shallow steps, hard depth caps per generation and per core group
///             (the X3D cache CCD and P-cores are limited more than the rest)</item>
///         <item>Calibration results are reused only for the same generation with the same core layout</item>
///     </list>
///     <para>
///         Search: group phase (all cores of a CCD step by -2, a fast pass through the obviously safe region),
///         then the refine phase (one core at a time, -1, every core gets its own floor), then converged monitoring.
///     </para>
/// </summary>
public sealed class AdaptiveUndervoltFeature(
    AdaptiveUndervoltOptions? options = null,
    ILogger? logger = null,
    AdaptivePowerTrace? trace = null,
    string? journalPath = null) : AdaptiveFeatureBase, IDisposable
{
    /// <summary>
    ///     Pseudo slot of the all-core offset (<c>CpuCurveOptimizerUndervoltingLevel</c>)
    /// </summary>
    public const int AllCoreSlot = -1;

    /// <summary>
    ///     Margin of the availability probe: shallow enough to be safe on every supported generation
    /// </summary>
    private const int ProbeTestMargin = -3;

    public enum UndervoltStage : byte
    {
        WaitingCapabilities,

        /// <summary>
        ///     Checking that a write reaches the hardware (Set + Get)
        /// </summary>
        Probing,

        Unsupported,

        /// <summary>
        ///     Stable values are applied, the next step is planned
        /// </summary>
        Ready,

        /// <summary>
        ///     A new level is under the stability test
        /// </summary>
        Confirming,

        /// <summary>
        ///     Every core reached its floor or the platform cap, only monitoring
        /// </summary>
        Converged,

        /// <summary>
        ///     Repeated unexplained crashes: stock margins, no stepping until the suspension ends
        /// </summary>
        Suspended
    }

    private sealed class CoreState(AdaptiveUndervoltSlot info, int group, int cap)
    {
        public AdaptiveUndervoltSlot Info = info;
        public int Group = group;
        public int Cap = cap;

        /// <summary>
        ///     Last confirmed stable margin
        /// </summary>
        public int Stable;

        /// <summary>
        ///     Shallowest margin that failed; at or below it nothing is tested again
        /// </summary>
        public int? Floor;

        public bool Done;
        public int Failures;

        /// <summary>
        ///     Observed peak frequency (boost detection without a boost target sensor)
        /// </summary>
        public double PeakFrequency;

        public double BoostExposure;
        public double LowExposure;
        public int Probes;
    }

    private readonly AdaptiveUndervoltOptions _opt = options ?? new AdaptiveUndervoltOptions();
    private readonly ILogger? _logger = logger;
    private readonly AdaptivePowerTrace? _trace = trace;
    private readonly string _journalPath = journalPath ?? AdaptiveUndervoltJournal.DefaultPath;
    private readonly AdaptiveUndervoltProbe _probe = new();
    private readonly AdaptiveUndervoltWatchdog _whea = new();
    private readonly StringBuilder _line = new(512);

    private AdaptiveUndervoltCapabilities? _caps;
    private AdaptiveUndervoltCapabilities? _preparedCaps; // Sensor thread only
    private AdaptiveUndervoltLimits _limits;
    private List<CoreState> _cores = [];
    private int _groups = 1;
    private int _threadsPerCore = 2;
    private AdaptiveUndervoltJournal _journal = new();

    private UndervoltStage _stage = UndervoltStage.WaitingCapabilities;
    private AdaptiveUndervoltPhase _phase = AdaptiveUndervoltPhase.Group;
    private string _status = "Waiting for the CPU service";

    private double _uptime;
    private double _gap;
    private double _wheaTimer;
    private int _wheaBaseline;
    private double _probeTimer;
    private bool _probeBusy;
    private int _refineCursor;

    // Availability probe
    private int _probeStep;
    private double _probeWait;
    private int _probeReadback = int.MinValue;
    private bool _probeWriteRejected;
    private bool _writeVerified;

    // Step under test
    private AdaptiveUndervoltJournal.PendingStep? _step;
    private int[] _targets = [];
    private int[] _emitted = [];
    private bool _hasEmitted;
    private int _level;
    private double _confirmTime;
    private double _boostExposure;
    private double _lowExposure;
    private int _probesPassed;
    private double _sinceTrace;

    public override string Name => "Automatic undervolting";

    public override AdaptiveParameter OwnedParameters =>
        AdaptiveParameter.CpuCurveOptimizerUndervoltingLevel | AdaptiveParameter.CurveOptimizerSlots;

    public UndervoltStage Stage => _stage;
    public AdaptiveUndervoltPhase Phase => _phase;
    public AdaptiveUndervoltMode Mode => _limits.Mode;
    public string Status => _status;
    public bool IsVerified => _writeVerified;

    /// <summary>
    ///     Self-tests that passed on the currently tested level (diagnostics and tests)
    /// </summary>
    public int ProbesPassed => _probesPassed;

    /// <summary>
    ///     Reported by the CPU service once (the SMU access is on the service side)
    /// </summary>
    public void SetCapabilities(AdaptiveUndervoltCapabilities caps)
    {
        Volatile.Write(ref _caps, caps);
        _logger?.LogInformation("Adaptive undervolt: {Generation} {CodeName}, {Slots} cores, caps 0x{Caps:X8}",
            caps.Generation, caps.CodeName, caps.Slots.Count, caps.OcCapsRaw);
    }

    protected override void OnActivated()
    {
        _hasEmitted = false;
        Event($"Undervolt activated ({_stage})");
    }

    /// <summary>
    ///     Turning the feature off must leave the CPU at stock margins: users disable undervolting exactly when
    ///     they suspect instability. Margins do not survive a reboot, so writing 0 is enough
    /// </summary>
    protected override void OnDeactivated()
    {
        _probe.Stop();
        _probe.Finish();

        if (_cores.Any(c => c.Stable != 0))
        {
            RestoreStock("feature disabled");
        }

        CloseJournal();
        Event("Undervolt deactivated");
    }

    /// <summary>
    ///     The service is stopping: close the journal so a normal shutdown is not read as a crash next time
    /// </summary>
    public void Shutdown()
    {
        _probe.Stop();
        _probe.Finish();
        CloseJournal();
    }

    public void Dispose()
    {
        _probe.Dispose();
        _whea.Dispose();
    }

    protected override void OnEvaluate(in SensorsInformation s, double dt, AdaptivePresetRecommendations output)
    {
        var caps = Volatile.Read(ref _caps);
        if (caps is null)
        {
            return; // Nothing is known about the hardware: nothing is sent
        }

        if (!ReferenceEquals(caps, _preparedCaps))
        {
            Prepare(caps);
        }

        _uptime += dt;
        if (double.IsFinite(_gap))
        {
            _gap = Math.Max(0, _gap - dt);
        }

        switch (_stage)
        {
            case UndervoltStage.Unsupported:
                return;

            case UndervoltStage.Probing:
                Probe(caps, in s, dt);
                if (_stage != UndervoltStage.Ready && _stage != UndervoltStage.Confirming)
                {
                    return; // Nothing is sent before the write path is known
                }

                break;

            case UndervoltStage.Suspended:
                SuspendCooldown();
                break;

            case UndervoltStage.Converged:
                Monitor(dt);
                break;

            case UndervoltStage.Confirming:
                Confirm(caps, in s, dt);
                break;

            case UndervoltStage.Ready:
                TryStartStep(in s);
                break;
        }

        Emit(output);
        Trace(dt);
    }

    #region Preparation

    private void Prepare(AdaptiveUndervoltCapabilities caps)
    {
        _preparedCaps = caps;
        _limits = AdaptiveUndervoltLimits.Build(caps, _opt);
        _cores = BuildCores(caps, _limits);
        _groups = _cores.Count == 0 ? 1 : _cores.Select(c => c.Group + 1).Max();
        _threadsPerCore = Math.Max(1, caps.ThreadsPerCore);

        _journal = LoadJournal(caps);
        _phase = _journal.Phase;

        foreach (var core in _cores)
        {
            core.BoostExposure = core.LowExposure = 0;
            core.Probes = 0;
        }

        _targets = [];
        _step = null;
        _hasEmitted = false;
        _probeTimer = _gap = 0;
        _wheaTimer = 0;
        _uptime = 0;
        _probeStep = 0;
        _probeWait = 0;
        _probeReadback = int.MinValue;
        _probeWriteRejected = false;
        _writeVerified = false;
        _whea.ResetCounters();
        _whea.Baseline();
        _wheaBaseline = _whea.ProcessorErrors;

        if (!_limits.IsSupported)
        {
            _stage = UndervoltStage.Unsupported;
            _status = _limits.Description;
        }
        else if (_phase == AdaptiveUndervoltPhase.Suspended && DateTime.UtcNow < _journal.SuspendedUntilUtc)
        {
            _stage = UndervoltStage.Suspended;
            _status = $"Suspended until {_journal.SuspendedUntilUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
        }
        else
        {
            if (_phase == AdaptiveUndervoltPhase.Suspended)
            {
                // Suspension expired: search again, per core
                _phase = AdaptiveUndervoltPhase.Refine;
                _journal.Phase = _phase;
            }

            _stage = UndervoltStage.Probing;
            _status = "Checking Curve Optimizer availability";
        }

        Event($"Undervolt platform: {_limits.Description}; {caps.SlotSummary}; " +
              $"caps 0x{caps.OcCapsRaw:X8} PBO bit {((caps.OcCapsRaw & 0x10) != 0 ? "set" : "clear")}; {caps.Notes}");
    }

    private List<CoreState> BuildCores(AdaptiveUndervoltCapabilities caps, AdaptiveUndervoltLimits limits)
    {
        var list = new List<CoreState>();

        if (limits.Mode == AdaptiveUndervoltMode.AllCore)
        {
            // One offset for all cores: a single pseudo slot, the self-test uses the first real core
            var logical = caps.Slots.Count > 0 ? caps.Slots[0].LogicalCore : -1;
            var info = new AdaptiveUndervoltSlot(AllCoreSlot, 0, 0, 0, logical, 0);
            list.Add(new CoreState(info, 0, limits.MaxDepth));
            return list;
        }

        foreach (var slot in caps.Slots)
        {
            list.Add(new CoreState(slot, slot.Group, limits.MaxDepth));
        }

        var groups = list.Select(c => c.Group).Distinct().Count();
        foreach (var core in list)
        {
            core.Cap = limits.CapForGroup(core.Group, groups, caps.IsX3D);
        }

        return list;
    }

    private AdaptiveUndervoltJournal LoadJournal(AdaptiveUndervoltCapabilities caps)
    {
        var saved = AdaptiveUndervoltJournal.Load(_journalPath);
        if (saved is null || !saved.Matches(caps))
        {
            saved = NewJournal(caps);
        }

        foreach (var core in _cores)
        {
            if (!saved.Slots.TryGetValue(core.Info.Slot, out var state))
            {
                state = new AdaptiveUndervoltJournal.SlotState { Slot = core.Info.Slot, Group = core.Group };
                saved.Slots[state.Slot] = state;
            }

            core.Group = state.Group;
            core.Stable = Math.Clamp(state.Stable, core.Cap, 0);
            core.Floor = state.Floor is { } floor && floor >= core.Cap && floor < 0 ? floor : null;
            core.Failures = state.Failures;
            core.Done = state.Done || core.Stable <= core.Cap;
        }

        // ApplyFailure and BeginConfirmation below write through the _journal field: point it at the
        // loaded journal first, or a crash reconciled on this path is recorded into a discarded object
        _journal = saved;
        ReconcileCrash(caps, saved);
        return saved;
    }

    private AdaptiveUndervoltJournal NewJournal(AdaptiveUndervoltCapabilities caps)
    {
        var journal = new AdaptiveUndervoltJournal
        {
            Generation = caps.Generation.ToString(),
            CodeName = caps.CodeName,
            CpuName = caps.CpuName,
            Mode = _limits.Mode.ToString(),
            Signature = caps.Signature,
            Phase = AdaptiveUndervoltPhase.Group
        };

        foreach (var core in _cores)
        {
            journal.Slots[core.Info.Slot] = new AdaptiveUndervoltJournal.SlotState
            {
                Slot = core.Info.Slot,
                Group = core.Group
            };
        }

        return journal;
    }

    /// <summary>
    ///     The journal says the previous session ended with undervolt applied. A confirmed system crash means
    ///     the level that was under test (or even the stable values) is bad
    /// </summary>
    private void ReconcileCrash(AdaptiveUndervoltCapabilities caps, AdaptiveUndervoltJournal journal)
    {
        if (!journal.SessionOpen)
        {
            journal.Pending = null; // Closed cleanly: nothing is under test
            journal.SessionOpen = true;
            SaveJournal(journal, "session opened");
            return;
        }

        var crashed = caps.PreviousSessionCrashed;

        if (journal.Pending is { } pending)
        {
            if (crashed)
            {
                Event($"Undervolt: system crash while testing {(pending.Group ? "group" : "core")} " +
                      $"{pending.Target} at {pending.Level}, the level is marked as failed");
                ApplyFailure(pending, journal, "system crash during the test");
            }
            else
            {
                // Service restart, not a crash: the level stays under test, its exposure starts over
                BeginConfirmation(pending, journal);
                Event($"Undervolt: resumes testing {(pending.Group ? "group" : "core")} " +
                      $"{pending.Target} at {pending.Level}");
            }
        }
        else if (crashed)
        {
            journal.UnexplainedCrashes++;
            Event($"Undervolt: system crash with stable values " +
                  $"({journal.UnexplainedCrashes}/{_opt.MaxUnexplainedCrashes}), every core moves shallower");

            if (journal.UnexplainedCrashes >= _opt.MaxUnexplainedCrashes)
            {
                Suspend(journal, "repeated unexplained crashes");
            }
            else
            {
                ShallowerAll(journal, _opt.RecoveryStep, "crash recovery");
            }
        }

        journal.SessionOpen = true;
        SaveJournal(journal, "session open");
    }

    #endregion

    #region Availability probe

    /// <summary>
    ///     Write a shallow margin, read it back, restore 0. Only the SMU answer is checked here;
    ///     the stability of a level is verified later by the normal confirmation flow
    /// </summary>
    private void Probe(AdaptiveUndervoltCapabilities caps, in SensorsInformation s, double dt)
    {
        _probeWait -= dt;
        if (_probeWait > 0)
        {
            return;
        }

        if (_probeStep == 0 && IsOnBattery(in s))
        {
            _probeWait = 5; // The probe writes to the hardware, so it is not done on battery
            return;
        }

        var target = _cores.Count > 0 ? _cores[0].Info.Slot : AllCoreSlot;
        var readable = caps.ReadBackAvailable && _probeReadback != int.MinValue;

        switch (_probeStep)
        {
            case 0:
                _probeWriteRejected = caps.WriteSlot?.Invoke(target, ProbeTestMargin) != true;
                _probeWait = 0.7;
                _probeStep = 1;
                return;

            case 1:
                _probeReadback = caps.ReadSlot?.Invoke(target) ?? int.MinValue;
                caps.WriteSlot?.Invoke(target, 0);
                _probeWait = 0.5;
                _probeStep = 2;
                return;

            default:
                _writeVerified = readable && _probeReadback == ProbeTestMargin;

                if (!caps.ReadBackAvailable)
                {
                    Event($"Undervolt probe: {caps.Generation} cannot report the margin back, " +
                          "the SMU accepted the write, stability decides");
                }
                else if (_writeVerified)
                {
                    Event($"Undervolt probe: wrote {ProbeTestMargin}, read {_probeReadback}, writes are applied");
                }
                else
                {
                    Event($"Undervolt probe: wrote {ProbeTestMargin}, read {_probeReadback}, " +
                          $"SMU accepted: {!_probeWriteRejected} -> the mode is rejected");
                }

                if (_limits.RequiresVerifiedWrite && !_writeVerified)
                {
                    // Fp6 and newer apply a write silently or not at all: an unverified mode is not safe
                    DropMode($"the {_limits.Mode} write is not confirmed by Get " +
                             $"(wrote {ProbeTestMargin}, read {(caps.ReadBackAvailable ? _probeReadback.ToString(CultureInfo.InvariantCulture) : "nothing")})");
                    return;
                }

                if (_probeWriteRejected)
                {
                    DropMode("the SMU rejected the Curve Optimizer write");
                    return;
                }

                if (_journal.Pending is { } pending)
                {
                    BeginConfirmation(pending, _journal); // Resumed after a service restart
                    return;
                }

                _stage = _phase == AdaptiveUndervoltPhase.Converged ? UndervoltStage.Converged : UndervoltStage.Ready;
                _status = Describe();
                Event($"Undervolt ready: {_limits.Mode}, {AppliedSummary()}, cap {_cores.Min(c => c.Cap)}");
                break;
        }
    }

    private void DropMode(string reason)
    {
        _stage = UndervoltStage.Unsupported;
        _status = $"Curve Optimizer is not used: {reason}";
        Event($"Undervolt unsupported: {reason}");
    }

    private static bool IsOnBattery(in SensorsInformation s) =>
        !s.BatteryUnavailable
        && (BatteryManager.BatteryStatus)s.BatteryState is BatteryManager.BatteryStatus.Discharging
            or BatteryManager.BatteryStatus.Low
            or BatteryManager.BatteryStatus.Critical;

    #endregion

    #region Stepping

    private void TryStartStep(in SensorsInformation s)
    {
        if (_gap > 0 || _uptime < _opt.StartWarmupSeconds || !CanStart(in s))
        {
            return;
        }

        if (!TryPlanStep(out var isGroup, out var target, out var level))
        {
            EnterConverged();
            return;
        }

        var step = new AdaptiveUndervoltJournal.PendingStep(isGroup, target, level, DateTime.UtcNow);

        // Durable record BEFORE the hardware write: after a crash the tested level is known
        _journal.Pending = step;
        SaveJournal(_journal, $"tests {(isGroup ? "group" : "core")} {target} at {level}");
        BeginConfirmation(step, _journal);

        Event($"Undervolt tests {(isGroup ? $"group {target}" : $"core {target}")} at {level} " +
              $"(cap {CoresOf(_targets).Min(c => c.Cap)}, floors {FloorSummary()})");
    }

    private void BeginConfirmation(AdaptiveUndervoltJournal.PendingStep step, AdaptiveUndervoltJournal journal)
    {
        _step = step;
        _level = step.Level;
        _targets = TargetsOf(step);
        _confirmTime = 0;
        _boostExposure = _lowExposure = 0;
        _probesPassed = 0;
        _probeTimer = 0;
        _probeBusy = false;
        _wheaTimer = 0;
        _wheaBaseline = _whea.ProcessorErrors;

        foreach (var core in CoresOf(_targets))
        {
            core.BoostExposure = core.LowExposure = 0;
            core.Probes = 0;
        }

        _stage = UndervoltStage.Confirming;
        _status = $"Testing {step.Level} on {(step.Group ? "group" : "core")} {step.Target}";
        journal.Phase = _phase;
    }

    private bool CanStart(in SensorsInformation s)
    {
        if (_opt.RequireAcPower && IsOnBattery(in s))
        {
            _status = "Waiting for AC power";
            return false;
        }

        var usage = double.IsFinite(s.CpuUsage) ? s.CpuUsage / 100.0 : 0;
        if (usage > _opt.StartMaxUsage)
        {
            _status = "Waiting for the machine to be idle";
            return false;
        }

        if (double.IsFinite(s.CpuTempValue) && s.CpuTempValue > _opt.StartMaxTemperature)
        {
            _status = "Waiting for the CPU to cool down";
            return false;
        }

        _status = Describe();
        return true;
    }

    /// <summary>
    ///     Group phase steps a whole CCD together, the refine phase one core at a time
    /// </summary>
    private bool TryPlanStep(out bool isGroup, out int target, out int level)
    {
        isGroup = false;
        target = -1;
        level = 0;

        if (_phase == AdaptiveUndervoltPhase.Group)
        {
            for (var group = 0; group < _groups; group++)
            {
                var cores = _cores.Where(c => c.Group == group && !c.Done).ToList();
                if (cores.Count == 0 || GroupRefined(group))
                {
                    continue;
                }

                var candidate = cores.Min(c => c.Stable) - _opt.GroupStep;
                if (!LevelAllowed(candidate, cores))
                {
                    continue;
                }

                isGroup = true;
                target = group;
                level = candidate;
                return true;
            }

            if (_cores.All(c => c.Done || GroupRefined(c.Group)))
            {
                _phase = AdaptiveUndervoltPhase.Refine;
                _journal.Phase = _phase;
                SaveJournal(_journal, "refine phase");
            }
        }

        var count = _cores.Count;
        for (var i = 0; i < count; i++)
        {
            var index = (_refineCursor + i) % count;
            var core = _cores[index];
            var candidate = core.Stable - _opt.RefineStep;
            if (core.Done || !LevelAllowed(candidate, [core]))
            {
                continue;
            }

            _refineCursor = (index + 1) % count;
            target = core.Info.Slot;
            level = candidate;
            return true;
        }

        return false;
    }

    /// <summary>
    ///     A candidate level is allowed when it is deeper than 0, within the platform cap, and
    ///     shallower than the core's floor (the first level that has failed)
    /// </summary>
    private static bool LevelAllowed(int level, IReadOnlyCollection<CoreState> cores) =>
        level < 0 && cores.All(c => level >= c.Cap && (c.Floor is not { } floor || level > floor));

    private bool GroupRefined(int group) => _cores.Any(c => c.Group == group && c.Failures > 0);

    private int[] TargetsOf(AdaptiveUndervoltJournal.PendingStep step) =>
        step.Group
            ? _cores.Where(c => c.Group == step.Target).Select(c => c.Info.Slot).ToArray()
            : [step.Target];

    private List<CoreState> CoresOf(int[] slots) => _cores.Where(c => slots.Contains(c.Info.Slot)).ToList();

    private void Confirm(AdaptiveUndervoltCapabilities caps, in SensorsInformation s, double dt)
    {
        _confirmTime += dt;

        foreach (var core in _cores)
        {
            var frequency = CoreFrequency(in s, core.Info.LogicalCore);
            if (frequency > core.PeakFrequency)
            {
                core.PeakFrequency = frequency;
            }
        }

        var peak = _cores.Max(c => c.PeakFrequency);
        var cores = CoresOf(_targets);

        foreach (var core in cores)
        {
            var frequency = CoreFrequency(in s, core.Info.LogicalCore);
            var reference = peak < 1000 ? frequency : peak; // No boost reference yet: any activity counts
            if (frequency > 0 && frequency >= reference * _opt.BoostFrequencyRatio)
            {
                core.BoostExposure += dt;
            }
            else if (frequency > _opt.ActiveFrequencyMHz)
            {
                core.LowExposure += dt;
            }
        }

        // A group shares one margin, so activity of any of its cores is exposure for the step
        _boostExposure = cores.Count > 0 ? cores.Max(c => c.BoostExposure) : 0;
        _lowExposure = cores.Count > 0 ? cores.Max(c => c.LowExposure) : 0;

        PollWhea(dt);
        UpdateProbe(caps, cores, in s, dt);

        if (_stage != UndervoltStage.Confirming)
        {
            return; // One of the checks above failed the step
        }

        var heavy = double.IsFinite(s.CpuUsage) && s.CpuUsage / 100.0 >= 0.85;
        var seconds = heavy && _boostExposure >= _opt.ConfirmBoostSeconds ? _opt.ConfirmFastSeconds : _opt.ConfirmSeconds;

        var ready = _confirmTime >= seconds
                    && _boostExposure >= _opt.ConfirmBoostSeconds
                    && _lowExposure >= _opt.ConfirmLowSeconds
                    && (!_opt.ProbeEnabled || _probesPassed >= _opt.ConfirmProbes);

        if (ready)
        {
            ApplyPass();
            return;
        }

        if (_confirmTime >= _opt.ConfirmTimeoutSeconds)
        {
            ApplyPass("no exposure during the test window, accepted as an untested level");
        }
    }

    private void PollWhea(double dt)
    {
        _wheaTimer += dt;
        if (_wheaTimer < _opt.WheaPollSeconds)
        {
            return;
        }

        _wheaTimer = 0;
        _whea.Poll();
        if (_whea.LastNewErrors == 0)
        {
            return;
        }

        Fail($"WHEA processor error: {_whea.LastDetail}");
    }

    private void UpdateProbe(AdaptiveUndervoltCapabilities caps, List<CoreState> cores, in SensorsInformation s,
        double dt)
    {
        if (!_opt.ProbeEnabled || cores.Count == 0)
        {
            return;
        }

        if (_probeBusy && !_probe.IsRunning)
        {
            _probeBusy = false;
            _probe.Finish();

            if (_probe.Mismatches != 0)
            {
                Fail($"the self test computed wrong values x{_probe.Mismatches} on core {cores[0].Info.LogicalCore}");
                return;
            }

            _probesPassed++;
            foreach (var core in cores)
            {
                core.Probes++;
                core.BoostExposure += _opt.ProbeDurationSeconds;
            }

            Event($"Undervolt self test passed on core {cores[0].Info.LogicalCore} " +
                  $"({_probe.Passes} passes, affinity {_probe.Pinned})");
            return;
        }

        _probeTimer += dt;
        var usage = double.IsFinite(s.CpuUsage) ? s.CpuUsage / 100.0 : 0;
        if (_probeBusy || _probeTimer < _opt.ProbeEverySeconds || IsOnBattery(in s) || usage > _opt.ProbeMaxUsage)
        {
            return;
        }

        var logical = cores[0].Info.LogicalCore;
        if (logical < 0)
        {
            return; // No logical core map: the probe cannot be pinned, exposure comes from real work only
        }

        _probeTimer = 0;
        _probeBusy = true;
        _probe.Start(logical, _opt.ProbeDurationSeconds);
    }

    private void Fail(string reason)
    {
        var step = _step ?? new AdaptiveUndervoltJournal.PendingStep(false,
            _targets.Length > 0 ? _targets[0] : AllCoreSlot, _level, DateTime.UtcNow);
        ApplyFailure(step, _journal, reason);
    }

    private void ApplyPass(string note = "")
    {
        var cores = CoresOf(_targets);
        foreach (var core in cores)
        {
            core.Stable = _level;

            // Done at the platform cap, or when the floor is one count above (the search on this core is over)
            core.Done = core.Stable <= core.Cap
                        || (core.Floor is { } floor && core.Stable - floor <= _opt.ConvergedTolerance);
            Sync(core);
        }

        _journal.Pending = null;
        _step = null;
        _targets = [];
        _stage = UndervoltStage.Ready;
        _gap = _opt.StepGapSeconds;
        _status = Describe();
        SaveJournal(_journal, $"accepted {_level} on {cores.Count} core(s)");
        Event($"Undervolt accepted {_level} on {DescribeTargets(cores)} " +
              $"(boost {_boostExposure:F0}s, low {_lowExposure:F0}s, probes {_probesPassed})" +
              (note.Length > 0 ? $" [{note}]" : string.Empty));
    }

    private void ApplyFailure(AdaptiveUndervoltJournal.PendingStep step, AdaptiveUndervoltJournal journal,
        string reason)
    {
        var cores = CoresOf(TargetsOf(step));

        foreach (var core in cores)
        {
            core.Floor = core.Floor is { } floor ? Math.Min(floor, step.Level) : step.Level;
            core.Failures++;

            // Restore to a shallower margin, at least one count above the failed level
            core.Stable = Math.Max(core.Stable, Math.Min(0, step.Level + _opt.RecoveryStep));

            // Done when the floor is reached, too many failures, or stable sits right above the floor
            core.Done = core.Failures >= _opt.MaxFailuresPerSlot
                        || core.Stable <= core.Cap
                        || core.Stable - core.Floor.Value <= _opt.ConvergedTolerance;
            Sync(core);
        }

        journal.Pending = null;
        journal.StableWhea = _whea.ProcessorErrors;
        _step = null;
        _targets = [];
        _stage = UndervoltStage.Ready;
        _gap = _opt.StepGapSeconds * 3; // Let the machine rest after a problem
        _status = $"Rolled back to {cores.Min(c => c.Stable)} ({reason})";

        if (_phase == AdaptiveUndervoltPhase.Group)
        {
            _phase = AdaptiveUndervoltPhase.Refine; // Per core steps after the first problem
            journal.Phase = _phase;
        }

        SaveJournal(journal, $"{reason} at {step.Level}, rolled back");
        Event($"Undervolt failed on {DescribeTargets(cores)} at {step.Level}: {reason}, " +
              $"floor {FloorSummary()}, stable {AppliedSummary()}");
    }

    private void EnterConverged()
    {
        _phase = AdaptiveUndervoltPhase.Converged;
        _journal.Phase = _phase;
        _journal.Pending = null;
        _step = null;
        SaveJournal(_journal, "converged");
        _stage = UndervoltStage.Converged;
        _status = $"Converged, {AppliedSummary()}";
        _wheaBaseline = _whea.ProcessorErrors;
        Event($"Undervolt converged: {AppliedSummary()}, failures {_journal.TotalFailures}, " +
              $"WHEA {_whea.ProcessorErrors}");
    }

    /// <summary>
    ///     Converged values keep being watched: a late WHEA error means the level was not really stable
    /// </summary>
    private void Monitor(double dt)
    {
        _wheaTimer += dt;
        if (_wheaTimer < _opt.WheaMonitorPollSeconds)
        {
            return;
        }

        _wheaTimer = 0;
        _whea.Poll();
        var errors = _whea.ProcessorErrors;
        if (errors <= _wheaBaseline + _opt.MonitorWheaTolerance)
        {
            return;
        }

        _wheaBaseline = errors;
        _journal.StableWhea = errors;
        Event($"Undervolt: WHEA error while converged ({_whea.LastDetail}), every core moves shallower");
        ShallowerAll(_journal, _opt.RecoveryStep, "WHEA while converged");
        SaveJournal(_journal, "monitor rollback");
        _stage = UndervoltStage.Ready;
        _gap = _opt.StepGapSeconds * 4;
    }

    private void ShallowerAll(AdaptiveUndervoltJournal journal, int step, string reason)
    {
        foreach (var core in _cores)
        {
            core.Stable = Math.Min(0, core.Stable + step);
            core.Done = false;
            Sync(core);
        }

        _phase = AdaptiveUndervoltPhase.Refine;
        journal.Phase = _phase;
        journal.Pending = null;
        _step = null;
        _targets = [];
        Event($"Undervolt rolled back by {step}: {reason}, now {AppliedSummary()}");
    }

    private void Suspend(AdaptiveUndervoltJournal journal, string reason)
    {
        foreach (var core in _cores)
        {
            core.Stable = 0;
            core.Done = false;
            Sync(core);
        }

        _phase = AdaptiveUndervoltPhase.Suspended;
        journal.Phase = _phase;
        journal.Pending = null;
        journal.SuspendedUntilUtc = DateTime.UtcNow.AddHours(_opt.SuspensionHours);
        _step = null;
        _targets = [];
        _stage = UndervoltStage.Suspended;
        _status = $"Suspended after crashes, stock margins until {journal.SuspendedUntilUtc.ToLocalTime():dd.MM HH:mm}";
        Event($"Undervolt suspended: {reason}, margins are stock until {journal.SuspendedUntilUtc:yyyy-MM-dd HH:mm}");
    }

    private void SuspendCooldown()
    {
        if (DateTime.UtcNow < _journal.SuspendedUntilUtc)
        {
            return;
        }

        _journal.UnexplainedCrashes = 0;
        _phase = AdaptiveUndervoltPhase.Refine;
        _journal.Phase = _phase;
        SaveJournal(_journal, "suspension over");
        _stage = UndervoltStage.Ready;
        _gap = _opt.StepGapSeconds;
        _status = "Suspension over, the search restarts from stock";
        Event("Undervolt suspension over, the search restarts from stock margins");
    }

    #endregion

    #region Sensors and hardware

    private double CoreFrequency(in SensorsInformation s, int logicalCore)
    {
        var array = s.CpuFrequencyPerCore;
        if (array is not { Length: > 0 } || logicalCore < 0)
        {
            return double.NaN;
        }

        // The sensor array is indexed by logical processor, SMT siblings are adjacent
        var best = double.NaN;
        var first = logicalCore * _threadsPerCore;
        for (var i = first; i < first + _threadsPerCore && i < array.Length; i++)
        {
            var value = array[i];
            if (double.IsFinite(value) && (double.IsNaN(best) || value > best))
            {
                best = value;
            }
        }

        return best;
    }

    /// <summary>
    ///     Direct SMU reset (the preset pipeline is not available when the service stops)
    /// </summary>
    private void RestoreStock(string reason)
    {
        var caps = Volatile.Read(ref _caps);
        if (caps?.WriteSlot is not { } write)
        {
            return;
        }

        foreach (var core in _cores)
        {
            try
            {
                write(core.Info.Slot, 0);
            }
            catch
            {
                // The service is going down, nothing else can be done
            }
        }

        Event($"Undervolt margins reset to stock ({reason})");
    }

    #endregion

    #region Journal and emission

    private void Sync(CoreState core)
    {
        var state = JournalSlot(core);
        state.Stable = core.Stable;
        state.Floor = core.Floor;
        state.Done = core.Done;
        state.Failures = core.Failures;
        state.Group = core.Group;
    }

    private AdaptiveUndervoltJournal.SlotState JournalSlot(CoreState core)
    {
        if (!_journal.Slots.TryGetValue(core.Info.Slot, out var state))
        {
            state = new AdaptiveUndervoltJournal.SlotState { Slot = core.Info.Slot, Group = core.Group };
            _journal.Slots[state.Slot] = state;
        }

        return state;
    }

    private void SaveJournal(AdaptiveUndervoltJournal journal, string note)
    {
        journal.Mode = _limits.Mode.ToString();
        journal.AddEvent(note);

        try
        {
            journal.Save(_journalPath);
        }
        catch (Exception ex)
        {
            // A journal that cannot be written must not allow deeper steps
            _gap = double.PositiveInfinity;
            _status = "Journal is not writable, calibration stopped";
            Event($"Undervolt journal write failed: {ex.Message}");
        }
    }

    private void CloseJournal()
    {
        if (!_journal.SessionOpen)
        {
            return;
        }

        _journal.SessionOpen = false;
        _journal.Pending = null;
        try
        {
            _journal.Save(_journalPath);
        }
        catch (Exception ex)
        {
            _trace?.Event($"Undervolt journal close failed: {ex.Message}");
        }
    }

    /// <summary>
    ///     Values sent to the hardware: stable margins with the tested level on top
    /// </summary>
    private int[] CurrentValues()
    {
        var testing = _stage == UndervoltStage.Confirming;
        var values = new int[_cores.Count];
        for (var i = 0; i < values.Length; i++)
        {
            var core = _cores[i];
            values[i] = testing && _targets.Contains(core.Info.Slot) ? _level : core.Stable;
        }

        return values;
    }

    private void Emit(AdaptivePresetRecommendations output)
    {
        if (_stage is UndervoltStage.WaitingCapabilities or UndervoltStage.Probing or UndervoltStage.Unsupported)
        {
            return;
        }

        var values = CurrentValues();
        if (_hasEmitted && values.AsSpan().SequenceEqual(_emitted))
        {
            return;
        }

        var reason = _stage == UndervoltStage.Confirming ? AdaptiveReason.Stability : AdaptiveReason.Safety;

        if (_limits.Mode == AdaptiveUndervoltMode.AllCore)
        {
            output.Set(AdaptiveParameter.CpuCurveOptimizerUndervoltingLevel, values[0], reason);
        }
        else
        {
            for (var i = 0; i < _cores.Count; i++)
            {
                output.Set(AdaptiveParameterExtensions.CurveOptimizerSlot(_cores[i].Info.Slot), values[i], reason);
            }
        }

        _emitted = values;
        _hasEmitted = true;
    }

    #endregion

    #region Diagnostics

    private string Describe() =>
        $"{_limits.Mode} {AppliedSummary()}, phase {_phase}, failures {_journal.TotalFailures}";

    private string AppliedSummary()
    {
        var values = _cores.Select(c => _stage == UndervoltStage.Confirming && _targets.Contains(c.Info.Slot)
            ? _level
            : c.Stable).ToList();

        return values.Count == 0
            ? "no cores"
            : $"{values.Min()}..{values.Max()} (avg {values.Average():0.#})";
    }

    private string FloorSummary() =>
        string.Join("/", _cores.Select(c => c.Floor?.ToString(CultureInfo.InvariantCulture) ?? "-"));

    private string DescribeTargets(List<CoreState> cores) =>
        cores.Count == 1
            ? $"core {cores[0].Info.Ccd}/{cores[0].Info.Core} (slot {cores[0].Info.Slot})"
            : $"{cores.Count} cores of group {cores[0].Group}";

    /// <summary>
    ///     Margins that are applied per core (int.MinValue for slots the CPU does not have)
    /// </summary>
    public int[] AppliedSlotValues()
    {
        var slots = new int[AdaptiveParameterExtensions.CurveOptimizerSlotCount];
        Array.Fill(slots, int.MinValue);

        var testing = _stage == UndervoltStage.Confirming;
        foreach (var core in _cores)
        {
            if (core.Info.Slot is >= 0 and < AdaptiveParameterExtensions.CurveOptimizerSlotCount)
            {
                slots[core.Info.Slot] = testing && _targets.Contains(core.Info.Slot) ? _level : core.Stable;
            }
        }

        return slots;
    }

    public AdaptiveUndervoltMetrics GetMetrics()
    {
        var caps = Volatile.Read(ref _caps);
        var slots = AppliedSlotValues();
        var applied = slots.Where(v => v != int.MinValue).ToList();
        var allCore = _cores.Where(c => c.Info.Slot == AllCoreSlot).Select(c => c.Stable).ToList();
        if (applied.Count == 0 && allCore.Count > 0)
        {
            applied = allCore;
        }

        var tested = _stage == UndervoltStage.Confirming && _targets.Length > 0;

        return new AdaptiveUndervoltMetrics(
            IsActive && caps != null,
            _stage.ToString(),
            _phase.ToString(),
            _limits.Mode.ToString(),
            _status,
            applied.Count > 0 ? applied.Min() : 0,
            applied.Count > 0 ? applied.Max() : 0,
            applied.Count > 0 ? applied.Average() : 0,
            applied.Count,
            tested ? _targets[0] : -1,
            tested ? _level : 0,
            _opt.ConfirmSeconds,
            _stage == UndervoltStage.Confirming
                ? Math.Clamp(_confirmTime / Math.Max(1, _opt.ConfirmSeconds), 0, 1)
                : 0,
            _journal.TotalFailures,
            _whea.ProcessorErrors,
            _journal.UnexplainedCrashes,
            slots,
            _writeVerified,
            caps?.OcCapsRaw ?? 0,
            caps?.Notes ?? _limits.Description);
    }

    private void Trace(double dt)
    {
        _sinceTrace += dt;
        if (_sinceTrace < 1.0)
        {
            return;
        }

        _line.Clear();
        _line.Append(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append(',')
            .Append(_stage).Append(',').Append(_phase).Append(',').Append(_limits.Mode).Append(',')
            .Append(_targets.Length > 0 ? _targets[0].ToString(CultureInfo.InvariantCulture) : "-").Append(',')
            .Append(_stage == UndervoltStage.Confirming ? _level.ToString(CultureInfo.InvariantCulture) : "0").Append(',');

        foreach (var core in _cores)
        {
            _line.Append(core.Stable).Append(';')
                .Append(core.Floor?.ToString(CultureInfo.InvariantCulture) ?? "-").Append(';')
                .Append(core.Cap).Append(';')
                .Append(core.Done ? 1 : 0).Append(';')
                .Append(core.Failures).Append('/');
        }

        _line.Length--;
        _line.Append(',').Append(_confirmTime.ToString("F0", CultureInfo.InvariantCulture)).Append(',')
            .Append(_boostExposure.ToString("F0", CultureInfo.InvariantCulture)).Append(',')
            .Append(_lowExposure.ToString("F0", CultureInfo.InvariantCulture)).Append(',')
            .Append(_probesPassed).Append(',')
            .Append(_whea.ProcessorErrors).Append(',')
            .Append(_journal.UnexplainedCrashes);

        _trace?.UndervoltSample(_line.ToString(), _sinceTrace);
        _sinceTrace = 0;
    }

    private void Event(string message)
    {
        _trace?.Event(message);
        _logger?.LogInformation("Adaptive undervolt: {Message}", message);
    }

    #endregion
}
