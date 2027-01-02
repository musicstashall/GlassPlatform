# GlassUIStudio panel UI

Behavioral contract for the left window/API panels and the right inspector
cards. The trace capture/analysis pipeline itself is documented in
[TraceAnalysisPipeline.md](TraceAnalysisPipeline.md); this file covers only
what the operator sees and touches.

## Card pattern (unified with GlassSettings)

Every panel section is **one card field** — a single `Border` with
`CardStyle` (`CardBackgroundFillColorDefaultBrush` +
`CardStrokeColorDefaultBrush`, 1 px, `CornerRadius` 8). No bare section
grids, no card-in-card nesting. This mirrors the GlassSettings card
discipline; keep the studio visual language identical to GlassSettings
so the two apps read as one family.

Inside the card, top to bottom:

1. section title (`SectionTitleStyle`);
2. the input field (filter box) spanning the card's inner width;
3. the content (tree/list) filling the remaining height.

Auxiliary plates inside a card (the path row in the **Window** card) are
secondary-fill fields (`CardBackgroundFillColorSecondaryBrush`) **within the same card**,
never a second card. Card padding is uniform (`14,12,14,12`); spacing
between sections comes from card `Margin` against splitters/dividers,
not from nested section paddings. The left column follows this exactly:
the **API Hooks** and **Window** cards each hold a title, filter and tree.

Surface translucency is theme-level, never per-control: the brush
overrides in `App.xaml` (`LayerFillColorDefault`, `CardBackgroundFillColor*`,
`LayerFillColorAlt`, `LayerOnAcrylicFillColorDefault`) are a verbatim port
of `GlassSettings/App.xaml` — lowered alpha in Light, stock WinUI in Dark —
so the window backdrop material shows through every card and layer.

Busy curtains follow the GlassSettings `WindowBusyOverlay` rule: one
registry mode (`WindowBusyOverlayMode`: AcrylicChrome/Dim, picked in
settings) drives the fill of **all** shrouds (trace analysis, shutdown,
dialog scrim) through one application point (`ApplyBusyOverlayFills`),
mirroring `WindowBusyOverlayService.ApplyFill`. Hosted dialogs follow
`GlassSettings/docs/GlassSettings-hosted-dialog.md` chrome (24 px header
inset, 32×32 subtle close button, scrollable body, full-width footer
divider, 88 px footer buttons). Settings UI uses CommunityToolkit
`SettingsCard` exactly like `AppSettingsPanel` in GlassSettings.

## Window panel: eye states are live

Each node of the window tree shows an eye whose **symbol** reflects the
window's actual visibility in the target process, not the moment of capture:

- window shown — open eye (`\uE890`, View);
- window hidden, or effectively hidden under a hidden ancestor — closed eye
  (`\uE7B3`, Hide);
- destroyed HWND — closed eye, and the red `missing` marker in the
  visibility dot column;
- minimized target window — every marker is amber (`E8A33D`) instead of red:
  the nodes exist and belong to the target, they are simply not on screen, so
  "the window is gone" would be a lie. The marker is an overlay on top of the
  computed per-node state (`WindowNode.TargetMinimized`), so restoring the
  window brings the previous marker back without rebuilding the tree. The
  overlay does not cover a node the application hid itself: such a node keeps
  its grey `hidden` marker, because it was hidden before the window was
  minimized and the window state is not what its marker reports.

Rows never dim and never go disabled because of the window state: a snapshot
tree of a project — target closed or minimized — stays fully readable and every
node is selectable, and only the markers (the dot and the eye) say what the
target window is doing. A project is therefore openable without its window at
all: the tree, the stored traces and the element card are all served from the
saved map, and the card names its source in a `Geometry` row (`live`,
`snapshot · window minimized`, `snapshot · window closed`) so that stored sizes
are never presented as the current ones.

The right edge of a node row is one packed group: the trace counter, the
unsaved dot, the chevron that opens the node menu and the eye button follow each
other with 2–3 px between them, so the counter no longer floats away from the
chevron that belongs to it.

The unsaved dot speaks about the open project, not about the capture: it is
raised by a draft trace that is newer than the project baseline or missing from
it, and it goes out on a save into the project file. That save rebases the
working copy in place — the written archive becomes the baseline and the draft
is emptied — so nothing has to be reopened and the tree, the selection and the
shown trace are left as they are; the next capture raises the dot again, because
it is genuinely newer than what the file holds.

While a project is open, one timer per second re-reads the target state and
applies it to the markers. The loop never stops: the state of the window is the
one thing it reports, on every tick, so a target that is closed and started again
is never missed. Existence is part of the state — a destroyed HWND keeps its
handle in the tree model (and `IsIconic` says nothing about a dead window), so
the state of a live tree is `IsWindow` first and only then `IsIconic`: a closed
target becomes *missing*, not *minimized*. The rows of a tree left over from a
closed window are marked `missing` (red) on that transition, `RefreshWindowTreeAvailability`
brings the real markers back when the window returns, and the tree stays fully
usable in between — rows never dim and never go disabled. Such a tree counts as a
snapshot again, which is what lets the same tick return the studio to the live
tree as soon as the target window is on screen again (a second bind entry point is
guarded, so a click on «Find window» and the timer never build the tree at
once): markers turn green or grey again, and the element cards go back to live
geometry.

The tree shows one window of the target process. A process may show several
top-level windows — two Explorer folders, two WinUI frames — and they are planned
as *window groups*: a synthetic identity per group, one-to-one matching against
the stored map, a forest under a target container, a selector for the active
group and a format change. That work is a plan, not implemented behaviour; its
stages and open questions are in
[WindowGroupsPlan.md](WindowGroupsPlan.md).

Visibility is effective, computed like display state: a node is shown only
when its own `WS_VISIBLE` bit is set **and** every ancestor is shown.
`WindowProbe.RefreshWindowTreeAvailability` recomputes every node's state
from `IsWindowVisible` on each tick of the one-second capture-availability
timer, so windows the target shows or hides by itself change eye and marker
within a second — the tree structure stays a snapshot (a destroyed branch is
marked, never rebuilt away), but visibility never goes stale.

The eye button remains the manual toggle: clicking it runs one
`ShowWindow(SW_HIDE/SW_SHOWNOACTIVATE)` on the real window and then records
the pick-through state. Pick-hidden elements keep their dimmed eye
(`EyeOpacity` 0.35) and their subtree stays click-blocked behind a hidden
parent; actual hidden state without pick-hiding dims less (0.6). The two
axes are independent: glyph = actual visibility, dimming = Studio pick state.

## Path row above the window tree

The path breadcrumb over the window tree is a single line fitted to the
panel width. A path that does not fit is shortened **between chevrons**:
middle segments shrink first and collapse into a single `…` segment
(`WindowClass › … › Button`), keeping the `›` separators visible; the root
and leaf segments shrink from their outer ends only when even that does not
fit, so
both the root class and the selected leaf class stay readable. The full text
is retained (`_pathTextFull`) and the cut is recomputed from it whenever the
panel width changes; switching the UI language no longer resets the current
path to the placeholder.

Widths are measured with the `PathText` element itself (same font/style as
rendered), and the available width is tracked from the left column's
`SizeChanged` (column width minus the grid and frame padding), so dragging
the splitter recomposes the path immediately.
Measuring with a separate probe `TextBlock` outside the visual tree returned
garbage widths and collapsed the path to a single letter plus `…`; if a
measurement ever comes back non-finite, the full path is shown instead of
truncating blindly.

## Window groups in the tree

One top-level window of the target is one **node group**. Capture is additive: a
lock adds the window it hit and the other independent root windows of the same
process next to the groups that are already there, instead of replacing the
shown tree, and the groups stay in the project. With a single group the tree
looks exactly as before — that group's root *is* the root; with several, the
groups hang under one container row naming the target, and the container is not
a window (`WindowNode.IsGroupContainer`): it carries no marker of its own, so
`IsWindowVisible(0)` is never consulted for it and the branch does not collapse
as if it were hidden.

A window is recognised by its **model** — root class, title and the shape of the
hierarchy — not by its handle, so reopening the same window updates its own
group and a different folder, document or dialog becomes a new group. A stored
window without a live counterpart is a *closed* group: its rows and its stored
traces stay reachable, the group's markers are red, and the window coming back
revives it in place. The one-second loop watches every group: each keeps its own
markers (`missing`/amber/live) and the notices stay aggregate — one yellow bar
reporting how many of how many target windows are closed, not one bar per
window. The model itself is described in
[WindowGroupsPlan.md](WindowGroupsPlan.md).

## Striped trees

Both trees on the left use the same alternating-row fill as the trace list
(`SubtleFillColorTertiaryBrush` on odd visible rows):

- **Window tree** — parity is assigned while `RootNodes` are built, counting
  only rows visible in the current expansion/filter projection. Manual
  expand/collapse afterwards keeps the assigned stripes (stable model order;
  re-expanding a branch can therefore show two equal neighbours at the seam).
- **API tree** — parity follows the *visible* projection and is recomputed on
  every build and on every group collapse/expand, exactly like the trace rows.

## API tree filter

A filter box under the **API Hooks** heading works like the window tree
filter: a match on an API name shows its module group with the matching
rows; a match on the module name (`user32.dll`) shows the whole group with
all children. Clearing the filter restores the previous group
expand/collapse state, and group checkboxes keep operating on all rows of
the group, visible or filtered out. The checked set is persisted in the registry exclusively as the
`ProbeApisMask` bitmask (see the architecture contract below).

