# GlassUIStudio

**Related code and references:** `WndCompat/Tracker/WindowClassifier.h`,
`GlassCore/Include/Core/Intercept/DebugDetourHooks.h`,
`GlassCore/Include/Core/Intercept/IATRegistry.h`,
`GlassCore/Include/Subsystems/PaintDispatcher.h`,
`GlassSettings/Services/WindowProcessPicker.cs`, `LogViewer/`,
`ARCHITECTURE.md`. UI/UX reference implementation: BWM EngineeringMode
(`IngeneringMode.au3`) — highlight-frame rendering, global hover tracking,
the properties report, and the single-element blur action.

## 1. Overview

GlassUIStudio is the analysis and patch-construction tool of GlassPlatform.
It studies a live application, lets the analyst classify windows that the
platform cannot classify on its own, records how those windows really draw
themselves, and produces declarative patch files that GlassPlatform consumes
at attach time.

Capabilities:

- **Window tree** of any running application: class names, styles, geometry,
  control IDs, text, parent chains, and the classifier's verdict per HWND.
- **Crosshair pick** with a **highlight frame** drawn directly around the
  element under examination inside the target application; the frame and the
  tree stay in sync in both directions.
- **Classification tools** for non-standard classes: the analyst force-chooses
  what the element is (button, static, edit, combobox, list, menu/popup,
  container, …); the choice feeds both the platform classifier and the
  draw-path selection.
- **Two analysis levels**: *Auto* — pick a control type and instantly see the
  platform's standard treatment applied live; *Manual* — full draw-path
  tracing when the standard path does not fit.
- **Draw-path tracing** through Detours with a rendered **drawing map**
  (the scheme of how the element is drawn).
- **`*.glasspatch` files** — data only, no executable code, validated against
  a platform-shipped catalog.

GlassUIStudio runs as a standalone process (`GlassUIStudio.exe`, x64 and x86
builds). It injects code into other processes and owns global hotkeys, which
is why it lives outside GlassSettings.

## 2. Architecture

```
GlassUIStudio.exe (analyst UI; x64 and x86 builds)
│
│  named pipe \\.\pipe\GlassPlatform.Studio.<pid>   (commands →, events ←)
│
└── GlassProbe.dll (loaded into the target on demand; x86/x64 pair)
      ├── TraceAgent     — detour session: draw-path recording, aggregation
      ├── TriggerAgent   — forced repaint / hide-show on the owner thread
      ├── ShieldAgent    — optional WH_MOUSE_LL click shield
      └── PinAgent       — popup pinning (suppress dismissal messages)
```

Studio itself performs every cross-process operation: window enumeration,
cursor polling, `WindowFromPoint` picking, the highlight frame, patch editing.
The probe is required only for in-process work: tracing, triggers, shield,
pinning.

The probe is a separate optional module, not part of GlassCore — production
`DebugDetourHooks` stay debug-only while the probe carries its own
release-build detour table (the same slot catalog, re-exported from a shared
header). Injection is Studio's own minimal same-architecture `LoadLibrary`
path; Studio refuses protected/system processes and everything on
`ProcessBlockList`.

### UI stack: native Win32 (C++)

| Option | Verdict | Reason |
|---|---|---|
| **Win32 (chosen)** | Yes | Zero runtime dependencies for a diagnostics tool that may run on fresh or locked-down machines; the hard parts are native anyway (no-activate layered overlays, `RegisterHotKey`, `WH_MOUSE_LL`, injection, pipes); thousands of HWNDs map to `SysTreeView32` / virtual `SysListView32`; LogViewer is the in-repo precedent; Studio and probe share C++ headers (protocol, detour catalog, `ControlKind` values) with no FFI layer |
| WinUI 3 (.NET 9) | No | Adds a .NET runtime dependency for a data-dense tool whose native interop would be wrapped anyway; mixing an injection tool into the settings UI stack contradicts the standalone-process decision |
| WebView2 | No | Adds the WebView2 runtime; browser UI buys nothing for dense native trees/tables and complicates no-activate overlays, global hotkeys, and high-frequency trace updates |

