#include "WndPch.h"
#include "Tracker/ControlReattach.h"
#include "Tracker/GlassPatchRegistry.h"

#include "Controls/ButtonHost.h"
#include "Controls/CustomTabHost.h"
#include "Controls/DateTimePickerSubclass.h"
#include "Controls/DirectUIHost.h"
#include "Controls/EditHost.h"
#include "Controls/HeaderHost.h"
#include "Controls/ListBoxHost.h"
#include "Controls/ListViewHost.h"
#include "Controls/MonthCalSubclass.h"
#include "Controls/NetUIHost.h"
#include "Controls/ProgressBarHost.h"
#include "Controls/RebarSubclass.h"
#include "Controls/ScrollBarHost.h"
#include "Controls/StaticSubclass.h"
#include "Controls/StatusBarHost.h"
#include "Controls/TCoolBarSubclass.h"
#include "Controls/TabControlHost.h"
#include "Controls/ToolbarHost.h"
#include "Controls/TrackBarSubclass.h"
#include "Controls/TreeViewHost.h"
#include "Controls/UpDownHost.h"
#include "Mshtml/IeServerHost.h"
#include "Popup/ComboLBox/ComboBoxSubclass.h"
#include "Popup/ComboLBox/ComboLBoxSubclass.h"
#include "Popup/DropDown/DropDownSubclass.h"
#include "Popup/DropDown/ListviewPopupSubclass.h"
#include "Popup/DropDown/ViewControlSubclass.h"
#include "Popup/Menu/MenuSubclass.h"
#include "Popup/Tooltip/KbxLabelSubclass.h"
#include "Popup/Tooltip/TooltipSubclass.h"
#include "Root/RootSubclass.h"
#include "Tracker/WindowClassifier.h"
#include "Tracker/WindowClassUtils.h"
#include "WndCompat.h"

#include <GlassControlKind.h>
#include <MenuUtils.h>

extern "C" void WINAPI WndCompat_HandleWinEvent(
    DWORD event, HWND hWnd, LONG idObject, LONG idChild, DWORD dwEventThread, DWORD dwmsEventTime);

namespace WndCompat
{
    using GK = GlassShared::GlassControlKind;

    namespace
    {
        // CREATE-диспетчер при такой классификации ставит Root_Attach
        // (role Root, GenericContainer/Unknown/DelphiContainer,
        // ComboBoxEx32, WinForms_Window, PopupGeneric из патча).
        [[nodiscard]] bool WouldAttachRoot(const ClassifyResult& classify) noexcept
        {
            return classify.role == WindowRole::Root
                || classify.kind == ControlKind::GenericContainer
                || classify.kind == ControlKind::Unknown
                || classify.kind == ControlKind::DelphiContainer
                || classify.kind == ControlKind::ComboBoxEx32
                || classify.kind == ControlKind::WinForms_Window
                || classify.kind == ControlKind::PopupGeneric;
        }

        // Откатывает только popup-подклассы, реально стоящие на HWND
        // (фактическая запись — GetWindowSubclass/tracked-реестр хоста).
        bool DetachRecordedPopupSubclasses(HWND hWnd) noexcept
        {
            bool detached = false;
            if (Menu_IsAttached(hWnd))
            {
                Menu_Detach(hWnd);
                detached = true;
            }
            if (Tooltip_IsTracked(hWnd))
            {
                Tooltip_Detach(hWnd);
                detached = true;
            }
            if (KbxLabel_IsTracked(hWnd))
            {
                KbxLabel_Detach(hWnd);
                detached = true;
            }
            if (DropDown_IsAttached(hWnd))
            {
                DropDown_Detach(hWnd);
                detached = true;
            }
            if (ListviewPopup_IsAttached(hWnd))
            {
                ListviewPopup_Detach(hWnd);
                detached = true;
            }
            if (ViewControl_IsAttached(hWnd))
            {
                ViewControl_Detach(hWnd);
                detached = true;
            }
            if (ComboLBox_IsAttached(hWnd))
            {
                ComboLBox_Detach(hWnd);
                detached = true;
            }
            return detached;
        }

