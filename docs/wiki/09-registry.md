# 09 · Registry hierarchy, policy resolvers, and `EffectType`

Most settings are stored in `HKCU\\Software\\StanislavKa\\GlassPlatform`. `HKLM` is a fallback for `InstallPath` and some binary text-glow settings. In `AppContainer`, user settings are accessed through `RealUserReg` / `TrayXamlPolicy.v4`.

Resolvers depend on the window type:

- `PartRegistryQuery` — `Menu`, `DropDown`, `ToolTip`, and other popup sections.
- `RootPolicyQuery` + `RootSwcaRegistryQuery` — root settings, including `Root\\Active` and `Root\\Inactive`.
- `TrayXamlPaint` — XAML taskbar regions (`Tray\\Xaml\\*`).

For popup settings, a local value takes precedence; if absent, the root value is used, followed by the OS-version default:

```mermaid
flowchart TB
  Q["PartRegistryQuery · EffectType"] --> P{"Local value in window section?"}
  P -->|"Yes"| LOCAL["Use local value"]
  P -->|"No"| ROOT{"Value at GlassPlatform root?"}
  ROOT -->|"Yes"| FALL["Use root value"]
  ROOT -->|"No"| DEF{"Windows 11+?"}
  DEF -->|"Yes"| D11["Popup default: ET 5 · Modern Acrylic"]
  DEF -->|"No"| D10["Popup default: ET 4 · Classic Acrylic"]
```

## `EffectType` 0–8

| ET | Name | Primary path |
|---:|---|---|
| 0 | Disabled | Backdrop off |
| 1 | Transparent | SWCA `ACCENT_ENABLE_TRANSPARENTGRADIENT` |
| 2 | Solid | SWCA `ACCENT_ENABLE_GRADIENT` |
| 3 | Blur | SWCA `ACCENT_ENABLE_BLURBEHIND` |
| 4 | Classic Acrylic | SWCA `ACCENT_ENABLE_ACRYLICBLURBEHIND` |
| 5 | Modern Acrylic | SWCA Acrylic with `MODERN_ACRYLIC_RECIPE`; Windows 11+ |
| 6 | Acrylic (DWM) | `DWMSBT_TRANSIENTWINDOW` on Windows 11 build 22621+ |
| 7 | Mica | Legacy Mica attribute on build 22001–22620; `DWMSBT_MAINWINDOW` on build 22621+ |
| 8 | Mica Alt | `DWMSBT_TABBEDWINDOW` on Windows 11 build 22621+ |

The UI offers ET 0–8 on Windows 11 and limits Windows 10 to 0–4. Root defaults are ET 6 on Windows 11 and ET 4 on Windows 10; popup defaults are ET 5 and ET 4, respectively. On Windows 10, explicitly configured ET 5–8 fall back to legacy Acrylic. On Windows 11, ET 6/8 fall back to Acrylic before build 22621. For ET 7, the legacy Mica attribute is written on builds 22001–22620 and `DWMWA_SYSTEMBACKDROP_TYPE` (`DWMSBT_MAINWINDOW`) from build 22621. Build 22000 matches neither Mica-attribute path and is not converted to Acrylic by the code. `GradientColor` is not used for ET 6–8 when a system backdrop is selected.

`GradientColor` is stored as `AARRGGBB` and converted to the `ACCENT_POLICY` format for SWCA. Root effect and color can differ for active and inactive windows. `SeparateActiveInactive=1` enables separate values; `0` reads only `Root\\`. If unset, state-specific values enable automatic detection. In split mode, `Root\\Active` / `Root\\Inactive` takes precedence and missing values fall back to `Root\\`.

## Root backdrop and OpenGlass

`Root\\NoBackdrop` is a persistent setting: `1` blocks the backdrop; absent or `0` allows it. `RootBackdropMode` is **not** a registry key; it is a runtime value in the policy snapshot/cache:

| `RootBackdropMode` | Source | Root behavior |
|---:|---|---|
| 0 | `Root\\NoBackdrop=1` | Backdrop suppressed; live-reapply/restore runs |
| 1 | Active DWM/OpenGlass pipeline | DWM backdrop path and border policy |
| 2 | Backdrop allowed, DWM/OpenGlass pipeline inactive | SWCA path and `Active` / `Inactive` root settings |

```mermaid
flowchart TD
  T["Root attach · state change · live reload"] --> M{"RootBackdropMode"}
  M -->|"0 · Off"| OFF["Refresh root/control policy and remove backdrop"]
  M -->|"1 · DWM / OpenGlass"| DWM["Apply DWM root backdrop; preserve OpenGlass chrome"]
  M -->|"2 · SWCA"| R["RootSwcaRegistryQuery: Active/Inactive → Root"]
  R --> E{"EffectType and OS build"}
  E -->|"Win10 · ET 1..4; Win11 · ET 1..5"| S["SetWindowBackdrop · SWCA ACCENT_POLICY"]
  E -->|"Win11 · ET 6/8 · build 22621+"| W["DWM system backdrop attribute<br/>TRANSIENT / TABBED"]
  E -->|"Win11 · ET 7 · build 22621+"| W7["DWM system backdrop attribute<br/>MAINWINDOW"]
  E -->|"Win11 · ET 7 · 22001..22620"| MICA["Legacy Mica attribute 1029"]
  E -->|"Win11 · ET 6/8 before 22621"| F["SWCA Acrylic fallback"]
  E -->|"Win11 · ET 7 · build 22000"| N["No backdrop attribute is written;<br/>no Acrylic fallback is selected"]
  E -->|"Win10 · explicit ET 5..8"| F10["Legacy Acrylic fallback"]
  E -->|"Win10 · ET 1..4"| W10["Blur rect for eligible framed roots;<br/>Acrylic kick if needed"]
```

For a Windows 10 Explorer shell root, `ShouldPreserveWin10ExplorerChromeForOpenGlass` returns true when `RootBackdropMode=1` or the OpenGlass backdrop pipeline is active. SWCA setters and related clipping paths then return, while `RelinquishGlassRootToOpenGlass` clears Glass-owned animation/cache/tracking. This does **not** mean the DWM apply path skips reset: `OnRootDwmBackdropApplyImpl` continues to make DWM blur/frame calls on Windows 10 and marks successfully enabled Glass blur with `GlassPlatform.Win10DwmBlurApplied`. `OnRootDetach` disables only DWM blur carrying that marker; it does not reset OpenGlass margins or NC attributes.

Animation settings `Root\\StateTintAnimation` and `Root\\StateTintAnimationDuration` control supported active/inactive tint transitions. The complete backdrop application matrix, Windows 10 clipping geometry, Acrylic kick, Windows 11 titlebar path, and animation flow are documented in [section 15](15-set-window-backdrop). For every registry key and its inheritance rules, see the [registry reference](https://github.com/musicstashall/GlassPlatform/blob/master/docs/registry.md).

Source: [docs.html · section 09](https://glass-platform.ru/docs.html) · ← [08](08-ipc) · → [10](10-unload)
