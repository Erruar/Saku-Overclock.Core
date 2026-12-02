using Saku_Overclock.Shared;

namespace Saku_Overclock.Core.Adaptive.Features.Undervolting;

public enum AdaptiveUndervoltMode : byte
{
    None,

    /// <summary>
    ///     One offset for every core (<c>CpuCurveOptimizerUndervoltingLevel</c>)
    /// </summary>
    AllCore,

    /// <summary>
    ///     Offset per core (<c>CurveOptimizerCores</c>, per core mode)
    /// </summary>
    PerCore
}

/// <summary>
///     Per generation safety rules for automatic undervolting (field experience):
///     <list type="bullet">
///         <item>Fp4: all-core, aggressive tip curve, about -41 lives. Zen1 "Get" reports a voltage estimate,
///             so the write is verified by stability, not by readback</item>
///         <item>Am4V1: "fixed voltage", not a curve offset. Excluded from automatic mode</item>
///         <item>Fp5: all-core only (per-core is broken almost everywhere). The offset also moves the iGPU,
///             so the depth is kept moderate</item>
///         <item>Am4V2, Fp6: per-core preferred, never below -30 (below that the firmware arithmetic breaks)</item>
///         <item>Ff3 (Steam Deck): per-core, -20 crashed on some units, -50 stable on others</item>
///         <item>Fp7, Fp8, Am5: per-core, down to -50. Heterogeneous parts exist</item>
///         <item>Unknown: nothing is available, nothing is applied</item>
///     </list>
/// </summary>
/// <param name="Mode">Selected mode</param>
/// <param name="MaxDepth">Deepest allowed margin (negative), platform limit</param>
/// <param name="SensitiveCap">Depth cap of the first group (X3D cache CCD, P-cores)</param>
/// <param name="DeepCap">Depth cap of the other groups (cache-less CCD, E-cores)</param>
/// <param name="RequiresVerifiedWrite">The mode is dropped when a Set is not confirmed by Get (Fp6 and newer)</param>
/// <param name="Description">Diagnostics</param>
public readonly record struct AdaptiveUndervoltLimits(
    AdaptiveUndervoltMode Mode,
    int MaxDepth,
    int SensitiveCap,
    int DeepCap,
    bool RequiresVerifiedWrite,
    string Description)
{
    public bool IsSupported => Mode != AdaptiveUndervoltMode.None && MaxDepth < 0;

    /// <summary>
    ///     Group depth cap. A homogeneous single group CPU may use the full platform depth, except X3D parts,
    ///     where the cache CCD is the sensitive one. With several groups the first is the sensitive one
    ///     (X3D cache CCD, P-cores), the others can go deeper
    /// </summary>
    public int CapForGroup(int group, int groups, bool isX3D)
    {
        if (groups <= 1)
        {
            return isX3D ? Math.Max(MaxDepth, SensitiveCap) : MaxDepth;
        }

        return group <= 0 ? Math.Max(MaxDepth, SensitiveCap) : Math.Max(MaxDepth, DeepCap);
    }

    public static AdaptiveUndervoltLimits Build(AdaptiveUndervoltCapabilities caps, AdaptiveUndervoltOptions opt)
    {
        var hasPerCore = caps.PerCoreCommand && caps.Slots.Count > 0;
        var hasAllCore = caps.AllCoreCommand;

        switch (caps.Generation)
        {
            case CodenameGeneration.Unknown:
                return new AdaptiveUndervoltLimits(AdaptiveUndervoltMode.None, 0, 0, 0, false,
                    "unknown platform, Curve Optimizer is not used");

            case CodenameGeneration.Am4V1:
                return new AdaptiveUndervoltLimits(AdaptiveUndervoltMode.None, 0, 0, 0, false,
                    "Am4V1 fixes the voltage instead of shifting the curve, automatic mode is not safe");

            case CodenameGeneration.Fp4:
                return hasAllCore
                    ? new AdaptiveUndervoltLimits(AdaptiveUndervoltMode.AllCore, -40, -40, -40, false,
                        "Fp4 all-core, practical limit is about -41")
                    : new AdaptiveUndervoltLimits(AdaptiveUndervoltMode.None, 0, 0, 0, false,
                        "Fp4: the all-core command is not available");

            case CodenameGeneration.Fp5:
                // Per-core is broken almost everywhere; the all-core offset also moves the iGPU voltage
                return hasAllCore
                    ? new AdaptiveUndervoltLimits(AdaptiveUndervoltMode.AllCore, -40, -40, -40, false,
                        "Fp5 all-core only, the iGPU shares the offset (moderate depth keeps display switching alive)")
                    : new AdaptiveUndervoltLimits(AdaptiveUndervoltMode.None, 0, 0, 0, false,
                        "Fp5: the all-core command is not available");
        }

        var maxDepth = caps.Generation switch
        {
            CodenameGeneration.Am4V2 or CodenameGeneration.Fp6 => -30, // Below -30 the firmware arithmetic breaks
            _ => -50 // Ff3, Fp7, Fp8, Am5
        };

        // Newer mobile firmware either applies the write or refuses it silently: Set + Get is the only honest check
        var needsVerified = caps.Generation is CodenameGeneration.Fp6
            or CodenameGeneration.Fp7
            or CodenameGeneration.Fp8;

        var verifiedNote = caps.ReadBackAvailable ? "" : ", readback unavailable";

        if (hasPerCore)
        {
            return new AdaptiveUndervoltLimits(AdaptiveUndervoltMode.PerCore, maxDepth,
                opt.SensitiveGroupCap, opt.DeepGroupCap, needsVerified,
                $"{caps.Generation} per-core, max {maxDepth}{verifiedNote}");
        }

        if (hasAllCore)
        {
            return new AdaptiveUndervoltLimits(AdaptiveUndervoltMode.AllCore, maxDepth,
                maxDepth, maxDepth, needsVerified,
                $"{caps.Generation} all-core, max {maxDepth}{verifiedNote}");
        }

        return new AdaptiveUndervoltLimits(AdaptiveUndervoltMode.None, 0, 0, 0, false,
            $"{caps.Generation}: Curve Optimizer is not available ({caps.Notes})");
    }
}
