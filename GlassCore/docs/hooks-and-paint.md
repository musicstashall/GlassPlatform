# IAT, PaintDispatcher, and Narrow Hooks

**Code:** `GlassCore/src/Subsystems/PaintDispatcher.cpp`, `GlassCore/src/Hooks/RootWindowHooks.cpp`, `GlassCore/src/Hooks/RootGdiHooks.cpp`.

## Architecture

On attach, `RootWindowHooks::ClassifyRootWindow` classifies a window's imports and stores separate hook sets for three channels:

| Channel | Begin / end | Purpose |
|---|---|---|
| Paint | `BeginPaint` / `EndPaint` | Drawing in a regular paint session |
| DC | `GetDC` / `ReleaseDC` | Drawing performed outside `WM_PAINT` |
| Compatible DC | `CreateCompatibleDC` / `DeleteDC` | Temporary memory DCs |

`PaintDispatcher` calls the providers registered for the corresponding channel. IAT slots are registered through `IATRegistry` and `HookDispatcher`; hooks pass unsupported calls through to the original. Provider lists and the completion of their sessions are independent.

## Windows 10 menu-bar item backgrounds

`UxThemeHooks` handles the menu bar within a bounded drawing session. For the `Menu` theme, the `GetThemeColor` hook substitutes black for `TMT_FILLCOLOR` only for the background and normal/inactive states of a menu-bar item; hot and pressed states remain on the standard theme path.

On Windows 10 build `18363` x64, UxTheme uses `GdiDrawStream` for a repeated background operation. The detour is enabled only on x64 build `18363`. Handling requires an active menu-bar scope, an enabled UxTheme hook, caller `uxtheme.dll`, a readable 96-byte payload with the expected header, and a DC matching its owner. It validates `MM_TEXT`, the DC origin and window/viewport origins, the destination from `GetMenuBarInfo`, and a clip exactly matching one item's rectangle from `GetMenuItemRect`. If the clip covers the entire destination (ambiguous case), any guard does not match, or `PatBlt(BLACKNESS)` fails, the original `GdiDrawStream` is called. The payload is not modified.

The `GdiDrawStream` layout is undocumented, so this path is limited to Windows 10 build `18363` x64. The hook is not installed on other configurations.

## Semi-transparent native button backgrounds

In `ButtonHooks::InvokeButtonDrawThemeBackgroundImpl`, a themed push button with intermediate alpha has its current drawing area cleared to a black Glass base before source-over drawing. This applies only to the native `Button`, part `BP_PUSHBUTTON`, and alpha `1..254`. If `PatBlt` fails, the call is passed to the original theme draw. An identical repeated draw of a native button is suppressed using an HWND, theme, part, state, and rectangle key.

## Bottom strip of a standard dialog

`Root_MyRectangle` recognizes a narrow USER32 call for a Glass-allowed top-level window of class `#32770`: `MM_TEXT`; the rectangle runs from an interior client point to the bottom edge and spans the client width; a patterned brush and null pen are selected. Such a `Rectangle` call is skipped and returns `TRUE`, leaving the established Glass-black base. All other calls go to the original function.

## Debug detours

`DebugDetourHooks` is a separate set of opt-in detours for Debug builds only. `DDH_GdiDrawStream` is an independent diagnostic detour; it must not be enabled alongside the production detour for the same export. This notably applies to Windows 10 build `18363` x64, where `UxThemeHooks` owns that export.
