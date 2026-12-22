# Glass UI Studio

WinUI 3 desktop constructor for `*.glasspatch` files — declarative GlassPlatform
patches that classify custom window classes and name drawing hooks. Patches are
data, not code: a file stores a process scope, classification rules and supported
hooks with the caller module.

## Implemented

- **WinUI 3 shell** (`GlassUIStudio.csproj`, .NET 9, Windows App SDK 2.1.3,
  self-contained unpackaged output): patch library, one HWND tree and inspector.
  Tree/list items use compiled `x:Bind` or plain `ToString()` content, not
  WinUI runtime `{Binding}` templates.
- **Window placement and registry settings** — Studio settings live in
  `HKCU\Software\StanislavKa\GlassPlatform\GlassUIStudio`: `UiLanguage` and
  `MainWindowPlacement` (44-byte binary, same layout as GlassSettings).
  First launch uses a compact 1180×720 window centered in the primary work
  area; closing saves size/position (off-screen rectangles are ignored), and
  the next launch restores it. Minimum window size is 1000×620.
- **Localization** — MRT Core resources in `Strings/en-US/Resources.resw` and
  `Strings/ru-RU/Resources.resw`, `StudioResources` with a language selector in
  the top bar, persisted in
  `HKCU\Software\StanislavKa\GlassPlatform\GlassUIStudio\UiLanguage`. Static UI,
  kind/role labels, list states and Probe/status messages are localized;
  `--l10n-check` verifies both bundles load.
- **LogViewer logging** — `Services/StudioLog.cs` writes `[GlassUIStudio] ...`
  records to `\\.\pipe\GlassPlatform.Log` using LogViewer's `LogLine` framing
  (UTF-16, levels N/I/W/E/C). Startup, language changes, Probe state/lock, tree
  builds, inspector choices, rule application, save, local/catalog operations
  and errors are logged. Without LogViewer, records are dropped with a 2 s
  reconnect backoff.
- **Probe overlay** owned by a dedicated message thread:
  - round non-activating HUD grip in the top-right corner; it never takes
    foreground. Clicking it arms Probe, or returns from Interact to Aim;
  - two modes. **Aim**: the cursor is replaced by the embedded reticle cursor,
    the frame follows the HWND under the cursor, right-click passes through to
    open the target's context menu, left-click locks the HWND and is suppressed,
    `Esc` exits Probe. **Interact**: the normal cursor returns and all mouse
    input goes to the target, so a ComboBox arrow, list, menu or tab can be
    opened by the application's own input path. The HUD grip or
    `Ctrl+Alt+Shift+P` switches back to Aim without changing foreground; the
    opened popup stays open and can then be hovered and locked;
  - the reticle cursor is an embedded `.cur` resource
    (`Assets/probe-reticle.cur`) with a classic crosshair shape (centre gap,
    precise dot, dark outline), materialized under the platform cache and
    loaded with `LoadCursorFromFileW`. While Aim is active it replaces the
    standard system cursors via `SetSystemCursor`; entering Interact, locking,
    cancelling or disposing restores them with `SPI_SETCURSORS`. A hard kill
    during Aim can leave the reticle cursor until the cursor scheme is reset;
  - layered 32-bpp highlight frame with rounded border, glow and z-order
    relative to the target root (topmost for topmost/popup/tooltip roots);
  - low-level mouse hook exists only in Aim and suppresses only the lock click;
    the keyboard hook intercepts `Esc` for the whole session and is removed on
    exit. `WS_EX_NOACTIVATE` is not applied to the WinUI main window.
- **HWND-only analysis** — the tree, hover, highlight and snapshot contain only
  Win32 HWNDs. Classic menus are highlighted as the whole `#32768` window, with
  no menu-item rectangles or virtual item nodes; XAML islands/other non-HWND
  elements are not decomposed.
- **One tree, no accumulation** — each target root replaces the tree; owned
  popups are attached under their owner. Hovering expands the path. At lock time
  the tree and element data (class, style, parent class, process, rect) are
  captured as a snapshot, so a popup that closes when the user switches to the
  studio can still be classified. Clicking a live HWND node highlights it;
  clicking a destroyed snapshot HWND reports that it no longer exists.
