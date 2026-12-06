# 11 · GlassShellExt, LogViewer и GlassSettings

Помимо ядра инжекции в решение входят три пользовательских инструмента: интеграция с
меню проводника Win11, диагностика в реальном времени и безопасное управление
настройками.

**`GlassShellExt` & Sparse MSIX.** Реализует `IExplorerCommand` для контекстного меню
Windows 11. Регистрируется классическим `regsvr32` (`DllRegisterServer` /
`DllUnregisterServer`) либо компактным меню через `GlassShellSparse` MSIX с трамплином
на `explorer.exe`. Ручная запись ключей `shellex\ContextMenuHandlers`,
`CLSID\…\InprocServer32` и `ExplorerCommandHandler` запрещена.

**`LogViewer` (Named Pipe).** Принимает поток структурированных диагностических
сообщений из `GlassHost`, `GlassCompat` и `UICompat` по каналу
`\.\pipe\GlassPlatform.Log`, позволяя фильтровать лог по PID и подсистеме.
Логи платформы — `%LOCALAPPDATA%\GlassPlatform\Logs`, дампы — `Crashes`.

**`GlassSettings` (WinUI 3).** Клиент на .NET 9 / WinUI 3: редактирование всех
параметров (включая индикацию параллельных разделов `Root` / `Popup`), мгновенный
`WM_GLASS_SYNC_CONFIG`, флаг `NoBackdrop=1`, импорт `.glassbackup v2` (49 OpenGlass-ключей)
и миграция профилей OpenGlass. На Windows 10 собственные окна приложения (`MainWindow` в
режимах `Acrylic` ET4 / `Blur` ET3 + слой системного шума WinUI 3 `NoiseAsset_256x256_PNG.png`
и `TextVisualTuningWindow` в фиксированном `Acrylic` ET4) управляются через нативные экспорты
`GlassSettings.Native.dll` (`WindowBackdropNative.cpp`) и используют общий механизм плавных
переходов состояний из `GlassShared` (`Root\StateTintAnimation` и
`Root\StateTintAnimationDuration`).

| Модуль | Артефакт | Роль |
|---|---|---|
| `GlassShellExt` | COM DLL + `GlassShellSparse.msix` | контекстное меню проводника |
| `LogViewer` | C# / named pipe UI | журналы в реальном времени |
| `GlassSettings` | `GlassSettings.exe` + `GlassSettings.Native.dll` | настройки, бэкапы, генерация полотен отражения |

## Службы и задачи: режимы запуска (Авто / Вручную / Отключена)

Служба `OpenGlassHost`, legacy-задачи OpenGlass (`OpenGlass Host`, `OpenGlass Legacy Host`)
и задачи платформы (`GlassPlatform.Win32 Autorun Task (x64)` / `(x86)`) управляются одной
моделью. Режим — отдельная ось от «работает»: запуск нигде не включает отключённую службу
или задачу как побочный эффект.

| Режим | Служба | Задача | Не запущена | Запущена |
|---|---|---|---|---|
| Авто | `SERVICE_AUTO_START` | задача и триггеры включены | «Готова», старт | «Работает», стоп |
| Вручную | `SERVICE_DEMAND_START` | задача включена, все триггеры выключены | «Вручную», старт | «Работает», стоп |
| Отключена | `SERVICE_DISABLED` | `ITaskSettings::Enabled = false` | «Отключена», запуск заблокирован | «Работает», стоп |

- **Страница «Системы»:** сплит-кнопка показывает статус по режиму; основная часть
  блокируется только когда запуск невозможен (нет задачи, «Отключена»), остановка работающей
  доступна всегда. В меню ровно два пункта — режимы, в которые можно перейти (Авто →
  «Вручную | Отключить», Вручную → «Авто | Отключить», Отключена → «Авто | Вручную»);
  «Отключить» сначала останавливает, затем выключает. Пункта «Удалить» нет — удаление
  остаётся за тумблером установки.
- **Главная:** тумблеры запускают только из «Готова» в Авто/Вручную, остановка — при работе
  в любом режиме.
- **Меню рабочего стола:** пункт заблокирован, если задачи нет или она в «Отключена» и не
  запущена; старт не включает отключённую задачу.
- **Явное включение** — только установщик (`StartPlatform(arch, enableIfDisabled)`) и меню
  «Авто» / «Вручную».
- **Сторож падений DWM:** карантин не выключает службу и legacy-задачу, а переводит их в
  «Вручную» (автозапуск снят, ручной запуск остаётся; явная «Отключена» не перетирается).
  Кнопка уведомления «Включить автозапуск и запустить» снимает карантин, переводит в «Авто»
  и запускает OpenGlass.

Подробности на GitHub: [`GlassSettings/docs/GlassSettings-development.md`](https://github.com/musicstashall/GlassPlatform/blob/master/GlassSettings/docs/GlassSettings-development.md),
[`GlassSettings/docs/GlassSettings-host-glass.md`](https://github.com/musicstashall/GlassPlatform/blob/master/GlassSettings/docs/GlassSettings-host-glass.md),
[`AGENTS.md`](https://github.com/musicstashall/GlassPlatform/blob/master/AGENTS.md).

Источник: [docs.html · раздел 11](https://glass-platform.ru/docs.html) · ← [10](10-unload) · → [12](12-build-signing)
