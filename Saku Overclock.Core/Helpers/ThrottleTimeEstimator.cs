using Saku_Overclock.Shared.Models;

namespace Saku_Overclock.Core.Helpers;

/// <summary>
///     Estimated time until the CPU reaches its temperature limit (thermal throttling).
///     <para>
///         Tctl jumps up for a second or two even at idle (X3D: +15..20 °C), so the trend is taken from the minimum of
///         the last seconds (spikes go only up) and the level from their median. The least squares slope of that
///         trend over a short window decides whether the CPU heats up at all.
///     </para>
///     <para>
///         With the thermal time constant τ learned by Smart TDP optimization the heating is exponential: the
///         temperature it heads to is T_ss = T + τ * dT/dt, and the limit is reached after τ * ln((T_ss - T) / (T_ss - limit)).
///         This uses only τ and the observed trend, so a shifted idle point or resistance of the model does not move it.
///         Until τ is learned a typical one is assumed: a linear extrapolation predicted throttling for every load on
///         real logs, also when the CPU settled 10 °C below the limit
///     </para>
/// </summary>
public sealed class ThrottleTimeEstimator
{
    private const double FilterSeconds = 3.0; // Spike filter span
    private const double WindowSeconds = 10.0; // Trend span
    private const double MinWindowSeconds = 4.0;
    private const double HeatingSlope = 0.1; // °C/s, starts the countdown
    private const double CoolingSlope = 0.04; // °C/s, ends it (hysteresis)
    private const double HeatingConfirmSeconds = 2.0;
    private const double ThrottleMargin = 1.0; // °C below the limit counts as throttling
    private const double ReleaseMargin = 2.5;
    private const double MaxSeconds = 3600; // Further than an hour is not a forecast
    private const double SmoothingSeconds = 2.0;
    private const double DefaultTimeConstant = 30; // s, a bit slower than a desktop die, still pessimistic for most

    private readonly Queue<(double Time, double Temp)> _raw = new();
    private readonly Queue<(double Time, double Temp)> _trend = new();
    private readonly List<double> _sort = new(16);
    private double _clock;
    private double _heatingTime;
    private bool _heating;
    private bool _throttling;
    private double _seconds = double.NaN;

    public ThrottleForecast State { get; private set; } = ThrottleForecast.Unknown;

    /// <summary>
    ///     Seconds left, valid with <see cref="ThrottleForecast.Countdown" />
    /// </summary>
    public double Seconds => State == ThrottleForecast.Countdown ? _seconds : 0;

    /// <param name="temp">CPU temperature, °C</param>
    /// <param name="limit">Tctl limit, °C</param>
    /// <param name="dt">Seconds since the previous update</param>
    /// <param name="timeConstant">Learned thermal time constant, s. NaN when not learned (a typical one is assumed)</param>
    public void Update(double temp, double limit, double dt, double timeConstant = double.NaN)
    {
        if (!double.IsFinite(temp) || temp is <= 0 or > 125 || !double.IsFinite(limit) || limit is < 30 or > 125
            || !double.IsFinite(dt) || dt <= 0)
        {
            Reset();
            return;
        }

        _clock += dt;
        _raw.Enqueue((_clock, temp));
        while (_raw.Count > 1 && _clock - _raw.Peek().Time > FilterSeconds)
        {
            _raw.Dequeue();
        }

        var (low, level) = Filter();
        _trend.Enqueue((_clock, low));
        while (_trend.Count > 2 && _clock - _trend.Peek().Time > WindowSeconds)
        {
            _trend.Dequeue();
        }

        var headroom = limit - level;
        _throttling = _throttling ? headroom < ReleaseMargin : headroom <= ThrottleMargin;
        if (_throttling)
        {
            Set(ThrottleForecast.Throttling);
            return;
        }

        if (_clock - _trend.Peek().Time < MinWindowSeconds)
        {
            Set(ThrottleForecast.Unknown);
            return;
        }

        var slope = Slope();
        _heating = _heating ? slope > CoolingSlope : slope >= HeatingSlope;
        _heatingTime = _heating ? _heatingTime + dt : 0;
        if (_heatingTime < HeatingConfirmSeconds)
        {
            Set(ThrottleForecast.NotHeating);
            return;
        }

        var tau = double.IsFinite(timeConstant) && timeConstant > 0 ? timeConstant : DefaultTimeConstant;
        var steady = level + tau * slope;
        var seconds = steady > limit ? tau * Math.Log((steady - level) / (steady - limit)) : double.PositiveInfinity;
        if (!double.IsFinite(seconds) || seconds > MaxSeconds)
        {
            Set(ThrottleForecast.NotExpected);
            return;
        }

        seconds = Math.Max(1, seconds);
        _seconds = State == ThrottleForecast.Countdown && double.IsFinite(_seconds)
            ? _seconds + (seconds - _seconds) * (1.0 - Math.Exp(-dt / SmoothingSeconds))
            : seconds;
        State = ThrottleForecast.Countdown;
    }

    public void Reset()
    {
        _raw.Clear();
        _trend.Clear();
        _clock = _heatingTime = 0;
        _heating = _throttling = false;
        Set(ThrottleForecast.Unknown);
    }

    private void Set(ThrottleForecast state)
    {
        State = state;
        _seconds = double.NaN;
    }

    /// <summary>
    ///     Minimum (trend without the upward spikes) and median (level) of the last <see cref="FilterSeconds" />
    /// </summary>
    private (double Low, double Level) Filter()
    {
        _sort.Clear();
        foreach (var (_, value) in _raw)
        {
            _sort.Add(value);
        }

        _sort.Sort();
        return (_sort[0], _sort[_sort.Count / 2]);
    }

    private double Slope()
    {
        double sumT = 0, sumY = 0;
        foreach (var (time, value) in _trend)
        {
            sumT += time;
            sumY += value;
        }

        var meanT = sumT / _trend.Count;
        var meanY = sumY / _trend.Count;
        double sxx = 0, sxy = 0;
        foreach (var (time, value) in _trend)
        {
            var dx = time - meanT;
            sxx += dx * dx;
            sxy += dx * (value - meanY);
        }

        return sxx > 0 ? sxy / sxx : 0;
    }
}
