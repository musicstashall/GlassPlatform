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

namespace GlassCore::PatchHooks
{
    namespace
    {
        struct ProcessInfo
        {
            std::wstring exeLower;
        };

        struct RuleEntry
        {
            bool global = false;
            bool temp = false;
            std::wstring exeLower;

            std::wstring clsLower;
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
        };

        struct ActiveHook
        {
            size_t ohk = 0;
            GlassShared::GlassPatchApiKind kind = GlassShared::GlassPatchApiKind::Text;
            GlassShared::GlassPatchFillMode mode = GlassShared::GlassPatchFillMode::Black;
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

        ProcessInfo LookupInfo(DWORD pid)
        {
            {
                std::lock_guard lock(g_infoMutex);
                const auto it = g_info.find(pid);
                if (it != g_info.end())
                    return it->second;
            }
            ProcessInfo info;
            std::wstring path;
            if (ProcessPath(pid, path))
                info.exeLower = BaseNameLower(path);
            std::lock_guard lock(g_infoMutex);
            if (g_info.size() > 2048)
                g_info.clear();
            auto& slot = g_info[pid];
            if (slot.exeLower.empty() && !info.exeLower.empty())
                slot = info;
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
            e.clsLower = Lower(rule.match.cls);
            e.parentLower = Lower(rule.match.parentClass);
            e.hasPopup = rule.match.hasPopup;
            e.popup = rule.match.popup;
            e.hasMask = rule.match.hasStyleMask;
            e.mask = rule.match.styleMask;
            e.hooks = rule.hooks;
            e.patchId = doc.id;
            e.ruleIndex = ruleIndex;
            e.score = GlassShared::GlassPatchRuleScore(
                global, temp, !e.parentLower.empty(), e.hasPopup, e.hasMask);
        }

