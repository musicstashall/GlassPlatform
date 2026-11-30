# Windows 11 + SWCA: акриловый NC-заголовок окна

**Связанный код:** `GlassShared/include/Helpers/SwcaBackdrop.h`, `GlassShared/src/SwcaBackdrop.cpp`, `GlassCore/src/Subsystems/RootEvents.cpp`

## Проблема

На Windows 11 SWCA-акрил (`ET 4` классический, `ET 5` современный) рисуется только в клиентской
области: DWM продолжает заливать NC-заголовок непрозрачным системным/акцентным цветом. В
Проводнике заголовок получается стеклянным за счёт принудительного `DwmExtendFrameIntoClientArea`
из `ExplorerFrameHooks`, но в остальных окнах акрил в заголовок не попадает.

## Заголовок (S1, диагностический режим)

`SetWindowBackdrop` для `build >= 22000`, `ET 4/5`, root-режима **SWCA** и подходящего окна
применяет NC-часть после `SWCA` и до `TriggerWindowNCRendering`:

| `Win11AcrylicTitlebarMode` | Поведение |
|---|---|
| `0` | как раньше: NC-заголовок не трогаем |
| `1` | `DWMWA_CAPTION_COLOR = DWMWA_COLOR_NONE` |
| `2` | `1` + `DwmEnableBlurBehindWindow(TRUE)` |
| `3` (default диагностической сборки) | `2` + `DwmExtendFrameIntoEntireClientArea(hwnd, TRUE)` (паритет с Проводником) |

Ключ (HKCU, fallback HKLM), значение DWORD `Win11AcrylicTitlebarMode`:
`Software\StanislavKa\GlassPlatform_Internals\Root` для 64-битной платформы и
`Software\StanislavKa\GlassPlatform_Internals(x86)\Root` для 32-битной
(каждая платформа читает свой `g_internalRegPath`; 64-битная не трогает 32-битные ключи).
Если ключ не найден, диагностическая сборка использует `3`.
Режим читается на каждом применении SWCA; для перечитывания достаточно смены
фокуса/эффекта без перезапуска.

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

### Отложенный reassert после активации

`WM_ACTIVATE` / `WM_ACTIVATEAPP` приходят **после** `WM_NCACTIVATE`, и приложение/DWM успевают
вернуть системный caption уже после нашего reapply. Поэтому `SetWindowBackdrop` для ET 4/5
дополнительно постит `WM_GLASS_SWCA_TITLEBAR_REASSERT` (`WM_APP + 0x227`) на окно.
`RootSubclassProc` / `ExplorerRootSubclassProc` на потоке-владельце вызывают
`ReassertWin11AcrylicTitlebar`: повторно `DWMWA_CAPTION_COLOR = NONE`, extend (mode ≥ 3) и
`RedrawWindow(RDW_FRAME | RDW_UPDATENOW)`. Blur-behind не переустанавливаем: его не сбрасывает
активация, а повторный `DwmEnableBlurBehindWindow` после SWCA не нужен. `TriggerWindowNCRendering` здесь не
используется: он шлёт `WM_NCACTIVATE` и может перезапустить apply → петля posted-сообщений.

## Анимация тинта active↔inactive (S3)

Для `ET 4/5` на Win11 при `WM_NCACTIVATE` и explorer-пути `CAPTION_COLOR` (`reason=NCACTIVATE`,
`reason=CAPTION_COLOR_SWCA_ET`) `ApplyRootSwcaBackdrop`:

1. читает текущий `GradientColor` через `GetWindowCompositionAttribute(WCA_ACCENT_POLICY)`;
   если GWCA не отдаёт accent policy (напр. `class="#32770"`, в логах `got=0`), берёт последний
   применённый тинт из window property `GlassPlatform.Win11AcrylicLastTint` (пишется в
   `SetWindowBackdrop`/`ApplyRawWin11Accent` вместе с маркером `…TintCached`);
2. применяет все не-тинтовые части (border/extend/blur/caption) с **текущим** тинтом, чтобы не
   было скачка;
3. `PrepareWin11AcrylicTintAnimation` сохраняет from/to/state/flags/duration в window properties
   (`GlassPlatform.Win11AcrylicTint*`) и постит `WM_GLASS_SWCA_TINT_ANIM` на окно;
4. `RootSubclassProcShared` / `ExplorerRootSubclassProc` (поток-владелец) ставят `SetTimer`
   `kWin11AcrylicTintTimerId` с шагом 15 мс; каждый `WM_TIMER` интерполирует ABGR
   (ease-out cubic, по умолчанию 200 мс) и вызывает `SetWindowCompositionAttribute` напрямую;
5. последний тик ставит точный целевой тинт и очищает свойства; кэш `SwcaApplySignature`
   уже хранит целевой `gradientArgb`, поэтому повторный reapply с теми же параметрами — skip.

Отмена: смена эффекта/`NoBackdrop`/detach → `SetWindowBackdrop` вызывает
`CancelWin11AcrylicTintAnimation` (снимает свойства и таймер); `SPI_GETCLIENTAREAANIMATION=0`
отключает анимацию. Окно скрыто/свёрнуто — последний тик сразу ставит целевой тинт.

## Ограничения

- `ET 6–8` (DWM SystemBackdrop: Mica/Acrylic/Tabbed) не затрагиваются: у них заголовок уже
  рисует DWM.
- `ET 3` «Размытие (SWCA)» остаётся доступным только на Win10; на Win11 пункт виден, но
  заблокирован в GlassSettings (движок сохраняет прежнее поведение для значения 3 в реестре).
- Если приложение перезаписывает caption/extend **позже** отложенного reassert (свой таймер,
  отложенный вызов), потребуется точечный хук `dwmapi!DwmSetWindowAttribute` /
  `DwmExtendFrameIntoClientArea` для всех root-окон, кроме Проводника (следующий этап, при
  подтверждении проблемы на тесте).
