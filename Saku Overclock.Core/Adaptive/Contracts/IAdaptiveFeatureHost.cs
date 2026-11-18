using Saku_Overclock.Core.Adaptive.Features.BoostDuration;
using Saku_Overclock.Core.Adaptive.Features.Power;
using Saku_Overclock.Core.Adaptive.Features.Temperature;
using Saku_Overclock.Core.Adaptive.Features.Undervolting;
using Saku_Overclock.Shared.Models;

namespace Saku_Overclock.Core.Adaptive.Contracts;

/// <summary>
///     Adaptive features host
/// </summary>
public interface IAdaptiveFeatureHost
{
    AdaptiveTemperatureFeature Temperature { get; }
    AdaptivePowerFeature Power { get; }
    AdaptiveTurboFeature Turbo { get; }
    AdaptiveUndervoltFeature Undervolt { get; }
 
    IAdaptiveFeature[] Features { get; }
 
    /// <summary>
    ///     Last applied user preset
    /// </summary>
    Preset? BasePreset { get; }
 
    /// <summary>
    ///     Chenging on user preset change
    /// </summary>
    long Generation { get; }
 
    /// <summary>
    ///     Manage adaptive functions by preset flags
    /// </summary>
    void Configure(Preset preset);
 
    /// <summary>
    ///     Marks a clone that applies itself, Configure does not mistake it for a user selection
    /// </summary>
    void MarkIssued(Preset clone);
}