Implementation notes: `ReBarWindow32` + `ToolbarWindow32` + custom splitter +
`msctls_statusbar32` (the LogViewer layout); `SysTreeView32` with
`TVS_EX_DOUBLEBUFFER` and lazy child population; virtual `SysListView32`
(`LVS_OWNERDATA`) for trace events; custom-drawn GDI panel for the drawing
map; read-only monospace `EDIT` for JSON; dark theme via
`DWMWA_USE_IMMERSIVE_DARK_MODE` + `SetWindowTheme` + explicit list colors;
per-monitor DPI v2 awareness. The class → `ControlKind` mapping lives in a
single shared table (GlassShared) consumed by both `WindowClassifier` and
GlassUIStudio, so the Studio verdict never drifts from the platform.

### Platform infrastructure used

| Need | Source |
|---|---|
| Cross-process window inspection | `EnumWindows` / `EnumChildWindows`, `GetClassName`, `GetWindowLongPtr`, `GetWindowThreadProcessId` |
| No-activate crosshair overlay pattern | `WindowProcessPicker.cs` |
| Detour catalog for tracing | `DebugDetourHooks` slot masks |
| Conflict-free hook registration | `IATRegistry` / `HookDispatcher` / `TrampolinePool` |
| Paint channel attribution | `PaintDispatcher` (`g_dcStack` maps `(HWND, HDC)`) |
| Owner-thread triggers | `WM_GLASS_*` marshalling (e.g. `WM_GLASS_FLYOUT_CLIENT_REFRESH`) |
| Per-window hook sets | `Root::AppendRootPaintSpecs` / `RootHookCache` |
| Process discovery and verification | `Local\GlassPlatform.InjectMap.x64/.x86` |
| Command/event IPC pattern | Named pipe from `GlassLogServer` / `LogViewer` |
| On-demand module load pattern | `GlassCompat::LoadOptionalModule` |

## 3. Windows

### 3.1 Main window

```
┌ Toolbar ─────────────────────────────────────────────────────────────────┐
│ [⌖ Pick target] [◎ Grab crosshair] │ Target: contoso.exe (x64) [Inspect] │
│ [▶ Trace] [■ Stop] [↻ Trigger] [📌 Pin] [🛡 Shield] │ Patch: contoso (2)* │
├───────────────┬──────────────────────────────────────────────────────────┤
│ Filter: [____]│ [ Details | Trace | Patch ]                              │
│ ▾ ◧ ContosoWnd │  ┌ Details ───────────────────────────────────────────┐ │
│   ▸ Button▶   │  │ class: FancyCtrl32      verdict: Unclassified ⚠     │ │
│   ◆ FancyCtrl32│ │ style: 0x50010000  ex: 0x0  id: 1042  pid 4242/tid │ │
│   ◇ Static    │  │ rect: (12, 44, 180, 28)  text: "Apply"              │ │
│   ▸ ComboBox▼ │  │ parents: ContosoWnd › Panel1 › FancyCtrl32          │ │
│   …           │  │ [ Classify… ] [ Trace ] [ Trigger ] [ Copy facts ]   │ │
│               │  └─────────────────────────────────────────────────────┘ │
├───────────────┴──────────────────────────────────────────────────────────┤
│ ● Probe attached (x64) · tracing 6 events/s · hotkeys: P pick, D drop    │
└──────────────────────────────────────────────────────────────────────────┘
```

Zones:

1. **Toolbar** — target picker, crosshair grab, trace controls, trigger
   button, popup tools (pin, shield), and two status chips: **target state**
   (`No target` → `Inspect-only` → `Probe attached x64/x86` → `Tracing`) and
   **patch state** (`none` / `contoso (2 entries, unsaved)` / `saved`).
   An elevated target shows an amber chip `Elevated target — restart Studio
   elevated` with an action button.
2. **Left pane — window tree.** One node per HWND: expand arrow, **kind
   badge** (colored square), class name, truncated window text. Badge
   semantics — the visual language shared with the frame border and status
   chips:
   - grey — `Ignored` / not analyzable;
   - amber — **unclassified** (the condition the tool exists to fix);
   - green — classified by the built-in table;
   - blue — classified **by a patch**;
   - violet — has a recorded draw path;
   - red — validation error or trace conflict.
   Clicking a node fills the Details tab **and moves the highlight frame in
   the target application to that element**. In crosshair mode the tree
   auto-expands and highlights the path root → … → element under the crosshair
   in real time.
