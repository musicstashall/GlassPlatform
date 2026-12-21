#include "ClassifyDialog.h"
#include "StudioFont.h"
#include "resource.h"

#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cwchar>
#include <utility>

namespace
{
    constexpr const wchar_t* kNone = L"(none)";

    [[nodiscard]] std::wstring ComboText(HWND dlg, int id)
    {
        wchar_t buf[256]{};
        if (HWND combo = GetDlgItem(dlg, id))
            GetWindowTextW(combo, buf, 256);
        return buf;
    }

    [[nodiscard]] std::wstring EditText(HWND dlg, int id)
    {
        wchar_t buf[256]{};
        if (HWND edit = GetDlgItem(dlg, id))
            GetWindowTextW(edit, buf, 256);
        return buf;
    }

    void AddComboStrings(HWND combo, const std::vector<std::wstring>& values,
                         const std::wstring& select)
    {
        SendMessageW(combo, CB_RESETCONTENT, 0, 0);
        for (const auto& v : values)
            SendMessageW(combo, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(v.c_str()));
        if (!select.empty())
        {
            const LRESULT idx = SendMessageW(
                combo, CB_FINDSTRINGEXACT, static_cast<WPARAM>(-1),
                reinterpret_cast<LPARAM>(select.c_str()));
            if (idx != CB_ERR)
                SendMessageW(combo, CB_SETCURSEL, static_cast<WPARAM>(idx), 0);
        }
        if (SendMessageW(combo, CB_GETCURSEL, 0, 0) == CB_ERR && !values.empty())
            SendMessageW(combo, CB_SETCURSEL, 0, 0);
    }

    [[nodiscard]] bool ParseHexOrDec(const std::wstring& text, UINT& out)
    {
        if (text.empty())
            return false;
        wchar_t* end = nullptr;
        const unsigned long value = wcstoul(text.c_str(), &end, 0);
        if (!end || *end != L'\0')
            return false;
        out = static_cast<UINT>(value);
        return true;
    }

    [[nodiscard]] std::wstring DescribeHook(const GlassShared::GlassPatchHook& hook)
    {
        std::wstring text = hook.api;
        if (hook.role == GlassShared::GlassPatchHookRole::Background)
        {
            text += L" [";
            text += GlassShared::GlassPatchBackgroundModeName(hook.mode);
            text += L"]";
        }
        text += L" <- ";
        text += hook.caller.module;
        if (hook.caller.match == GlassShared::GlassPatchCallerMatch::Stack)
            text += L" (stack:" + std::to_wstring(hook.caller.maxDepth) + L")";
        return text;
    }

    void AddManualHooks(const ClassifyDialog::Fields& f,
                        std::vector<GlassShared::GlassPatchHook>& hooks,
                        std::vector<std::wstring>& problems)
    {
        const GlassShared::GlassPatchHookSpec* bg = nullptr;
        if (!f.backgroundApi.empty() && f.backgroundApi != kNone)
        {
            bg = GlassShared::FindGlassPatchHook(f.backgroundApi);
            if (!bg || bg->role != GlassShared::GlassPatchHookRole::Background)
            {
                problems.push_back(L"Background API is not in the hook catalog.");
            }
            else if (f.backgroundCaller.empty())
            {
                problems.push_back(L"Background caller module is required.");
            }
            else
            {
                GlassShared::GlassPatchHook hook;
                hook.api = bg->api;
                hook.role = GlassShared::GlassPatchHookRole::Background;
                hook.mode = f.backgroundMode == L"alphaBrush"
                                ? GlassShared::GlassPatchBackgroundMode::AlphaBrush
                                : GlassShared::GlassPatchBackgroundMode::OpaqueBlack;
                if (hook.mode == GlassShared::GlassPatchBackgroundMode::AlphaBrush &&
                    !bg->supportsAlphaBrush)
                    problems.push_back(L"Background API does not support alphaBrush.");
                else if (hook.mode == GlassShared::GlassPatchBackgroundMode::OpaqueBlack &&
                         !bg->supportsOpaqueBlack)
                    problems.push_back(L"Background API does not support opaqueBlack.");
                else
                {
                    hook.caller.module = f.backgroundCaller;
                    hooks.push_back(std::move(hook));
                }
            }
        }

        if (!f.textApi.empty() && f.textApi != kNone)
        {
            const GlassShared::GlassPatchHookSpec* txt = GlassShared::FindGlassPatchHook(f.textApi);
            if (!txt || txt->role != GlassShared::GlassPatchHookRole::Text)
            {
                problems.push_back(L"Text API is not in the hook catalog.");
            }
            else if (f.textCaller.empty())
            {
                problems.push_back(L"Text caller module is required.");
            }
            else
            {
                GlassShared::GlassPatchHook hook;
                hook.api = txt->api;
                hook.role = GlassShared::GlassPatchHookRole::Text;
                hook.caller.module = f.textCaller;
                hooks.push_back(std::move(hook));
            }
        }
    }
}

