# Рабочий процесс

## Before editing documentation

Read [the documentation standard](documentation.md) before creating or rewriting
any documentation or skill. Conversation remains Russian; documentation prose is
English. Existing non-English text does not authorize new non-English prose.
Review changed lines before commit, run the documented language helper, and report
exceptions. Do not translate unrelated legacy files or modify local symlink setups.

## Рабочий процесс

**Стиль взаимодействия: сначала согласование — потом выполнение.**

1. Получив задачу, ассистент сначала излагает **состав изменений** — какие файлы будут затронуты и что именно изменится.
2. Приступает к выполнению **только после явного подтверждения** («ок», «давай», «выполняй»).
3. После каждой согласованной правки — доступные локальные проверки, затем **обязательные коммит и push в текущую ветку до передачи результата на тест пользователю**. Отдельного разрешения на коммит/push и подтверждения визуального результата не ждать. В итоговом сообщении указать хэш коммита, результат push, выполненные проверки и то, что ещё должен проверить пользователь. Недоступность Windows/визуальной проверки обозначить явно; она не причина оставлять готовую согласованную правку неопубликованной.

Исключение: мелкие очевидные правки (опечатки, однострочные фиксы) можно вносить без предварительного согласования, если это явно следует из контекста.

### PRs and merging

For every PR, merge-preparation, or merge request, first reread
[glass-merge](skills/glass-merge/SKILL.md), the only shared procedure for all agents.
An explicit merge request needs no repeated confirmation of the intent to merge
and overrides generic plan approval above, but does not waive Unreleased gates,
cleanup, or checks. A PR-only request does not authorize merging. Entry/omission
approval, the non-code exception, full-diff review, and the mandatory pre-merge
report are defined only by that skill, not by local copies.

### Организация работы с файлами

**Все изменения вносятся напрямую в рабочий репозиторий** `D:\VS_PROJECT\DWM\GlassProject\` — никаких воркдеревьев.

**Перед началом реализации** ассистент сохраняет оригиналы изменяемых файлов в резервную папку — **только если проект не под Git** (нет рабочего репозитория/коммитов):
```
D:\VS_PROJECT\DWM\GlassProject\_backups\<YYYY-MM-DD_HHMM>\
```
Если Git подключён (как в этом проекте), бэкапы в `_backups/` **не создавать** — откат через `git diff`/`git checkout`/`git stash`.
Структура папки повторяет структуру репозитория, например:
```
_backups\2026-03-14_1530\
  GlassCore\src\Subsystems\Animation.cpp
  WndCompat\Popup\ComboLBox\ComboBoxSubclass.cpp
```

**Сборка** — всегда из основного репозитория:
```bat
"C:\Program Files\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\MSBuild.exe"
  GlassProject.sln /p:Configuration=Debug /p:Platform=x64
```

Выходной каталог для сборки используй указанный в .vcxproj файле проекта. Не используй для сборки выходной каталог в папке проекта.
Такой порядок позволяет пользователю сразу запустить отладчик в VS и проверить результат, а при необходимости откатиться — скопировав оригиналы из `_backups\` обратно.

**Запуск платформы и тесты** — только пользователь; ассистент не вызывает start/stop и не освобождает DLL за пользователя. См. [build.md](build.md).

### Кодировка новых файлов

После **каждого создания** или полной перезаписи текстового файла — сразу проверить, что на диске **UTF-8 без BOM**, а не UTF-16. При `FF FE` или сообщении «binary» — исправить немедленно; безопаснее, пока файл пустой или короткий. Подробно: [file-encoding.md](file-encoding.md).

### Временные скрипты и порядок в репозитории

Не создавать в корне solution и в каталогах исходников (`GlassCore/`, `WndCompat/`, `.cursor/skills/` и т.п.) разовые `.py`, `.ps1`, `.bat` для обхода кодировки или автоматизации. Одноразовые скрипты ассистента — только в **`.claude/tmp/`**; после использования **удалить**. Постоянные утилиты проекта — в **`tools/`** или **`scripts/`**. Подробно: [repo-hygiene.md](repo-hygiene.md).
