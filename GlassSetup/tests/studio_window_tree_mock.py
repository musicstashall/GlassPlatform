#!/usr/bin/env python3
"""Portable checks for the window-tree markers, the element card source and the
node menu geometry.

No Windows and no WinUI runtime is available here, so the marker precedence is
mirrored in a small model and the production paths are pinned as source/XAML
checks.

Contract:
- the markers of the window tree speak about the target window and nothing else:
  a minimized target turns them amber (it exists, it is just not on screen), a
  node the application hid stays grey (it was hidden before the window was
  minimized, so the window state is not its story), a destroyed window keeps the
  red `missing` marker, and no row is ever dimmed or disabled because of the
  window state;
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
    """Mirror of WindowNode.VisibilityBrush: the target overlay wins, except
    over a node the application hid itself."""
    if target == "minimized" and node != "hidden":
        return "amber"
    return {"visible": "green", "hidden": "grey", "missing": "red"}[node]


check(marker("minimized", "visible") == "amber",
      "a minimized target turns the shown nodes amber")
check(marker("minimized", "missing") == "amber",
      "a minimized target keeps a vanished node amber, not red")
check(marker("minimized", "hidden") == "grey",
      "a hidden node stays grey when the target is minimized")
check(marker("live", "visible") == "green", "a shown node is green")
check(marker("absent", "missing") == "red", "a closed target is red")
check(marker("absent", "hidden") == "grey", "a hidden node stays grey with the target closed")

check("public static readonly Brush MinimizedMarkerBrush" in PROBE,
      "a minimized target needs its own marker brush")
check("0xE8, 0xA3, 0x3D" in PROBE, "the minimized marker is amber")
check("public static readonly Brush HiddenMarkerBrush" in PROBE,
      "the hidden marker needs its own grey brush")
check("0x9C, 0x9C, 0x9C" in PROBE, "the hidden marker is grey")
check('_targetMinimized && _visibilityKind != "hidden"' in PROBE,
      "the minimized overlay must not repaint a node the application hid")
check('"hidden" => HiddenMarkerBrush,' in PROBE,
      "the hidden state keeps the grey brush under the overlay")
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
check("NativeMethods.IsWindow(root.Hwnd)" in WINDOW_CHECKS,
      "a dead root window can no longer pass for a live target")


def target_state(window_exists: bool, iconic: bool) -> str:
    """Mirror of CurrentTargetWindowState for a live tree."""
    if not window_exists:
        return "absent"
    return "minimized" if iconic else "live"


assert target_state(True, False) == "live"
assert target_state(True, True) == "minimized"
# Закрытое окно не бывает «свёрнутым»: исчезнувший HWND — это отсутствие цели.
assert target_state(False, True) == "absent"

SNAPSHOT = PROJECT_MODE[PROJECT_MODE.index("private bool IsShowingSnapshotTree() =>"):]
SNAPSHOT = SNAPSHOT[:SNAPSHOT.index(";\n")]
check("!NativeMethods.IsWindow(_treeRoot.Hwnd)" in SNAPSHOT,
      "a tree left over from a closed window counts as a snapshot again")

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
check("UpdateProjectTargetState(state);" in MONITOR,
      "the tick owns the target-window flags; no notice decides them on its own")
check("ShowMinimizedTargetNotice();" not in MONITOR and "HideMinimizedTargetNotice();" not in MONITOR,
      "the tick reconciles the notices instead of showing or hiding one by itself")
check("state != TargetWindowState.Live || !IsShowingSnapshotTree()" in MONITOR,
      "only a snapshot is replaced by a live bind")
check("TryBindLiveProjectTargetAsync(manifest)" in MONITOR,
      "the live tree comes back through the open's own bind path")
check("if (_customCapturing || _traceAnalysisRunning)" in MONITOR,
      "a capture or an analysis is never rebuilt under itself")
check("ResetTraceListsForProject();" in MONITOR,
      "the returned live tree resets the project's trace lists, as a late bind does")
check("ApplyProjectTreeAvailability(state);" in MONITOR,
      "the tick reports the state to the tree itself, not only to the notices")
AVAIL = PROJECT_MODE[PROJECT_MODE.index("private void ApplyProjectTreeAvailability(TargetWindowState state)"):
                     PROJECT_MODE.index("// Живой бинд по возвращении окна")]
check("WindowProbe.MarkWindowTreeUnavailable(root);" in AVAIL,
      "a closed target marks every row missing")
check("WindowProbe.RefreshWindowTreeAvailability(root);" in AVAIL,
      "the returning target restores the real markers")
check("if (_projectTreeUnavailable)" in AVAIL,
      "the transition is handled once, not on every tick")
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

# --- 5. One target state; no notice outlives it ---------------------------


def reconcile(found: bool, minimized: bool, notices: set[str]) -> set[str]:
    """Mirror of ApplyProjectTargetNotices: what exists after one pass."""
    if found:
        notices.discard("target-missing")
    elif "target-missing" not in notices:
        # Already announced: showing it again would restart the card's dwell.
        notices.add("target-missing")
    if found and minimized:
        if "minimized" not in notices:
            notices.add("minimized")
    else:
        notices.discard("minimized")
    return notices


assert reconcile(False, False, set()) == {"target-missing"}
assert reconcile(True, False, {"target-missing"}) == set()
assert reconcile(True, True, {"target-missing"}) == {"minimized"}
assert reconcile(False, False, {"target-missing", "minimized"}) == {"target-missing"}
assert reconcile(True, True, {"target-missing", "minimized"}) == {"minimized"}


def pins(condition: bool | None) -> bool:
    """Mirror of PinNoticeIfAnnounced: a notice with a gone condition is dropped."""
    return condition is None or condition


assert pins(None) and pins(True) and not pins(False)

STATE = PROJECT_MODE[PROJECT_MODE.index("private bool _projectTargetFound;"):
                     PROJECT_MODE.index("private void HideProjectTargetMissingNotice()")]
check("private bool _projectTargetFound;" in STATE,
      "the target window is one boolean state: found or not")
check("private bool _projectTargetMinimized;" in STATE,
      "the state also says whether the found window is minimized")
check("_projectTargetFound = state != TargetWindowState.Absent;" in STATE and
      "_projectTargetMinimized = state == TargetWindowState.Minimized;" in STATE,
      "the auto-find is the only writer of the state")
check("HideProjectTargetMissingNotice();" in STATE and
      "private void HideProjectTargetMissingNotice() => HideNotice(TargetMissingNoticeKey);" in PROJECT_MODE,
      "finding the window destroys the missing-target notice completely")
check("else if (!_notices.ContainsKey(TargetMissingNoticeKey))" in STATE,
      "a standing notice is not re-announced every second")
check("condition: () => !_projectTargetFound" in STATE,
      "the missing-target notice dies with its condition")
check("condition: () => _projectTargetMinimized" in STATE,
      "the minimized-target notice dies with its condition")
check("UpdateProjectTargetState(CurrentTargetWindowState());" in PROJECT_MODE,
      "a language switch and the rejected-target path reconcile the same state")
check("UpdateProjectTargetState(TargetWindowState.Absent);" in PROJECT_MODE,
      "a failed search states that the window is gone before it announces it")

NOTICES = read("GlassUIStudio/MainWindow.Notices.cs")
check("public Func<bool>? Condition;" in NOTICES,
      "a notice carries the condition it was raised for")
check("Condition = condition," in NOTICES,
      "ShowNotice accepts that condition")
PIN = NOTICES[NOTICES.index("private void PinNoticeIfAnnounced(StudioNotice notice)"):
              NOTICES.index("private void PinNotice(StudioNotice notice)")]
check("if (notice.Condition is { } condition && !condition())" in PIN and
      "HideNotice(notice.Key);" in PIN,
      "a card retiring into the regular place re-checks whether the window is already found")
NEXT = NOTICES[NOTICES.index("private void ShowNextMirrorNotice()"):
               NOTICES.index("private void AdvanceMirror(bool instant = false)")]
check("if (notice.Condition is { } condition && !condition())" in NEXT and
      "_notices.Remove(key);" in NEXT,
      "a queued notice whose condition is gone never becomes a card")
check("UpdateProjectTargetState(NativeMethods.IsIconic(root)" not in PROJECT_MODE and
      "UpdateProjectTargetState(minimized" in PROJECT_MODE,
      "the live bind sets the state the moment the window is found")
check("_projectTargetFound = false;" in CLOSE,
      "a closed project has no target state")

# --- 6. Node menu width and the packed right edge -------------------------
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

# --- 7. Localization and docs --------------------------------------------
for language in ("en-US", "ru-RU"):
    resw = read(f"GlassUIStudio/Strings/{language}/Resources.resw")
    check('name="Status_SnapshotNode"' in resw, f"{language} is missing Status_SnapshotNode")
check("amber" in DOCS and "snapshot · window minimized" in DOCS,
      "the docs must state the marker and the geometry rules")

print(f"studio_window_tree_mock: {checks} checks passed")
