namespace Saku_Overclock.Core.Adaptive.Features.Undervolting;

/// <summary>
///     Snapshot of <see cref="AdaptiveUndervoltFeature" /> state for UI and overlays
/// </summary>
/// <param name="Slots">
///     Applied margin per core slot (index = CCD * 8 + core), int.MinValue for a slot the CPU does not have
/// </param>
public readonly record struct AdaptiveUndervoltMetrics(
    bool IsActive,
    string Stage,
    string Phase,
    string Mode,
    string Status,
    int AppliedMin,
    int AppliedMax,
    double AppliedAvg,
    int AppliedCount,
    int TestedSlot,
    int TestedLevel,
    double ConfirmSeconds,
    double ConfirmProgress,
    int Failures,
    int WheaErrors,
    int Crashes,
    int[] Slots,
    bool Verified,
    uint OcCapsRaw,
    string Detail);
