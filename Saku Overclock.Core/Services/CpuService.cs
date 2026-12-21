using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Saku_Overclock.Core.Adaptive.Contracts;
using Saku_Overclock.Core.Adaptive.Features.Power;
using Saku_Overclock.Core.Adaptive.Features.Undervolting;
using Saku_Overclock.Core.Adaptive.Models;
using ZenStates.Core;
using Saku_Overclock.Shared;
using Saku_Overclock.Core.Contracts;
using Saku_Overclock.Shared.Models;
using ZenStates.Core.Drivers;
using ZenStates.Core.Hardware;
using ZenStates.Core.Hardware.Smu;
using ZenStates.Core.PawnIo;
using static ZenStates.Core.Cpu;

namespace Saku_Overclock.Core.Services;

public class CpuService : ICpuService
{
    private readonly Cpu? _cpu;
    private readonly CodeName _codeName;
    private readonly ILogger<CpuService> _logger;
    private readonly IAdaptiveFeatureHost _adaptiveHost;
    private readonly ISafeGuardsService _safeGuardsService;
    private int _adaptivePlatformReported;

    /// <summary>
    ///     Slot (index in CurveOptimizerCores) to physical core map, built from the APOB table once
    /// </summary>
    private readonly List<AdaptiveUndervoltSlot> _undervoltSlots = [];
    private readonly Lock _undervoltSlotsLock = new();

    /// <summary>
    ///     Memory side reference clock, measured once in the background (AM4 and AM5 only)
    /// </summary>
    private readonly Task _memoryBclkDetection = Task.CompletedTask;

    /// <summary>
    ///     Measured memory BCLK / 100: MCLK and FCLK read from the memory clock ratio
    /// </summary>
    private float _memoryBclkMultiplier = 1f;

    /// <summary>
    ///     Measured memory BCLK / the BCLK ZenStates-Core already applies to the PM table clocks (PLL register or 100)
    /// </summary>
    private float _memoryBclkCorrection = 1f;

    public bool IsAvailable { get; }

    public CpuService(IAdaptiveFeatureHost adaptiveHost, ISafeGuardsService safeGuardsService,
        ILogger<CpuService> logger)
    {
        _adaptiveHost = adaptiveHost;
        _safeGuardsService = safeGuardsService;
        _logger = logger;
        
        try
        {
            if (!PawnIo.IsInstalled)
            {
                IsAvailable = false;
                return;
            }

            _cpu = new Cpu(new CoreOptions
            {
                PrintSerialNumbers = true,
                SpdLoadInBackground = true,
                IoModule = default,
                Timings = new CoreOptions.ModuleSettings { Enabled =  false },
                Aod = new CoreOptions.ModuleSettings { Enabled =  false },
                Wmi = new CoreOptions.ModuleSettings { Enabled =  false },
                Sensors = new CoreOptions.ModuleSettings { Enabled =  false },
                ApobDriver = ApobDriverType.Auto,
                MeasureMemoryBclk = false,
                MemoryBclkRefreshIntervalMs = 0,
                InitProgress = null,
                VerboseProgress = false
            });
            _codeName = _cpu.info.codeName;

            IsAvailable = true;
            logger.LogInformation("Cpu service initialized.");
            if (_cpu.LastError != null) logger.LogError("CRITICAL: Last Error was {Exception}", _cpu.LastError);

            if (GetCodenameGeneration() is CodenameGeneration.Am5 or CodenameGeneration.Am4V1 or CodenameGeneration.Am4V2)
            {
                _memoryBclkDetection = Task.Run(DetectMemoryBclk);
            }
        }
        catch (Exception e)
        {
            logger.LogError(e, "CRITICAL: ZenStates-Core Service start Error");
            IsAvailable = false;
        }
    }

    public bool? IsPlatformPc()
    {
        if (_cpu == null) return null;
        if (_codeName is CodeName.Carrizo 
            or CodeName.BristolRidge or CodeName.StoneyRidge
            or CodeName.RavenRidge or CodeName.Picasso 
            or CodeName.Renoir or CodeName.Cezanne 
            or CodeName.Phoenix or CodeName.Phoenix2)
        {
            if (_cpu.info.cpuName.Contains('G') ||
                _cpu.info.cpuName.Contains("GE") ||
                (_cpu.info.cpuName.Contains('X') && !_cpu.info.cpuName.Contains("HX")) ||
                _cpu.info.cpuName.Contains('F') ||
                (_cpu.info.cpuName.Contains("X3D") && !_cpu.info.cpuName.Contains("HX3D")) ||
                _cpu.info.cpuName.Contains("XT")
               )
            {
                return true;
            }
            return false;        
        }

        if (IsPlatformPcByCodename() == true)
        {
            return true;
        }

        return null;
    }

    public bool? IsPlatformPcByCodename()
    {
        return _codeName switch
        {
            CodeName.BristolRidge or CodeName.Carrizo or CodeName.StoneyRidge => true,
            CodeName.SummitRidge or CodeName.PinnacleRidge => true,
            CodeName.RavenRidge or CodeName.Picasso or CodeName.Dali or CodeName.FireFlight => false,
            CodeName.Matisse or CodeName.Vermeer => true,
            CodeName.Renoir or CodeName.Lucienne or CodeName.Cezanne => false,
            CodeName.VanGogh => false,
            CodeName.KrackanPoint or CodeName.KrackanPoint2 => false,
            CodeName.Mendocino or CodeName.Rembrandt or CodeName.Phoenix or CodeName.Phoenix2 or CodeName.HawkPoint or CodeName.StrixPoint or CodeName.StrixHalo => false,
            CodeName.GraniteRidge or CodeName.Genoa or CodeName.Bergamo or CodeName.Raphael or CodeName.DragonRange => true,
            _ => null,
        };
    }

    public byte SendSmuCommand(SmuAddressSet mailbox, uint command, ref uint[] arguments)
    {
        if (_cpu == null) return 48; // TimeoutMutexLock status byte representation

        var normalizedMailbox = new Mailbox
        {
            SMU_ADDR_MSG = mailbox.MsgAddress,
            SMU_ADDR_RSP = mailbox.RspAddress,
            SMU_ADDR_ARG = mailbox.ArgAddress
        };

        return (byte)_cpu.smu.SendSmuCommand(normalizedMailbox, command, ref arguments);
    }

