# GlassUIStudio trace analysis pipeline

- **Status:** implemented in the current Studio code; Windows runtime validation is still required.
- **Date:** 2026-12-23
- **Branch:** `arena/de88d04e-glassplatform`

## Purpose and invariants

Trace capture and call-list construction previously spent several seconds in the
Studio UI path. The required pipeline is:

1. Repaint the investigated element and collect trace records.
2. Quickly copy the call ring to an in-memory snapshot.
3. Stop the probe or platform trace session.
4. Analyze the snapshot on a worker thread.
5. Build the call-list projection on a worker thread.
6. Apply only the native/UI portion on the Studio UI thread.

The busy shroud must remain visible during both capture and list projection. It
must contain a centered spinner, a progress bar, and the localized analysis
status. The Russian UI literal is `Выполняется анализ...`.

The following invariants are part of the procedure, not optional optimizations:

- Heavy module resolution, grouping, and plain projection work must not run on
  the UI thread.
- Native `TreeView`/`TreeViewNode` creation and visual-tree access must remain on
  the UI thread.
- Resource strings, column widths, and culture needed by the worker are captured
  on the UI thread first. The worker must not call `T`, `F`, or unsynchronized
  `StudioResources` lookups.
- API row numbers remain `RawIndex + 1`; they are not visible-row ordinals.
- Anomaly markers are presented immediately after the API text, rather than in
  a far-right row column; this presentation change does not alter tree order.
- Visible striping is independent of raw API numbering.
- The selected API row has an additional purple border using
  `WindowNode.SelectedHighlightBrush`. It is an overlay, not a replacement for
  stripe parity or session background colors. Selecting another row, changing
  tabs, unloading a tree, or replacing a capture clears the old highlight.
- Session row fills are one translucent color per kind: Paint (`BeginPaint`)
  blue, GetDC (`GetDC`/`GetDCEx`) magenta-rose, CompatDC amber. Green is
  deliberately not used for any session kind.
- The first token of a row's API text is the handle argument the entry
  actually carries: HWND for window-first APIs, HDC for DC calls, both for
  `ReleaseDC`, and neither for DC-less APIs whose `Hwnd`/`Hdc` fields are
  producer-assigned owner/session context. Sign-extended 32-bit handles are
  shown without the leading `0xFFFFFFFF`.
- The existing `TreeView` parent/child order and `RawIndex + 1` row numbers are
  presentation invariants for this work; no flat-list conversion, sibling sort,
  post-order presentation redesign, managed raw-order rewrite, or visible-row
  renumbering is part of the nesting fix. Native producers emit post-order
  records at capture time; Studio retains its existing stable `Tick64` snapshot
  ordering and applies no new raw-order rewrite.
- Expand/collapse and striping must not clear `Rows`, call
  `RebuildTraceLogRows`, or rebuild `RootNodes`/the whole tree.
- A separate background `Grid` is one possible implementation, not a mandatory
  architecture. Updating only affected properties/background elements is also
  acceptable.

## Required procedure

### 1. Busy state and capture

`RunTraceAsync` sets `_traceAnalysisRunning`, shows `TraceAnalysisOverlay`, and
yields once so the spinner can render before native work. The overlay uses
`Canvas.ZIndex` (the WinUI/UWP attached property), not the WPF `Panel.ZIndex`.

Both the normal trace path and AutoPreview trace path use the same nested
overlay scope. `ShowTraceAnalysisOverlay`/`HideTraceAnalysisOverlay` use
`_traceAnalysisOverlayDepth`; `try/finally` is required so an exception cannot
leave the window blocked. AutoPreview also has an exception handler for trace
failures. Progress variables that call `Report` directly must be typed as
`IProgress<double>`; `Progress<T>.Report` is an explicit interface implementation.

The existing start/repaint/wait behavior is retained:

- Probe-only mode uses `ProbeTraceClient.TraceAsync` and `TraceCore` on its
  existing worker wrapper.
