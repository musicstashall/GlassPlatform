# Бэкдроп окна GlassSettings на Windows 10 — разбор и план

**Статус:** ступень A реализована (2026-11-30); по прогону на **18363** выяснилось, что WinAppSDK 2.1.3
не включает host backdrop на этом билде (`accent=none`, err=87) — добавлен узкий вариант **Э1-AC**
(accent policy на Win10 ставит сама GlassSettings через `Shared::SwcaBackdrop`, §7.1), затем Э1-AC2
(свой профиль вместо `Root`, §7.2) и Э1-AC3 (дефолт ET для тинта + материал под заставкой, §7.3). Полный SWCA-движок
(ступень B) по-прежнему отклонён; незакрыт регресс по §8 Э4. По журналам `LogViewer-3/4.txt` закрыт
разбор светлой темы: материал встаёт в обеих темах (`primed=1`), плиту давала сумма слоёв и белого
тинта — §7.8/§7.9 (Э1-AC7, Э1-AC8). §7.9 также меняет семантику режима «Системный» на Win10.
**Область:** только окно `GlassSettings.exe` (`WinUIDesktopWin32WindowClass`) на Windows 10 (< 22000).
Windows 11 не меняется; политика платформы (BlockList/self-inject) не пересматривается.

Связанные документы:
[старт окна и первый кадр](GlassSettings-startup-window-plan.md) (F1–F7, §7 E6, Э1),
[host-glass](GlassSettings-host-glass.md),
[Win10 + SWCA канон](../../GlassShared/docs/win10-swca-backdrop.md),
[WinUI-обзор](GlassSettings-WinUI.md).

---

## 1. Что проверено (факты стека и кода)

| Факт | Где |
|---|---|
| WinAppSDK **2.1.3**, `net9.0-windows10.0.26100.0`, `TargetPlatformMinVersion 10.0.17763`, `WindowsAppSDKSelfContained=true` | `GlassSettings/GlassSettings.csproj:8-14,79` |
| Desktop Acrylic (`DesktopAcrylicController`) объявлен Microsoft **поддерживаемым на Windows 10 с WinAppSDK 1.2** (issue 7112 закрыт в 1.2); 2.1.3 ≥ 1.2 | release notes 1.2, GH 7112 |
| Окно GS создаётся как обычный top-level Win32-класс `WinUIDesktopWin32WindowClass`, style `WS_OVERLAPPEDWINDOW`, без `WS_EX_NOREDIRECTIONBITMAP` | `microsoft-ui-xaml` `dxaml/xcp/dxaml/lib/DesktopWindowImpl.cpp` (`RegisterDesktopWindowClass`, `CreateDesktopWindow`) |
| В GS `Window.SystemBackdrop` в XAML **не задан**, `RootGrid` без фона; backdrop подключается кодом до `Activate()` | `MainWindow.xaml:8`, `MainWindow.xaml.cs:339` (`AttachStartupBackdrop`) |
| Фактический режим в комбо: `System` (дефолт) → Mica, если доступна, иначе Acrylic; явный `Acrylic` → только Acrylic | `Services/GlassWindowBackdrop.cs` (`RebuildController`), `Core/Registry/AppPreferencesEnums.cs` (`AppWindowBackdropMode`) |
| В UI Mica/MicaAlt показываются только с Win11; «Акрил» — на любой ОС | `Controls/AppSettingsPanel.xaml.cs:77-85` |
| При отсутствии материала служба рисует `SolidBackgroundFillColorBaseBrush` | `Services/WindowBackdropService.cs:19-38,62-85` |
| Комментарий «на 17763 нет ни Mica, ни Acrylic» был **устаревшим**; исправлен в ступени A | `Services/GlassWindowBackdrop.cs` (`IsAnyMaterialSupported`) |

Вывод из таблицы: на Win10 у GS **обязан** работать Desktop Acrylic. Если окно непрозрачное — это не «нет материала в ОС», а
фолбэк/политика/ошибка подключения контроллера. Это и есть предмет разбора.

---

## 2. Как WinUI 3 применяет `SystemBackdrop` на Windows 10

Цепочка (по открытым исходникам WinUI 3 и наблюдаемому поведению WASDK):

1. `Window.SystemBackdrop = <SystemBackdrop>` → `XamlIsland::UpdateSystemBackdrop` → `SystemBackdrop.OnTargetConnected`
   (в `GlassWindowBackdrop` тут создаётся `DesktopAcrylicController` и вешается `SystemBackdropConfiguration`).
2. `put_SystemBackdrop` дополнительно вызывает `DesktopWindowImpl::SetXamlIslandRootBackground`, а тот:
   - `SetHasTransparentBackground(true)` — **остров перестаёт заливать клиент непрозрачным `GetHwndBackground()`**;
   - `Theming_TryEnableHostBackdropBrush(m_hwnd)` — включает host-backdrop на **HWND окна**
     (экспорт `Microsoft.Internal.FrameworkUdk.dll`).
3. На **Win11** (22000+) этот шаг = `DwmSetWindowAttribute(hwnd, DWMWA_USE_HOSTBACKDROPBRUSH, TRUE)` + DWMSBT-материал.
4. На **Win10** тот же шаг идёт через `SetWindowCompositionAttribute(hwnd, WCA_ACCENT_POLICY=19)` с
   `ACCENT_STATE = 5 (ACCENT_ENABLE_HOSTBACKDROP)` — либо, в отдельных сборках FrameworkUdk, с
   `ACCENT_ENABLE_ACRYLICBLURBEHIND`. Community-подтверждение именно этого механизма для Win10:
   Win32Acrylic, Haze-blur, SO 43208841/70231916, и отчёт по WASDK 2.6.4 (GH 6909, коммент: «On Windows 10
   `Theming_TryEnableHostBackdropBrush` sets `SetWindowCompositionAttribute(hwnd, WCA_ACCENT_POLICY,
   { ACCENT_ENABLE_ACRYLICBLURBEHIND, GradientColor = 0 })`»).
5. Сам материал рисует **DWM** (`udwm.dll`): акрил/блюр под клиентской областью окна. XAML лишь отдаёт
   прозрачный пиксель; поэтому «акрил виден» = «остров прозрачен» + «host backdrop включён на HWND».
6. Вид материала — политика `SystemBackdropState ∈ {Active, Fallback, HighContrast}`; её держит
   `SystemBackdropConfiguration` (`Theme`, `IsInputActive`, `IsHighContrast`). `Fallback` = **сплошной цвет**
   (`FallbackColor`), `HighContrast` = системный фон высокой контрастности.

**Ключевой вывод по механике.** Material на Win10 и «platform glass» платформы используют **один и тот же канал** —
accent policy на HWND (WCA 19). Разница только в том, кто его пишет: WinAppSDK (FrameworkUdk) или `Shared::SwcaBackdrop`.
Поэтому варианты ниже не «WinUI vs платформа», а «кто владеет accent policy окна GS».

---

## 3. Почему сейчас на Win10 окно GS непрозрачное

Причины упорядочены по вероятности; для каждой — признак и способ проверки. Диагностика — §6 Э0.

| # | Причина | Признак | Где срабатывает |
|---|---|---|---|
| P1 | `GlassWindowBackdrop.IsAnyMaterialSupported() == false` (Acrylic `IsSupported()` вернул false или бросил) → solid-подложка до первого кадра | в трассе нет `backdrop:target-connected`, в `StartupSplash` фон `SolidBackgroundFillColorBaseBrush`, не «дырка» | `Services/WindowBackdropService.cs` (`AttachStartupBackdrop`), `GlassWindowBackdrop.IsAnyMaterialSupported` |
| P2 | Контроллер создан, но `AddSystemBackdropTarget` вернул false → `ReleaseController()` → `NeedsSolidFallback` → solid | `backdrop:target-connected none(solid)` в трассе | `GlassWindowBackdrop` (`NeedsSolidFallback`, `RebuildController`), `WindowBackdropService` (`SyncRootBackground`) |
| P3 | В реестре выбран `Mica`/`MicaAlt` (например, реестр синхронизирован с Win11-профиля) — на Win10 `SafeMicaSupported()==false`, акрил **не подставляется** для явного Mica | `WindowBackdrop=2/3`, `backdrop:mode=Mica ... none(solid)` | `GlassWindowBackdrop.RebuildController` (ветка `else if`), `ReadWindowBackdrop`; исправлено `NormalizeForCurrentOs()` |
| P4 | Состояние `Fallback` у контроллера: выключены «Эффекты прозрачности», включён экономия заряда, RDP/слабый GPU, окно неактивно | материал есть, но сплошной; при возврате фокуса/включении прозрачности оживает | политика WASDK, `FallbackColor` (`GlassWindowBackdrop.ApplyThemeColors`) |
| P5 | `SetHasTransparentBackground(true)` не случился, потому что `SystemBackdrop` присвоили слишком поздно/переприсвоили → остров залил клиент | «opaque→acrylic→opaque», первый кадр непрозрачный, дальше нормально | `MainWindow.xaml.cs:227-280` (порядок `RevealStartupShell`) |
| P6 | Тема/акцент не совпали: `ApplyThemeColors()` вызывается после `ActualThemeChanged`, но WinUI-конфигурация осталась `Default` | акрил есть, но тон «чужой» | `GlassWindowBackdrop` (`OnDefaultSystemBackdropConfigurationChanged`, `ApplyThemeColors`) |
| P7 | Acrylic включён в Windows **после** старта приложения (пользователь выключил прозрачность, потом включил) — без reapply материал не появляется (GH 9764) | после переключения тумблера прозрачности и возврата в окно — всё ещё solid | сейчас reapply нет |

Дополнительно известно (не наш баг, но влияет на вид): in-app acrylic поверх desktop acrylic считает фон чёрным
(GH 8118) — затрагивает `WindowBackdropService.GetAcrylicInAppChromeBrush()` для pane/диалогов.

Отдельная «механика», которую надо знать при любом варианте: WinUI пишет свою accent policy **сам** на каждом
подключении цели, поэтому «наш» SWCA обязан либо применяться после (и переприминяться на `WM_SIZE`/`WM_ACTIVATE`),
либо мы совсем не подключаем контроллер.

---

## 4. Как применяется бэкдроп к меню «Пуск» на Windows 10

«Пуск» на Win10 — это **UWP-поверхность в отдельном процессе**, а не Win32-окно с SWCA:

| Слой | Что |
|---|---|
| Процесс | `StartMenuExperienceHost.exe` (`SystemApps\Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy`); на 1809 и раньше «Пуск» жил в `ShellExperienceHost.exe` |
| HWND | `Windows.UI.Core.CoreWindow` (XAML-остров UWP, композиция DirectComposition) |
| Материал | штатная XAML-кисть `AcrylicBrush` на `Border#AcrylicBorder` (+ `AppBorder`, `LayerBorder`, `StartDropShadow`), тинт из `SystemChromeMediumColor`/акцента `StartColorMenu` |
| Кто рисует blur | тот же DWM-host-backdrop (для «настоящего» акрила за окном) + `AcrylicBrush` как in-app слой; при выключенной прозрачности — `FallbackColor` кисти |
| Как вмешиваемся мы | **никогда SWCA/root**: `Windows.UI.Core.CoreWindow` в `kHardList` (`RootBackdropPolicy.cpp:68-118`), root backdrop запрещён. Патч — только Visual Tree через TAP+IXDE (`UICompat/xaml/ShellSurfacePanelRegistry.cpp:99-160`: роли `AcrylicBorder`/`AppBorder`, свойства `Background`/`BorderBrush`/`BorderThickness`/`CornerRadius`) |

Важное для нас: **на Win10 TAP/IXDE у нас отключён** — `UICompat/xaml/XamlDiagInit.cpp:1137` («Win10: TAP/IXDE
отключены (build < 22000)»), т.е. кастомизация XAML-кистей Start/Search на Win10 платформой не выполняется.
Пуск на Win10 остаётся на штатном акриле ОС.

**Вывод по §4.** Путь «Пуск» для GS **не переносим**: там материал создаётся внутри чужого XAML-приложения,
инжект платформы в собственный процесс запрещён (см. §5), а HWND-класс GS (`WinUIDesktopWin32WindowClass`)
вообще не UWP-поверхность. Из пути «Пуск» берём только принцип: акрил = DWM-подложка + прозрачный слой сверху.

---

## 5. Все варианты бэкдропа, доступные на Windows 10

| # | Механизм | API | Кто рисует | Видно ли рабочий стол за окном | Win10 | В GlassPlatform |
|---|---|---|---|---|---|---|
| 1 | `ACCENT_DISABLED` (0) | SWCA WCA 19 | — | нет | ✔ | ET 0 (`SwcaBackdrop.cpp:1193`) |
| 2 | `ACCENT_ENABLE_GRADIENT` (1) | SWCA | DWM | нет (тинт) | ✔ | ET 2 |
| 3 | `ACCENT_ENABLE_TRANSPARENTGRADIENT` (2) | SWCA | DWM | частично | ✔ | ET 1 (заголовок белеет) |
| 4 | `ACCENT_ENABLE_BLURBEHIND` (3) | SWCA | DWM | да, блюр | ✔ | ET 3 |
| 5 | `ACCENT_ENABLE_ACRYLICBLURBEHIND` (4) | SWCA | DWM | да, акрил | ✔ (1803+), **дефолт ET 4** (`RootSwcaRegistryQuery.h:17`) | ET 4/5 + 1px kick + `DwmpUpdateAccentBlurRect` |
| 6 | `ACCENT_ENABLE_HOSTBACKDROP` (5) | SWCA | DWM | да, host-backdrop (для `CreateHostBackdropBrush`) | ✔ 1809+ | enum есть (`SwcaBackdrop.cpp:38`), движком ET не используется; этим путём ходит WinUI/FrameworkUdk |
| 7 | `DwmEnableBlurBehindWindow` | `dwmapi` | DWM | да, слабый блюр | ✔, устарел | ветка ET 3 (`SwcaBackdrop.cpp:1582-1590`), `RootBackdropMode=1` |
| 8 | Layered + `SetLayeredWindowAttributes` | user32 | DWM/GDI | только равномерная альфа, без блюра | ✔ | не используем (ломает клики/перф) |
| 9 | XAML `AcrylicBrush` (in-app) | `Microsoft.UI.Xaml.Media` | XAML-композитор | **нет** — размывает содержимое приложения, не рабочий стол | ✔ | да: `AcrylicInAppFillColorDefaultBrush`, `CreateBackdropBrush` |
| 10 | XAML `CompositionBackdropBrush` | `ICompositor2::CreateBackdropBrush` | XAML-композитор | нет (подложка слоя внутри окна) | ✔ | `UICompat/xaml/brushes/XamlBackdropFactory.cpp`, `XamlBlurBrush.cpp` (GaussianBlur + Flood SOURCE_OVER) |
| 11 | `DesktopAcrylicController` (WASDK) | WinAppSDK 1.2+ | DWM (через host backdrop) | да, акрил | ✔ | текущий путь GS |
| 12 | Mica / `MicaController` / `DWMWA_SYSTEMBACKDROP_TYPE` | WinAppSDK / dwmapi | DWM | — | **нет** | только Win11 (`GlassWindowBackdrop.RebuildController`, `SwcaBackdrop.cpp:1214-1300`) |
| 13 | «Замороженный» фон рабочего стола (PNG обоев под client area) | наш код | XAML | имитация | ✔ | есть инфраструктура (`DesktopWallpaperImageCache`, `CompositionWallpaperPipelineBuilder`) |

