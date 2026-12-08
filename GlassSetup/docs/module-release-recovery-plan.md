# Выпуск модулей в GlassSetup: анализ регрессии и план восстановления

Статус: **анализ завершён, план предложен, код не менялся.**
Ветка: `arena/156464de-glassplatform` (база `7ec9568`).
Дата анализа: 2026-12-08.

Документ отвечает на три вопроса: что установщик делает сейчас, подтверждается ли
гипотеза о регрессии, и как вернуть двухэтапную разблокировку, не нарушив действующие
политики платформы.

---

## 1. Резюме (вердикт)

**Гипотеза подтверждается.** В GlassSetup вырезан не «лишний код», а весь механизм
разрешения занятых модулей: осталась пассивная проверка, которая умеет только
сообщить о держателях и попросить пользователя закрыть их вручную.

Регрессия имеет три слоя, и все три видны в коде:

| Слой | Состояние |
|---|---|
| Примитивы выгрузки/завершения | **целые**, но мертвы: нет ни одного продуктивного вызова |
| Состояния и страницы движка/UI | **осиротели**: `HoldKind::Processes`, `HoldAction::Unlock`, `Page::ProcessesStuck`, строки `IDS_KILL_*`/`IDS_UNLOCK`, режим `unlock-processes` в HTML недостижимы |
| Поведение | **сведено к наблюдению**: «Повторить» только пересканирует; эскалации нет |

Важное уточнение формулировки: вырезана не только «принудительная выгрузка».
Полностью исчез **второй этап** (закрытие/завершение процессов-держателей), а первый
этап превращён в пассивное ожидание. При этом *мягкий* запрос выгрузки остался —
`GlassInstallWatch::WakeHolderQueues` каждые 5 с шлёт `SignalUnloadRequest` и
будит очереди (`GlassInstallWatch.cpp`, `WakeHolderQueues`). То есть уцелел «этап 0»
(кооперативная просьба), а «этап 1» (force) и «этап 2» (kill) отсутствуют.

Удаление было **осознанным**, а не случайной потерей кода: портативный тест прямо
фиксирует новое поведение — `GlassSetup/tests/engine_unlock_mock.py:133`:

```cpp
assert(!e.failed_ && !h.forceEntered && !h.processEntered);   // ровно для всех действий
```

Это значит, что восстановление — не «возврат забытого», а **новое явное решение
пользователя**, которое должно быть зафиксировано в политике (см. §7).

---

## 2. Как выпуск модулей работает сейчас (факты)

### 2.1 Точка входа и порядок фаз

```
RunGlassWorker (InstallEngine.cpp)
  ├─ WaitForSelectedSettings          — закрытие выбранного GlassSettings (8 с + страница)
  ├─ StopRunningHosts                 — GlassStop::Request(Installer, 15000, allowTaskStop)
  ├─ InstallGlassSettingsEarly        — MSI Settings ставятся ДО мониторинга
  └─ ReleaseLockedModules             — выпуск модулей (1430–1478)
       └─ WaitUntilClearOrTimeout(30000, …)   — 30 с наблюдения
            ├─ CollectInProcessHolders         — локальный скан + InjectMap + GlassSettings.exe
            └─ resident x64 /watchGlassModulesSetup — доверенный Native из установленного Settings
```

`InstallGlassSettingsEarly` действительно идёт раньше мониторинга
(`InstallEngine.cpp:856–866`), а мониторинг использует **установленный** Native, а не DLL
из ресурсов — это ровно та зависимость, о которой Вы говорите: «GlassSettings с
Native ставились в первую очередь, потому и было реализовано».

### 2.2 Что делает `ReleaseLockedModules` (1430–1478)

```
for (;;) {
    scan 30 c
    если чисто        → return true
    опубликовать hold (Modules | MissingHelper) + отчёт о держателях
    ждать holdGate
    switch (action):
        Cancel       → false
        ContinueRisk → finish-warning «перезагрузите компьютер», return true
        Retry        → continue   // «Retry only observes again»
}
```

Комментарий в коде (1469–1471) прямо декларирует новую политику:

> `// Retry only observes again. Never inject/unload/terminate a holder as`
> `// a hidden side effect of retrying an unavailable or nonempty scan.`

