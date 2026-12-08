#include "GlassInstallUnlock.h"
#include "GlassInstallUtil.h"
#include "GlassInstallLog.h"
#include <ForceUnloadAgent.h>
#include <ForceUnloadGlassModules.h>
#include <GlassModuleRelease.h>
#include <GlassPlatformTask.h>
#include <InjectModuleScan.h>
#include <InjectProcessMap.h>
#include <shlwapi.h>
#include <tlhelp32.h>
#include <cwchar>
#include <iterator>

namespace {

namespace GP = GlassShared::GlassPlatformTask;

bool IsExplorerExeName(const wchar_t* exe) noexcept {
    return exe && _wcsicmp(exe, L"explorer.exe") == 0;
}

bool IsProtectedProcess(const wchar_t* exe) noexcept {
    if (!exe || !exe[0]) return true;
    const wchar_t* blocked[] = {
        L"System", L"Registry", L"smss.exe", L"csrss.exe", L"wininit.exe",
        L"services.exe", L"lsass.exe", L"winlogon.exe", L"dwm.exe",
        L"fontdrvhost.exe", L"Memory Compression", L"Secure System",
        L"GlassSetup.exe", L"unins000.exe",
    };
    for (const wchar_t* name : blocked)
        if (_wcsicmp(exe, name) == 0) return true;
    return false;
}

bool QueryTargetIsNative64(DWORD pid, bool& native64) noexcept {
    native64 = false;
    BOOL selfWow = FALSE;
    if (!IsWow64Process(GetCurrentProcess(), &selfWow)) return false;
    if (!selfWow) return true; // this Win32 wizard is on 32-bit Windows
    HANDLE process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (!process) return false;
    BOOL targetWow = FALSE;
    const BOOL ok = IsWow64Process(process, &targetWow);
    CloseHandle(process);
    if (!ok) return false;
    native64 = !targetWow;
    return true;
}

struct ProcessGuard {
    HANDLE handle = nullptr;
    ~ProcessGuard() { if (handle) CloseHandle(handle); }
};

bool OpenMatchingProcess(DWORD pid, const wchar_t* expected, ProcessGuard& guard) noexcept {
    if (!pid || !expected || !*expected) return false;
    guard.handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, FALSE, pid);
    if (!guard.handle) return false;
    wchar_t path[32768]{};
    DWORD length = static_cast<DWORD>(std::size(path));
    const bool alive = WaitForSingleObject(guard.handle, 0) == WAIT_TIMEOUT;
    if (!alive || !QueryFullProcessImageNameW(guard.handle, 0, path, &length)) return false;
    const wchar_t* name = wcsrchr(path, L'\\');
    // Keep the handle until the action completes, preventing PID reuse after
    // this identity check from targeting an unrelated process.
    return _wcsicmp(name ? name + 1 : path, expected) == 0;
}

std::vector<GlassInstallUnlock::ModuleHolder> ScanNativeOneShot(
    const std::wstring& x64Dir,
    const std::wstring& x86Dir,
    bool& failed,
    const std::atomic_bool* cancelRequested) {
    failed = false;
    std::vector<GlassInstallUnlock::ModuleHolder> holders;
    BOOL selfWow = FALSE;
    if (!IsWow64Process(GetCurrentProcess(), &selfWow)) {
        failed = true;
        GlassInstallLog::LineFormat(L"Unlocker: could not determine process architecture (%lu)", GetLastError());
        return holders;
    }
    if (!selfWow) return holders;
    const std::wstring dll = GlassInstallUtil::NativeDllForArch(GP::PlatformArch::X64, x64Dir, x86Dir);
    const std::wstring rundll = GlassInstallUtil::NativeRundll64();
    if (dll.empty() || rundll.empty()) {
        failed = true;
        GlassInstallLog::Line(dll.empty()
            ? L"Unlocker: x64 GlassSettings.Native.dll not found"
            : L"Unlocker: Sysnative rundll32.exe not found");
        return holders;
    }
    std::wstring tempDir;
    if (!GlassInstallUtil::CreateSecureTempDirectory(L"GlassScan",tempDir)) {
        failed = true;
        return holders;
    }
    const std::wstring outPath=tempDir+L"\\scan.tsv";
    const std::wstring cmd = L"\"" + rundll + L"\" \"" + dll
        + L"\",GlassSettings_UnlockerW /scanGlassModulesSetup \"" + outPath + L"\"";
    DWORD exitCode = 1;
    if (!GlassInstallUtil::RunHiddenCommand(cmd, &exitCode, 120000, nullptr, nullptr, cancelRequested) || exitCode != 0) {
        failed = true;
        GlassInstallLog::LineFormat(L"Unlocker: x64 scan failed, exit %lu", exitCode);
    }
    HANDLE out = CreateFileW(outPath.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL, nullptr);
    if (out != INVALID_HANDLE_VALUE) {
        LARGE_INTEGER size{};
        if (!GetFileSizeEx(out, &size) || size.QuadPart < 0 || size.QuadPart > 1024 * 1024) {
            failed = true;
        } else {
            std::string bytes(static_cast<size_t>(size.QuadPart), '\0');
            DWORD got = 0;
            std::wstring failDiag;
            if (!bytes.empty() && (!ReadFile(out, bytes.data(), static_cast<DWORD>(bytes.size()), &got, nullptr) || got != bytes.size())) {
                failed = true;
            } else if (GlassInstallWatch::FindNativeFailLine(bytes, failDiag)) {
                // The helper appends "#fail <diag>" after the rows it managed to write.
                failed = true;
                GlassInstallLog::LineFormat(L"Unlocker: x64 scan failed: %s", failDiag.c_str());
            } else if (!failed && !GlassInstallWatch::ParseNativePipeUtf8(bytes, holders)) {
                failed = true;
            }
        }
        CloseHandle(out);
    } else {
        failed = true;
    }
    if (failed) GlassInstallLog::Line(L"Unlocker: x64 scan output missing, incomplete or invalid");
    DeleteFileW(outPath.c_str());
    RemoveDirectoryW(tempDir.c_str());
    return holders;
}

} // namespace

