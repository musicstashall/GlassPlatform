# AtlGallery

Standalone Win32/ATL test application containing a gallery of `ATL:*` window classes
for validating window classification and rendering hooks in GlassPlatform.

This solution (`test/AtlGallery.sln`) is intentionally **not** referenced by
`GlassProject.sln`. `test/Directory.Build.props` disables the repository-root
`Directory.Build.targets` so that version stamping and Authenticode signing do
not run for test builds.

## Prerequisites

- Visual Studio 2022 (`v143` toolset) with **Desktop development with C++** and
  **C++ ATL for latest v143 build tools (x86 & x64)**.
- Windows 10 SDK (`10.0`).
- NuGet package restore for `Microsoft.Windows.ImplementationLibrary`
  (`1.0.260126.7`, matching the rest of the repository).

## Build

From the repository root on Windows:

```bat
nuget restore test\AtlGallery.sln
msbuild test\AtlGallery.sln /p:Configuration=Debug /p:Platform=x64
```

Outputs are written to `test\Build\<arch>\<Configuration>\AtlGallery.exe`
and intermediates to `test\Cache\AtlGallery\<arch>\<Configuration>\`.

Supported configurations: `Debug|x64`, `Release|x64`, `Debug|x86` (`Win32`),
`Release|x86` (`Win32`).

## Tabs and Covered Classes

1. **Standard** — `ATL:BUTTON` (push, default, disabled, icon, checkbox,
   tri-state, radio, groupbox, split button, owner-draw), `ATL:STATIC` (text,
   centered, etched divider, icon, 32-bpp DIB bitmap), `ATL:EDIT` (single-line,
   password, read-only, disabled, multiline), `ATL:LISTBOX` (standard and
   owner-draw), `ATL:COMBOBOX` (dropdown, dropdown list, simple), and
   standalone `ATL:SCROLLBAR` (horizontal and vertical).
2. **Common Controls** — `ATL:SysListView32` (with Report/List/Icon view switch),
   `ATL:SysTreeView32`, `ATL:SysHeader32`, `ATL:SysTabControl32`, and
   `ATL:ComboBoxEx32`.
3. **Bars & Pickers** — `ATL:ReBarWindow32` (hosting `ATL:ToolbarWindow32` and
   `ATL:COMBOBOX`), standalone `ATL:ToolbarWindow32`, `ATL:msctls_progress32`
   (normal, paused, error, marquee), `ATL:msctls_trackbar32` (horizontal and
   vertical), `ATL:msctls_updown32` (with `ATL:EDIT` buddy),
   `ATL:SysDateTimePick32` (date and time), `ATL:SysMonthCal32`, `ATL:SysLink`,
   `ATL:msctls_hotkey32`, `ATL:SysIPAddress32`, `ATL:SysAnimate32`, and a nested
   `ATL:msctls_statusbar32`.
4. **RichEdit & Popups** — `ATL:RichEdit20W`, `ATL:RICHEDIT50W`, and launchers
   for a `WS_POPUP` `ATL:LISTBOX` (optional `AnimateWindow`),
   `ATL:tooltips_class32`, a standalone `ATL:<hex>` top-level window, and a
   modal `ATL:<hex>` dialog-style window.
5. **ATL:\<hex\> & Custom** — nested `ATL:<hex>` container
   (`DECLARE_WND_CLASS_EX(nullptr, ...)`), custom-painted `ATL:<hex>` canvas
   exercising `BeginPaint`, `GetDC`, and `CreateCompatibleDC` + `BitBlt` paths
   plus `ExtTextOutW`/`DrawTextW`/`DrawThemeBackground`,
   `ATL:CustomCanvas` (non-hex custom `ATL:` name),
   `AtlGalleryNamedEdit` (superclassed `EDIT` without `ATL:` prefix),
   custom-painted `ATL:STATIC`, and a `DECLARE_WND_SUPERCLASS(nullptr, L"BUTTON")`
   control that registers as `ATL:<hex>`.
6. **Native Baseline** — plain Win32 controls without the `ATL:` prefix for
   side-by-side comparison.
7. **Class Inspector** — `ATL:SysListView32` enumerating runtime class names,
   categories, IDs, styles, extended styles, and theme presence, with Refresh,
   TSV clipboard export, `OutputDebugStringW` dump, and `Invalidate All` actions.

## Why Explicit `ATL:<BaseClass>` Names Are Used

In MSVC ATL (`atlwin.h`), passing `nullptr` as the new class name to
`DECLARE_WND_SUPERCLASS(nullptr, BaseClass)` generates a runtime address class
name (`ATL:<hex>`), not `ATL:<BaseClass>`. Therefore `AtlControls.h` uses
explicit `DECLARE_WND_SUPERCLASS(L"ATL:<BaseClass>", L"<BaseClass>")` for stable
superclass names, while also including `nullptr` variants to exercise true
`ATL:<hex>` windows.

## GlassPlatform Integration Note

No GlassPlatform hooks or classifier changes are included yet. The application
is intended to be built and debugged first before connecting `GlassCore` and
`WndCompat` paint paths.
