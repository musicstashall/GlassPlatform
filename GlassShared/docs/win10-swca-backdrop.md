# Windows 10 + SWCA: обрезка выступающих краёв бэкдропа и стабильный Acrylic

**Связанный код:** `GlassShared/include/Helpers/SwcaBackdrop.h`, `GlassShared/src/SwcaBackdrop.cpp`, `WndCompat/Root/RootSubclass.cpp`, `GlassCore/src/Subsystems/RootEvents.cpp`

## Проблема (известный баг Windows 10 + SWCA)

На Windows 10 (`build < 22000`) стандартный `SetWindowCompositionAttribute(WCA_ACCENT_POLICY)` рисует стеклянный бэкдроп по полному прямоугольнику окна `GetWindowRect`, который включает невидимую DWM-рамку (~7–8 px при 96 DPI слева, справа и снизу — как у изменяемых `WS_THICKFRAME`, так и у неизменяемых рамочных `WS_DLGFRAME`/`WS_CAPTION` окон).

Из-за этого в сторонних реализациях SWCA на Windows 10 фоновая подложка выступает за видимые границы рамки (`DWMWA_EXTENDED_FRAME_BOUNDS`) в виде «ушей»/полей вокруг окна. Альтернативный обход через GDI `SetWindowRgn` (флаг `1 << 4` = `0x10`) ломает hit-test ресайза по краям и штатную тень окна, а популярная маска `0xE00` (`0x200 | 0x400 | 0x800`) на Win10 18363 ломает рендеринг эффектов `Transparent` (`eff=1`) и `Solid` (`eff=2`).

## Как проблема решена в Glass Platform

### 1. Чистый флаг `ACCENT_ENABLE_BLUR_RECT (0x200)` + `DwmpUpdateAccentBlurRect`

- Для всех активных SWCA-эффектов Windows 10 (**`eff=1` Transparent, `eff=2` Solid, `eff=3` Blur, `eff=4` AcrylicBlur**) в `ACCENT_POLICY.AccentFlags` добавляется **чистый бит `1 << 9` (`0x200`)** без лишних битов `0x400 | 0x800`.
  - Для `eff=3` при `alpha == 0` дополнительно снимается бит `0x2` (конфликт `GRADIENT_COLOR` с `0x200` при нулевой альфе).
  - Для `eff=4` бит `0x2` (`MODERN_ACRYLIC_RECIPE`, появившийся только в Win11) всегда снят, а `alpha == 0` поднимается до `0x01`.
- После вызова `SetWindowCompositionAttribute` область подложки обрезается через недокументированный экспорт **`dwmapi.dll` ordinal `159` (`DwmpUpdateAccentBlurRect`)** по видимым границам окна (`DWMWA_EXTENDED_FRAME_BOUNDS` относительно физического `GetWindowRect`, полученного под временным `DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2`).
- Под обрезку попадают **обе категории** топ-левел окон Win10 с невидимой DWM-рамкой (`IsWin10ClipEligibleRootHwnd`):
  - изменяемые (`WS_THICKFRAME`);
  - неизменяемые с рамкой/заголовком (`WS_DLGFRAME` / `WS_CAPTION`).
  Popup-меню (`#32768`), `ComboLBox`, подсказки, `Shell_*TrayWnd` и окна с `WS_EX_NOREDIRECTIONBITMAP` исключены.
- При отключении эффекта (`eff=0` / detach) сброс `RECT{-1, 0, 0, 0}` отправляется **до** вызова `SWCA` без `0x200` — в обратном порядке `udwm.dll` игнорирует сброс и оставляет старый clip-rect.
- Поскольку `GlassShared` — статическая библиотека, слинкованная раздельно в `GlassCore.dll` и `WndCompat.dll`, межмодульное состояние окна хранится в window properties на самом `HWND`:
  - `GlassPlatform.Win10AccentBlurRect` — признак активной обрезки;
  - `GlassPlatform.Win10FrameInsets` — упакованные измеренные отступы невидимой рамки `(left, right, bottom)`;
  - `GlassPlatform.Win10InSizeMove` — признак активного цикла live-ресайза/перетаскивания.

### 2. Стабильность обрезки и заголовка при живом ресайзе

На Windows 10 во время перетаскивания кромки окна `GetWindowRect` обновляется синхронно, а `DWMWA_EXTENDED_FRAME_BOUNDS` отстаёт на 1 кадр DWM. При растягивании верхней кромки вверх наивная формула `rcExt.top - rcWindow.top` давала положительное смещение (20–50 px) и вырезала из бэкдропа всю полосу заголовка, оставляя её белой даже после отпускания мыши.

