# GlassSettings — Hosted Dialogs and Curtain

GlassSettings uses a shared modal pattern: a full-window **curtain** and a **centered panel** (not `ContentDialog`).

See also: [GlassSettings-development.md](GlassSettings-development.md), [GlassSettings-notices.md](GlassSettings-notices.md), [GlassSettings-WinUI.md](GlassSettings-WinUI.md).

---

## Curtain (`WindowBusyOverlay`)

| API | Purpose |
|---|---|
| [`WindowBusyOverlayService.Push`](../../GlassSettings/Services/WindowBusyOverlayService.cs) | Show the curtain; use `showProgress: false` for dialogs |
| [`WindowBusyOverlayService.Pop`](../../GlassSettings/Services/WindowBusyOverlayService.cs) | Hide the curtain (ref-counted in `MainWindow`) |
| [`WindowBusyOverlayService.Run`](../../GlassSettings/Services/WindowBusyOverlayService.cs) / `RunAsync` | Show it while an operation runs (system picker, loading); `RunAsync` supports an optional timeout |
| [`WindowBusyOverlayService.RunWithTimeoutAsync`](../../GlassSettings/Services/WindowBusyOverlayService.cs) | Show it with `CancellationToken` + bounded timeout (`DefaultOperationTimeout` = 15 s) for network/sync work without affecting modal dialogs or system pickers |
| [`WindowBusyOverlayService.ForceResetIfActive`](../../GlassSettings/Services/WindowBusyOverlayService.cs) | Clear a stuck curtain during page navigation (`NavFrame_OnNavigated`) |
| [`WindowBusyOverlayService.ApplyFill`](../../GlassSettings/Services/WindowBusyOverlayService.cs) | Set curtain fill (Acrylic chrome / dim); call only from `MainWindow` |

**Rule:** pages must not call `MainWindow.PushWindowBusyOverlay` / `PopWindowBusyOverlay` directly. Use `WindowBusyOverlayService`.

The fill mode is stored in `GlassSettings\WindowBusyOverlayMode` in the registry.

---

## Hosted dialog

| Component | Location |
|---|---|
| Service | [`HostedDialogService.cs`](../../GlassSettings/Services/HostedDialogService.cs) |
| Confirmations | [`HostedConfirmationDialogService.cs`](../../GlassSettings/Services/HostedConfirmationDialogService.cs) |
| Reveal animation | [`HostedDialogRevealAnimator.cs`](../../GlassSettings/Services/HostedDialogRevealAnimator.cs) (250 ms) |
| Types | [`HostedDialogTypes.cs`](../../GlassSettings/Services/HostedDialogTypes.cs) |
| Layout helper | `HostedDialogLayout` in [`HostedDialogTypes.cs`](../../GlassSettings/Services/HostedDialogTypes.cs) |
| Bounds helper | [`HostedDialogBoundsHelper.cs`](../../GlassSettings/Services/HostedDialogBoundsHelper.cs) |
| Window host | `MainWindow`: `HostedDialogHost` on `RootGrid`, `Grid.RowSpan="2"`, **after** `WindowBusyOverlay`; `Margin.Top = AppTitleBar.ActualHeight` |
| Title and close button | [`HostedDialogHeader`](../../GlassSettings/Controls/HostedDialogHeader.xaml) |
| WinUI file picker | [`ExecutableFilePickerDialogService.cs`](../../GlassSettings/Services/ExecutableFilePickerDialogService.cs) + [`ExecutableFilePickerPanel`](../../GlassSettings/Controls/Processes/ExecutableFilePickerPanel.xaml): exe/image and folder picker (`PickFolderAsync`, `foldersOnly`; folders only, no combo filters) |
| WinUI process picker | [`RunningProcessPickerDialogService.cs`](../../GlassSettings/Services/RunningProcessPickerDialogService.cs) + [`RunningProcessPickerPanel`](../../GlassSettings/Controls/Processes/RunningProcessPickerPanel.xaml) |

