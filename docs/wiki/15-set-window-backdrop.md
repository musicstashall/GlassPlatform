# 15 · `SetWindowBackdrop`: применение эффектов, обрезка «ушей» (Win10) и анимация переходов

Страница разбирает работу `Shared::SwcaBackdrop::SetWindowBackdrop` и связанных механизмов в
`GlassShared/src/SwcaBackdrop.cpp`, `WndCompat/Root/RootSubclass.cpp` и
`GlassCore/src/Subsystems/RootEvents.cpp`:

1. Общий конвейер `SetWindowBackdrop` для Windows 10 и Windows 11 (`ET 0..8`).
2. Обрезка выступающих полей («ушей») SWCA на Windows 10 (`0x200` + `DwmpUpdateAccentBlurRect`) и защита live-ресайза.
3. Пересборка Win10 Acrylic (`ET 4`) через `1px`-шаг высоты `h - 1 ↔ h` с подавлением перевёрстки.
4. Прозрачный NC-заголовок Win11 (`ET 4/5`) и отложенный `WM_GLASS_SWCA_TITLEBAR_REASSERT` (`0x227`).
5. Плавная анимация тинта `Active ↔ Inactive` (`WM_GLASS_SWCA_TINT_ANIM` `0x226` → `WM_TIMER` `0x4751`).

