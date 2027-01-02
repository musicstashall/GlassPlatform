# Trace stimulus: hover by control type

Status: **implemented for options A + C, shapes S3 + S4, sweep (S5) as the last
rung.** Approved decisions: the class table with pointer-free item queries is the
router and the default geometry (option A), an accessibility hit-test refines the
first point and is the only extra call for item-based types (option C), the leave
happens before the settle and every attempt is verified against the ring (S3 +
S4), and the sweep closes the ladder (S5). Deferred: item rects from the probe
(option B, needs session v8 and a native build) and the manual strategy override
(decision 5). Option D stays rejected.

Shipped in `Services/StimulusPlan.cs` (classifier, point planner, sweep,
refinement), `Services/HoverStimulus.cs` (the one hover implementation: prepare,
ladder, nudge, verdict), `Services/StimulusGeometry.cs` (the MSAA item rectangle
with a timeout; `IAccessible` is declared dual with the full vtable — a
late-bound `[DispId(-5011)]` call was answered with `DISP_E_MEMBERNOTFOUND` by
the OleAcc proxies of the standard controls, so option C never fired) and `TraceStimulus.ResolvePoint`/`PostMove`/`LeavePoint`. Both
capture paths call `HoverStimulus`, and `SendHover`/`MoveHoverWithin` are gone.
`studio_stimulus_mock.py` mirrors the planner; nothing here was compiled or run
on Windows yet (§9 of the mock's docstring lists what the mock cannot prove).

Related: [StudioUi.md](StudioUi.md) ("Trace stimulus modes", the hover animation
windows), [ApiTraceParamsPlan.md](ApiTraceParamsPlan.md) (the same "plan first"
shape), [TraceAnalysisPipeline.md](TraceAnalysisPipeline.md) (settle, snapshot,
projection), [WindowGroupsPlan.md](WindowGroupsPlan.md) (which windows the studio
keeps).

## 1. Why hover needs the control type

`TraceStimulusMode.Hover` posts two synthetic `WM_MOUSEMOVE` messages into the
target: one at the centre of its client area (`TraceStimulus.SendHover`) and,
150 ms later, one at 5/8 of the width and height
(`TraceStimulus.MoveHoverWithin`). The point is chosen from the client rectangle
alone; the class of the control is never consulted.

That is exactly right for a `Button` (and for `Edit`, `ComboBox`, `Static`,
checkbox, radio and command link): the whole control is one hot region, so a
single move anywhere inside it raises the normal→hot transition and the theme
fade the trace is there to capture. It is wrong for anything whose hot state
lives in **items**:

1. **The point may miss every item.** A report `ListView` keeps a header at the
   top and may have empty space below the last item; a tree view keeps the whole
   right side empty; a scrolled list may have no items at all in the middle. A
   move into empty space paints nothing, and the trace is empty for the wrong
   reason.
2. **The point may hit the wrong child.** `WindowFromPoint` is already honoured
   (`StimulusTargetAt`), so the move can land on the list's own `SysHeader32`
   child or on a scrollbar instead of the items — a header hover instead of an
   item hover.
3. **The transition may not happen at all.** Item hot state is per item: the
   control tracks which item is under the cursor and repaints only when that
   item *changes*. A control that is already showing the hot item that happens
   to sit under the centre point will not repaint for a second move inside it —
   and the second move (`5/8` of the client area) is usually a *different* item,
   which produces an extra hover nobody asked for.
4. **The hot state may require a style the target does not have.** A tree view
   highlights the row under the cursor only with `TVS_TRACKSELECT`; a header only
   with `HDS_HOTTRACK`; a toolbar only with `TBSTYLE_FLAT` + hot tracking. If the
   style is absent, no point in the control produces a paint, and the honest
   outcome is "this element does not paint on hover", not "the point was wrong".

So the stimulus needs two things the studio does not have today: **the type of
the target** (class + style bits, plus the fact that a report list owns a header
child) and a **plan of points** instead of one hard-coded point. Everything in
§4 and §5 is about those two.

The mode set does not change: `Hover` stays one item of the card combo. What
changes is what the mode does once it knows the target.

## 2. What a hover stimulus must achieve

- **R1 — one visible transition.** The trace must contain the paint that the
  hover *caused*: normal→hot of the item (or of the control), raised after the
  ring was reset, not before it.
- **R2 — nothing else.** No click, no drag, no selection change, no scroll, no
  tooltip left open; the item that gets hot is the one the user asked about, or
  at least an item of the same control.
- **R3 — clean restore.** Moving out and `WM_MOUSELEAVE` must leave the control
  in the state it had before the collection (the existing
  `TraceStimulus.RestoreHover` contract, after which the HOT bit is verified via
  `BM_GETSTATE`).
- **R4 — one implementation.** Today the stimulus is duplicated: the session path
  (`MainWindow.TraceRun.cs` §"RunSessionTraceAsync") and the probe path
  (`ProbeTraceClient.TraceCore`) each carry their own hover sequence. Whatever is
  decided has to live in one place (`TraceStimulus` + a small planner) and be
  called by both.
- **R5 — no new failure mode.** An unknown class, a target that ignores
  synthetic input, a hung window or a composition-only element (WinUI/UWP, no GDI
  paint at all) must degrade to today's behaviour plus a logged reason, never to
  a broken capture.
- **R6 — testable without Windows.** The mapping "class + style → plan" must be a
  pure function so a portable mock can check it, the way
  `studio_trace_params_mock.py` checks the card builder.

## 3. Control types and their hover semantics

Type = window class name (case-insensitive) plus the style bits that decide
whether hover paints at all. `WindowElement` already carries `ClassName`,
`Style`, `ExStyle`, `Rect` and `ControlId`, so the classifier needs no new probe
data.

| Type (class) | What goes hot | Trigger | Good stimulus | Pitfall |
| --- | --- | --- | --- | --- |
| `Button` (`BS_PUSHBUTTON`, `BS_CHECKBOX`, `BS_RADIOBUTTON`, `BS_AUTO*`, `BS_COMMANDLINK`) | the whole control, with a uxtheme fade | any move inside | **current centre move is enough** | command link / split button: avoid the drop-down arrow on the right (`BS_SPLITBUTTON`/`BS_DEFSPLITBUTTON`) |
| `SysTreeView32` | one row (needs `TVS_TRACKSELECT`), the expand glyph, the scrollbar | move onto a row; repaint only when the row under the cursor changes | move onto a row of the first visible item, then to a neighbouring row at most once | empty area right of the text; collapsed hints; indent/lines shift the text x |
| `SysListView32` (report) | one item (`LVS_EX_TRACKSELECT`), else nothing | item under cursor changes | item centre below the header, inset from the scrollbar | the header is a child window — the centre of a short list is often header or empty space |
| `SysListView32` (icon/small icon/tile) | one item | same | item centre from `LVM_GETITEMPOSITION`, or the first icon slot | item spacing depends on `LVS_*` and DPI |
| `SysHeader32` | one item, only with `HDS_HOTTRACK`; otherwise just a resize cursor | move onto an item, off the dividers | centre of an item, ≥ 4 px away from a divider and from the right gripper | point on a divider gives no hot item |
| `ToolbarWindow32` | one button (`TBSTYLE_FLAT` + hot tracking) | move onto a button | button centre, off the drop-down arrow | separators and the grip |
| `SysTabControl32` | one tab | move onto a tab | tab centre from `TCM_GETITEMRECT` or fractions of the strip | tab strip is only the top ~24 px |
| `ScrollBar` | thumb/track/arrows (`SCRBS_HOVER`) | move onto a part | covered by `Scroll` mode; hover can target the thumb | a stationary cursor over a moved thumb stays unthemed (already documented) |
| `Edit`, `RichEdit*`, `ComboBox`, `msctls_statusbar32`, `Static` | the whole control or nothing | any move | current centre move | — |
| `DirectUIHWND`, `Microsoft.UI.Content.*`, `Windows.UI.Composition.*` | composition, not GDI | — | nothing works: the detours see no paint | report "no GDI paint" instead of an empty trace |
| anything else | unknown | — | today's centre move, then the ladder (§5, S4) | — |

`ClassName` is a heuristic: an app may subclass or window-class-rename a control.
That is why every strategy is a *candidate list* verified by the ring (§5), not a
single "correct" point.

## 4. Options: where the points come from

Five independent ways to learn where an item is. They differ in cost and in what
they can reach, not in what they promise: all of them end in a list of client
points, and the ring decides whether a point worked.

### A. Class table + message-free geometry (no new dependency)

A `StimulusPlan` router maps class + style to a small generator of candidate
points built from the client rectangle, `GetSystemMetrics` (scrollbar width, DPI),
`GetScrollInfo` (the studio already reads it in `TraceStimulus.TryReadScroll`) and
the few item queries that take **no pointer parameter**, so they work across
processes unchanged:

- `LVM_GETITEMCOUNT`, `LVM_GETITEMSPACING` (returns `cx | cy<<16`), `LVM_GETHEADER`
  (returns the header child HWND, whose `GetWindowRect` gives the header height),
  `LVM_GETEXTENDEDLISTVIEWSTYLE` (is `LVS_EX_TRACKSELECT` set?), `LVS_REPORT`
  from the style;
- `TVM_GETCOUNT`, `TVM_GETITEMHEIGHT`, `TVM_GETINDENT`, `TVM_GETVISIBLECOUNT`,
  `TVM_GETNEXTITEM` (`TVGN_ROOT`/`TVGN_FIRSTVISIBLE`), `TVS_TRACKSELECT`;
- `HDM_GETITEMCOUNT`, `HDS_HOTTRACK`, `TB_GETITEMCOUNT`, `TCM_GETITEMCOUNT`.

Then: first row centre = header height + spacing/2 for a list; `top + 2 + i*row +
row/2` for a tree (x = indent + glyph + text inset); fractions of the strip for a
header, skipping ±4 px around the dividers.

- **Pros:** no COM, no protocol change, no native build — can be written and
  reviewed here; the queries above are safe cross-process; covers all four
  requested types well while their content is "one row/one item per line"; the
  router is a pure function and is mock-testable (R6).
- **Cons:** still a model of the layout. Row spacing is right for a list
  (`LVM_GETITEMSPACING`) but the tree's first visible row may be partly scrolled
  (estimated from `TVM_GETNEXTITEM`/`TVM_GETVISIBLECOUNT`), the header's item
  widths are guessed from fractions, and an owner-drawn item with a custom x
  inset (icon-only lists, tree with a filter line) can be missed. The ladder
  (§5, S4) is what makes the misses recoverable.
- **Cost:** ~250 lines in `TraceStimulus` + a router table + the mock. No new
  files outside the studio.

### B. Item geometry from the probe (native session v8)

New session command(s): the probe — already inside the target, already on the
right thread for these messages — reads `TVM_GETITEMRECT`, `LVM_GETITEMRECT`,
`HDM_GETITEMRECT`, `TB_GETITEMRECT`, `TCM_GETITEMRECT` and returns the rects
through a new response area in the shared section.

- **Pros:** exact, no cross-process pointer problem at all, works for 32-bit
  targets and for subclasses of the standard controls, and it is the natural home
  for anything else the studio will want to ask a live target later.
- **Cons:** native change (shared header, `ApiProbe`, the session owner thread),
  session version 7 → 8, new fields in the section that must be versioned and
  documented, and — the deciding point — **no toolchain here**: MSVC and the
  .NET build are unavailable, so this option would be written and never compiled
  or run before review. It is also the largest review for the smallest visible
  gain over A+C.
- **Cost:** ~350 lines across native + header + client, plus a version bump and
  the mock's ring-arithmetic pins.

### C. Accessibility hit-test (studio side, MSAA today, UIA as the successor)

Ask the accessibility tree of the target where its children are:

- **MSAA (light):** `AccessibleObjectFromWindow(hwnd, OBJID_CLIENT,
  IID_IAccessible)` → `accHitTest(x, y)` → child → `accLocation(...)` returns the
  child's **screen rectangle**; `accRole` says `ROLE_SYSTEM_LISTITEM`,
  `ROLE_SYSTEM_OUTLINEITEM`, `ROLE_SYSTEM_COLUMNHEADER`, `ROLE_SYSTEM_PUSHBUTTON`.
- **UIA (heavier, more future-proof):** `IUIAutomation::ElementFromHandle` /
  `ElementFromPoint`, `CurrentControlType` (`ListItem`, `TreeItem`, `HeaderItem`,
  `Button`) and `CurrentBoundingRectangle`.

- **Pros:** no native change and no protocol change; gives the *semantic* type
  the request actually talks about ("this is a list item", not "the class name
  contains LISTVIEW"); gives the real item rectangle, so the point is right on
  the first attempt; also works for WinForms/WPF/WinUI targets whose accessibility
  providers are decent; the same call answers "what is under this point" for the
  `Select` mode's "not a text field" warning.
- **Cons:** COM interop written by hand in the studio (MSAA ~150 lines of
  `[ComImport]` + `VARIANT` marshalling, UIA ~250); the call is cross-process and
  can **block on a hung target** — it must run on a worker with a timeout and a
  documented "accessibility unavailable" fallback (R5); control implementations
  vary — a control that paints hover well may expose a thin accessibility tree
  (custom-drawn trees, some popups); UIA's first call in a process costs tens of
  milliseconds. It also introduces a second source of "what control is this"
  next to `ClassName`, and the two can disagree.
- **Cost:** ~200–300 lines in a new `Services/AccessibilityProbe.cs` + router
  integration + mock hooks. No native build; cannot be *run* here either (no
  Windows), but it compiles with the rest of the studio, which is the important
  difference from B.

### D. Remote buffer queries (studio side, memory in the target)

`VirtualAllocEx`/`WriteProcessMemory` a `RECT`/`POINT` buffer into the target,
`SendMessageW` the pointer-taking message (`TVM_GETITEMRECT`, `LVM_GETITEMRECT`,
`HDM_GETITEMRECT`, `HDM_HITTEST`), `ReadProcessMemory` the answer back,
`VirtualFreeEx`.

- **Pros:** exact geometry for standard controls; no native change; the studio
  already has the injection machinery (`ProbeTraceClient`'s `OpenProcess`,
  `VirtualAllocEx`, `WriteProcessMemory`, `VirtualFreeEx`), so the code is not
  new territory.
- **Cons:** needs `PROCESS_VM_OPERATION | VM_WRITE | VM_READ` on the target at
  trace time (the studio opens the process with those rights only around the
  injection, and a protected or higher-integrity target will refuse); a hung
  target leaves the buffer in an unknown state — `SendMessageTimeout` followed by
  `ReadProcessMemory` is a use-after-free hazard unless every message is chosen
  for that; and every message added this way is a memory-safety review of its own.
  The bitness problem does not arise today (the probe path already refuses an
  architecture mismatch, `PatchPaths.Arch`), but the option has to keep that
  invariant in mind if that rule ever relaxes.
- **Cost:** ~200 lines plus a bitness/elevation matrix in the docs.

### E. Blind sweep (no geometry at all)

Post a series of moves along a path — e.g. down the vertical line at 25 % of the
width, then at the centre, step = client height / 6, ~40 ms apart — and stop as
soon as the ring produced records.

- **Pros:** nothing to know: no class table, no item queries, no interop; catches
  custom-drawn controls and odd layouts that A and C miss; an excellent last
  resort under the ladder.
- **Cons:** the trace contains several transitions (possibly several items'
  hovers) instead of the one that was asked for (R2 suffers); longer collection;
  can raise tooltips (`TVS_*`/`LVS_*` infotips, `TTN_*` paths are not GDI paint
  but their repaint is); the recorded "hover" is no longer one identifiable
  element.

### Option matrix

| | A class table + free queries | B probe queries (v8) | C accessibility | D remote buffer | E blind sweep |
| --- | --- | --- | --- | --- | --- |
| Exact item rect | estimated | yes | yes | yes | no |
| Native/protocol change | none | session v8 | none | none | none |
| New COM/OS dependency | none | none | MSAA/UIA | none | none |
| Extra target rights | none | none | none | `PROCESS_VM_*` | none |
| Cross-integrity target | — | — | UIPI may block | refuses | — |
| Can be tested here | mock only | nothing (no MSVC) | mock only | mock only | mock only |
| Risk of a wrong point | medium | low | low | low | high (noise) |
| Cost | small | large | medium | medium | tiny |
| Good first step | **yes** | later | **yes** | no | as fallback |

## 5. Options: the shape of the stimulus

Independent of the geometry source, the number and order of moves can change.

- **S1 — one point (today's shape, tightened).** Move once to the chosen point;
  the second move only if the control is a button-like one (there it is harmless
  and gives the fade something to animate).
- **S2 — point + nudge inside the same item.** Keep the second move but clamp it
  to the chosen item's rectangle (needs geometry) instead of 5/8 of the whole
  control. Without geometry it is dropped.
- **S3 — leave, then enter.** Explicitly leave first (move out +
  `WM_MOUSELEAVE`), then move onto the point. This is what makes the transition
  happen when the control already thinks the pointer is inside the item: a leave
  clears the hot item, the enter re-raises it. Cheap, needs no geometry, and it
  is also the shape of the existing restore, so it reuses `RestoreHover`'s
  move-out.
- **S4 — ladder with verification.** Candidates are ordered (item centre, second
  row, third row, track-select pass, ...); after each move the stimulus waits a
  short budget (e.g. 350 ms) and reads the ring count; the first candidate that
  produced records wins and the ladder stops. If nothing produced records, the
  ladder falls through to S5 (and, if that fails too, leaves the trace empty).
- **S5 — sweep.** Option E, only as the last rung.

**Recommended shape: S3 + S4** (with S2 when geometry exists, S5 only as the last
rung). S3 costs nothing and fixes the "already hot" case; S4 is what makes a
heuristic safe — it turns "we guessed the point" into "we know the point worked or
we keep trying", and it also gives the log a truthful record of what happened.

The ladder needs read access to the ring between attempts. Both paths already have
it: the session path reads `session.TraceCountRaw`, and the probe path uses the
same `PatchSessionClient`. That is also the reason R4 is worth doing first: one
ladder function, two callers, a `Func<int> readCount` and an
`Action<IntPtr hit, int x, int y>` poster.

## 6. Recommended design (for approval)

```
StimulusTarget             hwnd, className, style, exStyle, client rect, read once
StimulusClass              enum: Button, TreeView, ListView, Header, Toolbar, Tab,
                                 ScrollBar, TextInput, CompositionOnly, Unknown
StimulusPlan.Classify(...) pure: class + style -> StimulusClass
StimulusPlan.Points(...)   pure: class + rect + probed facts -> ordered candidates
StimulusPlan.Refine(...)   pure: prepend the accessibility item rectangle
HoverStimulus.Prepare(...) S3: leave, called by the path before its settle
HoverStimulus.Run(...)     S4: ladder, nudge, sweep, verdict
```

The restore after the capture is unchanged (`TraceStimulus.RestoreHover`), and
`HoverStimulus.Run` returns the window it left its pointer on, so the existing
restore call keeps working.

`HoverStimulus.Run` replaces the two hand-written sequences, keeps the existing
constants (`HoverSettleQuietMs` 250, `HoverSettleTimeoutMs` 1500,
`HoverMinimumMs` 1200, `HoverQuietMs` 450) and logs per attempt:

```
probe stage=stimulus-hover pid=1234 class=SysListView32 type=ListView
      strategy=item-rect attempts=1 point=(48,86) recs=14 sweep=0 hit=0x000A0B2C
```

or, when nothing paints:

```
probe stage=stimulus-hover pid=1234 class=DirectUIHWND type=CompositionOnly
      strategy=none attempts=0 point=(0,0) recs=0 sweep=0 note=no-gdi-paint hit=0x0
```

and after a failed ladder the same line carries `sweep=1` (the sweep ran) or
`note=no-records` (nothing painted at all).

Per-type plans (the "own logic" for each type; all coordinates are client
coordinates, all insets are DPI-scaled):

**Button (and Edit/ComboBox/Static).** Strategy `whole-control`, unchanged: one
move to the centre, then one move to the centre offset by a few pixels (still
inside), no ladder. The type is recorded only to keep the log honest and to
disable the ladder for controls where it would only add noise.

**TreeView.** Strategy `tree-row`. Facts: `TVM_GETCOUNT`,
`TVM_GETITEMHEIGHT`, `TVM_GETINDENT`, `TVS_TRACKSELECT`, `TVM_GETNEXTITEM`
(`TVGN_ROOT`, `TVGN_FIRSTVISIBLE`), vertical scroll info. Candidates, in order:
1. first visible row, x = indent + 3 × glyph + 8 (text area, not the glyph);
2. the same row + 1 (neighbouring row — forces the per-item change);
3. the expand glyph of the first root (`TVS_HASBUTTONS` only);
4. row 2 and 3 (a tree with a group header line at the top);
5. the client centre (today's behaviour);
6. S5 sweep.
If `TVS_TRACKSELECT` is absent, the plan says so in the log before the first
attempt (`reason=no-track-select`) — the rows still try, because a themed tree may
paint its selection focus or its scrollbar on hover, but the expectation is set.

**ListView.** Strategy `list-item`. Facts: `LVS_REPORT` and the other view bits,
`LVM_GETHEADER` rect (header height), `LVM_GETITEMSPACING` (row height),
`LVM_GETITEMCOUNT`, `LVS_EX_TRACKSELECT`, the vertical scrollbar
(`GetScrollInfo`). Candidates:
1. report view: first row centre — y = header height + spacingY/2, x = 24 (icon
   gutter) unless the column layout says otherwise;
2. the second row (neighbour transition);
3. icon/small-icon/list views: the first item slot from the top-left corner with
   a half-spacing inset;
4. the client centre inset by the scrollbar width;
5. S5 sweep.
The header is never a candidate for this type — it is a separate type (`Header`)
and a separate window, so the user can trace it deliberately. Three guards keep
it out (added after a report list's Hover trace came back as a header trace:
`DrawThemeBackground` with the `Header` class and nothing from `ListView`):
- a point that `WindowFromPoint` resolves into a **child** of the target is not
  posted and does not count as a hit for `ListView`, `TreeView`, `Toolbar` and
  `Tab` (`StimulusPlan.RequiresOwnSurface`); the verdict note carries
  `child-skipped=N`;
- the S5 sweep starts **below the header strip** (`Sweep(width, height,
  headerHeight)`): on a short list `step / 2` used to land inside the header,
  and a header with `HDS_HOTTRACK` paints on any move, so the ladder declared
  success with the wrong window;
- `LVM_GETITEMSPACING` is asked with `wParam = TRUE` (small-icon spacing) for
  report, small-icon and list views — the parameter is a BOOL, not an `LVSIL_*`
  index; the previous `FALSE` returned the large-icon spacing (~75 px), which
  pushed "first row" several rows down and "next row" off the bottom.
The same style facts feed a pre-capture verdict, `HoverSupport.Judge`
(`Services/HoverSupport.cs`): when the trace path switches to Hover, or a node
is selected while Hover is active, the studio raises a yellow notice
(`hover-unavailable`) naming the class and the missing style (for example
"the list has no `LVS_EX_TRACKSELECT` style") if the element cannot repaint on
hover. The notice warns, it does not block: the ladder still runs, and the
Explorer theme of a foreign window cannot be read, so a themed list is the one
case where the warning may be wrong. A list that paints nothing on hover (no
`LVS_EX_TRACKSELECT`, no Explorer theme) ends with `strategy=none note=no-track-select;...;no-records`
and an **empty trace**: Hover never substitutes a plain repaint (the earlier
fallback made a Hover capture look like a Default one), the reason stays in the
log line and in the notice.

**Header (`SysHeader32`, including a report list's child).** Strategy
`header-item`. Facts: `HDM_GETITEMCOUNT`, `HDS_HOTTRACK`, the header's own
rect (dividers are proportional to item widths; a single-item header is trivial).
Candidates: the centre of each item at y = height/2, ordered widest first, each
at least 4 px away from a divider and from the right gripper; then the same
points at y = height/4 (a wrapped caption); then S5. Without `HDS_HOTTRACK` the
log says `reason=no-hot-track` and the ladder still runs (some headers paint a
hot item through their parent's theme handle anyway).

**Toolbar / Tab / ScrollBar.** Same shape: the item count and one fraction of the
strip, off the arrows/grip; the scrollbar keeps using `Scroll` mode's own logic
(§3) with `Hover` targeting the thumb. These three are listed so the router has
no "unknown" hole, not because they are the request.

**Composition-only (`DirectUIHWND`, `Microsoft.UI.Content.*`,
`Windows.UI.Composition.*`).** Strategy `none`. No move is posted (it cannot
produce GDI paint), the log says `reason=no-gdi-paint`, and the trace stays
empty: Hover does not fall back to the `Default` repaint (a repaint is not a
hover, and the substitute used to pass for one). The hover-availability notice
names the reason before the capture.

**Unknown class.** Strategy `whole-control` + S4 ladder with four generic
candidates (centre; 3/8; 1/4 from the top at the text inset; a row grid at
height/6), then S5. This is where option C pays off: with accessibility, "unknown
window class" becomes a known *control type* and gets the right strategy.

## 7. Geometry source: the recommendation

**A + C, with E as the last rung and B deferred — this is what was implemented.**

- **A** is the router and the default geometry: it is needed anyway (the class
  table, the per-type candidate lists, the scrollbar/header insets), it is
  dependency-free, and it is the only part that must exist for the request.
- **C** is the accuracy upgrade and the semantic type: it turns "guess the first
  row" into "the list item under this point", and it covers the types A cannot
  model. It is studio-only code, so it compiles with the rest of the project —
  unlike B.
- **E** stays as the last rung so no class is ever a dead end.
- **B** is the honest long-term home for "ask the live target", but it cannot be
  compiled or run in this environment and its first visible benefit over A+C is
  small. It is the option to take when the studio starts asking the target more
  questions than hover needs.
- **D** is rejected for now: it buys the same geometry as C but pays with
  `PROCESS_VM_*` rights on the live target and a use-after-free hazard around a
  hung window, for a client the studio already has a session channel to.

If C is too much interop for this pass, **A alone still delivers the request**:
the four named types get their own strategies, S3+S4 make the guesses safe, and C
lands later without changing the plan's shape (the router asks a geometry provider
that may answer "unknown").

## 8. Timing, budgets and what the trace will contain

- Settle before the stimulus stays as it is (ring quiet, then reset) — the ladder
  multiplies attempts, not the fade problem.
- Ladder budget: 350 ms of observation per candidate, at most 5 candidates, so a
  hopeless element costs ~1.8 s before the "no records" verdict. The overall
  collection window keeps its rules (`HoverMinimumMs` from the *first* attempt,
  `HoverQuietMs` after the last record, the requested duration as the hard cap).
- Because candidates are verified, a successful ladder produces the transition of
  *one* item plus, at most, the neighbour it moved to on purpose (candidate 2). A
  sweep, when used, produces as many transitions as it makes moves — that is why
  it is last, and the log line says `sweep=1`.
- Restore is unchanged and runs after the recording is disabled: move out,
  `WM_MOUSELEAVE`, HOT verified. With S3 the restore is also the *start* of the
  next attempt, so the code path is shared.

## 9. Telemetry, UI and documentation

- Log: one line per capture (not per attempt — the attempt counter is in it)
  with class, type, winning strategy, attempts, point, records, the sweep mark and
  the verdict note (`no-records`, `no-gdi-paint`, `no-track-select`,
  `no-hot-track`). The line joins the expected order in StudioUi.md
  §"Trace log order".
- Card: when hover produced no records, the trace card says which type it tried
  and why it stopped, instead of the generic empty-trace text (new `.resw` key in
  both languages; the hint is English-only like the rest of the parameter table
  only if it lives inside that table — it does not, so it is localised like every
  other card caption).
- Docs: StudioUi.md §"Trace stimulus modes" gains the per-type table and the
  ladder budget; this document becomes the reference for the router;
  StudioAcceptance.md gains items 75–79 (button unchanged; tree row; list item;
  header item; no-GDI element reports itself).
- Tests: a new `GlassSetup/tests/studio_stimulus_mock.py` mirrors
  `StimulusPlan.Classify`/`Points` (class + style + rect → candidates) for the
  four requested types plus the unknown/composition cases, and pins the shared
  `HoverStimulus.Run` in both call paths (R4), the log format, and that no class
  in the table can fall through without a strategy. No Windows needed.

## 10. Risks

| Risk | Mitigation |
| --- | --- |
| A wrong guess lands on a sibling control (a header instead of items) | `WindowFromPoint` routing already picks the child under the point; the router never offers a point inside the header for a list type, and the log names the window the move went to |
| A cross-integrity target refuses the accessibility call (UIPI) | the call fails once, the plan falls back to A's candidates, and the log names the reason |
| Synthetic input ignored by a control that checks the real cursor | the studio already moves the physical cursor out at lock; if a target only reacts to real movement, the verdict is `no-records` with the class named — better than a silent empty trace |
| Accessibility call hangs | worker + timeout, fallback to A's candidates, logged |
| Two code paths drift again | `HoverStimulus.Run` is the only caller of the move sequences; the mock pins both call sites |
| Item hot state needs the control's own track-select style | the style is read first and named in the log before the attempts |
| Composition-only elements look like a bug | explicit `no-gdi-paint` verdict and card text |

## 11. Decisions needed

1. **Geometry source:** A only, A + C (recommended), or B (native session v8)?
2. **Shape:** S3 + S4 ladder (recommended, up to 5 candidates), or S1 only outside
   the four known types?
3. **Accessibility:** is a hand-written MSAA interop (and, later, UIA) acceptable
   in the studio, or should the studio stay pure Win32?
4. **Sweep:** keep S5 as the last rung (extra transitions in the trace), or stop
   after the ladder and report `no-records`?
5. **Manual override:** does the card need a "hover strategy" choice (auto /
   item / whole control / sweep) in this pass, or is auto enough?

## 12. Out of scope

- Real-input stimulation (`SendInput` with the physical cursor) — the studio
  deliberately keeps the cursor out of the target and posts messages instead.
- Hooks for composition/WinUI painting; a composition-only element stays
  untraceable and is now *reported* as such.
- `Select`/`Scroll` strategies beyond the shared geometry helpers they get for
  free from the router.
- The patch constructor and the installer, as in the other plans.