    public CodenameGeneration GetCodenameGeneration()
    {
        switch (_codeName)
        {
            case CodeName.Carrizo:
            case CodeName.BristolRidge:
            case CodeName.StoneyRidge: return CodenameGeneration.Fp4;
            case CodeName.SummitRidge:
            case CodeName.PinnacleRidge: return CodenameGeneration.Am4V1;
            case CodeName.RavenRidge:
            case CodeName.Picasso:
            case CodeName.Dali:
            case CodeName.FireFlight: return CodenameGeneration.Fp5;
            case CodeName.Matisse:
            case CodeName.Vermeer: return CodenameGeneration.Am4V2;
            case CodeName.Renoir:
            case CodeName.Lucienne:
            case CodeName.Cezanne: return CodenameGeneration.Fp6;
            case CodeName.VanGogh: return CodenameGeneration.Ff3;
            case CodeName.Mendocino:
            case CodeName.Rembrandt:
            case CodeName.Phoenix:
            case CodeName.Phoenix2:
            case CodeName.HawkPoint:
            case CodeName.KrackanPoint:
            case CodeName.KrackanPoint2: return CodenameGeneration.Fp7;
            case CodeName.StrixPoint:
            case CodeName.StrixHalo: return CodenameGeneration.Fp8;
            case CodeName.Raphael:
            case CodeName.GraniteRidge:
            case CodeName.Genoa:
            case CodeName.StormPeak:
            case CodeName.DragonRange:
            case CodeName.Bergamo: return CodenameGeneration.Am5;
        }
        return CodenameGeneration.Unknown;
    }

    public bool IsRaven => _codeName == CodeName.RavenRidge;
    public bool IsDragonRange => _codeName == CodeName.DragonRange;
    public uint PhysicalCores => GetCodenameGeneration() == CodenameGeneration.Fp4 ? (uint)Environment.ProcessorCount : _cpu?.info.topology.physicalCores  ?? (uint)Environment.ProcessorCount;
    public uint[] CoreDisableMap => _cpu?.info.topology.coreDisableMap ?? [];
    public uint Cores => GetCodenameGeneration() == CodenameGeneration.Fp4 ? (uint)Environment.ProcessorCount : _cpu?.info.topology.cores ?? (uint)Environment.ProcessorCount;

    public SmuAddressSet Rsmu => new(_cpu?.smu.Rsmu?.SMU_ADDR_MSG ?? 0, _cpu?.smu.Rsmu?.SMU_ADDR_RSP ?? 0, _cpu?.smu.Rsmu?.SMU_ADDR_ARG ?? 0);
    public SmuAddressSet Mp1 => new(_cpu?.smu.Mp1Smu?.SMU_ADDR_MSG ?? 0, _cpu?.smu.Mp1Smu?.SMU_ADDR_RSP ?? 0, _cpu?.smu.Mp1Smu?.SMU_ADDR_ARG ?? 0);
    public SmuAddressSet Hsmp => new(_cpu?.smu.Hsmp?.SMU_ADDR_MSG ?? 0, _cpu?.smu.Hsmp?.SMU_ADDR_RSP ?? 0, _cpu?.smu.Hsmp?.SMU_ADDR_ARG ?? 0);

    public CpuFamily Family => (CpuFamily)(_cpu?.info.family ?? 0);

    public bool ReadMsr(uint index, ref uint eax, ref uint edx)
    {
        if (GetCodenameGeneration() == CodenameGeneration.Fp4)
        {
            var args = new uint[6];
            const uint bristolMonitoringV1Cmd = 0x13000004;
            const uint bristolMonitoringV1Rsp = 0x13000014;
            const uint bristolMonitoringV1Arg = 0x13000038;
            const uint bristolMonitoringV1SmcReadMsr = 0x4;
            args[0] = index;
            if ((SmuStatus)SendSmuCommand(
                new SmuAddressSet(
                    bristolMonitoringV1Cmd,
                    bristolMonitoringV1Rsp,
                    bristolMonitoringV1Arg),
                bristolMonitoringV1SmcReadMsr,
                ref args) == SmuStatus.Ok)
            {
                eax = args[0];
                edx = args[1];
                return true;
            }

            return false;
        } 
        
        return _cpu?.ReadMsr(index, ref eax, ref edx) ?? false;
    } 
    public bool WriteMsr(uint msr, uint eax, uint edx) => _cpu?.WriteMsr(msr, eax, edx) ?? false;

    public string CpuName => ReadCpuInformation().name;
    public bool Smt => _cpu?.systemInfo?.SMT ?? true;

    private static (string name, string baseClock) ReadCpuInformation()
    {
        const string key = @"HARDWARE\DESCRIPTION\System\CentralProcessor\0";
        using var reg = Registry.LocalMachine.OpenSubKey(key);
        var name = reg?.GetValue("ProcessorNameString") as string ?? "";
        var mhz = reg?.GetValue("~MHz")?.ToString() ?? "";
        return (name, mhz);
    }

    public CommonMotherBoardInfo MotherBoardInfo => new() 
    { 
        MotherBoardName = _cpu?.systemInfo?.MbName, 
        MotherBoardVendor = _cpu?.systemInfo?.MbVendor, 
        BiosVersion = _cpu?.systemInfo?.BiosVersion 
    };

    private static int ConfiguredMemorySpeed => SystemInfo.SMBios.MemoryDevices?.FirstOrDefault()?.ConfiguredSpeed ?? 0;

