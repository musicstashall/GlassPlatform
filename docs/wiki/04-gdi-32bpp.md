# 04 · 32bpp pipeline, text glow, and the GVT1 capsule

Legacy GDI clears the fourth color byte (α) to `0x00`, causing DWM to treat text and brushes on glass as fully transparent. `GlassCore` wraps text and graphics calls in 32bpp premultiplied DIB buffers with the **`GlassInkAlphaCapsule` (`GVT1`)**.

```mermaid
flowchart LR
  T["GDI Text Call<br/>ExtTextOut · DrawText"] --> Q{"32bpp?<br/>Glass DC"}
  Q -->|"No"| P["Native GDI Bypass<br/>zero-overhead pass-through"]
  Q -->|"Yes"| DIB["GVT1 Alpha Capsule<br/>32bpp DIB · Ink Alpha · 100 B"]
  DIB --> CLR["ClearType isolation"]
  CLR --> GLOW["GlobalTextGlow<br/>halo underlay · 16 B"]
  GLOW --> BLEND["GdiAlphaBlend<br/>AC_SRC_ALPHA"]
  BLEND --> DWM["DWM Composition<br/>premultiplied ARGB"]
  classDef key fill:#d299221a,stroke:#d29922;
  class DIB,GLOW key;
```

**Premultiplied alpha (`AC_SRC_ALPHA`).** A regular `BitBlt` clears the alpha byte. Brushes, icons, and background gradients are converted to `(R·α, G·α, B·α, α)` through `Shared::GdiAlphaBlend`.

**`GlobalTextGlow`.** A soft halo is rendered beneath title and navigation text without ClearType color fringing; its brightness is derived from the background. Setting: `DarkMode_GlobalTextGlow`, a 16-byte `REG_BINARY`.

**`GlassInkAlphaCapsule` (`GVT1`).** A 100-byte `REG_BINARY` containing the color, alpha bounds, and ink-blending mode applied to text on glass.

Source: [docs.html · section 04](https://glass-platform.ru/docs.html) · ← [03](03-hooks-pipeline) · → [05](05-window-classifier)