Ограничения Win10, которые наследует любой из SWCA-вариантов (`GlassShared/docs/win10-swca-backdrop.md`,
`SwcaBackdrop.cpp`):
- `udwm.dll!CAccent` не поднимает shader `CAccentAcrylicBlurBehind` до первого изменения размера → нужен
  1px-толчок `KickWin10AcrylicWindowSize` (`:435`), который **работает только на потоке-владельце окна**;
- alpha тинта `0` превращается в `0x01` (`:1341-1344`), иначе окно полностью прозрачно;
- акцент не клипуется `SetWindowRgn` → нужен `DwmpUpdateAccentBlurRect` (dwmapi ord. 159) + бит
  `ACCENT_ENABLE_BLUR_RECT (0x200)` (`IsWin10ClipEligibleRootHwnd:313`);
- drag/resize с акрилом на 1903+ подтормаживает (известный дефект accent API);
- DWM может игнорировать акрил при выключенных «Эффектах прозрачности»/Battery Saver — **подлежит проверке в Э2**
  (для `ACCENT_ENABLE_ACRYLICBLURBEHIND` поведение ОС отличается от политики WASDK и требует замера).

---

## 6. Что применимо к GlassSettings с учётом политики платформы

Политика (не пересматривается):

- `GlassSettings.exe` в `ProcessBlockList` (`ProcessBlockList.cpp:75`) → **самоинжект GlassCompat запрещён**
  (E6-E в [плане старта](GlassSettings-startup-window-plan.md), §7: «запрещено политикой»);
- класс окна `WinUIDesktopWin32WindowClass` в `kHardList` (`RootBackdropPolicy.cpp:117`) → root-backdrop платформы
  на это окно **не применяется** и не должен;
- при этом `IsCurrentProcessGlassToolHost()` = true (`ProcessBlockList.cpp:146`) → `IsRootGlassRenderingEnabled()`
  для процесса = true, режим берётся из mapping (`RootPolicyQuery.cpp:81-137`). Это касается **других** окон процесса
  (свои HWND у GS — только WinUI-окно и hosted-диалоги);
- `GlassSettings.Native.vcxproj` **уже линкует `GlassShared`** (`:74,147`) → прямой вызов
  `Shared::SwcaBackdrop::SetWindowBackdrop`/`ApplyChromeFromBwmPart` из процесса GS **не инжекция**, а обычная
  библиотечная функция. Так уже сделано в `LogViewer/LogViewerBackdrop.cpp:15-29` (`ApplyChromeFromBwmPart(hwnd,...,L"Root")`).

Матрица применимости:

| Вариант | Применим к GS? | Комментарий |
|---|---|---|
| Desktop Acrylic (текущий) | **да, основа** | штатный путь; требуется лишь устранить причины P1–P7 |
| SWCA ET 4/5 из `GlassSettings.Native` | **да, безопасно** | без инжекта; даёт ровно тот же акрил, что у прочих root-окон платформы (тинт/альфа из `Root\*` реестра, LiveReload, `SeparateActiveInactive`) |
| SWCA ET 1/2/3 | технически да, **не нужно** | ET 1/2 дают полупрозрачный тинт без blur; ET 3 = «блюр без акрила» — возможный «экономный» режим, но хуже по виду |
| `ACCENT_ENABLE_HOSTBACKDROP` (5) | да, но избыточно | уже выполняется WinUI/FrameworkUdk; управлять нечем |
| DWM blur-behind | нет смысла | устаревший, слабее акрила, конфликтует с RT-окном |
| Layered / `SetLayeredWindowAttributes` | **нет** | ломает hit-test и композицию WinUI-острова |
| XAML in-app acrylic (`AcrylicBrush`) | да, но это не «стекло окна» | уже используется для pane/диалогов |
| `CreateBackdropBrush` (composition) | да, вспомогательно | слой под панелью внутри окна; не видит рабочий стол |
| Mica / DWMSBT | **нет** | Win10 не поддерживает |
| «Замороженные обои» | возможно как fallback | только если и SWCA запрещён политикой окружения (RDP) — дорого, отдельная тема |

**Главный вывод §6.** Запрет E6-E касается **инжекта платформы в себя**; вызов собственной библиотеки
`GlassShared` из `GlassSettings.Native.dll` запретом не покрыт и уже применяется в `LogViewer`. Значит для GS
на Win10 доступны два легальных движка: (A) WinUI/WASDK-контроллер, (B) собственный SWCA-акрил из процесса GS.
Одновременно оба владеть accent policy не могут — нужен ровно один владелец на окно.

---

## 7. Решение

**Принято (2026-11-30): только ступень A.** Ступень B (собственный SWCA-акрил из процесса GS,
`GlassSettings\Win10BackdropEngine`) **не делаем**: на Win10 окно использует штатный Desktop Acrylic
WinAppSDK. Если понадобится «фирменный» тон платформы — это отдельное решение и отдельный план.

Логика выбора: стек (WASDK 2.1.3, min 17763, self-contained) **гарантирует** desktop acrylic на Win10,
поэтому непрозрачный вид объясняется фолбэком/политикой, а не отсутствием материала. Значит чинить надо
причины (P1–P7), а не добавлять второй движок, который начал бы спорить с WinUI за accent policy окна.

### Что сделано в ступени A

| # | Причина | Правка |
|---|---|---|
| — | **Э0: измерение вместо догадок** | Новый экспорт `GlassSettings_QueryWindowBackdropState(HWND)` (`Native/BackdropProbeNative.cpp`): accent policy через `GetWindowCompositionAttribute(WCA_ACCENT_POLICY)` (state/flags/tint + `GetLastError`), `GWL_STYLE/GWL_EXSTYLE`/`WS_EX_NOREDIRECTIONBITMAP`, `DWMWA_CLOAKED`, `SPI_GETHIGHCONTRAST`, `EnableTransparency`, `GetSystemPowerStatus` (сеть/экономия заряда), `SM_REMOTESESSION`, видимость/форграунд, build. C#-обёртка — `NativeHostInterop.Backdrop.cs`, сборка строки — `Services/WindowBackdropDiagnostics.cs` |
| P1/P2 | Материала нет / контроллер не подключился | `RebuildController` больше не глушит причину: в OutputDebugString уходит `no material: mode=… mica=… acrylic=… -> solid` и `controller failed: …`; `AttachStartupBackdrop`/`ApplyModeFromRegistry` метят `backdrop:startup*`, `backdrop:mode-solid` |
| P3 | `Mica`/`MicaAlt` из Win11-профиля на Win10 | `AppWindowBackdropModeExtensions.NormalizeForCurrentOs()` (Win10 ⇒ `Acrylic`) применяется в `ApplyModeFromRegistry`; `RebuildController` для `Mica*` без Mica пробует Acrylic и пишет `mode=… -> acrylic (mica unavailable)`. Значение в реестре не переписывается — профиль остаётся общим для Win10/Win11 |
| P4/P7 | Fallback не оживает сам (GH 9764) | `DesktopEnvironmentWatcher`: `WM_POWERBROADCAST` (`PBT_APMPOWERSTATUSCHANGE/POWERSETTINGCHANGE/APMRESUMEAUTOMATIC`) и `WM_SETTINGCHANGE` → новый флаг `MaterialPolicyChanged`; dedup по снимку `EnableTransparency｜ACLineStatus｜SystemStatusFlag`. `MainWindow.OnDesktopEnvironmentChanged` → `WindowBackdropService.ReapplyMaterial` (пересоздание контроллера **внутри** подключённой цели, `SystemBackdrop` не переприсваивается) |
| P5 | Гонка/переприсваивание | контракт «присвоен один раз, меняется внутри объекта» сохранён: `ReapplyMaterial` пересобирает только контроллер, `Window.SystemBackdrop` не трогается; `RefreshThemeColors` по-прежнему единственная точка тона |
| P6 | Тема/тон | без изменений: `ApplyThemeColors()` вызывается в конце `RebuildController`, т.е. и после reapply |
| — | Устаревший комментарий | `GlassWindowBackdrop.IsAnyMaterialSupported` теперь описывает реальность: Desktop Acrylic с 1.2, Mica — Win11 |

Что сознательно **не** делали: не боремся с политикой ОС (при выключенных «эффектах прозрачности» окно
остаётся на сплошном фоне темы — это корректное поведение Windows), не меняем `FallbackColor`, не трогаем
`ProcessBlockList`/`kHardList`, не добавляем SWCA-движок.

### Диагностика после правок

В Debug (F5 / LogViewer) появились строки:

```
[GlassSettings][Startup] +Nms backdrop:startup | mica=0 acrylic=1 win11=0 | accent=<state>/0x<flags> tint=0x<abgr> os=19045 transp=1 hc=0 rdp=0 ac=1 battSaver=0 vis=0 fg=0 cloak=0 noredir=0
[GlassSettings][Startup] +Nms backdrop:revealed | …
[GlassSettings][Startup] +Nms backdrop:shell-frame | …
[GlassSettings][Backdrop] mode=Mica -> acrylic (mica unavailable)
[GlassSettings][Startup] +Nms backdrop:policy-changed | …
```

`accent=5/…` — accent policy включена (значение ставит WinAppSDK), `accent=nopolicy` — политики на окне нет,
т.е. прозрачность острова не включилась; `transp=0`/`battSaver=1`/`rdp=1` — политика ОС, материал ожидаемо
сплошной; `noredir=1` — окно без redirection bitmap (в GS быть не должно).

---

## 7.1. UPD: прогон на Windows 10 18363 — accent policy не включается

Журнал с машины (Windows 10 **18363**, сборка < 22000):

```
backdrop:target-connected acrylic
backdrop:startup | accent=none err=87 os=18363 transp=1 hc=0 rdp=0 ac=1 battSaver=0 vis=0 fg=0 cloak=0 noredir=0
```

Читается однозначно:

- `backdrop:target-connected acrylic` — `DesktopAcrylicController` создан и цель подключена, т.е. P1/P2 здесь **нет**;
- `accent=none err=87` (`ERROR_INVALID_PARAMETER`) — на HWND **нет accent policy**: WinUI на этой сборке
  не выполнил `Theming_TryEnableHostBackdropBrush`, поэтому DWM нечего рисовать под прозрачным островом;
- `transp=1 hc=0 rdp=0 battSaver=0` — политика ОС материал не запрещает;
- `os=18363` — Win10 **1909**, а не 17763: значит проблема не в «старой» сборке, а в том, что путь
  `SetXamlIslandRootBackground` → host backdrop на Win10 в этой версии WinAppSDK не срабатывает вовсе;
- `vis=0` — метка снята до `Activate()`, это норма для `backdrop:startup`.

**Вывод.** На Win10 «провайдером» accent policy должен быть не WinAppSDK, а сама GlassSettings.
Это ровно тот же код, которым платформа красит root-окна (`Shared::SwcaBackdrop`), и он уже линкуется
в `GlassSettings.Native` — инжект не нужен, политика `ProcessBlockList`/`kHardList` не затрагивается.
Ступень B (свой движок с реестровым переключателем и перехватом владения) остаётся отклонённой:
здесь нет нового движка, есть только выставление accent policy тем же API, что использует WinUI на Win11.

### Что добавлено (Э1-AC)

| Слой | Изменение |
|---|---|
| `Native/BackdropProbeNative.cpp` | `GlassSettings_ApplyWin10WindowBackdrop(HWND, BOOL dark)` → `Shared::SwcaBackdrop::ApplyChromeFromBwmPart(hwnd, dark, L"Root")` (тинт, альфа и `EffectType` из `Root\Active|Inactive`, `SeparateActiveInactive` работает как у root-окон); `GlassSettings_ClearWin10WindowBackdrop(HWND)` → `SetWindowBackdrop(...,0,0)` + сброс blur-rect. Оба — no-op на Win11 |
| `Services/NativeHostInterop.Backdrop.cs` | P/Invoke этих двух экспортов |
| `Services/GlassWindowBackdrop.cs` | На Win10 контроллер WinUI **не создаётся** (`RebuildController` → ранний выход): он сам ничего не рисует, но в состоянии Fallback закрывает окно непрозрачным `FallbackColor` — поверх SWCA-акрила это сплошной фон. Прозрачность острова даёт само присваивание `SystemBackdrop` (`SetHasTransparentBackground`, §2), контроллер для неё не нужен. Метки: `backdrop:target-connected swca(win10)`, `backdrop:startup-swca`, `backdrop:mode-swca owns=…`; `TryApplyMode`/`ReapplyMaterial` на Win10 — no-op |
| `Services/Win10SwcaBackdropService.cs` (новый) | Подписки окна: `Activated`, `AppWindow.Changed` (size/position/visibility), `WM_EXITSIZEMOVE`, `WM_DPICHANGED`, `WM_SETTINGCHANGE`, `WM_DWMCOLORIZATIONCOLORCHANGED` → повторное применение с дебаунсом 60–200 мс. Ключ `dark|zoomed|WindowBackdrop` не даёт «толкать» окно зря. Живой ресайз намеренно не трогается (1px-толчок дёргал бы окно) |
| `MainWindow.xaml.cs` | `Attach` + `ApplyNow` в `RevealStartupShell` (после `Activate`, до первого кадра shell), повтор по смене темы/акцента/политики ОС и в `ApplyAppPreferencesFromRegistry`, `Detach` в закрытии окна |
| Владение фоном | Сервис сам держит `RootGrid.Background`: пока `OwnsMaterial` — фон `null` (сквозь клиент видно DWM-материал); иначе — `SolidBackgroundFillColorBaseBrush`. `OwnsMaterial` = «accent прочитан со `AccentState` 1–5 **или** accent прочитать не удалось» (GWCA на 18363 отвечал `err=87`, поэтому «не прочитали» трактуется как «владеем» — сплошная кисть поверх только что поставленного акрила хуже прозрачного окна); не владеем только при явном `AccentState=0`. `WindowBackdropService.SyncRootBackground` при `OwnsMaterial` не трогает фон, иначе сплошная кисть легла бы поверх акрила. Без этого «тихий» отказ платформы (`Root\Active\EffectType=0` / `RootBackdropMode=0`) оставил бы прозрачное окно без материала — «дырку» в desktop |

Почему порядок именно такой: accent policy можно ставить только на видимое окно
(1px-толчок `SwcaBackdrop` требует поток-владелец и видимость), а на неактивном/скрытом окне
тинт берётся из `Root\Inactive`. `ApplyNow` вызывается после `Activate()`, поэтому активное
состояние применяется сразу и первый кадр shell уже с материалом.

Win11 (`>= 22000`) не затронут: `IsApplicable()` = `!IsWindows11OrGreater()`, нативные экспорты
там сразу возвращают `FALSE`/nothing.

### 7.2. UPD: материал окна GS больше не берётся из `Root\Active|Inactive` (Э1-AC2)

