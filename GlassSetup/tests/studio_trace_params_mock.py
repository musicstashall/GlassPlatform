#!/usr/bin/env python3
"""Portable checks for API trace parameters (before/after the original call).

No Windows and no .NET toolchain is available here, so the production rules that
build a call card are mirrored in a small model and the source paths are pinned
as text checks.

Contract:
- a positional argument is shown even when its value is 0, so a theme lookup at
  part/state 0 is not left with an empty card;
- an argument the call writes into a caller buffer is captured at hook entry and
  carried in the same ring entry (a 24-byte tail, 624 -> 648), never in a second
  entry: one call is one record;
- the theme handle is a parameter too: its record carries the class the probe read
  from the handle itself (uxtheme's `GetThemeClass`), so the `hTheme` row expands
  into `class Button` and the class survives a saved trace;
- whether an out-parameter was written at all is decided by the call's HRESULT,
  not by the value it left behind: a zeroed buffer after a failed theme lookup is
  not "black", and it gets no colour swatch;
- the trace list and the parameter table carry numbers only; a constant name and
  the filled colour patch live one level down, on the row's expansion;
- the colours of those values come from one scheme (a text value is orange, a
  constant name is burgundy, a number is ordinary text) that both the list and the
  table read, in either theme;
- the card keeps one value column; a `was ...` / `now ...` suffix marks the other
  side of the call, and a `Before` toggle swaps the column to the arguments as
  they arrived;
- the saved trace body is version 3 (148-byte records with the theme class) and a
  version 2 (144-byte) and version 1 (120-byte) file still open.
"""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


DETAILS = read("GlassUIStudio/MainWindow.CallDetails.cs")
SESSION = read("GlassUIStudio/Services/PatchSessionClient.cs")
CLIENT = read("GlassUIStudio/Services/ProbeTraceClient.cs")
TRACE_DOC = read("GlassUIStudio/Services/Project/TraceDocument.cs")
SHARED = read("GlassShared/include/GlassPatchSession.h")
PROBE = read("GlassCore/src/Hooks/ApiProbe.cpp")
XAML = read("GlassUIStudio/MainWindow.xaml")
RESW_RU = read("GlassUIStudio/Strings/ru-RU/Resources.resw")
RESW_EN = read("GlassUIStudio/Strings/en-US/Resources.resw")
PLAN = read("GlassUIStudio/docs/ApiTraceParamsPlan.md")
PROJECT_FORMAT = read("GlassUIStudio/docs/ProjectFormat.md")
PIPELINE = read("GlassUIStudio/docs/TraceAnalysisPipeline.md")
UI_DOC = read("GlassUIStudio/docs/StudioUi.md")
ACCEPTANCE = read("GlassUIStudio/docs/StudioAcceptance.md")
PAINT_TRACE = read("GlassCore/src/Hooks/PaintTrace.cpp")
README = read("GlassUIStudio/README.md")

checks = 0


def check(condition: bool, message: str) -> None:
    global checks
    assert condition, message
    checks += 1


def slice_between(text: str, start: str, end: str) -> str:
    first = text.index(start)
    return text[first:text.index(end, first)]


# --- 1. Card model: what the call wrote, and whether it wrote at all ---------
def pcolor_row(hresult: int, color: int, before: int | None,
               show_before: bool = False) -> tuple[str, bool, str]:
    """Mirror of the pColor row: (value, has colour patch, hint).

    The value is always a number: the filled rectangle is a child row of it. The
    HRESULT decides whether the call wrote the out-parameter; a zero value means
    "black" only when the call succeeded, so an unwritten buffer gets no patch —
    it is not a colour the call produced.
    """
    wrote = hresult >= 0
    after = color if wrote else None
    if show_before and before is not None:
        hint = f"now 0x{after:X}" if after is not None and after != before else ""
        return (f"0x{before:X}", wrote, hint)
    if after is not None:
        hint = f"was 0x{before:X}" if before is not None and before != after else ""
        return (f"0x{after:X}", True, hint)
    if before is not None:
        return (f"0x{before:X}", False, "not written")
    return ("—", False, "")


FAILED = -2147023728  # 0x80070490 E_PROP_ID_UNSUPPORTED
OK = 0

# The reported case: a failed lookup over a zeroed buffer showed a black swatch.
check(pcolor_row(FAILED, 0, 0) == ("0x0", False, "not written"),
      "a failed lookup is not presented as a black colour")
check(pcolor_row(FAILED, 0, 0x123456) == ("0x123456", False, "not written"),
      "a failed lookup shows the caller's buffer, not a colour")
