# GlassPatchStudio — design proposal

**Status:** proposal, no code yet.
**Related code:** `WndCompat/Tracker/WindowClassifier.h`, `GlassCore/Include/Core/Intercept/DebugDetourHooks.h`,
`GlassCore/Include/Core/Intercept/IATRegistry.h`, `GlassCore/Include/Subsystems/PaintDispatcher.h`,
`GlassSettings/Services/WindowProcessPicker.cs`, `LogViewer/GlassLogServer.cpp`, `ARCHITECTURE.md`.

## 1. Problem

Some applications draw windows and controls with non-standard class names or with
fully custom rendering. `WindowClassifier` cannot map such class names to a
`ControlKind`, so the window never reaches the matching `*_Attach` handler, no
paint session is established, and GlassPlatform treats the application as
unsupported. The knowledge needed to support such an application (what this class
really is, and through which APIs it draws) currently exists only in developers'
heads after a manual reverse-engineering session.

**GlassPatchStudio** is an interactive constructor, in the spirit of Windhawk mod
development but restricted to *data-only glass patches*: it studies a live
application, lets the analyst classify windows and trace their real draw paths,
and emits a patch file that GlassPlatform consumes at attach time.

A patch never contains executable code. It contains declarations (classification
overlays, draw profiles) validated against a fixed catalog shipped with the
platform. This keeps the patch ecosystem safe to share — the deliberate
difference from script-based mod systems.

## 2. Building blocks already in the repository

| Need | Existing asset |
|---|---|
| Inspect foreign windows (tree, class, styles, rect) | Cross-process Win32: `EnumWindows` / `EnumChildWindows`, `GetClassName`, `GetWindowLongPtr`, `GetWindowThreadProcessId` — all work without injection |
| Crosshair overlay that does not steal focus | `GlassSettings/Services/WindowProcessPicker.cs`: topmost layered `WS_EX_NOACTIVATE` overlay with `IDC_CROSS` — the pattern to generalize |
| Classification table | `WindowClassifier::GetControlKind` + `ControlKind` / `WindowRole` |
| Detour catalog for draw tracing | `DebugDetourHooks` slot masks (theme, text, GDI, buffered paint, DWM) — the API list a trace can subscribe to |
| Hook registration without slot conflicts | `IATRegistry` (single-occupant stack, `outOriginal` always the real original), `HookDispatcher`, `TrampolinePool`, `CodePatcher` |
| Paint channel mapping | `PaintDispatcher`: Paint (`BeginPaint`/`EndPaint`), DC (`GetDC`/`ReleaseDC`), Compat DC (`CreateCompatibleDC`/`DeleteDC`), plus post-BeginPaint providers |
| Repaint a control on its owner thread | `WM_GLASS_*` marshalling pattern, e.g. `WM_GLASS_FLYOUT_CLIENT_REFRESH` → `RedrawWindow(RDW_INVALIDATE\|RDW_UPDATENOW\|RDW_ALLCHILDREN)` |
| Append per-window hook sets | `Root::AppendRootPaintSpecs` / `RootHookCache` in `RootWindowHooks` |
| Process discovery | `Local\GlassPlatform.InjectMap.x64/.x86` shared maps (GlassSettings already merges both) |
| Command/event IPC to an injected module | Named-pipe pattern from `GlassLogServer` / `LogViewer` |
| On-demand module load in a target process | `GlassCompat::LoadOptionalModule` pattern (ExplorerCompat / TaskbarCompat lazy load) |

## 3. Components

```
GlassPatchStudio.exe (new solution project; analyst UI, x64 and x86 builds)
│
│  named pipe \\.\pipe\GlassPlatform.Studio.<pid>   (commands →, events ←)
│
└── GlassProbe.dll (injected into the target on demand; x86/x64 pair)
      ├── TreeAgent      — window-tree snapshots, per-HWND facts
      ├── PickAgent      — live cursor→HWND tracking while a session is armed
      ├── TraceAgent     — detour session: draw-path recording, aggregation
      ├── RepaintAgent   — owner-thread forced repaint (WM_GLASS-style message)
      └── PinAgent       — optional popup pinning (suppress dismissal messages)
```

