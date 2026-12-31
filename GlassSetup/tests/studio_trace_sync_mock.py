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
4. Notice bars are closable; a dismissed notice stays hidden until its condition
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
CALL_DETAILS = read("GlassUIStudio/MainWindow.CallDetails.cs")
PROBE = read("GlassUIStudio/MainWindow.Probe.cs")
MAIN_XAML_CS = read("GlassUIStudio/MainWindow.xaml.cs")
XAML = read("GlassUIStudio/MainWindow.xaml")
TRACE_CUSTOM = read("GlassUIStudio/MainWindow.TraceCustom.cs")
TAB_STYLE = read("GlassUIStudio/Services/TraceThreadTabStyle.cs")
FLAT_THREAD = read("GlassUIStudio/Services/TraceFlatThread.cs")
TAB_HOST_XAML = read("GlassUIStudio/ThreadTabHost.xaml")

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

# The click and the node menu share one selection step: the node row is chosen
# (frame, scroll, card, path, highlight) and only then does the trace load.
check(WINDOW_TREE.count(
          "SyncStimulusModeToStoredTrace(node, info);\n        LoadStoredTraceForNode(info, node);") == 1,
      "a tree click must sync the combo and load the trace once, through the shared step")
check("private WindowElement? SelectNodeInTree(WindowNode node)" in WINDOW_TREE,
      "the node selection step must exist")
check(WINDOW_TREE.count("SelectNodeForEditing(info, node, highlight: true);") == 1 and
      WINDOW_TREE.count("SelectNodeForEditing(info, node, highlight: false);") == 1,
      "both node kinds (live, offline) still select an element, each on one path")
check("        SelectTreeNodeRow(node);\n        return info;" in WINDOW_TREE,
      "an accepted node selection must select its tree row")
check("WindowTreeView.SelectedNode = treeNode;" in WINDOW_TREE and
      "CenterTreeNodeOnScreen(treeNode);" in WINDOW_TREE,
      "selecting the row must also scroll it into view")
check("private static TreeViewNode? FindTreeNodeFor(TreeViewNode parent, WindowNode node)" in WINDOW_TREE,
      "the row must be findable by model reference: offline snapshot nodes share HWND zero")
check("ReferenceEquals(byHwnd.Content, node)" in WINDOW_TREE,
      "a stale HWND entry must not pass for the node's row")

# The node menu row selects the node, sets the combo through the guarded setter
# and loads the picked trace (one load only).
check("if (SelectNodeInTree(node) is not { } info)\n                        return;\n"
      "                    SelectStimulusMode(mode);\n"
      "                    LoadStoredTraceForNode(info, node);" in DRAFT_MARKS,
      "node menu row must select the node, use SelectStimulusMode and load its trace")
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

# Notice bars live in the studio-wide notice system (MainWindow.Notices.cs):
# they are built in code, closable, and dismissed per notice key.
NOTICES = read("GlassUIStudio/MainWindow.Notices.cs")

check('x:Name="NoticeStripHost"' in XAML, "the pinned notice strip is missing")
check('x:Name="NoticeMirrorCard"' in XAML, "the notice mirror card is missing")
check("IsClosable = true," in NOTICES, "notice bars must be closable")
check("bar.CloseButtonClick += (_, _) => DismissPinnedNotice(notice);" in NOTICES,
      "a pinned notice must be dismissed through its own bar")
check("private long _archWarningDismissedHwnd;" in MAIN_XAML_CS,
      "arch warning dismissal must be scoped to a window")
check("_archWarningDismissedHwnd = _archMismatchInfo?.Hwnd.ToInt64() ?? 0;" in PROBE or
      "_archWarningDismissedHwnd = info.Hwnd.ToInt64()" in PROBE,
      "arch warning close handler must remember the window")
check("_archWarningDismissedHwnd = 0;" in PROBE,
      "arch warning dismissal must reset when the condition clears")
check("onDismissed: () => _archWarningDismissedHwnd = info.Hwnd.ToInt64()" in PROBE,
      "the dismissal must be attached to the shown notice")

# The named kinds (foreign / minimized) are gone: the minimized condition is the
# only sticky project notice and it keeps its own flag.
check("ProjectNoticeKind" not in PROJECT_MODE,
      "the foreign-target notice kind must be gone")
