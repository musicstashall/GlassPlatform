#include "WndPch.h"

#include "WndCompat.h"
#include "Tracker/PatchOverlay.h"

#include "Tracker/BackdropPolicyRescan.h"
#include "Tracker/WinEventHandler.h"

#include <GlassMessages.h>
#include <GlassPatch.h>
#include <wil.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <string>
#include <thread>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include <bcrypt.h>
#include <winver.h>
#pragma comment(lib, "version.lib")
#pragma comment(lib, "bcrypt.lib")

// ─────────────────────────────────────────────────────────────────────────────
//  PatchOverlay — оверлей классификатора из включённых *.glasspatch
//  (%LOCALAPPDATA%\GlassPlatform\Patches\Enabled\*.glasspatch).
//
//  Область патча: конкретный процесс (exe + архитектура + опционально
//  продукт/версия/SHA-256) или все процессы. Хуки отрисовки хранятся в
//  документе и проверяются валидатором GlassShared; их исполнение относится
//  к hook runtime GlassCore. Здесь применяется классификация.
// ─────────────────────────────────────────────────────────────────────────────
namespace WndCompat::PatchOverlay
{
    namespace
    {
        struct Version
        {
            std::array<DWORD, 4> parts{ 0, 0, 0, 0 };
            bool valid = false;
        };

        struct ProcessInfo
        {
            std::wstring exeLower;
            std::wstring productLower;
            Version version;
            std::wstring sha256Lower;
        };

        struct Entry
        {
            bool allScope = false;
            std::wstring exeLower;
            std::wstring arch;
            std::wstring productLower;
            Version versionMin;
            Version versionMax;
            std::wstring sha256Lower;

            std::wstring clsLower;
            GlassShared::GlassPatchClassMatch classMatch = GlassShared::GlassPatchClassMatch::Exact;
            bool hasParent = false;
            std::wstring parentLower;
            bool hasPopup = false;
            bool popup = false;
            bool hasMask = false;
            UINT mask = 0;

            WindowRole role = WindowRole::Ignored;
            ControlKind kind = ControlKind::Unknown;
            int score = 0;
            std::wstring patchId;
        };

        struct Snapshot
        {
            std::vector<Entry> entries;
            bool needsSha = false;
            bool hasGlobal = false;
        };

        SRWLOCK g_lock = SRWLOCK_INIT;
        const Snapshot* g_snapshot = nullptr; // под g_lock

        SRWLOCK g_cacheLock = SRWLOCK_INIT;
        std::unordered_map<DWORD, ProcessInfo> g_processCache;

        LONG g_reloadPending = 0;
        std::atomic<bool> g_running{ false };
        std::thread g_thread;
        wil::unique_handle g_stopEvent;

        [[nodiscard]] bool EqualsI(std::wstring_view a, std::wstring_view b) noexcept
        {
            return a.size() == b.size() &&
                   (a.empty() || _wcsnicmp(a.data(), b.data(), a.size()) == 0);
        }

        [[nodiscard]] bool EqualsI(std::wstring_view a, const wchar_t* b) noexcept
        {
            const size_t len = wcslen(b);
            return a.size() == len && _wcsnicmp(a.data(), b, len) == 0;
        }

        [[nodiscard]] std::wstring ToLower(std::wstring s)
        {
            for (auto& c : s)
                c = static_cast<wchar_t>(towlower(c));
            return s;
        }

        [[nodiscard]] std::wstring Trim(std::wstring s)
        {
            while (!s.empty() && iswspace(s.front()))
                s.erase(s.begin());
            while (!s.empty() && iswspace(s.back()))
                s.pop_back();
            return s;
        }

        [[nodiscard]] const wchar_t* CurrentArch() noexcept
        {
#if defined(_WIN64)
            return L"x64";
#else
            return L"x86";
#endif
        }

