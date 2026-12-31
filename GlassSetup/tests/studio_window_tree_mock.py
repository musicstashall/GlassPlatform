#!/usr/bin/env python3
"""Portable checks for the window-tree markers, the element card source and the
node menu geometry.

No Windows and no WinUI runtime is available here, so the marker precedence is
mirrored in a small model and the production paths are pinned as source/XAML
checks.

Contract:
- the markers of the window tree speak about the target window and nothing else:
  a minimized target turns them amber (it exists, it is just not on screen), a
  destroyed window keeps the red `missing` marker, and no row is ever dimmed or
  disabled because of the window state;
- the element card says where its geometry comes from — `live` or a stored
  snapshot (window minimized / closed) — so stored sizes are never presented as
  the current ones;
- a snapshot tree is fully selectable without a window, and the studio returns
  to the live tree by itself once the target window is on screen again;
- the chevron menu of a node is as wide as its content, and the badge, chevron
  and eye of a row stand packed together.
"""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


PROBE = read("GlassUIStudio/Services/WindowProbe.cs")
WINDOW_TREE = read("GlassUIStudio/MainWindow.WindowTree.cs")
PROJECT_MODE = read("GlassUIStudio/MainWindow.ProjectMode.cs")
DRAFT_MARKS = read("GlassUIStudio/MainWindow.DraftMarks.cs")
INSPECTOR = read("GlassUIStudio/MainWindow.Inspector.cs")
XAML = read("GlassUIStudio/MainWindow.xaml")
DOCS = read("GlassUIStudio/docs/StudioUi.md")

checks = 0


def check(condition: bool, message: str) -> None:
    global checks
    assert condition, message
    checks += 1


# --- 1. Marker precedence --------------------------------------------------
def marker(target: str, node: str) -> str:
    """Mirror of WindowNode.VisibilityBrush: the target overlay wins."""
    if target == "minimized":
        return "amber"
    return {"visible": "green", "hidden": "grey", "missing": "red"}[node]


assert marker("minimized", "visible") == "amber"
assert marker("minimized", "missing") == "amber"
assert marker("live", "visible") == "green"
assert marker("absent", "missing") == "red"
assert marker("absent", "hidden") == "grey"

check("public static readonly Brush MinimizedMarkerBrush" in PROBE,
      "a minimized target needs its own marker brush")
check("0xE8, 0xA3, 0x3D" in PROBE, "the minimized marker is amber")
check("public Brush VisibilityBrush => _targetMinimized ? MinimizedMarkerBrush : _visibilityKind switch" in PROBE,
      "the minimized overlay must win over the computed node state")
check("_targetMinimized || _visibilityKind != \"visible\"" in PROBE,
      "a minimized target shows the closed eye")
check("NodeOpacity" not in PROBE and "IsOffline" not in PROBE,
      "rows are never dimmed for the window state; only the markers speak")
check("NodeOpacity" not in XAML, "the node row must not bind an offline opacity")

WINDOW_CHECKS = WINDOW_TREE[WINDOW_TREE.index("private enum TargetWindowState"):
                            WINDOW_TREE.index("private void ApplyGlyphs(")]
for state in ("Live", "Minimized", "Absent"):
    check(state in WINDOW_CHECKS, f"the target window state must know {state}")
check("NativeMethods.IsIconic(root.Hwnd)" in WINDOW_CHECKS,
      "a live tree reads the state of its own root")
check("FindLiveTargetRoot(exe)" in WINDOW_CHECKS,
      "a snapshot tree resolves the target by the project exe")
check("SetTargetMinimized(node, minimized)" in WINDOW_CHECKS or
      "SetTargetMinimized(root, CurrentTargetWindowState()" in WINDOW_CHECKS,
      "the state is applied to the whole tree")
SET_MIN = WINDOW_TREE[WINDOW_TREE.index("private static void SetTargetMinimized"):
                      WINDOW_TREE.index("private void ApplyGlyphs(")]
check("node.TargetMinimized = minimized;" in SET_MIN,
      "applying the state only touches the model flag")
check("foreach (var child in node.Children)" in SET_MIN,
      "every node of the tree carries the state")
GLYPHS = WINDOW_TREE[WINDOW_TREE.index("private void ComputeNodeGlyphs"):
                     WINDOW_TREE.index("private enum TargetWindowState")]
check("ApplyTargetWindowMarkers(root);" in GLYPHS,
      "a freshly built tree gets the target state at once")
AVAILABILITY = WINDOW_TREE[WINDOW_TREE.index("private void RefreshCapturedTargetAvailability"):
                           WINDOW_TREE.index("private void ClearCapturedTarget")]
check("ApplyTargetWindowMarkers(root);" in AVAILABILITY,
      "the availability timer keeps the markers in step with the window")

# --- 2. No window required --------------------------------------------------
CLICK = WINDOW_TREE[WINDOW_TREE.index("private void WindowTreeView_ItemInvoked"):
                    WINDOW_TREE.index("private void SelectNodeForEditing")]
check("var snapshotTree = IsShowingSnapshotTree();" in CLICK,
      "the node click must know whether the shown tree is a snapshot")
