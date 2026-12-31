# API trace parameters: what the call received and what it wrote back

Status: **stages A to C and the theme handle implemented; D is a plan.**
Shipped: positional theme arguments (the card of a theme call is not empty any
more), the 24-byte "before the call" tail in the ring (session version 6, 648
bytes), the `.trace` body version 2 (144 bytes, v1 still readable), pre-capture
in three native detours, `iPropId` in the new `arg0` slot, the `was …` / `now …`
suffix, the `Before` toggle in the card header, the HRESULT rule that decides
whether an out-parameter was written at all, named return constants, and the
`hTheme` row with the theme class (session version 7, 712 bytes; `.trace` body
version 3, 148 bytes, both older bodies still read). Still to do: the
`TraceParamSpec` table that joins the log line and the card into one
description, `TMT_*` names, named part/state, and the per-API opt-in. The checklist stays a plan, not an acceptance
matrix: items move into [StudioAcceptance.md](StudioAcceptance.md) with the stage
that lands them.

Related: [TraceAnalysisPipeline.md](TraceAnalysisPipeline.md) (ring, snapshot,
projection), [StudioUi.md](StudioUi.md) (API call card),
[ProjectFormat.md](ProjectFormat.md) (§3 trace file body),
[hooks-and-paint.md](../../GlassCore/docs/hooks-and-paint.md) (native producers).

## 1. Symptom: `GetThemeColor` shows no parameters

Reported: the call appears in the trace, but the API Parameters card is empty
apart from `return`.

The hook is fine. `Probe_GetThemeColor` (`GlassCore/src/Hooks/ApiProbe.cpp:1117`)
is attached (`:1720`) and does record the call; three separate things then hide
its parameters:

1. **The card skips zero-valued slots.** `Dec`/`HexColor`
   (`GlassUIStudio/MainWindow.CallDetails.cs:1469`, `:1480`) add a row only for a
   non-zero value (COLORREF arguments opt out with `force`). `GetThemeColor` is
   interpreted at `:2125` as `iPartId = Part`, `iStateId = State`,
   `color = Color`. A very common call is `GetThemeColor(hTheme, 0, 0, TMT_…, &c)`
   — part `0`, state `0`, and `Color` stays `0` whenever the call fails
   (`E_PROP_ID_UNSUPPORTED` is normal) or the colour is black. All three rows are
   suppressed, so only `return` is left. The same rule empties other APIs on
   zero-valued arguments, but theme calls hit it almost every time.
2. **The log line has a no-argument branch for this API.**
   `FormatTraceLogApi` (`:1264`–`:1271`) lists `GetThemeColor` in the case that
   adds no arguments, so the row text is the bare name unless part/state or the
   colour happen to be non-zero.
3. **Two of the five real arguments have no ring slot at all.** `iPropId` (which
   property was asked for — the number that makes the answer meaningful) and the
   value `pColor` pointed at **before** the call are not recorded; `hTheme` is a
   process-scoped handle and handles never enter the archive
   ([WindowGroupsPlan.md](WindowGroupsPlan.md) §1), so it is not recorded either.
   Even a perfect formatter cannot show these three today.

So item 1 of the request is a formatter bug (§1.1) plus a storage gap (§1.3),
not a hook bug. Both halves are closed now: theme part/state rows are positional
(`DecAll`) and `GetThemeColor` renders them in its log line even at `0`, `iPropId`
travels in the new `arg0` slot, and the incoming `pColor` is captured before the
call and shown as a `was …` suffix when the call overwrote it.

## 2. What "before" and "after" mean in this trace

The native producers record **post-order**: one ring entry per call, written
after the original returns (`ApiProbe.cpp:374`, `Record`). That is why the ring
carries return values and completed session pairs, and it is the reason an
out-parameter is visible at all.

Two different things are being asked for, and they need different answers:

