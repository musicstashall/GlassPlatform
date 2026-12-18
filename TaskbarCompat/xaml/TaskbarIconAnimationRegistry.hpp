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
    // One-shot pointer-enter bounce for TaskListButton content.
    // The button itself is not transformed, keeping its hit-test geometry stable.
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
        struct ButtonEntry
        {
            winrt::Windows::UI::Xaml::FrameworkElement button{ nullptr };
            winrt::event_token pointerEnteredToken{};
            winrt::event_token pointerExitedToken{};
            std::chrono::steady_clock::time_point animationStart{};
            std::vector<winrt::Windows::UI::Composition::Visual> animatedVisuals;
        };

        void OnPointerEntered(InstanceHandle handle) noexcept;
        void OnPointerExited(InstanceHandle handle) noexcept;
        void ResetEntry(ButtonEntry& entry) noexcept;

        DWORD m_effect{};
        bool m_restoring{};
        std::unordered_map<InstanceHandle, ButtonEntry> m_buttons;
    };
}