### 2.3 Что осиротело (мёртвые состояния и UI)

| Элемент | Место | Кто использует |
|---|---|---|
| `GlassInstallUnlock::CollectHolders` | `GlassInstallUnlock.cpp:171` | только тесты |
| `GlassInstallUnlock::ForceUnloadHolder` | `GlassInstallUnlock.cpp:240` | только `unlock_root_mock.py` |
| `GlassInstallUnlock::UnlockProcess` | `GlassInstallUnlock.cpp:297` | **никто** |
| `CloseMatchingProcessWindows`, `TargetIsWow64` | там же | **никто** |
| `HoldKind::Processes`, `HoldAction::Unlock` | `InstallEngine.h:154–155` | объявлены; `Processes` нигде не присваивается, `Unlock` обрабатывается как «пустой» проход |
| `WizardUnlock::Phase::Processes` | `WizardUnlockState.h` | анимация включается (`SignalHold`, 1247–1253), но за ней нет работы |
| `Page::ProcessesStuck` + `IDS_KILL_TITLE/BODY` + `IDS_UNLOCK` + `NextTextId` 3166 + paint 5140–5141 | `main.cpp` | недостижимы: перейти на страницу можно только при `HoldKind::Processes` |
| `unlock-processes`/`forceKicker` в `slideshow.html` (1002, 1007, 1983–1991) | HTML | режим не выставляется |
| `labels_.unload`, `labels_.forceUnload`, `labels_.unlockProcesses` | `main.cpp:3669–3671` → `PhaseLabels` | заполняются, **не читаются** нигде |

Это «ископаемый набор»: перечисленные сущности имеют смысл только вместе и только
для двухэтапного сценария. Их наличие — сильнейший аргумент, что функциональность
существовала и была удалена точечно, а не «не была реализована».

### 2.4 Что умеют уцелевшие примитивы

`ForceUnloadHolder` (этап 1) реализован корректно и безопасно, с полной маршрутизацией:

| Цель | Действие |
|---|---|
| сам Setup / защищённые (`dwm`, `lsass`, `csrss`, …) | отказ |
| `GlassSettings.exe` | только `WM_CLOSE` окнам, без выгрузки |
| `explorer.exe` | мягкий `SignalUnloadRequest`, без выгрузки |
| WOW64-цель из x64-хелпера | `SpawnX86ForceUnloadAgent(pid, x86Dir)` |
| x86-цель (Setup под WOW64) | `LocalNative`/`Shared::ForceUnloadGlassModules::ForceUnload` |
| нативная x64-цель | `rundll32 … GlassSettings_UnlockerW /forceUnload <pid>` |
| PID переиспользован | `OpenMatchingProcess` — сверка имени образа до действия |

`UnlockProcess` (этап 2): `WM_CLOSE` всем окнам процесса → ожидание 8 с → `TerminateProcess`;
для `explorer.exe` — только `SignalUnloadRequest` + закрытие окон
`CabinetWClass`/`ExploreWClass`, сам shell не убивается. Оба примитива покрыты
портативными тестами (`unlock_root_mock.py`, `engine_unlock_mock.py`).

Отдельно: `Shared::ForceUnloadGlassModules::ForceUnload` **уже содержит** политические
гейты — `BlockedHost` (PID хоста платформы), `ShutdownInProgress` (фазы 1..6),
`NeedsX86Agent`. Восстановление не требует правок в Native/GlassShared.

---

## 3. Подтверждение: было → стало

| Шаг | До регрессии | Сейчас |
|---|---|---|
| Занятые модули обнаружены | страница «Занятые модули» | страница «Занятые модули» (осталась) |
| Кнопка «Повторить» | этап 1: soft + force-выгрузка | **только повторный скан** |
| Модули всё ещё заняты | этап 2: «Разблокировать» → `WM_CLOSE` → `TerminateProcess` | **эскалации нет**, снова та же страница |
| Держатель не реагирует | установка продолжается после явного kill | установка **блокируется**: «Продолжить на свой риск» не освобождает файлы |
| Explorer-держатель | мягкий запрос + закрытие окон ФП | то же (единственное, что уцелело) |
| Нет Native-хелпера | этап 2 всё равно доступен (kill не требует Native) | только «Продолжить на свой риск» |

