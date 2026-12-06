# 15 · `SetWindowBackdrop`: текущий алгоритм применения backdrop

Реализация находится в `GlassShared/src/SwcaBackdrop.cpp`; root-политику координирует `GlassCore/src/Subsystems/RootEvents.cpp`, а owner-thread сообщения обрабатывает `WndCompat/Root/RootSubclass.cpp`.

Справочник ключей: [`docs/registry.md`](../registry.md). Иерархия настроек и значение `EffectType`: [раздел 09](09-registry).

## Выбор root-пути

Для root окон `Root\NoBackdrop` — пользовательская настройка; `RootBackdropMode` — runtime-политика, не отдельный ключ реестра. `RootPolicyQuery` разрешает режим по `NoBackdrop` и snapshot активного DWM/OpenGlass pipeline: `0` — backdrop выключен, `1` — DWM, `2` — SWCA. `Root\Active` или `Root\Inactive` выбирается по текущему визуальному состоянию окна; отсутствующие значения наследуются из `Root\`. Default root `EffectType` — ET 4 на Windows 10 и ET 6 на Windows 11; popup defaults и UI-диапазоны приведены в [разделе 09](09-registry).

```mermaid
flowchart TD
  A["Attach · смена active state · live reload"] --> P{"RootBackdropMode"}
  P -->|"0 · Off"| O["Снять применённый Glass backdrop и обновить paint policy"]
  P -->|"1 · DWM / OpenGlass"| D["DWM root backdrop + border policy"]
  P -->|"2 · SWCA"| S["QueryRootBackdropEffectContext<br/>Active/Inactive → Root"]
  S --> E{"EffectType и доступность на build ОС"}
  E -->|"ET 1–5"| W["SWCA ACCENT_POLICY"]
  E -->|"ET 6–8, поддерживается ОС"| DW["DWM system backdrop attribute"]
  E -->|"Win10 / неподдерживаемый system effect"| F["Legacy Acrylic fallback"]
  W --> V["Border, titlebar и NC refresh по применимым условиям"]
  DW --> V
  F --> V
