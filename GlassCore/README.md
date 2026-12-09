# GlassCore

**Related code:** `GlassCore/`

### Key GlassCore subsystems

- **IATRegistry** — registry of IAT slots with a single-occupancy stack (first-owner-wins). Resolves conflicts when multiple dispatchers target one slot, without chains or trampolines.
  - A slot always contains **exactly one** detour: the first active registrant (nested sessions do not flip the slot; this matches BWM `hookRef` behavior); `outOriginal` is always the real original. Scenario composition across different `*Hooks.cpp` files is done **only** by narrow hook bodies that pass through to the real `orig`, **not** by exporting helper APIs from one module to another (that would defeat the separation into files and the purpose of IATRegistry).
- **HookDispatcher\<N,M\>** — template IAT-hook dispatcher for one module. Routes all IAT writes through IATRegistry. Does not write to memory directly.
- **OverallHookMap** — 3D dispatcher: module → hook index → slot. Single point of access for all per-module IAT hooks.
- **PaintDispatcher** — global Detours interceptor for BeginPaint/EndPaint/GetDC/ReleaseDC/CreateCompatibleDC/DeleteDC. Four independent provider lists: `g_paintProviders` (pre-BeginPaint / EndPaint), `g_postPaintProviders` (after successful BeginPaint — HDC and PAINTSTRUCT; registered by UiRibbon for NetUI / NetUiToolWindow), `g_getDCProviders` (GetDC/ReleaseDC), and `g_compatDCProviders` (CreateCompatibleDC/DeleteDC). Button/Static register **only** through `RegisterPaintProvider` — uxtheme::EndBufferedPaint's DeleteDC does not reach them. The thread-local `g_dcStack` stores (HWND, HDC) pairs to support nested sessions.
- **Animation** — popup-window animations (DComp + WAM). `~PopupIn()` uses `SendMessageTimeoutW` to synchronously remove SubclassProc before destroying the object. **Flyout NC-frame ordering:** [FlyoutBorderPaintOrder.md](docs/FlyoutBorderPaintOrder.md) — defer until uncloaking, `FrameOnly` post-uncloak; do not change without an explicit request.

### GlassCore — things to keep in mind

- All IAT writes go through `IATRegistry`, never directly through `WriteMemory`.
- `EnableHooksOnModule` / `DisableAllOverallHooks` are the only hook enable/disable entry points.
- `g_overallMap` is the unified 3D dispatcher; `g_comboDispatcher` and `g_animDispatcher` have been removed.
- DLL order in `g_overallHookDep` matters (forwarders come first for DrawTextW/DrawTextExW).
- Use a separate hook-installation implementation for each control group, in separate files.
- When adding a hook, update `OHK_COUNT` in the `OHK_*` enum.
- **Multiple detours on one import (e.g. `BitBlt` in `comctl32`):** a slot has one occupant — the first active registrant (stacked in `IATRegistry`; nested sessions do not flip it). For the “stripe before ListView icons” scenario, call `ListViewControl::Startup()` first in `Engine::Initialize` (base ref on `BitBlt`), then `ScrollBar::Startup()` — with no cross-calls between `*Hooks.cpp` files.
- **UiRibbon** (`UiRibbonHooks.cpp`): IAT hooks for `UIRibbon.dll` during `BeginPaint`/`EndPaint` sessions for `NetUI` and `NetUiToolWindow`. Ribbon popups: `NetUiToolWindow_Attach` on the “Net UI Tool Window” / Layered shell (called from the child `NetUIHWND` in WinEvent, not a separate CREATE case) → `DropDownEventProvider::OnNetUiToolWindow*` → `GlassCore::UiRibbon`. These windows must **not** use `DropDown_Attach` (otherwise `OnDropDownShow` makes them invisible). **GdiGradientFill** (inspired by BWM `KbxLabelHooks`): only during `IsNetUiRibbonTooltipPaintSession()` use `PatBlt(BLACKNESS)` within the clip; otherwise call `orig`. The IAT slot may be absent — check the `GdiGradientFill=0` log.
- **IeServer** (`IeServerHooks.cpp`): IAT hook only for `StretchBlt` in `mshtml.dll`; sessions for windows with `GlassControlKind::InternetExplorer_Server` via `PaintDispatcher` (`RegisterPaintProvider` + `RegisterGetDCProvider`). The HWND marker is set by `WndCompat::IeServer_Attach` (no subclass). In the hook: copy the frame to a 32bpp DIB, apply a soft mask to “background” colors (white, `COLOR_WINDOW`, MMC gray), optionally apply a 3×3 alpha blur, premultiply, and call `GdiAlphaBlend` on the target DC.
- **Animation:** `~PopupIn()` uses `SendMessageTimeoutW` (NOT PostMessage!) to synchronously remove SubclassProc. Violating this leaves dangling dwRefData and can crash after DLL unload.
- **PaintDispatcher:** register providers before `PaintDispatcher::Startup()`; call `PaintDispatcher::Shutdown()` last (after all controls). Each hook pair uses its **own** isolated provider list:

  | Acquire | Release | Provider list | Registration |
  |---|---|---|---|
  | `HookBeginPaint` | `HookEndPaint` | `g_paintProviders` | `RegisterPaintProvider` |
  | `HookGetDC` | `HookReleaseDC` | `g_getDCProviders` | `RegisterGetDCProvider` |
  | `HookCreateCompatibleDC` | `HookDeleteDC` | `g_compatDCProviders` | `RegisterCompatDCProvider` |

  Additionally, after the original `BeginPaint` succeeds, `HookBeginPaint` calls `g_postPaintProviders` (`RegisterPostPaintProvider`); the callback returns `bool` (background cleared), and the dispatcher then clears `PAINTSTRUCT::fErase`. There is no paired Release in the dispatcher.

  Button and Static register **only** through `RegisterPaintProvider`. `HookDeleteDC` and `HookReleaseDC` access only their own lists and never reach `g_paintProviders` — this is intentional and must not change.

## Documentation

| Topic | Document |
|---|---|
| IAT / PaintDispatcher | [docs/hooks-and-paint.md](docs/hooks-and-paint.md) |
| Porting from BWM | [docs/bwm-and-donors.md](docs/bwm-and-donors.md) |
| Flyout NC / PopupIn | [docs/FlyoutBorderPaintOrder.md](docs/FlyoutBorderPaintOrder.md), [docs/DropDownAnimBorderMatrix.md](docs/DropDownAnimBorderMatrix.md) |
| Popup Menu/Tooltip Advanced | [docs/PopupAdvancedRendering.md](docs/PopupAdvancedRendering.md) |
| Scrollbar | [docs/ScrollbarRendering.md](docs/ScrollbarRendering.md) |
| Extension dialog GDI | [docs/ExtensionDialogGdi.md](docs/ExtensionDialogGdi.md) |
| Root advanced icon background | [docs/RootAdvancedIconBackground.md](docs/RootAdvancedIconBackground.md) |
| Text / ink | [docs/glasscore-text.md](docs/glasscore-text.md) |
| GDI / alpha (GlassShared) | [GlassShared/docs/gdi-alpha.md](../GlassShared/docs/gdi-alpha.md) |
