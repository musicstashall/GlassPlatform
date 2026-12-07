# GlassSettings — раздел «Связанная поддержка» (план)

Статус: **реализовано**, визуальная итерация по замечаниям пользователя внесена. Внизу страниц —
один штатный `SettingsSystemGateExpander` (без переключателя, по умолчанию раскрыт) с двумя колонками ссылок и четыре строки-действия в сетке 2×2.
«Отправить отзыв» ведёт на сайт; «Сообщить о проблеме» открывает диалог бота.
Фактическая реализация: `Controls/SettingsSupportSection.xaml(.cs)`, `Services/GlassSupportCatalog.cs`,
`Services/GlassSupportLinks.cs`.

Задача: убрать кнопку «Справка» из титлбара и перенести поддержку вниз каждой страницы. На
«Обзоре» скрывается заголовок секции; набор из четырёх строк действий общий для всех страниц,
а карточка донатов открывает отдельное окно с QR-кодами.

---

## 0. Решения пользователя (приняты, не пересматриваются)

| Вопрос | Решение |
|--------|---------|
| Спойлер «Помощь с …» | `SettingsSystemGateExpander` без gate-переключателя; по умолчанию раскрыт |
| «Получить помощь» | `&#xE95B;` → `https://t.me/+PPe6dQ864SEwMTRi` (позже группа/канал) |
| «Отправить отзыв» | `&#xE939;` → `https://glass-platform.ru/index.html#reviews` |
| «Сделать донат» | → `https://glass-platform.ru/#support` |
| Набор строк на всех страницах | помощь, отзыв, донат и сообщение о проблеме — 2×2 |
| Ссылки — источник истины | сайт `musicstashall/glass-platform-website` (публикация `glass-platform.ru`) |

Замечание по иконке `&#xE95B;`: в Segoe MDL2 Assets и Fluent Icons глиф `E95B` — «Headset»
(наушники с микрофоном), что соответствует «Получить помощь» из скриншота. `E939` —
«Feedback» (планшет с карандашом), совпадает со скриншотом. `F6FA` — глобус с очками
(«Помощь с …»), тоже как на скриншоте. Расхождений нет, беру как указано.

---

## 1. Что уже есть в коде

| Место | Факт |
|-------|------|
| Кнопка «Справка» | `MainWindow.xaml` → `TitleBar.RightHeader` → `HelpButton`; `MainWindow.xaml.cs::HelpButton_OnClick`, тема страницы — `HelpTopicFor(page)` (switch по 16 типам) |
| Единственная внешняя ссылка | `https://glass-platform.ru/help.html#<topic>` (`MainWindow.xaml.cs:2666`) |
| Карточка донатов | `HomePage.BuildDonationCard()` → строка «Сделать донат» → `DonationDialogService.ShowAsync` (модальный `ContentDialog`, **без QR и ссылок**) |
| Контейнер страниц | `Controls/SettingsPageShell.xaml` — `ScrollViewer → Border(ContentColumn) → StackPanel{NoticeStack, BodyHost}`; через него проходят **16 страниц** |
| Вне контейнера | `PlaceholderPage` — свой `ScrollViewer` + `PageHeader` |
| Строки UI | только `Strings/{ru-RU,en-US}/Resources.resw` |

---

## 2. Структура блока

Последний элемент `ContentColumn` в `SettingsPageShell` (ниже тела, внутри прокрутки, отступ сверху 32).

```
Связанная поддержка
Помощь с <темой страницы>  ─────────────────────────── ˅
  Как это работает / ссылки сайта       │ Как это настроить
  • …                                  │ • …

🎧 Получить помощь          ✎ Отправить отзыв
♡ Сделать донат             ✎ Сообщить о проблеме
```

- один общий `SettingsSystemGateExpander` (без gate-переключателя), раскрытый по умолчанию;
- внутри раскрытия — две колонки ссылок; на узком окне они адаптивно складываются;
- четыре строки действия без карточной заливки и обводок, сетка 2×2;
- «Отправить отзыв» открывает сайт; «Сообщить о проблеме» открывает диалог отправки боту;
- на «Обзоре» скрыт только заголовок секции; все четыре действия остаются.