## Probe API selection mask (architecture contract)

The checked set of the **API Hooks** tree is stored **exclusively**
as a bitmask — never as a name list:

- Registry: `HKCU\Software\StanislavKa\GlassPlatform\GlassUIStudio`,
  value `ProbeApisMask` (`REG_QWORD`); bit `i` set ⇔ `ProbeApis[i]` is
  checked (`StudioProbeApis.Load/Save` in `StudioSettings.cs`, applied
  in `BuildApiTree` / `SaveApiTreeSelection`).
- **Absent value = default mask = everything enabled.** This fallback
  is load-bearing and must stay total: no registry value means every
  API checked, including ones added by newer builds. Deleting the
  value resets the selection to all-enabled.
- `ProbeApis` order is the mask's persistence contract. Append new
  APIs at the **end** of the list only — inserting or reordering
  shifts the bits of every following entry in already-saved masks and
  silently flips their checkboxes. Display order is unaffected: the
  tree groups by module and sorts by name.
- One QWord holds 64 bits: entries at indices ≥ 64 are not
  representable, always load as enabled, and are skipped on save.
  Mind the tail length before adding APIs.
- Native mirror: the remote `ProbeApiFilter` sent per trace
  (`CheckedApiFilterIds`) freezes into `ApiEnabled` at probe start;
  native `count == 0` likewise means "all enabled". The filter cannot
  change while the probe is installed (`SetApiFilter` refuses) —
  stop the probe between captures to re-apply a selection.

## Selected-element card

The card under **Selected element** is the parameter table and nothing else:
no meta line, no rectangle line and no style chips underneath it.

- `Style` and `ExStyle` are ordinary table rows (hardcoded English names,
  like every other row caption) whose values are the hex mask plus the
  decoded flag names: `0x96000000 (WS_CHILD | WS_VISIBLE | …)`.
- The table scrolls horizontally (`ElementParamsScroll`, minimum content
  width 420) so long style values and window titles stay on one line instead
  of wrapping or pushing the card wider.

## Copying parameters

Both parameter tables (**Selected element** and **API Parameters**) support text
copying from cells:

- **Selection**: double-click selects a word; dragging with the mouse button
  held selects a range. This is the native `TextBlock` text selection
  (`IsTextSelectionEnabled`), applied to both the name and value columns.
- **Ctrl+C** copies the current text selection (handled on the list's
  `PreviewKeyDown`, deterministically, instead of relying on TextBlock's own
  clipboard behavior).
- **Copy** in the cell context menu copies the selection, or the full cell text
  when nothing is selected.

Copying never touches the trace ring or the target process; it only reads the
already-rendered cell text of the selected element / API call.

## API call card

**API Parameters** rows are built from the selected call's **signature**, not
from a dump of non-zero ring fields: parameter names and the row count follow
the API (e.g. `DrawTextW` shows `hdc`, `lprc`, `format` — the `Part` slot
holds `uFormat` for this API, `fuOptions` for `ExtTextOut`, `rop` for
`BitBlt`, `nIndex` for `GetSysColor`, and so on). Values come from the same
entry fields `FormatTraceLogApi` interprets; parameters the ring does not
record (texts, source DCs) get no row. Zero-valued slots are
skipped, matching the log line — except explicit COLORREF arguments
(`SetBkColor`, `SetTextColor`, `SetDCBrushColor`, `CreateSolidBrush`),
which are always shown, black `0x0` included, and the theme part/state rows of
`DrawThemeBackground(Ex)`, `DrawThemeText(Ex)` and `GetThemeColor`, which are
positional: `0` is an ordinary value there (a property at the class level), so
the row stays and the card of a theme call is never empty. The log line follows
the same rule for those five APIs: `DrawThemeBackground(Ex)` and
`DrawThemeText(Ex)` print the theme handle, the HDC and `part, state` in signature
order (for the text call the quoted text follows the HDC, before the rectangle),
and `GetThemeColor` starts its argument list with the theme handle. The final
`return` row is the return value, not a parameter.

**The theme handle is a row, and it expands into the theme class.** `hTheme`
prints the handle (`0x…`) like any other handle and its expansion carries
`class` — `Button`, `Explorer::TreeView`, `DarkMode::Menu`. An `HTHEME` carries
no class that another process could read, so the probe resolves it while the call
is happening — `Shared::ThemeHelper::GetThemeClass`, the shared helper every theme
interception in GlassCore already calls (uxtheme ordinal `#74`), guarded with SEH
the way the rest of `GlassCore` guards it — and writes it straight into the trace
record: the class survives the live view, the saved `.trace` and a later `Before`
rebuild. A handle the helper rejects leaves the expansion at `class —`: the card
shows the gap rather than deriving a class from the window class or from the part
numbers, which would be a guess. The row always keeps the handle the call actually
received. Blit APIs (`BitBlt`, `PatBlt`,
`StretchBlt`, `AlphaBlend`, `TransparentBlt`, `StretchDIBits`) take scalar
destination coordinates rather than a `RECT`, so the card shows
`x/y/width/height` scalars (no rect expansion) plus the named `rop`
(both producers store it in the `Part` slot).

Where the ring carries both sides, the card shows the value the call left and
the value that was there before it: a row gets a dimmed `was 0x0` suffix only when
the two differ. That is `GetThemeColor` (`iPropId` from the `arg0` slot, `pColor`
with its incoming value), `GetBoundsRect` (`lpRect`) and `BeginPaint` (`rcPaint`).
The values come from the 24-byte tail added to the trace format (v6 ring, v2
file); the slots, the per-API table and the remaining stages are specified in
[ApiTraceParamsPlan.md](ApiTraceParamsPlan.md).

A `Before` toggle in the card header swaps the whole value column to the
arguments as they arrived and flips the suffixes to `now …`. The `Value` caption
stays as it is — the button already says which side is shown, and a longer caption
wrapped the header onto a second line in a narrow card. Rows are rebuilt from the
selected call, so the trace, the object map and the selection are untouched, and
the mode survives picking another row. The toggle only changes rows that have a
captured before-value; every other row shows the same value in both modes.

**Numbers in the table, names on the expansion.** Every parameter row of the card
and every argument in the trace list carries the value the call received: a
number, a handle as `0x…`, a colour as `0xRRGGBB` — the one exception is text,
which is shown as quoted text. Where a value has a known constant meaning, the
name appears one level down, as the row's expansion, next to the kind of constant
it is: `return` expands into `HRESULT E_PROP_ID_UNSUPPORTED` or `BOOL TRUE`, a
`rop` row into `rop SRCCOPY`, `nIndex` into `index COLOR_SCROLLBAR`, `mode` into
`mode TRANSPARENT`, `iStyle` into `style PS_SOLID`, `iPropId` into `hex 0xEDB`,
`fnObject` into `index WHITE_BRUSH` and `type OBJ_BRUSH`. Nothing is written as
`NAME (number)` and nothing is missing: the number is the row itself. An unknown
value expands into nothing — the card never guesses a name.

The named constants are: HRESULTs of uxtheme, DWM and buffered paint (`S_OK`,
`E_PROP_ID_UNSUPPORTED`, `E_INVALIDARG`, `E_HANDLE`, `E_NOTIMPL`, `E_FAIL`,
`E_ACCESSDENIED`, `E_OUTOFMEMORY`, `S_FALSE`), `BOOL` APIs (`FALSE`, `TRUE` — BOOL
promises nothing beyond zero/non-zero, and the number stays in the table), region
ops (`ERROR`, `NULLREGION`, `SIMPLEREGION`, `COMPLEXREGION`, also returned by
`CreateRectRgn`), `GetClipRgn` (region selected / no clip region / `ERROR`),
`GetObjectType` (`OBJ_*`), `GetObjectW` (0 bytes = `ERROR`), `SetBkMode`
(`TRANSPARENT`, `OPAQUE`), `GetLayout` (`LTR`, `RTL`, `GDI_ERROR`), `SetTextAlign`
(composed `TA_*` flags), `GetBoundsRect`/`SetBoundsRect` (composed `DCB_*`),
`SelectObject` (`HGDI_ERROR`), the colour setters (`CLR_INVALID`), `ReleaseDC`,
`GetRandomRgn`, the `rop` of the blits, the `nIndex` of `GetSysColor`/
`GetSysColorBrush`, the `fnObject` of `GetStockObject`, the pen style, the brush
style, the hatch and the font charset. `fErase`/`fIncUpdate` of `BeginPaint` are
`1`/`0` with `BOOL TRUE`/`FALSE` on the expansion.

**Colour values.** A colour parameter (`crColor`, `color`, `pColor`) is a number
in the table and expands into a rectangle filled with that colour. The patch is
never drawn next to a value the call did not produce: the HRESULT decides, because
a failed `GetThemeColor` leaves the caller's buffer untouched, and `0x0` there is
stale bytes, not black. Such a row reads `0x0` + `not written` and expands into
nothing, in the normal column and in the `Before` column alike.

The table's own captions — `Parameter`, `Value`, `Before`, `was`, `now`,
`not written` — stay English like the parameter names they sit next to, so
switching the studio language never translates one half of the table.

**Colours of the values.** One scheme paints both the trace list and the
parameter table, and it lives in `Services/ParamPalette.cs` — the file to edit
when the colours change:

| Role | What is shown | Light | Dark |
| --- | --- | --- | --- |
| `Number` | numbers, handles, `0x…` colours | `#9E000000` | `#C5FFFFFF` |
| `Text` | a text value: the quoted string, the font face, the theme class | `#C2410C` | `#FF9E57` |
| `Constant` | a constant name on the expansion: `S_OK`, `PS_SOLID`, `COLOR_SCROLLBAR` | `#8C1D40` | `#E08AA0` |