Первая версия Э1-AC вызывала `ApplyChromeFromBwmPart(hwnd, dark, L"Root")` — готовую функцию
root-окон. С механикой accent policy оттуда приходил и чужой вкус: тинт
(`kDefaultLightGradientArgb = 0x9EDDDDDD`, α≈0.62) и `EffectType` из политики обоев. Отсюда
наблюдаемое: слабое размытие с низкой альфой и никакой реакции на смену `WindowBackdrop` в UI.
Для surfaces пользователя это неверно: окно настроек — не root-поверхность, его материал задают
настройки GS, а не политика рабочего стола (включая `EffectType=0`, который погасил бы окно).

Теперь материал окна GS — собственный профиль:

| Что | Значение |
|---|---|
| Акрил (`WindowBackdrop` = `System`/`Acrylic`/`Mica`/`MicaAlt` на Win10) | SWCA `ET4` (`ACCENT_ENABLE_ACRYLICBLURBEHIND`) |
| Размытие (новый режим `Blur` = 4, только Win10) | SWCA `ET3` (`ACCENT_ENABLE_BLURBEHIND`) |
| Тинт | светлая `#E6E6E6` α 0.30 (`0x4DE6E6E6`), тёмная `#2B2B2B` α 0.25 (`0x412B2B2B`) — см. §7.4 |
| Где | `Services/Win10BackdropProfile.cs`, нативный экспорт `GlassSettings_ApplyWin10WindowBackdrop(hwnd, dark, et, tint)` → `SetWindowBackdrop(hwnd, FALSE, tint, et)` |

Механика платформы остаётся целиком: обрезка `0x200` + `DwmpUpdateAccentBlurRect`, 1px-толчок при
пересборке accent на 18363, dedup по тинту/`AccentState`. `Root`-ключи больше не читаются:
`EffectType`, тинт и `RootBackdropMode` политики обоев на окно GS не влияют.

Ограничение Win10, которое нельзя обойти: в SWCA-акриле нет шума, сатурации и настраиваемого
радиуса размытия — они есть только у материалов Win11. «Системная» плотность на Win10 достигается
тинтом (сейчас α 0.88/0.90). Если поверхность всё ещё выглядит слабо размытой, единственный рычаг —
альфа тинта (см. §10 п.4), материал другой структуры на Win10 недоступен.

Смена режима теперь видна: `WindowBackdropService.ApplyModeFromRegistry` на Win10 сразу вызывает
`Win10SwcaBackdropService.ApplyNow()` с новым профилем (раньше `TryApplyMode` был no-op, потому что
контроллера на Win10 нет). Ключ дедупа включает `et|tint`, метка `win10-swca:apply` печатает `et=3|4`.

Отдельно про политику ОС: если пользователь выключил «эффекты прозрачности» или включил экономию заряда,
`ApplyChromeFromBwmPart` всё равно поставит accent по `EffectType`, но акрил в этом состоянии DWM рисует как
сплошной — это штатный фолбэк, а не обход политики (см. §10 п.2). Если же сама политика платформы вернёт
`EffectType=0`, сервис увидит `AccentState=0` и вернёт сплошной фон темы.

---

### 7.3. UPD: плотность по умолчанию — как в ET, заставка получает материал (Э1-AC3)

Прогон Э1-AC2 показал: акрил **не просвечивает вовсе**. Причина — тинт. В SWCA-акриле Win10 нет
ни шума, ни сатурации, ни радиуса размытия; видимая «плотность» задаётся только альфой
`GradientColor`, и α 0.88/0.90 (плотность системного WinUI-акрила) на этом материале читается как
сплошная плита. Исправлено:

| Что | Было (Э1-AC2) | Стало (Э1-AC3) |
|---|---|---|
| Тинт светлой темы | `0xE0F3F3F3` (α 0.88) | `0x9EDDDDDD` (α 0.62) — `kDefaultLightGradientArgb` |
| Тинт тёмной темы | `0xE6202020` (α 0.90) | `0x412B2B2B` (α 0.25) — `kDefaultDarkGradientArgb` |
| Режим по умолчанию (`System`/`Mica`/`MicaAlt`) | `ET4` | `ET5` (современный акрил; на Win10 в `SwcaBackdrop` снимает `MODERN_ACRYLIC_RECIPE`, т.е. ≈ `ET4`) |
| Режим `Acrylic` | `ET4` | `ET4` |
| Режим `Blur` | `ET3` | `ET3` |

Дефолты взяты из `RootSwcaRegistryQuery` — это те же цвета, с которыми платформа рисует ET на
root-окнах (то есть «параметры по умолчанию, как в ET»). Чтения `Root` по-прежнему нет: значения —
константы дефолта, а не пользовательский тинт обоев.

**Заставка.** Материал ставится в `ActivateAtStartup` сразу за `Activate()` — до первого кадра
заставки (`splash:backdrop`). Раньше акрил появлялся только в `RevealStartupShell`, а всё время
сборки shell под заставкой окно стояло на сплошной подложке. Сплошной фон в
`AttachStartupBackdrop` для Win10 больше не выставляется: он закрывал бы уже применённый акрил.
Для режима «Размытие» (ET3) после первого кадра досылается повторное применение: легаси-блюр
Win10 проявляется на изменении размера окна, а у заставки ресайза нет.

---

### 7.4. UPD: светлая тема — прозрачность как в тёмной (Э1-AC4)

Прогон Э1-AC3: в тёмной теме акрил виден, в светлой — «фон плотный». Разбор:

- дефолт ET для светлой темы — α 0.62 (`0x9EDDDDDD`). У root-окон за акрилом обои, а у окна
  настроек за акрилом собственный светлый фон: 62 % светлого тинта поверх светлого дают почти
  однородную белёсую плиту, в которой размытие не читается. В тёмной теме α 0.25 — потому и видно;
- арифметика перекоса: тёмная тема ≈ 0.25·43 + 0.75·фон, светлая ≈ 0.62·221 + 0.38·фон, т.е.
  светлая плита втрое плотнее при том же материале.

Решение: прозрачность **одинаковая в обеих темах**, различается только цвет тинта.

| Тема | Тинт (ABGR) | α | Цвет |
|---|---|---|---|
| светлая | `0x4DE6E6E6` | 0.30 | `#E6E6E6` (нейтральный светлый) |
| тёмная | `0x412B2B2B` | 0.25 | `#2B2B2B` (дефолт ET) |

**Диагностика «плотного фона».** Строка теперь отличает «материал не применился» от «материал есть,
но закрыт кистью»: `bg=null` (сквозь окно виден материал), `bg=solid:#AARRGGBB` (сплошная подложка
корня), `bg=brush:<тип>`; плюс `theme=light|dark`, по которой выбран тинт. Печатается в
`win10-swca:apply … want=0x4DE6E6E6 owns=1 bg=null` и в `backdrop:revealed` / `backdrop:shell-frame`
(`bg=` и `theme=`). Если в светлой теме снова плотно — по этой строке сразу видно, виноват тинт
(`accent=4`, `bg=null`) или кисть (`bg=solid:…`).

---

### 7.5. Хотфикс: лавина логов и зависание на заставке (Э1-AC5)

Симптом: после Э1-AC3/AC4 окно висело на заставке, не отвечало, и в журнал шла лавина строк.
Причина — **петля обратной связи**:

1. `ApplyNow` → `SetWindowBackdrop` → `KickWin10AcrylicWindowSize` — реальный `SetWindowPos`
   на ±1px (пересборка accent на Win10, канон `win10-swca-backdrop.md` §3);
2. этот 1px приходит нам же как `AppWindow.Changed(DidSizeChange)` и `WM_SIZE` → `ScheduleReapply`;
3. дедуп по ключу опирался на `GetWindowCompositionAttribute`, а на **18363 он отвечает
   `ERROR_INVALID_PARAMETER`** → `TryProbeAccent` возвращал `false` → «применяем всегда»;
4. на заставке (построение дерева, CAM-пересчёт каждый кадр) пункт 3 давал непрерывную
   цепочку применений, каждое из которых опять двигало окно.

Плюс два усилителя: `ScheduleReapply(120)` для режима «Размытие» вызывался прямо на заставке, а
`WindowBackdropDiagnostics.Trace` печатал полную строку (с зондом и поддержкой контроллеров) на
каждое применение.

Заслонки (все обязательны, по одной петлю не рвут):

| # | Заслонка | Место |
|---|---|---|
| 1 | Идемпотентность по ключу `тема|zoomed|режим|тинт` — повтор при том же ключе не делается никогда | `Win10SwcaBackdropService.ApplyNow` |
| 2 | События окна (`Activated`, `AppWindow.Changed`, подкласс) включаются только после показа shell | `EnableWindowEvents` (из `RevealStartupShell`) |
| 3 | 400 мс после нашего же толчка изменения окна игнорируются (`_suppressUntil`) | `ApplyNow` → `OnAppWindowChanged`, `OnSubclassMessage`, `OnReapplyTick` |
| 4 | Флаг `_applying` (реентерабельность) + не больше 4 применений в секунду | `ApplyNow` |
| 5 | Лог только при смене состояния (`_lastLoggedKey`) и одна метка на фазу (`MarkedPhases`) | `Win10SwcaBackdropService`, `WindowBackdropDiagnostics` |
| 6 | На заставке — ровно одно применение, без досылов | `ApplyStartupBackdropForSplash` |

Урок: `KickWin10AcrylicWindowSize` — это изменение размера окна, поэтому любой reapply-хук на
`WM_SIZE`/`DidSizeChange` обязан быть подавлен на время толчка, а дедуп не должен зависеть от
`GetWindowCompositionAttribute` (на Win10 18363 он не отвечает).

---

### 7.6. UPD: проверяемый признак акрила, досыл после кадра, плотность (Э1-AC6)

Журнал с виртуалки (18363) после Э1-AC5:

```
backdrop:mode=Acrylic swca(win10)
win10-swca:apply dark=1 et=4 accent=nopolicy want=0x412B2B2B owns=1 bg=null | … accent=none err=87 …
backdrop:mode=System swca(win10)
win10-swca:apply dark=0 et=5 accent=nopolicy want=0x4DE6E6E6 owns=1 bg=null | … accent=none err=87 …
```

Читается так:

- **петли больше нет** — на смену режима ровно одна строка, на старте ни одной лишней;
- смена режима доходит до нативного вызова в обеих темах (`et=4` в тёмной, `et=5` в светлой),
  `bg=null` — кисть корня не мешает;
- но `accent=none err=87` — `GetWindowCompositionAttribute` на 18363 не отдаёт accent даже после
  успешного `SetWindowCompositionAttribute`, т.е. **проверить нечем**: `owns=1` в этом случае был
  догадкой («не прочитали — считаем своим»), а не фактом;
- «в тёмной работает, в светлой нет» — либо материал не встаёт (нечем проверить), либо в светлой
  теме применённый тинт не читается на светлом фоне. Признак один и тот же в логе — отсюда догадки.

Правки:

| Что | Как |
|---|---|
| Проверяемый успех | Нативный экспорт после `SetWindowBackdrop` возвращает `IsWin10AcrylicPrimed(hwnd)` для `ET4/5` — это window property платформы, независимая от GWCA. Ложь больше не глушит материал: `_lastAppliedKey` сбрасывается, и следующий сигнал пробует снова |
| Досыл после кадра | `ReassertAfterFrame()` из `splash:frame-rendered` и `shell:frame-rendered`: на Win10 шейдер акрила инициализируется на первом изменении размера уже отрисованного окна. Досыл = один повтор с `_lastAppliedKey = null`, без снятия запрета на события заставки |
| Плотность | По замечанию «слишком прозрачно»: светлая `0x73F0F0F0` (α 0.45), тёмная `0x662B2B2B` (α 0.40) |
| Метка | `win10-swca:apply primed=1 …` — печатается только при реально подтверждённом акриле |

Если после этой сборки акрила нет и в логе нет ни одной строки `primed=1`, значит
`IsWin10AcrylicPrimed` возвращает ложь — материал не встаёт на HWND, и следующий шаг уже не про
тинт, а про сам accent (смотреть `SwcaBackdrop`-лог модуля: `SetWindowBackdrop` пишет свой `DebugLog`).

---

### 7.8. UPD: причина «в светлой теме акрила нет» — не тинт, а плотные слои WinUI (Э1-AC7)

Журнал с 18363 (`LogViewer-3.txt`), обе сессии, только строки материала:

```
+1070ms win10-swca:apply primed=1 dark=1 et=4 accent=nopolicy want=0x662B2B2B owns=1 bg=null   (тёмная)
+30635ms win10-swca:apply primed=1 dark=1 et=3 …
+38761ms win10-swca:apply primed=1 dark=1 et=5 …
+946ms  win10-swca:apply primed=1 dark=0 et=5 accent=nopolicy want=0x73F0F0F0 owns=1 bg=null   (светлая)
+12164ms win10-swca:apply primed=1 dark=0 et=3 …
+20995ms win10-swca:apply primed=1 dark=0 et=4 …
```

Читается однозначно:

- **материал встаёт в обеих темах** — `primed=1` (это window property `SwcaBackdrop`, не GWCA) и
  `dark=0` в светлой сессии; смена режима ET 5 → 3 → 4 даёт по одной строке, петли нет;
- `bg=null` — кисть корня не мешает, досылы после кадра отработали;
- при этом тинт в светлой теме уже перебирался трижды (α 0.62 → 0.45 → 0.30) и **картинка не
  менялась**. Значит материал виден (или закрыт) не тинтом.

Причина — **поверхности XAML**: WinUI считает их для непрозрачного окна, и Light-значения почти
плотные, а Dark — почти прозрачные:

| Кисть | Light | Dark |
|---|---|---|
| `LayerFillColorDefault` | `#80FFFFFF` (α .50) | `#4C3A3A3A` (α .30) |
| `CardBackgroundFillColorDefault` | `#B3FFFFFF` (α .70) | `#0DFFFFFF` (α .05) |
| `CardBackgroundFillColorSecondary` | `#80F6F6F6` | `#08FFFFFF` |
| `LayerFillColorAlt` | `#FFFFFF` (непрозрачная) | `#0DFFFFFF` |
| `LayerOnAcrylicFillColorDefault` | `#40FFFFFF` | `#09FFFFFF` |

Поэтому в тёмной теме акрил «работает» (карточки α .05 — материал за ними виден), а в светлой та же
сетка карточек α .70 белым даёт ровную плиту поверх акрила. Это же объясняет, почему тёмную тему
просили «уплотнить»: она реально прозрачна, чего для читаемости мало.

| Что | Как |
|---|---|
| Слои Light | `App.xaml`: `ThemeDictionaries/Light` перекрывает `LayerFillColorDefaultBrush` (`#3DFFFFFF`, α .24), `CardBackgroundFillColorDefaultBrush` (`#57FFFFFF`, α .34), `CardBackgroundFillColorSecondaryBrush` (`#42F6F6F6`, α .26), `LayerFillColorAltBrush` (`#66FFFFFF`, α .40), `LayerOnAcrylicFillColorDefaultBrush` (`#26FFFFFF`, α .15). Записи главного словаря приоритетнее merged, поэтому порядок слияния с `XamlControlsResources` не важен |
| Слои Dark | Те же ключи с **точными значениями WinUI** (`#4C3A3A3A`, `#0DFFFFFF`, `#08FFFFFF`, `#0DFFFFFF`, `#09FFFFFF`) — вид не меняется. Нужны, потому что в словаре активной темы должны быть все ключи: пропуск даёт неудачный lookup при переключении темы. Плотность тёмной задаёт тинт (§7.6), не слои |
| Плотность тёмной | α 0.40 → **0.55** (`0x8C2B2B2B`) — по замечанию «уплотнить» |
| Плотность светлой | α 0.45 → **0.30** (`0x4DFFFFFF`): при полупрозрачных слоях почти пустой тинт не нужен, а плотный закрывает размытие |
| Проверка в логе | в `backdrop:revealed` / `backdrop:shell-frame` добавлено `surfaces=layer:0x.. card:0x.. alt:0x..` — фактические альфы. `card:0x57` = перекрытие применилось; `card:0xB3` = нет, искать в словарях |

