#include "SharedPch.h"
#include <Helpers/SwcaBackdrop.h>
#include <RootSwcaRegistryQuery.h>
#include <EffectTypeQuery.h>
#include <Helpers/DwmGlassOpacity.h>
#include <Helpers/RegHelper.h>
#include <Helpers/SystemHelper.h>
#include <Helpers/WinApiUtils.h>
#include <RootBackdropPolicy.h>
#include <RootPolicyQuery.h>
#include <RootSwcaRegistryQuery.h>
#include <Helpers/ThemeHelper.h>
#include <GlassMessages.h>


#include <atomic>
#include <cstdint>
#include <mutex>
#include <string>
#include <optional>
#include <string_view>
#include <unordered_map>
#include <unordered_set>

#pragma comment(lib, "dwmapi.lib")

namespace Shared::SwcaBackdrop
{
    namespace
    {
        enum class ACCENT_STATE : DWORD
        {
            ACCENT_DISABLED = 0,
            ACCENT_ENABLE_GRADIENT = 1,
            ACCENT_ENABLE_TRANSPARENTGRADIENT = 2,
            ACCENT_ENABLE_BLURBEHIND = 3,
            ACCENT_ENABLE_ACRYLICBLURBEHIND = 4,
            ACCENT_ENABLE_HOSTBACKDROP = 5,
        };

        struct ACCENT_POLICY
        {
            DWORD AccentState;
            DWORD AccentFlags;
            DWORD dwGradientColor;
            DWORD dwAnimationId;
        };

        struct WINDOWCOMPOSITIONATTRIBUTEDATA
        {
            DWORD  dwAttribute;
            PVOID  pvData;
            SIZE_T cbData;
        };

        using FnSWCA = BOOL(WINAPI*)(HWND, WINDOWCOMPOSITIONATTRIBUTEDATA*);

        [[nodiscard]] FnSWCA ResolveSWCA() noexcept
        {
            static FnSWCA fn = reinterpret_cast<FnSWCA>(
                GetProcAddress(GetModuleHandleW(L"user32.dll"), "SetWindowCompositionAttribute"));
            return fn;
        }

        [[nodiscard]] FnSWCA ResolveGWCA() noexcept
        {
            static FnSWCA fn = reinterpret_cast<FnSWCA>(
                GetProcAddress(GetModuleHandleW(L"user32.dll"), "GetWindowCompositionAttribute"));
            return fn;
        }

        [[nodiscard]] DWORD GetWindowsBuildNumber() noexcept
        {
            static DWORD build = 0;
            if (build)
                return build;
            HMODULE hMod = GetModuleHandleW(L"ntdll.dll");
            if (!hMod)
                return 0;
            using RtlGetVersionPtr = LONG(WINAPI*)(PRTL_OSVERSIONINFOW);
            auto fn = reinterpret_cast<RtlGetVersionPtr>(GetProcAddress(hMod, "RtlGetVersion"));
            if (!fn)
                return 0;
            RTL_OSVERSIONINFOW ver{};
            ver.dwOSVersionInfoSize = sizeof(ver);
            if (fn(&ver) == 0)
                build = ver.dwBuildNumber;
            return build;
        }

        void DwmMakeWindowTransparent(HWND hwnd, BOOL enable) noexcept
        {
            DWM_BLURBEHIND bb{};
            bb.dwFlags = DWM_BB_ENABLE | (enable ? (DWM_BB_BLURREGION | DWM_BB_TRANSITIONONMAXIMIZED) : 0);
            bb.fEnable = enable;
            bb.hRgnBlur = CreateRectRgn(0, 0, -1, -1);
            DwmEnableBlurBehindWindow(hwnd, &bb);
            DeleteObject(bb.hRgnBlur);
        }

        void ApplyBorderEffect(
            HWND hWnd,
            bool /*darkMode*/,
            bool colorUseNone,
            bool colorUseDefault,
            DWORD borderColorArgb,
            DWM_WINDOW_CORNER_PREFERENCE cornerType) noexcept
        {
            if (Shared::SystemHelper::g_buildNumber >= 22000)
            {
                DwmSetWindowAttribute(
                    hWnd,
                    DWMWA_WINDOW_CORNER_PREFERENCE,
                    &cornerType,
                    sizeof(cornerType));
            }

            if (Shared::SystemHelper::g_buildNumber >= 22000)
            {
                if (colorUseNone)
                {
                    COLORREF noColor = DWMWA_COLOR_NONE;
                    DwmSetWindowAttribute(hWnd, DWMWA_BORDER_COLOR, &noColor, sizeof(noColor));
                }
                else if (!colorUseDefault)
                {
                    COLORREF cr = RGB(
                        (borderColorArgb >> 16) & 0xFF,
                        (borderColorArgb >> 8) & 0xFF,
                        borderColorArgb & 0xFF);
                    DwmSetWindowAttribute(hWnd, DWMWA_BORDER_COLOR, &cr, sizeof(cr));
                }
                else
                {
                    COLORREF defColor = DWMWA_COLOR_DEFAULT;
                    DwmSetWindowAttribute(hWnd, DWMWA_BORDER_COLOR, &defColor, sizeof(defColor));
                }
            }
        }

        // Как BWM EffectHelper::ACCENT_FLAG — маска рамки для dropShadow.
        constexpr DWORD kAccentBorderAll =
            (1u << 5) | (1u << 6) | (1u << 7) | (1u << 8);
        // GRADIENT_COLOR и MODERN_ACRYLIC_RECIPE в BWM совпадают по биту (1<<1).
        constexpr DWORD kAccentGradientOrModernRecipe = (1u << 1);
        // DwmpUpdateAccentBlurRect (dwmapi.dll ordinal 159) — клиппинг SWCA-бэкдропа
        // по видимым границам DWMWA_EXTENDED_FRAME_BOUNDS на Win10 (<22000).
        // В udwm.dll CAccent проверяет именно бит 1<<9 (0x200 = ACCENT_ENABLE_BLUR_RECT)
        // без лишних битов 0x400|0x800 (которые в маске 0xE00 ломали заливку eff=1/2).
        constexpr DWORD kAccentEnableBlurRect = (1u << 9);
        constexpr DWORD kWcaAccentPolicy = 19u;
        constexpr wchar_t kWin10BlurRectActiveProp[]       = L"GlassPlatform.Win10AccentBlurRect";
        constexpr wchar_t kWin10FrameInsetsProp[]          = L"GlassPlatform.Win10FrameInsets";
        constexpr wchar_t kWin10InSizeMoveProp[]           = L"GlassPlatform.Win10InSizeMove";
        constexpr wchar_t kWin10InAcrylicKickProp[]        = L"GlassPlatform.Win10InAcrylicKick";
        constexpr wchar_t kWin10AcrylicHeightShrunkProp[]  = L"GlassPlatform.Win10AcrylicHeightShrunk";
        std::atomic<unsigned> g_win10KickSuppressedCount{ 0 };

        // Win11 (>=22000) SWCA acrylic: caption/NC заголовка.
        constexpr DWORD    kDwmwaCaptionColor    = 35u;
        constexpr COLORREF kDwmColorNone         = 0xFFFFFFFEu; // DWMWA_COLOR_NONE
        constexpr COLORREF kDwmColorDefault      = 0xFFFFFFFFu; // DWMWA_COLOR_DEFAULT
        // Заголовок на Win11 для SWCA ET4/5: caption NONE + blur-behind + extend.
        // Это не пользовательская настройка, отдельного ключа реестра нет.
        constexpr DWORD    kWin11AcrylicTitlebarMode = 3u;
        constexpr wchar_t  kWin11AcrylicTitlebarModeProp[] =
            L"GlassPlatform.Win11AcrylicTitlebarMode";

        // SWCA-тинт: интерполяция active↔inactive (Win11 ET 4/5, Win10 ET 2/3/4).
        constexpr wchar_t kSwcaTintActiveProp[]     = L"GlassPlatform.SwcaTintActive";
        constexpr wchar_t kSwcaTintFromProp[]       = L"GlassPlatform.SwcaTintFrom";
        constexpr wchar_t kSwcaTintToProp[]         = L"GlassPlatform.SwcaTintTo";
        constexpr wchar_t kSwcaTintStateProp[]      = L"GlassPlatform.SwcaTintState";
        constexpr wchar_t kSwcaTintFlagsProp[]      = L"GlassPlatform.SwcaTintFlags";
        constexpr wchar_t kSwcaTintStartProp[]      = L"GlassPlatform.SwcaTintStart";
        constexpr wchar_t kSwcaTintDurationProp[]         = L"GlassPlatform.SwcaTintDuration";
        constexpr wchar_t kSwcaTintTickCountProp[]        = L"GlassPlatform.SwcaTintTickCount";
        // Win10 (<22000): однократный маркер обработки заголовка (вариант 2 —
        // цикл SWP_HIDEWINDOW → SWCA → SWP_SHOWWINDOW для окон, открытых до старта платформы).
        constexpr wchar_t kWin10NcPolicyRefreshedProp[]       = L"GlassPlatform.Win10TitlebarRefreshed3";
        constexpr wchar_t kWin10NcPolicyRefreshedLegacyProp[] = L"GlassPlatform.Win10NcPolicyRefreshed2";

        // Последний применённый тинт SWCA-акрила. GetWindowCompositionAttribute
        // не отдаёт accent policy для части окон (напр. class="#32770"),
        // поэтому кэш на property — независимый источник "from" для анимации.
        constexpr wchar_t kSwcaLastTintProp[]      = L"GlassPlatform.SwcaTintLast";
        constexpr wchar_t kSwcaTintCachedProp[]    = L"GlassPlatform.SwcaTintCached";
        // Последний применённый AccentState: смена ET (3 <-> 4) меняет состояние accent
        // при том же тинте, и без толчка Win10 показывает материал от прошлого ET.
        constexpr wchar_t kSwcaLastStateProp[]     = L"GlassPlatform.SwcaStateLast";
        // Акрил на этом окне уже инициализировался (один раз за время жизни окна):
        // повторные переходы в акрил не должны ждать DwmFlush (на VM это сотни мс).
        constexpr wchar_t kWin10AcrylicEverProp[] = L"GlassPlatform.Win10AcrylicEver";
        // AccentFlags последнего успешного SetWindowCompositionAttribute: на Win10
        // анимация ET3 должна сохранять blur-rect (0x200) и флаги border (dropShadow).
        constexpr wchar_t kSwcaAppliedFlagsProp[]  = L"GlassPlatform.SwcaTintAppliedFlags";

        // Пользовательская настройка длительности/включения анимации (Root, не per-state:
        // переход active↔inactive один и тот же для обоих состояний).
        constexpr wchar_t kSwcaTintAnimationValueName[] = L"StateTintAnimation";
        constexpr wchar_t kSwcaTintDurationValueName[]  = L"StateTintAnimationDuration";
        constexpr UINT    kSwcaTintDefaultDurationMs     = 200u;
        constexpr UINT    kSwcaTintTickMs                = 15u;
        // Win10 Acrylic: чередуем h ↔ h-1 (1 вызов SetWindowPos на кадр вместо 2);
        // шаг таймера 25 мс (~8 кадров за 200 мс на GPU, без лишнего простоя на VM).
        constexpr UINT    kWin10AcrylicTintTickMs        = 25u;

        [[nodiscard]] bool ReadCachedWin10FrameInsets(HWND hwnd, LONG& left, LONG& right, LONG& bottom) noexcept
        {
            const uintptr_t packed = reinterpret_cast<uintptr_t>(GetPropW(hwnd, kWin10FrameInsetsProp));
            if ((packed & (static_cast<uintptr_t>(1u) << 24)) == 0u)
                return false;
            left   = static_cast<LONG>(packed & 0xFFu);
            right  = static_cast<LONG>((packed >> 8) & 0xFFu);
            bottom = static_cast<LONG>((packed >> 16) & 0xFFu);
            return true;
        }

        void WriteCachedWin10FrameInsets(HWND hwnd, LONG left, LONG right, LONG bottom) noexcept
        {
            const uintptr_t packed =
                (static_cast<uintptr_t>(left & 0xFF))
                | (static_cast<uintptr_t>(right & 0xFF) << 8)
                | (static_cast<uintptr_t>(bottom & 0xFF) << 16)
                | (static_cast<uintptr_t>(1u) << 24);
            SetPropW(hwnd, kWin10FrameInsetsProp, reinterpret_cast<HANDLE>(packed));
        }

        using FnDwmpUpdateAccentBlurRect = HRESULT(WINAPI*)(HWND, const RECT*);

        [[nodiscard]] FnDwmpUpdateAccentBlurRect ResolveDwmpUpdateAccentBlurRect() noexcept
        {
            static FnDwmpUpdateAccentBlurRect fn = []() noexcept -> FnDwmpUpdateAccentBlurRect {
                HMODULE hDwm = GetModuleHandleW(L"dwmapi.dll");
                if (!hDwm)
                    hDwm = LoadLibraryW(L"dwmapi.dll");
                if (!hDwm)
                    return nullptr;
                return reinterpret_cast<FnDwmpUpdateAccentBlurRect>(
                    GetProcAddress(hDwm, MAKEINTRESOURCEA(159)));
            }();
            return fn;
        }

