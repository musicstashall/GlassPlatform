#include "WndPch.h"
#include "ComboLBoxSubclass.h"
#include <DropDownEventProvider.h>
#include <DropDownContext.h>
#include <Subsystems/Settings.h>
#include <dwmapi.h>
#include <ColorUtils.h>
#include <wil.h>
#include <WndCompat.h>
#include <GlassControlKind.h>
#include <MenuUtils.h>
#include <Tracker/WinEventHandler.h>
#include <Helpers/ThemeHelper.h>
#include <Helpers/SystemHelper.h>
#include <Helpers/SwcaBackdrop.h>

#include <vector>
#include <algorithm>
#include <atomic>
#include <windowsx.h>
#include <Tracker/WindowClassUtils.h>

namespace
{
    // Отдельная SEH-обёртка: в ComboLBoxSubclassProc есть C++ объекты (C2712).
    LRESULT SafeDefSubclassProcNc(HWND hWnd, UINT uMsg, WPARAM wParam, LPARAM lParam) noexcept
    {
        __try
        {
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return 0;
        }
    }

    [[nodiscard]] WndCompat::Menu::BorderContext ToMenuBorder(
        const GlassCore::Settings::BorderContext& border) noexcept
    {
        WndCompat::Menu::BorderContext out{};
        out.colorUseNone     = border.colorUseNone;
        out.colorUseDefault  = border.colorUseDefault;
        out.color            = border.color;
        out.cornerType       = border.cornerType;
        return out;
    }

    [[nodiscard]] bool IsFlyoutBorderDeferredForDropDown(
        HWND hWnd,
        const WndCompat::DropDown::DropDownEventProvider* provider) noexcept
    {
        return provider && provider->IsFlyoutBorderDeferred
            && provider->IsFlyoutBorderDeferred(hWnd);
    }

    [[nodiscard]] bool QueryDropDownBorderSnapshot(
        const WndCompat::DropDown::DropDownEventProvider* provider,
        GlassCore::Settings::BorderContext& border,
        bool& darkMode) noexcept
    {
        WndCompat::DropDownContext ctx{};
        if (provider && provider->QueryDropDownContext && provider->QueryDropDownContext(&ctx))
        {
            border = ctx.border;
            darkMode = ctx.useDarkMode;
            return true;
        }
        return false;
    }

    [[nodiscard]] bool IsEmbeddedComboLBox(HWND hWnd) noexcept
    {
        if (!hWnd || (GetWindowLongW(hWnd, GWL_STYLE) & WS_CHILD) == 0)
            return false;
        // On Windows, CBS_DROPDOWN / CBS_DROPDOWNLIST ComboLBox can keep WS_CHILD set
        // after being reparented to the desktop (GA_ROOT == hWnd). Only a ComboLBox
        // still parented inside a window (e.g. CBS_SIMPLE) is genuinely embedded.
        const HWND gaParent = GetAncestor(hWnd, GA_PARENT);
        const HWND gaRoot = GetAncestor(hWnd, GA_ROOT);
        return gaParent && gaParent != GetDesktopWindow() && gaRoot && gaRoot != hWnd;
    }

    [[nodiscard]] bool HasVisibleVerticalScrollBar(HWND hWnd) noexcept
    {
        SCROLLBARINFO sbi{};
        sbi.cbSize = sizeof(sbi);
        return hWnd && ::GetScrollBarInfo(hWnd, OBJID_VSCROLL, &sbi)
            && (sbi.rgstate[0] & STATE_SYSTEM_INVISIBLE) == 0;
    }

