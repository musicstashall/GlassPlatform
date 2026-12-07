# GlassSettings — запуск окна и backdrop

## Модель по версиям Windows

| ОС | Режим | Реализация |
|---|---|---|
| Windows 11 | System | Mica Base |
| Windows 11 | Mica / MicaAlt | Mica Base / BaseAlt |
| Windows 11 | Acrylic | `DesktopAcrylicController` |
| Windows 11 | Blur | Нормализуется в Acrylic |
| Windows 10 | System | Без `SystemBackdrop` и без SWCA; непрозрачный фон темы |
| Windows 10 | Acrylic | SWCA `ACCENT_ENABLE_ACRYLICBLURBEHIND` (ET4) |
| Windows 10 | Blur | SWCA `ACCENT_ENABLE_BLURBEHIND` (ET3) |
| Windows 10 | Mica / MicaAlt | Нормализуется в Acrylic |

На Windows 10 каналом `WCA_ACCENT_POLICY` каждого HWND владеет один native SWCA-сервис:
`Win10SwcaBackdropService` для главного окна или `Win10AcrylicWindowBackdropService` для окна
визуальной настройки текста. Контроллеры WinUI там не создаются, потому что их одновременная
работа с ручным SWCA приводит к взаимной перезаписи accent policy. `GlassWindowBackdrop`
подключает composition target и задаёт host-кисть, но не владеет самим материалом.

## Запуск

1. `AppThemeService.ApplyApplicationThemeBeforeInitialize` устанавливает
   `Application.RequestedTheme` до загрузки `App.xaml`.
2. `MainWindow.ApplyStartupChrome` устанавливает тему корней, backdrop и DWM caption до
   `Activate()`.
3. В Windows 10 System `Window.SystemBackdrop` не назначается. `RootGrid` сразу получает
   непрозрачный цвет текущей темы.
4. В Windows 10 Acrylic/Blur composition host подключается до показа. Accent policy сначала
   применяется к скрытому HWND, затем подтверждается после `Activate()` и первого XAML-кадра.
5. Shell строится под заставкой. При раскрытии меняются XAML-слои и режим материала без
   переприсваивания `Window.SystemBackdrop`.

`RootGrid` и `ThemeSceneRoot` разделены только для Windows 10 material-режимов. Внешний root
использует Dark composition semantics, чтобы светлая XAML redirection surface не стала
непрозрачной; внутренний root хранит фактическую пользовательскую тему. В System оба корня
используют тему интерфейса.

## Окно визуальной настройки текста

`TextVisualTuningWindow` всегда использует Acrylic независимо от `WindowBackdrop` главного окна.
На Windows 11 это `DesktopAcrylicBackdrop`; на Windows 10 — отдельный per-window
`Win10AcrylicWindowBackdropService` с тем же ET4-профилем, policy/fallback, startup reassert,
composition commit и синхронизацией client clip, что и у главного окна. Внешний `RootGrid`
использует Dark composition semantics, а вложенный `ThemeSceneRoot` сохраняет выбранную тему UI.
При закрытии окна subclass, session notification и native accent снимаются.

## Фон и fallback

- При активном ET3/ET4 корень получает premultiplied transparent-black.
- При деактивации окна на Windows 10 в светлом режиме Acrylic (ET4) SWCA-тинт плавно переходит
  в непрозрачный `#FFF3F3F3` (как `FallbackColor` на Windows 11), а в тёмном Acrylic — в
  приглушённый полупрозрачный `0xD9202020` (~85% плотности). В режиме Blur (ET3) неактивное окно
  получает приглушённый полупрозрачный тинт (`0xE0202020` в Dark и `0xD9F3F3F3` + `0x33`
  host-кисть в Light, ~88% итоговой плотности), сохраняя лёгкое размытие.
- При System, запрете прозрачности, High Contrast, Battery Saver, RDP или ошибке native apply
  устанавливается сплошной фон текущей темы (`#FFF3F3F3` или `#FF202020`).
- **Windows 11, смена темы окна.** `GlassWindowBackdrop` всегда задаёт `FallbackColor`, а по
  документации Windows App SDK контроллер с любым изменённым appearance-property перестаёт
  применять системные Light/Dark-значения при смене `SystemBackdropConfiguration.Theme`:
  `TintOpacity`/`LuminosityOpacity` вычисляются при создании контроллера и затем не
  пересчитываются — ни `ResetProperties()` по обновлённой конфигурации, ни повторный
  `SetSystemBackdropConfiguration` этого не меняют. Материал расходился с карточками (окно
  отставало ровно на один шаг темы) и «лечился» только перезапуском GlassSettings.

  Поэтому при фактической смене темы `ApplyThemeColors` пересобирает контроллер заново —
  как при старте приложения (`ReleaseController()` → `CreateMicaController` /
  `CreateAcrylicController` с новой конфигурацией и `FallbackColor`). Тема материала читается
  из того же источника, что и тема контролов, — `ActualTheme` корня окна, который передаётся
  через `GlassWindowBackdrop.AttachThemeRoot` из `WindowBackdropService.AttachStartupBackdrop`.
  Пересборка откладывается на проход диспетчера `Low` (`QueueControllerRebuild`), потому что
  снимать и ставить `SystemBackdrop` внутри `ActualThemeChanged` нельзя. Учёт фактической темы
  живого контроллера (`_themeOfLiveController`) не даёт пересобирать его на срабатываниях
  вроде активации окна и отменяет пересборку, если тему успели вернуть назад.
