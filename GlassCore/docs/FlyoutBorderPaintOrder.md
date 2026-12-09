# Flyout NC Border Paint Order (Menu / DropDown / ComboLBox / ViewControl)

This document specifies the **required** ordering for popups with flyout animation (`PopupIn` / `MenuPopupIn` / `DropDownPopupIn`). Violating it causes an “empty frame” during pop-in and/or post-uncloak flicker.

## Why defer is required

The animation is composed of these layers:

1. **Real HWND** — SWCA/backdrop on the menu or DropDown window.
2. **m_backdropWindow** — glass fill over the full rect (DWM corners + border).
3. **DWM thumbnail** — `SOURCECLIENTAREAONLY = TRUE` for content.

If the NC border is drawn on the real window **before cloak**, it is not included in the thumbnail, while the backdrop already shows an outline around the full rect → an “empty shell” wider than the content becomes visible.

**Solution:** while defer is active, block a **second** `PaintHostBorder` / `ApplyBorderEffect` in GlassCore until uncloak; WndCompat draws the custom GDI border on the real HWND (as for Immersive menu). The backdrop overlay provides blur/glass **without** DWM border/corners.

## Shared state (GlassCore)

Per-popup **HWND** (not thread-local — submenu / cascade):

| API | File |
|---|---|
| `FlyoutFrame::SetHostBorderDeferred` | `GlassCore/src/Subsystems/FlyoutFrame.cpp` |
| `FlyoutFrame::IsHostBorderDeferred` | |
| `FlyoutFrame::ClearHostBorderDeferred` | |
| `FlyoutFrame::PaintDeferredHostBorder` | post-uncloak for the DropDown path |
| `Menu::SetFlyoutBorderDeferred` … | thin wrappers over FlyoutFrame (`MenuEvents.cpp`) |

WndCompat providers: `MenuEventProvider::IsFlyoutBorderDeferred`, `DropDownEventProvider::IsFlyoutBorderDeferred` → `FlyoutFrame::IsHostBorderDeferred`.

## Phase 1 — show / attach (before cloak)

```
ApplyPopupSwcaEffect(real hwnd)     // SWCA/DWM on real — always
if (animation will run):
    SetHostBorderDeferred(hwnd, true)
else:
    PaintHostBorder(hwnd, …)          // immediately, no defer
Create*PopupIn(...)                   // PopupIn ctor cloaks the real window
```

| Type | Entry point | Defer condition |
|---|---|---|
| Menu | `MenuEvents::OnPopupSized` | `FlyoutAnimationContext.enable` (part of `"Menu"`) |
| DropDown / ListviewPopup | `DropDownHooks::ApplyDropDownFlyoutAtTarget` | `ctx.animation.enable` |
| ViewControl | `DropDownHooks::OnViewControlAttach` | `ctx.animation.enable` |
| ComboLBox | `ComboLBoxHooks::OnComboLBoxShow` | `schedulePopupIn` (Glass animation **or** SPI combo animation) |

**Do not call** `PaintHostBorder` / `OnPaintFlyoutHostBorder` on the real window while defer is active.

## Phase 2 — during animation

### Why NC GDI is not included in the thumbnail

DWM thumbnail of the real HWND: `SOURCECLIENTAREAONLY = TRUE` (`Animation.cpp`). The real flyout is **cloaked** in the `PopupIn` ctor. `WM_PRINT` with `PRF_NONCLIENT` draws outside the client area → **not visible** in the DComp layer.

Reference implementation: **NativeTheme menu**. While defer is active, `OnPaintFlyoutHostBorder` is blocked; the frame during animation comes from **UAH/DTB** (`partId=13/27`) — border parts are drawn in the client area and therefore included in the thumbnail.

DropDown shell does not receive UAH → equivalent: **client edge** via `WM_PRINT` + `PRF_CLIENT`.

### Backdrop overlay (`*PopupIn::SetBackdropEffectForAnimation`)

- `m_backdropWindow`: `ApplyBackdropEffect` only (no `ApplyBorderEffect`, no border in `ApplyPopupSwcaEffect`).
- Animation `window`: `DWMWCP_DONOTROUND` + `DWMWA_BORDER_COLOR = NONE` (Win11+).
- `m_cornerRadius = 0` (no rounded DComp outline).

### GlassCore — prime the thumbnail

In `PopupIn::Start()`, after showing the overlay and **before** `dcompDevice->Commit()`:

- if `FlyoutFrame::IsHostBorderDeferred(m_flyoutHwnd)` → `SendMessageW(WM_PRINT, hdcMem, PRF_CLIENT | PRF_CHILDREN)` + `DwmFlush()`.

This guarantees that the first thumbnail frame contains the client-edge border.

### WndCompat — client edge while deferred / NC ring otherwise

| Layer | Defer | Path |
|---|---|---|
| **Client edge** (thumbnail) | yes | `WM_PRINT` + `PRF_CLIENT` → `PaintFlyoutClientEdgeBorderForThumbnail` |
| **NC GDI ring** (post-uncloak / no animation) | no | `WM_NCPAINT` / `WM_PRINT` + `PRF_NONCLIENT` |