- **Inspector** — `WindowRole`/`ControlKind`, scope **this process / all
  processes**, optional `parentClass` and `styleMask`. For a new element the
  defaults match the platform fallback: `WS_CHILD` → `Control/Unknown`
  (`WinEvent Unknown → Root_Attach`), popup → `Popup/Unknown`, top-level →
  `Root/NativeTopLevelRoot`. The kind list puts localized container kinds first
  (`GenericContainer`, `DelphiContainer`, `WinForms_Window`) but does not alias
  every unclassified child to a container: `Unknown` remains a valid
  container-like fallback. Hooks are selected only from a collected API trace:
  each row is a `(API, caller module)` group with call count and a sample of
  arguments; the user ticks the needed rows, chooses the background mode
  (`opaqueBlack`/`alphaBrush`) and applies the rule. The hook catalog is limited
  to APIs with a real IAT Root slot (`FillRect`, `PatBlt`, `ExtTextOutW`,
  `DrawTextW`, `DrawTextExW`, `TextOutW`).
- **Bitness isolation** — Studio x64 works only with x64 target processes and
  injects only `GlassUIStudio.Probe.dll` from its own architecture folder;
  Studio x86 works only with x86 targets and injects only `GlassUIStudio.Probe.dll`
  from the x86 folder. Probe hit-testing
  rejects targets of the other architecture, and `ProbeTraceClient` refuses a
  mismatched trace request. When the Aim cursor enters a window of the other
  bitness, Studio shows a warning `InfoBar` in the main window, clears any
  highlight, and replaces the cursor with the prohibition sign (`IDC_NO`);
  the normal crosshair returns when the cursor leaves that target.
- **Per-architecture patch storage and temp flow** — x64 and x86 patches are
  stored/loaded separately: `Patches\Local\x64`, `Patches\Enabled\x64` and
  `Patches\Local\x86`, `Patches\Enabled\x86`. Platform x64 scans only the x64
  enabled folder, platform x86 only the x86 folder; loaders also re-check the
  patch `arch` field. `Test (temp)` writes
  `Enabled\<arch>\temp.<id>.glasspatch`, requests a target repaint and leaves
  the decision to `Accept temp` (save to Local+Enabled, delete temp) or
  `Discard temp` (delete temp only). Temp files outrank normal rules.
- **Studio window layout (stage 3)** — two columns (window tree + inspector);
  the library (local + catalog pivot) lives in the **Patch ▾** flyout in the
  command bar. The top pill shows `exe · arch · mode` (Full/PopupOnly/Forbidden
  from the process-state query). Tree nodes carry state glyphs: ⛔ hard-blocked
  (mirror of the platform `kHardList`, parity-checked by the contract test),
  🧩 matched by the current document's rules, 🟦 known platform class,
  ○ unclassified. A tree filter box narrows by class/title. The scope is
  explained in words under the scope toggle. A **Before/After** card captures
  `PrintWindow` BMP thumbnails of the selected window before the preview and
  after Auto/Test/Discard. Below 1000 px the inspector collapses behind an
  **Inspector** toggle (slide-out panel behaviour).
- **Probe drag capture (stage 3)** — press, drag the reticle, release to lock
  and auto-trace. During the drag the target receives no clicks/wheel
  (focus-sensitive suppression in the mouse hook). Hit-testing descends child
  windows (`ChildWindowFromPointEx`) instead of stopping at `WindowFromPoint`,
  and popup menus (`#32768`) resolve to their owner via `GW_OWNER`.
  Ctrl+Alt+Shift+P arms/aims as before.
- **Patch paint runtime (stage 4)** — `GlassCore::PatchPaintRuntime` applies a
  resolved patch's hooks to any HWND (not only roots): `PatchHooks::ResolveHooks`
  + `RegisterActive` + ref-counted `EnableRootHook` per caller module through
  HookDispatcher. WndCompat calls it (new `GlassPatchPaintRuntime*` exports via
  GetProcAddress) on session apply/clear; non-empty hooks therefore run on top
  of the assigned kind. `caller.match: stack` resolves the same module scope as
  `direct` (call-time depth checks are future work). `GradientFill` maps both
  `msimg32!` and `gdi32!` names to the single msimg32 slot. On platform
  shutdown the session closes first (`ReleaseAll` + `PaintTrace::DetachAll`)
  before PaintDispatcher teardown, without SendMessage waits. Accepting a temp
  patch now requires explicit confirmation: `verified: true` is set only when
  the user confirms after a successful preview (the confirm button is disabled
  until Auto/Test has run).
