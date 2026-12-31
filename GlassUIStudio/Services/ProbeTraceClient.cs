using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Runtime.CompilerServices;
using GlassUIStudio.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace GlassUIStudio.Services;

public sealed record TraceEventInfo(string Api, string Caller, int Count, string Sample, bool HandledByPlatform = false);

// Snapshot is intentionally taken before the potentially slow probe stop and
// module resolution. Entries retain caller base addresses; names are resolved
// later by AnalyzeTraceSnapshot on a worker thread.
// Head/Total are the native ring cursors. Native Record increments Head before
// filling an entry and Total at the end, so unequal cursors also detect an
// in-flight write that a simple post-stop metadata comparison could miss.
public sealed record TraceSnapshot(
    IReadOnlyList<TraceRawEntry> Entries, int[] DebugValues, int Head, int Total);

public sealed record TraceAnalysisResult(
    IReadOnlyList<TraceRawEntry> Raw,
    IReadOnlyList<TraceEventInfo> Events,
    int[] DebugValues);

// A single wall-clock/uptime pair keeps all displayed event times in one
// projection consistent. Native Tick64 values use the same Windows boot clock.
internal sealed record TraceLogTimeAnchor(DateTime UtcNow, long TickCount64)
{
    public static TraceLogTimeAnchor Capture() => new(DateTime.UtcNow, Environment.TickCount64);

    public DateTime ToUtc(long eventTick) =>
        UtcNow.AddMilliseconds(eventTick - TickCount64);
}

// Сырая запись сессионной трассы (этап 2): rect/color/theme + caller/session/handled.
// Hwnd/Tick64/Hdc/ThreadId — для дерева лога: студия собирает сессии
// по (ThreadId, HDC, тип сессии), не смешивая вызовы разных потоков.
// ApiProbe и текущий PaintTrace пишут post-order записи с CallDepth; старые
// PaintTrace записи без глубины сохраняют legacy session fallback.
public sealed record TraceRawEntry(
    string Api,
    int Left, int Top, int Right, int Bottom,
    uint Color, int Part, int State,
    long CallerModuleBase, uint CallerOffset,
    uint SessionId, bool HandledByPlatform, string Caller = "", bool SessionFromGetDc = false, bool SessionFromCompatDc = false,
    long Hwnd = 0, long Tick64 = 0, long Hdc = 0, long ReturnValue = 0,
    int CallDepth = 0, bool HasCallDepth = false, uint ThreadId = 0,
    string Text = "", uint TextLength = 0,
    ulong RectPointer = 0, ulong ObjectHandle = 0,
    // Хвост «до вызова» (формат v6, 648-байтовая запись): значения аргументов, снятые детуром до
    // вызова оригинала. PreFlags говорит, какие слоты действительно сняты:
    // bit0 — Pre0, bit1 — Pre1, bit2 — Arg0.
    ulong Pre0 = 0, ulong Pre1 = 0, int Arg0 = 0, uint PreFlags = 0,
    // Класс темы (формат v7): снят зондом из самого HTHEME через экспорт
    // uxtheme #74, потому что хэндл чужого процесса не читается. Пусто —
    // вызов без темы либо класс не разрешён.
    string ThemeClass = "")
{
    public bool HasPre0 => (PreFlags & 1u) != 0;
    public bool HasPre1 => (PreFlags & 2u) != 0;
    public bool HasArg0 => (PreFlags & 4u) != 0;

    // Пара LONG, упакованная продюсером в слот «до вызова» (младшие 32 бита —
    // первое значение, старшие — второе).
    public static (int First, int Second) UnpackPair(ulong packed) =>
        (unchecked((int)(uint)packed), unchecked((int)(uint)(packed >> 32)));
}

public enum TraceSessionKind
{
    None,
    Paint,
    GetDc,
    CompatDc,
}

// Узел дерева лога вызовов (центр, нижняя карточка): открыватель сессии
// и его вызовы; закрыватель — последний child открывателя, поэтому collapse
// скрывает всю сессию вместе (дети исключаются из видимой проекции).
// Клик — подробности в «Выбранном вызове», двойной клик — диалог хука.
public sealed class TraceLogNode
{
    public TraceRawEntry Entry { get; set; } = null!;
    public List<TraceLogNode> Children { get; } = [];
    public bool Expanded { get; set; } = true;
    public bool IsCloser { get; set; }
    public int RawIndex { get; set; }
    public TraceSessionKind SessionKind { get; set; }
    public TraceLogNode? SessionOpener { get; set; }
    public TraceLogNode? SessionCloser { get; set; }
    public bool IsAnomalous { get; set; }
    public bool IsUnclosed { get; set; }
    // CompatDC от uxtheme (buffered paint): DC возвращён в кэш потока в
    // EndBufferedPaint и физически удалится только при вытеснении —
    // незакрытая в снимке сессия здесь ожидаема, а не аномалия.
    public bool IsBufferedCacheDc { get; set; }
    public bool IsUnmatchedCloser { get; set; }
    public bool HasChildren => Children.Count > 0;
    // Связь с визуальной моделью нужна только для построения RootNodes;
    // сырое API-дерево по-прежнему принадлежит одному ThreadId.
    public TraceLogRowViewModel? ViewRow { get; set; }
}

// Строка таблицы «Параметры API»: имя параметра и его значение.
// Строки с Children разворачиваются в карточке (ректы, объекты по карте
// хэндлов); свёрнутый родитель показывает только своё числовое значение.
public sealed class CallParamRow : INotifyPropertyChanged
{
    private string _name = "";
    private string _value = "";
    private bool _isAltRow;
    private bool _isExpanded;
    private int _level;

    public string Name
    {
        get => _name;
        set { if (_name != value) { _name = value; OnPropertyChanged(); } }
    }
    public string Value
    {
        get => _value;
        set { if (_value != value) { _value = value; OnPropertyChanged(); } }
    }

    // Роль значения в цветовой схеме параметров (ParamPalette): число, текст
    // или имя константы. Строка цвет не выбирает — только заявляет роль, а
    // цвет приходит из единственной схемы.
    public ParamValueRole ValueRole { get; set; }

    // Кисть значения по роли. x:Bind берёт её один раз при создании контейнера;
    // смена темы меняет Color самой кисти, поэтому строка перекрашивается без
    // пересборки.
    public SolidColorBrush ValueBrush => ParamPalette.Brush(ValueRole);
    // Чередование фона таблицы «Параметры API» по видимому порядку строк.
    public bool IsAltRow
    {
        get => _isAltRow;
        set { if (_isAltRow != value) { _isAltRow = value; OnPropertyChanged(); } }
    }

    // Значение аргумента ДО вызова оригинала (формат трассы v6). Показывается
    // только когда оно отличается от значения после вызова: строка остаётся
    // одной колонкой, «было» — это приписка справа.
    private string _wasText = "";
    public string WasText
    {
        get => _wasText;
        set { if (_wasText != value) { _wasText = value; OnPropertyChanged(); OnPropertyChanged(nameof(WasVisibility)); } }
    }
    public Visibility WasVisibility => string.IsNullOrEmpty(WasText) ? Visibility.Collapsed : Visibility.Visible;

    public List<CallParamRow> Children { get; } = [];
    public bool HasChildren => Children.Count > 0;

    public bool IsExpanded
    {
        get => _isExpanded;
        set { if (_isExpanded != value) { _isExpanded = value; OnPropertyChanged(); OnPropertyChanged(nameof(ExpanderGlyph)); } }
    }

    // Глубина в развёрнутой проекции: смещает шеврон и имя в карточке.
    public int Level
    {
        get => _level;
        set
        {
            if (_level == value) return;
            _level = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(NameMargin));
            OnPropertyChanged(nameof(ValueTextMargin));
        }
    }

    public string ExpanderGlyph => IsExpanded ? "▾" : "▸";
    public Visibility ExpanderVisibility => HasChildren ? Visibility.Visible : Visibility.Collapsed;
    // Шеврон разворота живёт в колонке параметра; имя сдвигает только глубина.
    public Thickness NameMargin => new(8 + Level * 16, 0, 0, 0);

    // Левый отступ текста значения: базовый слот шеврона (24 — как кнопка
    // шеврона в дереве трассы, строки с шевроном и без него начинают значение
    // с одной вертикали) плюс симметричный первой колонке (NameMargin =
    // 8 + Level*16) дополнительный отступ за глубину: дочерние строки
    // сдвигают значение вправо на 16 за каждый уровень.
    public const double ValueIndent = 24;
    public Thickness ValueTextMargin => new(ValueIndent + Level * 16, 0, 0, 0);

    // Анимация разворота строки карточки — как у дерева трассы:
    // смещение/прозрачность на время анимации, затем сброс в 0/1.
    private double _animationOffsetY;
    public double AnimationOffsetY
    {
        get => _animationOffsetY;
        set { if (_animationOffsetY != value) { _animationOffsetY = value; OnPropertyChanged(); } }
    }
    private double _animationOpacity = 1;
    public double AnimationOpacity
    {
        get => _animationOpacity;
        set { if (_animationOpacity != value) { _animationOpacity = value; OnPropertyChanged(); } }
    }

    // Цветовой параметр (COLORREF): карточка показывает образец с бордюром.
    // Кисть создаётся лениво при чтении; фоновый поиск свойство не трогает.
    public uint? ColorRef { get; set; }
    public bool HasColorSwatch => ColorRef is not null;
    public Visibility SwatchVisibility => HasColorSwatch ? Visibility.Visible : Visibility.Collapsed;
    public Brush? SwatchBrush => ColorRef is { } color
        ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, (byte)color, (byte)(color >> 8), (byte)(color >> 16)))
        : null;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

// Одна строка визуального API-дерева. Children — сырая иерархия, а
// видимую проекцию держит TraceVisibleRowList: ListView показывает только
// раскрытые ветви и не создаёт заново контейнеры остальных строк
// при expand/collapse.
public sealed class TraceLogRowViewModel : INotifyPropertyChanged
{
    public const double RowHeight = 28;

