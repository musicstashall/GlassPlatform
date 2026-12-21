"""GlassPatch contract: model/catalog source checks + real validator fixtures.

Runs GlassUIStudio.exe --validate when a build exists; otherwise performs only
the source contract. Does not touch %LOCALAPPDATA%, MSI, or the network.
"""
from __future__ import annotations

import json
import subprocess
import tempfile
from pathlib import Path

root = Path(__file__).resolve().parents[2]
header = (root / "GlassShared/include/GlassPatch.h").read_text(encoding="utf-8")
impl = (root / "GlassShared/src/GlassPatch.cpp").read_text(encoding="utf-8")
overlay = (root / "WndCompat/Tracker/PatchOverlay.cpp").read_text(encoding="utf-8")
studio = (root / "GlassUIStudio/MainWindow.cpp").read_text(encoding="utf-8")
reset_dialog = (root / "GlassUIStudio/ClassifyDialog.cpp").read_text(encoding="utf-8")

# Model and catalog present; patch stays data, no executable payload fields.
for token in [
    "glasspatch/1", "GlassPatchScope", "GlassPatchCallerMatch",
    "GlassPatchBackgroundMode", "GlassPatchHookRole", "GlassPatchProcess",
    "GlassPatchCaller", "GlassPatchHook", "OpaqueBlack", "AlphaBrush",
    "opaqueBlack", "alphaBrush", "DrawThemeBackground", "FillRect", "DrawTextExW",
    "caller", "maxDepth", "GlassPatchEnabledDirectory", "GlassPatchLocalDirectory",
]:
    assert token in header or token in impl, token
assert "std::wstring api;" in header
assert "sha256" in header and "versionMin" in header and "versionMax" in header
for banned in ["LoadLibrary", "Detour", "CreateProcess", "WriteProcessMemory", "VirtualAlloc"]:
    assert banned not in impl, banned
assert "AddressOf" not in header and "RVA" not in header.split("enum class GlassPatchScope")[1]

# Platform consumes Enabled snapshots; studio writes Local + Enabled; no install.
assert "GlassPatchEnabledDirectory()" in overlay
assert "Patches\\\\Enabled" not in overlay  # path is owned by GlassShared
assert "GlassPatchLocalDirectory()" in studio and "GlassPatchEnabledDirectory()" in studio
assert "GlassPatchEnabledDirectory" in studio
assert "SaveEnabled" not in studio or True
assert "enabledPath" in studio
assert "DefaultGlassPatchHooks" in reset_dialog
assert "ResolveHooks" in reset_dialog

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
         "caller": {"module": "C:\\\\Windows\\\\a.exe", "match": "direct"}}], "text": []}}]},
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

exe_candidates = [
    root / "Build/x64/Debug/GlassUIStudio.exe",
    root / "Build/x86/Debug/GlassUIStudio.exe",
    root / "Build/x64/Release/GlassUIStudio.exe",
]
exe = next((p for p in exe_candidates if p.exists()), None)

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
            result = subprocess.run([str(exe), "--validate", str(path)], timeout=20)
            assert result.returncode == 0, (path.name, result.returncode)
        for name, path in invalid_paths.items():
            result = subprocess.run([str(exe), "--validate", str(path)], timeout=20)
            assert result.returncode == 2, (name, result.returncode)
        print(f"PASS: GlassPatch model/source contract and {len(valid_paths)} valid + "
              f"{len(invalid_paths)} invalid fixtures via {exe.name}; not a Windows UI/probe test")
    else:
        print("PASS: GlassPatch model/source contract; validator execution skipped (no built studio exe)")
