#include "MainWindow.h"

#include "PatchCatalogDialog.h"
#include "PickerOverlay.h"
#include "StudioFont.h"
#include "resource.h"

#include <GlassPatch.h>

#include <shlobj.h>

#include <algorithm>
#include <utility>
#include <cstdio>
#include <cwchar>

#pragma comment(lib, "shell32.lib")
#pragma comment(lib, "comctl32.lib")

namespace
{
    constexpr UINT_PTR kPollTimer = 1;
    constexpr UINT kPollIntervalMs = 20;

    [[nodiscard]] std::wstring BaseNameOf(const std::wstring& path)
    {
        const size_t pos = path.find_last_of(L"\\/");
        return pos == std::wstring::npos ? path : path.substr(pos + 1);
    }

    [[nodiscard]] std::wstring ClassNameOf(HWND hwnd)
    {
        wchar_t buf[256]{};
        if (!hwnd || !GetClassNameW(hwnd, buf, 256))
            return {};
        return buf;
    }

    [[nodiscard]] std::wstring PatchDir()
    {
        return GlassShared::GlassPatchLocalDirectory();
    }

    [[nodiscard]] std::wstring CurrentArch()
    {
#if defined(_WIN64)
        return L"x64";
#else
        return L"x86";
#endif
    }

    [[nodiscard]] std::wstring FindExistingPatch(const std::wstring& exeBase)
    {
        if (exeBase.empty())
            return {};
        for (const std::wstring& dir :
             { GlassShared::GlassPatchEnabledDirectory(),
               GlassShared::GlassPatchLocalDirectory() })
        {
            if (dir.empty())
                continue;
            WIN32_FIND_DATAW fd{};
            const std::wstring pattern = dir + L"\\*.glasspatch";
            HANDLE find = FindFirstFileW(pattern.c_str(), &fd);
            if (find == INVALID_HANDLE_VALUE)
                continue;
            do
            {
                if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)
                    continue;
                GlassShared::GlassPatchDocument doc;
                const std::wstring path = dir + L"\\" + fd.cFileName;
                if (GlassShared::LoadGlassPatchFile(path.c_str(), doc, nullptr) &&
                    doc.scope == GlassShared::GlassPatchScope::Process &&
                    GlassShared::GlassPatchMatchesProcessIdentity(doc, exeBase, CurrentArch()))
                {
                    FindClose(find);
                    return path;
                }
            } while (FindNextFileW(find, &fd));
            FindClose(find);
        }
        return {};
    }
}

// ─────────────────────────────────────────────────────────────────────────────
//  Регистрация окна и точка входа main.cpp используют только этот класс.
// ─────────────────────────────────────────────────────────────────────────────

bool MainWindow::Create(HINSTANCE instance, int showCmd)
{
    m_instance = instance;

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = &MainWindow::WndProc;
    wc.hInstance = instance;
    wc.hIcon = LoadIconW(nullptr, IDI_APPLICATION);
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    wc.hbrBackground = reinterpret_cast<HBRUSH>(COLOR_BTNFACE + 1);
    wc.lpszClassName = L"GlassUIStudio.MainWindow";
    wc.lpszMenuName = MAKEINTRESOURCEW(IDR_MENU);
    if (!RegisterClassExW(&wc))
        return false;

    m_hwnd = CreateWindowExW(
        0, wc.lpszClassName, L"Glass UI Studio",
        WS_OVERLAPPEDWINDOW,
        CW_USEDEFAULT, CW_USEDEFAULT, 980, 700,
        nullptr, nullptr, instance, this);
    if (!m_hwnd)
        return false;

    ShowWindow(m_hwnd, showCmd);
    UpdateWindow(m_hwnd);
    return true;
}

int MainWindow::Run()
{
    MSG msg{};
    while (GetMessageW(&msg, nullptr, 0, 0) > 0)
    {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }
    return static_cast<int>(msg.wParam);
}

LRESULT CALLBACK MainWindow::WndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam)
{
    MainWindow* self = nullptr;
    if (msg == WM_NCCREATE)
    {
        auto* cs = reinterpret_cast<CREATESTRUCTW*>(lParam);
        self = static_cast<MainWindow*>(cs->lpCreateParams);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(self));
        self->m_hwnd = hwnd;
    }
    else
    {
        self = reinterpret_cast<MainWindow*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    }
    if (self)
        return self->HandleMessage(msg, wParam, lParam);
    return DefWindowProcW(hwnd, msg, wParam, lParam);
}

// ─────────────────────────────────────────────────────────────────────────────
//  Создание элементов и раскладка
// ─────────────────────────────────────────────────────────────────────────────

HWND MainWindow::CreateButton(int id, const wchar_t* text, int x, int y, int w, int h)
{
    return CreateWindowExW(
        0, L"BUTTON", text, WS_CHILD | WS_VISIBLE | BS_PUSHBUTTON | WS_TABSTOP,
        x, y, w, h, m_hwnd, reinterpret_cast<HMENU>(static_cast<INT_PTR>(id)),
        m_instance, nullptr);
}