Новые файлы: `Controls/SettingsSupportSection.xaml(.cs)`, `Services/GlassSupportLinks.cs`
(единственное место с URL и Telegram), `Services/GlassSupportCatalog.cs`
(`page type → { TopicTitle, IconGlyph, HowItWorks[], HowToConfigure[] }`, перенос `HelpTopicFor`).
Правки: `SettingsPageShell.xaml`, `PlaceholderPage.xaml`, `MainWindow.xaml(.cs)` (удаление кнопки),
оба `.resw`, `docs/GlassSettings-development.md`.

---

## 3. База URL (сверено с сайтом)

| Назначение | URL |
|---|---|
| Инструкции | `https://glass-platform.ru/help.html` |
| Документация (техспек) | `https://glass-platform.ru/docs.html` |
| Справочник реестра | `https://glass-platform.ru/registry.html` |
| Отзывы | `https://glass-platform.ru/index.html#reviews` |
| Донат | `https://glass-platform.ru/#support` |
| Telegram | `https://t.me/+PPe6dQ864SEwMTRi` |
| GitHub · репозиторий | `https://github.com/musicstashall/GlassPlatform` |
| GitHub · Wiki | `https://github.com/musicstashall/GlassPlatform/wiki` |
| GitHub · релизы | `https://github.com/musicstashall/GlassPlatform/releases` |
| Справочник OpenGlass | `https://github.com/ALTaleX531/OpenGlass/wiki/Configuration-and-registry-reference` |

Имена якорей `#reviews` и `#support` — по вашему указанию. Замечание: на корне сейчас стоят
секции `04 / ПОДДЕРЖКА ПРОЕКТА` и `05 / ОТЗЫВЫ`; если `#reviews`/`#support` будут переименованы,
правится одна константа в `GlassSupportLinks`.

---

## 4. Списки ссылок по страницам (по анализу сайта)

Якоря `help.html` взяты из фактических разделов инструкции (проверено по её содержанию):
`#quickstart`, `#anatomy`, `#overview`, `#system`, `#dwm`, `#dwm-color`, `#dwm-look`, `#dwm-style`,
`#glass`, `#root`, `#popup`, `#taskbar`, `#adjacent`, `#themes`, `#colors`, `#wallpaper`, `#text`,
`#processes`, `#playbooks`, `#troubleshooting`.
Якоря `docs.html` — из разделов техспеки: `#registry-effects`, `#win10-swca-fix`, `#reflection-textures`,
`#explorer-taskbar`, `#glasssettings-indicators`. **Эти три последних нужно подтвердить** — они
подписаны по заголовкам секций и в текущем срезе не видны как id.

Формат: **Р** — «Как это работает», **Н** — «Как это настроить».

### Обзор (`HomePage`) — «Помощь с обзором»
| Р | Н |
|---|---|
| Как разделены роли OpenGlass и Платформы Glass (`help#anatomy`) | Проверить, что стекло запущено (`help#overview`) |
| Что делают Root-окна, Popup и панель задач (`help#glass`) | Быстро найти параметр и закрепить изменения (`help#overview`) |
| Точные версии модулей — в карточке «Компоненты» (`help#overview`) | Точные действия для частых ситуаций (`help#troubleshooting`) |
| — | Шесть готовых сквозных сценариев (`help#playbooks`) |

### Системы (`SystemPage`) — «Помощь с системами»
| Р | Н |
|---|---|
| Что делает сторож падений DWM и когда включается карантин (`docs#glasssettings-indicators`) | Временно остановить систему или снять автозапуск (`help#system`) |
| Режимы «Авто / Вручную / Отключена» — отдельная ось от «работает» (`docs`) | Показать «Платформа Glass» в компактном меню Win11 (`help#system`) |
| Что такое архив `.glassbackup` (`help#system`) | Создать и восстановить `.glassbackup` (`help#system`) |
| Аварийная выгрузка OpenGlass `Ctrl+Win+Shift+Q` (`help#dwm`) | Обновить, починить или удалить компоненты (`help#system`) |
| — | Полностью и безопасно удалить GlassPlatform (`help#troubleshooting`) |

### Настройки DWM (`DwmSettingsHubPage`) — «Помощь с DWM»
| Р | Н |
|---|---|
| Что формирует OpenGlass, а что — Платформа Glass (`help#anatomy`) | Порядок настройки: композиция → вид → стилизация (`help#dwm`) |
| Почему (U) и (L) различаются и что такое «Переопределено HKCU» (`help#dwm`) | Скачать символы DWM после обновления Windows (`help#dwm`) |
| Safe-battery: почему на батарее стекло непрозрачное (`help#dwm`) | Хуки OpenGlass применяются только при запуске (`help#dwm`) |

