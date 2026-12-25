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

For temporary raw-order and session diagnosis, every stable snapshot is also
written as JSON to `%LOCALAPPDATA%\GlassPlatform\Logs\TraceSnapshots`. The file
contains the capture UTC time, capture uptime (`CaptureTick64`), target PID, and
the complete `TraceSnapshot`: `Entries`, `DebugValues`, `Head`, and `Total`. The
entry array retains logical
ring order and every `TraceRawEntry` field before module resolution and Tick64
sorting. Export is best-effort; an I/O or serialization failure only writes a
Studio warning and does not fail the trace. Each stable capture, including a
recapture, gets a separate file. This diagnostic JSON export is separate from
LogViewer's Windows process-minidump command and is intended to be removed
after the raw-order investigation.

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

The managed session pass mirrors native `PopSession`: closing a session removes
only the matching `(ThreadId, Hdc, kind)` entry. Later sessions on that thread
remain active and retain their relative order, so an outer `EndPaint` does not
invalidate a nested CompatDC session before its own `DeleteDC`.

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
  `PopSession` removes only the matching HDC entry.
- The previous `Engine::IsActive()` guard is not proof that the native unload
  crash is fixed. Native unload/crash validation is a separate required task.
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
- Portable session-pairing and shared-anchor regression model — passed; this is
  a model check, not a Windows runtime test.
- Tree-sitter C# parsing for `MainWindow.xaml.cs`, `ProbeTraceClient.cs`,
  `PatchSessionClient.cs`, and `TraceSnapshotDiagnostics.cs` — passed.
- XAML and RESW XML parsing — passed.
- `git diff --check` — passed.
- `python3 contributing/check_documentation.py` — passed with 0 findings;
  manual English review is still required.

### Not completed here

- Windows C#/WinUI compilation and interactive Windows acceptance.
- A new raw capture after the `CallerOffset` correction, including validation of
  real `reserved0` values and the exported `CaptureTick64` anchor.
- x64/x86 probe and platform-session tracing, descendant/cross-thread capture,
  ring wraparound, and actual performance timing.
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
- `GlassUIStudio/Services/TraceSnapshotDiagnostics.cs` — temporary best-effort
  raw JSON export for order/session diagnosis.
- `GlassUIStudio/Services/ProbeTraceClient.cs` — snapshot/analysis records,
  the shared trace time anchor, and the probe-only worker pipeline.
- `GlassUIStudio/Strings/ru-RU/Resources.resw` and
  `GlassUIStudio/Strings/en-US/Resources.resw` — analysis status resources.
- `GlassSetup/tests/glass_patch_contract.py` — source/layout contracts and new
  pipeline/overlay checks.
