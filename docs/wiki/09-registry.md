# 09 · Иерархия реестра, резолвер политик и спектр `EffectType 0–8`

Настройки хранятся в ветке текущего пользователя
`HKCU\Software\StanislavKa\GlassPlatform`. `HKLM` используется только как запасная
ветка для `InstallPath` и бинарных параметров свечения текста; из `AppContainer`
чтение идёт через `RealUserReg` / `TrayXamlPolicy.v4`.

Для разных типов окон работают разные резолверы: `PartRegistryQuery`
(`Menu` / `DropDown` / `ToolTip`), `RootPolicyQuery` + `RootSwcaRegistryQuery`
(`Root\Active` / `Root\Inactive`) и `TrayXamlPaint` (`Tray\Xaml\*`).

```mermaid
flowchart TB
  Q["PartRegistryQuery<br/>ReadEffectiveEffectType()<br/>Menu · DropDown · ToolTip<br/>fallThroughDepth = 1"] --> P{"Подраздел элемента<br/>HKCU · GlassPlatform · Part"}
  P -->|"ключ есть"| LOCAL["Локальные значения<br/>EffectType · Gradient · Border"]
  P -->|"ключа нет"| ROOT{"корень HKCU · GlassPlatform"}
  ROOT -->|"ключ есть"| FALL["Значение из корня"]
  ROOT -->|"ключа нет"| DEF["kDefaultFlyoutEffect = 5<br/>ModernAcrylic<br/>Corner: ROUNDSMALL (Win11)<br/>Win10: DONOTROUND"]

  classDef def fill:#d299221a,stroke:#d29922;
  class DEF def;
```

## `EffectType 0..8`

| ET | Название | ОС | API | Анимация тинта (`StateTintAnimation`) |
|---|---|---|---|---|
| 0 | Отключить | Win10 / Win11 | — | — |
| 1 | Прозрачный | Win10 / Win11 | SWCA `ACCENT_POLICY` (Win10: `+ 0x200` blur-rect) | — |
| 2 | Сплошная | Win10 / Win11 | SWCA (Win10: `+ 0x200` blur-rect) | Win10 (`15 мс` + `DwmpUpdateAccentBlurRect`) |
| 3 | Размытие | Win10 / Win11 | SWCA (Win10: `+ 0x200` blur-rect) | Win10 (`15 мс` + `DwmpUpdateAccentBlurRect`) |
| 4 | Классический акрил | Win10 / Win11 | SWCA (`ACCENT_ENABLE_ACRYLICBLURBEHIND`; Win10: `+ 0x200`, без `0x2`) | Win11 (`15 мс`), Win10 (`25 мс`, шаг `h ↔ h - 1`) |
| 5 | Современный акрил | Win11 | SWCA + `MODERN_ACRYLIC_RECIPE` (`AccentFlags \|= 1<<1`) | Win11 (`15 мс`) |
| 6 | Акрил (DWM) | Win11 22621+ | `DWMWA_SYSTEMBACKDROP_TYPE` | Системная DWM |
| 7 | Mica | Win11 22621+ | `DWMWA_SYSTEMBACKDROP_TYPE`, без `GradientColor` | Системная DWM |
| 8 | Mica Alt | Win11 22621+ | `DWMWA_SYSTEMBACKDROP_TYPE`, без `GradientColor` | Системная DWM |

`GradientColor` — ABGR (в реестре хранится как `AARRGGBB`, конвертируется при применении).
На Windows 10 поддерживаются только `ET 0..4` (`ET 5..8` недоступны). Если `root = OpenGlass (DWM)`,
а для popup выбран `ET 6..8`, `SwcaBackdrop.cpp` автоматически переключается на SWCA Modern Acrylic,
чтобы не получить прозрачную «дырку». Для XAML-панели задач своя шкала
`Tray\Xaml\EffectType`: 0 Отключить, 1 Прозрачный, 2 Сплошная, 3 Размытие, 4 Акрил,
5 Системный.

## Применение эффектов к окнам рабочего стола (`Root`)

> Подробный разбор `SetWindowBackdrop` с отдельными диаграммами конвейера, геометрии
> обрезки «ушей» в Windows 10, `1px`-шага Acrylic, прозрачного заголовка Windows 11 и
> последовательности кадров анимации `Active ↔ Inactive` вынесен на отдельную страницу:
> **[15 · `SetWindowBackdrop`: эффекты, обрезка «ушей» (Win10) и анимация переходов](15-set-window-backdrop)**.

Эффектами верхнеуровневых окон управляют `GlassCore/src/Subsystems/RootEvents.cpp`,
`GlassShared/src/SwcaBackdrop.cpp` и сабклассы `WndCompat/Root/RootSubclass.cpp` /
`ExplorerRootSubclass.cpp`. Для каждого окна состояние (`Active` / `Inactive`) и
материал определяются независимо — в `Root\Active\*` и `Root\Inactive\*` можно задать
разные `EffectType`, цвета и рамки.