std::vector<GlassShared::GlassPatchHook> ClassifyDialog::Fields::ResolveHooks() const
{
    if (autoHooks)
    {
        const std::wstring caller = !backgroundCaller.empty() ? backgroundCaller : textCaller;
        return GlassShared::DefaultGlassPatchHooks(kind, caller);
    }
    std::vector<GlassShared::GlassPatchHook> hooks;
    std::vector<std::wstring> ignored;
    AddManualHooks(*this, hooks, ignored);
    return hooks;
}

bool ClassifyDialog::Show(
    HINSTANCE instance, HWND owner, HWND target, Fields initial, ApplyCallback onApply)
{
    if (m_hwnd)
        return false;

    m_owner = owner;
    m_target = target;
    m_onApply = std::move(onApply);

    m_hwnd = CreateDialogParamW(
        instance, MAKEINTRESOURCEW(IDD_CLASSIFY), owner,
        &ClassifyDialog::DlgProc, reinterpret_cast<LPARAM>(this));
    if (!m_hwnd)
        return false;

    StudioFont::Apply(m_hwnd);

    if (HWND comboRole = GetDlgItem(m_hwnd, IDC_ROLE))
        AddComboStrings(comboRole, GlassShared::GlassPatchRoleNames(),
                        initial.role.empty() ? L"Control" : initial.role);
    if (HWND comboKind = GetDlgItem(m_hwnd, IDC_KIND))
        AddComboStrings(comboKind, GlassShared::GlassPatchKindNames(),
                        initial.kind.empty() ? L"Button" : initial.kind);

    std::vector<std::wstring> bgApis{ kNone };
    std::vector<std::wstring> txtApis{ kNone };
    for (const auto& spec : GlassShared::GlassPatchHookCatalog())
    {
        if (spec.role == GlassShared::GlassPatchHookRole::Background)
            bgApis.push_back(spec.api);
        else
            txtApis.push_back(spec.api);
    }
    if (HWND combo = GetDlgItem(m_hwnd, IDC_BG_API))
        AddComboStrings(combo, bgApis, initial.backgroundApi.empty() ? kNone : initial.backgroundApi);
    if (HWND combo = GetDlgItem(m_hwnd, IDC_TXT_API))
        AddComboStrings(combo, txtApis, initial.textApi.empty() ? kNone : initial.textApi);

    if (HWND comboMode = GetDlgItem(m_hwnd, IDC_BG_MODE))
    {
        SendMessageW(comboMode, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"opaqueBlack"));
        SendMessageW(comboMode, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"alphaBrush"));
    }
    PopulateBackgroundModes(m_hwnd);
    if (!initial.backgroundMode.empty())
    {
        if (HWND comboMode = GetDlgItem(m_hwnd, IDC_BG_MODE))
        {
            const LRESULT idx = SendMessageW(
                comboMode, CB_FINDSTRINGEXACT, static_cast<WPARAM>(-1),
                reinterpret_cast<LPARAM>(initial.backgroundMode.c_str()));
            if (idx != CB_ERR)
                SendMessageW(comboMode, CB_SETCURSEL, static_cast<WPARAM>(idx), 0);
        }
    }

    SetWindowTextW(GetDlgItem(m_hwnd, IDC_PARENTCLASS), initial.parentClass.c_str());
    if (HWND editMask = GetDlgItem(m_hwnd, IDC_STYLEMASK))
    {
        wchar_t buf[16]{};
        if (initial.hasStyleMask)
            swprintf_s(buf, L"0x%X", initial.styleMask);
        SetWindowTextW(editMask, buf);
    }
    SetWindowTextW(GetDlgItem(m_hwnd, IDC_BG_CALLER),
                   initial.backgroundCaller.empty() ? initial.textCaller.c_str()
                                                    : initial.backgroundCaller.c_str());
    SetWindowTextW(GetDlgItem(m_hwnd, IDC_TXT_CALLER),
                   initial.textCaller.empty() ? initial.backgroundCaller.c_str()
                                              : initial.textCaller.c_str());
    CheckDlgButton(m_hwnd, IDC_SCOPE_ALL, initial.allProcesses ? BST_CHECKED : BST_UNCHECKED);
    CheckDlgButton(m_hwnd, IDC_AUTO_HOOKS, initial.autoHooks ? BST_CHECKED : BST_UNCHECKED);

    UpdateAutoEnable(m_hwnd);
    UpdatePreview(m_hwnd);
    ShowWindow(m_hwnd, SW_SHOW);
    SetForegroundWindow(m_hwnd);
    return true;
}

