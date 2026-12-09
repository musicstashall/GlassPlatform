# GlassSettings — Window Startup and Backdrop

## Behavior by Windows version

| OS | Mode | Implementation |
|---|---|---|
| Windows 11 | System | Mica Base |
| Windows 11 | Mica / MicaAlt | Mica Base / BaseAlt |
| Windows 11 | Acrylic | `DesktopAcrylicController` |
| Windows 11 | Blur | Normalized to Acrylic |
| Windows 10 | System | No `SystemBackdrop` and no SWCA; opaque theme background |
| Windows 10 | Acrylic | SWCA `ACCENT_ENABLE_ACRYLICBLURBEHIND` (ET4) |
| Windows 10 | Blur | SWCA `ACCENT_ENABLE_BLURBEHIND` (ET3) |
| Windows 10 | Mica / MicaAlt | Normalized to Acrylic |

On Windows 10, one native SWCA service owns each HWND's `WCA_ACCENT_POLICY`: `Win10SwcaBackdropService` for the main window or `Win10AcrylicWindowBackdropService` for the text-visual-tuning window. WinUI controllers are not created there because they would overwrite accent policy set through manual SWCA. `GlassWindowBackdrop` attaches the composition target and sets the host brush; it does not own the material itself.

## Startup

1. `AppThemeService.ApplyApplicationThemeBeforeInitialize` sets `Application.RequestedTheme` before loading `App.xaml`.
2. `MainWindow.ApplyStartupChrome` sets root themes, backdrop, and DWM caption before `Activate()`.
3. On Windows 10 System mode, do not assign `Window.SystemBackdrop`. `RootGrid` immediately receives the opaque color for the current theme.
4. On Windows 10 Acrylic/Blur, attach the composition host before showing the window. Apply accent policy to the hidden HWND first, then reassert after `Activate()` and the first XAML frame.
5. Build the shell under the splash screen. When revealing it, change XAML layers and material mode without reassigning `Window.SystemBackdrop`.

`RootGrid` and `ThemeSceneRoot` are separated only for Windows 10 material modes. The outer root uses Dark composition semantics so the light XAML redirection surface does not become opaque; the inner root retains the actual user-selected theme. In System mode, both roots use the UI theme.

## Text visual-tuning window

`TextVisualTuningWindow` always uses Acrylic, regardless of the main window's `WindowBackdrop`. On Windows 11 it uses `DesktopAcrylicBackdrop`; on Windows 10 it uses a separate per-window `Win10AcrylicWindowBackdropService` with the same ET4 profile, policy/fallback, startup reassert, composition commit, and client-clip synchronization as the main window. The outer `RootGrid` uses Dark composition semantics, while the inner `ThemeSceneRoot` retains the selected UI theme. On close, remove the subclass, session notification, and native accent.

## Background and fallback

- While ET3/ET4 is active, the root receives premultiplied transparent black.
- When a Windows 10 window becomes inactive, light Acrylic (ET4) smoothly transitions its SWCA tint to opaque `#FFF3F3F3` (like the Windows 11 `FallbackColor`); dark Acrylic transitions to muted semi-transparent `0xD9202020` (~85% density). In Blur mode (ET3), an inactive window receives a muted semi-transparent tint (`0xE0202020` in Dark and `0xD9F3F3F3` + `0x33` host brush in Light, ~88% final density), retaining a slight blur.
- In System mode, when transparency is disallowed, High Contrast, Battery Saver, RDP, or native apply failure, use a solid background for the current theme (`#FFF3F3F3` or `#FF202020`).
- **Windows 11 window-theme changes:** `MicaController` and `DesktopAcrylicController` follow Light/Dark through `SystemBackdropConfiguration.Theme` as long as appearance properties remain system-managed. `GlassWindowBackdrop` does not set appearance properties; `ApplyThemeColors` only synchronizes `SystemBackdropConfiguration.Theme` with the current theme. The material theme is read from the window root's `ActualTheme`, the same element WinUI uses to color cards. The root is supplied through `GlassWindowBackdrop.AttachThemeRoot` by `WindowBackdropService.AttachStartupBackdrop` (no-op on Windows 10, where SWCA services manage the theme); that root's `ActualThemeChanged` event updates the active controller without recreating it.
- Light `Layer` / `Card` brushes in `App.xaml` are translucent so the material remains visible.
- Hosted dialogs on Windows 10 use nearly opaque solid chrome with alpha `#F5` in Light and `#F0` in Dark; on Windows 11 they use in-app Acrylic.
- Full-window busy overlay on Windows 10 uses translucent solid fill so it does not cover SWCA with an `AcrylicBrush` fallback surface.

