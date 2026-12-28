# Glass platform architecture

**Related code:** `GlassCompat/`, `GlassCore/`, `WndCompat/`, `ExplorerCompat/`,
`LogViewer/`, `GlassShared/`, `GlassSettings/`

## Architecture

```
Rundll32.exe "GlassCompat.dll",Main /start   — host process of its architecture (two hosts can run in parallel on x64 Windows)
│
├── global SetWinEventHook(WINEVENT_INCONTEXT)
│     └── OS loads same-architecture GlassCompat.dll into GUI processes
│
├── StopEvent ("GlassPlatform.StopEvent.x64" / ".x86")
├── InstanceMutex ("GlassPlatform.Instance.Mutex.x64" / ".x86")
├── HostShutdown ("GlassPlatform.HostShutdown.x64" / ".x86")
├── GlassHostPid ("Local\GlassHostPid.x64" / ".x86")
└── GlassLogServer ──► LogViewer.exe (named pipe \\.\pipe\GlassPlatform.Log) — shared

GlassCompat.dll in GUI processes (injected mode)
│
├── GlassGuiThreadProc — GUI thread: loads peer modules from its own DLL directory, waits for StopEvent, unloads them
│     ├── GlassCore.dll    — hook engine: IATRegistry, HookDispatcher, IAT hooks
│     ├── WndCompat.dll    — window policy: SubclassProc, WndHandler, controls
│     ├── ExplorerCompat.dll — lazy-loaded on Windows 11: FileExplorerShellRoot (CabinetWClass/ExploreWClass)
│     └── TaskbarCompat.dll — lazy-loaded on Windows 11: Tray attach (Shell_*TrayWnd) in this PID
│         (missing DLL → soft skip through LoadOptionalModule)
│
└── GlassCompat_WinEventProc — global WinEvent callback (called by OS on the window thread)
      └── WndCompat_HandleWinEvent → Root_Attach / Tray_Attach / ComboLBox_Attach / ...
            Tray → TaskbarHost_Attach → GlassCompat_EnsureTaskbarCompatLoaded
            FileExplorerShellRoot → ExplorerRoot::Attach → GlassCompat_EnsureExplorerCompatLoaded


LogViewer.exe              — log UI: GlassLogServer + named pipe;
                             START/STOP — native-architecture task/host only (x64 exe → x64, x86 → x86);
                             on close, if a same-architecture host is alive, show Yes/No/Cancel dialog

GlassShared (static lib)   — shared code: GlassPlatformTask, GlassModulePath, RegHelper, …
```

### Module dependencies (linking)

The **only** permitted static linking between solution projects for peer/host modules
is **GlassShared** (`ProjectReference` + `LinkLibraryDependencies` for the static
library).

**Prohibited:**

- Peer DLLs referencing each other through `ProjectReference` with
  `LinkLibraryDependencies=true`.
- `AdditionalDependencies` / `#pragma comment(lib)` for `GlassCore.lib`,
  `WndCompat.lib`, `ExplorerCompat.lib`, `UICompat.lib`, `TaskbarCompat.lib`,
  `GlassCompat.lib`, or similar libraries.

Inter-module calls must be runtime-only: `LoadLibrary` / an already-loaded module
plus `GetProcAddress`, or loading through GlassCompat (`LoadOptionalModule` /
`Ensure*Loaded`).

