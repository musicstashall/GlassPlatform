#include <Windows.h>
#include "GlassSync.h"

#include <DebugLog.h>
#include <GlassModulePath.h>
#include <GlassShellMenuConstants.h>
#include <GlassShellRegistration.h>
#include <Helpers/SystemHelper.h>

#include "ShellSparsePackage.h"

#include <ShlObj.h>
#include <ShellApi.h>
#include <Shlwapi.h>

#include <atomic>
#include <cstdint>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

#pragma comment(lib, "shell32.lib")

EXTERN_C IMAGE_DOS_HEADER __ImageBase;

namespace
{
    std::atomic<bool> g_shellExtOpInProgress{ false };

    enum class OpMessageId : int
    {
        None = 0,
        Success = 1,
        TimedOut = 2,
        InconsistentState = 3,
        FailedToStart = 4,
        FailedToApply = 5,
        NeedsExplorerRestart = 6,
        SparseArtifactsMissing = 7,
        SparseSignerNotTrusted = 8,
        SparseDeploymentFailed = 9,
        FailedToRegister = 10,
        FailedToUnregister = 11,
        SparseExternalLocationConflict = 12,
    };

    std::atomic<int> g_lastOpMessageId{ static_cast<int>(OpMessageId::None) };

    struct ShellExtOpParams
    {
        bool registerNotUnregister = false;
    };

    // Result of a register call. Win10: regsvr32 (Registered). Win11: sparse
    // package (Registered) or, when it cannot be deployed for this user —
    // typically the msix signer is not trusted on this machine — the classic
    // Win32 IContextMenu keys (ClassicFallback; the sparse reason stays in
    // g_lastOpMessageId for diagnostics).
    enum class RegisterOutcome : int
    {
        Failed = 0,
        Registered = 1,
        ClassicFallback = 2,
    };

    // Installer helper exit code for a successful classic fallback: 'GPL\0' | OpMessageId
    // of the sparse failure (see SetupHelperFailureExitCode and GlassInstallUtil.cpp).
    constexpr DWORD kSetupClassicFallbackBase = 0x47504C00u;

    void SetLastOpMessage(OpMessageId id) noexcept
    {
        g_lastOpMessageId.store(static_cast<int>(id), std::memory_order_release);
    }

    [[nodiscard]] bool ResolveExeOutputDirectory(wchar_t* out, size_t cch) noexcept
    {
        if (!out || cch == 0)
            return false;
        out[0] = L'\0';
        wchar_t exe[MAX_PATH]{};
        if (::GetModuleFileNameW(nullptr, exe, MAX_PATH) == 0)
            return false;
        wchar_t* sl = wcsrchr(exe, L'\\');
        if (!sl)
            return false;
        *(sl + 1) = L'\0';
        return wcscpy_s(out, cch, exe) == 0;
    }


    [[nodiscard]] bool ResolveBundledGlassShellExtDll(
        wchar_t* out, size_t cch, const wchar_t* exactPlatformRoot) noexcept
    {
        if (!out || cch == 0)
            return false;
        if (exactPlatformRoot)
        {
            // Setup/Unins supply the already resolved root. Do not select a
            // different file near rundll32, the temporary helper, or another
            // registry value when this exact path is unavailable.
            const std::wstring exact = GlassShared::GlassModulePath::ResolveGlassModulePath(
                exactPlatformRoot, GlassShared::GlassShellMenu::kShellExtRelativePath,
                GlassShared::GlassModulePath::NativeModuleArch());
            return !exact.empty() && wcscpy_s(out, cch, exact.c_str()) == 0;
        }
        // <root>\GlassShellSparse\GlassShellExt.dll: рядом с процессом (платформа), у родителя
        // (GlassSettings\ → корень) или по InstallPath из реестра.
        std::wstring path = GlassShared::GlassModulePath::ResolveGlassModulePathNextToModule(
            nullptr, GlassShared::GlassShellMenu::kShellExtRelativePath);
        if (path.empty())
        {
            path = GlassShared::GlassModulePath::ResolveGlassModulePathNextToModule(
                reinterpret_cast<HMODULE>(&__ImageBase), GlassShared::GlassShellMenu::kShellExtRelativePath);
        }
        if (path.empty())
        {
            const wchar_t* valName =
#if defined(_WIN64)
                L"InstallPathX64";
            constexpr REGSAM machineView = KEY_WOW64_64KEY;
#else
                L"InstallPathX86";
            constexpr REGSAM machineView = KEY_WOW64_32KEY;
#endif
            const auto tryValue = [&](HKEY hive, REGSAM view, const wchar_t* name) noexcept {
                HKEY key = nullptr;
                if (::RegOpenKeyExW(hive, L"Software\\GlassPlatform", 0, KEY_READ | view, &key) != ERROR_SUCCESS)
                    return;
                wchar_t value[MAX_PATH]{};
                DWORD bytes = sizeof(value), type = 0;
                const LSTATUS status = ::RegQueryValueExW(key, name, nullptr, &type,
                    reinterpret_cast<LPBYTE>(value), &bytes);
                ::RegCloseKey(key);
                if (status == ERROR_SUCCESS && type == REG_SZ && value[0])
                    path = GlassShared::GlassModulePath::ResolveGlassModulePath(
                        value, GlassShared::GlassShellMenu::kShellExtRelativePath,
                        GlassShared::GlassModulePath::NativeModuleArch());
            };
            tryValue(HKEY_LOCAL_MACHINE, machineView, valName);
            if (path.empty()) tryValue(HKEY_LOCAL_MACHINE, machineView, L"InstallPath");
        }
        if (path.empty())
            return false;
        return wcscpy_s(out, cch, path.c_str()) == 0;
    }