check(pcolor_row(FAILED, 0, None) == ("—", False, ""),
      "a v1 trace without a before value shows no value at all")
check(pcolor_row(OK, 0, None) == ("0x0", True, ""),
      "a successful black lookup keeps its swatch: zero is a real colour")
check(pcolor_row(OK, 0, 0x123456) == ("0x0", True, "was 0x123456"),
      "a written colour carries the before-value")
check(pcolor_row(OK, 0x123456, 0x123456) == ("0x123456", True, ""),
      "an unchanged value has no suffix")
check(pcolor_row(OK, 0, 0x123456, show_before=True) == ("0x123456", True, "now 0x0"),
      "Before mode swaps the column and says what the call left")
check(pcolor_row(FAILED, 0, 0x123456, show_before=True) == ("0x123456", False, ""),
      "an unwritten buffer gets no colour patch in either mode")


def theme_headers(prop: int | None) -> list[str]:
    names = ["iPartId", "iStateId"]
    if prop is not None:
        names.append("iPropId")
    names.append("pColor")
    return names


check(theme_headers(None) == ["iPartId", "iStateId", "pColor"],
      "a theme call at (0, 0) keeps its positional rows")


# --- 2. Log line model ------------------------------------------------------
def theme_line(part: int, state: int, prop: int | None, written: int | None,
               before: int | None) -> str:
    parts = [str(part), str(state)]
    if prop is not None:
        parts.append(str(prop))
    if (written or 0) != 0 or before is not None:
        parts.append(f"0x{(written or 0) or (before or 0):X}")
    return f"GetThemeColor ({', '.join(parts)})"


check(theme_line(0, 0, None, 0, None) == "GetThemeColor (0, 0)",
      "the log line keeps positional arguments at zero")
check(theme_line(5, 1, 3803, 0xFFFFFF, 0) == "GetThemeColor (5, 1, 3803, 0xFFFFFF)",
      "the log line follows the signature order")


# --- 3. Native producer: capture before the call, one entry ------------------
check("struct Prefetched" in PROBE, "the probe has a stack-local before snapshot")
theme_body = slice_between(PROBE, "HRESULT WINAPI Probe_GetThemeColor", "return result;")
check("Prefetched pre;" in theme_body, "the theme detour declares the snapshot")
check(theme_body.index("pre.pre0 = static_cast<UINT64>(*pColor);") <
      theme_body.index("g_origGetThemeColor(hTheme, iPartId, iStateId, iPropId, pColor)"),
      "the colour is read before the original call writes it")
check("pre.arg0 = iPropId;" in theme_body, "iPropId travels in the arg0 slot")
check("pre.flags |= 1u;" in theme_body and "pre.flags |= 4u;" in theme_body,
      "the flags say which slots were really captured")

bounds_body = slice_between(PROBE, "UINT WINAPI Probe_GetBoundsRect", "return result;")
check(bounds_body.index("PackPair(rect->left, rect->top)") <
      bounds_body.index("g_origGetBoundsRect(hdc, rect, flags)"),
      "GetBoundsRect snapshots the caller's RECT before the call")
check("0, pre);" in bounds_body, "the snapshot reaches the ring write")

paint_body = slice_between(PROBE, "HDC WINAPI Probe_BeginPaint", "return hdc;")
check(paint_body.index("PackPair(lpPaint->rcPaint.left") <
      paint_body.index("g_origBeginPaint(hWnd, lpPaint)"),
      "BeginPaint snapshots rcPaint before the call")

check("Record(DWORD apiId, HWND hwnd, const RECT* rect = nullptr, DWORD color = 0," in PROBE
      and "const Prefetched& pre = Prefetched{}" in PROBE,
      "Record carries the snapshot as an optional tail")
for field in ("entry.pre0 = pre.pre0;", "entry.pre1 = pre.pre1;",
              "entry.arg0 = pre.arg0;", "entry.preFlags = pre.flags;"):
    check(field in PROBE, f"the ring write stores {field}")


# --- 4. Ring layout: the 24-byte tail, offsets pinned against the decoder ----
entry = slice_between(SHARED, "struct GlassPatchSessionTraceEntry", "\n    };")
for field in ("UINT64 pre0 = 0;", "UINT64 pre1 = 0;", "LONG arg0 = 0;",
              "DWORD preFlags = 0;"):
    check(field in entry, f"the entry declares {field}")

