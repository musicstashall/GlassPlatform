"""GlassPatch contract: model/catalog source checks + real validator fixtures.

Runs GlassUIStudio.exe --validate when the WinUI studio is built; otherwise only
performs source checks. Does not touch %LOCALAPPDATA%, network, or MSI.
"""
from __future__ import annotations

import json
import subprocess
import tempfile
from pathlib import Path

root = Path(__file__).resolve().parents[2]
header = (root / "GlassShared/include/GlassPatch.h").read_text(encoding="utf-8")
impl = (root / "GlassShared/src/GlassPatch.cpp").read_text(encoding="utf-8")
registry = (root / "WndCompat/Tracker/GlassPatchRegistry.cpp").read_text(encoding="utf-8")
classifier = (root / "WndCompat/Tracker/WindowClassifier.cpp").read_text(encoding="utf-8")
models = (root / "GlassUIStudio/Models/GlassPatchModels.cs").read_text(encoding="utf-8")
codec = (root / "GlassUIStudio/Services/PatchStore.cs").read_text(encoding="utf-8")
catalog = (root / "GlassUIStudio/Services/PatchCatalogClient.cs").read_text(encoding="utf-8")
probe = (root / "GlassUIStudio/Services/ProbeService.cs").read_text(encoding="utf-8")

for token in [
    "glasspatch/1", "GlassPatchScope", "GlassPatchCallerMatch", "GlassPatchBackgroundMode",
    "GlassPatchHookRole", "GlassPatchHookCatalog", "OpaqueBlack", "AlphaBrush", "opaqueBlack",
    "alphaBrush", "DrawThemeBackground", "DrawTextExW", "caller", "maxDepth", "sha256",
    "GlassPatchEnabledDirectory", "GlassPatchLocalDirectory", "GlassPatchCacheDirectory",
]:
    assert token in header or token in impl, token
for banned in ["LoadLibrary", "Detour", "CreateProcess", "WriteProcessMemory", "VirtualAlloc"]:
    assert banned not in impl, banned
assert "GlassShared::GlassPatchDocument" in registry
assert "GlassPatchRegistry::TryClassify" in classifier
assert "glasspatch-catalog/1" in catalog and "SHA-256" in catalog and "CatalogUrl" in catalog
assert "http://" not in catalog and "raw.githubusercontent.com" in catalog
assert "DownloadAndEnableAsync" in catalog and "EnabledPath" in catalog
assert "WS_EX_NOACTIVATE" in probe and "WH_MOUSE_LL" in probe and "WH_KEYBOARD_LL" in probe
assert "UpdateLayeredWindow" in probe and "RegisterHotKey" in probe
assert "DefaultHooks" in models and "glasspatch-catalog/1" not in models

VALID = {
    "schema": "glasspatch/1",
    "id": "ru.example.app.custom-button",
    "name": "Example App - CustomButton",
    "scope": "all",
    "process": None,
    "rules": [{
        "match": {"class": "XyzCustomButton", "match": "exact", "parentClass": None, "popup": False},
        "classify": {"role": "Control", "kind": "Button"},
        "hooks": {
            "background": [
                {"api": "uxtheme!DrawThemeBackground", "mode": "opaqueBlack",
                 "caller": {"module": "ExampleApp.exe", "match": "direct"}},
                {"api": "user32!FillRect", "mode": "alphaBrush",
                 "caller": {"module": "render.dll", "match": "stack", "maxDepth": 8}},
            ],
            "text": [
                {"api": "user32!DrawTextExW",
                 "caller": {"module": "ExampleApp.exe", "match": "direct"}},
            ],
        },
        "origin": "manual",
        "verified": True,
    }],
}

VALID_PROCESS = {
    "schema": "glasspatch/1",
    "id": "local.example.app",
    "name": "Local process patch",
    "description": "Process-scoped classification",
    "scope": "process",
    "process": {
        "exe": "ExampleApp.exe", "arch": "x64", "product": "Example App",
        "version": {"min": "2.0.0.0", "max": "2.9.9.9"},
        "sha256": "a" * 64,
    },
    "rules": [{
        "match": {"class": "XyzCustomButton", "match": "prefix", "parentClass": "MainFrm"},
        "classify": {"role": "Control", "kind": "Button"},
        "hooks": {"background": [], "text": []},
        "origin": "auto",
        "verified": False,
    }],
}