        [[nodiscard]] bool GetPhysicalWindowRect(HWND hwnd, RECT& outRect) noexcept
        {
            using FnSetThreadDpiAwarenessContext = DPI_AWARENESS_CONTEXT(WINAPI*)(DPI_AWARENESS_CONTEXT);
            static FnSetThreadDpiAwarenessContext setDpiCtx = reinterpret_cast<FnSetThreadDpiAwarenessContext>(
                GetProcAddress(GetModuleHandleW(L"user32.dll"), "SetThreadDpiAwarenessContext"));

            DPI_AWARENESS_CONTEXT prevCtx = nullptr;
            if (setDpiCtx)
            {
                prevCtx = setDpiCtx(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
                if (!prevCtx)
                    prevCtx = setDpiCtx(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE);
            }

            const BOOL ok = GetWindowRect(hwnd, &outRect);

            if (setDpiCtx && prevCtx)
                (void)setDpiCtx(prevCtx);

            return ok != FALSE;
        }

        /// ET 6–8 в SWCA-стеке используют DWMSBT_*; поверх root с legacy DWM blur (OpenGlass)
        /// TRANSIENT/Mica не заполняют фон — «дырка». Accent-fallback внутри SWCA-стека.
        [[nodiscard]] bool PopupSystemBackdropBlockedByRootDwmPolicy() noexcept
        {
            return Shared::SystemHelper::g_buildNumber >= 22621
                && !Shared::RootPolicyQuery::UsesSwcaBackdrop();
        }

        void ApplyPopupAccentFallbackForDwmsbtEffect(
            ACCENT_POLICY& accent,
            bool hasTint,
            int effectTypeReg) noexcept
        {
            accent.AccentState = static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_ACRYLICBLURBEHIND);
            accent.AccentFlags |= kAccentGradientOrModernRecipe;
            if (!hasTint && (effectTypeReg == 7 || effectTypeReg == 8))
                accent.AccentFlags &= ~kAccentGradientOrModernRecipe;

            DebugLog(
                DBG_IMPORTANT,
                L"[GlassShared][SwcaBackdrop] popup ET=%d: root=DWM → accent ModernAcrylic (DWMSBT blocked)",
                effectTypeReg);
        }

        // PopupIn (Animation.cpp): backdrop из SHCreateWorkerWindow с WS_EX_NOREDIRECTIONBITMAP под DComp/thumbnail.
        // Для таких HWND DefWindowProc(WM_NCACTIVATE)+DRAWFRAME даёт тёмный кадр на первых кадрах анимации;
        // обычные framed окна без этого флага — полный паритет с BWM EffectHelper.
        [[nodiscard]] bool ShouldSkipNcRenderingTrigger(HWND hwnd) noexcept
        {
            if (!hwnd || !IsWindow(hwnd))
                return true;
            const LONG_PTR ex = GetWindowLongPtr(hwnd, /* GWLP_EXSTYLE */ static_cast<int>(GWL_EXSTYLE));
            return (ex & static_cast<LONG_PTR>(WS_EX_NOREDIRECTIONBITMAP)) != 0;
        }

        [[nodiscard]] bool IsShellTrayWindow(HWND hwnd) noexcept
        {
            if (!hwnd || !IsWindow(hwnd))
                return false;
            wchar_t cls[64]{};
            if (GetClassNameW(hwnd, cls, static_cast<int>(std::size(cls))) <= 0)
                return false;
            return _wcsicmp(cls, L"Shell_TrayWnd") == 0
                || _wcsicmp(cls, L"Shell_SecondaryTrayWnd") == 0;
        }

        [[nodiscard]] bool IsTooltipWindow(HWND hwnd) noexcept
        {
            if (!hwnd || !IsWindow(hwnd))
                return false;
            wchar_t cls[64]{};
            if (GetClassNameW(hwnd, cls, static_cast<int>(std::size(cls))) <= 0)
                return false;
            return _wcsicmp(cls, L"tooltips_class32") == 0
                || _wcsicmp(cls, L"MicrosoftWindowsTooltip") == 0;
        }

        [[nodiscard]] bool IsWin10ClipEligibleRootHwnd(HWND hwnd) noexcept
        {
            if (!hwnd || !IsWindow(hwnd))
                return false;
            if (GetAncestor(hwnd, GA_ROOT) != hwnd)
                return false;
            const auto style = static_cast<DWORD>(GetWindowLongPtrW(hwnd, GWL_STYLE));
            // Обе группы топ-левел окон Win10 с невидимой DWM-рамкой:
            // изменяемые (WS_THICKFRAME) и неизменяемые с рамкой/заголовком (WS_DLGFRAME / WS_CAPTION).
            // При этом popup-меню (#32768), ComboLBox, tooltips и оверлеи анимации не затрагиваются.
            if ((style & WS_CHILD) != 0u || (style & (WS_THICKFRAME | WS_DLGFRAME)) == 0u)
                return false;
            const auto exStyle = static_cast<DWORD>(GetWindowLongPtrW(hwnd, GWL_EXSTYLE));
            if ((exStyle & WS_EX_NOREDIRECTIONBITMAP) != 0u)
                return false;
            if (IsShellTrayWindow(hwnd) || IsTooltipWindow(hwnd))
                return false;
            return true;
        }

        [[nodiscard]] RECT ComputeWin10AccentBlurRect(HWND hwnd) noexcept
        {
            constexpr RECT kResetRect{ -1, 0, 0, 0 };
            constexpr LONG kMaxPlausibleFrameInset = 48;

            if (!hwnd || !IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsZoomed(hwnd) || IsIconic(hwnd))
                return kResetRect;

            RECT rcWindow{};
            if (!GetPhysicalWindowRect(hwnd, rcWindow))
                return kResetRect;

            const LONG winW = rcWindow.right - rcWindow.left;
            const LONG winH = rcWindow.bottom - rcWindow.top;
            if (winW <= 0 || winH <= 0)
                return kResetRect;

            const bool inSizeMove = (GetPropW(hwnd, kWin10InSizeMoveProp) != nullptr);

            LONG insetLeft   = 0;
            LONG insetRight  = 0;
            LONG insetBottom = 0;
            bool haveInsets  = ReadCachedWin10FrameInsets(hwnd, insetLeft, insetRight, insetBottom);

            // Во время live-ресайза (WM_ENTERSIZEMOVE..WM_EXITSIZEMOVE) DWMWA_EXTENDED_FRAME_BOUNDS
            // отстаёт от GetWindowRect на 1 кадр DWM: при растягивании за верхнюю кромку вверх
            // rcExt.top - rcWindow.top становилось > 0 и вырезало заголовок из blur-rect.
            // Поэтому: (1) rcBlur.top ВСЕГДА равен 0 (у Win10-окон нет невидимой верхней кромки),
            // (2) в live-ресайзе используем кэшированные отступы рамки (left/right/bottom).
            if (!inSizeMove || !haveInsets)
            {
                RECT rcExt{};
                if (SUCCEEDED(DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, &rcExt, sizeof(rcExt))))
                {
                    const LONG extW = rcExt.right - rcExt.left;
                    const LONG extH = rcExt.bottom - rcExt.top;
                    if (extW > 0 && extH > 0)
                    {
                        const LONG rawLeft   = rcExt.left - rcWindow.left;
                        const LONG rawTop    = rcExt.top - rcWindow.top;
                        const LONG rawRight  = rcWindow.right - rcExt.right;
                        const LONG rawBottom = rcWindow.bottom - rcExt.bottom;

                        const bool dwmInSync =
                            rawLeft >= 0 && rawLeft <= kMaxPlausibleFrameInset
                            && rawRight >= 0 && rawRight <= kMaxPlausibleFrameInset
                            && rawBottom >= 0 && rawBottom <= kMaxPlausibleFrameInset
                            && rawTop >= -2 && rawTop <= 2
                            && (rawLeft - rawRight) >= -2 && (rawLeft - rawRight) <= 2;

                        if (dwmInSync)
                        {
                            insetLeft   = rawLeft;
                            insetRight  = rawRight;
                            insetBottom = rawBottom;
                            haveInsets  = true;
                            WriteCachedWin10FrameInsets(hwnd, insetLeft, insetRight, insetBottom);
                        }
                        else if (!haveInsets)
                        {
                            insetLeft   = (rawLeft > 0 && rawLeft <= kMaxPlausibleFrameInset) ? rawLeft : 0;
                            insetRight  = (rawRight > 0 && rawRight <= kMaxPlausibleFrameInset) ? rawRight : 0;
                            insetBottom = (rawBottom > 0 && rawBottom <= kMaxPlausibleFrameInset) ? rawBottom : 0;
                            haveInsets  = true;
                        }
                    }
                }
            }

            if (!haveInsets)
                return kResetRect;

            RECT rcBlur{};
            rcBlur.left   = insetLeft;
            rcBlur.top    = 0;
            rcBlur.right  = winW - insetRight;
            rcBlur.bottom = winH - insetBottom;

            if (rcBlur.left < 0)      rcBlur.left = 0;
            if (rcBlur.right > winW)  rcBlur.right = winW;
            if (rcBlur.bottom > winH) rcBlur.bottom = winH;

            if (rcBlur.right <= rcBlur.left || rcBlur.bottom <= rcBlur.top)
                return kResetRect;

            if (rcBlur.left == 0 && rcBlur.top == 0 && rcBlur.right == winW && rcBlur.bottom == winH)
                return kResetRect;

            return rcBlur;
        }

        std::mutex g_win10AcrylicPrimedMutex;
        std::unordered_set<HWND> g_win10AcrylicPrimed;
        std::mutex g_win10BlurRectCacheMutex;
        std::unordered_map<HWND, RECT> g_win10BlurRectCache;

        constexpr UINT kWin10AcrylicKickSwpFlags =
            SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE
            | SWP_NOOWNERZORDER | SWP_NOSENDCHANGING | SWP_NOREDRAW | SWP_DEFERERASE;

        [[nodiscard]] bool ApplyWin10AcrylicSingleHeightStep(
            HWND hwnd, int deltaH, unsigned* outSuppressed = nullptr) noexcept
        {
            if (outSuppressed)
                *outSuppressed = 0;

            if (Shared::SystemHelper::g_buildNumber >= 22000 || !hwnd || !IsWindow(hwnd)
                || !IsWindowVisible(hwnd) || IsZoomed(hwnd) || IsIconic(hwnd))
            {
                return false;
            }

            DWORD ownerPid = 0;
            const DWORD ownerTid = GetWindowThreadProcessId(hwnd, &ownerPid);
            if (ownerTid == 0 || ownerTid != GetCurrentThreadId()
                || ownerPid != GetCurrentProcessId())
            {
                return false;
            }

            RECT rc{};
            if (!GetWindowRect(hwnd, &rc))
                return false;

            const int w = rc.right - rc.left;
            const int h = rc.bottom - rc.top;
            const int nextH = h + deltaH;
            if (w <= 2 || nextH <= 2)
                return false;

            const bool hadSizeMoveProp = (GetPropW(hwnd, kWin10InSizeMoveProp) != nullptr);
            if (!hadSizeMoveProp)
                SetPropW(hwnd, kWin10InSizeMoveProp, reinterpret_cast<HANDLE>(1));
            const bool hadKickProp = (GetPropW(hwnd, kWin10InAcrylicKickProp) != nullptr);
            if (!hadKickProp)
                SetPropW(hwnd, kWin10InAcrylicKickProp, reinterpret_cast<HANDLE>(1));

            const unsigned supBefore = g_win10KickSuppressedCount.load(std::memory_order_relaxed);
            const BOOL ok = SetWindowPos(hwnd, nullptr, 0, 0, w, nextH, kWin10AcrylicKickSwpFlags);
            if (outSuppressed)
                *outSuppressed = g_win10KickSuppressedCount.load(std::memory_order_relaxed) - supBefore;

            if (!hadKickProp)
                RemovePropW(hwnd, kWin10InAcrylicKickProp);
            if (!hadSizeMoveProp)
                RemovePropW(hwnd, kWin10InSizeMoveProp);

            return ok != FALSE;
        }

        /// Восстанавливает исходную высоту окна (+1px), если анимация Win10 Acrylic
        /// оставила его на шаге h-1.
        [[nodiscard]] bool RestoreWin10AcrylicAnimHeight(
            HWND hwnd, unsigned* outSuppressed = nullptr) noexcept
        {
            if (!hwnd || GetPropW(hwnd, kWin10AcrylicHeightShrunkProp) == nullptr)
                return false;
            RemovePropW(hwnd, kWin10AcrylicHeightShrunkProp);
            return ApplyWin10AcrylicSingleHeightStep(hwnd, +1, outSuppressed);
        }

        /// Один шаг анимации тинта Win10 Acrylic: чередует h-1 ↔ h по нижней кромке
        /// (1 вызов SetWindowPos вместо 2). Системные кнопки окна (справа-сверху) не
        /// сдвигаются, а уменьшение внутрь rcBlur не даёт белой 1px-полоски на кромке.
        [[nodiscard]] bool StepWin10AcrylicAnimHeight(
            HWND hwnd, bool& outNowShrunk, unsigned* outSuppressed = nullptr) noexcept
        {
            if (GetPropW(hwnd, kWin10AcrylicHeightShrunkProp) == nullptr)
            {
                const bool ok = ApplyWin10AcrylicSingleHeightStep(hwnd, -1, outSuppressed);
                if (ok)
                    SetPropW(hwnd, kWin10AcrylicHeightShrunkProp, reinterpret_cast<HANDLE>(1));
                outNowShrunk = ok;
                return ok;
            }

            RemovePropW(hwnd, kWin10AcrylicHeightShrunkProp);
            outNowShrunk = false;
            return ApplyWin10AcrylicSingleHeightStep(hwnd, +1, outSuppressed);
        }

