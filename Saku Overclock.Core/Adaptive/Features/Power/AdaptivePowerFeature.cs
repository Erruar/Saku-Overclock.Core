using Saku_Overclock.Core.Adaptive.Models;
using Saku_Overclock.Shared.Models;

namespace Saku_Overclock.Core.Adaptive.Features.Power;

/// <summary>
///     Smart TDP optimization controls Stapm/Fast/Slow Value+Limit, CpuTemp*, CpuUsage, battery
/// </summary>
public sealed class AdaptivePowerFeature : AdaptiveFeatureBase
{
    public override string Name => "Smart TDP optimization";
 
    public override AdaptiveParameter OwnedParameters =>
        AdaptiveParameter.CpuSustainedPowerLimit
        | AdaptiveParameter.CpuActualPowerLimit
        | AdaptiveParameter.CpuAveragePowerLimit;
 
    protected override void OnEvaluate(in SensorsInformation sensors, double dtSeconds,
        AdaptivePresetRecommendations output)
    {
        // TODO Evaluate Smart TDP optimization
    }
}