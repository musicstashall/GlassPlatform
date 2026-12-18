#!/usr/bin/env python3
"""
Unit and integration tests for `contributing/tools/resolve_crash_report.py`
and the tracked crashdump analysis skills.

Constructs genuine spec-compliant synthetic Microsoft MSF 7.00 PDBs (Stream 1
Info + Named Stream Map -> `/names`, Stream 2 TPI, Stream 3 DBI + ModInfo +
SectionContrib + Optional Debug Header + OMAP, Stream 4 IPI, Publics `S_PUB32`,
Module `S_GPROC32`/`S_LPROC32`/`S_INLINESITE`, C13 `DEBUG_S_LINES`/
`DEBUG_S_FILECHKSMS`/`DEBUG_S_INLINEELINES`) and synthetic Windows `MDMP`
minidumps with `GlassCrashSnapshotV1` (`0x474C0001`).
"""

from __future__ import annotations

import json
import struct
import subprocess
import sys
import tempfile
import unittest
import uuid
import zipfile
from unittest.mock import patch
from pathlib import Path
from typing import Dict, List, Optional, Sequence, Tuple

REPO_ROOT = Path(__file__).resolve().parents[2]
TOOLS_DIR = REPO_ROOT / "contributing" / "tools"
RESOLVER_SCRIPT = TOOLS_DIR / "resolve_crash_report.py"

sys.path.insert(0, str(TOOLS_DIR))
import resolve_crash_report as rcr  # noqa: E402


# ---------------------------------------------------------------------------
# Synthetic MSF 7.00 PDB Builder
# ---------------------------------------------------------------------------

def _align4_bytes(data: bytes) -> bytes:
    rem = len(data) % 4
    return data if rem == 0 else data + b"\x00" * (4 - rem)


def _cv_record(kind: int, payload: bytes) -> bytes:
    body = _align4_bytes(struct.pack("<H", kind) + payload)
    return struct.pack("<H", len(body)) + body


def _c13_subsection(kind: int, payload: bytes) -> bytes:
    return struct.pack("<II", kind, len(payload)) + _align4_bytes(payload)


def _build_msf7(streams: Sequence[bytes], block_size: int = 4096) -> bytes:
    """Pack a sequence of streams into a valid MSF 7.00 container."""
    # Block 0: SuperBlock
    # Block 1: Free Block Map 1
    # Block 2: Free Block Map 2
    # Block 3: Directory Block Map
    # Block 4+: Directory blocks, then stream data blocks
    next_block = 4
    stream_blocks: List[List[int]] = []

    # First compute directory size so we know how many directory blocks to reserve.
    total_data_blocks = 0
    for s in streams:
        if s:
            total_data_blocks += (len(s) + block_size - 1) // block_size
    dir_size = 4 + len(streams) * 4 + total_data_blocks * 4
    dir_block_count = (dir_size + block_size - 1) // block_size
    dir_blocks = list(range(next_block, next_block + dir_block_count))
    next_block += dir_block_count

    for s in streams:
        if not s:
            stream_blocks.append([])
            continue
        nb = (len(s) + block_size - 1) // block_size
        blks = list(range(next_block, next_block + nb))
        next_block += nb
        stream_blocks.append(blks)

    num_blocks = next_block
    image = bytearray(num_blocks * block_size)

    # SuperBlock (block 0)
    superblock = rcr.MSF7_MAGIC + struct.pack(
        "<IIIIII",
        block_size,
        1,  # free_block_map_block
        num_blocks,
        dir_size,
        0,
        3,  # block_map_addr
    )
    image[0 : len(superblock)] = superblock

    # Directory Block Map (block 3)
    dir_map_bytes = struct.pack(f"<{len(dir_blocks)}I", *dir_blocks)
    image[3 * block_size : 3 * block_size + len(dir_map_bytes)] = dir_map_bytes

    # Stream Directory bytes
    dir_parts = [struct.pack("<I", len(streams))]
    for s in streams:
        dir_parts.append(struct.pack("<I", len(s)))
    for blks in stream_blocks:
        if blks:
            dir_parts.append(struct.pack(f"<{len(blks)}I", *blks))
    dir_bytes = b"".join(dir_parts)
    assert len(dir_bytes) == dir_size

    for i, blk in enumerate(dir_blocks):
        chunk = dir_bytes[i * block_size : (i + 1) * block_size]
        image[blk * block_size : blk * block_size + len(chunk)] = chunk

    for s, blks in zip(streams, stream_blocks):
        for i, blk in enumerate(blks):
            chunk = s[i * block_size : (i + 1) * block_size]
            image[blk * block_size : blk * block_size + len(chunk)] = chunk

    return bytes(image)


