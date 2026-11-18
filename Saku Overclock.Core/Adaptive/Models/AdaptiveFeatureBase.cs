using Saku_Overclock.Core.Adaptive.Contracts;
using Saku_Overclock.Shared.Models;

namespace Saku_Overclock.Core.Adaptive.Models;

public abstract class AdaptiveFeatureBase : IAdaptiveFeature
{
    private int _requested;
    private bool _active;

    public abstract string Name
    {
        get;
    }

    public abstract AdaptiveParameter OwnedParameters
    {
        get;
    }

    public bool IsRunning => Volatile.Read(ref _requested) == 1;
    public bool IsActive => _active;

    public void Start() => Volatile.Write(ref _requested, 1);
    public void Stop() => Volatile.Write(ref _requested, 0);

    public void Step(in SensorsInformation sensors, double dtSeconds, AdaptivePresetRecommendations output)
    {
        var wanted = IsRunning;
        if (wanted != _active)
        {
            _active = wanted;
            if (wanted)
            {
                OnActivated();
            }
            else
            {
                OnDeactivated();
            }
        }

        if (!_active)
        {
            return; // Feature disabled, no more sensor data
        }

        OnEvaluate(in sensors, dtSeconds, output);
    }

    protected virtual void OnActivated()
    {
    }

    protected virtual void OnDeactivated()
    {
    }

    protected abstract void OnEvaluate(in SensorsInformation sensors, double dtSeconds,
        AdaptivePresetRecommendations output);
}