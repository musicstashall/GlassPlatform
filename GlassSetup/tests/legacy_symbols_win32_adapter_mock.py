#!/usr/bin/env python3
"""Compile the entire production legacy-symbol cleanup header with Win32/MSI stubs."""
from pathlib import Path
import shutil
import subprocess
import tempfile

root = Path(__file__).resolve().parents[2]
header = root / "GlassSetup/src/InstallSupport/GlassLegacySymbolsCleanup.h"
log_header = (root / "GlassSetup/src/InstallSupport/GlassInstallLog.h").read_text(encoding="utf-8")
assert "void Line(const wchar_t* message) noexcept;" in log_header
compiler = shutil.which("clang++") or shutil.which("g++")
if not compiler:
    raise SystemExit("clang++ or g++ required")

stubs = r'''
#pragma once
#include <string>
#include <vector>
#include <cwchar>
using UINT = unsigned int;
using DWORD = unsigned long;
using HANDLE = int;
constexpr DWORD INVALID_FILE_ATTRIBUTES = ~DWORD{0};
constexpr DWORD FILE_ATTRIBUTE_DIRECTORY = 0x10;
constexpr DWORD FILE_ATTRIBUTE_REPARSE_POINT = 0x400;
constexpr HANDLE INVALID_HANDLE_VALUE = -1;
constexpr int FALSE = 0;
struct WIN32_FIND_DATAW { DWORD dwFileAttributes{}; wchar_t cFileName[260]{}; };
inline int identityReads = 0;
inline int deletedRenamed = 0;
inline DWORD GetFileAttributesW(const wchar_t*) { return 0; }
inline HANDLE FindFirstFileW(const wchar_t*, WIN32_FIND_DATAW* data) {
    std::wcscpy(data->cFileName, L"renamed.msi");
    return 1;
}
inline bool FindNextFileW(HANDLE, WIN32_FIND_DATAW*) { return false; }
inline void FindClose(HANDLE) {}
inline int DeleteFileW(const wchar_t* path) {
    if (std::wstring(path).find(L"renamed.msi.sha256") == std::wstring::npos) ++deletedRenamed;
    return 1;
}
namespace GlassInstallMsi {
inline constexpr wchar_t kLegacySymbolsX64[] = L"{legacy-x64}";
inline constexpr wchar_t kLegacySymbolsX86[] = L"{legacy-x86}";
enum class ProductPathCheck { Safe, OutsideRoot, Unverifiable, Cancelled };
inline bool IsProductInstalled(const wchar_t*) { return false; }
inline ProductPathCheck CheckProductContexts(const wchar_t*, std::wstring&) { return ProductPathCheck::Safe; }
inline bool UninstallProduct(const wchar_t*, void*, UINT*) { return true; }
inline void RemoveOrphanUninstallEntry(const wchar_t*) {}
inline std::wstring ProductCodeFromMsiPath(const std::wstring&) {
    ++identityReads;
    return kLegacySymbolsX64;
}
}
namespace GlassMaintenanceCache {
inline std::wstring Root() { return L"C:\\Cache"; }
inline bool TrustedDirectory(const std::wstring&) { return true; }
inline bool TrustedPath(const std::wstring&, bool) { return true; }
}
namespace GlassDownloadCache { inline bool Remove(const std::wstring&) { return false; } }
namespace GlassInstallLog { inline void Line(const wchar_t*) noexcept {} }
'''

with tempfile.TemporaryDirectory(prefix="GlassLegacySymbolsAdapter-") as directory:
    temp = Path(directory)
    (temp / header.name).write_bytes(header.read_bytes())
    (temp / "stubs.h").write_text(stubs, encoding="utf-8")
    for name in ("GlassInstallMsi.h", "GlassMaintenanceCache.h", "GlassDownloadCache.h", "GlassInstallLog.h"):
        (temp / name).write_text('#include "stubs.h"\n', encoding="utf-8")
    source = temp / "test.cpp"
    source.write_text('''#include "GlassLegacySymbolsCleanup.h"
#include <cassert>
int main() {
    const auto result = GlassLegacySymbolsCleanup::Run();
    assert(identityReads == 8); // Four directories, one MSI, two legacy products.
    assert(deletedRenamed == 4); // Matches x64 only, never x86.
    assert(result.removedCachedFiles == 4);
}
''', encoding="utf-8")
    exe = temp / "test"
    subprocess.run([compiler, "-std=c++17", "-Wall", "-Wextra", "-Werror", "-pedantic",
                    str(source), "-o", str(exe)], check=True)
    subprocess.run([str(exe)], check=True)
print("PASS: complete legacy symbols cleanup adapter compiles and matches renamed MSI by ProductCode")
