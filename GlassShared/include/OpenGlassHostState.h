#pragma once

#include <cstdint>

namespace Shared::OpenGlassHostState
{
    inline constexpr wchar_t kOpenGlassHostServiceName[] = L"OpenGlassHost";
    inline constexpr wchar_t kOpenGlassHostExeName[] = L"OpenGlassHost.exe";

    /// Состояние службы OpenGlassHost, а при её отсутствии — legacy задачи.
    enum class HostUiState : std::int32_t
    {
        NoTask = 0,
        Disabled = 1,
        Ready = 2,
        Running = 3,
    };

    enum class OpenGlassBackend : std::int32_t
    {
        None = 0,
        Task = 1,
        Service = 2,
    };

    /// Режим запуска оркестрации (единая модель: Авто / Вручную / Отключена).
    /// Служба: AUTO_START / DEMAND_START / DISABLED. Задача: флаг задачи + флаги триггеров.
    enum class StartMode : std::int32_t
    {
        None = 0,      // службы/задачи нет
        Auto = 1,      // запуск при входе в систему
        Manual = 2,    // только ручной запуск
        Disabled = 3,  // запуск невозможен
    };

    [[nodiscard]] HostUiState QueryHostUiState() noexcept;

    [[nodiscard]] bool IsPipelineAffectingBorders() noexcept;

    [[nodiscard]] bool LegacyHostTaskExists() noexcept;

    /// Задача или служба OpenGlass зарегистрированы.
    [[nodiscard]] bool OrchestrationInstalled() noexcept;

    /// Service-first: состояние SCM; legacy task используется только без службы.
    [[nodiscard]] HostUiState QueryOrchestrationUiState() noexcept;

    /// Служба OpenGlassHost зарегистрирована.
    [[nodiscard]] bool ServiceInstalled() noexcept;

    /// SCM: служба RUNNING.
    [[nodiscard]] bool IsServiceRunning() noexcept;

    /// Режим запуска оркестрации: служба (service-first), иначе legacy-задача.
    /// Кэш TTL тот же, что у QueryOrchestrationUiState; на UI-потоке холодный кэш не обновляется.
    [[nodiscard]] StartMode QueryOrchestrationMode() noexcept;

    /// Установить режим запуска (служба — SCM, legacy-задачи — планировщик).
    [[nodiscard]] bool SetOrchestrationMode(StartMode mode) noexcept;

    /// Режим legacy-задач OpenGlass (обеих имён). None — задач нет или определение недоступно.
    [[nodiscard]] StartMode QueryLegacyTaskMode() noexcept;

    /// Установить режим всем существующим legacy-задачам OpenGlass.
    [[nodiscard]] bool SetLegacyTaskMode(StartMode mode) noexcept;

    /// Процесс OpenGlassHost.exe в системе.
    [[nodiscard]] bool IsHostProcessRunning() noexcept;

    /// Какой backend активен (task / service / none).
    [[nodiscard]] OpenGlassBackend QueryActiveBackend() noexcept;

    /// Сбросить TTL-кэш (вызывать при старте/остановке платформы).
    void InvalidateCache() noexcept;
}
