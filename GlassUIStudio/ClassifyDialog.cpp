#include "ClassifyDialog.h"
#include "StudioFont.h"
#include <cstdio>
#include <cwchar>
#include <cstdlib>
#include "resource.h"

namespace
{
    // Справочники ролей и типов — те же имена, что и в GlassSettings.
    constexpr const wchar_t* kRoles[] = {
        L"Button", L"CheckBox", L"ComboBox", L"ComboLBox", L"Edit", L"ListBox",
        L"ScrollBar", L"Static", L"Toolbar", L"Status", L"Rebar", L"Listview",
        L"Tab", L"Treeview", L"Tree", L"TreeView", L"Header", L"Progress",
        L"Trackbar", L"UpDown", L"Tooltip", L"Tooltip_class", L"Hotkey",
        L"Date", L"MonthCal", L"RichEdit", L"RichEdit20W", L"CommandBar",
        L"ImmersiveList", L"XamlExplorerHostIslandWindow",
    };

    constexpr const wchar_t* kKinds[] = {
        L"Button", L"CheckBox", L"RadioButton", L"ComboBox", L"ComboBoxEdit",
        L"Edit", L"ListBox", L"ScrollBar", L"Static", L"Slider", L"Link",
        L"Toolbar", L"Status", L"Rebar", L"Listview", L"Tab", L"Treeview",
        L"Tree", L"TreeView", L"Header", L"Progress", L"Trackbar", L"UpDown",
        L"Tooltip", L"Tooltip_class", L"Hotkey", L"Date", L"MonthCal",
        L"RichEdit", L"RichEdit20W", L"CommandBar", L"ImmersiveList",
        L"XamlExplorerHostIslandWindow",
    };

    constexpr int kComboHeightPx = 300;

    [[nodiscard]] bool ParseHexOrDec(const std::wstring& text, UINT& out)
    {
        if (text.empty())
            return false;
        wchar_t* end = nullptr;
        const unsigned long value = wcstoul(text.c_str(), &end, 0); // auto base
        if (!end || *end != L'\0')
            return false;
        out = static_cast<UINT>(value);
        return true;
    }
}

bool ClassifyDialog::Show(
    HINSTANCE instance, HWND owner, HWND target, Fields initial, ApplyCallback onApply)
{
    if (m_hwnd)
        return false; // уже открыт — не перекрывать ввод вторым окном

    m_owner = owner;
    m_target = target;
    m_onApply = std::move(onApply);

    m_hwnd = CreateDialogParamW(
        instance, MAKEINTRESOURCEW(IDD_CLASSIFY), owner,
        &ClassifyDialog::DlgProc, reinterpret_cast<LPARAM>(this));
    if (!m_hwnd)
        return false;

    // Segoe UI для кнопок/комбо/редактов диалога.
    StudioFont::Apply(m_hwnd);

    // Заполнить поля initial.
    if (HWND comboRole = GetDlgItem(m_hwnd, IDC_ROLE))
    {
        for (const auto* r : kRoles)
            SendMessageW(comboRole, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(r));
        if (!initial.role.empty())
            SendMessageW(comboRole, CB_SELECTSTRING, 0,
                         reinterpret_cast<LPARAM>(initial.role.c_str()));
    }
    if (HWND comboKind = GetDlgItem(m_hwnd, IDC_KIND))
    {
        for (const auto* k : kKinds)
            SendMessageW(comboKind, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(k));
        if (!initial.kind.empty())
            SendMessageW(comboKind, CB_SELECTSTRING, 0,
                         reinterpret_cast<LPARAM>(initial.kind.c_str()));
    }
    if (HWND editParent = GetDlgItem(m_hwnd, IDC_PARENTCLASS))
        SetWindowTextW(editParent, initial.parentClass.c_str());
    if (HWND editMask = GetDlgItem(m_hwnd, IDC_STYLEMASK))
    {
        wchar_t buf[16]{};
        if (initial.hasStyleMask)
            swprintf_s(buf, L"0x%X", initial.styleMask);
        SetWindowTextW(editMask, buf);
    }
    UpdatePreview(m_hwnd);
    ShowWindow(m_hwnd, SW_SHOW);
    SetForegroundWindow(m_hwnd);
    return true;
}

