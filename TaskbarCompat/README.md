# TaskbarCompat

**Связанный код:** `TaskbarCompat/`  
**Гайд:** [docs/TaskbarBorders.md](docs/TaskbarBorders.md)

## Назначение

`TaskbarCompat.dll` — XAML-патчинг панели задач Win11 в `explorer.exe` (lazy по Tray-аттачу) и смежных окон (выбор раскладки, переполнение области уведомлений, тултипы).

| Surface | HWND / элемент | Статус |
|---------|----------------|--------|
| Taskbar | `Shell_*TrayWnd` island (`BackgroundFill` / `BackgroundStroke`) | активен |
| InputSwitcher | `Shell_InputSwitchTopLevelWindow` → тип `…TextInput.Common.InputSwitcher` | активен (v1) |
| Tray overflow | `TopLevelWindowForOverflowXamlIsland` → `SystemTray.NotificationAreaOverflow` / `Border#OverflowFlyoutBackgroundBorder` | активен (v1) |
| HoverFlyout | `XamlExplorerHostIslandWindow` → `HoverFlyoutBackgroundControl` / `Border#HoverFlyoutBackground` | активен; только XAML |
| Taskbar ToolTip | `Xaml_WindowedPopupClass` → тип `Windows.UI.Xaml.Controls.ToolTip` | активен; R от трея; только XAML |
| Taskbar MenuFlyout | `Xaml_WindowedPopupClass` → тип `MenuFlyoutPresenter` → Border | активен; SizeChanged; только XAML |

Модель как у Windhawk Taskbar Styler: **одна** DLL, один WUX IXDE (`VisualDiagConnection1`). UICompat в explorer не грузится.

## Структура (ключевое)

