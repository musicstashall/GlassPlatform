# 07 · UICompat: AppContainer, PLM, and `TrayXamlPolicy`

Windows system hosts (`StartMenuExperienceHost`, `SearchHost`, `ShellExperienceHost`, `ShellHost`) run in the strict `AppContainer` sandbox and can be suspended by the Process Lifecycle Manager (**PLM Suspend / Thaw**). `UICompat` uses SEH guards, thread-ID (`tid`) filtering, and a hard `ModuleThread::JoinAll(8000)` limit.

```mermaid
flowchart LR
  subgraph OUT["HOST · outside sandbox"]
    GATE["GlassCompat Gate<br/>IsCoreWindow == true"]
    CORE["GlassCore + GDI hooks<br/>(Win32 / Explorer only)"]
    POLICY["TrayXamlPolicy.v4<br/>108 B · Named Section (SHM)<br/>writer: TaskbarCompat (explorer)"]
  end
  subgraph IN["APPCONTAINER SANDBOX · no GlassCore or GDI"]
    UI["UICompat.dll<br/>SEH __try/__except · tid filter"]
    IXDE["tid-scoped IXDE<br/>WinUI / XAML Tree"]
    WND["WndCompat.dll<br/>safe HWND / DWM"]
    PLM["PLM Suspend / Thaw<br/>JoinAll(8000)"]
    H1["ShellExperienceHost<br/>Action Center · Flyouts"]
    H2["ShellHost"]
    H3["StartMenuExperienceHost"]
    H4["SearchHost / SearchApp"]
  end
  GATE -->|"Skip GlassCore · Load UI + Wnd"| UI
  GATE --> CORE
  POLICY -->|"read-only"| UI
  UI --> IXDE
  UI --> WND
  UI --> PLM
  H1 --> UI
  H2 --> UI
  H3 --> UI
  H4 --> UI
  classDef sandbox fill:#3fb9501a,stroke:#3fb950;
  class UI,IXDE,WND,PLM sandbox;
```

**All or nothing.** `TrayXamlPolicy.v4` is written outside the sandbox (by `explorer.exe`) and read-only inside it. C++/COM failures are caught by SEH: an unhandled exception in an `AppContainer` host would crash a system process.

**Why the policy exists.** `TrayXamlPolicy.v4` (108 B, a section with DACL `WD+AC`) lets XAML surfaces inside `AppContainer` match the bounds and corner radius painted by `TaskbarCompat` outside it. These surfaces cannot read `HKCU` directly, so color, opacity, and radius are passed through shared memory.

**PLM.** When the flyout center is minimized, its host may be suspended. `UICompat` waits through `Suspend` and reapplies brushes on `Thaw` without resetting system taskbar values.

Source: [docs.html · section 07](https://glass-platform.ru/docs.html) · ← [06](06-win11-xaml) · → [08](08-ipc)