HWND MainWindow::CreateLabel(int id, const wchar_t* text, int x, int y, int w, int h)
{
    return CreateWindowExW(
        0, L"STATIC", text, WS_CHILD | WS_VISIBLE | SS_LEFT | SS_ENDELLIPSIS,
        x, y, w, h, m_hwnd, reinterpret_cast<HMENU>(static_cast<INT_PTR>(id)),
        m_instance, nullptr);
}

void MainWindow::OnCreate()
{
    m_btnPick = CreateButton(ID_PICK, L"Pick target…", 8, 8, 96, 26);
    CreateButton(ID_CLASSIFY, L"Classify…", 110, 8, 96, 26);
    CreateButton(ID_SAVE, L"Save patch", 212, 8, 96, 26);
    CreateButton(ID_REPAINT, L"Repaint…", 314, 8, 96, 26);
    CreateButton(ID_CATALOG, L"Catalog…", 416, 8, 96, 26);
    CreateButton(ID_HELP_KEYS, L"Help: keys", 518, 8, 96, 26);
    m_modeLabel = CreateLabel(IDC_MODE, L"Mode: idle", 620, 12, 144, 20);

    m_filter = CreateWindowExW(
        WS_EX_CLIENTEDGE, L"EDIT", L"",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | ES_AUTOHSCROLL,
        0, 8, 200, 26, m_hwnd,
        reinterpret_cast<HMENU>(static_cast<INT_PTR>(IDC_FILTER)),
        m_instance, nullptr);

    // ── Дерево окон ──────────────────────────────────────────────────────────
    if (!m_tree.Create(m_instance, m_hwnd, IDC_LIST))
    {
        MessageBoxW(m_hwnd, L"Failed to create window tree", L"Glass UI Studio",
                    MB_ICONERROR);
    }
    m_tree.OnSelectionChanged = [this](HWND hwnd) { OnSelectionChanged(hwnd); };

    // ── Details ──────────────────────────────────────────────────────────────
    m_details = CreateWindowExW(
        WS_EX_CLIENTEDGE, WC_LISTVIEWW, L"",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | LVS_REPORT | LVS_SHOWSELALWAYS,
        0, 0, 0, 0, m_hwnd,
        reinterpret_cast<HMENU>(static_cast<INT_PTR>(IDC_DETAILS)),
        m_instance, nullptr);
    ListView_SetExtendedListViewStyle(
        m_details, LVS_EX_FULLROWSELECT | LVS_EX_GRIDLINES | LVS_EX_DOUBLEBUFFER);
    {
        LVCOLUMNW col{};
        col.mask = LVCF_TEXT | LVCF_WIDTH;
        col.pszText = const_cast<LPWSTR>(L"Property");
        col.cx = 160;
        ListView_InsertColumn(m_details, 0, &col);
        col.pszText = const_cast<LPWSTR>(L"Value");
        col.cx = 420;
        ListView_InsertColumn(m_details, 1, &col);
    }

    m_stats = CreateLabel(IDC_STATS, L"Target: —", 8, 0, 400, 18);
    m_status = CreateLabel(IDC_STATUS, L"Ready.", 8, 0, 400, 18);

    // ── Рамка подсветки и ручка прицела ──────────────────────────────────────
    if (!m_frame.Create(m_instance))
        MessageBoxW(m_hwnd, L"Failed to create highlight frame", L"Glass UI Studio",
                    MB_ICONERROR);
    if (!m_cross.Create(m_instance, m_hwnd))
        MessageBoxW(m_hwnd, L"Failed to create crosshair handle", L"Glass UI Studio",
                    MB_ICONERROR);

    // ── Опрос курсора/выделения ──────────────────────────────────────────────
    m_pollTimer = SetTimer(m_hwnd, kPollTimer, kPollIntervalMs, nullptr);

    RegisterStudioHotKeys();
    StudioFont::Apply(m_hwnd); // кнопки/статики/редакты/tree/list — Segoe UI
    Layout();
    UpdateStats();
}

void MainWindow::Layout()
{
    if (!m_hwnd)
        return;
    RECT rc{};
    GetClientRect(m_hwnd, &rc);
    const int width = rc.right;
    const int height = rc.bottom;

    // Фильтр — справа в верхней панели.
    if (m_filter)
        SetWindowPos(m_filter, nullptr, width - 208, 8, 200, 26,
                     SWP_NOZORDER | SWP_NOACTIVATE);

    const int top = 42;
    const int bottomReserve = 74;
    const int bodyH = std::max(80, height - top - bottomReserve);
    const int treeW = std::max(240, width * 62 / 100 - 8);

    if (m_tree.Hwnd())
        SetWindowPos(m_tree.Hwnd(), nullptr, 8, top, treeW, bodyH,
                     SWP_NOZORDER | SWP_NOACTIVATE);
    if (m_details)
        SetWindowPos(m_details, nullptr, treeW + 14, top, width - treeW - 22, bodyH,
                     SWP_NOZORDER | SWP_NOACTIVATE);
    if (m_stats)
        SetWindowPos(m_stats, nullptr, 8, height - 68, width - 16, 18,
                     SWP_NOZORDER | SWP_NOACTIVATE);
    if (m_status)
        SetWindowPos(m_status, nullptr, 8, height - 44, width - 16, 18,
                     SWP_NOZORDER | SWP_NOACTIVATE);

    // Парковка ручки прицела — справа от главного окна.
    RECT wr{};
    GetWindowRect(m_hwnd, &wr);
    m_crossParking.x = wr.right + 8;
    m_crossParking.y = wr.top + 80;
    if (m_cross.Visible())
        m_cross.ShowParked(m_crossParking);
}

