# Glass UI Studio

Glass UI Studio is a standalone desktop utility for designing, inspecting, and
saving `*.glasspatch` classification patches for the GlassPlatform compositor —
a Windhawk-style workflow for windows that the classification stack does not
handle.

> Design overview: [docs/glass-ui-studio.md](../docs/glass-ui-studio.md).

## What it does

- **Pick a target process** — a picker overlay selects any visible window and
  loads its top-level window tree.
- **Window tree with classification badges** — lazy expand per process, filter
  box, amber (unclassified) / blue (patched) / grey (root container) badges.
- **Details panel** — class, title, PID, parent class, style, bounds, and the
  current patch verdict for the selected window.
- **Highlight frame** — a click-transparent layered overlay around the selected
  element in the target application (32-bpp DIB, GDI only, no GDI+), with an
  amber/blue state color and an always-on-top option for occluded elements.
- **Crosshair live pick** — Ctrl+Alt+P arms the crosshair; dragging the handle
  shows the deepest element under the cursor, releasing selects the root window
  in the tree without stealing focus from the target application.
- **Classify dialog** — record role/kind plus optional `parentClass` and
  `styleMask` conditions for the selected window.
- **Patch document** — save the current classification set to
  `%LOCALAPPDATA%\GlassPlatform\Patches\<app>.glasspatch`. The running platform
  picks the file up through its directory watcher and rescans the affected
  application automatically.

## Building

Open `GlassProject.sln` in Visual Studio 2022 and build `GlassUIStudio`
(x86 or x64). Dependencies: `GlassShared` (project reference) and
`Microsoft.Windows.ImplementationLibrary` (NuGet, restored from
`packages.config`).

## Hotkeys

| Key | Action |
| --- | --- |
| `Ctrl+Alt+T` | Pick target: floating crosshair widget (never steals focus) |
| `Ctrl+Alt+P` | Arm the crosshair (live pick): click to select |
| `Ctrl+Alt+D` | Classify the selected window |
| `Esc` | Exit the current pick mode without dropping (registered while armed) |
| `Ctrl+Alt+Esc` | Same as `Esc`, always registered |
| `F1` | Help |

## Workflow

1. **Pick target…** — choose the application window to analyze.
2. Select a window in the tree (or drop the crosshair on it).
3. **Classify…** — record role/kind and optional match conditions.
4. **Save patch** — write the `*.glasspatch` file.
5. **Repaint…** — force a repaint of the target application (same
   `WM_NCPAINT` force as the overlay auto-reload path).

The platform hot-reloads the patch: classification rules apply to subsequent
window creation and rescans, unclassified windows receive standard glass
through the normal attach/repaint pipeline.
