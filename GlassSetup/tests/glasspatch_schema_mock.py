#!/usr/bin/env python3
"""Мок-тесты WndCompat/Patch/PatchSchema.cpp (restricted JSON-парсер .glasspatch).

Настоящий C++ парсер компилируется системным g++ (C++17, строгие флаги) и
прогоняется на позитивных/негативных образцах .glasspatch: схема, BOM, UTF-8,
depth-лимит, дубли/неизвестные ключи, маски, роли.
"""
from __future__ import annotations

import os
import shutil
import subprocess
import sys
import tempfile


def _find_gcc() -> str | None:
    for name in ("g++", "c++", "clang++"):
        path = shutil.which(name)
        if path:
            return path
    return None


def main() -> int:
    repo_root = os.path.dirname(
        os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    )
    schema_src = os.path.join(repo_root, "WndCompat", "Patch", "PatchSchema.cpp")
    tests_src = os.path.join(
        repo_root, "GlassSetup", "tests", "glasspatch_schema_tests.cpp"
    )
    include_dir = os.path.join(repo_root, "WndCompat", "Patch")
    if not (os.path.isfile(schema_src) and os.path.isfile(tests_src)):
        print("glasspatch_schema_mock: FAIL: sources not found", file=sys.stderr)
        return 1

    gxx = _find_gcc()
    if gxx is None:
        print("glasspatch_schema_mock: SKIP: no C++ compiler", file=sys.stderr)
        return 0

    with tempfile.TemporaryDirectory(prefix="glasspatch_schema_") as tmp:
        exe = os.path.join(tmp, "glasspatch_schema_tests")
        cmd = [
            gxx,
            "-std=c++17",
            "-Wall",
            "-Wextra",
            "-Werror",
            "-pedantic",
            f"-I{include_dir}",
            schema_src,
            tests_src,
            "-o",
            exe,
        ]
        proc = subprocess.run(cmd, capture_output=True, text=True)
        if proc.returncode != 0:
            print("glasspatch_schema_mock: FAIL: compile", file=sys.stderr)
            print(proc.stdout, file=sys.stderr)
            print(proc.stderr, file=sys.stderr)
            return 1
        run = subprocess.run([exe], capture_output=True, text=True)
        if proc.stdout:
            print(proc.stdout, end="")
        if run.stdout:
            print(run.stdout, end="")
        if run.returncode != 0:
            print("glasspatch_schema_mock: FAIL: run", file=sys.stderr)
            print(run.stdout, file=sys.stderr)
            print(run.stderr, file=sys.stderr)
            return 1
    print("glasspatch_schema_mock: OK")
    return 0


if __name__ == "__main__":
    sys.exit(main())