A row never picks a colour itself: it declares its role (`CallParamRow.ValueRole`)
and takes the brush from the scheme, so the list and the table cannot drift
apart, and a new role is one entry in the enum plus one pair of colours. The
brushes are created once on the UI thread and only change their colour when the
theme changes, so switching the studio theme repaints the existing rows instead
of rebuilding them — including the rows the trace list built on a worker thread.
The theme comes from the window, not from the application: the studio can
override the system theme, and the values follow the override.

The element table carries bottom padding inside its horizontal scroll area
so the auto-appearing horizontal scrollbar never covers the last row.

## Trace list columns

Column separators in the improvised log header are no longer clamped to the
header viewport width: dragging a separator to (or past) the right edge
keeps widening the column, and the excess goes into the horizontal scroll
range of the list (the header follows via the synced header scroll viewer). During a drag the already-realized rows and headers move visually in
real time (collected once per drag); the view-model widths of all threads
are committed on release. The content minimum width follows the trace
list's available width: while the widest row fits the viewport there is
no horizontal scrolling; a wider row stretches the content to the
maximum row width (the tree's horizontal bar is `Auto`), measured
with the API text's real monospace advance (capped at 110 chars) so
the widest row does not overstate its needed width. The
available width is the tree scroll viewer's viewport measured after
window load and splitter placement. In overlay-bar mode the vertical
bar's width is reserved exactly once — inside the widest row's
required width — so text stops before the bar at maximum scroll
without adding scroll range while rows fit; in reserved-bar mode the
viewport already excludes the bar. Row fills cover the full content
width, so the background always reaches the right edge of the list;
the header follows the content width and viewport resizes without
clipping. Row numbers are the logical pre-order ordinal — a parent is
numbered before its descendants — not raw ring positions: native
detours record post-order (after the original returns, for return
values and session pairing), so ring indices would number a parent
after all its children. Numbers are assigned over the full row list,
so collapsing a branch never renumbers anything.
Every horizontally scrolling surface — trace tree, window tree, element
table, API params card — carries 18 px bottom padding inside its scrollable
content so the horizontal scrollbar never covers the last row.

## Probe lifecycle off the UI path

After the collection window the probe path disables recording, waits for
the ring counters to stay quiet briefly (a detour that passed the
recording check just before the flag cleared may still finish its
record), snapshots the ring and analyzes it — the UI builds the trace
from that point on without waiting for the native shutdown. The
standard lifecycle steps (`GlassCore_ProbeStop` drain and detach
transaction, then `UnloadProbeDll`) run afterwards on a background task
(`CleanupProbeAfterSnapshot`) that keeps owning the capture gate until
it finishes, so a new capture still cannot inject over a half-stopped
probe. If the post-stop cursor check finds the ring changed after the
snapshot, the cleanup publishes a corrected analysis (`TraceCorrected`,
generation-guarded) and the UI rebuilds the same trace from the
corrected snapshot. Early errors and cancellation keep the synchronous
cleanup in `TraceCore`'s finally. The collection window is adaptive:
at least 500 ms, then it ends after 250 ms without new ring records
once recording has started, with the requested duration as a hard cap
for late or continuous painting — a single repaint no longer costs the
full window. Hover mode widens the window (see the stimulus section
below) so a hover fade animation is captured whole. A GlassCore image that was not present in the target
before injection is fresh (probe-only DllMain installs nothing), so the
previous-probe stop round-trip is skipped on that path and the module
base is only polled for freshly injected images. Stage timings (`probe stage=...` in
the log) split inject/attach/snapshot/background-cleanup durations.

## Trace log order (expected sequence)

This is the reference order for reading a capture in LogViewer: a
missing or reordered line localizes the stalled stage. Thread ids
switch between the UI thread (`trace requested/branch`,
`trace log projection/result`), the trace worker (`probe stage=...`,
`probe trace read`) and the target process (`[GlassCore][ApiProbe]...`).

Trace stimulus modes (card combo):
`Default` repaints the target; `Hover` posts synthetic `WM_MOUSEMOVE`
into the element with the points the element's class asks for (see *Hover by
control type* below and [TraceStimulusPlan.md](TraceStimulusPlan.md)); `Select` (for text input fields — on other controls
the caller takes responsibility) first posts a quick click that
collapses any existing selection, then a fast synthetic down/drag/up a
few pixels wide inside the field to place the caret and select about
one character; `Scroll` saves the scroll position, posts
`WM_MOUSEWHEEL` (plus `SB_LINEDOWN` to the scroll owner) and restores
the saved position after the snapshot (`SB_THUMBPOSITION`), then
posts a virtual move-out/`WM_MOUSELEAVE` and repaints the frame
(`RDW_FRAME`) so the scrollbar is themed again in its normal
state instead of staying unthemed until the next physical hover. Hover
restoration moves virtually out and posts `WM_MOUSELEAVE`, verifying
`BST_HOT` cleared via `BM_GETSTATE`. Restorations run with recording
already disabled, so their repaints never enter the trace. The trace
button is blocked while auto-trace on target lock is enabled (traces
then run by themselves); the unload toggle is blocked while the
platform is running, when the probe path is not used. The "Activate
window before tracing" toggle (with a dwell parameter in ms, default
1000) activates the investigated top-level window when the HUD cursor
stays over it for the dwell time during aiming, and again before
every collection (auto or by button); the studio window itself is
foregrounded before probe-trace analysis begins. While aiming,
mouse moves reach the target normally (swallowing `WM_MOUSEMOVE` in
the hook froze the target cursor); instead, at lock the element under
the cursor is returned to its default state (move-out + `WM_MOUSELEAVE`,
`BST_HOT` verified), so trace preparation starts clean. Physical
cursor handling at lock happens only with auto-trace on: the lock then
releases capture and moves the physical cursor out of the element to
the nearest point outside it (not a fixed top-left corner). With
auto-trace off the cursor is left alone at capture — the trace runs
later from the button. Synthetic
move-out does not clear `BST_HOT` while the physical cursor still
stands over the element (the control re-hovers on the next real
move), which left a fade-out running into the next capture — and,
for Scroll, left the stationary cursor over the moved scrollbar
thumb, so it stayed unthemed until the next hover. From trace
activation (detours installed) through the collection window,
physical mouse movement is blocked in the studio low-level hook
for every mode (the synthetic stimulus is posted and bypasses the
hook), so the user cannot re-enter hover/scroll states
mid-capture; the block lifts right after the collection window
(recording already disabled), before snapshot analysis and UI
build. Blocking is scoped to the trace — while aiming moves
still pass through (swallowing them there froze the target cursor). If
`HKCU\Control Panel\Desktop\LowLevelHooksTimeout` is 1, Windows cannot
invoke the low-level hook within 1 ms and drops it: the probe card is
then replaced by an explanation with an Allow button that sets the
value to 1000.

Hover by control type. A hover stimulus is only useful if it enters the part
that actually goes hot, and that part is the whole control only for a button:

| Target | Points, in the order they are tried |
| --- | --- |
| `Button`, `Edit`, `ComboBox`, `Static`, RichEdit | centre, then one nudge inside the same control (this is the original stimulus) |
| `SysTreeView32` | three text rows (first visible row, then the next two), the expand glyph, the centre |
| `SysListView32` (report) | first row below the header, second row, centre — the header is never a point of the list |
| `SysListView32` (icon/small icon/list) | first grid slot, the slot below it, centre |
| `SysHeader32` | item centres (widest first, at least 4 px off a divider), a caption-height point, centre |
| `ToolbarWindow32`, `SysTabControl32`, `ScrollBar` | control points inside the strip or thumb |
| `DirectUIHWND`, `Microsoft.UI.Content.*`, `Windows.UI.Composition.*` | none: the element is painted by composition, not GDI |
| anything else | centre, two offsets, a row grid — then the sweep |

The classifier reads the window class and the style bits that decide whether a
hot item paints at all (`TVS_TRACKSELECT`, `LVS_EX_TRACKSELECT`, `HDS_HOTTRACK`,
`TBSTYLE_FLAT`); a missing style is named in the log (`note=no-track-select`)
before the first attempt, because then no point in the control will produce a
paint. Sizes come from pointer-free queries (`LVM_GETITEMSPACING`,
`LVM_GETHEADER` for the header height, `TVM_GETITEMHEIGHT`, `TVM_GETINDENT`,
`HDM_GETITEMCOUNT`, `TB_GETITEMCOUNT`, `TCM_GETITEMCOUNT`) plus the scrollbar
width; an accessibility hit-test (`accHitTest`/`accLocation`, 400 ms budget)
replaces the first guess with the item's real rectangle when the target answers.
An unknown class or a target without an accessible tree keeps the guesses, and
the ladder covers the misses.

The stimulus then leaves the element (move-out + `WM_MOUSELEAVE`) **before** the
settle and the ring reset, so the resulting fade-out is settled away instead of
opening the trace with an opener whose closer came earlier. After the reset each
candidate is posted once and given 350 ms; the first candidate that grows the ring
wins, and the ladder stops. Only if all five candidates fail does the sweep run —
a vertical pass in two columns with a sixth-of-the-height step, marked `sweep=1` in
the log because the trace then holds more than one hover transition. A button or
an edit field is never swept: its whole surface is one hot region, so a centre
that painted nothing means the control does not paint on hover at all, and the
capture does not spend 1.8 s proving it. A trace with no records at all says so
(`note=no-records`) instead of looking like a bug.