3. **Right pane — tabs:**
   - **Details** — fact grid (class, style/exstyle hex, rect, PID/TID, control
     ID, text, parent chain, thread state), the instance index among
     same-class siblings, copyable locator strings
     `[CLASS:FancyCtrl32; ID:1042]` (used verbatim in patch `match`
     conditions), and the classifier verdict with a one-line reason
     (`not in table`, `matches patch entry #2`, `blocked: hard-blocked
     class`). Action row: `Classify…`, `Trace`, `Trigger`, `Copy facts`.
   - **Trace** — before start: mask preset (Theme+Text+GDI / Buffered paint /
     All / custom), trigger selector (`Forced repaint` | `Hide/Show` |
     `Manual only`), `Capture stacks` toggle. During: live virtual list
     (time, API, caller, rect/part/state, count) with header
     `events: N · top caller: fancy.dll+0x2A10`. After `Stop`: **Map** and
     **Table** sub-views plus a summary line
     (`Paint via BeginPaint · 2 callers · 41 calls · 1.8 s`). Action row:
     `Add to patch`, `Re-trigger`, `Re-check later`.
   - **Patch** — live JSON of the working patch with inline catalog
     validation (unknown `kind`/`profile` underlined red), `Validate`,
     `Save as…`, `Open folder`, and the list of installed `*.glasspatch`
     files with per-file `enabled` toggles.
4. **Status bar** — session log line (injecting, pipe connected, crosshair
   armed, trigger fired, teardown done), expandable to the full log list.

### 3.2 Highlight frame

The frame outlines the element under examination directly in the target
application. It is one `WS_POPUP` window with
`WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT |
WS_EX_LAYERED` (per-session), rendered as a single 32-bpp premultiplied ARGB
bitmap through `UpdateLayeredWindow`:

- **Content:** fully transparent interior (alpha 0), an optional tint fill
  (6–8 % by default, up to the BWM-style 50 % `0x80000000` wash as an
  option), a 2–3 px border in the state color, and a corner tag
  `FancyCtrl32 · 180×28` drawn into the same bitmap. On appearance the
  bitmap fades in (alpha 0 → 255, following the EngineeringMode animation).
  The bitmap is regenerated only when the rect or color changes.
- **Geometry:** sized exactly to the element's screen rect — children via
  `MapWindowPoints(HWND_DESKTOP, …)`, top-levels via
  `DWMWA_EXTENDED_FRAME_BOUNDS` — and repositioned on every 40 ms poll with
  `SetWindowPos(…, SWP_NOACTIVATE | SWP_NOOWNERZORDER)`.
- **Z-order:** two modes — *above the element's owner window*
  (`GW_HWNDPREV` of the owner, the EngineeringMode default, so the frame
  follows the application's own stacking) and *always on top* (option for
  occluded elements).
- **Hit-testing:** `WS_EX_TRANSPARENT` makes the frame click-through:
  `WindowFromPoint` keeps resolving the real element, the target receives
  its normal input, an open menu keeps its mouse capture, and Studio's own
  windows are skipped during hover resolution.
- **Color = badge semantics:** amber unclassified, green known, blue patched,
  violet traced, grey ignored; a double-width flash marks the drop
  ("captured").
- **Persistence:** the frame is the selection marker — it follows the
  crosshair during pick mode and then stays on the tree-selected element,
  jumping whenever another node is selected. What is framed is what is
  analyzed.
- Edge cases: minimized/cloaked/protected elements hide the frame and raise
  an amber status note; full-screen rects clamp to the monitor work area.

### 3.3 Crosshair (grab handle)

A ~48×48 layered window with a crosshair glyph, parked next to Studio or
spawned by the `◎ Grab crosshair` toolbar button, also `WS_EX_NOACTIVATE`:

- **Grab:** pressing LMB arms pick mode. The handle takes mouse capture;
  while captured, `WM_SETCURSOR` goes to the handle, so the cursor changes to
  the drag-crosshair **system-wide** — over any application — without
  touching system cursor tables. The frame starts following the element under
  the cursor and the tree follows the path live.
- **Drop:** releasing LMB over the element locks the HWND and, by default,
  starts the analysis (option `Drop action`: `Select + start analysis`
  (default) | `Select only`).
- The **hotkey path** (section 4.1) does the same without any mouse grab or
  capture held — this is the primary path while a menu or dropdown list owns
  the mouse.

### 3.4 Picker overlay