### Behavior

- By default (`HostedDialogSpec.ManageOverlay = true`), a centered chrome panel is shown over `WindowBusyOverlayService.Push(false)`. On Windows 11 the panel uses in-app Acrylic; on Windows 10 it uses translucent solid chrome that does not cover SWCA.
- **Panel reveal:** opacity 0→1 over **250 ms** (`HostedDialogRevealAnimator` in `MainWindow.RunHostedDialogAsync`), consistently for all hosted dialogs.
- The **close button** dismisses the dialog without a “Close” footer button.
- Clicking the **curtain** outside the panel returns `Dismissed` after the hosted panel has appeared when `HostedDialogSpec.AllowBackdropDismiss` is `true` (default). Setting `AllowBackdropDismiss = false` disables backdrop-click dismissal (used by dialogs with long-running work or unsaved edits such as crash report generation/editing) while keeping footer buttons, the close button, and `Escape` active.
- Footer: secondary (cancel) and primary buttons; button width **88 px**; separator above the footer bar.
- Panel theme is resolved by `AppThemeVisualResolver` from the `AppTheme` registry setting.

### `ConfirmThenAsync` — dialog followed by work under the curtain

On **Primary**, the panel is hidden **synchronously**; the curtain remains visible with progress while `procedure` runs. `ShowHostedDialogThenRunAsync` pops the curtain when the procedure completes.

```csharp
var ok = await HostedDialogService.ConfirmThenAsync(spec, procedure, manageOverlay: true);
```

Set **`manageOverlay: false`** when the caller already owns the curtain (for example, Popup hub or process picker).

**Notice after the procedure:** the page requests it **after** the outer curtain has been popped:

```csharp
PageSessionNoticeState.RequestAnimateNextOpen();
PageShell?.RefreshSessionNoticeProgrammatic();
```

See [GlassSettings-notices.md](GlassSettings-notices.md) for programmatic display and deferral while the curtain is active.

---

## Layout and spacing

### Vertical bounds area

`HostedDialogHost` is on the root `RootGrid`, spans **`Grid.RowSpan="2"`**, and follows `WindowBusyOverlay` in XAML so the panel is above the curtain. The top of its placement area is set by `HostedDialogHost.Margin.Top = AppTitleBar.ActualHeight` (`UpdateHostedDialogVerticalInset` in `MainWindow`; recalculated on `AppTitleBar.SizeChanged` and when a dialog opens). `DialogShadowRect` is centered between the bottom of the title bar and the bottom of the window.

`WindowBusyOverlay` spans both root rows and covers the entire client area, including the title bar. Its z-order is **below** the hosted panel.

Fallback in `ApplyHostedDialogBounds`: if `DialogBoundsHost.ActualHeight <= 0`, available height is `AppWindow.Size.Height - AppTitleBar.ActualHeight`.

| Layer | Rule |
|---|---|
| `DialogBoundsHost` | XAML `Margin="20"`: inset from the edges of the **content** area, below the title bar |
| `HostedDialogSurface` | On open, **horizontal padding = 0**; top padding (and bottom padding without a footer) comes from `ContentDialogPadding` |
| Chrome | Grid: header (`auto`) → scrollable body (`*` when `MaxHeight` is set) → footer (`auto`, outside the scroll area) |
| `HostedDialogContent` | `HorizontalContentAlignment` / `VerticalContentAlignment` = `Stretch` |
| Header / footer | 24 px horizontal inset (`ContentDialogPadding`), applied in `RunHostedDialogAsync` |
| Standard dialog body | `HostedDialogLayout.WrapBodyWithContentPadding(body)`: a Grid with horizontal margins and stretch |
| Edge-to-edge body | No wrapper; host calls `HostedDialogLayout.ApplyBodyStretch(body)` |
| `BodyHandlesScroll` | `true` disables outer body scrolling; TreeView/ListView scroll themselves (file picker) |
| Footer band | `footerBar.Height = 44 + dialogPad.Bottom`; inner band is **32 px** (`FooterRow`/`footerBand`), centered in the full area; do not add `dialogPad.Bottom` to `footerBar.Margin`; combo in column 0, buttons right-aligned in column 1 |
| Child dialog | `HostedDialogHostContext.ShowChildDialogAsync` snapshots/restores the parent; do **not** call `HostedDialogService.ShowAsync` from the body |
| `IHostedDialogAdaptiveBody` | `OnHostedDialogBoundsChanged` and optional `GetHostedDialogMinWidth()` |
| Compact file picker | Inline min **584**, compact min **534**; list min **300**; hysteresis **±1 px**; change min width via `RequestBoundsRefresh` |
| Clipping | `HostedDialogSurface.Clip` (`RectangleGeometry` matching the actual surface size) |

