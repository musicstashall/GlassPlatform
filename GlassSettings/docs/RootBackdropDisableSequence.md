# Live OFF, ON и Stop для root backdrop

Процедура относится к `Root\NoBackdrop` и зарегистрированным root/контролам. Кодовые точки входа: [`RootBackdropLiveReload`](../Core/Platform/RootBackdropLiveReload.cs), [`RootEvents::ReapplyOpenRootBackdrops`](../../GlassCore/src/Subsystems/RootEvents.cpp), [`WndCompat::ApplyBackdropPolicyToTrackedRoots`](../../WndCompat/Root/RootSubclass.cpp) и [`RestoreWin32Chrome`](../../WndCompat/Root/Win32ChromeRestore.cpp).

## Значения политики

| Настройка / runtime | Значение | Смысл |
|---|---:|---|
| `Root\NoBackdrop` отсутствует или `0` | — | root backdrop разрешён |
| `Root\NoBackdrop=1` | — | backdrop отключён |
| `RootBackdropMode` в snapshot/кэше | `0` | Off |
| `RootBackdropMode` в snapshot/кэше | `1` | DWM/OpenGlass pipeline |
| `RootBackdropMode` в snapshot/кэше | `2` | SWCA |

`RootBackdropMode` не хранится отдельным ключом реестра. Он вычисляется из `NoBackdrop` и snapshot DWM/OpenGlass. Live OFF — мягкое отключение: hooks, subclass и списки отслеживания остаются установленными; runtime политика и визуальные пути переходят в Off. Stop — отдельный полный detach.

## Live OFF (`NoBackdrop=1`)

1. GlassSettings записывает `Root\NoBackdrop=1` и вызывает `RootBackdropLiveReload.NotifyNoBackdropChange(1)`.
2. `NotifyRootNoBackdropChanged` публикует mode `0`. `PublishRootBackdropMode` рассылает **один** `SignalReloadRender` при смене mode; `RootBackdropLiveReload` дополнительно сбрасывает fingerprint локального GlassCore.
3. Получив reload, участвующий injected-процесс выполняет `GlassCore_ReapplyOpenRootBackdrops`: обновляет root policy cache, синхронизирует OpenGlass-параметры, снимает backdrop-scoped hooks и отдельный ScrollBar IAT. LogViewer исключён из platform-wide sweep; GlassSettings/tool-host сохраняет свою локальную preview policy.
4. WndCompat обновляет policy cache и вызывает `RestoreWin32Chrome(LiveNoBackdrop)` в следующем порядке:
   - `NotifyExplorerRootBackdropPolicyChanged(false)` синхронно доставляет XAML policy на XAML Advise-поток. Там восстанавливается только HostBar (`HostBarOnly`); XAML popup-острова не включаются в live OFF restore.
   - обрабатываются tracked roots на их owner threads. Для Win11 Explorer root выполняется NC restore и redraw; для прочих roots восстанавливаются применимые chrome/class-brush/blur state.
   - освобождается удержание классического menu bar;
   - обновляется policy tracked controls (TreeView, ListView, Button, DirectUI, Rebar, ToolBar, ScrollBar, TrackBar, Explorer islands).
5. После WndCompat sweep Core синхронизирует ExplorerFrame hook уже для запрещённой политики, запускает shell chrome/root redraw и вызывает `ExplorerCompat_PostLiveDisableChromeRedraw`. Последний XAML finisher также маршалится на XAML Advise-поток.

**Не дублировать reload.** `RootBackdropLiveReload` не должен добавлять `NotifyDwmColorizationChanged` или отдельный `SignalReloadRender` поверх `PublishRootBackdropMode`: это создаёт второй sweep. Reset fingerprint — не доставка reload. Live OFF не вызывает `Root_DetachAll`.

## OpenGlass ownership на Win10 Explorer

Для `CabinetWClass` / `ExploreWClass` при активном OpenGlass non-client chrome остаётся собственностью OpenGlass. Это не блокирует отдельное применение настроенного Glass DWM root blur:

- DWM apply пропускает сброс blur/frame и `DwmExtendFrameIntoClientArea`, которые могли бы изменить OpenGlass chrome; разрешённое включение Glass DWM blur выполняется отдельно.
- В SWCA-ветке OpenGlass-owned root не переписывается. При передаче состояния Glass очищает собственные timer, animation/blur-rect cache и tracking, не сбрасывая настройки рамки OpenGlass.
- Успешное включение Glass DWM blur на Win10 помечается свойством `GlassPlatform.Win10DwmBlurApplied`. При live OFF или Stop `OnRootDetach` отключает blur только при наличии marker и удаляет его после успешного вызова. При ошибке teardown marker не снимается.
- Cleanup не вызывает `DwmExtendFrameIntoClientArea` и не сбрасывает margins/NC-атрибуты OpenGlass.

## Обратный sweep ON (`NoBackdrop=0`)

1. Runtime mode переключается на `1` (DWM/OpenGlass pipeline активен) или `2` (SWCA); смена mode инициирует reload.
2. В Core обновляется policy cache и включаются backdrop-scoped hooks.
3. WndCompat сначала rescans ранее пропущенные root/host окна, затем повторно применяет root policy на owner threads.
4. ExplorerCompat получает `allowed=true` и применяет HostBar policy на XAML Advise-потоке; затем обновляются tracked controls и ожидающий startup redraw.

Popup-материалы (`Menu`, `DropDown`, `ToolTip`) используют свои разделы реестра; taskbar оформляется отдельной политикой `Tray\` / `Tray\Xaml`.

## Stop / полный detach

Stop не является live OFF и на него нельзя переносить порядок `HostBarOnly` sweep. При shutdown XAML-код выполняет полный restore, затем снимает Advise; далее снимаются taskbar/control/root hooks и subclass через `Root_DetachAll`. `OnRootDetach` выполняет ownership-aware cleanup: на Win10 Explorer/OpenGlass отключает только помеченный Glass DWM blur, затем очищает Glass timer/cache/tracking; margins и NC-атрибуты OpenGlass не сбрасываются.

## Исключения и отдельные пути

| Окна / сценарий | Поведение |
|---|---|
| `Shell_TrayWnd` / `Shell_SecondaryTrayWnd` | Отдельная политика панели задач `Tray\`; не root backdrop policy |
| `ComboLBox` | Сохраняет специальный backdrop/paint путь и не трактуется как обычный root |
| Root-классы из `RootBackdropPolicy::IsHwndBackdropExempt` | Исключены из root backdrop apply |
| XAML popup-острова (Zone 2) | Не входят в live HostBarOnly restore; полный restore относится к shutdown |
| LogViewer | Изолирован: локальный host фиксирует SWCA mode, platform-wide root reapply — no-op |
| GlassSettings preview/tool host | In-process preview сохраняет свою политику и не теряет backdrop из-за глобального OFF |

Для XAML HostBar операции `IVisualTreeService` / `SetProperty` выполняются только на XAML Advise-потоке. Live OFF использует HostBarOnly; Stop — полный restore и последующий Unadvise.
