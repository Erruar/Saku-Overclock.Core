using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Saku_Overclock.Core.Adaptive.Models;
using Saku_Overclock.Core.Helpers;
using Saku_Overclock.Shared.Models;

namespace Saku_Overclock.Core.Adaptive.Features.Power;

/// <summary>
///     Smart TDP optimization controls STAPM / Fast / Slow and STT limits on mobile, PPT on desktop.
///     <para>
///         Sustained power target (T) follows real demand inside the envelope [floor..ceiling]:
///         Idle → T near learned idle power, short useless spikes are capped.
///         Burst → power bound, but not confirmed yet, limits are held (spike ignored).
///         Sustained → step to sweet spot (or nominal), ramp while power bound, trim to real consumption otherwise.
///         Cooldown → hold limits for the next burst, then decay to idle.
///     </para>
///     <para>
///         Efficiency: CPU sweet spot is found by a short power sweep (<see cref="AdaptiveEfficiencyProfiler" />)
///         and stored in the preset. Above it the CPU may stay only for a boost budget (PL2-like window):
///         short heavy tasks get full power, long ones converge to the efficient point.
///         Cooling capability is learned by <see cref="AdaptiveThermalModel" />.
///     </para>
///     <para>
///         Raising the power limit is useless when something else limits the CPU: Tctl, skin temperature,
///         VRM current or the cooler itself. Then T is frozen and kept just above consumption,
///         so other features (temperature) are never blocked.
///     </para>
/// </summary>
public sealed class AdaptivePowerFeature : AdaptiveFeatureBase
{
    /// <summary>
    ///     Default <c>PresetCpuSettings.AutomaticPowerManagement</c> value: nothing learned yet
    /// </summary>
    public const double UnsetStoredValue = 50;

    private enum LoadState : byte
    {
        Idle,
        Burst,
        Sustained,
        Cooldown
    }

    private enum PowerSource : byte
    {
        Ac,
        Battery,
        LowBattery
    }

    /// <summary>
    ///     Learned results are written at most this often (and right after a calibration or on deactivation), s
    /// </summary>
    private const double StoreSaveSeconds = 60;

    private readonly AdaptivePowerOptions _opt;
    private readonly ILogger? _logger;
    private readonly AdaptivePowerTrace? _trace;
    private readonly AdaptiveThermalModel _thermal = new();
    private readonly AdaptiveEfficiencyProfiler _profiler = new();
    private readonly StringBuilder _line = new(384);

    // Learned results between sessions
    private readonly string? _storePath;
    private readonly Lock _storeLock = new();
    private AdaptivePowerStore? _store;
    private AdaptiveThermalModel.State _savedThermal;
    private bool _storeDirty;
    private double _sinceSave;
    private double _storedFileSweetSpot = double.NaN;
    private bool _storedFileSweetSpotOpen;

    private AdaptivePowerPlatformInfo? _platform;
    private AdaptivePowerPlatformInfo? _envelopeSource;
    private AdaptivePowerEnvelope _envelope;
    private AdaptiveDeviceClass _deviceClass = AdaptiveDeviceClass.Unknown;
    private AdaptiveDeviceProfile _profile = AdaptiveDeviceProfile.Laptop;

    private LoadState _state;
    private PowerSource _source;
    private bool _initialized;
    private double _target; // Sustained power target, W

    private double _power;
    private double _avgPower;
    private double _usage;
    private double _usageFast;
    private double _usageSlow;
    private double _socPower;
    private double _dgpuUsage;
    private double _peakFrequency;
    private double _lastFrequency;
    private double _peakApuFrequency;
    private double _lastApuFrequency;
    private double _temp = double.NaN;
    private double _tempLimit;
    private double _skin = double.NaN;

    private double _burstTime; // Power bound duration
    private double _dipTime; // No power bound time in Burst
    private double _lowTime; // Quiet time in Sustained
    private double _holdTime; // Cooldown wait time
    private double _edcTime; // EDC bound duration
    private bool _thermalBound;
    private bool _skinBound;
    private bool _faulted;
    private AdaptiveThrottleReason _throttle;
    private AdaptiveThrottleReason _loggedThrottle;
    private AdaptiveReason _reason;
    private double _floor;
    private double _ceiling;
    private double _sustainable = double.PositiveInfinity;
    private double _loggedResistance = double.NaN;

    // Efficiency
    private double _sweetSpot = double.NaN;
    private bool _sweetSpotOpen;
    private int _sweetSpotVersion;
    private double _storedCandidate = double.NaN; // Written by Configure thread
    private double _boostUsed;
    private double _boostBudget;
    private double _burstPower = double.PositiveInfinity;
    private double _heavySteadyTime;
    private double _calibrationCooldown;
    private double _calibrationRestore;
    private int _calibrationLevel = -1;

    private bool _hasEmitted;
    private bool _forceEmit;
    private double _sinceEmit;
    private double _sinceTrace;
    private int _lastStapm;
    private int _lastSlow;
    private int _lastFast;
    private int _lastStt;

    /// <param name="options">Tuning</param>
    /// <param name="logger">Service log</param>
    /// <param name="trace">CSV / event trace</param>
    /// <param name="storePath">File of the learned results (<see cref="AdaptivePowerStore" />), null to learn every session</param>
    public AdaptivePowerFeature(AdaptivePowerOptions? options = null, ILogger? logger = null,
        AdaptivePowerTrace? trace = null, string? storePath = null)
    {
        _opt = options ?? new AdaptivePowerOptions();
        _logger = logger;
        _trace = trace;
        _storePath = storePath;
        _thermal.SampleAccepted += OnThermalSample;
    }

    public override string Name => "Smart TDP optimization";

    public override AdaptiveParameter OwnedParameters =>
        AdaptiveParameter.CpuSustainedPowerLimit
        | AdaptiveParameter.CpuActualPowerLimit
        | AdaptiveParameter.CpuAveragePowerLimit
        | AdaptiveParameter.LaptopPowerLimit;

    public AdaptiveThrottleReason ThrottleReasons => _throttle;
    public AdaptiveDeviceClass DeviceClass => _deviceClass;
    public AdaptiveThermalModel ThermalModel => _thermal;

    /// <summary>
    ///     Learned CPU sweet spot, W (NaN if unknown)
    /// </summary>
    public double SweetSpot => _sweetSpot;

    /// <summary>
    ///     Incremented on every new calibration result (persistence trigger)
    /// </summary>
    public int SweetSpotVersion => Volatile.Read(ref _sweetSpotVersion);

    /// <summary>
    ///     Sweet spot value to store in the preset: 0.5 W steps, never equal to <see cref="UnsetStoredValue" />
    /// </summary>
    public double PersistableSweetSpot
    {
        get
        {
            var value = Volatile.Read(ref _sweetSpot);
            if (!double.IsFinite(value))
            {
                return double.NaN;
            }

            value = Math.Round(value * 2) / 2;
            return Math.Abs(value - UnsetStoredValue) < 0.01 ? value + 0.5 : value;
        }
    }