    [[nodiscard]] bool RunHiddenCommandLine(_In_z_ wchar_t* commandLine, DWORD timeoutMs) noexcept
    {
        STARTUPINFOW si{};
        si.cb = sizeof(si);
        si.dwFlags = STARTF_USESHOWWINDOW;
        si.wShowWindow = SW_HIDE;
        PROCESS_INFORMATION pi{};
        if (!CreateProcessW(nullptr, commandLine, nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &si,
                &pi))
            return false;

        CloseHandle(pi.hThread);
        const DWORD wait = WaitForSingleObject(pi.hProcess, timeoutMs);
        DWORD exitCode = 1;
        if (wait == WAIT_TIMEOUT)
        {
            (void)::TerminateProcess(pi.hProcess, 1);
            (void)::WaitForSingleObject(pi.hProcess, 2000);
        }
        (void)GetExitCodeProcess(pi.hProcess, &exitCode);
        CloseHandle(pi.hProcess);
        if (wait != WAIT_OBJECT_0)
            return false;
        return exitCode == 0;
    }

    [[nodiscard]] bool RunRegsvr32(bool unregister, const wchar_t* exactPlatformRoot = nullptr) noexcept
    {
        wchar_t dllPath[MAX_PATH]{};
        if (!ResolveBundledGlassShellExtDll(dllPath, _countof(dllPath), exactPlatformRoot))
            return false;

        wchar_t sysdir[MAX_PATH]{};
        if (GetSystemDirectoryW(sysdir, MAX_PATH) == 0)
            return false;

        std::wstring cmd = L"\"";
        cmd += sysdir;
        cmd += L"\\regsvr32.exe\" ";
        cmd += unregister ? L"/u /s \"" : L"/s \"";
        cmd += dllPath;
        cmd += L"\"";

        std::vector<wchar_t> buf(cmd.begin(), cmd.end());
        buf.push_back(L'\0');
        return RunHiddenCommandLine(buf.data(), 20000);
    }

    [[nodiscard]] bool HasExistingShellRegistrationKeys() noexcept
    {
        using namespace GlassShared::GlassShellMenu;
        std::vector<std::wstring> keys;
        for (const wchar_t* root : {L"DesktopBackground", L"Directory\\Background"})
        {
            const std::wstring prefix = std::wstring(L"Software\\Classes\\") + root;
            keys.push_back(prefix + L"\\ShellEx\\ContextMenuHandlers\\" + kHandlerSubkeyName);
            keys.push_back(prefix + L"\\Shell\\" + kDesktopToggleVerbSubkey);
            keys.push_back(prefix + L"\\Shell\\" + kDesktopOpenConfigVerbSubkey);
        }
        for (const wchar_t* clsid : {kClsidStringBraced, kToggleExplorerClsidBraced, kOpenConfigExplorerClsidBraced})
            keys.push_back(std::wstring(L"Software\\Classes\\CLSID\\") + clsid);
        for (const auto& path : keys)
        {
            HKEY key = nullptr;
            const LSTATUS status = ::RegOpenKeyExW(HKEY_CURRENT_USER, path.c_str(), 0, KEY_READ, &key);
            if (key) ::RegCloseKey(key);
            // Unknown/access-denied means preserve, not replace.
            if (status == ERROR_SUCCESS || (status != ERROR_FILE_NOT_FOUND && status != ERROR_PATH_NOT_FOUND))
                return true;
        }
        return false;
    }

    [[nodiscard]] bool IsRegistryShellExtensionRegistered() noexcept
    {
        return Shared::GlassShellRegistration::IsLegacyContextMenuHandlerPresent();
    }

    [[nodiscard]] bool HasMatchingLegacyShellRegistration(const wchar_t* root) noexcept
    {
        if (!root || !root[0] || !IsRegistryShellExtensionRegistered())
            return false;
        const std::wstring expected=GlassShared::GlassModulePath::ResolveGlassModulePath(
            root,GlassShared::GlassShellMenu::kShellExtRelativePath,GlassShared::GlassModulePath::NativeModuleArch());
        if (expected.empty())
            return false;
        const std::wstring key=std::wstring(L"Software\\Classes\\CLSID\\")+
            GlassShared::GlassShellMenu::kClsidStringBraced+L"\\InprocServer32";
        wchar_t value[MAX_PATH]{};
        DWORD bytes=sizeof(value);
        if (::RegGetValueW(HKEY_CURRENT_USER,key.c_str(),nullptr,RRF_RT_REG_SZ,
                nullptr,value,&bytes)!=ERROR_SUCCESS || !value[0])
            return false;
        wchar_t a[MAX_PATH]{},b[MAX_PATH]{};
        const DWORD na=GetFullPathNameW(value,_countof(a),a,nullptr);
        const DWORD nb=GetFullPathNameW(expected.c_str(),_countof(b),b,nullptr);
        return na && na<_countof(a) && nb && nb<_countof(b) && _wcsicmp(a,b)==0;
    }

