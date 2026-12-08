#pragma once

#include <windows.h>
#include <atomic>
#include <functional>
#include <string>

namespace GlassInstallMsi {

inline constexpr wchar_t kProductSymbolsX64[] = L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5078}";
inline constexpr wchar_t kProductSymbolsX86[] = L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5079}";
inline constexpr wchar_t kProductOpenGlassResourcesX64[] = L"{6D6046DB-6B28-4F2C-8A7D-EB6CF13CBBD9}";
inline constexpr wchar_t kProductPlatformX64[] = L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5071}";
inline constexpr wchar_t kProductPlatformX86[] = L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5072}";
inline constexpr wchar_t kProductOpenGlass[]   = L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5073}";
inline constexpr wchar_t kProductSettingsX64[] = L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5074}";
inline constexpr wchar_t kProductSettingsX86[] = L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5075}";
inline constexpr wchar_t kProductSecureUxThemeX64[] = L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5076}";
inline constexpr wchar_t kProductSecureUxThemeX86[] = L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5077}";
inline constexpr wchar_t kLegacyPlatformX64[] = L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5061}";
inline constexpr wchar_t kLegacyPlatformX86[] = L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5062}";
inline constexpr wchar_t kLegacyOpenGlass[]   = L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5063}";

// Re-enumerates only fixed managed families; never patches the vendor MSI.
bool RefreshManagedArp(const std::wstring& x64Dir,const std::wstring& x86Dir,
    const std::wstring& openGlassDir) noexcept;
struct ProgressSink;
bool MsiSuccess(UINT code) noexcept;
bool IsProductInstalled(const wchar_t* productCode) noexcept;
// Снимает запись «Установка и удаление», если MSI продукта уже не зарегистрирован (хвост после PatchArp).
void RemoveOrphanUninstallEntry(const wchar_t* productCode) noexcept;
// Progress/cancellation are optional; rollback always uses the non-cancellable form.
bool UninstallProduct(const wchar_t* productCode, ProgressSink* progress = nullptr,
    UINT* resultCode = nullptr) noexcept;

// Read-only protocol check, not a replacement for package identity/trust verification.
bool SupportsResourcesBeforeOpenGlass(const std::wstring& msiPath) noexcept;
std::wstring ProductCodeFromMsiPath(const std::wstring& msiPath);
std::wstring KnownProductCodeFromFileName(const std::wstring& msiPath);
std::wstring ResolveProductCode(const std::wstring& msiPath);

std::wstring BuildInstallPropertyString(const std::wstring& installDir, bool restoreNoCab);
std::wstring UninsExePathForProduct(const std::wstring& productCode, const std::wstring& installDir);
bool PatchArpUninstallString(const std::wstring& productCode, const std::wstring& installDir) noexcept;

bool CopyLocalPackage(const wchar_t* productCode, const std::wstring& destPath,
    const std::atomic_bool* cancelled = nullptr) noexcept;

enum class ProductPathCheck { Safe, OutsideRoot, Unverifiable, Cancelled };
// Older MSI APIs select a context implicitly. Reject duplicates or instances
// belonging to other users rather than checking one and modifying another.
ProductPathCheck CheckProductContexts(const wchar_t* productCode, std::wstring& detail,
    const std::atomic_bool* cancelled = nullptr) noexcept;
// Read the copied MSI database and installed component key paths. Do not run a
// product with unknown or foreign file locations through uninstall/rollback.
ProductPathCheck CheckProductFileRoots(const wchar_t* productCode, const std::wstring& cachedMsi,
    const std::wstring& fixedRoot, std::wstring& detail,
    const std::atomic_bool* cancelled = nullptr) noexcept;

bool PrepareRestoreMsiCopy(const std::wstring& sourceMsi, const std::wstring& destMsi) noexcept;

struct ProgressSink {
    std::function<void(const std::wstring& label, int percentUnits)> onProgress;
    std::function<void(const std::wstring&)> onError;
    const std::atomic<bool>* cancelRequested = nullptr;
    std::wstring label;
    int base = 0;
    int span = 0;
    int total = 0;
    int sofar = 0;
    bool script = false;
    bool forward = true;
    bool cancellationSent = false;
};

UINT InstallProduct(const std::wstring& msiPath, const std::wstring& props, ProgressSink* progress) noexcept;

std::wstring QueryDisplayVersion(const wchar_t* productCode) noexcept;

} // namespace GlassInstallMsi
