namespace Saku_Overclock.Core.Adaptive.Features.Power;

/// <summary>
///     Form factor independent settings. Form factor priors are in <see cref="AdaptiveDeviceProfile" />.
///     Rates and hysteresis are relative to nominal sustained power (N)
/// </summary>
public sealed class AdaptivePowerOptions
{
    #region Envelope

    /// <summary>
    ///     Battery percent considered as low
    /// </summary>
    public int LowBatteryPercent { get; init; } = 20;

    /// <summary>
    ///     Minimum headroom over SoC power, W (floor never starves uncore)
    /// </summary>
    public double SocReserve { get; init; } = 3;

    /// <summary>
    ///     Slow limit position between sustained and fast (0 = sustained, 1 = fast)
    /// </summary>
    public double SlowPosition { get; init; } = 0.45;

    #endregion

    #region Load detection

    /// <summary>
    ///     Power bound: Value >= Limit - max(gap, gapRatio * Limit). Absolute gap, so a limit close to idle
    ///     consumption does not trigger itself, and big desktop limits are not "bound" 13 W below the limit
    /// </summary>
    public double BoundGap { get; init; } = 1.5;

    public double BoundGapRatio { get; init; } = 0.05;

    /// <summary>
    ///     Idle floor = learned idle power + max(headroom, headroomRatio * idle power)
    /// </summary>
    public double IdleHeadroom { get; init; } = 3.0;

    public double IdleHeadroomRatio { get; init; } = 0.06;

    /// <summary>
    ///     Hitting the limit counts as demand only with real work: CPU usage above this, or busy iGPU / dGPU.
    ///     Otherwise idle noise right under an idle-level limit looks like load
    /// </summary>
    public double DemandMinUsage { get; init; } = 0.12;

    /// <summary>
    ///     iGPU is busy when its clock is above this ratio of the observed peak
    /// </summary>
    public double IgpuBusyFrequencyRatio { get; init; } = 0.6;

    /// <summary>
    ///     Usage considered as all-core real load (shortens confirmation)
    /// </summary>
    public double UsageHeavy { get; init; } = 0.85;

    /// <summary>
    ///     Usage considered as idle (cooldown condition)
    /// </summary>
    public double UsageLow { get; init; } = 0.25;

    /// <summary>
    ///     Confirmed load raises the target by this ratio (then ramps only while still at the limit).
    ///     Opening the start menu must not jump to nominal power
    /// </summary>
    public double StepUpRatio { get; init; } = 1.3;

    /// <summary>
    ///     Mobile fast limit may go up to the power the cooler absorbs for this window (ultra short spikes), s
    /// </summary>
    public double SpikeWindowSeconds { get; init; } = 8;

    /// <summary>
    ///     Burst gap tolerance, s
    /// </summary>
    public double DipToleranceSeconds { get; init; } = 1.0;

    /// <summary>
    ///     Sustained to Cooldown duration, s
    /// </summary>
    public double CooldownDebounceSeconds { get; init; } = 3.0;

    /// <summary>
    ///     Limits hold after load end, s (interactive work gets full power on the next burst)
    /// </summary>
    public double AcCooldownHoldSeconds { get; init; } = 10.0;

    public double BatteryCooldownHoldSeconds { get; init; } = 4.0;

    #endregion

    #region Rates (N per second)

    /// <summary>
    ///     Decay rate to idle
    /// </summary>
    public double FallRate { get; init; } = 0.05;

    /// <summary>
    ///     Trim rate to real consumption under light sustained load (also idle follow-up rate)
    /// </summary>
    public double TrimRate { get; init; } = 0.02;

    /// <summary>
    ///     Trim rate when thermally or current bound
    /// </summary>
    public double LimiterTrimRate { get; init; } = 0.04;

    /// <summary>
    ///     Rise rate multiplier when clocks are already near observed peak (diminishing returns)
    /// </summary>
    public double DiminishingRiseFactor { get; init; } = 0.35;

    /// <summary>
    ///     Frequency / peak frequency ratio considered as near peak
    /// </summary>
    public double NearPeakFrequencyRatio { get; init; } = 0.95;

    #endregion

    #region Following real consumption

    /// <summary>
    ///     Needed power = average power + max(headroom, headroomRatio * average power).
    ///     Sublinear: +2.5 W at 15 W, +7 W at 90 W (linear multiplication wastes tens of watts on desktops)
    /// </summary>
    public double FollowHeadroom { get; init; } = 2.5;

    public double FollowHeadroomRatio { get; init; } = 0.08;

    /// <summary>
    ///     Limiter trim target = average power * ratio + max(offset, offsetRatio * N).
    ///     Value/Limit must stay below the temperature feature power bound ratio (0.95),
    ///     otherwise both features hold each other
    /// </summary>
    public double LimiterTrimRatio { get; init; } = 1.1;

    public double LimiterTrimOffset { get; init; } = 2.0;
    public double LimiterTrimOffsetRatio { get; init; } = 0.01;

