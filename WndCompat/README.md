# WndCompat

**Related code:** `WndCompat/`

## Key WndCompat subsystems

- **WndHandler** — initial scan of existing windows through `WH_GETMESSAGE` and
  `WM_GLASS_ATTACH_ROOT`; Attach/Detach is driven by events from GlassCompat.
- **WindowClassifier** — `ControlKind::WinForms_*` and
  `ControlKind::Atl_*` / `Wtl_*` distinguish alternative class names from native
  ones. `WinEventHandler` uses separate `case` branches with the same `*_Attach`
  handlers. Supported `ATL:<Win32Class>` superclasses (27 standard
  Win32/ComCtl32/RichEdit classes) route to the corresponding standard
  `ControlKind` branch; `ATL:LISTBOX` and `ATL:ComboLBox` use the popup
  `ComboLBox` path only when `WS_CHILD` is not set (child `ATL:LISTBOX` routes
  to `ControlKind::ListBox`, and embedded `ComboLBox` windows skip flyout/popup
  chrome while retaining popup behavior for desktop-reparented lists that keep
  `WS_CHILD`). `ATL:<hex>` child containers pass through as `WS_CHILD` windows,
  while unrecognized non-hex `ATL:*` / WTL noise is classified as `Ignored`. The
  MMC chart scenario is detected in `RootWindowHooks` using the `ChartGraphClass`
  parent and `wvc`, not arbitrary `ATL:+hex` names. Upward lookup for
  `ChartGraphClass` is memoized per HWND (`GlassPlatform.ChartMemoParent` /
  `ChartMemoResult`); changing the immediate parent invalidates the memo.
- **RootSubclassProc** — root-window subclassing: DWM blur, `WM_ERASEBKGND`,
  `WM_CTLCOLOR*`, Win10 SWCA clipping synchronization
  (`WM_ENTERSIZEMOVE` / `WM_WINDOWPOSCHANGED` / `WM_EXITSIZEMOVE`), and dispatch of
  `WM_GLASS_SWCA_TINT_ANIM` / `WM_TIMER` to interpolate Win11 acrylic tint.
- **ComboLBoxSubclassProc** — ComboLBox subclassing: `WM_PAINT`, `WM_MOUSEMOVE`,
  `WM_VSCROLL`, `WM_MOUSEWHEEL`, `WM_KEYDOWN`.
- **ComboBoxSubclassProc** — ComboBox subclassing: `WM_LBUTTONDOWN` to the
  `AnimateWindow` hook.
- **Controls** — `*_Attach` handlers called from `WinEventHandler`:
  `*Subclass` controls (DateTimePicker, MonthCal, Rebar, Static, TCoolBar, TrackBar)
  install `SetWindowSubclass`; `*Host` controls (Button, Edit, ListView, ToolBar,
  DirectUI, and others) only call `GlassMarkWindow` and track HWNDs.
- **UiDispatcher** — thread-local dispatcher that guarantees execution on the GUI
  thread.

**Source filename convention (`*Host.cpp` vs. `*Subclass.cpp`):**

- **`*Host.cpp`** — window handling without `SetWindowSubclass`; only
  `GlassMarkWindow`, HWND tracking, and event-driven GlassCore calls (for example,
  `ScrollBarHost.cpp`, `IeServerHost.cpp`).
- **`*Subclass.cpp`** — installs a subclass and implements logic in
  `SubclassProc` / `DefSubclassProc`.

Some legacy files may use other names; new files follow this distinction.

## Cross-thread subclass removal

`RemoveWindowSubclass` **must be called from the window-owning thread**. Dedicated
messages are used to request removal from another thread:

| Message | Value | Handler |
|---|---|---|
| `WM_GLASS_DETACH_ROOT` | `WM_APP + 0x202` | `RootSubclassProc` |
| `WM_GLASS_DETACH_COMBOLVOX` | `WM_APP + 0x203` | `ComboLBoxSubclassProc` |
| `WM_GLASS_DETACH_COMBOBOX` | `WM_APP + 0x204` | `ComboBoxSubclassProc` |