fields = [
    ("apiId", 4), ("threadId", 4), ("hwnd", 8), ("tick64", 8),
    ("rectLeft", 4), ("rectTop", 4), ("rectRight", 4), ("rectBottom", 4),
    ("color", 4), ("themePart", 4), ("themeState", 4),
    ("callerModuleBase", 8), ("reserved0", 4), ("reserved1", 4),
    ("hdc", 8), ("returnValue", 8), ("text[256]", 512), ("textLength", 4),
    ("rectPointer", 8), ("objectHandle", 8),
    ("pre0", 8), ("pre1", 8), ("arg0", 4), ("preFlags", 4),
    ("themeClass[32]", 64),
]
offsets: dict[str, int] = {}
offset = 0
for name, size in fields:
    align = min(size, 8)
    offset = (offset + align - 1) // align * align
    offsets[name] = offset
    offset += size
entry_size = (offset + 7) // 8 * 8
check(entry_size == 712, "the entry is 712 bytes with its tails and padding")
for name, expected in (("apiId", 0), ("threadId", 4), ("hwnd", 8), ("tick64", 16),
                       ("rectLeft", 24), ("color", 40), ("themePart", 44),
                       ("themeState", 48), ("callerModuleBase", 56),
                       ("reserved0", 64), ("reserved1", 68), ("hdc", 72),
                       ("returnValue", 80), ("text[256]", 88),
                       ("textLength", 600), ("rectPointer", 608),
                       ("objectHandle", 616), ("pre0", 624), ("pre1", 632),
                       ("arg0", 640), ("preFlags", 644),
                       ("themeClass[32]", 648)):
    check(offsets[name] == expected, f"{name} sits where the studio reads it")

check("TraceEntrySize = 712" in SESSION, "the studio mirrors the entry size")
check("Version = 7" in SESSION, "the studio mirrors the session version")
check("kGlassPatchSessionVersion = 7" in SHARED, "the native session version is 7")
check("kGlassPatchSessionTraceCapacity = 16384" in SHARED, "the ring stays 16384")
for read_offset in ("entryOffset + 624", "entryOffset + 632", "entryOffset + 640",
                    "entryOffset + 644", "entryOffset + 648"):
    check(read_offset in SESSION, f"the decoder reads the tail at {read_offset}")


# --- 5. Studio model and card wiring ----------------------------------------
check("ulong Pre0 = 0, ulong Pre1 = 0, int Arg0 = 0, uint PreFlags = 0," in CLIENT and
      'string ThemeClass = "")' in CLIENT,
      "the raw entry carries the tail and the theme class")
check("public bool HasPre0 => (PreFlags & 1u) != 0;" in CLIENT and
      "public bool HasArg0 => (PreFlags & 4u) != 0;" in CLIENT,
      "the flags are decoded into named predicates")
check("public static (int First, int Second) UnpackPair(ulong packed)" in CLIENT,
      "a packed RECT pair has one unpacking rule")
check("public string WasText" in CLIENT and "WasVisibility" in CLIENT,
      "a row can carry the other side of the call")

first = DETAILS.index('case "GetThemeColor":')
card = slice_between(DETAILS[first + 1:], 'case "GetThemeColor":', 'case "CreateRectRgn"')
check('DecAll("iPartId", entry.Part);' in card, "card shows iPartId unconditionally")
check('DecAll("iStateId", entry.State);' in card, "card shows iStateId unconditionally")
check('Name = "iPropId"' in card and "entry.HasArg0" in card,
      "iPropId comes from the arg0 slot")
check("unchecked((int)entry.ReturnValue) >= 0" in card,
      "the HRESULT decides whether the call wrote pColor")
check('pColorRow.WasText = "not written";' in card,
      "an unwritten out-parameter says so instead of faking a colour")
check("AddColorSwatch(pColorRow, written);" in card and
      "if (wrote)\n                            AddColorSwatch(pColorRow, passed);" in card,
      "only a real colour value gets a colour patch, and it is a child row")
check("pColorRow.ColorRef" not in card,
      "the pColor value itself stays a number in the table")
check('Dec("iPartId", entry.Part);' not in DETAILS,
      "no theme card drops a zero part/state any more")
for api in ("DrawThemeBackground", "DrawThemeText"):
    theme = slice_between(DETAILS, f'case "{api}":', "break;")
    check('DecAll("iPartId", entry.Part);' in theme,
          f"{api} card keeps its positional part/state")

check("static string Hint(string label, string value, string other)" in DETAILS,
      "the was/now suffix has one formatting rule")
check('Hint("was",' in DETAILS and 'Hint("now",' in DETAILS,
      "the suffix can name either side of the call")
check("void RectWithHistory(string paramName)" in DETAILS,
      "a rectangle row carries both sides of the call")
