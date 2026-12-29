#!/usr/bin/env python3
"""Portable regression checks for the Studio UI requirement changes.

The C#/WinUI runtime is not available in the portable test environment.  The
small models below exercise the geometry/state rules; source and XAML checks
ensure that the production implementation contains the corresponding paths.
"""
from __future__ import annotations

from pathlib import Path
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
MAIN_PARTS = (
    "MainWindow.xaml.cs", "MainWindow.ApiTree.cs", "MainWindow.TraceLog.cs",
    "MainWindow.CallDetails.cs", "MainWindow.Probe.cs", "MainWindow.WindowTree.cs",
    "MainWindow.Inspector.cs", "MainWindow.TraceRun.cs", "MainWindow.Patch.cs",
    "MainWindow.TraceCustom.cs",
)
MAIN_CS = "\n".join(
    (ROOT / f"GlassUIStudio/{part}").read_text(encoding="utf-8")
    for part in MAIN_PARTS
)
CALL_DETAILS_CS = (ROOT / "GlassUIStudio/MainWindow.CallDetails.cs").read_text(encoding="utf-8")
TRACE_CS = (ROOT / "GlassUIStudio/Services/ProbeTraceClient.cs").read_text(encoding="utf-8")
PROBE_CS = (ROOT / "GlassUIStudio/Services/WindowProbe.cs").read_text(encoding="utf-8")
XAML_PATH = ROOT / "GlassUIStudio/MainWindow.xaml"
XAML = XAML_PATH.read_text(encoding="utf-8")
TAB_HOST_XAML = (ROOT / "GlassUIStudio/ThreadTabHost.xaml").read_text(encoding="utf-8")
TAB_HOST_CS = (ROOT / "GlassUIStudio/ThreadTabHost.xaml.cs").read_text(encoding="utf-8")


def indent_level(level: int, closer: bool) -> int:
    """Mirror TraceLogRowViewModel.IndentLevel."""
    return max(0, level - 1) if closer else level


def guide_count(ancestor_count: int, closer: bool) -> int:
    """Mirror the guide list projected by BuildTraceLogRow."""
    return max(0, ancestor_count - 1) if closer else ancestor_count


# A closer is one level below its opener, but both API texts start after the
# same number of indent cells plus the common expander slot.
for opener_level in range(8):
    opener_text_column = (opener_level + 1) * 24
    closer_text_column = (indent_level(opener_level + 1, True) + 1) * 24
    assert closer_text_column == opener_text_column, opener_level
    assert guide_count(opener_level + 1, True) == opener_level
assert indent_level(0, True) == 0  # unmatched root closer: never negative
assert indent_level(4, False) == 4

# Availability is deliberately two different outcomes: an exited process object
# retains a red snapshot, while a process which is no longer present clears it.
def availability_ui(status: str, root_exists: bool) -> str:
    if status == "not_found":
        return "empty"
    if status == "exited" or not root_exists:
        return "red"
    return "refresh"


assert availability_ui("exited", True) == "red"
assert availability_ui("alive", False) == "red"
assert availability_ui("alive", True) == "refresh"
assert availability_ui("not_found", False) == "empty"
assert availability_ui("unknown", True) == "refresh"

call_params = CALL_DETAILS_CS[
    CALL_DETAILS_CS.index("private static List<CallParamRow> BuildCallParamRows"):
]
assert "Call_Param_Api" not in call_params
assert "Call_Param_Time" not in call_params
# The card follows the selected API signature. The API name and timestamp stay
# in the trace row; they are not duplicated as generic parameter rows.
assert 'Name = entry.Api' not in call_params
assert 'Name = "Api"' not in call_params
assert "FormatTraceLogTime" not in call_params
assert 'Handle("hWnd", entry.Hwnd)' in call_params
assert 'Handle("hdc", entry.Hdc)' in call_params
assert 'Rect("rect")' in call_params
assert 'HexColor("color", entry.Color)' in call_params
assert 'Dec("part", entry.Part)' in call_params
assert 'Dec("state", entry.State)' in call_params
assert 'Name = "return"' in call_params