### DWM → Композиция (`DwmColorizationDetailPage`) — «Помощь с композицией»
| Р | Н |
|---|---|
| Слои композиции: обои → размытие → свечение → оттенок (`help#dwm-color`) | Чистое читаемое стекло за 4 шага (`help#dwm-color`) |
| Режимы Windows 7 Aero и Vista Aero (`help#dwm-color`) | Свечение (Afterglow) и перекрытие акцента (`help#dwm-color`) |
| Как работает обрезка «ушей» SWCA на Windows 10 (`docs#win10-swca-fix`) | Почему «Радиус размытия» неактивен при Direct3D (`help#dwm-look`) |

### DWM → Внешний вид (`DwmGlassDetailPage`) — «Помощь с внешним видом»
| Р | Н |
|---|---|
| Профили `BlurOptimization` и рендер Direct3D 11 (`help#dwm-look`) | Выбрать профиль размытия или Direct3D 11 (`help#dwm-look`) |
| Прозрачный NC-заголовок и анимация тинта Active↔Inactive (`docs#win10-swca-fix`) | Углы, кнопки заголовка и классическая рамка (`help#dwm-look`) |
| — | Если текст заголовка сливается с обоями (`help#troubleshooting`) |

### DWM → Стилизация (`DwmThemeDetailPage`) — «Помощь со стилизацией»
| Р | Н |
|---|---|
| Как формируется PNG-полотно отражения и профили экранов (`docs#reflection-textures`) | Наложить отражение и микрофактуру материала (`help#dwm-style`) |
| Типы зерна и векторные `Pattern/*.svg` (`docs#reflection-textures`) | Цвет, масштаб, размытие и шум в «Настроить» (`help#dwm-style`) |
| — | Отражение после смены конфигурации мониторов (`help#dwm-style`) |

### Настройки Glass (`GlassSettingsHubPage`) — «Помощь с оформлением Glass»
| Р | Н |
|---|---|
| Границы: Glass-разделы и DWM-разделы (`help#glass`) | Куда переходить под каждую задачу (`help#glass`) |
| Как режимы окон зависят от OpenGlass (`help#glass`) | Три правила блокировки параметров (`help#glass`) |

### Root-окна (`RootWindowsPage`) — «Помощь с окнами»
| Р | Н |
|---|---|
| `NoBackdrop` и «Сплошное стекло» (`registry#registry-effects`) | Сделать окна полностью стеклянными (`help#root`) |
| Конвейер эффектов `EffectType` 0..8 (`docs`) | SWCA / Акрил / Mica без OpenGlass (`help#root`) |
| — | Убрать квадраты за иконками в окнах (`help#troubleshooting`) |

### Popup-окна (`PopupHubPage`) — «Помощь с меню и списками»
| Р | Н |
|---|---|
| Общие параметры оформления Popup: `EffectType`, цвета, `CornerType` (`registry#registry-effects`) | Сделать матовые меню с анимацией (`help#popup`) |
| Анимация: `PopInStyle`, времена, `StartRatio` (`registry#registry-effects`) | Перекрасить подсветку пунктов в «Раздельных настройках» (`help#popup`) |
| — | Убрать фон у значков в меню (`help#troubleshooting`) |

### Панель задач (`TaskbarFlyoutPage`) — «Помощь с панелью задач»
| Р | Н |
|---|---|
| `BorderDrawMode`, `SeparateZones`, шкала `CornerType 0..5` (`registry#registry-effects`) | Стеклянная панель островками с обводкой (`help#taskbar`) |
| 6 поверхностей TaskbarCompat и каскад XAML (`docs#explorer-taskbar`) | Почему обводка не видна при OpenGlass (`help#taskbar`) |
| — | Сегментирование не включается (`help#troubleshooting`) |

### Смежные окна (`TaskbarAdjacentWindowsPage`) — «Помощь со смежными окнами»
| Р | Н |
|---|---|
| Наследование от `Tray\Xaml` при выключенном тумблере (`registry#registry-effects`) | Держать «Пуск» и панели в стиле панели задач (`help#adjacent`) |
| — | Отдельный стиль для Popup / Preview / Menu / Tooltip (`help#adjacent`) |

### Визуальные стили (`VisualStylesPage`) — «Помощь с темами»
| Р | Н |
|---|---|
| Как SecureUxTheme связан с «Цифровой подписью» (`help#themes`) | Включить и применить стороннюю тему (`help#themes`) |
| Почему встроенная тёмная тема Windows не подходит (`help#themes`) | Сохранить свою тему вместе с `[Glass.OpenGlass]` (`help#themes`) |
| — | Отключить обход подписи перед удалением (`help#themes`) |

