namespace GlassSettings.Core.Platform;

/// <summary>
/// Режим запуска службы/задачи — единая модель для службы OpenGlassHost и задач планировщика.
/// Служба: AUTO_START / DEMAND_START / DISABLED. Задача: флаг задачи + флаги триггеров.
/// Значения совпадают с нативными (GlassPlatformTask::AutorunMode, OpenGlassHostState::StartMode).
/// </summary>
public enum PlatformStartMode
{
    /// <summary>Службы/задачи нет.</summary>
    None = 0,

    /// <summary>Автозапуск включён: срабатывает при входе в систему.</summary>
    Auto = 1,

    /// <summary>Только ручной запуск: триггеры сняты, запуск кнопкой работает.</summary>
    Manual = 2,

    /// <summary>Запуск невозможен: служба/задача выключена.</summary>
    Disabled = 3,
}
