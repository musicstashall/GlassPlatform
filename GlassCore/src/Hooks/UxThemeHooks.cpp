#include "CorePch.h"

#include <atomic>

#include <Hooks/UxThemeHooks.h>
#include <Hooks/delphi/TBitBtnHooks.h>
#include <Hooks/delphi/TListBoxDraw.h>
#include <Core/Intercept/HookDispatcher.h>
#include <Core/Intercept/HookHelper.h>

#include <Subsystems/MenuRendering.h>
#include <Subsystems/MenuHandler.h>
#include <Subsystems/RenderText.h>

#include <Helpers/ThemeHelper.h>
#include <MenuUtils.h>
#include <WinApiUtils.h>
#include <Core/Intercept/DebugDetourHooks.h>
#include <Subsystems/GdiHookUtils.h>
#include <ColorUtils.h>
#include <vssym32.h>
#include <SystemHelper.h>

using namespace std::literals;

namespace GlassCore::Menu
{
    bool IsInsideOwnerDraw() noexcept;
}

// private
static decltype(&::DrawThemeBackground) g_actualDrawThemeBackground{ nullptr };
static decltype(&::DrawThemeText)       g_actualDrawThemeText{ nullptr };
static decltype(&::DrawThemeTextEx)     g_actualDrawThemeTextEx{ nullptr };
static decltype(&::GetThemeColor) g_actualGetThemeColor{ nullptr };
static decltype(&::ExtTextOutW) g_actualExtTextOutW = ExtTextOutW;

namespace
{
    // Повторный резолв экспортов uxtheme (если Startup раньше не увидел модуль) — без изменения g_themeRef.
    void TryResolveUxThemeDrawExportsIfNeeded() noexcept
    {
        if (g_actualDrawThemeBackground && g_actualDrawThemeTextEx && g_actualGetThemeColor)
            return;

        HMODULE const hUxTheme = GetModuleHandleW(L"uxtheme.dll");
        if (!hUxTheme)
            return;

        if (!g_actualDrawThemeBackground)
        {
            g_actualDrawThemeBackground = reinterpret_cast<decltype(g_actualDrawThemeBackground)>(
                GetProcAddress(hUxTheme, "DrawThemeBackground"));
        }
        if (!g_actualGetThemeColor)
        {
            g_actualGetThemeColor = reinterpret_cast<decltype(g_actualGetThemeColor)>(
                GetProcAddress(hUxTheme, "GetThemeColor"));
        }
        if (!g_actualDrawThemeTextEx)
        {
            g_actualDrawThemeTextEx = reinterpret_cast<decltype(g_actualDrawThemeTextEx)>(
                GetProcAddress(hUxTheme, "DrawThemeTextEx"));
        }
    }
}

namespace GlassCore::Hooks::UxThemeHooks
{
    // Thread-local scope: popup/control paints on other threads must not be recolored.
    static thread_local unsigned s_menuBarColorDepth = 0;

    using GdiDrawStreamFn = BOOL(WINAPI*)(HDC, ULONG, void*);
    static GdiDrawStreamFn s_originalDrawStream = nullptr;
    static bool s_drawStreamArmed = false;
    static thread_local bool s_drawStreamHandling = false;

    bool TryClearMenuBarStreamBackground(HDC dc, ULONG bytes, void* stream, HMODULE caller) noexcept
    {
        if (sizeof(void*) != 8 || !s_menuBarColorDepth
            || !GlassCore::Menu::MenuHandler::IsUxHooksEnabled()
            || Shared::SystemHelper::g_buildNumber != 18363
            || caller != GetModuleHandleW(L"uxtheme.dll") || bytes != 96 || !stream)
            return false;
        DWORD words[24]{};
        SIZE_T copied = 0;
        if (!ReadProcessMemory(GetCurrentProcess(), stream, words, sizeof(words), &copied)
            || copied != sizeof(words)) return false;
        // Observed 96-byte stream layout, NOT a general undocumented ABI parser.
        // +12: item clip; +40: full bar destination; +72..88: observed background parameters.
        if (words[0] != 0x44727753 || words[1] != 0 || words[7] != 1 || words[9] != 9
            || words[2] != static_cast<DWORD>(reinterpret_cast<ULONG_PTR>(dc))
            || words[18] != 1 || words[19] != 1 || words[20] != 1 || words[21] != 9 || words[22] != 15)
            return false;
        HWND owner = WindowFromDC(dc);
        HMENU menu = owner ? GetMenu(owner) : nullptr;
        MENUBARINFO bar{ sizeof(MENUBARINFO) };
        POINT origin{}, windowOrg{}, viewportOrg{};
        RECT window{};
        if (!menu || !GetMenuBarInfo(owner, OBJID_MENU, 0, &bar)
            || !GetDCOrgEx(dc, &origin) || !GetWindowRect(owner, &window)
            || origin.x != window.left || origin.y != window.top || GetMapMode(dc) != MM_TEXT
            || !GetWindowOrgEx(dc, &windowOrg) || !GetViewportOrgEx(dc, &viewportOrg)
            || windowOrg.x || windowOrg.y || viewportOrg.x || viewportOrg.y)
            return false;
        RECT barRect = bar.rcBar;
        OffsetRect(&barRect, -origin.x, -origin.y);
        RECT destination{ static_cast<LONG>(words[10]), static_cast<LONG>(words[11]),
            static_cast<LONG>(words[12]), static_cast<LONG>(words[13]) };
        RECT clip{ static_cast<LONG>(words[3]), static_cast<LONG>(words[4]),
            static_cast<LONG>(words[5]), static_cast<LONG>(words[6]) };
        if (!EqualRect(&barRect, &destination) || IsRectEmpty(&clip)) return false;
        const int count = GetMenuItemCount(menu);
        for (int i = 0; i < count && i < 64; ++i)
        {
            RECT item{};
            if (!GetMenuItemRect(owner, menu, static_cast<UINT>(i), &item)) continue;
            OffsetRect(&item, -origin.x, -origin.y);
            if (!EqualRect(&clip, &item)) continue;
            RECT intersection{};
            if (!IntersectRect(&intersection, &item, &barRect) || !EqualRect(&intersection, &item)) return false;
            const BOOL ok = PatBlt(dc, item.left, item.top,
                item.right - item.left, item.bottom - item.top, BLACKNESS);
            return ok != FALSE;
        }
        return false;
    }

#if defined(_DEBUG)
    static thread_local unsigned long long s_surfaceEvent = 0;
    static std::atomic<unsigned long long> s_surfaceSequence{0};
    static thread_local unsigned s_surfaceSamples = 0;
    static thread_local unsigned s_drawStreamCalls = 0;
    static thread_local bool s_drawStreamLogging = false;

    void TraceStreamMenuPixels(HDC dc, const wchar_t* stage) noexcept
    {
        HWND owner = WindowFromDC(dc);
        HMENU menu = owner ? GetMenu(owner) : nullptr;
        POINT origin{};
        if (!menu || !GetDCOrgEx(dc, &origin)) return;
        const int count = GetMenuItemCount(menu);
        GdiFlush();
        for (int i = 0; i < count && i < 8; ++i)
        {
            RECT screen{};
            if (!GetMenuItemRect(owner, menu, static_cast<UINT>(i), &screen)) continue;
            POINT points[2]{ {screen.left - origin.x, screen.top - origin.y},
                {screen.right - origin.x, screen.bottom - origin.y} };
            if (!DPtoLP(dc, points, 2) || points[1].x <= points[0].x || points[1].y <= points[0].y) continue;
            const int x = points[0].x + (points[1].x - points[0].x) / 2;
            const int y = points[0].y + (points[1].y - points[0].y) / 2;
            const COLORREF tl = GetPixel(dc, points[0].x, points[0].y);
            const COLORREF middle = GetPixel(dc, x, y);
            const COLORREF br = GetPixel(dc, points[1].x - 1, points[1].y - 1);
            DebugLog(L"[GlassCore][MenuSurfaceProbe] id=%llu STREAM pixels stage=%s call=%u item=%d dcOrigin=(%ld,%ld) rect=[%ld,%ld,%ld,%ld] TL/C/BR=%08X/%08X/%08X centerVisible=%d",
                s_surfaceEvent, stage, s_drawStreamCalls, i, origin.x, origin.y,
                points[0].x, points[0].y, points[1].x, points[1].y,
                static_cast<unsigned>(tl), static_cast<unsigned>(middle), static_cast<unsigned>(br), PtVisible(dc, x, y));
        }
    }

#endif
    BOOL WINAPI MyGdiDrawStream(HDC dc, ULONG bytes, void* stream)
    {
        if (!s_menuBarColorDepth || s_drawStreamHandling)
            return s_originalDrawStream(dc, bytes, stream);
        const DWORD entryError = GetLastError();
        s_drawStreamHandling = true;
        auto restoreHandling = wil::scope_exit([&] { s_drawStreamHandling = false; });
#if defined(_DEBUG)
        const bool trace = DebugDetourHooks::kMenuBarSurfaceProbe && s_menuBarColorDepth && !s_drawStreamLogging && s_drawStreamCalls < 16;
        if (trace)
        {
            const DWORD error = GetLastError();
            s_drawStreamLogging = true;
            ++s_drawStreamCalls;
            DebugLog(L"[GlassCore][MenuSurfaceProbe] id=%llu STREAM enter call=%u dc=%p hwnd=%p bytes=%lu stream=%p",
                s_surfaceEvent, s_drawStreamCalls, dc, WindowFromDC(dc), bytes, stream);
            DWORD words[24]{};
            SIZE_T copied = 0;
            const SIZE_T requested = bytes < sizeof(words) ? bytes : sizeof(words);
            const BOOL readOk = stream && requested
                ? ReadProcessMemory(GetCurrentProcess(), stream, words, requested, &copied) : FALSE;
            DebugLog(L"[GlassCore][MenuSurfaceProbe] id=%llu STREAM payload call=%u readOk=%d copied=%zu requested=%zu",
                s_surfaceEvent, s_drawStreamCalls, readOk, copied, requested);
            if (readOk)
            {
                for (SIZE_T i = 0; i + 4 <= copied / sizeof(DWORD); i += 4)
                    DebugLog(L"[GlassCore][MenuSurfaceProbe] id=%llu STREAM DWORD call=%u offset=%zu data=%08X %08X %08X %08X",
                        s_surfaceEvent, s_drawStreamCalls, i * sizeof(DWORD),
                        static_cast<unsigned>(words[i]), static_cast<unsigned>(words[i + 1]),
                        static_cast<unsigned>(words[i + 2]), static_cast<unsigned>(words[i + 3]));
            }
            TraceStreamMenuPixels(dc, L"before");
            void* frames[12]{};
            const USHORT count = s_drawStreamCalls == 1 && s_surfaceEvent <= 4
                ? CaptureStackBackTrace(0, 12, frames, nullptr) : 0;
            for (USHORT i = 0; i < count; ++i)
            {
                HMODULE module = nullptr;
                GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                    reinterpret_cast<LPCWSTR>(frames[i]), &module);
                wchar_t path[MAX_PATH]{};
                if (module) GetModuleFileNameW(module, path, MAX_PATH);
                DebugLog(L"[GlassCore][MenuSurfaceProbe] id=%llu STREAM stack[%u]=%p module=%s base=%p",
                    s_surfaceEvent, static_cast<unsigned>(i), frames[i], path, module);
            }
            s_drawStreamLogging = false;
            SetLastError(error);
        }
#endif
        const bool replaced = TryClearMenuBarStreamBackground(dc, bytes, stream,
            DetourGetContainingModule(_ReturnAddress()));
        SetLastError(entryError);
        const BOOL result = replaced ? TRUE : s_originalDrawStream(dc, bytes, stream);
#if defined(_DEBUG)
        if (trace)
        {
            const DWORD error = GetLastError();
            s_drawStreamLogging = true;
            TraceStreamMenuPixels(dc, L"after");
            DebugLog(L"[GlassCore][MenuSurfaceProbe] id=%llu STREAM return dc=%p result=%d lastError=%lu replaced=%d",
                s_surfaceEvent, dc, result, error, replaced ? 1 : 0);
            s_drawStreamLogging = false;
            SetLastError(error);
        }
#endif
        return result;
    }

