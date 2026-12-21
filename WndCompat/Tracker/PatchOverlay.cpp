#include "WndPch.h"

#include "WndCompat.h"
#include "Tracker/PatchOverlay.h"

#include "Tracker/BackdropPolicyRescan.h"
#include "Tracker/WinEventHandler.h"

#include <GlassMessages.h>
#include <GlassPatch.h>
#include <wil.h>

#include <string>
#include <thread>
#include <unordered_set>
#include <vector>

// ─────────────────────────────────────────────────────────────────────────────
//  PatchOverlay — оверлей классификатора из *.glasspatch (GlassUIStudio).
//  Данные неизменяемы после публикации: читатели делят SRW-лок на чтение,
//  перезапись снапшота только под эксклюзивным локом.
// ─────────────────────────────────────────────────────────────────────────────
namespace WndCompat::PatchOverlay
{
    namespace
    {
        struct Entry
        {
            std::wstring clsLower;
            WindowRole role = WindowRole::Ignored;
            ControlKind kind = ControlKind::Unknown;
            bool roleForced = false;   // роль задана в патче (иначе выводится из стилей)
            bool hasParent = false;
            std::wstring parentLower;
            bool hasMask = false;
            UINT mask = 0;
        };

        struct Rule
        {
            std::wstring exeLower;
            std::vector<Entry> entries;
        };

        struct Snapshot
        {
            std::vector<Rule> rules;
        };

        SRWLOCK g_lock = SRWLOCK_INIT;
        const Snapshot* g_snapshot = nullptr; // под g_lock

        // InterlockedExchange-флаг коалесценции релоадов (watcher-поток).
        LONG g_reloadPending = 0;
        std::atomic<bool> g_running{ false };
        std::thread g_thread;
        wil::unique_handle g_stopEvent;

        // ── Имена → enum ──────────────────────────────────────────────────────

        [[nodiscard]] bool EqualsI(const std::wstring& a, const wchar_t* b) noexcept
        {
            return _wcsicmp(a.c_str(), b) == 0;
        }

        [[nodiscard]] std::wstring ToLower(std::wstring s)
        {
            for (auto& c : s)
                c = static_cast<wchar_t>(towlower(c));
            return s;
        }

        [[nodiscard]] WindowRole RoleFromName(const std::wstring& name) noexcept
        {
            if (EqualsI(name, L"Root")) return WindowRole::Root;
            if (EqualsI(name, L"Popup")) return WindowRole::Popup;
            if (EqualsI(name, L"Control")) return WindowRole::Control;
            if (EqualsI(name, L"Tray")) return WindowRole::Tray;
            if (EqualsI(name, L"Special")) return WindowRole::Special;
            if (EqualsI(name, L"Ignored")) return WindowRole::Ignored;
            return WindowRole::Ignored;
        }

