# GlassPatchStudio

WinUI 3 (unpackaged, `asInvoker`) editor/inspector for user classification
patches (`.glasspatch`) consumed by `WndCompat` — Phase 0 of the Glass patch
design. Registered in `GlassProject.sln`, trusted by `GateIsAlwaysTrusted`
(`GlassCompat/DllMain.cpp`).

## Pages

Navigation hub (`NavigationView`, Russian UI strings hardcoded in Phase 0):

- **Patches** (`PatchesPage`) — file list of
  `%LOCALAPPDATA%\GlassPlatform\Patches`, JSON editor with light validation on
  save and atomic `.tmp` → move write; **Apply** sends
  `ReloadRenderFlags.Patches` (`0x800`) through the reload IPC (semaphore +
  flags/generation mappings, ported from `ReloadRenderService`).
- **Analyze** (`AnalyzePage`) — target from `--analyze <pid|path>`, Probe-HUD
  control, and a 1 s liveness monitor: when the target process dies the session
  stops and accumulated drafts are autosaved to
  `%LOCALAPPDATA%\GlassPatchStudio\autosave-*.glasspatch`.
- **Catalog** (`CatalogPage`) — Phase 2 placeholder. Catalog downloads will be
  Studio-only (`Resources/Patches/catalog.json` + SHA-256); the runtime never
  networks.

## Probe-HUD

Separate topmost window (`ProbeHudWindow`): **Capture** arms `SetCapture` on
the HUD, mouse move resolves the window under the cursor
(`GetCursorPos` → `WindowFromPoint` → `ChildWindowFromPointEx` walk with
`SKIPINVISIBLE|SKIPTRANSPARENT`), shows raw + normalized class, `GWL_STYLE`/
`GWL_EXSTYLE`, `GetDlgCtrlID`, parent class, pid/exe, and draws a highlight
overlay (separate Win32 `WS_POPUP|WS_BORDER` window, ex-styles
`TOPMOST|TOOLWINDOW|TRANSPARENT|NOACTIVATE`, physical-pixel `SetWindowPos`).
A click finalizes the selection; **Create rule** sends a rule draft JSON
(`class` normalized, guessed `kind`, role from styles) into the Patches
editor. Esc cancels; `Progman`/`WorkerW` cancel; Studio's own windows are
skipped by pid.

## Single instance

Bitness mutex `GlassPatchStudio.Instance.Mutex.x64/x86`; a second instance
activates the existing window with `WM_APP+0xA04`
(`SingleInstance.WmGlassPatchStudioActivate`, received via
`SetWindowSubclass`). Phase 0 has no WM_COPYDATA hand-off, so command-line
arguments of a second instance are dropped.

## Build

```
msbuild GlassProject.sln /p:Configuration=Debug /p:Platform=x64
```

Project: `GlassPatchStudio/GlassPatchStudio.csproj` (WASDK 2.1.3, TFM
`net9.0-windows10.0.26100.0`, `DISABLE_XAML_GENERATED_MAIN` in Debug, 4 MB
stack via editbin, `Assets/app.ico`). The Windows build is **not** verified in
the Linux sandbox (no msbuild/dotnet/cl) — outstanding verification item.

## Tests

- `contributing/tests/test_glasspatch_contract.py` — cross-project contracts
  (flag parity, export, vcxproj/sln registration, kind X-macro ↔ enum, docs).
- `GlassSetup/tests/glasspatch_schema_mock.py` — g++ mock of the schema parser
  (`WndCompat/Patch/PatchSchema.cpp`).
