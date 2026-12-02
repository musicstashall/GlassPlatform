#!/usr/bin/env python3
"""Exercise the real DefaultProcessListsSeed.cpp against a fake registry/OS.

Windows 11: the four shell UI hosts are seeded into AttachList as Full.
Windows 10: they are excluded from AttachList and only the executables that
actually exist in the OS are added to BlockList. Existing lists are untouched.
"""
from pathlib import Path
import subprocess
import tempfile

repo = Path(__file__).resolve().parents[2]

fake_windows = r'''
#pragma once
#include <algorithm>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <cwchar>
#include <iterator>
#include <map>
#include <set>
#include <string>
#include <vector>

using DWORD = unsigned long;
using BYTE = unsigned char;
using LSTATUS = long;
using HKEY = void*;
using UINT = unsigned;
using LONG = long;
using HMODULE = void*;
using HANDLE = void*;
using REGSAM = DWORD;
#define WINAPI
#define MAX_PATH 260
#define ERROR_SUCCESS 0L
#define ERROR_FILE_NOT_FOUND 2L
#define ERROR_NO_MORE_ITEMS 259L
#define ERROR_MORE_DATA 234L
#define KEY_QUERY_VALUE 0x0001
#define KEY_SET_VALUE 0x0002
#define REG_OPTION_NON_VOLATILE 0
#define REG_DWORD 4
#define REG_SZ 1
#define FILE_ATTRIBUTE_DIRECTORY 0x10
#define FILE_ATTRIBUTE_NORMAL 0x80
#define INVALID_FILE_ATTRIBUTES ((DWORD)-1)
#define INVALID_HANDLE_VALUE ((HANDLE)(long long)-1)
#define _TRUNCATE ((size_t)-1)
#define HKEY_CURRENT_USER ((HKEY)(long long)1)

struct RTL_OSVERSIONINFOW {
    DWORD dwOSVersionInfoSize = 0;
    DWORD dwMajorVersion = 0;
    DWORD dwMinorVersion = 0;
    DWORD dwBuildNumber = 0;
    DWORD dwPlatformId = 0;
    wchar_t szCSDVersion[128]{};
};
using PRTL_OSVERSIONINFOW = RTL_OSVERSIONINFOW*;
struct WIN32_FIND_DATAW {
    DWORD dwFileAttributes = 0;
    wchar_t cFileName[MAX_PATH]{};
};

extern DWORD g_major;
extern DWORD g_build;
extern std::set<std::wstring> g_files;
extern std::set<std::wstring> g_dirs;
extern std::map<std::wstring, std::map<std::wstring, DWORD>> g_registry;

inline LONG WINAPI FakeRtlGetVersion(PRTL_OSVERSIONINFOW info) {
    info->dwMajorVersion = g_major;
    info->dwBuildNumber = g_build;
    return 0;
}
inline HMODULE GetModuleHandleW(const wchar_t*) { static int ntdll; return &ntdll; }
using FARPROC = void (*)();
inline FARPROC GetProcAddress(HMODULE, const char*) { return reinterpret_cast<FARPROC>(&FakeRtlGetVersion); }
inline UINT GetSystemWindowsDirectoryW(wchar_t* out, UINT size) {
    const wchar_t path[] = L"C:\\Windows";
    if (size <= 10) return 11;
    std::wcscpy(out, path);
    return 10;
}
inline DWORD GetFileAttributesW(const wchar_t* path) {
    if (g_dirs.count(path)) return FILE_ATTRIBUTE_DIRECTORY;
    if (g_files.count(path)) return FILE_ATTRIBUTE_NORMAL;
    return INVALID_FILE_ATTRIBUTES;
}
struct FindHandle { std::vector<std::wstring> dirs; size_t index = 0; };
inline HANDLE FindFirstFileW(const wchar_t* pattern, WIN32_FIND_DATAW* out) {
    const std::wstring prefix = L"C:\\Windows\\SystemApps\\";
    FindHandle handle;
    for (const auto& dir : g_dirs) {
        if (dir.rfind(prefix, 0) == 0 && dir.find(L'\\', prefix.size()) == std::wstring::npos)
            handle.dirs.push_back(dir.substr(prefix.size()));
    }
    std::sort(handle.dirs.begin(), handle.dirs.end());
    if (handle.dirs.empty()) return INVALID_HANDLE_VALUE;
    auto* raw = new FindHandle(std::move(handle));
    raw->index = 0;
    out->dwFileAttributes = FILE_ATTRIBUTE_DIRECTORY;
    std::wcscpy(out->cFileName, raw->dirs[0].c_str());
    return raw;
}
inline int FindNextFileW(HANDLE raw, WIN32_FIND_DATAW* out) {
    auto* handle = static_cast<FindHandle*>(raw);
    if (++handle->index >= handle->dirs.size()) return 0;
    out->dwFileAttributes = FILE_ATTRIBUTE_DIRECTORY;
    std::wcscpy(out->cFileName, handle->dirs[handle->index].c_str());
    return 1;
}
inline int FindClose(HANDLE raw) { delete static_cast<FindHandle*>(raw); return 1; }

struct KeyHandle { std::wstring path; };
inline LSTATUS RegOpenKeyExW(HKEY, const wchar_t* path, DWORD, REGSAM, HKEY* out) {
    if (!g_registry.count(path)) return ERROR_FILE_NOT_FOUND;
    *out = new KeyHandle{path};
    return ERROR_SUCCESS;
}
inline LSTATUS RegCreateKeyExW(HKEY, const wchar_t* path, DWORD, wchar_t*, DWORD, REGSAM, void*, HKEY* out, DWORD*) {
    g_registry[path];
    *out = new KeyHandle{path};
    return ERROR_SUCCESS;
}
inline LSTATUS RegSetValueExW(HKEY raw, const wchar_t* name, DWORD, DWORD type, const BYTE* data, DWORD size) {
    auto* key = static_cast<KeyHandle*>(raw);
    if (!name) return ERROR_SUCCESS; // cosmetic default description
    if (type == REG_DWORD && size == sizeof(DWORD)) {
        DWORD value = 0;
        std::memcpy(&value, data, sizeof(value));
        g_registry[key->path][name] = value;
    }
    return ERROR_SUCCESS;
}
inline LSTATUS RegEnumValueW(HKEY raw, DWORD index, wchar_t* name, DWORD* cch, DWORD*, DWORD* type, BYTE* data, DWORD* size) {
    auto* key = static_cast<KeyHandle*>(raw);
    const auto& values = g_registry[key->path];
    if (index >= values.size()) return ERROR_NO_MORE_ITEMS;
    auto it = values.begin();
    std::advance(it, index);
    if (it->first.size() + 1 > *cch) { *cch = static_cast<DWORD>(it->first.size() + 1); return ERROR_MORE_DATA; }
    std::wcscpy(name, it->first.c_str());
    *cch = static_cast<DWORD>(it->first.size());
    if (type) *type = REG_DWORD;
    if (data && size && *size >= sizeof(DWORD)) {
        std::memcpy(data, &it->second, sizeof(DWORD));
        *size = sizeof(DWORD);
    }
    return ERROR_SUCCESS;
}
inline LSTATUS RegCloseKey(HKEY raw) { delete static_cast<KeyHandle*>(raw); return ERROR_SUCCESS; }
inline LSTATUS RegDeleteTreeW(HKEY, const wchar_t* path) { g_registry.erase(path); return ERROR_SUCCESS; }
inline int _snwprintf_s(wchar_t* out, size_t, const wchar_t* format, ...) {
    va_list args;
    va_start(args, format);
    const int result = std::vswprintf(out, 512, format, args);
    va_end(args);
    return result;
}
'''

