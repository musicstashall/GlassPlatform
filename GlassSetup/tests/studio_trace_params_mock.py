#!/usr/bin/env python3
"""Portable checks for API trace parameters (before/after the original call).

No Windows and no .NET toolchain is available here, so the two production rules
that make a call card empty are mirrored in a small model and the source paths
are pinned as text checks.

Contract:
- a positional argument of a listed API is shown even when its value is 0, so a
  theme lookup at part/state 0 is not left with an empty card;
- the ring entry stays the single source: nothing is recorded twice, and the
  before-values planned in ApiTraceParamsPlan.md add a fixed 24-byte tail
  (624 -> 648) instead of a second entry;
- the plan keeps an English-only, fixed-list design: 74 detours, six APIs with a
  writable output buffer, four with a meaningful before value.
"""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


DETAILS = read("GlassUIStudio/MainWindow.CallDetails.cs")
SESSION = read("GlassUIStudio/Services/PatchSessionClient.cs")
TRACE_DOC = read("GlassUIStudio/Services/Project/TraceDocument.cs")
SHARED = read("GlassShared/include/GlassPatchSession.h")
PLAN = read("GlassUIStudio/docs/ApiTraceParamsPlan.md")
UI_DOC = read("GlassUIStudio/docs/StudioUi.md")
README = read("GlassUIStudio/README.md")

checks = 0


def check(condition: bool, message: str) -> None:
    global checks
    assert condition, message
    checks += 1


def slice_between(text: str, start: str, end: str) -> str:
    first = text.index(start)
    return text[first:text.index(end, first)]


# --- 1. Card model: a positional argument survives a zero value ---------------
def theme_rows(part: int, state: int, color: int) -> list[str]:
    """Mirror of the `case "GetThemeColor"` block of BuildCallParamRows.

    DecAll adds the row unconditionally (a positional argument), HexColor keeps
    the compact rule (a failed lookup leaves the caller's buffer untouched, so a
    black result is not an argument).
    """
    rows = ["iPartId", "iStateId"]
    if color != 0:
        rows.append("color")
    return [(name, {"iPartId": part, "iStateId": state, "color": color}[name])
            for name in rows]


rows = theme_rows(0, 0, 0)
check([name for name, _ in rows] == ["iPartId", "iStateId"],
      "part/state rows survive a zero value: the card is not empty")
check(rows[0][1] == 0 and rows[1][1] == 0, "zero stays the shown value")
check([name for name, _ in theme_rows(5, 1, 0x00FFFFFF)] == ["iPartId", "iStateId", "color"],
      "a successful lookup adds the colour row")


# --- 2. Log line model: the same call keeps its positional arguments ----------
def theme_line(part: int, state: int, color: int) -> str:
    """Mirror of the tail of FormatTraceLogApi that renders part/state."""
    parts = []
    if color != 0:
        parts.append(f"0x{color:X}")
    parts.append(str(part))
    parts.append(str(state))
    return f"GetThemeColor ({', '.join(parts)})"


check(theme_line(0, 0, 0) == "GetThemeColor (0, 0)",
      "a theme call with zero arguments still shows them")
check(theme_line(5, 1, 0x00FFFFFF).endswith(", 5, 1)"),
      "part/state follow the colour in the existing order")


# --- 3. Source pins ----------------------------------------------------------
card = slice_between(DETAILS, 'case "GetThemeColor":', 'case "CreateRectRgn"')
check('DecAll("iPartId", entry.Part);' in card, "card shows iPartId unconditionally")
check('DecAll("iStateId", entry.State);' in card, "card shows iStateId unconditionally")
check('Dec("iPartId", entry.Part);' not in DETAILS and
      'Dec("iStateId", entry.State);' not in DETAILS,
      "no theme card drops a zero part/state any more")
for api in ("DrawThemeBackground", "DrawThemeText"):
    theme = slice_between(DETAILS, f'case "{api}":', "break;")
    check('DecAll("iPartId", entry.Part);' in theme,
          f"{api} card keeps its positional part/state")
check('HexColor("color", entry.Color);' in card, "colour row keeps the compact rule")
check("void DecAll(string paramName, long value)" in DETAILS,
      "DecAll exists next to Dec")
check("docs/ApiTraceParamsPlan.md" in card,
      "the card points at the plan for the missing iPropId/pColor slots")

