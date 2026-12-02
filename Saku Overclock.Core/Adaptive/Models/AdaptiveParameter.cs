namespace Saku_Overclock.Core.Adaptive.Models;

/// <summary>
///     Preset parameters that can be controlled by adaptive functions.
///     One bit = one parameter. Each function declares a mask of the parameters
///     overlapping of masks between two functions is prohibited. (check when creating <see cref="AdaptiveFeatureHost" />).
/// </summary>
[Flags]
public enum AdaptiveParameter : uint
{
    None = 0,

    // Temperature
    CpuMaximumTemperature = 1 << 0,

    // TDP
    CpuSustainedPowerLimit = 1 << 1,
    CpuActualPowerLimit = 1 << 2,
    CpuAveragePowerLimit = 1 << 3,

    // Turbo
    CpuBoostTimeSlow = 1 << 4,
    CpuBoostTimeFast = 1 << 5,

    // Undervolting
    CpuCurveOptimizerUndervoltingLevel = 1 << 6,

    // TDP (STT, shared with dGPU)
    LaptopPowerLimit = 1 << 7,

    // Undervolting per core: physical slot = CCD * 8 + core (same as CurveOptimizerCores in the preset)
    CurveOptimizerSlot0 = 1 << 8,
    CurveOptimizerSlot15 = 1u << 23,
    CurveOptimizerSlots = 0xFFFFu << 8
}

public static class AdaptiveParameterExtensions
{
    public const int CurveOptimizerSlotCount = 16;

    public static AdaptiveParameter CurveOptimizerSlot(int slot) =>
        slot is >= 0 and < CurveOptimizerSlotCount
            ? (AdaptiveParameter)(1u << (8 + slot))
            : throw new ArgumentOutOfRangeException(nameof(slot));

    /// <returns>Slot index, -1 if the parameter is not a per core Curve Optimizer slot</returns>
    public static int CurveOptimizerSlotIndex(this AdaptiveParameter parameter)
    {
        var bits = (uint)parameter;
        if ((parameter & AdaptiveParameter.CurveOptimizerSlots) != parameter || bits == 0 || (bits & (bits - 1)) != 0)
        {
            return -1;
        }

        return System.Numerics.BitOperations.TrailingZeroCount(bits) - 8;
    }
}