    public TraceLogNode Node { get; set; } = null!;
    public TraceRawEntry Raw => Node.Entry;
    private int _number;
    public int Number
    {
        get => _number;
        set { if (_number != value) { _number = value; OnPropertyChanged(); } }
    }
    public string TimeText { get; set; } = "";
    internal TraceLogTimeAnchor TimeAnchor { get; set; } = null!;
    public string Module { get; set; } = "";
    public string ApiText { get; set; } = "";
    // Части ApiText для Runs в шаблоне строки: текст API — отдельным
    // (окрашенным) куском между префиксом и хвостом строки вызова.
    public string ApiPrefix { get; set; } = "";
    public string ApiTextBody { get; set; } = "";
    public string ApiSuffix { get; set; } = "";
    // Цвет текстового значения в строке трассы: та же роль Text, что и в
    // таблице параметров, — список и карточка красятся одной схемой.
    public SolidColorBrush TextBodyBrush => ParamPalette.Brush(ParamValueRole.Text);
    // Ширина заливок строки: ширина всего содержимого потока
    // (thread.ContentWidth, уже с запасом под вертикальную полосу),
    // чтобы фон доходил до правого края списка на любой прокрутке.
    private double _fillWidth;
    public double FillWidth
    {
        get => _fillWidth;
        set { if (_fillWidth != value) { _fillWidth = value; OnPropertyChanged(); } }
    }
    private double _contentWidth;
    public double ContentWidth
    {
        get => _contentWidth;
        set { if (_contentWidth != value) { _contentWidth = value; OnPropertyChanged(); } }
    }
    public int Level { get; set; }
    // A closer is the last child of its opener. Align its API text with the
    // opener instead of adding one more child indentation level. Unmatched
    // root closers must not produce a negative indentation.
    public int IndentLevel => Node.IsCloser ? Math.Max(0, Level - 1) : Level;
    // One guide column per visible API-tree level; the expander has its own slot.
    // 24 px makes deep API nesting visible without changing the header columns.
    public const double IndentStep = 24;
    public double IndentWidth => IndentLevel * IndentStep;
    public GridLength IndentGridLength => new GridLength(IndentWidth);
    // Stripe parity describes the visible projection, not the capture
    // number. Number is the logical pre-order ordinal (parent before
    // descendants) and is never used for striping.
    private bool _isAltRow;
    public bool IsAltRow
    {
        get => _isAltRow;
        set { if (_isAltRow != value) { _isAltRow = value; OnPropertyChanged(); } }
    }
    public bool IsCloser => Node.IsCloser;
    public bool IsNotCloser => !Node.IsCloser;
    public bool HasChildren => Node.HasChildren;
    public bool IsExpanded => Node.Expanded;
    public bool ShowExpander => Node.HasChildren;
    public string ExpanderGlyph => Node.Expanded ? "▾" : "▸";
    // The closer's immediate-parent guide moves into the common expander slot
    // when its indentation is reduced. Root unmatched closers have no parent.
    public bool ShowCloserParentGuide => Node.IsCloser && Level > 0;
    // Нижний сегмент собственной вертикали родителя. Он соединяется expander
    // с первым ребёнком и поэтому необходим и на вложенных (Level > 0) узлах.
    public bool ShowParentStart => Node.HasChildren && Node.Expanded;
    public bool IsAnomalous => Node.IsAnomalous;
    public Visibility AnomalyVisibility => Node.IsAnomalous ? Visibility.Visible : Visibility.Collapsed;
    private string _anomalyText = "";
    public string AnomalyText
    {
        get => _anomalyText;
        set { if (_anomalyText != value) { _anomalyText = value; OnPropertyChanged(); } }
    }
    public TraceSessionKind SessionKind { get; set; }
    // One translucent fill per session kind: Paint (BeginPaint) blue,
    // GetDC/GetDCEx magenta-rose, CompatDC amber. Green is deliberately not
    // used, and the magenta-rose hue differs from the violet selected-row
    // border below so a session fill cannot be mistaken for selection.
    public SolidColorBrush RowBackground => SessionKind switch
    {
        TraceSessionKind.Paint => new SolidColorBrush(Windows.UI.Color.FromArgb(38, 45, 110, 190)),
        TraceSessionKind.GetDc => new SolidColorBrush(Windows.UI.Color.FromArgb(38, 190, 70, 150)),
        TraceSessionKind.CompatDc => new SolidColorBrush(Windows.UI.Color.FromArgb(38, 190, 150, 40)),
        _ => new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
    };
    // Additional selected-row border, using the same brush as WindowTreeView.
    // This is deliberately independent of RowBackground and IsAltRow: selecting
    // a row must not erase its session color or visible stripe parity.
    private Brush _highlightBrush = WindowNode.NoHighlightBrush;
    public Brush HighlightBrush
    {
        get => _highlightBrush;
        set
        {
            if (ReferenceEquals(_highlightBrush, value))
                return;
            _highlightBrush = value;
            OnPropertyChanged();
        }
    }
    // Линии связи предков. ShowVertical — сплошная линия предка; последняя
    // ячейка — elbow immediate parent с верхним/нижним сегментами.
    // Вычисляются лениво при первой привязке (только реализованные строки):
    // построение всех ячеек заранее стоит O(depth) на строку и вешает
    // проекцию на глубоких цепочках. Набор ячеек структурный (порядок
    // сиблингов не меняется при expand/collapse), поэтому кэш стабилен.
    private IReadOnlyList<TraceLogGuideCell>? _guides;
    public IReadOnlyList<TraceLogGuideCell> Guides => _guides ??= BuildGuideCells();

    private List<TraceLogGuideCell> BuildGuideCells()
    {
        var isLast = IsLastAmongSiblings();
        // isLast-флаги пути от строки вверх до корня; downs.Count == Level.
        var downs = new List<bool>();
        for (var current = this; current.Parent is not null; current = current.Parent)
            downs.Add(current.Parent.Children[^1] == current);
        var depth = downs.Count;
        // continues[i] = base || OR(ancestors[i..]) — те же правила, что были
        // в BuildTraceLogRow: ancestors[i] (ребёнок уровня i — НЕ последний)
        // равен !downs[depth-1-i].
        var continuesBase = HasChildren || !isLast;
        var cells = new List<TraceLogGuideCell>(depth);
        var suffixOr = new bool[depth];
        var or = false;
        for (var i = depth - 1; i >= 0; --i)
        {
            or |= !downs[depth - 1 - i];
            suffixOr[i] = continuesBase || or;
        }
        for (var i = 0; i < depth; ++i)
        {
            var immediateParent = i == depth - 1;
            // Keep the existing continuation rules for higher ancestor columns.
            // The immediate-parent column is different: its vertical ends at
            // this row's elbow when this is the last child. In particular, an
            // ancestor's later sibling must not add a bottom segment to EndPaint
            // (or to any other last child).
            var continues = suffixOr[i];
            cells.Add(new TraceLogGuideCell
            {
                ShowVertical = !immediateParent && continues,
                ShowTopVertical = immediateParent || !continues,
                // A last child has only the top half and the elbow. Its own
                // children use ShowParentStart in the separate expander slot.
                ShowBottomVertical = immediateParent && !isLast,
                ShowElbow = immediateParent,
            });
        }
        // The closer's own parent column is represented by the expander
        // slot. Keep only the opener's ancestor guides here; the row
        // template draws the immediate-parent elbow in that slot.
        if (Node.IsCloser && cells.Count > 0)
            cells.RemoveAt(cells.Count - 1);
        return cells;
    }

    // Последний ли среди сиблингов: для корней — среди RootRows владельца.
    private bool IsLastAmongSiblings() =>
        Parent is null
            ? Owner is null || Owner.RootRows[^1] == this
            : Parent.Children[^1] == this;
    public ObservableCollection<TraceLogRowViewModel> Children { get; } = [];
    // Родитель в сырой иерархии (null у корней): для раскрытия предков при поиске.
    internal TraceLogRowViewModel? Parent { get; set; }
    internal TraceThreadLogViewModel? Owner { get; set; }

    // These two properties are changed only for rows affected by a branch
    // transition. The row container and the rest of the list stay in place.
    private double _animationOffsetY;
    public double AnimationOffsetY
    {
        get => _animationOffsetY;
        set { if (_animationOffsetY != value) { _animationOffsetY = value; OnPropertyChanged(); } }
    }
    private double _animationOpacity = 1;
    public double AnimationOpacity
    {
        get => _animationOpacity;
        set { if (_animationOpacity != value) { _animationOpacity = value; OnPropertyChanged(); } }
    }

    public void NotifyExpansionChanged()
    {
        OnPropertyChanged(nameof(IsExpanded));
        OnPropertyChanged(nameof(ExpanderGlyph));
        OnPropertyChanged(nameof(ShowParentStart));
    }

    // Ширины настраиваемых колонок (таскаются за разделитель в заголовке).
    private GridLength _numberWidth = new(44);
    private GridLength _timeWidth = new(92);
    private GridLength _moduleWidth = new(132);

    public GridLength NumberWidth
    {
        get => _numberWidth;
        set { if (_numberWidth != value) { _numberWidth = value; OnPropertyChanged(); } }
    }

    public GridLength TimeWidth
    {
        get => _timeWidth;
        set { if (_timeWidth != value) { _timeWidth = value; OnPropertyChanged(); } }
    }