During shutdown, `*_DetachAll()` checks the calling thread. For windows owned by
other threads, it uses `SendMessageTimeoutW(SMTO_ABORTIFHUNG, 1000ms)`.

> **Message registry:** `GlassShared/include/GlassMessages.h` is the single
> declaration point for platform `WM_APP` messages. Do not declare these constants
> locally in other files.

## WndCompat implementation constraints

- **Full mode attach gate for controls:**
  `WndCompat::GlassAttachGate::ShouldAttachGlassToHwnd` (`Tracker/GlassAttachGate.*`).
  For an HWND, it checks the root from `GetAncestor(..., GA_ROOT)`. If the root
  class is in the exempt-backdrop list (`Shared::RootBackdropPolicy`), the subtree
  is marked as Glass-disabled in `Shared::GlassHostRegistry`
  (`MarkSubtreeGlassDisabled` / `IsSubtreeGlassDisabled`) and attachment to
  **ordinary** controls under that root is blocked. In modes other than Full, the
  gate always allows attachment (without registry access).
- **Combo-box list popup exception:** a window of class **`ComboLBox`** does not
  inherit this restriction: `ShouldAttachGlassToHwnd` immediately returns `true`
  for it. The drop-down list belongs to the combo-box scenario, rather than to a
  top-level root class such as Rainmeter. The only process-level restriction is
  the absence of injection / `ProcessBlockList` in GlassCompat, not the WndCompat
  gate.
- **WinUI host HWNDs (ExplorerCompat only):**
  `Shared::ExplorerCompatHostPolicy` handles classes such as
  `DesktopChildSiteBridge` and `InputSiteWindowClass` in WndCompat **only** in
  `explorer.exe`. **GlassSettings does not load WndCompat.** See
  [Explorer XAML islands](../ExplorerCompat/docs/ExplorerXamlIslands.md).
- **Shell LightDismiss (Notification Center):**
  `Shell_LightDismissMessageWindow` / `Shell_LightDismissOverlay` are in
  `RootBackdropPolicy::kHardList` (like `Shell_InputSwitch*`); they are not `Root_Attach` or SWCA/DWM cases.
- Call `RemoveWindowSubclass` **only from the window-owning thread**; for another
  thread, use `WM_GLASS_DETACH_*` with `SendMessageTimeoutW`.
- Shutdown detach order: `ComboBox_DetachAll` → `ComboLBox_DetachAll` →
  `Root_DetachAll`.
- Check providers (`GetDropDownEventProvider`, `GetRootEventProvider`) for both
  `nullptr` and `IsShuttingDown()` before calling them.
- Every control has `*_DetachAll` (called during shutdown from
  `Win32ChromeRestore`): `*Host` clears HWND tracking and markers; `*Subclass`
  removes subclasses (`WM_GLASS_DETACH_*` / `RemoveWindowSubclass`).
  `WM_NCDESTROY` in `*SubclassProc` is cleanup on window destruction, not a
  substitute for shutdown.
- **`InternetExplorer_Server`:** `IeServer_Attach` / `Detach` / `DetachAll` only
  track HWNDs and call `GlassMarkWindow` / `GlassUnmarkWindow` (no subclass and
  no `WM_APP` message are used for IE). The marker is removed on
  `EVENT_OBJECT_DESTROY` and by `IeServer_DetachAll` during shutdown.

## User classification patches (`.glasspatch`)

WndCompat loads user-authored JSON patches from
`%LOCALAPPDATA%\GlassPlatform\Patches\*.glasspatch` during `Initialize` — per
process, synchronous, fail-open (any error → empty index; classification is
never affected). A patch re-classifies a window **after** the hard-block list
and **before** the ATL/WTL-noise check (slot 1a in
`WindowClassifier::Classify`). Consult is skipped entirely (one atomic load)
when no rules match the current process.

Format (schema v1):

