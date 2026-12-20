#include "WndPch.h"
#include "Tracker/WindowClassifier.h"
#include "Tracker/WindowClassUtils.h"
#include <Controls/TCoolBarSubclass.h>
#include <GlassDelphiPanel.h>
#include <GlassDelphiButtonGroups.h>
#include <ExplorerCompatHostPolicy.h>
#include <RootBackdropPolicy.h>
#include <SystemHelper.h>
#include "Patch/PatchLibrary.h"

#include <array>
#include <algorithm>
#include <atomic>
#include <cstdio>

// ─────────────────────────────────────────────────────────────────────────────
//  Helpers
// ─────────────────────────────────────────────────────────────────────────────

// Дочернее окно внутри дерева Progman (рабочий стол) или панели задач — не классифицируем.
// Иначе SysListView32 рабочего стола и прочие контроли получают ListView_Attach и т.д. (BWM WinHandler).
static bool IsUnderShellDesktopOrTrayRoot(HWND hwnd) noexcept
{
    HWND hRoot = GetAncestor(hwnd, GA_ROOT);
    if (!hRoot || hRoot == hwnd)
        return false;
    return WndCompat::IsWindowClass(hRoot, L"Progman");
}

// Строгое сравнение без учёта регистра, БЕЗ снятия точки.
// Точка сохраняется как признак WinForms-класса.
static bool Equals(const std::wstring& a, const wchar_t* b)
{
    return _wcsicmp(a.c_str(), b) == 0;
}

[[nodiscard]] static bool HasPrefixI(const std::wstring& cls, const wchar_t* pref, size_t n) noexcept
{
    return cls.size() >= n && _wcsnicmp(cls.c_str(), pref, n) == 0;
}

// Подстрока без учёта регистра (для фильтров BWM-стиля).
[[nodiscard]] static bool ContainsSubstrI(const std::wstring& s, const wchar_t* needle) noexcept
{
    const size_t n = wcslen(needle);
    if (s.size() < n)
        return false;
    for (size_t i = 0; i + n <= s.size(); ++i)
    {
        if (_wcsnicmp(s.c_str() + i, needle, n) == 0)
            return true;
    }
    return false;
}

// ATL: + непустой суффикс из [0-9A-Fa-f] — нестабильное имя vtable; GenericContainer + Root_Attach (паритет BWM WinSubclassProc).
[[nodiscard]] static bool IsAtlHexSuffixClass(const std::wstring& cls) noexcept
{
    if (!HasPrefixI(cls, L"ATL:", 4))
        return false;
    const wchar_t* tail = cls.c_str() + 4;
    if (*tail == L'\0')
        return false;
    for (const wchar_t* p = tail; *p; ++p)
    {
        const wchar_t c = *p;
        if (!((c >= L'0' && c <= L'9') || (c >= L'A' && c <= L'F') || (c >= L'a' && c <= L'f')))
            return false;
    }
    return true;
}

// Выделяет базовое имя класса из ATL:<BaseClass> (без префикса "ATL:").
[[nodiscard]] static const wchar_t* ExtractAtlSuperclassBase(const std::wstring& cls) noexcept
{
    if (!HasPrefixI(cls, L"ATL:", 4))
        return nullptr;
    const wchar_t* tail = cls.c_str() + 4;
    return (*tail != L'\0') ? tail : nullptr;
}

// Строгий список стандартных Win32/ComCtl32/RichEdit-классов, для которых
// суперклассы ATL:<BaseClass> направляются на штатные обработчики GlassPlatform.
// Произвольные ATL:* (например, ATL:CustomCanvas) остаются в Ignored.
[[nodiscard]] static bool IsSupportedAtlWin32Class(const wchar_t* base) noexcept
{
    if (!base || *base == L'\0')
        return false;

    static constexpr const wchar_t* kSupported[] =
    {
        L"Button",
        L"Static",
        L"SysLink",
        L"Edit",
        L"RichEdit20W",
        L"RICHEDIT50W",
        L"ListBox",
        L"ComboBox",
        L"ComboBoxEx32",
        L"ComboLBox",
        L"SysListView32",
        L"SysTreeView32",
        L"SysTabControl32",
        L"msctls_progress32",
        L"msctls_statusbar32",
        L"msctls_trackbar32",
        L"msctls_updown32",
        L"SysHeader32",
        L"SysAnimate32",
        L"ScrollBar",
        L"SysDateTimePick32",
        L"SysMonthCal32",
        L"SysIPAddress32",
        L"msctls_hotkey32",
        L"ReBarWindow32",
        L"ToolbarWindow32",
        L"tooltips_class32",
    };

    for (const wchar_t* name : kSupported)
    {
        if (_wcsicmp(base, name) == 0)
            return true;
    }
    return false;
}