    [[nodiscard]] bool ExplorerCommandsBlockedOrUnknown() noexcept
    {
        constexpr wchar_t key[]=L"Software\\Microsoft\\Windows\\CurrentVersion\\Shell Extensions\\Blocked";
        for (const wchar_t* clsid : {GlassShared::GlassShellMenu::kToggleExplorerClsidBraced,
                                     GlassShared::GlassShellMenu::kOpenConfigExplorerClsidBraced})
        {
            DWORD bytes=0;
            const LSTATUS result=::RegGetValueW(HKEY_CURRENT_USER,key,clsid,RRF_RT_ANY,nullptr,nullptr,&bytes);
            if (result!=ERROR_FILE_NOT_FOUND && result!=ERROR_PATH_NOT_FOUND)
                return true; // present, or not safely inspectable
        }
        return false;
    }

    [[nodiscard]] bool IsWindows11OrGreater() noexcept
    {
        return Shared::SystemHelper::g_buildNumber >= 22000;
    }

    // Rule: the classic Win32 menu (HKCU ContextMenuHandlers + CLSID\InprocServer32) is
    // created and removed only by GlassShellExt.dll itself — DllRegisterServer /
    // DllUnregisterServer run through regsvr32. This helper launches regsvr32 for the
    // bundled DLL under the install root and reads the keys back; it never writes them.
    // Win10: the only registration. Win11: fallback when the sparse package cannot be
    // registered; the caller keeps the two variants mutually exclusive.
    [[nodiscard]] bool RegisterClassicViaRegsvr32(const wchar_t* exactPlatformRoot) noexcept
    {
        wchar_t dllPath[MAX_PATH]{};
        if (!ResolveBundledGlassShellExtDll(dllPath, _countof(dllPath), exactPlatformRoot))
        {
            DebugLog(DBG_ERROR, L"[GlassSettings][ShellExt] classic: GlassShellExt.dll не найден");
            return false;
        }

        if (!RunRegsvr32(false, exactPlatformRoot))
        {
            DebugLog(DBG_ERROR, L"[GlassSettings][ShellExt] classic: regsvr32 /s вернул ошибку (%ls)", dllPath);
            return false;
        }

        wchar_t actual[MAX_PATH]{};
        const bool verified = IsRegistryShellExtensionRegistered() &&
            Shared::GlassShellRegistration::TryGetLegacyContextMenuHandlerModule(actual, _countof(actual)) &&
            _wcsicmp(actual, dllPath) == 0;
        DebugLog(verified ? DBG_IMPORTANT : DBG_ERROR, L"[GlassSettings][ShellExt] classic: %ls (%ls)",
            verified ? L"зарегистрировано через regsvr32" : L"не подтверждено после regsvr32", dllPath);
        return verified;
    }

    // Removes the classic registration through DllUnregisterServer of the bundled DLL.
    // regsvr32 is never run for the module the keys point to: HKCU is user-writable and
    // this helper runs elevated. The single exception to "only the DLL touches the keys"
    // is a dangling registration with no bundled DLL to run — those keys of our own
    // CLSID are deleted directly, because nothing else could ever remove them.
    [[nodiscard]] bool UnregisterClassicViaRegsvr32(const wchar_t* exactPlatformRoot = nullptr) noexcept
    {
        if (!IsRegistryShellExtensionRegistered())
            return true;

        wchar_t dllPath[MAX_PATH]{};
        if (ResolveBundledGlassShellExtDll(dllPath, _countof(dllPath), exactPlatformRoot))
        {
            if (!RunRegsvr32(true, exactPlatformRoot))
                DebugLog(DBG_WARNING, L"[GlassSettings][ShellExt] classic: regsvr32 /u /s вернул ошибку (%ls)", dllPath);
        }
        else
        {
            DebugLog(DBG_WARNING,
                L"[GlassSettings][ShellExt] classic: GlassShellExt.dll отсутствует — висячие ключи нашего CLSID удаляются напрямую");
            Shared::GlassShellRegistration::RemoveLegacyContextMenuHandler();
        }

        const bool gone = !IsRegistryShellExtensionRegistered();
        if (!gone)
            DebugLog(DBG_ERROR, L"[GlassSettings][ShellExt] classic: регистрация осталась после снятия");
        return gone;
    }

    void CleanupLegacySparseKnownFlags() noexcept
    {
        static GlassOnce once;
        GlassCallOnce(once, []() noexcept
        {
            // Устаревший hive placement (Win32-конфигуратор); удаляем флаг sparse после миграции.
            static constexpr wchar_t kLegacyPlacementHive[] = L"Software\\GlassProject\\GlassConfig";
            HKEY hKey = nullptr;
            if (::RegOpenKeyExW(HKEY_CURRENT_USER, kLegacyPlacementHive, 0, KEY_SET_VALUE, &hKey) == ERROR_SUCCESS)
            {
                (void)::RegDeleteValueW(hKey, L"ShellExtSparseKnownRegistered");
                ::RegCloseKey(hKey);
            }
        });
    }

    [[nodiscard]] bool IsSparseShellPackageRegistered() noexcept
    {
        CleanupLegacySparseKnownFlags();
        return GlassSettings::ShellSparsePackage::IsSparsePackageInstalledForCurrentUser();
    }

