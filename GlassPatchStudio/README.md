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

Separate topmost window (`ProbeHudWindow`) with one capture gesture — drag the
crosshair pad and drop it on the target; the analyzer runs on the drop (target
card + rule draft straight into the Patches editor). Two paths feed the same
16 ms polling loop, and the tool never holds mouse capture:

- **Normal windows:** press the drag pad (`PointerPressed`); a ghost `+`
  sight follows the cursor (separate Win32 `WS_EX_TRANSPARENT` window,
  invisible to `WindowFromPoint`) while the highlight tracks the window under
  the cursor (`GetCursorPos` → `WindowFromPoint` → `ChildWindowFromPointEx`
  walk with `SKIPINVISIBLE|SKIPTRANSPARENT`). The press starts on the HUD, so
  the drop only produces hover over the target — no accidental clicks.
- **Open menus:** menus track with mouse capture and focus, so a click on the
  HUD would normally close them. `MenuSafeDragHook` (`WH_MOUSE_LL`, installed
  while the HUD is open — justification in that file, hook precedent:
  `WH_GETMESSAGE` in WndCompat) swallows the press while a `#32768` menu is
  visible and the cursor is over the HUD: the menu never sees the down/up,
  stays open and keeps focus through grab → aim → drop → analysis.

The highlight overlay is a **layered window** (`WS_EX_LAYERED` +
`UpdateLayeredWindow`, premultiplied BGRA): the fill is fully transparent
(alpha 0) and only a 3 px accent-blue frame is drawn — the element under the
crosshair stays visible inside the selection frame. Cancel: Esc, a drop on the
desktop (`Progman`/`WorkerW`), or a drop on Studio's own window (pid check).
The frame is rebuilt only on size change; moves reuse `SetWindowPos`.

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
