#include "TaskbarPch.h"
#include "xaml/TaskbarTapSite.hpp"
#include "xaml/TaskbarVisualTreeWatcher.hpp"
#include "xaml/TaskbarBackgroundRegistry.hpp"
#include "xaml/XamlComLifetime.hpp"
#include "xaml/XamlDiagInit.hpp"
#include "config/TaskbarRegistry.h"

#include <GlassMessages.h>
#include <xamlOM.h>
#include <DebugLog.h>
#include <OpenGlassDwmPolicy.h>
#include <OpenGlassHostState.h>
#include <InjectProcessMap.h>
#include <atomic>
#include <mutex>

namespace TaskbarCompat
{
    constexpr UINT_PTR kTrayRedrawDeferredTimerId            = 0x5482;
    constexpr UINT_PTR kTrayBridgeRescanTimerDeferredId      = 0x5483;
    constexpr UINT_PTR kTrayBridgeRescanTimerDelayedSecondId = 0x5484;
    constexpr UINT_PTR kTrayPatchReassertTimerId               = 0x5486;

    namespace
    {
        // Активная сессия (один TapSite на процесс).
        std::mutex g_sessionMx;
        TaskbarVisualTreeWatcher* g_activeWatcher{ nullptr };
        IVisualTreeService3*      g_activeVts{ nullptr };
        // Защита от реентерабельного SetSite (Sleep/Advise + marshal HWND).
        std::atomic<bool> g_setSiteBusy{ false };

        // Брошенная TAP-сессия: watcher+vts3 созданы, VTC-walk мог уже запатчить
        // панели (ход walk-а идёт внутри Advise), но g_activeWatcher не опубликован —
        // Advise не удался после ретраев (E_UNEXPECTED, раса с XAML-хостом при старте)
        // либо SetSite прерван SEH. Владеем creator-ссылками обоих объектов.
        // Прибирается ровно одним из: ограниченные RetryAdvise (только после успешного
        // Unadvise), новая сессия SetSite (если старый callback удалось снять), либо Stop.
        // Если Unadvise не подтверждён, creator refs сохраняются, чтобы удержать DLL mapped.
        // Без stash патчи walk-а оставались применёнными навсегда (стеклянные меню
        // после стопа), а watcher зависал в LVT без Unadvise (objectCount≠0 →
        // TaskbarCompat не выгружался из explorer).
        TaskbarVisualTreeWatcher* g_pendingWatcher{ nullptr };
        IVisualTreeService3*      g_pendingVts{ nullptr };
        bool                      g_pendingUnadviseConfirmed{ false }; // protected by g_sessionMx

        // Настройки реестра, опубликованные TaskbarCompat_Initialize.
        Registry::Settings g_pendingSettings{};
        std::atomic<bool>  g_pendingSettingsValid{ false };

        HWND s_marshalHwnd{};
        constexpr unsigned kPatchReassertRoundCount       = 12;
        unsigned           s_patchReassertRoundsRemaining = 0;
        constexpr UINT_PTR kTrayIxdeRetryTimerId          = 0x5487;
        constexpr unsigned kTrayIxdeRetryIntervalMs       = 20000; // потолок бэкоффа повтора Advise/IXDE
        constexpr unsigned kIxdeRetryInitialMs            = 2000;  // первый повтор — быстро (гонка XAML-хоста рассасывается за секунды)
        constexpr unsigned kMaxScheduledAdviseRetries     = 5;     // после ~50 с — показать неактивное состояние и остановить таймер
        unsigned           s_ixdeRetryDelayMs             = kIxdeRetryInitialMs;
        unsigned           s_scheduledAdviseRetries       = 0;     // защищён g_setSiteBusy
        // 0=inactive, 1=starting, 2=active; GlassCompat reads this during map republish.
        std::atomic<DWORD> g_taskbarVisualTreeDiagState{ 0 };

        void SetTaskbarVisualTreeStarting() noexcept
        {
            g_taskbarVisualTreeDiagState.store(1, std::memory_order_release);
            const DWORD pid = GetCurrentProcessId();
            (void)Shared::InjectProcessMap::TrySetDiagFlag(
                pid, Shared::InjectProcessMap::DiagTaskbarVisualTree, false);
            (void)Shared::InjectProcessMap::TrySetDiagLifecycle(
                pid, Shared::InjectProcessMap::DiagLifecycleTaskbarVisualTree, true);
        }

        void SetTaskbarVisualTreeActive() noexcept
        {
            g_taskbarVisualTreeDiagState.store(2, std::memory_order_release);
            const DWORD pid = GetCurrentProcessId();
            (void)Shared::InjectProcessMap::TrySetDiagFlag(
                pid, Shared::InjectProcessMap::DiagTaskbarVisualTree, true);
            (void)Shared::InjectProcessMap::TrySetDiagLifecycle(
                pid, Shared::InjectProcessMap::DiagLifecycleTaskbarVisualTree, false);
        }

        void SetTaskbarVisualTreeInactive() noexcept
        {
            g_taskbarVisualTreeDiagState.store(0, std::memory_order_release);
            const DWORD pid = GetCurrentProcessId();
            (void)Shared::InjectProcessMap::TrySetDiagFlag(
                pid, Shared::InjectProcessMap::DiagTaskbarVisualTree, false);
            (void)Shared::InjectProcessMap::TrySetDiagLifecycle(
                pid, Shared::InjectProcessMap::DiagLifecycleTaskbarVisualTree, false);
        }

        [[nodiscard]] bool IsTapShutdownRequested() noexcept
        {
            return TaskbarCompatCom::g_shutdownDone.load(std::memory_order_acquire);
        }

        void SafeOutputDebugStringW(const wchar_t* msg) noexcept
        {
            if (!msg)
                return;
            __try
            {
                OutputDebugStringW(msg);
            }
            __except (EXCEPTION_EXECUTE_HANDLER)
            {
            }
        }

        // Логгер для «тихих» веток SetSite/TAP: раньше они шли только в
        // OutputDebugString (DebugLog на ранних стеках IXDE/explorer давал AV,
        // дампы @ DebugLog) — в LogViewer такие сбои не видны вообще. Теперь строка
        // идёт и в общий лог, но под SEH: AV внутри DebugLog не должен валить
        // explorer (текст всегда дублируется в отладчик).
        void SafeDebugLog(int level, const wchar_t* fmt, ...) noexcept
        {
            wchar_t buffer[512]{};
            va_list args;
            va_start(args, fmt);
            _vsnwprintf_s(buffer, _TRUNCATE, fmt, args);
            va_end(args);
            __try
            {
                DebugLog(level, L"%s", buffer);
            }
            __except (EXCEPTION_EXECUTE_HANDLER)
            {
                SafeOutputDebugStringW(buffer);
            }
        }

        void CancelMarshalTimers(HWND hwnd) noexcept
        {
            if (!hwnd || !IsWindow(hwnd))
                return;
            KillTimer(hwnd, kTrayRedrawDeferredTimerId);
            KillTimer(hwnd, kTrayBridgeRescanTimerDeferredId);
            KillTimer(hwnd, kTrayBridgeRescanTimerDelayedSecondId);
            KillTimer(hwnd, kTrayPatchReassertTimerId);
            KillTimer(hwnd, kTrayIxdeRetryTimerId);
            s_patchReassertRoundsRemaining = 0;
            s_ixdeRetryDelayMs             = kIxdeRetryInitialMs;
        }

        void CancelMarshalTimersOnSta() noexcept
        {
            HWND hwnd = s_marshalHwnd;
            if (!hwnd || !IsWindow(hwnd))
                return;

            const DWORD marshalTid = GetWindowThreadProcessId(hwnd, nullptr);
            if (marshalTid != 0 && marshalTid == GetCurrentThreadId())
            {
                CancelMarshalTimers(hwnd);
                return;
            }

            (void)SendMessageW(hwnd, TaskbarCompatMsg::WM_GLASS_TASKBAR_CANCEL_TIMERS, 0, 0);
        }

