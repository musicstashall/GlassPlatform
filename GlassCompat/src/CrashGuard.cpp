#include "CompatPch.h"
#include "CrashGuard.h"
#include "CrashGuardReentry.h"
#include "HostPidHelper.h"

#include <DebugLog.h>
#include <DbgHelp.h>
#include <GlassCrashUserStream.h>
#include <GlassPlatformTask.h>
#include <InjectProcessMap.h>
#include <cstring>
#include <cstdio>

#pragma comment(lib, "Dbghelp.lib")

#ifndef STATUS_ACCESS_VIOLATION
#define STATUS_ACCESS_VIOLATION ((DWORD)0xC0000005L)
#endif

namespace
{
    // Настройки дампов / VEH (см. CrashGuard.h). Запись — только в kCrashRegPath.
    constexpr wchar_t kBwmRegRoot[] = L"Software\\StanislavKa\\GlassPlatform";
    constexpr wchar_t kCrashRegPath[] = L"Software\\StanislavKa\\GlassPlatform\\Crashes";
    // Fallback чтения: прошлая сборка писала в корень BWM; ещё старее — Glass\CrashGuard.
    constexpr wchar_t kLegacyRegPath[] = L"Software\\Glass\\CrashGuard";
    constexpr DWORD kMaxCrashes = 3;
    // 3 минуты — окно серии падений (FILETIME, 100 нс).
    constexpr ULONGLONG kCrashWindowTicks = 3ull * 60 * 10'000'000ull;
    constexpr size_t kMaxDumpRoots = 5;
    constexpr DWORD kStowedExceptionCode = 0xC000027BUL;

    LPTOP_LEVEL_EXCEPTION_FILTER g_prevExplorerFilter = nullptr;
    PVOID g_vehFastFail = nullptr;
    bool g_vehRecordFastFail = false;
    bool g_vehRecordStowed = false;
    bool g_crashGuardInstalled = false;
    // Одна метка на процесс для VEH и UEF. НЕ thread_local: обработчик
    // исключений не имеет права фолтиться на доступе к TLS (см. заголовок).
    static GlassCompat::Detail::CrashGuardReentryState g_crashGuardReentry{};

    // Coexistence: процесс уже имеет чужой crash-guard (UEF/VEH хоста, напр.
    // VESafeGuard в CapCut). Тогда НЕ перевыставляем UEF поверх чужого и
    // ставим VEH в хвост цепочки: хозяин процесса обрабатывает первым, мы —
    // только если он вернул CONTINUE_SEARCH (наш VEH всё равно видит
    // first-chance фолты по Glass-IP). В explorer режим выключен: там мы
    // первичный guard по проекту.
    bool g_coexistenceMode = false;

    // Кэш InjectMap-слота для снапшота. Чтение shared-карты (OpenFileMapping/
    // MapViewOfFile) из VEH-контекста — лишний риск фолта внутри обработчика
    // (рекурсия дампов PhotoMaster/Taskmgr шла через TryReadSlotForPid).
    // Кэш обновляется в Install/Reassert (обычные контексты), снапшот только
    // копирует. Цена — shutdownPhase в снапшоте может отставать; для
    // диагностики приемлемо.
    Shared::InjectProcessMap::Slot g_slotCache{};
    bool g_slotCacheValid = false;

    void RefreshSlotCache() noexcept
    {
        Shared::InjectProcessMap::Slot slot{};
        if (Shared::InjectProcessMap::TryReadSlotForPid(GetCurrentProcessId(), slot))
        {
            g_slotCache = slot;
            g_slotCacheValid = true;
        }
    }

    // Sticky-гейт дампа поверх CAS-reentry: пока идёт запись дампа (и короткое
    // окно после), повторные входы VEH/UEF — в том числе вызванные фолтом
    // чужого обработчика, который нашёл нас уже после Leave(), — сразу уходят
    // в CONTINUE_SEARCH. Два независимых guard'а иначе рекурсируют друг
    // сквозь друга: наш флаг свободен, чужой стартует второй дамп внутри
    // нашего MiniDumpWriteDump.
    std::atomic<LONG> g_dumpInProgress{ 0 };
    std::atomic<unsigned long long> g_lastDumpFinishedMs{ 0 };

    [[nodiscard]] bool IsDumpRecentlyActive() noexcept
    {
        if (g_dumpInProgress.load(std::memory_order_relaxed) != 0)
            return true;
        const auto finished = g_lastDumpFinishedMs.load(std::memory_order_relaxed);
        if (finished == 0)
            return false;
        const auto nowMs = GetTickCount64();
        return nowMs >= finished && (nowMs - finished) < 2000ull;
    }

    // Release-safe, allocation-free ring: sequence, event and time are published as one atomic word.
    std::atomic<std::uint32_t> g_breadcrumbSequence{ 0 };
    std::atomic<std::uint64_t> g_breadcrumbs[Shared::CrashUserStream::kBreadcrumbCapacity]{};