        // На Win10 18363 при переходе в ACCENT_ENABLE_ACRYLICBLURBEHIND (4) без ACCENT_DISABLED (0)
        // udwm.dll!CAccent не инициализирует blur-шейдер CAccentAcrylicBlurBehind (показывая плоский
        // полупрозрачный тинт как eff=1) до первого изменения размера окна (CWindowData::OnWindowSizeUpdated).
        // Программный 1px-толчок высоты внутрь (h-1 → h) с SWP_NOSENDCHANGING|SWP_NOREDRAW|SWP_DEFERERASE
        // и подавлением WM_WINDOWPOSCHANGED/WM_SIZE в RootSubclassProc:
        // - не сдвигает системные кнопки (они привязаны к right/top);
        // - не выходит наружу за rcBlur (нет белой 1px-полоски на правой кромке);
        // - работает даже на неизменяемых окнах (без WS_THICKFRAME).
        bool KickWin10AcrylicWindowSize(HWND hwnd, bool flush = true, bool log = true) noexcept
        {
            if (!hwnd || !IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsZoomed(hwnd) || IsIconic(hwnd))
            {
                // Развёрнутое/скрытое окно не толкаем: SetWindowPos по maximized-окну
                // сдвигает restored-rect. В логе видно, почему тинт не пересобрался.
                if (log)
                {
                    DebugLog(
                        DBG_IMPORTANT,
                        L"[GlassShared][SwcaBackdrop] KickWin10AcrylicSize skip hwnd=0x%p visible=%d zoomed=%d iconic=%d",
                        hwnd,
                        (hwnd && IsWindowVisible(hwnd)) ? 1 : 0,
                        (hwnd && IsZoomed(hwnd)) ? 1 : 0,
                        (hwnd && IsIconic(hwnd)) ? 1 : 0);
                }
                return false;
            }

            DWORD ownerPid = 0;
            const DWORD ownerTid = GetWindowThreadProcessId(hwnd, &ownerPid);
            if (ownerTid == 0 || ownerTid != GetCurrentThreadId()
                || ownerPid != GetCurrentProcessId())
                return false;

            RECT rc{};
            if (!GetWindowRect(hwnd, &rc))
                return false;

            const int w = rc.right - rc.left;
            const int h = rc.bottom - rc.top;
            if (w <= 2 || h <= 3)
                return false;

            // Если окно уже было на шаге h-1 из анимации, достаточно одного возврата к h.
            const bool alreadyShrunk = (GetPropW(hwnd, kWin10AcrylicHeightShrunkProp) != nullptr);
            if (alreadyShrunk)
                RemovePropW(hwnd, kWin10AcrylicHeightShrunkProp);

            const bool hadSizeMoveProp = (GetPropW(hwnd, kWin10InSizeMoveProp) != nullptr);
            if (!hadSizeMoveProp)
                SetPropW(hwnd, kWin10InSizeMoveProp, reinterpret_cast<HANDLE>(1));
            const bool hadKickProp = (GetPropW(hwnd, kWin10InAcrylicKickProp) != nullptr);
            if (!hadKickProp)
                SetPropW(hwnd, kWin10InAcrylicKickProp, reinterpret_cast<HANDLE>(1));

            const unsigned supBefore = g_win10KickSuppressedCount.load(std::memory_order_relaxed);
            const ULONGLONG t0 = GetTickCount64();
            BOOL okStep1 = TRUE;
            BOOL okRestore = FALSE;
            HRESULT step1FlushHr = S_OK;
            HRESULT restoreFlushHr = S_OK;
            if (alreadyShrunk)
            {
                okRestore = SetWindowPos(hwnd, nullptr, 0, 0, w, h + 1, kWin10AcrylicKickSwpFlags);
                if (flush && okRestore)
                    restoreFlushHr = DwmFlush();
            }
            else
            {
                okStep1 = SetWindowPos(hwnd, nullptr, 0, 0, w, h - 1, kWin10AcrylicKickSwpFlags);
                if (okStep1)
                {
                    if (flush)
                        step1FlushHr = DwmFlush();
                    okRestore = SetWindowPos(hwnd, nullptr, 0, 0, w, h, kWin10AcrylicKickSwpFlags);
                    if (flush && okRestore)
                        restoreFlushHr = DwmFlush();
                }
            }
            const ULONGLONG dtMs = GetTickCount64() - t0;
            const unsigned supCount =
                g_win10KickSuppressedCount.load(std::memory_order_relaxed) - supBefore;

            if (!hadKickProp)
                RemovePropW(hwnd, kWin10InAcrylicKickProp);
            if (!hadSizeMoveProp)
                RemovePropW(hwnd, kWin10InSizeMoveProp);

            const bool committed = okStep1 != FALSE && okRestore != FALSE
                && SUCCEEDED(step1FlushHr) && SUCCEEDED(restoreFlushHr);
            if (log)
            {
                DebugLog(
                    DBG_IMPORTANT,
                    L"[GlassShared][SwcaBackdrop] KickWin10AcrylicSize hwnd=0x%p w=%d h=%d ok=%d flush=%d shrunk=%d dtMs=%llu sup=%u step1Hr=0x%08X restoreHr=0x%08X",
                    hwnd,
                    w,
                    h,
                    committed ? 1 : 0,
                    flush ? 1 : 0,
                    alreadyShrunk ? 1 : 0,
                    static_cast<unsigned long long>(dtMs),
                    supCount,
                    static_cast<unsigned>(step1FlushHr),
                    static_cast<unsigned>(restoreFlushHr));
            }
            return committed;
        }

        // Win10 (<22000), эксперимент вариант 2: у окон, открытых до старта платформы,
        // udwm.dll!CTopLevelWindow успел создать и закэшировать непрозрачный NC-заголовок
        // до появления SWCA. Вариант 1 (DWMWA_NCRENDERING_POLICY) не дал стекла.
        // Вариант 2 повторяет жизненный цикл нового окна: кратковременный цикл
        // SWP_HIDEWINDOW → SWCA → SWP_SHOWWINDOW (без смены позиции/размера/Z-order),
        // чтобы CWindowList::ShowHide пересоздал CTopLevelWindow уже с активным CAccent.
        [[nodiscard]] bool IsWin10ExistingTitlebarRefreshEligible(HWND hwnd) noexcept
        {
            if (Shared::SystemHelper::g_buildNumber >= 22000 || !hwnd || !IsWindow(hwnd))
                return false;
            if (!IsWin10ClipEligibleRootHwnd(hwnd))
                return false;
            DWORD ownerPid = 0;
            const DWORD ownerTid = GetWindowThreadProcessId(hwnd, &ownerPid);
            if (ownerTid == 0 || ownerTid != GetCurrentThreadId()
                || ownerPid != GetCurrentProcessId())
            {
                DebugLog(
                    DBG_IMPORTANT,
                    L"[GlassShared][SwcaBackdrop] Win10TitlebarRefresh2 skip: wrong-thread "
                    L"hwnd=0x%p ownerTid=%lu curTid=%lu",
                    hwnd,
                    static_cast<unsigned long>(ownerTid),
                    static_cast<unsigned long>(GetCurrentThreadId()));
                return false;
            }
            return true;
        }

        [[nodiscard]] bool RefreshWin10ExistingTitlebarNcPolicy(
            HWND hwnd,
            FnSWCA swcaFn,
            WINDOWCOMPOSITIONATTRIBUTEDATA* swcaData) noexcept
        {
            const auto style = static_cast<DWORD>(GetWindowLongPtrW(hwnd, GWL_STYLE));
            const auto exStyle = static_cast<DWORD>(GetWindowLongPtrW(hwnd, GWL_EXSTYLE));
            const bool wasForeground = (GetForegroundWindow() == hwnd);

            constexpr UINT kBaseFlags =
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE
                | SWP_NOOWNERZORDER | SWP_NOSENDCHANGING;

            const ULONGLONG t0 = GetTickCount64();
            const BOOL hideOk = SetWindowPos(
                hwnd, nullptr, 0, 0, 0, 0, kBaseFlags | SWP_HIDEWINDOW);
            BOOL reSwcaOk = FALSE;
            if (swcaFn && swcaData)
                reSwcaOk = swcaFn(hwnd, swcaData);
            const BOOL showOk = SetWindowPos(
                hwnd, nullptr, 0, 0, 0, 0, kBaseFlags | SWP_SHOWWINDOW);
            if (wasForeground && GetForegroundWindow() != hwnd)
                (void)SetForegroundWindow(hwnd);
            const ULONGLONG dtMs = GetTickCount64() - t0;

            DebugLog(
                DBG_IMPORTANT,
                L"[GlassShared][SwcaBackdrop] Win10TitlebarRefresh2 hwnd=0x%p "
                L"style=0x%08X exStyle=0x%08X hideOk=%d reSwcaOk=%d showOk=%d wasFg=%d dtMs=%llu",
                hwnd,
                style,
                exStyle,
                hideOk ? 1 : 0,
                reSwcaOk ? 1 : 0,
                showOk ? 1 : 0,
                wasForeground ? 1 : 0,
                static_cast<unsigned long long>(dtMs));
            return hideOk != FALSE && showOk != FALSE;
        }

        void TriggerWindowNCRendering(HWND hwnd) noexcept
        {
            (void)DefWindowProcW(hwnd, WM_NCACTIVATE, TRUE, 0);
            SetWindowPos(
                hwnd,
                nullptr,
                0,
                0,
                0,
                0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOOWNERZORDER | SWP_DRAWFRAME |
                    SWP_NOACTIVATE);
        }

        void RequestWin11FrameRecalc(HWND hwnd) noexcept
        {
            SetWindowPos(
                hwnd,
                nullptr,
                0,
                0,
                0,
                0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOOWNERZORDER |
                    SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }

        /// Win11 ET5 «современный акрил» (AccentFlags |= 0x2) на практике игнорирует
        /// альфу GradientColor: активное/неактивное состояние выглядят одинаково.
        /// Если в Root\Active|Inactive заданы разные альфы, для root используем
        /// классический рецепт (flags=0), который альфу учитывает.
        [[nodiscard]] bool Win11PerStateTintAlphaDiffers() noexcept
        {
            const bool darkMode = Shared::ThemeHelper::ResolveEffectiveDarkMode();
            const DWORD active = Shared::RootSwcaRegistryQuery::ReadRootGradientArgb(darkMode, true);
            const DWORD inactive = Shared::RootSwcaRegistryQuery::ReadRootGradientArgb(darkMode, false);
            return ((active ^ inactive) & 0xFF000000u) != 0u;
        }

        [[nodiscard]] DWORD ResolveWin11AcrylicTintFlags(int effectTypeReg) noexcept
        {
            if (effectTypeReg != 5)
                return 0u;
            if (Win11PerStateTintAlphaDiffers())
            {
                static std::atomic<bool> logged{ false };
                if (!logged.exchange(true, std::memory_order_relaxed))
                {
                    DebugLog(
                        DBG_IMPORTANT,
                        L"[GlassShared][SwcaBackdrop] Win11 ET5: per-state alpha differs; "
                        L"root uses classic acrylic recipe (modern recipe ignores GradientColor alpha)");
                }
                return 0u;
            }
            return kAccentGradientOrModernRecipe;
        }

        /// Применяет caption/blur/extend-часть режима. Blur-behind для mode>=2 включает
        /// вызывающий код через windowTransparent (DwmMakeWindowTransparent) до SWCA.
        /// Возвращает true, если состояние окна изменилось (нужен NC/frame refresh).
        [[nodiscard]] bool ApplyWin11AcrylicTitlebarFrame(HWND hwnd, DWORD mode) noexcept
        {
            const DWORD prevMode = static_cast<DWORD>(
                reinterpret_cast<uintptr_t>(GetPropW(hwnd, kWin11AcrylicTitlebarModeProp)));

            wchar_t cls[64]{};
            (void)GetClassNameW(hwnd, cls, static_cast<int>(std::size(cls)));
            const auto style = static_cast<DWORD>(GetWindowLongPtrW(hwnd, GWL_STYLE));
            const auto exStyle = static_cast<DWORD>(GetWindowLongPtrW(hwnd, GWL_EXSTYLE));
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassShared][SwcaBackdrop] Win11 acrylic titlebar apply hwnd=0x%p class=\"%s\" "
                L"style=0x%08X ex=0x%08X mode=%u prev=%u",
                hwnd,
                cls,
                style,
                exStyle,
                mode,
                prevMode);

            if (prevMode == mode)
            {
                // Приложение/DWM могли вернуть акцентный caption без смены режима —
                // переутверждаем NONE на каждом reapply, без лишнего frame recalc.
                if (mode >= 1)
                {
                    const COLORREF none = kDwmColorNone;
                    (void)DwmSetWindowAttribute(hwnd, kDwmwaCaptionColor, &none, sizeof(none));
                }
                // Caption NONE без extend на активации возвращает непрозрачный NC.
                if (mode >= 3)
                    (void)Shared::WinApiUtils::ExtendFrameIntoEntireClientArea(hwnd, true);

                DebugLog(
                    DBG_IMPORTANT,
                    L"[GlassShared][SwcaBackdrop] Win11 acrylic titlebar hwnd=0x%p mode=%u prev=%u blur=%d extend=%d",
                    hwnd,
                    mode,
                    prevMode,
                    mode >= 2 ? 1 : 0,
                    mode >= 3 ? 1 : 0);
                return false;
            }

            if (mode >= 1)
            {
                const COLORREF none = kDwmColorNone;
                (void)DwmSetWindowAttribute(hwnd, kDwmwaCaptionColor, &none, sizeof(none));
            }

            if (mode >= 3)
                (void)Shared::WinApiUtils::ExtendFrameIntoEntireClientArea(hwnd, true);
            else if (prevMode >= 3)
                (void)Shared::WinApiUtils::ExtendFrameIntoEntireClientArea(hwnd, false);