### Цвета (`ThemesColorsPage`) — «Помощь с цветами»
| Р | Н |
|---|---|
| Эти параметры = «Персонализация → Цвета» Windows (`help#colors`) | Включить «Эффекты прозрачности» и режим темы (`help#colors`) |
| Как акцент из этого раздела подхватывает DWM при источнике «Авто» (`help#colors`) | Задать акцент по обоям или вручную (`help#colors`) |
| — | `AppsUseLightTheme` / `ColorPrevalence` в реестре (`registry`) |

### Фон рабочего стола (`ThemesDesktopBackgroundPage`) — «Помощь с фоном»
| Р | Н |
|---|---|
| Как обои влияют на читаемость стекла (`help#wallpaper`) | Поставить фото и подобрать кадрирование (`help#wallpaper`) |
| `BackgroundType` 0..3: фото, цвет, слайд-шоу, Spotlight (`registry`) | Настроить слайд-шоу или Spotlight (`help#wallpaper`) |
| — | `WallpaperStyle` / `TileWallpaper`: таблица кадрирования (`registry`) |

### Текст и шрифты (`TextAndFontsPage`) — «Помощь с текстом»
| Р | Н |
|---|---|
| Почему на стекле буквы «худеют»: 32bpp альфа и GVT1 (`docs`) | Мастер визуальной настройки за минуту (`help#text`) |
| Раскладка `GlobalTextGlow` (16 байт) и `GlassInkAlphaCapsule` (`registry`) | Ручная доводка гаммы, контура, свечения (`help#text`) |
| — | Сменить системный шрифт: глобально или выборочно (`help#text`) |
| — | Мастер неактивен — платформа не запущена (`help#troubleshooting`) |

### Процессы (`ProcessesPage`) — «Помощь с процессами»
| Р | Н |
|---|---|
| `AttachList` (0/1/2) и `BlockList` (`registry#registry-effects`) | Дать программе полное стекло окна (`help#processes`) |
| Точки модулей и жёлтая «Task» при неактивном IXDE (`docs#glasssettings-indicators`) | Выгрузить модули и запретить процесс (`help#processes`) |
| — | Передать минидамп `.dmp` разработчику (`help#troubleshooting`) |

### Спойлер «Помощь с сайтом» (на всех страницах, одинаковый)
| Ссылка | URL |
|---|---|
| Инструкции — пошаговые разделы GlassSettings | `help.html` |
| Документация — архитектура, перехваты, контракты | `docs.html` |
| Справочник реестра — все параметры HKCU | `registry.html` |
| Архитектура конфигурации и переопределения | `docs.html#registry-effects` |
| Отзывы и предложения на сайте | `index.html#reviews` |
| Репозиторий и релизы на GitHub | `github.com/musicstashall/GlassPlatform/releases` |

---

## 5. Строки действия

| Строка | Иконка | Действие | Где |
|---|---|---|---|
| Получить помощь | `E95B` | группа Telegram `https://t.me/+PPe6dQ864SEwMTRi` | все страницы |
| Отправить отзыв | `E939` | `https://glass-platform.ru/index.html#reviews` | все страницы |
| Сделать донат | `EB51` (сердце) | модальное окно с QR-кодами | все страницы |
| Сообщить о проблеме | `E939` | диалог отправки отчёта в бот | все страницы |

Строки размещены без карточных фонов в сетке 2×2.

Новые ключи `.resw` (ru + en): `Support_SectionTitle`, `Support_TopicsExpander`,
`Support_SiteExpander`, `Support_GroupHowItWorks`, `Support_GroupHowToConfigure`,
`Support_GetHelp`, `Support_SendFeedback`, `Support_Donate`, `Support_OpenFailed`,
`Support_Site_*` (6 ключей), плюс подписи ссылок по страницам
(`Support_General_*`, `Support_System_*` … `Support_Adjacent_*`; строки Home-спойлера удалены как неиспользуемые).
Ключи `Main_Help`, `Main_HelpToolTip` удаляются.

---

## 6. Карточка донатов на «Обзоре» — три варианта

Сейчас: строка → модальный диалог с текстом, без QR и ссылок.

