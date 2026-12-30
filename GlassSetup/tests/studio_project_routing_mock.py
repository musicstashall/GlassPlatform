#!/usr/bin/env python3
"""Portable checks for Studio launch routing (stage 7) and the HUD toggle.

The WinUI runtime and Windows APIs are not available in the portable
environment, so the models below mirror the C# rules, and source checks keep
the production paths (routing before window creation, session card fields,
HUD default, ribbon toggle) in place.
"""
from __future__ import annotations

from pathlib import Path
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


APP = read("GlassUIStudio/App.xaml.cs")
ROUTER = read("GlassUIStudio/Services/Project/StudioInstanceRouter.cs")
WORKSPACE = read("GlassUIStudio/Services/Project/ProjectWorkspace.cs")
DRAFT_SAVE = read("GlassUIStudio/MainWindow.DraftSave.cs")
PROBE_CS = read("GlassUIStudio/Services/ProbeService.cs")
MAIN_PROBE_CS = read("GlassUIStudio/MainWindow.Probe.cs")
XAML = read("GlassUIStudio/MainWindow.xaml")

checks = 0


def check(condition: bool, message: str) -> None:
    global checks
    assert condition, message
    checks += 1


# --- Static path normalization model ---------------------------------------
def normalize(path: str) -> str:
    """Mirror of StudioInstanceRouter.NormalizeProjectPath (no GetFullPath).

    On Windows GetFullPath also rewrites forward slashes to backslashes.
    """
    return path.strip().replace("/", "\\").rstrip("\\")


def paths_equal(left: str, right: str) -> bool:
    return normalize(left).casefold() == normalize(right).casefold()


check(paths_equal(r"C:\Docs\test.glassproj", r"c:\docs\TEST.glassproj"),
      "project paths compare case-insensitively")
check(paths_equal("C:/Docs/test.glassproj", r"C:\Docs\test.glassproj"),
      "separator style must not matter")
check(paths_equal(r"C:\Docs\test.glassproj" + "\\", r"c:\docs\test.glassproj"),
      "a trailing separator must not matter")
check(not paths_equal(r"C:\Docs\a.glassproj", r"C:\Docs\b.glassproj"),
      "different projects must not match")
check(not paths_equal(r"C:\Docs\a.glassproj", ""), "an empty session path never matches")


# --- Candidate selection model --------------------------------------------
# A candidate routes only when the project path matches, the process is alive
# and its start time equals the recorded one (pid reuse guard).
def routes(session: dict | None, wanted: str) -> bool:
    if session is None or not session["project"]:
        return False
    if not paths_equal(session["project"], wanted):
        return False
    return session["alive"] and session["start_ticks"] == session["recorded_ticks"]


WANTED = r"C:\Docs\test.glassproj"
BASE = {"project": r"c:\docs\Test.glassproj", "alive": True,
        "start_ticks": 5, "recorded_ticks": 5}

check(routes(BASE, WANTED) is True, "a live instance with the same project routes")
check(routes({**BASE, "project": ""}, WANTED) is False,
      "an instance without an open project never routes")
check(routes({**BASE, "alive": False}, WANTED) is False,
      "a dead process is ignored")
check(routes({**BASE, "start_ticks": 9}, WANTED) is False,
      "a reused pid is ignored")
check(routes({**BASE, "project": r"C:\Docs\other.glassproj"}, WANTED) is False,
      "another project opens a new instance")


# --- Source: routing ------------------------------------------------------
check("StudioInstanceRouter.TryFindOpenInstance" in APP and "TryRouteToOpenInstance" in APP,
      "App must look for an already open instance")
route_index = APP.index("TryRouteToOpenInstance(projectArgument)")
window_index = APP.index("_window = new MainWindow();")
check(route_index < window_index,
      "routing must run before the main window (and its workspace) is created")
check("Environment.Exit(0);" in APP,
      "a routed launch must terminate the second process")
check("ResolveProjectArgument(commandLine)" in APP,
      "the project argument must be resolved once for routing and opening")