        // Таймер повтора Advise запускается из TaskbarCompat_ResetIxdeSchedulingAfterFailure только после
        // успешного Unadvise; повтор с pending stash ограничен пятью отложенными попытками. Для случая без
        // stash таймер сохраняет прежний сценарий повторного IXDE-бёрста, если пришёл новый триггер.
        void StartIxdeRetryTimerImpl() noexcept
        {
            if (IsTapShutdownRequested())
                return;
            if (!s_marshalHwnd || !IsWindow(s_marshalHwnd))
            {
                SetTaskbarVisualTreeInactive();
                DebugLog(DBG_CRITICAL,
                    L"[TaskbarCompat][TapSite] Не удалось поставить Advise retry: marshal HWND отсутствует");
                return;
            }

            KillTimer(s_marshalHwnd, kTrayIxdeRetryTimerId);
            const unsigned delayMs =
                s_ixdeRetryDelayMs < kTrayIxdeRetryIntervalMs
                    ? s_ixdeRetryDelayMs
                    : kTrayIxdeRetryIntervalMs;
            if (SetTimer(
                    s_marshalHwnd,
                    kTrayIxdeRetryTimerId,
                    delayMs,
                    nullptr) == 0)
            {
                const DWORD gle = GetLastError();
                SetTaskbarVisualTreeInactive();
                DebugLog(
                    DBG_CRITICAL,
                    L"[TaskbarCompat][TapSite] SetTimer(IXDE retry) failed GLE=%u — session remains inactive",
                    static_cast<unsigned>(gle));
                return;
            }
            // Бэкофф: 2с → 4с → 8с → 16с → 20с (потолок). Сбрасывается при
            // успешной публикации сессии (см. ArmSessionPatchTimers).
            if (s_ixdeRetryDelayMs < kTrayIxdeRetryIntervalMs)
            {
                s_ixdeRetryDelayMs *= 2;
                if (s_ixdeRetryDelayMs > kTrayIxdeRetryIntervalMs)
                    s_ixdeRetryDelayMs = kTrayIxdeRetryIntervalMs;
            }
        }

        void ReloadSettingsAndReapplyOnMarshalThread() noexcept
        {
            if (IsTapShutdownRequested())
                return;
            // Theme/visual style: сброс mem+HKCU sample → Recapture (не Reapply на stale original*).
            Registry::InvalidateSystemBrushSamples();
            const Registry::Settings settings = Registry::ReadFromRegistry();
            TaskbarTapSite::SetPendingSettings(settings);

            TaskbarVisualTreeWatcher* watcher = nullptr;
            {
                std::lock_guard lock(g_sessionMx);
                watcher = g_activeWatcher;
                if (watcher)
                    watcher->AddRef();
            }
            if (!watcher)
                return;

            watcher->RecaptureAfterThemeChange(settings);
            watcher->Release();
            RedrawShellTraysAfterTaskbarXamlPatch();

            TaskbarTapSite::StartOgPatchReassertIfNeeded();

            DebugLog(DBG_IMPORTANT, L"[TaskbarCompat][TapSite] ReloadSettingsAndReapply OK (STA, recapture)");
        }

        [[nodiscard]] bool IsOpenGlassAffectingTrayBorders() noexcept
        {
            return Shared::OpenGlassHostState::IsPipelineAffectingBorders()
                || Shared::OpenGlassDwmPolicy::IsDwmGlassInjectedPipelinePresent();
        }

        void StartOgPatchReassertTimerOnMarshalHwnd() noexcept
        {
            if (IsTapShutdownRequested())
                return;
            if (!s_marshalHwnd || !IsWindow(s_marshalHwnd))
                return;

            const Registry::Settings reassertSettings = Registry::ReadFromRegistry();
            if (!reassertSettings.patchBorderStroke || !IsOpenGlassAffectingTrayBorders())
            {
                s_patchReassertRoundsRemaining = 0;
                return;
            }

            s_patchReassertRoundsRemaining = kPatchReassertRoundCount;
            if (SetTimer(s_marshalHwnd, kTrayPatchReassertTimerId, 4000, nullptr) == 0)
            {
                DebugLog(
                    DBG_WARNING,
                    L"[TaskbarCompat][TapSite] SetTimer(PatchReassert) failed GLE=%u",
                    static_cast<unsigned>(GetLastError()));
                s_patchReassertRoundsRemaining = 0;
            }
            else
            {
                DebugLog(
                    DBG_IMPORTANT,
                    L"[TaskbarCompat][TapSite] Reassert scheduled (OG active)");
            }
        }

        void RetryActiveWatcherPendingRectangles() noexcept
        {
            if (IsTapShutdownRequested())
                return;
            TaskbarVisualTreeWatcher* watcher = nullptr;
            {
                std::lock_guard lock(g_sessionMx);
                watcher = g_activeWatcher;
                if (watcher)
                    watcher->AddRef();
            }
            if (!watcher)
                return;
            (void)watcher->RetryPendingRectanglePatches();
            watcher->Release();
        }

        struct ShutdownPayload
        {
            TaskbarVisualTreeWatcher* watcher{};
            IVisualTreeService3*      vts{};
            // Брошенная сессия (stash) — прибирается тем же RunShutdownSession.
            TaskbarVisualTreeWatcher* pendingWatcher{};
            IVisualTreeService3*      pendingVts{};
            bool                      pendingUnadviseConfirmed{};
        };

        struct VtcRectPayload
        {
            TaskbarVisualTreeWatcher* watcher{};
            InstanceHandle            parent{};
            InstanceHandle            element{};
            bool                      isBackgroundFill{};
        };

        [[nodiscard]] bool PostVtcRectangleAdd(
            TaskbarVisualTreeWatcher* watcher,
            std::uint64_t             parentHandle,
            std::uint64_t             elementHandle,
            bool                      isBackgroundFill) noexcept
        {
            if (IsTapShutdownRequested())
                return false;
            if (!watcher || parentHandle == 0 || elementHandle == 0)
                return false;
            if (!s_marshalHwnd || !IsWindow(s_marshalHwnd))
                return false;
            const DWORD marshalTid = GetWindowThreadProcessId(s_marshalHwnd, nullptr);
            if (marshalTid == 0)
                return false;
            if (GetCurrentThreadId() == marshalTid)
                return false;

            watcher->AddRef();
            auto* payload = new (std::nothrow) VtcRectPayload{
                watcher,
                static_cast<InstanceHandle>(parentHandle),
                static_cast<InstanceHandle>(elementHandle),
                isBackgroundFill,
            };
            if (!payload)
            {
                watcher->Release();
                return false;
            }

            if (PostMessageW(
                    s_marshalHwnd,
                    TaskbarCompatMsg::WM_GLASS_TASKBAR_VTC_APPLY_RECT,
                    0,
                    reinterpret_cast<LPARAM>(payload)) == 0)
            {
                DebugLog(
                    DBG_WARNING,
                    L"[TaskbarCompat][TapSite] PostMessage(WM_GLASS_TASKBAR_VTC_APPLY_RECT) failed GLE=%u",
                    static_cast<unsigned>(GetLastError()));
                watcher->Release();
                delete payload;
                return false;
            }

            DebugLog(
                DBG_NORMAL,
                L"[TaskbarCompat][TapSite] VTC Rectangle → PostMessage STA tid=%u (VTC tid=%u)",
                static_cast<unsigned>(marshalTid),
                static_cast<unsigned>(GetCurrentThreadId()));
            return true;
        }

        bool RunShutdownSession(
            TaskbarVisualTreeWatcher* watcher,
            IVisualTreeService3* vts,
            bool unadviseAlreadyConfirmed = false) noexcept
        {
            if (watcher)
                watcher->RestoreAllFills();

            if (watcher && !vts && !unadviseAlreadyConfirmed)
            {
                // Без VTS нельзя подтвердить Unadvise. Намеренно удерживаем creator-ref:
                // g_objectCount не даст выгрузить образ, пока callback может быть вызван.
                DebugLog(DBG_CRITICAL,
                    L"[TaskbarCompat][TapSite] Shutdown без VTS — watcher/ref удержан, модуль не выгружаем");
                return false;
            }

            if (vts && watcher && !unadviseAlreadyConfirmed)
            {
                const HRESULT hrUnadvise =
                    vts->UnadviseVisualTreeChange(static_cast<IVisualTreeServiceCallback*>(watcher));
                if (FAILED(hrUnadvise))
                {
                    // Не подтверждено, что LVT перестал вызывать callback. Не Release-им
                    // creator refs: это гарантирует живой watcher и удерживает DLL mapped.
                    DebugLog(
                        DBG_CRITICAL,
                        L"[TaskbarCompat][TapSite] UnadviseVisualTreeChange hr=0x%08X — session refs удержаны, модуль не выгружаем",
                        static_cast<unsigned>(hrUnadvise));
                    return false;
                }
            }

            if (vts)
                vts->Release();
            if (watcher)
                watcher->Release();
            return true;
        }

