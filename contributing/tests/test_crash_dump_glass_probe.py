#!/usr/bin/env python3
"""Portable regression tests for the native dump Glass-presence probe."""

from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[2]


class CrashDumpGlassProbeTests(unittest.TestCase):
    def test_notification_marker_and_attribution_contract(self) -> None:
        service = (ROOT / "GlassSettings/Services/CrashAutoReportNotifyService.cs").read_text(encoding="utf-8")
        self.assertIn("var headerLine = reader.ReadLine();", service)
        self.assertIn("var collectorLine = reader.ReadLine();", service)
        self.assertIn("HostReportHeaderLine", service)
        self.assertIn("collectorLine?.Trim()", service)
        self.assertNotIn("while (characters < 32 * 1024", service)
        self.assertNotIn("сам факт тоста означает", service)

        notification = (ROOT / "GlassSettings/Services/WindowsNotificationService.cs").read_text(encoding="utf-8")
        self.assertIn("attribution does not gate host notifications", notification)
        self.assertIn("not proof of host generation or exception-path involvement", notification)

    def test_incomplete_inventory_is_unknown_not_absent(self) -> None:
        source_path = ROOT / "GlassCompat/src/HostCrashAutoReport.cpp"
        source = source_path.read_text(encoding="utf-8")
        start = source.index("    enum class DumpGlassPresence")
        end = source.index("\n    void ScanDumpFolders", start)
        implementation = source[start:end]

        harness = r'''
#include <algorithm>
#include <cassert>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <cwctype>
#include <limits>
#include <string>
#include <vector>

using DWORD = std::uint32_t;
using BOOL = int;
using LONGLONG = std::int64_t;
using HANDLE = void*;
struct LARGE_INTEGER { LONGLONG QuadPart; };

constexpr DWORD GENERIC_READ = 0x80000000u;
constexpr DWORD FILE_SHARE_READ = 1u;
constexpr DWORD FILE_SHARE_WRITE = 2u;
constexpr DWORD OPEN_EXISTING = 3u;
constexpr DWORD FILE_ATTRIBUTE_NORMAL = 0x80u;
constexpr DWORD FILE_BEGIN = 0u;
#define INVALID_HANDLE_VALUE reinterpret_cast<HANDLE>(static_cast<std::intptr_t>(-1))

static std::vector<std::uint8_t> g_file;
static std::uint64_t g_position = 0;

HANDLE CreateFileW(const wchar_t*, DWORD, DWORD, void*, DWORD, DWORD, HANDLE)
{
    g_position = 0;
    return reinterpret_cast<HANDLE>(static_cast<std::intptr_t>(1));
}
BOOL GetFileSizeEx(HANDLE, LARGE_INTEGER* size)
{
    size->QuadPart = static_cast<LONGLONG>(g_file.size());
    return 1;
}
BOOL SetFilePointerEx(HANDLE, LARGE_INTEGER distance, void*, DWORD)
{
    if (distance.QuadPart < 0 || static_cast<std::uint64_t>(distance.QuadPart) > g_file.size())
        return 0;
    g_position = static_cast<std::uint64_t>(distance.QuadPart);
    return 1;
}
BOOL ReadFile(HANDLE, void* buffer, DWORD size, DWORD* read, void*)
{
    if (g_position >= g_file.size())
    {
        *read = 0;
        return 1;
    }
    const std::uint64_t available = g_file.size() - g_position;
    const DWORD chunk = available < size ? static_cast<DWORD>(available) : size;
    std::memcpy(buffer, g_file.data() + g_position, chunk);
    g_position += chunk;
    *read = chunk;
    return 1;
}
BOOL CloseHandle(HANDLE) { return 1; }

static wchar_t LowerWide(wchar_t value)
{
    return value >= L'A' && value <= L'Z' ? static_cast<wchar_t>(value + (L'a' - L'A')) : value;
}
int _wcsicmp(const wchar_t* left, const wchar_t* right)
{
    for (std::size_t i = 0;; ++i)
    {
        const wchar_t a = LowerWide(left[i]);
        const wchar_t b = LowerWide(right[i]);
        if (a != b)
            return a < b ? -1 : 1;
        if (left[i] == L'\0' || right[i] == L'\0')
            return 0;
    }
}
int _wcsnicmp(const wchar_t* left, const wchar_t* right, std::size_t count)
{
    for (std::size_t i = 0; i < count; ++i)
    {
        const wchar_t a = LowerWide(left[i]);
        const wchar_t b = LowerWide(right[i]);
        if (a != b)
            return a < b ? -1 : 1;
        if (left[i] == L'\0' || right[i] == L'\0')
            return 0;
    }
    return 0;
}

__IMPLEMENTATION__

static void Put32(std::vector<std::uint8_t>& data, std::size_t offset, std::uint32_t value)
{
    assert(offset + sizeof(value) <= data.size());
    for (std::size_t i = 0; i < sizeof(value); ++i)
        data[offset + i] = static_cast<std::uint8_t>(value >> (i * 8));
}
static std::uint32_t Get32(const std::vector<std::uint8_t>& data, std::size_t offset)
{
    assert(offset + sizeof(std::uint32_t) <= data.size());
    std::uint32_t value = 0;
    for (std::size_t i = 0; i < sizeof(value); ++i)
        value |= static_cast<std::uint32_t>(data[offset + i]) << (i * 8);
    return value;
}

// Build a small MDMP with one ModuleListStream directory. The module entries
// use the real 108-byte layout and the names use native MINIDUMP_STRING data.
static std::vector<std::uint8_t> MakeDump(
    const std::vector<std::wstring>& names,
    bool includeModuleList = true)
{
    constexpr std::uint32_t directoryRva = 32;
    constexpr std::uint32_t listRva = 128;
    constexpr std::uint32_t entrySize = 108;
    const std::uint32_t listSize = 4 + static_cast<std::uint32_t>(names.size()) * entrySize;
    std::vector<std::uint8_t> data(listRva + listSize + 16, 0);
    Put32(data, 0, 0x504D444Du);
    Put32(data, 8, includeModuleList ? 1u : 0u);
    Put32(data, 12, directoryRva);
    if (!includeModuleList)
        return data;

    Put32(data, directoryRva, 4);
    Put32(data, directoryRva + 4, listSize);
    Put32(data, directoryRva + 8, listRva);
    Put32(data, listRva, static_cast<std::uint32_t>(names.size()));
    for (std::size_t i = 0; i < names.size(); ++i)
    {
        const std::uint32_t entry = listRva + 4 + static_cast<std::uint32_t>(i) * entrySize;
        const std::uint32_t nameRva = static_cast<std::uint32_t>(data.size());
        const std::uint32_t nameBytes = static_cast<std::uint32_t>(names[i].size() * sizeof(wchar_t));
        Put32(data, entry, 0x10000000u + static_cast<std::uint32_t>(i) * 0x100000u);
        Put32(data, entry + 4, 0);
        Put32(data, entry + 8, 0x1000);
        Put32(data, entry + 20, nameRva);
        data.resize(nameRva + 4 + nameBytes, 0);
        Put32(data, nameRva, nameBytes);
        if (nameBytes != 0)
            std::memcpy(data.data() + nameRva + 4, names[i].data(), nameBytes);
    }
    return data;
}

static DumpGlassPresence Probe(const std::vector<std::uint8_t>& data)
{
    g_file = data;
    g_position = 0;
    return ProbeDumpGlassPresence(std::wstring());
}

int main()
{
    static_assert(sizeof(MiniDumpHeaderLite) == 32);
    static_assert(sizeof(MiniDumpDirectoryLite) == 12);

    assert(Probe(MakeDump(std::vector<std::wstring>{})) == DumpGlassPresence::Absent);
    assert(Probe(MakeDump({L"C:\\Windows\\notepad.exe"})) == DumpGlassPresence::Absent);
    assert(Probe(MakeDump({L"C:\\Glass\\GlassCore.dll"})) == DumpGlassPresence::Present);
    assert(Probe(MakeDump({L"C:\\OpenGlass\\OpenGlass.dll"})) == DumpGlassPresence::Present);
    assert(Probe(MakeDump(std::vector<std::wstring>{}, false)) == DumpGlassPresence::Unknown);

    // The directory describes one entry, but the count claims two. This was
    // previously clamped and incorrectly returned Absent.
    auto truncatedCount = MakeDump({L"notepad.exe"});
    Put32(truncatedCount, 128, 2);
    assert(Probe(truncatedCount) == DumpGlassPresence::Unknown);

    // A missing, out-of-range, odd-length, or truncated name is not evidence
    // that the complete inventory contains no Glass modules.
    auto missingName = MakeDump({L"notepad.exe"});
    Put32(missingName, 128 + 4 + 20, 0);
    assert(Probe(missingName) == DumpGlassPresence::Unknown);

    auto badNameLength = MakeDump({L"notepad.exe"});
    const std::uint32_t nameRva = Get32(badNameLength, 128 + 4 + 20);
    Put32(badNameLength, nameRva, 3);
    assert(Probe(badNameLength) == DumpGlassPresence::Unknown);

    auto truncatedName = MakeDump({L"notepad.exe"});
    truncatedName.resize(truncatedName.size() - 1);
    assert(Probe(truncatedName) == DumpGlassPresence::Unknown);

    auto unpairedSurrogate = MakeDump({std::wstring(1, static_cast<wchar_t>(0xD800))});
    assert(Probe(unpairedSurrogate) == DumpGlassPresence::Unknown);
    auto replacementCharacter = MakeDump({std::wstring(1, static_cast<wchar_t>(0xFFFD))});
    assert(Probe(replacementCharacter) == DumpGlassPresence::Unknown);
    auto whitespaceName = MakeDump({L"C:\\Windows\\   "});
    assert(Probe(whitespaceName) == DumpGlassPresence::Unknown);
    std::wstring unicodeWhitespaceName = L"C:\\Windows\\";
    unicodeWhitespaceName += static_cast<wchar_t>(0xA0);
    assert(Probe(MakeDump({unicodeWhitespaceName})) == DumpGlassPresence::Unknown);

    // Extra bytes make the stream inconsistent with its declared count; do
    // not silently ignore a possible additional module record.
    auto trailingData = MakeDump({L"notepad.exe"});
    trailingData.push_back(0);
    Put32(trailingData, 32 + 4, Get32(trailingData, 32 + 4) + 1);
    assert(Probe(trailingData) == DumpGlassPresence::Unknown);

    // Invalid ranges and duplicate module-list directories are not complete
    // inventories either, even when all module names happen to be readable.
    auto invalidRange = MakeDump({L"notepad.exe"});
    Put32(invalidRange, 128 + 4, 0);
    assert(Probe(invalidRange) == DumpGlassPresence::Unknown);

    auto overlappingRanges = MakeDump({L"one.exe", L"two.exe"});
    Put32(overlappingRanges, 128 + 4 + 108, 0x10000800u);
    Put32(overlappingRanges, 128 + 4 + 108 + 4, 0);
    assert(Probe(overlappingRanges) == DumpGlassPresence::Unknown);

    auto duplicateModuleList = MakeDump({L"notepad.exe"});
    Put32(duplicateModuleList, 8, 2);
    for (std::size_t i = 0; i < 12; ++i)
        duplicateModuleList[32 + 12 + i] = duplicateModuleList[32 + i];
    assert(Probe(duplicateModuleList) == DumpGlassPresence::Unknown);

    std::puts("PASS: complete inventories are classified; incomplete inventory and names stay Unknown");
    return 0;
}
'''.replace("__IMPLEMENTATION__", implementation)

        compiler = shutil.which("g++") or shutil.which("clang++")
        if not compiler:
            self.skipTest("C++ compiler required for the native probe regression harness")
        with tempfile.TemporaryDirectory(prefix="GlassDumpProbe-") as tmp:
            cpp = Path(tmp) / "probe.cpp"
            executable = Path(tmp) / "probe"
            cpp.write_text(harness, encoding="utf-8")
            subprocess.run(
                [compiler, "-std=c++17", "-Wall", "-Wextra", "-Werror", "-pedantic", str(cpp), "-o", str(executable)],
                check=True,
            )
            subprocess.run([str(executable)], check=True)


if __name__ == "__main__":
    unittest.main()