- Platform mode uses `RunSessionTraceAsync` and the `PatchSessionClient` session
  channel.
- AutoPreview uses the session channel when available and the probe-only path
  only when platform tracing is unavailable.

### 2. Snapshot before stop

After recording is disabled, `CaptureTraceSnapshot` runs on a worker. It does
not perform Toolhelp module resolution.

`CaptureTraceSnapshotCore` copies the complete ring into one `byte[]` and decodes
entries from that buffer. This replaces per-field `Marshal.Copy` reads and keeps
the snapshot step short. The snapshot retains raw fields, caller base addresses,
and debug values. Native `reserved0` (the caller offset) is decoded at byte
offset `+64`; offset `+60` belongs to the upper half of `callerModuleBase`.

`CaptureTraceSnapshot` validates the native cursor invariant. Native `Record`
increments `traceHead` before filling an entry and increments `traceCount` at
the end. A stable ring has equal cursors. The public method retries the short
copy up to 100 iterations with 1 ms sleeps and returns only when the cursors
are equal and unchanged before/after the copy. If no stable snapshot is obtained,
it throws `InvalidOperationException` rather than analyzing a partial entry.

The shared ring holds 16384 entries of 712 bytes (the native and managed
constants must stay in sync; `GlassPatchSessionTraceEntry` gained a 24-byte
"before the call" tail in session version 6 and the 64-byte theme class in
version 7 — see [ApiTraceParamsPlan.md](ApiTraceParamsPlan.md)). A root-window repaint can emit more than the former 4096 entries; a
7272-record capture overwrote its opening `BeginPaint`, leaving an unmatched
`EndPaint` and no sessions. The larger ring preserves that opener. If `Total`
still exceeds the capacity, the snapshot is necessarily
truncated and `PatchSessionClient` logs
`session trace ring overflow`; an unmatched closer in that case must not be
interpreted as a native or managed session-pairing failure.

### 3a. Live reader of a manual capture

A manual capture does not wait for the stop: `TraceRingReader` drains the same
16384-slot ring while the target writes into it, and the studio keeps the records
in its own list. The ring is a hand-over buffer between the target and the
studio, not storage, so the two numbers are different things: the ring holds
16384 entries at a time, while the "Trace" setting (up to 999 900 records) is the
threshold at which the studio stops the capture. Selecting 300 000 records
therefore does not enlarge the ring — it only says how many records the session
collects.

The reader keeps up or the ring wraps. Native recording never waits for a reader:
an entry that is overwritten before it was copied is gone. The reader therefore
copies the needed range in at most two contiguous `Marshal.Copy` calls (the slots
are contiguous, so a range is one run up to the end of the ring plus one run from
its start) instead of a 712-byte copy per entry, and polls every 15 ms when
there is nothing to read while pumping without a pause when it has fallen behind.

If the reader is still more than 16384 entries behind, the oldest records have
been overwritten. The reported gap is not the record limit: it is the number of
entries the ring wrapped past the reader, and it is accumulated into
`_customLostRecords` for the notice, which states how many records were lost. The
capture then stops the same way a manual stop does — the probe is deactivated,
the collected trace stays — because a trace with an invisible hole is worse than
a stopped one. A capture that stops long before the configured threshold has not
hit the limit: it lost the race against the writer, and the notice now says so
with the numbers.

There is no automatic snapshot JSON export on the capture path. The
user-invoked "Export to file" item in the trace list context menu opens
a save dialog and writes the current analyzed trace as JSON through
`TraceJsonExporter`: a `GlassPlatform.Trace` v1 header (export time,
studio/target pid, target hwnd/class), the analyzed `Entries` in
snapshot order, and the `Threads[].Rows` projection rows referencing
them by `RawIndex`.

The initial snapshot is taken **before** the stop command, as required. After
the stop, callers compare `Head`/`Total` with the current cursors and recapture
if they differ or if the snapshot was taken during an in-flight record.