check("private bool _minimizedNoticeDismissed;" in PROJECT_MODE,
      "the minimized notice needs a dismissal flag")
check("onDismissed: () => _minimizedNoticeDismissed = true" in PROJECT_MODE,
      "the minimized notice must remember the dismissal")
check("_minimizedNoticeDismissed = false;" in PROJECT_MODE,
      "the minimized dismissal must reset when the condition clears")
check("if (manifest is null || _minimizedNoticeDismissed)" in PROJECT_MODE,
      "a dismissed minimized notice must not be re-shown")
check("Project_ForeignTarget" not in PROJECT_MODE,
      "the foreign-target notice is gone from the project mode")


def arch_visible(dismissed_hwnd: int, hwnd: int) -> bool:
    """Mirror of UpdateArchWarning after the mismatch check."""
    return not (dismissed_hwnd != 0 and dismissed_hwnd == hwnd)


check(arch_visible(0x10, 0x10) is False, "the same window stays dismissed")
check(arch_visible(0x10, 0x20) is True, "another window shows the bar again")
check(arch_visible(0, 0x10) is True, "a fresh mismatch shows the bar")

# --- Opening a project closes the traces of the previous session -------------
# The lists belong to the opened project: every thread tab of the previous
# session is closed, and then the stored trace of the node that carries the
# default selection is shown - or the lists stay empty when it has none.
class TraceLists:
    """Mirror of ResetTraceListsForProject over the trace-list state."""

    def __init__(self, tabs: list[str]) -> None:
        self.tabs = list(tabs)
        self.node: str | None = None

    def open_project(self, default_node: str | None, stored: set[str]) -> None:
        # ClearTraceSession: rows, thread tabs and the flat view of the old view.
        self.tabs = []
        self.node = default_node
        if default_node is not None and default_node in stored:
            self.tabs = [f"thread-of:{default_node}"]


lists = TraceLists(["Поток 1", "Поток 2", "Поток 4"])
lists.open_project("root", {"root"})
check(lists.tabs == ["thread-of:root"],
      "opening a project must close the tabs of the previous session and show the "
      "default node's stored trace")

lists = TraceLists(["Поток 1", "Поток 2"])
lists.open_project("root", set())
check(lists.tabs == [],
      "a default node without a stored trace leaves the lists empty: no trace of "
      "another experiment may survive the open")
check(lists.node == "root", "the empty lists still belong to the default node")

lists = TraceLists(["Поток 1"])
lists.open_project(None, set())
check(lists.tabs == [], "with no tree node the lists are empty as well")

RESET = PROJECT_MODE.split("private void ResetTraceListsForProject()")[1] \
    .split("private WindowNode? DefaultSelectedNode()")[0]
check("ResetTraceListsForProject();" in PROJECT_MODE,
      "opening a project must reset the trace lists")
check(PROJECT_MODE.index("ResetTraceListsForProject();") >
      PROJECT_MODE.index("BindOfflineForest();"),
      "the reset runs after the project tree is in place")
check("_snapshotLoadGeneration++;" in RESET,
      "a stored trace still loading from the previous session must not land")
check(RESET.index("ClearTraceSession();") < RESET.index("LoadStoredTraceForNode(info, node);"),
      "the old view must be closed before the default node's trace is loaded")
check("ClearTraceSession();" in RESET and "UpdateTraceUiState();" in RESET,
      "closing the tabs must also refresh the visible empty/vs list state")
check("SyncStimulusModeToStoredTrace(node, info);" in RESET,
      "the mode must follow the default node, not what the combo kept")
NODE_PICK = PROJECT_MODE.split("private WindowNode? DefaultSelectedNode()")[1]
check("if (_selectedNode is { } selected)" in NODE_PICK and
      "foreach (var treeNode in WindowTreeView.RootNodes)" in NODE_PICK and
      "if (treeNode.Content is WindowNode node)" in NODE_PICK,
      "the default node is the selected one, otherwise the first node of the tree")

# A live bind happens twice in a project session - at open and later through
# «Find window»/«Restore» - and both must leave the same state: the project
# overlay behind the ids, and the trace lists following the newly bound tree.
BIND = PROJECT_MODE.split("private async Task<bool> TryBindLiveProjectTargetAsync(")[1] \
    .split("// First visible top-level window of the target exe in z-order")[0]
