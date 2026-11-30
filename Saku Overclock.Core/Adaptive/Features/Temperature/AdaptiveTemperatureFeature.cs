using Saku_Overclock.Core.Adaptive.Models;
using Saku_Overclock.Shared.Models;

namespace Saku_Overclock.Core.Adaptive.Features.Temperature;

/// <summary>
///     Adaptive Temperature Feature controls only CpuMaximumTemperature
///     Idle/Burst → limit to the floor. Sustained → limit to max. Cooldown → hold, lower to calm
/// </summary>
public sealed class AdaptiveTemperatureFeature(AdaptiveTemperatureOptions? options = null) : AdaptiveFeatureBase
{
    private enum LoadState : byte
    {
        Idle,
        Burst,
        Sustained,
        Cooldown
    }
 
    private readonly AdaptiveTemperatureOptions _opt = options ?? new AdaptiveTemperatureOptions();
 
    private LoadState _state;
    private double _limit;
    private double _intensity;
    private double _burstTime; // Load duration
    private double _dipTime; // No burst load time
    private double _lowTime; // No sustained load time 
    private double _holdTime; // Cooldown wait time
    private bool _faulted;
    private bool _hasEmitted;
    private double _lastEmitted;
    private AdaptiveReason _reason;
 
    public override string Name => "Adaptive temperature limit";
    public override AdaptiveParameter OwnedParameters => AdaptiveParameter.CpuMaximumTemperature;
 
    public string DebugState => $"{_state} limit={_limit:F1} load={_intensity:P0}";

    /// <summary>
    ///     Idle, Burst, Sustained, Cooldown
    /// </summary>
    public string StateName => _state.ToString();

    /// <summary>
    ///     Last recommended Tctl limit, °C (0 if nothing recommended yet)
    /// </summary>
    public double CurrentLimit => _hasEmitted ? _lastEmitted : 0;

    /// <summary>
    ///     Smoothed load intensity 0..1
    /// </summary>
    public double Intensity => _intensity;

    public AdaptiveReason LastReason => _reason;
 
    protected override void OnActivated() => ResetState();
 
    protected override void OnDeactivated() => ResetState();
 
    private void ResetState()
    {
        _state = LoadState.Idle;
        _limit = _opt.Floor;
        _intensity = _burstTime = _dipTime = _lowTime = _holdTime = 0;
        _faulted = false;
        _hasEmitted = false;
    }
 
    protected override void OnEvaluate(in SensorsInformation s, double dt, AdaptivePresetRecommendations output)
    {
        var temp = s.CpuTempValue;
        if (!double.IsFinite(temp) || temp <= 0 || temp > _opt.MaxValidTemperature)
        {
            // Sensor failed. Use safe value
            if (!_faulted)
            {
                _faulted = true;
                _hasEmitted = false;
            }
 
            _state = LoadState.Idle;
            _limit = _opt.Floor;
            EmitIfChanged(output, _opt.FallbackTemperature, AdaptiveReason.SensorFault);
            return;
        }
 
        _faulted = false;
 
        var usage = Math.Clamp(s.CpuUsage / 100.0, 0, 1); // TODO: проверь шкалу CpuUsage (0..100?)
        var slowRatio = s.CpuSlowLimit > 0 ? s.CpuSlowValue / s.CpuSlowLimit : 0;
        var raw = Math.Clamp(Math.Max(usage, slowRatio), 0, 1);
        var alpha = 1.0 - Math.Exp(-dt / _opt.SmoothingSeconds);
        _intensity += (raw - _intensity) * alpha;
 
        var high = _intensity > _opt.IntensityHigh;
        var low = _intensity < _opt.IntensityLow;
        var powerBound = IsPowerBound(in s);
        var tempBound = s.CpuTempLimit > 0 && temp >= s.CpuTempLimit - _opt.TempBoundMargin;
 
        var reason = AdaptiveReason.Idle;
        switch (_state)
        {
            case LoadState.Idle:
                _limit = _opt.Floor;
                if (high)
                {
                    _state = LoadState.Burst;
                    _burstTime = _dipTime = 0;
                }
 
                break;
 
            case LoadState.Burst:
                _limit = _opt.Floor;
                reason = AdaptiveReason.BurstIgnored;
                if (high)
                {
                    _burstTime += dt;
                    _dipTime = 0;
                    if (_burstTime >= _opt.SustainedAfterSeconds)
                    {
                        _state = LoadState.Sustained;
                        _lowTime = 0;
                    }
                }
                else
                {
                    _dipTime += dt;
                    if (_dipTime > _opt.DipToleranceSeconds)
                    {
                        _state = LoadState.Idle; 
                    }
                }
 
                break;
 
            case LoadState.Sustained:
                if (low)
                {
                    _lowTime += dt;
                    if (_lowTime >= _opt.CooldownDebounceSeconds)
                    {
                        _state = LoadState.Cooldown;
                        _holdTime = 0;
                    }
                }
                else
                {
                    _lowTime = 0;
                }
 
                if (tempBound && !powerBound && temp < _opt.Ceiling - _opt.FreezeMargin)
                {
                    _limit = Math.Min(_opt.Ceiling, _limit + _opt.RiseRate * dt);
                    reason = AdaptiveReason.Ramp;
                }
                else
                {
                    reason = powerBound ? AdaptiveReason.HoldPowerBound : AdaptiveReason.Hold;
                }
 
                break;
 
            case LoadState.Cooldown:
                if (high)
                {
                    _state = LoadState.Sustained; 
                    _lowTime = 0;
                    reason = AdaptiveReason.Hold;
                    break;
                }
 
                _holdTime += dt;
                if (_holdTime < _opt.CooldownHoldSeconds)
                {
                    reason = AdaptiveReason.Cooldown;
                }
                else
                {
                    _limit = Math.Max(_opt.Floor, _limit - _opt.FallRate * dt);
                    reason = AdaptiveReason.Decay;
                    if (_limit <= _opt.Floor)
                    {
                        _state = LoadState.Idle;
                    }
                }
 
                break;
        }
 
        EmitIfChanged(output, _limit, reason);
    }
 
    private bool IsPowerBound(in SensorsInformation s)
    {
        var r = _opt.PowerBoundRatio;
        return (s.CpuStapmLimit > 0 && s.CpuStapmValue >= r * s.CpuStapmLimit)
               || (s.CpuFastLimit > 0 && s.CpuFastValue >= r * s.CpuFastLimit)
               || (s.CpuSlowLimit > 0 && s.CpuSlowValue >= r * s.CpuSlowLimit);
    }
 
    /// <summary>
    ///    Recommend using only round degree values, only when shift >= hysteresis
    /// </summary>
    private void EmitIfChanged(AdaptivePresetRecommendations output, double value, AdaptiveReason reason)
    {
        _reason = reason;
        var rounded = Math.Round(value);
        if (_hasEmitted && Math.Abs(rounded - _lastEmitted) < _opt.Hysteresis)
        {
            return;
        }
 
        output.Set(AdaptiveParameter.CpuMaximumTemperature, rounded, reason);
        _lastEmitted = rounded;
        _hasEmitted = true;
    }
}