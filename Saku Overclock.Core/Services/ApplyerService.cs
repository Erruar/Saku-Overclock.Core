using Microsoft.Extensions.Logging;
using Saku_Overclock.Core.Contracts;
using Saku_Overclock.Shared;
using Saku_Overclock.Shared.Contracts;
using Saku_Overclock.Shared.Models;

namespace Saku_Overclock.Core.Services;

public class ApplyerService(
    IAppSettingsService settingsService,
    ISafeGuardsService safeGuardsService,
    IPresetManagerService presetManager,
    ICpuService cpuService,
    ILogger<ApplyerService> logger)
    : IApplyerService
{
    public event Action<List<ApplyResult>>? OnSettingsApplied;
    public event EventHandler<Preset>? PresetChanged;
    public event Action? SystemCrashedNotification;
    private Timer? _timer; // Таймер для пере-применения настроек разгона
    private readonly Lock _timerLock = new(); // lock-объект для таймера

    private CancellationTokenSource?
        _applyDebounceCts; // Токен отмены для отмены применения пресета при помощи горячих клавиш

    private readonly Lock _applyDebounceLock = new(); // lock-объект для применения пресета при помощи горячих клавиш
    private int _pendingPresetIndex = -1; // Индекс пресета для применения
    private bool _restorePending;
    
    private string _selectedPreset = "Unknown"; // Применённый пресет

    // Избавит от случайных детектов крашей не связанных с разгоном
    private static readonly string MarkerPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Saku Overclock", "saved.state");

    public async Task ApplyPreset(Preset preset, bool saveInfo = false)
    {
        try
        {
            _selectedPreset = preset.PresetName;
            var results = await Task.Run(() => cpuService.ApplyPresetInternal(preset));
            OnSettingsApplied?.Invoke(results);
            PresetChanged?.Invoke(this, preset);
            ManageReapplyTimer(preset);
        }
        catch (Exception ex)
        {
            logger.LogError("ApplyPreset failed {ex}", ex);
        }
    }
    
    public async Task ApplyAdaptivePreset(Preset preset)
    {
        try
        {
            // Adaptive recommendation is a real apply: mark it so a crash is attributed to Saku
            MarkApply();
            await Task.Run(() => cpuService.ApplyPresetInternal(preset));
            
            // Reapply timer must hold adaptive values, otherwise it reverts them to the base preset
            ManageReapplyTimer(preset);
        }
        catch (Exception ex)
        {
            logger.LogError("ApplyAdaptivePreset failed {ex}", ex);
        }
    }
    
    private void ManageReapplyTimer(Preset preset)
    {
        lock (_timerLock)
        {
            _timer?.Dispose();
            _timer = null;

            if (settingsService.ReapplyOverclock)
            {
                var intervalMs = (int)(settingsService.ReapplyOverclockTimer * 1000);
                if (intervalMs <= 0) intervalMs = 3000;

                _timer = new Timer(void (_) =>
                {
                    try
                    {
                        if (settingsService.ReapplyOverclock)
                        {
                            cpuService.ApplyPresetInternal(preset);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Overclock reapply loop failed");
                    }
                }, null, intervalMs, intervalMs);
            }
        }
    }
    
    public void MarkApply()
    {
        try
        {
            var dir = Path.GetDirectoryName(MarkerPath)!;
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(MarkerPath, []);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to write apply marker");
        }
    }

    public void ClearMarker()
    {
        try
        {
            if (File.Exists(MarkerPath)) File.Delete(MarkerPath);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to clear apply marker");
        }
    }

    public async Task RestoreAppliedSettings()
    {
        // Crash counts only when the marker file is present 
        var crashOurs = safeGuardsService.PreviousSessionCrashed && File.Exists(MarkerPath);

        if (settingsService.ReapplyLatestSettingsOnAppLaunch && (!settingsService.EnableSafeguards || !crashOurs || _restorePending))
        {
            if (settingsService.Preset != -1 && settingsService.Preset < presetManager.Presets.Length)
            {
                await ApplyPreset(presetManager.Presets[settingsService.Preset]);
            }
        }

        if (settingsService is { ReapplyLatestSettingsOnAppLaunch: true, EnableSafeguards: true } && crashOurs && !_restorePending)
        {
            // React on system crash, send notification "System crashed, settings were not applied [Apply]".
            // Only on the first restore of this session, so the notification fires once per crash,
            // not again when the user applies settings manually via the notification action
            SystemCrashedNotification?.Invoke();
        }

        _restorePending = true;
    }

    public PresetId SwitchNextPreset(PresetCycleScope scope)
    {
        var presetId = presetManager.GetNextPreset(scope);
        if (!string.IsNullOrEmpty(presetId.PresetName))
        {
            lock (_applyDebounceLock)
            {
                _pendingPresetIndex = presetId.PresetIndex;
            }
            ScheduleApplyPreset();
        }
        return presetId;
    }

    public string GetSelectedPresetName()
    {
        return _selectedPreset;
    }

    private void ScheduleApplyPreset()
    {
        lock (_applyDebounceLock)
        {
            _applyDebounceCts?.Cancel();
            _applyDebounceCts = new CancellationTokenSource();
            var token = _applyDebounceCts.Token;

            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(1500, token);
                    int presetIndex;

                    lock (_applyDebounceLock)
                    {
                        presetIndex = _pendingPresetIndex;
                        presetManager.ResetPresetStateAfterApply();
                    }

                    if (presetIndex >= 0 && presetIndex < presetManager.Presets.Length)
                    {
                        settingsService.Preset = presetIndex;
                        await ApplyPreset(presetManager.Presets[presetIndex]);
                    }
                }
                catch (TaskCanceledException) { /* Игнорируем отмену */ }
            }, token);
        }
    }
    
    public void Dispose()
    {
        lock (_timerLock)
        {
            _timer?.Dispose();
            _timer = null;
        }

        GC.SuppressFinalize(this);
    }
}