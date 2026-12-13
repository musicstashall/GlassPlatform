# AGENTS — GlassProject

## Language and documentation gate

**User-facing conversation: Russian. Documentation: English.** Before creating or
editing documentation, read [the documentation standard](contributing/documentation.md).
This includes READMEs, technical documents, agent instructions, and skills. The
language of existing text is not an exception. Do not bulk-translate unrelated
legacy content. Preserve justified literals, paths, and existing URL anchors.
Before commit and merge, review changed prose for English separately from UTF-8
and run `python3 contributing/check_documentation.py` (use `--base <merge-base-sha>`
for the full PR). Report exceptions and unchecked sources honestly. Local shared
symlink connections must be audited by a local agent; cloud agents must not claim
that inaccessible local rules were checked.

## Облачная ветка Arena

В Arena резервные копии `_backups/` и одноразовые HTML-макеты не создавать: изменения сохраняются в отдельной Git-ветке. Локальные требования backup ниже относятся к локальным агентам. Не удалять рабочие HTML-ресурсы приложения. **После каждой согласованной правки, перед тестом со стороны пользователя, обязательны коммит и push в текущую ветку без дополнительного согласования; визуальной приёмки для отправки кода в ветку не ждать. Это не разрешение выпускать GitHub Release или менять Wiki без согласования текста.** В отчёте указывать хэш, результат push и незавершённые проверки. Не останавливаться в ожидании подтверждения без конкретного вопроса.

После анализа загруженных пользователем файлов журналов сохранять необходимые выводы и удалять исходные файлы логов из каталога входящих вложений. Не накапливать их копии в репозитории. Изображения и другие вложения не считать логами и автоматически по этому правилу не удалять.

## Обязательная подготовка перед каждым слиянием

For every PR creation, merge preparation, or merge request, **reread from disk**
the shared [glass-merge](contributing/skills/glass-merge/SKILL.md) before acting.
It is the only canonical local/cloud procedure: full diff, Unreleased gate,
cleanup/documentation, checks/commit/push, PR/CI, pre-merge report, authorized merge,
and MERGED verification. Do not merge with open mandatory gates. A merge request
is not text approval for a code/mixed PR. Entirely non-code PRs use the skill's
exception: no entry or omission approval, but cleanup and checks still apply.
If a local entry point is unavailable, read the canonical tracked file directly.
Ignored agent directories may contain shared-skill symlinks and local instructions;
their absence in a clone neither cancels shared rules nor requires ignore changes.

## Порядок чтения

