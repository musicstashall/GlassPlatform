#include "WndPch.h"

#include "GlassPatchRegistry.h"

#include <GlassPatch.h>
#include <GlassMessages.h>
#include <GlassProcessState.h>
#include <GlassPatchSession.h>
#include <DefaultProcessLists.h>
#include <ProcessBlockList.h>
#include "BackdropPolicyRescan.h"
#include "WindowClassUtils.h"
#include "WinEventHandler.h"
#include "ControlReattach.h"
#include <GlassControlKind.h>
#include "WndCompat.h"

#include <algorithm>
#include <array>
#include <atomic>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include <bcrypt.h>
#include <winver.h>
#pragma comment(lib, "version.lib")
#pragma comment(lib, "bcrypt.lib")
#pragma comment(lib, "advapi32.lib")

namespace WndCompat::GlassPatchRegistry
{
    namespace
    {

        struct Version
        {
            std::array<DWORD, 4> p{ 0, 0, 0, 0 };
            bool valid = false;
        };

        struct ProcessInfo
        {
            std::wstring exeLower;
            std::wstring productLower;
            Version version;
            std::wstring sha256Lower;
            bool shaAttempted = false;
        };

        struct Entry
        {
            bool global = false;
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
            bool temp = false; // файл Enabled\<arch>\temp.<id>.glasspatch (предпросмотр студии)
            std::wstring patchId;
        };

        struct Snapshot
        {
            std::vector<Entry> entries;
            bool needsSha = false;
            bool hasGlobal = false;
        };

        std::mutex g_snapshotMutex;
        std::shared_ptr<const Snapshot> g_snapshot;

        // Предпросмотр студии по HWND (PatchSession): высший приоритет классификации.
        std::mutex g_previewMutex;
        std::shared_ptr<const Snapshot> g_previewSnapshot;
        HWND g_previewHwnd = nullptr;
        std::string g_previewJsonUtf8;
        HANDLE g_sessionMapping = nullptr;
        GlassShared::GlassPatchSession* g_sessionView = nullptr;
        ULONGLONG g_sessionOpenedTick = 0;
        bool g_sessionTimerRunning = false;

        std::mutex g_infoMutex;
        std::unordered_map<DWORD, ProcessInfo> g_info;

        std::mutex g_watcherMutex;
        std::thread g_watcher;
        HANDLE g_stopEvent = nullptr;
        std::atomic<bool> g_running{ false };
        std::atomic<bool> g_reloadQueued{ false };

        bool Ci(std::wstring_view a, std::wstring_view b) noexcept
        {
            return a.size() == b.size() &&
                   (a.empty() || _wcsnicmp(a.data(), b.data(), a.size()) == 0);
        }

        bool Ci(std::wstring_view a, const wchar_t* b) noexcept
        {
            const size_t n = wcslen(b);
            return a.size() == n && _wcsnicmp(a.data(), b, n) == 0;
        }

        std::wstring Lower(std::wstring s)
        {
            for (auto& c : s)
                c = static_cast<wchar_t>(towlower(c));
            return s;
        }

        std::wstring Trim(std::wstring s)
        {
            while (!s.empty() && iswspace(s.front()))
                s.erase(s.begin());
            while (!s.empty() && iswspace(s.back()))
                s.pop_back();
            return s;
        }

        const wchar_t* ThisArch() noexcept
        {
#if defined(_WIN64)
            return L"x64";
#else
            return L"x86";
#endif
        }

        Version ParseVersion(const std::wstring& text)
        {
            Version out;
            size_t start = 0;
            for (size_t i = 0; i < 4 && start <= text.size(); ++i)
            {
                const size_t dot = text.find(L'.', start);
                const std::wstring part =
                    dot == std::wstring::npos ? text.substr(start) : text.substr(start, dot - start);
                if (part.empty())
                    return {};
                wchar_t* end = nullptr;
                const unsigned long value = wcstoul(part.c_str(), &end, 10);
                if (!end || *end != L'\0' || value > 65535)
                    return {};
                out.p[i] = value;
                out.valid = true;
                if (dot == std::wstring::npos)
                    break;
                start = dot + 1;
            }
            return out;
        }

        int CompareVersion(const Version& a, const Version& b) noexcept
        {
            for (size_t i = 0; i < a.p.size(); ++i)
            {
                if (a.p[i] != b.p[i])
                    return a.p[i] < b.p[i] ? -1 : 1;
            }
            return 0;
        }

        WindowRole ToRole(const std::wstring& name) noexcept
        {
            if (Ci(name, L"Root")) return WindowRole::Root;
            if (Ci(name, L"Popup")) return WindowRole::Popup;
            if (Ci(name, L"Control")) return WindowRole::Control;
            if (Ci(name, L"Tray")) return WindowRole::Tray;
            if (Ci(name, L"Special")) return WindowRole::Special;
            return WindowRole::Ignored;
        }

