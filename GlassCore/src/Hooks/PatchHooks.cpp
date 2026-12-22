#include "CorePch.h"

#include <Hooks/PatchHooks.h>

#include <GlassPatch.h>
#include <GlassPatchMatch.h>
#include <DebugLog.h>
#include <Module/ModuleHandler.h>
#include <Hooks/RootGdiHooks.h>
#include <Hooks/PaintTrace.h>

#include <algorithm>
#include <array>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

#include <bcrypt.h>
#include <winver.h>
#pragma comment(lib, "version.lib")
#pragma comment(lib, "bcrypt.lib")

namespace GlassCore::PatchHooks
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

        struct RuleEntry
        {
            bool global = false;
            bool temp = false;
            std::wstring exeLower;
            std::wstring arch;
            std::wstring productLower;
            Version versionMin;
            Version versionMax;
            std::wstring shaLower;

            std::wstring clsLower;
            bool prefix = false;
            std::wstring parentLower;
            bool hasPopup = false;
            bool popup = false;
            bool hasMask = false;
            UINT mask = 0;

            std::vector<GlassShared::GlassPatchHook> hooks;
            std::wstring patchId;
            size_t ruleIndex = 0;
            int score = 0;
        };

        struct Snapshot
        {
            std::vector<RuleEntry> rules;
            bool needsSha = false;
        };

        struct ActiveHook
        {
            size_t ohk = 0;
            GlassShared::GlassPatchHookRole role = GlassShared::GlassPatchHookRole::Text;
            GlassShared::GlassPatchBackgroundMode mode = GlassShared::GlassPatchBackgroundMode::OpaqueBlack;
            bool alphaText = false;
            GlassShared::GlassPatchHookConditions conditions;
        };

        std::mutex g_snapshotMutex;
        Snapshot g_snapshot;
        bool g_loaded = false;
        FILETIME g_dirWrite{};
        ULONGLONG g_lastCheckTick = 0;

        std::mutex g_infoMutex;
        std::unordered_map<DWORD, ProcessInfo> g_info;

        SRWLOCK g_activeLock = SRWLOCK_INIT;
        std::unordered_map<HWND, std::vector<ActiveHook>> g_active; // под g_activeLock

        bool Ci(std::wstring_view a, std::wstring_view b) noexcept
        {
            return a.size() == b.size() &&
                   (a.empty() || _wcsnicmp(a.data(), b.data(), a.size()) == 0);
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

        std::wstring BaseNameLower(const std::wstring& path)
        {
            const size_t slash = path.find_last_of(L"\\/");
            return Lower(slash == std::wstring::npos ? path : path.substr(slash + 1));
        }

        std::wstring EntryExeLower()
        {
            wchar_t path[MAX_PATH * 4]{};
            const DWORD n = GetModuleFileNameW(nullptr, path, _countof(path));
            return n ? BaseNameLower(std::wstring(path, n)) : std::wstring();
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
                return;
            wchar_t query[128]{};
            swprintf_s(query, L"\\StringFileInfo\\%04x%04x\\ProductName", tr[0].language, tr[0].codePage);
            wchar_t* product = nullptr;
            UINT productSize = 0;
            if (VerQueryValueW(data.data(), query, reinterpret_cast<void**>(&product), &productSize) &&
                product && productSize > 0)
                info.productLower = Lower(Trim(std::wstring(product)));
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
            DWORD objectLen = 0, hashLen = 0, cb = 0;
            bool ok = BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) >= 0 &&
                      BCryptGetProperty(alg, BCRYPT_OBJECT_LENGTH, reinterpret_cast<PUCHAR>(&objectLen),
                                        sizeof(objectLen), &cb, 0) >= 0 &&
                      BCryptGetProperty(alg, BCRYPT_HASH_LENGTH, reinterpret_cast<PUCHAR>(&hashLen),
                                        sizeof(hashLen), &cb, 0) >= 0 &&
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
            if (!ok)
                return {};
            static constexpr wchar_t kHex[] = L"0123456789abcdef";
            std::wstring result;
            result.reserve(64);
            for (const BYTE b : digest)
            {
                result.push_back(kHex[b >> 4]);
                result.push_back(kHex[b & 0x0F]);
            }
            return result;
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
                info.exeLower = BaseNameLower(path);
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

        void AddRule(const GlassShared::GlassPatchDocument& doc, size_t ruleIndex, bool temp,
                     RuleEntry& e)
        {
            const auto& rule = doc.rules[ruleIndex];
            if (rule.hooks.empty())
                return;
            const bool global = doc.scope == GlassShared::GlassPatchScope::All;
            e.global = global;
            e.temp = temp;
            e.exeLower = global ? L"" : Lower(doc.process.exe);
            e.arch = Lower(doc.process.arch);
            if (e.arch == L"any")
                e.arch.clear();
            e.productLower = Lower(doc.process.product);
            e.versionMin = ParseVersion(doc.process.versionMin);
            e.versionMax = ParseVersion(doc.process.versionMax);
            e.shaLower = Lower(doc.process.sha256);
            e.clsLower = Lower(rule.match.cls);
            e.prefix = rule.match.classMatch == GlassShared::GlassPatchClassMatch::Prefix;
            e.parentLower = Lower(rule.match.parentClass);
            e.hasPopup = rule.match.hasPopup;
            e.popup = rule.match.popup;
            e.hasMask = rule.match.hasStyleMask;
            e.mask = rule.match.styleMask;
            e.hooks = rule.hooks;
            e.patchId = doc.id;
            e.ruleIndex = ruleIndex;
            e.score = GlassShared::GlassPatchRuleScore(
                global, temp, e.prefix, !e.parentLower.empty(), e.hasPopup, e.hasMask,
                !e.arch.empty(), !e.productLower.empty(),
                e.versionMin.valid || e.versionMax.valid, !e.shaLower.empty());
        }

        void LoadFile(const std::wstring& path, bool temp, Snapshot& snapshot)
        {
            GlassShared::GlassPatchDocument doc;
            std::wstring error;
            if (!GlassShared::LoadGlassPatchFile(path.c_str(), doc, &error))
                return;
#if defined(_WIN64)
            const wchar_t* platformArch = L"x64";
#else
            const wchar_t* platformArch = L"x86";
#endif
            if (!Ci(doc.arch, platformArch))
                return;
            for (size_t i = 0; i < doc.rules.size(); ++i)
            {
                RuleEntry e;
                AddRule(doc, i, temp, e);
                if (e.hooks.empty())
                    continue;
                if (!e.global && !e.shaLower.empty())
                    snapshot.needsSha = true;
                snapshot.rules.push_back(std::move(e));
            }
        }

        void RefreshSnapshotIfNeeded()
        {
            const std::wstring dir = GlassShared::GlassPatchEnabledDirectory();
            if (dir.empty())
                return;
            const ULONGLONG now = GetTickCount64();
            if (g_loaded && now - g_lastCheckTick < 500)
                return;
            g_lastCheckTick = now;

            WIN32_FILE_ATTRIBUTE_DATA fad{};
            FILETIME writeTime{};
            if (GetFileAttributesExW(dir.c_str(), GetFileExInfoStandard, &fad))
                writeTime = fad.ftLastWriteTime;

            const bool changed = !g_loaded ||
                                 writeTime.dwLowDateTime != g_dirWrite.dwLowDateTime ||
                                 writeTime.dwHighDateTime != g_dirWrite.dwHighDateTime;
            if (!changed)
                return;

            Snapshot snapshot;
            WIN32_FIND_DATAW fd{};
            HANDLE find = FindFirstFileW((dir + L"\\*.glasspatch").c_str(), &fd);
            if (find != INVALID_HANDLE_VALUE)
            {
                do
                {
                    if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)
                        continue;
                    const std::wstring name(fd.cFileName);
                    const bool temp = name.size() > 5 && _wcsnicmp(name.c_str(), L"temp.", 5) == 0;
                    LoadFile(dir + L"\\" + name, temp, snapshot);
                } while (FindNextFileW(find, &fd));
                FindClose(find);
            }
            {
                std::lock_guard lock(g_snapshotMutex);
                g_snapshot = std::move(snapshot);
                g_dirWrite = writeTime;
            }
            {
                std::lock_guard lock(g_infoMutex);
                g_info.clear();
            }
            g_loaded = true;
            DebugLog(DBG_IMPORTANT, L"[GlassCore][Patch][Hooks] loaded rules with hooks: %u (dir=%s)",
                     static_cast<unsigned>(g_snapshot.rules.size()), dir.c_str());
        }

        bool Matches(const RuleEntry& e, const ProcessInfo& info, const wchar_t* arch,
                     const std::wstring& rawClass, HWND hwnd)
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
                if (!e.shaLower.empty() && !Ci(e.shaLower, info.sha256Lower))
                    return false;
            }
            // Единая семантика правило↔окно — GlassShared (этап 3); popup
            // теперь считается как в WndCompat (владелец/GA_ROOT/#32768).
            GlassShared::GlassPatchMatchFacts facts;
            facts.rawClassLower = rawClass;
            wchar_t parentBuf[128]{};
            std::wstring parentLower;
            if (!e.parentLower.empty())
            {
                HWND parent = GetParent(hwnd);
                if (parent && GetClassNameW(parent, parentBuf, 128))
                {
                    facts.hasParent = true;
                    parentLower = Lower(parentBuf);
                    facts.parentClassLower = parentLower;
                }
            }
            facts.style = e.hasMask ? static_cast<UINT>(GetWindowLongPtrW(hwnd, GWL_STYLE)) : 0;
            facts.isPopup = e.hasPopup && GlassShared::GlassPatchIsPopupWindow(hwnd);
            return GlassShared::GlassPatchWindowMatches(
                e.prefix ? GlassShared::GlassPatchClassMatch::Prefix : GlassShared::GlassPatchClassMatch::Exact,
                e.clsLower, e.parentLower,
                e.hasPopup, e.popup, e.hasMask, e.mask, facts);
        }

        bool MapApi(std::wstring_view api, size_t& ohk, GlassShared::GlassPatchHookRole& role,
                    bool& paint, bool& dc)
        {
            paint = true;
            dc = true;
            if (Ci(api, L"user32!FillRect"))
            {
                ohk = GlassCore::Root::OHK_FILLRECT;
                role = GlassShared::GlassPatchHookRole::Background;
                return true;
            }
            if (Ci(api, L"gdi32!PatBlt"))
            {
                ohk = GlassCore::Root::OHK_PATBLT;
                role = GlassShared::GlassPatchHookRole::Background;
                return true;
            }
            if (Ci(api, L"gdi32!ExtTextOutW"))
            {
                ohk = GlassCore::Root::OHK_EXTTEXTOUT;
                role = GlassShared::GlassPatchHookRole::Text;
                return true;
            }
            if (Ci(api, L"user32!DrawTextW"))
            {
                ohk = GlassCore::Root::OHK_DRAWTEXT;
                role = GlassShared::GlassPatchHookRole::Text;
                return true;
            }
            if (Ci(api, L"user32!DrawTextExW"))
            {
                ohk = GlassCore::Root::OHK_DRAWTEXTEX;
                role = GlassShared::GlassPatchHookRole::Text;
                return true;
            }
            if (Ci(api, L"gdi32!TextOutW"))
            {
                ohk = GlassCore::Root::OHK_TEXTOUT;
                role = GlassShared::GlassPatchHookRole::Text;
                return true;
            }
            // GradientFill живёт в msimg32; патчи могут ссылаться и как gdi32! —
            // оба имени ведут в один слот (этап 4: gdi32=msimg32).
            if (Ci(api, L"msimg32!GradientFill") || Ci(api, L"gdi32!GradientFill"))
            {
                ohk = GlassCore::Root::OHK_GRADIENTFILL;
                role = GlassShared::GlassPatchHookRole::Background;
                return true;
            }
            if (Ci(api, L"uxtheme!DrawThemeTextEx"))
            {
                ohk = GlassCore::Root::OHK_DELPHI_DRAWTHEMETEXTEX;
                role = GlassShared::GlassPatchHookRole::Text;
                return true;
            }
            if (Ci(api, L"uxtheme!DrawThemeBackground"))
            {
                // Слот общий с DelphiGridTheme (Root_MyDelphiGridTheme):
                // патчевая ветка там обрабатывает режимы opaqueBlack/alphaBrush.
                ohk = GlassCore::Root::OHK_DELPHI_GRID_THEME;
                role = GlassShared::GlassPatchHookRole::Background;
                return true;
            }
            return false;
        }

        void* ResolveCallerModule(const GlassShared::GlassPatchCaller& caller)
        {
            // direct и stack на этапе разрешения дают одинаковый IAT-скоуп по модулю;
            // проверка глубины стека в момент вызова — будущая работа тел хуков.
            if (caller.match != GlassShared::GlassPatchCallerMatch::Direct &&
                caller.match != GlassShared::GlassPatchCallerMatch::Stack)
                return nullptr;
            if (Ci(caller.module, EntryExeLower()))
                return GlassCore::ModuleHandler::g_entryPointModule;
            HMODULE m = GetModuleHandleW(caller.module.c_str());
            if (!m)
                m = GetModuleHandleW((caller.module + L".dll").c_str());
            return m;
        }
    }

        // Preview-entry из документа сессии: зеркало AddRule, но правило с пустыми
        // hooks (Auto) тоже entry — оно должно выигрывать у файловых правил.
        void BuildPreviewEntry(const GlassShared::GlassPatchDocument& doc, size_t ruleIndex, RuleEntry& e)
        {
            const auto& rule = doc.rules[ruleIndex];
            const bool global = doc.scope == GlassShared::GlassPatchScope::All;
            e.global = global;
            e.temp = true;
            e.exeLower = global ? L"" : Lower(doc.process.exe);
            e.arch = Lower(doc.process.arch);
            if (e.arch == L"any")
                e.arch.clear();
            e.productLower = Lower(doc.process.product);
            e.versionMin = ParseVersion(doc.process.versionMin);
            e.versionMax = ParseVersion(doc.process.versionMax);
            e.shaLower = Lower(doc.process.sha256);
            e.clsLower = Lower(rule.match.cls);
            e.prefix = rule.match.classMatch == GlassShared::GlassPatchClassMatch::Prefix;
            e.parentLower = Lower(rule.match.parentClass);
            e.hasPopup = rule.match.hasPopup;
            e.popup = rule.match.popup;
            e.hasMask = rule.match.hasStyleMask;
            e.mask = rule.match.styleMask;
            e.hooks = rule.hooks;
            e.patchId = doc.id;
            e.ruleIndex = ruleIndex;
            e.score = GlassShared::GlassPatchRuleScore(
                global, true, e.prefix, !e.parentLower.empty(), e.hasPopup, e.hasMask,
                !e.arch.empty(), !e.productLower.empty(),
                e.versionMin.valid || e.versionMax.valid, !e.shaLower.empty());
        }

        // Преобразование hooks выбранного правила в ResolvedHook (общий путь
        // файлового снапшота и PatchSession preview).
        bool BuildResolvedHooks(const RuleEntry& best, HWND hwnd, std::vector<ResolvedHook>& out)
        {
            bool anyUsed = false;
            for (const auto& hook : best.hooks)
            {
                size_t ohk = 0;
                GlassShared::GlassPatchHookRole role{};
                bool paint = true, dc = true;
                if (!MapApi(hook.api, ohk, role, paint, dc))
                    continue;
                if (role != hook.role)
                    continue;
                void* mod = ResolveCallerModule(hook.caller);
                if (!mod)
                {
                    DebugLog(DBG_WARNING,
                             L"[GlassCore][Patch][Hooks] caller module \"%s\" not loaded for api %s hwnd=0x%p",
                             hook.caller.module.c_str(), hook.api.c_str(), hwnd);
                    continue;
                }
                ResolvedHook rh;
                rh.module = mod;
                rh.ohk = ohk;
                rh.paint = paint;
                rh.dc = dc;
                rh.role = role;
                rh.mode = hook.mode;
                rh.api = hook.api;
                rh.alphaText = hook.alphaText;
                rh.conditions = hook.conditions;
                bool duplicate = false;
                for (const auto& existing : out)
                {
                    if (existing.module == rh.module && existing.ohk == rh.ohk && existing.role == rh.role)
                    {
                        duplicate = true;
                        break;
                    }
                }
                if (!duplicate)
                {
                    out.push_back(std::move(rh));
                    anyUsed = true;
                }
            }
            return anyUsed;
        }

        // PatchSession preview (этап 2): документ из секции студии. Кэш по содержимому:
        // перепарсивание только при изменении JSON. Возвращает true, если preview
        // применим к окну (matchedSrc) — тогда он выигрывает у файловых правил,
        // даже если hooks пусты (Auto: работает только классификация платформы).
        bool ResolvePreviewHooks(HWND hwnd, std::vector<ResolvedHook>& out, bool& matched)
        {
            matched = false;
            // Источник предпросмотра — принятое WndCompat состояние
            // (WndCompat_TryGetAcceptedPreview), НЕ секция студии: секция —
            // только транспорт команды; после отката/таймаута принятое
            // состояние очищено реестром, и GlassCore не применит старое.
            using PfnGetAcceptedPreview = BOOL(WINAPI*)(HWND, char*, DWORD, DWORD*);
            static HMODULE s_compat = GetModuleHandleW(L"WndCompat.dll");
            static PfnGetAcceptedPreview s_getAccepted = s_compat
                ? reinterpret_cast<PfnGetAcceptedPreview>(
                      GetProcAddress(s_compat, "WndCompat_TryGetAcceptedPreview"))
                : nullptr;
            if (!s_getAccepted)
                return false;

            thread_local std::string s_jsonBuffer;
            DWORD required = 0;
            (void)s_getAccepted(hwnd, nullptr, 0, &required); // FALSE + required (размер)
            if (required == 0)
                return false; // принятого превью для окна нет
            s_jsonBuffer.resize(required);
            if (!s_getAccepted(hwnd, s_jsonBuffer.data(),
                               static_cast<DWORD>(s_jsonBuffer.size()), &required))
                return false;
            if (s_jsonBuffer.empty())
                return false;

            static std::mutex s_previewMutex;
            static std::string s_previewJson;
            static GlassShared::GlassPatchDocument s_previewDoc;
            static bool s_previewValid = false;
            static ULONGLONG s_previewTick = 0;

            std::string json = s_jsonBuffer;
            GlassShared::GlassPatchDocument doc;
            {
                std::lock_guard lock(s_previewMutex);
                if (s_previewValid && s_previewJson == json)
                {
                    doc = s_previewDoc;
                }
                else
                {
                    std::wstring error;
                    if (!GlassShared::ParseGlassPatchJson(json, doc, &error))
                    {
                        // Битый JSON preview — файловые правила не блокируем.
                        s_previewJson = json;
                        s_previewValid = false;
                        return false;
                    }
                    s_previewJson = json;
                    s_previewDoc = doc;
                    s_previewValid = true;
                    s_previewTick = GetTickCount64();
                }
            }

            DWORD pid = 0;
            GetWindowThreadProcessId(hwnd, &pid);
            if (!pid)
                return false;
            wchar_t clsBuf[256]{};
            if (!GetClassNameW(hwnd, clsBuf, 256))
                return false;
            const std::wstring rawClass = Lower(clsBuf);
            const ProcessInfo info = LookupInfo(pid, /*needSha*/ true);
            const wchar_t* arch = ThisArch();

            std::vector<RuleEntry> entries;
            entries.reserve(doc.rules.size());
            for (size_t i = 0; i < doc.rules.size(); ++i)
            {
                RuleEntry e;
                BuildPreviewEntry(doc, i, e);
                entries.push_back(std::move(e));
            }

            int bestScore = -1;
            bool ambiguous = false;
            size_t bestIndex = 0;
            for (size_t i = 0; i < entries.size(); ++i)
            {
                if (!Matches(entries[i], info, arch, rawClass, hwnd))
                    continue;
                if (entries[i].score > bestScore)
                {
                    bestScore = entries[i].score;
                    bestIndex = i;
                    ambiguous = false;
                }
                else if (entries[i].score == bestScore)
                {
                    ambiguous = true;
                }
            }
            if (bestScore < 0)
                return false;

            matched = true;
            if (ambiguous)
                return false;
            const bool used = BuildResolvedHooks(entries[bestIndex], hwnd, out);
            if (used)
            {
                DebugLog(DBG_IMPORTANT,
                         L"[GlassCore][Patch][Hooks] session preview id=%s rule=%zu hooks=%zu hwnd=0x%p class=%s",
                         entries[bestIndex].patchId.c_str(), entries[bestIndex].ruleIndex,
                         out.size(), hwnd, clsBuf);
            }
            return used;
        }

    bool ResolveHooks(HWND hwnd, std::vector<ResolvedHook>& out) noexcept
    {
        out.clear();
        if (!hwnd || !IsWindow(hwnd))
            return false;
        try
        {
            // PatchSession preview студии — высший приоритет (выше файлового снапшота).
            {
                bool previewMatched = false;
                if (ResolvePreviewHooks(hwnd, out, previewMatched) || previewMatched)
                    return !out.empty();
            }

            RefreshSnapshotIfNeeded();
            Snapshot snapshot;
            {
                std::lock_guard lock(g_snapshotMutex);
                if (g_snapshot.rules.empty())
                    return false;
                snapshot = g_snapshot;
            }
            DWORD pid = 0;
            GetWindowThreadProcessId(hwnd, &pid);
            if (!pid)
                return false;
            wchar_t clsBuf[256]{};
            if (!GetClassNameW(hwnd, clsBuf, 256))
                return false;
            const std::wstring rawClass = Lower(clsBuf);
            const ProcessInfo info = LookupInfo(pid, snapshot.needsSha);
            const wchar_t* arch = ThisArch();

            int bestScore = -1;
            bool ambiguous = false;
            size_t bestIndex = 0;
            for (size_t i = 0; i < snapshot.rules.size(); ++i)
            {
                const auto& e = snapshot.rules[i];
                if (!Matches(e, info, arch, rawClass, hwnd))
                    continue;
                if (e.score > bestScore)
                {
                    bestScore = e.score;
                    bestIndex = i;
                    ambiguous = false;
                }
                else if (e.score == bestScore)
                {
                    const auto& b = snapshot.rules[bestIndex];
                    if (!Ci(e.patchId, b.patchId) || e.ruleIndex != b.ruleIndex)
                        ambiguous = true;
                }
            }
            if (bestIndex >= snapshot.rules.size() || bestScore < 0 || ambiguous)
                return false;

            const RuleEntry& best = snapshot.rules[bestIndex];
            const bool anyUsed = BuildResolvedHooks(best, hwnd, out);
            if (anyUsed)
            {
                DebugLog(DBG_IMPORTANT,
                         L"[GlassCore][Patch][Hooks] matched id=%s rule=%zu temp=%d hooks=%zu hwnd=0x%p class=%s",
                         best.patchId.c_str(), best.ruleIndex, best.temp ? 1 : 0, out.size(), hwnd, clsBuf);
            }
            return anyUsed;
        }
        catch (...)
        {
            out.clear();
            return false;
        }
    }

    void RegisterActive(HWND hwnd, const std::vector<ResolvedHook>& hooks) noexcept
    {
        if (!hwnd)
            return;
        std::vector<ActiveHook> active;
        active.reserve(hooks.size());
        for (const auto& h : hooks)
            active.push_back({ h.ohk, h.role, h.mode, h.alphaText, h.conditions });
        AcquireSRWLockExclusive(&g_activeLock);
        g_active[hwnd] = std::move(active);
        ReleaseSRWLockExclusive(&g_activeLock);
    }

    void UnregisterActive(HWND hwnd) noexcept
    {
        if (!hwnd)
            return;
        AcquireSRWLockExclusive(&g_activeLock);
        g_active.erase(hwnd);
        ReleaseSRWLockExclusive(&g_activeLock);
    }

    bool IsActive(HWND hwnd, size_t ohk) noexcept
    {
        if (!hwnd)
            return false;
        bool found = false;
        AcquireSRWLockShared(&g_activeLock);
        const auto it = g_active.find(hwnd);
        if (it != g_active.end())
        {
            for (const auto& h : it->second)
            {
                if (h.ohk == ohk)
                {
                    found = true;
                    break;
                }
            }
        }
        ReleaseSRWLockShared(&g_activeLock);
        return found;
    }

    bool GetActiveMode(HWND hwnd, size_t ohk, GlassShared::GlassPatchBackgroundMode& mode) noexcept
    {
        if (!hwnd)
            return false;
        bool found = false;
        AcquireSRWLockShared(&g_activeLock);
        const auto it = g_active.find(hwnd);
        if (it != g_active.end())
        {
            for (const auto& h : it->second)
            {
                if (h.ohk == ohk)
                {
                    mode = h.mode;
                    found = true;
                    break;
                }
            }
        }
        ReleaseSRWLockShared(&g_activeLock);
        return found;
    }

    bool GetActiveHookInfo(HWND hwnd, size_t ohk, HookRuntimeInfo& out) noexcept
    {
        if (!hwnd)
            return false;
        bool found = false;
        AcquireSRWLockShared(&g_activeLock);
        const auto it = g_active.find(hwnd);
        if (it != g_active.end())
        {
            for (const auto& h : it->second)
            {
                if (h.ohk == ohk)
                {
                    out.alphaText = h.alphaText;
                    out.conditions = h.conditions;
                    found = true;
                    break;
                }
            }
        }
        ReleaseSRWLockShared(&g_activeLock);
        return found;
    }

    bool GetActiveBackgroundMode(HWND hwnd, GlassShared::GlassPatchBackgroundMode& mode) noexcept
    {
        if (!hwnd)
            return false;
        bool found = false;
        AcquireSRWLockShared(&g_activeLock);
        const auto it = g_active.find(hwnd);
        if (it != g_active.end())
        {
            for (const auto& h : it->second)
            {
                if (h.role == GlassShared::GlassPatchHookRole::Background)
                {
                    mode = h.mode;
                    found = true;
                    break;
                }
            }
        }
        ReleaseSRWLockShared(&g_activeLock);
        return found;
    }
}