        void LoadFile(const std::wstring& path, bool temp, Snapshot& snapshot)
        {
            GlassShared::GlassPatchDocument doc;
            std::wstring error;
            if (!GlassShared::LoadGlassPatchFile(path.c_str(), doc, &error))
                return;
            for (size_t i = 0; i < doc.rules.size(); ++i)
            {
                RuleEntry e;
                AddRule(doc, i, temp, e);
                if (e.hooks.empty())
                    continue;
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

        bool Matches(const RuleEntry& e, const ProcessInfo& info,
                     const std::wstring& rawClass, HWND hwnd)
        {
            if (!e.global && !Ci(e.exeLower, info.exeLower))
                return false;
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
                e.clsLower, e.parentLower,
                e.hasPopup, e.popup, e.hasMask, e.mask, facts);
        }

        bool MapApi(std::wstring_view api, size_t& ohk, GlassShared::GlassPatchApiKind& kind,
                    GlassShared::GlassPatchSession session, bool& paint, bool& dc)
        {
            paint = session == GlassShared::GlassPatchSession::Paint ||
                    session == GlassShared::GlassPatchSession::PostPaint;
            dc = session == GlassShared::GlassPatchSession::GetDC;
            if (Ci(api, L"user32!FillRect"))
            {
                ohk = GlassCore::Root::OHK_FILLRECT;
                kind = GlassShared::GlassPatchApiKind::Fill;
                return true;
            }
            if (Ci(api, L"gdi32!PatBlt"))
            {
                ohk = GlassCore::Root::OHK_PATBLT;
                kind = GlassShared::GlassPatchApiKind::Fill;
                return true;
            }
            if (Ci(api, L"gdi32!ExtTextOutW"))
            {
                ohk = GlassCore::Root::OHK_EXTTEXTOUT;
                kind = GlassShared::GlassPatchApiKind::Text;
                return true;
            }
            if (Ci(api, L"user32!DrawTextW"))
            {
                ohk = GlassCore::Root::OHK_DRAWTEXT;
                kind = GlassShared::GlassPatchApiKind::Text;
                return true;
            }
            if (Ci(api, L"user32!DrawTextExW"))
            {
                ohk = GlassCore::Root::OHK_DRAWTEXTEX;
                kind = GlassShared::GlassPatchApiKind::Text;
                return true;
            }
            if (Ci(api, L"gdi32!TextOutW"))
            {
                ohk = GlassCore::Root::OHK_TEXTOUT;
                kind = GlassShared::GlassPatchApiKind::Text;
                return true;
            }
            // GradientFill живёт в msimg32; патчи могут ссылаться и как gdi32! —
            // оба имени ведут в один слот (этап 4: gdi32=msimg32).
            if (Ci(api, L"msimg32!GradientFill") || Ci(api, L"gdi32!GradientFill"))
            {
                ohk = GlassCore::Root::OHK_GRADIENTFILL;
                kind = GlassShared::GlassPatchApiKind::Fill;
                return true;
            }
            if (Ci(api, L"uxtheme!DrawThemeTextEx"))
            {
                ohk = GlassCore::Root::OHK_DELPHI_DRAWTHEMETEXTEX;
                kind = GlassShared::GlassPatchApiKind::Text;
                return true;
            }
            if (Ci(api, L"uxtheme!DrawThemeBackground"))
            {
                // Слот общий с DelphiGridTheme (Root_MyDelphiGridTheme):
                // патчевая ветка там обрабатывает режимы opaqueBlack/alphaBrush.
                ohk = GlassCore::Root::OHK_DELPHI_GRID_THEME;
                kind = GlassShared::GlassPatchApiKind::Fill;
                return true;
            }
            return false;
        }

        void* ResolveCallerModule(const GlassShared::GlassPatchCaller& caller)
        {
            // direct и stack на этапе разрешения дают одинаковый IAT-скоуп по модулю;
            // проверка глубины стека в момент вызова — будущая работа тел хуков.
            if (caller.match != GlassShared::GlassPatchCallerMatch::Direct)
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
            e.clsLower = Lower(rule.match.cls);
            e.parentLower = Lower(rule.match.parentClass);
            e.hasPopup = rule.match.hasPopup;
            e.popup = rule.match.popup;
            e.hasMask = rule.match.hasStyleMask;
            e.mask = rule.match.styleMask;
            e.hooks = rule.hooks;
            e.patchId = doc.id;
            e.ruleIndex = ruleIndex;
            e.score = GlassShared::GlassPatchRuleScore(
                global, true, !e.parentLower.empty(), e.hasPopup, e.hasMask);
        }

        // Преобразование hooks выбранного правила в ResolvedHook (общий путь
        // файлового снапшота и PatchSession preview).
        bool BuildResolvedHooks(const RuleEntry& best, HWND hwnd, std::vector<ResolvedHook>& out)
        {
            bool anyUsed = false;
            for (const auto& hook : best.hooks)
            {
                size_t ohk = 0;
                GlassShared::GlassPatchApiKind kind{};
                bool paint = false, dc = false;
                if (!MapApi(hook.api, ohk, kind, hook.session, paint, dc))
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
                rh.kind = kind;
                rh.mode = hook.mode;
                rh.api = hook.api;
                rh.alphaText = kind == GlassShared::GlassPatchApiKind::Text;
                rh.conditions = hook.conditions;
                bool duplicate = false;
                for (const auto& existing : out)
                {
                    if (existing.module == rh.module && existing.ohk == rh.ohk && existing.kind == rh.kind)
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
            const ProcessInfo info = LookupInfo(pid);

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
            const ProcessInfo info = LookupInfo(pid);

            int bestScore = -1;
            bool ambiguous = false;
            size_t bestIndex = 0;
            for (size_t i = 0; i < snapshot.rules.size(); ++i)
            {
                const auto& e = snapshot.rules[i];
                if (!Matches(e, info, rawClass, hwnd))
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
            active.push_back({ h.ohk, h.kind, h.mode, h.alphaText, h.conditions });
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

    bool GetActiveMode(HWND hwnd, size_t ohk, GlassShared::GlassPatchFillMode& mode) noexcept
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

    bool GetActiveBackgroundMode(HWND hwnd, GlassShared::GlassPatchFillMode& mode) noexcept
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
                if (h.kind == GlassShared::GlassPatchApiKind::Fill)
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