#if defined(_DEBUG)
    void TraceMenuSurface(const wchar_t* stage, HDC dc, LPCRECT rect) noexcept
    {
        if (!DebugDetourHooks::kMenuBarSurfaceProbe || !s_menuBarColorDepth || !dc || !rect
            || s_surfaceSamples >= 32)
            return;
        const DWORD error = GetLastError();
        auto restoreError = wil::scope_exit([&] { SetLastError(error); });
        ++s_surfaceSamples;
        RECT clip{};
        const int clipType = GetClipBox(dc, &clip);
        POINT windowOrg{}, viewportOrg{};
        const BOOL windowOk = GetWindowOrgEx(dc, &windowOrg);
        const BOOL viewportOk = GetViewportOrgEx(dc, &viewportOrg);
        // Samples are COLORREF only, not alpha and not final DWM composition.
        COLORREF pixels[4]{ CLR_INVALID, CLR_INVALID, CLR_INVALID, CLR_INVALID };
        BOOL visible[4]{};
        if (rect->right > rect->left && rect->bottom > rect->top)
        {
            const POINT points[4]{ {rect->left, rect->top}, {rect->right - 1, rect->top},
                {rect->left, rect->bottom - 1}, {rect->right - 1, rect->bottom - 1} };
            GdiFlush();
            for (int i = 0; i < 4; ++i)
            {
                visible[i] = PtVisible(dc, points[i].x, points[i].y);
                pixels[i] = GetPixel(dc, points[i].x, points[i].y);
            }
        }
        DebugLog(L"[GlassCore][MenuSurfaceProbe] id=%llu depth=%u stage=%s dc=%p hwnd=%p rect=[%ld,%ld,%ld,%ld] clipType=%d clip=[%ld,%ld,%ld,%ld] map=%d windowOrgOk=%d windowOrg=(%ld,%ld) viewportOrgOk=%d viewportOrg=(%ld,%ld) samplesTL/TR/BL/BR=%08X/%08X/%08X/%08X visible=%d/%d/%d/%d",
            s_surfaceEvent, s_menuBarColorDepth, stage, dc, WindowFromDC(dc),
            rect->left, rect->top, rect->right, rect->bottom, clipType,
            clip.left, clip.top, clip.right, clip.bottom, GetMapMode(dc),
            windowOk, windowOrg.x, windowOrg.y, viewportOk, viewportOrg.x, viewportOrg.y,
            static_cast<unsigned>(pixels[0]), static_cast<unsigned>(pixels[1]),
            static_cast<unsigned>(pixels[2]), static_cast<unsigned>(pixels[3]),
            visible[0], visible[1], visible[2], visible[3]);
        // Application clipping only: GetClipBox/PtVisible above report effective clipping.
        HRGN rgn = CreateRectRgn(0, 0, 0, 0);
        if (!rgn) return;
        auto releaseRgn = wil::scope_exit([&] { DeleteObject(rgn); });
        const int hasClip = GetClipRgn(dc, rgn);
        struct RegionSample { RGNDATAHEADER header; RECT rects[16]; } data{};
        const DWORD bytes = hasClip == 1 ? GetRegionData(rgn, 0, nullptr) : 0;
        const DWORD copied = bytes && bytes <= sizeof(data)
            ? GetRegionData(rgn, sizeof(data), reinterpret_cast<RGNDATA*>(&data)) : 0;
        DebugLog(L"[GlassCore][MenuSurfaceProbe] id=%llu stage=%s appClip=%d regionBytes=%lu copied=%lu (region coordinates=device)",
            s_surfaceEvent, stage, hasClip, bytes, copied);
        if (copied && data.header.iType == RDH_RECTANGLES && data.header.nCount <= 16)
        {
            for (DWORD i = 0; i < data.header.nCount; ++i)
            {
                const RECT& r = data.rects[i];
                DebugLog(L"[GlassCore][MenuSurfaceProbe] id=%llu stage=%s appRect[%lu]=[%ld,%ld,%ld,%ld]",
                    s_surfaceEvent, stage, i, r.left, r.top, r.right, r.bottom);
            }
        }
    }
#endif

#if defined(_DEBUG)
    static bool s_fillProbeHeld = false; // guarded by g_lock after Startup
    static thread_local unsigned long long s_fillProbeEvent = 0;
    static thread_local unsigned s_fillProbeCalls = 0;
    static thread_local unsigned s_fillProbeFillCalls = 0;
    static thread_local bool s_fillProbeBusy = false;
    static std::atomic<unsigned long long> s_fillProbeSequence{0};

    void TraceFillColorReturn(HTHEME theme, int part, int state, int prop,
        COLORREF* color, HRESULT hr) noexcept
    {
        if (!DebugDetourHooks::kMenuBarFillColorProbe || s_fillProbeBusy)
            return;
        const DWORD error = GetLastError();
        s_fillProbeBusy = true;
        auto restore = wil::scope_exit([&] { s_fillProbeBusy = false; SetLastError(error); });
        ++s_fillProbeCalls;
        if (prop == TMT_FILLCOLOR) ++s_fillProbeFillCalls;
        // Count all observed calls; cap verbose output per outer UAH bracket.
        if (s_fillProbeCalls > (s_menuBarColorDepth ? 256u : 4096u)) return;
        WCHAR cls[MAX_PATH + 1]{};
        HRESULT classHr = E_PENDING;
        if (prop == TMT_FILLCOLOR && SUCCEEDED(hr) && color)
            classHr = Shared::ThemeHelper::GetThemeClass(theme, cls, MAX_PATH);
        const bool ux = GlassCore::Menu::MenuHandler::IsUxHooksEnabled();
        const wchar_t* reason = L"candidate";
        if (!s_menuBarColorDepth) reason = L"outside-menubar";
        else if (prop != TMT_FILLCOLOR) reason = L"other-property";
        else if (FAILED(hr)) reason = L"original-failed";
        else if (!color) reason = L"null-output";
        else if (!ux) reason = L"ux-disabled";
        else
        {
            if (FAILED(classHr)) reason = L"class-query-failed";
            else if (_wcsicmp(cls, L"Menu") != 0) reason = L"other-class";
            else if (!((part == MENU_BARBACKGROUND && (state == 0 || state == MB_ACTIVE || state == MB_INACTIVE))
                || (part == MENU_BARITEM && (state == 0 || state == MBI_NORMAL || state == MBI_DISABLED))))
                reason = L"part-state-preserved";
        }
        DebugLog(L"[GlassCore][FillColorProbe] RETURN id=%llu depth=%u theme=%p prop=%d part=%d state=%d hr=0x%08X output=%p valueValid=%d rawValue=0x%08X ux=%d class=%s classHr=0x%08X decision=%s",
            s_menuBarColorDepth ? s_fillProbeEvent : 0, s_menuBarColorDepth, theme, prop, part, state,
            static_cast<unsigned>(hr), color, SUCCEEDED(hr) && color ? 1 : 0,
            SUCCEEDED(hr) && color ? static_cast<unsigned>(*color) : 0,
            ux ? 1 : 0, cls, static_cast<unsigned>(classHr), reason);
    }