### 3. Stop and analysis

- Probe-only: `StopProbe` is called after the initial snapshot. Configured probe
  unload remains in the worker path. `AnalyzeTraceSnapshot` then runs on that
  worker.
- Platform session: `StopTraceWithResultAsync` is called after the initial
  snapshot, followed by the stability check/recapture and worker analysis.
  `StopTrace` historically only clears `traceEnabled`; it is not a complete
  native detour drain. The cursor checks are therefore required, and Windows
  validation remains mandatory.
- AutoPreview follows the same snapshot/stop/recapture/analyze order.

`AnalyzeTraceSnapshot` resolves modules once, preserves API grouping and
caller/sample/handled data, and returns raw rows with stable `Tick64` ordering.
It does not perform a second independent ring read.

Both native producers now use the same post-order depth contract. `ApiProbe`
already records after the original API; `PaintTrace` captures ordinary GDI
details at hook entry and emits them from a deferred guard after the original
returns. Session openers and closers also record after the original. A pending
HWND owner around original `BeginPaint`/`GetDC` keeps nested calls from being
dropped before the returned HDC is pushed. All PaintTrace session and ordinary
DC records now carry their HDC, and both producers write `CallDepth` in the
existing `reserved1` metadata without changing the 88-byte entry layout.

Each native thread-local session stack stores `(HDC, kind, CallDepth)`. Equal
depth with the same HDC/kind is stale HDC reuse and is evicted; different depths
are retained because post-order recording can insert an inner opener before its
outer opener. A closer first matches the opener at its own depth. A single
matching candidate is also safe across detour depths; multiple candidates
without an exact depth remain active and are reported as anomalies instead of
being guessed. `EndPaint`, `ReleaseDC`, and `DeleteDC` use their corresponding
session kind, so a different kind with the same numeric HDC is not closed.

The managed session pass mirrors that pairing rule with a stack for each
`(ThreadId, Hdc, kind)` key. Closing a session removes only that entry; later
sessions on the thread remain active and retain their relative order. For
current depth-aware records, an exact active HDC match selects the ordinary
call's session before the native top-session flag is considered. The flag can
describe a stale CompatDC and is only a tie breaker between sessions with the
same HDC. If the ring does not retain an opener for the call's HDC and no
active session was selected, the post-order API parent supplies the session
context; an API parent is retained for an ordinary row only when it
represents that same session. A forward-selected session is replaced by the
API parent's session only on an exact HDC match with the API parent, so a
later depth-0 sibling cannot steal a DC-less call from the session selected
by its native hints. A CompatDC
opener without an API parent can use the active session with the same native
owner, while a new outer Paint/GetDC opener cannot inherit a CompatDC branch.
An opener's tree parent is its forward-selected parent session, not
automatically its post-order API parent: the reverse depth stack grafts
every depth>=1 block onto the next shallower record, which placed a complete
independent `GetDCEx`/`ReleaseDC` block (own returned HDCs, closed before
the `BeginPaint` record) inside the later `BeginPaint`/`EndPaint` session.
By factual per-thread sequence, HWND-arg Paint/GetDC openers are sibling
sessions of the sessions around them — a complete `GetDCEx` block between
calls of an earlier `GetDCEx` session that merely still holds its DC is a
sibling root, not a sub-session — while a CompatDC opener stays nested
under the session whose DC created it. Only a same-kind HWND-arg session
with the same HDC (a post-order inner/outer pair) keeps the forward
parent link.
The API parent is kept for an opener only with positive evidence of true
post-order nesting: it resolves to the opener's parent session, the forward
pass recorded it as a child of this opener (outer opener emitted after the
inner one), or it is an opener with the same HDC and session kind.
Entries without call depth or native owner context retain the legacy
stale-opener, HDC and last-matching fallbacks. This is not `SessionId`-based
grouping and does not rewrite the captured ring in managed code. An outer
`EndPaint` therefore does not invalidate a nested CompatDC session before its
own `DeleteDC`, and nested `BeginPaint` sessions with the same HDC remain
paired independently, including calls made while the original `BeginPaint`
executes.

