# GlassSettings — Customization Tracking

This subsystem determines which settings count as **customized** relative to “Default,” builds summary text on **Overview**, and participates in the **snapshot baseline** used for unsaved changes / revert.

See also: [GlassSettings-notices.md](GlassSettings-notices.md) (dirty, save, revert), [GlassSettings-hosted-dialog.md](GlassSettings-hosted-dialog.md) (gate + curtain), [GlassSettings-host-glass.md](GlassSettings-host-glass.md) (live DWM and notifications).

---

## Principle

| State | Criterion |
|---|---|
| **Default** | DWORD value is **absent** from the registry (the value/key is not created) |
| **Customized** | DWORD value is **present** in the registry |

`ReadDwordFb` fallback values are **not** used for the Overview counter.

Turning a gate off **deletes** keys from the registry; it does not write a zero DWORD.

---

## Snapshot baseline (`SettingsSnapshot`)

Separate from the Overview counter: the **snapshot taken when the window opens** and **updated on Save** for reverting changes when closing without saving. See the complete [registry snapshot policy](#registry-snapshot-policy) below.

| When | Code |
|---|---|
| Window startup | `SettingsSession.Capture()` — all BWM/DWM partitions |
| Save | `SettingsSession.ApplyCommitScopeAsync` → synchronous `SettingsSnapshot.CaptureScope(scope)` |
| After Glass starts | `ReloadDwmSnapshotBaseline()` — DWM partitions only |
| Tracked keys for a scope | `CommitScopeCatalog.GetTrackedBwmParameters` + `SyncTrackedBwmParameters` / `UpsertParameterSnapshot` |
| Disclosure group | `FlyoutParameterGroup` → upsert only that group's parameters |
| Window close | `SettingsSession.Revert()` when `HasUnsavedChanges` |
| Subtree revert | `CreateSubKey` during restore; `PruneOrphanSubKeyTrees` removes subtrees absent from the snapshot |

---

## Registry snapshot policy

**Source of truth** for baseline/dirty/revert. Make changes only through this section and the corresponding code (`RegistryPaths`, `SettingsSnapshot`, `SettingsSession`).

### When the baseline is captured

| When | Code |
|---|---|
| Window startup (first activation) | `SettingsSession.Capture()` |
| Save | `ApplyCommitScopeAsync` → `CaptureScope` |
| After Glass platform starts | `ReloadDwmSnapshotBaseline()` |
| Theme change (Windows Settings / GS tile / host policy) | `ThemeDwmBaselineSync`: suppress RegWatch → settle fingerprint → `ReloadDwmSnapshotBaselineAsync` (`MainWindow` / `VisualStylesPage`); no yellow Save notice |
| Close without saving | `RevertOnExit()` / `Revert()` |

### Full-capture partitions

| Area | Partition / path |
|---|---|
| DWM | Colorization, Glass, Theme |
| BWM General | Values-only at `GlassPlatform\` |
| BWM Root | `Root\` (recursive) |
| BWM Popup | `Menu\`, `DropDown\`, `ToolTip\` |
| BWM Taskbar | `Tray\` |

### Snapshot exclusions

| Rule | Keys | Behavior |
|---|---|---|
| Direct children of `BwmRoot` | AttachList, BlockList, Crashes, GlassSettings | Not captured, dirty-tracked, or reverted |
| `DisabledList` segment anywhere in a BWM subtree | `Menu\DisabledList`, root `DisabledList`, … | Same |
| UI placement | `GlassSettings` | Filtered during capture/revert |

### Who creates registry entries

| Key | Writer | Purpose |
|---|---|---|
| AttachList | GlassSettings Processes page | Injection allowlist |
| BlockList | GlassSettings Processes page + `ProcessBlockList` | Denylist — no GlassCompat |
| DisabledList | Legacy BWM | Disable effects per process / per part |
| Menu, Root, Tray, … | Customization pages | Appearance settings |
| Crashes, GlassSettings | Service / placement data | Outside the baseline |

---

## Live DWM edits (notifications)

Any UI write to `HKCU\Software\Microsoft\Windows\DWM` that should immediately appear in OpenGlass / DWM must go through `SettingsSession` with **`liveDwm: true`**. Key-based routing: [`DwmLiveReloadKeys`](../../GlassSettings/Core/Platform/DwmLiveReloadKeys.cs); see [host-glass — Notifications](GlassSettings-host-glass.md#рассылка-термин-в-документации-glasssettings).

| Settings | Message |
|---|---|
| `CustomThemeReflection`, `CustomThemeMaterial`, `CustomThemeAtlas` | `WM_THEMECHANGED` (`0x031A`) — immediate |
| Color, opacity, blur, other DWORDs | `WM_DWMCOLORIZATIONCOLORCHANGED` (`0x0320`) |
| `Root\NoBackdrop` → enable (0) + SWCA | `WM_DWMCOLORIZATIONCOLORCHANGED` (through `RootBackdropLiveReload`) |
| `Root\NoBackdrop` → disable (1) | No DWM notification; `RootBackdropReapply \| GlassCore` |

| Method | Notification |
|---|---|
| `WriteDwmDword(..., liveDwm: true)` | 100 ms debounce → colorization (ColorPicker, etc.) |
| `WriteDwmDword(..., liveDwm: true, dwmNotifyImmediate: true)` | Immediate → `WM_DWMCOLORIZATIONCOLORCHANGED` |
| `WriteDwmDwordLivePreview` | Registry + immediate notification without `MarkDirty` (live sliders) |
| `WriteDwmString` / `DeleteDwmValue(..., liveDwm: true)` | Immediate → theme or colorization message based on key |

Transport: `SendNotifyMessage` to the **Dwm** window class (parity with OpenGlassGUI); see [`ReloadRenderService`](../../GlassSettings/Core/Platform/ReloadRenderService.cs).

Examples: Reflection/Material tiles → `WriteDwmString` → `WM_THEMECHANGED`; intensity/parallax/material opacity → `WriteDwmDwordLivePreview`; Reflection opacity rows (OpenGlass) → Auto = delete, From theme = `0xFFFFFFFF`.

---

## Code

| Component | Path | Purpose |
|---|---|---|
| `CustomizationAreaId` | `GlassSettings/Core/Customization/CustomizationAreaId.cs` | Overview section identifiers |
| `RegistryParameterRef` | `GlassSettings/Core/Customization/RegistryParameterRef.cs` | Reference to one BWM / DWM parameter |
| `CustomizationCatalog` | `GlassSettings/Core/Customization/CustomizationCatalog.cs` | Key catalog; `RemoveFlyoutSection`, `GetFlyoutSectionTrackedParameters` |
| `CustomizationTracker` | `GlassSettings/Core/Customization/CustomizationTracker.cs` | Counting, `Describe()` |
| `SettingsSnapshot` | `GlassSettings/Core/Snapshot/SettingsSnapshot.cs` | Capture / revert partitions |
| `CommitScopeCatalog` | `GlassSettings/Core/Snapshot/CommitScopeCatalog.cs` | Partitions and tracked parameters by scope |
| `BwmRegistry` | `GlassSettings/Core/Registry/BwmRegistry.cs` | `DeleteValue` (without CreateSubKey), `DeleteSubKeyTree` |
| `FlyoutAnimRegistry` | `GlassSettings/Core/Flyout/FlyoutAnimRegistry.cs` | `DeleteAll` → removes the `…\Animation` subtree |
| `FlyoutThemeRegistry` | `GlassSettings/Core/Flyout/FlyoutThemeRegistry.cs` | Gradient / border |
| `BwmSectionGate` | `GlassSettings/Core/Settings/BwmSectionGate.cs` | `IsAnyPresent` / `DeleteAll` (values) |
| `RegistrySectionGate` | `GlassSettings/Core/Settings/RegistrySectionGate.cs` | DWM hub gate |

---

## Overview sections

| `CustomizationAreaId` | Registry | Subkey |
|---|---|---|
| `General` | BWM, root | `FlyoutKindDetailPage` (General) |
| `Root` | BWM | `NoBackdrop`, `Root\Active`, `Root\Inactive` |
| `Popup` | BWM | `Menu`, `DropDown`, `ToolTip` |
| `Taskbar` | BWM | `Tray` |
| `DwmColorization` / `DwmGlass` / `DwmTheme` | DWM | Hub/detail pages |

**DWM partitions (UI ↔ snapshot):**

| Partition | Keys (summary) |
|---|---|
| **Colorization** | Colors (`ColorizationColor` / `Override`), opacity/balance, opaque blend, `BlurDeviation`, `GlassOverrideAccent`, `GlassType` |
| **Glass** | `BlurOptimization`, `RoundRectRadius`, `UseDirect3DRendering` |
| **Theme** (Stylization) | Caption, borders, textures/reflections (`CustomTheme*`, `ColorizationGlassReflection*`, `MaterialOpacity`), `CustomThemeAtlas` |

Changes on the Textures page (`DwmReflectionPickerPage`) and Atlases page belong to **Theme**, not Glass.

**Detail-page indicators:** rows/disclosures with `UnsavedScope = SettingsCommitScope.ForDwmKeys(...)`; see [`DwmThemeScopeCatalog`](../../GlassSettings/Core/Snapshot/DwmThemeScopeCatalog.cs). Hub and Overview continue to use `ForArea(DwmTheme)`.

---

## Gate and deletion (required patterns)

### Popup hub — disable an entire section (Menu, DropDown, ToolTip)

Delete the **entire subtree** `HKCU\...\GlassPlatform\<Section>` (including `Animation` and other subkeys):

```csharp
CustomizationCatalog.RemoveFlyoutSection(regSub); // BwmRegistry.DeleteSubKeyTree
SettingsSession.Current.MarkScopeDirty(SettingsCommitScope.ForBwmSubKey(regSub));
```

From the UI: curtain → `ConfirmThenAsync` → operation → `Pop` → `RefreshSessionNoticeProgrammatic`. Reference: `PopupHubPage.OnGateToggledAsync`.

Do **not** delete values individually from the parameter catalog for a hub gate; empty subkeys would remain.

### Animation disclosure (detail / taskbar)

```csharp
FlyoutAnimRegistry.DeleteAll(regSub); // DeleteSubKeyTree Menu\Animation (and equivalents)
SettingsSession.Current.MarkDirty();
```

`BwmRegistry.DeleteValue` does **not** create a missing subkey (`OpenSubKey` only).

### Gradient / border disclosure

```csharp
FlyoutThemeRegistry.DeleteGradient(regSub);
FlyoutThemeRegistry.DeleteBorder(regSub);
SettingsSession.Current.MarkDirty();
```

### Corner disclosure

```csharp
FlyoutCornerRegistry.DeleteAll(regSub);
SettingsSession.Current.MarkDirty();
```

### DWM hub gate

```csharp
RegistrySectionGate.DeleteAll(dwmKeys);
SettingsSession.Current.MarkDirty();
```

Reference: `DwmSettingsHubPage`.

---

## Overview summaries

Text comes only from `GlassSettings/Strings/*/Resources.resw` (`Custom_*`). See [GlassSettings-localization.md](GlassSettings-localization.md).

---

## DWM snapshot exclusions

Capture of `HKCU\Software\Microsoft\Windows\DWM` enumerates **all values** except [`DwmSnapshotExclusions.DwmNeverSnapshotValues`](../../GlassSettings/Core/Snapshot/DwmSnapshotExclusions.cs). Keep the list synchronized with this section.

| Key | Writer | Why excluded |
|---|---|---|
| `AccentColor` | Windows (personalization) | System-owned |
| `AlwaysHibernateThumbnails` | Windows | System-owned |
| `ColorizationGlassAttribute` | Windows DWM | Not in OpenGlass README |
| `ColorizationColor` | Windows (accent / DWM) | Excluded from baseline capture by policy, but included in UI indicators/counts via Colorization catalogs |
| `ColorPrevalence` | Windows (“accent on title bars”) | System-owned |
| `Composition` | Windows | System-owned |
| `EnableAeroPeek` | Windows | System-owned |
| `EnableWindowColorization` | Windows | System-owned |

Included OpenGlass keys are listed in the [OpenGlass README registry reference](https://github.com/ALTaleX531/OpenGlass?tab=readme-ov-file#registry-reference); new release keys are automatically captured by full enumeration.

**Startup sync / Root baseline:** `SettingsSession.SyncRootBackdropBaseline()` after automatic OpenGlass policy, only when `HasUnsavedChanges` is false. See [GlassSettings-host-glass.md](GlassSettings-host-glass.md).

Extension rule: a new **system-owned** key goes into `DwmNeverSnapshotValues` and this table; an OpenGlass key does **not** go into exclusions.

**Primary/Override mirror** (OpenGlassGUI): [`DwmMirrorRegistry`](../../GlassSettings/Core/Dwm/DwmMirrorRegistry.cs) reads/writes the effective key. `ColorizationColor` remains excluded from snapshot, but the `ColorizationColor + ColorizationColorOverride` pair is included in hub/overview/scope logic. Before a UI edit to Primary without Override, call `PrimeDwmKeysFromRegistry`.

---

## Extending the catalog

1. Add keys to `CustomizationCatalog.GetParameters`.
2. Add to `CommitScopeCatalog.GetTrackedBwmParameters` if needed for the snapshot scope.
3. When disabling the gate, delete the same keys / subtrees as the UI.
4. Validate Overview and revert (change → save → disable gate → close without saving).

**Taskbar icon appearance gate:** `Tray\\Xaml\\IconAnimationEffect`, `Tray\\Xaml\\IconAttentionPulse`, `Tray\\Xaml\\IconLaunchBounce`, `Tray\\Xaml\\IconPointerMagnification`, and the legacy `Tray\\Xaml\\IconBounceOnHover` are tracked taskbar parameters. Keep all five in the Taskbar customization catalog and in the exact `Tray\\Xaml` detail scope; disabling the gate removes all five values.

---

## Related documents

- [GlassSettings-detail-cards.md](GlassSettings-detail-cards.md) — gate disclosures
- [GlassSettings-host-glass.md](GlassSettings-host-glass.md) — live reload
- [GlassSettings-notices.md](GlassSettings-notices.md) — notice after a gate action