check("if (!_draftViewIsOverlay || _draftViewDir is null ||" in BIND and
      "BindProjectDraftView();" in BIND,
      "a live bind must put the project overlay back before ids are handed out")
check(BIND.index("BindProjectDraftView();") < BIND.index("PresentWindowForest(info.Hwnd);"),
      "the overlay is rebound before the ids are resolved against it")
check(BIND.count("BindProjectDraftView();") == 1 and "overlay={_draftViewIsOverlay}" in BIND,
      "an already correct overlay is kept, and the bind reports it in the log")
check(PROJECT_MODE.count("ResetTraceListsForProject();") == 4,
      "the trace lists follow the project at open, on «Find window», on «Restore» "
      "and when the window comes back while a project is open")
FIND = PROJECT_MODE.split("private async void FindProjectWindow()")[1] \
    .split("private void RefreshProjectNotices()")[0]
check("if (!bound)" in FIND and FIND.index("if (!bound)") < FIND.index("ResetTraceListsForProject();"),
      "a failed find must not reset the lists")
RESTORE = PROJECT_MODE.split("private async void RestoreProjectTargetWindow()")[1] \
    .split("private void ShowProjectTargetMissingNotice()")[0]
check("if (await TryBindLiveProjectTargetAsync(manifest))" in RESTORE and
      "ResetTraceListsForProject();" in RESTORE,
      "«Restore» refreshes the lists only when the bind succeeded")

# An empty trace is presented by the hint, in both views and without tabs: a
# node without a stored trace must not leave a single empty tab behind, and the
# tree and the flat list must not disagree about being empty.
check("TraceEmptyText.Visibility = !listsHidden && !showList ? "
      "Visibility.Visible : Visibility.Collapsed;" in CALL_DETAILS,
      "an empty trace is presented by the hint, not by an empty list")
check("TraceThreadTabView.Visibility = hasSnapshot && _traceView == TraceViewKind.Tree" in CALL_DETAILS and
      "TraceFlatHost.Visibility = showList && _traceView == TraceViewKind.Flat" in CALL_DETAILS,
      "the same empty state covers the tree and the flat view")
check('x:Name="TraceEmptyText"' in XAML and XAML.count('x:Name="TraceEmptyText"') == 1,
      "one hint element serves both trace views")

# A click that cannot load says why in the log: a stuck analysis/capture flag is
# otherwise indistinguishable from "this node has no trace".
check("stored trace skipped for node id={node?.MapId}" in DRAFT_LOAD and
      "analysis={_traceAnalysisRunning} capturing={_customCapturing}" in DRAFT_LOAD,
      "a skipped stored-trace load must name the flag holding the view")

# A finished rebuild must present itself: the flat rows refresh the view state
# (visible area, empty hint, call card) and the tab strip drops a selection that
# no longer exists. A stored trace used to load behind the state the previous
# session left behind and became visible only after switching list -> tree.
REBUILD_TAIL = TRACE_CUSTOM.rsplit("_flatBuiltVersion = _traceVersion;", 1)[1].split("\n    }", 1)[0]
check("EnsureFlatListBound();" in REBUILD_TAIL and "UpdateTraceUiState();" in REBUILD_TAIL,
      "a finished flat rebuild must bind the tabs and refresh the visible view state")
check(REBUILD_TAIL.index("EnsureFlatListBound();") < REBUILD_TAIL.index("UpdateTraceUiState();"),
      "the tabs are bound before the view state is computed")
BIND_FLAT = TRACE_CUSTOM.split("private void BindFlatTabs()", 1)[1].split("\n    }", 1)[0]
check("!_flatThreads.Contains(selected)" in BIND_FLAT,
      "a flat tab selected from a removed thread must count as no selection")
check("TraceFlatTabView.SelectedItem = _flatThreads[0];" in BIND_FLAT,
      "the flat tab strip must select the first thread that exists")
CLEAR_FLAT = TRACE_CUSTOM.split("private void ClearFlatThreads()", 1)[1].split("\n    }", 1)[0]
check("TraceFlatTabView.SelectedItem = null;" in CLEAR_FLAT,
      "clearing the flat threads must drop the tab selection that pointed at them")
SELECTED_FLAT = TRACE_CUSTOM.split("private TraceFlatThread? SelectedFlatThread()", 1)[1].split("\n\n", 1)[0]
check("_flatThreads.Contains(selected)" in SELECTED_FLAT,
      "the selected flat thread must come from the current set, not from a removed tab")