void ClassifyDialog::Close() noexcept
{
    if (m_hwnd)
        DestroyWindow(m_hwnd);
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
    (void)lParam;
    switch (msg)
    {
    case WM_COMMAND:
        switch (LOWORD(wParam))
        {
        case IDOK:
        case IDC_APPLY:
            OnApply(dlg);
            Close();
            return TRUE;
        case IDCANCEL:
            Close();
            return TRUE;
        case IDC_BG_API:
            if (HIWORD(wParam) == CBN_SELCHANGE)
                PopulateBackgroundModes(dlg);
            [[fallthrough]];
        case IDC_ROLE:
        case IDC_KIND:
        case IDC_BG_MODE:
        case IDC_TXT_API:
        case IDC_BG_CALLER:
        case IDC_TXT_CALLER:
        case IDC_PARENTCLASS:
        case IDC_STYLEMASK:
            if (HIWORD(wParam) == CBN_SELCHANGE || HIWORD(wParam) == CBN_EDITCHANGE ||
                HIWORD(wParam) == EN_CHANGE)
                UpdatePreview(dlg);
            return TRUE;
        case IDC_SCOPE_ALL:
            UpdatePreview(dlg);
            return TRUE;
        case IDC_AUTO_HOOKS:
            UpdateAutoEnable(dlg);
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

void ClassifyDialog::UpdateAutoEnable(HWND dlg)
{
    const bool autoHooks = IsDlgButtonChecked(dlg, IDC_AUTO_HOOKS) == BST_CHECKED;
    for (const int id : { IDC_BG_API, IDC_BG_MODE, IDC_BG_CALLER, IDC_TXT_API, IDC_TXT_CALLER })
    {
        if (HWND wnd = GetDlgItem(dlg, id))
            EnableWindow(wnd, !autoHooks);
    }
    if (HWND hint = GetDlgItem(dlg, IDC_HOOKS_HINT))
    {
        SetWindowTextW(
            hint, autoHooks
                      ? L"Auto: standard preset for the selected ControlKind is written into the patch."
                      : L"Manual: selected hooks are fixed with their caller module; other calls pass through.");
    }
}

void ClassifyDialog::PopulateBackgroundModes(HWND dlg)
{
    HWND combo = GetDlgItem(dlg, IDC_BG_MODE);
    if (!combo)
        return;
    const std::wstring api = ComboText(dlg, IDC_BG_API);
    const std::wstring previous = ComboText(dlg, IDC_BG_MODE);

    SendMessageW(combo, CB_RESETCONTENT, 0, 0);
    const GlassShared::GlassPatchHookSpec* spec = GlassShared::FindGlassPatchHook(api);
    if (!spec || spec->role != GlassShared::GlassPatchHookRole::Background)
    {
        SendMessageW(combo, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L""));
        SendMessageW(combo, CB_SETCURSEL, 0, 0);
        EnableWindow(combo, FALSE);
        return;
    }

    EnableWindow(combo, IsDlgButtonChecked(dlg, IDC_AUTO_HOOKS) != BST_CHECKED);
    if (spec->supportsOpaqueBlack)
        SendMessageW(combo, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"opaqueBlack"));
    if (spec->supportsAlphaBrush)
        SendMessageW(combo, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"alphaBrush"));
    if (SendMessageW(combo, CB_GETCOUNT, 0, 0) > 0)
    {
        LRESULT idx = CB_ERR;
        if (!previous.empty())
        {
            idx = SendMessageW(combo, CB_FINDSTRINGEXACT, static_cast<WPARAM>(-1),
                               reinterpret_cast<LPARAM>(previous.c_str()));
        }
        if (idx == CB_ERR)
            idx = 0;
        SendMessageW(combo, CB_SETCURSEL, static_cast<WPARAM>(idx), 0);
    }
}

