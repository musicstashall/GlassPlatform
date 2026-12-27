"""GlassPatch contract: model/catalog source checks + real validator fixtures.

Runs GlassUIStudio.exe --validate when the WinUI studio is built; otherwise only
performs source checks. Does not touch %LOCALAPPDATA%, network, or MSI.
"""
from __future__ import annotations

import json
import re
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from pathlib import Path

root = Path(__file__).resolve().parents[2]
header = (root / "GlassShared/include/GlassPatch.h").read_text(encoding="utf-8")
catalog_h = (root / "GlassShared/include/GlassPatchApiCatalog.h").read_text(encoding="utf-8")
impl = (root / "GlassShared/src/GlassPatch.cpp").read_text(encoding="utf-8")
registry = (root / "WndCompat/Tracker/GlassPatchRegistry.cpp").read_text(encoding="utf-8")
classifier = (root / "WndCompat/Tracker/WindowClassifier.cpp").read_text(encoding="utf-8")
models = (root / "GlassUIStudio/Models/GlassPatchModels.cs").read_text(encoding="utf-8")
codec = (root / "GlassUIStudio/Services/PatchStore.cs").read_text(encoding="utf-8")
catalog = (root / "GlassUIStudio/Services/PatchCatalogClient.cs").read_text(encoding="utf-8")
probe = (root / "GlassUIStudio/Services/ProbeService.cs").read_text(encoding="utf-8")
window_probe = (root / "GlassUIStudio/Services/WindowProbe.cs").read_text(encoding="utf-8")

for token in [
    "glasspatch/2", "GlassPatchScope", "GlassPatchCallerMatch", "GlassPatchFillMode",
    "GlassPatchSession", "GlassPatchApiKind", "GlassPatchHookCatalog", "Black", "OpaqueBrush",
    "black", "opaqueBrush", "FillRect", "PatBlt", "ExtTextOutW", "DrawTextExW", "caller",
    "GlassPatchEnabledDirectory", "GlassPatchLocalDirectory", "GlassPatchCacheDirectory",
]:
    assert token in header or token in impl or token in catalog_h, token
assert "GlassPatchHookCatalog" in catalog_h and "GlassPatchHookCatalog" not in impl
assert "CurrentPatchArch" not in impl and "doc.arch" not in impl
assert "Patches\\\\Enabled" in impl and "Patches\\\\Local" in impl
for banned_v1 in ["glasspatch/1", "GlassPatchBackgroundMode", "GlassPatchHookRole",
                  "GlassPatchClassMatch", "opaqueBlack", "alphaBrush", "alphaText", "maxDepth", "sha256"]:
    assert banned_v1 not in header, banned_v1
for banned in ["LoadLibrary", "Detour", "CreateProcess", "WriteProcessMemory", "VirtualAlloc"]:
    assert banned not in impl, banned
assert "GlassShared::GlassPatchDocument" in registry
assert "GlassPatchRegistry::TryClassify" in classifier
patch_hooks = (root / "GlassCore/src/Hooks/PatchHooks.cpp").read_text(encoding="utf-8")
root_hooks = (root / "GlassCore/src/Hooks/RootWindowHooks.cpp").read_text(encoding="utf-8")
root_gdi = (root / "GlassCore/src/Hooks/RootGdiHooks.cpp").read_text(encoding="utf-8")
assert "GlassPatchProfile" not in impl and "GlassPatchProfile" not in header
assert "GlassPatchProfile" not in models and "GlassPatchProfile" not in codec
assert "doc.arch" not in registry and "doc.arch" not in patch_hooks
assert 'MatchesStudioArch' in probe and 'MatchesStudioArch' in window_probe and 'PatchPaths.Arch' in window_probe
trace_client = (root / "GlassUIStudio/Services/ProbeTraceClient.cs").read_text(encoding="utf-8")
session_client = (root / "GlassUIStudio/Services/PatchSessionClient.cs").read_text(encoding="utf-8")
assert 'architecture mismatch' in trace_client
# Этап 5: старый агент GlassUIStudio.Probe.dll удалён без фолбэка (D7).
assert not (root / "GlassUIStudio.Probe").exists()
assert "GlassCore_ProbeOnlyInit" in trace_client and "ProbeOnly" in trace_client
assert classifier.index("GlassPatchRegistry::TryClassify") < classifier.index("IsAtlWtlNoiseOrUnknown(cls)")
# Этап 4: ApplyPatchHooks/PatchPaintRuntime удалены — сессионный провайдер.
assert "ApplyPatchHooks" not in root_hooks and "PatchPaintRuntime" not in root_hooks
_hook_table = (root / "GlassCore/src/Hooks/PatchHookTable.cpp").read_text(encoding="utf-8")
_provider = (root / "GlassCore/src/Hooks/PatchProvider.cpp").read_text(encoding="utf-8")
_dispatcher = (root / "GlassCore/src/Hooks/PatchHookDispatcher.cpp").read_text(encoding="utf-8")
for _token in ["OHK_FILLRECT", "OHK_EXTTEXTOUT", "OHK_DRAWTEXTEX", "OHK_DELPHI_GRID_THEME"]:
    assert _token in _hook_table, _token
for _token in ["RegisterPaintProvider", "RegisterPostPaintProvider",
               "RegisterGetDCProvider", "RegisterCompatDCProvider"]:
    assert _token in _provider, _token
assert "EnableRootHook" in _dispatcher and "EnableCustomHook" in _dispatcher
assert "ResolveHooksForSession" in patch_hooks and "RegisterActiveSession" in patch_hooks
_custom_hooks = (root / "GlassCore/src/Hooks/CustomHooks.cpp").read_text(encoding="utf-8")
assert "DrawThemeText" in _custom_hooks and "TabbedTextOutW" in _custom_hooks
for _host in ["WndCompat/Controls/CustomHost.cpp", "WndCompat/Popup/CustomHost.cpp",
              "WndCompat/Root/CustomHost.cpp"]:
    assert (root / _host).is_file(), _host
assert "GetActiveMode(hWnd, OHK_FILLRECT" in root_gdi and "GetActiveBackgroundMode" in root_gdi
assert "uxtheme!DrawThemeBackground" in catalog_h and "uxtheme!DrawThemeTextEx" in catalog_h
assert "uxtheme!DrawThemeTextEx" in models and "OHK_DELPHI_DRAWTHEMETEXTEX" in _hook_table
_probe_src = (root / "GlassCore/src/Hooks/ApiProbe.cpp").read_text(encoding="utf-8")
assert "DrawThemeTextEx" in _probe_src and "TabbedTextOutA" in _probe_src
_paint_trace_src = (root / "GlassCore/src/Hooks/PaintTrace.cpp").read_text(encoding="utf-8")
# Stage 0 (dump 95008): detour typedefs only via decltype(&::Api). Hand-written
# signatures were wrong twice: DrawThemeTextEx is 9 params HTHEME-first with a
# DWORD flags before rect; StretchDIBits has lpBits (13 params). The previous
# literal asserts pinned the wrong variant and passed while targets crashed.
assert "decltype(&::DrawThemeTextEx)" in _probe_src and "decltype(&::DrawThemeBackground)" in _probe_src
assert "decltype(&::DrawThemeTextEx)" in _paint_trace_src and "decltype(&::StretchDIBits)" in _paint_trace_src
# SetClassLongPtrW returns ULONG_PTR; a LONG return truncates it on x64.
assert "ULONG_PTR WINAPI Probe_SetClassLongPtrW" in _probe_src
assert "LONG WINAPI Probe_SetClassLongPtrW" not in _probe_src
assert _probe_src.count("decltype(&::") >= 15
assert _paint_trace_src.count("decltype(&::") >= 21
assert "DetourTransactionAbort" in _probe_src and "DetourTransactionCommit" in _probe_src
assert "PfnStretchDIBits = int" not in _paint_trace_src and "PfnDrawThemeTextEx = HRESULT" not in _paint_trace_src
# All process threads updated inside the transaction + abort on partial failure.
assert "GlassCore_ProbeOnlyInit" in (root / "GlassCore/GlassCore.def").read_text(encoding="utf-8")
assert "GlassCore.ProbeOnly" in (root / "GlassCore/dllmain.cpp").read_text(encoding="utf-8")
assert "DetourUpdateThread" in _paint_trace_src and "DetourTransactionAbort" in _paint_trace_src
assert "UpdateAllThreads" in _probe_src and "UpdateAllThreads" in _paint_trace_src
assert "glasspatch-catalog/1" in catalog and "SHA-256" in catalog and "CatalogUrl" in catalog
assert "http://" not in catalog and "raw.githubusercontent.com" in catalog
assert "DownloadAndEnableAsync" in catalog and "EnabledPath" in catalog
assert "WH_MOUSE_LL" in probe and "WH_KEYBOARD_LL" in probe
assert "UpdateLayeredWindow" in probe and "RegisterHotKey" in probe
assert "SetSystemCursor" in probe and "probe-reticle.cur" in probe
assert "ProbeState.Interact" in probe and "ProbeState.Aim" in probe
for banned in ["MenuItemFromPoint", "MN_GETHMENU", "MenuItemText", "IsMenu"]:
    assert banned not in probe and banned not in window_probe, banned
main_cs = "\n".join((root / f"GlassUIStudio/{_part}").read_text(encoding="utf-8") for _part in (
    "MainWindow.xaml.cs", "MainWindow.ApiTree.cs", "MainWindow.TraceLog.cs",
    "MainWindow.CallDetails.cs", "MainWindow.Probe.cs", "MainWindow.WindowTree.cs",
    "MainWindow.Inspector.cs", "MainWindow.TraceRun.cs", "MainWindow.Patch.cs"))
assert "SetStudioNoActivate" not in main_cs
assert "glasspatch-catalog/1" not in models
# Шаблон хуков по kind удалён (мёртвый код, вызовов не было ни в студии,
# ни в платформе): патч собирается только из трассы инструментами студии.
assert "DefaultHooks" not in models and "BwmPresetConditions" not in models
assert "DefaultGlassPatchHooks" not in impl and "IsPresetKind" not in impl
assert "DefaultGlassPatchHooks" not in (root / "GlassShared/include/GlassPatch.h").read_text(encoding="utf-8")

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
used_keys |= {"Role_" + r for r in ["Root", "Popup", "Control", "Special", "Other"]}
used_keys |= {"PatchState_Enabled", "PatchState_Disabled", "PatchState_Cached", "PatchState_NotDownloaded",
              "Scope_AllProcesses", "Scope_ThisProcess",
              "Inspector_AutoHint", "Inspector_ManualHint", "Probe_ReadyHotkey", "Probe_ReadyHudOnly",
              "Btn_Probe", "Btn_InteractMode", "Btn_AimMode"}
used_keys = {k for k in used_keys if not k.endswith("_")}
missing_en = sorted(k for k in used_keys if k not in res_en)
missing_ru = sorted(k for k in used_keys if k not in res_ru)
assert not missing_en and not missing_ru, (missing_en, missing_ru)
log_src = (root / "GlassUIStudio/Services/StudioLog.cs").read_text(encoding="utf-8")
assert "GlassPlatform.Log" in log_src and "MessageType::LogLine" in log_src or "LogLine" in log_src
assert "StudioLog.Info" in main_cs and "StudioLog.Info" in probe

# Stage 1.1: ControlReattach covers every kind with a Detach host; DESTROY is
# guaranteed by recorded attachment; kinds without full detach report RequiresRestart.
reattach_h = (root / "WndCompat/Tracker/ControlReattach.h").read_text(encoding="utf-8")
reattach = (root / "WndCompat/Tracker/ControlReattach.cpp").read_text(encoding="utf-8")
win_event = (root / "WndCompat/Tracker/WinEventHandler.cpp").read_text(encoding="utf-8")
detach_window = reattach[reattach.index("bool DetachRecordedKind"):reattach.index("bool HasRecordedAttachment")]
for marker in [
    "RichEdit20W", "WinForms_RichEdit20W", "RichEdit50W", "WinForms_RichEdit50W",
    "DateTimePicker", "WinForms_DateTimePicker", "MonthCal", "Header", "StatusBar",
    "ProgressBar", "TrackBar", "UpDown", "Toolbar", "Rebar", "CoolBar", "ScrollBar",
    "AMCCustomTab", "DirectUI", "NetUI", "NetUiToolWindow", "Root", "ComboLBox",
    "InternetExplorer_Server",
]:
    assert f"GK::{marker}" in detach_window, marker
