# 03 · 37 hook implementation files, `IATRegistry`, and the four-channel `PaintDispatcher`

`GlassCore/src/Hooks` contains **37 tracked `*Hooks.cpp` files**: 32 in the directory root and 5 in `delphi` / `forms` subdirectories. This is the number of source files, not the number of installed detours.

`IATRegistry` builds a detour chain for each IAT slot using trampolines. New links are added at the head; `Unregister` can remove the head, a middle link, or the tail. The registry has no fixed four-layer limit.

```mermaid
flowchart TB
  subgraph SRC["37 × *Hooks.cpp · GlassCore/src/Hooks"]
    K1["BeginPaintHooks"]
    K2["DrawThemeHooks"]
    K3["GdiTextHooks"]
    K4["MenuPaintHooks"]
    K5["SysColorHooks"]
  end
  SRC --> IAT["IATRegistry<br/>chain per IAT slot<br/>trampolines to previous link"]
  IAT --> HD["HookDispatcher"]
  HD --> MAP["OverallHookMap + g_dcStack<br/>TLS Paint Context Stack"]
  MAP --> C1["CH 1 · CLIENT<br/>Begin/EndPaint · window background"]
  MAP --> C2["CH 2 · UXTHEME<br/>Theme Parts"]
  MAP --> C3["CH 3 · NC FRAME<br/>NC / SysColor · frames"]
  MAP --> C4["CH 4 · TEXT / GVT1<br/>Glow + Ink Capsule · 32bpp"]
  C1 --> FLY["FlyoutBorderPaintOrder<br/>01 BeginPaint → Zero-Alpha DIB<br/>02 FillRect → Backdrop Mask<br/>03 DrawTheme → Items + Hover<br/>04 DrawBorder · strictly after fill<br/>05 EndPaint → Commit to DWM"]
  classDef ch fill:#1f6feb1a,stroke:#1f6feb;
  class C1,C2,C3,C4 ch;
  classDef crit fill:#d299221a,stroke:#d29922;
  class FLY crit;
```

## `IATRegistry` chain and trampolines

The website includes an interactive simulator; this page describes the model confirmed by the registry implementation.

| Operation | Behavior |
|---|---|
| First registration | The original pointer is saved and the IAT slot points to the detour |
| Next registration | The new detour becomes the head; an allocated trampoline points to the previous IAT-slot value |
| Call previous handler | `outOriginal` points to the original function on first registration or to a trampoline for the previous slot value on later registrations; each detour decides whether to call it |
| `Unregister` | Removes the head, a middle, or the tail link; the IAT slot or predecessor trampoline is redirected past the removed link |
| Last removal | The original function is restored in the IAT slot and the chain record is deleted |

Registering the same detour twice for one slot is rejected. On unload, `IATRegistry::Shutdown()` releases trampoline pages.

**Critical ordering.** `DrawBorder` in `FlyoutBorderPaintOrder` (step 04) must run **after** the background fill; otherwise DWM composition can overwrite the menu border.

Source: [docs.html · section 03](https://glass-platform.ru/docs.html) · ← [02](02-init) · → [04](04-gdi-32bpp)