// Шум / неподдерживаемые ATL/WTL → Ignored до контейнера 5.5 (без Root_Attach).
[[nodiscard]] static bool IsAtlWtlNoiseOrUnknown(const std::wstring& cls) noexcept
{
    if (ContainsSubstrI(cls, L".NET-BroadcastEventWindow"))
        return true;
    // Не затрагивает «AfxWnd42u» и подобные без подстроки «Afx:».
    if (ContainsSubstrI(cls, L"Afx:"))
        return true;

    if (HasPrefixI(cls, L"WTL_", 4) && !Equals(cls, L"WTL_SearchBand"))
        return true;

    if (!HasPrefixI(cls, L"ATL:", 4))
        return false;

    // ATL:+hex — WS_CHILD-контейнер (BWM: !IsControlSubClass → WinSubclassProc), не шум.
    if (IsAtlHexSuffixClass(cls))
        return false;

    const wchar_t* tail = ExtractAtlSuperclassBase(cls);
    if (!tail)
        return true;

    return !IsSupportedAtlWin32Class(tail);
}

// ─────────────────────────────────────────────────────────────────────────────
//  ЖЁСТКИЙ БЛОК‑ЛИСТ (всегда Ignored)
// ─────────────────────────────────────────────────────────────────────────────
bool WindowClassifier::IsHardBlockedClass(const std::wstring& cls)
{
    // Единый список строк: Shared::RootBackdropPolicy::IsNormalizedClassBackdropExempt (RootBackdropPolicy.cpp).
    return Shared::RootBackdropPolicy::IsNormalizedClassBackdropExempt(cls);
}

// ─────────────────────────────────────────────────────────────────────────────
//  МЯГКИЙ БЛОК‑ЛИСТ (Ignored, если не Root)
// ─────────────────────────────────────────────────────────────────────────────
bool WindowClassifier::IsSoftBlockedClass(const std::wstring& cls)
{
    static const std::array softList
    {
        L"Breadcrumb Parent",
        L"TrayClockWClass",
        L"ApplicationFrameWindow",
        L"ApplicationFrameTitleBarWindow",
        L"SearchEditBoxWrapperClass",
        L"Windows.Internal.Shell.TabProxyWindow",
    };

    return std::ranges::any_of(softList, [&](auto s) { return Equals(cls, s); });
}

// ─────────────────────────────────────────────────────────────────────────────
//  TRAY
// ─────────────────────────────────────────────────────────────────────────────
bool WindowClassifier::IsTrayWindow(const std::wstring& cls)
{
    return Equals(cls, L"Shell_TrayWnd") ||
        Equals(cls, L"Shell_SecondaryTrayWnd");
}

// ─────────────────────────────────────────────────────────────────────────────
//  POPUP (меню, тултипы)
// ─────────────────────────────────────────────────────────────────────────────
bool WindowClassifier::IsPopupWindow(HWND hwnd, const std::wstring& cls)
{
    LONG style = GetWindowLongW(hwnd, GWL_STYLE);
    if (!(style & WS_POPUP))
        return false;

    if (Equals(cls, L"#32768"))           return true;  // системное меню
    if (Equals(cls, L"tooltips_class32")) return true;  // тултипы Win32
    if (Equals(cls, L"ATL:tooltips_class32")) return true;  // суперкласс тултипа ATL
    if (Equals(cls, L"MicrosoftWindowsTooltip")) return true;  // WinUI/оболочка (класс как у tooltips_class32)
    if (Equals(cls, L"THintWindow"))      return true;  // Delphi тултипы
    if (Equals(cls, L"KbxLabelClass"))    return true;  // Delphi label popup

    return false;
}