    public GridLength ModuleWidth
    {
        get => _moduleWidth;
        set { if (_moduleWidth != value) { _moduleWidth = value; OnPropertyChanged(); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

// Отдельное API-дерево и его строки для одного потока.
// Roots не смешиваются между вкладками: даже одинаковый HDC в разных
// потоках образует разные session contexts. Rows содержит все модели (в том
// числе скрытые закрытыми ветвями), поэтому ширины и localization применяются
// без пересоздания контейнеров; RootRows — корни видимой проекции.
public sealed class TraceThreadLogViewModel : INotifyPropertyChanged
{
    private string _header = "";
    public uint ThreadId { get; set; }

    // Вкладка дерева повторяет вкладку плоского списка: буква потока и число
    // строк трассы вместо ThreadId; он же — в тултипе.
    private string _tabLabel = "";
    public string TabLabel
    {
        get => _tabLabel;
        set { if (_tabLabel != value) { _tabLabel = value; OnPropertyChanged(); } }
    }

    private int _lineCount;
    public int LineCount
    {
        get => _lineCount;
        set
        {
            if (_lineCount == value)
                return;
            _lineCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(LineCountText));
        }
    }

    public string LineCountText => TraceThreadTabStyle.LinesText(_lineCount);

    // Смена языка: подпись вкладки перечитывает ресурс.
    public void RefreshTabCaption() => OnPropertyChanged(nameof(LineCountText));

    // Язычок не подкрашен, пока поток один: кисть выдаёт окно со своего
    // потока (TraceThreadTabStyle объектов XAML не создаёт). Модель строится
    // и на потоке пула, поэтому здесь не может быть кистей по умолчанию.
    private Brush? _tabTint;
    public Brush? TabTint
    {
        get => _tabTint;
        set { if (!ReferenceEquals(_tabTint, value)) { _tabTint = value; OnPropertyChanged(); } }
    }

    private string _tabTooltip = "";
    public string TabTooltip
    {
        get => _tabTooltip;
        set { if (_tabTooltip != value) { _tabTooltip = value; OnPropertyChanged(); } }
    }

    public string Header
    {
        get => _header;
        set { if (_header != value) { _header = value; OnPropertyChanged(); } }
    }

    // Закрытие вкладки потока (кнопка на вкладке) — выключено во время записи.
    private bool _canClose = true;
    public bool CanClose
    {
        get => _canClose;
        set { if (_canClose != value) { _canClose = value; OnPropertyChanged(); } }
    }

    public List<TraceLogNode> Roots { get; } = [];
    public ObservableCollection<TraceLogRowViewModel> RootRows { get; } = [];
    public ObservableCollection<TraceLogRowViewModel> Rows { get; } = [];
    // Видимые строки дерева (см. TraceVisibleRows): источник для виртуализированного списка.
    public TraceVisibleRowList VisibleRows { get; } = new();
    // Строки по сырому индексу записи (см. TraceVisibleRows.BuildRawIndex):
    // перенос выбора между плоским видом и деревом. Plain data, не для биндинга.
    public TraceLogRowViewModel?[] RowByRawIndex { get; set; } = [];
    private double _contentWidth;
    public double ContentWidth
    {
        get => _contentWidth;
        set { if (_contentWidth != value) { _contentWidth = value; OnPropertyChanged(); } }
    }
    // Фактическая ширина вьюпорта дерева этого потока (приходит из
    // SizeChanged дерева): заливки строк не уже её, иначе при широкой
    // колонке студии фон обрывается справа, а не следует за шириной.
    public double ViewportWidth { get; set; }
    // Запас под вертикальную полосу в оверлейном режиме (= её ширина):
    // включается один раз в требуемую ширину строк, чтобы текст у
    // правого края прокрутки останавливался перед полосой.
    private double _rightPaddingWidth;
    public double RightPaddingWidth
    {
        get => _rightPaddingWidth;
        set { if (_rightPaddingWidth != value) { _rightPaddingWidth = value; OnPropertyChanged(); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class TraceLogGuideCell
{
    public bool ShowVertical { get; set; }
    public bool ShowTopVertical { get; set; }
    public bool ShowBottomVertical { get; set; }
    public bool ShowElbow { get; set; }
}

public sealed class TraceEventViewModel : INotifyPropertyChanged
{
    private bool _selected;
    private bool _alphaText;
    private string? _mode;

    public string Api { get; set; } = "";
    public string Caller { get; set; } = "";
    public int Count { get; set; }
    public string Sample { get; set; } = "";

    // Режимы фона (BWM): заливать чёрным / тем же цветом с альфой.
    public IReadOnlyList<string> BackgroundModes { get; } = ["black", "opaqueBrush"];

    public string? Mode
    {
        get => _mode;
        set
        {
            if (_mode == value)
                return;
            _mode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Detail));
            NotifyEdited();
        }
    }

    // Заголовок paint-сессии в списке (не строка вызова): группировка зеркалит
    // платформенный PaintDispatcher (сессия BeginPaint/GetDC -> хуки -> тела).
    public bool IsSessionHeader { get; set; }
    public string HeaderText { get; set; } = "";

    // Источник сессии заголовка: false — BeginPaint, true — GetDC.
    // HasSessionSource=false у probe-группы (сессий там нет — фильтр не применяется).
    public bool SessionFromGetDc { get; set; }
    public bool SessionFromCompatDc { get; set; }
    public bool HasSessionSource { get; set; }

    // Цвет первого вызова группы (сессионная трасса, поле color записи):
    // для фоновых API — цвет заливаемого квадрата/фигуры.
    public uint ColorValue { get; set; }
    public bool HasColor => ColorValue != 0;
    public Brush? SwatchBrush => HasColor
        ? new SolidColorBrush(Windows.UI.Color.FromArgb(255,
            (byte)ColorValue, (byte)(ColorValue >> 8), (byte)(ColorValue >> 16)))
        : null;

    public string RoleText => IsSessionHeader
        ? ""
        : StudioResources.Get(IsBackground ? "Trace_RoleBackground" : "Trace_RoleText");

    public bool SupportsAlphaText => GlassPatchCatalog.FindHook(Api)?.Kind == "text";
    public bool ShowAlphaToggle => !IsSessionHeader && Supported && !IsBackground && SupportsAlphaText;

    public bool AlphaText
    {
        get => _alphaText;
        set
        {
            if (_alphaText == value)
                return;
            _alphaText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Detail));
            OnPropertyChanged(nameof(ShowConditionsEditor));
            OnPropertyChanged(nameof(CondEditorVisibility));
            NotifyEdited();
        }
    }

    // --- Инструменты условий перехвата (действуют при alphaText) ---
    // Условия собирает пользователь по трассе: флаги первого вызова
    // развёрнуты в Detail именами, редактор ставит forbid/require по имени.
    private int _forbidIndex;
    private int _requireIndex;
    private int _fillIndex;
    private string _clipDxText = "";
    private string _clipDyText = "";
    private bool _glyphWindowText;
    private string _themePartText = "";
    private string _themeStateText = "";

    // Флаги первого вызова группы (opt у ExtTextOutW, fmt у DrawText*).
    public uint FlagsValue { get; set; }

    // Колбэк студии: любое редактирование строки обновляет превью документа.
    // (Классические события контролов внутри DataTemplate не используем.)
    public Action? Edited { get; set; }

    private void NotifyEdited() => Edited?.Invoke();

    private bool SetScalar<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(name);
        OnPropertyChanged(nameof(Detail));
        NotifyEdited();
        return true;
    }

    public IReadOnlyList<string> FlagNames => new[] { StudioResources.Get("Trace_CondNone") }
        .Concat(GlassPatchCatalog.FlagsFor(Api).Select(f => f.Name)).ToList();

    public IReadOnlyList<string> FillNames =>
        [StudioResources.Get("Trace_CondNone"), "blackness", "highlight"];

    public bool ShowConditionsEditor => ShowAlphaToggle && AlphaText;

    public bool ShowGlyphToggle => string.Equals(Api, "gdi32!ExtTextOutW", StringComparison.OrdinalIgnoreCase);

    public bool ShowThemePartState => string.Equals(Api, "uxtheme!DrawThemeTextEx", StringComparison.OrdinalIgnoreCase);

    // Visibility для шаблона без конвертеров: x:Bind Converter={StaticResource}
    // в DataTemplate на Window-хосте генератор WinUI превращает в каст хоста
    // к FrameworkElement (CS1503) — прямых Visibility-свойств там достаточно.
    public Visibility HeaderVisibility => IsSessionHeader ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EventVisibility => IsSessionHeader ? Visibility.Collapsed : Visibility.Visible;
    public Visibility SwatchVisibility => HasColor ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ModeVisibility => IsBackground ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AlphaVisibility => ShowAlphaToggle ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CondEditorVisibility => ShowConditionsEditor ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GlyphVisibility => ShowGlyphToggle ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ThemePartVisibility => ShowThemePartState ? Visibility.Visible : Visibility.Collapsed;

    public string CondForbidLabel => StudioResources.Get("Trace_CondForbid");
    public string CondRequireLabel => StudioResources.Get("Trace_CondRequire");
    public string CondFillLabel => StudioResources.Get("Trace_CondFill");
    public string CondClipLabel => StudioResources.Get("Trace_CondClip");
    public string CondGlyphLabel => StudioResources.Get("Trace_CondGlyph");
    public string CondPartLabel => StudioResources.Get("Trace_CondPart");
    public string CondStateLabel => StudioResources.Get("Trace_CondState");

    public int ForbidIndex { get => _forbidIndex; set => SetScalar(ref _forbidIndex, value, nameof(ForbidIndex)); }
    public int RequireIndex { get => _requireIndex; set => SetScalar(ref _requireIndex, value, nameof(RequireIndex)); }
    public int FillIndex { get => _fillIndex; set => SetScalar(ref _fillIndex, value, nameof(FillIndex)); }
    public string ClipDxText { get => _clipDxText; set => SetScalar(ref _clipDxText, value, nameof(ClipDxText)); }
    public string ClipDyText { get => _clipDyText; set => SetScalar(ref _clipDyText, value, nameof(ClipDyText)); }
    public bool GlyphWindowText { get => _glyphWindowText; set => SetScalar(ref _glyphWindowText, value, nameof(GlyphWindowText)); }
    public string ThemePartText { get => _themePartText; set => SetScalar(ref _themePartText, value, nameof(ThemePartText)); }
    public string ThemeStateText { get => _themeStateText; set => SetScalar(ref _themeStateText, value, nameof(ThemeStateText)); }

    private uint FlagValueAt(int index)
    {
        var flags = GlassPatchCatalog.FlagsFor(Api);
        return index >= 1 && index <= flags.Count ? flags[index - 1].Value : 0;
    }

    private int FlagIndexOf(uint value)
    {
        var flags = GlassPatchCatalog.FlagsFor(Api);
        for (var i = 0; i < flags.Count; i++)
        {
            if (flags[i].Value == value)
                return i + 1;
        }
        return 0;
    }

    private static int ParseClip(string text) =>
        int.TryParse(text, out var v) ? Math.Clamp(v, -64, 64) : 0;

    private static int? ParseNullableInt(string text) =>
        int.TryParse(text, out var v) ? v : null;

    // Скалярные поля редактора -> условия документа (null = все по умолчанию).
    public GlassPatchHookConditions? BuildConditions()
    {
        var forbid = FlagValueAt(ForbidIndex);
        var require = FlagValueAt(RequireIndex);
        var fill = FillIndex == 1 ? "blackness" : FillIndex == 2 ? "highlight" : null;
        var dx = ParseClip(ClipDxText);
        var dy = ParseClip(ClipDyText);
        var part = ParseNullableInt(ThemePartText);
        var state = ParseNullableInt(ThemeStateText);
        var glyph = ShowGlyphToggle && GlyphWindowText;
        if (forbid == 0 && require == 0 && fill is null && dx == 0 && dy == 0 &&
            !glyph && part is null && state is null)
            return null;
        return new GlassPatchHookConditions
        {
            ForbidFlag = forbid == 0 ? null : (int)forbid,
            RequireFlag = require == 0 ? null : (int)require,
            OpaqueFill = fill,
            ClipOffset = dx == 0 && dy == 0 ? null : [dx, dy],
            GlyphIndexUseWindowText = glyph ? true : null,
            ThemePart = part,
            ThemeState = state,
        };
    }

    // Условия сохранённого правила -> поля редактора.
    public void LoadConditions(GlassPatchHookConditions? c)
    {
        ForbidIndex = c?.ForbidFlag is { } f ? FlagIndexOf((uint)f) : 0;
        RequireIndex = c?.RequireFlag is { } r ? FlagIndexOf((uint)r) : 0;
        FillIndex = c?.OpaqueFill == "blackness" ? 1 : c?.OpaqueFill == "highlight" ? 2 : 0;
        ClipDxText = c?.ClipOffset is { Length: 2 } o && o[0] != 0 ? o[0].ToString() : "";
        ClipDyText = c?.ClipOffset is { Length: 2 } o2 && o2[1] != 0 ? o2[1].ToString() : "";
        GlyphWindowText = c?.GlyphIndexUseWindowText == true;
        ThemePartText = c?.ThemePart?.ToString() ?? "";
        ThemeStateText = c?.ThemeState?.ToString() ?? "";
    }
    public bool Supported { get; set; } = true;
    public bool HandledByPlatform { get; set; }
    public bool IsService { get; set; }

    // Первый rect вызова (этап 3, сессионная трасса): клиентские координаты цели.
    public int? RectLeft { get; set; }
    public int? RectTop { get; set; }
    public int? RectRight { get; set; }
    public int? RectBottom { get; set; }
    public bool HasRect => RectLeft is not null && RectRight is not null;

    // Строку можно выбрать в ручное правило только с настоящим вызывателем:
    // пустой Caller (модуль не разрезолвился) в правило попадать не должен.
    public bool CanSelect { get; set; } = true;

    public bool Selectable => Supported && CanSelect;

    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected == value)
                return;
            _selected = value;
            OnPropertyChanged();
            NotifyEdited();
        }
    }

    public bool IsBackground => GlassPatchCatalog.FindHook(Api)?.Kind == "fill";

    public string Detail
    {
        get
        {
            if (IsSessionHeader)
                return HeaderText;
            var text = IsBackground
                ? $"{Caller} ×{Count} [{Mode ?? "black"}] · {Sample}"
                : $"{Caller} ×{Count} · {Sample}";
            if (!IsBackground && FlagsValue != 0)
            {
                var decoded = GlassPatchCatalog.DecodeFlags(Api, FlagsValue);
                var kind = string.Equals(Api, "gdi32!ExtTextOutW", StringComparison.OrdinalIgnoreCase)
                    ? "opt" : "fmt";
                text += $" {kind}=0x{FlagsValue:X}" + (decoded.Length > 0 ? $" {decoded}" : "");
            }
            if (!IsBackground && AlphaText)
            {
                text += " [alphaText]";
                if (BuildConditions() is { } c)
                {
                    var parts = new List<string>();
                    if (c.ForbidFlag is { } ff && ff != 0)
                        parts.Add($"forbid=0x{ff:X}");
                    if (c.RequireFlag is { } rf && rf != 0)
                        parts.Add($"require=0x{rf:X}");
                    if (!string.IsNullOrWhiteSpace(c.OpaqueFill))
                        parts.Add($"fill={c.OpaqueFill}");
                    if (c.ClipOffset is { Length: 2 } o)
                        parts.Add($"clip=[{o[0]},{o[1]}]");
                    if (c.GlyphIndexUseWindowText == true)
                        parts.Add("glyph=windowText");
                    if (parts.Count > 0)
                        text += " " + string.Join(" ", parts);
                }
            }
            if (HandledByPlatform)
                text += StudioResources.Get("Trace_HandledSuffix");
            if (!CanSelect)
                text += StudioResources.Get("Trace_NoCallerSuffix");
            if (!Supported)
                text += StudioResources.Get("Trace_UnsupportedSuffix");
            else if (IsService)
                text += StudioResources.Get("Trace_ServiceSuffix");
            return text;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

// Raw — сырые записи кольца (нижний «Снимок трассы»); null при неудаче.
public sealed record TraceResult(bool Ok, string Error, IReadOnlyList<TraceEventInfo> Events,
    IReadOnlyList<TraceRawEntry>? Raw = null, bool CleanupDetached = false);

// Зонд (этап 5, D7): встроенный ApiProbe в GlassCore. Старый агент
// GlassUIStudio.Probe.dll удалён без фолбэка. При незапущенной платформе:
// маркер Local\GlassCore.ProbeOnly.<pid> -> LoadLibrary(GlassCore) ->
// GlassCore_ProbeOnlyInit -> ApiProbe пишет в кольцо GlassPatchSession ->
// перерисовка -> снапшот -> анализ/UI; Stop/Unload после снапшота —
// фоновая задача под _gate. При запущенной платформе путь —
// сессионный (MainWindow.RunSessionTraceAsync), здесь не вызываем.
public sealed class ProbeTraceClient : IAsyncDisposable
{
    private const uint PROCESS_CREATE_THREAD = 0x0002;
    private const uint PROCESS_VM_OPERATION = 0x0008;
    private const uint PROCESS_VM_WRITE = 0x0020;
    private const uint PROCESS_VM_READ = 0x0010;
    private const uint PROCESS_QUERY_INFORMATION = 0x0400;
    private const uint MEM_COMMIT = 0x1000;
    private const uint MEM_RESERVE = 0x2000;
    private const uint MEM_RELEASE = 0x8000;
    private const uint PAGE_READWRITE = 0x04;
    private const uint WAIT_OBJECT_0 = 0;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr process, IntPtr address, UIntPtr size, uint type, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(IntPtr process, IntPtr address, UIntPtr size, uint freeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr process, IntPtr address, byte[] buffer, UIntPtr size, out UIntPtr written);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateRemoteThread(IntPtr process, IntPtr attributes, UIntPtr stackSize,
        IntPtr startAddress, IntPtr parameter, uint flags, out uint threadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeThread(IntPtr thread, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string? name);

    [DllImport("kernel32.dll", EntryPoint = "GetProcAddress", CharSet = CharSet.Ansi,
        ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);


    // «Выгружать зонд после трассировки»: после ProbeStop снять
    // GlassCore.dll из процесса (только при незапущенной платформе).
    public bool UnloadAfterTrace { get; set; } = true;

    // Блокировка физического движения мыши на время активации зонда и
    // сбора при любом режиме (ProbeService LL-хук): ставит
    // ProbeTraceClient в начале TraceCore, снимает после снапшота
    // трассы — параллельно с активацией окна студии и до разбора.
    public Action<bool>? MouseMoveBlockChanged { get; set; }

    private readonly SemaphoreSlim _gate = new(1, 1);
    // Последний pid, в который мог остаться загруженный GlassCore.dll
    // (если выгрузка после ProbeStop не удалась) — для повторной попытки
    // при DisposeAsync. 0 — зондов нет.
    private uint _lastProbePid;

    // ── Ручной (Custom) режим ────────────────────────────────────────────────
    // Зонд ставится один раз и живёт до явной деактивации: детуры остаются
    // висеть, запись включается/выключается флагом traceEnabled в секции.
    // Одноразовый TraceAsync при активном custom-зонде запрещён, чтобы не
    // инжектить поверх уже установленного зонда.
    private readonly SemaphoreSlim _customGate = new(1, 1);
    private PatchSessionClient? _customSession;
    private IntPtr _customMarker;
    private IntPtr _customRemoteBase;
    private string? _customCorePath;
    private uint _customPid;
    private bool _customActive;

    public bool IsCustomActive => _customActive;
    // Сессия ручного зонда для живого читателя кольца (владелец — этот клиент).
    public PatchSessionClient? CustomSession => _customActive ? _customSession : null;
    public uint CustomPid => _customPid;
    public bool HasCustomSession => _customSession is not null;

    // Поколение последнего захвата, реально прошедшего под _gate.
    // Фоновая остановка зонда после снапшота сверяет курсоры кольца;
    // исправление публикуется, только пока его поколение актуально.
    private long _traceGeneration;
    public long CurrentTraceGeneration => Interlocked.Read(ref _traceGeneration);

    // Поднимается на рабочем потоке, когда пост-стоп проверка нашла в
    // кольце запись, дописанную после уже отданного в UI снапшота.
    // Нагрузка — свежий анализ исправленного снапшота; подписчик сам
    // маршалит вызов на UI-поток.
    public event Action<long, TraceAnalysisResult>? TraceCorrected;

    // Поднимается на рабочем потоке в конце окна сбора, сразу после
    // выключения записи и до снапшота кольца/разбора: подписчик выводит
    // окно студии в foreground штатными средствами на этом же рабочем
    // потоке — раньше стабильного ожидания, снапшота и разморозки мыши.
    // UI-поток в этот момент занят продолжением работы и активацию
    // не блокирует.
    public event Action? TraceSnapshotReady;

    // Нужна ли выгрузка зонда при закрытии студии: последний зонд ещё
    // загружен в цель и платформа (владелец того же образа GlassCore.dll)
    // не запущена — иначе выгрузка мгновенна и шторка не нужна.
    public bool HasProbeLoaded =>
        _lastProbePid != 0 && !PlatformLauncher.HasControlWindow(_lastProbePid);

    public async Task<TraceResult> TraceAsync(uint pid, string arch, IntPtr hwnd, int durationMs = 3000,
        IReadOnlyList<uint>? apiFilter = null, CancellationToken ct = default, IProgress<double>? progress = null,
        TraceStimulusMode stimulus = TraceStimulusMode.Default)
    {
        if (!string.Equals(arch, PatchPaths.Arch, StringComparison.OrdinalIgnoreCase))
            return new TraceResult(false,
                $"architecture mismatch: studio {PatchPaths.Arch} cannot trace {arch} target", []);
        // Ручной зонд уже установлен: одноразовый снимок поверх него запрещён
        // (повторный инжект/фильтр/attach ломает активную live-сессию).
        if (_customActive)
            return new TraceResult(false, "custom probe is active; deactivate it before a snapshot trace", []);
        // null means "all APIs" for callers that do not use the tree. An
        // explicitly empty tree selection is not the same thing: native
        // ProbeApiFilter.count == 0 means all, so reject it instead of
        // silently enabling every detour.
        if (apiFilter is { Count: 0 })
            return new TraceResult(false, "no probe APIs selected; enable at least one API", []);
        // Только запущенная платформа (control-окно) запрещает зонд: GlassCore,
        // оставшаяся загруженной после прошлого probe-инжекта, безопасна —
        // ApiProbe::Start идемпотентен.
        if (PlatformLauncher.HasControlWindow(pid))
            return new TraceResult(false,
                "platform present (control window): use session trace", []);
        await _gate.WaitAsync(ct);
        TraceResult? result = null;
        try
        {
            result = await Task.Run(() => TraceCore(pid, hwnd, durationMs, apiFilter, ct, progress, stimulus), ct);
            return result;
        }
        catch (Exception ex)
        {
            App.LogCrash("ProbeTraceClient.TraceAsync", ex);
            StudioLog.Error($"probe trace failed pid={pid}: {ex}");
            return new TraceResult(false, ex.Message, []);
        }
        finally
        {
            // При CleanupDetached гейт освобождает фоновая задача жизненного
            // цикла зонда по завершении Stop/Unload: путь построения трассы
            // в UI её не ждёт, но следующий захват всё равно стартует только
            // после полной остановки предыдущего зонда.
            if (result?.CleanupDetached != true)
                _gate.Release();
        }
    }

    // GlassCore.dll в dev-выкладке лежит в родительском каталоге
    // (Build\\<arch>\\Debug\\GlassUIStudioUnpackaged\\ -> ..), как
    // и GlassCompat.dll в PlatformLauncher.ResolveCompatDll.
    private static string? FindCoreDll()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "GlassCore.dll"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "GlassCore.dll")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "GlassCore.dll")),
        };
        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private TraceResult TraceCore(uint pid, IntPtr hwnd, int durationMs, IReadOnlyList<uint>? apiFilter,
        CancellationToken ct, IProgress<double>? progress, TraceStimulusMode stimulus)
    {
        var generation = Interlocked.Increment(ref _traceGeneration);
        var stageTimer = Stopwatch.StartNew();
        progress?.Report(0.05);
        var corePath = FindCoreDll();
        if (corePath is null)
            return new TraceResult(false, "GlassCore.dll not found near studio", []);

        PatchSessionClient? session = null;
        IntPtr marker = IntPtr.Zero;
        IntPtr remoteBase = IntPtr.Zero;
        var moduleLoaded = false;
        var stopCompleted = false;
        var unloadCompleted = false;
        var mouseBlocked = false;

        string? StopProbe()
        {
            if (remoteBase == IntPtr.Zero)
                return "GlassCore module base is unavailable";
            var called = CallRemoteExport(pid, corePath, remoteBase, "GlassCore_ProbeStop", out var ok, out var error);
            if (!called)
                return error ?? "GlassCore_ProbeStop call failed";
            return ok ? null : $"GlassCore_ProbeStop returned failure ({error})";
        }

        try
        {
            // Блокировка движения — на время всей активации зонда (инжект,
            // фильтр, attach) и сбора при любом режиме стимула: физический
            // курсор уже уведён в LockAt; движение не должно завести цель в
            // hover/скролл-состояние посреди трассы. Снимается после окна
            // сбора; finally снимает и при ранних ошибках.
            MouseMoveBlockChanged?.Invoke(true);
            mouseBlocked = true;
            if (apiFilter is { Count: 0 })
                return new TraceResult(false, "no probe APIs selected; enable at least one API", []);

            session = new PatchSessionClient(pid);
            session.SetTraceTarget(hwnd);
            // Do not let an already loaded probe write into the new target's
            // ring while injection and filter setup are in progress.
            session.SetTraceEnabled(false);
            session.ResetTraceDbg();

            // Маркер «только зонд»: DllMain пропустит Engine.
            marker = NativeMethods.CreateFileMappingW(IntPtr.Zero, IntPtr.Zero,
                NativeMethods.PAGE_READWRITE, 0, 4, $"Local\\GlassCore.ProbeOnly.{pid}");
            if (marker == IntPtr.Zero)
                return new TraceResult(false, $"CreateFileMapping(ProbeOnly,{pid}) failed: {Marshal.GetLastWin32Error()}", []);

            // Свежий образ GlassCore (модуля в цели ещё нет) не может нести
            // установленный зонд: probe-only DllMain детуры не ставит.
            // Переиспользуемый образ (остался после прошлого захвата)
            // останавливаем ниже как раньше; его базу при этом знаем сразу
            // и не опрашиваем снимки модулей после инжекта.
            var preExistingBase = FindModuleBaseOnce(pid, "GlassCore.dll");
            var injectError = InjectDll(pid, corePath);
            if (injectError is not null)
                return new TraceResult(false, injectError, []);
            moduleLoaded = true;

            remoteBase = preExistingBase != IntPtr.Zero
                ? preExistingBase
                : WaitForModuleBase(pid, "GlassCore.dll", 5000);
            if (remoteBase == IntPtr.Zero)
                return new TraceResult(false, "GlassCore.dll did not load in target", []);
            StudioLog.Info($"probe stage=inject pid={pid} elapsedMs={stageTimer.ElapsedMilliseconds}");

            // A previous probe may still be installed on a reused GlassCore
            // image. Stop it before changing the filter; Start is idempotent
            // and would otherwise keep the old detour set. A freshly injected
            // image has nothing installed, so the remote stop round-trip
            // (export scan + remote thread + drain) is skipped entirely.
            if (preExistingBase != IntPtr.Zero)
            {
                var previousStopError = StopProbe();
                if (previousStopError is not null)
                    return new TraceResult(false, $"could not reset previous probe: {previousStopError}", []);
                StudioLog.Info($"probe stage=prevstop pid={pid} elapsedMs={stageTimer.ElapsedMilliseconds}");
            }

            // The filter is mandatory whenever the caller supplied one. A
            // failure must never fall back to tracing all detours.
            if (apiFilter is not null &&
                !SetRemoteApiFilter(pid, corePath, remoteBase, apiFilter, out var filterErr))
            {
                return new TraceResult(false, $"probe api filter failed: {filterErr}", []);
            }
            StudioLog.Info($"probe stage=filter pid={pid} elapsedMs={stageTimer.ElapsedMilliseconds}");

            if (!CallRemoteExport(pid, corePath, remoteBase, "GlassCore_ProbeOnlyInit", out var initOk, out var initErr))
                return new TraceResult(false, initErr ?? "GlassCore_ProbeOnlyInit call failed", []);
            if (!initOk)
                return new TraceResult(false, "GlassCore_ProbeOnlyInit returned failure", []);
            _lastProbePid = pid;
            StudioLog.Info($"probe stage=attach pid={pid} elapsedMs={stageTimer.ElapsedMilliseconds}");
            progress?.Report(0.20);

            // Reset only after the old probe is stopped and the new detours
            // are installed, then enable recording immediately before repaint.
            session.ResetTraceRing();
            session.SetTraceEnabled(true);

            IntPtr hoverHit = IntPtr.Zero;
            TraceStimulus.ScrollState? scrollSave = null;
            // Тип задан явно: условное выражение с null не должно зависеть
            // от вывода типа.
            StimulusTarget? hoverTarget = stimulus == TraceStimulusMode.Hover
                ? StimulusTarget.Read(hwnd)
                : null;
            if (stimulus == TraceStimulusMode.Hover)
            {
                // Уход (S3) — до settle: fade-out уходит в тишину, а не в трассу.
                HoverStimulus.Prepare(hoverTarget!);
                // Settle перед стимулом: анимация, уже идущая в цели
                // (fade-out после RestoreHover при LockAt, физический
                // ховер пользователя), должна завершиться до сброса
                // кольца, иначе её закрыватели CompatDC попадут в голову
                // трассы без открывателей.
                var settleStart = Environment.TickCount64;
                TraceStimulus.WaitForQuiet(() => session!.TraceCountRaw,
                    TraceStimulus.HoverSettleQuietMs, TraceStimulus.HoverSettleTimeoutMs, ct: ct);
                session.SetTraceEnabled(false);
                session.ResetTraceRing();
                session.ResetTraceDbg();
                session.SetTraceEnabled(true);
                StudioLog.Info($"probe stage=stimulus-hover-settle pid={pid} settleMs={Environment.TickCount64 - settleStart}");
            }
            switch (stimulus)
            {
                case TraceStimulusMode.Hover:
                {
                    // План по типу элемента: кнопка — центр, дерево — строка,
                    // список — пункт под заголовком, заголовок — пункт между
                    // разделителями (TraceStimulusPlan.md). Лестница проверяет,
                    // что точка дала записи, sweep — последний шаг.
                    var hover = HoverStimulus.Run(hoverTarget!, () => session!.TraceCountRaw, ct);
                    hoverHit = hover.Hit;
                    StudioLog.Info($"probe stage=stimulus-hover pid={pid} class={hoverTarget!.ClassName} " +
                                   $"type={hover.Class} strategy={hover.Kind} attempts={hover.Attempts} " +
                                   $"point=({hover.X},{hover.Y}) recs={hover.Records} sweep={(hover.Sweep ? 1 : 0)}" +
                                   (hover.Note.Length > 0 ? $" note={hover.Note}" : "") +
                                   $" hit=0x{hoverHit.ToInt64():X}");
                    // Стимула не было (композиция или пустой прямоугольник):
                    // откат на перерисовку, как в Default, — иначе трасса
                    // осталась бы пустой без объяснения.
                    if (hover.Kind == "none")
                    {
                        WindowProbe.Repaint(hwnd);
                        var hoverRoot = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
                        if (hoverRoot != IntPtr.Zero && hoverRoot != hwnd)
                            WindowProbe.Repaint(hoverRoot);
                    }
                    break;
                }
                case TraceStimulusMode.Select:
                    hoverHit = TraceStimulus.SendSelect(hwnd);
                    StudioLog.Info($"probe stage=stimulus-select pid={pid} hit=0x{hoverHit.ToInt64():X}");
                    break;
                case TraceStimulusMode.Scroll:
                    scrollSave = TraceStimulus.SendScroll(hwnd);
                    StudioLog.Info($"probe stage=stimulus-scroll pid={pid} saved={(scrollSave is null ? "none" : $"owner=0x{scrollSave.Owner.ToInt64():X} vert={scrollSave.VertPos} horz={scrollSave.HorzPos}")}");
                    break;
                default:
                    WindowProbe.Repaint(hwnd);
                    var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
                    if (root != IntPtr.Zero && root != hwnd)
                        WindowProbe.Repaint(root);
                    break;
            }

            // Адаптивное окно сбора: перерисовка обычно завершается за
            // сотни миллисекунд, и ждать весь duration впустую — секунды
            // на каждый захват. Собираем минимум collectionMinimumMs;
            // после этого завершаем, когда записи перестали появляться
            // (тишина collectionQuietMs) и хоть что-то уже записалось.
            // durationMs остаётся жёстким потолком для целей, которые
            // рисуют поздно или непрерывно: анимация не даёт тишины и
            // дождётся потолка. Repaint асинхронна (без UPDATENOW) —
            // медленный paint цели просто сдвигает первую запись,
            // условие тишины считается от неё.
            progress?.Report(0.35);
            const int collectionMinimumMs = 500;
            const int collectionQuietMs = 250;
            // Hover: окно должно покрыть fade-анимацию элемента целиком
            // (см. TraceStimulus.Hover*): минимум длиннее анимации,
            // тишина — длиннее паузы между её кадрами; иначе запись
            // оборвётся посреди анимации (открыватели CompatDC без
            // закрывателей). durationMs остаётся жёстким потолком.
            var effectiveMinimumMs = stimulus == TraceStimulusMode.Hover
                ? TraceStimulus.HoverMinimumMs : collectionMinimumMs;
            var effectiveQuietMs = stimulus == TraceStimulusMode.Hover
                ? TraceStimulus.HoverQuietMs : collectionQuietMs;
            var hardDeadline = Environment.TickCount64 + Math.Max(effectiveMinimumMs, durationMs);
            var collectionStart = Environment.TickCount64;
            var recordedCount = session.TraceCountRaw;
            var lastRecordChange = collectionStart;
            while (Environment.TickCount64 < hardDeadline)
            {
                ct.ThrowIfCancellationRequested();
                Thread.Sleep(50);
                var now = Environment.TickCount64;
                var count = session.TraceCountRaw;
                if (count != recordedCount)
                {
                    recordedCount = count;
                    lastRecordChange = now;
                }
                if (now - collectionStart >= effectiveMinimumMs &&
                    recordedCount > 0 &&
                    now - lastRecordChange >= effectiveQuietMs)
                    break;
            }

            // Сначала снапшот и анализ: построение трассы в UI не ждёт
            // штатных процедур остановки зонда. StopProbe (дренаж +
            // detach-транзакция) и выгрузка DLL переезжают в фоновую задачу
            // CleanupProbeAfterSnapshot — она продолжает владеть _gate до
            // завершения, поэтому следующий захват не стартует поверх
            // полуостановленного зонда.
            //
            // Целостность кольца без синхронного стопа: запись выключена,
            // новые Record начаться не могут (детуры проверяют
            // RecordingNow). Детур, успевший пройти проверку до сброса
            // флага, может ещё дописать свою запись — ждём тишины курсоров,
            // затем CaptureTraceSnapshot дополнительно перепроверяет
            // стабильность head/total вокруг копии. Фоновая остановка
            // после StopProbe сверяет курсоры ещё раз и при расхождении
            // публикует исправленный анализ (TraceCorrected).
            session.SetTraceEnabled(false);
            // Сбор завершён и запись выключена — окно студии в foreground
            // сразу, синхронно на этом рабочем потоке (TraceSnapshotReady),
            // до стабильного ожидания и копии кольца. Разморозка мыши —
            // после снапшота ниже; разбор и UI-поток ходом не участвуют и
            // продолжат работу, когда окно уже наверху. Запись уже
            // выключена, поэтому смена фокуса в трассу не попадает.
            TraceSnapshotReady?.Invoke();
            WaitForStableRingCounters(session);
            var snapshot = session.CaptureTraceSnapshot();
            if (mouseBlocked)
            {
                MouseMoveBlockChanged?.Invoke(false);
                mouseBlocked = false;
            }
            progress?.Report(0.40);
            StudioLog.Info($"probe stage=snapshot pid={pid} elapsedMs={stageTimer.ElapsedMilliseconds} " +
                           $"entries={snapshot.Entries.Count}");

            // Анализ на этом рабочем потоке (Toolhelp-резолв модулей вне UI);
            // дальше RefreshTraceLog строит проекцию и дерево.
            var analysis = session.AnalyzeTraceSnapshot(pid, snapshot);
            var events = analysis.Events;
            var raw = analysis.Raw;
            progress?.Report(0.65);
            StudioLog.Info($"probe trace read pid={pid} count={session.TraceCountRaw} " +
                           $"head={session.TraceHeadRaw} raw={raw.Count} " +
                           $"dbg=[{string.Join(",", analysis.DebugValues)}]");

            // Владение сессией/маркером и освобождением _gate переходит
            // фоновой задаче: finally ниже на этом пути — no-op.
            var cleanupSession = session;
            var cleanupMarker = marker;
            var cleanupRemoteBase = remoteBase;
            var cleanupCorePath = corePath;
            var cleanupUnload = UnloadAfterTrace;
            var cleanupStimulus = stimulus;
            var cleanupHoverHit = hoverHit;
            var cleanupScrollSave = scrollSave;
            session = null;
            marker = IntPtr.Zero;
            moduleLoaded = false;
            _ = Task.Run(() => CleanupProbeAfterSnapshot(
                generation, pid, cleanupCorePath, cleanupRemoteBase,
                cleanupSession, cleanupMarker, snapshot, cleanupUnload,
                stageTimer.ElapsedMilliseconds, cleanupStimulus,
                cleanupHoverHit, cleanupScrollSave));
            return new TraceResult(true, "", events, raw, CleanupDetached: true);
        }
        catch (OperationCanceledException)
        {
            return new TraceResult(false, "probe cancelled", []);
        }
        finally
        {
            if (mouseBlocked)
                MouseMoveBlockChanged?.Invoke(false);
            // Early errors and cancellation must not leave detours recording.
            // If stop could not complete, do not unload the image: native
            // ProbeUnload also refuses an unsafe unload, but keeping this
            // guard here avoids relying on that implementation detail.
            session?.SetTraceEnabled(false);
            if (moduleLoaded)
            {
                if (remoteBase == IntPtr.Zero)
                    remoteBase = WaitForModuleBase(pid, "GlassCore.dll", 2000);
                if (!stopCompleted)
                {
                    var cleanupError = StopProbe();
                    stopCompleted = cleanupError is null;
                    if (!stopCompleted)
                        StudioLog.Warn($"probe cleanup pid={pid}: {cleanupError}");
                }
                if (UnloadAfterTrace && stopCompleted && !unloadCompleted)
                    unloadCompleted = UnloadProbeDll(pid);
            }
            if (marker != IntPtr.Zero)
                CloseHandle(marker);
            session?.Dispose();
        }
    }

    // Фоновая часть жизненного цикла зонда после снапшота: штатные
    // GlassCore_ProbeStop (дренаж + detach) и выгрузка модуля выполняются
    // здесь, а не на пути построения трассы. Задача владеет _gate до
    // завершения (TraceAsync не освобождает его при CleanupDetached).
    // После стопа курсоры кольца сверяются со снапшотом: поздний писатель
    // (детур, успевший пройти RecordingNow до выключения записи) мог
    // дописать запись уже после копии — тогда публикуем исправленный
    // анализ через TraceCorrected, пока поколение захвата актуально.
    private void CleanupProbeAfterSnapshot(
        long generation, uint pid, string corePath, IntPtr remoteBase,
        PatchSessionClient session, IntPtr marker, TraceSnapshot snapshot,
        bool unloadAfterTrace, long detachedAtElapsedMs,
        TraceStimulusMode stimulus, IntPtr hoverHit, TraceStimulus.ScrollState? scrollSave)
    {
        var cleanupTimer = Stopwatch.StartNew();
        try
        {
            // Восстановление состояния цели после синтетического стимула —
            // до стопа (зонд ещё на месте), запись уже выключена снимком выше,
            // поэтому восстановительные перерисовки в трассу не попадают.
            // Сбой восстановления не должен пропускать штатный стоп/выгрузку.
            try
            {
                switch (stimulus)
                {
                    case TraceStimulusMode.Hover when hoverHit != IntPtr.Zero:
                        TraceStimulus.RestoreHover(hoverHit);
                        break;
                    case TraceStimulusMode.Select when hoverHit != IntPtr.Zero:
                        TraceStimulus.RestoreSelect(hoverHit);
                        break;
                    case TraceStimulusMode.Scroll when scrollSave is not null:
                        TraceStimulus.RestoreScroll(scrollSave);
                        break;
                }
            }
            catch (Exception ex)
            {
                StudioLog.Warn($"probe stimulus restore pid={pid} failed: {ex.Message}");
            }

            string? StopProbeDetached()
            {
                if (remoteBase == IntPtr.Zero)
                    return "GlassCore module base is unavailable";
                var called = CallRemoteExport(pid, corePath, remoteBase, "GlassCore_ProbeStop", out var ok, out var error);
                if (!called)
                    return error ?? "GlassCore_ProbeStop call failed";
                return ok ? null : $"GlassCore_ProbeStop returned failure ({error})";
            }

            var stopError = StopProbeDetached();
            var stopped = stopError is null;
            if (!stopped)
                StudioLog.Warn($"probe cleanup pid={pid}: {stopError}");
            else if (snapshot.Head != snapshot.Total ||
                     snapshot.Head != session.TraceHeadRaw || snapshot.Total != session.TraceCountRaw)
            {
                var corrected = session.CaptureTraceSnapshot();
                TraceSnapshotReady?.Invoke();
                var correctedAnalysis = session.AnalyzeTraceSnapshot(pid, corrected);
                StudioLog.Info($"probe stage=snapshot-corrected pid={pid} entries={corrected.Entries.Count}");
                if (generation == Interlocked.Read(ref _traceGeneration))
                    TraceCorrected?.Invoke(generation, correctedAnalysis);
            }

            if (stopped && unloadAfterTrace && !UnloadProbeDll(pid))
                StudioLog.Warn($"probe trace pid={pid}: GlassCore.dll is still loaded after unload attempts");
            StudioLog.Info($"probe stage=cleanup-done pid={pid} cleanupMs={cleanupTimer.ElapsedMilliseconds} " +
                           $"detachedAtMs={detachedAtElapsedMs}");
        }
        catch (Exception ex)
        {
            // Фоновая задача жизни зонда не должна ронять студию: трасса
            // уже построена, задача только снимает зонд из цели.
            StudioLog.Warn($"probe cleanup pid={pid} failed: {ex}");
            App.LogCrash("ProbeTraceClient.CleanupProbeAfterSnapshot", ex);
        }
        finally
        {
            try
            {
                session.SetTraceEnabled(false);
            }
            catch
            {
                // Сессия могла умереть вместе с процессом цели; зонд к
                // этому моменту уже снят или недоступен.
            }
            if (marker != IntPtr.Zero)
                CloseHandle(marker);
            session.Dispose();
            _gate.Release();
        }
    }

    // Тишина кольца после выключения записи: курсоры head/total не
    // меняются непрерывно в течение окна. Детур, успевший пройти
    // RecordingNow до сброса traceEnabled, заканчивает запись за мкс–мс;
    // окно нужно, чтобы такой писатель не попал в копирование снапшота.
    // Таймаут — страховка: CaptureTraceSnapshot всё равно перепроверит
    // стабильность курсоров вокруг копии.
    private static void WaitForStableRingCounters(PatchSessionClient session)
    {
        const int quietMs = 30;
        const int timeoutMs = 1000;
        var deadline = Environment.TickCount64 + timeoutMs;
        var head = session.TraceHeadRaw;
        var total = session.TraceCountRaw;
        var lastChange = Environment.TickCount64;
        while (Environment.TickCount64 < deadline)
        {
            Thread.Sleep(5);
            var nextHead = session.TraceHeadRaw;
            var nextTotal = session.TraceCountRaw;
            if (nextHead != head || nextTotal != total)
            {
                head = nextHead;
                total = nextTotal;
                lastChange = Environment.TickCount64;
            }
            else if (Environment.TickCount64 - lastChange >= quietMs)
                return;
        }
    }

    // Снять зонд из процесса: один удалённый вызов GlassCore_ProbeUnload —
    // внутри GlassCore зонд останавливается и модуль выгружается сам
    // (FreeLibraryAndExitThread). Студия не делает «слепого» FreeLibrary
    // по remoteBase. Только когда платформа не запущена: движок использует
    // тот же образ. Модуля нет — тихо выходим. Успех — исчезновение
    // модуля из снимка процессов.
    private bool UnloadProbeDll(uint pid)
    {
        if (PlatformLauncher.HasControlWindow(pid))
        {
            // Платформа использует тот же образ GlassCore.dll — выгрузка
            // убила бы движок; зонд снимается только внутри GlassCore.
            StudioLog.Info($"probe unload pid={pid}: platform running, DLL kept");
            return true; // no safe unload is required for the engine-owned image
        }
        // До трёх попыток: первая может проиграть гонку с рисованием
        // (потоки ещё внутри детуров) или с refcount > 1. База модуля
        // перерезолвливается на каждой попытке.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var remoteBase = WaitForModuleBase(pid, "GlassCore.dll", 2000);
            if (remoteBase == IntPtr.Zero)
            {
                if (_lastProbePid == pid)
                    _lastProbePid = 0;
                return true;
            }
            var corePath = FindCoreDll();
            string? err = corePath is null ? "GlassCore.dll not found near studio" : null;
            if (corePath is not null &&
                CallRemoteExport(pid, corePath, remoteBase, "GlassCore_ProbeUnload", out _, out err))
            {
                // Выгрузка завершается после выхода удалённого потока:
                // ждём, пока модуль исчезнет из списка процессов.
                var deadline = Environment.TickCount64 + 2000;
                while (Environment.TickCount64 < deadline)
                {
                    if (WaitForModuleBase(pid, "GlassCore.dll", 200) == IntPtr.Zero)
                    {
                        if (_lastProbePid == pid)
                            _lastProbePid = 0;
                        StudioLog.Info($"probe unloaded pid={pid} (GlassCore.dll freed)");
                        return true;
                    }
                }
            }
            else
            {
                StudioLog.Warn($"probe unload pid={pid} attempt {attempt}: ProbeUnload did not complete ({err})");
            }
            if (attempt < 3)
                Thread.Sleep(300);
        }
        StudioLog.Warn($"probe unload pid={pid}: module still present after 3 ProbeUnload attempts");
        return false;
    }

    // Один проход Toolhelp-снимка модулей: база модуля или Zero.
    private static IntPtr FindModuleBaseOnce(uint pid, string moduleName)
    {
        var snapshot = NativeMethods.CreateToolhelp32Snapshot(
            NativeMethods.TH32CS_SNAPMODULE | NativeMethods.TH32CS_SNAPMODULE32, pid);
        if (snapshot == IntPtr.Zero || snapshot.ToInt64() == -1)
            return IntPtr.Zero;
        try
        {
            var me = new NativeMethods.MODULEENTRY32W
            {
                dwSize = (uint)Marshal.SizeOf<NativeMethods.MODULEENTRY32W>(),
            };
            if (!NativeMethods.Module32FirstW(snapshot, ref me))
                return IntPtr.Zero;
            do
            {
                if (string.Equals(me.szModule, moduleName, StringComparison.OrdinalIgnoreCase))
                    return me.hModule;
            } while (NativeMethods.Module32NextW(snapshot, ref me));
            return IntPtr.Zero;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    private static IntPtr WaitForModuleBase(uint pid, string moduleName, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            var found = FindModuleBaseOnce(pid, moduleName);
            if (found != IntPtr.Zero)
                return found;
            Thread.Sleep(20);
        }
        return IntPtr.Zero;
    }

    // Вызов экспорта в целевом процессе: RVA — из локальной копии DLL,
    // загруженной как datafile (DllMain не выполняется).
    // Фильтр детуров зонда: структура ApiProbe::ProbeApiFilter
    // (uint32 count + uint32 ids[256]) пишется в удалённую память и
    // передаётся единым аргументом CreateRemoteThread.
    private static bool SetRemoteApiFilter(uint pid, string localDll, IntPtr remoteBase,
        IReadOnlyList<uint> apiFilter, out string? error)
    {
        error = null;
        if (apiFilter.Count > 256)
        {
            error = $"probe API filter has {apiFilter.Count} entries; native capacity is 256";
            return false;
        }
        // ProbeApiFilter is a fixed 1028-byte struct (count + ids[256]).
        // Allocate and write the complete struct: the native setter copies the
        // whole object, not just the meaningful prefix.
        const int probeApiFilterSize = 4 + 256 * 4;
        var bytes = new byte[probeApiFilterSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0), (uint)apiFilter.Count);
        for (var i = 0; i < apiFilter.Count; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4 + i * 4), apiFilter[i]);
        var process = OpenProcess(PROCESS_CREATE_THREAD | PROCESS_VM_OPERATION | PROCESS_VM_WRITE |
                                  PROCESS_VM_READ | PROCESS_QUERY_INFORMATION, false, pid);
        if (process == IntPtr.Zero)
        {
            error = $"OpenProcess failed (win32 {Marshal.GetLastWin32Error()})";
            return false;
        }
        var remote = IntPtr.Zero;
        var remoteMayBeInUse = false;
        try
        {
            remote = VirtualAllocEx(process, IntPtr.Zero, (UIntPtr)bytes.Length,
                MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            if (remote == IntPtr.Zero)
            {
                error = $"VirtualAllocEx failed (win32 {Marshal.GetLastWin32Error()})";
                return false;
            }
            if (!WriteProcessMemory(process, remote, bytes, (UIntPtr)bytes.Length, out _))
            {
                error = $"WriteProcessMemory failed (win32 {Marshal.GetLastWin32Error()})";
                return false;
            }
            var rva = ExportRvaFromFile(localDll, "GlassCore_ProbeSetApiFilter");
            if (rva is null)
            {
                error = "export GlassCore_ProbeSetApiFilter not found";
                return false;
            }
            var thread = CreateRemoteThread(process, IntPtr.Zero, UIntPtr.Zero,
                remoteBase + rva.Value, remote, 0, out _);
            if (thread == IntPtr.Zero)
            {
                error = $"CreateRemoteThread(ProbeSetApiFilter) failed (win32 {Marshal.GetLastWin32Error()})";
                return false;
            }
            remoteMayBeInUse = true;
            try
            {
                if (WaitForSingleObject(thread, 15000) != WAIT_OBJECT_0)
                {
                    // The thread may still be running and holding `remote`.
                    // Leave the allocation in place rather than creating a
                    // use-after-free in the target process.
                    error = "remote call ProbeSetApiFilter timed out";
                    return false;
                }
                remoteMayBeInUse = false;
                if (!GetExitCodeThread(thread, out var exitCode) || exitCode == 0)
                {
                    error = "GlassCore_ProbeSetApiFilter rejected the filter";
                    return false;
                }
                return true;
            }
            finally
            {
                CloseHandle(thread);
            }
        }
        finally
        {
            if (remote != IntPtr.Zero && !remoteMayBeInUse)
                VirtualFreeEx(process, remote, UIntPtr.Zero, MEM_RELEASE);
            CloseHandle(process);
        }
    }

    private static bool CallRemoteExport(uint pid, string localDll, IntPtr remoteBase, string exportName,
        out bool ok, out string? error)
    {
        ok = false;
        error = null;
        // RVA из PE-заголовков файла: GetProcAddress на модуле,
        // загруженном как datafile/image-resource, экспорты не резолвит.
        var rva = ExportRvaFromFile(localDll, exportName);
        if (rva is null)
        {
            error = $"export {exportName} not found";
            return false;
        }
        {
            var remoteAddr = remoteBase + rva.Value;
            var process = OpenProcess(PROCESS_CREATE_THREAD | PROCESS_VM_OPERATION | PROCESS_VM_WRITE |
                                      PROCESS_VM_READ | PROCESS_QUERY_INFORMATION, false, pid);
            if (process == IntPtr.Zero)
            {
                error = $"OpenProcess failed (win32 {Marshal.GetLastWin32Error()})";
                return false;
            }
            try
            {
                var thread = CreateRemoteThread(process, IntPtr.Zero, UIntPtr.Zero, remoteAddr, IntPtr.Zero, 0, out _);
                if (thread == IntPtr.Zero)
                {
                    error = $"CreateRemoteThread({exportName}) failed (win32 {Marshal.GetLastWin32Error()})";
                    return false;
                }
                try
                {
                    if (WaitForSingleObject(thread, 15000) != WAIT_OBJECT_0)
                    {
                        error = $"remote call {exportName} timed out";
                        return false;
                    }
                    if (!GetExitCodeThread(thread, out var exitCode))
                    {
                        error = $"GetExitCodeThread({exportName}) failed";
                        return false;
                    }
                    ok = exitCode != 0;
                    return true;
                }
                finally
                {
                    CloseHandle(thread);
                }
            }
            finally
            {
                CloseHandle(process);
            }
        }
    }

    // Кэш RVA: PE-файл GlassCore.dll перечитывался с диска на каждый
    // удалённый вызов (prev-stop, фильтр, init, стоп, выгрузка). Ключ
    // включает штамп и размер файла: пересобранная DLL кэш инвалидирует.
    private static readonly Dictionary<string, IntPtr?> ExportRvaCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object ExportRvaCacheLock = new();

    private static IntPtr? ExportRvaFromFile(string path, string exportName)
    {
        try
        {
            var stamp = new FileInfo(path);
            var cacheKey = $"{path}|{stamp.LastWriteTimeUtc.Ticks}|{stamp.Length}|{exportName}";
            lock (ExportRvaCacheLock)
            {
                if (ExportRvaCache.TryGetValue(cacheKey, out var cached))
                    return cached;
            }
            var resolved = ExportRvaFromFileUncached(path, exportName);
            lock (ExportRvaCacheLock)
            {
                ExportRvaCache[cacheKey] = resolved;
            }
            return resolved;
        }
        catch
        {
            return ExportRvaFromFileUncached(path, exportName);
        }
    }

    // RVA экспорта по имени из PE-заголовков файла (без загрузки DLL).
    private static IntPtr? ExportRvaFromFileUncached(string path, string exportName)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < 0x40 || bytes[0] != (byte)'M' || bytes[1] != (byte)'Z')
                return null;
            var peOffset = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0x3C));
            if (peOffset < 0 || peOffset + 24 > bytes.Length ||
                bytes[peOffset] != (byte)'P' || bytes[peOffset + 1] != (byte)'E')
                return null;
            var numSections = BinaryPrimitives.ReadUInt16LittleEndian(
                bytes.AsSpan(peOffset + 4 + 2));
            var optSize = BinaryPrimitives.ReadUInt16LittleEndian(
                bytes.AsSpan(peOffset + 4 + 16));
            var opt = peOffset + 24;
            if (opt + 2 > bytes.Length)
                return null;
            var magic = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(opt));
            var dataDir = magic == 0x20B ? opt + 112 : opt + 96; // PE32+ / PE32
            if (opt + 60 > bytes.Length)
                return null;
            var sizeOfImage = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(opt + 56));
            if (dataDir + 8 > bytes.Length || opt + optSize > bytes.Length)
                return null;
            var exportRva = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(dataDir));
            var exportSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(dataDir + 4));
            if (exportRva == 0 || exportSize == 0)
                return null;

            int RvaToOffset(uint rva)
            {
                var sections = opt + optSize;
                for (var i = 0; i < numSections; ++i)
                {
                    var sh = sections + i * 40;
                    if (sh + 40 > bytes.Length)
                        return -1;
                    var vsize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(sh + 8));
                    var vaddr = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(sh + 12));
                    var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(sh + 16));
                    var rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(sh + 20));
                    if (rva >= vaddr && rva < vaddr + Math.Max(vsize, rawSize))
                        return (int)(rawPtr + (rva - vaddr));
                }
                return -1;
            }

            var dirOffset = RvaToOffset(exportRva);
            if (dirOffset < 0 || dirOffset + 48 > bytes.Length)
                return null;
            var numberOfNames = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(dirOffset + 24));
            // IMAGE_EXPORT_DIRECTORY: 28 AddressOfFunctions, 32 AddressOfNames,
            // 36 AddressOfNameOrdinals (20 NumberOfFunctions, 24 NumberOfNames).
            var addressOfFunctions = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(dirOffset + 28));
            var addressOfNames = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(dirOffset + 32));
            var addressOfOrdinals = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(dirOffset + 36));
            for (uint i = 0; i < numberOfNames; ++i)
            {
                var nameOffset = RvaToOffset(addressOfNames + i * 4);
                if (nameOffset < 0 || nameOffset + 4 > bytes.Length)
                    return null;
                var nameRva = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(nameOffset));
                var strOffset = RvaToOffset(nameRva);
                if (strOffset < 0)
                    return null;
                var end = strOffset;
                while (end < bytes.Length && bytes[end] != 0)
                    ++end;
                if (string.Compare(Encoding.ASCII.GetString(bytes, strOffset, end - strOffset),
                        exportName, StringComparison.Ordinal) != 0)
                    continue;
                var ordinalOffset = RvaToOffset(addressOfOrdinals + i * 2);
                if (ordinalOffset < 0 || ordinalOffset + 2 > bytes.Length)
                    return null;
                var functionOffset = RvaToOffset(addressOfFunctions +
                    (uint)BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(ordinalOffset)) * 4u);
                if (functionOffset < 0 || functionOffset + 4 > bytes.Length)
                    return null;
                var functionRva = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(functionOffset));
                // Переадресация (forwarder) — не функция модуля.
                if (functionRva >= exportRva && functionRva < exportRva + exportSize)
                    return null;
                // Защита от мусора: RVA функции обязан лежать внутри образа.
                if (functionRva == 0 || functionRva >= sizeOfImage)
                    return null;
                return new IntPtr(unchecked((int)functionRva));
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string? InjectDll(uint pid, string dllPath)
    {
        var process = OpenProcess(PROCESS_CREATE_THREAD | PROCESS_VM_OPERATION | PROCESS_VM_WRITE |
                                  PROCESS_VM_READ | PROCESS_QUERY_INFORMATION, false, pid);
        if (process == IntPtr.Zero)
            return $"OpenProcess failed (win32 {Marshal.GetLastWin32Error()}); elevated target requires administrator Studio";

        var kernel32 = GetModuleHandleW("kernel32.dll");
        var loadLibrary = kernel32 == IntPtr.Zero ? IntPtr.Zero : GetProcAddress(kernel32, "LoadLibraryW");
        if (loadLibrary == IntPtr.Zero)
        {
            var kernelBase = GetModuleHandleW("kernelbase.dll");
            if (kernelBase != IntPtr.Zero)
                loadLibrary = GetProcAddress(kernelBase, "LoadLibraryW");
        }
        if (loadLibrary == IntPtr.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            CloseHandle(process);
            return $"LoadLibraryW address not found (kernel32=0x{kernel32.ToInt64():X}, win32 {err})";
        }

        var bytes = Encoding.Unicode.GetBytes(dllPath + "\0");
        var remote = VirtualAllocEx(process, IntPtr.Zero, (UIntPtr)bytes.Length, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (remote == IntPtr.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            CloseHandle(process);
            return $"VirtualAllocEx failed (win32 {err})";
        }

        try
        {
            if (!WriteProcessMemory(process, remote, bytes, (UIntPtr)bytes.Length, out _))
                return $"WriteProcessMemory failed (win32 {Marshal.GetLastWin32Error()})";
            var thread = CreateRemoteThread(process, IntPtr.Zero, UIntPtr.Zero, loadLibrary, remote, 0, out _);
            if (thread == IntPtr.Zero)
                return $"CreateRemoteThread failed (win32 {Marshal.GetLastWin32Error()})";
            try
            {
                if (WaitForSingleObject(thread, 5000) != WAIT_OBJECT_0)
                    return "injection thread timed out";
                if (!GetExitCodeThread(thread, out var moduleBase) || moduleBase == 0)
                    return "LoadLibraryW failed in target (architecture mismatch or policy block)";
            }
            finally
            {
                CloseHandle(thread);
            }
            return null;
        }
        finally
        {
            VirtualFreeEx(process, remote, UIntPtr.Zero, MEM_RELEASE);
            CloseHandle(process);
        }
    }

    // Остановить зонд внутри GlassCore (снять детуры ApiProbe), не
    // выгружая DLL: при запущенной платформе образ принадлежит движку.
    // Ждёт конца текущей трассы (_gate), чтобы не размонтировать хуки
    // посреди сбора. Возвращает true, если вызов ProbeStop завершился.
    public async Task<bool> StopProbeAsync(uint pid)
    {
        if (_customActive)
        {
            StudioLog.Warn($"stop probe pid={pid}: custom probe is active; deactivate it first");
            return false;
        }
        await _gate.WaitAsync();
        try
        {
            var remoteBase = WaitForModuleBase(pid, "GlassCore.dll", 2000);
            if (remoteBase == IntPtr.Zero)
                return true; // зонда нет — нечего останавливать
            var corePath = FindCoreDll();
            if (corePath is null)
            {
                StudioLog.Warn($"stop probe pid={pid}: GlassCore.dll not found near studio");
                return false;
            }
            var called = CallRemoteExport(pid, corePath, remoteBase, "GlassCore_ProbeStop", out var stopped, out var err);
            if (!called || !stopped)
            {
                StudioLog.Warn($"stop probe pid={pid}: {err ?? "GlassCore_ProbeStop returned failure"}");
                return false;
            }
            if (_lastProbePid == pid)
                _lastProbePid = 0;
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ── Ручной (Custom) режим: постоянный зонд ──────────────────────────────
    // Активация ставит детуры один раз (инжект + фильтр + ProbeOnlyInit) и
    // оставляет их висеть; запись включается/выключается флагом traceEnabled
    // в секции. Целевой поток при этом не блокируется никогда: и запись в
    // кольцо, и чтение идут в своих ритмах.
    public async Task<(bool Ok, string Error)> ActivateAsync(uint pid, string arch, IntPtr hwnd,
        IReadOnlyList<uint>? apiFilter)
    {
        if (!string.Equals(arch, PatchPaths.Arch, StringComparison.OrdinalIgnoreCase))
            return (false, $"architecture mismatch: studio {PatchPaths.Arch} cannot trace {arch} target");
        if (apiFilter is { Count: 0 })
            return (false, "no probe APIs selected; enable at least one API");
        if (PlatformLauncher.HasControlWindow(pid))
            return (false, "platform present (control window): use platform session");
        await _customGate.WaitAsync();
        try
        {
            if (_customActive)
                return (true, "");
            var corePath = FindCoreDll();
            if (corePath is null)
                return (false, "GlassCore.dll not found near studio");

            var session = new PatchSessionClient(pid);
            var marker = IntPtr.Zero;
            var remoteBase = IntPtr.Zero;
            var moduleLoaded = false;
            try
            {
                session.SetTraceTarget(hwnd);
                session.SetTraceEnabled(false);
                session.ResetTraceDbg();

                marker = NativeMethods.CreateFileMappingW(IntPtr.Zero, IntPtr.Zero,
                    NativeMethods.PAGE_READWRITE, 0, 4, $"Local\\GlassCore.ProbeOnly.{pid}");
                if (marker == IntPtr.Zero)
                    return (false, $"CreateFileMapping(ProbeOnly,{pid}) failed: {Marshal.GetLastWin32Error()}");

                var preExistingBase = FindModuleBaseOnce(pid, "GlassCore.dll");
                var injectError = InjectDll(pid, corePath);
                if (injectError is not null)
                    return (false, injectError);
                moduleLoaded = true;

                remoteBase = preExistingBase != IntPtr.Zero
                    ? preExistingBase
                    : WaitForModuleBase(pid, "GlassCore.dll", 5000);
                if (remoteBase == IntPtr.Zero)
                    return (false, "GlassCore.dll did not load in target");

                if (preExistingBase != IntPtr.Zero &&
                    (!StopProbeRemote(pid, corePath, remoteBase, out var prevErr) || prevErr is not null))
                    return (false, $"could not reset previous probe: {prevErr ?? "ProbeStop failed"}");

                if (apiFilter is not null &&
                    !SetRemoteApiFilter(pid, corePath, remoteBase, apiFilter, out var filterErr))
                    return (false, $"probe api filter failed: {filterErr}");

                if (!CallRemoteExport(pid, corePath, remoteBase, "GlassCore_ProbeOnlyInit",
                        out var initOk, out var initErr))
                    return (false, initErr ?? "GlassCore_ProbeOnlyInit call failed");
                if (!initOk)
                    return (false, "GlassCore_ProbeOnlyInit returned failure");

                _customSession = session;
                _customMarker = marker;
                _customRemoteBase = remoteBase;
                _customCorePath = corePath;
                _customPid = pid;
                _customActive = true;
                _lastProbePid = pid;
                return (true, "");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
            finally
            {
                // Успех: ресурсы перешли в поля и живут до DeactivateAsync.
                // Ошибка (или уже успешная параллельная активация) — уборка.
                if (!_customActive || !ReferenceEquals(_customSession, session))
                {
                    try { session.SetTraceEnabled(false); } catch { }
                    if (moduleLoaded)
                    {
                        var baseForStop = remoteBase != IntPtr.Zero
                            ? remoteBase : WaitForModuleBase(pid, "GlassCore.dll", 1000);
                        if (baseForStop != IntPtr.Zero)
                            StopProbeRemote(pid, corePath, baseForStop, out _);
                        if (UnloadAfterTrace)
                            UnloadProbeDll(pid);
                    }
                    if (marker != IntPtr.Zero)
                        CloseHandle(marker);
                    session.Dispose();
                }
            }
        }
        finally
        {
            _customGate.Release();
        }
    }

    public async Task<(bool Ok, string Error)> StartCaptureAsync()
    {
        await _customGate.WaitAsync();
        try
        {
            if (!_customActive || _customSession is null)
                return (false, "custom probe is not active");
            _customSession.WaitForRingQuiet();
            _customSession.ResetTraceRing();
            _customSession.ResetTraceDbg();
            _customSession.SetTraceEnabled(true);
            return (true, "");
        }
        finally
        {
            _customGate.Release();
        }
    }

    public async Task<(bool Ok, string Error)> StopCaptureAsync()
    {
        await _customGate.WaitAsync();
        try
        {
            if (!_customActive || _customSession is null)
                return (false, "custom probe is not active");
            _customSession.SetTraceEnabled(false);
            _customSession.WaitForRingQuiet();
            return (true, "");
        }
        finally
        {
            _customGate.Release();
        }
    }

    // Деактивация: снять детуры и (по тумблеру) выгрузить образ. Платформа
    // не выгружается — она использует тот же GlassCore.dll (UnloadProbeDll сам
    // проверяет control-окно).
    public async Task DeactivateAsync(bool unload)
    {
        await _customGate.WaitAsync();
        try
        {
            var session = _customSession;
            var pid = _customPid;
            var corePath = _customCorePath ?? FindCoreDll();
            var remoteBase = _customRemoteBase;
            var marker = _customMarker;
            if (session is null && !_customActive)
                return;
            // Цель уже завершилась: удалённые вызовы и выгрузка бессмысленны,
            // секцию просто закрываем.
            var alive = session is not null && session.IsTargetAlive();
            try { session?.SetTraceEnabled(false); } catch { }
            if (alive && session is not null && remoteBase != IntPtr.Zero && corePath is not null)
                StopProbeRemote(pid, corePath, remoteBase, out var stopErr);
            if (alive && unload && !PlatformLauncher.HasControlWindow(pid))
                UnloadProbeDll(pid);
            if (marker != IntPtr.Zero)
                CloseHandle(marker);
            session?.Dispose();
            if (_lastProbePid == pid)
                _lastProbePid = 0;
            _customSession = null;
            _customMarker = IntPtr.Zero;
            _customRemoteBase = IntPtr.Zero;
            _customCorePath = null;
            _customPid = 0;
            _customActive = false;
        }
        finally
        {
            _customGate.Release();
        }
    }

    private static bool StopProbeRemote(uint pid, string corePath, IntPtr remoteBase, out string? error)
    {
        var called = CallRemoteExport(pid, corePath, remoteBase, "GlassCore_ProbeStop", out var ok, out error);
        if (!called)
        {
            error ??= "GlassCore_ProbeStop call failed";
            return false;
        }
        if (!ok)
        {
            error = error ?? "GlassCore_ProbeStop returned failure";
            return false;
        }
        error = null;
        return true;
    }

    // Синхронная выгрузка при закрытии студии: fire-and-forget
    // DisposeAsync() не успевал — процесс уходил раньше, чем
    // удалённый FreeLibrary завершился, и зонд оставался в цели.
    // Тогл «выгружать после трассировки» на закрытии не гейтит:
    // это уборка, а не трассировка.
    public void Dispose()
    {
        var gateTaken = false;
        try
        {
            // Ручной зонд должен быть снят до освобождения _gate: иначе
            // выгрузка образа пойдёт под ещё висящие детуры.
            if (_customActive)
                DeactivateAsync(unload: UnloadAfterTrace).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            StudioLog.Warn("custom probe deactivate on close failed: " + ex.Message);
        }
        try
        {
            // Идущая трасса владеет _gate: выгрузка посреди TraceCore
            // (ProbeStop поверх живого захвата) только портит сбор.
            // Ждём её завершения (с запасом на таймауты TraceCore).
            gateTaken = _gate.Wait(TimeSpan.FromSeconds(10));
            if (!gateTaken)
            {
                // TraceCore's own finally performs stop/unload when the trace
                // finishes. Never unload underneath a live detour drain.
                StudioLog.Warn("probe unload on close: trace still running after 10s; leaving cleanup to the trace");
                return;
            }
            if (_lastProbePid != 0)
            {
                StudioLog.Info($"probe unload on close pid={_lastProbePid} (platform running: {PlatformLauncher.HasControlWindow(_lastProbePid)})");
                UnloadProbeDll(_lastProbePid);
            }
            else
            {
                StudioLog.Info("probe unload on close: no probe pid recorded");
            }
        }
        catch (Exception ex)
        {
            StudioLog.Warn($"probe unload on close failed: {ex}");
        }
        finally
        {
            if (gateTaken)
                _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_customActive)
            await DeactivateAsync(UnloadAfterTrace);
        await _gate.WaitAsync();
        try
        {
            // _gate уже взят — выгружаем напрямую, без повторного ожидания.
            if (_lastProbePid != 0)
                UnloadProbeDll(_lastProbePid);
            _gate.Dispose();
        }
        catch
        {
        }
    }
}
