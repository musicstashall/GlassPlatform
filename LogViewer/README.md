# LogViewer

**Related code:** `LogViewer/`

## LogViewer executable: implementation notes

- **Closing the main window:** `LogViewer\UiMainWindow.cpp`, `WM_CLOSE` handler.
  While the `GlassPlatform.Instance.Mutex` mutex exists, show a `MessageBoxW` with
  `MB_YESNOCANCEL` (default button: “Cancel”): **Yes** calls
  `UiMainWindowImpl::StopPlatform()` and `DestroyWindow`; **No** calls only
  `DestroyWindow` (the platform keeps running); **Cancel** leaves the window open.
  If the mutex does not exist, `break` and let `DefWindowProc` handle normal
  closing.
- **Glass Settings button (`IDC_GLASS_SETTINGS`):** launches `GlassSettings.exe`
  from the build directory (`UiMainWindow_WndProc.cpp`).
- **Isolation from the platform:** in the LogViewer process, `Root\NoBackdrop` is
  treated as **0** (backdrop is always allowed); `RootBackdropMode` is fixed to
  SWCA and does **not** follow the platform start/stop snapshot
  (`ProcessBlockList::IsCurrentProcessLogViewerHost`, `RootPolicyQuery`). Starting
  or stopping GlassCompat for other processes does not affect LogViewer's local
  GlassCore/WndCompat.
- **“Glass rendering settings” window (when opened from LogViewer):**
  `UiPlatformSettings*.cpp`, `UiPlatformSettingsDlg.h`. **Text** and ink settings
  are in **GlassSettings**. For a local preview in LogViewer, use
  `GlassCore_SetRenderTextPreviewCapsule` /
  `GlassCore_ClearRenderTextPreview` and
  `GlassCore_ReloadRenderTextInkFromRegistry`. Engine initialization in the host
  process is `GlassCore_HostUiEnsureEngine`. Live DrawTheme alpha for
  buttons/combos/tabs is `GlassCore_SetThemePaintPreviewForGlassSettingsUi`
  (see `GlassHost.cpp`, `ThemePaintRegistry`). **Important:** in
  `enum PlatformSettingsCtrlId`, each child control in the dialog must have its
  **own** numeric ID. Duplicate IDs make `GetDlgItem` return the wrong control and
  break HWND tagging (the bottom row of OK/Cancel/Apply buttons uses a separate
  range; see the comment in the header).
