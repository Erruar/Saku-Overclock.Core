namespace Saku_Overclock.Core.Adaptive.Features.Power;

/// <summary>
///     First-order thermal model of the cooling system, learned online (no device database):
///     <list type="bullet">
///         <item>
///             Thermal resistance R (°C/W) = (T - T_idle) / (P - P_idle) in steady state. Passive, damaged heatpipe
///             and water cooling all differ by R. Sustainable power: P_idle + (T_target - T_idle) / R.
///         </item>
///         <item>
///             Thermal time constant τ (s) = (T_ss - T) / (dT/dt) during transients, T_ss = T_idle + R * (P - P_idle).
///             τ is the heat capacity of die + heatsink: big coolers allow long high power bursts.
///         </item>
///     </list>
///     With R and τ the model predicts T(t) = T_ss + (T0 - T_ss) * e^(-t/τ), so it knows how much power can be held
///     for N seconds from the current temperature before throttling (<see cref="BurstPower" />)
/// </summary>
public sealed class AdaptiveThermalModel
{
    /// <summary>
    ///     Learned part of the model, kept between sessions (<see cref="AdaptivePowerStore" />)
    /// </summary>
    public readonly record struct State(
        double IdleTemperature,
        double IdlePower,
        double Resistance,
        int Samples,
        double TimeConstant,
        int TauSamples,
        double TauSxx,
        double TauSxy);

    // Slope: least squares regression of raw temperature over a short window. Averages 1-2 °C per tick sensor
    // noise (X3D, Tctl jitter) and, unlike EMA differences, does not resonate when the cooler time constant is close
    // to the smoothing constant (fast coolers looked "never steady")
    private const double FastTempSeconds = 2.0;
    private const double SlopeWindowSeconds = 12.0;
    private const double IdleSmoothingSeconds = 60.0;
    private const double SteadySlope = 0.08; // °C/s
    private const double SteadyPowerDeviation = 0.15;
    private const double SteadyRequiredSeconds = 12.0;
    private const double SampleIntervalSeconds = 4.0;
    private const double MinPowerDelta = 3.0; // W
    private const double MinTempDelta = 5.0; // °C
    private const double SampleWeight = 0.25;
    private const int ConfidentSamples = 2;

    // Time constant: least squares fit of dT/dt = (T_ss(P) - T) / τ on raw samples over a short stride.
    // No smoothing lag (EMA slopes bias τ differently for fast and slow coolers), noise averages out in the sums
    private const double TauStrideSeconds = 1.5;
    private const double TransientMinGap = 2.0; // °C between T and T_ss
    private const double TauMemorySeconds = 300;
    private const int TauConfidentSamples = 20;
    private const double RestoredTauWeight = 100;

    private double _fastTemp = double.NaN;
    private readonly Queue<(double Time, double Temp)> _slopeWindow = new();
    private double _clock;
    private double _steadyTime;
    private double _sinceSample = SampleIntervalSeconds;
    private readonly Queue<(double Age, double Temp, double Power, double Dt)> _stride = new();
    private double _strideAge;
    private double _strideEnergy;
    private double _sxx;
    private double _sxy;

    public double IdleTemperature { get; private set; } = double.NaN;
    public double IdlePower { get; private set; } = double.NaN;
    public double Resistance { get; private set; } = double.NaN;
    public double TimeConstant { get; private set; } = double.NaN;
    public double Slope { get; private set; }
    public double Temperature => _fastTemp;
    public int Samples { get; private set; }
    public int TauSamples { get; private set; }

    public bool IsConfident => Samples >= ConfidentSamples && double.IsFinite(Resistance);
    public bool IsDynamicConfident => IsConfident && TauSamples >= TauConfidentSamples && double.IsFinite(TimeConstant);

    /// <summary>
    ///     Fired on every accepted resistance sample (diagnostics)
    /// </summary>
    public event Action<AdaptiveThermalModel>? SampleAccepted;

    public void Reset()
    {
        _fastTemp = double.NaN;
        _slopeWindow.Clear();
        _clock = 0;
        _steadyTime = 0;
        _sinceSample = SampleIntervalSeconds;
        _stride.Clear();
        _strideAge = _strideEnergy = _sxx = _sxy = 0;
        IdleTemperature = IdlePower = Resistance = TimeConstant = double.NaN;
        Slope = 0;
        Samples = TauSamples = 0;
    }

    public State Export() => new(IdleTemperature, IdlePower, Resistance, Samples, TimeConstant, TauSamples, _sxx, _sxy);

