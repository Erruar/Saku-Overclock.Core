namespace Saku_Overclock.Core.Adaptive.Features.BoostDuration;

public sealed class AdaptiveTurboOptions
{
    /// <summary>
    ///     Vendor times observation before the first recommendation, s (nothing is sent meanwhile)
    /// </summary>
    public double ObserveSeconds { get; init; } = 10;

    /// <summary>
    ///     Vendor time is static when it changes less than this during observation, s
    /// </summary>
    public double StaticTolerance { get; init; } = 0.5;

    /// <summary>
    ///     Cooling score = sustainable power at (Tctl - margin) / nominal power. Margin, °C
    /// </summary>
    public double CoolingTargetMargin { get; init; } = 5;

    /// <summary>
    ///     Cooling score with no slow time extension (and below)
    /// </summary>
    public double PoorCoolingScore { get; init; } = 0.8;

    /// <summary>
    ///     Cooling score with maximal slow time extension (and above)
    /// </summary>
    public double GoodCoolingScore { get; init; } = 1.3;

    /// <summary>
    ///     Slow time multiplier for good cooling
    /// </summary>
    public double MaxSlowExtension { get; init; } = 1.5;

    /// <summary>
    ///     Thermal time constant below which the fast time is shortened, s (fast heating cooler)
    /// </summary>
    public double FastHeatingTau { get; init; } = 15;

    /// <summary>
    ///     Fast time for fast heating coolers, s
    /// </summary>
    public double FastHeatingFastTime { get; init; } = 3;

    public double FallbackTemperatureLimit { get; init; } = 95;
}
