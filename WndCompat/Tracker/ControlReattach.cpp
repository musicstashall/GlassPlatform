#include "WndPch.h"
#include "Tracker/ControlReattach.h"

#include "Controls/ButtonHost.h"
#include "Controls/StaticSubclass.h"
#include "Controls/EditHost.h"
#include "Controls/ListBoxHost.h"
#include "Controls/ListViewHost.h"
#include "Controls/TreeViewHost.h"
#include "Controls/TabControlHost.h"
#include "Popup/ComboLBox/ComboBoxSubclass.h"
#include "Tracker/WindowClassifier.h"
#include "WndCompat.h"

#include <GlassControlKind.h>

extern "C" void WINAPI WndCompat_HandleWinEvent(
    DWORD event, HWND hWnd, LONG idObject, LONG idChild, DWORD dwEventThread, DWORD dwmsEventTime);

namespace WndCompat
{
    using GK = GlassShared::GlassControlKind;

    bool MarkerMatchesKind(GK marker, ControlKind kind) noexcept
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
            return kind == ControlKind::Edit || kind == ControlKind::WinForms_Edit;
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
        default:
            return true; // kind без известного detach не переклассифицируем на лету
        }
    }

    bool DetachRecordedKind(HWND hWnd, GK kind) noexcept
    {
        if (!hWnd || !IsWindow(hWnd))
            return false;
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
        default:
            return false;
        }
    }

    void HandleOwnerThreadReattach(HWND hWnd) noexcept
    {
        if (!hWnd || !IsWindow(hWnd) || IsShuttingDown())
            return;
        const GK oldKind = GlassShared::GlassGetWindowKind(hWnd);
        if (oldKind == GK::None)
            return;
        const auto [role, newKind] = WindowClassifier::Classify(hWnd);
        if (MarkerMatchesKind(oldKind, newKind))
            return;
        if (!DetachRecordedKind(hWnd, oldKind))
            return;
        GlassShared::GlassUnmarkWindow(hWnd);
        DebugLog(DBG_IMPORTANT,
                 L"[WndCompat][Reattach] hwnd=0x%p oldMarker=%d newRole=%d newKind=%d",
                 hWnd, static_cast<int>(oldKind), static_cast<int>(role), static_cast<int>(newKind));
        // Повторяем CREATE на потоке-владельце: классификатор уже видит новый kind/патч.
        WndCompat_HandleWinEvent(EVENT_OBJECT_CREATE, hWnd, OBJID_WINDOW, CHILDID_SELF,
                                 GetCurrentThreadId(), 0);
    }
}