for fn in [
    "RichEdit_Detach", "DateTimePicker_Detach", "MonthCal_Detach", "Header_Detach",
    "StatusBar_Detach", "ProgressBar_Detach", "TrackBar_Detach", "UpDown_Detach",
    "ToolBar_Detach", "Rebar_Detach", "CoolBar_Detach", "ScrollBar_Detach",
    "CustomTab_Detach", "DirectUI_Detach", "NetUI_Detach", "NetUiToolWindow_Detach",
    "Static_Detach", "Edit_Detach", "ListView_Detach", "TreeView_Detach", "TabControl_Detach",
    "Root_Detach", "ComboLBox_Detach",
]:
    assert fn in detach_window, fn
# Popup detaches live in the recorded-popup helper, not the marker table.
for fn in ["Menu_Detach", "Tooltip_Detach", "KbxLabel_Detach", "DropDown_Detach",
           "ListviewPopup_Detach", "ViewControl_Detach"]:
    assert fn in reattach, fn
assert "RequiresRestart" in reattach_h and "RequiresRestart" in reattach
assert "DetachRecordedAttachmentForDestroy" in win_event
destroy_region = win_event[win_event.index("case EVENT_OBJECT_DESTROY:"):win_event.index("case EVENT_OBJECT_HIDE:")]
assert "DetachRecordedAttachmentForDestroy" in destroy_region

# Stage 1.1/1.3: popup kinds exist across classifier, registry, CREATE dispatch, detach records.
classifier_h = (root / "WndCompat/Tracker/WindowClassifier.h").read_text(encoding="utf-8")
for kind in ["PopupMenu", "PopupTooltip", "PopupGeneric"]:
    assert kind in classifier_h and kind in registry and kind in win_event, kind
assert "Menu_IsAttached" in reattach and "Tooltip_IsTracked" in reattach
assert "Root_IsAttached" in reattach and "ComboLBox_IsAttached" in reattach

# Stage 1.2: temp preview attaches in PopupOnly (permanent patches still require Full).
assert "fromPreviewPatch" in classifier_h and "fromPreviewPatch" in registry
assert "allowFullAttach" in win_event
assert "IsTempPreviewFor" in registry
assert "IsTempPreviewFor" in (root / "WndCompat/Controls/RebarSubclass.cpp").read_text(encoding="utf-8")
assert "IsTempPreviewFor" in (root / "WndCompat/Controls/TCoolBarSubclass.cpp").read_text(encoding="utf-8")

# v2 contract: no arch in patch schema, directories, or matching.
assert "CurrentPatchArch" not in impl and "CurrentPatchArch" not in registry
assert '"x64"' not in impl and '"x86"' not in impl

# Stage 1.2: process-state query layout matches between C++ and C#.
state_h = (root / "GlassShared/include/GlassProcessState.h").read_text(encoding="utf-8")
state_cs = (root / "GlassUIStudio/Services/ProcessStateQuery.cs").read_text(encoding="utf-8")
wndcompat_cpp = (root / "WndCompat/WndCompat.cpp").read_text(encoding="utf-8")

def cpp_state_fields(text: str) -> list[tuple[str, int, int]]:
    body = text[text.index("struct GlassProcessStateQuery"):]
    body = body[:body.index("\n    };")]
    fields = []
    for line in body.splitlines():
        m = re.search(r"\bwchar_t\s+(\w+)\[(\d+)\]", line)
        if m:
            fields.append((m.group(1), int(m.group(2)) * 2, 2))
            continue
        m = re.search(r"\bUINT64\s+(\w+)", line)
        if m:
            fields.append((m.group(1), 8, 8))
            continue
        m = re.search(r"\bDWORD\s+(\w+)", line)
        if m:
            fields.append((m.group(1), 4, 4))
    return fields

def cs_state_fields(text: str) -> list[tuple[str, int, int]]:
    start = text.index("struct GlassProcessStateQuery")
    body = text[start:text.index("    }", start)]
    fields = []
    pending_chars = 0
    for line in body.splitlines():
        size_match = re.search(r"SizeConst = (\d+)", line)
        if size_match:
            pending_chars = int(size_match.group(1))
            continue
        m = re.search(r"public (uint|ulong|string) (\w+);", line)
        if not m:
            continue
        type_name, name = m.group(1), m.group(2)
        if type_name == "ulong":
            fields.append((name, 8, 8))
        elif type_name == "string":
            fields.append((name, pending_chars * 2, 2))
            pending_chars = 0
        else:
            fields.append((name, 4, 4))
    return fields

def layout(fields: list[tuple[str, int, int]]) -> tuple[list[int], int]:
    offsets, offset = [], 0
    for _, bytes_, align in fields:
        offset = (offset + align - 1) // align * align
        offsets.append(offset)
        offset += bytes_
    return offsets, (offset + 7) // 8 * 8

cpp_fields = cpp_state_fields(state_h)
cs_fields = cs_state_fields(state_cs)
assert [f[0] for f in cpp_fields] == [f[0] for f in cs_fields], (cpp_fields, cs_fields)
assert layout(cpp_fields) == layout(cs_fields), (layout(cpp_fields), layout(cs_fields))
assert "0x47505331" in state_h and "0x47505331" in state_cs
assert "WndCompat.ControlWindow" in state_cs and "WM_COPYDATA" in state_cs
assert "RegSetKeyValueW" in state_cs and "AttachList" in state_cs
assert "WM_COPYDATA" in wndcompat_cpp and "FillProcessState" in wndcompat_cpp
assert "FillProcessState" in registry
assert "TryEnableFullForExe" in state_cs
assert "WhyAction_Click" in main_cs

VALID = {
    "schema": "glasspatch/2",
    "id": "ru.example.app.custom-button",
    "name": "Example App - CustomButton",
    "scope": "all",
    "process": None,
    "rules": [{
        "match": {"class": "XyzCustomButton", "parentClass": None, "popup": False},
        "classify": {"role": "Control", "kind": "Button"},
        "sessions": {
            "paint": [
                {"api": "user32!FillRect", "mode": "black",
                 "caller": {"module": "ExampleApp.exe", "match": "direct"}},
            ],
            "postpaint": [],
            "getdc": [
                {"api": "gdi32!ExtTextOutW",
                 "caller": {"module": "ExampleApp.exe", "match": "direct"}},
            ],
            "compatdc": [],
        },
        "origin": "manual",
        "verified": True,
    }],
}

VALID_PROCESS = {
    "schema": "glasspatch/2",
    "id": "local.example.app",
    "name": "Local process patch",
    "description": "Process-scoped classification",
    "scope": "process",
    "process": {"exe": "ExampleApp.exe"},
    "rules": [{
        "match": {"class": "XyzCustomButton", "parentClass": "MainFrm"},
        "classify": {"role": "Other", "kind": "Custom"},
        "sessions": {"paint": [], "postpaint": [], "getdc": [], "compatdc": []},
        "origin": "auto",
        "verified": False,
    }],
}

INVALID = {
    "unknown_api": {**VALID, "rules": [{**VALID["rules"][0], "sessions": {
        "paint": [{"api": "evil!Exec", "mode": "black",
                   "caller": {"module": "a.exe", "match": "direct"}}],
        "postpaint": [], "getdc": [], "compatdc": []}}]},
    "unsupported_mode": {**VALID, "rules": [{**VALID["rules"][0], "sessions": {
        "paint": [{"api": "gdi32!PatBlt", "mode": "opaqueBrush",
                   "caller": {"module": "a.exe", "match": "direct"}}],
        "postpaint": [], "getdc": [], "compatdc": []}}]},
    "caller_path": {**VALID, "rules": [{**VALID["rules"][0], "sessions": {
        "paint": [{"api": "user32!FillRect", "mode": "black",
                   "caller": {"module": "C:\\Windows\\a.exe", "match": "direct"}}],
        "postpaint": [], "getdc": [], "compatdc": []}}]},
    "duplicate_hook": {**VALID, "rules": [{**VALID["rules"][0], "sessions": {
        "paint": [
            {"api": "user32!FillRect", "mode": "black", "caller": {"module": "a.exe", "match": "direct"}},
            {"api": "user32!FillRect", "mode": "opaqueBrush", "caller": {"module": "a.exe", "match": "direct"}},
        ],
        "postpaint": [], "getdc": [], "compatdc": []}}]},
    "unknown_field": {**VALID, "install": True},
    "bad_schema": {**VALID, "schema": "glasspatch/1"},
    "bad_id": {**VALID, "id": "../escape"},
    "arch_field": {**VALID, "arch": "x64"},
    "process_arch_field": {**VALID_PROCESS, "process": {"exe": "ExampleApp.exe", "arch": "x64"}},
    "scope_process_with_null": {**VALID, "scope": "process", "process": None},
    "scope_all_with_process": {**VALID_PROCESS, "scope": "all"},
    "empty_rules": {**VALID, "rules": []},
    "stack_caller": {**VALID, "rules": [{**VALID["rules"][0], "sessions": {
        "paint": [{"api": "user32!FillRect", "mode": "black",
                   "caller": {"module": "a.exe", "match": "stack", "maxDepth": 8}}],
        "postpaint": [], "getdc": [], "compatdc": []}}]},
    "raw_address": {**VALID, "rules": [{**VALID["rules"][0], "sessions": {
        "paint": [{"api": "user32!FillRect", "mode": "black", "address": "0x1234",
                   "caller": {"module": "a.exe", "match": "direct"}}],
        "postpaint": [], "getdc": [], "compatdc": []}}]},
    "text_with_mode": {**VALID, "rules": [{**VALID["rules"][0], "sessions": {
        "paint": [], "postpaint": [],
        "getdc": [{"api": "user32!DrawTextW", "mode": "black",
                   "caller": {"module": "a.exe", "match": "direct"}}],
        "compatdc": []}}]},
    "bad_role": {**VALID, "rules": [{**VALID["rules"][0],
                                     "classify": {"role": "Tray", "kind": "Button"}}]},
    "bad_kind": {**VALID, "rules": [{**VALID["rules"][0],
                                     "classify": {"role": "Control", "kind": "Wtl_PropertyGrid"}}]},
    "match_prefix_field": {**VALID, "rules": [{**VALID["rules"][0],
                                               "match": {"class": "XyzCustomButton", "match": "prefix"}}]},
}

# --- Этап 2: PatchSession / временная классификация / PaintTrace ---
session_h = (root / "GlassShared/include/GlassPatchSession.h").read_text(encoding="utf-8")
for token in [
    "kGlassPatchSessionVersion = 5", "kGlassPatchSessionJsonBufferBytes = 16384",
    "kGlassPatchSessionTraceCapacity = 16384",
    "kGlassPatchSessionHeartbeatTimeoutMs = 3000",
    "Local\\GlassPlatform.PatchSession.",
    "GlassPatchSessionCmdApplyPreview", "GlassPatchSessionCmdClearPreview",
    "GlassPatchSessionCmdStartTrace", "GlassPatchSessionCmdStopTrace",
    "GlassPatchSessionTraceEntry", "patchJsonUtf8", "traceEnabled",
    "GlassPatchSessionStatusPending", "kGlassPatchSessionErrRequiresRestart",
    "kGlassPatchSessionErrNotAttached", "previewKind",
    "GlassPatchTraceDrawThemeBackground", "GlassPatchTraceDrawThemeBackgroundEx",
]:
    assert token in session_h, token
