using System.Collections.Specialized;
using Windows.Foundation;
using GlassUIStudio.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace GlassUIStudio;

/// <summary>Аргументы запроса закрытия вкладки потока (ThreadTabHost).</summary>
public sealed class ThreadTabCloseRequestedEventArgs : EventArgs
{
    public ThreadTabCloseRequestedEventArgs(TraceThreadLogViewModel thread) => Thread = thread;
    public TraceThreadLogViewModel Thread { get; }
}

/// <summary>
/// Хост вкладок потоков трассы с ПОСТОЯННЫМ визуальным деревом: контент
/// каждого потока создаётся один раз (ContentPresenter с шаблоном из
/// ресурсов хоста) и никогда не выгружается при переключении — меняется
/// только Visibility. TabView для этого не годится: он держит в дереве
/// лишь выбранную вкладку, и возврат на вкладку заново строил нативные
/// узлы и контейнеры по всем строкам (&gt;1 с на больших трассах).
/// События деревьев и заголовков пробрасываются наружу: логика остаётся
/// в MainWindow, хост только маршрутизирует.
/// </summary>
public sealed partial class ThreadTabHost : UserControl
{
    private IList<TraceThreadLogViewModel>? _items;
    private int _selectedIndex = -1;
    private readonly Dictionary<TraceThreadLogViewModel, ContentPresenter> _presenters = [];
    private readonly HashSet<TreeView> _wiredTrees = [];
    private readonly HashSet<ContentPresenter> _layoutRetryPresenters = [];
    private readonly HashSet<Border> _wiredHeaderBorders = [];

    public ThreadTabHost()
    {
        InitializeComponent();
        // ВРЕМЕННАЯ ДИАГНОСТИКА краша MeasureOverride (E_FAIL внутри
        // содержимого хоста): переключатели — DiagMeasureToggles.cs,
        // изоляция половин содержимого по одному прогону за пересборку.
        // УДАЛИТЬ после локализации виновного элемента.
        var hideHeaders = DiagMeasureToggles.HideHeaders;
        var hideHost = DiagMeasureToggles.HideHost;
        var hideTree = DiagMeasureToggles.HideTree;
        var hideTreeHeader = DiagMeasureToggles.HideTreeHeader;
        var hideTemplate = DiagMeasureToggles.HideTemplate;
        if (hideHeaders)
            HeaderRepeater.Visibility = Visibility.Collapsed;
        if (hideHost)
            HostPanel.Visibility = Visibility.Collapsed;
        if (hideHeaders || hideHost || hideTree || hideTreeHeader || hideTemplate)
        {
            StudioLog.Info($"diag measure toggles headers={hideHeaders} host={hideHost} tree={hideTree} treeHeader={hideTreeHeader} template={hideTemplate}");
        }
    }

    // ВРЕМЕННАЯ ДИАГНОСТИКА краша MeasureOverride: при
    // DiagMeasureToggles.ProbeMeasure ловим E_FAIL базового измерения
    // хоста и пошагово перемеряем поддерево с записью в журнал, какой
    // именно элемент отказывает. УДАЛИТЬ после локализации.
    protected override Size MeasureOverride(Size availableSize)
    {
        if (!DiagMeasureToggles.ProbeMeasure)
            return base.MeasureOverride(availableSize);
        try
        {
            return base.MeasureOverride(availableSize);
        }
        catch (System.Runtime.InteropServices.COMException ex)
            when (ex.HResult == unchecked((int)0x80004005))
        {
            StudioLog.Error($"diag probe: host measure failed available={availableSize.Width}x{availableSize.Height}");
            DiagProbeMeasureChildren(availableSize);
            throw;
        }
    }

