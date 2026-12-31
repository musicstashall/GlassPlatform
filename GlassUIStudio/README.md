# Glass UI Studio

Experimental WinUI 3 shell for inspecting windows and collecting API traces.
The current head can validate `glasspatch/2` files from the command line, but
its patch-authoring UI is not complete: the library/editor commands and the
**Set rule** menu item are placeholders, not a working patch-constructor flow.

## Current shell

- **WinUI 3 application** (`GlassUIStudio.csproj`, .NET 9, Windows App SDK
  2.1.3, self-contained unpackaged output). The window has a window tree, a
  trace area with per-thread tabs, and an inspector. Tree and list items use
  compiled `x:Bind` or plain `ToString()` content rather than WinUI runtime
  `{Binding}` templates.
- **Window placement and settings** — Studio settings live in
  `HKCU\Software\StanislavKa\GlassPlatform\GlassUIStudio`. The settings dialog
  provides language, theme, backdrop, busy-overlay, project-file association and
  probe-hotkey options. Its width keeps the GlassSettings range and its height is
  its own (the tallest page), so it stays centred instead of stretching with the
  window; a short window caps it and the body scrolls. The pages sit under the
  studio's own tab strip, and inactive ones stay in the layout, so switching tabs
  never resizes it.
  Window placement is restored on the next launch; off-screen rectangles are
  ignored.
- **Projects in the ribbon** — **Open** is a split section: the button opens the
  file dialog, the chevron lists the ten most recent projects (`RecentProjects` in
  the studio registry key; a project that no longer exists is dropped and
  reported). **Save** is a split section too: a plain press saves silently into the
  project file that is already open and was saved before, while the chevron offers
  "Save as…"; a project that was never saved asks for a path on the same press.
  Apply stays a stub.
- **Project files association** — the settings dialog can associate `.glassproj`
  with this studio for the current user only (`HKCU\Software\Classes`, ProgID
  `GlassPlatform.StudioProject`, `SHChangeNotify` after the change). No installer
  and no elevation are involved; a foreign association is never touched. Opening a
  project from the shell uses the ordinary command-line path, so a running studio
  takes it over.
- **Workspace leftovers** — each process works in
  `%TEMP%\GlassPlatform\GlassUIStudio\<pid>` and removes its root on close; the
  startup sweep removes the roots of dead (and pid-reused) instances only, keeps
  anything alive, and logs every decision plus a summary.
- **Icons** — `Assets/app.svg` (application: two glass plates with a probe
  crosshair) and `Assets/glassproj.svg` (project files: the same plates with an
  aperture) are built into multi-size `.ico` files by `tools/build-icons.mjs`;
  the base geometry is measured from `GlassSettings/Assets/app.ico`, so the studio
  stays in the family.
- **Localization** — MRT Core resources are available in `Strings/en-US` and
  `Strings/ru-RU`. `--l10n-check` verifies that both bundles load. Product
  localization is separate from the English technical documentation.
- **Probe overlay** — a dedicated message thread owns a non-activating HUD. The
  HUD starts hidden and is shown by the labelled **HUD** toggle in the ribbon;
  its visibility is not persisted, and the switch also owns the global hotkey and
  the input hooks: with the HUD off the studio installs no hooks and registers no
  key, and turning the HUD off ends a running capture. The
  HUD belongs to the user: studios share one owner record (pid, window handle,
  process start time) in the studio registry key and send a registered release
  message into that window with a synchronous `SendMessage`. Ownership moves only
  after the previous holder has cancelled its capture session and answered that
  its mouse and keyboard hooks are gone; a holder that cannot release keeps the
  record and the claimant keeps its HUD off. A record whose process and window are gone owns no hooks, so any
  studio may replace it. The studio that switched the HUD on last keeps it.
  **Aim** mode tracks the HWND under the cursor and locks it on a click;
  **Interact** mode lets the target application receive input. The overlay uses
  an embedded reticle cursor, a layered highlight frame and low-level input
  hooks only where required. Probe state, locking, cancellation and disposal
  restore the cursor and input state. The hooks live on the overlay thread,
  which pumps its own message queue; a hook-independent 35 ms poll timer
  watches hook liveness during Aim (cursor motion without hook events for over
  one second triggers up to three reinstalls) and ESC cancellation never
  depends on window activation. Candidate filtering rejects the desktop shell
  (`Progman`/`WorkerW` ancestors) but never common controls such as
  `SysListView32`/`SysHeader32`, so child windows of a target stay capturable.
  Minimized (iconic) targets are declined by live binding, probe lock and
  capture with a notice instead of exposing parked `−32000` rectangles as
  position. The element card replaces parked live rects with the stored
  project snapshot, `tree.json` reads zero parked entries, and saves never
  persist them (warned in the log).
