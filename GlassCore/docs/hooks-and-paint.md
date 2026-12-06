# IAT, PaintDispatcher и узкие хуки

**Связанный код:** `GlassCore/src/Subsystems/`, `GlassCore/src/Hooks/`

### Актуальное состояние: фон пунктов меню Win10

**Актуальная приёмка:** пользователь подтвердил успех `6dc028b` на тёмной
теме после перехода к распознаванию по живой геометрии. Предыдущий отказ
After Dark CC1 (Win10-20/21) устранён в проверенном сценарии. Это не проверка
всех тем, сборок ОС или DPI. Временное автовключение захвата удалено;
публичные Begin/End observation seam удалены. DDH_GdiDrawStream сохранён
как самостоятельный opt-in зонд без связи с рабочим UxThemeHooks.

**Принято пользователем:** исправление `0a5553a` успешно проверено без зондов.
Рабочий путь одинаков для Debug и Release. Временные menu-bar зонды удалены:
Surface/FillColor/ThemeRoute, снимки пикселей и clip, payload/stack dumps,
диагностический lifetime-перехват GetThemeColor, маска MenuBarBackgroundProbe
и временный лог StretchBlt. Общая инфраструктура DebugDetourHooks сохранена.
Исторические записи расследования ниже описывают прошлые этапы: указанные там
флаги зондов больше не существуют и не являются инструкцией для текущей сборки.

На проверенном Win10 18363 x64 перед текстом пункта UxTheme вызывает
GdiDrawStream дважды. Первая операция повторно рисует базовый фон в области
пункта (в тесте — белый), несмотря на предыдущую очистку всего меню-бара.
Вторая рисует оформление состояния, в частности подсветку наведения.
Обычные экспортные DrawThemeBackground/GetThemeColor(TMT_FILLCOLOR) не дали
точки управления этой повторной заливкой в захватах; это не ETO-фон текста.

`MyGdiDrawStream` заменяет только распознанную базовую операцию на
`PatBlt(BLACKNESS)` в реальном rect пункта с текущим clip. Второй проход и
отрисовка текста остаются штатными для существующего пути платформы.
Распознавание не по порядковому номеру: caller UxTheme, menu-bar scope,
UxHooks enabled, 96-byte payload и проверенный заголовок/HDC, совпадение clip с
GetMenuItemRect, destination с GetMenuBarInfo, проверенные DC origin/MM_TEXT.
Размеры источника и параметры темы не фильтруются по значениям из захватов.
Если clip равен всему destination, случай неоднозначен и остаётся original.
Любое несовпадение или ошибка очистки — original. Есть TLS reentry guard,
сохранение BOOL/LastError оригинала при fallback. Сам payload не изменяется.

Lifetime-detour устанавливается только на **Win10 build18363 x64**. На Win11,
других сборках и x86 этот новый перехват не устанавливается. Границы не
расширять без отдельной проверки: layout недокументирован. FILLCOLOR-подмена
остаётся отдельным узким рабочим hook, но причиной успеха данного исправления
является stream-путь. Геометрический guard и текстовые hooks не менялись.

После удаления диагностики проверены отсутствие ссылок на удалённые зонды,
`git diff --check` и эквивалентность предыдущему Release-коду (кроме удаления
временного StretchBlt-лога/include). Новая Windows-сборка после очистки здесь
не выполнялась; пользовательская приёмка относится к `0a5553a`.

### Ключевые подсистемы GlassCore