### Почему это именно регрессия, а не «упрощение»

1. **Установка становится непроходимой.** `ContinueRisk` не снимает занятость — он лишь
   помечает состояние как неизвестное и добавляет предупреждение
   (`InstallEngine.cpp:1461–1466`). Дальше идёт `RunMsiSequence`, и Windows Installer
   сам откажется заменять занятые DLL (`ERROR_INSTALL_FAILURE`/перезагрузка). Раньше
   пользователь мог довести установку до конца; теперь он получает откат с невнятной
   причиной «занято».
2. **Потерян единственный путь для некооперативных процессов.** Кооперативный
   `SignalUnloadRequest` (`WakeHolderQueues`) работает только для живой платформы и
   только если процесс реально крутит `WaitForMultipleObjects`. Именно застрявшие/
   замороженные процессы (то, ради чего этап вообще нужен) его игнорируют.
3. **Потерян путь для «прижатых» модулей.** `ExplorerCompat`/`TaskbarCompat` — IXDE
   LoadLibrary-pin, их нельзя снять Remote `FreeLibrary` (комментарий в
   `ForceUnloadGlassModules.h`). Раньше их закрывал этап 2; теперь для них нет ничего.
4. **Остались обещания, которые код не выполняет** (см. §6). Пользователь читает на
   странице «приложения будут закрыты принудительно» и «Повторить попытается их
   освободить» — и не получает ни того, ни другого.
5. **Та же дыра в деинсталляторе.** `GlassUnins` компилирует `GlassInstallUnlock.cpp`,
   имеет `Page::UnlockProcesses`, но `EnsureModulesReleased` (`GlassUnins/main.cpp:740`)
   умеет только `Retry`/`ContinueRisk`; `Page::UnlockProcesses` недостижим;
   `UnlockProcess` не вызывается. То есть при удалении занятые модули тоже нечем снять.

### Побочный эффект «упрощений» рядом

- `R12h-4` (`GlassShared/docs/stop-unification.md:316`) — на чистой установке этап
  сканирования пропускается. Это корректно и **не** входит в регрессию.
- Но тот же документ фиксирует как «сделано»
  (`stop-unification.md:238`): «`/forceUnload` из установщика по умолчанию не
  вызывается; вместо него страница остатков и штатное закрытие приложения». Фактически
  «штатного закрытия приложения» в установщике нет — есть только пожелание
  пользователю. Документ описывает намерение, которое не реализовано.

---

## 4. Ограничения, которые нельзя нарушить при восстановлении

Чтобы не повторить инциденты, из-за которых удаление и делалось:

| № | Ограничение | Источник |
|---|---|---|
| L1 | Никакой «слепой» `FreeLibrary` в чужой процесс во время shutdown (фазы 1..6) | гейт `ShutdownInProgress`, дамп ShellExperienceHost 17.11.2026 |
| L2 | PID хоста платформы (`rundll32` + GlassCompat) не выгружается и не убивается | `BlockedHost`, `IsGlassPlatformHostPid` |
| L3 | Explorer не завершается целиком; допустимы мягкий запрос и закрытие окон ФП | `README.md:392`, `UnlockProcess` |
| L4 | Пассивное ожидание само по себе не должно ничего выгружать | `README.md:391` (последняя фраза) |
| L5 | Ничего не происходит «скрыто», без явного действия и согласия пользователя | `engine_unlock_mock.py`, §2.2 |
| L6 | `ExplorerCompat`/`TaskbarCompat` не снимаются Remote `FreeLibrary` — только закрытие процесса | `ForceUnloadGlassModules.h` |
| L7 | Защищённые системные процессы (`dwm`, `csrss`, `lsass`, `winlogon`, …) — вне любых этапов | `IsProtectedProcess` |
| L8 | Скан и выгрузка не должны блокировать UI-поток | `WizardUnlock::Activity` + рабочий поток |
| L9 | При недоступном Native-мониторе нельзя имитировать успех | `MissingHelper`, `IDS_NATIVE_RISK_*` |