    void RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbEvent event) noexcept
    {
        const auto seq = g_breadcrumbSequence.fetch_add(1u, std::memory_order_relaxed) + 1u;
        const auto seconds = static_cast<std::uint32_t>((GetTickCount64() / 1000ull) & 0xFFFFFFu);
        const auto packed = (static_cast<std::uint32_t>(event) << 24) | seconds;
        g_breadcrumbs[(seq - 1u) % Shared::CrashUserStream::kBreadcrumbCapacity].store(
            (static_cast<std::uint64_t>(seq) << 32) | packed, std::memory_order_relaxed);
    }

    void CopyBreadcrumbs(Shared::CrashUserStream::GlassCrashSnapshotV1& snapshot) noexcept
    {
        const auto seq = g_breadcrumbSequence.load(std::memory_order_relaxed);
        snapshot.breadcrumbSequence = seq;
        snapshot.breadcrumbFlags = seq > Shared::CrashUserStream::kBreadcrumbCapacity
            ? Shared::CrashUserStream::kBreadcrumbTruncated : 0;
        const auto count = (std::min)(seq, Shared::CrashUserStream::kBreadcrumbCapacity);
        const auto start = seq > count ? seq - count : 0;
        for (std::uint32_t i = 0; i < Shared::CrashUserStream::kBreadcrumbCapacity; ++i)
            snapshot.breadcrumbs[i] = {};
        for (std::uint32_t i = 0; i < count; ++i)
        {
            const auto expectedSequence = start + i + 1u;
            const auto entry = g_breadcrumbs[(expectedSequence - 1u) % Shared::CrashUserStream::kBreadcrumbCapacity]
                .load(std::memory_order_relaxed);
            if (static_cast<std::uint32_t>(entry >> 32) != expectedSequence)
                continue; // A concurrent writer reserved this slot but has not published it yet.
            const auto packed = static_cast<std::uint32_t>(entry);
            snapshot.breadcrumbs[i].event = packed >> 24;
            snapshot.breadcrumbs[i].uptimeSeconds = packed & 0xFFFFFFu;
        }
    }

    [[nodiscard]] unsigned ClassifyGlassModule(HMODULE mod) noexcept
    {
        if (!mod)
            return 0;
        wchar_t path[MAX_PATH]{};
        if (!GetModuleFileNameW(mod, path, MAX_PATH))
            return 0;
        const wchar_t* base = path;
        for (const wchar_t* p = path; *p; ++p)
        {
            if (*p == L'\\' || *p == L'/')
                base = p + 1;
        }
        if (_wcsicmp(base, L"GlassCompat.dll") == 0)
            return Shared::CrashUserStream::GlassModCompat;
        if (_wcsicmp(base, L"GlassCore.dll") == 0)
            return Shared::CrashUserStream::GlassModCore;
        if (_wcsicmp(base, L"WndCompat.dll") == 0)
            return Shared::CrashUserStream::GlassModWnd;
        if (_wcsicmp(base, L"ExplorerCompat.dll") == 0)
            return Shared::CrashUserStream::GlassModExplorer;
        if (_wcsicmp(base, L"TaskbarCompat.dll") == 0)
            return Shared::CrashUserStream::GlassModTaskbar;
        if (_wcsicmp(base, L"UICompat.dll") == 0)
            return Shared::CrashUserStream::GlassModUiCompat;
        if (_wcsnicmp(base, L"Glass", 5) == 0 || _wcsnicmp(base, L"WndCompat", 9) == 0)
            return Shared::CrashUserStream::GlassModOther;
        return 0;
    }

    [[nodiscard]] unsigned ProbeLoadedGlassModules() noexcept
    {
        unsigned glassLoaded = 0;
        if (GetModuleHandleW(L"GlassCompat.dll"))
            glassLoaded |= Shared::CrashUserStream::GlassModCompat;
        if (GetModuleHandleW(L"GlassCore.dll"))
            glassLoaded |= Shared::CrashUserStream::GlassModCore;
        if (GetModuleHandleW(L"WndCompat.dll"))
            glassLoaded |= Shared::CrashUserStream::GlassModWnd;
        if (GetModuleHandleW(L"ExplorerCompat.dll"))
            glassLoaded |= Shared::CrashUserStream::GlassModExplorer;
        if (GetModuleHandleW(L"TaskbarCompat.dll"))
            glassLoaded |= Shared::CrashUserStream::GlassModTaskbar;
        if (GetModuleHandleW(L"UICompat.dll"))
            glassLoaded |= Shared::CrashUserStream::GlassModUiCompat;
        return glassLoaded;
    }

    void LogFaultingModuleProbe(EXCEPTION_POINTERS* info, const char* where) noexcept
    {
        if (!info || !info->ExceptionRecord)
            return;

        const DWORD code = static_cast<DWORD>(info->ExceptionRecord->ExceptionCode);

        if (code != STATUS_ACCESS_VIOLATION && code != 0xC0000409UL && code != 0xC0000374UL
            && code != kStowedExceptionCode)
            return;

        void* const faultIp = info->ExceptionRecord->ExceptionAddress;
        HMODULE faultMod = nullptr;
        (void)GetModuleHandleExW(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            reinterpret_cast<LPCWSTR>(faultIp),
            &faultMod);

        wchar_t faultName[MAX_PATH]{};
        if (faultMod)
            GetModuleFileNameW(faultMod, faultName, MAX_PATH);
        else
            wcscpy_s(faultName, L"<unknown>");

        const wchar_t* faultBase = faultName;
        for (const wchar_t* p = faultName; *p; ++p)
        {
            if (*p == L'\\' || *p == L'/')
                faultBase = p + 1;
        }

        const unsigned glassLoaded = ProbeLoadedGlassModules();

        const unsigned faultGlass = ClassifyGlassModule(faultMod);

        DebugLog(
            DBG_CRITICAL,
            L"[GlassCompat][CrashGuard] FAULT probe: code=0x%08X ip=0x%p module=%s "
            L"faultGlass=0x%X glassLoaded=0x%X where=%hs",
            code,
            faultIp,
            faultBase,
            faultGlass,
            glassLoaded,
            where);
    }

    [[nodiscard]] bool ReadRegDword(HKEY hKey, const wchar_t* valueName, DWORD& out, DWORD defaultVal) noexcept
    {
        DWORD v = defaultVal;
        DWORD cb = sizeof(v);
        if (RegGetValueW(hKey, nullptr, valueName, RRF_RT_REG_DWORD, nullptr, &v, &cb) != ERROR_SUCCESS)
        {
            out = defaultVal;
            return false;
        }
        out = v;
        return true;
    }

    // Только …\Crashes и Glass\CrashGuard. Корень GlassPlatform не трогаем: там десятки чужих DWORD
    // (меню host UI, Root…) — одноимённый EnableMiniDump=0 отключал бы дампы, не доходя до legacy.
    [[nodiscard]] bool ReadRegDwordCrashSettingsThenLegacy(
        const wchar_t* valueName, DWORD& out, DWORD defaultVal) noexcept
    {
        auto tryPath = [&](const wchar_t* path) noexcept -> bool {
            HKEY hKey;
            if (RegOpenKeyExW(HKEY_CURRENT_USER, path, 0, KEY_READ, &hKey) != ERROR_SUCCESS)
                return false;
            DWORD v = defaultVal;
            DWORD cb = sizeof(v);
            const LSTATUS st = RegGetValueW(hKey, nullptr, valueName, RRF_RT_REG_DWORD, nullptr, &v, &cb);
            RegCloseKey(hKey);
            if (st != ERROR_SUCCESS)
                return false;
            out = v;
            return true;
        };

        if (tryPath(kCrashRegPath))
            return true;
        if (tryPath(kLegacyRegPath))
            return true;
        out = defaultVal;
        return false;
    }

    [[nodiscard]] bool IsMiniDumpEnabled() noexcept
    {
        DWORD v = 1;
        (void)ReadRegDwordCrashSettingsThenLegacy(L"EnableMiniDump", v, 1);
        return v != 0;
    }

    [[nodiscard]] bool IsMiniDumpFullMemory() noexcept
    {
        DWORD v = 0;
        (void)ReadRegDwordCrashSettingsThenLegacy(L"MiniDumpWithFullMemory", v, 0);
        return v != 0;
    }

    void DbgDumpLine(const wchar_t* text) noexcept
    {
        OutputDebugStringW(text);
    }

    // Создаёт цепочку каталогов для уже развёрнутого полного пути (без %VAR%).
    [[nodiscard]] bool CreateDirectoryTreeExpanded(const wchar_t* expandedPath) noexcept
    {
        if (!expandedPath || !expandedPath[0])
            return false;

        wchar_t buf[MAX_PATH * 2]{};
        if (wcslen(expandedPath) >= std::size(buf))
            return false;
        wcscpy_s(buf, expandedPath);

        for (wchar_t* p = buf; *p; ++p)
        {
            if (*p == L'\\' && p != buf)
            {
                *p = 0;
                (void)CreateDirectoryW(buf, nullptr);
                *p = L'\\';
            }
        }
        (void)CreateDirectoryW(buf, nullptr);
        return true;
    }

    [[nodiscard]] bool ExpandEnvAndCreateTree(const wchar_t* tpl, wchar_t* outDir, size_t outDirChars) noexcept
    {
        if (!tpl || !outDir || outDirChars < 8)
            return false;
        outDir[0] = 0;
        wchar_t expanded[MAX_PATH * 2]{};
        const DWORD cchBuf = static_cast<DWORD>(std::size(expanded) / sizeof(expanded[0]));
        const DWORD n = ExpandEnvironmentStringsW(tpl, expanded, cchBuf);
        if (n == 0)
            return false;
        // Успех: n — длина результата **включая** нуль; если n > cchBuf, буфер мал и строка обрезана.
        if (n > cchBuf)
            return false;
        if (!expanded[0])
            return false;
        if (!CreateDirectoryTreeExpanded(expanded))
            return false;
        wcsncpy_s(outDir, outDirChars, expanded, _TRUNCATE);
        return outDir[0] != 0;
    }

    // Не полагаться только на %VAR% — в раннем DllMain часть процессов даёт пустой блок.
    [[nodiscard]] bool BuildAndCreateDefaultDumpFolder(wchar_t* out, size_t outCch) noexcept
    {
        if (!out || outCch < 32)
            return false;
        out[0] = 0;
        const DWORD n = GetEnvironmentVariableW(L"LOCALAPPDATA", out, static_cast<DWORD>(outCch));
        if (n == 0 || n >= outCch)
        {
            wchar_t profile[MAX_PATH * 2]{};
            const DWORD np = GetEnvironmentVariableW(L"USERPROFILE", profile, static_cast<DWORD>(std::size(profile)));
            if (np == 0 || np >= std::size(profile))
                return false;
            if (swprintf_s(out, outCch, L"%s\\AppData\\Local", profile) < 0)
                return false;
        }
        if (wcscat_s(out, outCch, L"\\GlassPlatform\\Crashes") != 0)
            return false;
        return CreateDirectoryTreeExpanded(out);
    }

    [[nodiscard]] bool TryReadDumpFolderFromRegistryPath(const wchar_t* regPath, wchar_t* outDir, size_t outDirChars) noexcept
    {
        if (!regPath || !outDir || outDirChars < 8)
            return false;
        outDir[0] = 0;

        HKEY hKey;
        if (RegOpenKeyExW(HKEY_CURRENT_USER, regPath, 0, KEY_READ, &hKey) != ERROR_SUCCESS)
            return false;

        wchar_t raw[1024]{};
        DWORD cb = sizeof(raw);
        DWORD type = 0;
        const LSTATUS st = RegGetValueW(
            hKey,
            nullptr,
            L"DumpFolder",
            RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ,
            &type,
            raw,
            &cb);
        RegCloseKey(hKey);
        if (st != ERROR_SUCCESS || cb < sizeof(wchar_t) || raw[0] == 0)
            return false;

        const DWORD cchOut = static_cast<DWORD>(outDirChars);
        const DWORD nex = ExpandEnvironmentStringsW(raw, outDir, cchOut);
        if (nex == 0 || nex > cchOut)
            return false;
        if (!outDir[0])
            return false;

        return CreateDirectoryTreeExpanded(outDir);
    }

    // DumpFolder (REG_SZ / REG_EXPAND_SZ) — свой каталог первым приоритетом.
    [[nodiscard]] bool TryReadRegistryDumpRoot(wchar_t* outDir, size_t outDirChars) noexcept
    {
        return TryReadDumpFolderFromRegistryPath(kCrashRegPath, outDir, outDirChars) ||
            TryReadDumpFolderFromRegistryPath(kBwmRegRoot, outDir, outDirChars) ||
            TryReadDumpFolderFromRegistryPath(kLegacyRegPath, outDir, outDirChars);
    }

    [[nodiscard]] bool GetCurrentExeBaseName(wchar_t* buf, size_t bufChars) noexcept
    {
        if (!buf || bufChars < 8)
            return false;
        buf[0] = 0;
        wchar_t path[MAX_PATH]{};
        if (!GetModuleFileNameW(nullptr, path, MAX_PATH))
            return false;
        const wchar_t* slash = wcsrchr(path, L'\\');
        const wchar_t* base = slash ? slash + 1 : path;
        wcsncpy_s(buf, bufChars, base, _TRUNCATE);
        for (wchar_t* p = buf; *p; ++p)
        {
            if (*p == L'<' || *p == L'>' || *p == L':' || *p == L'\"' || *p == L'/' || *p == L'\\' ||
                *p == L'|' || *p == L'?' || *p == L'*')
                *p = L'_';
        }
        if (buf[0] == 0)
            wcscpy_s(buf, bufChars, L"process");
        return true;
    }

    [[nodiscard]] bool IsCurrentProcessExplorer() noexcept
    {
        wchar_t base[MAX_PATH]{};
        if (!GetCurrentExeBaseName(base, sizeof(base) / sizeof(base[0])))
            return false;
        return _wcsicmp(base, L"explorer.exe") == 0;
    }

    void ProbeNamedEventFlag(
        const wchar_t* eventName,
        std::uint32_t openBit,
        std::uint32_t signaledBit,
        std::uint32_t& flags) noexcept
    {
        if (!eventName || !eventName[0])
            return;
        HANDLE h = OpenEventW(SYNCHRONIZE, FALSE, eventName);
        if (!h)
            return;
        flags |= openBit;
        if (WaitForSingleObject(h, 0) == WAIT_OBJECT_0)
            flags |= signaledBit;
        CloseHandle(h);
    }

    void BuildCrashSnapshot(
        EXCEPTION_POINTERS* info,
        std::uint32_t captureSite,
        Shared::CrashUserStream::GlassCrashSnapshotV1& out) noexcept
    {
        out = {};
        out.magic = Shared::CrashUserStream::kMagic;
        out.version = Shared::CrashUserStream::kVersion;
        out.structSize = sizeof(out);
#if defined(_WIN64)
        out.archBits = 64u;
#else
        out.archBits = 32u;
#endif
        const DWORD pid = GetCurrentProcessId();
        out.pid = pid;
        out.tid = GetCurrentThreadId();
        out.captureSite = captureSite;

        FILETIME nowFt{};
        GetSystemTimeAsFileTime(&nowFt);
        std::memcpy(&out.fileTimeUtc, &nowFt, sizeof(out.fileTimeUtc));

        void* faultIp = nullptr;
        if (info && info->ExceptionRecord)
        {
            out.exceptionCode = static_cast<std::uint32_t>(info->ExceptionRecord->ExceptionCode);
            faultIp = info->ExceptionRecord->ExceptionAddress;
            out.exceptionAddress = reinterpret_cast<std::uintptr_t>(faultIp);
        }

        HMODULE faultMod = nullptr;
        if (faultIp)
        {
            (void)GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                reinterpret_cast<LPCWSTR>(faultIp),
                &faultMod);
        }

        out.faultGlassMask = ClassifyGlassModule(faultMod);
        out.glassLoadedMask = ProbeLoadedGlassModules();

        if (faultMod)
        {
            wchar_t path[MAX_PATH]{};
            if (GetModuleFileNameW(faultMod, path, MAX_PATH))
            {
                const wchar_t* base = path;
                for (const wchar_t* p = path; *p; ++p)
                {
                    if (*p == L'\\' || *p == L'/')
                        base = p + 1;
                }
                (void)WideCharToMultiByte(
                    CP_UTF8, 0, base, -1, out.faultModuleName, static_cast<int>(sizeof(out.faultModuleName)), nullptr, nullptr);
                out.faultModuleName[sizeof(out.faultModuleName) - 1] = '\0';
            }
        }

        out.hostPid = ReadHostPid();

        std::uint32_t eventFlags = 0;
        ProbeNamedEventFlag(
            kStopEventName,
            Shared::CrashUserStream::EventStopOpen,
            Shared::CrashUserStream::EventStopSignaled,
            eventFlags);
        ProbeNamedEventFlag(
            GlassShared::GlassPlatformTask::kHostShutdownEventName,
            Shared::CrashUserStream::EventHostShutdownOpen,
            Shared::CrashUserStream::EventHostShutdownSignaled,
            eventFlags);

        wchar_t unloadEventName[96]{};
        Shared::InjectProcessMap::FormatUnloadRequestName(unloadEventName, std::size(unloadEventName), pid);
        ProbeNamedEventFlag(
            unloadEventName,
            Shared::CrashUserStream::EventUnloadRequestOpen,
            Shared::CrashUserStream::EventUnloadRequestSignaled,
            eventFlags);

        const bool explorer = IsCurrentProcessExplorer();
        if (explorer)
        {
            eventFlags |= Shared::CrashUserStream::EventIsExplorer;
            out.explorerCrashSeriesCount = GlassCompat::ReadExplorerCrashSeriesCount();
        }

        Shared::InjectProcessMap::Slot slot{};
        bool haveSlot = false;
        if (g_slotCacheValid)
        {
            slot = g_slotCache;
            haveSlot = true;
        }
        else if (Shared::InjectProcessMap::TryReadSlotForPid(pid, slot))
        {
            // Ленивый первый раз (краш до первого Reassert): заполняем кэш,
            // дальше только он. Вызов всё ещё внутри SEH-обёртки VEH/UEF.
            haveSlot = true;
            g_slotCache = slot;
            g_slotCacheValid = true;
        }
        if (haveSlot)
        {
            eventFlags |= Shared::CrashUserStream::EventInjectSlotFound;
            out.slotKind = static_cast<std::uint32_t>(slot.kind);
            out.slotPath = static_cast<std::uint32_t>(slot.path);
            out.slotState = static_cast<std::uint32_t>(slot.state);
            out.slotModuleBits = slot.moduleBits;
            out.slotUnloadResult = slot.unloadResult;
            out.slotDiagFlags = slot.diagFlags;
            out.slotDiagLifecycle = slot.diagLifecycle;
            out.slotShutdownPhase = slot.shutdownPhase;
            out.slotSubclassWindowTotal = slot.subclassWindowTotal;
            out.slotSubclassKindMask = slot.subclassKindMask;
        }

        out.eventFlags = eventFlags;
        RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbSnapshotBuilt);
        CopyBreadcrumbs(out);
    }

    [[nodiscard]] bool InvokeMiniDumpWriteDump(
        DWORD pid,
        HANDLE hFile,
        MINIDUMP_TYPE dtype,
        MINIDUMP_EXCEPTION_INFORMATION* mei,
        MINIDUMP_USER_STREAM_INFORMATION* userStream) noexcept
    {
        return MiniDumpWriteDump(GetCurrentProcess(), pid, hFile, dtype, mei, userStream, nullptr) != FALSE;
    }

    // Несколько корней и понижение типа дампа — повышают шанс записи при нехватке места / сбое dbghelp.
    void TryWriteProcessMiniDumpImpl(EXCEPTION_POINTERS* info, std::uint32_t captureSite) noexcept
    {
        if (!info)
            return;

        // Один сбой часто проходит через VEH и UEF подряд — без паузы получаются дублирующие .dmp.
        static std::atomic<unsigned long long> s_lastSuccessfulDumpMs64{};
        const unsigned long long nowMs = GetTickCount64();
        const unsigned long long lastOk = s_lastSuccessfulDumpMs64.load(std::memory_order_relaxed);
        constexpr unsigned long long kMinMsBetweenOkDumps = 2000ull;
        if (lastOk != 0 && nowMs >= lastOk && (nowMs - lastOk) < kMinMsBetweenOkDumps)
        {
            RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbDumpThrottled);
            DebugLog(
                DBG_NORMAL,
                L"[GlassCompat][CrashGuard] MiniDump пропущен: после успешного дампа прошло < %llu мс",
                static_cast<unsigned long long>(kMinMsBetweenOkDumps));
            return;
        }

        wchar_t exeBase[MAX_PATH]{};
        if (!GetCurrentExeBaseName(exeBase, sizeof(exeBase) / sizeof(exeBase[0])))
            wcscpy_s(exeBase, L"process");

        const DWORD pid = GetCurrentProcessId();

        wchar_t roots[kMaxDumpRoots][MAX_PATH * 2]{};
        size_t rootCount = 0;

        if (TryReadRegistryDumpRoot(roots[rootCount], std::size(roots[0])))
            ++rootCount;

        static constexpr const wchar_t* kFallbackTemplates[] = {
            L"%LOCALAPPDATA%\\GlassPlatform\\Crashes",
            L"%TEMP%\\GlassPlatformCrashes",
        };

        for (const wchar_t* tpl : kFallbackTemplates)
        {
            if (rootCount >= kMaxDumpRoots)
                break;
            if (ExpandEnvAndCreateTree(tpl, roots[rootCount], std::size(roots[0])))
                ++rootCount;
        }

        if (rootCount == 0)
        {
            RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbDumpFailed);
            DbgDumpLine(L"[GlassCompat][CrashGuard] MiniDump: не удалось подготовить ни одного каталога для дампа\n");
            return;
        }

        const bool wantFull = IsMiniDumpFullMemory();

        MINIDUMP_EXCEPTION_INFORMATION mei{};
        mei.ThreadId = GetCurrentThreadId();
        mei.ExceptionPointers = info;

        const MINIDUMP_TYPE tier1 = static_cast<MINIDUMP_TYPE>(
            MiniDumpWithThreadInfo | MiniDumpWithUnloadedModules |
            (wantFull ? MiniDumpWithFullMemory : MiniDumpWithoutOptionalData));
        const MINIDUMP_TYPE tier2 =
            static_cast<MINIDUMP_TYPE>(MiniDumpWithThreadInfo | MiniDumpWithUnloadedModules);
        const MINIDUMP_TYPE tier3 = MiniDumpNormal;
        const MINIDUMP_TYPE attempts[] = { tier1, tier2, tier3 };

        Shared::CrashUserStream::GlassCrashSnapshotV1 snapshot{};
        BuildCrashSnapshot(info, captureSite, snapshot);
        MINIDUMP_USER_STREAM userStreamEntry{};
        userStreamEntry.Type = Shared::CrashUserStream::kStreamType;
        userStreamEntry.BufferSize = sizeof(snapshot);
        userStreamEntry.Buffer = &snapshot;
        MINIDUMP_USER_STREAM_INFORMATION userStreamInfo{};
        userStreamInfo.UserStreamCount = 1;
        userStreamInfo.UserStreamArray = &userStreamEntry;

        const DWORD exCode = info->ExceptionRecord
            ? static_cast<DWORD>(info->ExceptionRecord->ExceptionCode)
            : 0;

        for (size_t ri = 0; ri < rootCount; ++ri)
        {
            // Формат как у WER LocalDumps: {exe}.{pid}.dmp (дата — в метаданных ФС).
            wchar_t path[MAX_PATH * 4]{};
            swprintf_s(
                path,
                L"%s\\%s.%u.dmp",
                roots[ri],
                exeBase,
                static_cast<unsigned>(pid));

            const int kClientPtrPasses = (exCode == kStowedExceptionCode) ? 2 : 1;

            for (int pass = 0; pass < kClientPtrPasses; ++pass)
            {
                mei.ClientPointers = (pass == 1) ? TRUE : FALSE;

                for (size_t attemptIdx = 0; attemptIdx < std::size(attempts); ++attemptIdx)
                {
                    const MINIDUMP_TYPE dtype = attempts[attemptIdx];
                    snapshot.dumpTier = static_cast<std::uint32_t>(attemptIdx + 1);
                    snapshot.dumpTypeFlags = static_cast<std::uint32_t>(dtype);
                    RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbDumpAttempt);
                    CopyBreadcrumbs(snapshot);
                    // Последняя попытка (tier3 / MiniDumpNormal) — ещё раз без UserStream, если dbghelp его отклонил.
                    const bool tryWithAndWithoutStream = (attemptIdx + 1 == std::size(attempts));
                    for (int streamPass = 0; streamPass < (tryWithAndWithoutStream ? 2 : 1); ++streamPass)
                    {
                        MINIDUMP_USER_STREAM_INFORMATION* const usi =
                            (streamPass == 0) ? &userStreamInfo : nullptr;

                        HANDLE hFile = CreateFileW(
                            path,
                            GENERIC_READ | GENERIC_WRITE,
                            FILE_SHARE_READ,
                            nullptr,
                            CREATE_ALWAYS,
                            FILE_ATTRIBUTE_NORMAL,
                            nullptr);
                        if (hFile == INVALID_HANDLE_VALUE)
                        {
                            RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbDumpFailed);
                            wchar_t line[512]{};
                            swprintf_s(
                                line,
                                L"[GlassCompat][CrashGuard] CreateFile дампа не удалось: le=%lu path=%s\n",
                                GetLastError(),
                                path);
                            DbgDumpLine(line);
                            goto next_pass;
                        }

                        const bool ok = InvokeMiniDumpWriteDump(pid, hFile, dtype, &mei, usi);
                        const DWORD gle = ok ? 0 : GetLastError();
                        CloseHandle(hFile);

                        if (ok)
                        {
                            RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbDumpWritten);
                            s_lastSuccessfulDumpMs64.store(GetTickCount64(), std::memory_order_relaxed);
                            wchar_t line[MAX_PATH * 4 + 160]{};
                            swprintf_s(
                                line,
                                L"[GlassCompat][CrashGuard] MiniDump OK: %s (dtype=%u pass=%d clientPtr=%d ustream=%d)\n",
                                path,
                                static_cast<unsigned>(dtype),
                                pass,
                                mei.ClientPointers ? 1 : 0,
                                usi ? 1 : 0);
                            DbgDumpLine(line);
                            DebugLog(
                                DBG_IMPORTANT,
                                L"[GlassCompat][CrashGuard] MiniDump записан: %s",
                                path);
                            return;
                        }

                        RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbDumpFailed);
                        (void)DeleteFileW(path);

                        wchar_t err[320]{};
                        swprintf_s(
                            err,
                            L"[GlassCompat][CrashGuard] MiniDump fail: gle=%lu dtype=%u pass=%d ustream=%d path=%s\n",
                            gle,
                            static_cast<unsigned>(dtype),
                            pass,
                            usi ? 1 : 0,
                            path);
                        DbgDumpLine(err);
                    }
                }
                next_pass:;
            }
        }

        DbgDumpLine(
            L"[GlassCompat][CrashGuard] MiniDump: все каталоги и уровни типа дампа исчерпаны\n");
        DebugLog(DBG_ERROR, L"[GlassCompat][CrashGuard] MiniDump: все попытки записи неудачны (см. OutputDebugString)");
    }

    // Sticky-обёртка: один активный дамп на процесс + окно 2 с после него
    // (см. IsDumpRecentlyActive). Сброс — на всех путях через RAII-страж.
    void TryWriteProcessMiniDump(EXCEPTION_POINTERS* info, std::uint32_t captureSite) noexcept
    {
        if (g_dumpInProgress.exchange(1, std::memory_order_acq_rel) != 0)
        {
            RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbDumpThrottled);
            return;
        }
        struct DumpActiveGuard
        {
            ~DumpActiveGuard() noexcept
            {
                g_lastDumpFinishedMs.store(GetTickCount64(), std::memory_order_relaxed);
                g_dumpInProgress.store(0, std::memory_order_release);
            }
        } dumpGuard;
        TryWriteProcessMiniDumpImpl(info, captureSite);
    }

    [[nodiscard]] bool RecordExplorerCrashAndIsOverThreshold() noexcept
    {
        FILETIME nowFt{};
        GetSystemTimeAsFileTime(&nowFt);
        ULONGLONG now = 0;
        memcpy(&now, &nowFt, sizeof(now));

        HKEY hKey;
        if (RegCreateKeyExW(HKEY_CURRENT_USER, kCrashRegPath, 0, nullptr, 0,
                KEY_READ | KEY_WRITE, nullptr, &hKey, nullptr) != ERROR_SUCCESS)
            return false;

        DWORD count = 0;
        DWORD cb = sizeof(count);
        (void)RegGetValueW(hKey, nullptr, L"GlassCrashSeriesCount", RRF_RT_REG_DWORD, nullptr, &count, &cb);

        FILETIME lastFt{};
        cb = sizeof(lastFt);
        const LSTATUS lrLast = RegGetValueW(
            hKey, nullptr, L"GlassCrashSeriesLastTime", RRF_RT_REG_BINARY, nullptr, &lastFt, &cb);
        ULONGLONG last = 0;
        if (lrLast == ERROR_SUCCESS && cb == sizeof(lastFt))
            memcpy(&last, &lastFt, sizeof(last));

        if (last == 0 || (now > last && (now - last) > kCrashWindowTicks))
            count = 0;

        ++count;
        RegSetValueExW(
            hKey,
            L"GlassCrashSeriesCount",
            0,
            REG_DWORD,
            reinterpret_cast<const BYTE*>(&count),
            sizeof(count));
        RegSetValueExW(
            hKey,
            L"GlassCrashSeriesLastTime",
            0,
            REG_BINARY,
            reinterpret_cast<const BYTE*>(&nowFt),
            sizeof(nowFt));

        RegCloseKey(hKey);

        return count >= kMaxCrashes;
    }

    // Один инкремент на процесс: VEH fast-fail и UEF не должны считать один краш дважды.
    // Диалог здесь не показываем — хост читает счётчик и решает сам.
    static void RecordExplorerCrashOnce() noexcept
    {
        if (!IsCurrentProcessExplorer())
            return;
        static LONG recorded = 0;
        if (InterlockedCompareExchange(&recorded, 1, 0) != 0)
            return;
        (void)RecordExplorerCrashAndIsOverThreshold();
    }

    [[nodiscard]] bool IsVectoredFastFailGuardEnabled() noexcept
    {
        DWORD v = 0;
        (void)ReadRegDwordCrashSettingsThenLegacy(L"EnableVectoredFastFailGuard", v, 0);
        return v != 0;
    }

    [[nodiscard]] bool IsVehStowedExceptionsEnabled() noexcept
    {
        DWORD v = 0;
        (void)ReadRegDwordCrashSettingsThenLegacy(L"EnableVehStowedExceptions", v, 0);
        return v != 0;
    }

    // DisableExplorerVehFatalDumps = 1 — отключить VEH-дампы по умолчанию в explorer.
    [[nodiscard]] bool IsExplorerVehFatalDumpsDisabled() noexcept
    {
        DWORD v = 0;
        (void)ReadRegDwordCrashSettingsThenLegacy(L"DisableExplorerVehFatalDumps", v, 0);
        return v != 0;
    }

    /// Служебные исключения ntdll, которые не являются падениями процесса.
    static bool IsDebugPrintException(DWORD code) noexcept
    {
        return code == 0x40010006UL   // DBG_PRINTEXCEPTION_C
            || code == 0x4001000AUL   // DBG_PRINTEXCEPTION_WIDE_C
            || code == 0x406D1388UL;  // MS_VC_EXCEPTION (имя потока)
    }

    // Первый шанс: многие краши WinUI не доходят до UEF — пишем дамп здесь (explorer по умолчанию).
    LONG GlassVectoredDumpHandlerImpl(EXCEPTION_POINTERS* info) noexcept
    {
        if (!info || !info->ExceptionRecord)
            return EXCEPTION_CONTINUE_SEARCH;

        const DWORD code = static_cast<DWORD>(info->ExceptionRecord->ExceptionCode);
        const bool explorer = IsCurrentProcessExplorer();

        // R12c: 0x40010006 (DBG_PRINTEXCEPTION_C) и 0x4001000A (DBG_PRINTEXCEPTION_WIDE_C) —
        // не падения, а транспорт OutputDebugString: ntdll::RaiseException с этими кодами.
        // В прогоне 14 они дали 72 ложных `crash_seen` и забили общий лог. Отсекаем до всех
        // логов и проб модуля; 0x406D1388 (имя потока) — тот же класс служебных исключений.
        if (IsDebugPrintException(code))
            return EXCEPTION_CONTINUE_SEARCH;

        // AutoIt/JIT: first-chance AV вне Glass — без DebugLog/MiniDump (VEH+лог вешали UI).
        if (!explorer && code == STATUS_ACCESS_VIOLATION)
        {
            void* const faultIp = info->ExceptionRecord->ExceptionAddress;
            HMODULE faultMod = nullptr;
            (void)GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                reinterpret_cast<LPCWSTR>(faultIp),
                &faultMod);
            if (ClassifyGlassModule(faultMod) == 0)
                return EXCEPTION_CONTINUE_SEARCH;
        }

        RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbVehEntered);
        LogFaultingModuleProbe(info, "VEH");

        // abort / stowed fail-fast не доходят до UEF. Считаем их здесь, один раз на процесс.
        if (explorer && (code == 0xC0000409UL || code == kStowedExceptionCode))
            RecordExplorerCrashOnce();

        bool wantDump = false;
        if (explorer && IsMiniDumpEnabled() && !IsExplorerVehFatalDumpsDisabled())
        {
            if (code == STATUS_ACCESS_VIOLATION || code == 0xC0000409UL || code == 0xC0000374UL ||
                code == kStowedExceptionCode)
                wantDump = true;
        }
        // Не-explorer: AV-дамп только Glass IP (non-Glass уже early-return). Fast-fail/heap — редко.
        if (!explorer && IsMiniDumpEnabled())
        {
            if (code == 0xC0000409UL || code == 0xC0000374UL || code == STATUS_ACCESS_VIOLATION)
                wantDump = true;
        }
        if (g_vehRecordFastFail && (code == 0xC0000409UL || code == 0xC0000374UL))
            wantDump = true;
        if (g_vehRecordStowed && code == kStowedExceptionCode)
            wantDump = true;

        if (!wantDump)
            return EXCEPTION_CONTINUE_SEARCH;

        if (IsMiniDumpEnabled())
        {
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCompat][CrashGuard] VEH первый шанс → дамп: code=0x%08X tid=%u explorer=%d",
                code,
                static_cast<unsigned>(GetCurrentThreadId()),
                explorer ? 1 : 0);
            TryWriteProcessMiniDump(info, Shared::CrashUserStream::CaptureSiteVeh);
        }

        return EXCEPTION_CONTINUE_SEARCH;
    }

    LONG NTAPI GlassVectoredDumpHandler(EXCEPTION_POINTERS* info) noexcept
    {
        LONG result = EXCEPTION_CONTINUE_SEARCH;
        if (IsDumpRecentlyActive())
        {
            RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbReentryBlocked);
            return result;
        }
        bool entered = false;
        __try
        {
            entered = g_crashGuardReentry.TryEnter();
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            // Вход в обработчик не должен фолтиться наружу: исключение здесь
            // уходит на повторный dispatch и зацикливает VEH (дамп 98264).
            RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbGuardException);
        }
        if (!entered)
        {
            RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbReentryBlocked);
            return result;
        }

        __try
        {
            result = GlassVectoredDumpHandlerImpl(info);
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbGuardException);
            // Не заменяем исходное исключение сбоем собственной диагностики.
        }
        g_crashGuardReentry.Leave();
        return result;
    }

    void RunExplorerCrashGuardDiagnostics(EXCEPTION_POINTERS* info) noexcept
    {
        RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbUefEntered);
        // R12b: последний шанс — единственная точка, где падение точно состоялось.
        LogFaultingModuleProbe(info, "UEF");
        // Сначала дамп — пока контекст гарантированно доступен.
        if (IsMiniDumpEnabled())
            TryWriteProcessMiniDump(info, Shared::CrashUserStream::CaptureSiteUef);

        // Счётчик для хоста. Диалог в умирающем Explorer не показываем: кнопки не нажимаются.
        RecordExplorerCrashOnce();
    }

    LONG NTAPI ExplorerCrashGuardFilter(EXCEPTION_POINTERS* info) noexcept
    {
        if (IsDumpRecentlyActive())
        {
            RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbReentryBlocked);
            const auto previous = g_prevExplorerFilter;
            if (previous && previous != ExplorerCrashGuardFilter)
            {
                // Чужой фильтр под SEH: его фолт не должен возвращать нас в
                // этот же UEF повторно (цикл чужих guard'ов).
                LONG prevResult = EXCEPTION_CONTINUE_SEARCH;
                __try
                {
                    prevResult = previous(info);
                }
                __except (EXCEPTION_EXECUTE_HANDLER)
                {
                    RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbGuardException);
                }
                return prevResult;
            }
            return EXCEPTION_CONTINUE_SEARCH;
        }
        bool entered = false;
        __try
        {
            entered = g_crashGuardReentry.TryEnter();
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbGuardException);
        }
        if (!entered)
        {
            RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbReentryBlocked);
            return EXCEPTION_CONTINUE_SEARCH;
        }

        LONG result = EXCEPTION_CONTINUE_SEARCH;
        __try
        {
            __try
            {
                RunExplorerCrashGuardDiagnostics(info);
            }
            __except (EXCEPTION_EXECUTE_HANDLER)
            {
                RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbGuardException);
                // Чужой UEF всё равно вызывается ниже с исходным контекстом.
            }

            const auto previous = g_prevExplorerFilter;
            if (previous && previous != ExplorerCrashGuardFilter)
                result = previous(info);
        }
        __finally
        {
            g_crashGuardReentry.Leave();
        }
        return result;
    }

    // При первой загрузке GlassCompat: ключ HKCU\…\GlassPlatform\Crashes и каталог по умолчанию,
    // чтобы настройки не «пропадали» из виду и дампы не отключались чужим DWORD в корне BWM.
    void EnsureCrashGuardRegistryBaseline() noexcept
    {
        HKEY hKey;
        if (RegCreateKeyExW(HKEY_CURRENT_USER, kCrashRegPath, 0, nullptr, 0,
                KEY_READ | KEY_WRITE, nullptr, &hKey, nullptr) != ERROR_SUCCESS)
            return;

        DWORD cb = 0;
        const LSTATUS stMini = RegGetValueW(
            hKey, nullptr, L"EnableMiniDump", RRF_RT_REG_DWORD, nullptr, nullptr, &cb);
        if (stMini == ERROR_FILE_NOT_FOUND)
        {
            const DWORD one = 1;
            (void)RegSetValueExW(
                hKey,
                L"EnableMiniDump",
                0,
                REG_DWORD,
                reinterpret_cast<const BYTE*>(&one),
                sizeof(one));
        }

        cb = 0;
        const LSTATUS stDump = RegGetValueW(
            hKey, nullptr, L"DumpFolder", RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ, nullptr, nullptr, &cb);
        if (stDump == ERROR_FILE_NOT_FOUND)
        {
            static constexpr wchar_t kDefaultDumpFolderTpl[] =
                L"%LOCALAPPDATA%\\GlassPlatform\\Crashes";
            (void)RegSetValueExW(
                hKey,
                L"DumpFolder",
                0,
                REG_EXPAND_SZ,
                reinterpret_cast<const BYTE*>(kDefaultDumpFolderTpl),
                static_cast<DWORD>(sizeof(kDefaultDumpFolderTpl)));
        }

        RegCloseKey(hKey);

        wchar_t dir[MAX_PATH * 2]{};
        const bool mk =
            BuildAndCreateDefaultDumpFolder(dir, std::size(dir)) ||
            (ExpandEnvAndCreateTree(L"%LOCALAPPDATA%\\GlassPlatform\\Crashes", dir, std::size(dir)) && dir[0]);
        if (mk && dir[0])
        {
            wchar_t ods[700]{};
            swprintf_s(ods, L"[GlassCompat][CrashGuard] каталог дампов (инициализация): %s\n", dir);
            OutputDebugStringW(ods);
        }
        else
        {
            OutputDebugStringW(
                L"[GlassCompat][CrashGuard] не удалось создать каталог GlassPlatform\\Crashes (см. "
                L"LOCALAPPDATA/USERPROFILE)\n");
        }
    }
    // База модуля по адресу (адрес фильтра/обработчика). Только для
    // диагностики/режима сосуществования — вызываем вне VEH.
    [[nodiscard]] bool GetModuleBaseNameFromAddress(
        const void* address, wchar_t* outBase, size_t outCch) noexcept
    {
        outBase[0] = L'\0';
        HMODULE mod = nullptr;
        if (!GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                reinterpret_cast<LPCWSTR>(address),
                &mod) || !mod)
            return false;
        wchar_t path[MAX_PATH]{};
        if (!GetModuleFileNameW(mod, path, MAX_PATH))
            return false;
        const wchar_t* base = path;
        for (const wchar_t* p = path; *p; ++p)
        {
            if (*p == L'\\' || *p == L'/')
                base = p + 1;
        }
        wcsncpy_s(outBase, outCch, base, _TRUNCATE);
        return outBase[0] != L'\0';
    }

    [[nodiscard]] bool IsSystemFilterModule(const wchar_t* base) noexcept
    {
        // Фильтры CRT/системы сдвигать можно и нужно: это не чужой guard.
        static constexpr const wchar_t* kSystemModules[] = {
            L"ntdll.dll", L"kernelbase.dll", L"kernel32.dll", L"ucrtbase.dll",
            L"msvcrt.dll", L"msvcp140.dll", L"msvcp140d.dll",
            L"vcruntime140.dll", L"vcruntime140d.dll", L"vcruntime140_1.dll",
            L"combase.dll",
        };
        for (const wchar_t* name : kSystemModules)
        {
            if (_wcsicmp(base, name) == 0)
                return true;
        }
        return false;
    }

    // Чужой guard = фильтр живёт не в нашем модуле и не в системном/CRT.
    // Владелец — главный exe приложения тоже считается чужим (его UEF).
    [[nodiscard]] bool IsForeignFilterOwner(
        const void* filter, wchar_t* outBase, size_t outCch) noexcept
    {
        outBase[0] = L'\0';
        if (!filter || filter == reinterpret_cast<const void*>(&ExplorerCrashGuardFilter))
            return false;
        if (!GetModuleBaseNameFromAddress(filter, outBase, outCch))
            return false;
        if (IsSystemFilterModule(outBase) || _wcsicmp(outBase, L"GlassCompat.dll") == 0)
            return false;
        return true;
    }

    // Известные чужие guard-модули в процессе (даже если свой UEF они ещё
    // не выставили наверх): VESafeGuard — ByteDance/CapCut.
    [[nodiscard]] bool IsKnownForeignGuardModuleLoaded() noexcept
    {
        return GetModuleHandleW(L"VESafeGuard.dll") != nullptr;
    }
} // namespace