```

### DWM/OpenGlass и владение рамкой Explorer

В DWM-режиме Glass применяет root backdrop и границу через root-event provider. Для Win10 Explorer при активном OpenGlass `ShouldPreserveWin10ExplorerChromeForOpenGlass` не блокирует настроенный DWM root backdrop: Glass пропускает сброс blur/frame, который затронул бы OpenGlass, и включает нужный Glass DWM blur. SWCA setters для OpenGlass-owned root также не переписывают чужое состояние.

Успешное включение Glass DWM blur на Win10 помечается свойством `GlassPlatform.Win10DwmBlurApplied`. При live OFF или Stop `OnRootDetach` отключает только blur с этим маркером и снимает его после успешного вызова. Margins и NC-атрибуты OpenGlass этим cleanup-путём не сбрасываются; локальные Glass timer/cache/tracking очищаются отдельно.

## Маппинг `EffectType` в `SetWindowBackdrop`

| ET | Рецепт | Условие / fallback |
|---:|---|---|
| 0 | `ACCENT_DISABLED` | backdrop выключен |
| 1 | `ACCENT_ENABLE_TRANSPARENTGRADIENT` | SWCA |
| 2 | `ACCENT_ENABLE_GRADIENT` | SWCA |
| 3 | `ACCENT_ENABLE_BLURBEHIND` | SWCA |
| 4 | `ACCENT_ENABLE_ACRYLICBLURBEHIND` | Classic Acrylic |
| 5 | Acrylic с `MODERN_ACRYLIC_RECIPE` | Modern Acrylic на Win11; на Win10 очищается неподдерживаемый recipe bit и применяется legacy Acrylic |
| 6 | `DWMSBT_TRANSIENTWINDOW` | build 22621+; на более ранних builds — Acrylic fallback |
| 7 | Mica | на Win10 — legacy Acrylic fallback; на Win11 legacy Mica attribute на build 22001–22620, `DWMSBT_MAINWINDOW` на build 22621+ |
| 8 | `DWMSBT_TABBEDWINDOW` | build 22621+; на более ранних builds — Acrylic fallback |

Для ET 7 legacy attribute выставляется только на build `>22000 && <22621`; `DWMWA_SYSTEMBACKDROP_TYPE` применяется с build 22621. Текущая ветка build 22000 находится вне обеих записей Mica-атрибута — не считать её подтверждённым системным Mica-путём.

Если root уже использует DWM/OpenGlass backdrop, системный DWM backdrop ET 6–8 для popup блокируется отдельной root policy: popup получает SWCA Acrylic fallback, чтобы не возникла прозрачная область. Для подходящего Windows 11 acrylic root `ET 4/5` формируется NC-titlebar поверх SWCA; остальные окна используют обычный путь.

## Windows 10 SWCA

### Blur rectangle для рамочных окон

Для top-level framed окна вне flyout-пути, когда accent не отключён, `SetWindowBackdrop` включает ровно `ACCENT_ENABLE_BLUR_RECT` (`0x200`) и применяет прямоугольник через недокументированный `DwmpUpdateAccentBlurRect`. `ComputeWin10AccentBlurRect` использует видимые границы DWM и сохранённые inset рамки; во время live size/move используется кэш, чтобы не зависеть от запаздывающего `DWMWA_EXTENDED_FRAME_BOUNDS`.

При отключении blur-rect reset (`{-1, 0, 0, 0}`) выполняется до SWCA-вызова без `0x200`. Прямоугольник не обновляется для Win10 Explorer root, когда chrome принадлежит OpenGlass. Подробности платформенного ограничения и геометрии: [`GlassShared/docs/win10-swca-backdrop.md`](../../GlassShared/docs/win10-swca-backdrop.md).

### Acrylic kick

При первичном применении Acrylic либо нужной смене tint/AccentState Win10 выполняется краткий frame-height kick `h ↔ h-1`, чтобы DWM пересобрал Acrylic. Внутренние `WM_WINDOWPOSCHANGED` и `WM_SIZE` подавляются; исходная высота восстанавливается при завершении или отмене. Во время tint animation тот же путь работает с blur-rect и кэшированными inset.

## Windows 11

Для eligible-окон с SWCA Acrylic `ET 4/5` добавляется NC-titlebar: frame/caption policy делает caption прозрачным, а после `WM_NCACTIVATE` ставится отложенный `WM_GLASS_SWCA_TITLEBAR_REASSERT`, потому что приложение или DWM могут повторно нарисовать системный caption. При смене материала или detach titlebar policy восстанавливается.

Для системных эффектов `ET 6–8` перед SWCA применяются соответствующие DWM backdrop attributes на поддерживаемых build. Для промежуточной Mica-ветки используется legacy attribute; фактический fallback определяется build и политикой root/popup.

## Active ↔ Inactive tint animation

`Root\StateTintAnimation` и `Root\StateTintAnimationDuration` управляют допустимыми переходами между тинтами. Анимация учитывает видимость/состояние окна и `SPI_GETCLIENTAREAANIMATION`; конечный цвет берётся из целевого состояния. `PrepareSwcaTintAnimation` сохраняет параметры, `StartSwcaTintAnimation` запускает owner-window timer `0x4751`, а каждый кадр интерполирует ABGR с ease-out cubic. На Win10 она поддерживает SWCA ET 2 (Solid), ET 3 (Blur) и ET 4 (Acrylic).

Шаг таймера — 15 мс; для Win10 Acrylic — 25 мс. В Win10 на каждом Acrylic-кадре сохраняется blur-rect, высота окна шагает на 1 px и подавляются size-сообщения. Неподходящий эффект, отмена, size/move и detach завершают или отменяют animation state и восстанавливают исходную высоту.