check("StudioInstanceRouter.TryActivate(session)" in APP,
      "a routed launch must activate the existing window")
check("did not come to front; starting a new instance" in APP,
      "a failed activation must fall back to a new instance")
check("ProjectWorkspace.TryReadSessionInfo" in ROUTER,
      "the router must read session cards")
check("process.StartTime.ToUniversalTime().Ticks == session.OwnerStartTicks" in ROUTER,
      "the router must guard against pid reuse")
check("NativeMethods.IsIconic(hwnd)" in ROUTER and "SW_RESTORE" in ROUTER,
      "a minimized studio window must be restored")
check("Directory.GetDirectories(ProjectWorkspace.BaseRoot)" in ROUTER,
      "the router must scan the workspace roots")
check("public void WriteSessionInfo(string projectPath, IntPtr mainWindow)" in WORKSPACE,
      "the session card writer is missing")
for field in ("Pid", "OwnerStartTicks", "ProjectPath", "MainWindow"):
    check(field in read("GlassUIStudio/Services/Project/ProjectJson.cs"),
          f"the session card must carry {field}")
check("WriteProjectSessionInfo();" in DRAFT_SAVE,
      "the studio must write its session card at startup (empty project path)")


# --- Source: HUD toggle ---------------------------------------------------
check("private volatile bool _hudEnabled;" in PROBE_CS,
      "the HUD flag must be visible to the overlay thread")
check("public bool HudEnabled" in PROBE_CS,
      "ProbeService must expose the HUD toggle")
check("WM_PROBE_SET_HUD" in PROBE_CS and "HandleSetHud" in PROBE_CS,
      "toggling the HUD must be applied on the overlay thread")
check("private void ShowHudRendered(bool interact)" in PROBE_CS,
      "HUD painting must have a single entry point")
check("if (_hud == IntPtr.Zero || !_hudEnabled)" in PROBE_CS,
      "a disabled HUD must never be shown")
check("private bool _hudEnabled;" not in PROBE_CS,
      "the HUD flag must stay volatile")
check("_hudEnabled = true" not in PROBE_CS and "HudEnabled = true" not in PROBE_CS,
      "the HUD must not be enabled by default")

xaml = ET.fromstring(XAML)
namespace = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
xname = "{http://schemas.microsoft.com/winfx/2006/xaml}Name"
toggles = [element for element in xaml.iter(f"{namespace}AppBarToggleButton")]
check(any(toggle.get(xname) == "HudToggle" for toggle in toggles),
      "the ribbon must carry a HUD toggle")
check(any(toggle.get(xname) == "PlatformToggleButton" for toggle in toggles),
      "the platform toggle must stay in the ribbon")
hud_index = XAML.index('x:Name="HudToggle"')
platform_index = XAML.index('x:Name="PlatformToggleButton"')
check(hud_index < platform_index, "the HUD toggle must sit left of the platform toggle")
check('IsChecked="False"' in XAML[hud_index - 200:hud_index + 200],
      "the HUD toggle must start unchecked (visibility is not persisted)")
check("HudToggle.Label = T(\"Hud_ToggleLabel\");" in MAIN_PROBE_CS,
      "the HUD label must be localized")
check("ToolTipService.SetToolTip(HudToggle, T(\"Hud_ToggleTooltip\"));" in MAIN_PROBE_CS,
      "the HUD toggle needs a localized tooltip")
check("_probe.HudEnabled = enabled;" in MAIN_PROBE_CS,
      "the toggle must drive the probe HUD flag")

# Localization bundles carry both new keys.
for language in ("en-US", "ru-RU"):
    resw = read(f"GlassUIStudio/Strings/{language}/Resources.resw")
    for key in ("Hud_ToggleLabel", "Hud_ToggleTooltip", "Status_HotkeyUnavailable"):
        check(f'name="{key}"' in resw, f"{language} is missing {key}")

print(f"studio_project_routing_mock: {checks} checks passed")