        void RunShutdownSessionOrRetain(
            TaskbarVisualTreeWatcher* watcher,
            IVisualTreeService3* vts,
            bool unadviseAlreadyConfirmed = false) noexcept
        {
            if (RunShutdownSession(watcher, vts, unadviseAlreadyConfirmed))
                return;

            // Keep an unconfirmed callback reachable so a later Stop/SetSite can retry
            // cleanup. If a slot is already occupied, the un-released COM refs still
            // intentionally pin the watcher and module for process lifetime.
            std::lock_guard lock(g_sessionMx);
            if (!g_pendingWatcher && !g_pendingVts)
            {
                g_pendingWatcher = watcher;
                g_pendingVts = vts;
                g_pendingUnadviseConfirmed = unadviseAlreadyConfirmed;
            }
        }

        // Атомарно забрать брошенную сессию из stash (creator-ссылки переходят
        // вызывающему — обязан RunShutdownSession или опубликовать).
        [[nodiscard]] bool HasPendingSession() noexcept
        {
            std::lock_guard lock(g_sessionMx);
            return g_pendingWatcher != nullptr || g_pendingVts != nullptr;
        }

        void TakePendingSession(
            TaskbarVisualTreeWatcher*& outWatcher,
            IVisualTreeService3*&      outVts,
            bool*                      outUnadviseConfirmed = nullptr) noexcept
        {
            outWatcher = nullptr;
            outVts     = nullptr;
            if (outUnadviseConfirmed)
                *outUnadviseConfirmed = false;
            std::lock_guard lock(g_sessionMx);
            outWatcher = g_pendingWatcher;
            outVts     = g_pendingVts;
            if (outUnadviseConfirmed)
                *outUnadviseConfirmed = g_pendingUnadviseConfirmed;
            g_pendingWatcher = nullptr;
            g_pendingVts     = nullptr;
            g_pendingUnadviseConfirmed = false;
        }

        void SetPendingUnadviseConfirmed(
            TaskbarVisualTreeWatcher* watcher,
            IVisualTreeService3* vts,
            bool confirmed) noexcept
        {
            std::lock_guard lock(g_sessionMx);
            if (g_pendingWatcher == watcher && g_pendingVts == vts)
                g_pendingUnadviseConfirmed = confirmed;
        }

        // Закрыть гонку «Stop прошёл, пока сессия жила в stash»: store-then-check —
        // если g_shutdownDone уже выставлен, прибираем stash сразу (Unadvise +
        // RestoreAllFills), иначе его заберёт ShutdownActiveWatcher на своём Stop.
        // Вызывается в конце каждой fail-ветки SetSite/Retry и из SEH-хендлера.
        void ResolvePendingSessionIfStopping() noexcept
        {
            if (!IsTapShutdownRequested())
                return;
            TaskbarVisualTreeWatcher* w = nullptr;
            IVisualTreeService3*      v = nullptr;
            bool                      unadviseConfirmed = false;
            TakePendingSession(w, v, &unadviseConfirmed);
            if (w || v)
            {
                SafeDebugLog(
                    DBG_IMPORTANT,
                    L"[TaskbarCompat][TapSite] Stop уже запрошен — прибираем брошенную сессию TAP");
                RunShutdownSessionOrRetain(w, v, unadviseConfirmed);
            }
        }

        // Таймеры отложенного патча активной сессии (1.2s redraw / 2.8s+5.2s rescan /
        // OG-reassert). Ставятся после публикации g_activeWatcher — из SetSiteImpl
        // и из повторного Advise (RetryPendingSession).
        void ArmSessionPatchTimers() noexcept
        {
            if (!s_marshalHwnd || !IsWindow(s_marshalHwnd))
                return;
            KillTimer(s_marshalHwnd, kTrayRedrawDeferredTimerId);
            KillTimer(s_marshalHwnd, kTrayBridgeRescanTimerDeferredId);
            KillTimer(s_marshalHwnd, kTrayBridgeRescanTimerDelayedSecondId);
            KillTimer(s_marshalHwnd, kTrayPatchReassertTimerId);
            if (SetTimer(s_marshalHwnd, kTrayRedrawDeferredTimerId, 1200, nullptr) == 0)
            {
                DebugLog(
                    DBG_WARNING,
                    L"[TaskbarCompat][TapSite] SetTimer(TrayRedrawDeferred) failed GLE=%u",
                    static_cast<unsigned>(GetLastError()));
            }
            if (SetTimer(s_marshalHwnd, kTrayBridgeRescanTimerDeferredId, 2800, nullptr) == 0)
            {
                DebugLog(
                    DBG_WARNING,
                    L"[TaskbarCompat][TapSite] SetTimer(TrayBridgeRescanDeferred) failed GLE=%u",
                    static_cast<unsigned>(GetLastError()));
            }
            if (SetTimer(s_marshalHwnd, kTrayBridgeRescanTimerDelayedSecondId, 5200, nullptr) == 0)
            {
                DebugLog(
                    DBG_WARNING,
                    L"[TaskbarCompat][TapSite] SetTimer(TrayBridgeRescanDelayed2) failed GLE=%u",
                    static_cast<unsigned>(GetLastError()));
            }

            StartOgPatchReassertTimerOnMarshalHwnd();
        }

        // Повтор Advise брошенной сессии / перезапуск бёрста IXDE. Тело без SEH;
        // обёртка TaskbarTapSite::RetryPendingSession ловит AV (вызывается из wndproc).
        void RetryPendingSessionImpl() noexcept;

        [[nodiscard]] HMODULE MarshalModuleHandle() noexcept
        {
            HMODULE hMod{};
            if (!GetModuleHandleExW(
                    GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS
                        | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                    reinterpret_cast<LPCWSTR>(&MarshalModuleHandle),
                    &hMod))
            {
                hMod = GetModuleHandleW(nullptr);
            }
            return hMod;
        }

        // Класс живёт в explorer дольше TaskbarCompat. После FreeLibrary lpfnWndProc
        // указывает в выгруженный модуль → CreateWindowExW падает (см. UiTapSite).
        void UnregisterMarshalClass() noexcept
        {
            const HMODULE hMod = MarshalModuleHandle();
            (void)UnregisterClassW(TaskbarCompatMsg::kTaskbarXamlShutdownWndClass, hMod);
        }

        LRESULT CALLBACK TaskbarXamlMarshalWndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam) noexcept;

        void DestroyMarshalWindowOnOwnerThread(HWND hwnd) noexcept
        {
            if (!hwnd || !IsWindow(hwnd))
                return;
            if (GetWindowThreadProcessId(hwnd, nullptr) != GetCurrentThreadId())
                return;
            DestroyWindow(hwnd);
            if (s_marshalHwnd == hwnd)
                s_marshalHwnd = nullptr;
            UnregisterMarshalClass();
        }

        void InvokeWndCompatRescanTaskbarDesktopBridges() noexcept
        {
            const HMODULE hw = GetModuleHandleW(L"WndCompat.dll");
            if (!hw)
                return;
            auto* pfn = reinterpret_cast<void(WINAPI*)()>(
                GetProcAddress(hw, "WndCompat_RescanTaskbarDesktopWindowContentBridges"));
            if (pfn)
                pfn();
        }

        void InvokeActiveWatcherReapplyPatchedBrushes() noexcept
        {
            if (IsTapShutdownRequested())
                return;
            TaskbarVisualTreeWatcher* watcher = nullptr;
            {
                std::lock_guard lock(g_sessionMx);
                watcher = g_activeWatcher;
                if (watcher)
                    watcher->AddRef();
            }
            if (!watcher)
                return;
            watcher->ReapplyPatchedBrushes();
            watcher->Release();
        }

