namespace Saku_Overclock.Core.Adaptive.Features.Power;

/// <summary>
///     What currently limits the CPU. Power reasons mean "wants more power",
///     thermal and current reasons mean "more power limit is useless"
/// </summary>
[Flags]
public enum AdaptiveThrottleReason : ushort
{
    None = 0,

    /// <summary>
    ///     Fast limit (mobile) or PPT (desktop)
    /// </summary>
    PowerFast = 1 << 0,
    PowerAverage = 1 << 1,
    PowerSustained = 1 << 2,

    /// <summary>
    ///     Tctl limit reached
    /// </summary>
    Thermal = 1 << 3,

    /// <summary>
    ///     Tctl limit will be reached soon (temperature slope)
    /// </summary>
    ThermalPredicted = 1 << 4,

    /// <summary>
    ///     Skin (STT APU) temperature limit reached
    /// </summary>
    Skin = 1 << 5,

    CurrentTdc = 1 << 6,
    CurrentEdc = 1 << 7,
    SocCurrent = 1 << 8,

    /// <summary>
    ///     Learned cooler capability reached
    /// </summary>
    Cooling = 1 << 9,

    Power = PowerFast | PowerAverage | PowerSustained,
    Current = CurrentTdc | CurrentEdc | SocCurrent,
    Heat = Thermal | Skin
}
