using Saku_Overclock.Shared;

namespace Saku_Overclock.Core.Adaptive.Features.Power;

/// <summary>
///     Device form factor. Defines conservative priors (cooling is unknown until learned by thermal model)
/// </summary>
public enum AdaptiveDeviceClass : byte
{
    /// <summary>
    ///     Not detected. Resolved at runtime: battery present → Laptop, otherwise Nettop
    /// </summary>
    Unknown,
    Desktop,
    Laptop,
    Nettop,
    Handheld,
    Tablet
}

public static class AdaptiveDeviceClassifier
{
    /// <param name="chassisType">SMBIOS system enclosure type (DSP0134 7.4.1), 0 if unknown</param>
    /// <param name="cpuName">CPU brand string</param>
    /// <param name="generation">Codename generation</param>
    /// <param name="desktopPlatform">Socketed desktop CPU (desktop SMU and PM table semantics)</param>
    public static AdaptiveDeviceClass Classify(int chassisType, string? cpuName, CodenameGeneration generation,
        bool desktopPlatform)
    {
        var name = cpuName ?? string.Empty;

        // Steam Deck (Van Gogh), ROG Ally / Legion Go (Z1), Z2 family
        if (generation == CodenameGeneration.Ff3
            || name.Contains("Custom APU", StringComparison.OrdinalIgnoreCase)
            || name.Contains(" Z1", StringComparison.Ordinal)
            || name.Contains(" Z2", StringComparison.Ordinal))
        {
            return AdaptiveDeviceClass.Handheld;
        }

        switch (chassisType)
        {
            case 11: // HandHeld
                return AdaptiveDeviceClass.Handheld;
            case 30 or 32: // Tablet, Detachable
                return AdaptiveDeviceClass.Tablet;
            case 8 or 9 or 10 or 14 or 31: // Portable, Laptop, Notebook, SubNotebook, Convertible
                return AdaptiveDeviceClass.Laptop;
            case 4 or 5 or 13 or 15 or 16 or 24 or 34 or 35 or 36:
                // LowProfileDesktop, PizzaBox, AllInOne, SpaceSaving, LunchBox, SealedCase, Embedded, MiniPc, StickPc
                // Small chassis means small cooler, even with a socketed CPU (DeskMini etc.)
                return AdaptiveDeviceClass.Nettop;
            case 3 or 6 or 7: // Desktop, MiniTower, Tower
                // Mini PCs with mobile APU very often report "Desktop"
                return desktopPlatform ? AdaptiveDeviceClass.Desktop : AdaptiveDeviceClass.Nettop;
            default:
                return desktopPlatform ? AdaptiveDeviceClass.Desktop : AdaptiveDeviceClass.Unknown;
        }
    }

    /// <summary>
    ///     Socketed desktop model by brand string suffix: "Ryzen 7 5700G", "Ryzen 5 8600GE", "Ryzen 9 7900X3D".
    ///     Mobile: "Ryzen 7 4800H with Radeon Graphics", "7840HS", "5800U".
    ///     Only the model token is inspected ("Graphics" must not be mistaken for a G suffix)
    /// </summary>
    public static bool IsDesktopModelName(string? cpuName)
    {
        if (string.IsNullOrWhiteSpace(cpuName))
        {
            return false;
        }

        foreach (var token in cpuName.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var digits = 0;
            while (digits < token.Length && char.IsAsciiDigit(token[digits]))
            {
                digits++;
            }

            if (digits != 4)
            {
                continue; // Not a model number (series "7", "PRO", "AI", "370" etc.)
            }

            var suffix = token[digits..].ToUpperInvariant();
            return suffix is "" or "G" or "GE" or "GT" or "X" or "XT" or "X3D" or "F";
        }

        return false;
    }
}
