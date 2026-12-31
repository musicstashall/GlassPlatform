#!/usr/bin/env python3
"""Portable checks for multi-window capture (window groups).

No Windows and no WinUI runtime is available here, so the one-to-one pairing of
stored window-map roots with live windows is mirrored in a small model and the
production paths are pinned as source checks.

Contract:
- capture is additive: a new independent root window of the target process adds
  a node group to the shown forest instead of replacing the previous tree;
- a window is recognised by its model (root class, title, hierarchy shape), not
  by its handle: reopening the same window updates its group in place, a
  different model becomes a new group, and nothing is stored as a handle;
- stored map ids are handed out one-to-one: two windows of the same class never
  share one stored entry, so one Explorer folder cannot steal another's traces;
- the 1 s monitor and the notices work per group: closing one window keeps the
  others live and produces one aggregate notice, not one per window.
"""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


WINDOW_MAP = read("GlassUIStudio/Services/Project/WindowMap.cs")
GROUPS = read("GlassUIStudio/MainWindow.WindowGroups.cs")
PROBE = read("GlassUIStudio/Services/WindowProbe.cs")
PROJECT_MODE = read("GlassUIStudio/MainWindow.ProjectMode.cs")
WINDOW_TREE = read("GlassUIStudio/MainWindow.WindowTree.cs")
DRAFT_SAVE = read("GlassUIStudio/MainWindow.DraftSave.cs")
DRAFT_LOAD = read("GlassUIStudio/MainWindow.DraftLoad.cs")
PLAN = read("GlassUIStudio/docs/WindowGroupsPlan.md")

checks = 0


def check(condition: bool, message: str) -> None:
    global checks
    assert condition, message
    checks += 1


# --- 1. Pairing model -------------------------------------------------------
class Stored:
    """One stored window-map root."""

    def __init__(self, ident: str, cls: str, title: str) -> None:
        self.id = ident
        self.cls = cls
        self.title = title


class LiveWindow:
    def __init__(self, cls: str, title: str) -> None:
        self.cls = cls
        self.title = title


def title_score(stored: str, live: str) -> int:
    """Mirror of WindowMap.TitleScore: exact 2, trimmed/case 1, else 0."""
    if stored == live:
        return 2
    if stored.strip() and stored.strip().lower() == live.strip().lower():
        return 1
    return 0


def best_stored_root(stored: list[Stored], live: LiveWindow, claimed: set[str]):
    """Mirror of WindowMap.BestStoredRoot: class filter, title signal, claim."""
    best = None
    best_score = -1
    for entry in stored:
        if entry.id in claimed or entry.cls != live.cls:
            continue
        score = title_score(entry.title, live.title)
        if score > best_score:
            best = entry
            best_score = score
    return best


def resolve(stored: list[Stored], live: list[LiveWindow]) -> tuple[dict[int, str], list[str]]:
    """Mirror of WindowMap.ResolveGroupIds: one stored root per live window."""
    claimed: set[str] = set()
    bound: dict[int, str] = {}
    fresh = 0
    for window in live:
        entry = best_stored_root(stored, window, claimed)
        if entry is None:
            fresh += 1
            bound[id(window)] = f"fresh{fresh}"
            continue
        claimed.add(entry.id)
        bound[id(window)] = entry.id
    dead = [entry.id for entry in stored if entry.id not in claimed]
    return bound, dead


assert title_score("Documents", "Documents") == 2
assert title_score("Documents", "  documents ") == 1
assert title_score("Documents", "Downloads") == 0
check("private static int TitleScore(string stored, string live)" in WINDOW_MAP and
      "        return 0;\n    }" in WINDOW_MAP,
      "a different title scores 0: it is a signal, not a silent match")

# Two Explorer folders are the same class and the same control id; only the
# title tells them apart. Each live window keeps its own stored entry, whatever
# the order the windows are captured in.
stored = [Stored("w0001", "CabinetWClass", "Documents"),
          Stored("w0002", "CabinetWClass", "Downloads")]
live_a = LiveWindow("CabinetWClass", "Documents")
live_b = LiveWindow("CabinetWClass", "Downloads")
bound, dead = resolve(stored, [live_a, live_b])
assert bound[id(live_a)] == "w0001" and bound[id(live_b)] == "w0002" and dead == []
bound, dead = resolve(stored, [live_b, live_a])
assert bound[id(live_b)] == "w0002" and bound[id(live_a)] == "w0001" and dead == []
check(True, "each of two same-class windows keeps its own stored entry")