bounds = slice_between(DETAILS, 'case "GetBoundsRect":', 'case "SetBkMode":')
check('RectWithHistory("lpRect");' in bounds, "GetBoundsRect shows its before-value")
paint = slice_between(DETAILS, 'case "BeginPaint":', 'case "EndPaint":')
check('RectWithHistory("rcPaint");' in paint, "BeginPaint shows its before-value")

check("private static (string Kind, string Name)? ReturnConstant(string apiName, long value)"
      in DETAILS, "return codes are named through one table")
for token in ('"S_OK"', '"E_PROP_ID_UNSUPPORTED"', '"TRUE"', '"OBJ_BITMAP"',
              '"SIMPLEREGION"', '"TA_LEFT"', '"DCB_RESET"', '"HGDI_ERROR"',
              '"CLR_INVALID"', '"GDI_ERROR"'):
    check(token in DETAILS, f"the return table names {token}")
check("if (ReturnConstant(name, entry.ReturnValue) is { } returnConstant)" in DETAILS,
      "the name is attached to the return row")
check('BoolsName(long value) => value == 0 ? "FALSE" : "TRUE";' in DETAILS,
      "a BOOL is named TRUE/FALSE and leaves every number to the table")
check('returnRow.Children.Add(ConstantRow(returnConstant.Kind, returnConstant.Name));'
      in DETAILS, "the constant name and its kind are a child row of return")
check("var returnText = FormatTraceHandle(entry.ReturnValue);" not in DETAILS,
      "the return value is not decorated with the name in the table")

# --- 4b. Numbers in the list and the table, names on the expansion ----------
log_body = slice_between(DETAILS, "private static string FormatTraceLogApi", "private static (string Kind")
for helper in ("RopName(", "ColorIndexName(", "StockObjectName(", "BkModeName(",
               "ReturnConstant("):
    check(helper not in log_body, f"the trace list shows the raw number, not {helper})")
check('parts.Add($"0x{unchecked((uint)entry.Part):X}");' in log_body,
      "the rop argument is a number in the list")

check("static void AddConstant(CallParamRow row, string kind, string? name)" in DETAILS,
      "a constant name is added as a child row, never inline")
check('static void AddColorSwatch(CallParamRow row, uint color)' in DETAILS and
      'row.Children.Add(new() { Name = "color", Value = "", ColorRef = color });' in DETAILS,
      "the filled patch is a child row of the numeric value")
hex_color = slice_between(DETAILS, "void HexColor(string paramName, long value, bool force = false)", "void BlitScalars")
check("ColorRef =" not in hex_color and "AddColorSwatch(row," in hex_color,
      "a colour parameter keeps its number and puts the patch one level down")
rop_row = slice_between(DETAILS, "void RopRow(string paramName, long rop)", "uint? StockBrushColorOf")
check('Value = $"0x{unchecked((uint)rop):X}"' in rop_row and
      'AddConstant(row, "rop", RopName(unchecked((uint)rop)));' in rop_row,
      "the rop row is a number that expands into its name")
bool_row = slice_between(DETAILS, "void BoolRow(string paramName, bool value)", "static void AddColorSwatch")
check('Value = value ? "1" : "0"' in bool_row and
      'ConstantRow("BOOL", value ? "TRUE" : "FALSE")' in bool_row,
      "a BOOL parameter is 1/0 in the table and TRUE/FALSE on its expansion")

# The card switch, not the object breakdown that repeats some of these names.
card_switch = slice_between(DETAILS, "        switch (name)", "        var returnRow")
card_switch = card_switch[card_switch.rindex("switch (name)"):]  # the card, not the log line
for api in ("SetBkMode", "CreatePen", "GetSysColor", "GetSysColorBrush", "GetStockObject"):
    block_api = slice_between(card_switch, f'case "{api}":', "break;")
    check("AddConstant(" in block_api, f"{api} names its constant on the expansion")
    check("entry.Part})" not in block_api and "entry.State})" not in block_api,
          f"{api} keeps its argument a number")
theme_card = slice_between(card_switch, 'case "GetThemeColor":', 'case "CreateRectRgn"')
check('Value = entry.Arg0.ToString(CultureInfo.InvariantCulture)' in theme_card and
      'Name = "hex"' in theme_card,
      "iPropId is one number in the table; its hex is a child row")
check(" (0x" not in theme_card, "no value carries a second base in parentheses")

# No name (number) hybrid anywhere: the number is the row, the name is a child.
for leftover in ("OBJ_BRUSH (2)", "OBJ_PEN (1)", "OBJ_FONT (6)", "OBJ_BITMAP (7)",
                 "OBJ_REGION (8)", "OBJ_MEMDC (11)", "OBJ_PAL (5)", "BS_SOLID (0)",
                 "BS_NULL (1)", "PS_NULL (5)", "PS_SOLID (0)"):
    check(leftover not in DETAILS, f"no inline name with a number: {leftover}")