Решение (`ComputeWin10AccentBlurRect` + `SetWin10SizeMoveActive` в `WndCompat/Root/RootSubclass.cpp`):
- `rcBlur.top` **всегда равен `0`** (у окон Windows 10 нет невидимой верхней кромки рамки);
- при синхронном DWM отступы `(left, right, bottom)` кэшируются в `GlassPlatform.Win10FrameInsets`;
- на `WM_ENTERSIZEMOVE` включается `GlassPlatform.Win10InSizeMove`, и на каждом `WM_WINDOWPOSCHANGED` `rcBlur` считается мгновенно по живому `GetPhysicalWindowRect` и кэшированным отступам без отставания DWM;
- на `WM_EXITSIZEMOVE` флаг снимается, отступы перепроверяются по установившемуся `DWMWA_EXTENDED_FRAME_BOUNDS` (важно при переносе между мониторами с разным DPI) и синхронизируются принудительно.

### 3. Переход в Acrylic (`eff=4`) и сохранение стеклянного заголовка

На Windows 10 18363 у `udwm.dll!CAccent` есть две особенности:
1. Промежуточный кадр `ACCENT_DISABLED (0) + DwmFlush()` (или `ACCENT_ENABLE_TRANSPARENTGRADIENT (2)`) и перерисовка `RDW_FRAME` / `DwmEnableBlurBehindWindow(FALSE)` на уже видимом root-окне сбрасывают его NC-заголовок в непрозрачный белый дефолт.
2. При прямом переходе в `ACCENT_ENABLE_ACRYLICBLURBEHIND (4)` без `ACCENT_DISABLED (0)` (например, `Blur (3) → Acrylic (4)` или на уже открытом до старта платформы окне) `CAccentAcrylicBlurBehind` не инициализирует blur-шейдер до первого изменения размера окна (`CWindowData::OnWindowSizeUpdated`), показывая плоский полупрозрачный тинт как `eff=1`.

Решение:
- для `Shell_*TrayWnd` оставлен проверенный сброс `ACCENT_DISABLED (0) + DwmFlush()` (у панели задач нет NC-заголовка);
- на **первом `ATTACH`** (`!wasAlreadyApplied`) для обычных Win32-окон (`!explorerShellRoot`) перед первичным SWCA выполняются `DwmExtendFrameIntoClientArea({0, 0, 0, 0})` и `DwmEnableBlurBehindWindow(FALSE)` (как в `GlassSettings/Native/WindowBackdropNative.cpp`), а в `Root_Attach` вызывается `RedrawWindow(..., RDW_FRAME)` — без этого `dwm.exe` оставляет NC-заголовок обычного окна непрозрачным (регрессия `d4feb18`/`b563aeb`, подтверждённая на новом `Dialog` в `LogViewer-41`); для Проводника (`explorerShellRoot` с UIRibbon) `{0, 0, 0, 0}` не вызывается, чтобы сохранить верхний margin и системные кнопки;
- для обычных root-окон на Win10 в SWCA-режиме при **повторном переприменении и переключении эффектов** (`wasAlreadyApplied`) не вызываются `RDW_FRAME`, повторный `DwmExtendFrameIntoClientArea`/`DwmEnableBlurBehindWindow(FALSE)` и промежуточный `ACCENT_DISABLED (0)` — `AccentState=4` выставляется напрямую;
- сразу после установки `AccentState=4` на уже видимом окне выполняется программный `1px`-толчок высоты внутрь `KickWin10AcrylicWindowSize`:
  `SetWindowPos(w, h - 1, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOSENDCHANGING | SWP_NOREDRAW | SWP_DEFERERASE)` → (при первой инициализации `DwmFlush()`) → возврат `(w, h)` и повторный `SyncWin10AccentBlurRect`.
  Вызов выполняется строго на потоке-владельце окна с подавлением `WM_WINDOWPOSCHANGED`/`WM_SIZE` в `RootSubclassProc`; использование высоты внутрь (`h - 1 → h`) вместо ширины наружу (`w + 1 → w`) не сдвигает системные кнопки (привязанные к `right/top`) и не даёт белой `1px`-полоски на правой кромке, а `SWP_NOSENDCHANGING` позволяет работать **даже на неизменяемых окнах** без `WS_THICKFRAME`.

