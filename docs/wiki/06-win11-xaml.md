# 06 · Explorer WinUI 3 IXDE (Zones 3/4) and six TaskbarCompat surfaces

On Windows 11, Explorer's address bar and tabs, as well as the taskbar, are rendered inside XAML Islands using `Microsoft.UI.Xaml` and DirectComposition (**IXDE**). `ExplorerCompat` finds opaque brushes in the visual tree (Zones 3/4); `TaskbarCompat` controls six taskbar surfaces, border mode, and corner radius.

The website presents this as an interactive **3D layer stack** with an “Exploded / Assembled” toggle. Mermaid cannot render isometric diagrams, so this page shows the same composition order as arrows from front to back (bottom to top).

```mermaid
flowchart BT
  L1["01 · DWM CORE<br/>DWM Composition Backdrop<br/>Blur / Acrylic / Mica · EffectType 0..8"]
  L2["02 · WIN32 HWND<br/>ShellTabWindowClass · DirectUIHWND · Shell_TrayWnd<br/>WndCompat / GlassCore"]
  L3["03 · EXPLORER IXDE · ExplorerCompat<br/>Zone 4: Tabs + Sidebar<br/>Zone 3: CommandBar + AddressBar<br/>RestoreExplorerChrome()"]
  L4["04 · TASKBAR XAML · TaskbarCompat<br/>6 surfaces · BorderDrawMode · CornerType"]
  L1 --> L2 --> L3 --> L4
  classDef system fill:#8b949e1a,stroke:#8b949e;
  classDef native fill:#1f6feb1a,stroke:#1f6feb;
  classDef xaml fill:#3fb9501a,stroke:#3fb950;
  class L1 system;
  class L2 native;
  class L3,L4 xaml;
```

## Six `TaskbarCompat` surfaces

| Surface | Contents |
|---|---|
| Widgets | Widgets on the left |
| Start / TaskList | Start button and task list |
| SystemTray + Overflow | Tray, clock, hidden icons |
| Preview | Task previews (`LivePreview`) |
| Menu | Taskbar context menus |
| Tooltip | Tooltips |

## Rendering modes

| Setting | Values | Meaning |
|---|---|---|
| `Tray\\BorderDrawMode` | `0` — DWM / SWCA, `1` — XAML | Which component draws the taskbar border |
| `Tray\\Xaml\\SeparateZones` | `0` — unified, `1` — three zones | Divide the background into zones |
| `Tray\\Xaml\\CornerType` | `0..5` | 0 — system 0 px; 1 — square; 2 — 8 px `ROUND`; 3 — 4 px `ROUNDSMALL`; 4 — 16 px (XAML only); 5 — `h/2` (pill) |

`kIncreasedCornerRadiusDip = 16`, `MaxRound = h/2`, `kZonePadXMaxRound = 12`. A live taskbar simulator for these three settings is available on the website only.

## Retrying TAP installation after `Advise` fails

If `AdviseVisualTreeChange` still fails after brief retries, `TaskbarTapSite` retains the watcher and `IVisualTreeService3` in `g_pendingWatcher` / `g_pendingVts` and schedules another attempt. Timer `kTrayIxdeRetryTimerId` and `WM_GLASS_TASKBAR_IXDE_RETRY` (`WM_APP + 0x907`) call `RetryPendingSession` on the marshal window; backoff is `2 → 4 → 8 → 16 → 20` seconds. Successful `Advise` publishes the active TAP session and resumes patch timers. If no stash exists, retry runs the previous IXDE-install burst.

On stop, active and pending sessions are cleaned up with `RestoreAllFills`, defensive `UnadviseVisualTreeChange`, and `Release`. If the stash is being used by `SetSite`/retry, the owning thread removes it after checking the stop signal. This retry does not update diagnostic `DiagTaskbar`; see [section 14](14-glasssettings-ui-indicators) for its meaning and limitations.

Source: [docs.html · section 06](https://glass-platform.ru/docs.html) · ← [05](05-window-classifier) · → [07](07-appcontainer)
