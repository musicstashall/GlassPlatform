# GlassShared

**Related code:** `GlassShared/` — static library with shared code for host and peer
DLLs, including `GlassModulePath`, `RegHelper`, `GlassPlatformTask`, `WM_GLASS_*`
messages, and injection policies.

Static linking between solution projects is the only permitted project-to-project
linkage for peer/host modules. See [ARCHITECTURE.md](../ARCHITECTURE.md).

## Documentation

| Topic | Guide |
|---|---|
| GDI drawing and alpha | [docs/gdi-alpha.md](docs/gdi-alpha.md) |
| Windows 10 + SWCA: edge clipping and Acrylic | [docs/win10-swca-backdrop.md](docs/win10-swca-backdrop.md) |
| Windows 11 + SWCA: Acrylic non-client title bar | [docs/win11-swca-acrylic-titlebar.md](docs/win11-swca-acrylic-titlebar.md) |
| Platform install paths, x86/x64, Wow6432Node | [docs/platform-installer.md](docs/platform-installer.md) |
| Platform shutdown via `Shared::GlassStop` | [docs/stop-unification.md](docs/stop-unification.md) |