Ключевое противоречие, которое нужно снять решением пользователя: **L1/L4 против
восстановления**. Политика R6/R7 («raw FreeLibrary извне запрещён»,
`GlassShared/docs/stop-unification.md:44`) запрещает принудительную выгрузку как
приём. При этом сам GlassSettings продолжает ею пользоваться для остатков
(`InjectRuntimeMonitor.RequestProcessUnload`: force, когда платформа не запущена или
слот Residual), а `NativeHostInterop.ForceUnloadProcess` экспортируется и
предназначен ровно для этого. То есть в платформе действуют две разные политики:
«GS может, установщик — нет». Восстановление требует привести их к одной (см. §8.1).

---

## 5. Что говорит «эталон» (GlassSettings)

Референс, на который ссылаетесь, в коде выглядит так:

| Шаг | GlassSettings | Setup (было) | Setup (сейчас) |
|---|---|---|---|
| мягкая просьба | `RequestProcessUnload` → `RequestProcessUnload` (soft) | `SignalUnloadRequest` / `WakeHolderQueues` | **есть** |
| force-выгрузка | `ForceUnloadProcess` при Residual/платформа off | `ForceUnloadHolder` | **нет вызова** |
| закрытие | `EndProcess(hardKill:false)`: `CloseMainWindow` + 3 с + `Kill` | `UnlockProcess`: `WM_CLOSE` + 8 с + `TerminateProcess` | **нет вызова** |
| жёстко | `EndProcess(hardKill:true)`: `Kill(entireProcessTree)` | не было (по дереву не убивали) | нет |
| explorer | `RestartExplorerIfNeeded` после kill | никогда не убивается | никогда |
| согласие | контекстное меню + диалог с `IsPrimaryEnabled` | страница с явным подтверждением | страница есть, действия нет |

Разница по существу одна: в GlassSettings kill — это осознанная команда пользователя
для конкретного PID; в Setup это должна быть осознанная команда для **списка**
процессов, которые мешают установке, с предупреждением о потере несохранённых данных.

---

## 6. Противоречия в текстах, которые надо править синхронно

Сейчас UI обещает разное в разных местах:

| Место | Текст | Факт |
|---|---|---|
| `Setup.rcinc:43` `IDS_HOLD_BODY` | «"Повторить" попытается их освободить» | не пытается |
| `Setup.rcinc:44` `IDS_KILL_BODY` | «закроет приложения и при необходимости завершит их принудительно» | страница недостижима |
| `slideshow.html:1002` `forceDescription` | «Установщик **не будет** принудительно выгружать модули или завершать эти процессы» | новая политика, но рядом: |
| `slideshow.html:1002` `forceSubstatus` | «Этап 1 из 2» | второго этапа нет |
| `slideshow.html:1007` `unlockDescription` | «Applications **may be terminated**» | недостижимо |
| `README.md:391` | «для принудительной выгрузки предусмотрен `/forceUnload`» | не вызывается |
| `README.md:392` | «согласие требуется до выгрузки… Другие процессы закрываются только после подтверждения» | не закрываются |

После восстановления `forceDescription`/`forceSubstatus` станут правдой без изменений —
это ещё одно подтверждение, что тексты писались под двухэтапный сценарий.

---

## 7. План восстановления

Принцип: восстановить **ровно тот** двухэтапный контракт, не добавляя новых
Native-экспортов и не меняя `GlassShared`/`GlassCompat`. Все нужные команды уже есть:
`GlassSettings_UnlockerW /forceUnload`, `/scanGlassModulesSetup`, `/watchGlassModulesSetup`,
`GlassSettings_ForceUnloadProcess`, `GlassSettings_IsX86ForceUnloadAgentAvailable`,
`SpawnX86ForceUnloadAgent`.

### 7.1. Шаг 0 — зафиксировать политику (без кода)

Создать `GlassSetup/docs/module-release.md` — единый контракт выпуска модулей, и
сослаться на него из `README.md` и `GlassShared/docs/stop-unification.md`.
Предлагаемая формулировка (совпадает с поведением GlassSettings):