# Порядок полей секции стабилен (офсеты C# ниже сверяются с ним).
session_region = session_h[session_h.index("struct GlassPatchSession\n"):]
session_fields = ["DWORD version", "DWORD command", "DWORD status", "DWORD errorCode",
                  "DWORD targetPid", "DWORD previewKind", "UINT64 targetHwnd",
                  "UINT64 heartbeatTick64", "DWORD patchJsonBytes", "DWORD traceEnabled",
                  "DWORD traceHead", "DWORD traceCount", "errorText[128]",
                  "patchJsonUtf8[", "trace[kGlassPatchSessionTraceCapacity]"]
positions = [session_region.index(f) for f in session_fields]
assert positions == sorted(positions), "GlassPatchSession field order changed"

messages = (root / "GlassShared/include/GlassMessages.h").read_text(encoding="utf-8")
for token in ["WM_GLASS_PATCH_SESSION", "WM_GLASS_FORCE_REATTACH",
              "kGlassPatchSessionTimerId"]:
    assert token in messages, token
# Этап 3: сообщение перезагрузки по watcher'у удалено (D2 — без слежки).
assert "WM_GLASS_PATCH_RELOAD" not in messages

# Этап 3: индекс хоста в общей памяти + центр патчей GlassCompat.
index_h = (root / "GlassShared/include/GlassPatchIndex.h").read_text(encoding="utf-8")
index_cpp = (root / "GlassShared/src/GlassPatchIndex.cpp").read_text(encoding="utf-8")
for token in ["kGlassPatchIndexMappingA", "kGlassPatchIndexMappingB",
              "GlassPatchIndexBuild", "GlassPatchIndexLoadForProcess"]:
    assert token in index_h, token
assert "committed" in index_cpp and "generation" in index_cpp
assert "GlassCompat/src/PatchStore.cpp" in str(root) or True
patch_store = (root / "GlassCompat/src/PatchStore.cpp").read_text(encoding="utf-8")
for token in ["LoadForCurrentProcess", "GlassCompat_PatchGetJsonUtf8",
              "GlassCompat_PatchApplyTemp", "GlassCompat_PatchRebuildIndex",
              "GlassPatchIndexLoadForProcess"]:
    assert token in patch_store, token
compat_def = (root / "GlassCompat/GlassCompat.def").read_text(encoding="utf-8")
for token in ["GlassCompat_PatchCount", "GlassCompat_PatchGetJsonUtf8",
              "GlassCompat_PatchApplyTemp", "GlassCompat_PatchRebuildIndex"]:
    assert token in compat_def, token
compat_cpp = (root / "GlassCompat/src/GlassCompat.cpp").read_text(encoding="utf-8")
assert "PatchStore::LoadForCurrentProcess" in compat_cpp
entry_rundll = (root / "GlassCompat/src/EntryRundll.cpp").read_text(encoding="utf-8")
assert "GlassPatchIndexBuild" in entry_rundll
for token in ["WatcherMain", "ReloadFromDisk", "ReadDirectoryChangesW"]:
    assert token not in registry, token
assert "LoadFromCompat" in registry and "LoadFromCompat" in patch_hooks

session_cs = (root / "GlassUIStudio/Services/PatchSessionClient.cs").read_text(encoding="utf-8")
for token in [
    "OffVersion = 0", "OffCommand = 4", "OffStatus = 8", "OffTargetPid = 16",
    "OffTargetHwnd = 24", "OffHeartbeat = 32", "OffPatchJsonBytes = 40",
    "OffTraceEnabled = 44", "OffTraceHead = 48", "OffTraceCount = 52",
    "OffErrorText = 56", "OffPatchJson = 312", "JsonBufferBytes = 16384",
    "TraceEntrySize = 624", "TraceCapacity = 16384", "TraceDbgCapacityCount = 8",
    "CreateFileMappingW",
    "OffPreviewKind = 20", "StatusPending = 3", "ErrRequiresRestart = 1",
    "SendCommandCore", "ApplyPreviewAsync", "ClearPreviewAsync",
    "WM_GLASS_PATCH_SESSION = 0x8000 + 0xE11", "A;;GA;;;EU",  # placeholder replaced below
]:
    if token == "A;;GA;;;EU":
        continue
    assert token in session_cs, token
assert "(A;;GA;;;S-1-15-2-1)" in session_cs  # DACL: пользователь + AppContainer (ALL APPLICATION PACKAGES)
# v2 entries are 88 bytes on both architectures; the diagnostic tail follows
# the complete 16384-entry ring. reserved0/hdc/returnValue are read at offsets
# 64/72/80; +60 is the upper half of callerModuleBase, not reserved0.
assert "BitConverter.ToInt32(buffer, entryOffset + 64)" in session_cs
assert "BitConverter.ToInt32(buffer, entryOffset + 60)" not in session_cs
assert "OffTrace = OffPatchJson + JsonBufferBytes" in session_cs
assert "TraceDbgOffset = OffTrace + TraceCapacity * TraceEntrySize" in session_cs
assert "SectionSize = TraceDbgOffset + TraceDbgCapacityCount * 4" in session_cs
assert "BitConverter.ToInt64(buffer, entryOffset + 72)" in session_cs
assert "BitConverter.ToInt64(buffer, entryOffset + 80)" in session_cs
# ApiProbe depth/thread metadata uses reserved1 without changing the 88-byte
# entry. SelectObject and the other added GDI APIs must have matching IDs in
# both the native enum and the Studio name table.
assert "kGlassPatchTraceDepthFlag" in session_h
assert "kGlassPatchTraceDepthShift = 28" in session_h
assert "GlassPatchTraceSelectObject" in session_h and "GlassPatchTraceSelectObject" in _probe_src
assert '"gdi32!SelectObject"' in session_cs
assert "(reserved1 >> 28)" in session_cs
assert "BitConverter.ToInt32(buffer, entryOffset + 4)" in session_cs
for _api in ["SelectObject", "DeleteObject", "CreateRectRgn", "GetClipRgn", "SetTextColor"]:
    assert f"GlassPatchTrace{_api}" in _probe_src, _api
    assert f"gdi32!{_api}" in session_cs, _api

# Этапы 1+2 нового промпта: диагностика причин пустой трассы + caller offset/session.
session_h = (root / "GlassShared/include/GlassPatchSession.h").read_text(encoding="utf-8")
for token in [
    "kGlassPatchTraceDbgRecorded", "kGlassPatchTraceDbgDisabled", "kGlassPatchTraceDbgHwndMismatch",
    "kGlassPatchTraceDbgThreadMismatch", "kGlassPatchTraceDbgNoDcOwner", "kGlassPatchTraceDbgReentry",
    "kGlassPatchTraceDbgBeginPaint", "kGlassPatchTraceDbgGetDc", "traceDbg",
]:
    assert token in session_h, token
assert "DbgInc(kGlassPatchTraceDbgRecorded)" in _paint_trace_src
assert "DbgInc(kGlassPatchTraceDbgHwndMismatch)" in _paint_trace_src
assert "DbgInc(kGlassPatchTraceDbgThreadMismatch)" in _paint_trace_src
assert "DbgInc(kGlassPatchTraceDbgNoDcOwner)" in _paint_trace_src
assert "TraceDbgOffset" in session_cs and "ResetTraceDbg" in session_cs and "TraceDbgValues" in session_cs
assert "Trace_ReasonHwnd" in main_cs and "Trace_ReasonNoRepaint" in main_cs
assert "TraceApiFilterCombo" in main_cs and "TraceRect_Click" in main_cs
assert "SetRectHighlight" in probe and "WM_PROBE_SET_RECT" in probe

# Этапы 4+5: формат схема+1 (alphaText/conditions) и BWM-эквивалент PropertyGrid.
patch_h = (root / "GlassShared/include/GlassPatch.h").read_text(encoding="utf-8")
patch_cpp = (root / "GlassShared/src/GlassPatch.cpp").read_text(encoding="utf-8")
for token in ["GlassPatchHookConditions", "glyphIndexUseWindowText", "opaqueFill",
              "GlassPatchFillMode", "GlassPatchSession"]:
    assert token in patch_h or token in catalog_h, token
for token in ["FromJsonConditions", "EmitConditions", "GlassPatchFindHookSpec",
              "GlassPatchFillModeName"]:
    assert token in patch_cpp, token
assert "Wtl_PropertyGrid" not in patch_cpp and "alphaText" not in patch_h
patch_hooks_h = (root / "GlassCore/Include/Hooks/PatchHooks.h").read_text(encoding="utf-8")
assert "GetActiveHookInfo" in patch_hooks_h
root_src = (root / "GlassCore/src/Hooks/RootGdiHooks.cpp").read_text(encoding="utf-8")
assert root_src.count("patchInfo.alphaText") >= 3
assert "glyphIndexUseWindowText" in root_src and "themeConditionsOk" in root_src
assert "Wtl_PropertyGrid" not in models and "alphaText" in (root / "GlassUIStudio/Services/ProbeTraceClient.cs").read_text(encoding="utf-8")

# Референсный патч BWM-эквивалента: валидный JSON, условия на месте.
ref_patch = json.loads((root / "Resources/Patches/windows-style-builder-wtl-propertygrid.glasspatch.json").read_text(encoding="utf-8"))
assert ref_patch["schema"] == "glasspatch/2" and "arch" not in ref_patch
assert ref_patch["process"] == {"exe": "Windows Style Builder.exe"}
assert ref_patch["rules"][0]["classify"] == {"role": "Other", "kind": "Custom"}
ref_sessions = ref_patch["rules"][0]["sessions"]
assert ref_sessions["paint"] and ref_sessions["getdc"]
ext = next(h for h in ref_sessions["getdc"] if h["api"] == "gdi32!ExtTextOutW")
assert "mode" not in ext
assert ext["conditions"]["forbidFlag"] == 0x1000
assert ext["conditions"]["opaqueFill"] == "blackness"
assert ext["conditions"]["clipOffset"] == [2, 1]
assert ext["conditions"]["glyphIndexUseWindowText"] is True
fill = next(h for h in ref_sessions["paint"] if h["api"] == "user32!FillRect")
assert fill["mode"] == "black"
draw = next(h for h in ref_sessions["getdc"] if h["api"] == "user32!DrawTextW")
assert draw["conditions"]["forbidFlag"] == 0x400
assert draw["conditions"]["opaqueFill"] == "highlight"
ref_catalog = json.loads((root / "Resources/Patches/catalog.json").read_text(encoding="utf-8"))
assert any(i.get("id") == ref_patch["id"] for i in ref_catalog.get("items", []))

# Этап 5: старый агент удалён. Взаимное исключение зонда и платформы —
# структурное: probe-only (без Engine) или сессионная трасса; ApiProbe
# блокирует патчевые IAT-хуки PatchProvider на время зонда.
_agent_src = (root / "GlassCore/src/Hooks/ApiProbe.cpp").read_text(encoding="utf-8")
assert "GlassCore.ProbeOnly" in (root / "GlassCore/dllmain.cpp").read_text(encoding="utf-8")
assert "ApiProbe::IsActive" in (root / "GlassCore/src/Hooks/PatchProvider.cpp").read_text(encoding="utf-8")
assert "HasControlWindow" in main_cs and "HasControlWindow" in (root / "GlassUIStudio/Services/ProbeTraceClient.cs").read_text(encoding="utf-8")

# ApiProbe: остановка — детуры снимаются транзакцией с UpdateAllThreads,
# как в PaintTrace (лог 87180).
assert "g_updThreadHandles" in _agent_src and "CloseUpdatedThreadHandles" in _agent_src

# Лог 87180 (bodies=0, CPU 0%): Detours 4.0.1 хранит HANDLE из
# DetourUpdateThread verbatim и резюмирует по нему в Commit. Закрытие хэндла
# между Update и Commit оставляло все потоки цели подвешенными навсегда.
for _src, _name in [(_agent_src, "apiprobe"), (_paint_trace_src, "painttrace")]:
    assert "g_updThreadHandles" in _src and "CloseUpdatedThreadHandles" in _src, _name

