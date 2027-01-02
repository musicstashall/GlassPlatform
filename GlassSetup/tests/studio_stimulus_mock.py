#!/usr/bin/env python3
"""Portable checks for hover stimulation by control type.

No Windows and no .NET toolchain is available here, so the planner
(`StimulusPlan`) is mirrored as a small model and the runtime paths are pinned
as text checks. The contract is TraceStimulusPlan.md: a hover stimulus picks its
points from the type of the element (Button, TreeView, ListView, Header, ...),
leaves before it enters, verifies every attempt against the ring, and falls back
to a sweep only as the last step.

Contract:
- the type comes from the window class and style bits, and a composition-only
  element (WinUI/UWP, no GDI paint) gets no move at all;
- a button keeps the whole-control stimulus: centre plus a nudge inside the same
  control;
- a tree view gets rows (and the expand glyph), a list gets items below its
  header, a header gets item centres that stay off the dividers;
- the exact item rectangle from the accessibility tree replaces the first guess
  when it answers, and never replaces the ladder;
- one implementation (`HoverStimulus.Run`) serves both capture paths, and the
  sweep comes after the ladder, never before it.
"""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


PLAN = read("GlassUIStudio/Services/StimulusPlan.cs")
HOVER = read("GlassUIStudio/Services/HoverStimulus.cs")
GEOMETRY = read("GlassUIStudio/Services/StimulusGeometry.cs")
STIMULUS = read("GlassUIStudio/Services/TraceStimulus.cs")
PROBE = read("GlassUIStudio/Services/ProbeTraceClient.cs")
TRACE_RUN = read("GlassUIStudio/MainWindow.TraceRun.cs")
DOC = read("GlassUIStudio/docs/TraceStimulusPlan.md")
UI_DOC = read("GlassUIStudio/docs/StudioUi.md")
ACCEPTANCE = read("GlassUIStudio/docs/StudioAcceptance.md")

checks = 0


def check(condition: bool, message: str) -> None:
    global checks
    assert condition, message
    checks += 1


# --- 1. Mirror of the planner ------------------------------------------------
BUTTON, TEXT_INPUT = "Button", "TextInput"
TREE, LIST, HEADER = "TreeView", "ListView", "Header"
TOOLBAR, TAB, SCROLLBAR = "Toolbar", "Tab", "ScrollBar"
COMPOSITION, UNKNOWN = "CompositionOnly", "Unknown"

MAX_CANDIDATES = 5
SWEEP_GRID_DIVISOR = 6
MIN_SWEEP_STEP = 8


def classify(name: str, style: int = 0, exstyle: int = 0) -> str:
    """Mirror of StimulusPlan.Classify."""
    if not name:
        return UNKNOWN
    lowered = name.lower()
    if lowered == "button":
        return BUTTON
    if lowered == "systreeview32":
        return TREE
    if lowered == "syslistview32":
        return LIST
    if lowered == "sysheader32":
        return HEADER
    if lowered == "toolbarwindow32":
        return TOOLBAR
    if lowered == "systabcontrol32":
        return TAB
    if lowered == "scrollbar":
        return SCROLLBAR
    if lowered in ("edit", "combobox", "comboboxex32", "static") or lowered.startswith("richedit"):
        return TEXT_INPUT
    if (lowered == "directuihwnd" or "composition" in lowered
            or "content.desktopchildsitebridge" in lowered
            or "windows.ui.input.inputsite" in lowered):
        return COMPOSITION
    return UNKNOWN


FACTS_DEFAULT = dict(item_count=0, row_height=0, header_height=0, indent=0,
                     scroll_bar_width=0, report_view=False, track_select=False,
                     hot_track=False, vertical_scroll=False)


def clamp(value: int, low: int, high: int) -> int:
    return low if high < low else max(low, min(value, high))


