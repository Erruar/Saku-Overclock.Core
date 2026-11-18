using Saku_Overclock.Core.Adaptive.Models;
using Saku_Overclock.Shared.Models;

namespace Saku_Overclock.Core.Adaptive.Features.BoostDuration;

/// <summary>
///     Turbo boost enhancement controls CpuStapmTimeValue/CpuSlowTimeValue, CpuFrequency*, CpuTemp*
/// </summary>
public sealed class AdaptiveTurboFeature : AdaptiveFeatureBase
{
    public override string Name => "Turbo boost enhancement";
 
    public override AdaptiveParameter OwnedParameters =>
        AdaptiveParameter.CpuBoostTimeSlow | AdaptiveParameter.CpuBoostTimeFast;
 
    protected override void OnEvaluate(in SensorsInformation sensors, double dtSeconds,
        AdaptivePresetRecommendations output)
    {
        // TODO Evaluate Turbo boost enhancement
    }
}