For a **standard dialog**, wrap the body at the call site (or in `HostedConfirmationDialogService.ToDialogSpec`):

```csharp
Body = HostedDialogLayout.WrapBodyWithContentPadding(panel),
```

For **edge-to-edge**, pass the body directly in `HostedDialogSpec`; the host calls `HostedDialogLayout.ApplyBodyStretch(body)`. The file picker sets `BodyHandlesScroll = true`; [`ExecutableFilePickerPanel`](../../GlassSettings/Controls/Processes/ExecutableFilePickerPanel.xaml) has its own nav/command/content Grid.

---

## Bounds during resize

- [`HostedDialogBoundsHelper`](../../GlassSettings/Services/HostedDialogBoundsHelper.cs) derives `EffectiveWidth` / `EffectiveHeight` from `DialogBoundsHost.ActualSize` (the container already accounts for its 20 px margin).
- `DialogShadowRect.Width` is `EffectiveWidth` (the shell fills the available width up to `MaxWidth`); when `MaxHeight` is set, its `Height` is `EffectiveHeight`.
- Recalculate on `DialogBoundsHost.SizeChanged` with a debounce of about one frame via `DispatcherQueue`; **not** on every `AppWindow.Changed` event.
- `MinWidth` comes from `GetHostedDialogMinWidth()` when implemented by the body, otherwise from `HostedDialogSpec.MinWidth`. Refresh it on every `ApplyHostedDialogBounds`, including live resize and `RequestBoundsRefresh`.
- With `MaxHeight`, the body occupies the `*` row in the chrome Grid. Only the body scrolls; the footer stays at the bottom of the shell.
- Adaptive bodies implement [`IHostedDialogAdaptiveBody`](../../GlassSettings/Services/HostedDialogTypes.cs); the host calls it after every bounds update and after `RevealAsync`.

### Nested child dialog (file picker → warning)

When an open hosted dialog must show a modal confirmation **above itself**, without closing the parent:

- Call `HostedDialogHostContext.ShowChildDialogAsync(spec)` from `configure` / `AttachDialogContext`.
- Do **not** call `HostedDialogService.ShowAsync` or `HostedConfirmationDialogService.ConfirmAsync`; this overwrites `_hostedDialogTcs` and breaks curtain state.

`MainWindow.ShowChildHostedDialogAsync` snapshots the parent chrome, shows child chrome, awaits the child, then restores the snapshot. Overlay depth does not change (`ManageOverlay = false` for the child).

Reference: invalid-extension handling in [`ExecutableFilePickerPanel.TryConfirmSelectionAsync`](../../GlassSettings/Controls/Processes/ExecutableFilePickerPanel.xaml.cs).

---

## Reference scenarios

### Confirmations (common pattern)

[`HostedConfirmationDialogService`](../../GlassSettings/Services/HostedConfirmationDialogService.cs) provides `CreateBody`, `CreateCancelConfirmFooter`, `ConfirmAsync`, and `ConfirmThenAsync`.

