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

Separate topmost window (`ProbeHudWindow`) with two capture modes, both driven
by a 16 ms polling loop. The tool never takes mouse capture (`SetCapture` would
swallow the hover events that open menus — that is why the old click-to-capture
flow could not grab menus):

- **Crosshair drag (primary):** press and hold the drag pad; a ghost `+`
  sight follows the cursor (separate Win32 `WS_EX_TRANSPARENT` window, invisible
  to `WindowFromPoint`) while the highlight rectangle tracks the window under
  the cursor (`GetCursorPos` → `WindowFromPoint` → `ChildWindowFromPointEx`
  walk with `SKIPINVISIBLE|SKIPTRANSPARENT`). Releasing over a target runs the
  analyzer on the drop: the target card fills in (raw + normalized class,
  `GWL_STYLE`/`GWL_EXSTYLE`, `GetDlgCtrlID`, parent class, pid/exe, guessed
  role) and a rule draft JSON (`class` normalized, guessed `kind`, role) goes
  straight into the Patches editor. The press starts on the HUD, so the drop
  only produces hover over the target — no accidental clicks.
- **Hover mode (menus):** **Capture** arms hover tracking without holding any
  button, so menu-bar dropdowns and context menus open normally. Confirm by
  dwelling ~0.7 s on the target, pressing Enter, or clicking; Esc cancels.

`Progman`/`WorkerW` (desktop) and Studio's own windows cancel a drop; Esc
cancels either mode. The highlight overlay is a separate Win32
`WS_POPUP|WS_BORDER` window (`TOPMOST|TOOLWINDOW|TRANSPARENT|NOACTIVATE`,
physical-pixel `SetWindowPos`).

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
