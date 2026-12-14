#pragma once
#include <windows.h>
#include <string>
#include "GlassDownloadCache.h"
#include "GlassInstallLog.h"
#include "GlassInstallMsi.h"
#include "GlassInstallUtil.h"
#include "GlassMaintenanceCache.h"

// Automatic retirement of the discontinued OpenGlassResources-x64 MSI package.
// Invoked during Setup plan execution: uninstalls any legacy per-machine
// OpenGlassResources-x64 MSI, cleans orphan ARP entries and an empty legacy
// OpenGlass\Resources directory, and purges OpenGlassResources-x64.msi (plus
// its .sha256 binding) from the maintenance and download caches.
namespace GlassLegacyResourcesCleanup {

inline constexpr wchar_t kLegacyMsiFileName[] = L"OpenGlassResources-x64.msi";

struct Report {
    bool productFound = false;
    bool uninstalled = false;
    bool emptyDirRemoved = false;
    unsigned cacheFilesRemoved = 0;
    bool ok = true;
};

namespace Detail {

inline bool PurgeFolder(const std::wstring& folder, Report& report) noexcept {
    const DWORD attr = GetFileAttributesW(folder.c_str());
    if (attr == INVALID_FILE_ATTRIBUTES) {
        const DWORD err = GetLastError();
        if (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND)
            return true;
        report.ok = false;
        return false;
    }
    if (!GlassMaintenanceCache::TrustedDirectory(folder)) {
        report.ok = false;
        return false;
    }
    WIN32_FIND_DATAW data{};
    HANDLE find = FindFirstFileW((folder + L"\\*.msi").c_str(), &data);
    if (find == INVALID_HANDLE_VALUE) {
        const DWORD err = GetLastError();
        if (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND)
            return true;
        report.ok = false;
        return false;
    }
    bool folderOk = true;
    do {
        if (data.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT))
            continue;
        const std::wstring file = folder + L"\\" + data.cFileName;
        if (!GlassMaintenanceCache::TrustedPath(file, false))
            continue;
        bool isLegacy = (_wcsicmp(data.cFileName, kLegacyMsiFileName) == 0);
        if (!isLegacy) {
            std::wstring code, version;
            if (GlassMaintenanceCache::Identity(file, code, version) &&
                _wcsicmp(code.c_str(), GlassInstallMsi::kLegacyOpenGlassResourcesX64) == 0) {
                isLegacy = true;
            }
        }
        if (!isLegacy)
            continue;
        if (DeleteFileW(file.c_str())) {
            ++report.cacheFilesRemoved;
            GlassInstallLog::LineFormat(L"Legacy OpenGlassResources cleanup: removed cached MSI %s", file.c_str());
        } else {
            folderOk = false;
            report.ok = false;
            GlassInstallLog::LineFormat(L"Legacy OpenGlassResources cleanup: failed to delete %s (error=%lu)",
                file.c_str(), GetLastError());
            continue;
        }
        const std::wstring receipt = file + L".sha256";
        if (GetFileAttributesW(receipt.c_str()) != INVALID_FILE_ATTRIBUTES) {
            if (!GlassMaintenanceCache::TrustedPath(receipt, false) || !DeleteFileW(receipt.c_str())) {
                folderOk = false;
                report.ok = false;
            }
        }
    } while (FindNextFileW(find, &data));
    if (GetLastError() != ERROR_NO_MORE_FILES) {
        folderOk = false;
        report.ok = false;
    }
    FindClose(find);
    return folderOk;
}

inline void RemoveEmptyLegacyResourcesDir(Report& report) noexcept {
    GlassInstallUtil::InstallRoots roots{};
    if (!GlassInstallUtil::ResolveInstallRoots(roots) || roots.openGlass.empty())
        return;
    const std::wstring legacyDir = roots.openGlass + L"\\Resources";
    const DWORD attr = GetFileAttributesW(legacyDir.c_str());
    if (attr == INVALID_FILE_ATTRIBUTES || !(attr & FILE_ATTRIBUTE_DIRECTORY) ||
        (attr & FILE_ATTRIBUTE_REPARSE_POINT)) {
        return;
    }
    if (RemoveDirectoryW(legacyDir.c_str())) {
        report.emptyDirRemoved = true;
        GlassInstallLog::LineFormat(L"Legacy OpenGlassResources cleanup: removed empty directory %s", legacyDir.c_str());
    }
}

} // namespace Detail

inline Report Run() noexcept {
    Report report{};
    const auto* code = GlassInstallMsi::kLegacyOpenGlassResourcesX64;

    // 1. Uninstall any legacy OpenGlassResources-x64 MSI product if installed safely.
    if (GlassInstallMsi::IsProductInstalled(code)) {
        report.productFound = true;
        std::wstring detail;
        if (GlassInstallMsi::CheckProductContexts(code, detail) == GlassInstallMsi::ProductPathCheck::Safe) {
            UINT msiCode = ERROR_SUCCESS;
            if (GlassInstallMsi::UninstallProduct(code, nullptr, &msiCode)) {
                report.uninstalled = true;
                GlassInstallLog::Line(L"Legacy OpenGlassResources-x64 MSI uninstalled automatically.");
            } else {
                report.ok = false;
                GlassInstallLog::LineFormat(L"Legacy OpenGlassResources-x64 MSI uninstall failed (code=%u).", msiCode);
            }
        } else {
            report.ok = false;
            GlassInstallLog::LineFormat(L"Legacy OpenGlassResources-x64 MSI uninstall skipped: %s", detail.c_str());
        }
    }

    // Never purge repair sources while the MSI product is still registered.
    if (GlassInstallMsi::IsProductInstalled(code)) {
        return report;
    }

    // 2. Clean orphan ARP entry and empty legacy installation directory.
    GlassInstallMsi::RemoveOrphanUninstallEntry(code);
    Detail::RemoveEmptyLegacyResourcesDir(report);

    // 3. Remove OpenGlassResources-x64.msi from the maintenance cache folders.
    {
        GlassMaintenanceCache::CacheLock lock;
        const std::wstring root = GlassMaintenanceCache::Root();
        if (lock.acquired && !root.empty()) {
            const DWORD rootAttr = GetFileAttributesW(root.c_str());
            if (rootAttr != INVALID_FILE_ATTRIBUTES && GlassMaintenanceCache::TrustedDirectory(root)) {
                for (const auto* name : {L"Current", L"Retained", L"Previous", L"Staging"}) {
                    Detail::PurgeFolder(root + L"\\" + name, report);
                }
            }
        }
    }

    // 4. Remove OpenGlassResources-x64.msi from the download cache and downloads.json.
    if (!GlassDownloadCache::Remove(kLegacyMsiFileName)) {
        report.ok = false;
    }

    return report;
}

} // namespace GlassLegacyResourcesCleanup
