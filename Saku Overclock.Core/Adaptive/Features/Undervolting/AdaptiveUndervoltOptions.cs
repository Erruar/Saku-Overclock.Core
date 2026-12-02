namespace Saku_Overclock.Core.Adaptive.Features.Undervolting;

/// <summary>
///     Automatic Curve Optimizer tuning. Every value here exists to make the search safe:
///     shallow steps, long confirmation, hard depth caps, immediate rollback
/// </summary>
public sealed class AdaptiveUndervoltOptions
{
    #region Search

    /// <summary>
    ///     Group phase step (all cores of a CCD together, fast pass through the obviously safe region), counts
    /// </summary>
    public int GroupStep { get; init; } = 2;

    /// <summary>
    ///     Refine phase step (one core at a time)
    /// </summary>
    public int RefineStep { get; init; } = 1;

    /// <summary>
    ///     Recovery step after a failure: how far above the failed level the stable value is set
    /// </summary>
    public int RecoveryStep { get; init; } = 1;

    /// <summary>
    ///     Depth cap of the first (sensitive) group on multi group CPUs: the X3D cache CCD and P-cores
    ///     take much less offset than the second CCD / E-cores
    /// </summary>
    public int SensitiveGroupCap { get; init; } = -24;

    /// <summary>
    ///     Depth cap of the second group (cache-less CCD / E-cores)
    /// </summary>
    public int DeepGroupCap { get; init; } = -40;

    /// <summary>
    ///     A slot is finished when its stable value is within this many counts of its floor
    /// </summary>
    public int ConvergedTolerance { get; init; } = 1;

    /// <summary>
    ///     Failures on one slot before the slot is abandoned
    /// </summary>
    public int MaxFailuresPerSlot { get; init; } = 3;

    #endregion

    #region Step confirmation

    /// <summary>
    ///     Minimum time a new level must run before it is accepted, s
    /// </summary>
    public double ConfirmSeconds { get; init; } = 240;

    /// <summary>
    ///     Seconds with the tested core at boost frequency (the region where a weak offset fails)
    /// </summary>
    public double ConfirmBoostSeconds { get; init; } = 45;

    /// <summary>
    ///     Seconds with the tested core active at low frequency (the low Vmin region)
    /// </summary>
    public double ConfirmLowSeconds { get; init; } = 15;

    /// <summary>
    ///     Self-tests that must pass on the tested core
    /// </summary>
    public int ConfirmProbes { get; init; } = 2;

    /// <summary>
    ///     Heavy all-core load shortens the confirmation, s
    /// </summary>
    public double ConfirmFastSeconds { get; init; } = 90;

    /// <summary>
    ///     No exposure at all for this long: accept the step with a warning (idle machine, probes disabled)
    /// </summary>
    public double ConfirmTimeoutSeconds { get; init; } = 1800;

    /// <summary>
    ///     Core frequency / observed peak considered "boosting"
    /// </summary>
    public double BoostFrequencyRatio { get; init; } = 0.9;

    /// <summary>
    ///     Core frequency above this (MHz) counts as active
    /// </summary>
    public double ActiveFrequencyMHz { get; init; } = 300;

    /// <summary>
    ///     Pause between two steps, s (let the machine settle and the user notice problems)
    /// </summary>
    public double StepGapSeconds { get; init; } = 20;

    #endregion

    #region Gating

    /// <summary>
    ///     A new step starts only on AC power
    /// </summary>
    public bool RequireAcPower { get; init; } = true;

    /// <summary>
    ///     A new step starts only when the machine is nearly idle, so calibration never runs under the user's work
    /// </summary>
    public double StartMaxUsage { get; init; } = 0.25;

    /// <summary>
    ///     A new step starts only below this temperature
    /// </summary>
    public double StartMaxTemperature { get; init; } = 85;

    /// <summary>
    ///     A new step starts only this long after the feature has started (user may be doing something right now)
    /// </summary>
    public double StartWarmupSeconds { get; init; } = 60;

    #endregion

    #region Self-test probe

    /// <summary>
    ///     Deterministic computation self-test on the tested core (catches silent calculation errors)
    /// </summary>
    public bool ProbeEnabled { get; init; } = true;

    /// <summary>
    ///     Probe interval while a step is under test, s
    /// </summary>
    public double ProbeEverySeconds { get; init; } = 40;

    /// <summary>
    ///     Probe duration, s
    /// </summary>
    public double ProbeDurationSeconds { get; init; } = 3;

    /// <summary>
    ///     Probes only run when the CPU is mostly idle (they take one core)
    /// </summary>
    public double ProbeMaxUsage { get; init; } = 0.35;

    #endregion

    #region Safety

    /// <summary>
    ///     WHEA poll interval while a step is under test, s
    /// </summary>
    public double WheaPollSeconds { get; init; } = 15;

    /// <summary>
    ///     WHEA poll interval in monitoring (converged) state, s
    /// </summary>
    public double WheaMonitorPollSeconds { get; init; } = 120;

    /// <summary>
    ///     Unexplained crashes with stable values before undervolting is dropped to stock and suspended
    /// </summary>
    public int MaxUnexplainedCrashes { get; init; } = 2;

    /// <summary>
    ///     Suspension duration after repeated crashes, hours
    /// </summary>
    public double SuspensionHours { get; init; } = 24;

    /// <summary>
    ///     A converged value is raised (made shallower) by one count after this many WHEA errors in monitoring
    /// </summary>
    public int MonitorWheaTolerance { get; init; } = 1;

    #endregion
}
