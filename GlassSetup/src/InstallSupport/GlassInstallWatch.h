#pragma once

#include <windows.h>
#include <atomic>
#include <string>
#include <vector>

namespace GlassInstallWatch {

struct ModuleHolder {
    DWORD pid = 0;
    std::wstring exe;
    std::wstring modules;
};

#ifdef GLASS_SETUP_NATIVE_MONITOR
// Load the trusted installed x86 GlassSettings.Native into Setup for this monitoring
// session. Free it before any later MSI removal or rollback.
bool BeginLocalNativeMonitor() noexcept;
void EndLocalNativeMonitor() noexcept;
bool ForceUnloadInLocalNative(DWORD pid) noexcept;
/// Этап 2 через тот же доверенный Native: GlassSettings_ReleaseHolderStage ->
/// Shared::GlassModuleRelease::ReleaseHolder (одинаково с GlassSettings).
/// Возвращает StageResult как int; -1 — экспорт недоступен.
int ReleaseHolderInLocalNative(DWORD pid, const wchar_t* exe) noexcept;
#endif

// Local scan plus the GlassSettings process list; false means the result is incomplete.
bool CollectInProcessHolders(std::vector<ModuleHolder>& holders) noexcept;

// Токенизированное слияние списка модулей ("GlassCompat.dll, UICompat.dll") без коллизий подстрок.
void MergeModuleTokens(std::wstring& into, const std::wstring& add);

// Один resident /watchGlassModules + локальный скан до timeoutMs или пока держателей нет.
// nativeScanFailed also reports an incomplete selected-architecture scan or a broken helper protocol.
// scanLocal controls the x86 Setup-side scan independently of the x64 resident helper.
bool WaitUntilClearOrTimeout(
    DWORD timeoutMs,
    const std::wstring& x64Dir,
    const std::wstring& x86Dir,
    bool scanNativeX64,
    std::vector<ModuleHolder>& lastHolders,
    bool& nativeScanFailed,
    const std::atomic<bool>* cancelRequested = nullptr, bool scanLocal = true) noexcept;

bool ParseNativePipeUtf8(const std::string& bytes, std::vector<ModuleHolder>& holders);

// "#fail <diag>": the x64 helper's strict scan stopped (its last line before
// exit). diag receives the UTF-8 text as wide characters ("-" when empty).
bool ParseNativeFailLine(const std::string& line, std::wstring& diag);
// Any "#fail" line within a complete helper output (one-shot scan file).
bool FindNativeFailLine(const std::string& bytes, std::wstring& diag);

} // namespace GlassInstallWatch