- **Window tree and inspector** — the tree contains HWND snapshots, not a
  decomposition of non-HWND XAML elements. Hovering shows the ancestor chain;
  locking builds the captured hierarchy. The inspector shows element
  parameters, including class, HWND, size, position, window text, process,
  style and extended style. Live visibility and captured-process availability
  are refreshed independently of the snapshot structure.
- **API tracing** — tracing uses the built-in `ApiProbe` in `GlassCore`, with
  probe-only mode when the platform is absent. The old
  `GlassUIStudio.Probe.dll` agent and its project were removed. Studio records
  API calls, caller modules, arguments and session boundaries in the shared
  trace ring and presents independent tabs for each captured thread.
- **Trace inspection** — the trace view provides session hierarchy, API and
  parameter columns, search, filtering of the API selection tree, horizontal
  scrolling and per-tab JSON export. The API call card follows the selected
  API signature instead of dumping every non-zero ring field. Independent DC
  sessions are kept separate from a later `BeginPaint` session; `GetDC` and
  `GetDCEx` rows use a distinct session color.
- **Project files** — `.glassproj` archives open through the command bar or from
  the command line. A double-click on a project that is already open in another
  live studio instance activates that window and closes the second process
  instead of starting a duplicate session. The per-user `.glassproj` association
  and its settings card exist; the installer entry still does not.
- **Platform control** — the command bar can start or stop GlassPlatform when
  the corresponding `GlassCompat.dll` is available. Probe and platform lifecycle
  operations are guarded against unsafe unload and active-trace states.

The asynchronous capture, snapshot and projection procedure, including its
validation limits, is documented in
[TraceAnalysisPipeline.md](docs/TraceAnalysisPipeline.md). Window-tree and
trace-card behavior is documented in [StudioUi.md](docs/StudioUi.md). The project
archive, the workspace directories and the registry entries are specified in
[ProjectFormat.md](docs/ProjectFormat.md); the manual checklist for one pass on
Windows is [StudioAcceptance.md](docs/StudioAcceptance.md). Several windows of one
target process are designed as window groups in
[WindowGroupsPlan.md](docs/WindowGroupsPlan.md) (stages A and B are implemented;
C-E are still a plan). Before/after parameter values in the API trace are
designed in [ApiTraceParamsPlan.md](docs/ApiTraceParamsPlan.md) (stages A and B
are implemented; C and D are still a plan). Hover stimulation per control type
(button, tree view, list view, header) is designed in
[TraceStimulusPlan.md](docs/TraceStimulusPlan.md): the class table with
pointer-free item queries and the accessibility item rectangle are implemented,
the probe-side item rects (option B) and the manual strategy override are not.

## Native patch engine

The repository also contains native `glasspatch/2` support used by the platform.
This is separate from the unfinished Studio authoring UI:

- Patches are architecture-free and match by exe name only (case-insensitive).
  The host builds a versioned, pointer-free index in shared memory
  (`Local\GlassPatchIndex.{A,B}`); each process copies only its own records once
  in `DoInitialize`. Processes do not read the Enabled directory or watch it
  for changes.