Hover animations and the collection window. Themed controls since
Windows Vista transition between states (normal/hot/pressed/focus)
with a fade driven by the uxtheme buffered-paint animation API:
`BeginBufferedAnimation` keeps the from/to compatible DCs alive for the
whole transition and deletes them in the final frame, so a CompatDC
session spans the animation (its intermediate frames arrive as
timer-generated paints). Stopping the recording mid-animation therefore
leaves openers (`CreateCompatibleDC`) without their `DeleteDC` closers,
and enabling it mid-animation (for example the exit fade right after
LockAt's hover restore, or a physical hover just before the trace)
leaves closers without openers — the two DCs of one buffered animation
show up as exactly that pair of broken sessions. Hover mode therefore
settles before the stimulus (wait for ring quiet, then reset the ring)
and collects animation-aware afterwards: at least `HoverMinimumMs`
(1200 ms) from the stimulus and ending only after `HoverQuietMs`
(450 ms) without new records, with the requested duration as the hard
cap for continuously animating elements. The elements with a hot-state
fade are the themed classes whose parts define HOT/HOVER states:
BUTTON (push button, check box, radio, command link — including the
continuously animating `CMDLS_DEFAULTED_ANIMATING` glyph), COMBOBOX
(border and drop-down button), EDIT (background/border/text), TOOLBAR
hot buttons (hot-tracking), TAB (hot tab), HEADER (hot item),
SCROLLBAR (thumb/track/arrows `SCRBS_HOVER`), DATEPICKER and CLOCK hot
parts, and any owner-drawn control using `BeginBufferedAnimation`
itself. LISTBOX/LISTVIEW hot items change state without a fade as far
as observed, but the hover timing is class-agnostic — it applies to
every hover trace, so an unknown custom animation is covered too; the
list only explains why the waits exist. One CompatDC session can
still look open-ended in both Hover and Default traces: uxtheme
buffered paint returns its DC to a per-thread cache in
`EndBufferedPaint` instead of deleting it (the DC is deleted only on
cache eviction), so the last buffered-paint CompatDC of a paint has
no `DeleteDC` inside any bounded capture window. Such UxTheme-opened
CompatDC sessions are marked cache-held (`Trace_LogCachedDc`) rather
than anomalous — drawing into the DC did end with the paint session;
only the handle outlives it in the cache. Plain `GetDC` almost
never appears in captured traces: client painting uses
`BeginPaint`, while scroll/non-client drawing acquires DCs
with `GetDCEx` (the `DCX_*` flags); `GetDC(NULL)` is not
recorded because it has no HWND to attribute. The session
producer (`PaintTrace`) therefore detours `GetDCEx`
alongside `GetDC` — without it, every `ReleaseDC` of a
`GetDCEx` DC (typical for scrollbar/non-client painting
during Scroll traces) showed up as a closer without an
opener. Successive buffered-paint `CompatDC` sessions are
siblings under the window-DC session, never nested into the
previous (still cached) `CompatDC`: chaining them made tree
depth grow per animation frame and row-guide construction
quadratic, hanging the UI after large Scroll traces. Session
parent/exact-HDC selection is a linear maximum scan (no
per-entry sorting of active sessions), which matters on full
rings that start mid-session after overflow.

Probe path, foreground (all before `trace result`):

1. `trace requested pid=...`, then `trace branch=probe pid=...` (UI).
2. `probe stage=inject ... elapsedMs=` — injection done, module base known.
3. `probe stage=prevstop ...` — only when GlassCore.dll was already
   present before injection (reused image); absent on a fresh image.
4. `probe stage=filter ... elapsedMs=` — API filter written to the target.
5. Native `InstallAll updateThreadsMs=... attachesMs=... commitMs=...`,
   then `installed (probe detours + sessions)` (target process).
6. `probe stage=attach ... elapsedMs=`.
7. `probe stage=stimulus-hover-settle ...` (Hover only, before the
   stimulus), then `probe stage=stimulus-hover class=... type=... strategy=...
   attempts=... point=(x,y) recs=... sweep=0 hit=...` (the type and strategy
   name the plan that ran, `recs` is how many records the winning point made,
   `sweep=1` means the ladder failed and the sweep had to run, and `note=...`
   names a missing track-select/hot-track style, `no-records` or
   `no-gdi-paint`),
   `probe stage=stimulus-select hit=...` or
   `probe stage=stimulus-scroll saved=...` — Hover/Select/Scroll modes only;
   Default mode repaints instead and logs nothing here.
8. `probe stage=snapshot ... entries=N` after the adaptive window.
9. `probe trace read pid=... raw=N dbg=[...]`.
10. `trace log projection: raw=N ...`, then `trace result: events=...`
    (UI) — the trace is visible at this point.

Background (may appear after `trace result`; the next capture waits
for the gate these steps hold):

- `probe stage=snapshot-corrected ...` — rare: a late detour write
  landed after the snapshot; the UI silently rebuilds the same trace
  from the corrected snapshot.
- Native `UninstallAll updateThreadsMs=... detachesMs=... commitMs=...`.
- `probe unloaded pid=... (GlassCore.dll freed)` — only with
  unload-after-trace enabled and a successful unload.
- `probe stage=cleanup-done ... cleanupMs=...` — last; the capture
  gate is released right after this line.

Snapshot JSON diagnostics were removed. `TraceSnapshotDiagnostics`
used to serialize the captured ring (indented JSON payload
{CapturedUtc, CaptureTick64, TargetPid, Snapshot}) to
%LocalAppData%\GlassPlatform\Logs\TraceSnapshots\GlassUIStudio-trace-studio<PID>-target<PID>-<timestamp>-<seq>.json,
called from `CaptureTraceSnapshot` after the stability check. It first
ran synchronously on the capture path, then as a fire-and-forget
background write, and was finally cancelled entirely: the stage lines
above carry the same diagnostic value without file IO on the trace
path. If ring-level forensics are needed again, restore that pattern
— asynchronous write only, never blocking the capture — not the
original synchronous form. User-invoked export is separate: the trace
list context menu item "Export to file" opens a save dialog and writes
the analyzed trace of the active thread tab as JSON through
`TraceJsonExporter` (a `GlassPlatform.Trace` v1 header, the analyzed
`Entries` filtered to the exported thread(s) with `RawIndex`
renumbered, and `Threads[].Rows` projection rows referencing them). It
never runs automatically on the capture path.

Deviation hints: no `stage=inject` — stuck in injection or module-base
search; `stage=attach` far above the previous capture — use the native
`InstallAll` split to find the slow sub-step; `probe unloaded` before
`trace result` — the lifecycle leaked back onto the UI path
(regression); no `cleanup-done` — the next trace will wait on the gate
(remote stop/unload calls have their own timeouts, see ProbeTraceClient).

Session path (platform present) has no `probe stage=` lines:
`trace branch=session`, `session trace: client ready`,
`session trace: start returned`, `session trace: before stop`,
`session trace: stopped, analyzing snapshot`,
`session trace: after read`, then projection/result as above.

## Text in trace entries

Text-drawing APIs (`DrawText*`, `ExtTextOut*`, `TextOut*`, `TabbedTextOut*`,
`DrawThemeText*`, `DrawTextWithGlow`) record their text in the ring entry
(format v4: v3 `text[256]`/`textLength` plus tail `rectPointer`/
`objectHandle` fields holding the caller's RECT*/brush arguments): the first 255 UTF-16 characters
plus the original length, so the studio can mark truncation. ANSI variants
are converted from the target process code page. Capture happens before the
original call (only while recording), because `DrawTextEx` with
`DT_MODIFYSTRING` rewrites the buffer.

The list line shows the text quoted among the parameters (control
characters escaped; line-break characters such as VT/FF/NEL/LS/PS —
which appear as glyph-index values in `ExtTextOut` text — are replaced
with spaces so a row never breaks mid-text), ellipsized at the right
column edge when it does not
fit — long texts do not stretch the column. The quoted text itself is
rendered in orange, following API Monitor's presentation (see *Colours of the
values* below; the table uses the same colour for the same kind of value). The
**API Parameters** card always shows the full captured text in its `text` row
(with a `…` suffix when the 255-character capture truncated it), and the card
itself scrolls horizontally.

The trace list shows call variables — RECT pointers and brush handles
rather than dereferenced contents (scalar-coordinate APIs keep inline
numbers); dereferenced values live in the card expansion. COLORREF arguments
print in hex (`0xE9070F`). Named indices
print as numbers in both the list and the table (`8`, `4`, `1`), and the
name (`COLOR_WINDOWTEXT`, `NULL_PEN`, `OPAQUE`) appears on the row's
expansion; no value is ever rendered as `NAME (number)`. Color parameters
(`crColor`, `color`, `pColor`) are a hex number in the table and expand into
a small filled rectangle of that colour — including black `0x0` for an
explicit COLORREF argument, but only when the call actually wrote the
value. Rect parameters expand in the card (collapsed parent
shows the RECT pointer, or the numeric tuple for scalar coordinates;
expanded shows `left/top/right/bottom/width/height`). Object parameters expand through
the thread's handle map: the object's full handle (or the truncated
tag in older records) is
looked up among creation calls recorded earlier in the same thread
(`CreateSolidBrush`, `GetSysColorBrush`, `GetStockObject`,
`CreateCompatibleBitmap`, `CreateRectRgn`, `CreateCompatibleDC`,
`CreatePen`, `CreateFontW`), and
the expansion shows a flat property breakdown of the object
(brush/pen style and color with swatch, font height/weight/face,
bitmap size) derived from that creation entry — no provenance chain.
The `CreateSolidBrush` call's own `crColor` row is a leaf (hex value
with swatch, no expansion); the brush breakdown lives at the consuming
calls (`FillRect` `hbr`, `SelectObject` `hObject`). For brushes, pens and fonts `SelectObject` prefers a probe-side
snapshot of the object contents taken at selection time — it also
covers objects created before the trace or by unprobed factories: the
breakdown shows the brush type (`BS_*` style) with hatch pattern and
color with swatch for solid/hatched brushes, the pattern type and
bitmap handle without a swatch for pattern brushes (`BS_PATTERN`,
`BS_DIBPATTERN*`, `BS_PATTERN8X8`), the palette index for indexed
brushes, pen style/width/hatch and color with swatch, and font
height/weight/charSet/face name. Other object kinds use the
creation-entry breakdown. `BeginPaint` expands its `PAINTSTRUCT` (`hdc`,
`fErase`, `rcPaint` pointer with rect values, `fIncUpdate`). Creation arguments that fit the ring slots are shown in the expansion
(pen style/width/color, font height/weight/face name, brush color);
object contents beyond the creation arguments are not recorded — showing
them needs probe-side object snapshots (reading the object via `GetObject`
at creation time) streamed as auxiliary records — a format extension to
agree before implementing.

