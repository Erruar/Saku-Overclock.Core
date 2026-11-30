namespace Saku_Overclock.Core.Adaptive.Features.Power;

/// <summary>
///     Form factor priors. Power ratios are relative to nominal sustained power (N), rates are N per second,
///     so the same logic works for 8 W tablets and 160 W desktops.
///     Cooling quality is not known in advance, compact classes start conservative and earn boost
///     only with real thermal headroom (see <see cref="BoostHeadroom" />) and learned thermal model
/// </summary>
public sealed record AdaptiveDeviceProfile
{
    // Floor is learned from idle power and limited to [MinFloorRatio..FloorRatio] * N
    public double MinFloorRatio { get; init; }
    public double BatteryMinFloorRatio { get; init; }

    /// <summary>
    ///     How long sustained power may stay above the learned sweet spot, s (PL2-like window).
    ///     Short heavy tasks get full power, long ones converge to the efficient point. Halved on battery
    /// </summary>
    public double BoostBudgetSeconds { get; init; }

    // AC envelope
    public double AcFloorRatio { get; init; }
    public double AcCeilingRatio { get; init; }
    public double AcFastCeilingRatio { get; init; }

    // Battery envelope
    public double BatteryFloorRatio { get; init; }
    public double BatteryCeilingRatio { get; init; }
    public double BatteryFastCeilingRatio { get; init; }

    // Low battery envelope
    public double LowBatteryFloorRatio { get; init; }
    public double LowBatteryCeilingRatio { get; init; }
    public double LowBatteryFastCeilingRatio { get; init; }

    /// <summary>
    ///     Absolute minimum sustained power, W
    /// </summary>
    public double AbsoluteMinPower { get; init; }

    // Fast = sustained * ratio
    public double IdleFastRatio { get; init; }
    public double LoadFastRatio { get; init; }
    public double BatteryIdleFastRatio { get; init; }
    public double BatteryLoadFastRatio { get; init; }

    // Rates, N per second
    public double AcRiseRate { get; init; }
    public double BatteryRiseRate { get; init; }

    // Load confirmation, s
    public double AcConfirmSeconds { get; init; }
    public double BatteryConfirmSeconds { get; init; }

    /// <summary>
    ///     Thermal bound margin °C (temp >= limit - margin)
    /// </summary>
    public double ThermalBoundMargin { get; init; }

    /// <summary>
    ///     Thermal release margin °C
    /// </summary>
    public double ThermalReleaseMargin { get; init; }

    /// <summary>
    ///     Temperature prediction horizon, s. Compact coolers heat up fast
    /// </summary>
    public double PredictHorizonSeconds { get; init; }

    /// <summary>
    ///     Required temperature headroom °C to rise above nominal power (earned boost)
    /// </summary>
    public double BoostHeadroom { get; init; }

    /// <summary>
    ///     Rise above nominal is allowed only with confident thermal model (passive devices)
    /// </summary>
    public bool BoostRequiresThermalModel { get; init; }

    public static AdaptiveDeviceProfile For(AdaptiveDeviceClass deviceClass) => deviceClass switch
    {
        AdaptiveDeviceClass.Desktop => Desktop,
        AdaptiveDeviceClass.Nettop => Nettop,
        AdaptiveDeviceClass.Handheld => Handheld,
        AdaptiveDeviceClass.Tablet => Tablet,
        _ => Laptop
    };

    /// <summary>
    ///     Desktop: never above stock PPT, saves power and fan noise on spikes and light load
    /// </summary>
    public static readonly AdaptiveDeviceProfile Desktop = new()
    {
        MinFloorRatio = 0.2, BatteryMinFloorRatio = 0.2, BoostBudgetSeconds = 120,
        AcFloorRatio = 0.45, AcCeilingRatio = 1.0, AcFastCeilingRatio = 1.0,
        BatteryFloorRatio = 0.45, BatteryCeilingRatio = 1.0, BatteryFastCeilingRatio = 1.0,
        LowBatteryFloorRatio = 0.45, LowBatteryCeilingRatio = 1.0, LowBatteryFastCeilingRatio = 1.0,
        AbsoluteMinPower = 45,
        IdleFastRatio = 1.0, LoadFastRatio = 1.0, BatteryIdleFastRatio = 1.0, BatteryLoadFastRatio = 1.0,
        AcRiseRate = 0.12, BatteryRiseRate = 0.12,
        AcConfirmSeconds = 1.5, BatteryConfirmSeconds = 1.5,
        ThermalBoundMargin = 3, ThermalReleaseMargin = 6,
        PredictHorizonSeconds = 3, BoostHeadroom = 10, BoostRequiresThermalModel = false
    };

