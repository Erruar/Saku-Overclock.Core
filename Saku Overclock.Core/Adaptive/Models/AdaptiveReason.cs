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
    Calibration
}