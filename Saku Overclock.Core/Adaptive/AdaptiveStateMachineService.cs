using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Saku_Overclock.Core.Adaptive.Contracts;
using Saku_Overclock.Core.Adaptive.Models;
using Saku_Overclock.Core.Contracts;
using Saku_Overclock.Core.Helpers;
using Saku_Overclock.Shared.Models;
using Saku_Overclock.Shared.Models.PresetSettings;

namespace Saku_Overclock.Core.Adaptive;

public sealed class AdaptiveStateMachineService(
    IAdaptiveFeatureHost host,
    IApplyerService applyer,
    ILogger<AdaptiveStateMachineService> logger) : IAdaptiveStateMachineService
{
    private const double TickSeconds = 0.3;
    private const double MaxDtSeconds = 2.0; // после сна/паузы не даём функциям «прыгнуть»
 
    private readonly AdaptivePresetRecommendations _tick = new(); // Tick recommendations
    private readonly AdaptivePresetRecommendations _applied = new(); // Overlapped on preset
    private long _lastTimestamp;
    private long _seenGeneration = -1;
    private bool _dirty;
    private int _applyBusy;
 
    public void Update(in SensorsInformation sensors)
    {
        try
        {
            var now = Stopwatch.GetTimestamp();
            if (_lastTimestamp == 0)
            {
                _lastTimestamp = now;
                return;
            }
 
            var elapsed = Stopwatch.GetElapsedTime(_lastTimestamp, now).TotalSeconds;
            if (elapsed < TickSeconds)
            {
                return;
            }
 
            _lastTimestamp = now;
            var dt = Math.Min(elapsed, MaxDtSeconds);
 
            var basePreset = host.BasePreset;
            if (basePreset is null)
            {
                return;
            }
 
            // User applied preset - rebuild features
            var generation = host.Generation;
            if (generation != _seenGeneration)
            {
                _seenGeneration = generation;
                if (!_applied.IsEmpty) _dirty = true;
            }
 
            _tick.Clear();
            var features = host.Features;
            for (var i = 0; i < features.Length; i++)
            {
                var feature = features[i];
                _tick.BeginFeature(feature.OwnedParameters);
                try
                {
                    feature.Step(in sensors, dt, _tick);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Adaptive feature {Name} failed", feature.Name);
                }
 
                if (!feature.IsActive) // Disable
                    _applied.ClearOwned(feature.OwnedParameters);
            }
 
            if (_applied.MergeFrom(_tick))
                _dirty = true;
 
            if (_dirty && !_applied.IsEmpty)
                TryApply(basePreset, generation);
            else if (_applied.IsEmpty)
                _dirty = false;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Adaptive state machine tick failed");
        }
    }
 
    private void TryApply(Preset basePreset, long generation)
    {
        
        if (Interlocked.CompareExchange(ref _applyBusy, 1, 0) != 0)
            return; // Processing previous apply, retry on next update. _dirty flag persist.
 
        Preset clone;
        try
        {
            clone = PresetCloner.Clone(basePreset);
            if (!WriteRecommendations(clone, _applied))
            {
                Volatile.Write(ref _applyBusy, 0);
                _dirty = false; // Not applying contradiction, wait for next change
                return;
            }
 
            host.MarkIssued(clone);
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _applyBusy, 0);
            logger.LogError(ex, "Failed to build adaptive preset");
            return;
        }
 
        _dirty = false;
        _ = ApplyAsync(clone, generation);
    }
 
    private async Task ApplyAsync(Preset clone, long generation)
    {
        try
        {
            if (host.Generation != generation)
                return; // While cloning, user could change the preset - dont apply outdated
 
            await applyer.ApplyPreset(clone).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Adaptive apply failed");
        }
        finally
        {
            Volatile.Write(ref _applyBusy, 0);
        }
    }
 
    private bool WriteRecommendations(Preset preset, AdaptivePresetRecommendations recs)
    {
        var remaining = (uint)recs.Mask;
        while (remaining != 0)
        {
            var bit = remaining & (~remaining + 1);
            remaining ^= bit;
 
            var parameter = (AdaptiveParameter)bit;
            if (!recs.TryGet(parameter, out var value))
            {
                continue;
            }
 
            ref var option = ref Slot(preset, parameter);
            option.Value = Clamp(parameter, value);
            option.IsEnabled = true; // Manual parameter is disabled by default in Auto mode. Enable it in the clone
        }
 
        return ValidatePowerOrder(preset);
    }
 
    /// <summary>
    ///     Check for inconsistencies. Sustained ≤ Average ≤ Actual
    /// </summary>
    private bool ValidatePowerOrder(Preset preset)
    {
        var c = preset.CpuSettings;
        if (!PairOk(c.CpuSustainedPowerLimit, c.CpuAveragePowerLimit)
            || !PairOk(c.CpuAveragePowerLimit, c.CpuActualPowerLimit)
            || !PairOk(c.CpuSustainedPowerLimit, c.CpuActualPowerLimit))
        {
            logger.LogWarning("Adaptive recommendations rejected: power limits order violated");
            return false;
        }
 
        return true;
 
        static bool PairOk(PresetOption<double> lower, PresetOption<double> upper)
            => !lower.IsEnabled || !upper.IsEnabled || lower.Value <= upper.Value;
    }
 
    private static double Clamp(AdaptiveParameter parameter, double value) => parameter switch
    {
        AdaptiveParameter.CpuMaximumTemperature => Math.Clamp(value, 50, 100),
        AdaptiveParameter.CpuSustainedPowerLimit
            or AdaptiveParameter.CpuActualPowerLimit
            or AdaptiveParameter.CpuAveragePowerLimit => Math.Clamp(value, 1, 300),
        AdaptiveParameter.CpuBoostTimeSlow or AdaptiveParameter.CpuBoostTimeFast => Math.Clamp(value, 0, 1000),
        AdaptiveParameter.CpuCurveOptimizerUndervoltingLevel => Math.Clamp(value, -50, 30),
        _ => value
    };
 
    private static ref PresetOption<double> Slot(Preset p, AdaptiveParameter parameter)
    {
        switch (parameter)
        {
            case AdaptiveParameter.CpuMaximumTemperature:
                return ref p.CpuSettings.CpuMaximumTemperature;
            case AdaptiveParameter.CpuSustainedPowerLimit:
                return ref p.CpuSettings.CpuSustainedPowerLimit;
            case AdaptiveParameter.CpuActualPowerLimit:
                return ref p.CpuSettings.CpuActualPowerLimit;
            case AdaptiveParameter.CpuAveragePowerLimit:
                return ref p.CpuSettings.CpuAveragePowerLimit;
            case AdaptiveParameter.CpuBoostTimeSlow:
                return ref p.CpuSettings.CpuBoostTimeSlow;
            case AdaptiveParameter.CpuBoostTimeFast:
                return ref p.CpuSettings.CpuBoostTimeFast;
            case AdaptiveParameter.CpuCurveOptimizerUndervoltingLevel:
                return ref p.CurveOptimizerOptions.CpuCurveOptimizerUndervoltingLevel;
            default:
                throw new ArgumentOutOfRangeException(nameof(parameter), parameter, null);
        }
    }
}