| Scenario | Service |
|---|---|
| Save before starting the platform | `SaveBeforePlatformDialogService` |
| Root NONE (OpenGlass) | `OpenGlassRootNoneDialogService` |
| Remove a Popup section | `MenuAdvancedRemoveDialogService` |
| Exit without saving | `UnsavedChangesExitDialogService` |
| Export a theme atlas | `ThemeAtlasExportDialogService` |

### Application settings (no footer)

[`AppSettingsDialogService.cs`](../../GlassSettings/Services/AppSettingsDialogService.cs) uses `HostedDialogService.ShowAsync`.

### Popup hub — disable Menu Advanced

`PopupHubPage.MenuItemExpander_OnGateToggled` checks whether confirmation is required. If so, `MenuAdvancedRemoveDialogService.ConfirmThenAsync` shows the dialog and runs the supplied removal procedure. See [`PopupHubPage.xaml.cs`](../../GlassSettings/Pages/Glass/PopupHubPage.xaml.cs) and [`MenuAdvancedRemoveDialogService.cs`](../../GlassSettings/Services/MenuAdvancedRemoveDialogService.cs).

### Processes — running-process picker

1. Call `Push(showProgress: true)` immediately.
2. Collect the process list and show a hosted dialog with `ManageOverlay = false`.
3. Body: [`RunningProcessPickerPanel`](../../GlassSettings/Controls/Processes/RunningProcessPickerPanel.xaml), wrapped with `WrapBodyWithContentPadding` (24 px horizontal inset); `MaxHeight = 560`, `BodyHandlesScroll = true`.
4. After selection, keep the curtain visible (`retainOverlayAfterSelection: true`).
5. The page writes the registry entry, updates the list, and scrolls to the row.
6. Call `Pop`, then show the animated notice.

```csharp
var exe = await RunningProcessPickerDialogService.PickAttachListAsync(
    dispatcherQueue, retainOverlayAfterSelection: true);
await CompleteAttachProcessSelectionAsync(exe, overlayAlreadyUp: true);
```

References: [`RunningProcessPickerDialogService.cs`](../../GlassSettings/Services/RunningProcessPickerDialogService.cs), [`RunningProcessPickerPanel`](../../GlassSettings/Controls/Processes/RunningProcessPickerPanel.xaml), [`ProcessesPage.xaml.cs`](../../GlassSettings/Pages/ProcessesPage.xaml.cs).

### Processes — choose an executable (hosted WinUI)

[`ExecutableFilePickerDialogService.cs`](../../GlassSettings/Services/ExecutableFilePickerDialogService.cs) displays a hosted dialog with an **edge-to-edge body** (no `WrapBodyWithContentPadding`). Panel: [`ExecutableFilePickerPanel`](../../GlassSettings/Controls/Processes/ExecutableFilePickerPanel.xaml).

---

## Anti-patterns

- Using `ContentDialog` for GlassSettings modals.
- Showing two curtains: calling `Push` around `ShowAsync` when `ManageOverlay = true`.
- Calling `RefreshSessionNotice()` instead of `RefreshSessionNoticeProgrammatic()` after `ConfirmThenAsync`; the notice may not appear or may lack animation.
- Creating page-specific overlay hosts.
- Applying a negative body `Margin` to compensate for surface padding; for edge-to-edge bodies, do not wrap the body in a padded Grid.
- Placing header and footer in the same `ScrollViewer` as the body; the footer will scroll away. Use the Grid chrome in `RunHostedDialogAsync`.
- Putting a file picker in a `StackPanel` without `BodyHandlesScroll`; the whole dialog scrolls instead of the TreeView/ListView.
- Using a process-picker `StackPanel` + `ListView.MaxHeight` without `HostedDialogSpec.MaxHeight`; the footer gets clipped when the window is resized.
- Placing `HostedDialogHost` inside `WindowBlurSourceHost`; `WindowBusyOverlay` on `RootGrid` covers the panel. The host must be a sibling **after** the overlay on `RootGrid`.
- Placing `HostedDialogHost` on `RootGrid.Row="1"` without a title-bar inset; the bounds area uses the full client height and the dialog moves under the title bar on resize.
- Setting `Grid.RowSpan="2"` without `Margin.Top` based on `AppTitleBar.ActualHeight`; this causes the same title-bar overlap.
- Omitting `WrapBodyWithContentPadding` for a process picker or standard dialog; the body touches the surface edges (the file picker is the exception).
- Adding `dialogPad.Bottom` to `footerBar.Height` and also applying the same inset in `Margin`; this doubles the bottom spacing.
- Recalculating `MinWidth`/`MaxWidth` synchronously on every `AppWindow.Changed`; use debounced bounds from `DialogBoundsHost` only.
- Duplicating the 20 px margin in both the helper and XAML; apply it only to `DialogBoundsHost`.