- **GlassPatchStudio.exe** owns the UI: tree view, classification editor,
  trace panel, patch editor/export. It performs all *cross-process* inspection
  itself (enumeration, `WindowFromPoint` polling) and only needs the probe for
  in-process work (tracing, forced repaint, popup pinning).
- **GlassProbe.dll** is a separate optional module, not part of GlassCore.
  It is injected only for the duration of a Studio session and unloaded
  afterwards. This keeps `DebugDetourHooks` debug-only in GlassCore and gives
  the probe its own release-build detour table (the same slot catalog,
  re-exported from a shared header).
- Injection for the probe is Studio's own minimal same-architecture
  `LoadLibrary` path (the platform's WinEvent in-context loader is not used:
  Studio must work against applications the platform has not attached).
  Studio refuses protected/system processes and everything on
  `ProcessBlockList`.

## 4. Session flow

1. **Pick target.** Reuse the `WindowProcessPicker` overlay pattern: topmost
   layered `WS_EX_NOACTIVATE|WS_EX_TOOLWINDOW` crosshair; LMB selects a root
   window → Studio resolves exe path and PID; Esc/RMB cancels.
2. **Inject probe** (if the selected control requires in-process analysis;
   tree browsing alone needs no injection).
3. **Tree view.** Studio builds the hierarchy by enumeration: class name,
   style/exstyle, rect, control ID, text (child text via
   `SendMessageTimeoutW(SMTO_ABORTIFHUNG)` to avoid hangs), parent chain,
   current `WindowClassifier` verdict for known names, and the raw facts the
   classifier would need for unknown names.
4. **Classify.** The analyst assigns `WindowRole` + `ControlKind` (with
   suggestions from the built-in table). The assignment is stored against
   `(exe, class [, parent class, style mask])` in the working patch.
5. **Trace.** `BeginTrace(hwnd, apiMask)` → enable the detour subset →
   forced repaint → recorded events are aggregated → `EndTrace`.
6. **Export.** The working patch is written as `*.glasspatch`.
7. **Consume.** The platform loads the patch at attach (section 8).

## 5. Focus-dependent popups: menus, combobox lists

Context menus and dropdown lists close when their owner loses activation, and an
open `TrackPopupMenu` menu owns the **mouse capture**, so naive click-based
pickers break exactly where they are needed most. The design uses three layers;
the first two cover the normal cases.

### 5.1 Primary: non-activating Probe window + polling (no hooks)

- The Probe is a topmost layered `WS_EX_NOACTIVATE` window. It never takes
  focus, so an open menu or dropdown **stays open** while the analyst works.
- Live "tree down to the control under the cursor" does not require receiving
  mouse input at all: a 30–50 ms timer polls `GetCursorPos` +
  `WindowFromPoint` + ancestor walk. `WindowFromPoint` is a pure hit-test and
  **ignores mouse capture**, so it still resolves the HWND under the cursor
  even while the menu captured the mouse. The path
  `root → … → control` updates in the Studio tree in real time.
- **Drop (release the crosshair):** while a menu is open, a left click would be
  routed to the capturing menu and would close or activate an item. Therefore
  the drop is a **global hotkey** (`RegisterHotKey`; WM_HOTKEY goes to the
  registering window regardless of the focused menu). Esc cancels. When no
  popup is open (normal controls), the classic LMB-on-crosshair drop also works,
  matching the existing picker UX.

### 5.2 Secondary: click shield (optional `WH_MOUSE_LL`)