    void PaintComboLBoxNcBlackFill(HDC hdc, HWND hWnd, const RECT& paintRect) noexcept
    {
        const int savedDC = SaveDC(hdc);
        RECT windowScreen{};
        RECT clientInWindow{};
        if (hWnd && GetWindowRect(hWnd, &windowScreen) && GetClientRect(hWnd, &clientInWindow))
        {
            MapWindowPoints(hWnd, HWND_DESKTOP, reinterpret_cast<LPPOINT>(&clientInWindow), 2);
            OffsetRect(&clientInWindow, -windowScreen.left, -windowScreen.top);
            if (clientInWindow.left > clientInWindow.right)
                std::swap(clientInWindow.left, clientInWindow.right);
            if (clientInWindow.top > clientInWindow.bottom)
                std::swap(clientInWindow.top, clientInWindow.bottom);
            ExcludeClipRect(hdc,
                clientInWindow.left,
                clientInWindow.top,
                clientInWindow.right,
                clientInWindow.bottom);

            SCROLLBARINFO sbi{};
            sbi.cbSize = sizeof(sbi);
            if (::GetScrollBarInfo(hWnd, OBJID_VSCROLL, &sbi)
                && (sbi.rgstate[0] & STATE_SYSTEM_INVISIBLE) == 0)
            {
                RECT sbRect = sbi.rcScrollBar;
                OffsetRect(&sbRect, -windowScreen.left, -windowScreen.top);
                if (sbRect.left > sbRect.right)
                    std::swap(sbRect.left, sbRect.right);
                if (sbRect.top > sbRect.bottom)
                    std::swap(sbRect.top, sbRect.bottom);
                ExcludeClipRect(hdc, sbRect.left, sbRect.top, sbRect.right, sbRect.bottom);
            }
        }
        else
        {
            constexpr MARGINS mr{ 1, 1, 1, 1 };
            ExcludeClipRect(hdc,
                paintRect.left + mr.cxLeftWidth,
                paintRect.top + mr.cyTopHeight,
                paintRect.right - mr.cxRightWidth,
                paintRect.bottom - mr.cyBottomHeight);
        }
        PatBlt(hdc, paintRect.left, paintRect.top,
            paintRect.right - paintRect.left,
            paintRect.bottom - paintRect.top,
            BLACKNESS);
        RestoreDC(hdc, savedDC);
    }

    void PaintComboLBoxNcRingOnDc(
        HDC hdc,
        HWND hWnd,
        HRGN clipRgn,
        bool forThumbnailCapture,
        const GlassCore::Settings::BorderContext& border,
        bool darkMode) noexcept
    {
        if (!hdc || !hWnd)
            return;

        if (clipRgn)
            SelectClipRgn(hdc, clipRgn);

        RECT paintRect{};
        GetWindowRect(hWnd, &paintRect);
        OffsetRect(&paintRect, -paintRect.left, -paintRect.top);

        PaintComboLBoxNcBlackFill(hdc, hWnd, paintRect);

        HWND hwndForOutline = nullptr;
        if (border.cornerType == DWMWCP_DONOTROUND && !forThumbnailCapture)
            hwndForOutline = hWnd;

        (void)Shared::MenuUtils::PaintFlyoutDefaultBorderOutline(
            hdc, hwndForOutline, paintRect, ToMenuBorder(border), darkMode);
    }

    [[nodiscard]] bool PaintComboLBoxBorderRingOverlay(
        HDC hdc,
        HWND hWnd,
        HRGN clipRgn,
        const GlassCore::Settings::BorderContext& border,
        bool darkMode) noexcept
    {
        if (!hdc || !hWnd)
            return false;

        if (clipRgn)
            SelectClipRgn(hdc, clipRgn);

        const int savedDC = SaveDC(hdc);

        RECT paintRect{};
        GetWindowRect(hWnd, &paintRect);
        OffsetRect(&paintRect, -paintRect.left, -paintRect.top);

        RECT clientInWindow{};
        GetClientRect(hWnd, &clientInWindow);
        MapWindowPoints(hWnd, HWND_DESKTOP, reinterpret_cast<LPPOINT>(&clientInWindow), 2);
        RECT windowScreen{};
        GetWindowRect(hWnd, &windowScreen);
        OffsetRect(&clientInWindow, -windowScreen.left, -windowScreen.top);
        ExcludeClipRect(hdc,
            clientInWindow.left,
            clientInWindow.top,
            clientInWindow.right,
            clientInWindow.bottom);

        SCROLLBARINFO sbi{};
        sbi.cbSize = sizeof(sbi);
        if (::GetScrollBarInfo(hWnd, OBJID_VSCROLL, &sbi)
            && (sbi.rgstate[0] & STATE_SYSTEM_INVISIBLE) == 0)
        {
            RECT sbRect = sbi.rcScrollBar;
            OffsetRect(&sbRect, -windowScreen.left, -windowScreen.top);
            ExcludeClipRect(hdc, sbRect.left, sbRect.top, sbRect.right, sbRect.bottom);
        }

        if (border.colorUseNone)
        {
            PatBlt(hdc, paintRect.left, paintRect.top,
                paintRect.right - paintRect.left,
                paintRect.bottom - paintRect.top,
                BLACKNESS);

            RestoreDC(hdc, savedDC);

            DebugLog(DBG_IMPORTANT,
                L"[WndCompat][ComboLBox] ComboLBoxBorderRingOverlay defer=1 noBorder=1 blackNc=1");
            return true;
        }

        bool painted = Shared::MenuUtils::PaintFlyoutDefaultBorderOutline(
            hdc,
            hWnd,
            paintRect,
            ToMenuBorder(border),
            darkMode);

        RestoreDC(hdc, savedDC);

        DebugLog(DBG_IMPORTANT,
            L"[WndCompat][ComboLBox] ComboLBoxBorderRingOverlay defer=1 painted=%d cornerType=%d",
            painted ? 1 : 0,
            static_cast<int>(border.cornerType));

        return painted;
    }