| Module | Behavior while deferred |
|---|---|
| Menu Immersive / TraverseLog | `WM_NCPAINT` + `WM_PRINT` (`PRF_NONCLIENT`) → black NC fill + outline |
| Menu Classic / NativeTheme | suppress custom NC → `DefSubclassProc`; border from UAH/DTB in client |
| DropDown | `WM_PRINT` (`PRF_CLIENT`) → client edge; `WM_NCPAINT` NC ring (not in thumbnail) |
| ViewControl | same + `WM_PAINT` client-edge fallback (`GetDC`) |
| ComboLBox | `WM_PRINT` (`PRF_CLIENT`) → client edge; `WM_NCPAINT` NC ring + scrollbar |

Outline helpers: `PaintFlyoutClientEdgeBorderForThumbnail` / `PaintFlyoutNcOutlineGdi` / `HandlePopupMenuNonClientBorderColors` using `g_dropDownCtx.border`.

### GlassCore guards

- `FlyoutFrame::PaintHostBorder` — return if defer is active.
- `MenuEvents::OnPaintFlyoutHostBorder` — return if defer is active.

## Phase 3 — post-uncloak (flyout GUI thread)

In `PopupIn::SubclassProc` on `AnimationFinishedMsg` (**before** `RemoveWindowSubclass`):

```cpp
Menu::PaintDeferredFlyoutBorderIfNeeded(hWnd);      // NativeTheme + FlyoutFrame
DropDown::OnFlyoutAnimationFinished(hWnd);          // deferred border + client refresh
```

`OnFlyoutAnimationFinished`: `PaintDeferredFlyoutBorderIfNeeded` (if defer is still active) → **always** `RefreshFlyoutClientAfterUncloak` → `ClearHostBorderDeferred`.

- **Sync** on the flyout thread (`SendMessageTimeoutW` from `~PopupIn`).
- **Do not** use `PostMessage(WM_GLASS_PAINT_FLYOUT_HOST_BORDER)` — flicker regression (phase 2 anti-flicker).
- `MenuPopupIn::RefreshFlyoutFrameAfterUncloak` and `DropDownPopupIn::RefreshFlyoutFrameAfterUncloak` are **no-ops**; do not draw the border from worker `Finish()`.

Post-uncloak flush:

- Menu Classic → `FlyoutFrame::PaintHostBorder(..., FrameOnly)`.
- Menu NativeTheme → `EnsureNativeThemeFlyoutBorder` + `PaintNativeThemePopupNcBorder` (without client `RDW_INVALIDATE`).
- DropDown / ComboLBox / ViewControl → `PaintHostBorder(..., FrameOnly)` + `RefreshFlyoutClientAfterUncloak`.

## Cleanup

| Event | Action |
|---|---|
| `MenuEvents::OnPopupDestroyed` | `ClearHostBorderDeferred` |
| `ComboLBoxHooks::OnComboLBoxDetach` | `ClearHostBorderDeferred` |
| DropDown / ViewControl `WM_NCDESTROY` | `ClearFlyoutBorderDeferred` through provider |

## Anti-patterns (regressions)

| Do not | Why |
|---|---|
| `PaintHostBorder` before cloak when animation is enabled | empty frame in thumbnail/backdrop |
| Black NC fill without outline while deferred (`PatBlt` only) | frame is invisible during animation; regression 2206 |
| `ApplyBorderEffect` / border on `m_backdropWindow` during animation | outline wider than client thumbnail |
| `RefreshFlyoutFrameAfterUncloak` with `Full` flush from worker | post-uncloak “kick” / flicker |
| `PostMessage(WM_GLASS…)` after uncloak for border | duplicates + client invalidation |
| `RemoveWindowSubclass` before post-uncloak paint | paint runs on the wrong thread / border skipped |

## Logs (DBG_IMPORTANT)

- `HostBorderDeferred hwnd=…` — defer was set.
- `PaintDeferredHostBorder` / `PaintDeferredFlyoutBorderIfNeeded` — **after** uncloak.
- `RefreshFlyoutClientAfterUncloak` — post-uncloak client repaint (required).
- `PaintHostBorder … flush=1` (`FrameOnly`) — once post-uncloak, not before `Create*PopupIn`.
- `PaintFlyoutClientEdgeBorderForThumbnail hwnd=… defer=1` — client edge during animation.
- `PrimeDeferredFlyoutThumbnail hwnd=…` — prime via WM_PRINT in `PopupIn::Start`.

## Related files

- [DropDownAnimBorderMatrix.md](DropDownAnimBorderMatrix.md) — matrix of attempted animation-border methods (DropDown / ViewControl / ComboLBox)
- `GlassCore/src/Subsystems/FlyoutFrame.cpp`
- `GlassCore/src/Subsystems/MenuEvents.cpp`
- `GlassCore/src/Subsystems/Animation.cpp` (`MenuPopupIn`, `DropDownPopupIn`)
- `GlassCore/src/Hooks/DropDownHooks.cpp`, `ComboLBoxHooks.cpp`
- `WndCompat/Popup/Menu/MenuSubclass.cpp`
- `GlassShared/src/MenuUtils.cpp` (`PaintFlyoutClientEdgeBorderForThumbnail`)
- `WndCompat/Popup/DropDown/DropDownSubclass.cpp`, `ViewControlSubclass.cpp`
- `WndCompat/Popup/ComboLBox/ComboLBoxSubclass.cpp`