        ControlKind ToKind(const std::wstring& name) noexcept
        {
            if (Ci(name, L"Unknown")) return ControlKind::Unknown;
            if (Ci(name, L"Button")) return ControlKind::Button;
            if (Ci(name, L"Static")) return ControlKind::Static;
            if (Ci(name, L"Edit")) return ControlKind::Edit;
            if (Ci(name, L"RichEdit20W")) return ControlKind::RichEdit20W;
            if (Ci(name, L"RichEdit50W")) return ControlKind::RichEdit50W;
            if (Ci(name, L"ListBox")) return ControlKind::ListBox;
            if (Ci(name, L"ComboBox")) return ControlKind::ComboBox;
            if (Ci(name, L"ComboBoxEx32")) return ControlKind::ComboBoxEx32;
            if (Ci(name, L"ListView")) return ControlKind::ListView;
            if (Ci(name, L"TreeView")) return ControlKind::TreeView;
            if (Ci(name, L"TabControl")) return ControlKind::TabControl;
            if (Ci(name, L"ProgressBar")) return ControlKind::ProgressBar;
            if (Ci(name, L"StatusBar")) return ControlKind::StatusBar;
            if (Ci(name, L"TrackBar")) return ControlKind::TrackBar;
            if (Ci(name, L"UpDown")) return ControlKind::UpDown;
            if (Ci(name, L"Header")) return ControlKind::Header;
            if (Ci(name, L"Animate")) return ControlKind::Animate;
            if (Ci(name, L"ScrollBar")) return ControlKind::ScrollBar;
            if (Ci(name, L"DateTimePicker")) return ControlKind::DateTimePicker;
            if (Ci(name, L"MonthCal")) return ControlKind::MonthCal;
            if (Ci(name, L"ReBar")) return ControlKind::ReBar;
            if (Ci(name, L"CoolBar")) return ControlKind::CoolBar;
            if (Ci(name, L"ToolBar")) return ControlKind::ToolBar;
            if (Ci(name, L"DirectUI")) return ControlKind::DirectUI;
            if (Ci(name, L"NetUI")) return ControlKind::NetUI;
            if (Ci(name, L"NetUiToolWindow")) return ControlKind::NetUiToolWindow;
            if (Ci(name, L"AMCCustomTab")) return ControlKind::AMCCustomTab;
            if (Ci(name, L"DelphiContainer")) return ControlKind::DelphiContainer;
            if (Ci(name, L"GenericContainer")) return ControlKind::GenericContainer;
            if (Ci(name, L"WinForms_Button")) return ControlKind::WinForms_Button;
            if (Ci(name, L"WinForms_Static")) return ControlKind::WinForms_Static;
            if (Ci(name, L"WinForms_Edit")) return ControlKind::WinForms_Edit;
            if (Ci(name, L"WinForms_RichEdit20W")) return ControlKind::WinForms_RichEdit20W;
            if (Ci(name, L"WinForms_RichEdit50W")) return ControlKind::WinForms_RichEdit50W;
            if (Ci(name, L"WinForms_ListBox")) return ControlKind::WinForms_ListBox;
            if (Ci(name, L"WinForms_ListView")) return ControlKind::WinForms_ListView;
            if (Ci(name, L"WinForms_TabControl")) return ControlKind::WinForms_TabControl;
            if (Ci(name, L"WinForms_DateTimePicker")) return ControlKind::WinForms_DateTimePicker;
            if (Ci(name, L"WinForms_ComboBox")) return ControlKind::WinForms_ComboBox;
            if (Ci(name, L"WinForms_Window")) return ControlKind::WinForms_Window;
            if (Ci(name, L"Atl_Edit")) return ControlKind::Atl_Edit;
            if (Ci(name, L"Atl_ToolBar")) return ControlKind::Atl_ToolBar;
            if (Ci(name, L"Atl_ListBox")) return ControlKind::Atl_ListBox;
            if (Ci(name, L"Wtl_SearchBand")) return ControlKind::Wtl_SearchBand;
            if (Ci(name, L"WinUiDesktopBridge")) return ControlKind::WinUiDesktopBridge;
            if (Ci(name, L"WinUiContentBridge")) return ControlKind::WinUiContentBridge;
            if (Ci(name, L"WinUiPopupBridge")) return ControlKind::WinUiPopupBridge;
            if (Ci(name, L"ListviewPopup")) return ControlKind::ListviewPopup;
            if (Ci(name, L"ViewControl")) return ControlKind::ViewControl;
            if (Ci(name, L"ComboLBox")) return ControlKind::ComboLBox;
            if (Ci(name, L"InternetExplorer_Server")) return ControlKind::InternetExplorer_Server;
            if (Ci(name, L"ShellTray")) return ControlKind::ShellTray;
            if (Ci(name, L"ShellNotificationCore")) return ControlKind::ShellNotificationCore;
            if (Ci(name, L"ShellStartMenuCore")) return ControlKind::ShellStartMenuCore;
            if (Ci(name, L"NativeTopLevelRoot")) return ControlKind::NativeTopLevelRoot;
            if (Ci(name, L"FileExplorerShellRoot")) return ControlKind::FileExplorerShellRoot;
            if (Ci(name, L"FileExplorerIslandContainer")) return ControlKind::FileExplorerIslandContainer;
            if (Ci(name, L"PopupMenu")) return ControlKind::PopupMenu;
            if (Ci(name, L"PopupTooltip")) return ControlKind::PopupTooltip;
            if (Ci(name, L"PopupGeneric")) return ControlKind::PopupGeneric;
            return ControlKind::Unknown;
        }

        bool ProcessPath(DWORD pid, std::wstring& path)
        {
            HANDLE process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
            if (!process)
                return false;
            wchar_t buffer[32768]{};
            DWORD size = static_cast<DWORD>(std::size(buffer));
            const BOOL ok = QueryFullProcessImageNameW(process, 0, buffer, &size);
            CloseHandle(process);
            if (!ok)
                return false;
            path.assign(buffer, size);
            return !path.empty();
        }

        std::wstring BaseLower(const std::wstring& path)
        {
            const size_t slash = path.find_last_of(L"\\/");
            return Lower(slash == std::wstring::npos ? path : path.substr(slash + 1));
        }

        bool ExeBaseLower(DWORD pid, std::wstring& out)
        {
            std::wstring path;
            if (!ProcessPath(pid, path))
                return false;
            out = BaseLower(path);
            return !out.empty();
        }

        // Значение реестра существует (любой тип): BlockList/AttachList — REG_DWORD,
        // но для флага «в списке» достаточно самого факта наличия значения.
        bool RegistryValueExists(const wchar_t* subkey, const std::wstring& valueName) noexcept
        {
            DWORD type = 0;
            BYTE buffer[64]{};
            DWORD bytes = sizeof(buffer);
            return RegGetValueW(HKEY_CURRENT_USER, subkey, valueName.c_str(), RRF_RT_ANY,
                                &type, buffer, &bytes) == ERROR_SUCCESS;
        }

