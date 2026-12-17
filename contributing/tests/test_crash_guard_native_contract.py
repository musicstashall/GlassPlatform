#!/usr/bin/env python3
"""Portable contracts for CrashGuard re-entry and read-only injection-map loads."""

from pathlib import Path
import os
import shutil
import subprocess
import tempfile
import unittest
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8")


def function(source: str, signature: str) -> str:
    start = source.index(signature)
    brace = source.index("{", start)
    depth = 0
    for index in range(brace, len(source)):
        if source[index] == "{":
            depth += 1
        elif source[index] == "}":
            depth -= 1
            if depth == 0:
                return source[start:index + 1]
    raise AssertionError(f"unclosed function: {signature}")


class CrashGuardNativeContractTests(unittest.TestCase):
    def test_reentry_guard_is_per_thread_and_precedes_diagnostics(self) -> None:
        source = read("GlassCompat/src/CrashGuard.cpp")
        self.assertIn('#include "CrashGuardReentry.h"', source)
        self.assertIn("static thread_local GlassCompat::Detail::CrashGuardReentryState g_crashGuardReentry{};", source)

        veh = function(source, "LONG NTAPI GlassVectoredDumpHandler(EXCEPTION_POINTERS* info)")
        self.assertLess(veh.index("g_crashGuardReentry.TryEnter()"), veh.index("__try"))
        self.assertLess(veh.index("__try"), veh.index("GlassVectoredDumpHandlerImpl(info)"))
        self.assertIn("__except (EXCEPTION_EXECUTE_HANDLER)", veh)
        self.assertLess(veh.index("__except"), veh.index("g_crashGuardReentry.Leave()"))
        self.assertLess(veh.index("g_crashGuardReentry.Leave()"), veh.index("return result;"))
        self.assertIn("return EXCEPTION_CONTINUE_SEARCH;", veh)

        uef = function(source, "LONG NTAPI ExplorerCrashGuardFilter(EXCEPTION_POINTERS* info)")
        self.assertLess(uef.index("g_crashGuardReentry.TryEnter()"), uef.index("__try"))
        self.assertLess(uef.index("__try"), uef.index("RunExplorerCrashGuardDiagnostics(info)"))
        self.assertIn("__except (EXCEPTION_EXECUTE_HANDLER)", uef)
        self.assertLess(uef.index("__except"), uef.index("g_prevExplorerFilter"))
        self.assertIn("previous && previous != ExplorerCrashGuardFilter", uef)
        self.assertIn("result = previous(info);", uef)
        self.assertIn("__finally", uef)
        self.assertLess(uef.index("result = previous(info);"), uef.index("g_crashGuardReentry.Leave()"))
        self.assertLess(uef.index("g_crashGuardReentry.Leave()"), uef.index("return result;"))
        self.assertIn("return EXCEPTION_CONTINUE_SEARCH;", uef)

        diagnostics = function(source, "void RunExplorerCrashGuardDiagnostics(EXCEPTION_POINTERS* info)")
        self.assertIn('LogFaultingModuleProbe(info, "UEF")', diagnostics)
        self.assertIn("TryWriteProcessMiniDump(info, Shared::CrashUserStream::CaptureSiteUef)", diagnostics)
        self.assertIn("RecordExplorerCrashOnce()", diagnostics)

    def test_map_uses_loads_for_read_only_views_and_atomic_writes(self) -> None:
        source = read("GlassShared/src/InjectProcessMap.cpp")
        header = read("GlassShared/include/InjectProcessMap.h")
        self.assertIn("#include <InjectProcessMapAtomic.h>", source)
        self.assertRegex(header, r"\bLONG seq;")
        self.assertNotRegex(header, r"volatile\s+LONG\s+seq")
        self.assertIn("static_assert(sizeof(Slot) == 176", header)
        self.assertIn("static_assert(alignof(Slot) == 4", header)
        self.assertIn("static_assert(offsetof(Slot, seq) == 0", header)
        self.assertIn("static_assert(offsetof(Slot, pid) == 4", header)
        self.assertIn("static_assert(offsetof(Slot, kind) == 8", header)
        atomic = read("GlassShared/include/InjectProcessMapAtomic.h")
        self.assertIn("std::atomic_ref<T>::is_always_lock_free", atomic)
        self.assertIn(".load(std::memory_order_acquire)", atomic)
        self.assertNotIn("compare_exchange", atomic)
        self.assertIn("offsetof(Slot, kind) == 8", atomic)

        find = function(source, "Slot* FindSlotByPid(Header* header, DWORD pid)")
        self.assertIn("Detail::ReadShared32(header->slots[i].pid)", find)
        self.assertNotIn("InterlockedCompareExchange", find)

        stable = function(source, "bool ReadSlotStable(Slot& src, Slot& dst)")
        self.assertEqual(stable.count("Detail::ReadShared32(src.seq)"), 2)
        self.assertIn("MemoryBarrier()", stable)
        self.assertIn("Detail::CopySlotSnapshot(src, dst, s1)", stable)
        self.assertNotIn("dst = src", stable)

        read_pid = function(source, "bool TryReadSlotForPid(DWORD pid, Slot& outSlot)")
        self.assertIn("MapHeaderView(FILE_MAP_READ)", read_pid)
        self.assertEqual(read_pid.count("Detail::ReadShared32(slot->seq)"), 2)
        self.assertIn("Detail::CopySlotSnapshot(*slot, copy, seq1)", read_pid)
        self.assertIn("copy.pid == pid && copy.state != State::Empty", read_pid)
        self.assertNotIn("InterlockedCompareExchange", read_pid)
        self.assertNotIn("Slot copy = *slot", read_pid)

        for signature in ("bool TryGetModuleBits(DWORD pid, std::uint32_t& outBits)",
                          "bool TryGetShutdownPhase(DWORD pid, std::uint32_t& outPhase)"):
            getter = function(source, signature)
            self.assertIn("MapHeaderView(FILE_MAP_READ)", getter)
            self.assertIn("Detail::ReadShared32(slot->pid)", getter)

        claim = function(source, "Slot* ClaimFreeSlot(Header* header, DWORD pid)")
        self.assertIn("InterlockedCompareExchange(", claim)
        self.assertIn("static_cast<LONG>(pid)", claim)
        self.assertIn("0) == 0", claim)
        clear = function(source, "bool TryClearPidFromMapping(const wchar_t* mappingName, DWORD pid)")
        self.assertIn("InterlockedExchange(reinterpret_cast<volatile LONG*>(&slot->pid), 0)", clear)
        self.assertIn("MapHeaderViewNamed(mappingName, FILE_MAP_WRITE)", clear)
        for signature in ("void BeginSlotWrite(Slot& slot)", "void EndSlotWrite(Slot& slot)"):
            writer = function(source, signature)
            self.assertIn("InterlockedIncrement(reinterpret_cast<volatile LONG*>(&slot.seq))", writer)
        self.assertNotRegex(source, r"InterlockedCompareExchange\s*\([^;]*?,\s*0\s*,\s*0\s*\)")

    def test_dump_throttle_and_unload_contract_are_preserved(self) -> None:
        source = read("GlassCompat/src/CrashGuard.cpp")
        writer = function(source, "void TryWriteProcessMiniDump(EXCEPTION_POINTERS* info, std::uint32_t captureSite)")
        self.assertIn("kMinMsBetweenOkDumps = 2000ull", writer)
        self.assertIn("s_lastSuccessfulDumpMs64.load(std::memory_order_relaxed)", writer)
        self.assertIn("s_lastSuccessfulDumpMs64.store(GetTickCount64(), std::memory_order_relaxed)", writer)
        self.assertIn("BuildCrashSnapshot(info, captureSite, snapshot)", writer)
        self.assertIn("InvokeMiniDumpWriteDump(pid, hFile, dtype, &mei, usi)", writer)
        self.assertIn("MiniDumpNormal", writer)

        uninstall = function(source, "void GlassCompat::UninstallProcessCrashGuard()")
        self.assertIn("RemoveVectoredExceptionHandler(g_vehFastFail)", uninstall)
        self.assertIn("SetUnhandledExceptionFilter(g_prevExplorerFilter)", uninstall)
        self.assertIn("if (current != ExplorerCrashGuardFilter)", uninstall)
        self.assertIn("SetUnhandledExceptionFilter(current)", uninstall)
        self.assertIn("g_prevExplorerFilter = nullptr", uninstall)

    def test_headers_are_registered_in_projects(self) -> None:
        for project, header in (
            ("GlassCompat/GlassCompat.vcxproj", "Include\\CrashGuardReentry.h"),
            ("GlassCompat/GlassCompat.vcxproj.filters", "Include\\CrashGuardReentry.h"),
            ("GlassShared/GlassShared.vcxproj", "include\\InjectProcessMapAtomic.h"),
            ("GlassShared/GlassShared.vcxproj.filters", "include\\InjectProcessMapAtomic.h"),
        ):
            xml = ET.parse(ROOT / project)
            includes = [item.attrib.get("Include") for item in xml.iter() if item.tag.endswith("ClInclude")]
            self.assertIn(header, includes)

    def test_portable_helpers_on_read_only_memory_and_multiple_threads(self) -> None:
        msvc = (shutil.which("cl") or shutil.which("cl.exe")) if os.name == "nt" else None
        compiler = msvc or shutil.which("g++") or shutil.which("clang++")
        if not compiler:
            self.skipTest("C++20 compiler required (g++, clang++ or MSVC cl)")
        harness = r'''
#include <atomic>
#include <cassert>
#include <cstdint>
#include <cstring>
#include <cwchar>
#include <thread>
#include <type_traits>
#include "GlassCompat/Include/CrashGuardReentry.h"
#include "GlassShared/include/InjectProcessMapAtomic.h"
#ifdef _WIN32
#include <windows.h>
#ifdef _MSC_VER
#include "GlassShared/include/InjectProcessMap.h"
#endif
#else
#include <sys/mman.h>
#include <unistd.h>
#endif

thread_local GlassCompat::Detail::CrashGuardReentryState state{};

#pragma pack(push, 4)
struct FakeSlot {
    std::int32_t seq;
    std::uint32_t pid;
    std::uint8_t kind;
    std::uint8_t path;
    std::uint8_t state;
    std::uint8_t reserved;
    std::uint32_t flags;
    wchar_t name[8];
};
#pragma pack(pop)

int main() {
    constexpr GlassCompat::Detail::CrashGuardReentryState initial{};
    static_assert(!initial.active);
    static_assert(std::is_trivially_default_constructible_v<GlassCompat::Detail::CrashGuardReentryState>);
    static_assert(std::is_trivially_destructible_v<GlassCompat::Detail::CrashGuardReentryState>);
    static_assert(std::atomic_ref<std::uint32_t>::is_always_lock_free);
    static_assert(std::atomic_ref<std::int32_t>::is_always_lock_free);
#ifdef _MSC_VER
    static_assert(sizeof(Shared::InjectProcessMap::Slot) == 176);
    static_assert(alignof(Shared::InjectProcessMap::Slot) == 4);
    static_assert(offsetof(Shared::InjectProcessMap::Slot, seq) == 0);
    static_assert(offsetof(Shared::InjectProcessMap::Slot, pid) == 4);
    static_assert(offsetof(Shared::InjectProcessMap::Slot, kind) == 8);
    LONG nativeSeq = -42;
    DWORD nativePid = 123;
    assert(Shared::InjectProcessMap::Detail::ReadShared32(nativeSeq) == -42);
    assert(Shared::InjectProcessMap::Detail::ReadShared32(nativePid) == 123);
#endif

    assert(state.TryEnter());
    assert(!state.TryEnter());
    std::thread other([] {
        assert(state.TryEnter());
        assert(!state.TryEnter());
        state.Leave();
        assert(state.TryEnter());
        state.Leave();
    });
    other.join();
    assert(!state.TryEnter());
    state.Leave();
    assert(state.TryEnter());
    state.Leave();

#ifdef _WIN32
    SYSTEM_INFO info{};
    GetSystemInfo(&info);
    const size_t page = info.dwPageSize;
    void* memory = VirtualAlloc(nullptr, page, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    assert(memory);
#else
    const size_t page = static_cast<size_t>(sysconf(_SC_PAGESIZE));
    void* memory = mmap(nullptr, page, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    assert(memory != MAP_FAILED);
#endif
    auto* slot = static_cast<FakeSlot*>(memory);
    slot->pid = 0x12345678u;
    slot->seq = -42;
    slot->kind = 3;
    slot->path = 1;
    slot->state = 2;
    slot->reserved = 4;
    slot->flags = 0xabcdef01u;
    slot->name[0] = L'G';
    slot->name[1] = L'l';
    slot->name[2] = L'a';
    slot->name[3] = L's';
    slot->name[4] = L's';
    slot->name[5] = L'\0';
#ifdef _WIN32
    DWORD oldProtect = 0;
    assert(VirtualProtect(memory, page, PAGE_READONLY, &oldProtect));
#else
    assert(mprotect(memory, page, PROT_READ) == 0);
#endif
    assert(Shared::InjectProcessMap::Detail::ReadShared32(slot->pid) == 0x12345678u);
    assert(Shared::InjectProcessMap::Detail::ReadShared32(slot->seq) == -42);
    FakeSlot copy{};
    Shared::InjectProcessMap::Detail::CopySlotSnapshot(*slot, copy, -42);
    assert(copy.seq == -42 && copy.pid == 0x12345678u);
    assert(copy.kind == 3 && copy.path == 1 && copy.state == 2 && copy.reserved == 4);
    assert(copy.flags == 0xabcdef01u && std::wcscmp(copy.name, L"Glass") == 0);
#ifdef _WIN32
    assert(VirtualFree(memory, 0, MEM_RELEASE));
#else
    assert(munmap(memory, page) == 0);
#endif
}
'''
        with tempfile.TemporaryDirectory(prefix="GlassCrashGuardNative-") as tmp:
            src = Path(tmp) / "native.cpp"
            exe = Path(tmp) / ("native.exe" if os.name == "nt" else "native")
            src.write_text(harness, encoding="utf-8")
            if msvc:
                flags = ["/nologo", "/std:c++20", "/EHsc", "/W4", "/WX", "/O2", "/I", str(ROOT), str(src),
                         f"/Fo:{Path(tmp) / 'native.obj'}", f"/Fe:{exe}"]
            else:
                flags = ["-std=c++20", "-O2", "-Wall", "-Wextra", "-Werror"]
                if os.name != "nt":
                    flags.append("-pthread")
                flags.extend(["-I", str(ROOT), str(src), "-o", str(exe)])
            subprocess.run([compiler, *flags], check=True)
            subprocess.run([str(exe)], check=True)


if __name__ == "__main__":
    unittest.main()
