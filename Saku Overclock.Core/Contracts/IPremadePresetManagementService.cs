using Saku_Overclock.Shared.Models;

namespace Saku_Overclock.Core.Contracts;

public interface IPremadePresetManagementService
{
    void Initialize();

    /// <summary>
    ///     Создаёт готовый пресет из шаблона (тип + уровень оптимизации)
    /// </summary>
    /// <param name="type">Тип пресета шаблона</param>
    /// <param name="level">Уровень оптимизации</param>
    /// <param name="adaptiveSmart">Включить все адаптивные функции (шаблон «Умный режим»)</param>
    /// <returns>Готовый пресет с типизированными настройками</returns>
    Preset CreateTemplatePreset(PresetType type, OptimizationLevel level, bool adaptiveSmart);
}