    public string DebugState => string.Create(CultureInfo.InvariantCulture,
        $"{_state} {_source} {_deviceClass} T={_target:F1}W [{_floor:F0}..{_ceiling:F0}] avg={_avgPower:F1}W " +
        $"load={_usageFast:P0}/{_usageSlow:P0} throttle={_throttle} R={_thermal.Resistance:F2} " +
        $"sweet={_sweetSpot:F1}{(_sweetSpotOpen ? "+" : "")} boost={_boostUsed:F0}s " +
        $"emitted={_lastStapm}/{_lastSlow}/{_lastFast}/{_lastStt}");

    /// <summary>
    ///     Snapshot for UI and overlays. Called on the sensors thread right after the adaptive tick
    /// </summary>
    public AdaptivePowerMetrics GetMetrics() => new(
        _state.ToString(),
        _source.ToString(),
        _deviceClass,
        _reason,
        _throttle,
        _target,
        _floor,
        _ceiling,
        _power,
        _avgPower,
        _lastStapm,
        _lastSlow,
        _lastFast,
        _lastStt,
        _sweetSpot,
        _sweetSpotOpen,
        _boostUsed,
        _boostBudget,
        _profiler.IsRunning ? _profiler.Level : -1,
        _thermal.Resistance,
        _thermal.TimeConstant,
        _sustainable,
        _burstPower,
        _thermal.IdlePower);

    /// <summary>
    ///     Learned thermal time constant, s. NaN while the feature is inactive or τ is not learned yet
    /// </summary>
    public double LearnedTimeConstant => IsActive && _thermal.IsDynamicConfident ? _thermal.TimeConstant : double.NaN;

    /// <summary>
    ///     Called by the service once, before feature activation
    /// </summary>
    public void SetPlatformInfo(AdaptivePowerPlatformInfo info) => Volatile.Write(ref _platform, info);

    /// <summary>
    ///     Sweet spot stored in the applied preset (<c>AutomaticPowerManagement.Value</c>).
    ///     Used only if nothing was learned in this session and the value is plausible for the platform
    /// </summary>
    public void SetStoredSweetSpot(double value) => Volatile.Write(ref _storedCandidate, value);

    protected override void OnActivated()
    {
        ResetState();
        Event("Activated");
    }

    protected override void OnDeactivated()
    {
        SaveLearned();
        ResetState();
        Event("Deactivated");
        _trace?.Flush();
    }

    /// <summary>
    ///     Learned thermal model, sweet spot and platform survive deactivation (it is the same hardware)
    /// </summary>
    private void ResetState()
    {
        _state = LoadState.Idle;
        _source = PowerSource.Ac;
        _initialized = false;
        _avgPower = _usage = _usageFast = _usageSlow = _socPower = _dgpuUsage = _peakFrequency = 0;
        _burstTime = _dipTime = _lowTime = _holdTime = _edcTime = 0;
        _thermalBound = _skinBound = false;
        _faulted = false;
        _throttle = _loggedThrottle = AdaptiveThrottleReason.None;
        _boostUsed = _heavySteadyTime = 0;
        _profiler.Abort();
        _calibrationLevel = -1;
        _hasEmitted = false;
        _forceEmit = false;
        _sinceEmit = 0;
        _sinceTrace = double.MaxValue;
    }