// ─────────────────────────────────────────────────────────────────────────────
//  Сообщения
// ─────────────────────────────────────────────────────────────────────────────

LRESULT MainWindow::HandleMessage(UINT msg, WPARAM wParam, LPARAM lParam)
{
    switch (msg)
    {
    case WM_CREATE:
        OnCreate();
        return 0;

    case WM_SIZE:
        Layout();
        return 0;

    case WM_GETMINMAXINFO:
    {
        auto* mmi = reinterpret_cast<MINMAXINFO*>(lParam);
        mmi->ptMinTrackSize.x = 820;
        mmi->ptMinTrackSize.y = 540;
        return 0;
    }

    case WM_TIMER:
        if (wParam == kPollTimer)
        {
            OnPollTimer();
            return 0;
        }
        break;

    case WM_COMMAND:
    {
        const int id = LOWORD(wParam);
        const bool isHotkey = HIWORD(wParam) == 1;
        if (isHotkey)
        {
            switch (id)
            {
            case ID_HOTKEY_PICK:
                ArmLivePick(false);
                return 0;
            case ID_HOTKEY_PICKTARGET:
                PickTarget();
                return 0;
            case ID_HOTKEY_CLASSIFY:
                ShowClassify();
                return 0;
            case ID_HOTKEY_ESC:
            case ID_HOTKEY_ESC_CANCEL:
                CancelPickOrLive();
                return 0;
            case ID_HOTKEY_HELP:
                ShowHelp();
                return 0;
            default:
                break;
            }
        }
        switch (id)
        {
        case ID_PICK:
            PickTarget();
            return 0;
        case ID_GRAB:
            ArmLivePick(false);
            return 0;
        case ID_CLASSIFY:
            ShowClassify();
            return 0;
        case ID_SAVE:
            SavePatch();
            return 0;
        case ID_CATALOG:
            PatchCatalogDialog::Show(m_instance, m_hwnd);
            SetStatus(L"Catalog closed. Enabled snapshots are picked up by the platform watcher.");
            return 0;
        case ID_REPAINT:
            ForceRepaint();
            return 0;
        case ID_HELP_KEYS:
            ShowHelp();
            return 0;
        case ID_EXIT:
            SendMessageW(m_hwnd, WM_CLOSE, 0, 0);
            return 0;
        default:
            break;
        }
        break;
    }

    case StudioMsg::WM_STUDIO_CROSSHAIR_GRAB:
        OnLivePickGrab();
        return 0;

    case StudioMsg::WM_STUDIO_CROSSHAIR_DROP:
        OnLivePickDrop();
        return 0;

    case StudioMsg::WM_STUDIO_STATUS:
        if (lParam)
        {
            SetStatus(reinterpret_cast<const wchar_t*>(lParam));
        }
        return 0;

    case WM_CLOSE:
        if (m_doc.Dirty())
        {
            const int answer = MessageBoxW(
                m_hwnd, L"Patch has unsaved changes. Exit anyway?",
                L"Glass UI Studio", MB_ICONWARNING | MB_YESNO | MB_DEFBUTTON2);
            if (answer != IDYES)
                return 0;
        }
        break;

    case WM_DESTROY:
        UnregisterStudioHotKeys();
        if (m_pollTimer)
        {
            KillTimer(m_hwnd, kPollTimer);
            m_pollTimer = 0;
        }
        m_classify.Close();
        m_frame.Destroy();
        m_cross.Destroy();
        m_tree.Destroy();
        PostQuitMessage(0);
        return 0;

    default:
        break;
    }
    return DefWindowProcW(m_hwnd, msg, wParam, lParam);
}

// ─────────────────────────────────────────────────────────────────────────────
//  Выбор цели
// ─────────────────────────────────────────────────────────────────────────────

void MainWindow::PickTarget()
{
    if (m_mode == Mode::Picker)
        return;
    if (m_livePickActive)
        ReleaseLivePick();

    SetMode(Mode::Picker, L"Pick widget: drag the grip, click the crosshair to capture, RMB/Esc to cancel");
    const bool started = PickerOverlay::Start(
        m_instance, m_hwnd,
        [this](DWORD pid, std::wstring exePath) {
            if (exePath.empty())
            {
                SetMode(Mode::Idle, L"Pick cancelled.");
                return;
            }
            SetMode(Mode::Idle, L"Target selected.");
            OnTargetPicked(std::move(exePath), pid);
        });
    if (!started)
        SetMode(Mode::Idle, L"Picker already active.");
}

