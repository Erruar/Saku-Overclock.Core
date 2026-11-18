using Saku_Overclock.Core.Adaptive.Models;
using Saku_Overclock.Shared.Models;

namespace Saku_Overclock.Core.Adaptive.Contracts;

public interface IAdaptiveFeature
{
    /// <summary>
    ///     Adaptive feature name
    /// </summary>
    string Name
    {
        get;
    }

    /// <summary>
    ///     Adaptive feature owned parameters
    /// </summary>
    AdaptiveParameter OwnedParameters
    {
        get;
    }

    /// <summary>
    ///     Is adaptive feature running
    /// </summary>
    bool IsRunning
    {
        get;
    }

    /// <summary>
    ///     Is adaptive feature active
    /// </summary>
    bool IsActive
    {
        get;
    }

    /// <summary>
    ///     Enable adaptive feature
    /// </summary>
    void Start();

    /// <summary>
    ///     Disable adaptive feature
    /// </summary>
    void Stop();

    /// <summary>
    ///     Feature data update tick
    /// </summary>
    void Step(in SensorsInformation sensors, double dtSeconds, AdaptivePresetRecommendations output);
}