The target-selection overlay is the `WindowProcessPicker` pattern: a
full-virtual-screen nearly invisible layered `WS_EX_NOACTIVATE` window with
cursor `IDC_CROSS`; LMB picks the root window under the cursor (resolved to
exe path + PID + architecture), RMB/Esc cancels; excluded classes (`Progman`,
`WorkerW`, `Shell_TrayWnd`, …) and Studio's own process are skipped, and a
click on an excluded class keeps the pick active instead of aborting.

### 3.5 Dialogs

- **Classify (modeless)** — stays open while the analyst clicks other tree
  nodes to compare candidates (the frame jumps with the selection).
  `WindowRole` and `ControlKind` selectors (grouped chips: Button / Static /
  Edit / ComboBox / ListBox / menu-like / containers / …), match conditions
  (`parentClass`, `styleMask`, `text`), live preview
  `matches 3 windows in this application`, `Apply to selection` /
  `Apply to working patch`.
- **Options** — section 6.3.
- **Hotkey cheat sheet** (F1).
- **Patch manager** — files in the patches folder with enable/disable,
  validate, reveal-in-Explorer, delete (with confirmation).

## 4. Interaction

### 4.1 Hotkey map — the focus-safe probe lifecycle

Every probe lifecycle action has a hotkey path that never activates Studio
and therefore never disturbs an open menu or dropdown list:

| Default | Action |
|---|---|
| `Ctrl+Alt+P` | Arm / disarm the crosshair (no capture held) |
| `Ctrl+Alt+D` | **Drop**: lock the element under the cursor and start the analysis |
| `Ctrl+Alt+T` | Start / stop the trace session on the selected or last-dropped element (injects the probe) |
| `Ctrl+Alt+R` | Fire the selected trigger (repaint / hide-show) |
| `Esc` | Cancel pick mode / close overlay / abort dialog |
| `F1` | Hotkey cheat sheet |

`RegisterHotKey` delivers WM_HOTKEY to Studio's thread regardless of the
focused window, so drop and trace start work even while a menu owns the
keyboard. The mouse grab (section 3.3) is a convenience alternative for the
no-popup case, not a requirement. All bindings are rebindable with conflict
detection.

### 4.2 Pick flow

1. **Arm** — grab the crosshair with the mouse, or press `Ctrl+Alt+P`.
2. **Aim** — the cursor changes; the frame glides over elements under the
   crosshair; the tree auto-expands the path root → … → element and the
   corner tag shows `class · WxH`; the border color reports classification
   state live.
3. **Drop** — release LMB or press `Ctrl+Alt+D`: the frame flashes, the HWND
   is locked, and (by default) the analysis starts — probe injection, detour
   mask, configured trigger.

### 4.3 Tree ↔ frame sync

Selecting any tree node moves the frame to that element in the application
and refreshes Details; selecting elements in the frame's pick mode drives the
tree. The Classify dialog, Trace session, and frame always refer to the same
selection.

### 4.4 Walkthroughs

**A — unknown control, Auto level.**

1. `⌖ Pick target` → click the application → the tree appears, the frame
   outlines the root window, chip `Inspect-only`.
2. Click `FancyCtrl32` in the tree → the frame jumps to it in the app;
   Details shows `Unclassified ⚠ not in table`; amber badge and border.
3. `Classify…` → pick kind `Button` → `Apply` → the entry is written to the
   app's patch, the platform's patch watcher reloads it, the classifier
   overlay matches, the standard `Button` handlers attach, a forced repaint
   runs — the result is visible **under the frame immediately**; badge and
   border turn blue.
4. Accept keeps the entry; **Revert** removes it (watcher reload → detach of
   windows that no longer match).
5. If the standard path is wrong: `Ctrl+Alt+P` → aim → `Ctrl+Alt+D` starts
   the Manual level (section 6.2) → trace → `Add to patch` → `Save`.

**B — context menu.**

1. `Ctrl+Alt+P` before opening the menu (Studio holds no capture).
2. Open the menu in the target — it stays open (Studio windows are
   no-activate).
3. Aim over items: the frame (topmost, click-through) outlines the hovered
   item; the tree shows root → … → item; the tag reads `#32768 · item
   "Copy"`.
4. `Ctrl+Alt+D` locks the item HWND and starts the analysis with the repaint
   trigger (hide/show is disabled for popups). The menu may close — analysis
   no longer needs it.
5. Apps that dismiss on any foreign click use the **Shield** (swallows only
   clicks inside the frame's rect) or **Pin** (keeps the popup alive for N
   seconds while Studio is used).

