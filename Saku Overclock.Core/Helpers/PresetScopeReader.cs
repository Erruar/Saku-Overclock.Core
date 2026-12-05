using System.Text.Json;
using Saku_Overclock.Shared;
using Saku_Overclock.Shared.Ipc;
using Saku_Overclock.Shared.Models;

namespace Saku_Overclock.Core.Helpers;

internal static class PresetScopeReader
{
    /// <summary>
    ///     Категория пресетов из payload запроса переключения.
    ///     Пустой payload (старый клиент) - свои пресеты
    /// </summary>
    public static PresetCycleScope Read(string? payload) =>
        string.IsNullOrEmpty(payload)
            ? PresetCycleScope.Custom
            : JsonSerializer.Deserialize(payload, IpcJsonContext.Default.SwitchPresetRequest)?.Scope ??
              PresetCycleScope.Custom;
}