#endif

    HRESULT WINAPI MyGetThemeColor(HTHEME theme, int part, int state, int prop, COLORREF* color)
    {
#if defined(_DEBUG)
        if (DebugDetourHooks::kMenuBarFillColorProbe && !s_fillProbeBusy && s_fillProbeCalls < (s_menuBarColorDepth ? 256u : 4096u))
        {
            const DWORD error = GetLastError();
            s_fillProbeBusy = true;
            DebugLog(L"[GlassCore][FillColorProbe] CALL id=%llu depth=%u theme=%p prop=%d part=%d state=%d output=%p",
                s_menuBarColorDepth ? s_fillProbeEvent : 0, s_menuBarColorDepth, theme, prop, part, state, color);
            s_fillProbeBusy = false;
            SetLastError(error);
        }
#endif
        const HRESULT hr = g_actualGetThemeColor(theme, part, state, prop, color);
#if defined(_DEBUG)
        TraceFillColorReturn(theme, part, state, prop, color, hr);
#endif
        // GetThemeInt may share the export implementation: never touch other properties.
        if (!s_menuBarColorDepth || prop != TMT_FILLCOLOR || FAILED(hr) || !color)
            return hr;
        if (!GlassCore::Menu::MenuHandler::IsUxHooksEnabled())
            return hr;
        const DWORD error = GetLastError();
        auto restoreError = wil::scope_exit([&] { SetLastError(error); });
        WCHAR cls[MAX_PATH + 1]{};
        if (FAILED(Shared::ThemeHelper::GetThemeClass(theme, cls, MAX_PATH))
            || _wcsicmp(cls, L"Menu") != 0)
            return hr;

        // State 0 is the default property. Keep hot/pressed highlighting native.
        const bool replace =
            (part == MENU_BARBACKGROUND && (state == 0 || state == MB_ACTIVE || state == MB_INACTIVE))
            || (part == MENU_BARITEM && (state == 0 || state == MBI_NORMAL || state == MBI_DISABLED));
        const COLORREF before = *color;
        if (replace)
            *color = RGB(0, 0, 0);
        DebugLog(L"[GlassCore][UxTheme] MenuBar TMT_FILLCOLOR part=%d state=%d original=0x%06X result=0x%06X replaced=%d hr=0x%08X",
            part, state, static_cast<unsigned>(before), static_cast<unsigned>(*color),
            replace ? 1 : 0, static_cast<unsigned>(hr));
        return hr;
    }

    static bool g_prepared = false;
    static bool g_started = false;

    // ------------------------------------------------------------
    // Forward declarations of detours
    // ------------------------------------------------------------

    HRESULT WINAPI MyDrawThemeBackground(
        HTHEME hTheme,
        HDC hdc,
        int iPartId,
        int iStateId,
        LPCRECT pRect,
        LPCRECT pClipRect);

    HRESULT WINAPI MyDrawThemeText(
        HTHEME hTheme,
        HDC hdc,
        int iPartId,
        int iStateId,
        LPCWSTR pszText,
        int cchText,
        DWORD dwTextFlags,
        DWORD dwTextFlags2,
        LPCRECT pRect);

    BOOL WINAPI MyStretchBlt(
        HDC hdcDest,
        int xDest,
        int yDest,
        int wDest,
        int hDest,
        HDC hdcSrc,
        int xSrc,
        int ySrc,
        int wSrc,
        int hSrc,
        DWORD rop);

    HRESULT WINAPI MyDwmSetWindowAttribute(
        HWND hwnd,
        DWORD dwAttribute,
        LPCVOID pvAttribute,
        DWORD cbAttribute);

    // *** НОВЫЙ ***
    BOOL WINAPI MyExtTextOutW(
        HDC hdc,
        int x,
        int y,
        UINT options,
        const RECT* lprect,
        LPCWSTR lpString,
        UINT c,
        const INT* lpDx);

    int WINAPI MyDrawTextExW(
        HDC hdc,
        LPWSTR lpchText,
        int cchText,
        LPRECT lprc,
        UINT format,
        LPDRAWTEXTPARAMS lpdtp);

    HRESULT WINAPI MyDrawThemeTextEx(
        HTHEME hTheme,
        HDC hdc,
        int iPartId,
        int iStateId,
        LPCWSTR pszText,
        int cchText,
        DWORD dwTextFlags,
        LPRECT pRect,
        const DTTOPTS* pOptions);

    // ------------------------------------------------------------
    // HookDispatcher dependency (ширина 4 кандидата импорта, как g_overallHookDep в ListViewHooks)
    //
    // Индексы UTHK_*:
    //   0 — DrawThemeBackground   (IAT uxtheme, детуры отдельно — g_actual*)
    //   1 — DrawThemeText
    //   2 — StretchBlt            (common, IAT uxtheme)
    //   3 — DwmSetWindowAttribute
    //   4 — DrawTextExW           (IAT uxtheme → user32; как ListView: при ink-glow, иначе DTT-Detour)
    // ExtTextOutW (Classic menu) — Detour на g_actualExtTextOutW, не IAT-таблица ниже.
    // ------------------------------------------------------------

    enum UxThemeHookIndex : size_t
    {
        UTHK_DRAWTHEMEBG = 0,
        UTHK_DRAWTHEMETEXT,
        UTHK_STRETCHBLT,
        UTHK_DWMSETWINDOWATTRIBUTE,
        UTHK_DRAWTEXTEXW,
        UTHK_COUNT
    };

    inline const HookDispatcherDependency<UTHK_COUNT, 4> g_hookDependency
    { {
        std::tuple{ std::array{ "uxtheme.dll"sv, "ext-ms-win-uxtheme-themes-l1-1-0.dll"sv, ""sv, ""sv },
            "DrawThemeBackground", reinterpret_cast<void*>(MyDrawThemeBackground) },
        std::tuple{ std::array{ "uxtheme.dll"sv, "ext-ms-win-uxtheme-themes-l1-1-0.dll"sv, ""sv, ""sv },
            "DrawThemeText", reinterpret_cast<void*>(MyDrawThemeText) },
        std::tuple{ std::array{ "gdi32.dll"sv, "gdi32full.dll"sv, "ext-ms-win-gdi-desktop-l1-1-0.dll"sv, ""sv },
            "StretchBlt", reinterpret_cast<void*>(MyStretchBlt) },
        std::tuple{ std::array{ "dwmapi.dll"sv, ""sv, ""sv, ""sv },
            "DwmSetWindowAttribute", reinterpret_cast<void*>(MyDwmSetWindowAttribute) },
        std::tuple{ std::array{ "user32.dll"sv, "ext-ms-win-ntuser-draw-l1-1-0.dll"sv, "ext-ms-win-ntuser-misc-l1-1-0.dll"sv, ""sv },
            "DrawTextExW", reinterpret_cast<void*>(MyDrawTextExW) },
    } };

    static HookDispatcher<UTHK_COUNT, 4> g_uxThemeDispatcher{ g_hookDependency, nullptr };

    static wil::srwlock g_lock;
    static size_t g_commonRef = 0; // StretchBlt + DwmSetWindowAttribute (IAT uxtheme)
    static size_t g_themeRef = 0;  // Detours DTB/DTT + IAT DrawTextExW (uxtheme) + ref ETW-Detour
    static size_t g_etwRef = 0;
    // Текст меню: IAT DrawTextExW → DrawTextWithAlpha (#126). Detours DrawThemeText не ставим:
    // DrawThemeTextEx рисует глиф послойно и затирает Glow.
    // DrawThemeTextEx-Detour: shell32 owner-draw → DrawThemeText, чтобы текст дошёл до DrawTextExW.
    static bool   s_enableThemeDttDetourArmed{ false };
    static bool   s_enableThemeDtexIatArmed{ false };
    static bool   s_enableThemeDttexDetourArmed{ false };
    thread_local HWND g_etwMenuHwnd = nullptr;
    // ------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------
    void SetCurrentMenuHwnd(HWND hWnd) noexcept
    {
        g_etwMenuHwnd = hWnd;
    }

    HWND GetCurrentMenuHwnd() noexcept
    {
        return g_etwMenuHwnd;
    }

    static bool EnsureTargetModule()
    {
        HMODULE target = GetModuleHandleW(L"uxtheme.dll");
        if (!target)
            return false;

        g_uxThemeDispatcher.moduleAddress = target;
        return true;
    }

    // ------------------------------------------------------------
    // Public API
    // ------------------------------------------------------------

    void Prepare()
    {
        if (g_prepared)
            return;

        g_prepared = true;
        DebugLog(L"[GlassCore][UxThemeHooks] Prepare done");
    }

    void Startup()
    {
        if (g_started)
            return;

        g_started = true;
        
        HMODULE hUxTheme = GetModuleHandleW(L"uxtheme.dll");
        if (hUxTheme)
        {
            g_actualDrawThemeBackground = reinterpret_cast<decltype(g_actualDrawThemeBackground)>(
                GetProcAddress(hUxTheme, "DrawThemeBackground"));
            /*g_actualDrawThemeText = reinterpret_cast<decltype(g_actualDrawThemeText)>(
                GetProcAddress(hUxTheme, "DrawThemeText"));*/
            g_actualDrawThemeTextEx = reinterpret_cast<decltype(g_actualDrawThemeTextEx)>(
                GetProcAddress(hUxTheme, "DrawThemeTextEx"));
        }

        // Резолвим ExtTextOutW — живёт в gdi32full.dll (если есть) или gdi32.dll
        {
            HMODULE hGdi = GetModuleHandleW(L"gdi32full.dll");
            if (!hGdi)
                hGdi = GetModuleHandleW(L"gdi32.dll");
            if (hGdi)
            {
                g_actualExtTextOutW = reinterpret_cast<decltype(g_actualExtTextOutW)>(
                    GetProcAddress(hGdi, "ExtTextOutW"));
            }
        }

#if defined(_DEBUG)
        if (DebugDetourHooks::kMenuBarFillColorProbe)
        {
            auto lock = g_lock.lock_exclusive();
            TryResolveUxThemeDrawExportsIfNeeded();
            const HRESULT hr = g_actualGetThemeColor ? Hooks::Detours::Write([&] {
                Hooks::Detours::Attach(reinterpret_cast<PVOID*>(&g_actualGetThemeColor), MyGetThemeColor);
            }) : E_POINTER;
            s_fillProbeHeld = SUCCEEDED(hr);
            DebugLog(L"[GlassCore][FillColorProbe] LIFETIME attach hr=0x%08X held=%d originalOrTrampoline=%p",
                static_cast<unsigned>(hr), s_fillProbeHeld ? 1 : 0,
                reinterpret_cast<void*>(g_actualGetThemeColor));
        }
#endif

        // Validated layout only on Win10 18363 x64. Do not hook Win11 or x86.
        if (sizeof(void*) == 8 && Shared::SystemHelper::g_buildNumber == 18363 && !s_drawStreamArmed)
        {
            auto lock = g_lock.lock_exclusive();
            HMODULE module = GetModuleHandleW(L"gdi32.dll");
            FARPROC address = module ? GetProcAddress(module, "GdiDrawStream") : nullptr;
            if (!address)
            {
                module = GetModuleHandleW(L"gdi32full.dll");
                address = module ? GetProcAddress(module, "GdiDrawStream") : nullptr;
            }
            s_originalDrawStream = reinterpret_cast<GdiDrawStreamFn>(address);
            const HRESULT hr = address ? Hooks::Detours::Write([&] {
                Hooks::Detours::Attach(reinterpret_cast<PVOID*>(&s_originalDrawStream), MyGdiDrawStream);
            }) : HRESULT_FROM_WIN32(ERROR_PROC_NOT_FOUND);
            s_drawStreamArmed = SUCCEEDED(hr);
            DebugLog(L"[GlassCore][MenuStreamBackground] attach export=%p module=%p hr=0x%08X armed=%d",
                reinterpret_cast<void*>(address), module, static_cast<unsigned>(hr), s_drawStreamArmed ? 1 : 0);
        }

        DebugLog(L"[GlassCore][UxThemeHooks] Startup: DTB=%p DTT=%p DTTEx=%p ETW=%p",
            g_actualDrawThemeBackground, g_actualDrawThemeText, g_actualDrawThemeTextEx, g_actualExtTextOutW);
    }

    void Shutdown()
    {
        if (!g_started)
            return;
        
        EnableThemeHooks(false);
        EnableHooks(false);
        if (s_drawStreamArmed)
        {
            auto lock = g_lock.lock_exclusive();
            const HRESULT hr = Hooks::Detours::Write([&] {
                Hooks::Detours::Detach(reinterpret_cast<PVOID*>(&s_originalDrawStream), MyGdiDrawStream);
            });
            if (SUCCEEDED(hr)) s_drawStreamArmed = false;
            DebugLog(L"[GlassCore][MenuStreamBackground] detach hr=0x%08X armed=%d",
                static_cast<unsigned>(hr), s_drawStreamArmed ? 1 : 0);
        }
#if defined(_DEBUG)
        if (s_fillProbeHeld)
        {
            auto lock = g_lock.lock_exclusive();
            // If another owner remains, transfer the detour back to normal ref ownership.
            const HRESULT hr = g_themeRef ? S_FALSE : Hooks::Detours::Write([&] {
                Hooks::Detours::Detach(reinterpret_cast<PVOID*>(&g_actualGetThemeColor), MyGetThemeColor);
            });
            if (SUCCEEDED(hr)) s_fillProbeHeld = false;
            DebugLog(L"[GlassCore][FillColorProbe] LIFETIME detachOrTransfer hr=0x%08X remainingRefs=%zu held=%d",
                static_cast<unsigned>(hr), g_themeRef, s_fillProbeHeld ? 1 : 0);
        }
#endif

        g_started = false;
        DebugLog(L"[GlassCore][UxThemeHooks] Shutdown");
    }

    void EnableHooks(bool enable)
    {
        auto lock = g_lock.lock_exclusive();

        bool changed =
            (enable && g_commonRef == 0) ||
            (!enable && g_commonRef == 1);

        g_commonRef += enable ? 1 : static_cast<size_t>(-1);
        if (!changed)
            return;

        if (!EnsureTargetModule())
            return;

        g_uxThemeDispatcher.EnableHook(UTHK_STRETCHBLT, enable);
        g_uxThemeDispatcher.EnableHook(UTHK_DWMSETWINDOWATTRIBUTE, enable);

        DebugLog(L"[GlassCore][UxThemeHooks] EnableHooks: %d (ref=%zu)", enable, g_commonRef);
    }

    bool EnableThemeHooks(bool enable)
    {
        auto lock = g_lock.lock_exclusive();

        if (enable)
            TryResolveUxThemeDrawExportsIfNeeded();

        if (enable &&
            (!g_actualDrawThemeBackground /*|| !g_actualDrawThemeText*/ || !g_actualDrawThemeTextEx || !g_actualGetThemeColor))
        {
            DebugLog(DBG_WARNING,
                L"[GlassCore][UxThemeHooks] EnableThemeHooks(true): DrawThemeBackground=%p DrawThemeTextEx=%p GetThemeColor=%p — "
                L"пропуск без инкремента ref",
                reinterpret_cast<void*>(g_actualDrawThemeBackground),
                reinterpret_cast<void*>(g_actualDrawThemeTextEx),
                reinterpret_cast<void*>(g_actualGetThemeColor));
            return false;
        }

        // Защита от underflow: если g_themeRef уже 0, пропускаем decrement
        if (!enable && g_themeRef == 0)
        {
            DebugLog(DBG_WARNING,
                L"[GlassCore][UxThemeHooks] EnableThemeHooks(false): g_themeRef уже 0 — "
                L"пропуск декремента (несимметричный Detach или повторный вызов)");
            return false;
        }

        bool changed =
            (enable && g_themeRef == 0) ||
            (!enable && g_themeRef == 1);

        g_themeRef += enable ? 1 : static_cast<size_t>(-1);
        if (!changed)
        {
            if (enable)
            {
                DebugLog(DBG_IMPORTANT,
                    L"[GlassCore][UxThemeHooks] EnableThemeHooks(true): вложенный владелец ref=%zu "
                    L"(детуры уже на месте)",
                    g_themeRef);
            }
            return true;
        }

        const HRESULT detourHr = Hooks::Detours::Write([&]
            {
                if (enable)
                {
#if defined(_DEBUG)
                    if (!s_fillProbeHeld)
#endif
                    Hooks::Detours::Attach(
                        reinterpret_cast<PVOID*>(&g_actualGetThemeColor),
                        MyGetThemeColor);
                    Hooks::Detours::Attach(
                        reinterpret_cast<PVOID*>(&g_actualDrawThemeBackground),
                        MyDrawThemeBackground);
                    /*Hooks::Detours::Attach(
                        reinterpret_cast<PVOID*>(&g_actualDrawThemeText),
                        MyDrawThemeText);*/
                    Hooks::Detours::Attach(
                        reinterpret_cast<PVOID*>(&g_actualDrawThemeTextEx),
                        MyDrawThemeTextEx);
                }
                else
                {
                    /*Hooks::Detours::Detach(
                        reinterpret_cast<PVOID*>(&g_actualDrawThemeText),
                        MyDrawThemeText);*/
#if defined(_DEBUG)
                    if (!s_fillProbeHeld)
#endif
                    Hooks::Detours::Detach(
                        reinterpret_cast<PVOID*>(&g_actualGetThemeColor),
                        MyGetThemeColor);
                    Hooks::Detours::Detach(
                        reinterpret_cast<PVOID*>(&g_actualDrawThemeTextEx),
                        MyDrawThemeTextEx);
                    Hooks::Detours::Detach(
                        reinterpret_cast<PVOID*>(&g_actualDrawThemeBackground),
                        MyDrawThemeBackground);
                    
                }
            });
#if defined(_DEBUG)
        if (DebugDetourHooks::kMenuBarFillColorProbe)
        {
            const DWORD error = GetLastError();
            const HMODULE ux = GetModuleHandleW(L"uxtheme.dll");
            const auto colorExport = ux ? GetProcAddress(ux, "GetThemeColor") : nullptr;
            const auto intExport = ux ? GetProcAddress(ux, "GetThemeInt") : nullptr;
            DebugLog(L"[GlassCore][FillColorProbe] HOOK enable=%d hr=0x%08X GetThemeColor=%p GetThemeInt=%p sameAddress=%d originalOrTrampoline=%p",
                enable ? 1 : 0, static_cast<unsigned>(detourHr),
                reinterpret_cast<void*>(colorExport), reinterpret_cast<void*>(intExport),
                colorExport && colorExport == intExport ? 1 : 0,
                reinterpret_cast<void*>(g_actualGetThemeColor));
            SetLastError(error);
        }
#endif
        if (FAILED(detourHr))
        {
            // Транзакция отменена: восстановить ref, не трогая IAT.
            g_themeRef += enable ? static_cast<size_t>(-1) : 1;
            DebugLog(DBG_ERROR, L"[GlassCore][UxThemeHooks] EnableThemeHooks(%d) detour hr=0x%08X",
                enable, static_cast<unsigned>(detourHr));
            return false;
        }

        if (EnsureTargetModule())
        {
            g_uxThemeDispatcher.EnableHook(UTHK_DRAWTEXTEXW, enable);
        }
        

        DebugLog(L"[GlassCore][UxThemeHooks] EnableThemeHooks: %d (ref=%zu)", enable, g_themeRef);
        return true;
    }

    void BeginMenuBarUxThemeDraw(HWND menuOwnerHwnd) noexcept
    {
        ++s_menuBarColorDepth;
#if defined(_DEBUG)
        if (DebugDetourHooks::kMenuBarSurfaceProbe)
        {
            if (s_menuBarColorDepth == 1)
            {
                s_surfaceEvent = ++s_surfaceSequence;
                s_surfaceSamples = 0;
                s_drawStreamCalls = 0;
            }
            DebugLog(L"[GlassCore][MenuSurfaceProbe] BEGIN id=%llu depth=%u owner=%p",
                s_surfaceEvent, s_menuBarColorDepth, menuOwnerHwnd);
        }
#endif
#if defined(_DEBUG)
        if (DebugDetourHooks::kMenuBarFillColorProbe)
        {
            const DWORD error = GetLastError();
            if (s_menuBarColorDepth == 1)
            {
                s_fillProbeEvent = ++s_fillProbeSequence;
                s_fillProbeCalls = s_fillProbeFillCalls = 0;
            }
            DebugLog(L"[GlassCore][FillColorProbe] BEGIN id=%llu depth=%u owner=%p",
                s_fillProbeEvent, s_menuBarColorDepth, menuOwnerHwnd);
            SetLastError(error);
        }
#endif
        // Порядок как в BWM WinHandler: сначала флаг обработки, затем детуры.
#if defined(_DEBUG)
        DebugDetourHooks::BeginMenuBarThemeProbe(menuOwnerHwnd);
#endif
        GlassCore::Menu::MenuHandler::SetUxHooksEnabled(true);
#if defined(_DEBUG)
        DebugDetourHooks::MenuBarThemeProbeHooks(EnableThemeHooks(true));
#else
        EnableThemeHooks(true);
#endif

        // Classic (нет visual styles): user32 рисует текст через ExtTextOutW — как MN_SIZEWINDOW Classic.
        if (menuOwnerHwnd && !Shared::WinApiUtils::IsThemed(menuOwnerHwnd, L"Menu"))
        {
            SetCurrentMenuHwnd(menuOwnerHwnd);
            EnableExtTextOutHook(true);
        }
    }

    void EndMenuBarUxThemeDraw(HWND menuOwnerHwnd) noexcept
    {
#if defined(_DEBUG)
        if (DebugDetourHooks::kMenuBarSurfaceProbe)
            DebugLog(L"[GlassCore][MenuSurfaceProbe] END id=%llu depth=%u samples=%u streamLogged=%u",
                s_surfaceEvent, s_menuBarColorDepth, s_surfaceSamples, s_drawStreamCalls);
#endif
#if defined(_DEBUG)
        if (DebugDetourHooks::kMenuBarFillColorProbe)
        {
            const DWORD error = GetLastError();
            DebugLog(L"[GlassCore][FillColorProbe] END id=%llu depth=%u calls=%u fillCalls=%u capped=%d",
                s_fillProbeEvent, s_menuBarColorDepth, s_fillProbeCalls, s_fillProbeFillCalls,
                s_fillProbeCalls > 256 ? 1 : 0);
            SetLastError(error);
        }
#endif
        if (s_menuBarColorDepth)
            --s_menuBarColorDepth;
        if (menuOwnerHwnd && !Shared::WinApiUtils::IsThemed(menuOwnerHwnd, L"Menu"))
        {
            EnableExtTextOutHook(false);
            SetCurrentMenuHwnd(nullptr);
        }

        EnableThemeHooks(false);
        GlassCore::Menu::MenuHandler::SetUxHooksEnabled(false);
#if defined(_DEBUG)
        DebugDetourHooks::EndMenuBarThemeProbe();
#endif
    }

    void EnableExtTextOutHook(bool enable)
    {
        auto lock = g_lock.lock_exclusive();

        bool changed =
            (enable && g_etwRef == 0) ||
            (!enable && g_etwRef == 1);

        g_etwRef += enable ? 1 : static_cast<size_t>(-1);
        if (!changed)
            return;

        if (!g_actualExtTextOutW)
        {
            DebugLog(L"[GlassCore][UxThemeHooks] EnableExtTextOutHook: ETW address unknown, skipping");
            return;
        }

        DebugLog(L"[GlassCore][UxThemeHooks] EnableExtTextOutHook %d: ETW=%p (ref=%zu)",
            enable, g_actualExtTextOutW, g_etwRef);

        Hooks::Detours::Write([&]()
            {
                if (enable)
                {
                    Hooks::Detours::Attach(
                        reinterpret_cast<PVOID*>(&g_actualExtTextOutW),
                        MyExtTextOutW);
                }
                else
                {
                    Hooks::Detours::Detach(
                        reinterpret_cast<PVOID*>(&g_actualExtTextOutW),
                        MyExtTextOutW);
                }
            });
    }

    // ============================================================
    // DETOUR IMPLEMENTATIONS
    // ============================================================

    HRESULT WINAPI MyDrawThemeBackground(
        HTHEME hTheme,
        HDC hdc,
        int iPartId,
        int iStateId,
        LPCRECT pRect,
        LPCRECT pClipRect)
    {
#if defined(_DEBUG)
        DebugDetourHooks::TraceMenuBarThemeCall(L"DTB", hTheme, hdc, iPartId, iStateId, pRect);
#endif
        HRESULT delphiResult = S_OK;
        if (GlassCore::DelphiListBox::TryCheckListThemeBackground(
                g_actualDrawThemeBackground, hTheme, hdc, iPartId, iStateId,
                pRect, pClipRect, delphiResult))
            return delphiResult;
        if (GlassCore::Button::TryDelphiBitBtnThemeBgDetour(
                g_actualDrawThemeBackground, hTheme, hdc, iPartId, iStateId,
                pRect, pClipRect, delphiResult))
            return delphiResult;
        bool uxhooks = GlassCore::Menu::MenuHandler::IsUxHooksEnabled();
        DebugLog(L"[GlassCore][UxTheme] MyDrawThemeBackground called: partId=%d stateId=%d rect=[%d,%d,%d,%d",
            iPartId, iStateId,
			pRect ? pRect->left : -1, pRect ? pRect->top : -1, pRect ? pRect->right : -1, pRect ? pRect->bottom : -1);
        if (!uxhooks)
        {
            // Ховер/перерисовка пунктов Immersive-меню приходит ВНЕ bracket'ов
            // WM_PAINT/WM_PRINT: explorer перерисовывает rect'ы пунктов напрямую при
            // движении мыши (LogViewer-5: partId=14 stateId=2 при uxhooks=0 на каждый
            // ховер → системный uxtheme красит непрозрачный HOT-фон темы поверх
            // стекла). Маршрутизируем ТОЛЬКО item-части (14/27) оконного DC любого
            // «стеклянного» попапа из реестра (главный + подменю одновременно —
            // LogViewer-6: однослотовый маркер терял главный попап при открытии
            // подменю → silent-passthrough и непрозрачные кисти на всех пунктах);
            // фоновая part 10 (POPUPBORDERS) остаётся на
            // passthrough — её BLACKNESS на весь клиент могла бы стереть уже
            // нарисованный текст. Маршрутизация ведёт в существующий поток:
            // HOT → immersiveStyle-ветка (тема ImmersiveStart), NORMAL → BLACKNESS.
            const bool glassItemPaint = hdc != nullptr &&
                GlassCore::Menu::MenuHandler::IsGlassMenuPopupHwnd(WindowFromDC(hdc)) &&
                (iPartId == MENU_POPUPITEM || iPartId == MENU_POPUPITEMFOCUSABLE);

            if (!glassItemPaint)
            {
                // Диагностика (LogViewer-*-3/probe-Lite): DTB классифицированного
                // Immersive-меню, пришедший ВНЕ bracket'ов uxhooks и вне item-DC
                // попапа. Тег [GlassCore][UxTheme] подтверждённо видим в каптах;
                // бюджет ограничивает шум. wnd= покажет, оконный ли DC.
                if (GlassCore::Menu::MenuHandler::GetContext().type ==
                    WndCompat::Menu::MenuType::Immersive)
                {
                    static std::atomic<unsigned> s_silentGateLogBudget{ 128 };
                    if (s_silentGateLogBudget.fetch_sub(1, std::memory_order_relaxed) >= 1)
                    {
                        DebugLog(L"[GlassCore][UxTheme] DTB silent-passthrough (uxhooks=0) ctx=Immersive partId=%d stateId=%d wnd=0x%p",
                            iPartId, iStateId, hdc ? WindowFromDC(hdc) : nullptr);
                    }
                }
                const HRESULT originalHr = g_actualDrawThemeBackground(hTheme, hdc, iPartId, iStateId, pRect, pClipRect);
#if defined(_DEBUG)
                DebugDetourHooks::TraceMenuBarThemeResult(L"DTB.original", originalHr);
#endif
                return originalHr;
            }
            // else: fall through — маршрутизация item-части стеклянного попапа
        }
        WCHAR themeClassName[MAX_PATH + 1]{};
        HRESULT hrClass = Shared::ThemeHelper::GetThemeClass(hTheme, themeClassName, MAX_PATH);
        const bool plainMenuClass = SUCCEEDED(hrClass) && _wcsicmp(themeClassName, L"Menu") == 0;

        // Стекло для Immersive-меню (Taskbar ExplorerFrame): explorer рисует такие меню
        // через shell\lib\immersivecontextmenu классами темы ImmersiveStart::Menu /
        // LightMode_ / DarkMode_. Раньше они падали в passthrough, и uxtheme залишал
        // непрозрачный фон (part 14 — пункты, part 10 — весь rect) поверх стекла:
        // «чёрный/белый фон DTB» в тёмном/светлом режимах соответственно (LogViewer-Dark/
        // Lite: CreateSolidBrush 0x2B2B2B / 0xEEEEEE от explorerframe). Эти классы
        // пропускаем только при активной Immersive-сессии меню: фоновые части уходят в
        // BLACKNESS через HandleDrawThemeBackground (стекло под SWCA-blur), HOT /
        // разделитель / чекбоксы / рамка-outline — остаются теме. Без immersiveStyle-
        // корректировок rect'ов (explorer уже передаёт inset-разделители) и без dark-
        // пробы (dark решён классификацией по данным owner'а).
        bool immersiveMenuClass = false;
        if (!plainMenuClass && SUCCEEDED(hrClass)
            && GlassCore::Menu::MenuHandler::GetContext().type == WndCompat::Menu::MenuType::Immersive)
        {
            immersiveMenuClass =
                _wcsicmp(themeClassName, L"ImmersiveStart::Menu") == 0 ||
                _wcsicmp(themeClassName, L"LightMode_ImmersiveStart::Menu") == 0 ||
                _wcsicmp(themeClassName, L"DarkMode_ImmersiveStart::Menu") == 0;
        }

        if (immersiveMenuClass)
        {
            // Маркер верификации фикса (f1f6fad): тег [GlassCore][UxTheme] заведомо
            // ВИДИМ в каптах LogViewer (его же строки «MyDrawThemeBackground called:»
            // присутствуют в Lite-2/Dark-2), тогда как BLACKNESS из HandleDrawThemeBackground
            // идёт под [GlassCore][Menu] и мог скрываться фильтром. handled=1/0 различает:
            // ветка отработала и заблокировала системную заливку (1) vs fallback на
            // оригинальный DTB (0). Бюджет ограничивает шум волны DTB.
            const bool handled = GlassCore::Menu::Rendering::HandleDrawThemeBackground(
                hTheme, hdc, iPartId, iStateId, pRect, pClipRect, g_actualDrawThemeBackground);

            static std::atomic<unsigned> s_immersiveGlassLogBudget{ 512 };
            if (s_immersiveGlassLogBudget.fetch_sub(1, std::memory_order_relaxed) >= 1)
            {
                DebugLog(L"[GlassCore][UxTheme] DTB immersive-glass: class=\"%s\" partId=%d stateId=%d handled=%d",
                    themeClassName, iPartId, iStateId, handled ? 1 : 0);
            }

            if (handled)
            {
#if defined(_DEBUG)
                DebugDetourHooks::TraceMenuBarThemeResult(L"DTB.handled", S_OK);
#endif
                return S_OK;
            }
            const HRESULT originalHr = g_actualDrawThemeBackground(hTheme, hdc, iPartId, iStateId, pRect, pClipRect);
#if defined(_DEBUG)
            DebugDetourHooks::TraceMenuBarThemeResult(L"DTB.original", originalHr);
#endif
            return originalHr;
        }

        if (FAILED(hrClass) || !plainMenuClass)
        {
            // Диагностика «чёрное меню при светлой теме»: какой палитрой uxtheme
            // реально рисуется меню. Срабатывает только при активном uxhooks (сессия
            // menu), вне её — тихий passthrough.
            if (SUCCEEDED(hrClass))
            {
                DebugLog(L"[GlassCore][UxTheme] DTB passthrough: class=\"%s\" partId=%d stateId=%d",
                    themeClassName, iPartId, iStateId);
            }
            const HRESULT originalHr = g_actualDrawThemeBackground(hTheme, hdc, iPartId, iStateId, pRect, pClipRect);
#if defined(_DEBUG)
            DebugDetourHooks::TraceMenuBarThemeResult(L"DTB.original", originalHr);
#endif
            return originalHr;
        }
        if (!pRect || IsRectEmpty(pRect))
        {
            const HRESULT originalHr = g_actualDrawThemeBackground(hTheme, hdc, iPartId, iStateId, pRect, pClipRect);
#if defined(_DEBUG)
            DebugDetourHooks::TraceMenuBarThemeResult(L"DTB.original", originalHr);
#endif
            return originalHr;
        }
        RECT clipRect{};
        CopyRect(&clipRect, pRect);
        if (pClipRect)
            IntersectRect(&clipRect, &clipRect, pClipRect);
        // BWM MyDrawThemeBackground: меню-бар ...
        HMODULE callerModule = DetourGetContainingModule(_ReturnAddress());
        constexpr int kMenuBarBackground = 7;
        constexpr int kMenuBarItem = 8;
        if (callerModule == GetModuleHandleW(L"uxtheme.dll") &&
            (iPartId == kMenuBarBackground ||
                (iPartId == kMenuBarItem && (iStateId == 1 || iStateId == 3 || iStateId == 6))))
        {
#if defined(_DEBUG)
            TraceMenuSurface(L"before-BLACKNESS", hdc, &clipRect);
            const BOOL clearOk =
#endif
            PatBlt(hdc, clipRect.left, clipRect.top,
                clipRect.right - clipRect.left, clipRect.bottom - clipRect.top, BLACKNESS);
#if defined(_DEBUG)
            if (DebugDetourHooks::kMenuBarSurfaceProbe && s_menuBarColorDepth)
                DebugLog(L"[GlassCore][MenuSurfaceProbe] id=%llu BLACKNESS part=%d state=%d ok=%d",
                    s_surfaceEvent, iPartId, iStateId, clearOk);
            TraceMenuSurface(L"after-BLACKNESS", hdc, &clipRect);
#endif
#if defined(_DEBUG)
            DebugDetourHooks::TraceMenuBarThemeResult(L"DTB.handled", S_OK);
#endif
            return S_OK;
        }
        COLORREF color{ DWMWA_COLOR_NONE }, expectedColor{ 0 };
        if (
            SUCCEEDED(GetThemeColor(hTheme, MENU_POPUPITEM, 0, TMT_TEXTCOLOR, &color)) &&
            SUCCEEDED(GetThemeColor(
                wil::unique_htheme{ OpenThemeData(nullptr, L"DarkMode::Menu") }.get(),
                MENU_POPUPITEM, 0, TMT_TEXTCOLOR, &expectedColor)) &&
            color == expectedColor
            )
        {
            GlassCore::Menu::MenuHandler::SetDarkMode(true);
        }
        else
        {
            GlassCore::Menu::MenuHandler::SetDarkMode(false);
        }
        GlassCore::Menu::MenuHandler::SetUseUxTheme(true);
        const auto& ctx = GlassCore::Menu::MenuHandler::GetContext();

        // Immersive стиль — корректировки и HOT highlight
        if (ctx.immersiveStyle)
        {
            constexpr int immersiveContextMenuSeparatorPadding = 8;
            RECT clipBoxRect{};
            GetClipBox(hdc, &clipBoxRect);

            if (iPartId == MENU_POPUPSEPARATOR)
                SetRect(const_cast<LPRECT>(pRect),
                    clipBoxRect.left + immersiveContextMenuSeparatorPadding, pRect->top,
                    clipBoxRect.right - immersiveContextMenuSeparatorPadding, pRect->bottom);

            if (iPartId == MENU_POPUPCHECK)
                OffsetRect(const_cast<LPRECT>(pRect),
                    clipBoxRect.left + immersiveContextMenuSeparatorPadding - pRect->left, 0);

            if (iPartId == MENU_POPUPCHECKBACKGROUND)
            {
#if defined(_DEBUG)
                DebugDetourHooks::TraceMenuBarThemeResult(L"DTB.handled", S_OK);
#endif
                return S_OK;
            }

            // Паритет BWM/TF: ImmersiveStart HOT только без EnableCustomRendering;
            // иначе MenuRendering рисует hot_color из Menu\Hot\LightMode_Color / DarkMode_Color.
            if ((iPartId == MENU_POPUPITEM || iPartId == MENU_POPUPITEMFOCUSABLE) &&
                iStateId == MPI_HOT &&
                !ctx.customRendering.enable)
            {
                const wchar_t* themeClass = ctx.useDarkMode
                    ? L"DarkMode_ImmersiveStart::Menu"
                    : L"LightMode_ImmersiveStart::Menu";
                wil::unique_htheme immTheme{ OpenThemeData(nullptr, themeClass) };
                if (!immTheme)
                {
                    const HRESULT originalHr = g_actualDrawThemeBackground(hTheme, hdc, iPartId, iStateId, pRect, pClipRect);
#if defined(_DEBUG)
                    DebugDetourHooks::TraceMenuBarThemeResult(L"DTB.original", originalHr);
#endif
                    return originalHr;
                }

                DebugLog(L"[GlassCore][UxTheme] DTB: ImmersiveStart HOT partId=%d dark=%d", iPartId, ctx.useDarkMode);
                g_actualDrawThemeBackground(immTheme.get(), hdc, iPartId, iStateId, pRect, pClipRect);
#if defined(_DEBUG)
                DebugDetourHooks::TraceMenuBarThemeResult(L"DTB.handled", S_OK);
#endif
                return S_OK;
            }
        }

        // Делегируем в MenuRendering
        if (GlassCore::Menu::Rendering::HandleDrawThemeBackground(
            hTheme, hdc, iPartId, iStateId, pRect, pClipRect, g_actualDrawThemeBackground))
        {
#if defined(_DEBUG)
            DebugDetourHooks::TraceMenuBarThemeResult(L"DTB.handled", S_OK);
#endif
            return S_OK;
        }

        const HRESULT originalHr = g_actualDrawThemeBackground(hTheme, hdc, iPartId, iStateId, pRect, pClipRect);
#if defined(_DEBUG)
        DebugDetourHooks::TraceMenuBarThemeResult(L"DTB.original", originalHr);
#endif
        return originalHr;
    }

    // Не вешается: тело через DrawThemeTextEx затирает Glow. Текст идёт в MyDrawTextExW / MyExtTextOutW.
    HRESULT WINAPI MyDrawThemeText(
        HTHEME hTheme, HDC hdc, int iPartId, int iStateId,
        LPCWSTR pszText, int cchText, DWORD dwTextFlags, DWORD dwTextFlags2,
        LPCRECT pRect)
    {
        HMODULE callerModule = DetourGetContainingModule(_ReturnAddress());
        HMODULE uxtheme = GetModuleHandleW(L"uxtheme.dll");

        if (callerModule != uxtheme)
        {
            return g_actualDrawThemeText(hTheme, hdc, iPartId, iStateId, pszText, cchText, dwTextFlags, dwTextFlags2, pRect);
        }

        bool uxhooks = GlassCore::Menu::MenuHandler::IsUxHooksEnabled();
        if (!uxhooks)
        {
            return g_actualDrawThemeText(hTheme, hdc, iPartId, iStateId, pszText, cchText, dwTextFlags, dwTextFlags2, pRect);
        }

        WCHAR themeClassName[MAX_PATH + 1]{};
        HRESULT hrClass = Shared::ThemeHelper::GetThemeClass(hTheme, themeClassName, MAX_PATH);
        if (FAILED(hrClass))
        {
            return g_actualDrawThemeText(hTheme, hdc, iPartId, iStateId, pszText, cchText, dwTextFlags, dwTextFlags2, pRect);
        }

        if (_wcsicmp(themeClassName, L"Menu") != 0)
        {
            return g_actualDrawThemeText(hTheme, hdc, iPartId, iStateId, pszText, cchText, dwTextFlags, dwTextFlags2, pRect);
        }

        if (!pRect || IsRectEmpty(pRect))
        {
            return g_actualDrawThemeText(hTheme, hdc, iPartId, iStateId, pszText, cchText, dwTextFlags, dwTextFlags2, pRect);
        }

        thread_local bool inside = false;
        if (inside)
        {
            return g_actualDrawThemeText(hTheme, hdc, iPartId, iStateId, pszText, cchText, dwTextFlags, dwTextFlags2, pRect);
        }

        inside = true;
        auto restore = wil::scope_exit([&] { inside = false; });
        DebugLog(L"[GlassCore][UxTheme] MyDrawThemeText pszText=%s", pszText);
        RECT rc = *pRect;
        DTTOPTS opts{ sizeof(DTTOPTS), DTT_COMPOSITED };
        return GlassCore::Text::DrawThemeContent(
            hdc, rc, nullptr, nullptr, 0,
            [&](HDC memDC, HPAINTBUFFER, RGBQUAD*, int)
            {
                DrawThemeTextEx(hTheme, memDC, iPartId, iStateId,
                    pszText, cchText, dwTextFlags, &rc, &opts);
            });
    }

    // DrawThemeTextEx: перенесено из ImmersiveHooks — shell32 + owner-draw, подмена на DrawThemeText.
    HRESULT WINAPI MyDrawThemeTextEx(
        HTHEME hTheme,
        HDC hdc,
        int iPartId,
        int iStateId,
        LPCWSTR pszText,
        int cchText,
        DWORD dwTextFlags,
        LPRECT pRect,
        const DTTOPTS* pOptions)
    {
        auto orig = g_actualDrawThemeTextEx;
        if (!orig)
        {
            return DrawThemeTextEx(
                hTheme, hdc, iPartId, iStateId, pszText, cchText, dwTextFlags, pRect, pOptions);
        }

        const HMODULE hShell32 = GetModuleHandleW(L"shell32.dll");
        if (!hShell32 || DetourGetContainingModule(_ReturnAddress()) != hShell32)
        {
            return orig(
                hTheme, hdc, iPartId, iStateId, pszText, cchText, dwTextFlags, pRect, pOptions);
        }

        bool uxhooks = GlassCore::Menu::MenuHandler::IsUxHooksEnabled();
        if (!uxhooks)
        {
            return orig(hTheme, hdc, iPartId, iStateId, pszText, cchText, dwTextFlags, pRect, pOptions);
        }

        WCHAR themeClassName[MAX_PATH + 1]{};
        HRESULT hrClass = Shared::ThemeHelper::GetThemeClass(hTheme, themeClassName, MAX_PATH);
        if (FAILED(hrClass))
        {
            return orig(hTheme, hdc, iPartId, iStateId, pszText, cchText, dwTextFlags, pRect, pOptions);
        }

        if (_wcsicmp(themeClassName, L"Menu") != 0)
        {
            return orig(hTheme, hdc, iPartId, iStateId, pszText, cchText, dwTextFlags, pRect, pOptions);
        }

        if (!GlassCore::Menu::IsInsideOwnerDraw())
        {
            return orig(hTheme, hdc, iPartId, iStateId, pszText, cchText, dwTextFlags, pRect, pOptions);
        }

        if (!pRect || IsRectEmpty(pRect))
        {
            return orig(
                hTheme, hdc, iPartId, iStateId, pszText, cchText, dwTextFlags, pRect, pOptions);
        }

        DTTOPTS defaultOpts{};
        defaultOpts.dwSize = sizeof(DTTOPTS);
        const DTTOPTS* effective = pOptions ? pOptions : &defaultOpts;
        DTTOPTS work = *effective;
        if (work.dwSize < sizeof(DTTOPTS))
            work.dwSize = sizeof(DTTOPTS);

        if (work.dwFlags & DTT_CALCRECT)
        {
            return orig(
                hTheme, hdc, iPartId, iStateId, pszText, cchText, dwTextFlags, pRect, &work);
        }

        const bool saved = SaveDC(hdc) != 0;
        if (work.dwFlags & DTT_TEXTCOLOR)
            SetTextColor(hdc, work.crText);
        if (work.dwFlags & DTT_COMPOSITED)
            SetBkMode(hdc, TRANSPARENT);

        const HRESULT hr = DrawThemeText(
            hTheme,
            hdc,
            iPartId,
            iStateId,
            pszText,
            cchText,
            dwTextFlags,
            0,
            pRect);
        if (saved)
            RestoreDC(hdc, -1);
        return hr;
    }

    // ============================================================
    // MyExtTextOutW — NT-меню: popup (MN_GETHMENU) и меню-бар (BWM MenuBar::WorkExtTextOutW).
    //
    // HWND: thread_local сессия (NCACTIVATE/UAH) или WindowFromDC(hdc) при отрисовке из WM_NCPAINT.
    // Меню-бар: GetMenuBarInfo + GetMenu + MenuItemFromPoint + thread_local olditem.
    // UxTheme + ETO_OPAQUE: PatBlt BLACKNESS (как BWM MenuBar ветка).
    //
    // Guard: реентерантность DrawTextWithAlpha → ExtTextOutW.
    // ============================================================

    BOOL WINAPI MyExtTextOutW(
        HDC hdc,
        int x,
        int y,
        UINT options,
        const RECT* lprect,
        LPCWSTR lpString,
        UINT c,
        const INT* lpDx)
    {
        HMODULE callerModule = DetourGetContainingModule(_ReturnAddress());
        HMODULE hUser32 = GetModuleHandleW(L"user32.dll");
        HMODULE hUxTheme = GetModuleHandleW(L"uxtheme.dll");

        if (callerModule == hUxTheme && options == ETO_OPAQUE && lprect)
        {
            PatBlt(hdc, lprect->left, lprect->top,
                lprect->right - lprect->left, lprect->bottom - lprect->top, BLACKNESS);
            return TRUE;
        }

        if (callerModule != hUser32)
            return g_actualExtTextOutW(hdc, x, y, options, lprect, lpString, c, lpDx);

        if (options)
            return g_actualExtTextOutW(hdc, x, y, options, lprect, lpString, c, lpDx);

        thread_local bool inside = false;
        if (inside)
            return g_actualExtTextOutW(hdc, x, y, options, lprect, lpString, c, lpDx);

        // Сессия из WM_NCACTIVATE / UAH; иначе BWM: HWND из DC (WM_NCPAINT без UAH).
        HWND hWnd = Hooks::UxThemeHooks::GetCurrentMenuHwnd();
        if (!hWnd && hdc)
            hWnd = WindowFromDC(hdc);
        if (!hWnd)
            return g_actualExtTextOutW(hdc, x, y, options, lprect, lpString, c, lpDx);

        const bool retOnlyBackground =
            (c == 0 || (c == 1 && lpString && static_cast<int>(lpString[0]) == 0x20));

        inside = true;
        auto restoreGuard = wil::scope_exit([&] { inside = false; });

        // ── Меню-бар (окно-владелец): зеркало BWM MenuBar::WorkExtTextOutW ──
        MENUBARINFO mbi{ sizeof(mbi) };
        if (GetMenuBarInfo(hWnd, OBJID_MENU, 0, &mbi))
        {
            RECT client{};
            client.right = mbi.rcBar.right - mbi.rcBar.left;
            client.bottom = mbi.rcBar.bottom - mbi.rcBar.top;

            POINT ptScreen{};
            GetCursorPos(&ptScreen);
            HMENU menu = GetMenu(hWnd);
            if (!menu)
                return g_actualExtTextOutW(hdc, x, y, options, lprect, lpString, c, lpDx);

            int menuitem = MenuItemFromPoint(hWnd, menu, ptScreen);

            thread_local HWND s_menuBarEtioOwner{};
            thread_local int s_menuBarOldItem{ -1 };
            if (s_menuBarEtioOwner != hWnd)
            {
                s_menuBarEtioOwner = hWnd;
                s_menuBarOldItem = -1;
            }

            RECT rcItem{};
            COLORREF color = GetBkColor(hdc);

            if (menuitem > -1)
            {
                if (color == GetSysColor(COLOR_HIGHLIGHT))
                    GetMenuItemRect(hWnd, menu, menuitem, &rcItem);
                else if (s_menuBarOldItem >= 0)
                    GetMenuItemRect(hWnd, menu, s_menuBarOldItem, &rcItem);
                else
                    GetMenuItemRect(hWnd, menu, menuitem, &rcItem);
                client.right = rcItem.right - rcItem.left;
            }
            else if (s_menuBarOldItem > -1)
            {
                GetMenuItemRect(hWnd, menu, s_menuBarOldItem, &rcItem);
                client.right = rcItem.right - rcItem.left;
            }

            s_menuBarOldItem = menuitem;

            if (color == GetSysColor(COLOR_HIGHLIGHT))
            {
                wil::unique_hbrush brush{ Shared::WinApiUtils::CreateSolidColorBrushWithAlpha(color, 255) };
                if (brush)
                    FillRect(hdc, &client, brush.get());
            }
            else
            {
                PatBlt(hdc, client.left, client.top,
                    client.right - client.left, client.bottom - client.top, BLACKNESS);
            }

            if (retOnlyBackground)
                return TRUE;

            if (c > 0 && !lpString)
                return g_actualExtTextOutW(hdc, x, y, options, lprect, lpString, c, lpDx);

            client.left = x;
            client.top = y;
            int drawResult = 0;
            return !FAILED(GlassCore::Text::DrawTextWithAlpha(
                hdc, lpString, static_cast<int>(c), &client, GetTextAlign(hdc), drawResult));
        }

        // ── Классическое popup-меню (#32768): MN_GETHMENU ──
        HMENU popupMenu{ reinterpret_cast<HMENU>(SendMessageW(hWnd, MN_GETHMENU, 0, 0)) };
        if (!popupMenu)
            return g_actualExtTextOutW(hdc, x, y, options, lprect, lpString, c, lpDx);

        POINT ptScreen{};
        GetCursorPos(&ptScreen);
        int menuitem = MenuItemFromPoint(hWnd, popupMenu, ptScreen);

        RECT rcItem{};
        COLORREF color = GetBkColor(hdc);

        if (menuitem > -1 && color == GetSysColor(COLOR_HIGHLIGHT))
            GetMenuItemRect(hWnd, popupMenu, menuitem, &rcItem);
        else
            GetMenuItemRect(hWnd, popupMenu, 0, &rcItem);

        RECT client{};
        CopyRect(&client, &rcItem);
        OffsetRect(&client, -client.left, -client.top);

        if (!color || color == GetSysColor(COLOR_WINDOW) || color == GetSysColor(COLOR_BTNFACE))
        {
            PatBlt(hdc, client.left, client.top,
                client.right - client.left, client.bottom - client.top, BLACKNESS);
        }
        else
        {
            wil::unique_hbrush brush{ Shared::WinApiUtils::CreateSolidColorBrushWithAlpha(color, 255) };
            if (brush)
                FillRect(hdc, &client, brush.get());
        }

        if (retOnlyBackground)
            return TRUE;

        if (c > 0 && !lpString)
            return g_actualExtTextOutW(hdc, x, y, options, lprect, lpString, c, lpDx);

        client.left = x;
        client.top = y;
        int drawResult = 0;
        return !FAILED(GlassCore::Text::DrawTextWithAlpha(
            hdc, lpString, static_cast<int>(c), &client, GetTextAlign(hdc), drawResult));
    }

    BOOL WINAPI MyStretchBlt(
        HDC hdcDest,
        int xDest,
        int yDest,
        int wDest,
        int hDest,
        HDC hdcSrc,
        int xSrc,
        int ySrc,
        int wSrc,
        int hSrc,
        DWORD rop)
    {
        auto orig = g_uxThemeDispatcher.GetOrg<UTHK_STRETCHBLT, decltype(&MyStretchBlt)>();
        if (!orig)
        {
            return StretchBlt(
                hdcDest, xDest, yDest, wDest, hDest,
                hdcSrc, xSrc, ySrc, wSrc, hSrc, rop);
        }

        if (!GlassCore::Menu::MenuHandler::IsUxHooksEnabled()
            || !wSrc || !hSrc || !wDest || !hDest
            || DetourGetContainingModule(_ReturnAddress()) != GetModuleHandleW(L"uxtheme.dll"))
        {
            return orig(
                hdcDest, xDest, yDest, wDest, hDest,
                hdcSrc, xSrc, ySrc, wSrc, hSrc, rop);
        }

        auto hBitmap = reinterpret_cast<HBITMAP>(GetCurrentObject(hdcSrc, OBJ_BITMAP));

        // LogViewer-8 round 2: uxtheme blit'ит тайлы пунктов меню-бара (белый фон +
        // текст в memory DC) — этот лог делает StretchBlt-путь видимым в капте
        // (BitBlt-путь ловит DDH_MenuBarBackgroundProbe). Печатается только при
        // прошедших гейтах (uxhooks + caller==uxtheme + ненулевые размеры).
        DebugLog(L"[GlassCore][UxTheme] StretchBlt uxtheme: dst=0x%p (%d,%d %dx%d) src=0x%p (%d,%d %dx%d) rop=0x%08X",
            hdcDest, xDest, yDest, wDest, hDest,
            hdcSrc, xSrc, ySrc, wSrc, hSrc, rop);

        GlassCore::GdiUtils::BitmapAlphaPrepareOptions opts{};
        const auto& removal = GlassCore::Menu::MenuHandler::GetContext().iconBackgroundColorRemoval;
        if (removal.enable)
        {
            opts.chromaKey = true;
            opts.chromaColor = Shared::ColorUtils::ARGBToCOLORREF(removal.colorTreatAsTransparent);
            opts.chromaThreshold = static_cast<BYTE>(removal.colorTreatAsTransparentThreshold);
        }

        wil::unique_hbitmap converted{};
        if (!GlassCore::GdiUtils::PrepareBitmapForAlphaBlend(hBitmap, converted, opts))
        {
            return orig(
                hdcDest, xDest, yDest, wDest, hDest,
                hdcSrc, xSrc, ySrc, wSrc, hSrc, rop);
        }

        const HGDIOBJ previous = SelectObject(hdcSrc, hBitmap);
        auto restoreBitmap = wil::scope_exit([&]
        {
            if (previous)
                SelectObject(hdcSrc, previous);
        });

        BLENDFUNCTION blend{ AC_SRC_OVER, 0, 255, AC_SRC_ALPHA };
        if (!GdiAlphaBlend(
            hdcDest, xDest, yDest, wDest, hDest,
            hdcSrc, xSrc, ySrc, wSrc, hSrc, blend))
        {
            return orig(
                hdcDest, xDest, yDest, wDest, hDest,
                hdcSrc, xSrc, ySrc, wSrc, hSrc, rop);
        }

        return TRUE;
    }

    HRESULT WINAPI MyDwmSetWindowAttribute(
        HWND hwnd,
        DWORD dwAttribute,
        LPCVOID pvAttribute,
        DWORD cbAttribute)
    {
        const auto& border = GlassCore::Menu::MenuHandler::GetContext().border;
        COLORREF color{
            RGB(
                (border.color >> 16) & 0xFF,
                (border.color >> 8) & 0xFF,
                border.color & 0xFF) };

        if (GlassCore::Menu::MenuHandler::IsUxHooksEnabled() && Shared::MenuUtils::IsPopupMenu(hwnd))
        {
            if (dwAttribute == DWMWA_WINDOW_CORNER_PREFERENCE)
            {
                if (border.cornerType != DWMWCP_DEFAULT)
                    pvAttribute = &border.cornerType;
            }

            if (dwAttribute == DWMWA_BORDER_COLOR)
            {
                if (border.colorUseNone)
                {
                    color = DWMWA_COLOR_NONE;
                    pvAttribute = &color;
                }
                else if (!border.colorUseDefault)
                {
                    pvAttribute = &color;
                }
            }
        }

        return g_uxThemeDispatcher.GetOrg<UTHK_DWMSETWINDOWATTRIBUTE, decltype(&MyDwmSetWindowAttribute)>()(
            hwnd, dwAttribute, pvAttribute, cbAttribute);
    }

    int WINAPI MyDrawTextExW(
        HDC hdc,
        LPWSTR lpchText,
        int cchText,
        LPRECT lprc,
        UINT format,
        LPDRAWTEXTPARAMS lpdtp)
    {
#if defined(_DEBUG)
        const bool traceSurface = DebugDetourHooks::kMenuBarSurfaceProbe
            && s_menuBarColorDepth && lprc && !(format & DT_CALCRECT);
        RECT surfaceRect{};
        if (traceSurface)
        {
            surfaceRect = *lprc;
            DebugLog(L"[GlassCore][MenuSurfaceProbe] id=%llu TEXT flags=0x%X count=%d dtp=%p",
                s_surfaceEvent, format, cchText, lpdtp);
            TraceMenuSurface(L"before-text-hook", hdc, &surfaceRect);
        }
        auto traceSurfaceExit = wil::scope_exit([&] {
            if (traceSurface) TraceMenuSurface(L"after-text-hook", hdc, &surfaceRect);
        });
#endif
        auto orig = g_uxThemeDispatcher.GetOrg<UTHK_DRAWTEXTEXW, decltype(&DrawTextExW)>();
        if (!orig)
            return DrawTextExW(hdc, lpchText, cchText, lprc, format, lpdtp);
        // Measurement must keep the caller's font, RECT and DRAWTEXTPARAMS contract.
        // Do not allocate a paint buffer or run Glow for DT_CALCRECT.
        if (format & DT_CALCRECT)
            return orig(hdc, lpchText, cchText, lprc, format, lpdtp);
        if (!GlassCore::Menu::MenuHandler::IsUxHooksEnabled())
            return orig(hdc, lpchText, cchText, lprc, format, lpdtp);
        if (lpdtp)
            return orig(hdc, lpchText, cchText, lprc, format, lpdtp);
        
        LOGFONTW lfMenu{};
        wil::unique_hfont hMenuFont;
        if (SUCCEEDED(GetThemeSysFont(static_cast<HTHEME>(nullptr), TMT_MENUFONT, &lfMenu)))
        {
            if (HFONT h = CreateFontIndirectW(&lfMenu))
                hMenuFont.reset(h);
        }

        HGDIOBJ const oldGdi = hMenuFont ? SelectObject(hdc, hMenuFont.get()) : nullptr;
        // Сначала вернуть прежний объект в DC, затем unique_hfont сделает DeleteObject (нельзя удалять шрифт, пока выбран в HDC).
        auto restoreGdi = wil::scope_exit([&] {
            if (oldGdi)
                SelectObject(hdc, oldGdi);
        });
        // hdc в логе (LogViewer-8 round 2): коррелировать целевой DC текста с
        // memory-DC белых тайлов uxtheme (FillRect/BitBlt-логи зонда).
        // Round 3 (LogViewer-9): хендлы DC переиспользуются между вызовами
        // (один и тот же hdc успевает быть DC Button'а, потом Static'а, потом
        // тайла меню), поэтому корреляция только по hdc ненадёжна —
        // WindowFromDC валидна строго внутри одного вызова, а dcSize отличает
        // тайл (29×15 и т.п.) от поверхности окна (меню-бар ~404×327).
        {
            HWND const hTextWin = WindowFromDC(hdc);
            wchar_t clsBuf[96] = L"-";
            if (hTextWin && !GetClassNameW(hTextWin, clsBuf, 95))
                wcscpy_s(clsBuf, L"?");
            BITMAP bm{};
            BOOL const hasSurface = GetObjectW(hdc, sizeof(bm), &bm) != 0;
            DebugLog(
                L"[GlassCore][UxThemeHooks] MyDrawTextExW lpchText=%s hdc=0x%p "
                L"hdcWin=%p cls=\"%s\" dcSize=%dx%d",
                lpchText, hdc, hTextWin, clsBuf,
                hasSurface ? bm.bmWidth : -1,
                hasSurface ? bm.bmHeight : -1);
        }
        int result = 0;
        if (!FAILED(GlassCore::Text::DrawTextWithAlpha(
                hdc, lpchText, cchText, lprc, format, result)))
            return result;
        return orig(hdc, lpchText, cchText, lprc, format, lpdtp);
    }

}