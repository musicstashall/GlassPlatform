#!/usr/bin/env python3
"""Compile actual GlassLegacyResourcesCleanup::Run() and 9-slot DownloadCache migration.

Win32, MSI, and filesystem APIs are mocked; verifies fail-closed context check,
idempotent no-op when absent, orphan ARP cleanup, empty directory pruning,
maintenance/download cache cleanup (Current/Retained/Previous/Staging + .sha256 + Identity),
and legacy 9-slot/7-slot downloads.json migration.
"""
from pathlib import Path
import shutil
import subprocess
import tempfile

root = Path(__file__).resolve().parents[2]
cleanup_hdr = (root / "GlassSetup/src/InstallSupport/GlassLegacyResourcesCleanup.h").read_text(encoding="utf-8")
cleanup_body = cleanup_hdr[cleanup_hdr.index("namespace GlassLegacyResourcesCleanup"):]

download_hdr = (root / "GlassSetup/src/InstallSupport/GlassDownloadCache.h").read_text(encoding="utf-8")
parse_start = download_hdr.index('        const auto json = nlohmann::json::parse(text, nullptr, false);')
parse_end = download_hdr.index('        return true;', parse_start) + len('        return true;')
parse_body = download_hdr[parse_start:parse_end]

harness = r'''
#include <array>
#include <cassert>
#include <cstdint>
#include <cwchar>
#include <iostream>
#include <map>
#include <set>
#include <string>
#include <vector>
#include "GlassSetup/third_party/nlohmann/json.hpp"

using DWORD = std::uint32_t;
using UINT = unsigned;
using HANDLE = int;
constexpr HANDLE INVALID_HANDLE_VALUE = -1;
constexpr DWORD INVALID_FILE_ATTRIBUTES = 0xffffffffu;
constexpr DWORD FILE_ATTRIBUTE_DIRECTORY = 0x10u;
constexpr DWORD FILE_ATTRIBUTE_REPARSE_POINT = 0x400u;
constexpr DWORD ERROR_SUCCESS = 0u;
constexpr DWORD ERROR_FILE_NOT_FOUND = 2u;
constexpr DWORD ERROR_PATH_NOT_FOUND = 3u;
constexpr DWORD ERROR_NO_MORE_FILES = 18u;
constexpr DWORD ERROR_DIR_NOT_EMPTY = 145u;

#define _wcsicmp wcscasecmp

struct WIN32_FIND_DATAW {
    DWORD dwFileAttributes = 0;
    wchar_t cFileName[260]{};
};

struct FakeState {
    bool installed = false;
    bool contextSafe = true;
    bool uninstallOk = true;
    bool rootsOk = true;
    bool cacheTrusted = true;
    bool deleteCacheFail = false;
    bool resourcesDirNonEmpty = false;
    DWORD lastError = 0;
    std::set<std::wstring> files;
    std::map<std::wstring, std::wstring> msiProductCodes;
    std::set<std::wstring> dirs;
    std::set<std::wstring> reparseDirs;
    std::vector<std::wstring> uninstalled;
    std::vector<std::wstring> orphanCleaned;
    std::vector<std::wstring> downloadRemoved;
    std::vector<std::wstring> deletedFiles;
    std::vector<std::wstring> removedDirs;
    std::vector<std::wstring> findList;
    std::size_t findIdx = 0;
} fake;

DWORD GetLastError() { return fake.lastError; }
DWORD GetFileAttributesW(const wchar_t* path) {
    if (fake.reparseDirs.count(path)) return FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT;
    if (fake.dirs.count(path)) return FILE_ATTRIBUTE_DIRECTORY;
    if (fake.files.count(path)) return 0;
    fake.lastError = ERROR_FILE_NOT_FOUND;
    return INVALID_FILE_ATTRIBUTES;
}
int DeleteFileW(const wchar_t* path) {
    if (fake.deleteCacheFail) { fake.lastError = 5; return 0; }
    fake.deletedFiles.emplace_back(path);
    fake.files.erase(path);
    return 1;
}
int RemoveDirectoryW(const wchar_t* path) {
    std::wstring p(path);
    if (fake.resourcesDirNonEmpty) {
        fake.lastError = ERROR_DIR_NOT_EMPTY;
        return 0;
    }
    fake.removedDirs.push_back(p);
    fake.dirs.erase(p);
    return 1;
}
HANDLE FindFirstFileW(const wchar_t* pattern, WIN32_FIND_DATAW* data) {
    std::wstring pat(pattern);
    auto pos = pat.rfind(L"\\*.msi");
    if (pos == std::wstring::npos) { fake.lastError = ERROR_FILE_NOT_FOUND; return INVALID_HANDLE_VALUE; }
    std::wstring prefix = pat.substr(0, pos + 1);
    fake.findList.clear();
    fake.findIdx = 0;
    for (const auto& f : fake.files) {
        if (f.size() > prefix.size() && f.rfind(prefix, 0) == 0 &&
            f.find(L'\\', prefix.size()) == std::wstring::npos &&
            f.size() >= 4 && f.substr(f.size() - 4) == L".msi") {
            fake.findList.push_back(f.substr(prefix.size()));
        }
    }
    if (fake.findList.empty()) { fake.lastError = ERROR_FILE_NOT_FOUND; return INVALID_HANDLE_VALUE; }
    data->dwFileAttributes = 0;
    std::wcscpy(data->cFileName, fake.findList[0].c_str());
    return 1;
}
bool FindNextFileW(HANDLE, WIN32_FIND_DATAW* data) {
    if (++fake.findIdx >= fake.findList.size()) { fake.lastError = ERROR_NO_MORE_FILES; return false; }
    data->dwFileAttributes = 0;
    std::wcscpy(data->cFileName, fake.findList[fake.findIdx].c_str());
    return true;
}
void FindClose(HANDLE) {}

namespace GlassInstallLog {
    template<class... T> void LineFormat(const wchar_t*, T...) {}
    inline void Line(const wchar_t*) {}
}
namespace GlassInstallMsi {
    inline constexpr wchar_t kLegacyOpenGlassResourcesX64[] = L"{6D6046DB-6B28-4F2C-8A7D-EB6CF13CBBD9}";
    enum class ProductPathCheck { Safe, Unsafe };
    bool IsProductInstalled(const wchar_t*) { return fake.installed; }
    ProductPathCheck CheckProductContexts(const wchar_t*, std::wstring& detail) {
        if (!fake.contextSafe) detail = L"per-user context";
        return fake.contextSafe ? ProductPathCheck::Safe : ProductPathCheck::Unsafe;
    }
    bool UninstallProduct(const wchar_t* code, void*, UINT* outCode) {
        fake.uninstalled.emplace_back(code);
        if (fake.uninstallOk) {
            fake.installed = false;
            if (outCode) *outCode = 0;
            return true;
        }
        if (outCode) *outCode = 1603;
        return false;
    }
    void RemoveOrphanUninstallEntry(const wchar_t* code) {
        fake.orphanCleaned.emplace_back(code);
    }
}
namespace GlassInstallUtil {
    struct InstallRoots { std::wstring x64, x86, openGlass; };
    bool ResolveInstallRoots(InstallRoots& out) {
        if (!fake.rootsOk) return false;
        out.x64 = L"C:\\Program Files\\GlassPlatform";
        out.openGlass = L"C:\\Program Files\\GlassPlatform\\OpenGlass";
        return true;
    }
}
namespace GlassMaintenanceCache {
    struct CacheLock { bool acquired = true; };
    std::wstring Root() { return L"C:\\ProgramData\\Packages\\GlassPlatform"; }
    bool TrustedDirectory(const std::wstring&) { return fake.cacheTrusted; }
    bool TrustedPath(const std::wstring&, bool) { return fake.cacheTrusted; }
    bool Identity(const std::wstring& path, std::wstring& code, std::wstring& version) {
        auto it = fake.msiProductCodes.find(path);
        if (it == fake.msiProductCodes.end()) return false;
        code = it->second;
        version = L"2.0.0.1";
        return true;
    }
}
namespace GlassDownloadCache {
    constexpr std::size_t kSlots = 8;
    struct Entry { unsigned slot = 0; std::wstring file; std::string version, sha256; };
    struct Manifest { std::array<bool, kSlots> selection{}; bool hasSelection = false; std::vector<Entry> entries; };
    namespace Detail {
        inline std::wstring WideAscii(const std::string& text) { return std::wstring(text.begin(), text.end()); }
        inline bool SafeName(const std::wstring& name) { return !name.empty() && name.find(L'/') == std::wstring::npos && name.find(L'\\') == std::wstring::npos; }
        inline bool ParseManifest(const std::string& text, Manifest& out, bool* legacyMigrated = nullptr) {
            out = {};
            if (legacyMigrated) *legacyMigrated = false;
// PARSE_BODY
        }
    }
    bool Remove(const wchar_t* name) {
        fake.downloadRemoved.emplace_back(name);
        return true;
    }
}

// CLEANUP_BODY

void Reset() {
    fake = {};
    fake.dirs.insert(L"C:\\ProgramData\\Packages\\GlassPlatform");
    fake.dirs.insert(L"C:\\ProgramData\\Packages\\GlassPlatform\\Current");
    fake.dirs.insert(L"C:\\ProgramData\\Packages\\GlassPlatform\\Retained");
}

int main() {
    // 1. Clean machine (absent MSI, no leftover files): idempotent no-op, cleans orphan ARP & download cache.
    Reset();
    {
        auto r = GlassLegacyResourcesCleanup::Run();
        assert(r.ok && !r.productFound && !r.uninstalled && !r.emptyDirRemoved && r.cacheFilesRemoved == 0);
        assert(fake.uninstalled.empty());
        assert(fake.orphanCleaned.size() == 1 && fake.orphanCleaned[0] == GlassInstallMsi::kLegacyOpenGlassResourcesX64);
        assert(fake.downloadRemoved.size() == 1 && fake.downloadRemoved[0] == L"OpenGlassResources-x64.msi");
        assert(fake.removedDirs.empty());
    }

    // 2. Installed legacy MSI + cached MSI & .sha256 + renamed MSI matching GUID + empty Resources dir.
    Reset();
    fake.installed = true;
    fake.files.insert(L"C:\\ProgramData\\Packages\\GlassPlatform\\Current\\OpenGlassResources-x64.msi");
    fake.files.insert(L"C:\\ProgramData\\Packages\\GlassPlatform\\Current\\OpenGlassResources-x64.msi.sha256");
    fake.files.insert(L"C:\\ProgramData\\Packages\\GlassPlatform\\Current\\Glass-x64.msi");
    fake.files.insert(L"C:\\ProgramData\\Packages\\GlassPlatform\\Retained\\old-res.msi");
    fake.msiProductCodes[L"C:\\ProgramData\\Packages\\GlassPlatform\\Retained\\old-res.msi"] =
        GlassInstallMsi::kLegacyOpenGlassResourcesX64;
    fake.dirs.insert(L"C:\\Program Files\\GlassPlatform\\OpenGlass\\Resources");
    {
        auto r = GlassLegacyResourcesCleanup::Run();
        assert(r.ok && r.productFound && r.uninstalled && r.emptyDirRemoved && r.cacheFilesRemoved == 2);
        assert(fake.files.count(L"C:\\ProgramData\\Packages\\GlassPlatform\\Current\\Glass-x64.msi") == 1);
        assert(fake.files.count(L"C:\\ProgramData\\Packages\\GlassPlatform\\Current\\OpenGlassResources-x64.msi") == 0);
        assert(fake.files.count(L"C:\\ProgramData\\Packages\\GlassPlatform\\Current\\OpenGlassResources-x64.msi.sha256") == 0);
        assert(fake.files.count(L"C:\\ProgramData\\Packages\\GlassPlatform\\Retained\\old-res.msi") == 0);
        assert(fake.removedDirs.size() == 1);
    }

    // 3. Non-empty user directory is NEVER forcibly deleted; cleanup still succeeds.
    Reset();
    fake.dirs.insert(L"C:\\Program Files\\GlassPlatform\\OpenGlass\\Resources");
    fake.resourcesDirNonEmpty = true;
    {
        auto r = GlassLegacyResourcesCleanup::Run();
        assert(r.ok && !r.emptyDirRemoved);
        assert(fake.removedDirs.empty());
    }

    // 4. Reparse point directory is skipped without calling RemoveDirectoryW.
    Reset();
    fake.reparseDirs.insert(L"C:\\Program Files\\GlassPlatform\\OpenGlass\\Resources");
    {
        auto r = GlassLegacyResourcesCleanup::Run();
        assert(r.ok && !r.emptyDirRemoved);
        assert(fake.removedDirs.empty());
    }

    // 5. Unsafe MSI context fails closed: no uninstall, no cache purge while MSI still registered.
    Reset();
    fake.installed = true;
    fake.contextSafe = false;
    fake.files.insert(L"C:\\ProgramData\\Packages\\GlassPlatform\\Current\\OpenGlassResources-x64.msi");
    {
        auto r = GlassLegacyResourcesCleanup::Run();
        assert(!r.ok && r.productFound && !r.uninstalled && r.cacheFilesRemoved == 0);
        assert(fake.uninstalled.empty() && fake.orphanCleaned.empty() && fake.downloadRemoved.empty());
        assert(fake.files.count(L"C:\\ProgramData\\Packages\\GlassPlatform\\Current\\OpenGlassResources-x64.msi") == 1);
    }

    // 6. MSI uninstall failure keeps repair sources and ARP untouched.
    Reset();
    fake.installed = true;
    fake.uninstallOk = false;
    {
        auto r = GlassLegacyResourcesCleanup::Run();
        assert(!r.ok && r.productFound && !r.uninstalled);
        assert(fake.uninstalled.size() == 1 && fake.orphanCleaned.empty());
    }

    // 7. Legacy 9-slot downloads.json migration: drops slot 6 (OpenGlassResources) and shifts slots 7/8 -> 6/7.
    {
        const std::string h(64, 'a');
        nlohmann::json legacy9 = {
            {"format", 1},
            {"selection", {true, false, true, false, true, false, true, true, true}},
            {"entries", {
                {{"slot", 0}, {"file", "Glass-x64.msi"}, {"version", "2.0.0.1"}, {"sha256", h}},
                {{"slot", 6}, {"file", "OpenGlassResources-x64.msi"}, {"version", "2.0.0.1"}, {"sha256", h}},
                {{"slot", 7}, {"file", "GlassSymbols-x64.msi"}, {"version", "2.0.0.1"}, {"sha256", h}},
                {{"slot", 8}, {"file", "GlassSymbols-x86.msi"}, {"version", "2.0.0.1"}, {"sha256", h}}
            }}
        };
        GlassDownloadCache::Manifest out;
        bool migrated = false;
        assert(GlassDownloadCache::Detail::ParseManifest(legacy9.dump(), out, &migrated));
        assert(migrated);
        assert(out.hasSelection);
        assert(out.selection == (std::array<bool, 8>{true, false, true, false, true, false, true, true}));
        assert(out.entries.size() == 3);
        assert(out.entries[0].slot == 0 && out.entries[0].file == L"Glass-x64.msi");
        assert(out.entries[1].slot == 6 && out.entries[1].file == L"GlassSymbols-x64.msi");
        assert(out.entries[2].slot == 7 && out.entries[2].file == L"GlassSymbols-x86.msi");
    }

    // 8. Legacy 7-slot downloads.json migration: drops slot 6 (OpenGlassResources).
    {
        const std::string h(64, 'b');
        nlohmann::json legacy7 = {
            {"format", 1},
            {"selection", {true, true, false, false, false, true, true}},
            {"entries", {
                {{"slot", 6}, {"file", "OpenGlassResources-x64.msi"}, {"version", "2.0.0.1"}, {"sha256", h}}
            }}
        };
        GlassDownloadCache::Manifest out;
        bool migrated = false;
        assert(GlassDownloadCache::Detail::ParseManifest(legacy7.dump(), out, &migrated));
        assert(migrated);
        assert(out.hasSelection);
        assert(out.selection == (std::array<bool, 8>{true, true, false, false, false, true, false, false}));
        assert(out.entries.empty());
    }

    std::cout << "PASS: legacy OpenGlassResources-x64 retirement (absent/present/renamed/non-empty/reparse/unsafe/error) + 9-slot/7-slot downloads.json migration\n";
    return 0;
}
'''.replace("// PARSE_BODY", parse_body).replace("// CLEANUP_BODY", cleanup_body)

compiler = shutil.which("clang++") or shutil.which("g++")
if not compiler:
    raise SystemExit("clang++ or g++ required")
with tempfile.TemporaryDirectory(prefix="GlassLegacyResourcesCleanup-") as d:
    src = Path(d) / "test.cpp"
    exe = Path(d) / "test"
    src.write_text(harness, encoding="utf-8")
    subprocess.run(
        [compiler, "-std=c++17", "-Wall", "-Wextra", "-Werror", "-pedantic",
         "-fsanitize=address,undefined", "-fno-omit-frame-pointer",
         "-I" + str(root), str(src), "-o", str(exe)],
        check=True,
    )
    subprocess.run([str(exe)], check=True)