void MainWindow::OnTargetPicked(std::wstring exePath, DWORD pid)
{
    const std::wstring base = BaseNameOf(exePath);
    SetTargetExe(std::move(exePath), base, pid);
}

void MainWindow::SetTargetExe(std::wstring fullExe, std::wstring baseExe, DWORD pid)
{
    m_targetExeFull = std::move(fullExe);
    m_targetExeBase = std::move(baseExe);
    m_targetPid = pid;

    m_classify.Close();
    m_frame.Hide();

    m_doc.Reset(m_targetExeBase);
    m_tree.BuildProcess(pid);
    m_tree.RefreshBadges(m_doc);
    UpdateStats();

    // Сразу подтянуть уже существующий патч приложения с диска (Enabled/Local).
    const std::wstring existing = FindExistingPatch(m_targetExeBase);
    if (!existing.empty())
    {
        std::wstring error;
        if (m_doc.LoadFrom(existing, error))
        {
            m_tree.RefreshBadges(m_doc);
            UpdateStats();
        }
    }

    // Ручка прицела — на парковку.
    m_cross.ShowParked(m_crossParking);

    SetStatus(L"Target: " + m_targetExeBase +
              L" (pid " + std::to_wstring(pid) + L"). Ctrl+Alt+P — arm crosshair.");
}

// ─────────────────────────────────────────────────────────────────────────────
//  Режимы прицела
// ─────────────────────────────────────────────────────────────────────────────

void MainWindow::SetMode(Mode mode, const wchar_t* statusHint)
{
    m_mode = mode;
    const wchar_t* name = L"idle";
    if (mode == Mode::Picker)
        name = L"picker";
    else if (mode == Mode::LivePick)
        name = L"live-pick";
    if (m_modeLabel)
        SetWindowTextW(m_modeLabel, (std::wstring(L"Mode: ") + name).c_str());
    if (statusHint)
        m_statusHint = statusHint;

    // plain Esc взводится только на время режима прицела — выход без броска
    // (цель могла исчезнуть; фокус чужих окон при этом не перехватывается).
    const bool wantEsc = (mode != Mode::Idle);
    if (wantEsc && !m_escHotkeyRegistered)
    {
        m_escHotkeyRegistered = RegisterHotKey(
            m_hwnd, ID_HOTKEY_ESC_CANCEL, 0, VK_ESCAPE) != FALSE;
    }
    else if (!wantEsc && m_escHotkeyRegistered)
    {
        UnregisterHotKey(m_hwnd, ID_HOTKEY_ESC_CANCEL);
        m_escHotkeyRegistered = false;
    }

    // Ручка прицела: в режимах прицела скрыта (не мешает прицеливанию),
    // в idle — припаркована при выбранной цели.
    if (mode == Mode::Idle)
    {
        if (m_targetPid)
            m_cross.ShowParked(m_crossParking);
    }
    else
    {
        m_cross.Hide();
    }

    UpdateStats();
    SetStatus(m_statusHint); // перерисовать строку статуса с новым режимом
}

void MainWindow::ArmLivePick(bool held)
{
    if (!m_targetPid)
    {
        SetStatus(L"No target — pick one first (Ctrl+Alt+T).");
        return;
    }
    if (m_mode == Mode::Picker)
        return;
    m_livePickActive = true;
    m_livePickHeld = held;
    m_liveTarget = nullptr;
    m_cross.SetLiveState(true, held);
    SetMode(
        Mode::LivePick,
        held ? L"Crosshair grabbed — release over the element (Esc cancels)."
             : L"Crosshair armed — click the element to select it (Esc cancels).");
    m_cross.Hide();
}

void MainWindow::ReleaseLivePick()
{
    m_livePickActive = false;
    m_livePickHeld = false;
    m_liveTarget = nullptr;
    m_cross.SetLiveState(false, false);
    SetMode(Mode::Idle, L"Crosshair released."); // SetMode паркует ручку
    UpdateHighlight();
}

void MainWindow::OnLivePickGrab()
{
    ArmLivePick(true);
}

void MainWindow::CancelPickOrLive()
{
    if (m_mode == Mode::Picker)
    {
        PickerOverlay::Cancel(); // callback переведёт режим в Idle
        return;
    }
    if (m_livePickActive)
    {
        ReleaseLivePick();
        SetStatus(L"Live pick cancelled.");
        return;
    }
    m_frame.Hide();
}

