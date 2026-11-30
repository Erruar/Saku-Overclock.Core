using Saku_Overclock.Shared;

namespace Saku_Overclock.Core.Adaptive.Features.Power;

/// <summary>
///     Static platform power information. Reported once by the service (features have no SMU access).
///     Raw SMU values are passed as is, normalization and validation is done by <see cref="AdaptivePowerEnvelope" />
/// </summary>
/// <param name="Generation">Codename generation</param>
/// <param name="IsDesktop">Desktop SMU / PM table semantics (PPT instead of STAPM/Fast/Slow)</param>
/// <param name="DeviceClass">Form factor</param>
/// <param name="ChassisType">Raw SMBIOS enclosure type (diagnostics)</param>
/// <param name="CpuName">CPU brand string (diagnostics)</param>
/// <param name="CodeName">ZenStates codename (KrackanPoint, StrixPoint...), finer than generation</param>
/// <param name="SystemPowerLimit">Configured sustained power (TDP on desktop), raw</param>
/// <param name="FusedPowerLimit">Fused power limit (PPT on desktop), raw</param>
/// <param name="FusedSlowLimit">Fused slow limit, raw</param>
/// <param name="FusedFastLimit">Fused fast limit, raw</param>
public sealed record AdaptivePowerPlatformInfo(
    CodenameGeneration Generation,
    bool IsDesktop,
    AdaptiveDeviceClass DeviceClass,
    int ChassisType,
    string CpuName,
    string CodeName,
    double SystemPowerLimit,
    double FusedPowerLimit,
    double FusedSlowLimit,
    double FusedFastLimit);