RESET_LISTS = PROJECT_MODE.split("private void ResetTraceListsForProject()", 1)[1].split("\n    }", 1)[0]
check("_customLostRecords = 0;" in RESET_LISTS and "if (!_customCapturing)" in RESET_LISTS,
      "a project open resets the lost-record count of the ended session, but never mid-recording")

# Tabs carry the thread's letter and its line count, never the ThreadId: the id
# means nothing for building patches and lives in the tooltip instead. With
# several threads every tab tongue is tinted; with one there is nothing to tell
# apart.
def tab_letter(ordinal: int) -> str:
    """Mirror of TraceThreadTabStyle.LetterFor."""
    n = ordinal + 1
    letters = ""
    while n > 0:
        n -= 1
        letters = chr(ord("A") + n % 26) + letters
        n //= 26
    return letters


assert [tab_letter(i) for i in (0, 1, 25, 26, 27)] == ["A", "B", "Z", "AA", "AB"]
check("public static string LetterFor(int ordinal)" in TAB_STYLE,
      "the tab letter must come from one place")
check("Color.FromArgb(0x1F," in TAB_STYLE and "Color.FromArgb(0x28," not in TAB_STYLE and
      "Color.FromArgb(0x38," not in TAB_STYLE,
      "a tab tint keeps a light 12% alpha so the text stays readable in both themes")
check('StudioResources.Format("Trace_TabLinesFormat"' in TAB_STYLE,
      "the line count caption must be localized")
check("TraceThreadTabStyle.LinesText(_lineCount)" in FLAT_THREAD,
      "the flat tab must show the number of its rows")
TINTS = TRACE_CUSTOM[TRACE_CUSTOM.index("private void RefreshThreadTabTints()"):
                     TRACE_CUSTOM.index("// Выбор вкладки потока")]
check("_flatThreads.Count > 1" in TINTS and "TraceThreads.Count > 1" in TINTS,
      "a single thread is not tinted")
check(": null;" in TINTS and "TabTintBrush(" in TINTS,
      "the tint is cleared when only one thread is left")

# Регрессия: проекция дерева строится на потоке пула, поэтому подпись вкладки
# не может создавать объекты XAML — иначе статический конструктор падает на
# RPC_E_WRONG_THREAD, и трассы не показываются ни в одном виде.
check("new SolidColorBrush" not in TAB_STYLE and "static readonly Brush" not in TAB_STYLE and
      "public static Brush" not in TAB_STYLE,
      "the tab style must not create XAML brushes: the tree projection runs off the UI thread")
check("private static readonly Color[] Palette" in TAB_STYLE and
      "public static int TintIndexFor(int ordinal)" in TAB_STYLE and
      "public static Color TintColorAt(int index)" in TAB_STYLE,
      "the tab style hands out palette indices and colours only")
check("TraceThreadTabStyle.Transparent" not in FLAT_THREAD and
      "TraceThreadTabStyle.Transparent" not in read("GlassUIStudio/Services/ProbeTraceClient.cs"),
      "the view models must not touch the tab style from a field initializer")
check("private Brush TabTintBrush(int ordinal)" in TRACE_CUSTOM and
      "new SolidColorBrush(TraceThreadTabStyle.TintColorAt(index))" in TRACE_CUSTOM,
      "the window creates the tint brushes on its own thread")
check("private readonly Brush?[] _tabTintBrushes" in TRACE_CUSTOM,
      "one brush per palette slot is cached instead of one per row")
TRACE_LOG = read("GlassUIStudio/MainWindow.TraceLog.cs")
check("Task.Run(() =>" in TRACE_LOG and
      "parts[index] = BuildTraceLogProjection(entries, options);" in TRACE_LOG,
      "the tree projection really is built on the thread pool, which is why the tab style holds no XAML")
check("public Brush? TabTint" in FLAT_THREAD and
      "public Brush? TabTint" in read("GlassUIStudio/Services/ProbeTraceClient.cs"),
      "both tab view models carry an optional tint and no brush of their own")
check("trace projection failed thread=" in TRACE_LOG and "parts[index] = [];" in TRACE_LOG,
      "one broken thread must not take the whole projection with it")
