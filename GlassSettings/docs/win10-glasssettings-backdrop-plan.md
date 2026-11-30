# Бэкдроп окна GlassSettings на Windows 10 — разбор и план

**Статус:** план, кода ещё нет. Решение о реализации — §7 (вопрос 1).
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
| Фактический режим в комбо: `System` (дефолт) → Mica, если доступна, иначе Acrylic; явный `Acrylic` → только Acrylic | `Services/GlassWindowBackdrop.cs:111-140`, `Core/Registry/AppPreferencesEnums.cs:12` |
| В UI Mica/MicaAlt показываются только с Win11; «Акрил» — на любой ОС | `Controls/AppSettingsPanel.xaml.cs:77-85` |
| При отсутствии материала служба рисует `SolidBackgroundFillColorBaseBrush` | `Services/WindowBackdropService.cs:19-38,62-85` |
| Комментарий «на 17763 нет ни Mica, ни Acrylic» **устарел** относительно 1.2+ | `Services/GlassWindowBackdrop.cs:46` |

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
| P1 | `GlassWindowBackdrop.IsAnyMaterialSupported() == false` (Acrylic `IsSupported()` вернул false или бросил) → solid-подложка до первого кадра | в трассе нет `backdrop:target-connected`, в `StartupSplash` фон `SolidBackgroundFillColorBaseBrush`, не «дырка» | `WindowBackdropService.cs:24-38`, `GlassWindowBackdrop.cs:49,205` |
| P2 | Контроллер создан, но `AddSystemBackdropTarget` вернул false → `ReleaseController()` → `NeedsSolidFallback` → solid | `backdrop:target-connected none(solid)` в трассе | `GlassWindowBackdrop.cs:42,120-140`, `WindowBackdropService.cs:62-78` |
| P3 | В реестре выбран `Mica`/`MicaAlt` (например, реестр синхронизирован с Win11-профиля) — на Win10 `SafeMicaSupported()==false`, акрил **не подставляется** для явного Mica | `WindowBackdrop=2/3`, `backdrop:mode=Mica ... none(solid)` | `GlassWindowBackdrop.cs:120-140` (ветка `else if`), `ReadWindowBackdrop` |
| P4 | Состояние `Fallback` у контроллера: выключены «Эффекты прозрачности», включён экономия заряда, RDP/слабый GPU, окно неактивно | материал есть, но сплошной; при возврате фокуса/включении прозрачности оживает | политика WASDK, `FallbackColor` (`GlassWindowBackdrop.cs:151-171`) |
| P5 | `SetHasTransparentBackground(true)` не случился, потому что `SystemBackdrop` присвоили слишком поздно/переприсвоили → остров залил клиент | «opaque→acrylic→opaque», первый кадр непрозрачный, дальше нормально | `MainWindow.xaml.cs:227-280` (порядок `RevealStartupShell`) |
| P6 | Тема/акцент не совпали: `ApplyThemeColors()` вызывается после `ActualThemeChanged`, но WinUI-конфигурация осталась `Default` | акрил есть, но тон «чужой» | `GlassWindowBackdrop.cs:79-92,151-171` |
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
| 12 | Mica / `MicaController` / `DWMWA_SYSTEMBACKDROP_TYPE` | WinAppSDK / dwmapi | DWM | — | **нет** | только Win11 (`GlassWindowBackdrop.cs:120`, `SwcaBackdrop.cpp:1214-1300`) |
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

## 7. Рекомендация

**Двухступенчато, с явным владельцем accent policy.**

### Ступень A — сначала вылечить штатный путь (обязательно, дешево, риск ~0)

Потому что выбранный стек (WASDK 2.1.3, min 17763, self-contained) **гарантирует** desktop acrylic на Win10,
а текущий solid-вид объясняется либо отсутствием материала по проверке, либо состоянием `Fallback`.
Никакого нового движка тут не нужно.

