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
      ├── TraceAgent     — detour session: draw-path recording, aggregation
      ├── TriggerAgent   — forced repaint / hide-show on the owner thread
      ├── ShieldAgent    — optional WH_MOUSE_LL click shield
      └── PinAgent       — optional popup pinning (suppress dismissal messages)
```

- **GlassUIStudio.exe** owns the UI (section 5) and performs all *cross-process*
  work itself: window enumeration, cursor polling, `WindowFromPoint` picking,
  the highlight frame, patch editing. It needs the probe only for in-process
  work: tracing, triggers (repaint / hide-show), click shield, popup pinning.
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
- Drawing map: custom-drawn GDI panel (owner-draw window, section 10.5) —
  no charting dependency.
- JSON view: read-only multiline `EDIT` with a monospace font (Consolas);
  no third-party editor dependency.
- Dark theme: `DWMWA_USE_IMMERSIVE_DARK_MODE` for non-client, `SetWindowTheme`
  for controls, explicit list background/text colors (LogViewer's
  `LogViewerListBgBase` approach).
- Per-monitor DPI v2 aware (the frame must match element rects on mixed-DPI
  setups).
- Single source of truth for classification: extract the class → `ControlKind`
  mapping into a shared table (data file or generated `.inc` in GlassShared)
  consumed by both `WindowClassifier` and GlassUIStudio, so the Studio's
  "current verdict" display never drifts from the platform.

## 5. Window layout and visual design

### 5.1 Main window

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
   Selecting a node fills the Details tab **and moves the highlight frame in
   the target application to that element** (section 5.2). In live-pick mode
   the tree auto-expands and highlights the path root → … → element under the
   crosshair, in real time.
3. **Right pane — tabs:**
   - **Details** — fact grid (class, style/exstyle hex, rect, PID/TID, control
     ID, text, parent chain, thread state) plus the classifier verdict with a
     one-line reason ("not in table", "matches patch entry #2", "blocked:
     hard-blocked class"). Action row: `Classify…`, `Trace`, `Trigger`,
     `Copy facts` (text/JSON for bug reports).
   - **Trace** — before start: mask preset dropdown (Theme+Text+GDI /
     Buffered paint / All / custom), **trigger selector**
     (`Forced repaint` | `Hide/Show` | `Manual only`), `Capture stacks`
     checkbox (phase 3), `Start`. During: live virtual list (time, API,
     caller, rect/part/state, count) with a running header
     `events: N · top caller: fancy.dll+0x2A10`. After `Stop`: two
     sub-views — **Map** (the drawing diagram, section 10.5) and **Table**
     (aggregated draw-path rows: channel, API, caller, count, first-call
     order bar) — plus a summary line, e.g. `Paint via BeginPaint ·
     2 callers · 41 calls · 1.8 s`. Action row: `Add to patch`,
     `Re-trigger`, `Re-check later` (regression baseline).
   - **Patch** — live JSON of the working patch with inline validation
     against the catalog (unknown `kind`/`profile` underlined red),
     `Validate`, `Save as…`, `Open folder`, and the list of installed
     `*.glasspatch` files with per-file `enabled` toggles.
4. **Status bar** — session log line (injecting, pipe connected, crosshair
   armed, trigger fired, teardown done), expandable to a full log list (same
   severity colors as LogViewer).

### 5.2 Probe: highlight frame + grab crosshair

The Probe is two topmost, no-activate windows that make the element under the
crosshair visible and selectable directly in the target application.

**Highlight frame** — outlines the element being examined:

- `WS_POPUP` with `WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE |
  WS_EX_TRANSPARENT | WS_EX_LAYERED`, created once per session.
- `WS_EX_TRANSPARENT` makes it **click-through**: hit-testing falls through to
  the windows below, so `WindowFromPoint` keeps resolving the real element,
  the target keeps receiving its normal input, and an open menu keeps its
  mouse capture. The frame never interferes with the application.
- **Sized exactly to the element's screen rect**: children via
  `MapWindowPoints(HWND_DESKTOP, …)`, top-levels via
  `DWMWA_EXTENDED_FRAME_BOUNDS` (excludes the drop shadow), per-monitor DPI
  v2. Repositioned on every 40 ms poll with
  `SetWindowPos(…, SWP_NOACTIVATE | SWP_NOOWNERZORDER)` and re-topped
  `HWND_TOPMOST`, so the frame is visible even over occluders, popups, and
  menus.
- **Rendering** — one 32-bpp premultiplied ARGB bitmap through
  `UpdateLayeredWindow`: interior alpha 0 (fully see-through), an optional
  6–8 % tint fill, a 2–3 px border in the state color, and a **corner tag**
  drawn into the same bitmap: `FancyCtrl32 · 180×28`. The bitmap is
  regenerated only when the rect or color changes, so steady hovering costs
  no repaint traffic.
- **Border color = badge semantics**: amber unclassified, green known-class,
  blue patched, violet traced, grey ignored; a brief double-width flash marks
  the drop ("captured").
- **Persistence** — the frame is also the selection marker: it follows the
  crosshair during live pick and then stays on the selected element while the
  analyst reads Details or watches a trace, and jumps when another tree node
  is selected. What is framed = what is analyzed.
- Edge cases: minimized / cloaked / protected elements → frame hidden plus an
  amber status note; full-screen rects clamped to the monitor work area.

<!-- doc-language: allow USER'S ORIGINAL TERM for the grab crosshair handle, kept as a quotation -->
**Grab crosshair (the "целик")** — the arm/drop handle:

- A small (~48×48) layered window with a visible crosshair glyph, parked next
  to Studio (or spawned from the `◎ Grab crosshair` toolbar button), also
  `WS_EX_NOACTIVATE`.
- **Grab:** pressing LMB on it arms live pick. The handle takes mouse capture;
  while captured, `WM_SETCURSOR` goes to the handle, so the **cursor changes
  to the drag-crosshair system-wide** — over any application window — without
  touching system cursor tables. The highlight frame starts following the
  element under the cursor and the Studio tree follows the path live.
- **Drop:** releasing LMB over the target element locks the HWND; by default
  this **starts the analysis immediately** (option `Drop action`:
  `Select + start analysis` (default) | `Select only`).
- **Menu caveat (section 9):** a drag started before a popup opens keeps
  tracking after the popup steals mouse capture (polling still resolves the
  element; the button-up itself is routed to the menu). In that situation the
  drop is the `Ctrl+Alt+D` hotkey — which is why arming with `Ctrl+Alt+P`
  *before* opening a menu is the recommended popup workflow: no capture is
  held by Studio at all, and the popup never notices the pick.

### 5.3 Picker overlay (target selection)

Port of `WindowProcessPicker`: full-virtual-screen, nearly invisible layered
`WS_EX_NOACTIVATE` window, cursor `IDC_CROSS`, LMB picks the root window under
the cursor (resolved to exe path + PID + architecture), RMB/Esc cancels,
excluded classes (`Progman`, `WorkerW`, `Shell_TrayWnd`, …) and Studio's own
process are skipped, and a click that lands on an excluded class keeps the pick
active instead of aborting.

### 5.4 Dialogs

- **Classify (modeless)** — stays open while the analyst clicks other tree
  nodes to compare similar controls (the frame jumps with the selection, so
  candidates can be compared directly in the application). Contents:
  `WindowRole` and `ControlKind` selectors (grouped chips: Button / Static /
  Edit / ComboBox / ListBox / menu-like / containers / …), match conditions
  (`parentClass` text, `styleMask` hex, optional `text` pattern), a **live
  preview** `matches 3 windows in this application`, and
  `Apply to selection` / `Apply to working patch`.
- **Options** — section 6.3.
- **Hotkey cheat sheet** — one-page list of the current bindings (F1).
- **Patch manager** — list of files in the patches folder with enable/disable,
  validate, reveal-in-Explorer, and delete (with confirmation).

### 5.5 Visual language summary

- Dark theme by default (light optional); monospace for hex/facts/JSON.
- Status chips are always visible in the toolbar: the analyst never has to
  guess whether the probe is attached or a trace is running.
- Amber = "needs your attention" (unclassified, unsaved patch, elevated
  mismatch), green = "resolved", violet = "measured" (trace data present),
  red = "broken". The same palette is shared by tree badges, the highlight
  frame border, and status chips — one language everywhere.
- Every destructive or risky action (hide/show trigger, pin popup, shield,
  restart elevated) is behind an explicit control with a short inline
  explanation tooltip.

## 6. Toolset and options

### 6.1 Toolbar tools

| Tool | Action |
|---|---|
| **Pick target** | Picker overlay → resolves exe/PID/arch, roots the tree, frames the picked root window |
| **Grab crosshair** | Spawns/grabs the handle → live pick: frame follows the element, tree path follows live; drop on release or via hotkey |
| **Trace / Stop** | Starts/stops a detour session on the selected HWND (injects probe on first use); pre-filled by the drop |
| **Trigger** | Fires the selected trigger (forced repaint / hide-show) on the selected HWND right now — usable mid-trace to re-exercise the element |
| **Pin** | Pins the selected popup for N seconds so Studio can be used while it stays open |
| **Shield** | Toggles the `WH_MOUSE_LL` click shield over the frame's rect |
| **Classify…** | Opens the modeless classification dialog for the selected node |
| **Patch: Validate / Save** | Catalog validation and `*.glasspatch` export |

Tree context menu (right-click on a node): `Classify as ▸` (quick kind list),
`Trace this`, `Trigger: repaint / hide-show`, `Pin popup`,
`Copy class / Copy facts / Copy HWND`, `Filter to this class`,
`Show only this process`.

### 6.2 Hotkeys (all rebindable; defaults chosen not to collide with common app shortcuts)

| Default | Action |
|---|---|
| `Ctrl+Alt+P` | Arm / disarm live pick (hotkey arm — no capture held; recommended before opening menus) |
| `Ctrl+Alt+D` | **Drop**: lock the HWND under the cursor and start the analysis (same as releasing the grabbed crosshair) |
| `Esc` | Cancel live pick / close overlay / abort dialog |
| `Ctrl+Alt+R` | Fire the selected trigger on the selected HWND |
| `Ctrl+Alt+T` | Start / stop trace on the selected or last-dropped HWND |
| `F1` | Hotkey cheat sheet |

`RegisterHotKey` is used for everything that must work **while a menu owns the
keyboard focus** (WM_HOTKEY is delivered to the registering thread regardless
of the focused window) — this is what makes drop-while-menu-open reliable.

### 6.3 Options dialog

- **Pick:** poll interval (default 40 ms), frame tint/tag on/off, excluded
  classes list (editable, preset with shell windows).
- **Drop action:** `Select + start analysis` (default) | `Select only`.
- **Trace:** default API mask preset (Theme+Text+GDI / Buffered paint /
  All / custom bitmask), default trigger (`Forced repaint` (default) |
  `Hide/Show` | `Manual only`), auto-offer hide/show re-trigger when a
  repaint captures zero events (on; child controls only), `Capture stacks`
  off, max buffered events, auto-inject probe on first trace (on).
- **Hotkeys:** rebinding table with conflict detection against registered
  hotkeys.
- **Patches:** folder path (default `%LOCALAPPDATA%\GlassPlatform\Patches`),
  auto-validate on save, auto-enable new files, "verify after save" (phase 3).
- **Safety:** refuse targets above own integrity (default on), refuse
  blocklisted processes (always on, not editable), probe watchdog timeout.
- **Appearance:** dark/light, show HWND hex, show window text column, UI
  language (resources deferred; English UI first).

## 7. Analysis process: interaction walkthroughs

Common preface: the analyst works in GlassUIStudio, the target application
stays visible and usable; Studio windows never steal focus from the target.
The highlight frame is the continuous "you are here" pointer inside the
application: it follows the crosshair during live pick and marks the selected
element everywhere else.

### 7.1 Scenario A — unknown control: frame → classify → drop → map → patch

| # | User does | Studio does | User sees |
|---|---|---|---|
| 1 | Clicks **Pick target**, clicks the target window | Picker overlay resolves exe/PID/arch; enumerates top-level windows; lazily builds the tree; frames the picked root window | Overlay crosshair → tree appears; toolbar chip `Inspect-only`; **frame outlines the app's root window** with its class tag |
| 2 | Clicks `FancyCtrl32` in the tree | Reads facts cross-process (`GetClassName`, `GetWindowLongPtr`, `SendMessageTimeoutW` for text); resolves verdict from the shared class table | **The frame jumps to that element inside the application**; Details fills; verdict **`Unclassified ⚠ not in table`**; node badge amber, frame border amber |
| 3 | Clicks **Classify…** | Opens modeless dialog pre-filled with heuristics (`WS_CHILD` → role `Control`) and counts live matches | Dialog stays open; kind chips; `matches 3 windows` preview; comparing candidates works by clicking tree nodes — the frame jumps accordingly |
| 4 | Picks kind `Button`, **Apply to selection** | Writes the entry into the working patch; re-evaluates all matching HWNDs | Node badge and **frame border turn blue** on all three matching elements; chip `contoso (1 entry, unsaved)` |
| 5 | Grabs the crosshair (or `Ctrl+Alt+P`), moves over the application | Cursor changes to drag-crosshair; 40 ms poll resolves the element under the cursor; frame follows it; tree auto-expands root → … → element and highlights the path | Live path in the tree; frame + corner tag (`FancyCtrl32 · 180×28`) glide over elements; amber/green/blue border reflects classification state at a glance |
| 6 | **Drops on the element** (release / `Ctrl+Alt+D`) | Locks the HWND (flash on the frame); default drop action starts the analysis: inject `GlassProbe.dll`, pipe handshake, enable default mask, fire the default trigger (forced repaint on the owner thread) | Frame flashes "captured" and stays on the element; chips `Injecting… → Probe attached (x64) → Tracing`; Trace tab streams events |
| 7 | Watches; hovers/presses the real control to exercise interactive states; may press `Trigger` again mid-session | Streams aggregated events (API, caller module+offset, rect/part/state, channel) | Live rows; header `events: N`; hint: *interact with the control to capture state-dependent draws* |
| 8 | If repaint captured nothing: clicks the offered **Hide/Show re-trigger** | (Child controls only) posts hide+show to the owner thread, events start flowing; popups are excluded from this trigger | Amber offer line → events appear; summary updates |
| 9 | Clicks **Stop** | Ends session, removes detours, builds summary | Trace tab shows **Map** (drawing diagram) + **Table**; summary `Paint via BeginPaint · 2 callers · 41 calls · 1.8 s` |
| 10 | **Add to patch** → **Save** | Appends the `drawPaths` entry; validates; writes `%LOCALAPPDATA%\GlassPlatform\Patches\contoso.glasspatch` | Patch tab JSON grows, validation OK; chip green `saved`; violet badge on the node and violet frame border |
| 11 | Runs the app with the platform active | (Platform side) overlay classifies; draw profile appended to `RootHookCache`; paint session established | The control gets glass — the feedback loop closes |

### 7.2 Scenario B — context menu (focus-dependent)

The constraint: an open menu closes on activation loss and owns the mouse
capture (section 9). Recommended sequence uses hotkey arming so Studio holds
no capture at all.

| # | User does | Studio does | User sees |
|---|---|---|---|
| 1 | Presses `Ctrl+Alt+P` **before** opening the menu | Arms live pick with no capture held: 40 ms poll `GetCursorPos` → `WindowFromPoint` (ignores capture!) → ancestor walk; frame shown at current element | Frame + tag appear; tree enters follow mode |
| 2 | Opens the context menu in the target app | Nothing — Studio windows are no-activate; the menu keeps focus and capture | Menu opens normally and **stays open** |
| 3 | Moves over menu items | Each poll resolves the item HWND; frame (topmost, click-through) **outlines the hovered menu item**; tree auto-expands root → … → item | Real-time path in the tree; frame glides over menu items without closing or activating them; tag shows `#32768 · item "Copy"` |
| 4 | Presses `Ctrl+Alt+D` (**drop**) | Locks the HWND; flash; default action starts the analysis (trigger: forced repaint — hide/show is disabled for popups) | Tree selection jumps to the menu item; status `Picked 0x00050A2C`; menu may close now — analysis no longer needs it |
| 5 | (Optional) re-arms, reopens the menu, toggles **Pin** | Pin message to the menu thread; subclass swallows dismissal inputs for N seconds | Menu stays while the user clicks Studio; countdown next to the Pin button |
| 6 | Watches the trace / reads the Map | Trace shows the owner-draw flow: `WM_DRAWITEM` scope → `DrawTextW` / `DrawThemeBackground(MENU, …)` | Map visualizes the menu's real rendering route |