Card rows expand with the same animation as the trace tree
(counter-translated following rows, 180 ms ease-out fade/slide), and the
expander chevron sits in the parameter (value) column, not at the
table's left edge. Expand/collapse anchors the list scroll on the toggled row itself
(as in the trace tree): the numeric offset is preserved across the
projection rebuild, rows above stay put and following rows finish their
counter-translation exactly at their new layout positions — no
whole-table shift on expand and no jump when a collapse completes.
Container transitions are disabled (empty `TransitionCollection`, as in
the tree) and expand offsets are preset before the projection is
applied, so rebuilt containers never replay an entrance animation. The chevron button matches the trace tree's
(24 × 28, 18pt glyph); value texts always start after a fixed
`ValueIndent` slot (24) so rows with and without a chevron align, plus a
per-level left indent in the value column (16 per depth) mirroring the
parameter column's `NameMargin`, so child rows step right in both columns. The
card's horizontal scrollbar mirrors the trace tree: a `Visible` bar
on the outer scroll viewer whose scrollable extent is the real content
width (no artificial `MinWidth`), so the bar appears only when the
content is wider than the card; the card also scrolls horizontally
with the mouse wheel.

## Searching the trace list

`Ctrl+F` while the trace list has focus opens a find bar floating over
the top of the trace list (also closable with `Esc`), styled like the Windows 11
Notepad find bar: acrylic background, drop shadow, next/previous/options/
close buttons. The options button (sliders icon) opens a menu with **Match
case** and **Wrap around** (on by default) toggles. Typing is debounced with a
1000 ms
`DispatcherQueueTimer` (the same pattern as the GlassSettings search):
when the pause elapses, matches over the active thread's rows (resolved
by the tab `SelectedIndex`) are computed in the background, the
`current / total` counter updates, and
the view jumps to the first match. `Enter` / `Shift+Enter` and the
arrow buttons walk the matches (stopping at the ends when wrap-around
is off); ancestors of a match are expanded automatically, and the list
scrolls only when the match is off-screen — then the row is centered
when the scroll range allows; a visible match only moves the selection.
Far matches are first scrolled to by their model offset (visible-row
index × row height, since virtualization may not have realized their
containers yet), then centered precisely by the realized container.
The **Press Ctrl+F to search** hint sits at the right end of the lower
**Trace snapshot** card title row, opposite its heading (the upper card is the
**Patch constructor** placeholder, a different panel).
The list is not filtered. Matching covers all fields of the row: API name,
caller module, text, and every parameter value shown in the card. A numeric
query (decimal or `0x` hex) additionally matches the numeric entry fields —
HWND, HDC, the call's return value, color, part/state and rect coordinates.
Because session members carry the session HDC in their `Hdc` field and
openers (`BeginPaint`, `GetDC`, `GetDCEx`, `CreateCompatibleDC`, …) return
that HDC, searching an HDC also returns the opener entries themselves.

## Copying from the trace list

Right-clicking a row cell opens a menu: **Copy cell** copies the value of the
column under the cursor (number / time / module / API line), and **Copy row**
copies all columns tab-separated. The clicked row becomes selected.

## Manual (Custom) trace mode and trace view

The trace path combo has a fifth item, **Custom**. It has no stimulus. The trace
button is the only control and its meaning follows the probe state:

1. **Activate probe** (`ProbeTraceClient.ActivateAsync`, enabled once a target
   is selected) injects `GlassCore.dll`, applies the API filter, runs
   `GlassCore_ProbeOnlyInit`, and then starts recording at once
   (`StartCaptureAsync`). The shared ring is reset and `traceEnabled` is set. A
   `TraceRingReader` polls the ring tail (`[consumed, traceCount)`) and passes
   batches to the UI, which appends rows to the flat list without rebuilding it.
   The target thread is never blocked.
2. **Deactivate probe** (`DeactivateAsync`) is the only stop. It clears
   `traceEnabled`, drains the ring tail, waits until the queued UI batches have
   been applied, and removes the detours. It unloads the DLL by the usual toggle.
   The collected trace stays visible.

Automatic events also end recording through deactivation, with the reason shown in
the card status line:

- the collected trace reaches 300 000 records (`CustomTraceMaxRecords`);
- a reader gap (ring overwritten before it was read; the native ring is 16384
  entries and only buffers between target and reader);
- the target process exits (checked by a 1 s timer);
- the mode is left (Custom to another mode), or the studio closes.

Auto trace in Custom mode:

- **Авто-трассировка** is forced off and disabled while Custom is selected. The
  user's choice is kept separately (`_autoProbeChoice`, saved to the registry)
  and restored when Custom is left.

View switch (`Плоский` / `Дерево`, paired toggles at the top right of the trace card):

- While recording, only the flat list is shown. Its rows are appended live.
- The tree is never built during recording. After recording it is built on demand
  when **Дерево** is chosen. The build runs under the trace shroud with a spinner.
  The tree is kept until the trace changes, so switching back is instant.
- Switching to **Плоский** after an automatic trace builds the flat rows from the
  collected trace, also under the shroud. Automatic traces still open as a tree.
- A finished rebuild shows itself. The flat rows, like the tree, recompute the
  view state when they are built — which area is visible, whether the empty-state
  hint belongs there and whether the call card has something to show — and the
  flat tab strip drops a tab whose thread is gone. A stored trace loaded while
  the flat view is active is therefore on screen the moment it is built; it never
  waits for a view switch (list -> tree) to become visible, which used to mask a
  trace that had loaded but was not shown.
- Selecting a flat row drives the same call card as the tree.
- Both toggles are disabled while recording or while another operation is running.
- Ctrl+F search works on the tree only.

## Stored traces and the trace-path combo

A saved trace belongs to a (window node, trace path) pair. The window node and
the trace-path combo are two equivalent ways to choose that pair, and the view
follows whichever the user changes last.

- **Clicking a node** loads the stored trace for the mode in the combo when the
  node has one for that mode. When it has traces but not for the current mode,
  the combo moves to a mode the node does have: the current mode wins when it
  is available, otherwise the newest trace by its header capture time. A node
  without stored traces keeps the user's mode and shows an empty list. Nodes of
  a snapshot tree (target gone or minimized) follow the same rule through the
  offline element built from the saved map entry.
- **Finding the window later** («Find window» in the notice or in the tree root
  menu, «Restore» for a minimized target) binds the live tree through the same
  path as the open: the project overlay is put back behind the ids when the shown
  view is not the project's own, and the trace lists are rebuilt for the newly
  bound tree exactly as on open. Node clicks therefore load the project's stored
  traces in both cases — a project opened while its window was missing behaves
  like one opened with the window already found, and the log names the overlay
  state of every live bind.
- **The node menu** (chevron on the tree row) is as wide as its content: the
  rows are short, so a fixed minimum width only left an empty band on the right.
  The row's action buttons sit at the right edge of the menu, not at the edge of
  a stretched row.
- **Trace tabs carry the thread's letter, not its id**: `A`, `B`, `C`… (the
  ordinal of the thread in the session — both the tree and the flat view take it
  from the same place, so one thread reads the same in both) and, in a small
  caption on the letter's own line, how many lines the thread's trace holds
  («12 456 lines»). The caption is pressed against the right edge of the content
  area — immediately to the left of the close button, whose place the header
  reserves with its right padding — so it reads as the end of the tab strip and
  never wraps onto a second line under the letter. The thread id is not needed
  for building patches, so it moved to the tab tooltip. With more than one
  thread every tab tongue is tinted with its own colour from a fixed palette,
  shifted per session so the assignment looks random: the alpha is a light 12%
  (`0x1F`), which stays readable in both themes, and a single thread carries no
  tint at all — there is nothing to tell apart.