        // Паритет GlassShared::GlassPatchKindNames() ↔ ControlKind.
        [[nodiscard]] ControlKind KindFromName(const std::wstring& n) noexcept
        {
            struct Row { const wchar_t* name; ControlKind kind; };
            static const Row kRows[] = {
                { L"Unknown", ControlKind::Unknown },
                { L"Button", ControlKind::Button },
                { L"Static", ControlKind::Static },
                { L"Edit", ControlKind::Edit },
                { L"RichEdit20W", ControlKind::RichEdit20W },
                { L"RichEdit50W", ControlKind::RichEdit50W },
                { L"ListBox", ControlKind::ListBox },
                { L"ComboBox", ControlKind::ComboBox },
                { L"ComboBoxEx32", ControlKind::ComboBoxEx32 },
                { L"ListView", ControlKind::ListView },
                { L"TreeView", ControlKind::TreeView },
                { L"TabControl", ControlKind::TabControl },
                { L"ProgressBar", ControlKind::ProgressBar },
                { L"StatusBar", ControlKind::StatusBar },
                { L"TrackBar", ControlKind::TrackBar },
                { L"UpDown", ControlKind::UpDown },
                { L"Header", ControlKind::Header },
                { L"Animate", ControlKind::Animate },
                { L"ScrollBar", ControlKind::ScrollBar },
                { L"DateTimePicker", ControlKind::DateTimePicker },
                { L"MonthCal", ControlKind::MonthCal },
                { L"ReBar", ControlKind::ReBar },
                { L"CoolBar", ControlKind::CoolBar },
                { L"ToolBar", ControlKind::ToolBar },
                { L"DirectUI", ControlKind::DirectUI },
                { L"NetUI", ControlKind::NetUI },
                { L"NetUiToolWindow", ControlKind::NetUiToolWindow },
                { L"AMCCustomTab", ControlKind::AMCCustomTab },
                { L"DelphiContainer", ControlKind::DelphiContainer },
                { L"GenericContainer", ControlKind::GenericContainer },
                { L"WinForms_Button", ControlKind::WinForms_Button },
                { L"WinForms_Static", ControlKind::WinForms_Static },
                { L"WinForms_Edit", ControlKind::WinForms_Edit },
                { L"WinForms_RichEdit20W", ControlKind::WinForms_RichEdit20W },
                { L"WinForms_RichEdit50W", ControlKind::WinForms_RichEdit50W },
                { L"WinForms_ListBox", ControlKind::WinForms_ListBox },
                { L"WinForms_ListView", ControlKind::WinForms_ListView },
                { L"WinForms_TabControl", ControlKind::WinForms_TabControl },
                { L"WinForms_DateTimePicker", ControlKind::WinForms_DateTimePicker },
                { L"WinForms_ComboBox", ControlKind::WinForms_ComboBox },
                { L"WinForms_Window", ControlKind::WinForms_Window },
                { L"Atl_Edit", ControlKind::Atl_Edit },
                { L"Atl_ToolBar", ControlKind::Atl_ToolBar },
                { L"Atl_ListBox", ControlKind::Atl_ListBox },
                { L"Wtl_SearchBand", ControlKind::Wtl_SearchBand },
                { L"WinUiDesktopBridge", ControlKind::WinUiDesktopBridge },
                { L"WinUiContentBridge", ControlKind::WinUiContentBridge },
                { L"WinUiPopupBridge", ControlKind::WinUiPopupBridge },
                { L"ListviewPopup", ControlKind::ListviewPopup },
                { L"ViewControl", ControlKind::ViewControl },
                { L"ComboLBox", ControlKind::ComboLBox },
                { L"InternetExplorer_Server", ControlKind::InternetExplorer_Server },
                { L"ShellTray", ControlKind::ShellTray },
                { L"ShellNotificationCore", ControlKind::ShellNotificationCore },
                { L"ShellStartMenuCore", ControlKind::ShellStartMenuCore },
                { L"NativeTopLevelRoot", ControlKind::NativeTopLevelRoot },
                { L"FileExplorerShellRoot", ControlKind::FileExplorerShellRoot },
                { L"FileExplorerIslandContainer", ControlKind::FileExplorerIslandContainer },
            };
            for (const Row& r : kRows)
            {
                if (EqualsI(n, r.name))
                    return r.kind;
            }
            return ControlKind::Unknown;
        }

        // ── Имя exe из пути ───────────────────────────────────────────────────

        [[nodiscard]] std::wstring ExeBaseLower(const wchar_t* path) noexcept
        {
            const wchar_t* base = path;
            for (const wchar_t* p = path; *p; ++p)
            {
                if (*p == L'\\' || *p == L'/')
                    base = p + 1;
            }
            return ToLower(base);
        }

        [[nodiscard]] bool QueryExeBaseLower(DWORD pid, std::wstring& out)
        {
            wil::unique_handle process(
                OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid));
            if (!process)
                return false;
            wchar_t path[MAX_PATH]{};
            DWORD size = MAX_PATH;
            if (!QueryFullProcessImageNameW(process.get(), 0, path, &size))
                return false;
            out = ExeBaseLower(path);
            return !out.empty();
        }

        // ── Снапшот ───────────────────────────────────────────────────────────