        [[nodiscard]] bool PopupSubclassesMatch(HWND hWnd, const ClassifyResult& classify) noexcept
        {
            if (Menu_IsAttached(hWnd) &&
                !(classify.kind == ControlKind::PopupMenu ||
                  (classify.role == WindowRole::Popup && classify.kind == ControlKind::Unknown &&
                   Shared::MenuUtils::IsPopupMenu(hWnd))))
            {
                return false;
            }
            if (Tooltip_IsTracked(hWnd) &&
                !(classify.kind == ControlKind::PopupTooltip ||
                  IsWindowClass(hWnd, L"tooltips_class32") ||
                  IsWindowClass(hWnd, L"ATL:tooltips_class32") ||
                  IsWindowClass(hWnd, L"MicrosoftWindowsTooltip") ||
                  IsWindowClass(hWnd, L"THintWindow")))
            {
                return false;
            }
            if (KbxLabel_IsTracked(hWnd) && !IsWindowClass(hWnd, L"KbxLabelClass"))
                return false;
            if (DropDown_IsAttached(hWnd) && !IsWindowClass(hWnd, L"DropDown"))
                return false;
            if (ListviewPopup_IsAttached(hWnd) && classify.kind != ControlKind::ListviewPopup)
                return false;
            if (ViewControl_IsAttached(hWnd) && classify.kind != ControlKind::ViewControl)
                return false;
            if (ComboLBox_IsAttached(hWnd) &&
                !(classify.kind == ControlKind::ComboLBox || classify.kind == ControlKind::Atl_ListBox))
            {
                return false;
            }
            return true;
        }
    }

    bool MarkerMatchesKind(GK marker, WindowRole role, ControlKind kind) noexcept
    {
        switch (marker)
        {
        case GK::Button:
        case GK::WinForms_Button:
            return kind == ControlKind::Button || kind == ControlKind::WinForms_Button;
        case GK::Static:
        case GK::WinForms_Static:
            return kind == ControlKind::Static || kind == ControlKind::WinForms_Static;
        case GK::Edit:
        case GK::WinForms_Edit:
            return kind == ControlKind::Edit || kind == ControlKind::WinForms_Edit ||
                   kind == ControlKind::Atl_Edit;
        case GK::RichEdit20W:
        case GK::WinForms_RichEdit20W:
            return kind == ControlKind::RichEdit20W || kind == ControlKind::WinForms_RichEdit20W;
        case GK::RichEdit50W:
        case GK::WinForms_RichEdit50W:
            return kind == ControlKind::RichEdit50W || kind == ControlKind::WinForms_RichEdit50W;
        case GK::ListView:
        case GK::WinForms_ListView:
            return kind == ControlKind::ListView || kind == ControlKind::WinForms_ListView;
        case GK::TreeView:
            return kind == ControlKind::TreeView;
        case GK::TabControl:
            return kind == ControlKind::TabControl || kind == ControlKind::WinForms_TabControl;
        case GK::ComboBox:
        case GK::WinForms_ComboBox:
            return kind == ControlKind::ComboBox || kind == ControlKind::WinForms_ComboBox;
        case GK::ListBox:
        case GK::WinForms_ListBox:
            return kind == ControlKind::ListBox || kind == ControlKind::WinForms_ListBox ||
                   kind == ControlKind::Atl_ListBox;
        case GK::ComboLBox:
            return kind == ControlKind::ComboLBox || kind == ControlKind::Atl_ListBox;
        case GK::Toolbar:
            return kind == ControlKind::ToolBar || kind == ControlKind::Atl_ToolBar ||
                   kind == ControlKind::Wtl_SearchBand;
        case GK::Rebar:
            return kind == ControlKind::ReBar;
        case GK::CoolBar:
            return kind == ControlKind::CoolBar;
        case GK::Header:
            return kind == ControlKind::Header;
        case GK::MonthCal:
            return kind == ControlKind::MonthCal;
        case GK::StatusBar:
            return kind == ControlKind::StatusBar;
        case GK::ProgressBar:
            return kind == ControlKind::ProgressBar;
        case GK::TrackBar:
            return kind == ControlKind::TrackBar;
        case GK::UpDown:
            return kind == ControlKind::UpDown;
        case GK::ScrollBar:
            return kind == ControlKind::ScrollBar;
        case GK::DateTimePicker:
            return kind == ControlKind::DateTimePicker;
        case GK::WinForms_DateTimePicker:
            return kind == ControlKind::WinForms_DateTimePicker;
        case GK::DirectUI:
            return kind == ControlKind::DirectUI;
        case GK::NetUI:
            return kind == ControlKind::NetUI;
        case GK::NetUiToolWindow:
            return kind == ControlKind::NetUiToolWindow;
        case GK::InternetExplorer_Server:
            return kind == ControlKind::InternetExplorer_Server;
        case GK::Root:
            return role == WindowRole::Root ||
                   kind == ControlKind::NativeTopLevelRoot ||
                   kind == ControlKind::FileExplorerShellRoot ||
                   kind == ControlKind::GenericContainer ||
                   kind == ControlKind::Unknown ||
                   kind == ControlKind::DelphiContainer ||
                   kind == ControlKind::ComboBoxEx32 ||
                   kind == ControlKind::WinForms_Window ||
                   kind == ControlKind::PopupGeneric;
        case GK::WinForms_Window:
            return kind == ControlKind::WinForms_Window || role == WindowRole::Root;
        case GK::AMCCustomTab:
            return kind == ControlKind::AMCCustomTab;
        default:
            // Маркер без известного соответствия: не переклассифицируем молча —
            // DetachRecordedAttachment для него вернёт RequiresRestart.
            return false;
        }
    }