bool GlassCompat::IsProcessCrashGuardInstalled() noexcept
{
    return g_crashGuardInstalled;
}

void GlassCompat::InstallProcessCrashGuard() noexcept
{
    if (g_crashGuardInstalled)
        return;

    (void)Shared::InjectProcessMap::TrySetDiagLifecycle(
        GetCurrentProcessId(),
        Shared::InjectProcessMap::DiagLifecycleCrashGuard,
        true);

    EnsureCrashGuardRegistryBaseline();

    g_prevExplorerFilter = SetUnhandledExceptionFilter(ExplorerCrashGuardFilter);

    // Coexistence: чужой UEF был верхним до нас или в процессе живёт известный
    // чужой guard-модуль. В explorer не применяем (мы там первичный guard).
    {
        wchar_t foreignBase[MAX_PATH]{};
        const bool foreignPrev = IsForeignFilterOwner(
            reinterpret_cast<const void*>(g_prevExplorerFilter),
            foreignBase, std::size(foreignBase));
        const bool foreignGuardLoaded = IsKnownForeignGuardModuleLoaded();
        g_coexistenceMode = !IsCurrentProcessExplorer() && (foreignPrev || foreignGuardLoaded);
        if (g_coexistenceMode)
        {
            if (foreignPrev)
            {
                // Снимаем себя с вершины: хозяин остаётся верхним UEF, мы
                // работаем VEH-хвостом. g_prevExplorerFilter обнуляем, чтобы
                // наш UEF (если его дёрнет кто-то ещё) не зациклился на чужом.
                (void)SetUnhandledExceptionFilter(g_prevExplorerFilter);
                g_prevExplorerFilter = nullptr;
            }
            wchar_t ods[512]{};
            swprintf_s(
                ods,
                L"[GlassCompat][CrashGuard] foreign crash guard detected: %s coexistence=1"
                L" (VEH tail, UEF left to host guard)\n",
                foreignBase[0] ? foreignBase : L"VESafeGuard.dll");
            OutputDebugStringW(ods);
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCompat][CrashGuard] coexistence: чужой guard=%s, VEH в хвост, UEF хозяину",
                foreignBase[0] ? foreignBase : L"VESafeGuard.dll");
        }
    }

    g_vehRecordFastFail = IsVectoredFastFailGuardEnabled();
    g_vehRecordStowed = IsVehStowedExceptionsEnabled();
    const bool explorerDefaultVeh =
        IsCurrentProcessExplorer() && IsMiniDumpEnabled() && !IsExplorerVehFatalDumpsDisabled();
    // Всегда ставим VEH: probe модуля модуля + first-chance AV dump для не-explorer (HWiNFO).
    if (!g_vehFastFail)
    {
        g_vehFastFail = AddVectoredExceptionHandler(g_coexistenceMode ? 0 : 1, GlassVectoredDumpHandler);
        wchar_t ods[320]{};
        swprintf_s(
            ods,
            L"[GlassCompat][CrashGuard] VEH дамп: установлен (explorer.def=%d EnableVectoredFastFail=%d "
            L"EnableVehStowed=%d always=1 first=%d)\n",
            explorerDefaultVeh ? 1 : 0,
            g_vehRecordFastFail ? 1 : 0,
            g_vehRecordStowed ? 1 : 0,
            g_coexistenceMode ? 0 : 1);
        OutputDebugStringW(ods);
    }

    g_crashGuardInstalled = true;
    RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbGuardInstalled);
    (void)Shared::InjectProcessMap::TrySetDiagLifecycle(
        GetCurrentProcessId(),
        Shared::InjectProcessMap::DiagLifecycleCrashGuard,
        false);
    (void)Shared::InjectProcessMap::TrySetDiagFlag(
        GetCurrentProcessId(),
        Shared::InjectProcessMap::DiagCrashGuard,
        true);
    RefreshSlotCache();
}

