# 03 · 37 файлов реализации хуков, IATRegistry и 4-канальный PaintDispatcher

В `GlassCore/src/Hooks` находятся **37 tracked-файлов `*Hooks.cpp`**: 32 в корне
каталога и 5 в подкаталогах `delphi` / `forms`. Это число файлов исходного кода,
а не количество установленных detour-перехватов.

`IATRegistry` строит цепочку detour для каждого IAT-слота через трамплины. Новые
звенья добавляются в голову; `Unregister` умеет снять звено с головы, из середины
или с хвоста. Фиксированного четырёхслойного лимита в реестре нет.

```mermaid
flowchart TB
  subgraph SRC["37 × *Hooks.cpp · GlassCore/src/Hooks"]
    K1["BeginPaintHooks"]
    K2["DrawThemeHooks"]
    K3["GdiTextHooks"]
    K4["MenuPaintHooks"]
    K5["SysColorHooks"]
  end

  SRC --> IAT["IATRegistry<br/>цепочка на IAT-слот<br/>трамплины к предыдущему звену"]
  IAT --> HD["HookDispatcher"]
  HD --> MAP["OverallHookMap + g_dcStack<br/>TLS Paint Context Stack"]
  MAP --> C1["CH 1 · CLIENT<br/>Begin/EndPaint · фон окна"]
  MAP --> C2["CH 2 · UXTHEME<br/>Theme Parts · темы и части"]
  MAP --> C3["CH 3 · NC FRAME<br/>NC / SysColor · рамки"]
  MAP --> C4["CH 4 · TEXT / GVT1<br/>Glow + Ink Capsule · 32bpp"]

  C1 --> FLY["FlyoutBorderPaintOrder<br/>01 BeginPaint → Zero-Alpha DIB<br/>02 FillRect → Backdrop Mask<br/>03 DrawTheme → Items + Hover<br/>04 DrawBorder · строго после заливки<br/>05 EndPaint → Commit to DWM"]

  classDef ch fill:#1f6feb1a,stroke:#1f6feb;
  class C1,C2,C3,C4 ch;
  classDef crit fill:#d299221a,stroke:#d29922;
  class FLY crit;
```

## Цепочка `IATRegistry` и трамплины

На сайте есть интерактивный симулятор; здесь приведена модель, подтверждённая
реализацией реестра.

| Операция | Поведение |
|---|---|
| Первая регистрация | Исходный указатель сохраняется, IAT-слот указывает на detour |
| Следующая регистрация | Новый detour становится головой; выделенный трамплин ведёт к прежнему значению слота |
| Переход к предыдущему обработчику | `outOriginal` указывает на исходную функцию при первой регистрации или на трамплин к прежнему значению IAT-слота при последующих; каждый detour сам решает, вызывать ли этот указатель |
| `Unregister` | Можно снять голову, среднее или хвостовое звено; IAT-слот либо трамплин предшественника перенаправляется мимо снятого звена |
| Последнее снятие | Исходная функция восстанавливается в IAT-слоте; запись цепочки удаляется |

Повторная регистрация того же detour в одном слоте отклоняется. При выгрузке
`IATRegistry::Shutdown()` освобождает страницы трамплинов.

**Критический шаг.** `DrawBorder` в `FlyoutBorderPaintOrder` (шаг 04) обязан
выполняться **после** заливки фона: иначе DWM-композиция перезапишет рамку меню.

Источник: [docs.html · раздел 03](https://glass-platform.ru/docs.html) · ← [02](02-init) · → [04](04-gdi-32bpp)