    public MemoryConfig GetMemoryConfig()
    {
        try
        {
            if (!IsAvailable || _cpu == null) throw new Exception("Core unavailable.");
            var memoryConfig = _cpu.GetMemoryConfig();
            var convertedModules = new List<MemoryModule>();
            foreach (var module in memoryConfig.Modules)
                convertedModules.Add(new MemoryModule
                {
                    Capacity = module.Capacity.ToString(),
                    Manufacturer = module.Manufacturer,
                    PartNumber = module.PartNumber
                });

            long freqFromRatio;
            string tcl, trcdwr, trcdrd, tras, trp, trc;

            if (GetCodenameGeneration() != CodenameGeneration.Fp4)
            {
                // Ryzen UMC
                var umcBase = _cpu.ReadDword(0x50200);
                var umcOffset1 = _cpu.ReadDword(0x50204);
                var umcOffset2 = _cpu.ReadDword(0x50208);

                freqFromRatio = ((MemType)memoryConfig.Type == MemType.Ddr4
                    ? (umcBase & 0x7F) / 3
                    : (umcBase & 0xFFFF) / 100) * 200;

                tcl = (umcOffset1 & 0x3F) + "T";
                trcdwr = ((umcOffset1 >> 24) & 0x3F) + "T";
                trcdrd = ((umcOffset1 >> 16) & 0x3F) + "T";
                tras = ((umcOffset1 >> 8) & 0x7F) + "T";
                trp = ((umcOffset2 >> 16) & 0x3F) + "T";
                trc = (umcOffset2 & 0xFF) + "T";
            }
            else
            {
                // Pre-Ryzen D18F2 DRAM registers 
                uint dramConfigHigh;
                uint dramTiming0;
                uint dramTiming1;
                
                // Базовый адрес MMIO для платформы
                uint mmioBase = 0xF8000000;
    
                // Смещение конфигурационного пространства для Bus 0, Dev 24 (0x18), Func 2
                // (0 << 20) | (24 << 15) | (2 << 12) = 0xC2000
                const uint pciOffsetBase = 0xC2000;

                // 0x94 = Bus 0, Dev 18h, Func 2, Reg 0x94
                _cpu.io.GetPhysLong(mmioBase + pciOffsetBase + 0x94u, out dramConfigHigh);
    
                // 0x200 = Bus 0, Dev 18h, Func 2, Reg 0x200 (ExtReg 2)
                _cpu.io.GetPhysLong(mmioBase + pciOffsetBase + 0x200u, out dramTiming0);
    
                // 0x204 = Bus 0, Dev 18h, Func 2, Reg 0x204 (ExtReg 2)
                _cpu.io.GetPhysLong(mmioBase + pciOffsetBase + 0x204u, out dramTiming1);
                
                var regValue = dramConfigHigh & 0x1F;

                switch (regValue)
                {
                    case 0x02: freqFromRatio = 400; break;
                    case 0x04: freqFromRatio = 667; break;
                    case 0x06: freqFromRatio = 800; break;
                    case 0x0A: freqFromRatio = 1066; break;
                    case 0x0E: freqFromRatio = 1333; break;
                    case 0x12: freqFromRatio = 1600; break;
                    case 0x16: freqFromRatio = 1866; break;
                    case 0x1A: freqFromRatio = 2133; break;
                    case 0x1F: freqFromRatio = 2400; break;
                    default: 
                        freqFromRatio = 400 + regValue * 200 / 3;
                        break;
                }

                tcl = (dramTiming0 & 0x1F) + "T"; // bits 0-4
                trcdwr = trcdrd = ((dramTiming0 >> 8) & 0x1F) + "T"; // bits 8-12, same for both

                trp = ((dramTiming0 >> 16) & 0x1F) + "T"; // bits 16-20
                tras = ((dramTiming0 >> 24) & 0x3F) + "T"; // bits 24-29

                trc = (dramTiming1 & 0x3F) + "T"; // bits 0-5 from 0x204
            }

            // BCLK overclock moves the memory clock away from its ratio
            WaitMemoryBclk();
            freqFromRatio = (long)Math.Round(freqFromRatio * Volatile.Read(ref _memoryBclkMultiplier));

            var memorySpeed = (int)Math.Round(SocMemoryClock * 2);
            if (memorySpeed == 0) memorySpeed = ConfiguredMemorySpeed;

            return new MemoryConfig
            {
                Type = (MemType)memoryConfig.Type,
                TotalCapacity = (int)(memoryConfig.TotalCapacity.SizeInBytes / 1073741824),
                Modules = convertedModules,
                MemorySpeed = memorySpeed,
                FrequencyFromTimings = (int)freqFromRatio,
                MemoryTimings = new MemoryTimings
                {
                    Tcl = tcl,
                    Trcdwr = trcdwr,
                    Trcdrd = trcdrd,
                    Tras = tras,
                    Trp = trp,
                    Trc = trc
                }
            };
        }
        catch
        {
            return new MemoryConfig { Type = MemType.Unknown, Modules = [] };
        }
    }

    public void GetMemoryFrequencyBristol(ref uint[] frequency)
    {
        if (_cpu is { smu: not null } && _cpu.smu.GpuMb.SMU_MSG_GetMemoryFrequency > 0) 
            _cpu.smu.SendGpuMbCommand(_cpu.smu.GpuMb.SMU_MSG_GetMemoryFrequency, ref frequency);
    }

    public bool Avx512AvailableByCodename => _codeName >= CodeName.Raphael;
    public string CpuCodeName => _codeName.ToString();
    public string SmuVersion => _cpu?.systemInfo?.SmuVersion.ToString() ?? "0.0.0";

    public uint MakeCoreMask(uint core = 0u, uint ccd = 0u, uint ccx = 0u) => _cpu?.MakeCoreMask(core, ccd, ccx) ?? 0;

    public uint SmuCoperCommandMp1
    {
        get => _cpu?.smu.Mp1Smu.SMU_MSG_SetDldoPsmMargin ?? 0;
        set => _cpu?.smu.Mp1Smu.SMU_MSG_SetDldoPsmMargin = value;
    }

    public uint SmuCoperCommandRsmu
    {
        get => _cpu?.smu.Rsmu.SMU_MSG_SetDldoPsmMargin ?? 0;
        set => _cpu?.smu.Rsmu.SMU_MSG_SetDldoPsmMargin = value;
    }

    public void SetCoperSingleCore(uint coreMask, int margin) => _cpu?.SetPsmMarginSingleCore(coreMask, margin);
    public void RefreshPowerTable() => _cpu?.RefreshPowerTable();
    public float[] PowerTable => _cpu?.powerTable?.Table ?? [];
    public uint PowerTableVersion => _cpu?.smu?.TableVersion ?? 0; 
    public uint PowerTableSize => _cpu?.RyzenSmu?.PmTableSize / 4 ?? 0; 
    public float SocMemoryClock => (_cpu?.powerTable?.MCLK ?? 0) * Volatile.Read(ref _memoryBclkCorrection);
    public float SocFabricClock => (_cpu?.powerTable?.FCLK ?? 0) * Volatile.Read(ref _memoryBclkCorrection);
    public float SocVoltage => _cpu?.powerTable?.VDDCR_SOC ?? 0;
    public double GetCoreMultiplier(int core) => (_cpu?.GetCoreMulti(core) ?? 0) / 10.0;
    public float? GetCpuTemperature() => _cpu?.GetCpuTemperature();
    public double ReturnCpuPowerLimit() => _cpu?.GetSystemPowerLimit()?.PowerLimit ?? -1;