    [[nodiscard]] bool IsWin11SparseRegistrationHealthy(bool sparsePm) noexcept
    {
        return sparsePm && !IsRegistryShellExtensionRegistered();
    }

    // Compact menu is live: a classic registration (our own fallback from an earlier run
    // without certificate trust) would duplicate the items in the legacy menu.
    void RemoveClassicAfterSparseSuccess(const wchar_t* exactPlatformRoot) noexcept
    {
        if (!IsRegistryShellExtensionRegistered())
            return;

        DebugLog(DBG_IMPORTANT,
            L"[GlassSettings][ShellExt] Win11: sparse зарегистрирован — снимаем классическую регистрацию (regsvr32 /u)");
        if (!UnregisterClassicViaRegsvr32(exactPlatformRoot))
            DebugLog(DBG_WARNING,
                L"[GlassSettings][ShellExt] Win11: после register остались legacy ContextMenuHandlers");
    }

    [[nodiscard]] bool IsWin11SparseUnregisterComplete() noexcept
    {
        return !IsRegistryShellExtensionRegistered() &&
               !GlassSettings::ShellSparsePackage::IsSparsePackageInstalledForCurrentUser();
    }

    [[nodiscard]] bool IsUnregisterArtifactsAbsent() noexcept
    {
        return !IsRegistryShellExtensionRegistered() &&
               !GlassSettings::ShellSparsePackage::IsSparsePackageInstalledForCurrentUser();
    }

    [[nodiscard]] bool WaitForBundledRegistrationState(bool expectedRegistered, bool classicOnWin11,
        DWORD timeoutMs, DWORD pollMs) noexcept
    {
        const DWORD step = pollMs == 0 ? 250 : pollMs;
        const DWORD started = GetTickCount();
        while (true)
        {
            const bool win11RegisterWait = expectedRegistered && IsWindows11OrGreater();
            const bool win11UnregisterWait = !expectedRegistered && IsWindows11OrGreater();

            if (win11RegisterWait && classicOnWin11)
            {
                if (IsRegistryShellExtensionRegistered())
                    return true;
            }
            else if (win11RegisterWait)
            {
                if (IsWin11SparseRegistrationHealthy(
                        GlassSettings::ShellSparsePackage::IsSparsePackageInstalledForCurrentUser()))
                    return true;
            }
            else if (win11UnregisterWait)
            {
                if (IsWin11SparseUnregisterComplete())
                    return true;
            }
            else
            {
                const bool actual = IsRegistryShellExtensionRegistered();
                if (actual == expectedRegistered)
                    return true;
            }

            if (!expectedRegistered && IsUnregisterArtifactsAbsent())
                return true;

            const DWORD elapsed = GetTickCount() - started;
            if (elapsed >= timeoutMs)
            {
                if (!expectedRegistered && IsUnregisterArtifactsAbsent())
                    return true;
                SetLastOpMessage(OpMessageId::TimedOut);
                return false;
            }
            ::Sleep(step);
        }
    }

    void SetLastOpMessageFromSparseError() noexcept
    {
        switch (GlassSettings::ShellSparsePackage::GetLastSparsePackageError())
        {
        case GlassSettings::ShellSparsePackage::SparsePackageError::ArtifactsMissing:
            SetLastOpMessage(OpMessageId::SparseArtifactsMissing);
            break;
        case GlassSettings::ShellSparsePackage::SparsePackageError::SignerNotTrusted:
            SetLastOpMessage(OpMessageId::SparseSignerNotTrusted);
            break;
        case GlassSettings::ShellSparsePackage::SparsePackageError::DeploymentFailed:
            SetLastOpMessage(OpMessageId::SparseDeploymentFailed);
            break;
        case GlassSettings::ShellSparsePackage::SparsePackageError::ExternalLocationConflict:
            SetLastOpMessage(OpMessageId::SparseExternalLocationConflict);
            break;
        default:
            SetLastOpMessage(OpMessageId::FailedToRegister);
            break;
        }
    }

    [[nodiscard]] RegisterOutcome RegisterBundledDllQuietImpl(const wchar_t* exactPlatformRoot = nullptr) noexcept
    {
        SetLastOpMessage(OpMessageId::None);
        if (IsWindows11OrGreater())
        {
            if (GlassSettings::ShellSparsePackage::RegisterSparsePackageQuiet(exactPlatformRoot))
            {
                RemoveClassicAfterSparseSuccess(exactPlatformRoot);
                SetLastOpMessage(OpMessageId::Success);
                return RegisterOutcome::Registered;
            }

            SetLastOpMessageFromSparseError();
            const auto sparseReason = static_cast<OpMessageId>(g_lastOpMessageId.load(std::memory_order_acquire));
            if (sparseReason == OpMessageId::SparseExternalLocationConflict)
            {
                // The package exists for another root/user: a classic entry would hide the conflict.
                DebugLog(DBG_ERROR, L"[GlassSettings][ShellExt] register: sparse conflict, без classic fallback");
                return RegisterOutcome::Failed;
            }

            DebugLog(DBG_WARNING,
                L"[GlassSettings][ShellExt] register: sparse package failed (id=%d, hr=0x%08X) — classic fallback",
                static_cast<int>(sparseReason),
                static_cast<unsigned>(GlassSettings::ShellSparsePackage::GetLastSparseDeploymentHr()));
            if (!RegisterClassicViaRegsvr32(exactPlatformRoot))
                return RegisterOutcome::Failed;
            // g_lastOpMessageId keeps the sparse reason (why the compact menu is unavailable).
            return RegisterOutcome::ClassicFallback;
        }

        if (!RunRegsvr32(false, exactPlatformRoot))
        {
            SetLastOpMessage(OpMessageId::FailedToRegister);
            return RegisterOutcome::Failed;
        }

        SetLastOpMessage(OpMessageId::Success);
        return RegisterOutcome::Registered;
    }

