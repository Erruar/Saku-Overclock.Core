using Saku_Overclock.Core.Adaptive.Features.Power;
using Saku_Overclock.Shared;

namespace Saku_Overclock.Core.Adaptive.Features.BoostDuration;

/// <summary>
///     Boost time rules of the platform. Slow = STAPM time (long boost, "sustain hold"), fast = slow PPT time.
///     Both in seconds
/// </summary>
/// <param name="IsSupported">Boost times are meaningful and settable</param>
/// <param name="HasFast">Platform has the fast (slow PPT) time</param>
/// <param name="SlowMin">Minimum slow time we set</param>
/// <param name="SlowMax">Maximum slow time we raise to (a static vendor value above it is kept)</param>
/// <param name="SlowHardMax">Firmware / driver limit, nothing above it has effect</param>
/// <param name="SlowDefault">Slow time when nothing is known</param>
/// <param name="FastMin">Minimum fast time</param>
/// <param name="FastMax">Maximum fast time</param>
/// <param name="FastDefault">Fast time when nothing is known</param>
/// <param name="TrustSensors">PM table times are real values (not "always 1" or dynamic)</param>
/// <param name="Description">Diagnostics</param>
public readonly record struct AdaptiveTurboLimits(
    bool IsSupported,
    bool HasFast,
    double SlowMin,
    double SlowMax,
    double SlowHardMax,
    double SlowDefault,
    double FastMin,
    double FastMax,
    double FastDefault,
    bool TrustSensors,
    string Description)
{
    public static AdaptiveTurboLimits Build(AdaptivePowerPlatformInfo info)
    {
        if (info.Generation == CodenameGeneration.Unknown)
        {
            return Unsupported("unknown platform");
        }

        if (info.IsDesktop)
        {
            // Desktop SMU does not use STAPM, boost times change nothing (Dragon Range laptops included)
            return Unsupported("desktop: STAPM is not used");
        }

        if (info.Generation == CodenameGeneration.Fp4)
        {
            // Bristol / Carrizo / Stoney: no fast time, ZenStates clamps STAPM time to 180 s.
            // Vendors use 200 s (passive: 800-2500), so the clamp is the effective value
            return new AdaptiveTurboLimits(true, false, 60, 180, 180, 180, 0, 0, 0, true, "Fp4: slow only, max 180 s");
        }

        if (info.Generation == CodenameGeneration.Fp8
            || info.CodeName.StartsWith("Krackan", StringComparison.OrdinalIgnoreCase))
        {
            // Strix Point / Strix Halo / Krackan: firmware caps 30 / 5, PM table times are dynamic or "always 1"
            return new AdaptiveTurboLimits(true, true, 30, 30, 30, 30, 5, 5, 5, false, "Strix/Krackan: fixed 30/5 s");
        }

        var slowDefault = info.DeviceClass switch
        {
            AdaptiveDeviceClass.Tablet => 500, // Passive chassis heats slowly, vendors use long STAPM windows
            AdaptiveDeviceClass.Nettop => 400,
            AdaptiveDeviceClass.Handheld => 200,
            _ => 300
        };

        return new AdaptiveTurboLimits(true, true, 60, 600, 3000, slowDefault, 2, 10, 5, true,
            $"{info.Generation}: slow 60..600 s, fast 2..10 s");
    }

    private static AdaptiveTurboLimits Unsupported(string reason) =>
        new(false, false, 0, 0, 0, 0, 0, 0, 0, false, reason);
}