Что остаётся в стороне: `AcrylicInAppFillColorDefaultBrush` (`MainWindow.xaml:251` — поверхность
hosted-диалога) намеренно плотная: это отдельная панель над окном, а не слой shell.

---

### 7.9. UPD: «Системный» = без бэкдропа, тёмная плотнее, светлая прозрачнее (Э1-AC8)

Журнал `LogViewer-4.txt` (18363, светлая тема) — подтверждение, что слои применились:

```
+945ms  win10-swca:apply primed=1 dark=0 et=4 accent=nopolicy want=0x4DFFFFFF owns=1 bg=null
+4164ms backdrop:revealed | … | bg=null | theme=light | surfaces=layer:0x3D card:0x57 alt:0x66
+15232ms win10-swca:apply primed=1 dark=0 et=3 accent=nopolicy want=0x4DFFFFFF   (Размытие)
+21348ms win10-swca:apply primed=1 dark=0 et=5 accent=nopolicy want=0x4DFFFFFF   (Системный!)
+27689ms backdrop:mode=Acrylic swca(win10)
```

`surfaces=layer:0x3D card:0x57 alt:0x66` — перекрытие из `App.xaml` **работает** (не `0x80/0xB3/
0xFF`). Тем не менее визуально акрила нет: сумма «слой α .24 + карточка α .34 + белый тинт α .30»
поверх размытия даёт ровную светлую заливку. И отдельный дефект: `mode=System → et=5`, то есть
пункт «Системный» применял тот же акрил, что и «Акрил».

| Требование | Как сделано |
|---|---|
| Тёмная: ещё плотнее | тинт α 0.55 → **0.75** (`0xBF2B2B2B`). Потолок 0.80: α 0.88/0.90 ранее отвергнута как «акрил не просвечивает» |
| Светлая: акрил не подтверждается | α тинта 0.30 → **0.22** (`0x38FFFFFF`) **и** слои ещё прозрачнее: `LayerFillColorDefault` .24 → **.15** (`#26`), `CardBackgroundFillColorDefault` .34 → **.24** (`#3D`), Secondary .26 → **.18** (`#2E`), `LayerFillColorAlt` .40 → **.30** (`#4D`), `LayerOnAcrylic` .15 → **.10** (`#1A`) |
| «Системный» = без бэкдропа | `Win10BackdropProfile.Resolve(System)` → `EffectType 0`; `Win10SwcaBackdropService.ApplyNone` снимает accent (`GlassSettings_ClearWin10WindowBackdrop`) и ставит **дефолтный системный фон** (`SolidBackgroundFillColorBaseBrush`), `OwnsMaterial=false`. Идемпотентно по ключу, троттлинг/подавление — как у обычного применения |
| «Системный» на старте | `WindowBackdropService.AttachStartupBackdrop`: при этом режиме `SystemBackdrop` не присваивается вовсе (прозрачность острова не нужна), сразу ставится сплошной фон — метка `backdrop:startup-system`. Иначе окно стартовало бы прозрачным и светило desktop до первого `ApplyNone` |
| Возврат из «Системного» | `ApplyNow` видит новый ключ (`EffectType 4/3`) и применяет материал заново; досылы (`ReassertAfterFrame`) в этом режиме не сбрасывают `_lastAppliedKey`, чтобы не дёргать снятие accent по кругу |
| UI | пункт называется строго «Системный» / “System” (уточнения в скобках отменены); семантика «без бэкдропа» описана текстом карточки |

Ожидаемые строки после прогона:

```
win10-swca:apply primed=1 dark=1 et=4 want=0xBF2B2B2B …      (тёмная, акрил — плотнее)
win10-swca:apply primed=1 dark=0 et=4 want=0x38FFFFFF …      (светлая, акрил — прозрачнее)
backdrop:revealed … surfaces=layer:0x26 card:0x3D alt:0x4D   (слои ещё прозрачнее)
win10-swca:none off=1 owns=0 bg=solid:#FF… theme=…           (режим «Системный»)
```

`win10-swca:none` — новая метка: accent снят, фоном владеет сплошная кисть, окно выглядит как
обычное приложение. Если после смены «Системный» → «Акрил» материал не возвращается, значит
`ClearWin10WindowBackdrop` прошёл, но ключ не сменился — смотреть пару строк `mode=…` и `apply`.

---

### 7.10. UPD: диагностика «материала нет вообще» — три измерения вместо перебора альфы (Э1-AC9)

Журнал `LogViewer-5.txt` (18363, светлая тема) после §7.9:

```
+957ms   win10-swca:apply primed=1 dark=0 et=4 accent=nopolicy want=0x38FFFFFF owns=1 bg=null
+4756ms  backdrop:revealed … bg=null | theme=light | surfaces=layer:0x26 card:0x3D alt:0x4D
+13180ms win10-swca:apply primed=1 dark=0 et=3 accent=nopolicy want=0x38FFFFFF   (Размытие)
+23093ms win10-swca:none off=1 owns=0 bg=solid:#FFF3F3F3 theme=light             (Системный)
```

Всё, что делает C#, сработало: материал применён (`primed=1`), слои прозрачные
(`.26/.3D/.4D`), «Системный» реально снимает accent и даёт сплошной `#F3F3F3`. При этом
пользователь не видит **ни намёка** на материал. Значит перебирать альфу дальше бессмысленно —
нужно измерить то, что до сих пор не измерялось.

Три измерения добавлены в строку `backdrop:revealed`/`backdrop:shell-frame`:

| Измерение | Метка | Что означает |
|---|---|---|
| Контраст обоев | `wall=… contrast=N levels=K verdict=flat/low/varied` | Размытие — это свёртка фона. При ровной заливке (`contrast < 8`, `verdict=flat`) материал **физически неотличим** от фона: размывать нечего. Диагностируется по уменьшенной копии обоев (48×27, разброс 10-90 перцентиля яркости) |
| Непрозрачные слои дерева | `opaque=` | Обход визуального дерева: непрозрачные `Panel`/`Border`/`Shape` с площадью ≥ 40 % окна, с именем и цветом. `opaque=none` — закрывающего слоя нет |
| Эталонный accent | `raw=1 state=4 want=0x…` | Один `SetWindowCompositionAttribute` **без** обвязки платформы (ни `0x200`, ни 1px-толчка, ни dedup) + заморозка обычного пути на 8 с. Только Debug |

### Главная гипотеза

`opaque=none` + `raw=1` + `wall=… verdict=flat` — материал применён и не закрыт, но размывать
нечего: за окном ровный фон (однотонные обои / сплошной цвет / слайд-шоу на однотонном кадре).
В тёмной теме «эффект» создаёт тинт `#2B2B2B` с альфой, а не размытие, — поэтому тёмная
«выглядит работающей», а светлая (белый тинт поверх белого) не даёт никакой разницы.

Проверка одной фразой: **поставить обои с крупным контрастным рисунком** (или открыть окно
поверх другого контрастного окна) и посмотреть на `wall=… verdict=varied`. Если после этого
акрил появляется — код в порядке, и дальше обсуждать нечего: останется только разница плотности
тинта между темами.

| Что | Как |
|---|---|
| Эталонный accent | `Native/BackdropProbeNative.cpp`: `GlassSettings_ApplyWin10RawAccent(hwnd, state, tint)` — сырой SWCA; `NativeHostInterop.TryApplyWin10RawAccent`; вызов из `WindowBackdropDiagnostics.DescribeRawAccentProbe` (только Debug) |
| Заморозка | `Win10SwcaBackdropService.FreezeForDiagnostics(ms)` — обычный путь не перебивает эталон 8 с |
| Слои | `WindowBackdropDiagnostics.DescribeOpaqueSurfaces` — поиск непрозрачных поверхностей ≥ 40 % окна |
| Обои | `Services/WallpaperContrastProbe.cs` — контраст/число уровней яркости по миниатюре обоев |

Стоимость: всё считается один раз на фазу (`StartupPhaseTrace.Mark` дедуплицирует), обои
декодируются в фоне один раз за процесс.

---

### 7.11. UPD: причина найдена — регрессия `8c12d79`, контроллер WinUI на Win10 был нужен (Э1-AC10)

> **Исторический диагноз, отменён §7.13.** `LogViewer-8` показал, что контроллер на 18363
> остаётся в `Fallback` даже когда ручной SWCA его не трогает. Разбор полезен как история
> ошибочной самоаттестации `primed=`, но описанная ниже реализация больше не действует.

Журнал `LogViewer-6.txt` (18363, светлая тема) закрыл все три гипотезы §7.10:

```
+878ms   win10-swca:apply primed=1 dark=0 et=4 accent=nopolicy want=0x38FFFFFF owns=1 bg=null
+4566ms  backdrop:revealed … opaque=none(visits=318) | raw=1 state=4 | wall=pending
+4778ms  backdrop:shell-frame:wall | wall=file contrast=47 levels=12 verdict=varied
+13061ms mode=Blur   → et=3 (визуально не отличается от et=4)
+21004ms mode=System → win10-swca:none off=1 bg=solid:#FFF3F3F3
```

`verdict=varied` (контраст 47, 12 уровней) — обои контрастные, размывать есть что.
`opaque=none` — ничего не закрывает. `primed=1`, `raw=1`, `bg=null` — «всё на месте».
И при этом размытия нет **ни в одном** режиме, а «Размытие» (ET3) и «Акрил» (ET4)
выглядят одинаково. Это и есть улика: если бы композитор собирал шейдер, ET3 и ET4
отличались бы неизбежно. Значит в кадр попадает **ровный тинт** accent policy, а
размытие не рисуется вообще.

#### Что было в «ранних коммитах»

До `8c12d79` (`RebuildController`) **создавал `DesktopAcrylicController` на Win10** — ветка
`if (!WindowsOsHelper.IsWindows11OrGreater())` появилась именно в `8c12d79`. Полный рецепт того
времени (он же у `LogViewer` и у root-окон) состоял из трёх частей:

| Часть | Кто | Что даёт |
|---|---|---|
| `DesktopAcrylicController` на подключённой цели | WinUI (WASDK) | сам материал: размытие + шум акрила |
| `SetHasTransparentBackground(true)` от `put_SystemBackdrop` | WinUI | остров не заливает клиент |
| accent policy SWCA | `Shared::SwcaBackdrop` | обрезка по клиенту (`0x200`), тинт, 1px-толчок |

`8c12d79` убрал первую строку, решив, что она «в Fallback заливает окно». Диагноз был
поставлен по симптому (`accent=none err=87`) и оказался неверным: GWCA на 18363 не
отдаёт accent policy **в принципе**, поэтому `accent=none err=87` виден и при полностью
рабочем акриле. Заодно выяснилось, что прежний `IsWin10AcrylicPrimed` — самоаттестация:
`SwcaBackdrop` вставляет hwnd в `g_win10AcrylicPrimed` **до** вызова SWCA и при отказе GWCA
возвращает `true`, так что `primed=1` ничего не подтверждает.

Вторая строка оказалась решающей: `OwnsMaterial` считался как `!hasAccent || state in 1..5`,
то есть при `err=87` материал считался «своим» **всегда**, и `RootGrid.Background`
снимался независимо от того, нарисовал ли кто-нибудь материал.

#### Почему дефект читался как «только светлая тема»

Ровный тинт `#FFFFFF` α 0.22 над светлыми обоями неотличим от сплошной светлой плиты.
Тёмный тинт `#2B2B2B` α 0.75 даёт «матовое стекло на глаз» — похоже на акрил, хотя это
тоже просто заливка. Отсюда весь перебор альфы в §7.3–7.9: он боролся с плотностью
тинта, а материала под ним не было ни в одной теме.

#### Что сделано

| Правка | Файл | Зачем |
|---|---|---|
| На Win10 контроллер снова создаётся; `win10: controller (mode=…) + swca accent` | `Services/GlassWindowBackdrop.cs` | вернуть материал; SWCA остаётся обвязкой (тинт/обрезка) |
| «Системный» на Win10 → ранний выход без контроллера (`win10: system mode -> no controller`) | там же | иначе «Системный» снова стал бы акрилом |
| `TryApplyMode`/`ReapplyMaterial` работают и на Win10 | там же | контроллер надо пересобирать при смене режима/темы/политики ОС |
| `HasLiveController` — единственный источник правды для `OwnsMaterial` | `Services/Win10SwcaBackdropService.cs` | прозрачный корень только под живой материал, иначе — сплошной фон (нет «дырки» в desktop) |
| `SyncRootBackground`/`AttachStartupBackdrop` смотрят на `HasLiveController` | `Services/WindowBackdropService.cs` | фон снимается под материалом, а не «по вере» в accent |
| Переприменение по смене темы/акцента | `MainWindow.xaml.cs` | `FallbackColor` контроллера иначе остаётся от прошлой темы |
| `raw=skip(controller)` | `Services/WindowBackdropDiagnostics.cs` | эталон больше не перебивает живой контроллер на 8 с |

#### Новое измерение: пиксели вместо самоаттестации (`pix=`)

Три прежних признака оказались косвенными (`primed=`, `accent=none err=87`, `bg=null`).
Добавлен четвёртый, который ничего не спрашивает у DWM:

```
pix=win(c=… lv=… a=… l=…) screen(c=… lv=… a=… l=…)
```

`GlassSettings_MeasureWindowPixels(hwnd, fromScreen)` снимает окно `PrintWindow(PW_RENDERFULLCONTENT)`
и, отдельно, экран в прямоугольнике клиента (`BitBlt`), затем считает по пятну 24×14 в центре:
`c` — разброс яркости (p90-p10), `lv` — число уровней яркости (1..16), `a` — средняя альфа,
`l` — средняя яркость. Плоская заливка даёт `c≈0`; работающее размытие над `verdict=varied`
обоями — `c` заметно больше нуля. Значение попадает в `backdrop:revealed`/`backdrop:shell-frame`.

#### Как проверять

1. Светлая тема, «Акрил»: `pix=win(c=… )` с `c` заметно > 0, на экране видно размытые обои.
2. Переключить «Размытие» — картинка обязана измениться (это и было главным дефектом).
3. «Системный» — `bg=solid:#FFF3F3F3`, акрила нет.
4. Тёмная тема — плотность прежняя (тинт α 0.75), но под ним видно размытие, а не заливку.
5. Э4-регресс: 19045/17763/Win11, maximize/restore.

---

### 7.12. UPD: канал `WCA_ACCENT_POLICY` один — контроллер и SWCA не могут владеть им вместе (Э1-AC11)