check("SRCCOPY (1" not in DETAILS and "TRANSPARENT (1)" not in DETAILS and
      "COLOR_SCROLLBAR (15)" not in DETAILS,
      "log and table rows are not decorated with a name in parentheses")

# Toggle: one value column, switched by one button.
check('x:Name="CallParamBeforeToggle"' in XAML and 'Content="Before"' in XAML,
      "the card header carries a Before toggle")
check("private void CallParamBeforeToggle_Click" in DETAILS,
      "the toggle rebuilds the rows")
check("bool showBefore = false" in DETAILS, "the builder takes the column mode")
check('_callParamRoots = BuildCallParamRows(entry, _callParamObjectMap, _callParamShowBefore);'
      in DETAILS, "the toggle rebuilds from the stored entry, not from the trace")
check("CallParamValueHeader.Text =" not in DETAILS,
      "the column caption stays Value: the toggle says which side it shows")
check(XAML.count('TextWrapping="NoWrap"') >= 2,
      "a parameter-table caption cannot wrap the header into two lines")

# Theme APIs: part/state are positional in the log line too, and in signature
# order (before the rect the shared tail appends).
check('case "DrawThemeBackground" or "DrawThemeBackgroundEx":' in DETAILS,
      "DrawThemeBackground lays out its own arguments")
check('case "DrawThemeText" or "DrawThemeTextEx":' in DETAILS,
      "DrawThemeText lays out its own arguments")
check("textAddedAbove" in DETAILS,
      "theme text is not appended twice")
check('name is not ("BitBlt" or "PatBlt" or "StretchBlt" or "BeginPaint" or "GetThemeColor" or'
      in DETAILS,
      "the shared tail skips the APIs that lay out their own arguments")
theme_case = slice_between(DETAILS, 'case "DrawThemeText" or "DrawThemeTextEx":', "break;")
check('parts.Add(entry.Part.ToString(CultureInfo.InvariantCulture));' in theme_case and
      'parts.Add(entry.State.ToString(CultureInfo.InvariantCulture));' in theme_case,
      "a theme draw shows part/state even at zero")
check('Name = "pColor"' in card and "color swatch" not in XAML,
      "the swatch stays a per-row element")
check('Width="28" Height="14"' in XAML and 'Width="14" Height="14"' not in XAML,
      "the colour patch is a rectangle, wide enough to read the colour")
check("<TextBlock Grid.Column=\"1\" Text=\"{x:Bind WasText, Mode=OneWay}\"" in XAML,
      "the card template renders the other side")
check("Trace_CallParamWasFormat" not in RESW_RU and
      "Trace_CallParamWasFormat" not in RESW_EN,
      "the table stays English like its parameter names (no half-localized table)")


# --- 5a. Colour scheme of the values ----------------------------------------
PALETTE = read("GlassUIStudio/Services/ParamPalette.cs")
TAB_HOST = read("GlassUIStudio/ThreadTabHost.xaml")
APP_XAML = read("GlassUIStudio/App.xaml")


def palette_pair(field: str) -> tuple[int, int]:
    """Parse `new(Color.FromArgb(...), Color.FromArgb(...))` of one role."""
    match = re.search(
        rf"{field} =\s*new\(Color\.FromArgb\(([^)]+)\), Color\.FromArgb\(([^)]+)\)\);",
        PALETTE)
    assert match, f"the palette declares {field}"
    def argb(arguments: str) -> int:
        parts = [int(part.strip(), 16 if part.strip().startswith("0x") else 10)
                 for part in arguments.split(",")]
        assert len(parts) == 4, arguments
        return (parts[0] << 24) | (parts[1] << 16) | (parts[2] << 8) | parts[3]
    return argb(match.group(1)), argb(match.group(2))


check([line.strip() for line in PALETTE.splitlines()
       if line.strip() in ("Number,", "Text,", "Constant,")] == ["Number,", "Text,", "Constant,"],
      "the scheme names its roles: number, text, constant name")
check("public enum ParamValueRole" in PALETTE and "public readonly record struct ParamValueColors"
      in PALETTE, "the palette is a role table, not a set of loose brushes")
check(palette_pair("TextColors") == (0xFFC2410C, 0xFFFF9E57),
      "a text value is the saturated orange the trace list already uses")
check(palette_pair("ConstantColors") == (0xFF8C1D40, 0xFFE08AA0),
      "a constant name is burgundy, distinct from the orange text")