### 4. Background projection and UI application

`RefreshTraceLog` captures `TraceLogBuildOptions` on the UI thread. The options
contain column widths, localized header/anomaly strings, `CultureInfo`, and one
`TraceLogTimeAnchor` pair (`DateTime.UtcNow` and `Environment.TickCount64`).
`BuildTraceLogProjection` then runs through `Task.Run` and constructs plain
models without accessing `TraceThreads`, `TraceThreadTabView`, visual trees, or
native tree nodes. Every row and the details table use that same anchor to
convert `eventTick` as `anchor.UtcNow + (eventTick - anchor.TickCount64)` before
local-time formatting. This keeps equal ticks equal and preserves ascending
native-time order without treating uptime as an epoch value.

`ApplyTraceLogProjection` runs on the UI continuation. It replaces
`TraceThreads`, creates native nodes/layout, and updates the visible UI. The
progress bar has explicit projection stages before worker construction and
before UI application.

## Rejected approaches and known failures

- Do not return to the old synchronous `ReadTrace` + `ReadTraceRaw` sequence for
  the main capture path. It performed independent ring reads/module snapshots
  and kept the expensive work in the UI path.
- Do not treat a snapshot taken while a detour is still writing as authoritative.
  Cursor validation and recapture are required; this is especially important
  because platform `StopTrace` does not drain all detours.
- Do not use `Rows.Clear`, `RebuildTraceLogRows`, or a full `RootNodes` rebuild
  for expander/striping synchronization. Those operations are only acceptable
  for a new raw capture, not for expand/collapse.
- Do not introduce a blanket sort or tree rewrite before the actual ring order
  and `Record` placement have been verified.
- Do not subtract native uptime directly from `DateTime.UtcNow`; use the shared
  wall-clock/uptime anchor described above.
- Do not remove later active sessions when an outer session closes; native
  `PopSession` removes only the matching HDC/kind entry.
- Do not introduce `SessionId`-based grouping or a blanket tree/order rewrite to
  solve nested `BeginPaint`; use the existing detour depth and preserve the raw
  ring and the established `TreeView` presentation.
- Do not treat the native top-session GetDC/CompatDC flag as the primary session
  identity. It can describe a stale deeper session after that DC was closed;
  exact HDC ownership and same-session API ancestry are the projection evidence.
- The previous `Engine::IsActive()` guard alone was not proof that the native
  unload crash is fixed; the consolidated two-stage stop/quiescence/log-worker
  gates above are the fix candidates. Native unload/crash validation on
  Windows remains a separate required task.
- Do not retry the rejected partial-pin fallback through repeated
  `ProbeUnload`/`FreeLibraryAndExitThread`: it can remove the pin and leave a
  stale module handle.
- `PaintTrace::UpdateAllThreads()` can skip `OpenThread` failures and is limited
  to 512 thread IDs. This is a lead, not a proven fix.
- The portable `g++` attempt stopped at `fatal error: windows.h: No such file or
  directory`; it is not a Windows build.
- The known `test_crash_guard_native_contract.py` failure
  `test_reentry_guard_is_per_thread_and_precedes_diagnostics` remains separate:
  `GlassCompat/src/CrashGuard.cpp` has a process-wide declaration where that
  test expects `thread_local`. GlassCompat was not modified by this trace work.

## Verification matrix

### Checks completed in the Linux sandbox

- `python3 GlassSetup/tests/glass_patch_contract.py` — passed; the executable
  validator was skipped because no built Studio executable is available.
