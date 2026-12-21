# GlassUIStudio — design proposal

**Status:** proposal, no code yet.
**Working names:** earlier drafts called the tool GlassPatchStudio; the product
name is **GlassUIStudio**, patch files stay `*.glasspatch`.
**Related code:** `WndCompat/Tracker/WindowClassifier.h`,
`GlassCore/Include/Core/Intercept/DebugDetourHooks.h`,
`GlassCore/Include/Core/Intercept/IATRegistry.h`,
`GlassCore/Include/Subsystems/PaintDispatcher.h`,
`GlassSettings/Services/WindowProcessPicker.cs`, `LogViewer/` (Win32 UI
precedent), `LogViewer/GlassLogServer.cpp`, `ARCHITECTURE.md`.

## 1. Problem

Some applications draw windows and controls with non-standard class names or with
fully custom rendering. `WindowClassifier` cannot map such class names to a
`ControlKind`, so the window never reaches the matching `*_Attach` handler, no
paint session is established, and GlassPlatform treats the application as
unsupported. The knowledge needed to support such an application (what this class
really is, and through which APIs it draws) currently exists only in developers'
heads after a manual reverse-engineering session.

**GlassUIStudio** is an interactive constructor, in the spirit of Windhawk mod
development but restricted to *data-only glass patches*: it studies a live
application, lets the analyst classify windows and trace their real draw paths,
and emits a patch file that GlassPlatform consumes at attach time.

A patch never contains executable code. It contains declarations (classification
overlays, draw profiles) validated against a fixed catalog shipped with the
platform. This keeps the patch ecosystem safe to share — the deliberate
difference from script-based mod systems.

The tool runs as a **standalone process** (`GlassUIStudio.exe`), not inside
GlassSettings: it injects code into other processes and owns global hotkeys,
which must stay out of the settings application.

## 2. Building blocks already in the repository

| Need | Existing asset |
|---|---|
| Inspect foreign windows (tree, class, styles, rect) | Cross-process Win32: `EnumWindows` / `EnumChildWindows`, `GetClassName`, `GetWindowLongPtr`, `GetWindowThreadProcessId` — all work without injection |
| Crosshair overlay that does not steal focus | `GlassSettings/Services/WindowProcessPicker.cs`: topmost layered `WS_EX_NOACTIVATE` overlay with `IDC_CROSS` — the pattern to port to C++ |
| Classification table | `WindowClassifier::GetControlKind` + `ControlKind` / `WindowRole` |
| Detour catalog for draw tracing | `DebugDetourHooks` slot masks (theme, text, GDI, buffered paint, DWM) — the API list a trace can subscribe to |
| Hook registration without slot conflicts | `IATRegistry` (single-occupant stack, `outOriginal` always the real original), `HookDispatcher`, `TrampolinePool`, `CodePatcher` |
| Paint channel mapping | `PaintDispatcher`: Paint (`BeginPaint`/`EndPaint`), DC (`GetDC`/`ReleaseDC`), Compat DC (`CreateCompatibleDC`/`DeleteDC`), plus post-BeginPaint providers |
| Repaint a control on its owner thread | `WM_GLASS_*` marshalling pattern, e.g. `WM_GLASS_FLYOUT_CLIENT_REFRESH` → `RedrawWindow(RDW_INVALIDATE\|RDW_UPDATENOW\|RDW_ALLCHILDREN)` |
| Append per-window hook sets | `Root::AppendRootPaintSpecs` / `RootHookCache` in `RootWindowHooks` |
| Process discovery | `Local\GlassPlatform.InjectMap.x64/.x86` shared maps (GlassSettings already merges both) |
| Command/event IPC to an injected module | Named-pipe pattern from `GlassLogServer` / `LogViewer` |
| On-demand module load in a target process | `GlassCompat::LoadOptionalModule` pattern (ExplorerCompat / TaskbarCompat lazy load) |
| Win32 tool UI precedent | `LogViewer`: rebar + toolbar, tab strip, `SysListView32` report lists with `LVS_EX_DOUBLEBUFFER`, mono fonts, dark list colors, dialog-based settings surfaces |

