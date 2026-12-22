using Saku_Overclock.Shared;
using Saku_Overclock.Shared.Models;

namespace Saku_Overclock.Core.Contracts;

public interface IApplyerService : IDisposable
{
    /// <summary>
    ///     Применить кастомный пресет
    /// </summary>
    /// <param name="preset">Пресет для применения</param>
    /// <param name="saveInfo">Сохранять информацию о применении (о наличии ошибок)</param>
    /// <returns>Результат выполнения задачи</returns>
    Task ApplyPreset(Preset preset, bool saveInfo = false);

    /// <summary>
    ///     Применить пресет, сформированный адаптивными функциями. Без уведомлений клиентов
    ///     (иначе UI перезагружает страницы на каждое изменение лимитов), но с таймером переприменения
    /// </summary>
    /// <param name="preset">Клон пользовательского пресета с рекомендациями</param>
    Task ApplyAdaptivePreset(Preset preset);

    /// <summary>
    ///     Применяет ранее применённые настройки, при запуске приложения
    /// </summary>
    /// <returns>Результат выполнения задачи</returns>
    Task RestoreAppliedSettings();

    /// <summary>
    ///     Отметить изменения пользователя, для обнаружения краша системы
    /// </summary>
    void MarkApply();

    /// <summary>
    ///     Удалить маркер изменений пользователя
    /// </summary>
    void ClearMarker();

    /// <summary>
    ///     Применяет следующий пресет выбранной категории и выдаёт его информацию (используется в горячих клавишах)
    /// </summary>
    /// <param name="scope">Категория пресетов: свои (пользовательские) или шаблонные</param>
    /// <returns>Конфигурация следующего пресета</returns>
    PresetId SwitchNextPreset(PresetCycleScope scope);

    /// <summary>
    ///     Возвращает имя применённого пресета (используется в Rtss оверлее)
    /// </summary>
    /// <returns>Имя применённого пресета</returns>
    string GetSelectedPresetName();
    
    /// <summary>
    ///     Пресет изменился
    /// </summary>
    event EventHandler<Preset> PresetChanged;

    /// <summary>
    ///     Событие результатов применения пресета
    /// </summary>
    event Action<List<ApplyResult>>? OnSettingsApplied;
    
    /// <summary>
    ///     Событие уведомления о прошлом краше системы
    /// </summary>
    event Action? SystemCrashedNotification;
}