# Windows 10 SWCA backdrop: blur-rect, Acrylic refresh и границы

**Код:** [`SwcaBackdrop.cpp`](../src/SwcaBackdrop.cpp), [`RootEvents.cpp`](../../GlassCore/src/Subsystems/RootEvents.cpp), [`WinApiUtils.cpp`](../src/WinApiUtils.cpp), [`RootSubclass.cpp`](../../WndCompat/Root/RootSubclass.cpp).

`SetWindowCompositionAttribute`, структура `ACCENT_POLICY` и `DwmpUpdateAccentBlurRect` — недокументированные интерфейсы. Ниже описано текущее поведение реализации, а не публичный контракт Windows.

## OpenGlass и владение Win10 Explorer

Для `CabinetWClass` / `ExploreWClass` при активном OpenGlass root chrome принадлежит OpenGlass. SWCA setter Glass не переписывает его композицию: `SetWindowBackdrop` завершает путь для OpenGlass-owned root, а передача состояния очищает только Glass timer, SWCA animation/blur-rect cache и tracking.

DWM root-путь отделён от этого SWCA guard. При нём Glass пропускает reset blur/frame и `DwmExtendFrameIntoClientArea`, которые могли бы сбросить OpenGlass, но может включить свой настроенный DWM root blur. Успешное включение помечается свойством `GlassPlatform.Win10DwmBlurApplied`. На live OFF или Stop Glass отключает DWM blur только при наличии этого маркера; marker и redraw выполняются после успешного teardown. При ошибке marker сохраняется. Этот cleanup не сбрасывает margins и NC-атрибуты OpenGlass.

## Blur rectangle (`ACCENT_ENABLE_BLUR_RECT`, `0x200`)

Для подходящих top-level framed windows вне flyout-пути активный Win10 SWCA accent использует ровно флаг `0x200`; старые комбинации с `0x400` или `0x800` не добавлять. Условие применяется к активным SWCA-эффектам, включая Acrylic fallback для явно записанных ET 5–8 на старой ОС.

`ComputeWin10AccentBlurRect` ограничивает композицию видимой областью: использует `DWMWA_EXTENDED_FRAME_BOUNDS` относительно физического `GetWindowRect` и сохранённые inset рамки. Во время size/move применяется сохранённая геометрия, если DWM bounds ещё не успели обновиться; кэш синхронизируется при изменении позиции/размера и повторном применении backdrop.

При отключении clip reset `{-1, 0, 0, 0}` отправляется через `DwmpUpdateAccentBlurRect` **до** SWCA-вызова без `0x200`, чтобы старый прямоугольник не пережил отключение материала. OpenGlass-owned Win10 Explorer root исключён из изменения SWCA blur-rect. Если недокументированный DWM export не разрешается, код возвращает ошибку клиппинга, а не продолжает с произвольным прямоугольником.

## Acrylic и Active ↔ Inactive tint

На Win10 Acrylic (`ET 4`, также legacy fallback для ET 5–8) recipe bit `0x2` снимается; alpha `0` нормализуется в минимальное ненулевое значение, необходимое старой композиции. При первой инициализации Acrylic или реальной смене tint/AccentState выполняется короткий frame-height kick `h ↔ h-1`, чтобы DWM пересобрал Acrylic. На повторном применении `DwmFlush` не используется; он ограничен первой инициализацией. Во время внутреннего шага подавляются вызванные им `WM_WINDOWPOSCHANGED` и `WM_SIZE`, после чего восстанавливается исходная высота.

`Root\StateTintAnimation` поддерживает Win10 SWCA `ET 2` (Solid), `ET 3` (Blur) и `ET 4` (Acrylic). Обычный шаг таймера — 15 мс; для Acrylic — 25 мс. Каждый кадр сохраняет/синхронизирует blur-rect. Acrylic использует одиночный шаг высоты `h ↔ h-1` на кадр; отмена, size/move и detach завершают animation state и возвращают исходную высоту. Анимация уважает системную настройку client-area animations и не запускается для скрытого окна или при совпадающих цветах.

## Что не обобщать

- Применение `0x200`, blur-rect и Acrylic kick ограничено проверками версии, типа окна и активного accent в `SwcaBackdrop.cpp`.
- ET 5–8 — значения, рассчитанные на Windows 11; при явном значении на Win10 SWCA-ветка сводится к legacy Acrylic, но системные DWM-материалы от этого не становятся доступными.
- Старые LogViewer-захваты и отвергнутые эксперименты не определяют текущий алгоритм. Сверяйтесь с условиями `SetWindowBackdrop`, `UpdateWin10AccentBlurRect` и tint-animation helpers в коде.

См. также [15 · `SetWindowBackdrop`](../../docs/wiki/15-set-window-backdrop.md) и [09 · реестр и `EffectType`](../../docs/wiki/09-registry.md).