> **Диагноз конфликта верен; таблица разделённого владения ниже отменена §7.13.** На 18363
> `DesktopAcrylicController` не стал рабочим владельцем даже в режиме «Акрил». Итоговая схема:
> один native-владелец для ET4/ET3/ET0, а WinUI-объект — только прозрачный host.

Журнал `LogViewer-7.txt` (18363) после §7.11. В файле комментарий пользователя:

> Переключение типов в светлой теме, затем переключение темы на тёмную и снова переключение
> типов — в тёмной теме сохранился непрозрачный фон, **в моменте переключения появляется
> акриловый кадр, затем перекрывается непрозрачным**.

Это описание точное, и лог его подтверждает двумя независимыми способами.

#### 1. В кадре не обои, а `FallbackColor` контроллера

```
+5990ms  backdrop:revealed   theme=light  pix=(controller) win(c=10 lv=2 a=255 l=73)
+6736ms  backdrop:shell-frame theme=light pix=(controller) win(c=22 lv=2 a=255 l=225) screen(l=217)
+11137ms backdrop:shell-frame theme=dark  pix=(controller) win(c=18 lv=2 a=255 l=47) screen(l=53)
```

`a=255` — окно полностью непрозрачно, `lv=2` — в кадре две ступени яркости (плоская заливка).
Средняя яркость совпадает с `FallbackColor` из `ApplyThemeColors`:

| Тема | `FallbackColor` | luma | `pix` l |
|---|---|---|---|
| светлая | `#F3F3F3` | 243 | **225** (с учётом тинта контроллера) |
| тёмная | `#202020` | 32 | **47** |

При `wall=contrast=78 verdict=varied` (обои контрастные) в кадре обязано быть размытие. Его нет:
контроллер отдаёт непрозрачный fallback.

#### 2. Причина — конфликт за один канал

План §2 п.4: на Win10 WinAppSDK держит host backdrop окна через
`SetWindowCompositionAttribute(hwnd, WCA_ACCENT_POLICY=19, …)`, а «выключает» его через
`ACCENT_DISABLED`. Наш `Shared::SwcaBackdrop` пишет **тот же** атрибут 19. Значит:

```
+127191ms  backdrop:mode=Blur acrylic          ← КОНТРОЛЛЕР переподключил материал
+127274ms  win10-swca:apply et=3 …             ← через 83 мс наш SWCA затёр его
```

Контроллер видит, что host backdrop снят → переходит в `Fallback` → рисует `FallbackColor`.
«Акриловый кадр в моменте переключения» — это те ~83 мс (и кадр пересоздания цели), пока
контроллер ещё активен и наш accent его не перебил.

То же объясняет и почему в §7.11 «стало хуже в тёмной»: до §7.11 контроллера не было вовсе,
и сломанный (плоский) вид был одинаков в обеих темах; теперь контроллер появляется, но
тут же глушится нашим accent — в тёмной теме это заметнее, потому что там ждали акрил.

#### 3. Разделение владения каналом

| Режим (Win10) | Материал | `WCA 19` пишет | `pix=(owner)` |
|---|---|---|---|
| «Акрил» | `DesktopAcrylicController` | **только WinAppSDK** | `pix=(controller)` |
| «Размытие» | легаси `ACCENT_ENABLE_BLURBEHIND` | только `SwcaBackdrop` | `pix=(accent)` |
| «Системный» | нет | никто (`ACCENT_DISABLED` один раз, до снятия контроллера) | `pix=(accent)` |

Правки:

| Правка | Файл |
|---|---|
| При живом контроллере `ApplyNow` не вызывает SWCA вообще — `win10-swca:controller-owns accent=untouched` | `Win10SwcaBackdropService.cs` |
| «Размытие» на Win10 идёт **без** контроллера: `win10: blur mode -> accent only, no controller` | `GlassWindowBackdrop.cs` |
| Плотность «Акрила» переехала в `TintColor/TintOpacity` контроллера (accent больше не красит) | `GlassWindowBackdrop.cs` (`ApplyThemeColors`) |
| `ReapplyMaterial` не пересоздаёт живой контроллер (была пачка `backdrop:reapply`) | `GlassWindowBackdrop.cs` |
| `pix=(controller\|accent)` — чей сейчас канал | `WindowBackdropDiagnostics.cs` |

#### Как проверять

1. «Акрил», светлая и тёмная: `pix=(controller)`, `c` заметно > 0, `lv` >= 3, `a` < 255.
   Картинка — размытые обои, а не плита.
2. «Размытие»: `pix=(accent)`, картинка **отличается** от акрила (легаси-блюр без шума).
3. «Системный»: `bg=solid:#FFF3F3F3`, `pix` — плоская заливка, это ожидаемо.
4. В тёмной теме после переключения темы акрил остаётся (нет «акрилового кадра на мгновение»).

Если `pix=(controller)`, но `a=255` и `lv=2` — значит контроллер сам в `Fallback` не из-за нас:
тогда смотреть политику ОС (эффекты прозрачности, RDP, драйвер), а не код.

---

### 7.13. `LogViewer-8`: один native-владелец ET4/ET3/ET0 и атомарная тема (Э1-AC12)

Снимки и журнал после разделения владельцев из §7.12 показали два независимых дефекта:

```text
backdrop:splash-active | owner=WinUiController acrylicState=Fallback inputActive=1
backdrop:mode=Acrylic  | owner=WinUiController acrylicState=Fallback inputActive=1
win10-swca:write reason=blur et=3 set=ok state=3 ... owner=NativeBlur
backdrop:mode=System   | configTheme=Dark bg=solid:#FFF3F3F3
```

1. Контроллер не конфликтует с ручным SWCA в режиме «Акрил», но всё равно остаётся в
   `Fallback`. Следовательно, считать факт `AddSystemBackdropTarget=true` живым материалом нельзя.
2. Native ET3 реально виден на снимках в обеих темах. Проверяемый контракт записи (`set=ok`,
   `state=3`, успешный clip) работает.
3. «Системный» после runtime-смены темы брал объект `Brush` из словаря стартовой темы: тема уже
   Dark, а фон всё ещё светлый `#F3F3F3`. Это не дефект DWM.
4. Заставка всегда запускалась через временный Acrylic-контроллер, даже если в реестре сохранён
   Blur, поэтому первый кадр и shell имели разных владельцев.

Итоговая модель на Windows 10 теперь одна и проверяемая:

| Режим | Владелец `WCA_ACCENT_POLICY` | Запись | Фон корня |
|---|---|---|---|
| «Акрил» | `Win10SwcaBackdropService` | ET4 / `ACCENT_ENABLE_ACRYLICBLURBEHIND` | `null` только при `WindowBackdropWriteResult.IsApplied` |
| «Размытие» | тот же сервис | ET3 / `ACCENT_ENABLE_BLURBEHIND` | то же |
| «Системный» | тот же сервис снимает прежний accent | ET0 / `ACCENT_DISABLED` | явный `#F3F3F3` или `#202020` |

`GlassWindowBackdrop` на Win10 не создаёт `DesktopAcrylicController`. Он нужен только для
подключённой composition target и прозрачности XAML-island. Поэтому один атрибут 19 больше не
делят два механизма, `FallbackColor` контроллера не может перекрыть материал, а ET3 ↔ ET4 —
настоящая смена `AccentState`, а не смена имени режима.

Нативный экспорт допускает только ET0/ET3/ET4, проверяет build, HWND, PID и UI-поток и возвращает
`WindowBackdropWriteResult`. Перед записью он выполняет тот же chrome-preamble, что эталонный
`LogViewer`: снимает старый DWM blur/frame, затем вызывает `SetWindowBackdrop`. Win11 отсекается
до записи и не затронут.

Дополнительные согласования:

- `ApplySplash` берёт сохранённый `WindowBackdrop` сразу в `Attach`, поэтому заставка показывает
  выбранный ET3/ET4, а не временный fallback-контроллер;
- ключ идемпотентности включает `EffectType|Tint|size|DPI|maximized`; после собственного SWCA
  действует подавление 400 мс, а activation проходит через тот же dedup и не перезаписывает
  неизменившийся accent (GWCA на 18363 по-прежнему не умеет подтвердить состояние);
- solid-фон и in-app AcrylicBrush диалога создаются явно по выбранной теме, без повторного
  использования объектов Brush из словаря стартовой `Application.RequestedTheme`;
- применение `AppTheme`/backdrop ставится на следующий проход DispatcherQueue: Popup ComboBox
  успевает закрыться, а локальная запись и RegNotify схлопываются в один атомарный проход;
- tooltip больше не меняет `Popup.ShouldConstrainToRootBounds` после открытия (повторный E_FAIL из
  `LogViewer-8`); штатное ограничение сохраняется, а `DesktopAcrylicBackdrop` устанавливается;
- light tint остаётся `0x38FFFFFF` (α 0.22), dark — `0xBF2B2B2B` (α 0.75);
- название UI остаётся строго «Системный» / “System”.

Ожидаемые строки следующего прогона:

```text
win10-swca:write reason=acrylic et=4 set=ok setErr=0 state=4 ... owner=NativeAcrylic bg=null
win10-swca:write reason=blur     et=3 set=ok setErr=0 state=3 ... owner=NativeBlur bg=null
win10-swca:write reason=system   et=0 set=ok setErr=0 state=0 ... owner=None bg=solid:#FF202020
```

`read=unavailable(87)` на 18363 остаётся ожидаемым: источником истины является результат самой
записи, а не неподдерживаемое чтение GWCA.

### 7.14. Постоянная диагностика темы GlassSettings

`GlassSettings-diagnostics.log` создаётся на рабочем столе и открывается с `FileMode.Append`:
новый запуск добавляет сессию, не стирая предыдущие. Запись идёт через фоновую single-reader
очередь, чтобы файловый I/O сам не менял тайминг UI при переключении темы. Вывод работает в Debug и Release. В начале
сессии записываются версия/архитектура, `AppsUseLightTheme`, `SystemUsesLightTheme`, выбранный
`AppTheme` самого GS, вычисленная тема, `Application.RequestedTheme`, backdrop и прозрачность.

Runtime-переключение темы из панели GS помечается отдельно от применения `.theme`:

- `settings-ui: selection` / `registry-written` — сам выбор Light/Dark/System и состояние ComboBox;
- `Preferences request/coalesced/apply` — очередь DispatcherQueue и схлопывание RegNotify;
- `apply-mode`, `preferences:*` — `RequestedTheme`/`ActualTheme` корня и порядок chrome/backdrop;
- `root-actual-theme-changed`, `nav-actual-theme-changed`, `hosted-dialog-theme` — фактические события;
- `theme:transition:*:frame` и `:settled` — первый кадр и снимок через 500 мс, включая фон корня,
  кисть диалога, busy overlay, открытый Popup, surface alpha, opaque/pixel/backdrop-зонды;
- исключения XAML/Task и фазы startup/shutdown также пишутся в тот же файл.

### 7.15. Прогон 18363: белая composition-поверхность и недетерминированный первый кадр

Постоянный лог и снимок `баг1.jpg` отделили успешную запись SWCA от реально видимого кадра:

- native-вызовы ET3/ET4 возвращали `set=ok`, но первый shell-кадр оставался почти однотонным
  (`screen levels=2` при `wall levels=10–12`);
- при Light→Dark корень, NavView и диалог уже имели `ActualTheme=Dark`, `bg=null`, однако весь
  XAML-island оставался белым. `Application.RequestedTheme` при этом закономерно оставался темой
  старта: WinUI не разрешает безопасно менять его после создания окна;
- SWCA был применён под заставкой, а раскрытие уже собранного shell не подтверждало accent:
  ключ идемпотентности считал `effect|tint|size|DPI` неизменившимся;
- `WM_SETTINGCHANGE` отдельно запускал native reapply между registry-записями системной темы и
  мог поставить светлый tint под ещё тёмный XAML;
- pixel probe пропускал именно кадры с открытым dialog/busy overlay как `pix=skip(overlay)`.

Исправленная схема:

1. На Win10 `GlassWindowBackdrop` явно назначает target кисть **transparent black** из
   `Windows.UI.Composition.Compositor`. Для него создаётся и удерживается
   `Windows.System.DispatcherQueueController`. Пустой callback больше не оставляет неявную белую
   поверхность стартовой application-theme; transparent white не используется из-за
   непредумноженных RGB-каналов.
2. Host подключается до `Activate()` даже при сохранённом `System`: opaque root даёт solid, зато
   System→Blur/Acrylic не создаёт composition target посреди кадра.
3. Перед скрытием заставки выполняется один принудительный SWCA write для уже собранного shell.
   Обычные activation/reapply остаются идемпотентными.
4. `SystemBackdropConfiguration.Theme` синхронизируется с вычисленной темой GS в том же проходе,
   что root/backdrop. `Application.RequestedTheme` по-прежнему меняется только до первого окна.
5. SWCA-сервис больше не обрабатывает `WM_SETTINGCHANGE` параллельно: theme/accent/transparency
   дебаунсит `DesktopEnvironmentWatcher`, который сначала синхронизирует XAML-тему.
6. Повторный RegNotify с уже применённым снимком `theme|backdrop|overlay` пишет
   `apply:skip-duplicate`, но не запускает второй refresh.
7. Pixel probe измеряет итоговый кадр и при overlay (`overlay=1`), а native VEH best-effort
   добавляет в этот же append-log одну строку `[NativeFault]` с exception code/address для AV,
   illegal instruction, heap corruption и `0xC0000409`, которые проходят через vectored handler.

Ожидаемые новые маркеры:

```text
native-fault-diagnostics=installed
backdrop:win10-host-brush=transparent-black
host=connected brush=transparent-black ... configTheme=Dark
pix=(NativeBlur,overlay=1,splash=0) win(...) screen(...)
apply:skip-duplicate ... snapshot=theme=Dark;backdrop=Blur;overlay=AcrylicChrome
```

### 7.16. Прогон 18363 после AC14: полнооконная Light-штора и слишком поздняя application-theme

Второй append-log подтвердил transparent-black host, native owner и успешные ET3/ET4 writes.
Native faults нет, все четыре процесса имеют штатный `Session END`. Новый решающий признак:

- Dark Acrylic/Blur видимы при тех же native-параметрах;
- в проблемных Light/System→Light кадрах `dialogVisible=1`, `busyVisible=1`, `overlay=1`, а итоговый
  кадр почти сплошной белый (`l=249/250`);
- полнооконный `WindowBusyOverlayFill` был `AcrylicBrush`. На прозрачном Win10 composition host
  его Light fallback закрывал desktop SWCA белой XAML-поверхностью;
- при старте с сохранённой темой, отличной от системной, поздняя запись
  `Application.RequestedTheme` из `OnLaunched` стабильно падала с `0x80131515`. Поэтому splash
  строился из ресурсов системной темы даже при правильно выбранном native tint.

Исправление AC15:

1. На Win10 busy overlay сохраняет прежний цвет/альфу chrome, но использует полупрозрачный
   `SolidColorBrush`, а не полнооконный in-app AcrylicBrush. Он больше не создаёт собственный
   белый composition fallback поверх ET3/ET4. Win11 сохраняет прежний brush path.
2. `Application.RequestedTheme` устанавливается в конструкторе `App` **до** `InitializeComponent`;
   `OnLaunched` теперь только проверяет и логирует `preInitialize=...`, без запрещённой повторной
   записи.