void ClassifyDialog::UpdatePreview(HWND dlg)
{
    if (!dlg)
        return;

    Fields f;
    f.role = ComboText(dlg, IDC_ROLE);
    f.kind = ComboText(dlg, IDC_KIND);
    f.parentClass = EditText(dlg, IDC_PARENTCLASS);
    f.allProcesses = IsDlgButtonChecked(dlg, IDC_SCOPE_ALL) == BST_CHECKED;
    f.autoHooks = IsDlgButtonChecked(dlg, IDC_AUTO_HOOKS) == BST_CHECKED;
    f.backgroundApi = ComboText(dlg, IDC_BG_API);
    f.backgroundMode = ComboText(dlg, IDC_BG_MODE);
    f.backgroundCaller = EditText(dlg, IDC_BG_CALLER);
    f.textApi = ComboText(dlg, IDC_TXT_API);
    f.textCaller = EditText(dlg, IDC_TXT_CALLER);

    std::wstring text;
    text += f.allProcesses ? L"Scope: all processes" : L"Scope: this process";
    text += L" | ";
    text += f.autoHooks ? L"Auto hooks" : L"Manual hooks";

    std::vector<std::wstring> problems;
    std::vector<GlassShared::GlassPatchHook> hooks;
    if (f.autoHooks)
    {
        const std::wstring caller = !f.backgroundCaller.empty() ? f.backgroundCaller : f.textCaller;
        hooks = GlassShared::DefaultGlassPatchHooks(f.kind, caller);
        if (hooks.empty())
            problems.push_back(L"Auto preset: no standard hooks for this ControlKind; use Manual.");
    }
    else
    {
        AddManualHooks(f, hooks, problems);
        if (hooks.empty() && problems.empty())
            problems.push_back(L"Manual: no hooks selected (classification only).");
    }

    const std::wstring mask = EditText(dlg, IDC_STYLEMASK);
    if (!mask.empty())
    {
        UINT value = 0;
        if (!ParseHexOrDec(mask, value))
            problems.push_back(L"Style mask is invalid (expected e.g. 0x10000000).");
    }
    if (!f.parentClass.empty() && f.parentClass.find_first_of(L"\\/:*?\"<>|") != std::wstring::npos)
        problems.push_back(L"Parent class looks invalid.");

    if (!hooks.empty())
    {
        text += L"\n";
        size_t shown = 0;
        for (const auto& h : hooks)
        {
            if (shown++)
                text += L"; ";
            text += DescribeHook(h);
            if (shown == 3 && hooks.size() > 3)
            {
                text += L"; +" + std::to_wstring(hooks.size() - 3) + L" more";
                break;
            }
        }
    }
    if (!problems.empty())
    {
        text += L"\n! ";
        for (size_t i = 0; i < problems.size(); ++i)
        {
            if (i)
                text += L" ";
            text += problems[i];
        }
    }
    SetWindowTextW(GetDlgItem(dlg, IDC_PREVIEW), text.c_str());
}

void ClassifyDialog::OnApply(HWND dlg)
{
    if (!m_onApply)
        return;

    Fields f;
    f.role = ComboText(dlg, IDC_ROLE);
    f.kind = ComboText(dlg, IDC_KIND);
    f.parentClass = EditText(dlg, IDC_PARENTCLASS);
    f.allProcesses = IsDlgButtonChecked(dlg, IDC_SCOPE_ALL) == BST_CHECKED;
    f.autoHooks = IsDlgButtonChecked(dlg, IDC_AUTO_HOOKS) == BST_CHECKED;
    f.backgroundApi = ComboText(dlg, IDC_BG_API);
    f.backgroundMode = ComboText(dlg, IDC_BG_MODE);
    f.backgroundCaller = EditText(dlg, IDC_BG_CALLER);
    f.textApi = ComboText(dlg, IDC_TXT_API);
    f.textCaller = EditText(dlg, IDC_TXT_CALLER);

    const std::wstring mask = EditText(dlg, IDC_STYLEMASK);
    f.hasStyleMask = ParseHexOrDec(mask, f.styleMask);
    m_onApply(f);
}
