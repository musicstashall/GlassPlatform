#!/usr/bin/env python3
"""Portable layout and source checks for LogViewer's variable-length packets."""
from __future__ import annotations

import shutil
import subprocess
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def main() -> None:
    header = (ROOT / "LogViewer/LogPacket.h").read_text(encoding="utf-8")
    client = (ROOT / "LogViewer/LogClient.cpp").read_text(encoding="utf-8")
    server = (ROOT / "LogViewer/GlassLogServer.cpp").read_text(encoding="utf-8")
    month_cal = (ROOT / "WndCompat/Controls/MonthCalSubclass.cpp").read_text(encoding="utf-8")
    root = (ROOT / "WndCompat/Root/RootSubclass.cpp").read_text(encoding="utf-8")

    assert "text[]" not in header
    assert "static_assert(sizeof(LogPacket)" in header
    assert "src->text" not in client
    assert "packet->text" not in server
    assert "reinterpret_cast<const wchar_t*>(src + 1)" in client
    assert "e.text.assign(text," in client
    assert "memcpy(packet + 1," in server
    assert month_cal.count("static_cast<COLORREF>(MonthCal_GetColor") == 3
    assert "const LRESULT sent = SendMessageTimeoutW(" in root
    assert "const BOOL sent = SendMessageTimeoutW(" not in root

    compiler = shutil.which("g++") or shutil.which("clang++")
    assert compiler, "g++ or clang++ required"
    harness = r'''
#include <cstddef>
#include <cstdint>
#include "LogViewer/LogPacket.h"

static_assert(sizeof(LogPacket) == 4 * sizeof(std::uint32_t));
static_assert(offsetof(LogPacket, length) == 3 * sizeof(std::uint32_t));

int main()
{
    return 0;
}
'''
    with tempfile.TemporaryDirectory(prefix="GlassLogPacket-") as tmp:
        source = Path(tmp) / "layout.cpp"
        executable = Path(tmp) / "layout"
        source.write_text(harness, encoding="utf-8")
        subprocess.run(
            [compiler, "-std=c++20", "-Wall", "-Wextra", "-Werror", "-pedantic-errors",
             "-I", str(ROOT), str(source), "-o", str(executable)],
            check=True,
        )
        subprocess.run([str(executable)], check=True)

    print("PASS: LogPacket fixed-header layout, payload access, and warning fixes")


if __name__ == "__main__":
    main()