3. Сохранённый Win10 ET ставится на скрытый HWND до `Activate()`, затем один раз принудительно
   подтверждается на уже видимом окне. Это убирает окно между первым DWM-кадром и прежним
   `ApplySplash` после показа.
4. `backdrop:splash-frame` теперь содержит pixel probe. После закрытия busy overlay отдельно
   пишутся чистые `backdrop:overlay-hidden:frame` и `:settled` с `overlay=0`.

### 7.17. Прогон AC15: hidden SWCA prime без видимого DWM commit и reentrant dialog

Третий лог снял две неопределённости:

- splash в Light — строго белый (`c=0 lv=1 l=255`), в Dark — строго чёрный
  (`c=0 lv=1 l=0/14`), хотя owner/host/write корректны. Значит первый кадр содержит theme-clear
  XAML-root, а не desktop backdrop;
- SWCA сначала записывается на скрытый HWND. Эта запись заполняет state/tint/prime-кэш, но
  `KickWin10AcrylicWindowSize` закономерно пропускает скрытое окно. Повтор после `Activate()`
  видит те же state/tint и уже не делает size commit. Для ET3 смена одного tint вообще не
  входила в существующие условия kick. Поэтому Light-переход сначала сохранял рабочий тёмный
  кадр, а через 500 мс становился белым; смена визуального стиля Windows пересоздавала DWM
  поверхность и случайно возвращала эффект;
- PID 8680 зарегистрировал четыре `app-settings-dialog: opening`, но один `closed`. Повторный
  top-level диалог перезаписывал `_hostedDialogTcs` и четыре раза делал overlay Push. После
  единственного Pop оставалась hit-test штора — точная причина «окно зависло, кнопки не нажимаются».

Схема AC16:

1. Для собственного HWND GlassSettings добавлен отдельный opt-in native commit уже записанного
   ET3/ET4: 1px `SetWindowPos`, `DwmFlush`, возврат размера. Root-окна платформы его не вызывают.
   Splash делает commit после `Activate()`, а каждый реальный UI-переход theme/backdrop — после
   SWCA write. Dedup по-прежнему отсекает неизменившиеся reapply.
2. `StartupSplash` больше не имеет полнооконной `Background`-кисти: остаются только icon/fallback,
   а первый видимый DWM commit уже записанного ET3/ET4 выполняется сразу после `Activate()`.
   В строку SWCA добавлено поле `commit=` (`ok(flush)`, `ok(flush,dedup)` или `fail`).
3. Одновременно допускается только один top-level hosted dialog; повторное открытие App Settings
   получает `duplicate ignored`, не меняет TCS и не увеличивает overlay depth.

### 7.18. Прогон AC16: commit до XAML frame недостаточен, Light root повторно закрывает accent

Четвёртый лог подтвердил, что native API работает (`commit=ok(flush)` на старте и каждом
UI-переходе), а dialog guard устранил зависание: открытия/закрытия сбалансированы, после каждого
close есть `backdrop:overlay-hidden:*` с `overlay=0`. Но Light остаётся нестабильным:

- оба Light startup (PID 11064/1744) после успешного visible commit дают однотонный splash
  `c=0 lv=1 l=255`; shell и ET3/ET4 затем показываются без ожидаемого материала;
- commit shell выполнялся **до** `WindowBlurSourceHost.Opacity=1` и скрытия splash. Аналогично,
  theme commit выполнялся до следующего XAML frame. WinUI после этого представлял новую Light
  content-surface и тем самым делал успешную SWCA запись визуально неактуальной;
- поздняя запись из `Refresh` при системной смене темы имела `commit=n/a`. Именно внешний DWM
  theme transaction после неё случайно пересобирал material, поэтому пункт 7 визуально работал,
  а идентичный Light restart — нет;
- `RootGrid.Background=null` не гарантирует прозрачный корневой visual: WinUI имеет право очистить
  пустую content-surface цветом Application/Root theme. Для Light это наблюдаемый белый кадр;
- дефект caption на снимке имеет точную managed-причину: `AppWindowTitleBar.PreferredTheme`
  вернул `0x88980801 DCOMPOSITION_ERROR_SURFACE_BEING_RENDERED`. Кэш записывался **до** setter,
  поэтому последующие события считали цвета уже применёнными и не повторяли операцию.

Схема AC17:

1. Активный Win10 material задаёт `RootGrid.Background` явной premultiplied transparent-black
   кистью (`#00000000`) вместо `null`; solid остаётся только для System/policy fallback.
2. После фактического `Rendered` splash, shell, новой Root/desktop theme и закрытия overlay
   выполняется coalesced dispatcher reassert: ET3/ET4 write → targeted size commit. DWM/SetWindowPos
   не вызываются внутри render callback. Любая другая реальная visible ET3/ET4 write также
   commit-ится; AccentKey-dedup не допускает flush на неизменившихся reapply.
3. Native commit теперь ждёт DWM и после возврата исходного размера, а не только между grow и
   restore: `ok(flush)` означает, что compositor представил финальный размер.
4. Caption cache публикуется только после успешной записи всех AppWindowTitleBar colors. После
   `DCOMPOSITION_ERROR_SURFACE_BEING_RENDERED` post-frame callback повторяет применение.

В PID 11064 также есть одиночный `XAML unhandled exception: 0x80004005` без stack перед ручным
перезапуском. Данных для привязки к конкретному действию недостаточно; следующий прогон должен
показать, исчез ли он вместе с ошибкой TitleBar surface transaction.

#### 7.19. Результат AC17 и схема AC18: стандартный SWCA recipe вместо root-private flags

Пятый лог (`GlassSettings-diagnostics-5.log`, Win10 18363) отделил исправный Dark path от
неисправного Light path:

- Dark startup/splash/shell и ET3/ET4 стабильно показывают материал;
- Light startup и runtime ET3/ET4 после `bg=#00000000`, post-frame записи и
  `commit=ok(flush)` остаются почти сплошными белыми (`l=254..255`);
- при системном Light→Dark `AppWindowTitleBar.PreferredTheme` четыре раза подряд возвращает
  `0x88980801 DCOMPOSITION_ERROR_SURFACE_BEING_RENDERED`, после чего зарегистрирован XAML
  unhandled `0x80004005`;
- тем самым AC17 опроверг гипотезу «не хватает ещё одной одинаковой post-frame записи/flush».

AC18 меняет именно отличающиеся Light recipe/surface, не повторяя тот же commit:

1. GlassSettings больше не вызывает root-ориентированный `SetWindowBackdrop`, который добавлял
   private `ACCENT_ENABLE_BLUR_RECT (0x200)` и `DwmpUpdateAccentBlurRect`. Собственный native entry
   пишет минимальный `WCA_ACCENT_POLICY`: ET3 `flags=2`; ET4 Dark `flags=0`; ET4 Light `flags=2`.
   Фактические `state/flags/tint` по-прежнему возвращаются в managed diagnostics.
2. Light `RootGrid` получает premultiplied black с минимальной alpha (`#01000000`), чтобы WinUI/DComp
   не мог оптимизировать полностью нулевую surface. Проверенный Dark path сохраняет `#00000000`.
3. Бесполезные post-frame SWCA writes/size-kicks удалены. Post-frame callback теперь только снимает
   root/pixel probe (`backdrop:scene-frame-probe`) и не выполняет DWM/AppWindow setter-ы.
4. На Win10 все `AppWindowTitleBar` color/theme setter-ы пропускаются: caption ведут DWM immersive
   dark mode и тематический XAML `TitleBar`. Win11 path с `PreferredTheme` и цветами не изменён.
5. Для x86 явно экспортирован уже существующий targeted commit entry (`...@8`).

Ожидаемый короткий прогон AC18: Light startup должен логировать `bg=solid:#01000000`, ET4
`flags=0x2`, затем varied splash/shell pixels; переключение Acrylic↔Blur должно давать ET4/ET3
`flags=0x2`. При Windows Light→Dark должны быть `titlebar-colors: skipped-win10-safe` и Dark ET4
`flags=0x0`, без `SURFACE_BEING_RENDERED`/XAML unhandled.

#### 7.20. Результат AC18 и корректировка AC19

Шестой лог и `баг-3.jpg` показали, что AC18 — регрессия, а не исправление:

- Light root `#01000000` и прямые ET3/ET4 `flags=0x2` не дали материал: после закрытия
  settings overlay кадр стабильно оставался `l=254`;
- startup Dark/Blur потерял material на заставке (`splash-frame l=0`), хотя shell после
  следующей записи снова показывал эффект;
- вокруг client area появились прозрачные полосы resize frame («уши») слева, справа и снизу;
- положительный результат один: после полного запрета Win10 TitleBar setter-ов нет
  `SURFACE_BEING_RENDERED`, XAML unhandled и аварийного завершения.

AC19 сначала возвращает известный исправный Dark/frame baseline, затем переносит Light experiment
на фактическую composition-surface:

1. Возвращён GlassShared recipe с `ACCENT_ENABLE_BLUR_RECT (0x200)` и client clip, поэтому ET3 снова
   пишет `flags=0x202`, ET4 — `flags=0x200`; прямой flags=0/2 path удалён.
2. Возвращены `#00000000` XAML root, финальный DWM flush после restore и ровно один
   `splash-frame-reassert`. Общие post-frame writes после theme/overlay по-прежнему не выполняются.
3. Минимальная Light alpha теперь ставится не на `RootGrid`, а на реальный
   `ICompositionSupportsSystemBackdrop.SystemBackdrop` brush: Light
   `brush=transparent-black-a01`, Dark `...-a00`. Это контролируемая проверка поверхности, которую
   AC18 фактически не менял.
4. На Win10 `PreferredTheme` по-прежнему никогда не вызывается. Только color setter-ы выполняются
   одним coalesced вызовом через 350 мс после theme transaction; это должно вернуть заливку
   non-client frame без опасного setter-а, который давал `0x88980801`.

Ожидаемый прогон AC19: без «ушей»; Dark splash снова с material; Light строки содержат
`brush=transparent-black-a01`, `bg=#00000000`, ET4 `flags=0x200`/ET3 `flags=0x202`; caption —
`preferred=skipped-win10(...)`, без `PreferredTheme` exception.

#### 7.21. Результат AC19 и AC20: DWM transparency handshake для Light

Седьмой лог подтвердил восстановление baseline и сузил Light-причину:

- Dark Blur/Acrylic снова работают; Dark startup splash имеет varied material pixels (`l=60`);
- все 14 native writes имеют client clip `0x00000000`, «уши» больше не воспроизведены;
- отложенные Win10 titlebar colors проходят с `preferred=skipped-win10(...)`; нет
  `SURFACE_BEING_RENDERED`, XAML unhandled или native fault;
- Light host alpha=1 не помог: Acrylic/Blur после обычного Light XAML frame возвращаются к
  `l=254`; Windows Dark включает material, возврат Windows Light снова его выключает;
- при Light restart сразу после shell reveal material кратко присутствует (`screen l=75`), но
  следующая Light composition-сцена/overlay снова представляет белую redirection surface.
  Значит SWCA, clip и размер исправны; теряется alpha-aware режим WinUI HWND surface.

AC20 заменяет бесполезный host alpha=1 на стандартный WinUI 3 transparency handshake:

1. `SystemBackdrop` brush снова всегда точный transparent black (`a00`).
2. После успешной Light ET3/ET4 записи native включает `DwmEnableBlurBehindWindow` с крошечным
   регионом `(-2,-2)-(-1,-1)` вне client area. Видимого legacy blur этот регион не рисует, но
   переводит redirection surface в alpha-aware DWM composition; материал продолжает задавать SWCA.
3. Для Dark и ET0 handshake выключается, поэтому проверенный Dark path и solid fallback не меняются.
4. Результат HRESULT диагностируется в каждой записи как `dwmBlur=on(0x00000000)` или
   `off(0x00000000)`. Это не повтор отвергнутого WM_ERASEBKGND/PatBlt: GDI paint path не меняется.

Такой порядок соответствует прозрачным WinUI 3 backdrop implementations WinUIEx/Starward:
transparent composition brush + `DwmEnableBlurBehindWindow` с off-client blur region.

#### 7.22. Результат AC20 и AC21: разделение composition theme и UI theme

Восьмой лог опроверг AC20 как исправление Light:

- все 9 ET3/ET4 writes успешны, имеют `clip=0x00000000` и
  `dwmBlur=on(0x00000000)`; native fault, XAML unhandled и crash отсутствуют;
- Light startup splash всё равно полностью белый (`l=255`);
- после shell reveal материал кратко виден (`win l=73`, `screen l=75`), но после
  Blur→Acrylic и закрытия overlay поверхность снова почти белая (`win l=254`, `screen l=239`);
- значит off-client DWM handshake успешен, но не меняет семантику следующего Light XAML/DComp
  present. Повторять его или добавлять очередной SWCA reassert бессмысленно.

AC21 меняет не SWCA, а место применения визуальной темы:

1. `RootGrid` остаётся единственным внешним XAML/composition root и на Win10 принудительно имеет
   `RequestedTheme=Dark`. Именно этот проверенный Dark host path на 18363 сохраняет прозрачную
   redirection surface.
2. Новый вложенный `ThemeSceneRoot` получает реальную настройку GlassSettings — Light, Dark или
   System — и передаёт её всему UI. Поэтому светлые controls/resources остаются светлыми, хотя
   composition root больше не переходит в проблемный Light host mode.
3. Theme-change subscriptions, refresh и transition diagnostics переведены на
   `ThemeSceneRoot`; SWCA tint по-прежнему вычисляется из настройки темы, а не из Dark host root.
4. В диагностику добавлены обе пары `compositionRequested/Actual` и `sceneRequested/Actual`.
   На успешном Light прогоне ожидаются `compositionActual=Dark`, `sceneActual=Light` и видимый
   material на splash, после overlay и после ET3↔ET4.
5. Не давший результата AC20 DWM handshake удалён. Client clip и `flags=0x200/0x202` остаются,
   поэтому исправление AC19 против боковых/нижних «ушей» не меняется. Win11 продолжает использовать
   прежний единый `RootGrid` theme path.

#### 7.23. Результат AC21 и AC22–AC23: плотность Light Blur и hosted-dialog

Девятый лог и визуальная приёмка подтвердили AC21:

- Light Acrylic и Blur теперь видны; переключение visual styles отрабатывает корректно;
- во всех снимках внешний host остаётся `compositionActual=Dark`, а UI следует настройке через
  `sceneActual=Light/Dark`;
- 18 native writes успешны, все имеют `clip=0x00000000`; исключений, native fault,
  `SURFACE_BEING_RENDERED` и зависания нет;
- после закрытия overlay Light Blur сохраняет varied scene (`levels=5/8`, `l=150` в финальном
  прогоне), а Dark Blur остаётся рабочим (`l=62`);
- hosted-dialog действительно использует непрозрачный fallback:
  `dialogBg=acrylic:tint=#FFFCFCFC opacity=0 fallback=#FFF9F9F9` в Light и аналогичный
  `#FF2C2C2C` в Dark.

AC22 — только визуальная доводка поверх принятого AC21:

1. Light Acrylic сохраняет tint `0x38FFFFFF` (alpha 0.22), а Light Blur получает отдельный
   `0x52FFFFFF` (alpha 0.32). Dark не меняется: `0xBF2B2B2B` для обоих эффектов.
