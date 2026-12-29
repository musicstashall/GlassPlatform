#include "CompatPch.h"
#include "HostCrashAutoReport.h"

#include <algorithm>
#include <cstdint>
#include <cstdio>
#include <cwctype>
#include <iterator>
#include <limits>
#include <unordered_set>
#include <vector>

namespace
{
    constexpr wchar_t kSettingsKeyPath[] = L"Software\\StanislavKa\\GlassPlatform\\GlassSettings";
    constexpr wchar_t kInstallKeyPath[] = L"Software\\GlassPlatform";
    constexpr wchar_t kWatcherMutexName[] = L"Local\\GlassPlatform.HostAutoReportWatcher";
    constexpr wchar_t kIgnoreFileName[] = L".ignore";
    constexpr wchar_t kLegacyIgnoreFileName[] = L"ignore.txt";

    constexpr const wchar_t* kDumpFolderRegPaths[] = {
        L"Software\\StanislavKa\\GlassPlatform\\Crashes",
        L"Software\\StanislavKa\\GlassPlatform",
        L"Software\\Glass\\CrashGuard",
    };

    constexpr ULONGLONG kDumpPollPeriodMs = 2000;
    constexpr ULONGLONG kInitialBaselineGrace100ns = 10ULL * 10'000'000ULL; // 10 seconds
    constexpr ULONGLONG kPendingMaxWaitMs = 6000;
    constexpr ULONGLONG kUpdateStartDelayMs = 60'000;
    constexpr ULONGLONG kUpdatePollPeriodMs = 15ULL * 60'000ULL;
    constexpr ULONGLONG kUpdateLaunchCooldownMs = 60ULL * 60'000ULL;

    struct PendingDumpState
    {
        ULONGLONG fileSize = 0;
        ULONGLONG lastWriteTime = 0;
        ULONGLONG firstSeenTickMs = 0;
    };

    struct IgnoreCacheState
    {
        std::wstring filePath;
        bool fileExists = false;
        ULONGLONG fileSize = 0;
        ULONGLONG lastWriteTime = 0;
        std::unordered_set<std::wstring> entriesLower;
    };

    HANDLE g_watcherMutex = nullptr;
    bool g_ownsWatcherMutex = false;
    bool g_baselineReady = false;
    ULONGLONG g_hostStartTickMs = 0;
    ULONGLONG g_nextDumpPollMs = 0;
    ULONGLONG g_nextUpdatePollMs = 0;
    ULONGLONG g_lastUpdateLaunchMs = 0;

    std::unordered_set<std::wstring> g_seenDumps;
    std::unordered_map<std::wstring, PendingDumpState> g_pendingDumps;
    IgnoreCacheState g_ignoreCache;
    IgnoreCacheState g_legacyIgnoreCache;

    [[nodiscard]] bool TryAcquireHostWatcherRole() noexcept
    {
        if (g_ownsWatcherMutex)
            return true;

        if (!g_watcherMutex)
        {
            g_watcherMutex = CreateMutexW(nullptr, FALSE, kWatcherMutexName);
            if (!g_watcherMutex)
                return false;
        }

        const DWORD wait = WaitForSingleObject(g_watcherMutex, 0);
        if (wait == WAIT_OBJECT_0 || wait == WAIT_ABANDONED)
        {
            g_ownsWatcherMutex = true;
            return true;
        }

        return false;
    }

    void ReleaseHostWatcherRole() noexcept
    {
        if (g_ownsWatcherMutex && g_watcherMutex)
        {
            (void)ReleaseMutex(g_watcherMutex);
            g_ownsWatcherMutex = false;
        }
        if (g_watcherMutex)
        {
            CloseHandle(g_watcherMutex);
            g_watcherMutex = nullptr;
        }
    }

    [[nodiscard]] bool ReadHkcuDword(const wchar_t* valueName, DWORD& outValue) noexcept
    {
        outValue = 0;
        HKEY hKey = nullptr;
        if (RegOpenKeyExW(HKEY_CURRENT_USER, kSettingsKeyPath, 0, KEY_READ, &hKey) != ERROR_SUCCESS)
            return false;

        DWORD type = 0;
        DWORD data = 0;
        DWORD cb = sizeof(data);
        const LSTATUS st = RegQueryValueExW(hKey, valueName, nullptr, &type, reinterpret_cast<BYTE*>(&data), &cb);
        RegCloseKey(hKey);
        if (st == ERROR_SUCCESS && type == REG_DWORD && cb == sizeof(data))
        {
            outValue = data;
            return true;
        }
        return false;
    }

    [[nodiscard]] std::wstring ReadRegString(HKEY root, const wchar_t* subKey, const wchar_t* valueName, REGSAM extraFlags = 0)
    {
        HKEY hKey = nullptr;
        if (RegOpenKeyExW(root, subKey, 0, KEY_READ | extraFlags, &hKey) != ERROR_SUCCESS)
            return {};

        DWORD type = 0;
        DWORD cb = 0;
        if (RegQueryValueExW(hKey, valueName, nullptr, &type, nullptr, &cb) != ERROR_SUCCESS ||
            (type != REG_SZ && type != REG_EXPAND_SZ) || cb < sizeof(wchar_t) || cb > 65536)
        {
            RegCloseKey(hKey);
            return {};
        }

        std::wstring buf(cb / sizeof(wchar_t), L'\0');
        if (RegQueryValueExW(hKey, valueName, nullptr, &type, reinterpret_cast<BYTE*>(buf.data()), &cb) != ERROR_SUCCESS)
        {
            RegCloseKey(hKey);
            return {};
        }
        RegCloseKey(hKey);

        while (!buf.empty() && buf.back() == L'\0')
            buf.pop_back();
        return buf;
    }

    [[nodiscard]] bool IsExistingFile(const std::wstring& path) noexcept
    {
        if (path.empty())
            return false;
        const DWORD attrs = GetFileAttributesW(path.c_str());
        return attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0;
    }

    [[nodiscard]] std::wstring TrimTrailingSlashes(std::wstring s)
    {
        while (!s.empty() && (s.back() == L'\\' || s.back() == L'/'))
            s.pop_back();
        return s;
    }