namespace GlassInstallUnlock {

bool TargetIsWow64(DWORD pid) noexcept {
    HANDLE process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (!process) return false;
    BOOL wow = FALSE;
    const BOOL ok = IsWow64Process(process, &wow);
    CloseHandle(process);
    return ok && wow == TRUE;
}

void MergeInto(std::vector<ModuleHolder>& holders, const ModuleHolder& add) {
    if (add.pid == 0 || add.modules.empty()) return;
    if (_wcsicmp(add.exe.c_str(), L"GlassSetup.exe") == 0) return;
    if (_wcsicmp(add.exe.c_str(), L"unins000.exe") == 0) return;
    for (auto& h : holders) {
        if (h.pid != add.pid) continue;
        if (!add.exe.empty()) h.exe = add.exe;
        GlassInstallWatch::MergeModuleTokens(h.modules, add.modules);
        return;
    }
    ModuleHolder fresh{add.pid, add.exe, {}};
    GlassInstallWatch::MergeModuleTokens(fresh.modules, add.modules);
    holders.push_back(std::move(fresh));
}

std::vector<ModuleHolder> CollectHolders(
    const std::wstring& x64Dir,
    const std::wstring& x86Dir,
    bool scanNativeX64,
    bool& nativeScanFailed,
    const std::atomic_bool* cancelRequested) noexcept {
    nativeScanFailed = false;
    std::vector<ModuleHolder> holders;
    if (!GlassInstallWatch::CollectInProcessHolders(holders)) {
        nativeScanFailed = true;
        return holders;
    }
    if (cancelRequested && cancelRequested->load(std::memory_order_acquire)) return holders;
    if (scanNativeX64) {
        bool failed = false;
        const auto nativeRows = ScanNativeOneShot(x64Dir, x86Dir, failed, cancelRequested);
        for (const auto& native : nativeRows)
            MergeInto(holders, native);
        nativeScanFailed = nativeScanFailed || failed;
    }
    return holders;
}

std::wstring FormatHolders(const std::vector<ModuleHolder>& holders) {
    std::wstring text;
    const size_t limit = holders.size() < 24 ? holders.size() : 24;
    for (size_t i = 0; i < limit; ++i) {
        if (!text.empty()) text += L"\r\n";
        text += holders[i].exe;
        if (TargetIsWow64(holders[i].pid))
            text += L" (86)";
        text += L" (PID ";
        text += std::to_wstring(holders[i].pid);
        text += L"): ";
        text += holders[i].modules;
    }
    if (holders.size() > limit)
        text += L"\r\n…";
    return text;
}

BOOL CALLBACK PostCloseForProcess(HWND hwnd, LPARAM param) {
    DWORD windowPid = 0;
    GetWindowThreadProcessId(hwnd, &windowPid);
    if (windowPid == static_cast<DWORD>(param)) PostMessageW(hwnd, WM_CLOSE, 0, 0);
    return TRUE;
}

void CloseProcessWindows(DWORD pid) noexcept {
    EnumWindows(PostCloseForProcess, static_cast<LPARAM>(pid));
}

bool ForceUnloadHolder(const ModuleHolder& holder, const std::wstring& x64Dir,
    const std::wstring& x86Dir) noexcept {
    const DWORD pid = holder.pid;
    if (pid == GetCurrentProcessId()) {
        (void)Shared::InjectProcessMap::SignalUnloadRequest(pid);
        return false; // never force-unload the installer itself
    }
    if (IsProtectedProcess(holder.exe.c_str())) return false;
    ProcessGuard process;
    if (!OpenMatchingProcess(pid, holder.exe.c_str(), process)) {
        GlassInstallLog::LineFormat(L"Unlocker: holder identity changed or is unavailable, pid %lu", pid);
        return false;
    }
    if (_wcsicmp(holder.exe.c_str(), L"GlassSettings.exe") == 0) {
        CloseProcessWindows(pid);
        return false;
    }
    if (IsExplorerExeName(holder.exe.c_str())) {
        // Stage 1 never force-unloads the shell. Even if a caller reaches this
        // helper directly, explorer goes through the shared soft policy only.
        (void)Shared::GlassModuleRelease::ReleaseHolder(pid, holder.exe.c_str());
        return false;
    }
    if (Shared::InjectProcessMap::SignalUnloadRequest(pid))
        Sleep(500);

    bool native64 = false;
    if (!QueryTargetIsNative64(pid, native64)) return false;
    if (!native64) {
#ifdef GLASS_SETUP_NATIVE_MONITOR
        // Use the same x86 GlassSettings.Native instance that performs the
        // scan, rather than a second installer-specific unload implementation.
        return GlassInstallWatch::ForceUnloadInLocalNative(pid);
#else
        const auto result = Shared::ForceUnloadGlassModules::ForceUnload(pid);
        if (result == Shared::ForceUnloadGlassModules::ForceUnloadResult::Ok)
            return true;
        if (result == Shared::ForceUnloadGlassModules::ForceUnloadResult::NeedsX86Agent) {
            // The uninstaller uses the same resolved InstallPath as MSI and
            // never replaces it with a task or another registry candidate.
            const std::wstring compat = GlassInstallUtil::TrimTrailingSlashes(x86Dir) + L"\\GlassCompat.dll";
            if (x86Dir.empty() || !GlassInstallUtil::IsSafeInstallPath(compat)) return false;
            return Shared::ForceUnloadAgent::SpawnX86ForceUnloadAgent(pid, x86Dir.c_str());
        }
        return false;
#endif
    }

    const std::wstring dll = GlassInstallUtil::NativeDllForArch(GP::PlatformArch::X64, x64Dir, x86Dir);
    const std::wstring rundll = GlassInstallUtil::NativeRundll64();
    if (dll.empty() || rundll.empty()) return false;
    const std::wstring command = L"\"" + rundll + L"\" \"" + dll + L"\",GlassSettings_UnlockerW /forceUnload "
        + std::to_wstring(pid);
    DWORD exitCode = 1;
    if (!GlassInstallUtil::RunHiddenCommand(command, &exitCode, 20000)) return false;
    return exitCode == 0;
}

// Stage 2 runs the SAME policy object as GlassSettings instead of a private
// installer copy: per holder the Native export GlassSettings_ReleaseHolderStage ->
// Shared::GlassModuleRelease::ReleaseHolder. If the trusted installed Native is
// unavailable, Setup calls the linked-in copy of that same shared function, so the
// policy cannot drift between GlassSettings and Setup.
bool UnlockProcess(DWORD pid, const wchar_t* exe,
    const std::atomic_bool* cancelRequested) noexcept {
    if (!pid || !exe || !*exe) return false;
    if (cancelRequested && cancelRequested->load(std::memory_order_acquire)) return false;
    if (pid == GetCurrentProcessId()) return false;
    if (IsProtectedProcess(exe)) return false;
#ifdef GLASS_SETUP_NATIVE_MONITOR
    if (GlassInstallWatch::BeginLocalNativeMonitor()) {
        const int stage = GlassInstallWatch::ReleaseHolderInLocalNative(pid, exe);
        GlassInstallLog::LineFormat(L"Unlocker: stop pid=%lu exe=%s via native: stage %d", pid, exe, stage);
        return stage > 0 && stage != 4;
    }
#endif
    // Native unavailable: same shared policy, linked into Setup/Unins.
    const auto stage = Shared::GlassModuleRelease::ReleaseHolder(pid, exe);
    GlassInstallLog::LineFormat(L"Unlocker: stop pid=%lu exe=%s via shared policy: %d",
        pid, exe, static_cast<int>(stage));
    return stage != Shared::GlassModuleRelease::StageResult::NotStarted
        && stage != Shared::GlassModuleRelease::StageResult::Failed;
}

unsigned ForceUnloadHolders(const std::vector<ModuleHolder>& holders,
    const std::wstring& x64Dir, const std::wstring& x86Dir,
    const std::atomic_bool* cancelRequested) noexcept {
    unsigned done = 0;
    for (const auto& holder : holders) {
        if (cancelRequested && cancelRequested->load(std::memory_order_acquire)) break;
        if (holder.pid == 0) continue;
        if (IsExplorerExeName(holder.exe.c_str())) {
            // Explorer is never force-unloaded: the shell keeps its INCONTEXT
            // reference and stage 2 is the only allowed treatment for it.
            GlassInstallLog::Line(L"Unlocker: explorer holder left to the process stage");
            continue;
        }
        if (ForceUnloadHolder(holder, x64Dir, x86Dir)) ++done;
    }
    GlassInstallLog::LineFormat(L"Unlocker: force unload reported success for %u of %u holders",
        done, static_cast<unsigned>(holders.size()));
    return done;
}

bool UnlockProcesses(const std::vector<ModuleHolder>& holders,
    const std::atomic_bool* cancelRequested) noexcept {
    bool acted = false;
    for (const auto& holder : holders) {
        if (cancelRequested && cancelRequested->load(std::memory_order_acquire)) break;
        if (holder.pid == 0 || holder.exe.empty()) continue;
        if (UnlockProcess(holder.pid, holder.exe.c_str(), cancelRequested)) acted = true;
    }
    return acted;
}

} // namespace GlassInstallUnlock