2. На Win10 фон `HostedDialogSurface` больше не использует fallback `AcrylicBrush`.
   Вместо него задаётся полупрозрачный solid из общей chrome palette: Light `#AFFCFCFC`,
   Dark `#8C383838`. Штора под диалогом и border/shadow сохраняются.
3. На Win11 hosted-dialog по-прежнему использует штатный in-app acrylic; остальные потребители
   `ApplyAcrylicInAppChromeBackground` (например, tree pane) не меняются.

После первого визуального запроса AC22 обе поверхности потребовали дополнительной плотности. AC23:

- увеличивает только Light Blur с `0x52FFFFFF` (alpha 0.32) до `0x66FFFFFF` (alpha 0.40);
  Light Acrylic и оба Dark tint не меняются;
- повышает Win10 hosted-dialog до Light `#CCFCFCFC` (alpha 0.80) и Dark `#B3383838`
  (alpha 0.70), сохраняя фон полупрозрачным;
- не меняет busy overlay, border/shadow диалога и Win11 acrylic path.

#### 7.24. Результат AC23 и AC24: startup erase и реальный Light Blur tint

Десятый лог содержит последовательные прогоны AC22 (`tint=0x52FFFFFF`, dialog `#AFFCFCFC`)
и AC23 (`tint=0x66FFFFFF`, dialog `#CCFCFCFC`). Он подтвердил:

- все 12 native writes успешны с `clip=0x00000000`, исключений и fault markers нет;
- несмотря на изменение ET3 alpha с 0.32 до 0.40, shell probe до/после остался практически тем же
  (`win l=73`, два уровня). На Win10 18363 alpha `GradientColor` у ET3 не даёт управляемой
  визуальной плотности;
- внешний composition root остаётся Dark, поэтому до первого sampled XAML present WinUI успевает
  показать чёрную `WM_ERASEBKGND`-заливку. Первый диагностический splash-frame уже светлый
  (`l=189`) и этот короткий pre-present card в pixel probe не попадает;
- AC23 dialog применился как `dialogBg=solid:#CCFCFCFC`, но по визуальной оценке требует ещё
  небольшой плотности.

AC24 устраняет каждую причину отдельно:

1. HWND-subclass устанавливается до `Activate()`. Только в startup gap он обрабатывает
   `WM_ERASEBKGND` цветом реальной UI-темы (`#F3F3F3` Light / `#202020` Dark); после reveal
   этот paint path выключен. Dark composition root и рабочий AC21 path не меняются.
2. Light Blur получает реальный XAML scene tint `#33FFFFFF` поверх ET3. Он включается только для
   Win10 + Light + Blur и снимается для Acrylic, System и Dark, поэтому изменение теперь не зависит
   от игнорируемой ET3 alpha.
3. Hosted-dialog уплотнён ещё немного: Light `#D9FCFCFC` (0.85), Dark `#C0383838` (0.75).
4. Диагностика пишет `startupErase=light/dark` в native write и `sceneBg=#33FFFFFF` в theme trace.

#### 7.25. Результат AC24 и AC25: откат GDI/XAML surfaces, tint через host brush

Одиннадцатый лог подтвердил, что AC24 — регрессия:

- startup paint сработал (`startupErase=light`), но оба запуска дали полностью белый splash
  (`win/screen l=255`), а эффект не удержался до обычной сцены;
- Light Blur действительно имел `sceneBg=solid:#33FFFFFF`, однако после overlay снова становился
  почти сплошным (`l=247–253`). Ненулевая XAML background surface повторяет уже известную проблему
  AC18 и перекрывает SWCA вместо безопасного tint;
- эффект становился заметен только после Blur↔Acrylic, когда scene background снимался и выполнялась
  новая native запись;
- при этом все 12 SWCA writes и client clips успешны, crash/fault markers отсутствуют — проблема
  целиком в двух добавленных поверхностях AC24.

AC25 возвращает проверенный lifecycle AC21/AC23 и переносит tint в правильный composition channel:

1. Ранний HWND-subclass и обработка `WM_ERASEBKGND` полностью удалены; подкласс и reapply-события
   снова включаются только после shell reveal.
2. `ThemeSceneRoot.Background` снова всегда `null`; Light Blur больше не создаёт XAML surface.
3. Только для Win10 + Light + Blur composition-кисть
   `ICompositionSupportsSystemBackdrop.SystemBackdrop` получает `#33FFFFFF`. Для Acrylic, System
   и Dark она остаётся `#00000000`. Это tint backdrop-host, а не слой поверх XAML/SWCA.
4. Dialog alpha AC24 (`#D9FCFCFC` Light / `#C0383838` Dark) сохраняется.

#### 7.26. Startup SWCA только до показа, с чёрным исходным фоном (AC26)

Startup-порядок зафиксирован явно, без попыток догонять первый кадр после показа:

1. После подключения composition host, но пока HWND скрыт, `RootGrid.Background` синхронно
   устанавливается в непрозрачный чёрный `#FF000000`. Это обязательное состояние **до** native
   SWCA write; Light/Dark UI theme и Light Blur host tint при этом не меняются.
2. На том же UI thread выполняется единственный startup ET3/ET4 write. Только после его успешного
   завершения `SetOwner` переводит root в transparent black `#00000000`; при отказе material
   остаётся штатный solid fallback, а не прозрачная «дырка».
3. Затем вызывается `Activate()`. Первый `ShowWindow` становится естественной первой видимой DWM
   transaction для уже установленного WCA accent policy.
4. Принудительные startup writes/commits после `Activate`, после первого `Rendered` и при reveal
   shell удалены. Hidden-prime флаг pending commit очищается намеренно, чтобы dedup не перенёс
   применение на уже отображённое окно. Runtime-смена режима/темы и reapply после готовности shell
   сохраняются.
5. Не добавляются HWND-subclass, `WM_ERASEBKGND`, GDI paint, cloak, XAML tint surface или новые
   значения alpha. Восстановленный AC25 host brush `#33FFFFFF` для Light Blur остаётся как есть.

Ожидаемый startup log:

```text
backdrop:startup-black | bg=solid:#FF000000 | ... vis=0
win10-swca:write ... set=ok ... commit=n/a ... bg=solid:#00000000 | ... vis=0
win10-swca:primed-before-show commit=initial-show ... bg=solid:#00000000 | ... vis=0
activate:begin ... visible=False
activate:end ... visible=True
```

Между `activate:end` и `splash:frame-rendered`, а также при `shell-reveal`, новых SWCA writes быть
не должно.

#### 7.27. Результат AC26 и AC27: SWCA в `WM_SHOWWINDOW`, до фактического present

Четырнадцатый лог опроверг hidden-only схему AC26:

- порядок был выполнен буквально: чёрный root на `+828 ms`, успешный ET3 write на скрытом HWND
  на `+836 ms`, затем `Activate` на `+837..864 ms`; после показа поздних writes не было;
- несмотря на `set=ok`, первый splash был чёрным (`PrintWindow l=0`), а пользователь визуально
  подтвердил отсутствие эффекта и на финальном Light shell;
- значит на 18363 один WCA write на полностью скрытом HWND сохраняет policy, но не связывает его
  с первой redirection/composition transaction. Очистка pending commit только закрепила это
  неинициализированное состояние.

AC27 сохраняет требуемый порядок «чёрный фон → SWCA → отображение», но переносит сам write в
синхронный show callback:

1. До `Activate` root становится `#FF000000`, а ранний HWND-subclass только вооружается. Никакой
   accent policy на полностью скрытом HWND больше не пишется.
2. Первый `WM_SHOWWINDOW(TRUE)` вызывается внутри `Window.Activate` синхронно (для редких builds
   запасной триггер — `WM_WINDOWPOSCHANGING + SWP_SHOWWINDOW`). До `DefSubclassProc` сервис пишет
   сохранённый ET3/ET4, после успеха переводит root в
   `#00000000`, затем отдаёт управление штатному ShowWindow. Таким образом native write уже
   находится в visibility transaction, но окно ещё не представлено пользователю.
3. Даже если `IsWindowVisible` внутри callback уже возвращает TRUE, отдельный 1px/DwmFlush commit
   подавляется: первый кадр должен завершить продолжающийся штатный ShowWindow, без второй
   транзакции и запоздалого включения.
4. Подкласс не обрабатывает `WM_ERASEBKGND` и ничего не рисует. После reveal тот же subclass
   начинает обслуживать только прежние resize/session reapply events.
5. Post-Activate, post-frame и shell-reveal writes по-прежнему отсутствуют; AC25 host brush,
   native profiles, client clip и dialog alpha не меняются.

Ожидаемый порядок:

```text
backdrop:startup-black showHook=armed ... bg=solid:#FF000000 ... vis=0
activate:begin ... visible=False
win10-swca:write ... set=ok ... startupShow=applying
win10-swca:applied-in-show commit=show-window ... bg=solid:#00000000
activate:end ... visible=True
```

---

### 7.7. Сборочный шум на второй машине: это отсутствие Windows SDK, а не ошибки правок

С виртуалки пришёл список из 20 «ошибок» `C1083` (`Windows.h`, `crtdbg.h`) и два `MSB8003`
(`WindowsSDKDir не определено`), в том числе по `BackdropProbeNative.cpp`. Разбор: это одна причина —
**на машине не установлен Windows SDK**. `MSB8003` печатает `Microsoft.CppBuild.targets`, когда
`WindowsSDKDir` пуст; после этого ломается любой TU с `#include <Windows.h>` (в том числе
`GlassShared/SharedPch.h` и старые файлы `GlassSettings/Native/*.cpp`, которые эти правки не трогали),
а `crtdbg.h`/`yvals.h` падают из-за отсутствия `ucrt` того же SDK.

Признаки, что виноват не код:

- в списке есть файлы, которых наши коммиты не касались (`AtlasPreviewGenerator.cpp`,
  `ShellSparsePackage.cpp`, `BlockListNative.cpp`, …);
- ошибка всегда «первый инклюд `Windows.h`», без ошибок синтаксиса/типов;
- на рабочей машине тот же коммит собирается.

Лечение — установить Windows 11/10 SDK (и C++ v14.x ATL/MFC) через VS Installer; инструкция и запрет
«лечить» это правкой кода/vcxproj — в [contributing/build.md](../../contributing/build.md)
(раздел «MSB8003 + лавина C1083»). Со стороны репозитория сделан только гигиенический шаг: в
`GlassSettings/Native/GlassSettings.Native.vcxproj.filters` досняты файлы, которые давно есть в
`vcxproj`, но отсутствовали в списке фильтров (на сборку не влияет, чинит отображение в Solution Explorer).

---

## 8. Статус работ

> **Э1-AC27 (актуально):** на Win10 каналом `WCA_ACCENT_POLICY` единолично владеет native-сервис:
> ET4 («Акрил»), ET3 («Размытие»), ET0 («Системный»). Root становится чёрным до `Activate`;
> SWCA записывается синхронно внутри первого `WM_SHOWWINDOW` до фактического present, после чего
> root становится прозрачным. Параметры материала AC25 не меняются. Разбор — §7.27.