- **PatchSession preview (stage 2)** — Auto preview first tries the session
  channel: the studio creates `Local\GlassPlatform.PatchSession.<pid>` (DACL:
  current user + AppContainer), writes the patch JSON and posts
  `WM_GLASS_PATCH_SESSION` to the target's WndCompat control window. The
  platform applies a temporary HWND-bound classification (highest priority in
  `GlassPatchRegistry` and in GlassCore `PatchHooks`) and force-reattaches the
  window on its owner thread. If the session is unavailable, Auto falls back to
  the temp file above. `GlassCore::PaintTrace` (Detours chained over the root
  hooks, installed on demand via the `GlassPaintTraceEnsureSession` export)
  records the paint call ring into the same section for the Auto verdict;
  Probe trace remains the fallback and the source for manual trace rows.
  The studio heartbeats every 500 ms; > 3 s of silence makes the platform roll
  the preview back automatically. App threads never wait for the studio.
- **Local library** — lists local, enabled and `temp.*` patches of the studio's
  architecture; on startup the studio scans the library and opens the first
  available patch for editing, including temp files awaiting Accept/Discard.
- **GitHub catalog** — fetches `Resources/Patches/catalog.json` from the platform
  repository, falls back to an offline cache, verifies downloaded files by size
  and SHA-256, validates patch id/scope/arch, filters the catalog to the studio's
  architecture, caches them and enables only on an explicit button press. The
  platform never uses the network; the catalog in this repository is
  intentionally empty until patches are published.
- **Platform classifier** — `WndCompat/Tracker/GlassPatchRegistry.cpp` loads
  enabled snapshots, matches process scope/arch/product/version/SHA-256 and
  class/`parentClass`/`popup`/`styleMask`, resolves conflicts by specificity and
  applies the classification in `WindowClassifier::Classify`. Patch application
  runs above the ATL/WTL noise filter, so classes such as `WTL_PropertyGrid`
  become patchable. Changes in the Enabled directory are hot-reloaded and
  matching processes are rescanned.
- **Live reclassification** — `WndCompat/Tracker/ControlReattach.cpp` tracks the
  recorded attachment (marker prop, root registry, real popup subclasses) and,
  when a patch changes a window's classification, detaches the *recorded* kind
  and re-runs synthetic CREATE on the owner thread. The detach table covers every
  kind with a `*_Detach` host (RichEdit, DateTimePicker, MonthCal, Header,
  ToolBar/ReBar/CoolBar, ScrollBar, CustomTab, DirectUI, NetUI, …), plus
  Root_Attach/GenericContainer/Unknown and popup attachments
  (`Menu_Detach`, `Tooltip_Detach`, `Root_Detach`, …) by their factual record.
  `EVENT_OBJECT_DESTROY` always detaches by the same record, so Static, Edit,
  ListView, TreeView and TabControl have a guaranteed cleanup.
  `AMCCustomTab` and `WinForms_Window` have no complete per-window detach
  (class brush/theme or stripped `WS_EX_CLIENTEDGE` are not restored): they
  keep their attachment and report "application restart required" instead of
  leaving a half-detached window.
- **Why-not-working line** — selecting a window queries the target process via
  `WM_COPYDATA` to its `WndCompat.ControlWindow`
  (`GlassShared/include/GlassProcessState.h`, answered by
  `GlassPatchRegistry::FillProcessState`): injection mode, `AttachList` /
  `BlockList` membership, target elevation, hard-blocked class, rule conflicts
  and temp-preview activity. The inspector shows one reason line with one
  action: enable Full in `HKCU\…\AttachList` and restart the app, restart the
  studio as administrator, or select the conflicting patch. Hard-blocked
  classes are report-only. Temp previews attach even in `PopupOnly` mode;
  permanent patches still require `Full`.
- **Probe agent (Detours)** — `GlassUIStudio.Probe/ProbeAgent.cpp` builds
  `GlassUIStudio.Probe.dll` (one name for both architectures, separate output
  folders); Studio injects it via `LoadLibraryW` remote
  thread and talks over a per-PID named pipe. The agent installs Detours on
  `BeginPaint/EndPaint/GetDC/ReleaseDC` (HDC→HWND context) and the six catalog
  APIs, forces `RedrawWindow` for the target HWND, aggregates calls by API +
  immediate caller module with count and sample arguments, then returns JSON.
  Hooks stay installed but inactive outside a trace request; the agent
  reconnects if Studio is reopened.