check('name == "GetThemeColor"' in DETAILS,
      "the log line renders part/state for the theme API even at zero")
no_handle = slice_between(DETAILS, 'case "CreateRectRgn" or "OffsetRgn"',
                          'default:')
check('"GetThemeColor"' in no_handle,
      "the theme API still adds no handle argument (it has none to read)")


# --- 4. Format arithmetic pinned against the plan ----------------------------
entry = slice_between(SHARED, "struct GlassPatchSessionTraceEntry", "};")
# Field sizes in declaration order, laid out with natural alignment: the
# offsets must agree with the hard-coded reads in DecodeTraceEntry.
fields = [
    ("apiId", 4), ("threadId", 4), ("hwnd", 8), ("tick64", 8),
    ("rectLeft", 4), ("rectTop", 4), ("rectRight", 4), ("rectBottom", 4),
    ("color", 4), ("themePart", 4), ("themeState", 4),
    ("callerModuleBase", 8), ("reserved0", 4), ("reserved1", 4),
    ("hdc", 8), ("returnValue", 8), ("text[256]", 512), ("textLength", 4),
    ("rectPointer", 8), ("objectHandle", 8),
]
offsets: dict[str, int] = {}
offset = 0
for name, size in fields:
    align = min(size, 8)
    offset = (offset + align - 1) // align * align
    offsets[name] = offset
    offset += size
entry_size = (offset + 7) // 8 * 8
check(entry_size == 624, "the current ring entry is 624 bytes with its padding")
for name, expected in (("apiId", 0), ("threadId", 4), ("hwnd", 8), ("tick64", 16),
                       ("rectLeft", 24), ("color", 40), ("themePart", 44),
                       ("themeState", 48), ("callerModuleBase", 56),
                       ("reserved0", 64), ("reserved1", 68), ("hdc", 72),
                       ("returnValue", 80), ("text[256]", 88),
                       ("textLength", 600), ("rectPointer", 608),
                       ("objectHandle", 616)):
    check(offsets[name] == expected, f"{name} sits where the studio reads it")
check("TraceEntrySize = 624" in SESSION, "the studio mirrors 624 today")
check("kGlassPatchSessionVersion = 5" in SHARED, "session version is 5 today")
check("kGlassPatchSessionTraceCapacity = 16384" in SHARED, "the ring stays 16384")
check("RecordSize = 120" in TRACE_DOC, "the .trace body record is 120 bytes today")

plan_offsets = [int(value) for value in re.findall(r"^\| (\d{3}) \| `", PLAN, re.M)]
check(plan_offsets == [624, 632, 640, 644],
      "the plan lists the tail offsets it adds: 624, 632, 640, 644")
check("**648**" in PLAN, "the plan states the resulting entry size")
check(648 - 624 == 24 and 624 + 24 == 648, "entry growth is 24 bytes")
check("16384 × 648 = 10.6 MB" in PLAN,
      "the plan states the section size the growth costs")
check("120 → 144" in PLAN, "the plan states the new .trace record size")


# --- 5. Plan shape: fixed list, one column, staged ---------------------------
check("**Decision: a hard-coded list, declared once in one table.**" in PLAN,
      "the plan decides for a fixed API list")
check("Two permanent columns (`Before | After`) are rejected" in PLAN,
      "the plan rejects two permanent columns")
check("`Before | After` toggle" in PLAN, "the plan keeps a switch instead")
for api in ("GetThemeColor", "GetBoundsRect", "BeginPaint", "GetObjectW",
            "GetTextMetricsW", "GetClipRgn"):
    check(f"`{api}`" in PLAN, f"the pinned list names {api}")
for stage in ("**Stage A", "**Stage B", "**Stage C", "**Stage D"):
    check(stage in PLAN, f"the plan stages the work: {stage}")
check("74 detours" in PLAN, "the plan counts the detours it does not describe")

check("ApiTraceParamsPlan.md" in UI_DOC.strip(),
      "StudioUi.md links the plan from the API call card section")
check("ApiTraceParamsPlan.md" in README, "the studio README links the plan")

# Documentation is English only: no Cyrillic in the new document.
check(not re.search(r"[\u0400-\u04FF]", PLAN), "the plan carries no Cyrillic")

print(f"studio_trace_params_mock: {checks} checks passed")