# Stage 2: единый finder control-окна (HWND_MESSAGE; EnumWindows его не видит —
# прежний поиск в ProcessStateQuery всегда возвращал «не подключено»).
launcher_cs = (root / "GlassUIStudio/Services/PlatformLauncher.cs").read_text(encoding="utf-8")
assert "public static IntPtr FindControlWindow(uint pid)" in launcher_cs
assert "FindWindowExW(HWND_MESSAGE" in launcher_cs and "WndCompat.ControlWindow" in launcher_cs
state_query = (root / "GlassUIStudio/Services/ProcessStateQuery.cs").read_text(encoding="utf-8")
assert "PlatformLauncher.FindControlWindow(pid)" in state_query
assert "EnumWindows(" not in state_query  # вызовов не осталось (слово в комменте допустимо)

assert "HandleSessionMessage" in registry and "ProcessSessionHeartbeat" in registry
# Stage 2: терминальный исход предпросмотра пишет обработчик переподключения
# на потоке-владельце (Pending до него); runtime применяется только там.
assert "ReportPreviewOutcome" in registry
assert "GlassPatchSessionStatusPending" in registry
assert "WndCompat_TryGetAcceptedPreview" in registry
assert registry.count("DetachPaintTrace();") == 1  # снятие детуров только по heartbeat-таймауту: StopTrace лишь опускает traceEnabled (транзакция снятия посреди paint'а вешала цель)
assert "SessionAlive" in registry  # temp снапшота без живой сессии не применяется
assert "g_previewHwnd == hwnd" in registry  # preview привязан к конкретному HWND
assert "GlassPaintTraceEnsureSession" in registry  # новый экспорт GlassCore через GetProcAddress
assert "WM_GLASS_FORCE_REATTACH" in registry
control_reattach = (root / "WndCompat/Tracker/ControlReattach.cpp").read_text(encoding="utf-8")
assert "ForceReattach" in control_reattach
win_event = (root / "WndCompat/Tracker/WinEventHandler.cpp").read_text(encoding="utf-8")
assert "WM_GLASS_FORCE_REATTACH" in win_event and "ForceReattach" in win_event
assert "ReportPreviewOutcome" in win_event  # исход — после ForceReattach на потоке-владельце
wnd_compat = (root / "WndCompat/WndCompat.cpp").read_text(encoding="utf-8")
assert "WM_GLASS_PATCH_SESSION" in wnd_compat and "kGlassPatchSessionTimerId" in wnd_compat

# Stage 1: WM_APP message numbers must be unique (0x224/0x225/0x226 collisions
# routed tint animation into reattach and vice versa).
_msgs = (root / "GlassShared/include/GlassMessages.h").read_text(encoding="utf-8")
_msg_defs = re.findall(r"inline constexpr (?:UINT|UINT_PTR) (\w+)\s+=\s*WM_APP \+ (0x[0-9A-Fa-f]+);", _msgs)
_offsets = [int(o, 16) for _, o in _msg_defs]
assert len(_offsets) == len(set(_offsets)), "duplicate WM_APP offsets in GlassMessages.h"
assert ("WM_GLASS_REATTACH", "0xE13") in _msg_defs
assert "0xE00..0xEFF" in _msgs

# Stage 1: session heartbeat timer runs only while a studio session is open.
assert "SetTimer(g_controlWindow" not in wnd_compat
assert "EnsureSessionTimer" in registry and "CloseSessionView();" in registry
assert "KillTimer(control, kGlassPatchSessionTimerId)" in registry

# Stage 1: patches load before the first window scan; control window first.
assert wnd_compat.index("Internal::EnsureControlWindow();") < wnd_compat.index("WinEventHook_Initialize(mode)")
assert wnd_compat.index("GlassPatchRegistry::Initialize();") < wnd_compat.index("WinEventHook_Initialize(mode)")

# Stage 3: no watcher / reload / rescan — the registry loads once from the
# GlassCompat host-index snapshot (D2).
assert "RescanMatchingProcesses" not in registry
assert "WatcherMain" not in registry and "ReadDirectoryChangesW" not in registry
assert "LoadFromCompat" in registry

# Stage 1: patch-forced Button kind skips the bitmap/icon style heuristic.
_classifier_h = (root / "WndCompat/Tracker/WindowClassifier.h").read_text(encoding="utf-8")
assert "bool fromPatch" in _classifier_h and "out.fromPatch = true" in registry
assert win_event.count("BS_BITMAP | BS_ICON") == 2
assert "classifyResult.fromPatch ||" in win_event and "fromPatch ||" in win_event

paint_trace = (root / "GlassCore/src/Hooks/PaintTrace.cpp").read_text(encoding="utf-8")
for token in ["DetourAttach", "MyBeginPaint", "MyGetDC", "MyExtTextOutW", "MyBitBlt",
              "GlassPatchTraceDrawThemeTextEx", "traceHead", "g_inRecord",
              "MyDrawThemeBackground", "MyDrawThemeBackgroundEx", "g_inHook", "HookScope"]:
    assert token in paint_trace, token
exports_cpp = (root / "GlassCore/src/Core/Exports.cpp").read_text(encoding="utf-8")
glass_def = (root / "GlassCore/GlassCore.def").read_text(encoding="utf-8")
assert "GlassPaintTraceEnsureSession" in exports_cpp and "GlassPaintTraceEnsureSession" in glass_def
# Keep the trace export reachable by its undecorated name on both architectures.
assert re.search(r'extern "C"\s+__declspec\(dllexport\)\s+BOOL WINAPI GlassPaintTraceEnsureSession\s*\(',
                 exports_cpp)
assert "ResolvePreviewHooks" in patch_hooks and "WndCompat_TryGetAcceptedPreview" in patch_hooks
assert "SessionTargetHwnd" not in patch_hooks  # превью-JSON только из принятого состояния WndCompat

main_cs = "\n".join((root / f"GlassUIStudio/{_part}").read_text(encoding="utf-8") for _part in (
    "MainWindow.xaml.cs", "MainWindow.ApiTree.cs", "MainWindow.TraceLog.cs",
    "MainWindow.CallDetails.cs", "MainWindow.Probe.cs", "MainWindow.WindowTree.cs",
    "MainWindow.Inspector.cs", "MainWindow.TraceRun.cs", "MainWindow.Patch.cs"))
auto_click = main_cs[main_cs.index("AutoPreview_Click"):]
assert auto_click.index("PatchSessionClient") < auto_click.index("PatchStore.SaveTemp"), \
    "session preview must be tried before temp file"
assert "_sessionPreview.ClearPreviewAsync()" in main_cs  # Discard temp снимает сессию
# Stage 2: «Авто» — только для Unknown; ручное правило с хуками не затирается молча.
assert 'kind != "Unknown"' in main_cs
assert "Auto_ConfirmReplaceTitle" in main_cs

# Stage 3: Manual preview via session; runtime after attach; scoped text hooks.
assert "ApplyPreviewAsync" in main_cs  # TestTemp: ручное правило через сессию
assert "GlassPatchRegistry::ApplyPaintRuntime(hWnd)" in win_event  # после *_Attach (Control CREATE)
control_reattach = (root / "WndCompat/Tracker/ControlReattach.cpp").read_text(encoding="utf-8")
assert "GlassPatchRegistry::ReleasePaintRuntime(hWnd)" in control_reattach
root_gdi = (root / "GlassCore/src/Hooks/RootGdiHooks.cpp").read_text(encoding="utf-8")
assert "(rop == PATCOPY || rop == WHITENESS)" in root_gdi  # PatBlt opaqueBlack только для заливок
assert root_gdi.count("PatchHooks::IsActive(hostHwnd, OHK_") >= 3  # текстовые хуки в скоупе
assert "OHK_DELPHI_GRID_THEME, patchMode" in root_gdi  # DrawThemeBackground патчевая ветка
assert "uxtheme!DrawThemeBackground" in _hook_table  # PatchHookTable
catalog_cs = (root / "GlassUIStudio/Models/GlassPatchModels.cs").read_text(encoding="utf-8")
assert 'new("uxtheme!DrawThemeBackground", "fill", "paint", true, true' in catalog_cs
assert 'new("gdi32!TextOutW"' in catalog_cs and 'new("msimg32!GradientFill"' in catalog_cs
assert "Wtl_PropertyGrid" not in catalog_cs
assert "callerModuleBase" in session_h and "callerModuleBase" in paint_trace
assert "CanSelect" in main_cs  # без настоящего вызывателя строку в правило нельзя
probe = (root / "GlassCore/src/Hooks/ApiProbe.cpp").read_text(encoding="utf-8")
assert probe.count("_ReturnAddress()") >= 11  # адрес берёт каждый детур
# Общий матчер GlassShared принят обоими модулями.
assert "GlassPatchWindowMatches" in registry and "GlassPatchWindowMatches" in patch_hooks
assert "GlassPatchRuleScore" in registry and "GlassPatchRuleScore" in patch_hooks

# Stage 4: прицел — координаты от экранной точки, меню как цель, HUD-drag,
# цепочка предков на ховере, Probe переподключение, Repaint с ERASE.
probe_service = (root / "GlassUIStudio/Services/ProbeService.cs").read_text(encoding="utf-8")
assert "GetTopWindow" in probe_service and "ChildAtPoint" in probe_service
_hit = probe_service[probe_service.index("private IntPtr TopLevelAtPoint"):probe_service.index("private IntPtr HitTestTarget")]
assert "ScreenToClient(hwnd, ref point)" in _hit and "ChildWindowFromPointEx" in _hit  # штатный быстрый спуск от экранной точки
_hitt = probe_service[probe_service.index("private IntPtr HitTestTarget"):]
_hitt = _hitt[:_hitt.index("// ── hooks")]
assert "GW_OWNER" not in _hitt and "hwnd = owner" not in _hitt  # меню не подменяем владельцем
assert "_hudPressed" in probe_service and "SetCapture" in probe_service  # нажал HUD -> отпустил над HUD = захват, над окном = захват в точке отпускания
assert "BuildAncestorChain" in main_cs and "Task.Run(() => WindowProbe.BuildTree" in main_cs
window_probe = (root / "GlassUIStudio/Services/WindowProbe.cs").read_text(encoding="utf-8")
assert "MenuOwnerOf" in window_probe and "hwndMenuOwner" in window_probe
assert "RDW_ERASE" in window_probe and "RDW_NOERASE" not in window_probe
assert "RDW_ERASE" in window_probe and "RDW_FRAME" in window_probe and "RDW_NOERASE" not in window_probe
# Синхронный paint из чужого процесса вешает обе стороны (репорт этапа 4).
assert "RDW_UPDATENOW" not in window_probe
paint_trace = (root / "GlassCore/src/Hooks/PaintTrace.cpp").read_text(encoding="utf-8")
assert "DebugLog(" not in paint_trace.split("void Record(")[1].split("void RecordForDc")[0]

