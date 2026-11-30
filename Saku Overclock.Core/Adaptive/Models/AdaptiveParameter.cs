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
    LaptopPowerLimit = 1 << 7
}