# Setup: действия и границы операций

`GlassProductPlan.h` формирует действия и ограничения из обнаруженных состояний; `GlassProcedurePlan.h` определяет затронутые продукты, остановку и сканирование. Перед исполнением MSI, источник, контекст, пути и текущее состояние проверяются повторно. Карта ниже описывает область действия, а не гарантию атомарности разных установщиков.

| Действие | Область |
|---|---|
| Keep | Не разрешает MSI-операцию над оставленным продуктом. |
| Platform x64/x86 Apply или Remove | Затрагивает выбранную архитектуру и её необходимые stop/scan/shell операции. |
| Settings x64/x86 Apply или Remove | Затрагивает выбранный MSI/каталог Settings; может потребоваться остановка и native scan соответствующей платформы. |
| OpenGlass Apply или Remove | Официальный upstream installer/uninstaller и отдельные проверки/остановка OpenGlass; это не first-party MSI. |
| OpenGlass Resources Apply или Remove | Отдельный graphics-only MSI x64; применимые зависимости проверяются по фактическому и планируемому состоянию OpenGlass. |
| SecureUxTheme Apply или Remove | Отдельный vendor-маршрут с проверками состояния и подготовкой штатного стиля при удалении. |

Для сочетаний учитываются выбранные строки и обязательные проверки зависимостей, но предупреждение само по себе не означает разрешение на дополнительное действие. Порядок vendor и MSI операций, откат, границы подтверждённых изменений и частичный результат зависят от стадии исполнения. Нельзя обещать единый атомарный rollback внешних EXE и MSI.

Политика источников и controller описана в [installer-servicing-policy.md](installer-servicing-policy.md), профильные и cache-ограничения — в [cache-profile-maintenance-contract.md](cache-profile-maintenance-contract.md), OpenGlass — в [openglass-official-install.md](openglass-official-install.md). `procedure_plan_mock.py` и `setup_execution_plan_mock.py` не заменяют [Windows acceptance](controller-windows-acceptance.md).
