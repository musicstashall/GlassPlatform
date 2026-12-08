# Обслуживание и жизненный цикл controller

Ниже описана реализация в исходниках. Portable mock-тесты не заменяют сборку и проверку на Windows по [матрице приёмки](controller-windows-acceptance.md).

## Runtime controller

- До продуктовых действий Checking выбирает максимальную доверенную совместимую
  версию self/Active/download. При равенстве остаётся установленный Active.
  Повреждённый существующий Active и недоверенный скачанный EXE — отказ, а не downgrade.
- Защищённый `Installer/<SetupSHA256>` содержит только Setup и извлечённый из его
  ресурса Unins. Оба проходят hash/publisher/Authenticode и проверку архитектуры.
  `Active`, `Previous`, `Pending` — строгие 128 ASCII hex (два SHA256), атомарная
  публикация через flush + rename. MSI Current/Retained и receipts независимы.
- Новый процесс запускается только из store, через CreateProcess с whitelist трёх
  inherited handles. Проверяются реальный родитель, его publisher, canonical self,
  handles и record. READY означает созданное окно; родитель ждёт до 30 секунд,
  публикует Active и разрешает COMMIT. До COMMIT message loop не запускается.
  После COMMIT READY сбрасывается и используется для второго, startup-success ACK.
  Родитель ждёт ещё до 30 секунд, сохраняет Confirmed и только после этого
  повторным COMMIT разрешает child дальнейшую продуктовую работу.
- В child передаются только служебный протокол, разрешённый modify/product intent,
  no-self-update и source-layout hint. Согласие EULA и продуктовые действия не
  пересылаются. Hint не отменяет независимую проверку каждого MSI.
- Cache resolver, ARP refresh и Settings используют независимый Active; legacy
  Current допускается только при отсутствии Active. Старые entrypoint EXE
  удаляются после успешного ARP refresh; MSI/CAB/receipts не удаляются этой очисткой.
- Успешный canonical startup удаляет старые плоские code directories; занятые
  файлы получают CleanupPending и повторную попытку при следующем запуске.
  При startup failure восстанавливается проверенный Confirmed (или Previous при
  миграции). Finalizer ожидает освобождения controller lock до 5 секунд, после
  чего при занятости оставляет очистку следующему запуску.
- Offline работает с доверенным локальным controller; доверие к сертификату должно
  быть уже установлено. Authenticode использует cache-only chain retrieval без
  сетевой revocation проверки. Автоматического добавления сертификатов нет.
- Успешное удаление последнего продукта через cache-parent пытается освободить
  controller; отдельный `GlassUnins.exe --remove-controller` повторяет эту очистку
  без удаления продуктов/профилей. При registrations, ошибке discovery, активном
  Setup/Unins или reboot pin — отказ от очистки. Занятый старый launcher остаётся
  инертным CleanupPending без Active, без kill и reboot-delete scheduling.

Проверено actual-source mock-тестами с поддельными Win32 API, включая staging,
atomic pointers, handoff, child barrier, trust gate, rollback и locked-code GC.
Это **не** Windows/MSVC/WiX/.NET сборка и **не** проверка реальных ACL/AuthentiCode,
UAC, process races, reboot/crash recovery или MSI acceptance. Полную политику
нельзя считать принятой до выполнения [Windows-матрицы](controller-windows-acceptance.md).


## Источники, восстановление и очистка

- Handoff v3 помечен отдельным data-only RCDATA resource. Новый parent проверяет
  поддержку до запуска: v1/v2 Active равной/меньшей версии мигрирует на подходящий
  новый controller, более новая неподдерживаемая версия не понижается.
  Новый child от проверенного v1 parent сохраняет старый initial COMMIT barrier
  и сам подтверждает startup; второй ACK обязателен для нового parent; legacy-parent compatibility сохраняется.
- `Confirmed` — durable startup-success record, `Pending` — intent, `Rejected` —
  digest отказавшего кандидата. Записи используют тот же защищённый atomic-write
  формат. При незавершённом переходе на неподтверждённый Active восстанавливается
  проверенный Confirmed; отказавший self/download не выбирается снова вместо
  рабочего installed controller. Если rollback-target никогда не существовал,
  возможна только повторная проверенная forward-попытка, а не выдуманный rollback.
  Сбой после записи Confirmed, но до удаления Pending сохраняет подтверждённый Active.
  Ошибка чтения/проверки journal не объявляется успешным rollback.
