#!/usr/bin/env python3
"""
Pure Python 3 GlassPlatform offline crash-report PDB symbol resolver.

Cross-platform companion to contributing/tools/Resolve-CrashReport.ps1.
Requires only the Python 3 standard library (no Windows, no DbgHelp.dll,
no external packages).

Capabilities:
  1. Parses GlassPlatform `.report.txt` files ([GLASS_MODULES], [LOADED_MODULES],
     [STACK_AND_HOOK_MODULES], [FAULTING_THREAD_STACK], [RAW_STACK_CALL_CANDIDATES],
     [GLASS_RELATED_THREADS], [EXCEPTION], etc.).
  2. Parses Microsoft MSF 7.00 PDB containers directly from local `.pdb` files,
     directories, SymSrv stores (`<Store>/<Name>.pdb/<RsdsId>/<Name>.pdb`),
     `.zip` archives (`GlassSymbols-x64.zip` / `GlassSymbols-x86.zip`), or
     optional GitHub Release symbol archives (`--github-release`).
  3. Verifies exact RSDS GUID + Age identity (Stream 1) before resolving any RVA —
     never guesses with a mismatched PDB.
  4. Resolves RVAs via DBI Section Headers (plus OMAP-to-src when present),
     module procedure symbols (`S_GPROC32*` / `S_LPROC32*`), C13 line tables
     (`DEBUG_S_LINES` / `DEBUG_S_FILECHKSMS` / `/names`), inline sites
     (`S_INLINESITE` + `DEBUG_S_INLINEELINES` + IPI/TPI), and `S_PUB32` fallback
     with lightweight MSVC C++ name undecoration.
  5. Can also inspect a raw Windows minidump (`MDMP`, `--dump` or auto-detected)
     including the custom GlassCompat `GlassCrashSnapshotV1` stream (`0x474C0001`),
     extract faulting IP + raw stack return-address candidates, and resolve them
     against RSDS-matched PDBs.

Output and exit-code contract mirrors `contributing/tools/Resolve-CrashReport.ps1`:
  - `--json` emits `{ReportPath, Matches, ResolvedLookup, MissingGlassPdb}`.
  - `--strict` exits with code 3 when any referenced Glass module lacks an exact
    RSDS-matched PDB.
"""

from __future__ import annotations

import argparse
import bisect
import dataclasses
import datetime
import json
import os
import re
import struct
import subprocess
import sys
import tempfile
import urllib.error
import urllib.request
import uuid
import zipfile
from pathlib import Path
from typing import Dict, Iterable, List, Optional, Sequence, Tuple


# ---------------------------------------------------------------------------
# Constants & base RVA regexes (kept in parity with Resolve-CrashReport.ps1)
# ---------------------------------------------------------------------------

MSF7_MAGIC = b"Microsoft C/C++ MSF 7.00\r\n\x1aDS\x00\x00\x00"
DEFAULT_GITHUB_REPO = "musicstashall/GlassPlatform"

GLASS_MODULE_RE = re.compile(
    r"^(?:(?:GlassCompat|GlassCore|WndCompat|ExplorerCompat|TaskbarCompat|UICompat|"
    r"GlassSettings\.Native|GlassShellExt|OpenGlass)\.dll|(?:GlassHost|GlassSettings|GlassSetup|GlassShellHost)\.exe)$",
    re.IGNORECASE,
)

MODULE_LINE_RE = re.compile(
    r"^(?:\[[^\]]+\]\s+)?"
    r"(?P<name>[^|\s]+)\s+\|\s+"
    r"v=(?P<ver>[^|]+?)\s+\|\s+"
    r"base=0x(?P<base>[0-9A-Fa-f]+)\s+\|\s+"
    r"size=0x(?P<size>[0-9A-Fa-f]+)\s+\|\s+"
    r"ts=0x(?P<ts>[0-9A-Fa-f]+)\s+\|\s+"
    r"pdb=(?P<pdb>\S+)"
    r"(?:\s+id=(?P<id>[0-9A-Fa-f]+))?"
    r"(?:\s+\|\s+product=(?P<product>[^|\s]+))?"
)

# Primary pattern matching Resolve-CrashReport.ps1 (`Foo.dll+0x1234`).
RVA_WITH_EXT_RE = re.compile(
    r"(?P<mod>[A-Za-z0-9_.\-]+\.(?:dll|exe))\+0x(?P<rva>[0-9A-Fa-f]+)",
    re.IGNORECASE,
)

# Secondary pattern for WinDbg/cdb unresolved frames (`GlassCompat+0x1234`),
# only accepted when the stem matches a module present in the report's table.
RVA_ANY_TOKEN_RE = re.compile(
    r"(?<![A-Za-z0-9_.\-!])(?P<mod>[A-Za-z][A-Za-z0-9_.\-]*)\+0x(?P<rva>[0-9A-Fa-f]+)"
)

# cdb kP reports Child-SP / RetAddr / Call Site. RetAddr belongs to the caller
# (the next physical frame); inline rows are associated with the same address.
CDB_PHYSICAL_FRAME_RE = re.compile(
    r"^[ \t]*(?:(?:#[ \t]*[0-9A-Fa-f]{1,4}|[0-9A-Fa-f]{2,4})[ \t]+)?"
    r"(?P<child>(?:0x)?[0-9A-Fa-f`']{8,})[ \t]+"
    r"(?P<ret>(?:0x)?[0-9A-Fa-f`']{8,})[ \t]+(?P<site>\S.*)$",
    re.IGNORECASE,
)
CDB_NAMED_SYMBOL_RE = re.compile(
    r"(?:^|[ \t:])(?P<module>[A-Za-z_][A-Za-z0-9_.-]*)!(?P<symbol>[^ \t\r\n:]+)"
)
REPORT_EXCEPTION_ADDRESS_RE = re.compile(
    r"^\s*(?:ExceptionAddress:\s*|Exception:.*?\bat\s+)(?P<addr>(?:0x)?[0-9A-Fa-f`']{8,})",
    re.IGNORECASE,
)
REPORT_SECTION_RE = re.compile(r"^\s*\[([^\]]+)\]")

# CodeView symbol record kinds
S_PUB32_ST = 0x1009
S_LPROC32_ST = 0x100A
S_GPROC32_ST = 0x100B
S_PUB32 = 0x110E
S_LPROC32 = 0x110F
S_GPROC32 = 0x1110
S_LPROC32_ID = 0x1146
S_GPROC32_ID = 0x1147
S_INLINESITE = 0x114D
S_INLINESITE_END = 0x114E
S_INLINESITE2 = 0x115D
S_END = 0x0006

# C13 debug subsection kinds
DEBUG_S_IGNORE = 0x80000000
DEBUG_S_LINES = 0x000000F2
DEBUG_S_STRINGTABLE = 0x000000F3
DEBUG_S_FILECHKSMS = 0x000000F4
DEBUG_S_INLINEELINES = 0x000000F6

# TPI / IPI leaf kinds
LF_CLASS = 0x1504
LF_STRUCTURE = 0x1505
LF_CLASS_19 = 0x1608
LF_STRUCTURE_19 = 0x1609
LF_FUNC_ID = 0x1601
LF_MFUNC_ID = 0x1602
LF_STRING_ID = 0x1605

# Minidump stream types
MDMP_MAGIC = b"MDMP"
MDMP_STREAM_THREAD_LIST = 3
MDMP_STREAM_MODULE_LIST = 4
MDMP_STREAM_MEMORY_LIST = 5
MDMP_STREAM_EXCEPTION = 6
MDMP_STREAM_SYSTEM_INFO = 7
MDMP_STREAM_MEMORY64_LIST = 9
MDMP_STREAM_UNLOADED_MODULES = 14
MDMP_STREAM_MISC_INFO = 15
GLASS_CRASH_USER_STREAM = 0x474C0001
GLASS_CRASH_MAGIC = 0x31434C47  # 'GLC1'


# ---------------------------------------------------------------------------
# Data Models
# ---------------------------------------------------------------------------

@dataclasses.dataclass(frozen=True)
class PdbIdentity:
    display_path: str
    pdb_name: str
    guid: str
    age: int
    rsds_id: str
    file_path: Optional[Path] = None
    zip_path: Optional[Path] = None
    zip_member: Optional[str] = None

    def read_bytes(self) -> bytes:
        if self.zip_path is not None and self.zip_member is not None:
            with zipfile.ZipFile(self.zip_path, "r") as zf:
                return zf.read(self.zip_member)
        assert self.file_path is not None
        return self.file_path.read_bytes()


@dataclasses.dataclass(frozen=True)
class ReportModule:
    base_name: str
    version: str
    base_address: int
    size_of_image: int
    timestamp: int
    pdb_name: str
    rsds_id: str
    full_path: str = ""
    product_version: str = ""


@dataclasses.dataclass(frozen=True)
class ResolvedFrame:
    function: str
    displacement: int
    source_file: str = ""
    source_line: int = 0
    is_inline: bool = False

    def format_annotation(self) -> str:
        inline_tag = "[inline] " if self.is_inline else ""
        src_tag = f" [{self.source_file}:{self.source_line}]" if self.source_file else ""
        return f"{inline_tag}{self.function}+0x{self.displacement:X}{src_tag}"


@dataclasses.dataclass(frozen=True)
class SectionHeader:
    index_1based: int
    name: str
    virtual_size: int
    virtual_address: int
    size_of_raw_data: int

    @property
    def span(self) -> int:
        return max(self.virtual_size, self.size_of_raw_data)


@dataclasses.dataclass(frozen=True)
class ModuleInfoRecord:
    module_index: int
    sc_section: int
    sc_offset: int
    sc_size: int
    sym_stream: int
    sym_byte_size: int
    c11_byte_size: int
    c13_byte_size: int
    module_name: str
    obj_file_name: str


@dataclasses.dataclass(frozen=True)
class SectionContribution:
    section: int
    offset: int
    size: int
    module_index: int


@dataclasses.dataclass(frozen=True)
class ProcSymbol:
    section: int
    offset: int
    code_size: int
    name: str
    inline_sites: Tuple["InlineSite", ...] = ()


@dataclasses.dataclass(frozen=True)
class InlineSite:
    inlinee_id: int
    parent_proc_offset: int
    depth: int
    ranges: Tuple[Tuple[int, int, str, int], ...]  # (start_off, end_off, file_path, line)


@dataclasses.dataclass(frozen=True)
class LineEntry:
    offset: int
    line: int
    file_path: str


@dataclasses.dataclass(frozen=True)
class LineBlock:
    section: int
    start_offset: int
    end_offset: int
    entries: Tuple[LineEntry, ...]


# ---------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------

def _read_cstr(buf: bytes, offset: int, limit: Optional[int] = None) -> Tuple[str, int]:
    end_limit = len(buf) if limit is None else min(len(buf), limit)
    if offset >= end_limit:
        return "", end_limit
    nul = buf.find(b"\x00", offset, end_limit)
    if nul == -1:
        raw = buf[offset:end_limit]
        return raw.decode("utf-8", errors="replace"), end_limit
    raw = buf[offset:nul]
    return raw.decode("utf-8", errors="replace"), nul + 1


def _read_len_prefixed_str(buf: bytes, offset: int, limit: Optional[int] = None) -> str:
    end_limit = len(buf) if limit is None else min(len(buf), limit)
    if offset >= end_limit:
        return ""
    length = buf[offset]
    raw = buf[offset + 1 : min(offset + 1 + length, end_limit)]
    return raw.decode("utf-8", errors="replace")


def _align4(value: int) -> int:
    return (value + 3) & ~3


def _format_rsds_id(guid_bytes: bytes, age: int) -> Tuple[str, str]:
    guid_obj = uuid.UUID(bytes_le=guid_bytes)
    guid_hex = guid_obj.hex.upper()
    return str(guid_obj), f"{guid_hex}{age:X}"


