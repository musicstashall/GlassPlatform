# Tested-Method Matrix — DropDown / ViewControl / ComboLBox Animation Borders

Experiment log for **custom flyout borders during pop-in** across three popup categories (not Menu). Post-uncloak and defer infrastructure are included where they were part of the same branch.

**Reference (works):** NativeTheme Menu — border parts are drawn in the **client area**, so they appear in the DWM thumbnail with `SOURCECLIENTAREAONLY`.

**Architecture constraint:** DWM thumbnail of the real HWND uses `SOURCECLIENTAREAONLY = TRUE`; NC GDI on the real window is **not included** in the animation layer. The real HWND is **cloaked** in the `PopupIn` ctor.

**Current code state (after reverting v3):** backup `2026-06-22_1210` ≈ **v2** (client edge + `PrimeDeferredFlyoutThumbnail` in a memory DC). The post-uncloak pipeline from `2026-06-22_1107` is retained.

See also: [FlyoutBorderPaintOrder.md](FlyoutBorderPaintOrder.md).

---

## Legend

| Symbol | Meaning |
|---|---|
| ✅ | Works / goal achieved for this control |
| ⚠️ | Partial, with caveats |
| ❌ | Does not work or looks wrong |
| 💥 | Regression (flicker, artifacts, broken UX) |
| — | Not applied to this control |
| 🔄 | Reverted |
| 📋 | Documented anti-pattern; do not repeat |

---

## Branch history (backups)

| ID | Backup | Summary | Status |
|---|---|---|---|
| A0 | *(before 2133)* | No defer: `PaintHostBorder` before cloak during animation | 🔄 Original “empty shell” issue |
| A1 | `2026-06-21_2133_defer-border-dropdown` | Added `SetHostBorderDeferred`; no animation border in WndCompat | 🔄 |
| A2 | `2026-06-21_2141_flyout-anim-border-fix` | Defer + **suppress** custom NC (`DefSubclassProc`) | 🔄 |
| A3 | `2026-06-21_2149_flyout-anim-border-fix` | Defer **without** pre-cloak `PaintHostBorder` (skip paint if animating) | 🔄 Base before 2223 |
| A4 | `2026-06-21_2206_flyout-anim-regression-fix` | Pre-cloak `PaintHostBorder` **before** `SetHostBorderDeferred`; black NC suppress while deferred | 🔄 |
| A5 | `2026-06-21_2223_dropdown-thumbnail-fix` | + `SyncClientPaintForThumbnail` pre-animation; custom NC ring while deferred | 🔄 Content regression |
| A6 | `2026-06-21_2235_dropdown-border-scrollbar` | + `PrepareFlyoutThumbnailSource` in `Start()`; `TouchUpHostBorder` post-uncloak; ListviewPopup subclass order | 🔄 |
| A7 | `2026-06-21_2250_revert-to-2149-dropdown` | Reverted to A3 | 🔄 |
| A8 | `2026-06-22_1107_dropdown-post-uncloak-fix` | `OnFlyoutAnimationFinished` + `RefreshFlyoutClientAfterUncloak`; purge stale deferred HWNDs | ✅ Post-uncloak |
| A9 | `2026-06-22_1125_dropdown-anim-border` | GDI NC ring + `WM_PRINT` `PRF_NONCLIENT` (parity with Immersive menu) | 🔄 v1 animation border |
| A10 | `2026-06-22_1147_dropdown-anim-border-v2` | Client-edge `PaintFlyoutClientEdgeBorderForThumbnail` + `WM_PRINT` `PRF_CLIENT`; `PrimeDeferredFlyoutThumbnail` | 🔄 **Current code** |
| A11 | `2026-06-22_1210_dropdown-anim-border-v3` | Backup **before** v3 (state A10) | — |
| A12 | v3 *(no separate backup after merge)* | Unified TLS, real-surface repaint, per-frame `PrintWindow`, suppress `WM_NCPAINT` | 🔄 Reverted 06-22 |

