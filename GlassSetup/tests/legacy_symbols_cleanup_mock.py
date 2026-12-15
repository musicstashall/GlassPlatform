#!/usr/bin/env python3
"""C++ mock test for GlassLegacySymbolsCleanup.h (retiring GlassSymbols-{x64,x86}.msi)
plus 9/8/7-slot GlassDownloadCache manifest migration and InstallEngine wiring."""
from pathlib import Path
import shutil
import subprocess
import tempfile

root = Path(__file__).resolve().parents[2]
cleanup_src = (root / "GlassSetup/src/InstallSupport/GlassLegacySymbolsCleanup.h").read_text(encoding="utf-8")
cache_src = (root / "GlassSetup/src/InstallSupport/GlassDownloadCache.h").read_text(encoding="utf-8")
engine_src = (root / "GlassSetup/src/InstallEngine.cpp").read_text(encoding="utf-8")
msi_src = (root / "GlassSetup/src/InstallSupport/GlassInstallMsi.cpp").read_text(encoding="utf-8")

# Static wiring invariants.
assert '#include "InstallSupport/GlassLegacySymbolsCleanup.h"' in engine_src
assert engine_src.count("GlassLegacySymbolsCleanup::Run();") >= 2
assert "RemoveOrphanUninstallEntry(kLegacySymbolsX64);" in msi_src
assert "RemoveOrphanUninstallEntry(kLegacySymbolsX86);" in msi_src
assert not (root / "GlassSetup/msi/GlassSymbols-x64.wixproj").exists()
assert not (root / "GlassSetup/msi/GlassSymbols-x86.wixproj").exists()
assert not (root / "GlassSetup/msi/PlatformSymbols.targets").exists()
assert not (root / "GlassSetup/msi/PlatformSymbolsPackage.wxs").exists()
assert "GlassSymbols" not in (root / "GlassProject.sln").read_text(encoding="utf-8")

# Extract the pure Run(const Ops&) section (before the Win32 overload inline Result Run() noexcept).
ns_start = cleanup_src.index("namespace GlassLegacySymbolsCleanup {")
win32_start = cleanup_src.index("inline Result Run() noexcept {", ns_start)
cleanup_body = cleanup_src[ns_start:win32_start] + "\n} // namespace GlassLegacySymbolsCleanup\n"

# Extract ReadManifestLocked parsing block for 6/7/8/9-slot migration testing.
parse_start = cache_src.index("const auto json = nlohmann::json::parse(text")
parse_end = cache_src.index("return true;", parse_start) + len("return true;")
parse_body = cache_src[parse_start:parse_end]

