# Реестр Glass Platform

Настройки платформы лежат в **`HKCU\Software\StanislavKa\GlassPlatform`**. Тот же путь в `HKLM` используется только как запасное чтение для `InstallPath` и бинарников свечения текста. Прежний ключ `Software\StanislavKa\BlackWindowManager` больше не читается и не пишется; значения из него сами не переносятся.

Нет значения — действует умолчание. GlassSettings в этом случае обычно удаляет параметр, а не записывает заводское число. Цвета ниже — `DWORD` в формате **AARRGGBB**.

Краткое описание продукта — в [README](../README.md).

## Параметры DWM (OpenGlass)

Параметры DWM здесь не перечисляются. У OpenGlass их больше, чем у страниц Glass, и описание каждого значения — в оригинале: [Configuration and registry reference](https://github.com/ALTaleX531/OpenGlass/wiki/Configuration-and-registry-reference).

GlassSettings пишет часть этих значений в `HKCU\Software\Microsoft\Windows\DWM` со страниц цвета, стекла и темы. Полный набор, типы и смысл смотрите по ссылке выше, а не в таблицах этого файла.

## Popup: общие настройки и подразделы

Два режима. Раздельный включается, когда параметры оформления уже есть хотя бы в одном из разделов `Menu`, `DropDown`, `ToolTip`.

**Общие настройки.** Эффект, градиент, обводка, углы и анимация лежат в корне `HKCU\Software\StanislavKa\GlassPlatform`. Анимация — в `Animation`. Один набор действует на меню, выпадающие списки и подсказки. Разделы `Menu`, `DropDown` и `ToolTip` в этом режиме не заполняются.

**Раздельные настройки.** Те же группы пишутся в `Menu`, `DropDown` и `ToolTip`. Анимация — в `{раздел}\Animation`.

Группа в разделе перекрывает одноимённую группу в корне. Если в разделе группы нет, а в корне она есть, берётся корень. В интерфейсе это пометка «Задан общий параметр».

| Группа | Свой набор в разделе, если есть хотя бы одно из значений |
|--------|----------------------------------------------------------|
| Эффект | `EffectType` |
| Градиент | `DarkMode_GradientColor`, `LightMode_GradientColor` |
| Обводка | `DarkMode_BorderColor`, `LightMode_BorderColor`, `NoBorderColor` |
| Углы | `CornerType`, `EnableDropShadow` |
| Анимация | любой параметр в `{раздел}\Animation` |

Пункты меню, тень и фон иконок меню, цвет и отступы подсказки есть только в раздельном режиме: `Menu`, `Menu\Hot`, `Menu\DisabledHot`, `Menu\Focusing`, `Menu\Separator`, `ToolTip`.

## Root: один набор и состояние окна

`SeparateActiveInactive` в `Root`: `0` — без учёта состояния, `1` — по состоянию окна. Нет ключа — по состоянию, если в `Root\Active` или `Root\Inactive` уже есть параметры оформления.

**Без учёта состояния.** Эффект, градиент, обводка и `GlassDrawThemeConstantAlpha` лежат в `Root` и применяются и к активному, и к неактивному окну.

**По состоянию окна.** Эффект, градиент и обводка — в `Root\Active` и `Root\Inactive`. Нет своего значения в состоянии — берётся одноимённый параметр из `Root`. `GlassDrawThemeConstantAlpha` в этом режиме пишется в `Root\Active` и `Root\Inactive`.

`NoBackdrop` и `CornerType` всегда в `Root`. В `Root\Active` и `Root\Inactive` углы не пишутся.

Тот же набор эффекта, градиента, обводки, углов и анимации, что в таблицах ниже, ещё используется панелью задач: `Tray`, `Tray\Xaml` и `Tray\Xaml\Popup`, `Preview`, `Menu`, `Tooltip`. У соседнего окна XAML нет своего цвета — берётся значение из `Tray\Xaml`. Анимация раздела — в `{раздел}\Animation`.

## Оформление

| Параметр | Описание |
|----------|----------|
| `EffectType` | Вид фона. `0` отключить, `1` прозрачный (SWCA), `2` сплошная, `3` размытие, `4` классический акрил, `5` современный акрил, `6` акрил (DWM), `7` Mica, `8` Mica Alt. Windows 10 UI предлагает `0`–`4`, default root — `4`; Windows 11 UI предлагает `0`–`8`, default root — `6`. Popup default — `4` на Windows 10 и `5` на Windows 11. Явно записанные `5`–`8` в SWCA-пути Windows 10 отображаются legacy Acrylic, а не системными DWM-материалами. Отсутствие ключа — это не «отключить». На Windows 11 пункт `3` «Размытие (SWCA)» виден в UI, но заблокирован; уже записанное значение применяется движком как раньше |
| `DarkMode_GradientColor` | Цвет фона в тёмной теме. Не применяется при `EffectType` 6–8 |
| `LightMode_GradientColor` | То же для светлой темы |
| `DarkMode_BorderColor` | Цвет обводки в тёмной теме. На Windows 11 при скруглённых углах альфа может игнорироваться |
| `LightMode_BorderColor` | То же для светлой темы |
| `NoBorderColor` | `1` — не задавать свой цвет обводки |
| `CornerType` | Форма углов: `0` системные, `1` прямые, `2` крупное скругление, `3` мелкое. Для XAML-панели задач шкала длиннее, см. примечание 1. На `Root` пишется в сам раздел `Root` и только на Windows 11. На Windows 10 комбо углов остаются видимыми, но заблокированы (Root — весь спойлер «Тип углов», Popup — только «Форма», Taskbar flyout — весь спойлер) |
| `EnableDropShadow` | `1` — тень |

Цвета пишутся в подраздел состояния — `Root\Active\*` и `Root\Inactive\*` (при `SeparateActiveInactive=0` — в сам `Root`); чтение идёт с откатом из состояния в `Root`. Светлая и тёмная темы независимы: GlassSettings правит цвет **текущей** темы (`LightMode_GradientColor` или `DarkMode_GradientColor`), и отсутствующий ключ второй темы даёт дефолт (`LightMode_GradientColor` → `0x9EDDDDDD`, `DarkMode_GradientColor` → `0x412B2B2B`). Дефолт одинаков для активного и неактивного состояния, поэтому если цвета тёмной темы не заданы, активное и неактивное окно выглядят одинаково и анимация перехода (`StateTintAnimation`) не запускается — менять нечего.

Live-reload после правки цвета применяется к каждому открытому окну по его собственному состоянию: изменили цвет вкладки «Неактивное» — неактивные окна получают новый цвет сразу, без активации, а активное окно остаётся на своём цвете (и наоборот).

## Анимация (`Animation`)

| Параметр | Описание |
|----------|----------|
| `EnableFluentAnimation` | `1` — fluent-анимация раздела. В ползунках страницы не показывается |
| `PopInStyle` | Стиль появления: `0` сдвиг вниз, `1` волна, `2` сдвиг вправо, `3` масштабирование. По умолчанию `0` |
| `FadeOutTime` | Затухание, мс. По умолчанию 350 |
| `PopInTime` | Появление, мс. По умолчанию 250 |
| `FadeInTime` | Проявление, мс. По умолчанию 87 |
| `StartRatio` | Начальный масштаб или сдвиг, 0–100 %. По умолчанию 50 |
| `ImmediateInterrupting` | `1` — сразу прервать предыдущую анимацию. По умолчанию `0` |

## Меню (`Menu`)

| Параметр | Описание |
|----------|----------|
| `EnableCustomRendering` | `1` — своя отрисовка пунктов. Выключение стирает параметры видов пункта |
| `NoSystemDropShadow` | `1` — без системной тени. По умолчанию `0` |
| `EnableImmersiveStyle` | `1` — современный стиль меню. По умолчанию `1` |
| `NoModernAppBackgroundColor` | `1` — без фона UWP-иконок. По умолчанию `1` |
| `ColorTreatAsTransparent` | Цвет фона иконки, который вырезается от углов к центру. Наличие значения включает удаление |
| `ColorTreatAsTransparentThreshold` | Насколько близкий цвет ещё считается тем же. По умолчанию 50 |

Виды пункта — `Menu\Hot` (наведение), `Menu\DisabledHot` (наведение на неактивный пункт), `Menu\Focusing` (рамка клавиатурного фокуса), `Menu\Separator` (разделитель). Имена значений общие.

| Параметр | Описание |
|----------|----------|
| `Disabled` | `1` — не рисовать этот вид. По умолчанию `0` |
| `CornerRadius` | Скругление подложки или рамки. По умолчанию 8 |
| `EnableThemeColorization` | `1` — цвет из акцента Windows вместо пикера |
| `DarkMode_Color` | Цвет в тёмной теме |
| `LightMode_Color` | Цвет в светлой теме |
| `Width` | Толщина штриха у `Focusing` и `Separator`. 1000 ≈ 1 px. По умолчанию 1000 |
| `DarkMode_ThemeColorizationType` | Строка типа цвета темы. По умолчанию `ImmersiveStartHoverBackground`; такое значение в реестр не пишется |
| `LightMode_ThemeColorizationType` | То же для светлой темы |

## Подсказки (`ToolTip`)

Помимо общего оформления:

| Параметр | Описание |
|----------|----------|
| `DarkMode_Color` | Цвет подсказки в тёмной теме. Заводской `0xFFFFFFFF`, пока ключ не записан |
| `LightMode_Color` | Цвет в светлой теме. Заводской `0xFF1A1A1A` |
| `MarginsType` | `0` добавить отступы, `1` заменить |
| `Margins_cxLeftWidth` | Левый отступ. По умолчанию 6 |
| `Margins_cxRightWidth` | Правый отступ. По умолчанию 6 |
| `Margins_cyTopHeight` | Верхний отступ. По умолчанию 6 |
| `Margins_cyBottomHeight` | Нижний отступ. По умолчанию 6 |

## Окна (`Root`)

| Параметр | Описание |
|----------|----------|
| `NoBackdrop` | `1` — не применять backdrop (переключатель «Сплошное стекло» выключен). Нет ключа — backdrop разрешён |
| `StateTintAnimation` | `1` — анимация перехода active↔inactive; нет ключа или `0` — без анимации (по умолчанию). Уважает системную настройку Windows (`SPI_GETCLIENTAREAANIMATION`). Работает при `EffectType` 4 и 5 на Windows 11 и при `EffectType` 2, 3 и 4 на Windows 10 (для Win10 `ET 4` каждый кадр пересобирает акрил через одиночный шаг высоты внутрь `h - 1 ↔ h` при сохранённом `0x200` и подавленных `WM_WINDOWPOSCHANGED`/`WM_SIZE` — см. `GlassShared/docs/win10-swca-backdrop.md` § 4 / § 4.1). Также управляет плавными переходами собственных окон `GlassSettings` на Windows 10 (`MainWindow` ET3/ET4 и `TextVisualTuningWindow` ET4). ET задаётся отдельно для `Root\Active` и `Root\Inactive`, поэтому переход может анимироваться между разными эффектами: кадры идут в акценте целевого состояния |
| `StateTintAnimationDuration` | Длительность анимации в миллисекундах (для окон рабочего стола и окон `GlassSettings` на Windows 10). Пресеты в GlassSettings — 100, 200, 300, 400; движок принимает 50–1000; по умолчанию 200 |
| `SeparateActiveInactive` | `0` — один набор для активного и неактивного окна, `1` — раздельно (`Root\Active` и `Root\Inactive`). Нет ключа — раздельный режим, если в `Root\Active` или `Root\Inactive` уже есть параметры оформления |
| `CornerType` | Углы окна на Windows 11. Шкала как в таблице оформления |
| `GlassDrawThemeConstantAlpha` | В `Root\Active` и `Root\Inactive`: непрозрачность DrawTheme, 0–255. Нет ключа — 255 |

`RootBackdropMode` не хранится в реестре: runtime-политика выбирает `0` (Off) при `NoBackdrop=1`, `1` (DWM/OpenGlass) при активном DWM/OpenGlass pipeline или `2` (SWCA) в остальных разрешённых случаях. При активном OpenGlass на Win10 Explorer Glass сохраняет его NC-рамку, продолжая применять настроенный DWM root backdrop; при Stop снимается только помеченный Glass DWM blur, без сброса margins/NC-атрибутов OpenGlass.

Удаление фона иконок — `Root\Control\Ribbon`, `ListView`, `TreeView`, `Toolbar`, `Button`, `Static`. В каждом разделе два значения, как у иконок меню: `ColorTreatAsTransparent` и `ColorTreatAsTransparentThreshold` (по умолчанию цвет `0xFFFFFFFF`, порог 50).

## Панель задач (`Tray`)

Общее оформление панели — в `Tray`. Путь XAML — в `Tray\Xaml` и в `Tray\Xaml\Popup`, `Preview`, `Menu`, `Tooltip`.

| Параметр | Где | Описание |
|----------|-----|----------|
| `BorderDrawMode` | `Tray` | `0` — бордюр DWM, ненулевое — обводка XAML |
| `SeparateZones` | `Tray\Xaml` | `1` — панель из отдельных групп |
| `CornerTypeSchema` | `Tray\Xaml` | Служебная метка шкалы углов. Текущая схема — `3`. См. примечание 1 |
| `CachedSystemFillArgb` | `Tray\Xaml` | Снимок системной заливки. Не настройка |
| `CachedSystemStrokeArgb` | `Tray\Xaml` | Снимок системной обводки для «По умолчанию». Не настройка |

## Текст

В корне ключа, отдельно для тёмной и светлой темы. Нет значения или значение равно заводскому — ключ удаляется.

| Параметр | Описание |
|----------|----------|
| `DarkMode_GlobalTextGlow` | Свечение текста, `REG_BINARY` 16 байт. См. примечание 2 |
| `LightMode_GlobalTextGlow` | То же для светлой темы |
| `GlassInkAlphaCapsule` | Профиль чернил текста, `REG_BINARY` 100 байт. См. примечание 3 |

Системные шрифты страница «Текст» читает и пишет как `REG_BINARY` в `HKCU\Control Panel\Desktop\WindowMetrics`: `CaptionFont`, `SmCaptionFont`, `MenuFont`, `StatusFont`, `MessageFont`, `IconFont`.

## Процессы и служебные разделы

| Раздел | Описание |
|--------|----------|
| `AttachList` | Имя значения — имя exe. `DWORD`: `0` не внедрять, `1` только всплывающие окна, `2` полностью |
| `BlockList` | Имя значения — имя exe. `DWORD` `1` — процесс в пользовательском списке блокировки. Встроенный список в реестр не пишется |
| `DisabledList` | GlassSettings не редактирует и не включает в снимок настроек |
| `Crashes\DumpFolder` | Строка: каталог минидампов. Если пусто, то же значение ищется в корне ключа, затем в `HKCU\Software\Glass\CrashGuard`. Иначе `%LOCALAPPDATA%\GlassPlatform\Crashes` |
| `GlassSettings\MainWindowPlacement` | Положение окна GlassSettings, не параметр оформления |

## Окно GlassSettings (`GlassSettings`)

| Параметр | Описание |
|----------|----------|
| `EnableSystemFont` | `1` — системный шрифт интерфейса |
| `ValidateSettingsOnStartup` | `1` — проверять согласованность настроек при запуске |
| `AppTheme` | Тема окна: `0` как в системе, `1` светлая, `2` тёмная. `0` не хранится |
| `WindowBackdrop` | Фон окна: `0` системный, `1` акрил, `2` Mica, `3` Mica Alt, `4` размытие (SWCA ET3 + системный шум WinUI 3, только Windows 10; на Windows 11 нормализуется в `1`, а на Windows 10 значения `2`/`3` нормализуются в `1`). `0` не хранится |
| `WindowBusyOverlayMode` | Штора ожидания: `0` акрил, `1` затемнение. `0` не хранится |
| `AppUiLanguage` | Строка BCP-47 (`ru-RU`, `en-US`). Нет значения — язык системы |
| `UpdateCheckInterval` | Проверка обновлений: `0` каждый день, `1` неделю, `2` месяц, `3` никогда |
| `ExecutableFilePickerLastPath` | Последняя папка выбора exe |
| `BackupFilePickerLastPath` | Последняя папка выбора `.glassbackup` |
| `LastAppliedThemeFilePath` | Последний применённый файл `.theme` |
| `LastAppliedThemeAccentColor` | Акцент этой темы, база для «По умолчанию» на странице цветов |
| `LastAppliedThemeDwmFingerprint` | Отпечаток DWM после применения темы; от него считается кнопка «Сохранить» |
| `OpenGlassUpdate*` / `GlassUpdate*` / `SecureUxThemeUpdate*` | Служебные ключи кэша проверок обновлений (`LastCheckUtc`, `LastCheckOk`, `PendingVersion`, `PendingUrl`, `PendingOffers`, `PendingChannel`, `PendingRepair`, `PendingWindowsBuild`, `NoticeDismissedVersion`, `DismissedOffers`, `UpdateCheckOfflineNoticeDismissed`) |

## Сторож падений DWM (`OpenGlassGuard`)

`HKCU\Software\StanislavKa\GlassPlatform\OpenGlassGuard` — долговременный маркер сторожа падений dwm.exe после старта OpenGlass (пишут установщик и GlassSettings; см. AGENTS.md → «Сторож падений DWM»). Ключ создаётся только при установке/запуске OpenGlass под сторожем; ручное редактирование не требуется и без Мастера не очищает карантин.

| Значение | Тип | Описание |
|----------|-----|----------|
| `ArmedAt` | `QWORD` | FILETIME UTC вооружения сторожа |
| `ArmedBy` | `DWORD` | Кто вооружил: `1` — Setup, `2` — GlassSettings |
| `OsBuild` | `DWORD` | Сборка ОС на момент вооружения (RtlGetVersion); `0`, если не определилась |
| `OgVersion` | `SZ` | Версия OpenGlass на момент последнего вооружения (например `3.0.2.3749`) |
| `CrashTimes` | `BINARY` | Массив FILETIME UTC меток крашей dwm.exe внутри скользящего окна 30 с (не более 8); хранится, чтобы вторая половина цикла пережила перезапуск сессии |
| `Quarantine` | `DWORD` | `1` — карантин активен: автоматический старт OpenGlass запрещён |
| `Reason` | `DWORD` | `1` — второй краш в окне 30 с; `2` — второй краш в режиме Danger; `3` — предохранитель (третий краш за цикл наблюдения) |
| `QuarantinedAt` | `QWORD` | FILETIME UTC выполнения карантина |
| `LastResult` | `DWORD` | `0` — нет, `1` — чистое окно (30 с без крашей), `2` — карантин, `3` — прервано (Disarm), `4` — система завершала работу, `5` — жёсткий потолок 120 с |

Карантин снимается автоматически при строго более новой версии OpenGlass (сравнение `OgVersion` с установленной версией) либо вручную: кнопка «Включить автозапуск и запустить» на жёлтом уведомлении в GlassSettings (Home/Система) или пункт «Авто» в меню сплит-кнопки строки OpenGlass. История `CrashTimes` и `QuarantinedAt` при снятии сохраняются для диагностики. Ручной запуск OpenGlass маркером не блокируется; в режиме «Отключена» запуск невозможен, пока пользователь не переведёт службу/задачу в «Авто» или «Вручную». Сам карантин службу и legacy-задачу не выключает — сторож переводит их в режим «Вручную» (автозапуск снят, ручной запуск работает; явная «Отключена» не перетирается).

## Каталог установки

| Ключ | Описание |
|------|----------|
| `HKCU\Software\GlassPlatform\InstallPath` и `HKCU\Software\Wow6432Node\GlassPlatform\InstallPath` | Каталог установки, который записывает установщик. Для x86 из 64-разрядного процесса читается ветка Wow6432Node |
| `HKCU` и `HKLM` `\Software\StanislavKa\GlassPlatform\InstallPath` | Запасной путь, по которому GlassSettings ищет OpenGlass, если каталог установки не задан первым ключом |

## Ключи Windows

GlassSettings меняет их вместе с обоями, акцентом и темой. Это ключи системы, не ключ платформы. Улей — `HKCU`.

| Ключ | Параметры |
|------|-----------|
| `Software\Microsoft\Windows\CurrentVersion\Themes\Personalize` | `AppsUseLightTheme`, `SystemUsesLightTheme` (`1` светлая тема), `EnableTransparency`, `ColorPrevalence` (`1` — акцент на заголовках и панели задач) |
| `Software\Microsoft\Windows\CurrentVersion\Explorer\Accent` | `AccentColorMenu`, `StartColorMenu` — акцент меню |
| `Software\Microsoft\Windows\CurrentVersion\Themes\History\Colors` | `ColorHistory0` … недавние акценты |
| `Software\Microsoft\Windows\DWM` | `AccentColor`, `ColorPrevalence` — акцент Windows. Остальные значения DWM — параметры OpenGlass; их больше, чем в таблицах Glass, см. [справочник OpenGlass](https://github.com/ALTaleX531/OpenGlass/wiki/Configuration-and-registry-reference) |
| `Control Panel\Desktop` | `Wallpaper`; `AutoColorization` (`1` — акцент с обоев); `WallpaperStyle` и `TileWallpaper` задают кадрирование, см. примечание 4 |
| `Control Panel\Colors` | `Background` — цвет сплошного фона, строка `R G B` |
| `Control Panel\Personalization\Desktop Slideshow` | `ImagesRootPath`, `Shuffle` (`1` — перемешать), `Interval` (мс: 60000, 600000, 1800000, 3600000, 21600000, 86400000) |
| `Software\Microsoft\Windows\CurrentVersion\Explorer\Wallpapers` | `BackgroundType`: `0` фото, `1` сплошной цвет, `2` слайд-шоу, `3` Spotlight. `GlassLastSlideshowFolder` — папка альбома. `GlassLastSlideshowKind`: `Folder` или `WindowsDesktopBackgrounds`. `SlideshowSourceDirectoriesSet` — служебный флаг |
| `Software\Microsoft\Windows\CurrentVersion\DesktopSpotlight\Settings` | `EnabledState` — Spotlight включён |

## Примечания

1. **Углы XAML-панели.** `CornerType` в `Tray\Xaml` и соседних разделах: `0` системные, `1` прямые, `2` крупное, `3` мелкое, `4` увеличенное, `5` максимальное. `CornerTypeSchema` = `3` означает эту шкалу. Если метка схемы меньше 2, старое значение `4` (тогда это было максимальное скругление) переписывается в `5`.

2. **`GlobalTextGlow`.** Четыре `DWORD` подряд: включено (`0`/`1`), радиус в тысячных долях (0–1000, заводской 300), цвет AARRGGBB, режим распространения (`0` только popup, `1` умеренно на окнах, `2` глобально).

3. **`GlassInkAlphaCapsule`.** `DWORD` сигнатуры `GVT1` (`0x31545647`), режим (`0` авто, `1` один профиль, `2` два), зарезервированный `DWORD`, затем два профиля по 44 байта. Поля профиля, по порядку: гамма покрытия в тысячных, `PreserveClearTypeTint`, масштаб альфы в тысячных, усиление бахромы в тысячных, добавка альфы, целевая альфа смешения, уровень серого фона, смягчение бахромы в тысячных, псевдосвечение (`0`/`1`), его радиус в тысячных, его интенсивность. Часть старых полей интерфейс записывает нейтральными: сохранение ClearType `0`, оба масштаба `1000`, добавка альфы `0`, серый фон `0`.

4. **Кадрирование обоев.** Пара (`WallpaperStyle`, `TileWallpaper`): заполнить `10`/`0`, вписать `6`/`0`, растянуть `2`/`0`, замостить `0`/`1`, по центру `0`/`0`, на несколько мониторов `22`/`0`.
