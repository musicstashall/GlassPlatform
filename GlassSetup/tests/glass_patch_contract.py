"""GlassPatch contract: model/catalog source checks + real validator fixtures.

Runs GlassUIStudio.exe --validate when the WinUI studio is built; otherwise only
performs source checks. Does not touch %LOCALAPPDATA%, network, or MSI.
"""
from __future__ import annotations

import json
import re
import subprocess
import tempfile
import xml.etree.ElementTree as ET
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
window_probe = (root / "GlassUIStudio/Services/WindowProbe.cs").read_text(encoding="utf-8")

for token in [
    "glasspatch/1", "GlassPatchScope", "GlassPatchCallerMatch", "GlassPatchBackgroundMode",
    "GlassPatchHookRole", "GlassPatchHookCatalog", "OpaqueBlack", "AlphaBrush", "opaqueBlack",
    "alphaBrush", "FillRect", "PatBlt", "ExtTextOutW", "DrawTextExW", "caller", "maxDepth", "sha256",
    "GlassPatchEnabledDirectory", "GlassPatchLocalDirectory", "GlassPatchCacheDirectory",
]:
    assert token in header or token in impl, token
for banned in ["LoadLibrary", "Detour", "CreateProcess", "WriteProcessMemory", "VirtualAlloc"]:
    assert banned not in impl, banned
assert "GlassShared::GlassPatchDocument" in registry
assert "GlassPatchRegistry::TryClassify" in classifier
patch_hooks = (root / "GlassCore/src/Hooks/PatchHooks.cpp").read_text(encoding="utf-8")
root_hooks = (root / "GlassCore/src/Hooks/RootWindowHooks.cpp").read_text(encoding="utf-8")
root_gdi = (root / "GlassCore/src/Hooks/RootGdiHooks.cpp").read_text(encoding="utf-8")
assert "GlassPatchProfile" not in impl and "GlassPatchProfile" not in header
assert 'Patches\\\\Enabled\\\\' in impl and 'CurrentPatchArch' in impl
assert 'string.Equals(doc.arch, platformArch' in registry or 'doc.arch' in registry
assert 'doc.arch' in patch_hooks
assert 'MatchesStudioArch' in probe and 'MatchesStudioArch' in window_probe and 'PatchPaths.Arch' in window_probe
trace_client = (root / "GlassUIStudio/Services/ProbeTraceClient.cs").read_text(encoding="utf-8")
assert 'architecture mismatch' in trace_client and 'GlassUIStudio.Probe' in trace_client
assert "GlassCore::PatchHooks::ResolveHooks" in root_hooks and "ApplyPatchHooks" in root_hooks
assert "ApplyPatchHooks(hRoot, cache)" in root_hooks
assert classifier.index("GlassPatchRegistry::TryClassify") < classifier.index("IsAtlWtlNoiseOrUnknown(cls)")
assert "OHK_FILLRECT" in patch_hooks and "OHK_EXTTEXTOUT" in patch_hooks and "OHK_DRAWTEXTEX" in patch_hooks
assert "GetActiveMode(hWnd, OHK_FILLRECT" in root_gdi and "GetActiveBackgroundMode" in root_gdi
assert "uxtheme!DrawThemeBackground" not in impl and "uxtheme!DrawThemeTextEx" in impl
assert "uxtheme!DrawThemeTextEx" in models and "OHK_DELPHI_DRAWTHEMETEXTEX" in patch_hooks
assert "DrawThemeTextEx" in (root / "GlassUIStudio.Probe/ProbeAgent.cpp").read_text(encoding="utf-8")
assert "glasspatch-catalog/1" in catalog and "SHA-256" in catalog and "CatalogUrl" in catalog
assert "http://" not in catalog and "raw.githubusercontent.com" in catalog
assert "DownloadAndEnableAsync" in catalog and "EnabledPath" in catalog
assert "WH_MOUSE_LL" in probe and "WH_KEYBOARD_LL" in probe
assert "UpdateLayeredWindow" in probe and "RegisterHotKey" in probe
assert "SetSystemCursor" in probe and "probe-reticle.cur" in probe
assert "ProbeState.Interact" in probe and "ProbeState.Aim" in probe
for banned in ["MenuItemFromPoint", "MN_GETHMENU", "MenuItemText", "IsMenu"]:
    assert banned not in probe and banned not in window_probe, banned