    /// <summary>
    ///     Starts from a stored model: everything is known at once and keeps being corrected by new samples
    ///     (the resistance and idle point are moving averages, the time constant fit forgets old transients)
    /// </summary>
    /// <returns>false when the state is not plausible, the model stays empty then</returns>
    public bool Restore(in State state)
    {
        Reset();
        if (!double.IsFinite(state.IdleTemperature) || state.IdleTemperature is < 10 or > 100
            || !double.IsFinite(state.IdlePower) || state.IdlePower is <= 0 or > 500
            || !double.IsFinite(state.Resistance) || state.Resistance is < 0.05 or > 15
            || state.Samples < 1)
        {
            return false;
        }

        IdleTemperature = state.IdleTemperature;
        IdlePower = state.IdlePower;
        Resistance = state.Resistance;
        Samples = Math.Max(state.Samples, ConfidentSamples);

        if (double.IsFinite(state.TimeConstant) && state.TimeConstant is >= 2 and <= 900
                                                && double.IsFinite(state.TauSxx) && double.IsFinite(state.TauSxy)
                                                && state.TauSxx > 0 && state.TauSxy > 0)
        {
            // The fit keeps its ratio (τ) but weighs like a short history, so a changed cooler shows up quickly
            var effective = Math.Min(Math.Max(state.TauSamples, 1), 1000);
            var weight = Math.Min(1.0, RestoredTauWeight / effective);
            TimeConstant = state.TimeConstant;
            TauSamples = Math.Max(0, state.TauSamples);
            _sxx = state.TauSxx * weight;
            _sxy = state.TauSxy * weight;
        }

        return true;
    }

    /// <param name="temp">Current temperature °C</param>
    /// <param name="power">Smoothed package power, W</param>
    /// <param name="instantPower">Current package power, W</param>
    /// <param name="dt">Seconds since previous update</param>
    /// <param name="calm">System is idle (baseline update)</param>
    /// <param name="loaded">System is under sustained load (resistance sampling)</param>
    public void Update(double temp, double power, double instantPower, double dt, bool calm, bool loaded)
    {
        if (!double.IsFinite(temp) || temp <= 0 || dt <= 0)
        {
            return;
        }

        _fastTemp = double.IsFinite(_fastTemp)
            ? _fastTemp + (temp - _fastTemp) * (1.0 - Math.Exp(-dt / FastTempSeconds))
            : temp;
        UpdateSlope(temp, dt);

        _sinceSample += dt;
        SampleTimeConstant(temp, instantPower, dt);
        temp = _fastTemp; // Steady model is sampled on smoothed temperature

        if (calm)
        {
            var alpha = 1.0 - Math.Exp(-dt / IdleSmoothingSeconds);
            IdlePower = double.IsFinite(IdlePower) ? IdlePower + (power - IdlePower) * alpha : power;

            // Right after a load the cooler is still hot: the cooling tail is not the idle point. With a known time
            // constant the temperature it settles at is T + τ * dT/dt, otherwise only a nearly flat temperature counts
            var idleTemp = IsDynamicConfident
                ? Math.Clamp(temp + TimeConstant * Slope, temp - 15, temp + 15)
                : Math.Abs(Slope) < SteadySlope ? temp : double.NaN;
            if (double.IsFinite(idleTemp))
            {
                IdleTemperature = double.IsFinite(IdleTemperature)
                    ? IdleTemperature + (idleTemp - IdleTemperature) * alpha
                    : idleTemp;
            }
        }

        var steady = loaded
                     && Math.Abs(Slope) < SteadySlope
                     && power > 0
                     && Math.Abs(instantPower - power) < power * SteadyPowerDeviation;
        _steadyTime = steady ? _steadyTime + dt : 0;

        if (_steadyTime < SteadyRequiredSeconds
            || _sinceSample < SampleIntervalSeconds
            || !double.IsFinite(IdleTemperature)
            || !double.IsFinite(IdlePower))
        {
            return;
        }

        var powerDelta = power - IdlePower;
        var tempDelta = temp - IdleTemperature;
        if (powerDelta < MinPowerDelta || tempDelta < MinTempDelta)
        {
            return;
        }

        var sample = Math.Clamp(tempDelta / powerDelta, 0.05, 15);
        Resistance = Samples == 0 ? sample : Resistance + (sample - Resistance) * SampleWeight;
        Samples++;
        _sinceSample = 0;
        SampleAccepted?.Invoke(this);
    }