        // Текущий процесс повышен (свой токен): для строки «почему не действует» студии.
        bool IsCurrentProcessElevated() noexcept
        {
            HANDLE token = nullptr;
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token))
                return false;
            TOKEN_ELEVATION elevation{};
            DWORD bytes = 0;
            const bool ok = GetTokenInformation(token, TokenElevation, &elevation,
                                                sizeof(elevation), &bytes) != FALSE;
            CloseHandle(token);
            return ok && elevation.TokenIsElevated != 0;
        }

        void CopyToFixed(wchar_t* dst, size_t dstCount, const std::wstring& src) noexcept
        {
            if (!dst || dstCount == 0)
                return;
            const size_t copy = (std::min)(src.size(), dstCount - 1);
            for (size_t i = 0; i < copy; ++i)
                dst[i] = src[i];
            dst[copy] = L'\0';
        }

        void ReadVersion(const std::wstring& path, ProcessInfo& info)
        {
            DWORD dummy = 0;
            const DWORD size = GetFileVersionInfoSizeW(path.c_str(), &dummy);
            if (!size)
                return;
            std::vector<BYTE> data(size);
            if (!GetFileVersionInfoW(path.c_str(), 0, size, data.data()))
                return;

            VS_FIXEDFILEINFO* ffi = nullptr;
            UINT ffiSize = 0;
            if (VerQueryValueW(data.data(), L"\\", reinterpret_cast<void**>(&ffi), &ffiSize) &&
                ffi && ffiSize >= sizeof(VS_FIXEDFILEINFO))
            {
                info.version.p = {
                    HIWORD(ffi->dwFileVersionMS), LOWORD(ffi->dwFileVersionMS),
                    HIWORD(ffi->dwFileVersionLS), LOWORD(ffi->dwFileVersionLS),
                };
                info.version.valid = true;
            }

            struct Translation { WORD language; WORD codePage; };
            Translation* tr = nullptr;
            UINT trSize = 0;
            if (!VerQueryValueW(data.data(), L"\\VarFileInfo\\Translation",
                                reinterpret_cast<void**>(&tr), &trSize) ||
                !tr || trSize < sizeof(Translation))
            {
                return;
            }
            wchar_t query[128]{};
            swprintf_s(query, L"\\StringFileInfo\\%04x%04x\\ProductName",
                       tr[0].language, tr[0].codePage);
            wchar_t* product = nullptr;
            UINT productSize = 0;
            if (VerQueryValueW(data.data(), query, reinterpret_cast<void**>(&product), &productSize) &&
                product && productSize > 0)
            {
                info.productLower = Lower(Trim(std::wstring(product)));
            }
        }

        std::wstring FileSha256(const std::wstring& path)
        {
            HANDLE file = CreateFileW(path.c_str(), GENERIC_READ,
                                      FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                      nullptr, OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN, nullptr);
            if (file == INVALID_HANDLE_VALUE)
                return {};
            BCRYPT_ALG_HANDLE alg = nullptr;
            BCRYPT_HASH_HANDLE hash = nullptr;
            std::wstring result;
            DWORD objectLen = 0;
            DWORD hashLen = 0;
            DWORD cb = 0;
            const bool opened = BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) >= 0;
            bool ok = opened &&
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
                if (!ReadFile(file, buffer.data(), static_cast<DWORD>(buffer.size()), &read, nullptr) || read == 0)
                    break;
                ok = BCryptHashData(hash, buffer.data(), read, 0) >= 0;
            }
            BYTE digest[32]{};
            if (ok)
                ok = BCryptFinishHash(hash, digest, sizeof(digest), 0) >= 0;
            if (hash)
                BCryptDestroyHash(hash);
            if (alg)
                BCryptCloseAlgorithmProvider(alg, 0);
            CloseHandle(file);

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

        // ── PatchSession (этап 2) ──────────────────────────────────────────────
        void BuildPreviewSnapshot(const GlassShared::GlassPatchDocument& doc,
                                  std::shared_ptr<const Snapshot>& out);
        void EnsureSessionTimer();
        void CloseSessionView();

        // Таймер heartbeat PatchSession работает только при открытой сессии:
        // стартует при первом открытии вида (или при оживлении командой
        // студии), останавливается при закрытии сессии. Представление НЕ
        // отменяем: горячий путь классификации может держать указатель.
        // Жива ли сессия студии прямо сейчас: вид открыт и heartbeat свежий.
        // Используется guard'ом temp-правил файлового снапшота.
        bool SessionAlive()
        {
            const auto* session = g_sessionView;
            if (!session)
                return false;
            const ULONGLONG heartbeat = session->heartbeatTick64;
            const ULONGLONG lastSeen = heartbeat != 0 ? heartbeat : g_sessionOpenedTick;
            if (lastSeen == 0)
                return false;
            const ULONGLONG now = GetTickCount64();
            return now >= lastSeen &&
                   now - lastSeen <= GlassShared::kGlassPatchSessionHeartbeatTimeoutMs;
        }

        void EnsureSessionTimer()
        {
            if (g_sessionTimerRunning)
                return;
            if (HWND control = WndCompat::GetControlWindow())
            {
                SetTimer(control, kGlassPatchSessionTimerId, 500, nullptr);
                g_sessionTimerRunning = true;
            }
        }

        void CloseSessionView()
        {
            g_sessionOpenedTick = 0;
            if (!g_sessionTimerRunning)
                return;
            if (HWND control = WndCompat::GetControlWindow())
                KillTimer(control, kGlassPatchSessionTimerId);
            g_sessionTimerRunning = false;
        }

        bool OpenSessionView()
        {
            if (g_sessionView)
                return g_sessionView->version == GlassShared::kGlassPatchSessionVersion;
            wchar_t name[96]{};
            wsprintfW(name, L"%s%u", GlassShared::kGlassPatchSessionSectionPrefix, GetCurrentProcessId());
            HANDLE mapping = OpenFileMappingW(FILE_MAP_ALL_ACCESS, FALSE, name);
            if (!mapping)
                return false;
            auto* view = static_cast<GlassShared::GlassPatchSession*>(
                MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(GlassShared::GlassPatchSession)));
            if (!view)
            {
                CloseHandle(mapping);
                return false;
            }
            g_sessionMapping = mapping;
            g_sessionView = view;
            g_sessionOpenedTick = GetTickCount64();
            EnsureSessionTimer();
            return view->version == GlassShared::kGlassPatchSessionVersion;
        }

        void SessionSetStatus(DWORD status, DWORD errorCode, const wchar_t* text)
        {
            auto* view = g_sessionView;
            if (!view)
                return;
            view->errorCode = errorCode;
            if (text && *text)
                CopyToFixed(view->errorText, _countof(view->errorText), std::wstring(text));
            view->status = status;
        }

        bool ApplyPaintRuntime(HWND hwnd);
        void ReleasePaintRuntime(HWND hwnd);

        bool ApplyPreviewFromSession(GlassShared::GlassPatchSession* session)
        {
            const DWORD bytes = session->patchJsonBytes;
            if (bytes == 0 || bytes > GlassShared::kGlassPatchSessionJsonBufferBytes)
                return false;
            const std::string json(session->patchJsonUtf8, session->patchJsonUtf8 + bytes);
            GlassShared::GlassPatchDocument doc;
            std::wstring error;
            if (!GlassShared::ParseGlassPatchJson(json, doc, &error))
                return false;
            const HWND hwnd = reinterpret_cast<HWND>(static_cast<UINT_PTR>(session->targetHwnd));
            if (!hwnd || !IsWindow(hwnd))
                return false;

            std::shared_ptr<const Snapshot> preview;
            BuildPreviewSnapshot(doc, preview);
            {
                std::lock_guard lock(g_previewMutex);
                g_previewSnapshot = preview;
                g_previewHwnd = hwnd;
                g_previewJsonUtf8 = json;
            }
            // Поток-владелец окна: откат по записи + CREATE с preview-классификацией.
            // Без GetMsg-хука на потоке окна сообщение уйдёт в WndProc приложения.
            // Paint-runtime применяется ПОЗЖЕ, в ReportPreviewOutcome на потоке-
            // владельце: detach внутри ForceReattach иначе сотрёт только что
            // зарегистрированные активные хуки.
            EnsureGetMsgHookForHwnd(hwnd);
            if (!PostMessageW(hwnd, WM_GLASS_FORCE_REATTACH, 0, 0))
            {
                std::lock_guard lock(g_previewMutex);
                g_previewSnapshot.reset();
                g_previewHwnd = nullptr;
                g_previewJsonUtf8.clear();
                return false;
            }
            return true; // финал — терминальный статус из ReportPreviewOutcome
        }

        // GlassCore PaintTrace: новый экспорт через GetProcAddress (этап 2).
        // StartTrace возможен только при открытой студией секции своего процесса.
        bool EnablePaintTrace()
        {
            HMODULE hCore = GetModuleHandleW(L"GlassCore.dll");
            if (!hCore)
                return false;
            using PfnEnsure = BOOL(WINAPI*)();
            auto pfn = reinterpret_cast<PfnEnsure>(GetProcAddress(hCore, "GlassPaintTraceEnsureSession"));
            if (!pfn)
                return false;
            __try
            {
                return pfn() != FALSE;
            }
            __except (EXCEPTION_EXECUTE_HANDLER)
            {
                return false;
            }
        }

        // Снятие PaintTrace (хуки, дренаж активных вызовов, закрытие вида
        // секции — внутри GlassCore): StopTrace и закрытие сессии по таймауту.
        void DetachPaintTrace()
        {
            HMODULE hCore = GetModuleHandleW(L"GlassCore.dll");
            if (!hCore)
                return;
            using PfnDetach = void(WINAPI*)();
            auto pfn = reinterpret_cast<PfnDetach>(GetProcAddress(hCore, "GlassPaintTraceDetachAll"));
            if (!pfn)
                return;
            __try
            {
                pfn();
            }
            __except (EXCEPTION_EXECUTE_HANDLER)
            {
            }
        }

        // GlassCore PatchPaintRuntime (этап 4): экспорт через GetProcAddress.
        // Непустые hooks патча = рантайм поверх назначенного kind.
        bool ApplyPaintRuntime(HWND hwnd)
        {
            HMODULE hCore = GetModuleHandleW(L"GlassCore.dll");
            if (!hCore)
                return false;
            using PfnApply = BOOL(WINAPI*)(HWND);
            auto pfn = reinterpret_cast<PfnApply>(GetProcAddress(hCore, "GlassPatchPaintRuntimeApplyForHwnd"));
            if (!pfn)
                return false;
            __try
            {
                return pfn(hwnd) != FALSE;
            }
            __except (EXCEPTION_EXECUTE_HANDLER)
            {
                return false;
            }
        }

        void ReleasePaintRuntime(HWND hwnd)
        {
            HMODULE hCore = GetModuleHandleW(L"GlassCore.dll");
            if (!hCore)
                return;
            using PfnRelease = void(WINAPI*)(HWND);
            auto pfn = reinterpret_cast<PfnRelease>(GetProcAddress(hCore, "GlassPatchPaintRuntimeReleaseForHwnd"));
            if (!pfn)
                return;
            __try
            {
                pfn(hwnd);
            }
            __except (EXCEPTION_EXECUTE_HANDLER)
            {
            }
        }

        // Откат предпросмотра. Возвращает: 0 — активного превью не было,
        // 1 — откат уйдёт на поток-владелец (финал — ReportPreviewOutcome),
        // 2 — превью было, но PostMessage не прошёл (сообщение потеряно).
        int ClearPreview()
        {
            HWND hwnd = nullptr;
            {
                std::lock_guard lock(g_previewMutex);
                hwnd = g_previewHwnd;
                g_previewSnapshot.reset();
                g_previewHwnd = nullptr;
                g_previewJsonUtf8.clear();
            }
            // Источник предпросмотра для GlassCore — принятое состояние выше
            // (WndCompat_TryGetAcceptedPreview), но поля секции тоже чистим:
            // PaintTrace читает targetHwnd как цель трассы, patchJsonBytes —
            // перенесённый JSON не должен пережить откат.
            if (auto* session = g_sessionView)
            {
                session->targetHwnd = 0;
                session->patchJsonBytes = 0;
            }
            if (!hwnd || !IsWindow(hwnd))
                return 0;
            ReleasePaintRuntime(hwnd);
            EnsureGetMsgHookForHwnd(hwnd);
            return PostMessageW(hwnd, WM_GLASS_FORCE_REATTACH, 0, 0) ? 1 : 2;
        }

        ProcessInfo LookupInfo(DWORD pid, bool needSha)
        {
            {
                std::lock_guard lock(g_infoMutex);
                const auto it = g_info.find(pid);
                if (it != g_info.end() && (!needSha || it->second.shaAttempted))
                    return it->second;
            }

            ProcessInfo info;
            std::wstring path;
            if (ProcessPath(pid, path))
            {
                info.exeLower = BaseLower(path);
                ReadVersion(path, info);
                if (needSha)
                {
                    info.sha256Lower = FileSha256(path);
                    info.shaAttempted = true;
                }
            }
            else if (needSha)
            {
                info.shaAttempted = true;
            }

            std::lock_guard lock(g_infoMutex);
            if (g_info.size() > 2048)
                g_info.clear();
            auto& slot = g_info[pid];
            if (slot.exeLower.empty() && !info.exeLower.empty())
                slot = info;
            else if (needSha && !slot.shaAttempted)
            {
                slot.sha256Lower = info.sha256Lower;
                slot.shaAttempted = true;
            }
            return slot;
        }

        void AppendDocEntries(const GlassShared::GlassPatchDocument& doc, bool temp, Snapshot& snapshot)
        {
            const bool global = doc.scope == GlassShared::GlassPatchScope::All;
            for (const auto& rule : doc.rules)
            {
                Entry e;
                e.global = global;
                e.exeLower = global ? L"" : Lower(doc.process.exe);
                e.arch = Lower(doc.process.arch);
                if (e.arch == L"any")
                    e.arch.clear();
                e.productLower = Lower(doc.process.product);
                e.versionMin = ParseVersion(doc.process.versionMin);
                e.versionMax = ParseVersion(doc.process.versionMax);
                e.sha256Lower = Lower(doc.process.sha256);
                e.clsLower = Lower(rule.match.cls);
                e.classMatch = rule.match.classMatch;
                e.hasParent = !rule.match.parentClass.empty();
                e.parentLower = Lower(rule.match.parentClass);
                e.hasPopup = rule.match.hasPopup;
                e.popup = rule.match.popup;
                e.hasMask = rule.match.hasStyleMask;
                e.mask = rule.match.styleMask;
                e.role = ToRole(rule.classify.role);
                e.kind = ToKind(rule.classify.kind);
                e.patchId = doc.id;
                e.score = global ? 0 : 1000;
                e.temp = temp;
                if (temp)
                    e.score += 300;
                e.score += e.classMatch == GlassShared::GlassPatchClassMatch::Exact ? 100 : 40;
                if (e.hasParent) e.score += 10;
                if (e.hasPopup) e.score += 10;
                if (e.hasMask) e.score += 5;
                if (!e.arch.empty()) e.score += 2;
                if (!e.productLower.empty()) e.score += 2;
                if (e.versionMin.valid || e.versionMax.valid) e.score += 2;
                if (!e.sha256Lower.empty()) e.score += 4;
                if (!global && !e.sha256Lower.empty())
                    snapshot.needsSha = true;
                if (global)
                    snapshot.hasGlobal = true;
                snapshot.entries.push_back(std::move(e));
            }
        }

        void LoadFile(const std::wstring& path, Snapshot& snapshot)
        {
            GlassShared::GlassPatchDocument doc;
            std::wstring error;
            if (!GlassShared::LoadGlassPatchFile(path.c_str(), doc, &error))
            {
                DebugLog(L"[WndCompat][GlassPatch] skip %s: %s", path.c_str(), error.c_str());
                return;
            }
#if defined(_WIN64)
            const wchar_t* platformArch = L"x64";
#else
            const wchar_t* platformArch = L"x86";
#endif
            if (!Ci(doc.arch, platformArch))
            {
                DebugLog(L"[WndCompat][GlassPatch] skip %s: arch %s != %s",
                         path.c_str(), doc.arch.c_str(), platformArch);
                return;
            }
            const size_t slash = path.find_last_of(L"\\/");
            const std::wstring fileName = slash == std::wstring::npos ? path : path.substr(slash + 1);
            const bool temp = fileName.size() > 5 && _wcsnicmp(fileName.c_str(), L"temp.", 5) == 0;
            AppendDocEntries(doc, temp, snapshot);
            DebugLog(L"[WndCompat][GlassPatch] loaded %s (%s, rules=%u)",
                     doc.id.c_str(), doc.scope == GlassShared::GlassPatchScope::All ? L"all" : doc.process.exe.c_str(),
                     static_cast<unsigned>(doc.rules.size()));
        }

        void Publish(std::shared_ptr<const Snapshot> next)
        {
            std::lock_guard lock(g_snapshotMutex);
            g_snapshot = std::move(next);
            std::lock_guard infoLock(g_infoMutex);
            g_info.clear();
        }

        void LoadNow()
        {
            auto snapshot = std::make_shared<Snapshot>();
            const std::wstring dir = GlassShared::GlassPatchEnabledDirectory();
            if (!dir.empty())
            {
                WIN32_FIND_DATAW fd{};
                HANDLE find = FindFirstFileW((dir + L"\\*.glasspatch").c_str(), &fd);
                if (find != INVALID_HANDLE_VALUE)
                {
                    do
                    {
                        if (!(fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY))
                            LoadFile(dir + L"\\" + fd.cFileName, *snapshot);
                    } while (FindNextFileW(find, &fd));
                    FindClose(find);
                }
            }
            Publish(std::move(snapshot));
        }

        // Preview-entries для сессии: все правила JSON студии как temp (приоритет выше
        // любых файловых, включая temp.*.glasspatch). HWND проверяется совпадением
        // targetHwnd до Evaluate, поэтому совпадение класса внутри preview-entries
        // даёт temp+40/+100 поверх per-exe 1000.
        void BuildPreviewSnapshot(const GlassShared::GlassPatchDocument& doc, std::shared_ptr<const Snapshot>& out)
        {
            auto preview = std::make_shared<Snapshot>();
            AppendDocEntries(doc, /*temp*/ true, *preview);
            for (auto& e : preview->entries)
                e.score += 100000;
            out = std::move(preview);
        }

        bool Matches(const Entry& e, const ProcessInfo& info, const wchar_t* arch,
                     std::wstring_view rawClass, std::wstring_view normalizedClass, HWND hwnd)
        {
            if (!e.global)
            {
                if (!Ci(e.exeLower, info.exeLower))
                    return false;
                if (!e.arch.empty() && !Ci(e.arch, arch))
                    return false;
                if (!e.productLower.empty() && !Ci(e.productLower, info.productLower))
                    return false;
                if (e.versionMin.valid &&
                    (!info.version.valid || CompareVersion(info.version, e.versionMin) < 0))
                    return false;
                if (e.versionMax.valid &&
                    (!info.version.valid || CompareVersion(info.version, e.versionMax) > 0))
                    return false;
                if (!e.sha256Lower.empty() && !Ci(e.sha256Lower, info.sha256Lower))
                    return false;
            }

            auto classOk = [&](std::wstring_view value) noexcept
            {
                if (value.size() < e.clsLower.size())
                    return false;
                return e.classMatch == GlassShared::GlassPatchClassMatch::Exact
                           ? Ci(value, e.clsLower)
                           : _wcsnicmp(e.clsLower.c_str(), value.data(), e.clsLower.size()) == 0;
            };
            if (!classOk(normalizedClass) && !classOk(rawClass))
                return false;

            if (e.hasParent)
            {
                HWND parent = GetParent(hwnd);
                if (!parent)
                    return false;
                wchar_t buf[128]{};
                if (!GetClassNameW(parent, buf, 128) || !Ci(e.parentLower, Lower(buf)))
                    return false;
            }
            if (e.hasPopup)
            {
                const auto style = static_cast<UINT>(GetWindowLongPtrW(hwnd, GWL_STYLE));
                // Top-level popup (menu/tooltip/dropdown) is itself GA_ROOT; use
                // owner/class/root mismatch instead of only GA_ROOT != hwnd.
                bool isPopup = false;
                if ((style & WS_CHILD) == 0)
                {
                    wchar_t cls[128]{};
                    GetClassNameW(hwnd, cls, _countof(cls));
                    isPopup = GetWindow(hwnd, GW_OWNER) != nullptr ||
                              GetAncestor(hwnd, GA_ROOT) != hwnd ||
                              Ci(cls, L"#32768") ||
                              Ci(cls, L"tooltips_class32");
                }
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

        // Пересканировать нужно только СОБСТВЕННЫЙ процесс: реестр загружен в
        // каждый процесс платформы, и watcher в каждом следит за каталогом
        // Enabled — чужие процессы перезагрузятся и пересканируются сами.
        // Сопоставление — по объединению снимков ДО и ПОСЛЕ загрузки: после
        // удаления последнего патча exe не находится в новом снимке, но окна
        // всё равно нужно пересканировать, чтобы снять старую классификацию.
        void RescanMatchingProcesses(const Snapshot* previous)
        {
            const DWORD selfPid = GetCurrentProcessId();
            std::wstring exe;
            if (!ExeBaseLower(selfPid, exe))
                return;

            auto matches = [](const Snapshot* snap, const std::wstring& exeLower) {
                if (!snap)
                    return false;
                for (const auto& e : snap->entries)
                {
                    if (e.global || Ci(e.exeLower, exeLower))
                        return true;
                }
                return false;
            };

            std::shared_ptr<const Snapshot> current;
            {
                std::lock_guard lock(g_snapshotMutex);
                current = g_snapshot;
            }
            if (!matches(previous, exe) && !matches(current.get(), exe))
                return;

            BackdropPolicyRescan::WindowScanContext scan;
            scan.pid = selfPid;
            scan.scanTid = GetCurrentThreadId();
            scan.mode = WinEventHook_GetMode();
            scan.phase = L"glasspatch-reload";
            BackdropPolicyRescan::RunProcessWindowScan(scan);
            DebugLog(L"[WndCompat][GlassPatch] rescan pid=%u top=%u/%u child=%u/%u",
                     selfPid, scan.stats.topDirect, scan.stats.topPosted,
                     scan.stats.childDirect, scan.stats.childPosted);
        }

        void WatcherMain()
        {
            const std::wstring dir = GlassShared::GlassPatchEnabledDirectory();
            if (dir.empty())
                return;
            HANDLE directory = CreateFileW(
                dir.c_str(), FILE_LIST_DIRECTORY,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OVERLAPPED, nullptr);
            if (directory == INVALID_HANDLE_VALUE)
                return;
            HANDLE event = CreateEventW(nullptr, TRUE, FALSE, nullptr);
            if (!event)
            {
                CloseHandle(directory);
                return;
            }
            OVERLAPPED ov{};
            ov.hEvent = event;
            alignas(DWORD) BYTE buffer[4096];

            while (g_running.load())
            {
                ZeroMemory(buffer, sizeof(buffer));
                DWORD bytes = 0;
                if (!ReadDirectoryChangesW(directory, buffer, sizeof(buffer), FALSE,
                                           FILE_NOTIFY_CHANGE_FILE_NAME | FILE_NOTIFY_CHANGE_LAST_WRITE |
                                               FILE_NOTIFY_CHANGE_SIZE,
                                           &bytes, &ov, nullptr))
                    break;
                HANDLE waits[2] = { g_stopEvent, event };
                const DWORD wait = WaitForMultipleObjects(2, waits, FALSE, INFINITE);
                if (wait != WAIT_OBJECT_0 + 1)
                    break;
                DWORD transferred = 0;
                if (!GetOverlappedResult(directory, &ov, &transferred, FALSE))
                {
                    ResetEvent(event);
                    continue;
                }
                ResetEvent(event);

                // transferred == 0 при успешном чтении — буфер уведомлений
                // переполнился, часть изменений потеряна: перезагружаем всё.
                bool relevant = transferred == 0;
                for (DWORD offset = 0; offset < transferred;)
                {
                    const auto* fni = reinterpret_cast<const FILE_NOTIFY_INFORMATION*>(buffer + offset);
                    const std::wstring name(fni->FileName, fni->FileNameLength / sizeof(wchar_t));
                    if (name.size() >= 11 && Ci(std::wstring_view(name).substr(name.size() - 11), L".glasspatch"))
                        relevant = true;
                    if (!fni->NextEntryOffset)
                        break;
                    offset += fni->NextEntryOffset;
                }
                if (relevant && !g_reloadQueued.exchange(true))
                {
                    HWND control = WndCompat::GetControlWindow();
                    if (!control || !PostMessageW(control, WM_GLASS_PATCH_RELOAD, 0, 0))
                        g_reloadQueued.store(false);
                }
            }
            // Буфер и ov лежат на стеке watcher-потока: дождаться завершения
            // уже выданного чтения, иначе ядро запишет в освобождённый стек.
            CancelIoEx(directory, &ov);
            DWORD ignoredTransferred = 0;
            (void)GetOverlappedResult(directory, &ov, &ignoredTransferred, TRUE);
            CloseHandle(event);
            CloseHandle(directory);
        }
    }

    void Initialize()
    {
        LoadNow();
        g_stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!g_stopEvent)
            return;
        g_running.store(true);
        g_watcher = std::thread(WatcherMain);
    }

    void Shutdown()
    {
        g_running.store(false);
        if (g_stopEvent)
            SetEvent(g_stopEvent);
        if (g_watcher.joinable())
            g_watcher.join();
        if (g_stopEvent)
        {
            CloseHandle(g_stopEvent);
            g_stopEvent = nullptr;
        }
        Publish(nullptr);
    }

    void ReloadFromDisk()
    {
        std::shared_ptr<const Snapshot> previous;
        {
            std::lock_guard lock(g_snapshotMutex);
            previous = g_snapshot;
        }
        LoadNow();
        RescanMatchingProcesses(previous.get());
    }

    void HandleReloadMessage()
    {
        g_reloadQueued.store(false);
        if (WndCompat::IsShuttingDown())
            return;
        ReloadFromDisk();
    }

    void HandleSessionMessage()
    {
        if (WndCompat::IsShuttingDown())
            return;
        if (!OpenSessionView())
            return;
        EnsureSessionTimer(); // оживление сессии после таймаута heartbeat
        auto* session = g_sessionView;
        const DWORD command = session->command;
        bool ok = false;
        bool pending = false; // терминальный статус напишет ReportPreviewOutcome
        DWORD errorCode = ERROR_INVALID_DATA;
        switch (command)
        {
        case GlassShared::GlassPatchSessionCmdApplyPreview:
            ok = ApplyPreviewFromSession(session);
            pending = ok;
            break;
        case GlassShared::GlassPatchSessionCmdClearPreview:
            switch (ClearPreview())
            {
            case 1:
                pending = true; // исход — на потоке-владельце
                break;
            case 2:
                errorCode = ERROR_INVALID_HANDLE;
                break;
            default:
                ok = true; // активного превью не было — откатывать нечего
                break;
            }
            break;
        case GlassShared::GlassPatchSessionCmdStartTrace:
            ok = EnablePaintTrace();
            if (ok)
                session->traceEnabled = 1;
            break;
        case GlassShared::GlassPatchSessionCmdStopTrace:
            session->traceEnabled = 0;
            DetachPaintTrace();
            ok = true;
            break;
        default:
            break;
        }
        session->command = GlassShared::GlassPatchSessionCmdNone;
        if (pending)
            SessionSetStatus(GlassShared::GlassPatchSessionStatusPending, 0, L"");
        else if (ok)
            SessionSetStatus(GlassShared::GlassPatchSessionStatusOk, 0, L"");
        else
            SessionSetStatus(GlassShared::GlassPatchSessionStatusError, errorCode,
                             L"PatchSession command rejected");
    }

    // Исход переподключения предпросмотра (вызывается из GetMsgHook-обработчика
    // WM_GLASS_FORCE_REATTACH на потоке-владельце, ПОСЛЕ ForceReattach): пишет
    // фактический терминальный статус в секцию. reattachResult — значения
    // ControlReattach::ReattachResult как int (3 = RequiresRestart).
    void ReportPreviewOutcome(HWND hwnd, int reattachResult) noexcept
    {
        if (!hwnd)
            return;
        auto* session = g_sessionView;
        if (!session)
            return;

        bool previewActive = false;
        {
            std::lock_guard lock(g_previewMutex);
            previewActive = g_previewHwnd == hwnd && g_previewSnapshot != nullptr;
        }

        if (reattachResult == 3)
        {
            SessionSetStatus(GlassShared::GlassPatchSessionStatusError,
                             GlassShared::kGlassPatchSessionErrRequiresRestart,
                             L"preview reattach requires app restart");
            return;
        }

        const GlassShared::GlassControlKind kind = GlassShared::GlassGetWindowKind(hwnd);
        session->previewKind = static_cast<DWORD>(kind);
        // Факт подключения — по состоянию после CREATE, а не по enum-результату
        // (ForceReattach возвращает NotAttached и при успешном CREATE без записи).
        const bool connected = kind != GlassShared::GlassControlKind::None ||
                               HasRecordedAttachment(hwnd);
        if (!previewActive)
        {
            // Откат предпросмотра завершён.
            SessionSetStatus(GlassShared::GlassPatchSessionStatusOk, 0, L"");
            return;
        }
        if (!connected)
        {
            SessionSetStatus(GlassShared::GlassPatchSessionStatusError,
                             GlassShared::kGlassPatchSessionErrNotAttached,
                             L"preview window not attached by platform");
            return;
        }
        // Paint-runtime — здесь, на потоке-владельце и ПОСЛЕ переподключения:
        // detach внутри ForceReattach уже завершён и не сотрёт регистрацию.
        ApplyPaintRuntime(hwnd);
        SessionSetStatus(GlassShared::GlassPatchSessionStatusOk, 0, L"");
    }

    void ProcessSessionHeartbeat()
    {
        auto* session = g_sessionView;
        if (!session)
            return;
        const ULONGLONG heartbeat = session->heartbeatTick64;
        const ULONGLONG lastSeen = heartbeat != 0 ? heartbeat : g_sessionOpenedTick;
        if (lastSeen == 0)
            return;
        const ULONGLONG now = GetTickCount64();
        if (now < lastSeen ||
            now - lastSeen <= GlassShared::kGlassPatchSessionHeartbeatTimeoutMs)
            return;
        // Студия молчит дольше таймаута: откат preview/трассы и закрытие
        // сессии (таймер останавливается; оживление — следующей командой
        // студии через HandleSessionMessage).
        ClearPreview();
        session->traceEnabled = 0;
        DetachPaintTrace();
        CloseSessionView();
    }

    void* EnsureSessionView() noexcept
    {
        __try
        {
            if (OpenSessionView())
                return g_sessionView;
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
        }
        return nullptr;
    }

    bool TryGetPreviewJsonFor(HWND hwnd, std::string& outJson) noexcept
    {
        try
        {
            std::lock_guard lock(g_previewMutex);
            if (!hwnd || g_previewHwnd != hwnd || g_previewJsonUtf8.empty())
                return false;
            outJson = g_previewJsonUtf8;
            return true;
        }
        catch (...)
        {
            return false;
        }
    }

    // C ABI для GlassCore (PatchHooks): принятое WndCompat превью — единственный
    // источник preview-хуков; секция студии — только транспорт команды.
    // Протокол: сначала вызов с buffer=nullptr даёт requiredBytes; FALSE с
    // ненулевым requiredBytes означает «буфер мал, повторите».
    extern "C" __declspec(dllexport) BOOL WINAPI WndCompat_TryGetAcceptedPreview(
        HWND hwnd, char* buffer, DWORD bufferBytes, DWORD* requiredBytes) noexcept
    {
        std::string json;
        if (!TryGetPreviewJsonFor(hwnd, json))
            return FALSE;
        if (requiredBytes)
            *requiredBytes = static_cast<DWORD>(json.size());
        if (!buffer || bufferBytes < json.size())
            return FALSE;
        if (!json.empty())
            std::memcpy(buffer, json.data(), json.size());
        return TRUE;
    }

    namespace
    {
        struct MatchEvaluation
        {
            bool found = false;
            bool ambiguous = false; // ничья на высшем score при разных role/kind
            bool temp = false;      // победитель — temp-предпросмотр
            WindowRole role = WindowRole::Ignored;
            ControlKind kind = ControlKind::Unknown;
            std::wstring patchId;   // патч победителя (при ничьей — первого из равных)
            std::wstring cls;       // класс победителя (lowercase, как в правиле)
        };

        MatchEvaluation Evaluate(HWND hwnd, const std::wstring& normalizedClass)
        {
            MatchEvaluation result;
            if (!hwnd || !IsWindow(hwnd))
                return result;
            auto snapshot = [&]()
            {
                std::lock_guard lock(g_snapshotMutex);
                return g_snapshot;
            }();
            const bool hasFileSnapshot = snapshot && !snapshot->entries.empty();
            bool hasPreview = false;
            {
                std::lock_guard lock(g_previewMutex);
                hasPreview = g_previewSnapshot != nullptr;
            }
            if (!hasFileSnapshot && !hasPreview)
                return result;

            DWORD pid = 0;
            GetWindowThreadProcessId(hwnd, &pid);
            if (!pid)
                return result;
            wchar_t rawBuf[256]{};
            if (!GetClassNameW(hwnd, rawBuf, 256))
                return result;
            const std::wstring raw = Lower(rawBuf);
            const std::wstring norm = Lower(normalizedClass);
            const wchar_t* arch = ThisArch();
            const ProcessInfo info = LookupInfo(pid, snapshot && snapshot->needsSha);

            // PatchSession preview: самый высокий приоритет (выше файлового снапшота).
            // Привязан к конкретному HWND: другие окна preview не видят.
            {
                std::lock_guard lock(g_previewMutex);
                if (g_previewHwnd == hwnd && g_previewSnapshot)
                {
                    for (const auto& e : g_previewSnapshot->entries)
                    {
                        if (Matches(e, info, arch, raw, norm, hwnd))
                        {
                            result.found = true;
                            result.temp = true;
                            result.role = e.role;
                            result.kind = e.kind;
                            result.patchId = e.patchId;
                            result.cls = e.clsLower;
                            return result;
                        }
                    }
                }
            }

            int bestScore = -1;
            if (snapshot)
            for (const auto& e : snapshot->entries)
            {
                // Temp-правила файлового снапшота действуют только при живой
                // сессии студии: без неё они переживают закрытие студии и
                // применяются ко всем окнам класса без владельца.
                if (e.temp && !SessionAlive())
                    continue;
                if (!Matches(e, info, arch, raw, norm, hwnd))
                    continue;
                if (e.score > bestScore)
                {
                    bestScore = e.score;
                    result.role = e.role;
                    result.kind = e.kind;
                    result.temp = e.temp;
                    result.patchId = e.patchId;
                    result.cls = e.clsLower;
                    result.found = true;
                    result.ambiguous = false;
                }
                else if (e.score == bestScore && (e.role != result.role || e.kind != result.kind))
                {
                    result.ambiguous = true;
                }
            }
            return result;
        }
    }

    bool TryClassify(HWND hwnd, const std::wstring& normalizedClass, ClassifyResult& out)
    {
        const MatchEvaluation evaluated = Evaluate(hwnd, normalizedClass);
        if (!evaluated.found || evaluated.ambiguous)
            return false;
        out.role = evaluated.role;
        out.kind = evaluated.kind;
        out.fromPreviewPatch = evaluated.temp;
        out.fromPatch = true; // kind задан правилом патча (любым, не только temp)
        return true;
    }

    bool IsTempPreviewFor(HWND hwnd) noexcept
    {
        if (!hwnd || !IsWindow(hwnd))
            return false;
        try
        {
            const MatchEvaluation evaluated = Evaluate(hwnd, WndCompat::NormalizeWindowClass(hwnd));
            return evaluated.found && !evaluated.ambiguous && evaluated.temp;
        }
        catch (...)
        {
            return false;
        }
    }

    void FillProcessState(GlassShared::GlassProcessStateQuery& query) noexcept
    {
        try
        {
            query.mode = static_cast<DWORD>(WinEventHook_GetMode());
            query.flags = GlassShared::GlassProcessStateAttached;

            wchar_t modulePath[32768]{};
            const DWORD moduleLen = GetModuleFileNameW(nullptr, modulePath, _countof(modulePath));
            const std::wstring exeLower =
                BaseLower(std::wstring(modulePath, moduleLen));

            if (!exeLower.empty() &&
                (ProcessBlockList::IsBuiltIn(exeLower) ||
                 RegistryValueExists(GlassShared::DefaultProcessLists::kBlockListSubkey, exeLower)))
            {
                query.flags |= GlassShared::GlassProcessStateInBlockList;
            }
            if (!exeLower.empty())
            {
                DWORD value = 0;
                DWORD bytes = sizeof(value);
                if (RegGetValueW(HKEY_CURRENT_USER, GlassShared::DefaultProcessLists::kAttachListSubkey, exeLower.c_str(),
                                 RRF_RT_REG_DWORD, nullptr, &value, &bytes) == ERROR_SUCCESS &&
                    bytes == sizeof(value))
                {
                    query.attachListMode = value;
                }
            }
            if (IsCurrentProcessElevated())
                query.flags |= GlassShared::GlassProcessStateTargetElevated;

            const HWND hwnd = reinterpret_cast<HWND>(static_cast<UINT_PTR>(query.hwnd));
            if (hwnd && IsWindow(hwnd))
            {
                const std::wstring norm = WndCompat::NormalizeWindowClass(hwnd);
                if (WindowClassifier::IsHardBlockedClass(norm))
                    query.flags |= GlassShared::GlassProcessStateClassHardBlocked;

                const MatchEvaluation evaluated = Evaluate(hwnd, norm);
                if (evaluated.found && evaluated.ambiguous)
                {
                    query.flags |= GlassShared::GlassProcessStateRuleConflict;
                    CopyToFixed(query.conflictPatchId, _countof(query.conflictPatchId),
                                evaluated.patchId);
                    CopyToFixed(query.conflictClass, _countof(query.conflictClass),
                                evaluated.cls);
                }
                else if (evaluated.found && evaluated.temp)
                {
                    query.flags |= GlassShared::GlassProcessStateFromPreviewPatch;
                }
            }
        }
        catch (...)
        {
            // Диагностика студии не должна ронять целевой процесс.
        }
    }
}
