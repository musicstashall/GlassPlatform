# Scrollbar Rendering in GlassProject

This document describes the current `ScrollBar` rendering architecture. Part/state policy is implemented by the hooks for individual controls; `ScrollBarDrawTheme` supplies shared drawing primitives.

## Policy ownership

`ScrollBarDrawTheme` is not a centralized part/state router. It provides shared helpers:

- `IsScrollBarTrackBackgroundPart()`
- `IsScrollBarInteractivePart()`
- `TryGetScrollBarDrawRect()`
- `TryDrawScrollBarInteractiveGlass()`
- `DrawScrollBarSizeBoxBlackThenOrig()`
- `LogScrollBarDrawThemeCall()`

Control-specific policy is implemented in:

- `ScrollBarThemeHooks.cpp` (`ComctlScrollBarMyDrawThemeBackground`)
- `ListViewHooks.cpp`
- `TreeViewHooks.cpp`
- `ListBoxHooks.cpp`
- `ComboLBoxHooks.cpp`
- `ComboBoxControlHooks.cpp`
- `DropDownHooks.cpp`

## Rendering by part

### Track backgrounds (`part` 4–7)

Fill the clipped rectangle with `PatBlt(..., BLACKNESS)`.

### Interactive parts (`part` 1, 2, 3, 8, 9)

`TryDrawScrollBarInteractiveGlass()` renders into two 32bpp DIBs:

- baseline: `COLOR_BTNFACE`;
- rendered: `COLOR_BTNFACE` plus the original `DrawThemeBackground`;
- computes `ApplyDiffMask32`, then composites with `GdiAlphaBlend`.

The diff mask currently tolerates small baseline deviations using `kBgColorTolerance = 8`; `effectiveDelta = max(delta - kBgColorTolerance, 0)`, and alpha is derived from `effectiveDelta`.

### Size box (`SBP_SIZEBOX`, `part` 10)

- Root/comctl32 path (`ScrollBarThemeHooks`): paint `BLACKNESS`, then call the original theme draw with `DrawScrollBarSizeBoxBlackThenOrig`.
- Nested controls (ListView/TreeView/etc.): their `ScrollBar` DTB branches paint `BLACKNESS` without calling the original.

ListView and TreeView may draw the corner through COMCTL32 `FillRect(COLOR_BTNFACE)` instead of DTB `part=10`. A dedicated `FillRect` case recognizes the scrollbar-sized square. It requires a solid brush (`LOGBRUSH`, `BS_SOLID`), the expected `COLOR_BTNFACE`, a square rectangle, and a side matching the scrollbar band size within ±1 pixel.

The band size is DPI-aware: `GetSystemMetricsForDpi(SM_CXVSCROLL / SM_CYHSCROLL)` when DPI differs from 96, with `GetSystemMetrics` fallback and a thread-local `dpi -> bandSize` cache. The FillRect hook is installed for both `g_comctl32New` and `g_comctl32Legacy`.

## Lazy comctl32 IAT installation

The IAT hooks are installed lazily on the first eligible call, not when the process starts. Both triggers call `EnsureComctlScrollBarIatIfComctlCaller`:

| Trigger | Call site | Typical HWND | Typical caller (`DetourGetContainingModule`) |
|---|---|---|---|
| `HookBeginPaint` → `onBegin` | `TreeViewHooks`, `ListViewHooks`, `ComboLBoxHooks` (`OnPaintBeginGlobal`; ComboLBox also handles hot/scroll and PrintClient) | `SysTreeView32`, `SysListView32`, `ComboLBox` | `comctl32` (return from `BeginPaint` chain or equivalent) |
| `HookGetDCEx` | `PaintDispatcher::HookGetDCEx` | Window passed to `GetDCEx` (sometimes a parent such as `CabinetWClass`) | `comctl32` or `uxtheme` |

Paint-provider `onBegin` runs **before** the original `BeginPaint` (`PaintDispatcher.cpp`), so the comctl32 IAT can be installed for a tree/list before its first draw after entering `WM_PAINT`. `GetDCEx` provides coverage for themed call chains whose return address is in `uxtheme` and/or whose HWND is not the `SysTreeView32` itself.

Both triggers require:

1. Caller image basename `comctl32.dll` or `uxtheme.dll` (plus supported variants; see `ScrollBarThemeHooks.cpp`).
2. `ScrollBarTheme::ShouldInstallScrollBarIatForHwnd(hWnd)` to accept the HWND: either `GlassIsComctlScrollHost(hwnd)` or a whitelisted `GlassGetWindowKind` (ListView, TreeView, ComboLBox, DirectUI, NetUI, WinForms, etc.).
3. `GlassIsBackdropAllowedForHwnd(hWnd)` to be true.

`GlassShared::GlassMarkComctlScrollHost` is set in `Root_Attach` only in `InjectionMode::Full`, after successful `SetWindowSubclass`, and excludes configured classes such as `ComboBoxEx32`, `Shell_TrayWnd`, and `Shell_SecondaryTrayWnd` (the list is maintained in `RootSubclass.cpp`). It is cleared through `GlassClearComctlScrollHost` alongside `GlassUnmarkWindow` during detach, `WM_GLASS_DETACH_ROOT`, and `WM_NCDESTROY`.

