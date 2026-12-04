# IAT, PaintDispatcher и узкие хуки

**Связанный код:** `GlassCore/src/Subsystems/`, `GlassCore/src/Hooks/`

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

### Протокол верификации фикса (после LogViewer-Lite-2/Dark-2, 2026-12-05 00:12/00:13)

В каптах после «фикса» — волна DTB байт-в-байт как до (part 14/15/10),
`EnableThemeHooks: 1` перед волной, но **ноль новых строк**: ни
`DTB passthrough: class=` (диагностика из `716423f`), ни `DTB: BLACKNESS`
(тег `[GlassCore][Menu]` — его видимость в каптах не подтверждена). При этом
`MyDrawThemeBackground called:` с того же тега `[GlassCore][UxTheme]` в каптах
ПРОИХОДЯТ — значит тег видим, и для билда ≥ `716423f` при несовпадении класса
обязан была бы появиться строка `passthrough`. Её отсутствие ⇒ наиболее
правдоподобное объяснение: **в запущенном explorer'е старая GlassCore.dll** (билд
< `716423f`) — фикс в процесс не загружался (пересборка без перезапуска explorer'а
не заменяет DLL в памяти; либо не подтянуты коммиты ветки). Альтернатива (менее
вероятная): новый билд, ветка immersive отработала, BLACKNESS применилась, но
explorerframe перекрыл клиент своим brush'ом — тогда в капте были бы строки
`[GlassCore][Menu] DTB: BLACKNESS` (если тег не скрыт фильтром).

Чтобы следующий капт был однозначным, в immersive-ветке добавлен маркер
`[GlassCore][UxTheme] DTB immersive-glass: class="…" partId=… stateId=… handled=0|1`
(бюджет 512 на процесс) — под заведомо видимым тегом, независимо от фильтрации
`[GlassCore][Menu]`; `handled` показывает, заблокировала ли ветка системную
заливку (1) или отдала вызов оригинальному DTB (0).

Порядок проверки:
1. `git pull` ветки `arena/56e87dd0-glassplatform` (содержит `f1f6fad` + маркер);
2. пересобрать решение (та же конфигурация, что инъектируется);
3. **полностью перезапустить explorer** (`taskkill /f /im explorer.exe` →
   `start explorer.exe` или перелогин) — иначе в памяти останется старая DLL;
4. сверить timestamp `GlassCore.dll` в каталоге инъекции;
5. повторный капт меню taskbar.

Чтение капта:
- нет `DTB immersive-glass:` и нет `DTB passthrough: class=`, но `called:` есть —
  процесс всё ещё на старом билде (шаги 1–4);
- есть `DTB immersive-glass: … handled=1` и меню стеклянное — фикс работает;
- есть `DTB immersive-glass: … handled=1`, но фон непрозрачный — следующий
  подозреваемый: explorerframe перекрывает клиент своим brush'ом
  (`CreateSolidBrush 0xEEEEEE / 0x2B2B2B`) ПОСЛЕ DTB-волны; тогда перехватывать
  путь заливки (FillRect/PatBlt сессии immersive-меню), не DTB;
- только `handled=0` — `HandleDrawThemeBackground` вернул false: сверить строку
  `class=` с ожидаемыми `ImmersiveStart::Menu` / `LightMode_…` / `DarkMode_…`
  (на этой Windows тема может иметь иное имя — расширить список классов).
