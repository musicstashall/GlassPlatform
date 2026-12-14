#!/usr/bin/env python3
"""Generate or verify Resources/catalog.json for GlassSettings online resources."""
from __future__ import annotations

import argparse
import hashlib
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
RESOURCES_DIR = ROOT / "Resources"
CATALOG_PATH = RESOURCES_DIR / "catalog.json"

SCHEMA_VERSION = 1
COLLECTIONS = ("GlassReflection", "ThemeMaterial", "AtlasTheme")
RASTER_EXTENSIONS = {".png", ".jpg", ".jpeg", ".bmp", ".webp"}
MAX_FILE_BYTES = 16 * 1024 * 1024  # 16 MiB safety cap per asset
MAX_SVG_BYTES = 256 * 1024  # Matches SvgReflectionRenderer.MaximumSourceBytes


def sha256_and_size(path: Path) -> tuple[str, int]:
    if path.is_symlink():
        raise ValueError(f"Symlink is not allowed in Resources: {path}")
    data = path.read_bytes()
    return hashlib.sha256(data).hexdigest(), len(data)


def validate_rel_path(rel_path: str) -> None:
    if not rel_path or rel_path.startswith("/") or "\\" in rel_path or ".." in rel_path.split("/"):
        raise ValueError(f"Unsafe relative path: {rel_path}")
    for segment in rel_path.split("/"):
        if not segment or segment in (".", "..") or segment.startswith("."):
            raise ValueError(f"Invalid path segment '{segment}' in {rel_path}")


