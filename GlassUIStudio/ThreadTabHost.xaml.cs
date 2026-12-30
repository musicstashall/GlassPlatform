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
    private readonly HashSet<ListView> _wiredLists = [];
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

    // Проброс событий списков потоков (подписывается MainWindow).
    public event RoutedEventHandler? TraceListLoaded;
    public event RoutedEventHandler? TraceListUnloaded;
    public event EventHandler<SizeChangedEventArgs>? TraceListSizeChanged;
    public event TypedEventHandler<FrameworkElement, DataContextChangedEventArgs>? TraceListDataContextChanged;
    public event RoutedEventHandler? TraceListPreviewKeyDown;
    public event SelectionChangedEventHandler? TraceListSelectionChanged;
    public event RoutedEventHandler? TraceListContextRequested;
    public event TypedEventHandler<ListViewBase, ContainerContentChangingEventArgs>? TraceListContainerContentChanging;

    // Клик раскрытия узла строки в шаблоне списка (обработчик — MainWindow).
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

    private void TabStrip_TabCloseRequested(object sender, TabViewTabCloseRequestedEventArgs e)
    {
        var thread = e.Item as TraceThreadLogViewModel
                     ?? e.Tab.Tag as TraceThreadLogViewModel;
        // Во время записи закрытие недопустимо: запрос отбрасывается (кнопка и так скрыта).
        if (thread is not null && thread.CanClose)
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
                {
                    // Шаблон свёрнутого презентера применяется на проходе раскладки,
                    // который иначе идёт после кадра с пустой вкладкой (до ~0.4 с).
                    // Выбор вкладки — не проход раскладки, поэтому здесь проводим его
                    // синхронно: список и заголовок будут на первом же кадре.
                    try
                    {
                        presenter.UpdateLayout();
                    }
                    catch (Exception ex)
                    {
                        StudioLog.Warn("threadtab sync layout failed: " + ex.Message);
                    }
                    WirePresenterContent(presenter);
                }
                // Показ вкладки (смена выбранного презентера): Loaded списка после
                // повторного показа (выгрузка при Collapsed) может не прийти.
                // Настройку колонок и прокрутки повторяем один раз на показ.
                if (i == _selectedIndex && !ReferenceEquals(_shownPresenter, presenter))
                {
                    _shownPresenter = presenter;
                    ScheduleShownRefresh(presenter);
                }
            }
        }
    }

    private void Presenter_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ContentPresenter presenter)
            return;
        WirePresenterContent(presenter);
    }

    // Презентер считается подключённым, только когда найдены ОБА элемента шаблона:
    // список и три заголовка колонок. Раньше достаточно было заголовков — тогда
    // повтор на LayoutUpdated пропускался, список не подключался, его Loaded уже
    // прошёл, и настройка колонок и курсора разделителя не выполнялась до следующего
    // выбора вкладки. Пока что-то не найдено — повторяем на ближайшем проходе раскладки.
    private const int TraceHeaderBorderCount = 3;
    private const int TraceWireMaxAttempts = 60;
    private readonly Dictionary<ContentPresenter, int> _wireAttempts = [];
    private readonly HashSet<ContentPresenter> _wireRetryQueued = [];

    private void WirePresenterContent(ContentPresenter presenter)
    {
        if (_wiredPresenters.Contains(presenter))
            return;
        var threadId = (presenter.Content as TraceThreadLogViewModel)?.ThreadId;
        var list = FindDescendant<ListView>(presenter);
        if (list is not null && _wiredLists.Add(list))
        {
            WireList(list);
            if (list.IsLoaded)
                StudioLog.Info($"threadtab list wired already-loaded thread={threadId}");
        }
        var headers = FindDescendants<Border>(presenter).Where(border => border.Tag is string).ToList();
        foreach (var border in headers)
        {
            if (_wiredHeaderBorders.Add(border))
                WireHeaderBorder(border);
        }
        if (list is not null && headers.Count >= TraceHeaderBorderCount)
        {
            _wiredPresenters.Add(presenter);
            _layoutRetryPresenters.Remove(presenter);
            _wireAttempts.Remove(presenter);
            StudioLog.Info($"threadtab presenter wired thread={threadId} headers={headers.Count}");
            return;
        }
        var attempt = _wireAttempts.GetValueOrDefault(presenter) + 1;
        _wireAttempts[presenter] = attempt;
        if (attempt <= 3 || attempt == TraceWireMaxAttempts)
            StudioLog.Info($"threadtab presenter pending thread={threadId} attempt={attempt} " +
                           $"list={(list is null ? "no" : "yes")} headers={headers.Count}");
        // Невыбранный презентер не получает проход раскладки: повтор не нужен,
        // подключение выполнится при показе (UpdateVisibility).
        if (attempt >= TraceWireMaxAttempts || presenter.Visibility != Visibility.Visible)
            return;
        if (_layoutRetryPresenters.Add(presenter))
            presenter.LayoutUpdated += Presenter_LayoutUpdated;
        ScheduleWireRetry(presenter);
    }

    // Вкладка показана: не полагаемся на Loaded списка (после Collapsed он может не
    // прийти). Через очередь диспетчера (Low) — тот же обработчик, что и у Loaded.
    private ContentPresenter? _shownPresenter;

    private void ScheduleShownRefresh(ContentPresenter presenter)
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!ReferenceEquals(_shownPresenter, presenter) || presenter.Visibility != Visibility.Visible)
                return;
            if (FindDescendant<ListView>(presenter) is { } list)
            {
                StudioLog.Info($"threadtab shown refresh thread={(presenter.Content as TraceThreadLogViewModel)?.ThreadId} listLoaded={list.IsLoaded}");
                TraceListLoaded?.Invoke(list, new RoutedEventArgs());
            }
        });
    }

    // Шаблон свёрнутого-и-потом-показанного презентера может не получить проход
    // раскладки, и LayoutUpdated не придёт. Повтор — через очередь диспетчера
    // (Low): к этому моменту раскладка уже прошла. Число попыток ограничено.
    private void ScheduleWireRetry(ContentPresenter presenter)
    {
        if (!_wireRetryQueued.Add(presenter))
            return;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _wireRetryQueued.Remove(presenter);
            if (_presenters.Values.Contains(presenter) && presenter.Visibility == Visibility.Visible)
                WirePresenterContent(presenter);
        });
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

    private void WireList(ListView list)
    {
        list.Loaded += (s, a) => TraceListLoaded?.Invoke(s, a);
        list.Unloaded += (s, a) => TraceListUnloaded?.Invoke(s, a);
        list.SizeChanged += (s, a) => TraceListSizeChanged?.Invoke(s, a);
        list.DataContextChanged += (s, a) => TraceListDataContextChanged?.Invoke(s, a);
        list.PreviewKeyDown += (s, a) => TraceListPreviewKeyDown?.Invoke(s, a);
        list.SelectionChanged += (s, a) => TraceListSelectionChanged?.Invoke(s, a);
        list.ContextRequested += (s, a) => TraceListContextRequested?.Invoke(s, a);
        list.ContainerContentChanging += (s, a) => TraceListContainerContentChanging?.Invoke(s, a);
        // Список свёрнутого презентера загружается при первом показе уже
        // после проводки на LayoutUpdated: его Loaded при этом теряется,
        // и MainWindow никогда не настраивает прокрутку второй вкладки.
        // Если список уже IsLoaded — пробрасываем Loaded вручную один раз.
        if (list.IsLoaded)
            TraceListLoaded?.Invoke(list, new RoutedEventArgs());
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
