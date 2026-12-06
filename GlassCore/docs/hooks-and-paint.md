# IAT, PaintDispatcher и узкие хуки

**Код:** `GlassCore/src/Subsystems/PaintDispatcher.cpp`, `GlassCore/src/Hooks/RootWindowHooks.cpp`, `GlassCore/src/Hooks/RootGdiHooks.cpp`.

## Архитектура

`RootWindowHooks::ClassifyRootWindow` при attach классифицирует импорты окна и сохраняет отдельные наборы хуков для трёх каналов:

| Канал | Начало / завершение | Назначение |
|---|---|---|
| Paint | `BeginPaint` / `EndPaint` | Рисование в обычной paint-сессии |
| DC | `GetDC` / `ReleaseDC` | Рисование, выполняемое вне `WM_PAINT` |
| Совместимый DC | `CreateCompatibleDC` / `DeleteDC` | Временные memory-DC |

`PaintDispatcher` вызывает зарегистрированные провайдеры соответствующего канала. IAT-слоты регистрируются через `IATRegistry` и `HookDispatcher`; хуки передают неподдерживаемые вызовы оригиналу. Списки провайдеров и завершение их сессий независимы друг от друга.

## Фон пунктов меню-баров Windows 10

`UxThemeHooks` обрабатывает меню-бар в ограниченной сессии рисования. Для темы `Menu` перехват `GetThemeColor` подменяет `TMT_FILLCOLOR` на чёрный только для фона и обычных/неактивных состояний menu-bar item; горячие и нажатые состояния остаются на штатном пути темы.

В Windows 10 build `18363` x64 для повторной фоновой операции UxTheme используется `GdiDrawStream`. Detour включён только для x64 build `18363`; обработка требует активного menu-bar scope, включённого UxTheme hook, caller `uxtheme.dll`, читаемого 96-байтового payload с ожидаемым заголовком и DC, совпадающим с его владельцем. Проверяются `MM_TEXT`, origin DC и window/viewport origin, destination из `GetMenuBarInfo` и clip, точно совпадающий с прямоугольником одного пункта из `GetMenuItemRect`. Если clip охватывает весь destination (неоднозначный случай), любой guard не совпадает или `PatBlt(BLACKNESS)` завершается неудачно, вызывается оригинальный `GdiDrawStream`. Payload не изменяется.

Layout `GdiDrawStream` недокументирован, поэтому этот путь ограничен Windows 10 build `18363` x64. В остальных конфигурациях перехват не устанавливается.

## Полупрозрачный фон нативных кнопок

В `ButtonHooks::InvokeButtonDrawThemeBackgroundImpl` для themed push-button с промежуточной альфой перед source-over отрисовкой очищается текущая область рисования на чёрную Glass-базу. Это применяется только к нативному `Button`, части `BP_PUSHBUTTON` и alpha `1..254`. Если `PatBlt` не удался, вызов передаётся исходному theme draw. Повторный одинаковый draw нативной кнопки отсекается ключом HWND, темы, части, состояния и прямоугольника.

## Нижняя полоса стандартного диалога

В `Root_MyRectangle` распознаётся узкий вызов USER32 для Glass-allowed top-level окна класса `#32770`: `MM_TEXT`, прямоугольник идёт от внутренней точки клиента до его нижнего края и охватывает ширину клиента, выбрана patterned brush и null pen. Такой `Rectangle` пропускается с возвратом `TRUE`, оставляя установленную Glass-чёрную базу. Все остальные вызовы выполняются оригинальной функцией.

## Отладочные перехваты

`DebugDetourHooks` — отдельный набор opt-in перехватов только для Debug-сборки. `DDH_GdiDrawStream` — самостоятельный диагностический detour; его нельзя включать одновременно с рабочим detour того же экспорта. В частности, это относится к Windows 10 build `18363` x64, где экспорт удерживает `UxThemeHooks`.