| Этап | Работа | Статус | Файлы |
|---|---|---|---|
| Э1-AC27 | Чёрный pre-show root; startup SWCA внутри `WM_SHOWWINDOW(TRUE)` до `DefSubclassProc`; native before-show entry подавляет отдельный 1px/DwmFlush commit | **сделано** (2026-11-30, нужен визуальный прогон 18363) | `MainWindow.xaml.cs`, `Services/{Win10SwcaBackdropService,WindowBackdropService,NativeHostInterop.Backdrop}.cs`, `Native/BackdropProbeNative.cpp`, `GlassShared/{include/Helpers/SwcaBackdrop.h,src/SwcaBackdrop.cpp}` |
| Э1-AC26 | Чёрный root + SWCA на полностью скрытом HWND; поздние startup writes удалены | **проверено, регрессия** (2026-11-30; Light стартует чёрным без эффекта) | `MainWindow.xaml.cs`, `Services/{Win10SwcaBackdropService,WindowBackdropService}.cs` |
| Э1-AC25 | Удалены startup erase/scene background; Light Blur tint `#33FFFFFF` перенесён в SystemBackdrop host brush | **проверено, принято как baseline** (2026-12-01) | `Services/{GlassWindowBackdrop,Win10SwcaBackdropService,WindowBackdropService}.cs`, `MainWindow.xaml.cs` |
| Э1-AC24 | Startup-only theme erase; Light Blur scene tint `#33FFFFFF`; dialog alpha 0.85 Light / 0.75 Dark | **проверено, регрессия** (2026-12-01; startup без эффекта, scene surface перекрывает SWCA) | `MainWindow.xaml.cs`, `Services/{Win10SwcaBackdropService,WindowBackdropService}.cs` |
| Э1-AC23 | Light Blur alpha 0.40; Win10 hosted-dialog alpha 0.80 Light / 0.70 Dark | **проверено, ET3 alpha визуально не меняет Blur** (2026-12-01) | `Services/{Win10BackdropProfile,WindowBackdropService}.cs` |
| Э1-AC22 | Light Blur alpha 0.32; полупрозрачный hosted-dialog background на Win10 без Acrylic fallback | **проверено, нужна большая плотность** (2026-12-01) | `Services/{Win10BackdropProfile,Win10SwcaBackdropService,WindowBackdropService}.cs`, `MainWindow.xaml.cs` |
| Э1-AC21 | Раздельные Win10 composition/UI roots: Dark host + пользовательская Light/Dark scene; удалён неэффективный AC20 handshake | **проверено, принято** (2026-12-01; Light/Dark/System и visual-style switches работают) | `MainWindow.xaml{,.cs}`, `Native/BackdropProbeNative.cpp`, `Services/{NativeHostInterop.Backdrop,Win10SwcaBackdropService}.cs` |
| Э1-AC20 | Light DwmEnableBlurBehindWindow transparency handshake; host снова a00; HRESULT diagnostics | **проверено, недостаточно** (2026-11-30; успешный HRESULT, Light surface остаётся белой) | `Native/BackdropProbeNative.cpp`, `Services/{NativeHostInterop.Backdrop,GlassWindowBackdrop,Win10SwcaBackdropService}.cs` |
| Э1-AC19 | Откат AC18 recipe/root regression; Light host brush alpha=1; splash-only reassert; deferred Win10 colors без PreferredTheme | **проверено частично** (2026-11-30; регрессии исправлены, Light не исправлен) | `Native/BackdropProbeNative.cpp`, `MainWindow.xaml.cs`, `Services/{GlassWindowBackdrop,Win10SwcaBackdropService,TitleBarThemeHelper}.cs`, `GlassShared/src/SwcaBackdrop.cpp` |
| Э1-AC18 | Стандартные ET3/ET4 flags без root-private blur rect; Light root alpha=1; read-only post-frame probe; Win10-safe titlebar | **проверено, регрессия** (2026-11-30; Light не исправлен, Dark splash и frame сломаны) | `Native/BackdropProbeNative.cpp`, `MainWindow.xaml.cs`, `Services/{Win10SwcaBackdropService,TitleBarThemeHelper}.cs`, `GlassShared/src/SwcaBackdrop.cpp` |
| Э1-AC17 | Transparent-black RootGrid; post-Rendered ET3/ET4 reassert; финальный DWM flush после restore; retry caption после surface transaction | **проверено, недостаточно** (2026-11-30; Light не исправлен, titlebar retry небезопасен) | `MainWindow.xaml.cs`, `Services/{Win10SwcaBackdropService,TitleBarThemeHelper}.cs`, `GlassShared/src/SwcaBackdrop.cpp` |
| Э1-AC16 | Видимый DWM commit ET3/ET4; splash без полнооконной Background surface; запрет reentrant top-level dialogs | **сделано** (2026-11-30, нужен прогон 18363) | `GlassShared/{include/Helpers/SwcaBackdrop.h,src/SwcaBackdrop.cpp}`, `Native/BackdropProbeNative.cpp`, `Services/{NativeHostInterop.Backdrop,Win10SwcaBackdropService,AppSettingsDialogService}.cs`, `MainWindow.xaml{,.cs}` |
| Э1-AC15 | Удалён full-window Acrylic fallback busy-шторы; application-theme до App.xaml; hidden-HWND splash prime; pixel probe splash/после overlay | **сделано** (2026-12-01, по прогону недостаточно) | `App.xaml.cs`, `Services/{AppThemeService,WindowBusyOverlayService,Win10SwcaBackdropService,WindowBackdropDiagnostics}.cs`, `MainWindow.xaml.cs` |
| Э0 | Зонд состояния бэкдропа: accent policy, поддержка контроллеров, политика ОС, метки `backdrop:*` | **сделано** | `Native/BackdropProbeNative.cpp`, `Native/GlassSettings.Native.vcxproj{,.filters}`, `Services/NativeHostInterop.Backdrop.cs`, `Services/WindowBackdropDiagnostics.cs`, `Services/StartupPhaseTrace.cs`, `Services/WindowBackdropService.cs`, `MainWindow.xaml.cs` |
| Э1-AC14 | Явный transparent-black host Win10; forced write между splash/shell; единый theme pipeline без SWCA на сыром `WM_SETTINGCHANGE`; dedup RegNotify; pixel probe при overlay; native-fault marker | **сделано** (2026-12-01, нужен прогон 18363) | `Services/{GlassWindowBackdrop,Win10SwcaBackdropService,WindowBackdropService,WindowBackdropDiagnostics,AppPreferencesCoordinator,GlassSettingsDiagnosticLog,NativeHostInterop.Backdrop}.cs`, `Native/BackdropProbeNative.cpp`, `MainWindow.xaml.cs` |
| Э1 | P1–P3: причина solid видна в логе; `Mica`/`MicaAlt` на Win10 → акрил; комментарий про 17763 | **сделано** | `Services/GlassWindowBackdrop.cs`, `Core/Registry/AppPreferencesEnums.cs`, `Services/WindowBackdropService.cs` |
| Э2 | P4/P7: `WM_POWERBROADCAST`/`WM_SETTINGCHANGE` → `MaterialPolicyChanged` → `ReapplyMaterial` | **сделано** | `Services/DesktopEnvironmentWatcher.cs`, `Services/DesktopEnvironmentChangedEventArgs.cs`, `MainWindow.xaml.cs` |
| Э1-AC12 | Один native-владелец ET4/ET3/ET0; Win10 host без контроллера; сохранённый режим на заставке; явный solid по теме; применение настроек через один dispatcher-pass | **сделано** (2026-12-01, нужен прогон) | `Services/{GlassWindowBackdrop,Win10SwcaBackdropService,Win10BackdropProfile,WindowBackdropService,AppPreferencesCoordinator,GlassSettingsToolTipService}.cs`, `Native/BackdropProbeNative.cpp`, `MainWindow.xaml.cs` |
| Э1-AC13 | Append-журнал на рабочем столе; снимок системной/GS-темы при старте; трасса UI → dispatcher → Requested/ActualTheme → frame/settled, dialog/chrome/backdrop и исключений | **сделано** (2026-11-30, нужен прогон) | `Services/{GlassSettingsDiagnosticLog,AppThemeDiagnostics,StartupPhaseTrace,AppThemeService,AppPreferencesCoordinator,WindowThemeBootstrap}.cs`, `Controls/AppSettingsPanel.xaml.cs`, `MainWindow.xaml.cs` |
| Э1-AC9 | Диагностика «материала нет вообще»: контраст обоев (`wall=`), непрозрачные слои (`opaque=`), исторический raw-зонд | **история** — `raw=`/freeze удалены после перехода на `WindowBackdropWriteResult` | `Native/BackdropProbeNative.cpp`, `Services/NativeHostInterop.Backdrop.cs`, `Services/WindowBackdropDiagnostics.cs`, `Services/WallpaperContrastProbe.cs`, `Services/Win10SwcaBackdropService.cs` |
| Э1-AC8 | «Системный» = без бэкдропа (accent снимается, дефолтный системный фон); тёмный тинт α 0.75; светлый α 0.22 и слои .15/.24/.18/.30/.10 | **сделано** (2026-12-01, нужен прогон) | `Services/Win10BackdropProfile.cs`, `Services/Win10SwcaBackdropService.cs`, `App.xaml`, `Strings/{en-US,ru-RU}/Resources.resw` |
| Э1-AC7 | Светлая тема: полупрозрачные слои `Layer`/`Card` в `App.xaml` (причина «акрила нет»), α тинта 0.30; тёмная уплотнена до 0.55; в лог добавлены фактические альфы `surfaces=` | **сделано** (2026-12-01, нужен прогон) | `App.xaml`, `Services/Win10BackdropProfile.cs`, `Services/WindowBackdropDiagnostics.cs` |
| Э1-AC6 | Проверяемый успех по `IsWin10AcrylicPrimed`, досыл после кадра (`ReassertAfterFrame`), плотность α 0.45/0.40, метка `primed=` | **сделано** (2026-11-30, нужен прогон) | `Native/BackdropProbeNative.cpp`, `Services/Win10SwcaBackdropService.cs`, `Services/Win10BackdropProfile.cs`, `MainWindow.xaml.cs` |
| Э1-AC5 | Хотфикс петли «применение → 1px-толчок → DidSizeChange → применение»: идемпотентность по ключу без GWCA, события только после shell, подавление 400 мс, лимит 4/с, лог по изменению | **сделано** (2026-11-30, требует прогона) | `Services/Win10SwcaBackdropService.cs`, `Services/WindowBackdropDiagnostics.cs`, `MainWindow.xaml.cs` |
| Э1-AC4 | Светлая тема: α 0.30 вместо 0.62 (прозрачность как в тёмной); диагностика `bg=`/`theme=` в строках бэкдропа | **сделано** (2026-11-30) | `Services/Win10BackdropProfile.cs`, `Services/WindowBackdropDiagnostics.cs`, `Services/Win10SwcaBackdropService.cs`, `MainWindow.xaml.cs` |
| Э1-AC3 | Дефолт ET для тинта (α 0.62/0.25), режим по умолчанию ET5, материал под заставкой сразу после `Activate` | **сделано** (2026-11-30) | `Services/Win10BackdropProfile.cs`, `MainWindow.xaml.cs` (`ActivateAtStartup`, `ApplyStartupBackdropForSplash`), `Services/WindowBackdropService.cs` |
| Э1-AC2 | Свой профиль материала окна GS (ET3/ET4 + тинт по теме GS) вместо `Root\Active|Inactive`; режим `Blur` в списке Win10; смена режима переприменяется | **сделано** (2026-11-30) | `Services/Win10BackdropProfile.cs`, `Native/BackdropProbeNative.cpp`, `Core/Registry/AppPreferencesEnums.cs`, `Controls/AppSettingsPanel.xaml.cs`, `Strings/*/Resources.resw` |
| Э1-AC | Win10: accent policy ставит GlassSettings (`Shared::SwcaBackdrop`), контроллер WinUI на Win10 не создаётся, повтор по resize/activate/theme/policy, фоном владеет сервис | **сделано** (по журналу 18363) | `Native/BackdropProbeNative.cpp`, `Services/NativeHostInterop.Backdrop.cs`, `Services/Win10SwcaBackdropService.cs`, `Services/GlassWindowBackdrop.cs`, `Services/WindowBackdropService.cs`, `MainWindow.xaml.cs` |
| Э3 | Ступень B (свой движок + реестровый переключатель) | **отклонено** решением от 2026-11-30 | — |
| Э4 | Регресс на Windows: Win10 19045/17763, Win11 22H2/24H2, x64/x86, DPI, maximize/restore | **не выполнено** — нужен прогон на машине, сборка и запуск из Arena не выполняются | — |

Критерии приёмки (проверяются на Э4):
1. На Win10 19045 (и 17763) окно GS показывает акрил при включённых эффектах прозрачности — на первом кадре и после
   maximize/restore, смены темы, смены `WindowBackdrop` в UI.
2. При выключенных эффектах прозрачности/Battery Saver — сплошной фон темы, без «дырки» и без серого артефакта;
   включение прозрачности «на ходу» поднимает материал без перезапуска.
3. RDP/слабый GPU — фолбэк без падения и без `SolidBackgroundFillColorBaseBrush` поверх акрила.
4. Никаких новых исключений в `ProcessBlockList`/`kHardList`; самоинжекта нет; Win11 не затронут.

---

## 9. Матрица проверок

| Сценарий | Win10 19045 | Win10 17763 | Win11 22621 |
|---|---|---|---|
| прозрачность вкл, тема светлая/тёмная | акрил | акрил (если ОС разрешает) | Mica/Acrylic |
| прозрачность выкл | сплошной фон темы | то же | то же |
| Battery Saver вкл | фолбэк | фолбэк | Mica не страдает |
| maximize → restore | материал сохраняется | то же | то же |
| смена `WindowBackdrop` на ходу | материал меняется (Акрил ↔ Размытие, ET4/ET3); «Системный» пишет ET0 (`reason=system`) | то же | то же (Mica/Acrylic) |
| RDP | фолбэк | фолбэк | фолбэк |
| x86 сборка | ок | ок | ок |

---

## 10. Открытые вопросы

1. **Регресс Э4** — нужен прогон Э1-AC20 на Windows 10 (18363, затем 19045/17763) и Win11.
   Матрица — §9, ожидаемые строки — §7.21: brush всегда `transparent-black-a00`; Light ET3/ET4
   имеют `dwmBlur=on(0x00000000)`, Dark и ET0 — `dwmBlur=off(0x00000000)`. Сохраняются
   ET3 `flags=0x202`, ET4 `flags=0x200`, `clip=0x00000000` и splash-only reassert.
   Caption должен дать `preferred=skipped-win10(...)`, без `SURFACE_BEING_RENDERED` и XAML
   unhandled; resize frame не должен показывать «уши». `read=unavailable(87)` на 18363 допустим.
2. **Принудительный акрил при выключенной прозрачности** — сознательно не делаем: это обход политики ОС.
   Если понадобится, это отдельное решение, а не правка фолбэка.
3. **Плотность акрила на Win10** (§7.9): **тёмная α 0.75** (`0xBF2B2B2B` — «ещё плотнее»),
   **светлая α 0.22** (`0x38FFFFFF`). Плотность в светлой теме — это сумма «слои + тинт»,
   поэтому движемся с двух сторон: тинт ниже, слои прозрачнее — см. п. 4. Отвергнуты: «плотность системного WinUI-акрила» α 0.88/0.90 (сплошная плита), дефолт ET
   для светлой темы α 0.62 и α 0.45/0.30 как «лечение» светлой темы (тинт под слоями — картинка не
   менялась). Радиуса/шума/сатурации в SWCA-акриле Win10 нет — только альфа тинта.
4. **Плотность поверхностей XAML** (§7.8) — Light-значения WinUI-слоёв почти непрозрачны
   (`CardBackgroundFillColorDefault` α .70 белым, `LayerFillColorDefault` α .50, `LayerFillColorAlt`
   непрозрачный), из-за чего материал не виден; в Dark они же α .05–.30. Перекрыты в
   `App.xaml`/`ThemeDictionaries/Light`: `#3DFFFFFF` (.24) / `#26FFFFFF` (.15) / `#4DFFFFFF` (.30)
   (+ Secondary .18, `LayerOnAcrylic` .10). Dark намеренно не переопределён — там плотность даёт
   тинт. Если акрил в светлой теме всё ещё не читается, следующий шаг — не нулевая альфа слоёв
   (читаемость), а проверка того, что материал вообще доходит до DWM на этой машине (RDP/GPU). Если после
   прогона светлая тема всё ещё плотная, смотреть `surfaces=` в `backdrop:revealed`: `card:0xB3` =
   перекрытие не применилось (тогда порядок/ключ словаря), `card:0x57` = применилось и искать надо
   не в слоях.
5. **Дефолт `WindowBackdrop`** — оставлен `System`. **Семантика изменилась (§7.9):** на Win10
   `System` = без бэкдропа + дефолтный системный фон, поэтому «из коробки» окно непрозрачное, а
   материал включается выбором «Акрил»/«Размытие». На Win11 `System` по-прежнему → Mica.
   `Mica`/`MicaAlt` с Win11-профиля на Win10 применяются как акрил (`NormalizeForCurrentOs`), само
   значение в реестре не переписывается.

---

## 11. Источники

- `microsoft-ui-xaml`, `dxaml/xcp/dxaml/lib/DesktopWindowImpl.cpp` — `RegisterDesktopWindowClass`, `CreateDesktopWindow`,
  `SetXamlIslandRootBackground` (вызов `Theming_TryEnableHostBackdropBrush` + `SetHasTransparentBackground(true)`).
- Windows App SDK 1.2 release notes — «Acrylic backdrop material with DesktopAcrylicController is now supported in
  Windows 10 apps»; GH microsoft-ui-xaml#7112 (до 1.2 `IsSupported()==false` на 19044).
- GH microsoft/WindowsAppSDK#6909 (закрыт в 2.6.5) — на Win10 `Theming_TryEnableHostBackdropBrush` ставит
  `SetWindowCompositionAttribute(WCA_ACCENT_POLICY, ACCENT_ENABLE_ACRYLICBLURBEHIND)`; на Win11 —
  `DwmSetWindowAttribute(DWMWA_USE_HOSTBACKDROPBRUSH)`.
- Learn: `system-backdrop-controller`, `develop/ui/materials` (фолбэки: RDP, GPU, «Transparency effects», Battery Saver;
  `BackgroundSource=HostBackdrop` в WinUI 3 отсутствует), `windows-developer-faq` (Desktop Acrylic с 1809; Mica — Win11).
- GH microsoft-ui-xaml#9764 (acrylic, включённый после старта, не применяется), #8118 (in-app acrylic поверх
  desktop acrylic — чёрный фон), #2236/6618 (история background acrylic в WinUI 3).
- ALTaleX531/Win32Acrylic, Haze-blur, SO 43208841/70231916 — `ACCENT_ENABLE_HOSTBACKDROP` + `CreateHostBackdropBrush`
  на Win10, отсутствие чистого акрила без accent.
- Репозиторий: `GlassShared/docs/win10-swca-backdrop.md`, `GlassShared/src/SwcaBackdrop.cpp`,
  `GlassShared/include/RootSwcaRegistryQuery.h`, `UICompat/docs/UICompat-CoreWindow.md`,
  `GlassSettings/docs/GlassSettings-startup-window-plan.md`.