**C — combobox dropdown list.** Open the dropdown, arm with `Ctrl+Alt+P`,
aim over the list (path `Combo → ComboLBox → item` follows live), drop with
`Ctrl+Alt+D` — a hotkey, so no list interaction is triggered — and trace
while scrolling/hovering inside the list.

**D — fully custom rendering.** The trace with mask `All` records almost
nothing from the app's own modules; the summary flags
`0 theme/GDI calls — custom rendering suspected`; the empty drawing map
renders caller hints (`dui70` → NetUI/dui profile, own module → owner-draw);
the analyst picks the matching catalog profile or hides/shows the element to
force a render pass, then saves a Manual entry.

## 5. Classification tools

For a non-standard class the analyst has three entry points:

1. **Classify dialog** (modeless) — full role/kind selection including
   popup/menu roles and containers, match conditions with a live match
   count, apply to selection or to the whole working patch.
2. **Tree context menu** — `Classify as ▸` with a quick kind list for
   one-click decisions, plus `Trace this`, `Trigger`, `Pin popup`,
   `Copy class / facts / HWND`, `Filter to this class`.
3. **Auto level** (section 6.1) — kind selection alone, followed by an
   instant live evaluation.

The choice lands in two places: the **classification overlay** consumed by
`WindowClassifier::GetControlKind` (so the platform routes the window to the
right `*_Attach` handler) and the **draw-path selection** (the standard path
for the chosen kind at the Auto level, or an explicit `drawPaths` entry with
a measured profile at the Manual level).

## 6. Analysis levels

### 6.1 Auto — standard path, instant evaluation

Offered **only for unclassified controls**:

1. The analyst picks just the control type (container, button, static, edit,
   combobox, list, menu/popup, …).
2. Studio writes the classification entry into the application's patch file;
   the platform's patch watcher reloads it; the overlay classifies the class;
   the platform's standard handlers for that kind attach; a forced repaint
   fires.
3. The real result is visible under the highlight frame immediately — the
   platform's own rendering, not an emulation.
4. **Accept** keeps the entry; **Revert** removes it and the reload detaches
   the windows that no longer match.

Auto requires the platform to be running. It never engages when a Manual
trace is already attached to the element.

### 6.2 Manual — when the standard path does not fit

Full tracing: choose the mask, pick the trigger (repaint / hide-show /
manual), capture the event stream, read the drawing map, pick or refine the
catalog profile, and store the measured `callers` as evidence in the patch.
Manual entries carry explicit `drawPaths`; Auto entries rely on the kind's
standard path.

## 7. Draw-path tracing

### 7.1 What is recorded

Per intercepted call: API name and argument summary (rect, part/state, text
sample, format flags); the **channel** (Paint / DC / Compat DC /
post-BeginPaint — attributed through the `PaintDispatcher` `g_dcStack`
`(HWND, HDC)` session map, so events land on a concrete HWND even outside
`WM_PAINT`); the **caller fingerprint** (return address → owning module +
offset, `module.exe+0x1234`, export names when resolvable); sequence number
and timestamp.

### 7.2 Triggers

Executed on the window-owning thread via a posted `WM_GLASS_*`-style message:

- **Forced repaint (default)** —
  `RedrawWindow(RDW_INVALIDATE | RDW_UPDATENOW | RDW_ALLCHILDREN)`;
  popup/menu fallback is `PrintWindow`/`WM_PRINT`.
- **Hide/Show** — `ShowWindow(SW_HIDE)` + `SW_SHOWNA` on the owner thread,
  for elements that ignore invalidation. Restricted to `WS_CHILD` controls
  (disabled for popups — it would dismiss or relayout them) and labeled as
  having reflow side effects.
- **Manual** — no automatic trigger; the analyst operates the control.

A forced repaint that captures zero events raises a one-click offer to
re-trigger with hide/show.

### 7.3 Registration and conflicts

The probe registers through `IATRegistry`/`HookDispatcher`, never by raw IAT
writes, so a slot occupied by production GlassCore hooks keeps working and
`outOriginal` stays the real function. When GlassCore is already loaded in
the target, the probe uses **tee mode**: it asks GlassCore (runtime
`GetProcAddress`, no link-time dependency) to forward paint-session events to
the probe's pipe instead of installing a second detour. All detours are
ref-counted and removed at `trace.end` / probe unload; pipe loss is an
emergency teardown.