    [[nodiscard]] std::wstring ParentDirectory(const std::wstring& path)
    {
        const size_t pos = path.find_last_of(L"\\/");
        if (pos == std::wstring::npos)
            return {};
        return path.substr(0, pos);
    }

    [[nodiscard]] std::wstring ToLowerCopy(const std::wstring& s)
    {
        std::wstring out = s;
        for (wchar_t& ch : out)
            ch = static_cast<wchar_t>(std::towlower(ch));
        return out;
    }

    [[nodiscard]] std::wstring ResolveInstalledGlassPath(const wchar_t* nestedRel, const wchar_t* flatName)
    {
        auto tryRoot = [&](const std::wstring& root) -> std::wstring {
            const std::wstring clean = TrimTrailingSlashes(root);
            if (clean.empty())
                return {};
            const std::wstring nested = clean + L"\\" + nestedRel;
            if (IsExistingFile(nested))
                return nested;
            const std::wstring flat = clean + L"\\" + flatName;
            if (IsExistingFile(flat))
                return flat;
            return {};
        };

        // 1. Относительно каталога текущей GlassCompat.dll (работает и в Build\, и в Program Files).
        HMODULE selfMod = nullptr;
        if (GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                reinterpret_cast<LPCWSTR>(&ResolveInstalledGlassPath),
                &selfMod) && selfMod)
        {
            wchar_t dllPath[MAX_PATH * 4]{};
            const DWORD len = GetModuleFileNameW(selfMod, dllPath, static_cast<DWORD>(std::size(dllPath)));
            if (len > 0 && len < std::size(dllPath))
            {
                const std::wstring dllDir = ParentDirectory(std::wstring(dllPath, len));
                if (auto found = tryRoot(dllDir); !found.empty())
                    return found;
                const std::wstring parentDir = ParentDirectory(dllDir);
                if (auto found = tryRoot(parentDir); !found.empty())
                    return found;
            }
        }

        // 2. Реестр установки GlassPlatform (HKLM/HKCU x64 и x86).
        struct CandidateKey
        {
            HKEY root;
            const wchar_t* value;
            REGSAM view;
        };
        const CandidateKey keys[] = {
            { HKEY_LOCAL_MACHINE, L"InstallPathX64", KEY_WOW64_64KEY },
            { HKEY_LOCAL_MACHINE, L"InstallPath",    KEY_WOW64_64KEY },
            { HKEY_LOCAL_MACHINE, L"InstallPathX86", KEY_WOW64_32KEY },
            { HKEY_LOCAL_MACHINE, L"InstallPath",    KEY_WOW64_32KEY },
            { HKEY_CURRENT_USER,  L"InstallPathX64", 0 },
            { HKEY_CURRENT_USER,  L"InstallPathX86", 0 },
            { HKEY_CURRENT_USER,  L"InstallPath",    0 },
        };

        for (const auto& k : keys)
        {
            const std::wstring root = ReadRegString(k.root, kInstallKeyPath, k.value, k.view);
            if (auto found = tryRoot(root); !found.empty())
                return found;
        }

