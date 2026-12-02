using Saku_Overclock.Shared;

namespace Saku_Overclock.Core.Adaptive.Features.Undervolting;

/// <summary>
///     Enabled core of the CPU
/// </summary>
/// <param name="Slot">Physical slot = index in CurveOptimizerCores (CCD * 8 + core, CCD * cores per CCD above 8)</param>
/// <param name="Ccd">Physical CCD index</param>
/// <param name="Core">Physical core index inside the CCD</param>
/// <param name="Mask">SMU core mask of the slot (from the APOB map when available)</param>
/// <param name="LogicalCore">Logical core number in OS order (processor number / threads per core), -1 unknown</param>
/// <param name="Group">
///     Silicon group: CCD index on multi CCD parts. The first group is the sensitive one (X3D cache CCD, P-cores),
///     deeper offsets are allowed for the other groups
/// </param>
public readonly record struct AdaptiveUndervoltSlot(int Slot, int Ccd, int Core, uint Mask, int LogicalCore, int Group);

/// <summary>
///     Curve Optimizer capabilities, probed by the service (features have no SMU access).
///     "Verified" means a Set followed by Get returned the written value
/// </summary>
public sealed record AdaptiveUndervoltCapabilities(
    CodenameGeneration Generation,
    string CodeName,
    string CpuName,
    bool IsDesktop,
    bool IsX3D,
    int PhysicalCores,
    int ThreadsPerCore,
    bool PerCoreCommand,
    bool AllCoreCommand,
    bool ReadBackAvailable,
    bool HasCoreMap,
    uint OcCapsRaw,
    string Notes,
    IReadOnlyList<AdaptiveUndervoltSlot> Slots)
{
    /// <summary>
    ///     Current margin of a slot (service side SMU call), null when the platform cannot report it.
    ///     Slot -1 is the all-core pseudo slot
    /// </summary>
    public Func<int, int?>? ReadSlot { get; init; }

    /// <summary>
    ///     Direct SMU write used only for the availability probe (the calibration itself goes through the
    ///     preset pipeline). True when the SMU accepted the command
    /// </summary>
    public Func<int, int, bool>? WriteSlot { get; init; }

    /// <summary>
    ///     System crash in the previous session (Kernel-Power 41 / 6008 / BugCheck)
    /// </summary>
    public bool PreviousSessionCrashed { get; init; }

    public bool IsSupported => Slots.Count > 0 && (PerCoreCommand || AllCoreCommand);

    /// <summary>
    ///     CPU identity for stored calibration results: the same generation with the same core layout may reuse
    ///     them, a different generation never does (CodeName is stored for diagnostics only)
    /// </summary>
    public string Signature => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"{Generation}|{string.Join(",", Slots.Select(s => s.Slot))}");

    public string SlotSummary => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"{Slots.Count} cores, {(HasCoreMap ? "APOB map" : "index map")}, caps 0x{OcCapsRaw:X8}");
}