def collect_items(resources_root: Path) -> list[dict]:
    if not resources_root.is_dir():
        raise ValueError(f"Resources directory missing: {resources_root}")

    for child in sorted(resources_root.iterdir()):
        if child.is_symlink():
            raise ValueError(f"Symlink is not allowed: {child}")
        if child.name == "catalog.json":
            continue
        if child.is_dir() and child.name in COLLECTIONS:
            continue
        raise ValueError(f"Unexpected entry in Resources/: {child.name}")

    items: list[dict] = []

    # 1. GlassReflection: Textured (*.png/raster), Pattern (*.svg), and optional flat Other files
    reflection_dir = resources_root / "GlassReflection"
    if reflection_dir.exists():
        for entry in sorted(reflection_dir.iterdir()):
            if entry.is_symlink():
                raise ValueError(f"Symlink is not allowed: {entry}")
            if entry.is_dir():
                if entry.name not in ("Textured", "Pattern"):
                    raise ValueError(f"Unexpected subdirectory in GlassReflection/: {entry.name}")
                continue
            ext = entry.suffix.lower()
            if ext not in RASTER_EXTENSIONS and ext != ".svg":
                raise ValueError(f"Unsupported file in GlassReflection/: {entry.name}")
            digest, size = sha256_and_size(entry)
            if size == 0 or size > MAX_FILE_BYTES:
                raise ValueError(f"Invalid file size for {entry}: {size}")
            rel = f"GlassReflection/{entry.name}"
            validate_rel_path(rel)
            items.append({
                "collection": "GlassReflection",
                "subCategory": "Other",
                "title": entry.stem,
                "primaryPath": rel,
                "files": [{"path": rel, "sha256": digest, "size": size}],
            })

        textured_dir = reflection_dir / "Textured"
        if textured_dir.exists():
            for entry in sorted(textured_dir.iterdir()):
                if entry.is_symlink() or not entry.is_file():
                    raise ValueError(f"Unexpected entry in GlassReflection/Textured/: {entry.name}")
                if entry.suffix.lower() not in RASTER_EXTENSIONS:
                    raise ValueError(f"Unsupported file in GlassReflection/Textured/: {entry.name}")
                digest, size = sha256_and_size(entry)
                if size == 0 or size > MAX_FILE_BYTES:
                    raise ValueError(f"Invalid file size for {entry}: {size}")
                rel = f"GlassReflection/Textured/{entry.name}"
                validate_rel_path(rel)
                items.append({
                    "collection": "GlassReflection",
                    "subCategory": "Textured",
                    "title": entry.stem,
                    "primaryPath": rel,
                    "files": [{"path": rel, "sha256": digest, "size": size}],
                })

        pattern_dir = reflection_dir / "Pattern"
        if pattern_dir.exists():
            for entry in sorted(pattern_dir.iterdir()):
                if entry.is_symlink() or not entry.is_file():
                    raise ValueError(f"Unexpected entry in GlassReflection/Pattern/: {entry.name}")
                if entry.suffix.lower() != ".svg":
                    raise ValueError(f"Only .svg files are allowed in GlassReflection/Pattern/: {entry.name}")
                digest, size = sha256_and_size(entry)
                if size == 0 or size > MAX_SVG_BYTES:
                    raise ValueError(f"Invalid SVG size for {entry}: {size}")
                rel = f"GlassReflection/Pattern/{entry.name}"
                validate_rel_path(rel)
                items.append({
                    "collection": "GlassReflection",
                    "subCategory": "Pattern",
                    "title": entry.stem,
                    "primaryPath": rel,
                    "files": [{"path": rel, "sha256": digest, "size": size}],
                })

    # 2. ThemeMaterial: raster files (optional folder)
    material_dir = resources_root / "ThemeMaterial"
    if material_dir.exists():
        for entry in sorted(material_dir.iterdir()):
            if entry.is_symlink() or not entry.is_file():
                raise ValueError(f"Unexpected entry in ThemeMaterial/: {entry.name}")
            if entry.suffix.lower() not in RASTER_EXTENSIONS:
                raise ValueError(f"Unsupported file in ThemeMaterial/: {entry.name}")
            digest, size = sha256_and_size(entry)
            if size == 0 or size > MAX_FILE_BYTES:
                raise ValueError(f"Invalid file size for {entry}: {size}")
            rel = f"ThemeMaterial/{entry.name}"
            validate_rel_path(rel)
            items.append({
                "collection": "ThemeMaterial",
                "subCategory": "",
                "title": entry.stem,
                "primaryPath": rel,
                "files": [{"path": rel, "sha256": digest, "size": size}],
            })

    # 3. AtlasTheme: atomic pairs of <name>.png + <name>.png.layout
    atlas_dir = resources_root / "AtlasTheme"
    if atlas_dir.exists():
        pngs: list[Path] = []
        layouts: set[str] = set()
        for entry in sorted(atlas_dir.iterdir()):
            if entry.is_symlink() or not entry.is_file():
                raise ValueError(f"Unexpected entry in AtlasTheme/: {entry.name}")
            lower = entry.name.lower()
            if lower.endswith(".png"):
                pngs.append(entry)
            elif lower.endswith(".png.layout"):
                layouts.add(entry.name)
            else:
                raise ValueError(f"Unsupported file in AtlasTheme/: {entry.name}")

        matched_layouts: set[str] = set()
        for png in pngs:
            expected_layout = png.name + ".layout"
            if expected_layout not in layouts:
                raise ValueError(f"Atlas PNG missing companion .layout: {png.name}")
            matched_layouts.add(expected_layout)
            layout_path = atlas_dir / expected_layout
            png_digest, png_size = sha256_and_size(png)
            layout_digest, layout_size = sha256_and_size(layout_path)
            if png_size == 0 or png_size > MAX_FILE_BYTES:
                raise ValueError(f"Invalid atlas PNG size for {png}: {png_size}")
            if layout_size == 0 or layout_size > 1024 * 1024:
                raise ValueError(f"Invalid atlas layout size for {layout_path}: {layout_size}")
            rel_png = f"AtlasTheme/{png.name}"
            rel_layout = f"AtlasTheme/{expected_layout}"
            validate_rel_path(rel_png)
            validate_rel_path(rel_layout)
            items.append({
                "collection": "AtlasTheme",
                "subCategory": "",
                "title": png.stem,
                "primaryPath": rel_png,
                "files": [
                    {"path": rel_png, "sha256": png_digest, "size": png_size},
                    {"path": rel_layout, "sha256": layout_digest, "size": layout_size},
                ],
            })

        orphan_layouts = sorted(layouts - matched_layouts)
        if orphan_layouts:
            raise ValueError(f"Orphan .png.layout files in AtlasTheme/: {', '.join(orphan_layouts)}")

    collection_order = {name: idx for idx, name in enumerate(COLLECTIONS)}
    sub_order = {"Textured": 0, "Pattern": 1, "Other": 2, "": 0}
    items.sort(key=lambda item: (
        collection_order[item["collection"]],
        sub_order.get(item["subCategory"], 99),
        item["primaryPath"].lower(),
    ))
    return items


def build_catalog(resources_root: Path = RESOURCES_DIR) -> dict:
    return {
        "schemaVersion": SCHEMA_VERSION,
        "collections": list(COLLECTIONS),
        "items": collect_items(resources_root),
    }


def render_catalog(catalog: dict) -> str:
    return json.dumps(catalog, indent=2, ensure_ascii=False) + "\n"


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="Verify Resources/catalog.json is up to date")
    args = parser.parse_args()

    expected = render_catalog(build_catalog(RESOURCES_DIR))
    if args.check:
        if not CATALOG_PATH.is_file():
            print(f"FAIL: {CATALOG_PATH} does not exist. Run contributing/generate_resources_catalog.py", file=sys.stderr)
            return 1
        actual = CATALOG_PATH.read_text(encoding="utf-8")
        if actual != expected:
            print(f"FAIL: {CATALOG_PATH} is out of date. Run contributing/generate_resources_catalog.py", file=sys.stderr)
            return 1
        print(f"PASS: Resources/catalog.json matches Resources/ ({len(json.loads(actual)['items'])} items)")
        return 0

    CATALOG_PATH.write_text(expected, encoding="utf-8", newline="\n")
    item_count = len(json.loads(expected)["items"])
    print(f"Generated {CATALOG_PATH} ({item_count} items)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