For applications that dismiss popups aggressively, an opt-in low-level mouse
hook inside the probe can *swallow* only those clicks whose point lies inside
the Probe overlay rect, forwarding everything else untouched. It never re-sends
or synthesizes input (no `SendInput` reconstruction), so app behavior outside
the shield is unchanged. Caveat documented in the UI: UIPI blocks the hook for
higher-integrity targets; Studio then offers "run elevated" or disables the
shield.

### 5.3 Tertiary: popup pin (explicit, labeled risky)

"Pin popup for N seconds": the probe posts a marshal message to the popup's
owner thread, subclasses it there, and swallows the dismissal inputs
(`WM_ACTIVATE`/kill-focus path, `WM_CLOSE`) for the session. This is the
full "capture so it does not hide" option, used only when analysis genuinely
needs the popup to survive Studio focus (for example, clicking Studio controls
while the menu must stay). Unpinned by timeout or hotkey, always removed before
probe unload (same cross-thread `RemoveWindowSubclass` discipline as
`WM_GLASS_DETACH_*`).

## 6. Draw-path tracing

### 6.1 What is recorded

For every intercepted call during a trace session:

- API name and arguments summary (rect, part/state, text sample, format flags);
- **channel**: Paint / DC / Compat DC / post-BeginPaint — taken from the
  `PaintDispatcher` session model (`g_dcStack` maps `(HWND, HDC)`, so the event
  is attributed to a concrete HWND even outside `WM_PAINT`);
- **caller fingerprint**: return address → owning module + offset
  (module list snapshot at trace start; symbol-less `module.exe+0x1234`
  first, export-table names when resolvable);
- sequence number and timestamp for call-order reconstruction.

### 6.2 Triggering the paint

`RepaintAgent` posts a Studio-defined message to the window-owning thread
(the established `WM_GLASS_*` pattern) which executes
`RedrawWindow(hwnd, nullptr, nullptr,
RDW_INVALIDATE | RDW_UPDATENOW | RDW_ALLCHILDREN)`. For popup/menu windows
where a normal invalidation does not reach the draw path, a second pass uses
`PrintWindow`/`WM_PRINT` as a fallback trigger. The analyst can also simply
hover/operate the control manually while the trace runs.

### 6.3 Detour registration and conflicts

- The probe registers through `IATRegistry`/`HookDispatcher` like any other
  dispatcher — never by raw IAT writes — so a slot occupied by production
  GlassCore hooks keeps working and `outOriginal` stays the real function.
- When GlassCore is already loaded in the target, the probe prefers a
  **tee mode**: it asks GlassCore (runtime `GetProcAddress`, no link-time
  dependency, per the peer-module rule) to forward paint-session events to the
  probe's pipe instead of installing a second detour on the same export.
- All detours are ref-counted and removed at `EndTrace` / probe unload; a
  session never outlives the Studio process (pipe disconnect = emergency
  teardown).

### 6.4 Aggregation

Events are aggregated in the probe as
`(HWND, class, channel, api, caller)` counters plus the first N full samples,
streamed to Studio as throttled deltas. The result panel shows, per control
class: which channel it paints through, which APIs in which order, and from
which module the calls originate — the "draw path" the patch will freeze.

## 7. Patch file format (`*.glasspatch`)