check(palette_pair("NumberColors")[0] == 0x9E000000 and palette_pair("NumberColors")[1] == 0xC5FFFFFF,
      "a number keeps the secondary text colour it had before")
for role, colours in (("Number", "NumberColors"), ("Text", "TextColors"),
                      ("Constant", "ConstantColors")):
    check(f"[ParamValueRole.{role}] = {colours}," in PALETTE,
          f"the scheme maps the {role} role to its colours")
check("public static ParamValueColors ColorsOf(ParamValueRole role)" in PALETTE,
      "the scheme can be read back, ready for a settings editor")
check("public static SolidColorBrush Brush(ParamValueRole role)" in PALETTE and
      "public static void ApplyTheme(bool dark)" in PALETTE,
      "one role gives one brush, and the theme swaps the colour")
check("brush.Color = color;" in PALETTE,
      "a theme change repaints the same brush instead of rebuilding rows")

# The row only declares its role; both the list and the table read the scheme.
check("public ParamValueRole ValueRole { get; set; }" in CLIENT and
      "public SolidColorBrush ValueBrush => ParamPalette.Brush(ValueRole);" in CLIENT,
      "a table row takes its colour from the palette by role")
check("public SolidColorBrush TextBodyBrush => ParamPalette.Brush(ParamValueRole.Text);" in CLIENT,
      "the trace list paints its text with the same orange")
check('Foreground="{x:Bind ValueBrush}"' in XAML,
      "the card template paints the value with the role brush")
check(TAB_HOST.count('Foreground="{x:Bind TextBodyBrush}"') == 2 and
      "TraceApiTextBrush" not in TAB_HOST and "TraceApiTextBrush" not in APP_XAML,
      "the list and the table read one scheme, not a theme-dictionary brush")

# Roles of the rows the card builds.
check("private static CallParamRow ConstantRow(string name, string value)" in DETAILS and
      "ValueRole = ParamValueRole.Constant" in DETAILS,
      "a constant name row is built by one helper")
check("private static CallParamRow TextRow(string name, string value)" in DETAILS and
      "ValueRole = ParamValueRole.Text" in DETAILS,
      "a text value row is built by one helper")
check("private static CallParamRow NamedRow(string name, string? constant, long number)" in DETAILS,
      "an unnamed constant stays a number of the ordinary colour")
check(DETAILS.count("ValueRole = ParamValueRole.") == 3,
      "roles are set in the three row helpers only")
check('row.Children.Add(ConstantRow(kind, name!));' in DETAILS,
      "every constant added to an expansion is burgundy")
check('row.Children.Add(new() { Name = "type"' not in DETAILS,
      "no object-type row escapes the scheme")
check('TextRow("class"' in DETAILS and 'TextRow("text"' in DETAILS and
      'TextRow("faceName"' in DETAILS, "the theme class and every text value are orange")
check('row.Children.Add(new() { Name = "faceName"' not in DETAILS,
      "no font face row escapes the scheme")

# The theme follows the window, not the application: the studio can override it.
for source in ("GlassUIStudio/MainWindow.xaml.cs", "GlassUIStudio/MainWindow.Settings.cs"):
    check("ParamPalette.ApplyTheme" in read(source), f"{source} reapplies the scheme on a theme change")
check("RootGrid.ActualThemeChanged" in read("GlassUIStudio/MainWindow.Settings.cs") and
      "ParamPalette.ApplyTheme(RootGrid.ActualTheme == ElementTheme.Dark);"
      in read("GlassUIStudio/MainWindow.Settings.cs"),
      "the system theme switch repaints the values too")

# What the roles mean, as a model: the numbers the reader sees.
SCHEME = {"text": palette_pair("TextColors"), "constant": palette_pair("ConstantColors")}


def colour_of(kind: str, dark: bool) -> int:
    light, dark_colour = SCHEME[kind]
    return dark_colour if dark else light


check(colour_of("text", False) == 0xFFC2410C and colour_of("text", True) == 0xFFFF9E57,
      "the text value is orange in both themes")
check(colour_of("constant", False) == 0xFF8C1D40 and colour_of("constant", True) == 0xFFE08AA0,
      "the constant name is burgundy in both themes")
check(colour_of("text", False) != colour_of("constant", False),
      "text and constant name are never the same colour")


# --- 5b. The theme handle and its class -------------------------------------
check("void ThemeHandle(string paramName)" in DETAILS,
      "the card has a row builder for the theme handle")
