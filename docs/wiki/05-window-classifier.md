# 05 · `GlassAttachGate`, six `WindowClassifier` roles, and 21 + 4 handlers

`WndCompat.dll` classifies and handles Win32, WinForms, ATL/WTL, and XAML-bridge windows. The initial `GlassAttachGate::ShouldAttachGlassToHwnd` filter excludes glass-exempt subtrees (`IsHwndBackdropExempt` / `IsSubtreeGlassDisabled`). The eight-step `WindowClassifier::Classify` then assigns an `HWND` to one of six `WindowRole` values and selects an attachment strategy: `*Subclass` (`SetWindowSubclass`) or `*Host` (no subclassing).

```mermaid
flowchart TD
  ENTRY["WinEvent + Initial Scan<br/>EVENT_OBJECT_CREATE · SHOW<br/>WM_GLASS_ATTACH_ROOT (0x201)"] --> GATE{"GlassAttachGate::<br/>ShouldAttachGlassToHwnd<br/>carve-out: ComboLBox · NC CoreWnd · HostPolicy"}
  GATE -->|"Exempt / Subtree disabled"| SKIP["Skip Attach<br/>MarkSubtreeGlassDisabled(hRoot)"]
  GATE -->|"Allow"| NORM["WindowClassifier::Classify<br/>NormalizeWindowClass → Steps 0..7"]
  GATE -->|"CoreWindow / ControlCenter"| SPECIAL
  NORM --> ROOT["Root · Top-Level<br/>GA_ROOT · CabinetWClass / ExploreWClass<br/>SWCA: blur-rect · anim 0x4751 · kick suppress"]
  NORM --> CONTROL["Control (21)<br/>WS_CHILD · WndCompat/Controls/"]
  NORM --> POPUP["Popup (4 families)<br/>Menu #32768 · Tooltip/KbxLabel<br/>ComboLBox · DropDown"]
  NORM --> SPECIAL["Special<br/>CoreWindow / WinUI / MSHTML"]
  NORM --> TRAY["Tray<br/>Shell_TrayWnd / SecondaryTray"]
  NORM --> IGN["Ignored<br/>HardBlock · unknown non-hex ATL:* · Progman subtree"]
  SKIP --> IGN
  TRAY -.->|"WM_GLASS_ENSURE_TASKBAR_COMPAT (0xB02)"| TB["TaskbarCompat"]
  SPECIAL -.-> UI["UICompat (tid-scoped IXDE)"]
  classDef role fill:#1f6feb1a,stroke:#1f6feb;
  class ROOT,CONTROL,POPUP,SPECIAL,TRAY,IGN role;
```

## `WindowClassifier::Classify` steps

| Step | Check | Result |
|---|---|---|
| 0 | `CoreWindow` / `ControlCenter` | `Special` (UWP hosts) |
| 1 | `IsHardBlockedClass` · unknown non-hex `ATL:*` · HostPolicy | `Ignored` |
| 1a | `.glasspatch` user rules (PatchLibrary, first match) | patched `{ WindowRole, ControlKind }` |
| 2 | `Shell_TrayWnd` / `Progman` subtree | `Tray` |
| 3 | Popup: `#32768`, Tooltip | `Popup` |
| 4 | `Special` · `NetUiToolWindow` | `Special` |
| 5 | `WS_CHILD` | `Control` (21) |
| 6 | Soft-blocked (`GA_ROOT` exists) | `Control`, `*Host` strategy |
| 7 | `GA_ROOT` | Explorer / native top-level |

Output: `{ WindowRole, ControlKind }`; `ControlKind` is then refined into 11 `WinForms_*` and 4 `Atl/Wtl` variants. Supported `ATL:<Win32Class>` superclasses (27 standard Win32/ComCtl32/RichEdit classes) route to their corresponding standard `ControlKind` branch; `ATL:LISTBOX` and `ATL:ComboLBox` use the popup path only without `WS_CHILD`, while `ATL:<hex>` containers pass through as `WS_CHILD` windows.

## Attachment strategies

- **18 `*Subclass` handlers** — `SetWindowSubclass` on the native UI thread.
- **5 `*Host` handlers** without subclassing: `ScrollBar` · `TrackBar` · `UpDown` · IE · Tray.

`RootSubclassProc` and `ExplorerRootSubclassProc` also handle the SWCA effect cycle for desktop windows (see [section 09](09-registry)): starting and ticking tint interpolation (`WM_GLASS_SWCA_TINT_ANIM` `0x226` → `WM_TIMER` `0x4751`), deferred Win11 transparent-titlebar reassertion (`WM_GLASS_SWCA_TITLEBAR_REASSERT` `0x227`), synchronizing `DwmpUpdateAccentBlurRect` clipping on `WM_ENTERSIZEMOVE` / `WM_WINDOWPOSCHANGED` / `WM_EXITSIZEMOVE`, and suppressing `WM_WINDOWPOSCHANGED` / `WM_SIZE` during the Win10 1px Acrylic step (`h - 1 ↔ h`).

Unload (2026-09): `PostMessage(WM_GLASS_DETACH_*)` → `RemoveWindowSubclass` on the native thread → `Wait(INFINITE)` → `g_hookInstalled = false` → `ScanStaleCallbacksBeforeFree` (H91). `SendMessage` is prohibited during detach because it can deadlock.

**Safety.** `g_hookInstalled` is cleared **only after** `WaitForSingleObject(INFINITE)`, and `GlassCompat` scans for stale callbacks before `FreeLibrary`.

Source: [docs.html · section 05](https://glass-platform.ru/docs.html) · ← [04](04-gdi-32bpp) · → [06](06-win11-xaml)