// ─────────────────────────────────────────────────────────────────────────────
//  SPECIAL (DropDown-специфичные popup-окна)
// ─────────────────────────────────────────────────────────────────────────────
bool WindowClassifier::IsSpecialWindow(HWND hwnd, const std::wstring& cls, ControlKind& outKind)
{
    if (Equals(cls, L"SHELLDLL_DefView") ||
        Equals(cls, L"ShellTabWindowClass") ||
        Equals(cls, L"DetailsPaneHwndHostClass") ||
        Equals(cls, L"FileExplorer_FolderViewIsland"))
    {
        outKind = ControlKind::FileExplorerIslandContainer;
        return true;
    }

    if (Equals(cls, L"ListviewPopup"))
    {
        outKind = ControlKind::ListviewPopup;
        return true;
    }
    if (Equals(cls, L"ViewControlClass"))
    {
        outKind = ControlKind::ViewControl;
        return true;
    }
    if (Equals(cls, L"Microsoft.UI.Content.DesktopChildSiteBridge"))
    {
        outKind = ControlKind::WinUiDesktopBridge;
        return true;
    }
    if (Equals(cls, L"Windows.UI.Composition.DesktopWindowContentBridge"))
    {
        outKind = ControlKind::WinUiContentBridge;
        return true;
    }
    if (Equals(cls, L"Microsoft.UI.Content.PopupWindowSiteBridge"))
    {
        outKind = ControlKind::WinUiPopupBridge;
        return true;
    }
    const bool isChild = (GetWindowLongW(hwnd, GWL_STYLE) & WS_CHILD) != 0;
    // ComboLBox — нативный popup без WS_CHILD, классифицируется как Special
    if (Equals(cls, L"ComboLBox") || (!isChild && Equals(cls, L"ATL:ComboLBox")))
    {
        outKind = ControlKind::ComboLBox;
        return true;
    }
    // ATL:LISTBOX без WS_CHILD — тот же сценарий хуков ComboLBox (popup);
    // с WS_CHILD — обычный дочерний ListBox (уходит в IsControlWindow).
    if (!isChild && Equals(cls, L"ATL:LISTBOX"))
    {
        outKind = ControlKind::Atl_ListBox;
        return true;
    }


    return false;
}

// ─────────────────────────────────────────────────────────────────────────────
//  IsNetUiRibbonToolWindow
// ─────────────────────────────────────────────────────────────────────────────

bool WindowClassifier::IsNetUiRibbonToolWindow(HWND hwnd) noexcept
{
    if (!hwnd || !IsWindow(hwnd))
        return false;
    const std::wstring cls = WndCompat::NormalizeWindowClass(hwnd);
    return GetControlKind(cls) == ControlKind::NetUiToolWindow;
}

// ─────────────────────────────────────────────────────────────────────────────
//  IsCommonDialogHeaderPieWindow
//
//  «Пирог» шапки общего диалога: навигационные кнопки (ToolbarWindow32), крошки
//  (Breadcrumb Parent), rebar с полосой адреса. В PopupOnly такие окна не получают
//  стекло (был бы «патч» поверх чужого диалога), поэтому аттачить их нельзя.
//  Применение: WinEventHandler (ToolBar/ReBar, PopupOnly) + ToolBar_Attach.
//  Flyout-попапы (GA_ROOT == сам попап, например стопка «Настройки вида») сюда
//  НЕ попадают — их аттачить можно.
// ─────────────────────────────────────────────────────────────────────────────
bool WindowClassifier::IsCommonDialogHeaderPieWindow(HWND hwnd) noexcept
{
    if (!hwnd || !IsWindow(hwnd))
        return false;

    // Для flyout GA_ROOT == сам flyout; диалоговый toolbar/rebar — GA_ROOT == #32770.
    const HWND root = GetAncestor(hwnd, GA_ROOT);
    if (root && root != hwnd)
    {
        if (WndCompat::IsWindowClass(root, L"#32770")
            || WndCompat::IsWindowClass(root, L"CabinetWClass")
            || WndCompat::IsWindowClass(root, L"ExploreWClass"))
            return true;
    }

    // Хлебные крошки: дочерний контрол под «Breadcrumb Parent» — тот же «пирог».
    HWND cur = hwnd;
    for (int depth = 0; cur && depth < 16; ++depth)
    {
        if (!IsWindow(cur))
            break;
        if (WndCompat::IsWindowClass(cur, L"Breadcrumb Parent"))
            return true;
        HWND parent = GetParent(cur);
        if (!parent || parent == cur)
            break;
        cur = parent;
    }
    return false;
}

