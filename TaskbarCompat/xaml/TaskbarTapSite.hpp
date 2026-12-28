#pragma once
#include <atomic>
#include <cstdint>
#include <unknwn.h>
#include <objidl.h>
#include "config/TaskbarRegistry.h"

namespace TaskbarCompat
{
    class TaskbarVisualTreeWatcher;

    // IObjectWithSite для UWP XAML Diagnostics.
    // Один TapSite на процесс (CLSID_GlassTaskbarTapSite). При SetSite создаём
    // TaskbarVisualTreeWatcher и подписываемся IVisualTreeService3::AdviseVisualTreeChange.
    //
    // Watcher хранится как член TapSite (без global g_uwpTreeWatcher), но также
    // публикуется через статический указатель, чтобы TaskbarCompat_Shutdown мог
    // снять подписку без хождения через factory (паттерн из TranslucentTB::TAPSite).
    struct TaskbarTapSite final : IObjectWithSite
    {
        TaskbarTapSite() noexcept;

        HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppvObject) noexcept override;
        ULONG STDMETHODCALLTYPE AddRef() noexcept override;
        ULONG STDMETHODCALLTYPE Release() noexcept override;

        HRESULT STDMETHODCALLTYPE SetSite(IUnknown* pUnkSite) noexcept override;
        HRESULT STDMETHODCALLTYPE GetSite(REFIID riid, void** ppvSite) noexcept override;

        // Тело SetSite без SEH (C++ объекты); снаружи — фильтр AV.
        HRESULT SetSiteImpl(IUnknown* pUnkSite) noexcept;

        // Глобальный shutdown активной сессии — снимает Advise и восстанавливает Fill.
        // Вызывается из TaskbarCompat_Shutdown (см. TaskbarCompat.cpp). Прибирает и
        // активную сессию, и брошенную (g_pending*): без этого патчи walk-а остаются
        // применёнными, а watcher — в LVT без Unadvise (модуль не выгружается).
        static void ShutdownActiveWatcher() noexcept;

        // 0=inactive, 1=starting, 2=active, 3=exhausted (циклы исчерпаны / исход
        // неизвестен — в карту пишется Inactive, GlassSettings показывает warning);
        // used to republish diagnostics after map upsert.
        static DWORD GetXamlVisualTreeDiagState() noexcept;

        // True while the async Advise worker is running (bit 33 of
        // TaskbarCompat_DebugComState: module code still executing).
        [[nodiscard]] static bool IsAdviseWorkerActive() noexcept;

        // Сброс бюджета session-escape циклов (новый платформенный цикл /
        // внешний триггер трея после исчерпания).
        static void ResetAdviseCycleBudget() noexcept;

        // Таймер kTrayIxdeRetryTimerId: НЕТ повторного Advise той же сессии.
        // Pending-сессия сбрасывается полностью (Unadvise -> Restore -> drain ->
        // Release), затем запрашивается свежий IXDE-бёрст; без stash — сразу свежий
        // бёрст. SEH-обёртка: вызывается из marshal-wndproc.
        static void RetryPendingSession() noexcept;

        // Переутверждение BackgroundFill/Stroke после SWCA ApplyEffect на Shell_*Tray*.
        static void ReapplyActiveWatcherXamlBackgroundPatches() noexcept;

        // Перечитать Tray\ из реестра и переутвердить патчи активного watcher.
        static void ReloadSettingsAndReapply() noexcept;

        // То же, но всегда асинхронно (PostMessage на marshal-окно), даже если вызов
        // пришёл с самого marshal-потока. Обязателен для вызовов из hook-колбэков
        // (WH_GETMESSAGE): синхронная мутация XAML внутри KiUserCallbackDispatcher
        // реэнтрантно входит в XAML core и рушит его CValue (краш explorer 13.08).
        static void RequestReloadSettingsAndReapply() noexcept;

        // Reassert up to 12x4s while OG affects tray borders; stops early after
        // 2 consecutive passes confirm the border stroke is applied.
        static void StartOgPatchReassertIfNeeded() noexcept;

        // Запуск таймера повторной установки IXDE/TAP после неудачного
        // AdviseVisualTreeChange (back-off, не зависящий от новых уведомлений о мостах трея).
        static void StartIxdeRetryTimer() noexcept;

        // Передаёт настройки реестра в watcher до InitializeXamlDiagnosticsEx.
        // Подхватывается в SetSite на потоке IXDE.
        static void SetPendingSettings(Registry::Settings settings) noexcept;

    private:
        ~TaskbarTapSite() = default;

        std::atomic<ULONG> m_ref{ 1 };
        IUnknown* m_site{ nullptr };
    };

    // PostMessage на HWND_MESSAGE marshal (STA SetSite) — колбэк VTC с чужого потока.
    [[nodiscard]] bool TaskbarTapSite_PostVtcRectangleAdd(
        TaskbarVisualTreeWatcher* watcher,
        std::uint64_t parentHandle,
        std::uint64_t elementHandle,
        bool isBackgroundFill) noexcept;

}