> Справочник ключей реестра — [`docs/registry.md`](https://github.com/musicstashall/GlassPlatform/blob/master/docs/registry.md);
> иерархия резолверов и таблица `EffectType 0..8` — [раздел 09](09-registry).

---

## 1. Общий конвейер `SetWindowBackdrop`

Точка входа:

```cpp
Shared::SwcaBackdrop::SetWindowBackdrop(
    HWND hwnd, BOOL dropShadow, DWORD tintAbgr, int effectTypeReg,
    bool skipNcRendering = false, bool flyoutBackdrop = false,
    WindowBackdropWriteResult* result = nullptr);
```

Функция обслуживает как окна рабочего стола (`Root`), так и всплывающие окна (`Menu`, `DropDown`,
`ToolTip`, `flyoutBackdrop = true`), панель задач (`Shell_*TrayWnd`) и собственные окна
`GlassSettings` на Windows 10.

```mermaid
flowchart TD
  IN["SetWindowBackdrop<br/>hwnd · dropShadow · tintAbgr · effectTypeReg<br/>skipNcRendering · flyoutBackdrop"] --> MAP{"Маппинг effectTypeReg (0..8)"}

  MAP -->|"0 · Off"| A0["ACCENT_DISABLED<br/>DWMSBT_NONE"]
  MAP -->|"1 · Transparent<br/>2 · Solid · 3 · Blur"| A13["SWCA ACCENT_POLICY<br/>AccentFlags |= 0x2 (+ рамка)"]
  MAP -->|"4 · Classic Acrylic"| A4["ACCENT_ENABLE_ACRYLICBLURBEHIND<br/>без флага 0x2"]
  MAP -->|"5 · Modern Acrylic"| A5["ACCENT_ENABLE_ACRYLICBLURBEHIND<br/>Win11: флаг 0x2* · Win10: 0x2 снят"]
  MAP -->|"6 · DWM Acrylic<br/>7 · Mica · 8 · Mica Alt"| A68{"ОС >= Win11 22621<br/>(Mica >= 22000)?"}

  A68 -->|"Нет (Win10)"| FALL10["Фоллбэк в SWCA Acrylic<br/>(на Win10 флаг 0x2 снят)"]
  A68 -->|"Да · popup + root=OpenGlass DWM"| FALLPOP["PopupSystemBackdropBlockedByRootDwmPolicy<br/>→ SWCA ModernAcrylic (без «дырки»)"]
  A68 -->|"Да · обычный путь"| DWMSBT["DWMWA_SYSTEMBACKDROP_TYPE<br/>TRANSIENT / MAINWINDOW / TABBED<br/>ncRendering=1 · windowTransparent=1"]

  A0 & A13 & A4 & A5 & FALL10 & FALLPOP & DWMSBT --> ANIMCHK{"Анимация тинта активна?<br/>(SwcaTintActive)"}
  ANIMCHK -->|"Не анимируемый путь /<br/>tintAbgr != SwcaTintFrom"| CANCEL["CancelSwcaTintAnimation<br/>(сброс таймера и свойств)"]
  ANIMCHK -->|"Запуск анимации (tint == From)"| KEEP["Сохранить состояние анимации"]

  CANCEL & KEEP --> DWMATTR["DWM-атрибуты Win11<br/>22001..22620: attr 1029 (legacy Mica)<br/>22621+: DWMWA_SYSTEMBACKDROP_TYPE"]
  DWMATTR --> OS{"Версия ОС<br/>build < 22000?"}

  OS -->|"Win10 · !flyout"| W10BRANCH["Ветка Win10<br/>• ET4: снять 0x2, alpha=0 → 0x01<br/>• Clip-eligible: флаг 0x200 (BLUR_RECT)<br/>• Иначе: сброс blur-rect {-1,0,0,0} ДО SWCA<br/>• Tray: 0 + DwmFlush · Root: план 1px kick"]
  OS -->|"Win11 / flyout"| W11BRANCH["DwmMakeWindowTransparent<br/>(windowTransparent)"]

  W10BRANCH & W11BRANCH --> SWCA["SetWindowCompositionAttribute<br/>(WCA_ACCENT_POLICY)<br/>кэш: SwcaLastTint · SwcaLastState · SwcaAppliedFlags"]

  SWCA --> POST10{"Win10 · !flyout?"}
  POST10 -->|"Да"| DO10["1. DwmpUpdateAccentBlurRect(rcBlur)<br/>2. Если нужен kick → KickWin10AcrylicWindowSize<br/>3. Повторный DwmpUpdateAccentBlurRect"]
  POST10 -->|"Нет (Win11)"| DO11{"Win11 ET 4/5<br/>Acrylic Titlebar?"}

  DO11 -->|"Eligible"| TBON["ApplyWin11AcrylicTitlebarFrame<br/>CAPTION_COLOR=NONE + extend<br/>Post WM_GLASS_SWCA_TITLEBAR_REASSERT (0x227)"]
  DO11 -->|"Иначе (если был включён)"| TBOFF["RestoreWin11AcrylicTitlebarFrame<br/>CAPTION_COLOR=DEFAULT + SWP_FRAMECHANGED"]

  DO10 & TBON & TBOFF --> NCREF{"ncRendering &&<br/>!skipNcRendering?"}
  NCREF -->|"Да"| TRIG["TriggerWindowNCRendering"]
  NCREF -->|"Нет"| DONE["Завершено"]
  TRIG --> DONE

  classDef w10 fill:#d299221a,stroke:#d29922;
  class W10BRANCH,DO10 w10;
  classDef w11 fill:#1f6feb1a,stroke:#1f6feb;
  class DWMSBT,TBON,SWCA w11;
```

> **Примечание по `*` (Win11 `ET 5`):** `MODERN_ACRYLIC_RECIPE` (`AccentFlags |= 0x2`) игнорирует альфу
> `GradientColor`. Если у root-окна альфа в `Root\Active` и `Root\Inactive` различается,
> `ResolveWin11AcrylicTintFlags` снимает `0x2` и применяет классический рецепт, чтобы работали
> разная прозрачность состояний и анимация тинта.

---

## 2. Обрезка «ушей» SWCA на Windows 10 (`0x200` + `DwmpUpdateAccentBlurRect`)

### Почему возникают «уши» и как считается `rcBlur`

На Windows 10 (`build < 22000`) `GetWindowRect` включает невидимую DWM-рамку ресайза (~7–8 px при
96 DPI слева, справа и снизу — как у изменяемых `WS_THICKFRAME`, так и у неизменяемых рамочных
`WS_DLGFRAME`/`WS_CAPTION` окон). Стандартный `SWCA` закрашивает весь `GetWindowRect`, из-за чего
вокруг окна торчат размытые поля («уши»).

```text
  GetWindowRect (физические пиксели, Per-Monitor V2)
  ┌──────────────────────────────────────────────────────────┐ ◄── rcBlur.top = 0 (всегда!)
  │░░░░░░┌────────────────────────────────────────────┐░░░░░░│     на Win10 нет невидимой
  │░░░░░░│           Заголовок окна (NC)              │░░░░░░│     верхней кромки рамки
  │░░░░░░├────────────────────────────────────────────┤░░░░░░│
  │░ L ░░│                                            │░ R ░░│
  │░ ~7px│     DWMWA_EXTENDED_FRAME_BOUNDS            │░ ~7px│     rcBlur = {
  │░     │     (видимые границы окна = rcBlur)        │░     │       left:   L,
  │░     │                                            │░     │       top:    0,
  │░     │                                            │░     │       right:  W - R,
  │░░░░░░└────────────────────────────────────────────┘░░░░░░│       bottom: H - B
  │░░░░░░░░░░░░░░░░░░░░░░ B (~7px) ░░░░░░░░░░░░░░░░░░░░░░░░░░│     }
  └──────────────────────────────────────────────────────────┘
   ░ = невидимая DWM-рамка («уши»), обрезается DwmpUpdateAccentBlurRect (dwmapi.dll #159)
```

Почему не используются сторонние обходы:
- GDI `SetWindowRgn` (`AccentFlags |= 0x10`) ломает hit-test ресайза по краям и штатную тень окна;
- маска `0xE00` (`0x200 | 0x400 | 0x800`) на Win10 18363 ломает `Transparent` (`ET 1`) и `Solid` (`ET 2`).

В GlassPlatform используется **чистый бит `ACCENT_ENABLE_BLUR_RECT` (`1 << 9 = 0x200`)** без `0x400 | 0x800`
(при `ET 3` с `alpha == 0` дополнительно снимается `0x2`), а затем вызывается недокументированный
экспорт **`dwmapi.dll` ordinal `159` (`DwmpUpdateAccentBlurRect`)**.

### Жизненный цикл обрезки и защита live-ресайза

Во время перетаскивания кромки `GetWindowRect` обновляется синхронно, а `DWMWA_EXTENDED_FRAME_BOUNDS`
отстаёт на 1 кадр DWM. Наивная формула `rcExt.top - rcWindow.top` при растягивании вверх давала
положительный сдвиг (20–50 px) и «выгрызала» полосу заголовка. Поэтому `rcBlur.top` фиксируется в `0`,
а отступы `(L, R, B)` кэшируются в window property `GlassPlatform.Win10FrameInsets`.

```mermaid
flowchart LR
  subgraph APPLY["1 · Включение эффекта (ET 1..4)"]
    E1["IsWin10ClipEligibleRootHwnd<br/>WS_THICKFRAME / WS_DLGFRAME / WS_CAPTION<br/>исключены: #32768 · ComboLBox · Tooltip · Tray · NOREDIRECTION"]
    E1 --> E2["AccentFlags |= 0x200<br/>→ SWCA"]
    E2 --> E3["SetProp Win10AccentBlurRect=1<br/>измерить L, R, B (Per-Monitor V2)<br/>сохранить Win10FrameInsets"]
    E3 --> E4["DwmpUpdateAccentBlurRect<br/>rcBlur = {L, 0, W-R, H-B}"]
  end

  subgraph RESIZE["2 · Live-ресайз / перетаскивание"]
    R1["WM_ENTERSIZEMOVE<br/>Win10InSizeMove = 1"] --> R2["WM_WINDOWPOSCHANGED<br/>rcBlur мгновенно из<br/>GetPhysicalWindowRect +<br/>кэш Win10FrameInsets"]
    R2 --> R3["WM_EXITSIZEMOVE<br/>Win10InSizeMove = 0<br/>пересчёт по DWMWA_EXTENDED<br/>(учёт смены DPI монитора)"]
  end

  subgraph DETACH["3 · Отключение (ET 0 / detach)"]
    D1["ШАГ 1 (ДО SWCA!)<br/>DwmpUpdateAccentBlurRect<br/>RECT{-1, 0, 0, 0}"] --> D2["ШАГ 2<br/>SWCA без бита 0x200<br/>(ACCENT_DISABLED)"]
    D2 --> D3["ClearWin10AccentBlurRectCache<br/>снять Win10AccentBlurRect ·<br/>Win10FrameInsets · Win10AcrylicEver"]
  end

  APPLY -.-> RESIZE
  RESIZE -.-> DETACH

  classDef crit fill:#f851491a,stroke:#f85149;
  class D1 crit;
```

> **Критический порядок при отключении:** `DwmpUpdateAccentBlurRect({-1, 0, 0, 0})` обязан вызываться
> **до** `SWCA` без `0x200`. В обратном порядке `udwm.dll` игнорирует сброс и оставляет старый clip-rect.

---

## 3. Windows 10 Acrylic (`ET 4`): инициализация и `1px`-шаг высоты `h - 1 ↔ h`

На стоковом `udwm.dll` Windows 10 (18363):
1. Промежуточный сброс `ACCENT_DISABLED (0) + DwmFlush()` или повторный `DwmEnableBlurBehindWindow(FALSE)` / `RDW_FRAME` на видимом root-окне сбивает NC-заголовок в непрозрачный белый дефолт.
2. При прямом переходе в `ET 4`, смене тинта (`SwcaTintLast != tintAbgr`) или смене `AccentState` (`ET 3 ↔ ET 4`) `CAccentAcrylicBlurBehind` не пересобирает кисть до события изменения размера окна (`CWindowData::OnWindowSizeUpdated`).

Решение — **`KickWin10AcrylicWindowSize`**: кратковременный шаг по **нижней кромке внутрь** (`h - 1 → h`)
с флагами `SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOSENDCHANGING | SWP_NOREDRAW | SWP_DEFERERASE`
и подавлением `WM_WINDOWPOSCHANGED`/`WM_SIZE` в `RootSubclassProc`.

```mermaid
sequenceDiagram
  autonumber
  participant Caller as SetWindowBackdrop<br/>(поток-владелец HWND)
  participant Sub as RootSubclassProc<br/>(WndCompat)
  participant DWM as udwm.dll / DWM
  participant App as Окно приложения<br/>(DirectUI / UIRibbon / Win32)

  Note over Caller: Триггер kick: !win10AlreadyAcrylic ИЛИ<br/>смена тинта (SwcaTintLast) ИЛИ смена ET (SwcaLastState)<br/>(для Shell_*TrayWnd вместо kick: ACCENT_DISABLED + DwmFlush)

  Caller->>DWM: SWCA(ACCENT_ENABLE_ACRYLICBLURBEHIND, flags |= 0x200)
  Caller->>DWM: DwmpUpdateAccentBlurRect(rcBlur)

  Caller->>Caller: SetProp Win10InAcrylicKick = 1<br/>SetProp Win10InSizeMove = 1

  Caller->>DWM: SetWindowPos(w, h - 1, SWP_NOSENDCHANGING | NOREDRAW | DEFERERASE)
  DWM-->>Sub: WM_WINDOWPOSCHANGED / WM_SIZE
  Sub->>Sub: IsWin10AcrylicKickActive(hwnd) == true<br/>→ подавить сообщение (return 0)
  Note right of App: Приложение НЕ получает WM_SIZE:<br/>нет перевёрстки и мерцания,<br/>кнопки справа-сверху не сдвигаются

  alt Самая первая инициализация акрила (!Win10AcrylicEver)
    Caller->>DWM: DwmFlush() (создание blur-шейдера)
  else Повторная пересборка (смена тинта или ET 3 ↔ 4)
    Note over Caller: Без DwmFlush() — нет паузы 300–600 мс на слабых ПК/VM
  end

  Caller->>DWM: SetWindowPos(w, h, SWP_NOSENDCHANGING | NOREDRAW | DEFERERASE)
  DWM-->>Sub: WM_WINDOWPOSCHANGED / WM_SIZE (подавлено)

  Caller->>Caller: RemoveProp Win10InAcrylicKick<br/>RemoveProp Win10InSizeMove
  Caller->>DWM: DwmpUpdateAccentBlurRect(rcBlur) — фиксация обрезки
```

- Почему **высота внутрь (`h - 1 ↔ h`)**, а не ширина наружу (`w + 1 → w`): системные кнопки
  свёртывания/закрытия привязаны к правому верхнему углу — изменение ширины сдвигало их на 1 px и
  открывало белую 1 px полосу справа.
- `SWP_NOSENDCHANGING` позволяет обновлять размер даже на **неизменяемых окнах** без `WS_THICKFRAME`.
- На **первом `ATTACH`** обычного Win32-окна (`!explorerShellRoot`, `!wasAlreadyApplied`) перед
  первичным SWCA выполняются `DwmExtendFrameIntoClientArea({0,0,0,0})` + `DwmEnableBlurBehindWindow(FALSE)` +
  `RDW_FRAME`; на повторных переприменениях они пропускаются (кроме выхода из DWM-режима по маркеру
  `GlassPlatform.Win10DwmBlurApplied`).

---

## 4. Windows 11 SWCA Acrylic (`ET 4/5`): прозрачный NC-заголовок и отложенный reassert

На Windows 11 SWCA-акрил (`ET 4`, `ET 5`) по умолчанию рисуется только в клиентской области, а
NC-заголовок остаётся залит системным цветом. Кроме того, `WM_ACTIVATE` / `WM_ACTIVATEAPP` приходят
**после** `WM_NCACTIVATE`, и приложение/DWM успевают вернуть системный заголовок поверх нашего apply.

```mermaid
sequenceDiagram
  autonumber
  participant Win as Windows / DWM
  participant Core as RootEvents /<br/>SetWindowBackdrop
  participant Sub as RootSubclassProc /<br/>ExplorerRootSubclassProc

  Win->>Core: WM_NCACTIVATE (смена Active ↔ Inactive)
  Core->>Core: IsWin11AcrylicTitlebarEligible(hwnd)?<br/>(GA_ROOT, THICK/DLGFRAME, не layered/UWP/tray/tool)
  Note over Core: Если ET 5 и альфа Active != Inactive:<br/>снимаем флаг 0x2 (MODERN_ACRYLIC_RECIPE → Classic)

  Core->>Win: DwmMakeWindowTransparent(TRUE)
  Core->>Win: SWCA(ACCENT_ENABLE_ACRYLICBLURBEHIND)
  Core->>Win: ApplyWin11AcrylicTitlebarFrame:<br/>DWMWA_CAPTION_COLOR = DWMWA_COLOR_NONE<br/>+ DwmExtendFrameIntoEntireClientArea(TRUE)<br/>SetProp Win11AcrylicTitlebarMode = 3
  Core--)Sub: PostMessage(WM_GLASS_SWCA_TITLEBAR_REASSERT = 0x227)

  Win->>Win: Приложение / DWM обрабатывают WM_ACTIVATE / WM_ACTIVATEAPP<br/>(могут вернуть системный caption)

  Sub->>Win: Обработка 0x227 → ReassertWin11AcrylicTitlebar:<br/>повтор DWMWA_CAPTION_COLOR = NONE + extend<br/>+ RedrawWindow(RDW_FRAME | RDW_UPDATENOW)
  Note right of Sub: TriggerWindowNCRendering здесь НЕ вызывается:<br/>он шлёт WM_NCACTIVATE и вызвал бы петлю
```

При смене эффекта на `ET 0..3`/`6..8`, включении `NoBackdrop` или detach вызывается
`RestoreWin11AcrylicTitlebarFrame`: `DWMWA_CAPTION_COLOR = DWMWA_COLOR_DEFAULT`, снятие extend,
удаление `GlassPlatform.Win11AcrylicTitlebarMode` и `SWP_FRAMECHANGED`.

---

## 5. Анимация переходов `Active ↔ Inactive` (`WM_GLASS_SWCA_TINT_ANIM` → `0x4751`)

Управляется параметрами `Root\StateTintAnimation` (`1` — включено; по умолчанию `0`) и
`Root\StateTintAnimationDuration` (`50..1000` мс; пресеты в `GlassSettings` `100/200/300/400`,
по умолчанию `200`), и всегда уважает системную настройку Windows (`SPI_GETCLIENTAREAANIMATION`).

Поскольку `Root\Active\EffectType` и `Root\Inactive\EffectType` независимы, переход может идти и
между разными эффектами: кадры интерполяции рендерятся в `AccentState` целевого состояния, а
начальный цвет `fromAbgr` берётся из `GetWindowCompositionAttribute` (или кэша `GlassPlatform.SwcaTintLast`).

```mermaid
sequenceDiagram
  autonumber
  participant Ev as WM_NCACTIVATE /<br/>ApplyRootSwcaBackdrop
  participant SWCA as SwcaBackdrop<br/>(Prepare / Tick / Final)
  participant Sub as RootSubclassProc<br/>(поток-владелец)
  participant DWM as udwm.dll / DWM

  Ev->>SWCA: TryGetSwcaAccentTint → fromAbgr<br/>(GWCA, фоллбэк: prop SwcaTintLast)
  Ev->>SWCA: Проверка условий:<br/>StateTintAnimation=1 · SPI_GETCLIENTAREAANIMATION=1<br/>IsWindowVisible && !IsIconic · fromAbgr != toAbgr

  alt Условия не выполнены (или скрыто / ET 0..1 / DWM ET 6..8)
    Ev->>DWM: Синхронный SetWindowBackdrop(toAbgr)
  else Запуск анимации (Win11 ET 4..5 · Win10 ET 2..4)
    Ev->>DWM: SetWindowBackdrop(fromAbgr)<br/>(обновить border/caption/extend БЕЗ скачка цвета)
    Ev->>SWCA: PrepareSwcaTintAnimation(from, to, targetET)<br/>сохранить GlassPlatform.SwcaTint* в props
    SWCA--)Sub: PostMessage(WM_GLASS_SWCA_TINT_ANIM = 0x226)

    Sub->>SWCA: StartSwcaTintAnimation
    Sub->>Sub: SetTimer(kSwcaTintTimerId = 0x4751)<br/>шаг: 15 мс (Win10 ET 4: 25 мс)

    loop Каждый WM_TIMER (0x4751), пока elapsed < duration
      Sub->>SWCA: TickSwcaTintAnimation:<br/>ease-out cubic → lerp ABGR(from, to, t)
      alt Win11 ET 4 / 5
        SWCA->>DWM: ApplyRawSwcaAccent(lerpAbgr)
      else Win10 ET 2 / 3 (Solid / Blur)
        SWCA->>DWM: ApplyRawSwcaAccent(lerpAbgr, flags |= 0x200)
        SWCA->>DWM: SyncWin10AccentBlurRect(force=true)
      else Win10 ET 4 (Acrylic · вариант A, без снятия 0x200)
        SWCA->>DWM: ApplyRawSwcaAccent(lerpAbgr, flags |= 0x200)
        SWCA->>DWM: StepWin10AcrylicAnimHeight (1× SetWindowPos: h-1 ↔ h)<br/>prop Win10AcrylicHeightShrunk · подавление WM_SIZE
        SWCA->>DWM: SyncWin10AccentBlurRect (по кэшу Win10FrameInsets)
      end
    end

    Note over SWCA,DWM: Финальный кадр (t = 1.0) или досрочная отмена<br/>(CancelSwcaTintAnimation / WM_ENTERSIZEMOVE / detach)
    SWCA->>DWM: ApplySwcaTintAnimationFinalFrame(toAbgr)<br/>Win10 ET4: гарантированный возврат исходной высоты h без DwmFlush()
    Sub->>Sub: KillTimer(0x4751) · очистка GlassPlatform.SwcaTint*
  end
```

### Сводка режимов анимации и собственных окон `GlassSettings`

| Платформа и `ET` | Шаг таймера | Политика кадра | Как DWM пересобирает кадр |
|---|---|---|---|
| **Win11 · `ET 4`** | `15 мс` | `ACRYLICBLURBEHIND`, `flags = 0` | `SWCA` напрямую |
| **Win11 · `ET 5`** | `15 мс` | `ACRYLICBLURBEHIND`, `flags = 0x2` (или `0` при разных альфах) | `SWCA` напрямую |
| **Win10 · `ET 2`** | `15 мс` | `GRADIENT`, `flags = 0x2 \| 0x200` (+ рамка) | `SWCA` + `DwmpUpdateAccentBlurRect(force)` |
| **Win10 · `ET 3`** | `15 мс` | `BLURBEHIND`, `flags = 0x2 \| 0x200` (без `0x2` при `alpha=0`) | `SWCA` + `DwmpUpdateAccentBlurRect(force)` |
| **Win10 · `ET 4`** | `25 мс` | `ACRYLICBLURBEHIND`, `flags = 0x200` (без `0x2`, `alpha=0 → 1`) | `SWCA` + 1× `SetWindowPos (h-1 ↔ h)` с подавлением `WM_SIZE` + кэшированный `blur-rect` |

- **Собственные окна `GlassSettings` на Windows 10** (`MainWindow` `ET 3/4` и `TextVisualTuningWindow` `ET 4`)
  вызывают `StartHostSwcaTintAnimation` / `CommitWin10WindowBackdrop` через нативную обёртку
  `GlassSettings/Native/WindowBackdropNative.cpp` и подчиняются тем же ключам `Root\StateTintAnimation*`.
  Для развёрнутого на весь экран окна (`IsZoomed`) на Win10 `ET 4` `StartHostSwcaTintAnimation` возвращает
  `false` (`1px`-шаг высоты невозможен), и вызывающая сторона применяет целевой тинт синхронно.
  Для режима «Размытие» (`GlassSettings\WindowBackdrop = 4`) поверх SWCA `ET 3` дополнительно
  накладывается системный шум WinUI 3 (`NoiseAsset_256x256_PNG.png`).

---

## 6. Межмодульные Window Properties на `HWND`

Поскольку `GlassShared` — статическая библиотека, слинкованная отдельно в `GlassCore.dll` и
`WndCompat.dll`, разделяемое состояние окна хранится в `HWND`-свойствах (`GetPropW` / `SetPropW`):

| Window Property | Назначение |
|---|---|
| `GlassPlatform.Win10AccentBlurRect` | Активна обрезка `0x200` + `DwmpUpdateAccentBlurRect` |
| `GlassPlatform.Win10FrameInsets` | Упакованные измеренные отступы невидимой рамки `(L, R, B)` |
| `GlassPlatform.Win10InSizeMove` | Идёт `WM_ENTERSIZEMOVE..WM_EXITSIZEMOVE` (или `1px`-шаг): читать кэш отступов |
| `GlassPlatform.Win10InAcrylicKick` | Активен `1px`-шаг `h - 1 ↔ h`: `RootSubclassProc` подавляет `WM_WINDOWPOSCHANGED`/`WM_SIZE` |
| `GlassPlatform.Win10AcrylicHeightShrunk` | Окно сейчас на высоте `h - 1`; обязанность вернуть `+1` в финале/отмене/detach |
| `GlassPlatform.Win10AcrylicEver` | Первая инициализация акрила выполнена (повторные kick идут без `DwmFlush`) |
| `GlassPlatform.Win10DwmBlurApplied` | Маркер ранее применённого DWM blur-behind (для сброса при выходе из DWM в SWCA) |
| `GlassPlatform.Win11AcrylicTitlebarMode` | Режим прозрачного NC-заголовка Win11 (`3`: caption NONE + blur + extend) |
| `GlassPlatform.SwcaTintLast` / `SwcaTintCached` | Последний применённый тинт ABGR (источник `fromAbgr`, когда `GWCA` не поддерживается) |
| `GlassPlatform.SwcaLastState` / `SwcaAppliedFlags` | Последние применённые `AccentState` и `AccentFlags` (детектор смены `ET` без смены тинта) |
| `GlassPlatform.SwcaTint*` | Состояние текущей анимации (`Active`, `From`, `To`, `State`, `Flags`, `Start`, `Duration`, `TickCount`) |

---

## Проектные заметки в репозитории

- [`GlassShared/docs/win10-swca-backdrop.md`](https://github.com/musicstashall/GlassPlatform/blob/master/GlassShared/docs/win10-swca-backdrop.md) — подробная история экспериментов и границы стокового Win10
- [`GlassShared/docs/win11-swca-acrylic-titlebar.md`](https://github.com/musicstashall/GlassPlatform/blob/master/GlassShared/docs/win11-swca-acrylic-titlebar.md) — прозрачный NC-заголовок Win11 и анимация S3
- [`GlassSettings/docs/GlassSettings-window-backdrop.md`](https://github.com/musicstashall/GlassPlatform/blob/master/GlassSettings/docs/GlassSettings-window-backdrop.md) — бэкдроп и анимации собственных окон `GlassSettings`
- [`GlassShared/src/SwcaBackdrop.cpp`](https://github.com/musicstashall/GlassPlatform/blob/master/GlassShared/src/SwcaBackdrop.cpp) · [`GlassShared/include/Helpers/SwcaBackdrop.h`](https://github.com/musicstashall/GlassPlatform/blob/master/GlassShared/include/Helpers/SwcaBackdrop.h)

← [09 · Конфигурация и эффекты](09-registry) · [05 · Классификация окон](05-window-classifier) · [08 · IPC](08-ipc) · [Главная](Home)
