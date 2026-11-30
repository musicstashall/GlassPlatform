# Windows 11 + SWCA: акриловый NC-заголовок окна

**Связанный код:** `GlassShared/include/Helpers/SwcaBackdrop.h`, `GlassShared/src/SwcaBackdrop.cpp`, `GlassCore/src/Subsystems/RootEvents.cpp`

## Проблема

На Windows 11 SWCA-акрил (`ET 4` классический, `ET 5` современный) рисуется только в клиентской
области: DWM продолжает заливать NC-заголовок непрозрачным системным/акцентным цветом. В
Проводнике заголовок получается стеклянным за счёт принудительного `DwmExtendFrameIntoClientArea`
из `ExplorerFrameHooks`, но в остальных окнах акрил в заголовок не попадает.

## Решение (S1, диагностический билд)

`SetWindowBackdrop` для `build >= 22000`, `ET 4/5`, root-режима **SWCA** и подходящего окна
применяет NC-часть после `SWCA` и до `TriggerWindowNCRendering`:

| `Win11AcrylicTitlebarMode` | Поведение |
|---|---|
| `0` | как раньше: NC-заголовок не трогаем |
| `1` (default) | `DWMWA_CAPTION_COLOR = DWMWA_COLOR_NONE` |
| `2` | `1` + `DwmEnableBlurBehindWindow(TRUE)` |
| `3` | `2` + `DwmExtendFrameIntoEntireClientArea(hwnd, TRUE)` (паритет с Проводником) |

Ключ (HKCU, fallback HKLM): `Software\StanislavKa\GlassPlatform_Internals\Root`,
значение DWORD `Win11AcrylicTitlebarMode`. Режим читается на каждом применении SWCA; для
перечитывания достаточно смены фокуса/эффекта без перезапуска.

### Eligibility

`IsWin11AcrylicTitlebarEligible`: `GA_ROOT == hwnd`, `WS_THICKFRAME` или `WS_DLGFRAME`, без
`WS_EX_NOREDIRECTIONBITMAP` / `WS_EX_LAYERED` / `WS_EX_TOOLWINDOW`, не tray, не tooltip,
не `IsHwndBackdropExempt`, root-режим `UsesSwcaBackdrop()`. Win10-путь (`build < 22000`)
не затрагивается.

### Откат

При смене эффекта, `NoBackdrop` и detach `SetWindowBackdrop` вызывает
`RestoreWin11AcrylicTitlebarFrame`: `DWMWA_CAPTION_COLOR = DWMWA_COLOR_DEFAULT`, снятие extend
(если включали), удаление window property, `SWP_FRAMECHANGED`. Blur-behind снимается штатным
`DwmMakeWindowTransparent(FALSE)` вызывающего кода.

### Состояние окна

`GlassPlatform.Win11AcrylicTitlebarMode` (window property) — применённый режим; нужен, чтобы
не повторять `SWP_FRAMECHANGED` на каждом `WM_NCACTIVATE`, но переутверждать caption NONE.

## Ограничения

- `ET 6–8` (DWM SystemBackdrop: Mica/Acrylic/Tabbed) не затрагиваются: у них заголовок уже
  рисует DWM.
- `ET 3` «Размытие (SWCA)» остаётся доступным только на Win10; на Win11 пункт виден, но
  заблокирован в GlassSettings (движок сохраняет прежнее поведение для значения 3 в реестре).
- Если приложение перезаписывает caption/extend после Glass, потребуется точечный IAT-хук
  `dwmapi!DwmSetWindowAttribute` / `DwmExtendFrameIntoClientArea` (следующий этап, при
  подтверждении проблемы на тесте).