    /// <summary>
    ///     Memory side BCLK (MCLK, FCLK and UCLK follow it, on AM5 also in asynchronous eCLK mode), measured once:
    ///     the UMC clock counter where there is one (AM5), else the TSC against the ACPI timer (AM4). Both are the
    ///     read-only measurements of ZenStates-Core; its own state (and the PLL register correction it applies to the
    ///     PM table clocks on every refresh) stays as it is, so the correction here is relative to it
    /// </summary>
    private void DetectMemoryBclk()
    {
        const double deadBand = 0.005; // A stock 99.9x MHz clock must not turn 3000 MHz into 2998.6
        try
        {
            if (_cpu?.bclk is not { IsAvailable: true } clock)
            {
                _logger.LogInformation("Memory BCLK: FCH clock registers are unavailable, no correction");
                return;
            }

            // InpOut can still be opening right after the start
            for (var i = 0; i < 50 && !(_cpu.io?.IsInpOutDriverOpen() ?? false); i++)
            {
                Thread.Sleep(100);
            }

            double? measured = null;
            var source = string.Empty;
            var status = string.Empty;

            for (var attempt = 0; attempt < 3 && measured == null; attempt++)
            {
                var umc = clock.MeasureMemoryBclk(100, 5);
                if (umc.BclkMhz.HasValue && umc.AgreeingSamples >= 2)
                {
                    measured = umc.BclkMhz;
                    source = "UMC clock counter";
                }
                else
                {
                    status = umc.Error ?? $"{umc.AgreeingSamples} of {umc.Samples} samples agree";
                    if (!umc.BclkMhz.HasValue)
                    {
                        break; // Not there (AM4) or not usable, trying again does not help
                    }
                }
            }

            var register = clock.GetBclk();
            if (measured == null && clock.GetEclkMode() != Bclk.EclkMode.ASYNC)
            {
                // AM4: the memory side runs from the CPU reference clock
                var tsc = clock.MeasureBclk(100, 3);
                if (tsc.BclkMhz is { } tscBclk && tsc.SpreadMhz < 0.1
                                               && (register == null || Math.Abs(register.Value - tscBclk) <= 1.0))
                {
                    measured = tscBclk;
                    source = "TSC";
                }
                else
                {
                    status += $"; TSC: {tsc.Error ?? $"{tsc.BclkMhz:0.000} MHz, spread {tsc.SpreadMhz:0.000}, register {register:0.00}"}";
                }
            }

            if (measured is not { } bclk || bclk is < 80 or > 150)
            {
                _logger.LogInformation("Memory BCLK: not measured ({Status}), no correction", status);
                return;
            }

            bclk = Math.Round(bclk, 2);
            var applied = clock.GetMemoryBclk() ?? 100.0; // What ZenStates-Core multiplies the PM table clocks with
            var multiplier = bclk / 100.0;
            var correction = bclk / applied;

            Volatile.Write(ref _memoryBclkMultiplier, (float)(Math.Abs(multiplier - 1) < deadBand ? 1 : multiplier));
            Volatile.Write(ref _memoryBclkCorrection, (float)(Math.Abs(correction - 1) < deadBand ? 1 : correction));

            _logger.LogInformation(
                "Memory BCLK: {Bclk:0.00} MHz ({Source}), core applies {Applied:0.00} MHz, sensor correction x{Correction:0.0000}",
                bclk, source, applied, Volatile.Read(ref _memoryBclkCorrection));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Memory BCLK detection failed, no correction");
        }
    }

    /// <summary>
    ///     Waits for the one time memory BCLK measurement (about a second after the start)
    /// </summary>
    private void WaitMemoryBclk()
    {
        try
        {
            _memoryBclkDetection.Wait(TimeSpan.FromSeconds(10));
        }
        catch
        {
            // Detection logs its own failure, the clocks stay uncorrected
        }
    }