1. Наблюдение и мягкие просьбы — автоматически, без согласия.
2. **Этап 1 (force)** — только по явному действию пользователя на странице занятых
   модулей; только для держателей с подтверждённым модулем; только через
   `ForceUnloadHolder` (внутри — гейты L1/L2/L6).
3. **Этап 2 (закрытие/завершение)** — только после того, как этап 1 не помог, и только
   после отдельного подтверждения со списком процессов и предупреждением о потере
   несохранённых данных; explorer — никогда (L3).
4. Отсутствие Native-хелпера не блокирует этап 2 (kill не требует Native), но
   запрещает этап 1 и требует честного текста «выгрузка не проверена».
5. Любой этап прерывается отменой; после этапа всегда повторный скан, а не «успех по
   факту нажатия».

### 7.2. Шаг 1 — движок (`GlassSetup/src/InstallEngine.{h,cpp}`)

Минимальная, но полная правка автомата в `ReleaseLockedModules`:

```cpp
// черновик; имена — по существующему стилю
bool InstallEngine::ReleaseLockedModules() noexcept {
    WizardUnlock::EndOnExit finishUnlock(unlockActivity_);
    bool stage1Done = false;      // force-выгрузка уже предлагалась/выполнялась
    bool stage2Done = false;      // закрытие процессов уже выполнялось
    for (;;) {
        if (IsCancelRequested()) return false;
        bool failed = false;
        std::vector<GlassInstallUnlock::ModuleHolder> holders;
        const bool clear = GlassInstallWatch::WaitUntilClearOrTimeout(
            30000, x64Dir_, x86Dir_, scanNativeX64_ && ...Platform64(...),
            holders, failed, &cancelRequested_, ...Platform32(...));
        if (!failed && clear && holders.empty()) return true;

        const HoldKind kind = failed ? HoldKind::MissingHelper
            : stage2Done ? HoldKind::Modules          // после kill: остаток = «перезагрузка»
            : stage1Done ? HoldKind::Processes        // предлагаем этап 2
                         : HoldKind::Modules;         // предлагаем этап 1
        publishHold(kind, holders);
        WaitForSingleObject(holdGate_, INFINITE);
        const auto action = takeAction();
        if (action == HoldAction::Cancel) { quietClose_ = true; return false; }
        if (action == HoldAction::ContinueRisk) { AddFinishWarning(...); return true; }

        if (action == HoldAction::Retry && !stage1Done && !failed) {
            SetStatus(labels_.unload, -1);
            for (const auto& h : holders) {                 // этап 1
                if (IsCancelRequested()) return false;
                SetStatus(labels_.forceUnload, -1);
                if (GlassInstallUnlock::ForceUnloadHolder(h, x64Dir_, x86Dir_))
                    GlassInstallLog::LineFormat(L"Unlocker: force-unloaded pid %lu", h.pid);
            }
            stage1Done = true;
            continue;
        }
        if (action == HoldAction::Unlock) {                 // этап 2
            stage2Done = true;
            SetStatus(labels_.unlockProcesses, -1);
            for (const auto& h : holders) {
                if (IsCancelRequested()) return false;
                GlassInstallUnlock::UnlockProcess(h.pid, h.exe.c_str());
            }
            continue;
        }
        // Retry после уже выполненного этапа или при failed — только наблюдение.
    }
}
```

Что это даёт без изменения UI:

- `HoldKind::Modules` → кнопка `IDS_HOLD_RETRY` («Повторить») = этап 1;
- `HoldKind::Processes` → `Page::ProcessesStuck`, кнопка `IDS_UNLOCK` = этап 2,
  `SignalHold` уже включает `Phase::Processes` (1247–1253);
- `MissingHelper` — как сейчас: только Retry/ContinueRisk (L9);
- `labels_.unload/forceUnload/unlockProcesses` наконец начинают использоваться;
- `warnings`/`ContinueRisk` не меняются.

Не забыть: `stage2Done` должен сбрасывать `stage1Done`-семантику так, чтобы после
этапа 2 страница не предлагала «Разблокировать» повторно бесконечно — после N
безуспешных кругов (например, держатель в другой сессии, `WM_CLOSE` не доходит)
следует показать `ContinueRisk` с текстом «нужна перезагрузка», а не цикл.

Дополнительно в движке:

