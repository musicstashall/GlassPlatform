# GlassSetup mockups

The permanent mockup catalog is `index.html`. In LIVE PREVIEW it opens at the
root of the “GlassSetup Mockups” server.

From the solution root:

```sh
python GlassSetup/tools/preview_mockups.py --port 8080
```

The server is read-only and listens on `0.0.0.0`; use the browser's preview
address, not localhost for another service. It serves only this directory and
`/runtime/` → `GlassSetup/res/` (`/res/` is also available for relative URLs in the
older concept mockup), checks for path traversal outside the allowed roots, and
does not show directory listings. It exposes no system-servicing commands.

## Contents

- **Installer language selection:** `language-selection.html` is an interactive
  mockup of the first page in the same window, before wizard initialization. The
  Next button shows a demonstration loading state only. The mockup does not write
  the language, launch Setup, or call Windows APIs.
- **Current UI · plan and cards:** the actual `res/slideshow.html`, not a separate
  interface copy. The catalog loads it in an iframe with a mock WebView host. Only
  the preview copy adapts virtual-host URLs and CSP; the production resource is
  not changed for the server. `assets/banner.png` corresponds to the native mapping
  to `res/welcome_banner.png`. The mock host gets shared RU/EN labels and product
  names from `res/strings/Common.rcinc` through `/runtime/wizard-strings.json`;
  preview has no separate translation copy.
- Setup/Unins selection, RU/EN, update scenarios, damaged products, first
  installation, final page after removal, empty panels, Setup version checking,
  and error details. Versions, sizes, warnings, and removal results are
  **demonstration data**, not results of inspecting a computer.
- “Remove all” changes only row intent; the mock host acknowledges it
  asynchronously using the same state format. It invokes neither MSI nor the
  native engine. The fixture does not prove a Windows transaction and does not
  model all preflight/refusal gates.
- **Provided card reference:** `warning-card-reference.png`, the original example
  from the user request (yellow triangle at the upper right).
- **Concepts A / B / C:** the saved `product-maintenance-concepts.html`.

Example direct scenario:
`/?app-mode=unins&locale=en&scenario=updates`.

## Tests

- `tests/maintenance_ui_dom_test.cjs`, `maintenance_entry_dom_test.cjs`,
  `managed_removal_dom_test.cjs`: production DOM through external `jsdom@26`.
- `tests/mockups_preview_smoke.cjs`: real Chromium through external
  `playwright-core` + `@sparticuz/chromium`; set `NODE_PATH` and
  `GLASS_PREVIEW_URL` to the running read-only server. On Linux without NSS/NSPR,
  the required shared libraries are needed (Arena used the `al2023` bundle from
  the Chromium package with `LD_LIBRARY_PATH=/tmp/al2023/lib`).
- `GLASS_PREVIEW_SCREENSHOT` is an optional screenshot path outside tracked files,
  for example `.cache/glass-ui/mockups-latest.png`.

Tests cover idle/hover and damaged-state colors, popup/Escape/focus return,
“Remove all”/cancel, no warnings in the plan, Setup/Unins, RU/EN, final page, error
detail labels and copy menu from the shared catalog, empty-list geometry/centering,
short Checking copy, and availability of the provided reference. These are UI tests,
not an MSVC/WiX build or actual removal on Windows.

## SecureUxTheme versions and highlighted cards

The `sut-local` / `sut-release` scenarios show a verified local MSI and an offer
based only on GitHub metadata, respectively. MSI 4.0.0 / release 4.1.0 are
**demonstration values**, not live GitHub results. “GlassSetup Mockups” remains the
entry point to the catalog. Chromium also checks that yellow/red/green dominant
colors persist on hover and that the version-source label remains visible after
selecting installation.

## Plan panel: notification details

The panel shows only a short warning-count summary and “Details”. Full text is in
the dialog, not in task rows. This supersedes the previous rule that the panel had
no notifications. “Accept all recommendations” selects only available updates,
damaged products, or explicitly recommended items; healthy products are
reinstalled manually. The red “Remove all products” row is hidden when there is
nothing else to add to the removal plan. Removal is still only planned.

## SecureUxTheme removal unavailable

`sut-active` and `sut-unloading` demonstrate a visible explanatory trash icon:
clicking it opens the refusal reason without Remove IPC or changing the plan. This
does not authorize removal of an active component. “Remove all products” is hidden
when the only product is blocked SUT. Fixture reasons and states are demonstration
data.

After the lifecycle clarification, `sut-pending` means registration exists before
the hook's first load: the normal trash icon adds Remove to the plan instead of
blocking it while waiting for a restart. `sut-unloading` separately models a hook
that remains loaded after registration is disabled (removal of that hook is not yet
implemented). The fixture does not execute MSI.
