# Code standards

## Code standards

- **Language:** C++20
- **Comments:** Russian
- **Repository file encoding:** UTF-8 without BOM; verify immediately after creating a new file (see [file-encoding.md](file-encoding.md)).

### Required rules

- **No exceptions:** use `noexcept` throughout where applicable; no `throw`; SEH
  only in explicitly designated locations.
- **RAII and WIL everywhere:** release resources through RAII wrappers
  (`wil::unique_handle`, `wil::scope_exit`, etc.), not explicit `CloseHandle`/`free`
  calls in application code.
- **No naked `new`/`delete`:** use `std::make_unique`, `std::make_shared`, or WIL
  wrappers.
- **`[[nodiscard]]`:** required for functions returning HRESULT, BOOL, a handle,
  or a resource pointer.

### Naming style (follow existing code)

- Global variables: `g_` prefix (`g_insidePaint`, `g_comctl32Module`).
- Thread-local: `thread_local` plus `g_` or `s_` (`s_lastHotItem`).
- Static locals: `s_` prefix.
- Hook functions: `Overall_My*`, `My*`.
- Hook indices: `OHK_*` enum.

### Required patterns

```cpp
// Shutdown guard — first line of every SubclassProc and Begin callback
if (WndCompat::IsShuttingDown())
    return DefSubclassProc(hWnd, uMsg, wParam, lParam);

// Atomic shutdown guard — in GlassCore Begin callbacks
if (g_shutdown.load(std::memory_order_acquire)) return;

// Scope exit for resources
auto releaseDC = wil::scope_exit([&] { ReleaseDC(hWnd, hdc); });

// Cross-thread subclass removal (from DetachAll):
DWORD_PTR result = 0;
SendMessageTimeoutW(hWnd, WM_GLASS_DETACH_*, 0, 0, SMTO_ABORTIFHUNG, 1000, &result);

// Safe DLL unload (in GlassGuiThreadProc and unload watcher):
FreeLibraryAndExitThread(hModuleRef, 0);

// thread_local for per-paint state (GUI thread)
// std::atomic for cross-thread state (animation, scrolling)
```

### Drawing and alpha: GDI, not GDI+

The platform does **not** use GDI+ (`Gdiplus`) to preserve correct opacity over
glass. The shared utilities have no GDI+ dependency (see the comment in
`GlassShared/include/Helpers/BitmapUtils.h`). BWM often uses GDI+ calls such as
`GdipCreateBitmapAlpha`; do **not** reproduce those in Glass. Use equivalent
**GDI + DIB** processing instead.

Reference implementations:

- **`Shared::WinApiUtils::CreateSolidColorBrushWithAlpha`** —
  [`GlassShared/include/Helpers/WinApiUtils.h`](../GlassShared/include/Helpers/WinApiUtils.h),
  [`GlassShared/src/WinApiUtils.cpp`](../GlassShared/src/WinApiUtils.cpp): a
  one-pixel 32-bpp premultiplied-BGRA DIB and `CreatePatternBrush` provide a brush
  with specified alpha for fills over a transparent background.
- **`Shared::BitmapUtils`** —
  [`GlassShared/include/Helpers/BitmapUtils.h`](../GlassShared/include/Helpers/BitmapUtils.h),
  [`GlassShared/src/BitmapUtils.cpp`](../GlassShared/src/BitmapUtils.cpp):
  `Promise32BPP` converts to a 32-bpp DIBSECTION while preserving alpha;
  `HasAlphaChannel` checks for alpha; `SpriteEffect` and in-place pixel edits
  support masks and background removal.
- **Alpha-aware bitmap output** typically uses `GdiAlphaBlend` (`msimg32.lib`,
  `BLENDFUNCTION`); see the explanatory comments in
  [`GlassCore/src/Hooks/ListViewHooks.cpp`](../GlassCore/src/Hooks/ListViewHooks.cpp).
  They also document a difference from BWM: after conversion, do not rely on
  ordinary `BitBlt` for premultiplied alpha.

When adding hooks, follow an **existing** pattern in the nearest `*Hooks.cpp` or in
GlassShared; do not add a new GDI+ stack.

## What NOT to do

- Do not add **GDI+** (`Gdiplus`) or port GDI+-dependent drawing from BWM
  (`GdipCreateBitmapAlpha` and similar); use **GDI**, `BitmapUtils`, and
  `WinApiUtils::CreateSolidColorBrushWithAlpha` (see “Drawing and alpha” above).
- Do not write directly to an IAT slot, bypassing IATRegistry.
- Do not call `RemoveWindowSubclass` from a foreign thread; use
  `WM_GLASS_DETACH_*` + `SendMessageTimeoutW`.
- Do not access GlassCore providers after `IsShuttingDown() == true`.
- Do not create new 2D dispatchers (`g_comboDispatcher`, etc.); use only
  `g_overallMap`.
- Do not use `GetParent()` to determine ComboLBox style (it has `WS_POPUP` and no
  parent); inspect the styles on the window itself.
- Do not use `PostMessageW` for messages that require acknowledgement before the
  target object is destroyed; use `SendMessageTimeoutW` only.
- Do not close `hMap` in `WriteHostPid`; keep the handle in `s_hostPidMapping` until
  `ClearHostPid`.
- **Do not declare `WM_APP` messages locally** in individual files. All custom
  platform window messages (based on `WM_APP`) are declared only in
  `GlassShared\include\GlassMessages.h`.
- **Do not mix PaintDispatcher provider lists.** Each hook must use its own list
  (`HookEndPaint` → `g_paintProviders`, `HookReleaseDC` → `g_getDCProviders`,
  `HookDeleteDC` → `g_compatDCProviders`; post-BeginPaint →
  `g_postPaintProviders` from `HookBeginPaint`). Register Button/Static only
  through `RegisterPaintProvider`: mixing lists allows uxtheme's internal
  `DeleteDC`/`ReleaseDC` to disable IAT hooks in the middle of an animation frame.
- **Do not mix control hooks across files.** ListView / TreeView / Toolbar / etc.
  each have their own `*Hooks.cpp` and `HookDispatcher`. Do not call one control
  module's API from another, export “bridges” between modules to bypass IAT order,
  or inspect another module's `thread_local` session stacks. If a third-party
  module (for example `sysmon.ocx`) has one IAT slot for several controls, use
  **separate** hook bodies and the **IATRegistry** stack (first active occupant;
  nested sessions do not flip it; see “BWM and Glass”, item 4).
- **Do not link peer modules to each other.** The only permitted static linking
  between solution projects for peer/host modules is **GlassShared**; inter-module
  calls are runtime only (`GetProcAddress` / `LoadOptionalModule`). Do not use
  peer-to-peer `ProjectReference` with `LinkLibraryDependencies=true` or import
  libraries from neighboring DLLs. See [ARCHITECTURE.md](../ARCHITECTURE.md)
  (“Module dependencies”).