def undecorate_msvc_name(name: str) -> str:
    """
    Lightweight, deterministic MSVC C++/C symbol undecorator for S_PUB32 fallback.
    Already-readable names (such as S_GPROC32 names) are returned unchanged.
    """
    if not name:
        return name

    prefix = ""
    working = name
    if working.startswith("__imp_"):
        prefix = "__imp_"
        working = working[6:]

    if not working.startswith("?"):
        # Trim simple x86 __stdcall / __fastcall decoration (`_Foo@12` -> `Foo`)
        m = re.fullmatch(r"[_@]([A-Za-z_][A-Za-z0-9_$.]*)@\d+", working)
        if m:
            return prefix + m.group(1)
        return name

    # Special MSVC prefixes (`??0` ctor, `??1` dtor, `??_G` scalar deleting dtor, etc.)
    special_kind = ""
    pos = 1
    if working.startswith("??"):
        if working.startswith("??_"):
            code = working[3:4]
            pos = 4
            special_map = {
                "7": "`vftable'",
                "8": "`vbtable'",
                "G": "`scalar deleting destructor'",
                "E": "`vector deleting destructor'",
                "R": "`RTTI'",
            }
            special_kind = special_map.get(code, f"`special_{code}'")
        else:
            code = working[2:3]
            pos = 3
            op_map = {
                "0": "<ctor>",
                "1": "<dtor>",
                "2": "operator new",
                "3": "operator delete",
                "4": "operator=",
                "R": "operator()",
                "A": "operator[]",
                "C": "operator->",
                "B": "operator cast",
                "8": "operator==",
                "9": "operator!=",
            }
            special_kind = op_map.get(code, f"operator_{code}")

    # Collect `@`-delimited qualified name components up to `@@`
    parts: List[str] = []
    n = len(working)
    while pos < n:
        if working[pos] == "@":
            pos += 1
            break
        # Template instantiation fragment `?$Name@...`
        if working[pos : pos + 2] == "?$":
            pos += 2
            end = working.find("@", pos)
            if end == -1:
                parts.append(working[pos:] + "<...>")
                pos = n
                break
            tname = working[pos:end]
            # Skip template argument encoding up to closing `@@`
            close = working.find("@@", end + 1)
            if close == -1:
                parts.append(tname + "<...>")
                pos = n
                break
            parts.append(tname + "<...>")
            pos = close + 2
            continue
        # Anonymous namespace `?A0x...`
        if working[pos : pos + 2] == "?A":
            end = working.find("@", pos)
            parts.append("`anonymous namespace'")
            pos = n if end == -1 else end + 1
            continue
        end = working.find("@", pos)
        if end == -1:
            parts.append(working[pos:])
            pos = n
            break
        parts.append(working[pos:end])
        pos = end + 1

    if not parts and not special_kind:
        return name

    # Reverse scope order (`Method@Class@Ns` -> `Ns::Class::Method`)
    if special_kind == "<ctor>" and parts:
        cls = parts[0]
        qualified = "::".join(reversed(parts)) + "::" + cls
    elif special_kind == "<dtor>" and parts:
        cls = parts[0]
        qualified = "::".join(reversed(parts)) + "::~" + cls
    elif special_kind:
        if parts:
            qualified = "::".join(reversed(parts)) + "::" + special_kind
        else:
            qualified = special_kind
    else:
        qualified = "::".join(reversed(parts))

    return prefix + qualified


# ---------------------------------------------------------------------------
# MSF 7.00 Container Reader
# ---------------------------------------------------------------------------

class MsfFile:
    """Low-level Microsoft MSF 7.00 multi-stream file reader."""

    def __init__(self, data: bytes) -> None:
        if len(data) < 56 or data[:32] != MSF7_MAGIC:
            raise ValueError("Not a valid MSF 7.00 PDB file")
        (
            self.block_size,
            self.free_block_map_block,
            self.num_blocks,
            self.num_directory_bytes,
            _unknown,
            self.block_map_addr,
        ) = struct.unpack_from("<IIIIII", data, 32)

        if (
            self.block_size < 512
            or self.block_size > 65536
            or (self.block_size & (self.block_size - 1)) != 0
            or self.num_blocks == 0
            or self.num_blocks * self.block_size > len(data)
            or self.num_directory_bytes > 64 * 1024 * 1024
        ):
            raise ValueError("Invalid MSF 7.00 superblock")

        self._data = data
        dir_block_count = (self.num_directory_bytes + self.block_size - 1) // self.block_size
        if self.block_map_addr >= self.num_blocks or dir_block_count * 4 > self.block_size:
            raise ValueError("Invalid MSF 7.00 directory block map")

        map_off = self.block_map_addr * self.block_size
        dir_blocks = struct.unpack_from(f"<{dir_block_count}I", data, map_off)
        dir_data = self._read_blocks(dir_blocks, self.num_directory_bytes)
        if len(dir_data) < 4:
            raise ValueError("Truncated MSF stream directory")

        (num_streams,) = struct.unpack_from("<I", dir_data, 0)
        if num_streams > 200000 or 4 + num_streams * 4 > len(dir_data):
            raise ValueError("Invalid MSF stream count")

        self.stream_sizes: List[int] = list(struct.unpack_from(f"<{num_streams}I", dir_data, 4))
        self.stream_blocks: List[Tuple[int, ...]] = []
        pos = 4 + num_streams * 4
        for size in self.stream_sizes:
            if size == 0xFFFFFFFF or size == 0:
                self.stream_blocks.append(())
                continue
            nblocks = (size + self.block_size - 1) // self.block_size
            if pos + nblocks * 4 > len(dir_data):
                raise ValueError("Truncated MSF stream block list")
            blocks = struct.unpack_from(f"<{nblocks}I", dir_data, pos)
            self.stream_blocks.append(blocks)
            pos += nblocks * 4

    def _read_blocks(self, blocks: Sequence[int], total_bytes: int) -> bytes:
        chunks: List[bytes] = []
        remaining = total_bytes
        bs = self.block_size
        for blk in blocks:
            if blk >= self.num_blocks:
                raise ValueError(f"MSF block index {blk} out of range ({self.num_blocks})")
            take = min(bs, remaining)
            if take <= 0:
                break
            start = blk * bs
            chunks.append(self._data[start : start + take])
            remaining -= take
        return b"".join(chunks)

    def stream_count(self) -> int:
        return len(self.stream_sizes)

    def read_stream(self, index: int) -> Optional[bytes]:
        if index < 0 or index >= len(self.stream_sizes):
            return None
        size = self.stream_sizes[index]
        if size == 0xFFFFFFFF or size == 0:
            return None
        return self._read_blocks(self.stream_blocks[index], size)


def try_read_pdb_identity_bytes(
    data: bytes,
    display_path: str,
    pdb_name: str,
    *,
    file_path: Optional[Path] = None,
    zip_path: Optional[Path] = None,
    zip_member: Optional[str] = None,
) -> Optional[PdbIdentity]:
    """Fast MSF 7.00 Stream 1 reader returning RSDS GUID + Age."""
    try:
        msf = MsfFile(data)
        s1 = msf.read_stream(1)
        if s1 is None or len(s1) < 28:
            return None
        _version, _signature, age = struct.unpack_from("<III", s1, 0)
        guid_bytes = s1[12:28]
        guid_str, rsds_id = _format_rsds_id(guid_bytes, age)
        return PdbIdentity(
            display_path=display_path,
            pdb_name=pdb_name,
            guid=guid_str,
            age=age,
            rsds_id=rsds_id,
            file_path=file_path,
            zip_path=zip_path,
            zip_member=zip_member,
        )
    except Exception:
        return None


def try_read_pdb_identity_file(path: Path) -> Optional[PdbIdentity]:
    try:
        # Read only enough? MSF superblock + directory + stream 1 can live anywhere
        # in the file, so read bytes (PDBs for Glass modules are typically 1-20 MB).
        data = path.read_bytes()
    except OSError:
        return None
    return try_read_pdb_identity_bytes(
        data,
        display_path=str(path),
        pdb_name=path.name,
        file_path=path,
    )


# ---------------------------------------------------------------------------
# Full MSF 7.00 PDB Symbol & Line Resolver
# ---------------------------------------------------------------------------