    protected override void OnEvaluate(in SensorsInformation s, double dt, AdaptivePresetRecommendations output)
    {
        var platform = Volatile.Read(ref _platform);
        if (platform is null)
        {
            return; // Platform not reported yet, nothing safe to recommend
        }

        if (!ReferenceEquals(platform, _envelopeSource))
        {
            _envelopeSource = platform;
            _envelope = AdaptivePowerEnvelope.Build(platform);
            _thermal.Reset();
            _sweetSpot = double.NaN;
            _sweetSpotOpen = false;
            _initialized = false;
            _deviceClass = AdaptiveDeviceClass.Unknown;
            LogPlatform(platform, in _envelope);
            LoadLearned(platform);
        }

        if (!_envelope.IsSupported)
        {
            return;
        }

        var env = _envelope;
        ResolveDeviceClass(in s, platform);
        AdoptStoredSweetSpot(in env);
        _sinceEmit += dt;
        _sinceTrace += dt;
        _calibrationCooldown -= dt;

        var source = DetectSource(in s);
        if (source != _source)
        {
            Event($"Power source {_source} -> {source}");
            _source = source;
            _forceEmit = true; // AC <-> battery must be applied immediately
        }

        _temp = ReadTemperature(s.CpuTempValue);
        _tempLimit = s.CpuTempLimit is > 30 and < 120 ? s.CpuTempLimit : _opt.FallbackTemperatureLimit;

        var power = ReadPower(in s, in env);
        if (power <= 0)
        {
            // Power sensors failed. Use nominal limits
            if (!_faulted)
            {
                _faulted = true;
                _forceEmit = true;
                Event(string.Create(CultureInfo.InvariantCulture,
                    $"Power sensors unavailable, nominal limits. Raw stapm {s.CpuStapmValue:F1}/{s.CpuStapmLimit:F1} " +
                    $"fast {s.CpuFastValue:F1}/{s.CpuFastLimit:F1} slow {s.CpuSlowValue:F1}/{s.CpuSlowLimit:F1} " +
                    $"temp {s.CpuTempValue:F1}/{s.CpuTempLimit:F1} usage {s.CpuUsage:F0}"));
            }

            AbortCalibration("sensor fault");
            (_floor, _ceiling, _) = Limits(in env, source);
            _state = LoadState.Idle;
            _target = Math.Clamp(env.Nominal, _floor, _ceiling);
            _initialized = false;
            Recommend(in s, in env, output, AdaptiveReason.SensorFault, dt);
            return;
        }

        if (_faulted)
        {
            _faulted = false;
            _forceEmit = true;
            Event("Power sensors restored");
        }

        _power = power;
        UpdateSmoothing(in s, power, dt);

        var (floor, ceiling, _) = Limits(in env, source);
        if (!_initialized)
        {
            _initialized = true;
            _state = LoadState.Idle;
            _avgPower = power;
            _target = Math.Clamp(env.Nominal, floor, ceiling); // Start from nominal and decay, no sudden drop
        }

        _throttle = DetectThrottle(in s, in env, power, dt);
        var atLimit = (_throttle & AdaptiveThrottleReason.Power) != 0;

        // At the limit AND doing real work. Idle noise right under an idle-level limit is not demand
        var working = _usageFast >= _opt.DemandMinUsage || IsGpuBusy(in s);
        var powerBound = atLimit && working;

        var calm = _state == LoadState.Idle && !powerBound && _usageSlow < _opt.UsageLow;
        _thermal.Update(_temp, _avgPower, power, dt, calm, _state == LoadState.Sustained);

        var n = env.Nominal;
        var limiterOffset = Math.Max(_opt.LimiterTrimOffset, _opt.LimiterTrimOffsetRatio * n);

        // Learned cooling capability: limit above what the cooler holds at Tctl only produces heat.
        // Ceiling keeps the same headroom as limiter trim, so consumption stays below power bound
        _sustainable = double.IsFinite(_temp)
            ? _thermal.SustainablePower(_tempLimit - _opt.CoolingTargetMargin)
            : double.PositiveInfinity;
        if (double.IsFinite(_sustainable))
        {
            var coolingCeiling = Math.Max(floor, Math.Max(_sustainable * _opt.LimiterTrimRatio + limiterOffset,
                n * _opt.MinCoolingCeilingRatio));
            if (coolingCeiling < ceiling)
            {
                ceiling = coolingCeiling;
                if (_target >= ceiling - 0.5)
                {
                    _throttle |= AdaptiveThrottleReason.Cooling;
                }
            }
        }

        // Earned boost: above nominal only with real thermal headroom (and measured cooler for passive devices)
        var headroom = double.IsFinite(_temp) ? _tempLimit - _temp : double.PositiveInfinity;
        var boostAllowed = headroom >= _profile.BoostHeadroom
                           && (!_profile.BoostRequiresThermalModel || _thermal.IsConfident);
        var riseCeiling = boostAllowed ? ceiling : Math.Min(ceiling, Math.Max(_target, n));

        var heat = (_throttle & AdaptiveThrottleReason.Heat) != 0;
        var currentBound = (_throttle & AdaptiveThrottleReason.Current) != 0;
        var predicted = (_throttle & AdaptiveThrottleReason.ThermalPredicted) != 0;
        var limiter = heat || currentBound;
        var onAc = source == PowerSource.Ac;

        // Sweet spot is a consumption point: the limit sits just above it, so the CPU runs there freely.
        // Above it only within the boost budget (PL2-like window)
        var sweet = double.IsFinite(_sweetSpot)
            ? Math.Clamp(_sweetSpot + Math.Max(_opt.BoundGap, _opt.BoundGapRatio * _sweetSpot), floor, ceiling)
            : double.NaN;
        var budget = _profile.BoostBudgetSeconds * (onAc ? 1.0 : 0.5);
        _boostBudget = budget;
        if (double.IsFinite(sweet) && _target > sweet + 0.5 && !_profiler.IsRunning)
        {
            _boostUsed += dt;
        }
        else
        {
            _boostUsed = Math.Max(0, _boostUsed - dt * _opt.BoostRecoveryRatio);
        }

        var boostExhausted = double.IsFinite(sweet) && _boostUsed >= budget;
        _burstPower = double.PositiveInfinity;
        if (boostExhausted)
        {
            riseCeiling = Math.Min(riseCeiling, sweet);
        }
        else if (double.IsFinite(sweet) && double.IsFinite(_temp))
        {
            // Heat capacity budget: the power the cooling absorbs for the rest of the boost window. Cold system
            // gets aggressive bursts, a heating one converges to sustainable power before throttling
            _burstPower = _thermal.BurstPower(_tempLimit - _profile.ThermalBoundMargin,
                Math.Max(1, budget - _boostUsed));
            if (double.IsFinite(_burstPower))
            {
                riseCeiling = Math.Min(riseCeiling, Math.Max(sweet,
                    _burstPower * _opt.LimiterTrimRatio + limiterOffset));
            }
        }

        var riseRate = (onAc ? _profile.AcRiseRate : _profile.BatteryRiseRate) * n;
        var idleTarget = Math.Clamp(Need(_avgPower), floor, Math.Max(floor, Math.Min(n, ceiling)));

        AdaptiveReason reason;
        var cappedAtSweet = boostExhausted && powerBound && _target <= sweet + 0.5;
        // Only a current limit spoils the sweep. A CPU that runs into Tctl under all-core load (desktop Zen 4/5 by
        // design) still lowers its power with every lower level, so the efficiency curve is measured as well
        if (UpdateCalibration(in s, power, dt, onAc, currentBound, cappedAtSweet, floor, ceiling,
                out var calibrationReason))
        {
            reason = calibrationReason;
        }
        else
        {
            reason = AdaptiveReason.Idle;
            switch (_state)
            {
                case LoadState.Idle:
                    // Slow rise: averaged power after an ignored spike must not lift idle limits
                    MoveToward(ref _target, idleTarget, _opt.TrimRate * n * dt, _opt.FallRate * n * dt);
                    if (powerBound)
                    {
                        SetState(LoadState.Burst);
                        _burstTime = _dipTime = 0;
                    }

                    break;

                case LoadState.Burst:
                    reason = AdaptiveReason.BurstIgnored;
                    if (powerBound)
                    {
                        // All-core load is a strong real load signal, confirm faster
                        _burstTime += _usageFast >= _opt.UsageHeavy ? dt * 2 : dt;
                        _dipTime = 0;
                        var confirm = onAc ? _profile.AcConfirmSeconds : _profile.BatteryConfirmSeconds;
                        if (_burstTime >= confirm)
                        {
                            SetState(LoadState.Sustained);
                            _lowTime = 0;
                            if (!limiter && !predicted)
                            {
                                // Moderate step, real heavy load keeps hitting the limit and ramps further.
                                // Short UI bursts (start menu) must not throw the limit to nominal
                                var cap = Math.Min(riseCeiling, double.IsFinite(sweet) ? sweet : n);
                                var step = Math.Min(cap, Math.Max(_target * _opt.StepUpRatio, Need(_avgPower)));
                                _target = Math.Max(_target, step);
                            }

                            reason = AdaptiveReason.Ramp;
                        }
                    }
                    else
                    {
                        _dipTime += dt;
                        if (_dipTime > _opt.DipToleranceSeconds)
                        {
                            SetState(LoadState.Idle);
                        }
                    }

                    break;

                case LoadState.Sustained:
                    // Real idle (usage below demand threshold) or consumption far below the limit.
                    // A light game near idle power must not flap Sustained <-> Cooldown
                    var quiet = !powerBound && _usageSlow < _opt.UsageLow
                                            && (_usageSlow < _opt.DemandMinUsage || _avgPower < _target * 0.6);
                    if (quiet)
                    {
                        _lowTime += dt;
                        if (_lowTime >= _opt.CooldownDebounceSeconds)
                        {
                            SetState(LoadState.Cooldown);
                            _holdTime = 0;
                        }
                    }
                    else
                    {
                        _lowTime = 0;
                    }

                    if (limiter)
                    {
                        // Something else limits the CPU: keep the limit just above what it allows, so the power
                        // limit never becomes the binding constraint and the temperature feature is not blocked
                        var trim = Math.Clamp(_avgPower * _opt.LimiterTrimRatio + limiterOffset, floor,
                            Math.Max(floor, riseCeiling));
                        MoveToward(ref _target, trim, riseRate * dt, _opt.LimiterTrimRate * n * dt);
                        reason = heat ? AdaptiveReason.ThermalBound : AdaptiveReason.CurrentBound;
                    }
                    else if (predicted)
                    {
                        reason = AdaptiveReason.ThermalBound; // Freeze, limit will be hit soon
                    }
                    else if (powerBound)
                    {
                        if (_target < riseCeiling)
                        {
                            var rate = IsNearPeakFrequency() || (double.IsFinite(sweet) && _target >= sweet)
                                ? riseRate * _opt.DiminishingRiseFactor
                                : riseRate;
                            _target = Math.Min(riseCeiling, _target + rate * dt);
                            reason = AdaptiveReason.Ramp;
                        }
                        else
                        {
                            reason = boostExhausted ? AdaptiveReason.SweetSpot
                                : (_throttle & AdaptiveThrottleReason.Cooling) != 0 ? AdaptiveReason.CoolingBound
                                : AdaptiveReason.HoldPowerBound;
                        }
                    }
                    else
                    {
                        // Not using everything we gave - follow real consumption with sublinear headroom
                        var need = Math.Clamp(Need(_avgPower), floor, ceiling);
                        if (_target > need)
                        {
                            _target = Math.Max(need, _target - _opt.TrimRate * n * dt);
                        }

                        reason = AdaptiveReason.Hold;
                    }

                    if (boostExhausted && _target > sweet)
                    {
                        // Boost window is over: long load converges to the efficient point
                        _target = Math.Max(sweet, _target - _opt.FallRate * n * dt);
                        reason = AdaptiveReason.SweetSpot;
                    }

                    break;

                case LoadState.Cooldown:
                    if (powerBound)
                    {
                        SetState(LoadState.Sustained);
                        _lowTime = 0;
                        reason = AdaptiveReason.Hold;
                        break;
                    }

                    _holdTime += dt;
                    var hold = onAc ? _opt.AcCooldownHoldSeconds : _opt.BatteryCooldownHoldSeconds;
                    if (_holdTime < hold)
                    {
                        reason = AdaptiveReason.Cooldown;
                    }
                    else
                    {
                        _target = Math.Max(idleTarget, _target - _opt.FallRate * n * dt);
                        reason = AdaptiveReason.Decay;
                        if (_target <= idleTarget + 0.5)
                        {
                            SetState(LoadState.Idle);
                        }
                    }

                    break;
            }
        }

        _floor = floor;
        _ceiling = ceiling;
        _target = Math.Clamp(_target, floor, ceiling); // Envelope could change (battery, SoC power, cooling)
        Recommend(in s, in env, output, reason, dt);
        PersistLearned(dt);
    }