INVALID = {
    "unknown_api": {**VALID, "rules": [{**VALID["rules"][0], "hooks": {"background": [
        {"api": "evil!Exec", "mode": "opaqueBlack", "caller": {"module": "a.exe", "match": "direct"}}],
        "text": []}}]},
    "unsupported_mode": {**VALID, "rules": [{**VALID["rules"][0], "hooks": {"background": [
        {"api": "gdi32!PatBlt", "mode": "alphaBrush", "caller": {"module": "a.exe", "match": "direct"}}],
        "text": []}}]},
    "caller_path": {**VALID, "rules": [{**VALID["rules"][0], "hooks": {"background": [
        {"api": "user32!FillRect", "mode": "opaqueBlack",
         "caller": {"module": "C:\\Windows\\a.exe", "match": "direct"}}], "text": []}}]},
    "duplicate_hook": {**VALID, "rules": [{**VALID["rules"][0], "hooks": {"background": [
        {"api": "user32!FillRect", "mode": "opaqueBlack", "caller": {"module": "a.exe", "match": "direct"}},
        {"api": "user32!FillRect", "mode": "alphaBrush", "caller": {"module": "a.exe", "match": "direct"}}],
        "text": []}}]},
    "unknown_field": {**VALID, "install": True},
    "bad_schema": {**VALID, "schema": "glasspatch/2"},
    "bad_id": {**VALID, "id": "../escape"},
    "scope_process_with_null": {**VALID, "scope": "process", "process": None},
    "scope_all_with_process": {**VALID_PROCESS, "scope": "all"},
    "empty_rules": {**VALID, "rules": []},
    "bad_caller_stack_depth": {**VALID, "rules": [{**VALID["rules"][0], "hooks": {"background": [
        {"api": "user32!FillRect", "mode": "opaqueBlack",
         "caller": {"module": "a.exe", "match": "stack", "maxDepth": 33}}], "text": []}}]},
    "raw_address": {**VALID, "rules": [{**VALID["rules"][0], "hooks": {"background": [
        {"api": "user32!FillRect", "mode": "opaqueBlack", "address": "0x1234",
         "caller": {"module": "a.exe", "match": "direct"}}], "text": []}}]},
}

exe = next((p for p in [
    root / "Build/x64/Debug/GlassUIStudioUnpackaged/GlassUIStudio.exe",
    root / "Build/x86/Debug/GlassUIStudioUnpackaged/GlassUIStudio.exe",
    root / "Build/x64/Release/GlassUIStudioUnpackaged/GlassUIStudio.exe",
] if p.exists()), None)

with tempfile.TemporaryDirectory(prefix="glasspatch-test-") as tmp:
    tmpdir = Path(tmp)

    def write(name: str, payload: object) -> Path:
        path = tmpdir / f"{name}.glasspatch"
        path.write_text(json.dumps(payload, ensure_ascii=False), encoding="utf-8")
        return path

    valid_paths = [write("valid_all", VALID), write("valid_process", VALID_PROCESS)]
    invalid_paths = {name: write(name, payload) for name, payload in INVALID.items()}

    if exe is not None:
        for path in valid_paths:
            result = subprocess.run([str(exe), "--validate", str(path)], timeout=30)
            assert result.returncode == 0, (path.name, result.returncode)
        for name, path in invalid_paths.items():
            result = subprocess.run([str(exe), "--validate", str(path)], timeout=30)
            assert result.returncode == 2, (name, result.returncode)
        print(f"PASS: GlassPatch source contract and {len(valid_paths)} valid + "
              f"{len(invalid_paths)} invalid fixtures via {exe.name}; not a Windows UI/probe test")
    else:
        print("PASS: GlassPatch source contract; validator execution skipped (no built studio exe)")