- Temporary patches are written under `%TEMP%` and applied through
  `GlassCompat_PatchApplyTemp`. Accepting or discarding a temporary patch is a
  native patch-store operation; the current Studio command-bar placeholders do
  not implement that flow.
- `GlassCore::PatchProvider` registers paint, post-paint, GetDC and CompatDC
  providers with `PaintDispatcher`. `PatchHookTable` maps supported APIs to
  root or custom hooks, and hooks are enabled only for the applicable session.
  `GlassUIStudio.Probe.dll`, `PatchPaintRuntime` and the old per-architecture
  patch folders are no longer part of this implementation.
- The native hook catalog is `GlassShared/include/GlassPatchApiCatalog.h`.
  Trace-only APIs can be inspected without implying that a patch hook exists;
  only APIs mapped by `PatchHookTable` or the custom-hook table can be applied.

### Patch model

```json
{
  "schema": "glasspatch/2",
  "id": "local.example.custom-button",
  "name": "Example App — CustomButton",
  "scope": "process",
  "process": { "exe": "ExampleApp.exe" },
  "rules": [{
    "match": { "class": "XyzCustomButton" },
    "classify": { "role": "Control", "kind": "Button" },
    "sessions": {
      "paint": [
        { "api": "uxtheme!DrawThemeBackground", "mode": "black",
          "caller": { "module": "ExampleApp.exe", "match": "direct" } }
      ],
      "postpaint": [],
      "getdc": [
        { "api": "user32!DrawTextExW",
          "caller": { "module": "ExampleApp.exe", "match": "direct" } }
      ],
      "compatdc": []
    },
    "origin": "manual",
    "verified": false
  }]
}
```

Schema `glasspatch/2` has no `arch` field. `scope: "all"` uses
`"process": null`. Hooks live in four sessions mirroring `PaintDispatcher`:
`paint`, `postpaint`, `getdc` and `compatdc`. Fill hooks use `mode` values
`black` or `opaqueBrush`; text hooks are opaque by default and must not have a
`mode` field. Conditions are limited to the fields supported by the hook
catalog. Addresses, RVA, paths, scripts and unknown fields are rejected.
`--validate <file.glasspatch>` validates a file without opening the main window.

## Build and tests

```powershell
msbuild GlassUIStudio\GlassUIStudio.csproj /p:Configuration=Debug /p:Platform=x64 /restore
python GlassSetup\tests\glass_patch_contract.py
python GlassSetup\tests\studio_ui_requirements_mock.py
python GlassSetup\tests\trace_nested_sessions_mock.py
python GlassSetup\tests\glass_sync_contract.py
```

Output: `Build\<Platform>\<Configuration>\GlassUIStudioUnpackaged\`.
`FileVersion` (the fourth field) increments on every build from the local,
ignored `GlassUIStudio\BuildNumber.txt`; the counter is shared by Debug/Release
and x64/x86. `ProductVersion` is the Glass bundle version.

## Validation limits and unfinished work

- Windows C#/WinUI compilation and interactive desktop validation are required;
  the portable source and model checks do not prove WinUI runtime behavior.
- The patch-authoring/library UI, the Apply command and the **Set rule**
  action are not implemented in this head. They must not be presented as
  a completed constructor workflow. (Open/Save ribbon commands are wired to
  native project dialogs; Apply stays a stub pending a product decision.)
- The live trace/injection cycle, cursor replacement, architecture-warning
  flow, probe focus behavior, frame z-order and multi-monitor DPI need a real
  Windows acceptance run.
- Elevated or protected targets may refuse injection; anti-cheat and protected
  processes are outside the supported scenarios.
- The GlassSetup product entry, MSI and `.glasspatch` file association are not
  implemented. Patches are not installed by MSI.
- Interactive Probe/PaintTrace acceptance on the real target process remains a
  manual Windows checklist. The contract tests cover source structure and
  portable models, not a Windows build or GUI run.