## 3. Components

```
GlassUIStudio.exe (new solution project; analyst UI; x64 and x86 builds)
│
│  named pipe \\.\pipe\GlassPlatform.Studio.<pid>   (commands →, events ←)
│
└── GlassProbe.dll (injected into the target on demand; x86/x64 pair)
      ├── TreeAgent      — in-process facts Studio cannot read cross-process
      ├── TraceAgent     — detour session: draw-path recording, aggregation
      ├── RepaintAgent   — owner-thread forced repaint (WM_GLASS-style message)
      ├── ShieldAgent    — optional WH_MOUSE_LL click shield
      └── PinAgent       — optional popup pinning (suppress dismissal messages)
```

- **GlassUIStudio.exe** owns the UI (section 5) and performs all *cross-process*
  work itself: window enumeration, cursor polling, `WindowFromPoint` picking,
  patch editing. It needs the probe only for in-process work: tracing, forced
  repaint, click shield, popup pinning.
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

## 4. UI stack decision: native Win32 (C++)

**Chosen: Win32 common controls, C++, same language as the probe.**

| Option | Verdict | Reason |
|---|---|---|
| **Win32 (chosen)** | Yes | Zero runtime dependencies (.NET, WebView2 runtime) for a diagnostics tool that may run on fresh or locked-down machines; the hard parts of the tool are native anyway (no-activate layered overlays, `RegisterHotKey`, `WH_MOUSE_LL`, injection, pipes); tree/list UI with thousands of HWNDs maps directly to `SysTreeView32` / virtual `SysListView32`; LogViewer is the in-repo precedent; Studio and probe share C++ headers (protocol, detour catalog, `ControlKind` values) with no FFI layer |
| WinUI 3 (.NET 9) | No | Adds a .NET runtime dependency and packaging weight for a data-dense tool whose native interop (overlays, hooks, injection) would be wrapped anyway; would duplicate rather than reuse LogViewer's native UI expertise; mixing an injection tool into the settings UI stack was already rejected by the standalone-process decision |
| WebView2 | No | Adds the WebView2 runtime dependency; browser UI buys nothing for dense native trees/tables and complicates the always-on-top no-activate probe window, global hotkeys, and high-frequency trace updates (bridge overhead per event) |

Implementation notes:

- Main window: `ReBarWindow32` + `ToolbarWindow32`, two-pane horizontal
  splitter (custom drag), `msctls_statusbar32` — the LogViewer layout pattern.
- Tree: `SysTreeView32` with `TVS_EX_DOUBLEBUFFER`, **lazy child population**
  (children fetched on `TVN_ITEMEXPANDED`), filter box rebuilds the visible
  subset. The tree never needs the full 10k-node desktop dump: it is rooted at
  the picked process's windows.
- Trace list: `SysListView32` in report mode with `LVS_OWNERDATA` (virtual
  mode) — tens of thousands of streamed events without control-side buffering.
- JSON view: read-only multiline `EDIT` with a monospace font (Consolas);
  no third-party editor dependency.
- Dark theme: `DWMWA_USE_IMMERSIVE_DARK_MODE` for non-client, `SetWindowTheme`
  for controls, explicit list background/text colors (LogViewer's
  `LogViewerListBgBase` approach).
- Single source of truth for classification: extract the class → `ControlKind`
  mapping into a shared table (data file or generated `.inc` in GlassShared)
  consumed by both `WindowClassifier` and GlassUIStudio, so the Studio's
  "current verdict" display never drifts from the platform.

## 5. Window layout and visual design

### 5.1 Main window