### 4. Анимация тинта `eff=2`, `eff=3` и `eff=4` active↔inactive

Тинт этих эффектов задаётся альфой `GradientColor` и может интерполироваться. `EffectType`
задаётся **отдельно для активного и неактивного окна** (`Root\Active\EffectType` /
`Root\Inactive\EffectType`, чтение — `RootSwcaRegistryQuery::ReadRootEffectType(visuallyActive)`),
поэтому переход может менять и материал: кадры идут в accent целевого состояния, а стартовый
тинт берётся из текущего `WCA_ACCENT_POLICY`. Анимация
использует тот же механизм, что Win11 `ET 4/5` (`PrepareSwcaTintAnimation` +
`kSwcaTintTimerId`):

- `ET 2` — кадры как `ACCENT_ENABLE_GRADIENT (1)` с `AccentFlags = 0x2 | 0x200` (+ флаги рамки):
  сплошной тинт DWM пересчитывает из `GradientColor`, материал не кэшируется;
- `ET 3` — кадры как `ACCENT_ENABLE_BLURBEHIND (3)` с `AccentFlags = 0x2 | 0x200` (+ флаги рамки
  из последнего применения); при `alpha == 0` бит `0x2` снимается. Каждый кадр `ET 2/3`
  дополнительно двигает blur-rect (`SyncWin10AccentBlurRect(force=true)`): accent с
  `ACCENT_ENABLE_BLUR_RECT` udwm пересобирает только через `DwmpUpdateAccentBlurRect`, иначе
  кадр не доезжает до экрана. Это вызов без ресайза окна, дёрганья не даёт;
- `ET 4` — **вариант A (без снятия `0x200` и без «ушей»)** с **подавлением перевёрстки приложения** и
  **чередованием высоты внутрь `h - 1 ↔ h`** (принято по результатам `LogViewer-37`):
  `ACCENT_ENABLE_BLUR_RECT (0x200)` остаётся включённым на протяжении всей анимации (шаг таймера
  **`25 мс`**). На время каждого шага выставляется маркер `GlassPlatform.Win10InAcrylicKick`, и
  `RootSubclassProc` подавляет `WM_WINDOWPOSCHANGED`/`WM_SIZE`. Каждый промежуточный тик делает
  **один** `SetWindowPos` по нижней кромке внутрь (`StepWin10AcrylicAnimHeight`: `h - 1 ↔ h`,
  флаг `SWP_DEFERERASE`, маркер `GlassPlatform.Win10AcrylicHeightShrunk`) + быстрый
  `SyncWin10AccentBlurRect` по кэшированным отступам рамки (`GlassPlatform.Win10InSizeMove`).
  В финале `ApplySwcaTintAnimationFinalFrame` без `DwmFlush()` гарантированно возвращает исходную
  высоту `h` (одним `+1`, если анимация остановилась на `h - 1`, либо парой `h - 1 → h`) и
  фиксирует целевой тинт; при досрочной отмене (`CancelSwcaTintAnimation` / `WM_ENTERSIZEMOVE` /
  `ClearWin10AccentBlurRectCache`) высота также немедленно возвращается. Системные кнопки окна
  (привязаны к `right/top`) не сдвигаются, белая `1px`-полоска на правой кромке отсутствует,
  «ушей» нет. `ET 5–8` на Win10 не поддерживаются.

Включение и длительность — `Root\StateTintAnimation` (`1` — включено; нет ключа или `0` —
выключено, по умолчанию) и `Root\StateTintAnimationDuration` (100/200/300/400 мс, по умолчанию
200). Анимация видна только при разных тинтах активного/неактивного окна
(`Root\Active` / `Root\Inactive`).

### 4.1 Win10-акрил: смена тинта требует пересборки accent

На Windows 10 18363 «голый» `SetWindowCompositionAttribute` с `ACCENT_ENABLE_ACRYLICBLURBEHIND`
обновляет accent policy (GWCA отдаёт новый `GradientColor`), но `udwm.dll!CAccentAcrylicBlurBehind`
не перерисовывает композицию: окно остаётся на том тинте, с которым accent был собран.
В логе `LogViewer-3` окно `0xA0264` получило неактивный тинт `0xFFF0B977` в момент
`KickWin10AcrylicSize` и после активации (`SetWindowBackdrop … tintAbgr=0x9EDDDDDD ok=1`) не менялось.
`ET 3` (BLURBEHIND) этого не требует: легаси-блюр перерисовывает тинт сам.

