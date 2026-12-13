# BWM, Acrylic, and Porting to Glass

**Related code:** `GlassCore/src/Hooks/`; donor projects are outside this repository.

### Reference projects (donors)

`D:\VS_PROJECT\BlackWindowManager`
This is the BlackWindowManager solution, used as a source of implementation examples. It is not part of GlassProject, is not compiled, and must not be edited — read-only!
`BWM\DetoursHooks.cpp` is a test module; it is not used in rendering implementations.
`BWM\mmcHooks` is mostly unused and consists of Detours hooks.
`BWM\Restorator...` and `WSB...` are specialized modules for drawing particular windows.

### Acrylic / ExplorerCompat (XAML Diagnostics, taskbar)

For **XAML Diagnostics** and “transparent layer under the taskbar” scenarios in **explorer.exe**, use the Acrylic projects as references — **not** BWM `WinHandler.cpp` (which has no TAP/XAML):

- **`D:\VS_PROJECT\Acrylic\TranslucentTB-release\ExplorerTAP\`** — reference implementation: `tapsite.cpp` (`InitializeXamlDiagnosticsEx`), `visualtreewatcher.cpp` (links `DesktopWindowXamlSource` to content, only `Rectangle` elements named `BackgroundFill` / `BackgroundStroke` under `TaskbarFrame`).
- **`D:\VS_PROJECT\Acrylic\ExplorerBlurMica-main\`** — headers and direction for the UWP vs WinUI dual stack (`InitializeUWPXamlDiagnostics` / `InitializeWinUIXamlDiagnostics` and similar, following `ExplorerBlurMica`).
- **`D:\VS_PROJECT\Acrylic\FileBrowsWindowPatch-master\`** — reference for patching Explorer strips (WinUI): `TAPSite`, `VisualTreeWatcher` with a dedicated thread for `AdviseVisualTreeChange`. **Scrollbar contrast:** FileBrows customizes the GDI strip by replacing `DrawThemeBackground` (`PaintScroll` / `ScrollBar` theme class). Glass uses a **different path**: IAT hooks in **comctl32** (`DrawThemeBackground` + `BitBlt`), installed lazily from `PaintDispatcher::HookGetDCEx` when the caller is **comctl32** and the HWND is whitelisted / `GlassIsComctlScrollHost` (marker from `Root_Attach` in Full mode); theme policy is `ScrollBarDrawTheme`, implementation is `ScrollBarThemeHooks.cpp` (no GDI+). See `docs\ScrollbarRendering.md` for details.

**ExplorerCompat in explorer.exe — unloading:** after `WndCompat_BeginShutdown`, **WndCompat** holds no long-lived COM objects outside the process, so `FreeLibrary` usually unloads the DLL. **ExplorerCompat** connects TAP through `DllGetClassObject` / `InitializeXamlDiagnosticsEx`; WinUI may retain `IUnknown` references to diagnostic objects after `Unadvise`, leaving `DllCanUnloadNow` at `S_FALSE` — the module gets “stuck,” as WndCompat could in the past due to other leaks, but for a different reason (shell COM references, not forgotten subclasses). Forced unloading by utilities is not officially supported; after a correct Stop it is often safe in practice, but this is not guaranteed for every Explorer build. A failed `SendMessageTimeout` to `HWND_MESSAGE` is `DBG_CRITICAL`. After Stop, invalidate WinUI islands and cabinets (`RedrawWindow`, etc.); for `CabinetWClass` / `ExploreWClass`, also use `RedrawWindow` + `SetWindowPos(..., SWP_FRAMECHANGED)` without forcing a DWM API (`DwmExtendFrameIntoClientArea` is not called in ExplorerCompat). `HWND_BROADCAST` / `WM_THEMECHANGED` are not used in this scenario.

**ExplorerCompat (XAML / WinUI islands) — current state:** the architecture of TAP/XAML Diagnostics, patching, and limitations on restoring chrome after Stop are documented in [ExplorerCompat/docs/ExplorerXamlIslands.md](../../ExplorerCompat/docs/ExplorerXamlIslands.md). Consult this document first when changing the XAML implementation.

**Taskbar border:** two layers (XAML top strip + DWM rounded frame), with shared `NoBorderColor` / `BorderColor` policy. See [TaskbarCompat/docs/TaskbarBorders.md](../../TaskbarCompat/docs/TaskbarBorders.md).

**GlassSettings.exe (settings window):** WinUI 3 + `NavigationView`, detail pages, and hosted Win32 dialogs; see [GlassSettings-WinUI.md](../../GlassSettings/docs/GlassSettings-WinUI.md), [GlassSettings-development.md](../../GlassSettings/docs/GlassSettings-development.md).

**BWM LightMode_* / DarkMode_* (GlassSettings, TaskbarCompat):** key-name selection is **`GetSysColor(COLOR_WINDOW) < 0xFFFFFF`** (only `0xFFFFFF` selects `LightMode_*`). API: `Shared::ThemeHelper::IsRegistryDarkModeFromColorWindow()`; writes go through the BWM registry code in GlassSettings. **Do not** use `0x808080` or `ShouldAppsUseDarkMode()` for the registry branch (parity with `RootEvents` / `DropDownHooks`).

### BWM and Glass: where to put hook logic (important for assistants)

**BWM** has no IATRegistry: one hook (for example, `OverallHooks::MyBitBlt`, `MyRectangle`) often handles **many different** windows and controls through long `if` chains based on window class, caller module, and DC context. These are “thick” implementations.

**GlassProject** is the opposite: **each scenario group** lives in its **own** `GlassCore\src\Hooks\*Hooks.cpp` file (and related modules), while multiple dispatchers on one IAT slot are coordinated through **IATRegistry** (single-occupancy stack: the slot always has one detour — the first active registrant; others wait without reinstalling). A hook body must be **narrow**: check only its own conditions (its class / module / context), and otherwise **immediately** call the saved real original — do not copy unrelated BWM branches into that file.

**How to read BWM `PaintHandler.cpp` when porting:**

1. **Separate the paths:** inside a DC/paint handler, there are usually **`ctrl` vs `window`** branches, as well as separate functions such as **`Dc`** vs **`CompatibleDc`** vs the BeginPaint scenario — they have **different** conditions and enabled hooks. Do not blindly port a fragment from one branch expecting it to cover another.
2. **Map to Glass:** **Root-window** logic (what BWM handles as “window” and attaches to a root/dialog without depending on a specific common-control class) usually belongs in **`RootWindowHooks.cpp`** (`ClassifyRootWindow`, `OnRootHooksAttach`). Logic for a **specific control** (`SysListView32`, `ToolbarWindow32`, ComboLBox, Button, …) belongs in the corresponding `*Hooks.cpp` and PaintDispatcher providers, not Root.
3. **One API — multiple files:** if one BWM `MyXxx` handles both ListView and MFC toolbar, Glass may use **separate** hooks on the same export (different `HookDispatcher`s / modules), coordinated by the IATRegistry stack (the first active registrant occupies the slot). Do **not** “slightly” expand another module's `*Hooks.cpp` for a root scenario when project policy keeps root logic separate in `RootWindowHooks.cpp` (and conversely, do not put ListView-specific logic in Root).
4. **Do not mix control hooks across files:** each control has its **own** hook body and **own** `HookDispatcher` in its **own** `GlassCore\src\Hooks\*Hooks.cpp`. **Forbidden:** calling one control module's public API from another (for example, `ListViewControl::…` from `ToolbarHooks.cpp`, or exporting helper functions from `ScrollBar` to `ListViewHooks` to control drawing order), or inspecting another module's `thread_local` session stack (`g_lvSessionStack`, `g_modStack`, etc.) from the wrong file. If two controls patch the **same** IAT in one module (a common case is `sysmon.ocx`), add a **second independent** implementation in its own `*Hooks.cpp` and its own `EnableHooksOnModule`; **only IATRegistry** chooses the slot occupant (first-owner-wins: first active registrant; when it is “not my scenario,” pass through to the real `orig`).

In short: **port only the BWM branch relevant to the target class/context group, not the entire function; where the code belongs in Glass is determined by project modularity, not by the structure of the BWM file.**

See [hooks-and-paint.md](hooks-and-paint.md).