```
┌ Toolbar ─────────────────────────────────────────────────────────────────┐
│ [⌖ Pick target] [◉ Live pick] │ Target: contoso.exe (x64) [Inspect-only] │
│ [▶ Trace] [■ Stop] [↻ Repaint] [📌 Pin] [🛡 Shield] │ Patch: contoso (2) *│
├───────────────┬──────────────────────────────────────────────────────────┤
│ Filter: [____]│ [ Details | Trace | Patch ]                              │
│ ▾ ◧ ContosoWnd │  ┌ Details ───────────────────────────────────────────┐ │
│   ▸ Button▶   │  │ class: FancyCtrl32      verdict: Unclassified ⚠     │ │
│   ◆ FancyCtrl32│ │ style: 0x50010000  ex: 0x0  id: 1042  pid 4242/tid │ │
│   ◇ Static    │  │ rect: (12, 44, 180, 28)  text: "Apply"              │ │
│   ▸ ComboBox▼ │  │ parents: ContosoWnd › Panel1 › FancyCtrl32          │ │
│   …           │  │ [ Classify… ] [ Trace ] [ Repaint ] [ Copy facts ]   │ │
│               │  └─────────────────────────────────────────────────────┘ │
├───────────────┴──────────────────────────────────────────────────────────┤
│ ● Probe attached (x64) · tracing 6 events/s · hotkeys: P pick, D drop    │
└──────────────────────────────────────────────────────────────────────────┘
```

Zones:

1. **Toolbar** — target picker, live-pick toggle, trace controls, popup tools
   (pin, shield), and two status chips: **target state**
   (`No target` → `Inspect-only` → `Probe attached x64/x86` → `Tracing`) and
   **patch state** (`none` / `contoso (2 entries, unsaved)` / `saved`).
   Elevation mismatch shows an amber chip `Elevated target — restart Studio
   elevated` with an action button.
2. **Left pane — window tree.** One node per HWND. Each node shows: expand
   arrow, **kind badge** (colored square), class name, and the window text
   (truncated). Badges are the primary visual language:
   - grey — `Ignored` / not analyzable;
   - amber — **unclassified** (the thing the tool exists for);
   - green — classified (built-in table);
   - blue — classified **by the working patch**;
   - violet — has a recorded draw path (trace attached);
   - red — validation error or trace conflict (slot owned, target hung).
   Selecting a node fills the Details tab. In live-pick mode the tree
   auto-expands and highlights the path root → … → control under the cursor.