Поэтому для Win10-акрила:

- при **реальной смене тинта без анимации** (когда `StateTintAnimation=0` или окно скрыто;
  сравнение с `GlassPlatform.SwcaTintLast`) выполняется 1px-толчок
  `KickWin10AcrylicWindowSize(..., flush=false)` — пересборка accent на обновлении размера.
  `DwmFlush` здесь не нужен: он только ждал бы кадр на потоке-владельце каждого окна;
  `flush=true` остаётся для первого перехода в акрил (инициализация шейдера);
- при **включённой анимации тинта (`StateTintAnimation=1`)** используется **вариант A** с
  сохранённым `0x200` (без «ушей»): на промежуточных кадрах (`25 мс`) выполняется одиночный шаг
  по нижней кромке внутрь `StepWin10AcrylicAnimHeight` (`h - 1 ↔ h`, 1 `SetWindowPos` вместо 2),
  а в финале — возврат к исходной высоте `h` без `DwmFlush()` при подавленных
  `WM_WINDOWPOSCHANGED`/`WM_SIZE` в `RootSubclassProc` (`GlassPlatform.Win10InAcrylicKick`),
  чтобы DWM пересобирал кисть акрила без сдвига системных кнопок, без белой 1px-полоски справа и
  без перевёрстки содержимого окна.
  Ранее проверялись и были отвергнуты:
  - `w + 1 → w` по 2 `SetWindowPos` на тик и `flush=true` в финале (`LogViewer-36`): плавный переход заработал, но `w + 1` сдвигал системные кнопки на 1 px и открывал белую 1 px полоску на правой кромке, а 2 вызова на тик (~300–375 мс на слабой VM) давали всего 2 кадра за 200 мс;
  - `SWP_FRAMECHANGED | SWP_NOREDRAW` с неизменными `(w, h)` (`LogViewer-35`): `swpOk=1`, но `CAccentAcrylicBlurBehind` не перекрашивался;
  - неподавленный `KickWin10AcrylicWindowSize` на Explorer (`LogViewer-35`): занимал ~350–440 мс из-за перевёрстки DirectUI/ListView в `WM_SIZE` и вызывал заметное дёрганье/мерцание;
  - вариант B — временное снятие `0x200` на 200 мс (`LogViewer-34`): давал неприемлемые «уши» и при `flags=0` всё равно не перекрашивал `CAccentAcrylicBlurBehind`;
  - 1px-пульс `rcBlur.right` в `DwmpUpdateAccentBlurRect` с сохранённым `0x200` (`LogViewer-33`): вызовы возвращали `S_OK`, но `CAccentAcrylicBlurBehind` не перекрашивал кисть тинта;
  - кадры без толчков и с одинаковым `rcBlur` (`S8`) — композиция не обновляется;
  - неподавленные кадровые 1px-толчки `SetWindowPos` на `15 мс` — мерцание и дёрганье (`LogViewer-5`);
  - кадры легаси-блюром с возвратом акрила в финале — подмена материала и финальный ресайз (`LogViewer-6`);
  - инкремент `ACCENT_POLICY.dwAnimationId` — без эффекта (`LogViewer-4`).

### 4.1.1 Смена ET у открытых окон требует пересборки

`SetWindowBackdrop` помнит последний применённый `AccentState` (`GlassPlatform.SwcaStateLast`).
Если ET меняется без смены тинта (ET4 → ET3 и обратно), accent всё равно надо пересобрать: без
толчка окно продолжает рисоваться материалом прошлого ET — смену ET в GlassSettings на открытых
окнах не было видно. Поэтому толчок выполняется и по смене состояния (с `flush=false`), а не только
по смене тинта.

Стоимость перехода 3 → 4 на медленной машине (виртуалка) видна глазом: полная перерисовка окна
сверху вниз. Её давали два лишних шага в ветке акрила:

- `DwmMakeWindowTransparent(hwnd, FALSE)` перед SWCA — на Win10 `windowTransparent` всегда `FALSE`,
  то есть это был чистый сброс композиции `DwmEnableBlurBehindWindow(FALSE)`; для Explorer он и так
  пропускался (`skipWin10RedundantBlurReset`). Теперь сброс выполняется только когда blur-behind
  действительно надо включить (`windowTransparent == TRUE`);
