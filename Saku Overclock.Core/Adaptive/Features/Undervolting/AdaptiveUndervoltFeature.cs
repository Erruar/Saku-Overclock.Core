using Saku_Overclock.Core.Adaptive.Models;
using Saku_Overclock.Shared.Models;

namespace Saku_Overclock.Core.Adaptive.Features.Undervolting;

/// <summary>
///     Automatic undervolting controls CpuVoltagePerCore, CpuFrequencyPerCore, CpuTemp*, CpuPowerPerCore
/// </summary>
public sealed class AdaptiveUndervoltFeature : AdaptiveFeatureBase
{
    public override string Name => "Automatic undervolting";
 
    public override AdaptiveParameter OwnedParameters => AdaptiveParameter.CpuCurveOptimizerUndervoltingLevel;
 
    protected override void OnEvaluate(in SensorsInformation sensors, double dtSeconds,
        AdaptivePresetRecommendations output)
    {
        // TODO Evaluate Automatic undervolting
    }
}