    #region Efficiency

    /// <summary>
    ///     Starts, drives and finishes the efficiency sweep
    /// </summary>
    /// <returns>true while calibration controls the target</returns>
    private bool UpdateCalibration(in SensorsInformation s, double power, double dt, bool onAc, bool limited,
        bool cappedAtSweet, double floor, double ceiling, out AdaptiveReason reason)
    {
        reason = AdaptiveReason.Calibration;
        var heavy = onAc && _state == LoadState.Sustained && !limited && _lastFrequency > 0
                    && _usageFast >= _opt.CalibrationUsage && _usageSlow >= _opt.CalibrationUsage - 0.05;
        _heavySteadyTime = heavy ? _heavySteadyTime + dt : 0;

        if (!_profiler.IsRunning)
        {
            // Unknown, or a heavier load keeps hitting the cap after the boost while the known spot may be higher
            // (open-ended or stored without its measuring load). A real knee is not re-measured every 30 min
            var wanted = !double.IsFinite(_sweetSpot) || (cappedAtSweet && _sweetSpotOpen);
            if (!_opt.CalibrationEnabled || !wanted || _heavySteadyTime < _opt.CalibrationStableSeconds
                || _calibrationCooldown > 0)
            {
                return false;
            }

            _calibrationRestore = _target;
            _calibrationLevel = -1;
            _profiler.Begin(ceiling, floor, _opt.CalibrationSettleSeconds, _opt.CalibrationMeasureSeconds,
                _opt.SweetSpotElasticity);
            Event(string.Create(CultureInfo.InvariantCulture,
                $"Calibration started: avg {_avgPower:F1}W, usage {_usageFast:P0}, ceiling {ceiling:F0}W"));
        }

        if (!onAc || limited || _usageFast < _opt.CalibrationAbortUsage || _state != LoadState.Sustained)
        {
            AbortCalibration(!onAc ? "power source" : limited ? "current limit" : "load changed");
            return false;
        }

        var performance = _lastFrequency * _usage;
        var result = _profiler.Update(power, performance, dt);
        if (result is null)
        {
            if (_profiler.Level != _calibrationLevel)
            {
                _calibrationLevel = _profiler.Level;
                _forceEmit = true; // Sweep levels must be applied immediately, also when lowering
            }

            _target = Math.Clamp(_profiler.Target, floor, ceiling);
            return true;
        }

        FinishCalibration(result);
        return false;
    }

    private void FinishCalibration(AdaptiveEfficiencyProfiler.Result result)
    {
        var c = CultureInfo.InvariantCulture;
        var points = string.Join(" ", result.Points.Select(p => string.Create(c, $"{p.Power:F1}W/{p.Performance:F2}")));
        var elasticities = string.Join(" ", result.Elasticities.Select(e => e.ToString("F2", c)));

        if (double.IsFinite(result.SweetSpot))
        {
            _sweetSpot = result.SweetSpot;
            _sweetSpotOpen = result.OpenEnded;
            Interlocked.Increment(ref _sweetSpotVersion);
            _boostUsed = 0;
            _calibrationCooldown = _opt.CalibrationRepeatSeconds;
            var message = string.Create(c,
                $"Calibration done: sweet spot {result.SweetSpot:F1}W{(result.OpenEnded ? " (open-ended)" : "")}. " +
                $"Points {points}, elasticity {elasticities}");
            Event(message);
            _logger?.LogInformation("Adaptive power: {Message}", message);
            SaveLearned();
        }
        else
        {
            _calibrationCooldown = _opt.CalibrationRetrySeconds;
            Event($"Calibration failed: {result.Error}. Points {points}");
        }

        _target = _calibrationRestore;
        _calibrationLevel = -1;
        _forceEmit = true;
    }

    private void AbortCalibration(string reason)
    {
        if (!_profiler.IsRunning)
        {
            return;
        }

        _profiler.Abort();
        _target = _calibrationRestore;
        _calibrationLevel = -1;
        _calibrationCooldown = _opt.CalibrationRetrySeconds;
        _forceEmit = true;
        Event($"Calibration aborted: {reason}");
    }

