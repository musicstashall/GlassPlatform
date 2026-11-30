# 14 · UI-индикаторы неудачи патчинга панели задач (GlassSettings)

На странице «Процессы» (`InjectRuntimeModuleTable`) таблица процесс × модуль показывает
точки по `ModuleBits` (модуль загружен) и цвет beacon'а процесса (Active / Rejected /
Residual). До fix'а PR #39 колонка «Task» (TaskbarCompat) показывала зелёную точку,
когда модуль загружен, даже если IXDE / XAML VisualTree не активировался и патчи
панели задач не применялись. Все подсистемы считались «запущенными», хотя панель
терпела неудачу.

## Сигнатура бага в данных

| Поле | Значение | Смысл |
|------|----------|-------|
| `ModuleBits.Taskbar` | `1` | TaskbarCompat DLL загружена в процессе |
| `DiagFlags.Taskbar` | `0` | IXDE / XAML VisualTree не активирован — патчи не применены |

Итого: зелёная точка в таблице, но панель без патчей. Было невидимо в главной таблице;
виделось только в детальном диалоге подсистем (строка «XAML VisualTree» без точки).

## Индикатор

Если `ModuleBits.Taskbar == 1` и `DiagFlags.Taskbar == 0`, точка в колонке «Task»
окрашивается в `ProcessStatusColors.Starting` (#E6BE00 — жёлто-оранжевый) с
tooltip'ом `Runtime_TaskbarIxdeNotActive`:

- en: *"TaskbarCompat module loaded, but XAML VisualTree (IXDE) subsystem is not active — taskbar patches were not applied"*
- ru: *"Модуль TaskbarCompat загружен, но подсистема XAML VisualTree (IXDE) не активирована — патчи панели задач не применены"*

`RowVisual.AppliedDiagFlags` добавлен в отслеживание изменений строки, так что
перерисовка точки происходит автоматически при смене `DiagFlags` (например, после
повторного запуска платформы, когда IXDE стартует).

## Связанные правки

- `TaskbarCompat/xaml/XamlDiagInit.cpp` — убран `g_tapPathReady`-guard в
  `NotifyTrayTrackBarHwnd` / `NotifyContentBridgeWindow`, убран сброс
  `g_ixdeSurfaceInterestOrKick` в `PrepareXamlDiagnostics`, добавлен
  `ScheduleIxdeThreadIfPossible()` в конце `PrepareXamlDiagnostics`.
- `TaskbarCompat/xaml/TaskbarTapSite.cpp` — `SetSiteImpl(nullptr)` вызывает
  `ShutdownActiveWatcher()` до выпуска `m_site`, чтобы `objectCount` обнулялся и
  `TaskbarCompat` выгружался после стопа.
- `GlassSettings/Controls/InjectRuntimeModuleTable.xaml.cs` — `EndProcess` теперь
  `CloseMainWindow()` → `WaitForExit(3000 мс)` → `Kill(entireProcessTree: false)`;
  добавлен `RestartExplorerIfNeeded()` (явный запуск `explorer.exe` после завершения,
  как в Диспетчере задач).

Источник: PR #39, ветка `arena/388a24d9-glassplatform` · ← [10](10-unload) · → [11](11-tools)