void MainWindow::OnLivePickDrop()
{
    if (!m_livePickActive)
        return;

    HWND hit = PointTargetDeepest();
    ReleaseLivePick();

    if (!hit)
    {
        SetStatus(L"Drop outside the target application — nothing selected.");
        return;
    }
    if (m_tree.SelectHwnd(hit))
    {
        OnSelectionChanged(hit);
        SetStatus(L"Selected: " + ClassNameOf(hit));
    }
    else if (HWND root = GetAncestor(hit, GA_ROOT); root && m_tree.SelectHwnd(root))
    {
        OnSelectionChanged(root);
        SetStatus(L"Selected root: " + ClassNameOf(root));
    }
}

// ─────────────────────────────────────────────────────────────────────────────
//  Опрос и подсветка
// ─────────────────────────────────────────────────────────────────────────────

HWND MainWindow::PointTargetRoot() const
{
    POINT pt{};
    if (!GetCursorPos(&pt))
        return nullptr;
    HWND hit = WindowFromPoint(pt);
    if (!hit)
        return nullptr;
    HWND root = GetAncestor(hit, GA_ROOT);
    if (!root)
        root = hit;
    DWORD pid = 0;
    GetWindowThreadProcessId(root, &pid);
    if (pid == 0 || pid != m_targetPid)
        return nullptr;
    return root;
}

HWND MainWindow::PointTargetDeepest() const
{
    POINT pt{};
    if (!GetCursorPos(&pt))
        return nullptr;
    HWND root = PointTargetRoot();
    if (!root)
        return nullptr;
    HWND hit = WindowFromPoint(pt);
    if (hit && GetAncestor(hit, GA_ROOT) == root)
        return hit;
    return root;
}

void MainWindow::OnPollTimer()
{
    if (m_mode == Mode::Picker)
        return; // pump picker'а обрабатывает выбор

    if (m_livePickActive)
    {
        HWND hit = PointTargetDeepest();
        if (hit != m_liveTarget)
        {
            m_liveTarget = hit;
            if (hit)
            {
                m_frame.MoveTo(hit);
                m_frame.SetState(HighlightFrame::State::Amber);
                UpdateDetails(hit);
                SetStatus(L"In control: " + ClassNameOf(hit) +
                          L" — click to select the ROOT window.");
            }
            else
            {
                m_frame.Hide();
                SetStatus(L"Outside the target application.");
            }
        }
        return;
    }

    // Idle: подсветка следует за выделением в дереве.
    const HWND sel = m_tree.SelectedHwnd();
    if (sel != m_frame.Target())
    {
        if (sel)
        {
            m_frame.MoveTo(sel);
            m_frame.SetState(
                m_doc.Matches(sel) ? HighlightFrame::State::Blue
                                   : HighlightFrame::State::Amber);
        }
        else
        {
            m_frame.Hide();
        }
    }
}

void MainWindow::UpdateHighlight()
{
    const HWND sel = m_livePickActive ? m_liveTarget : m_tree.SelectedHwnd();
    if (!sel)
    {
        m_frame.Hide();
        return;
    }
    m_frame.MoveTo(sel);
    m_frame.SetState(
        m_doc.Matches(sel) ? HighlightFrame::State::Blue
                           : HighlightFrame::State::Amber);
}

// ─────────────────────────────────────────────────────────────────────────────
//  Действия
// ─────────────────────────────────────────────────────────────────────────────

void MainWindow::ShowClassify()
{
    HWND target = m_tree.SelectedHwnd();
    if (!target)
    {
        SetStatus(L"Select a window in the tree first (or arm the crosshair).");
        return;
    }

    ClassifyDialog::Fields fields;
    fields.backgroundCaller = m_targetExeBase;
    fields.textCaller = m_targetExeBase;
    fields.backgroundApi = L"uxtheme!DrawThemeBackground";
    fields.backgroundMode = L"opaqueBlack";
    fields.textApi = L"user32!DrawTextExW";
    fields.allProcesses = m_doc.AllProcesses();
    fields.autoHooks = true;

    if (const auto idx = m_doc.FindMatch(target))
    {
        const PatchDocument::Entry& e = m_doc.Entries()[*idx];
        fields.role = e.role;
        fields.kind = e.kind;
        fields.parentClass = e.parentClass;
        fields.hasStyleMask = e.hasStyleMask;
        fields.styleMask = e.styleMask;
        fields.autoHooks = e.origin == L"auto";
        for (const auto& hook : e.hooks)
        {
            if (hook.role == GlassShared::GlassPatchHookRole::Background &&
                fields.backgroundApi == L"uxtheme!DrawThemeBackground")
            {
                fields.backgroundApi = hook.api;
                fields.backgroundMode = GlassShared::GlassPatchBackgroundModeName(hook.mode);
                fields.backgroundCaller = hook.caller.module;
                fields.autoHooks = false;
            }
            else if (hook.role == GlassShared::GlassPatchHookRole::Text &&
                     fields.textApi == L"user32!DrawTextExW")
            {
                fields.textApi = hook.api;
                fields.textCaller = hook.caller.module;
                fields.autoHooks = false;
            }
        }
        if (!e.hooks.empty() && e.origin == L"auto")
        {
            const auto& first = e.hooks.front();
            fields.backgroundCaller = first.caller.module;
            fields.textCaller = first.caller.module;
            fields.autoHooks = true;
        }
        else if (!e.hooks.empty())
        {
            fields.autoHooks = false;
        }
    }

    m_classify.Show(
        m_instance, m_hwnd, target, std::move(fields),
        [this](const ClassifyDialog::Fields& f) { OnClassifyApplied(f); });
}