```mermaid
flowchart TD
  TRIG["Root_Attach / WM_NCACTIVATE /<br/>Live-reload / WM_GLASS_REAPPLY_ROOT_BACKDROP"] --> MODE{"RootPolicyQuery<br/>NoBackdrop · RootBackdropMode"}

  MODE -->|"0 · Off / NoBackdrop=1"| OFF["Сброс backdrop<br/>SWCA DISABLED + снятие blur/frame"]
  MODE -->|"1 · DWM (OpenGlass)"| DWM["DwmEnableBlurBehindWindow(TRUE)<br/>Win10: маркер Win10DwmBlurApplied"]
  MODE -->|"2 · SWCA"| QUERY["RootSwcaRegistryQuery<br/>Active / Inactive → откат в Root<br/>EffectType · GradientColor · Border"]

  QUERY --> OS{"Версия ОС<br/>build >= 22000?"}

  OS -->|"Win11 · ET 6..8"| W11DWM["DWMWA_SYSTEMBACKDROP_TYPE<br/>Acrylic / Mica / Mica Alt<br/>системная анимация DWM"]
  OS -->|"Win11 · ET 1..5"| W11SWCA["SWCA ACCENT_POLICY<br/>ET 4..5: прозрачный заголовок<br/>CAPTION_COLOR=NONE + extend<br/>WM_GLASS_SWCA_TITLEBAR_REASSERT (0x227)"]

  OS -->|"Win10 · ET 1..4"| W10PRE["Подготовка рамки Win10<br/>1-й attach (!Explorer): Extend(0)+Blur(FALSE)+RDW_FRAME<br/>повторно: без сброса (кроме выхода из DWM)"]
  W10PRE --> W10SWCA["SWCA + ACCENT_ENABLE_BLUR_RECT (0x200)<br/>DwmpUpdateAccentBlurRect · rcBlur.top=0<br/>Live-resize: кэш Win10FrameInsets"]
  W10SWCA -->|"ET 4 · Acrylic"| W10KICK["1px шаг высоты внутрь h-1 ↔ h<br/>SWP_NOSENDCHANGING · SWP_NOREDRAW · SWP_DEFERERASE<br/>RootSubclassProc подавляет WM_WINDOWPOSCHANGED/WM_SIZE"]

  W11SWCA --> ANIM{"StateTintAnimation=1<br/>+ SPI_GETCLIENTAREAANIMATION<br/>+ видимое окно · tint сменился?"}
  W10SWCA --> ANIM
  W10KICK --> ANIM

  ANIM -->|"Нет / скрыто / ET 0..1"| DIRECT["Синхронное применение<br/>целевого тинта"]
  ANIM -->|"Да · Win11 ET 4..5 / Win10 ET 2..4"| TIMER["PrepareSwcaTintAnimation →<br/>WM_GLASS_SWCA_TINT_ANIM (0x226) →<br/>SetTimer(0x4751): 15 мс (Win10 ET4: 25 мс)<br/>ease-out cubic · 50..1000 мс (дефолт 200)"]

  TIMER -->|"Win10 ET 2..3"| T10B["ApplyRawSwcaAccent +<br/>SyncWin10AccentBlurRect(force)"]
  TIMER -->|"Win10 ET 4"| T10A["ApplyRawSwcaAccent +<br/>StepWin10AcrylicAnimHeight (h-1 ↔ h) +<br/>финал: возврат h без DwmFlush"]
  TIMER -->|"Win11 ET 4..5"| T11["ApplyRawSwcaAccent<br/>интерполяция GradientColor"]

  classDef mode fill:#1f6feb1a,stroke:#1f6feb;
  class W11DWM,W11SWCA,W10SWCA,W10KICK mode;
  classDef anim fill:#d299221a,stroke:#d29922;
  class ANIM,TIMER anim;
```

### Ключевые особенности реализации по ОС

- **Windows 10 (`build < 22000`):**
  - Все активные SWCA-эффекты (`ET 1..4`) используют чистый флаг `ACCENT_ENABLE_BLUR_RECT` (`0x200`) и обрезку невидимой DWM-рамки через `dwmapi.dll` ordinal 159 (`DwmpUpdateAccentBlurRect`, `rcBlur.top = 0`). Во время перетаскивания/ресайза (`WM_ENTERSIZEMOVE` → `WM_EXITSIZEMOVE`) отступы берутся из кэша `GlassPlatform.Win10FrameInsets` без отставания `DWMWA_EXTENDED_FRAME_BOUNDS`.
  - Для `ET 4` (Acrylic) на стоковом `udwm.dll` Win10 инициализация blur-шейдера и обновление тинта требуют события смены размера окна: выполняется `1px`-шаг высоты внутрь (`h - 1 ↔ h`) с подавлением `WM_WINDOWPOSCHANGED`/`WM_SIZE` в `RootSubclassProc` (системные кнопки справа-сверху не сдвигаются, белой 1px-полосы и перевёрстки нет). При завершении, отмене, `WM_ENTERSIZEMOVE` и detach исходная высота `h` гарантированно восстанавливается.
  - На первом `ATTACH` обычных Win32-окон (`!explorerShellRoot`) перед SWCA выполняются `DwmExtendFrameIntoClientArea({0,0,0,0})`, `DwmEnableBlurBehindWindow(FALSE)` и `RDW_FRAME` (для перестройки NC-заголовка); на повторных переприменениях они пропускаются, кроме выхода из DWM-режима (маркер `GlassPlatform.Win10DwmBlurApplied`).
  - Собственные окна **`GlassSettings`** на Win10 (`MainWindow` ET3/ET4 и `TextVisualTuningWindow` ET4) используют тот же движок через `StartHostSwcaTintAnimation` и экспорты `WindowBackdropNative.cpp`, подчиняясь `Root\StateTintAnimation` и `Root\StateTintAnimationDuration`; для режима «Размытие» (`ET 3`) дополнительно накладывается системный шум WinUI 3 (`NoiseAsset_256x256_PNG.png`, `Win10BlurNoiseOverlay`).
