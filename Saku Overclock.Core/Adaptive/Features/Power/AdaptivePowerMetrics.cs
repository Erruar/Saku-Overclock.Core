using Saku_Overclock.Core.Adaptive.Models;

namespace Saku_Overclock.Core.Adaptive.Features.Power;

/// <summary>
///     Snapshot of <see cref="AdaptivePowerFeature" /> state for UI and overlays
/// </summary>
public readonly record struct AdaptivePowerMetrics(
    string State,
    string Source,
    AdaptiveDeviceClass DeviceClass,
    AdaptiveReason Reason,
    AdaptiveThrottleReason Throttle,
    double Target,
    double Floor,
    double Ceiling,
    double Power,
    double AveragePower,
    int LimitSustained,
    int LimitAverage,
    int LimitFast,
    int LimitStt,
    double SweetSpot,
    bool SweetSpotOpen,
    double BoostUsed,
    double BoostBudget,
    int CalibrationLevel,
    double ThermalResistance,
    double ThermalTimeConstant,
    double SustainablePower,
    double BurstPower,
    double IdlePower);