main_cs = (root / "GlassUIStudio/MainWindow.xaml.cs").read_text(encoding="utf-8")
assert "SetStudioNoActivate" not in main_cs
assert "DefaultHooks" in models and "glasspatch-catalog/1" not in models

# Localization: identical key sets in both .resw files and all literal T/F/Get keys present.
def load_resw(path: Path) -> dict[str, str]:
    tree = ET.parse(path)
    return {node.attrib["name"]: (node.findtext("value") or "") for node in tree.getroot().findall("data")}

res_en = load_resw(root / "GlassUIStudio/Strings/en-US/Resources.resw")
res_ru = load_resw(root / "GlassUIStudio/Strings/ru-RU/Resources.resw")
assert set(res_en) == set(res_ru), (set(res_en) ^ set(res_ru))
for table in (res_en, res_ru):
    for key, value in table.items():
        assert value.strip(), f"empty resource {key}"
used_keys = set(re.findall(r'\b(?:T|F|Get)\("([A-Za-z0-9_]+)"', main_cs))
used_keys |= set(re.findall(r'StudioResources\.(?:Get|Format)\("([A-Za-z0-9_]+)"', probe + catalog + main_cs))
used_keys |= {"Role_" + r for r in ["Root", "Popup", "Control", "Tray", "Special", "Ignored"]}
used_keys |= {"PatchState_Enabled", "PatchState_Disabled", "PatchState_Cached", "PatchState_NotDownloaded",
              "Scope_AllProcesses", "Scope_ThisProcess",
              "Inspector_AutoHint", "Inspector_ManualHint", "Probe_ReadyHotkey", "Probe_ReadyHudOnly",
              "Btn_Probe", "Btn_CancelProbe", "Btn_InteractMode", "Btn_AimMode"}
used_keys = {k for k in used_keys if not k.endswith("_")}
missing_en = sorted(k for k in used_keys if k not in res_en)
missing_ru = sorted(k for k in used_keys if k not in res_ru)
assert not missing_en and not missing_ru, (missing_en, missing_ru)
log_src = (root / "GlassUIStudio/Services/StudioLog.cs").read_text(encoding="utf-8")
assert "GlassPlatform.Log" in log_src and "MessageType::LogLine" in log_src or "LogLine" in log_src
assert "StudioLog.Info" in main_cs and "StudioLog.Info" in probe

VALID = {
    "schema": "glasspatch/1",
    "arch": "x64",
    "id": "ru.example.app.custom-button",
    "name": "Example App - CustomButton",
    "scope": "all",
    "process": None,
    "rules": [{
        "match": {"class": "XyzCustomButton", "match": "exact", "parentClass": None, "popup": False},
        "classify": {"role": "Control", "kind": "Button"},
        "hooks": {
            "background": [
                {"api": "user32!FillRect", "mode": "opaqueBlack",
                 "caller": {"module": "ExampleApp.exe", "match": "direct"}},
                {"api": "user32!FillRect", "mode": "alphaBrush",
                 "caller": {"module": "render.dll", "match": "stack", "maxDepth": 8}},
            ],
            "text": [
                {"api": "gdi32!ExtTextOutW",
                 "caller": {"module": "ExampleApp.exe", "match": "direct"}},
            ],
        },
        "origin": "manual",
        "verified": True,
    }],
}

VALID_PROCESS = {
    "schema": "glasspatch/1",
    "arch": "x64",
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
    "bad_arch": {**VALID, "arch": "arm64"},
    "missing_arch": {k: v for k, v in VALID.items() if k != "arch"},
    "process_arch_mismatch": {**VALID_PROCESS, "process": {**VALID_PROCESS["process"], "arch": "x86"}},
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
        l10n = subprocess.run([str(exe), "--l10n-check"], timeout=30)
        assert l10n.returncode == 0, ("l10n-check", l10n.returncode)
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