1. **Э0 — измерение, а не догадка.** Добавить в `GlassSettings.Native.dll` диагностический экспорт
   `GlassSettings_QueryWindowBackdropState(HWND)`:
   - `GetWindowCompositionAttribute(WCA_ACCENT_POLICY)` → `AccentState/AccentFlags/dwGradientColor`;
   - `DwmGetWindowAttribute(DWMWA_EXTENDED_FRAME_BOUNDS)`, `GWL_STYLE/GWL_EXSTYLE` (нет ли `WS_EX_NOREDIRECTIONBITMAP`);
   - `SystemParametersInfo(SPI_GETHIGHCONTRAST)`, `HKCU\…\Personalize\EnableTransparency`,
     `SYSTEM_POWER_STATUS`/`GetSystemPowerStatus` (Battery Saver), `GetSystemMetrics(SM_REMOTESESSION)`;
   - логировать вместе с `StartupPhaseTrace`-метками `backdrop:*`.
   Это одним прогоном отделит P1–P7 друг от друга.
2. **P1/P2:** логировать `DesktopAcrylicController.IsSupported()` и результат `AddSystemBackdropTarget` в
   `GlassWindowBackdrop.RebuildController` (сейчас `catch` глушит всё) — сейчас причина solid не видна в логах.
3. **P3:** на Win10 `Mica`/`MicaAlt` из реестра трактовать как `Acrylic` (в `RebuildController` уже почти так:
   нужно, чтобы ветка `else if (SafeAcrylicSupported())` срабатывала и для явного Mica на Win10, а не оставляла solid),
   плюс нормализовать значение при чтении: `ReadWindowBackdrop()` на Win10 → `Min(mode, Acrylic)`. UI уже не показывает
   Mica на Win10, но реестр мог прийти с другой машины/из бэкапа.
4. **P4:** уважать политику и не бороться с ней: при `Transparency effects = off`/Battery Saver окно получает
   сплошной фон темы (это корректное поведение Windows), но **плюс** подписка на `WM_SETTINGCHANGE`/`WM_POWERBROADCAST`
   с повторным `TryApplyMode` (закрывает GH 9764 — P7).
5. **P5:** `AttachStartupBackdrop` уже до `Activate()`; закрепить контракт «не переприсваивать `SystemBackdrop`»
   и убрать `RefreshThemeColors`-гонку (сейчас `OnDefaultSystemBackdropConfigurationChanged` и
   `RootGrid.ActualThemeChanged` могут идти в разном порядке).
6. Обновить устаревший комментарий `GlassWindowBackdrop.cs:46` (17763 + Acrylic — поддерживается с 1.2).

### Ступень B — «стекольный» вид как у остальных окон платформы (по результату Э0)

Нужна, если после A акрил есть, но выглядит иначе, чем у root-окон платформы (другой тинт/альфа, нет
`SeparateActiveInactive`, нет LiveReload на `Root\Active|Inactive`), либо если Э0 покажет, что WASDK-путь на
конкретной сборке Win10 не поднимает материал.

**B (рекомендуемый вариант) — свой SWCA-акрил из процесса GS, без инжекта:**

1. `GlassSettings.Native` получает экспорты `GlassSettings_ApplyOwnWindowBackdrop(HWND, BOOL darkMode)` /
   `GlassSettings_ClearOwnWindowBackdrop(HWND)`, внутри — `Shared::SwcaBackdrop::ApplyChromeFromBwmPart(hwnd, dark, L"Root")`
   (паритет с `LogViewer`) либо `SetWindowBackdrop(hwnd, FALSE, tint, 4)`. Вызов — **строго на UI-потоке**
   (1px-толчок требует поток-владелец, `SwcaBackdrop.cpp:455`).
2. Прозрачность острова обеспечивает **пустой `SystemBackdrop`-подкласс** (без контроллера): нужен только
   `SetHasTransparentBackground(true)`, материал рисует DWM по нашей accent policy. Это снимает гонку «WinUI
   перезаписал accent» — контроллера, который пишет свою политику, больше нет.
3. Реестровый переключатель движка: `GlassSettings\Win10BackdropEngine` = `0` — WinUI-контроллер (дефолт, A),
   `1` — SWCA (B). Даёт A/B без пересборки и мгновенный откат.