// ─────────────────────────────────────────────────────────────────────────────
//  IsUnderDropDownAncestor
//
//  PopupOnly: окно лежит внутри flyout-попапа Explorer («DropDown») или внутри его
//  списочного корпуса («ListviewPopup») — оба класса приаттачиваются всегда
//  (см. WinEventHandler: DropDown_AttachIfNeeded / ListviewPopup_Attach).
//  Дочерние контролы таких попапов (например, SysListView32 выпадающего списка окна
//  вида) в PopupOnly аттачить и рендерить glass, как в Full.
//  Каскад Limited depth, без рекурсии: окно может быть «сиротой» к моменту CREATE.
// ─────────────────────────────────────────────────────────────────────────────
bool WindowClassifier::IsUnderDropDownAncestor(HWND hwnd) noexcept
{
    if (!hwnd || !IsWindow(hwnd))
        return false;

    HWND cur = GetParent(hwnd);
    for (int depth = 0; cur && depth < 8; ++depth)
    {
        if (!IsWindow(cur))
            return false;
        if (WndCompat::IsWindowClass(cur, L"DropDown")
            || WndCompat::IsWindowClass(cur, L"ListviewPopup"))
            return true;
        HWND parent = GetParent(cur);
        if (!parent || parent == cur)
            break;
        cur = parent;
    }
    return false;
}