        void PublishSnapshot(std::unique_ptr<Snapshot> next) noexcept
        {
            const Snapshot* raw = next.release();
            AcquireSRWLockExclusive(&g_lock);
            const Snapshot* old = g_snapshot;
            g_snapshot = raw;
            ReleaseSRWLockExclusive(&g_lock);
            delete old;
        }

        [[nodiscard]] const Snapshot* AcquireSnapshot() noexcept
        {
            AcquireSRWLockShared(&g_lock);
            const Snapshot* snap = g_snapshot;
            ReleaseSRWLockShared(&g_lock);
            return snap;
        }

        // Читать данные снапшота можно только под shared-локом (снапшот
        // освобождается после свопа под эксклюзивным). Вложенный доступ:
        [[nodiscard]] bool MatchEntry(
            const Entry& e, HWND hwnd, const std::wstring& normalizedCls,
            const std::wstring& rawCls) noexcept
        {
            const std::wstring& n = normalizedCls;
            if (!(e.clsLower.size() == n.size() &&
                  _wcsnicmp(e.clsLower.c_str(), n.c_str(), n.size()) == 0) &&
                !(e.clsLower.size() == rawCls.size() &&
                  _wcsnicmp(e.clsLower.c_str(), rawCls.c_str(), rawCls.size()) == 0))
            {
                return false;
            }
            if (e.hasParent)
            {
                HWND parent = GetParent(hwnd);
                if (!parent)
                    return false;
                wchar_t parentCls[128]{};
                if (!GetClassNameW(parent, parentCls, 128))
                    return false;
                const std::wstring parentLower = ToLower(parentCls);
                if (e.parentLower.size() != parentLower.size() ||
                    _wcsnicmp(e.parentLower.c_str(), parentLower.c_str(),
                              e.parentLower.size()) != 0)
                {
                    return false;
                }
            }
            if (e.hasMask)
            {
                const auto style = static_cast<UINT>(
                    GetWindowLongPtrW(hwnd, GWL_STYLE));
                if ((style & e.mask) != e.mask)
                    return false;
            }
            return true;
        }

        // ── Загрузка каталога ─────────────────────────────────────────────────

        void LoadOneFile(const std::wstring& path, Snapshot& snapshot)
        {
            GlassShared::GlassPatchDocument doc;
            std::wstring error;
            if (!GlassShared::LoadGlassPatchFile(path.c_str(), doc, &error))
            {
                DebugLog(
                    DBG_WARNING,
                    L"[WndCompat][Patch] skip %s: %s",
                    path.c_str(), error.c_str());
                return;
            }
            if (!doc.enabled)
                return;
            if (doc.classification.empty())
                return;

            Rule rule;
            rule.exeLower = ToLower(doc.exe);
            for (const auto& c : doc.classification)
            {
                Entry e;
                e.clsLower = ToLower(c.cls);
                if (e.clsLower.empty())
                    continue;
                if (!c.role.empty())
                {
                    e.role = RoleFromName(c.role);
                    e.roleForced = true;
                }
                if (!c.kind.empty())
                    e.kind = KindFromName(c.kind);
                if (!c.match.parentClass.empty())
                {
                    e.hasParent = true;
                    e.parentLower = ToLower(c.match.parentClass);
                }
                if (c.match.hasStyleMask)
                {
                    e.hasMask = true;
                    e.mask = c.match.styleMask;
                }
                rule.entries.push_back(std::move(e));
            }
            if (rule.entries.empty())
                return;

            // Один exe — одна запись: несколько файлов на exe мержатся.
            for (auto& existing : snapshot.rules)
            {
                if (existing.exeLower == rule.exeLower)
                {
                    for (auto& e : rule.entries)
                        existing.entries.push_back(std::move(e));
                    return;
                }
            }
            snapshot.rules.push_back(std::move(rule));
        }

        void LoadFromDiskImpl() noexcept
        {
            auto snapshot = std::make_unique<Snapshot>();
            const std::wstring dir = GlassShared::GlassPatchDirectory();
            if (dir.empty())
            {
                PublishSnapshot(std::move(snapshot));
                return;
            }

            WIN32_FIND_DATAW fd{};
            const std::wstring pattern = dir + L"\\*.glasspatch";
            HANDLE hFind = FindFirstFileW(pattern.c_str(), &fd);
            if (hFind != INVALID_HANDLE_VALUE)
            {
                do
                {
                    if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)
                        continue;
                    LoadOneFile(dir + L"\\" + fd.cFileName, *snapshot);
                } while (FindNextFileW(hFind, &fd));
                FindClose(hFind);
            }