main = r'''
#include <windows.h>
#include <cassert>
#include <cstring>
#include <iostream>
DWORD g_major = 10;
DWORD g_build = 22000;
std::set<std::wstring> g_files;
std::set<std::wstring> g_dirs;
std::map<std::wstring, std::map<std::wstring, DWORD>> g_registry;
#include "DefaultProcessListsSeed.h"

static const wchar_t* kAttach = L"Software\\StanislavKa\\GlassPlatform\\AttachList";
static const wchar_t* kBlock = L"Software\\StanislavKa\\GlassPlatform\\BlockList";
static const wchar_t* kShellHosts[] = {
    L"SearchHost.exe", L"ShellExperienceHost.exe", L"ShellHost.exe", L"StartMenuExperienceHost.exe"
};

static void AddSystemApp(const wchar_t* package, const wchar_t* exe) {
    const std::wstring dir = std::wstring(L"C:\\Windows\\SystemApps\\") + package;
    g_dirs.insert(dir);
    g_files.insert(dir + L"\\" + exe);
}
static bool Has(const wchar_t* key, const wchar_t* name) {
    auto it = g_registry.find(key);
    return it != g_registry.end() && it->second.count(name);
}

int main() {
    using namespace GlassShared::DefaultProcessLists;
    // Windows 11: all four shell hosts are Full in AttachList, none blocked.
    {
        SeedResult result{};
        assert(SeedMissing(result));
        assert(result.attachWritten == 64 && result.blockWritten == 21);
        for (const wchar_t* host : kShellHosts) {
            assert(Has(kAttach, host) && g_registry[kAttach][host] == 2);
            assert(!Has(kBlock, host));
        }
    }
    // Windows 10: no shell hosts in AttachList; only present executables blocked.
    g_registry.clear(); g_files.clear(); g_dirs.clear(); g_build = 19045;
    AddSystemApp(L"ShellExperienceHost_cw5n1h2txyewy", L"ShellExperienceHost.exe");
    AddSystemApp(L"Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy", L"StartMenuExperienceHost.exe");
    {
        SeedResult result{};
        assert(SeedMissing(result));
        assert(result.attachWritten == 60 && result.blockWritten == 23);
        for (const wchar_t* host : kShellHosts) assert(!Has(kAttach, host));
        assert(Has(kBlock, L"ShellExperienceHost.exe"));
        assert(Has(kBlock, L"StartMenuExperienceHost.exe"));
        assert(!Has(kBlock, L"SearchHost.exe") && !Has(kBlock, L"ShellHost.exe"));
    }
    // Windows 10 1809: only ShellExperienceHost exists.
    g_registry.clear(); g_files.clear(); g_dirs.clear();
    AddSystemApp(L"ShellExperienceHost_cw5n1h2txyewy", L"ShellExperienceHost.exe");
    {
        SeedResult result{};
        assert(SeedMissing(result));
        assert(result.attachWritten == 60 && result.blockWritten == 22);
        assert(Has(kBlock, L"ShellExperienceHost.exe"));
        assert(!Has(kBlock, L"StartMenuExperienceHost.exe"));
    }
    // Boundary and System32/Sysnative discovery (including 32-bit callers).
    g_registry.clear(); g_files.clear(); g_dirs.clear(); g_build = 21999;
    g_files.insert(L"C:\\Windows\\System32\\SearchHost.exe");
    g_files.insert(L"C:\\Windows\\Sysnative\\ShellHost.exe");
    {
        SeedResult result{};
        assert(SeedMissing(result));
        assert(result.attachWritten == 60 && result.blockWritten == 23);
        assert(Has(kBlock, L"SearchHost.exe") && Has(kBlock, L"ShellHost.exe"));
    }
    // Existing lists are never modified.
    g_registry.clear(); g_files.clear(); g_dirs.clear(); g_build = 22000;
    g_registry[kAttach][L"custom.exe"] = 2;
    g_registry[kBlock][L"custom-blocked.exe"] = 1;
    {
        SeedResult result{};
        assert(SeedMissing(result));
        assert(!result.attachCreated && !result.blockCreated);
        assert(result.attachWritten == 0 && result.blockWritten == 0);
        assert(g_registry[kAttach].size() == 1 && g_registry[kBlock].size() == 1);
    }
    std::cout << "PASS: Win11 shell hosts seeded; Win10 excludes them from AttachList and blocks only present executables; existing lists untouched\n";
    return 0;
}
'''

with tempfile.TemporaryDirectory(prefix='glass-default-lists-') as directory:
    root = Path(directory)
    (root / 'windows.h').write_text(fake_windows, encoding='utf-8')
    (root / 'SharedPch.h').write_text('#pragma once\n#include <windows.h>\n', encoding='utf-8')
    source = root / 'test.cpp'
    source.write_text(main, encoding='utf-8')
    exe = root / 'test'
    subprocess.run([
        'g++', '-std=c++17', '-Wall', '-Wextra', '-Werror', '-Wno-unused-parameter',
        '-I', str(root), '-I', str(repo / 'GlassShared/include'),
        str(repo / 'GlassShared/src/DefaultProcessListsSeed.cpp'), str(source), '-o', str(exe)
    ], check=True)
    subprocess.run([str(exe)], check=True)