    private void AdoptStoredSweetSpot(in AdaptivePowerEnvelope env)
    {
        if (double.IsFinite(_sweetSpot))
        {
            return;
        }

        // Learned results file first: it also knows whether the value is a real knee or only open-ended
        var learned = _storedFileSweetSpot;
        if (double.IsFinite(learned))
        {
            _storedFileSweetSpot = double.NaN;
            if (IsPlausibleSweetSpot(learned, in env))
            {
                _sweetSpot = learned;
                _sweetSpotOpen = _storedFileSweetSpotOpen;
                Event(string.Create(CultureInfo.InvariantCulture,
                    $"Learned sweet spot {learned:F1}W{(_sweetSpotOpen ? " (open-ended)" : "")} restored"));
                return;
            }

            Event(string.Create(CultureInfo.InvariantCulture, $"Learned sweet spot {learned:F1}W ignored (implausible)"));
        }

        var stored = Volatile.Read(ref _storedCandidate);
        if (!double.IsFinite(stored) || Math.Abs(stored - UnsetStoredValue) < 0.01)
        {
            return;
        }

        Volatile.Write(ref _storedCandidate, double.NaN);
        if (!IsPlausibleSweetSpot(stored, in env))
        {
            Event(string.Create(CultureInfo.InvariantCulture, $"Stored sweet spot {stored:F1}W ignored (implausible)"));
            return;
        }

        _sweetSpot = stored;
        _sweetSpotOpen = true; // Measuring load is unknown, a heavier one may re-measure
        Event(string.Create(CultureInfo.InvariantCulture, $"Stored sweet spot {stored:F1}W adopted"));
    }

    private bool IsPlausibleSweetSpot(double value, in AdaptivePowerEnvelope env)
        => value >= Math.Max(_profile.AbsoluteMinPower, env.Nominal * 0.2) && value <= env.Nominal * 1.5;

    /// <summary>
    ///     Needed power with sublinear headroom
    /// </summary>
    private double Need(double power) => power + Math.Max(_opt.FollowHeadroom, _opt.FollowHeadroomRatio * power);

    #endregion

    #region Learned results

    /// <summary>
    ///     Learned cooling model and sweet spot of this device from the previous sessions. Called once per platform,
    ///     right after the model was reset
    /// </summary>
    private void LoadLearned(AdaptivePowerPlatformInfo platform)
    {
        if (_storePath == null)
        {
            return;
        }

        AdaptivePowerStore? saved;
        try
        {
            saved = AdaptivePowerStore.Load(_storePath);
        }
        catch (Exception ex)
        {
            saved = null;
            _logger?.LogWarning(ex, "Adaptive power: learned results are unreadable");
        }

        var matches = saved != null && saved.Matches(platform);
        lock (_storeLock)
        {
            _store = matches ? saved : AdaptivePowerStore.Create(platform);
            _storeDirty = false;
            _sinceSave = 0;
        }

        if (saved == null)
        {
            return;
        }

        if (!matches)
        {
            Event($"Learned results of another device ({saved.CpuName}, chassis {saved.Chassis}) ignored");
            return;
        }

        var c = CultureInfo.InvariantCulture;
        if (_thermal.Restore(saved.Thermal))
        {
            _savedThermal = _thermal.Export();
            _loggedResistance = _thermal.Resistance;
            Event(string.Create(c,
                $"Learned cooling restored: R={_thermal.Resistance:F3} C/W, tau={_thermal.TimeConstant:F0}s, " +
                $"idle {_thermal.IdleTemperature:F1}C @ {_thermal.IdlePower:F1}W"));
        }

        _storedFileSweetSpot = saved.SweetSpot;
        _storedFileSweetSpotOpen = saved.SweetSpotOpen;
        _logger?.LogInformation("Adaptive power: learned results restored (R {R:F3}, tau {Tau:F0}, sweet spot {Sweet:F1})",
            _thermal.Resistance, _thermal.TimeConstant, saved.SweetSpot);
    }

    /// <summary>
    ///     Periodic write: new resistance samples, a time constant or idle point that moved, at most every
    ///     <see cref="StoreSaveSeconds" />
    /// </summary>
    private void PersistLearned(double dt)
    {
        if (_storePath == null)
        {
            return;
        }

        _sinceSave += dt;
        if (_sinceSave < StoreSaveSeconds)
        {
            return;
        }

        _sinceSave = 0;
        if (_storeDirty || ThermalMoved())
        {
            SaveLearned();
        }
    }

    private bool ThermalMoved()
    {
        if (!_thermal.IsConfident)
        {
            return false;
        }

        var now = _thermal.Export();
        var saved = _savedThermal;
        return !double.IsFinite(saved.Resistance)
               || Math.Abs(now.IdleTemperature - saved.IdleTemperature) > 1.0
               || Math.Abs(now.IdlePower - saved.IdlePower) > 1.0
               || Math.Abs(now.Resistance - saved.Resistance) > saved.Resistance * 0.02
               || double.IsFinite(now.TimeConstant) != double.IsFinite(saved.TimeConstant)
               || (double.IsFinite(now.TimeConstant) && Math.Abs(now.TimeConstant - saved.TimeConstant) > saved.TimeConstant * 0.05);
    }

    /// <summary>
    ///     Writes what is learned now. Parts not learned in this session keep their stored values.
    ///     Also called by the host when the service stops
    /// </summary>
    public void SaveLearned()
    {
        if (_storePath == null)
        {
            return;
        }

        lock (_storeLock)
        {
            var store = _store;
            if (store == null)
            {
                return; // Platform not known yet, nothing learned
            }

            var changed = false;
            if (_thermal.IsConfident)
            {
                store.Thermal = _thermal.Export();
                changed = true;
            }

            var sweet = _sweetSpot;
            if (double.IsFinite(sweet))
            {
                store.SweetSpot = sweet;
                store.SweetSpotOpen = _sweetSpotOpen;
                changed = true;
            }

            if (!changed)
            {
                return;
            }

            try
            {
                store.SavedUtc = DateTime.UtcNow;
                store.Save(_storePath);
                _savedThermal = store.Thermal;
                _storeDirty = false;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Adaptive power: failed to save learned results");
            }
        }
    }

    #endregion

    #region Recommendations