            DebugLog(
                L"[WndCompat][Patch] loaded %u rule(s) from %s",
                static_cast<unsigned>(snapshot->rules.size()), dir.c_str());
            PublishSnapshot(std::move(snapshot));
        }

        // ── Watcher каталога ──────────────────────────────────────────────────

        void WatcherProc() noexcept
        {
            const std::wstring dir = GlassShared::GlassPatchDirectory();
            if (dir.empty())
                return;

            wil::unique_handle dirHandle(CreateFileW(
                dir.c_str(), FILE_LIST_DIRECTORY,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                nullptr, OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OVERLAPPED, nullptr));
            if (!dirHandle)
                return;

            wil::unique_handle completionEvent(
                CreateEventW(nullptr, TRUE, FALSE, nullptr));
            if (!completionEvent)
                return;

            alignas(DWORD) unsigned char buffer[4096];
            OVERLAPPED ov{};
            ov.hEvent = completionEvent.get();

            for (;;)
            {
                DWORD notifyBytes = 0;
                ZeroMemory(buffer, sizeof(buffer));
                if (!ReadDirectoryChangesW(
                        dirHandle.get(), buffer, sizeof(buffer), FALSE,
                        FILE_NOTIFY_CHANGE_FILE_NAME | FILE_NOTIFY_CHANGE_LAST_WRITE |
                            FILE_NOTIFY_CHANGE_SIZE,
                        &notifyBytes, &ov, nullptr))
                {
                    break;
                }

                HANDLE waits[2] = { g_stopEvent.get(), completionEvent.get() };
                const DWORD wait = WaitForMultipleObjects(2, waits, FALSE, INFINITE);
                if (wait != WAIT_OBJECT_0 + 1)
                    break; // стоп

                DWORD transferred = 0;
                if (!GetOverlappedResult(dirHandle.get(), &ov, &transferred, FALSE))
                {
                    ResetEvent(completionEvent.get());
                    continue;
                }
                ResetEvent(completionEvent.get());

                bool relevant = false;
                for (DWORD offset = 0; offset < transferred; )
                {
                    const auto* info = reinterpret_cast<const FILE_NOTIFY_INFORMATION*>(
                        buffer + offset);
                    const size_t nameChars = info->FileNameLength / sizeof(wchar_t);
                    if (nameChars >= 11) // «.glasspatch»
                    {
                        const wchar_t* tail = info->FileName + nameChars - 11;
                        if (_wcsicmp(tail, L".glasspatch") == 0)
                            relevant = true;
                    }
                    if (info->NextEntryOffset == 0)
                        break;
                    offset += info->NextEntryOffset;
                }

                if (relevant && InterlockedExchange(&g_reloadPending, 1) == 0)
                {
                    HWND control = WndCompat::GetControlWindow();
                    if (!control || !PostMessageW(control, WM_GLASS_PATCH_RELOAD, 0, 0))
                        InterlockedExchange(&g_reloadPending, 0);
                }
            }
        }

        // ── Rescan затронутых процессов ──────────────────────────────────────

        void RescanProcessesWithRules() noexcept
        {
            std::vector<DWORD> pids;
            std::unordered_set<DWORD> seen;
            std::pair<std::vector<DWORD>*, std::unordered_set<DWORD>*> out{ &pids, &seen };

            EnumWindows(
                [](HWND hWnd, LPARAM lParam) -> BOOL {
                    auto* out = reinterpret_cast<
                        std::pair<std::vector<DWORD>*, std::unordered_set<DWORD>*>*>(lParam);
                    DWORD pid = 0;
                    GetWindowThreadProcessId(hWnd, &pid);
                    if (pid == 0 || out->second->contains(pid))
                        return TRUE;

                    std::wstring exe;
                    if (!QueryExeBaseLower(pid, exe))
                        return TRUE;

                    const Snapshot* snap = AcquireSnapshot();
                    if (!snap)
                        return TRUE;
                    bool has = false;
                    for (const auto& rule : snap->rules)
                    {
                        if (rule.exeLower == exe)
                        {
                            has = true;
                            break;
                        }
                    }
                    if (!has)
                        return TRUE;

                    out->second->insert(pid);
                    out->first->push_back(pid);
                    return TRUE;
                },
                reinterpret_cast<LPARAM>(&out));

            for (const DWORD pid : pids)
            {
                BackdropPolicyRescan::WindowScanContext ctx;
                ctx.pid = pid;
                ctx.scanTid = GetCurrentThreadId();
                ctx.mode = WinEventHook_GetMode();
                ctx.phase = L"patch-reload";
                BackdropPolicyRescan::RunProcessWindowScan(ctx);
                DebugLog(
                    L"[WndCompat][Patch] rescan pid=%u top=%u/%u child=%u/%u",
                    pid, ctx.stats.topDirect, ctx.stats.topPosted,
                    ctx.stats.childDirect, ctx.stats.childPosted);
            }
        }
    } // namespace

    // ═════════════════════════════════════════════════════════════════════════
    //  API
    // ═════════════════════════════════════════════════════════════════════════

    void LoadFromDisk() noexcept
    {
        LoadFromDiskImpl();
    }

    void StartWatcher() noexcept
    {
        if (g_running.exchange(true))
            return;
        g_stopEvent.reset(CreateEventW(nullptr, TRUE, FALSE, nullptr));
        if (!g_stopEvent)
        {
            g_running.store(false);
            return;
        }
        g_thread = std::thread(
            []() noexcept
            {
                WatcherProc();
            });
    }

    void Shutdown() noexcept
    {
        if (!g_running.exchange(false))
        {
            // Watcher не запускался — просто освободить снапшот.
            PublishSnapshot(nullptr);
            return;
        }
        if (g_stopEvent)
            SetEvent(g_stopEvent.get());
        if (g_thread.joinable())
            g_thread.join();
        g_stopEvent.reset();
        PublishSnapshot(nullptr);
    }

    bool TryClassify(
        HWND hwnd, const std::wstring& normalizedCls, ClassifyResult& out) noexcept
    {
        if (!hwnd || !IsWindow(hwnd))
            return false;

        DWORD pid = 0;
        GetWindowThreadProcessId(hwnd, &pid);
        if (pid == 0)
            return false;

        std::wstring exe;
        if (!QueryExeBaseLower(pid, exe))
            return false;

        wchar_t rawCls[128]{};
        GetClassNameW(hwnd, rawCls, 128);

        AcquireSRWLockShared(&g_lock);
        const Snapshot* snap = g_snapshot;
        bool matched = false;
        if (snap)
        {
            for (const auto& rule : snap->rules)
            {
                if (rule.exeLower != exe)
                    continue;
                for (const auto& e : rule.entries)
                {
                    if (!MatchEntry(e, hwnd, normalizedCls, rawCls))
                        continue;

                    out.kind = e.kind;
                    if (e.roleForced)
                    {
                        out.role = e.role;
                    }
                    else
                    {
                        const auto style = static_cast<UINT>(
                            GetWindowLongPtrW(hwnd, GWL_STYLE));
                        if (style & WS_CHILD)
                            out.role = WindowRole::Control;
                        else if (GetAncestor(hwnd, GA_ROOT) == hwnd)
                            out.role = WindowRole::Root;
                        else
                            out.role = WindowRole::Popup;
                    }
                    matched = true;
                    break;
                }
                if (matched)
                    break;
            }
        }
        ReleaseSRWLockShared(&g_lock);
        return matched;
    }

    void HandleReloadMessage() noexcept
    {
        InterlockedExchange(&g_reloadPending, 0);
        if (IsShuttingDown())
            return;
        LoadFromDiskImpl();
        if (IsShuttingDown())
            return;
        RescanProcessesWithRules();
    }
}