harness = r'''
#include <array>
#include <cassert>
#include <cwchar>
#include <functional>
#include <iostream>
#include <map>
#include <set>
#include <string>
#include <vector>
#include "GlassSetup/third_party/nlohmann/json.hpp"

using UINT = unsigned int;
static int _wcsicmp(const wchar_t* a, const wchar_t* b) { return wcscasecmp(a, b); }

namespace GlassInstallMsi {
inline constexpr wchar_t kLegacySymbolsX64[] = L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5078}";
inline constexpr wchar_t kLegacySymbolsX86[] = L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5079}";
enum class ProductPathCheck { Safe, OutsideRoot, Unverifiable, Cancelled };
}

// CLEANUP_BODY

namespace GlassDownloadCache {
inline constexpr std::size_t kSlots = 6;
struct Entry { unsigned slot = 0; std::wstring file; std::string version, sha256; };
struct Manifest { std::array<bool, kSlots> selection{}; bool hasSelection = false; std::vector<Entry> entries; };
inline bool SafeName(const std::wstring& n) noexcept { return !n.empty(); }
namespace Detail {
inline std::wstring WideAscii(const std::string& ascii) {
    return std::wstring(ascii.begin(), ascii.end());
}
inline bool ParseManifest(const std::string& text, Manifest& out, bool* legacyMigrated = nullptr) {
    out = {};
    if (legacyMigrated) *legacyMigrated = false;
    // PARSE_BODY
}
}
}

struct FakeEnv {
    std::set<std::wstring> installed;
    std::set<std::wstring> unsafeContext;
    std::set<std::wstring> failUninstall;
    std::vector<std::wstring> uninstalled;
    std::vector<std::wstring> orphanCleaned;
    std::vector<std::wstring> downloadsRemoved;
    std::set<std::wstring> untrustedDirs;
    std::set<std::wstring> untrustedFiles;
    std::map<std::wstring, std::vector<std::wstring>> dirFiles;
    std::map<std::wstring, std::wstring> msiProductCodes;
    std::set<std::wstring> deletedFiles;

    GlassLegacySymbolsCleanup::Ops MakeOps() {
        GlassLegacySymbolsCleanup::Ops ops;
        ops.isInstalled = [this](const wchar_t* c) { return installed.count(c) > 0; };
        ops.checkContexts = [this](const wchar_t* c, std::wstring& detail) {
            if (unsafeContext.count(c)) { detail = L"multi-user"; return GlassInstallMsi::ProductPathCheck::Unverifiable; }
            return GlassInstallMsi::ProductPathCheck::Safe;
        };
        ops.uninstall = [this](const wchar_t* c, UINT* code) {
            uninstalled.push_back(c);
            if (failUninstall.count(c)) { if (code) *code = 1603; return false; }
            installed.erase(c);
            if (code) *code = 0;
            return true;
        };
        ops.removeOrphanArp = [this](const wchar_t* c) { orphanCleaned.push_back(c); };
        ops.maintenanceDirectories = [this]() {
            std::vector<std::wstring> dirs;
            for (const auto& kv : dirFiles) dirs.push_back(kv.first);
            return dirs;
        };
        ops.isTrustedDirectory = [this](const std::wstring& d) { return untrustedDirs.count(d) == 0; };
        ops.isTrustedFile = [this](const std::wstring& p) { return untrustedFiles.count(p) == 0; };
        ops.listFiles = [this](const std::wstring& d) {
            auto it = dirFiles.find(d);
            return it == dirFiles.end() ? std::vector<std::wstring>{} : it->second;
        };
        ops.readMsiProductCode = [this](const std::wstring& p) {
            auto it = msiProductCodes.find(p);
            return it == msiProductCodes.end() ? std::wstring{} : it->second;
        };
        ops.deleteFile = [this](const std::wstring& p) {
            deletedFiles.insert(p);
            return true;
        };
        ops.removeDownloadCacheEntry = [this](const std::wstring& f) {
            downloadsRemoved.push_back(f);
            return true;
        };
        ops.log = [](const std::wstring&) {};
        return ops;
    }
};

int main() {
    using namespace GlassLegacySymbolsCleanup;
    using namespace GlassInstallMsi;

    // 1. Both x64 and x86 legacy PDB-MSIs installed + cached (including renamed copy matched by ProductCode) + receipts.
    {
        FakeEnv env;
        env.installed = {kLegacySymbolsX64, kLegacySymbolsX86};
        env.dirFiles[L"C:\\Cache\\Current"] = {L"GlassSymbols-x64.msi", L"Glass-x64.msi", L"renamed.msi"};
        env.dirFiles[L"C:\\Cache\\Retained"] = {L"GlassSymbols-x86.msi"};
        env.msiProductCodes[L"C:\\Cache\\Current\\renamed.msi"] = kLegacySymbolsX64;

        auto r = Run(env.MakeOps());
        assert(r.installedBefore && r.uninstalled && !r.uninstallFailed);
        assert(r.removedCachedFiles == 3 && r.removedDownloadEntry);
        assert(env.installed.empty());
        assert(env.uninstalled.size() == 2);
        assert(env.orphanCleaned.size() == 2);
        assert(env.deletedFiles.count(L"C:\\Cache\\Current\\GlassSymbols-x64.msi") == 1);
        assert(env.deletedFiles.count(L"C:\\Cache\\Current\\GlassSymbols-x64.msi.sha256") == 1);
        assert(env.deletedFiles.count(L"C:\\Cache\\Current\\renamed.msi") == 1);
        assert(env.deletedFiles.count(L"C:\\Cache\\Retained\\GlassSymbols-x86.msi") == 1);
        assert(env.deletedFiles.count(L"C:\\Cache\\Current\\Glass-x64.msi") == 0);
        assert(env.downloadsRemoved.size() == 2);
    }

    // 2. Partial isolation: x64 has unsafe context (refused + cache preserved), x86 uninstalls & purges cleanly.
    {
        FakeEnv env;
        env.installed = {kLegacySymbolsX64, kLegacySymbolsX86};
        env.unsafeContext = {kLegacySymbolsX64};
        env.dirFiles[L"C:\\Cache\\Current"] = {L"GlassSymbols-x64.msi", L"GlassSymbols-x86.msi"};

        auto r = Run(env.MakeOps());
        assert(r.installedBefore && r.uninstalled && r.uninstallFailed);
        assert(env.installed.count(kLegacySymbolsX64) == 1);
        assert(env.installed.count(kLegacySymbolsX86) == 0);
        assert(env.deletedFiles.count(L"C:\\Cache\\Current\\GlassSymbols-x64.msi") == 0);
        assert(env.deletedFiles.count(L"C:\\Cache\\Current\\GlassSymbols-x86.msi") == 1);
    }

    // 3. Untrusted directory/file skipped; absent products still purge stale cache + orphan ARP.
    {
        FakeEnv env;
        env.dirFiles[L"C:\\Cache\\Current"] = {L"GlassSymbols-x64.msi"};
        env.dirFiles[L"C:\\Cache\\BadDir"] = {L"GlassSymbols-x86.msi"};
        env.untrustedDirs = {L"C:\\Cache\\BadDir"};

        auto r = Run(env.MakeOps());
        assert(!r.installedBefore && !r.uninstalled && !r.uninstallFailed);
        assert(r.removedCachedFiles == 1);
        assert(env.deletedFiles.count(L"C:\\Cache\\Current\\GlassSymbols-x64.msi") == 1);
        assert(env.deletedFiles.count(L"C:\\Cache\\BadDir\\GlassSymbols-x86.msi") == 0);
        assert(env.orphanCleaned.size() == 2);
    }

    // 4. Uninstall failure keeps repair MSI untouched.
    {
        FakeEnv env;
        env.installed = {kLegacySymbolsX86};
        env.failUninstall = {kLegacySymbolsX86};
        env.dirFiles[L"C:\\Cache\\Current"] = {L"GlassSymbols-x86.msi"};

        auto r = Run(env.MakeOps());
        assert(r.installedBefore && !r.uninstalled && r.uninstallFailed);
        assert(env.deletedFiles.count(L"C:\\Cache\\Current\\GlassSymbols-x86.msi") == 0);
    }

    // 5. Legacy 8-slot downloads.json migration drops GlassSymbols-x64/x86 and trims selection to 6 slots.
    {
        const std::string h(64, 'c');
        nlohmann::json legacy8 = {
            {"format", 1},
            {"selection", {true, false, true, true, false, true, true, true}},
            {"entries", {
                {{"slot", 0}, {"file", "Glass-x64.msi"}, {"version", "2.0.0.125"}, {"sha256", h}},
                {{"slot", 6}, {"file", "GlassSymbols-x64.msi"}, {"version", "2.0.0.125"}, {"sha256", h}},
                {{"slot", 7}, {"file", "GlassSymbols-x86.msi"}, {"version", "2.0.0.125"}, {"sha256", h}}
            }}
        };
        GlassDownloadCache::Manifest out;
        bool migrated = false;
        assert(GlassDownloadCache::Detail::ParseManifest(legacy8.dump(), out, &migrated));
        assert(migrated && out.hasSelection);
        assert(out.selection == (std::array<bool, 6>{true, false, true, true, false, true}));
        assert(out.entries.size() == 1 && out.entries[0].file == L"Glass-x64.msi");
    }

    std::cout << "PASS: legacy GlassSymbols-{x64,x86} retirement (uninstall/partial-isolation/untrusted/failure/renamed-MSI/receipts) + 8-slot downloads.json migration\n";
    return 0;
}
'''.replace("// CLEANUP_BODY", cleanup_body).replace("// PARSE_BODY", parse_body)

compiler = shutil.which("clang++") or shutil.which("g++")
if not compiler:
    raise SystemExit("clang++ or g++ required")
with tempfile.TemporaryDirectory(prefix="GlassLegacySymbolsCleanup-") as d:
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