    /// <summary>
    ///     Derive Stapm ≤ Slow ≤ Fast (≤ STT) from sustained target and emit. Desktop: PPT only
    /// </summary>
    private void Recommend(in SensorsInformation s, in AdaptivePowerEnvelope env,
        AdaptivePresetRecommendations output, AdaptiveReason reason, double dt)
    {
        _reason = reason;
        var source = _source;
        var (_, _, fastCeiling) = Limits(in env, source);

        // At the thermal or cooling limit spikes only add heat (fast heating coolers suffer most)
        var heatLimited = (_throttle & (AdaptiveThrottleReason.Heat | AdaptiveThrottleReason.Cooling)) != 0;
        var loadPhase = (_state is LoadState.Sustained or LoadState.Cooldown) && !heatLimited;

        var fastRatio = env.IsDesktop || _profiler.IsRunning
            ? 1.0
            : source == PowerSource.Ac
                ? loadPhase ? _profile.LoadFastRatio : _profile.IdleFastRatio
                : loadPhase ? _profile.BatteryLoadFastRatio : _profile.BatteryIdleFastRatio;

        var stapm = _target;
        var fast = Math.Max(stapm, Math.Min(fastCeiling, stapm * fastRatio));
        if (!env.IsDesktop && loadPhase && !_profiler.IsRunning)
        {
            // Ultra short spikes: fast limit up to what the heat capacity absorbs for a few seconds
            var spike = _thermal.BurstPower(_tempLimit - _profile.ThermalBoundMargin, _opt.SpikeWindowSeconds);
            if (double.IsFinite(spike))
            {
                fast = Math.Max(fast, Math.Min(fastCeiling, spike));
            }
        }
        var slow = stapm + (fast - stapm) * _opt.SlowPosition;

        var iStapm = (int)Math.Round(stapm);
        var iFast = Math.Max(iStapm, (int)Math.Round(fast));
        var iSlow = Math.Clamp((int)Math.Round(slow), iStapm, iFast);

        var iStt = 0;
        if (env.SupportsStt)
        {
            // STT is shared with dGPU: when dGPU is busy keep its budget, otherwise budget follows APU
            var dgpuActive = s.IsNvidiaGpuAvailable && _dgpuUsage >= _opt.DgpuActiveUsage;
            var sttCeiling = source == PowerSource.Ac
                ? Math.Max(env.NominalFast * _opt.AcSttFastRatio, env.Nominal * _opt.AcSttNominalRatio)
                : fastCeiling;
            var stt = dgpuActive ? Math.Max(fast, sttCeiling) : fast;
            iStt = Math.Max(iFast, (int)Math.Round(stt));
        }

        var applied = ShouldEmit(in env, iStapm, iSlow, iFast, iStt);
        if (applied)
        {
            // Desktop has only PPT (SetFastLimit). Other owned parameters are not sent in Auto mode
            output.Set(AdaptiveParameter.CpuActualPowerLimit, iFast, reason);
            if (!env.IsDesktop)
            {
                output.Set(AdaptiveParameter.CpuSustainedPowerLimit, iStapm, reason);
                output.Set(AdaptiveParameter.CpuAveragePowerLimit, iSlow, reason);
                if (env.SupportsStt)
                {
                    output.Set(AdaptiveParameter.LaptopPowerLimit, iStt, reason);
                }
            }

            _lastStapm = iStapm;
            _lastSlow = iSlow;
            _lastFast = iFast;
            _lastStt = iStt;
            _hasEmitted = true;
            _forceEmit = false;
            _sinceEmit = 0;

            // Power flags toggle all the time (that is the controller working), log only real limiters
            var limiters = _throttle & ~AdaptiveThrottleReason.Power;
            if (limiters != _loggedThrottle)
            {
                Event($"Limiter {_loggedThrottle} -> {limiters}");
                _loggedThrottle = limiters;
            }
        }

        if (applied || _sinceTrace >= _opt.TraceIntervalSeconds)
        {
            Trace(applied, dt);
        }
    }

    /// <summary>
    ///     Raise fast (responsiveness), lower slowly and only by hysteresis (less SMU applies)
    /// </summary>
    private bool ShouldEmit(in AdaptivePowerEnvelope env, int stapm, int slow, int fast, int stt)
    {
        if (!_hasEmitted || _forceEmit)
        {
            return true;
        }

        var raised = stapm > _lastStapm || slow > _lastSlow || fast > _lastFast || stt > _lastStt;
        if (raised)
        {
            return _sinceEmit >= _opt.MinEmitInterval;
        }

        var lowered = Math.Max(Math.Max(_lastStapm - stapm, _lastSlow - slow),
            Math.Max(_lastFast - fast, _lastStt - stt));
        var hysteresis = Math.Max(_opt.LowerHysteresis, _opt.LowerHysteresisRatio * Math.Min(env.Nominal, _lastFast));
        return lowered >= hysteresis && _sinceEmit >= _opt.LowerEmitInterval;
    }

    #endregion

    #region Envelope

    private (double Floor, double Ceiling, double FastCeiling) Limits(in AdaptivePowerEnvelope env,
        PowerSource source)
    {
        var p = _profile;
        var n = env.Nominal;
        double maxFloor, minFloor, ceiling, fastCeiling;

        switch (source)
        {
            case PowerSource.Battery:
                maxFloor = n * p.BatteryFloorRatio;
                minFloor = n * p.BatteryMinFloorRatio;
                ceiling = n * p.BatteryCeilingRatio;
                fastCeiling = n * p.BatteryFastCeilingRatio;
                break;
            case PowerSource.LowBattery:
                maxFloor = n * p.LowBatteryFloorRatio;
                minFloor = n * p.BatteryMinFloorRatio * 0.85;
                ceiling = n * p.LowBatteryCeilingRatio;
                fastCeiling = n * p.LowBatteryFastCeilingRatio;
                break;
            default:
                maxFloor = n * p.AcFloorRatio;
                minFloor = n * p.MinFloorRatio;
                ceiling = Math.Min(n * p.AcCeilingRatio, Math.Max(env.NominalFast, n));
                fastCeiling = Math.Min(n * p.AcFastCeilingRatio, Math.Max(env.NominalFast, n * p.LoadFastRatio));
                break;
        }

        if (env.IsDesktop)
        {
            // Desktop semantics: N is stock PPT, never above (Dragon Range laptops included)
            ceiling = Math.Min(ceiling, n);
            fastCeiling = Math.Min(fastCeiling, n);
        }

        // Floor follows real idle consumption: a limit far above idle does nothing, below it stutters
        var idle = _thermal.IdlePower;
        var floor = double.IsFinite(idle)
            ? Math.Clamp(idle + Math.Max(_opt.IdleHeadroom, _opt.IdleHeadroomRatio * idle), minFloor,
                Math.Max(minFloor, maxFloor))
            : maxFloor;

        floor = Math.Max(floor, Math.Max(p.AbsoluteMinPower, _socPower + _opt.SocReserve));
        floor = Math.Min(floor, n); // Absolute minimum never exceeds nominal (tiny tablets)
        ceiling = Math.Max(ceiling, floor);
        fastCeiling = Math.Max(fastCeiling, ceiling);
        return (floor, ceiling, fastCeiling);
    }

    private void ResolveDeviceClass(in SensorsInformation s, AdaptivePowerPlatformInfo platform)
    {
        var deviceClass = platform.DeviceClass;
        if (deviceClass == AdaptiveDeviceClass.Unknown)
        {
            deviceClass = s.BatteryUnavailable ? AdaptiveDeviceClass.Nettop : AdaptiveDeviceClass.Laptop;
        }

        if (deviceClass == _deviceClass)
        {
            return;
        }

        Event($"Device class {_deviceClass} -> {deviceClass}");
        _deviceClass = deviceClass;
        _profile = AdaptiveDeviceProfile.For(deviceClass);
    }