- **Единый список держателей.** `CollectHolders` сейчас дублирует то, что делает
  `InstallWatch`. При восстановлении этапа 2 нужен список с `exe` **и** признаком
  «разрядность», чтобы UI мог показать, что и зачем будет закрыто. Использовать
  существующий `GlassInstallUnlock::CollectHolders` (он уже умеет мержить x64-скан и
  локальный) либо оставить `WaitUntilClearOrTimeout` с `lastHolders` — решить на
  реализации, но не держать два параллельных скана.
- **Исключение PID хоста** в этапе 2 (сейчас его нет в `UnlockProcess`): проверять
  `Local\GlassHostPid.x64|x86` до `TerminateProcess` (L2).
- **Идемпотентность:** повторный клик по «Разблокировать» при уже выполненном этапе 2
  не должен убивать процессы, появившиеся после (сверка `OpenMatchingProcess` уже есть
  внутри `UnlockProcess` — сохранить).

### 7.3. Шаг 2 — UI и строки (минимум изменений)

| Файл | Правка |
|---|---|
| `res/strings/Setup.rcinc` | `IDS_HOLD_BODY` — переформулировать под этап 1 («Повторить» = принудительная выгрузка, explorer и установщик не выгружаются); `IDS_KILL_BODY` — под этап 2 (уже подходит) |
| `res/strings/Common.rcinc` | `IDS_KILL_TITLE`/`IDS_UNLOCK` — без изменений (`Processes are holding modules` / `Unlock`) |
| `res/slideshow.html:1002,1007` | `forceSubstatus` «Этап 1 из 2» — оставить (станет правдой); `forceDescription` — вернуть прежнюю формулировку вместо «Setup will not force-unload…»; `unlockDescription` — согласовать с `IDS_KILL_BODY` |
| `src/main.cpp` | ничего не требуется для навигации; проверить `NextTextId` (3166) и paint (5140–5141) — они уже готовы |
| дополнительно | на `ModulesBusy` показать причину, если для части держателей этап 1 заведомо невозможен (`ExplorerCompat`/`TaskbarCompat` — L6) |

### 7.4. Шаг 3 — деинсталлятор (`GlassSetup/GlassUnins/main.cpp`)

Поднять `EnsureModulesReleased` (740) до того же автомата: `Action::Retry` → этап 1,
`Action::Unlock` → этап 2 (`Page::UnlockProcesses` уже есть, строка `IDS_UNLOCK` уже
выбирается в 706/1643). Это возвращает симметрию Setup/Unins и убирает недостижимую
страницу.

### 7.5. Шаг 4 — портативные тесты (обязательны до Windows-приёмки)

| Тест | Что проверяет |
|---|---|
| `engine_unlock_mock.py` (правка) | Retry выполняет **только** этап 1 (`forceEntered`, `processEntered==0`); Unlock выполняет **только** этап 2 (`processEntered`, повторного force нет); Cancel/ContinueRisk не выполняют ничего; `failed` → ни один этап не запускается |
| `unlock_process_mock.py` (новый) | `UnlockProcess`: свой PID; защищённые имена; explorer (только мягкий запрос и окна ФП); нормальный процесс (WM_CLOSE → 8 с → Terminate); PID переиспользован (identity mismatch → ничего) |
| `unlock_root_mock.py` (расширить) | маршрутизация этапа 1 не изменилась; `BlockedHost`/`ShutdownInProgress` не приводят к kill |
| `module_release_contract.py` (новый, source-gate) | `HoldKind::Processes` присваивается в `InstallEngine.cpp`; `HoldAction::Unlock` приводит к вызову `UnlockProcess`; `labels_.forceUnload`/`unlockProcesses` читаются; тексты не противоречат (`forceDescription` без «will not force-unload») |
| `unlock_layout_smoke.cjs` (расширить) | режим `unlock-processes` получает `unlockActive=true` и корректные подписи кнопок в обоих языках |
| `unlock_state_tests.cpp` | уже покрывает «Retry не помог → вторая фаза» — оставить как есть |

`run_mocks.py` подхватит новые `*_mock.py` автоматически; `verify_resources.py` нужно
дополнить проверкой существования новых тестов в проекте.

