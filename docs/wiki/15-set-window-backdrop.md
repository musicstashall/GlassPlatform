# 15 · `SetWindowBackdrop`: текущий алгоритм применения backdrop

Реализация находится в `GlassShared/src/SwcaBackdrop.cpp`; root-политику координирует
`GlassCore/src/Subsystems/RootEvents.cpp`, а owner-thread сообщения обрабатывают
`WndCompat/Root/RootSubclass.cpp` и `ExplorerRootSubclass.cpp`.

Справочник ключей: [`docs/registry.md`](../registry.md). Иерархия настроек и значение
`EffectType`: [раздел 09](09-registry).

## Выбор root-пути

Для root окон `Root\NoBackdrop` — пользовательская настройка; `RootBackdropMode` —
runtime-политика, а не отдельный ключ реестра. `RootPolicyQuery` сначала читает runtime
snapshot, при его отсутствии использует fallback по состоянию DWM/OpenGlass; `NoBackdrop=1`
принудительно выключает root backdrop. Значения режима: `0` — Off, `1` — DWM, `2` — SWCA.

`Root\Active` / `Root\Inactive` выбираются по визуальному состоянию в режиме раздельных
параметров. `SeparateActiveInactive=1` включает его явно; если значение отсутствует, режим
определяется по state-specific подразделам. Явный `SeparateActiveInactive=0` оставляет чтение
только из `Root\`. В раздельном режиме значение выбранного подраздела имеет приоритет над
`Root\`; отсутствующее читается из `Root\`. Default root `EffectType` — ET 4 на Windows 10
и ET 6 на Windows 11; popup defaults и UI-диапазоны приведены в [разделе 09](09-registry).

```mermaid
flowchart TD
  A["Attach · смена active state · live reload"] --> P{"RootBackdropMode"}
  P -->|"0 · Off"| O["Снять применённый Glass backdrop и обновить paint policy"]
  P -->|"1 · DWM / OpenGlass"| D["DWM root path + border policy"]
  P -->|"2 · SWCA"| S["QueryRootBackdropEffectContext<br/>Active/Inactive → Root"]
  S --> E{"EffectType и build ОС"}
  E -->|"ET 0"| DIS["ACCENT_DISABLED · backdrop выключен"]
  E -->|"ET 1..5"| W["SWCA ACCENT_POLICY"]
  E -->|"ET 6/8 · build 22621+<br/>ET 7 · build 22621+"| SYS["DWMWA_SYSTEMBACKDROP_TYPE"]
  E -->|"ET 7 · build 22001..22620"| M["Legacy Mica attribute 1029"]
  E -->|"ET 6/8 до 22621 · ET 7 до 22000"| F["Legacy Acrylic fallback"]
  E -->|"ET 7 · build 22000"| N["Ни legacy, ни system backdrop attribute не записывается"]
  W --> V["Border, titlebar и NC refresh по применимым условиям"]
  SYS --> V
  M --> V
  F --> V
  N --> V