**Permitted:** a `ProjectReference` without linking (`ReferenceOutputAssembly=false`,
without `LinkLibraryDependencies`) solely for build order (for example,
GlassShellExt → GlassShellHost). Both outputs go into the
`Build\<arch>\<cfg>\GlassShellSparse\` subdirectory (the sparse package's
ExternalLocation; paths must come through `GlassShellMenuConstants.h`).

Shared types/constants/helpers belong only in GlassShared. Do not include private
headers from a neighboring DLL through `AdditionalIncludeDirectories` (legacy
header coupling from WndCompat / GlassSettings.Native to `GlassCore\include` is
technical debt, not a pattern to follow).

### Dual architecture (x64 Windows)

Two hosts can run in parallel on x64 Windows (separate mutex / StopEvent / HostPid /
HostShutdown objects).

Scheduled tasks:

- `GlassPlatform.Win32 Autorun Task (x64)`
- `GlassPlatform.Win32 Autorun Task (x86)`

GlassSettings x64 shows a dual-architecture UI (two x86/x64 task pairs and two Home
rows). GlassSettings x86 shows one row without architecture labels.

The desktop menu (GlassShellExt x64 on x64 Windows) has separate “Start/Stop
platform x86|x64” items. Start/stop is only through Task Scheduler
(`GlassPlatformTask::StartPlatform` / StopEvent). An item is disabled if its task
does not exist or is Disabled and not running; starting does not enable a disabled
task (only the installer explicitly enables it). ShellExt x86 has one unlabeled
item.

LogViewer starts only its own architecture. Reload IPC and the log pipe are still
**shared** (known limitation).

Installation into separate x86/x64 directories and the `InstallPath` registry
values are documented in
[GlassShared/docs/platform-installer.md](GlassShared/docs/platform-installer.md).

### Module layout on disk

Lookup uses `GlassShared::GlassModulePath` /
`GlassSettings.Core.Platform.GlassModulePath`. Each architecture has a flat root,
with **no** `Sys32`/`Sys64` subdirectories.

| Process | Target architecture | Install root |
|---|---|---|
| GS x86 | x86 | GS root |
| GS x64 | x64 | GS root |
| GS x64 | x86 | `HKCU\Software\Wow6432Node\GlassPlatform\InstallPath`; missing key or `GlassCompat.dll` means no x86 modules |
| GlassCompat / injection / LogViewer | Native | Directory containing its own module |

Install root means the directory containing the EXE/DLL.

### Key named kernel objects

| Object | Type | Purpose |
|---|---|---|
| `GlassPlatform.Instance.Mutex.x64` / `.x86` | Mutex | Single host instance of its architecture |
| `GlassPlatform.StopEvent.x64` / `.x86` | Event | Shutdown signal |
| `GlassPlatform.HostShutdown.x64` / `.x86` | Event | Host completed shutdown |
| `Local\GlassHostPid.x64` / `.x86` | FileMapping | Host PID |
| `Local\GlassPlatform.InjectMap.x64` | FileMapping | Live map of injected processes (x64 DLL / host) |
| `Local\GlassPlatform.InjectMap.x86` | FileMapping | Live map of injected processes (x86 DLL / host) |
| `Local\GlassPatchIndex.A` / `.B` | FileMapping | Host-built patch index (glasspatch/2): versioned, pointer-free, double-buffered; each process copies only its own records once in `DoInitialize` (no folder watcher) |
| `Local\GlassCore.ProbeOnly.<pid>` | FileMapping | Probe-only marker: `GlassCore` DllMain skips `Engine` so `GlassCore_ProbeOnlyInit` installs only `ApiProbe` |

The monitor determines a row's architecture from the **map name** (which DLL opened
or created it), not through `IsWow64Process`. GlassSettings reads and merges both
maps. When reading, legacy `Local\GlassPlatform.InjectMap` is a fallback treated as
x64. Each slot contains `moduleBits`, `diagFlags`
(Hooks/PaintDispatcher/ModuleHandler/Explorer/Taskbar), and WndCompat subclass
statistics (`subclassWindowTotal` / `subclassKindMask`). Owners write on
Startup/Shutdown and Attach/Detach; the UI does not poll processes to build this
data.

### Key GlassCore subsystems

- **IATRegistry** — IAT-slot registry with a single-occupant stack
  (first-owner-wins). Resolves conflicts between multiple dispatchers on one slot
  without chains or trampolines.
  - Exactly **one** detour occupies a slot: the first active registrant (nested
    sessions do not flip the slot, matching BWM `hookRef`); `outOriginal` always
    refers to the real original. Coordinate scenarios across `*Hooks.cpp` files
    **only** with narrow hook bodies that pass through to the real `orig`, **not**
    by exporting helper APIs from one module to another (that defeats the purpose
    of separating files and IATRegistry).
- **`HookDispatcher<N,M>`** — templated IAT-hook dispatcher for one module. Routes
  all IAT writes through IATRegistry; does not write to memory directly.
- **OverallHookMap** — 3D dispatcher: module → hook index → slot. Single point of
  access for all per-module IAT hooks.
- **PaintDispatcher** — global Detours interception of
  BeginPaint/EndPaint/GetDC/ReleaseDC/CreateCompatibleDC/DeleteDC. It has four
  independent provider lists: `g_paintProviders` (pre-BeginPaint / EndPaint),
  `g_postPaintProviders` (after successful BeginPaint — HDC and PAINTSTRUCT; used
  for UiRibbon on NetUI / NetUiToolWindow), `g_getDCProviders`
  (GetDC/ReleaseDC), and `g_compatDCProviders`
  (CreateCompatibleDC/DeleteDC). Button/Static register **only** through
  `RegisterPaintProvider`; uxtheme's `DeleteDC` from `EndBufferedPaint` does not
  reach them. The `g_dcStack` (`thread_local`) stores (HWND, HDC) pairs to support
  nested sessions.
- **Animation** — popup-window animations (DComp + WAM). `~PopupIn()` uses
  `SendMessageTimeoutW` to synchronously remove SubclassProc before destroying the
  object.

### Key WndCompat subsystems

- **WndHandler** — initial scan of existing windows through `WH_GETMESSAGE` +
  `WM_GLASS_ATTACH_ROOT`; Attach/Detach in response to GlassCompat events.
- **WindowClassifier** — `ControlKind::WinForms_*` and `ControlKind::Atl_*` /
  `Wtl_*` distinguish alternative class names from native classes (separate
  `case`s in `WinEventHandler`, with the same `*_Attach` handlers). Unstable
  `ATL:`+hex suffixes and other unregistered ATL/WTL noise are classified as
  `Ignored` (no container 5.5 / `Root_Attach`). The MMC chart scenario is detected
  through parent `ChartGraphClass` and `wvc` in `RootWindowHooks`, not arbitrary
  `ATL:+hex` names. The search for `ChartGraphClass` among ancestors is cached on
  the HWND (`GlassPlatform.ChartMemoParent` / `ChartMemoResult`); changing the
  immediate parent invalidates the cache.
- **RootSubclassProc** — root-window subclass: DWM blur, WM_ERASEBKGND, WM_CTLCOLOR*.
- **ComboLBoxSubclassProc** — ComboLBox subclass: WM_PAINT, WM_MOUSEMOVE,
  WM_VSCROLL, WM_MOUSEWHEEL, WM_KEYDOWN.
- **ComboBoxSubclassProc** — ComboBox subclass: WM_LBUTTONDOWN → AnimateWindow hook.
- **Controls** — `*_Attach` handlers from `WinEventHandler`: `*Subclass`
  (DateTimePicker, MonthCal, Rebar, Static, TCoolBar, TrackBar) install
  `SetWindowSubclass`; `*Host` (Button, Edit, ListView, ToolBar, DirectUI, etc.)
  only call `GlassMarkWindow` and track HWNDs.
- **UiDispatcher** — thread-local dispatcher that guarantees execution on the GUI
  thread.

**WndCompat source naming is explicit (`*Host.cpp` vs `*Subclass.cpp`):**

- **`*Host.cpp`** — window has **no** `SetWindowSubclass`: only `GlassMarkWindow`,
  HWND tracking, and GlassCore calls in response to events (for example,
  `ScrollBarHost.cpp`, `IeServerHost.cpp`).
- **`*Subclass.cpp`** — a subclass is installed and `SubclassProc` /
  `DefSubclassProc` contain its logic.

Existing repository files may still use other names. **New** modules and gradual
renaming must follow this division strictly.

### Cross-thread subclass removal

`RemoveWindowSubclass` **must** be called from the window-owning thread. Special
messages are defined for this purpose:

| Message | Value | Handler |
|---|---|---|
| `WM_GLASS_DETACH_ROOT` | `WM_APP + 0x202` | `RootSubclassProc` |
| `WM_GLASS_DETACH_COMBOLVOX` | `WM_APP + 0x203` | `ComboLBoxSubclassProc` |
| `WM_GLASS_DETACH_COMBOBOX` | `WM_APP + 0x204` | `ComboBoxSubclassProc` |

During shutdown, `*_DetachAll()` checks the thread and calls
`SendMessageTimeoutW(SMTO_ABORTIFHUNG, 1000ms)` for windows owned by other threads.

> **Message registry:** `GlassShared\include\GlassMessages.h` is the only file
> where platform `WM_APP` messages are declared. Never declare these constants
> locally in other files.

### GlassCompat — two operating modes

**Host mode** (in Rundll32.exe):

- `EntryRundll.cpp::Main()` creates `InstanceMutex`, `StopEvent`, and `GlassHostPid`.
- Installs global `SetWinEventHook(WINEVENT_INCONTEXT)`.
- Starts `GlassLogServer`.
- Waits for `/stop` or closure through `AttachConsole`.

**Injected mode** (in GUI processes):

- `DllMain` → `GlassCompat_WinEventProc` is registered as the OS WinEvent callback.
- `DoInitialize()` → `GlassGuiThreadProc` runs on a separate thread.
- Blocked processes (from `ProcessBlockList`) get an “unload watcher” thread that
  waits for StopEvent → `FreeLibraryAndExitThread`.
- Unblocked processes: `GlassGuiThread` loads GlassCore + WndCompat, waits for
  StopEvent, then unloads them.
