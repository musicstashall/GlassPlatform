using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using GlassUIStudio.Models;
using GlassUIStudio.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using System.Runtime.CompilerServices;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace GlassUIStudio;

public sealed partial class MainWindow : Window
{

    // ── Снимок трассы (центр, нижняя карточка) ───────────────────────────────
    // Каждый ThreadId получает отдельные корни и отдельный набор строк.
    // Настраиваемые ширины колонок лога (таскаются за разделитель в заголовке).
    private double _logNumberWidth = 44;
    private double _logTimeWidth = 92;
    private double _logModuleWidth = 132;
    private const double TraceLogApiCharacterWidth = 7;
    private const int TraceLogApiMaxEstimateChars = 110;
    private const double TraceLogAnomalyCharacterWidth = 7;
    private static double? _traceApiCharWidth;
    private string? _dragLogColumn;
    private List<Grid>? _dragLogHeaders;
    private TraceThreadLogViewModel? _dragLogThread;
    private List<Grid> _dragLogRowGrids = [];
    private List<(Grid Surface, double BaseMinWidth)> _dragLogSurfaces = [];
    private double _dragLogPendingWidth;
    private Grid? _dragLogHeader;
    private double _dragLogStartX;
    private double _dragLogStartWidth;
    private readonly HashSet<TreeView> _traceLogAnimating = [];
    private readonly HashSet<TreeView> _suppressTraceTreeEvents = [];
    private readonly Dictionary<TreeView, CancellationTokenSource> _traceLogAnimationCancellation = [];
    private readonly Dictionary<TreeView, (TraceLogRowViewModel Row, bool Expanded)> _traceLogAnimationTargets = [];
    private readonly Dictionary<TreeView, long> _traceLogTreeVersions = [];
    private readonly HashSet<TreeView> _traceTreeRebuildQueued = [];
    private readonly HashSet<TreeView> _traceWidthRefreshQueued = [];
    private readonly Dictionary<ScrollViewer, TreeView> _traceLogScrollOwners = [];
    private TraceLogRowViewModel? _selectedTraceLogRow;
    private readonly List<TraceLogRowViewModel> _traceSearchMatches = [];
    private int _traceSearchIndex = -1;
    private bool _traceSearchMatchCase;
    private bool _traceSearchWrap = true;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _traceSearchTimer;
    private int _traceSearchGeneration;
    private TreeView? _selectedTraceLogTree;

