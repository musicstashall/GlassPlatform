#pragma once
#include "GlassInstallMsi.h"
#include "GlassMaintenanceCache.h"
#include "GlassDownloadCache.h"
#include "GlassInstallLog.h"
#include <array>
#include <functional>
#include <string>
#include <vector>

// Retires the discontinued GlassSymbols-x64.msi and GlassSymbols-x86.msi products.
// Platform PDB MSI packages are no longer shipped; crash dump reports resolve
// first-party modules offline on developer machines using RVA + RSDS identities.
// When Setup runs on a machine that still has legacy GlassSymbols-{x64,x86} MSI
// packages installed or cached from an earlier release, this helper uninstalls
// them safely (only in a verified single-context state), removes any orphan ARP
// entries, purges cached MSI/.sha256 files from maintenance directories, and
// removes stale entries from the download cache. Best-effort: never blocks or
// rolls back the user's committed plan.
namespace GlassLegacySymbolsCleanup {

struct LegacySpec {
    const wchar_t* productCode;
    const wchar_t* fileName;
};

inline constexpr std::array<LegacySpec, 2> kSpecs{{
    {GlassInstallMsi::kLegacySymbolsX64, L"GlassSymbols-x64.msi"},
    {GlassInstallMsi::kLegacySymbolsX86, L"GlassSymbols-x86.msi"},
}};

struct Result {
    bool installedBefore = false;
    bool uninstalled = false;
    bool uninstallFailed = false;
    std::size_t removedCachedFiles = 0;
    bool removedDownloadEntry = false;
};

// Injectable callbacks allow full unit testing without touching the host OS.
struct Ops {
    std::function<bool(const wchar_t* productCode)> isInstalled;
    std::function<GlassInstallMsi::ProductPathCheck(const wchar_t* productCode, std::wstring& detail)> checkContexts;
    std::function<bool(const wchar_t* productCode, UINT* resultCode)> uninstall;
    std::function<void(const wchar_t* productCode)> removeOrphanArp;
    // Returns directories to inspect for cached MSI files (e.g. Current, Retained, Previous, Staging).
    std::function<std::vector<std::wstring>()> maintenanceDirectories;
    std::function<bool(const std::wstring& dir)> isTrustedDirectory;
    std::function<bool(const std::wstring& path)> isTrustedFile;
    std::function<std::vector<std::wstring>(const std::wstring& dir)> listFiles;
    std::function<std::wstring(const std::wstring& msiPath)> readMsiProductCode;
    std::function<bool(const std::wstring& path)> deleteFile;
    std::function<bool(const std::wstring& fileName)> removeDownloadCacheEntry;
    std::function<void(const std::wstring& line)> log;
};

namespace Detail {
inline bool EqualsIgnoreCase(const std::wstring& a, const wchar_t* b) noexcept {
    if (!b) return false;
    std::size_t i = 0;
    for (; b[i] != L'\0'; ++i) {
        if (i >= a.size()) return false;
        wchar_t ca = a[i];
        wchar_t cb = b[i];
        if (ca >= L'A' && ca <= L'Z') ca = static_cast<wchar_t>(ca + (L'a' - L'A'));
        if (cb >= L'A' && cb <= L'Z') cb = static_cast<wchar_t>(cb + (L'a' - L'A'));
        if (ca != cb) return false;
    }
    return i == a.size();
}

inline bool EndsWithIgnoreCase(const std::wstring& text, const wchar_t* suffix) noexcept {
    if (!suffix) return false;
    std::size_t n = 0;
    while (suffix[n] != L'\0') ++n;
    if (text.size() < n) return false;
    return EqualsIgnoreCase(text.substr(text.size() - n), suffix);
}

inline bool RemoveCachedForSpec(const Ops& ops, const LegacySpec& spec, Result& out) {
    if (!ops.maintenanceDirectories || !ops.listFiles || !ops.deleteFile) return true;
    const auto dirs = ops.maintenanceDirectories();
    for (const auto& dir : dirs) {
        if (dir.empty()) continue;
        if (ops.isTrustedDirectory && !ops.isTrustedDirectory(dir)) {
            if (ops.log) ops.log(L"Legacy GlassSymbols cleanup: skipped untrusted directory " + dir);
            continue;
        }
        const auto names = ops.listFiles(dir);
        for (const auto& name : names) {
            if (!EndsWithIgnoreCase(name, L".msi")) continue;
            const std::wstring fullPath = dir + L"\\" + name;
            if (ops.isTrustedFile && !ops.isTrustedFile(fullPath)) continue;
            bool match = EqualsIgnoreCase(name, spec.fileName);
            if (!match && ops.readMsiProductCode) {
                const auto code = ops.readMsiProductCode(fullPath);
                if (!code.empty() && EqualsIgnoreCase(code, spec.productCode)) match = true;
            }
            if (!match) continue;
            if (ops.deleteFile(fullPath)) {
                ++out.removedCachedFiles;
                if (ops.log) ops.log(L"Legacy GlassSymbols cleanup: removed cached MSI " + fullPath);
                // Remove corresponding .sha256 receipt if present and trusted.
                const std::wstring receipt = fullPath + L".sha256";
                if (!ops.isTrustedFile || ops.isTrustedFile(receipt)) {
                    (void)ops.deleteFile(receipt);
                }
            } else if (ops.log) {
                ops.log(L"Legacy GlassSymbols cleanup: failed to remove cached MSI " + fullPath);
            }
        }
    }
    return true;
}
} // namespace Detail

inline Result Run(const Ops& ops) noexcept {
    Result r;
    try {
        for (const auto& spec : kSpecs) {
            bool installed = ops.isInstalled && ops.isInstalled(spec.productCode);
            if (installed) {
                r.installedBefore = true;
                std::wstring detail;
                const auto ctx = ops.checkContexts
                    ? ops.checkContexts(spec.productCode, detail)
                    : GlassInstallMsi::ProductPathCheck::Safe;
                if (ctx != GlassInstallMsi::ProductPathCheck::Safe) {
                    r.uninstallFailed = true;
                    if (ops.log) {
                        ops.log(std::wstring(L"Legacy GlassSymbols cleanup: refused uninstall of ") +
                            spec.fileName + L" (context check unsafe" +
                            (detail.empty() ? L")" : L": " + detail + L")"));
                    }
                } else if (ops.uninstall) {
                    UINT msiCode = 0;
                    const bool ok = ops.uninstall(spec.productCode, &msiCode);
                    if (ok) {
                        r.uninstalled = true;
                        if (ops.log) {
                            ops.log(std::wstring(L"Legacy GlassSymbols cleanup: uninstalled ") +
                                spec.fileName + L" (" + spec.productCode + L")");
                        }
                    } else {
                        r.uninstallFailed = true;
                        if (ops.log) {
                            ops.log(std::wstring(L"Legacy GlassSymbols cleanup: uninstall of ") +
                                spec.fileName + L" failed code=" + std::to_wstring(msiCode));
                        }
                    }
                }
            }

            // Re-check presence: only remove orphan ARP and cached repair MSIs
            // for this product if it is no longer registered.
            const bool stillInstalled = ops.isInstalled && ops.isInstalled(spec.productCode);
            if (!stillInstalled) {
                if (ops.removeOrphanArp) ops.removeOrphanArp(spec.productCode);
                Detail::RemoveCachedForSpec(ops, spec, r);
                if (ops.removeDownloadCacheEntry && ops.removeDownloadCacheEntry(spec.fileName)) {
                    r.removedDownloadEntry = true;
                }
            }
        }
    } catch (...) {
        if (ops.log) ops.log(L"Legacy GlassSymbols cleanup: unexpected exception ignored");
    }
    return r;
}

inline Result Run() noexcept {
    Ops ops;
    ops.isInstalled = [](const wchar_t* code) { return GlassInstallMsi::IsProductInstalled(code); };
    ops.checkContexts = [](const wchar_t* code, std::wstring& detail) {
        return GlassInstallMsi::CheckProductContexts(code, detail);
    };
    ops.uninstall = [](const wchar_t* code, UINT* resultCode) {
        return GlassInstallMsi::UninstallProduct(code, nullptr, resultCode);
    };
    ops.removeOrphanArp = [](const wchar_t* code) { GlassInstallMsi::RemoveOrphanUninstallEntry(code); };
    ops.maintenanceDirectories = []() -> std::vector<std::wstring> {
        const auto root = GlassMaintenanceCache::Root();
        if (root.empty()) return {};
        return {root + L"\\Current", root + L"\\Retained", root + L"\\Previous", root + L"\\Staging"};
    };
    ops.isTrustedDirectory = [](const std::wstring& dir) {
        return GetFileAttributesW(dir.c_str()) != INVALID_FILE_ATTRIBUTES &&
            GlassMaintenanceCache::TrustedDirectory(dir);
    };
    ops.isTrustedFile = [](const std::wstring& path) {
        const DWORD a = GetFileAttributesW(path.c_str());
        return a != INVALID_FILE_ATTRIBUTES &&
            !(a & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) &&
            GlassMaintenanceCache::TrustedPath(path, false);
    };
    ops.listFiles = [](const std::wstring& dir) -> std::vector<std::wstring> {
        std::vector<std::wstring> out;
        WIN32_FIND_DATAW fd{};
        HANDLE h = FindFirstFileW((dir + L"\\*").c_str(), &fd);
        if (h == INVALID_HANDLE_VALUE) return out;
        do {
            if (fd.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) continue;
            out.emplace_back(fd.cFileName);
        } while (FindNextFileW(h, &fd));
        FindClose(h);
        return out;
    };
    ops.readMsiProductCode = [](const std::wstring& msiPath) {
        GlassMaintenanceCache::Identity id{};
        return GlassMaintenanceCache::ReadMsiIdentity(msiPath, id) ? id.productCode : std::wstring{};
    };
    ops.deleteFile = [](const std::wstring& path) { return DeleteFileW(path.c_str()) != FALSE; };
    ops.removeDownloadCacheEntry = [](const std::wstring& fileName) {
        return GlassDownloadCache::Remove(fileName);
    };
    ops.log = [](const std::wstring& line) { GlassInstallLog::Line(line); };
    return Run(ops);
}

} // namespace GlassLegacySymbolsCleanup