    bool DetachRecordedKind(HWND hWnd, GK kind) noexcept
    {
        if (!hWnd)
            return false;
        // Патчевый runtime снимаем первым (этап 3): тела IAT-хуков после
        // detach вида не должны продолжать патчевое поведение.
        GlassPatchRegistry::ReleasePaintRuntime(hWnd);
        switch (kind)
        {
        case GK::Button:
        case GK::WinForms_Button:
            Button_Detach(hWnd);
            return true;
        case GK::Static:
        case GK::WinForms_Static:
            Static_Detach(hWnd);
            return true;
        case GK::Edit:
        case GK::WinForms_Edit:
            Edit_Detach(hWnd);
            return true;
        case GK::RichEdit20W:
        case GK::WinForms_RichEdit20W:
        case GK::RichEdit50W:
        case GK::WinForms_RichEdit50W:
            RichEdit_Detach(hWnd);
            return true;
        case GK::ListView:
        case GK::WinForms_ListView:
            ListView_Detach(hWnd);
            return true;
        case GK::TreeView:
            TreeView_Detach(hWnd);
            return true;
        case GK::TabControl:
            TabControl_Detach(hWnd);
            return true;
        case GK::ComboBox:
        case GK::WinForms_ComboBox:
            ComboBox_Detach(hWnd);
            return true;
        case GK::ListBox:
        case GK::WinForms_ListBox:
            ListBox_Detach(hWnd);
            return true;
        case GK::ComboLBox:
            ComboLBox_Detach(hWnd);
            return true;
        case GK::Toolbar:
            ToolBar_Detach(hWnd);
            return true;
        case GK::Rebar:
            Rebar_Detach(hWnd);
            return true;
        case GK::CoolBar:
            CoolBar_Detach(hWnd);
            return true;
        case GK::Header:
            Header_Detach(hWnd);
            return true;
        case GK::MonthCal:
            MonthCal_Detach(hWnd);
            return true;
        case GK::StatusBar:
            StatusBar_Detach(hWnd);
            return true;
        case GK::ProgressBar:
            ProgressBar_Detach(hWnd);
            return true;
        case GK::TrackBar:
            TrackBar_Detach(hWnd);
            return true;
        case GK::UpDown:
            UpDown_Detach(hWnd);
            return true;
        case GK::ScrollBar:
            ScrollBar_Detach(hWnd);
            return true;
        case GK::DateTimePicker:
        case GK::WinForms_DateTimePicker:
            DateTimePicker_Detach(hWnd);
            return true;
        case GK::DirectUI:
            DirectUI_Detach(hWnd);
            return true;
        case GK::NetUI:
            NetUI_Detach(hWnd);
            return true;
        case GK::NetUiToolWindow:
            NetUiToolWindow_Detach(hWnd);
            return true;
        case GK::InternetExplorer_Server:
            IeServer_Detach(hWnd);
            return true;
        case GK::Root:
        case GK::WinForms_Window:
            // Root_Detach идемпотентен по root-реестру; WinForms_Window здесь
            // только для DESTROY best-effort (на лету откат запрещён выше).
            Root_Detach(hWnd);
            return true;
        case GK::AMCCustomTab:
            // Только DESTROY best-effort: поштучный detach не восстанавливает
            // класс-кисть/тему (восстановление есть лишь в DetachAll).
            CustomTab_Detach(hWnd);
            return true;
        default:
            return false;
        }
    }

    bool HasRecordedAttachment(HWND hWnd) noexcept
    {
        if (!hWnd || !IsWindow(hWnd))
            return false;
        if (GlassShared::GlassGetWindowKind(hWnd) != GK::None)
            return true;
        if (Root_IsAttached(hWnd))
            return true;
        return Menu_IsAttached(hWnd) || Tooltip_IsTracked(hWnd) || KbxLabel_IsTracked(hWnd) ||
               DropDown_IsAttached(hWnd) || ListviewPopup_IsAttached(hWnd) ||
               ViewControl_IsAttached(hWnd) || ComboLBox_IsAttached(hWnd);
    }

    bool RecordedAttachmentMatches(HWND hWnd, const ClassifyResult& classify) noexcept
    {
        if (!hWnd || !IsWindow(hWnd))
            return false;
        if (Root_IsAttached(hWnd) && !WouldAttachRoot(classify))
            return false;
        return PopupSubclassesMatch(hWnd, classify);
    }