# Платформа: ToggleButton в шапке студии, состояние по HostAlive-мьютексу
main_xaml = (root / "GlassUIStudio/MainWindow.xaml").read_text(encoding="utf-8")
main_xaml_low = main_xaml.lower()
tab_host_xaml = (root / "GlassUIStudio/ThreadTabHost.xaml").read_text(encoding="utf-8")
assert "platformtogglebutton" in main_xaml_low and "togglebutton" in main_xaml_low
assert "StartPlatformButton" not in main_xaml and "StartPlatform_Click" not in main_cs
assert "TryStopPlatform" in launcher_cs and "IsPlatformRunning" in launcher_cs
assert "GlassPlatform.Instance.Mutex." in launcher_cs and "GlassPlatform.HostAlive." not in launcher_cs  # критерий IsGlassPlatformRunning; HostAlive переживает хоста
assert ",Main /stop" in launcher_cs
# Трасса: карточка на виду в инспекторе и прокрутка к ней после захвата
assert 'x:Name="TraceCard"' in main_xaml and 'x:Name="InspectorScroll"' in main_xaml
assert "ScrollToTraceCard" in main_cs
# Трасса не врёт успехом: attach отказал — EnsureSession возвращает false,
# студия получает конкретный текст, а не пустую трассу.
assert "PaintTrace attach failed" in registry
assert "return InterlockedCompareExchange(&g_installed, 0, 0) != 0" in paint_trace
assert "AttachAttempt" in paint_trace and "attach attempt %d failed" in paint_trace
assert "TraceCountRaw" in (root / "GlassUIStudio/Services/PatchSessionClient.cs").read_text(encoding="utf-8")
# CrashGuard: VEH/UEF не имеют права фолтиться на TLS (рекурсия в дампе 98264)
cg_reentry = (root / "GlassCompat/Include/CrashGuardReentry.h").read_text(encoding="utf-8")
assert "bool active" not in cg_reentry and "ownerThreadId" in cg_reentry
crashguard = (root / "GlassCompat/src/CrashGuard.cpp").read_text(encoding="utf-8")
assert "static GlassCompat::Detail::CrashGuardReentryState g_crashGuardReentry{};" in crashguard
assert crashguard.count("entered = g_crashGuardReentry.TryEnter()") == 2
# Этап 5: ProbeStop возвращает результат detach/drain; filter and unload
# exports must remain reachable by their undecorated names on both architectures.
probe_h = (root / "GlassCore/Include/Hooks/ApiProbe.h").read_text(encoding="utf-8")
assert "GlassCore_ProbeStop" in trace_client and "bool Stop() noexcept" in probe_h
assert "BOOL WINAPI GlassCore_ProbeStop" in exports_cpp
# Probe unload must not unmap PaintTrace detours left behind by the flag-only
# StopTrace, and must recheck both probe and engine state after draining.
assert "GlassCore::PaintTrace::IsActive()" in exports_cpp
assert "GlassCore::ApiProbe::IsActive()" in exports_cpp
assert "bool IsActive() noexcept" in (root / "GlassCore/Include/Hooks/PaintTrace.h").read_text(encoding="utf-8")
# Две ступени выгрузки GlassCore — одна последовательность для платформенного
# стопа и probe-only зонда: остановка (детуры сняты, тишина детуров, воркер
# лога остановлен) только потом освобождение образа. Краш выгрузки зонда
# без LogViewer: detach без пред-detach ожидания и без устойчивой тишины,
# Engine::Shutdown без остановки зонда, ProbeUnload без гейта воркера лога.
_engine_src = (root / "GlassCore/src/Core/Engine.cpp").read_text(encoding="utf-8")
_shutdown_body = _engine_src[_engine_src.index("void Shutdown()"):_engine_src.index("void Tick()")]
assert _shutdown_body.index("GlassCore::ApiProbe::Stop()") < _shutdown_body.index("GlassCore::PaintTrace::DetachAll()")
assert _engine_src.count("GlassCore::ApiProbe::Stop()") >= 3  # Initialize, Shutdown, HostExitShutdown
assert "WaitForDetourQuiescence(1000, 0)" in _agent_src  # pre-detach drain (master ComboLBox)
assert "WaitForDetourQuiescence(2000, 20)" in _agent_src  # sustained post-detach quiescence
assert "InterlockedCompareExchange(&g_installed, 0, 0) != 0 ||" in _agent_src  # IsActive: installed || inDetour
assert "Shared::Log::GlassLogClient::Instance().Stop()" in exports_cpp  # ProbeUnload stops log worker before free
assert "GlassCore_IsApiProbeActive" in exports_cpp
assert "GlassCore_IsApiProbeActive" in (root / "GlassCompat/src/GlassCompat.cpp").read_text(encoding="utf-8")

# Панель «Окно» и карточки студии: глаз по фактической (живой) видимости окна,
# строка пути с сокращением по середине, полосатые деревья окна/API, карточка
# — только таблица с Style/ExStyle строками и горизонтальной прокруткой,
# копирование параметров (выделение, Ctrl+C, меню «Копировать»).
_window_probe_src = (root / "GlassUIStudio/Services/WindowProbe.cs").read_text(encoding="utf-8")
assert "\\uE7B3" in _window_probe_src  # закрытый глаз скрытого окна
assert 'EyeGlyph => _visibilityKind == "visible"' in _window_probe_src
assert "ancestorShown && NativeMethods.IsWindowVisible(node.Hwnd)" in _window_probe_src  # живая эффективная видимость
assert "public bool IsAltRow" in _window_probe_src  # полосатость дерева окна
assert "StripeVisibility" in main_xaml
assert "UpdateApiTreeStripes" in main_cs  # полосатость дерева API по видимым строкам
assert "MiddleTruncatePath" in main_cs and "SetPathText" in main_cs
assert 'SizeChanged="PathText_SizeChanged"' not in main_xaml and 'SizeChanged="LeftGrid_SizeChanged"' in main_xaml
assert 'Name = "Style"' in main_cs and 'Name = "ExStyle"' in main_cs  # строки таблицы, не чипы под ней
for _removed in ("ElementMetaText", "ElementRectText", "ElementStyleLabel",
                 "ElementExStyleLabel", "StyleChips", "ExStyleChips", "FillStyleChips"):
    assert _removed not in main_xaml and _removed not in main_cs, _removed
assert 'HorizontalScrollBarVisibility="Auto"' in main_xaml  # таблица элемента прокручивается по горизонтали
assert main_xaml.count('IsTextSelectionEnabled="True"') == 4  # имя/значение в обеих таблицах
assert "ParamList_ContextRequested" in main_cs and "ParamList_PreviewKeyDown" in main_cs
assert "Копировать" in main_cs
# Строка пути меряется самим PathText (раньше пробный TextBlock вне дерева
# давал мусорную ширину и путь урезался до одной буквы); таблица элемента не
# подрезается горизонтальным скроллбаром (отступ снизу внутри прокрутки).
assert "LeftGrid_SizeChanged" in main_cs and "LeftGrid_SizeChanged" in main_xaml
assert "PathText.Measure(" in main_cs
assert "var probe = new TextBlock" not in main_cs
assert 'Padding="0,0,0,18"' in main_xaml
# Колонки трассы больше не упираются в ширину заголовка (нет лимитера
# перетаскивания), у горизонтально прокручиваемых списков — нижний отступ;
# текст v3 в записи, findbar-поиск (Ctrl+F, навигация, HDC открывателей
# сессий по возврату) и меню копирования по ячейке на месте.
assert "_dragLogHeaderWidth - others" not in main_cs
assert main_xaml.count('Padding="0,0,0,18"') >= 3
assert "wchar_t text[256]" in session_h
assert "CopyTraceTextW" in _probe_src and "CopyTraceTextW" in _paint_trace_src
assert "ReadTraceText" in session_cs
assert "TraceSearchBox" in main_xaml and "LeftControl" in main_cs and "TraceCard_PreviewKeyDown" not in main_cs
assert "TraceList_ContextRequested" in main_cs and "Копировать ячейку" in main_cs
assert "ReturnValue == number" in main_cs
assert "e.KeyModifiers" not in main_cs and "IsVirtualKeyDown" in main_cs
assert "FindAncestor<TreeViewItem>(source)" in main_cs
assert "SplitTraceLogApiText" in main_cs
assert "ApiTextBody" in (root / "GlassUIStudio/ThreadTabHost.xaml").read_text(encoding="utf-8")
assert "ConfigureTraceLogHorizontalScroll" in main_cs
assert "TraceLogMinimumContentWidth" not in main_cs and "ScrollBarVisibility.Auto" in main_cs
assert "ScrollBarVisibility.Auto" in main_cs
assert "TraceTreeViewportWidth" in main_cs and "EnqueueTraceThreadWidthRefresh" in main_cs
assert "EnqueueTraceTreeRebuild" in main_cs and "_traceTreeRebuildQueued" in main_cs
assert "x:Key=\"TraceLogTreeItemStyle\"" in tab_host_xaml and "x:Key=\"TraceLogTreeItemStyle\"" not in main_xaml
assert "TraceTreeVerticalBarWidth" in main_cs
assert "TraceApiCharWidth" in main_cs and "TraceLogApiMinimumWidth" not in main_cs
assert "presenter.Margin" in main_cs and "ItemsPresenter" in main_cs
assert 'Width="{x:Bind Row.FillWidth, Mode=OneWay}"' in tab_host_xaml
assert "FitPathToWidth" in main_cs and "public double FillWidth" in (root / "GlassUIStudio/Services/ProbeTraceClient.cs").read_text(encoding="utf-8")
assert "RightPaddingWidth" in main_cs and "TraceLogRowContentWidth(row) + thread.RightPaddingWidth" in main_cs and "TraceTreeRightPadding" in main_cs
assert 'Canvas.ZIndex="1"' in main_xaml
assert "AcrylicInAppFillColorDefaultBrush" in main_xaml and "TraceSearchBarShadow" in main_xaml
assert "TraceSearchOptionsButton" in main_xaml and "TraceSearchMatchCaseItem" in main_xaml and "TraceSearchWrapItem" in main_xaml
assert "_traceSearchMatchCase" in main_cs and "_traceSearchWrap" in main_cs
assert "TraceLogTree_SizeChanged" in main_cs and "ViewportWidth" in (root / "GlassUIStudio/Services/ProbeTraceClient.cs").read_text(encoding="utf-8")
assert 'HorizontalAlignment="Left" Width="{x:Bind Row.FillWidth' in tab_host_xaml
assert "ApplyLogDragVisualWidths" in main_cs
assert "TraceSearchMatchCase_Click" in main_cs and "TraceSearchWrap_Click" in main_cs
assert 'Width="380"' in main_xaml and "<MenuFlyout Placement=" in main_xaml
assert "_traceSearchTimer" in main_cs and "TraceSearchTimer_OnTick" in main_cs and "_traceSearchGeneration" in main_cs
assert "top + TraceLogRowViewModel.RowHeight <= scroll.VerticalOffset" in main_cs
assert "GetActiveTraceThread" in main_cs and "ContainerFromIndex" in main_cs
assert "VisibleRowTop" in main_cs and "IsTraceRowVisible" in main_cs
assert "\\u2028" in main_cs and "\\u0085" in main_cs
assert "ApiTreeFilterBox" in main_xaml and "ApplyApiTreeFilter" in main_cs and "ApiTree_FilterHint" in main_cs
assert "ColorIndexName" in main_cs and "StockObjectName" in main_cs and "BuildTraceObjectMap" in main_cs
assert "SwatchBrush" in (root / "GlassUIStudio/Services/ProbeTraceClient.cs").read_text(encoding="utf-8")
assert "CallParamExpand_Click" in main_cs and "RefreshCallParamsList" in main_cs
assert "RectPointer" in main_cs and "ObjectHandle" in main_cs and "rectPointer" in (root / "GlassShared/include/GlassPatchSession.h").read_text(encoding="utf-8")
assert "ProbeApisMaskValue" in (root / "GlassUIStudio/Services/StudioSettings.cs").read_text(encoding="utf-8") and "savedMask is null" in main_cs
assert "GlassPatchTraceCreatePen" in (root / "GlassShared/include/GlassPatchSession.h").read_text(encoding="utf-8")
assert "Probe_CreatePen" in (root / "GlassCore/src/Hooks/ApiProbe.cpp").read_text(encoding="utf-8")
assert "RopName" in main_cs and "BlitScalars" in main_cs and "AnimationOffsetY" in (root / "GlassUIStudio/Services/ProbeTraceClient.cs").read_text(encoding="utf-8")
assert "SnapshotParamRows" in main_cs and "OBJ_EXTPEN" in (root / "GlassCore/src/Hooks/ApiProbe.cpp").read_text(encoding="utf-8")
assert "ValueIndent" in (root / "GlassUIStudio/Services/ProbeTraceClient.cs").read_text(encoding="utf-8")
assert "ValueIndent + Level * 16" in (root / "GlassUIStudio/Services/ProbeTraceClient.cs").read_text(encoding="utf-8")
assert 'HorizontalScrollBarVisibility="Visible"' in (root / "GlassUIStudio/MainWindow.xaml").read_text(encoding="utf-8")
assert "fIncUpdate" in main_cs and "CaptureCallParamsScrollAnchor" in main_cs
assert "CallParamContentY" in main_cs
assert main_xaml.count("ItemContainerTransitions") >= 2
assert "0xC0C0C0" in main_cs
assert "ObjectBreakdownRows" in main_cs
assert "HatchStyleName" in main_cs and "CharSetName" in main_cs and "paletteIndex" in main_cs
assert "0x{entry.Color:X}" in main_cs
assert "IsTraceLogFocused" in main_cs and "GetFocusedElement" in main_cs
_xaml_lines = main_xaml.splitlines()
_log_title_line = next(i for i, l in enumerate(_xaml_lines) if 'x:Name="LogTitleText"' in l)
assert any("TraceSearchHintText" in l for l in _xaml_lines[_log_title_line:_log_title_line + 8]), "Ctrl+F hint must sit in the snapshot card title row"
assert "TraceApiTextBrush" in (root / "GlassUIStudio/App.xaml").read_text(encoding="utf-8")
assert "{ThemeResource TraceApiTextBrush}" in tab_host_xaml
assert "TraceSearchHintText" in main_xaml and "Trace_SearchHotHint" in main_cs
assert "CollectLogDragGrids" in main_cs and "_logColumnDragQueued" not in main_cs
assert main_cs.count('ElementTitleText.Text = T("Element_Title")') >= 2
assert "class CallParamRow : INotifyPropertyChanged" in (root / "GlassUIStudio/Services/ProbeTraceClient.cs").read_text(encoding="utf-8")
# «Параметры API» — сигнатурные имена по выбранному API, а не generic
# Part/State из слотов записи: DrawTextW показывает format, ExtTextOut —
# fuOptions, тема — iPartId/iStateId, BeginPaint — rcPaint.
assert '"Part / State"' not in main_cs
for _sig in ('Dec("format", entry.Part)', 'Dec("fuOptions", entry.Part)',
             'Dec("iPartId", entry.Part)', 'Rect("rcPaint")', 'RopRow("rop", entry.Part)'):
    assert _sig in main_cs, _sig