            SetPropW(hwnd, kWin11AcrylicTitlebarModeProp, reinterpret_cast<HANDLE>(static_cast<uintptr_t>(mode)));

            DebugLog(
                DBG_IMPORTANT,
                L"[GlassShared][SwcaBackdrop] Win11 acrylic titlebar hwnd=0x%p mode=%u prev=%u blur=%d extend=%d",
                hwnd,
                mode,
                prevMode,
                mode >= 2 ? 1 : 0,
                mode >= 3 ? 1 : 0);

            RequestWin11FrameRecalc(hwnd);
            return true;
        }

        /// Снимает caption NONE/extend, если окно помечено GlassPlatform.Win11AcrylicTitlebarMode.
        /// Blur-behind снимает вызывающий код (DwmMakeWindowTransparent(FALSE)) — здесь не трогаем,
        /// чтобы не ломать не-SWCA ветки ET 6–8.
        [[nodiscard]] bool RestoreWin11AcrylicTitlebarFrame(HWND hwnd) noexcept
        {
            const DWORD prevMode = static_cast<DWORD>(
                reinterpret_cast<uintptr_t>(GetPropW(hwnd, kWin11AcrylicTitlebarModeProp)));
            if (prevMode == 0)
                return false;

            const COLORREF defColor = kDwmColorDefault;
            (void)DwmSetWindowAttribute(hwnd, kDwmwaCaptionColor, &defColor, sizeof(defColor));
            if (prevMode >= 3)
                (void)Shared::WinApiUtils::ExtendFrameIntoEntireClientArea(hwnd, false);

            RemovePropW(hwnd, kWin11AcrylicTitlebarModeProp);

            DebugLog(
                DBG_IMPORTANT,
                L"[GlassShared][SwcaBackdrop] Win11 acrylic titlebar restored hwnd=0x%p prevMode=%u",
                hwnd,
                prevMode);

            RequestWin11FrameRecalc(hwnd);
            return true;
        }

        [[nodiscard]] DWORD GetPropDword(HWND hwnd, const wchar_t* name) noexcept
        {
            return static_cast<DWORD>(reinterpret_cast<uintptr_t>(GetPropW(hwnd, name)));
        }

        void SetPropDword(HWND hwnd, const wchar_t* name, DWORD value) noexcept
        {
            SetPropW(hwnd, name, reinterpret_cast<HANDLE>(static_cast<uintptr_t>(value)));
        }

        void ClearSwcaTintAnimationProps(HWND hwnd) noexcept
        {
            RemovePropW(hwnd, kSwcaTintActiveProp);
            RemovePropW(hwnd, kSwcaTintFromProp);
            RemovePropW(hwnd, kSwcaTintToProp);
            RemovePropW(hwnd, kSwcaTintStateProp);
            RemovePropW(hwnd, kSwcaTintFlagsProp);
            RemovePropW(hwnd, kSwcaTintStartProp);
            RemovePropW(hwnd, kSwcaTintDurationProp);
            RemovePropW(hwnd, kSwcaTintTickCountProp);
        }

        [[nodiscard]] bool ApplyRawSwcaAccent(HWND hwnd, DWORD state, DWORD flags, DWORD abgr) noexcept
        {
            // Win10 ET3: SetWindowBackdrop снимает gradient-бит при alpha==0 — повторяем,
            // чтобы кадры анимации и финальный тинт совпадали с обычным применением.
            if (state == static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_BLURBEHIND)
                && ((abgr >> 24) & 0xFFu) == 0u)
            {
                flags &= ~kAccentGradientOrModernRecipe;
            }
            // Win10 acrylic (state 4): SetWindowBackdrop поднимает alpha==0 до 0x01,
            // иначе CAccentAcrylicBlurBehind полностью прозрачен.
            if (state == static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_ACRYLICBLURBEHIND)
                && Shared::SystemHelper::g_buildNumber < 22000
                && ((abgr >> 24) & 0xFFu) == 0u)
            {
                abgr = (abgr & 0x00FFFFFFu) | 0x01000000u;
            }

            const FnSWCA swcaFn = ResolveSWCA();
            if (!swcaFn)
                return false;
            ACCENT_POLICY accent{};
            accent.AccentState = state;
            accent.AccentFlags = flags;
            accent.dwGradientColor = abgr;
            WINDOWCOMPOSITIONATTRIBUTEDATA data{};
            data.dwAttribute = kWcaAccentPolicy;
            data.pvData = &accent;
            data.cbData = sizeof(accent);
            if (!swcaFn(hwnd, &data))
            {
                DebugLog(
                    DBG_IMPORTANT,
                    L"[GlassShared][SwcaBackdrop] SWCA tint anim frame FAILED hwnd=0x%p state=%u "
                    L"flags=0x%X abgr=0x%08X err=%lu",
                    hwnd,
                    state,
                    flags,
                    abgr,
                    static_cast<unsigned long>(GetLastError()));
                return false;
            }

            if (state == static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_ACRYLICBLURBEHIND)
                || state == static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_BLURBEHIND))
            {
                SetPropDword(hwnd, kSwcaLastTintProp, abgr);
                SetPropDword(hwnd, kSwcaTintCachedProp, 1u);
                SetPropDword(hwnd, kSwcaAppliedFlagsProp, flags);
                SetPropDword(hwnd, kSwcaLastStateProp, state);
            }

            return true;
        }

        /// Финальный кадр анимации тинта: ставит точный целевой тинт и полные флаги (с 0x200).
        /// Для Win10 ET 4 гарантирует переприменение цвета через KickWin10AcrylicWindowSize
        /// (h-1 → h или одиночный возврат +1, если анимация остановилась на h-1) без DwmFlush
        /// и с подавлением WM_WINDOWPOSCHANGED/WM_SIZE (без сдвига кнопок и без «ушей»).
        [[nodiscard]] bool ApplySwcaTintAnimationFinalFrame(HWND hwnd) noexcept
        {
            const DWORD state = GetPropDword(hwnd, kSwcaTintStateProp);
            const DWORD flags = GetPropDword(hwnd, kSwcaTintFlagsProp);
            const DWORD to    = GetPropDword(hwnd, kSwcaTintToProp);
            const bool ok = ApplyRawSwcaAccent(hwnd, state, flags, to);
            if (ok && Shared::SystemHelper::g_buildNumber < 22000)
            {
                const bool isWin10Acrylic =
                    state == static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_ACRYLICBLURBEHIND);
                if (isWin10Acrylic)
                    (void)KickWin10AcrylicWindowSize(hwnd, /*flush=*/false, /*log=*/true);
                if (GetPropW(hwnd, kWin10BlurRectActiveProp) != nullptr)
                    SyncWin10AccentBlurRect(hwnd, /*reset=*/false, /*force=*/true, /*log=*/isWin10Acrylic);
            }
            return ok;
        }

        /// Акцентная политика, которой соответствует текущий backdrop окна:
        /// Win11 ET4/5 → acrylic (4), Win10 ET3 → blur (3).
        [[nodiscard]] bool ResolveSwcaTintAccentPolicy(
            HWND hwnd, int effectTypeReg, DWORD& state, DWORD& flags) noexcept
        {
            if (Shared::SystemHelper::g_buildNumber >= 22000)
            {
                if (effectTypeReg != 4 && effectTypeReg != 5)
                    return false;
                state = static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_ACRYLICBLURBEHIND);
                flags = ResolveWin11AcrylicTintFlags(effectTypeReg);
                return true;
            }

            // Win10: ET2 — градиент/сплошная (1), ET3 — blur (3), ET4 — acrylic
            // (4, Win10 не поддерживает 0x2). Эффекты 5–8 на Win10 не поддерживаются.
            if (effectTypeReg != 2 && effectTypeReg != 3 && effectTypeReg != 4)
                return false;

            const bool acrylicEffect = effectTypeReg == 4;
            state = static_cast<DWORD>(
                acrylicEffect
                    ? ACCENT_STATE::ACCENT_ENABLE_ACRYLICBLURBEHIND
                    : (effectTypeReg == 2 ? ACCENT_STATE::ACCENT_ENABLE_GRADIENT
                                          : ACCENT_STATE::ACCENT_ENABLE_BLURBEHIND));
            flags = acrylicEffect ? 0u : kAccentGradientOrModernRecipe;
            // Blur-rect и рамка dropShadow не зависят от тинта — переносим их из
            // последнего применения, чтобы кадры не теряли обрезку/границы.
            if (GetPropW(hwnd, kSwcaAppliedFlagsProp) != nullptr)
            {
                flags |= GetPropDword(hwnd, kSwcaAppliedFlagsProp)
                    & (kAccentBorderAll | kAccentEnableBlurRect);
            }
            // Первый переход после запуска: свойства ещё не записаны — обрезку
            // восстанавливаем по тем же условиям, что и useWin10BlurRect.
            if (IsWin10ClipEligibleRootHwnd(hwnd))
                flags |= kAccentEnableBlurRect;
            return true;
        }

        [[nodiscard]] bool ClientAreaAnimationsEnabled() noexcept
        {
            BOOL enabled = TRUE;
            if (!SystemParametersInfoW(SPI_GETCLIENTAREAANIMATION, 0, &enabled, 0))
                return true;
            return enabled != FALSE;
        }

        [[nodiscard]] DWORD LerpAbgr(DWORD from, DWORD to, double t) noexcept
        {
            auto channel = [&](int shift) noexcept -> DWORD {
                const double a = static_cast<double>((from >> shift) & 0xFFu);
                const double b = static_cast<double>((to >> shift) & 0xFFu);
                const double v = a + (b - a) * t;
                if (v <= 0.0) return 0u;
                if (v >= 255.0) return 255u;
                return static_cast<DWORD>(v + 0.5) & 0xFFu;
            };
            return (channel(24) << 24) | (channel(16) << 16) | (channel(8) << 8) | channel(0);
        }
    } // namespace

    void SetImmersiveDarkMode(HWND hwnd, BOOL dark) noexcept
    {
        DWORD build = GetWindowsBuildNumber();
        DWORD attr = (build < 22000) ? 19u : 20u;
        DwmSetWindowAttribute(hwnd, attr, &dark, sizeof(dark));
    }

    bool CommitWin10WindowBackdrop(HWND hwnd, bool flush) noexcept
    {
        if (Shared::SystemHelper::g_buildNumber >= 22000)
            return false;
        return KickWin10AcrylicWindowSize(hwnd, flush, true);
    }

    bool IsWin11AcrylicTitlebarEligible(HWND hwnd) noexcept
    {
        if (!hwnd || !IsWindow(hwnd))
            return false;
        if (Shared::SystemHelper::g_buildNumber < 22000)
            return false;
        if (!Shared::RootPolicyQuery::UsesSwcaBackdrop())
            return false;
        if (Shared::RootBackdropPolicy::IsHwndBackdropExempt(hwnd))
            return false;
        if (!IsWin10ClipEligibleRootHwnd(hwnd))
            return false;

        const auto exStyle = static_cast<DWORD>(GetWindowLongPtrW(hwnd, GWL_EXSTYLE));
        if ((exStyle & (WS_EX_LAYERED | WS_EX_TOOLWINDOW)) != 0u)
            return false;
        return true;
    }

    bool IsWin11AcrylicTitlebarApplied(HWND hwnd) noexcept
    {
        if (!hwnd || !IsWindow(hwnd))
            return false;
        return GetPropW(hwnd, kWin11AcrylicTitlebarModeProp) != nullptr;
    }

    void ReassertWin11AcrylicTitlebar(HWND hwnd) noexcept
    {
        if (!hwnd || !IsWindow(hwnd))
            return;

        const DWORD mode = GetPropDword(hwnd, kWin11AcrylicTitlebarModeProp);
        if (mode == 0)
            return;

        if (mode >= 1)
        {
            const COLORREF none = kDwmColorNone;
            (void)DwmSetWindowAttribute(hwnd, kDwmwaCaptionColor, &none, sizeof(none));
        }
        if (mode >= 3)
            (void)Shared::WinApiUtils::ExtendFrameIntoEntireClientArea(hwnd, true);

        DebugLog(
            DBG_IMPORTANT,
            L"[GlassShared][SwcaBackdrop] Win11 acrylic titlebar reassert hwnd=0x%p mode=%u",
            hwnd,
            mode);

        // Только перерисовка NC: TriggerWindowNCRendering шлёт WM_NCACTIVATE и может
        // снова запустить apply → отложенный reassert (петля posted-сообщений).
        (void)RedrawWindow(
            hwnd, nullptr, nullptr, RDW_FRAME | RDW_INVALIDATE | RDW_UPDATENOW);
    }

    bool TryGetSwcaAccentTint(HWND hwnd, DWORD& outAbgr) noexcept
    {
        if (!hwnd || !IsWindow(hwnd))
            return false;
        const FnSWCA gwcaFn = ResolveGWCA();
        if (gwcaFn)
        {
            ACCENT_POLICY accent{};
            WINDOWCOMPOSITIONATTRIBUTEDATA data{};
            data.dwAttribute = kWcaAccentPolicy;
            data.pvData = &accent;
            data.cbData = sizeof(accent);
            if (gwcaFn(hwnd, &data)
                && (accent.AccentState == static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_ACRYLICBLURBEHIND)
                    || accent.AccentState == static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_BLURBEHIND)))
            {
                outAbgr = accent.dwGradientColor;
                return true;
            }
        }

        // Fallback: GWCA не отдаёт accent policy для ряда классов окон (в т.ч. Win10 18363).
        if (GetPropW(hwnd, kSwcaTintCachedProp) == nullptr)
            return false;
        outAbgr = GetPropDword(hwnd, kSwcaLastTintProp);
        return true;
    }

    bool IsSwcaTintAnimationEnabled() noexcept
    {
        if (const auto value = Shared::RegHelper::TryGet<DWORD>(
                { Shared::RegHelper::kBwmRootPath }, kSwcaTintAnimationValueName, 0))
        {
            return value.value() != 0u;
        }
        // Нет ключа — анимация выключена: переходы состояний мгновенные.
        return false;
    }

    UINT ReadSwcaTintAnimationDurationMs() noexcept
    {
        DWORD duration = kSwcaTintDefaultDurationMs;
        if (const auto value = Shared::RegHelper::TryGet<DWORD>(
                { Shared::RegHelper::kBwmRootPath }, kSwcaTintDurationValueName, 0))
        {
            duration = value.value();
        }
        if (duration < 50u) duration = 50u;
        if (duration > 1000u) duration = 1000u;
        return duration;
    }

    bool PrepareSwcaTintAnimation(
        HWND hwnd, DWORD fromAbgr, DWORD toAbgr, int effectTypeReg) noexcept
    {
        if (!hwnd || !IsWindow(hwnd))
            return false;

        DWORD state = 0;
        DWORD flags = 0;
        if (!ResolveSwcaTintAccentPolicy(hwnd, effectTypeReg, state, flags))
            return false;

        // Win10 ET3: обычный SetWindowBackdrop снимает gradient-бит, когда alpha==0.
        // Если анимируем ИЗ/В ненулевой альфы, бит нужен на кадрах.
        // Как в SetWindowBackdrop: 0x2 (gradient recipe) стоит у градиента и блюра,
        // у блюра при alpha == 0 он снимается (иначе CAccent рисует полностью прозрачно).
        if (state == static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_GRADIENT)
            || state == static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_TRANSPARENTGRADIENT))
        {
            flags |= kAccentGradientOrModernRecipe;
        }
        else if (state == static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_BLURBEHIND))
        {
            if (((fromAbgr | toAbgr) & 0xFF000000u) != 0u)
                flags |= kAccentGradientOrModernRecipe;
            else
                flags &= ~kAccentGradientOrModernRecipe;
        }

        if (!IsSwcaTintAnimationEnabled())
        {
            DebugLog(DBG_IMPORTANT,
                L"[GlassShared][SwcaBackdrop] SWCA tint anim skip: disabled by Root\\StateTintAnimation hwnd=0x%p",
                hwnd);
            return false;
        }
        if (!ClientAreaAnimationsEnabled())
        {
            DebugLog(DBG_IMPORTANT,
                L"[GlassShared][SwcaBackdrop] SWCA tint anim skip: SPI_GETCLIENTAREAANIMATION=0 hwnd=0x%p",
                hwnd);
            return false;
        }
        const bool isWin10AcrylicAnim =
            Shared::SystemHelper::g_buildNumber < 22000
            && state == static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_ACRYLICBLURBEHIND);
        const auto normalizeWin10AcrylicAlpha = [&](DWORD abgr) noexcept -> DWORD {
            if (isWin10AcrylicAnim && ((abgr >> 24) & 0xFFu) == 0u)
                return (abgr & 0x00FFFFFFu) | 0x01000000u;
            return abgr;
        };

        if (normalizeWin10AcrylicAlpha(fromAbgr) == normalizeWin10AcrylicAlpha(toAbgr))
        {
            DebugLog(DBG_IMPORTANT,
                L"[GlassShared][SwcaBackdrop] SWCA tint anim skip: same tint 0x%08X hwnd=0x%p",
                fromAbgr,
                hwnd);
            return false;
        }
        // Скрытое/свёрнутое окно кадров не покажет: обычное применение сразу ставит
        // целевой тинт. Раньше такие окна всё равно получали таймер и десятки кадров —
        // в логе это ~половина всех анимаций (final на первом же тике, visible=0),
        // и именно их обработка задерживала первый кадр видимых окон на 100–400 мс.
        if (!IsWindowVisible(hwnd) || IsIconic(hwnd))
        {
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassShared][SwcaBackdrop] SWCA tint anim skip: hidden hwnd=0x%p visible=%d iconic=%d",
                hwnd,
                IsWindowVisible(hwnd) ? 1 : 0,
                IsIconic(hwnd) ? 1 : 0);
            return false;
        }

        const DWORD duration = ReadSwcaTintAnimationDurationMs();
        const UINT tickMs = isWin10AcrylicAnim ? kWin10AcrylicTintTickMs : kSwcaTintTickMs;

        SetPropDword(hwnd, kSwcaTintFromProp, fromAbgr);
        SetPropDword(hwnd, kSwcaTintToProp, toAbgr);
        SetPropDword(hwnd, kSwcaTintStateProp, state);
        SetPropDword(hwnd, kSwcaTintFlagsProp, flags);
        SetPropDword(hwnd, kSwcaTintStartProp, GetTickCount());
        SetPropDword(hwnd, kSwcaTintDurationProp, duration);
        SetPropDword(hwnd, kSwcaTintActiveProp, 1u);
        SetPropDword(hwnd, kSwcaTintTickCountProp, 0u);

        DebugLog(
            DBG_IMPORTANT,
            L"[GlassShared][SwcaBackdrop] SWCA tint anim start hwnd=0x%p from=0x%08X to=0x%08X "
            L"eff=%d state=%u flags=0x%X dur=%u tickMs=%u",
            hwnd,
            fromAbgr,
            toAbgr,
            effectTypeReg,
            state,
            flags,
            duration,
            tickMs);
        return true;
    }

    void StartSwcaTintAnimation(HWND hwnd) noexcept
    {
        if (!hwnd || !IsWindow(hwnd))
            return;

        const bool hasActiveProp = GetPropW(hwnd, kSwcaTintActiveProp) != nullptr;
        DebugLog(
            DBG_IMPORTANT,
            L"[GlassShared][SwcaBackdrop] SWCA tint anim timer request hwnd=0x%p activeProp=%d",
            hwnd,
            hasActiveProp ? 1 : 0);
        if (!hasActiveProp)
            return;

        // Отсчёт длительности начинается с запуска таймера, а не с Prepare:
        // между ними успевают пройти extend/caption/reassert и активация окна.
        // Иначе первый WM_TIMER видит elapsed >= duration и сразу ставит target.
        SetPropDword(hwnd, kSwcaTintStartProp, GetTickCount());

        const DWORD state = GetPropDword(hwnd, kSwcaTintStateProp);
        const UINT tickMs =
            (Shared::SystemHelper::g_buildNumber < 22000
                && state == static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_ACRYLICBLURBEHIND))
            ? kWin10AcrylicTintTickMs
            : kSwcaTintTickMs;

        const UINT_PTR timerId = SetTimer(hwnd, kSwcaTintTimerId, tickMs, nullptr);
        DebugLog(
            DBG_IMPORTANT,
            L"[GlassShared][SwcaBackdrop] SWCA tint anim timer id=%llu tickMs=%u err=%lu hwnd=0x%p",
            static_cast<unsigned long long>(timerId),
            tickMs,
            static_cast<unsigned long>(GetLastError()),
            hwnd);
        if (timerId == 0)
        {
            // Таймер не создался — сразу фиксируем целевой тинт.
            (void)ApplySwcaTintAnimationFinalFrame(hwnd);
            ClearSwcaTintAnimationProps(hwnd);
        }
    }

    bool TickSwcaTintAnimation(HWND hwnd) noexcept
    {
        if (!hwnd || !IsWindow(hwnd))
            return false;
        if (GetPropW(hwnd, kSwcaTintActiveProp) == nullptr)
            return false;

        const DWORD from = GetPropDword(hwnd, kSwcaTintFromProp);
        const DWORD to = GetPropDword(hwnd, kSwcaTintToProp);
        const DWORD state = GetPropDword(hwnd, kSwcaTintStateProp);
        const DWORD flags = GetPropDword(hwnd, kSwcaTintFlagsProp);
        const DWORD start = GetPropDword(hwnd, kSwcaTintStartProp);
        DWORD duration = GetPropDword(hwnd, kSwcaTintDurationProp);
        if (duration == 0u)
            duration = kSwcaTintDefaultDurationMs;

        const DWORD tickCount = GetPropDword(hwnd, kSwcaTintTickCountProp) + 1u;
        SetPropDword(hwnd, kSwcaTintTickCountProp, tickCount);

        const DWORD elapsed = GetTickCount() - start;
        if (elapsed >= duration || !IsWindowVisible(hwnd) || IsIconic(hwnd))
        {
            const bool finalOk = ApplySwcaTintAnimationFinalFrame(hwnd);
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassShared][SwcaBackdrop] SWCA tint anim final hwnd=0x%p tick=%u "
                L"elapsed=%lu dur=%lu visible=%d iconic=%d to=0x%08X ok=%d",
                hwnd,
                tickCount,
                static_cast<unsigned long>(elapsed),
                static_cast<unsigned long>(duration),
                IsWindowVisible(hwnd) ? 1 : 0,
                IsIconic(hwnd) ? 1 : 0,
                to,
                finalOk ? 1 : 0);
            ClearSwcaTintAnimationProps(hwnd);
            return false;
        }

        double t = static_cast<double>(elapsed) / static_cast<double>(duration);
        if (t < 0.0) t = 0.0;
        if (t > 1.0) t = 1.0;
        // ease-out cubic
        const double inv = 1.0 - t;
        const double eased = 1.0 - inv * inv * inv;

        const DWORD frameAbgr = LerpAbgr(from, to, eased);
        const bool isWin10Acrylic =
            Shared::SystemHelper::g_buildNumber < 22000
            && state == static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_ACRYLICBLURBEHIND);
        const bool frameOk = ApplyRawSwcaAccent(hwnd, state, flags, frameAbgr);
        bool kickOk = false;
        bool nowShrunk = false;
        unsigned supCount = 0;
        ULONGLONG kickMs = 0;
        if (frameOk && Shared::SystemHelper::g_buildNumber < 22000)
        {
            if (isWin10Acrylic)
            {
                // Вариант A с сохранённым 0x200 (без «ушей»): чередуем высоту h ↔ h-1
                // (1 вызов SetWindowPos на кадр вместо 2) с подавлением WM_WINDOWPOSCHANGED/WM_SIZE.
                // Системные кнопки (справа-сверху) неподвижны, белой 1px-полоски справа нет.
                const ULONGLONG tKick0 = GetTickCount64();
                kickOk = StepWin10AcrylicAnimHeight(hwnd, nowShrunk, &supCount);
                kickMs = GetTickCount64() - tKick0;
                if (GetPropW(hwnd, kWin10BlurRectActiveProp) != nullptr)
                {
                    // Используем кэшированные отступы рамки без IPC DwmGetWindowAttribute.
                    const bool hadSizeMove = (GetPropW(hwnd, kWin10InSizeMoveProp) != nullptr);
                    if (!hadSizeMove)
                        SetPropW(hwnd, kWin10InSizeMoveProp, reinterpret_cast<HANDLE>(1));
                    SyncWin10AccentBlurRect(hwnd, /*reset=*/false, /*force=*/true, /*log=*/false);
                    if (!hadSizeMove)
                        RemovePropW(hwnd, kWin10InSizeMoveProp);
                }
            }
            else if (GetPropW(hwnd, kWin10BlurRectActiveProp) != nullptr)
            {
                SyncWin10AccentBlurRect(hwnd, /*reset=*/false, /*force=*/true, /*log=*/false);
            }
        }
        if (isWin10Acrylic ? (tickCount <= 8u) : (tickCount <= 2u))
        {
            if (isWin10Acrylic)
            {
                DebugLog(
                    DBG_IMPORTANT,
                    L"[GlassShared][SwcaBackdrop] SWCA tint anim tick hwnd=0x%p tick=%u "
                    L"elapsed=%lu value=0x%08X flags=0x%X ok=%d kickOk=%d kickMs=%llu sup=%u shrunk=%d",
                    hwnd,
                    tickCount,
                    static_cast<unsigned long>(elapsed),
                    frameAbgr,
                    flags,
                    frameOk ? 1 : 0,
                    kickOk ? 1 : 0,
                    static_cast<unsigned long long>(kickMs),
                    supCount,
                    nowShrunk ? 1 : 0);
            }
            else
            {
                DebugLog(
                    DBG_IMPORTANT,
                    L"[GlassShared][SwcaBackdrop] SWCA tint anim tick hwnd=0x%p tick=%u "
                    L"elapsed=%lu value=0x%08X ok=%d",
                    hwnd,
                    tickCount,
                    static_cast<unsigned long>(elapsed),
                    frameAbgr,
                    frameOk ? 1 : 0);
            }
        }
        return true;
    }

    void CancelSwcaTintAnimation(HWND hwnd) noexcept
    {
        if (!hwnd || !IsWindow(hwnd))
            return;
        const bool wasActive = (GetPropW(hwnd, kSwcaTintActiveProp) != nullptr);
        const bool restoredHeight = RestoreWin10AcrylicAnimHeight(hwnd);
        if (!wasActive)
        {
            if (restoredHeight && GetPropW(hwnd, kWin10BlurRectActiveProp) != nullptr)
                SyncWin10AccentBlurRect(hwnd, /*reset=*/false, /*force=*/true, /*log=*/false);
            return;
        }
        (void)KillTimer(hwnd, kSwcaTintTimerId);
        ClearSwcaTintAnimationProps(hwnd);
        if (restoredHeight && GetPropW(hwnd, kWin10BlurRectActiveProp) != nullptr)
            SyncWin10AccentBlurRect(hwnd, /*reset=*/false, /*force=*/true, /*log=*/false);
        DebugLog(
            DBG_IMPORTANT,
            L"[GlassShared][SwcaBackdrop] SWCA tint anim cancel hwnd=0x%p restoredH=%d",
            hwnd,
            restoredHeight ? 1 : 0);
    }

    bool IsSwcaTintAnimationActive(HWND hwnd) noexcept
    {
        if (!hwnd || !IsWindow(hwnd))
            return false;
        return GetPropW(hwnd, kSwcaTintActiveProp) != nullptr;
    }

    static HRESULT UpdateWin10AccentBlurRect(HWND hwnd, bool reset, bool force, bool log,
        bool preserveOnResetFailure = false) noexcept;

    void SetWindowBackdrop(HWND hwnd, BOOL dropShadow, DWORD tintAbgr, int effectTypeReg, bool skipNcRendering,
        bool flyoutBackdrop, WindowBackdropWriteResult* result) noexcept
    {
        if (result)
            *result = {};
        if (!hwnd || !IsWindow(hwnd))
        {
            if (result)
                result->SetError = ERROR_INVALID_WINDOW_HANDLE;
            return;
        }

        const FnSWCA swcaFn = ResolveSWCA();
        if (result && !swcaFn)
        {
            result->SetError = ERROR_PROC_NOT_FOUND;
            return;
        }

        const DWORD build = Shared::SystemHelper::g_buildNumber;
        const bool isWin11AcrylicEffect =
            build >= 22000 && (effectTypeReg == 4 || effectTypeReg == 5);
        // Win10: ET2 (сплошная), ET3 (blur) и ET4 (acrylic; 0x2 не поддерживается) задают
        // тинт альфой GradientColor и могут интерполироваться. ET5–8 на Win10 нет.
        const bool isWin10TintEffect =
            build < 22000 && (effectTypeReg == 2 || effectTypeReg == 3 || effectTypeReg == 4)
            && !flyoutBackdrop;

        const DWORD bodyAbgr = tintAbgr & 0x00FFFFFFu;
        const bool hasTint =
            (((tintAbgr >> 24) & 0xFF) != 0) || (bodyAbgr != 0);

        ACCENT_POLICY accent{};
        accent.dwGradientColor = tintAbgr;
        accent.dwAnimationId = 0;
        accent.AccentState = static_cast<DWORD>(ACCENT_STATE::ACCENT_DISABLED);
        accent.AccentFlags = dropShadow ? kAccentBorderAll : 0u;

        DWM_SYSTEMBACKDROP_TYPE backdropType = DWMSBT_NONE;
        BOOL                    micaLegacyAttr = FALSE;
        BOOL                    ncRendering    = FALSE;
        BOOL                    windowTransparent = FALSE;

        switch (effectTypeReg)
        {
        case 0:
            break;
        case 1: // Transparent — как BWM: всегда GRADIENT_COLOR
            accent.AccentState = static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_TRANSPARENTGRADIENT);
            accent.AccentFlags |= kAccentGradientOrModernRecipe;
            break;
        case 2:
            accent.AccentState = static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_GRADIENT);
            accent.AccentFlags |= kAccentGradientOrModernRecipe;
            break;
        case 3:
            accent.AccentState = static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_BLURBEHIND);
            accent.AccentFlags |= kAccentGradientOrModernRecipe;
            break;
        case 4: // AcrylicBlur — BWM: только state, без доп. AccentFlags
            accent.AccentState = static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_ACRYLICBLURBEHIND);
            break;
        case 5: // ModernAcrylicBlur — BWM: MODERN_ACRYLIC_RECIPE (бит 1<<1)
            accent.AccentState = static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_ACRYLICBLURBEHIND);
            accent.AccentFlags |= kAccentGradientOrModernRecipe;
            break;
        case 6:
            if (build >= 22621)
            {
                if (!flyoutBackdrop && PopupSystemBackdropBlockedByRootDwmPolicy())
                {
                    ApplyPopupAccentFallbackForDwmsbtEffect(accent, hasTint, effectTypeReg);
                }
                else
                {
                    backdropType        = DWMSBT_TRANSIENTWINDOW;
                    ncRendering         = TRUE;
                    windowTransparent   = TRUE;
                }
            }
            else
            {
                accent.AccentState = static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_ACRYLICBLURBEHIND);
                accent.AccentFlags |= hasTint ? kAccentGradientOrModernRecipe : 0u;
            }
            break;
        case 7:
            if (build >= 22000)
            {
                if (!flyoutBackdrop && PopupSystemBackdropBlockedByRootDwmPolicy())
                {
                    ApplyPopupAccentFallbackForDwmsbtEffect(accent, hasTint, effectTypeReg);
                }
                else
                {
                    backdropType      = DWMSBT_MAINWINDOW;
                    micaLegacyAttr    = TRUE;
                    ncRendering       = TRUE;
                    windowTransparent = TRUE;
                }
            }
            else
            {
                accent.AccentState = static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_ACRYLICBLURBEHIND);
                accent.AccentFlags |= hasTint ? kAccentGradientOrModernRecipe : 0u;
            }
            break;
        case 8:
            if (build >= 22621)
            {
                if (!flyoutBackdrop && PopupSystemBackdropBlockedByRootDwmPolicy())
                {
                    ApplyPopupAccentFallbackForDwmsbtEffect(accent, hasTint, effectTypeReg);
                }
                else
                {
                    backdropType      = DWMSBT_TABBEDWINDOW;
                    ncRendering       = TRUE;
                    windowTransparent = TRUE;
                }
            }
            else
            {
                accent.AccentState = static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_ACRYLICBLURBEHIND);
                accent.AccentFlags |= hasTint ? kAccentGradientOrModernRecipe : 0u;
            }
            break;
        default:
            accent.AccentState = static_cast<DWORD>(ACCENT_STATE::ACCENT_DISABLED);
            accent.AccentFlags = dropShadow ? kAccentBorderAll : 0u;
            break;
        }

        // Win11 (>=22000) SWCA acrylic (ET 4/5): акрил должен рисоваться и в NC-заголовке.
        // Режим фиксированный (caption NONE + blur + extend), реестрового переключателя нет.
        const bool win11AcrylicTitlebarRequested =
            build >= 22000
            && !flyoutBackdrop
            && (effectTypeReg == 4 || effectTypeReg == 5)
            && IsWin11AcrylicTitlebarEligible(hwnd);
        const DWORD win11AcrylicTitlebarMode = win11AcrylicTitlebarRequested
            ? kWin11AcrylicTitlebarMode
            : 0u;
        if (win11AcrylicTitlebarRequested && effectTypeReg == 5)
        {
            accent.AccentFlags &= ~kAccentGradientOrModernRecipe;
            accent.AccentFlags |= ResolveWin11AcrylicTintFlags(effectTypeReg);
        }
        if (win11AcrylicTitlebarRequested && win11AcrylicTitlebarMode >= 2u)
            windowTransparent = TRUE;

        // Любой не-акриловый SWCA-путь (NoBackdrop/detach/смена эффекта) обязан остановить
        // интерполяцию: иначе последний WM_TIMER вернёт акриловый AccentState.
        // Акриловый reapply со «своим» тинтом (запуск анимации) сохраняет её; любой другой
        // тинт означает смену цвета/эффекта — снимаем анимацию и применяем новый цвет сразу.
        const bool swcaTintAnimatable =
            win11AcrylicTitlebarRequested || isWin10TintEffect;
        if (!swcaTintAnimatable)
        {
            CancelSwcaTintAnimation(hwnd);
        }
        else if (GetPropW(hwnd, kSwcaTintActiveProp) != nullptr
                 && tintAbgr != GetPropDword(hwnd, kSwcaTintFromProp))
        {
            CancelSwcaTintAnimation(hwnd);
        }

        // Порядок как BlackWindowManager EffectHelper::SetWindowBackdrop:
        // DWMWA legacy Mica (1029) → DWMWA_SYSTEMBACKDROP_TYPE → DwmMakeWindowTransparent → SWCA → NC refresh.
        if (build > 22000 && build < 22621)
        {
            BOOL mica = micaLegacyAttr;
            (void)DwmSetWindowAttribute(hwnd, 1029u, &mica, sizeof(mica));
        }
        if (build >= 22621)
        {
            (void)DwmSetWindowAttribute(
                hwnd,
                DWMWA_SYSTEMBACKDROP_TYPE,
                &backdropType,
                sizeof(backdropType));
        }

        const bool isWin10        = (build < 22000);
        const bool win10ShellTray = isWin10 && IsShellTrayWindow(hwnd);
        const bool isWin10AcrylicTarget =
            isWin10
            && (accent.AccentState == static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_ACRYLICBLURBEHIND));

        if (isWin10AcrylicTarget)
        {
            // Win10 (<22000): MODERN_ACRYLIC_RECIPE (0x2) не поддерживается в 18363
            // и ломает тинт/композицию акрила (eff=5/6/7/8); alpha==0 -> 0x01
            // (иначе CAccentAcrylicBlurBehind становится полностью прозрачным).
            accent.AccentFlags &= ~kAccentGradientOrModernRecipe;
            if (((accent.dwGradientColor >> 24) & 0xFFu) == 0u)
                accent.dwGradientColor = (accent.dwGradientColor & 0x00FFFFFFu) | 0x01000000u;
        }

        // Реальная смена тинта (не reassert тем же цветом): только она требует пересборки
        // accent на Win10-акриле (AnimationId + 1px-толчок). Сравниваем с последним
        // применённым тинтом из кэша — он же источник "from" для анимации.
        const bool hadPrevTint = GetPropW(hwnd, kSwcaTintCachedProp) != nullptr;
        const DWORD prevTintAbgr = hadPrevTint ? GetPropDword(hwnd, kSwcaLastTintProp) : 0u;
        const bool win10AcrylicTintChanged =
            isWin10AcrylicTarget && (!hadPrevTint || prevTintAbgr != accent.dwGradientColor);

        // Смена ET (3 <-> 4) меняет AccentState при том же тинте: accent надо пересобрать,
        // иначе открытые окна остаются на материале прошлого ET (смена ET в GlassSettings).
        const bool hadPrevState = GetPropW(hwnd, kSwcaLastStateProp) != nullptr;
        const DWORD prevState = hadPrevState ? GetPropDword(hwnd, kSwcaLastStateProp) : 0u;
        const bool win10AccentStateChanged =
            isWin10 && !flyoutBackdrop && hadPrevState && prevState != accent.AccentState;

        // Win10 (<22000): для топ-левел окон с рамкой (WS_THICKFRAME и неизменяемые WS_DLGFRAME/WS_CAPTION)
        // включаем чистый бит ACCENT_ENABLE_BLUR_RECT (0x200, без 0x400|0x800), чтобы
        // DwmpUpdateAccentBlurRect обрезал SWCA точно по DWMWA_EXTENDED_FRAME_BOUNDS
        // на всех активных эффектах Win10 (eff=1, 2, 3, 4).
        const bool useWin10BlurRect =
            isWin10
            && !flyoutBackdrop
            && accent.AccentState != static_cast<DWORD>(ACCENT_STATE::ACCENT_DISABLED)
            && IsWin10ClipEligibleRootHwnd(hwnd);

        if (result)
        {
            result->AccentState = accent.AccentState;
            result->TintAbgr = accent.dwGradientColor;
        }

        if (useWin10BlurRect)
        {
            if (accent.AccentState == static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_BLURBEHIND)
                && (((accent.dwGradientColor >> 24) & 0xFFu) == 0u))
            {
                accent.AccentFlags &= ~kAccentGradientOrModernRecipe;
            }
            accent.AccentFlags |= kAccentEnableBlurRect;
            if (result)
            {
                result->AccentFlags = accent.AccentFlags;
                result->ClipRequired = TRUE;
                result->ClipResult = E_PENDING;
                if (!ResolveDwmpUpdateAccentBlurRect())
                {
                    result->ClipResult = HRESULT_FROM_WIN32(ERROR_PROC_NOT_FOUND);
                    return;
                }
            }
        }
        else if (isWin10 && !flyoutBackdrop)
        {
            // Сбрасываем blur-rect ДО вызова SWCA без 0x200, чтобы udwm.dll не оставлял
            // старый clip rect при отключении эффекта (eff=0 / detach).
            if (result)
            {
                result->AccentFlags = accent.AccentFlags;
                result->ClipRequired = GetPropW(hwnd, kWin10BlurRectActiveProp) != nullptr;
                result->ClipResult = UpdateWin10AccentBlurRect(hwnd, true, false, true, true);
                if (FAILED(result->ClipResult) && effectTypeReg != 0)
                    return;
            }
            else
            {
                SyncWin10AccentBlurRect(hwnd, /*reset=*/true);
            }
        }

        ACCENT_POLICY prevAccent{};
        BOOL gotPrevAccent = FALSE;
        bool kickWin10AcrylicSize = false;
        bool kickWin10AcrylicFlush = true;

        if (isWin10 && !flyoutBackdrop)
        {
            if (const FnSWCA gwcaFn = ResolveGWCA())
            {
                WINDOWCOMPOSITIONATTRIBUTEDATA q{};
                q.dwAttribute = kWcaAccentPolicy;
                q.pvData      = &prevAccent;
                q.cbData      = sizeof(prevAccent);
                gotPrevAccent = gwcaFn(hwnd, &q);
            }

            if (isWin10AcrylicTarget)
            {
                bool alreadyPrimed = false;
                {
                    std::lock_guard lock(g_win10AcrylicPrimedMutex);
                    alreadyPrimed = (g_win10AcrylicPrimed.find(hwnd) != g_win10AcrylicPrimed.end());
                }
                // На Win10 18363 GetWindowCompositionAttribute(WCA_ACCENT_POLICY) возвращает FALSE:
                // если чтение не поддерживается (!gotPrevAccent), доверяем alreadyPrimed,
                // чтобы повторный SWCA не запускал цикл сброса.
                const bool prevIsAcrylic =
                    !gotPrevAccent
                    || (prevAccent.AccentState == static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_ACRYLICBLURBEHIND));
                const bool win10AlreadyAcrylic = alreadyPrimed && prevIsAcrylic;

                // На Win10 (<22000) не трогаем DwmEnableBlurBehindWindow ни на Shell_*TrayWnd
                // (паритет TranslucentTB), ни когда окно уже в активном SWCA Acrylic или уже
                // получило Glass root backdrop (иначе сброс сбивает NC-заголовок в белый цвет).
                const bool skipWin10RedundantBlurReset =
                    !windowTransparent
                    && Shared::RootBackdropPolicy::DidGlassApplyRootBackdrop(hwnd);
                // На Win10 windowTransparent всегда FALSE (DWM blur-behind платформа не включает),
                // т.е. здесь выполнялся только сброс композиции DwmEnableBlurBehindWindow(FALSE).
                // На медленной машине сброс виден как «окно исчезло и перерисовалось» при
                // переключении ET 3 -> 4, а для Explorer он и так пропускался.
                if (!win10ShellTray && !win10AlreadyAcrylic && !skipWin10RedundantBlurReset
                    && windowTransparent)
                {
                    DwmMakeWindowTransparent(hwnd, windowTransparent);
                }

                // Win10 18363:
                // - Для Shell_*TrayWnd оставляем проверенный сброс ACCENT_DISABLED (0) + DwmFlush()
                //   (у панели задач нет NC-заголовка, а Explorer держит её в Blur (3)).
                // - Для обычных root-окон (!win10ShellTray) НЕ отправляем промежуточный 0 (Disabled)
                //   или 2 (TransparentGradient), т.к. они переводят NC-заголовок в белый дефолт.
                //   Отправляем AccentState=4 напрямую и выполняем 1px-толчок SetWindowPos
                //   (kickWin10AcrylicSize), чтобы udwm.dll!CAccent сразу инициализировал
                //   CAccentAcrylicBlurBehind даже на неизменяемых окнах без ручного ресайза.
                if (swcaFn && win10ShellTray && !win10AlreadyAcrylic)
                {
                    ACCENT_POLICY resetAccent{};
                    resetAccent.AccentState = static_cast<DWORD>(ACCENT_STATE::ACCENT_DISABLED);
                    WINDOWCOMPOSITIONATTRIBUTEDATA resetData{};
                    resetData.dwAttribute = kWcaAccentPolicy;
                    resetData.pvData      = &resetAccent;
                    resetData.cbData      = sizeof(resetAccent);
                    (void)swcaFn(hwnd, &resetData);
                    (void)DwmFlush();
                }
                else if (!win10ShellTray && IsWindowVisible(hwnd)
                         && (!win10AlreadyAcrylic || win10AcrylicTintChanged
                             || win10AccentStateChanged))
                {
                    // DwmFlush нужен только на самой первой инициализации шейдера акрила
                    // для этого окна: на медленной машине (VM) он ждёт сотни мс и это видно
                    // как полная перерисовка окна при переключении ET 3 -> 4.
                    const bool everPrimed = (GetPropW(hwnd, kWin10AcrylicEverProp) != nullptr);
                    kickWin10AcrylicSize = true;
                    kickWin10AcrylicFlush = !win10AlreadyAcrylic && !everPrimed;
                    if (!everPrimed)
                        SetPropW(hwnd, kWin10AcrylicEverProp, reinterpret_cast<HANDLE>(1));
                }

                {
                    std::lock_guard lock(g_win10AcrylicPrimedMutex);
                    if (g_win10AcrylicPrimed.size() > 256)
                    {
                        for (auto it = g_win10AcrylicPrimed.begin(); it != g_win10AcrylicPrimed.end(); )
                        {
                            if (!IsWindow(*it))
                                it = g_win10AcrylicPrimed.erase(it);
                            else
                                ++it;
                        }
                    }
                    g_win10AcrylicPrimed.insert(hwnd);
                }
            }
            else
            {
                // На Win10 (<22000) для уже получившего Glass backdrop root-окна не вызываем
                // повторно DwmEnableBlurBehindWindow(FALSE) на каждом REAPPLY/NCACTIVATE,
                // чтобы не сбрасывать состояние NC-рамки DWM.
                const bool skipWin10RedundantBlurReset =
                    !windowTransparent
                    && accent.AccentState != static_cast<DWORD>(ACCENT_STATE::ACCENT_DISABLED)
                    && Shared::RootBackdropPolicy::DidGlassApplyRootBackdrop(hwnd);
                if (!win10ShellTray && !skipWin10RedundantBlurReset)
                {
                    DwmMakeWindowTransparent(hwnd, windowTransparent);
                }

                // Переход с акрила на блюр (ET4 -> ET3) тоже требует пересборки accent:
                // без толчка окно продолжает рисоваться акрилом прошлого ET.
                if (win10AccentStateChanged && IsWindowVisible(hwnd))
                {
                    kickWin10AcrylicSize = true;
                    kickWin10AcrylicFlush = false;
                }
                {
                    std::lock_guard lock(g_win10AcrylicPrimedMutex);
                    g_win10AcrylicPrimed.erase(hwnd);
                }
            }
        }
        else if (!win10ShellTray)
        {
            DwmMakeWindowTransparent(hwnd, windowTransparent);
        }

        if (swcaFn)
        {
            WINDOWCOMPOSITIONATTRIBUTEDATA data{};
            data.dwAttribute = kWcaAccentPolicy;
            data.pvData      = &accent;
            data.cbData      = sizeof(accent);
            if (result)
                SetLastError(ERROR_SUCCESS);
            const BOOL swcaOk = swcaFn(hwnd, &data);
            const DWORD swcaErr = swcaOk ? 0u : GetLastError();

            if (result)
            {
                result->SetAttempted = TRUE;
                result->SetSucceeded = swcaOk;
                result->SetError = swcaErr;
                result->AccentFlags = accent.AccentFlags;
            }

            if (swcaOk)
            {
                SetPropDword(hwnd, kSwcaAppliedFlagsProp, accent.AccentFlags);
                SetPropDword(hwnd, kSwcaLastStateProp, accent.AccentState);
            }

            if (swcaOk && (isWin11AcrylicEffect || isWin10TintEffect))
            {
                SetPropDword(hwnd, kSwcaLastTintProp, accent.dwGradientColor);
                SetPropDword(hwnd, kSwcaTintCachedProp, 1u);
            }
            else if ((build >= 22000 && !isWin11AcrylicEffect)
                     || (build < 22000 && !isWin10TintEffect))
            {
                RemovePropW(hwnd, kSwcaLastTintProp);
                RemovePropW(hwnd, kSwcaTintCachedProp);
                RemovePropW(hwnd, kSwcaAppliedFlagsProp);
                RemovePropW(hwnd, kSwcaLastStateProp);
            }

            DebugLog(
                DBG_IMPORTANT,
                L"[GlassShared][SwcaBackdrop] SetWindowBackdrop hwnd=0x%p eff=%d "
                L"dropShadow=%d backdrop=%u AccentState=%u AccentFlags=0x%X "
                L"tintAbgr=0x%08X nc=%d transparent=%d flyout=%d swca=1 ok=%d err=%lu",
                hwnd,
                effectTypeReg,
                dropShadow ? 1 : 0,
                static_cast<unsigned>(backdropType),
                accent.AccentState,
                accent.AccentFlags,
                accent.dwGradientColor,
                ncRendering ? 1 : 0,
                windowTransparent ? 1 : 0,
                flyoutBackdrop ? 1 : 0,
                swcaOk ? 1 : 0,
                static_cast<unsigned long>(swcaErr));

            if (isWin10 && !flyoutBackdrop)
            {
                bool clipMarked = false;
                if (useWin10BlurRect && swcaOk)
                {
                    if (result)
                        SetLastError(ERROR_SUCCESS);
                    clipMarked = SetPropW(hwnd, kWin10BlurRectActiveProp, reinterpret_cast<HANDLE>(1)) != FALSE;
                    if (!result || clipMarked)
                    {
                        const HRESULT hr = UpdateWin10AccentBlurRect(hwnd, false, true, true);
                        if (result)
                            result->ClipResult = hr;
                    }
                    else
                    {
                        const DWORD error = GetLastError();
                        result->ClipResult = error ? HRESULT_FROM_WIN32(error) : E_FAIL;
                    }
                }
                else if (!result)
                {
                    SyncWin10AccentBlurRect(hwnd, /*reset=*/true);
                }

                // При отключении эффекта (включая остановку платформы / OnRootDetach)
                // сбрасываем маркер NC-политики, чтобы следующий запуск платформы снова
                // смог обработать оставшееся открытым окно.
                if (accent.AccentState == static_cast<DWORD>(ACCENT_STATE::ACCENT_DISABLED))
                {
                    RemovePropW(hwnd, kWin10NcPolicyRefreshedProp);
                    RemovePropW(hwnd, kWin10NcPolicyRefreshedLegacyProp);
                }

                // Win10 (<22000), эксперимент вариант 2: патчинг непрозрачного заголовка
                // окон, открытых ДО старта платформы. Новые окна в момент ATTACH скрыты
                // (!IsWindowVisible) — сразу помечаем их как обработанные; уже видимые
                // рамочные окна однократно проводим через SWP_HIDEWINDOW → SWCA → SWP_SHOWWINDOW.
                bool refreshedNcPolicy = false;
                if (!win10ShellTray && swcaOk
                    && accent.AccentState != static_cast<DWORD>(ACCENT_STATE::ACCENT_DISABLED)
                    && (!result || effectTypeReg != 0)
                    && GetPropW(hwnd, kWin10NcPolicyRefreshedProp) == nullptr)
                {
                    if (!IsWindowVisible(hwnd))
                    {
                        SetPropW(hwnd, kWin10NcPolicyRefreshedProp, reinterpret_cast<HANDLE>(1));
                        if (IsWin10ClipEligibleRootHwnd(hwnd))
                        {
                            DebugLog(
                                DBG_IMPORTANT,
                                L"[GlassShared][SwcaBackdrop] Win10TitlebarRefresh2 skip: hidden "
                                L"hwnd=0x%p style=0x%08X",
                                hwnd,
                                static_cast<DWORD>(GetWindowLongPtrW(hwnd, GWL_STYLE)));
                        }
                    }
                    else if (!IsIconic(hwnd))
                    {
                        SetPropW(hwnd, kWin10NcPolicyRefreshedProp, reinterpret_cast<HANDLE>(1));
                        if (IsWin10ExistingTitlebarRefreshEligible(hwnd))
                            refreshedNcPolicy = RefreshWin10ExistingTitlebarNcPolicy(hwnd, swcaFn, &data);
                    }
                }

                if (kickWin10AcrylicSize && swcaOk && (!result || effectTypeReg != 0))
                {
                    KickWin10AcrylicWindowSize(hwnd, kickWin10AcrylicFlush);
                    if (useWin10BlurRect && (!result || clipMarked))
                    {
                        const HRESULT hr = UpdateWin10AccentBlurRect(hwnd, false, true, true);
                        if (result)
                            result->ClipResult = hr;
                    }
                }
                else if (refreshedNcPolicy && useWin10BlurRect && (!result || clipMarked))
                {
                    const HRESULT hr = UpdateWin10AccentBlurRect(hwnd, false, true, true);
                    if (result)
                        result->ClipResult = hr;
                }
            }
        }
        else if (effectTypeReg == 3)
        {
            DWM_BLURBEHIND bb{};
            bb.dwFlags    = DWM_BB_ENABLE;
            bb.fEnable    = TRUE;
            bb.hRgnBlur   = CreateRectRgn(0, 0, -1, -1);
            DwmEnableBlurBehindWindow(hwnd, &bb);
            DeleteObject(bb.hRgnBlur);
        }

        // Win11 SWCA acrylic titlebar: caption NONE (+ optional blur/extend) и обязательный
        // откат при выходе из ET 4/5 / NoBackdrop / detach.
        if (win11AcrylicTitlebarRequested && win11AcrylicTitlebarMode >= 1u)
        {
            if (ApplyWin11AcrylicTitlebarFrame(hwnd, win11AcrylicTitlebarMode))
                ncRendering = TRUE;
        }
        else if (RestoreWin11AcrylicTitlebarFrame(hwnd))
        {
            ncRendering = TRUE;
        }

        // Приложение/DWM возвращают системный caption уже после нашего reapply
        // (WM_ACTIVATE/WM_ACTIVATEAPP идут после WM_NCACTIVATE). Отложенный
        // reassert выполняется на потоке-владельце после текущей очереди сообщений.
        if (win11AcrylicTitlebarRequested && win11AcrylicTitlebarMode >= 1u)
        {
            (void)PostMessageW(
                hwnd, WndCompat::WM_GLASS_SWCA_TITLEBAR_REASSERT, 0, 0);
        }

        // FIX: Для меню с анимацией и effectType=6-8 откладываем TriggerWindowNCRendering
        // до после cloaking, чтобы предотвратить мерцание тёмного кадра.
        // skipNcRendering=true передаётся из MenuEvents.cpp когда анимация включена.
        if (ncRendering && !skipNcRendering && !ShouldSkipNcRenderingTrigger(hwnd))
        {
#ifdef GLASS_ENABLE_LOGGING
            {
                DWORD       ownerPid = 0;
                const DWORD ownerTid = GetWindowThreadProcessId(hwnd, &ownerPid);
                const DWORD curTid   = GetCurrentThreadId();
                if (ownerTid != 0 && ownerTid != curTid)
                {
                    DebugLog(DBG_WARNING,
                        L"[GlassShared][SwcaBackdrop] TriggerWindowNCRendering с чужого потока "
                        L"hwnd=0x%p ownerTid=%lu curTid=%lu",
                        hwnd,
                        static_cast<unsigned long>(ownerTid),
                        static_cast<unsigned long>(curTid));
                }
            }
#endif
            DebugLog(DBG_IMPORTANT, L"[GlassShared][SwcaBackdrop] TriggerWindowNCRendering hwnd=0x%p", hwnd);
            TriggerWindowNCRendering(hwnd);
        }
        else if (ncRendering && skipNcRendering)
        {
            DebugLog(DBG_IMPORTANT, L"[GlassShared][SwcaBackdrop] SKIPPED TriggerWindowNCRendering hwnd=0x%p (skipNcRendering=true)", hwnd);
        }
    }

    void ApplyChromeFromBwmPart(HWND hwnd, bool darkMode, std::wstring_view part) noexcept
    {
        if (!hwnd || !IsWindow(hwnd))
            return;

        constexpr DWORD kLightGradient = RootSwcaRegistryQuery::kDefaultLightGradientArgb;
        constexpr DWORD kDarkGradient = RootSwcaRegistryQuery::kDefaultDarkGradientArgb;
        const bool rootVisuallyActive = [&]() noexcept -> bool {
            const HWND fg = GetForegroundWindow();
            if (!fg)
                return true;
            const HWND rWnd = GetAncestor(hwnd, GA_ROOT);
            const HWND rFg = GetAncestor(fg, GA_ROOT);
            return rWnd && rWnd == rFg;
        }();

        RootSwcaRegistryQuery::Snapshot rootSnap{};
        if (part == L"Root")
            RootSwcaRegistryQuery::QuerySnapshot(darkMode, rootVisuallyActive, rootSnap);

        const DWORD effectTypeRaw = (part == L"Root")
            ? rootSnap.effectType
            : EffectTypeQuery::ReadEffectiveEffectType(part);

        DWORD rootBackdropMode = 2u;
        if (part == L"Root")
        {
            if (!Shared::RootPolicyQuery::IsRootGlassRenderingEnabled())
                rootBackdropMode = 0u;
            else
                rootBackdropMode = Shared::RootPolicyQuery::ReadRootBackdropMode();
        }

        if (rootBackdropMode > 2u)
            rootBackdropMode = 2u;
        const bool useDwm = (rootBackdropMode == 1u);
        const bool disableBackdrop = (rootBackdropMode == 0u);

        // effectTypeRaw для Root уже engine-нативный (0-8), маппинг не нужен.
        const DWORD swcaEffectType = effectTypeRaw;

        const DWORD enableDropShadow = (part == L"Root")
            ? 0u
            : Shared::RegHelper::Get<DWORD>({ part, L"" }, L"EnableDropShadow", 0, 1);

        DWORD gradientArgb = kLightGradient;
        if (part == L"Root")
        {
            gradientArgb = rootSnap.gradientColorArgb;
        }
        else if (darkMode)
        {
            gradientArgb = Shared::RegHelper::Get<DWORD>(
                { part, L"" },
                L"DarkMode_GradientColor",
                kDarkGradient,
                1);
        }
        else
        {
            gradientArgb = Shared::RegHelper::Get<DWORD>(
                { part, L"" },
                L"LightMode_GradientColor",
                kLightGradient,
                1);
        }

        gradientArgb = Shared::DwmGlassOpacity::MergeGlassOpacityIntoArgb(gradientArgb, hwnd);

        const BYTE a = static_cast<BYTE>((gradientArgb >> 24) & 0xFF);
        const BYTE r = static_cast<BYTE>((gradientArgb >> 16) & 0xFF);
        const BYTE g = static_cast<BYTE>((gradientArgb >> 8) & 0xFF);
        const BYTE b = static_cast<BYTE>(gradientArgb & 0xFF);
        const DWORD accentAbgr =
            (static_cast<DWORD>(a) << 24) | (static_cast<DWORD>(b) << 16) | (static_cast<DWORD>(g) << 8) |
            static_cast<DWORD>(r);

        SetImmersiveDarkMode(hwnd, darkMode ? TRUE : FALSE);

        if (disableBackdrop)
        {
            SetWindowBackdrop(hwnd, FALSE, 0, 0);
            (void)Shared::WinApiUtils::EnableBlurBehindWindow(hwnd, false);
            (void)Shared::WinApiUtils::ExtendFrameIntoEntireClientArea(hwnd, false);
        }
        else if (useDwm)
        {
            SetWindowBackdrop(hwnd, FALSE, 0, 0);
            (void)Shared::WinApiUtils::EnableBlurBehindWindow(hwnd, true);
        }
        else
        {
            (void)Shared::WinApiUtils::EnableBlurBehindWindow(hwnd, false);
            (void)Shared::WinApiUtils::ExtendFrameIntoEntireClientArea(hwnd, false);
            SetWindowBackdrop(
                hwnd,
                enableDropShadow ? TRUE : FALSE,
                accentAbgr,
                static_cast<int>(swcaEffectType));
        }

        const bool colorUseNone =
            Shared::RegHelper::Get<DWORD>({ part, L"" }, L"NoBorderColor", 0, 1) != 0;

        bool colorUseDefault = true;
        DWORD borderColor = 0;
        if (!colorUseNone)
        {
            std::optional<DWORD> explicitColor;
            if (part == L"Root")
                explicitColor = rootSnap.borderColorArgb;
            else if (darkMode)
            {
                explicitColor = Shared::RegHelper::TryGet<DWORD>({ part, L"" }, L"DarkMode_BorderColor", 1);
            }
            else
            {
                explicitColor = Shared::RegHelper::TryGet<DWORD>({ part, L"" }, L"LightMode_BorderColor", 1);
            }

            if (explicitColor.has_value())
            {
                borderColor = explicitColor.value();
                colorUseDefault = false;
            }
        }

        DWM_WINDOW_CORNER_PREFERENCE cornerType = DWMWCP_DONOTROUND;
        if (Shared::SystemHelper::g_buildNumber >= 22000)
        {
            cornerType = static_cast<DWM_WINDOW_CORNER_PREFERENCE>(Shared::RegHelper::Get<DWORD>(
                { part, L"" },
                L"CornerType",
                static_cast<DWORD>(DWMWCP_ROUND),
                1));
        }

        ApplyBorderEffect(
            hwnd,
            darkMode,
            colorUseNone,
            colorUseDefault,
            borderColor,
            cornerType);

        DwmTransitionOwnedWindow(hwnd, DWMTRANSITION_OWNEDWINDOW_REPOSITION);
    }

    bool IsWin10AcrylicPrimed(HWND hwnd) noexcept
    {
        if (Shared::SystemHelper::g_buildNumber >= 22000 || !hwnd || !IsWindow(hwnd))
            return false;

        bool primed = false;
        {
            std::lock_guard lock(g_win10AcrylicPrimedMutex);
            primed = (g_win10AcrylicPrimed.find(hwnd) != g_win10AcrylicPrimed.end());
        }
        if (!primed)
            return false;

        if (const FnSWCA gwcaFn = ResolveGWCA())
        {
            ACCENT_POLICY curAccent{};
            WINDOWCOMPOSITIONATTRIBUTEDATA q{};
            q.dwAttribute = kWcaAccentPolicy;
            q.pvData      = &curAccent;
            q.cbData      = sizeof(curAccent);
            if (gwcaFn(hwnd, &q))
                return curAccent.AccentState == static_cast<DWORD>(ACCENT_STATE::ACCENT_ENABLE_ACRYLICBLURBEHIND);
        }
        return true;
    }

    void SyncWin10AccentBlurRect(HWND hwnd, bool reset, bool force, bool log) noexcept
    {
        (void)UpdateWin10AccentBlurRect(hwnd, reset, force, log);
    }

    static HRESULT UpdateWin10AccentBlurRect(HWND hwnd, bool reset, bool force, bool log,
        bool preserveOnResetFailure) noexcept
    {
        if (Shared::SystemHelper::g_buildNumber >= 22000 || !hwnd || !IsWindow(hwnd))
            return E_INVALIDARG;

        const bool hasProp = (GetPropW(hwnd, kWin10BlurRectActiveProp) != nullptr);

        if (reset)
        {
            const auto clearCache = [hwnd, hasProp]() noexcept
            {
                if (hasProp)
                    RemovePropW(hwnd, kWin10BlurRectActiveProp);
                std::lock_guard lock(g_win10BlurRectCacheMutex);
                g_win10BlurRectCache.erase(hwnd);
            };
            if (!preserveOnResetFailure)
                clearCache();

            HRESULT hr = S_FALSE;
            if (hasProp)
            {
                if (const FnDwmpUpdateAccentBlurRect fn = ResolveDwmpUpdateAccentBlurRect())
                {
                    const RECT rcReset{ -1, 0, 0, 0 };
                    hr = fn(hwnd, &rcReset);
                    if (log)
                    {
                        DebugLog(
                            DBG_IMPORTANT,
                            L"[GlassShared][SwcaBackdrop] SyncWin10AccentBlurRect RESET hwnd=0x%p hr=0x%08X",
                            hwnd,
                            static_cast<unsigned>(hr));
                    }
                }
                else
                {
                    hr = HRESULT_FROM_WIN32(ERROR_PROC_NOT_FOUND);
                }
            }
            if (preserveOnResetFailure && SUCCEEDED(hr))
                clearCache();
            return hr;
        }

        if (!hasProp)
            return HRESULT_FROM_WIN32(ERROR_NOT_FOUND);

        const FnDwmpUpdateAccentBlurRect fn = ResolveDwmpUpdateAccentBlurRect();
        if (!fn)
            return HRESULT_FROM_WIN32(ERROR_PROC_NOT_FOUND);

        const RECT rcBlur = ComputeWin10AccentBlurRect(hwnd);

        if (!force)
        {
            std::lock_guard lock(g_win10BlurRectCacheMutex);
            const auto it = g_win10BlurRectCache.find(hwnd);
            if (it != g_win10BlurRectCache.end() && EqualRect(&it->second, &rcBlur))
                return S_FALSE;
        }

        const HRESULT hr = fn(hwnd, &rcBlur);
        if (SUCCEEDED(hr))
        {
            std::lock_guard lock(g_win10BlurRectCacheMutex);
            if (g_win10BlurRectCache.size() > 256)
            {
                for (auto it = g_win10BlurRectCache.begin(); it != g_win10BlurRectCache.end(); )
                {
                    if (!IsWindow(it->first))
                        it = g_win10BlurRectCache.erase(it);
                    else
                        ++it;
                }
            }
            g_win10BlurRectCache[hwnd] = rcBlur;
        }

        if (log && (force || FAILED(hr)))
        {
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassShared][SwcaBackdrop] SyncWin10AccentBlurRect hwnd=0x%p "
                L"rect=(%ld,%ld,%ld,%ld) force=%d hr=0x%08X",
                hwnd,
                rcBlur.left, rcBlur.top, rcBlur.right, rcBlur.bottom,
                force ? 1 : 0,
                static_cast<unsigned>(hr));
        }
        return hr;
    }

    void SetWin10SizeMoveActive(HWND hwnd, bool active) noexcept
    {
        if (Shared::SystemHelper::g_buildNumber >= 22000 || !hwnd || !IsWindow(hwnd))
            return;

        if (active)
        {
            if (IsSwcaTintAnimationActive(hwnd))
            {
                (void)ApplySwcaTintAnimationFinalFrame(hwnd);
                CancelSwcaTintAnimation(hwnd);
            }
            SetPropW(hwnd, kWin10InSizeMoveProp, reinterpret_cast<HANDLE>(1));
        }
        else
        {
            RemovePropW(hwnd, kWin10InSizeMoveProp);
            SyncWin10AccentBlurRect(hwnd, /*reset=*/false, /*force=*/true);
        }
    }

    bool IsWin10AcrylicKickActive(HWND hwnd) noexcept
    {
        return Shared::SystemHelper::g_buildNumber < 22000
            && hwnd
            && GetPropW(hwnd, kWin10InAcrylicKickProp) != nullptr;
    }

    void NotifyWin10AcrylicKickSuppressed() noexcept
    {
        g_win10KickSuppressedCount.fetch_add(1u, std::memory_order_relaxed);
    }

    void ClearWin10AccentBlurRectCache(HWND hwnd) noexcept
    {
        if (Shared::SystemHelper::g_buildNumber >= 22000 || !hwnd)
            return;

        if (IsWindow(hwnd))
            (void)RestoreWin10AcrylicAnimHeight(hwnd);

        RemovePropW(hwnd, kWin10BlurRectActiveProp);
        RemovePropW(hwnd, kWin10FrameInsetsProp);
        RemovePropW(hwnd, kWin10InSizeMoveProp);
        RemovePropW(hwnd, kWin10InAcrylicKickProp);
        RemovePropW(hwnd, kWin10AcrylicHeightShrunkProp);
        RemovePropW(hwnd, kWin10NcPolicyRefreshedProp);
        RemovePropW(hwnd, kWin10NcPolicyRefreshedLegacyProp);
        RemovePropW(hwnd, L"GlassPlatform.Win10NcPolicyRefreshed");
        std::lock_guard lock(g_win10BlurRectCacheMutex);
        g_win10BlurRectCache.erase(hwnd);
    }
} // namespace Shared::SwcaBackdrop