3. **Right pane — tabs:**
   - **Details** — fact grid (class, style/exstyle hex, rect, PID/TID, control
     ID, text, parent chain, thread state) plus the classifier verdict with a
     one-line reason ("not in table", "matches patch entry #2", "blocked:
     hard-blocked class"). Action row: `Classify…`, `Trace`, `Repaint now`,
     `Copy facts` (text/JSON for bug reports).
   - **Trace** — before start: mask preset dropdown, `Force repaint`
     checkbox, `Capture stacks` checkbox (phase 3), `Start`. During: live
     virtual list (time, API, caller, rect/part/state, count) with a running
     header `events: N · top caller: fancy.dll+0x2A10`. After `Stop`:
     aggregated **draw-path table** (channel, API, caller, count, first-call
     order bar) and a summary line, e.g. `Paint via BeginPaint · 2 callers ·
     41 calls · 1.8 s`. Action row: `Add to patch`, `Re-check later`
     (registers a regression baseline).
   - **Patch** — live JSON of the working patch with inline validation
     against the catalog (unknown `kind`/`profile` underlined red),
     `Validate`, `Save as…`, `Open folder`, and the list of installed
     `*.glasspatch` files with per-file `enabled` toggles.
4. **Status bar** — session log line (injecting, pipe connected, hotkey
   armed, teardown done), expandable to a full log list (same severity colors
   as LogViewer).

### 5.2 Probe mini-window (the crosshair)

A small (~140×64) topmost layered window built with `UpdateLayeredWindow`
(per-pixel alpha), `WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW`:

- when **idle**: a crosshair ring parked at the screen edge near Studio, or
  hidden (option);
- when **live pick is armed**: the ring follows the cursor with a 6 px offset,
  and a badge under it shows the live hit — `FancyCtrl32 · 0x00050A2C` —
  updated by the 40 ms poll (section 7.2); the badge turns amber while the
  class is unclassified;
- it never takes focus, so an open context menu or dropdown list survives;
- it receives no mouse input of its own during a pick (all decisions come from
  polling and hotkeys), so it can be click-through (`WS_EX_TRANSPARENT`) in
  that state.

### 5.3 Picker overlay (target selection)

Port of `WindowProcessPicker`: full-virtual-screen, nearly invisible layered
`WS_EX_NOACTIVATE` window, cursor `IDC_CROSS`, LMB picks the root window under
the cursor (resolved to exe path + PID + architecture), RMB/Esc cancels,
excluded classes (`Progman`, `WorkerW`, `Shell_TrayWnd`, …) and Studio's own
process are skipped, and a click that lands on an excluded class keeps the pick
active instead of aborting.

### 5.4 Dialogs

- **Classify (modeless)** — stays open while the analyst clicks other tree
  nodes to compare similar controls. Contents: `WindowRole` and `ControlKind`
  selectors (grouped chips: Button / Static / Edit / ComboBox / ListBox /
  menu-like / containers / …), match conditions (`parentClass` text, `styleMask`
  hex, optional `text` pattern), a **live preview** `matches 3 windows in this
  application`, and `Apply to selection` / `Apply to working patch`.
- **Options** — section 6.3.
- **Hotkey cheat sheet** — one-page list of the current bindings (opened with
  F1).
- **Patch manager** — list of files in the patches folder with enable/disable,
  validate, reveal-in-Explorer, and delete (with confirmation).

### 5.5 Visual language summary

- Dark theme by default (light optional); monospace for hex/facts/JSON.
- Status chips are always visible in the toolbar: the analyst never has to
  guess whether the probe is attached or a trace is running.
- Amber = "needs your attention" (unclassified, unsaved patch, elevated
  mismatch), green = "resolved", violet = "measured" (trace data present),
  red = "broken".
- Every destructive or risky action (pin popup, shield, restart elevated) is
  behind an explicit toggle with a short inline explanation tooltip.

## 6. Toolset and options

### 6.1 Toolbar tools

| Tool | Action |
|---|---|
| **Pick target** | Picker overlay → resolves exe/PID/arch, roots the tree |
| **Live pick** | Arms cursor-follow mode (tree path + probe badge); hotkey-toggleable |
| **Trace / Stop** | Starts/stops a detour session on the selected HWND (injects probe on first use) |
| **Repaint now** | One forced `RedrawWindow` pass on the selected HWND (owner thread) |
| **Pin** | Pins the selected popup for N seconds so Studio can be used while it stays open |
| **Shield** | Toggles the `WH_MOUSE_LL` click shield over the probe rect |
| **Classify…** | Opens the modeless classification dialog for the selected node |
| **Patch: Validate / Save** | Catalog validation and `*.glasspatch` export |

Tree context menu (right-click on a node): `Classify as ▸` (quick kind list),
`Trace this`, `Repaint`, `Pin popup`, `Copy class / Copy facts / Copy HWND`,
`Filter to this class`, `Show only this process`.

### 6.2 Hotkeys (all rebindable; defaults chosen not to collide with common app shortcuts)

| Default | Action |
|---|---|
| `Ctrl+Alt+P` | Arm / disarm live pick |
| `Ctrl+Alt+D` | **Drop**: lock the HWND under the cursor (the crosshair release) |
| `Esc` | Cancel live pick / close overlay / abort dialog |
| `Ctrl+Alt+R` | Force repaint of the selected HWND |
| `Ctrl+Alt+T` | Start / stop trace on the selected or last-dropped HWND |
| `F1` | Hotkey cheat sheet |

`RegisterHotKey` is used for everything that must work **while a menu owns the
keyboard focus** (WM_HOTKEY is delivered to the registering thread regardless
of the focused window) — this is what makes drop-while-menu-open reliable.

### 6.3 Options dialog

- **Pick:** poll interval (default 40 ms), probe badge on/off, excluded
  classes list (editable, preset with shell windows).
- **Trace:** default API mask preset (Theme+Text+GDI / Buffered paint /
  All / custom bitmask), forced repaint on by default, stack capture off,
  max buffered events, auto-inject probe on first trace (on).
- **Hotkeys:** rebinding table with conflict detection against registered
  hotkeys.
- **Patches:** folder path (default `%LOCALAPPDATA%\GlassPlatform\Patches`),
  auto-validate on save, auto-enable new files, "verify after save" (phase 3).
- **Safety:** refuse targets above own integrity (default on), refuse
  blocklisted processes (always on, not editable), probe watchdog timeout.
- **Appearance:** dark/light, show HWND hex, show window text column, UI
  language (resources deferred; English UI first).

## 7. Analysis process: interaction walkthroughs

Common preface for every scenario: the analyst works in GlassUIStudio, the
target application stays visible and usable; Studio never steals focus from
the target except through explicit actions (trace start does not focus
anything — it is all cross-process or posted messages).

### 7.1 Scenario A — unknown control in a dialog: classify → trace → patch

| # | User does | Studio does | User sees |
|---|---|---|---|
| 1 | Clicks **Pick target**, clicks the target window | Picker overlay resolves exe/PID/arch; enumerates that process's top-level windows; lazily builds the tree | Overlay crosshair → tree appears; toolbar chip `Inspect-only`; target chip with exe name and arch |
| 2 | Expands nodes, clicks `FancyCtrl32` | Reads facts cross-process (`GetClassName`, `GetWindowLongPtr`, `SendMessageTimeoutW` for text); resolves verdict from the shared class table | Details tab fills; verdict line **`Unclassified ⚠ not in table`**; node badge amber |
| 3 | Clicks **Classify…** | Opens modeless dialog pre-filled with heuristics (`WS_CHILD` → role `Control`, known parent → suggested kind) and counts live matches | Dialog stays open; chips of candidate kinds; `matches 3 windows` preview updates as conditions change |
| 4 | Picks kind `Button`, clicks **Apply to selection** | Writes the entry into the in-memory working patch; re-evaluates verdict for all matching HWNDs | Node badge turns **blue** with `Button`; toolbar chip `contoso (1 entry, unsaved)`; other matching nodes turn blue too |
| 5 | Selects the node, clicks **Trace** (or `Ctrl+Alt+T`) | Injects `GlassProbe.dll` (x64), pipe `hello` handshake, enables the selected detour mask, posts forced repaint to the control's thread | Chip sequence `Injecting… → Probe attached (x64) → Tracing`; Trace tab opens; status bar logs each step |
| 6 | Watches; optionally hovers/presses the real control to exercise interactive states | Streams aggregated events (API, caller module+offset, rect/part/state, channel); counters tick | Live rows appear; header shows `events: N`; hint line: *interact with the control to capture state-dependent draws* |
| 7 | Clicks **Stop** | Ends session, removes all detours, builds the summary (channels, callers, counts, order) | Draw-path table: `Paint · DrawThemeBackground · fancy.dll+0x2A10 · 14`; summary line; `Add to patch` enabled |
| 8 | Clicks **Add to patch**, then **Save** | Appends the `drawPaths` entry; validates against the catalog; writes `%LOCALAPPDATA%\GlassPlatform\Patches\contoso.glasspatch` | Patch tab shows growing JSON, validation OK; chip turns green `saved`; violet badge appears on the node |
| 9 | Runs the app with the platform active | (Platform side) patch overlay classifies the class; draw profile appended to `RootHookCache`; paint session established | The control gets glass — the feedback loop closes |

### 7.2 Scenario B — context menu (focus-dependent)

The constraint: an open menu closes on activation loss and owns the mouse
capture, so click-based picking breaks. Studio solves this with
**no-activate windows + polling + hotkey drop** (details in section 9).

| # | User does | Studio does | User sees |
|---|---|---|---|
| 1 | Presses `Ctrl+Alt+P` (before or after opening the menu) | Arms live pick: 40 ms timer polls `GetCursorPos` → `WindowFromPoint` (ignores capture!) → ancestor walk; probe mini-window shown | Probe ring appears at the cursor with a live class badge; tree enters follow mode |
| 2 | Opens the context menu in the target app (right-click) | Nothing special — Studio windows are no-activate, the menu keeps focus and capture | Menu opens normally and **stays open** |
| 3 | Moves the cursor over menu items | Each poll resolves the item HWND; the tree auto-expands root → … → item and highlights it; badge shows `#32768 · item "Copy"` | Real-time path in the tree; badge color reflects classification state; Details preview updates (throttled) |
| 4 | Presses `Ctrl+Alt+D` (**drop**) | Locks the HWND; cancels follow mode; selects the node; copies full facts | Tree selection jumps to the menu item; status `Picked 0x00050A2C`; the menu may close now — analysis no longer needs it |
| 5 | (Optional) re-arms pick, opens menu again, toggles **Pin** on the menu HWND | Posts pin message to the menu thread; subclass swallows dismissal inputs for N seconds | Menu stays while the user clicks Studio; countdown shown next to the Pin button |
| 6 | Classify / Trace as in Scenario A | For menus the trace typically shows owner-draw flow: `WM_DRAWITEM` scope → `DrawTextW` / `DrawThemeBackground(MENU, …)`; forced repaint invalidates the menu window on its own thread | Draw-path table reflects the menu's real rendering route |

Click-shield (`🛡`) is available for step 2–4 in apps that dismiss the menu on
any foreign click (e.g. if the analyst must click Studio while the menu is
open without pinning): only clicks inside the probe's rect are swallowed,
everything else is passed through untouched.

### 7.3 Scenario C — combobox dropdown list

| # | User does | Studio does | User sees |
|---|---|---|---|
| 1 | Opens the dropdown (mouse down on the combo) | Dropdown `ComboLBox` popup appears; it owns capture; Studio is untouched | Dropdown open, Studio in background |
| 2 | `Ctrl+Alt+P`, moves over the list | Poll resolves `ComboLBox` / `SysListBox32` HWNDs under the cursor, including items | Path `Combo → ComboLBox → item` highlighted live |
| 3 | `Ctrl+Alt+D` over the list (not an item click — hotkey, so no list interaction is triggered) | Locks the dropdown HWND | Selection on the list HWND; details show class, style (`WS_POPUP`), owner combo |
| 4 | Traces while scrolling/hovering inside the list | Trace captures the list's paint channel; user interactions generate real events; shield recommended if Studio must be clicked meanwhile | Events for `DrawThemeBackground(LISTVIEWITEM…)` etc.; scroll-driven repaints visible in the stream |

### 7.4 Scenario D — fully custom-rendered control (no standard GDI/theme calls)

| # | User does | Studio does | User sees |
|---|---|---|---|
| 1 | Traces with the broadest mask (`All`) and exercises the control | Records whatever fires; caller breakdown by module | If almost nothing fires from the app's own modules, summary flags: **`0 theme/GDI calls — custom rendering suspected`** |
| 2 | Reads the caller breakdown / stack samples (if enabled) | Resolves owning modules (`dui70.dll`, `netui.dll`, app's own renderer) | Hints: `dui70 → try profile dui70-background`; `netui → NetUI/UiRibbon handling`; own module → owner-draw likely |
| 3 | Picks the matching catalog profile, saves the patch | Patch references a platform-curated profile; unknown names rejected at validation | Draw-path entry added; violet badge; ready for the platform's profile resolution |

### 7.5 Patch lifecycle, verification, regression

- **Enabled flag:** each patch has `"enabled": true|false`; the Patch tab and
  Patch manager toggle it by rewriting the file; the platform skips disabled
  files.
- **Verify (phase 3):** after saving and restarting the target with the
  platform active, `Verify` reads the target's `InjectMap` slot
  (`moduleBits`, `diagFlags`, subclass statistics) and the platform log tail to
  confirm the classification actually attached — shown as a green/red line in
  the Patch tab.
- **Re-check (regression):** a recorded `callers` baseline is re-traced on
  demand; drift (app updated, different module offsets) is reported as a
  warning so the patch can be refreshed before it silently stops matching.

## 8. Session protocol (sketch)

- Transport: named pipe `\\.\pipe\GlassPlatform.Studio.<pid>`, length-prefixed
  UTF-8 JSON messages, schema field in every message. Aggregation happens in
  the probe, so event volume stays low; a compact binary stream is the
  documented fallback if profiling shows JSON serialization on the hot path.
- Commands (Studio → probe): `hello`, `trace.begin{hwnd, mask, forceRepaint,
  stacks}`, `trace.end`, `repaint{hwnd}`, `pin{hwnd, ms}`, `shield{on/off}`,
  `log.set`, `bye`.
- Events (probe → Studio): `hello{arch, pid, glassLoaded, detoursOwned}`,
  `trace.event{…}` (throttled deltas), `trace.summary{…}`, `log{level, msg}`,
  `warn{code}` (slot conflict, access denied, target hung).
- Teardown: pipe close (any side) → probe restores every detour and subclass
  through the ref-counted teardown path; Studio's watchdog kills a probe that
  misses keepalives for 3 s (crash safety for the target).
- Tree building and cursor polling are **Studio-side only** (no probe needed);
  the probe is required solely for `trace/repaint/pin/shield`.

## 9. Focus-dependent popups: menus, combobox lists

Context menus and dropdown lists close when their owner loses activation, and an
open `TrackPopupMenu` menu owns the **mouse capture**, so naive click-based
pickers break exactly where they are needed most. The design uses three layers;
the first two cover the normal cases.

### 9.1 Primary: non-activating Probe window + polling (no hooks)

- The probe mini-window and all Studio windows are topmost layered
  `WS_EX_NOACTIVATE` — they never take focus, so an open menu or dropdown
  **stays open** while the analyst works.
- Live "tree down to the control under the cursor" does not require receiving
  mouse input: a 40 ms timer polls `GetCursorPos` + `WindowFromPoint` +
  ancestor walk. `WindowFromPoint` is a pure hit-test and **ignores mouse
  capture**, so it still resolves the HWND under the cursor even while the
  menu captured the mouse.
- **Drop** is a global hotkey (`RegisterHotKey`), because a left click while a
  menu is open would be routed to the capturing menu and would close it or
  activate an item. Esc cancels. When no popup is open, a classic
  LMB-on-crosshair drop also works, matching the existing picker UX.

### 9.2 Secondary: click shield (optional `WH_MOUSE_LL`)

For applications that dismiss popups aggressively, an opt-in low-level mouse
hook inside the probe can *swallow* only those clicks whose point lies inside
the probe mini-window's rect, forwarding everything else untouched. It never
re-sends or synthesizes input (no `SendInput` reconstruction), so app behavior
outside the shield is unchanged. Caveat surfaced in the UI: UIPI blocks the hook
for higher-integrity targets; Studio then offers "restart elevated" or disables
the shield.

### 9.3 Tertiary: popup pin (explicit, labeled risky)

"Pin popup for N seconds": the probe posts a marshal message to the popup's
owner thread, subclasses it there, and swallows the dismissal inputs
(`WM_ACTIVATE`/kill-focus path, `WM_CLOSE`) for the session. This is the full
capture option, used only when analysis genuinely needs the popup to survive
Studio interaction. Unpinned by timeout or hotkey, always removed before probe
unload (the same cross-thread `RemoveWindowSubclass` discipline as
`WM_GLASS_DETACH_*`).

## 10. Draw-path tracing

### 10.1 What is recorded

For every intercepted call during a trace session:

- API name and arguments summary (rect, part/state, text sample, format flags);
- **channel**: Paint / DC / Compat DC / post-BeginPaint — taken from the
  `PaintDispatcher` session model (`g_dcStack` maps `(HWND, HDC)`, so the event
  is attributed to a concrete HWND even outside `WM_PAINT`);
- **caller fingerprint**: return address → owning module + offset
  (module list snapshot at trace start; symbol-less `module.exe+0x1234`
  first, export-table names when resolvable);
- sequence number and timestamp for call-order reconstruction.

### 10.2 Triggering the paint

`RepaintAgent` posts a Studio-defined message to the window-owning thread
(the established `WM_GLASS_*` pattern) which executes
`RedrawWindow(hwnd, nullptr, nullptr,
RDW_INVALIDATE | RDW_UPDATENOW | RDW_ALLCHILDREN)`. For popup/menu windows
where a normal invalidation does not reach the draw path, a second pass uses
`PrintWindow`/`WM_PRINT` as a fallback trigger. The analyst can also simply
hover/operate the control manually while the trace runs.

### 10.3 Detour registration and conflicts

- The probe registers through `IATRegistry`/`HookDispatcher` like any other
  dispatcher — never by raw IAT writes — so a slot occupied by production
  GlassCore hooks keeps working and `outOriginal` stays the real function.
- When GlassCore is already loaded in the target, the probe prefers a
  **tee mode**: it asks GlassCore (runtime `GetProcAddress`, no link-time
  dependency, per the peer-module rule) to forward paint-session events to the
  probe's pipe instead of installing a second detour on the same export.
- All detours are ref-counted and removed at `trace.end` / probe unload; a
  session never outlives the Studio process (pipe disconnect = emergency
  teardown).

### 10.4 Aggregation

Events are aggregated in the probe as
`(HWND, class, channel, api, caller)` counters plus the first N full samples,
streamed to Studio as throttled deltas. The Trace tab shows, per control class:
which channel it paints through, which APIs in which order, and from which
module the calls originate — the "draw path" the patch will freeze.

## 11. Patch file format (`*.glasspatch`)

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

## 12. Platform consumption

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
   manageable through GlassUIStudio's Patch manager (install/enable/disable
   per file).

## 13. Safety constraints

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

## 14. Phasing

| Phase | Deliverable | Outcome |
|---|---|---|
| **1 — MVP** | Win32 shell (toolbar, tree, details tab, status bar), picker overlay, live pick + hotkey drop (no-activate probe mini-window, polling), classification dialog, working-patch JSON + export, classification overlay loader in `WindowClassifier` | Unknown class names become classifiable; platform attaches glass to them |
| **2 — Traces** | `GlassProbe.dll` (`TraceAgent`/`RepaintAgent`), pipe protocol, Trace tab (live list + draw-path summary), `drawPaths` patches, profile resolution in `RootWindowHooks`, shared single-source class table | Custom-rendered apps get working paint sessions |
| **3 — Popups & polish** | Click shield, popup pin, Patch manager + `enabled` toggles, `Verify` via InjectMap/log, `Re-check` regression against `callers`, options dialog complete, hotkey rebinding | Context menus and dropdown analyzable end to end; patches maintainable |

## 15. Open questions

- **Overlay storage:** files only (recommended, shareable) vs. files + a
  registry mirror for faster attach-time reads.
- **Trace depth:** module+offset fingerprints (phase 2) vs. optional stack
  capture (`CaptureStackBackTrace` per event) for harder cases — higher cost,
  better evidence; make it a toggle (default off).
- **UI language resources:** English first; localized resources deferred until
  the tool shape stabilizes.
- **Shared class table format:** generated `.inc` header vs. runtime-parsed
  data file — decide when extracting the table from `WindowClassifier`.