- **The tint fills the whole tab tongue**, and that needs the item's own
  template: the stock `TabViewItem` paints only its inner area, which is padded
  by `TabViewItemHeaderPadding` (8,3,4,3) and reshaped by the selected-state
  margins, so a colour applied to the header floats as a rectangle in the middle
  of the tab and never reaches the edges. `TraceTabItemStyle` therefore replaces
  the template with three full-bleed layers — the theme tongue background, a
  hover/press wash, and the stretched header that draws the tint — with the close
  button drawn on top at the right edge. The parts `TabViewItem` looks up by name
  (`ContentPresenter`, `CloseButton`) and the states it drives
  (`CloseButtonVisible`/`CloseButtonCollapsed`, `Selected`, `PointerOver`,
  `Pressed`, `Disabled`) are kept, so closing, keyboard focus and selection still
  work; a non-closable tab hides its X, and the selected tab drops its bottom
  line so it merges with the content below. While rows stream in, the caption is refreshed
  at most every 150 ms (one binding update per row would compete with the list
  itself) and is set exactly once the recording is read out. The tints themselves
  are **not** part of the shared tab-style helper: the tree projection is built on
  a thread-pool thread, and a `SolidColorBrush` created there fails with
  `RPC_E_WRONG_THREAD` — which used to break the helper's static constructor for
  the whole process, so a project opened with the tree view showed no traces at
  all and switching the view could not repair it. The helper now holds only
  numbers and strings (letters, the palette, the caption text), and the window
  creates and caches the brushes on its own thread (`TabTintBrush`); a tab without
  a tint simply carries no brush instead of a transparent one.
- **Picking a trace row** in the node menu (chevron on the tree row) moves the
  combo to that row's mode and then loads it. The menu path and the node path
  share one guarded setter, so a programmatic combo change never loads the view
  twice; one load per user action, with the usual generation guard. The row of
  that node becomes the selected row on the way — the menu is a second way of
  choosing the element, so it goes through the same selection step as a click on
  the row: the selected frame, the scroll into view, the element card, the path
  and (for a live target) the window highlight all belong to the node whose
  trace was just picked, not to whatever was selected before.
- **Changing the combo by hand** shows the stored trace of that (node, mode) for
  the selected node, including the empty list when the node has no trace for
  that mode. Switching mode therefore never leaves a trace of the previous mode
  on screen.
- Nothing is reloaded while a capture or a custom recording is running; the
  loader skips those states and the collected trace stays visible.
- **Opening a project closes the trace lists**: the rows, the thread tabs and the
  flat view belong to the project that is now shown, so everything from the
  previous session — or from an unrelated experiment — is dropped first, and a
  stored trace that was still loading is discarded rather than applied. The view
  then follows the node that carries the default selection, the first node of the
  shown tree (or the target root when the project bound a live tree): its stored
  trace is shown for the mode it was captured with, and when it has none the
  lists stay empty instead of showing somebody else's trace. Empty means the
  empty-state hint and nothing else: no tab — not one thread tab, not one empty
  placeholder tab — is left over from the previous session, and the tree view and
  the flat view share that one hint, so switching between them cannot expose a
  stale thread either.

## Workspace leftovers of dead instances

Each studio process works in `%TEMP%\GlassPlatform\GlassUIStudio\<pid>` (or
`<pid>_<tick>` when the plain name is busy) and deletes its own root on close. What
an abrupt end leaves behind is swept at startup, and the sweep now reports itself
in the studio log instead of working silently:

- a root is an orphan when its process is gone, or when the OS reused the pid — the
  process start time no longer matches the value in `session.lock`;
- a live process keeps its root even when the lock cannot be read yet, so two
  studios starting at the same moment cannot delete each other's drafts;
- a directory that does not follow the `<pid>` naming is left alone and reported,
  and a root that cannot be deleted (a file still held) is counted as failed
  without stopping the sweep;
- one summary line (`removed`, `kept`, `failed`, `scanned`) plus a line per
  decision, so a missing draft can be traced to a concrete run.

## Theme switch in the header

The title bar carries the theme as a pair of `ToggleButton`s, not a combo box: a
sun (glyph E706, light) and a moon (glyph E708, dark) inside a border whose corner
radius is half its height, with the buttons inset by that border's padding, so the
outline is a semicircle at both ends. The pair behaves as one control - pressing a
side only ever lights that side, and pressing the side that is already lit is not
a way to turn the theme off.

The pill is 84 x 32 with two equal halves of 41 px, the same height as the
settings button next to it, so the whole half is a generous click target: the
template root is a transparent grid that fills the button, and the glyph is
centred by the content presenter instead of sitting wherever its own box lands.

The halves do not paint a background of their own. A single rounded thumb
(`ThemeHeaderThumb`, radius = border radius minus the padding, the accent fill)
sits behind them and moves to the active column, so the active side is one clean
rounded fill and the idle side blends into the pill - two rounded backgrounds side
by side would leave a seam on the inner edge. The glyph of the active side is
drawn in the on-accent colour and the idle one in the secondary text colour; the
glyphs are string content of the button (not a nested `TextBlock`) so the template
can colour them, and the icon font is `Segoe Fluent Icons, Segoe MDL2 Assets`.

Hover and press are a separate layer inside the button, above the fill, so the
feedback is visible on the active side too: subtle secondary on hover, subtle
tertiary while pressed, both rounded to the segment radius and both disabled for
the segment that is not the current one.

The pair shows the **effective** theme, not the stored mode, because there are only
two buttons: mode 0 ("System") is resolved to the current system side through
`StudioTheme.SystemMode()` (the `Personalize\AppsUseLightTheme` value, the same
source GlassSettings reads), and modes 1 and 2 to themselves. The third mode stays
reachable in two ways: the settings panel keeps its three-value combo, and a pick
that equals the system theme is stored as "System" rather than as an explicit
light/dark. So with a light system theme, pressing the sun stores System, pressing
the moon stores dark; with a dark system theme the roles swap. The flags are
restored before the panel saves, since a `ToggleButton` clears its own flag on the
click that reports it.

The header never writes the registry: the click calls
`StudioSettingsPanel.SyncThemeSelection`, which saves the mode and raises the one
`ThemeChanged` event, and the pair is re-synced from that event, from a language
change (the tooltips and automation names come from resources) and from a system
theme change while the mode is System.

## Settings dialog

The dialog is a hosted surface over the main window. Its width keeps the
GlassSettings range (580 to 660, the widest value wins) and its height is its own:
the body sizes to the tallest page, so the dialog takes that full height and is
centred vertically in the window instead of stretching with it. The only limit is
the room in the window minus the edge margin, applied when the window resizes
(with a small floor); while the window is tall enough - around 756 px of window
height for the current pages - the limit never bites and the dialog keeps its
height, and below that it stops at the limit and the body scrolls, so a card is
never clipped.

Tabs are the studio's own tab strip, not a `Pivot`: a `TabView` in the header row
with non-closable items (the same control the trace log uses for its thread
tabs), and the three pages live in one host below the strip. Inactive pages are
not collapsed: they stay in the layout and are made transparent and inert
(`Opacity` 0, disabled, not hit-testable, out of the accessibility tree). That is
what keeps the host as tall as the tallest page in every tab - switching to a
nearly empty page (hotkeys, trace) cannot shrink the dialog - without a measure
pass and without a typed height. Each page is wrapped in a `ContentControl`
rather than being a panel itself: `IsEnabled` is declared on `Control` only, so a
`Grid` or `StackPanel` page could not be disabled and would keep taking keyboard
focus while invisible.

The pages are General (theme, backdrop, busy overlay, project-file association,
language), Hotkeys (probe combination and its status) and Trace (how many entries
the view keeps). The project-files card states only what the switch does - "Open
`.glassproj` project files" - and the switch itself is a plain on/off pair of
labels, not a pair of descriptions; the outcome of a change still appears as one
line under the card.

## Icons

The studio and its project files share one icon family, built on the artwork of
`GlassSettings/Assets/app.ico`: two glass plates, each with its own pair of large
and small corners, a translucent teal plate behind a lavender one and light rims.
The base was measured from that icon, so the shapes, offsets, fills
(`#377E9C` at 0.73, `#745797` at 0.70) and rims match the rest of the product.

- `Assets/app.svg` — the application: the base plus **scope**, a probe crosshair
  with a ring and a dot. The crosshair reaches the icon edges, so it survives 16 px.
- `Assets/glassproj.svg` — project files: the same base plus **aperture**, a four
  arc iris with a pale outer ring; the arcs are thick and have wide gaps so the
  mark still reads in the Explorer small view.
- `tools/build-icons.mjs` renders both sources into `Assets/app.ico` and
  `Assets/glassproj.ico` with the sizes 16, 20, 24, 32, 40, 48, 64, 96, 128 and 256.
  Frames up to 96 px are 32-bit DIB with an AND mask (classic consumers and
  `LoadImage`), 128 and 256 are PNG frames. The generated icons are committed; the
  tool needs `@resvg/resvg-js` (`npm install --no-save @resvg/resvg-js`) and is
  only run when a source changes.
- The application icon is embedded in the executable (`ApplicationIcon`) and set
  on the window explicitly for the unpackaged build; `.glassproj` uses its own
  icon as the `DefaultIcon` of the association.

## Project files association

`.glassproj` files can be associated with the studio per Windows user, without the
installer and without elevation: the switch lives in the settings dialog under
**Project files** and writes only `HKCU\Software\Classes`.

- ProgID `GlassPlatform.StudioProject` carries the localized friendly name, the
  icon and `shell\open\command` = `"<studio exe>" "%1"`; the `.glassproj` key's
  default value points at that ProgID;
- the icon is `Assets\glassproj.ico` when the build has it, otherwise the studio
  executable's own icon, so the association is useful before the project icon
  exists;
- after writing or removing the keys the studio calls `SHChangeNotify(
  SHCNE_ASSOCCHANGED)` so Explorer re-reads the association without a restart;
