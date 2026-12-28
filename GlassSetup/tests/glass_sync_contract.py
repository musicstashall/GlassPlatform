"""GlassSync contract: injected-DLL sources must not use STL sync primitives.

Code loaded into foreign processes (GlassCompat/GlassCore/WndCompat/
ExplorerCompat/TaskbarCompat/UICompat and the GlassShared static library
linked into them) must synchronize only through GlassSync.h (Win32
SRWLOCK / CONDITION_VARIABLE / INIT_ONCE). std::mutex & friends live in
msvcp140.dll, which the loader binds by name to whatever copy the host
process loaded first (e.g. CapCut's bundled 14.28) — layout mismatch
against our headers crashed mtx_do_lock (field report, Dec 2026).

GlassSync.h itself is exempt (its comments name the replaced types).
GlassSettings.Native and LogViewer (own-process binaries) were migrated
for uniformity and are covered by the same gate. The installer
(GlassSetup) remains exempt by design: short-lived own process.

Usage: python glass_sync_contract.py   (exit 0 = PASS)
"""
from __future__ import annotations

import sys
from pathlib import Path

root = Path(__file__).resolve().parents[2]

DIRS = [
    "WndCompat", "GlassCompat", "GlassCore", "ExplorerCompat",
    "TaskbarCompat", "UICompat", "GlassShared",
    "GlassSettings/Native", "LogViewer",
]
EXTS = {".cpp", ".h", ".hpp", ".inl"}
EXEMPT = {"GlassSync.h"}
FORBIDDEN = [
    "std::mutex", "std::recursive_mutex", "std::shared_mutex",
    "std::timed_mutex", "std::recursive_timed_mutex", "std::shared_timed_mutex",
    "std::lock_guard", "std::unique_lock", "std::shared_lock",
    "std::scoped_lock", "std::condition_variable", "std::condition_variable_any",
    "std::once_flag", "std::call_once",
]

hits: list[str] = []
scanned = 0
for d in DIRS:
    base = root / d
    for path in sorted(base.rglob("*")):
        if path.suffix.lower() not in EXTS or path.name in EXEMPT:
            continue
        if any(part in ("obj", "bin", "Build") for part in path.parts):
            continue
        scanned += 1
        text = path.read_text(encoding="utf-8", errors="surrogateescape")
        for token in FORBIDDEN:
            if token in text:
                rel = path.relative_to(root)
                for lineno, line in enumerate(text.splitlines(), 1):
                    if token in line:
                        hits.append(f"{rel}:{lineno}: {token}: {line.strip()[:100]}")

if hits:
    print("FAIL: STL sync primitives in injected-DLL sources (use GlassSync.h):")
    for h in hits:
        print("  " + h)
    sys.exit(1)

print(f"PASS: GlassSync contract; {scanned} source files in injected DLLs "
      f"free of STL sync primitives")