check("if (!snapshotTree && !HasStoredDraftTraces(node))" in CLICK,
      "a snapshot tree selects nodes that have no stored trace")
check('T(snapshotTree ? "Status_SnapshotNode" : "Status_OfflineNodeTrace")' in CLICK,
      "a snapshot selection says so instead of claiming a stored trace")

# --- 3. Element card names its geometry source -----------------------------
check("public string GeometrySource { get; set; } = \"\";" in PROBE,
      "the element must carry the source of its geometry")
ROWS = INSPECTOR[INSPECTOR.index("private static List<CallParamRow> BuildElementParamRows"):
                 INSPECTOR.index("private static string FormatStyleValue")]
check('Name = "Geometry"' in ROWS, "the element card needs a Geometry row")
check("snapshot · " in ROWS and '"live"' in ROWS,
      "the row tells live from a stored snapshot")
OFFLINE = DRAFT_MARKS[DRAFT_MARKS.index("private WindowElement OfflineDraftElement"):
                      DRAFT_MARKS.index("private void OpenNodeTraceFlyout")]
check('GeometrySource = node.TargetMinimized ? "window minimized" : "window closed"' in OFFLINE,
      "a snapshot names why it is a snapshot")
PARKED = DRAFT_MARKS[DRAFT_MARKS.index("private WindowElement DraftElementForNode"):
                     DRAFT_MARKS.index("private WindowElement OfflineDraftElement")]
check('live.GeometrySource = "window minimized";' in PARKED,
      "a minimized live tree also reports the stored geometry")

# --- 4. The frame returns to the live tree by itself -----------------------
MONITOR = PROJECT_MODE[PROJECT_MODE.index("private DispatcherTimer? _projectTargetTimer;"):
                       PROJECT_MODE.index("// Закрытие проекта")]
check("private DispatcherTimer? _projectTargetTimer;" in MONITOR,
      "the target state is polled while a project is open")
check("RefreshProjectTargetWindowState();" in MONITOR,
      "starting the monitor applies the state at once")
check("ShowMinimizedTargetNotice();" in MONITOR and "HideMinimizedTargetNotice();" in MONITOR,
      "the minimized notice follows the same state")
check("state != TargetWindowState.Live || !IsShowingSnapshotTree()" in MONITOR,
      "only a snapshot is replaced by a live bind")
check("TryBindLiveProjectTargetAsync(manifest)" in MONITOR,
      "the live tree comes back through the open's own bind path")
check("if (_customCapturing || _traceAnalysisRunning)" in MONITOR,
      "a capture or an analysis is never rebuilt under itself")
check("ResetTraceListsForProject();" in MONITOR,
      "the returned live tree resets the project's trace lists, as a late bind does")
OPEN = PROJECT_MODE[PROJECT_MODE.index("private async Task OpenProjectFileAsync"):
                    PROJECT_MODE.index("private bool IsShowingSnapshotTree")]
check("StartProjectTargetMonitoring();" in OPEN,
      "opening a project starts the monitor")
CLOSE = PROJECT_MODE[PROJECT_MODE.index("public void CloseProject()"):]
check("StopProjectTargetMonitoring();" in CLOSE[:CLOSE.index("StudioLog.Info")],
      "closing the project stops the monitor")
BIND = PROJECT_MODE[PROJECT_MODE.index("private async Task<bool> TryBindLiveProjectTargetAsync"):
                    PROJECT_MODE.index("private async Task<bool> BindLiveProjectTargetCoreAsync")]
check("if (_projectLiveBindRunning)" in BIND and "finally" in BIND,
      "the second bind entrance is guarded and always released")

# --- 5. Node menu width and the packed right edge -------------------------
FLYOUT = DRAFT_MARKS[DRAFT_MARKS.index("private void OpenNodeTraceFlyout"):
                     DRAFT_MARKS.index("private Grid MakeFlyoutMenuRow")]
check("MinWidth = 300" not in FLYOUT,
      "the node menu width must come from its content")

ROW = XAML[XAML.index("<TreeView x:Name=\"WindowTreeView\""):]
ROW = ROW[:ROW.index("</TreeView>")]
check("Content.NodeOpacity" not in ROW, "the row must not be dimmed")
ACTIONS = ROW[ROW.index("<StackPanel Grid.Column=\"3\""):ROW.index("</StackPanel>")]
check(ACTIONS.index("Content.TraceBadgeText") < ACTIONS.index("NodeTraceButton"),
      "the trace counter sits right before the chevron")
check('Padding="3,2"' in ACTIONS and 'MinWidth="0"' in ACTIONS,
      "the chevron and the eye keep no wide default padding")
check(ACTIONS.count('Margin="0,0,2,0"') == 2,
      "the counter and the unsaved dot leave only a hair between them and the chevron")

# --- 6. Localization and docs --------------------------------------------
for language in ("en-US", "ru-RU"):
    resw = read(f"GlassUIStudio/Strings/{language}/Resources.resw")
    check('name="Status_SnapshotNode"' in resw, f"{language} is missing Status_SnapshotNode")
check("amber" in DOCS and "snapshot · window minimized" in DOCS,
      "the docs must state the marker and the geometry rules")

print(f"studio_window_tree_mock: {checks} checks passed")