    private PowerSource DetectSource(in SensorsInformation s)
    {
        if (_deviceClass is AdaptiveDeviceClass.Desktop or AdaptiveDeviceClass.Nettop || s.BatteryUnavailable)
        {
            return PowerSource.Ac;
        }

        var state = (BatteryManager.BatteryStatus)s.BatteryState;
        if (state is not (BatteryManager.BatteryStatus.Discharging
            or BatteryManager.BatteryStatus.Low
            or BatteryManager.BatteryStatus.Critical))
        {
            return PowerSource.Ac;
        }

        var low = state is BatteryManager.BatteryStatus.Low or BatteryManager.BatteryStatus.Critical
                  || (s.BatteryPercent > 0 && s.BatteryPercent <= _opt.LowBatteryPercent);
        return low ? PowerSource.LowBattery : PowerSource.Battery;
    }

    #endregion

    #region Sensors

    /// <summary>
    ///     Desktop PM tables (SensorIndexResolver): Fast/Slow limit = PPT limit, Slow value = PPT value,
    ///     Fast value = total package power, STAPM pair is not used (always 0).
    ///     Zen 2/3: limit idx 0, value idx 1. Zen 4/5: limit idx 2, value idx 3
    /// </summary>
    private static double ReadPower(in SensorsInformation s, in AdaptivePowerEnvelope env) => env.IsDesktop
        ? FirstPositive(s.CpuSlowValue, s.CpuFastValue, s.CpuStapmValue)
        : FirstPositive(s.CpuFastValue, s.CpuSlowValue, s.CpuStapmValue);

    private static double ReadDesktopPptLimit(in SensorsInformation s)
        => FirstPositive(s.CpuSlowLimit, s.CpuFastLimit, s.CpuStapmLimit);

    private double ReadTemperature(double temp)
        => double.IsFinite(temp) && temp > 0 && temp <= _opt.MaxValidTemperature ? temp : double.NaN;

    /// <summary>
    ///     Value is at the limit: within max(gap, gapRatio * limit) below it
    /// </summary>
    private bool AtLimit(double value, double limit)
        => limit > 0 && value > 0 && double.IsFinite(value) && double.IsFinite(limit)
           && value >= limit - Math.Max(_opt.BoundGap, _opt.BoundGapRatio * limit);

    private AdaptiveThrottleReason DetectThrottle(in SensorsInformation s, in AdaptivePowerEnvelope env,
        double power, double dt)
    {
        var reasons = AdaptiveThrottleReason.None;
        double powerRatio;

        if (env.IsDesktop)
        {
            var limit = ReadDesktopPptLimit(in s);
            powerRatio = Ratio(power, limit);
            if (AtLimit(power, limit)) reasons |= AdaptiveThrottleReason.PowerFast;
        }
        else
        {
            // Slow and STAPM values are long averages: after load they stay high for a long time, and a lowered
            // limit would look "bound" forever. They count only when current power is also near that limit
            if (AtLimit(s.CpuFastValue, s.CpuFastLimit)) reasons |= AdaptiveThrottleReason.PowerFast;
            if (AtLimit(s.CpuSlowValue, s.CpuSlowLimit) && AtLimit(power, s.CpuSlowLimit))
                reasons |= AdaptiveThrottleReason.PowerAverage;
            if (AtLimit(s.CpuStapmValue, s.CpuStapmLimit) && AtLimit(power, s.CpuStapmLimit))
                reasons |= AdaptiveThrottleReason.PowerSustained;
            powerRatio = Math.Max(Ratio(s.CpuFastValue, s.CpuFastLimit),
                Math.Max(Ratio(power, s.CpuSlowLimit), Ratio(power, s.CpuStapmLimit)));
        }

        if (double.IsFinite(_temp))
        {
            var headroom = _tempLimit - _temp;
            _thermalBound = _thermalBound
                ? headroom < _profile.ThermalReleaseMargin
                : headroom <= _profile.ThermalBoundMargin;

            if (_thermalBound)
            {
                reasons |= AdaptiveThrottleReason.Thermal;
            }
            else if (_thermal.Predict(_temp, _avgPower, _profile.PredictHorizonSeconds)
                     >= _tempLimit - _profile.ThermalBoundMargin)
            {
                reasons |= AdaptiveThrottleReason.ThermalPredicted;
            }
        }
        else
        {
            _thermalBound = false;
        }

        _skin = double.NaN;
        if (!env.IsDesktop && _opt.UseSkinTemperature
                           && s.ApuTempLimit is >= 35 and <= 110
                           && s.ApuTempValue > 15 && s.ApuTempValue < s.ApuTempLimit + 20)
        {
            _skin = s.ApuTempValue;
            var headroom = s.ApuTempLimit - s.ApuTempValue;
            _skinBound = _skinBound ? headroom < _opt.SkinReleaseMargin : headroom <= _opt.SkinBoundMargin;
        }
        else
        {
            _skinBound = false;
        }

        if (_skinBound) reasons |= AdaptiveThrottleReason.Skin;

        // Above the current limit more power cannot be drawn anyway
        if (powerRatio >= _opt.CurrentMinPowerRatio)
        {
            if (CurrentRatio(s.VrmTdcValue, s.VrmTdcLimit) >= _opt.TdcBoundRatio)
            {
                reasons |= AdaptiveThrottleReason.CurrentTdc;
            }

            _edcTime = CurrentRatio(s.VrmEdcValue, s.VrmEdcLimit) >= _opt.EdcBoundRatio ? _edcTime + dt : 0;
            if (_edcTime >= _opt.EdcHoldSeconds)
            {
                reasons |= AdaptiveThrottleReason.CurrentEdc;
            }

            if (Math.Max(CurrentRatio(s.SocTdcValue, s.SocTdcLimit), CurrentRatio(s.SocEdcValue, s.SocEdcLimit))
                >= _opt.SocCurrentBoundRatio)
            {
                reasons |= AdaptiveThrottleReason.SocCurrent;
            }
        }
        else
        {
            _edcTime = 0;
        }

        return reasons;

        static double CurrentRatio(double value, double limit)
            => limit > 0 && value > 0 && value <= limit * 1.5 && double.IsFinite(value) ? value / limit : 0;
    }

    private void UpdateSmoothing(in SensorsInformation s, double power, double dt)
    {
        _avgPower += (power - _avgPower) * Alpha(dt, _opt.PowerSmoothingSeconds);

        _usage = double.IsFinite(s.CpuUsage) ? Math.Clamp(s.CpuUsage / 100.0, 0, 1) : 0;
        _usageFast += (_usage - _usageFast) * Alpha(dt, _opt.UsageFastSmoothingSeconds);
        _usageSlow += (_usage - _usageSlow) * Alpha(dt, _opt.UsageSlowSmoothingSeconds);

        var soc = double.IsFinite(s.SocPower) && s.SocPower is > 0 and < 100 ? s.SocPower : 0;
        _socPower += (soc - _socPower) * Alpha(dt, _opt.PowerSmoothingSeconds);

        var dgpu = s.IsNvidiaGpuAvailable && double.IsFinite(s.NvidiaGpuUsage) ? s.NvidiaGpuUsage : 0;
        _dgpuUsage += (dgpu - _dgpuUsage) * Alpha(dt, _opt.UsageFastSmoothingSeconds);

        var apuFrequency = s.ApuFrequency;
        if (double.IsFinite(apuFrequency) && apuFrequency > 0)
        {
            _peakApuFrequency = Math.Max(apuFrequency,
                _peakApuFrequency * Math.Exp(-dt / _opt.PeakFrequencyDecaySeconds));
            _lastApuFrequency = apuFrequency;
        }
        else
        {
            _lastApuFrequency = 0;
        }

        var frequency = s.CpuFrequency;
        if (double.IsFinite(frequency) && frequency > 0)
        {
            _peakFrequency = Math.Max(frequency, _peakFrequency * Math.Exp(-dt / _opt.PeakFrequencyDecaySeconds));
            _lastFrequency = frequency;
        }
        else
        {
            _lastFrequency = 0;
        }
    }