### 7.6. Шаг 5 — документация

| Файл | Правка |
|---|---|
| `GlassSetup/README.md:391–392` | согласовать с восстановленным поведением (этап 1 = «Повторить», этап 2 = «Разблокировать») |
| `GlassShared/docs/stop-unification.md:238` | строку «`/forceUnload`… не вызывается» заменить на «вызывается только по явному действию и только после согласия» + ссылка на `module-release.md` |
| `GlassSetup/docs/installer-servicing-policy.md:122` | уточнить, что cooperative wake — не единственный механизм |
| Wiki → Changelog / Unreleased | запись о восстановлении до публикации |

### 7.7. Шаг 6 — приёмка на Windows VM (в этом окружении невозможна)

| # | Сценарий | Ожидание |
|---|---|---|
| A1 | Notepad держит `GlassCore.dll`, платформа работает | «Повторить» выгружает модуль, **процесс не закрыт**, установка продолжается |
| A2 | Приложение игнорирует soft/false-force | этап 2: `WM_CLOSE`, при несохранённых данных — kill после 8 с; установка продолжается |
| A3 | `explorer.exe` в списке (INCONTEXT-ссылка) | никогда не убит; этап 2 только мягкий запрос + окна ФП; при остатке — «перезагрузка» |
| A4 | Держатель — `rundll32` хост платформы | `BlockedHost`, kill запрещён |
| A5 | Держатель в другой сессии/аккаунте | понятная причина, без бесконечного цикла |
| A6 | Установлен только x86 Settings, держатель x64 | этап 1 через Sysnative `/forceUnload`; если хелпер недоступен — этап 2 доступен, этап 1 — нет |
| A7 | Отмена посреди этапа 1/2 | остановка без «успеха», возврат по штатному откату |
| A8 | Удаление через `GlassUnins` при занятых модулях | тот же двухэтапный путь |
| A9 | Чистая установка | этап не запускается (`R12h-4` не сломан) |

---

## 8. Открытые решения (ответ получен — см. §11)

Решения пользователя: (1) force-выгрузка разрешена по явному действию на странице
занятых модулей; (2) согласие — сама страница, отдельного диалога и чекбокса нет;
(3) Setup и GlassUnins одинаково; (4) `GlassSettings.exe` не выгружается
принудительно (этап 1 только закрывает окна), а на этапе 2 идёт обычным путём:
WM_CLOSE, ожидание, завершение только при зависании.

Ниже — исходные вопросы в редакции плана (историческая часть, не задачи):

1. ~~**Политика force-выгрузки для установщика.**~~ Варианты:
   (а) как в GlassSettings — force разрешён для держателей по явному действию
   (рекомендуется, восстанавливает паритет);
   (б) только мягкая просьба + этап 2 без Remote `FreeLibrary` (безопаснее, но не
   помогает замороженным процессам);
   (в) force только когда платформа не запущена (residual), иначе этап 2.
2. ~~**Согласие.**~~ Отдельный диалог со списком процессов (как в GS) или достаточно
   страницы установщика, где кнопка и есть согласие? Рекомендуется страница + чекбокс
   «понимаю, несохранённые данные будут потеряны» для несохранённых приложений.
3. ~~**Область действия.**~~ Только Setup или Setup + GlassUnins (симметрия)?
   Рекомендуется оба, иначе при удалении дыра сохраняется.
4. ~~**Что делать с `GlassSettings.exe` в списке держателей на этапе 2.**~~ Закрывать окна
   (как сейчас в этапе 1) или разрешать завершение после подтверждения?

---

## 9. Порядок работ

| Шаг | Объём | Риск | Проверка |
|---|---|---|---|
| 0. Контракт `module-release.md` | доки | — | ревью текста |
| 1. Движок: этап 1 + этап 2 | ~120 строк в `InstallEngine.cpp` | средний | `engine_unlock_mock`, `unlock_process_mock` |
| 2. Строки + HTML | тексты | низкий | `unlock_layout_smoke`, DOM-тесты |
| 3. GlassUnins | ~40 строк | средний | те же моки + mock удаления |
| 4. Source-gates и docs | тесты/доки | низкий | `run_mocks.py`, `verify_resources.py` |
| 5. Windows VM приёмка A1–A9 | ручная | — | контрольная точка VM |