# A third folder of the same class has no stored entry: it becomes a new group
# with a fresh id instead of stealing somebody else's subtree and traces.
live_c = LiveWindow("CabinetWClass", "Music")
bound, dead = resolve(stored, [live_a, live_b, live_c])
assert bound[id(live_c)].startswith("fresh") and dead == []
check(bound[id(live_a)] == "w0001" and bound[id(live_b)] == "w0002",
      "an extra window of the same class gets a fresh id, the stored ones stay put")

# One window on screen, two stored: the second entry is dead (the window is
# closed but its ids, subtree and traces stay in the project).
bound, dead = resolve(stored, [live_a])
assert dead == ["w0002"]
check(bound[id(live_a)] == "w0001",
      "a closed window keeps its entry dead instead of losing it")

# A renamed window is still the same window of the same class: it takes the free
# stored entry rather than becoming a duplicate group.
renamed = LiveWindow("CabinetWClass", "Documents — renamed")
bound, _ = resolve(stored, [renamed])
check(bound[id(renamed)] == "w0001",
      "a renamed window reuses its stored entry (the class still matches)")

check("public void ResolveGroupIds(" in WINDOW_MAP and
      "IReadOnlyList<MapWindow> roots," in WINDOW_MAP,
      "the map resolves several live roots at once")
check("ResolveGroupIds([root], idsByNode, dead);" in WINDOW_MAP,
      "the single-root entry point is a thin delegate to the group resolver")
check("var claimed = new HashSet<string>(StringComparer.Ordinal);" in WINDOW_MAP and
      "BestStoredRoot(mapRoots, root, claimed);" in WINDOW_MAP,
      "one stored root is claimed by at most one live window")

# --- 2. Group model ---------------------------------------------------------
check("private sealed class CapturedWindowGroup" in GROUPS and
      "private readonly List<CapturedWindowGroup> _windowGroups = [];" in GROUPS,
      "captured independent root windows live in a group list")
check("private const int MaxWindowGroups = 32;" in GROUPS and
      "if (_windowGroups.Count >= MaxWindowGroups)" in GROUPS,
      "the number of window groups per project is capped (plan §4.8)")
check("private static string WindowGroupSignature(WindowNode root)" in GROUPS and
      "WindowIdentity.NormalizeClass(root.ClassName)" in GROUPS and
      "AppendSignature(child, builder, depth + 1);" in GROUPS,
      "a window model is recognised by its root class, title and hierarchy shape")
check("!NativeMethods.IsWindow(g.Hwnd) && g.Signature == signature" in GROUPS,
      "a reopened window updates its group in place instead of adding a duplicate")
SIGNATURE = GROUPS.split("private static string WindowGroupSignature")[1]
SIGNATURE = SIGNATURE.split("private static void AppendSignature")[0]
check("Hwnd" not in SIGNATURE and "public IntPtr" not in WINDOW_MAP,
      "handles are not part of the stored map: the model, not the handle, identifies a window")

# The lock path must adopt the captured window as a group, not replace the tree.
LOCK = read("GlassUIStudio/MainWindow.Probe.cs").split("private async Task OnProbeLockedCore")[1]
LOCK = LOCK.split("private void OnProbeCancelled()")[0]
check("AdoptCapturedWindow(root, rootOwner);" in LOCK and "_treeRoot = root;" not in LOCK,
      "a lock adds a window group instead of replacing the shown tree")
check("await CaptureSiblingWindowsAsync(info.ProcessId, rootOwner, captureRequest);" in LOCK,
      "the other independent root windows of the process are captured next to it")
check("PresentWindowForest(selected);" in LOCK,
      "the forest is presented once ids, closed groups and markers are in place")

# One root looks as before, several roots hang under a target container.
check("if (_windowGroups.Count == 1)" in GROUPS and
      "IsGroupContainer = true" in GROUPS,
      "a single window group keeps the tree rootless, several groups share a container")
check("public bool IsGroupContainer { get; init; }" in PROBE and
      "if (node.IsGroupContainer)" in PROBE,
      "the forest container is not a window: it carries no marker of its own")
check("if (child.Hwnd != IntPtr.Zero && !NativeMethods.IsWindowVisible(child.Hwnd))" in WINDOW_TREE,
      "the container and closed groups are not mistaken for hidden windows")