```

### DWM/OpenGlass и владение рамкой Explorer

На Windows 10 для Explorer shell root `ShouldPreserveWin10ExplorerChromeForOpenGlass`
возвращает true при `RootBackdropMode=1` либо активном OpenGlass backdrop pipeline. Тогда SWCA
setters (`SetWindowBackdrop` и связанные пути обрезки) завершаются, а handoff
`RelinquishGlassRootToOpenGlass` очищает Glass animation/cache/tracking, не сбрасывая чужое
SWCA-состояние. Это **не** означает, что DWM apply path пропускает reset: в Win10 DWM-ветке
`OnRootDwmBackdropApplyImpl` продолжает выполнять DWM blur/frame calls, а успешно включённый
Glass blur помечает свойством `GlassPlatform.Win10DwmBlurApplied`.

`OnRootDetach` отключает только DWM blur с этим Glass-маркером и снимает маркер после успешного
вызова. Этот cleanup не сбрасывает margins и NC-атрибуты OpenGlass; локальные Glass timer/cache/
tracking очищаются отдельно.

## Маппинг `EffectType` в `SetWindowBackdrop`

| ET | Рецепт | Условие / fallback |
|---:|---|---|
| 0 | `ACCENT_DISABLED` | backdrop выключен |
| 1 | `ACCENT_ENABLE_TRANSPARENTGRADIENT` | SWCA |
| 2 | `ACCENT_ENABLE_GRADIENT` | SWCA |
| 3 | `ACCENT_ENABLE_BLURBEHIND` | SWCA |
| 4 | `ACCENT_ENABLE_ACRYLICBLURBEHIND` | Classic Acrylic |
| 5 | Acrylic с `MODERN_ACRYLIC_RECIPE` | Modern Acrylic на Win11; на Win10 recipe bit очищается и применяется legacy Acrylic |
| 6 | `DWMSBT_TRANSIENTWINDOW` | build 22621+; на более ранних builds — Acrylic fallback |
| 7 | Mica | Win10 — Acrylic fallback; legacy Mica attribute на build 22001–22620; `DWMSBT_MAINWINDOW` на build 22621+ |
| 8 | `DWMSBT_TABBEDWINDOW` | build 22621+; на более ранних builds — Acrylic fallback |

Для ET 7 legacy attribute записывается только на build `>22000 && <22621`; `DWMWA_SYSTEMBACKDROP_TYPE`
применяется с build 22621. Build 22000 не попадает ни в одну ветку записи Mica-атрибута; код также
не переводит этот конкретный случай в Acrylic fallback — не считать его подтверждённым Mica-путём.

На Windows 11 build 22621+ системный backdrop ET 6–8 для popup вне `flyoutBackdrop` блокируется,
если root policy не SWCA (в том числе при DWM/OpenGlass или выключенном root backdrop), чтобы не
появилась прозрачная область. Вместо системного атрибута popup получает SWCA Acrylic fallback;
для ET 7/8 без тинта recipe bit может быть снят. Подходящие root HWND с SWCA Acrylic ET 4/5
получают отдельный NC-titlebar path; он не применяется ко всем окнам.

## Windows 10 SWCA

### Blur rectangle для рамочных окон

Для top-level root HWND вне flyout-пути, у которого есть `WS_THICKFRAME` или `WS_DLGFRAME`,
нет `WS_EX_NOREDIRECTIONBITMAP` и который не является Shell tray или tooltip, `SetWindowBackdrop`
при включённом AccentState добавляет ровно `ACCENT_ENABLE_BLUR_RECT` (`0x200`) и применяет
прямоугольник через недокументированный `DwmpUpdateAccentBlurRect`. Child HWND и окна без
подходящего frame style не проходят eligibility-проверку. Для скрытых, свёрнутых или maximized
окон геометрический helper возвращает reset-rect.

`ComputeWin10AccentBlurRect` измеряет физический `GetWindowRect` и `DWMWA_EXTENDED_FRAME_BOUNDS`,
кэширует inset рамки и строит `rcBlur = {leftInset, 0, width-rightInset, height-bottomInset}`:
верхний inset всегда ноль. Во время live size/move используется кэш, если он уже есть; после
`WM_EXITSIZEMOVE` прямоугольник синхронизируется повторно. При отключении blur-rect reset
(`{-1, 0, 0, 0}`) отправляется до SWCA-вызова без `0x200`. Прямоугольник не обновляется для
Win10 Explorer root, когда `ShouldPreserveWin10ExplorerChromeForOpenGlass` возвращает true
(`RootBackdropMode=1` или активен OpenGlass backdrop pipeline).

Подробности платформенного ограничения и геометрии:
[`GlassShared/docs/win10-swca-backdrop.md`](../../GlassShared/docs/win10-swca-backdrop.md).

### Acrylic kick

Краткий kick выполняется при первой инициализации Win10 Acrylic, при смене tint уже
применённого Acrylic либо при смене AccentState (например, переходе ET 3 ↔ 4). Обычный шаг
высоты внутрь — `h - 1 → h`; если animation уже оставила окно на `h - 1`, достаточно шага `+1`.
Повторные kick для уже инициализированного материала обычно обходятся без `DwmFlush`; первичная
инициализация может его использовать. Kick пропускается для скрытых, свёрнутых и
maximized окон, выполняется на owner thread и не используется для Shell tray. Внутренние
`WM_WINDOWPOSCHANGED` и `WM_SIZE` подавляются; в Win10 Acrylic tint animation высота чередуется
`h ↔ h-1` по нижней кромке, а активный blur-rect пересчитывается с кэшированными inset.

## Windows 11

Для root HWND, eligible по `IsWin11AcrylicTitlebarEligible`, SWCA Acrylic ET 4/5 включает NC-titlebar:
root должен использовать SWCA, иметь подходящий top-level frame style и не быть layered/tool-window,
tray/tooltip, `WS_EX_NOREDIRECTIONBITMAP` или backdrop-exempt окном. Код задаёт `DWMWA_CAPTION_COLOR`
в `DWMWA_COLOR_NONE`, включает blur/extend и после применения ставит отложенное сообщение
`WM_GLASS_SWCA_TITLEBAR_REASSERT` (`0x227`). Оно повторно задаёт caption/extend и перерисовывает NC;
обработчик не вызывает `TriggerWindowNCRendering`, чтобы не запускать цикл через `WM_NCACTIVATE`.
При выходе из ET 4/5 или detach titlebar policy восстанавливается.

Для ET 5, если альфа tint в `Root\Active` и `Root\Inactive` различается, root переключается с
`MODERN_ACRYLIC_RECIPE` на classic recipe: современный recipe не учитывает альфу `GradientColor`.

DWM system backdrop attributes записываются на соответствующих поддерживаемых builds. Вызов
`TriggerWindowNCRendering` для путей, которым нужен NC refresh, не активирует окно; он использует
`WM_NCACTIVATE` и `SWP_DRAWFRAME`, но пропускается при `skipNcRendering` и для
`WS_EX_NOREDIRECTIONBITMAP`.

## Active ↔ Inactive tint animation

`Root\StateTintAnimation` и `Root\StateTintAnimationDuration` управляют разрешёнными переходами
между тинтами; если `StateTintAnimation` отсутствует, анимация выключена. Она запускается только
для поддерживаемого effect/OS-пути, если настройка включена, окно видимо и не свёрнуто,
начальный и целевой tint различаются, а системная настройка `SPI_GETCLIENTAREAANIMATION`
разрешает client-area animation. Root-путь поддерживает Win11 ET 4/5 (при подходящей titlebar
eligibility) и Win10 ET 2/3/4.

`PrepareSwcaTintAnimation` сохраняет параметры; `WM_GLASS_SWCA_TINT_ANIM` (`0x226`) запускает на
owner-window timer `0x4751`. Каждый кадр интерполирует ABGR с ease-out cubic; обычный шаг — 15 мс,
для Win10 Acrylic — 25 мс. На Win10 ET 4 кадры также чередуют высоту `h ↔ h-1` и обновляют активный
blur-rect. Отмена, переход в size/move и detach очищают animation state и восстанавливают высоту,
если окно осталось на шаге `h-1`.