| Папка / файл | Роль |
|--------------|------|
| `config/TaskbarRegistry.*` | `Tray\` / `Tray\Xaml\*` |
| `xaml/XamlDiagInit.*` | IXDE / TAP schedule |
| `xaml/TaskbarTapSite.*` | TAP site + marshal shutdown/reapply |
| `xaml/TaskbarVisualTreeWatcher.*` | VTC → registries |
| `xaml/TaskbarBackgroundRegistry.*` | фон/бордюр/зоны трея |
| `xaml/InputSwitchPanelRegistry.*` | backdrop/углы/бордюр InputSwitcher |
| `xaml/TrayOverflowPanelRegistry.*` | backdrop/углы/бордюр tray overflow; theme-Stop: Neutral только на Border, Root = ClearValue |
| `xaml/TrayHoverFlyoutPanelRegistry.*` | backdrop/углы/бордюр HoverFlyout (превью приложений) |
| `xaml/TrayTooltipPanelRegistry.*` | backdrop/углы/бордюр taskbar ToolTip; theme-Stop: без SetValue(stale) Background |
| `xaml/TrayMenuFlyoutPanelRegistry.*` | backdrop/углы/бордюр MenuFlyout (Border chrome) |
| `xaml/brushes/*`, `xaml/effects/*` | Backdrop / blur; Neutral = ThemeResource Acrylic (`XamlReader`) |

**Потоки:** apply InputSwitch / Overflow / HoverFlyout / Tooltip / MenuFlyout — sync на VTC UI; reload — `RunAsync` + `weak_ptr`/`shutdown`; restore — heap-payload ≤250 мс. Без `Loaded`/`DispatcherTimer` в чужом XAML.

**Theme → Stop (Overflow / Tooltip):** см. [TaskbarBorders.md](docs/TaskbarBorders.md) — Neutral ThemeResource только на flyout Border / ToolTip Background; не RootGrid; не `SetValue(original)` Background после epoch. Баровый `TaskbarBackgroundRegistry` для этих симптомов не трогать.

## Выгрузка

`TaskbarCompat_Shutdown` → `ShutdownActiveWatcher` → `RestoreAllFills` (tray + InputSwitch + Overflow + HoverFlyout + Tooltip + MenuFlyout) → Unadvise. Без отдельных Wait под смежные панели.

`ShutdownActiveWatcher` прибирает **оба** комплекта: активную сессию (`g_activeWatcher`) и брошенную (`g_pending*`, см. ниже). На Stop — ещё и COM-drain в `TaskbarCompat_StopXamlDiagnostics` (паритет UICompat: PeekMessage-pump + `CoFreeUnusedLibraries`, ожидание `objectCount==0` до ~2.5 с) — иначе residual-гейт `TryDropIxdeResidualModule` в GlassCompat сразу читал `objectCount=1` и оставлял `TaskbarCompat.dll` загруженным в explorer.

## Повтор TAP/Advise после неудачного старта (self-heal)

Сценарий (инцидент 2026-12-04, Win11, лог LogViewer): платформа стартовала, IXDE поднимался (`InitializeXamlDiagnosticsEx OK`), VTC-walk внутри `AdviseVisualTreeChange` уже патчил MenuFlyout/HoverFlyout, но сам Advise не проходил (`E_UNEXPECTED`, раса с XAML-хостом при старте explorer) — `SetSiteImpl` выходил до постановки таймеров патча и до публикации `g_activeWatcher`. Последствия: таскбар без патчей (pending-Rectangle никто не ретраил), на стопе `ShutdownActiveWatcher` видел «nothing to stop» (пустой `lParam` у `WM_GLASS_TASKBAR_XAML_SHUTDOWN`) — стеклянные меню оставались применёнными, Unadvise не выполнялся, `objectCount≠0` → модуль не выгружался. Повтор `kTrayIxdeRetryTimerId`, созданный для такого случая, был мёртв: у таймера не было `WM_TIMER`-обработчика.

Теперь:

- **stash (`g_pendingWatcher`/`g_pendingVts`)** — watcher+vts3 живут в нём с момента создания; fail-ветки (неудачный Advise / SEH в SetSite) больше не теряют объекты: патчи walk-а остаются в registries сессии, а Unadvise/Restore делает либо повтор, либо Stop (`ResolvePendingSessionIfStopping` / `ShutdownActiveWatcher`). Defensive `UnadviseVisualTreeChange` на fail (parity UiTapSite) — LVT не держит callback.
- **повтор Advise** — `TaskbarTapSite::RetryPendingSession` (SEH-обёртка, из `WM_TIMER(kTrayIxdeRetryTimerId)` и `WM_GLASS_TASKBAR_IXDE_RETRY`): бэкофф 2→4→8→16→20 с; успех публикует сессию и ставит таймеры патча (1.2/2.8/5.2 с) — pending-Rectangle и перепатч добираются ими. Без stash — прежний перезапуск бёрста IXDE (`TaskbarCompat_ScheduleIxdeRetry`).
- **новая сессия SetSite** заменяет stash (старую прибирает `RunShutdownSession`) — восстановление возможно и без таймера, если XAML-хост сам переделал TAP.
- **логи** — «тихие» ветки SetSite/Retry пишутся в LogViewer через `SafeDebugLog` (DebugLog под SEH: AV логгера не валит explorer, текст дублируется в OutputDebugString).

Гонки: `g_setSiteBusy` сериализует SetSite/Retry со `ShutdownActiveWatcher` (stash в руках потока не трогается — его приберёт сам поток через store-then-check `ResolvePendingSessionIfStopping`).

## Особенности старта (race WndCompat ↔ TaskbarCompat)

`WndCompat.dll` грузится раньше `TaskbarCompat.dll` при старте `explorer.exe` и сканирует мосты трея уже до того, как `TaskbarCompat_PrepareXamlDiagnostics()` поднимет `g_tapPathReady`. Экспорты `TaskbarCompat_NotifyTrayTrackBarHwnd` / `TaskbarCompat_NotifyContentBridgeWindow` принимают уведомления **до** готовности TAP — интерес IXDE накапливается независимо от `g_tapPathReady`, и `PrepareXamlDiagnostics()` вызывает `ScheduleIxdeThreadIfPossible()` в конце, чтобы IXDE стартовал сразу, если интерес уже набит.

Если уведомление отбрасывать из-за `!g_tapPathReady`, IXDE никогда не стартует и панель задач остаётся без патчей до следующего цикла платформы.

## Особенности выгрузки (shutdown)

`SetSiteImpl(nullptr)` вызывает `TaskbarTapSite::ShutdownActiveWatcher()` **до** выпуска `m_site`:
- `g_activeVts` указывает на `m_site`, а `RunShutdownSession()` вызывает `UnadviseVisualTreeChange` через него.
- Без предварительного `ShutdownActiveWatcher()` watcher остаётся advisen в LVT после отключения IXDE, `objectCount` не обнуляется, `TaskbarCompat` не выгружается после стопа, а `RestoreAllFills` не отрабатывает — патчи трея (меню/тултипы) остаются применёнными в выгружающемся образе.

`WM_GLASS_TASKBAR_XAML_SHUTDOWN` с пустым `lParam` означает, что `ShutdownActiveWatcher()` попал в ветку «нет активного watcher» и не выполнил `Unadvise`/`Release` watcher/VTS. Пара строк «`пустой lParam`» + «`Shutdown: nothing to stop`» в логе стопа — маркер брошенной TAP-сессии (Advise не прошёл / SEH в SetSite): см. раздел «Повтор TAP/Advise после неудачного старта (self-heal)».