- **Windows 11 (`build >= 22000`):**
  - `ET 6..8` работают через `DWMWA_SYSTEMBACKDROP_TYPE` со штатной системной анимацией DWM.
  - `ET 4..5` применяют прозрачный SWCA-заголовок (`DWMWA_CAPTION_COLOR = DWMWA_COLOR_NONE` + extend frame, window property `GlassPlatform.Win11AcrylicTitlebarMode`) с отложенным переутверждением `WM_GLASS_SWCA_TITLEBAR_REASSERT` (`0x227`) после `WM_NCACTIVATE` и плавной интерполяцией тинта по таймеру `0x4751`.

Подробные проектные заметки в репозитории:
[`win10-swca-backdrop.md`](https://github.com/musicstashall/GlassPlatform/blob/master/GlassShared/docs/win10-swca-backdrop.md),
[`win11-swca-acrylic-titlebar.md`](https://github.com/musicstashall/GlassPlatform/blob/master/GlassShared/docs/win11-swca-acrylic-titlebar.md),
[`GlassSettings-window-backdrop.md`](https://github.com/musicstashall/GlassPlatform/blob/master/GlassSettings/docs/GlassSettings-window-backdrop.md).

## Дерево ключей

```
HKCU\Software\StanislavKa\GlassPlatform
├── EffectType                  (REG_DWORD: 0..8)
├── DarkMode_GradientColor      (AARRGGBB; не при 6..8)
├── DarkMode_BorderColor        (AARRGGBB; NoBorderColor=1)
├── DarkMode_GlobalTextGlow     (REG_BINARY: 16 B)
├── GlassInkAlphaCapsule        (REG_BINARY: GVT1, 100 B)
├── Menu\ · DropDown\ · ToolTip\ (подразделы Popup + Animation\)
├── Root\
│   ├── NoBackdrop              (1 = откл. backdrop)
│   ├── SeparateActiveInactive  (0/1 · раздельные Active\ и Inactive\)
│   ├── Active\ · Inactive\     (EffectType · Gradient · Border · DrawThemeAlpha)
│   ├── StateTintAnimation      (0/1 · анимация active↔inactive; дефолт 0)
│   ├── StateTintAnimationDuration (100/200/300/400 мс; 50..1000, дефолт 200)
│   ├── CornerType              (0..3, Win11) · Control\{Ribbon..Static}
│   └── …
├── Tray\
│   ├── BorderDrawMode          (0=DWM/SWCA, 1=XAML)
│   └── Xaml\ (SeparateZones, CornerTypeSchema=3, Popup/Preview/Menu/Tooltip)
└── AttachList\ · BlockList\ · DisabledList\ · GlassSettings\
```

**LIVE.** Запись в реестр сама картинку не обновляет. Live-правка и «Сохранить» в
`GlassSettings` рассылают `WM_THEMECHANGED` (`0x031A`) для текстуры/материала/атласа и
`WM_DWMCOLORIZATIONCOLORCHANGED` (`0x0320`, `NotifyDwmColorizationChanged`) для цвета,
прозрачности и blur.

## Полный справочник параметров: сайт и GitHub

В этой вики — только архитектурная часть: каскад резолверов, шкала `EffectType` и дерево
ключей. Полный перечень параметров с описаниями, умолчаниями и таблицами перекрытий
`Popup` / `Root` / `Menu` / `ToolTip` / `Tray` живёт в двух местах:

| Где | Что даёт | Ссылка |
|---|---|---|
| **Сайт** | поиск по всем параметрам, сводные таблицы перекрытий, переключатели разделов, быстрый переход к нужному ключу | [glass-platform.ru/registry.html](https://glass-platform.ru/registry.html) |
| **GitHub** | тот же справочник в markdown: 16 разделов, `diff` и история правок, ссылка из кода и issue, правка через PR | [`docs/registry.md`](https://github.com/musicstashall/GlassPlatform/blob/master/docs/registry.md) |

Страница `registry.html` указывает `docs/registry.md` как источник, поэтому при
расхождении ориентируйтесь на файл в репозитории.

Источник: [docs.html · раздел 09](https://glass-platform.ru/docs.html) · ← [08](08-ipc) · → [10](10-unload)