- **GlassCore generic IAT patch hooks** — `GlassCore/src/Hooks/PatchHooks.cpp`
  reads enabled patches including `temp.*` (temp has higher priority), matches
  rules with non-empty `hooks` by HWND/process/class, resolves each selected API
  to an existing Root `OHK_*` IAT slot and the caller module, and replaces the
  class-derived `RootHookCache` for that HWND. `RootGdiHooks` uses the active
  patch modes: `FillRect` supports `opaqueBlack` and `alphaBrush`, `PatBlt`
  supports `opaqueBlack`; `ExtTextOutW`/`DrawTextW`/`DrawTextExW`/`TextOutW`
  use the existing alpha-text path, and `ExtTextOutW` with `ETO_OPAQUE` applies
  the active background mode after black clear. Rules with empty `hooks` leave
  the built-in Root path untouched.

## Patch model

```json
{
  "schema": "glasspatch/1",
  "arch": "x64",
  "id": "local.example.custom-button",
  "name": "Example App — CustomButton",
  "scope": "process",
  "process": { "exe": "ExampleApp.exe", "arch": "x64" },
  "rules": [{
    "match": { "class": "XyzCustomButton", "match": "exact" },
    "classify": { "role": "Control", "kind": "Button" },
    "hooks": {
      "background": [
        { "api": "uxtheme!DrawThemeBackground", "mode": "opaqueBlack",
          "caller": { "module": "ExampleApp.exe", "match": "direct" } }
      ],
      "text": [
        { "api": "user32!DrawTextExW",
          "caller": { "module": "ExampleApp.exe", "match": "direct" } }
      ]
    },
    "origin": "manual",
    "verified": false
  }]
}
```

`arch` (`x64` or `x86`) is required; `process.arch`, if present, must match it.
`scope: "all"` uses `"process": null`. Patches of the other architecture are
ignored even if copied into the wrong folder. Only APIs, modes and fields from
the built-in hook catalog are accepted (`GlassShared/include/GlassPatch.h` and
`GlassUIStudio/Models/GlassPatchModels.cs`). Addresses, RVA, paths, scripts and
unknown fields are rejected. `--validate <file.glasspatch>` validates without
opening the UI.

## Not implemented yet

- Probe trace collects only six IAT-backed APIs and immediate caller modules
  (PaintTrace covers the wider stage-2 API list for verdicts, without caller
  modules); there is
  no stack capture, no per-call timeline, and APIs without a Root IAT slot
  (for example `uxtheme!DrawThemeTextEx`) are not observed or selectable yet.
- The manual API hook editor was removed; hooks come only from trace rows.
  `verified` remains false until a manual acceptance flow is added.
- The live trace/injection cycle, cursor replacement on a real desktop and the
  architecture-warning flow still need interactive acceptance on Windows.
- Probe agents are built for both x64 and x86 and placed next to the matching
  Studio build. Injection into elevated targets requires an elevated Studio;
  anti-cheat/protected processes will refuse it.
- Trace only forces `RedrawWindow` of the selected HWND/root; a control that
  paints only its children or needs a specific popup interaction may require
  repeating the trace while that element is visible.
- The GlassSetup product entry, MSI and `.glasspatch` file association are not
  implemented. Patches themselves are never installed by MSI.
- Probe focus behavior, the reticle cursor replacement, frame z-order and
  multi-monitor DPI need a live Windows desktop acceptance run; the contract test
  only validates the patch model and source structure.
- TestTarget acceptance scenarios now ship as `GlassUIStudio/TestTarget`
  (x86 and x64): subclassed Button, fully custom-drawn owner-draw control,
  `Afx:*` class, own popup, controls on two UI threads, GDI+ painting and a
  `WTL_PropertyGrid` emulator whose rows go through the traced APIs
  (including `ETO_IGNORELANGUAGE` / `ETO_GLYPH_INDEX` rows). Run
  `GlassUIStudio.TestTarget.exe --self-test` for a window-creation smoke test;
  interactive Probe/PaintTrace acceptance stays a manual Windows checklist.