        [[nodiscard]] WindowRole RoleFromName(const std::wstring& name) noexcept
        {
            if (EqualsI(name, L"Root")) return WindowRole::Root;
            if (EqualsI(name, L"Popup")) return WindowRole::Popup;
            if (EqualsI(name, L"Control")) return WindowRole::Control;
            if (EqualsI(name, L"Tray")) return WindowRole::Tray;
            if (EqualsI(name, L"Special")) return WindowRole::Special;
            return WindowRole::Ignored;
        }

        [[nodiscard]] ControlKind KindFromName(const std::wstring& n) noexcept
        {
            struct Row { const wchar_t* name; ControlKind kind; };
            static const Row kRows[] = {
                { L"Unknown", ControlKind::Unknown },
                { L"Button", ControlKind::Button }, { L"Static", ControlKind::Static },
                { L"Edit", ControlKind::Edit }, { L"RichEdit20W", ControlKind::RichEdit20W },
                { L"RichEdit50W", ControlKind::RichEdit50W },
                { L"ListBox", ControlKind::ListBox }, { L"ComboBox", ControlKind::ComboBox },
                { L"ComboBoxEx32", ControlKind::ComboBoxEx32 },
                { L"ListView", ControlKind::ListView }, { L"TreeView", ControlKind::TreeView },
                { L"TabControl", ControlKind::TabControl },
                { L"ProgressBar", ControlKind::ProgressBar },
                { L"StatusBar", ControlKind::StatusBar }, { L"TrackBar", ControlKind::TrackBar },
                { L"UpDown", ControlKind::UpDown }, { L"Header", ControlKind::Header },
                { L"Animate", ControlKind::Animate }, { L"ScrollBar", ControlKind::ScrollBar },
                { L"DateTimePicker", ControlKind::DateTimePicker },
                { L"MonthCal", ControlKind::MonthCal }, { L"ReBar", ControlKind::ReBar },
                { L"CoolBar", ControlKind::CoolBar }, { L"ToolBar", ControlKind::ToolBar },
                { L"DirectUI", ControlKind::DirectUI }, { L"NetUI", ControlKind::NetUI },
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

        [[nodiscard]] Version ParseVersion(const std::wstring& text)
        {
            Version v;
            size_t pos = 0;
            int index = 0;
            while (pos <= text.size() && index < 4)
            {
                const size_t dot = text.find(L'.', pos);
                const std::wstring part =
                    dot == std::wstring::npos ? text.substr(pos) : text.substr(pos, dot - pos);
                if (part.empty())
                    return {};
                wchar_t* end = nullptr;
                const unsigned long value = wcstoul(part.c_str(), &end, 10);
                if (!end || *end != L'\0' || value > 65535)
                    return {};
                v.parts[static_cast<size_t>(index++)] = value;
                if (dot == std::wstring::npos)
                    break;
                pos = dot + 1;
            }
            v.valid = index > 0;
            return v;
        }

        [[nodiscard]] int CompareVersion(const Version& a, const Version& b) noexcept
        {
            for (size_t i = 0; i < a.parts.size(); ++i)
            {
                if (a.parts[i] < b.parts[i])
                    return -1;
                if (a.parts[i] > b.parts[i])
                    return 1;
            }
            return 0;
        }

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

        [[nodiscard]] bool QueryProcessPath(DWORD pid, std::wstring& outPath)
        {
            wil::unique_handle process(
                OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid));
            if (!process)
                return false;
            wchar_t path[MAX_PATH * 4]{};
            DWORD size = static_cast<DWORD>(std::size(path));
            if (!QueryFullProcessImageNameW(process.get(), 0, path, &size))
                return false;
            outPath = path;
            return !outPath.empty();
        }

        [[nodiscard]] bool QueryExeBaseLower(DWORD pid, std::wstring& out)
        {
            std::wstring path;
            if (!QueryProcessPath(pid, path))
                return false;
            out = ExeBaseLower(path.c_str());
            return !out.empty();
        }

        void ReadVersionResource(
            const std::wstring& path, std::wstring& productOut, Version& versionOut)
        {
            DWORD dummy = 0;
            const DWORD size = GetFileVersionInfoSizeW(path.c_str(), &dummy);
            if (size == 0)
                return;
            std::vector<BYTE> data(size);
            if (!GetFileVersionInfoW(path.c_str(), 0, size, data.data()))
                return;

            VS_FIXEDFILEINFO* ffi = nullptr;
            UINT ffiLen = 0;
            if (VerQueryValueW(data.data(), L"\\", reinterpret_cast<void**>(&ffi), &ffiLen) &&
                ffi && ffiLen >= sizeof(VS_FIXEDFILEINFO))
            {
                versionOut.parts = {
                    HIWORD(ffi->dwFileVersionMS), LOWORD(ffi->dwFileVersionMS),
                    HIWORD(ffi->dwFileVersionLS), LOWORD(ffi->dwFileVersionLS),
                };
                versionOut.valid = true;
            }

            struct LangCp { WORD language; WORD codePage; };
            LangCp* translations = nullptr;
            UINT translationsLen = 0;
            if (!VerQueryValueW(
                    data.data(), L"\\VarFileInfo\\Translation",
                    reinterpret_cast<void**>(&translations), &translationsLen) ||
                !translations || translationsLen < sizeof(LangCp))
            {
                return;
            }

            const LangCp lang = translations[0];
            wchar_t query[128]{};
            swprintf_s(query, L"\\StringFileInfo\\%04x%04x\\ProductName",
                       lang.language, lang.codePage);
            wchar_t* product = nullptr;
            UINT productLen = 0;
            if (VerQueryValueW(
                    data.data(), query, reinterpret_cast<void**>(&product), &productLen) &&
                product && productLen > 0)
            {
                productOut = ToLower(Trim(std::wstring(product)));
            }
        }

        [[nodiscard]] std::wstring ComputeFileSha256(const std::wstring& path)
        {
            BCRYPT_ALG_HANDLE alg = nullptr;
            BCRYPT_HASH_HANDLE hash = nullptr;
            std::wstring result;
            wil::unique_handle file(CreateFileW(
                path.c_str(), GENERIC_READ,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                nullptr, OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN, nullptr));
            if (!file)
                return result;

            if (BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0)
                return result;

            DWORD objectLen = 0;
            DWORD hashLen = 0;
            DWORD cb = 0;
            bool ok =
                BCryptGetProperty(alg, BCRYPT_OBJECT_LENGTH,
                                  reinterpret_cast<PUCHAR>(&objectLen), sizeof(objectLen), &cb, 0) >= 0 &&
                BCryptGetProperty(alg, BCRYPT_HASH_LENGTH,
                                  reinterpret_cast<PUCHAR>(&hashLen), sizeof(hashLen), &cb, 0) >= 0 &&
                objectLen > 0 && hashLen == 32;
            std::vector<BYTE> object(objectLen);
            if (ok)
                ok = BCryptCreateHash(alg, &hash, object.data(), objectLen, nullptr, 0, 0) >= 0;

            std::vector<BYTE> buffer(64 * 1024);
            while (ok)
            {
                DWORD read = 0;
                if (!ReadFile(file.get(), buffer.data(), static_cast<DWORD>(buffer.size()),
                              &read, nullptr))
                {
                    ok = false;
                    break;
                }
                if (read == 0)
                    break;
                ok = BCryptHashData(hash, buffer.data(), read, 0) >= 0;
            }

            std::array<BYTE, 32> digest{};
            if (ok)
                ok = BCryptFinishHash(hash, digest.data(), static_cast<ULONG>(digest.size()), 0) >= 0;

            if (hash)
                BCryptDestroyHash(hash);
            if (alg)
                BCryptCloseAlgorithmProvider(alg, 0);

            if (ok)
            {
                static constexpr wchar_t kHex[] = L"0123456789abcdef";
                result.reserve(64);
                for (const BYTE b : digest)
                {
                    result.push_back(kHex[b >> 4]);
                    result.push_back(kHex[b & 0x0F]);
                }
            }
            return result;
        }

        [[nodiscard]] ProcessInfo GetProcessInfo(DWORD pid, bool needSha)
        {
            AcquireSRWLockShared(&g_cacheLock);
            auto it = g_processCache.find(pid);
            if (it != g_processCache.end() &&
                (!needSha || !it->second.sha256Lower.empty()))
            {
                const ProcessInfo copy = it->second;
                ReleaseSRWLockShared(&g_cacheLock);
                return copy;
            }
            ReleaseSRWLockShared(&g_cacheLock);

            ProcessInfo info;
            std::wstring path;
            if (QueryProcessPath(pid, path))
            {
                info.exeLower = ExeBaseLower(path.c_str());
                ReadVersionResource(path, info.productLower, info.version);
                if (needSha)
                    info.sha256Lower = ComputeFileSha256(path);
            }

            AcquireSRWLockExclusive(&g_cacheLock);
            if (g_processCache.size() > 2048)
                g_processCache.clear();
            auto& slot = g_processCache[pid];
            if (slot.exeLower.empty())
                slot = info;
            else if (needSha && slot.sha256Lower.empty())
                slot.sha256Lower = info.sha256Lower;
            const ProcessInfo copy = slot;
            ReleaseSRWLockExclusive(&g_cacheLock);
            return copy;
        }

        void PublishSnapshot(std::unique_ptr<Snapshot> next) noexcept
        {
            const Snapshot* raw = next.release();
            AcquireSRWLockExclusive(&g_lock);
            const Snapshot* old = g_snapshot;
            g_snapshot = raw;
            ReleaseSRWLockExclusive(&g_lock);
            delete old;

            AcquireSRWLockExclusive(&g_cacheLock);
            g_processCache.clear();
            ReleaseSRWLockExclusive(&g_cacheLock);
        }

        [[nodiscard]] bool MatchClass(
            const Entry& e, const std::wstring& normalizedCls, const std::wstring& rawCls) noexcept
        {
            auto matches = [&](const std::wstring& value) noexcept
            {
                if (e.classMatch == GlassShared::GlassPatchClassMatch::Exact)
                    return EqualsI(e.clsLower, value);
                if (value.size() < e.clsLower.size())
                    return false;
                return _wcsnicmp(e.clsLower.c_str(), value.c_str(), e.clsLower.size()) == 0;
            };
            return matches(normalizedCls) || matches(rawCls);
        }

        [[nodiscard]] bool ProcessMatches(
            const Entry& e, const ProcessInfo& info, const std::wstring& arch)
        {
            if (e.allScope)
                return true;
            if (!EqualsI(e.exeLower, info.exeLower))
                return false;
            if (!e.arch.empty() && !EqualsI(e.arch, L"any") && !EqualsI(e.arch, arch))
                return false;
            if (!e.productLower.empty() && !EqualsI(e.productLower, info.productLower))
                return false;
            if (e.versionMin.valid)
            {
                if (!info.version.valid || CompareVersion(info.version, e.versionMin) < 0)
                    return false;
            }
            if (e.versionMax.valid)
            {
                if (!info.version.valid || CompareVersion(info.version, e.versionMax) > 0)
                    return false;
            }
            if (!e.sha256Lower.empty() && !EqualsI(e.sha256Lower, info.sha256Lower))
                return false;
            return true;
        }

        [[nodiscard]] bool MatchEntry(
            const Entry& e, HWND hwnd, const std::wstring& normalizedCls,
            const std::wstring& rawCls)
        {
            if (!MatchClass(e, normalizedCls, rawCls))
                return false;

            if (e.hasParent)
            {
                HWND parent = GetParent(hwnd);
                if (!parent)
                    return false;
                wchar_t parentCls[128]{};
                if (!GetClassNameW(parent, parentCls, 128))
                    return false;
                if (!EqualsI(e.parentLower, ToLower(parentCls)))
                    return false;
            }
            if (e.hasPopup)
            {
                const auto style = static_cast<UINT>(GetWindowLongPtrW(hwnd, GWL_STYLE));
                const bool isPopup = (style & WS_CHILD) == 0 &&
                                     GetAncestor(hwnd, GA_ROOT) != hwnd;
                if (isPopup != e.popup)
                    return false;
            }
            if (e.hasMask)
            {
                const auto style = static_cast<UINT>(GetWindowLongPtrW(hwnd, GWL_STYLE));
                if ((style & e.mask) != e.mask)
                    return false;
            }
            return true;
        }

        void LoadOneFile(const std::wstring& path, Snapshot& snapshot)
        {
            GlassShared::GlassPatchDocument doc;
            std::wstring error;
            if (!GlassShared::LoadGlassPatchFile(path.c_str(), doc, &error))
            {
                DebugLog(L"[WndCompat][Patch] skip %s: %s", path.c_str(), error.c_str());
                return;
            }

            const bool allScope = doc.scope == GlassShared::GlassPatchScope::All;
            const std::wstring exeLower = allScope ? L"" : ToLower(doc.process.exe);

            for (const auto& rule : doc.rules)
            {
                Entry e;
                e.allScope = allScope;
                e.exeLower = exeLower;
                e.arch = ToLower(doc.process.arch == L"any" ? L"" : doc.process.arch);
                e.productLower = ToLower(doc.process.product);
                e.sha256Lower = ToLower(doc.process.sha256);
                e.versionMin = ParseVersion(doc.process.versionMin);
                e.versionMax = ParseVersion(doc.process.versionMax);

                e.clsLower = ToLower(rule.match.cls);
                e.classMatch = rule.match.classMatch;
                e.hasParent = !rule.match.parentClass.empty();
                e.parentLower = ToLower(rule.match.parentClass);
                e.hasPopup = rule.match.hasPopup;
                e.popup = rule.match.popup;
                e.hasMask = rule.match.hasStyleMask;
                e.mask = rule.match.styleMask;
                e.role = RoleFromName(rule.classify.role);
                e.kind = KindFromName(rule.classify.kind);
                e.patchId = doc.id;

                e.score = allScope ? 0 : 1000;
                e.score += e.classMatch == GlassShared::GlassPatchClassMatch::Exact ? 100 : 40;
                if (e.hasParent) e.score += 10;
                if (e.hasPopup) e.score += 10;
                if (e.hasMask) e.score += 5;
                if (!e.arch.empty()) e.score += 2;
                if (!e.productLower.empty()) e.score += 2;
                if (e.versionMin.valid || e.versionMax.valid) e.score += 2;
                if (!e.sha256Lower.empty()) e.score += 4;
                if (!e.versionMin.valid) e.versionMin = {};
                if (!e.versionMax.valid) e.versionMax = {};
                if (!allScope && !e.sha256Lower.empty())
                    snapshot.needsSha = true;
                if (allScope)
                    snapshot.hasGlobal = true;

                snapshot.entries.push_back(std::move(e));
            }

            DebugLog(
                L"[WndCompat][Patch] loaded id=%s scope=%s rules=%u hooks(classify only)",
                doc.id.c_str(),
                allScope ? L"all" : doc.process.exe.c_str(),
                static_cast<unsigned>(doc.rules.size()));
        }

        void LoadFromDiskImpl() noexcept
        {
            auto snapshot = std::make_unique<Snapshot>();
            const std::wstring dir = GlassShared::GlassPatchEnabledDirectory();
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
                L"[WndCompat][Patch] loaded %u entry(ies) from %s",
                static_cast<unsigned>(snapshot->entries.size()), dir.c_str());
            PublishSnapshot(std::move(snapshot));
        }