*Branches `2026-06-22_0826` … `1045_immersive-*` were mainly **Menu**; not ported to DropDown.*

---

## Method matrix

### 1. Defer and pre-cloak setup (GlassCore)

| Method | DropDown | ViewControl | ComboLBox | Backup / version | Result |
|---|---|---|---|---|---|
| `PaintHostBorder` **before** cloak with `animation.enable` | ⚠️ | ⚠️ | ⚠️ | A0 | Empty shell wider than client during animation |
| `SetHostBorderDeferred` **without** pre-cloak paint | ❌ | ❌ | ❌ | A2, A3, A8 | System white/blue NC during animation |
| Pre-cloak `PaintHostBorder`, then `SetHostBorderDeferred` | ⚠️ | ⚠️ | ⚠️ | A4, A6 | Correct on real window, but **not in thumbnail** (NC outside client) |
| `ApplyPopupSwcaEffect` + defer only; paint post-uncloak | ⚠️ | ⚠️ | ⚠️ | A3, A8 | Post-uncloak works after A8; no custom border in thumbnail during animation |
| `ApplyBorderEffect` on the **real** HWND in `DropDownPopupIn::SetBackdropEffectForAnimation` (BWM pattern) | — | — | — | BWM `FlyoutAnimation.cpp` | **Not tried** in Glass; BWM draws DWM border on real window during animation |
| Strip DWM border on real window + blur-only overlay (`m_cornerRadius=0`) | ✅ | ✅ | ✅ | A3+ | No “empty” DComp shell; does not solve GDI border in thumbnail |
| `ApplyBorderEffect` / border on `m_backdropWindow` during animation | 💥 | 💥 | 💥 | Early attempts | Outline wider than client thumbnail | 📋 |
| `DWMWA_BORDER_COLOR` on animation overlay from settings (leave real window alone) | ⚠️ | ⚠️ | ⚠️ | A5, A6 | Color on overlay, not in client thumbnail |
| `m_cornerRadius` from `border.cornerType` on DComp clip | ⚠️ | ⚠️ | ⚠️ | A4, A6 | Rounded corners without colored rim; thumbnail border remains a separate problem |

### 2. Border during animation — WndCompat / GDI

| Method | DropDown | ViewControl | ComboLBox | Backup / version | Result |
|---|---|---|---|---|---|
| Suppress custom NC → `DefSubclassProc` while deferred | ❌ | ❌ | ⚠️ | A2, A8 (1125 before fix) | System white/blue NC; ComboLBox scrollbar is OK |
| Black NC fill **without** outline while deferred | ❌ | ❌ | ❌ | A4 (2206) | Erases pre-cloak ring; border is invisible | 📋 |
| Custom GDI NC ring: `WM_NCPAINT` black fill + `PaintFlyoutNcOutlineGdi` | ⚠️ | ⚠️ | ⚠️ | A5, A6, A9 | Fine on real window; **not in thumbnail** |
| Same + `WM_PRINT` + `PRF_NONCLIENT` for thumbnail | ❌ | ❌ | ⚠️ | A9, A10 (before client edge) | NC is excluded by `SOURCECLIENTAREAONLY` |
| **Client edge** `PaintFlyoutClientEdgeBorderForThumbnail` in `WM_PRINT` + `PRF_CLIENT` | ⚠️ | ⚠️ | ⚠️ | A10 | Logs `painted=1`, but `cornerType=0` (TLS); colors wrong |
| Client edge on **real DC**, `WM_PAINT` + `GetDC` fallback | — | 💥 | — | A10 | ViewControl: **two offset borders** remain after animation | 📋 |
| `WM_NCPAINT` while deferred: black fill only, **without** `DefSubclassProc` | 💥 | ⚠️ | 💥 | A12 v3 | ComboLBox gets the **default scrollbar** | 📋 |
| `WM_NCPAINT` while deferred: GDI ring + `DefSubclassProc` (scrollbar) | ⚠️ | ⚠️ | ✅ | A9, A10 | Scrollbar OK; border still is not NC in thumbnail |
| `WM_ERASEBKGND` / `WM_PRINTCLIENT` black `PatBlt` on shell | ✅ | ✅ | — | Long-standing | Removes MonthCal white fringe; not an animation border |
| UAH/DTB border in client (like NativeTheme menu) | — | — | — | — | DropDown shell **does not receive** UAH; not implemented |

