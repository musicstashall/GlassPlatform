using System.Collections.Specialized;
using Windows.Foundation;
using GlassUIStudio.Services;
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
/// только Visibility. Контент внутри TabView так держать нельзя: он
/// держит в дереве лишь выбранную вкладку, и возврат на вкладку заново
/// строил нативные узлы и контейнеры по всем строкам (&gt;1 с на больших
/// трассах). Поэтому TabView здесь — только полоса заголовков вкладок
/// (штатный внешний вид), а контент живёт в HostPanel ниже.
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
    private readonly HashSet<ContentPresenter> _wiredPresenters = [];
    private readonly HashSet<Border> _wiredHeaderBorders = [];

    public ThreadTabHost()
    {
        InitializeComponent();
    }

    public IList<TraceThreadLogViewModel>? ItemsSource
    {
        get => _items;
        set
        {
            if (_items is INotifyCollectionChanged oldCollection)
                oldCollection.CollectionChanged -= Items_CollectionChanged;
            _items = value;
            TabStrip.TabItemsSource = value;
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

    // Полоса вкладок — настоящий TabView: выбор/закрытие приходят отсюда,
    // контент потоков при этом не пересоздаётся (живёт в HostPanel).
    private void TabStrip_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is TabView tabStrip && tabStrip.SelectedIndex != _selectedIndex)
            SetSelectedIndex(tabStrip.SelectedIndex, raiseEvent: true);
    }

    // Во время записи закрытие вкладки недопустимо: кнопка скрыта, и запрос отбрасывается.
    public static readonly DependencyProperty AllowTabCloseProperty = DependencyProperty.Register(
        nameof(AllowTabClose), typeof(bool), typeof(ThreadTabHost), new PropertyMetadata(true));

    public bool AllowTabClose
    {
        get => (bool)GetValue(AllowTabCloseProperty);
        set => SetValue(AllowTabCloseProperty, value);
    }

    private void TabStrip_TabCloseRequested(object sender, TabViewTabCloseRequestedEventArgs e)
    {
        if (!AllowTabClose)
            return;
        var thread = e.Item as TraceThreadLogViewModel
                     ?? e.Tab.Tag as TraceThreadLogViewModel;
        if (thread is not null)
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
            ContentTemplate = (DataTemplate)Resources["TraceThreadContentTemplate"],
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
        StudioLog.Info($"threadtab select index={clamped}");
        UpdateVisibility();
        if (TabStrip.SelectedIndex != clamped)
            TabStrip.SelectedIndex = clamped;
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
        TabStrip.Visibility = _items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        for (var i = 0; i < _items.Count; i++)
        {
            var thread = _items[i];
            if (_presenters.TryGetValue(thread, out var presenter))
            {
                presenter.Visibility = i == _selectedIndex ? Visibility.Visible : Visibility.Collapsed;
                // Свёрнутый презентер шаблон ещё не применил: при первом
                // показе проводим его здесь (Loaded/LayoutUpdated могут
                // уже не сработать в нужном порядке).
                if (i == _selectedIndex && !_wiredPresenters.Contains(presenter))
                    WirePresenterContent(presenter);
            }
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
            _wiredPresenters.Add(presenter);
            if (tree.IsLoaded)
                StudioLog.Info($"threadtab tree wired already-loaded thread={(presenter.Content as TraceThreadLogViewModel)?.ThreadId}");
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
        // Дерево свёрнутого презентера загружается при первом показе уже
        // после проводки на LayoutUpdated: его Loaded при этом теряется,
        // и MainWindow никогда не строит узлы второй вкладки. Если дерево
        // уже IsLoaded — пробрасываем Loaded вручную один раз.
        if (tree.IsLoaded)
            TraceTreeLoaded?.Invoke(tree, new RoutedEventArgs());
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
