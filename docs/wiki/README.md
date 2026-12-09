# GitHub Wiki: page sources

These are the prepared pages for the repository Wiki. The Wiki was **published** on 2026-11-27 (<https://github.com/musicstashall/GlassPlatform/wiki>, Wiki commit `786fa7c`): 16 pages, 12 Mermaid blocks across 11 pages, with `_Sidebar` and `_Footer` included on every page.

Edit the sources in `docs/wiki/`, then sync them to the Wiki repository using the commands below. The Wiki is a separate Git repository; its files are not part of `master`.

## Contents

| File | Wiki page |
|---|---|
| `Home.md` | Landing page: summary, sections 01–15, links to interactive documentation |
| `_Sidebar.md` | Sidebar navigation on every page |
| `_Footer.md` | Footer shown on every page |
| `01-overview.md` … `15-set-window-backdrop.md` | Technical sections; 11 contain Mermaid diagrams |

## Publishing changes

1. Open <https://github.com/musicstashall/GlassPlatform/wiki> → **Create the first page**, name it `Home`, and paste the contents of `Home.md`. This is the only step that cannot be performed through the API.
2. After that, use Git:

```bash
git clone https://github.com/musicstashall/GlassPlatform.wiki.git
cp docs/wiki/*.md GlassPlatform.wiki/
cp -r docs/wiki/assets GlassPlatform.wiki/
rm GlassPlatform.wiki/README.md   # repository instructions; must not become a Wiki page
cd GlassPlatform.wiki
git add . && git commit -m "wiki: publish sections 01–15 and Mermaid diagrams" && git push
```

3. Verify on GitHub that all 12 Mermaid blocks render: pages `01`–`07`, `09` (2 blocks), `10`, `13`, and `15`.

Inter-page links are relative and omit `.md`, for example `[05](05-window-classifier)`. The Wiki also accepts `[[05-window-classifier]]`. GitHub automatically includes `_Sidebar.md` and `_Footer.md`; the `_` prefix prevents them from becoming regular pages.

## Link policy: website or GitHub

The Wiki intentionally links to both platforms; this is not redundant content:

- **Website** (`glass-platform.ru`) for reading and search: interactive diagrams, filters, simulators, and registry-setting search.
- **GitHub** (`blob/master/...`) for history, diffs, code and issue links, and PR-based edits.

Repository file links must use the **`master`** branch (the default branch). The website's `registry.html` currently links to `blob/main/docs/registry.md`, but this repository has no `main` branch; that URL returns 404.

## GitHub Wiki limitations

| Feature | Status |
|---|---|
| Markdown (GFM): tables, `<details>`, `<kbd>`, `<sub>` | ✅ |
| Mermaid: `flowchart`, `stateDiagram`, `sequenceDiagram`, `classDiagram`, `erDiagram` | ✅ rendered natively |
| SVG/PNG images (`![...](file.svg)`) | ✅ store the image in the Wiki repository |
| `<script>`, `<style>`, `iframe`, `onclick`, `style=""`, classes, IDs | ❌ stripped by the sanitizer |
| Custom themes/fonts/animation, clickable nodes, filters, simulators | ❌ |
| Mermaid block size limit | ~50 KB; very large diagrams may not render |

## What is in the Wiki versus the website

| Website section | Wiki version | Page |
|---|---|---|
| 13-module architecture (planes A/B/C1/C2) | ✅ four `subgraph`s instead of a toggle | [01](01-overview) |
| `GlassCompat::DoInitialize` flowchart | ✅ branch filters represented by node colors | [02](02-init) |
| IAT / PaintDispatcher pipeline | ✅ detour chain for an IAT slot via trampolines | [03](03-hooks-pipeline) |
| GVT1 / 32bpp data flow | ✅ same flow | [04](04-gdi-32bpp) |
| `WindowClassifier` classification | ✅ diagram + steps 0–7 table | [05](05-window-classifier) |
| 3D layer stack (Explorer + Taskbar) | ⚠️ `flowchart BT` + tables instead of isometric view | [06](06-win11-xaml) |
| UICompat / AppContainer CoreWindow | ✅ sandbox boundary shown as a `subgraph` | [07](07-appcontainer) |
| `InjectProcessMap` memory map | ✅ 176 B offset table | [08](08-ipc) |
| Resolver & spectrum (`EffectType` 0–8) + Root Windows 10/11 SWCA/DWM and animation | ✅ cascade + Root pipeline + ET table | [09](09-registry) |
| `SetWindowBackdrop` (pipeline, Windows 10 clipping, 1px Acrylic, Windows 11 titlebar, animation) | ✅ flowchart + ET table and `rcBlur` geometry notes | [15](15-set-window-backdrop) |
| `ExecuteShutdown` sequence (S0 + 1–6) | ✅ `sequenceDiagram` + phase table | [10](10-unload) |
| OpenGlass 3D stack | ⚠️ `flowchart LR` canvas pipeline | [13](13-openglass-textures) |
| Simulators: `IATRegistry`, taskbar corners, Texture Lab | ❌ website only | — |

All 12 Mermaid blocks in `docs/wiki/` were parsed with `mermaid@11` (`parse()`); syntax is valid. The publishing model is structural diagrams in the Wiki, with interactive features and simulators available only on the website via the “interactive version” link.
