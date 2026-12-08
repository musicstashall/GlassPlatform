#pragma once

#include <Windows.h>

#include <atomic>
#include <vector>

// Единый выпуск Glass-модулей из процессов-держателей.
//
// Одна реализация для GlassSettings (контекстное меню таблицы процессов,
// кнопки «Выгрузить»/«Завершить задачу») и для установщика/деинсталлятора
// (страницы выпуска модулей). Изменение политики здесь автоматически
// применяется к обоим потребителям — расхождения между GS и Setup не нужны.
//
// Политика (не менять без явного решения пользователя):
//   * сначала — штатная остановка (WM_CLOSE окнам процесса, ожидание);
//   * только потом, если процесс жив, — TerminateProcess;
//   * PID переиспользован (имя образа не совпало) — не трогаем;
//   * explorer.exe — НИКОГДА не завершается: мягкий запрос выгрузки модулей и
//     закрытие окон файлового менеджера, как это делает GlassSettings;
//   * хост платформы (rundll32 + GlassCompat), GlassSettings.exe, сам вызывающий
//     процесс и защищённые системные процессы — вне любого этапа.
namespace Shared::GlassModuleRelease
{
    /// Сколько ждать штатного выхода после WM_CLOSE (как EndProcessGraceMs в GS).
    inline constexpr DWORD kGracefulExitMs = 3000;

    /// Сколько ждать после мягкого запроса выгрузки модулей.
    inline constexpr DWORD kSoftUnloadWaitMs = 1200;

    enum class StageResult : int
    {
        NotStarted = 0,   // ничего не делали: защищённая/чужая/уже вышла цель
        GracefulExit = 1, // процесс завершился после штатного WM_CLOSE
        Terminated = 2,   // процесс не вышел за kGracefulExitMs и был завершён
        ExplorerSoft = 3, // explorer.exe: мягкий запрос + окна ФП, процесс жив
        Failed = 4,       // нет доступа/цель не найдена/действие не удалось
    };

    struct ProcessTarget
    {
        DWORD pid = 0;
        std::wstring exe;
    };

    /// true — PID относится к процессу, который нельзя завершать ни при каких
    /// условиях (защищённые системы, хост платформы, вызывающий процесс).
    [[nodiscard]] bool IsProtectedTarget(DWORD pid, const wchar_t* exe) noexcept;

    /// Мягкая просьба выгрузить модули: UnloadRequest + пробуждение очередей.
    /// Ничего не грузит и не выгружает принудительно; работает и без Native.
    [[nodiscard]] bool RequestCooperativeUnload(DWORD pid) noexcept;

    /// Штатная остановка процесса: WM_CLOSE всем окнам, ожидание
    /// kGracefulExitMs, затем TerminateProcess. explorer.exe не завершается
    /// (см. ReleaseHolder).
    [[nodiscard]] StageResult StopProcessGracefully(DWORD pid, const wchar_t* exe) noexcept;

    /// Полный этап закрытия для одного держателя: explorer — мягкий путь,
    /// остальные — StopProcessGracefully. Возвращает, что именно произошло.
    [[nodiscard]] StageResult ReleaseHolder(DWORD pid, const wchar_t* exe) noexcept;

    /// Тот же этап для списка. Останавливается на отмене (cancelRequested),
    /// продолжает по остальным процессам. Результаты пишутся в results
    /// (столько же элементов, сколько targets).
    void ReleaseHolders(
        const std::vector<ProcessTarget>& targets,
        std::vector<StageResult>& results,
        const std::atomic_bool* cancelRequested = nullptr) noexcept;
}
