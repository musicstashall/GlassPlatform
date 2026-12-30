#!/usr/bin/env python3
"""Portable checks for the Studio trace-view/selection sync and closable notices.

The WinUI runtime is not available in the portable environment, so the small
models below mirror the rules implemented in C#, and source/XAML checks ensure
the production files keep the corresponding paths.

Rules under test
----------------
1. Selecting a window-tree node shows that node's stored trace for the mode
   held by the combo box, and moves the combo box to a stored mode when the
   current mode has no trace (current mode wins, otherwise the newest header).
2. Picking a stored trace row in a node menu moves the combo box to that mode
   without loading the view twice.
3. Selecting a mode in the combo box by the user shows the stored trace of that
   (node, mode), including the empty list for a missing trace.
4. Notice bars are closable; a dismissed bar stays hidden until its condition
   changes and then shows again.
"""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


DRAFT_LOAD = read("GlassUIStudio/MainWindow.DraftLoad.cs")
WINDOW_TREE = read("GlassUIStudio/MainWindow.WindowTree.cs")
DRAFT_MARKS = read("GlassUIStudio/MainWindow.DraftMarks.cs")
PATCH = read("GlassUIStudio/MainWindow.Patch.cs")
PROJECT_MODE = read("GlassUIStudio/MainWindow.ProjectMode.cs")
PROBE = read("GlassUIStudio/MainWindow.Probe.cs")
MAIN_XAML_CS = read("GlassUIStudio/MainWindow.xaml.cs")
XAML = read("GlassUIStudio/MainWindow.xaml")

checks = 0


def check(condition: bool, message: str) -> None:
    global checks
    assert condition, message
    checks += 1


# --- 1. Mode picker model ---------------------------------------------------
# Mirror of PickStoredTraceMode: current mode if it has a stored trace, else
# the newest trace by capture time, else the lowest mode id.
DEFAULT, HOVER, SCROLL, SELECT, CUSTOM = 0, 1, 2, 3, 4


def pick_mode(stored: dict[int, str], current: int) -> int | None:
    """stored: mode -> ISO timestamp (the header's CapturedUtc)."""
    if not stored:
        return None
    if current in stored:
        return current
    best_mode = -1
    best_time = ""
    for mode in sorted(stored):
        captured = stored[mode]
        if best_mode >= 0 and captured <= best_time:
            continue
        best_mode = mode
        best_time = captured
    return best_mode if best_mode >= 0 else sorted(stored)[0]


check(pick_mode({}, DEFAULT) is None, "empty node keeps the user's mode")
check(pick_mode({DEFAULT: "2026-12-30T10:00:00"}, DEFAULT) == DEFAULT,
      "current mode with a trace wins")
check(pick_mode({DEFAULT: "2026-12-30T10:00:00", HOVER: "2026-12-30T11:00:00"}, DEFAULT) == DEFAULT,
      "current mode wins even when another trace is newer")
check(pick_mode({HOVER: "2026-12-30T11:00:00"}, DEFAULT) == HOVER,
      "combo follows the only stored trace")
check(pick_mode({HOVER: "2026-12-30T11:00:00", SCROLL: "2026-12-30T12:00:00"}, DEFAULT) == SCROLL,
      "combo follows the newest stored trace")
check(pick_mode({HOVER: "2026-12-30T12:00:00", SCROLL: "2026-12-30T11:00:00"}, DEFAULT) == HOVER,
      "newest wins regardless of mode order")
check(pick_mode({CUSTOM: "2026-12-30T09:00:00"}, HOVER) == CUSTOM,
      "a custom trace also drives the combo")


# --- 2. Source: picker, guarded combo setter, sync call sites ---------------
check("private bool _syncingStimulusMode;" in DRAFT_LOAD,
      "combo sync guard field is missing")
check("private int? PickStoredTraceMode(WindowNode? node, WindowElement info)" in DRAFT_LOAD,
      "PickStoredTraceMode is missing")
check("if (modes.Contains(current))" in DRAFT_LOAD,
      "the current mode must win when it has a stored trace")
check("header.CapturedUtc" in DRAFT_LOAD and "TryReadTraceCapturedUtc" in DRAFT_LOAD,
      "newest-trace selection must read the header")
check("private void SyncStimulusModeToStoredTrace(WindowNode? node, WindowElement info)" in DRAFT_LOAD,
      "SyncStimulusModeToStoredTrace is missing")
check("private void SelectStimulusMode(int mode)" in DRAFT_LOAD,
      "SelectStimulusMode is missing")
check("_syncingStimulusMode = true;" in DRAFT_LOAD and "_syncingStimulusMode = false;" in DRAFT_LOAD,
      "the guarded setter must toggle the sync flag in try/finally")

# Both tree-click branches must sync the combo before loading the trace.
sync_before_load = WINDOW_TREE.count(
    "SyncStimulusModeToStoredTrace(node, info);\n            LoadStoredTraceForNode(info, node);")