    private static void DiagProbeMeasure(UIElement? element, Size size, string label)
    {
        if (element is null)
        {
            StudioLog.Error($"diag probe {label}: missing");
            return;
        }
        StudioLog.Error($"diag probe {label}: begin {element.GetType().FullName} size={size.Width}x{size.Height} vis={element.Visibility}");
        try
        {
            element.Measure(size);
            StudioLog.Error($"diag probe {label}: ok desired={element.DesiredSize.Width}x{element.DesiredSize.Height}");
        }
        catch (Exception ex)
        {
            StudioLog.Error($"diag probe {label}: FAIL hr=0x{ex.HResult:X8} {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void DiagProbeMeasureChildren(Size availableSize)
    {
        var inf = double.PositiveInfinity;
        try
        {
            StudioLog.Error($"diag probe: content={Content?.GetType().FullName}");
            DiagProbeMeasure(HeaderRepeater, new Size(availableSize.Width, inf), "headers");
            DiagProbeMeasure(HostPanel, availableSize, "hostpanel");
            ContentPresenter? presenter = null;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(HostPanel); i++)
            {
                if (VisualTreeHelper.GetChild(HostPanel, i) is ContentPresenter candidate && candidate.Visibility == Visibility.Visible)
                {
                    presenter = candidate;
                    break;
                }
            }
            if (presenter is null)
            {
                StudioLog.Error("diag probe: no visible presenter");
                return;
            }
            var templateRoot = VisualTreeHelper.GetChildrenCount(presenter) > 0
                ? VisualTreeHelper.GetChild(presenter, 0) as UIElement
                : null;
            DiagProbeMeasure(templateRoot, availableSize, "templateRoot");
            var tree = FindDescendant<TreeView>(presenter);
            DiagProbeMeasure(tree, availableSize, "tree");
            if (tree is not null)
            {
                DiagProbeMeasure(FindDescendant<ScrollViewer>(tree), availableSize, "treeScroll");
                var item = FindDescendants<TreeViewItem>(tree).FirstOrDefault();
                DiagProbeMeasure(item, new Size(availableSize.Width, inf), "treeItem");
            }
            ScrollViewer? headerScroll = null;
            foreach (var scroll in FindDescendants<ScrollViewer>(presenter))
            {
                if (scroll.Tag is "LogHeaderScroll")
                {
                    headerScroll = scroll;
                    break;
                }
            }
            DiagProbeMeasure(headerScroll, new Size(availableSize.Width, inf), "headerScroll");
            if (headerScroll is not null && VisualTreeHelper.GetChildrenCount(headerScroll) > 0)
            {
                var border = VisualTreeHelper.GetChild(headerScroll, 0) as UIElement;
                DiagProbeMeasure(border, new Size(inf, inf), "headerBorder");
                if (border is not null && VisualTreeHelper.GetChildrenCount(border) > 0)
                    DiagProbeMeasure(VisualTreeHelper.GetChild(border, 0) as UIElement, new Size(inf, inf), "headerGrid");
            }
        }
        catch (Exception ex)
        {
            StudioLog.Error($"diag probe: aborted {ex.GetType().Name}: {ex.Message}");
        }
    }

    public IList<TraceThreadLogViewModel>? ItemsSource
    {
        get => _items;
        set
        {
            if (_items is INotifyCollectionChanged oldCollection)
                oldCollection.CollectionChanged -= Items_CollectionChanged;
            _items = value;
            HeaderRepeater.ItemsSource = value;
            if (_items is INotifyCollectionChanged newCollection)
                newCollection.CollectionChanged += Items_CollectionChanged;
            RebuildPresenters();
        }
    }

    public int SelectedIndex
    {
        get => _selectedIndex;
        set => SetSelectedIndex(value, raiseEvent: true);
    }

    public object? SelectedItem => _selectedIndex >= 0 && _items is not null && _selectedIndex < _items.Count
        ? _items[_selectedIndex]
        : null;

    public event SelectionChangedEventHandler? SelectionChanged;
    public event EventHandler<ThreadTabCloseRequestedEventArgs>? TabCloseRequested;

    // Проброс событий деревьев потоков (подписывается MainWindow).
    public event RoutedEventHandler? TraceTreeLoaded;
    public event RoutedEventHandler? TraceTreeUnloaded;
    public event EventHandler<SizeChangedEventArgs>? TraceTreeSizeChanged;
    public event TypedEventHandler<FrameworkElement, DataContextChangedEventArgs>? TraceTreeDataContextChanged;
    public event RoutedEventHandler? TraceTreePreviewKeyDown;
    public event TypedEventHandler<TreeView, TreeViewSelectionChangedEventArgs>? TraceTreeNodeSelectionChanged;
    public event RoutedEventHandler? TraceTreeContextRequested;
    public event RoutedEventHandler? TraceTreeDoubleTapped;
    public event TypedEventHandler<TreeView, TreeViewExpandingEventArgs>? TraceTreeExpanding;
    public event TypedEventHandler<TreeView, TreeViewCollapsedEventArgs>? TraceTreeCollapsed;

    // Клик раскрытия узла строки в шаблоне TreeView (обработчик — MainWindow).
    public event RoutedEventHandler? TraceLogExpanderClick;

    private void TraceLogExpander_Click(object sender, RoutedEventArgs e)
        => TraceLogExpanderClick?.Invoke(sender, e);

    // Проброс событий заголовков колонок (Border Tag=number/time/module).
    public event RoutedEventHandler? LogColumnHeaderPointerPressed;
    public event RoutedEventHandler? LogColumnHeaderPointerMoved;
    public event RoutedEventHandler? LogColumnHeaderPointerReleased;
    public event RoutedEventHandler? LogColumnHeaderPointerEntered;
    public event RoutedEventHandler? LogColumnHeaderPointerExited;

    private void Header_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is Border { Tag: TraceThreadLogViewModel thread } && _items is not null)
        {
            var index = _items.IndexOf(thread);
            if (index >= 0)
                SelectedIndex = index;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TraceThreadLogViewModel thread })
            TabCloseRequested?.Invoke(this, new ThreadTabCloseRequestedEventArgs(thread));
    }

    private void Items_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            _selectedIndex = -1;
            RebuildPresenters();
            if (_items is { Count: > 0 })
                SetSelectedIndex(0, raiseEvent: true);
            return;
        }
        if (e.OldItems is not null)
        {
            var firstOldIndex = e.OldStartingIndex;
            var removedSelected = false;
            foreach (var item in e.OldItems)
            {
                if (item is TraceThreadLogViewModel thread && _presenters.Remove(thread, out var presenter))
                {
                    presenter.Loaded -= Presenter_Loaded;
                    HostPanel.Children.Remove(presenter);
                    if (firstOldIndex == _selectedIndex)
                        removedSelected = true;
                }
            }
            if (_items is null || _items.Count == 0)
                SetSelectedIndex(-1, raiseEvent: true);
            else if (removedSelected)
                SetSelectedIndex(Math.Min(firstOldIndex, _items.Count - 1), raiseEvent: true);
            else if (firstOldIndex >= 0 && firstOldIndex < _selectedIndex)
            {
                _selectedIndex--;
                UpdateVisibility();
            }
            else
                UpdateVisibility();
        }
        if (e.NewItems is not null)
        {
            foreach (var item in e.NewItems)
            {
                if (item is TraceThreadLogViewModel thread && !_presenters.ContainsKey(thread))
                    AddPresenter(thread);
            }
            if (_selectedIndex < 0 && _items is { Count: > 0 })
                SetSelectedIndex(0, raiseEvent: true);
            else
                UpdateVisibility();
        }
    }

    private void RebuildPresenters()
    {
        foreach (var presenter in _presenters.Values.ToList())
        {
            presenter.Loaded -= Presenter_Loaded;
            HostPanel.Children.Remove(presenter);
        }
        _presenters.Clear();
        if (_items is not null)
            foreach (var thread in _items)
                AddPresenter(thread);
        if (_selectedIndex >= _items?.Count)
            _selectedIndex = -1;
        UpdateVisibility();
    }

    private void AddPresenter(TraceThreadLogViewModel thread)
    {
        var presenter = new ContentPresenter
        {
            Content = thread,
            // ВРЕМЕННАЯ ДИАГНОСТИКА: пустой шаблон места полного (см. DiagMeasureToggles).
            ContentTemplate = (DataTemplate)Resources[DiagMeasureToggles.HideTemplate ? "TraceThreadEmptyTemplate" : "TraceThreadContentTemplate"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        presenter.Loaded += Presenter_Loaded;
        _presenters[thread] = presenter;
        HostPanel.Children.Add(presenter);
    }

    private void SetSelectedIndex(int value, bool raiseEvent)
    {
        var clamped = _items is null || _items.Count == 0 ? -1 : Math.Clamp(value, 0, _items.Count - 1);
        if (clamped == _selectedIndex)
        {
            UpdateVisibility();
            return;
        }
        var oldItem = SelectedItem;
        _selectedIndex = clamped;
        UpdateVisibility();
        if (raiseEvent)
        {
            var newItem = SelectedItem;
            SelectionChanged?.Invoke(this, new SelectionChangedEventArgs(
                oldItem is null ? [] : [oldItem],
                newItem is null ? [] : [newItem]));
        }
    }

    private void UpdateVisibility()
    {
        if (_items is null)
            return;
        for (var i = 0; i < _items.Count; i++)
        {
            var thread = _items[i];
            // Подсветка заголовка — биндинг IsSelectedTab в шаблоне.
            thread.IsSelectedTab = i == _selectedIndex;
            if (_presenters.TryGetValue(thread, out var presenter))
                presenter.Visibility = i == _selectedIndex ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void Presenter_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ContentPresenter presenter)
            return;
        WirePresenterContent(presenter);
    }

    // Шаблон презентера может примениться позже его Loaded — тогда
    // проводку повторяем на ближайшем LayoutUpdated.
    private void WirePresenterContent(ContentPresenter presenter)
    {
        var wired = false;
        if (FindDescendant<TreeView>(presenter) is { } tree && _wiredTrees.Add(tree))
        {
            WireTree(tree);
            wired = true;
        }
        foreach (var border in FindDescendants<Border>(presenter))
        {
            if (border.Tag is string && _wiredHeaderBorders.Add(border))
            {
                WireHeaderBorder(border);
                wired = true;
            }
        }
        if (!wired && _layoutRetryPresenters.Add(presenter))
            presenter.LayoutUpdated += Presenter_LayoutUpdated;
    }

    private void Presenter_LayoutUpdated(object? sender, object e)
    {
        if (sender is ContentPresenter presenter)
        {
            presenter.LayoutUpdated -= Presenter_LayoutUpdated;
            _layoutRetryPresenters.Remove(presenter);
            WirePresenterContent(presenter);
        }
    }

    private void WireTree(TreeView tree)
    {
        tree.Loaded += (s, a) => TraceTreeLoaded?.Invoke(s, a);
        tree.Unloaded += (s, a) => TraceTreeUnloaded?.Invoke(s, a);
        tree.SizeChanged += (s, a) => TraceTreeSizeChanged?.Invoke(s, a);
        tree.DataContextChanged += (s, a) => TraceTreeDataContextChanged?.Invoke(s, a);
        tree.PreviewKeyDown += (s, a) => TraceTreePreviewKeyDown?.Invoke(s, a);
        tree.SelectionChanged += (s, a) => TraceTreeNodeSelectionChanged?.Invoke(s, a);
        tree.ContextRequested += (s, a) => TraceTreeContextRequested?.Invoke(s, a);
        tree.DoubleTapped += (s, a) => TraceTreeDoubleTapped?.Invoke(s, a);
        tree.Expanding += (s, a) => TraceTreeExpanding?.Invoke(s, a);
        tree.Collapsed += (s, a) => TraceTreeCollapsed?.Invoke(s, a);
    }

    private void WireHeaderBorder(Border border)
    {
        border.PointerPressed += (s, a) => LogColumnHeaderPointerPressed?.Invoke(s, a);
        border.PointerMoved += (s, a) => LogColumnHeaderPointerMoved?.Invoke(s, a);
        border.PointerReleased += (s, a) => LogColumnHeaderPointerReleased?.Invoke(s, a);
        border.PointerEntered += (s, a) => LogColumnHeaderPointerEntered?.Invoke(s, a);
        border.PointerExited += (s, a) => LogColumnHeaderPointerExited?.Invoke(s, a);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed)
                return typed;
            if (FindDescendant<T>(child) is { } nested)
                return nested;
        }
        return null;
    }

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var result = new List<T>();
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; i--)
            {
                var child = VisualTreeHelper.GetChild(current, i);
                if (child is T typed)
                    result.Add(typed);
                stack.Push(child);
            }
        }
        return result;
    }
}

/// <summary>Подсветка выбранной вкладки потока в шаблоне заголовка:
/// true — полупрозрачная заливка темы, false — прозрачная.</summary>
public sealed class ThreadTabSelectionBrushConverter : IValueConverter
{
    private static readonly Brush TransparentBrush = new SolidColorBrush(Colors.Transparent);

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is true &&
            Application.Current?.Resources["SubtleFillColorSecondaryBrush"] is Brush brush)
            return brush;
        return TransparentBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