    private static Grid? FindTraceLogHeader(DependencyObject node)
    {
        for (var current = node; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is Grid { Tag: "LogHeaderGrid" } header)
                return header;
        }
        return null;
    }

    private static ScrollViewer? FindTraceLogHeaderScrollIn(DependencyObject root)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is ScrollViewer { Tag: "LogHeaderScroll" } header)
                return header;
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return null;
    }

    private static ScrollViewer? FindTraceLogHeaderScroll(TreeView tree)
    {
        // The header and TreeView are siblings. Walk upwards to their common
        // tab content, then find the tagged header scroll viewer.
        for (var current = VisualTreeHelper.GetParent(tree); current is not null;
             current = VisualTreeHelper.GetParent(current))
        {
            if (current is TabView)
                break;
            if (FindTraceLogHeaderScrollIn(current) is { } header)
                return header;
        }
        return null;
    }

    private void RefreshTraceLogHeaders()
    {
        if (TraceThreadTabView is null)
            return;
        var stack = new Stack<DependencyObject>();
        stack.Push(TraceThreadTabView);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is Grid { Tag: "LogHeaderGrid" } header)
            {
                header.ColumnDefinitions[0].Width = new GridLength(_logNumberWidth);
                header.ColumnDefinitions[2].Width = new GridLength(_logTimeWidth);
                header.ColumnDefinitions[4].Width = new GridLength(_logModuleWidth);
            }
            else if (current is TextBlock { Tag: "LogColNumber" } number)
                number.Text = T("Log_ColNumber");
            else if (current is TextBlock { Tag: "LogColTime" } time)
                time.Text = T("Log_ColTime");
            else if (current is TextBlock { Tag: "LogColModule" } module)
                module.Text = T("Log_ColModule");
            else if (current is TextBlock { Tag: "LogColApi" } api)
                api.Text = T("Log_ColApi");
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
    }

    // Координаты перетаскивания — относительно корня окна. Заголовок дерева
    // находится в ScrollViewer и сам сдвигается (смещение прокрутки и MinWidth
    // меняются на каждом шаге), поэтому его собственные координаты не годятся:
    // граница колонки отставала от указателя и уезжала дальше, чем ширина.
    private UIElement? DragRootElement() => Content as UIElement;

    private void LogColumnHeader_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is not Border { Tag: string kind } border ||
            FindTraceLogHeader(border) is not { } header)
            return;
        _dragLogColumn = kind;
        _dragLogHeader = header;
        _dragLogStartX = e.GetCurrentPoint(DragRootElement()).Position.X;
        _dragLogStartWidth = kind switch
        {
            "number" => _logNumberWidth,
            "time" => _logTimeWidth,
            _ => _logModuleWidth,
        };
        _dragLogPendingWidth = _dragLogStartWidth;
        _dragLogHeaders = CollectLogHeaderGrids();
        _dragLogThread = header.DataContext as TraceThreadLogViewModel ??
                         (GetActiveTraceLogTree() is { } activeTree ? TraceThreadForTree(activeTree) : null);
        (_dragLogRowGrids, _dragLogSurfaces) = CollectLogDragGrids();
        border.CapturePointer(e.Pointer);
        SetSplitterCursor(border, "right");
        e.Handled = true;
    }

    private void LogColumnHeader_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_dragLogColumn is null || _dragLogHeader is null)
            return;
        var dx = e.GetCurrentPoint(DragRootElement()).Position.X - _dragLogStartX;
        var min = _dragLogColumn switch { "number" => 32d, "time" => 60d, _ => 60d };
        // Ширину не ограничиваем вьюпортом заголовка: суммарная ширина
        // уходит в горизонтальную прокрутку списка (заголовок следует за ней).
        // Во время перетаскивания применяем не чаще раза за кадр и только
        // к активной вкладке; остальные потоки — при отпускании. Иначе на
        // каждое событие PointerMoved пересчитываются тысячи строк всех
        // вкладок, и перетаскивание заметно тормозит.
        _dragLogPendingWidth = Math.Max(min, _dragLogStartWidth + dx);
        // Realtime-визуал: двигаем только уже реализованные строки и
        // заголовки (десятки элементов). Полное применение в модели по
        // всем строкам/потокам — на отпускании, иначе тяжёлый пересчёт
        // десятков тысяч строк на каждый PointerMoved забивал UI-поток
        // и эффект проявлялся только после отпускания кнопки.
        switch (_dragLogColumn)
        {
            case "number": _logNumberWidth = _dragLogPendingWidth; break;
            case "time": _logTimeWidth = _dragLogPendingWidth; break;
            default: _logModuleWidth = _dragLogPendingWidth; break;
        }
        ApplyLogHeaderWidths();
        ApplyLogDragVisualWidths();
        e.Handled = true;
    }

    private void LogColumnHeader_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_dragLogColumn is null)
            return;
        var kind = _dragLogColumn;
        var width = _dragLogPendingWidth;
        _dragLogColumn = null;
        _dragLogHeader = null;
        _dragLogHeaders = null;
        _dragLogThread = null;
        _dragLogRowGrids = [];
        _dragLogSurfaces = [];
        // Финальное применение — ко всем потокам и полному заголовку:
        // ширины из вью-моделей переpush-ятся в реализованные строки.
        SetLogColumnWidth(kind, width, applyToAllThreads: true);
        ApplyFlatColumnWidths();
        (sender as UIElement)?.ReleasePointerCapture(e.Pointer);
        SetSplitterCursor(sender as UIElement, null);
        e.Handled = true;
    }

    private void LogColumnHeader_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is Border { Tag: string })
            SetSplitterCursor(sender as UIElement, "right");
    }

    private void LogColumnHeader_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_dragLogColumn is null)
            SetSplitterCursor(sender as UIElement, null);
    }

    // Заголовки собираем один раз на перетаскивание: полный обход дерева
    // вкладок на каждое событие PointerMoved был лишней работой.
    private List<Grid> CollectLogHeaderGrids()
    {
        var grids = new List<Grid>();
        if (TraceThreadTabView is null)
            return grids;
        var stack = new Stack<DependencyObject>();
        stack.Push(TraceThreadTabView);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is Grid { Tag: "LogHeaderGrid" } header)
                grids.Add(header);
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return grids;
    }

    private void ApplyLogHeaderWidths()
    {
        if (_dragLogHeaders is null)
            return;
        foreach (var header in _dragLogHeaders)
        {
            header.ColumnDefinitions[0].Width = new GridLength(_logNumberWidth);
            header.ColumnDefinitions[2].Width = new GridLength(_logTimeWidth);
            header.ColumnDefinitions[4].Width = new GridLength(_logModuleWidth);
        }
        if (_dragLogThread is { } thread)
        {
            var headerDelta = _dragLogPendingWidth - _dragLogStartWidth;
            foreach (var header in _dragLogHeaders)
                header.MinWidth = Math.Max(0, thread.ContentWidth + headerDelta);
        }
    }

    // Во время драга строки ещё не реализованы заново: собираем видимые
    // контейнеры активного дерева один раз (на нажатие) и двигаем их
    // колонки напрямую — это и даёт движение в реальном времени.
    private (List<Grid> RowGrids, List<(Grid Surface, double BaseMinWidth)> Surfaces) CollectLogDragGrids()
    {
        var rowGrids = new List<Grid>();
        var surfaces = new List<(Grid, double)>();
        if (GetActiveTraceLogTree() is not { } tree)
            return (rowGrids, surfaces);
        var stack = new Stack<DependencyObject>();
        stack.Push(tree);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is Grid { Tag: "LogRowGrid" } rowGrid)
                rowGrids.Add(rowGrid);
            if (current is Grid { Tag: "LogRowSurface" } surface)
                surfaces.Add((surface, surface.MinWidth));
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return (rowGrids, surfaces);
    }

    private void ApplyLogDragVisualWidths()
    {
        foreach (var grid in _dragLogRowGrids)
        {
            grid.ColumnDefinitions[0].Width = new GridLength(_logNumberWidth);
            grid.ColumnDefinitions[2].Width = new GridLength(_logTimeWidth);
            grid.ColumnDefinitions[4].Width = new GridLength(_logModuleWidth);
        }
        var delta = _dragLogPendingWidth - _dragLogStartWidth;
        foreach (var (surface, baseMinWidth) in _dragLogSurfaces)
            surface.MinWidth = Math.Max(0, baseMinWidth + delta);
    }

    private List<Grid> CollectFlatRowGrids() => CollectByTag<Grid>(TraceFlatTabView, "FlatRowGrid");

    // Обход визуального дерева: элементы с нужным Tag под корнем (realized only).
    private static List<T> CollectByTag<T>(DependencyObject? root, string tag) where T : FrameworkElement
    {
        var result = new List<T>();
        if (root is null)
            return result;
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is T element && element.Tag is string value && value == tag)
                result.Add(element);
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return result;
    }

    private static Grid? FindTagAncestor(DependencyObject node, string tag)
    {
        for (var current = node; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is Grid grid && grid.Tag is string value && value == tag)
                return grid;
        }
        return null;
    }

    // Плоский список: ширины заголовков и видимых строк из общих значений колонок.
    private void ApplyFlatColumnWidths()
    {
        foreach (var header in CollectByTag<Grid>(TraceFlatTabView, "FlatHeaderGrid"))
        {
            header.ColumnDefinitions[0].Width = new GridLength(_logNumberWidth);
            header.ColumnDefinitions[2].Width = new GridLength(_logTimeWidth);
            header.ColumnDefinitions[4].Width = new GridLength(_logModuleWidth);
        }
        FlatLog($"widths headers={CollectByTag<Grid>(TraceFlatTabView, "FlatHeaderGrid").Count} " +
                $"lists={_flatViews.Count} threads={_flatThreads.Count} " +
                $"number={_logNumberWidth:0} time={_logTimeWidth:0} module={_logModuleWidth:0}");
        // Ширина содержимого — как у дерева: строки не уже своего потока.
        foreach (var thread in _flatThreads)
            thread.ContentWidth = FlatThreadContentWidth(thread);
        foreach (var (thread, list) in _flatViews)
        {
            foreach (var grid in CollectByTag<Grid>(list, "FlatRowGrid"))
            {
                ApplyFlatWidthsToRow(grid);
                grid.MinWidth = thread.ContentWidth;
            }
        }
    }

    private void ApplyFlatWidthsToRow(Grid grid)
    {
        grid.ColumnDefinitions[0].Width = new GridLength(_logNumberWidth);
        grid.ColumnDefinitions[2].Width = new GridLength(_logTimeWidth);
        grid.ColumnDefinitions[4].Width = new GridLength(_logModuleWidth);
    }

    // Новые контейнеры плоского списка получают текущие ширины при создании.
    private void TraceFlatList_ContainerContentChanging(ListViewBase sender,
        ContainerContentChangingEventArgs args)
    {
        var grid = FindFlatRowGrid(args.ItemContainer);
        if (++_flatContainerLogCount <= 6)
        {
            FlatLog($"container phase={args.Phase} index={args.ItemIndex} rowGrid={(grid is null ? "none" : "found")} " +
                    $"listThread={(sender.DataContext as TraceFlatThread)?.ThreadId.ToString() ?? "none"}");
        }
        if (grid is null)
            return;
        ApplyFlatWidthsToRow(grid);
        if (sender.DataContext is TraceFlatThread thread)
            grid.MinWidth = thread.ContentWidth;
    }

    private static Grid? FindFlatRowGrid(DependencyObject root)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is Grid { Tag: "FlatRowGrid" } grid)
                return grid;
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return null;
    }

    private void FlatColumnHeader_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is not Border { Tag: string kind } border ||
            FindTagAncestor(border, "FlatHeaderGrid") is not { } header)
            return;
        _dragLogColumn = kind;
        _dragLogHeader = header;
        _dragLogStartX = e.GetCurrentPoint(DragRootElement()).Position.X;
        _dragLogStartWidth = kind switch
        {
            "number" => _logNumberWidth,
            "time" => _logTimeWidth,
            _ => _logModuleWidth,
        };
        _dragLogPendingWidth = _dragLogStartWidth;
        _dragLogHeaders = CollectByTag<Grid>(TraceFlatTabView, "FlatHeaderGrid");
        _dragLogThread = null;
        _dragLogSurfaces = [];
        _dragLogRowGrids = CollectFlatRowGrids();
        border.CapturePointer(e.Pointer);
        SetSplitterCursor(border, "right");
        e.Handled = true;
    }

    private void SetLogColumnWidth(string kind, double width, bool applyToAllThreads)
    {
        switch (kind)
        {
            case "number": _logNumberWidth = width; break;
            case "time": _logTimeWidth = width; break;
            default: _logModuleWidth = width; break;
        }
        void ApplyWidths(IEnumerable<TraceLogRowViewModel> rows)
        {
            foreach (var row in rows)
            {
                row.NumberWidth = new GridLength(_logNumberWidth);
                row.TimeWidth = new GridLength(_logTimeWidth);
                row.ModuleWidth = new GridLength(_logModuleWidth);
            }
        }
        if (applyToAllThreads)
        {
            foreach (var thread in TraceThreads)
            {
                ApplyWidths(thread.Rows);
                UpdateTraceContentWidth(thread);
            }
            RefreshTraceLogHeaders();
        }
        else if (GetActiveTraceThread() is { } thread)
        {
            ApplyWidths(thread.Rows);
            UpdateTraceContentWidth(thread);
        }
    }

    private static double TraceLogColumnPixels(GridLength length) =>
        length.GridUnitType == GridUnitType.Pixel && !double.IsNaN(length.Value) ? length.Value : 0;

    private static double TraceLogRowContentWidth(TraceLogRowViewModel row)
    {
        // Three 6 px separators, the expander slot and a small right margin
        // are part of the same width used by the header and every row.
        var fixedWidth = TraceLogColumnPixels(row.NumberWidth) +
                         TraceLogColumnPixels(row.TimeWidth) +
                         TraceLogColumnPixels(row.ModuleWidth) + 18;
        // Длинный текст в ширину колонки не вкладываем: ячейка API
        // обрезается справа многоточием (TextTrimming), полный текст —
        // в карточке «Параметры API».
        var apiWidth = Math.Min(row.ApiText.Length, TraceLogApiMaxEstimateChars) * TraceApiCharWidth();
        var anomalyWidth = string.IsNullOrEmpty(row.AnomalyText)
            ? 0 : 4 + row.AnomalyText.Length * TraceLogAnomalyCharacterWidth;
        return fixedWidth + row.IndentWidth + 24 + apiWidth + anomalyWidth + 8;
    }

    // Реальный шаг моноширинного шрифта строк трассы (Cascadia Mono 12):
    // замеряется один раз по эталонной строке; вне UI-потока — константа.
    private static double TraceApiCharWidth()
    {
        if (_traceApiCharWidth is { } cached)
            return cached;
        // Вне UI-потока TextBlock не создаём: на воркере проекции каждая
        // попытка — COM-активация не на том потоке, повторяется на
        // каждую строку (кэш при этом не заполняется) и на больших
        // трассах съедает всё время воркера. Реальный замер — только
        // на UI-потоке при первом вызове оттуда.
        if (Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread() is null)
            return TraceLogApiCharacterWidth;
        try
        {
            var block = new TextBlock
            {
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 12,
                Text = new string('M', 100)
            };
            block.Measure(new Windows.Foundation.Size(
                double.PositiveInfinity, double.PositiveInfinity));
            var measured = block.DesiredSize.Width / 100d;
            if (measured > 0)
            {
                _traceApiCharWidth = measured;
                return measured;
            }
        }
        catch (Exception)
        {
            // Замер доступен только на UI-потоке; вне его — оценка-константа.
        }
        return TraceLogApiCharacterWidth;
    }

    // Минимум ширины содержимого — требуемая ширина списка трассы
    // (ViewportWidth с вертикальной полосой): пока самая широкая строка
    // не превышает её,
    // ширина равна вьюпорту и горизонтальной прокрутки нет; широкая
    // строка растягивает содержимое до максимума по строкам. Запас под
    // вертикальную полосу (RightPaddingWidth) добавлен один раз — к
    // естественной ширине строк: так текст у правого края прокрутки
    // останавливается перед полосой, а диапазон прокрутки не растёт,
    // пока строки помещаются во вьюпорт. Заливка строки — ширина всего
    // содержимого, поэтому фон доходит до правого края списка.
    private static void UpdateTraceContentWidth(TraceThreadLogViewModel thread)
    {
        var requiredWidth = thread.ViewportWidth + thread.RightPaddingWidth;
        var contentWidth = thread.ViewportWidth;
        foreach (var row in thread.Rows)
        {
            var rowWidth = Math.Max(requiredWidth,
                TraceLogRowContentWidth(row) + thread.RightPaddingWidth);
            row.ContentWidth = rowWidth;
            contentWidth = Math.Max(contentWidth, rowWidth);
        }
        foreach (var row in thread.Rows)
            row.FillWidth = contentWidth;
        thread.ContentWidth = contentWidth;
    }

    private void UpdateTraceContentWidths()
    {
        foreach (var thread in TraceThreads)
            UpdateTraceContentWidth(thread);
    }

    private static bool IsTraceSessionOpener(string api) =>
        api is "user32!BeginPaint" or "user32!GetDC" or "user32!GetDCEx" or "gdi32!CreateCompatibleDC";

    private static bool IsTraceSessionCloser(string api) =>
        api is "user32!EndPaint" or "user32!ReleaseDC" or "gdi32!DeleteDC";

    private sealed class TraceSessionBuildContext
    {
        public int Id { get; init; }
        public int OpenerIndex { get; init; }
        public int CloserIndex { get; set; } = -1;
        public long Hdc { get; init; }
        public long Hwnd { get; init; }
        public uint ThreadId { get; init; }
        public TraceSessionKind Kind { get; init; }
        public int CallDepth { get; init; }
        public bool HasCallDepth { get; init; }
        public TraceSessionBuildContext? Parent { get; init; }
        public bool FromUxTheme { get; init; }
    }

    // All values are captured on the UI thread before a worker builds the
    // projection. In particular, MRT resources are never accessed off-UI.
    private sealed record TraceLogBuildOptions(
        double NumberWidth, double TimeWidth, double ModuleWidth,
        string ThreadHeaderFormat, string UnmatchedCloserText, string UnclosedSessionText,
        string CachedDcText, CultureInfo Culture, TraceLogTimeAnchor TimeAnchor);

    private TraceLogBuildOptions CurrentTraceLogBuildOptions() => new(
        _logNumberWidth, _logTimeWidth, _logModuleWidth,
        T("Trace_ThreadHeaderFormat"), T("Trace_LogUnmatchedCloser"), T("Trace_LogUnclosedSession"), T("Trace_LogCachedDc"),
        CultureInfo.CurrentCulture, _traceLogTimeAnchor ??= TraceLogTimeAnchor.Capture());

    private static TraceSessionKind TraceSessionKindForApi(string api) =>
        api is "user32!BeginPaint" or "user32!EndPaint" ? TraceSessionKind.Paint :
        api is "user32!GetDC" or "user32!GetDCEx" or "user32!ReleaseDC" ? TraceSessionKind.GetDc :
        api is "gdi32!CreateCompatibleDC" or "gdi32!DeleteDC" ? TraceSessionKind.CompatDc :
        TraceSessionKind.None;

    // Current ApiProbe records have a real owner HWND. Older PaintTrace
    // records do not, and retain their legacy session fallback below.
    private static bool HasNativeTraceContext(TraceRawEntry entry) => entry.Hwnd != 0;

    // Сырые записи ApiProbe и текущего PaintTrace содержат глубину вложенного
    // детура (post-order: дочерний вызов записывается раньше родителя).
    // Сначала восстанавливаем API-дерево отдельно для каждого потока, затем
    // применяем сессии по DC; legacy PaintTrace записи без depth используют
    // прежний session fallback.
    // Закрыватель сессии получает того же родителя, что и открыватель: их
    // левый отступ совпадает, а внутренние вызовы остаются на уровень ниже.
    private List<TraceThreadLogViewModel> BuildTraceLogProjection(
        IReadOnlyList<TraceRawEntry> raw, TraceLogBuildOptions options, IProgress<double>? progress = null)
    {
        // Plain model construction only. No TraceThreads, visual-tree, or
        // TreeView access belongs to this method: callers run it on a worker.
        var projection = new List<TraceThreadLogViewModel>();
        var count = raw.Count;
        if (count == 0)
            return projection;

        // Запись кольца может содержать несколько потоков. Сессия — это
        // (поток, HDC, тип сессии), а не только HDC: один и тот же числовой
        // DC в разных потоках или типах не должен закрывать чужую сессию.
        var rootsByThread = new Dictionary<uint, List<TraceLogNode>>();
        foreach (var entry in raw)
        {
            if (!rootsByThread.ContainsKey(entry.ThreadId))
                rootsByThread[entry.ThreadId] = [];
        }

        var contexts = new int[count];
        var ownSessions = new int[count];
        var openers = new bool[count];
        var closers = new bool[count];
        var openerForCloser = new int[count];
        var exactHdc = new bool[count];
        var unmatchedCloserCandidates = new int[count];
        Array.Fill(contexts, -1);
        Array.Fill(ownSessions, -1);
        Array.Fill(openerForCloser, -1);
        Array.Fill(unmatchedCloserCandidates, -1);

        var sessions = new List<TraceSessionBuildContext>();
        // HDC может быть повторно использован ОС. Ключ включает тип
        // сессии, поэтому DeleteDC не может закрыть BeginPaint с тем же
        // числовым значением, а EndPaint не теряет свою пару. Значение —
        // стек: вложенные BeginPaint с одинаковым HDC не должны вытеснять
        // друг друга, как и в native g_stack.
        var activeByDc = new Dictionary<(uint ThreadId, long Hdc, TraceSessionKind Kind), List<TraceSessionBuildContext>>();
        var activeByThread = new Dictionary<uint, List<TraceSessionBuildContext>>();

        List<TraceSessionBuildContext> ActiveList(uint threadId)
        {
            if (!activeByThread.TryGetValue(threadId, out var list))
            {
                list = [];
                activeByThread[threadId] = list;
            }
            return list;
        }

        void RemoveSession(TraceSessionBuildContext session)
        {
            var sessionKey = (session.ThreadId, session.Hdc, session.Kind);
            if (activeByDc.TryGetValue(sessionKey, out var keySessions))
            {
                keySessions.Remove(session);
                if (keySessions.Count == 0)
                    activeByDc.Remove(sessionKey);
            }
            if (!activeByThread.TryGetValue(session.ThreadId, out var list))
                return;
            var index = list.IndexOf(session);
            if (index < 0)
                return;
            // Match native PopSession: remove only the matching HDC entry.
            // Later sessions remain active and retain their relative order.
            list.RemoveAt(index);
        }

        bool NativeKindMatch(TraceRawEntry entry, TraceSessionBuildContext candidate) =>
            (entry.SessionFromCompatDc && candidate.Kind == TraceSessionKind.CompatDc) ||
            (entry.SessionFromGetDc && candidate.Kind == TraceSessionKind.GetDc);

        for (var i = 0; i < count; ++i)
        {
            // Первый проход по записям — основной объём работы: отчёт о прогрессе
            // (0..0.9) раз в 4096 записей для оценки оставшегося времени.
            if ((i & 4095) == 0)
                progress?.Report(0.75 * i / count);
            var entry = raw[i];
            var threadSessions = ActiveList(entry.ThreadId);
            if (IsTraceSessionOpener(entry.Api) && entry.Hdc != 0)
            {
                var sessionKey = (entry.ThreadId, entry.Hdc, TraceSessionKindForApi(entry.Api));
                var hasCallDepth = raw[i].HasCallDepth;
                var callDepth = hasCallDepth ? raw[i].CallDepth : 0;
                if (activeByDc.TryGetValue(sessionKey, out var existingSessions))
                {
                    // A different depth is evidence of a nested opener, not
                    // stale HDC reuse. Legacy records without depth retain the
                    // previous eviction behavior.
                    var stale = existingSessions.LastOrDefault(candidate =>
                        !hasCallDepth || !candidate.HasCallDepth || candidate.CallDepth == callDepth);
                    if (stale is not null)
                        RemoveSession(stale);
                }
                var hasNativeContext = HasNativeTraceContext(entry);
                TraceSessionBuildContext? parent = null;
                if (!hasCallDepth || !hasNativeContext)
                {
                    // Legacy records retain the original last-active-session
                    // fallback. Owner-aware nesting is only for current records.
                    parent = threadSessions.Count > 0 ? threadSessions[^1] : null;
                }
                else
                {
                    // Without a post-order API parent, a CompatDC opener belongs
                    // to the active session with the same native owner: it is
                    // created from that session's DC, so it stays nested.
                    // Paint/GetDC openers take their HWND as the argument and
                    // never consume the active session's DC; in the factual
                    // per-thread sequence they are the next sibling session
                    // (for example a complete GetDCEx block between two calls
                    // of an earlier GetDCEx session that merely still holds
                    // its DC), not a sub-session of it. The only HWND-arg
                    // parent retained here is a same-kind session with the
                    // same HDC, where post-order recording emitted the inner
                    // opener before the outer one. A CompatDC prefers a window-DC
                    // (Paint/GetDC) parent over a still-active cached CompatDC:
                    // chaining successive buffered-paint frames into each other
                    // grew tree depth per frame and hung row building on large
                    // Scroll traces. Depth and insertion order only break ties
                    // between owners' active sessions; they do not reorder the
                    // captured ring.
                    var entryKind = TraceSessionKindForApi(entry.Api);
                    // Линейный максимум по прежнему кортежу ключей вместо
                    // сортировки активных сессий на каждый opener: на полных
                    // кольцах (16384 записи, тысячи незакрытых сессий)
                    // сортировка давала квадратичный взрыв и вешала проекцию.
                    var bestCompatKey = -1;
                    var bestDepthLeKey = -1;
                    var bestDepthValue = -1;
                    var bestId = -1;
                    foreach (var candidate in threadSessions)
                    {
                        if (candidate.Hwnd != entry.Hwnd)
                            continue;
                        if (entryKind != TraceSessionKind.CompatDc &&
                            !(candidate.Kind == entryKind && candidate.Hdc == entry.Hdc))
                            continue;
                        var compatKey = entryKind == TraceSessionKind.CompatDc &&
                                        candidate.Kind == TraceSessionKind.CompatDc ? 0 : 1;
                        var depthLeKey = candidate.CallDepth <= callDepth ? 1 : 0;
                        var depthValue = candidate.HasCallDepth ? candidate.CallDepth : -1;
                        if (compatKey > bestCompatKey ||
                            (compatKey == bestCompatKey && depthLeKey > bestDepthLeKey) ||
                            (compatKey == bestCompatKey && depthLeKey == bestDepthLeKey &&
                             depthValue > bestDepthValue) ||
                            (compatKey == bestCompatKey && depthLeKey == bestDepthLeKey &&
                             depthValue == bestDepthValue && candidate.Id > bestId))
                        {
                            parent = candidate;
                            bestCompatKey = compatKey;
                            bestDepthLeKey = depthLeKey;
                            bestDepthValue = depthValue;
                            bestId = candidate.Id;
                        }
                    }
                }
                var session = new TraceSessionBuildContext
                {
                    Id = sessions.Count,
                    OpenerIndex = i,
                    Hdc = entry.Hdc,
                    Hwnd = entry.Hwnd,
                    ThreadId = entry.ThreadId,
                    Kind = TraceSessionKindForApi(entry.Api),
                    CallDepth = callDepth,
                    HasCallDepth = hasCallDepth,
                    Parent = parent,
                    FromUxTheme = entry.Caller.EndsWith("uxtheme.dll", StringComparison.OrdinalIgnoreCase),
                };
                sessions.Add(session);
                if (!activeByDc.TryGetValue(sessionKey, out var activeSessions))
                {
                    activeSessions = [];
                    activeByDc[sessionKey] = activeSessions;
                }
                activeSessions.Add(session);
                threadSessions.Add(session);
                openers[i] = true;
                ownSessions[i] = session.Id;
                contexts[i] = parent?.Id ?? -1;
            }
            else if (IsTraceSessionCloser(entry.Api))
            {
                // Все closer помечаются как closer, но связываются только с
                // активным opener того же (ThreadId, HDC, типа сессии).
                // Отсутствие пары — аномалия, а не повод использовать opener другого потока.
                closers[i] = true;
                var sessionKey = (entry.ThreadId, entry.Hdc, TraceSessionKindForApi(entry.Api));
                TraceSessionBuildContext? matchedSession = null;
                var candidateCount = 0;
                if (entry.Hdc != 0 && activeByDc.TryGetValue(sessionKey, out var candidates) &&
                    candidates.Count > 0)
                {
                    candidateCount = candidates.Count;
                    // Match native PopSession. The closer's own depth is the
                    // strongest identity for nested openers sharing an HDC.
                    // A single depth-aware candidate is also unambiguous when
                    // the caller closes from another detour depth. Multiple
                    // candidates without an exact depth stay anomalous rather
                    // than being paired by insertion order. Legacy records
                    // without depth retain the old last-matching fallback.
                    if (entry.HasCallDepth)
                        matchedSession = candidates.LastOrDefault(candidate =>
                            candidate.HasCallDepth && candidate.CallDepth == entry.CallDepth);
                    if (matchedSession is null && candidates.Count == 1 && candidates[0].HasCallDepth)
                        matchedSession = candidates[0];
                    if (matchedSession is null &&
                        (!entry.HasCallDepth || candidates.All(candidate => !candidate.HasCallDepth)))
                        matchedSession = candidates[^1];
                }
                if (matchedSession is not null)
                {
                    openerForCloser[i] = matchedSession.OpenerIndex;
                    matchedSession.CloserIndex = i;
                    ownSessions[i] = matchedSession.Id;
                    contexts[i] = matchedSession.Parent?.Id ?? -1;
                    RemoveSession(matchedSession);
                }
                else
                {
                    unmatchedCloserCandidates[i] = candidateCount;
                }
            }
            else
            {
                TraceSessionBuildContext? session = null;
                var hasNativeContext = HasNativeTraceContext(entry);
                if (!entry.HasCallDepth || !hasNativeContext)
                {
                    // Legacy records keep the established last-HDC/outer-session
                    // fallback. Current records use the actual call HDC first.
                    if (entry.Hdc != 0)
                    {
                        for (var s = threadSessions.Count - 1; s >= 0; --s)
                        {
                            var candidate = threadSessions[s];
                            if (candidate.Hdc != entry.Hdc)
                                continue;
                            if (session is null)
                                session = candidate;
                            if (entry.HasCallDepth && candidate.HasCallDepth &&
                                candidate.CallDepth == entry.CallDepth)
                            {
                                session = candidate;
                                break;
                            }
                        }
                    }
                    else if (threadSessions.Count > 0)
                        session = threadSessions[^1];
                    if (session is null && entry.Hdc != 0 && threadSessions.Count > 0)
                        session = threadSessions[0];
                }
                else
                {
                    // HDC is stronger than the native top-session flag. That flag
                    // can describe a stale CompatDC after the DC was closed; use
                    // it only to break ties between sessions with the same HDC.
                    // Линейный максимум по прежнему кортежу ключей вместо
                    // Where+OrderBy на каждую запись (см. выбор родителя выше).
                    TraceSessionBuildContext? bestExact = null;
                    var bestExactDepthKey = -1;
                    var bestExactHwndKey = -1;
                    var bestExactKindKey = -1;
                    var bestExactId = -1;
                    if (entry.Hdc != 0)
                    {
                        foreach (var candidate in threadSessions)
                        {
                            if (candidate.Hdc != entry.Hdc)
                                continue;
                            var depthKey = candidate.HasCallDepth &&
                                           candidate.CallDepth == entry.CallDepth ? 1 : 0;
                            var hwndKey = candidate.Hwnd == entry.Hwnd ? 1 : 0;
                            var kindKey = NativeKindMatch(entry, candidate) ? 1 : 0;
                            if (bestExact is null ||
                                depthKey > bestExactDepthKey ||
                                (depthKey == bestExactDepthKey && hwndKey > bestExactHwndKey) ||
                                (depthKey == bestExactDepthKey && hwndKey == bestExactHwndKey &&
                                 kindKey > bestExactKindKey) ||
                                (depthKey == bestExactDepthKey && hwndKey == bestExactHwndKey &&
                                 kindKey == bestExactKindKey && candidate.Id > bestExactId))
                            {
                                bestExact = candidate;
                                bestExactDepthKey = depthKey;
                                bestExactHwndKey = hwndKey;
                                bestExactKindKey = kindKey;
                                bestExactId = candidate.Id;
                            }
                        }
                    }
                    if (bestExact is not null)
                    {
                        session = bestExact;
                        exactHdc[i] = true;
                    }
                    else
                    {
                        // No retained opener has this HDC. Keep a conservative
                        // active-session fallback for now; the API-parent pass
                        // below can replace it when the ring starts mid-session.
                        var bestScore = int.MinValue;
                        foreach (var candidate in threadSessions)
                        {
                            var score = 0;
                            if (entry.Hwnd != 0 && candidate.Hwnd != 0)
                                score += candidate.Hwnd == entry.Hwnd ? 4 : -6;
                            if (NativeKindMatch(entry, candidate))
                                score += 6;
                            if (entry.HasCallDepth && candidate.HasCallDepth &&
                                candidate.CallDepth == entry.CallDepth)
                                score += 2;
                            // Later insertion wins an exact tie, matching the
                            // legacy last-active-session fallback.
                            if (score >= bestScore)
                            {
                                bestScore = score;
                                session = candidate;
                            }
                        }
                    }
                }
                if (session is not null)
                {
                    ownSessions[i] = session.Id;
                    contexts[i] = session.Id;
                }
            }
        }

        StudioLog.Info($"trace log projection sessions done sessions={sessions.Count}");

        // Диагностика хвостов без пары (например, ReleaseDC в конце трассы):
        // лог показывает, это переполнение/граница снимка (кандидатов нет),
        // конфликт глубины (кандидаты того же потока есть), или открыватель
        // живёт в другом потоке (кандидат того же HDC/типа в любом потоке).
        var unmatchedClosers = new List<int>();
        var unclosedOpeners = new List<int>();
        for (var i = 0; i < count; ++i)
        {
            if (closers[i] && openerForCloser[i] < 0)
                unmatchedClosers.Add(i);
            else if (openers[i] && ownSessions[i] >= 0 &&
                     sessions[ownSessions[i]].CloserIndex < 0 &&
                     !(sessions[ownSessions[i]].Kind == TraceSessionKind.CompatDc &&
                       sessions[ownSessions[i]].FromUxTheme))
                unclosedOpeners.Add(i);
        }
        if (unmatchedClosers.Count > 0 || unclosedOpeners.Count > 0)
        {
            string FormatSessionExample(int index, bool unmatched)
            {
                var exampleEntry = raw[index];
                var anyThreadCandidates = unmatched
                    ? sessions.Count(candidate =>
                        candidate.Hdc == exampleEntry.Hdc &&
                        candidate.Kind == TraceSessionKindForApi(exampleEntry.Api))
                    : 0;
                return $"{exampleEntry.Api}@{index}/tid={exampleEntry.ThreadId}/hdc=0x{exampleEntry.Hdc:X}" +
                       $"/depth={(exampleEntry.HasCallDepth ? exampleEntry.CallDepth.ToString() : -1)}" +
                       (unmatched
                           ? $"/candSame={unmatchedCloserCandidates[index]}/candAny={anyThreadCandidates}"
                           : "");
            }

            StudioLog.Info(
                $"trace log projection session anomalies unmatched={unmatchedClosers.Count} " +
                $"unclosed={unclosedOpeners.Count} " +
                $"unmatchedEx=[{string.Join(" ", unmatchedClosers.Take(8).Select(index => FormatSessionExample(index, true)))}] " +
                $"unclosedEx=[{string.Join(" ", unclosedOpeners.Take(8).Select(index => FormatSessionExample(index, false)))}]");
        }
        int DepthAt(int index) => Math.Max(0, raw[index].CallDepth);

        // Обратный post-order обход: родитель с глубиной d-1 всегда
        // встречается позже в исходном кольце. Стеки отдельно по threadId
        // не дают прикрепить вызов другого потока как дочерний.
        var apiParents = new int[count];
        Array.Fill(apiParents, -1);
        var apiStacks = new Dictionary<uint, List<int>>();
        for (var i = count - 1; i >= 0; --i)
        {
            // ApiProbe and current PaintTrace entries are post-order and carry
            // depth. Legacy PaintTrace records without depth remain in the
            // ring, but must not pop the depth-aware post-order stack: doing
            // so would detach later API parents in a mixed old/new capture.
            if (!raw[i].HasCallDepth)
                continue;
            var threadId = raw[i].ThreadId;
            if (!apiStacks.TryGetValue(threadId, out var stack))
            {
                stack = [];
                apiStacks[threadId] = stack;
            }
            var depth = DepthAt(i);
            while (stack.Count > 0 && DepthAt(stack[^1]) >= depth)
                stack.RemoveAt(stack.Count - 1);
            if (depth > 0 && stack.Count > 0)
                apiParents[i] = stack[^1];
            stack.Add(i);
        }

        int ResolvedSession(int index, HashSet<int>? seen = null)
        {
            if (index < 0)
                return -1;
            seen ??= new HashSet<int>();
            if (!seen.Add(index))
                return -1;
            var useApiParent = !openers[index] && !closers[index] && !exactHdc[index] &&
                               raw[index].HasCallDepth && HasNativeTraceContext(raw[index]);
            if (useApiParent)
            {
                var parentSession = ResolvedSession(apiParents[index], seen);
                if (parentSession >= 0)
                    return parentSession;
            }
            return ownSessions[index];
        }

        // A call with an unknown HDC can still belong to the session represented
        // by its API parent when no active session was selected for it above.
        // This matters when a post-order ring starts before the opening
        // BeginPaint. A forward-selected session is replaced only when the
        // call's own HDC is exactly the API parent's HDC (for example, calls
        // using a BeginPaint DC before the BeginPaint record is emitted):
        // an unrelated following depth-0 sibling must not steal a DC-less
        // call (such as a compat-flagged GetSysColorBrush between memDC
        // calls) from the session selected by its native hints.
        for (var i = 0; i < count; ++i)
        {
            if (!openers[i] && !closers[i] && !exactHdc[i] && raw[i].HasCallDepth &&
                HasNativeTraceContext(raw[i]) && apiParents[i] >= 0)
            {
                var parentSession = ResolvedSession(apiParents[i]);
                var apiParentHdcMatch = parentSession >= 0 && raw[i].Hdc != 0 &&
                                        raw[i].Hdc == raw[apiParents[i]].Hdc;
                if (parentSession >= 0 && (ownSessions[i] < 0 || apiParentHdcMatch))
                {
                    ownSessions[i] = parentSession;
                    contexts[i] = parentSession;
                }
            }
        }

        var parents = new int[count];
        Array.Fill(parents, -2); // -2 — ещё не назначен
        bool CreatesCycle(int node, int parent)
        {
            if (parent < 0)
                return false;
            var seen = new HashSet<int>();
            var current = parent;
            while (current >= 0)
            {
                if (current == node || !seen.Add(current))
                    return true;
                var next = parents[current];
                current = next == -2 ? -1 : next;
            }
            return false;
        }

        for (var i = 0; i < count; ++i)
        {
            var entry = raw[i];
            var parent = -1;
            var hasCallDepth = entry.HasCallDepth;
            var hasNativeContext = HasNativeTraceContext(entry);
            var candidate = apiParents[i];
            var context = contexts[i];
            var matchedCloser = openers[i] && ownSessions[i] >= 0
                ? sessions[ownSessions[i]].CloserIndex
                : -1;
            var validApiParent = candidate >= 0 && candidate != matchedCloser &&
                                 raw[candidate].ThreadId == entry.ThreadId;
            if (closers[i] && openerForCloser[i] >= 0)
            {
                // Close принадлежит той же сессии, что и open. Делаем его
                // последним child open: native collapse тогда скрывает и
                // внутренние вызовы, и закрыватель, без отдельного sibling.
                parent = openerForCloser[i];
            }
            else if (closers[i])
            {
                // Unmatched closer остаётся отдельной аномальной корневой
                // строкой; он не наследует сессию или API-родителя, которые
                // могли бы создать ложное впечатление о паре.
                parent = -1;
            }
            else if (!hasCallDepth || !hasNativeContext)
            {
                // Legacy records retain the original context check and
                // active-session fallback.
                if (validApiParent &&
                    (hasCallDepth || context < 0 || contexts[candidate] == context))
                    parent = candidate;
                else if (ownSessions[i] >= 0)
                {
                    if (openers[i] && contexts[i] >= 0)
                        parent = sessions[contexts[i]].OpenerIndex;
                    else if (!openers[i])
                        parent = sessions[ownSessions[i]].OpenerIndex;
                }
            }
            else if (openers[i])
            {
                // An opener belongs to the session selected for it by the
                // forward (ThreadId, HDC, kind) pass, not automatically to its
                // post-order API parent. The reverse depth stack attaches
                // every depth>=1 record to the next shallower record, so an
                // independent session that merely precedes a later depth-0
                // opener (for example a complete GetDCEx/ReleaseDC block with
                // its own HDC before a BeginPaint record) would otherwise be
                // grafted inside that later session. The forward pass likewise
                // keeps HWND-arg Paint/GetDC sessions as sequence siblings
                // rather than nested by DC lifetime alone (a GetDCEx block
                // acquired while an earlier GetDCEx DC is still held is a
                // sibling root; only CompatDC stays nested via its source
                // DC). The API parent is kept
                // only with positive evidence of true post-order nesting:
                // it resolves to the opener's parent session, the forward
                // pass recorded it as a child of this opener (the outer
                // opener emitted after the inner one), or it is an opener
                // with the same HDC and session kind. The cycle guard below
                // turns the forward-parent fallback into a root when the
                // API parent already claims this opener as its parent.
                var ownSession = ownSessions[i] >= 0 ? sessions[ownSessions[i]] : null;
                var candidateSession = validApiParent ? ResolvedSession(candidate) : -1;
                var candidateSessionInfo = candidateSession >= 0 ? sessions[candidateSession] : null;
                var useApiParent = validApiParent && ownSession is not null && (
                    candidateSession == contexts[i] ||
                    candidateSessionInfo?.Parent == ownSession ||
                    (candidateSessionInfo is not null &&
                     candidateSessionInfo.OpenerIndex == candidate &&
                     candidateSessionInfo.Hdc == entry.Hdc &&
                     candidateSessionInfo.Kind == TraceSessionKindForApi(entry.Api)));
                if (useApiParent)
                    parent = candidate;
                else if (ownSession?.Parent is { } openerParent)
                    parent = openerParent.OpenerIndex;
            }
            else if (ownSessions[i] >= 0)
            {
                // Ordinary calls stay in the session selected by their HDC. An
                // API parent is retained only when it represents that same
                // session; otherwise it would pull a memory-DC call into an
                // outer Paint branch.
                var candidateSession = validApiParent ? ResolvedSession(candidate) : -1;
                if (validApiParent && candidateSession == ownSessions[i])
                    parent = candidate;
                else
                    parent = sessions[ownSessions[i]].OpenerIndex;
            }
            else if (validApiParent)
            {
                parent = candidate;
            }

            if (parent == i || CreatesCycle(i, parent))
            {
                parent = -1;
                if (closers[i] && openerForCloser[i] >= 0)
                    parent = parents[openerForCloser[i]];
                else if (ownSessions[i] >= 0 &&
                         !(hasCallDepth && hasNativeContext) && !closers[i])
                {
                    if (openers[i] && contexts[i] >= 0)
                        parent = sessions[contexts[i]].OpenerIndex;
                    else if (!openers[i])
                        parent = sessions[ownSessions[i]].OpenerIndex;
                }
                if (parent == i || parent == -2 || CreatesCycle(i, parent))
                    parent = -1;
            }
            parents[i] = parent;
        }

        StudioLog.Info("trace log projection parents done");
        var nodes = new TraceLogNode[count];
        for (var i = 0; i < count; ++i)
        {
            var sessionKind = TraceSessionKindForApi(raw[i].Api);
            // Ordinary non-root rows inherit their API parent's session in
            // BuildTraceLogRow. Assigning an HDC-derived kind here as well
            // would recolor one API branch with several session backgrounds.
            // Root rows still need their selected native session context.
            if (sessionKind == TraceSessionKind.None && parents[i] < 0 && ownSessions[i] >= 0)
                sessionKind = sessions[ownSessions[i]].Kind;
            var isUnmatchedCloser = closers[i] && openerForCloser[i] < 0;
            var isUnclosed = openers[i] && ownSessions[i] >= 0 &&
                             sessions[ownSessions[i]].CloserIndex < 0;
            // uxtheme buffered paint возвращает DC в кэш потока вместо
            // DeleteDC: такой CompatDC физически живёт дольше снимка.
            // Сессия при этом завершена логически (EndBufferedPaint внутри
            // paint-сессии) — помечаем кэшированной, а не оборванной.
            var isBufferedCacheDc = isUnclosed &&
                                    sessions[ownSessions[i]].Kind == TraceSessionKind.CompatDc &&
                                    sessions[ownSessions[i]].FromUxTheme;
            nodes[i] = new TraceLogNode
            {
                Entry = raw[i],
                RawIndex = i,
                IsCloser = IsTraceSessionCloser(raw[i].Api),
                SessionKind = sessionKind,
                IsUnmatchedCloser = isUnmatchedCloser,
                IsUnclosed = isUnclosed && !isBufferedCacheDc,
                IsBufferedCacheDc = isBufferedCacheDc,
                IsAnomalous = isUnmatchedCloser || (isUnclosed && !isBufferedCacheDc),
            };
        }
        foreach (var session in sessions)
        {
            if (session.CloserIndex < 0 ||
                raw[session.OpenerIndex].ThreadId != raw[session.CloserIndex].ThreadId ||
                raw[session.OpenerIndex].Hdc != raw[session.CloserIndex].Hdc ||
                TraceSessionKindForApi(raw[session.OpenerIndex].Api) !=
                TraceSessionKindForApi(raw[session.CloserIndex].Api))
                continue;
            nodes[session.OpenerIndex].SessionCloser = nodes[session.CloserIndex];
            nodes[session.CloserIndex].SessionOpener = nodes[session.OpenerIndex];
        }

        // Итерация по исходному порядку сохраняет порядок братьев. Родитель
        // API может иметь больший RawIndex (post-order), но это не меняет
        // порядок его уже собранных дочерних узлов. Даже защитная проверка
        // не позволяет прикрепить узел к родителю другого ThreadId.
        for (var i = 0; i < count; ++i)
        {
            var parent = parents[i];
            if (parent >= 0 && raw[parent].ThreadId == raw[i].ThreadId)
                nodes[parent].Children.Add(nodes[i]);
            else
                rootsByThread[raw[i].ThreadId].Add(nodes[i]);
        }

        StudioLog.Info("trace log projection nodes done");
        foreach (var pair in rootsByThread.OrderBy(p => p.Key))
        {
            var thread = new TraceThreadLogViewModel
            {
                ThreadId = pair.Key,
                Header = string.Format(options.Culture, options.ThreadHeaderFormat, pair.Key),
            };
            thread.Roots.AddRange(pair.Value);
            projection.Add(thread);
            BuildTraceLogRows(thread, options);
            StudioLog.Info($"trace log projection rows done thread={pair.Key} rows={thread.Rows.Count} maxLevel={(thread.Rows.Count == 0 ? 0 : thread.Rows.Max(row => row.Level))}");
        }
        return projection;
    }

    // Автоматический режим: снимок делится на трассы потоков; дерево — лениво (см. выше).
    private async Task RefreshTraceLog(IReadOnlyList<TraceRawEntry> raw, bool activateStudioBeforeAnalysis = false,
        IProgress<double>? progress = null)
    {
        // Разбор зондовой трассы стартует с активной студией: пользователь
        // только что работал в исследуемом окне, и проекция должна
        // открыться перед глазами, а не под чужим окном.
        if (activateStudioBeforeAnalysis)
            ActivateStudioWindowBeforeAnalysis();
        ReplaceTraceStore(raw);
        // Дерево строится только при виде «дерево»; при виде «список» оно строится
        // при переключении (SetTraceViewAsync), когда версия трассы отличается.
        if (_traceView == TraceViewKind.Tree)
            await BuildTreeFromTracesAsync(progress);
    }

    // Дерево: каждый поток строится из своей трассы (без общего снимка).
    // Вызывается только при переключении на дерево или после автоматического разбора.
    private async Task BuildTreeFromTracesAsync(IProgress<double>? progress = null)
    {
        // Capture the layout values and one wall-clock/uptime anchor on the UI
        // thread, then build the complete plain projection away from UI.
        _traceLogTimeAnchor = TraceLogTimeAnchor.Capture();
        var options = CurrentTraceLogBuildOptions();
        SetTraceAnalysisProgress(80);
        var traces = _threadTraces.ToList();
        var total = Math.Max(1, _traceTotal);
        StudioLog.Info($"trace log projection start threads={traces.Count} raw={_traceTotal}");
        var projectionWatch = System.Diagnostics.Stopwatch.StartNew();
        // Проекции потоков независимы (каждая — только своя трасса, без UI),
        // поэтому строятся параллельно на пуле потоков. Результаты складываются
        // по индексу, порядок вкладок совпадает с порядком потоков.
        var parts = new List<TraceThreadLogViewModel>[traces.Count];
        var done = 0L;
        var tasks = new Task[traces.Count];
        for (var i = 0; i < traces.Count; i++)
        {
            var index = i;
            var entries = traces[i].Entries;
            tasks[i] = Task.Run(() =>
            {
                parts[index] = BuildTraceLogProjection(entries, options);
                var now = Interlocked.Add(ref done, entries.Count);
                progress?.Report(0.75 * now / total);
            });
        }
        await Task.WhenAll(tasks);
        var projection = new List<TraceThreadLogViewModel>();
        foreach (var part in parts)
            projection.AddRange(part);
        StudioLog.Info($"trace log projection built threads={traces.Count} raw={_traceTotal} ms={projectionWatch.ElapsedMilliseconds}");
        SetTraceAnalysisProgress(92);
        var applyWatch = System.Diagnostics.Stopwatch.StartNew();
        _traceView = TraceViewKind.Tree;
        progress?.Report(0.75);
        ApplyTraceLogProjection(projection);
        // Версия ставится после применения: очистка вкладок её сбрасывает.
        _treeBuiltVersion = _traceVersion;
        // Деревья всех вкладок строятся здесь же, под шторкой (не при переключении вкладки).
        await BuildAllThreadTreesUnderVeilAsync(progress);
        UpdateCustomStatus();
        StudioLog.Info($"trace log applied ms={applyWatch.ElapsedMilliseconds}");
    }

    private void ActivateStudioWindowBeforeAnalysis() => ActivateStudioWindow("before trace analysis");

    // Окно студии — в foreground штатными средствами, синхронно на
    // вызывающем потоке. Главный путь — рабочий поток зонда в конце
    // сбора, сразу после выключения записи, раньше стабильного
    // ожидания, снапшота кольца, разморозки мыши и разбора
    // (см. ProbeTraceClient.TraceCore): UI-поток в этот момент занят
    // продолжением работы, поэтому никакой зависимости от него — ни
    // маршалинга в DispatcherQueue, ни WinUI Activate() (препятствия на
    // пути активации), ни topmost-банды, ни фоновой задачи (её
    // планирование добавляло десятки мс и окно приходило уже вместе с
    // построенным UI). Только стандартная последовательность: restore
    // свёрнутого окна, затем NativeMethods.TryActivateWindow
    // (BringWindowToTop + AttachThreadInput + SetForegroundWindow, при
    // foreground-lock — синтетический Alt). Один проход без ретраев и
    // таймеров; Win32-вызовы быстрые и не требуют message pump.
    private IntPtr _studioHwnd;
    private int _studioActivationRunning;

    private void ActivateStudioWindow(string reason)
    {
        var hwnd = ResolveStudioHwnd();
        if (hwnd == IntPtr.Zero || NativeMethods.GetForegroundWindow() == hwnd)
            return;
        if (Interlocked.Exchange(ref _studioActivationRunning, 1) != 0)
            return;
        // Синхронно на вызывающем потоке: с рабочего потока зонда это
        // гарантирует foreground до разбора и построения UI; с UI-потока
        // (RefreshTraceLog) — до начала проекции, без очереди Dispatcher.
        ActivateStudioWindowCore(hwnd, reason);
    }

    private void ActivateStudioWindowCore(IntPtr hwnd, string reason)
    {
        try
        {
            if (NativeMethods.IsIconic(hwnd))
            {
                // Свёрнутое окно SetForegroundWindow «активирует» невидимо:
                // окно становится foreground, оставаясь минимизированным.
                NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
                StudioLog.Info("studio window restored from minimized before activation");
            }
            var activated = NativeMethods.TryActivateWindow(hwnd);
            var foreground = NativeMethods.GetForegroundWindow();
            StudioLog.Info($"studio window activated ({reason}) ok={activated} " +
                           $"foreground=0x{foreground.ToInt64():X} studio=0x{hwnd.ToInt64():X}");
            if (!activated)
                StudioLog.Warn($"studio window activation not accepted ({reason}) foreground=0x{foreground.ToInt64():X}");
        }
        catch (Exception ex)
        {
            StudioLog.Warn("studio window activation failed: " + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _studioActivationRunning, 0);
        }
    }

    // HWND кэшируется на UI-потоке при старте: активация идёт с рабочего
    // потока зонда, а WinRT-интероп окна оттуда вызывать нельзя.
    private IntPtr ResolveStudioHwnd()
    {
        if (_studioHwnd != IntPtr.Zero)
            return _studioHwnd;
        try
        {
            if (DispatcherQueue.HasThreadAccess)
                _studioHwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        }
        catch
        {
        }
        return _studioHwnd;
    }

    // Опция «Активировать окно перед трассировкой»: верхнеуровневое
    // окно цели — в foreground до инжекта/снапшота и стимула, чтобы
    // перерисовка активации не попала в трассу, а окно не было
    // перекрыто/неактивно в момент стимула.
    private void ActivateTargetWindowBeforeTrace(WindowElement info)
    {
        if (!_activateWindowBeforeTrace)
            return;
        var root = NativeMethods.GetAncestor(info.Hwnd, NativeMethods.GA_ROOT);
        if (root == IntPtr.Zero)
            root = info.Hwnd;
        if (root == NativeMethods.GetForegroundWindow())
            return;
        var activated = NativeMethods.TryActivateWindow(root);
        StudioLog.Info($"trace target window activated root=0x{root.ToInt64():X} ok={activated}");
    }

    private void ApplyTraceLogProjection(IReadOnlyList<TraceThreadLogViewModel> projection)
    {
        ClearTraceThreads();
        foreach (var thread in projection)
            TraceThreads.Add(thread);
        UpdateTraceUiState();
        if (TraceThreads.Count > 0)
            TraceThreadTabView.SelectedIndex = 0;

        // Rows are already built by the worker. Only native containers and
        // layout remain here; do not call RebuildTraceLogRows and duplicate
        // the expensive model construction on the UI thread.
        // Сборка узлов — порциями (RebuildTraceTreeChunkedAsync), не блоком.
        foreach (var thread in TraceThreads)
        {
            foreach (var tree in FindTraceLogTrees(thread))
                EnqueueTraceTreeRebuild(tree, thread);
        }
        UpdateTraceUiState();
    }

    private static string TraceAnomalyText(TraceLogNode node) =>
        node.IsUnmatchedCloser ? T("Trace_LogUnmatchedCloser")
        : node.IsBufferedCacheDc ? T("Trace_LogCachedDc")
        : node.IsUnclosed ? T("Trace_LogUnclosedSession") : "";

    private void RefreshTraceLogLanguage()
    {
        foreach (var thread in TraceThreads)
        {
            thread.Header = F("Trace_ThreadHeaderFormat", thread.ThreadId);
            foreach (var row in thread.Rows)
                row.AnomalyText = TraceAnomalyText(row.Node);
            UpdateTraceContentWidth(thread);
        }
    }

    private void RebuildTraceLogRows(TraceThreadLogViewModel? onlyThread = null)
    {
        foreach (var thread in TraceThreads)
        {
            if (onlyThread is not null && !ReferenceEquals(thread, onlyThread))
                continue;

            // This method runs for a new raw capture, never for an expander
            // click. TreeView expands/collapses its existing RootNodes instead.
            BuildTraceLogRows(thread, CurrentTraceLogBuildOptions());
            foreach (var tree in FindTraceLogTrees(thread))
                RebuildTraceTree(tree, thread);
        }
    }

    private void BuildTraceLogRows(TraceThreadLogViewModel thread, TraceLogBuildOptions options)
    {
        thread.Rows.Clear();
        thread.RootRows.Clear();
        for (var i = 0; i < thread.Roots.Count; i++)
        {
            var row = BuildTraceLogRow(thread, thread.Roots[i],
                isLast: i == thread.Roots.Count - 1,
                ancestors: [], inheritedSession: TraceSessionKind.None, options: options);
            thread.RootRows.Add(row);
        }
        RenumberTraceRows(thread);
        TraceVisibleRows.Rebuild(thread);
        UpdateTraceContentWidth(thread);
    }

    private TraceLogRowViewModel BuildTraceLogRow(
        TraceThreadLogViewModel thread, TraceLogNode node, bool isLast,
        IReadOnlyList<bool> ancestors, TraceSessionKind inheritedSession,
        TraceLogBuildOptions options)
    {
        var session = node.SessionKind == TraceSessionKind.None ? inheritedSession : node.SessionKind;
        var guides = new List<TraceLogGuideCell>(ancestors.Count);
        // continues[i] = base || OR(ancestors[i..]) — суффиксный OR за O(depth)
        // вместо вложенного цикла: на глубоких цепочках сессий старый вариант
        // давал O(depth^2) на строку и вешал студию на Scroll-трассах.
        var continuesBase = node.HasChildren || !isLast;
        var suffixOr = new bool[ancestors.Count];
        var or = false;
        for (var i = ancestors.Count - 1; i >= 0; --i)
        {
            or |= ancestors[i];
            suffixOr[i] = continuesBase || or;
        }
        for (var i = 0; i < ancestors.Count; ++i)
        {
            var immediateParent = i == ancestors.Count - 1;
            // Keep the existing continuation rules for higher ancestor columns.
            // The immediate-parent column is different: its vertical ends at
            // this row's elbow when this is the last child. In particular, an
            // ancestor's later sibling must not add a bottom segment to EndPaint
            // (or to any other last child).
            var continues = suffixOr[i];
            guides.Add(new TraceLogGuideCell
            {
                ShowVertical = !immediateParent && continues,
                ShowTopVertical = immediateParent || !continues,
                // A last child has only the top half and the elbow. Its own
                // children use ShowParentStart in the separate expander slot.
                ShowBottomVertical = immediateParent && !isLast,
                ShowElbow = immediateParent,
            });
        }

        var apiText = FormatTraceLogApi(node.Entry);
        var (apiPrefix, apiTextBody, apiSuffix) = SplitTraceLogApiText(node.Entry, apiText);

        var row = new TraceLogRowViewModel
        {
            Node = node,
            Owner = thread,
            Number = 0, // assigned logically by RenumberTraceRows after the build
            TimeText = FormatTraceLogTime(node.Entry.Tick64, options.TimeAnchor),
            TimeAnchor = options.TimeAnchor,
            Module = string.IsNullOrEmpty(node.Entry.Caller) ? "—" : node.Entry.Caller,
            ApiText = apiText,
            ApiPrefix = apiPrefix,
            ApiTextBody = apiTextBody,
            ApiSuffix = apiSuffix,
            Level = ancestors.Count,
            SessionKind = session,
            AnomalyText = node.IsUnmatchedCloser ? options.UnmatchedCloserText
                : node.IsBufferedCacheDc ? options.CachedDcText
                : node.IsUnclosed ? options.UnclosedSessionText : "",
            NumberWidth = new GridLength(options.NumberWidth),
            TimeWidth = new GridLength(options.TimeWidth),
            ModuleWidth = new GridLength(options.ModuleWidth),
            // The closer's own parent column is represented by the expander
            // slot. Keep only the opener's ancestor guides here; the row
            // template draws the immediate-parent elbow in that slot.
            Guides = node.IsCloser
                ? guides.Take(Math.Max(0, ancestors.Count - 1)).ToList()
                : guides,
        };
        node.ViewRow = row;
        // Раскрыты только корни: глубже строки свёрнуты по умолчанию (см. TraceTreeExpandedLevels).
        if (node.HasChildren)
            node.Expanded = ancestors.Count < TraceTreeExpandedLevels;
        thread.Rows.Add(row);

        var childAncestors = new List<bool>(ancestors) { !isLast };
        for (var i = 0; i < node.Children.Count; i++)
        {
            var child = BuildTraceLogRow(thread, node.Children[i],
                isLast: i == node.Children.Count - 1,
                ancestors: childAncestors, inheritedSession: session, options: options);
            child.Parent = row;
            row.Children.Add(child);
        }
        return row;
    }

    private static List<TraceLogRowViewModel> GetVisibleTraceRows(TraceThreadLogViewModel thread)
    {
        var result = new List<TraceLogRowViewModel>();
        void Visit(TraceLogRowViewModel row)
        {
            result.Add(row);
            // Close is the last child of its opener. A collapsed opener
            // therefore hides the complete API branch and its close together.
            if (!row.Node.Expanded)
                return;
            foreach (var child in row.Children)
                Visit(child);
        }
        foreach (var root in thread.RootRows)
            Visit(root);
        return result;
    }

    private static void RenumberTraceRows(TraceThreadLogViewModel thread)
    {
        // Number is the logical pre-order position (parent before its
        // descendants), assigned over the full Rows list so collapsing a
        // branch never renumbers anything. It is deliberately NOT the raw
        // ring position: native detours record post-order (after the
        // original returns, for return values and session pairing), so
        // ring indices would show a parent numbered after all its
        // children. Rows are built parent-first (BuildTraceLogRow adds
        // the row, then recurses into children), so a plain sequential
        // walk is exactly the logical order.
        // Stripe parity is deliberately separate: it follows the rows that
        // are visible now, so hiding a branch cannot leave two equal colors
        // next to each other.
        var number = 0;
        foreach (var row in thread.Rows)
            row.Number = ++number;
        UpdateTraceRowStripes(thread);
    }

    private static void UpdateTraceRowStripes(TraceThreadLogViewModel thread,
        IReadOnlyList<TraceLogRowViewModel>? visibleRows = null)
    {
        // This is called for expansion changes, not for a new capture. Do not
        // clear Rows/RootNodes or rebuild the TreeView here: native containers
        // and the current scroll/animation state must remain intact. The
        // setter on IsAltRow updates only rows whose parity actually changed.
        // An explicit target list lets the stripe follow an animated toggle
        // without waiting for native containers to finish changing.
        var visible = visibleRows ?? GetVisibleTraceRows(thread);
        for (var i = 0; i < visible.Count; ++i)
            visible[i].IsAltRow = (i & 1) == 1;
    }

    private static TraceThreadLogViewModel? TraceThreadForTree(TreeView tree)
    {
        if (tree.DataContext is TraceThreadLogViewModel thread)
            return thread;
        if (tree.Tag is TraceThreadLogViewModel taggedThread)
            return taggedThread;
        return FindAncestor<ContentPresenter>(tree)?.Content as TraceThreadLogViewModel;
    }

    private List<TreeView> FindTraceLogTrees(TraceThreadLogViewModel thread)
    {
        var result = new List<TreeView>();
        if (TraceThreadTabView is null)
            return result;
        var stack = new Stack<DependencyObject>();
        stack.Push(TraceThreadTabView);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is TreeView tree && ReferenceEquals(TraceThreadForTree(tree), thread))
                result.Add(tree);
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return result;
    }

    // Внутренний ScrollViewer дерева не берёт attached-свойства ScrollViewer.*
    // с контрола TreeView: горизонтальную прокрутку включаем в рантайме,
    // иначе широкая строка упирается в край без полосы прокрутки.
    private static void ConfigureTraceLogHorizontalScroll(TreeView tree)
    {
        if (FindDescendant<ScrollViewer>(tree) is { } scroll)
        {
            // Auto: полоса появляется только когда строка шире вьюпорта.
            scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.HorizontalScrollMode = ScrollMode.Enabled;
        }
        // Нижний отступ внутри прокручиваемой области: Padding самого
        // TreeView в прокручиваемую область не включается, и полоса
        // прокрутки перекрывала нижнюю строку даже в конце списка.
        // Правый запас под вертикальную полосу — не отступ presenter
        // (он добавлял бы диапазон прокрутки), а часть требуемой ширины
        // строк (TraceTreeRightPadding); обновится в RefreshTraceThreadWidth.
        if (TraceThreadForTree(tree) is { } thread)
            thread.RightPaddingWidth = TraceTreeRightPadding(tree);
        if (FindDescendant<ItemsPresenter>(tree) is { } presenter)
            presenter.Margin = new Thickness(0, 0, 0, 20);
        // Контейнеры могли быть реализованы до включения горизонтальной
        // прокрутки (Loaded приходит после первого прохода раскладки):
        // перемеряем дерево в новой конфигурации.
        tree.InvalidateMeasure();
    }

    // Ширина вертикальной полосы дерева по самому ScrollBar: в оверлейном
    // режиме полоса не уменьшает вьюпорт (разница ширин контрола и вьюпорта
    // равна 0), поэтому меряем элемент напрямую; полосы нет — 0.
    private static double TraceTreeVerticalBarWidth(TreeView tree)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(tree);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is Microsoft.UI.Xaml.Controls.Primitives.ScrollBar
                {
                    Orientation: Microsoft.UI.Xaml.Controls.Orientation.Vertical
                } bar)
                return bar.Visibility == Visibility.Visible ? bar.ActualWidth : 0;
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return 0;
    }

    // Запас под вертикальную полосу — только в оверлейном режиме, когда
    // полоса плавает поверх вьюпорта и не уменьшает его: полоса видна, а
    // вьюпорт равен полной ширине контрола. В обычном режиме полоса уже
    // вне вьюпорта, запас не нужен и не должен добавляться к ширине.
    private static double TraceTreeRightPadding(TreeView tree)
    {
        var barWidth = TraceTreeVerticalBarWidth(tree);
        if (barWidth <= 0)
            return 0;
        var scroll = FindDescendant<ScrollViewer>(tree);
        return scroll is not null && tree.ActualWidth > 0 &&
               scroll.ViewportWidth >= tree.ActualWidth - 0.5
            ? barWidth
            : 0;
    }

    // Базовая требуемая ширина поверхности строки: вьюпорт без запаса
    // под вертикальную полосу (запас добавляется один раз — к ширине
    // самой широкой строки в UpdateTraceContentWidth).
    private static double TraceTreeViewportWidth(TreeView tree)
    {
        var viewport = FindDescendant<ScrollViewer>(tree)?.ViewportWidth ?? 0;
        if (viewport <= 0)
            return tree.ActualWidth;
        return viewport - TraceTreeRightPadding(tree);
    }

    private void RefreshTraceThreadWidth(TreeView tree, TraceThreadLogViewModel thread)
    {
        var viewport = TraceTreeViewportWidth(tree);
        if (viewport > 0)
            thread.ViewportWidth = viewport;
        thread.RightPaddingWidth = TraceTreeRightPadding(tree);
        UpdateTraceContentWidth(thread);
        if (FindDescendant<ItemsPresenter>(tree) is { } presenter)
            presenter.Margin = new Thickness(0, 0, 0, 20);
    }

    // Ширину содержимого выставляем после загрузки окна и расстановки всех
    // сепараторов: на Loaded дерево может ещё не иметь финальной ширины,
    // отложенный проход (Low) выполняется после раскладки.
    private void EnqueueTraceThreadWidthRefresh(TreeView tree)
    {
        if (!_traceWidthRefreshQueued.Add(tree))
            return;
        var enqueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _traceWidthRefreshQueued.Remove(tree);
            if (TraceThreadForTree(tree) is { } liveThread)
            {
                RefreshTraceThreadWidth(tree, liveThread);
                RefreshTraceLogHeaders();
            }
        });
        if (!enqueued)
            _traceWidthRefreshQueued.Remove(tree);
    }

    // Пересборку дерева из Loaded/DataContextChanged нельзя делать синхронно:
    // оба события приходят во время прохода раскладки, и замена RootNodes
    // посреди Measure нативного TreeView возвращает E_FAIL из MeasureOverride
    // (поймано на ThreadTabHost: this=TraceThreadTabView, 0x80004005).
    // Откладываем пересборку на Low-приоритет диспетчера — после прохода
    // раскладки; дублирующиеся события одного дерева схлопываем множеством.
    private void EnqueueTraceTreeRebuild(TreeView tree, TraceThreadLogViewModel thread)
    {
        if (!_traceTreeRebuildQueued.Add(tree))
            return;
        var enqueued = DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () =>
            {
                _traceTreeRebuildQueued.Remove(tree);
                // Презентер/модель могли смениться новым применением трассы,
                // пока колбэк ждал в очереди: пересобираем только актуальную пару.
                if (!TraceThreads.Any(candidate => ReferenceEquals(candidate, thread)) ||
                    !ReferenceEquals(TraceThreadForTree(tree), thread))
                    return;
                // Уже строится для этой трассы — не перезапускаем (иначе отменяется чужая сборка).
                if (IsTraceTreeBuildingFor(tree, thread))
                    return;
                if (ReferenceEquals(_traceTreeBuiltFor.GetValueOrDefault(tree), thread) &&
                    tree.RootNodes.Count == thread.RootRows.Count)
                    return;
                ConfigureTraceLogHorizontalScroll(tree);
                _ = RebuildTraceTreeChunkedAsync(tree, thread);
            });
        if (!enqueued)
            _traceTreeRebuildQueued.Remove(tree);
    }

    private void TraceLogTree_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TreeView tree || TraceThreadForTree(tree) is not { } thread)
            return;
        StudioLog.Info($"trace tree loaded thread={thread.ThreadId} rootRows={thread.RootRows.Count} rootNodes={tree.RootNodes.Count}");
        EnqueueTraceTreeRebuild(tree, thread);
    }

    private void TraceLogTree_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (sender is not TreeView tree || TraceThreadForTree(tree) is not { } thread)
            return;
        var viewportWidth = TraceTreeViewportWidth(tree);
        var rightPadding = TraceTreeRightPadding(tree);
        if (viewportWidth <= 0 ||
            (Math.Abs(thread.ViewportWidth - viewportWidth) <= 0.5 &&
             Math.Abs(thread.RightPaddingWidth - rightPadding) <= 0.5))
            return;
        thread.ViewportWidth = viewportWidth;
        thread.RightPaddingWidth = rightPadding;
        // Ширины строк синхронно не пересчитываем: SizeChanged приходит во
        // время прохода раскладки, а обновление MinWidth реализованных
        // контейнеров оттуда — мутация раскладки посреди её же прохода.
        // Отложенный пересчёт уже есть: EnqueueTraceThreadWidthRefresh (Low).
        EnqueueTraceThreadWidthRefresh(tree);
    }

    private void TraceLogTree_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs e)
    {
        if (sender is not TreeView tree || !tree.IsLoaded ||
            e.NewValue is not TraceThreadLogViewModel thread)
            return;
        EnqueueTraceTreeRebuild(tree, thread);
    }

    private TraceThreadLogViewModel? _pendingTabShowEnsureThread;

    private void TraceThreadTabView_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        // Деревья потоков постоянны (ThreadTabHost): выбранное дерево уже
        // в визуальном дереве и загружено — синхронизируем выделение
        // сразу, без пересборки при возврате на вкладку.
        var thread = GetActiveTraceThread();
        var tree = thread is not null
            ? FindTraceLogTrees(thread).FirstOrDefault(candidate => candidate.IsLoaded)
            : null;
        // Страховка первого показа вкладки: дерево свёрнутого презентера
        // строится по его Loaded, и эта цепочка может не сработать —
        // шаблон применяется при показе, когда события проводки уже
        // прошли. Если у активного потока строки есть, а узлов нет,
        // строим сейчас (или на ближайшем LayoutUpdated). Уже
        // построенное дерево не трогаем: прокрут/раскрытие сохраняются.
        if (thread is not null && thread.RootRows.Count > 0 &&
            (tree is null || tree.RootNodes.Count == 0))
        {
            StudioLog.Info($"trace tab show ensure-built thread={thread.ThreadId} tree={(tree is null ? "missing" : "empty")}");
            EnsureActiveTraceTreeBuilt(thread, tree);
        }
        if (tree is null)
            SetSelectedTraceLogRow(null, null);
        else
            SynchronizeTraceLogSelection(tree);
        ClearTraceSearchMatches();
    }

    private void EnsureActiveTraceTreeBuilt(TraceThreadLogViewModel thread, TreeView? tree)
    {
        tree ??= FindTraceLogTrees(thread).FirstOrDefault();
        if (tree is not null)
        {
            if (tree.RootNodes.Count == 0)
                EnqueueTraceTreeRebuild(tree, thread);
            return;
        }
        // Шаблон презентера ещё не применён: достроим на ближайшем
        // проходе раскладки после показа (дерево появится в визуальном
        // дереве уже к моменту LayoutUpdated).
        if (!ReferenceEquals(_pendingTabShowEnsureThread, thread))
        {
            _pendingTabShowEnsureThread = thread;
            TraceThreadTabView.LayoutUpdated += TraceThreadTabView_LayoutUpdated;
        }
    }

    private void TraceThreadTabView_LayoutUpdated(object? sender, object e)
    {
        var thread = _pendingTabShowEnsureThread;
        if (thread is null || !TraceThreads.Any(candidate => ReferenceEquals(candidate, thread)))
        {
            TraceThreadTabView.LayoutUpdated -= TraceThreadTabView_LayoutUpdated;
            _pendingTabShowEnsureThread = null;
            return;
        }
        var tree = FindTraceLogTrees(thread).FirstOrDefault();
        if (tree is null)
            return; // шаблон ещё не применён — следующий проход раскладки
        TraceThreadTabView.LayoutUpdated -= TraceThreadTabView_LayoutUpdated;
        _pendingTabShowEnsureThread = null;
        if (tree.RootNodes.Count == 0 && thread.RootRows.Count > 0)
        {
            StudioLog.Info($"trace tab show ensure-built(layout) thread={thread.ThreadId}");
            EnqueueTraceTreeRebuild(tree, thread);
        }
    }

    private void TraceThreadTabView_TabCloseRequested(
        object sender, ThreadTabCloseRequestedEventArgs args)
    {
        // Удаление потока из TraceThreads убирает его вкладку и постоянный
        // презентер хоста (ThreadTabHost следит за коллекцией), анализ
        // отбрасывается вместе с вкладкой.
        var thread = args.Thread;
        var index = TraceThreads.IndexOf(thread);
        if (index < 0)
            return;

        var selectedIndex = TraceThreadTabView.SelectedIndex;
        var selectedThread = selectedIndex >= 0 && selectedIndex < TraceThreads.Count
            ? TraceThreads[selectedIndex] : null;

        // Invalidate animations and selection before dropping the owner model.
        // Other tabs keep their own rows, expansion state and selection.
        if (ReferenceEquals(_selectedTraceLogRow?.Owner, thread))
            SetSelectedTraceLogRow(null, null);
        foreach (var tree in FindTraceLogTrees(thread))
        {
            _traceLogTreeVersions[tree] =
                _traceLogTreeVersions.GetValueOrDefault(tree) + 1;
            CancelTraceLogAnimation(tree);
        }

        TraceThreads.RemoveAt(index);
        RemoveTraceThreadData(thread.ThreadId);
        if (TraceThreads.Count == 0)
        {
            SetSelectedTraceLogRow(null, null);
            RefreshTraceLogHeaders();
            UpdateTraceUiState();
            return;
        }

        if (selectedThread is null || ReferenceEquals(selectedThread, thread))
            TraceThreadTabView.SelectedIndex = Math.Min(index, TraceThreads.Count - 1);
        else
        {
            var newSelectedIndex = TraceThreads.IndexOf(selectedThread);
            TraceThreadTabView.SelectedIndex = newSelectedIndex >= 0 ? newSelectedIndex : 0;
        }
        RefreshTraceLogHeaders();
        UpdateTraceUiState();
    }

    private void SynchronizeTraceLogSelection(TreeView tree)
    {
        var row = tree.SelectedNode?.Content as TraceLogRowViewModel;
        var thread = TraceThreadForTree(tree);
        if (row is not null && (thread is null || !thread.Rows.Contains(row)))
            row = null; // The native node can outlive a replaced row model.
        SetSelectedTraceLogRow(tree, row);
    }

    private void SetSelectedTraceLogRow(TreeView? tree, TraceLogRowViewModel? row)
    {
        if (!ReferenceEquals(_selectedTraceLogTree, tree) ||
            !ReferenceEquals(_selectedTraceLogRow, row))
        {
            if (_selectedTraceLogRow is not null)
                _selectedTraceLogRow.HighlightBrush = WindowNode.NoHighlightBrush;
            _selectedTraceLogTree = tree;
            _selectedTraceLogRow = row;
            if (row is not null)
                row.HighlightBrush = WindowNode.SelectedHighlightBrush;
        }
        UpdateTraceUiState();
    }

    private bool HasTraceSnapshot() =>
        TraceThreads.Any(thread => thread.Rows.Count > 0) || _flatTotal > 0;
}