void MainWindow::OnClassifyApplied(const ClassifyDialog::Fields& fields)
{
    const HWND target = m_classify.Target();
    if (!target)
        return;
    m_doc.SetAllProcesses(fields.allProcesses);
    m_doc.UpsertForHwnd(
        target, fields.role, fields.kind, fields.parentClass,
        fields.hasStyleMask, fields.styleMask,
        fields.ResolveHooks(),
        fields.autoHooks ? L"auto" : L"manual",
        false);
    m_tree.RefreshBadges(m_doc);
    UpdateStats();
    UpdateDetails(target);
    UpdateHighlight();
    SetStatus(L"Classification applied to " + ClassNameOf(target) +
              L" (unsaved — Save patch).");
}

void MainWindow::SavePatch()
{
    if (!m_doc.HasExe())
    {
        SetStatus(L"No target — pick one first (Ctrl+Alt+T).");
        return;
    }
    const std::wstring dir = PatchDir();
    if (dir.empty())
    {
        SetStatus(L"Cannot resolve %LOCALAPPDATA%\\GlassPlatform\\Patches\\Local.");
        return;
    }
    const std::wstring defaultPath = dir + L"\\" + m_doc.Id() + L".glasspatch";

    wchar_t file[MAX_PATH]{};
    wcsncpy_s(file, defaultPath.c_str(), _TRUNCATE);

    wchar_t filters[] = L"Glass patch (*.glasspatch)\0*.glasspatch\0All files (*.*)\0*.*\0";
    OPENFILENAMEW ofn{};
    ofn.lStructSize = sizeof(ofn);
    ofn.hwndOwner = m_hwnd;
    ofn.lpstrFilter = filters;
    ofn.lpstrFile = file;
    ofn.nMaxFile = MAX_PATH;
    ofn.lpstrDefExt = L"glasspatch";
    ofn.Flags = OFN_OVERWRITEPROMPT | OFN_PATHMUSTEXIST;
    if (!GetSaveFileNameW(&ofn))
        return;

    std::wstring error;
    if (!m_doc.Save(file, error))
    {
        MessageBoxW(m_hwnd, error.empty() ? L"Save failed." : error.c_str(),
                    L"Glass UI Studio", MB_ICONERROR);
        return;
    }

    // Включённый снимок — то, что читает платформа. Патч не «устанавливается»:
    // локальный файл остаётся источником, снимок можно выключить удалением.
    const std::wstring enabledDir = GlassShared::GlassPatchEnabledDirectory();
    std::wstring enabledPath;
    if (!enabledDir.empty())
    {
        enabledPath = enabledDir + L"\\" + m_doc.Id() + L".glasspatch";
        if (_wcsicmp(file, enabledPath.c_str()) != 0)
        {
            if (!m_doc.Save(enabledPath, error))
            {
                MessageBoxW(m_hwnd,
                            (L"Saved locally, but failed to enable the snapshot:\n" + error).c_str(),
                            L"Glass UI Studio", MB_ICONERROR);
                SetStatus(L"Saved locally; enable failed.");
                UpdateStats();
                return;
            }
        }
    }
    SetStatus(L"Saved and enabled: " + enabledPath);
    UpdateStats();
    RefreshFromPlatform();
}

void MainWindow::RefreshFromPlatform()
{
    if (!m_doc.HasExe() || m_doc.Id().empty())
        return;
    const std::wstring dir = GlassShared::GlassPatchEnabledDirectory();
    if (dir.empty())
        return;
    std::wstring error;
    if (m_doc.LoadFrom(dir + L"\\" + m_doc.Id() + L".glasspatch", error))
    {
        m_tree.RefreshBadges(m_doc);
        UpdateStats();
        UpdateDetails(m_tree.SelectedHwnd());
    }
}

void MainWindow::ForceRepaint()
{
    if (!m_targetPid)
    {
        SetStatus(L"No target — pick one first.");
        return;
    }

    // Тот же форс, что и в overlay Auto-режиме: WM_NCPAINT в каждый
    // top-level окна приложения (не чаще раза в 150 мс).
    static ULONGLONG last = 0;
    const ULONGLONG now = GetTickCount64();
    if (now - last < 150)
    {
        SetStatus(L"Repaint throttled (150 ms).");
        return;
    }
    last = now;

    struct Ctx
    {
        DWORD pid;
        int count;
    } ctx{ m_targetPid, 0 };

    EnumWindows(
        [](HWND hwnd, LPARAM lParam) -> BOOL {
            auto* c = reinterpret_cast<Ctx*>(lParam);
            DWORD pid = 0;
            GetWindowThreadProcessId(hwnd, &pid);
            if (pid == c->pid)
            {
                DWORD_PTR result = 0;
                if (SendMessageTimeoutW(hwnd, WM_NCPAINT, 0, 0,
                                        SMTO_ABORTIFHUNG, 100, &result))
                {
                    ++c->count;
                }
            }
            return TRUE;
        },
        reinterpret_cast<LPARAM>(&ctx));

    SetStatus(L"Forced repaint: " + std::to_wstring(ctx.count) + L" window(s).");
}

