# Glass UI Studio

WinUI 3 desktop constructor for `*.glasspatch` files — declarative GlassPlatform
patches that classify custom window classes and name the drawing hooks used for
glass. Patches are data, not code: a file stores a process scope, classification
rules and supported hooks with the caller module.

## Implemented

- **WinUI 3 shell** (`GlassUIStudio.csproj`, .NET 9, Windows App SDK 2.1.3,
  self-contained unpackaged output) with a three-pane Fluent layout: patch
  library, single window tree and inspector.
- **Probe overlay** owned by a dedicated message thread:
  - a round non-activating HUD grip; a click arms Probe without taking focus
    from a target menu or combo;
  - `Ctrl+Alt+Shift+P` global hotkey (registered on the overlay thread) and
    `Esc` cancellation through a low-level keyboard hook;
  - layered 32-bpp highlight frame with rounded border, glow and z-order
    relative to the target root (topmost for topmost/popup/tooltip targets);
  - low-level mouse hook suppresses only the click used to lock so the menu item
    under the cursor is not activated;
  - classic `#32768` menus highlight the actual item rectangle through
    `MN_GETHMENU`/`MenuItemFromPoint`; other popups are highlighted as windows.
- **One tree, no accumulation** — every target root replaces the tree. The path
  to the hovered/locked element is expanded; owned popups are attached under
  their owner. Clicking a node highlights that HWND in the target. Studio adds
  `WS_EX_NOACTIVATE` during a locked session so clicking tree nodes does not
  dismiss the inspected popup.
- **Inspector** — `WindowRole`/`ControlKind`, scope **this process / all
  processes**, optional `parentClass` and `styleMask`; automatic standard hook
  preset or manual background/text hooks with `opaqueBlack` / `alphaBrush`
  modes, a caller module and a live hook summary.
- **Patch storage** — `%LOCALAPPDATA%\GlassPlatform\Patches\Local\<id>.glasspatch`
  sources and `%LOCALAPPDATA%\GlassPlatform\Patches\Enabled\<id>.glasspatch`
  snapshots read by the platform. Save and enable are one explicit action.
- **Local library** — lists local and enabled patches, loads a selected patch
  into the editor.
- **GitHub catalog** — fetches
  `Resources/Patches/catalog.json` from the platform repository, falls back to
  an offline cache, verifies downloaded files by size and SHA-256, validates the
  patch id/scope, caches them and enables only on an explicit button press. The
  platform itself never uses the network. `Resources/Patches/catalog.json` is
  intentionally empty until patches are published.
- **Platform classifier** — `WndCompat/Tracker/GlassPatchRegistry.cpp` loads
  enabled snapshots, matches process scope/arch/product/version/SHA-256 and
  class/`parentClass`/`popup`/`styleMask`, resolves conflicts by specificity and
  applies the classification in `WindowClassifier::Classify`. Changes in
  the Enabled directory are hot-reloaded and matching processes are rescanned.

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

`scope: "all"` uses `"process": null`. Only APIs, modes and fields from the
built-in hook catalog are accepted (`GlassShared/include/GlassPatch.h` and
`GlassUIStudio/Models/GlassPatchModels.cs`). Addresses, RVA, paths, scripts and
unknown fields are rejected. The C# studio validates on save and via
`GlassUIStudio.exe --validate <file.glasspatch>`; the C++ model in GlassShared
performs the same strict validation for the platform.

## Not implemented yet

- GlassCore does not install or enforce the patch hook list yet; the platform
  applies classification only. `opaqueBlack`/`alphaBrush` and text hooks are
  validated, stored and shown, but no patch-driven drawing runtime is wired.
- There is no Detours probe agent, call-stack paint map or live platform preview.
  Manual hooks are chosen from the catalog rather than from observed trace
  evidence; `verified` remains false.
- Dragging the reticle is replaced by click-to-arm on the HUD plus click-to-lock;
  the HUD is not a draggable grip yet.
- Popup menu items are highlighted as menu item rectangles, but the tree contains
  the menu HWND rather than a virtual item node.
- The GlassSetup product entry, MSI and `.glasspatch` file association are not
  implemented. Patches themselves are never installed by MSI.
- Mouse/keyboard hook behavior, `WS_EX_NOACTIVATE` pointer input in WinUI 3 and
  multi-monitor DPI need a live Windows desktop acceptance run; the contract
  test only validates the patch model and source structure.

## Build and tests

Build the WinUI project for x64 or x86 (output in
`Build\<Platform>\<Configuration>\GlassUIStudioUnpackaged\`):

```powershell
msbuild GlassUIStudio\GlassUIStudio.csproj /p:Configuration=Debug /p:Platform=x64 /restore
python GlassSetup\tests\glass_patch_contract.py
```

The contract test runs two valid and twelve invalid fixtures through the built
studio executable; it is not a UI or probe interaction test.