    [[nodiscard]] bool UnregisterBundledDllQuietImpl(const wchar_t* exactPlatformRoot = nullptr) noexcept
    {
        SetLastOpMessage(OpMessageId::None);

        if (exactPlatformRoot)
        {
            // The versioned Setup/Unins route must never use the general
            // cross-user/package-stub cleanup used by the Settings UI.
            if (IsWindows11OrGreater())
            {
                const bool sparseOk =
                    GlassSettings::ShellSparsePackage::UnregisterInstallerSparsePackageQuiet(exactPlatformRoot);
                // Classic fallback of this root (the pre-check refused foreign keys).
                if (HasMatchingLegacyShellRegistration(exactPlatformRoot))
                    (void)UnregisterClassicViaRegsvr32(exactPlatformRoot);
                return sparseOk && !HasMatchingLegacyShellRegistration(exactPlatformRoot);
            }
            if (!HasExistingShellRegistrationKeys())
                return true;
            return HasMatchingLegacyShellRegistration(exactPlatformRoot) &&
                RunRegsvr32(true,exactPlatformRoot) && !IsRegistryShellExtensionRegistered();
        }

        if (IsWindows11OrGreater())
        {
            if (IsSparseShellPackageRegistered() ||
                GlassSettings::ShellSparsePackage::IsSparsePackageInstalledForCurrentUser())
            {
                if (!GlassSettings::ShellSparsePackage::UnregisterSparsePackageQuiet(exactPlatformRoot))
                {
                    SetLastOpMessageFromSparseError();
                    if (static_cast<OpMessageId>(g_lastOpMessageId.load(std::memory_order_acquire)) ==
                        OpMessageId::None)
                        SetLastOpMessage(OpMessageId::FailedToUnregister);
                    if (GlassSettings::ShellSparsePackage::IsSparsePackageInstalledForCurrentUser())
                        return false;
                }
            }

            (void)UnregisterClassicViaRegsvr32(exactPlatformRoot);

            if (IsRegistryShellExtensionRegistered())
            {
                SetLastOpMessage(OpMessageId::InconsistentState);
                return false;
            }

            if (GlassSettings::ShellSparsePackage::IsSparsePackageInstalledForCurrentUser())
            {
                SetLastOpMessage(OpMessageId::InconsistentState);
                return false;
            }

            SetLastOpMessage(OpMessageId::Success);
            return true;
        }

        if (IsSparseShellPackageRegistered() ||
            GlassSettings::ShellSparsePackage::IsSparsePackageInstalledForCurrentUser())
        {
            if (!GlassSettings::ShellSparsePackage::UnregisterSparsePackageQuiet(exactPlatformRoot))
            {
                SetLastOpMessageFromSparseError();
                if (static_cast<OpMessageId>(g_lastOpMessageId.load(std::memory_order_acquire)) ==
                    OpMessageId::None)
                    SetLastOpMessage(OpMessageId::FailedToUnregister);
                if (GlassSettings::ShellSparsePackage::IsSparsePackageInstalledForCurrentUser())
                    return false;
            }
        }

        (void)UnregisterClassicViaRegsvr32(exactPlatformRoot);

        if (IsRegistryShellExtensionRegistered())
        {
            SetLastOpMessage(OpMessageId::InconsistentState);
            return false;
        }

        if (!GlassSettings::ShellSparsePackage::IsSparsePackageInstalledForCurrentUser())
        {
            SetLastOpMessage(OpMessageId::Success);
            return true;
        }

        SetLastOpMessage(OpMessageId::InconsistentState);
        return false;
    }

    DWORD WINAPI ShellExtWorkerThread(LPVOID param) noexcept
    {
        const auto params = std::unique_ptr<ShellExtOpParams>{ static_cast<ShellExtOpParams*>(param) };
        if (!params)
        {
            SetLastOpMessage(OpMessageId::FailedToStart);
            g_shellExtOpInProgress.store(false, std::memory_order_release);
            return 1;
        }

        bool ok = false;
        bool classic = false;
        if (params->registerNotUnregister)
        {
            const RegisterOutcome outcome = RegisterBundledDllQuietImpl();
            ok = outcome != RegisterOutcome::Failed;
            classic = outcome == RegisterOutcome::ClassicFallback;
        }
        else
        {
            ok = UnregisterBundledDllQuietImpl();
        }
        if (ok && params->registerNotUnregister)
            ok = WaitForBundledRegistrationState(true, classic, 15000, 250);
        else if (ok && !params->registerNotUnregister)
            ok = WaitForBundledRegistrationState(false, false, 3000, 250);

        if (!ok && static_cast<OpMessageId>(g_lastOpMessageId.load(std::memory_order_acquire)) == OpMessageId::None)
            SetLastOpMessage(params->registerNotUnregister ? OpMessageId::FailedToRegister : OpMessageId::FailedToUnregister);

        g_shellExtOpInProgress.store(false, std::memory_order_release);
        return ok ? 0 : 1;
    }

