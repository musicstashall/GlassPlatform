# 09 · Иерархия реестра, резолверы политик и `EffectType`

Основные настройки хранятся в `HKCU\Software\StanislavKa\GlassPlatform`. `HKLM` — запасной источник для `InstallPath` и некоторых бинарных параметров свечения текста. В `AppContainer` чтение пользовательского реестра выполняется через `RealUserReg` / `TrayXamlPolicy.v4`.

Резолвер зависит от типа окна:

- `PartRegistryQuery` — `Menu`, `DropDown`, `ToolTip` и другие popup-разделы;
- `RootPolicyQuery` + `RootSwcaRegistryQuery` — root-параметры, включая `Root\Active` и `Root\Inactive`;
- `TrayXamlPaint` — XAML-области панели задач (`Tray\Xaml\*`).

Для popup-параметров локальное значение имеет приоритет; если его нет, используется значение корня, затем системно-версионный default:

```mermaid
flowchart TB
  Q["PartRegistryQuery · EffectType"] --> P{"Локальное значение в разделе окна?"}
  P -->|"Да"| LOCAL["Использовать локальное значение"]
  P -->|"Нет"| ROOT{"Значение в корне GlassPlatform?"}
  ROOT -->|"Да"| FALL["Использовать значение корня"]
  ROOT -->|"Нет"| DEF{"Windows 11+?"}
  DEF -->|"Да"| D11["Popup default: ET 5 · Modern Acrylic"]
  DEF -->|"Нет"| D10["Popup default: ET 4 · Classic Acrylic"]
```

## `EffectType` 0–8

| ET | Название | Основной путь |
|---:|---|---|
| 0 | Отключить | backdrop выключен |
| 1 | Прозрачный | SWCA `ACCENT_ENABLE_TRANSPARENTGRADIENT` |
| 2 | Сплошная | SWCA `ACCENT_ENABLE_GRADIENT` |
| 3 | Размытие | SWCA `ACCENT_ENABLE_BLURBEHIND` |
| 4 | Классический акрил | SWCA `ACCENT_ENABLE_ACRYLICBLURBEHIND` |
| 5 | Современный акрил | SWCA acrylic с `MODERN_ACRYLIC_RECIPE`; Windows 11+ |
| 6 | Акрил (DWM) | `DWMSBT_TRANSIENTWINDOW` на Windows 11 build 22621+ |
| 7 | Mica | legacy Mica attribute на build 22001–22620; `DWMSBT_MAINWINDOW` на build 22621+ |
| 8 | Mica Alt | `DWMSBT_TABBEDWINDOW` на Windows 11 build 22621+ |

UI предлагает ET 0–8 на Windows 11 и ограничивает диапазон 0–4 на Windows 10. Default root — ET 6 на Windows 11 и ET 4 на Windows 10; popup default — ET 5 и ET 4 соответственно. На Win10 явно записанные ET 5–8 сводятся к legacy Acrylic. На Win11 ET 6/8 переходят на Acrylic до build 22621; для ET 7 legacy Mica attribute записывается на build 22001–22620, а `DWMSBT_MAINWINDOW` — с build 22621. Build 22000 не попадает ни в одну ветку записи Mica-атрибута и не переводится кодом в Acrylic fallback. Для ET 6–8 `GradientColor` не используется, когда выбран системный backdrop.