# --- 3. Independent root windows of the process ----------------------------
ENUM = PROBE.split("public static List<WindowElement> EnumerateTargetWindows")[1]
ENUM = ENUM.split("private static WindowNode? BuildNode(")[0]
check("if (pid != processId)" in ENUM,
      "only windows of the captured target process are taken")
check("if (NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) != IntPtr.Zero)" in ENUM,
      "owned popups and dialogs belong to their owner's group, they are not roots")
check("if (!NativeMethods.IsWindowVisible(hwnd))" in ENUM and
      "if (rect.Right - rect.Left <= 0 || rect.Bottom - rect.Top <= 0)" in ENUM,
      "an invisible or empty window has no geometry to capture")

# --- 4. Monitor and notices per group -------------------------------------
check("private void RefreshAllGroupMarkers()" in GROUPS and
      "if (state == group.LastState)" in GROUPS,
      "group markers are recomputed on transitions only")
TICK = PROJECT_MODE.split("private void RefreshProjectTargetWindowState()")[1]
TICK = TICK.split("// Дерево, оставшееся от закрытого окна,")[0]
check("ApplyProjectTreeAvailability(state);" in TICK,
      "the tick keeps the availability of every group in step")
AVAIL = PROJECT_MODE.split("private void ApplyProjectTreeAvailability(TargetWindowState state)")[1]
AVAIL = AVAIL.split("// Живой бинд по возвращении окна идёт тем же путём")[0]
check("if (_windowGroups.Count > 0)" in AVAIL and "RefreshAllGroupMarkers();" in AVAIL,
      "closing one window does not darken the other groups")
check("if (_windowGroups.Count > 0)\n        {\n            var anyMinimized = false;" in WINDOW_TREE,
      "the target state aggregates every captured window")
check("? !HasLiveGroupWindow()" in PROJECT_MODE,
      "the forest counts as a snapshot only when none of its windows is alive")

NOTICES = PROJECT_MODE.split("private void ApplyProjectTargetNotices()")[1]
NOTICES = NOTICES.split("private void UpdateProjectTargetState")[0]
check('private const string ClosedGroupsNoticeKey = "project-groups-closed";' in PROJECT_MODE,
      "the aggregate notice has one key: one strip bar per condition")
check("if (_closedGroupsNoticeShown != _projectClosedGroups)" in NOTICES and
      "ShowClosedGroupsNotice();" in NOTICES,
      "the aggregate notice is re-announced only when the count changes")
check("HideNotice(ClosedGroupsNoticeKey);" in NOTICES,
      "the aggregate notice disappears when every window is back or gone")
check('F("Project_ClosedGroupsBody",' in PROJECT_MODE,
      "the aggregate notice is a localized format string")
for language in ("en-US", "ru-RU"):
    resources = read(f"GlassUIStudio/Strings/{language}/Resources.resw")
    check('name="Project_ClosedGroupsTitle"' in resources and
          'name="Project_ClosedGroupsBody"' in resources,
          f"{language} is missing the aggregate window notice strings")

# --- 5. Stored data stays handle-free and group-aware ---------------------
SNAPSHOT = DRAFT_SAVE.split("private TreeSnapshot BuildMapSnapshot(string exe, string arch)")[1]
SNAPSHOT = SNAPSHOT.split("// Checked API checkboxes")[0]
check("if (_windowGroups.Count > 0)" in SNAPSHOT and "ResolveForestIds(out _);" in SNAPSHOT,
      "the saved snapshot resolves ids for every group, not only for the shown root")
check("_treeRoot = offlineRoot;" not in PROJECT_MODE and "BindOfflineForest();" in PROJECT_MODE,
      "a project without a live window shows its stored roots as closed groups")
check("ClearWindowGroups();" in DRAFT_LOAD,
      "another target starts a fresh forest")
check("ClearWindowGroups();" in PROJECT_MODE,
      "closing a project takes its forest away")
check("private void AddClosedGroup(TreeSnapshotNode rootEntry)" in GROUPS and
      "BuildStoredSubtree(root, rootEntry.Id, children, 0);" in GROUPS,
      "a closed group keeps its whole stored subtree, so its traces stay reachable")

# --- 6. Plan stays the reference ------------------------------------------
check("window group" in PLAN.lower(),
      "the multi-window plan documents the group model the code follows")

print(f"studio_window_groups_mock: {checks} checks passed")