    /// <summary>
    ///     Service-only: report static power limits to the adaptive TDP feature once.
    ///     Fused limits are not always available, the feature validates every source itself
    /// </summary>
    private void ReportAdaptivePlatformInfo()
    {
        if (_cpu == null || Interlocked.Exchange(ref _adaptivePlatformReported, 1) != 0)
            return;

        try
        {
            PboFusedLimits? fused = null;
            try
            {
                fused = _cpu.GetPboFusedLimits();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "PBO fused limits are unavailable");
            }

            var system = _cpu.GetSystemPowerLimit();
            var info = CreateAdaptivePlatformInfo(
                system?.PowerLimit ?? 0,
                fused?.PowerLimit ?? 0,
                fused?.SlowLimit ?? 0,
                fused?.FastLimit ?? 0);
            _adaptiveHost.Power.SetPlatformInfo(info);
            _adaptiveHost.Turbo.SetPlatformInfo(info);

            ReportAdaptiveUndervoltCapabilities();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to report adaptive power platform info");
            var info = CreateAdaptivePlatformInfo(0, 0, 0, 0);
            _adaptiveHost.Power.SetPlatformInfo(info);
            _adaptiveHost.Turbo.SetPlatformInfo(info);
        }
    }

    /// <summary>
    ///     Curve Optimizer capabilities for the adaptive undervolt: the feature has no SMU access, so
    ///     command availability, the physical core map and the write/read delegates all come from here.
    ///     Logged in full: availability differs between firmware versions and must be visible in the log
    /// </summary>
    private void ReportAdaptiveUndervoltCapabilities()
    {
        if (_cpu?.smu is not { } smu)
        {
            return;
        }

        EnsureUndervoltSlots();

        var mp1Set = smu.Mp1Smu?.SMU_MSG_SetDldoPsmMargin ?? 0;
        var rsmuSet = smu.Rsmu?.SMU_MSG_SetDldoPsmMargin ?? 0;
        var readCommand = smu.Rsmu?.SMU_MSG_GetDldoPsmMargin ?? 0;
        var hasCoreMap = _cpu.info.apob?.CoreMap?.Cores is { Count: > 0 };

        OcCaps ocCaps;
        try
        {
            ocCaps = _cpu.GetOverclockingCaps();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GetOverclockingCaps failed, undervolt availability relies on the SMU commands");
            ocCaps = new  OcCaps(0);
        }
        
        uint ocCapsRaw;
        unsafe
        {
            ocCapsRaw = *(uint*)&ocCaps;
        }

        var cpuName = _cpu.info.cpuName ?? string.Empty;
        var setAvailable = mp1Set > 0 || rsmuSet > 0;
        var setCmd = mp1Set > 0 ? $"MP1 0x{mp1Set:X}" : rsmuSet > 0 ? $"RSMU 0x{rsmuSet:X}" : "none";
        var readCmd = readCommand > 0 ? $"0x{readCommand:X}" : "none";
        var notes = $"set cmd {setCmd}, readback cmd {readCmd}, PBO bit {(ocCaps[OcCapabilities.PboAvailable] ? "set" : "clear")}";

        _logger.LogInformation("Adaptive undervolt capabilities: {Notes}, {Slots} slots ({Map})",
            notes, _undervoltSlots.Count, hasCoreMap ? "APOB" : "index math");

        var capabilities = new AdaptiveUndervoltCapabilities(
            Generation: GetCodenameGeneration(),
            CodeName: CpuCodeName,
            CpuName: cpuName,
            IsDesktop: IsPlatformPcByCodename() != false,
            IsX3D: cpuName.Contains("X3D", StringComparison.OrdinalIgnoreCase),
            PhysicalCores: (int)PhysicalCores,
            ThreadsPerCore: Smt ? 2 : 1,
            PerCoreCommand: setAvailable && _undervoltSlots.Count > 0,
            AllCoreCommand: setAvailable,
            ReadBackAvailable: readCommand > 0,
            HasCoreMap: hasCoreMap,
            OcCapsRaw: ocCapsRaw,
            Notes: notes,
            Slots: _undervoltSlots)
        {
            ReadSlot = ReadCurveOptimizerSlot,
            WriteSlot = WriteCurveOptimizerSlot,
            PreviousSessionCrashed = _safeGuardsService.PreviousSessionCrashed
        };

        _adaptiveHost.Undervolt.SetCapabilities(capabilities);
    }

    /// <summary>
    ///     Slot (the index in the CurveOptimizerCores array) to physical core map. The APOB table gives the
    ///     physical CCD, CCX and core of every enabled core in OS order, so 16-core CCDs (Krackan), disabled
    ///     cores and X3D layouts map correctly; the index math (8 cores per CCD) is only a fallback
    /// </summary>
    private void EnsureUndervoltSlots()
    {
        lock (_undervoltSlotsLock)
        {
            if (_undervoltSlots.Count > 0 || _cpu is not { } cpu)
            {
                return;
            }

            const int maxSlots = AdaptiveParameterExtensions.CurveOptimizerSlotCount;
            var threads = Smt ? 2 : 1;
            var map = cpu.info.apob?.CoreMap;

            if (map?.Cores is { Count: > 0 } cores)
            {
                var groups = new Dictionary<(int Ccd, int Ccx), int>();
                for (var i = 0; i < cores.Count && i < maxSlots; i++)
                {
                    var core = cores[i];
                    var group = groups.TryGetValue((core.PhysicalCcd, core.PhysicalCcx), out var known)
                        ? known
                        : groups.Count;
                    groups[(core.PhysicalCcd, core.PhysicalCcx)] = group;

                    _undervoltSlots.Add(new AdaptiveUndervoltSlot(
                        i,
                        core.PhysicalCcd,
                        core.PhysicalCore,
                        cpu.MakeCoreMask((uint)core.PhysicalCore, (uint)core.PhysicalCcd, (uint)core.PhysicalCcx),
                        core.LogicalIndex,
                        group));
                }

                return;
            }

            var physical = (int)Math.Min((uint)maxSlots, PhysicalCores);
            for (var i = 0; i < physical; i++)
            {
                var ccd = i / 8;
                var core = i % 8;
                _undervoltSlots.Add(new AdaptiveUndervoltSlot(
                    i, ccd, core, cpu.MakeCoreMask((uint)core, (uint)ccd, 0), i * threads, ccd));
            }
        }
    }

    /// <summary>
    ///     Current margin of a slot from the SMU, only where a Get command exists (the encoding is the
    ///     signed 16-bit margin of the Set command)
    /// </summary>
    private int? ReadCurveOptimizerSlot(int slot)
    {
        if ((_cpu?.smu?.Rsmu?.SMU_MSG_GetDldoPsmMargin ?? 0) == 0)
        {
            return null;
        }

        EnsureUndervoltSlots();
        if (slot < 0 || slot >= _undervoltSlots.Count)
        {
            return null;
        }

        var raw = _cpu.GetPsmMarginSingleCore(_undervoltSlots[slot].Mask);
        if (raw is not { } value)
        {
            return null;
        }

        return (value & 0x100000) != 0 ? -(int)(value & 0xffff) : (int)(value & 0xffff);
    }

    /// <summary>
    ///     Direct SMU margin write for the availability probe. Slot -1 is the all-core command
    /// </summary>
    private bool WriteCurveOptimizerSlot(int slot, int margin)
    {
        if (_cpu is not { } cpu)
        {
            return false;
        }

        try
        {
            if (slot == AdaptiveUndervoltFeature.AllCoreSlot)
            {
                return cpu.SetPsmMarginAllCores(margin);
            }

            EnsureUndervoltSlots();
            return slot >= 0 && slot < _undervoltSlots.Count &&
                   cpu.SetPsmMarginSingleCore(_undervoltSlots[slot].Mask, margin);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Curve Optimizer write failed (slot {Slot}, margin {Margin})", slot, margin);
            return false;
        }
    }

    /// <summary>
    ///     Current Bristol STAPM limit (percent) from the PM table, 100 (stock) if unavailable.
    ///     Indexes match SensorIndexResolver.ResolveCpuStapmLimit
    /// </summary>
    private uint ReadBristolStapmLimit()
    {
        const uint stockPercent = 100;
        try
        {
            RefreshPowerTable();
            var index = PowerTableVersion switch
            {
                0x00130002 or 0x00130004 => 134,
                0x001300C8 => 137,
                _ => -1
            };

            var table = PowerTable;
            if (index < 0 || index >= table.Length)
            {
                return stockPercent;
            }

            var value = table[index];
            return float.IsFinite(value) && value is >= 10 and <= 200 ? (uint)Math.Round(value) : stockPercent;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read Bristol STAPM limit");
            return stockPercent;
        }
    }

    private AdaptivePowerPlatformInfo CreateAdaptivePlatformInfo(double system, double fused, double fusedSlow,
        double fusedFast)
    {
        var generation = GetCodenameGeneration();
        var cpuName = _cpu?.info.cpuName ?? string.Empty;

        // Same rule as SensorIndexResolver: PM table and SMU semantics must match what sensors report
        var desktopSemantics = IsPlatformPcByCodename() != false;
        // Form factor: IsPlatformPc() treats "with Radeon Graphics" as a G suffix, parse the model token instead
        var desktopModel = IsPlatformPcByCodename() == true || AdaptiveDeviceClassifier.IsDesktopModelName(cpuName);

        var chassis = 0;
        try
        {
            chassis = (int?)SystemInfo.SMBios?.SystemEnclosure?.Type ?? 0;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SMBIOS enclosure type is unavailable");
        }

        return new AdaptivePowerPlatformInfo(
            generation,
            desktopSemantics,
            AdaptiveDeviceClassifier.Classify(chassis, cpuName, generation, desktopModel),
            chassis,
            cpuName,
            CpuCodeName,
            system,
            fused,
            fusedSlow,
            fusedFast);
    }
    
    /// <summary>
    ///  Проверка доступности андервольтинга
    /// </summary>
    public bool ReturnUndervoltingAvailability()
    {
        if (GetCodenameGeneration() is CodenameGeneration.Fp4 or CodenameGeneration.Fp5 or CodenameGeneration.Am4V1 or CodenameGeneration.Am5
            || _cpu?.GetPsmMarginSingleCore(0u) != 0u)
            return true;

        return _cpu?.SetPsmMarginSingleCore(0,0) == true;
    }

    public string GenerateDebugReport()
    {
        try
        {
            var sb = string.Empty;

            sb += $"SakuDebugReport {CpuCodeName} {DateTime.Now:dd.MM.yyyy HH-mm-ss}\n";
            sb += "Saku Overclock\n";

            sb += "\n";

            AddHeading("Common System Info");

            sb += $"Available: {IsAvailable}\n";
            sb += $"CpuName: {CpuName}\n";
            sb += $"Family: {Family}\n";
            sb += $"Cores: {Cores}\n";
            sb += $"CodeName: {CpuCodeName}\n";
            sb += $"CodeName Gen: {GetCodenameGeneration()}\n";
            sb += $"Smt: {Smt}\n";
            sb += $"SmuVersion: {SmuVersion}\n";
            sb += $"TableVersion: {PowerTableVersion}\n";
            sb += $"BaseCpuPower: {ReturnCpuPowerLimit()}W\n";
            sb += $"UndervoltingAvailable: {ReturnUndervoltingAvailability()}\n";
            sb += $"BIOS: {MotherBoardInfo.BiosVersion}\n";
            sb += $"Motherboard Name: {MotherBoardInfo.MotherBoardName}\n";
            sb += $"Motherboard Vendor: {MotherBoardInfo.MotherBoardVendor}\n";

            sb += "\n";

            AddHeading("PM Table: Smu Power Table");

            if (PowerTable.Length == 0)
            {
                sb += "PowerTable: UNAVAILABLE\n";
            }
            else
            {
                for (var i = 0; i < PowerTable.Length; i++)
                {
                    var offset = (i * 4).ToString("X3");
                    var value = PowerTable[i].ToString("F8");

                    sb += $"{i} Offset {offset}: {value}\n";
                }
            }

            return sb;

            void AddHeading(string heading)
            {
                sb += "------------------------------------------------------------------\n";
                sb += $"{heading}\n";
                sb += "------------------------------------------------------------------\n";
            }
        }
        catch (Exception e)
        {
            _logger.LogError("Generate debug failed {e}", e);
            return string.Empty;
        }
    }


    public List<ApplyResult> ApplyPresetInternal(Preset preset)
    {
        var results = new List<ApplyResult>();

        if (_cpu == null)
        {
            results.Add(new ApplyResult("Preset_ApplyFailed", false, SmuStatus.CoreUnavailable));
            return results;
        }
        
        // Apply adaptive features
        ReportAdaptivePlatformInfo();
        _adaptiveHost.Configure(preset);
            
        var generation = GetCodenameGeneration();
        var isBristol = generation == CodenameGeneration.Fp4;

        // Вспомогательная локальная функция для безопасного применения и записи лога
        void TryApply(string paramName, Func<SMU.Status> action, string[]? affectedParameters = null)
        {
            try
            {
                var status = action();
                var isSuccess = status == SMU.Status.OK; 
                results.Add(new ApplyResult(paramName, isSuccess, (SmuStatus)status, affectedParameters));
                
                if (!isSuccess)
                    _logger.LogWarning("Command {ParamName} returned status {Status}", paramName, status);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Exception applying command {ParamName}", paramName);
                results.Add(new ApplyResult(paramName, false, SmuStatus.CoreFailed, affectedParameters));
            }
        }

        // ==========================================
        // 1. CPU Settings
        // ==========================================
        if (preset.CpuSettings.CpuMaximumTemperature.IsEnabled)
            TryApply("Param_CPU_c1/Text", () => _cpu.SetTctlMax((uint)preset.CpuSettings.CpuMaximumTemperature.Value));

        if (preset.CpuSettings.CpuSustainedPowerLimit.IsEnabled
            || (isBristol && preset.CpuSettings.CpuBoostTimeSlow.IsEnabled))
        {
            var limit = (uint)preset.CpuSettings.CpuSustainedPowerLimit.Value;
            if (isBristol && !preset.CpuSettings.CpuSustainedPowerLimit.IsEnabled)
            {
                // Bristol sets STAPM time only together with the STAPM limit (percent). Only time is requested:
                // keep the current limit instead of sending a disabled preset value
                limit = ReadBristolStapmLimit();
            }

            if (isBristol)
                TryApply("Param_CPU_c2/Text", () => _cpu.SetBristolStapmLimit(limit, (uint)preset.CpuSettings.CpuBoostTimeSlow.Value), [ "Param_CPU_c5/Text"]);
            else
                TryApply("Param_CPU_c2/Text", () => _cpu.SetStapmLimit(limit));
        }

        if (preset.CpuSettings.CpuActualPowerLimit.IsEnabled)
            TryApply("Param_CPU_c3/Text", () => _cpu.SetFastLimit((uint)preset.CpuSettings.CpuActualPowerLimit.Value));
        
        if (preset.CpuSettings.CpuAveragePowerLimit.IsEnabled)
            TryApply("Param_CPU_c4/Text", () => _cpu.SetSlowLimit((uint)preset.CpuSettings.CpuAveragePowerLimit.Value));
        
        if (preset.CpuSettings.CpuBoostTimeSlow.IsEnabled && !isBristol)
            TryApply("Param_CPU_c5/Text", () => _cpu.SetStapmTime((uint)preset.CpuSettings.CpuBoostTimeSlow.Value));
        
        if (preset.CpuSettings.CpuBoostTimeFast.IsEnabled)
            TryApply("Param_CPU_c6/Text", () => _cpu.SetSlowTime((uint)preset.CpuSettings.CpuBoostTimeFast.Value));
        
        if (preset.CpuSettings.LaptopPowerLimit.IsEnabled)
            TryApply("Param_ADV_a9/Text", () => _cpu.SetSttLimit((uint)preset.CpuSettings.LaptopPowerLimit.Value));
        
        if (preset.CpuSettings.IntegratedGpuMaximumTemperature.IsEnabled)
            TryApply("Param_ADV_a6/Text", () => _cpu.SetApuSkinTempLimit((uint)preset.CpuSettings.IntegratedGpuMaximumTemperature.Value));
           
        if (preset.CpuSettings.DiscreteGpuMaximumTemperature.IsEnabled)
            TryApply("Param_ADV_a7/Text", () => _cpu.SetGpuSkinTempLimit((uint)preset.CpuSettings.DiscreteGpuMaximumTemperature.Value));
           
        if (preset.CpuSettings.IntegratedGpuPowerLimit.IsEnabled)
            TryApply("Param_ADV_a8/Text", () => _cpu.SetApuSlowLimit((uint)preset.CpuSettings.IntegratedGpuPowerLimit.Value));
        
        // ==========================================
        // 2. VRM Settings 
        // ==========================================
        if (preset.VrmSettings.VrmCpuEdcCurrentLimit.IsEnabled 
            || (isBristol && preset.VrmSettings.VrmSocEdcCurrentLimit.IsEnabled))
        {
            var edc = (uint)preset.VrmSettings.VrmCpuEdcCurrentLimit.Value;
            if (isBristol)
                TryApply("Param_VRM_v1/Text", () => 
                    _cpu.SetBristolEdcLimit(edc, (uint)preset.VrmSettings.VrmSocEdcCurrentLimit.Value), [ "Param_VRM_v3/Text" ]);
            else
                TryApply("Param_VRM_v1/Text", () => _cpu.SetEDCVDDLimit(edc));
        }
        
        if (preset.VrmSettings.VrmCpuTdcCurrentLimit.IsEnabled 
            || (isBristol && preset.VrmSettings.VrmSocTdcCurrentLimit.IsEnabled))
        {
            var tdc = (uint)preset.VrmSettings.VrmCpuTdcCurrentLimit.Value;
            if (isBristol)
                TryApply("Param_VRM_v2/Text", () => 
                    _cpu.SetBristolTdcLimit(tdc, (uint)preset.VrmSettings.VrmSocTdcCurrentLimit.Value), [ "Param_VRM_v4/Text" ]);
            else
                TryApply("Param_VRM_v2/Text", () => _cpu.SetTDCVDDLimit(tdc));
        }
        
        if (preset.VrmSettings.VrmSocEdcCurrentLimit.IsEnabled && !isBristol)
            TryApply("Param_VRM_v3/Text", () => _cpu.SetEDCSOCLimit((uint)preset.VrmSettings.VrmSocEdcCurrentLimit.Value));
        
        if (preset.VrmSettings.VrmSocTdcCurrentLimit.IsEnabled && !isBristol)
            TryApply("Param_VRM_v4/Text", () => _cpu.SetTDCSOCLimit((uint)preset.VrmSettings.VrmSocTdcCurrentLimit.Value));

        if (preset.VrmSettings.VrmPowerSaveVddCurrentLimit.IsEnabled 
            || (isBristol && preset.VrmSettings.VrmPowerSaveSocCurrentLimit.IsEnabled))
        {
            var psi = (uint)preset.VrmSettings.VrmPowerSaveVddCurrentLimit.Value;
            if (isBristol)
                TryApply("Param_VRM_v5/Text", () => 
                    _cpu.SetBristolPsi0Limit(psi, (uint)preset.VrmSettings.VrmPowerSaveSocCurrentLimit.Value), [ "Param_VRM_v6/Text" ]);
            else
                TryApply("Param_VRM_v5/Text", () => _cpu.SetPsi0Current(psi));
        }
        
        if (preset.VrmSettings.VrmPowerSaveSocCurrentLimit.IsEnabled && !isBristol)
            TryApply("Param_VRM_v6/Text", () => _cpu.SetPsi0SocCurrent((uint)preset.VrmSettings.VrmPowerSaveSocCurrentLimit.Value));

        if (preset.VrmSettings.VrmPowerSaveCpuCurrentLimit.IsEnabled)
            TryApply("Param_ADV_a4/Text", () => _cpu.Psi3CpuCurrent((uint)preset.VrmSettings.VrmPowerSaveCpuCurrentLimit.Value));

        if (preset.VrmSettings.VrmPowerSaveGpuCurrentLimit.IsEnabled)
            TryApply("Param_ADV_a5/Text", () => _cpu.Psi3GfxCurrent((uint)preset.VrmSettings.VrmPowerSaveGpuCurrentLimit.Value));

        if (preset.VrmSettings.VrmCpuFrequencyRestoreTime.IsEnabled)
            TryApply("Param_VRM_v7/Text", () => _cpu.SetProchotDeassertionRamp((uint)preset.VrmSettings.VrmCpuFrequencyRestoreTime.Value));
        
        // ==========================================
        // 3. iGPU and CPU subsystems settings
        // ==========================================
        if (preset.SubsystemsSettings.MinimumDataLatchFrequency.IsEnabled)
            TryApply("Param_GPU_g7/Text", () => _cpu.SetCpuSubsystemFrequencyLimit(CpuSubsystem.Lclk,(uint)preset.SubsystemsSettings.MinimumDataLatchFrequency.Value, false));
        
        if (preset.SubsystemsSettings.MinimumFabricFrequency.IsEnabled)
            TryApply("Param_GPU_g3/Text", () => _cpu.SetCpuSubsystemFrequencyLimit(CpuSubsystem.Fclk,(uint)preset.SubsystemsSettings.MinimumFabricFrequency.Value, false));
        
        if (preset.SubsystemsSettings.MinimumIntegratedGraphicsFrequency.IsEnabled)
            TryApply("Param_GPU_g9/Text", () => _cpu.SetCpuSubsystemFrequencyLimit(CpuSubsystem.Gpu,(uint)preset.SubsystemsSettings.MinimumIntegratedGraphicsFrequency.Value, false));
        
        if (preset.SubsystemsSettings.MinimumSocFrequency.IsEnabled)
            TryApply("Param_GPU_g1/Text", () => _cpu.SetCpuSubsystemFrequencyLimit(CpuSubsystem.Soc,(uint)preset.SubsystemsSettings.MinimumSocFrequency.Value, false));
        
        if (preset.SubsystemsSettings.MinimumVideoCodecFrequency.IsEnabled)
            TryApply("Param_GPU_g5/Text", () => _cpu.SetCpuSubsystemFrequencyLimit(CpuSubsystem.Vcn,(uint)preset.SubsystemsSettings.MinimumVideoCodecFrequency.Value, false));
        
        if (preset.SubsystemsSettings.MaximumDataLatchFrequency.IsEnabled)
            TryApply("Param_GPU_g8/Text", () => _cpu.SetCpuSubsystemFrequencyLimit(CpuSubsystem.Lclk,(uint)preset.SubsystemsSettings.MaximumDataLatchFrequency.Value));
        
        if (preset.SubsystemsSettings.MaximumFabricFrequency.IsEnabled)
            TryApply("Param_GPU_g4/Text", () => _cpu.SetCpuSubsystemFrequencyLimit(CpuSubsystem.Fclk,(uint)preset.SubsystemsSettings.MaximumFabricFrequency.Value));
        
        if (preset.SubsystemsSettings.MaximumIntegratedGraphicsFrequency.IsEnabled)
            TryApply("Param_GPU_g10/Text", () => _cpu.SetCpuSubsystemFrequencyLimit(CpuSubsystem.Gpu,(uint)preset.SubsystemsSettings.MaximumIntegratedGraphicsFrequency.Value));
        
        if (preset.SubsystemsSettings.MaximumSocFrequency.IsEnabled)
            TryApply("Param_GPU_g2/Text", () => _cpu.SetCpuSubsystemFrequencyLimit(CpuSubsystem.Soc,(uint)preset.SubsystemsSettings.MaximumSocFrequency.Value));
        
        if (preset.SubsystemsSettings.MaximumVideoCodecFrequency.IsEnabled)
            TryApply("Param_GPU_g6/Text", () => _cpu.SetCpuSubsystemFrequencyLimit(CpuSubsystem.Vcn,(uint)preset.SubsystemsSettings.MaximumVideoCodecFrequency.Value));
        
        // ==========================================
        // 4. Advanced Options
        // ==========================================
        if (preset.CpuModesSettings.OverclockMode is { IsEnabled: true, Value: 1 })
            TryApply("Param_ADV_a14_E/Content", () => _cpu.EnableOcMode());
        
        if (preset.CpuModesSettings.OverclockMode is { IsEnabled: true, Value: 0 })
            TryApply("Param_ADV_a14_E/Content", () => _cpu.DisableOcMode());
        
        if (preset.CpuModesSettings.PboScalar.IsEnabled)
            TryApply("Param_ADV_a15/Text", () => _cpu.SetPBOScalar((uint)preset.CpuModesSettings.PboScalar.Value));
        
        if (preset.CpuModesSettings.PreferredMode is { IsEnabled: true, Value: 1 })
            TryApply("Param_ADV_a13_U/Content", () => _cpu.SetPowerSavingMode(true));
        
        if (preset.CpuModesSettings.PreferredMode is { IsEnabled: true, Value: 2 })
            TryApply("Param_ADV_a13_E/Content", () => _cpu.SetPowerSavingMode(false));
        
        if (preset.CpuModesSettings.CpuFrequency04Fix.IsEnabled)
        {
            var mode = preset.CpuModesSettings.CpuFrequency04Fix.Value == 0;
            switch (generation)
            {
                case CodenameGeneration.Fp4:
                    // Do not support restore
                    TryApply("Param_GPU_g16/Text", () => _cpu.ManageSmuFeatureState(false, 7));
                    TryApply("Param_GPU_g16/Text", () => _cpu.ManageSmuFeatureState(false, 22));
                    break;
                case CodenameGeneration.Fp6 or CodenameGeneration.Ff3:
                case CodenameGeneration.Fp5 when IsRaven:
                    TryApply("Param_GPU_g16/Text", () => _cpu.ManageSmuFeatureState(mode, 37));
                    break;
                case CodenameGeneration.Fp7 or CodenameGeneration.Fp8:
                    TryApply("Param_GPU_g16/Text", () => _cpu.ManageSmuFeatureState(mode, 36));
                    break;
                case CodenameGeneration.Am5:
                    TryApply("Param_GPU_g16/Text", () => _cpu.ManageSmuFeatureState(mode, 7));
                    break;
                default:
                    TryApply(
                        "Param_GPU_g16/Text",
                        mode ? () => _cpu.StopBtcMode()
                             : () => _cpu.StartBtcMode());
                    break;
            }
        } 
        
        // ==========================================
        // 5. Curve Optimizer
        // ==========================================
        if (preset.CurveOptimizerOptions.CpuCurveOptimizerUndervoltingLevel.IsEnabled)
            TryApply("Param_CO_O1/Text", () => _cpu.SetPsmMarginAllCores((int)preset.CurveOptimizerOptions.CpuCurveOptimizerUndervoltingLevel.Value) ? SMU.Status.OK : SMU.Status.CMD_REJECTED_PREREQ); 
        
        if (preset.CurveOptimizerOptions.IntegratedGpuCurveOptimizerUndervoltingLevel.IsEnabled)
            TryApply("Param_CO_O2/Text", () => _cpu.SetGpuPsmMargin((int)preset.CurveOptimizerOptions.IntegratedGpuCurveOptimizerUndervoltingLevel.Value) ? SMU.Status.OK : SMU.Status.CMD_REJECTED_PREREQ); 
        
        // ==========================================
        // 6. Curve Optimizer Advanced
        // ==========================================
        if (preset.CurveOptimizerAdvancedOptions.CurveOptimizerPreferredMode is { IsEnabled: true, Value: 1 })
        {
            var coreSettings =
                preset.CurveOptimizerAdvancedOptions.CurveOptimizerCores;

            EnsureUndervoltSlots();

            var coreCount = Math.Min(
                PhysicalCores,
                Math.Min(
                    coreSettings.IsEnabled.Length,
                    coreSettings.Value.Length));
            for (var i = 0; i < coreCount; i++)
            {
                if (!coreSettings.IsEnabled[i])
                    continue;

                var margin = Convert.ToInt32(coreSettings.Value[i]);

                // The physical position of the slot: the APOB map when present (16-core CCDs, disabled cores),
                // index math only as a fallback
                uint ccd, core, mask;
                lock (_undervoltSlotsLock)
                {
                    if (i < _undervoltSlots.Count)
                    {
                        ccd = (uint)_undervoltSlots[i].Ccd;
                        core = (uint)_undervoltSlots[i].Core;
                        mask = _undervoltSlots[i].Mask;
                    }
                    else
                    {
                        ccd = (uint)(i / 8);
                        core = (uint)(i % 8);
                        mask = _cpu.MakeCoreMask(core, ccd, 0);
                    }
                }

                TryApply(
                    $"Param_CPU_CO_CCD{ccd}_{core}/Text",
                    () => _cpu.SetPsmMarginSingleCore(
                        mask,
                        margin) ? SMU.Status.OK : SMU.Status.CMD_REJECTED_PREREQ, [ "Param_CCD1_CO_Section/Text" ]);
                
            }
        }
        
        // ==========================================
        // 7. Frequencies Settings
        // ==========================================
        if (preset.FrequenciesSettings.CpuFrequency.IsEnabled)
            TryApply("Param_ADV_a11/Text", () => _cpu.SetFrequencyAllCore((uint)preset.FrequenciesSettings.CpuFrequency.Value) ? SMU.Status.OK : SMU.Status.CMD_REJECTED_PREREQ);

        if (preset.FrequenciesSettings.CpuVoltage.IsEnabled)
            TryApply("Param_ADV_a12/Text", () => _cpu.SetOverclockCpuVid((uint)((1.55 - Math.Min(1.55, preset.FrequenciesSettings.CpuVoltage.Value)) / 0.00625)));

        if (preset.FrequenciesSettings.IntegratedGraphicsFrequency.IsEnabled)
        {
            if (_cpu.smu?.Rsmu?.SMU_MSG_SetFixedGfxClkFreq > 0)
                TryApply("Param_ADV_a10/Text", () => _cpu.SetFixedGfxClkFreq((uint)preset.FrequenciesSettings.IntegratedGraphicsFrequency.Value));
            else
                TryApply("Param_ADV_a10/Text", () => _cpu.SetGfxClkOverdrive((uint)preset.FrequenciesSettings.IntegratedGraphicsFrequency.Value, 56));
        }
        
        return results;
    }
}