def _build_stream1_pdb_info(guid_obj: uuid.UUID, age: int, named_streams: Dict[str, int]) -> bytes:
    header = struct.pack("<III", 20000404, 0x65432100, age) + guid_obj.bytes_le
    names_buf = bytearray()
    entries: List[Tuple[int, int]] = []
    for name, sidx in named_streams.items():
        off = len(names_buf)
        names_buf.extend(name.encode("utf-8") + b"\x00")
        entries.append((off, sidx))

    capacity = max(1, len(entries))
    present_words = (capacity + 31) // 32
    present_bits = [0] * present_words
    for i in range(len(entries)):
        present_bits[i // 32] |= 1 << (i % 32)

    nsm = bytearray()
    nsm.extend(struct.pack("<I", len(names_buf)))
    nsm.extend(names_buf)
    nsm.extend(struct.pack("<II", len(entries), capacity))
    nsm.extend(struct.pack("<I", present_words))
    nsm.extend(struct.pack(f"<{present_words}I", *present_bits))
    nsm.extend(struct.pack("<I", 0))  # deleted bitvector empty
    for name_off, sidx in entries:
        nsm.extend(struct.pack("<II", name_off, sidx))
    return header + bytes(nsm)


def _build_names_stream(strings: Sequence[str]) -> Tuple[bytes, Dict[str, int]]:
    buf = bytearray(b"\x00")
    offsets: Dict[str, int] = {}
    for s in strings:
        offsets[s] = len(buf)
        buf.extend(s.encode("utf-8") + b"\x00")
    raw = struct.pack("<III", 0xEFFEEFFE, 1, len(buf)) + bytes(buf)
    return raw, offsets


def _build_section_header(name: str, virt_size: int, virt_addr: int, raw_size: int) -> bytes:
    raw_name = name.encode("ascii")[:8].ljust(8, b"\x00")
    return raw_name + struct.pack("<IIIIIIHHI", virt_size, virt_addr, raw_size, 0x400, 0, 0, 0, 0, 0x60000020)


def _build_tpi_stream(classes: Sequence[Tuple[int, str]]) -> bytes:
    ti_begin = 0x1000
    recs = bytearray()
    for _expected_ti, cname in classes:
        # LF_CLASS (0x1504): count(2), props(2), field(4), derived(4), vshape(4), size(2), name\0
        payload = struct.pack("<HHIIIH", 0, 0, 0, 0, 0, 16) + cname.encode("utf-8") + b"\x00"
        recs.extend(_cv_record(rcr.LF_CLASS, payload))
    hdr = struct.pack(
        "<IIIIIHHIiiii",
        20040203,
        56,
        ti_begin,
        ti_begin + len(classes),
        len(recs),
        0xFFFF,
        0xFFFF,
        4,
        0,
        0,
        0,
        0,
    )
    hdr = hdr.ljust(56, b"\x00")
    return hdr + bytes(recs)


def _build_ipi_stream(funcs: Sequence[Tuple[int, int, str]]) -> bytes:
    """Each item is `(leaf_kind, ref_id, name)` starting at TypeIndex 0x1000."""
    ti_begin = 0x1000
    recs = bytearray()
    for leaf, ref_id, name in funcs:
        payload = struct.pack("<II", ref_id, 0) + name.encode("utf-8") + b"\x00"
        recs.extend(_cv_record(leaf, payload))
    hdr = struct.pack("<IIIII", 20040203, 56, ti_begin, ti_begin + len(funcs), len(recs)).ljust(56, b"\x00")
    return hdr + bytes(recs)


def _build_synthetic_pdb(
    guid_obj: uuid.UUID,
    age: int,
    *,
    with_omap: bool = False,
) -> bytes:
    """
    Create a realistic MSF 7.00 PDB containing:
      - Section 1 (.text): VA=0x1000, size=0x4000 (or Orig VA=0x1000 with OMAP shift +0x2000)
      - Module 0:
          * S_GPROC32 `GlassCompat::CrashGuard::WriteDump` at sec 1 off 0x0010, size 0x80
            - S_INLINESITE (inlinee 0x1000 -> `GlassCompat::GuardHelper::CaptureMini`)
              covering rel [0x20, 0x38) at `GlassCompat/Include/GuardHelper.h:42`
            - C13 DEBUG_S_LINES:
              off 0x0010 -> `CrashGuard.cpp:175`
              off 0x0018 -> `0xFEEFEE` (compiler hidden line, must be ignored)
              off 0x0024 -> `CrashGuard.cpp:188`
      - Publics (`S_PUB32`) in sym_record_stream:
          * `?HandleEvent@CoreHooks@GlassCore@@YAXH@Z` at sec 1 off 0x0200
    """
    names_stream, str_offs = _build_names_stream(
        [
            r"C:\src\GlassCompat\src\CrashGuard.cpp",
            r"C:\src\GlassCompat\Include\GuardHelper.h",
        ]
    )

    tpi_stream = _build_tpi_stream([(0x1000, "GlassCompat::GuardHelper")])
    ipi_stream = _build_ipi_stream([(rcr.LF_MFUNC_ID, 0x1000, "CaptureMini")])

    # Stream indices:
    # 0: old dir (empty)
    # 1: PDB Info
    # 2: TPI
    # 3: DBI
    # 4: IPI
    # 5: /names string table
    # 6: sym_record_stream (S_PUB32)
    # 7: Module 0 sym + C13 stream
    # 8: SectionHdr
    # 9: OmapToSrc (optional)
    # 10: SectionHdrOrig (optional)
    stream1 = _build_stream1_pdb_info(guid_obj, age, {"/names": 5})

    # Stream 6: Publics (`S_PUB32`)
    pub_payload = (
        struct.pack("<IIH", 2, 0x0200, 1)
        + b"?HandleEvent@CoreHooks@GlassCore@@YAXH@Z\x00"
    )
    sym_record_stream = _cv_record(rcr.S_PUB32, pub_payload)

    # Stream 7: Module 0 symbol stream + C13 debug subsections
    # Build C13 DEBUG_S_FILECHKSMS first so we know file_id offsets
    chk_crash = struct.pack("<IBB", str_offs[r"C:\src\GlassCompat\src\CrashGuard.cpp"], 0, 0)
    chk_crash = _align4_bytes(chk_crash)
    fid_crash = 0
    fid_guard = len(chk_crash)
    chk_guard = _align4_bytes(
        struct.pack("<IBB", str_offs[r"C:\src\GlassCompat\Include\GuardHelper.h"], 0, 0)
    )
    filechksms_payload = chk_crash + chk_guard

    # C13 DEBUG_S_INLINEELINES (sig=0): inlinee=0x1000, fid_guard, line=42
    inlineelines_payload = struct.pack("<IIII", 0, 0x1000, fid_guard, 42)

    # C13 DEBUG_S_LINES for sec 1, off_con=0x0010, cb_con=0x80
    # 3 line entries: (0x00, 175), (0x08, 0xFEEFEE), (0x14, 188)
    file_block = struct.pack(
        "<III" + "II" * 3,
        fid_crash,
        3,
        12 + 3 * 8,
        0x00,
        175 | 0x80000000,
        0x08,
        0x00FEEFEE,
        0x14,
        188 | 0x80000000,
    )
    lines_payload = struct.pack("<IHHI", 0x0010, 1, 0, 0x80) + file_block

    c13_data = (
        _c13_subsection(rcr.DEBUG_S_FILECHKSMS, filechksms_payload)
        + _c13_subsection(rcr.DEBUG_S_INLINEELINES, inlineelines_payload)
        + _c13_subsection(rcr.DEBUG_S_LINES, lines_payload)
    )

    # Module 0 CV symbols: signature(4) + S_GPROC32 + S_INLINESITE + S_INLINESITE_END + S_END
    # Binary annotations for S_INLINESITE:
    #   ChangeCodeOffset (op=3, 0x20) -> starts at proc_off + 0x20
    #   ChangeCodeLength (op=4, 0x18) -> range [proc_off+0x20, proc_off+0x38)
    #   Eof (op=0)
    inline_ann = bytes([3, 0x20, 4, 0x18, 0])
    inl_rec = _cv_record(
        rcr.S_INLINESITE,
        struct.pack("<III", 0, 0, 0x1000) + inline_ann,
    )
    inl_end_rec = _cv_record(rcr.S_INLINESITE_END, b"")
    end_rec = _cv_record(rcr.S_END, b"")

    proc_payload = (
        struct.pack(
            "<IIIIIIIIHB",
            0,  # p_parent
            0,  # p_end
            0,  # p_next
            0x80,  # code_size
            0,  # dbg_start
            0x80,  # dbg_end
            0,  # type_index
            0x0010,  # offset
            1,  # segment
            0,  # flags
        )
        + b"GlassCompat::CrashGuard::WriteDump\x00"
    )
    proc_rec = _cv_record(rcr.S_GPROC32, proc_payload)
    mod_syms = struct.pack("<I", 4) + proc_rec + inl_rec + inl_end_rec + end_rec
    mod0_stream = mod_syms + c13_data

    # Stream 8: SectionHdr
    sec_hdr_stream = _build_section_header(".text", 0x4000, 0x1000, 0x4000)

    # Optional OMAP streams (9 & 10): linked RVA 0x3000 -> original RVA 0x1000
    if with_omap:
        sec_hdr_linked = _build_section_header(".text", 0x4000, 0x3000, 0x4000)
        omap_to_src_stream = struct.pack("<II", 0x3000, 0x1000)
        sec_hdr_orig_stream = sec_hdr_stream
        sec_hdr_stream = sec_hdr_linked
    else:
        omap_to_src_stream = b""
        sec_hdr_orig_stream = b""

    # Stream 3: DBI
    mod0_info = (
        struct.pack(
            "<IHHiiIHHIIHHIIIHHIII",
            0,  # unused1
            1,  # sc_section
            0,
            0x0010,  # sc_offset
            0x0080,  # sc_size
            0x60000020,
            0,  # sc_mod_idx
            0,
            0,
            0,
            0,  # flags
            7,  # sym_stream
            len(mod_syms),
            0,  # c11
            len(c13_data),
            2,  # source_file_count
            0,
            0,
            0,
            0,
        )
        + b"CrashGuard.obj\x00CrashGuard.obj\x00"
    )
    mod0_info = _align4_bytes(mod0_info)

    # SectionContrib (Ver60 = 0xF12FBA2D, 28-byte entries)
    sec_contrib = struct.pack("<I", 0xF12FBA2D) + struct.pack(
        "<HHiiIHHII",
        1,  # section
        0,
        0x0010,  # offset
        0x0080,  # size
        0x60000020,
        0,  # module_index
        0,
        0,
        0,
    )

    # Optional Debug Header (11 uint16 slots)
    opt_slots = [0xFFFF] * 11
    opt_slots[5] = 8  # SectionHdr
    if with_omap:
        opt_slots[3] = 9   # OmapToSrc
        opt_slots[10] = 10  # SectionHdrOrig
    opt_dbg_hdr = struct.pack(f"<{len(opt_slots)}H", *opt_slots)

    # EC substream (put 8 dummy bytes BEFORE OptDbgHdr to prove substream order!)
    ec_substream = b"EC_DUMMY"

    dbi_hdr = struct.pack(
        "<iIIHHHHHHiiiiiIiiHHI",
        -1,  # version_signature
        19990903,  # V70
        age,
        0xFFFF,  # global_stream
        0,
        0xFFFF,  # public_stream
        0,
        6,  # sym_record_stream
        0,
        len(mod0_info),  # mod_info_size
        len(sec_contrib),  # sec_contrib_size
        0,  # sec_map_size
        0,  # src_info_size
        0,  # type_srv_map_size
        0,  # mfc
        len(opt_dbg_hdr),  # optional_dbg_hdr_size (offset 48)
        len(ec_substream),  # ec_substream_size (offset 52)
        0,  # flags
        0x8664,  # machine AMD64
        0,
    )
    # Note: EC substream precedes OptionalDbgHeader in DBI payload!
    dbi_stream = dbi_hdr + mod0_info + sec_contrib + ec_substream + opt_dbg_hdr

    streams: List[bytes] = [
        b"",  # 0
        stream1,  # 1
        tpi_stream,  # 2
        dbi_stream,  # 3
        ipi_stream,  # 4
        names_stream,  # 5
        sym_record_stream,  # 6
        mod0_stream,  # 7
        sec_hdr_stream,  # 8
    ]
    if with_omap:
        streams.extend([omap_to_src_stream, sec_hdr_orig_stream])

    return _build_msf7(streams)


# ---------------------------------------------------------------------------
# Synthetic Windows Minidump (`MDMP`) Builder
# ---------------------------------------------------------------------------

def _build_synthetic_minidump(guid_obj: uuid.UUID, age: int, *, capture_site: Optional[int] = 1) -> bytes:
    """
    Build a minimal valid x64 `MDMP` minidump with:
      - SystemInfoStream (x64, Windows 10.0.26100)
      - MiscInfoStream (PID=4242)
      - ExceptionStream (TID=777, 0xC0000005 READ 0x0 at GlassCompat.dll+0x1034)
      - ModuleListStream (explorer.exe + GlassCompat.dll with matching RSDS)
      - ThreadListStream (TID=777 with stack containing return addr GlassCompat.dll+0x1014)
      - GlassCrashSnapshotV1 (0x474C0001)
    """
    buf = bytearray(32)  # MINIDUMP_HEADER placeholder
    dirs: List[Tuple[int, int, int]] = []  # (type, size, rva)

    def _append(payload: bytes) -> Tuple[int, int]:
        rva = len(buf)
        buf.extend(payload)
        return rva, len(payload)

    def _append_mdmp_str(text: str) -> int:
        enc = text.encode("utf-16-le")
        rva, _ = _append(struct.pack("<I", len(enc)) + enc + b"\x00\x00")
        return rva

    # Strings & CV RSDS record
    exe_name_rva = _append_mdmp_str(r"C:\Windows\explorer.exe")
    gc_name_rva = _append_mdmp_str(r"C:\Program Files\GlassPlatform\x64\GlassCompat.dll")
    cv_rsds = b"RSDS" + guid_obj.bytes_le + struct.pack("<I", age) + b"GlassCompat.pdb\x00"
    cv_rva, cv_size = _append(cv_rsds)

    # SystemInfoStream (56 bytes)
    sys_info = struct.pack("<HHBBHIII", 9, 6, 0, 0, 0, 10, 0, 26100).ljust(56, b"\x00")
    rva, sz = _append(sys_info)
    dirs.append((rcr.MDMP_STREAM_SYSTEM_INFO, sz, rva))

    # MiscInfoStream (24 bytes)
    misc_info = struct.pack("<IIIIII", 24, 1, 4242, 0, 0, 0)
    rva, sz = _append(misc_info)
    dirs.append((rcr.MDMP_STREAM_MISC_INFO, sz, rva))

    # ModuleListStream (2 modules, 108-byte stride)
    def _mod_entry(base: int, size: int, name_rva: int, ver_ms: int, ver_ls: int, csz: int, crva: int,
                   prod_ms: int = 0, prod_ls: int = 0) -> bytes:
        entry = bytearray(108)
        struct.pack_into("<QIIII", entry, 0, base, size, 0, 0x67000001, name_rva)
        struct.pack_into("<II", entry, 32, ver_ms, ver_ls)
        struct.pack_into("<II", entry, 40, prod_ms, prod_ls)
        struct.pack_into("<II", entry, 76, csz, crva)
        return bytes(entry)

    gc_base = 0x00007FF810000000
    mod_list = (
        struct.pack("<I", 2)
        + _mod_entry(0x00007FF700000000, 0x400000, exe_name_rva, 0x000A0000, 0x65F40001, 0, 0)
        + _mod_entry(gc_base, 0x50000, gc_name_rva, 0x00020000, 0x0000002A, cv_size, cv_rva,
                     0x00020000, 0x0000008B)
    )
    rva, sz = _append(mod_list)
    dirs.append((rcr.MDMP_STREAM_MODULE_LIST, sz, rva))

    # ExceptionStream (168 bytes)
    exc = bytearray(168)
    struct.pack_into("<I", exc, 0, 777)  # TID
    struct.pack_into("<II", exc, 8, 0xC0000005, 0)
    struct.pack_into("<Q", exc, 24, gc_base + 0x1034)  # ExceptionAddress inside S_INLINESITE
    struct.pack_into("<I", exc, 32, 2)
    struct.pack_into("<QQ", exc, 40, 0, 0x0000000000000018)  # READ 0x18
    rva, sz = _append(bytes(exc))
    dirs.append((rcr.MDMP_STREAM_EXCEPTION, sz, rva))

    # ThreadListStream (1 thread, 48-byte entry) + raw stack containing return addr gc_base + 0x1014
    stack_bytes = struct.pack("<QQQQ", 0x1111, gc_base + 0x1014, 0x2222, gc_base + 0x1208)
    stack_rva, stack_sz = _append(stack_bytes)
    thr = bytearray(48)
    struct.pack_into("<I", thr, 0, 777)
    struct.pack_into("<Q", thr, 24, 0x000000000014F000)  # stack VA
    struct.pack_into("<II", thr, 32, stack_sz, stack_rva)
    rva, sz = _append(struct.pack("<I", 1) + bytes(thr))
    dirs.append((rcr.MDMP_STREAM_THREAD_LIST, sz, rva))

    # GlassCrashSnapshotV1 user stream (256 bytes)
    snap = struct.pack(
        "<IIIIIIIIQIIIIIIIIIIIIIIQQ64sI19I",
        rcr.GLASS_CRASH_MAGIC,  # magic
        1,  # version
        256,  # structSize
        64,  # archBits
        4242,  # pid
        777,  # tid
        0xC0000005,  # exceptionCode
        capture_site if capture_site is not None else 0,  # CaptureSiteVeh by default
        gc_base + 0x1034,  # exceptionAddress
        1,  # faultGlassMask
        3,  # glassLoadedMask
        9001,  # hostPid
        1 | 64 | 128,  # StopOpen | InjectSlotFound | IsExplorer
        2,  # slotKind
        1,  # slotPath
        3,  # slotState
        0x3F,  # slotModuleBits
        0,  # slotUnloadResult
        0x10,  # slotDiagFlags
        0x20,  # slotDiagLifecycle
        0,  # slotShutdownPhase
        14,  # slotSubclassWindowTotal
        0,  # reserved0
        0x000000000000000F,  # slotSubclassKindMask
        133800000000000000,  # fileTimeUtc
        b"GlassCompat.dll".ljust(64, b"\x00"),
        2,  # explorerCrashSeriesCount
        *([0] * 19),
    )
    assert len(snap) == 256
    if capture_site is not None:
        rva, sz = _append(snap)
        dirs.append((rcr.GLASS_CRASH_USER_STREAM, sz, rva))

    # Stream Directory
    dir_rva = len(buf)
    for stype, dsize, drva in dirs:
        buf.extend(struct.pack("<III", stype, dsize, drva))

    # Patch MINIDUMP_HEADER
    struct.pack_into("<4sIIIIII", buf, 0, b"MDMP", 0xA793, len(dirs), dir_rva, 0, 0x67000001, 0)
    return bytes(buf)


# ---------------------------------------------------------------------------
# Test Suite
# ---------------------------------------------------------------------------

class ResolveCrashReportTests(unittest.TestCase):
    def test_module_identity_is_exact(self) -> None:
        for name in ("GLASSCOMPAT.DLL", "GlassSettings.Native.dll", "GlassShellHost.exe"):
            self.assertIsNotNone(rcr.GLASS_MODULE_RE.match(name))
        for name in ("GlassCompatBackup.dll", "GlassRenderer.dll", "WndCompat.dll.old"):
            self.assertIsNone(rcr.GLASS_MODULE_RE.match(name))

    def test_msf7_rsds_identity_and_inspect_pdb(self) -> None:
        guid_obj = uuid.UUID("12345678-9abc-def0-1122-334455667788")
        pdb_bytes = _build_synthetic_pdb(guid_obj, age=0x1A)
        with tempfile.TemporaryDirectory() as td:
            pdb_path = Path(td) / "GlassCompat.pdb"
            pdb_path.write_bytes(pdb_bytes)
            ident = rcr.try_read_pdb_identity_file(pdb_path)
            self.assertIsNotNone(ident)
            assert ident is not None
            self.assertEqual(ident.rsds_id, "123456789ABCDEF011223344556677881A")
            self.assertEqual(ident.age, 0x1A)

            proc = subprocess.run(
                [sys.executable, str(RESOLVER_SCRIPT), "--inspect-pdb", str(pdb_path)],
                capture_output=True,
                text=True,
                check=True,
            )
            info = json.loads(proc.stdout)
            self.assertEqual(info["RsdsId"], "123456789ABCDEF011223344556677881A")
            self.assertEqual(info["Sections"], 1)
            self.assertEqual(info["Modules"], 1)
            self.assertEqual(info["PublicSymbols"], 1)
            self.assertTrue(info["HasStringTable"])

    def test_resolve_gproc_c13_lines_inline_and_pub32(self) -> None:
        guid_obj = uuid.UUID("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")
        pdb_bytes = _build_synthetic_pdb(guid_obj, age=1)
        pdb = rcr.PdbFile(pdb_bytes)

        # 1. RVA inside S_GPROC32 after hidden 0xFEEFEE line -> should still report line 175
        frames_early = pdb.resolve_rva(0x101C)  # sec 1 off 0x001C
        self.assertEqual(len(frames_early), 1)
        self.assertEqual(frames_early[0].function, "GlassCompat::CrashGuard::WriteDump")
        self.assertEqual(frames_early[0].displacement, 0x0C)
        self.assertTrue(frames_early[0].source_file.endswith("CrashGuard.cpp"))
        self.assertEqual(frames_early[0].source_line, 175)
        self.assertFalse(frames_early[0].is_inline)

        # 2. RVA inside S_INLINESITE [0x0030, 0x0048) -> inline frame + outer parent frame
        frames_inl = pdb.resolve_rva(0x1034)  # sec 1 off 0x0034 (proc_off=0x10 + rel=0x24)
        self.assertEqual(len(frames_inl), 2)
        self.assertTrue(frames_inl[0].is_inline)
        self.assertEqual(frames_inl[0].function, "GlassCompat::GuardHelper::CaptureMini")
        self.assertEqual(frames_inl[0].displacement, 0x04)
        self.assertTrue(frames_inl[0].source_file.endswith("GuardHelper.h"))
        self.assertEqual(frames_inl[0].source_line, 42)
        self.assertFalse(frames_inl[1].is_inline)
        self.assertEqual(frames_inl[1].function, "GlassCompat::CrashGuard::WriteDump")
        self.assertEqual(frames_inl[1].displacement, 0x24)
        self.assertEqual(frames_inl[1].source_line, 188)

        # 3. RVA outside module procs -> falls back to undecorated S_PUB32
        frames_pub = pdb.resolve_rva(0x1208)  # sec 1 off 0x0208
        self.assertEqual(len(frames_pub), 1)
        self.assertEqual(frames_pub[0].function, "GlassCore::CoreHooks::HandleEvent")
        self.assertEqual(frames_pub[0].displacement, 0x08)

    def test_omap_rva_translation(self) -> None:
        guid_obj = uuid.UUID("00112233-4455-6677-8899-aabbccddeeff")
        pdb_bytes = _build_synthetic_pdb(guid_obj, age=2, with_omap=True)
        pdb = rcr.PdbFile(pdb_bytes)
        self.assertTrue(bool(pdb.omap_to_src))

        # Linked RVA 0x3034 maps via OmapToSrc (0x3000 -> 0x1000) to original RVA 0x1034
        frames = pdb.resolve_rva(0x3034)
        self.assertEqual(len(frames), 2)
        self.assertEqual(frames[0].function, "GlassCompat::GuardHelper::CaptureMini")
        self.assertEqual(frames[1].function, "GlassCompat::CrashGuard::WriteDump")

    def test_zip_symsrv_rsds_mismatch_json_and_strict_cli(self) -> None:
        guid_compat = uuid.UUID("11111111-2222-3333-4444-555555555555")
        guid_wnd = uuid.UUID("66666666-7777-8888-9999-aaaaaaaaaaaa")
        guid_core = uuid.UUID("bbbbbbbb-cccc-dddd-eeee-ffffffffffff")

        compat_id = guid_compat.hex.upper() + "1"
        wnd_id = guid_wnd.hex.upper() + "3"
        core_report_id = guid_core.hex.upper() + "2"

        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            # 1. Put GlassCompat.pdb inside GlassSymbols-x64.zip
            zip_path = root / "GlassSymbols-x64.zip"
            with zipfile.ZipFile(zip_path, "w") as zf:
                zf.writestr("GlassCompat.pdb", _build_synthetic_pdb(guid_compat, age=1))

            # 2. Put WndCompat.pdb inside a SymSrv layout store
            store_dir = root / "Symbols"
            wnd_pdb = store_dir / "WndCompat.pdb" / wnd_id / "WndCompat.pdb"
            wnd_pdb.parent.mkdir(parents=True)
            wnd_pdb.write_bytes(_build_synthetic_pdb(guid_wnd, age=3))

            # 3. Put GlassCore.pdb with WRONG Age (age=9 != age=2) in a separate dir
            wrong_dir = root / "wrong"
            wrong_dir.mkdir()
            (wrong_dir / "GlassCore.pdb").write_bytes(_build_synthetic_pdb(guid_core, age=9))

            report_text = "\n".join(
                [
                    "[SUMMARY]",
                    "Process: explorer.exe (PID=4242, x64)",
                    "FaultingModule: GlassCompat.dll+0x1034",
                    "",
                    "[FAULTING_THREAD_STACK]",
                    "#00 0x00007FF810001034  GlassCompat.dll+0x1034 [Glass]",
                    "#01 0x00007FF810001014  GlassCompat+0x1014",
                    "#02 0x00007FF820001208  WndCompat.dll+0x1208 [Glass]",
                    "#03 0x00007FF830001010  GlassCore.dll+0x1010 [Glass]",
                    "#04 0x00007FF899002000  ntdll.dll+0x2000",
                    "",
                    "[GLASS_MODULES]",
                    f"GlassCompat.dll | v=2.0.0.42 | base=0x00007FF810000000 | size=0x50000 | ts=0x67000001 | pdb=GlassCompat.pdb id={compat_id} | C:\\Program Files\\GlassPlatform\\x64\\GlassCompat.dll",
                    f"WndCompat.dll | v=2.0.0.42 | base=0x00007FF820000000 | size=0x40000 | ts=0x67000001 | pdb=WndCompat.pdb id={wnd_id} | C:\\Program Files\\GlassPlatform\\x64\\WndCompat.dll",
                    f"GlassCore.dll | v=2.0.0.42 | base=0x00007FF830000000 | size=0x60000 | ts=0x67000001 | pdb=GlassCore.pdb id={core_report_id} | C:\\Program Files\\GlassPlatform\\x64\\GlassCore.dll",
                    "",
                    "[LOADED_MODULES] (4)",
                    "ntdll.dll | v=10.0.26100.1 | base=0x00007FF899000000 | size=0x200000 | ts=0x66000001 | pdb=ntdll.pdb id=0123456789ABCDEF0123456789ABCDEF1 | C:\\Windows\\System32\\ntdll.dll",
                ]
            )
            report_path = root / "explorer_crash.report.txt"
            report_path.write_text(report_text, encoding="utf-8")

            # Run with --json --strict: GlassCore.dll is RSDS_MISMATCH -> exit code 3
            proc = subprocess.run(
                [
                    sys.executable,
                    str(RESOLVER_SCRIPT),
                    str(report_path),
                    "--symbols",
                    str(zip_path),
                    "--symbols",
                    str(wrong_dir),
                    "--symbol-store",
                    str(store_dir),
                    "--json",
                    "--strict",
                ],
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(proc.returncode, 3, msg=proc.stderr)
            payload = json.loads(proc.stdout)
            self.assertTrue(payload["MissingGlassPdb"])

            by_mod = {m["Module"]: m for m in payload["Matches"]}
            self.assertEqual(by_mod["GlassCompat.dll"]["Status"], "MATCHED")
            self.assertIn("GlassSymbols-x64.zip!GlassCompat.pdb", by_mod["GlassCompat.dll"]["PdbPath"])
            self.assertEqual(by_mod["GlassCompat.dll"]["Resolved"], 2)  # 0x1034 and stem-only 0x1014
            self.assertEqual(by_mod["WndCompat.dll"]["Status"], "MATCHED")
            self.assertEqual(by_mod["WndCompat.dll"]["Resolved"], 1)
            self.assertEqual(by_mod["GlassCore.dll"]["Status"], "RSDS_MISMATCH")
            self.assertIn(guid_core.hex.upper() + "9", by_mod["GlassCore.dll"]["PdbPath"])
            self.assertEqual(by_mod["ntdll.dll"]["Status"], "NOT_FOUND")

            # Now supply matching GlassCore.pdb -> --strict must exit 0 even with ntdll.dll NOT_FOUND
            good_core_dir = root / "good_core"
            good_core_dir.mkdir()
            (good_core_dir / "GlassCore.pdb").write_bytes(_build_synthetic_pdb(guid_core, age=2))
            out_path = root / "annotated.txt"
            proc_ok = subprocess.run(
                [
                    sys.executable,
                    str(RESOLVER_SCRIPT),
                    str(report_path),
                    "--symbols",
                    str(zip_path),
                    "--symbols",
                    str(good_core_dir),
                    "--symbol-store",
                    str(store_dir),
                    "--out",
                    str(out_path),
                    "--strict",
                ],
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(proc_ok.returncode, 0, msg=proc_ok.stderr)
            raw_out = out_path.read_bytes()
            self.assertFalse(raw_out.startswith(b"\xef\xbb\xbf"))  # UTF-8 without BOM
            text_out = raw_out.decode("utf-8")
            self.assertIn(
                "  ==>  GlassCompat.dll![inline] GlassCompat::GuardHelper::CaptureMini+0x4 "
                "[C:\\src\\GlassCompat\\Include\\GuardHelper.h:42] -> "
                "GlassCompat::CrashGuard::WriteDump+0x24 [C:\\src\\GlassCompat\\src\\CrashGuard.cpp:188]",
                text_out,
            )
            # Stem-only WinDbg frame `#01 ... GlassCompat+0x1014` was also annotated
            self.assertIn(
                "GlassCompat+0x1014  ==>  GlassCompat.dll!GlassCompat::CrashGuard::WriteDump+0x4",
                text_out,
            )
            self.assertIn("WndCompat.dll!GlassCore::CoreHooks::HandleEvent+0x8", text_out)

    def test_named_cdb_frames_use_own_pc_and_inline_parent_address(self) -> None:
        guid = uuid.UUID("12345678-1234-5678-90ab-cdef01234567")
        rsds = guid.hex.upper() + "1"
        base = 0x00007FFA02D30000
        lines = [
            "[SUMMARY]",
            f"Exception: 0xC0000005 (STATUS_ACCESS_VIOLATION) at 0x{base + 0x48C7:016X}",
            "[EXCEPTION_AND_REGISTERS]",
            f"ExceptionAddress: 0x{base + 0x48C7:016X}",
            "[FAULTING_THREAD_STACK]",
            "00000000`03a80f60 00007ffa`02d35028 GlassCompat!`anonymous namespace'::TryReadDumpFolderFromRegistryPath(+0x47",
            "(Inline Function) --------`-------- GlassCompat!?A0x821aaba5::TryReadRegistryDumpRoot(void)+0x13",
            "00000000`03a817d0 00007ffa`02d3579e GlassCompat!`anonymous namespace'::TryWriteProcessMiniDump(",
            "00000000`03a84420 00007ffa`c70d3e46 GlassCompat!`anonymous namespace'::GlassVectoredDumpHandler(+0x16e",
            "00000000`03a84460 00007ffa`c70d43a6 ntdll!RtlpCallVectoredHandlers+0xd6",
            "00000000`03a844f0 00007ffa`c71c5b7e ntdll!RtlDispatchException+0x206",
            "00000000`03a84740 00007ffa`02d5d1fe ntdll!KiUserExceptionDispatch+0x2e",
            "(Inline Function) --------`-------- GlassCompat!Shared::InjectProcessMap::?A0x8a2380ac::FindSlotByPid(void)+0x1a",
            "00000000`03a84ed0 00007ffa`02d34eab GlassCompat!Shared::InjectProcessMap::TryReadSlotForPid(",
            "00000000`03a85070 00007ffa`02d35123 GlassCompat!`anonymous namespace'::BuildCrashSnapshot(",
            "00000000`03a854d0 00007ffa`02d3579e GlassCompat!`anonymous namespace'::TryWriteProcessMiniDump(",
            "00000000`03a88120 00007ffa`c70d3e46 ntdll!RtlpCallVectoredHandlers+0xd6",
            "0a 00000000`03a88160 00007ffa`02d35028 GlassCompat!NotInThePreviousReturnModule+0x1",
            "[GLASS_RELATED_THREADS]",
            "00000000`03a88160 00007ffa`02d35028 GlassCompat!ShouldNotBeScanned+0x1",
            "[GLASS_MODULES]",
            f"GlassCompat.dll | v=2.0.0.42 | base=0x{base:016X} | size=0xF0000 | ts=0x67000001 | pdb=GlassCompat.pdb id={rsds} | C:\\GlassCompat.dll",
        ]
        modules, stems = rcr.parse_report_modules(lines)
        self.assertEqual(list(rcr._iter_line_rva_hits("GlassCompat!GlassCompat+0x1234", modules, stems)), [])
        hits = rcr._named_stack_rva_hits(lines, modules, stems)
        self.assertEqual({i: values[0][2] for i, values in hits.items()}, {
            5: 0x48C7, 6: 0x5028, 7: 0x5028, 8: 0x579E,
            12: 0x2D1FE, 13: 0x2D1FE, 14: 0x4EAB, 15: 0x5123,
        })
        self.assertNotIn(17, hits)  # The previous return belongs to ntdll, not GlassCompat.
        self.assertNotIn(19, hits)  # Other threads are not a faulting-thread unwind.

        # The physical frame's RetAddr is the next frame's PC, not its own; the
        # top frame is special and uses the exception address (including x86).
        x86 = [
            "[FAULTING_THREAD_STACK]",
            "00 0012ff28 77e66063 GlassCompat!Top+0x1",
            "01 0012ff30 77e66064 GlassCompat!Next+0x1",
            "[GLASS_MODULES]",
            f"GlassCompat.dll | v=1 | base=0x77E60000 | size=0x10000 | ts=0x1 | pdb=GlassCompat.pdb id={rsds} | C:\\GlassCompat.dll",
        ]
        modules, stems = rcr.parse_report_modules(x86)
        self.assertEqual({i: values[0][2] for i, values in rcr._named_stack_rva_hits(x86, modules, stems).items()},
                         {2: 0x6063})
        x86.insert(0, "ExceptionAddress: 0x77E66060")
        modules, stems = rcr.parse_report_modules(x86)
        self.assertEqual({i: values[0][2] for i, values in rcr._named_stack_rva_hits(x86, modules, stems).items()},
                         {2: 0x6060, 3: 0x6063})

    def test_named_cdb_frames_are_resolved_against_exact_pdb(self) -> None:
        guid = uuid.UUID("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")
        pdb_bytes = _build_synthetic_pdb(guid, age=1)
        base = 0x00007FF810000000
        rsds = guid.hex.upper() + "1"
        lines = [
            "[SUMMARY]",
            f"Exception: 0xC0000005 at 0x{base + 0x1034:016X}",
            "[FAULTING_THREAD_STACK]",
            "00000000`0012ff28 00007ff8`10001014 GlassCompat!GlassCompat::CrashGuard::WriteDump+0x24",
            "00000000`0012ff30 00007ff8`10001208 GlassCompat!GlassCompat::CrashGuard::WriteDump+0x4",
            "[GLASS_MODULES]",
            f"GlassCompat.dll | v=2.0.0.42 | base=0x{base:016X} | size=0x50000 | ts=0x67000001 | pdb=GlassCompat.pdb id={rsds} | C:\\GlassCompat.dll",
        ]
        with tempfile.TemporaryDirectory() as td:
            pdb_path = Path(td) / "GlassCompat.pdb"
            pdb_path.write_bytes(pdb_bytes)
            symbols = rcr.SymbolIndex()
            symbols.add_path(pdb_path)
            result = rcr.resolve_report(lines, symbols, "named.report.txt")
            self.assertFalse(result["MissingGlassPdb"])
            self.assertEqual(result["Matches"][0]["Status"], "MATCHED")
            self.assertEqual(result["Matches"][0]["TotalRva"], 2)
            self.assertEqual(result["Matches"][0]["Resolved"], 2)
            self.assertIn("GuardHelper.h:42", result["AnnotatedLines"][3])
            self.assertIn("CrashGuard.cpp:188", result["AnnotatedLines"][3])
            self.assertIn("CrashGuard.cpp:175", result["AnnotatedLines"][4])
            self.assertNotIn("GuardHelper.h:42", result["AnnotatedLines"][4])

    def test_undecorate_msvc_names(self) -> None:
        self.assertEqual(
            rcr.undecorate_msvc_name("?WriteDump@CrashGuard@GlassCompat@@YAXPEAU_EXCEPTION_POINTERS@@@Z"),
            "GlassCompat::CrashGuard::WriteDump",
        )
        self.assertEqual(
            rcr.undecorate_msvc_name("??0Guard@Glass@@QEAA@XZ"),
            "Glass::Guard::Guard",
        )
        self.assertEqual(
            rcr.undecorate_msvc_name("??1Guard@Glass@@QEAA@XZ"),
            "Glass::Guard::~Guard",
        )
        self.assertEqual(
            rcr.undecorate_msvc_name("??_7Hooks@Core@@6B@"),
            "Core::Hooks::`vftable'",
        )
        self.assertEqual(
            rcr.undecorate_msvc_name("__imp_?Foo@Bar@@YAXH@Z"),
            "__imp_Bar::Foo",
        )
        self.assertEqual(
            rcr.undecorate_msvc_name("_GlassSubclassProc@24"),
            "GlassSubclassProc",
        )
        # Already undecorated S_GPROC32 name stays unchanged
        self.assertEqual(
            rcr.undecorate_msvc_name("GlassCompat::CrashGuard::WriteDump"),
            "GlassCompat::CrashGuard::WriteDump",
        )

    def test_minidump_inspector_and_glass_user_stream(self) -> None:
        guid_obj = uuid.UUID("deadbeef-1234-5678-90ab-cdef01234567")
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            dmp_path = root / "explorer_test.dmp"
            dmp_path.write_bytes(_build_synthetic_minidump(guid_obj, age=1))

            zip_path = root / "GlassSymbols-x64.zip"
            with zipfile.ZipFile(zip_path, "w") as zf:
                zf.writestr("GlassCompat.pdb", _build_synthetic_pdb(guid_obj, age=1))

            out_path = root / "from_dump.txt"
            proc = subprocess.run(
                [
                    sys.executable,
                    str(RESOLVER_SCRIPT),
                    str(dmp_path),
                    "--symbols",
                    str(zip_path),
                    "--out",
                    str(out_path),
                    "--strict",
                ],
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(proc.returncode, 0, msg=proc.stderr)
            text = out_path.read_text(encoding="utf-8")
            self.assertIn("Process: explorer.exe (PID=4242, x64)", text)
            self.assertIn("AccessViolation: READ 0x0000000000000018", text)
            self.assertIn("CaptureSite: GlassCompat VEH", text)
            self.assertIn("FaultModuleProbe: GlassCompat.dll", text)
            self.assertIn("SubclassStats: windows=14 kindMask=0xF", text)
            self.assertIn("ExplorerCrashSeriesCount: 2", text)
            self.assertIn("v=2.0.0.42", text)
            self.assertIn("product=2.0.0.139", text)
            self.assertIn("GlassCompat::GuardHelper::CaptureMini+0x4", text)
            self.assertIn("GlassCompat::CrashGuard::WriteDump+0x4", text)
            self.assertIn("GlassCore::CoreHooks::HandleEvent+0x8", text)

    def test_raw_minidump_unknown_capture_is_not_wer(self) -> None:
        guid = uuid.UUID("deadbeef-1234-5678-90ab-cdef01234567")
        with tempfile.TemporaryDirectory() as td:
            for capture_site, expected in ((None, "no Glass snapshot"), (0, "Glass snapshot capture site is unknown")):
                path = Path(td) / f"capture-{capture_site}.dmp"
                path.write_bytes(_build_synthetic_minidump(guid, age=1, capture_site=capture_site))
                lines = rcr.inspect_minidump_to_report_lines(path)
                capture = next(line for line in lines if line.startswith("CaptureSite:"))
                self.assertIn(expected, capture)
                self.assertIn("WER/external not verified", capture)
                self.assertNotIn("WER / external", capture)

    def test_detect_report_arches(self) -> None:
        self.assertEqual(
            rcr.detect_report_arches(["Process: explorer.exe (PID=1, x64)"], []),
            ["x64"],
        )
        self.assertEqual(
            rcr.detect_report_arches(["Process: app.exe (PID=1, x86)"], []),
            ["x86"],
        )
        mod64 = rcr.ReportModule("GlassCompat.dll", "2.0.0.42", 0x00007FF810000000, 0x10000, 0, "GlassCompat.pdb", "AA1")
        self.assertEqual(rcr.detect_report_arches([], [mod64]), ["x64"])

    def test_bundle_version_selection_and_report_product(self) -> None:
        report = [
            "InstalledProducts: platform-x64=2.0.0.139, platform-x86=2.0.0.138",
            "GlassCompat.dll | v=2.0.0.1538 | base=0x00007FFA02D30000 | size=0xF0000 | ts=0x6B22514C | pdb=GlassCompat.pdb id=F29FB4C5FD8A4AB4AE585ED09C84224D1 | product=2.0.0.139 | C:\\Program Files\\GlassPlatform\\GlassCompat.dll",
        ]
        modules, _ = rcr.parse_report_modules(report)
        module = modules["glasscompat.dll"]
        self.assertEqual(module.version, "2.0.0.1538")
        self.assertEqual(module.product_version, "2.0.0.139")
        self.assertEqual(module.full_path, r"C:\Program Files\GlassPlatform\GlassCompat.dll")
        self.assertEqual(rcr.detect_report_bundle_versions(report, ["x64"]), ["2.0.0.139"])
        self.assertEqual(rcr.detect_report_bundle_versions(report, ["x86"]), ["2.0.0.138"])
        self.assertEqual(rcr.normalize_bundle_version("v2.0.0.0139"), "2.0.0.139")
        self.assertEqual(rcr.normalize_bundle_version("2.0.0.0"), "")
        self.assertEqual(rcr.bundle_release_tags("2.0.0.139"), ["v2.0.0.0139", "v2.0.0.139", "2.0.0.139"])

        asset = "https://github.com/musicstashall/GlassPlatform/releases/download/v2.0.0.0139/GlassSymbols-x64.zip"
        calls = []

        def fake_get(url, token=None, timeout=30):
            calls.append(url)
            if url.endswith("/tags/v2.0.0.0139"):
                return json.dumps({"tag_name": "v2.0.0.0139", "assets": [
                    {"name": "GlassSymbols-x64.zip", "browser_download_url": asset},
                ]}).encode()
            if url == asset:
                return b"zip fixture"
            raise AssertionError(f"unexpected URL: {url}")

        with tempfile.TemporaryDirectory() as td, \
             patch.object(rcr, "_get_gh_token", return_value=None), \
             patch.object(rcr, "_http_get_bytes", side_effect=fake_get):
            zips = rcr.fetch_github_release_symbols("auto", "musicstashall/GlassPlatform", ["x64"], [module], Path(td), ["2.0.0.140"])
            self.assertEqual([path.name for path in zips], ["GlassSymbols-x64.zip"])
            self.assertEqual(zips[0].read_bytes(), b"zip fixture")
        self.assertTrue(calls[0].endswith("/tags/v2.0.0.0139"))
        self.assertNotIn("latest", calls[0])

        # A file counter alone must not become a release tag; latest remains a fallback only without a known bundle.
        file_only = rcr.ReportModule("GlassCompat.dll", "2.0.0.1538", 0x1000, 0x1000, 0, "GlassCompat.pdb", "AA1")
        with tempfile.TemporaryDirectory() as td, \
             patch.object(rcr, "_get_gh_token", return_value=None), \
             patch.object(rcr, "_http_get_bytes", return_value=b'{"tag_name":"v2.0.0.0140","assets":[]}') as get:
            self.assertEqual(rcr.fetch_github_release_symbols("auto", "musicstashall/GlassPlatform", ["x64"], [file_only], Path(td)), [])
            self.assertTrue(get.call_args.args[0].endswith("/latest"))

    def test_vs2022_lf_structure19_nested_block32_and_multiblock_stream(self) -> None:
        # 1. Verify LF_STRUCTURE_19 (0x1609) with two numeric leaves (count + size)
        payload19 = (
            struct.pack("<IIIIHH", 0, 0, 0, 0, 5, 64)
            + b"GlassCompat::Vs2022Struct\x00"
        )
        rec19 = _cv_record(rcr.LF_STRUCTURE_19, payload19)
        tpi_hdr = struct.pack("<IIIII", 20040203, 56, 0x1000, 0x1001, len(rec19)).ljust(56, b"\x00")
        tpi_names = rcr.PdbFile._parse_tpi_type_names(tpi_hdr + rec19)
        self.assertEqual(tpi_names.get(0x1000), "GlassCompat::Vs2022Struct")

        # 2. Verify multi-block MSF stream (> 4096 bytes across 3 blocks)
        big_payload = bytes((i * 37) & 0xFF for i in range(4096 * 2 + 517))
        msf_bytes = _build_msf7([b"", _build_stream1_pdb_info(uuid.uuid4(), 1, {}), big_payload])
        msf = rcr.MsfFile(msf_bytes)
        self.assertEqual(msf.read_stream(2), big_payload)

        # 3. Verify nested S_BLOCK32 + S_END inside S_GPROC32 does not close proc early
        guid_obj = uuid.UUID("abcdef01-2345-6789-abcd-ef0123456789")
        names_stream, str_offs = _build_names_stream([r"C:\src\Nested.cpp"])
        tpi_stream = _build_tpi_stream([(0x1000, "NestedCls")])
        ipi_stream = _build_ipi_stream([(rcr.LF_MFUNC_ID, 0x1000, "InnerFn")])
        stream1 = _build_stream1_pdb_info(guid_obj, 1, {"/names": 5})

        chk = _align4_bytes(struct.pack("<IBB", str_offs[r"C:\src\Nested.cpp"], 0, 0))
        inl_lines = struct.pack("<IIII", 0, 0x1000, 0, 99)
        c13 = (
            _c13_subsection(rcr.DEBUG_S_FILECHKSMS, chk)
            + _c13_subsection(rcr.DEBUG_S_INLINEELINES, inl_lines)
        )

        # Build S_GPROC32 -> S_BLOCK32 -> S_END (for block!) -> S_INLINESITE -> S_INLINESITE_END -> S_END (for proc)
        block_rec = _cv_record(0x1103, struct.pack("<IIIIIH", 0, 0, 0x20, 0x10, 0, 1))
        end_rec = _cv_record(rcr.S_END, b"")
        inl_rec = _cv_record(rcr.S_INLINESITE, struct.pack("<III", 0, 0, 0x1000) + bytes([3, 0x10, 4, 0x10, 0]))
        inl_end_rec = _cv_record(rcr.S_INLINESITE_END, b"")

        # Compute exact p_end byte offset of the outer S_END from start of mod_syms
        dummy_proc = _cv_record(
            rcr.S_GPROC32,
            struct.pack("<IIIIIIIIHB", 0, 0, 0, 0x40, 0, 0x40, 0, 0x0010, 1, 0) + b"OuterWithBlock\x00",
        )
        outer_end_off = 4 + len(dummy_proc) + len(block_rec) + len(end_rec) + len(inl_rec) + len(inl_end_rec)
        real_proc = _cv_record(
            rcr.S_GPROC32,
            struct.pack("<IIIIIIIIHB", 0, outer_end_off, 0, 0x40, 0, 0x40, 0, 0x0010, 1, 0) + b"OuterWithBlock\x00",
        )
        mod_syms = struct.pack("<I", 4) + real_proc + block_rec + end_rec + inl_rec + inl_end_rec + end_rec
        mod0_stream = mod_syms + c13

        sec_hdr = _build_section_header(".text", 0x2000, 0x1000, 0x2000)
        mod0_info = _align4_bytes(
            struct.pack(
                "<IHHiiIHHIIHHIIIHHIII",
                0, 1, 0, 0x10, 0x40, 0x60000020, 0, 0, 0, 0, 0, 7, len(mod_syms), 0, len(c13), 1, 0, 0, 0, 0,
            )
            + b"Nested.obj\x00Nested.obj\x00"
        )
        opt_slots = [0xFFFF] * 11
        opt_slots[5] = 8
        opt_dbg = struct.pack("<11H", *opt_slots)
        dbi_hdr = struct.pack(
            "<iIIHHHHHHiiiiiIiiHHI",
            -1, 19990903, 1, 0xFFFF, 0, 0xFFFF, 0, 0xFFFF, 0, len(mod0_info), 0, 0, 0, 0, 0, len(opt_dbg), 0, 0, 0x8664, 0,
        )
        pdb_bytes = _build_msf7([b"", stream1, tpi_stream, dbi_hdr + mod0_info + opt_dbg, ipi_stream, names_stream, b"", mod0_stream, sec_hdr])
        pdb = rcr.PdbFile(pdb_bytes)
        frames = pdb.resolve_rva(0x1024)  # off 0x24 = proc(0x10) + rel(0x14), inside S_INLINESITE after S_BLOCK32's S_END!
        self.assertEqual(len(frames), 2)
        self.assertEqual(frames[0].function, "NestedCls::InnerFn")
        self.assertEqual(frames[1].function, "OuterWithBlock")

    def test_tracked_skills_and_agents_contract(self) -> None:
        cloud_skill = REPO_ROOT / "contributing" / "skills" / "glass-crashdump-cloud" / "SKILL.md"
        local_skill = REPO_ROOT / "contributing" / "skills" / "glass-crashdump-local" / "SKILL.md"
        ps_resolver = REPO_ROOT / "contributing" / "tools" / "Resolve-CrashReport.ps1"
        self.assertTrue(cloud_skill.is_file(), f"Missing {cloud_skill}")
        self.assertFalse(local_skill.exists(), f"Local skill must not be tracked in Git: {local_skill}")
        self.assertTrue(ps_resolver.is_file(), f"Missing {ps_resolver}")

        cloud_text = cloud_skill.read_text(encoding="utf-8")
        self.assertIn("name: glass-crashdump-cloud", cloud_text)
        self.assertIn("resolve_crash_report.py", cloud_text)
        self.assertIn("test_resolve_crash_report.py", cloud_text)
        self.assertIn("GlassSymbols-x64.zip", cloud_text)
        self.assertNotIn("glass-crashdump-local", cloud_text)

        agents_text = (REPO_ROOT / "AGENTS.md").read_text(encoding="utf-8")
        self.assertIn("contributing/skills/glass-crashdump-cloud/SKILL.md", agents_text)
        self.assertNotIn("glass-crashdump-local", agents_text)


if __name__ == "__main__":
    unittest.main()