Пока шаг 5 не выполнен, восстановление считается **непроверенным на Windows**:
портативные моки не доказывают ни реальную выгрузку, ни поведение `WM_CLOSE`/
`TerminateProcess` на живых приложениях.

---

## 10. Ссылки

- `GlassSetup/src/InstallEngine.cpp:1430` — `ReleaseLockedModules`
- `GlassSetup/src/InstallEngine.cpp:1247` — `SignalHold` (анимация фаз)
- `GlassSetup/src/InstallSupport/GlassInstallUnlock.cpp:240,297` — этапы 1 и 2
- `GlassSetup/src/InstallSupport/GlassInstallWatch.cpp` — скан, `WakeHolderQueues`
- `GlassSetup/GlassUnins/main.cpp:740` — `EnsureModulesReleased`
- `GlassShared/docs/stop-unification.md` — политика R6/R7 и «выгрузка не вызывается»
- `GlassSettings/Services/InjectRuntimeMonitor.cs`, `Controls/InjectRuntimeModuleTable.xaml.cs` — эталон
- `GlassSetup/tests/engine_unlock_mock.py`, `unlock_root_mock.py`, `unlock_state_tests.cpp` — текущие контракты

---

## 11. Фактическая реализация (итог)

Черновик выше — план; по согласованному контракту реализация выполнена так:

| Слой | Что сделано |
|---|---|
| Общая политика | `GlassShared/include/GlassModuleRelease.h`, `GlassShared/src/GlassModuleRelease.cpp`: `StageResult`, grace 3000 мс, soft-wait 1200 мс, защита explorer (мягкий запрос + окна `CabinetWClass`), защищённые процессы, хост платформы по `Local\GlassHostPid.x64|x86`, анти-PID-reuse, `ReleaseHolders(cancel)` |
| Native (GlassSettings) | экспорты `GlassSettings_StopProcessHolder`, `GlassSettings_ReleaseHolderStage` в `InjectProcessMapNative.cpp` (+ x86 `EXPORT` pragma), декларации в `NativeHost.h` |
| Setup | `GlassInstallUnlock::UnlockProcess` (Native через `GlassInstallWatch::ReleaseHolderInLocalNative`, иначе linked-копия той же функции), `ForceUnloadHolders` (этап 1, explorer пропускается), `UnlockProcesses` (этап 2, cancel-aware) |
| Автомат | `InstallEngine::ReleaseLockedModules`: `forceStageDone` + `processRounds` (не больше двух заходов этапа 2), затем страница занятых модулей в режиме «только риск» — `InstallEngine::HoldRiskOnly()` |
| UI Setup | `NextTextId`/`ApplyFooterButtons`/`IDC_BACK`/`IDC_NEXT` читают `HoldRiskOnly()`; `SetStatusAnimation()`; `SyncUnlockAnimation()` вызывается из `SyncWebViewState()`; `unlockActive` учитывает `UnlockAnimationVisible()` |
| GlassUnins | `EnsureModulesReleased` — тот же автомат, `modulesRiskOnly_` переключает кнопку и скрывает бесполезный «Повторить»; silent CLI-путь не тронут |
| Тексты | `IDS_HOLD_BODY`, `IDS_KILL_BODY` (RU+EN), `forceDescription` в `slideshow.html` (RU+EN) |
| Тесты | `module_release_mock.py` (общая политика на фейковых Win32), `engine_unlock_mock.py` (автомат этапов, `HoldRiskOnly`), `module_release_contract.py` (source-gate), правка `setup_webview_continuity_mock.py` |

Отличия от черновика: отдельный `unlock_process_mock.py` не заводился — политика
проверяется `module_release_mock.py` на реальном `GlassModuleRelease.cpp`. Решение
«этап 1 ещё доступен или уже бесполезен» принимает движок (`HoldRiskOnly`), а не UI:
при недоступном сканере страница обязана сохранить «Повторить» (повторное наблюдение)
и выход «на свой риск».

Портативные тесты не заменяют приёмку A1–A9 на Windows VM; она не выполнена.