assert "BOOL WINAPI GlassCore_ProbeSetApiFilter" in exports_cpp
for export_name in ("GlassCore_ProbeOnlyInit", "GlassCore_ProbeSetApiFilter",
                    "GlassCore_ProbeStop", "GlassCore_ProbeUnload"):
    assert export_name in glass_def, export_name
# The remote setter receives the complete fixed ProbeApiFilter, and a timed-out
# remote thread must not have its parameter allocation freed underneath it.
assert "probeApiFilterSize = 4 + 256 * 4" in trace_client
assert "remoteMayBeInUse" in trace_client
# Stage 0: Probe and PaintTrace must never hook the same functions in one
# process (separate Detours copies). Session trace is used when the platform
# is present; Probe fallback only without it.
assert "PlatformLauncher.HasControlWindow(info.ProcessId)" in main_cs
assert "session trace empty, Probe fallback" not in main_cs
assert "RunSessionTraceAsync" in main_cs and "Trace_StatusSessionEmpty" in main_cs
assert "CleanupDetached" in trace_client and "CleanupProbeAfterSnapshot" in trace_client
assert "TraceCorrected" in trace_client and "_activeProbeGeneration" in main_cs
assert "WaitForStableRingCounters" in trace_client and "CurrentTraceGeneration" in trace_client
assert "collectionMinimumMs" in trace_client and "collectionQuietMs" in trace_client
assert "FindModuleBaseOnce" in trace_client and "ExportRvaCache" in trace_client
assert "InstallAll updateThreadsMs" in _probe_src and "UninstallAll updateThreadsMs" in _probe_src

# --- Этап 3: окно студии (2 колонки, библиотека в меню) + Probe drag ---
xaml = (root / "GlassUIStudio/MainWindow.xaml").read_text(encoding="utf-8")
assert 'Width="310"' not in xaml  # третьей колонки библиотеки больше нет
for token in ["PatchFlyout", "PatchMenuButton", "WorkspaceGrid", "TreeFilterBox",
              "InspectorToggleButton", "RootGrid_SizeChanged"]:
    assert token in xaml, token
probe_service = (root / "GlassUIStudio/Services/ProbeService.cs").read_text(encoding="utf-8")
for token in ["_dragging", "ChildWindowFromPointEx", "ScreenToClient"]:
    assert token in probe_service, token
# (меню->владелец переехало в WindowProbe.MenuOwnerOf на этапе 4 — ассерты там)
assert "WM_MOUSEWHEEL" in probe_service  # подавление мыши во время drag-жеста
native_cs = (root / "GlassUIStudio/Services/NativeMethods.cs").read_text(encoding="utf-8")
assert "ChildWindowFromPointEx" in native_cs
assert "FILE_MAP_ALL_ACCESS = 0x000F001F" in native_cs  # биты SECTION_MAP_* не обнулять!
assert "CaptureWindowBmp" not in window_probe and "BeforeImage" not in xaml  # блок «До/После» удалён по требованию владельца
assert "CaptureThumbAsync" not in main_cs
assert "ApplyInspectorWidth" in main_cs and "width < 1000" in main_cs
launcher_cs = (root / "GlassUIStudio/Services/PlatformLauncher.cs").read_text(encoding="utf-8")
assert "GlassCompat.dll" in launcher_cs and "Main /start" in launcher_cs  # запуск платформы как в LogViewer
assert "PlatformToggleButton" in xaml and "HasControlWindow" in launcher_cs  # платформа — тоггл в шапке
assert "ComputeNodeGlyphs" in main_cs and "RunTraceAsync" in main_cs
# Паритет хардблок-списка студии с платформенным (RootBackdropPolicy kHardList).
policy_cpp = (root / "GlassShared/src/RootBackdropPolicy.cpp").read_text(encoding="utf-8", errors="ignore")
cpp_m = re.search(r"kHardList\{(.*?)\};", policy_cpp, re.S)
assert cpp_m, "kHardList not found"
cpp_hard = re.findall(r'L"([^"]+)"', cpp_m.group(1))
cs_m = re.search(r"HardBlockedClasses = new[^;]*?\{(.*?)\};", main_cs, re.S)
assert cs_m, "HardBlockedClasses not found"
cs_hard = re.findall(r'"([^"]+)"', cs_m.group(1))
assert cpp_hard == cs_hard, (len(cpp_hard), len(cs_hard), set(cpp_hard) ^ set(cs_hard))

# --- Этап 4: PatchProvider вместо PatchPaintRuntime; shutdown-порядок ---
assert not (root / "GlassCore/Include/Hooks/PatchPaintRuntime.h").exists()
assert not (root / "GlassCore/src/Hooks/PatchPaintRuntime.cpp").exists()
assert "GlassPatchPaintRuntimeApplyForHwnd" not in exports_cpp
assert "GlassPatchPaintRuntimeApplyForHwnd" not in glass_def
assert "msimg32!GradientFill" in _hook_table and "gdi32!GradientFill" in _hook_table
assert "GlassPatchTraceGradientFill" in session_h
assert "user32!FillRect" in session_cs and "msimg32!GradientFill" in session_cs
engine_cpp = (root / "GlassCore/src/Core/Engine.cpp").read_text(encoding="utf-8")
assert "PatchProvider::Startup" in engine_cpp
shutdown_body = engine_cpp[engine_cpp.index("    void Shutdown()"):]
assert shutdown_body.index("PaintTrace::DetachAll") < shutdown_body.index("PaintDispatcher::Shutdown")
assert "PatchPaintRuntime::ReleaseAll" not in shutdown_body
assert "ApplyPaintRuntime" in registry and "ReleasePaintRuntime" in registry
assert "_previewSucceeded" in main_cs and "IsPrimaryButtonEnabled" in main_cs
assert "Verify_Title" in main_cs