    std::wstring ReadRundllCommand(LPWSTR cmdLine)
    {
        if (!cmdLine || !cmdLine[0]) return {};
        const auto first = static_cast<unsigned>(cmdLine[0]);
        const bool wideAscii = first < 128
            && (cmdLine[0] == L'/' || cmdLine[0] == L'-' || cmdLine[0] == L'"' || cmdLine[0] == L' ');
        if (wideAscii) return cmdLine;
        const char* ansi = reinterpret_cast<const char*>(cmdLine);
        const int count = ::MultiByteToWideChar(CP_ACP, 0, ansi, -1, nullptr, 0);
        if (count <= 1) return {};
        std::wstring parsed(static_cast<size_t>(count), L'\0');
        if (::MultiByteToWideChar(CP_ACP, 0, ansi, -1, parsed.data(), count) != count) return {};
        parsed.pop_back(); // MultiByteToWideChar included the terminator.
        return parsed;
    }

    bool ParseInstallerShellArguments(LPWSTR cmdLine, bool& unregister, std::wstring& root) noexcept
    {
        unregister = false;
        root.clear();
        try
        {
            const std::wstring args = L"GlassShellHelper " + ReadRundllCommand(cmdLine);
            int count = 0;
            LPWSTR* values = ::CommandLineToArgvW(args.c_str(), &count);
            if (!values) return false;
            struct Guard { LPWSTR* p; ~Guard() { ::LocalFree(p); } } guard{values};
            if (count != 4 || _wcsicmp(values[2], L"/installroot") != 0 || !values[3][0] ||
                ::PathIsRelativeW(values[3])) return false;
            if (_wcsicmp(values[1], L"/unregister") == 0) unregister = true;
            else if (_wcsicmp(values[1], L"/register") != 0) return false;
            root = values[3];
            return true;
        }
        catch (...) { root.clear(); return false; }
    }

}

extern "C" __declspec(dllexport) BOOL WINAPI GlassSettings_BeginShellExtensionChange(BOOL registerNotUnregister) noexcept
{
    bool expected = false;
    if (!g_shellExtOpInProgress.compare_exchange_strong(
            expected, true, std::memory_order_acq_rel, std::memory_order_acquire))
    {
        SetLastOpMessage(OpMessageId::FailedToStart);
        return FALSE;
    }

    auto params = std::make_unique<ShellExtOpParams>();
    params->registerNotUnregister = registerNotUnregister != FALSE;

    HANDLE hThread = ::CreateThread(nullptr, 0, ShellExtWorkerThread, params.release(), 0, nullptr);
    if (!hThread)
    {
        SetLastOpMessage(OpMessageId::FailedToStart);
        g_shellExtOpInProgress.store(false, std::memory_order_release);
        return FALSE;
    }

    ::CloseHandle(hThread);
    return TRUE;
}

extern "C" __declspec(dllexport) BOOL WINAPI GlassSettings_IsShellExtensionOperationInProgress() noexcept
{
    return g_shellExtOpInProgress.load(std::memory_order_acquire) ? TRUE : FALSE;
}

extern "C" __declspec(dllexport) DWORD WINAPI GlassSettings_GetShellExtensionLastOpMessageId() noexcept
{
    return static_cast<DWORD>(g_lastOpMessageId.load(std::memory_order_acquire));
}

extern "C" __declspec(dllexport) DWORD WINAPI GlassSettings_CopyShellExtensionLastErrorMessage(
    wchar_t* buffer,
    DWORD cch) noexcept
{
    if (!buffer || cch == 0)
        return 0;

    buffer[0] = L'\0';
    return 0;
}

extern "C" __declspec(dllexport) void WINAPI GlassSettings_NotifyShellCachesAfterRegistrationChange() noexcept
{
    ::SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST | SHCNF_FLUSHNOWAIT, nullptr, nullptr);

    wchar_t desktopDir[MAX_PATH]{};
    if (SUCCEEDED(::SHGetFolderPathW(nullptr, CSIDL_DESKTOPDIRECTORY, nullptr, SHGFP_TYPE_CURRENT, desktopDir)))
        ::SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATH | SHCNF_FLUSHNOWAIT, desktopDir, nullptr);
}

extern "C" __declspec(dllexport) void CALLBACK GlassSettings_ShellExtRegisterW(
    HWND,
    HINSTANCE,
    LPWSTR cmdLine,
    int) noexcept
{
#ifdef _M_IX86
#pragma comment(linker, "/EXPORT:GlassSettings_ShellExtRegisterW=_GlassSettings_ShellExtRegisterW@16")
#endif
    const std::wstring parsed = ReadRundllCommand(cmdLine);
    const bool unregister = parsed.find(L"/unregister") != std::wstring::npos
        || parsed.find(L"-u") != std::wstring::npos;
    const bool setup = parsed.find(L"/setup") != std::wstring::npos;
    if (setup && !unregister && (HasExistingShellRegistrationKeys() ||
        GlassSettings::ShellSparsePackage::IsSparsePackageInstalledForCurrentUser())) {
        // Explicit sentinel: distinguish an intentional no-op from rundll32 loader errors.
        ::ExitProcess(0x47505245u);
    }
    const bool ok = unregister ? UnregisterBundledDllQuietImpl()
                               : RegisterBundledDllQuietImpl() != RegisterOutcome::Failed;
    GlassSettings_NotifyShellCachesAfterRegistrationChange();
    ::ExitProcess(ok ? 0u : 1u);
}

