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
#include <winrt/Windows.UI.Xaml.Media.h>

#include "config/TaskbarRegistry.h"

namespace TaskbarCompat
{
    // Opt-in TaskListButton content animations (hover bounce/breathing and attention pulse).
    // Button roots are not transformed, keeping taskbar layout and hit-test geometry stable.
    class TaskbarIconAnimationRegistry final
    {
    public:
        explicit TaskbarIconAnimationRegistry(Registry::Settings settings) noexcept;
        ~TaskbarIconAnimationRegistry();

        TaskbarIconAnimationRegistry(const TaskbarIconAnimationRegistry&) = delete;
        TaskbarIconAnimationRegistry& operator=(const TaskbarIconAnimationRegistry&) = delete;

        void RegisterButton(
            InstanceHandle handle,
            winrt::Windows::UI::Xaml::FrameworkElement const& button) noexcept;
        void Unregister(InstanceHandle handle) noexcept;
        void UpdateSettings(Registry::Settings settings) noexcept;
        void RestoreAll() noexcept;

    private:
        struct VisualStateHook
        {
            winrt::Windows::UI::Xaml::VisualStateGroup group{ nullptr };
            winrt::event_token token{};
        };

        struct ButtonEntry
        {
            winrt::Windows::UI::Xaml::FrameworkElement button{ nullptr };
            winrt::event_token pointerEnteredToken{};
            winrt::event_token pointerExitedToken{};
            winrt::event_token loadedToken{};
            winrt::event_token unloadedToken{};
            std::chrono::steady_clock::time_point animationStart{};
            std::vector<winrt::Windows::UI::Composition::Visual> hoverAnimatedVisuals;
            std::vector<winrt::Windows::UI::Composition::Visual> attentionAnimatedVisuals;
            std::vector<VisualStateHook> attentionStateHooks;
            bool attentionActive{};
        };

        void OnPointerEntered(InstanceHandle handle) noexcept;
        void OnPointerExited(InstanceHandle handle) noexcept;
        void OnButtonLoaded(InstanceHandle handle) noexcept;
        void OnButtonUnloaded(InstanceHandle handle) noexcept;
        void AttachAttentionStateHooks(InstanceHandle handle, ButtonEntry& entry) noexcept;
        void DetachAttentionStateHooks(ButtonEntry& entry) noexcept;
        void UpdateAttentionState(InstanceHandle handle) noexcept;
        void StartAttentionPulse(ButtonEntry& entry) noexcept;
        void ResetHoverEntry(ButtonEntry& entry) noexcept;
        void ResetAttentionEntry(ButtonEntry& entry) noexcept;
        void ResetEntry(ButtonEntry& entry) noexcept;

        DWORD m_effect{};
        bool m_attentionPulseEnabled{};
        bool m_restoring{};
        std::unordered_map<InstanceHandle, ButtonEntry> m_buttons;
    };
}