## Session trace diagnostics and alphaText conditions

- **Empty-trace reasons (stage 1)** — the session ring tail carries drop-reason
  counters (`traceDbg` in `GlassPatchSession.h`): recorded, disabled/no-target,
  HWND mismatch, thread mismatch, DC without session owner, reentry, BeginPaint
  and GetDC counts. Studio resets them on trace start and, when the ring is
  empty, reports the dominant reason (or "the window produced no paint in the
  wait window") instead of a generic failure.
- **Trace v3-lite (stage 2)** — each ring entry also carries the caller-module
  offset from `_ReturnAddress` and the paint-session id (incremented on
  `BeginPaint` while recording). The trace card groups calls by paint session,
  filters by API, and the ◎ button highlights the first call's rect (client
  coordinates mapped to screen) in the target.
- **Hook conditions + `alphaText` (stages 4–5)** — a hook may carry
  `conditions` (`requireFlag`, `forbidFlag`, `themePart`, `themeState`,
  `opaqueFill`: `blackness`/`highlight`, `clipOffset`: `[dx, dy]`,
  `glyphIndexUseWindowText`) and text hooks may use `"mode": "alphaText"`,
  which applies the BWM property-grid semantics inside the existing root hook
  bodies: flag skips, opaque pre-fill, clip offset and glyph-index window text
  before `DrawTextWithAlpha`. The reference patch
  `Resources/Patches/windows-style-builder-wtl-propertygrid.glasspatch.json`
  (catalogued in `Resources/Patches/catalog.json`) mirrors `Wtl_PropertyGrid`
  defaults on both sides; pixel acceptance against BWM is a live Windows run.
- **Performance gate (stage 6)** — detours stay permanently attached; the hot
  path performs the existing paint-session checks only, and hook-info lookup
  (including conditions) happens solely when a matching patch is already
  active for the window. No Detours transactions, allocations, locks beyond
  the existing shared gate, or logging run per paint in the default path.

## How to test a trace-built patch

1. Use the Studio matching the target process bitness: x64 Studio for x64 apps,
   x86 Studio for x86 apps. Build all x64 components and start GlassPlatform in
   Full mode; start LogViewer.
2. Start Studio, arm Probe (round HUD grip or `Ctrl+Alt+Shift+P`), hover the
   target control and left-click to lock it. Right-click in Aim opens a target
   context menu; for a ComboBox/list use `Ctrl+Alt+Shift+P` to enter Interact,
   open the popup, then click the HUD grip or press the hotkey to return to Aim.
   A wrong-bitness target shows the warning InfoBar and the prohibition cursor.
3. In the inspector open **API trace (probe agent)**, press **Collect API trace**.
   Studio injects `GlassUIStudio.Probe.dll`, the agent forces a repaint
   of the locked HWND and returns grouped calls (`API`, caller module, count,
   sample arguments).
4. Tick the needed rows (for example `gdi32!ExtTextOutW`, `user32!DrawTextW`,
   `user32!FillRect`), choose `opaqueBlack` or `alphaBrush` for background
   hooks, and press **Apply rule**.
5. Press **Test (temp)**. Studio writes `Enabled\<arch>\temp.<id>.glasspatch`
   and requests a repaint. Expected LogViewer lines:
   `[GlassUIStudio] trace requested`, `probe trace response`,
   `[WndCompat][GlassPatch] loaded ...`, `rescan ...`,
   `[GlassCore][Patch][Hooks] loaded rules with hooks`,
   `matched id=... temp=1`, `applied hwnd=... hooks=...`.
6. If the result is wrong, change the ticked rows/mode, press **Apply rule** and
   **Test (temp)** again. For a clean comparison restart the target app (hook
   slots already added to a live window are not removed by a temp-file update).
7. **Accept temp** saves Local+Enabled `<id>.glasspatch` and deletes the temp
   file. **Discard temp** deletes only the temp file. Accepted snapshots can be
   disabled by deleting `Enabled\<arch>\<id>.glasspatch`.

## Build and tests

```powershell
msbuild GlassUIStudio\GlassUIStudio.csproj /p:Configuration=Debug /p:Platform=x64 /restore
python GlassSetup\tests\glass_patch_contract.py
```

Output: `Build\<Platform>\<Configuration>\GlassUIStudioUnpackaged\`.