namespace
{
    // Exit code of the installer helper after a failed register/unregister.
    // The installer only shows it in its log and on the finish page, so the
    // code must stay distinguishable from the no-op sentinels (0x4750xxxx with
    // non-zero bits 8..15), from the classic-fallback success code
    // (0x47504C00 | OpMessageId, see kSetupClassicFallbackBase) and from
    // rundll32 loader failures (small values):
    //   0x8xxxxxxx          - HRESULT of the failed package deployment call;
    //   0x47500000 | id     - OpMessageId when the failure had no HRESULT
    //                         (missing artifacts, regsvr32 failure, ...);
    //   1                   - nothing more specific is known.
    [[nodiscard]] DWORD SetupHelperFailureExitCode() noexcept
    {
        const HRESULT hr = GlassSettings::ShellSparsePackage::GetLastSparseDeploymentHr();
        if (FAILED(hr)) return static_cast<DWORD>(hr);
        const int id = g_lastOpMessageId.load(std::memory_order_acquire);
        if (id <= static_cast<int>(OpMessageId::Success) || id > 0xFF) return 1u;
        return 0x47500000u | static_cast<DWORD>(id);
    }
}

// Versioned entry point: unlike the legacy GlassSettings UI API, the installer
// must use its resolved InstallPath without searching other candidate folders.
namespace { bool g_reportSetupRemovalNoop=false; }

extern "C" __declspec(dllexport) void CALLBACK GlassSettings_ShellExtRegisterSetupV1W(
    HWND, HINSTANCE, LPWSTR cmdLine, int) noexcept
{
#ifdef _M_IX86
#pragma comment(linker, "/EXPORT:GlassSettings_ShellExtRegisterSetupV1W=_GlassSettings_ShellExtRegisterSetupV1W@16")
#endif
    bool unregister = false;
    std::wstring root;
    if (!ParseInstallerShellArguments(cmdLine, unregister, root)) ::ExitProcess(1u);
    if (!unregister)
    {
        // Preserve existing registrations only when they actually match the
        // selected root. Never silently report an unrelated/partial one as OK.
        constexpr DWORD kExisting=0x47505245u;
        constexpr DWORD kConflict=0x47504346u;
        const bool keys=HasExistingShellRegistrationKeys();
        if (IsWindows11OrGreater())
        {
            using GlassSettings::ShellSparsePackage::InstallerSparseState;
            const auto sparse=GlassSettings::ShellSparsePackage::QueryInstallerSparseState(root.c_str());
            if (sparse==InstallerSparseState::Matching && !keys && !ExplorerCommandsBlockedOrUnknown() &&
                GlassSettings::ShellSparsePackage::InstallerSparseHasVerifiedMenu(root.c_str()))
                ::ExitProcess(kExisting);
            // Our own classic fallback for this exact root (earlier run without certificate
            // trust) is not a conflict: the sparse package is attempted again and, on success,
            // replaces the classic keys; otherwise they are rewritten in place.
            const bool classicOurs=keys && HasMatchingLegacyShellRegistration(root.c_str());
            if (sparse!=InstallerSparseState::Absent || (keys && !classicOurs))
                ::ExitProcess(kConflict);
        }
        else if (keys)
        {
            ::ExitProcess(HasMatchingLegacyShellRegistration(root.c_str()) ? kExisting : kConflict);
        }
    }
    else
    {
        // Both Unins and rollback must refuse to remove a registration that
        // belongs to a different root/user or cannot be inspected safely.
        constexpr DWORD kConflict=0x47504346u;
        const bool keys=HasExistingShellRegistrationKeys();
        if (IsWindows11OrGreater())
        {
            using GlassSettings::ShellSparsePackage::InstallerSparseState;
            const auto sparse=GlassSettings::ShellSparsePackage::QueryInstallerSparseState(root.c_str());
            if(!keys && sparse==InstallerSparseState::Absent)::ExitProcess(g_reportSetupRemovalNoop?0x47504E4Fu:0u); // Preserve old export ABI.
            const bool classicOurs=keys && HasMatchingLegacyShellRegistration(root.c_str());
            if ((sparse!=InstallerSparseState::Absent && sparse!=InstallerSparseState::Matching) ||
                (keys && !classicOurs))
                ::ExitProcess(kConflict);
        }
        else if(!keys)::ExitProcess(g_reportSetupRemovalNoop?0x47504E4Fu:0u);
        else if (keys && !HasMatchingLegacyShellRegistration(root.c_str()))
        {
            ::ExitProcess(kConflict);
        }
    }
    DWORD exitCode = 0;
    if (unregister)
    {
        if (!UnregisterBundledDllQuietImpl(root.c_str()))
            exitCode = SetupHelperFailureExitCode();
    }
    else
    {
        switch (RegisterBundledDllQuietImpl(root.c_str()))
        {
        case RegisterOutcome::Registered:
            break;
        case RegisterOutcome::ClassicFallback:
            // Success with a reduced menu: the installer reports why the compact menu is unavailable.
            exitCode = kSetupClassicFallbackBase |
                (static_cast<DWORD>(g_lastOpMessageId.load(std::memory_order_acquire)) & 0xFFu);
            break;
        default:
            exitCode = SetupHelperFailureExitCode();
            break;
        }
    }
    GlassSettings_NotifyShellCachesAfterRegistrationChange();
    ::ExitProcess(exitCode);
}

