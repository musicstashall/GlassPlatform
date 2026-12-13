# 01 · 13-module overview and trust-boundary diagram

Each component is built as an isolated DLL or executable host, **without static linking between peer DLLs**. Cross-module calls and ownership transfer happen only through explicit C exports, `GetModuleHandleW`, `Shared::GlassStop`, and shared kernel memory.

```mermaid
flowchart TB
  subgraph A["ZONE A · Control Plane + Hosting (admin / user session)"]
    SET["GlassSettings<br/>.NET 9 · WinUI 3 UI"]
    HOST["GlassHost<br/>Rundll32 x64 + x86 · HostAlive"]
    EXT["GlassShellExt<br/>COM · MSIX Sparse"]
    TOOLS["LogViewer + GlassSetup<br/>Named Pipe · WiX 5 MSI"]
  end
  subgraph B["ZONE B · Win32 Process Gateway + Hook Engine"]
    COMPAT["GlassCompat.dll<br/>Gate R7 · ExecuteShutdown"]
    CORE["GlassCore.dll<br/>37 *Hooks.cpp · PaintDispatcher · GVT1"]
    WND["WndCompat.dll<br/>21 Controls · 4 Popups"]
  end
  subgraph C1["ZONE C1 · Explorer WinUI 3 (Zone 3/4 IXDE)"]
    EXP["ExplorerCompat.dll"]
    TASKBAR["TaskbarCompat.dll<br/>6 Surfaces · BorderDrawMode"]
  end
  subgraph C2["ZONE C2 · AppContainer sandbox (no GlassCore)"]
    UI["UICompat.dll<br/>SEH · tid · JoinAll(8000)"]
    WNDC["WndCompat.dll<br/>no GDI hooks"]
  end
  SHARED["GlassShared (static lib)<br/>GlassMessages 0x200..0xD00 · InjectProcessMap 176 B<br/>TrayPolicy 108 B · GlassStop · 32bpp GDI"]
  SET --> HOST
  HOST --> COMPAT
  EXT --> COMPAT
  COMPAT --> CORE
  COMPAT --> WND
  COMPAT --> EXP
  COMPAT --> TASKBAR
  COMPAT --> UI
  COMPAT --> WNDC
  CORE --- SHARED
  WND --- SHARED
  EXP --- SHARED
  TASKBAR --- SHARED
  UI --- SHARED
```

**Interactive view.** On the website, nodes can be explored by clicking and planes can be toggled. This Wiki version shows three subgraphs: Control Plane, Win32 Gateway, and Win11 IXDE.

## Solution modules

| Module | Artifact / context | Responsibility |
|---|---|---|
| `GlassHost` | `Rundll32.exe` (x64 + x86) | Dual-architecture host: `WH_CBT`/`WH_CALLWNDPROC`, `HostAlive`, `InjectProcessMap.v2` |
| `GlassCompat` | `GlassCompat.dll` | Gate R7, CoreWindow branching, lazy Win11 DLL loading, `ExecuteShutdown` |
| `GlassCore` | `GlassCore.dll` | 37 `*Hooks.cpp` files in `src/Hooks` (32 + 5 in subdirectories), `IATRegistry`, four-channel `PaintDispatcher`, `GlobalTextGlow`, `GVT1` |
| `WndCompat` | `WndCompat.dll` | `WindowClassifier`, `GlassAttachGate`, 21 controls and 4 popup/menu interceptors |
| `ExplorerCompat` | `ExplorerCompat.dll` | Win11 WinUI 3 IXDE (Explorer Zones 3/4), `RestoreExplorerChrome` on unload |
| `TaskbarCompat` | `TaskbarCompat.dll` | Taskbar and related XAML surfaces, `BorderDrawMode` 0/1, `SeparateZones`, `CornerType` 0..5 |
| `UICompat` | `UICompat.dll` | `AppContainer` isolation, IXDE `tid` filtering, PLM thaw, `TrayXamlPolicy.v4` (108 B) |
| `GlassShared` | Static Lib (`.lib` / `.h`) | `GlassMessages`, `InjectProcessMap.h`, `TrayXamlPolicyMap.h`, `Shared::GlassStop`, 32bpp GDI |
| `GlassShellExt` | COM + `GlassShellSparse` | Explorer context menu; MSIX Sparse Package / `regsvr32` |
| `GlassSettings` | .NET 9 / WinUI 3 | `HKCU` settings, `.glassbackup v2` import, `NoBackdrop=1`, Win10 SWCA backdrop |
| `LogViewer` | C# / Named Pipe UI | Real-time process logs over a named pipe |
| `GlassSetup` | WiX MSI + Bootstrapper | Five MSI packages in one installer, signature verification |
| Native Tests | C++ Console | `IATRegistry`, alpha-channel masks, shared-memory layout |

Source: [docs.html · section 01](https://glass-platform.ru/docs.html) · next → [02 · Initialization and branching](02-init)
