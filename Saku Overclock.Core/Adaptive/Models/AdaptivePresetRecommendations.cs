using System.Numerics;

namespace Saku_Overclock.Core.Adaptive.Models;

/// <summary>
///    Set of recommendations for adaptive functions
/// </summary>
public sealed class AdaptivePresetRecommendations
{
    private const int SlotCount = 32;
    private const double Epsilon = 1e-6;

    private readonly double[] _values = new double[SlotCount];
    private readonly AdaptiveReason[] _reasons = new AdaptiveReason[SlotCount];
    private AdaptiveParameter _writable; // Allowed options

    public AdaptiveParameter Mask
    {
        get;
        private set;
    }

    public bool IsEmpty => Mask == AdaptiveParameter.None;

    internal void BeginFeature(AdaptiveParameter owned) => _writable = owned;

    public void Set(AdaptiveParameter parameter, double value, AdaptiveReason reason = AdaptiveReason.None)
    {
        if (BitOperations.PopCount((uint)parameter) != 1 || (_writable & parameter) != parameter)
        {
            throw new InvalidOperationException(
                $"Feature tried to write {parameter}, but owns only {_writable}");
        }

        if (!double.IsFinite(value))
        {
            return;
        }

        var slot = BitOperations.TrailingZeroCount((uint)parameter);
        _values[slot] = value;
        _reasons[slot] = reason;
        Mask |= parameter;
    }

    public bool TryGet(AdaptiveParameter parameter, out double value)
    {
        if ((Mask & parameter) != parameter)
        {
            value = 0;
            return false;
        }

        value = _values[BitOperations.TrailingZeroCount((uint)parameter)];
        return true;
    }

    public AdaptiveReason GetReason(AdaptiveParameter parameter)
        => (Mask & parameter) == parameter
            ? _reasons[BitOperations.TrailingZeroCount((uint)parameter)]
            : AdaptiveReason.None;

    public void Clear() => Mask = AdaptiveParameter.None;

    /// <summary>
    ///     Remove parameter values when function is disabled
    /// </summary>
    public void ClearOwned(AdaptiveParameter owned) => Mask &= ~owned;

    /// <summary>
    ///     Add fresh recommendations to the accumulated set 
    /// </summary>
    /// <returns>true if something changed</returns>
    public bool MergeFrom(AdaptivePresetRecommendations fresh)
    {
        var changed = false;
        var remaining = (uint)fresh.Mask;
        while (remaining != 0)
        {
            var bit = remaining & (~remaining + 1);
            remaining ^= bit;

            var slot = BitOperations.TrailingZeroCount(bit);
            var parameter = (AdaptiveParameter)bit;
            var newValue = fresh._values[slot];

            if ((Mask & parameter) == 0 || Math.Abs(_values[slot] - newValue) > Epsilon)
            {
                changed = true;
            }

            _values[slot] = newValue;
            _reasons[slot] = fresh._reasons[slot];
            Mask |= parameter;
        }

        return changed;
    }
}