- **Arguments the call received** (input parameters, plus the buffer contents
  the caller passed). These exist *before* the call. Today some are in the ring
  by accident of slot reuse (a theme API's part/state, a RECT for `FillRect`),
  and several are missing entirely (`iPropId`, `TEXTMETRICW` contents,
  `GetObjectW`'s buffer).
- **What the call wrote back** (out-parameters and the return value). These exist
  only *after* the call. The return value is already recorded; the out-buffer is
  not, except where a producer copies it (a `RECT` for `GetBoundsRect`, part of a
  `PAINTSTRUCT` for `BeginPaint`).

"Before and after", as in API Monitor, is therefore: capture the caller's buffer
**at hook entry**, keep it in a stack local, and write it into the same ring entry
**after** the original returns, next to the values the call already provides. One
call still makes one ring entry; nothing is recorded twice.

## 3. Capturing before the call without costing anything

The pattern already exists in this codebase: `DeferredRecordForDc`
(`GlassCore/src/Hooks/PaintTrace.cpp:437`) captures details at hook entry into
stack members and emits the ring entry from its destructor after the original
returns. `CopyTraceTextW` is the same idea for a text buffer that the API may
modify (`DT_MODIFYSTRING`).

For `ApiProbe` the shape is:

```cpp
Prefetched pre;                       // 24 bytes on the stack, no allocation
if (pColor) { pre.pre0 = *pColor; pre.flags |= 1; }   // one aligned load
HRESULT result = g_origGetThemeColor(hTheme, iPartId, iStateId, iPropId, pColor);
Record(... part, state, postColor, ..., pre);          // unchanged ring write
```

Cost per recorded call:

| Step | Today | With pre-capture |
|---|---|---|
| Stack locals | — | 16–24 B, no allocation, no lock |
| Memory reads | `*pColor` etc. after the call | the same reads, moved before the call, plus 1–2 reads of a caller buffer |
| Ring writes | ~15 stores + `InterlockedExchangeAdd` | the same, plus 3–5 stores of the new tail |
| Extra ring entries | — | none |
| Extra syscalls | `GetWindowThreadProcessId`, `GetModuleHandleExW`, `GetTickCount64` per call | the same |

The added work is a handful of loads/stores against a post-path that already
takes hundreds of nanoseconds, so it stays below a percent of the record. Calls
outside the pinned list (§4) pay only for zeroing the new tail — three stores
that can be folded into the existing entry initialisation.

Fault safety. The pre-read touches only pointers the API contract declares
writable (`_Out_` / `_Inout_`): if such a pointer were invalid, the original call
would fault on its own write, so the pre-read adds no new fault class. Rules:

- null-check first, skip the read and leave the "valid" flag clear;
- never dereference handles — `HTHEME`, `HRGN`, `HFONT` are recorded as handles;
- copy at most 16 bytes (two slots), i.e. a `COLORREF`, an `HDC`, or a `RECT`;
  for larger structures copy only the documented leading fields (`TEXTMETRICW`
  → `tmHeight`) and let the card name them as such;
- no `__try/__except`: it would force the detour into MSVC's SEH-restricted
  form for a case the API itself cannot survive either.

## 4. Which APIs: a fixed list, not all of them

The probe attaches 74 detours (`AttachOne`, `ApiProbe.cpp:1683`–`1760`). Eight of
them have a parameter the studio either cannot interpret or cannot see at all;
three of those both write into a caller buffer **and** have a slot that already
holds what they wrote, so they are the only ones where a before/after pair is
possible without inventing more storage. Recording before/after for every API
would mean describing the full parameter grammar of 74 Win32 functions (types,
sizes, in/out, optionality) — a marshalling layer, per-call cost for data nobody
displays, and a much larger fault surface.

**Decision: a hard-coded list, declared once in one table.** Stage A moves the
description of these APIs into `GlassUIStudio/Services/TraceParamSpec.cs`:

```csharp
new("GetThemeColor", argc: 5,
    Param("hTheme",  Kind.Handle, From.None),      // recorded as a handle, or omitted
    Param("iPartId", Kind.Dec,    From.Part),
    Param("iStateId",Kind.Dec,    From.State),
    Param("iPropId", Kind.ThemeProp, From.Arg0),
    Param("pColor",  Kind.ColorRef,  From.Pre0 | From.Color, written: true))
```

Both consumers read it: `FormatTraceLogApi` (one log line) and
`BuildCallParamRows` (the card). The existing switch stays as the fallback for
the APIs outside the table, so this is additive and cannot drift for the APIs we touch.

The pinned list and the slots each one needs:

| API | Missing today | Before value | Slots |
|---|---|---|---|
| `GetThemeColor` | `iPropId`, colour passed in | `*pColor` at entry | `arg0` (iPropId), `pre0` — shipped |
| `GetBoundsRect` | nothing wrong, but only the written RECT | caller's `RECT` (previous bounds) | `pre0`+`pre1` — shipped |
| `BeginPaint` | `PAINTSTRUCT` mostly dropped | `lpPaint` at entry | `pre0`+`pre1` (rcPaint) — shipped |
| `GetObjectW` | nothing of what the call wrote | first 8 bytes of `pv` | needs a post-value slot first |
| `GetTextMetricsW` | the whole `TEXTMETRICW` is dropped (`LPTEXTMETRICW` unused, `ApiProbe.cpp:1418`) | `tmHeight` | needs a post-value slot first |
| `GetClipRgn`, `GetRandomRgn` | only the region handle | region *contents* are not readable | none — keep the handle |
| `GetDeviceCaps`, `SelectObject` | index / old object | return value only | none |

`GetObjectW` and `GetTextMetricsW` prove the rule that a before-value is only
worth its bytes when the ring already stores the after-value: neither producer
copies the buffer those calls fill, so a `was …` suffix would have nothing to
compare against. They get a post-value slot before a pre-slot (Stage C).
`GetClipRgn`/`GetRandomRgn`/`GetDeviceCaps`/`SelectObject` stay in the table (so
their card is complete) but take no before/after slot.

An opt-in per API is possible later (Stage D) without touching the format: the
API tree already has a checkbox per API and `CheckedApiFilterIds` already ships
that filter to the probe, so "capture before values for this API" can reuse it.

## 5. Storage: 24 more bytes per entry

`GlassPatchSessionTraceEntry` (`GlassShared/include/GlassPatchSession.h:150`) is
624 bytes, fully used. The before-values need a small fixed tail:

| Offset | Field | Meaning |
|---|---|---|
| 624 | `UINT64 pre0` | before-call copy #0, packing per API (colour, four ints of a RECT packed two per slot, …) |
| 632 | `UINT64 pre1` | before-call copy #1 |
| 640 | `LONG arg0` | one argument the record has no room for today (currently `GetThemeColor`'s `iPropId`) |
| 644 | `DWORD preFlags` | bit0 `pre0` valid, bit1 `pre1` valid, bit2 `arg0` valid |
| 648 | `wchar_t themeClass[32]` | class of the call's `hTheme`, captured by the probe (v7) |
| — | **712** | current entry size |

Shipped as designed:

- `kGlassPatchSessionVersion` 5 → 6, `PatchSessionClient.Version` 5 → 6,
  `TraceEntrySize` 624 → 648, `TraceDbgOffset`/`SectionSize` follow the constant.
  The studio and the probe ship together, and both already refuse a mismatched
  version, so an old core with a new studio simply reports the version error it
  reports today.
- Shared section: 16384 × 648 = 10.6 MB instead of 10.2 MB (+384 KB). The ring is
  a hand-over buffer, not storage, so capacity stays 16384.
- Live reader: it copies contiguous runs, so the copy grows by 3.8% — no
  per-entry overhead, no new poll.
- Saved traces: `.trace` body record 120 → 144 bytes (Version 1 → 2). The reader
  accepts both (`RecordSize` becomes version-dependent); a v1 file opens with no
  before column, and saved v1 files stay valid. A 300 000-entry custom trace
  grows by about 7 MB.

### 5a. The theme class (v7)

`HTHEME` is a process-local pointer into uxtheme's theme data; nothing about it
can be read from the studio's process, and no documented API maps a handle back
to its class. uxtheme does export `GetThemeClass(HTHEME, LPWSTR, int)` as ordinal
`#74`, and Glass already calls it everywhere through
`Shared::ThemeHelper::GetThemeClass` (`GlassShared/src/ThemeHelper.cpp`) — every
theme interception in `GlassCore/src/Hooks` resolves the class of the handle it
was given that way, so `OkButton;Button` reports the `Button` uxtheme actually
resolved. The probe uses that same helper; it does not resolve the ordinal a
second time.

- The probe resolves the class in the five theme detours and stores it in the
  record, so it needs no second channel: the class is written into the trace at
  capture time and travels with the call into the live view, the saved trace and
  the `Before` rebuild.
- The handle itself goes into the existing `objectHandle` slot (it was unused by
  theme calls), so only the 64-byte class buffer is new: entry 648 → 712 bytes,
  session version 7, shared section 16384 × 712 = 11.7 MB (+1 MB).
- `.trace` body version 3: one more string index per record (144 → 148 bytes).
  A v2 file loads with the class empty, a v1 file as before.
- The call is guarded the way the rest of `GlassCore` guards it: an
  `__try`/`__except` wrapper (`ListBoxHooks` gained it after a real access
  violation), a non-null handle, and only while the trace is recording. A handle
  the helper rejects leaves the slot empty and the row reads `class —`; the probe
  never takes the target process down for a diagnostic string.
- Hooking `OpenThemeData` instead was rejected: it only sees handles opened
  *after* the probe starts, and a target window has almost always been painted
  with its themes already open, so the row would read `class —` in the common
  case. Reading uxtheme's internal theme structure was rejected as undocumented
  memory layout. Deriving the class from the window class or from the part
  numbers was rejected as a guess the card must not make.

Rejected alternatives:

- **A side ring of "param events"** keyed by record sequence — no per-entry
  growth, but it needs a second allocation, a second wrap rule and a join in the
  studio and in the file. Not worth 384 KB.
- **Two ring entries per call** (a "before" entry and an "after" entry) — doubles
  ring traffic and breaks the post-order numbering that the tree depends on.
- **Flipping the meaning of the existing slots** (arguments before, out-values in
  new fields) — that would rewrite the interpretation of all 74 APIs and every
  saved trace for no extra information.

## 6. UI: one value column, plus a before/after switch

Two permanent columns (`Before | After`) are rejected: the card is
`140 | 1 | *` wide (`MainWindow.xaml:1060`), most rows are identical in both
columns, and the table already has a horizontal scrollbar for long values.
Doubling it would cost width everywhere to serve four rows per call.

Shipped shape, keeping the current table:

- The **Value** column keeps the post-call value — that is what a user reads off a
  draw call.
- A row whose before-value exists **and differs** gets a dimmed suffix, e.g.
  `0x00FFFFFF` + `was 0x0`. Identical values stay clean.
- The card header (after `Parameter | Value`) carries a `Before` toggle that
  swaps the whole value column to the arguments as they arrived and flips the
  suffix to `now …`. The `Value` caption does not change: the button already says
  which side is shown, and a longer caption wrapped the header onto a second line.
  The mode survives selecting another call and never touches the trace: rows are
  rebuilt from the selected entry.
- A declared parameter that is zero is shown as `0` instead of being dropped
  (§1.1). That is the actual fix for the reported symptom and it applies to the
  pinned list only; the rest of the catalog keeps the compact rule.
- Whether an out-parameter was written at all is decided by the call's **HRESULT**,
  not by the value left behind. A failed theme lookup leaves the caller's buffer
  untouched, so its bytes are shown with a `not written` marker and **no colour
  swatch** — `0x0` is a real black only when the call succeeded. The `return` row
  gains a `status` child (`E_PROP_ID_UNSUPPORTED` for `0x80070490`) so the reason
  is on screen, not in a header file.
- The **log line** stays one line and shows the post-call values, in signature
  order and with zeros kept: `GetThemeColor (5, 1, 3803, 0xFFFFFF)`. A lookup that
  wrote nothing falls back to the value that was already in the buffer. The theme
  draws follow the same rule for their `part/state` pair: `DrawThemeBackground`
  and `DrawThemeText` lay out their own arguments instead of leaving the pair to
  the shared tail, so a class-level call keeps them at `0`.
- **Numbers in the list and the table, names on the expansion.** Every parameter
  row and every log-line argument is the value the call received — a number, a
  handle or colour as `0x…` — with text the only exception. A value with a known
  constant meaning carries its name one level down, as the row's expansion:
  `return` → `HRESULT S_OK` / `BOOL TRUE`, `rop` → `rop SRCCOPY`, `nIndex` →
  `index COLOR_SCROLLBAR`, `mode` → `mode TRANSPARENT`, `iStyle` → `style PS_SOLID`,
  `iPropId` → `hex 0xEDB`, `fnObject` → `index WHITE_BRUSH` + `type OBJ_BRUSH`.
  Constants covered: HRESULT, `BOOL`, region ops (including `CreateRectRgn`),
  `GetObjectType`'s `OBJ_*`, `GetObjectW`'s 0, `SetBkMode`, `GetLayout`,
  `SetTextAlign`'s `TA_*`, `DCB_*`, `HGDI_ERROR`, `CLR_INVALID`, pen/brush/hatch
  styles, font charsets, `GetSysColor`/`GetStockObject` indices. `NAME (number)`
  survives nowhere, and an unknown value expands into nothing — the card does not
  guess.
- **The colours of the values come from one scheme** (`Services/ParamPalette.cs`):
  a text value — including the theme class on the `hTheme` expansion — is
  saturated orange in the list and in the table, a constant name is burgundy, and
  a number keeps the ordinary secondary text colour. Rows declare a role and
  never a colour, so the palette is the single file to edit when the scheme grows.
- **A colour value expands into a filled rectangle.** `crColor`, `color` and
  `pColor` rows add one child whose value is empty and whose colour is the
  COLORREF: the table draws it as a filled `Border` wide enough to read the
  colour. The patch follows the `not written` rule above, so a failed lookup gets
  no patch, not a black one.

`GetThemeColor` once Stage C adds the property name:

```
hTheme      —                      (process-scoped handle, not stored)
iPartId     5
iStateId    1
iPropId     3803
pColor      0x00FFFFFF  was 0x000000
return      0x0
```

with the expansions `hex 0xEDB` under `iPropId`, a filled colour rectangle under
`pColor`, and `HRESULT S_OK` under `return`.

## 7. Stages

- **Stage A — studio only, no format change.** Declared parameters are no longer
  zero-suppressed (shipped: `DecAll` for the theme part/state rows, and
  `GetThemeColor` keeps them in its log line); the card then shows the three
  parameters the ring does have. Still to do in this stage: `TraceParamSpec` for
  the pinned list, so the log line and the card read one table instead of two
  switches, and the `TMT_*`/part names stay keyed to the slot mapping. No native
  change, no version bump.
- **Stage B — ring and file (shipped).** Entry 648 bytes, session version 6,
  `.trace` v2 (writer v2, reader v1+v2), `Prefetched` + `PackPair` in the probe,
  pre-capture in three detours (`GetThemeColor`, `GetBoundsRect`, `BeginPaint`),
  studio decode, `arg0` for `iPropId`, `was …` suffix in the card
  (`Trace_CallParamWasFormat` in both `.resw`).
- **Stage C — names and the toggle (partly shipped).** The `Before` toggle, the
  `not written` rule and the HRESULT status child are in. Still to do: `TMT_*`
  names for `iPropId` (a small table of the ids GlassCore already references:
  `TMT_FILLCOLOR`, `TMT_TEXTCOLOR`, `TMT_BORDERCOLOR`, `TMT_COMPOSITED`,
  `TMT_CONTENTMARGINS`, …), named part/state for the theme APIs, and the
  post-value slots that `GetObjectW` / `GetTextMetricsW` need before they can have
  a before-value at all.
- **Stage C2 — the theme handle (shipped).** `hTheme` row with its `class`
  expansion in the card and in the log line, resolved by the probe through
  uxtheme's `#74`; entry 712 bytes, session version 7, `.trace` body version 3.
- **Stage D — optional, per API.** A "record arguments" checkbox on an API tree
  node reusing `CheckedApiFilterIds`, for an API that is not on the fixed list.

## 8. Open decisions

1. **Fixed list vs every API.** Recommended: the fixed list in §4, with the
   opt-in of Stage D later. Every API would need a parameter grammar and would
   pay per-call cost for values nobody displays.
2. **Two columns vs one column plus a toggle.** Settled: one column plus the
   `Before` toggle and the `was …` / `now …` suffix (§6).
3. **`arg0` slot for `iPropId`.** Recommended: yes — without it `GetThemeColor`
   cannot be interpreted at all. The alternative is to keep showing the raw
   property number from a spare slot of another field, which only moves the
   problem.
4. **`hTheme`.** Settled: the card shows the row with the handle and the class
   (§5a). The earlier recommendation — no row at all, because a theme handle is
   meaningless outside its process — left the most important argument of a theme
   call invisible; the class is what makes the handle readable, so the probe
   resolves it at the call site and the record carries it. When the export is
   missing the row still appears and the expansion reads `class —`.
5. **What to do when the API fails without writing** (`pColor` untouched,
   `SUCCEEDED` false). Settled: show the buffer bytes with a `not written` marker
   and no swatch, and name the HRESULT on the `return` row — a zero value there is
   not a black colour.

## 9. Verification

Portable, no .NET toolchain:

- `GlassSetup/tests/studio_trace_params_mock.py` (shipped with Stage A, 59
  checks): the card and log-line models for a `(0, 0, failed)` theme call, the
  source pins that keep them positional, the entry layout (offset of every field
  against `DecodeTraceEntry`'s reads, 624 bytes with its padding) and the plan's
  own arithmetic (624 + 24 = 648). Stage B grows it with the decode of the tail,
  the `.trace` v2 round-trip and a v1 file still loading; Stage C with the
  `TraceParamSpec` table covering every API in §4.
- Pin updates in the existing mocks: `glass_patch_contract.py:414`
  (`TraceEntrySize = 624`), `studio_projects_contract.py:224`
  (`RecordSize = 120`), the comment in `studio_notices_mock.py:545`.
- Doc pins: `ProjectFormat.md` §3 record size, `TraceAnalysisPipeline.md` ring
  layout, `StudioUi.md` API call card, English only
  (`contributing/check_documentation.py`).
- Windows checklist (Stage B): open a themed target, pick a `GetThemeColor` row,
  expect five parameter rows plus `return`; pick a `GetBoundsRect` row and flip
  `Before | After`.

## 10. Not in scope

- Recording whole structures (`TEXTMETRICW`, `LOGFONTW`, `PAINTSTRUCT`) — only the
  documented leading fields fit in two slots.
- Reading memory the API does not write (caller strings, region contents, theme
  handles).
- Any change to session pairing, post-order numbering or tree building.
- The patch constructor and the platform-side painters.