- switching it off removes the ProgID only when its command really leads to this
  copy of the studio, and clears the `.glassproj` value only when it points at
  that ProgID — a foreign association, or the same studio installed elsewhere, is
  never touched;
- the switch reads the real registry state every time the dialog opens, so a moved
  executable shows as "not associated" instead of lying, and a failed write reverts
  the switch with the reason underneath the card.

Double-clicking a project therefore lands on the ordinary command-line path: a
running studio takes the project over (`StudioInstanceRouter`), and a cold start
opens it in this instance.

## Ribbon: open and save split sections

Both project buttons in the ribbon are split sections; the left half does the plain
action, the right half (the chevron) opens a menu. The visible labels are the
localized strings `Command_Open` and `Command_Save`.

The chevron half is deliberately not a full-size `AppBarButton`: it is a 22 by 32
subtle button (inside an `AppBarElementContainer`) with a 9 px chevron. At the
ribbon's icon size the chevron and the checkmark of **Apply** (`Accept`) were
indistinguishable, so the split half is now narrower and its mark visibly smaller
than any real command glyph. The halves carry only that mark, so they also set an
automation name from the same localized string as their tooltip.

The two halves of a pair stand on one axis. `AppBarElementContainer` aligns its
content to the top by default (`VerticalContentAlignment="Top"`), which put the
chevron eight pixels above the icon of the button it belongs to; both pair
containers therefore centre their content explicitly.

Divider weights are graded in two levels, so the ribbon reads as pairs:

- inside a pair — a 1 px hairline of half the button height (16), between the
  labelled half and its chevron;
- between the pairs — a 1 px hairline exactly the button height (32).

Both use `DividerStrokeColorDefaultBrush`. The groups themselves (file commands |
platform commands, that is Save and Apply) are separated by air only: a hairline
over the whole bar height outweighed the pair dividers, so it was removed. The
stock `AppBarSeparator` cannot carry the graded heights, so it is not used here.

- **Open** (`Command_Open`) — the left half opens the file dialog. The right half
  lists the ten most recent projects, newest first, with the full path as the
  tooltip; names that repeat in different folders are disambiguated by their
  folder. The list lives in the studio registry key (`RecentProjects`,
  `REG_MULTI_SZ`) and is updated whenever a project is opened or saved, so it also
  covers projects opened from the command line or handed over by another instance.
  A project that no longer exists is not opened: it is dropped from the list and
  the status line says so. An empty list shows a single disabled
  "No recent projects yet" entry rather than an empty popup. After a separator
  the same menu carries **Close** (`Command_CloseProject`), which is enabled
  only while a project is open: it closes the project and returns the window to
  its start state — no target, no window tree, no traces, no notices, no selected
  element, no tree filter and no trace search — while the title and the session
  card go back to "no project". A capture or an aim in flight is cancelled first,
  and the project's working copy (`project\` + `draft\` in the workspace) is
  removed, because the next open unpacks it again.
- **Save** (`Command_Save`) — the left half saves **silently**: no dialog, straight
  into the file of the open project that was already saved before, with the result
  reported in the status line only. A project that has never been saved has no
  file, so the same press asks for a path — the silent path needs both an open
  project and a known file. The view is not re-bound after a silent save (it
  already points at that file); the right half offers "Save as…"
  (`Command_SaveAs`), which writes the new file, re-binds the view to it and puts
  the new path at the top of the recent list.
- **Apply** stays a stub: the patch constructor is not built yet.

### Closing the studio with unsaved changes

Closing the window while a project is open and its draft holds a trace that
differs from the baseline (`ProjectIndex.HasUnsavedTraces`, the same test that
draws the amber "unsaved" dots) cancels the close and asks in a dialog: **Save**
(the silent save path; a never-saved project asks for a file, and cancelling
that file dialog keeps the window open), **Don't save** (close, the draft is
discarded with the working copy), **Cancel** (nothing happens). The question is
asked once per close attempt; after a decision the close proceeds through the
usual probe-unload shroud (`MainWindow.CloseConfirm.cs`).

### Hosted confirmation dialog

Both questions (close with unsaved changes, delete a stored trace) use the
studio's own hosted dialog (`MainWindow.ConfirmDialog.cs`, `ConfirmDialogHost`
in the markup), not `ContentDialog`. It copies the GlassSettings hosted dialog
chrome: a scrim over the whole window painted by `ApplyBusyOverlayFill` (the
same fill the settings dialog and the shrouds use — acrylic chrome, or the
dim layer when the "dim" option is on), a panel of 420–480 px with a header
(title and a subtle × close button), a body with a 24 px inset, a full-width
divider and a 60 px footer band with 88 px buttons: the primary action is the
accent button on the right, the secondary to its left, and an optional third
("Don't save") further left. Escape, the × and a click on the scrim dismiss the
dialog as "cancel". `ShowConfirmDialogAsync` returns a `StudioDialogResult`.

### Deleting a stored trace from a thread tab

In project mode the close button of a thread tab (tree view or flat view) is a
delete of the **stored trace** of the selected node and the current trace path,
not just of the thread on screen. It asks for confirmation (`Trace_DeleteDialog*`)
and, once confirmed, goes through `DeleteStoredTrace`: the trace file leaves the
draft, the node's trace-count badge and the chevron menu rows are rebuilt from
the index, and the card reloads (an empty list if nothing is left). Outside a
project, or when the trace on screen is not stored in the draft, the tab closes
as before (`MainWindow.TraceDelete.cs`).

Deleting a trace that lives in the project **baseline** (not only in the draft)
does not touch the baseline: the draft receives a tombstone,
`traces/<id>.<mode>.trace.deleted` (`ProjectIndex.TombstonePath`). The overlay
index hides the trace, the node badge and chevron rows are rebuilt without it,
`HasUnsavedTraces` turns true (so closing the studio asks to save), and the save
bundle skips the trace. A save rebases the working copy and empties the draft,
so no tombstones survive; a new capture of the same node and mode removes its
tombstone before writing. The chevron menu therefore shows a delete button on
every row, baseline or draft.

## Notifications

Every message the studio reports about an event goes through one system
(`MainWindow.Notices.cs`), modelled on the GlassSettings notice pair: a floating
mirror plus a strip in the layout, with a policy deciding which notices may be
pinned.

The strip under the ribbon (`NoticeStripHost`) is collapsed while it holds no
bars, so its 10 px top margin does not open a gap between the ribbon and the
workspace cards when there is nothing to show.

Three categories, three colours:

| Category | Colour | Used for |
| --- | --- | --- |
| Critical | red | analysis blocked or data lost: bitness mismatch, trace ring overflow (the body names how many records the ring wrapped past the reader) |
| Caution | yellow | needs attention, usually with an action: target window minimized, record limit reached, project window missing |
| Success | green | informational: project opened, project saved |

Notices are announced in the order they arrive, so the order a screen shows is
the order the studio raised them — an event is queued before the state it leaves
behind. Opening a project announces the green «project opened» card first and the
yellow «start the process» notice of its target second; when both were raised in
the same turn in the other order, the yellow card was replaced before its three
seconds were up and slid into the strip while the green one was still arriving.

A notice is shown in one place at a time, never in both at once: the card
announces it, and the bar appears only when the card is gone — closed by the
user's activity, by its X, by its action button or by its time running out. That
way the same message is never duplicated in two places on the same screen, and
the strip still ends up holding everything that was announced.

The two places have different jobs. The **regular place** below the ribbon is
permanent: every announced notice gets its own bar there, the bars accumulate in
arrival order and stretch to the full window width, and nothing is ever replaced
by a newer notice. The strip keeps the workspace top offset (the
same 10 px the column cards start with) and adds no side margins, so the bar is
separated from the ribbon divider by the same gap that separates it from the cards
below — a bar glued to the divider looked shifted upwards. Three bars fit; the
strip is a vertical `ScrollViewer` whose height is `NoticeStripVisibleNotices`
measured bars plus the gaps between them (the tallest bar is taken, so three wrapped
notices fit too), and everything older scrolls, so accumulated notices never take
the window away from the workspace. A new bar is followed by the scroll only when
the list is already at its end; a user reading older notices stays where they are.

Opening a project **clears every notice** first — the bars in the regular place,
the mirror queue and the card itself. Those notices describe the session that has
just ended (ring overflow, bitness mismatch, a minimized or missing target, a
green save confirmation), and the project that is now shown raises its own: the
green «project opened» card, and the yellow «start the process» notice when the
target is not running. Clearing is not the user's X: nothing is remembered as
dismissed, so a condition that is still true raises its notice again on the
project's tree.

The **mirror** is the announcement. Notices pass through it one at a time, in
arrival order, as a card that slides down over the middle window column at exactly
that column's width (it follows the splitter) and leaves upwards behind the edge it
came from. A card lives `NoticeMirrorDwellMs` (three seconds) and is replaced by
the next one in the queue only when something waits behind it — with nothing
waiting it stays until the user acts, so a queue never moves by itself for no
reason. The notice's bar is added the moment its card is retired, in the same
event; while the card slides out it already counts as gone, so an interrupted
exit animation cannot swallow the bar. The card closes on the first activity in
the window (a press, the wheel or
a key), and the queue then advances; hovering is not activity, and presses inside
the card itself are work with the notice, not a reason to close it. The X closes
the card at once, without the slide-up, and removes the notice entirely — its
bar too, if it already had one; that notice does not come back until its
condition changes. Green
notices without an action button follow the GlassSettings rule
(`IsInformationalMirrorOnly`) and never get a bar at all: they only ever pass
through the mirror, and the X or the activity simply removes them. A save does not
announce itself twice: the green "project saved" card is followed by an open that
stays silent.

