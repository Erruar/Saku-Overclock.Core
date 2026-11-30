using System.Globalization;
using Microsoft.Extensions.Logging;
using Saku_Overclock.Core.Adaptive.Features.Power;
using Saku_Overclock.Core.Adaptive.Models;
using Saku_Overclock.Shared.Models;

namespace Saku_Overclock.Core.Adaptive.Features.BoostDuration;

/// <summary>
///     Turbo boost enhancement controls boost times: slow = STAPM time (long boost, "sustain hold"),
///     fast = slow PPT time. Long slow time keeps boost for minutes, short fast time lets the CPU boost again
///     right after a spike. This is a sweet spot parameter: found once, then never touched.
///     <list type="number">
///         <item>Observe vendor times (nothing is sent). Accept them only if static and plausible</item>
///         <item>Baseline: slow = max(vendor, class default), fast = min(vendor, default), platform caps</item>
///         <item>
///             Tune once with the learned cooling model (Smart TDP thermal model): good cooling extends slow time,
///             fast heating cooler shortens fast time. Slow time never goes below the vendor value
///         </item>
///         <item>Freeze and store slow time in AutomaticTurboManagement.Value</item>
///     </list>
/// </summary>
public sealed class AdaptiveTurboFeature(
    AdaptiveTurboOptions? options = null,
    ILogger? logger = null,
    AdaptivePowerTrace? trace = null) : AdaptiveFeatureBase
{
    /// <summary>
    ///     Default <c>PresetCpuSettings.AutomaticTurboManagement</c> value: nothing stored yet
    /// </summary>
    public const double UnsetStoredValue = 30;

    public enum TurboStage : byte
    {
        WaitingPlatform,
        Unsupported,
        Observing,
        Baseline,
        Tuned,
        Stored
    }

    private readonly AdaptiveTurboOptions _opt = options ?? new AdaptiveTurboOptions();

    private AdaptivePowerPlatformInfo? _platform;
    private AdaptivePowerPlatformInfo? _limitsSource;
    private AdaptiveTurboLimits _limits;
    private double _nominal;
    private AdaptiveThermalModel? _thermal;

    private TurboStage _stage;
    private double _observeTime;
    private double _slowMin = double.MaxValue;
    private double _slowMax = double.MinValue;
    private double _fastMin = double.MaxValue;
    private double _fastMax = double.MinValue;
    private double _vendorSlow = double.NaN;
    private double _vendorFast = double.NaN;
    private double _baselineSlow;
    private double _baselineFast;
    private double _slow;
    private double _fast;
    private double _tempLimit;
    private double _storedCandidate = double.NaN; // Written by Configure thread
    private int _version;

    private bool _hasEmitted;
    private int _emittedSlow;
    private int _emittedFast;

    public override string Name => "Turbo boost enhancement";

    public override AdaptiveParameter OwnedParameters =>
        AdaptiveParameter.CpuBoostTimeSlow | AdaptiveParameter.CpuBoostTimeFast;

    public TurboStage Stage => _stage;
    public double SlowTime => _slow;
    public double FastTime => _limits.HasFast ? _fast : double.NaN;
    public double VendorSlowTime => _vendorSlow;
    public double VendorFastTime => _vendorFast;

    /// <summary>
    ///     Incremented when tuned values are decided (persistence trigger)
    /// </summary>
    public int Version => Volatile.Read(ref _version);

    /// <summary>
    ///     Slow time to store in the preset. NaN until tuned or when equal to the "unset" default
    ///     (Strix/Krackan are always 30 s anyway, nothing to store)
    /// </summary>
    public double PersistableValue
    {
        get
        {
            if (_stage != TurboStage.Tuned)
            {
                return double.NaN;
            }

            var value = Math.Round(_slow);
            return Math.Abs(value - UnsetStoredValue) < 0.01 ? double.NaN : value;
        }
    }

    public string DebugState => string.Create(CultureInfo.InvariantCulture,
        $"{_stage} slow={_slow:F0}s fast={_fast:F0}s vendor={_vendorSlow:F0}/{_vendorFast:F0} ({_limits.Description})");

    public void SetPlatformInfo(AdaptivePowerPlatformInfo info) => Volatile.Write(ref _platform, info);

    /// <summary>
    ///     Cooling model learned by Smart TDP optimization (read only, same sensors thread)
    /// </summary>
    public void UseThermalModel(AdaptiveThermalModel model) => _thermal = model;

    /// <summary>
    ///     Slow time stored in the applied preset (<c>AutomaticTurboManagement.Value</c>)
    /// </summary>
    public void SetStoredValue(double value) => Volatile.Write(ref _storedCandidate, value);

    /// <summary>
    ///     Decided values are a hardware property and survive deactivation, they are only sent again
    /// </summary>
    protected override void OnActivated()
    {
        _hasEmitted = false;
        Event($"Turbo activated ({_stage})");
    }

    protected override void OnDeactivated() => _hasEmitted = false;

    protected override void OnEvaluate(in SensorsInformation s, double dt, AdaptivePresetRecommendations output)
    {
        var platform = Volatile.Read(ref _platform);
        if (platform is null)
        {
            return;
        }

        if (!ReferenceEquals(platform, _limitsSource))
        {
            _limitsSource = platform;
            _limits = AdaptiveTurboLimits.Build(platform);
            var envelope = AdaptivePowerEnvelope.Build(platform);
            _nominal = envelope.IsSupported ? envelope.Nominal : double.NaN;
            ResetDecision();
            Event($"Turbo platform: {_limits.Description}");
        }

        if (_stage == TurboStage.Unsupported)
        {
            return;
        }

        _tempLimit = s.CpuTempLimit is > 30 and < 120 ? s.CpuTempLimit : _opt.FallbackTemperatureLimit;

        switch (_stage)
        {
            case TurboStage.Observing:
                Observe(in s, dt);
                return; // Nothing is sent while vendor values are observed

            case TurboStage.Baseline:
                TryTune();
                break;
        }

        Emit(output);
    }

    private void ResetDecision()
    {
        _stage = _limits.IsSupported ? TurboStage.Observing : TurboStage.Unsupported;
        _observeTime = 0;
        _slowMin = _fastMin = double.MaxValue;
        _slowMax = _fastMax = double.MinValue;
        _vendorSlow = _vendorFast = double.NaN;
        _hasEmitted = false;
    }

    private void Observe(in SensorsInformation s, double dt)
    {
        _observeTime += dt;
        Track(s.CpuStapmTimeValue, ref _slowMin, ref _slowMax);
        Track(s.CpuSlowTimeValue, ref _fastMin, ref _fastMax);

        if (_observeTime < _opt.ObserveSeconds)
        {
            return;
        }

        if (_limits.TrustSensors)
        {
            // "Always 1" and dynamic times are not vendor settings
            _vendorSlow = StaticValue(_slowMin, _slowMax, 10, 3000);
            _vendorFast = _limits.HasFast ? StaticValue(_fastMin, _fastMax, 1, 60) : double.NaN;
        }

        DecideBaseline();
    }

    private void DecideBaseline()
    {
        var l = _limits;

        // Slow: long is better. A vendor value above our maximum is kept (passive chassis use 800-2500 s)
        _baselineSlow = l.SlowDefault;
        if (double.IsFinite(_vendorSlow))
        {
            _baselineSlow = _vendorSlow > l.SlowMax
                ? Math.Min(_vendorSlow, l.SlowHardMax)
                : Math.Clamp(Math.Max(_vendorSlow, l.SlowDefault), l.SlowMin, l.SlowMax);
        }

        // Fast: short is better, the CPU boosts again right after a spike
        _baselineFast = l.FastDefault;
        if (l.HasFast && double.IsFinite(_vendorFast))
        {
            _baselineFast = Math.Clamp(Math.Min(_vendorFast, l.FastDefault), l.FastMin, l.FastMax);
        }

        _slow = _baselineSlow;
        _fast = _baselineFast;

        var stored = Volatile.Read(ref _storedCandidate);
        if (IsValidStored(stored))
        {
            _slow = stored;
            _stage = TurboStage.Stored;
            Event(string.Create(CultureInfo.InvariantCulture,
                $"Turbo stored: slow {_slow:F0}s fast {_fast:F0}s (vendor {_vendorSlow:F0}/{_vendorFast:F0})"));
            return;
        }

        _stage = l.SlowMin >= l.SlowMax && l.FastMin >= l.FastMax ? TurboStage.Tuned : TurboStage.Baseline;
        Event(string.Create(CultureInfo.InvariantCulture,
            $"Turbo baseline: slow {_slow:F0}s fast {_fast:F0}s (vendor {_vendorSlow:F0}/{_vendorFast:F0})"));
    }

    /// <summary>
    ///     One-time tuning with the learned cooling model, then frozen
    /// </summary>
    private void TryTune()
    {
        var model = _thermal;
        if (model is not { IsDynamicConfident: true } || !double.IsFinite(_nominal) || _nominal <= 0)
        {
            return; // Without Smart TDP thermal model the baseline stays (it is already a safe sweet spot)
        }

        var l = _limits;
        var score = model.SustainablePower(_tempLimit - _opt.CoolingTargetMargin) / _nominal;
        var t = Math.Clamp((score - _opt.PoorCoolingScore) / (_opt.GoodCoolingScore - _opt.PoorCoolingScore), 0, 1);
        // Low heat capacity (fast heating cooler) gets no long boost extension even if it holds nominal power
        var fastHeating = model.TimeConstant < _opt.FastHeatingTau;
        var extension = fastHeating ? 1 : 1 + t * (_opt.MaxSlowExtension - 1);

        _slow = _baselineSlow > l.SlowMax
            ? _baselineSlow
            : Math.Max(_baselineSlow, Math.Min(l.SlowMax, _baselineSlow * extension));

        _fast = l.HasFast && fastHeating
            ? Math.Clamp(Math.Min(_baselineFast, _opt.FastHeatingFastTime), l.FastMin, l.FastMax)
            : _baselineFast;

        _stage = TurboStage.Tuned;
        Interlocked.Increment(ref _version);
        var message = string.Create(CultureInfo.InvariantCulture,
            $"Turbo tuned: slow {_slow:F0}s fast {_fast:F0}s (cooling score {score:F2}, R {model.Resistance:F2}, " +
            $"tau {model.TimeConstant:F0}s)");
        Event(message);
        logger?.LogInformation("Adaptive turbo: {Message}", message);
    }

    private void Emit(AdaptivePresetRecommendations output)
    {
        var slow = (int)Math.Round(_slow);
        var fast = (int)Math.Round(_fast);
        if (_hasEmitted && slow == _emittedSlow && (!_limits.HasFast || fast == _emittedFast))
        {
            return;
        }

        var reason = _stage == TurboStage.Tuned ? AdaptiveReason.SweetSpot : AdaptiveReason.Hold;
        output.Set(AdaptiveParameter.CpuBoostTimeSlow, slow, reason);
        if (_limits.HasFast)
        {
            output.Set(AdaptiveParameter.CpuBoostTimeFast, fast, reason); // Fp4 has no fast time, it is not sent
        }

        _emittedSlow = slow;
        _emittedFast = fast;
        _hasEmitted = true;
    }

    private bool IsValidStored(double value)
        => double.IsFinite(value) && Math.Abs(value - UnsetStoredValue) > 0.01
                                  && value >= _limits.SlowMin && value <= _limits.SlowHardMax;

    private static void Track(double value, ref double min, ref double max)
    {
        if (!double.IsFinite(value))
        {
            return;
        }

        min = Math.Min(min, value);
        max = Math.Max(max, value);
    }

    private double StaticValue(double min, double max, double plausibleMin, double plausibleMax)
        => min <= max && max - min <= _opt.StaticTolerance && min >= plausibleMin && max <= plausibleMax
            ? Math.Round((min + max) / 2)
            : double.NaN;

    private void Event(string message) => trace?.Event(message);
}
