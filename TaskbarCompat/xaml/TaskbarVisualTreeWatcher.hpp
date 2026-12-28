#pragma once
#include <atomic>
#include "GlassSync.h"
#include <memory>
#include <mutex>
#include <unknwn.h>
#include <vector>
#include <xamlOM.h>

#include <winrt/Windows.UI.Xaml.h>
#include <winrt/Windows.UI.Xaml.Media.h>
#include <winrt/Windows.UI.Xaml.Shapes.h>

#include "config/TaskbarRegistry.h"
#include "xaml/InputSwitchPanelRegistry.hpp"
#include "xaml/TaskbarIconAnimationRegistry.hpp"
#include "xaml/TrayOverflowPanelRegistry.hpp"
#include "xaml/TrayHoverFlyoutPanelRegistry.hpp"
#include "xaml/TrayTooltipPanelRegistry.hpp"
#include "xaml/TrayMenuFlyoutPanelRegistry.hpp"

struct IXamlDiagnostics;

namespace TaskbarCompat
{
    class TaskbarBackgroundRegistry;

    // UWP Visual Tree Watcher для панели задач Win11.
    //
    // Минимальная схема: реагируем только на Add Rectangle name=BackgroundFill /
    // BackgroundStroke. Через FindParent("TaskbarFrame", parentElement) поднимаемся
    // до фрейма, получаем его frameHandle через GetHandleFromIInspectable и
    // upsert-ом регистрируем в TaskbarBackgroundRegistry. На Remove —
    // UnregisterFrame по handle.
    //
    // Ветки Add DesktopWindowXamlSource и Add Taskbar.TaskbarFrame намеренно
    // пропускаются: HWND острова в TaskbarCompat не используется (SWCA / эффекты
    // задаёт GlassCore на Shell_TrayWnd), а ABI-вызовы внутри них (FromHandle,
    // Content(), QueryInterface(IDesktopWindowXamlSourceNative)) на Win11 24H2
    // детерминированно роняли explorer.exe.
    class TaskbarVisualTreeWatcher final : public IVisualTreeServiceCallback2
    {
    public:
        TaskbarVisualTreeWatcher(IXamlDiagnostics* diagnostics, Registry::Settings settings) noexcept;

        HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppvObject) noexcept override;
        ULONG STDMETHODCALLTYPE AddRef() noexcept override;
        ULONG STDMETHODCALLTYPE Release() noexcept override;

        HRESULT STDMETHODCALLTYPE OnVisualTreeChange(
            ParentChildRelation relation,
            VisualElement element,
            VisualMutationType mutationType) noexcept override;

        HRESULT STDMETHODCALLTYPE OnElementStateChanged(
            InstanceHandle element,
            VisualElementState elementState,
            LPCWSTR context) noexcept override;

        // Восстановить все оригинальные кисти — вызывается перед UnadviseVisualTreeChange
        // (TaskbarTapSite::ShutdownWatcher). Также закрывает callback-barrier:
        // последующие OnVisualTreeChange сразу возвращают S_OK.
        void RestoreAllFills() noexcept;

        // Закрыть barrier новых callback'ов (in-flight не прерываются).
        void CloseCallbacks() noexcept;

        // Дождаться завершения in-flight OnVisualTreeChange/OnElementStateChanged
        // не дольше timeoutMs (Windhawk pattern, бюджет ≤5 с). false — таймаут
        // либо вызов с потока, уже находящегося внутри callback.
        [[nodiscard]] bool DrainInFlightCallbacks(DWORD timeoutMs) noexcept;

        // Повторно выставить кисти (ручной вызов; обычно не нужно — см. callbacks Fill на Rectangle).
        void ReapplyPatchedBrushes() noexcept;

        // True when every registered frame already carries the target border
        // stroke (OG reassert timer early-stop confirmation).
        [[nodiscard]] bool IsBorderStrokeApplied() noexcept;

        /// Theme/visual style: ClearValue → re-sample originals → Apply (не stale original*).
        void RecaptureAfterThemeChange(Registry::Settings barSettings) noexcept;

        void UpdateSettings(Registry::Settings settings) noexcept;

        // Применить патч Rectangle по diagnostic handles (STA / маршалинг с потока VTC).
        [[nodiscard]] bool ApplyRectangleAddFromHandles(
            InstanceHandle parentHandle,
            InstanceHandle elementHandle,
            bool isBackgroundFill) noexcept;

        /// Повторить отложенные Rectangle, у которых ещё не было TaskbarFrame в дереве.
        void RetryPendingRectanglePatches() noexcept;

        // Re-attempt icon-effect registrations deferred at earlier Adds (button
        // template not applied yet or handle not resolvable). Runs from the VTC
        // callback only — the same context as RegisterButton.
        void RetryPendingIconButtons() noexcept;

    private:
        struct PendingRectanglePatch
        {
            InstanceHandle parent{};
            InstanceHandle element{};
            bool           isBackgroundFill = false;
        };

        void EnqueuePendingRectanglePatch(
            InstanceHandle parentHandle,
            InstanceHandle elementHandle,
            bool isBackgroundFill) noexcept;

        // Поздний sample системных кистей bar меняет defaults всех surfaces.
        // Перечитываем и фактически применяем их, не трогая явно заданные цвета.
        void RefreshDependentSurfaceSettings() noexcept;

        ~TaskbarVisualTreeWatcher();

        // Тело коллбэка (SEH — во внешней обёртке OnVisualTreeChange).
        HRESULT OnVisualTreeChangeImpl(
            ParentChildRelation relation,
            VisualElement element,
            VisualMutationType mutationType) noexcept;

        template<typename T>
        T FromHandle(InstanceHandle handle) noexcept;

        winrt::Windows::UI::Xaml::FrameworkElement FindParent(
            std::wstring_view name,
            winrt::Windows::UI::Xaml::FrameworkElement element) noexcept;

        std::atomic<ULONG> m_ref{ 1 };
        // In-flight callback'и VTC (подсчёт — только plain atomic inc/dec вокруг
        // SEH-обёртки, без RAII-объектов: деструкторы не обязаны выполниться при
        // SEH-unwind). Barrier закрывается перед Release creator-ссылок при сбросе
        // сессии, чтобы не отпустить объект под ногами у активного callback'а.
        std::atomic<long> m_inFlightCallbacks{ 0 };
        std::atomic<bool> m_callbacksClosed{ false };
        // false после SEH/AV на IXamlDiagnostics — дальше FromHandle no-op (не ронять explorer).
        std::atomic<bool> m_diagUsable{ true };
        IXamlDiagnostics* m_xamlDiagnostics{ nullptr };
        std::unique_ptr<TaskbarBackgroundRegistry> m_registry;
        std::unique_ptr<TaskbarIconAnimationRegistry> m_iconAnimationRegistry;
        std::unique_ptr<InputSwitchPanelRegistry> m_inputSwitchRegistry;
        std::unique_ptr<TrayOverflowPanelRegistry> m_overflowRegistry;
        std::unique_ptr<TrayHoverFlyoutPanelRegistry> m_hoverFlyoutRegistry;
        std::unique_ptr<TrayTooltipPanelRegistry> m_tooltipRegistry;
        std::unique_ptr<TrayMenuFlyoutPanelRegistry> m_menuFlyoutRegistry;
        GlassMutex m_pendingMx;
        std::vector<PendingRectanglePatch> m_pendingRectangles;
        // TaskListButton handles whose icon-effect registration is deferred;
        // flushed by RetryPendingIconButtons on subsequent VTC Adds.
        std::vector<InstanceHandle> m_pendingIconButtons;
    };
}
