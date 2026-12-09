# Delphi VCL Support in GlassPlatform

This document describes the current implementation of Delphi/VCL application support in `WndCompat` and `GlassCore`.

## Support scope

Support targets VCL (Delphi) classes handled through window classification in `WndCompat` and IAT/paint hooks in `GlassCore`. The implementation works with the existing GlassPlatform modes (`Full` / `PopupOnly`) and backdrop/attach policies.

### Classes handled by specialized paths

- **VCL containers/panels:** `TPanel`, `TFrame`, `TPage`, `TTabSheet`, `TGroupBox`, `TRadioGroup`, `TCard`, `TSampleFrame`, `TEmbeddedForm`, and others from `GlassShared/GlassDelphiPanel.h`; panels use the bridge `WndCompat/Root/DelphiPanelPaint.h` → `GlassCore_BeginDelphiPanelPaint/EndDelphiPanelPaint` → `GlassCore::DelphiPanel`.
- **VCL hints/tooltips:** `THintWindow` is classified as a tooltip/popup; attached through `WndCompat::Tooltip_AttachHintWindow`; painted through `WndCompat/Popup/Tooltip/DelphiHintPaint.h` → `GlassCore::DelphiHint`.
- **Delphi CoolBar:** `TCoolBar` / `CoolBar` use a separate path, `WndCompat/Controls/TCoolBarSubclass.*` + `GlassCore::CoolBarControl` (`Hooks/delphi/TCoolBarDraw.*`), not the generic ReBar path.
- **Standard VCL wrapper controls:** `TButton`, `TBitBtn`, `TCheckBox`, `TRadioButton`, `TGroupButton`, `TEdit`, `TMemo`, `TLabeledEdit`, `TButtonedEdit`, `TComboBox`, `TListBox`, `TCheckListBox`, `TColorListBox`, `TFileListBox`, `TDirectoryListBox`, `TPageControl`, `TTabControl`, `THeaderControl`, `TMonthCalendar`, `TTrackBar`, `TScrollBar`, `TUpDown`, `TStatusBar`, `TProgressBar`, `TToolBar`, and others are routed to the corresponding existing WndCompat/GlassCore control paths.
- **Delphi containers:** `TGroupBox`, `TRadioGroup`, `TCard`, `TTabSheet`, and classes from `GlassDelphiPanel.h` and `GlassDelphiButtonGroups.h` are classified as `ControlKind::DelphiContainer`.
- **Specialized GlassCore Delphi hooks:** `TBackgroundHooks`, `TInputHooks/TInputIcons`, `TListBoxDraw`, `TBitBtnHooks`, `TToggleSwitchHooks`, `THexDumpDraw`, `TResVersionEditorDraw`, `BomeMemoDraw`, `TButtonGroupsDraw`, `TPanelDraw`, `THintWindowDraw`, `RestoratorImages`, `RestoratorCheckerboard`.

## Integration points

### WndCompat

- **Classification:** `WndCompat/Tracker/WindowClassifier.cpp` identifies VCL/Delphi classes (`THintWindow`, `TPageControl`, `DelphiContainer`, CoolBar, panels, etc.).
- **Attach/dispatch:** `WndCompat/Tracker/WinEventHandler.cpp` attaches/detaches hints, CoolBar, containers, and standard controls according to their roles/types.
- **Root subclass:** `WndCompat/Root/RootSubclass.cpp` handles Delphi-specific WM paths:
  - `DelphiShowErase.h` — one-time surface clear for a top-level VCL window on show/restore, preventing stale content from appearing before child controls receive `WM_PAINT`.
  - `DelphiPanelPaint.h` — bridge for `WM_PAINT` / `WM_ERASEBKGND` / `WM_PRINTCLIENT` for exact Delphi panel/page classes.
  - Owner-draw Delphi BitBtn/ListBox/Combo field through GlassCore exports.
- **Hint painting:** `WndCompat/Popup/Tooltip/DelphiHintPaint.h` intercepts `WM_PAINT` / `WM_ERASEBKGND` / `WM_NCPAINT` for `THintWindow` and calls the GlassCore hint bridge.

### GlassCore

- **Lifecycle:** Delphi hooks are started/stopped from `GlassCore/src/Core/Engine.cpp` and related control startup/shutdown paths (for example, `DelphiListBox` from `ListBoxHooks`).
- **Exports/WndCompat bridge:** `GlassCore/src/Core/Exports.cpp` and `GlassCore/GlassCore.def` export narrow bridge functions for BitBtn drawing, ListBox drawing, Panel painting, and Hint painting.
- **IAT/paint hooks:** `GlassCore/src/Hooks/RootGdiHooks.cpp` contains Delphi-specific routes (panel/grid/group/Bome memo/theme text, etc.). Session IAT hooks are installed through IATRegistry/HookDispatcher with refcounting.
- **Specialized modules:** `GlassCore/src/Hooks/delphi/*` implements behavior for specific VCL classes/families (background, text, owner-draw, images/checkerboard, hints, toggle, input icons, etc.).

## Limitations

- Support is not universal for all third-party VCL components/descendants; nonstandard paint paths may need dedicated routes.
- Calls through GetProcAddress/dynamic imports/BPL, nonstandard memory-DC/WM_PRINTCLIENT paths, and owner-draw outside covered scenarios may bypass current IAT routes.
- Behavior depends on injection mode, backdrop policy, root-window class, and the actual drawing path used by each control.
- The diagnostic VCL draw probe from earlier iterations is not part of the current implementation.

## Related documents

- [hooks-and-paint.md](hooks-and-paint.md) — IAT/HookDispatcher/PaintDispatcher.
- [RootAdvancedIconBackground.md](RootAdvancedIconBackground.md) — advanced icon/image backgrounds and Restorator-specific paths.
- [GlassShared/docs/gdi-alpha.md](../../GlassShared/docs/gdi-alpha.md) — GDI/alpha helpers.