        return {};
    }

    [[nodiscard]] std::wstring ResolveGlassSettingsNativeDllPath()
    {
        return ResolveInstalledGlassPath(L"GlassSettings\\GlassSettings.Native.dll", L"GlassSettings.Native.dll");
    }

    [[nodiscard]] std::wstring ExpandEnvString(const std::wstring& raw)
    {
        if (raw.empty())
            return {};
        const DWORD needed = ExpandEnvironmentStringsW(raw.c_str(), nullptr, 0);
        if (needed == 0 || needed > 32768)
            return raw;
        std::wstring out(needed, L'\0');
        const DWORD written = ExpandEnvironmentStringsW(raw.c_str(), out.data(), needed);
        if (written == 0 || written > needed)
            return raw;
        while (!out.empty() && out.back() == L'\0')
            out.pop_back();
        return out;
    }

    [[nodiscard]] std::wstring ResolveLocalAppData()
    {
        wchar_t localAppData[MAX_PATH * 2]{};
        const DWORD len = GetEnvironmentVariableW(L"LOCALAPPDATA", localAppData, static_cast<DWORD>(std::size(localAppData)));
        if (len == 0 || len >= std::size(localAppData))
            return {};
        return TrimTrailingSlashes(std::wstring(localAppData, len));
    }

    [[nodiscard]] std::wstring ResolvePlatformDumpFolder()
    {
        for (const wchar_t* regPath : kDumpFolderRegPaths)
        {
            const std::wstring raw = ReadRegString(HKEY_CURRENT_USER, regPath, L"DumpFolder");
            if (!raw.empty())
            {
                const std::wstring expanded = TrimTrailingSlashes(ExpandEnvString(raw));
                if (!expanded.empty())
                    return expanded;
            }
        }

        const std::wstring localAppData = ResolveLocalAppData();
        return localAppData.empty() ? std::wstring{} : (localAppData + L"\\GlassPlatform\\Crashes");
    }

    [[nodiscard]] std::vector<std::wstring> ResolveDumpFolders()
    {
        std::vector<std::wstring> folders;
        const std::wstring platformDir = ResolvePlatformDumpFolder();
        if (!platformDir.empty())
            folders.push_back(platformDir);

        const std::wstring localAppData = ResolveLocalAppData();
        if (!localAppData.empty())
        {
            const std::wstring sysDir = localAppData + L"\\CrashDumps";
            if (platformDir.empty() || _wcsicmp(platformDir.c_str(), sysDir.c_str()) != 0)
                folders.push_back(sysDir);
        }
        return folders;
    }

    [[nodiscard]] std::wstring TrimWhitespace(const std::wstring& s)
    {
        size_t start = 0;
        while (start < s.size() && std::iswspace(s[start]))
            ++start;
        size_t end = s.size();
        while (end > start && std::iswspace(s[end - 1]))
            --end;
        return s.substr(start, end - start);
    }

    [[nodiscard]] std::wstring NormalizeIgnoreEntry(const std::wstring& raw)
    {
        std::wstring t = TrimWhitespace(raw);
        if (t.empty() || t[0] == L'#' || t[0] == L';')
            return {};
        const size_t sep = t.find_last_of(L"\\/");
        if (sep != std::wstring::npos)
            t = TrimWhitespace(t.substr(sep + 1));
        return ToLowerCopy(t);
    }

    void RefreshIgnoreCacheFile(const std::wstring& path, IgnoreCacheState& cache)
    {
        WIN32_FILE_ATTRIBUTE_DATA fad{};
        const bool exists = !path.empty()
            && GetFileAttributesExW(path.c_str(), GetFileExInfoStandard, &fad) != FALSE
            && (fad.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0;

        if (!exists)
        {
            cache.filePath = path;
            cache.fileExists = false;
            cache.fileSize = 0;
            cache.lastWriteTime = 0;
            cache.entriesLower.clear();
            return;
        }

        const ULONGLONG fileSize =
            (static_cast<ULONGLONG>(fad.nFileSizeHigh) << 32) | fad.nFileSizeLow;
        ULARGE_INTEGER mtimeUi{};
        mtimeUi.LowPart = fad.ftLastWriteTime.dwLowDateTime;
        mtimeUi.HighPart = fad.ftLastWriteTime.dwHighDateTime;
        const ULONGLONG mtime = mtimeUi.QuadPart;

        if (cache.fileExists &&
            cache.filePath == path &&
            cache.fileSize == fileSize &&
            cache.lastWriteTime == mtime)
        {
            return;
        }

        cache.filePath = path;
        cache.fileExists = true;
        cache.fileSize = fileSize;
        cache.lastWriteTime = mtime;
        cache.entriesLower.clear();

        if (fileSize == 0 || fileSize > 256 * 1024)
            return;

        HANDLE hFile = CreateFileW(
            path.c_str(),
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            nullptr,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            nullptr);
        if (hFile == INVALID_HANDLE_VALUE)
            return;

        std::string utf8(static_cast<size_t>(fileSize), '\0');
        DWORD bytesRead = 0;
        const BOOL ok = ReadFile(hFile, utf8.data(), static_cast<DWORD>(utf8.size()), &bytesRead, nullptr);
        CloseHandle(hFile);
        if (!ok || bytesRead == 0)
            return;

        utf8.resize(bytesRead);
        // Strip UTF-8 BOM if present.
        if (utf8.size() >= 3 &&
            static_cast<unsigned char>(utf8[0]) == 0xEF &&
            static_cast<unsigned char>(utf8[1]) == 0xBB &&
            static_cast<unsigned char>(utf8[2]) == 0xBF)
        {
            utf8.erase(0, 3);
        }

        const int wideLen = MultiByteToWideChar(
            CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), nullptr, 0);
        if (wideLen <= 0)
            return;

        std::wstring wide(static_cast<size_t>(wideLen), L'\0');
        if (MultiByteToWideChar(
                CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), wide.data(), wideLen) <= 0)
            return;

        size_t pos = 0;
        while (pos < wide.size())
        {
            const size_t eol = wide.find_first_of(L"\r\n", pos);
            const std::wstring line = (eol == std::wstring::npos)
                ? wide.substr(pos)
                : wide.substr(pos, eol - pos);
            const std::wstring norm = NormalizeIgnoreEntry(line);
            if (!norm.empty())
                cache.entriesLower.insert(norm);

            if (eol == std::wstring::npos)
                break;
            pos = eol + 1;
            while (pos < wide.size() && (wide[pos] == L'\r' || wide[pos] == L'\n'))
                ++pos;
        }
    }

    void RefreshIgnoreCache(const std::wstring& platformFolder)
    {
        const std::wstring path = platformFolder.empty()
            ? std::wstring{}
            : (platformFolder + L"\\" + kIgnoreFileName);
        const std::wstring legacyPath = platformFolder.empty()
            ? std::wstring{}
            : (platformFolder + L"\\" + kLegacyIgnoreFileName);
        RefreshIgnoreCacheFile(path, g_ignoreCache);
        RefreshIgnoreCacheFile(legacyPath, g_legacyIgnoreCache);
    }

    [[nodiscard]] std::wstring ExtractProcessNameFromDumpFile(const wchar_t* fileName)
    {
        if (!fileName || !*fileName)
            return {};

        std::wstring s = TrimWhitespace(fileName);
        if (s.size() > 4 && _wcsicmp(s.c_str() + s.size() - 4, L".dmp") == 0)
            s.resize(s.size() - 4);

        const size_t lastDot = s.find_last_of(L'.');
        if (lastDot != std::wstring::npos && lastDot > 0 && lastDot + 1 < s.size())
        {
            bool allDigits = true;
            for (size_t i = lastDot + 1; i < s.size(); ++i)
            {
                if (s[i] < L'0' || s[i] > L'9')
                {
                    allDigits = false;
                    break;
                }
            }
            if (allDigits)
                s.resize(lastDot);
        }

        return ToLowerCopy(s);
    }

    [[nodiscard]] bool IsDumpFileNameIgnored(const wchar_t* fileName)
    {
        if (g_ignoreCache.entriesLower.empty() && g_legacyIgnoreCache.entriesLower.empty())
            return false;

        const std::wstring proc = ExtractProcessNameFromDumpFile(fileName);
        if (proc.empty())
            return false;

        const auto isIgnored = [&proc](const IgnoreCacheState& cache)
        {
            if (cache.entriesLower.find(proc) != cache.entriesLower.end())
                return true;

            if (proc.size() > 4 && proc.compare(proc.size() - 4, 4, L".exe") == 0)
            {
                const std::wstring stem = proc.substr(0, proc.size() - 4);
                return !stem.empty() && cache.entriesLower.find(stem) != cache.entriesLower.end();
            }

            return cache.entriesLower.find(proc + L".exe") != cache.entriesLower.end();
        };

        return isIgnored(g_ignoreCache) || isIgnored(g_legacyIgnoreCache);
    }

    [[nodiscard]] std::wstring ResolveReportsFolder()
    {
        const std::wstring localAppData = ResolveLocalAppData();
        return localAppData.empty() ? std::wstring{} : (localAppData + L"\\GlassPlatform\\Reports");
    }

    [[nodiscard]] std::wstring DefaultReportPathForDump(const std::wstring& dumpPath)
    {
        const size_t sep = dumpPath.find_last_of(L"\\/");
        const std::wstring fileName = (sep == std::wstring::npos) ? dumpPath : dumpPath.substr(sep + 1);
        const std::wstring reportName = (fileName.size() > 4 &&
            _wcsicmp(fileName.c_str() + fileName.size() - 4, L".dmp") == 0)
            ? (fileName.substr(0, fileName.size() - 4) + L".report.txt")
            : (fileName + L".report.txt");

        const std::wstring reportsFolder = ResolveReportsFolder();
        return reportsFolder.empty() ? reportName : (reportsFolder + L"\\" + reportName);
    }

    [[nodiscard]] ULONGLONG FileTimeToU64(const FILETIME& ft) noexcept
    {
        ULARGE_INTEGER ui{};
        ui.LowPart = ft.dwLowDateTime;
        ui.HighPart = ft.dwHighDateTime;
        return ui.QuadPart;
    }

    [[nodiscard]] ULONGLONG NowFileTimeU64() noexcept
    {
        FILETIME ft{};
        GetSystemTimeAsFileTime(&ft);
        return FileTimeToU64(ft);
    }

    // Сбор отчёта о падении выполняет GlassSettings.Native (бесэкранный вход
    // через rundll32), а НЕ GlassSettings.exe: exe — UI-приложение, его запуск
    // на каждый дамп давал всплывающие окна. Параметры — только через окружение
    // дочернего процесса: командная строка rundll32 идёт в ANSI и Unicode-пути
    // в ней теряются.
    bool LaunchNativeAutoReportDetached(const std::wstring& nativeDllPath,
        const std::wstring& dumpPath, const std::wstring& reportPath, DWORD flags) noexcept
    {
        if (nativeDllPath.empty() || dumpPath.empty() || reportPath.empty())
            return false;

        try
        {
            wchar_t sysDir[MAX_PATH]{};
            const DWORD n = GetSystemDirectoryW(sysDir, MAX_PATH);
            if (n == 0 || n >= MAX_PATH)
                return false;
            const std::wstring rundll = std::wstring(sysDir, n) + L"\\rundll32.exe";
            if (!IsExistingFile(rundll))
                return false;

            std::vector<wchar_t> envBlock;
            const wchar_t* srcEnv = GetEnvironmentStringsW();
            if (srcEnv)
            {
                size_t len = 0;
                while (!(srcEnv[len] == L'\0' && srcEnv[len + 1] == L'\0'))
                    ++len;
                len += 2;
                envBlock.assign(srcEnv, srcEnv + (len - 1));
            }
            auto appendVar = [&](const std::wstring& kv) {
                envBlock.insert(envBlock.end(), kv.begin(), kv.end());
                envBlock.push_back(L'\0');
            };
            appendVar(L"GLASS_AUTOREPORT_DUMP=" + dumpPath);
            appendVar(L"GLASS_AUTOREPORT_REPORT=" + reportPath);
            appendVar(L"GLASS_AUTOREPORT_FLAGS=" + std::to_wstring(flags));
            envBlock.push_back(L'\0');

            std::wstring cmdLine = L"\"" + rundll + L"\" \"" + nativeDllPath +
                L",GlassSettings_GenerateCrashReportFileRundll\"";
            std::vector<wchar_t> mutableCmd(cmdLine.begin(), cmdLine.end());
            mutableCmd.push_back(L'\0');

            STARTUPINFOW si{};
            si.cb = sizeof(si);
            si.dwFlags = STARTF_USESHOWWINDOW;
            si.wShowWindow = SW_HIDE;

            PROCESS_INFORMATION pi{};
            const std::wstring workDir = ParentDirectory(nativeDllPath);
            const BOOL ok = CreateProcessW(
                rundll.c_str(),
                mutableCmd.data(),
                nullptr,
                nullptr,
                FALSE,
                CREATE_NO_WINDOW | DETACHED_PROCESS,
                envBlock.empty() ? nullptr : envBlock.data(),
                workDir.empty() ? nullptr : workDir.c_str(),
                &si,
                &pi);
            const DWORD createErr = ok ? ERROR_SUCCESS : GetLastError();
            if (srcEnv)
                FreeEnvironmentStringsW(const_cast<wchar_t*>(srcEnv));
#if defined(GLASS_ENABLE_LOGGING) && !defined(GLASS_LOG_SERVER)
            DebugLog(DBG_IMPORTANT,
                     L"[GlassCompat][Host] AutoReport CreateProcess ok=%d gle=%lu rundll=%s dll=%s cmdline=%s",
                     ok ? 1 : 0, static_cast<unsigned long>(createErr),
                     rundll.c_str(), nativeDllPath.c_str(), mutableCmd.data());
#endif
            if (!ok)
                return false;

            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return true;
        }
        catch (...)
        {
            return false;
        }
    }

    // Тихая проверка обновлений — тоже GlassSettings.Native через rundll32
    // (без параметров и окружения: расписание и битность решает Native).
    // rundll32 берётся из системного каталога этого процесса, поэтому x86-хост
    // загружает x86 Native, x64-хост — x64.
    bool LaunchNativeUpdateCheckDetached(const std::wstring& nativeDllPath) noexcept
    {
        if (nativeDllPath.empty())
            return false;

        try
        {
            wchar_t sysDir[MAX_PATH]{};
            const DWORD n = GetSystemDirectoryW(sysDir, MAX_PATH);
            if (n == 0 || n >= MAX_PATH)
                return false;
            const std::wstring rundll = std::wstring(sysDir, n) + L"\\rundll32.exe";
            if (!IsExistingFile(rundll))
                return false;

            std::wstring cmdLine = L"\"" + rundll + L"\" \"" + nativeDllPath +
                L",GlassSettings_CheckUpdatesSilentRundll\"";
            std::vector<wchar_t> mutableCmd(cmdLine.begin(), cmdLine.end());
            mutableCmd.push_back(L'\0');

            STARTUPINFOW si{};
            si.cb = sizeof(si);
            si.dwFlags = STARTF_USESHOWWINDOW;
            si.wShowWindow = SW_HIDE;

            PROCESS_INFORMATION pi{};
            const std::wstring workDir = ParentDirectory(nativeDllPath);
            const BOOL ok = CreateProcessW(
                rundll.c_str(),
                mutableCmd.data(),
                nullptr,
                nullptr,
                FALSE,
                CREATE_NO_WINDOW | DETACHED_PROCESS,
                nullptr,
                workDir.empty() ? nullptr : workDir.c_str(),
                &si,
                &pi);
            if (!ok)
                return false;

            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return true;
        }
        catch (...)
        {
            return false;
        }
    }

    enum class DumpGlassPresence
    {
        // Разбор не удался (битый/неполный дамп) — генерировать как раньше.
        Unknown = 0,
        Present = 1,
        // Complete loaded-module inventory contains no Glass modules.
        Absent = 2,
    };

    struct MiniDumpHeaderLite
    {
        std::uint32_t signature = 0;
        std::uint32_t version = 0;
        std::uint32_t numberOfStreams = 0;
        std::uint32_t streamDirectoryRva = 0;
        std::uint32_t checkSum = 0;
        std::uint32_t timeDateStamp = 0;
        std::uint64_t flags = 0;
    };

    struct MiniDumpDirectoryLite
    {
        std::uint32_t streamType = 0;
        std::uint32_t dataSize = 0; // MINIDUMP_LOCATION_DESCRIPTOR.DataSize
        std::uint32_t rva = 0;      // MINIDUMP_LOCATION_DESCRIPTOR.Rva
    };

    [[nodiscard]] bool ReadExactAt(HANDLE hFile, std::uint64_t offset, void* buffer, std::uint32_t size) noexcept
    {
        LARGE_INTEGER li{};
        li.QuadPart = static_cast<LONGLONG>(offset);
        if (!SetFilePointerEx(hFile, li, nullptr, FILE_BEGIN))
            return false;
        DWORD readTotal = 0;
        auto* bytes = static_cast<std::uint8_t*>(buffer);
        while (readTotal < size)
        {
            DWORD chunk = 0;
            if (!ReadFile(hFile, bytes + readTotal, size - readTotal, &chunk, nullptr) || chunk == 0)
                return false;
            readTotal += chunk;
        }
        return true;
    }

    [[nodiscard]] bool IsDumpNameWhiteSpace(std::uint16_t ch) noexcept
    {
        // Char.IsWhiteSpace's UTF-16 White_Space set. Control characters are
        // rejected separately before this check.
        return ch == 0x20 || ch == 0xA0 || ch == 0x1680 ||
               (ch >= 0x2000 && ch <= 0x200A) || ch == 0x2028 || ch == 0x2029 ||
               ch == 0x202F || ch == 0x205F || ch == 0x3000;
    }

    // The host filter is deliberately conservative: retain CrashGuard's
    // Glass*/WndCompat* prefixes and the explicit OpenGlass evidence used by
    // the managed/native report readers. Presence is not exception attribution.
    [[nodiscard]] bool IsGlassModuleBaseName(const wchar_t* base) noexcept
    {
        return _wcsicmp(base, L"GlassCompat.dll") == 0
            || _wcsicmp(base, L"GlassCore.dll") == 0
            || _wcsicmp(base, L"WndCompat.dll") == 0
            || _wcsicmp(base, L"ExplorerCompat.dll") == 0
            || _wcsicmp(base, L"TaskbarCompat.dll") == 0
            || _wcsicmp(base, L"UICompat.dll") == 0
            || _wcsicmp(base, L"OpenGlass.dll") == 0
            || _wcsnicmp(base, L"Glass", 5) == 0
            || _wcsnicmp(base, L"WndCompat", 9) == 0;
    }

    // Stage 4 presence filter: a complete ModuleListStream with no Glass
    // modules lets the host skip the auto-report. This is not exception-path
    // attribution. Any parse/bounds failure stays Unknown and generates
    // conservatively. All offsets are checked against the file size; dump-controlled
    // RVAs are never dereferenced directly.
    [[nodiscard]] DumpGlassPresence ProbeDumpGlassPresence(const std::wstring& dumpPath) noexcept
    {
        HANDLE hFile = CreateFileW(
            dumpPath.c_str(),
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            nullptr,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            nullptr);
        if (hFile == INVALID_HANDLE_VALUE)
            return DumpGlassPresence::Unknown;

        DumpGlassPresence result = DumpGlassPresence::Unknown;
        LARGE_INTEGER fileSizeLi{};
        if (GetFileSizeEx(hFile, &fileSizeLi) && fileSizeLi.QuadPart >= static_cast<LONGLONG>(sizeof(MiniDumpHeaderLite)))
        {
            const std::uint64_t fileSize = static_cast<std::uint64_t>(fileSizeLi.QuadPart);
            MiniDumpHeaderLite header{};
            if (ReadExactAt(hFile, 0, &header, sizeof(header)) && header.signature == 0x504D444Du /* 'MDMP' */)
            {
                const std::uint32_t streamCount = header.numberOfStreams;
                const std::uint64_t dirOffset = header.streamDirectoryRva;
                if (streamCount <= 1024
                    && dirOffset <= fileSize
                    && static_cast<std::uint64_t>(streamCount) * sizeof(MiniDumpDirectoryLite) <= fileSize - dirOffset)
                {
                    // A module list is a complete inventory only when its declared
                    // size, every module record, and every module name are valid.
                    // Otherwise return Unknown so the caller generates conservatively.
                    auto probeModuleList = [&](const MiniDumpDirectoryLite& dir) -> DumpGlassPresence {
                        constexpr std::uint32_t kMaxModuleListBytes = 4 * 1024 * 1024;
                        if (dir.dataSize < sizeof(std::uint32_t) || dir.dataSize > kMaxModuleListBytes
                            || dir.rva > fileSize
                            || static_cast<std::uint64_t>(dir.dataSize) > fileSize - dir.rva)
                            return DumpGlassPresence::Unknown;

                        std::uint32_t moduleCount = 0;
                        if (!ReadExactAt(hFile, dir.rva, &moduleCount, sizeof(moduleCount)))
                            return DumpGlassPresence::Unknown;

                        // MINIDUMP_MODULE is 108 bytes; ModuleNameRva is at offset 20.
                        constexpr std::uint64_t kModuleEntrySize = 108;
                        constexpr std::uint64_t kModuleNameRvaOffset = 20;
                        const std::uint64_t expectedDataSize =
                            sizeof(std::uint32_t) + static_cast<std::uint64_t>(moduleCount) * kModuleEntrySize;
                        if (expectedDataSize != dir.dataSize)
                            return DumpGlassPresence::Unknown;

                        struct ModuleRange
                        {
                            std::uint64_t Base;
                            std::uint64_t Size;
                        };
                        std::vector<ModuleRange> ranges;
                        try
                        {
                            ranges.reserve(moduleCount);
                        }
                        catch (...)
                        {
                            return DumpGlassPresence::Unknown;
                        }
                        bool glassFound = false;
                        const std::uint64_t entriesOffset = static_cast<std::uint64_t>(dir.rva) + sizeof(std::uint32_t);
                        for (std::uint32_t m = 0; m < moduleCount; ++m)
                        {
                            const std::uint64_t entryOffset =
                                entriesOffset + static_cast<std::uint64_t>(m) * kModuleEntrySize;
                            std::uint64_t baseAddress = 0;
                            std::uint32_t imageSize = 0;
                            if (entryOffset > fileSize || sizeof(baseAddress) > fileSize - entryOffset
                                || !ReadExactAt(hFile, entryOffset, &baseAddress, sizeof(baseAddress)))
                                return DumpGlassPresence::Unknown;
                            const std::uint64_t sizeOffset = entryOffset + sizeof(baseAddress);
                            if (sizeOffset > fileSize || sizeof(imageSize) > fileSize - sizeOffset
                                || !ReadExactAt(hFile, sizeOffset, &imageSize, sizeof(imageSize)))
                                return DumpGlassPresence::Unknown;
                            if (baseAddress == 0 || imageSize == 0
                                || baseAddress > (std::numeric_limits<std::uint64_t>::max)() - imageSize)
                                return DumpGlassPresence::Unknown;
                            ranges.push_back(ModuleRange{ baseAddress, imageSize });

                            const std::uint64_t nameFieldOffset = entryOffset + kModuleNameRvaOffset;
                            std::uint32_t nameRva = 0;
                            if (nameFieldOffset > fileSize || sizeof(nameRva) > fileSize - nameFieldOffset
                                || !ReadExactAt(hFile, nameFieldOffset, &nameRva, sizeof(nameRva)))
                                return DumpGlassPresence::Unknown;
                            if (nameRva == 0 || nameRva > fileSize
                                || fileSize - nameRva < sizeof(std::uint32_t))
                                return DumpGlassPresence::Unknown;

                            std::uint32_t strLenBytes = 0;
                            if (!ReadExactAt(hFile, nameRva, &strLenBytes, sizeof(strLenBytes)))
                                return DumpGlassPresence::Unknown;
                            if (strLenBytes < sizeof(wchar_t) || strLenBytes > 4096
                                || (strLenBytes % sizeof(wchar_t)) != 0
                                || strLenBytes > fileSize - nameRva - sizeof(std::uint32_t))
                                return DumpGlassPresence::Unknown;

                            // Leave room for a terminator without truncating a valid name.
                            wchar_t nameBuf[2049]{};
                            if (!ReadExactAt(hFile, static_cast<std::uint64_t>(nameRva) + sizeof(strLenBytes), nameBuf, strLenBytes))
                                return DumpGlassPresence::Unknown;
                            std::uint32_t chars = strLenBytes / sizeof(wchar_t);
                            while (chars > 0 && nameBuf[chars - 1] == L'\0')
                                --chars;
                            if (chars == 0)
                                return DumpGlassPresence::Unknown;

                            const wchar_t* base = nameBuf;
                            for (std::uint32_t c = 0; c < chars; ++c)
                            {
                                const auto ch = static_cast<std::uint16_t>(nameBuf[c]);
                                if (ch == 0 || ch == 0xFFFD || ch < 0x20 || (ch >= 0x7F && ch <= 0x9F))
                                    return DumpGlassPresence::Unknown;
                                if (ch >= 0xD800 && ch <= 0xDBFF)
                                {
                                    if (c + 1 >= chars)
                                        return DumpGlassPresence::Unknown;
                                    const auto low = static_cast<std::uint16_t>(nameBuf[c + 1]);
                                    if (low < 0xDC00 || low > 0xDFFF)
                                        return DumpGlassPresence::Unknown;
                                    ++c;
                                    continue;
                                }
                                if (ch >= 0xDC00 && ch <= 0xDFFF)
                                    return DumpGlassPresence::Unknown;
                                if (nameBuf[c] == L'\\' || nameBuf[c] == L'/')
                                    base = nameBuf + c + 1;
                            }
                            nameBuf[chars] = L'\0';
                            bool hasNonWhitespace = false;
                            for (const wchar_t* p = base; p < nameBuf + chars; ++p)
                            {
                                if (!IsDumpNameWhiteSpace(static_cast<std::uint16_t>(*p)))
                                {
                                    hasNonWhitespace = true;
                                    break;
                                }
                            }
                            if (!hasNonWhitespace)
                                return DumpGlassPresence::Unknown;
                            if (IsGlassModuleBaseName(base))
                                glassFound = true;
                        }

                        // Match the managed inventory's overlap check before calling
                        // an inventory complete. A parse failure always stays Unknown.
                        std::sort(ranges.begin(), ranges.end(), [](const ModuleRange& left, const ModuleRange& right) {
                            return left.Base < right.Base;
                        });
                        std::uint64_t previousEnd = 0;
                        for (const ModuleRange& range : ranges)
                        {
                            if (range.Base < previousEnd)
                                return DumpGlassPresence::Unknown;
                            previousEnd = range.Base + range.Size;
                        }
                        return glassFound ? DumpGlassPresence::Present : DumpGlassPresence::Absent;
                    };

                    constexpr std::uint32_t kModuleListStream = 4;
                    bool moduleListSeen = false;
                    bool moduleListInvalid = false;
                    bool moduleListPresent = false;
                    for (std::uint32_t i = 0; i < streamCount; ++i)
                    {
                        MiniDumpDirectoryLite dir{};
                        if (!ReadExactAt(hFile, dirOffset + static_cast<std::uint64_t>(i) * sizeof(dir), &dir, sizeof(dir)))
                        {
                            moduleListInvalid = true;
                            break;
                        }
                        if (dir.streamType != kModuleListStream)
                            continue;
                        if (moduleListSeen)
                        {
                            // The managed reader rejects duplicate stream directories.
                            moduleListInvalid = true;
                            break;
                        }

                        moduleListSeen = true;
                        const DumpGlassPresence presence = probeModuleList(dir);
                        if (presence == DumpGlassPresence::Unknown)
                        {
                            moduleListInvalid = true;
                            break;
                        }
                        moduleListPresent = presence == DumpGlassPresence::Present;
                    }
                    if (moduleListSeen && !moduleListInvalid)
                        result = moduleListPresent ? DumpGlassPresence::Present : DumpGlassPresence::Absent;
                }
            }
        }

        CloseHandle(hFile);
        return result;
    }

    void ScanDumpFolders(ULONGLONG nowTickMs, bool immediateFlush)
    {
        DWORD enabled = 0;
        DWORD autoGen = 0;
        if (!ReadHkcuDword(L"CrashReportEnabled", enabled) || enabled == 0)
        {
            g_baselineReady = false;
            g_seenDumps.clear();
            g_pendingDumps.clear();
            return;
        }
        if (!ReadHkcuDword(L"CrashReportAutoGenerate", autoGen))
            autoGen = 1; // Missing child value defaults to enabled after the parent is opted in.
        if (autoGen == 0)
        {
            g_baselineReady = false;
            g_seenDumps.clear();
            g_pendingDumps.clear();
            return;
        }

        const auto folders = ResolveDumpFolders();
        if (folders.empty())
            return;

        RefreshIgnoreCache(ResolvePlatformDumpFolder());

        const ULONGLONG nowFt = NowFileTimeU64();

        if (!g_baselineReady)
        {
            // При первом тике запоминаем уже существовавшие старые дампы, чтобы не генерировать
            // отчёты по архивным файлам; свежие дампы (<10 с) без .report.txt берём в обработку.
            for (const auto& folder : folders)
            {
                WIN32_FIND_DATAW fd{};
                HANDLE hFind = FindFirstFileW((folder + L"\\*.dmp").c_str(), &fd);
                if (hFind == INVALID_HANDLE_VALUE)
                    continue;
                do
                {
                    if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
                        continue;
                    const std::wstring full = folder + L"\\" + fd.cFileName;
                    const std::wstring key = ToLowerCopy(full);
                    const ULONGLONG mtime = FileTimeToU64(fd.ftLastWriteTime);
                    const bool isRecent = (nowFt >= mtime) && ((nowFt - mtime) <= kInitialBaselineGrace100ns);
                    if (!isRecent || IsExistingFile(DefaultReportPathForDump(full)))
                        g_seenDumps.insert(key);
                } while (FindNextFileW(hFind, &fd));
                FindClose(hFind);
            }
            g_baselineReady = true;
            if (!immediateFlush)
                return;
        }

        std::wstring nativeDll;
        bool nativeDllChecked = false;
        auto getNativeDll = [&]() -> const std::wstring& {
            if (!nativeDllChecked)
            {
                nativeDllChecked = true;
                nativeDll = ResolveGlassSettingsNativeDllPath();
            }
            return nativeDll;
        };

        for (const auto& folder : folders)
        {
            WIN32_FIND_DATAW fd{};
            HANDLE hFind = FindFirstFileW((folder + L"\\*.dmp").c_str(), &fd);
            if (hFind == INVALID_HANDLE_VALUE)
                continue;

            do
            {
                if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
                    continue;

                const std::wstring full = folder + L"\\" + fd.cFileName;
                const std::wstring key = ToLowerCopy(full);
                if (g_seenDumps.find(key) != g_seenDumps.end())
                    continue;

                if (IsDumpFileNameIgnored(fd.cFileName))
                {
                    g_seenDumps.insert(key);
                    g_pendingDumps.erase(key);
                    continue;
                }

                if (IsExistingFile(DefaultReportPathForDump(full)))
                {
                    g_seenDumps.insert(key);
                    g_pendingDumps.erase(key);
                    continue;
                }

                const ULONGLONG fileSize =
                    (static_cast<ULONGLONG>(fd.nFileSizeHigh) << 32) | fd.nFileSizeLow;
                const ULONGLONG mtime = FileTimeToU64(fd.ftLastWriteTime);

                if (!immediateFlush)
                {
                    if (fileSize < 64)
                        continue;

                    auto it = g_pendingDumps.find(key);
                    if (it == g_pendingDumps.end())
                    {
                        g_pendingDumps.emplace(key, PendingDumpState{ fileSize, mtime, nowTickMs });
                        continue;
                    }

                    const bool stable = (it->second.fileSize == fileSize && it->second.lastWriteTime == mtime);
                    const bool timedOut = (nowTickMs - it->second.firstSeenTickMs) >= kPendingMaxWaitMs;
                    if (!stable && !timedOut)
                    {
                        it->second.fileSize = fileSize;
                        it->second.lastWriteTime = mtime;
                        continue;
                    }
                }
                else if (fileSize == 0)
                {
                    continue;
                }

                g_seenDumps.insert(key);
                g_pendingDumps.erase(key);

                // Skip only when the complete loaded-module inventory has no
                // Glass modules. Unknown (unparsed dump) generates conservatively;
                // module presence alone does not establish exception-path involvement.
                if (ProbeDumpGlassPresence(full) == DumpGlassPresence::Absent)
                {
#if defined(GLASS_ENABLE_LOGGING) && !defined(GLASS_LOG_SERVER)
                    DebugLog(
                        DBG_IMPORTANT,
                        L"[GlassCompat][Host] Auto-report skipped: complete loaded-module inventory has no Glass modules %s",
                        full.c_str());
#endif
                    continue;
                }

                const std::wstring& nativeDllPath = getNativeDll();
                if (!nativeDllPath.empty())
                {
                    // Дефолты флагов — как managed ReadCrashReportOptions при включённом Enabled.
                    DWORD allowSym = 1, v = 0;
                    if (ReadHkcuDword(L"CrashReportAllowSymbolDownload", v))
                        allowSym = v;
                    DWORD redact = 1;
                    if (ReadHkcuDword(L"CrashReportRedactUserPaths", v))
                        redact = v;
                    const DWORD arFlags = (allowSym ? 1u : 0u) | (redact ? 2u : 0u);
                    const bool launched = LaunchNativeAutoReportDetached(
                        nativeDllPath, full, DefaultReportPathForDump(full), arFlags);
#if defined(GLASS_ENABLE_LOGGING) && !defined(GLASS_LOG_SERVER)
                    DebugLog(
                        DBG_IMPORTANT,
                        L"[GlassCompat][Host] Auto-report via GlassSettings.Native launch=%d dump=%s",
                        launched ? 1 : 0,
                        full.c_str());
#else
                    (void)launched;
#endif
                }
            } while (FindNextFileW(hFind, &fd));

            FindClose(hFind);
        }
    }

    // Метки последней проверки из консолидированной структуры UpdateCheckState
    // (REG_BINARY 32 байта: версия u32, флаги u32, три FILETIME-метки с offset 8/16/24:
    // Glass/OpenGlass/SecureUxTheme). Структуры нет — возвращаем false, и вызывающий
    // считает проверку просроченной: Native мигрирует метки из прежних ISO-ключей
    // и сам решает по расписанию.
    [[nodiscard]] bool ReadUpdateCheckStamps(ULONGLONG& glassFt, ULONGLONG& openGlassFt, ULONGLONG& secureUxFt) noexcept
    {
        glassFt = openGlassFt = secureUxFt = 0;
        HKEY hKey = nullptr;
        if (RegOpenKeyExW(HKEY_CURRENT_USER, kSettingsKeyPath, 0, KEY_READ, &hKey) != ERROR_SUCCESS)
            return false;
        BYTE buffer[32]{};
        DWORD cb = sizeof(buffer);
        DWORD type = 0;
        const LSTATUS st = RegQueryValueExW(hKey, L"UpdateCheckState", nullptr, &type, buffer, &cb);
        RegCloseKey(hKey);
        if (st != ERROR_SUCCESS || type != REG_BINARY || cb < sizeof(buffer))
            return false;

        auto u32At = [&](size_t off) -> uint32_t {
            uint32_t v = 0;
            for (int i = 3; i >= 0; --i)
                v = (v << 8) | buffer[off + static_cast<size_t>(i)];
            return v;
        };
        auto u64At = [&](size_t off) -> ULONGLONG {
            ULONGLONG v = 0;
            for (int i = 7; i >= 0; --i)
                v = (v << 8) | buffer[off + static_cast<size_t>(i)];
            return v;
        };
        if (u32At(0) != 1)
            return false;

        glassFt = u64At(8);
        openGlassFt = u64At(16);
        secureUxFt = u64At(24);
        return true;
    }

    void PollScheduledUpdateCheck(ULONGLONG nowTickMs)
    {
        if (g_hostStartTickMs == 0)
            g_hostStartTickMs = nowTickMs;
        if ((nowTickMs - g_hostStartTickMs) < kUpdateStartDelayMs)
            return;
        if (nowTickMs < g_nextUpdatePollMs)
            return;
        g_nextUpdatePollMs = nowTickMs + kUpdatePollPeriodMs;

        if (g_lastUpdateLaunchMs != 0 && (nowTickMs - g_lastUpdateLaunchMs) < kUpdateLaunchCooldownMs)
            return;

        // Проверка обновлений не зависит от WindowsNotificationsEnabled: эта опция
        // управляет только показом тостов. Расписание здесь — лишь грубый предфильтр;
        // точную проверку по продуктам своей битности выполняет GlassSettings.Native
        // (rundll32-вход GlassSettings_CheckUpdatesSilentRundll), как и краш-отчёты:
        // хост не запускает GlassSettings.exe. Каждый хост опрашивает сам (без
        // watcher-role): x64 — общий билд Glass и свои продукты, x86 — свою битность.
        DWORD interval = 0; // 0=Daily, 1=Weekly, 2=Monthly, 3=Never
        (void)ReadHkcuDword(L"UpdateCheckInterval", interval);
        if (interval >= 3)
            return;

        ULONGLONG intervalHours = 24;
        if (interval == 1)
            intervalHours = 24 * 7;
        else if (interval == 2)
            intervalHours = 24 * 30;
        const ULONGLONG interval100ns = intervalHours * 3600ULL * 10'000'000ULL;

        ULONGLONG glassFt = 0, openGlassFt = 0, secureUxFt = 0;
        const bool hasStamps = ReadUpdateCheckStamps(glassFt, openGlassFt, secureUxFt);
        const ULONGLONG nowFt = NowFileTimeU64();
        auto isStampDue = [&](ULONGLONG lastFt) -> bool {
            return lastFt == 0 || nowFt <= lastFt || (nowFt - lastFt) >= interval100ns;
        };

        if (hasStamps
            && !isStampDue(glassFt)
            && !isStampDue(openGlassFt)
            && !isStampDue(secureUxFt))
            return;

        const std::wstring nativeDll = ResolveGlassSettingsNativeDllPath();
        if (!nativeDll.empty())
        {
            if (LaunchNativeUpdateCheckDetached(nativeDll))
                g_lastUpdateLaunchMs = nowTickMs;
        }
    }
} // namespace

void GlassCompat::HostPollCrashAutoReport() noexcept
{
    try
    {
        const ULONGLONG now = GetTickCount64();
        if (now < g_nextDumpPollMs)
            return;
        g_nextDumpPollMs = now + kDumpPollPeriodMs;

        // Обновления опрашивает каждый хост свою битность (без watcher-role),
        // скан дампов остаётся за единственным владельцем роли.
        PollScheduledUpdateCheck(now);

        if (!TryAcquireHostWatcherRole())
            return;

        ScanDumpFolders(now, /*immediateFlush=*/false);
    }
    catch (...)
    {
    }
}

void GlassCompat::HostFlushCrashAutoReportOnStop() noexcept
{
    try
    {
        if (TryAcquireHostWatcherRole())
            ScanDumpFolders(GetTickCount64(), /*immediateFlush=*/true);
        ReleaseHostWatcherRole();
    }
    catch (...)
    {
        ReleaseHostWatcherRole();
    }
}