        void WatcherProc() noexcept
        {
            const std::wstring dir = GlassShared::GlassPatchEnabledDirectory();
            if (dir.empty())
                return;

            wil::unique_handle dirHandle(CreateFileW(
                dir.c_str(), FILE_LIST_DIRECTORY,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                nullptr, OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OVERLAPPED, nullptr));
            if (!dirHandle)
                return;

            wil::unique_handle completionEvent(CreateEventW(nullptr, TRUE, FALSE, nullptr));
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
                    break;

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
                    if (nameChars >= 11)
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

        struct RescanContext
        {
            std::vector<DWORD> pids;
            std::unordered_set<DWORD> seen;
        };

        void RescanProcessesWithRules() noexcept
        {
            RescanContext ctx;
            EnumWindows(
                [](HWND hWnd, LPARAM lParam) -> BOOL {
                    auto* out = reinterpret_cast<RescanContext*>(lParam);
                    DWORD pid = 0;
                    GetWindowThreadProcessId(hWnd, &pid);
                    if (pid == 0 || out->seen.contains(pid))
                        return TRUE;

                    std::wstring exe;
                    if (!QueryExeBaseLower(pid, exe))
                        return TRUE;

                    bool match = false;
                    AcquireSRWLockShared(&g_lock);
                    if (g_snapshot)
                    {
                        for (const auto& e : g_snapshot->entries)
                        {
                            if (e.allScope || EqualsI(e.exeLower, exe))
                            {
                                match = true;
                                break;
                            }
                        }
                    }
                    ReleaseSRWLockShared(&g_lock);
                    if (!match)
                        return TRUE;

                    out->seen.insert(pid);
                    out->pids.push_back(pid);
                    return TRUE;
                },
                reinterpret_cast<LPARAM>(&ctx));

            for (const DWORD pid : ctx.pids)
            {
                BackdropPolicyRescan::WindowScanContext scan;
                scan.pid = pid;
                scan.scanTid = GetCurrentThreadId();
                scan.mode = WinEventHook_GetMode();
                scan.phase = L"patch-reload";
                BackdropPolicyRescan::RunProcessWindowScan(scan);
                DebugLog(
                    L"[WndCompat][Patch] rescan pid=%u top=%u/%u child=%u/%u",
                    pid, scan.stats.topDirect, scan.stats.topPosted,
                    scan.stats.childDirect, scan.stats.childPosted);
            }
        }
    }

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
            PublishSnapshot(nullptr);
            return;
        }
        if (g_stopEvent)
            SetEvent(g_stopEvent.get());
        if (g_thread.joinable())
            g_thread.join();
        g_stopEvent.reset();
        AcquireSRWLockExclusive(&g_cacheLock);
        g_processCache.clear();
        ReleaseSRWLockExclusive(&g_cacheLock);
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