// Opt-in reporting ABI. Old Setup/Unins callers keep the old success code 0.
extern "C" __declspec(dllexport) void CALLBACK GlassSettings_ShellExtUnregisterReportSetupV1W(
    HWND hwnd,HINSTANCE instance,LPWSTR cmdLine,int show) noexcept
{
#ifdef _M_IX86
#pragma comment(linker, "/EXPORT:GlassSettings_ShellExtUnregisterReportSetupV1W=_GlassSettings_ShellExtUnregisterReportSetupV1W@16")
#endif
    g_reportSetupRemovalNoop=true;
    GlassSettings_ShellExtRegisterSetupV1W(hwnd,instance,cmdLine,show);
}

// Trusts the author certificate that signs GlassShellSparse.msix (LocalMachine\TrustedPeople) on the
// user's explicit choice — the GlassSettings notice button. Returns
// ShellSparsePackage::SparseSignerTrustResult (0 added, 1 already trusted, 2 msix missing, 3 unsigned,
// 4 signer is not the author, 5 store failed — lastErrorOut, 6 unknown) or 7 on Windows 10, where the
// sparse package and therefore the certificate are not used. subjectOut (optional) receives the signer.
extern "C" __declspec(dllexport) DWORD WINAPI GlassSettings_TrustShellSignerV1(
    wchar_t* subjectOut, DWORD cchSubject, DWORD* lastErrorOut) noexcept
{
    if (subjectOut && cchSubject)
        subjectOut[0] = L'\0';
    if (lastErrorOut)
        *lastErrorOut = 0;
    if (!IsWindows11OrGreater())
        return 7u;
    return static_cast<DWORD>(
        GlassSettings::ShellSparsePackage::TrustSparseSigner(nullptr, subjectOut, cchSubject, lastErrorOut));
}

namespace
{
    // Exit code base of GlassSettings_ShellSignerTrustSetupV1W failures: 0x47535400 | SparseSignerTrustResult.
    constexpr DWORD kSetupSignerTrustFailureBase = 0x47535400u;

    bool ParseInstallerRootArgument(LPWSTR cmdLine, std::wstring& root) noexcept
    {
        root.clear();
        try
        {
            const std::wstring args = L"GlassShellHelper " + ReadRundllCommand(cmdLine);
            int count = 0;
            LPWSTR* values = ::CommandLineToArgvW(args.c_str(), &count);
            if (!values) return false;
            struct Guard { LPWSTR* p; ~Guard() { ::LocalFree(p); } } guard{values};
            if (count != 3 || _wcsicmp(values[1], L"/installroot") != 0 || !values[2][0] ||
                ::PathIsRelativeW(values[2])) return false;
            root = values[2];
            return true;
        }
        catch (...) { root.clear(); return false; }
    }
}

// Setup entry point (rundll32, elevated): the user accepted the certificate page, so the signer of
// <root>\GlassShellSparse\GlassShellSparse.msix is added to LocalMachine\TrustedPeople before the
// menu is registered. Exit code 0 = added or already trusted; 0x47535400 | result otherwise; 1 = bad
// arguments. Setup turns a failure into a finish-page note, never into a rollback.
extern "C" __declspec(dllexport) void CALLBACK GlassSettings_ShellSignerTrustSetupV1W(
    HWND, HINSTANCE, LPWSTR cmdLine, int) noexcept
{
#ifdef _M_IX86
#pragma comment(linker, "/EXPORT:GlassSettings_ShellSignerTrustSetupV1W=_GlassSettings_ShellSignerTrustSetupV1W@16")
#endif
    std::wstring root;
    if (!ParseInstallerRootArgument(cmdLine, root)) ::ExitProcess(1u);
    using GlassSettings::ShellSparsePackage::SparseSignerTrustResult;
    wchar_t subject[256]{};
    DWORD lastError = 0;
    const SparseSignerTrustResult result =
        GlassSettings::ShellSparsePackage::TrustSparseSigner(root.c_str(), subject, _countof(subject), &lastError);
    DebugLog(result == SparseSignerTrustResult::Added || result == SparseSignerTrustResult::AlreadyTrusted
                 ? DBG_IMPORTANT : DBG_ERROR,
        L"[GlassSettings][ShellSparse] setup trust signer: result=%d lastError=%lu subject=%ls root=%ls",
        static_cast<int>(result), lastError, subject[0] ? subject : L"-", root.c_str());
    if (result == SparseSignerTrustResult::Added || result == SparseSignerTrustResult::AlreadyTrusted)
        ::ExitProcess(0u);
    ::ExitProcess(kSetupSignerTrustFailureBase | (static_cast<DWORD>(result) & 0xFFu));
}
