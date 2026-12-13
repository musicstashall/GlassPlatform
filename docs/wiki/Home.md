# GlassPlatform · Technical Documentation

**GlassPlatform** is an in-process visual customization system for Windows 10/11 (DWM Blur / Acrylic / Mica / Aero Glass). The solution has 13 modules, dual x86/x64 architecture, and no static linking between peer DLLs: cross-module calls use explicit C exports, `GetModuleHandleW`, `Shared::GlassStop`, and shared kernel memory.

| | |
|---|---|
| Solution modules | **13** |
| `*Hooks.cpp` files in `GlassCore/src/Hooks` | **37** (32 + 5 in subdirectories) |
| `WndCompat` controls / popup families | **21 / 4** |
| Attach / block / built-in lists | **64 / 21 / 55** |
| `InjectProcessMap::Slot` / `TrayXamlPolicy.v4` | **176 B / 108 B** |
| `WM_APP` message range | **0x200 .. 0xD00** |

## Changelog

Browse the [full change history](Changelog), including [Unreleased changes](Changelog-Unreleased). Short release summaries and downloadable assets are available on [GitHub Releases](https://github.com/musicstashall/GlassPlatform/releases).

## Sections

| No. | Section | Diagram |
|---|---|---|
| 01 | [13-module overview and trust-boundary diagram](01-overview) | Mermaid · zones A / B / C1 / C2 |
| 02 | [Process entry, Gate R7, and CoreWindow branching](02-init) | Mermaid · flowchart |
| 03 | [37 hook implementation files, `IATRegistry`, and `PaintDispatcher`](03-hooks-pipeline) | Mermaid · flowchart |
| 04 | [32bpp pipeline, text glow, and GVT1 capsule](04-gdi-32bpp) | Mermaid · flowchart |
| 05 | [`GlassAttachGate`, six `WindowClassifier` roles, and 21 + 4 handlers](05-window-classifier) | Mermaid · flowchart |
| 06 | [Explorer WinUI 3 IXDE (Zones 3/4) and six TaskbarCompat surfaces](06-win11-xaml) | Mermaid · layer stack |
| 07 | [UICompat: AppContainer, PLM, and `TrayXamlPolicy`](07-appcontainer) | Mermaid · trust zones |
| 08 | [Two-layer IPC, kernel objects, and binary sections](08-ipc) | 176 B layout table |
| 09 | [Registry hierarchy, root effects, and `EffectType` 0–8](09-registry) | Mermaid · cascade + Windows 10/11 pipeline |
| 10 | [Deterministic `ExecuteShutdown` unload (S0 + phases 1–6)](10-unload) | Mermaid · sequence diagram |
| 11 | [GlassShellExt, LogViewer, GlassSettings, and service/task modes](11-tools) | — |
| 12 | [Build, five installer MSI packages, and signing](12-build-signing) | — |
| 13 | [OpenGlass reflection textures and `ReflectionTextureService`](13-openglass-textures) | Mermaid · flowchart |
| 14 | [TaskbarCompat UI indicator and the meaning of `DiagTaskbar`](14-glasssettings-ui-indicators) | — |
| 15 | [`SetWindowBackdrop`: effects, Windows 10 clipping, and transitions](15-set-window-backdrop) | Mermaid · flowchart; `rcBlur` geometry in text |

## Website and GitHub

The documentation is available on two platforms for different reading workflows; these are not duplicate copies.

| Document | Website | GitHub |
|---|---|---|
| 13-section technical documentation | [docs.html](https://glass-platform.ru/docs.html) — interactive diagrams, branch/role filters, simulators | [this Wiki](Home) — the same sections as text and Mermaid diagrams |
| `HKCU\\Software\\StanislavKa\\GlassPlatform` registry settings | [registry.html](https://glass-platform.ru/registry.html) — search, override tables, section filters | [`docs/registry.md`](https://github.com/musicstashall/GlassPlatform/blob/master/docs/registry.md) — Markdown source and Git history |
| Build signatures and coverage | No dedicated website page | [`docs/signing.md`](https://github.com/musicstashall/GlassPlatform/blob/master/docs/signing.md) |
| Installation and configuration | [help.html](https://glass-platform.ru/help.html) | — |

**Which link should I use?** Use the website to look up a setting or explore a diagram. Use the repository file for history, diffs, code/issue links, PR edits, or an exact statement to quote. If the copies diverge, use the repository file: `registry.html` identifies `docs/registry.md` as its source.

## Interactive version

Some website diagrams are interactive (clickable nodes, role filters, `IATRegistry` and taskbar-corner simulators). GitHub Wiki does not support these: GitHub strips scripts, styles, and `iframe` elements. Full versions:

- [Technical documentation · docs.html](https://glass-platform.ru/docs.html)
- [Registry reference](https://glass-platform.ru/registry.html)
- [Guides](https://glass-platform.ru/help.html)

Wiki page sources are kept in `docs/wiki/` in the repository.