- Все новые процессы Setup/Unins удерживают shared kernel file lease на время
  работы, включая MSI и handoff. Retirement требует exclusive lease во всех
  сессиях плюс cache mutex и отсутствие любых managed/legacy registrations.
  Active отзывается до best-effort code GC, чтобы не оставлять ссылку на неполную
  пару. Старые бинарники без lease не получают новых гарантий сериализации.
- Перед ротацией Current обходятся **все** его MSI, а не только продукты нового
  плана. Exact originals сохраняются как Retained/<distributionSHA256>.msi;
  существующий digest-target повторно проверяется. Сохраняются только реальные
  registrations либо reboot pins; неизвестная регистрация блокирует release.
  Receipt следует за своим MSI, проверяется по distribution и LocalPackage digest.
  Legacy-кандидат без binding никогда автоматически не получает доверие.
- GC повторно перечисляет context/SID/package identities для каждого source;
  нет регистрации — можно удалить MSI и sidecar, неизвестно — удерживать.
  При removal source GC использует тот же cache mutex, что publication.
  SourceList обновляется через MSI API, системный Windows Installer cache не трогается.
- MSI 3010/1641 и SUT restart устанавливают защищённый volatile HKLM reboot pin
  (единый 64-bit view). До reboot release source/controller запрещён. Volatile
  key исчезает при reboot, не зависит от настенных часов и времени жизни процесса.
- Settings до запуска проверяет owner/DACL/reparse/hash для Active-пути; legacy
  fallback также требует защищённых объектов. Native controller дополнительно
  проверяет publisher/Authenticode.

Границы: cleanup может остаться Pending при locks/неизвестном state; продукты
из-за этого не откатываются. Выполняется bounded replay собственного controller
journal, а не универсальная crash-транзакция Windows Installer. Возможности
repair ограничены фактически сохранёнными полными original payloads. Сбой записи
reboot pin в реестре — отказ текущей очистки; надёжность persistence при отказе
всех системных записей требует отдельной Windows fault-injection проверки.


## Каталог в цепочке запуска

Protocol resource v3 добавляет per-launch `Catalog-<GUID>` snapshot в protected
Installer store. Передаются raw catalog bytes (до 1 MiB), не готовое разрешение
установки. Child читает snapshot только после проверки реального parent и
canonical self; принимает только protected non-reparse Catalog path, повторно
разбирает schema тем же parser. Пакеты по-прежнему независимо проверяются по
signature/hash/identity. Если полученный snapshot пуст или повреждён, конечный controller может выполнить один ограниченный запрос восстановления; явный Retry запускает повторную проверку.
Файл удаляется parent после startup ACK; crash leftovers удаляются finalizer.
Snapshot не используется как глобальный бессрочный cache между независимыми запусками.

FetchCatalog сериализован и использует неизменяемый результат внутри процесса;
inspection не запрашивает version.json повторно. Bootstrapper переходит в final
controller до дорогого product-source inspection, не переносит inventory report.
После handoff child показывает анализ продуктов, а не повторный Setup update.
Native loading сохраняется до WebView ready, native Checking — только fallback.


## Источники и проверка обновления продуктов

Отсутствие `<source>.sha256` (Win32 file/path-not-found) само по себе означает
unbound candidate, а не ошибку публикации. Проверять отсутствие до диагностического
TrustedPath: иначе opportunistic probe отравляет publication context даже при
успешных rotate/register/GC. Иные ошибки, unsafe ACL/reparse или неверная binding
не превращаются в доверие к legacy source.

Пользовательский прогон четырёх MSI Settings/Platform x64/x86 завершился code0,
но автоматическая выгрузка не принята: потребовалась помощь Settings. В Watch
добавлены периодические cooperative queue wakes для реально найденных holders и
PID/module logging. Это не скрытие держателей и не доказательство устранения всех
зависаний на Windows, но и не единственный механизм: по явному согласию пользователя
установщик выполняет двухэтапное освобождение (выгрузка, затем штатная остановка с
завершением зависших процессов; explorer не завершается), см. README Setup.
