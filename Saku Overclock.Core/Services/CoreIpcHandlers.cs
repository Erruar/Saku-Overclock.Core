using System.Text.Json;
using Microsoft.Extensions.Logging;
using Saku_Overclock.Core.Contracts;
using Saku_Overclock.Core.Helpers;
using Saku_Overclock.Shared;
using Saku_Overclock.Shared.Ipc;

namespace Saku_Overclock.Core.Services;

public class CoreIpcHandlers(
    ICpuService cpu,
    IPstateService powerState,
    IApplyerService applyer,
    IOcFinderService ocFinder,
    IBackgroundDataUpdater dataUpdater,
    IPresetManagerService presetManager,
    IPremadePresetManagementService premadePresets,
    ILogger<CoreIpcHandlers> logger,
    IpcHub hub)
{
    private bool _lazySystemCrashNotification;
    
    public void RegisterIpcHandlers()
    {
        hub.RegisterHandler("Get_HardwareInfo", (cmd, cts) =>
        {
            var snapshot = new HardwareInfoSnapshot
            {
                IsAvailable = cpu.IsAvailable,
                PhysicalCores = cpu.PhysicalCores,
                CoreDisableMap = cpu.CoreDisableMap,
                Cores = cpu.Cores,
                CpuName = cpu.CpuName,
                Smt = cpu.Smt,
                MotherBoardInfo = cpu.MotherBoardInfo,
                Avx512AvailableByCodename = cpu.Avx512AvailableByCodename,
                CpuCodeName = cpu.CpuCodeName,
                SmuVersion = cpu.SmuVersion,
                PowerTableVersion = cpu.PowerTableVersion,
                PowerTableSize = cpu.PowerTableSize,
                CodenameGeneration = cpu.GetCodenameGeneration(),
                MemoryConfig = cpu.GetMemoryConfig(),
                PstateSupported = powerState.IsSupported
            };
            var payload = JsonSerializer.Serialize(snapshot, IpcJsonContext.Default.HardwareInfoSnapshot);

            if (Interlocked.Exchange(ref _lazySystemCrashNotification, false))
                _ = hub.BroadcastEventAsync("Apply_SystemCrashedNotification", "", cts);
            
            return Task.FromResult(Ok(cmd.Id, payload));
        });

        hub.RegisterHandler("Generate_Debug_Report", (cmd, _) =>
        {
            try
            {
                var data = cpu.GenerateDebugReport();
                var payload = JsonSerializer.Serialize(data, IpcJsonContext.Default.String);
                return Task.FromResult(Ok(cmd.Id, payload));
            }
            catch (Exception exception)
            {
                return Task.FromException<IpcMessage>(exception);
            }
        });

        hub.RegisterHandler("Get_Pstates", (cmd, _) =>
        {
            try
            {
                var results = powerState.ReadAllPstates();
                var payload = JsonSerializer.Serialize(results.ToList(), IpcJsonContext.Default.ListPstateOperationResult);
                return Task.FromResult(Ok(cmd.Id, payload));
            }
            catch (Exception exception)
            {
                return Task.FromException<IpcMessage>(exception);
            }
        });

        hub.RegisterHandler("Get_Preset_Recommendations", (cmd, _) =>
        {
            try
            {
                var data = ocFinder.GetPerformanceRecommendationData();
                return Task.FromResult(Ok(cmd.Id, JsonSerializer.Serialize(data, IpcJsonContext.Default.PresetRecommendations)));
            }
            catch (Exception exception)
            {
                return Task.FromException<IpcMessage>(exception);
            }
        });

        hub.RegisterHandler("Get_Is_Undervolting_Available", (cmd, _) =>
        {
            try
            {
                return Task.FromResult(Ok(cmd.Id, JsonSerializer.Serialize(ocFinder.IsUndervoltingAvailable(), IpcJsonContext.Default.Boolean)));
            }
            catch (Exception exception)
            {
                return Task.FromException<IpcMessage>(exception);
            }
        });

        hub.RegisterHandler("Get_Cpu_Power", (cmd, _) =>
        {
            try
            {
                return Task.FromResult(Ok(cmd.Id, JsonSerializer.Serialize(ocFinder.GetCpuPower(), IpcJsonContext.Default.Int32)));
            }
            catch (Exception exception)
            {
                return Task.FromException<IpcMessage>(exception);
            }
        });

        hub.RegisterHandler("Get_Is_Battery_Unavailable", (cmd, _) =>
            Task.FromResult(Ok(cmd.Id, JsonSerializer.Serialize(dataUpdater.IsBatteryUnavailable(), IpcJsonContext.Default.Boolean))));

        hub.RegisterHandler("Add_Premade_Preset", async (cmd, ct) =>
        {
            var req = JsonSerializer.Deserialize(cmd.Payload, IpcJsonContext.Default.AddPremadePresetRequest);
            if (req is null) return Fail(cmd.Id, "Bad payload");

            if (!Enum.IsDefined(req.Type) || !Enum.IsDefined(req.Level))
                return Fail(cmd.Id, "Invalid template parameters");

            try
            {
                var preset = premadePresets.CreateTemplatePreset(req.Type, req.Level, req.AdaptiveSmart);
                preset.PresetName = req.PresetName;
                preset.PresetDesc = req.PresetDesc;
                preset.PresetIcon = req.PresetIcon;

                presetManager.AddPresetInternal(preset);
                presetManager.SaveSettings();

                var payload = JsonSerializer.Serialize(presetManager.Presets, IpcJsonContext.Default.PresetArray);
                await hub.BroadcastEventAsync("PresetManager_PresetsChanged", payload, ct);
                return Ok(cmd.Id, payload);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "AddPremadePreset failed");
                return Fail(cmd.Id, ex.Message);
            }
        });

        hub.RegisterHandler("Apply_Preset", async (cmd, _) =>
        {
            var req = JsonSerializer.Deserialize(cmd.Payload, IpcJsonContext.Default.ApplyPresetRequest);
            if (req is null) return Fail(cmd.Id, "Bad payload");

            try
            {
                applyer.MarkApply();
                await applyer.ApplyPreset(req.Preset, req.SaveInfo);
                return Ok(cmd.Id, "");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "ApplyPreset failed");
                return Fail(cmd.Id, ex.Message);
            }
        });

        hub.RegisterHandler("Apply_SwitchNextPreset", (cmd, _) =>
        {
            try
            {
                var scope = PresetScopeReader.Read(cmd.Payload);
                applyer.MarkApply();
                var next = applyer.SwitchNextPreset(scope);
                return Task.FromResult(Ok(cmd.Id, JsonSerializer.Serialize(next, IpcJsonContext.Default.PresetId)));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "SwitchNextPreset failed");
                return Task.FromResult(Fail(cmd.Id, ex.Message));
            }
        });
        
        hub.RegisterHandler("Apply_GetSelectedPresetName", (cmd, _) =>
        {
            try
            {
                var name = applyer.GetSelectedPresetName();
                return Task.FromResult(Ok(cmd.Id, JsonSerializer.Serialize(name, IpcJsonContext.Default.String)));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "GetSelectedPresetName failed");
                return Task.FromResult(Fail(cmd.Id, ex.Message));
            }
        });

        hub.RegisterHandler("Apply_ApplyStartupSettings", (cmd, _) =>
        {
            try
            {
                applyer.MarkApply();
                applyer.RestoreAppliedSettings();
                return Task.FromResult(Ok(cmd.Id, ""));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "ApplyStartupSettings failed");
                return Task.FromResult(Fail(cmd.Id, ex.Message));
            }
        });

        applyer.OnSettingsApplied += results =>
        {
            var payload = JsonSerializer.Serialize(results, IpcJsonContext.Default.ListApplyResult);
            _ = hub.BroadcastEventAsync("Apply_PresetApplied", payload);
        };

        applyer.PresetChanged += (sender, args) =>
        {
            var payload = JsonSerializer.Serialize(args, IpcJsonContext.Default.Preset);
            _ = hub.BroadcastEventAsync("Apply_PresetChanged", payload);
        };
        
        applyer.SystemCrashedNotification += () =>
        {
            _lazySystemCrashNotification = true;
        };
    }

    private static IpcMessage Ok(string id, string payload) =>
        new() { Kind = IpcMessageKind.Response, Id = id, Payload = payload };

    private static IpcMessage Fail(string id, string error) =>
        new() { Kind = IpcMessageKind.Response, Id = id, IsSuccess = false, Error = error };
}