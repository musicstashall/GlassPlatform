using System.Globalization;
using Windows.UI;

namespace GlassUIStudio.Services;

// Вкладка трассы: буква потока вместо ThreadId (он к созданию патчей
// отношения не имеет) и свой оттенок язычка. Буква — порядковый номер потока
// в сеансе (A, B, … Z, AA): её выдают обе проекции — дерево и плоский
// список, — поэтому один поток читается одинаково в обоих видах.
//
// Оттенок берётся из палитры со сдвигом на сеанс: язычки соседних потоков
// различимы, но подкраска совсем светлая — альфа 0x1F (12%). Она лежит поверх
// фона вкладки темы и закрашивает язычок целиком (см. шаблон TraceTabItemStyle),
// поэтому плотный оттенок делал бы вкладку цветным пятном и мешал читать текст.
//
// Здесь только числа и строки — ни одного объекта XAML. Проекция дерева
// строится на потоке пула (BuildTreeFromTracesAsync), и её модели читают этот
// класс из своих полей: SolidColorBrush, созданный в статическом конструкторе,
// падал бы там с RPC_E_WRONG_THREAD, ломал статический конструктор на весь
// процесс — и трассы не показывались ни в дереве, ни в плоском списке.
// Кисти оттенков создаёт окно, на своём потоке (TabTintBrush).
public static class TraceThreadTabStyle
{
    private static readonly Color[] Palette =
    [
        Color.FromArgb(0x1F, 0x3B, 0x82, 0xF6), // синий
        Color.FromArgb(0x1F, 0x22, 0xC5, 0x5E), // зелёный
        Color.FromArgb(0x1F, 0xF5, 0x9E, 0x0B), // янтарный
        Color.FromArgb(0x1F, 0xEF, 0x44, 0x44), // красный
        Color.FromArgb(0x1F, 0xA8, 0x55, 0xF7), // фиолетовый
        Color.FromArgb(0x1F, 0x06, 0xB6, 0xD4), // бирюзовый
        Color.FromArgb(0x1F, 0xEC, 0x48, 0x99), // розовый
        Color.FromArgb(0x1F, 0x84, 0xCC, 0x16), // салатовый
    ];

    // Сдвиг на сеанс: палитра одна, но какой поток какой цвет получает —
    // решает запуск, а не порядок построения вида.
    private static readonly int Salt = Random.Shared.Next();

    public static int PaletteSize => Palette.Length;

    // Место оттенка в палитре: по нему окно держит готовые кисти.
    public static int TintIndexFor(int ordinal) =>
        ordinal < 0 ? 0 : (ordinal + Salt) % Palette.Length;

    public static Color TintColorAt(int index) =>
        Palette[index < 0 ? 0 : index % Palette.Length];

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

    // «12 456 lines» / «12 456 стр.» — мелким шрифтом у правого нижнего края
    // вкладки.
    public static string LinesText(int lines) =>
        StudioResources.Format("Trace_TabLinesFormat",
            Math.Max(0, lines).ToString("N0", CultureInfo.CurrentCulture));
}
