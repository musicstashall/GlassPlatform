# GlassCore::Text

**Related code:** `GlassShared/include/GlassInkAlphaCapsule.h`, `GlassCore/.../RenderText.*`, `GlassSettings/` (“Text” page, ink wizard)

## GlassCore::Text — settings tree (registry and UI)

Sources: `GlassShared\include\GlassInkAlphaCapsule.h`, `GlassCore\Include\Subsystems\RenderText.h`, and the `ExtTextOutWithAlpha` / `RenderTextInkDispatch` implementation in `RenderText.cpp`. The **GlassSettings** UI (`GlassSettings/Core/Text/`, `GlassSettings/TextWizard/`) mirrors the capsule. The draft in RAM applies to **all** input fields under the settings host window (`GlassCore_SetRenderTextPreviewCapsule` / `GlassCore_ClearRenderTextPreview`).

**Two independent levels (do not confuse them):**

1. **Global Glow** — the `GlobalTextGlow` structure (separate `GlobalTextGlow` registry key, REG_BINARY): `glowEnabled`, radius/intensity in ‰, `glowColor`, `glowSpreadMode` (0…2). It is **not** part of `ProfilePayload` single/dual. In rendering, `glowColor == 0` is treated as `GetSysColor(COLOR_WINDOW)`. Used **for text in controls** (theme, `DrawTextWithAlpha` / uxtheme #126, `IsInkGlowEffectActive`, IAT `DrawTextExW` in ListView, Button, etc.). The outer group on the **Text** page in **GlassSettings** configures this level; live preview uses the RAM capsule without writing to the registry.

2. **Pseudo-Glow / outline (`ExtTextOut`)** — `ProfilePayload` fields: `pseudoGlowEnabled`, `pseudoGlowRadiusThousandths` (0…1000 = 0…1 px), `pseudoGlowIntensity` (0…255). This is only **additional** post-processing on premultiplied output after the single/dual DIB in **`ExtTextOutWithAlpha`**: the smoothing color is the **text color**. It is the third **nested** `TabControl` tab in the profile settings block.

**Other profile fields:** `coverageGammaThousandths` (Gamma subtab, UI **250…5000** ‰), `targetBlendAlpha` (Blending subtab). Deprecated slots (preserve, fringe, etc.) are written with neutral values; see `WriteNeutralDeprecatedInkSlots` in the capsule header.

### Coverage gamma: UI and dual-pass

| Layer | Behavior |
|---|---|
| **Slider / REG_BINARY** | Unified range **250…5000** ‰ (`InkCapsuleQuery::kUiGammaMinThousandths` … `kUiGammaMaxThousandths`). The capsule value is what the user sees. |
| **Dual-pass rendering** | When applying a profile for dual-pass (the “Two-pass” mode, “Auto”, `ScopedAutoEditInkProfile` with `useDualPassPath`), effective gamma = **stored × 2** (`kDualPassCoverageGammaMultiplier`), capped at **10000** ‰; see `EffectiveCoverageGammaThousandths`. This is **not** shown on the slider. |
| **Single-pass** | No multiplier is applied. |

**“Auto”** is the factory baseline (`EnterAutoMode` / `kFactoryUserProfileSingle` + `kFactoryUserProfileDual`); the engine chooses the single/dual path. Switching **single pass ↔ dual pass** does **not** apply presets: sliders retain their current values; the only dual-pass difference is the runtime ×2 gamma.

Factory dual: capsule value **1775** ‰ (slider) → effective **3550** ‰ in dual-pass; **pseudoGlowEnabled=1**, R/I **610 / 113**.

Constants and clamp: [`GlassShared/include/InkCapsuleQuery.h`](../../GlassShared/include/InkCapsuleQuery.h). Runtime application: `ApplyProfileInkGenerationToGlobals` / `g_ExtTextOutCoverageGamma` in [`RenderText.cpp`](../../GlassCore/src/Subsystems/RenderText.cpp).

## Edit / TMemo / RichEdit: current background policy

**Code:** `GlassCore/src/Hooks/EditHooks.cpp`, `WndCompat/Root/RootSubclass.cpp`.
This policy concerns existing background operations, not a new text-renderer replacement or selection-range detection.

| Control | When a color fill runs after BLACKNESS |
|---|---|
| Plain Edit and legacy Edit aliases, except exact `TMemo` | RGB differs from black, the current `COLOR_WINDOW`, and the current `COLOR_BTNFACE`. |
| Exact `TMemo`, RichEdit20W / RICHEDIT50W and their marked variants, including `TRichEdit` | RGB differs only from the current `COLOR_WINDOW`. Black and `COLOR_BTNFACE` also go through the alpha brush. |

If this check permits a color fill, its brush uses **A=255** when
24-bit RGB equals the current `GetSysColor(COLOR_HIGHLIGHT)`; otherwise it uses **A=100**.
The comparison is color-only, with no selection-range classifier. The rule is identical for direct `ApplyEditBackgroundRect`, deferred `ReplayMemoBackgrounds`, and confirmed `PrimeMemoSolidBackground`. Priming conditions, clear order,
clip/inset, text DIB, single/dual-pass, and subsequent `tblend` are unchanged;
the brush's A value does not guarantee the final composited window pixel's A.
For exact TMemo, CTLCOLOR preserves the original RGB so a true black background
is not mixed with a substituted transparent `COLOR_WINDOW`; other Edit controls
keep the previous CTLCOLOR policy.

### Deferred task: RICHEDIT50W and TRichEdit selection

**Unresolved; further work is deferred to a separate session at the user's direction.**
Selection in RICHEDIT50W (also called RichEditW50 in reports) and the related VCL
`TRichEdit` remains semi-transparent. Related RichEdit20W also needs separate
testing; an identical internal kind or VCL class name does not prove the DLL version.
Additional RichEdit `FillRect` / `PatBlt` hooks from `f409a21` did not work and were
fully reverted in `9acedca`; do not reintroduce them as an accepted fix.

The user reported selection color `#9BCAEF` in the current light theme, different
from system `COLOR_HIGHLIGHT`. If this is an RGB notation, the corresponding GDI
COLORREF is `0x00EFCA9B`, not `0x009BCAEF`. Microsoft describes
[acetate selection](https://learn.microsoft.com/en-us/archive/blogs/murrays/richedit-colors)
as blending the base selection with the background (typically about 39% COLOR_HIGHLIGHT).
This explains the observed shade; it is not a universal code constant.

For a future session: `EM_GETEDITSTYLEEX` / `SES_EX_NOACETATESELECTION`
reports the mode on a supporting engine, but not the final RGB;
`EM_GETCHARFORMAT(SCF_SELECTION)` / `ITextFont::GetBackColor` returns text
formatting, not UI highlighting, while `GetEffectColor` returns underline colors.
No documented direct getter for the final UI selection color was found.
`GetBkColor(hdc)` in the existing ETO_OPAQUE path gives the actual operation color,
but by itself does not prove that the operation is a selection. Do not hardcode
`#9BCAEF`, a fixed blending ratio, disable acetate, or add a new classifier
without a separately agreed decision. The Edit/RichEdit code is unchanged in this step.