void GlassCompat::ReassertProcessCrashGuard() noexcept
{
    if (!g_crashGuardInstalled)
        return;

    RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbGuardReasserted);
    if (g_coexistenceMode)
    {
        // UEF не трогаем: верхний фильтр — хозяина процесса. Обновляем только
        // кэш слота и диаг-флаг.
        DebugLog(
            DBG_NORMAL,
            L"[GlassCompat][CrashGuard] coexistence: UEF оставлен чужому guard, reassert пропущен");
        RefreshSlotCache();
        (void)Shared::InjectProcessMap::TrySetDiagFlag(
            GetCurrentProcessId(),
            Shared::InjectProcessMap::DiagCrashGuard,
            true);
        return;
    }
    // После DllMain другие DLL (CRT/рантайм/инжекты) часто вызывают SetUnhandledExceptionFilter
    // и снимают нас с вершины цепочки — тогда дампы при необработанном исключении не пишутся.
    LPTOP_LEVEL_EXCEPTION_FILTER displaced = SetUnhandledExceptionFilter(ExplorerCrashGuardFilter);
    if (displaced != ExplorerCrashGuardFilter && displaced != nullptr)
        g_prevExplorerFilter = displaced;

    if (displaced != nullptr && displaced != ExplorerCrashGuardFilter)
    {
        DebugLog(
            DBG_IMPORTANT,
            L"[GlassCompat][CrashGuard] UEF снова установлен поверх; предыдущий верхний фильтр=0x%p",
            reinterpret_cast<void*>(displaced));
    }
    else
    {
        DebugLog(DBG_NORMAL, L"[GlassCompat][CrashGuard] UEF подтверждён (мы уже были верхним или цепочка пуста)");
    }

    (void)Shared::InjectProcessMap::TrySetDiagFlag(
        GetCurrentProcessId(),
        Shared::InjectProcessMap::DiagCrashGuard,
        true);
    RefreshSlotCache();
}