`GradientColor` хранится в реестре как `AARRGGBB`; перед передачей в SWCA цвет преобразуется в формат `ACCENT_POLICY`. Для root цвета и эффект могут различаться между визуально активным и неактивным окном. `SeparateActiveInactive=1` включает раздельное чтение, `0` — только `Root\`; если значение отсутствует, наличие state-specific параметров включает автоопределение. В раздельном режиме `Root\Active` / `Root\Inactive` имеет приоритет, отсутствующее значение читается из `Root\`.

## Root backdrop и OpenGlass

`Root\NoBackdrop` — сохраняемая настройка: `1` запрещает backdrop, отсутствие значения или `0` разрешает. `RootBackdropMode` не является ключом реестра: это runtime-значение в snapshot/кэше, выбираемое политикой платформы:

| `RootBackdropMode` | Источник | Поведение root |
|---:|---|---|
| 0 | `Root\NoBackdrop=1` | backdrop подавлен; выполняется live-reapply/restore |
| 1 | активный DWM/OpenGlass pipeline | DWM-путь backdrop и оформление рамки |
| 2 | backdrop разрешён, DWM/OpenGlass pipeline не активен | SWCA-путь и root-параметры `Active` / `Inactive` |

Для Win10 Explorer shell root `ShouldPreserveWin10ExplorerChromeForOpenGlass` возвращает true при `RootBackdropMode=1` либо активном OpenGlass backdrop pipeline; тогда SWCA setters и связанные пути обрезки завершаются, а `RelinquishGlassRootToOpenGlass` очищает локальные Glass timer/cache/tracking. Это не означает, что DWM apply path пропускает reset: в Win10 DWM-ветке `OnRootDwmBackdropApplyImpl` продолжает выполнять blur/frame calls и помечает успешно включённый Glass blur свойством `GlassPlatform.Win10DwmBlurApplied`. `OnRootDetach` отключает только DWM blur с этим маркером; margins и NC-атрибуты OpenGlass этим cleanup-путём не сбрасываются.

Root-параметры оформляются по визуальному состоянию окна (`Root\Active`, `Root\Inactive`) только при раздельном режиме: `SeparateActiveInactive=1` включает его, `0` оставляет чтение из `Root\`, а при отсутствии флага режим определяется по наличию state-specific параметров. В раздельном режиме отсутствующие значения наследуются из `Root\`. `CornerType` хранится в `Root\` и относится к Windows 11.

```mermaid
flowchart TD
  T["Root attach · смена состояния · live reload"] --> M{"RootBackdropMode"}
  M -->|"0 · Off"| OFF["Обновить root/control policy и убрать backdrop"]
  M -->|"1 · DWM / OpenGlass"| DWM["Применить DWM root backdrop; сохранить chrome OpenGlass"]
  M -->|"2 · SWCA"| R["RootSwcaRegistryQuery: Active/Inactive → Root"]
  R --> E{"EffectType и build ОС"}
  E -->|"Win10 · ET 1..4; Win11 · ET 1..5"| S["SetWindowBackdrop · SWCA ACCENT_POLICY"]
  E -->|"Win11 · ET 6/8 · build 22621+"| W["DWM system backdrop attribute<br/>TRANSIENT / TABBED"]
  E -->|"Win11 · ET 7 · build 22621+"| W7["DWM system backdrop attribute<br/>MAINWINDOW"]
  E -->|"Win11 · ET 7 · 22001..22620"| MICA["Legacy Mica attribute 1029"]
  E -->|"Win11 · ET 6/8 до 22621"| F["SWCA Acrylic fallback"]
  E -->|"Win11 · ET 7 · build 22000"| N["Ни backdrop attribute не записывается;<br/>Acrylic fallback не выбирается"]
  E -->|"Win10 · явно задан ET 5..8"| F10["Legacy Acrylic fallback"]
  E -->|"Win10 · ET 1..4"| W10["Blur-rect для eligible framed root;<br/>Acrylic kick при необходимости"]
```

`RootBackdropLiveReload` обновляет runtime policy и запускает sweep в injected-процессах. Live OFF не снимает hooks/subclass: они остаются установленными, но backdrop-scoped визуальные хуки и состояние контролов обновляются. Stop — отдельное полное снятие.

### Win10 SWCA

Для поддерживаемых top-level framed windows применяется `ACCENT_ENABLE_BLUR_RECT` (`0x200`) и `DwmpUpdateAccentBlurRect` с прямоугольником видимой клиентской области. При отключении этот clip сбрасывается до вызова SWCA без `0x200`. Acrylic может потребовать краткий frame-height kick `h ↔ h-1`; `WM_WINDOWPOSCHANGED` / `WM_SIZE` от этого внутреннего шага подавляются. Детали реализации: [`win10-swca-backdrop.md`](../../GlassShared/docs/win10-swca-backdrop.md).

### Win11 SWCA и системные материалы

Для eligible root окон SWCA ET 4/5 добавляется acrylic NC-titlebar с отложенным reassert. ET 6/8 используют системный DWM backdrop с build 22621, а ET 7 — legacy Mica attribute на 22001–22620 и `DWMSBT_MAINWINDOW` с 22621; build 22000 остаётся без записи backdrop-атрибута и без Acrylic fallback. Полный алгоритм: [15 · `SetWindowBackdrop`](15-set-window-backdrop).

## Другие разделы

- Popup-эффекты (`Menu`, `DropDown`, `ToolTip`) используют локальные параметры и fallback к корню. Их default: ET 5 на Windows 11, ET 4 на Windows 10. На Windows 11 build 22621+ системный ET 6–8 для popup вне flyout-пути заменяется SWCA Acrylic, если root policy не SWCA; ET 7/8 без tint может использоваться без modern recipe bit.
- Для XAML-панели задач действует отдельная шкала `Tray\Xaml\EffectType`: 0 — выключено, 1 — прозрачный, 2 — сплошной, 3 — blur, 4 — acrylic, 5 — системный.
- `Root\StateTintAnimation` включает плавный переход тинта между активным и неактивным состояниями; длительность задаёт `Root\StateTintAnimationDuration`. Учитываются поддерживаемый для эффекта/ОС путь и системная настройка анимации клиентской области.

Полный перечень параметров, defaults и таблицы перекрытия разделов — [`docs/registry.md`](../registry.md).

Источник: [docs.html · раздел 09](https://glass-platform.ru/docs.html) · ← [08](08-ipc) · → [10](10-unload)