### 3. Thumbnail / client synchronization

| Method | DropDown | ViewControl | ComboLBox | Backup / version | Result |
|---|---|---|---|---|---|
| `SyncClientPaintForThumbnail` **before** show / cloak | ⚠️ | ⚠️ | 💥 | A5, A6 | White scrollbars / empty thumbnail / content regression | 🔄 Reverted |
| `PrepareFlyoutThumbnailSource` in `PopupIn::Start()` after show | ⚠️ | ⚠️ | ⚠️ | A6 | ListviewPopup subclass order matters |
| `PrimeDeferredFlyoutThumbnail`: `WM_PRINT` → **memory DC** + `DwmFlush` in `Start()` | ⚠️ | ⚠️ | ⚠️ | A10 | One-time only; does **not** update the live DWM thumbnail |
| `PrintWindow(PW_CLIENTONLY)` **once** in `Start()` | — | — | — | Discussed | Not kept in a backup; animation effect uncertain |
| Per-frame: `GetDC` + client edge + `PrintWindow` + `DwmFlush` in **Animator** | 💥 | 💥 | 💥 | A12 v3 | **Flicker every frame** | 🔄 📋 |
| `PrimeFlyoutNcBlackBeforeCloak` (black NC before `CreateDropDownPopupIn`) | ⚠️ | ⚠️ | ⚠️ | A12 v3 | Suppresses system NC; did not add a border to thumbnail | 🔄 |
| DComp border visual over thumbnail (does not mutate HWND) | — | — | — | — | **Not tried** (v4 candidate) |
| Remove `SOURCECLIENTAREAONLY` from thumbnail | — | — | — | — | **Not tried**; alignment risk |

### 4. Context and TLS

| Method | All three | Backup / version | Result |
|---|---|---|---|
| `inline thread_local g_dropDownCtx` in `DropDownContext.h` (GlassCore + WndCompat static lib) | ❌ | A10 | **Two TLS copies**: WndCompat reads zeros → `cornerType=0` |
| Single `g_dropDownCtx` in `WndCompat/.../DropDownContext.cpp` + `WndCompat_SetDropDownContext` | ⚠️ | A12 v3 | Fixes TLS; reverted with v3 |
| Fresh `QueryBorderContext` post-uncloak (not stale `g_dropDownCtx`) | ✅ | A6 `TouchUpHostBorder` | Needed for touch-up; not full `PaintHostBorder` |

### 5. Post-uncloak

| Method | DropDown | ViewControl | ComboLBox | Backup / version | Result |
|---|---|---|---|---|---|
| Only `PaintDeferredFlyoutBorderIfNeeded` / `PaintHostBorder(FrameOnly)` | ⚠️ | ⚠️ | ⚠️ | A3 | Content sometimes gets erased |
| Full `PaintHostBorder` (with `ApplyBorderEffect` + `WM_NCACTIVATE`) post-uncloak | 💥 | 💥 | 💥 | A5, A6 | Wipes client / flicker | 📋 |
| `TouchUpHostBorder` (GDI ring, no DWM refresh) | ⚠️ | ⚠️ | ⚠️ | A6 | Less client wipe; replaced by A8 pipeline |
| `OnFlyoutAnimationFinished`: deferred border → **always** `RefreshFlyoutClientAfterUncloak` → clear defer | ✅ | ✅ | ✅ | A8 | User confirmed post-uncloak bug resolved |
| `PostMessage(WM_GLASS_PAINT_FLYOUT_HOST_BORDER)` after uncloak | 💥 | 💥 | 💥 | Early Menu branches | Flicker | 📋 |
| `RefreshFlyoutFrameAfterUncloak` painting from worker `Finish()` | 💥 | 💥 | 💥 | Before A8 | Flicker / wrong thread | 📋 |
| `PurgeDeadHostBorderDeferredHwnds` on HWND reuse | ✅ | ✅ | ✅ | A8 | Defer-set infrastructure |

