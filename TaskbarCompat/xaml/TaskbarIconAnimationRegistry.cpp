#include "TaskbarPch.h"
#include "xaml/TaskbarIconAnimationRegistry.hpp"

#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.UI.Xaml.Controls.h>
#include <winrt/Windows.UI.Xaml.Input.h>

#include <DebugLog.h>

#include <chrono>
#include <string_view>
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
        constexpr DWORD kEffectNone = 0;
        constexpr DWORD kEffectBounceOnHover = 1;
        constexpr DWORD kEffectIdleBreathing = 2;
        constexpr auto kBounceDuration = std::chrono::milliseconds{ 420 };
        constexpr auto kBreathingDuration = std::chrono::milliseconds{ 1100 };
        constexpr auto kAttentionPulseDuration = std::chrono::milliseconds{ 900 };
        constexpr float kBounceHeightDip = 5.0f;
        constexpr float kBreathingHeightDip = 2.0f;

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
        : m_effect(settings.iconAnimationEffect)
        , m_attentionPulseEnabled(settings.iconAttentionPulseEnabled)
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
            entry.pointerExitedToken = button.PointerExited(
                [this, handle](auto&&, auto&&)
                {
                    OnPointerExited(handle);
                });
            entry.loadedToken = button.Loaded(
                [this, handle](auto&&, auto&&)
                {
                    OnButtonLoaded(handle);
                });
            entry.unloadedToken = button.Unloaded(
                [this, handle](auto&&, auto&&)
                {
                    OnButtonUnloaded(handle);
                });
            m_buttons.emplace(handle, std::move(entry));
            if (button.IsLoaded())
                OnButtonLoaded(handle);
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

        DetachAttentionStateHooks(it->second);
        ResetEntry(it->second);
        try
        {
            if (it->second.button)
            {
                it->second.button.PointerEntered(it->second.pointerEnteredToken);
                it->second.button.PointerExited(it->second.pointerExitedToken);
                it->second.button.Loaded(it->second.loadedToken);
                it->second.button.Unloaded(it->second.unloadedToken);
            }
        }
        catch (...)
        {
        }
        m_buttons.erase(it);
    }

    void TaskbarIconAnimationRegistry::OnButtonLoaded(InstanceHandle handle) noexcept
    {
        if (m_restoring)
            return;
        const auto it = m_buttons.find(handle);
        if (it == m_buttons.end())
            return;
        AttachAttentionStateHooks(handle, it->second);
    }

    void TaskbarIconAnimationRegistry::OnButtonUnloaded(InstanceHandle handle) noexcept
    {
        const auto it = m_buttons.find(handle);
        if (it == m_buttons.end())
            return;

        DetachAttentionStateHooks(it->second);
        it->second.attentionActive = false;
        ResetEntry(it->second);
    }

    void TaskbarIconAnimationRegistry::AttachAttentionStateHooks(
        InstanceHandle handle,
        ButtonEntry& entry) noexcept
    {
        DetachAttentionStateHooks(entry);
        entry.attentionActive = false;
        if (!entry.button)
            return;

        try
        {
            std::vector<wux::FrameworkElement> pending{ entry.button };
            while (!pending.empty())
            {
                auto element = std::move(pending.back());
                pending.pop_back();

                for (const auto& group : wux::VisualStateManager::GetVisualStateGroups(element))
                {
                    auto token = group.CurrentStateChanged(
                        [this, handle](auto&&, auto&&)
                        {
                            UpdateAttentionState(handle);
                        });
                    entry.attentionStateHooks.push_back(VisualStateHook{ group, token });
                }

                const int childCount = wuxm::VisualTreeHelper::GetChildrenCount(element);
                for (int i = 0; i < childCount; ++i)
                {
                    if (auto child = wuxm::VisualTreeHelper::GetChild(element, i)
                            .try_as<wux::FrameworkElement>())
                    {
                        pending.push_back(std::move(child));
                    }
                }
            }
            UpdateAttentionState(handle);
        }
        catch (...)
        {
            DetachAttentionStateHooks(entry);
            entry.attentionActive = false;
        }
    }

    void TaskbarIconAnimationRegistry::DetachAttentionStateHooks(ButtonEntry& entry) noexcept
    {
        for (auto& hook : entry.attentionStateHooks)
        {
            try
            {
                if (hook.group)
                    hook.group.CurrentStateChanged(hook.token);
            }
            catch (...)
            {
            }
        }
        entry.attentionStateHooks.clear();
    }

    void TaskbarIconAnimationRegistry::UpdateAttentionState(InstanceHandle handle) noexcept
    {
        const auto it = m_buttons.find(handle);
        if (it == m_buttons.end())
            return;

        ButtonEntry& entry = it->second;
        bool attentionActive = false;
        for (const auto& hook : entry.attentionStateHooks)
        {
            try
            {
                if (!hook.group)
                    continue;
                const auto state = hook.group.CurrentState();
                if (!state)
                    continue;
                const auto name = state.Name();
                const std::wstring_view nameView{ name.c_str() };
                if (nameView.starts_with(L"RequestingAttention"))
                {
                    attentionActive = true;
                    break;
                }
            }
            catch (...)
            {
            }
        }

        if (entry.attentionActive == attentionActive)
            return;
        entry.attentionActive = attentionActive;
        DebugLog(
            DBG_NORMAL,
            L"[TaskbarCompat][IconEffect] attention state handle=%llu active=%u enabled=%u",
            static_cast<unsigned long long>(handle),
            attentionActive ? 1u : 0u,
            m_attentionPulseEnabled ? 1u : 0u);
        if (attentionActive && m_attentionPulseEnabled && !m_restoring)
            StartAttentionPulse(entry);
    }

    void TaskbarIconAnimationRegistry::UpdateSettings(Registry::Settings settings) noexcept
    {
        const DWORD newEffect = settings.iconAnimationEffect;
        const bool newAttentionPulseEnabled = settings.iconAttentionPulseEnabled;
        const bool hoverEffectChanged = m_effect != newEffect;
        const bool attentionPulseChanged = m_attentionPulseEnabled != newAttentionPulseEnabled;
        if (!hoverEffectChanged && !attentionPulseChanged)
            return;

        m_effect = newEffect;
        m_attentionPulseEnabled = newAttentionPulseEnabled;
        for (auto& [_, entry] : m_buttons)
        {
            if (hoverEffectChanged)
                ResetHoverEntry(entry);
            if (attentionPulseChanged)
            {
                ResetAttentionEntry(entry);
                if (m_attentionPulseEnabled && entry.attentionActive)
                    StartAttentionPulse(entry);
            }
        }
    }

    void TaskbarIconAnimationRegistry::RestoreAll() noexcept
    {
        if (m_restoring)
            return;
        m_restoring = true;
        m_effect = kEffectNone;
        m_attentionPulseEnabled = false;
        while (!m_buttons.empty())
            Unregister(m_buttons.begin()->first);
        m_restoring = false;
    }

    void TaskbarIconAnimationRegistry::ResetHoverEntry(ButtonEntry& entry) noexcept
    {
        for (auto& visual : entry.hoverAnimatedVisuals)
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
        entry.hoverAnimatedVisuals.clear();
        entry.animationStart = {};
    }

    void TaskbarIconAnimationRegistry::ResetAttentionEntry(ButtonEntry& entry) noexcept
    {
        for (auto& visual : entry.attentionAnimatedVisuals)
        {
            try
            {
                visual.StopAnimation(L"Scale");
                visual.Scale(wfn::float3{ 1.0f, 1.0f, 1.0f });
                visual.CenterPoint(wfn::float3{ 0.0f, 0.0f, 0.0f });
            }
            catch (...)
            {
            }
        }
        entry.attentionAnimatedVisuals.clear();
    }

    void TaskbarIconAnimationRegistry::ResetEntry(ButtonEntry& entry) noexcept
    {
        ResetHoverEntry(entry);
        ResetAttentionEntry(entry);
    }

    void TaskbarIconAnimationRegistry::StartAttentionPulse(ButtonEntry& entry) noexcept
    {
        if (m_restoring || !m_attentionPulseEnabled || !entry.button)
            return;

        ResetAttentionEntry(entry);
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

                const auto visual = wuxh::ElementCompositionPreview::GetElementVisual(child);
                const auto compositor = visual.Compositor();
                const auto size = visual.Size();
                visual.CenterPoint(wfn::float3{ size.x * 0.5f, size.y * 0.5f, 0.0f });
                auto animation = compositor.CreateVector3KeyFrameAnimation();
                const auto easing = compositor.CreateCubicBezierEasingFunction(
                    wfn::float2{ 0.24f, 0.72f }, wfn::float2{ 0.42f, 1.0f });
                animation.InsertKeyFrame(0.00f, wfn::float3{ 1.0f, 1.0f, 1.0f });
                animation.InsertKeyFrame(0.12f, wfn::float3{ 1.08f, 1.08f, 1.0f }, easing);
                animation.InsertKeyFrame(0.25f, wfn::float3{ 1.0f, 1.0f, 1.0f }, easing);
                animation.InsertKeyFrame(0.39f, wfn::float3{ 1.06f, 1.06f, 1.0f }, easing);
                animation.InsertKeyFrame(0.53f, wfn::float3{ 1.0f, 1.0f, 1.0f }, easing);
                animation.InsertKeyFrame(0.68f, wfn::float3{ 1.04f, 1.04f, 1.0f }, easing);
                animation.InsertKeyFrame(0.83f, wfn::float3{ 1.0f, 1.0f, 1.0f }, easing);
                animation.InsertKeyFrame(1.00f, wfn::float3{ 1.0f, 1.0f, 1.0f }, easing);
                animation.Duration(std::chrono::duration_cast<wf::TimeSpan>(kAttentionPulseDuration));
                animation.IterationBehavior(wuc::AnimationIterationBehavior::Count);
                animation.IterationCount(1);

                visual.Scale(wfn::float3{ 1.0f, 1.0f, 1.0f });
                entry.attentionAnimatedVisuals.push_back(visual);
                visual.StartAnimation(L"Scale", animation);
            }
        }
        catch (...)
        {
            ResetAttentionEntry(entry);
        }
    }

    void TaskbarIconAnimationRegistry::OnPointerEntered(InstanceHandle handle) noexcept
    {
        if ((m_effect != kEffectBounceOnHover && m_effect != kEffectIdleBreathing) || m_restoring)
            return;

        const auto it = m_buttons.find(handle);
        if (it == m_buttons.end())
            return;

        ButtonEntry& entry = it->second;
        ResetHoverEntry(entry);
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

                if (m_effect == kEffectIdleBreathing)
                {
                    const auto easing = compositor.CreateCubicBezierEasingFunction(
                        wfn::float2{ 0.42f, 0.0f }, wfn::float2{ 0.58f, 1.0f });
                    animation.InsertKeyFrame(0.00f, wfn::float3{ 0.0f, 0.0f, 0.0f });
                    animation.InsertKeyFrame(0.25f, wfn::float3{ 0.0f, -kBreathingHeightDip, 0.0f }, easing);
                    animation.InsertKeyFrame(0.50f, wfn::float3{ 0.0f, 0.0f, 0.0f }, easing);
                    animation.InsertKeyFrame(0.75f, wfn::float3{ 0.0f, 0.5f, 0.0f }, easing);
                    animation.InsertKeyFrame(1.00f, wfn::float3{ 0.0f, 0.0f, 0.0f }, easing);
                    animation.Duration(std::chrono::duration_cast<wf::TimeSpan>(kBreathingDuration));
                    animation.IterationBehavior(wuc::AnimationIterationBehavior::Forever);
                    entry.animationStart = std::chrono::steady_clock::now();
                }
                else
                {
                    animation.InsertKeyFrame(0.00f, wfn::float3{ 0.0f, 0.0f, 0.0f });
                    animation.InsertKeyFrame(0.28f, wfn::float3{ 0.0f, -kBounceHeightDip, 0.0f });
                    animation.InsertKeyFrame(0.50f, wfn::float3{ 0.0f, 2.0f, 0.0f });
                    animation.InsertKeyFrame(0.68f, wfn::float3{ 0.0f, -1.0f, 0.0f });
                    animation.InsertKeyFrame(0.82f, wfn::float3{ 0.0f, 0.6f, 0.0f });
                    animation.InsertKeyFrame(1.00f, wfn::float3{ 0.0f, 0.0f, 0.0f });
                    animation.Duration(std::chrono::duration_cast<wf::TimeSpan>(kBounceDuration));
                    animation.IterationBehavior(wuc::AnimationIterationBehavior::Count);
                    animation.IterationCount(1);
                }

                visual.Properties().InsertVector3(L"Translation", wfn::float3{ 0.0f, 0.0f, 0.0f });
                entry.hoverAnimatedVisuals.push_back(visual);
                visual.StartAnimation(L"Translation", animation);
            }
        }
        catch (...)
        {
            ResetHoverEntry(entry);
        }
    }

    void TaskbarIconAnimationRegistry::OnPointerExited(InstanceHandle handle) noexcept
    {
        if (m_effect != kEffectIdleBreathing || m_restoring)
            return;

        const auto it = m_buttons.find(handle);
        if (it == m_buttons.end())
            return;

        ButtonEntry& entry = it->second;
        if (entry.hoverAnimatedVisuals.empty())
            return;

        const auto elapsed = std::chrono::steady_clock::now() - entry.animationStart;
        const auto elapsedMs = std::chrono::duration_cast<std::chrono::milliseconds>(elapsed).count();
        const float phase = static_cast<float>(elapsedMs % kBreathingDuration.count())
            / static_cast<float>(kBreathingDuration.count());
        const auto easeInOut = [](float x) noexcept
        {
            float low = 0.0f;
            float high = 1.0f;
            float t = x;
            for (int i = 0; i < 8; ++i)
            {
                t = (low + high) * 0.5f;
                const float inv = 1.0f - t;
                const float bezierX = 3.0f * inv * inv * t * 0.42f
                    + 3.0f * inv * t * t * 0.58f + t * t * t;
                if (bezierX < x)
                    low = t;
                else
                    high = t;
            }
            const float inv = 1.0f - t;
            return 3.0f * inv * t * t + t * t * t;
        };

        float currentY = 0.0f;
        if (phase < 0.25f)
            currentY = -kBreathingHeightDip * easeInOut(phase / 0.25f);
        else if (phase < 0.50f)
            currentY = -kBreathingHeightDip
                * (1.0f - easeInOut((phase - 0.25f) / 0.25f));
        else if (phase < 0.75f)
            currentY = 0.5f * easeInOut((phase - 0.50f) / 0.25f);
        else
            currentY = 0.5f * (1.0f - easeInOut((phase - 0.75f) / 0.25f));

        entry.animationStart = {};
        for (auto& visual : entry.hoverAnimatedVisuals)
        {
            try
            {
                visual.StopAnimation(L"Translation");
                visual.Properties().InsertVector3(L"Translation", wfn::float3{ 0.0f, currentY, 0.0f });
                const auto compositor = visual.Compositor();
                auto settle = compositor.CreateVector3KeyFrameAnimation();
                settle.InsertKeyFrame(0.0f, wfn::float3{ 0.0f, currentY, 0.0f });
                settle.InsertKeyFrame(
                    1.0f,
                    wfn::float3{ 0.0f, 0.0f, 0.0f },
                    compositor.CreateCubicBezierEasingFunction(
                        wfn::float2{ 0.42f, 0.0f }, wfn::float2{ 0.58f, 1.0f }));
                settle.Duration(std::chrono::duration_cast<wf::TimeSpan>(std::chrono::milliseconds{ 140 }));
                visual.StartAnimation(L"Translation", settle);
            }
            catch (...)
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
        }
    }
}
