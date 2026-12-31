using System.Globalization;
using System.Linq;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace GlassUIStudio.Services;

// Вкладка трассы: буква потока вместо ThreadId (он к созданию патчей
// отношения не имеет) и свой оттенок язычка. Буква — порядковый номер потока
// в сеансе (A, B, … Z, AA): её выдают обе проекции — дерево и плоский
// список, — поэтому один поток читается одинаково в обоих видах.
//
// Оттенок берётся из палитры со сдвигом на сеанс: язычки соседних потоков
// различимы, а альфа 0x38 (22%) оставляет текст читаемым и в светлой, и в
// тёмной теме — под язычком фон вкладки темы, поверх него текст темы.
public static class TraceThreadTabStyle
{
    private static readonly Color[] Palette =
    [
        Color.FromArgb(0x38, 0x3B, 0x82, 0xF6), // синий
        Color.FromArgb(0x38, 0x22, 0xC5, 0x5E), // зелёный
        Color.FromArgb(0x38, 0xF5, 0x9E, 0x0B), // янтарный
        Color.FromArgb(0x38, 0xEF, 0x44, 0x44), // красный
        Color.FromArgb(0x38, 0xA8, 0x55, 0xF7), // фиолетовый
        Color.FromArgb(0x38, 0x06, 0xB6, 0xD4), // бирюзовый
        Color.FromArgb(0x38, 0xEC, 0x48, 0x99), // розовый
        Color.FromArgb(0x38, 0x84, 0xCC, 0x16), // салатовый
    ];

    // Кисти палитры создаются один раз: оттенок вкладки — один и тот же
    // объект, поэтому повторное присваивание не дёргает привязку зря.
    private static readonly Brush[] PaletteBrushes =
        [.. Palette.Select(color => (Brush)new SolidColorBrush(color))];

    // Сдвиг на сеанс: палитра одна, но какой поток какой цвет получает —
    // решает запуск, а не порядок построения вида.
    private static readonly int Salt = Random.Shared.Next();

    public static Brush Transparent { get; } =
        new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));

    // 0 -> A, 25 -> Z, 26 -> AA: буква не кончается на 26-м потоке.
    public static string LetterFor(int ordinal)
    {
        if (ordinal < 0)
            ordinal = 0;
        var n = ordinal + 1;
        var letters = "";
        while (n > 0)
        {
            n--;
            letters = (char)('A' + n % 26) + letters;
            n /= 26;
        }
        return letters;
    }

    public static Brush TintFor(int ordinal)
    {
        if (ordinal < 0)
            return Transparent;
        var index = (ordinal + Salt) % PaletteBrushes.Length;
        return PaletteBrushes[index];
    }

    // «12 456 lines» / «12 456 стр.» — мелким шрифтом у правого нижнего края
    // вкладки.
    public static string LinesText(int lines) =>
        StudioResources.Format("Trace_TabLinesFormat",
            Math.Max(0, lines).ToString("N0", CultureInfo.CurrentCulture));
}