void GlassCompat::UninstallProcessCrashGuard() noexcept
{
    if (!g_crashGuardInstalled)
        return;

    RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbGuardUninstalling);
    if (g_vehFastFail)
    {
        (void)RemoveVectoredExceptionHandler(g_vehFastFail);
        g_vehFastFail = nullptr;
    }
    g_vehRecordFastFail = false;
    g_vehRecordStowed = false;

    if (!g_coexistenceMode)
    {
        // SetUnhandledExceptionFilter возвращает прежний верхний фильтр.
        // Если это не наш — чужой UEF встал позже: сразу вернуть его и не
        // затирать чужую цепочку сохранённым prev при выгрузке.
        const LPTOP_LEVEL_EXCEPTION_FILTER current =
            SetUnhandledExceptionFilter(g_prevExplorerFilter);
        if (current != ExplorerCrashGuardFilter)
        {
            (void)SetUnhandledExceptionFilter(current);
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCompat][CrashGuard] UEF не наш (0x%p) — оставляем чужой фильтр",
                reinterpret_cast<void*>(current));
        }
    }
    // Coexistence: нашего UEF в цепочке нет — чужую не трогаем вовсе.
    g_coexistenceMode = false;

    g_prevExplorerFilter = nullptr;
    g_crashGuardInstalled = false;
    RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbGuardUninstalled);
    (void)Shared::InjectProcessMap::TrySetDiagFlag(
        GetCurrentProcessId(),
        Shared::InjectProcessMap::DiagCrashGuard,
        false);
}