check(sync_before_load == 2, f"both ItemInvoked branches must sync then load, found {sync_before_load}")

# The node menu row sets the combo through the guarded setter (one load only).
check("SelectStimulusMode(mode);\n                    LoadStoredTraceForNode(DraftElementForNode(node), node);"
      in DRAFT_MARKS,
      "node menu row must use SelectStimulusMode before loading")
check("TraceStimulusCombo.SelectedIndex = mode;" not in DRAFT_MARKS,
      "node menu row must not set SelectedIndex directly")

# A user-driven combo change loads the stored trace of that (node, mode).
check("if (!_syncingStimulusMode && _selected is { } selected)" in PATCH,
      "the combo handler must load the stored trace for the selected node")
check("LoadStoredTraceForNode(selected, _selectedNode);" in PATCH,
      "the combo handler must reuse the normal stored-trace loader")

# The loader's missing-trace branch still shows an empty list (agreed rule).
check("ReplaceTraceStore(Array.Empty<TraceRawEntry>());" in DRAFT_LOAD,
      "a missing trace must still clear the view")


# --- 3. Notices: closable and state-scoped dismissal ------------------------
def notice_visible(dismissed: bool, condition: bool) -> bool:
    """Mirror of the bar rules: no condition -> hidden and reset."""
    return condition and not dismissed


check(notice_visible(False, True) is True, "a fresh condition shows the bar")
check(notice_visible(True, True) is False, "a dismissed bar stays hidden")
check(notice_visible(True, False) is False, "no condition keeps the bar hidden")
# Dismissal is dropped exactly when the condition disappears.
state = {"dismissed": True, "condition": True}
if not state["condition"]:
    state["dismissed"] = False
check(state["dismissed"] is True, "dismissal survives while the condition holds")
state["condition"] = False
if not state["condition"]:
    state["dismissed"] = False
check(notice_visible(state["dismissed"], True) is True,
      "the bar shows again after the condition changed")

check('IsClosable="True"' in XAML, "notice bars must be closable")
check('CloseButtonClick="ArchWarningBar_CloseButtonClick"' in XAML,
      "arch warning bar needs its close handler")
check('CloseButtonClick="ProjectNoticeBar_CloseButtonClick"' in XAML,
      "project notice bar needs its close handler")
check("private long _archWarningDismissedHwnd;" in MAIN_XAML_CS,
      "arch warning dismissal must be scoped to a window")
check("ArchWarningBar_CloseButtonClick(InfoBar sender, object args)" in PROBE,
      "arch warning close handler is missing")
check("_archWarningDismissedHwnd = _archMismatchInfo?.Hwnd.ToInt64() ?? 0;" in PROBE,
      "arch warning close handler must remember the window")
check("_archWarningDismissedHwnd = 0;" in PROBE,
      "arch warning dismissal must reset when the condition clears")

# Dismissal is addressed to the shown notice, never to the bar as a whole.
check("private enum ProjectNoticeKind { None, Foreign, Minimized }" in PROJECT_MODE,
      "project notice kind is missing")
check("private long _noticeDismissedHwnd;" in PROJECT_MODE and
      "private bool _minimizedNoticeDismissed;" in PROJECT_MODE,
      "project notice dismissals must be per kind")
check("Microsoft.UI.Xaml.Controls.InfoBar sender, object args" in PROJECT_MODE,
      "project notice close handler is missing")
check("_minimizedNoticeDismissed = true;" in PROJECT_MODE and
      "_noticeKind == ProjectNoticeKind.Foreign && _lastTargetRejected is { } rejected" in PROJECT_MODE,
      "close handler must dismiss the notice it actually shows")
check("_noticeDismissedHwnd = rejected.Hwnd.ToInt64();" in PROJECT_MODE,
      "a dismissed foreign notice must be scoped to its hwnd")
check("if (_noticeDismissedHwnd != 0 && _noticeDismissedHwnd == foreignHwnd)" in PROJECT_MODE,
      "a dismissed foreign notice must not be re-shown for the same window")
check("manifest is null || _minimizedNoticeDismissed" in PROJECT_MODE,
      "a dismissed minimized notice must not be re-shown")
check("_noticeDismissedHwnd = 0;" in PROJECT_MODE and
      "_minimizedNoticeDismissed = false;" in PROJECT_MODE,
      "project notice dismissals must reset")


def arch_visible(dismissed_hwnd: int, hwnd: int) -> bool:
    """Mirror of UpdateArchWarning after the mismatch check."""
    return not (dismissed_hwnd != 0 and dismissed_hwnd == hwnd)


check(arch_visible(0x10, 0x10) is False, "the same window stays dismissed")
check(arch_visible(0x10, 0x20) is True, "another window shows the bar again")
check(arch_visible(0, 0x10) is True, "a fresh mismatch shows the bar")

print(f"studio_trace_sync_mock: {checks} checks passed")