        LRESULT CALLBACK TaskbarXamlMarshalWndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam) noexcept
        {
            if (msg == TaskbarCompatMsg::WM_GLASS_TASKBAR_CANCEL_TIMERS)
            {
                CancelMarshalTimers(hwnd);
                return 0;
            }
            if (msg == TaskbarCompatMsg::WM_GLASS_TASKBAR_XAML_SHUTDOWN)
            {
                CancelMarshalTimers(hwnd);
                auto* payload = reinterpret_cast<ShutdownPayload*>(lParam);
                if (payload)
                {
                    RunShutdownSessionOrRetain(payload->watcher, payload->vts);
                    RunShutdownSessionOrRetain(
                        payload->pendingWatcher,
                        payload->pendingVts,
                        payload->pendingUnadviseConfirmed);
                    delete payload;
                    CoFreeUnusedLibraries();
                }
                else
                {
                    DebugLog(DBG_WARNING,
                        L"[TaskbarCompat][TapSite] WM_GLASS_TASKBAR_XAML_SHUTDOWN: пустой lParam");
                }
                DestroyMarshalWindowOnOwnerThread(hwnd);
                return 0;
            }
            if (msg == TaskbarCompatMsg::WM_GLASS_TASKBAR_REAPPLY_SETTINGS)
            {
                if (IsTapShutdownRequested())
                    return 0;
                ReloadSettingsAndReapplyOnMarshalThread();
                return 0;
            }
            if (msg == TaskbarCompatMsg::WM_GLASS_TASKBAR_START_OG_REASSERT)
            {
                StartOgPatchReassertTimerOnMarshalHwnd();
                return 0;
            }
            if (msg == TaskbarCompatMsg::WM_GLASS_TASKBAR_VTC_APPLY_RECT)
            {
                auto* p = reinterpret_cast<VtcRectPayload*>(lParam);
                if (!p)
                    return 0;

                TaskbarVisualTreeWatcher* const w = p->watcher;
                const InstanceHandle        par = p->parent;
                const InstanceHandle        elem = p->element;
                const bool                  isFill = p->isBackgroundFill;
                delete p;

                if (!w)
                    return 0;

                bool doApply = false;
                {
                    std::lock_guard lock(g_sessionMx);
                    // Сессия может быть ещё не опубликована (stash после неудачного
                    // Advise) — её walk тоже имеет право патчить.
                    if (g_activeWatcher == w || g_pendingWatcher == w)
                        doApply = true;
                }
                if (doApply)
                    (void)w->ApplyRectangleAddFromHandles(par, elem, isFill);
                else
                {
                    DebugLog(
                        DBG_NORMAL,
                        L"[TaskbarCompat][TapSite] VTC_RECT: сессия сменилась — пропуск Apply (ref Release)");
                }
                w->Release();
                return 0;
            }
            if (msg == TaskbarCompatMsg::WM_GLASS_TASKBAR_IXDE_RETRY)
            {
                KillTimer(hwnd, kTrayIxdeRetryTimerId);
                // Back-off повтор установки TAP: AdviseVisualTreeChange мог не
                // удаться из-за расы с XAML-хостом (E_UNEXPECTED) — пробуем ещё раз.
                // Сначала повтор Advise брошенной сессии (stash), иначе — перезапуск
                // бёрста IXDE (гейты fStop/успех — внутри).
                TaskbarTapSite::RetryPendingSession();
                return 0;
            }
            if (msg == WM_TIMER && wParam == kTrayIxdeRetryTimerId)
            {
                // Таймер kTrayIxdeRetryTimerId ставится в StartIxdeRetryTimerImpl —
                // раньше у него НЕ было WM_TIMER-обработчика: сообщение уходило в
                // DefWindowProcW и повтор TAP/Advise не происходил никогда (древний
                // баг «панель задач без патчей при старте платформы»).
                KillTimer(hwnd, kTrayIxdeRetryTimerId);
                TaskbarTapSite::RetryPendingSession();
                return 0;
            }
            if (msg == WM_TIMER && wParam == kTrayRedrawDeferredTimerId)
            {
                if (IsTapShutdownRequested())
                    return 0;
                KillTimer(hwnd, kTrayRedrawDeferredTimerId);
                RedrawShellTraysAfterTaskbarXamlPatch();
                DebugLog(
                    DBG_IMPORTANT,
                    L"[TaskbarCompat][TapSite] отложенная RedrawWindow Shell_*Tray* после Advise");
                return 0;
            }
            if (msg == WM_TIMER && wParam == kTrayBridgeRescanTimerDeferredId)
            {
                if (IsTapShutdownRequested())
                    return 0;
                KillTimer(hwnd, kTrayBridgeRescanTimerDeferredId);
                InvokeWndCompatRescanTaskbarDesktopBridges();
                InvokeActiveWatcherReapplyPatchedBrushes();
                RetryActiveWatcherPendingRectangles();
                RedrawShellTraysAfterTaskbarXamlPatch();
                DebugLog(
                    DBG_IMPORTANT,
                    L"[TaskbarCompat][TapSite] отложенный Rescan + reapply + redraw (~2.8s)");
                return 0;
            }
            if (msg == WM_TIMER && wParam == kTrayBridgeRescanTimerDelayedSecondId)
            {
                if (IsTapShutdownRequested())
                    return 0;
                KillTimer(hwnd, kTrayBridgeRescanTimerDelayedSecondId);
                InvokeWndCompatRescanTaskbarDesktopBridges();
                InvokeActiveWatcherReapplyPatchedBrushes();
                RetryActiveWatcherPendingRectangles();
                RedrawShellTraysAfterTaskbarXamlPatch();
                DebugLog(
                    DBG_IMPORTANT,
                    L"[TaskbarCompat][TapSite] второй Rescan + reapply + redraw (~5.2s)");
                return 0;
            }
            if (msg == WM_TIMER && wParam == kTrayPatchReassertTimerId)
            {
                if (IsTapShutdownRequested())
                    return 0;
                KillTimer(hwnd, kTrayPatchReassertTimerId);

                const Registry::Settings settings = Registry::ReadFromRegistry();
                if (!settings.patchBorderStroke)
                {
                    s_patchReassertRoundsRemaining = 0;
                    return 0;
                }

                InvokeActiveWatcherReapplyPatchedBrushes();
                RedrawShellTraysAfterTaskbarXamlPatch();

                const unsigned remainingBeforeTick = s_patchReassertRoundsRemaining;
                if (remainingBeforeTick == 0)
                    return 0;

                DebugLog(
                    DBG_IMPORTANT,
                    L"[TaskbarCompat][TapSite] Reassert XAML brush: проход %u/%u",
                    kPatchReassertRoundCount - remainingBeforeTick + 1,
                    kPatchReassertRoundCount);

                --s_patchReassertRoundsRemaining;
                if (s_patchReassertRoundsRemaining > 0)
                {
                    if (SetTimer(hwnd, kTrayPatchReassertTimerId, 4000, nullptr) == 0)
                    {
                        DebugLog(
                            DBG_WARNING,
                            L"[TaskbarCompat][TapSite] SetTimer(ReassertPatches) failed GLE=%u",
                            static_cast<unsigned>(GetLastError()));
                        s_patchReassertRoundsRemaining = 0;
                    }
                }
                return 0;
            }
            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        void EnsureTaskbarMarshalWindow() noexcept
        {
            if (s_marshalHwnd && IsWindow(s_marshalHwnd))
                return;

            const HMODULE hMod = MarshalModuleHandle();

            WNDCLASSEXW existing{};
            existing.cbSize = sizeof(existing);
            const bool classExists =
                GetClassInfoExW(
                    hMod, TaskbarCompatMsg::kTaskbarXamlShutdownWndClass, &existing)
                != 0;
            const bool procStale =
                classExists && existing.lpfnWndProc != TaskbarXamlMarshalWndProc;

            if (procStale)
            {
                DebugLog(
                    DBG_WARNING,
                    L"[TaskbarCompat][TapSite] marshal-класс от прошлой загрузки — re-register");
                UnregisterMarshalClass();

                WNDCLASSEXW recheck{};
                recheck.cbSize = sizeof(recheck);
                if (GetClassInfoExW(
                        hMod, TaskbarCompatMsg::kTaskbarXamlShutdownWndClass, &recheck)
                    && recheck.lpfnWndProc != TaskbarXamlMarshalWndProc)
                {
                    // CreateWindowExW → WM_NCCREATE в выгруженный код → краш explorer.
                    DebugLog(
                        DBG_ERROR,
                        L"[TaskbarCompat][TapSite] stale marshal-класс не снят — окно не создаём");
                    s_marshalHwnd = nullptr;
                    return;
                }
            }

            WNDCLASSEXW wc{};
            wc.cbSize = sizeof(wc);
            wc.lpfnWndProc = TaskbarXamlMarshalWndProc;
            wc.hInstance = hMod;
            wc.lpszClassName = TaskbarCompatMsg::kTaskbarXamlShutdownWndClass;
            if (RegisterClassExW(&wc) == 0)
            {
                const DWORD gle = GetLastError();
                if (gle != ERROR_CLASS_ALREADY_EXISTS)
                {
                    DebugLog(
                        DBG_WARNING,
                        L"[TaskbarCompat][TapSite] RegisterClassEx/TaskbarMarshal failed GLE=%u",
                        static_cast<unsigned>(gle));
                    return;
                }
            }

            const HWND created = CreateWindowExW(
                0,
                TaskbarCompatMsg::kTaskbarXamlShutdownWndClass,
                L"",
                0,
                0,
                0,
                0,
                0,
                HWND_MESSAGE,
                nullptr,
                hMod,
                nullptr);
            if (!created)
            {
                DebugLog(
                    DBG_WARNING,
                    L"[TaskbarCompat][TapSite] CreateWindowEx/TaskbarMarshal failed GLE=%u",
                    static_cast<unsigned>(GetLastError()));
                return;
            }

            s_marshalHwnd = created;
            DebugLog(
                DBG_IMPORTANT,
                L"[TaskbarCompat][TapSite] HWND_MESSAGE marshal hwnd=0x%p tid=%u",
                created,
                static_cast<unsigned>(GetCurrentThreadId()));
        }

        // Повтор AdviseVisualTreeChange брошенной сессии (g_pending*) после расы с
        // XAML-хостом при старте (E_UNEXPECTED). Раньше повтор был мёртв: у таймера
        // kTrayIxdeRetryTimerId не было WM_TIMER-обработчика, а ScheduleIxdeRetry рано
        // выходил по g_ixdeSucceeded — «панель задач без патчей при старте» не
        // самоисцелялась до следующего цикла платформы. Без stash (IXDE/TAP не
        // поднимались вовсе) — прежний перезапуск бёрста IXDE.
        void RetryPendingSessionImpl() noexcept
        {
            if (IsTapShutdownRequested())
            {
                ResolvePendingSessionIfStopping();
                return;
            }

            // Повтор живёт на marshal-потоке (wndproc) и трогает те же объекты, что
            // SetSite: g_setSiteBusy сериализует их с ShutdownActiveWatcher (stash).
            bool expectedBusy = false;
            if (!g_setSiteBusy.compare_exchange_strong(
                    expectedBusy, true, std::memory_order_acq_rel, std::memory_order_acquire))
            {
                // Параллельный SetSite/Retry — переставить таймер и выйти.
                TaskbarTapSite::StartIxdeRetryTimer();
                return;
            }

            struct BusyGuard
            {
                ~BusyGuard() noexcept
                {
                    g_setSiteBusy.store(false, std::memory_order_release);
                }
            } busyGuard;

            TaskbarVisualTreeWatcher* w = nullptr;
            IVisualTreeService3*      v = nullptr;
            {
                std::lock_guard lock(g_sessionMx);
                w = g_pendingWatcher;
                v = g_pendingVts;
                if (w && v && !IsTapShutdownRequested())
                    SetTaskbarVisualTreeStarting();
            }
            if (IsTapShutdownRequested())
            {
                ResolvePendingSessionIfStopping();
                return;
            }
            if (!w || !v)
            {
                // Брошенной сессии нет: TAP/IXDE не поднимались — прежний сценарий
                // перезапуска бёрста (гейты fStop/успех — внутри ScheduleIxdeRetry).
                TaskbarCompat_ScheduleIxdeRetry();
                return;
            }

            bool stopBeforeRetry = false;
            {
                std::lock_guard lock(g_sessionMx);
                stopBeforeRetry = IsTapShutdownRequested();
                if (!stopBeforeRetry && g_pendingWatcher == w && g_pendingVts == v)
                    g_pendingUnadviseConfirmed = false;
            }
            if (stopBeforeRetry)
            {
                ResolvePendingSessionIfStopping();
                return;
            }

            constexpr int kAdviseMaxAttempts = 8;
            HRESULT       hrAdvise           = E_UNEXPECTED;
            for (int attempt = 0; attempt < kAdviseMaxAttempts; ++attempt)
            {
                hrAdvise = v->AdviseVisualTreeChange(w);
                if (SUCCEEDED(hrAdvise) || hrAdvise != E_UNEXPECTED)
                    break;
                Sleep(20u + static_cast<DWORD>(attempt) * 25u);
            }

            if (FAILED(hrAdvise))
            {
                const HRESULT hrUnadvise = v->UnadviseVisualTreeChange(
                    static_cast<IVisualTreeServiceCallback*>(w));
                SetPendingUnadviseConfirmed(w, v, SUCCEEDED(hrUnadvise));
                if (FAILED(hrUnadvise))
                {
                    SetTaskbarVisualTreeInactive();
                    SafeDebugLog(
                        DBG_CRITICAL,
                        L"[TaskbarCompat][TapSite] Retry Advise hr=0x%08X; Unadvise hr=0x%08X — "
                        L"больше не повторяем, refs сохранены",
                        static_cast<unsigned>(hrAdvise),
                        static_cast<unsigned>(hrUnadvise));
                    ResolvePendingSessionIfStopping();
                    return;
                }

                ++s_scheduledAdviseRetries;
                if (s_scheduledAdviseRetries >= kMaxScheduledAdviseRetries)
                {
                    SetTaskbarVisualTreeInactive();
                    SafeDebugLog(
                        DBG_CRITICAL,
                        L"[TaskbarCompat][TapSite] Advise не восстановился после %u отложенных попыток "
                        L"(hr=0x%08X; Unadvise hr=0x%08X); таймерные повторы остановлены, "
                        L"проверьте конфликт XAML Diagnostics / перезапустите Explorer",
                        s_scheduledAdviseRetries,
                        static_cast<unsigned>(hrAdvise),
                        static_cast<unsigned>(hrUnadvise));
                    ResolvePendingSessionIfStopping();
                    return;
                }

                SafeDebugLog(
                    DBG_WARNING,
                    L"[TaskbarCompat][TapSite] Retry Advise failed hr=0x%08X; Unadvise hr=0x%08X — "
                    L"retry %u/%u через %u мс",
                    static_cast<unsigned>(hrAdvise),
                    static_cast<unsigned>(hrUnadvise),
                    s_scheduledAdviseRetries,
                    kMaxScheduledAdviseRetries,
                    s_ixdeRetryDelayMs);
                ResolvePendingSessionIfStopping();
                if (!IsTapShutdownRequested())
                    TaskbarTapSite::StartIxdeRetryTimer();
                return;
            }

            bool published = false;
            {
                std::lock_guard lock(g_sessionMx);
                if (g_pendingWatcher == w && !g_activeWatcher && !IsTapShutdownRequested())
                {
                    g_activeWatcher  = w;
                    g_activeVts      = v;
                    g_pendingWatcher = nullptr;
                    g_pendingVts     = nullptr;
                    g_pendingUnadviseConfirmed = false;
                    SetTaskbarVisualTreeActive();
                    published        = true;
                }
            }

            if (published)
            {
                s_ixdeRetryDelayMs = kIxdeRetryInitialMs;
                s_scheduledAdviseRetries = 0;
                ArmSessionPatchTimers();
                SafeDebugLog(
                    DBG_IMPORTANT,
                    L"[TaskbarCompat][TapSite] Retry Advise OK — сессия опубликована "
                    L"(таймеры патча возобновлены)");
                return;
            }

            // Поздняя гонка (стоп/другая сессия) — прибрать stash, если он ещё наш.
            TaskbarVisualTreeWatcher* wDrop = nullptr;
            IVisualTreeService3*      vDrop = nullptr;
            bool                      unadviseConfirmed = false;
            TakePendingSession(wDrop, vDrop, &unadviseConfirmed);
            if (wDrop == w && vDrop == v)
            {
                SafeDebugLog(
                    DBG_WARNING,
                    L"[TaskbarCompat][TapSite] Retry Advise OK, но сессия уже не нужна — сброс");
                RunShutdownSessionOrRetain(wDrop, vDrop, unadviseConfirmed);
            }
        }
    }

    void TaskbarTapSite::SetPendingSettings(Registry::Settings settings) noexcept
    {
        g_pendingSettings = settings;
        g_pendingSettingsValid.store(true, std::memory_order_release);
    }

    void TaskbarTapSite::StartIxdeRetryTimer() noexcept
    {
        StartIxdeRetryTimerImpl();
    }

    DWORD TaskbarTapSite::GetXamlVisualTreeDiagState() noexcept
    {
        return g_taskbarVisualTreeDiagState.load(std::memory_order_acquire);
    }

    void TaskbarTapSite::RetryPendingSession() noexcept
    {
        // SEH снаружи: вызывается из marshal-wndproc (WM_TIMER / IXDE_RETRY) —
        // AV в Advise/QI не должен валить explorer.
        __try
        {
            RetryPendingSessionImpl();
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            wchar_t synBuf[128]{};
            swprintf_s(
                synBuf,
                L"[TaskbarCompat][TapSite] SEH in RetryPendingSession code=0x%08X\n",
                static_cast<unsigned>(GetExceptionCode()));
            SafeOutputDebugStringW(synBuf);
            // SEH с pending stash означает неизвестный исход Advise/Unadvise:
            // не повторяем на потенциально зарегистрированном callback.
            __try
            {
                if (HasPendingSession())
                {
                    SetTaskbarVisualTreeInactive();
                    SafeOutputDebugStringW(
                        L"[TaskbarCompat][TapSite] Retry stopped after SEH; pending refs retained\n");
                    ResolvePendingSessionIfStopping();
                }
                else if (!IsTapShutdownRequested())
                {
                    TaskbarCompat_ScheduleIxdeRetry();
                }
            }
            __except (EXCEPTION_EXECUTE_HANDLER)
            {
            }
            g_setSiteBusy.store(false, std::memory_order_release);
        }
    }

    TaskbarTapSite::TaskbarTapSite() noexcept
    {
        TaskbarCompatCom::g_objectCount.fetch_add(1, std::memory_order_relaxed);
    }

    HRESULT STDMETHODCALLTYPE TaskbarTapSite::QueryInterface(REFIID riid, void** ppvObject) noexcept
    {
        if (!ppvObject)
            return E_POINTER;
        *ppvObject = nullptr;
        if (riid == IID_IUnknown || riid == IID_IObjectWithSite)
        {
            *ppvObject = static_cast<IObjectWithSite*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    ULONG STDMETHODCALLTYPE TaskbarTapSite::AddRef() noexcept
    {
        return m_ref.fetch_add(1, std::memory_order_relaxed) + 1;
    }

    ULONG STDMETHODCALLTYPE TaskbarTapSite::Release() noexcept
    {
        const ULONG c = m_ref.fetch_sub(1, std::memory_order_acq_rel) - 1;
        if (c == 0)
        {
            TaskbarCompatCom::g_objectCount.fetch_sub(1, std::memory_order_relaxed);
            delete this;
        }
        return c;
    }

    HRESULT STDMETHODCALLTYPE TaskbarTapSite::SetSite(IUnknown* pUnkSite) noexcept
    {
        // SEH снаружи Impl: AV в Advise/QI/логах не должны валить explorer.
        // В handler — SEH-безопасные вызовы + OutputDebugString (DebugLog/SendLog
        // сами могут AV при мёртвом pipe — см. SafeDebugLog/SafeOutputDebugStringW).
        __try
        {
            return SetSiteImpl(pUnkSite);
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            const DWORD code = GetExceptionCode();
            wchar_t synBuf[192]{};
            swprintf_s(
                synBuf,
                L"[TaskbarCompat][TapSite] SEH in SetSite code=0x%08X tid=%u",
                static_cast<unsigned>(code),
                static_cast<unsigned>(GetCurrentThreadId()));
            SafeOutputDebugStringW(synBuf);
            // Если pending stash уже создан, исход Advise неизвестен: не запускаем
            // новый Advise после SEH, удерживаем references до Stop. Без stash допустим
            // повтор IXDE install burst после сбоя до создания watcher.
            __try
            {
                if (HasPendingSession())
                {
                    // SEH может оборвать Advise после частичной регистрации. Не повторяем
                    // операцию, пока Unadvise не подтверждён; удерживаем stash до Stop.
                    SetTaskbarVisualTreeInactive();
                    SafeOutputDebugStringW(
                        L"[TaskbarCompat][TapSite] Retry disabled after SEH with pending session; "
                        L"callback lifetime is unconfirmed\n");
                }
                else
                {
                    TaskbarCompat_ResetIxdeSchedulingAfterFailure();
                }
                ResolvePendingSessionIfStopping();
            }
            __except (EXCEPTION_EXECUTE_HANDLER)
            {
                // Повторный AV в cleanup — stash останется до Stop/следующего цикла.
                SafeOutputDebugStringW(
                    L"[TaskbarCompat][TapSite] SEH in SetSite cleanup — stash отложен\n");
            }
            g_setSiteBusy.store(false, std::memory_order_release);
            return E_FAIL;
        }
    }

    HRESULT TaskbarTapSite::SetSiteImpl(IUnknown* pUnkSite) noexcept
    {
        // Раньше entry шёл только в OutputDebugString (DebugLog на ранних стеках
        // explorer/IXDE падал, дамп @ DebugLog) — теперь строка идёт и в LogViewer
        // через SafeDebugLog (DebugLog под SEH).
        SafeDebugLog(
            DBG_IMPORTANT,
            L"[TaskbarCompat][TapSite] SetSite: site=%p tid=%u",
            static_cast<void*>(pUnkSite),
            static_cast<unsigned>(GetCurrentThreadId()));

        if (!pUnkSite)
        {
            // Cleanup: SetSite(nullptr) — Unadvise через ShutdownActiveWatcher().
            // Сессию ТAP нужно снять ДО выпуска m_site: g_activeVts указывает на m_site,
            // а RunShutdownSession вызывает UnadviseVisualTreeChange через него. Без этого
            // watcher остаётся advisен в LVT после отключения IXDE, objectCount не обнуляется,
            // TaskbarCompat не выгружается после стопа, а RestoreAll не отрабатывает — патчи
            // трея (меню/тултипы) остаются применёнными в выгружающемся образе.
            TaskbarTapSite::ShutdownActiveWatcher();

            if (m_site)
            {
                m_site->Release();
                m_site = nullptr;
            }
            return S_OK;
        }

        if (IsTapShutdownRequested())
        {
            // Новая сессия TAP после остановки платформы — создать нельзя: IXDE-поток
            // мог засидеться в бёрсте и дойти до SetSite уже после TaskbarCompat_Shutdown.
            SafeDebugLog(
                DBG_WARNING,
                L"[TaskbarCompat][TapSite] SetSite после остановки платформы — отказ");
            return E_UNEXPECTED;
        }

        bool expectedBusy = false;
        if (!g_setSiteBusy.compare_exchange_strong(
                expectedBusy, true, std::memory_order_acq_rel, std::memory_order_acquire))
        {
            // Раньше не DebugLog: на старте explorer pipe/логер давал AV (дамп @ return
            // E_UNEXPECTED). SafeDebugLog держит ту же защиту и пишет в LogViewer.
            SafeDebugLog(
                DBG_WARNING,
                L"[TaskbarCompat][TapSite] SetSite re-enter — отказ");
            return E_UNEXPECTED;
        }

        struct BusyGuard
        {
            ~BusyGuard() noexcept
            {
                g_setSiteBusy.store(false, std::memory_order_release);
            }
        } busyGuard;

        // Только одна активная сессия (как в TranslucentTB).
        {
            std::lock_guard lock(g_sessionMx);
            if (g_activeWatcher)
            {
                // Раньше не DebugLog — тот же AV при отказе вторичной сессии (дамп line ~615).
                SafeDebugLog(
                    DBG_WARNING,
                    L"[TaskbarCompat][TapSite] active watcher already exists — отказ");
                return E_UNEXPECTED;
            }
        }

        // Новая сессия вместо брошенной (после неудачного Advise/SEH прошлого SetSite):
        // прибрать stash (RestoreAllFills + Unadvise + Release), иначе его патчи
        // зависнут, а на Stop будет два комплекта watcher/vts.
        {
            TaskbarVisualTreeWatcher* staleWatcher = nullptr;
            IVisualTreeService3*      staleVts     = nullptr;
            bool                      staleUnadviseConfirmed = false;
            TakePendingSession(staleWatcher, staleVts, &staleUnadviseConfirmed);
            if (staleWatcher || staleVts)
            {
                SafeDebugLog(
                    DBG_WARNING,
                    L"[TaskbarCompat][TapSite] SetSite: прибираем брошенную сессию TAP перед новой");
                if (!RunShutdownSession(staleWatcher, staleVts, staleUnadviseConfirmed))
                {
                    // При неуспешном Unadvise нельзя создавать ещё один callback поверх
                    // старого. Сохраняем stash для Stop; creator refs остаются живы.
                    {
                        std::lock_guard lock(g_sessionMx);
                        if (!g_pendingWatcher && !g_pendingVts)
                        {
                            g_pendingWatcher = staleWatcher;
                            g_pendingVts = staleVts;
                            g_pendingUnadviseConfirmed = staleUnadviseConfirmed;
                        }
                    }
                    SetTaskbarVisualTreeInactive();
                    SafeDebugLog(
                        DBG_CRITICAL,
                        L"[TaskbarCompat][TapSite] SetSite отменён: старый callback не удалось отцепить");
                    return E_UNEXPECTED;
                }
            }
        }

        if (m_site)
        {
            m_site->Release();
            m_site = nullptr;
        }

        m_site = pUnkSite;
        m_site->AddRef();

        IXamlDiagnostics* diag = nullptr;
        HRESULT hr = m_site->QueryInterface(IID_IXamlDiagnostics, reinterpret_cast<void**>(&diag));
        if (FAILED(hr) || !diag)
        {
            DebugLog(
                DBG_ERROR,
                L"[TaskbarCompat][TapSite] QueryInterface(IXamlDiagnostics) failed hr=0x%08X",
                static_cast<unsigned>(hr));
            return hr;
        }

        Registry::Settings settings{};
        if (g_pendingSettingsValid.load(std::memory_order_acquire))
            settings = g_pendingSettings;

        auto* watcher = new (std::nothrow) TaskbarVisualTreeWatcher(diag, settings);
        if (!watcher)
        {
            diag->Release();
            return E_OUTOFMEMORY;
        }

        IVisualTreeService3* vts3 = nullptr;
        hr = diag->QueryInterface(IID_IVisualTreeService3, reinterpret_cast<void**>(&vts3));
        diag->Release();
        diag = nullptr;
        if (FAILED(hr) || !vts3)
        {
            DebugLog(
                DBG_ERROR,
                L"[TaskbarCompat][TapSite] QueryInterface(IVisualTreeService3) failed hr=0x%08X",
                static_cast<unsigned>(hr));
            watcher->Release();
            return hr;
        }

        // HWND_MESSAGE до Advise (PostMessage VTC). g_active* — только после успешного Advise,
        // иначе Sleep/ретраи + marshal дают гонку с Reload/таймерами на полуживом watcher.
        EnsureTaskbarMarshalWindow();

        // Сессия живёт в stash с момента создания watcher/vts3: при SEH внутри Advise
        // или неудачном Advise её приберёт RetryPendingSession (повтор) либо Stop
        // (RestoreAllFills + Unadvise). Раньше fail-ветки отдавали watcher->Release()
        // без Unadvise/Restore — патчи walk-а оставались навсегда, а watcher зависал
        // в LVT (objectCount≠0 → TaskbarCompat не выгружался).
        bool stopBeforeAdvise = false;
        {
            std::lock_guard lock(g_sessionMx);
            stopBeforeAdvise = IsTapShutdownRequested();
            if (!stopBeforeAdvise)
            {
                g_pendingWatcher = watcher;
                g_pendingVts     = vts3;
                g_pendingUnadviseConfirmed = false;
                s_scheduledAdviseRetries = 0;
                s_ixdeRetryDelayMs = kIxdeRetryInitialMs;
                SetTaskbarVisualTreeStarting();
            }
        }
        if (stopBeforeAdvise)
        {
            vts3->Release();
            watcher->Release();
            TaskbarTapSite::ShutdownActiveWatcher(); // убрать marshal HWND, если Stop успел до Advise
            return E_UNEXPECTED;
        }

        constexpr int kAdviseMaxAttempts = 8;
        HRESULT       hrAdvise           = E_UNEXPECTED;

        for (int attempt = 0; attempt < kAdviseMaxAttempts; ++attempt)
        {
            hrAdvise = vts3->AdviseVisualTreeChange(watcher);
            if (SUCCEEDED(hrAdvise))
            {
                break;
            }
            if (hrAdvise != E_UNEXPECTED)
            {
                break;
            }

            const DWORD backoffMs = 20u + static_cast<DWORD>(attempt) * 25u;
            Sleep(backoffMs);
        }

        if (FAILED(hrAdvise))
        {
            const HRESULT hrUnadvise = vts3->UnadviseVisualTreeChange(
                static_cast<IVisualTreeServiceCallback*>(watcher));
            SetPendingUnadviseConfirmed(watcher, vts3, SUCCEEDED(hrUnadvise));
            SafeDebugLog(
                FAILED(hrUnadvise) ? DBG_CRITICAL : DBG_WARNING,
                L"[TaskbarCompat][TapSite] Advise failed hr=0x%08X; Unadvise hr=0x%08X",
                static_cast<unsigned>(hrAdvise),
                static_cast<unsigned>(hrUnadvise));

            if (SUCCEEDED(hrUnadvise))
            {
                // Повтор разрешён только после подтверждённого Unadvise.
                TaskbarCompat_ResetIxdeSchedulingAfterFailure();
            }
            else
            {
                // Не запускаем ещё один Advise, пока неизвестно, удерживает ли LVT
                // callback. Сохраняем pending refs до Stop и показываем неактивное состояние.
                SetTaskbarVisualTreeInactive();
                SafeDebugLog(
                    DBG_CRITICAL,
                    L"[TaskbarCompat][TapSite] Retry остановлен: Unadvise не подтвердил снятие callback; "
                    L"проверьте конфликт XAML Diagnostics / перезапустите Explorer");
            }

            // Stop мог пройти во время ретраев — прибрать stash сейчас, иначе его
            // заберёт ShutdownActiveWatcher (store-then-check гонки).
            ResolvePendingSessionIfStopping();
            return hrAdvise;
        }

        {
            bool published = false;
            {
                std::lock_guard lock(g_sessionMx);
                // IsTapShutdownRequested: Stop мог пройти, пока мы спали в ретраях Advise.
                // Публиковать g_activeWatcher после ShutdownActiveWatcher нельзя — сессию
                // уже никто не снимет, и LVT останется с callback в выгружаемом образе.
                if (g_pendingWatcher == watcher && !g_activeWatcher && !IsTapShutdownRequested())
                {
                    g_activeWatcher  = watcher;
                    g_activeVts      = vts3;
                    g_pendingWatcher = nullptr;
                    g_pendingVts     = nullptr;
                    g_pendingUnadviseConfirmed = false;
                    SetTaskbarVisualTreeActive();
                    published        = true;
                }
            }
            if (!published)
            {
                SafeDebugLog(
                    DBG_WARNING,
                    L"[TaskbarCompat][TapSite] race: active watcher/shutdown during Advise — сброс сессии");
                // Прибрать stash, только если он всё ещё наш (Stop мог унести уже).
                TaskbarVisualTreeWatcher* w = nullptr;
                IVisualTreeService3*      v = nullptr;
                TakePendingSession(w, v);
                if (w == watcher && v == vts3)
                    RunShutdownSessionOrRetain(w, v);
                return E_UNEXPECTED;
            }
        }

        s_ixdeRetryDelayMs = kIxdeRetryInitialMs;
        s_scheduledAdviseRetries = 0;
        ArmSessionPatchTimers();
        SafeDebugLog(
            DBG_IMPORTANT,
            L"[TaskbarCompat][TapSite] AdviseVisualTreeChange OK — сессия опубликована tid=%u",
            static_cast<unsigned>(GetCurrentThreadId()));

        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE TaskbarTapSite::GetSite(REFIID riid, void** ppvSite) noexcept
    {
        if (!ppvSite)
            return E_POINTER;
        *ppvSite = nullptr;
        if (!m_site)
            return E_FAIL;
        return m_site->QueryInterface(riid, ppvSite);
    }

    void TaskbarTapSite::ShutdownActiveWatcher() noexcept
    {
        CancelMarshalTimersOnSta();

        TaskbarVisualTreeWatcher* watcher        = nullptr;
        IVisualTreeService3*      vts            = nullptr;
        TaskbarVisualTreeWatcher* pendingWatcher = nullptr;
        IVisualTreeService3*      pendingVts     = nullptr;
        bool                      pendingUnadviseConfirmed = false;
        bool                      stashBusy      = false;
        {
            std::lock_guard lock(g_sessionMx);
            watcher = g_activeWatcher;
            vts     = g_activeVts;
            g_activeWatcher = nullptr;
            g_activeVts = nullptr;
            // Брошенная сессия (stash): если её объекты сейчас «в руках» SetSite/Retry
            // (g_setSiteBusy), не трогаем — fail-ветка того же потока обязана прибрать
            // их сама (ResolvePendingSessionIfStopping). Снимать из-под него нельзя (UAF).
            if (!g_setSiteBusy.load(std::memory_order_acquire))
            {
                pendingWatcher = g_pendingWatcher;
                pendingVts     = g_pendingVts;
                pendingUnadviseConfirmed = g_pendingUnadviseConfirmed;
                g_pendingWatcher = nullptr;
                g_pendingVts     = nullptr;
                g_pendingUnadviseConfirmed = false;
            }
            else if (g_pendingWatcher || g_pendingVts)
            {
                stashBusy = true;
            }
        }
        // Clear after taking the session lock: a concurrent SetSite either published
        // before this point (so Stop clears it) or observes shutdown and cannot publish.
        SetTaskbarVisualTreeInactive();

        if (!watcher && !vts && !pendingWatcher && !pendingVts)
        {
            // Нет активной IXDE-сессии (Advise не удался или сессия не успела создать watcher),
            // но marshal-окно могло остаться: EnsureTaskbarMarshalWindow вызывается в SetSite
            // до Advise. После FreeLibrary(TaskbarCompat) его lpfnWndProc указывает в
            // выгруженный модуль — любое сообщение в это окно = краш explorer
            // (дамп explorer.exe.55880). Унижаем таймеры и уничтожаем окно.
            if (const HWND hMsg = (s_marshalHwnd && IsWindow(s_marshalHwnd)) ? s_marshalHwnd : nullptr)
            {
                const DWORD wndTid = GetWindowThreadProcessId(hMsg, nullptr);
                if (wndTid != 0 && GetCurrentThreadId() == wndTid)
                {
                    DestroyMarshalWindowOnOwnerThread(hMsg);
                }
                else
                {
                    DWORD_PTR result = 0;
                    constexpr UINT kTimeoutMs = 15'000;
                    if (SendMessageTimeoutW(
                            hMsg,
                            TaskbarCompatMsg::WM_GLASS_TASKBAR_XAML_SHUTDOWN,
                            0,
                            0,
                            SMTO_ABORTIFHUNG,
                            kTimeoutMs,
                            &result) == 0)
                    {
                        DebugLog(
                            DBG_WARNING,
                            L"[TaskbarCompat][TapSite] Shutdown: не удалось отправить WM_GLASS_TASKBAR_XAML_SHUTDOWN маршал-окну GLE=%u",
                            static_cast<unsigned>(GetLastError()));
                    }
                }
            }
            if (stashBusy)
            {
                // SetSite/Retry держит брошенную сессию — её приберёт сам поток
                // (g_shutdownDone уже выставлен → ResolvePendingSessionIfStopping).
                DebugLog(
                    DBG_NORMAL,
                    L"[TaskbarCompat][TapSite] Shutdown: stash в работе SetSite/Retry — приберут сами");
            }
            DebugLog(DBG_NORMAL, L"[TaskbarCompat][TapSite] Shutdown: nothing to stop");
            return;
        }

        DebugLog(DBG_IMPORTANT, L"[TaskbarCompat][TapSite] ShutdownActiveWatcher: BEGIN");

        const HWND hMsg = (s_marshalHwnd && IsWindow(s_marshalHwnd)) ? s_marshalHwnd : nullptr;
        DWORD      wndTid = 0;
        if (hMsg)
            wndTid = GetWindowThreadProcessId(hMsg, nullptr);

        const bool needMarshal = hMsg && wndTid != 0 && GetCurrentThreadId() != wndTid;
        if (needMarshal)
        {
            auto* payload = new (std::nothrow) ShutdownPayload{
                watcher, vts, pendingWatcher, pendingVts, pendingUnadviseConfirmed };
            if (!payload)
            {
                DebugLog(DBG_ERROR, L"[TaskbarCompat][TapSite] Shutdown: нет памяти для payload — прямой вызов");
                RunShutdownSessionOrRetain(watcher, vts);
                RunShutdownSessionOrRetain(pendingWatcher, pendingVts, pendingUnadviseConfirmed);
                CoFreeUnusedLibraries();
                DebugLog(DBG_IMPORTANT, L"[TaskbarCompat][TapSite] ShutdownActiveWatcher: END");
                return;
            }

            DWORD_PTR result = 0;
            constexpr UINT kTimeoutMs = 15'000;
            if (SendMessageTimeoutW(
                    hMsg,
                    TaskbarCompatMsg::WM_GLASS_TASKBAR_XAML_SHUTDOWN,
                    0,
                    reinterpret_cast<LPARAM>(payload),
                    SMTO_ABORTIFHUNG,
                    kTimeoutMs,
                    &result) != 0)
            {
                DebugLog(DBG_IMPORTANT, L"[TaskbarCompat][TapSite] ShutdownActiveWatcher: END");
                return;
            }

            DebugLog(DBG_WARNING,
                L"[TaskbarCompat][TapSite] SendMessageTimeout marshal GLE=%u — повтор 30s",
                static_cast<unsigned>(GetLastError()));
            if (SendMessageTimeoutW(
                    hMsg,
                    TaskbarCompatMsg::WM_GLASS_TASKBAR_XAML_SHUTDOWN,
                    0,
                    reinterpret_cast<LPARAM>(payload),
                    SMTO_ABORTIFHUNG,
                    30'000,
                    &result) != 0)
            {
                DebugLog(DBG_IMPORTANT,
                    L"[TaskbarCompat][TapSite] Shutdown marshalled (повтор) tid=%u",
                    static_cast<unsigned>(wndTid));
                DebugLog(DBG_IMPORTANT, L"[TaskbarCompat][TapSite] ShutdownActiveWatcher: END");
                return;
            }

            DebugLog(DBG_CRITICAL,
                L"[TaskbarCompat][TapSite] marshal не удался — Restore/Unadvise с чужого потока");
            delete payload;
        }

        CancelMarshalTimersOnSta();
        RunShutdownSessionOrRetain(watcher, vts);
        RunShutdownSessionOrRetain(pendingWatcher, pendingVts, pendingUnadviseConfirmed);
        CoFreeUnusedLibraries();

        if (!needMarshal && hMsg && wndTid != 0 && GetCurrentThreadId() == wndTid)
            DestroyMarshalWindowOnOwnerThread(hMsg);

        DebugLog(DBG_IMPORTANT, L"[TaskbarCompat][TapSite] ShutdownActiveWatcher: END");
    }

    bool TaskbarTapSite_PostVtcRectangleAdd(
        TaskbarVisualTreeWatcher* watcher,
        std::uint64_t             parentHandle,
        std::uint64_t             elementHandle,
        bool                      isBackgroundFill) noexcept
    {
        return PostVtcRectangleAdd(watcher, parentHandle, elementHandle, isBackgroundFill);
    }

    void TaskbarTapSite::ReapplyActiveWatcherXamlBackgroundPatches() noexcept
    {
        InvokeActiveWatcherReapplyPatchedBrushes();
        RetryActiveWatcherPendingRectangles();
    }

    void TaskbarTapSite::ReloadSettingsAndReapply() noexcept
    {
        if (IsTapShutdownRequested())
            return;
        if (s_marshalHwnd && IsWindow(s_marshalHwnd))
        {
            const DWORD marshalTid = GetWindowThreadProcessId(s_marshalHwnd, nullptr);
            if (marshalTid != 0 && marshalTid != GetCurrentThreadId())
            {
                DWORD_PTR sendResult = 0;
                const LRESULT sm = SendMessageTimeoutW(
                    s_marshalHwnd,
                    TaskbarCompatMsg::WM_GLASS_TASKBAR_REAPPLY_SETTINGS,
                    0,
                    0,
                    SMTO_ABORTIFHUNG | SMTO_BLOCK,
                    3000,
                    &sendResult);
                if (sm == 0)
                {
                    DebugLog(
                        DBG_WARNING,
                        L"[TaskbarCompat][TapSite] SendMessageTimeout(REAPPLY_SETTINGS) failed GLE=%u — inline",
                        static_cast<unsigned>(GetLastError()));
                    ReloadSettingsAndReapplyOnMarshalThread();
                }
                return;
            }
        }

        ReloadSettingsAndReapplyOnMarshalThread();
    }

    void TaskbarTapSite::RequestReloadSettingsAndReapply() noexcept
    {
        if (IsTapShutdownRequested())
            return;

        if (s_marshalHwnd && IsWindow(s_marshalHwnd)
            && PostMessageW(
                   s_marshalHwnd,
                   TaskbarCompatMsg::WM_GLASS_TASKBAR_REAPPLY_SETTINGS,
                   0,
                   0) != 0)
        {
            return;
        }

        // Нет marshal-окна (TAP ещё не поднялся) — исходный путь: он сам решает,
        // слать Send на чужой поток или выполнять inline.
        ReloadSettingsAndReapply();
    }

    void TaskbarTapSite::StartOgPatchReassertIfNeeded() noexcept
    {
        if (IsTapShutdownRequested())
            return;
        if (!s_marshalHwnd || !IsWindow(s_marshalHwnd))
            return;

        const DWORD marshalTid = GetWindowThreadProcessId(s_marshalHwnd, nullptr);
        if (marshalTid != 0 && marshalTid != GetCurrentThreadId())
        {
            if (PostMessageW(
                    s_marshalHwnd,
                    TaskbarCompatMsg::WM_GLASS_TASKBAR_START_OG_REASSERT,
                    0,
                    0) == 0)
            {
                DebugLog(
                    DBG_WARNING,
                    L"[TaskbarCompat][TapSite] PostMessage(OG reassert) failed GLE=%u",
                    static_cast<unsigned>(GetLastError()));
            }
            return;
        }

        StartOgPatchReassertTimerOnMarshalHwnd();
    }
}