1. [CLAUDE.md](CLAUDE.md) — local rules through existing connections, if available; read shared tracked rules and skills whether or not this file is present.
2. [ARCHITECTURE.md](ARCHITECTURE.md) — процессы, mutex/events, InjectMap, линковка peer DLL
3. Индекс модулей — README в каталоге проекта (см. [Модули](#модули))
4. Выгрузка GlassCompat: [GlassCompat/docs/GlassCompat-unload.md](GlassCompat/docs/GlassCompat-unload.md) — **не ломать** path=1 vs BlockList

**GlassSettings (detail-страницы, транзакции UI+реестр+notice):** [GlassSettings/docs/GlassSettings-page-pipeline.md](GlassSettings/docs/GlassSettings-page-pipeline.md) — serial-конвейер `RunSequenceAsync`, порядок фаз Animating → RegistryMutation → Cosmetic → NoticeSync.

## Профиль (кратко)

| Параметр | Значение |
|----------|----------|
| Приоритет разработки | 1) GlassCore, 2) WndCompat |
| Замороженные зоны | `ExplorerCompat/docs/frozen/explorer-xaml/*` — только чтение без явного запроса |
| Частые задачи | новый/правка `*Hooks.cpp` |
| План перед кодом | всегда, кроме явных мелочей |
| Backup | `_backups/<YYYY-MM-DD_HHMM>/` — только если Git недоступен; при подключённом Git не делать (откат через Git) |
| Сборка | x64 Debug из корня solution → `Build\x64\Debug\` |

## Модули

| Модуль | README | Ключевые гайды |
|--------|--------|----------------|
| GlassCompat | [GlassCompat/README.md](GlassCompat/README.md) | [unload](GlassCompat/docs/GlassCompat-unload.md) |
| GlassCore | [GlassCore/README.md](GlassCore/README.md) | [hooks-and-paint](GlassCore/docs/hooks-and-paint.md) |
| WndCompat | [WndCompat/README.md](WndCompat/README.md) | — |
| ExplorerCompat | [ExplorerCompat/README.md](ExplorerCompat/README.md) | [ExplorerXamlIslands](ExplorerCompat/docs/ExplorerXamlIslands.md) |
| TaskbarCompat | [TaskbarCompat/README.md](TaskbarCompat/README.md) | [TaskbarBorders](TaskbarCompat/docs/TaskbarBorders.md) |
| UICompat | [UICompat/README.md](UICompat/README.md) | [UICompat-CoreWindow](UICompat/docs/UICompat-CoreWindow.md) |
| GlassSettings | [GlassSettings/README.md](GlassSettings/README.md) | [WinUI](GlassSettings/docs/GlassSettings-WinUI.md), [page-pipeline](GlassSettings/docs/GlassSettings-page-pipeline.md) |
| GlassSetup | [GlassSetup/README.md](GlassSetup/README.md) | [публикация](GlassSetup/docs/release-publish.md), [docs](GlassSetup/docs/) |
| GlassShared | [GlassShared/README.md](GlassShared/README.md) | [gdi-alpha](GlassShared/docs/gdi-alpha.md) |
| LogViewer | [LogViewer/README.md](LogViewer/README.md) | — |
| GlassShellExt | [GlassShellExt/README.md](GlassShellExt/README.md) | — |

## Сборка

Используй скилл **build** (`.cursor/skills/build/SKILL.md`). Сборка только из корня solution. **Не** запускать/останавливать платформу; при LNK1168 — вопрос пользователю и ждать ответа ([contributing/build.md](contributing/build.md)).

Публикация нового полного комплекта локальным Windows-агентом — только запуском
штатного `GlassSetup/scripts/Publish-GlassBundle.ps1`, по отслеживаемому скиллу
[glass-release](contributing/skills/glass-release/SKILL.md). Не повторять его шаги
ручными командами GitHub. Перед **каждой** публикацией сначала проверить весь
Unreleased на соответствие выпускаемому коду: некоторые изменения могли быть
отменены, деградировать или изменить смысл. Структурной проверки скрипта недостаточно.
Перед каждым выпуском также обязательна цепочка: **код → техническая документация
Решения (сначала актуализировать) → сверка Wiki и страницы «Документация» сайта
https://glass-platform.ru/docs.html**. Расхождения Wiki/сайта показать пользователю
с точными предлагаемыми правками и дождаться согласования до редактирования.
**Сайт правят только локальные агенты**; облачные только проверяют и предлагают
правки, не меняют исходники/деплой сайта. Непроверенное и невыполненное явно сообщать,
не продолжать выпуск молча при незавершённой сверке. Полный порядок — в скилле выше.
Подробности и восстановление — [release-publish.md](GlassSetup/docs/release-publish.md).
Новую сборку ради публикации не начинать. Изменение assets старого выпуска требует
отдельного явного поручения и не выполняется скриптом нового комплекта.

## Журнал изменений и описание релизов

Подробный журнал опубликованных сборок ведётся только в GitHub Wiki, страница
[Changelog](https://github.com/musicstashall/GlassPlatform/wiki/Changelog).
Для **всех ИИ-агентов** обязателен отслеживаемый скилл
[glass-changelog](contributing/skills/glass-changelog/SKILL.md): как определить
границу последнего опубликованного билда, отобрать и сгруппировать итоговые
изменения, не повторить уже выпущенное и не засорить журнал внутренними действиями.

- Only [glass-merge](contributing/skills/glass-merge/SKILL.md) determines entry,
  omission, and approval gates before merging. Content selection and exact-text
  approval follow glass-changelog. Never change Wiki without text approval.
- `Changelog.md` в Wiki — оглавление. Записи — только на отдельной странице
  `Changelog-Unreleased.md` после маркера `<!-- Unreleased -->`. Выпущенные версии — отдельные
  `Changelog-<версия>.md`; не создавать их заранее и без запроса не менять.
  Корневой CHANGELOG не создавать; маркеры навигации `<!-- releases -->` сохранять.
- Перед публикацией сверить **каждый** пункт с целевым кодом, исключить устаревшие
  обещания и уже выпущенное; исправления снова согласовать. Краткое UTF-8-резюме
  Releases из 2–5 пунктов также согласовать, предупреждения оставить в самом резюме.
- Только после успешного выпуска скрипт создаёт страницу версии, очищает страницу
  Unreleased и обновляет оглавление/боковое меню одним коммитом. `-CheckOnly` Wiki
  не меняет. Конфликт Wiki не обходить перезаписью.

## Кодировка

После создания файла — проверить UTF-8 (не UTF-16). Исправлять сразу, пока файл пустой/короткий: [contributing/file-encoding.md](contributing/file-encoding.md).

## Порядок в репозитории

Разовые скрипты — только `.claude/tmp/`, удалять после задачи. Не создавать `_tmp*.py` в корне. См. [contributing/repo-hygiene.md](contributing/repo-hygiene.md).

## Не трогать без явного запроса

- `ExplorerCompat/docs/frozen/**`

## Запрещённые решения (не предлагать повторно)

- **Пункт контекстного меню рабочего стола — только регистрацией DLL.** Классическое Win32-меню (`IContextMenu`) создаётся/снимается исключительно `DllRegisterServer`/`DllUnregisterServer` `GlassShellExt.dll` через `regsvr32 /s` / `regsvr32 /u /s` (Win10 всегда; Win11 — только fallback, когда sparse-пакет зарегистрировать нельзя). Компактное меню Win11 — только sparse-пакет (`AppxManifest.xml`). Записывать вручную ключи `…\DesktopBackground\shellex\ContextMenuHandlers\…`, `CLSID\…\InprocServer32`, `ExplorerCommandHandler` и подобные из GlassSettings.Native, Setup, GlassUnins или скриптов **запрещено** — такие предложения отклоняются. Подробности: [GlassShellExt/README.md](GlassShellExt/README.md), проверка — `GlassSetup/tests/verify_resources.py`.
- **Сертификат разработчика — только по явному выбору пользователя.** Единственный код, добавляющий его в `LocalMachine\TrustedPeople`, — `ShellSparsePackage::TrustSparseSigner`; вызывается со страницы «Сертификат разработчика» установщика или по ссылке в GlassSettings → Система. Сборка ничего не создаёт/не экспортирует (`New-SelfSignedCertificate`, `Import-Certificate` и т. п. запрещены), GlassUnins сертификат не удаляет. Пользователю не предлагать ручные шаги (regedit, certlm, PowerShell) там, где есть кнопка.
- **Единственная папка платформы в профиле — `%LOCALAPPDATA%\GlassPlatform`** (логи — `Logs\`, дампы — `Crashes\`). `AppData\Local\GlassProject` и другие каталоги не создавать.
- **SecureUxTheme — отдельный per-machine MSI** (System32/SysWOW64, IFEO/COM через custom action пакета). GlassSettings и GlassUnins перед удалением только переключают штатный стиль текущего пользователя (`GlassSettings_SecureUxThemeSetupV1W`); снятие hook и файлов — удалением MSI. Тумблер в GlassSettings ставит/снимает MSI из `%ProgramData%\Packages\GlassPlatform\Current`.
- **Политика автозапуска OpenGlass в установщике — `autostartAllowed && valid`** (решение пользователя 2026-11-27, отменяет правило 2026-11-03 `!filesPresent || wasRunning`): выбранный OpenGlass запускается и после установки, и после обновления/переустановки, даже если он не был запущен при открытии мастера. Страховка от циклических падений DWM (26H2/26300.9818) — сторож `OpenGlassDwmGuard`, а не запрет запуска. Предыдущее правило отменено явно; возвращающие его предложения отклоняются без нового явного запроса.

## Сторож падений DWM (OpenGlassDwmGuard) — сводка для агентов

Принято 2026-11-27 (согласованный план). Реализация: `GlassShared/{include/OpenGlassDwmGuard{,Policy}.h, src/OpenGlassDwmGuard.cpp}`; мосты: `GlassSetup` (arm в `LaunchSelectedProducts` до старта OG + в `EnsureOpenGlassBeforePlatform`; подавление по маркеру; ожидание ≤33 с; finish warning) и `GlassSettings` (`Native/OpenGlassDwmGuardNative.cpp`, `Services/OpenGlassDwmGuardService.cs`, уведомления Home/System с действием «Включить автозапуск и запустить»; согласующий пункт «Авто» в меню сплит-кнопки `PlatformSchedulerRow`).

Семантика (не менять молча — только новым решением пользователя):
- сторож вооружается ДО старта OG; базовая идентичность dwm.exe (PID + FILETIME создания) снимается синхронно;
- второй краш dwm.exe в скользящем окне 30 с → карантин: OG останавливается, автозапуск снимается — служба и legacy-задача переводятся в «Вручную» (служба → DEMAND_START; legacy-задача → триггеры выключены, задача остаётся включённой; явная «Отключена» не перетирается; при сбое COM у legacy-задачи — прежний `schtasks /Change /DISABLE`);
- мгновенный краш (≤5 с) → режим Danger («самый опасный» сценарий 26H2): следующий краш → тот же карантин; одиночный — Suspect;
- абсолютный предохранитель: 3-й краш за цикл наблюдения → карантин независимо от окна;
- сторож живёт до 120 с; без единого краша выходит досрочно за 30 с; `SM_SHUTTINGDOWN` → тихий выход;
- маркер `HKCU\Software\StanislavKa\GlassPlatform\OpenGlassGuard` переживает выход из системы; карантин снимается строго более новой версией OG (IsVersionStrictlyGreater по OgVersion в маркере) либо вручную в GlassSettings;
- кросс-процессная единственность — именованный мьютекс `Local\GlassPlatform.OpenGlassDwmGuard.Watch` (watcher = процесс, запустивший OG; фонового процесса нет); смена состояния — событие `Local\GlassPlatform.OpenGlassDwmGuard.StateChanged` (GS поллит маркер по таймеру 500 мс);
- сторож ручной запуск OG не блокирует; в режиме «Отключена» запуск невозможен, пока пользователь не переведёт службу/задачу в «Авто»/«Вручную»; Setup не стартует OG автоматически при активном карантине;
- сторож НЕ удаляет службу/задачи/файлы, не трогает DWM-политику, не шлёт телеметрию; OG можно обновить — новая версия снимет карантин автоматически.

Известные границы: второй краш DWM может завершить сеанс до реакции сторожа; ложные срабатывания подавляются только проверкой SM_SHUTTINGDOWN; Setup следит ≤33 с (дальше — GS/маркер); Windows-сборка и VM-приёмка отдельно (g++-мок `openglass_dwm_guard_policy_mock.py` + source-gate `*_mock.py` — не доказательство на Windows).

## Режимы запуска служб и задач (Авто / Вручную / Отключена)

Решение пользователя 2026-12-03: служба `OpenGlassHost`, legacy-задачи OpenGlass и задачи платформы управляются одной моделью. Режим — отдельная ось от «работает»; запуск нигде не включает отключённую службу/задачу как побочный эффект.

| Режим | Служба | Задача | Не запущена | Запущена |
|--------|--------|--------|-------------|----------|
| Авто | `SERVICE_AUTO_START` | задача и триггеры включены | «Готова», старт | «Работает», стоп |
| Вручную | `SERVICE_DEMAND_START` | задача включена, все триггеры выключены | «Вручную», старт | «Работает», стоп |
| Отключена | `SERVICE_DISABLED` | `ITaskSettings::Enabled = false` | «Отключена», запуск заблокирован | «Работает», стоп |

- Меню сплит-кнопки на «Системах» — ровно два пункта (режимы, в которые можно перейти); «Удалить» убрано, удаление — только тумблер установки.
- «Отключить» сначала останавливает службу/задачу, затем выключает её. Остановка работающей доступна при любом режиме.
- При пересоздании задачи режим сохраняется (`TrySyncAutorunTaskActionPath`). Явно включить отключённую задачу может только установщик (`StartPlatform(arch, enableIfDisabled)`) или меню «Авто»/«Вручную».
- Нативно: `GlassShared::QueryTaskStartMode` / `SetTaskStartMode`, `GlassPlatformTask::AutorunMode`, `OpenGlassHostState::StartMode`; C#: `PlatformStartMode`. Подробности — `GlassSettings/docs/GlassSettings-development.md`, `GlassSettings/docs/GlassSettings-host-glass.md`.

## Скиллы проекта

Общие отслеживаемые скиллы (читать всем агентам независимо от IDE):
- [glass-merge](contributing/skills/glass-merge/SKILL.md) — mandatory PR and merge procedure;
- [glass-changelog](contributing/skills/glass-changelog/SKILL.md) — Unreleased,
  согласование при слиянии и аудит перед каждым выпуском;
- [glass-release](contributing/skills/glass-release/SKILL.md) — публикация локальным
  Windows-агентом штатным скриптом.

Эти версии правил хранятся в Git; локальные инструкции не могут разрешать обход
их согласований и проверок. Остальные локальные скиллы:
`glass-workflow`, `glass-bwm-port`, `crashdump`, `build`, `glass-release-local` — см. `.kilo/skills/`.

При любом падении/дампе (`.dmp`, WER, `CrashDumps`, FailFast, CFG) — сначала скилл `crashdump`.