class PdbFile:
    """
    Pure Python 3 reader for MSVC MSF 7.00 PDB files.
    Parses Stream 1 (Info + Named Stream Map -> `/names`), Stream 3 (DBI,
    Section Headers, OMAP, Module Infos, Section Contributions), Publics
    (`S_PUB32`), per-module `S_GPROC32*`/`S_LPROC32*` + `S_INLINESITE`, C13
    line tables (`DEBUG_S_LINES` / `DEBUG_S_FILECHKSMS` / `DEBUG_S_INLINEELINES`),
    and optional IPI/TPI names for inlinees.
    """

    def __init__(self, data: bytes, display_path: str = "<memory>") -> None:
        self.display_path = display_path
        self.msf = MsfFile(data)

        # Stream 1: PDB Info + Named Stream Map
        s1 = self.msf.read_stream(1)
        if s1 is None or len(s1) < 28:
            raise ValueError("Missing PDB Info stream (Stream 1)")
        self.version, self.signature, self.age = struct.unpack_from("<III", s1, 0)
        self.guid, self.rsds_id = _format_rsds_id(s1[12:28], self.age)
        self.named_streams: Dict[str, int] = self._parse_named_stream_map(s1)
        self.string_table: bytes = self._load_string_table()

        # Stream 3: DBI Stream
        self.sym_record_stream_index: int = 0xFFFF
        self.sections: List[SectionHeader] = []
        self.sections_orig: List[SectionHeader] = []
        self.omap_to_src: List[Tuple[int, int]] = []
        self.omap_to_src_keys: List[int] = []
        self.modules: List[ModuleInfoRecord] = []
        self.section_contribs_by_sec: Dict[int, List[SectionContribution]] = {}
        self.section_contrib_keys_by_sec: Dict[int, List[int]] = {}

        # Parsed symbol caches
        self._publics_loaded = False
        self._publics_by_sec: Dict[int, List[Tuple[int, str]]] = {}
        self._public_keys_by_sec: Dict[int, List[int]] = {}
        self._global_procs_by_sec: Dict[int, List[ProcSymbol]] = {}

        self._parsed_modules: Dict[int, Tuple[List[ProcSymbol], List[LineBlock]]] = {}
        self._ipi_loaded = False
        self._ipi_names: Dict[int, str] = {}
        self._tpi_names: Dict[int, str] = {}

        self._load_dbi()

    # -- Stream 1 Named Stream Map & `/names` string table --

    def _parse_named_stream_map(self, s1: bytes) -> Dict[str, int]:
        result: Dict[str, int] = {}
        if len(s1) < 32:
            return result
        try:
            (cb_names,) = struct.unpack_from("<I", s1, 28)
            pos = 32
            if pos + cb_names > len(s1):
                return result
            names_buf = s1[pos : pos + cb_names]
            pos += cb_names
            if pos + 12 > len(s1):
                return result
            _size, capacity = struct.unpack_from("<II", s1, pos)
            pos += 8

            # Present bitvector
            (present_words_count,) = struct.unpack_from("<I", s1, pos)
            pos += 4
            if pos + present_words_count * 4 > len(s1):
                return result
            present_words = struct.unpack_from(f"<{present_words_count}I", s1, pos)
            pos += present_words_count * 4

            # Deleted bitvector
            if pos + 4 > len(s1):
                return result
            (deleted_words_count,) = struct.unpack_from("<I", s1, pos)
            pos += 4
            pos += deleted_words_count * 4
            if pos > len(s1):
                return result

            for bucket in range(capacity):
                word_idx = bucket // 32
                bit_idx = bucket % 32
                if word_idx < len(present_words) and ((present_words[word_idx] >> bit_idx) & 1):
                    if pos + 8 > len(s1):
                        break
                    name_off, stream_idx = struct.unpack_from("<II", s1, pos)
                    pos += 8
                    name_str, _ = _read_cstr(names_buf, name_off)
                    if name_str:
                        result[name_str.lower()] = stream_idx
        except Exception:
            return result
        return result

    def _load_string_table(self) -> bytes:
        idx = self.named_streams.get("/names")
        if idx is None:
            return b""
        raw = self.msf.read_stream(idx)
        if raw is None or len(raw) < 12:
            return b""
        sig, _ver, byte_size = struct.unpack_from("<III", raw, 0)
        if sig != 0xEFFEEFFE:
            return b""
        return raw[12 : min(12 + byte_size, len(raw))]

    def _get_string(self, offset: int, local_table: bytes = b"") -> str:
        table = self.string_table if self.string_table else local_table
        if not table or offset < 0 or offset >= len(table):
            if local_table and 0 <= offset < len(local_table):
                s, _ = _read_cstr(local_table, offset)
                return s
            return ""
        s, _ = _read_cstr(table, offset)
        return s

    # -- Stream 3 DBI --

    def _load_dbi(self) -> None:
        dbi = self.msf.read_stream(3)
        if dbi is None or len(dbi) < 64:
            return

        (
            _ver_sig,
            _ver_hdr,
            _dbi_age,
            _global_stream,
            _build_num,
            _public_stream,
            _pdb_dll_ver,
            sym_rec_stream,
            _pdb_dll_rbld,
            mod_info_size,
            sec_contrib_size,
            sec_map_size,
            src_info_size,
            type_srv_map_size,
            _mfc_type_srv_idx,
            opt_dbg_hdr_size,
            ec_substream_size,
            _flags,
            _machine,
            _padding,
        ) = struct.unpack_from("<iIIHHHHHHiiiiiIiiHHI", dbi, 0)

        self.sym_record_stream_index = sym_rec_stream

        # Substreams appear in exact order:
        # 0: ModInfo, 1: SectionContrib, 2: SectionMap, 3: FileInfo,
        # 4: TypeServerMap, 5: EC, 6: OptionalDbgHeader (note EC precedes OptDbgHdr!)
        pos = 64
        mod_end = min(len(dbi), pos + max(0, mod_info_size))
        self._parse_mod_info(dbi[pos:mod_end])
        pos = mod_end

        sc_end = min(len(dbi), pos + max(0, sec_contrib_size))
        self._parse_section_contribs(dbi[pos:sc_end])
        pos = sc_end

        pos = min(len(dbi), pos + max(0, sec_map_size))
        pos = min(len(dbi), pos + max(0, src_info_size))
        pos = min(len(dbi), pos + max(0, type_srv_map_size))
        pos = min(len(dbi), pos + max(0, ec_substream_size))

        opt_end = min(len(dbi), pos + max(0, opt_dbg_hdr_size))
        self._parse_optional_dbg_header(dbi[pos:opt_end])

    def _parse_mod_info(self, buf: bytes) -> None:
        pos = 0
        idx = 0
        n = len(buf)
        while pos + 64 <= n:
            (
                _unused1,
                sc_sec,
                _sc_pad1,
                sc_off,
                sc_size,
                _sc_chars,
                _sc_mod_idx,
                _sc_pad2,
                _sc_data_crc,
                _sc_reloc_crc,
                _flags,
                sym_stream,
                sym_bytes,
                c11_bytes,
                c13_bytes,
                _src_file_count,
                _pad,
                _unused2,
                _src_name_idx,
                _pdb_path_idx,
            ) = struct.unpack_from("<IHHiiIHHIIHHIIIHHIII", buf, pos)
            pos += 64
            mod_name, pos = _read_cstr(buf, pos, n)
            obj_name, pos = _read_cstr(buf, pos, n)
            pos = _align4(pos)
            self.modules.append(
                ModuleInfoRecord(
                    module_index=idx,
                    sc_section=sc_sec,
                    sc_offset=sc_off,
                    sc_size=sc_size,
                    sym_stream=sym_stream,
                    sym_byte_size=sym_bytes,
                    c11_byte_size=c11_bytes,
                    c13_byte_size=c13_bytes,
                    module_name=mod_name,
                    obj_file_name=obj_name,
                )
            )
            idx += 1

    def _parse_section_contribs(self, buf: bytes) -> None:
        if len(buf) < 4:
            return
        (ver,) = struct.unpack_from("<I", buf, 0)
        if ver == 0xF12FBA2D:  # Ver60
            stride = 28
        elif ver == 0xF13151E4:  # Ver2
            stride = 32
        else:
            return

        pos = 4
        n = len(buf)
        while pos + stride <= n:
            sec, _pad1, off, size, _chars, mod_idx = struct.unpack_from("<HHiiIH", buf, pos)
            pos += stride
            if sec == 0 or size <= 0 or off < 0:
                continue
            self.section_contribs_by_sec.setdefault(sec, []).append(
                SectionContribution(section=sec, offset=off, size=size, module_index=mod_idx)
            )

        for sec, contribs in self.section_contribs_by_sec.items():
            contribs.sort(key=lambda c: c.offset)
            self.section_contrib_keys_by_sec[sec] = [c.offset for c in contribs]

    def _parse_optional_dbg_header(self, buf: bytes) -> None:
        count = len(buf) // 2
        if count == 0:
            return
        indices = struct.unpack_from(f"<{count}H", buf, 0)

        def _get(slot: int) -> Optional[bytes]:
            if slot >= len(indices):
                return None
            si = indices[slot]
            if si == 0xFFFF:
                return None
            return self.msf.read_stream(si)

        sec_raw = _get(5)
        if sec_raw:
            self.sections = self._parse_section_headers(sec_raw)

        sec_orig_raw = _get(10)
        if sec_orig_raw:
            self.sections_orig = self._parse_section_headers(sec_orig_raw)

        omap_raw = _get(3)
        if omap_raw and len(omap_raw) >= 8:
            entries: List[Tuple[int, int]] = []
            for pos in range(0, len(omap_raw) - 7, 8):
                rva, rva_to = struct.unpack_from("<II", omap_raw, pos)
                entries.append((rva, rva_to))
            entries.sort(key=lambda x: x[0])
            self.omap_to_src = entries
            self.omap_to_src_keys = [e[0] for e in entries]

    @staticmethod
    def _parse_section_headers(raw: bytes) -> List[SectionHeader]:
        headers: List[SectionHeader] = []
        count = len(raw) // 40
        for i in range(count):
            off = i * 40
            name = raw[off : off + 8].split(b"\x00", 1)[0].decode("ascii", errors="replace")
            virt_size, virt_addr, raw_size = struct.unpack_from("<III", raw, off + 8)
            headers.append(
                SectionHeader(
                    index_1based=i + 1,
                    name=name,
                    virtual_size=virt_size,
                    virtual_address=virt_addr,
                    size_of_raw_data=raw_size,
                )
            )
        return headers

    # -- RVA <-> (Section, Offset) --

    def rva_to_section_offset(self, rva: int) -> Optional[Tuple[int, int]]:
        target_rva = rva
        active_sections = self.sections

        if self.omap_to_src and self.sections_orig:
            idx = bisect.bisect_right(self.omap_to_src_keys, rva) - 1
            if idx < 0:
                return None
            omap_rva, omap_to = self.omap_to_src[idx]
            if omap_to == 0:
                return None
            target_rva = omap_to + (rva - omap_rva)
            active_sections = self.sections_orig

        for sec in active_sections:
            span = sec.span
            if span > 0 and sec.virtual_address <= target_rva < sec.virtual_address + span:
                return sec.index_1based, target_rva - sec.virtual_address

        # Fallback: pick nearest preceding section if virtual_size was 0/unpadded
        best: Optional[SectionHeader] = None
        for sec in active_sections:
            if sec.virtual_address <= target_rva:
                if best is None or sec.virtual_address > best.virtual_address:
                    best = sec
        if best is not None:
            return best.index_1based, target_rva - best.virtual_address
        return None

    # -- Global / Public Symbols (`sym_record_stream`) --

    def _ensure_publics_loaded(self) -> None:
        if self._publics_loaded:
            return
        self._publics_loaded = True
        if self.sym_record_stream_index == 0xFFFF:
            return
        raw = self.msf.read_stream(self.sym_record_stream_index)
        if not raw:
            return

        pos = 0
        n = len(raw)
        while pos + 4 <= n:
            rec_len, rec_kind = struct.unpack_from("<HH", raw, pos)
            rec_end = pos + 2 + rec_len
            if rec_len < 2 or rec_end > n:
                break
            payload_start = pos + 4

            if rec_kind in (S_PUB32, S_PUB32_ST) and payload_start + 10 <= rec_end:
                _flags, offset, seg = struct.unpack_from("<IIH", raw, payload_start)
                if rec_kind == S_PUB32:
                    name, _ = _read_cstr(raw, payload_start + 10, rec_end)
                else:
                    name = _read_len_prefixed_str(raw, payload_start + 10, rec_end)
                if seg > 0 and name:
                    self._publics_by_sec.setdefault(seg, []).append((offset, name))
            elif rec_kind in (S_GPROC32, S_LPROC32, S_GPROC32_ID, S_LPROC32_ID, S_GPROC32_ST, S_LPROC32_ST):
                if payload_start + 35 <= rec_end:
                    code_size = struct.unpack_from("<I", raw, payload_start + 12)[0]
                    offset, seg = struct.unpack_from("<IH", raw, payload_start + 28)
                    if rec_kind in (S_GPROC32_ST, S_LPROC32_ST):
                        name = _read_len_prefixed_str(raw, payload_start + 35, rec_end)
                    else:
                        name, _ = _read_cstr(raw, payload_start + 35, rec_end)
                    if seg > 0 and name:
                        self._global_procs_by_sec.setdefault(seg, []).append(
                            ProcSymbol(section=seg, offset=offset, code_size=code_size, name=name)
                        )

            pos = rec_end

        for seg, items in self._publics_by_sec.items():
            items.sort(key=lambda x: x[0])
            self._public_keys_by_sec[seg] = [x[0] for x in items]

    # -- IPI / TPI (Stream 4 / Stream 2) for Inlinee Function Names --

    def _ensure_ipi_loaded(self) -> None:
        if self._ipi_loaded:
            return
        self._ipi_loaded = True
        self._tpi_names = self._parse_tpi_type_names(self.msf.read_stream(2))
        self._ipi_names = self._parse_ipi_func_names(self.msf.read_stream(4), self._tpi_names)

    @staticmethod
    def _parse_numeric_leaf(buf: bytes, pos: int, limit: int) -> Tuple[int, int]:
        if pos + 2 > limit:
            return 0, limit
        (val,) = struct.unpack_from("<H", buf, pos)
        pos += 2
        if val < 0x8000:
            return val, pos
        size_map = {
            0x8000: ("<b", 1),
            0x8001: ("<h", 2),
            0x8002: ("<H", 2),
            0x8003: ("<i", 4),
            0x8004: ("<I", 4),
            0x8009: ("<q", 8),
            0x800A: ("<Q", 8),
        }
        spec = size_map.get(val)
        if spec is None or pos + spec[1] > limit:
            return 0, limit
        (num,) = struct.unpack_from(spec[0], buf, pos)
        return num, pos + spec[1]

    @classmethod
    def _parse_tpi_type_names(cls, raw: Optional[bytes]) -> Dict[int, str]:
        names: Dict[int, str] = {}
        if not raw or len(raw) < 56:
            return names
        try:
            _ver, hdr_size, ti_begin, ti_end, rec_bytes = struct.unpack_from("<IIIII", raw, 0)
            pos = hdr_size
            end = min(len(raw), hdr_size + rec_bytes)
            ti = ti_begin
            while pos + 4 <= end and ti < ti_end:
                rec_len, leaf = struct.unpack_from("<HH", raw, pos)
                rec_end = pos + 2 + rec_len
                if rec_len < 2 or rec_end > end:
                    break
                if leaf in (LF_CLASS, LF_STRUCTURE) and pos + 20 <= rec_end:
                    # count(2), props(2), field(4), derived(4), vshape(4), numeric size, name
                    _sz, npos = cls._parse_numeric_leaf(raw, pos + 20, rec_end)
                    name, _ = _read_cstr(raw, npos, rec_end)
                    if name:
                        names[ti] = name
                elif leaf in (LF_CLASS_19, LF_STRUCTURE_19) and pos + 24 <= rec_end:
                    # props(4), field(4), derived(4), vshape(4), numeric count, numeric size, name (VS2019+)
                    _cnt, npos = cls._parse_numeric_leaf(raw, pos + 20, rec_end)
                    _sz, npos = cls._parse_numeric_leaf(raw, npos, rec_end)
                    name, _ = _read_cstr(raw, npos, rec_end)
                    if name:
                        names[ti] = name
                pos = rec_end
                ti += 1
        except Exception:
            pass
        return names

    @staticmethod
    def _parse_ipi_func_names(raw: Optional[bytes], tpi_names: Dict[int, str]) -> Dict[int, str]:
        names: Dict[int, str] = {}
        if not raw or len(raw) < 56:
            return names
        try:
            _ver, hdr_size, ti_begin, ti_end, rec_bytes = struct.unpack_from("<IIIII", raw, 0)
            pos = hdr_size
            end = min(len(raw), hdr_size + rec_bytes)
            ti = ti_begin
            raw_items: Dict[int, Tuple[int, int, str]] = {}
            while pos + 4 <= end and ti < ti_end:
                rec_len, leaf = struct.unpack_from("<HH", raw, pos)
                rec_end = pos + 2 + rec_len
                if rec_len < 2 or rec_end > end:
                    break
                if leaf == LF_FUNC_ID and pos + 12 <= rec_end:
                    scope_id, _ftype = struct.unpack_from("<II", raw, pos + 4)
                    name, _ = _read_cstr(raw, pos + 12, rec_end)
                    raw_items[ti] = (leaf, scope_id, name)
                elif leaf == LF_MFUNC_ID and pos + 12 <= rec_end:
                    parent_type, _ftype = struct.unpack_from("<II", raw, pos + 4)
                    name, _ = _read_cstr(raw, pos + 12, rec_end)
                    raw_items[ti] = (leaf, parent_type, name)
                elif leaf == LF_STRING_ID and pos + 8 <= rec_end:
                    sub_id = struct.unpack_from("<I", raw, pos + 4)[0]
                    name, _ = _read_cstr(raw, pos + 8, rec_end)
                    raw_items[ti] = (leaf, sub_id, name)
                pos = rec_end
                ti += 1

            for item_ti, (leaf, ref_id, name) in raw_items.items():
                if not name:
                    continue
                if leaf == LF_MFUNC_ID:
                    cls_name = tpi_names.get(ref_id, "")
                    names[item_ti] = f"{cls_name}::{name}" if cls_name else name
                elif leaf == LF_FUNC_ID:
                    if ref_id in raw_items and raw_items[ref_id][2]:
                        names[item_ti] = f"{raw_items[ref_id][2]}::{name}"
                    else:
                        names[item_ti] = name
                else:
                    names[item_ti] = name
        except Exception:
            pass
        return names

    # -- Per-Module Symbols & C13 Line Info --

    @staticmethod
    def _read_cv_compressed_uint(buf: bytes, pos: int, limit: int) -> Tuple[Optional[int], int]:
        if pos >= limit:
            return None, limit
        b0 = buf[pos]
        if (b0 & 0x80) == 0:
            return b0, pos + 1
        if (b0 & 0xC0) == 0x80 and pos + 2 <= limit:
            return ((b0 & 0x3F) << 8) | buf[pos + 1], pos + 2
        if (b0 & 0xE0) == 0xC0 and pos + 4 <= limit:
            val = (
                ((b0 & 0x1F) << 24)
                | (buf[pos + 1] << 16)
                | (buf[pos + 2] << 8)
                | buf[pos + 3]
            )
            return val, pos + 4
        return None, limit

    @staticmethod
    def _decode_cv_signed(val: int) -> int:
        return -(val >> 1) if (val & 1) else (val >> 1)

    @classmethod
    def _decode_inline_annotations(
        cls,
        buf: bytes,
        start: int,
        end: int,
        base_file_id: int,
        base_line: int,
        proc_offset: int,
    ) -> List[Tuple[int, int, int, int]]:
        """Decode CodeView S_INLINESITE binary annotations into (start, end, file_id, line)."""
        ranges: List[Tuple[int, int, int, int]] = []
        pos = start
        code_offset = 0
        code_offset_base = 0
        file_id = base_file_id
        line = base_line
        pending_start: Optional[int] = None
        pending_file = file_id
        pending_line = line

        while pos < end:
            op, pos = cls._read_cv_compressed_uint(buf, pos, end)
            if op is None or op == 0:
                break
            if op == 1:  # CodeOffset
                u1, pos = cls._read_cv_compressed_uint(buf, pos, end)
                if u1 is None:
                    break
                code_offset = u1
            elif op == 2:  # ChangeCodeOffsetBase
                u1, pos = cls._read_cv_compressed_uint(buf, pos, end)
                if u1 is None:
                    break
                code_offset_base = u1
            elif op == 3:  # ChangeCodeOffset
                u1, pos = cls._read_cv_compressed_uint(buf, pos, end)
                if u1 is None:
                    break
                if pending_start is not None and code_offset_base + code_offset + u1 > pending_start:
                    ranges.append(
                        (
                            proc_offset + pending_start,
                            proc_offset + code_offset_base + code_offset + u1,
                            pending_file,
                            pending_line,
                        )
                    )
                code_offset += u1
                pending_start = code_offset_base + code_offset
                pending_file = file_id
                pending_line = line
            elif op == 4:  # ChangeCodeLength
                u1, pos = cls._read_cv_compressed_uint(buf, pos, end)
                if u1 is None:
                    break
                abs_start = proc_offset + code_offset_base + code_offset
                ranges.append((abs_start, abs_start + u1, file_id, line))
                code_offset += u1
                pending_start = None
            elif op == 5:  # ChangeFile
                u1, pos = cls._read_cv_compressed_uint(buf, pos, end)
                if u1 is None:
                    break
                file_id = u1
            elif op == 6:  # ChangeLineOffset
                u1, pos = cls._read_cv_compressed_uint(buf, pos, end)
                if u1 is None:
                    break
                line += cls._decode_cv_signed(u1)
            elif op in (7, 8, 9, 10, 13):  # LineEndDelta / RangeKind / Column*
                _u1, pos = cls._read_cv_compressed_uint(buf, pos, end)
                if _u1 is None:
                    break
            elif op == 11:  # ChangeCodeOffsetAndLineOffset
                u1, pos = cls._read_cv_compressed_uint(buf, pos, end)
                if u1 is None:
                    break
                code_delta = u1 & 0x0F
                line_delta = cls._decode_cv_signed(u1 >> 4)
                if pending_start is not None and code_offset_base + code_offset + code_delta > pending_start:
                    ranges.append(
                        (
                            proc_offset + pending_start,
                            proc_offset + code_offset_base + code_offset + code_delta,
                            pending_file,
                            pending_line,
                        )
                    )
                code_offset += code_delta
                line += line_delta
                pending_start = code_offset_base + code_offset
                pending_file = file_id
                pending_line = line
            elif op == 12:  # ChangeCodeLengthAndCodeOffset
                u1, pos = cls._read_cv_compressed_uint(buf, pos, end)
                u2, pos = cls._read_cv_compressed_uint(buf, pos, end)
                if u1 is None or u2 is None:
                    break
                code_offset += u2
                abs_start = proc_offset + code_offset_base + code_offset
                ranges.append((abs_start, abs_start + u1, file_id, line))
                code_offset += u1
                pending_start = None
            else:
                break

        return ranges

    def _parse_module(self, mod_index: int) -> Tuple[List[ProcSymbol], List[LineBlock]]:
        cached = self._parsed_modules.get(mod_index)
        if cached is not None:
            return cached

        if mod_index < 0 or mod_index >= len(self.modules):
            return [], []
        mod = self.modules[mod_index]
        if mod.sym_stream == 0xFFFF:
            self._parsed_modules[mod_index] = ([], [])
            return [], []

        raw = self.msf.read_stream(mod.sym_stream)
        if not raw:
            self._parsed_modules[mod_index] = ([], [])
            return [], []

        # First parse C13 subsections so file checksums & inlinee source lines are ready.
        c13_start = mod.sym_byte_size + mod.c11_byte_size
        c13_end = min(len(raw), c13_start + mod.c13_byte_size)
        file_chksms: Dict[int, int] = {}
        local_string_table = b""
        inlinee_lines: Dict[int, Tuple[int, int]] = {}  # inlinee_id -> (file_id, line)
        raw_line_subsections: List[bytes] = []

        if c13_start < c13_end:
            pos = c13_start
            while pos + 8 <= c13_end:
                kind, length = struct.unpack_from("<II", raw, pos)
                sub_start = pos + 8
                sub_end = min(c13_end, sub_start + length)
                pos = _align4(sub_start + length)
                if kind & DEBUG_S_IGNORE:
                    continue
                if kind == DEBUG_S_STRINGTABLE:
                    local_string_table = raw[sub_start:sub_end]
                elif kind == DEBUG_S_FILECHKSMS:
                    fpos = sub_start
                    while fpos + 6 <= sub_end:
                        name_off, chk_size, _chk_type = struct.unpack_from("<IBB", raw, fpos)
                        file_chksms[fpos - sub_start] = name_off
                        fpos = _align4(fpos + 6 + chk_size)
                elif kind == DEBUG_S_INLINEELINES:
                    if sub_start + 4 <= sub_end:
                        (sig,) = struct.unpack_from("<I", raw, sub_start)
                        ipos = sub_start + 4
                        while ipos + 12 <= sub_end:
                            inlinee, fid, src_line = struct.unpack_from("<III", raw, ipos)
                            ipos += 12
                            inlinee_lines[inlinee] = (fid, src_line)
                            if sig == 1 and ipos + 4 <= sub_end:
                                (extra_cnt,) = struct.unpack_from("<I", raw, ipos)
                                ipos += 4 + extra_cnt * 4
                elif kind == DEBUG_S_LINES:
                    raw_line_subsections.append(raw[sub_start:sub_end])

        # Build LineBlock list
        line_blocks: List[LineBlock] = []
        for lbuf in raw_line_subsections:
            if len(lbuf) < 12:
                continue
            off_con, seg_con, _lflags, cb_con = struct.unpack_from("<IHHI", lbuf, 0)
            if seg_con == 0 or cb_con == 0:
                continue
            entries: List[LineEntry] = []
            bpos = 12
            while bpos + 12 <= len(lbuf):
                file_id, n_lines, cb_file_block = struct.unpack_from("<III", lbuf, bpos)
                if cb_file_block < 12 or bpos + cb_file_block > len(lbuf):
                    break
                name_off = file_chksms.get(file_id, -1)
                file_path = self._get_string(name_off, local_string_table) if name_off >= 0 else ""
                epos = bpos + 12
                max_lines = min(n_lines, (cb_file_block - 12) // 8)
                for _ in range(max_lines):
                    rel_off, line_flags = struct.unpack_from("<II", lbuf, epos)
                    epos += 8
                    line_num = line_flags & 0x00FFFFFF
                    if line_num in (0, 0xFEEFEE, 0xF00F00):
                        continue
                    entries.append(LineEntry(offset=off_con + rel_off, line=line_num, file_path=file_path))
                bpos += cb_file_block

            if entries:
                entries.sort(key=lambda e: e.offset)
                line_blocks.append(
                    LineBlock(
                        section=seg_con,
                        start_offset=off_con,
                        end_offset=off_con + cb_con,
                        entries=tuple(entries),
                    )
                )

        # Parse module CV symbol records (`S_GPROC32*`, `S_LPROC32*`, `S_INLINESITE*`)
        procs: List[ProcSymbol] = []
        sym_end = min(len(raw), mod.sym_byte_size)
        if sym_end >= 8:
            # First 4 bytes are CV signature (typically 4 = CV_SIGNATURE_C13)
            pos = 4
            active_proc: Optional[Tuple[int, int, int, str, int, List[InlineSite]]] = None
            inline_depth = 0
            while pos + 4 <= sym_end:
                rec_len, rec_kind = struct.unpack_from("<HH", raw, pos)
                rec_end = pos + 2 + rec_len
                if rec_len < 2 or rec_end > sym_end:
                    break
                pstart = pos + 4

                if rec_kind in (S_GPROC32, S_LPROC32, S_GPROC32_ID, S_LPROC32_ID, S_GPROC32_ST, S_LPROC32_ST):
                    if pstart + 35 <= rec_end:
                        p_end_off = struct.unpack_from("<I", raw, pstart + 4)[0]
                        code_size = struct.unpack_from("<I", raw, pstart + 12)[0]
                        offset, seg = struct.unpack_from("<IH", raw, pstart + 28)
                        if rec_kind in (S_GPROC32_ST, S_LPROC32_ST):
                            name = _read_len_prefixed_str(raw, pstart + 35, rec_end)
                        else:
                            name, _ = _read_cstr(raw, pstart + 35, rec_end)
                        if seg > 0 and name:
                            if active_proc is not None:
                                procs.append(
                                    ProcSymbol(
                                        section=active_proc[0],
                                        offset=active_proc[1],
                                        code_size=active_proc[2],
                                        name=active_proc[3],
                                        inline_sites=tuple(active_proc[5]),
                                    )
                                )
                            active_proc = (seg, offset, code_size, name, p_end_off, [])
                            inline_depth = 0
                elif rec_kind in (S_INLINESITE, S_INLINESITE2) and active_proc is not None:
                    hdr_sz = 16 if rec_kind == S_INLINESITE2 else 12
                    if pstart + hdr_sz <= rec_end:
                        inlinee_id = struct.unpack_from("<I", raw, pstart + 8)[0]
                        base_fid, base_line = inlinee_lines.get(inlinee_id, (0, 0))
                        ranges = self._decode_inline_annotations(
                            raw,
                            pstart + hdr_sz,
                            rec_end,
                            base_fid,
                            base_line,
                            active_proc[1],
                        )
                        if ranges:
                            resolved_ranges: List[Tuple[int, int, str, int]] = []
                            for r_start, r_end, r_fid, r_line in ranges:
                                name_off = file_chksms.get(r_fid, -1)
                                file_path = self._get_string(name_off, local_string_table) if name_off >= 0 else ""
                                resolved_ranges.append((r_start, r_end, file_path, r_line))
                            active_proc[5].append(
                                InlineSite(
                                    inlinee_id=inlinee_id,
                                    parent_proc_offset=active_proc[1],
                                    depth=inline_depth,
                                    ranges=tuple(resolved_ranges),
                                )
                            )
                        inline_depth += 1
                elif rec_kind == S_INLINESITE_END and inline_depth > 0:
                    inline_depth -= 1
                elif rec_kind == S_END and active_proc is not None:
                    if active_proc[4] == 0 or pos >= active_proc[4]:
                        procs.append(
                            ProcSymbol(
                                section=active_proc[0],
                                offset=active_proc[1],
                                code_size=active_proc[2],
                                name=active_proc[3],
                                inline_sites=tuple(active_proc[5]),
                            )
                        )
                        active_proc = None
                        inline_depth = 0

                pos = rec_end

            if active_proc is not None:
                procs.append(
                    ProcSymbol(
                        section=active_proc[0],
                        offset=active_proc[1],
                        code_size=active_proc[2],
                        name=active_proc[3],
                        inline_sites=tuple(active_proc[5]),
                    )
                )

        self._parsed_modules[mod_index] = (procs, line_blocks)
        return procs, line_blocks

    def _find_candidate_modules(self, section: int, offset: int) -> List[int]:
        candidates: List[int] = []
        contribs = self.section_contribs_by_sec.get(section)
        if contribs:
            keys = self.section_contrib_keys_by_sec[section]
            idx = bisect.bisect_right(keys, offset) - 1
            # Scan backwards slightly in case overlapping/zero-sized contributions exist
            scan = idx
            while scan >= 0 and idx - scan < 8:
                c = contribs[scan]
                if c.offset <= offset < c.offset + c.size:
                    if c.module_index not in candidates:
                        candidates.append(c.module_index)
                elif offset - c.offset > 0x100000:
                    break
                scan -= 1
            if candidates:
                return candidates

        # Fallback: check ModInfo primary section contribution or scan all modules
        for m in self.modules:
            if m.sc_section == section and m.sc_size > 0 and m.sc_offset <= offset < m.sc_offset + m.sc_size:
                candidates.append(m.module_index)
        if candidates:
            return candidates

        return [m.module_index for m in self.modules if m.sym_stream != 0xFFFF]

    @staticmethod
    def _find_line_in_blocks(blocks: Sequence[LineBlock], section: int, offset: int) -> Tuple[str, int]:
        best_file = ""
        best_line = 0
        best_dist: Optional[int] = None
        for blk in blocks:
            if blk.section != section:
                continue
            if not (blk.start_offset <= offset < blk.end_offset):
                continue
            # Binary search largest entry with entry.offset <= offset
            lo, hi = 0, len(blk.entries)
            while lo < hi:
                mid = (lo + hi) // 2
                if blk.entries[mid].offset <= offset:
                    lo = mid + 1
                else:
                    hi = mid
            idx = lo - 1
            if idx >= 0:
                ent = blk.entries[idx]
                dist = offset - ent.offset
                if best_dist is None or dist < best_dist:
                    best_dist = dist
                    best_file = ent.file_path
                    best_line = ent.line
        return best_file, best_line

    # -- Public Resolution API --

    def resolve_rva(self, rva: int) -> List[ResolvedFrame]:
        sec_off = self.rva_to_section_offset(rva)
        if sec_off is None:
            return []
        sec, off = sec_off

        best_proc: Optional[ProcSymbol] = None
        best_line_file = ""
        best_line_no = 0

        for mod_idx in self._find_candidate_modules(sec, off):
            procs, line_blocks = self._parse_module(mod_idx)
            for p in procs:
                if p.section == sec and p.offset <= off < p.offset + max(p.code_size, 1):
                    if best_proc is None or (off - p.offset) < (off - best_proc.offset):
                        best_proc = p
            if not best_line_file and line_blocks:
                f, ln = self._find_line_in_blocks(line_blocks, sec, off)
                if f:
                    best_line_file, best_line_no = f, ln
            if best_proc is not None and best_line_file:
                break

        # Also check any procs recorded directly in sym_record_stream
        if best_proc is None:
            self._ensure_publics_loaded()
            for p in self._global_procs_by_sec.get(sec, ()):
                if p.offset <= off < p.offset + max(p.code_size, 1):
                    best_proc = p
                    break

        frames: List[ResolvedFrame] = []
        if best_proc is not None:
            # Check nested inline sites (innermost first, matching DbgHelp SymFromInlineContextW)
            matching_inlines: List[Tuple[int, InlineSite, int, str, int]] = []
            for site in best_proc.inline_sites:
                for r_start, r_end, inl_file, r_line in site.ranges:
                    if r_start <= off < r_end:
                        matching_inlines.append((site.depth, site, r_start, inl_file, r_line))
                        break
            if matching_inlines:
                self._ensure_ipi_loaded()
                matching_inlines.sort(key=lambda item: item[0], reverse=True)
                for _depth, site, r_start, inl_file, r_line in matching_inlines:
                    inl_name = self._ipi_names.get(site.inlinee_id, f"<inlinee#0x{site.inlinee_id:X}>")
                    frames.append(
                        ResolvedFrame(
                            function=inl_name,
                            displacement=off - r_start,
                            source_file=inl_file,
                            source_line=r_line if inl_file else 0,
                            is_inline=True,
                        )
                    )

            frames.append(
                ResolvedFrame(
                    function=best_proc.name,
                    displacement=off - best_proc.offset,
                    source_file=best_line_file,
                    source_line=best_line_no,
                    is_inline=False,
                )
            )
            return frames

        # Fallback: S_PUB32 nearest preceding public symbol in the same section
        self._ensure_publics_loaded()
        pubs = self._publics_by_sec.get(sec)
        if pubs:
            keys = self._public_keys_by_sec[sec]
            idx = bisect.bisect_right(keys, off) - 1
            if idx >= 0:
                pub_off, pub_name = pubs[idx]
                frames.append(
                    ResolvedFrame(
                        function=undecorate_msvc_name(pub_name),
                        displacement=off - pub_off,
                        source_file=best_line_file,
                        source_line=best_line_no,
                        is_inline=False,
                    )
                )
        return frames


# ---------------------------------------------------------------------------
# Symbol Indexing (Directories, Single PDBs, ZIP Archives, SymSrv Stores)
# ---------------------------------------------------------------------------

class SymbolIndex:
    def __init__(self) -> None:
        self.by_rsds: Dict[str, PdbIdentity] = {}
        self.by_name: Dict[str, List[PdbIdentity]] = {}
        self.symbol_stores: List[Path] = []
        self._loaded_pdbs: Dict[str, PdbFile] = {}

    def _register(self, ident: PdbIdentity) -> None:
        if ident.rsds_id not in self.by_rsds:
            self.by_rsds[ident.rsds_id] = ident
        nkey = ident.pdb_name.lower()
        existing = self.by_name.setdefault(nkey, [])
        if all(e.rsds_id != ident.rsds_id for e in existing):
            existing.append(ident)

    def add_path(self, path: Path) -> None:
        if not path.exists():
            return
        if path.is_file():
            suffix = path.suffix.lower()
            if suffix == ".pdb":
                ident = try_read_pdb_identity_file(path)
                if ident:
                    self._register(ident)
            elif suffix == ".zip":
                self._index_zip(path)
        elif path.is_dir():
            for item in sorted(path.rglob("*")):
                if not item.is_file():
                    continue
                suffix = item.suffix.lower()
                if suffix == ".pdb":
                    ident = try_read_pdb_identity_file(item)
                    if ident:
                        self._register(ident)
                elif suffix == ".zip":
                    self._index_zip(item)

    def _index_zip(self, zip_path: Path) -> None:
        try:
            with zipfile.ZipFile(zip_path, "r") as zf:
                for info in zf.infolist():
                    if info.is_dir() or not info.filename.lower().endswith(".pdb"):
                        continue
                    data = zf.read(info.filename)
                    base_name = Path(info.filename.replace("\\", "/")).name
                    ident = try_read_pdb_identity_bytes(
                        data,
                        display_path=f"{zip_path}!{info.filename}",
                        pdb_name=base_name,
                        zip_path=zip_path,
                        zip_member=info.filename,
                    )
                    if ident:
                        self._register(ident)
        except (OSError, zipfile.BadZipFile):
            return

    def add_symbol_store(self, store_dir: Path) -> None:
        if store_dir.is_dir():
            self.symbol_stores.append(store_dir)

    def find_matching(self, mod: ReportModule) -> Optional[PdbIdentity]:
        hit = self.by_rsds.get(mod.rsds_id)
        if hit is not None:
            return hit
        for store in self.symbol_stores:
            candidate = store / mod.pdb_name / mod.rsds_id / mod.pdb_name
            if candidate.is_file():
                ident = try_read_pdb_identity_file(candidate)
                if ident is not None and ident.rsds_id == mod.rsds_id:
                    self._register(ident)
                    return ident
        return None

    def load_pdb(self, ident: PdbIdentity) -> PdbFile:
        cached = self._loaded_pdbs.get(ident.rsds_id)
        if cached is not None:
            return cached
        pdb = PdbFile(ident.read_bytes(), display_path=ident.display_path)
        self._loaded_pdbs[ident.rsds_id] = pdb
        return pdb


# ---------------------------------------------------------------------------
# Optional GitHub Release Symbol Downloader (`GlassSymbols-{x64,x86}.zip`)
# ---------------------------------------------------------------------------

def _get_gh_token() -> Optional[str]:
    env_tok = os.environ.get("GH_TOKEN") or os.environ.get("GITHUB_TOKEN")
    if env_tok:
        return env_tok.strip()
    try:
        proc = subprocess.run(
            ["gh", "auth", "token"],
            capture_output=True,
            text=True,
            timeout=5,
            check=False,
        )
        if proc.returncode == 0 and proc.stdout.strip():
            return proc.stdout.strip()
    except OSError:
        pass
    return None


def _http_get_bytes(url: str, token: Optional[str] = None, timeout: int = 30) -> bytes:
    headers = {
        "User-Agent": "GlassPlatform-CrashResolver/1.0",
        "Accept": "application/vnd.github+json",
    }
    if token:
        headers["Authorization"] = f"Bearer {token}"
    req = urllib.request.Request(url, headers=headers)
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return resp.read()


def detect_report_arches(report_lines: Sequence[str], modules: Sequence[ReportModule]) -> List[str]:
    """Detect whether the report comes from an x64 or x86 process."""
    for line in report_lines:
        low = line.lower()
        if "process:" in low or "arch=" in low:
            if "x64" in low or "64bit" in low or "amd64" in low:
                return ["x64"]
            if "x86" in low or "32bit" in low or "wow64" in low:
                return ["x86"]
    for mod in modules:
        if mod.base_address > 0xFFFFFFFF:
            return ["x64"]
        low_path = mod.full_path.lower()
        if "\\x86\\" in low_path or "syswow64" in low_path:
            return ["x86"]
        if "\\x64\\" in low_path:
            return ["x64"]
    return ["x64", "x86"]


def normalize_bundle_version(version: str) -> str:
    """Return a numeric bundle version; a per-module FileVersion is not a release tag."""
    match = re.fullmatch(r"v?(\d+)\.(\d+)\.(\d+)\.(\d+)", version.strip(), re.IGNORECASE)
    if not match:
        return ""
    major, minor, patch, build = (int(part) for part in match.groups())
    return f"{major}.{minor}.{patch}.{build}" if build > 0 else ""


def bundle_release_tags(version: str) -> List[str]:
    normalized = normalize_bundle_version(version)
    if not normalized:
        return []
    major, minor, patch, build = (int(part) for part in normalized.split('.'))
    return list(dict.fromkeys((f"v{major}.{minor}.{patch}.{build:04d}", f"v{normalized}", normalized)))


def detect_report_bundle_versions(report_lines: Sequence[str], arches: Sequence[str]) -> List[str]:
    """Read installed bundle versions from older reports that lack module product fields."""
    versions: List[str] = []
    for line in report_lines:
        if not line.strip().startswith("InstalledProducts:"):
            continue
        for arch in arches:
            keys = ("platform-x64", "platform64") if arch == "x64" else ("platform-x86", "platform32")
            for key in keys:
                match = re.search(rf"\b{re.escape(key)}\s*=\s*([^,\s]+)", line, re.IGNORECASE)
                if match:
                    normalized = normalize_bundle_version(match.group(1))
                    if normalized and normalized not in versions:
                        versions.append(normalized)
    return versions


def fetch_github_release_symbols(
    release_spec: str,
    repo: str,
    arches: Sequence[str],
    modules: Sequence[ReportModule],
    cache_dir: Path,
    bundle_versions: Sequence[str] = (),
) -> List[Path]:
    """Download exact Glass bundle symbol archives; auto never guesses from FileVersion."""
    cache_dir.mkdir(parents=True, exist_ok=True)
    token = _get_gh_token()
    api_base = f"https://api.github.com/repos/{repo}/releases"

    candidate_groups: List[List[str]] = []
    if release_spec.lower() == "latest":
        candidate_groups.append([f"{api_base}/latest"])
    elif release_spec.lower() == "auto":
        known: List[str] = []
        for m in modules:
            if GLASS_MODULE_RE.match(m.base_name):
                normalized = normalize_bundle_version(m.product_version)
                if normalized and normalized not in known:
                    known.append(normalized)
        if not known:
            for version in bundle_versions:
                normalized = normalize_bundle_version(version)
                if normalized and normalized not in known:
                    known.append(normalized)
        if known:
            for version in known:
                candidate_groups.append([f"{api_base}/tags/{tag}" for tag in bundle_release_tags(version)])
        else:
            candidate_groups.append([f"{api_base}/latest"])
    else:
        tags = [release_spec]
        tags.extend(bundle_release_tags(release_spec))
        if not release_spec.startswith("v"):
            tags.append(f"v{release_spec}")
        candidate_groups.append([f"{api_base}/tags/{tag}" for tag in dict.fromkeys(tags)])

    releases: List[dict] = []
    seen_releases = set()
    for group in candidate_groups:
        for url in group:
            try:
                release = json.loads(_http_get_bytes(url, token=token).decode("utf-8"))
                tag = str(release.get("tag_name") or url.rsplit('/', 1)[-1])
                if tag.lower() not in seen_releases:
                    seen_releases.add(tag.lower())
                    releases.append(release)
                break
            except urllib.error.HTTPError as exc:
                if exc.code == 404:
                    continue
                raise

    wanted_names = {f"GlassSymbols-{arch}.zip".lower() for arch in arches}
    downloaded: List[Path] = []
    for release in releases:
        tag_name = str(release.get("tag_name") or release_spec)
        assets = release.get("assets") or []
        safe_tag = re.sub(r"[^A-Za-z0-9._\-]", "_", tag_name).strip(".") or "release"
        tag_dir = cache_dir / safe_tag
        tag_dir.mkdir(parents=True, exist_ok=True)

        for asset in assets:
            aname = str(asset.get("name") or "")
            if aname.lower() not in wanted_names:
                continue
            dest = tag_dir / aname
            if not dest.is_file() or dest.stat().st_size == 0:
                dl_url = str(asset.get("browser_download_url") or "")
                if not dl_url:
                    continue
                data = _http_get_bytes(dl_url, token=token, timeout=120)
                dest.write_bytes(data)
            if dest not in downloaded:
                downloaded.append(dest)

    return downloaded


# ---------------------------------------------------------------------------
# Pure Python Minidump (`MDMP`) Inspector (Optional Cloud Raw-Dump Mode)
# ---------------------------------------------------------------------------

def _read_mdmp_utf16_string(data: bytes, rva: int) -> str:
    if rva == 0 or rva + 4 > len(data):
        return ""
    (byte_len,) = struct.unpack_from("<I", data, rva)
    if byte_len > 65536 or rva + 4 + byte_len > len(data):
        return ""
    return data[rva + 4 : rva + 4 + byte_len].decode("utf-16-le", errors="replace").rstrip("\x00")


def _parse_cv_rsds(cv: bytes) -> Tuple[str, str]:
    if len(cv) < 25 or cv[:4] != b"RSDS":
        return "", ""
    guid_bytes = cv[4:20]
    (age,) = struct.unpack_from("<I", cv, 20)
    pdb_raw, _ = _read_cstr(cv, 24)
    pdb_name = pdb_raw.replace("\\", "/").rsplit("/", 1)[-1]
    _, rsds_id = _format_rsds_id(guid_bytes, age)
    return pdb_name, rsds_id


def inspect_minidump_to_report_lines(dmp_path: Path) -> List[str]:
    """
    Parse a Windows `.dmp` minidump directly in pure Python 3 and synthesize a
    GlassPlatform `.report.txt`-compatible text report so the exact same RSDS
    PDB resolver annotates the faulting IP and raw stack candidates.
    """
    data = dmp_path.read_bytes()
    if len(data) < 32 or data[:4] != MDMP_MAGIC:
        raise ValueError(f"Not a valid Windows minidump (missing MDMP magic): {dmp_path}")

    _ver, num_streams, dir_rva, _chk, timestamp = struct.unpack_from("<IIIII", data, 4)
    streams: Dict[int, Tuple[int, int]] = {}
    for i in range(min(num_streams, 256)):
        off = dir_rva + i * 12
        if off + 12 > len(data):
            break
        stype, dsize, drva = struct.unpack_from("<III", data, off)
        streams[stype] = (drva, dsize)

    # SystemInfoStream
    arch = "x64"
    os_desc = "unknown"
    if MDMP_STREAM_SYSTEM_INFO in streams:
        srva, ssize = streams[MDMP_STREAM_SYSTEM_INFO]
        if ssize >= 24 and srva + 24 <= len(data):
            proc_arch = struct.unpack_from("<H", data, srva)[0]
            arch = "x64" if proc_arch == 9 else "x86" if proc_arch == 0 else f"arch={proc_arch}"
            maj, minor, build = struct.unpack_from("<III", data, srva + 8)
            os_desc = f"Windows {maj}.{minor}.{build}"

    is64 = arch == "x64"

    # MiscInfoStream
    pid: Optional[int] = None
    if MDMP_STREAM_MISC_INFO in streams:
        mrva, msize = streams[MDMP_STREAM_MISC_INFO]
        if msize >= 12 and mrva + 12 <= len(data):
            flags1, proc_id = struct.unpack_from("<II", data, mrva + 4)
            if flags1 & 1:
                pid = proc_id

    # ModuleListStream (stride 108 bytes)
    modules: List[ReportModule] = []
    if MDMP_STREAM_MODULE_LIST in streams:
        mrva, msize = streams[MDMP_STREAM_MODULE_LIST]
        if msize >= 4 and mrva + 4 <= len(data):
            (count,) = struct.unpack_from("<I", data, mrva)
            max_count = min(count, max(0, (min(msize, len(data) - mrva) - 4) // 108))
            for i in range(max_count):
                off = mrva + 4 + i * 108
                base_addr, img_size, _chk, mod_ts, name_rva = struct.unpack_from("<QIIII", data, off)
                ver_ms, ver_ls = struct.unpack_from("<II", data, off + 32)
                ver_str = (
                    f"{ver_ms >> 16}.{ver_ms & 0xFFFF}.{ver_ls >> 16}.{ver_ls & 0xFFFF}"
                    if (ver_ms or ver_ls)
                    else "-"
                )
                prod_ms, prod_ls = struct.unpack_from("<II", data, off + 40)
                product_version = (
                    f"{prod_ms >> 16}.{prod_ms & 0xFFFF}.{prod_ls >> 16}.{prod_ls & 0xFFFF}"
                    if (prod_ms or prod_ls)
                    else ""
                )
                cv_size, cv_rva = struct.unpack_from("<II", data, off + 76)
                full_path = _read_mdmp_utf16_string(data, name_rva)
                base_name = full_path.replace("\\", "/").rsplit("/", 1)[-1] if full_path else f"mod_{i}"
                pdb_name, rsds_id = "", ""
                if 25 <= cv_size <= 4096 and cv_rva + cv_size <= len(data):
                    pdb_name, rsds_id = _parse_cv_rsds(data[cv_rva : cv_rva + cv_size])
                modules.append(
                    ReportModule(
                        base_name=base_name,
                        version=ver_str,
                        base_address=base_addr,
                        size_of_image=img_size,
                        timestamp=mod_ts,
                        pdb_name=pdb_name or "-",
                        rsds_id=rsds_id,
                        full_path=full_path,
                        product_version=product_version,
                    )
                )

    def _find_mod(addr: int) -> Optional[Tuple[ReportModule, int]]:
        for m in modules:
            if m.base_address <= addr < m.base_address + m.size_of_image:
                return m, addr - m.base_address
        return None

    # ExceptionStream
    exc_tid: Optional[int] = None
    exc_code: Optional[int] = None
    exc_addr: Optional[int] = None
    exc_params: List[int] = []
    if MDMP_STREAM_EXCEPTION in streams:
        erva, esize = streams[MDMP_STREAM_EXCEPTION]
        if esize >= 168 and erva + 168 <= len(data):
            exc_tid = struct.unpack_from("<I", data, erva)[0]
            exc_code = struct.unpack_from("<I", data, erva + 8)[0]
            exc_addr = struct.unpack_from("<Q", data, erva + 24)[0]
            nparams = min(struct.unpack_from("<I", data, erva + 32)[0], 15)
            for i in range(nparams):
                exc_params.append(struct.unpack_from("<Q", data, erva + 40 + i * 8)[0])

    # GlassCrashSnapshotV1 user stream (0x474C0001, 256 bytes)
    glass_snap = None
    if GLASS_CRASH_USER_STREAM in streams:
        grva, gsize = streams[GLASS_CRASH_USER_STREAM]
        if gsize >= 256 and grva + 256 <= len(data):
            fields = struct.unpack_from("<IIIIIIIIQIIIIIIIIIIIIIIQQ64sI", data, grva)
            if fields[0] == GLASS_CRASH_MAGIC and fields[1] == 1:
                glass_snap = fields

    # Scan faulting thread stack memory for return-address candidates in loaded modules
    stack_candidates: List[Tuple[int, int, ReportModule, int]] = []
    if exc_tid is not None and MDMP_STREAM_THREAD_LIST in streams:
        trva, tsize = streams[MDMP_STREAM_THREAD_LIST]
        if tsize >= 4 and trva + 4 <= len(data):
            (tcount,) = struct.unpack_from("<I", data, trva)
            max_tc = min(tcount, max(0, (min(tsize, len(data) - trva) - 4) // 48))
            for i in range(max_tc):
                off = trva + 4 + i * 48
                tid = struct.unpack_from("<I", data, off)[0]
                if tid != exc_tid:
                    continue
                stack_va = struct.unpack_from("<Q", data, off + 24)[0]
                stack_size, stack_rva = struct.unpack_from("<II", data, off + 32)
                if stack_size > 0 and stack_rva + stack_size <= len(data):
                    ptr_sz = 8 if is64 else 4
                    ptr_fmt = "<Q" if is64 else "<I"
                    scan_len = min(stack_size, 32768)
                    for soff in range(0, scan_len - ptr_sz + 1, ptr_sz):
                        val = struct.unpack_from(ptr_fmt, data, stack_rva + soff)[0]
                        hit = _find_mod(val)
                        if hit is not None:
                            mod, rva = hit
                            if GLASS_MODULE_RE.match(mod.base_name) or len(stack_candidates) < 64:
                                stack_candidates.append((stack_va + soff, val, mod, rva))
                break

    def _fmt_addr(val: int) -> str:
        return f"0x{val:016X}" if is64 else f"0x{val:08X}"

    def _fmt_mod_line(m: ReportModule) -> str:
        rsds = f"pdb={m.pdb_name} id={m.rsds_id}" if (m.pdb_name != "-" and m.rsds_id) else "pdb=-"
        product = f" | product={m.product_version}" if GLASS_MODULE_RE.match(m.base_name) and m.product_version else ""
        return (
            f"{m.base_name} | v={m.version} | base={_fmt_addr(m.base_address)} | "
            f"size=0x{m.size_of_image:X} | ts=0x{m.timestamp:08X} | {rsds}{product} | {m.full_path}"
        )

    dump_time = (
        datetime.datetime.fromtimestamp(timestamp, tz=datetime.timezone.utc).strftime("%Y-%m-%d %H:%M:%S UTC")
        if timestamp
        else "unknown"
    )
    proc_name = modules[0].base_name if modules else "<unknown>"
    lines: List[str] = [
        "================================================================================",
        "GLASS PLATFORM MINIDUMP SUMMARY (Python offline inspector)",
        "================================================================================",
        "",
        "[SUMMARY]",
        "Engine: Python pure-stdlib MDMP inspector (no unwind-table walk; raw IP + stack scan)",
        f"DumpFile: {dmp_path.name} ({len(data)} bytes, {dump_time})",
        f"OS: {os_desc}",
        f"Process: {proc_name} (PID={pid if pid is not None else '?'}, {arch})",
    ]
    if exc_code is not None and exc_addr is not None:
        fault_hit = _find_mod(exc_addr)
        fault_str = f"{fault_hit[0].base_name}+0x{fault_hit[1]:X}" if fault_hit else _fmt_addr(exc_addr)
        lines.append(f"Exception: 0x{exc_code:08X} at {_fmt_addr(exc_addr)} (TID={exc_tid})")
        if exc_code == 0xC0000005 and len(exc_params) >= 2:
            op = {0: "READ", 1: "WRITE", 8: "DEP"}.get(exc_params[0], f"op={exc_params[0]}")
            lines.append(f"AccessViolation: {op} {_fmt_addr(exc_params[1])}")
        lines.append(f"FaultingModule: {fault_str}")

    if glass_snap is not None:
        cap_map = {1: "GlassCompat VEH", 2: "GlassCompat UEF"}
        cap_site = cap_map.get(glass_snap[7], "unknown (Glass snapshot capture site is unknown; WER/external not verified)")
        ef = glass_snap[12]
        fmod = glass_snap[25].split(b"\x00", 1)[0].decode("utf-8", errors="replace")
        lines.extend(
            [
                "",
                "[GLASS_STATE]",
                f"CaptureSite: {cap_site} (code=0x{glass_snap[6]:08X}, tid={glass_snap[5]}, arch={glass_snap[3]}bit)",
                f"FaultModuleProbe: {fmod or '<unknown>'} (faultGlassMask=0x{glass_snap[9]:X}, glassLoadedMask=0x{glass_snap[10]:X})",
                f"HostPid: {glass_snap[11]}",
                (
                    f"Events: StopEvent(open={bool(ef & 1)}, signaled={bool(ef & 2)}), "
                    f"HostShutdown(open={bool(ef & 4)}, signaled={bool(ef & 8)}), "
                    f"UnloadRequest(open={bool(ef & 16)}, signaled={bool(ef & 32)}), "
                    f"Explorer={bool(ef & 128)}"
                ),
            ]
        )
        if ef & 64:
            lines.append(
                f"InjectMapSlot: kind={glass_snap[13]} path={glass_snap[14]} state={glass_snap[15]} "
                f"shutdownPhase={glass_snap[20]}"
            )
            lines.append(
                f"InjectMapFlags: moduleBits=0x{glass_snap[16]:X} diagFlags=0x{glass_snap[18]:X} "
                f"diagLifecycle=0x{glass_snap[19]:X} unloadResult=0x{glass_snap[17]:X}"
            )
            lines.append(
                f"SubclassStats: windows={glass_snap[21]} kindMask=0x{glass_snap[23]:X}"
            )
        if glass_snap[26] > 0:
            lines.append(f"ExplorerCrashSeriesCount: {glass_snap[26]}")
    else:
        lines.append("CaptureSite: unknown (no Glass snapshot; WER/external not verified)")

    if stack_candidates:
        lines.append("")
        lines.append("[RAW_STACK_CALL_CANDIDATES]")
        for sp, val, mod, rva in stack_candidates[:64]:
            gtag = " [Glass]" if GLASS_MODULE_RE.match(mod.base_name) else ""
            lines.append(f"  sp={_fmt_addr(sp)} -> {_fmt_addr(val)}  {mod.base_name}+0x{rva:X} [addr]{gtag}")

    glass_mods = [m for m in modules if GLASS_MODULE_RE.match(m.base_name)]
    if glass_mods:
        lines.append("")
        lines.append("[GLASS_MODULES]")
        for m in glass_mods:
            lines.append(_fmt_mod_line(m))

    if modules:
        lines.append("")
        lines.append(f"[LOADED_MODULES] ({len(modules)})")
        for m in modules:
            lines.append(_fmt_mod_line(m))

    return lines


# ---------------------------------------------------------------------------
# Report Parsing & Resolution Engine
# ---------------------------------------------------------------------------

def parse_report_modules(report_lines: Sequence[str]) -> Tuple[Dict[str, ReportModule], Dict[str, str]]:
    """
    Parse `[GLASS_MODULES]` / `[STACK_AND_HOOK_MODULES]` / `[LOADED_MODULES]` lines.
    Returns `(modules_by_name_lower, stem_to_name_lower)`.
    """
    modules_by_name: Dict[str, ReportModule] = {}
    stem_to_name: Dict[str, str] = {}

    for line in report_lines:
        m = MODULE_LINE_RE.match(line.strip())
        if not m:
            continue
        base_name = m.group("name")
        pdb_name = m.group("pdb")
        rsds_id = (m.group("id") or "").upper()
        if not rsds_id or pdb_name == "-":
            continue
        key = base_name.lower()
        if key not in modules_by_name:
            # Extract trailing full path after the final ` | ` if present
            full_path = ""
            parts = line.rsplit(" | ", 1)
            if len(parts) == 2 and "pdb=" not in parts[1]:
                full_path = parts[1].strip()
            modules_by_name[key] = ReportModule(
                base_name=base_name,
                version=m.group("ver").strip(),
                base_address=int(m.group("base"), 16),
                size_of_image=int(m.group("size"), 16),
                timestamp=int(m.group("ts"), 16),
                pdb_name=pdb_name,
                rsds_id=rsds_id,
                full_path=full_path,
                product_version=(m.group("product") or "").strip(),
            )
            stem = Path(base_name).stem.lower()
            stem_to_name.setdefault(stem, key)
            # WinDbg normalizes dots in module names to underscores (`GlassSettings.Native` -> `GlassSettings_Native`)
            stem_to_name.setdefault(stem.replace(".", "_"), key)

    return modules_by_name, stem_to_name


def _iter_line_rva_hits(
    line: str,
    modules_by_name: Dict[str, ReportModule],
    stem_to_name: Dict[str, str],
) -> Iterable[Tuple[str, str, int]]:
    """Yield `(display_mod_name, canonical_mod_key, rva)` hits for one report line."""
    seen_spans: List[Tuple[int, int]] = []
    for m in RVA_WITH_EXT_RE.finditer(line):
        mod_disp = m.group("mod")
        rva = int(m.group("rva"), 16)
        seen_spans.append(m.span())
        yield mod_disp, mod_disp.lower(), rva

    for m in RVA_ANY_TOKEN_RE.finditer(line):
        span = m.span()
        if any(s <= span[0] and span[1] <= e for s, e in seen_spans):
            continue
        tok = m.group("mod")
        if "." in tok and tok.lower().endswith((".dll", ".exe")):
            continue
        canon = stem_to_name.get(tok.lower())
        if canon and canon in modules_by_name:
            rva = int(m.group("rva"), 16)
            yield modules_by_name[canon].base_name, canon, rva


def _parse_cdb_address(value: str) -> int:
    return int(value.replace("`", "").replace("'", ""), 16)


def _named_stack_rva_hits(
    report_lines: Sequence[str],
    modules_by_name: Dict[str, ReportModule],
    stem_to_name: Dict[str, str],
) -> Dict[int, List[Tuple[str, str, int]]]:
    """Map Glass cdb named frames to their own PC, never to the callee's PC."""
    exception_address = None
    for line in report_lines:
        section = REPORT_SECTION_RE.match(line)
        if section and section.group(1) == "FAULTING_THREAD_STACK":
            break
        m = REPORT_EXCEPTION_ADDRESS_RE.match(line)
        if m and line.lstrip().lower().startswith("exceptionaddress:"):
            exception_address = _parse_cdb_address(m.group("addr"))
            break
        if m and exception_address is None:
            exception_address = _parse_cdb_address(m.group("addr"))

    hits: Dict[int, List[Tuple[str, str, int]]] = {}
    in_stack = False
    seen_physical = False
    previous_return = None
    for index, line in enumerate(report_lines):
        section = REPORT_SECTION_RE.match(line)
        if section:
            in_stack = section.group(1) == "FAULTING_THREAD_STACK"
            seen_physical = False
            previous_return = None
            continue
        if not in_stack:
            continue

        physical = CDB_PHYSICAL_FRAME_RE.match(line)
        inline = line.lstrip().startswith("(Inline Function)")
        if not physical and not inline:
            continue
        site = physical.group("site") if physical else line
        frame_pc = previous_return if seen_physical else exception_address
        symbol = CDB_NAMED_SYMBOL_RE.search(site)
        if symbol and frame_pc is not None:
            symbol_name = symbol.group("symbol")
            if symbol_name and not (symbol_name[0].isdigit() or symbol_name[0] in "+-<" or
                                    symbol_name == "?" or all(ch in "0123456789abcdefABCDEF" for ch in symbol_name)):
                token = symbol.group("module").lower()
                mod_key = token if token in modules_by_name else stem_to_name.get(token)
                if mod_key and mod_key in modules_by_name:
                    mod = modules_by_name[mod_key]
                    rva = frame_pc - mod.base_address
                    if GLASS_MODULE_RE.match(mod.base_name) and 0 <= rva < mod.size_of_image:
                        hits.setdefault(index, []).append((mod.base_name, mod_key, rva))

        if physical:
            seen_physical = True
            previous_return = _parse_cdb_address(physical.group("ret"))

    return hits


def resolve_report(
    report_lines: Sequence[str],
    symbol_index: SymbolIndex,
    report_path_display: str,
) -> Dict[str, object]:
    modules_by_name, stem_to_name = parse_report_modules(report_lines)
    named_stack_hits = _named_stack_rva_hits(report_lines, modules_by_name, stem_to_name)
    hits_by_line: Dict[int, List[Tuple[str, str, int]]] = {}
    rvas_by_module: Dict[str, set] = {}
    for index, line in enumerate(report_lines):
        seen = set()
        for hit in [*_iter_line_rva_hits(line, modules_by_name, stem_to_name), *named_stack_hits.get(index, [])]:
            _disp, mod_key, rva = hit
            if (mod_key, rva) in seen:
                continue
            seen.add((mod_key, rva))
            hits_by_line.setdefault(index, []).append(hit)
            rvas_by_module.setdefault(mod_key, set()).add(rva)

    matches: List[Dict[str, object]] = []
    resolved_lookup: Dict[str, str] = {}
    missing_glass_pdb = False

    for mod_key in sorted(rvas_by_module.keys()):
        if mod_key not in modules_by_name:
            continue
        mod = modules_by_name[mod_key]
        is_glass = bool(GLASS_MODULE_RE.match(mod.base_name))
        matched = symbol_index.find_matching(mod)
        rvas = sorted(rvas_by_module[mod_key])

        if matched is not None:
            pdb = symbol_index.load_pdb(matched)
            resolved_count = 0
            for rva in rvas:
                frames = pdb.resolve_rva(rva)
                if frames:
                    resolved_count += 1
                    resolved_lookup[f"{mod_key}|{rva}"] = " -> ".join(
                        f.format_annotation() for f in frames
                    )
            matches.append(
                {
                    "Module": mod.base_name,
                    "RsdsId": mod.rsds_id,
                    "Status": "MATCHED",
                    "PdbPath": matched.display_path,
                    "Resolved": resolved_count,
                    "TotalRva": len(rvas),
                }
            )
        else:
            status = "NOT_FOUND"
            note = ""
            nkey = mod.pdb_name.lower()
            if nkey in symbol_index.by_name:
                status = "RSDS_MISMATCH"
                found_ids = ", ".join(dict.fromkeys(e.rsds_id for e in symbol_index.by_name[nkey]))
                note = f"Found PDB(s) with different RSDS ID: {found_ids}"
            if is_glass:
                missing_glass_pdb = True
            matches.append(
                {
                    "Module": mod.base_name,
                    "RsdsId": mod.rsds_id,
                    "Status": status,
                    "PdbPath": note,
                    "Resolved": 0,
                    "TotalRva": len(rvas),
                }
            )

    annotated_lines: List[str] = []
    for index, line in enumerate(report_lines):
        annotations: List[str] = []
        for disp, mod_key, rva in hits_by_line.get(index, []):
            lk = f"{mod_key}|{rva}"
            if lk in resolved_lookup:
                annotations.append(f"{disp}!{resolved_lookup[lk]}")
        if annotations:
            annotated_lines.append(f"{line}  ==>  {' ; '.join(annotations)}")
        else:
            annotated_lines.append(line)

    return {
        "ReportPath": report_path_display,
        "Matches": matches,
        "ResolvedLookup": resolved_lookup,
        "MissingGlassPdb": missing_glass_pdb,
        "AnnotatedLines": annotated_lines,
    }


# ---------------------------------------------------------------------------
# CLI Entry Point
# ---------------------------------------------------------------------------

def _format_summary_table(matches: Sequence[Dict[str, object]]) -> str:
    if not matches:
        return "(no referenced modules with RSDS metadata found in report)"
    headers = ("Module", "RsdsId", "Status", "Resolved", "TotalRva", "PdbPath")
    rows = [
        tuple(str(m[h]) for h in headers)
        for m in matches
    ]
    widths = [
        max(len(headers[i]), *(len(r[i]) for r in rows))
        for i in range(len(headers))
    ]
    lines = [
        "  ".join(headers[i].ljust(widths[i]) for i in range(len(headers))),
        "  ".join("-" * widths[i] for i in range(len(headers))),
    ]
    for r in rows:
        lines.append("  ".join(r[i].ljust(widths[i]) for i in range(len(headers))))
    return "\n".join(lines)


def _cmd_inspect_pdb(pdb_path: Path) -> int:
    ident = try_read_pdb_identity_file(pdb_path)
    if ident is None:
        print(f"Error: not a valid MSF 7.00 PDB file: {pdb_path}", file=sys.stderr)
        return 2
    pdb = PdbFile(pdb_path.read_bytes(), display_path=str(pdb_path))
    pdb._ensure_publics_loaded()
    pub_count = sum(len(v) for v in pdb._publics_by_sec.values())
    print(
        json.dumps(
            {
                "Path": str(pdb_path),
                "Name": ident.pdb_name,
                "Guid": ident.guid,
                "Age": ident.age,
                "RsdsId": ident.rsds_id,
                "Streams": pdb.msf.stream_count(),
                "Sections": len(pdb.sections),
                "HasOmap": bool(pdb.omap_to_src),
                "Modules": len(pdb.modules),
                "PublicSymbols": pub_count,
                "HasStringTable": bool(pdb.string_table),
            },
            indent=2,
        )
    )
    return 0


def build_arg_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description=(
            "Resolve GlassPlatform `.report.txt` (or raw `.dmp`) RVAs against "
            "RSDS-verified MSF 7.00 PDBs, directories, SymSrv stores, or ZIP archives."
        )
    )
    parser.add_argument(
        "report_pos",
        nargs="?",
        help="Path to `.report.txt` (or `.dmp` minidump) to resolve.",
    )
    parser.add_argument(
        "--report",
        dest="report_opt",
        help="Path to `.report.txt` file (alternative to positional argument).",
    )
    parser.add_argument(
        "--dump",
        dest="dump_path",
        help="Inspect a raw Windows `.dmp` minidump directly in pure Python 3.",
    )
    parser.add_argument(
        "--inspect-pdb",
        dest="inspect_pdb",
        help="Print MSF 7.00 metadata and RSDS ID for a single `.pdb` file and exit.",
    )
    parser.add_argument(
        "-s",
        "--symbols",
        "--pdb-root",
        dest="symbols",
        action="append",
        default=[],
        help="PDB file, ZIP archive (`GlassSymbols-{x64,x86}.zip`), or directory (repeatable).",
    )
    parser.add_argument(
        "--symbol-store",
        dest="symbol_stores",
        action="append",
        default=[],
        help="SymSrv directory (`<Store>/<Name>.pdb/<RsdsId>/<Name>.pdb`, repeatable).",
    )
    parser.add_argument(
        "--github-release",
        dest="github_release",
        help="Download `GlassSymbols-{x64,x86}.zip` from GitHub Releases (`<tag>`, `latest`, or `auto` using the dump/report bundle version).",
    )
    parser.add_argument(
        "--github-repo",
        default=DEFAULT_GITHUB_REPO,
        help=f"GitHub repository for `--github-release` (default: {DEFAULT_GITHUB_REPO}).",
    )
    parser.add_argument(
        "--arch",
        choices=("x64", "x86", "both"),
        help="Override target architecture for `--github-release` (default: auto-detect from report).",
    )
    parser.add_argument(
        "--cache-dir",
        help="Cache directory for downloaded GitHub Release symbol archives (default: OS temp dir).",
    )
    parser.add_argument(
        "-o",
        "--out",
        dest="output_path",
        help="Write the annotated report to this UTF-8 file instead of printing it to stdout.",
    )
    parser.add_argument(
        "--json",
        dest="as_json",
        action="store_true",
        help="Emit machine-readable JSON (`ReportPath`, `Matches`, `ResolvedLookup`, `MissingGlassPdb`).",
    )
    parser.add_argument(
        "--strict",
        action="store_true",
        help="Exit with code 3 when any referenced Glass module lacks an exact RSDS-matched PDB.",
    )
    return parser


def main(argv: Optional[Sequence[str]] = None) -> int:
    parser = build_arg_parser()
    args = parser.parse_args(argv)

    if args.inspect_pdb:
        return _cmd_inspect_pdb(Path(args.inspect_pdb))

    input_str = args.dump_path or args.report_opt or args.report_pos
    if not input_str:
        parser.error("Provide a `.report.txt` path (positional or `--report`) or `--dump <file.dmp>`.")

    input_path = Path(input_str).resolve()
    if not input_path.is_file():
        print(f"Error: input file not found: {input_path}", file=sys.stderr)
        return 2

    # Auto-detect MDMP binary magic if user passed a `.dmp` positionally
    is_dump = bool(args.dump_path)
    if not is_dump:
        with input_path.open("rb") as fh:
            if fh.read(4) == MDMP_MAGIC:
                is_dump = True

    if is_dump:
        report_lines = inspect_minidump_to_report_lines(input_path)
    else:
        report_lines = input_path.read_text(encoding="utf-8-sig", errors="replace").splitlines()

    modules_by_name, _ = parse_report_modules(report_lines)

    sym_index = SymbolIndex()
    for sp in args.symbols:
        sym_index.add_path(Path(sp))
    for store in args.symbol_stores:
        sym_index.add_symbol_store(Path(store))

    if args.github_release:
        if args.arch == "both":
            arches = ["x64", "x86"]
        elif args.arch in ("x64", "x86"):
            arches = [args.arch]
        else:
            arches = detect_report_arches(report_lines, list(modules_by_name.values()))
        cache_dir = (
            Path(args.cache_dir)
            if args.cache_dir
            else Path(tempfile.gettempdir()) / "glass-symbols-cache"
        )
        try:
            zips = fetch_github_release_symbols(
                args.github_release,
                args.github_repo,
                arches,
                list(modules_by_name.values()),
                cache_dir,
                detect_report_bundle_versions(report_lines, arches),
            )
            for zp in zips:
                sym_index.add_path(zp)
        except Exception as exc:
            print(f"Warning: failed to fetch GitHub Release symbols ({exc})", file=sys.stderr)

    result = resolve_report(report_lines, sym_index, str(input_path))
    annotated_lines = result["AnnotatedLines"]
    assert isinstance(annotated_lines, list)

    if args.as_json:
        payload = {
            "ReportPath": result["ReportPath"],
            "Matches": result["Matches"],
            "ResolvedLookup": result["ResolvedLookup"],
            "MissingGlassPdb": result["MissingGlassPdb"],
        }
        print(json.dumps(payload, indent=2, ensure_ascii=False))
    else:
        print("=== PDB RSDS MATCH SUMMARY ===")
        print(_format_summary_table(result["Matches"]))  # type: ignore[arg-type]
        print()
        if args.output_path:
            out_path = Path(args.output_path)
            out_path.parent.mkdir(parents=True, exist_ok=True)
            out_path.write_text("\n".join(annotated_lines) + "\n", encoding="utf-8")
            print(f"Annotated report written to: {out_path}")
        else:
            print("=== ANNOTATED REPORT ===")
            for line in annotated_lines:
                print(line)

    if args.strict and result["MissingGlassPdb"]:
        return 3
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
