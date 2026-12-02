namespace Saku_Overclock.Core.Adaptive.Models;

/// <summary>
///     Recommendation reason
/// </summary>
public enum AdaptiveReason : byte
{
    None = 0,
    Idle,
    BurstIgnored,
    Ramp,
    Hold,
    HoldPowerBound,
    Cooldown,
    Decay,
    SensorFault,
    ThermalBound,
    CurrentBound,
    CoolingBound,
    SweetSpot,
    Calibration,

    /// <summary>
    ///     Undervolt: a level that is being tested for stability
    /// </summary>
    Stability,

    /// <summary>
    ///     Undervolt: rollback to a safe value after an error
    /// </summary>
    Safety
}