    LRESULT CALLBACK ComboLBoxSubclassProc(
        HWND hWnd, UINT uMsg, WPARAM wParam, LPARAM lParam,
        UINT_PTR /*uIdSubclass*/, DWORD_PTR /*dwRefData*/)
    {
        // Отложенная перерисовка клиента после uncloak (см. ScrollbarRendering.md §14):
        // сообщение ставится из DropDownHooks (SyncComboLBoxClientPaint) после того, как
        // шторка ушла с экрана — DWM обычно успевает отдать её compositor’у только к моменту
        // вычитки очереди сообщений, поэтому синхронный RedrawWindow внутри paint-сессии
        // может не дать WM_PAINT. Здесь — обычный асинхронный поток: принудительно красим.
        if (uMsg == WndCompat::WM_GLASS_FLYOUT_CLIENT_REFRESH)
        {
            // Win10 (<22000): OnComboLBoxShow срабатывает внутри WM_SHOWWINDOW до выставления
            // WS_VISIBLE (и в non-anim ветке OnFlyoutAnimationFinished не вызывается).
            // К моменту асинхронного WM_GLASS_FLYOUT_CLIENT_REFRESH окно уже видимо —
            // повторяем SWCA-backdrop в non-anim ветке (wParam == 0) через ACCENT_DISABLED → desired.
            if (wParam == 0 && !IsEmbeddedComboLBox(hWnd)
                && Shared::SystemHelper::g_buildNumber < 22000 && ::IsWindowVisible(hWnd))
            {
                auto* provider = WndCompat::DropDown::GetDropDownEventProvider();
                WndCompat::DropDownContext ctx{};
                if (!IsFlyoutBorderDeferredForDropDown(hWnd, provider)
                    && provider && provider->QueryDropDownContext
                    && provider->QueryDropDownContext(&ctx)
                    && ctx.backdropEffect.effectType != 0)
                {
                    const DWORD argb = ctx.backdropEffect.gradientColor;
                    const DWORD abgr =
                        (argb & 0xFF00FF00u)
                        | ((argb & 0x00FF0000u) >> 16)
                        | ((argb & 0x000000FFu) << 16);
                    Shared::SwcaBackdrop::SetWindowBackdrop(
                        hWnd,
                        FALSE,
                        0,
                        0, // ACCENT_DISABLED
                        /*skipNcRendering=*/true,
                        /*flyoutBackdrop=*/true);
                    (void)::DwmFlush();
                    Shared::SwcaBackdrop::SetWindowBackdrop(
                        hWnd,
                        ctx.backdropEffect.enableDropShadow ? TRUE : FALSE,
                        abgr,
                        static_cast<int>(ctx.backdropEffect.effectType),
                        /*skipNcRendering=*/true,
                        /*flyoutBackdrop=*/true);
                    (void)::DwmFlush();
                }
            }

            // Диагностика регрессии (Round-5): RedrawWindow должен дойти до WM_PAINT / WM_ERASEBKGND.
            const BOOL ok = ::RedrawWindow(hWnd, nullptr, nullptr,
                RDW_INVALIDATE | RDW_ERASE | RDW_UPDATENOW | RDW_ALLCHILDREN | RDW_INTERNALPAINT);
            RECT ur{};
            const BOOL gotUpdate = ::GetUpdateRect(hWnd, &ur, FALSE);
            const BOOL visible = ::IsWindowVisible(hWnd);
            DebugLog(DBG_IMPORTANT,
                L"[WndCompat][ComboLBox] WM_GLASS_FLYOUT_CLIENT_REFRESH: repaint hwnd=0x%p ok=%d updateRect=%d vis=%d",
                hWnd, ok ? 1 : 0, gotUpdate ? 1 : 0, visible ? 1 : 0);
            return 0;
        }

        // Снятие субкласса по запросу из чужого потока (ComboLBox_DetachAll → SendMessageTimeout).
        // Обрабатываем до шлюза IsShuttingDown — это и есть цель shutdown-пути.
        // RemoveWindowSubclass здесь безопасен: мы в потоке-владельце ComboLBox-окна.
        if (uMsg == WndCompat::WM_GLASS_DETACH_COMBOLVOX)
        {
            RemoveWindowSubclass(hWnd, ComboLBoxSubclassProc, 1);
            DebugLog(L"[WndCompat][ComboLBox] WM_GLASS_DETACH_COMBOLVOX: субкласс снят hwnd=0x%p", hWnd);
            WndCompat::WinEventHook_SignalDetachComplete();
            return 0;
        }

        if (WndCompat::IsShuttingDown())
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);