// ─────────────────────────────────────────────────────────────────────────────
//  GetControlKind
//
//  Принимает нормализованное имя (NormalizeWindowClass):
//    Win32/Delphi/MFC/wx → "Button", "SysListView32", ...
//    WinForms            → ".BUTTON", ".SysListView32", ...
//
//  Сравнения строгие (_wcsicmp без снятия точки).
//  WinForms-классы возвращают отдельные ControlKind::WinForms_*.
//  Стабильные ATL:/WTL_* — ControlKind::Atl_* / Wtl_*.
// ─────────────────────────────────────────────────────────────────────────────
ControlKind WindowClassifier::GetControlKind(const std::wstring& cls)
{
    // ═══════════════════════════════════════════════════════════════════════
    //  WinForms (точка-префикс) — проверяем первыми, т.к. имена перекрываются
    //  с Win32 после case-fold (например ".Button" vs "Button")
    // ═══════════════════════════════════════════════════════════════════════

    if (Equals(cls, L".BUTTON"))            return ControlKind::WinForms_Button;
    if (Equals(cls, L".STATIC"))            return ControlKind::WinForms_Static;
    if (Equals(cls, L".EDIT"))              return ControlKind::WinForms_Edit;
    if (Equals(cls, L".RichEdit20W"))       return ControlKind::WinForms_RichEdit20W;
    if (Equals(cls, L".RICHEDIT50W"))       return ControlKind::WinForms_RichEdit50W;
    if (Equals(cls, L".LISTBOX"))           return ControlKind::WinForms_ListBox;
    if (Equals(cls, L".SysListView32"))     return ControlKind::WinForms_ListView;
    if (Equals(cls, L".SysTabControl32"))   return ControlKind::WinForms_TabControl;
    if (Equals(cls, L".SysDateTimePick32")) return ControlKind::WinForms_DateTimePicker;
    if (Equals(cls, L".COMBOBOX"))          return ControlKind::WinForms_ComboBox;
    // .Window — WinForms Form/Panel, встроенный как дочернее окно.
    // Особая обработка: снять WS_EX_CLIENTEDGE (см. BWM WinHandler.cpp).
    if (Equals(cls, L".Window"))            return ControlKind::WinForms_Window;
    // ── DirectUI / NetUI ─────────────────────────────────────────────────────
    if (Equals(cls, L"DirectUIHWND"))
        return ControlKind::DirectUI;
    if (Equals(cls, L"NetUIHWND"))
        return ControlKind::NetUI;
    // Popup-окна меню ленты Office (BWM WinHandler: ApplyEffect DropDown)
    if (Equals(cls, L"Net UI Tool Window") ||
        Equals(cls, L"Net UI Tool Window Layered"))
        return ControlKind::NetUiToolWindow;
    // Кастомный C#/WinForms таб-контрол в mmc.exe (BWM PaintHandler: MFC42u.dll + AMCCustomTab)
    if (Equals(cls, L"AMCCustomTab"))
        return ControlKind::AMCCustomTab;

    // Shell-проводник (GA_ROOT): WinEvent → DispatchExplorerRootAttachToOwnerThread → ExplorerRoot::Attach.
    // Не смешивать с Root_Attach / RootSubclassProc (см. RootSubclass.h, GLASS_DIAG_EXPLORER_USE_ROOT_SUBCLASS).
    if (Equals(cls, L"CabinetWClass") || Equals(cls, L"ExploreWClass"))
        return ControlKind::FileExplorerShellRoot;

    // ── ATL / WTL (стабильные литералы имени класса) ─────────────────────────
    if (Equals(cls, L"ATL:EDIT"))
        return ControlKind::Atl_Edit;
    if (Equals(cls, L"ATL:ToolbarWindow32"))
        return ControlKind::Atl_ToolBar;
    if (Equals(cls, L"ATL:LISTBOX"))
        return ControlKind::Atl_ListBox;
    if (Equals(cls, L"WTL_SearchBand"))
        return ControlKind::Wtl_SearchBand;
    // Остальные суперклассы ATL:<Win32Class> из строгого списка направляем
    // на стандартные ветки ControlKind без дублирования кейсов в WinEventHandler.
    if (const wchar_t* atlBase = ExtractAtlSuperclassBase(cls);
        atlBase && IsSupportedAtlWin32Class(atlBase))
    {
        return GetControlKind(atlBase);
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  Win32 / Delphi / MFC / wxWidgets
    // ═══════════════════════════════════════════════════════════════════════

    // ── Button ───────────────────────────────────────────────────────────────
    // TGroupButton is TRadioGroup's native TRadioButton descendant (VCL ExtCtrls).
    if (Equals(cls, L"Button") ||
        Equals(cls, L"TButton") ||
        Equals(cls, L"TBitBtn") ||
        Equals(cls, L"TCheckBox") ||
        Equals(cls, L"TRadioButton") ||
        Equals(cls, L"TGroupButton"))
        return ControlKind::Button;

    // ── Static / SysLink ─────────────────────────────────────────────────────
    // TLinkLabel идёт по пути нативного SysLink: тот же Static-путь
    // (StaticHooks/Static_Attach) отвечает за текст ссылки.
    if (Equals(cls, L"Static") ||
        Equals(cls, L"TStatic") ||
        Equals(cls, L"TStaticText") ||
        Equals(cls, L"SysLink") ||
        Equals(cls, L"TLinkLabel") ||
        Equals(cls, L"Link Window"))
        return ControlKind::Static;

    // ── Edit ─────────────────────────────────────────────────────────────────
    if (Equals(cls, L"Edit") ||
        Equals(cls, L"TEdit") ||
        Equals(cls, L"TLabeledEdit") ||
        Equals(cls, L"TButtonedEdit") ||
        Equals(cls, L"TMaskEdit") ||
        Equals(cls, L"TSearchBox") ||
        Equals(cls, L"TNumberBox") ||
        Equals(cls, L"TSpinEdit") ||
        Equals(cls, L"THotKey") ||
        Equals(cls, L"msctls_hotkey32") ||
        Equals(cls, L"SysIPAddress32") ||
        Equals(cls, L"TMemo") ||
        Equals(cls, L"TInplaceEdit") ||
        Equals(cls, L"TInplaceEditList"))
        return ControlKind::Edit;

    // ── RichEdit ─────────────────────────────────────────────────────────────
    if (Equals(cls, L"RichEdit20W"))
        return ControlKind::RichEdit20W;

    if (Equals(cls, L"TRichEdit") || Equals(cls, L"RICHEDIT50W"))
        return ControlKind::RichEdit50W;

    // ── ComboLBox (popup — классифицируется через IsSpecialWindow; только нативный класс)
    if (Equals(cls, L"ComboLBox"))
        return ControlKind::ComboLBox;

    // ── Internet Explorer / WebBrowser (Trident) ─────────────────────────────
    if (Equals(cls, L"Internet Explorer_Server"))
        return ControlKind::InternetExplorer_Server;

    // ── ListBox ──────────────────────────────────────────────────────────────
    if (Equals(cls, L"ListBox") ||
        Equals(cls, L"TListBox") ||
        Equals(cls, L"TCheckListBox") ||
        Equals(cls, L"TColorListBox") ||
        // TFileListBox/TDirectoryListBox — тоже TCustomListBox, рисуют строку
        // сами (owner-draw: значок + имя), поэтому идут тем же маршрутом.
        Equals(cls, L"TFileListBox") ||
        Equals(cls, L"TDirectoryListBox"))
        return ControlKind::ListBox;

    // ── ComboBox ─────────────────────────────────────────────────────────────
    if (Equals(cls, L"ComboBox") ||
        Equals(cls, L"TComboBox") ||
        Equals(cls, L"TColorBox") ||
        Equals(cls, L"TDriveComboBox") ||
        Equals(cls, L"TFilterComboBox"))
        return ControlKind::ComboBox;

    // ── ComboBoxEx32 ────────────────────────────────────────────────────────
    if (Equals(cls, L"ComboBoxEx32"))
        return ControlKind::ComboBoxEx32;

    // ── ListView ─────────────────────────────────────────────────────────────
    if (Equals(cls, L"SysListView32") ||
        Equals(cls, L"TListView") ||
        Equals(cls, L"TSystemListView"))
        return ControlKind::ListView;

    // ── TreeView ─────────────────────────────────────────────────────────────
    if (Equals(cls, L"SysTreeView32") ||
        Equals(cls, L"TTreeView") ||
        Equals(cls, L"TResTreeView"))
        return ControlKind::TreeView;

    // ── TabControl ───────────────────────────────────────────────────────────
    if (Equals(cls, L"SysTabControl32") ||
        Equals(cls, L"TTabControl") ||
        Equals(cls, L"TPageControl") ||
        Equals(cls, L"_wx_SysTabCtl32"))
        return ControlKind::TabControl;

    // ── ProgressBar ──────────────────────────────────────────────────────────
    if (Equals(cls, L"msctls_progress32") ||
        Equals(cls, L"TProgressBar"))
        return ControlKind::ProgressBar;

    // ── StatusBar ────────────────────────────────────────────────────────────
    if (Equals(cls, L"msctls_statusbar32") ||
        Equals(cls, L"TStatusBar"))
        return ControlKind::StatusBar;

    // ── TrackBar ─────────────────────────────────────────────────────────────
    if (Equals(cls, L"msctls_trackbar32") || Equals(cls, L"TTrackBar"))
        return ControlKind::TrackBar;

    // ── UpDown ───────────────────────────────────────────────────────────────
    if (Equals(cls, L"msctls_updown32") ||
        Equals(cls, L"TUpDown"))
        return ControlKind::UpDown;

    // ── Header ───────────────────────────────────────────────────────────────
    // THeaderControl — Delphi-обёртка вокруг SysHeader32: тот же Header-путь
    // (HeaderHooks/Header_Attach).
    if (Equals(cls, L"SysHeader32") || Equals(cls, L"THeaderControl"))
        return ControlKind::Header;

    // ── Animate ──────────────────────────────────────────────────────────────
    if (Equals(cls, L"SysAnimate32"))
        return ControlKind::Animate;

    // ── ScrollBar ────────────────────────────────────────────────────────────
    if (Equals(cls, L"ScrollBar") || Equals(cls, L"TScrollBar"))
        return ControlKind::ScrollBar;

    // ── DateTimePicker ───────────────────────────────────────────────────────
    if (Equals(cls, L"SysDateTimePick32") || Equals(cls, L"TDateTimePicker"))
        return ControlKind::DateTimePicker;

    // ── MonthCal ─────────────────────────────────────────────────────────────
    // TMonthCalendar — Delphi-обёртка вокруг SysMonthCal32: тот же MonthCal-путь
    // (MonthCalHooks/MonthCal_Attach).
    if (Equals(cls, L"SysMonthCal32") || Equals(cls, L"TMonthCalendar"))
        return ControlKind::MonthCal;

    // ── ReBar ────────────────────────────────────────────────────────────────
    if (Equals(cls, L"ReBarWindow32") || Equals(cls, L"SizeableRebar"))
        return ControlKind::ReBar;

    // ── CoolBar (Delphi TCoolBar) ────────────────────────────────────────────
    // Зонд GetClassNameW: TCoolBar; нормализатор НЕ снимает префикс T.
    // Общий предикат с attach/catch-up/rescan; CoolBar — прежний алиас.
    // Свой путь: TCoolBarSubclass + delphi/TCoolBarDraw, не generic rebar.
    if (WndCompat::CoolBar_IsClassName(cls.c_str()))
        return ControlKind::CoolBar;

    // ── ToolBar ──────────────────────────────────────────────────────────────
    if (Equals(cls, L"ToolbarWindow32") || Equals(cls, L"TToolBar"))
        return ControlKind::ToolBar;

    // ── Delphi-контейнеры ────────────────────────────────────────────────────
    if (Equals(cls, L"TGroupBox") || Equals(cls, L"TRadioGroup") ||
        Equals(cls, L"TCard") || Equals(cls, L"TTabSheet") ||
        GlassShared::IsDelphiPanelClassName(cls.c_str()) ||
        GlassShared::IsDelphiButtonGroupsClassName(cls.c_str()))
        return ControlKind::DelphiContainer;

    // ── Прочие WS_CHILD контейнеры ───────────────────────────────────────────
    if (Equals(cls, L"AutoIt v3 GUI") ||
        Equals(cls, L"#32770") ||
        Equals(cls, L"AfxWnd42u") ||
        Equals(cls, L"NamespaceTreeControl"))
        return ControlKind::GenericContainer;

    if (IsAtlHexSuffixClass(cls))
        return ControlKind::GenericContainer;

    return ControlKind::Unknown;
}

// ─────────────────────────────────────────────────────────────────────────────
//  CONTROL (WS_CHILD)
// ─────────────────────────────────────────────────────────────────────────────
bool WindowClassifier::IsControlWindow(HWND hwnd, const std::wstring& cls, ControlKind& outKind)
{
    LONG style = GetWindowLongW(hwnd, GWL_STYLE);
    if (!(style & WS_CHILD))
        return false;

    // Дочерний ATL:LISTBOX с WS_CHILD обслуживается штатным ListBox_Attach,
    // тогда как ControlKind::Atl_ListBox зарезервирован за popup ComboLBox.
    outKind = Equals(cls, L"ATL:LISTBOX") ? ControlKind::ListBox : GetControlKind(cls);
    // WS_CHILD всегда считается Control; Unknown доходит в WinEvent CREATE (case Unknown → Root_Attach при Full).
    return true;
}

// ─────────────────────────────────────────────────────────────────────────────
//  Classify
// ─────────────────────────────────────────────────────────────────────────────
ClassifyResult WindowClassifier::Classify(HWND hwnd)
{
    if (!IsWindow(hwnd))
        return {};

    // Wizard preview blocks GlassSettings: custom WM_PAINT, без Unknown→Root_Attach.
    if (WndCompat::IsGlassSettingsBitmapSwitchHwnd(hwnd))
        return {};

    std::wstring cls = WndCompat::NormalizeWindowClass(hwnd);

    // Delphi использует TApplication как служебное окно маршрутизации VCL,
    // а не как форму для glass-rendering. Не меняем его WndProc/subclass.
    if (Equals(cls, L"TApplication"))
        return {};

    // RTL AllocateHWnd/DeallocateHWnd: DeallocateHWnd считывает WNDPROC
    // до DestroyWindow и освобождает его как Delphi thunk. Comctl subclass
    // подменяет WNDPROC, поэтому служебный TPUtilWindow нельзя subclass-ить.
    if (Equals(cls, L"TPUtilWindow"))
        return {};

    // 0. Win11 CoreWindow: SEH/ShellHost/SMEH/SearchHost — Special; иначе Ignored (никогда Root).
    //    Класс остаётся в kHardList (SWCA-exempt).
    if (Equals(cls, L"Windows.UI.Core.CoreWindow"))
    {
        const bool ncHost = Shared::RootBackdropPolicy::IsShellNotificationHostProcess();
        const bool startHost = Shared::RootBackdropPolicy::IsStartMenuHostProcess();
        const bool searchHost = Shared::RootBackdropPolicy::IsSearchHostProcess();
        const bool win11 = Shared::SystemHelper::g_buildNumber >= 22000;
        if (win11 && ncHost)
            return { WindowRole::Special, ControlKind::ShellNotificationCore };
        // Start + Search: один Special kind → UICompat Start registry (Windhawk parity).
        if (win11 && (startHost || searchHost))
            return { WindowRole::Special, ControlKind::ShellStartMenuCore };
        return {};
    }

    // 0b. ShellHost Quick Settings (24H2+): ControlCenterWindow — тот же NC-контур UICompat
    //     (Windhawk: SEH→CoreWindow, ShellHost→ControlCenterWindow). Никогда Root.
    if (Equals(cls, L"ControlCenterWindow"))
    {
        const bool win11 = Shared::SystemHelper::g_buildNumber >= 22000;
        if (win11 && Shared::RootBackdropPolicy::IsShellNotificationHostProcess())
            return { WindowRole::Special, ControlKind::ShellNotificationCore };
        return {};
    }

    // 1. Жёсткий блок‑лист
    if (IsHardBlockedClass(cls))
        return {};

    // 1а. Пользовательский патч (.glasspatch): применяется после hard-block и до
    //     ATL-шума. Системные окна (tray, поддерево Progman, host-мосты, DropDown,
    //     #32768) — под runtime-гардами; если патчей нет — один atomic-загруз.
    if (WndCompat::PatchLibrary::HasRules() && !IsTrayWindow(cls) &&
        !IsUnderShellDesktopOrTrayRoot(hwnd) &&
        !Shared::ExplorerCompatHostPolicy::IsHostWindowClass(cls) &&
        !Equals(cls, L"DropDown") && !Equals(cls, L"#32768"))
    {
        if (std::optional<ClassifyResult> patched =
                WndCompat::PatchLibrary::TryClassify(hwnd, cls))
        {
            return *patched;
        }
    }

    // 1b. ATL/WTL: нестабильные и неизвестные имена — Ignored (до 5.5 и без Root)
    if (IsAtlWtlNoiseOrUnknown(cls))
        return {};

    // 1c. DropDown — top-level оболочка ListviewPopup; attach через ListviewPopup_Attach,
    //     не через WndHandler. Не в kHardList, чтобы GlassAttachGate не блокировал дочерние окна.
    if (Equals(cls, L"DropDown"))
        return {};

    // 1d. WinUI host HWND — только explorer.exe + DesktopChildSiteBridge → ExplorerCompat; иначе Ignored.
    if (Shared::ExplorerCompatHostPolicy::IsHostWindowClass(cls)
        && !Shared::ExplorerCompatHostPolicy::ShouldWndCompatHandleHostWindow(cls))
        return {};

    // 2. Tray
    if (IsTrayWindow(cls))
        return { WindowRole::Tray, ControlKind::ShellTray };

    // 2a. Поддерево Progman / Shell_TrayWnd (в т.ч. ListView рабочего стола)
    if (IsUnderShellDesktopOrTrayRoot(hwnd))
        return {};

    // 3. Popup (меню, тултипы)
    if (IsPopupWindow(hwnd, cls))
        return { WindowRole::Popup };

    // 4. Special (DropDown-popup окна)
    {
        ControlKind kind = ControlKind::Unknown;
        if (IsSpecialWindow(hwnd, cls, kind))
            return { WindowRole::Special, kind };
    }

    // 4b. Popup ленты Office — WinEvent: WindowRole::Control (как DirectUI).
    //      Top-level не проходит IsControlWindow (нет WS_CHILD); без этого шага попадали бы в Root.
    //      CREATE на shell не обрабатывается отдельно: NetUiToolWindow_Attach из NetUI_Attach (NetUIHost).
    {
        const ControlKind ribbonPopupKind = GetControlKind(cls);
        if (ribbonPopupKind == ControlKind::NetUiToolWindow)
            return { WindowRole::Control, ribbonPopupKind };
    }

    // 5. Control (WS_CHILD; kind может быть Unknown — см. IsControlWindow)
    {
        ControlKind kind = ControlKind::Unknown;
        if (IsControlWindow(hwnd, cls, kind))
            return { WindowRole::Control, kind };
    }

    // 6. Мягкий блок‑лист
    if (IsSoftBlockedClass(cls))
    {
        if (GetAncestor(hwnd, GA_ROOT) == hwnd)
            return { WindowRole::Root };
        return {};
    }

    // 7. Root (для редких top-level DirectUIHWND/NetUIHWND — передаём kind, иначе WinEvent не вызовет *_Attach)
    if (GetAncestor(hwnd, GA_ROOT) == hwnd)
    {
        // См. GetControlKind: тот же kind — маршрут только через ExplorerRoot::Attach в WinEventHandler.
        if (Equals(cls, L"CabinetWClass") || Equals(cls, L"ExploreWClass"))
            return { WindowRole::Root, ControlKind::FileExplorerShellRoot };

        const ControlKind k = GetControlKind(cls);
        if (k == ControlKind::DirectUI || k == ControlKind::NetUI)
            return { WindowRole::Root, k };
        return { WindowRole::Root, ControlKind::NativeTopLevelRoot };
    }

    return {};
}