- Светлые `Layer`/`Card`-кисти в `App.xaml` полупрозрачны, чтобы материал оставался видимым.
- Hosted-диалог на Windows 10 использует почти непрозрачный solid chrome с альфой `#F5` в Light
  и `#F0` в Dark; на Windows 11 используется in-app Acrylic.
- Полнооконная busy overlay на Windows 10 использует полупрозрачный solid, чтобы не перекрывать
  SWCA fallback-поверхностью `AcrylicBrush`.

## Анимация переходов состояний на Windows 10

Оба окна на Windows 10 (`MainWindow` через `Win10SwcaBackdropService` в режимах ET3/ET4 и
`TextVisualTuningWindow` через `Win10AcrylicWindowBackdropService` в ET4) используют общий
механизм интерполяции тинта из `GlassShared/src/SwcaBackdrop.cpp` (`StartHostSwcaTintAnimation`):

- **Сценарии:** смена фокуса `active ↔ inactive` и смена темы `Light ↔ Dark` без смены самого
  материала (`ET3 ↔ ET4` и `System` по-прежнему выполняются синхронным `Write + Commit`).
- **Длительность и управление:** связаны с общими параметрами анимации окон рабочего стола
  (`Root\StateTintAnimation` — включение, `Root\StateTintAnimationDuration` — длительность
  100/200/300/400 мс, по умолчанию 200 мс, ease-out cubic) и системной настройкой анимаций
  Windows (`SPI_GETCLIENTAREAANIMATION`). При отключении любой из этих настроек переход
  выполняется мгновенно.
- **ET4 (Acrylic):** тики 25 мс чередуют высоту `h ↔ h - 1` с сохранением `ACCENT_ENABLE_BLUR_RECT`
  (`0x200`); `GlassSettings_HandleWin10BackdropMessageV1` подавляет `WM_WINDOWPOSCHANGED` и
  `WM_SIZE` на время синтетического шага до `DefSubclassProc` (без перевёрстки XAML) и
  обрабатывает таймер `0x4751`. Для развёрнутого окна (`IsZoomed`) при ET4 переход выполняется
  синхронно без таймера.
- **ET3 (Blur) и слой шума:** тики 15 мс обновляют тинт и client clip без 1px-шага высоты
  (работает и на развёрнутом окне). Для усиления эффекта «Размытие» `Win10BlurNoiseOverlay`
  накладывает поверх подложки системную текстуру WinUI 3
  (`Microsoft.UI.Xaml\Assets\NoiseAsset_256x256_PNG.png`) бесшовной плиткой 1:1 по физическим
  пикселям (непрозрачность 7% в Dark / 9% в Light на активном окне и приглушение до 2.5% / 3%
  на неактивном синхронно с переходом тинта). Для Acrylic (ET4) слой шума не создаётся —
  используется собственный системный шум DWM.
- **Реверс и прерывания:** каждый кадр обновляет кэш текущего тинта, поэтому быстрое переключение
  фокуса на полпути разворачивает переход от текущего цвета без скачка. При `WM_ENTERSIZEMOVE`,
  синхронной записи SWCA, переключении в `System`, `Detach`/`Dispose` или `WM_NCDESTROY`
  анимация отменяется, а высота окна при необходимости восстанавливается до `h`.

## Обновление во время работы

`AppPreferencesCoordinator` объединяет локальную запись и последующий RegNotify в один проход
UI dispatcher. Тема, chrome и backdrop обновляются атомарно, без пересоздания окна.

`DesktopEnvironmentWatcher` отслеживает:

- тему и accent;
- `EnableTransparency`;
- High Contrast и состояние питания через повторное чтение policy;
- смену presenter, DPI, visibility и восстановление сессии.

При возврате из Acrylic/Blur в System native accent снимается, host-кисть переводится в режим
System, а корню возвращается непрозрачный фон.

## Изменение размеров

ET3/ET4 используют `ACCENT_ENABLE_BLUR_RECT` (`0x200`; для Blur итоговый набор включает `0x202`).
DWM хранит client clip отдельно от размеров HWND, поэтому оба Win10 SWCA-сервиса:

1. отмечает начало `WM_ENTERSIZEMOVE`;
2. после `DefSubclassProc(WM_WINDOWPOSCHANGED)` синхронизирует accent clip с текущей client area;
3. на `WM_EXITSIZEMOVE` принудительно подтверждает финальную геометрию.

Во время live-resize tint и `WCA_ACCENT_POLICY` повторно не записываются, а 1px composition commit
не запускается. Это не оставляет непокрытых полос при увеличении окна.

## Основные файлы

- `Services/GlassWindowBackdrop.cs` — composition host Windows 10 и системные контроллеры Windows 11.
- `Services/Win10SwcaBackdropService.cs` — режим главного окна, policy, lifecycle и resize Windows 10.
- `Services/Win10BlurNoiseOverlay.cs` — слой системного шума WinUI 3 (`NoiseAsset_256x256_PNG.png`) для режима Blur (ET3) на Windows 10.
- `Services/Win10AcrylicWindowBackdropService.cs` — фиксированный Acrylic вспомогательного окна.
- `Services/Win10BackdropProfile.cs` — ET3/ET4 и tint.
- `Services/WindowBackdropService.cs` — подключение, fallback и in-app chrome.
- `Services/NativeHostInterop.Backdrop.cs` — managed/native контракт.
- `Native/WindowBackdropNative.cpp` — применение SWCA, composition commit и синхронизация clip.
- `GlassShared/src/SwcaBackdrop.cpp` — общий рецепт accent policy и client clip.
