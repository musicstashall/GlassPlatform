# 02 · Process entry, Gate R7, and CoreWindow branching

When a Win32 hook delivers `GlassCompat.dll` to a target process, the system does not blindly inject the entire graphics stack. Initialization passes the stop check (`R7`), process-list filtering (Windows 11: 64 `AttachList` / 21 `BlockList`; Windows 10: 60 / 21 plus present system hosts), and strict classification: **`GlassCore.dll` is never loaded into `CoreWindow` hosts**.

```mermaid
flowchart TD
  A["DllMain → Init"] --> B["InitWorker"]
  B --> C{"Gate R7<br/>HostAlive available, GlassStop not signaled?"}
  C -->|"No (R7)"| STOP["Stop / Dead<br/>Abort + Free"]
  C -->|"Yes"| D{"Allow List?<br/>60+4 attach · 21 block · 55 built-in"}
  D -->|"No"| STOP
  D -->|"Yes"| E{"CoreWindow?<br/>UWP / XAML"}
  E -->|"Yes (UWP)"| F["UICompat + eager WndCompat<br/>no GlassCore or GDI hooks"]
  F --> W["WaitExit"]
  E -->|"No → ordinary HWND"| G{"explorer 11?<br/>IXDE trigger"}
  G -->|"Yes (11)"| H["ExplorerCompat + TaskbarCompat<br/>Win11 IXDE Lazy"]
  G -->|"No"| I["GlassCore 37 `*Hooks.cpp`<br/>+ WndCompat 21 Controls"]
  I --> J["Paint + Subclassing"]
  H --> W
  classDef gate fill:#1f6feb1a,stroke:#1f6feb;
  classDef abort fill:#f851491a,stroke:#f85149;
  classDef core fill:#3fb9501a,stroke:#3fb950;
  class C,D,E,G gate;
  class STOP abort;
  class I,J core;
```

The website's branch filters (“All branches / Regular Win32 / Win11 Explorer / CoreWindow / Stop”) are interactive; in this diagram, branch roles are indicated by node color.

**R7 gate before startup.** The native receiver in `InitWorker` checks that `HostAlive.<arch>` is available and that `GlassStop` is not signaled before opening any graphics handles. This avoids shutdown races.

**Why CoreWindow skips `GlassCore`.** In `ShellExperienceHost`, `StartMenuExperienceHost`, and `SearchHost`, the strict `AppContainer` sandbox and DComp-based XAML composition are incompatible with `GlassCore` GDI/UXTheme hooks. Only `UICompat` and `WndCompat` are loaded there.

Source: [docs.html · section 02](https://glass-platform.ru/docs.html) · ← [01](01-overview) · → [03](03-hooks-pipeline)