check('TextRow("class"' in DETAILS, "the row expands into the theme class")
check('string.IsNullOrEmpty(entry.ThemeClass) ? "—" : entry.ThemeClass' in DETAILS,
      "a record without a class says so instead of inventing one")
check(DETAILS.count('ThemeHandle("hTheme");') == 3,
      "every theme case of the card shows the theme handle "
      "(the two draw pairs share a body, GetThemeColor has its own)")
check("wchar_t themeClass[32] = {};" in SHARED,
      "the ring entry carries the class next to the handle")
check("entry.themeClass[0] = L'\\0';" in PROBE,
      "the probe clears the slot for a call without a theme")
check("entry.themeClass[0] = L'\\0';" in PAINT_TRACE,
      "the second producer cannot inherit somebody else's class")
check("#include <Helpers/ThemeHelper.h>" in PROBE and
      "Shared::ThemeHelper::GetThemeClass(theme, buffer, capacity)" in PROBE,
      "the class comes from the shared ThemeHelper::GetThemeClass every theme hook uses")
check("MAKEINTRESOURCEA(74)" not in PROBE,
      "the probe does not resolve the undocumented ordinal a second time")
check("__try" in PROBE and "__except (EXCEPTION_EXECUTE_HANDLER)" in PROBE,
      "the call is SEH-guarded: a dead handle must not take the target down")
check(PROBE.count("const ThemeRef theme = ThemeOf(hTheme);") == 5,
      "every theme detour resolves the class of the handle it was given")
check("if (!theme || !RecordingNow())" in PROBE,
      "the class is read only while the trace records: the detour stays cheap")
check(PROBE.count("theme.handle, Prefetched{}, theme.className)") == 4,
      "the four theme draws pass the handle and the class to the ring write")
check("theme.handle, pre, theme.className);" in PROBE,
      "GetThemeColor passes the handle and the class to the ring write")

theme_log = slice_between(DETAILS, 'case "DrawThemeBackground" or "DrawThemeBackgroundEx":',
                          'break;')
check(theme_log.index("entry.ObjectHandle") < theme_log.index("entry.Hdc"),
      "the log line starts a theme draw with the theme handle")
theme_color_log = slice_between(DETAILS, 'case "GetThemeColor":', 'break;')
check("entry.ObjectHandle" in theme_color_log and
      theme_color_log.index("entry.ObjectHandle") < theme_color_log.index("entry.Part"),
      "GetThemeColor starts its argument list with the theme handle")


# --- 5c. No switch may repeat a case label (CS0152 means no build) -----------
def duplicate_case_labels(source: str) -> list[str]:
    """Labels repeated inside one switch block, found without a C# compiler."""
    masked = list(source)
    index, length = 0, len(source)
    while index < length:
        char = source[index]
        if char == "/" and index + 1 < length and source[index + 1] in "/*":
            while index < length and source[index] != "\n":
                masked[index] = " "
                index += 1
        elif char == '"':
            masked[index] = " "
            index += 1
            while index < length:
                if source[index] == "\\":
                    masked[index] = " "
                    if index + 1 < length:
                        masked[index + 1] = " "
                    index += 2
                    continue
                if source[index] in '"\n':
                    break
                masked[index] = " "
                index += 1
            if index < length and source[index] == '"':
                masked[index] = " "
                index += 1
        else:
            index += 1
    flat = "".join(masked)
    found: list[str] = []
    for opening in re.finditer(r"\bswitch\s*\(", flat):
        depth, started, end = 0, False, None
        for position in range(opening.end(), len(flat)):
            if flat[position] == "{":
                depth += 1
                started = True
            elif flat[position] == "}":
                depth -= 1
                if started and depth == 0:
                    end = position
                    break
        if end is None:
            continue
        body = source[opening.start():end]
        seen: set[str] = set()
        for match in re.finditer(r'\bcase\s+((?:"(?:[^"\\]|\\.)*"|\s|or)*?)\s*:', body):
            for label in re.findall(r'"(?:[^"\\]|\\.)*"', match.group(1)):
                if label in seen:
                    found.append(label)
                seen.add(label)
    return found


for source_name in ("GlassUIStudio/MainWindow.CallDetails.cs",
                    "GlassUIStudio/MainWindow.ApiTree.cs",
                    "GlassUIStudio/MainWindow.Probe.cs",
                    "GlassUIStudio/Services/Project/TraceDocument.cs"):
    repeated = duplicate_case_labels(read(source_name))
    check(not repeated, f"{source_name} has no duplicate case label: {repeated}")