DWORD GlassCompat::ReadExplorerCrashSeriesCount() noexcept
{
    FILETIME nowFt{};
    GetSystemTimeAsFileTime(&nowFt);
    ULONGLONG now = 0;
    memcpy(&now, &nowFt, sizeof(now));

    HKEY hKey = nullptr;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, kCrashRegPath, 0, KEY_READ, &hKey) != ERROR_SUCCESS)
        return 0;

    DWORD count = 0;
    DWORD cb = sizeof(count);
    (void)RegGetValueW(hKey, nullptr, L"GlassCrashSeriesCount", RRF_RT_REG_DWORD, nullptr, &count, &cb);

    FILETIME lastFt{};
    cb = sizeof(lastFt);
    const LSTATUS lrLast = RegGetValueW(
        hKey, nullptr, L"GlassCrashSeriesLastTime", RRF_RT_REG_BINARY, nullptr, &lastFt, &cb);
    RegCloseKey(hKey);

    ULONGLONG last = 0;
    if (lrLast == ERROR_SUCCESS && cb == sizeof(lastFt))
        memcpy(&last, &lastFt, sizeof(last));
    if (last == 0 || (now > last && (now - last) > kCrashWindowTicks))
        return 0;
    return count;
}

void GlassCompat::ResetExplorerCrashSeriesCount() noexcept
{
    HKEY hKey = nullptr;
    if (RegCreateKeyExW(HKEY_CURRENT_USER, kCrashRegPath, 0, nullptr, 0,
            KEY_SET_VALUE, nullptr, &hKey, nullptr) != ERROR_SUCCESS)
        return;

    const DWORD zero = 0;
    (void)RegSetValueExW(
        hKey,
        L"GlassCrashSeriesCount",
        0,
        REG_DWORD,
        reinterpret_cast<const BYTE*>(&zero),
        sizeof(zero));

    FILETIME nowFt{};
    GetSystemTimeAsFileTime(&nowFt);
    (void)RegSetValueExW(
        hKey,
        L"GlassCrashSeriesLastTime",
        0,
        REG_BINARY,
        reinterpret_cast<const BYTE*>(&nowFt),
        sizeof(nowFt));
    RegCloseKey(hKey);
}
