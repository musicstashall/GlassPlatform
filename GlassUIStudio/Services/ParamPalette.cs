using System.Collections.Generic;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace GlassUIStudio.Services;

// Роль значения в списке трассы и в таблице «Параметры API». Цвет выбирается
// по роли, а не по конкретному API: число — обычным текстом, текстовое
// значение (в том числе имя класса темы) — насыщенным оранжевым, имя
// константы (S_OK, PS_SOLID, COLOR_SCROLLBAR) — бардовым.
public enum ParamValueRole
{
    // Число, хэндл, hex: цвет обычного вторичного текста.
    Number,

    // Текстовое значение: строка в кавычках, лицо шрифта, класс темы.
    Text,

    // Имя константы на развороте числового значения.
    Constant,
}

// Пара цветов одной роли: светлая и тёмная тема студии.
public readonly record struct ParamValueColors(Color Light, Color Dark)
{
    public Color For(bool dark) => dark ? Dark : Light;
}

// Цветовая схема параметров и значений — единственное место, где она живётся.
// Роли и цвета добавляются здесь; строки карточки и строки трассы берут
// готовую кисть по роли и сами цвет не выбирают.
//
// Кисть роли создаётся один раз на UI-потоке (SolidColorBrush — DependencyObject)
// и при смене темы меняет Color на месте: строки трассы не пересобираются, а
// перекрашиваются сами. Новую роль достаточно добавить в ParamValueRole и в
// Scheme — всё остальное (Initialize, ApplyTheme, Brush) подхватит её из схемы.
internal static class ParamPalette
{
    // ── Цвета. Менять только здесь. ─────────────────────────────────────────
    // Число: штатный вторичный текст WinUI (как было у MonoStyle).
    private static readonly ParamValueColors NumberColors =
        new(Color.FromArgb(0x9E, 0x00, 0x00, 0x00), Color.FromArgb(0xC5, 0xFF, 0xFF, 0xFF));

    // Текстовое значение — насыщенный оранжевый, тот же, что у текста в строке
    // трассы: в светлой теме он глубже (на белом фоне нужен контраст), в
    // тёмной — ярче.
    private static readonly ParamValueColors TextColors =
        new(Color.FromArgb(0xFF, 0xC2, 0x41, 0x0C), Color.FromArgb(0xFF, 0xFF, 0x9E, 0x57));

    // Имя константы — бардовый: не путается ни с оранжевым текстом, ни с
    // акцентным цветом темы.
    private static readonly ParamValueColors ConstantColors =
        new(Color.FromArgb(0xFF, 0x8C, 0x1D, 0x40), Color.FromArgb(0xFF, 0xE0, 0x8A, 0xA0));

    // Схема целиком: роль -> пара цветов. Расширяется новой строкой.
    private static readonly Dictionary<ParamValueRole, ParamValueColors> Scheme = new()
    {
        [ParamValueRole.Number] = NumberColors,
        [ParamValueRole.Text] = TextColors,
        [ParamValueRole.Constant] = ConstantColors,
    };

    private static readonly Dictionary<ParamValueRole, SolidColorBrush> Brushes = [];
    private static bool _dark;

    // Цвета роли — для будущего редактора схемы в настройках студии.
    public static ParamValueColors ColorsOf(ParamValueRole role) => Scheme[role];

    // Вызывается окном на UI-потоке до первой сборки строк трассы: дальше
    // Brush() только читает готовые кисти, в том числе с фонового потока.
    public static void Initialize(bool dark) => ApplyTheme(dark);

    // Смена темы: те же кисти, другой Color. Привязки (x:Bind) остаются
    // валидными, пересобирать строки не нужно.
    public static void ApplyTheme(bool dark)
    {
        _dark = dark;
        foreach (var (role, colors) in Scheme)
        {
            var color = colors.For(dark);
            if (!Brushes.TryGetValue(role, out var brush))
                Brushes[role] = new SolidColorBrush(color);
            else if (brush.Color != color)
                brush.Color = color;
        }
    }

    public static SolidColorBrush Brush(ParamValueRole role)
    {
        if (Brushes.TryGetValue(role, out var brush))
            return brush;
        // До Initialize сюда попадает только UI-поток (первая же раскладка
        // окна): доводим схему до текущей темы и отдаём кисть.
        ApplyTheme(_dark);
        return Brushes[role];
    }
}