    bool DetachRecordedAttachment(HWND hWnd, bool& requiresRestart) noexcept
    {
        requiresRestart = false;
        if (!hWnd || !IsWindow(hWnd))
            return false;

        bool detached = false;
        const GK marker = GlassShared::GlassGetWindowKind(hWnd);
        if (marker != GK::None)
        {
            // Без полного detach на лету не трогаем вообще ничего (включая
            // root/popup-записи): полуотключённое окно хуже исходного.
            if (marker == GK::AMCCustomTab || marker == GK::WinForms_Window)
            {
                requiresRestart = true;
                return false;
            }
            if (!DetachRecordedKind(hWnd, marker))
            {
                requiresRestart = true;
                return false;
            }
            // Подстраховка: не все хосты снимают маркер в своём Detach.
            GlassShared::GlassUnmarkWindow(hWnd);
            detached = true;
        }

        if (Root_IsAttached(hWnd))
        {
            Root_Detach(hWnd);
            detached = true;
        }
        if (DetachRecordedPopupSubclasses(hWnd))
            detached = true;
        return detached;
    }

    void DetachRecordedAttachmentForDestroy(HWND hWnd) noexcept
    {
        if (!hWnd)
            return;

        const GK marker = GlassShared::GlassGetWindowKind(hWnd);
        if (marker != GK::None)
        {
            // Окно умирает: поштучный detach AMCCustomTab/WinForms_Window
            // здесь уместен даже без полного восстановления (см. выше).
            (void)DetachRecordedKind(hWnd, marker); // окно умирает — результат не нужен
            GlassShared::GlassUnmarkWindow(hWnd);
        }
        if (Root_IsAttached(hWnd))
            Root_Detach(hWnd);
        DetachRecordedPopupSubclasses(hWnd);
    }

    ReattachResult HandleOwnerThreadReattach(HWND hWnd) noexcept
    {
        if (!hWnd || !IsWindow(hWnd) || IsShuttingDown())
            return ReattachResult::NotAttached;

        const GK oldMarker = GlassShared::GlassGetWindowKind(hWnd);
        const ClassifyResult classify = WindowClassifier::Classify(hWnd);

        if (oldMarker != GK::None)
        {
            const bool rootAttached = Root_IsAttached(hWnd);
            if (MarkerMatchesKind(oldMarker, classify.role, classify.kind) &&
                (!rootAttached || WouldAttachRoot(classify)))
            {
                return ReattachResult::NoChange;
            }
        }
        else
        {
            if (!HasRecordedAttachment(hWnd))
                return ReattachResult::NotAttached;
            if (RecordedAttachmentMatches(hWnd, classify))
                return ReattachResult::NoChange;
        }

        bool requiresRestart = false;
        if (!DetachRecordedAttachment(hWnd, requiresRestart))
        {
            if (requiresRestart)
            {
                DebugLog(DBG_CRITICAL,
                         L"[WndCompat][Reattach] hwnd=0x%p marker=%d: прежний kind не имеет "
                         L"полного detach — требуется перезапуск приложения, окно не тронуто",
                         hWnd, static_cast<int>(oldMarker));
                return ReattachResult::RequiresRestart;
            }
            return ReattachResult::NotAttached;
        }

        GlassShared::GlassUnmarkWindow(hWnd);
        DebugLog(DBG_IMPORTANT,
                 L"[WndCompat][Reattach] hwnd=0x%p oldMarker=%d newRole=%d newKind=%d",
                 hWnd, static_cast<int>(oldMarker), static_cast<int>(classify.role),
                 static_cast<int>(classify.kind));
        // Повторяем CREATE на потоке-владельце: классификатор уже видит новый kind/патч.
        // Attach-гейты хостов после отката сняты (маркер/tracked), двойных подклассов нет.
        WndCompat_HandleWinEvent(EVENT_OBJECT_CREATE, hWnd, OBJID_WINDOW, CHILDID_SELF,
                                 GetCurrentThreadId(), 0);
        return ReattachResult::Reattached;
    }

    ReattachResult ForceReattach(HWND hWnd) noexcept
    {
        if (!hWnd || !IsWindow(hWnd) || IsShuttingDown())
            return ReattachResult::NotAttached;

        bool requiresRestart = false;
        const bool hadAttachment = DetachRecordedAttachment(hWnd, requiresRestart);
        if (!hadAttachment)
        {
            if (requiresRestart)
                return ReattachResult::RequiresRestart;
            // Записи не было — просто CREATE (классификатор применит preview).
        }
        else
        {
            GlassShared::GlassUnmarkWindow(hWnd);
        }

        WndCompat_HandleWinEvent(EVENT_OBJECT_CREATE, hWnd, OBJID_WINDOW, CHILDID_SELF,
                                 GetCurrentThreadId(), 0);
        return hadAttachment ? ReattachResult::Reattached : ReattachResult::NotAttached;
    }
}
