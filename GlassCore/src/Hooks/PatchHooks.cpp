#include "CorePch.h"
#include "GlassSync.h"

#include <Hooks/PatchHooks.h>

#include <GlassPatch.h>
#include <GlassPatchMatch.h>
#include <DebugLog.h>
#include <Module/ModuleHandler.h>
#include <Hooks/RootGdiHooks.h>
#include <Hooks/PatchHookTable.h>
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
            GlassShared::GlassPatchSessionKind session = GlassShared::GlassPatchSessionKind::Paint;
            size_t ohk = 0;
            GlassShared::GlassPatchApiKind kind = GlassShared::GlassPatchApiKind::Text;
            GlassShared::GlassPatchFillMode mode = GlassShared::GlassPatchFillMode::Black;
            bool alphaText = false;
            GlassShared::GlassPatchHookConditions conditions;
        };

        GlassMutex g_snapshotMutex;
        Snapshot g_snapshot;
        bool g_loaded = false;

        GlassMutex g_infoMutex;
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

        ProcessInfo LookupInfo(DWORD pid)
        {
            {
                GlassLockGuard lock(g_infoMutex);
                const auto it = g_info.find(pid);
                if (it != g_info.end())
                    return it->second;
            }
            ProcessInfo info;
            std::wstring path;
            if (ProcessPath(pid, path))
                info.exeLower = BaseNameLower(path);
            GlassLockGuard lock(g_infoMutex);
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

        // Загрузка через центр патчей GlassCompat (этап 3): процесс не читает
        // файлы и не перечитывает каталог по mtime. Источник — только индекс
        // хоста в общей памяти, скопированный PatchStore в DoInitialize.
        // Загрузка — один раз на процесс (g_loaded).
        void LoadFromCompat()
        {
            if (g_loaded)
                return;
            g_loaded = true;
            Snapshot snapshot;
            HMODULE hCompat = GetModuleHandleW(L"GlassCompat.dll");
            if (!hCompat)
                return;
            using PfnCount = size_t(WINAPI*)();
            using PfnGetJson = size_t(WINAPI*)(size_t, char*, size_t);
            using PfnIsTemp = BOOL(WINAPI*)();
            auto pCount = reinterpret_cast<PfnCount>(GetProcAddress(hCompat, "GlassCompat_PatchCount"));
            auto pGetJson = reinterpret_cast<PfnGetJson>(GetProcAddress(hCompat, "GlassCompat_PatchGetJsonUtf8"));
            auto pIsTemp = reinterpret_cast<PfnIsTemp>(GetProcAddress(hCompat, "GlassCompat_PatchIsTemp"));
            if (!pCount || !pGetJson)
                return;
            const bool temp = pIsTemp && pIsTemp() != FALSE;
            for (size_t i = 0; i < pCount(); ++i)
            {
                const size_t need = pGetJson(i, nullptr, 0);
                if (need == 0)
                    continue;
                std::string json(need, '\0');
                if (pGetJson(i, json.data(), need) != need)
                    continue;
                json.resize(need);
                GlassShared::GlassPatchDocument doc;
                std::wstring error;
                if (!GlassShared::ParseGlassPatchJson(json, doc, &error))
                    continue;
                for (size_t r = 0; r < doc.rules.size(); ++r)
                {
                    RuleEntry e;
                    AddRule(doc, r, temp, e);
                    if (e.hooks.empty())
                        continue;
                    snapshot.rules.push_back(std::move(e));
                }
            }
            {
                GlassLockGuard lock(g_snapshotMutex);
                g_snapshot = std::move(snapshot);
            }
            {
                GlassLockGuard lock(g_infoMutex);
                g_info.clear();
            }
            DebugLog(DBG_IMPORTANT, L"[GlassCore][Patch][Hooks] loaded rules with hooks: %u",
                     static_cast<unsigned>(g_snapshot.rules.size()));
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

        bool MapApi(std::wstring_view api, size_t& ohk, bool& custom,
                    GlassShared::GlassPatchApiKind& kind,
                    GlassShared::GlassPatchSessionKind session, bool& paint, bool& dc)
        {
            paint = session == GlassShared::GlassPatchSessionKind::Paint ||
                    session == GlassShared::GlassPatchSessionKind::PostPaint;
            dc = session == GlassShared::GlassPatchSessionKind::GetDC;
            // Таблица api -> слот собирается один раз при старте
            // (PatchHookTable::Build, PatchProvider::Startup).
            PatchHookTable::PatchHookSlot slot{};
            if (!PatchHookTable::Lookup(api, slot, kind))
                return false;
            ohk = slot.index;
            custom = slot.custom;
            return true;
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
                bool custom = false;
                GlassShared::GlassPatchApiKind kind{};
                bool paint = false, dc = false;
                if (!MapApi(hook.api, ohk, custom, kind, hook.session, paint, dc))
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
                rh.session = hook.session;
                rh.custom = custom;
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

            static GlassMutex s_previewMutex;
            static std::string s_previewJson;
            static GlassShared::GlassPatchDocument s_previewDoc;
            static bool s_previewValid = false;
            static ULONGLONG s_previewTick = 0;

            std::string json = s_jsonBuffer;
            GlassShared::GlassPatchDocument doc;
            {
                GlassLockGuard lock(s_previewMutex);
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
                if (!Matches(entries[i], info, rawClass, hwnd))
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

            LoadFromCompat();
            Snapshot snapshot;
            {
                GlassLockGuard lock(g_snapshotMutex);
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

    bool ResolveHooksForSession(HWND hwnd, GlassShared::GlassPatchSessionKind session,
                                std::vector<ResolvedHook>& out) noexcept
    {
        out.clear();
        std::vector<ResolvedHook> all;
        if (!ResolveHooks(hwnd, all))
            return false;
        for (const auto& h : all)
        {
            if (h.session == session)
                out.push_back(h);
        }
        return !out.empty();
    }

    void RegisterActiveSession(HWND hwnd, GlassShared::GlassPatchSessionKind session,
                               const std::vector<ResolvedHook>& hooks) noexcept
    {
        if (!hwnd || hooks.empty())
            return;
        std::vector<ActiveHook> active;
        active.reserve(hooks.size());
        for (const auto& h : hooks)
            active.push_back({ h.session, h.ohk, h.kind, h.mode, h.alphaText, h.conditions });
        AcquireSRWLockExclusive(&g_activeLock);
        std::vector<ActiveHook>& slot = g_active[hwnd];
        slot.erase(std::remove_if(slot.begin(), slot.end(),
                                  [session](const ActiveHook& a) { return a.session == session; }),
                   slot.end());
        slot.insert(slot.end(), std::make_move_iterator(active.begin()),
                    std::make_move_iterator(active.end()));
        ReleaseSRWLockExclusive(&g_activeLock);
    }

    void UnregisterActiveSession(HWND hwnd, GlassShared::GlassPatchSessionKind session) noexcept
    {
        if (!hwnd)
            return;
        AcquireSRWLockExclusive(&g_activeLock);
        auto it = g_active.find(hwnd);
        if (it != g_active.end())
        {
            auto& slot = it->second;
            slot.erase(std::remove_if(slot.begin(), slot.end(),
                                      [session](const ActiveHook& a) { return a.session == session; }),
                       slot.end());
            if (slot.empty())
                g_active.erase(it);
        }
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