    private void UpdateSlope(double temp, double dt)
    {
        _clock += dt;
        _slopeWindow.Enqueue((_clock, temp));
        while (_slopeWindow.Count > 2 && _clock - _slopeWindow.Peek().Time > SlopeWindowSeconds)
        {
            _slopeWindow.Dequeue();
        }

        if (_slopeWindow.Count < 3)
        {
            Slope = 0;
            return;
        }

        double sumT = 0, sumY = 0;
        foreach (var (time, value) in _slopeWindow)
        {
            sumT += time;
            sumY += value;
        }

        var meanT = sumT / _slopeWindow.Count;
        var meanY = sumY / _slopeWindow.Count;
        double sxx = 0, sxy = 0;
        foreach (var (time, value) in _slopeWindow)
        {
            var dx = time - meanT;
            sxx += dx * dx;
            sxy += dx * (value - meanY);
        }

        Slope = sxx > 0 ? sxy / sxx : 0;
    }

    /// <param name="temp">Raw temperature</param>
    /// <param name="power">Raw power</param>
    /// <param name="dt">Seconds since previous sample</param>
    private void SampleTimeConstant(double temp, double power, double dt)
    {
        _stride.Enqueue((_strideAge, temp, power, dt));
        _strideAge += dt;
        _strideEnergy += power * dt;

        var oldest = _stride.Peek();
        var span = _strideAge - oldest.Age;
        if (span < TauStrideSeconds)
        {
            return;
        }

        _stride.Dequeue();
        _strideEnergy -= oldest.Power * oldest.Dt;
        if (!IsConfident || span <= 0)
        {
            return;
        }

        // y = dT/dt over the stride, x = T_ss(mean power) - mid temperature
        var y = (temp - oldest.Temp) / span;
        var x = SteadyTemperature(_strideEnergy / Math.Max(_strideAge - _stride.Peek().Age, dt))
                - (temp + oldest.Temp) / 2;
        if (!double.IsFinite(x) || Math.Abs(x) < TransientMinGap)
        {
            return;
        }

        var forget = Math.Exp(-dt / TauMemorySeconds);
        _sxx = _sxx * forget + x * x;
        _sxy = _sxy * forget + x * y;
        TauSamples++;
        if (_sxy > 0)
        {
            TimeConstant = Math.Clamp(_sxx / _sxy, 2, 900);
        }
    }

    /// <summary>
    ///     Steady temperature at the given power. NaN if model is not confident
    /// </summary>
    public double SteadyTemperature(double power) => IsConfident
        ? IdleTemperature + Resistance * (power - IdlePower)
        : double.NaN;

    /// <summary>
    ///     Power the cooler can hold at target temperature. +∞ if model is not confident
    /// </summary>
    public double SustainablePower(double targetTemp)
    {
        if (!IsConfident || !double.IsFinite(IdleTemperature) || !double.IsFinite(IdlePower))
        {
            return double.PositiveInfinity;
        }

        return IdlePower + Math.Max(0, targetTemp - IdleTemperature) / Resistance;
    }

    /// <summary>
    ///     Power that reaches the target temperature exactly after <paramref name="seconds" /> from the current
    ///     temperature (heat capacity budget). Cold system allows high bursts, hot one only sustainable power.
    ///     +∞ if the dynamic model is not learned yet
    /// </summary>
    public double BurstPower(double targetTemp, double seconds)
    {
        if (!IsDynamicConfident || !double.IsFinite(_fastTemp) || seconds <= 0)
        {
            return double.PositiveInfinity;
        }

        if (_fastTemp >= targetTemp)
        {
            return SustainablePower(targetTemp);
        }

        var decay = Math.Exp(-seconds / TimeConstant);
        var steadyNeeded = (targetTemp - _fastTemp * decay) / (1 - decay);
        return IdlePower + Math.Max(0, steadyNeeded - IdleTemperature) / Resistance;
    }

    /// <summary>
    ///     Temperature after <paramref name="horizonSeconds" /> at the given power. Uses the dynamic model when
    ///     learned, otherwise linear extrapolation of the current slope (only heating)
    /// </summary>
    public double Predict(double temp, double power, double horizonSeconds)
    {
        if (IsDynamicConfident && double.IsFinite(_fastTemp))
        {
            var steady = SteadyTemperature(power);
            return steady + (_fastTemp - steady) * Math.Exp(-horizonSeconds / TimeConstant);
        }

        return temp + Math.Max(0, Slope) * horizonSeconds;
    }
}