## State-transition animation on Windows 10

Both Windows 10 windows (`MainWindow` through `Win10SwcaBackdropService` in ET3/ET4 and `TextVisualTuningWindow` through `Win10AcrylicWindowBackdropService` in ET4) use the shared tint interpolation in `GlassShared/src/SwcaBackdrop.cpp` (`StartHostSwcaTintAnimation`):

- **Scenarios:** focus change `active ↔ inactive` and theme change `Light ↔ Dark` without changing the material (`ET3 ↔ ET4` and `System` still use synchronous `Write + Commit`).
- **Duration and control:** tied to common desktop-window animation settings (`Root\StateTintAnimation` enables it; `Root\StateTintAnimationDuration` sets 100/200/300/400 ms, default 200 ms, ease-out cubic) and Windows animation setting `SPI_GETCLIENTAREAANIMATION`. If either setting disables animation, transition immediately.
- **ET4 (Acrylic):** 25 ms ticks alternate height `h ↔ h - 1` while preserving `ACCENT_ENABLE_BLUR_RECT` (`0x200`). `GlassSettings_HandleWin10BackdropMessageV1` suppresses `WM_WINDOWPOSCHANGED` and `WM_SIZE` during the synthetic step until `DefSubclassProc` (no XAML relayout) and handles timer `0x4751`. For a maximized window (`IsZoomed`), ET4 transition is synchronous without a timer.
- **ET3 (Blur) and noise layer:** 15 ms ticks update tint and client clip without a 1 px height step (also works when maximized). To enhance Blur, `Win10BlurNoiseOverlay` overlays the WinUI 3 system texture `Microsoft.UI.Xaml\Assets\NoiseAsset_256x256_PNG.png` as a seamless 1:1 tile in physical pixels (7% opacity in Dark / 9% in Light when active, dimmed to 2.5% / 3% when inactive in sync with tint). Acrylic (ET4) does not create a noise layer; it uses DWM's own system noise.
- **Reverse and interruption:** each frame updates the current-tint cache, so a rapid focus switch reverses from the current color without a jump. On `WM_ENTERSIZEMOVE`, synchronous SWCA write, switch to System, `Detach` / `Dispose`, or `WM_NCDESTROY`, cancel animation and restore height to `h` if needed.

## Runtime updates

`AppPreferencesCoordinator` combines a local write and the subsequent RegNotify into one UI-dispatcher pass. Theme, chrome, and backdrop update atomically without recreating the window.

`DesktopEnvironmentWatcher` monitors:

- theme and accent;
- `EnableTransparency`;
- High Contrast and power state through policy re-read;
- presenter, DPI, visibility, and session restoration changes.

When returning from Acrylic/Blur to System, remove native accent, switch the host brush to System mode, and restore the root's opaque background.

## Resizing

ET3/ET4 use `ACCENT_ENABLE_BLUR_RECT` (`0x200`; for Blur, the final flag set includes `0x202`). DWM stores client clip separately from HWND dimensions, so both Windows 10 SWCA services:

1. mark `WM_ENTERSIZEMOVE`;
2. after `DefSubclassProc(WM_WINDOWPOSCHANGED)`, synchronize accent clip to the current client area;
3. on `WM_EXITSIZEMOVE`, force a final geometry commit.

During live resize, tint and `WCA_ACCENT_POLICY` are not rewritten, and the 1 px composition commit is not triggered. This prevents uncovered strips when enlarging the window.

## Key files

- `Services/GlassWindowBackdrop.cs` — Windows 10 composition host and Windows 11 system controllers.
- `Services/Win10SwcaBackdropService.cs` — main-window mode, policy, lifecycle, and Windows 10 resize.
- `Services/Win10BlurNoiseOverlay.cs` — WinUI 3 system-noise layer (`NoiseAsset_256x256_PNG.png`) for Windows 10 Blur (ET3).
- `Services/Win10AcrylicWindowBackdropService.cs` — fixed Acrylic for the auxiliary window.
- `Services/Win10BackdropProfile.cs` — ET3/ET4 and tint.
- `Services/WindowBackdropService.cs` — attachment, fallback, and in-app chrome.
- `Services/NativeHostInterop.Backdrop.cs` — managed/native contract.
- `Native/WindowBackdropNative.cpp` — SWCA apply, composition commit, and clip synchronization.
- `GlassShared/src/SwcaBackdrop.cpp` — shared accent-policy and client-clip recipe.