JSON, schema-versioned, stored in `%LOCALAPPDATA%\GlassPlatform\Patches\`.

```jsonc
{
  "schema": 1,
  "app": { "exe": "contoso.exe" },          // optional sha256 / version range later
  "classification": [
    {
      "class": "FancyCtrl32",
      "role": "Control",                     // WindowRole
      "kind": "Button",                      // ControlKind
      "match": { "parentClass": "FancyWnd", "styleMask": "WS_CHILD" }  // optional
    }
  ],
  "drawPaths": [
    {
      "class": "FancyCtrl32",
      "kind": "Button",
      "channel": "Paint",                    // Paint | DC | CompatDC
      "profile": "uxtheme-gdi-text",         // named subset of the detour catalog
      "callers": [                           // evidence, used for validation/regression
        { "module": "fancy.dll", "api": "DrawThemeBackground", "count": 14 }
      ]
    }
  ],
  "notes": "Custom owner-draw button; text via DrawTextW, bg via theme."
}
```

Design rules:

- **Declarative only.** `kind`/`role` values must exist in `ControlKind`;
  `profile` must exist in a fixed catalog of named draw profiles curated in
  GlassShared (subsets of the `DebugDetourHooks` slot list, e.g.
  `uxtheme-gdi-text`, `gdi-only`, `dui70-background`). New profiles require a
  platform release; patches referencing unknown values are rejected with a
  diagnostic instead of silently ignored.
- `callers` are evidence/validation data (used to re-check a patch after OS or
  app updates), not executable selectors.
- One file per application; multiple classification/draw-path entries per file.

## 8. Platform consumption

1. **Classification overlay.** `WindowClassifier::GetControlKind` consults a
   per-process patch overlay after the built-in table (overlay wins for
   `(class, match)` pairs the patch declares). Loaded when the process attaches;
   reload on `WM_GLASS_SYNC_CONFIG`-style refresh and on patch-file change
   (file watcher mirroring `RegistryWatchService`).
2. **Draw-path application.** When `ClassifyRootWindow` /
   `OnRootHooksAttach` sees a patched class, it resolves `profile` →
   `HookSpec` list and appends it to the window's `RootHookCache` through the
   existing `AppendRootPaintSpecs` path, so `PaintDispatcher` channels run the
   providers the application's real draw path needs.
3. **Discovery.** Patches are plain files: copyable, reviewable in a PR,
   listable in a small GlassSettings "Patches" section (install/remove/
   enable/disable per file) in a later phase.

## 9. Safety constraints

- Dual architecture: probe DLL and Studio builds for x86 and x64, mirroring the
  platform's two-host model; Studio inspects both maps from InjectMap.
- Elevation: targets at higher integrity than Studio are reported as
  "requires elevated Studio", never force-injected.
- Hard refusals: protected processes, critical system processes,
  `ProcessBlockList` entries, and Studio's own process.
- Probe lifetime is bounded by the session; pipe loss, Studio exit, or target
  detach tears down every subclass and detour (the `DetachAll` +
  cross-thread marshal discipline already used by WndCompat).
- No patch file can install hooks by itself — only platform-shipped profiles.

## 10. Phasing

| Phase | Deliverable | Outcome |
|---|---|---|
| **1 — MVP** | Studio shell, target picker, live tree + hotkey drop pick (no-activate Probe, polling), classification editor, `*.glasspatch` export, classification overlay loader in `WindowClassifier` | Unknown class names become classifiable; platform attaches glass to them |
| **2 — Traces** | `GlassProbe.dll` with `TraceAgent`/`RepaintAgent`, pipe protocol, draw-path panel, `drawPaths` section in patches, profile resolution in `RootWindowHooks` | Custom-rendered apps get working paint sessions |
| **3 — Popups & polish** | Click shield, popup pin, patch enable/disable page in GlassSettings, patch validation/regression run against recorded `callers` | Context menus and dropdown lists analyzable end to end |

## 11. Open questions

- **Studio UI stack:** standalone native Win32 (like LogViewer, no new
  dependencies, closer to probe interop) vs. a WinUI page inside GlassSettings
  (reuses `RunningProcessCatalog`, process pickers, registry services, but mixes
  an analysis tool into the settings app). Recommendation: standalone
  `GlassPatchStudio/` project; revisit if UI reuse outweighs separation.
- **Overlay storage:** files only (recommended, shareable) vs. files + a
  registry mirror for faster attach-time reads.
- **Trace depth:** module+offset fingerprints (phase 2) vs. optional stack
  capture (`CaptureStackBackTrace` per event) for harder cases — higher cost,
  better evidence; make it a toggle.