    public static readonly AdaptiveDeviceProfile Laptop = new()
    {
        MinFloorRatio = 0.55, BatteryMinFloorRatio = 0.4, BoostBudgetSeconds = 60,
        AcFloorRatio = 0.7, AcCeilingRatio = 1.3, AcFastCeilingRatio = 2.0,
        BatteryFloorRatio = 0.5, BatteryCeilingRatio = 0.9, BatteryFastCeilingRatio = 1.1,
        LowBatteryFloorRatio = 0.4, LowBatteryCeilingRatio = 0.7, LowBatteryFastCeilingRatio = 0.85,
        AbsoluteMinPower = 6,
        IdleFastRatio = 1.15, LoadFastRatio = 1.3, BatteryIdleFastRatio = 1.05, BatteryLoadFastRatio = 1.15,
        AcRiseRate = 0.12, BatteryRiseRate = 0.05,
        AcConfirmSeconds = 2, BatteryConfirmSeconds = 4,
        ThermalBoundMargin = 2.5, ThermalReleaseMargin = 5,
        PredictHorizonSeconds = 3, BoostHeadroom = 10, BoostRequiresThermalModel = false
    };

    /// <summary>
    ///     Mini PC: always on AC, but small cooler, often loud
    /// </summary>
    public static readonly AdaptiveDeviceProfile Nettop = Laptop with
    {
        AcCeilingRatio = 1.2, AcFastCeilingRatio = 1.6,
        LoadFastRatio = 1.25,
        AcRiseRate = 0.08,
        ThermalBoundMargin = 4, ThermalReleaseMargin = 7,
        PredictHorizonSeconds = 4, BoostHeadroom = 12
    };

    /// <summary>
    ///     Handheld: tiny fan, skin temperature matters, battery is the main use case
    /// </summary>
    public static readonly AdaptiveDeviceProfile Handheld = Laptop with
    {
        MinFloorRatio = 0.45, BatteryMinFloorRatio = 0.35, BoostBudgetSeconds = 30,
        AcFloorRatio = 0.6, AcCeilingRatio = 1.15, AcFastCeilingRatio = 1.4,
        BatteryFloorRatio = 0.45, BatteryCeilingRatio = 0.9, BatteryFastCeilingRatio = 1.05,
        LowBatteryFloorRatio = 0.35,
        AbsoluteMinPower = 4,
        IdleFastRatio = 1.1, LoadFastRatio = 1.2,
        AcRiseRate = 0.08, BatteryRiseRate = 0.04,
        AcConfirmSeconds = 2.5,
        ThermalBoundMargin = 5, ThermalReleaseMargin = 8,
        PredictHorizonSeconds = 5, BoostHeadroom = 15
    };

    /// <summary>
    ///     Tablet: often passive. No boost until cooling is measured
    /// </summary>
    public static readonly AdaptiveDeviceProfile Tablet = Laptop with
    {
        MinFloorRatio = 0.45, BatteryMinFloorRatio = 0.35, BoostBudgetSeconds = 20,
        AcFloorRatio = 0.6, AcCeilingRatio = 1.0, AcFastCeilingRatio = 1.25,
        BatteryFloorRatio = 0.45, BatteryCeilingRatio = 0.85, BatteryFastCeilingRatio = 1.0,
        LowBatteryFloorRatio = 0.35, LowBatteryCeilingRatio = 0.65, LowBatteryFastCeilingRatio = 0.8,
        AbsoluteMinPower = 4,
        IdleFastRatio = 1.05, LoadFastRatio = 1.15,
        AcRiseRate = 0.05, BatteryRiseRate = 0.03,
        ThermalBoundMargin = 8, ThermalReleaseMargin = 12,
        PredictHorizonSeconds = 6, BoostHeadroom = 20, BoostRequiresThermalModel = true
    };
}
