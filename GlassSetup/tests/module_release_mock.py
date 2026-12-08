#!/usr/bin/env python3
"""Exercise the shared holder-release policy used by BOTH GlassSettings and Setup.

The real GlassShared/src/GlassModuleRelease.cpp is compiled against fake Win32
APIs, so the assertions cover the actual branching that decides whether a process
is closed, terminated, skipped or treated as Explorer.

This is not a Windows integration test: WM_CLOSE delivery, TerminateProcess and
explorer's real behaviour on a live desktop still require the Windows VM.
"""
from pathlib import Path
import os
import subprocess
import tempfile

repo = Path(__file__).resolve().parents[2]
source = (repo / 'GlassShared/src/GlassModuleRelease.cpp').read_text(encoding='utf-8')
# The policy block only: drop the header include and keep the namespace body.
body = source[source.index('namespace Shared::GlassModuleRelease'):]
# The interface (enum/struct/constants) lives in the header; splice its body in
# front of the implementation so the test compiles the real contract too.
header = (repo / 'GlassShared/include/GlassModuleRelease.h').read_text(encoding='utf-8')
header_open = header.index('namespace Shared::GlassModuleRelease')
header_body = header[header_open:header.rindex('}')]
impl_open = body.index('{')
declarations = header_body[header_body.index('{') + 1:]
body = body[:impl_open] + '{' + declarations + body[impl_open + 1:]

prefix = r'''
#include <atomic>
#include <cassert>
#include <cstring>
#include <cwchar>
#include <cwctype>
#include <iostream>
#include <string>
#include <vector>

using DWORD = unsigned long;
using BOOL = int;
using UINT = unsigned;
using ULONGLONG = unsigned long long;
using LPARAM = long long;
using WPARAM = unsigned long long;
using LRESULT = long long;
using HWND = void*;
using HANDLE = void*;
#define TRUE 1
#define FALSE 0
#define WINAPI
#define CALLBACK
#define WAIT_TIMEOUT 258
#define WAIT_OBJECT_0 0
#define WM_CLOSE 0x0010
#define PROCESS_QUERY_LIMITED_INFORMATION 0x1000
#define PROCESS_TERMINATE 0x0001
#define SYNCHRONIZE 0x00100000
#define FILE_MAP_READ 0x0004
#define FALSE_ 0
#define _wcsicmp wcscasecmp

int wcscasecmp(const wchar_t* a, const wchar_t* b) {
    while (*a && *b) { auto x = std::towlower(*a++), y = std::towlower(*b++); if (x != y) return x < y ? -1 : 1; }
    return *a ? 1 : *b ? -1 : 0;
}
const wchar_t* wcsrchr(const wchar_t* s, wchar_t c) {
    const wchar_t* last = nullptr;
    for (; *s; ++s) if (*s == c) last = s;
    return last;
}

struct Fake {
    DWORD self = 100;
    DWORD hostX64 = 0, hostX86 = 0;
    bool alive = true;            // target alive after WM_CLOSE
    bool exitsOnClose = false;    // target exits while we wait
    bool terminateOk = true;
    bool identityMatches = true;  // PID/image check
    bool noWindows = true;
    int closeCalls = 0, terminateCalls = 0, waitLoops = 0, softRequests = 0;
    int explorerWindowsClosed = 0, genericWindowsClosed = 0;
} fake;

DWORD GetCurrentProcessId() { return fake.self; }
int wcscmp(const wchar_t* a, const wchar_t* b) {
    while (*a && *b && *a == *b) { ++a; ++b; }
    return static_cast<int>(*a) - static_cast<int>(*b);
}
HANDLE OpenFileMappingW(DWORD, BOOL, const wchar_t* name) {
    if (wcscmp(name, L"Local\\GlassHostPid.x64") == 0 && fake.hostX64) return reinterpret_cast<HANDLE>(&fake.hostX64);
    if (wcscmp(name, L"Local\\GlassHostPid.x86") == 0 && fake.hostX86) return reinterpret_cast<HANDLE>(&fake.hostX86);
    return nullptr;
}
void* MapViewOfFile(HANDLE h, DWORD, DWORD, DWORD, size_t) { return h; }
BOOL UnmapViewOfFile(void*) { return TRUE; }
BOOL CloseHandle(HANDLE) { return TRUE; }

HANDLE OpenProcess(DWORD, BOOL, DWORD) { return reinterpret_cast<HANDLE>(3); }
DWORD WaitForSingleObject(HANDLE, DWORD) {
    if (!fake.alive) return WAIT_OBJECT_0;
    return WAIT_TIMEOUT;
}
const wchar_t* fakeImageName = L"C:\\Apps\\target.exe";
BOOL QueryFullProcessImageNameW(HANDLE, DWORD, wchar_t* path, DWORD* length) {
    if (!fake.identityMatches) return FALSE;
    const wchar_t* name = fakeImageName;
    std::wmemcpy(path, name, std::wcslen(name) + 1);
    *length = static_cast<DWORD>(std::wcslen(name));
    return TRUE;
}
BOOL EnumWindows(int (*cb)(HWND, LPARAM), LPARAM param) {
    cb(reinterpret_cast<HWND>(1), param);
    return TRUE;
}
DWORD fakeTargetPid = 42;
DWORD GetWindowThreadProcessId(HWND, DWORD* pid) { *pid = fakeTargetPid; return 1; }
BOOL PostMessageW(HWND, UINT msg, WPARAM, LPARAM) {
    if (msg == WM_CLOSE) ++fake.closeCalls;
    return TRUE;
}
int GetClassNameW(HWND, wchar_t* out, int cap) {
    const wchar_t* cls = L"CabinetWClass";
    if (cap < 13) return 0;
    std::wmemcpy(out, cls, 13);
    return 12;
}
void Sleep(DWORD) { ++fake.waitLoops; if (fake.exitsOnClose) fake.alive = false; }
BOOL TerminateProcess(HANDLE, UINT) {
    ++fake.terminateCalls;
    if (fake.terminateOk) fake.alive = false;
    return fake.terminateOk ? TRUE : FALSE;
}
ULONGLONG GetTickCount64() { return static_cast<ULONGLONG>(fake.waitLoops) * 1000ull; }

namespace GlassShared::GlassPlatformTask { }
namespace Shared::InjectProcessMap {
bool SignalUnloadRequest(DWORD) { ++fake.softRequests; return true; }
}
namespace Shared::GlassStop {
unsigned WakeProcessQueues(DWORD) { return 1; }
}
'''