### 7.4 Aggregation and the drawing map

The probe aggregates events as `(HWND, class, channel, api, caller)`
counters plus the first N full samples and streams throttled deltas. After
`Stop` (and as a live skeleton during the trace) the **Map** sub-view renders
how the element is drawn: the trigger and channel(s) on the left, one box per
call site in first-call order (`DrawThemeBackground` /
`fancy.dll+0x2A10`), module lanes with consistent palette colors, edges
labeled with counts (thickness scales with count, repeats collapse into
`×14` loop badges). Hovering a node highlights the corresponding Table rows
and shows the argument sample; clicking keeps the caller for the patch. An
empty map is itself a diagnosis and renders the custom-rendering banner with
caller-module hints.

## 8. Focus-dependent popups

Context menus and dropdown lists close on activation loss, and an open
`TrackPopupMenu` owns the mouse capture. Three layers handle this:

1. **No-activate windows + polling (primary).** The frame, the crosshair
   handle, and all Studio windows are `WS_EX_NOACTIVATE`, so popups stay
   open. The 40 ms poll (`GetCursorPos` → `WindowFromPoint` → ancestor walk)
   resolves the element under the cursor regardless of capture —
   `WindowFromPoint` is a pure hit-test. Drop is a hotkey for the same
   reason: a click routed to the capturing menu would close it. When no
   popup is open, releasing the grabbed crosshair works normally (capture
   held by the handle shows the drag-crosshair system-wide).
2. **Click shield (optional `WH_MOUSE_LL`).** Swallows only clicks inside
   the frame's rect, forwards everything else untouched, never synthesizes
   input. UIPI blocks it for higher-integrity targets; Studio offers
   "restart elevated" instead.
3. **Popup pin (explicit, labeled risky).** The probe subclasses the popup
   on its owner thread and swallows dismissal inputs (`WM_ACTIVATE`/
   kill-focus path, `WM_CLOSE`) for N seconds; unpinned by timeout or
   hotkey and always removed before probe unload, following the
   `WM_GLASS_DETACH_*` cross-thread discipline.

## 9. Patch file format (`*.glasspatch`)

JSON, schema-versioned, stored in `%LOCALAPPDATA%\GlassPlatform\Patches\`.

```jsonc
{
  "schema": 1,
  "app": { "exe": "contoso.exe" },          // optional sha256 / version range later
  "enabled": true,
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
      "callers": [                           // evidence for validation/regression
        { "module": "fancy.dll", "api": "DrawThemeBackground", "count": 14 }
      ]
    }
  ],
  "notes": "Custom owner-draw button; text via DrawTextW, bg via theme."
}
```

Rules: patches are **declarative only** — `kind`/`role` must exist in
`ControlKind`, `profile` must exist in the platform-curated catalog (named
subsets of the `DebugDetourHooks` slots: `uxtheme-gdi-text`, `gdi-only`,
`dui70-background`, …; new profiles ship with a platform release), unknown
values are rejected with a diagnostic. `callers` are evidence for the
`Re-check` regression run, not executable selectors. One file per
application, any number of entries; Auto-level writes fill `classification`
only, Manual-level writes add `drawPaths`.

## 10. Platform consumption

1. **Classification overlay** — `WindowClassifier::GetControlKind` consults
   the per-process patch overlay after the built-in table; loaded at attach,
   reloaded by the patch-file watcher (the same watcher that powers the Auto
   level's instant evaluation).
2. **Draw-path application** — `ClassifyRootWindow` / `OnRootHooksAttach`
   resolve a patched class's `profile` to a `HookSpec` list and append it to
   the window's `RootHookCache` via `AppendRootPaintSpecs`, so
   `PaintDispatcher` channels run the providers the application's real draw
   path needs.
3. **Discovery** — patches are plain files: copyable, reviewable in a PR,
   manageable through the Patch manager (enable/disable per file).

## 11. Safety

- Dual architecture: Studio and probe build x86 and x64; both InjectMap
  slots are inspected.
- Targets at higher integrity than Studio are reported as "requires elevated
  Studio", never force-injected.
- Hard refusals: protected processes, critical system processes,
  `ProcessBlockList`, Studio's own process.
- Probe lifetime is bounded by the session; pipe loss, Studio exit, or
  target detach tears down every subclass and detour.
- Patch files cannot install hooks by themselves — only platform-shipped
  profiles apply.