for caption in (
    "Class name", "HWND", "Size", "Position", "Screen coordinates",
    "Window text", "Process",
):
    assert f'Name = "{caption}"' in MAIN_CS
assert "ElementClassText" not in MAIN_CS
assert "ElementClassText" not in XAML
assert "public int IndentLevel => Node.IsCloser ? Math.Max(0, Level - 1) : Level;" in TRACE_CS
assert "public double IndentWidth => IndentLevel * IndentStep;" in TRACE_CS
assert "public bool ShowCloserParentGuide => Node.IsCloser && Level > 0;" in TRACE_CS
assert "{x:Bind ShowCloserParentGuide" in TAB_HOST_XAML
assert "GetCapturedProcessAvailability" in PROBE_CS
assert "Process.GetProcessById" in PROBE_CS and "process.HasExited" in PROBE_CS
assert "RefreshWindowTreeAvailability" in PROBE_CS
assert "MarkWindowTreeUnavailable" in PROBE_CS
assert "ClearCapturedTarget" in MAIN_CS
assert "_captureAvailabilityTimer" in MAIN_CS

xaml_root = ET.parse(XAML_PATH).getroot()
name_key = "{http://schemas.microsoft.com/winfx/2006/xaml}Name"
scroll = next(
    element for element in xaml_root.iter()
    if element.attrib.get(name_key) == "ElementParamsScroll"
)
assert scroll.attrib["HorizontalScrollBarVisibility"] == "Auto"
assert scroll.attrib["HorizontalScrollMode"] == "Enabled"
assert scroll.attrib["VerticalScrollBarVisibility"] == "Disabled"
element_list = next(
    element for element in xaml_root.iter()
    if element.attrib.get(name_key) == "ElementParamsList"
)
assert element_list.tag.rsplit("}", 1)[-1] == "ItemsControl"
assert 'x:DataType="services:CallParamRow"' in XAML
assert 'Text="Parameter"' in XAML and 'Text="Value"' in XAML

# Recycled tree containers created mid-drag stamp the in-flight column widths
# (mirrors the flat list), so row separators follow the header separators.
assert "TraceList_ContainerContentChanging" in MAIN_CS
assert "ApplyLogDragColumnWidths" in MAIN_CS
assert "TraceListContainerContentChanging" in TAB_HOST_CS
# The shared row menu carries tree-only expand/collapse-all actions.
assert "Развернуть всё" in MAIN_CS and "Свернуть всё" in MAIN_CS
assert "SetAllTraceNodesExpanded" in MAIN_CS
# Flat rows draw selection as an overlay: the stock container Selected fill
# is hidden under the stripe rows.
assert "FlatSelectBorder" in XAML
assert "SyncFlatSelectionOverlay" in MAIN_CS
# Header-sync diagnostics go to LogViewer (tracehead: prefix): drag lifecycle,
# release-time width audit of realized rows/headers, CCC stamp counter.
assert "TraceHeadLog" in MAIN_CS
assert "AuditLogDragWidths" in MAIN_CS
assert "_dragCccStamps" in MAIN_CS
assert "tracehead: scrollsync" in MAIN_CS
assert "AuditLogDragPositions" in MAIN_CS
assert "drag clamped" in MAIN_CS
assert "drag pos" in MAIN_CS
assert "DragColumnEdge" in MAIN_CS
assert "rowsSampled" in MAIN_CS
# Tree time cells trim like the flat list: an untrimmed timestamp paints past
# a narrowed column and the eye reads the text edge as the column boundary.
time_cell = TAB_HOST_XAML.index('Text="{x:Bind TimeText}"')
assert 'TextTrimming="CharacterEllipsis"' in TAB_HOST_XAML[time_cell:time_cell + 300]
# Collapse/expand-all keeps the selected row (or its nearest visible ancestor)
# at the same viewport coordinates via a fixed row-height anchor.
assert "TraceLogRowHeight" in MAIN_CS
assert "anchorY" in MAIN_CS
assert "anchor.Parent" in MAIN_CS

print("PASS: Studio UI indentation, English tables, horizontal scrolling and availability models")
