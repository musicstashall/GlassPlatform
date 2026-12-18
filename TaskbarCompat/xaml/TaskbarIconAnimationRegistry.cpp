#include "TaskbarPch.h"
#include "xaml/TaskbarIconAnimationRegistry.hpp"

#include <winrt/Windows.UI.Xaml.Controls.h>
#include <winrt/Windows.UI.Xaml.Input.h>

#include <chrono>
#include <utility>

namespace TaskbarCompat
{
    namespace wux = winrt::Windows::UI::Xaml;
    namespace wuxc = winrt::Windows::UI::Xaml::Controls;
    namespace wuxh = winrt::Windows::UI::Xaml::Hosting;
    namespace wuxm = winrt::Windows::UI::Xaml::Media;
    namespace wuc = winrt::Windows::UI::Composition;
    namespace wf = winrt::Windows::Foundation;
    namespace wfn = winrt::Windows::Foundation::Numerics;

    namespace
    {
        constexpr auto kBounceDuration = std::chrono::milliseconds{ 420 };
        constexpr float kBounceHeightDip = 5.0f;

        [[nodiscard]] wuxc::Panel FindButtonRootPanel(wux::FrameworkElement const& button) noexcept
        {
            try
            {
                wux::DependencyObject node = button;
                while (node && wuxm::VisualTreeHelper::GetChildrenCount(node) == 1)
                {
                    node = wuxm::VisualTreeHelper::GetChild(node, 0);
                    if (auto panel = node.try_as<wuxc::Panel>(); panel && panel.Background())
                        return panel;
                }
            }
            catch (...)
            {
            }
            return nullptr;
        }
    }

    TaskbarIconAnimationRegistry::TaskbarIconAnimationRegistry(Registry::Settings settings) noexcept
        : m_enabled(settings.iconBounceOnHover)
    {
    }

    TaskbarIconAnimationRegistry::~TaskbarIconAnimationRegistry()
    {
        RestoreAll();
    }

    void TaskbarIconAnimationRegistry::RegisterButton(
        InstanceHandle handle,
        wux::FrameworkElement const& button) noexcept
    {
        if (handle == 0 || !button || m_restoring)
            return;

        try
        {
            Unregister(handle);
            ButtonEntry entry{};
            entry.button = button;
            entry.pointerEnteredToken = button.PointerEntered(
                [this, handle](auto&&, auto&&)
                {
                    OnPointerEntered(handle);
                });
            m_buttons.emplace(handle, std::move(entry));
        }
        catch (...)
        {
        }
    }

    void TaskbarIconAnimationRegistry::Unregister(InstanceHandle handle) noexcept
    {
        const auto it = m_buttons.find(handle);
        if (it == m_buttons.end())
            return;

        ResetEntry(it->second);
        try
        {
            if (it->second.button)
                it->second.button.PointerEntered(it->second.pointerEnteredToken);
        }
        catch (...)
        {
        }
        m_buttons.erase(it);
    }

    void TaskbarIconAnimationRegistry::UpdateSettings(Registry::Settings settings) noexcept
    {
        m_enabled = settings.iconBounceOnHover;
        if (!m_enabled)
        {
            for (auto& [_, entry] : m_buttons)
                ResetEntry(entry);
        }
    }

    void TaskbarIconAnimationRegistry::RestoreAll() noexcept
    {
        if (m_restoring)
            return;
        m_restoring = true;
        m_enabled = false;
        while (!m_buttons.empty())
            Unregister(m_buttons.begin()->first);
        m_restoring = false;
    }

    void TaskbarIconAnimationRegistry::ResetEntry(ButtonEntry& entry) noexcept
    {
        for (auto& visual : entry.animatedVisuals)
        {
            try
            {
                visual.StopAnimation(L"Translation");
                visual.Properties().InsertVector3(L"Translation", wfn::float3{ 0.0f, 0.0f, 0.0f });
            }
            catch (...)
            {
            }
        }
        entry.animatedVisuals.clear();
    }

    void TaskbarIconAnimationRegistry::OnPointerEntered(InstanceHandle handle) noexcept
    {
        if (!m_enabled || m_restoring)
            return;

        const auto it = m_buttons.find(handle);
        if (it == m_buttons.end())
            return;

        ButtonEntry& entry = it->second;
        ResetEntry(entry);
        const auto panel = FindButtonRootPanel(entry.button);
        if (!panel)
            return;

        try
        {
            const int childCount = wuxm::VisualTreeHelper::GetChildrenCount(panel);
            for (int i = 0; i < childCount; ++i)
            {
                const auto child = wuxm::VisualTreeHelper::GetChild(panel, i).try_as<wux::UIElement>();
                if (!child)
                    continue;

                wuxh::ElementCompositionPreview::SetIsTranslationEnabled(child, true);
                const auto visual = wuxh::ElementCompositionPreview::GetElementVisual(child);
                const auto compositor = visual.Compositor();

                wuc::Vector3KeyFrameAnimation animation = compositor.CreateVector3KeyFrameAnimation();
                animation.InsertKeyFrame(0.00f, wfn::float3{ 0.0f, 0.0f, 0.0f });
                animation.InsertKeyFrame(0.28f, wfn::float3{ 0.0f, -kBounceHeightDip, 0.0f });
                animation.InsertKeyFrame(0.50f, wfn::float3{ 0.0f, 2.0f, 0.0f });
                animation.InsertKeyFrame(0.68f, wfn::float3{ 0.0f, -1.0f, 0.0f });
                animation.InsertKeyFrame(0.82f, wfn::float3{ 0.0f, 0.6f, 0.0f });
                animation.InsertKeyFrame(1.00f, wfn::float3{ 0.0f, 0.0f, 0.0f });
                animation.Duration(std::chrono::duration_cast<wf::TimeSpan>(kBounceDuration));
                animation.IterationBehavior(wuc::AnimationIterationBehavior::Count);
                animation.IterationCount(1);

                visual.Properties().InsertVector3(L"Translation", wfn::float3{ 0.0f, 0.0f, 0.0f });
                entry.animatedVisuals.push_back(visual);
                visual.StartAnimation(L"Translation", animation);
            }
        }
        catch (...)
        {
            ResetEntry(entry);
        }
    }
}