- **IATRegistry** — реестр IAT-слотов с single-occupancy стеком (first-owner-wins). Решает конфликт нескольких диспетчеров на одном слоте без цепочек и трамплинов.
  - В слоте всегда стоит **ровно один** detour — первый активный регистрант; остальные ждут в стеке без переустановки (паритет BWM `hookRef`, вложенные сессии не флипают). Освобождение возвращает слот следующему ждущему (или оригиналу). `outOriginal` — всегда настоящий оригинал слота, поэтому passthrough детуров всегда честный, а обрывов «хвост вызывает сырой API мимо соседей» нет как класса (раньше давали мерцание кастом/дефолт при churn'е сессий).
  - Вложенные сессии чужого сценария получают detour внешней сессии; узкие тела отдают чужие сценарии в настоящий `orig` — детерминировано. Стыковку сценариев между разными `*Hooks.cpp` делают **только** узкими телами хуков с passthrough в настоящий `orig`, **а не** экспортом вспомогательных API из одного модуля в другой (иначе теряется смысл разнесения по файлам и IATRegistry).
- **HookDispatcher\<N,M\>** — шаблонный диспетчер IAT-хуков для одного модуля. Делегирует все записи в IAT через IATRegistry. Не пишет в память напрямую.
- **OverallHookMap** — 3D-диспетчер: модуль → индекс хука → слот. Единая точка для всех per-module IAT-хуков.
- **PaintDispatcher** — глобальный Detours-перехватчик BeginPaint/EndPaint/GetDC/ReleaseDC/CreateCompatibleDC/DeleteDC. Четыре независимых списка провайдеров: `g_paintProviders` (pre-BeginPaint / EndPaint), `g_postPaintProviders` (после успешного BeginPaint — hdc и PAINTSTRUCT; при регистрации — UiRibbon для NetUI / NetUiToolWindow), `g_getDCProviders` (GetDC/ReleaseDC), `g_compatDCProviders` (CreateCompatibleDC/DeleteDC). Button/Static регистрируются **только** через `RegisterPaintProvider` — DeleteDC от uxtheme::EndBufferedPaint до них не доходит. Стек `g_dcStack` (thread_local) хранит пары (HWND, HDC) для поддержки вложенных сессий.
- **Animation** — анимации popup-окон (DComp + WAM). `~PopupIn()` использует `SendMessageTimeoutW` для синхронного снятия SubclassProc перед уничтожением объекта.

### GlassCore — на что обращать внимание

- Все IAT-записи идут через `IATRegistry`, никогда напрямую через `WriteMemory`
- `EnableHooksOnModule` / `DisableAllOverallHooks` — единственные точки включения/выключения хуков
- `g_overallMap` — единый 3D-диспетчер; `g_comboDispatcher` и `g_animDispatcher` удалены
- `g_overallHookDep` — порядок DLL в массиве имеет значение (форвардеры идут первыми для DrawTextW/DrawTextExW)
- Для каждой группы контролов использовать отдельную реализацию установки хуков в отдельных файлах
- `OHK_*` enum — при добавлении нового хука обновить `OHK_COUNT`
- **Несколько записей импорта с одним именем DLL.** `WalkIAT` и `WalkDelayloadIAT` просматривают все `IMAGE_IMPORT_DESCRIPTOR` / delay-дескрипторы с этим именем, а не только первый. Старый Delphi-линкер раскладывает один `user32.dll` на несколько записей (в Restorator.exe их три, и `DrawTextA` / `GetSysColor` / `FillRect` лежат не в первой). Возвращается по-прежнему один слот — первый найденный. Это не два загруженных модуля: два `comctl32` разделяет ModuleHandler по `HMODULE`.
- **Несколько детуров на одном импорте (пример `BitBlt` в `comctl32`):** слот держит одного occupant'а — первый активный регистрант (стек в `IATRegistry`, вложенные сессии не флипают); остальные ждут. Для сценария «полоса до иконок ListView» в `Engine::Initialize` сначала `ListViewControl::Startup()` (базовый ref на `BitBlt`), затем `ScrollBar::Startup()` — без перекрёстных вызовов между `*Hooks.cpp`.
- **ExplorerFrame `shlwapi` GDI-подмены** (`ExplorerFrameHooks.cpp`): `ExtTextOutW`/`SetBkColor` ставятся на IAT `shlwapi.dll` на весь срок жизни модуля, но чёрный фон применим только к DC корня File Explorer (`CabinetWClass`/`ExploreWClass` или уже отслеженный `g_trackedExplorerRoots`). DC оболочки (`Progman`/`WorkerW`, `Shell_TrayWnd`, их потомки) и memory-DC иконок идут в настоящий `orig` **без** `PatBlt(BLACKNESS)` — иначе иконки рабочего стола и панели получают чёрную маску (в логе: заливки `1920x48` и `16x16`). Вызов `SetBkColor` от чужого caller — passthrough с его исходным цветом; warning об отсутствии `orig` ограничен первыми 8 случаями, чтобы не засорять лог каждый paint.
- **UiRibbon** (`UiRibbonHooks.cpp`): IAT `UIRibbon.dll` в сессии `BeginPaint`/`EndPaint` для `NetUI` и `NetUiToolWindow`. Popup ленты: `NetUiToolWindow_Attach` на оболочке «Net UI Tool Window» / Layered (вызов с дочернего `NetUIHWND` в WinEvent, не отдельный CREATE-case) → `DropDownEventProvider::OnNetUiToolWindow*` → `GlassCore::UiRibbon`. Эти окна **не** `DropDown_Attach` (иначе `OnDropDownShow` делает их невидимыми). **GdiGradientFill** (по мотивам BWM `KbxLabelHooks`): только при `IsNetUiRibbonTooltipPaintSession()` — `PatBlt(BLACKNESS)` в клипе; иначе `orig`. Слот IAT может отсутствовать — смотри лог `GdiGradientFill=0`.
- **IeServer** (`IeServerHooks.cpp`): IAT только `StretchBlt` на `mshtml.dll`; сессия для окон с `GlassControlKind::InternetExplorer_Server` через `PaintDispatcher` (`RegisterPaintProvider` + `RegisterGetDCProvider`). Маркер HWND ставит `WndCompat::IeServer_Attach` (без субкласса). В хуке: копия кадра в 32bpp DIB, мягкая маска по «фоновым» цветам (белый, `COLOR_WINDOW`, серый MMC), опционально 3×3 по альфе, премультипликация и `GdiAlphaBlend` на целевой DC.
- **Animation**: `~PopupIn()` использует `SendMessageTimeoutW` (НЕ PostMessage!) для синхронного снятия SubclassProc. Нарушение — висячий dwRefData и краш после выгрузки DLL.
- **PaintDispatcher**: порядок регистрации — до `PaintDispatcher::Startup()`; порядок shutdown — `PaintDispatcher::Shutdown()` последним (после всех контролов). Каждая пара хуков работает со **своим** изолированным списком провайдеров:

  | Acquire              | Release              | Список провайдеров    | Регистрация                  |
  |----------------------|----------------------|-----------------------|------------------------------|
  | `HookBeginPaint`     | `HookEndPaint`       | `g_paintProviders`    | `RegisterPaintProvider`      |
  | `HookGetDC`          | `HookReleaseDC`      | `g_getDCProviders`    | `RegisterGetDCProvider`      |
  | `HookCreateCompatibleDC` | `HookDeleteDC`   | `g_compatDCProviders` | `RegisterCompatDCProvider`   |

  Дополнительно: внутри `HookBeginPaint` после успешного оригинального `BeginPaint` вызывается `g_postPaintProviders` (`RegisterPostPaintProvider`); коллбэк возвращает `bool` (фон очищен) — тогда диспетчер сбрасывает `PAINTSTRUCT::fErase`. Парного Release в диспетчере нет.

  Button и Static регистрируются **только** через `RegisterPaintProvider`. `HookDeleteDC` и `HookReleaseDC` обращаются исключительно к своим спискам и никогда не достигают `g_paintProviders` — это намеренно и не должно меняться.

### PopupOnly: привязка сессии к окну

В Full `g_activePaintHWnd` — вершина стека, и сессионные GDI-хуки действуют на весь поток. В PopupOnly этого мало: чужой `BeginPaint`/`GetDC` (TreeView, поле комбо, тулбар шапки диалога) шёл мимо стека и оставлял хостом уже закрытый попап, а memory-DC uxtheme кэширует без `DeleteDC`.

Запись стека несёт тип: `Paint`, `GetDC`, `Compat`, `Foreign`.

- **Foreign-барьер.** Неразрешённый kind при непустом стеке кладётся как `Foreign` без провайдеров, `GetPaintSessionHostHwnd()` на это время — `nullptr`. `IsForeignPaintBarrierActive()` — для сессионных хуков (ComboLBox `IsActive`). Пустой стек по-прежнему fast-path без записи.
- **CreateCompatibleDC.** Fallback на хост сессии только если `WindowFromDC(hdcSrc) == nullptr` и вершина не `Foreign`. Оконный DC чужого HWND к стеклянной сессии не приписывается.
- **Протухшие записи.** Перед Push/Pop в PopupOnly снимаются Compat-записи, у которых окно уничтожено, маркер kind снят или `GA_ROOT` скрыт после того, как был видим в момент push (снимок `AnimateWindow`/`WM_PRINT` ещё скрытого списка не срезается); на каждую — `onEnd` compat-провайдеров. `Foreign` с уничтоженным окном снимается без провайдеров. Закрытие `Paint`/`GetDC` так же снимает Compat/Foreign, созданные внутри этой сессии (повторный `DeleteDC` кэша запись уже не найдёт).
- Диагностика, не больше 32 раз на поток: `prune stale entry` и `foreign barrier`.
- **Attach-политика для popup'ов (PopupOnly).** Сессия открывается только на маркированные kind-окна. Матчинг attach-ветки в WinEventHandler по цепочке предков управляет, кто получает сессию: `Toolbar`/`TrackBar` (под `ViewControlClass`), теперь и `ListView`/`WinForms_ListView` (под `DropDown`/`ListviewPopup` — `WindowClassifier::IsUnderDropDownAncestor`, 8 уровней). Unmarked (`None`) — `Foreign`/fast-path без сессий, как раньше.

Сабкласс корня — один `RootSubclassProc` в любом режиме; режим проверяется на каждом сообщении, поэтому live-смена режима (`WinEventHook_SetMode`) не требует переустановки сабкласса. В PopupOnly он передаёт управление `PopupOnlyRootSubclassProc` (`WndCompat`): служебные `WM_GLASS_*`, меню-владелец, NC/активация и уничтожение уходят в общий обработчик как есть; `WM_COMMAND` (`CBN_DROPDOWN`) и `WM_CTLCOLORLISTBOX` приаттаченного ComboLBox (`BLACK_BRUSH`) обрабатываются там; остальное — `DefSubclassProc`. Узкий sink на чужом `#32770` — тот же прок с id 2. Class brush, SWCA и dark mode на чужой диалог не ставятся.

### Диспетчер устройств (mmc.exe): текст дерева через IAT DrawTextExW uxtheme

Выводы из лога зонда `DebugDetourHooks` (LogViewer.txt, 2026-12-04, Win10, создание окна «Диспетчер устройств»):

- 303 из 307 текстовых вызовов окна приходят как `DrawTextExW` с **caller=UxTheme.dll** — то есть растеризует текст сам `uxtheme.dll` через свой IAT-слот `DrawTextExW` (импорт из user32/ntuser-draw). Классы окон: `SysTreeView32` (дерево устройств), `MMCChildFrm` (заголовок фрейма), `ToolbarWindow32`, `msctls_statusbar32`, `MMCMainFrame`, `#32769`. Остальные 4 — `DrawTextW` с caller=DUI70.dll (полоса действий `DirectUIHWND`; этот путь закрыт `DirectUIHooks`).
- Текст дерева рисуется пачками: сначала измерения `format=0xC00` (DT_CALCRECT|DT_NOPREFIX, rect=0,0,0,0 — на перерисовку ~216 вызовов, много повторов), затем отрисовки `format=0x800` (DT_NOPREFIX) с реальными rect.
- Ветка без Glow в `EnableTreeViewHooksForModule` вешала `DrawThemeTextEx` только на `callerMod` (comctl32). Зонд зафиксировал растеризацию только через uxtheme-слот — путь MMC-дерева этот перехват не покрывает (симптом: текст не рисуется). В итоге фон TreeView уже прозрачный (DTB → BLACKNESS), а оригинальная растеризация текста остаётся неперехваченной — текст невидим на «стекле».

Исправление (`TreeViewHooks.cpp`): в ветке без Glow дополнительно включается `EnableHooksOnModule(hUx, OHK_DRAWTEXTEX)` — слот `DrawTextExW` в IAT `uxtheme.dll`, только на время paint-сессии дерева. В `Overall_MyDrawTextExW` добавлены: passthrough измерений `DT_CALCRECT`/`DT_MODIFYSTRING` в orig (инк-проход их не меняет, а буферизованный paint на потоке измерений дорог) и счётчик `g_textInkTransformDepth` — вложенный вызов того же слота внутри собственного преобразования (DTTEx → DrawThemeContent или DrawTextWithAlpha → #126) уходит в orig, без двойного ink и реентранции.

Текст тулбара/статус-бара/заголовка в mmc.exe приходит тем же слотом uxtheme `DrawTextExW`, но их сессии принадлежат `ToolbarHooks`/`StatusBarHooks` (там тот же glow-гейт: без glow — DTT/DTTEx на callerMod). Расширение на них — отдельная задача по тому же образцу.

---

# Чёрный фон контекстного меню Taskbar при светлой теме (Win10) — расследование и откат 5efe408

Диагноз по логам `LogViewer-2.txt` (выключенные probe-флаги) и `LogViewer-3.txt` (включённые
`DDH_DrawThemeBackground | DDH_PaintBackground | DDH_DrawThemeBackgroundEx`): меню
`#32768` с owner-окном `0x30026` (TaskbarBandObj) классифицировано как **Immersive**
(`MenuPolicy: Immersive menu`, `type=4 dark=1 immersive=1`). Волна DTB та же: partId=14
(MENU_POPUPITEM, states 1/3), partId=15 (MENU_POPUPSEPARATOR, state 3), один partId=10
(MENU_POPUPBORDERS, state 0) rect=[0,0,356,470] — клиентская отрисовка идёт, но при
`dark=1` our gradient `0x412B2B2B` (tint Abgr) + `CreateSolidBrush 0x002B2B2B` +
`PaintFlyoutImmersiveStartBorderGdi darkMode=1` заставляют flyout выглядеть чёрным при светлой
теме Windows 10.

**Итог:** правки `5efe408` (uxhooks-bracket WM_PAINT/WM_PRINT для NativeTheme) **не относятся**
к этому сценарию — `type=4` это Immersive, а не NativeTheme, и их ветки не исполняются. Откат
`a017441`. Мёртвых правок не накапливаем; расследование остаётся в этом разделе как карта.

## Где живёт «темнота» Immersive-меню

1. `Shared::MenuUtils::IsImmersiveDarkMode()` (`MenuUtils.cpp`) → `IsSystemDarkMode()` →
   `Shared::ThemeHelper::IsSystemDarkMode()` (`ThemeHelper.cpp:476`):
   `ShouldAppsUseDarkMode() && IsDarkModeAllowedForApp()`; fallback через HKCU
   `…\Themes\Personalize\AppsUseLightTheme` (`ReadAppsUseLightThemeIsDark`),
   `ResolveProcessDarkIntent()` = `IsSystemDarkMode() || registry says dark`.
2. Градиент: `RootEvents.cpp:456` (`kDarkGradientDefault = 0x412B2B2B`), `Settings.cpp:485`
   (`kDarkGradient`), `RootSwcaRegistryQuery.h:22` (`kDefaultDarkGradientArgb`); светлый
   дефолт BWM — `0x9EDDDDDD` (комментарий `Settings.cpp:7`).
3. WndCompat: `MenuSubclass.cpp` читает `ImmersiveContextMenuArray_` prop и т.д. — но решение
   «dark» приходит из системной темы, а не из registry-настроек Glass.

## Гипотезы и проверка по логам

- «Оригинальный uxtheme рисует непрозрачный фон поверх нашего стекла» — **опровергнуто**: ноль
  строк `BLACKNESS`, ноль `MyDrawTextExW`, ноль popup-part probe-строк даже при включённых
  `DDH_*` (probe hook в `DebugDetourHooks.cpp` логирует только caller=Explorer.EXE
  className=TaskbarPearl part=1 — это DTB панели задач, не popup).
- Probe-hook не ловит popup DTB — не полагаться на него для перечисления popup-вызовов;
  `UxThemeHooks::MyDrawThemeBackground` уже пишет безусловно.
- В логах `LogViewer` нет строк `[WndCompat][Menu]` даже при включённых probe — фильтр
  LogViewer скрывает часть WndCompat-тегов; отсутствие строки ≠ пропуск ветки.

## Итоги проверки цепочки (продолжение)

1. **Ординалы uxtheme подтверждены** по независимому источнику (sktoolslib
   `DarkModeHelper.cpp`): #132 `ShouldAppsUseDarkMode`, #133 `AllowDarkModeForWindow`,
   #135 `SetPreferredAppMode`(18362+)/legacy `AllowDarkModeForApp`, #136 `FlushMenuThemes`,
   #138 `ShouldSystemUseDarkMode`, #139 `IsDarkModeAllowedForApp`, #104
   `RefreshImmersiveColorPolicyState`. Маппинг в `ThemeHelper.cpp` верен. Нюанс:
   sktoolslib маскирует результат #132 через `& 0x01`, Glass — нет (см. ниже как риск).

2. **Glass не форсит explorer в dark при светлой теме.** Единственная
   процесс-широкая точка — `TryEnableProcessDarkMode()` (зовётся из
   `GlassCompat::DoInitialize` и `WndCompat::Initialize`): при светлой системе
   `ResolveProcessDarkIntent()` = false → `SetPreferredAppMode(ForceLight)`.
   `Root_Attach` вызывает `EnableWindowDarkModeUxTheme(root, ResolveEffectiveDarkMode())`
   (= false при светлой теме). Иных вызовов #135/#133 по процессу нет.

3. **DTB Immersive-меню проходит насквозь (passthrough).** В
   `UxThemeHooks::MyDrawThemeBackground` строгая проверка
   `_wcsicmp(themeClassName, L"Menu") != 0 → orig`: класс темы explorer'а для
   Immersive-меню — `ImmersiveStart::Menu`/`DarkMode_ImmersiveStart::Menu`, не plain
   `"Menu"`, поэтому все 22 DTB-вызова из лога ушли в оригинальный uxtheme
   (поэтому ноль строк `DTB: BLACKNESS`). Клиент меню красит uxtheme палитрой,
   которую открыл сам explorer; `CreateSolidBrush 0x002B2B2B` из
   `ExplorerFrameHooks` подтверждает: explorerframe сам запрашивал тёмную кисть
   #2B2B2B — тёмная палитра пришла из процесса explorer'а, а не из слоёв Glass.

4. **Градиент чисто theme-driven**: `Settings::QueryBackdropEffectContext` →
   `dark ? DarkMode_GradientColor(деф. 0x412B2B2B) : LightMode_GradientColor(деф.
   0x9EDDDDDD)`. Светлый дефолт существует и выбирается при `dark=0`; ломать нечего —
   всё зависит только от флага `dark`.

5. **Корень подтверждён (LogViewer-4.txt, 2026-12-04 23:58)**: расширенная диагностика
   дала `useDarkTheme=1 useSystemPadding=1 dark=1 sysDark=0 COLOR_WINDOW=0xFFFFFF` —
   вариант (a): **сам explorer** записал `useDarkTheme=1` в `ImmersiveContextMenuArray_`,
   при том что системные цвета процесса светлые. Fallback `IsSystemDarkMode()` не при чём.

6. **Почему explorer решает «dark» — нативная логика shell, не Glass**:
   - strings explorer.exe (сборка 10.0.22622, репозиторий WinDLLsExports) содержат
     `shell\lib\immersivecontextmenu\immersivecontextmenuownerdrawhelper.cpp`,
     `TaskbarPearl`, `ImmersiveContextMenuArray_%lu-%lu`, `SystemUsesLightTheme`,
     `personalize-systemUsesLightTheme` — механизм immersive owner-draw меню и чтение
     Personalize нативны для explorer'а (классы `TaskbarPearl`/`TaskbarBandObj` из логов —
     тоже нативные, не сторонние твики).
   - Реплика-библиотека ysc3839/ImmersiveContextMenu (сделана по debug-символам explorer'а)
     показывает формулу решения:
     `ShouldUseDarkTheme = !RegGetBoolWithFlags(HKCU, …\Themes\Personalize, SystemUsesLightTheme)` —
     если значение **отсутствует или ≠ 1**, меню IMMERSIVE становится тёмным, даже когда
     визуальная тема светлая. Тема открывает explorer так:
     `useDarkTheme ? DarkMode_ImmersiveStart::Menu : (ICMO_USESYSTEMTHEME ?
     LightMode_ImmersiveStart::Menu : ImmersiveStart::Menu)`.
   - Glass это свойство только **читает** (`MenuUtils.cpp:125`, `MenuOwnerSubclass.cpp:30`),
     в `Personalize` никогда не пишет; uxtheme-кинок при светлой теме даёт
     `SetPreferredAppMode(ForceLight)`. На решение explorer'а Glass не влияет.

7. **Итоговый диагноз**: чёрное меню taskbar — нативное решение explorer'а по реестру
   `SystemUsesLightTheme` (0/отсутствует) при визуально светлой теме. Клиент рисует uxtheme
   DarkMode-палитрой (#2B2B2B — подтверждено `CreateSolidBrush 0x002B2B2B` из IAT
   explorerframe); слои Glass (тинт `0x412B2B2B`, NC-кольцо, тёмная рамка) консистентны
   с этим решением и делают меню лишь «чернее» нативного. **Это не баг отрисовки Glass.**

8. **Фикс (на стороне системы)**: проверить
   `reg query HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize`
   (значение `SystemUsesLightTheme`). Если отсутствует/0 — выставить светлую тему через
   «Параметры → Персонализация → Цвета → Режим: Светлый» (пишет `SystemUsesLightTheme=1`)
   или `reg add …\Personalize /v SystemUsesLightTheme /t REG_DWORD /d 1 /f` + перезапуск
   explorer'а. После этого `useDarkTheme=0`: меню нативно светлое, слои Glass автоматически
   берут светлый градиент `0x9EDDDDDD` и светлую рамку.

9. **Дополнительная диагностика (этот коммит)**: в `UxThemeHooks::MyDrawThemeBackground`
   passthrough-ветка (uxhooks активен, класс темы ≠ `"Menu"`) теперь логирует
   `DTB passthrough: class="%s"` — следующий капт покажет точную палитру, которой
   рисует uxtheme (`DarkMode_ImmersiveStart::Menu` ожидается до фикса реестра).

## Фикс: стеклянный фон Immersive-меню (перехват DTB-классов explorer'а)

> **КОРРЕКТИРОВКА (LogViewer-probe-Lite, 2026-12-05 00:30):** предположение о классах
> темы `ImmersiveStart::Menu` / `LightMode_…` / `DarkMode_…` **не подтвердилось** —
> probe-детур `GetThemeColor` показал, что это меню рисуется классом **`"Menu"`**
> (`class="Menu" part=9 prop=3802 color=0xEEEEEE` от Explorer.EXE/explorerframe).
> Ветка `immersiveMenuClass` из `f1f6fad` для этого меню не срабатывает by design.
> Настоящий корень — **uxhooks-гейт** в `MyDrawThemeBackground` (см. секцию
> «Корень: uxhooks-гейт…» ниже); `f1f6fad`/`716423f`/`ce8e832` стояли ПОСЛЕ гейта и
> потому молчали во всех каптах. Ветка `immersiveMenuClass` оставлена — она корректна
> для меню с классами `ImmersiveStart::Menu` (Start menu / другие билды Windows).

**Уточнение от пользователя (LogViewer-Dark.txt / LogViewer-Lite.txt, 2026-12-05 00:05/00:06):**
режим приложений светлый; режим Windows переключался тёмный↔светлый. Баг проявляется
**в обоих режимах**: непрозрачный фон, рисуемый темой через DTB — белый
(`CreateSolidBrush 0x00EEEEEE`, `dark=0`, тинт `0x9EDDDDDD`) в светлом и чёрный
(`CreateSolidBrush 0x002B2B2B`, `dark=1`, тинт `0x412B2B2B`) в тёмном. Т.е. тема и
слои Glass уже согласованы между собой; само меню при этом **не стеклянное** —
uxtheme заливает клиент непрозрачной палитрой поверх SWCA-blur бэкдропа.

**Причина (подтверждена кодом и логами):** explorer рисует Immersive-меню классами
темы `ImmersiveStart::Menu` / `LightMode_ImmersiveStart::Menu` /
`DarkMode_ImmersiveStart::Menu` (нативный `shell\lib\immersivecontextmenu`,
owner-draw, данные `ImmersiveContextMenuArray_`). В `MyDrawThemeBackground` строгая
проверка `_wcsicmp(themeClassName, L"Menu") != 0 → passthrough` отправляла все эти
вызовы в оригинальный uxtheme, и тот заливал: part 14 (MENU_POPUPITEM, states 1/3 —
фон каждого пункта), part 15 (MENU_POPUPSEPARATOR), part 10 (MENU_POPUPBORDERS,
rect всего окна [0,0,356,470]). Классическое стекло (BLACKNESS → blur под клиентом)
для Immersive-меню не включалось никогда.

**Фикс (`UxThemeHooks.cpp`, этот коммит):** если класс темы — один из трёх
Immersive-классов **и** активная сессия меню типа `Immersive`
(`MenuHandler::GetContext().type`), вызов уходит в
`Menu::Rendering::HandleDrawThemeBackground` — тот же конвейер, что и у classic-меню:

| Часть | Поведение |
|-------|-----------|
| MENU_POPUPBACKGROUND (9), GUTTER (13), ITEM/ITEMFOCUSABLE (14/27) NORMAL+DISABLED+DISABLEDHOT | **BLACKNESS** → стеклянный blur+тинт бэкдропа виден через клиент |
| MENU_POPUPBORDERS (10) | BLACKNESS + `HandlePopupMenuNonClientBorderColors` / theme-outline (1px inset) |
| ITEM MPI_HOT | подсветка темой (`actualDTB` с исходным handle — палитра режима сохраняется) |
| SEPARATOR (15), CHECK (11), CHECKBACKGROUND (12), ITEMKBFOCUS (26) | passthrough теме (customRendering выкл. по умолчанию) |

Особенно:
- **без** immersiveStyle-корректировок rect'ов — explorer уже передаёт inset-
  разделители (`rect=[8,40,342,46]` в логах), повторный inset их сузил бы;
- **без** dark-пробы `DarkMode::Menu` — dark уже решён классификацией
  `IsDarkModeActiveForImmeriveMenu` по данным owner'а;
- ветка gated активным uxhooks (включается `OnAttachHooks` для Immersive до первого
  DTB — порядок в логах: `Menu settings: type=4` → `EnableThemeHooks: 1` →
  `OnPopupSized` → волна DTB); обе волны (WM_PAINT + WM_PRINT thumbnail prime)
  получают BLACKNESS — во время анимации DComp-композиция показывает blur-бэкдроп
  через прозрачный клиент, после uncloak — SWCA-blur самого окна меню
  (`SetWindowBackdrop eff=3 AccentState=3 tint`).
- текст/иконки/чекбоксы рисует explorer отдельными вызовами (не DTB part 14/10/15) —
  палитра текста остаётся нативной и читаемой на тонированном blur
  (`0x9EDDDDDD` light / `0x412B2B2B` dark).

Требует приёмки на машине: в обоих режимах Windows фон меню taskbar должен стать
полупрозрачным (blur+тинт), в логах — `DTB: BLACKNESS partId=14/10` вместо
`DTB passthrough: class="…ImmersiveStart::Menu"`.

**Не менять**: fallback `IsSystemDarkMode()` в `IsDarkModeActiveForImmeriveMenu`
(решение dark остаётся за данными owner'а — от него зависит и палитра текста
explorer'а), NC-black priming, дефолты градиентов, ветки TraverseLog/ThirdParty,
menu-bar BLACKNESS (part 7/8, callerModule==uxtheme) и Delphi-проверки в начале
`MyDrawThemeBackground`.

### Корень: uxhooks-гейт в MyDrawThemeBackground (подтверждено LogViewer-probe-Lite, 2026-12-05 00:30)

> **СТАТУС: ИСПРАВЛЕНО И ПОДТВЕРЖДЕНО ПОЛЬЗОВАТЕЛЕМ** после теста на билде `a6968bd`
> (bracket uxhooks на WM_PAINT/WM_PRINT попапа). Меню Taskbar стеклянное в обеих
> темах Windows; протокол верификации ниже — исторический (для будущих регрессий).

**Механизм (все факты — из кода и каптов probe-Lite/Dark-3/Lite-3):**

1. Класс темы меню Taskbar — обычный **`"Menu"`** (probe-детур `GetThemeColor`:
   `outerCaller=Explorer.EXE/explorerframe class="Menu" part=9 color=0xEEEEEE` —
   light; в Dark-3 аналогично `0x2B2B2B`). Не `ImmersiveStart::Menu`.
2. DTB-волна (part 14 пункты / 15 разделители / 10 рамка, ~22 вызова за миллисекунду —
   single-pass отрисовки всего клиента) приходит внутри **WM_PAINT попапа**, ВНЕ
   WM_DRAWITEM. Для `MenuType::Immersive` флаг `s_uxhooksEnabled` выставляется
   только `OnOwnerDrawBegin/End` (вокруг WM_DRAWITEM owner'а) — фоновую волну он
   не покрывает.
3. `MyDrawThemeBackground` начинается с гейта `if (!uxhooks) return original(...)` —
   **тихий passthrough до всякой диагностики и до всех веток фикса**. Отсюда:
   - `DTB passthrough: class=` (`71642f`) никогда не логировался — он ПОСЛЕ гейта;
   - ветка `immersiveMenuClass` (`f1f6fad`) никогда не выполнялась — она ПОСЛЕ гейта
     (и класс не совпадал бы в любом случае);
   - `DTB: BLACKNESS` (`[GlassCore][Menu]`) отсутствует ВО ВСЕХ 12 каптах — гейт
     объясняет это без предположения о фильтрации тегов;
   - системный uxtheme красит клиент непрозрачной палитрой темы (`0xEEEEEE`/`0x2B2B2B`)
     поверх BLACKNESS из WM_ERASEBKGND → меню непрозрачно в обеих темах.
4. `WM_ERASEBKGND` у попапа уже чернит клиент (PatBlt BLACKNESS, все типы), и
   SWCA-эффект (eff=3, tint `0x9EDDDDDD`/`0x412B2B2B`) применяется — но фоновая
   DTB-волна перекрывает его системной заливкой.

**Фикс (коммит ниже):**

1. `MenuSubclassProc` (WndCompat/Popup/Menu/MenuSubclass.cpp): bracket uxhooks
   (`provider->OnUxHooksBegin/End`) вокруг `DefSubclassProc` в **WM_PAINT** и
   **WM_PRINT** для `Immersive`/`TraverseLog` — по образцу ветки Classic. Волна
   проходит в `MyDrawThemeBackground` уже с `uxhooks==true`: класс `"Menu"` →
   `plainMenuClass` → `HandleDrawThemeBackground` → BLACKNESS для part 14/10
   (стекло под SWCA-blur), разделитель part 15 и рамка — системе/теме.
   Лог-маркер `Menu (Immersive): WM_PAINT uxhooks-bracket` под тегом
   `[WndCompat][Menu]` (подтверждённо видимом — MenuPolicy-строки были в каптах).
2. `MenuHandler::SetUxHooksEnabled` — счётчик вложенности depth: вложенный
   `OnOwnerDrawEnd` (WM_DRAWITEM может приходить вложенным SendMessage'ом внутри
   WM_PAINT) больше не гасит внешний bracket посреди отрисовки; разрядённый false
   зажимается на 0 — семантика прежних парных вызовов сохранена.
3. `MyDrawThemeBackground`: диагностика тихого гейта — при `!uxhooks` и
   `ctx.type==Immersive` логируется (бюджет 128)
   `[GlassCore][UxTheme] DTB silent-passthrough (uxhooks=0) ctx=Immersive partId=… stateId=…`
   — если после фикса волна придёт ещё и из uncovered-пути (напр. WM_PRINTCLIENT),
   это будет видно.

**Порядок проверки:**

1. `git pull` ветки `arena/56e87dd0-glassplatform`;
2. пересобрать (изменены GlassCore **и WndCompat** — обе DLL);
3. полностью перезапустить explorer (`taskkill /f /im explorer.exe` → `start explorer.exe`);
4. сверить timestamp `GlassCore.dll` и `WndCompat.dll` в каталоге инъекции;
5. повторный капт меню taskbar в обеих темах.

**Чтение капта:**

- `Menu (Immersive): WM_PAINT uxhooks-bracket` есть + меню стеклянное → фикс работает;
- bracket есть, но фон непрозрачный, и `DTB silent-passthrough` НЕТ → непрозрачная
  заливка идёт не через DTB: следующий рычаг — GDI-путь explorerframe
  (`GetThemeColor part=9` + `CreateSolidBrush 0xEEEEEE/0x2B2B2B` + FillRect);
- bracket есть + `DTB silent-passthrough (uxhooks=0)` есть → часть волны идёт из
  uncovered-пути отрисовки — добавить его в bracket'ы `MenuSubclassProc`;
- bracket НЕТ → WM_PAINT попапа не проходит через `MenuSubclassProc` (рисует другое окно/DC) — капт с probe-флагами покажет фактический путь;
- нет маркера и нет `called:`-волны → старая DLL в explorer'е (шаги 1–4).

### Ховер-баг: перерисовка пунктов вне bracket'ов (LogViewer-5, 2026-12-05 02:49)

**Симптом (Win10, пользователь):** меню создаётся стеклянным, но при ховере пунктов
вновь рисуется дефолтный непрозрачный фон.

**Механизм (LogViewer-5):** после фикса `a6968bd` фоновые волны идут через
bracket'ы (`DTB: BLACKNESS partId=14 stateId=1/3` — тег `[GlassCore][Menu]` в
каптах теперь виден), но каждый ховер даёт `called: partId=14 stateId=2` (MPI_HOT)
и `DTB silent-passthrough (uxhooks=0) ctx=Immersive partId=14 stateId=2/1`:
explorer перерисовывает rect'ы пунктов **напрямую при движении мыши** — вне
WM_PAINT/WM_PRINT попапа (bracket-лог `WM_PAINT uxhooks-bracket` в капте ноль
раз) и вне WM_DRAWITEM (иначе uxhooks=1). Системный uxtheme красил HOT-фон темы
непрозрачно поверх стекла. В первой волне аналогично уходила в passthrough
фоновая `partId=10 stateId=0` (рисовала border'ом системы — визуально приемлемо).

**Фикс (коммит ниже):**

1. `MenuHandler`: новое поле сессии `s_glassMenuPopupHwnd` — hwnd попапа со
   стеклянным фоном. Ставится в `MenuEvents::OnAttachHooks` (случаи
   Immersive/TraverseLog), снимается в `OnDetachHooks` (сверка по hwnd —
   устаревший hwnd не маршрутизирует чужие вызовы).
2. `UxThemeHooks::MyDrawThemeBackground`, ветка `!uxhooks`: если
   `WindowFromDC(hdc) == s_glassMenuPopupHwnd` и partId ∈ {MENU_POPUPITEM(14),
   MENU_POPUPITEMFOCUSABLE(27)} — вызов **падает в общий поток маршрутизации**
   (дальше по коду без изменений): класс `"Menu"` → plainMenuClass →
   immersiveStyle-ветка HOT (`DarkMode_/LightMode_ImmersiveStart::Menu` тема,
   маркер `DTB: ImmersiveStart HOT`) либо `HandleDrawThemeBackground`
   (NORMAL/DISABLED → BLACKNESS; HOT при customRendering=0 и immersiveStyle=0 →
   паритетный actualDTB). Остальные части (включая part 10) и не-оконные DC
   (WindowFromDC=NULL, PrintWindow) — прежний тихий passthrough: BLACKNESS part 10
   на весь клиент мог бы стереть уже нарисованный текст, а offscreen-DC
   маршрутизация по hwnd не определяется.
3. Диагностика silent-passthrough расширена `wnd=0x%p` (WindowFromDC) — покажет,
   оконный ли DC у непокрытых вызовов.

**Границы (осознанно не тронуто):** поведение HOT при `immersiveStyle=0` и при
неудачном `OpenThemeData(ImmersiveStart)` — паритетный opaque actualDTB (BWM);
`HandleDrawThemeBackground`/`HandleCustomRendering` — без изменений; bracket'ы
WM_PAINT/WM_PRINT из `a6968bd` — остаются (они закрывают фоновые волны).

**Проверка:** пересобрать GlassCore (WndCompat не менялся), перезапустить
explorer, капт с ховерами. Ожидание: на каждый ховер —
`[GlassCore][UxTheme] DTB: ImmersiveStart HOT partId=14 dark=…` (или BLACKNESS
для возврата NORMAL), непрозрачный HOT-фон темы исчезает; при
`silent-passthrough … wnd=00000000` на ховере — explorer рисует в memory DC,
тогда маршрут фиксировать по hTheme/клипу, а не по DC.

**Что НЕ тронуто (осознанно):** ветка `immersiveMenuClass` + маркер
`DTB immersive-glass` (`f1f6fad`/`ce8e832`) — корректны для меню с классами
`ImmersiveStart::Menu` (другие билды Windows / Start menu), для `"Menu"`-класса
не применимы; `OnDetachHooks` флаг не сбрасывает (существующее решение);
`Overall_MyCreateSolidBrush` не расширялся (перехват явных `0xEEEEEE/0x2B2B2B`
затронул бы весь UI explorerframe — слишком широко без доказательств необходимости).

### Регресс: однослотовый маркер перезаписывается flyout'ом (LogViewer-6, 2026-12-05 03:11)

**Симптом (пользователь):** первый свип ховера снизу вверх чист; в момент, когда
ховер доходит до верхнего пункта, ранее наведённый пункт остаётся наведённым
(непрозрачная кисть темы), далее ховеры не обрабатываются вовсе и меню целиком
заливается непрозрачным фоном темы.

**Механизм (LogViewer-6, процесс 8420):**

| Время | Событие | Маркер `s_glassMenuPopupHwnd` |
|---|---|---|
| 33.905 | attach главного попапа `0x80174` (type=4 Immersive) | `0x80174` |
| 35.874–37.421 | свип ховера bottom→top: `ImmersiveStart HOT` + `BLACKNESS stateId=1` — всё маршрутизируется | `0x80174` |
| 37.827 | ховер достиг верхнего пункта → открылся flyout `0x37033A` (EVENT_OBJECT_CREATE, `PrimeDeferredFlyoutThumbnail 240x108`) — его `OnAttachHooks` **перезаписал** маркер | `0x37033A` |
| 40.421/40.499 | перерисовка главного меню `wnd=0x80174` (`stateId=1`, затем `stateId=2`): `WindowFromDC ≠ маркер` → `silent-passthrough` — непрозрачные кисти NORMAL/HOT | `0x37033A` |
| 40.828 | flyout `0x37033A` detached → маркер снят (совпал с hwnd) | `nullptr` |
| 40.953 | новый flyout `0x38033A` attach (`282x149`) → маркер снова чужой | `0x38033A` |
| 42.077–45.343 | КАЖДЫЙ ховер главного меню: `silent-passthrough … wnd=0x80174` — даже после detaching `0x38033A` (42.484) маркер пуст, `WindowFromDC=0x80174` ни с чем не сверяется | `nullptr` |
| 46.765 | главный попап закрыт (`Menu_Detach (safety)`, `EnableThemeHooks: 0 (ref=0)`) | — |

Корень: **главный попап и его flyout/подменю живут одновременно** (explorer
не закрывает родительское меню при открытии дочернего), а однослотовая
переменная держит только последнего attach'ившегося. Маршрутизация ховеров
главного меню умирала в ту секунду, когда открывался первый flyout — что
визуально совпадает с «ховер дошёл до верхнего пункта» (верхние пункты — как раз
те, что открывают дочерние меню/флайауты).

**Фикс:** `s_glassMenuPopupHwnd` заменён на реестр из `kGlassMenuPopupSlots`(8)
hwnd: `MenuHandler::AddGlassMenuPopupHwnd` (дедуп по hwnd; переполнение —
замена старейшего), `RemoveGlassMenuPopupHwnd` (swap-remove; идемпотентен —
`OnDetachHooks` приходит и из `Menu_Detach`, и из WM_NCDESTROY),
`IsGlassMenuPopupHwnd`. Гейт в `MyDrawThemeBackground` (`!uxhooks`) сверяет
`WindowFromDC(hdc)` со всем реестром: главный попап остаётся маршрутизируемым,
пока жив, пока flyout'ы приходят и уходят. Вызовы `OnAttachHooks`/`OnDetachHooks`
не менялись (те же точки: ранний pre-MN attach, MN_SIZEWINDOW, `undoEarly`,
NCDESTROY, safety-detach).

**Границы:** part 10 (POPUPBORDERS) и не-оконные DC (`WindowFromDC=NULL`) —
по-прежнему passthrough; опции-гейты внутри маршрута не тронуты (см. раздел
ниже — маршрутизация падает в тот же единственный поток, что и bracket'ы).

### Зависимость отрисовки пунктов меню от опций Glass (анализ по запросу)

Единая точка принятия решения — `MyDrawThemeBackground` (UxThemeHooks.cpp):
ветка `uxhooks=1` (bracket'ы WM_PAINT/WM_PRINT/WM_DRAWITEM) и ветка `uxhooks=0`
(ховер вне bracket'ов, маршрутизируемая по реестру hwnd) сходятся в ОДИН и тот
же код после гейта. Опции интерпретируются только ниже по коду
(`ctx.immersiveStyle`, `ctx.useDarkMode`, `ctx.customRendering.*`,
`HandleDrawThemeBackground`), поэтому ховер-вызов физически не может
разойтись с вызовом внутри bracket'а — разница только в том, кто инициировал
вызов, а не в логике. Все опции — поля `MenuContext` (GlassShared
`Providers/MenuContext.h`), заполняются `OnPopupSized`/`MenuPolicy` из реестра
(`Settings.cpp: QueryMenuCustomRenderingContext`) данными владельца меню.

| Опция (лог) | Где читается | Влияние на отрисовку пунктов/частей |
|---|---|---|
| `type=4` (Immersive) | `MenuContext.type`; гейт `immersiveMenuClass`, ветка immersiveStyle, diag silent-passthrough | Не-Immersive сессии не получают ни immersive-HOT, ни glass-классов |
| `immersiveStyle=1` (`Menu\EnableImmersiveStyle`, по умолч. 1) | блок `if (ctx.immersiveStyle)` | separator/check inset +8px; `CHECKBACKGROUND` глушится; **HOT** → тема `DarkMode_/LightMode_ImmersiveStart::Menu` (маркер `DTB: ImmersiveStart HOT`) |
| `useDarkMode` (probe `TMT_TEXTCOLOR` vs `DarkMode::Menu`) | выбор темы HOT; `useDarkTheme=1` в MenuPolicy | `DarkMode_…` vs `LightMode_…ImmersiveStart::Menu`; `dark=1` в маркерах |
| `customRendering.enable=0` | immersive-HOT-гейт (`!enable`) + `HandleDrawThemeBackground` | `enable=0`: HOT рисуется темой ImmersiveStart (непрозрачный hover-фон темы поверх стекла — паритет BWM), separator/focus/DISABLEDHOT — системные DTB. `enable=1`: immersive-HOT глушится, все состояния пунктов уходят в D2D `HandleCustomRendering` (PatBlt BLACKNESS + кисти из реестра) |
| `customRendering.separator_disabled/width/color/cornerRadius` | `HandleCustomRendering` (part 15) | `disabled=1` → BLACKNESS и блокировка системы (линии нет); иначе D2D-линия, толщина = `width/1000` |
| `customRendering.hot_*/disabledHot_*/focusing_*` | `HandleCustomRendering` (part 14/27 states 2/5, part 16) | цвета/скругления/толщины D2D-заливок; `*_disabled=1` → возврат false (BLACKNESS уже залит, система блокируется родителем) |
| `ctx.border` (`BorderContext`) | `HandleDrawThemeBackground` part 10 | NC-border цвета/углы (`HandlePopupMenuNonClientBorderColors`), иначе outline 1px + системный DTB |
| `animEnable=1` | только анимация `MenuPopupIn` | на отрисовку пунктов не влияет |
| `noShadow`, `useSystemPadding`, `sysDark` | policy/подложка (DWM, NC) | на DTB-пункты не влияют |

**Состояния пункта (part 14/27) при `immersiveStyle=1, customRendering.enable=0`
(конфигурация LogViewer-6):** `stateId=1` NORMAL → BLACKNESS (стекло);
`stateId=2` HOT → ImmersiveStart-тема (маркер); `stateId=3` PUSHED → BLACKNESS;
`stateId=4/5` DISABLED/DISABLEDHOT → BLACKNESS. При `immersiveStyle=0` или
неудачном `OpenThemeData` — HOT остаётся паритетно непрозрачным actualDTB
(требование паритета BWM, не менять).

**Замечание о `GetContext()`:** контекст сессии один на процесс, но все попапы
одного владельца (главное меню + flyout'ы) получают идентичные опции —
LogViewer-6 подтверждает: одинаковые `MenuPolicy`/`Menu settings`/`OnPopupSized`
у `0x80174`, `0x37033A`, `0x38033A`. Расхождение опций между дочерним и
родительским попапом невозможно в рамках одной сессии меню explorer'а.

> **Уточнение после сравнительных логов Win10/Win11:** ниже сохранена история исследования. Выводы о «выбрасываемых тайлах», отсутствии тематической отрисовки и необходимости перерисовать пункты не доказаны. Отсутствие вызова в выбранном перехвате не означает отсутствия отрисовки. Актуальный план и зонд описаны в конце раздела.

### Меню-бар: фоны кнопок минуют маршрутизацию (LogViewer-7, 2026-12-04 03:26)

**Симптом (Win10, пользователь):** пропуски обработки кнопок меню-бара —
классическое themed-меню (Regedit `0xA02F2`: &Файл &Правка &Вид &Избранное
&Справка) при ховере/активации обрабатывается не полностью.

**Что видно в логе (процесс 8884, окно `0xA02F2`, классический UAH-путь):**

| Фаза | События | Что перехвачено |
|---|---|---|
| активация 32.599 | INITMENU ×2 → 0x91 → 0x92 ×N | `DTB partId=7 stateId=1` (фон бара, весь rect [8,31,1052,50]) → BLACKNESS (паритет BWM); текст каждого пункта — `MyDrawTextExW` под bracket'ом |
| ховер-свип 36.349–39.959 | 0x92 на пункт при смене hot-состояния | **только текст** — ноль `MyDrawThemeBackground called:` |
| деактивация 58.849 | INITMENU ×2 → 0x91 → 0x92 ×N | `DTB partId=7 stateId=2` → BLACKNESS; текст — `MyDrawTextExW` |

**Ключевой факт:** за весь капт `DrawThemeBackground` вызван лишь ДВА раза —
оба part 7 (фон бара). Фоны пунктов (part 8, состояния HOT/PUSHED/DISABLED)
не проходят через `DrawThemeBackground** вообще**. Это не эффект гейта: лог
`called:` печатается до всех проверок, а детур DTB в момент обработки 0x92
**attached** (bracket `EnableThemeHooks` открыт). Значит uxtheme данного
сборочного Win10 рисует фон кнопки меню-бара другим API — которым Glass не
перехватывает:

1. `DrawThemeBackgroundEx` — продуктовый детур существует
   (`DirectUIHooks::EnableDtbExPaintSessionDetour`), но живёт **только в
   сессии DirectUIHWND**; в процессах без DirectUI (Regedit) вызовы DTBEx
   идут мимо Glass и мимо лога.
2. Ручная заливка: `GetThemeColor` + `FillRect`/`CreateSolidBrush`/
   `GetSysColorBrush` (uxtheme может красить hot-фон кистью сам).
3. Крайний случай: фон не рисуется вовсе — тогда «пропуск» = у хот-состояния
   кнопки просто нет визуала на стеклянном баре.

**Структурные слепые зоны (зафиксированы, чтобы не путать с багом):**

- Детуры DTB/DTTEx **bracket-gated**: `EnableThemeHooks(false)` при ref 1→0
  снимает детуры — вызовы DTB ВНЕ bracket'ов невидимы и в Release, и в логе.
  Внутри bracket'а слепой зоны нет — отсюда надёжность вывода «part 8 не
  вызывается».
- Ветка меню-бара (`caller==uxtheme && part 7/8`) в `MyDrawThemeBackground`
  стоит ПОСЛЕ раннего возврата `!uxhooks` — при uxhooks=0 она недостижима;
  для не-Immersive контекста passthrough не логируется вовсе.
- Лог-строки WndCompat и GlassCore с одинаковым millisecond могут переставляться
  в капте (разные буферы) — микровпорядок bracket'ов внутри одной_ms не
  доказателен; максимумы (набор partId/stateId) доказуемы.

**Зонд (эта правка):** `DDH_MenuBarBackgroundProbe` =
`DrawThemeBackgroundEx | GetThemeColor | CreateSolidBrush | GetSysColorBrush |
FillRect` (DebugDetourHooks.h; строки `[GlassCore][DebugDetour]` с caller-модулем,
rect'ом и классом hdc-окна; вызовы из GlassCore отфильтрованы
`CallerModuleIsGlassCore`). Включение — раскомментировать строку
`SetEnabled(DDH_MenuBarBackgroundProbe, true)` в `RootWindowHooks::Startup`
(шаблон рядом с `DDH_All`), собрать **Debug x64**, снять капт: Aktivировать окно
→ ховер-свип по меню-бару → открыть одно меню → закрыть. Параллельно в
продукт добавлен dump `UAHITEM rcItem=(…) itemAction=… itemState=…` на каждый
`WM_UAHDRAWMENUITEM` — свяжет вызовы отрисовки с конкретным пунктом и его
состоянием (ODS_HOTLIGHT/ODS_SELECTED).

**Ожидания по следующему капту:**

- Строки `DrawThemeBackgroundEx … partId=8 …` (или part 7) с caller=uxtheme →
  чинить маршрутизацией DTBEx (расширить гейт меню-бара на DTBEx-путь;
  ВНИМАНИЕ: слот 22 зонда конфликтует с DTBEx-детуром DirectUI при активной
  DirectUI-сессии — в капте Regedit её нет).
- Только `GetThemeColor`/`FillRect`/`CreateSolidBrush` с rect'ом пункта →
  чинить перехватом заливки по rect'у меню-бара.
- Ни одной строки с rect'ом внутри `rcItem` пункта при смене hot-состояния →
  uxtheme фон не рисует; «пропуск» = отсутствие хот-визуала, решение отдельное
  (например, подсветка rcItem на стороне MenuOwner после DefSubclassProc).

**Round 2 — результаты зонда (LogViewer-8, 2026-12-04 03:42, GUIMenu.exe —
тестовое окно «AutoIt v3 GUI» `0x490284`, меню-бар Файл/Правка/Справка,
Debug x64, зонд включён):**

- `DrawThemeBackgroundEx`: **0 вызовов** — ветка DTBEx мертва.
- Заполнений в экранном DC меню-бара от uxtheme: **0** — все `FillRect`
  caller=UxTheme идут в **memory DC** (`hdcWin=-`), rect = размер текста
  (29×15 / 40×15 / 46×15), кисть белая (0x00FFFFFF), новый DC на каждый
  пункт → **тайлы «белый фон + текст»**, blit которых зонд round 1 не видел.
- `GetThemeColor class="Menu" part=8/14/9 prop=2403` — один раз на прогрев
  (почти чёрные цвета → похоже на текст, не фон).
- Состояния: initial `itemState=0x100` (ODS_NOACCEL), при смене фазы
  `0x180` (+0x80 = ODS_HOTLIGHT) — но **отрисовка hot-пункта идентична
  обычной** (тот же текст + один белый тайл): отдельной подсветки hot uxtheme
  этого билда не рисует вовсе.
- Фон бара по-прежнему `DTB partId=7` (stateId=1/2) → BLACKNESS — работает.

**Вывод:** uxtheme в этом билде рендерит пункт меню-бара как тайл
(белый фон + текст) в memory DC; что с тайлом дальше (blit на экран /
маска / кэш) — round 1 не показал, т.к. BitBlt не входил в маску. Отсюда
три ветки: **H1** тайл blit'ится на бар (→ белые пятна поверх стекла —
«пропуски обработки кнопок»); **H2** тайл — только маска/кэш (визуальных
пропусков из него нет — симптом в другом); **H3** текст рисуется внутрь
тайла (Glass-альфа-текст попадает в непрозрачный тайл → белые пятна с
текстом).

**Round 2 (эта правка):** в маску добавлен `DDH_BitBlt` (лог dst/src/hdcWin/rop,
вызовы GlassCore отфильтрованы); в продуктовый `MyStretchBlt` добавлен лог
перехвата (uxtheme blit'ит через StretchBlt-IAT — путь раньше был без log'а);
в лог `MyDrawTextExW` добавлен `hdc=0x%p` (корреляция «текст ↔ тайл»: если
hdc текста совпадает с memory-DC FillRect/BitBlt — верна H3). Протокол тот
же: раскомментировать `SetEnabled(DDH_MenuBarBackgroundProbe, true)` в
`RootWindowHooks::Startup`, Debug x64, капт того же теста (активация →
перерисовки → NCACTIVATE), прислать лог.

**Ожидания по round 2:**

- `BitBlt … hdcWin=0x490284` (или cls меню-бара) с src из тех же memory DC,
  что и белые FillRect, dst-rect ≈ rect'ы пунктов → **H1/H3 подтверждены**;
  фикс: чёрный фон тайла на входе (интерцепт белого FillRect в bracket'е
  меню-бара) и/или chroma-key белого на blit'е (механизм уже есть в
  `MyStretchBlt`/`iconBackgroundColorRemoval` — но строго по гейту
  «меню-бар + white-brush + text-size rect», не глобально).
- `StretchBlt uxtheme:` логи есть, BitBlt в DC меню-бара нет → blit через
  StretchBlt (его продуктовый перехват уже делает alpha-blend — добить
  chroma-key белого для тайлов).
- Ни BitBlt, ни StretchBlt в DC меню-бара нет → **H2**: тайлы не попадают на
  экран; тогда «пропуски» — в другом слое (спросить визуальный симптом:
  белые пятна / отсутствие hover-подсветки / другое).

**Границы (осознанно не тронуто):** фон бара (part 7) работает — BLACKNESS в
обеих фазах; текст пунктов работает (DrawTextExW + DrawTextWithAlpha);
паритетный opaque HOT для part 8 state 2 при `immersiveStyle=0` (BWM) не
менялся; продуктовое поведение Release-сборки не изменилось (зонд — только
`_DEBUG`, включение — опциональное).

**Round 3 — результаты зонда (LogViewer-9, 2026-12-04 03:50, GUIMenu.exe —
окно «AutoIt v3 GUI» `0x40172`, меню-бар Файл/Правка/Справка, Debug x64,
зонд включён; сценарий: старт окна → ховеры по кнопкам → деактивация):**

- `BitBlt` (маска `DDH_BitBlt`): **13 вызовов** (20 строк лога с 7 `srcPixels`):
  - 7× `dst=(0,0) 75x23 → hdcWin=0x30164 cls="Button"` — **отрисовка
    дочернего Button тестового окна**, не меню-бара: 75×23 в точности
    совпадает с `[GlassCore][Button] InvokeButtonDrawThemeBg rect=[0,0,75,23]`
    в том же ms; src `8F010FB4`/`91010C87` — кэш-плитка кнопки
    uxtheme (6 ховер-blit'ов подряд 10.026–10.307).
  - 6× `dst=(0,0) 396x276 → hdcWin=0x40162 cls="Edit"` — кэш всего client'а
    Edit-контрола (px00=0xD77800, pxMid=0xFFFFFF).
  - **0 вызовов в окно меню-бара `0x40172`** (WindowFromDC ни разу не вернул
    `0x40172` ни в одной строке зонда за весь капт).
- `StretchBlt uxtheme:` — **0 строк** → ветка round 2 «blit через StretchBlt»
  мертва.
- `FillRect`: 23 вызова, из них 18 в memory DC (`hdcWin=-`):
  - **13 — тайлы пунктов меню-бара**: 29×15 (Файл)×4, 40×15 (Правка)×5,
    46×15 (Справка)×4 — ровно по одному на каждый DrawTextExW пункта,
    белая кисть, новый DC на каждый (C9–CD…, EE–F6…);
  - 5 — тайлы Button/Static (69×17 ×4, 77×15 ×1);
  - 5 в реальные окна (4× Edit 392×272, 1× Static 77×15), outerCaller=COMCTL32
    — фоны контролов.
- **Ни один из 18 тайл-DC не появляется как `hdcSrc` ни одного BitBlt**
  (источники blit'ов — только 8F/91/D2/45/5A/5C/5D/5E: кэши Button/Edit) →
  подготовленные тайлы **выбрасываются, не доезжая до экрана**.
- **Хендлы DC переиспользуются**: `DA01139D` в один ms — paint-DC Button'а
  (`hdcWin=0x30164`) и DC Static'а (`hdcWin=0x30162`), затем тот же хендл —
  целевой DC текста меню. Корреляция «hdc → окно» в логе валидна только
  внутри одного вызова, между вызовами — мусорная.
- Текст: 13 `MyDrawTextExW` (Файл×4, Правка×5, Справка×4) при сменах
  `itemState` 0x100 → 0x140 (hot) → 0x180; hot-пункт рисует тот же белый
  тайл — отдельного hot-визуала нет нигде (подтверждение round 1).

**Вердикт: H2 подтверждён** — uxtheme не композирует тайлы пунктов меню-бара
ни в один окно-DC. «Тайловая головоломка» rounds 1–2 оказалась смешением двух
несвязанных вещей: (а) подготовка тайлов пунктов меню, которые выбрасываются
(белый FillRect text-размера внутри UAHITEM-bracket'а); (б) отрисовка
дочерних контролов Button/Static/Edit тестового окна (75×23 / 396×276 /
69×17), похожая по таймстемпам. На экране меню-бар состоит из: фон бара
(DTB part 7, BLACKNESS — работает) + текст пунктов (MyDrawTextExW →
DrawTextWithAlpha).

**Открытый вопрос:** какому DC принадлежит текст пунктов. `MyDrawTextExW`
не логировал окно DC, а хендлы переиспользуются. Если текст уходит в
memory-DC/тайл — пункты меню-бара невидимы вовсе; если в DC окна меню —
текст виден, и «пропуски обработки кнопок» = отсутствие фонов/hot-визуала
пунктов (uxtheme их не рисует — см. вердикт).

**Round 4 (эта правка):** в лог `MyDrawTextExW` добавлены `hdcWin=%p
cls="…" dcSize=%dx%d` (WindowFromDC строго внутри вызова + размер
поверхности GetObject/BITMAP). Только лог, поведение не меняется.
Протокол тот же: `SetEnabled(DDH_MenuBarBackgroundProbe, true)` в
`RootWindowHooks::Startup`, Debug x64, капт того же теста, прислать лог.

**Ожидания по round 4:**

- `hdcWin=0x40172 dcSize≈404×327` (client меню-окна) → текст виден;
  «пропуск» = отсутствие фонов/hot-визуала пунктов → чинить на стороне
  MenuOwner: рисуем фон/hot пункта в bracket'е `WM_UAHDRAWMENUITEM` после
  `DefSubclassProc` (третья ветка round 1); путь uxtheme — тупик.
- `hdcWin=-` или `dcSize` = размер текста (29×15 и т.п.) → текст рисуется в
  выбрасываемый тайл → пункты невидимы; чинить маршрутизацией текста в DC
  меню-окна (blit'а у uxtheme нет — рисовать надо напрямую).
- `hdcWin=` дочерний контрол (Button/Edit/Static) → текст меню рисуется в
  чужой DC — баг маршрутизации на стороне Glass/uxtheme.

**Границы (осознанно не тронуто):** продуктовое поведение Release не
изменилось (правка — только формат лога); зонд по-прежнему `_DEBUG` +
опциональное включение; фон бара (part 7) и путь `DrawTextWithAlpha` не
трогались; ни один API-ховер-гейт не расширялся.


### Меню-бар: сравнение Win10/Win11 и узкий ThemeRoute-зонд

`LogViewer-Win10.txt` (build 18363): DTB part 7 — 3, part 8 — 0,
DrawTextExW — 15. `LogViewer-Win11.txt` (build 26100): part 7 — 26,
part 8 — 19 (state 1: 12, state 2: 1, state 4: 6), DrawTextExW — 20.
В обоих логах помощник сообщает dark=0/COLOR_WINDOW=FFFFFF; это не
устанавливает класс темы конкретного пункта. Пользователь подтверждает
правильную отрисовку Win11. Причина различия пока не установлена.

Изменение 35d7f23 (включение ETW для themed bar) отменено: ETO-гипотеза
не была доказана. Classic-путь восстановлен без изменений.

Проверка кода:
- MenuOwnerSubclass допускает UAH только через Full/backdrop/shutdown gate;
  Begin → DefSubclassProc → scope_exit End. В логах пункты проходят этот gate.
- Begin включает DTB/DTTEx detours и DrawTextExW IAT диспетчер UxTheme;
  DTBEx в этой продуктовой группе не перехватывается.
- Стандартная строка DTB стоит до uxhooks/class/dark gates, но после
  Delphi-helper'ов. Новый зонд пишет вход **до этих helper'ов**.
- Исправление taskbar popup обрабатывает уже пришедшие вызовы DTB для
  ImmersiveStart/LightMode_/DarkMode_ классов. Оно не объясняет отсутствие
  входа part 8 в menu bar и не переносится сюда автоматически.

**Включение (только Debug x64):** в
`GlassCore/Include/Core/Intercept/DebugDetourHooks.h` установить
`kMenuBarThemeRouteProbe = true` (по умолчанию false).
Не включать прежний DDH_MenuBarBackgroundProbe или другие зондовые маски.
Захват — GUIMenu.exe, без активных DirectUIHWND: DTBEx slot 22 имеет
известный конфликт с детуром DirectUI. Это диагностическое ограничение,
а не исправленный механизм совместного владения детурами.

Зонд использует существующий ref-counted DTBEx slot только внутри UAH
bracket; DTB наблюдается в существующем продуктовом перехвате, без второго
детура на тот же экспорт. Весь новый код/состояние зонда — под `_DEBUG`.
Тег `[GlassCore][MenuThemeProbe]` должен быть виден без фильтрации:
- BEGIN/END: id внешнего UAH-события, depth вложенности, owner и COLOR_WINDOW;
  сопоставлять с соседней UAHITEM того же потока (provider не передаёт msg/rect).
- attachEx/detachEx: HRESULT транзакции; DTB/DTBEx: адреса экспортов;
  EnableThemeHooks ok: результат продуктового включения (при ошибке см. его hr-лог).
- ENTER DTB/DTBEx: HTHEME, class/classHr, DC, part/state/rect до фильтров;
  16 кадров стека с адресом и module+offset (без загрузки символов).
- RETURN DTB.original/DTBEx.original: HRESULT прямого вызова оригинала;
  DTB.handled: результат обработанной Glass ветки, **не** HRESULT оригинала.
  Вызовы оригинала из делегированных rendering-helper'ов этим маркером
  не покрываются. Зонд не вызывает отрисовку дополнительно и не меняет заливки.

С одной сборкой снять Win10 Light и Dark: перезапустить GUIMenu.exe после
смены режима, открыть окно, навести Файл → Правка → Справка, деактивировать.
Желателен короткий контроль Win11 с этим же зондом. Если part 8 не попадёт
ни в DTB, ни в DTBEx, нулевой результат не доказывает отсутствие темы:
следующий шаг — стек системной UAH-отрисовки в отладчике с символами.
После захвата вернуть переключатель false. Windows-сборка и запуск
в этой среде не выполнялись; Linux-проверки не заменяют Debug/Release build.


### Win10 custom dark: повреждение ширины menu bar (LogViewer-Win10-3)

Пользователь воспроизвёл проблему без зонда, только Win10 + тёмная кастомная
тема; без платформы меню нормально. В логе build 18363, dark=1,
COLOR_WINDOW=212121. Первые UAHITEM имеют rect:
(3,26,1575671545,45), (3,45,1575671556,64), (3,64,1575671562,83).
Общий фон part 7: (3,26,403,83), class=Menu; part 8/DTBEx не записаны.
Вызовы текста идут в DC владельца AutoIt v3 GUI, но это не доказывает
успешную/видимую отрисовку. Геометрия неверна уже до Begin draw-bracket.
Общая добавка к нормальным ширинам — зацепка, не доказательство источника.

Ревизия:
- OnOwnerMeasureItem сейчас всегда false: Policy размеры не записывает.
- OnUxHooksBegin/End для измерения только меняют флаг MenuHandler;
  сами по себе не устанавливают текстовые детуры. Поэтому отсутствие
  DrawTextExW CALCRECT-лога не доказывает отсутствие системного измерения.
- MyDrawTextExW не отделял DT_CALCRECT: при активном перехвате и uxhooks,
  lpdtp=null мог заменить шрифт и уйти в DrawTextWithAlpha/Glow/buffered paint.
  Добавлен ранний прямой orig для DT_CALCRECT, до смены шрифта и paint gates.
  Исходные аргументы, RECT, DRAWTEXTPARAMS и результат сохраняются.
  Это продуктовая правка контракта измерения (Debug и Release), НЕ заявленный
  проверенный фикс миллиардной ширины. Путь обычного рисования не менялся.

Для точечной диагностики: `GlassShared/include/MenuMeasureDiagnostics.h`,
`kEnabled=true`, Debug x64; пересобрать **GlassCore и WndCompat**.
`kMenuBarThemeRouteProbe` оставить false, старые DDH-маски не включать.
Новый переключатель только включает логи, никаких дополнительных детуров.
- [WndCompat][MenuMeasure]: ENTER/EXIT для WM_UAHMEASUREMENUITEM и
  WM_MEASUREITEM, размеры mis, для UAH также position и обе rgsizeBar;
  NATIVE — возврат DefSubclassProc. Входные rawSize/метрики могут быть ещё
  не заполнены системой: интерпретировать их только вместе с выходом.
- [GlassCore][MenuMeasure]: DT_CALCRECT, flags/count, DC/font,
  RECT до/после, result и указатель DRAWTEXTPARAMS; сохраняется LastError.
- Корневой маршрут по-прежнему допускает measure только для CtlType=ODT_MENU;
  gate не расширен. Если этих сообщений нет, это граница покрытия текущего
  лога, не подтверждение корректности размеров.

Проверка: GUIMenu.exe после перезапуска с той же тёмной кастомной темой,
открытие → три наведения. Сначала оценить, вернулась ли одна строка.
Не ограничивать ширины размером окна и не смешивать этот регресс с исходной
необработанной заливкой пунктов. После захвата kEnabled=false.

Проверки в Linux: извлечённая из исходника ветка DT_CALCRECT с mock-original
скомпилирована g++ для _DEBUG и без него; проверены один вызов оригинала,
возврат результата, выход RECT/params, null RECT/params, сохранение LastError
при включённом логе, отсутствие перехвата обычного рисования.
Это не сборка Windows DLL и не визуальная проверка.

### LogViewer-Win10-4: локализация неверной ширины в measure-bracket

Win10 build 18363, dark=1, COLOR_WINDOW=212121; HWND 0x290272.
Три WM_UAHMEASUREMENUITEM (0x94) на входе: itemWidth=0,
itemHeight=16, обе rgsizeBar нулевые. В логе `rawSize=0x16` означает
**0 на 16**, не шестнадцатеричное число (разделитель — буква x).
После DefSubclassProc и завершения bracket:

| position | mis.itemWidth | mis.itemHeight | rgsizeBar[1] |
|---|---:|---:|---|
| 0 | 3995524146 | 19 | 29 × 15 |
| 1 | 3995524157 | 19 | 40 × 15 |
| 2 | 3995524163 | 19 | 46 × 15 |

Во всех трёх случаях mis.itemWidth минус ширина bar1 равна 3995524117
(0xEE26DC15). NATIVE result=0 во всех трёх случаях; это LRESULT сообщения,
не HRESULT, поэтому само по себе не свидетельство ошибки API.
При отрисовке правые границы отрицательны: -299443147, -299443136,
-299443130; они соответствуют width+3 при интерпретации как signed 32-bit.
Общий фон part 7 уже имеет rect=(3,26,403,83), то есть три строки.

[GlassCore][MenuMeasure] DrawTextExW native отсутствует; [WndCompat][MenuMeasure]
присутствует (15 строк), MenuThemeProbe отсутствует. Поэтому исправление
DT_CALCRECT не устранило ошибочную геометрию и его участие в этом измерении
не подтверждено. Размеры текстовой составляющей bar1 выглядят штатными,
ошибка локализована в общей добавке к полной ширине при обработке measure.
Источник добавки (метрика/неинициализированное значение/другой перехват)
пока не установлен. OnUxHooksEnd только сбрасывает флаг, Policy не меняет
размеры; DefSubclassProc здесь не равен «чистая система без платформы».
Следующее различающее испытание: системный measure без флага OnUxHooksBegin
в диагностическом варианте, затем при необходимости трассировка запросов
метрик темы внутри measure. Не подменять результат формулой bar1+14.

### A/B: обход UxHooks-bracket только при измерении

Подготовлен диагностический переключатель (по умолчанию false):
`GlassShared/include/MenuMeasureDiagnostics.h` → `kBypassUxHooksBracket`.
В Debug при true оба обработчика WM_UAHMEASUREMENUITEM / WM_MEASUREITEM
пропускают свою пару provider OnUxHooksBegin/End. Пропуск симметричен и
на обычном выходе, и при раннем возврате из Policy. Policy и DefSubclassProc
сохраняют прежние пути; размеры и LRESULT не подменяются. Release всегда
выполняет прежнюю пару независимо от переключателя.

Важно: это пропуск локальной пары, а не принудительное обнуление глобального
UxHooks-состояния. Вложенный вызов может унаследовать внешний активный флаг;
другие детуры тоже остаются активны. Поэтому неизменность дефекта в таком
тесте сама по себе не исключает все зависимости от UxHooks.

Тест: kEnabled=true, kBypassUxHooksBracket=true, Debug x64, пересобрать
GlassCore/WndCompat. kMenuBarThemeRouteProbe=false, DDH-маски выключены.
Перезапустить GUIMenu.exe в той же тёмной кастомной теме Win10, открыть
окно и провести мышью по пунктам. Признак реально активного обхода:
`[WndCompat][MenuMeasure] ROUTE ... msg=0x94 skipUxBracket=1`.
Сохранены ENTER/EXIT/NATIVE и UAH bar0/bar1; обход автоматически включает
эти WndCompat-логи даже если kEnabled=false. Сравнивать с Win10-4.
После захвата вернуть оба переключателя false.

Проверка: реальные тела обоих case извлечены из исходника и скомпилированы
с mock-provider/DefSubclassProc в g++: Debug/Release × bypass=0/1.
Проверены оба сообщения, Policy early return, отсутствующий provider,
число Begin/End/native вызовов, сохранение LRESULT и выходного itemWidth.
Все четыре конфигурации прошли. Это не Windows DLL build/runtime test.

### LogViewer-Win10-5: bypass bracket не устранил геометрию

Win10 build 18363, dark=1, COLOR_WINDOW=212121, HWND 0x140082.
Все три ROUTE msg=0x94 подтверждают skipUxBracket=1. ENTER mis 0×16,
bar0/bar1 нулевые; EXIT widths=665443466/665443477/665443483, height=19,
bar1=29×15/40×15/46×15. Общая добавка равна 665443437.
UAHITEM по-прежнему на трёх строках с правыми границами
665443469/665443480/665443486. Следовательно, обход локальной пары
OnUxHooksBegin/End не исправил дефект; не объявляем это исключением всех
перехватов или внешнего UxHooks-контекста.

Ревизия выявила более раннее изменение тем платформой: TryEnableProcessDarkMode
вызывает SetPreferredAppMode (AllowDark при dark=1), RefreshImmersiveColorPolicyState
и FlushMenuThemes; Root_Attach вызывает AllowDarkModeForWindow. Это отдельный
кандидат взаимодействия с кастомной msstyles, не доказанная причина.

Новый независимый A/B-переключатель в MenuMeasureDiagnostics.h:
`kBypassWin10GuiMenuDarkModeKick=true` (по умолчанию false, только _DEBUG).
Действует только на GUIMenu.exe (сравнение имени без учёта регистра),
build 17763..21999; Win11 и другие процессы не затрагиваются.
Пропускает платформенные process app-mode/refresh/flush и window allow-dark
вызовы; не отключает установленную кастомную тему, меню-отрисовку или Glass.
Не отменяет уже выполненные вызовы: нужен новый процесс после обновления DLL.
Если разрешение имени процесса/версии не удалось, обход не применяется.

Следующий тест:
- kEnabled=true;
- kBypassUxHooksBracket=false (вернуть исходный bracket для независимого A/B);
- kBypassWin10GuiMenuDarkModeKick=true;
- kMenuBarThemeRouteProbe=false, остальные DDH-зонды выключены.
Пересобрать Debug x64 весь комплект из корня solution, включая GlassShared,
GlassCompat, GlassCore и WndCompat: ThemeHelper статически входит в несколько
DLL, обход должен действовать с первого TryEnableProcessDarkMode.
Перезапустить GUIMenu.exe под той же тёмной кастомной темой; открыть окно,
навести на пункты, деактивировать. В логе должны быть
`[GlassShared][MenuMeasure] DARKKICK bypass process=GUIMenu.exe ...`
и `DARKKICK bypass window=...`, а также ROUTE skipUxBracket=0.
Проверить ширины, число строк, видимость текста, затем фон пунктов отдельно.
Отсутствие маркеров означает, что новый A/B не подтверждён.
После проверки вернуть диагностические переключатели false.

Проверки: извлечённая функция gate скомпилирована g++/mock Windows API;
проверены toggle, границы build, регистр/точность имени, ошибка и усечение
GetModuleFileNameW. Release-исходник ThemeHelper после удаления _DEBUG
совпадает с предыдущим (кроме include и whitespace). Windows build/runtime
в этой среде не выполнялись. Если A/B не поможет, следующий шаг — трассировка
возвратов theme metrics внутри WM_UAHMEASUREMENUITEM, не подмена размеров.

### LogViewer-Win10-6: совместный dark-kick bypass нормализовал ширины

Пользователь подтвердил отсутствие бага ширины. В логе build 18363:
два DARKKICK bypass process и четыре window; process TryEnableProcessDarkMode
отсутствует. Для HWND 0xE0458 все три ROUTE skipUxBracket=0, размеры после
measure 43×19 / 54×19 / 60×19, bar1=29×15 / 40×15 / 46×15.
Добавка теперь штатная 14; UAHITEM=(3,26,46,45), (46,26,100,45),
(100,26,160,45); общий фон (3,26,403,45), одна строка.
Это положительный A/B для совместного пропуска платформенного process/window
kick; конкретный API ещё не разделён. Исходный баг фонов отдельно не закрыт:
в файле пять MyDrawThemeBackground part 7 и ни одного part 8.

Подготовлен более узкий тест без продуктового изменения:
`kEnabled=true`, `kBypassUxHooksBracket=false`,
`kBypassWin10GuiMenuDarkModeKick=false`,
`kBypassWin10GuiMenuWindowDarkModeKick=true`.
Последний переключатель пропускает только AllowDarkModeForWindow в GUIMenu.exe
на Win10; process app-mode/refresh/flush выполняются как раньше. Оба обхода
по умолчанию false, только _DEBUG. Пересобрать весь Debug x64 комплект
(GlassShared/GlassCompat/GlassCore/WndCompat), затем новый процесс GUIMenu.exe.
Ожидаемые маркеры: обычный TryEnableProcessDarkMode, DARKKICK bypass window,
отсутствие DARKKICK bypass process, ROUTE skipUxBracket=0. Та же кастомная тема.
Если ширины нормальны, process kick без window allow-dark недостаточен для
воспроизведения; если ошибочны, window-only bypass недостаточен. Не выдавать
ни один исход за доказательство конкретной неисправной системной функции.

Mock-тест извлечённого gate расширен на все четыре комбинации двух обходов:
processCall пропускается только combined; windowCall — combined или windowOnly.
Проверки build/name/failure/truncation также прошли. Windows runtime — у пользователя.

### LogViewer-Win10-7: window-only bypass недостаточен

Пользователь подтвердил повторение бага. Лог: dark=1/build18363, два обычных
TryEnableProcessDarkMode и четыре DARKKICK bypass window; process-bypass нет.
ROUTE skipUxBracket=0. EXIT widths=1478187146/1478187157/1478187163,
bar1=29/40/46, общая неверная добавка 1478187117; три строки UAHITEM.
Следовательно, пропуск только AllowDarkModeForWindow недостаточен.
В паре с Win10-6 это указывает на участие process-kick группы, но пока не
разделяет SetPreferredAppMode и refresh/flush и не устанавливает механизм
ошибки метрик внутри UxTheme.

Подготовлен обратный A/B: новый _DEBUG opt-in
`kBypassWin10GuiMenuProcessDarkModeKick=true`, все остальные bypass=false,
kEnabled=true, ThemeRouteProbe=false. Он пропускает только
TryEnableProcessDarkMode (app-mode/refresh/flush), сохраняя window allow-dark.
Те же ограничения GUIMenu.exe + Win10; по умолчанию false, Release не меняется.
Выполненный оконный вызов отмечается `DARKKICK window-call executed` (это
подтверждение вызова, не интерпретация возвращаемого BOOL как успеха).
Ожидаются process bypass + window-call executed, без window bypass,
ROUTE skipUxBracket=0. Пересобрать весь Debug x64 комплект с GlassShared и
всеми потребителями, запустить новый GUIMenu.exe в той же кастомной теме.
Не включать несколько bypass одновременно в этом тесте.
Mock gate tests проверяют все восемь комбинаций трёх переключателей и
Win10/name/failure guards; Release после исключения _DEBUG совпадает с
предыдущим исходником. Полная Windows-сборка здесь не выполнялась.

### LogViewer-Win10-8: process-only bypass достаточен в тестовой конфигурации

Пользователь подтвердил отсутствие бага. Два process-bypass, четыре
window-call executed (requestedDark=1), обычных TryEnableProcessDarkMode нет.
Все три ROUTE skipUxBracket=0, mis widths=43/54/60, height=19. Таким образом,
оконное allow-dark может остаться включённым при обходе process-группы.
Это ещё не разделяет ApplyPreferredAppMode и RefreshUxThemeAfterAppMode.

Подготовлен следующий независимый opt-in _DEBUG тест:
kEnabled=true; все прежние bypass=false;
kBypassWin10GuiMenuPreferredAppMode=true; ThemeRouteProbe=false.
Пропускается только ApplyPreferredAppMode в GUIMenu.exe/Win10; refresh/flush
и оконные вызовы сохраняются. Пересобрать весь Debug x64 комплект, новый
процесс GUIMenu.exe, та же кастомная тема. Маркер:
`DARKKICK bypass app-mode-only ... refresh/flush retained` и обычный
TryEnableProcessDarkMode (последний означает прохождение процедуры, а не
выполнение пропущенного app-mode вызова). Process/window-bypass быть не должно.
Положительный результат сузит достаточный обход до установки app-mode;
отрицательный потребует проверить refresh/flush отдельно. Не переносить
GUIMenu-only диагностический обход в Release как универсальное исправление.
Общие target/gate mock-проверки после рефакторинга прошли; Windows build/runtime
в этой среде не выполнялись. Все переключатели в репозитории false.

### LogViewer-Win10-9 и продуктовая защита custom-style app-mode

Пользователь подтвердил отсутствие бага. Два `bypass app-mode-only` при
build18363/requestedDark=1; refresh/flush оставлены в коде, оконный обход
отключён. ROUTE skipUxBracket=0; EXIT widths=43/54/60 и height=19,
bar1=29×15/40×15/46×15. Это локализует достаточный обход до
ApplyPreferredAppMode; механизм порчи метрик внутри системной темы не доказан.

Добавлена продуктовая защита (Debug И Release): при dark=true, Win10 build
18362..21999, вне high-contrast, если GetCurrentThemeName успешно вернул путь
не к штатному `%WINDIR%\Resources\Themes\aero\aero.msstyles`, не вызывать
SetPreferredAppMode. Сравнение полного пути без учёта регистра. Это явная
политика совместимости для нестандартных стилей, а не универсальный детектор
содержимого msstyles: модифицированный файл по штатному пути не распознаётся.
Не зависит от GUIMenu.exe, не ограничивает размеры, сохраняет текущий режим
процесса хоста. Refresh/flush и AllowDarkModeForWindow остаются. Win11,
light intent, high-contrast и штатный Aero сохраняют прежнее поведение.
Если путь темы/Windows получить не удалось, сохраняется прежнее поведение
и пишется warning. Обобщение защиты на другие custom styles ещё не проверено.

Маркер продуктовой ветки:
`[GlassShared][ThemeHelper] AppMode compatibility: preserve host mode ... customStyle="..."; SetPreferredAppMode skipped`.
Следующая проверка — все kBypass*=false, ThemeRouteProbe=false, kEnabled=true
только для размеров. Пересобрать весь Debug x64 комплект из корня solution,
заново запустить GUIMenu.exe в той же теме. Ожидаются продуктовый маркер,
43/54/60, одна строка; DARKKICK bypass быть не должно. Затем нужна проверка
штатной темы Win10 и Win11 на отсутствие регрессий. Исходный баг фонов
пунктов не объявлен исправленным.

Проверки: извлечённая функция политики собрана с g++/mock WinAPI, проверены
Win10/Win11/legacy границы, light/dark, high-contrast, штатный путь с другим
регистром, custom path с basename aero.msstyles, ошибки API и пустое имя.
Полная Windows Debug/Release сборка и проверка защитной ветки ещё не выполнены.

### LogViewer-Win10-10: продуктовая защита подтверждена пользователем

Пользователь: баг ширины не проявился. В логе build18363/dark=1 с темой
`After Dark CC\After Dark CC3.msstyles` присутствует продуктовый маркер
`AppMode compatibility: preserve host mode ... SetPreferredAppMode skipped`.
DARKKICK-маркеров диагностического обхода нет; все три measure ROUTE имеют
skipUxBracket=0. EXIT sizes=43×19 / 54×19 / 60×19, bar1=29×15 / 40×15 / 46×15.
UAHITEM возвращены в одну строку: (3,26,46,45), (46,26,100,45),
(100,26,160,45). Три DTB part7: state1 два раза, state2 один;
rect общего фона=(3,26,403,45). Part8 не записан.

Статус: фикс геометрии 977ed57 подтверждён на GUIMenu.exe, Win10 18363,
этой кастомной теме, без диагностических обходов. Не обобщать результат
на все темы/приложения; проверки штатной Aero и Win11 после продуктовой
правки ещё не получены. Исходная проблема фонов пунктов остаётся отдельной:
лог без part8 не определяет их визуальное состояние. Новых изменений
отрисовки по этому захвату не вносилось. kEnabled можно вернуть false.


### Очистка после подтверждения фикса геометрии

Удалены MenuMeasureDiagnostics.h, все его kEnabled/kBypass-переключатели,
GUIMenu-only диагностические функции, обходы bracket/app-mode/window и
временные MenuMeasure-логи; удалены include и записи проекта/filters.
Инструкции выше с MenuMeasureDiagnostics относятся к истории A/B-тестов
и больше не применимы к текущей версии. Переключать эти флаги не требуется.
Продуктовая PreserveCustomStyleAppMode и её маркер сохранены, как и прямой
native DT_CALCRECT в MyDrawTextExW. Обычные Begin/End измерения восстановлены
без условного обхода. Отдельный kMenuBarThemeRouteProbe остаётся выключенным:
он относится к незакрытому исследованию фонов, не к геометрии.

### API Monitor: LogViewer-Win10-11

Экспорт API Monitor, не лог платформы; 1098 записей (номера #99..1196),
колонки Module/API/Return/Error/Duration. В Module нет Glass DLL, но по
этому одному факту нельзя утверждать, что платформа не работала: настройки
фильтров неизвестны. Снимок содержит COLOR_WINDOW=FFFFFF, BTNFACE=F0F0F0.
Корень GUIMenu HWND=0xBC04C4, Edit=0x3C0406.

UxTheme caller: 22 DrawTextExW (3 CALCRECT, 19 paint), 11 BitBlt — все
396×276, 3 ExtTextOutW — ETO_OPAQUE, NULL text/count0, номера 235/332/927.
Их BkColor=15790320 (F0F0F0); встречаются после проходов трёх текстов.
Значения x=3,y=45 не доказывают геометрию заливки: ETO_OPAQUE использует
RECT, а экспорт содержит лишь указатели RECT, не значения. Нельзя считать
эти вызовы доказательством фона отдельных пунктов. При repaint/hover текстов
#479/#548/#571 и далее аналогичных ETO_OPAQUE рядом нет.

#159 GetDCEx владельца возвращает DC 0x47010BA5; далее #168/191/214
рисуют Файл/Правка/Справка с TRANSPARENT. USER32 IntersectClipRect:
(10,28,39,43), (53,28,93,43), (107,28,153,43), то есть размеры текста
29/40/46×15. #183 и аналогичные ExtTextOutW ETO_GLYPH_INDEX — вывод глифов,
а не нечитаемые/повреждённые строки.

11 BitBlt UxTheme относятся к поверхности 396×276, соответствующей Edit;
например #498 GetDCEx(Edit) → #505 compatible DC → #506 bitmap396×276
→ #536 BitBlt в этот DC. Не считать их тайлами menu bar.
В экспорте нет DrawThemeBackground/Ex, AlphaBlend, TransparentBlt,
PatBlt, StretchDIBits, SetDIBitsToDevice, GdiDrawStream/NtGdiDrawStream.
Без перечня включённых API отсутствие не доказывает, что путь не используется.
Следующий полезный материал из API Monitor: покрытие UxTheme exports и
низкоуровневого GDI draw-stream (если доступно), стек вызова перерисовки
пункта и раскрытые RECT у #235/332/927; уточнить, была ли платформа включена.
Код перехватов по этому экспорту не менялся.

### LogViewer-Win10-12: минимальное GUIMenu64.exe

PID4432/TID2236, owner HWND0x1006E4, AutoIt v3 GUI, Win10 18363,
dark=0/COLOR_WINDOW=FFFFFF. Пункты &Файл / Вид / ?; widths=43/34/19,
text sizes по FillRect=29/20/5 ×15. Три прохода: два active, один inactive.
UAHITEM записей 8, MyDrawTextExW 9; отсутствие девятой UAHITEM — ограничение
экспорта/логирования, не доказательство пропуска вызова. Состояния
0x100/0x108/0x180/0x188: 0x8 это ODS_CHECKED; HOT(0x40) в UAHITEM не виден.

DTB part7 три раза [3,26,303,45], part8 и DTBEx отсутствуют. Девять белых
FillRect (FFFFFF) в memory DC: 29×15,20×15,5×15 по три раза. В первых
парах вызов MyDrawTextExW непосредственно предшествует соответствующей
заливке; это точное совпадение текстовых размеров, не полных rect пункта.
Один реальный BitBlt: USER32.dll, 16×32, оба DC не привязаны к окну назначения
(hdcWin=-); связи с пунктами не установлено. Ранее заметные 396×276 исчезли
вместе с Edit. Ни один из девяти FillRect DC не является hdcSrc этого BitBlt.

Вывод: белые поверхности устойчиво связаны с обработкой текста, их нельзя
объявлять ни полными фонами пунктов, ни выброшенными тайлами. Отсутствие BitBlt
не исключает перенос через EndBufferedPaint/AlphaBlend/GdiAlphaBlend или иной
путь, не покрытый маской. MyDrawTextExW вызывает DrawTextWithAlpha, далее
DrawThemeContent/BeginBufferedPaint и Glow; поэтому caller=UxTheme у FillRect
может быть следствием нашего текстового конвейера. Это кандидат для
проверки стеком и состоянием до/после, не установленная причина дефекта.
MenuThemeProbe-маркеров нет: новый анализ clipping/этапов этим логом не покрыт.
Следующий приоритет: связать FillRect со стеком и буфером текста и проверить
возврат буфера на DC владельца, параллельно effective clip при очистке part7.
Новых изменений отрисовки по этому захвату не внесено.

### Перехват TMT_FILLCOLOR меню-бара по запросу пользователя

UxThemeHooks теперь включает GetThemeColor в ту же ref-counted Detours
транзакцию, что DTB/DTTEx. Экспорт разрешается до Attach; при ошибке всей
транзакции сохраняется существующий откат ref. Область подмены — thread-local
вложенность Begin/EndMenuBarUxThemeDraw (Full/backdrop gate остаётся в
MenuOwnerSubclass), дополнительно IsUxHooksEnabled. Другие потоки/обычные
popup-сессии без menu-bar bracket не перекрашиваются.

Оригинал вызывается первым и ровно один раз. Только при успешном HRESULT,
не-null COLORREF*, prop=TMT_FILLCOLOR, class=Menu:
- MENU_BARBACKGROUND: state 0/default, MB_ACTIVE, MB_INACTIVE → RGB(0,0,0);
- MENU_BARITEM: state 0/default, MBI_NORMAL, MBI_DISABLED → RGB(0,0,0).
Hot/pressed и disabled-hot/pressed сохраняют цвет. Остальные parts/classes
и все другие свойства (включая TMT_BORDERSIZE=2403) возвращаются без подмены.
Это важно и при возможном общем адресе GetThemeColor/GetThemeInt.
Совпадение с COLOR_WINDOW/BTNFACE само по себе не используется как фильтр.

Маркер: `[GlassCore][UxTheme] MenuBar TMT_FILLCOLOR part=... state=...
original=... result=... replaced=... hr=...`. Чёрный COLORREF не означает
автоматически прозрачную поверхность; визуальный эффект ещё не проверен.
Если UxTheme получает/кэширует цвет до draw-bracket или не запрашивает
FILLCOLOR, подмены не будет — отсутствие маркера не считать успешным фиксoм.

Из DDH_MenuBarBackgroundProbe убран DDH_GetThemeColor: на этом экспорте
теперь продуктовый детур. Не включать отдельно DDH_GetThemeColor/DDH_All
совместно с ним; второй диагностический detour не нужен для этого теста.
Без новых переключателей. Продуктовый код работает в Debug/Release;
для захвата маркера использовать Debug x64. Проверка: старт окна,
наведение и деактивация, отдельно сохранность hot/pressed подсветки.

Mock-тест компилирует извлечённое тело MyGetThemeColor: перебирает глубину,
UxHooks flag, parts 7/8/14, states 0..6, props 2403/3802/3803; проверяет
класс Tab/DarkMode::Menu, ошибку оригинала/class lookup, null output,
однократный original, сохранение HRESULT и LastError. Пройдено.
Windows Debug/Release build и runtime ещё не выполнены.

### LogViewer-Win10-13: после добавления FILLCOLOR-перехвата

517 строк, PID5496/TID3112, owner0x12050C, Win10 18363, dark=0,
COLOR_WINDOW=FFFFFF. 19 UAHITEM и 19 MyDrawTextExW (owner DC), 3 DTB
part7 [3,26,303,45] (два active, один inactive), part8 не записан.
Есть реальные HOT-состояния 0x140 и 0x148 (checked+hot), а не только
обычная/неактивная отрисовка. Геометрия пунктов 43/34/19 штатная.
EnableThemeHooks 22 включения и 22 выключения, ошибок detour/resolution
в экспорте нет. Но лог не содержит отдельного маркера адреса/версии нового
GetThemeColor-hook: по этим строкам одним нельзя доказать состав DLL.

MenuBar TMT_FILLCOLOR=0; общий GetThemeColor=0; FillRect=0;
MenuThemeProbe=0. Это НЕ доказательство отсутствия любого запроса цвета:
продуктовый маркер стоит после scope/property/HRESULT/output/UxHooks/class
фильтров. В принятом захвате подмена не зарегистрирована. Не путать отсутствие
старого DebugDetour GetThemeColor с отсутствием вызовов (slot12 убран из маски).
Запросы 2403 прежнего лога были при измерении; новый детур ставится только
в EnableThemeHooks, а measure-bracket сам по себе эти детуры не включает.
Кэширование до draw-bracket остаётся возможностью, не установленной причиной.
Следующая полезная диагностика — адрес установки и счётчики/входной лог
GetThemeColor до ранних выходов, с prop/hr/scope/class и причиной passthrough;
расширять подмену на все цвета/метрики на основании нулевого маркера нельзя.
По этому захвату код подмены не менялся, визуальный эффект не подтверждён.

### FILLCOLOR: диагностика до фильтров и нулевых сессий

Добавлен один opt-in `kMenuBarFillColorProbe=false` в
GlassCore/Include/Core/Intercept/DebugDetourHooks.h, только _DEBUG.
Не устанавливает новых детуров, наблюдает существующий продуктовый hook.
Для следующего теста true; ThemeRouteProbe/старые DDH-маски не нужны.
Тег `[GlassCore][FillColorProbe]`:
- HOOK: enable, HRESULT транзакции, адреса GetThemeColor/GetThemeInt,
  sameAddress, указатель оригинала/трамплина. Ненулевой HRESULT ошибки
  не считается успешной установкой; вложенное владение не переустанавливает.
- BEGIN/END: id внешней UAH-сессии, depth, HWND, calls и fillCalls;
  вложенные bracket имеют тот же id и накопленные счётчики. calls=0 при
  успешном attach означает отсутствие наблюдаемых входов на этом потоке
  в этой сессии, а не отсутствие запросов вне периода жизни детура.
- CALL: запись перед оригиналом и до продуктовых фильтров; prop/part/state,
  depth/theme/output. Не читает ещё не заполненный выход.
- RETURN: HRESULT оригинала, valueValid/rawValue (не именуем метрику цветом),
  ux/class/classHr и decision. Причины: outside-menubar, other-property,
  original-failed, null-output, ux-disabled, class-query-failed, other-class,
  part-state-preserved, candidate. candidate ещё не подтверждает подмену:
  окончательное решение остаётся в продуктовом маркере MenuBar TMT_FILLCOLOR.
Класс диагностически запрашивается только у успешного FILLCOLOR в menu-bar
контексте с output и включёнными uxhooks; E_PENDING означает «не запрашивался».

Подробные CALL/RETURN ограничены 256 вызовами на внешнюю UAH-сессию;
счётчики продолжают расти, END сообщает capped. Вспомогательные вызовы,
вложенные в диагностический lookup/logging, подавлены reentry guard и не
включены в счётчики. Диагностика сохраняет LastError. Геометрия, условия
подмены, время установки детуров и Release-код не менялись.

Проверки: Release-код после исключения _DEBUG совпадает с предыдущим.
Извлечённый MyGetThemeColor с диагностическим helper скомпилирован и исполнен
в mock-тесте с _DEBUG/probe=true, а также без _DEBUG; фильтры, результат
оригинала и LastError сохранены. Полная Windows-сборка не выполнялась.
Следующий захват: обновить GlassCore Debug x64, включить указанный флаг,
перезапустить GUIMenu64.exe, старт → наведения → деактивация. Если CALL=0,
следующее направление — время получения/кэширования свойств, не расширение
фильтра цветов. Если входы есть — decision определит конкретную преграду.

### LogViewer-Win10-14: нулевые входы, расширение времени наблюдения

18 BEGIN/END, все depth=1/calls=0/fillCalls=0/capped=0. Все 18 attach и
18 detach hr=S_OK. GetThemeColor и GetThemeInt оба 0x7FF8358D7A10,
sameAddress=1; при attach originalOrTrampoline=0x7FF7F9DB0420, после detach
восстановлен экспорт. Значит, подпись старого prop2403 как GetThemeColor
объясняется общим адресом; в текущих draw-сессиях не было наблюдаемых входов,
а не отказа фильтра FILLCOLOR/class. Кэширование вне этих сессий ещё не доказано.

При kMenuBarFillColorProbe=true (_DEBUG, по умолчанию false) существующий
продуктовый GetThemeColor detour теперь удерживается от Startup до Shutdown.
EnableThemeHooks не делает второй Attach/Detach этого экспорта, пока удержание
успешно; остальные детуры работают как прежде. При неудаче lifetime attach
остаётся обычный сессионный путь. Shutdown снимает удержание либо передаёт
его оставшемуся ref-владельцу (S_FALSE). Маркеры LIFETIME attach/detachOrTransfer.
Вне draw-scope тот же MyGetThemeColor только вызывает оригинал и пишет
наблюдение — глубина 0 по-прежнему запрещает подмену. Успешный FILLCOLOR
теперь диагностически получает class даже вне draw-scope. id=0 означает
внесессионный вызов. Лимит подробностей: 4096 вне сессии на поток между
сбросами счётчиков, 256 в сессии. Другой slot12/GetThemeInt детур не ставить.

Следующий тест: тот же kMenuBarFillColorProbe=true, остальные зонды выключены;
пересобрать GlassCore Debug x64, новый GUIMenu64.exe, старт → наведение →
деактивация. Проверить LIFETIME attach held=1, затем CALL/RETURN prop/state/hr.
События до GlassCore Startup всё ещё вне покрытия; отсутствие FILLCOLOR
не даёт права расширять подмену на TMT_BORDERSIZE/все цвета.
Условия продуктовой подмены не изменены. Mock-тесты извлечённого хука с
диагностикой и без неё прошли; Windows build/runtime не выполнялись.

### LogViewer-Win10-15: lifetime query probe и следующий surface-зонд

531 строка, PID2584, lifetime attach S_OK/held=1. Ровно три CALL/RETURN
до draw-сессий, id=0/depth=0, prop=2403 (TMT_BORDERSIZE):
part8→4, part14→20, part9→4; hr=S_OK, ux=1, decision=outside-menubar.
classHr=E_PENDING — класс не запрашивался для метрики, это не ошибка темы.
Все 17 записанных END (id4 отсутствует) имеют calls=0/fillCalls=0;
TMT_FILLCOLOR и продуктовый маркер подмены отсутствуют. Подтверждён путь
метрик до рисования, но не кэширование FILLCOLOR. Исследованный экспорт
не даёт подходящего запроса после Startup в этом захвате. Перекрашивать
2403 или убирать фильтр контекста нет оснований.

Добавлен opt-in _DEBUG `kMenuBarSurfaceProbe=false` в DebugDetourHooks.h.
Существующий FillColorProbe для следующего захвата выключить; ThemeRouteProbe
и старые DDH-маски тоже выключить. Подмена цвета остаётся как есть, новых
перехватов/заливок surface-зонд не добавляет.

Наблюдения [GlassCore][MenuSurfaceProbe]: BEGIN/END id/depth/owner,
before/after-BLACKNESS вокруг существующего PatBlt и его BOOL результата,
before/after-text-hook вокруг MyDrawTextExW (включая fallback original).
Текстовый snapshot использует копию входного RECT и выполняется после
восстановления временного шрифта благодаря порядку scope_exit. CALCRECT
не сэмплируется. Это ещё не четыре этапа полного DefSubclassProc: наблюдение
начинается в текущих хуках и не покрывает операции после их возврата.

В каждом snapshot: DC/WindowFromDC, rect, GetClipBox type/bounds,
map mode, window/viewport origins с результатами получения; GetPixel и
PtVisible в TL/TR/BL/BR углах rect, перед чтением GdiFlush. GetPixel=FFFFFFFF
означает недоступность, не белый цвет. COLORREF не содержит alpha и не равен
результату DWM-композиции. Углы текстового RECT не гарантированно свободны
от глифов; интерпретировать как контрольные точки, не доказательство заливки.
GetClipRgn/GetRegionData описывают только application clip в device coords,
до 16 прямоугольников; более сложный регион отмечен размером без дампа.
GetClipBox/PtVisible относятся к эффективной видимости, один bounding box
не доказывает отсутствие дырок. Состояние clipping не меняется; LastError
snapshot сохраняется. До 32 snapshots на внешнюю UAH-сессию.

Следующий тест: kMenuBarSurfaceProbe=true, остальные probe=false,
GlassCore Debug x64, новый GUIMenu64.exe, старт → hover → деактивация.
Сопоставить цвета/видимость до очистки, после очистки, до/после текста.
Если значений получить нельзя, не делать вывода о содержимом поверхности.
Статические проверки: Release после исключения _DEBUG совпадает с предыдущим,
diff --check и баланс разделителей прошли. Windows build/runtime здесь
не выполнялись; прежние mock-тесты цветового hook не проверяют новый GDI-зонд.

### LogViewer-Win10-16: фон уже присутствует до текстового хука

580 строк, 126 MenuSurfaceProbe. В трёх очистках part7 PatBlt ok=1;
после очистки углы rect=[3,26,303,45] чёрные. appClip=0, эффективный
GetClipBox=SIMPLE(2), [0,0,306,229], MM_TEXT, origins=(0,0), все четыре
контрольные точки видимы. Следов исключения пунктов application clip нет.
Это выборочные RGB-наблюдения: внутренние пиксели после очистки и alpha
не измерялись, поэтому не объявляем полную поверхность доказанно очищенной.

15 пар before/after-text-hook: 12 белых FFFFFF, 3 hot FFF3E5 (COLORREF,
RGB=E5F3FF). Во всех 15 парах значения четырёх точек неизменны. В первой
волне after-BLACKNESS чёрный, before-text белый на том же owner/DC, но
прямоугольники измерений разные. Уже ДО нашего текста присутствует цвет
обычного/hot фона. Поэтому версия о появлении этого цвета только внутри
DrawTextWithAlpha не объясняет наблюдаемые точки. Нужен путь заливки до
текстового хука; точный API ещё не установлен.

Следующий шаг реализован: kMenuBarSurfaceProbe теперь дополнительно
наблюдает GdiDrawStream (undocumented BOOL(HDC,ULONG,void*)). Экспорт ищется
в gdi32, затем gdi32full; при отсутствии логируется ERROR_PROC_NOT_FOUND,
никакого fallback-патча внутренних адресов. Один Debug-only detour от
Startup до Shutdown, оригинал вызывается ровно один раз с теми же аргументами.
Структура stream не читается/не меняется. Вне menu-bar scope passthrough.
Внутри: до 16 записанных вызовов на внешнюю UAH-сессию, DC/WindowFromDC,
bytes/pointer, до 12 кадров module/base/address, BOOL и LastError оригинала.
END сообщает streamLogged; это ограниченный счётчик записей, не полный tally.

Для следующего теста настройки те же: SurfaceProbe=true, FillColorProbe=false,
ThemeRouteProbe=false, старые DDH-маски выключены. GlassCore Debug x64,
новый GUIMenu64.exe. Проверить STREAM attach armed=1, затем STREAM enter/
return в порядке относительно before-text-hook. Отсутствие входов означает
лишь непопадание в выбранный экспорт; не доказательство отсутствия системной
рисующей операции. Не подменять stream по этим наблюдениям.
Mock-компиляция извлечённого wrapper: аргументы, однократный оригинал,
TRUE/FALSE, LastError, scope/cap прошли. Release после исключения _DEBUG
совпадает с предыдущим. Windows-сборка/ABI на целевой системе ещё не проверены.

### LogViewer-Win10-17: GdiDrawStream перед текстом каждого пункта

989 строк, 30 STREAM enter и 30 return, все bytes=96/result=1. По два
вызова в 15 item-сессиях на DC владельца 0x1907E6; общие bar-clear сессии
id1/5/15 имеют streamLogged=0. В сессии id9 (hover Файл) обе пары stream
выполнены до TEXT/before-text-hook, где уже FFF3E5. Это конкретный путь,
согласующийся с появлением фона до текста, но вклад каждого вызова ещё
не измерен. Stack: UxTheme+0x11D4E → +0x120BD → +0x11315 (первый) или
+0x11597 (второй) → +0xC7A9 → +0xBFF1 → USER32. Адреса без символов
не дают права присваивать внутренним функциям имена.

SurfaceProbe расширен без нового переключателя: до/после каждого stream
считывает TL/center/BR первых 8 пунктов реального HMENU. GetMenuItemRect
возвращает screen rect, GetDCOrgEx переводит в device, DPtoLP — в logical.
В лог идут rect/origin/item/видимость центра; при недоступности геометрии
снимок пропускается. Центр может содержать старый текст: интерпретировать
изменения с учётом этого. COLORREF не измеряет alpha/композицию DWM.

До оригинала снимается до 96 байт payload через ReadProcessMemory своего
процесса; readOk/copied и DWORD-дамп с offset. Никаких разыменований полей
как указателей, реконструкции неизвестного ABI структуры или изменения
данных. Original всё ещё вызывается один раз. Стек теперь только для
первого вызова ранних сессий (id<=4), чтобы освободить лог для payload и
пикселей. Лимит 16 stream-записей на сессию остаётся. Назначение: отличить
изменяющую фон операцию от рамки/второго прохода, затем изучить параметры
нормального/hot варианта; не блокировать оба вызова вслепую.

Следующий тест без изменения флагов: SurfaceProbe=true, остальные false;
пересобрать GlassCore Debug x64, перезапустить GUIMenu64.exe, старт → hover
по трём пунктам → деактивация. Нужны STREAM payload/DWORD/pixels.
Mock wrapper с фиктивным чтением памяти: args/result/однократный вызов/
LastError/scope/cap прошли; новый GDI geometry helper этим mock не проверен.
Release после исключения _DEBUG идентичен. Windows build/runtime не выполнены.

### LogViewer-Win10-18: первый stream перерисовывает фон, второй — hot overlay

Прямое наблюдение id2: до call1 TL/C/BR пункта Файл=0/0/0; после call1
FFFFFF/FFFFFF/F2F2F2, остальные два пункта остаются чёрными. После call2
эти точки не изменились. То же для Вид/?. В hover id9 call1 восстанавливает
FFFFFF/FFFFFF/F2F2F2, call2 меняет их на FFE8CC/FFF3E5/F5DEC2; соседние
пункты не изменены. Это локализация повторной отрисовки фона в GdiDrawStream,
а не в GetThemeColor/нашем тексте. Отдельные углы/центр не доказывают поведение
всех пикселей, но переход на фоне конкретного вызова зарегистрирован.

Полные payload96: magic44727753, DWORD по offset12..24 совпадают с item rect;
call1 offset40..52 совпадают с rect всего бара [3,26,303,45], call2 — пункта.
В call1 bitmap-подобное поле offset32=0085132D, call2=0085132F; handle не
хардкодится. Фрагменты source-подобных координат call1 меняются active/inactive,
поэтому не объявлять все поля структуры расшифрованными. Дампы местами
неполны: для mock использованы только 22 полных payload из экспорта.

Добавлен эксперимент kMenuBarStreamBackgroundTrial=false, только _DEBUG,
требует SurfaceProbe=true. Действует только build18363, caller UxTheme,
активный menu-bar scope+uxhooks, bytes96, точные наблюдавшиеся magic/header/
параметры background (offset72..88: 1,1,1,9,15), low32 HDC соответствует dc.
Проверяет WindowFromDC/menu, MM_TEXT и нулевые org, DC origin совпадает с
window origin. Full destination должен совпасть с GetMenuBarInfo.rcBar,
clip — с одним реальным GetMenuItemRect, целиком внутри бара. Без совпадения
или при ошибке чтения/геометрии — оригинал. Совпавшая операция заменяется
PatBlt(BLACKNESS) только на rect пункта с существующим clip; при неудаче
PatBlt — fallback original. Это НЕ блокировка «первого вызова по номеру».
Второй stream не совпадает с этими условиями и остаётся native, включая hover.

Маркер `STREAM TRIAL background item=... BLACKNESS ok=1`, return replaced=1.
Для теста SurfaceProbe=true, StreamBackgroundTrial=true, прочие зонды false;
GlassCore Debug x64, новый GUIMenu64.exe, старт/hover/уход с hover/деактивация.
Оценить стекло normal, сохранность hot и текста. На других сборках/темах
совпадение не обещается; пока НЕ переносить недокументированный layout в
продуктовый Release. Механизм alpha эффектом чёрного требует визуального теста.

Mock matcher на 22 полных payload из реального лога распознал background,
отклонил second pass и неверный magic; геометрия в mock фиксированная как
в захвате. Release-код после исключения _DEBUG совпадает с предыдущим.
Windows build/runtime нового эксперимента здесь не выполнялись.

### LogViewer-Win10-19: эксперимент 06ba126 принят пользователем

Пользователь выполнил тест и подтвердил успех. Экспорт содержит 1117 строк,
PID964/TID1052. Зарегистрированы 15 `STREAM TRIAL ... BLACKNESS ok=1`
для item0/1/2 (id2–4,6–14,16–18). Для каждого из этих id имеются два return:
первый replaced=1, второй replaced=0; все result=1, lastError=0. Таким образом,
распознанные фоновые операции заменены, второй проход сохранён оригинальным.

В id2 после замены и после второго прохода TL/C/BR всех трёх пунктов равны
0/0/0 — повторной белой заливки в этих точках нет. При hover id9 после
замены точки item0 остаются нулевыми; оригинальный второй проход меняет их
на COLORREF 00331C00/001A0E00/00331C00, соседние пункты остаются нулевыми.
Это показывает, что overlay продолжает рисоваться поверх очищенного фона;
его RGB закономерно отличается от наложения на белую базу в Win10-18.
В id16 после обоих проходов точки всех пунктов нулевые.

Визуальный успех — подтверждение пользователя, не локальная Windows-проверка
агента. GetPixel всё ещё не измеряет alpha. Приёмка относится к данному
Debug-эксперименту с ограничением build18363; Release остаётся без stream-fix,
поддержка других сборок/тем этим тестом не установлена. Геометрический guard
и текстовые hooks не изменены. Входной лог после сохранения выводов удалён.

### Перенос принятого stream-fix в рабочий путь

После приёмки Win10-19 рабочий matcher и MyGdiDrawStream вынесены из _DEBUG.
Startup/Shutdown устанавливают/снимают один lifetime-detour независимо от
диагностических флагов, только для build18363 x64 (проверенная конфигурация).
На Win11, других сборках и x86 новый detour не устанавливается. Проверки
payload/caller/реального меню и PatBlt по item rect сохранены. При несовпадении
или ошибке — оригинал. Перехват не меняет stream, геометрию или текст.

Удалён kMenuBarStreamBackgroundTrial. Для обычной работы все диагностические
флаги оставлять false: исправление включено как в Debug, так и в Release.
SurfaceProbe включает только снимки/дампы, не управляет исправлением.
Добавлен TLS reentry guard; вне menu-bar scope и при рекурсии — прямой original.
Перед original восстанавливается входной LastError; возвращаются его BOOL и
LastError. Успешная замена сохраняет входной LastError и возвращает TRUE.

Проверены g++ mocks извлечённых рабочих matcher и Release-wrapper: совпадение,
second pass, неверные magic/геометрия/размер/caller, null, отсутствие scope,
другая сборка ОС; original вызывается один раз при fallback, ни разу при
замене; BOOL/LastError и reentry проходят. Проверен баланс препроцессора и
`git diff --check`. Это не Windows build: новая интеграция Debug/Release без
зондов ещё требует Windows-проверки. Поддержка других Win10 builds намеренно
не расширена на основании одного теста. CLAUDE.md и build SKILL.md в текущем
checkout отсутствуют; локальная Windows-сборка в этом окружении не выполнялась.


### LogViewer-Win10-20: отрицательный результат After Dark CC1

702 строки, GUIMenu64.exe, PID5608, UI TID964, Win10 build18363 x64 Debug.
Тема `After Dark CC1.msstyles`, dark=1, COLOR_WINDOW=212121; AppMode guard
сработал, SetPreferredAppMode пропущен. Рабочий MenuStreamBackground attach
успешен: hr=0, armed=1. В захвате 15 записей MyDrawTextExW, три DTB part7;
видимые rect пунктов [3,26,46,45], [46,26,80,45], [80,26,99,45] сохраняются.
Пользователь сообщает отрицательный результат фона в тёмной теме.

Записей GdiDrawStream ENTER/RAW/RETURN нет. armed=1 доказывает установку,
но НЕ срабатывание matcher или причину отказа. Отсутствие trace при выключенном
зонде НЕ доказывает отсутствие stream-вызовов. Возможное отличие параметров
payload от светлой темы — гипотеза; размеры/поля фильтра пока не ослаблялись.
Не приписывать этой теме доказанные два прохода без захвата её пакетов.

Для следующего теста добавлено временное автоматическое включение только
DDH_GdiDrawStream: только _DEBUG, только GUIMenu64.exe и только после успешного
attach рабочего stream-hook (следовательно, build18363 x64). Один ref удерживается
до Shutdown, отключается только успешно полученный ref. Общая настройка
зонда остаётся opt-in для остальных приложений. Маркер:
`[MenuStreamCapture] enable hr=0x00000000 held=1 host=GUIMenu64.exe`.
Новый экспортный detour не добавляется — используется seam рабочего hook.

Проверка пользователем: собрать Debug x64, новый запуск GUIMenu64 на той же
After Dark CC1; первоначальная отрисовка, hover, уход с hover, деактивация.
Никаких ручных переключений масок для этого теста не требуется. Нужны
GdiDrawStream ENTER/RAW/RETURN с replaced, чтобы сравнить с проверенным
светлым payload. Исправление фона пока не менялось, геометрический guard и
текст не затронуты. Release после удаления _DEBUG совпадает с предыдущим;
`git diff --check` пройден. Windows build/runtime здесь не проверены.
Исходный лог удалён после сохранения выводов.


### LogViewer-Win10-21: убрана привязка matcher к параметрам темы

1080 строк; захват включён held=1. Получены 24 полных payload по 96 байт,
24 RETURN result=1/lastError=0/replaced=0. В 12 пакетах destination совпадает
с полным баром [3,26,303,45], clip — с одним из трёх пунктов. В остальных
12 destination совпадает с самим пунктом. Все вызовы приходят из UxTheme.
У прохода полного бара offset72..88 = 5/1/1/1/1 вместо прежнего 1/1/1/9/15;
у прохода пункта = 5/4/4/4/4. Прежний фильтр однозначно отвергал базовые
пакеты по этим параметрам. Это доказывает причину отказа matcher, но не
заменяет визуальную проверку нового результата на тёмной теме.

Начатая правка с дополнительным профилем и source-like размерами 19/13/26
отменена до коммита по замечанию пользователя. Ни эти числа, ни старые
тематические значения 1/1/1/9/15 теперь не участвуют в matcher.
Оставлены общий наблюдавшийся header, размер пакета/HDC, caller/scope/build
и геометрические проверки по живому меню. Источник и поля offset72..88
не интерпретируются. Базовый проход определяется как destination всего бара
при clip, равном реальному пункту и целиком лежащем внутри бара. При равенстве
clip и destination — fallback, поскольку проходы геометрически неразличимы.
Адреса, номера вызовов, размеры пунктов и имя msstyles не используются.

g++ mock полной извлечённой функции: 12 полнобарных пакетов принимаются,
12 item-pass отклоняются; те же результаты при произвольных значениях
offset56..88. Проверены другие размеры/положение бара и пункта, неверные
rect/header, неоднозначный пункт во весь бар, отсутствие scope/ux, другая
сборка ОС и отказ PatBlt. Геометрические WinAPI замоканы; это не Windows-тест.
Автозахват GUIMenu64 Debug пока оставлен для проверки replaced и визуального
результата: старт, hover, уход с hover, неактивное окно. Геометрический guard
и текст не изменены. Входной лог после сохранения выводов удалён.


### Подготовка к слиянию после приёмки 6dc028b

Пользователь подтвердил успех исправления на тёмной теме. Удалены все
временные меры этой итерации: привязка к GUIMenu64.exe, автоматическое
SetEnabled(DDH_GdiDrawStream), s_streamCaptureHeld и enable/disable-маркеры.
Исторические инструкции об автоматическом захвате выше больше не действуют.
Рабочий matcher не менялся: live geometry вместо параметров конкретной темы.

По отдельному запросу пользователя сохраняется повторно используемый зонд
DebugDetourHooks (бит40) и его Begin/End seam в _DEBUG: только ручной SetEnabled
включает наблюдение. Это постоянный диагностический инструмент, не временный
захват. В Release seam отсутствует. Установка рабочего hook остаётся lifetime
Startup/Shutdown; обсуждавшийся переход на сессионный attach не выполнялся.

Проверены отсутствие временных символов/имени тестового процесса в рабочем
файле, неизменность matcher и Release-кода относительно принятого 6dc028b,
а также git diff --check. Windows-сборка после очистки здесь не выполнялась.


### Окончательная очистка перед слиянием (уточнённое требование)

Сохранён самостоятельный `DDH_GdiDrawStream = 1ull << 40` рядом с
DDH_DrawThemeBackground. Бит входит в DDH_All, слоты 0..40, номера других
битов не менялись. Зонд реализован целиком внутри DebugDetourHooks.cpp:
собственный HookGdiDrawStream, разрешение gdi32/gdi32full, обычные ref-counted
attach/detach через SetEnabled. Выключен по умолчанию, в Release отсутствует.

Удалены публичные BeginGdiDrawStreamTrace / EndGdiDrawStreamTrace, все их
вызовы из UxThemeHooks и include диагностического заголовка в рабочем файле.
Нет ProductOwnsDrawStream, общего флага наблюдения, seam или автоматического
включения в тестовом процессе. Рабочий MyGdiDrawStream независим от диагностики.

Зонд логирует caller/DC/HWND/bytes, ограниченный сырой снимок первых 96 байт
до original, затем BOOL/LastError; он не знает о replaced и решениях matcher.
Оригинал вызывается ровно один раз с неизменными аргументами. TLS guard
подавляет вложенное логирование, LastError сохраняется вокруг диагностики.

Как и другие самостоятельные экспортные зонды, **не включать одновременно
с рабочим detour того же экспорта**: прежний совместный режим сознательно
удалён вместе с observation seam. В частности, на Win10 18363 x64 рабочий
UxThemeHooks уже удерживает этот экспорт после Startup; для отдельного
исследования зонд используют в конфигурации без этого рабочего перехвата.
Автоматического переключения владельцев нет. На других сборках, где рабочий
stream-hook не устанавливается, зонд включается обычным SetEnabled.

Проверки: g++ mock извлечённого HookGdiDrawStream — аргументы, один original,
BOOL/LastError, ограничение96, ошибка чтения, reentry; отсутствие удалённых
символов и диагностических зависимостей в рабочем файле, маски0..40 и
attach/detach slot40, git diff --check. Windows build/runtime здесь не проверены.

### LogViewer-Win10-22: смещение текста push buttons при hover

Новая задача, не menu-bar: GUIMenu64, диалог с тремя Button, PID5680/TID7328.
674 строки. Пользователь сообщает смещение текста при наведении в тёмной
теме на Win10. В 43 Overall_MyDrawThemeText записи part1 входной rect всегда
[3,3,72,20], flags100025; states: normal1 — 20, hot2 — 13, default5 — 10.
Фон имеет rect[0,0,75,23], Alpha35. В начале hover одна paint-сессия содержит
оба состояния, затем идут paint без нового DTT — согласуется с анимацией
comctl32. Это не доказательство, что анимация является причиной дефекта.
Входной rect не меняется, поэтому править размеры/вводить смещения по этому
логу необоснованно. Данные о координатах DC/шрифте и результирующем ink отсутствуют.

Добавлена временная _DEBUG диагностика только BP_PUSHBUTTON в фактически
наблюдаемом Overall_MyDrawThemeText → DrawThemeContent → DTTEx пути.
Маркер ButtonTextPlacement: HWND/state, HRESULT DTTEx, source/buffer DC,
input rect, font handles, высота/ascent с success-флагами, map/origins DC,
локальный bounding rect всех ненулевых alpha-пикселей после DTTEx.
Alpha bbox включает возможные тени/glow, не равен чистому bbox глифов.
Скан ограничен 4 млн пикселей и 128 записями на поток; LastError сохраняется.
Размеры берутся из входного rect и stride, не из чисел тестового захвата.
Существующий draw-call не заменён и не добавляется повторно. Никаких новых
Detours/масок и связи с menu-bar; UxThemeHooks не изменялся.

Следующий тест: Debug x64, новый процесс, тот же диалог и та же тема,
первые наведения/уход с кнопок; нужны ButtonTextPlacement и соседние DTT/state.
Цель — отделить различия буферной отрисовки текста от последующего переноса
анимации. Изменение является диагностикой, не заявленным исправлением.
Проверены git diff --check, баланс _DEBUG и неизменность Release-пути (кроме
имён неиспользуемых callback-параметров и void-casts). Windows-компиляция и
runtime здесь не выполнялись. Исходный лог после сохранения выводов удалён.

### LogViewer-Win10-23 + button.jpg: текст стабилен, очищаем предыдущий фон кадра

248 строк, PID2692/TID5368. Пользователь уточнил: дефект только у активного
окна, у неактивного не воспроизводится. На изображении видны наложенные
надписи, не только одиночный сдвинутый текст. Изображение не удаляется.
22 ButtonTextPlacement записи: все HRESULT0, rect[3,3,72,20], один и тот же
font в source/buffer, height13/ascent11, MM_TEXT. Source WO/VO=(0,0),
buffer WO=(3,3), VO=(0,0). У каждой кнопки bbox и число alpha-пикселей
стабильны между normal/hot/default и после деактивации:
- 05B04CE: bbox[9,5,60,15], 271 пиксель;
- 0220582: bbox[14,5,54,15], 209;
- 0450436: bbox[3,5,65,15], 320.
Это не побитовое сравнение глифов, но гипотеза изменения позиции/шрифта в
нашем текстовом буфере не подтверждается. AlphaActive=35, AlphaInactive=0.

В DrawThemeBackgroundWithConstantAlpha для 1..254 применяется source-over
без очистки destination; старые пиксели получают вес (1-alpha/255).
При alpha0 helper делает BLACKNESS, что согласуется с отсутствием симптома
в неактивном окне. Это конкретный механизм сохранения старой надписи при
повторном использовании DC, но окончательное подтверждение причины —
визуальный тест исправления, а не одни bbox-снимки.

Правка локальна в InvokeButtonDrawThemeBg: native GK::Button, не ownerdraw,
BP_PUSHBUTTON, effAlpha1..254 — сначала BLACKNESS по вычисленному drawRect
(pRect∩pClipRect), затем прежний alpha-helper. Существующий clip DC действует.
Ошибка PatBlt — original; ошибки helper сохраняют прежний original fallback.
Никаких фиксированных размеров/смещений, изменения текста или выключения
анимации. Alpha0/255, checkbox/radio/groupbox, WinForms и ownerdraw не затронуты.
Общий helper не изменён: другие потребители могут рассчитывать на source-over.

Временная ButtonTextPlacement диагностика удалена — данные сохранены здесь.
Проверен g++ mock извлечённой ветки: область применения, границы alpha,
геометрия, fallback при отказе PatBlt; численно проверено удержание старых
пикселей source-over. git diff --check пройден. Windows-сборка/runtime здесь
не выполнялись. Нужна проверка тех же кнопок: активное окно, быстрые hover/
уход, нажатие, затем неактивное окно; фон должен сохранить заданную прозрачность,
текст — не двоиться. Исходный лог удалён после сохранения выводов.

### Push-button backdrop: родитель вместо пустой чёрной подложки

Пользователь подтвердил устранение двоения правкой 7f499b3 и запросил
восстановление цветного родительского фона через DrawThemeParentBackground.
В существующем alpha-пути Button/WinForms_Button для push-like тематических
частей при alpha<255 теперь восстанавливается фон родителя перед новым кадром.

RestoreButtonParentBackground получает HWND из сессии (не WindowFromDC,
который может быть null для анимационных DC), SaveDC, ограничивает clip
вычисленным drawRect, сбрасывает старые пиксели BLACKNESS и вызывает
DrawThemeParentBackground(hwnd, dc, &rect). Чёрный сброс — только начальное
состояние для стеклянного родителя, который намеренно ничего не закрашивает;
цвет/изображение родителя затем рисуется поверх. После вызова DC восстанавливается.
При отказе SaveDC/clip/clear/parent — native DTB fallback.

Alpha1..254: затем прежний alpha-helper накладывает фон кнопки поверх родителя.
Alpha0: возвращается родительский фон, generic helper не вызывается, иначе
он снова стёр бы его BLACKNESS. Alpha255: прежний native DTB-путь.
Родитель рисуется каждый кадр, чтобы не накапливать старый текст. Геометрия
текста и native-анимация не меняются. Это путь push-like Button/WinForms_Button;
отдельная Delphi BitBtn реализация и не-alpha checkbox/radio/groupbox здесь
не перерабатывались.

DrawThemeParentBackground может синхронно вызвать рисование родителя.
TLS guard на это время отправляет Button DTB/text/FillRect/brush/color/BitBlt/
DrawEdge hooks в original, чтобы они не превращали фон родителя в фон кнопки.
Новые перехваты не устанавливаются, стек сессий не очищается и не подменяется.

Проверен g++ mock извлечённого helper: порядок clip→clear→parent, восстановление
DC/guard, отказ каждого шага, рекурсия; source check alpha0 bypass.
git diff --check пройден. Windows build/runtime здесь не выполнялись.
Проверить: цветной/рисованный и стеклянный родитель, alpha0/частичная/255,
активное/неактивное окно, hover/уход/нажатие; отсутствие возврата двоения.

### LogViewer-Win10-24: источники чёрной подложки Button после parent draw

Задача пользователя: сначала найти источники чёрного в кнопках; футер
рассматривать после этого. Изменений поведения футера/кнопок на данном
этапе аудита нет. 263 строки, PID2980/TID4948. В captured Alpha-ветке
20 записей effAlpha35 и 7 effAlpha0; 26 Button DTT. Нет записей Button
DrawTextExW/ExtTextOutW, PatBltOrig, parent HRESULT или родительских
WM_ERASEBKGND/WM_PRINTCLIENT. Отсутствие последних не исключает вызов:
в коде нет активной соответствующей трассировки. button-2.jpg сохранён.

Карта источников:
1. ButtonHooks::RestoreButtonParentBackground — явный BLACKNESS перед
   DrawThemeParentBackground, введённый a461f8e. Если родитель ничего не
   рисует или сам чернит, эта база остаётся. SUCCEEDED(parent API) не
   гарантирует восстановление видимого цветного фона/альфы.
2. WndCompat/Root/RootSubclass.cpp, WM_ERASEBKGND: в Full при разрешённом
   backdrop и не layered (с отдельными исключениями) PatBlt(BLACKNESS) по
   clip DC и return1 вместо штатного erase родителя.
3. Там же WM_PRINTCLIENT: lParam==PRF_CLIENT, Full, разрешённый backdrop,
   подходящий root/WinForms/NetUI/MMC — BLACKNESS по clip и returnTRUE.
   Это отдельный путь, который может выполняться внутри parent API.
4. Там же WM_CTLCOLORBTN/WM_CTLCOLORDLG/WM_CTLCOLORMSGBOX: после DefSubclassProc
   SetBkColor(0) и BLACK_BRUSH вместо возвращённой родителем кисти.
   TLS g_drawingButtonParent в GlassCore НЕ защищает эти WndCompat-ветки.
   Именно этот пробел в предыдущей правке необходимо учитывать: подавлены
   только ButtonHooks, но не обработчики сообщений родительского окна.
5. ButtonHooks::Overall_MyFillRect — системные BTNFACE/WINDOW/BLACK_BRUSH
   превращаются в BLACKNESS; GetSysColor/Brush подменяют фон на 0/black.
   Во время RestoreButtonParentBackground эти Button-hooks уже bypassed
   через g_drawingButtonParent. Вне parent-вызова они остаются активны.
6. ButtonHooks::Overall_MyDrawTextExW — BLACKNESS по текстовому rect;
   Overall_MyExtTextOutW — BLACKNESS для ETO_OPAQUE. Эти маршруты в данном
   захвате не зарегистрированы; наблюдается DTT → DTTEx, нельзя приписывать
   этим двум очисткам текущий симптом. В частности, DTT-путь сам не содержит
   PatBlt по целевому текстовому rect.
7. ButtonHooks::OnWinFormsButtonAfterBeginPaint — BLACKNESS по rcPaint,
   только WinForms_Button; InvokeButtonDrawThemeBackgroundImpl вне alpha-пути
   также чернит WinForms_Button/ListBox. Не подтверждены для native диалога
   этого захвата. DelphiBitBtnParentBg отдельно заменяет parent background
   на BLACKNESS, но относится к другому классу контролов.
8. Shared::DrawThemeBackgroundWithConstantAlpha alpha0 чистит BLACKNESS,
   но после a461f8e успешная alpha0 parent-ветка возвращается ДО helper.
   Поэтому это не последующая очистка успешно восстановленного родителя
   в рассматриваемом push-alpha пути. При 1..254 helper делает AlphaBlend,
   не содержит последующего BLACKNESS на destination.

Вывод: в коде найден прямой источник и несколько независимых путей
перехвата фона родителя; точный исполнившийся путь внутри parent API этим
логом не доказан. Следующая коррекция должна учитывать scoped parent-print
на границе GlassCore/WndCompat, а не глобально отключать очистку root или
изменять цвета футера. Нельзя объявлять DrawThemeParentBackground невызванным
по внешнему виду кнопки. Также RGB без alpha не доказывает непрозрачность.
Исходный лог удалён после сохранения результатов; изображение не удалялось.

### Dialog footer ownership probe (Win10)

Кадр `button-2.jpg` показывает кнопки с локализованными подписями «Прервать»,
«Повтор», «Пропустить». Это похоже на стандартный Abort/Retry/Ignore dialog
(`MessageBox`/`#32770`), но crop не позволяет отличить его от TaskDialog или
самописного диалога. Поиск исходников не нашёл универсального renderer/footer
для диалогов. Единственный явный footer painter в WndCompat —
`PaintTextVisualTuningFooterBar` (`RootSubclass.cpp`): только внутреннее окно
GlassSettings `GlassSettingsTextVisualTuningDlg`, `WM_ERASEBKGND`, тема
`Explorer::ControlPanel`, part 12, нижние 45 px. Это не следует переносить на
обычные диалоги.

Другие потенциальные владельцы/подложки:
- `RootSubclassProcShared` чёрнит клиентский DC подходящего root на
  `WM_ERASEBKGND`; для `WM_CTLCOLORDLG`/`WM_CTLCOLORBTN` возвращает
  `BLACK_BRUSH`; подходящий `WM_PRINTCLIENT(PRF_CLIENT)` также заливает clip
  чёрным. Все три — общая политика окна, не выделенный footer painter.
- `RootWindowHooks::ClassifyRootWindow` назначает `USER32.dll!CreateSolidBrush`
  для USER32/#32770; при paint root включает IAT hooks точки входа процесса.
  `RootGdiHooks.cpp` меняет системные цвета/кисти под Glass. Значит стандартный
  dialog manager/EXE остаётся возможным владельцем заливки.
- `DirectUIHooks::My_DrawThemeBackgroundEx` для theme class `TaskDialog`
  возвращает `BLACKNESS` вместо темы на `(part 1 или 8, state 0)`. Если окно
  окажется TaskDialog, это конкретный перехваченный theme path, который надо
  сопоставить с фактическим rect/WindowFromDC; сам crop этого не доказывает.

Восстановлены ручные парные комментарии `SetEnabled(DDH_GdiDrawStream, true/false)`
в `RootWindowHooks::Startup/Shutdown`. По умолчанию probe остаётся отключён.
Не включать его одновременно с product-detour того же экспорта; проверить
ограничение для тестовой ОС/build перед раскомментированием.

Добавлена только Debug-диагностика, без изменения поведения:
- `[WndCompat][DialogPaint]` записывает `#32770`/`TaskDialog` и сообщения
  `WM_PAINT`, `WM_ERASEBKGND`, `WM_PRINTCLIENT`, `WM_CTLCOLOR*`; включает HWND,
  DC/WindowFromDC, clip, режим/Glass backdrop и исходную/возвращённую кисть.
  Маркеры `handled=glass-black-erase`, `handled=glass-black-printclient` и
  `handled=black-brush` точно отмечают наши короткие чёрные пути.
- `[GlassCore][DirectUI][DialogPaint] DTBEx` для TaskDialog добавляет caller,
  DC/window, part/state/rect и флаг `glassBlackout`.
- существующий `[GlassCore][UxTheme]` лог `DrawThemeBackground` уже показывает
  тему/part/state на passthrough; stream probe — caller и HWND для внутренних
  GDI stream вызовов.

Дальнейший захват: Debug x64, на тестовой машине открыть тот же диалог,
дождаться начального кадра, затем отдельно вызвать repaint футера (например,
перекрыть/открыть окно) и навести pointer на кнопку. Сопоставить строки по
HWND и времени. Если `#32770` + `WM_ERASEBKGND` имеет маркер black-erase,
подложку для root создаёт политика RootSubclass; если его нет, проверить
`WM_CTLCOLORDLG` и USER32 brush/GDI stream; если `TaskDialog` — сравнить DTBEx
part/rect с областью footer на скриншоте. Не включать все DDH слоты сразу:
продукт уже перехватывает некоторые те же exports. Windows build/runtime здесь
не выполнялись; точный владелец конкретного footer ещё не доказан без нового
теста и корреляции HWND/rect.

### Изменение цели: чёрная Glass-база, не DrawThemeParentBackground/footer alpha

Решение пользователя 2026-12-04: убрать DrawThemeParentBackground из native
push-button пути; не вводить alpha-renderer футера; на Win10 найти реальный
последующий painter футера и для Glass очищать его чёрным. Предыдущий раздел
«Push-button backdrop: родитель вместо пустой чёрной подложки» описывает
историческую правку a461f8e и больше не является целевой реализацией.

В ButtonHooks DrawThemeParentBackground и его TLS-рекурсионная обвязка удалены.
Для native `GK::Button`/`BP_PUSHBUTTON`, effAlpha 1..254, область текущего
кадра заново очищается BLACKNESS по live drawRect с сохранением clip DC, затем
используется прежний constant-alpha helper. Это сохраняет исправление ghosting
из 7f499b3, но чёрный теперь намеренно служит Glass-базой. Alpha0 helper сам
очищает чёрным; alpha255 остаётся native DTB. WinForms/ownerdraw и остальные
parts не расширялись. `g_drawingButtonParent` gating удалён: parent pass больше
не вызывается. Отдельный alpha-footer renderer не вводился; специальный
GlassSettings wizard `PaintTextVisualTuningFooterBar` не является общим footer
и не менялся.

#### LogViewer-Win10-25: установлено, что именно происходит

256 строк, GUIMenu64 PID3388/TID1568. Диалог: HWND `0x1B03C0`, class `#32770`,
mode Full, Glass allowed, client clip `[0,0,335,120]`. В дереве этого кадра три
native child class `Button`, по 75x23, и два `Static`; отдельного footer HWND
не видно. Это стандартный dialog-root путь, а не наблюдённый `TaskDialog`:
нет `[GlassCore][DirectUI][DialogPaint]`.

- RootSubclass получает полный `WM_ERASEBKGND` clip `[0,0,335,120]` и сам
  выполняет `BLACKNESS` (`handled=glass-black-erase`). Значит базовая очистка
  уже покрывает footer/client целиком; пропуска root erase в этом конкретном
  кадре нет.
- На кнопочные rects `[78,88,153,111]`, `[161,88,236,111]`,
  `[245,88,320,111]` дополнительно приходятся 10 пар `WM_ERASEBKGND` +
  `WM_PRINTCLIENT(PRF_CLIENT)`, обе с `handled=glass-black-*`. Они совпадают
  с rects push-buttons и являются parent-paint reentry из прежнего
  `DrawThemeParentBackground` пути; после его удаления этот лишний цикл
  должен исчезнуть.
- Для кнопок `WM_CTLCOLORBTN` получает исходную кисть RGB `0x212121`, затем
  RootSubclass меняет DC background на 0 и возвращает stock `BLACK_BRUSH`.
  Это отдельная кнопочная политика, не доказательство того, кто рисует footer.
- Есть `WM_PAINT` root, но лог не содержит вызовов `FillRect`/`PatBlt`/
  `BitBlt`/`StretchBlt` или прямых theme-paint деталей для этого HWND.
  Ручной DDH raster/stream зонд в этом capture не включён (строк
  `[GlassCore][DebugDetour]` нет). Поэтому текущий лог доказывает нашу
  сплошную root-очистку и старый parent-reentry, но **не показывает, кто
  наносит видимую dark footer-полосу поверх root erase**. Нельзя пока
  приписывать её USER32, приложению или теме.

Добавлена `DDH_DialogSurfaceProbe` — raster calls с rect/caller/HDC
(FillRect, PatBlt, BitBlt, StretchBlt, Rectangle), без theme exports и без
GdiDrawStream, чтобы не включать заведомо конфликтующие theme/stream detours.
Именно этот raster probe использован в следующем Win10-26 capture; его результат
описан ниже. `DDH_GdiDrawStream` не включался. Не включать `DDH_All` вслепую:
в процессе уже есть product hooks на часть экспортов.

Source checks и `git diff --check` проходят. Windows build/runtime не выполнены.
Исходный LogViewer-Win10-25 сохранён здесь и удалён из входящих вложений.

#### LogViewer-Win10-26: USER32 Rectangle — кандидат на footer painter

128 строк, PID7492/TID5424. Тот же корневой `#32770`, client `[0,0,335,120]`,
mode 2, Glass allowed; следов TaskDialog/DirectUI нет. В `WM_ERASEBKGND`
RootSubclass очищает полный клиент `BLACKNESS` через `PatBlt` на root HDC
`0x1D011054`. Сразу после этого тот же HDC получает
`USER32.dll!Rectangle([0,78,340,131])`: прямоугольник пересекает нижнюю часть
клиента и выходит за правую/нижнюю границы. Это сильный кандидат на painter
видимой полосы стандартного dialog path, но захват не записал выбранные
brush/pen и clip на момент Rectangle; поэтому цвет и фактическая заливка не
установлены. Кнопочные UxTheme blits и COMCTL32 FillRect направлены на
child controls и не объясняют всю root-полосу. Кнопочный `effAlpha=35` —
отдельный native push-button путь, не доказательство alpha-renderer footer.

Для Win10-27 был включён только слот `DDH_Rectangle`, без полной
`DDH_DialogSurfaceProbe` и без `DDH_GdiDrawStream`. Точечная `RectangleState`
строка снимала выбранные brush/pen, DC brush/pen color, `GetClipBox` и
`PtVisible`. После этого захвата debug probe отключён в исходнике; его код
остаётся доступен, но автоматически не включается.

#### LogViewer-Win10-27: pattern Rectangle заполняет нижнюю полосу

275 строк, PID7492/TID5424. Root HWND `0x2802C2`, класс `#32770`, клиент
`[0,0,335,120]`, mode 2, Glass allowed. В `12:23:19.032` RootSubclass
очищает весь клиент `BLACKNESS`; затем USER32 вызывает `Rectangle` на том же
HDC `0x8011030` с rect `[0,78,340,131]`.

`RectangleState` подтверждает: brush `style=3` (`BS_PATTERN`), `lbHatch` —
bitmap handle; `lbColor=0` не означает чёрную заливку. Pen `style=5`
(`PS_NULL`), то есть рамки нет — `Rectangle` заполняет область pattern brush.
Clip `SIMPLEREGION` `[0,0,335,120]` даёт видимое пересечение
`[0,78,335,120]`; выборки `PtVisible=1,0,0,0` соответствуют верхнему левому
внутреннему пикселю и трём точкам за правой/нижней границей клиента. Это уже
подтверждает USER32 как последующего painter’а нижней полосы. Цвет/содержимое
pattern bitmap не извлекались и не считаются чёрным по `lbColor`.

Реализована точечная Glass-подмена: только для Glass-allowed root `#32770`,
вызова из USER32, `MM_TEXT`, full-width rect до низа клиента с pattern brush и
`PS_NULL` исходный `Rectangle` пропускается, возвращается `TRUE`. Кисть не
меняется; чёрная база уже установлена root `WM_ERASEBKGND`. Alpha-footer
renderer не добавлен. Хук Rectangle включён в Paint и DC каналы USER32-класса
`#32770`; остальные вызовы проходят как прежде. При срабатывании логирует
`[GlassCore][Root][DialogFooter] USER32 Rectangle skipped`.

Debug probe после Win10-27 отключён по умолчанию. По подтверждению пользователя
пропускаем сам `Rectangle`, не подменяем кисть. Source assertions и
`git diff --check` проходят. Изменения отправляются в PR перед следующим
Windows-тестом; Windows build/runtime агентом не выполнялись.