void ClassifyDialog::Close() noexcept
{
    if (m_hwnd)
    {
        DestroyWindow(m_hwnd); // WM_DESTROY сбросит m_hwnd
    }
}

INT_PTR CALLBACK ClassifyDialog::DlgProc(HWND dlg, UINT msg, WPARAM wParam, LPARAM lParam)
{
    ClassifyDialog* self = nullptr;
    if (msg == WM_INITDIALOG)
    {
        self = reinterpret_cast<ClassifyDialog*>(lParam);
        SetWindowLongPtrW(dlg, DWLP_USER, reinterpret_cast<LONG_PTR>(self));
        self->m_hwnd = dlg;
        return self->HandleMessage(dlg, msg, wParam, lParam);
    }
    self = reinterpret_cast<ClassifyDialog*>(GetWindowLongPtrW(dlg, DWLP_USER));
    if (self)
        return self->HandleMessage(dlg, msg, wParam, lParam);
    return FALSE;
}

INT_PTR ClassifyDialog::HandleMessage(HWND dlg, UINT msg, WPARAM wParam, LPARAM lParam)
{
    switch (msg)
    {
    case WM_COMMAND:
        switch (LOWORD(wParam))
        {
        case IDOK:
            OnApply(dlg);
            Close();
            return TRUE;
        case IDCANCEL:
            Close();
            return TRUE;
        case IDC_ROLE:
        case IDC_KIND:
            if (HIWORD(wParam) == CBN_SELCHANGE || HIWORD(wParam) == CBN_EDITCHANGE)
                UpdatePreview(dlg);
            return TRUE;
        case IDC_PARENTCLASS:
        case IDC_STYLEMASK:
            if (HIWORD(wParam) == EN_CHANGE)
                UpdatePreview(dlg);
            return TRUE;
        default:
            break;
        }
        break;
    case WM_CLOSE:
        Close();
        return TRUE;
    case WM_DESTROY:
        m_hwnd = nullptr;
        m_onApply = nullptr;
        return 0;
    default:
        break;
    }
    return FALSE;
}

void ClassifyDialog::UpdatePreview(HWND dlg)
{
    if (!dlg)
        return;
    wchar_t parent[256]{};
    wchar_t mask[64]{};
    if (HWND editParent = GetDlgItem(dlg, IDC_PARENTCLASS))
        GetWindowTextW(editParent, parent, 256);
    if (HWND editMask = GetDlgItem(dlg, IDC_STYLEMASK))
        GetWindowTextW(editMask, mask, 64);

    std::wstring text = L"Match: class == this";
    if (parent[0])
    {
        text += L", parentClass == ";
        text += parent;
    }
    std::wstring maskText = mask;
    if (!maskText.empty())
    {
        UINT value = 0;
        if (ParseHexOrDec(maskText, value))
        {
            wchar_t hex[24]{};
            swprintf_s(hex, L"0x%X", value);
            text += L", styleMask & ";
            text += hex;
            text += L" == ";
            text += hex;
        }
        else
        {
            text = L"Style mask: invalid number (expected e.g. 0x10000000)";
        }
    }
    SetWindowTextW(GetDlgItem(dlg, IDC_PREVIEW), text.c_str());
}

void ClassifyDialog::OnApply(HWND dlg)
{
    if (!m_onApply)
        return;

    Fields f;
    wchar_t buf[256]{};

    if (HWND comboRole = GetDlgItem(dlg, IDC_ROLE))
    {
        GetWindowTextW(comboRole, buf, 256);
        f.role = buf;
    }
    if (HWND comboKind = GetDlgItem(dlg, IDC_KIND))
    {
        GetWindowTextW(comboKind, buf, 256);
        f.kind = buf;
    }
    if (HWND editParent = GetDlgItem(dlg, IDC_PARENTCLASS))
    {
        GetWindowTextW(editParent, buf, 256);
        f.parentClass = buf;
    }
    if (HWND editMask = GetDlgItem(dlg, IDC_STYLEMASK))
    {
        GetWindowTextW(editMask, buf, 256);
        std::wstring text = buf;
        f.hasStyleMask = ParseHexOrDec(text, f.styleMask);
    }
    m_onApply(f);
}