4. Триггеры переприменения: `RevealStartupShell` (после `Activate`), `WM_SIZE`/`WM_DPICHANGED`/`WM_ACTIVATE`,
   смена темы (`AppThemeService`), LiveReload `Root\*` (через уже существующие `GlassSettings_ReapplyOpenRootBackdrops…`),
   смена `WindowBackdrop` в UI.
5. Root бэкдроп для **других** окон не затрагивается; `kHardList` не правится; `ProcessBlockList` не правится.

**Отклонённые варианты:**
- *B3 «оставить контроллер и дописывать accent поверх»* — WinUI переприменяет политику на каждой активации/подключении
  цели; получаем мигание тона и гонку.
- *инжект GlassCompat в собственный процесс* — прямо запрещён политикой (E6-E).
- *`WS_EX_LAYERED`/`SetLayeredWindowAttributes`, `DwmExtendFrameIntoClientArea(-1)`* — ломают композицию острова
  или уже отвергнуты (`DwmExtendFrameIntoClientArea` намеренно не применяется).

---

## 8. Этапы работ и критерии приёмки

| Этап | Работа | Файлы | Критерий готовности |
|---|---|---|---|
| Э0 | Диагностика состояния бэкдропа (accent policy, поддержка, политика ОС) + логи в `backdrop:*` | `GlassSettings/Native/{NativeHost.h, BackdropProbe*.cpp}`, `Services/GlassWindowBackdrop.cs`, `Services/StartupPhaseTrace.cs`, `Services/WindowBackdropService.cs` | На Win10 19045 и 17763 в логе одной строкой видно `IsSupported/AddTarget/accentState/transparency/battery/rdp`; причина solid определяется без догадок |
| Э1 | P1–P3: логирование причин, нормализация Mica→Acrylic на Win10, обновление комментария | `GlassWindowBackdrop.cs`, `Core/Registry/GlassSettingsRegistry.cs` | `WindowBackdrop=Mica` на Win10 даёт акрил, не solid |
| Э2 | P4/P7: реакция на `WM_SETTINGCHANGE`/Battery Saver с reapply; замер, игнорирует ли DWM акрил при выключенной прозрачности | `Services/DesktopEnvironmentWatcher.cs`, `MainWindow.xaml.cs` | Включение прозрачности «на ходу» поднимает материал без перезапуска |
| Э3 | Решение по ступени B (вопрос 1) и, при «да», движок SWCA + `Win10BackdropEngine` | `GlassSettings/Native/*`, `Services/WindowBackdropService.cs` | `Acrylic` в UI на Win10 даёт тот же тон/поведение active↔inactive, что у root-окон; откат на движок 0 работает без перезапуска платформы |
| Э4 | Регресс Win11 + x86/x64 + DPI + maximize/restore | — | Win11 22H2/24H2: Mica/MicaAlt/Acrylic без изменений; maximize/restore не теряет материал (ср. известный дефект «акрил пропадает после restore») |

Критерии приёмки всей задачи:
1. На Win10 19045 (и 17763) окно GS показывает акрил при включённых эффектах прозрачности — на первом кадре и после
   maximize/restore, смены темы, смены `WindowBackdrop` в UI.
2. При выключенных эффектах прозрачности/Battery Saver — сплошной фон темы, без «дырки» и без серого артефакта.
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
| смена `WindowBackdrop` на ходу | без мигания | то же | то же |
| RDP | фолбэк | фолбэк | фолбэк |
| x86 сборка | ок | ок | ок |

---

## 10. Открытые вопросы

1. **Ступень B нужна?** Или достаточно, чтобы на Win10 работал штатный Desktop Acrylic (ступень A), а «фирменный»
   тон платформы в окне параметров не обязателен? От этого зависит, делать ли `GlassSettings_ApplyOwnWindowBackdrop`.
2. **Что важнее при выключенной прозрачности:** честный сплошной фон (как у Windows) или принудительный акрил
   в обход политики ОС? Принуждение — отдельное решение пользователя.
3. **Дефолт `WindowBackdrop` для Win10:** оставить `System` (→ Acrylic) как сейчас или явно писать `Acrylic`
   при первом запуске на Win10, чтобы реестр не приносил `Mica` с Win11-профиля?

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