main = r'''
int main() {
    using namespace Shared::GlassModuleRelease;

    // 1) A normal windowed app exits on WM_CLOSE: no termination.
    fake = Fake{}; fake.exitsOnClose = true;
    auto r = StopProcessGracefully(42, L"target.exe");
    assert(r == StageResult::GracefulExit);
    assert(fake.closeCalls == 1 && fake.terminateCalls == 0);

    // 2) A hung app stays after WM_CLOSE: terminated after the grace window.
    fake = Fake{}; fake.alive = true;
    r = StopProcessGracefully(42, L"target.exe");
    assert(r == StageResult::Terminated);
    assert(fake.closeCalls == 1 && fake.terminateCalls == 1);
    assert(fake.waitLoops * 1000u >= kGracefulExitMs);

    // 3) TerminateProcess failure is reported, not hidden.
    fake = Fake{}; fake.terminateOk = false;
    assert(StopProcessGracefully(42, L"target.exe") == StageResult::Failed);

    // 4) Explorer is never terminated: soft request + file windows only.
    fake = Fake{}; fakeImageName = L"C:\\Windows\\explorer.exe";
    r = ReleaseHolder(42, L"explorer.exe");
    assert(r == StageResult::ExplorerSoft);
    assert(fake.terminateCalls == 0);
    assert(fake.softRequests == 1);
    assert(fake.closeCalls == 1); // only the CabinetWClass window, never the shell's others

    fakeImageName = L"C:\\Apps\\target.exe";

    // 5) Protected targets are skipped entirely.
    for (const wchar_t* exe : {L"dwm.exe", L"lsass.exe", L"csrss.exe", L"winlogon.exe",
                               L"GlassSetup.exe", L"GlassUnins.exe", L"unins000.exe"}) {
        fake = Fake{};
        assert(IsProtectedTarget(42, exe));
        assert(ReleaseHolder(42, exe) == StageResult::NotStarted);
        assert(fake.closeCalls == 0 && fake.terminateCalls == 0 && fake.softRequests == 0);
    }

    // 6) The platform host (rundll32 + GlassCompat) is protected by PID.
    fake = Fake{}; fake.hostX64 = 777;
    assert(IsProtectedTarget(777, L"rundll32.exe"));
    assert(ReleaseHolder(777, L"rundll32.exe") == StageResult::NotStarted);
    fake = Fake{}; fake.hostX86 = 778;
    assert(ReleaseHolder(778, L"rundll32.exe") == StageResult::NotStarted);

    // 7) Own PID and a reused PID (image mismatch) are not touched.
    fake = Fake{};
    assert(ReleaseHolder(fake.self, L"target.exe") == StageResult::NotStarted);
    fake = Fake{}; fake.identityMatches = false;
    assert(StopProcessGracefully(42, L"target.exe") == StageResult::NotStarted);
    assert(fake.closeCalls == 0 && fake.terminateCalls == 0);

    // 8) A list runs in order and stops starting new work after cancellation.
    fake = Fake{}; fake.exitsOnClose = true;
    std::vector<ProcessTarget> targets{{41, L"target.exe"}, {42, L"target.exe"}, {43, L"target.exe"}};
    std::vector<StageResult> results;
    std::atomic_bool cancel{false};
    ReleaseHolders(targets, results, &cancel);
    assert(results.size() == 3);
    assert(results[0] == StageResult::GracefulExit || results[0] == StageResult::Terminated);

    fake = Fake{};
    cancel.store(true);
    ReleaseHolders(targets, results, &cancel);
    assert(results.size() == 3);
    for (const auto& item : results) assert(item == StageResult::NotStarted);
    assert(fake.closeCalls == 0 && fake.terminateCalls == 0);

    std::cout << "PASS: shared holder-release policy: graceful first, terminate only hung, "
                 "explorer never terminated, host/protected/self/reused-PID untouched\n";
}
'''

with tempfile.TemporaryDirectory(prefix='glass-module-release-') as directory:
    cpp = Path(directory) / 'release.cpp'
    exe = Path(directory) / 'release-test'
    cpp.write_text(prefix + body + main, encoding='utf-8')
    compiler = os.environ.get('CXX', 'g++')
    subprocess.run([compiler, '-std=c++17', '-g', '-fsanitize=address,undefined',
                    '-fno-omit-frame-pointer', '-pthread', str(cpp), '-o', str(exe)], check=True)
    subprocess.run([str(exe)], check=True)
