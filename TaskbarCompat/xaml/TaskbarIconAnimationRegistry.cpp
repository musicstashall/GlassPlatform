#include "TaskbarPch.h"
#include "xaml/TaskbarIconAnimationRegistry.hpp"

#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.UI.Input.h>
#include <winrt/Windows.UI.Xaml.Controls.h>
#include <winrt/Windows.UI.Xaml.Input.h>

#include <DebugLog.h>
#include <InjectProcessMap.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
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
        constexpr DWORD kEffectPointerMagnification = 3;
        constexpr auto kBounceDuration = std::chrono::milliseconds{ 420 };
        constexpr auto kBreathingDuration = std::chrono::milliseconds{ 1100 };
        constexpr auto kAttentionPulseDuration = std::chrono::milliseconds{ 900 };
        constexpr auto kLaunchBounceDuration = std::chrono::milliseconds{ 520 };
        constexpr auto kLaunchBounceStartupGrace = std::chrono::seconds{ 3 };
        constexpr auto kLaunchBounceRepeatCooldown = std::chrono::milliseconds{ 700 };
        constexpr float kBounceHeightDip = 5.0f;
        constexpr float kBreathingHeightDip = 2.0f;
        constexpr float kMagnificationPeakScale = 1.40f;
        constexpr float kMagnificationNeighborPeakScale = 1.18f;
        constexpr float kMagnificationRadiusWidths = 2.2f;

        // Состояние подсистемы анимации иконок для InjectProcessMap:
        // 0 = выключена/остановлена, 1 = стартует (включена, кнопок ещё нет),
        // 2 = работает (эффекты прикреплены к живым кнопкам).
        std::atomic<DWORD> g_iconEffectsDiagState{ 0 };

        void ApplyIconEffectsDiagState(DWORD state) noexcept
        {
            const DWORD previous = g_iconEffectsDiagState.exchange(state, std::memory_order_acq_rel);
            if (previous == state)
                return;

            const DWORD pid = GetCurrentProcessId();
            (void)Shared::InjectProcessMap::TrySetDiagFlag(
                pid,
                Shared::InjectProcessMap::DiagTaskbarIconEffects,
                state == 2);
            (void)Shared::InjectProcessMap::TrySetDiagLifecycle(
                pid,
                Shared::InjectProcessMap::DiagLifecycleTaskbarIconEffects,
                state == 1);
        }

        [[nodiscard]] wuxc::Panel FindButtonRootPanel(wux::FrameworkElement const& button) noexcept
        {
            try
            {
                // RegisterButton already stores the discovered content panel as its event root.
                // Treat that panel as the root instead of searching only through single-child nodes.
                if (auto panel = button.try_as<wuxc::Panel>(); panel && panel.Background())
                    return panel;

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

        // Pointer magnification scales only the icon image (the `Icon` child of
        // the button's IconPanel) so the hover highlight square (BackgroundElement)
        // keeps its natural size. Child names are re-resolved on every update
        // because the button template can be reapplied at any time.
        [[nodiscard]] std::vector<wux::UIElement> FindMagnificationTargets(wuxc::Panel const& panel) noexcept
        {
            try
            {
                // 1) The named icon image anywhere in the panel subtree.
                std::vector<wux::UIElement> icons;
                std::vector<std::pair<wux::DependencyObject, int>> pending{ { panel, 0 } };
                while (!pending.empty())
                {
                    const auto [node, depth] = pending.back();
                    pending.pop_back();
                    const int count = wuxm::VisualTreeHelper::GetChildrenCount(node);
                    for (int i = 0; i < count; ++i)
                    {
                        const auto child = wuxm::VisualTreeHelper::GetChild(node, i);
                        if (const auto fe = child.try_as<wux::FrameworkElement>())
                        {
                            if (fe.Name() == L"Icon")
                            {
                                if (const auto icon = child.try_as<wux::UIElement>())
                                    icons.push_back(icon);
                                continue;
                            }
                        }
                        if (depth < 8)
                            pending.emplace_back(child, depth + 1);
                    }
                }
                if (!icons.empty())
                    return icons;

                // 2) No named icon (unknown template): scale every child except
                // the highlight shapes so the hover square stays unscaled.
                std::vector<wux::UIElement> targets;
                const int childCount = wuxm::VisualTreeHelper::GetChildrenCount(panel);
                for (int i = 0; i < childCount; ++i)
                {
                    const auto child = wuxm::VisualTreeHelper::GetChild(panel, i).try_as<wux::UIElement>();
                    if (!child)
                        continue;
                    if (const auto fe = child.try_as<wux::FrameworkElement>())
                    {
                        const auto name = fe.Name();
                        if (name == L"BackgroundElement" || name == L"BackgroundBorder")
                            continue;
                    }
                    targets.push_back(child);
                }
                if (!targets.empty())
                    return targets;

                // 3) Everything is a highlight: keep the effect alive by scaling
                // all children as a last resort.
                for (int i = 0; i < childCount; ++i)
                {
                    if (const auto child = wuxm::VisualTreeHelper::GetChild(panel, i).try_as<wux::UIElement>())
                        targets.push_back(child);
                }
                return targets;
            }
            catch (...)
            {
                return {};
            }
        }
    }

    TaskbarIconAnimationRegistry::TaskbarIconAnimationRegistry(Registry::Settings settings) noexcept
        : m_effect(settings.iconAnimationEffect)
        , m_attentionPulseEnabled(settings.iconAttentionPulseEnabled)
        , m_launchBounceEnabled(settings.iconLaunchBounceEnabled)
        , m_startedAt(std::chrono::steady_clock::now())
    {
        EvaluateDiagState();
    }

    TaskbarIconAnimationRegistry::~TaskbarIconAnimationRegistry()
    {
        RestoreAll();
    }

    DWORD TaskbarIconAnimationRegistry::GetDiagState() noexcept
    {
        return g_iconEffectsDiagState.load(std::memory_order_acquire);
    }

    void TaskbarIconAnimationRegistry::EvaluateDiagState() noexcept
    {
        const bool enabled = m_effect != kEffectNone
            || m_attentionPulseEnabled
            || m_launchBounceEnabled;
        ApplyIconEffectsDiagState(!enabled ? 0u : (m_buttons.empty() ? 1u : 2u));
    }

    bool TaskbarIconAnimationRegistry::RegisterButton(
        InstanceHandle handle,
        wux::FrameworkElement const& button) noexcept
    {
        if (handle == 0 || !button || m_restoring)
            return false;

        try
        {
            // TaskListButton is a custom Taskbar.View control with fragile FrameworkElement
            // accessors on some Windows builds. Keep event subscriptions on its XAML content panel.
            const auto eventRoot = FindButtonRootPanel(button);
            if (!eventRoot)
            {
                // The Add mutation can arrive before the button template is applied, so the
                // content panel does not exist yet. Drop any stale subscription and report
                // deferral: the watcher re-registers on subsequent visual-tree Adds, when
                // the template children have appeared.
                Unregister(handle);
                return false;
            }

            Unregister(handle);
            ButtonEntry entry{};
            entry.button = eventRoot;
            const auto [it, inserted] = m_buttons.emplace(handle, std::move(entry));
            if (!inserted)
                return true;

            try
            {
                ButtonEntry& registered = it->second;
                registered.pointerEnteredToken = eventRoot.PointerEntered(
                    [this, handle](auto&&, auto&& args)
                    {
                        OnPointerEntered(handle, args);
                    });
                registered.pointerExitedToken = eventRoot.PointerExited(
                    [this, handle](auto&&, auto&&)
                    {
                        OnPointerExited(handle);
                    });
                registered.pointerMovedToken = eventRoot.PointerMoved(
                    [this, handle](auto&&, auto&& args)
                    {
                        OnPointerMoved(handle, args);
                    });
                registered.loadedToken = eventRoot.Loaded(
                    [this, handle](auto&&, auto&&)
                    {
                        OnButtonLoaded(handle);
                    });
                registered.unloadedToken = eventRoot.Unloaded(
                    [this, handle](auto&&, auto&&)
                    {
                        OnButtonUnloaded(handle);
                    });
                registered.tappedToken = eventRoot.Tapped(
                    [this, handle](auto&&, auto&& args)
                    {
                        OnButtonTapped(handle, args);
                    });
                DebugLog(
                    DBG_NORMAL,
                    L"[TaskbarCompat][IconEffect] registered content panel for task button handle=%llu",
                    static_cast<unsigned long long>(handle));
                if (eventRoot.IsLoaded())
                    OnButtonLoaded(handle);
            }
            catch (...)
            {
                Unregister(handle);
                return false;
            }
            EvaluateDiagState();
            return true;
        }
        catch (...)
        {
            return false;
        }
    }

    void TaskbarIconAnimationRegistry::Unregister(InstanceHandle handle) noexcept
    {
        if (m_magnificationSource == handle)
            ResetMagnification();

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
                it->second.button.PointerMoved(it->second.pointerMovedToken);
                it->second.button.Loaded(it->second.loadedToken);
                it->second.button.Unloaded(it->second.unloadedToken);
                it->second.button.Tapped(it->second.tappedToken);
            }
        }
        catch (...)
        {
        }
        m_buttons.erase(it);
        EvaluateDiagState();
    }

    void TaskbarIconAnimationRegistry::OnButtonLoaded(InstanceHandle handle) noexcept
    {
        if (m_restoring)
            return;
        const auto it = m_buttons.find(handle);
        if (it == m_buttons.end())
            return;

        ButtonEntry& entry = it->second;
        AttachAttentionStateHooks(handle, entry);
        if (!entry.initialLoadSeen)
        {
            entry.initialLoadSeen = true;
            if (m_launchBounceEnabled
                && std::chrono::steady_clock::now() - m_startedAt >= kLaunchBounceStartupGrace)
            {
                StartLaunchBounce(entry);
            }
        }
    }

    void TaskbarIconAnimationRegistry::OnButtonUnloaded(InstanceHandle handle) noexcept
    {
        const auto it = m_buttons.find(handle);
        if (it == m_buttons.end())
            return;

        DetachAttentionStateHooks(it->second);
        it->second.attentionActive = false;
        if (m_magnificationSource == handle)
            ResetMagnification();
        ResetEntry(it->second);
    }

    void TaskbarIconAnimationRegistry::OnButtonTapped(
        InstanceHandle handle,
        wux::Input::PointerRoutedEventArgs const& args) noexcept
    {
        if (m_restoring)
            return;
        const auto it = m_buttons.find(handle);
        if (it == m_buttons.end())
            return;

        // Tapped guarantees the pointer is over this button: refresh the
        // magnification source/position and re-assert the current scales so a
        // launch bounce composes with the enlarged state instead of whatever a
        // transient activation-time reset left behind.
        if (m_effect == kEffectPointerMagnification)
        {
            try
            {
                m_magnificationSource = handle;
                m_magnificationPointerPosition =
                    args.GetCurrentPoint(it->second.button).Position();
                UpdateMagnification();
            }
            catch (...)
            {
            }
        }

        if (!m_launchBounceEnabled)
            return;
        StartLaunchBounce(it->second);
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
        const bool newLaunchBounceEnabled = settings.iconLaunchBounceEnabled;
        const bool hoverEffectChanged = m_effect != newEffect;
        const bool attentionPulseChanged = m_attentionPulseEnabled != newAttentionPulseEnabled;
        const bool launchBounceChanged = m_launchBounceEnabled != newLaunchBounceEnabled;
        const bool magnificationChanged = (m_effect == kEffectPointerMagnification)
            != (newEffect == kEffectPointerMagnification);
        if (!hoverEffectChanged && !attentionPulseChanged && !launchBounceChanged)
            return;

        m_effect = newEffect;
        m_attentionPulseEnabled = newAttentionPulseEnabled;
        m_launchBounceEnabled = newLaunchBounceEnabled;
        if (magnificationChanged)
        {
            if (m_effect == kEffectPointerMagnification)
                UpdateMagnification();
            else
                ResetMagnification();
        }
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
            if (launchBounceChanged && !m_launchBounceEnabled)
                ResetLaunchEntry(entry);
        }
        EvaluateDiagState();
    }

    void TaskbarIconAnimationRegistry::RestoreAll() noexcept
    {
        if (m_restoring)
            return;
        m_restoring = true;
        m_effect = kEffectNone;
        m_attentionPulseEnabled = false;
        m_launchBounceEnabled = false;
        ResetMagnification();
        while (!m_buttons.empty())
            Unregister(m_buttons.begin()->first);
        m_restoring = false;
        EvaluateDiagState();
    }

    void TaskbarIconAnimationRegistry::ResetLaunchEntry(ButtonEntry& entry) noexcept
    {
        try
        {
            if (entry.launchAnimatedVisual)
            {
                entry.launchAnimatedVisual.StopAnimation(L"Translation");
                entry.launchAnimatedVisual.Properties().InsertVector3(
                    L"Translation", wfn::float3{ 0.0f, 0.0f, 0.0f });
            }
        }
        catch (...)
        {
        }
        entry.launchAnimatedVisual = nullptr;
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
        ResetLaunchEntry(entry);
        ResetHoverEntry(entry);
        ResetAttentionEntry(entry);
        for (const auto& visual : entry.magnificationAnimatedVisuals)
        {
            try
            {
                visual.Scale(wfn::float3{ 1.0f, 1.0f, 1.0f });
                visual.CenterPoint(wfn::float3{ 0.0f, 0.0f, 0.0f });
            }
            catch (...)
            {
            }
        }
        entry.magnificationAnimatedVisuals.clear();
    }

    void TaskbarIconAnimationRegistry::StartLaunchBounce(ButtonEntry& entry) noexcept
    {
        if (m_restoring || !m_launchBounceEnabled || !entry.button)
            return;

        const auto now = std::chrono::steady_clock::now();
        if (entry.lastLaunchBounce != std::chrono::steady_clock::time_point{}
            && now - entry.lastLaunchBounce < kLaunchBounceRepeatCooldown)
        {
            return;
        }

        ResetLaunchEntry(entry);
        try
        {
            wuxh::ElementCompositionPreview::SetIsTranslationEnabled(entry.button, true);
            const auto visual = wuxh::ElementCompositionPreview::GetElementVisual(entry.button);
            const auto compositor = visual.Compositor();
            auto animation = compositor.CreateVector3KeyFrameAnimation();
            animation.InsertKeyFrame(0.00f, wfn::float3{ 0.0f, 0.0f, 0.0f });
            animation.InsertKeyFrame(0.24f, wfn::float3{ 0.0f, -kBounceHeightDip, 0.0f });
            animation.InsertKeyFrame(0.45f, wfn::float3{ 0.0f, 2.0f, 0.0f });
            animation.InsertKeyFrame(0.64f, wfn::float3{ 0.0f, -1.0f, 0.0f });
            animation.InsertKeyFrame(0.82f, wfn::float3{ 0.0f, 0.5f, 0.0f });
            animation.InsertKeyFrame(1.00f, wfn::float3{ 0.0f, 0.0f, 0.0f });
            animation.Duration(std::chrono::duration_cast<wf::TimeSpan>(kLaunchBounceDuration));
            animation.IterationBehavior(wuc::AnimationIterationBehavior::Count);
            animation.IterationCount(1);

            visual.Properties().InsertVector3(L"Translation", wfn::float3{ 0.0f, 0.0f, 0.0f });
            entry.launchAnimatedVisual = visual;
            entry.lastLaunchBounce = now;
            visual.StartAnimation(L"Translation", animation);

            // Activation-time churn (SetIsTranslationEnabled or tree updates
            // around the tap) can rebuild descendant visuals and drop their
            // composition Scale: re-assert pointer magnification so the bounce
            // keeps the icon's current enlarged state.
            UpdateMagnification();
        }
        catch (...)
        {
            ResetLaunchEntry(entry);
        }
    }

    void TaskbarIconAnimationRegistry::StartAttentionPulse(ButtonEntry& entry) noexcept
    {
        if (m_restoring || !m_attentionPulseEnabled || !entry.button)
            return;

        ResetAttentionEntry(entry);
        try
        {
            // Pulse the content-panel root visual so the Scale channel stays independent
            // from pointer magnification, which drives descendant icon visuals.
            const auto visual = wuxh::ElementCompositionPreview::GetElementVisual(entry.button);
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
        catch (...)
        {
            ResetAttentionEntry(entry);
        }
    }

    void TaskbarIconAnimationRegistry::OnPointerMoved(
        InstanceHandle handle,
        wux::Input::PointerRoutedEventArgs const& args) noexcept
    {
        if (m_effect != kEffectPointerMagnification || m_restoring)
            return;

        const auto it = m_buttons.find(handle);
        if (it == m_buttons.end() || !it->second.button)
            return;

        try
        {
            m_magnificationSource = handle;
            m_magnificationPointerPosition = args.GetCurrentPoint(it->second.button).Position();
            UpdateMagnification();
        }
        catch (...)
        {
        }
    }

    void TaskbarIconAnimationRegistry::UpdateMagnification() noexcept
    {
        if (m_effect != kEffectPointerMagnification || m_restoring || m_magnificationSource == 0)
            return;

        const auto sourceIt = m_buttons.find(m_magnificationSource);
        if (sourceIt == m_buttons.end() || !sourceIt->second.button)
        {
            ResetMagnification();
            return;
        }

        const auto source = sourceIt->second.button;
        const auto sourceVisual = wuxh::ElementCompositionPreview::GetElementVisual(source);
        const float radius = sourceVisual.Size().x * kMagnificationRadiusWidths;
        if (radius <= 0.0f)
        {
            ResetMagnification();
            return;
        }

        for (auto& [_, entry] : m_buttons)
        {
            for (const auto& visual : entry.magnificationAnimatedVisuals)
            {
                try
                {
                    visual.Scale(wfn::float3{ 1.0f, 1.0f, 1.0f });
                }
                catch (...)
                {
                }
            }
            entry.magnificationAnimatedVisuals.clear();
        }

        for (auto& [handle, entry] : m_buttons)
        {
            if (!entry.button)
                continue;

            try
            {
                const auto panel = FindButtonRootPanel(entry.button);
                if (!panel)
                    continue;

                for (const auto& child : FindMagnificationTargets(panel))
                {
                    const auto visual = wuxh::ElementCompositionPreview::GetElementVisual(child);
                    const auto size = visual.Size();
                    if (size.x <= 0.0f || size.y <= 0.0f)
                        continue;

                    visual.CenterPoint(wfn::float3{ size.x * 0.5f, size.y * 0.5f, 0.0f });
                    const auto localCenter = child.TransformToVisual(source).TransformPoint(
                        wf::Point{ size.x * 0.5f, size.y * 0.5f });
                    const float dx = localCenter.X - m_magnificationPointerPosition.X;
                    const float dy = localCenter.Y - m_magnificationPointerPosition.Y;
                    const float distance = std::hypot(dx, dy);

                    const float influence = std::clamp(1.0f - distance / radius, 0.0f, 1.0f);
                    if (influence <= 0.0f)
                        continue;

                    // The icon directly under the pointer gets the dominant scale. Nearby
                    // buttons receive only a restrained falloff, keeping the dock readable.
                    const float peakScale = handle == m_magnificationSource
                        ? kMagnificationPeakScale
                        : kMagnificationNeighborPeakScale;
                    const float scale = 1.0f + (peakScale - 1.0f) * influence;
                    visual.Scale(wfn::float3{ scale, scale, 1.0f });
                    entry.magnificationAnimatedVisuals.push_back(visual);
                }
            }
            catch (...)
            {
                for (const auto& visual : entry.magnificationAnimatedVisuals)
                {
                    try
                    {
                        visual.Scale(wfn::float3{ 1.0f, 1.0f, 1.0f });
                    }
                    catch (...)
                    {
                    }
                }
                entry.magnificationAnimatedVisuals.clear();
            }
        }
    }

    void TaskbarIconAnimationRegistry::ResetMagnification() noexcept
    {
        m_magnificationSource = 0;
        for (auto& [_, entry] : m_buttons)
        {
            try
            {
                for (const auto& visual : entry.magnificationAnimatedVisuals)
                {
                    visual.Scale(wfn::float3{ 1.0f, 1.0f, 1.0f });
                    visual.CenterPoint(wfn::float3{ 0.0f, 0.0f, 0.0f });
                }
                entry.magnificationAnimatedVisuals.clear();
            }
            catch (...)
            {
                entry.magnificationAnimatedVisuals.clear();
            }
        }
    }

    void TaskbarIconAnimationRegistry::OnPointerEntered(
        InstanceHandle handle,
        wux::Input::PointerRoutedEventArgs const& args) noexcept
    {
        if (m_restoring)
            return;

        const auto it = m_buttons.find(handle);
        if (it == m_buttons.end())
            return;

        DebugLog(
            DBG_NORMAL,
            L"[TaskbarCompat][IconEffect] pointer entered handle=%llu effect=%u",
            static_cast<unsigned long long>(handle),
            m_effect);
        OnPointerMoved(handle, args);
        if (m_effect != kEffectBounceOnHover && m_effect != kEffectIdleBreathing)
            return;

        ButtonEntry& entry = it->second;
        ResetHoverEntry(entry);
        const auto panel = FindButtonRootPanel(entry.button);
        if (!panel)
        {
            DebugLog(
                DBG_WARNING,
                L"[TaskbarCompat][IconEffect] no content panel for hover handle=%llu",
                static_cast<unsigned long long>(handle));
            return;
        }

        try
        {
            const int childCount = wuxm::VisualTreeHelper::GetChildrenCount(panel);
            DebugLog(
                DBG_NORMAL,
                L"[TaskbarCompat][IconEffect] start hover animation handle=%llu children=%d effect=%u",
                static_cast<unsigned long long>(handle),
                childCount,
                m_effect);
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
        if (m_restoring)
            return;
        if (m_magnificationSource == handle)
            ResetMagnification();
        if (m_effect != kEffectIdleBreathing)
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