    #endregion

    #region Thermal

    /// <summary>
    ///     Temperature limit if sensor is missing
    /// </summary>
    public double FallbackTemperatureLimit { get; init; } = 95;

    /// <summary>
    ///     Temperatures above are treated as sensor fault
    /// </summary>
    public double MaxValidTemperature { get; init; } = 115;

    /// <summary>
    ///     Learned sustainable power is calculated for (limit - margin) °C
    /// </summary>
    public double CoolingTargetMargin { get; init; } = 5;

    /// <summary>
    ///     Learned cooling capability never lowers the ceiling below this ratio of N
    ///     (dynamic thermal trim still works below)
    /// </summary>
    public double MinCoolingCeilingRatio { get; init; } = 0.6;

    /// <summary>
    ///     Use STT APU skin temperature sensor (mobile only)
    /// </summary>
    public bool UseSkinTemperature { get; init; } = true;

    public double SkinBoundMargin { get; init; } = 1.5;
    public double SkinReleaseMargin { get; init; } = 3.0;

    #endregion

    #region Current

    public double TdcBoundRatio { get; init; } = 0.95;
    public double EdcBoundRatio { get; init; } = 0.97;
    public double SocCurrentBoundRatio { get; init; } = 0.95;

    /// <summary>
    ///     EDC is a peak value, must hold for this time to count, s
    /// </summary>
    public double EdcHoldSeconds { get; init; } = 1.0;

    /// <summary>
    ///     Current limits matter only near the power limit (filters broken EDC readings at light load)
    /// </summary>
    public double CurrentMinPowerRatio { get; init; } = 0.6;

    #endregion

    #region Smoothing

    public double PowerSmoothingSeconds { get; init; } = 4.0;
    public double UsageFastSmoothingSeconds { get; init; } = 1.0;
    public double UsageSlowSmoothingSeconds { get; init; } = 8.0;
    public double PeakFrequencyDecaySeconds { get; init; } = 300.0;

    #endregion

    #region STT (dGPU)

    /// <summary>
    ///     dGPU usage % considered as active (STT is not lowered, dGPU keeps its budget)
    /// </summary>
    public double DgpuActiveUsage { get; init; } = 15;

    /// <summary>
    ///     STT ceiling on AC = max(NominalFast * ratio, N * nominalRatio)
    /// </summary>
    public double AcSttFastRatio { get; init; } = 1.2;

    public double AcSttNominalRatio { get; init; } = 1.6;

    #endregion

    #region Emission

    /// <summary>
    ///     Minimum interval between any applies, s
    /// </summary>
    public double MinEmitInterval { get; init; } = 1.5;

    /// <summary>
    ///     Minimum interval before lowering limits, s
    /// </summary>
    public double LowerEmitInterval { get; init; } = 4.0;

    /// <summary>
    ///     Minimum decrease to apply = max(hysteresis, ratio * N), W
    /// </summary>
    public double LowerHysteresis { get; init; } = 2.0;

    public double LowerHysteresisRatio { get; init; } = 0.04;

    #endregion

    #region Efficiency (sweet spot)

    /// <summary>
    ///     Run power sweep calibration to find CPU efficiency sweet spot
    /// </summary>
    public bool CalibrationEnabled { get; init; } = true;

    /// <summary>
    ///     Sweet spot elasticity: (dPerf/Perf) / (dPower/Power). 0.33 = +10% power still gives +3.3% performance.
    ///     0.5 was too strict: -15% power for -7.5% performance is a noticeable loss for users
    /// </summary>
    public double SweetSpotElasticity { get; init; } = 0.33;

    /// <summary>
    ///     Stable heavy load required before calibration, s
    /// </summary>
    public double CalibrationStableSeconds { get; init; } = 10;

    /// <summary>
    ///     Usage required for calibration (fast / slow averages)
    /// </summary>
    public double CalibrationUsage { get; init; } = 0.9;

    public double CalibrationAbortUsage { get; init; } = 0.75;

    /// <summary>
    ///     Per sweep level: settle after limit change, then measure, s
    /// </summary>
    public double CalibrationSettleSeconds { get; init; } = 2.5;

    public double CalibrationMeasureSeconds { get; init; } = 3.0;

    /// <summary>
    ///     Retry after failed calibration / repeat for open-ended sweet spot, s
    /// </summary>
    public double CalibrationRetrySeconds { get; init; } = 600;

    public double CalibrationRepeatSeconds { get; init; } = 1800;

    /// <summary>
    ///     Boost budget recovery speed while at or below sweet spot (budget seconds per second)
    /// </summary>
    public double BoostRecoveryRatio { get; init; } = 0.5;

    #endregion

    #region Diagnostics

    /// <summary>
    ///     CSV sample interval, s
    /// </summary>
    public double TraceIntervalSeconds { get; init; } = 1.0;

    #endregion
}
