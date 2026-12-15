#include "CompatPch.h"
#include "HostCrashAutoReport.h"

#include <cstdio>
#include <cwctype>
#include <iterator>
#include <unordered_set>

namespace
{
    constexpr wchar_t kSettingsKeyPath[] = L"Software\\StanislavKa\\GlassPlatform\\GlassSettings";
    constexpr wchar_t kInstallKeyPath[] = L"Software\\GlassPlatform";
    constexpr wchar_t kWatcherMutexName[] = L"Local\\GlassPlatform.HostAutoReportWatcher";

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

    HANDLE g_watcherMutex = nullptr;
    bool g_ownsWatcherMutex = false;
    bool g_baselineReady = false;
    ULONGLONG g_hostStartTickMs = 0;
    ULONGLONG g_nextDumpPollMs = 0;
    ULONGLONG g_nextUpdatePollMs = 0;
    ULONGLONG g_lastUpdateLaunchMs = 0;

    std::unordered_set<std::wstring> g_seenDumps;
    std::unordered_map<std::wstring, PendingDumpState> g_pendingDumps;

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

    [[nodiscard]] std::wstring ResolveGlassSettingsExePath()
    {
        auto tryRoot = [](const std::wstring& root) -> std::wstring {
            const std::wstring clean = TrimTrailingSlashes(root);
            if (clean.empty())
                return {};
            const std::wstring nested = clean + L"\\GlassSettings\\GlassSettings.exe";
            if (IsExistingFile(nested))
                return nested;
            const std::wstring flat = clean + L"\\GlassSettings.exe";
            if (IsExistingFile(flat))
                return flat;
            return {};
        };

        // 1. Относительно каталога текущей GlassCompat.dll (работает и в Build\, и в Program Files).
        HMODULE selfMod = nullptr;
        if (GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                reinterpret_cast<LPCWSTR>(&ResolveGlassSettingsExePath),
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

    [[nodiscard]] std::vector<std::wstring> ResolveDumpFolders()
    {
        std::vector<std::wstring> folders;
        wchar_t localAppData[MAX_PATH * 2]{};
        const DWORD len = GetEnvironmentVariableW(L"LOCALAPPDATA", localAppData, static_cast<DWORD>(std::size(localAppData)));
        if (len == 0 || len >= std::size(localAppData))
            return folders;

        const std::wstring base = TrimTrailingSlashes(std::wstring(localAppData, len));
        folders.push_back(base + L"\\GlassPlatform\\Crashes");
        folders.push_back(base + L"\\CrashDumps");
        return folders;
    }

    [[nodiscard]] std::wstring DefaultReportPathForDump(const std::wstring& dumpPath)
    {
        if (dumpPath.size() > 4 &&
            _wcsicmp(dumpPath.c_str() + dumpPath.size() - 4, L".dmp") == 0)
        {
            return dumpPath.substr(0, dumpPath.size() - 4) + L".report.txt";
        }
        return dumpPath + L".report.txt";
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

    bool LaunchGlassSettingsDetached(const std::wstring& exePath, const std::wstring& args) noexcept
    {
        if (exePath.empty())
            return false;

        try
        {
            std::wstring cmdLine = L"\"" + exePath + L"\" " + args;
            std::vector<wchar_t> mutableCmd(cmdLine.begin(), cmdLine.end());
            mutableCmd.push_back(L'\0');

            STARTUPINFOW si{};
            si.cb = sizeof(si);
            si.dwFlags = STARTF_USESHOWWINDOW;
            si.wShowWindow = SW_HIDE;

            PROCESS_INFORMATION pi{};
            const std::wstring workDir = ParentDirectory(exePath);
            const BOOL ok = CreateProcessW(
                exePath.c_str(),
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

    void ScanDumpFolders(ULONGLONG nowTickMs, bool immediateFlush)
    {
        DWORD enabled = 0;
        DWORD autoGen = 0;
        if (!ReadHkcuDword(L"CrashReportEnabled", enabled) || enabled == 0 ||
            !ReadHkcuDword(L"CrashReportAutoGenerate", autoGen) || autoGen == 0)
        {
            g_baselineReady = false;
            g_seenDumps.clear();
            g_pendingDumps.clear();
            return;
        }

        const auto folders = ResolveDumpFolders();
        if (folders.empty())
            return;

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

        std::wstring gsExe;
        bool gsExeChecked = false;
        auto getGsExe = [&]() -> const std::wstring& {
            if (!gsExeChecked)
            {
                gsExeChecked = true;
                gsExe = ResolveGlassSettingsExePath();
            }
            return gsExe;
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

                const std::wstring& exe = getGsExe();
                if (!exe.empty())
                {
                    const bool launched = LaunchGlassSettingsDetached(exe, L"--auto-report \"" + full + L"\"");
#if defined(GLASS_ENABLE_LOGGING) && !defined(GLASS_LOG_SERVER)
                    DebugLog(
                        DBG_IMPORTANT,
                        L"[GlassCompat][Host] Auto-report launch=%d dump=%s",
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

    [[nodiscard]] bool TryParseIsoUtcToFileTime(const std::wstring& iso, ULONGLONG& outFt) noexcept
    {
        outFt = 0;
        if (iso.size() < 19)
            return false;

        unsigned year = 0, month = 0, day = 0, hour = 0, minute = 0, second = 0;
        if (swscanf_s(iso.c_str(), L"%u-%u-%uT%u:%u:%u", &year, &month, &day, &hour, &minute, &second) != 6)
            return false;

        SYSTEMTIME st{};
        st.wYear = static_cast<WORD>(year);
        st.wMonth = static_cast<WORD>(month);
        st.wDay = static_cast<WORD>(day);
        st.wHour = static_cast<WORD>(hour);
        st.wMinute = static_cast<WORD>(minute);
        st.wSecond = static_cast<WORD>(second);

        FILETIME ft{};
        if (!SystemTimeToFileTime(&st, &ft))
            return false;

        outFt = FileTimeToU64(ft);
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

        DWORD notifyEnabled = 0;
        if (!ReadHkcuDword(L"WindowsNotificationsEnabled", notifyEnabled) || notifyEnabled == 0)
            return;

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

        const ULONGLONG nowFt = NowFileTimeU64();
        auto isValueDue = [&](const wchar_t* valueName) -> bool {
            const std::wstring iso = ReadRegString(HKEY_CURRENT_USER, kSettingsKeyPath, valueName);
            ULONGLONG lastCheckFt = 0;
            return !TryParseIsoUtcToFileTime(iso, lastCheckFt)
                || nowFt <= lastCheckFt
                || (nowFt - lastCheckFt) >= interval100ns;
        };

        if (!isValueDue(L"GlassUpdateLastCheckUtc") && !isValueDue(L"SecureUxThemeUpdateLastCheckUtc"))
            return;

        const std::wstring exe = ResolveGlassSettingsExePath();
        if (!exe.empty())
        {
            if (LaunchGlassSettingsDetached(exe, L"--check-updates-silent"))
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

        if (!TryAcquireHostWatcherRole())
            return;

        ScanDumpFolders(now, /*immediateFlush=*/false);
        PollScheduledUpdateCheck(now);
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