---

## Reference implementations

| Scenario | Files |
|---|---|
| Application settings | `AppSettingsDialogService` |
| Remove a Popup section | `MenuAdvancedRemoveDialogService`, `PopupHubPage` |
| Choose a process | `RunningProcessPickerDialogService`, `RunningProcessPickerPanel`, `ProcessesPage` |
| Choose an executable (hosted) | `ExecutableFilePickerDialogService`, `ExecutableFilePickerPanel` |

## File visibility in the hosted file picker

The shared `ExecutableFilePickerVisibility` reads, without modifying, the current user's settings under `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced`:

- `Hidden = 1`: show objects with the Hidden attribute.
- `ShowSuperHidden = 1`: show protected hidden objects (Hidden + System).
- Objects with both attributes are shown only when both visibility options are enabled.
- System without Hidden does not by itself hide an object. Do not filter it with the System attribute mask, as the initial implementation did.

If a value is absent or cannot be read, the corresponding objects remain hidden. Each traversal uses one settings snapshot and one policy for file/folder listing, tree expansion, checking for child folders, and recursive search. Settings are reread on the next traversal; already-loaded tree branches are not rebuilt automatically. Reopen the dialog to fully apply changed settings. Visibility permission does not grant access: inaccessible objects are still skipped.

Search checks visibility before descending into each subfolder. Do not use the simple `EnumerationOptions.AttributesToSkip = System` mask: it cannot evaluate the Hidden + System combination and hides extra objects. Junctions and symlinks follow the same display rules, but recursive search does not descend into them, avoiding cycles. An inaccessible folder is skipped without discarding results already found.

Manual Windows verification: for ordinary, Hidden, System, and Hidden+System files and folders, test all four combinations of Explorer visibility settings. Verify listing, tree expansion (including a folder that contains only a hidden subfolder), nested search, access denial, and a file disappearing during a read. Confirm that switching the type filter to “All files” also shows extensionless files.

Regression check: with `ShowSuperHidden = 0`, an object with only System must remain in the list and tree, and its visible descendants must be searchable. Also check `C:\Users\<user>\AppData\Local`: a screenshot showed that the previous dialog displayed only LocalLow/Roaming. The Local attributes on the user's machine have not yet been cleared, so fixing the mask does not confirm reproduction of that exact issue; repeat the Windows check.

### Pinned notice above the footer

`HostedDialogSpec.FooterNotice` is an optional `UIElement` inserted into `footerChrome` before the separator and outside the body `ScrollViewer`. It defaults to null and does not affect other dialogs. The support form uses it to warn about personal data in attachments instead of a consent checkbox. The calling code controls horizontal insets using `HostedDialogLayout.WrapBodyWithContentPadding`.

### Multi-file selection

`ExecutableFilePickerPanel.AllowMultipleSelection` is opt-in and defaults to false; it is not enabled for the folder picker. When enabled, it uses the standard WinUI `ListViewSelectionMode.Extended` (Ctrl-click, Shift-click, and keyboard selection). Ctrl+A in the list selects all; this handler does not intercept typing in search/address fields. `GetSelectedFilePaths()` returns all selected files in current-list order, excluding folders. Single-file consumers continue to use `GetSelectedFilePath()`. File attachment is an opt-in consumer of multi-selection.
