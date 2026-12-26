# GlassUIStudio panel UI

Behavioral contract for the left window/API panels and the right inspector
cards. The trace capture/analysis pipeline itself is documented in
[TraceAnalysisPipeline.md](TraceAnalysisPipeline.md); this file covers only
what the operator sees and touches.

## Window panel: eye states are live

Each node of the window tree shows an eye whose **symbol** reflects the
window's actual visibility in the target process, not the moment of capture:

- window shown — open eye (`\uE890`, View);
- window hidden, or effectively hidden under a hidden ancestor — closed eye
  (`\uE7B3`, Hide);
- destroyed HWND — closed eye, and the red `missing` marker in the
  visibility dot column.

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
panel width. A path that does not fit is shortened **in the middle**
(`Head › … › Tail`, `…` replaces the middle), never clipped at the end, so
both the root class and the selected leaf class stay readable. The full text
is retained (`_pathTextFull`) and the cut is recomputed from it whenever the
panel width changes; switching the UI language no longer resets the current
path to the placeholder.

Widths are measured with the `PathText` element itself (same font/style as
rendered) and the available width comes from `SizeChangedEventArgs.NewSize`.
Measuring with a separate probe `TextBlock` outside the visual tree returned
garbage widths and collapsed the path to a single letter plus `…`; if a
measurement ever comes back non-finite, the full path is shown instead of
truncating blindly.

## Striped trees

Both trees on the left use the same alternating-row fill as the trace list
(`SubtleFillColorTertiaryBrush` on odd visible rows):

- **Window tree** — parity is assigned while `RootNodes` are built, counting
  only rows visible in the current expansion/filter projection. Manual
  expand/collapse afterwards keeps the assigned stripes (stable model order;
  re-expanding a branch can therefore show two equal neighbours at the seam).
- **API tree** — parity follows the *visible* projection and is recomputed on
  every build and on every group collapse/expand, exactly like the trace rows.

## Selected-element card

The card under «Выбранный элемент» is the parameter table and nothing else:
no meta line, no rectangle line and no style chips underneath it.

- `Style` and `ExStyle` are ordinary table rows (hardcoded English names,
  like every other row caption) whose values are the hex mask plus the
  decoded flag names: `0x96000000 (WS_CHILD | WS_VISIBLE | …)`.
- The table scrolls horizontally (`ElementParamsScroll`, minimum content
  width 420) so long style values and window titles stay on one line instead
  of wrapping or pushing the card wider.

## Copying parameters

Both parameter tables («Выбранный элемент» and «Параметры API») support text
copying from cells:

- **Selection**: double-click selects a word; dragging with the mouse button
  held selects a range. This is the native `TextBlock` text selection
  (`IsTextSelectionEnabled`), applied to both the name and value columns.
- **Ctrl+C** copies the current text selection (handled on the list's
  `PreviewKeyDown`, deterministically, instead of relying on TextBlock's own
  clipboard behavior).
- **«Копировать»** in the cell context menu copies the selection, or the
  full cell text when nothing is selected.

Copying never touches the trace ring or the target process; it only reads the
already-rendered cell text of the selected element / API call.

## API call card

«Параметры API» rows are built from the selected call's **signature**, not
from a dump of non-zero ring fields: parameter names and the row count follow
the API (e.g. `DrawTextW` shows `hdc`, `lprc`, `format` — the `Part` slot
holds `uFormat` for this API, `fuOptions` for `ExtTextOut`, `rop` for
`BitBlt`, `nIndex` for `GetSysColor`, and so on). Values come from the same
entry fields `FormatTraceLogApi` interprets; parameters the ring does not
record (texts, theme handles, source DCs) get no row. Zero-valued slots are
skipped, matching the log line. The final `return` row is the return value,
not a parameter. One deliberate omission: `PatBlt`'s color slot means `rop`
in probe traces but current-brush color in session traces, and the entry
cannot tell the producers apart, so that row is not shown for `PatBlt`.

The element table carries bottom padding inside its horizontal scroll area
so the auto-appearing horizontal scrollbar never covers the last row.