- `python3 GlassSetup/tests/trace_nested_sessions_mock.py` — passed; covers
  nested `BeginPaint` with different/same HDC, calls inside the original
  `BeginPaint`, cross-ordered closers, existing Paint/CompatDC sessions, exact
  HDC versus stale native-kind flags, owner-scoped CompatDC openers, unknown
  HDC before a later post-order opener, session-first opener parenting for
  independent `GetDCEx` blocks preceding a `BeginPaint` record (including
  pre-opener paint-DC calls and DC-less compat calls), API parents,
  native/managed pairing,
  unmatched closers, unclosed openers, legacy depth fallback, and ring-overflow
  fixtures (3085 writes against 512/16384 slots and 7272 writes against
  4096/16384 slots). They show a smaller ring losing the opener while the
  16384-slot ring retains and pairs it. This is a portable model
  check, not a Windows runtime test.
- Portable session-pairing and shared-anchor regression model — passed; this is
  a model check, not a Windows runtime test.
- Tree-sitter C# parsing for `MainWindow.xaml.cs`, `ProbeTraceClient.cs`,
  `PatchSessionClient.cs` — passed.
- XAML and RESW XML parsing — passed.
- `git diff --check` — passed.
- `python3 contributing/check_documentation.py` — passed with 0 findings;
  manual English review is still required.

### Not completed here

- Windows C++/C#/WinUI compilation and interactive Windows acceptance.
- A Windows capture with nested `BeginPaint` calls (including reused HDC), real
  `EndPaint` ordering, and visual verification of the selected-row border and
  tab/selection cleanup. Portable models do not prove native reentrancy behavior.
- A fresh raw capture after the nested `BeginPaint`/`PaintTrace` changes,
  including validation of real `reserved0` values and the exported
  `CaptureTick64` anchor.
- x64/x86 probe and platform-session tracing, descendant/cross-thread capture,
  a fresh Windows ring-wraparound capture, and actual performance timing. The
  portable overflow fixture does not replace that native validation.
- Expand/collapse and striping behavior against real WinUI containers.
- Overlay behavior during capture/analysis/projection and exact localized text
  in the running application.
- Native stop/unload and the separate native crash scenario.
- Full-PR documentation-language gate: the pre-existing Russian plan and HTML
  preview contain Cyrillic prose and produce findings; they were not bulk-
  translated in this task.

Windows validation must cover both probe-only and platform-session paths,
including stop/unload, ring wraparound, expand/collapse without a full rebuild,
and the busy overlay throughout the complete operation.

## Relevant files

- `GlassUIStudio/MainWindow.xaml` — busy overlay controls.
- `GlassUIStudio/MainWindow.xaml.cs` — capture orchestration, worker projection,
  UI application, progress, and AutoPreview integration.
- `GlassUIStudio/Services/PatchSessionClient.cs` — snapshot and analysis APIs.
- Snapshot JSON diagnostics (`TraceSnapshotDiagnostics`, removed) — the
  temporary raw JSON export was cancelled entirely; the pattern is
  documented in `StudioUi.md` ("Trace log order") for possible restoration.
- `GlassUIStudio/Services/ProbeTraceClient.cs` — snapshot/analysis records,
  the shared trace time anchor, and the probe-only worker pipeline.
- `GlassCore/src/Hooks/ApiProbe.cpp` and `GlassCore/src/Hooks/PaintTrace.cpp` —
  post-order depth capture, pending owners, and native session pairing.
- `GlassShared/include/GlassPatchSession.h` — shared 88-byte trace metadata
  contract for depth and HDC.
- `GlassUIStudio/Strings/ru-RU/Resources.resw` and
  `GlassUIStudio/Strings/en-US/Resources.resw` — analysis status resources.
- `GlassSetup/tests/glass_patch_contract.py` — source/layout contracts and new
  pipeline/overlay checks.
- `GlassSetup/tests/trace_nested_sessions_mock.py` — portable native/managed
  nested-session and anomaly regression model.