        switch (uMsg)
        {
        case WM_SHOWWINDOW:
        {
            if (IsEmbeddedComboLBox(hWnd))
            {
                DebugLog(
                    L"[WndCompat][ComboLBox] ComboLBox: WM_SHOWWINDOW skipped embedded hwnd=0x%p show=%d style=0x%08X gaParent=0x%p gaRoot=0x%p",
                    hWnd,
                    wParam ? 1 : 0,
                    static_cast<unsigned>(GetWindowLongW(hWnd, GWL_STYLE)),
                    GetAncestor(hWnd, GA_PARENT),
                    GetAncestor(hWnd, GA_ROOT));
                return DefSubclassProc(hWnd, uMsg, wParam, lParam);
            }

            if (!wParam)
            {
                // ComboLBox скрывается — снимаем DWM-эффекты (backdrop, corners, border).
                // В отличие от меню, ComboLBox НЕ уничтожается при скрытии и живёт дальше.
                // При повторном показе OnComboLBoxShow восстановит эффекты.
                DebugLog(L"[WndCompat][ComboLBox] ComboLBox: WM_SHOWWINDOW (hide) hwnd=0x%p", hWnd);
                auto* p = WndCompat::DropDown::GetDropDownEventProvider();
                if (p && p->OnComboLBoxDetach)
                    p->OnComboLBoxDetach(hWnd);
                return DefSubclassProc(hWnd, uMsg, wParam, lParam);
            }
            DebugLog(L"[WndCompat][ComboLBox] ComboLBox: WM_SHOWWINDOW (show) hwnd=0x%p", hWnd);

            // Системная настройка анимации ComboBox (BWM pattern)
            BOOL sysAnimation = FALSE;
            SystemParametersInfoW(SPI_GETCOMBOBOXANIMATION, 0, &sysAnimation, 0);

            auto* p = WndCompat::DropDown::GetDropDownEventProvider();
            if (p && p->OnComboLBoxShow)
                p->OnComboLBoxShow(hWnd, sysAnimation != FALSE);

            // BWM: DefSubclassProc + RedrawWindow после применения эффектов
            auto result = DefSubclassProc(hWnd, uMsg, wParam, lParam);
            RedrawWindow(hWnd, NULL, NULL, RDW_INVALIDATE | RDW_UPDATENOW);
            
            return result;
        }

        case WM_PAINT:
        {
            // Диагностика: доходит ли реальный WM_PAINT до списка (для «Тип файлов»).
            DebugLog(DBG_IMPORTANT,
                L"[WndCompat][ComboLBox] WM_PAINT hwnd=0x%p", hWnd);
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        case WM_ERASEBKGND:
        {
            // Диагностика (Round-5): видно, срабатывает ли «чёрная заливка» клиента attached-списка.
            static std::atomic<unsigned> s_eraseDiag{32};
            if (s_eraseDiag.fetch_sub(1, std::memory_order_relaxed) < 32)
                DebugLog(DBG_IMPORTANT, L"[WndCompat][ComboLBox] WM_ERASEBKGND black hwnd=0x%p", hWnd);

            HDC hdc = reinterpret_cast<HDC>(wParam);
            RECT clientRect{};
            GetClientRect(hWnd, &clientRect);
            PatBlt(hdc, clientRect.left, clientRect.top,
                clientRect.right - clientRect.left,
                clientRect.bottom - clientRect.top,
                BLACKNESS);
            return TRUE;
        }

        case WM_NCPAINT:
        {
            HRGN clipRgn = nullptr;
            if (wParam != NULLREGION && wParam != ERROR)
                clipRgn = reinterpret_cast<HRGN>(wParam);

            // Child ComboLBox (e.g. CBS_SIMPLE): clear the full NC border ring to BLACKNESS
            // instead of painting a flyout popup menu outline or leaving a white CLIENTEDGE bevel.
            if (IsEmbeddedComboLBox(hWnd))
            {
                if (HasVisibleVerticalScrollBar(hWnd))
                    (void)SafeDefSubclassProcNc(hWnd, uMsg, wParam, lParam);

                HDC hdc = GetWindowDC(hWnd);
                if (hdc)
                {
                    if (clipRgn)
                        SelectClipRgn(hdc, clipRgn);
                    RECT paintRect{};
                    GetWindowRect(hWnd, &paintRect);
                    OffsetRect(&paintRect, -paintRect.left, -paintRect.top);
                    PaintComboLBoxNcBlackFill(hdc, hWnd, paintRect);
                    ReleaseDC(hWnd, hdc);
                }
                return 0;
            }

            auto* provider = WndCompat::DropDown::GetDropDownEventProvider();
            const bool defer = IsFlyoutBorderDeferredForDropDown(hWnd, provider);

            if (defer)
            {
                (void)SafeDefSubclassProcNc(hWnd, uMsg, wParam, lParam);

                HDC hdc = GetWindowDC(hWnd);
                if (hdc)
                {
                    if (clipRgn)
                        SelectClipRgn(hdc, clipRgn);

                    GlassCore::Settings::BorderContext border{};
                    bool darkMode = false;
                    if (QueryDropDownBorderSnapshot(provider, border, darkMode))
                    {
                        (void)PaintComboLBoxBorderRingOverlay(hdc, hWnd, nullptr, border, darkMode);
                    }
                    else
                    {
                        RECT paintRect{};
                        GetWindowRect(hWnd, &paintRect);
                        OffsetRect(&paintRect, -paintRect.left, -paintRect.top);
                        PaintComboLBoxNcBlackFill(hdc, hWnd, paintRect);
                    }

                    ReleaseDC(hWnd, hdc);
                }
                return 0;
            }

            HDC hdc = GetWindowDC(hWnd);
            if (hdc)
            {
                if (clipRgn)
                    SelectClipRgn(hdc, clipRgn);

                RECT paintRect{};
                GetWindowRect(hWnd, &paintRect);
                OffsetRect(&paintRect, -paintRect.left, -paintRect.top);

                GlassCore::Settings::BorderContext border{};
                bool darkMode = false;
                if (QueryDropDownBorderSnapshot(provider, border, darkMode))
                {
                    PaintComboLBoxNcRingOnDc(hdc, hWnd, clipRgn, false, border, darkMode);
                }
                else
                {
                    PaintComboLBoxNcBlackFill(hdc, hWnd, paintRect);
                }

                ReleaseDC(hWnd, hdc);
            }

            return 0;
        }

        case WM_PRINT:
        {
            if (IsEmbeddedComboLBox(hWnd))
                return DefSubclassProc(hWnd, uMsg, wParam, lParam);

            auto result = DefSubclassProc(hWnd, uMsg, wParam, lParam);
            auto* provider = WndCompat::DropDown::GetDropDownEventProvider();
            const bool defer = IsFlyoutBorderDeferredForDropDown(hWnd, provider);

            GlassCore::Settings::BorderContext border{};
            bool darkMode = false;
            const bool hasSnapshot = QueryDropDownBorderSnapshot(provider, border, darkMode);

            if (defer && (lParam & PRF_CLIENT))
            {
                if (hasSnapshot)
                {
                    (void)Shared::MenuUtils::PaintFlyoutClientEdgeBorderForThumbnail(
                        reinterpret_cast<HDC>(wParam),
                        hWnd,
                        ToMenuBorder(border),
                        darkMode);
                }
                else
                {
                    RECT clientRect{};
                    if (GetClientRect(hWnd, &clientRect))
                    {
                        FrameRect(
                            reinterpret_cast<HDC>(wParam),
                            &clientRect,
                            static_cast<HBRUSH>(GetStockObject(BLACK_BRUSH)));
                        DebugLog(DBG_IMPORTANT,
                            L"[WndCompat][ComboLBox] WM_PRINT client-edge fallback black hwnd=0x%p defer=1",
                            hWnd);
                    }
                }
            }
            else if (!defer && hasSnapshot && (lParam & PRF_NONCLIENT))
            {
                PaintComboLBoxNcRingOnDc(
                    reinterpret_cast<HDC>(wParam),
                    hWnd,
                    nullptr,
                    true,
                    border,
                    darkMode);
            }
            return result;
        }

        case WM_NCDESTROY:
        {
            auto* p = WndCompat::DropDown::GetDropDownEventProvider();
            if (p && p->OnComboLBoxDetach)
                p->OnComboLBoxDetach(hWnd);

            WndCompat::ComboLBox_Detach(hWnd);
            break;
        }
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }
}

namespace
{
    static std::vector<HWND> g_comboLBoxWindows;
}

namespace WndCompat
{
    bool ComboLBox_IsAttached(HWND hWnd)
    {
        return std::find(g_comboLBoxWindows.begin(), g_comboLBoxWindows.end(), hWnd)
            != g_comboLBoxWindows.end();
    }

