# Windows 11 + SWCA: акриловый NC-заголовок окна

**Связанный код:** `GlassShared/include/Helpers/SwcaBackdrop.h`, `GlassShared/src/SwcaBackdrop.cpp`, `GlassCore/src/Subsystems/RootEvents.cpp`

## Проблема

На Windows 11 SWCA-акрил (`ET 4` классический, `ET 5` современный) рисуется только в клиентской
области: DWM продолжает заливать NC-заголовок непрозрачным системным/акцентным цветом. В
Проводнике заголовок получается стеклянным за счёт принудительного `DwmExtendFrameIntoClientArea`
из `ExplorerFrameHooks`, но в остальных окнах акрил в заголовок не попадает.

## Заголовок

`SetWindowBackdrop` для `build >= 22000`, `ET 4/5`, root-режима **SWCA** и подходящего окна
применяет NC-часть после `SWCA` и до `TriggerWindowNCRendering`:

- `DWMWA_CAPTION_COLOR = DWMWA_COLOR_NONE`;
- `DwmEnableBlurBehindWindow(TRUE)` (через `windowTransparent`);
- `DwmExtendFrameIntoEntireClientArea(hwnd, TRUE)` — паритет с Проводником.

Это не пользовательская настройка: отдельного параметра реестра нет, поведение одинаковое
для всех подходящих окон. `Root\EffectType` / `Root\Active` / `Root\Inactive` по-прежнему
задают сам эффект и его тинт; заголовок лишь делает NC-часть прозрачной для ET4/5.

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

`GlassPlatform.Win11AcrylicTitlebarMode` (window property) — маркер, что к окну уже применён
акриловый NC-заголовок; нужен, чтобы не повторять `SWP_FRAMECHANGED` на каждом `WM_NCACTIVATE`,
но переутверждать caption NONE и extend.

### Отложенный reassert после активации

`WM_ACTIVATE` / `WM_ACTIVATEAPP` приходят **после** `WM_NCACTIVATE`, и приложение/DWM успевают
вернуть системный caption уже после нашего reapply. Поэтому `SetWindowBackdrop` для ET 4/5
дополнительно постит `WM_GLASS_SWCA_TITLEBAR_REASSERT` (`WM_APP + 0x227`) на окно.
`RootSubclassProc` / `ExplorerRootSubclassProc` на потоке-владельце вызывают
`ReassertWin11AcrylicTitlebar`: повторно `DWMWA_CAPTION_COLOR = NONE`, extend (mode ≥ 3) и
`RedrawWindow(RDW_FRAME | RDW_UPDATENOW)`. Blur-behind не переустанавливаем: его не сбрасывает
активация, а повторный `DwmEnableBlurBehindWindow` после SWCA не нужен. `TriggerWindowNCRendering` здесь не
используется: он шлёт `WM_NCACTIVATE` и может перезапустить apply → петля posted-сообщений.

## ET5 «современный акрил» и альфа тинта

На Win11 ET5 применяется как `ACCENT_ENABLE_ACRYLICBLURBEHIND` + `AccentFlags |= 0x2`
(`MODERN_ACRYLIC_RECIPE`). Практика показывает: этот рецепт **игнорирует альфу**
`GradientColor` — активное и неактивное окно с разной альфой выглядят одинаково, и
интерполяция альфы не видна.

Поэтому для **root-окна** при ET5:
- если в `Root\Active` и `Root\Inactive` альфы тинта различаются, root применяется
  с `AccentFlags = 0` (классический рецепт, альфа учитывается) — иначе per-state
  прозрачность и её анимация невозможны;
- если альфы одинаковые, остаётся `MODERN_ACRYLIC_RECIPE`.

Это касается только root-окна; popup/menu/ET5 не меняются. В логе:
`Win11 ET5: per-state alpha differs; root uses classic acrylic recipe …`.

## Анимация тинта active↔inactive (S3)

Работает для `ET 4/5` на Windows 11 и для `ET 2` (сплошной), `ET 3` («размытие») и `ET 4` (акрил) на Windows 10. Включается и
настраивается в `Root` (не per-state — переход один и тот же для активного и неактивного окна):

| Параметр | Значение |
|---|---|
| `Root\StateTintAnimation` | `1` — анимация включена; нет ключа или `0` — без анимации (по умолчанию) |
| `Root\StateTintAnimationDuration` | Длительность в мс; пресеты GlassSettings — 100 / 200 / 300 / 400, движок принимает 50…1000; по умолчанию 200 |

При `WM_NCACTIVATE` и explorer-пути `CAPTION_COLOR` (`reason=NCACTIVATE`,
`reason=CAPTION_COLOR_SWCA_ET`) `ApplyRootSwcaBackdrop`:

1. читает текущий `GradientColor` через `GetWindowCompositionAttribute(WCA_ACCENT_POLICY)`
   (состояния 3 и 4); если GWCA не отдаёт accent policy (напр. `class="#32770"` и Win10 18363,
   в логах `got=0`), берёт последний применённый тинт из window property
   `GlassPlatform.SwcaTintLast` (пишется в `SetWindowBackdrop`/`ApplyRawSwcaAccent` вместе с
   маркером `…SwcaTintCached`);
2. применяет все не-тинтовые части (border/extend/blur/caption) с **текущим** тинтом, чтобы не
   было скачка;
3. `PrepareSwcaTintAnimation` сохраняет from/to/state/flags/duration в window properties
   (`GlassPlatform.SwcaTint*`) и постит `WM_GLASS_SWCA_TINT_ANIM` на окно;
4. `RootSubclassProcShared` / `ExplorerRootSubclassProc` (поток-владелец) ставят `SetTimer`
   `kSwcaTintTimerId` с шагом 15 мс; каждый `WM_TIMER` интерполирует ABGR (ease-out cubic)
   и вызывает `SetWindowCompositionAttribute` напрямую;
5. последний тик ставит точный целевой тинт и очищает свойства; кэш `SwcaApplySignature`
   уже хранит целевой `gradientArgb`, поэтому повторный reapply с теми же параметрами — skip.

Акцентная политика кадров:

- Win11 `ET 4` — `ACCENT_ENABLE_ACRYLICBLURBEHIND`, `AccentFlags = 0`;
- Win11 `ET 5` — `ACCENT_ENABLE_ACRYLICBLURBEHIND`, `AccentFlags = 0x2` (или `0`, если
  состояния различаются по альфе — см. раздел выше);
- Win10 `ET 2` — `ACCENT_ENABLE_GRADIENT`, `AccentFlags = 0x2 | 0x200` (+ рамка);
- Win10 `ET 3` — `ACCENT_ENABLE_BLURBEHIND`, `AccentFlags = 0x2` плюс `0x200` (blur-rect) и
  флаги рамки `dropShadow` из последнего применения; при `alpha == 0` gradient-бит снимается,
  как в обычном `SetWindowBackdrop`; каждый кадр `ET 2/3` вызывает `SyncWin10AccentBlurRect(force=true)`;
- Win10 `ET 4` — `ACCENT_ENABLE_ACRYLICBLURBEHIND`, `AccentFlags = 0x200` (+ рамка) без `0x2`,
  `alpha == 0` поднимается до `0x01` — паритет с Win10-веткой `SetWindowBackdrop`.
  Шаг таймера — 25 мс; каждый промежуточный кадр делает одиночный шаг высоты внутрь
  (`h - 1 ↔ h` с `SWP_NOREDRAW | SWP_NOSENDCHANGING | SWP_DEFERERASE` и подавлением
  `WM_WINDOWPOSCHANGED`/`WM_SIZE` в `RootSubclassProc`), чтобы `udwm.dll!CAccentAcrylicBlurBehind`
  пересобирал тинт без «ушей», без сдвига системных кнопок и без перевёрстки содержимого;
  финальный кадр гарантированно возвращает исходную высоту `h` — см. `win10-swca-backdrop.md` § 4 / § 4.1.

Скрытые и свёрнутые окна не анимируются: `PrepareSwcaTintAnimation` пишет `skip: hidden`
и обычное применение сразу ставит целевой тинт. Это убирает половину «пустых» анимаций
(`final` на первом тике, `visible=0`) и задержку первого кадра видимых окон.

Отмена: смена эффекта/`NoBackdrop`/detach → `SetWindowBackdrop` вызывает
`CancelSwcaTintAnimation` (снимает свойства и таймер); `SPI_GETCLIENTAREAANIMATION=0` и
`Root\StateTintAnimation=0` отключают анимацию (по умолчанию она выключена; включается
значением `1`). Окно скрыто/свёрнуто — последний тик сразу ставит целевой тинт.

## Ограничения

- `ET 6–8` (DWM SystemBackdrop: Mica/Acrylic/Tabbed) не затрагиваются: у них заголовок уже
  рисует DWM.
- `ET 3` «Размытие (SWCA)» остаётся доступным только на Win10; на Win11 пункт виден, но
  заблокирован в GlassSettings (движок сохраняет прежнее поведение для значения 3 в реестре).
  Анимация тинта для `ET 3` реализована только на Win10.
- Если приложение перезаписывает caption/extend **позже** отложенного reassert (свой таймер,
  отложенный вызов), потребуется точечный хук `dwmapi!DwmSetWindowAttribute` /
  `DwmExtendFrameIntoClientArea` для всех root-окон, кроме Проводника (следующий этап, при
  подтверждении проблемы на тесте).
