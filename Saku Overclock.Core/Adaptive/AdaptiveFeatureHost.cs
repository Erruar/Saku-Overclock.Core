using Saku_Overclock.Core.Adaptive.Contracts;
using Saku_Overclock.Core.Adaptive.Features.BoostDuration;
using Saku_Overclock.Core.Adaptive.Features.Power;
using Saku_Overclock.Core.Adaptive.Features.Temperature;
using Saku_Overclock.Core.Adaptive.Features.Undervolting;
using Saku_Overclock.Core.Adaptive.Models;
using Saku_Overclock.Shared.Models;

namespace Saku_Overclock.Core.Adaptive;

public sealed class AdaptiveFeatureHost : IAdaptiveFeatureHost
{
    private Preset? _basePreset;
    private Preset? _issued;
    private long _generation;

    public AdaptiveFeatureHost()
    {
        Temperature = new AdaptiveTemperatureFeature();
        Power = new AdaptivePowerFeature();
        Turbo = new AdaptiveTurboFeature();
        Undervolt = new AdaptiveUndervoltFeature();
        Features = [Temperature, Power, Turbo, Undervolt];

        // Options do not overlap
        var seen = AdaptiveParameter.None;
        foreach (var feature in Features)
        {
            if ((seen & feature.OwnedParameters) != 0)
            {
                throw new InvalidOperationException(
                    $"Adaptive feature '{feature.Name}' owns an already owned parameter");
            }

            seen |= feature.OwnedParameters;
        }
    }

    public AdaptiveTemperatureFeature Temperature
    {
        get;
    }

    public AdaptivePowerFeature Power
    {
        get;
    }

    public AdaptiveTurboFeature Turbo
    {
        get;
    }

    public AdaptiveUndervoltFeature Undervolt
    {
        get;
    }

    public IAdaptiveFeature[] Features
    {
        get;
    }

    public Preset? BasePreset => Volatile.Read(ref _basePreset);
    public long Generation => Interlocked.Read(ref _generation);

    public void Configure(Preset preset)
    {
        // Own clone (or preset reapply on timer), not changing base feature
        if (!ReferenceEquals(preset, Volatile.Read(ref _issued)) && !ReferenceEquals(preset, _basePreset))
        {
            Volatile.Write(ref _basePreset, preset);
            Interlocked.Increment(ref _generation);
        }

        Switch(Temperature, preset.CpuSettings.AutomaticTemperatureManagement.IsEnabled);
        Switch(Power, preset.CpuSettings.AutomaticPowerManagement.IsEnabled);
        Switch(Turbo, preset.CpuSettings.AutomaticTurboManagement.IsEnabled);
        Switch(Undervolt, preset.CurveOptimizerOptions.AutomaticCurveOptimizerManagement.IsEnabled);
    }

    public void MarkIssued(Preset clone) => Volatile.Write(ref _issued, clone);

    private static void Switch(IAdaptiveFeature feature, bool enabled)
    {
        if (enabled)
            feature.Start();
        else
            feature.Stop();
    }
}