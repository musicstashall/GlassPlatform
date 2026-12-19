#pragma once

#include <chrono>
#include <cstdint>
#include <unordered_map>
#include <vector>

#include <xamlOM.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Numerics.h>
#include <winrt/Windows.UI.Composition.h>
#include <winrt/Windows.UI.Xaml.h>
#include <winrt/Windows.UI.Xaml.Hosting.h>
#include <winrt/Windows.UI.Xaml.Input.h>
#include <winrt/Windows.UI.Xaml.Media.h>

#include "config/TaskbarRegistry.h"

namespace TaskbarCompat
{
    // Opt-in TaskListButton effects: hover, attention, launch bounce, and pointer magnification.
    // Composition transforms do not change XAML layout or taskbar HWND geometry.
    class TaskbarIconAnimationRegistry final
    {
    public:
        explicit TaskbarIconAnimationRegistry(Registry::Settings settings) noexcept;
        ~TaskbarIconAnimationRegistry();

        TaskbarIconAnimationRegistry(const TaskbarIconAnimationRegistry&) = delete;
        TaskbarIconAnimationRegistry& operator=(const TaskbarIconAnimationRegistry&) = delete;

        // Returns true when the content panel was found and subscriptions are
        // attached. Returns false when registration must be deferred (button
        // template not applied yet) so the caller can retry on later tree Adds.
        [[nodiscard]] bool RegisterButton(
            InstanceHandle handle,
            winrt::Windows::UI::Xaml::FrameworkElement const& button) noexcept;
        void Unregister(InstanceHandle handle) noexcept;
        void UpdateSettings(Registry::Settings settings) noexcept;
        void RestoreAll() noexcept;

        // 0 = inactive (disabled or stopped), 1 = starting (enabled, no live
        // buttons yet), 2 = running (effects attached to registered buttons).
        // Published into InjectProcessMap by this registry; read back through
        // TaskbarCompat_GetIconEffectsDiagState for map republish.
        [[nodiscard]] static DWORD GetDiagState() noexcept;

    private:
        struct VisualStateHook
        {
            winrt::Windows::UI::Xaml::VisualStateGroup group{ nullptr };
            winrt::event_token token{};
        };

        struct ButtonEntry
        {
            // XAML content panel under TaskListButton; never retain the custom button object.
            winrt::Windows::UI::Xaml::FrameworkElement button{ nullptr };
            winrt::event_token pointerEnteredToken{};
            winrt::event_token pointerExitedToken{};
            winrt::event_token pointerMovedToken{};
            winrt::event_token loadedToken{};
            winrt::event_token unloadedToken{};
            winrt::event_token tappedToken{};
            std::chrono::steady_clock::time_point animationStart{};
            std::chrono::steady_clock::time_point lastLaunchBounce{};
            winrt::Windows::UI::Composition::Visual launchAnimatedVisual{ nullptr };
            std::vector<winrt::Windows::UI::Composition::Visual> magnificationAnimatedVisuals;
            bool initialLoadSeen{};
            std::vector<winrt::Windows::UI::Composition::Visual> hoverAnimatedVisuals;
            std::vector<winrt::Windows::UI::Composition::Visual> attentionAnimatedVisuals;
            std::vector<VisualStateHook> attentionStateHooks;
            bool attentionActive{};
        };

        void OnPointerEntered(
            InstanceHandle handle,
            winrt::Windows::UI::Xaml::Input::PointerRoutedEventArgs const& args) noexcept;
        void OnPointerExited(InstanceHandle handle) noexcept;
        void OnPointerMoved(
            InstanceHandle handle,
            winrt::Windows::UI::Xaml::Input::PointerRoutedEventArgs const& args) noexcept;
        void UpdateMagnification() noexcept;
        void ResetMagnification() noexcept;
        void OnButtonLoaded(InstanceHandle handle) noexcept;
        void OnButtonUnloaded(InstanceHandle handle) noexcept;
        void OnButtonTapped(InstanceHandle handle,
                            winrt::Windows::UI::Xaml::Input::PointerRoutedEventArgs const& args) noexcept;
        void AttachAttentionStateHooks(InstanceHandle handle, ButtonEntry& entry) noexcept;
        void DetachAttentionStateHooks(ButtonEntry& entry) noexcept;
        void UpdateAttentionState(InstanceHandle handle) noexcept;
        void StartAttentionPulse(ButtonEntry& entry) noexcept;
        void StartLaunchBounce(ButtonEntry& entry) noexcept;
        void ResetLaunchEntry(ButtonEntry& entry) noexcept;
        void ResetHoverEntry(ButtonEntry& entry) noexcept;
        void ResetAttentionEntry(ButtonEntry& entry) noexcept;
        void ResetEntry(ButtonEntry& entry) noexcept;
        // Пересчитать состояние подсистемы (диаг-биты InjectProcessMap):
        // включено ли анимацией и есть ли зарегистрированные кнопки.
        void EvaluateDiagState() noexcept;

        DWORD m_effect{};
        bool m_attentionPulseEnabled{};
        bool m_launchBounceEnabled{};
        InstanceHandle m_magnificationSource{};
        winrt::Windows::Foundation::Point m_magnificationPointerPosition{};
        std::chrono::steady_clock::time_point m_startedAt{};
        bool m_restoring{};
        std::unordered_map<InstanceHandle, ButtonEntry> m_buttons;
    };
}