# --- 6. Saved trace body: v3, with v2 and v1 still readable -----------------
check("public const int Version = 3;" in TRACE_DOC, "the body is version 3")
check("public const int LegacyVersion = 1;" in TRACE_DOC, "version 1 stays readable")
check("public const int BeforeThemeVersion = 2;" in TRACE_DOC, "version 2 stays readable")
check("private const int RecordSize = 148;" in TRACE_DOC,
      "records are 148 bytes: the theme class adds a fourth string index")
check("private const int LegacyRecordSize = 120;" in TRACE_DOC,
      "a v1 record is still 120 bytes")
check("private const int BeforeThemeRecordSize = 144;" in TRACE_DOC,
      "a v2 record is still 144 bytes")
check("if (header.Version != Version &&\n" in TRACE_DOC and
      "(forSave || (header.Version != LegacyVersion && header.Version != BeforeThemeVersion)))"
      in TRACE_DOC, "saving requires v3, loading accepts v1 and v2")
check("header.Version = Version;" in TRACE_DOC,
      "a loaded older header is rewritten as the current version")
check("var recordSize = header!.Version switch" in TRACE_DOC and
      "BeforeThemeVersion => BeforeThemeRecordSize," in TRACE_DOC,
      "the body size follows the header version")
check("entries.Add(ReadRecord(reader, table, recordSize));" in TRACE_DOC,
      "the reader sizes the tail from the version")
check("var hasThemeClass = recordSize == RecordSize;" in TRACE_DOC,
      "only the current body has the class index")
for field in ("w.Write(e.Pre0);", "w.Write(e.Pre1);", "w.Write(e.Arg0);",
              "w.Write(e.PreFlags);"):
    check(field in TRACE_DOC, f"the writer emits {field}")
check("pre0, pre1, arg0, preFlags," in TRACE_DOC, "the reader returns the tail")
check('hasThemeClass ? table[themeClass] : "");' in TRACE_DOC,
      "the reader returns the theme class, or nothing for an older body")
check("indexes[i * 4 + 3] = IndexOf(entries[i].ThemeClass ?? \"\");" in TRACE_DOC,
      "the writer deduplicates the theme class in the same string table")


# --- 7. Plan and documents stay in step -------------------------------------
check("**stages A to C and the theme handle implemented; D is a plan.**" in PLAN,
      "the plan states what shipped")
for token in ("624", "632", "640", "644", "648", "**712**",
              "120 → 144", "144 → 148", "16384 × 712 = 11.7 MB"):
    check(token in PLAN, f"the plan keeps its arithmetic: {token}")
check("**Decision: a hard-coded list, declared once in one table.**" in PLAN,
      "the plan decides for a fixed API list")
check("Two permanent columns (`Before | After`) are rejected" in PLAN,
      "the plan rejects two permanent columns")
check("`Before | After` toggle" in PLAN or "`Before` toggle" in PLAN,
      "the plan keeps a switch instead")
for api in ("GetThemeColor", "GetBoundsRect", "BeginPaint", "GetObjectW",
            "GetTextMetricsW", "GetClipRgn"):
    check(f"`{api}`" in PLAN, f"the pinned list names {api}")
for stage in ("**Stage A", "**Stage B", "**Stage C", "**Stage C2", "**Stage D"):
    check(stage in PLAN, f"the plan stages the work: {stage}")
check("74 detours" in PLAN, "the plan counts the detours it does not describe")
check("not written" in PLAN or "untouched" in PLAN,
      "the plan documents what an unwritten out-parameter means")
check("148-byte" in PROJECT_FORMAT and "version: 3" in PROJECT_FORMAT,
      "ProjectFormat.md documents the v3 body")
check("712-byte copy per entry" in PIPELINE and "712 bytes" in PIPELINE,
      "TraceAnalysisPipeline.md documents the entry size")
check("was 0x" in UI_DOC and "Before" in UI_DOC and "ApiTraceParamsPlan.md" in UI_DOC,
      "StudioUi.md documents the card and links the plan")
check("HRESULT" in UI_DOC, "StudioUi.md says when a value was really written")
for item in ("67.", "68.", "69.", "70.", "71.", "72.", "73.", "74."):
    check(item in ACCEPTANCE, f"StudioAcceptance.md carries trace-parameter item {item}")
check("Colours of the values" in UI_DOC and "ParamPalette.cs" in UI_DOC,
      "StudioUi.md documents the colour scheme and the file that owns it")
check("ApiTraceParamsPlan.md" in README, "the studio README links the plan")

# Documentation is English only: no Cyrillic in the new document.
check(not re.search(r"[\u0400-\u04FF]", PLAN), "the plan carries no Cyrillic")

print(f"studio_trace_params_mock: {checks} checks passed")