For apps that dismiss the menu on any foreign click, the **Shield** toggles a
`WH_MOUSE_LL` filter that swallows only clicks inside the frame's rect —
everything else passes through untouched.

### 7.3 Scenario C — combobox dropdown list

| # | User does | Studio does | User sees |
|---|---|---|---|
| 1 | Opens the dropdown (mouse down on the combo) | Dropdown `ComboLBox` popup appears; it owns capture; Studio is untouched | Dropdown open; Studio in background |
| 2 | `Ctrl+Alt+P`, moves over the list | Poll resolves `ComboLBox` / `SysListBox32` HWNDs, including items; frame outlines the list, then individual items | Path `Combo → ComboLBox → item` highlighted live; frame glides over the open list |
| 3 | `Ctrl+Alt+D` over the list (hotkey — no list interaction triggered) | Locks the dropdown HWND; analysis starts with repaint trigger | Selection on the list HWND; details show class, `WS_POPUP`, owner combo; trace streams |
| 4 | Scrolls / hovers inside the list during the trace | Real interactions generate real events; shield available if Studio must be clicked meanwhile | Events for `DrawThemeBackground(LISTVIEWITEM…)` etc.; scroll-driven repaints visible in the stream and on the Map |

### 7.4 Scenario D — fully custom-rendered control (no standard GDI/theme calls)