**A. Локальные PNG в `GlassSettings/Assets/`.** QR-плитки Сбер / Ozon / ЮMoney зашиты в сборку.
Плюс: офлайн, ноль запросов. Минус: смена реквизитов = новый релиз (а QR у вас меняются).

**B. QR с сайта + кэш (рекомендую).**
```
Поддержать проект · Добровольный донат автору Glass
┌──────────┬──────────┬──────────┐
│   QR     │   QR     │   QR     │   3 плитки 96×96: Сбер / Ozon / ЮMoney
│  Сбер    │  Ozon    │  ЮMoney  │   подпись + «Открыть сайт»
└──────────┴──────────┴──────────┘
```
- источник: `glass-platform.ru/assets/donation-sber.png`, `…-ozon.png`, `…-yoomoney.png`
  (имена подтвердить — на странице виден только `donation-sber.png`; `sbp.png` — логотип СБП);
- `HttpClient`, timeout 8 с; кэш `%LOCALAPPDATA%\GlassPlatform\Cache\Donation`, свежесть 7 суток,
  офлайн — показываем кэш;
- нет ни сети, ни кэша → плитки скрываются, остаётся строка «Способы поддержки на сайте» →
  `#support` (деградация до варианта C); пустых рамок не бывает;
- клик по плитке = переход на `#support` (крупный просмотр QR не делаем), подпись «Введите сумму
  от 10 ₽; Сбер — только сканирование в приложении» — из FAQ сайта.

**C. Только ссылка** на `https://glass-platform.ru/#support` вместо диалога. Минимум кода,
но карточка почти пустая.

**Реализовано:** карточка донатов на «Обзоре» содержит только строку действия; QR не подгружаются
в карточку, поэтому она не меняет размер после открытия. Нажатие на строку открывает окно с QR
из [`Controls/DonationQrTiles`](../Controls/DonationQrTiles.xaml). Источник —
[`Services/DonationQrCache`](../Services/DonationQrCache.cs): `assets/donation-sber.png`,
`assets/donation-ozon.png`, `assets/donation-yoomoney.png` с сайта, кэш `%LOCALAPPDATA%\GlassPlatform\Cache\Donation`
сроком 7 суток и без HTTP-редиректов. Если изображения недоступны, в окне остаётся ссылка
«Способы поддержки на сайте».

---

## 7. Порядок работ

1. `GlassSupportLinks` + `GlassSupportCatalog` (перенос `HelpTopicFor`), ключи `.resw` ru/en.
2. `SettingsSupportSection` + вставка в `SettingsPageShell` и `PlaceholderPage`; проверка на
   detail-страницах с собственными футерами (DWM Stylization, TextAndFonts, VisualStyles).
3. Удаление `HelpButton` из титлбара, мёртвых обработчиков и ключей.
4. Карточка донатов на «Обзоре» (вариант по согласованию).
5. Документация: этот файл → «реализовано», ссылки из `GlassSettings/README.md` и
   `docs/GlassSettings-development.md`, строка в `CHANGELOG.md`.
6. Сборка x64 Debug, коммит + push в `arena/4d54eda8-glassplatform`.

---

## 8. Что осталось подтвердить

Закрыто (реализовано по решениям пользователя):

1. Списки ссылок по всем 16 страницам — приняты и лежат в `Services/GlassSupportCatalog`.
2. Ссылки на сайт: `index.html#reviews` (отзыв), `/#support` (донат), `help.html#…`, `docs.html`,
   `registry.html`, Wiki и Releases GitHub — в `Services/GlassSupportLinks`.
3. Карточка донатов — вариант B с деградацией в C (`DonationQrCache` + `DonationQrTiles`).
4. «Получить помощь», «Отправить отзыв», «Сделать донат» и «Сообщить о проблеме» — строки в сетке 2×2 на всех страницах.
5. Донат открывает отдельное окно с QR-кодами; «Отправить отзыв» ведёт на сайт, бот доступен через «Сообщить о проблеме».

Открыто (нужно на машине с Windows):

1. Сборка x64/x86 и визуальная проверка спойлеров на detail-страницах.
2. Имена PNG для Ozon и ЮMoney на сайте (`assets/donation-ozon.png`, `assets/donation-yoomoney.png`) —
   при других именах плитки просто не покажутся.
3. Адрес приёмника `GlassFeedbackBot` для параметра `-p:GlassFeedbackEndpoint` и проверка по
   разделу 4 `docs/GlassFeedbackBot/AGENT_HANDOFF.md`.