The target-window guard in `ComctlScrollBarMyDrawThemeBackground` prevents patches from affecting unattached windows. The owner is resolved in this order: `WindowFromDC(hdc)`, `PaintDispatcher::GetStackOwnerForDc(hdc)`, then `PaintDispatcher::GetPaintSessionHostHwnd()`. If no owner is found, the call goes to `orig`. The target must be explicitly attached: it must pass `GlassIsBackdropAllowedForHwnd` and have a non-`None` `GlassControlKind`, be marked with `GlassIsComctlScrollHost`, or have a marked `GA_ROOT`. `TPopupListbox` and its parent are excluded. Unattached windows (including third-party dialogs in PopupOnly) always use the original draw path.

When a comctl32 instance unloads, `ModuleHandler` calls `ScrollBarTheme::OnComctl32ModuleUnload`. Core shutdown calls `ScrollBarTheme::ShutdownComctlScrollBarIat`, including from `ScrollBar::Shutdown`.

`ComctlScrollBarMyBitBlt` resolves the original through `ScrollBarTheme::GetComctlScrollBarBitBltOrig` (stack walk plus `g_comctlScrollBarMap`).

## Original-theme call-depth guard

Calls to the real theme `orig` on a memory DC inside `TryDrawScrollBarInteractiveGlass` and `ForwardToOrigWithDepth` are wrapped in `ScrollBarTheme::DrawThemeOrigCallDepth`. This increments the thread-local `IsInsideScrollBarDrawThemeOrig()` counter.

ListView icon `BitBlt` / `StretchBlt` hooks perform alpha compositing. Calls originating from the uxtheme/comctl32 chain during a real `DrawThemeBackground(ScrollBar)` must not be treated as icon transfers. Those hooks therefore call `orig` immediately when `ScrollBarTheme::IsInsideScrollBarDrawThemeOrig()` is true.

## PopupOnly coverage

In PopupOnly, `PaintDispatcher` invokes providers only for explicitly supported attached kinds: `ComboLBox`, `Toolbar`, `MonthCal`, `TrackBar`, `ListView`, and `WinForms_ListView`. An unmarked window (`GlassControlKind::None`) is not dispatched.

TrackBars attached under a ViewControl popup receive paint sessions and the same GDI substitutions as in Full. ListView / WinForms ListView attach is permitted in PopupOnly only when the control is within the ancestor chain of an attached `DropDown` or `ListviewPopup` (up to eight ancestors). This allows those flyout lists to receive the same background and scrollbar treatment as Full while leaving unrelated top-level windows and third-party dialogs untouched.

For these attached lists, `ListViewHooks::OnBeginPaintGlobal` arms the comctl32 `DrawThemeBackground` hook before the `SysListView32` content is drawn. Buffered-paint memory DCs are resolved through the active paint-session host / DC stack owner.

PopupOnly deliberately does not attach an entire common-dialog header “pie” (dialog, Explorer address/breadcrumb area, or navigation toolbar). Native ComboBox dropdown notifications are handled by a narrow `DropDownNotifySubclassProc` sink rather than attaching the foreign dialog root. This preserves stock rendering for unrelated controls while allowing the dropdown's `ComboLBox` to use its attached rendering path.

## DirectUI and fallback behavior

The comctl32 `DrawThemeBackground` hook is the primary ScrollBar handling point. Policy is distributed among the control-specific `*Hooks.cpp` handlers; `ScrollBarDrawTheme.cpp` remains a shared helper layer. For TreeView, `Overall_MyDrawThemeBg` retains a ScrollBar-theme fallback when the IAT map has no entry. DirectUI theme drawing is handled separately in `GlassCore/src/Hooks/DirectUIHooks.cpp`.

## Data flow

```mermaid
flowchart LR
  subgraph cc [comctl32 after Ensure]
    H_DTB[ComctlScrollBarMyDrawThemeBackground]
    H_BB[ComctlScrollBarMyBitBlt]
  end

  subgraph core [Shared ScrollBarDrawTheme primitives]
    TR[Track parts 4-7: PatBlt BLACKNESS]
    INT[Interactive 1,2,3,8,9: DIB BTNFACE diff + blend]
    SZ[Root SIZEBOX: BLACKNESS + orig]
  end

  H_DTB -->|part 4-7| TR
  H_DTB -->|part 1,2,3,8,9| INT
  H_DTB -->|part 10| SZ
  H_DTB -->|other class/fallback| OrigDTB[orig DrawThemeBackground]

  H_BB --> OrigBB[GetComctlScrollBarBitBltOrig → orig BitBlt]
```

## File reference

| Component | Path |
|---|---|
| ScrollBar primitives (diff mask, rect utilities, size-box helper) | `GlassCore/src/Hooks/ScrollBarDrawTheme.cpp` |
| comctl32 IAT map, Ensure, shutdown, BitBlt original | `GlassCore/src/Hooks/ScrollBarThemeHooks.cpp` |
| Public primitive API | `GlassCore/include/Hooks/ScrollBarDrawTheme.h` |
| Public depth/original API | `GlassCore/include/Hooks/ScrollBarTheme.h` |
| Lazy IAT installation | `PaintDispatcher.cpp` (`HookGetDCEx`); plus `onBegin` in `TreeViewHooks.cpp` / `ListViewHooks.cpp` |
| comctl32 unload handling | `GlassCore/src/Module/ModuleHandler.cpp` |
| ComctlScrollHost marker | `GlassShared/include/GlassComctlScrollHost.h`, `WndCompat/Root/RootSubclass.cpp` |
| DirectUI DTB (excluding comctl32 ScrollBar) | `GlassCore/src/Hooks/DirectUIHooks.cpp` |