        wchar_t rawClsBuf[256]{};
        if (!GetClassNameW(hwnd, rawClsBuf, 256))
            return false;
        const std::wstring rawCls = ToLower(rawClsBuf);
        const std::wstring normCls = ToLower(normalizedCls);

        AcquireSRWLockShared(&g_lock);
        const Snapshot* snap = g_snapshot;
        if (!snap || snap->entries.empty())
        {
            ReleaseSRWLockShared(&g_lock);
            return false;
        }

        const ProcessInfo info = GetProcessInfo(pid, snap->needsSha);
        const std::wstring arch = CurrentArch();

        int bestScore = -1;
        bool matched = false;
        bool ambiguous = false;
        WindowRole bestRole = WindowRole::Ignored;
        ControlKind bestKind = ControlKind::Unknown;

        for (const auto& e : snap->entries)
        {
            if (!ProcessMatches(e, info, arch))
                continue;
            if (!MatchEntry(e, hwnd, normCls, rawCls))
                continue;

            if (e.score > bestScore)
            {
                bestScore = e.score;
                bestRole = e.role;
                bestKind = e.kind;
                matched = true;
                ambiguous = false;
            }
            else if (e.score == bestScore &&
                     (e.role != bestRole || e.kind != bestKind))
            {
                ambiguous = true;
            }
        }
        ReleaseSRWLockShared(&g_lock);

        if (!matched || ambiguous)
            return false;

        out.role = bestRole;
        out.kind = bestKind;
        return true;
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
