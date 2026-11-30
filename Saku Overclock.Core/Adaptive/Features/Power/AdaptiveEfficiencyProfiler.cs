namespace Saku_Overclock.Core.Adaptive.Features.Power;

/// <summary>
///     Finds CPU efficiency sweet spot with a short power sweep under stable heavy load.
///     <para>
///         Level 0: limit = ceiling, measures natural demand P0 and performance (frequency * usage).
///         Levels 1..3: limit = 85%, 72%, 60% of P0. Performance vs power is concave (hyperbola-like),
///         elasticity e = d ln(Perf) / d ln(Power) falls with power: ~1 at low power, ~0.2 at the top.
///         Sweet spot = power where e crosses the threshold (default 0.5: +10% power gives +5% performance),
///         interpolated in log space between segment midpoints.
///     </para>
/// </summary>
public sealed class AdaptiveEfficiencyProfiler
{
    public readonly record struct Point(double Power, double Performance);

    /// <param name="SweetSpot">Sweet spot power, W. NaN if the sweep was invalid</param>
    /// <param name="OpenEnded">CPU is still efficient at its natural demand, real sweet spot may be higher</param>
    /// <param name="Points">Measured points, power descending</param>
    /// <param name="Elasticities">Per segment elasticity</param>
    /// <param name="Error">Failure reason</param>
    public sealed record Result(
        double SweetSpot,
        bool OpenEnded,
        IReadOnlyList<Point> Points,
        IReadOnlyList<double> Elasticities,
        string? Error);

    private static readonly double[] LevelRatios = [0.85, 0.72, 0.6];

    private readonly List<Point> _points = new(4);
    private readonly List<double> _targets = new(4);
    private double _floor;
    private double _settle;
    private double _measure;
    private double _threshold;
    private double _levelTime;
    private double _sumPower;
    private double _sumPerformance;
    private int _samples;

    public bool IsRunning { get; private set; }
    public int Level { get; private set; }
    public double Target => IsRunning ? _targets[Level] : double.NaN;

    public void Begin(double ceiling, double floor, double settleSeconds, double measureSeconds, double threshold)
    {
        _points.Clear();
        _targets.Clear();
        _targets.Add(ceiling);
        _floor = floor;
        _settle = settleSeconds;
        _measure = measureSeconds;
        _threshold = threshold;
        Level = 0;
        ResetLevel();
        IsRunning = true;
    }

    public void Abort()
    {
        IsRunning = false;
        _points.Clear();
    }

    /// <returns>Result when the sweep is finished, null while running</returns>
    public Result? Update(double power, double performance, double dt)
    {
        if (!IsRunning)
        {
            return null;
        }

        _levelTime += dt;
        if (_levelTime > _settle && power > 0 && performance > 0)
        {
            _sumPower += power;
            _sumPerformance += performance;
            _samples++;
        }

        if (_levelTime < _settle + _measure)
        {
            return null;
        }

        if (_samples == 0)
        {
            return Finish("no samples");
        }

        var point = new Point(_sumPower / _samples, _sumPerformance / _samples);
        _points.Add(point);

        if (Level == 0)
        {
            foreach (var ratio in LevelRatios)
            {
                var target = point.Power * ratio;
                if (target >= _floor + 1)
                {
                    _targets.Add(target);
                }
            }

            if (_targets.Count < 3)
            {
                return Finish("not enough range above floor");
            }
        }

        if (_points.Count == _targets.Count)
        {
            return Finish(null);
        }

        Level++;
        ResetLevel();
        return null;
    }

    private Result Finish(string? error)
    {
        IsRunning = false;
        var points = _points.ToArray();
        return error != null
            ? new Result(double.NaN, false, points, [], error)
            : Compute(points, _threshold);
    }

    private void ResetLevel()
    {
        _levelTime = _sumPower = _sumPerformance = 0;
        _samples = 0;
    }

    public static Result Compute(IReadOnlyList<Point> points, double threshold)
    {
        var e = new double[points.Count - 1];
        var mid = new double[points.Count - 1];
        for (var k = 0; k < e.Length; k++)
        {
            var upper = points[k];
            var lower = points[k + 1];
            if (lower.Power > upper.Power * 0.97)
            {
                // Lowering the limit did not lower power: limit is not effective, sweep is meaningless
                return new Result(double.NaN, false, points, e, $"power did not follow the limit at level {k + 1}");
            }

            mid[k] = Math.Sqrt(upper.Power * lower.Power);
            e[k] = upper.Performance <= lower.Performance
                ? 0 // Less power cost nothing: inefficient above
                : Math.Clamp(Math.Log(upper.Performance / lower.Performance) / Math.Log(upper.Power / lower.Power), 0, 2);
        }

        if (e[0] >= threshold)
        {
            return new Result(points[0].Power, true, points, e, null);
        }

        for (var k = 1; k < e.Length; k++)
        {
            if (e[k] < threshold)
            {
                continue;
            }

            // Crossing between mid[k] (efficient) and mid[k-1] (inefficient), log interpolation
            var t = (e[k] - threshold) / (e[k] - e[k - 1]);
            var sweet = Math.Exp(Math.Log(mid[k]) + t * (Math.Log(mid[k - 1]) - Math.Log(mid[k])));
            return new Result(sweet, false, points, e, null);
        }

        // Inefficient everywhere in the measured range
        return new Result(points[^1].Power, false, points, e, null);
    }
}