- `DwmFlush()` в толчке (`flush = !win10AlreadyAcrylic`). На VM он ждёт сотни мс — в `LogViewer-7`
  переход занимал 0.3–0.6 с. Теперь `DwmFlush` делается только на первой инициализации акрила для
  окна (prop `GlassPlatform.Win10AcrylicEver`), дальше толчок идёт с `flush=0`.

### 4.2 Скрытые окна не анимируются

`PrepareSwcaTintAnimation` не запускает анимацию, если окно невидимо или свёрнуто
(`skip: hidden` в логе): обычное применение сразу ставит целевой тинт. Такие окна давали
`final` на первом же тике (`visible=0`) и задерживали первый кадр видимых окон на 100–400 мс —
`WM_GLASS_SWCA_TINT_ANIM` обрабатывается после того, как поток-владелец закончит применение
ко всем окнам.

### 4.3 Диагностика кадров

`SWCA tint anim tick … value=0x… ok=1` — кадр принят SWCA; `SWCA tint anim final … to=0x… ok=1` —
финальный тинт; `SWCA tint anim frame FAILED … err=…` — `SetWindowCompositionAttribute` вернул
ошибку (кадр не применён).

## Известные нативные границы Windows 10 (`< 22000`, без OpenGlass)

- **Прямоугольник под текстом заголовка** на классических Win32-окнах рисуется на стороне `dwm.exe` (`udwm.dll!CText`) и без хука самого DWM (OpenGlass / DWMBlurGlass) не снимается.
- **Окна, открытые до старта платформы** (и новые процессы, куда инжект успел прийти уже после первого `ShowWindow`, как `Dialog` `0x006F0324` в `LogViewer-41` и `0x007705E4` в `LogViewer-43`), получают стеклянный клиент (включая немедленный Acrylic в `eff=4` без ручного ресайза), но на стоковом Win10 (`18363`, без хука `dwm.exe`) сохраняют непрозрачный заголовок, поскольку `CTopLevelWindow` в `udwm.dll` создаётся при первом показе окна и не пересоздаётся после этого:
  - Проверены и удалены все клиентские эксперименты пересборки заголовка (все дали отрицательный результат):
    - вариант 1: `DWMWA_NCRENDERING_POLICY` (`DWMNCRP_DISABLED` → `DwmFlush` → `DWMNCRP_USEWINDOWSTYLE`, `LogViewer-36`);
    - вариант 2: `SWP_HIDEWINDOW → SWCA → SWP_SHOWWINDOW` без `DwmFlush` (`LogViewer-37`);
    - вариант 3: снятие/возврат `WS_CAPTION` + `SWP_FRAMECHANGED` + `DwmFlush` (`LogViewer-39`);
    - вариант 4: `SWP_HIDEWINDOW → DwmFlush → SWCA → SWP_FRAMECHANGED|SWP_SHOWWINDOW → SWCA` (`LogViewer-40`/`41`);
    - вариант 5: реальная смена системной темы (`WM_THEMECHANGED`);
    - вариант 6: цикл `WS_EX_LAYERED` + `SetLayeredWindowAttributes(255)` + `DwmFlush` + возврат + `SWP_FRAMECHANGED` + `DwmFlush` + повторный SWCA (`LogViewer-43`);
    - также проверены ручные `Minimize → Restore` на панели задач и переключение `ET 4 → ET 0 → ET 4` в GlassSettings.
  - После возврата первичного `DwmExtendFrameIntoClientArea({0,0,0,0})` + `DwmEnableBlurBehindWindow(FALSE)` (для `!explorerShellRoot` при `!wasAlreadyApplied`) и `RDW_FRAME` в `Root_Attach` маркер `GlassPlatform.Win10DwmBlurApplied` оставлен для гарантированного сброса DWM blur-behind при переключении уже обработанного окна из DWM-режима в SWCA.
  - В `ClearWin10AccentBlurRectCache` при detach также очищается `GlassPlatform.Win10AcrylicEver`, чтобы после перезапуска платформы первый `KickWin10AcrylicSize` снова шёл с `flush=1`.
- **Переключение видимого окна в `eff=1` (`Transparent`, `ACCENT_ENABLE_TRANSPARENTGRADIENT`)** переводит NC-заголовок в белый вид на стороне `udwm.dll`.
- **`DwmExtendFrameIntoClientArea({-1, -1, -1, -1})`** на Win10 без OpenGlass намеренно не применяется: стоковый DWM-фрейм непрозрачен и заливает клиентскую область сплошным цветом заголовка поверх SWCA.