void MainWindow::ShowHelp() const
{
    MessageBoxW(
        m_hwnd,
        L"Glass UI Studio — hotkeys:\n\n"
        L"Ctrl+Alt+T — pick target: floating crosshair widget\n"
        L"Ctrl+Alt+P — arm the crosshair (live pick)\n"
        L"Ctrl+Alt+D — classify the selected window\n"
        L"Esc — exit the current pick mode (no drop)\n"
        L"Ctrl+Alt+Esc — same as Esc (always registered)\n"
        L"F1 — this help\n\n"
        L"Pick widget: drag the grip to aim, click the crosshair\n"
        L"to capture the window underneath; RMB cancels. It never\n"
        L"steals focus — an open context menu stays open.\n"
        L"Live pick: aim, then click (or release the grabbed handle)\n"
        L"to select the ROOT window — drop highlight.\n\n"
        L"Workflow: pick target → crosshair/select element → Classify… → "
        L"Save and enable → Repaint…\n"
        L"Patch model: scope (process/all), classification, background hooks\n"
        L"(opaqueBlack / alphaBrush), text hooks and the caller module.\n"
        L"Local source: %LOCALAPPDATA%\\GlassPlatform\\Patches\\Local\\*.glasspatch\n"
        L"Enabled snapshots read by the platform:\n"
        L"  %LOCALAPPDATA%\\GlassPlatform\\Patches\\Enabled\\*.glasspatch\n"
        L"The running platform hot-reloads Enabled snapshots. Patches are not installed.",
        L"Glass UI Studio — Help", MB_ICONINFORMATION);
}

// ─────────────────────────────────────────────────────────────────────────────
//  Details / статус / статистика
// ─────────────────────────────────────────────────────────────────────────────

void MainWindow::OnSelectionChanged(HWND hwnd)
{
    UpdateDetails(hwnd);
    if (!m_livePickActive)
    {
        if (hwnd)
        {
            m_frame.MoveTo(hwnd);
            m_frame.SetState(
                m_doc.Matches(hwnd) ? HighlightFrame::State::Blue
                                    : HighlightFrame::State::Amber);
        }
        else
        {
            m_frame.Hide();
        }
    }
    if (m_classify.IsOpen())
        m_classify.SetTarget(hwnd);
}

namespace
{
    void AddRow(HWND list, const wchar_t* prop, const std::wstring& value)
    {
        LVITEMW item{};
        item.mask = LVIF_TEXT;
        item.iItem = ListView_GetItemCount(list);
        item.pszText = const_cast<LPWSTR>(prop);
        const int row = ListView_InsertItem(list, &item);
        if (row >= 0)
        {
            item.iSubItem = 1;
            item.pszText = const_cast<LPWSTR>(value.c_str());
            ListView_SetItem(list, &item);
        }
    }
}