| # | User does | Studio does | User sees |
|---|---|---|---|
| 1 | Drops on the control; trace runs with the broadest mask (`All`) | Records whatever fires; caller breakdown by module | If almost nothing fires from the app's own modules, summary flags: **`0 theme/GDI calls — custom rendering suspected`** |
| 2 | Tries the **Hide/Show re-trigger**, reads caller breakdown / stack samples | Hide/show forces a full re-render pass on the owner thread; owning modules resolved (`dui70.dll`, `netui.dll`, app's own renderer) | Either events appear (map fills) or the diagnosis stands; hints: `dui70 → profile dui70-background`, `netui → NetUI/UiRibbon`, own module → owner-draw likely |
| 3 | Picks the matching catalog profile, saves the patch | Patch references a platform-curated profile; unknown names rejected at validation | Draw-path entry added; violet badge and frame border; ready for profile resolution |

### 7.5 Patch lifecycle, verification, regression

- **Enabled flag:** each patch has `"enabled": true|false`; the Patch tab and
  Patch manager toggle it by rewriting the file; the platform skips disabled
  files.
- **Verify (phase 3):** after saving and restarting the target with the
  platform active, `Verify` reads the target's `InjectMap` slot
  (`moduleBits`, `diagFlags`, subclass statistics) and the platform log tail to
  confirm the classification actually attached — a green/red line in the
  Patch tab.
- **Re-check (regression):** a recorded `callers` baseline is re-traced on
  demand; drift (app updated, different module offsets) is reported as a
  warning so the patch can be refreshed before it silently stops matching.

## 8. Session protocol (sketch)

- Transport: named pipe `\\.\pipe\GlassPlatform.Studio.<pid>`, length-prefixed
  UTF-8 JSON messages, schema field in every message. Aggregation happens in
  the probe, so event volume stays low; a compact binary stream is the
  documented fallback if profiling shows JSON serialization on the hot path.
- Commands (Studio → probe): `hello`, `trace.begin{hwnd, mask, stacks}`,
  `trace.end`, `trigger{hwnd, mode: "repaint" | "hideshow"}`, `pin{hwnd, ms}`,
  `shield{on/off}`, `log.set`, `bye`.
- Events (probe → Studio): `hello{arch, pid, glassLoaded, detoursOwned}`,
  `trace.event{…}` (throttled deltas), `trace.summary{…}`, `log{level, msg}`,
  `warn{code}` (slot conflict, access denied, target hung).
- The highlight frame, cursor polling, and tree building are **Studio-side
  only** (no probe needed); the probe is required solely for
  `trace/trigger/pin/shield`.
- Teardown: pipe close (any side) → probe restores every detour and subclass
  through the ref-counted teardown path; Studio's watchdog kills a probe that
  misses keepalives for 3 s (crash safety for the target).

## 9. Focus-dependent popups: menus, combobox lists

Context menus and dropdown lists close when their owner loses activation, and an
open `TrackPopupMenu` menu owns the **mouse capture**, so naive click-based
pickers break exactly where they are needed most. The design uses three layers;
the first two cover the normal cases.

### 9.1 Primary: no-activate windows + polling (no hooks)

- The highlight frame, the grab handle, and all Studio windows are topmost
  `WS_EX_NOACTIVATE` — they never take focus, so an open menu or dropdown
  **stays open** while the analyst works. The frame is additionally
  `WS_EX_TRANSPARENT`, so input semantics (capture, hover, clicks) are
  completely unchanged for the application.
- Live "tree down to the element under the crosshair" does not require
  receiving mouse input: a 40 ms timer polls `GetCursorPos` +
  `WindowFromPoint` + ancestor walk. `WindowFromPoint` is a pure hit-test and
  **ignores mouse capture**, so it still resolves the HWND under the cursor
  even while the menu captured the mouse.
- **Drop** is a global hotkey (`RegisterHotKey`), because a left click while a
  menu is open would be routed to the capturing menu and would close it or
  activate an item. Esc cancels. When no popup is open, releasing the grabbed
  crosshair works (capture is held by the handle, the cursor shows the drag
  crosshair system-wide, button-up arrives at the handle) — matching the
  grab-and-drop UX.

### 9.2 Secondary: click shield (optional `WH_MOUSE_LL`)

For applications that dismiss popups aggressively, an opt-in low-level mouse
hook inside the probe can *swallow* only those clicks whose point lies inside
the highlight frame's rect, forwarding everything else untouched. It never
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

### 10.2 Analysis triggers

The drop (or the `Trigger` button) fires one of three modes, executed on the
window-owning thread via a posted `WM_GLASS_*`-style message:

- **Forced repaint (default)** —
  `RedrawWindow(hwnd, nullptr, nullptr,
  RDW_INVALIDATE | RDW_UPDATENOW | RDW_ALLCHILDREN)`. For popup/menu windows
  where a normal invalidation does not reach the draw path, a second pass uses
  `PrintWindow`/`WM_PRINT`.
- **Hide/Show** — `ShowWindow(SW_HIDE)` immediately followed by
  `ShowWindow(SW_SHOWNA)` on the owner thread: forces a full re-render pass
  for elements that ignore invalidation (owner-draw, layered, custom
  composited). **Restricted to `WS_CHILD` controls** — for popups and top-level
  windows this trigger is disabled in the UI (it would dismiss or relayout
  them). Labeled as having side effects (layout/reflow may re-run).
- **Manual** — no automatic trigger; the analyst simply operates the control
  (hover, press, scroll) while the trace runs.

If a forced repaint captures zero events, Studio automatically offers a
one-click hide/show re-trigger (child controls only).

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
streamed to Studio as throttled deltas.

### 10.5 The drawing map (Map sub-view)

After `Stop` (and as a live skeleton during the trace) the Trace tab renders
the **drawing map** — the scheme of how the element is drawn:

- Custom-drawn GDI panel (owner-draw, no charting dependency), left-to-right
  flow:
  - **Left column:** the trigger used and the channel(s) observed
    (`Repaint → Paint`, `DC`, `CompatDC` — stacked when several fired);
  - **Nodes:** one box per call site — `DrawThemeBackground` /
    `fancy.dll+0x2A10` — laid out in first-call order, grouped by caller
    module (module name as a lane header, colored consistently with the
    palette);
  - **Edges:** observed succession between call sites, labeled with counts;
    edge thickness scales with count; back-edges and repeats collapse into
    loop badges (`×14`);
- Hover a node → the corresponding Table rows highlight and the argument
  sample appears; click → copy fingerprint / "keep this caller in the patch"
  (feeds `callers` evidence).
- Empty state is itself a diagnosis: a map with no GDI/theme nodes renders the
  `custom rendering suspected` banner with the caller-module hints from
  scenario D.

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
| **1 — MVP** | Win32 shell (toolbar, tree, details tab, status bar), picker overlay, **highlight frame + grab crosshair** (live pick, cursor change, tree path, drop-to-select), classification dialog, working-patch JSON + export, classification overlay loader in `WindowClassifier` | Unknown class names become classifiable; the frame makes selection direct and visual |
| **2 — Traces** | `GlassProbe.dll` (`TraceAgent`/`TriggerAgent`), pipe protocol, drop = select + auto-start analysis, triggers (repaint / hide-show / manual), Trace tab (live list + **Map** + Table), `drawPaths` patches, profile resolution in `RootWindowHooks`, shared single-source class table | Custom-rendered apps get working paint sessions; the drawing map is the analyst's deliverable |
| **3 — Popups & polish** | Click shield, popup pin, Patch manager + `enabled` toggles, `Verify` via InjectMap/log, `Re-check` regression against `callers`, options dialog complete, hotkey rebinding | Context menus and dropdown analyzable end to end; patches maintainable |

## 15. Open questions

- **Overlay storage:** files only (recommended, shareable) vs. files + a
  registry mirror for faster attach-time reads.
- **Trace depth:** module+offset fingerprints (phase 2) vs. optional stack
  capture (`CaptureStackBackTrace` per event) for harder cases — higher cost,
  better evidence; make it a toggle (default off).
- **Map layout:** greedy first-call ordering vs. simple Sugiyama-style layering
  for cyclic successions — decide against real traces in phase 2.
- **UI language resources:** English first; localized resources deferred until
  the tool shape stabilizes.
- **Shared class table format:** generated `.inc` header vs. runtime-parsed
  data file — decide when extracting the table from `WindowClassifier`.