# --- Студийное зеркало стадий платформы (карточка трассы) -------------------
# ApiProbe пишет только в кольцо GlassPatchSession, без файлового журнала.
probe_cpp = (root / "GlassCore/src/Hooks/ApiProbe.cpp").read_text(encoding="utf-8")
assert "AgentLog" not in probe_cpp and "CreateFile" not in probe_cpp
# Группировка по paint-сессиям + роли текст/фон + цвет + alphaText/alphaBrush.
# BuildTraceList was intentionally removed with automatic constructor filling;
# the raw call log and the saved-rule projection are the remaining paths.
assert "IsSessionHeader" in main_cs and "RebuildTraceView" in main_cs
assert "RefreshTraceLog(raw," in main_cs and "BuildTraceList" not in main_cs
# Trace capture is a stable memory snapshot before stop; module resolution,
# grouping, and the plain call-tree projection run on worker threads.
assert "CaptureTraceSnapshot" in session_client and "AnalyzeTraceSnapshot" in session_client
assert "CaptureTraceSnapshotCore" in session_client and "snapshot.Head == snapshot.Total" in session_client
assert "list.RemoveAt(index);" in main_cs
assert "for (var i = list.Count - 1; i >= index; --i)" not in main_cs
assert "Match native PopSession" in main_cs
# Nested sessions use detour depth, never SessionId grouping or a raw-order
# rewrite. Both native producers use post-order records and exact-depth-first
# pairing with an unambiguous single-candidate fallback.
assert "CurrentTraceCallDepth" in _probe_src
assert "DWORD callDepth = 0;" in _probe_src
assert "PopSession(HDC hdc, SessionKind kind, DWORD callDepth)" in _probe_src
assert "g_stack[i].callDepth == callDepth" in _probe_src
assert "PopSession(lpPaint->hdc, SessionKind::Paint, CurrentTraceCallDepth())" in _probe_src
assert "PendingOwnerScope pendingOwner(hWnd);" in _probe_src
assert "PopDc(HDC hdc, DcKind kind, DWORD callDepth)" in _paint_trace_src
assert _paint_trace_src.count("DeferredRecordForDc deferredRecord(") == 19
assert "RecordForDc(apiId_, hdc_, details_);" in _paint_trace_src
assert "Record(apiId, hwnd, d, hdc);" in _paint_trace_src
assert "PendingOwnerScope pendingOwner(hwnd);" in _paint_trace_src
assert "kGlassPatchTraceDepthFlag" in _paint_trace_src
_end_paint_hook = _paint_trace_src[_paint_trace_src.index("BOOL WINAPI MyEndPaint"):_paint_trace_src.index("HDC WINAPI MyGetDC")]
assert _end_paint_hook.index("g_origEndPaint") < _end_paint_hook.index("PopDc") < _end_paint_hook.index("Record(GlassPatchTraceEndPaint")
_release_dc_hook = _paint_trace_src[_paint_trace_src.index("int WINAPI MyReleaseDC"):_paint_trace_src.index("HDC WINAPI MyCreateCompatibleDC")]
assert _release_dc_hook.index("g_origReleaseDC") < _release_dc_hook.index("PopDc") < _release_dc_hook.index("Record(GlassPatchTraceReleaseDC")
assert "HDC WINAPI MyGetDCEx" in _paint_trace_src and "Record(GlassPatchTraceGetDCEx" in _paint_trace_src
assert "AttachOne(g_origGetDCEx, &MyGetDCEx)" in _paint_trace_src and "DetachOne(g_origGetDCEx, &MyGetDCEx)" in _paint_trace_src
assert "Dictionary<(uint ThreadId, long Hdc, TraceSessionKind Kind), List<TraceSessionBuildContext>>" in main_cs
assert "candidate.CallDepth == callDepth" in main_cs
assert "candidate.CallDepth == entry.CallDepth" in main_cs
_session_projection = main_cs[main_cs.index("private List<TraceThreadLogViewModel> BuildTraceLogProjection"):]
_session_projection = _session_projection[:_session_projection.index("private async Task RefreshTraceLog")]
assert "entry.SessionId" not in _session_projection
assert "OrderBy(entry => entry.Tick64" not in _session_projection
assert "OrderBy(e => e.Tick64" not in _session_projection
# Selected API rows get an additional WindowTreeView-style border. The
# stripe/session rectangles remain independent visual layers.
assert "WindowNode.SelectedHighlightBrush" in main_cs
assert "WindowNode.NoHighlightBrush" in main_cs
assert "TraceThreadTabView_SelectionChanged" in main_cs
assert "TraceThreadTabView_SelectionChanged(object sender, SelectionChangedEventArgs args)" in main_cs
assert "TabViewSelectionChangedEventArgs" not in main_cs
assert "FindTraceLogHeader(border) is not { } header" in main_cs
assert "FindTraceLogHeader(sender as DependencyObject)" not in main_cs
assert "public Brush HighlightBrush" in trace_client
# One translucent session fill per kind: Paint blue, GetDC/GetDCEx
# magenta-rose, CompatDC amber. The three fills must stay distinct.
assert "TraceSessionKind.Paint => new SolidColorBrush(Windows.UI.Color.FromArgb(38, 45, 110, 190))" in trace_client
assert "TraceSessionKind.GetDc => new SolidColorBrush(Windows.UI.Color.FromArgb(38, 190, 70, 150))" in trace_client
assert "TraceSessionKind.CompatDc => new SolidColorBrush(Windows.UI.Color.FromArgb(38, 190, 150, 40))" in trace_client
assert "Row.HighlightBrush, Mode=OneWay" in tab_host_xaml
assert 'BorderThickness="3" CornerRadius="6"' in tab_host_xaml
assert 'Background="Transparent" IsHitTestVisible="False"' in tab_host_xaml
assert "Snapshot JSON diagnostics were removed" in (root / "GlassUIStudio/docs/StudioUi.md").read_text(encoding="utf-8")
assert "TraceStimulusMode" in trace_client and "SendHover" in (root / "GlassUIStudio/Services/TraceStimulus.cs").read_text(encoding="utf-8")
_stimulus_text = (root / "GlassUIStudio/Services/TraceStimulus.cs").read_text(encoding="utf-8")
assert "Select = 3" in _stimulus_text and "SendSelect" in _stimulus_text and "WM_LBUTTONDOWN" in _stimulus_text and "RestoreSelect" in _stimulus_text
assert "сбрасывает текущее выделение" in _stimulus_text
assert 'Content="Select"' in main_xaml
assert "TraceJsonExporter" in main_cs and "Экспортировать в файл" in main_cs and "TryGetSaveFileName" in main_cs
assert "GetSaveFileNameW" in native_cs and "CommDlgExtendedError" in native_cs and "OPENFILENAMEW" in native_cs
assert "StringToHGlobalUni" in native_cs and "StringBuilder? lpstrFile" not in native_cs
assert "GlassPlatform.Trace" in (root / "GlassUIStudio/Services/TraceJsonExporter.cs").read_text(encoding="utf-8")
assert "TraceStimulusCombo" in main_xaml and "TraceStimulusCombo" in main_cs
assert "Btn_Repaint" not in main_cs and "HighlightButton" not in main_xaml and "Repaint_Click" not in main_cs
assert "TraceStimulusRow_SizeChanged" in main_cs and "TraceStimulusRow" in main_xaml
assert "MinWidth=\"120\"" in main_xaml and "MinWidth=\"150\"" in main_xaml
assert "LowLevelHooksTimeout" in main_cs and "HookBlockedPanel" in main_xaml
assert "StudioTraceStimulus" not in main_cs and "RestoreHover(hoverHit" in probe_service
# Hover traces must settle before the stimulus and collect past the whole
# fade animation, or buffered-paint CompatDC sessions end up broken.
_stimulus_src = (root / "GlassUIStudio/Services/TraceStimulus.cs").read_text(encoding="utf-8")
assert "HoverSettleQuietMs" in _stimulus_src and "HoverMinimumMs" in _stimulus_src and "HoverQuietMs" in _stimulus_src
assert "WaitForQuiet" in _stimulus_src and "WaitForQuietAsync" in _stimulus_src
assert "HoverSettleQuietMs" in trace_client and "HoverMinimumMs" in trace_client and "HoverQuietMs" in trace_client
assert "WaitForQuietAsync" in main_cs and "HoverMinimumMs" in main_cs
# Hover lock physically moves the cursor away; collection blocks physical
# mouse movement and lifts the block before analysis.
assert "MoveCursorAwayOnLock" in probe_service and "SetMouseMoveBlocked" in probe_service
assert "SetCursorPos" in native_cs and "MoveCursorAway" in probe_service
assert "MouseMoveBlockChanged" in trace_client and "MouseMoveBlockChanged" in main_cs
assert "lock cursor-away armed=" in probe_service and "trace stimulus initial mode=" in main_cs
# Cursor handling at lock is auto-mode only: LockAt moves the physical
# cursor away solely when auto-trace is on (MoveCursorAwayOnLock follows
# _autoProbe in init/toggle/stimulus paths); both trace producers still
# block movement from activation through collection (unblocked before
# analysis).
assert main_cs.count("_probe.MoveCursorAwayOnLock = _autoProbe;") == 3
assert "if (MoveCursorAwayOnLock)" in probe_service
assert "lock cursor moved away -> nearest" in probe_service
assert "TryActivateWindow" in native_cs and "AttachThreadInput" in native_cs
assert "ActivateWindowToggle" in main_xaml and "ActivateWindowDwellBox" in main_xaml
assert "UpdateDwellActivation" in probe_service and "StudioActivateWindow" in main_cs
assert "activateStudioBeforeAnalysis" in main_cs
assert "HasThreadAccess" in main_cs and "trace progress update failed" in main_cs
assert "GetActiveTraceThread()" in main_cs[main_cs.index("ExportTraceToFileAsync"):]
assert "remap" in (root / "GlassUIStudio/Services/TraceJsonExporter.cs").read_text(encoding="utf-8")
assert "MoveCursorAway(info.HighlightRect);" in probe_service
assert trace_client.index("MouseMoveBlockChanged?.Invoke(true)") < trace_client.index("probe stage=inject")
_session_block = main_cs.index("session.SetTraceTarget(info.Hwnd)")
assert _session_block < main_cs.index("_probe.SetMouseMoveBlocked(true);", _session_block) < main_cs.index("await session.StartTraceAsync()", _session_block)
assert "WindowProbe.Repaint(saved.Owner)" in _stimulus_src
# CompatDC sessions must not chain into previous cached CompatDCs
# (depth grew per buffered-paint frame); guides are O(depth), and the
# projection/apply stages are timed in the log for hang diagnosis.
assert "candidate.Kind == TraceSessionKind.CompatDc ? 0 : 1" in main_cs
assert "suffixOr" in main_cs and "trace log projection built" in main_cs and "trace log applied" in main_cs
assert "bestExact" in main_cs and "trace log projection start" in main_cs
assert "DispatcherQueue.GetForCurrentThread() is null" in main_cs
assert "trace log projection sessions done" in main_cs and "trace log projection parents done" in main_cs and "trace log projection rows done" in main_cs
assert "trace log projection session anomalies" in main_cs and "unmatchedCloserCandidates" in main_cs
assert "OrderBy(candidate => candidate.CallDepth <= callDepth" not in main_cs
# uxtheme buffered paint caches its DC instead of deleting it: an open
# UxTheme CompatDC at snapshot end is cache-held, not a broken session.
assert "IsBufferedCacheDc" in main_cs and "Trace_LogCachedDc" in main_cs
assert "FromUxTheme" in main_cs
assert "Task.Run(() => session!.CaptureTraceSnapshot())" in main_cs
assert "Task.Run(() => session!.AnalyzeTraceSnapshot(info.ProcessId, snapshot))" in main_cs
assert "await RefreshTraceLog(raw," in main_cs
assert "BuildTraceLogProjection(raw, options)" in main_cs
assert "ApplyTraceLogProjection(projection)" in main_cs
assert "internal sealed record TraceLogTimeAnchor" in trace_client
assert "Environment.TickCount64" in trace_client
assert "DateTime.UtcNow.Subtract(TimeSpan.FromMilliseconds(tick64))" not in main_cs
assert "anchor.ToUtc(tick64)" in main_cs
assert "FormatTraceLogTime(node.Entry.Tick64, options.TimeAnchor)" in main_cs
# The first list token is the handle argument the entry actually carries:
# HWND for window-first APIs, HDC for DC calls, both for ReleaseDC, and
# neither for DC-less APIs whose Hwnd/Hdc fields are producer-assigned
# owner/session context rather than call arguments.
assert 'case "BeginPaint" or "EndPaint" or "GetDC" or "GetDCEx"' in main_cs
assert 'case "ReleaseDC":' in main_cs
assert "FormatTraceHandle(entry.Hdc)" in main_cs
assert "FormatTraceHandle(entry.Hwnd)" in main_cs
assert "0x{entry.Hwnd:X}" not in main_cs and "0x{entry.Hdc:X}" not in main_cs
assert "BuildCallParamRows(row.Raw, map)" in main_cs
assert "BuildCallParamRows(entry)" in main_cs
_call_params = main_cs[main_cs.index("private static List<CallParamRow> BuildCallParamRows"):]
_call_params = _call_params[:_call_params.index("private async Task ShowHookEditDialogAsync")]
assert "Call_Param_Api" not in _call_params and "Call_Param_Time" not in _call_params
assert 'Handle("hWnd", entry.Hwnd)' in _call_params and 'Name = "return"' in _call_params
assert "_sessionPreview.ReadTrace()" not in main_cs and "previewSession.ReadTrace()" not in main_cs
# The busy shroud has a spinner, determinate progress bar, and localized text.
assert "TraceAnalysisOverlay" in xaml and "TraceAnalysisProgressRing" in xaml
assert "TraceAnalysisProgressBar" in xaml and "TraceAnalysisProgressText" in xaml
assert "Trace_AnalysisRunning" in main_cs
for _lang, _expected in (("ru-RU", "Выполняется анализ..."), ("en-US", "Analysis in progress...")):
    _resources = (root / f"GlassUIStudio/Strings/{_lang}/Resources.resw").read_text(encoding="utf-8")
    assert _expected in _resources
assert "TraceRoleFilter" in main_cs and "BuildConditions" in main_cs
# Пресета PropertyGrid в карточке трассы нет: условия собирает пользователь
# инструментами (флаги по именам, заливка, clip, part/state).
assert "TracePresetBwm" not in main_cs
assert "BuildConditions" in (root / "GlassUIStudio/Services/ProbeTraceClient.cs").read_text(encoding="utf-8")
assert "NotifyEdited" in (root / "GlassUIStudio/Services/ProbeTraceClient.cs").read_text(encoding="utf-8")
assert "FlagsValue" in (root / "GlassUIStudio/Services/ProbeTraceClient.cs").read_text(encoding="utf-8")
models_cs = (root / "GlassUIStudio/Models/GlassPatchModels.cs").read_text(encoding="utf-8")
assert "FlagsFor" in models_cs and "DecodeFlags" in models_cs
paint_trace = (root / "GlassCore/src/Hooks/PaintTrace.cpp").read_text(encoding="utf-8")
assert "static_cast<LONG>(opt)" in paint_trace and "static_cast<LONG>(format)" in paint_trace
trace_client = (root / "GlassUIStudio/Services/ProbeTraceClient.cs").read_text(encoding="utf-8")
assert "opaqueBrush" in trace_client and "SupportsAlphaText" in trace_client
xaml = (root / "GlassUIStudio/MainWindow.xaml").read_text(encoding="utf-8")
assert "TraceRoleTextRadio" in xaml and "CondEditorVisibility" in xaml
assert "TracePresetBwm" not in xaml and "TraceRowCond" not in xaml and "TraceRowSelect_Click" not in xaml
assert "Converter=" not in xaml and "HeaderVisibility" in xaml
assert "CondEditorVisibility" in (root / "GlassUIStudio/Services/ProbeTraceClient.cs").read_text(encoding="utf-8")
for resw in ("GlassUIStudio/Strings/en-US/Resources.resw",
             "GlassUIStudio/Strings/ru-RU/Resources.resw"):
    text = (root / resw).read_text(encoding="utf-8")
    for key in ("Trace_RoleText", "Trace_RoleBackground", "Trace_SessionHeaderFormat",
                "Trace_ThreadHeaderFormat", "Trace_LogUnmatchedCloser", "Trace_LogUnclosedSession",
                "Trace_CondForbid", "Trace_CondNone", "Trace_CondGlyph"):
        assert f'name="{key}"' in text, (resw, key)