---

## Control summary (border in thumbnail during animation)

| Control | Best tested approach | Typical failure | Open issue |
|---|---|---|---|
| **DropDown** (ListviewPopup shell) | Client edge v2 is theoretically correct | NC GDI (v1); TLS `cornerType=0`; white NC when suppressed | TLS fix + live-thumbnail update without per-frame repaint |
| **ViewControl** | Same + **no** `WM_PAINT` / `GetDC` fallback | Two persistent borders (v2+v3) | Same as DropDown; synchronize Toolbar through PaintDispatcher |
| **ComboLBox** | `WM_NCPAINT`: ring + `DefSubclassProc` | v3 without `DefSubclassProc` → default scrollbar; v3 flicker | Client edge only in capture path; scrollbar is required |

---

## Symptoms ↔ methods (quick lookup)

| Symptom | Likely cause | Version |
|---|---|---|
| Empty shell wider than content | `PaintHostBorder` / DWM border before cloak or on backdrop | A0 |
| White/blue NC during animation | `DefSubclassProc(WM_NCPAINT)` while deferred without custom ring | A2, A3 |
| Border on real window, absent during animation | NC excluded by `SOURCECLIENTAREAONLY` | A4–A9 |
| Wrong border corner/color | Duplicate TLS `g_dropDownCtx` | A10 |
| Flicker every frame | Per-frame `PrintWindow` in Animator | A12 v3 |
| Default ComboLBox scrollbar | `WM_NCPAINT` without `DefSubclassProc` | A12 v3 |
| Two ViewControl borders after animation | Client edge on persistent real DC | A10 |
| Content erased after animation | Missing `RefreshFlyoutClientAfterUncloak` | Before A8 |
| Content erased immediately after animation | Full `PaintHostBorder` post-uncloak | A5, A6 |

---

## Candidates (not tried on DropDown categories)

1. **DComp border ring** around the thumbnail visual (color/radius from settings) — no GDI on the cloaked HWND.
2. **Unified TLS** + client edge **only** in `WM_PRINT` / `WM_PRINTCLIENT`, with no real-surface fallback.
3. A **single** `PrintWindow` on the deferred→live transition (uncloak), not in Animator.
4. BWM path: `ApplyBorderEffect` on the real window during animation — deliberate A/B test against defer+GDI (rejected in Glass due to empty shell, but BWM behaves differently).
5. Disable `SOURCECLIENTAREAONLY` — only with an alignment prototype.

---

## Related files

| Area | Files |
|---|---|
| Defer state | `GlassCore/src/Subsystems/FlyoutFrame.cpp` |
| Show / attach | `GlassCore/src/Hooks/DropDownHooks.cpp`, `ComboLBoxHooks.cpp` |
| Animation | `GlassCore/src/Subsystems/Animation.cpp` |
| Subclass | `WndCompat/Popup/DropDown/*.cpp`, `ComboLBox/ComboLBoxSubclass.cpp` |
| GDI helpers | `GlassShared/src/MenuUtils.cpp` |
| Phase ordering | [FlyoutBorderPaintOrder.md](FlyoutBorderPaintOrder.md) |

---

*Updated: 2026-06-22. For any new attempt, add a row to the matrix and the backup ID to `_backups/`.*
