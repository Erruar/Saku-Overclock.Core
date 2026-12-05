using Saku_Overclock.Shared.Models;
using Saku_Overclock.Shared.Models.PresetSettings;

namespace Saku_Overclock.Core.Contracts;

public interface IPresetManagerService
{
    /// <summary>
    ///     Загружает настройки и обработчики
    /// </summary>
    void RegisterIpcHandlers();
    
    /// <summary>
    ///     Коллекция пресетов
    /// </summary>
    Preset[] Presets
    {
        get;
        set;
    }

    /// <summary>
    ///     Загрузить пресеты
    /// </summary>
    void LoadSettings();

    /// <summary>
    ///     Сохранить пресеты
    /// </summary>
    void SaveSettings();

    /// <summary>
    ///     Добавить новый пресет
    /// </summary>
    void AddPresetInternal(Preset preset);

    /// <summary>
    ///     Удалить пресет по индексу
    /// </summary>
    void RemovePresetInternal(int index);

    /// <summary>
    ///     Удалить несколько пресетов по индексам
    /// </summary>
    void RemovePresetsInternal(int[]? indices);

    /// <summary>
    ///     Обновить существующий пресет
    /// </summary>
    bool UpdatePresetInternal(int index, Preset preset);

    /// <summary>
    ///     Сохранить найденное адаптивной функцией значение (sweet spot) в пресет и уведомить клиентов
    /// </summary>
    /// <param name="presetId">Идентификатор пресета</param>
    /// <param name="option">Параметр адаптивной функции (например, AutomaticPowerManagement)</param>
    /// <param name="value">Значение</param>
    /// <returns>true, если пресет найден и сохранён</returns>
    bool UpdateAdaptiveValue(string presetId, Func<PresetCpuSettings, PresetOption<double>> option, double value);

    /// <summary>
    ///     Выдаст информацию о следующем пресете выбранной категории (используется в горячих клавишах)
    /// </summary>
    /// <param name="scope">Категория пресетов: свои (пользовательские) или шаблонные</param>
    /// <returns>Конфигурация следующего пресета</returns>
    PresetId GetNextPreset(PresetCycleScope scope);
    
    /// <summary>
    ///     Удалить виртуальное состояние применённого пресета после применения горячими клавишами
    /// </summary>
    void ResetPresetStateAfterApply();
}