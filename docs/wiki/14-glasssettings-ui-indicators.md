# 14 · UI-индикатор TaskbarCompat и пределы `DiagTaskbar`

В таблице «Процессы» (`InjectRuntimeModuleTable`) ячейка «Task» использует два поля
`InjectProcessMap`: `ModuleBits.Taskbar` и `DiagFlags.Taskbar`. Если модуль загружен,
а диагностический флаг не установлен, UI окрашивает точку в предупреждающий цвет и
показывает tooltip `Runtime_TaskbarIxdeNotActive`.

## Что именно показывает флаг

| Поле | Значение | Подтверждённый смысл |
|---|---:|---|
| `ModuleBits.Taskbar` | `1` | DLL `TaskbarCompat` загружена в процессе |
| `DiagFlags.Taskbar` | `1` | Флаг опубликован при завершении `TaskbarCompat_Initialize` или повторно выставлен `GlassCompat` по факту загруженного модуля |
| `DiagFlags.Taskbar` | `0` | Флаг сейчас не опубликован; само по себе это не устанавливает, успешен ли TAP/`Advise` |

`DiagLifecycleTaskbar` — alias того же `DiagTaskbar`, а не независимый `IXDE_OK`.
`TaskbarCompat_Initialize` выставляет флаг после setup, а
`GlassCompat::RepublishDiagFlagsFromLoadedModules` выставляет его, если `TaskbarCompat`
загружен. Поэтому `DiagFlags.Taskbar == 1` **не доказывает**, что `AdviseVisualTreeChange`
успешен или что XAML-патчи применены; `0` также не является однозначной сигнатурой сбоя TAP.
В `InjectProcessMap` для этого UI-пути нет отдельного бита успешного IXDE/TAP.

Условие warning в `InjectRuntimeModuleTable` — `ModuleBits.Taskbar == 1` и
`DiagFlags.Taskbar == 0`. При нём используется `ProcessStatusColors.Starting` (`#E6BE00`)
и tooltip:

- en: *"TaskbarCompat module loaded, but XAML VisualTree (IXDE) subsystem is not active — taskbar patches were not applied"*
- ru: *"Модуль TaskbarCompat загружен, но подсистема XAML VisualTree (IXDE) не активирована — патчи панели задач не применены"*

Текст tooltip описывает предполагаемую причину, а не проверенное состояние TAP. Успешный
`RetryPendingSession` публикует watcher и возобновляет таймеры патчей, но не меняет
`DiagTaskbar`; точка не зеленеет только из-за успешного retry. `RowVisual.AppliedDiagFlags`
обеспечивает перерисовку при фактическом изменении флага.

## Связанные правки

- `TaskbarCompat/xaml/XamlDiagInit.cpp` — настройка IXDE scheduling и жизненного цикла.
- `TaskbarCompat/xaml/TaskbarTapSite.cpp` — активная/pending TAP-сессия, retry `Advise` и cleanup; см. [раздел 06](06-win11-xaml).
- `GlassSettings/Controls/InjectRuntimeModuleTable.xaml.cs` — условие warning для ячейки Task.

Исторический контекст: PR #39 · ← [10](10-unload) · → [11](11-tools)