    void ComboLBox_Attach(HWND hWnd)
    {
        if (!IsWindow(hWnd))
            return;

        // Idempotent: не дублируем
        if (std::find(g_comboLBoxWindows.begin(), g_comboLBoxWindows.end(), hWnd) != g_comboLBoxWindows.end())
            return;

        if (SetWindowSubclass(hWnd, ComboLBoxSubclassProc, 1, 0))
        {
            // DWM/UXTheme: dark-mode самого списка — иначе у нативного ComboBox в диалоге
            // («Тип файлов» в #32770) список рисуется светлой темой, и интерьер
            // остаётся белым/нерисованным (на диалоге-владельце нет Root_Attach).
            Shared::ThemeHelper::EnableWindowDarkModeUxTheme(
                hWnd, Shared::ThemeHelper::ResolveEffectiveDarkMode());
            g_comboLBoxWindows.push_back(hWnd);
            GlassShared::GlassMarkWindow(hWnd, GlassShared::GlassControlKind::ComboLBox);
            WndCompat::RegisterTextGlowPopupClientWithGlassCore(hWnd, 0);
            if (IsEmbeddedComboLBox(hWnd) && IsWindowVisible(hWnd))
                RedrawWindow(hWnd, nullptr, nullptr, RDW_INVALIDATE | RDW_ERASE | RDW_FRAME);
            DebugLog(L"[WndCompat][ComboLBox] ComboLBox_Attach: subclassed 0x%p", hWnd);
        }
        else
        {
            DebugLog(L"[WndCompat][ComboLBox] ComboLBox_Attach: FAILED 0x%p", hWnd);
        }
    }