The state of the project's target window is **one** value, owned by the
one-second auto-find (`RefreshProjectTargetWindowState` sets `_projectTargetFound`
and `_projectTargetMinimized` and reconciles the notices from them,
`ApplyProjectTargetNotices`). No notice decides that state on its own any more.
Two consequences matter on screen. First, finding the window destroys the
"start the process" notice completely — the bar in the regular place, the entry in
the queue, or the card when the card is all that exists — instead of leaving it
hanging until the next state change. Second, every notice may carry a condition
(`StudioNotice.Condition`), checked at the two moments a notice occupies a place:
when the card of a queued notice is about to appear, and when the card retires
into the regular place. A notice whose condition is gone is dropped there instead
of being shown, so a card that was already on screen when the window was found
never turns into a stale bar; a missing or minimized target can therefore never be
announced after the fact. The reconciled state is also recomputed on a language
switch and when the target is rejected under the cursor, so both paths show the
same notices as the tick.

A notice that needs the user's decision carries one action button, placed to the
left of the X with its own gap. The current actions are **Restore** (restore the
minimized project window and bind the live tree) and **Find window** (search the
target window again and resume the analysis). Running an action does not close the
notice: the window may still be gone and the process may still be missing, so the
button stays available for another try and the notice leaves with its condition
(the window is bound, the project is closed) or with the X. Pressing the button in
the **mirror** closes the card and moves the queue on — the notice itself stays in
its bar with its button; only its X removes it. The button in the bar itself keeps
the bar. The same find-window action is in
the context menu of the tree root, including the offline project snapshot whose
nodes carry no HWND.

## Trace button

«Collect API trace» is a `ToggleButton`: it is on while the probe is active —
during a manual capture in the target, during a one-off collection and while the
activation is still in flight — and off when nothing is being recorded. The
checked state comes from the probe, not from the last click, so the button also
turns itself off when a capture stops on its own (ring overflow, record limit).

## Probe HUD toggle

The ribbon carries a **HUD** toggle left of the platform toggle (a deliberate
exception to the icon-only rule: it is labelled with a word). It shows or hides
the probe HUD button, the on-screen grip that arms the probe on click or drag:

- the HUD is hidden when the studio starts and the toggle is never persisted, so
  every launch begins without the grip, and the footer's ready line says so: it
  asks to switch the HUD on first instead of offering the global chord as ready to
  press, because without the HUD the studio registers no key and installs no
  hooks;
- the footer's ready line is derived from the toggle, not remembered: switching
  the HUD on replaces the "switch the HUD on first" hint with the usual ready
  hint and its chord in the same click, switching it off brings the hint back.
  The line is written before the capture is enabled or released, so a failing
  overlay cannot leave the old hint on screen while the toggle has already
  moved, and the settings panel's hotkey line — which is also a HUD hint — is
  refreshed on every switch for the same reason;
- turning the toggle on shows the grip immediately in Idle and Interact; during
  Aim the grip stays hidden by design (it covers the target and the reticle
  replaces the pointer);
- turning it off hides the grip at once; aiming is then hotkey-only, which is why
  an unregistered hotkey is reported in the log instead of silently leaving the
  studio without a way to aim.

### What `WS_EX_NOACTIVATE` on the HUD does and does not give

The HUD and the reticle frame are created with `WS_EX_NOACTIVATE` and answer
`MA_NOACTIVATE` to `WM_MOUSEACTIVATE` (`ProbeService.cs`, window creation and
`HandleWindowMessage`). That keeps the **keyboard focus and the active window**
where they were: a click on the grip does not activate the studio, the target
stays the foreground window and its caret, focus rectangle and title bar do not
flicker.

It does **not** keep transient popups alive. Menus (`TrackPopupMenu`, the menu
bar loop), combo-box drop-downs (`ComboLBox`), date pickers, tool-tips and the
light-dismiss flyouts of XAML/WinUI targets are not closed by a loss of
activation; they are closed by the mouse itself:

- a Win32 menu loop and an open `ComboLBox` hold the **mouse capture** of the
  target thread. When the user presses a button over a window of *another*
  thread — and the HUD is such a window, activating or not — the system breaks
  that capture (`WM_CAPTURECHANGED` / `WM_CANCELMODE`) before the click is
  delivered anywhere, and the popup dismisses itself (`CBN_CLOSEUP`,
  `WM_MENUSELECT` with `0xFFFF`);
- even inside one thread a button-down outside the popup's own windows is the
  "click outside" that ends the popup; the popup tests the pointer position, not
  which window became active;
- light-dismiss UI (WinUI `Popup`/`Flyout`, shell flyouts) subscribes to pointer
  input outside its bounds and to `WM_ACTIVATEAPP`, so a non-activating click
  still counts as "outside".

The symptoms match: open a menu or a combo-box list in the target, click the
HUD grip — the list or menu closes in the same instant, while the target window
keeps its title bar active and its caret; the studio window does not come to
the front. `WS_EX_NOACTIVATE` therefore only solves the focus half of the
problem. The other half can only be solved **below** the window layer: the
click that is meant for the HUD has to be swallowed in the studio's
`WH_MOUSE_LL` hook (return non-zero for the down *and* the up over the grip)
and interpreted by the hook from its own coordinates, so that it never enters
any thread's input queue and never breaks the target's capture. This is the
dependency a trace of a drop-down or a menu has to honour: any HUD interaction
that is allowed while a popup is open must be hook-driven, not a real click on
the HUD window.

The HUD belongs to the user, not to a process: at most one studio has it on, and
that is **the studio which switched it on last**. What is actually handed over is
not a flag but the input hooks: the owner installs `WH_MOUSE_LL` and
`WH_KEYBOARD_LL`, and Windows calls the hooks of every process, so two studios
with the HUD on would move the cursor, eat ESC and draw a reticle at once. The
toggle only shows the HUD button — the hooks belong to the capture session — so a
handover has to end the session, not just hide a window.

Studios therefore talk to each other directly, and the synchronization primitive is
a synchronous window message — there are no timeouts, no queued requests and no
half-released state:

- the studio that switches the HUD on publishes its address — pid, window handle
  and process start time — into the studio registry key (`HudOwner`);
- a studio that wants the HUD reads that address and checks that the process and
  the window still exist (the window must belong to the recorded pid, so a reused
  pid or a recycled handle is rejected);
- it then sends the registered **release message** (`GlassUIStudio.HudRelease`)
  into that window with `SendMessage`, which returns only after the owner's window
  procedure has run to completion;
- the owner handles the message on its UI thread and asks its overlay thread
  synchronously as well: cancel the capture session — that call is what unhooks
  the mouse and keyboard — hide the HUD, drop the toggle, clear the record. The
  answer is `1` only if the hooks are really gone, so the reply of `SendMessage`
  is the truth about the handover;
- only that answer transfers ownership: the claimant publishes its record and
  turns the HUD on, with no window in which two studios hold hooks;
- an owner that answers `0` — its overlay thread could not cancel the session —
  keeps the record and the hooks, the claimant keeps its own HUD off and reports
  who holds the capture, and the user retries by switching the HUD on again;
- a message blocked by the integrity level (a studio started as administrator) is
  not delivered at all: the answer is `0`, so nothing is handed over and nothing
  is duplicated;
- a record whose process and window are already gone owns no hooks, so any studio
  may drop it and write itself in its place;
- a studio that cannot write its own record does not turn the HUD on: it would be
  a hook holder nobody knows about;
- closing the studio clears its record and removes the window subclass, so the
  next studio can take the HUD without a delay. No file is involved.

Because the send is synchronous, a studio that is busy delays the other one for as
long as its window procedure is running — that delay is the price of the guarantee
that the previous hooks are gone before the next ones appear.

The HUD switch is the only permit for input capture. While it is on, the studio
holds the HUD, registers the global probe hotkey (`RegisterHotKey`, exclusive in
the system) and is the only one that may install `WH_MOUSE_LL` and
`WH_KEYBOARD_LL`. While it is off, the studio installs no hooks of either kind —
the two install points refuse, so even the mouse-move block used while tracing
cannot hook the input — and it does not register the hotkey at all, so the key
does nothing in that instance. Turning the HUD off cancels a running capture
session, unhooks the input and restores the cursor. The status line follows the
switch itself, not a foreign studio: switching it on reports either the usual
ready hint with the chord or the takeover (with the pid), switching it off brings
back the hint that the HUD has to be switched on first, and a studio whose HUD
was never on stays silent when another instance takes
it over instead of claiming its own HUD was turned off. Together with the hand-over above this means exactly one
studio can capture at a time, and its input hooks exist only while it owns the
HUD. The settings panel says so instead of reporting a busy combination: with the
HUD off it explains that the key works only while the HUD is on.

## Dismissal

Both the card's X and a bar's X dismiss the notice itself: the bar disappears and
the notice is not announced again until its condition changes. The condition is
the only thing that re-arms it:

- an architecture mismatch is dismissed for that window only; another target with
  the wrong bitness shows it again;
- the minimized-target notice is dismissed for the minimized state; restoring the
  target, locking it, or reopening the project clears the dismissal;
- the missing-window notice is dismissed until the window is found or the project
  is reopened.

Dismissal never hides a notice for a different condition, and no dismissal is
persisted: a new studio session starts with all notices armed.