check("thread.NoteLineCount(thread.Rows.Count);" in TRACE_CUSTOM,
      "a live capture keeps the tab count in step with its rows")
check("thread.FlushLineCount(thread.Rows.Count);" in TRACE_CUSTOM,
      "the caption is exact once the recording is read out")
check("private const int LineCountThrottleMs = 150;" in FLAT_THREAD,
      "the caption is throttled while rows stream in")
check("thread.LineCount = _threadTraceById.TryGetValue(thread.ThreadId, out var trace)" in
      read("GlassUIStudio/MainWindow.TraceLog.cs"),
      "the tree tab counts the thread's records, as the flat list does")
check("DecorateTreeTab(thread);" in read("GlassUIStudio/MainWindow.TraceLog.cs"),
      "the tree tabs take the same letter and tint as the flat ones")
# Вкладка — «язычок». Штатный TabViewItem красит только внутреннюю область с
# отступами, поэтому у нас собственный шаблон: слои идут от края до края, шапка
# растянута на всю вкладку (она рисует тинт), а крестик стоит поверх неё у
# правого края. Подпись числа строк прижата к правому краю — слева от крестика,
# место под который зарезервировано правым отступом шапки.
for name, source in (("TraceFlatTabHeaderTemplate", XAML), ("TraceThreadTabHeaderTemplate", TAB_HOST_XAML)):
    check(f'x:Key="{name}"' in source, f"{name} must exist")
    header = source[source.index(f'x:Key="{name}"'):]
    header = header[:header.index("</DataTemplate>")]
    check("TabLabel" in header and "LineCountText" in header,
          f"{name} shows the letter and the line count")
    check("RowDefinition" not in header,
          f"{name} keeps the count on the letter's line, not in a second row")
    check('Grid.Column="1"' in header and 'HorizontalAlignment="Right"' in header,
          f"{name} keeps the count at the right edge of the content area")
    check('ColumnDefinition Width="*"' in header and 'Padding="12,0,40,0"' in header,
          f"{name} stretches the letter and reserves the close button's place, so the "
          f"count lands just left of the X")
    check('Margin="0,0,-' not in header,
          f"{name} must not fake the fill with a negative margin: the tint covers the "
          f"whole tongue by construction")

    item_style = source[source.index('x:Key="TraceTabItemStyle"'):]
    item_style = item_style[:item_style.index("</Style>")]
    check('<ControlTemplate TargetType="TabViewItem">' in item_style,
          f"{name}'s tab item carries its own template: the stock one pads the header "
          f"and the tint never reaches the edges of the tongue")
    check('x:Name="ContentPresenter"' in item_style and
          'x:Name="CloseButton"' in item_style,
          f"{name}'s template keeps the parts TabViewItem looks up by name")
    check('x:Name="ContentPresenter" Content=""' in item_style and
          'HorizontalAlignment="Stretch"' in item_style,
          f"{name} stretches the header across the whole tab")
    check('x:Name="CloseButtonCollapsed"' in item_style and
          '<Setter Target="CloseButton.Visibility" Value="Collapsed" />' in item_style,
          f"{name} honours a tab that cannot be closed")
    check('x:Name="Selected"' in item_style and
          '<Setter Target="BottomBorderLine.Visibility" Value="Collapsed" />' in item_style,
          f"{name} merges the selected tab with the content below it")
    check(source.count('Style="{StaticResource TraceTabItemStyle}"') == 1,
          f"{name}'s tab item applies the style")

check('Header="{x:Bind Header, Mode=OneWay}"' not in XAML and
      'Header="{x:Bind Header, Mode=OneWay}"' not in TAB_HOST_XAML,
      "the ThreadId header string is no longer displayed on a tab")
check(XAML.count('ToolTipService.ToolTip="{x:Bind TabTooltip, Mode=OneWay}"') == 1 and
      TAB_HOST_XAML.count('ToolTipService.ToolTip="{x:Bind TabTooltip, Mode=OneWay}"') == 1,
      "both tab strips name the thread id in a tooltip")
for language in ("en-US", "ru-RU"):
    check('name="Trace_TabLinesFormat"' in
          read(f"GlassUIStudio/Strings/{language}/Resources.resw"),
          f"{language} is missing Trace_TabLinesFormat")

print(f"studio_trace_sync_mock: {checks} checks passed")