    /// <summary>
    ///     iGPU (by clock relative to observed peak) or dGPU is rendering: games on iGPU barely load the CPU
    /// </summary>
    private bool IsGpuBusy(in SensorsInformation s)
    {
        if (s.IsNvidiaGpuAvailable && _dgpuUsage >= _opt.DgpuActiveUsage)
        {
            return true;
        }

        return _lastApuFrequency > 0 && _peakApuFrequency > 0
                                     && _lastApuFrequency >= _peakApuFrequency * _opt.IgpuBusyFrequencyRatio;
    }

    /// <returns>true if clocks are near observed peak (more power gives diminishing returns)</returns>
    private bool IsNearPeakFrequency()
        => _lastFrequency > 0 && _lastFrequency >= _peakFrequency * _opt.NearPeakFrequencyRatio;

    #endregion

    #region Diagnostics

    /// <summary>
    ///     Log model warm-up and significant cooling changes only (dust, damaged heatpipe, cooling pad)
    /// </summary>
    private void OnThermalSample(AdaptiveThermalModel model)
    {
        _storeDirty = true;
        var changed = !double.IsFinite(_loggedResistance)
                      || Math.Abs(model.Resistance - _loggedResistance) > _loggedResistance * 0.1;
        if (model.Samples > 3 && !changed)
        {
            return;
        }

        _loggedResistance = model.Resistance;
        Event(string.Create(CultureInfo.InvariantCulture,
            $"Thermal sample #{model.Samples}: R={model.Resistance:F3} C/W, idle {model.IdleTemperature:F1}C @ {model.IdlePower:F1}W"));
    }

    private void SetState(LoadState state)
    {
        if (state == _state)
        {
            return;
        }

        // Idle <-> Burst happens on every ignored spike, it is normal operation, not an event
        var routine = (state is LoadState.Idle or LoadState.Burst) && (_state is LoadState.Idle or LoadState.Burst);
        if (_trace != null && !routine)
        {
            Event(string.Create(CultureInfo.InvariantCulture,
                $"State {_state} -> {state}: T={_target:F1}W avg={_avgPower:F1}W throttle={_throttle}"));
        }

        _state = state;
    }

    private void LogPlatform(AdaptivePowerPlatformInfo platform, in AdaptivePowerEnvelope env)
    {
        var c = CultureInfo.InvariantCulture;
        var result = env.IsSupported
            ? string.Create(c, $"N={env.Nominal:F1}W fast={env.NominalFast:F1}W stt={env.SupportsStt} ({env.Source})")
            : $"unsupported ({env.Source})";
        var message = string.Create(c,
            $"Platform: {platform.CpuName} {platform.Generation} desktop={platform.IsDesktop} " +
            $"class={platform.DeviceClass} chassis={platform.ChassisType} raw system={platform.SystemPowerLimit} " +
            $"fused={platform.FusedPowerLimit}/{platform.FusedSlowLimit}/{platform.FusedFastLimit} -> {result}");

        Event(message);
        if (env.IsSupported)
        {
            _logger?.LogInformation("Adaptive power: {Message}", message);
        }
        else
        {
            _logger?.LogWarning("Adaptive power disabled: {Message}", message);
        }
    }

    private void Event(string message) => _trace?.Event(message);

    private void Trace(bool applied, double dt)
    {
        if (_trace == null)
        {
            return;
        }

        _sinceTrace = 0;
        var c = CultureInfo.InvariantCulture;
        _line.Clear();
        _line.Append(DateTime.Now.ToString("HH:mm:ss.f", c)).Append(',')
            .Append(_state).Append(',')
            .Append(_source).Append(',')
            .Append(_deviceClass).Append(',')
            .Append(_target.ToString("F1", c)).Append(',')
            .Append(_lastStapm).Append(',')
            .Append(_lastSlow).Append(',')
            .Append(_lastFast).Append(',')
            .Append(_lastStt).Append(',')
            .Append(_power.ToString("F1", c)).Append(',')
            .Append(_avgPower.ToString("F1", c)).Append(',')
            .Append((_usageFast * 100).ToString("F0", c)).Append(',')
            .Append(_lastFrequency.ToString("F2", c)).Append(',')
            .Append(Format(_temp, "F1")).Append(',')
            .Append(_tempLimit.ToString("F0", c)).Append(',')
            .Append(Format(_skin, "F1")).Append(',')
            .Append(_thermal.Slope.ToString("F2", c)).Append(',')
            .Append(Format(_thermal.Resistance, "F3")).Append(',')
            .Append(_thermal.Samples).Append(',')
            .Append(Format(_sustainable, "F1")).Append(',')
            .Append(Format(_thermal.IdlePower, "F1")).Append(',')
            .Append(Format(_sweetSpot, "F1")).Append(',')
            .Append(_boostUsed.ToString("F0", c)).Append(',')
            .Append(_profiler.IsRunning ? _profiler.Level : -1).Append(',')
            .Append(_floor.ToString("F1", c)).Append(',')
            .Append(_ceiling.ToString("F1", c)).Append(',')
            .Append(_throttle.ToString().Replace(", ", "|")).Append(',')
            .Append(_reason).Append(',')
            .Append(applied ? 1 : 0);
        _trace.Sample(_line.ToString(), dt);

        static string Format(double value, string format)
            => double.IsFinite(value) ? value.ToString(format, CultureInfo.InvariantCulture) : string.Empty;
    }

    #endregion

    private static void MoveToward(ref double value, double target, double maxUp, double maxDown)
    {
        value = value < target
            ? Math.Min(target, value + maxUp)
            : Math.Max(target, value - maxDown);
    }

    private static double Ratio(double value, double limit)
        => limit > 0 && value > 0 && double.IsFinite(value) && double.IsFinite(limit) ? value / limit : 0;

    private static double Alpha(double dt, double seconds) => 1.0 - Math.Exp(-dt / seconds);

    private static double FirstPositive(double a, double b, double c)
    {
        if (double.IsFinite(a) && a > 0) return a;
        if (double.IsFinite(b) && b > 0) return b;
        return double.IsFinite(c) && c > 0 ? c : 0;
    }
}