void MainWindow::UpdateDetails(HWND hwnd)
{
    if (!m_details)
        return;
    ListView_DeleteAllItems(m_details);
    if (!hwnd)
    {
        AddRow(m_details, L"(none)", L"Select a window in the tree");
        return;
    }

    wchar_t cls[256]{};
    GetClassNameW(hwnd, cls, 256);
    wchar_t title[256]{};
    GetWindowTextW(hwnd, title, 256);

    DWORD pid = 0;
    GetWindowThreadProcessId(hwnd, &pid);

    RECT rect{};
    GetWindowRect(hwnd, &rect);
    wchar_t bounds[128]{};
    swprintf_s(bounds, L"%d,%d %dx%d",
               rect.left, rect.top,
               rect.right - rect.left, rect.bottom - rect.top);

    const auto style = static_cast<UINT_PTR>(GetWindowLongPtrW(hwnd, GWL_STYLE));
    wchar_t styleText[48]{};
    swprintf_s(styleText, L"0x%08X", static_cast<UINT>(style));

    AddRow(m_details, L"Class", cls);
    AddRow(m_details, L"Text", title);
    AddRow(m_details, L"PID", std::to_wstring(pid));
    AddRow(m_details, L"Target exe", m_targetExeBase.empty() ? L"—" : m_targetExeBase);

    wchar_t parentCls[256]{};
    if (HWND parent = GetParent(hwnd))
        GetClassNameW(parent, parentCls, 256);
    AddRow(m_details, L"Parent class", parentCls[0] ? parentCls : L"(top-level)");

    AddRow(m_details, L"Style", styleText);
    AddRow(m_details, L"Bounds", bounds);
    AddRow(m_details, L"Visible", (IsWindowVisible(hwnd) ? L"yes" : L"no"));
    AddRow(m_details, L"Enabled", (IsWindowEnabled(hwnd) ? L"yes" : L"no"));

    AddRow(m_details, L"Patch id", m_doc.Id());
    AddRow(m_details, L"Patch scope", m_doc.AllProcesses() ? L"all processes" : L"this process");

    if (const auto idx = m_doc.FindMatch(hwnd))
    {
        const PatchDocument::Entry& e = m_doc.Entries()[*idx];
        AddRow(m_details, L"Role", e.role.empty() ? L"(auto)" : e.role);
        AddRow(m_details, L"Kind", e.kind.empty() ? L"(auto)" : e.kind);
        AddRow(m_details, L"Rule origin", e.origin + (e.verified ? L" (verified)" : L" (not verified)"));
        if (!e.parentClass.empty())
            AddRow(m_details, L"Match parentClass", e.parentClass);
        if (e.hasStyleMask)
        {
            wchar_t mask[32]{};
            swprintf_s(mask, L"0x%08X", e.styleMask);
            AddRow(m_details, L"Match styleMask", mask);
        }
        if (e.hooks.empty())
        {
            AddRow(m_details, L"Hooks", L"none (classification only)");
        }
        else
        {
            for (const auto& hook : e.hooks)
            {
                std::wstring value = hook.api;
                if (hook.role == GlassShared::GlassPatchHookRole::Background)
                {
                    value += L" [";
                    value += GlassShared::GlassPatchBackgroundModeName(hook.mode);
                    value += L"]";
                }
                value += L" <- ";
                value += hook.caller.module;
                if (hook.caller.match == GlassShared::GlassPatchCallerMatch::Stack)
                    value += L" (stack:" + std::to_wstring(hook.caller.maxDepth) + L")";
                AddRow(m_details, L"Hook", value);
            }
        }
    }
    else
    {
        AddRow(m_details, L"Role", L"—");
        AddRow(m_details, L"Kind", L"—");
        AddRow(m_details, L"Hooks", L"—");
    }
    AddRow(m_details, L"Classification", m_doc.VerdictText(hwnd));
}

void MainWindow::UpdateStats()
{
    if (!m_stats)
        return;
    std::wstring text;
    if (m_targetExeBase.empty())
    {
        text = L"Target: — | Patch entries: 0";
    }
    else
    {
        text = L"Target: " + m_targetExeBase;
        if (m_targetPid)
            text += L" (pid " + std::to_wstring(m_targetPid) + L")";
        text += L" | Scope: ";
        text += m_doc.AllProcesses() ? L"all processes" : L"this process";
        text += L" | Patch entries: " + std::to_wstring(m_doc.Entries().size());
        if (!m_doc.Id().empty())
            text += L" | " + m_doc.Id();
        if (m_doc.Dirty())
            text += L" (unsaved)";
    }
    SetWindowTextW(m_stats, text.c_str());
}

void MainWindow::SetStatus(const std::wstring& text)
{
    m_statusHint = text;
    std::wstring full = m_statusHint;
    if (m_mode == Mode::Picker)
        full += L" | Mode: picker";
    else if (m_mode == Mode::LivePick)
        full += L" | Mode: live-pick";
    if (m_status)
        SetWindowTextW(m_status, full.c_str());
}

// ─────────────────────────────────────────────────────────────────────────────
//  Хоткеи процесса
// ─────────────────────────────────────────────────────────────────────────────

void MainWindow::RegisterStudioHotKeys()
{
    RegisterHotKey(m_hwnd, ID_HOTKEY_PICKTARGET, MOD_CONTROL | MOD_ALT, 'T');
    RegisterHotKey(m_hwnd, ID_HOTKEY_PICK, MOD_CONTROL | MOD_ALT, 'P');
    RegisterHotKey(m_hwnd, ID_HOTKEY_CLASSIFY, MOD_CONTROL | MOD_ALT, 'D');
    RegisterHotKey(m_hwnd, ID_HOTKEY_ESC, MOD_CONTROL | MOD_ALT, VK_ESCAPE);
    RegisterHotKey(m_hwnd, ID_HOTKEY_HELP, 0, VK_F1);
}

void MainWindow::UnregisterStudioHotKeys()
{
    UnregisterHotKey(m_hwnd, ID_HOTKEY_PICKTARGET);
    UnregisterHotKey(m_hwnd, ID_HOTKEY_PICK);
    UnregisterHotKey(m_hwnd, ID_HOTKEY_CLASSIFY);
    UnregisterHotKey(m_hwnd, ID_HOTKEY_ESC);
    UnregisterHotKey(m_hwnd, ID_HOTKEY_HELP);
    if (m_escHotkeyRegistered)
    {
        UnregisterHotKey(m_hwnd, ID_HOTKEY_ESC_CANCEL);
        m_escHotkeyRegistered = false;
    }
}