```json
{
  "schemaVersion": 1,
  "exe": "explorer.exe",
  "name": "optional",
  "author": "optional",
  "rules": [
    {
      "class": "SysListView32",
      "kind": "ListView",
      "role": "control",
      "styleMask": "0x10000",
      "styleClearMask": 3,
      "controlId": 101,
      "parentClass": "WorkerW"
    }
  ]
}
```

- `exe` — process image name, ASCII case-insensitive, no path separators; only
  the matching process loads the file (per-exe pre-filter).
- `class` — normalized class name (`NormalizeWindowClass`), ASCII
  case-insensitive; `kind` must be a `ControlKind` name (58 names, X-macro
  `WNDCOMPAT_PATCH_KINDS` in `Patch/PatchLibrary.cpp`).
- `role` — `control` (requires `WS_CHILD`), `root` (`GA_ROOT == hwnd`),
  `popup` (`WS_POPUP` sanity); default `control`.
- masks — JSON integer or `"0x..."` string, matched against `GWL_STYLE`;
  `styleClearMask` must be clear. `parentClass` compares the normalized parent.
- first match wins (file name ordinal, then rule index). Unknown/duplicate
  keys, invalid UTF-8, floats, depth > 32 are rejected at load.

Limits: 64 files, 64 KB per file, 4 MB total. Protected classes (hard-block
list, tray/desktop/host bridges, `DropDown`, `#32768`, `TApplication`,
`TPUtilWindow`) are rejected at load; runtime guards re-check them at the
consult site.

Reload: `kReloadRenderFlagPatches` (`0x800`, deliberately not part of
`kReloadRenderFlagAll`) → GlassGuiThread calls `WndCompat_ReloadPatches`, or
run `rundll32 <entry>,Main /reloadRenderPatches` (EntryRundll prewarms the
file cache on inject via `PrewarmGlassPatchFiles`). The editor is
`GlassPatchStudio` (WinUI 3). Verification: parser mock
`GlassSetup/tests/glasspatch_schema_mock.py`, contract test
`contributing/tests/test_glasspatch_contract.py`.

## Documentation

| Topic | Document |
|---|---|
| Flyout / PopupIn (GlassCore) | [GlassCore/docs/FlyoutBorderPaintOrder.md](../GlassCore/docs/FlyoutBorderPaintOrder.md) |
| Windows 10 + SWCA: edge clipping and Acrylic | [GlassShared/docs/win10-swca-backdrop.md](../GlassShared/docs/win10-swca-backdrop.md) |
| Windows 11 + SWCA: acrylic title bar and tint animation | [GlassShared/docs/win11-swca-acrylic-titlebar.md](../GlassShared/docs/win11-swca-acrylic-titlebar.md) |
| Live OFF for Root backdrop | [GlassSettings/docs/RootBackdropDisableSequence.md](../GlassSettings/docs/RootBackdropDisableSequence.md) |
| Explorer XAML hosts | [ExplorerCompat/docs/ExplorerXamlIslands.md](../ExplorerCompat/docs/ExplorerXamlIslands.md) |
| Unload / detach | [GlassCompat/docs/GlassCompat-unload.md](../GlassCompat/docs/GlassCompat-unload.md) |

## Subclass removal during platform shutdown

Order: `WndCompat_BeginShutdown` → `ForceDetachAllSubclasses` →
`WndCompat_IsShutdownComplete`.

`ForceDetachAllSubclasses` enumerates top-level windows and their child windows.
`EnumChildWindows` is called once per top-level window; the system callback
recurses through descendants. Subclasses are removed on each window's owning
thread; other threads receive `WM_GLASS_DETACH_*` through `SendMessageTimeoutW`.

This enumeration is required before `FreeLibrary(WndCompat)`: a removed subclass
means no `GWLP_WNDPROC` points into this module, while a remaining pointer can
cause a CFG fail-fast after unload. Therefore, before unloading, `GlassCompat::ExecuteShutdown`
scans process windows (`ScanStaleCallbacksBeforeFree`). If callbacks remain, the
module is kept loaded and the shared platform log reports:
`[Shutdown] <module> kept: stale callbacks in %u windows`.
