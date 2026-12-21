# Glass UI Studio

Glass UI Studio is a standalone desktop constructor for `*.glasspatch` files —
declarative patches for GlassPlatform that classify custom window classes and
name the drawing hooks used for glass. Patches are data, not code: the file
stores a process scope, classification and hooks from a supported catalog.

## What it does

- **Target and single window tree** — pick an application; the tree lazily shows
  its top-level windows and child controls with classification badges. The tree
  is replaced when the target root changes; hover/selection expands only the
  current path.
- **Highlight frame** — a click-transparent layered overlay around the selected
  or hovered element (32-bpp DIB, GDI only), placed above the target root but
  below unrelated higher windows, topmost for topmost/popup/tooltip targets.
- **Crosshair live pick** — `Ctrl+Alt+P` arms the crosshair; dragging its grip
  over a menu or combo does not activate the studio and does not dismiss the
  popup. Dropping selects the deepest element under the cursor. `Esc` cancels.
- **Classify dialog** — role/kind, optional `parentClass`/`styleMask`, scope
  **this process / all processes**, and hooks:
  - background APIs with `opaqueBlack` (opaque black base) or `alphaBrush`
    (alpha brush for coloured elements);
  - text APIs;
  - the caller module name fixed for every hook.
  Auto mode writes the standard hook preset for the selected `ControlKind`;
  manual mode lets the user pick a catalog API, mode and caller module.
- **Patch document** — `.glasspatch` (`glasspatch/1`, UTF-8 JSON). Local source
  files live in `%LOCALAPPDATA%\GlassPlatform\Patches\Local\`; “Save” also
  writes an enabled snapshot to `%LOCALAPPDATA%\GlassPlatform\Patches\Enabled\`.
  The platform reads only `Enabled` and hot-reloads changed snapshots.
- **GitHub catalog** — the Catalog dialog fetches
  `Resources/Patches/catalog.json` from the platform repository, caches it,
  downloads patch files with size and SHA-256 verification, and enables a
  snapshot only on an explicit action. The platform itself never uses the
  network. Catalog entries are published as files under `Resources/Patches/`;
  the catalog starts empty.

## Patch model

```json
{
  "schema": "glasspatch/1",
  "id": "local.example.custom-button",
  "name": "Example App — CustomButton",
  "scope": "process",
  "process": { "exe": "ExampleApp.exe", "arch": "x64" },
  "rules": [{
    "match": { "class": "XyzCustomButton", "match": "exact" },
    "classify": { "role": "Control", "kind": "Button" },
    "hooks": {
      "background": [
        { "api": "uxtheme!DrawThemeBackground", "mode": "opaqueBlack",
          "caller": { "module": "ExampleApp.exe", "match": "direct" } }
      ],
      "text": [
        { "api": "user32!DrawTextExW",
          "caller": { "module": "ExampleApp.exe", "match": "direct" } }
      ]
    },
    "origin": "manual",
    "verified": false
  }]
}
```

`scope: "all"` uses `"process": null` and applies to matching windows in every
non-excluded process; the caller module is then the main discriminator. Only
APIs, modes and fields from the built-in hook catalog are accepted
(`GlassShared/include/GlassPatch.h`). Addresses, RVA, paths, scripts and unknown
fields are rejected. Classification support for process scope, architecture,
product, version range and optional SHA-256 is implemented in
`WndCompat/Tracker/PatchOverlay.cpp`.

## Current limitations

- The studio shell is native Win32, not WinUI 3; the planned WinUI 3 shell and
  shared package-version contract with GlassSettings are not implemented.
- The hook list is parsed, validated, edited and stored, but the GlassCore hook
  runtime that would install and enforce these hooks is not wired yet. The
  platform currently applies the classification part of a patch.
- There is no Detours probe agent, call-stack paint map, or live platform
  preview yet; manual mode uses catalog pickers rather than trace evidence.
- The patch library UI, enabled-state pinning for server updates, and deferred
  GlassSetup product/association work are not implemented.

## Building

Open `GlassProject.sln` in Visual Studio 2022 and build `GlassUIStudio`
(x86 or x64). Dependencies: `GlassShared` (project reference) and
`Microsoft.Windows.ImplementationLibrary` (NuGet, restored from
`packages.config`). `--validate <file.glasspatch>` validates a patch without
opening the UI and is used by `GlassSetup/tests/glass_patch_contract.py`.

## Hotkeys

| Key | Action |
| --- | --- |
| `Ctrl+Alt+T` | Pick target: floating picker overlay (never steals focus) |
| `Ctrl+Alt+P` | Arm the crosshair (live pick) |
| `Ctrl+Alt+D` | Classify the selected window |
| `Esc` | Exit the current pick mode without dropping |
| `Ctrl+Alt+Esc` | Same as `Esc`, always registered |
| `F1` | Help |

## Workflow

1. **Pick target…** and select an element in the tree, or use the crosshair.
2. **Classify…** and choose the scope, kind and hooks.
3. **Save patch** — writes the local source and the enabled snapshot.
4. **Repaint…** — force a repaint of the target application.
5. **Catalog…** — browse, verify and enable patches from GitHub.
