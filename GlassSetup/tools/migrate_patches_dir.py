#!/usr/bin/env python3
"""Batch-migrate glasspatch/1 files in a directory to glasspatch/2.

Stage 7 of docs/plans/glassui-studio-refactor-plan.md. Each
``*.glasspatch`` / ``*.glasspatch.json`` file is converted with
``convert_glasspatch_v1_to_v2.py`` and written back in place; the
original is kept as ``<name>.v1.bak``. Files that are already
``glasspatch/2`` are skipped. Files with ``prefix`` rules (or any
converter error) are left untouched and reported for manual review.

Optionally regenerates the ``sha256``/``size`` of matching entries in
``Resources/Patches/catalog.json`` (``--catalog PATH``).

Usage:
    migrate_patches_dir.py DIRECTORY [--catalog CATALOG.json] [--dry-run]
"""

from __future__ import annotations

import argparse
import hashlib
import json
import shutil
import subprocess
import sys
from pathlib import Path

CONVERTER = Path(__file__).with_name("convert_glasspatch_v1_to_v2.py")


def is_v1(path: Path) -> bool:
    try:
        doc = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return False
    return isinstance(doc, dict) and doc.get("schema") == "glasspatch/1"


def migrate(path: Path, dry_run: bool) -> str:
    result = subprocess.run(
        [sys.executable, str(CONVERTER), str(path)],
        capture_output=True, text=True, timeout=30,
    )
    if result.returncode != 0:
        return "manual-review: " + (result.stderr.strip().splitlines() or ["converter failed"])[0]
    if dry_run:
        return "would-convert"
    backup = path.with_suffix(path.suffix + ".v1.bak")
    shutil.copyfile(path, backup)
    path.write_text(result.stdout, encoding="utf-8")
    return f"converted (backup {backup.name})"


def refresh_catalog(catalog_path: Path) -> None:
    data = json.loads(catalog_path.read_text(encoding="utf-8"))
    for item in data.get("items", []):
        file_path = catalog_path.parent / item.get("file", "")
        if not file_path.is_file():
            continue
        raw = file_path.read_bytes()
        item["sha256"] = hashlib.sha256(raw).hexdigest()
        item["size"] = len(raw)
    catalog_path.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--catalog", type=Path, default=None)
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args()

    if not args.directory.is_dir():
        print(f"not a directory: {args.directory}", file=sys.stderr)
        return 2

    files = sorted(
        p for p in args.directory.iterdir()
        if p.is_file() and (p.name.endswith(".glasspatch") or p.name.endswith(".glasspatch.json"))
    )
    failures = 0
    for path in files:
        if not is_v1(path):
            print(f"skip   {path.name} (already v2 or not a patch)")
            continue
        outcome = migrate(path, args.dry_run)
        print(f"{'ok    ' if outcome != 'would-convert' and not outcome.startswith('manual') else 'warn  '} {path.name}: {outcome}")
        if outcome.startswith("manual"):
            failures += 1

    if args.catalog and not args.dry_run:
        refresh_catalog(args.catalog)
        print(f"catalog refreshed: {args.catalog}")
    return 1 if failures else 0


if __name__ == "__main__":
    raise SystemExit(main())