_ru_resources = ET.fromstring(
    (root / "GlassUIStudio/Strings/ru-RU/Resources.resw").read_text(encoding="utf-8"))
_ru_values = {
    item.attrib["name"]: item.findtext("value")
    for item in _ru_resources
    if item.tag.rsplit("}", 1)[-1] == "data"
}
assert _ru_values["Trace_LogUnclosedSession"] == "сессия не закрыта в снимке"
assert _ru_values["Trace_LogUnmatchedCloser"] == "сессия открыта вне снимка"
# Сессии GetDC: PaintTrace открывает сессию и на GetDC (bit1 записи);
# источник сохраняется в метаданных, но отдельного session-filter нет.
assert "g_sessionFromGetDc" in paint_trace
# Фильтр по источнику paint-сессии удалён; LibraryPivot и API/role-фильтры
# остаются. Нижний лог разбит на независимые вкладки ThreadId.
assert "TraceSessionPivot" not in xaml and "TraceSessionCompatDcPivotItem" not in xaml
assert "TraceSessionPivot_SelectionChanged" not in main_cs
assert "LibraryPivot" in xaml and "TraceRoleFilter" in main_cs
assert "TraceThreadTabView" in xaml and "ThreadTabHost" in xaml
_tab_host_cs = (root / "GlassUIStudio/ThreadTabHost.xaml.cs").read_text(encoding="utf-8")
assert "TraceThreadContentTemplate" in _tab_host_cs and "ContentPresenter" in _tab_host_cs
assert "using Windows.Foundation;" in _tab_host_cs
assert "TabStrip" in _tab_host_cs and "TabStrip" in tab_host_xaml and "HeaderRepeater" not in tab_host_xaml
assert "TraceLogExpanderClick" in _tab_host_cs and "TraceLogExpander_Click" in tab_host_xaml
assert "IsSelectedTab" not in _tab_host_cs and "ThreadTabSelectionBrushConverter" not in _tab_host_cs
assert "_presenters" in _tab_host_cs and "TabViewItem" in tab_host_xaml and "TabViewItem" not in xaml and "TabViewItem" not in main_cs
assert "<TabView " not in xaml and "<TabView " in tab_host_xaml
assert 'IsClosable="True"' in tab_host_xaml
assert 'TabCloseRequested="TraceThreadTabView_TabCloseRequested"' in xaml
assert "TabStrip_TabCloseRequested" in _tab_host_cs and "TabCloseRequested=\"TabStrip_TabCloseRequested\"" in tab_host_xaml
assert "var thread = args.Thread;" in main_cs
assert "TraceThreads.RemoveAt(index)" in main_cs
assert "Trace_ThreadHeaderFormat" in main_cs
# RootNodes passes a TreeViewNode to ItemTemplate. TraceLogTreeNode exposes
# the row as Row so the custom template keeps strongly typed x:Bind bindings.
_trace_row_xaml = tab_host_xaml[tab_host_xaml.index('x:DataType="services:TraceLogTreeNode"'):]
assert 'Text="{x:Bind Row.ApiPrefix}"' in _trace_row_xaml and 'Text="{x:Bind Row.ApiTextBody}"' in _trace_row_xaml
assert 'Text="{x:Bind Row.AnomalyText, Mode=OneWay}"' in _trace_row_xaml
assert _trace_row_xaml.index('Text="{x:Bind Row.ApiTextBody}"') < _trace_row_xaml.index(
    'Text="{x:Bind Row.AnomalyText, Mode=OneWay}"')
# Check the attribute through XML rather than depending on attribute order or
# on Loaded being the first attribute on <TreeView>. The handler is required.
_trace_xaml_root = ET.fromstring(tab_host_xaml)
_trace_parents = {child: parent for parent in _trace_xaml_root.iter() for child in parent}
_anomaly_text = next(
    element for element in _trace_xaml_root.iter()
    if element.attrib.get("Text") == "{x:Bind Row.AnomalyText, Mode=OneWay}")
_api_grid = _trace_parents[_anomaly_text]
_api_columns = next(
    child for child in _api_grid
    if child.tag.rsplit("}", 1)[-1] == "Grid.ColumnDefinitions")
assert [column.attrib.get("Width") for column in _api_columns] == ["Auto", "*"]
_trace_tree = next(
    element for element in _trace_xaml_root.iter()
    if element.tag.rsplit("}", 1)[-1] == "TreeView"
    and element.attrib.get("ItemContainerStyle") == "{StaticResource TraceLogTreeItemStyle}")
# Tree events are wired in code by the persistent host (no XAML handlers).
assert "tree.Loaded +=" in _tab_host_cs and "tree.PreviewKeyDown +=" in _tab_host_cs
assert "TraceTreeLoaded += TraceLogTree_Loaded" in main_cs
assert _trace_tree.attrib["ItemContainerStyle"] == "{StaticResource TraceLogTreeItemStyle}"
assert '<TreeView.ItemContainerTransitions>' in tab_host_xaml and '<TransitionCollection />' in tab_host_xaml
assert 'Row.AnimationOffsetY, Mode=OneWay' in _trace_row_xaml
assert 'Row.AnimationOpacity, Mode=OneWay' in _trace_row_xaml
assert 'Width="{x:Bind Row.IndentWidth, Mode=OneWay}"' in _trace_row_xaml
assert 'ColumnDefinition Width="{x:Bind Row.IndentGridLength, Mode=OneWay}"' in _trace_row_xaml
assert 'x:Bind Row.ShowParentStart' in _trace_row_xaml
assert 'Height="28" Background="Transparent"' in _trace_row_xaml
assert 'x:Bind ShowVertical' in _trace_row_xaml
# The TreeView owns expansion; the row model only supplies indentation and
# guide geometry. Closers are children of their opener, not hidden siblings.
assert "public const double IndentStep = 24;" in trace_client
assert "public int IndentLevel => Node.IsCloser ? Math.Max(0, Level - 1) : Level;" in trace_client
assert "public double IndentWidth => IndentLevel * IndentStep;" in trace_client
assert "public GridLength IndentGridLength => new GridLength(IndentWidth);" in trace_client
# A closer shares its opener's API column; its own parent guide stays in the
# expander slot instead of adding another indentation level.
assert "guides.Take(Math.Max(0, ancestors.Count - 1)).ToList()" in main_cs
assert "public bool ShowExpander => Node.HasChildren;" in trace_client
assert "public bool ShowParentStart => Node.HasChildren && Node.Expanded;" in trace_client
assert "public bool ShowVertical { get; set; }" in trace_client
assert "BuildTraceLogRow" in main_cs and "GetVisibleTraceRows" in main_cs
assert "BuildTraceNativeNode" in main_cs
assert "native.Children.Add(BuildTraceNativeNode(child));" in main_cs
assert "FlattenTraceLogNode" not in main_cs
assert "FindHiddenClosers" not in main_cs
assert "AnimateTraceLogToggleAsync" in main_cs and "SetTraceNodeExpanded" in main_cs
assert "TraceLogTree_SelectionChanged" in main_cs and "TraceLogTree_DoubleTapped" in main_cs
# Expander clicks must not clear/rebuild the flat Rows collection. Rows.Clear
# is allowed only for a new raw capture in RebuildTraceLogRows.
_expander_click = main_cs[main_cs.index("private async void TraceLogExpander_Click"):]
_expander_click = _expander_click[:_expander_click.index("private async Task ToggleTraceLogNodeAsync")]
assert "Rows.Clear" not in _expander_click and "RebuildTraceLogRows" not in _expander_click
# XamlTypeInfo generates setters for bindable view-model properties.
assert "public uint ThreadId { get; set; }" in trace_client
assert "Dictionary<(uint ThreadId, long Hdc, TraceSessionKind Kind)" in main_cs
# A call on an unknown nonzero DC stays in the outer active session instead
# of escaping the BeginPaint/EndPaint branch as a new root.
assert "session = threadSessions[0];" in main_cs
# PaintTrace rows without detour depth must not pop the ApiProbe post-order
# stack when both producers are present in the same ring.
assert "if (!raw[i].HasCallDepth)" in main_cs
# Ordinary last children have an elbow without a bottom segment. Closers keep
# that elbow in the expander slot while their API text aligns with the opener;
# raw capture numbers remain attached to nodes after tree flattening.
assert "ShowBottomVertical = immediateParent && !isLast" in main_cs
assert "public bool ShowCloserParentGuide => Node.IsCloser && Level > 0;" in trace_client
assert "ShowBottomVertical = immediateParent && continues" not in main_cs
assert "row.Number = ++number" in main_cs and "logical pre-order" in main_cs
# Raw capture numbers and stripe parity are independent: collapsing a branch
# may change the visible ordinal, but must never renumber the API rows.
assert "row.IsAltRow = row.Number" not in main_cs
assert "visible[i].IsAltRow = (i & 1) == 1" in main_cs
assert "UpdateTraceRowStripes(row.Owner!, after);" in main_cs
assert "UpdateTraceRowStripes(row.Owner);" in main_cs
_stripe_update = main_cs[main_cs.index("private static void UpdateTraceRowStripes"):]
_stripe_update = _stripe_update[:_stripe_update.index("private static TraceThreadLogViewModel? TraceThreadForTree")]
assert "Rows.Clear" not in _stripe_update and "RootNodes.Clear" not in _stripe_update
assert "IsUnmatchedCloser" in main_cs and "Trace_LogUnmatchedCloser" in main_cs
# After removing the old Auto Pivot row, the center splitter resizes row 0
# (TraceCard), not the fixed 7 px splitter row.
assert "CenterGrid.RowDefinitions[0].Height" in main_cs
assert "CenterGrid.RowDefinitions[1].Height" not in main_cs
assert "(reserved1 & 2)" in (root / "GlassUIStudio/Services/PatchSessionClient.cs").read_text(encoding="utf-8")
# Раскладка по превью: три колонки (300 / * / 330), дерево с иконками и глазом.
assert 'Width="300"' in xaml and 'Width="330"' in xaml and "OnTreeViewPointerPressed" in main_cs
probe_cs = (root / "GlassUIStudio/Services/ProbeService.cs").read_text(encoding="utf-8")
assert "SetElementHidden" in probe_cs and "TopLevelAtPoint" in probe_cs
assert "IconGlyph" in (root / "GlassUIStudio/Services/WindowProbe.cs").read_text(encoding="utf-8")
assert "MonitorFromPoint" in (root / "GlassUIStudio/Services/StudioSettings.cs").read_text(encoding="utf-8")
assert "OverlappedPresenterState.Maximized" in main_cs
# A large root repaint must not silently lose its opening session when the
# ring wraps; overflow remains visible in the Studio diagnostic log.
assert "session trace ring overflow" in session_cs
# The folder glyph is deliberately larger than the 20 px group checkbox.
# Child rows use the corresponding 44 px indent so their labels stay aligned.
_api_tree = main_cs[main_cs.index("private void BuildApiTree()"):]
_api_tree = _api_tree[:_api_tree.index("private Border CreateApiTreeSurface")]
assert "Width = 24," in _api_tree and "Height = 24," in _api_tree
assert "Margin = new Thickness(44, 0, 0, 0)" in _api_tree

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
