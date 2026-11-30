using Saku_Overclock.Shared;

namespace Saku_Overclock.Core.Adaptive.Features.Power;

/// <summary>
///     Nominal platform power envelope. Built once from <see cref="AdaptivePowerPlatformInfo" />.
///     Mobile: N = configured sustained (STAPM), sources: system limit → fused → codename default.
///     Desktop: N = PPT, sources: fused PPT (if consistent with TDP) → TDP * 1.35. No guessing on desktop.
///     Fused limits are not always available (or valid), so they are treated as a hint only
/// </summary>
public readonly record struct AdaptivePowerEnvelope(
    bool IsSupported,
    bool IsDesktop,
    bool SupportsStt,
    double Nominal,
    double NominalFast,
    string Source)
{
    private const double DesktopPptToTdp = 1.35;

    public static AdaptivePowerEnvelope Build(AdaptivePowerPlatformInfo info)
    {
        // Bristol uses STAPM in percents, unknown platforms have no reliable baseline
        if (info.Generation is CodenameGeneration.Fp4 or CodenameGeneration.Unknown)
        {
            return Unsupported("unsupported generation");
        }

        return info.IsDesktop ? BuildDesktop(info) : BuildMobile(info);
    }

    private static AdaptivePowerEnvelope BuildDesktop(AdaptivePowerPlatformInfo info)
    {
        var tdp = Normalize(info.SystemPowerLimit, 25, 250);
        var fused = Normalize(info.FusedPowerLimit, 35, 350);

        double ppt;
        string source;
        if (tdp > 0 && fused >= tdp && fused <= tdp * 1.6)
        {
            (ppt, source) = (fused, "fused PPT");
        }
        else if (tdp > 0)
        {
            (ppt, source) = (tdp * DesktopPptToTdp, "TDP*1.35");
        }
        else if (fused > 0)
        {
            (ppt, source) = (fused, "fused PPT (no TDP)");
        }
        else
        {
            // Capping a 170 W CPU to a guessed value is worse than doing nothing
            return Unsupported("desktop power limits unavailable");
        }

        return new AdaptivePowerEnvelope(true, true, false, ppt, ppt, source);
    }

    private static AdaptivePowerEnvelope BuildMobile(AdaptivePowerPlatformInfo info)
    {
        var (min, max) = info.Generation is CodenameGeneration.Fp8 or CodenameGeneration.Am5
            ? (4d, 160d)
            : (4d, 90d);

        var system = Normalize(info.SystemPowerLimit, min, max);
        var fused = Normalize(info.FusedPowerLimit, min, max);

        double nominal;
        string source;
        if (system > 0 && fused > 0)
        {
            // Fused value far from configured one is most likely garbage or a different unit
            (nominal, source) = fused >= system * 0.5 && fused <= system * 2.5
                ? (Math.Min(system, fused), "system+fused")
                : (system, "system");
        }
        else if (system > 0)
        {
            (nominal, source) = (system, "system");
        }
        else if (fused > 0)
        {
            (nominal, source) = (fused, "fused");
        }
        else
        {
            (nominal, source) = (DefaultNominal(info), "default");
        }

        // Same mobile restriction as OcFinder: Strix Halo / Dragon Range may go higher
        if (info.Generation is not (CodenameGeneration.Fp8 or CodenameGeneration.Am5))
        {
            nominal = Math.Min(nominal, 54);
        }

        var fusedFast = Normalize(info.FusedFastLimit, min, max);
        var nominalFast = fusedFast >= nominal && fusedFast <= nominal * 2.5
            ? fusedFast
            : nominal * 1.3;

        var supportsStt = info.Generation is CodenameGeneration.Fp6 or CodenameGeneration.Ff3
            or CodenameGeneration.Fp7 or CodenameGeneration.Fp8;

        return new AdaptivePowerEnvelope(true, false, supportsStt, nominal, nominalFast, source);
    }

    private static AdaptivePowerEnvelope Unsupported(string reason) => new(false, false, false, 0, 0, reason);

    /// <summary>
    ///     SMU may report watts or milliwatts depending on firmware. Returns 0 if value is not plausible
    /// </summary>
    private static double Normalize(double raw, double min, double max)
    {
        if (!double.IsFinite(raw) || raw <= 0)
        {
            return 0;
        }

        if (raw > 1000)
        {
            raw /= 1000.0;
        }

        return raw >= min && raw <= max ? raw : 0;
    }

    private static double DefaultNominal(AdaptivePowerPlatformInfo info)
    {
        if (info.DeviceClass is AdaptiveDeviceClass.Handheld or AdaptiveDeviceClass.Tablet)
        {
            return 15;
        }

        return info.Generation switch
        {
            CodenameGeneration.Fp5 or CodenameGeneration.Ff3 => 15,
            CodenameGeneration.Fp8 => 28,
            CodenameGeneration.Am5 => 55,
            _ => 20
        };
    }
}