    void ComboLBox_Detach(HWND hWnd)
    {
        WndCompat::UnregisterTextGlowClientWithGlassCore(hWnd);
        GlassShared::GlassUnmarkWindow(hWnd);
        if (IsWindow(hWnd))
            RemoveWindowSubclass(hWnd, ComboLBoxSubclassProc, 1);

        auto it = std::find(g_comboLBoxWindows.begin(), g_comboLBoxWindows.end(), hWnd);
        if (it != g_comboLBoxWindows.end())
            g_comboLBoxWindows.erase(it);

        DebugLog(L"[WndCompat][ComboLBox] ComboLBox_Detach: 0x%p", hWnd);
    }

    void ComboLBox_DetachAll()
    {
        auto windows = g_comboLBoxWindows;
        g_comboLBoxWindows.clear();

        const DWORD curTid = GetCurrentThreadId();

        for (HWND hWnd : windows)
        {
            if (!IsWindow(hWnd))
                continue;

            // GlassCore cleanup (сброс DWM-атрибутов) — DWM API потокобезопасен,
            // вызываем всегда до снятия субкласса.
            auto* p = WndCompat::DropDown::GetDropDownEventProvider();
            if (p && p->OnComboLBoxDetach)
                p->OnComboLBoxDetach(hWnd);

            const DWORD wndTid = GetWindowThreadProcessId(hWnd, nullptr);

            if (wndTid == curTid)
            {
                // Тот же поток — прямой вызов безопасен
                RemoveWindowSubclass(hWnd, ComboLBoxSubclassProc, 1);
                DebugLog(L"[WndCompat][ComboLBox] ComboLBox_DetachAll: detached 0x%p", hWnd);
            }
            else
            {
                WinEventHook_RegisterPendingDetach();
                BOOL posted = PostMessageW(hWnd, WM_GLASS_DETACH_COMBOLVOX, 0, 0);
                if (!posted)
                {
                    WinEventHook_SignalDetachComplete();
                    DebugLog(L"[WndCompat][ComboLBox] ComboLBox_DetachAll: PostMessageW FAILED for 0x%p", hWnd);
                }
                else
                {
                    DebugLog(L"[WndCompat][ComboLBox] ComboLBox_DetachAll: cross-thread detached hwnd=0x%p",
                        hWnd);
                }
            }
        }
    }
}