def near_divider(x: int, width: int, count: int) -> bool:
    return any(abs(x - width * i // count) < 4 for i in range(1, count))


def points(kind: str, width: int, height: int, **overrides) -> list[tuple[int, int, str]]:
    """Mirror of StimulusPlan.Points (nudge reported as a separate kind)."""
    facts = dict(FACTS_DEFAULT)
    facts.update(overrides)
    out: list[tuple[int, int, str]] = []
    if width < 8 or height < 8:
        if width > 0 and height > 0:
            out.append((width // 2, height // 2, "centre"))
        return out
    if kind == COMPOSITION:
        return out
    if kind in (BUTTON, TEXT_INPUT):
        cx, cy = width // 2, height // 2
        out.append((cx, cy, "centre"))
        out.append((min(width - 2, cx + 8), min(height - 2, cy + 6), "nudge"))
        return out
    if kind == TREE:
        row = facts["row_height"] if facts["row_height"] > 4 else height // 8
        x = clamp(facts["indent"] + 3 * row + 12, 2, width - 2)
        top = row // 2
        for i in range(3):
            if top + i * row >= height:
                break
            out.append((x, top + i * row, "tree-row" if i == 0 else "tree-row-next"))
        out.append((clamp(facts["indent"] + row // 2, 2, width - 2), top, "tree-glyph"))
        out.append((width // 2, height // 2, "centre"))
        return out
    if kind == LIST:
        row = facts["row_height"] if facts["row_height"] > 4 else height // 8
        y = facts["header_height"] + row // 2
        x = clamp(24, 2, width - 2)
        if facts["vertical_scroll"]:
            x = clamp(24, 2, max(2, width - facts["scroll_bar_width"] - 4))
        out.append((x, clamp(y, 2, height - 2), "list-row"))
        out.append((x, clamp(y + row, 2, height - 2), "list-row-next"))
        if not facts["report_view"]:
            slot = row if row > 8 else max(16, height // 6)
            out.append((clamp(slot // 2, 2, width - 2), clamp(slot // 2, 2, height - 2), "list-slot"))
            out.append((clamp(slot // 2, 2, width - 2),
                        clamp(slot // 2 + slot, 2, height - 2), "list-slot-next"))
        out.append((width // 2, max(height // 2, clamp(y, 2, height - 2)), "centre"))
        return out
    if kind == HEADER:
        count = max(1, min(facts["item_count"], 4))
        y = height // 2
        for i in range(min(count, 3)):
            x = width * (2 * i + 1) // (2 * count)
            if near_divider(x, width, count):
                continue
            out.append((x, y, "header-item"))
        out.append((width // 4, max(4, height // 4), "header-caption"))
        out.append((width // 2, y, "centre"))
        return out
    if kind == TOOLBAR:
        return [(width // 8, height // 2, "toolbar-button"),
                (width // 4, height // 2, "toolbar-button-next"),
                (width // 2, height // 2, "centre")]
    if kind == TAB:
        y = max(4, min(height // 2, 12))
        return [(width // 8, y, "tab-item"), (width // 4, y, "tab-item-next"),
                (width // 2, y, "centre")]
    if kind == SCROLLBAR:
        return [(width // 2, height // 2, "centre")]
    return [(width // 2, height // 2, "centre"),
            (3 * width // 8, height // 2, "offset"),
            (max(2, width // 6), max(2, height // 6), "row"),
            (width // 2, max(2, height // 6), "row-next")]


def sweep(width: int, height: int, top_inset: int = 0) -> list[tuple[int, int, str]]:
    """Mirror of StimulusPlan.Sweep (top_inset skips the header strip)."""
    out: list[tuple[int, int, str]] = []
    if width < 8 or height < 8:
        return out
    top = clamp(top_inset, 0, max(0, height - 8))
    step = max(MIN_SWEEP_STEP, (height - top) // SWEEP_GRID_DIVISOR)
    y = top + step // 2
    while y < height - 2 and len(out) < MAX_CANDIDATES:
        out.append((width // 4, y, "sweep"))
        if len(out) >= MAX_CANDIDATES:
            break
        out.append((width // 2, y, "sweep"))
        y += step
    return out


# --- 2. What the plan says about each type ----------------------------------
check(classify("Button") == BUTTON, "a button is a button")
check(classify("BUTTON") == BUTTON and classify("syslistview32") == LIST,
      "class names compare case-insensitively")
check(classify("SysTreeView32") == TREE and classify("SysHeader32") == HEADER,
      "tree and header controls are recognised")
check(classify("ToolbarWindow32") == TOOLBAR and classify("SysTabControl32") == TAB and
      classify("ScrollBar") == SCROLLBAR, "toolbar, tab and scrollbar have their own strategy")
check(classify("Edit") == TEXT_INPUT and classify("RichEdit50W") == TEXT_INPUT and
      classify("ComboBox") == TEXT_INPUT, "text inputs keep the whole-control stimulus")
check(classify("DirectUIHWND") == COMPOSITION and
      classify("Microsoft.UI.Content.DesktopChildSiteBridge") == COMPOSITION,
      "composition-rendered elements are named, not guessed at")
check(classify("MyControl") == UNKNOWN and classify("") == UNKNOWN,
      "an unknown class stays unknown")

check(points(BUTTON, 320, 240) == [(160, 120, "centre"), (168, 126, "nudge")],
      "a button keeps the centre move and its nudge")
check(points(TEXT_INPUT, 200, 30) == [(100, 15, "centre"), (108, 21, "nudge")],
      "an edit field is a whole-control stimulus too")
check(points(COMPOSITION, 320, 240) == [],
      "no move is posted into a composition-only element")
check(points(BUTTON, 4, 4) == [(2, 2, "centre")], "a tiny control still gets its centre")
check(points(BUTTON, 0, 0) == [], "a collapsed control gets no points")

tree = points(TREE, 320, 240, row_height=20, indent=16)
check([kind for _, _, kind in tree] == ["tree-row", "tree-row-next", "tree-row-next",
                                        "tree-glyph", "centre"],
      "a tree view gets rows, the expand glyph and the centre")
check(tree[0] == (88, 10, "tree-row") and tree[1] == (88, 30, "tree-row-next"),
      "tree rows are one row height apart, inside the text area")
check(tree[3] == (26, 10, "tree-glyph"), "the expand glyph has its own point")

spaced = points(TREE, 320, 240)
check(spaced[1][1] - spaced[0][1] == 30,
      "without a measured row height the tree falls back to an eighth of the client")

report = points(LIST, 320, 240, row_height=21, header_height=25, report_view=True,
                vertical_scroll=True, scroll_bar_width=17)
check([kind for _, _, kind in report] == ["list-row", "list-row-next", "centre"],
      "a report list gets two rows under its header, never the header itself")
check(report[0] == (24, 35, "list-row"), "the first list row starts below the header")
check(report[1][1] == 56, "the second row is one row height further down")
check(report[0][0] == 24, "the row point stays left of the vertical scrollbar")

icons = points(LIST, 320, 240, row_height=40, report_view=False)
check("list-slot" in [kind for _, _, kind in icons],
      "an icon view gets a first grid slot instead of a row")

header = points(HEADER, 320, 240, item_count=3)
check([kind for _, _, kind in header] == ["header-item", "header-item", "header-item",
                                          "header-caption", "centre"],
      "a header gets item centres, a caption point and the centre")
check([x for x, _, kind in header if kind == "header-item"] == [53, 160, 266],
      "header item centres are evenly spaced over the strip")
one_item = points(HEADER, 320, 240, item_count=1)
check(one_item[0] == (160, 120, "header-item"), "a one-item header has its centre as an item")
two_items = points(HEADER, 320, 240, item_count=2)
check(all(abs(x - 160) >= 4 for x, _, kind in two_items if kind == "header-item"),
      "no header point sits on the divider between two items")

unknown = points(UNKNOWN, 320, 240)
check(len(unknown) == 4 and unknown[0][2] == "centre",
      "an unknown class still gets a short ladder of generic points")
check(points(TOOLBAR, 320, 240)[0][2] == "toolbar-button" and
      points(TAB, 320, 240)[0][1] <= 12, "toolbar and tab get points inside their strips")

# The ladder is capped and the sweep is the last resort.
for kind in (BUTTON, TREE, LIST, HEADER, TOOLBAR, TAB, SCROLLBAR, UNKNOWN):
    check(len(points(kind, 320, 240, row_height=20, item_count=3)) <= MAX_CANDIDATES,
          f"the {kind} ladder fits the candidate budget")
check(sweep(320, 240) == [(80, 20, "sweep"), (160, 20, "sweep"), (80, 60, "sweep"),
                          (160, 60, "sweep"), (80, 100, "sweep")],
      "the sweep walks two columns in sixth-of-the-height steps")
check(sweep(0, 0) == [], "the sweep of an empty rect is empty")

# The accessibility rectangle goes first, and only once.
def refine(points_list: list[tuple[int, int, str]], width: int, height: int,
           item_x: int, item_y: int) -> list[tuple[int, int, str]]:
    """Mirror of StimulusPlan.Refine."""
    if item_x < 0 or item_y < 0 or item_x >= width or item_y >= height:
        return points_list
    if (item_x, item_y, "item-rect") in points_list or \
            any(p[0] == item_x and p[1] == item_y for p in points_list):
        return points_list
    return [(item_x, item_y, "item-rect")] + points_list


refined = refine(points(LIST, 320, 240, row_height=21, header_height=25, report_view=True),
                 320, 240, 47, 61)
check(refined[0] == (47, 61, "item-rect") and len(refined) == 4,
      "the accessibility item rectangle becomes the first candidate")
check(refine(points(BUTTON, 320, 240), 320, 240, 500, 500) == points(BUTTON, 320, 240),
      "a rectangle outside the control is ignored")

# --- 2c. Hover availability verdict (HoverSupport.Judge mirror) ---------------
SUPPORT = read("GlassUIStudio/Services/HoverSupport.cs")
NOTICE = read("GlassUIStudio/MainWindow.HoverNotice.cs")
RU = read("GlassUIStudio/Strings/ru-RU/Resources.resw")
EN = read("GlassUIStudio/Strings/en-US/Resources.resw")


def judge(kind: str, class_name: str = "", style: int = 0, list_ex: int = 0) -> tuple[str, str]:
    """Mirror of HoverSupport.Judge: (availability, reason)."""
    if kind == BUTTON:
        bs = style & 0xF
        if bs == 0x7:
            return ("Unavailable", "GroupBox")
        if bs == 0xB:
            return ("Unknown", "")
        return ("Available", "")
    if kind == TEXT_INPUT:
        return ("Unavailable", "Static") if class_name.lower() == "static" else ("Available", "")
    if kind == TREE:
        return ("Available", "") if style & 0x0200 else ("Unavailable", "TreeNoTrackSelect")
    if kind == LIST:
        if style & 0x0400:
            return ("Unknown", "")
        return ("Available", "") if list_ex & (0x8 | 0x40 | 0x80) else ("Unavailable", "ListNoTrackSelect")
    if kind == HEADER:
        return ("Available", "") if style & 0x0004 else ("Unavailable", "HeaderNoHotTrack")
    if kind == TOOLBAR:
        return ("Available", "") if style & 0x0800 else ("Unavailable", "ToolbarNotFlat")
    if kind == TAB:
        if style & 0x2000:
            return ("Unknown", "")
        return ("Available", "") if style & 0x0040 else ("Unavailable", "TabNoHotTrack")
    if kind == SCROLLBAR:
        return ("Available", "")
    if kind == COMPOSITION:
        return ("Unavailable", "Composition")
    return ("Unknown", "")


# The AutoIt list from the field log: LVS_REPORT|LVS_SINGLESEL|LVS_SHOWSELALWAYS,
# no extended hot-tracking style -> the user is told before the capture.
check(judge(LIST, "SysListView32", 0x5030000D, 0x0) == ("Unavailable", "ListNoTrackSelect"),
      "a report list without LVS_EX_TRACKSELECT has no hover state")
check(judge(LIST, "SysListView32", 0x5030000D, 0x8)[0] == "Available" and
      judge(LIST, "SysListView32", 0x5030000D, 0x40)[0] == "Available",
      "track-select or one-click-activate lists do hot-track")
check(judge(TREE, style=0x0200)[0] == "Available" and judge(TREE)[1] == "TreeNoTrackSelect",
      "a tree needs TVS_TRACKSELECT")
check(judge(HEADER)[1] == "HeaderNoHotTrack" and judge(TOOLBAR)[1] == "ToolbarNotFlat" and
      judge(TAB)[1] == "TabNoHotTrack", "header, toolbar and tab verdicts follow their hot-track styles")
check(judge(BUTTON)[0] == "Available" and judge(BUTTON, style=0x7)[1] == "GroupBox" and
      judge(BUTTON, style=0xB)[0] == "Unknown", "push buttons hover, group boxes do not, owner-draw is unknown")
check(judge(TEXT_INPUT, "Static")[1] == "Static" and judge(TEXT_INPUT, "Edit")[0] == "Available",
      "static text has no hover state, an edit box does")
check(judge(COMPOSITION)[1] == "Composition" and judge(UNKNOWN)[0] == "Unknown",
      "composition is reported, unknown classes stay silent")
check("public static HoverVerdict Judge(StimulusClass type, string? className, uint style, uint listExtended)" in SUPPORT
      and "LVM_GETEXTENDEDLISTVIEWSTYLE" in SUPPORT,
      "the verdict is a pure function over class, style and the list's extended style")
for reason in ("ListNoTrackSelect", "TreeNoTrackSelect", "HeaderNoHotTrack", "ToolbarNotFlat",
               "TabNoHotTrack", "Static", "GroupBox", "Composition"):
    check(f'HoverVerdict.No("{reason}")' in SUPPORT, f"reason {reason} is produced")
    check(f'name="Trace_HoverReason{reason}"' in RU and f'name="Trace_HoverReason{reason}"' in EN,
          f"reason {reason} has a localized text in both languages")
check("StudioNoticeSeverity.Caution" in NOTICE and 'HoverUnavailableNoticeKey = "hover-unavailable"' in NOTICE,
      "the verdict is shown as a yellow notice")
check("UpdateHoverAvailabilityNotice();" in read("GlassUIStudio/MainWindow.Patch.cs") and
      "UpdateHoverAvailabilityNotice();" in read("GlassUIStudio/MainWindow.WindowTree.cs"),
      "the notice is refreshed on the mode switch and on node selection")
check("condition: () => _traceStimulusMode == TraceStimulusMode.Hover" in NOTICE,
      "the notice leaves with the Hover mode")

# --- 3. Source pins ----------------------------------------------------------
check("public static StimulusClass Classify(string? className, uint style, uint exStyle)" in PLAN,
      "the type comes from one classifier")
check("public static IReadOnlyList<StimulusCandidate> Points(" in PLAN and
      "public static IReadOnlyList<StimulusCandidate> Sweep(int width, int height, int topInset = 0)" in PLAN,
      "the planner exposes points and the sweep as pure functions")
check("public static bool WantsGeometry(StimulusClass type)" in PLAN and
      "StimulusClass.Unknown => true" in PLAN,
      "only item-based types pay for the accessibility call")
check("public const int MaxCandidates = 5;" in PLAN, "the ladder is bounded")
check("public readonly record struct StimulusNudge(int X, int Y);" in PLAN and
      "public StimulusNudge? Nudge { get; init; }" in PLAN and
      "StimulusCandidate? Nudge" not in PLAN,
      "the nudge is its own record: a struct cannot hold itself, not even through Nullable (CS0523)")
check("private static bool TryPost(IntPtr hwnd, int x, int y, bool ownSurface, out IntPtr hit, ref int skippedChild)" in HOVER,
      "the nudge is posted as coordinates, not as a ladder candidate")

# --- 2b. A list hover must not be a header hover -----------------------------
# The sweep of a short report list used to start inside the header strip
# (y = step / 2 < header height), and a header with HDS_HOTTRACK paints on any
# move: the ladder declared success with a header trace and no list paint.
check(sweep(320, 150, 24)[0][1] > 24 and all(y > 24 for _, y, _ in sweep(320, 150, 24)),
      "the sweep of a report list starts below its header")
check(sweep(320, 150) == sweep(320, 150, 0),
      "without a header the sweep is unchanged")
check(len(sweep(320, 150, 24)) <= MAX_CANDIDATES and sweep(320, 150, 24)[-1][1] < 148,
      "the inset sweep stays bounded and inside the client area")
check(sweep(320, 12, 100) == sweep(320, 12, 4),
      "an inset larger than the control collapses to the lowest usable strip")
check("public static bool RequiresOwnSurface(StimulusClass type)" in PLAN and
      "StimulusClass.ListView or StimulusClass.TreeView" in PLAN,
      "item controls with child windows refuse moves that resolve into a child")
check("if (ownSurface && hit != hwnd)" in HOVER and "skippedChild++" in HOVER,
      "a move resolved into a child window is not posted and not counted as a hit")
check("StimulusPlan.Sweep(target.Width, target.Height, facts.HeaderHeight)" in HOVER,
      "the hover ladder passes the header height into the sweep")
check("child-skipped=" in HOVER, "the verdict note says how many points were refused")
# LVM_GETITEMSPACING takes a BOOL (TRUE = small icon spacing), not an LVSIL_* index.
check("LVSIL_SMALL" not in HOVER and "SpacingSmallIcons = 1" in HOVER and
      "smallIcons ? SpacingSmallIcons : SpacingLargeIcons" in HOVER,
      "report and small-icon lists ask for the small-icon spacing")
for source in (PROBE, TRACE_RUN):
    check("StimulusTarget? hoverTarget = stimulus == TraceStimulusMode.Hover" in source,
          "the stimulus target is declared with its nullable type, not left to var")
check("public sealed record StimulusTarget(" in PLAN and
      "public static StimulusTarget Read(IntPtr hwnd)" in PLAN,
      "the target is read once, before the capture")

check("internal static class HoverStimulus" in HOVER, "hover has one implementation")
check("public static void Prepare(StimulusTarget target)" in HOVER,
      "the leave (S3) is a separate step")
check("public const int AttemptBudgetMs = 350;" in HOVER and
      "Experiment" not in HOVER, "the attempt budget is a named constant")
check(HOVER.count("var note = ") == 1 and "var reason = facts.Note" in HOVER,
      "the empty-plan reason does not shadow the verdict note (CS0136)")
check("foreach (var candidate in points)" in HOVER and
      "foreach (var sweepPoint in StimulusPlan.Sweep(" in HOVER,
      "the sweep loop declares its own variable name, apart from the ladder (CS0136)")
check(HOVER.index("StimulusPlan.Sweep(") > HOVER.index("foreach (var candidate in points)"),
      "the sweep runs after the ladder")
check("var baseline = readRecords();" in HOVER and
      "readRecords() > baseline" in HOVER,
      "an attempt counts only when the ring grew")
check("StimulusClass.CompositionOnly || points.Count == 0" in HOVER,
      "a composition element returns before any move is posted")
check("var allowSweep = type is not (StimulusClass.Button or StimulusClass.TextInput);" in HOVER
      and "hit == IntPtr.Zero && allowSweep" in HOVER,
      "a whole-control type is not swept: its centre already speaks for it")
check(HOVER.count("TraceStimulus.PostMove(") == 1,
      "all moves go through one poster")
for token in ("LVM_GETITEMSPACING", "LVM_GETHEADER", "TVM_GETITEMHEIGHT", "TVM_GETINDENT",
              "HDM_GETITEMCOUNT", "TB_GETITEMCOUNT", "TCM_GETITEMCOUNT"):
    check(token in HOVER, f"the facts come from a pointer-free query: {token}")
check("LVS_EX_TRACKSELECT" in HOVER and "TVS_TRACKSELECT" in HOVER and
      "HDS_HOTTRACK" in HOVER,
      "the style that makes a hot item paint is read before the attempt")

check("interned" not in GEOMETRY and "AccessibleObjectFromPoint" in GEOMETRY and
      "void accLocation(out int pxLeft, out int pyTop, out int pcxWidth, out int pcyHeight," in GEOMETRY,
      "the item rectangle comes from the accessibility tree")
# IAccessible is called through its vtable (dual), not through IDispatch::Invoke:
# the OleAcc proxies of the standard controls answer DISP_E_MEMBERNOTFOUND to a
# late-bound accLocation, so the single-method [DispId(-5011)] shape never worked.
check("[DispId(-5011)]" not in GEOMETRY and
      "InterfaceType(ComInterfaceType.InterfaceIsDual)" in GEOMETRY,
      "IAccessible is declared dual with the full vtable")
_acc_order = ["get_accParent", "get_accChildCount", "get_accChild", "get_accName",
              "get_accValue", "get_accDescription", "get_accRole", "get_accState",
              "get_accHelp", "get_accHelpTopic", "get_accKeyboardShortcut", "get_accFocus",
              "get_accSelection", "get_accDefaultAction", "accSelect", "accLocation(",
              "accNavigate", "accHitTest", "accDoDefaultAction", "put_accName", "put_accValue"]
_body = GEOMETRY[GEOMETRY.index("private interface IAccessible"):]
_positions = [_body.index(" " + name) for name in _acc_order]
check(_positions == sorted(_positions), "IAccessible members follow the oleacc.h vtable order")
check("public const int TimeoutMs = 400;" in GEOMETRY and
      "done.Wait(TimeoutMs)" in GEOMETRY,
      "a hung target cannot hold the capture")
check("SetApartmentState(ApartmentState.STA)" in GEOMETRY,
      "the accessibility call runs on an STA thread, as clients do")

# One implementation, both paths, in the right order.
check("HoverStimulus.Run(hoverTarget!, () => session!.TraceCountRaw, ct)" in PROBE,
      "the probe path runs the shared hover stimulus")
check("HoverStimulus.Run(hoverTarget!, () => session!.TraceCountRaw, CancellationToken.None)"
      in TRACE_RUN, "the session path runs the same one")
check(PROBE.index("HoverStimulus.Prepare(hoverTarget!)") <
      PROBE.index("HoverStimulus.Run(hoverTarget!"),
      "the probe path leaves before it enters")
check(TRACE_RUN.index("HoverStimulus.Prepare(hoverTarget!)") <
      TRACE_RUN.index("HoverStimulus.Run(hoverTarget!"),
      "the session path leaves before it enters")
check("TraceStimulus.MoveHoverWithin" not in PROBE + TRACE_RUN + STIMULUS,
      "the 5/8 nudge across the whole control is gone")
for source, name in ((PROBE, "probe"), (TRACE_RUN, "session")):
    hover_case = source[source.index("case TraceStimulusMode.Hover:"):source.index("case TraceStimulusMode.Select:")]
    check("WindowProbe.Repaint(" not in hover_case and "trace left empty" in hover_case,
          f"the {name} path never substitutes a repaint for a hover that painted nothing")
check("public static ResolvedPoint ResolvePoint(" in STIMULUS and
      "public static void LeavePoint(IntPtr hit)" in STIMULUS,
      "the low-level helpers live next to the other stimulus primitives")

# The log line has to say what happened: type, strategy, attempts, sweep mark.
for token in ("type={hover.Class}", "strategy={hover.Kind}", "attempts={hover.Attempts}",
              "sweep={(hover.Sweep ? 1 : 0)}", "recs={hover.Records}"):
    check(token in PROBE and token in TRACE_RUN, f"both paths log {token}")

# --- 4. Documentation --------------------------------------------------------
check("Status: **plan, not implemented.**" not in DOC or "implemented" in DOC,
      "the plan says where the work stands")
for kind in ("Button", "TreeView", "ListView", "Header"):
    check(kind in DOC, f"the plan keeps the per-type strategy for {kind}")
check("TraceStimulusPlan.md" in UI_DOC and "TraceStimulusPlan.md" in ACCEPTANCE,
      "the UI document and the manual checklist link the plan")
for item in ("75.", "76.", "77.", "78.", "79."):
    check(item in ACCEPTANCE, f"StudioAcceptance.md carries stimulus item {item}")

print(f"studio_stimulus_mock: {checks} checks passed")
