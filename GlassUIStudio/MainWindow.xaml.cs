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
    public ObservableCollection<LocalPatchInfo> LocalPatches { get; } = [];
    public ObservableCollection<PatchCatalogEntry> CatalogItems { get; } = [];
    public ObservableCollection<TraceEventViewModel> TraceEvents { get; } = [];
    public ObservableCollection<TraceThreadLogViewModel> TraceThreads { get; } = [];

    private sealed class KindOption
    {
        public string Value { get; init; } = "";
        public string Label { get; init; } = "";
        public override string ToString() => Label;
    }

    private sealed class RoleOption
    {
        public string Value { get; init; } = "";
        public string Label { get; init; } = "";
        public override string ToString() => Label;
    }

    private readonly ProbeService _probe;
    private readonly ProbeTraceClient _traceClient = new();

    // Поколение пробного захвата, чьё дерево сейчас на экране: фоновое
    // исправление снапшота применяется, только пока поколение совпадает.
    // Сессионная трасса поколение сбрасывает в -1.
    private long _activeProbeGeneration = -1;

    // Выбранный путь трассировки (Default/Hover/Scroll/Select) из карточки зонда.
    private TraceStimulusMode _traceStimulusMode = TraceStimulusMode.Default;
    // Последняя применённая трасса для «Экспортировать в файл»: raw-набор
    // хранится отдельно от проекции, цель — по info на момент захвата.
    private IReadOnlyList<TraceRawEntry> _currentTraceRaw = [];
    private uint _currentTraceTargetPid;
    private long _currentTraceTargetHwnd;
    private string _currentTraceTargetClass = "";
    private PatchSessionClient? _sessionPreview;
    private bool _previewSucceeded;
    private string _treeFilter = "";
    private bool _inspectorShownNarrow;
    // Draggable panel layout (persisted in registry, см. StudioLayout).
    private int _leftWidth = 300;
    private int _rightWidth = 330;
    private string? _dragSplitter;
    private Windows.Foundation.Point _dragStart;
    private int _dragStartLeft;
    private int _dragStartRight;
    private double _dragStartCenterTop;
    private double _dragStartLeftTop;
    private List<KindOption> _kindOptions = [];
    private List<RoleOption> _roleOptions = [];

    private GlassPatchDocument? _doc;
    private WindowElement? _selected;
    private WindowNode? _selectedNode;
    private WindowNode? _treeRoot;
    private readonly Dictionary<IntPtr, TreeViewNode> _treeNodes = [];
    // Полосатость дерева окна: счётчик видимой проекции при построении
    // RootNodes в AddTreeNodes (сброс — в ApplyTree).
    private int _windowTreeStripeIndex;
    // Полный текст строки пути над деревом окна; отображаемый вариант —
    // с сокращением по середине под фактическую ширину панели.
    private string _pathTextFull = "";
    // Курсор «палец» над глазом дерева (состояние для SetProtectedCursor).
    private bool _eyeHover;
    private bool _loadingInspector;
    private bool _loadingLanguage;
    private bool _loaded;
    private ProbeService.ProbeState _probeState = ProbeService.ProbeState.Idle;
    private WindowElement? _archMismatchInfo;
    private bool _catalogBusy;
    private bool _catalogLoaded;
    private bool _refreshingLists;
    private readonly Stack<string> _undoSnapshots = new();
    private readonly Stack<string> _redoSnapshots = new();
    private ProcessStateInfo? _processState;
    private int _whyQuerySerial;
    private string _whyAction = "";
    private string _whyExe = "";
    private DispatcherTimer? _platformTimer;
    private DispatcherTimer? _captureAvailabilityTimer;
    private WindowElement? _capturedElement;
    private int _captureRequestSerial;
    private bool _captureAvailabilityReady;
    private bool _syncingPlatformToggle;
    private bool _platformBusy;
    private bool _traceAnalysisRunning;
    private int _traceAnalysisOverlayDepth;
    // «Авто зондирование»: при захвате цели авто-трасса (по умолчанию вкл.).
    private bool _autoProbe = true;
    // «Выгружать зонд после трассировки» (по умолчанию вкл.): после
    // ProbeStop снять GlassCore.dll из процесса, если платформа не запущена.
    private bool _unloadProbeAfterTrace = true;
    // «Активировать окно перед трассировкой» (по умолчанию вкл.):
    // исследуемое окно активируется по dwell HUD-курсора при
    // прицеливании и перед сбором трассы (авто и вручную).
    private bool _activateWindowBeforeTrace = true;
    private int _activateWindowDwellMs = 1000;
    private bool _syncingActivateWindow;
    private bool _platformRunningShown;
    private static readonly bool StudioElevated = ProcessStateQuery.IsCurrentProcessElevated();

    public MainWindow()
    {
        InitializeComponent();
        RestoreLayout();
        _autoProbe = StudioAutoProbe.Load();
        AutoProbeToggle.IsOn = _autoProbe;
        _unloadProbeAfterTrace = StudioProbeUnload.Load();
        UnloadProbeToggle.IsOn = _unloadProbeAfterTrace;
        _traceClient.UnloadAfterTrace = _unloadProbeAfterTrace;
        _activateWindowBeforeTrace = StudioActivateWindow.LoadEnabled();
        _activateWindowDwellMs = StudioActivateWindow.LoadDwellMs();
        _syncingActivateWindow = true;
        ActivateWindowToggle.IsOn = _activateWindowBeforeTrace;
        ActivateWindowDwellBox.Value = _activateWindowDwellMs;
        ActivateWindowDwellBox.IsEnabled = _activateWindowBeforeTrace;
        _syncingActivateWindow = false;
        _traceClient.TraceCorrected += OnProbeTraceCorrected;
        // Вкладки потоков: ThreadTabHost держит дерево каждого потока в
        // визуальном дереве постоянно (переключение — только Visibility);
        // события деревьев и заголовков колонок пробрасываются сюда.
        TraceThreadTabView.ItemsSource = TraceThreads;
        TraceThreadTabView.TraceTreeLoaded += TraceLogTree_Loaded;
        TraceThreadTabView.TraceTreeUnloaded += TraceLogTree_Unloaded;
        TraceThreadTabView.TraceTreeSizeChanged += TraceLogTree_SizeChanged;
        TraceThreadTabView.TraceTreeDataContextChanged += TraceLogTree_DataContextChanged;
        TraceThreadTabView.TraceTreePreviewKeyDown += (s, a) => TraceLogTree_KeyDown(s, (KeyRoutedEventArgs)a);
        TraceThreadTabView.TraceTreeNodeSelectionChanged += TraceLogTree_SelectionChanged;
        TraceThreadTabView.TraceTreeContextRequested += (s, a) => TraceList_ContextRequested(s, (ContextRequestedEventArgs)a);
        TraceThreadTabView.TraceTreeDoubleTapped += (s, a) => TraceLogTree_DoubleTapped(s, (DoubleTappedRoutedEventArgs)a);
        TraceThreadTabView.TraceLogExpanderClick += TraceLogExpander_Click;
        TraceThreadTabView.TraceTreeExpanding += TraceLogTree_Expanding;
        TraceThreadTabView.TraceTreeCollapsed += TraceLogTree_Collapsed;
        TraceThreadTabView.LogColumnHeaderPointerPressed += (s, a) => LogColumnHeader_PointerPressed(s, (PointerRoutedEventArgs)a);
        TraceThreadTabView.LogColumnHeaderPointerMoved += (s, a) => LogColumnHeader_PointerMoved(s, (PointerRoutedEventArgs)a);
        TraceThreadTabView.LogColumnHeaderPointerReleased += (s, a) => LogColumnHeader_PointerReleased(s, (PointerRoutedEventArgs)a);
        TraceThreadTabView.LogColumnHeaderPointerEntered += (s, a) => LogColumnHeader_PointerEntered(s, (PointerRoutedEventArgs)a);
        TraceThreadTabView.LogColumnHeaderPointerExited += (s, a) => LogColumnHeader_PointerExited(s, (PointerRoutedEventArgs)a);
        TraceStimulusCombo.SelectedIndex = (int)_traceStimulusMode;
        TraceButton.IsEnabled = !_autoProbe;
        RefreshHookBlockedState();
        Title = "GlassUI Studio";
        InitializeStudioWindow();

        TraceModeCombo.ItemsSource = new[] { "black", "opaqueBrush" };
        TraceModeCombo.SelectedIndex = 0;
        BuildApiTree();

        _loadingLanguage = true;
        LanguageCombo.ItemsSource = StudioResources.Languages;
        LanguageCombo.DisplayMemberPath = "DisplayName";
        SelectLanguageOption(StudioResources.CurrentLanguageTag);
        _loadingLanguage = false;

        // Reply-окно для WM_COPYDATA-ответов WndCompat должно жить на UI-потоке.
        ProcessStateQuery.EnsureReplyWindow();

        _probe = new ProbeService(DispatcherQueue);
        _probe.StateChanged += OnProbeStateChanged;
        _probe.HoverChanged += OnProbeHoverChanged;
        _probe.Locked += OnProbeLocked;
        _probe.Cancelled += OnProbeCancelled;
        _probe.Faulted += OnProbeFaulted;
        _probe.ArchMismatchChanged += OnProbeArchMismatch;
        _probe.MoveCursorAwayOnLock = _autoProbe;
        _probe.ActivateWindowOnDwell = _activateWindowBeforeTrace;
        _probe.ActivateWindowDwellMs = _activateWindowDwellMs;
        StudioLog.Info($"trace stimulus initial mode={_traceStimulusMode} cursorAwayOnLock={_probe.MoveCursorAwayOnLock}");
        _traceClient.MouseMoveBlockChanged = blocked => _probe.SetMouseMoveBlocked(blocked);
        Closed += (_, _) =>
        {
            // Temp предпросмотра не должен переживать студию: иначе платформа
            // применит его при рескане в следующий запуск цели молча.
            if (_doc is not null && PatchStore.HasTemp(_doc.Id))
                PatchStore.DiscardTemp(_doc.Id, out _);
            StopCaptureAvailabilityMonitoring();
            _sessionPreview?.Dispose();
            _sessionPreview = null;
            _probe.Dispose();
            _traceClient.Dispose();
        };

        _loaded = true;
        ApplyLanguage(resetStatus: true);
        StudioLog.Info($"MainWindow initialized (lang={StudioResources.CurrentLanguageTag}, " +
                       $"resources='{StudioResources.Get("App_Title")}')");

        _probe.Start();
        // Глаз дерева: события шаблона TreeViewItem не доставляются, а
        // шаблон помечает PointerPressed Handled до всплытия. Обработчики
        // на самом TreeView с handledEventsToo срабатывают всегда; глаз
        // определяется геометрией кнопки под курсором.
        WindowTreeView.AddHandler(UIElement.PointerPressedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(OnTreeViewPointerPressed), true);
        WindowTreeView.AddHandler(UIElement.PointerMovedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(OnTreeViewPointerMoved), true);
        WindowTreeView.AddHandler(UIElement.PointerExitedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(OnTreeViewPointerExited), true);
        RefreshLocalLibrary();
        UpdateProbeStateUi();
        UpdateTempButtons();
        // Шапка: ToggleButton платформы актуален без перезапуска студии —
        // внешняя остановка (Планировщик/LogViewer) видна в течение 2 с.
        _platformTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _platformTimer.Tick += (_, _) =>
        {
            try
            {
                RefreshPlatformToggle();
            }
            catch (Exception ex)
            {
                App.LogCrash("MainWindow.PlatformTimer", ex);
                StudioLog.Error("platform toggle refresh failed: " + ex);
            }
        };
        _platformTimer.Start();
        RefreshPlatformToggle();
        // Startup review: open every patch from the library for editing; temp.*
        // files are opened the same way and wait for Accept/Discard.
        StudioLog.Info($"startup patch scan: {LocalPatches.Count} item(s) in library");
        if (LocalList.Items.Count > 0)
            LocalList.SelectedIndex = 0;
        if (!_probe.HotkeyRegistered)
            StudioLog.Warn("global hotkey Ctrl+Alt+Shift+P was not registered; HUD only");
    }

    private static string T(string key) => StudioResources.Get(key);
    private static string F(string key, params object?[] args) => StudioResources.Format(key, args);

    private void InitializeStudioWindow()
    {
        try
        {
            SystemBackdrop = new MicaBackdrop();
        }
        catch (Exception ex)
        {
            StudioLog.Warn("Mica backdrop unavailable: " + ex.Message);
        }
        try
        {
            var (showCmd, left, top, width, height) = StudioWindowPlacement.LoadOrDefault();
            var appWindow = AppWindow;
            appWindow.Resize(new Windows.Graphics.SizeInt32(width, height));
            appWindow.Move(new Windows.Graphics.PointInt32(left, top));
            _normalRect = (left, top, width, height);
            _normalRectReady = true;
            appWindow.Changed += OnAppWindowChanged;
            if (appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.PreferredMinimumWidth = StudioWindowPlacement.MinWindowW;
                presenter.PreferredMinimumHeight = StudioWindowPlacement.MinWindowH;
                // Развёрнутое состояние восстанавливаем как состояние, а не
                // как гигантский «обычный» rect во весь монитор.
                if (showCmd == 3)
                    presenter.Maximize();
            }
            appWindow.Closing += OnAppWindowClosing;
            StudioLog.Info($"initial window placement: {width}x{height} @ {left},{top}");
        }
        catch (Exception ex)
        {
            StudioLog.Warn("window placement initialization failed: " + ex.Message);
        }
    }

    // Обычный (восстановленный) rect окна: при максимизации/сворачивании
    // Position/Size отдают служебный rect, а не пользовательский.
    private (int X, int Y, int Width, int Height) _normalRect;
    private bool _normalRectReady;

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored })
        {
            var pos = sender.Position;
            var size = sender.Size;
            if (size.Width > 0 && size.Height > 0)
            {
                _normalRect = (pos.X, pos.Y, size.Width, size.Height);
                _normalRectReady = true;
            }
        }
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        try
        {
            var presenter = sender.Presenter as OverlappedPresenter;
            if (presenter?.State == OverlappedPresenterState.Maximized && _normalRectReady)
            {
                StudioWindowPlacement.Save(3, _normalRect.X, _normalRect.Y, _normalRect.Width, _normalRect.Height);
                return;
            }
            if (presenter?.State == OverlappedPresenterState.Minimized && _normalRectReady)
            {
                StudioWindowPlacement.Save(1, _normalRect.X, _normalRect.Y, _normalRect.Width, _normalRect.Height);
                return;
            }
            var pos = sender.Position;
            var size = sender.Size;
            StudioWindowPlacement.Save(1, pos.X, pos.Y, size.Width, size.Height);
        }
        catch
        {
            // saving geometry must never block closing
        }
    }

    // ── Localization ─────────────────────────────────────────────────────────
    private void SelectLanguageOption(string tag)
    {
        foreach (var option in StudioResources.Languages)
        {
            if (string.Equals(option.Tag, tag, StringComparison.OrdinalIgnoreCase))
            {
                LanguageCombo.SelectedItem = option;
                return;
            }
        }
        LanguageCombo.SelectedIndex = 0;
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingLanguage || LanguageCombo.SelectedItem is not StudioResources.LanguageOption option)
            return;
        if (string.Equals(option.Tag, StudioResources.CurrentLanguageTag, StringComparison.OrdinalIgnoreCase))
            return;
        StudioResources.SetLanguage(option.Tag, persist: true);
        StudioLog.Info("language changed to " + StudioResources.CurrentLanguageTag);
        ApplyLanguage(resetStatus: true);
    }

    private List<RoleOption> BuildRoleOptions()
    {
        var options = new List<RoleOption>();
        foreach (var role in GlassPatchCatalog.Roles)
            options.Add(new RoleOption { Value = role, Label = T("Role_" + role) });
        return options;
    }

    private List<KindOption> BuildKindOptions()
    {
        var options = new List<KindOption>();
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string value, string label)
        {
            if (!added.Add(value))
                return;
            options.Add(new KindOption { Value = value, Label = label });
        }

        // Containers first so an unclassified WS_CHILD container is easy to find.
        Add("Unknown", T("Kind_Unknown"));
        Add("GenericContainer", T("Kind_ContainerGeneric"));
        Add("DelphiContainer", T("Kind_ContainerDelphi"));
        Add("WinForms_Window", T("Kind_ContainerWinForms"));
        Add("PopupMenu", T("Kind_PopupMenu"));
        Add("PopupTooltip", T("Kind_PopupTooltip"));
        Add("PopupGeneric", T("Kind_PopupGeneric"));
        foreach (var kind in GlassPatchCatalog.Kinds)
            Add(kind, kind);
        return options;
    }

    private void PopulateKindTiles()
    {
        KindTiles.Children.Clear();
        var tiles = new (string Role, string Kind)[]
        {
            ("Control", "GenericContainer"), ("Control", "Button"), ("Control", "Static"),
            ("Control", "Edit"), ("Control", "ListBox"), ("Control", "ComboBox"),
            ("Control", "ListView"), ("Control", "TreeView"), ("Control", "TabControl"),
            ("Control", "ToolBar"), ("Control", "ProgressBar"),
            ("Popup", "PopupMenu"), ("Popup", "PopupTooltip"), ("Popup", "PopupGeneric"),
            ("Ignored", "Unknown"),
        };
        foreach (var (role, kind) in tiles)
        {
            var option = _kindOptions.FirstOrDefault(o => string.Equals(o.Value, kind, StringComparison.OrdinalIgnoreCase));
            var button = new Button
            {
                Content = role == "Ignored" ? T("Role_Ignored") : (option?.Label ?? kind),
                Tag = (role, kind),
                Padding = new Thickness(8, 4, 8, 4),
                FontSize = 12,
            };
            button.Click += KindTile_Click;
            KindTiles.Children.Add(button);
        }
    }

    private void KindTile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ValueTuple<string, string> target })
            return;
        SelectRole(target.Item1);
        SelectKind(target.Item2);
        StudioLog.Info($"kind tile selected: role={target.Item1} kind={target.Item2}");
    }

    private string SelectedRole() => (RoleCombo.SelectedItem as RoleOption)?.Value ?? "";

    private void SelectRole(string? role)
    {
        var index = _roleOptions.FindIndex(o => string.Equals(o.Value, role, StringComparison.OrdinalIgnoreCase));
        RoleCombo.SelectedIndex = index >= 0 ? index : 0;
    }

    private string SelectedKind() => (KindCombo.SelectedItem as KindOption)?.Value ?? "";

    private void SelectKind(string? kind)
    {
        var index = _kindOptions.FindIndex(o => string.Equals(o.Value, kind, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            index = _kindOptions.FindIndex(o => o.Value == "Unknown");
        KindCombo.SelectedIndex = index >= 0 ? index : 0;
    }


    // ── API перехватов (левая колонка, верх) ────────────────────────────────
    // Каталог 16 API сгруппирован по DLL; чекбокс листа синхронизируется
    // с выбранными строками TraceList (Selected -> UpdateTracePreview).
    private sealed class ApiTreeNode : INotifyPropertyChanged
    {
        private bool _isChecked;
        public bool IsGroup { get; set; }
        public string Header { get; set; } = "";
        public string? Api { get; set; }
        public string SessionTag { get; set; } = "";
        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked == value) return;
                _isChecked = value;
                OnPropertyChanged(nameof(IsChecked));
            }
        }
        public CheckBox? Box { get; set; }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged(string name) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private sealed class ApiGroupState
    {
        public required TextBlock Chevron { get; init; }
        public string ModuleName { get; set; } = "";
        public Border? HeaderSurface { get; set; }
        public CheckBox? Box { get; set; }
        public List<ApiTreeNode> Children { get; } = [];
        public List<UIElement> Rows { get; } = [];
        public bool Expanded { get; set; } = true;
    }

    // Все узлы дерева API (для фильтра детуров зонда: отмеченные —
    // единственные устанавливаемые в подопытном процессе).
    private readonly List<ApiTreeNode> _apiTreeNodes = [];
    private readonly List<ApiGroupState> _apiTreeGroups = [];
    private bool _apiTreeSelectionChanging;
    private string _apiTreeFilter = "";

    // id отмеченных в дереве API; пустой список — фильтр не задан
    // (ApiProbe ставит все детуры).
    private List<uint> CheckedApiFilterIds()
    {
        var ids = new List<uint>();
        foreach (var node in _apiTreeNodes)
        {
            if (node.IsChecked && node.Api is not null &&
                PatchSessionClient.TryApiIdForName(node.Api, out var id))
                ids.Add(id);
        }
        return ids;
    }

    // Все детуры зонда (DebugDetourHooks + сессии + GradientFill): дерево
    // выбора для фильтра зонда. Патчевые API (каталог) дополнительно
    // переключают Selected в конструкторе патчей.
    // Сессионные API (BeginPaint/EndPaint/GetDC/GetDCEx/ReleaseDC/
    // CreateCompatibleDC/DeleteDC) в список не попадают: их детуры
    // ставятся всегда, независимо от выбора (как в PaintDispatcher).
    private static readonly (string Api, string Session)[] ProbeApis =
    [
        ("uxtheme!DrawThemeBackground", "paint"),
        ("uxtheme!DrawThemeBackgroundEx", "paint"),
        ("uxtheme!DrawThemeText", "getdc"),
        ("uxtheme!DrawThemeTextEx", "getdc"),
        ("uxtheme!GetThemeColor", ""),
        ("uxtheme!DrawTextWithGlow", "getdc"),
        ("uxtheme!SetSystemVisualStyle", ""),
        ("uxtheme!BeginBufferedPaint", ""),
        ("uxtheme!EndBufferedPaint", ""),
        ("uxtheme!BufferedPaintClear", ""),
        ("uxtheme!BufferedPaintSetAlpha", ""),
        ("user32!DrawTextW", "getdc"),
        ("user32!DrawTextA", "getdc"),
        ("user32!DrawTextExW", "getdc"),
        ("user32!DrawTextExA", "getdc"),
        ("user32!FillRect", "paint"),
        ("user32!AnimateWindow", ""),
        ("user32!SetClassLongPtrW", ""),
        ("user32!GetSysColorBrush", ""),
        ("user32!GetStockObject", ""),
        ("user32!GetSysColor", ""),
        ("gdi32!SetDCBrushColor", ""),
        ("user32!SetWindowCompositionAttribute", ""),
        ("gdi32!ExtTextOutW", "getdc"),
        ("gdi32!ExtTextOutA", "getdc"),
        ("gdi32!TextOutW", "getdc"),
        ("gdi32!TextOutA", "getdc"),
        ("gdi32!TabbedTextOutW", "getdc"),
        ("gdi32!TabbedTextOutA", "getdc"),
        ("gdi32!BitBlt", "paint"),
        ("gdi32!PatBlt", "paint"),
        ("gdi32!Rectangle", "paint"),
        ("gdi32!SetBkColor", "paint"),
        ("gdi32!CreateSolidBrush", ""),
        ("gdi32!SetDIBits", "paint"),
        ("gdi32!GdiDrawStream", "paint"),
        ("dwmapi!DwmExtendFrameIntoClientArea", ""),
        ("dwmapi!DwmEnableBlurBehindWindow", ""),
        ("dwmapi!DwmSetWindowAttribute", ""),
        ("msimg32!GradientFill", "paint"),
        ("dui70!PaintBackground", "paint"),
        ("gdi32!SelectObject", "paint"),
        ("gdi32!DeleteObject", ""),
        ("gdi32!CreateCompatibleBitmap", "paint"),
        ("gdi32!GetObjectW", ""),
        ("gdi32!GetObjectType", ""),
        ("gdi32!CreateRectRgn", "paint"),
        ("gdi32!GetClipRgn", "paint"),
        ("gdi32!SelectClipRgn", "paint"),
        ("gdi32!ExtSelectClipRgn", "paint"),
        ("gdi32!IntersectClipRect", "paint"),
        ("gdi32!ExcludeClipRect", "paint"),
        ("gdi32!GetRandomRgn", "paint"),
        ("gdi32!OffsetRgn", "paint"),
        ("gdi32!GetLayout", "paint"),
        ("gdi32!GetBoundsRect", "paint"),
        ("gdi32!SetBoundsRect", "paint"),
        ("gdi32!SetBkMode", "paint"),
        ("gdi32!SetTextColor", "paint"),
        ("gdi32!GetTextMetricsW", "paint"),
        ("gdi32!MoveToEx", "paint"),
        ("gdi32!SetTextAlign", "paint"),
        ("gdi32!GetDeviceCaps", "paint"),
        ("gdi32!GdiFlush", ""),
        ("gdi32!CreatePen", ""),
        ("gdi32!CreateFontW", ""),
    ];

    // Тот же жёлтый asset, что используется в GlassSettings file dialog.
    // Сначала читаем файл из каталога unpackaged app, затем используем
    // ms-appx fallback для packaged-сценария.
    private static ImageSource? LoadApiFolderIcon()
    {
        try
        {
            var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Assets", "folder.png"));
            if (File.Exists(path))
                return new BitmapImage(new Uri($"file:///{path.Replace('\\', '/')}"));
        }
        catch
        {
            // fallback ниже
        }
        try
        {
            return new BitmapImage(new Uri("ms-appx:///Assets/folder.png"));
        }
        catch
        {
            return null;
        }
    }

    private void BuildApiTree()
    {
        ApiTreePanel.Children.Clear();
        _apiTreeNodes.Clear();
        _apiTreeGroups.Clear();
        var catalogSession = GlassPatchCatalog.Hooks.ToDictionary(
            h => h.Api, h => h.DefaultSession, StringComparer.OrdinalIgnoreCase);
        // Маска выбора из реестра: бит i — ProbeApis[i]. Нет значения —
        // все включены (как по умолчанию).
        var savedMask = StudioProbeApis.Load();
        var probeApiIndex = ProbeApis.Select((p, i) => (p, i))
            .ToDictionary(x => x.p.Api, x => x.i, StringComparer.OrdinalIgnoreCase);
        var folderIcon = LoadApiFolderIcon();
        foreach (var group in ProbeApis
                     .GroupBy(p => p.Api.Split('!')[0], StringComparer.OrdinalIgnoreCase)
                     .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var state = new ApiGroupState
            {
                ModuleName = group.Key,
                Chevron = new TextBlock { Text = "▾", FontSize = 10, Width = 14, VerticalAlignment = VerticalAlignment.Center }
            };
            var groupBox = new CheckBox
            {
                IsThreeState = true,
                Height = TraceLogRowViewModel.RowHeight,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Tag = state,
            };
            state.Box = groupBox;
            _apiTreeGroups.Add(state);
            var header = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Height = TraceLogRowViewModel.RowHeight,
                MinHeight = TraceLogRowViewModel.RowHeight,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            header.Children.Add(groupBox);
            header.Children.Add(state.Chevron);
            header.Children.Add(new Image
            {
                Source = folderIcon,
                // Larger than the 20 px group checkbox; keep child rows
                // aligned with the group label below.
                Width = 24,
                Height = 24,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
            });
            header.Children.Add(new TextBlock
            {
                Text = group.Key + ".dll",
                Style = (Style)RootGrid.Resources["ApiGroupHeaderStyle"],
                VerticalAlignment = VerticalAlignment.Center,
            });
            header.Tag = state;
            header.Tapped += ApiGroupHeader_Tapped;
            var headerSurface = CreateApiTreeSurface(header);
            state.HeaderSurface = headerSurface;
            ApiTreePanel.Children.Add(headerSurface);

            foreach (var probeApi in group.OrderBy(p => p.Api, StringComparer.OrdinalIgnoreCase))
            {
                var node = new ApiTreeNode
                {
                    IsGroup = false,
                    Header = probeApi.Api.Split('!')[1],
                    Api = probeApi.Api,
                    // Тег сессии: из каталога патчей, если API патчевый,
                    // иначе из таблицы ProbeApis.
                    SessionTag = catalogSession.TryGetValue(probeApi.Api, out var sessionTag) ? sessionTag : probeApi.Session,
                };
                _apiTreeNodes.Add(node);
                state.Children.Add(node);
                var row = new Grid
                {
                    ColumnSpacing = 6,
                    Height = TraceLogRowViewModel.RowHeight,
                    MinHeight = TraceLogRowViewModel.RowHeight,
                    // Parent row has a 24 px folder column (8 px wider than
                    // the previous icon); preserve the label/checkbox alignment.
                    Margin = new Thickness(44, 0, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                // Сохранённая маска из реестра; нет значения — все включены.
                // Индексы ≥64 в одну QWord-маску не помещаются и всегда
                // включены (порядок ProbeApis — контракт маски, см. docs).
                var enabled = savedMask is null || probeApiIndex[probeApi.Api] >= 64 ||
                              (savedMask.Value & (1UL << probeApiIndex[probeApi.Api])) != 0;
                var box = new CheckBox
                {
                    Height = TraceLogRowViewModel.RowHeight,
                    MinWidth = 0,
                    MinHeight = 0,
                    Padding = new Thickness(0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Tag = node,
                    IsChecked = enabled,
                };
                box.Checked += ApiTreeToggle_Click;
                box.Unchecked += ApiTreeToggle_Click;
                node.Box = box;
                node.IsChecked = enabled;
                row.Children.Add(box);
                var nameText = new TextBlock
                {
                    Text = node.Header,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.NoWrap,
                };
                Grid.SetColumn(nameText, 1);
                row.Children.Add(nameText);
                var (bg, fg) = SessionPillColors(node.SessionTag);
                var tag = new Border
                {
                    Padding = new Thickness(6, 2, 6, 2),
                    CornerRadius = new CornerRadius(8),
                    Background = new SolidColorBrush(bg),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(tag, 2);
                tag.Child = new TextBlock
                {
                    Text = node.SessionTag,
                    FontSize = 10,
                    Foreground = new SolidColorBrush(fg),
                };
                row.Children.Add(tag);
                var surface = CreateApiTreeSurface(row);
                state.Rows.Add(surface);
                ApiTreePanel.Children.Add(surface);
            }

            // A group checkbox is indeterminate when only part of its subtree
            // is selected. Attach handlers after restoring the saved mask so
            // initialization cannot recursively toggle the group.
            groupBox.IsChecked = GetApiGroupCheckState(state.Children);
            groupBox.Checked += ApiTreeGroupToggle_Click;
            groupBox.Unchecked += ApiTreeGroupToggle_Click;
            groupBox.Indeterminate += ApiTreeGroupToggle_Click;
        }
        ApplyApiTreeFilter();
    }

    private Border CreateApiTreeSurface(UIElement content)
    {
        var layout = new Grid { Height = TraceLogRowViewModel.RowHeight };
        layout.Children.Add(content);
        var highlight = new Border
        {
            Margin = new Thickness(1),
            BorderThickness = new Thickness(3),
            CornerRadius = new CornerRadius(6),
            BorderBrush = WindowNode.NoHighlightBrush,
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
            IsHitTestVisible = false,
        };
        layout.Children.Add(highlight);
        var surface = new Border
        {
            Height = TraceLogRowViewModel.RowHeight,
            MinHeight = TraceLogRowViewModel.RowHeight,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = layout,
            Tag = highlight,
        };
        surface.PointerEntered += ApiTreeRow_PointerEntered;
        surface.PointerExited += ApiTreeRow_PointerExited;
        return surface;
    }

    private void UpdateApiTreeEmptyState()
    {
        if (ApiTreeScroll is null || ApiTreeEmptyText is null)
            return;
        var hasNodes = _apiTreeFilter.Length == 0
            ? _apiTreeNodes.Count > 0
            : _apiTreeGroups.Any(g => g.HeaderSurface?.Visibility == Visibility.Visible);
        ApiTreeScroll.Visibility = hasNodes ? Visibility.Visible : Visibility.Collapsed;
        ApiTreeEmptyText.Visibility = hasNodes ? Visibility.Collapsed : Visibility.Visible;
        ApiTreeEmptyText.Text = T(_apiTreeFilter.Length == 0 ? "ApiTree_EmptyHint" : "ApiTree_FilterEmptyHint");
    }

    private static readonly Brush ApiTreeTransparentBrush =
        new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));

    // Полосатость дерева API по видимому порядку строк, как у дерева трассы:
    // чередование пересчитывается при построении и при сворачивании /
    // разворачивании групп, чтобы скрытые строки не сдвигали чётность.
    private void UpdateApiTreeStripes()
    {
        if (ApiTreePanel is null)
            return;
        var altBrush = Application.Current?.Resources["SubtleFillColorTertiaryBrush"] as Brush;
        var index = 0;
        foreach (var child in ApiTreePanel.Children)
        {
            if (child is not Border surface)
                continue;
            var visible = surface.Visibility != Visibility.Collapsed;
            surface.Background = visible && (index++ & 1) == 1 && altBrush is not null
                ? altBrush
                : ApiTreeTransparentBrush;
        }
    }

    private static (Windows.UI.Color Bg, Windows.UI.Color Fg) SessionPillColors(string session) =>
        session switch
        {
            "paint" => (Windows.UI.Color.FromArgb(36, 46, 125, 50), Windows.UI.Color.FromArgb(255, 27, 94, 32)),
            "getdc" => (Windows.UI.Color.FromArgb(36, 123, 31, 162), Windows.UI.Color.FromArgb(255, 74, 20, 140)),
            "compatdc" => (Windows.UI.Color.FromArgb(36, 21, 101, 192), Windows.UI.Color.FromArgb(255, 13, 71, 161)),
            _ => (Windows.UI.Color.FromArgb(36, 97, 97, 97), Windows.UI.Color.FromArgb(255, 66, 66, 66)),
        };

    // Фильтр дерева API — аналогично фильтру дерева окна: совпадение по
    // имени API показывает строку и её группу; совпадение по имени модуля
    // показывает группу целиком со всеми детьми. Пустой фильтр возвращает
    // обычное состояние (раскрытие групп как до фильтра).
    private void ApiTreeFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        _apiTreeFilter = ApiTreeFilterBox.Text.Trim();
        ApplyApiTreeFilter();
    }

    private void ApplyApiTreeFilter()
    {
        var filter = _apiTreeFilter;
        foreach (var group in _apiTreeGroups)
        {
            var moduleMatches = filter.Length > 0 &&
                (group.ModuleName + ".dll").Contains(filter, StringComparison.OrdinalIgnoreCase);
            var groupVisible = filter.Length == 0 || moduleMatches ||
                group.Children.Any(child => ApiTreeNodeMatchesFilter(child, filter));
            if (group.HeaderSurface is { } headerSurface)
                headerSurface.Visibility = groupVisible ? Visibility.Visible : Visibility.Collapsed;
            for (var i = 0; i < group.Children.Count; i++)
            {
                var childVisible = filter.Length == 0
                    ? group.Expanded
                    : moduleMatches || ApiTreeNodeMatchesFilter(group.Children[i], filter);
                group.Rows[i].Visibility = childVisible ? Visibility.Visible : Visibility.Collapsed;
            }
            group.Chevron.Text = filter.Length == 0 && !group.Expanded ? "▸" : "▾";
        }
        UpdateApiTreeEmptyState();
        UpdateApiTreeStripes();
    }

    private static bool ApiTreeNodeMatchesFilter(ApiTreeNode node, string filter) =>
        node.Header.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        (node.Api is not null && node.Api.Contains(filter, StringComparison.OrdinalIgnoreCase));

    private void ApiGroupHeader_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        // A parent checkbox must not also collapse/expand its group.
        if (e.OriginalSource is DependencyObject source &&
            (source is CheckBox || FindAncestor<CheckBox>(source) is not null))
            return;
        if (sender is not StackPanel { Tag: ApiGroupState state })
            return;
        // При активном фильтре раскрытие задаёт фильтр, а не ручной тоггл.
        if (_apiTreeFilter.Length > 0)
            return;
        state.Expanded = !state.Expanded;
        state.Chevron.Text = state.Expanded ? "▾" : "▸";
        foreach (var row in state.Rows)
            row.Visibility = state.Expanded ? Visibility.Visible : Visibility.Collapsed;
        UpdateApiTreeStripes();
    }

    private static bool? GetApiGroupCheckState(IReadOnlyList<ApiTreeNode> children)
    {
        if (children.Count == 0)
            return false;
        var allChecked = true;
        var allUnchecked = true;
        foreach (var child in children)
        {
            allChecked &= child.IsChecked;
            allUnchecked &= !child.IsChecked;
        }
        if (allChecked)
            return true;
        if (allUnchecked)
            return false;
        return null;
    }

    private void SetApiNodeChecked(ApiTreeNode node, bool isChecked)
    {
        node.IsChecked = isChecked;
        if (node.Box is { } box && box.IsChecked != isChecked)
            box.IsChecked = isChecked;
        foreach (var vm in TraceEvents.Where(v => !v.IsSessionHeader &&
                     string.Equals(v.Api, node.Api, StringComparison.OrdinalIgnoreCase)))
        {
            vm.Selected = isChecked;
        }
        // Selected -> NotifyEdited -> UpdateTracePreview
    }

    private void UpdateApiGroupCheckState(ApiGroupState? state)
    {
        if (state is null || state.Box is not { } box)
            return;
        box.IsChecked = GetApiGroupCheckState(state.Children);
    }

    private void SaveApiTreeSelection()
    {
        // Выбор API зонда запоминается исключительно маской
        // ProbeApisMask (бит i — ProbeApis[i]); индексы ≥64 в неё не
        // помещаются и не сохраняются (при загрузке всегда включены).
        ulong mask = 0;
        for (var i = 0; i < ProbeApis.Length; i++)
        {
            if (i < 64 && _apiTreeNodes.FirstOrDefault(n => string.Equals(n.Api, ProbeApis[i].Api, StringComparison.OrdinalIgnoreCase))?.IsChecked == true)
                mask |= 1UL << i;
        }
        StudioProbeApis.Save(mask);
    }

    private void ApiTreeToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_apiTreeSelectionChanging || sender is not CheckBox box ||
            box.Tag is not ApiTreeNode node || node.Api is null)
            return;
        _apiTreeSelectionChanging = true;
        try
        {
            // CheckBox меняет своё состояние раньше обработчика, а ApiTreeNode —
            // отдельный источник для CheckedApiFilterIds и сохраняемой маски.
            SetApiNodeChecked(node, box.IsChecked == true);
            UpdateApiGroupCheckState(_apiTreeGroups.FirstOrDefault(g => g.Children.Contains(node)));
        }
        finally
        {
            _apiTreeSelectionChanging = false;
        }
        SaveApiTreeSelection();
    }

    private void ApiTreeGroupToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_apiTreeSelectionChanging || sender is not CheckBox box ||
            box.Tag is not ApiGroupState state)
            return;
        _apiTreeSelectionChanging = true;
        try
        {
            // Checking a parent is an explicit select-all operation for its
            // complete subtree. Programmatic indeterminate updates are filtered
            // by _apiTreeSelectionChanging and never reach this handler.
            var isChecked = box.IsChecked == true;
            foreach (var child in state.Children)
                SetApiNodeChecked(child, isChecked);
            box.IsChecked = isChecked;
        }
        finally
        {
            _apiTreeSelectionChanging = false;
        }
        SaveApiTreeSelection();
    }

    private static Brush GetTreeRowHoverBackground()
    {
        try
        {
            if (Application.Current.Resources["TreeViewItemBackgroundPointerOver"] is Brush brush)
                return brush;
        }
        catch (KeyNotFoundException)
        {
            // The fallback keeps the manual API rows usable in a minimal
            // ResourceDictionary as well as in the normal WinUI theme.
        }
        return new SolidColorBrush(Windows.UI.Color.FromArgb(32, 0, 120, 215));
    }

    private void ApiTreeRow_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Border surface)
            return;
        surface.Background = GetTreeRowHoverBackground();
        if (surface.Tag is Border highlight)
            highlight.BorderBrush = WindowNode.HoverHighlightBrush;
    }

    private void ApiTreeRow_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Border surface)
            return;
        surface.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        if (surface.Tag is Border highlight)
            highlight.BorderBrush = WindowNode.NoHighlightBrush;
    }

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

    private void LogColumnHeader_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is not Border { Tag: string kind } border ||
            FindTraceLogHeader(border) is not { } header)
            return;
        _dragLogColumn = kind;
        _dragLogHeader = header;
        _dragLogStartX = e.GetCurrentPoint(header).Position.X;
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
        var dx = e.GetCurrentPoint(_dragLogHeader).Position.X - _dragLogStartX;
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
        IReadOnlyList<TraceRawEntry> raw, TraceLogBuildOptions options)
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

    private async Task RefreshTraceLog(IReadOnlyList<TraceRawEntry> raw, bool activateStudioBeforeAnalysis = false)
    {
        // Разбор зондовой трассы стартует с активной студией: пользователь
        // только что работал в исследуемом окне, и проекция должна
        // открыться перед глазами, а не под чужим окном.
        if (activateStudioBeforeAnalysis)
            ActivateStudioWindowBeforeAnalysis();
        // Capture the layout values and one wall-clock/uptime anchor on the UI
        // thread, then build the complete plain projection away from UI.
        _traceLogTimeAnchor = TraceLogTimeAnchor.Capture();
        var options = CurrentTraceLogBuildOptions();
        SetTraceAnalysisProgress(80);
        StudioLog.Info($"trace log projection start raw={raw.Count}");
        var projectionWatch = System.Diagnostics.Stopwatch.StartNew();
        var projection = await Task.Run(() => BuildTraceLogProjection(raw, options));
        StudioLog.Info($"trace log projection built raw={raw.Count} ms={projectionWatch.ElapsedMilliseconds}");
        SetTraceAnalysisProgress(92);
        var applyWatch = System.Diagnostics.Stopwatch.StartNew();
        ApplyTraceLogProjection(projection);
        _currentTraceRaw = raw;
        StudioLog.Info($"trace log applied ms={applyWatch.ElapsedMilliseconds}");
    }

    private void ActivateStudioWindowBeforeAnalysis()
    {
        IntPtr hwnd;
        try
        {
            hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        }
        catch
        {
            return;
        }
        if (hwnd == IntPtr.Zero || NativeMethods.GetForegroundWindow() == hwnd)
            return;
        var activated = NativeMethods.TryActivateWindow(hwnd);
        StudioLog.Info($"studio window activated before trace analysis ok={activated}");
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
        foreach (var thread in TraceThreads)
        {
            foreach (var tree in FindTraceLogTrees(thread))
                RebuildTraceTree(tree, thread);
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
        thread.Rows.Add(row);

        var childAncestors = new List<bool>(ancestors) { !isLast };
        for (var i = 0; i < node.Children.Count; i++)
        {
            var child = BuildTraceLogRow(thread, node.Children[i],
                isLast: i == node.Children.Count - 1,
                ancestors: childAncestors, inheritedSession: session, options: options);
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
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (TraceThreadForTree(tree) is { } liveThread)
            {
                RefreshTraceThreadWidth(tree, liveThread);
                RefreshTraceLogHeaders();
            }
        });
    }

    private void TraceLogTree_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TreeView tree || TraceThreadForTree(tree) is not { } thread)
            return;
        ConfigureTraceLogHorizontalScroll(tree);
        RebuildTraceTree(tree, thread);
        SynchronizeTraceLogSelection(tree);
        RefreshTraceLogHeaders();
        EnqueueTraceThreadWidthRefresh(tree);
    }

    private void TraceLogTree_SizeChanged(object sender, SizeChangedEventArgs e)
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
        UpdateTraceContentWidth(thread);
    }

    private void TraceLogTree_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs e)
    {
        if (sender is not TreeView tree || !tree.IsLoaded ||
            e.NewValue is not TraceThreadLogViewModel thread)
            return;
        ConfigureTraceLogHorizontalScroll(tree);
        RebuildTraceTree(tree, thread);
        SynchronizeTraceLogSelection(tree);
        EnqueueTraceThreadWidthRefresh(tree);
    }

    private void TraceThreadTabView_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        // Деревья потоков постоянны (ThreadTabHost): выбранное дерево уже
        // в визуальном дереве и загружено — синхронизируем выделение
        // сразу, без пересборки при возврате на вкладку.
        var tree = GetActiveTraceThread() is { } thread
            ? FindTraceLogTrees(thread).FirstOrDefault(candidate => candidate.IsLoaded)
            : null;
        if (tree is null)
            SetSelectedTraceLogRow(null, null);
        else
            SynchronizeTraceLogSelection(tree);
        ClearTraceSearchMatches();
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
        TraceThreads.Any(thread => thread.Rows.Count > 0);

    private List<CallParamRow> _callParamRoots = [];

    // Развёрнутая проекция карточки: плоский список видимых строк с
    // пересчётом полос по видимому порядку (как в дереве трассы).
    private List<CallParamRow> FlattenCallParams()
    {
        var flat = new List<CallParamRow>();
        void Walk(IReadOnlyList<CallParamRow> rows, int level)
        {
            foreach (var paramRow in rows)
            {
                paramRow.Level = level;
                paramRow.IsAltRow = (flat.Count & 1) == 1;
                flat.Add(paramRow);
                if (paramRow.IsExpanded && paramRow.HasChildren)
                    Walk(paramRow.Children, level + 1);
            }
        }
        Walk(_callParamRoots, 0);
        return flat;
    }

    private void RefreshCallParamsList() =>
        CallParamsList.ItemsSource = FlattenCallParams();

    private bool _callParamToggleAnimating;
    private CancellationTokenSource? _callParamAnimCts;

    private async void CallParamExpand_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CallParamRow paramRow } || !paramRow.HasChildren)
            return;
        try
        {
            await AnimateCallParamToggleAsync(paramRow);
        }
        catch (OperationCanceledException)
        {
            // Смена выбранного вызова отменяет анимацию; finally всё равно
            // приводит строки в согласованное состояние.
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.CallParamExpand_Click", ex);
        }
    }

    // Разворот строки карточки — как у дерева трассы: компенсируем
    // скачок layout контр-сдвигом следующих строк и анимируем
    // смещение/прозрачность за 180 мс (см. AnimateTraceLogToggleAsync).
    private async Task AnimateCallParamToggleAsync(CallParamRow row)
    {
        if (_callParamToggleAnimating)
            return;
        var expanding = !row.IsExpanded;
        var roots = _callParamRoots;
        if (!TraceLogAnimationsEnabled())
        {
            var instantScroll = FindDescendant<ScrollViewer>(CallParamsList);
            var instantAnchor = CaptureCallParamsScrollAnchor(instantScroll, FlattenCallParams(), row);
            row.IsExpanded = expanding;
            RefreshCallParamsList();
            CallParamsList.UpdateLayout();
            RestoreCallParamsScrollAnchor(instantScroll, FlattenCallParams(), row, instantAnchor);
            return;
        }
        _callParamToggleAnimating = true;
        using var cancellation = new CancellationTokenSource();
        _callParamAnimCts = cancellation;
        var before = FlattenCallParams();
        row.IsExpanded = expanding;
        var after = FlattenCallParams();
        row.IsExpanded = !expanding;
        var beforeSet = before.ToHashSet();
        var afterSet = after.ToHashSet();
        var added = after.Where(item => !beforeSet.Contains(item)).ToList();
        var removed = before.Where(item => !afterSet.Contains(item)).ToList();
        var addedSet = added.ToHashSet();
        var removedSet = removed.ToHashSet();
        var union = before.Concat(after).Distinct().ToList();
        var beforeIndex = before.Select((item, index) => (item, index)).ToDictionary(pair => pair.item, pair => pair.index);
        var afterIndex = after.Select((item, index) => (item, index)).ToDictionary(pair => pair.item, pair => pair.index);
        // Якорь прокрутки — как у дерева трассы: позиция разворачиваемой
        // строки; замена ItemsSource в Refresh может сбросить offset
        // внутреннего ScrollViewer, восстановление возвращает его на место.
        var scrollViewer = FindDescendant<ScrollViewer>(CallParamsList);
        var scrollAnchor = CaptureCallParamsScrollAnchor(scrollViewer, before, row);
        var startOffsets = new Dictionary<CallParamRow, double>(union.Count);
        var targetOffsets = new Dictionary<CallParamRow, double>(union.Count);
        var applied = false;
        try
        {
            if (expanding)
            {
                // Как у дерева трассы: контр-сдвиг выставляем ДО применения
                // проекции — пересоздаваемые контейнеры сразу рождаются на
                // месте. Высоты добавленных строк ещё не измерены: 28 (фикс).
                var heights = MeasureCallParamHeights(before);
                foreach (var item in union)
                {
                    var start = 0d;
                    if (beforeSet.Contains(item))
                    {
                        var shift = added.Where(addedRow => afterIndex[addedRow] < afterIndex[item])
                            .Sum(addedRow => heights.GetValueOrDefault(addedRow, 28d));
                        start = -shift;
                    }
                    startOffsets[item] = start;
                    targetOffsets[item] = 0d;
                    item.AnimationOffsetY = start;
                    item.AnimationOpacity = addedSet.Contains(item) ? 0 : 1;
                }
                row.IsExpanded = true;
                RefreshCallParamsList();
                applied = true;
                CallParamsList.UpdateLayout();
                RestoreCallParamsScrollAnchor(scrollViewer, after, row, scrollAnchor);
                await AnimateCallParamRowsAsync(union, startOffsets, targetOffsets, addedSet, removedSet, expanding, cancellation.Token);
            }
            else
            {
                var heights = MeasureCallParamHeights(before);
                foreach (var item in union)
                {
                    var target = 0d;
                    if (afterSet.Contains(item))
                    {
                        var shift = removed.Where(removedRow => beforeIndex[removedRow] < beforeIndex[item])
                            .Sum(removedRow => heights.GetValueOrDefault(removedRow, 28d));
                        target = -shift;
                    }
                    startOffsets[item] = 0d;
                    targetOffsets[item] = target;
                    item.AnimationOffsetY = 0d;
                    item.AnimationOpacity = 1;
                }
                await AnimateCallParamRowsAsync(union, startOffsets, targetOffsets, addedSet, removedSet, expanding, cancellation.Token);
                row.IsExpanded = false;
                if (ReferenceEquals(_callParamRoots, roots))
                {
                    RefreshCallParamsList();
                    CallParamsList.UpdateLayout();
                    RestoreCallParamsScrollAnchor(scrollViewer, after, row, scrollAnchor);
                }
                applied = true;
            }
        }
        finally
        {
            if (!applied && ReferenceEquals(_callParamRoots, roots))
            {
                row.IsExpanded = expanding;
                RefreshCallParamsList();
                CallParamsList.UpdateLayout();
                RestoreCallParamsScrollAnchor(scrollViewer, FlattenCallParams(), row, scrollAnchor);
            }
            foreach (var item in union)
            {
                item.AnimationOffsetY = 0;
                item.AnimationOpacity = 1;
            }
            if (ReferenceEquals(_callParamAnimCts, cancellation))
                _callParamAnimCts = null;
            _callParamToggleAnimating = false;
        }
    }

    private Dictionary<CallParamRow, double> MeasureCallParamHeights(IReadOnlyList<CallParamRow> rows)
    {
        var heights = new Dictionary<CallParamRow, double>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var height = 28d;
            if (CallParamsList.ContainerFromIndex(i) is FrameworkElement { ActualHeight: > 0 } container)
                height = container.ActualHeight;
            heights[rows[i]] = height;
        }
        return heights;
    }

    // Якорь прокрутки карточки — как у дерева трассы (RestoreTraceLogScroll):
    // запоминаем offset и позицию разворачиваемой строки в содержимом списка.
    // Собственное положение строки не зависит от её детей, поэтому после
    // перестройки проекции числовой offset сохраняется как был: строки выше
    // не двигаются, следующие строки завершают анимацию контр-сдвига ровно
    // в своих новых layout-позициях — без сдвига таблицы и без прыжка в конце.
    private (double Vertical, double Horizontal, double? RowY) CaptureCallParamsScrollAnchor(
        ScrollViewer? scrollViewer, List<CallParamRow> rows, CallParamRow toggledRow)
    {
        if (scrollViewer is null)
            return (0, 0, null);
        return (scrollViewer.VerticalOffset, scrollViewer.HorizontalOffset,
            CallParamContentY(scrollViewer, rows, toggledRow));
    }

    private void RestoreCallParamsScrollAnchor(
        ScrollViewer? scrollViewer, List<CallParamRow> rows,
        CallParamRow toggledRow, (double Vertical, double Horizontal, double? RowY) anchor)
    {
        if (scrollViewer is null || rows.Count == 0)
            return;
        scrollViewer.UpdateLayout();
        var afterY = CallParamContentY(scrollViewer, rows, toggledRow);
        var target = anchor.RowY is double beforeY && afterY is double currentY
            ? anchor.Vertical + currentY - beforeY
            : anchor.Vertical;
        if (Math.Abs(scrollViewer.VerticalOffset - target) > 0.5 ||
            Math.Abs(scrollViewer.HorizontalOffset - anchor.Horizontal) > 0.5)
            scrollViewer.ChangeView(anchor.Horizontal, target, null, disableAnimation: true);
    }

    private double? CallParamContentY(
        ScrollViewer? scrollViewer, List<CallParamRow> rows, CallParamRow row)
    {
        if (scrollViewer?.Content is not UIElement content)
            return null;
        var index = rows.IndexOf(row);
        if (index < 0)
            return null;
        if (CallParamsList.ContainerFromIndex(index) is FrameworkElement container)
        {
            try
            {
                return container.TransformToVisual(content)
                    .TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            }
            catch (Exception)
            {
                // Контейнер ещё не связан с деревом визуалов — сумма высот ниже.
            }
        }
        var heights = MeasureCallParamHeights(rows);
        var top = 0d;
        for (var i = 0; i < index; i++)
            top += heights.GetValueOrDefault(rows[i], 28d);
        return top;
    }

    private static async Task AnimateCallParamRowsAsync(
        IReadOnlyList<CallParamRow> rows,
        IReadOnlyDictionary<CallParamRow, double> startOffsets,
        IReadOnlyDictionary<CallParamRow, double> targetOffsets,
        HashSet<CallParamRow> added,
        HashSet<CallParamRow> removed,
        bool expanding,
        CancellationToken cancellationToken)
    {
        const int durationMs = 180;
        const int frameMs = 16;
        var startTicks = Environment.TickCount64;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var elapsed = Environment.TickCount64 - startTicks;
            var linear = Math.Min(1d, elapsed / (double)durationMs);
            var eased = 1 - Math.Pow(1 - linear, 3);
            foreach (var paramRow in rows)
            {
                var start = startOffsets[paramRow];
                var target = targetOffsets[paramRow];
                paramRow.AnimationOffsetY = start + (target - start) * eased;
                if (added.Contains(paramRow))
                    paramRow.AnimationOpacity = expanding ? eased : 1;
                else if (removed.Contains(paramRow))
                    paramRow.AnimationOpacity = expanding ? 1 : 1 - eased;
            }
            if (linear >= 1)
                break;
            await Task.Delay(frameMs, cancellationToken);
        }
    }

    private void UpdateTraceUiState(TraceLogRowViewModel? row = null)
    {
        if (TraceEmptyText is null || TraceThreadTabView is null ||
            CallCard is null || CallParamsList is null)
            return;
        row ??= _selectedTraceLogRow;
        var hasSnapshot = HasTraceSnapshot();
        TraceEmptyText.Visibility = hasSnapshot ? Visibility.Collapsed : Visibility.Visible;
        TraceThreadTabView.Visibility = hasSnapshot ? Visibility.Visible : Visibility.Collapsed;
        CallCard.Visibility = hasSnapshot ? Visibility.Visible : Visibility.Collapsed;
        CallParamsList.Visibility = Visibility.Visible;
        // Новый выбранный вызов перестраивает строки карточки: анимацию
        // разворота старой проекции отменяем (finally приводит её в норму).
        _callParamAnimCts?.Cancel();
        if (hasSnapshot && row is not null)
        {
            var map = row.Owner is { } owner
                ? BuildTraceObjectMap(owner, owner.Rows.IndexOf(row))
                : null;
            _callParamRoots = BuildCallParamRows(row.Raw, map);
            RefreshCallParamsList();
        }
        else
        {
            _callParamRoots = [];
            CallParamsList.ItemsSource = Array.Empty<CallParamRow>();
        }
    }

    // ── Поиск по трассе (findbar по Ctrl+F) ─────────────────────────────────
    // Навигация без фильтрации списка: совпадения считаются по всем полям
    // строки — API, вызыватель, текст, значения параметров карточки, а для
    // числового запроса также HWND/HDC/возврат (открыватель сессии находится
    // по возвращённому HDC и сам попадает в результаты), цвет, часть/
    // состояние и прямоугольник. Enter — следующее, Shift+Enter — предыдущее.
    // Активный поток — по SelectedIndex в TraceThreads: надёжно независимо
    // от того, что именно возвращает SelectedItem у TabView (контейнер или
    // элемент данных). Остальные ветки — фолбэки.
    private TraceThreadLogViewModel? GetActiveTraceThread()
    {
        if (TraceThreadTabView is { } tabView)
        {
            if (tabView.SelectedIndex >= 0 && tabView.SelectedIndex < TraceThreads.Count)
                return TraceThreads[tabView.SelectedIndex];
            if (tabView.SelectedItem is TraceThreadLogViewModel selectedThread)
                return selectedThread;
        }
        if (GetActiveTraceLogTree() is { } tree)
            return TraceThreadForTree(tree);
        return _selectedTraceLogRow?.Owner;
    }

    private TreeView? GetActiveTraceLogTree()
    {
        // Дерево активного потока постоянно в хосте (ThreadTabHost) —
        // достаточно найти его в визуальном дереве по владельцу-потоку.
        if (GetActiveTraceThread() is { } thread)
        {
            foreach (var candidate in FindTraceLogTrees(thread))
                if (candidate.IsLoaded)
                    return candidate;
        }
        return _selectedTraceLogTree;
    }

    // WASDK 2.1: у KeyRoutedEventArgs нет KeyModifiers — модификаторы
    // читаем из состояния клавиатуры текущего потока.
    private static bool IsVirtualKeyDown(VirtualKey key) =>
        (int)InputKeyboardSource.GetKeyStateForCurrentThread(key) != 0;

    // Фокус внутри дерева снимка трассы (само дерево или его строки)?
    // Чужие деревья (окно слева) сюда не относятся: у них нет потока трассы.
    private bool IsTraceLogFocused()
    {
        var focused = Content is FrameworkElement content
            ? FocusManager.GetFocusedElement(content.XamlRoot) as DependencyObject
            : null;
        for (var current = focused; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is TreeView tree && TraceThreadForTree(tree) is not null)
                return true;
            if (current is TabView)
                break;
        }
        return false;
    }

    private void SetTraceSearchBarVisible(bool visible)
    {
        TraceSearchBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible)
        {
            TraceSearchBox.Focus(FocusState.Programmatic);
            TraceSearchBox.SelectAll();
            // Открытие панели выбор в списке не трогает: переход к совпадениям —
            // только по вводу/Enter, иначе Ctrl+F возвращал выделение строки.
            if (!string.IsNullOrWhiteSpace(TraceSearchBox.Text))
                RebuildTraceSearchMatches(jumpToFirst: false);
        }
        else
        {
            ClearTraceSearchMatches();
            GetActiveTraceLogTree()?.Focus(FocusState.Programmatic);
        }
    }

    private void TraceSearchBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
            return;
        e.Handled = true;
        GotoTraceSearchMatch(IsVirtualKeyDown(VirtualKey.LeftShift) || IsVirtualKeyDown(VirtualKey.RightShift) ? -1 : 1);
    }

    // Таймер как в поиске GlassSettings: ввод не пересчитывает совпадения на
    // каждое нажатие (полный пересчёт по всем строкам тяжёлый) — поиск
    // запускается после паузы, счётчик обновляется сразу по готовности.
    private void TraceSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        EnsureTraceSearchTimer();
        _traceSearchTimer!.Stop();
        ClearTraceSearchMatches();
        if (!string.IsNullOrWhiteSpace(TraceSearchBox.Text))
            _traceSearchTimer.Start();
    }

    private void EnsureTraceSearchTimer()
    {
        if (_traceSearchTimer is not null)
            return;
        _traceSearchTimer = DispatcherQueue.CreateTimer();
        _traceSearchTimer.Interval = TimeSpan.FromMilliseconds(1000);
        _traceSearchTimer.IsRepeating = false;
        _traceSearchTimer.Tick += TraceSearchTimer_OnTick;
    }

    private void TraceSearchTimer_OnTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        _traceSearchTimer?.Stop();
        RebuildTraceSearchMatches(jumpToFirst: true);
    }

    private void TraceSearchPrev_Click(object sender, RoutedEventArgs e) => GotoTraceSearchMatch(-1);

    private void TraceSearchNext_Click(object sender, RoutedEventArgs e) => GotoTraceSearchMatch(1);

    private void TraceSearchClose_Click(object sender, RoutedEventArgs e) => SetTraceSearchBarVisible(false);

    // ToggleMenuFlyoutItem: события Checked/Unchecked нет (WMC0011) —
    // только Click; к моменту Click элемент уже переключил IsChecked.
    private void TraceSearchMatchCase_Click(object sender, RoutedEventArgs e)
    {
        _traceSearchMatchCase = sender is ToggleMenuFlyoutItem { IsChecked: true };
        RebuildTraceSearchMatches(jumpToFirst: false);
    }

    private void TraceSearchWrap_Click(object sender, RoutedEventArgs e) =>
        _traceSearchWrap = sender is ToggleMenuFlyoutItem { IsChecked: true };

    private void ClearTraceSearchMatches()
    {
        // Поколение инвалидирует фоновый пересчёт, если он ещё идёт.
        _traceSearchGeneration++;
        _traceSearchMatches.Clear();
        _traceSearchIndex = -1;
        UpdateTraceSearchCounter();
    }

    // Совпадения считаем в фоне по снимку строк (BuildCallParamRows чист —
    // только форматирование строк), результат применяем на UI-потоке;
    // поколение отбрасывает устаревшие результаты при быстром вводе.
    private async void RebuildTraceSearchMatches(bool jumpToFirst)
    {
        var generation = ++_traceSearchGeneration;
        _traceSearchMatches.Clear();
        _traceSearchIndex = -1;
        UpdateTraceSearchCounter();
        var query = TraceSearchBox.Text.Trim();
        if (query.Length == 0 || GetActiveTraceThread() is not { } thread)
            return;
        var rows = thread.Rows.ToArray();
        var matchCase = _traceSearchMatchCase;
        var hasNumber = TryParseTraceSearchNumber(query, out var number);
        List<TraceLogRowViewModel> found;
        try
        {
            found = await Task.Run(() =>
            {
                var result = new List<TraceLogRowViewModel>();
                foreach (var row in rows)
                {
                    bool matches;
                    try { matches = TraceRowMatchesSearch(row, query, hasNumber, number, matchCase); }
                    catch { matches = false; }
                    if (matches)
                        result.Add(row);
                }
                return result;
            });
        }
        catch
        {
            return;
        }
        // Применение — строго на UI-потоке, независимо от контекста await.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (generation != _traceSearchGeneration)
                return;
            _traceSearchMatches.Clear();
            _traceSearchMatches.AddRange(found);
            UpdateTraceSearchCounter();
            if (jumpToFirst && _traceSearchMatches.Count > 0)
                GotoTraceSearchMatch(1);
        });
    }

    private void GotoTraceSearchMatch(int delta)
    {
        // Дебаунс ещё не отработал (текст введён, совпадений пока нет) —
        // запускаем поиск сейчас; переход выполнит завершение пересчёта.
        if (_traceSearchMatches.Count == 0 && !string.IsNullOrWhiteSpace(TraceSearchBox.Text))
        {
            _traceSearchTimer?.Stop();
            RebuildTraceSearchMatches(jumpToFirst: delta > 0);
            return;
        }
        if (_traceSearchMatches.Count == 0)
        {
            _traceSearchIndex = -1;
            UpdateTraceSearchCounter();
            return;
        }
        var count = _traceSearchMatches.Count;
        var nextIndex = _traceSearchIndex + delta;
        if (nextIndex < 0 || nextIndex >= count)
        {
            if (!_traceSearchWrap)
            {
                UpdateTraceSearchCounter();
                return;
            }
            nextIndex = ((nextIndex % count) + count) % count;
        }
        _traceSearchIndex = nextIndex;
        if (GetActiveTraceLogTree() is { } tree)
            RevealTraceLogRow(tree, _traceSearchMatches[_traceSearchIndex]);
        UpdateTraceSearchCounter();
    }

    private void UpdateTraceSearchCounter()
    {
        if (TraceSearchCountText is null)
            return;
        TraceSearchCountText.Text = _traceSearchMatches.Count == 0
            ? (string.IsNullOrWhiteSpace(TraceSearchBox.Text) ? "" : "0 / 0")
            : $"{Math.Max(_traceSearchIndex + 1, 0)} / {_traceSearchMatches.Count}";
    }

    // Смещение строки в контенте по модели: порядковый номер среди видимых
    // строк (все предки раскрыты) * высота строки. Работает и для строк
    // вне вьюпорта, контейнеры которых виртуализация ещё не создала.
    private static double? VisibleRowTop(TraceThreadLogViewModel thread, TraceLogRowViewModel target)
    {
        var index = 0;
        foreach (var candidate in thread.Rows)
        {
            if (!IsTraceRowVisible(candidate))
                continue;
            if (ReferenceEquals(candidate, target))
                return index * TraceLogRowViewModel.RowHeight;
            index++;
        }
        return null;
    }

    private static bool IsTraceRowVisible(TraceLogRowViewModel row)
    {
        for (var parent = row.NativeNode?.Parent; parent is not null; parent = parent.Parent)
            if (parent.Content is TraceLogRowViewModel parentRow && !parentRow.Node.Expanded)
                return false;
        return true;
    }

    private void RevealTraceLogRow(TreeView tree, TraceLogRowViewModel row)
    {
        var native = row.NativeNode;
        if (native is null)
            return;
        // Предков раскрываем штатным SetTraceNodeExpanded (обновляет полосы
        // и сохраняет якорь прокрутки), затем выбираем строку и после
        // раскладки раскрытых ветвей доводим её прокруткой.
        var ancestors = new List<TraceLogRowViewModel>();
        for (var parent = native.Parent; parent is not null; parent = parent.Parent)
            if (parent.Content is TraceLogRowViewModel parentRow)
                ancestors.Add(parentRow);
        foreach (var ancestor in ancestors)
            if (!ancestor.Node.Expanded)
                SetTraceNodeExpanded(tree, ancestor, true);
        // WASDK 2.1: у UIElement нет BringIntoView. Видимость строки считаем
        // до смены выделения: если строка уже во вьюпорте — только перемещаем
        // выделение, список не трогаем; если вне — после выделения доводим
        // строку к середине списка (насколько позволяет запас прокрутки).
        DispatcherQueue.TryEnqueue(() =>
        {
            tree.UpdateLayout();
            var scroll = FindDescendant<ScrollViewer>(tree);
            // Смещение строки: по реализованному контейнеру, если он есть;
            // иначе по модели видимых строк. После первой прокрутки к
            // далёким совпадениям контейнеры ещё не реализованы
            // виртуализацией — без модельного смещения прокручивать некуда
            // и дальнейшие переходы к скрытым строкам молча не срабатывали.
            double? rowTop = null;
            if (scroll is not null &&
                tree.ContainerFromNode(native) is FrameworkElement container)
                rowTop = TraceLogContentOffset(container, scroll);
            rowTop ??= row.Owner is { } owner ? VisibleRowTop(owner, row) : null;
            var wasVisible = scroll is not null && rowTop is { } top &&
                             top >= scroll.VerticalOffset &&
                             top + TraceLogRowViewModel.RowHeight <= scroll.VerticalOffset + scroll.ViewportHeight;
            tree.SelectedNode = native;
            if (!wasVisible)
            {
                // Сначала доводим список к модельному смещению (контейнер
                // строки при этом реализуется), затем проход ниже уточняет
                // центровку по фактическому контейнеру.
                if (scroll is not null && rowTop is { } estimate && scroll.ViewportHeight > 0)
                {
                    var estimateMax = Math.Max(0, scroll.ExtentHeight - scroll.ViewportHeight);
                    var estimateTarget = Math.Clamp(
                        estimate + TraceLogRowViewModel.RowHeight / 2 - scroll.ViewportHeight / 2,
                        0, estimateMax);
                    scroll.ChangeView(null, estimateTarget, null, true);
                }
                // Строка была вне экрана (или её контейнер ещё не реализован
                // виртуализацией): выделение заставит дерево её показать —
                // следующим проходом доводим строку к середине списка.
                DispatcherQueue.TryEnqueue(() =>
                {
                    tree.UpdateLayout();
                    if (tree.ContainerFromNode(native) is FrameworkElement centeredContainer &&
                        FindDescendant<ScrollViewer>(tree) is { } centeredScroll &&
                        TraceLogContentOffset(centeredContainer, centeredScroll) is { } centeredTop)
                    {
                        var centeredHeight = centeredContainer.ActualHeight > 0
                            ? centeredContainer.ActualHeight : TraceLogRowViewModel.RowHeight;
                        var viewportHeight = centeredScroll.ViewportHeight;
                        if (viewportHeight > 0)
                        {
                            var maxOffset = Math.Max(0, centeredScroll.ExtentHeight - viewportHeight);
                            var target = Math.Clamp(centeredTop + centeredHeight / 2 - viewportHeight / 2, 0, maxOffset);
                            centeredScroll.ChangeView(null, target, null, true);
                        }
                    }
                });
            }
        });
    }

    // Числовой запрос (десятичный или 0x-hex) дополнительно сверяется с
    // числовыми полями записи: HWND, HDC, возвратом вызова (HDC у
    // открывателей сессий), цветом, частью/состоянием, прямоугольником.
    private static bool TryParseTraceSearchNumber(string query, out ulong number)
    {
        var text = query.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return ulong.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out number);
        return ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
    }

    private static bool TraceRowMatchesSearch(TraceLogRowViewModel row, string query, bool hasNumber, ulong number, bool matchCase)
    {
        var entry = row.Raw;
        if (hasNumber)
        {
            bool EqI(long value) => number <= (ulong)long.MaxValue && (long)number == value;
            if ((ulong)entry.Hwnd == number || (ulong)entry.Hdc == number ||
                (ulong)entry.ReturnValue == number || (ulong)entry.Color == number ||
                EqI(entry.Part) || EqI(entry.State) ||
                EqI(entry.Left) || EqI(entry.Top) || EqI(entry.Right) || EqI(entry.Bottom))
                return true;
        }
        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return (!string.IsNullOrEmpty(entry.Api) && entry.Api.Contains(query, comparison)) ||
               (!string.IsNullOrEmpty(entry.Caller) && entry.Caller.Contains(query, comparison)) ||
               (!string.IsNullOrEmpty(entry.Text) && entry.Text.Contains(query, comparison)) ||
               (!string.IsNullOrEmpty(row.ApiText) && row.ApiText.Contains(query, comparison)) ||
               (!string.IsNullOrEmpty(row.Module) && row.Module.Contains(query, comparison)) ||
               BuildCallParamRows(entry).Any(param =>
                   param.Name.Contains(query, comparison) ||
                   param.Value.Contains(query, comparison));
    }

    // ── Копирование из списка трассы ────────────────────────────────────────
    // Меню по ячейке: колонка — по позиции курсора в строке (№/время/модуль/
    // API), строка целиком — все колонки через табуляцию.
    private void TraceList_ContextRequested(object sender, ContextRequestedEventArgs e)
    {
        if (sender is not TreeView tree ||
            e.OriginalSource is not DependencyObject source ||
            FindAncestor<TreeViewItem>(source) is not { } item ||
            FindTraceLogRow(source) is not { } row)
            return;
        if (row.NativeNode is not null)
            tree.SelectedNode = row.NativeNode;
        var cell = TraceLogCellValue(row, e.TryGetPosition(item, out var position) ? position.X : 0);
        var cellItem = new MenuFlyoutItem { Text = "Копировать ячейку" };
        cellItem.Click += (_, _) => CopyTextToClipboard(cell);
        var rowItem = new MenuFlyoutItem { Text = "Копировать строку" };
        rowItem.Click += (_, _) => CopyTextToClipboard(
            $"{row.Number.ToString(CultureInfo.InvariantCulture)}\t{row.TimeText}\t{row.Module}\t{row.ApiText}");
        var exportItem = new MenuFlyoutItem { Text = "Экспортировать в файл" };
        exportItem.Click += async (_, _) => await ExportTraceToFileAsync();
        var flyout = new MenuFlyout();
        flyout.Items.Add(cellItem);
        flyout.Items.Add(rowItem);
        flyout.Items.Add(exportItem);
        if (e.TryGetPosition(item, out var showPosition))
            flyout.ShowAt(item, showPosition);
        else
            flyout.ShowAt(item);
        e.Handled = true;
    }

    // Штатный экспорт текущей трассы в JSON через диалог сохранения:
    // формат собирает TraceJsonExporter из сохранённого raw-набора и
    // строк проекции; запись — только по команде пользователя.
    private async Task ExportTraceToFileAsync()
    {
        if (!HasTraceSnapshot() || _currentTraceRaw.Count == 0)
            return;
        var activeThread = GetActiveTraceThread();
        IReadOnlyList<TraceThreadLogViewModel> threadsForExport = activeThread is not null
            ? new[] { activeThread } : TraceThreads;
        try
        {
            // Диалог сохранения — классический Win32: WinRT FileSavePicker
            // в unpackaged-сборке падал с пустым сообщением исключения
            // до открытия диалога (LogViewer-9), GetSaveFileNameW — нет.
            IntPtr owner;
            try
            {
                owner = WinRT.Interop.WindowNative.GetWindowHandle(this);
            }
            catch
            {
                owner = IntPtr.Zero;
            }
            if (!NativeMethods.TryGetSaveFileName(owner, "Экспорт трассы",
                    $"glass-trace-{_currentTraceTargetPid}{(activeThread is null ? "" : $"-t{activeThread.ThreadId}")}-{DateTime.Now:yyyyMMdd-HHmmss}.json",
                    "JSON trace (*.json)\0*.json\0All files (*.*)\0*.*\0\0", "json",
                    out var path, out var extendedError))
            {
                if (extendedError != 0)
                    StudioLog.Warn($"trace export dialog failed: extendedError={extendedError}");
                return;
            }
            var json = TraceJsonExporter.Serialize(
                _currentTraceRaw, threadsForExport,
                _currentTraceTargetPid, _currentTraceTargetHwnd, _currentTraceTargetClass);
            await Task.Run(() => File.WriteAllText(path, json, new System.Text.UTF8Encoding(false)));
            StudioLog.Info($"trace exported path=\"{path}\" entries={_currentTraceRaw.Count} thread={(activeThread is null ? "-" : activeThread.ThreadId.ToString())}");
        }
        catch (Exception ex)
        {
            StudioLog.Warn($"trace export failed: {ex.GetType().Name} (0x{ex.HResult:X8}): {ex}");
        }
    }

    private static TraceLogRowViewModel? FindTraceLogRow(DependencyObject? node)
    {
        if (node is TreeViewItem { Content: TraceLogTreeNode { Row: { } direct } })
            return direct;
        for (var current = node; current is not null && current is not TreeViewItem;
             current = VisualTreeHelper.GetParent(current))
            if (current is FrameworkElement { DataContext: TraceLogTreeNode { Row: { } row } })
                return row;
        return null;
    }

    private static string TraceLogCellValue(TraceLogRowViewModel row, double x)
    {
        var numberWidth = TraceLogColumnPixels(row.NumberWidth);
        if (x < numberWidth)
            return row.Number.ToString(CultureInfo.InvariantCulture);
        var timeEnd = numberWidth + 6 + TraceLogColumnPixels(row.TimeWidth);
        if (x < timeEnd)
            return row.TimeText;
        var moduleEnd = timeEnd + 6 + TraceLogColumnPixels(row.ModuleWidth);
        return x < moduleEnd + 6 ? row.Module : row.ApiText;
    }

    private static void CopyTextToClipboard(string text)
    {
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
    }

    private async void TraceLogTree_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not TreeView tree || e.Key is not (VirtualKey.Left or VirtualKey.Right) ||
            tree.SelectedNode?.Content is not TraceLogRowViewModel row || !row.ShowExpander)
            return;
        var expand = e.Key == VirtualKey.Right;
        if (expand == row.Node.Expanded)
            return; // Let Left/Right navigate to a parent/child in the other state.
        e.Handled = true;
        try
        {
            await ToggleTraceLogNodeAsync(tree, row);
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.TraceLogTree_KeyDown", ex);
        }
    }

    private void TraceLogTree_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TreeView tree)
            return;
        if (ReferenceEquals(_selectedTraceLogTree, tree))
            SetSelectedTraceLogRow(null, null);
        _traceLogTreeVersions[tree] = _traceLogTreeVersions.GetValueOrDefault(tree) + 1;
        CancelTraceLogAnimation(tree);
        if (!_traceLogAnimating.Contains(tree))
            _traceLogTreeVersions.Remove(tree);
        foreach (var pair in _traceLogScrollOwners.Where(pair => ReferenceEquals(pair.Value, tree)).ToList())
        {
            pair.Key.ViewChanged -= TraceLogScroll_ViewChanged;
            _traceLogScrollOwners.Remove(pair.Key);
        }
    }

    private void EnsureTraceLogScrollSync(TreeView tree)
    {
        var scroll = FindDescendant<ScrollViewer>(tree);
        if (scroll is null)
            return;
        if (_traceLogScrollOwners.TryGetValue(scroll, out var oldTree) &&
            !ReferenceEquals(oldTree, tree))
        {
            scroll.ViewChanged -= TraceLogScroll_ViewChanged;
            _traceLogScrollOwners.Remove(scroll);
        }
        if (!_traceLogScrollOwners.ContainsKey(scroll))
        {
            _traceLogScrollOwners.Add(scroll, tree);
            scroll.ViewChanged += TraceLogScroll_ViewChanged;
        }
        SyncTraceLogHeaderScroll(tree, scroll);
    }

    private void SyncTraceLogHeaderScroll(TreeView tree, ScrollViewer? scroll = null)
    {
        scroll ??= FindDescendant<ScrollViewer>(tree);
        var header = FindTraceLogHeaderScroll(tree);
        if (scroll is null || header is null)
            return;
        header.UpdateLayout();
        var horizontalOffset = Math.Max(0, scroll.HorizontalOffset);
        if (Math.Abs(header.HorizontalOffset - horizontalOffset) > 0.5)
            header.ChangeView(horizontalOffset, null, null, disableAnimation: true);
    }

    private void TraceLogScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (sender is ScrollViewer scroll &&
            _traceLogScrollOwners.TryGetValue(scroll, out var tree))
            SyncTraceLogHeaderScroll(tree, scroll);
    }

    private void RebuildTraceTree(TreeView tree, TraceThreadLogViewModel thread)
    {
        var scroll = FindDescendant<ScrollViewer>(tree);
        var oldOffset = scroll?.VerticalOffset ?? 0;
        var oldHorizontalOffset = scroll?.HorizontalOffset ?? 0;
        _traceLogTreeVersions[tree] = _traceLogTreeVersions.GetValueOrDefault(tree) + 1;
        CancelTraceLogAnimation(tree);
        foreach (var row in thread.Rows)
        {
            row.AnimationOffsetY = 0;
            row.AnimationOpacity = 1;
        }
        _suppressTraceTreeEvents.Add(tree);
        try
        {
            tree.RootNodes.Clear();
            foreach (var row in thread.RootRows)
                tree.RootNodes.Add(BuildTraceNativeNode(row));
            // Не форсим синхронный layout на свежем дереве (старый офсет 0):
            // UpdateLayout по тысячам раскрытых узлов — главный тормоз Apply
            // на больших Scroll-трассах. Офсет восстанавливаем только там,
            // где был реальный прокрут (пересборка при смене языка и т.п.).
            if (scroll is not null &&
                (Math.Abs(oldOffset) > 0.5 || Math.Abs(oldHorizontalOffset) > 0.5))
            {
                tree.UpdateLayout();
                if (Math.Abs(scroll.VerticalOffset - oldOffset) > 0.5 ||
                    Math.Abs(scroll.HorizontalOffset - oldHorizontalOffset) > 0.5)
                    scroll.ChangeView(oldHorizontalOffset, oldOffset, null, disableAnimation: true);
            }
        }
        finally
        {
            _suppressTraceTreeEvents.Remove(tree);
            if (!_traceLogAnimating.Contains(tree))
                _traceLogTreeVersions.Remove(tree);
        }
        EnsureTraceLogScrollSync(tree);
    }

    private static TreeViewNode BuildTraceNativeNode(TraceLogRowViewModel row)
    {
        var native = new TraceLogTreeNode(row);
        row.NativeNode = native;
        foreach (var child in row.Children)
            native.Children.Add(BuildTraceNativeNode(child));
        // Leaves are not expandable even though their model defaults to
        // Expanded=true; this keeps native Left/Right navigation predictable.
        native.IsExpanded = row.Node.Expanded && row.ShowExpander;
        return native;
    }

    private void ClearTraceThreads()
    {
        SetSelectedTraceLogRow(null, null);
        // A capture can replace the models while a frame loop is awaiting
        // Task.Delay. Invalidate that loop before dropping its owner thread.
        foreach (var tree in _traceLogAnimationCancellation.Keys.ToList())
        {
            _traceLogTreeVersions[tree] = _traceLogTreeVersions.GetValueOrDefault(tree) + 1;
            CancelTraceLogAnimation(tree);
        }
        foreach (var scroll in _traceLogScrollOwners.Keys.ToList())
            scroll.ViewChanged -= TraceLogScroll_ViewChanged;
        _traceLogScrollOwners.Clear();
        TraceThreads.Clear();
        _currentTraceRaw = [];
        UpdateTraceUiState();
    }

    private void CancelTraceLogAnimation(TreeView tree)
    {
        // Rebuild/unload can interrupt the frame loop between native and
        // model updates. Commit the requested state first so the next tree
        // construction does not resurrect the old expanded/collapsed branch.
        if (_traceLogAnimationTargets.TryGetValue(tree, out var target))
        {
            target.Row.Node.Expanded = target.Expanded;
            target.Row.NotifyExpansionChanged();
            if (target.Row.Owner is not null)
                UpdateTraceRowStripes(target.Row.Owner);
        }
        if (_traceLogAnimationCancellation.TryGetValue(tree, out var cancellation))
            cancellation.Cancel();
    }

    private async void TraceLogExpander_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not TraceLogNode node ||
            node.ViewRow is not { } row || row.Owner is null)
            return;
        var tree = FindAncestor<TreeView>(button);
        if (tree is null)
            return;
        try
        {
            await ToggleTraceLogNodeAsync(tree, row);
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.TraceLogExpander_Click", ex);
        }
    }

    private async Task ToggleTraceLogNodeAsync(TreeView tree, TraceLogRowViewModel row)
    {
        if (row.Owner is null || !_traceLogAnimating.Add(tree))
            return;
        using var cancellation = new CancellationTokenSource();
        _traceLogAnimationCancellation[tree] = cancellation;
        try
        {
            await AnimateTraceLogToggleAsync(tree, row, cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            // Rebuild/unload cancels the frame loop; the animation finally
            // block still restores row properties and commits a consistent state.
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.ToggleTraceLogNodeAsync", ex);
        }
        finally
        {
            if (_traceLogAnimationCancellation.TryGetValue(tree, out var current) &&
                ReferenceEquals(current, cancellation))
                _traceLogAnimationCancellation.Remove(tree);
            _traceLogAnimationTargets.Remove(tree);
            _traceLogAnimating.Remove(tree);
            _traceLogTreeVersions.Remove(tree);
        }
    }

    private async Task AnimateTraceLogToggleAsync(
        TreeView tree, TraceLogRowViewModel row, CancellationToken cancellationToken)
    {
        var expanding = !row.Node.Expanded;
        _traceLogAnimationTargets[tree] = (row, expanding);
        var before = GetVisibleTraceRows(row.Owner!);
        var oldExpanded = row.Node.Expanded;
        row.Node.Expanded = expanding;
        var after = GetVisibleTraceRows(row.Owner!);
        row.Node.Expanded = oldExpanded;
        // Use the target projection immediately so following rows already have
        // the correct stripe while their transforms animate into place.
        UpdateTraceRowStripes(row.Owner!, after);

        var beforeSet = before.ToHashSet();
        var afterSet = after.ToHashSet();
        var added = after.Where(item => !beforeSet.Contains(item)).ToList();
        var removed = before.Where(item => !afterSet.Contains(item)).ToList();
        var addedSet = added.ToHashSet();
        var removedSet = removed.ToHashSet();
        var union = before.Concat(after).Distinct().ToList();
        var beforeIndex = before.Select((item, index) => (item, index))
            .ToDictionary(pair => pair.item, pair => pair.index);
        var afterIndex = after.Select((item, index) => (item, index))
            .ToDictionary(pair => pair.item, pair => pair.index);
        var startOffsets = new Dictionary<TraceLogRowViewModel, double>(union.Count);
        var targetOffsets = new Dictionary<TraceLogRowViewModel, double>(union.Count);

        foreach (var item in union)
        {
            var start = 0d;
            var target = 0d;
            if (expanding && beforeSet.Contains(item))
            {
                // Native expand inserts rows and moves following containers.
                // Counter-translate them so their visual position stays put.
                var shift = added.Count(addedRow => afterIndex[addedRow] < afterIndex[item])
                            * TraceLogRowViewModel.RowHeight;
                start = -shift;
            }
            else if (!expanding && afterSet.Contains(item))
            {
                // Native collapse removes rows at the end of the animation.
                // Move following rows to the same final positions meanwhile.
                var shift = removed.Count(removedRow => beforeIndex[removedRow] < beforeIndex[item])
                            * TraceLogRowViewModel.RowHeight;
                target = -shift;
            }
            startOffsets[item] = start;
            targetOffsets[item] = target;
            item.AnimationOffsetY = start;
            item.AnimationOpacity = expanding && addedSet.Contains(item) ? 0 : 1;
        }

        var nativeApplied = false;
        var version = _traceLogTreeVersions.GetValueOrDefault(tree);
        try
        {
            if (expanding)
            {
                SetTraceNodeExpanded(tree, row, expanded: true);
                nativeApplied = true;
                tree.UpdateLayout();
                await AnimateTraceLogRowsAsync(union, startOffsets, targetOffsets,
                    addedSet, removedSet, expanding, cancellationToken);
            }
            else
            {
                await AnimateTraceLogRowsAsync(union, startOffsets, targetOffsets,
                    addedSet, removedSet, expanding, cancellationToken);
                SetTraceNodeExpanded(tree, row, expanded: false);
                nativeApplied = true;
                tree.UpdateLayout();
            }
        }
        finally
        {
            var stale = _traceLogTreeVersions.GetValueOrDefault(tree) != version;
            if (!stale)
            {
                try
                {
                    if (!nativeApplied)
                        SetTraceNodeExpanded(tree, row, expanding);
                    tree.UpdateLayout();
                }
                catch (Exception ex)
                {
                    App.LogCrash("MainWindow.AnimateTraceLogToggleAsync.finalize", ex);
                }
            }
            foreach (var item in union)
            {
                item.AnimationOffsetY = 0;
                item.AnimationOpacity = 1;
            }
            row.NotifyExpansionChanged();
        }
    }

    private static async Task AnimateTraceLogRowsAsync(
        IReadOnlyList<TraceLogRowViewModel> rows,
        IReadOnlyDictionary<TraceLogRowViewModel, double> startOffsets,
        IReadOnlyDictionary<TraceLogRowViewModel, double> targetOffsets,
        HashSet<TraceLogRowViewModel> added,
        HashSet<TraceLogRowViewModel> removed,
        bool expanding,
        CancellationToken cancellationToken)
    {
        if (!TraceLogAnimationsEnabled())
            return;
        const int durationMs = 180;
        const int frameMs = 16;
        var startTicks = Environment.TickCount64;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var elapsed = Environment.TickCount64 - startTicks;
            var linear = Math.Min(1d, elapsed / (double)durationMs);
            var eased = 1 - Math.Pow(1 - linear, 3);
            foreach (var row in rows)
            {
                var start = startOffsets[row];
                var target = targetOffsets[row];
                row.AnimationOffsetY = start + (target - start) * eased;
                if (added.Contains(row))
                    row.AnimationOpacity = expanding ? eased : 1;
                else if (removed.Contains(row))
                    row.AnimationOpacity = expanding ? 1 : 1 - eased;
            }
            if (linear >= 1)
                break;
            await Task.Delay(frameMs, cancellationToken);
        }
    }

    private static bool TraceLogAnimationsEnabled()
    {
        try
        {
            return new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        }
        catch
        {
            return true;
        }
    }

    private void SetTraceNodeExpanded(TreeView tree, TraceLogRowViewModel row, bool expanded)
    {
        var native = row.NativeNode;
        var scroll = FindDescendant<ScrollViewer>(tree);
        var offsetBefore = scroll?.VerticalOffset ?? 0;
        var anchorBefore = native is null ? null : tree.ContainerFromNode(native) as FrameworkElement;
        var anchorYBefore = anchorBefore is null || scroll is null
            ? null : TraceLogContentOffset(anchorBefore, scroll);
        _suppressTraceTreeEvents.Add(tree);
        try
        {
            if (native is not null)
            {
                // Close is already a child in the native hierarchy. Expand and
                // collapse the node only; never insert/remove a second visual
                // sibling behind the native TreeView's back.
                if (expanded)
                {
                    if (!native.IsExpanded)
                        tree.Expand(native);
                }
                else
                {
                    if (native.IsExpanded)
                        tree.Collapse(native);
                }
            }
            row.Node.Expanded = expanded;
            row.NotifyExpansionChanged();
            if (row.Owner is not null)
                UpdateTraceRowStripes(row.Owner);
            tree.UpdateLayout();
            var anchorAfter = native is null ? null : tree.ContainerFromNode(native) as FrameworkElement;
            RestoreTraceLogScroll(scroll, offsetBefore, anchorAfter, anchorYBefore);
        }
        finally
        {
            _suppressTraceTreeEvents.Remove(tree);
        }
    }

    private static double? TraceLogContentOffset(FrameworkElement element, ScrollViewer scroll)
    {
        if (scroll.Content is not UIElement content)
            return null;
        try
        {
            return element.TransformToVisual(content)
                .TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void RestoreTraceLogScroll(ScrollViewer? scroll, double offsetBefore,
        FrameworkElement? anchorAfter, double? anchorYBefore)
    {
        if (scroll is null)
            return;
        var horizontalBefore = scroll.HorizontalOffset;
        scroll.UpdateLayout();
        if (anchorAfter is not null && anchorYBefore is double beforeY &&
            TraceLogContentOffset(anchorAfter, scroll) is double afterY)
        {
            var target = offsetBefore + afterY - beforeY;
            if (Math.Abs(scroll.VerticalOffset - target) > 0.5 ||
                Math.Abs(scroll.HorizontalOffset - horizontalBefore) > 0.5)
                scroll.ChangeView(horizontalBefore, target, null, disableAnimation: true);
            return;
        }
        if (Math.Abs(scroll.VerticalOffset - offsetBefore) > 0.5 ||
            Math.Abs(scroll.HorizontalOffset - horizontalBefore) > 0.5)
            scroll.ChangeView(horizontalBefore, offsetBefore, null, disableAnimation: true);
    }

    private void TraceLogTree_Expanding(TreeView sender, TreeViewExpandingEventArgs args)
    {
        if (_suppressTraceTreeEvents.Contains(sender) || _traceLogAnimating.Contains(sender) ||
            args.Node.Content is not TraceLogRowViewModel row)
            return;
        SetTraceNodeExpanded(sender, row, expanded: true);
    }

    private void TraceLogTree_Collapsed(TreeView sender, TreeViewCollapsedEventArgs args)
    {
        if (_suppressTraceTreeEvents.Contains(sender) || _traceLogAnimating.Contains(sender) ||
            args.Node.Content is not TraceLogRowViewModel row)
            return;
        SetTraceNodeExpanded(sender, row, expanded: false);
    }

    private void TraceLogTree_SelectionChanged(TreeView sender, TreeViewSelectionChangedEventArgs args)
    {
        var row = sender.SelectedNode?.Content as TraceLogRowViewModel;
        SetSelectedTraceLogRow(sender, row);
        if (row is not null)
            ShowTraceLogRow(row);
    }

    private async void TraceLogTree_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is not TreeView tree)
            return;
        var row = TraceRowFromTreeSource(tree, e.OriginalSource as DependencyObject) ??
                  tree.SelectedNode?.Content as TraceLogRowViewModel;
        if (row is not null)
        {
            SetSelectedTraceLogRow(tree, row);
            await ShowCallDetailsDialogAsync(row);
        }
    }

    private static TraceLogRowViewModel? TraceRowFromTreeSource(TreeView tree, DependencyObject? source)
    {
        var item = source as TreeViewItem ?? (source is null ? null : FindAncestor<TreeViewItem>(source));
        if (item is not null && tree.NodeFromContainer(item) is { } node)
            return node.Content as TraceLogRowViewModel;
        return null;
    }

    private void ShowTraceLogRow(TraceLogRowViewModel row)
    {
        UpdateTraceUiState(row);
    }

    // Native Tick64 is uptime. Convert it with the same wall-clock/uptime
    // anchor used for the whole projection instead of subtracting uptime from
    // an epoch timestamp.
    private static string FormatTraceLogTime(long tick64, TraceLogTimeAnchor anchor)
    {
        if (tick64 <= 0)
            return "—";
        return anchor.ToUtc(tick64)
            .ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
    }

    // Handles from a 32-bit target arrive sign-extended to 64 bits
    // (for example 0xFFFFFFFF96012F1F); show the low 32 bits instead.
    private static string FormatTraceHandle(long value)
    {
        var bits = unchecked((ulong)value);
        if (bits >> 32 == 0xFFFFFFFFUL)
            bits &= 0xFFFFFFFFUL;
        return $"0x{bits:X}";
    }

    // Имя без префикса модуля («BeginPaint», не «user32!BeginPaint») и
    // параметры позиционно, как в API Monitor: handle — hex, остальные —
    // десятичные числа (цвет — десятичный, как 16777215 для белого).
    // Первый токен — handle-аргумент, который запись действительно несёт:
    // HWND для оконных API, HDC для DC-вызовов (RecordForDc в обоих
    // продюсерах), оба — для ReleaseDC. Для DC-less API (CreateRectRgn,
    // GetSysColorBrush, ...) поля Hwnd/Hdc — назначенные продюсером
    // владелец/контекст сессии, а не аргументы вызова, и не выводятся:
    // раньше там всегда печатался HWND окна, из-за чего внутренние вызовы
    // сессии выглядели как использующие HWND вместо своего HDC.
    // Текст одной строкой для списка и карточки: управляющие символы —
    // литеральными экранами, чтобы строка не разрывалась при переносе.
    // Текст в строке дерева не должен содержать обязательных разрывов:
    // у ExtTextOutW с ETO_GLYPH_INDEX в записи лежат WORD-индексы глифов,
    // и значения VT/FF/NEL/LS/PS там встречаются как «символы» — DWrite
    // рвёт строку на них посредине текста. Такие символы заменяем пробелами
    // (\r\n\t выше экранируются литерально и разрывов не дают).
    private static string EscapeTraceText(string text) =>
        text.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t")
            .Replace('\v', ' ').Replace('\f', ' ')
            .Replace("\u0085", " ").Replace("\u2028", " ").Replace("\u2029", " ");

    // Деление строки вызова на части для подсветки текста: префикс до
    // кавычки, сам текст в кавычках (оранжевым, как в API Monitor) и хвост.
    private static (string Prefix, string Body, string Suffix) SplitTraceLogApiText(
        TraceRawEntry entry, string full)
    {
        if (string.IsNullOrEmpty(entry.Text))
            return (full, "", "");
        var quoted = $"\"{EscapeTraceText(entry.Text)}\"";
        var index = full.IndexOf(quoted, StringComparison.Ordinal);
        return index < 0
            ? (full, "", "")
            : (full[..index], quoted, full[(index + quoted.Length)..]);
    }

    private static string FormatTraceLogApi(TraceRawEntry entry)
    {
        var name = entry.Api;
        var bang = name.IndexOf('!');
        if (bang >= 0)
            name = name[(bang + 1)..];
        if (name == "SelectObject")
        {
            var objectParts = new List<string>();
            if (entry.Hdc != 0)
                objectParts.Add(FormatTraceHandle(entry.Hdc));
            objectParts.Add($"0x{unchecked((uint)entry.Part):X}");
            return $"{name} ({string.Join(", ", objectParts)})";
        }
        if (name is "DeleteObject" or "GetObjectType")
            return $"{name} (0x{unchecked((uint)entry.Part):X})";

        var parts = new List<string>();
        switch (name)
        {
            case "BeginPaint" or "EndPaint" or "GetDC" or "GetDCEx" or
                 "AnimateWindow" or "SetClassLongPtrW" or
                 "DwmSetWindowAttribute" or "SetWindowCompositionAttribute" or
                 "DwmExtendFrameIntoClientArea" or "DwmEnableBlurBehindWindow":
                if (entry.Hwnd != 0)
                    parts.Add(FormatTraceHandle(entry.Hwnd));
                break;
            case "ReleaseDC":
                if (entry.Hwnd != 0)
                    parts.Add(FormatTraceHandle(entry.Hwnd));
                if (entry.Hdc != 0)
                    parts.Add(FormatTraceHandle(entry.Hdc));
                break;
            case "CreateCompatibleDC" or "DeleteDC" or
                 "DrawThemeBackground" or "DrawThemeBackgroundEx" or
                 "DrawThemeText" or "DrawThemeTextEx" or
                 "DrawTextW" or "DrawTextA" or "DrawTextExW" or "DrawTextExA" or
                 "ExtTextOutW" or "ExtTextOutA" or "TextOutW" or "TextOutA" or
                 "TabbedTextOutW" or "TabbedTextOutA" or
                 "DrawTextWithGlow" or "PaintBackground" or
                 "BitBlt" or "PatBlt" or "FillRect" or "Rectangle" or
                 "StretchBlt" or "SetBkColor" or "SetDCBrushColor" or
                 "SetDIBits" or "AlphaBlend" or "TransparentBlt" or
                 "StretchDIBits" or "DrawFrameControl" or "DrawEdge" or
                 "DrawIconEx" or "GradientFill" or "GdiDrawStream" or
                 "CreateCompatibleBitmap" or
                 "GetClipRgn" or "SelectClipRgn" or "ExtSelectClipRgn" or
                 "IntersectClipRect" or "ExcludeClipRect" or "GetRandomRgn" or
                 "GetLayout" or "GetBoundsRect" or "SetBoundsRect" or
                 "SetBkMode" or "SetTextColor" or "GetTextMetricsW" or
                 "MoveToEx" or "SetTextAlign" or "GetDeviceCaps" or
                 "BeginBufferedPaint":
                // CreateCompatibleDC stores the returned memory DC here (the
                // source-DC argument is not recorded); the theme text/background
                // APIs store their second argument, the HDC, after the theme
                // handle, which the ring entry does not carry.
                if (entry.Hdc != 0)
                    parts.Add(FormatTraceHandle(entry.Hdc));
                break;
            case "CreateRectRgn" or "OffsetRgn" or "CreateSolidBrush" or
                 "GetSysColor" or "GetSysColorBrush" or "GetStockObject" or
                 "GetThemeColor" or "GdiFlush" or "GetObjectW" or
                 "EndBufferedPaint" or "BufferedPaintClear" or
                 "BufferedPaintSetAlpha" or "SetSystemVisualStyle":
                break;
            default:
                if (entry.Hwnd != 0)
                    parts.Add(FormatTraceHandle(entry.Hwnd));
                break;
        }
        if (!string.IsNullOrEmpty(entry.Text))
            parts.Add($"\"{EscapeTraceText(entry.Text)}\"");
        // Список показывает переменные вызова: указатель на RECT вместо
        // развёрнутых координат (значения — в развороте карточки); у FillRect
        // вместо цвета кисти — сам хэндл кисти. Координаты остаются для
        // API со скалярными координатами (BitBlt, Rectangle и т.п.).
        if (entry.RectPointer != 0)
            parts.Add(FormatTraceHandle(unchecked((long)entry.RectPointer)));
        else if (name != "SelectObject" && (entry.Left != 0 || entry.Top != 0 || entry.Right != 0 || entry.Bottom != 0))
        {
            parts.Add(entry.Left.ToString(CultureInfo.InvariantCulture));
            parts.Add(entry.Top.ToString(CultureInfo.InvariantCulture));
            parts.Add(entry.Right.ToString(CultureInfo.InvariantCulture));
            parts.Add(entry.Bottom.ToString(CultureInfo.InvariantCulture));
        }
        if (name is "BitBlt" or "PatBlt" or "StretchBlt")
        {
            // rop продюсеры пишут в Part; показываем имя, как API Monitor.
            parts.Add(RopName((uint)entry.Part) ?? entry.Part.ToString(CultureInfo.InvariantCulture));
        }
        else if (name == "FillRect" && entry.ObjectHandle != 0)
            parts.Add(FormatTraceHandle(unchecked((long)entry.ObjectHandle)));
        else if (entry.Color != 0 || name is "SetBkColor" or "SetTextColor" or "SetDCBrushColor")
            // COLORREF — в hex-представлении, как принято.
            parts.Add($"0x{entry.Color:X}");
        if ((entry.Part != 0 || entry.State != 0) && name is not ("BitBlt" or "PatBlt" or "StretchBlt" or "BeginPaint"))
        {
            // Индексы с именованными значениями показываем именем, как API Monitor.
            var partText = name switch
            {
                "GetSysColor" or "GetSysColorBrush" => ColorIndexName(entry.Part) ?? entry.Part.ToString(CultureInfo.InvariantCulture),
                "GetStockObject" => StockObjectName(entry.Part) ?? entry.Part.ToString(CultureInfo.InvariantCulture),
                "SetBkMode" => BkModeName(entry.Part) ?? entry.Part.ToString(CultureInfo.InvariantCulture),
                _ => entry.Part.ToString(CultureInfo.InvariantCulture),
            };
            parts.Add(partText);
            parts.Add(entry.State.ToString(CultureInfo.InvariantCulture));
        }
        return parts.Count == 0 ? name : $"{name} ({string.Join(", ", parts)})";
    }

    // Двойной клик по вызову — та же таблица параметров, что в карточке
    // «Параметры API», в диалоге «Выбранный вызов» (патч-конструктор
    // открывается из верхнего списка трассы, а не из снимка трассы).

    private async Task ShowCallDetailsDialogAsync(TraceLogRowViewModel logRow)
    {
        var entry = logRow.Raw;
        // Та же таблица, что в карточке «Параметры API»: строки
        // «имя — значение» строим кодом (без DataTemplate и без
        // Application.Current.Resources: стили живут в Grid.Resources
        // корня окна, lookup оттуда возвращает null и ронял студию).
        var panel = new StackPanel { Spacing = 2 };
        foreach (var param in BuildCallParamRows(entry))
        {
            var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var nameText = new TextBlock
            {
                Text = param.Name,
                FontSize = 12,
                Opacity = 0.7,
            };
            nameText.SetValue(Grid.ColumnProperty, 0);
            nameText.VerticalAlignment = VerticalAlignment.Center;
            var valueText = new TextBlock
            {
                Text = param.Value,
                FontSize = 12,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                TextWrapping = TextWrapping.Wrap,
            };
            valueText.SetValue(Grid.ColumnProperty, 1);
            valueText.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(nameText);
            row.Children.Add(valueText);
            panel.Children.Add(row);
        }
        var dialog = new ContentDialog
        {
            Title = T("Call_Title"),
            Content = panel,
            PrimaryButtonText = T("Dlg_Close"),
            XamlRoot = Content.XamlRoot,
        };
        await dialog.ShowAsync();
    }

    // Параметры записи кольца по сигнатуре API: имена и число строк — как у
    // выбранного вызова (DrawTextW — hdc/lprc/format, а не generic Part/State
    // из слотов записи). Значения берутся из тех же полей, что разбирает
    // FormatTraceLogApi; слоты Part/State/Color у разных API несут разные
    // параметры (format у DrawText*, fuOptions у ExtTextOut*, rop у BitBlt,
    // nIndex у GetSysColor*, ...), поэтому строки строятся switch'ем по API,
    // а не дампом ненулевых полей. Параметры, которых нет в записи (текст,
    // hTheme, dwTime, ...), строк не получают. Финальная строка «return» —
    // значение возврата, не параметр. Нулевые слоты пропускаются (как в
    // строке лога), кроме return.
    // Table captions are deliberately hardcoded English, independent of the
    // Studio language selected by the user.
    // Именованные значения индексов (как в API Monitor): список показывает
    // имя, карточка — имя с числовым индексом в скобках.
    private static string? ColorIndexName(int index) => index switch
    {
        0 => "COLOR_SCROLLBAR", 1 => "COLOR_BACKGROUND", 2 => "COLOR_ACTIVECAPTION",
        3 => "COLOR_INACTIVECAPTION", 4 => "COLOR_MENU", 5 => "COLOR_WINDOW",
        6 => "COLOR_WINDOWFRAME", 7 => "COLOR_MENUTEXT", 8 => "COLOR_WINDOWTEXT",
        9 => "COLOR_CAPTIONTEXT", 10 => "COLOR_ACTIVEBORDER", 11 => "COLOR_INACTIVEBORDER",
        12 => "COLOR_APPWORKSPACE", 13 => "COLOR_HIGHLIGHT", 14 => "COLOR_HIGHLIGHTTEXT",
        15 => "COLOR_BTNFACE", 16 => "COLOR_BTNSHADOW", 17 => "COLOR_GRAYTEXT",
        18 => "COLOR_BTNTEXT", 19 => "COLOR_INACTIVECAPTIONTEXT", 20 => "COLOR_BTNHIGHLIGHT",
        21 => "COLOR_3DDKSHADOW", 22 => "COLOR_3DLIGHT", 23 => "COLOR_INFOTEXT",
        24 => "COLOR_INFOBK", 26 => "COLOR_HOTLIGHT", 27 => "COLOR_GRADIENTACTIVECAPTION",
        28 => "COLOR_GRADIENTINACTIVECAPTION", 29 => "COLOR_MENUHILIGHT", 30 => "COLOR_MENUBAR",
        _ => null
    };

    private static string? StockObjectName(int index) => index switch
    {
        0 => "WHITE_BRUSH", 1 => "LTGRAY_BRUSH", 2 => "GRAY_BRUSH", 3 => "DKGRAY_BRUSH",
        4 => "BLACK_BRUSH", 5 => "NULL_BRUSH", 6 => "WHITE_PEN", 7 => "BLACK_PEN",
        8 => "NULL_PEN", 10 => "OEM_FIXED_FONT", 11 => "ANSI_FIXED_FONT", 12 => "ANSI_VAR_FONT",
        13 => "SYSTEM_FONT", 14 => "DEVICE_DEFAULT_FONT", 15 => "DEFAULT_PALETTE",
        16 => "SYSTEM_FIXED_FONT", 17 => "DEFAULT_GUI_FONT", 18 => "DC_BRUSH", 19 => "DC_PEN",
        _ => null
    };

    private static string? BkModeName(int mode) => mode switch
    {
        1 => "TRANSPARENT", 2 => "OPAQUE", _ => null
    };

    private static string? RopName(uint rop) => rop switch
    {
        0x00CC0020 => "SRCCOPY",
        0x00EE0086 => "SRCPAINT",
        0x008800C6 => "SRCAND",
        0x00660046 => "SRCINVERT",
        0x00440332 => "SRCERASE",
        0x00330008 => "NOTSRCCOPY",
        0x001100A6 => "NOTSRCERASE",
        0x00AA0029 => "DSTCOPY",
        0x00550009 => "DSTINVERT",
        0x00C000CA => "MERGECOPY",
        0x00BB0226 => "MERGEPAINT",
        0x00F00021 => "PATCOPY",
        0x00FB0DB9 => "PATPAINT",
        0x005A0049 => "PATINVERT",
        0x00000042 => "BLACKNESS",
        0x00FF0062 => "WHITENESS",
        _ => null
    };

    private static string? PenStyleName(int style) => style switch
    {
        0 => "PS_SOLID", 1 => "PS_DASH", 2 => "PS_DOT", 3 => "PS_DASHDOT",
        4 => "PS_DASHDOTDOT", 5 => "PS_NULL", 6 => "PS_INSIDEFRAME",
        _ => null
    };

    private static string? BrushStyleName(int style) => style switch
    {
        0 => "BS_SOLID", 1 => "BS_NULL", 2 => "BS_HATCHED", 3 => "BS_PATTERN",
        4 => "BS_INDEXED", 5 => "BS_DIBPATTERN", 6 => "BS_DIBPATTERNPT",
        7 => "BS_PATTERN8X8", 8 => "BS_DIBPATTERN8X8",
        _ => null
    };

    private static string? HatchStyleName(int hatch) => hatch switch
    {
        0 => "HS_HORIZONTAL", 1 => "HS_VERTICAL", 2 => "HS_FDIAGONAL",
        3 => "HS_BDIAGONAL", 4 => "HS_CROSS", 5 => "HS_DIAGCROSS",
        _ => null
    };

    private static string? CharSetName(int charSet) => charSet switch
    {
        0 => "ANSI_CHARSET", 1 => "DEFAULT_CHARSET", 2 => "SYMBOL_CHARSET",
        77 => "MAC_CHARSET", 128 => "SHIFTJIS_CHARSET", 129 => "HANGUL_CHARSET",
        130 => "JOHAB_CHARSET", 134 => "GB2312_CHARSET", 136 => "CHINESEBIG5_CHARSET",
        161 => "GREEK_CHARSET", 162 => "TURKISH_CHARSET", 163 => "VIETNAMESE_CHARSET",
        177 => "HEBREW_CHARSET", 178 => "ARABIC_CHARSET", 186 => "BALTIC_CHARSET",
        204 => "RUSSIAN_CHARSET", 222 => "THAI_CHARSET", 238 => "EASTEUROPE_CHARSET",
        255 => "OEM_CHARSET",
        _ => null
    };

    private static string? StockObjectTypeName(int index) => index switch
    {
        0 or 1 or 2 or 3 or 4 or 5 or 18 => "OBJ_BRUSH (2)",
        6 or 7 or 8 or 19 => "OBJ_PEN (1)",
        10 or 11 or 12 or 13 or 14 or 16 or 17 => "OBJ_FONT (6)",
        15 => "OBJ_PAL (5)",
        _ => null
    };

    private static string? ObjectTypeNameForCreation(string apiName, TraceRawEntry entry) => apiName switch
    {
        "CreateSolidBrush" or "GetSysColorBrush" => "OBJ_BRUSH (2)",
        "CreateCompatibleBitmap" => "OBJ_BITMAP (7)",
        "CreateRectRgn" or "CreateRectRgnIndirect" => "OBJ_REGION (8)",
        "CreateCompatibleDC" => "OBJ_MEMDC (11)",
        "CreatePen" => "OBJ_PEN (1)",
        "CreateFontW" => "OBJ_FONT (6)",
        "GetStockObject" => StockObjectTypeName(entry.Part),
        _ => null
    };

    // Карта объектов потока: младшие 32 бита хэндла -> запись создания.
    // Ключ совпадает с ObjectTag у object-API (SelectObject и др.), где в
    // Part лежит усечённый хэндл объекта; значения — полные хэндлы из
    // ReturnValue создающих вызовов до текущей строки.
    private static Dictionary<uint, TraceLogRowViewModel> BuildTraceObjectMap(
        TraceThreadLogViewModel thread, int upToIndex)
    {
        var map = new Dictionary<uint, TraceLogRowViewModel>();
        var limit = Math.Clamp(upToIndex, 0, thread.Rows.Count);
        for (var i = 0; i < limit; i++)
        {
            var row = thread.Rows[i];
            var api = row.Raw.Api;
            var bang = api.IndexOf('!');
            if (bang >= 0)
                api = api[(bang + 1)..];
            var handle = api switch
            {
                "CreateSolidBrush" or "GetSysColorBrush" or "GetStockObject" or
                "CreateCompatibleBitmap" or "CreateRectRgn" or "CreateRectRgnIndirect" or
                "CreatePen" or "CreateFontW" =>
                    row.Raw.ReturnValue,
                "CreateCompatibleDC" => row.Raw.Hdc,
                _ => 0,
            };
            if (handle != 0)
                map[unchecked((uint)handle)] = row;
        }
        return map;
    }

    private static List<CallParamRow> BuildCallParamRows(TraceRawEntry entry,
        IReadOnlyDictionary<uint, TraceLogRowViewModel>? objectMap = null)
    {
        var rows = new List<CallParamRow>();
        var name = entry.Api;
        var bang = name.IndexOf('!');
        if (bang >= 0)
            name = name[(bang + 1)..];

        void Dec(string paramName, long value)
        {
            if (value != 0)
                rows.Add(new() { Name = paramName, Value = value.ToString(CultureInfo.InvariantCulture) });
        }
        void HexColor(string paramName, long value, bool force = false)
        {
            // force — COLORREF-аргумент API всегда показывается, включая
            // чёрный 0 (без force строка цвета пропадала целиком).
            if (force || value != 0)
                rows.Add(new() { Name = paramName, Value = $"0x{unchecked((uint)value):X}", ColorRef = unchecked((uint)value) });
        }
        void BlitScalars(string xName, string yName, string wName, string hName)
        {
            // Блиты не принимают RECT: dest-координаты приходят скалярно,
            // продюсеры синтезируют прямоугольник только для записи;
            // разворот ректы тут бессмыслен — показываем скаляры.
            if (entry.Left == 0 && entry.Top == 0 && entry.Right == 0 && entry.Bottom == 0)
                return;
            rows.Add(new() { Name = xName, Value = entry.Left.ToString(CultureInfo.InvariantCulture) });
            rows.Add(new() { Name = yName, Value = entry.Top.ToString(CultureInfo.InvariantCulture) });
            rows.Add(new() { Name = wName, Value = (entry.Right - entry.Left).ToString(CultureInfo.InvariantCulture) });
            rows.Add(new() { Name = hName, Value = (entry.Bottom - entry.Top).ToString(CultureInfo.InvariantCulture) });
        }
        void RopRow(string paramName, long rop)
        {
            var ropName = RopName(unchecked((uint)rop));
            rows.Add(new()
            {
                Name = paramName,
                Value = ropName is null
                    ? rop.ToString(CultureInfo.InvariantCulture)
                    : $"{ropName} ({unchecked((uint)rop)})"
            });
        }
        uint? StockBrushColorOf(int part) => part switch
        {
            0 => 0xFFFFFFu, // WHITE_BRUSH
            1 => 0xC0C0C0u, // LTGRAY_BRUSH
            2 => 0x808080u, // GRAY_BRUSH
            3 => 0x404040u, // DKGRAY_BRUSH
            4 => 0x000000u, // BLACK_BRUSH
            6 => 0xFFFFFFu, // WHITE_PEN
            7 => 0x000000u, // BLACK_PEN
            _ => (uint?)null
        };

        void Handle(string paramName, long value)
        {
            if (value != 0)
                rows.Add(new() { Name = paramName, Value = FormatTraceHandle(value) });
        }
        void Rect(string paramName)
        {
            if (entry.RectPointer != 0 || entry.Left != 0 || entry.Top != 0 || entry.Right != 0 || entry.Bottom != 0)
            {
                // Родитель — хэндл/указатель переменной вызывающего (или
                // числовой кортеж для скалярных координат); разворот
                // показывает составляющие и производные ширину/высоту.
                rows.Add(new()
                {
                    Name = paramName,
                    Value = entry.RectPointer != 0
                        ? FormatTraceHandle(unchecked((long)entry.RectPointer))
                        : $"({entry.Left}, {entry.Top}, {entry.Right}, {entry.Bottom})",
                    Children =
                    {
                        new() { Name = "left", Value = entry.Left.ToString(CultureInfo.InvariantCulture) },
                        new() { Name = "top", Value = entry.Top.ToString(CultureInfo.InvariantCulture) },
                        new() { Name = "right", Value = entry.Right.ToString(CultureInfo.InvariantCulture) },
                        new() { Name = "bottom", Value = entry.Bottom.ToString(CultureInfo.InvariantCulture) },
                        new() { Name = "width", Value = (entry.Right - entry.Left).ToString(CultureInfo.InvariantCulture) },
                        new() { Name = "height", Value = (entry.Bottom - entry.Top).ToString(CultureInfo.InvariantCulture) },
                    }
                });
            }
        }
        void ObjectTag(string paramName, bool expand = true)
        {
            // Полный хэндл объекта-аргумента (формат v4) либо усечённый
            // тег ObjectTag в Part у записей без objectHandle.
            if (entry.ObjectHandle != 0)
                ObjectHandleRow(paramName, FormatTraceHandle(unchecked((long)entry.ObjectHandle)), unchecked((uint)entry.ObjectHandle), expand, snapshot: true);
            else if (entry.Part != 0)
                ObjectHandleRow(paramName, $"0x{unchecked((uint)entry.Part):X}", unchecked((uint)entry.Part), expand, snapshot: true);
        }

        void ObjectHandleRow(string paramName, string value, uint mapKey, bool expand = true, bool snapshot = false)
        {
            var row = new CallParamRow
            {
                Name = paramName,
                Value = value
            };
            // Разбор объекта — плоский список его свойств (тип и стиль
            // кисти/пера, цвет с образцом, размеры), а не цепочка
            // происхождения: у SelectObject для кистей/перьев/шрифтов
            // сначала снапшот пробы (снятый в момент выбора, полнее записи
            // создания и покрывает объекты вне трассы), иначе запись
            // создания по карте хэндлов потока (ключ — младшие 32 бита).
            var brokenDown = false;
            if (expand && snapshot && entry.Left is >= 1 and <= 4)
            {
                SnapshotParamRows(row);
                brokenDown = row.Children.Count > 0;
            }
            if (expand && !brokenDown && objectMap is not null &&
                objectMap.TryGetValue(mapKey, out var created))
                brokenDown = ObjectBreakdownRows(row, created);
            if (expand && snapshot && !brokenDown)
                SnapshotParamRows(row);
            if (expand && !brokenDown && row.Children.Count == 0 && paramName == "hbr" && entry.Color != 0)
            {
                // Кисть FillRect создана вне трассы: известен только цвет
                // (SolidBrushColor отдаёт его лишь для BS_SOLID).
                row.Children.Add(new() { Name = "type", Value = "OBJ_BRUSH (2)" });
                row.Children.Add(new() { Name = "style", Value = "BS_SOLID (0)" });
                row.Children.Add(new() { Name = "color", Value = $"0x{unchecked((uint)entry.Color):X}", ColorRef = unchecked((uint)entry.Color) });
            }
            rows.Add(row);
        }

        bool ObjectBreakdownRows(CallParamRow row, TraceLogRowViewModel created)
        {
            var raw = created.Raw;
            var createdApi = raw.Api;
            var bangIndex = createdApi.IndexOf('!');
            if (bangIndex >= 0)
                createdApi = createdApi[(bangIndex + 1)..];
            switch (createdApi)
            {
                case "CreateSolidBrush":
                    row.Children.Add(new() { Name = "type", Value = "OBJ_BRUSH (2)" });
                    row.Children.Add(new() { Name = "style", Value = "BS_SOLID (0)" });
                    row.Children.Add(new() { Name = "color", Value = $"0x{unchecked((uint)raw.Color):X}", ColorRef = unchecked((uint)raw.Color) });
                    return true;
                case "GetSysColorBrush":
                    row.Children.Add(new() { Name = "type", Value = "OBJ_BRUSH (2)" });
                    row.Children.Add(new() { Name = "nIndex", Value = ColorIndexName(raw.Part) is { } colorIndex ? $"{colorIndex} ({raw.Part})" : raw.Part.ToString(CultureInfo.InvariantCulture) });
                    return true;
                case "GetStockObject":
                {
                    var any = false;
                    if (StockObjectTypeName(raw.Part) is { } stockTypeName)
                    {
                        row.Children.Add(new() { Name = "type", Value = stockTypeName });
                        any = true;
                    }
                    if (raw.Part is 6 or 7 or 8)
                    {
                        row.Children.Add(new() { Name = "style", Value = raw.Part == 8 ? "PS_NULL (5)" : "PS_SOLID (0)" });
                        any = true;
                    }
                    if (raw.Part == 5)
                    {
                        // NULL_BRUSH: кисть без заливки, цвета нет.
                        row.Children.Add(new() { Name = "style", Value = "BS_NULL (1)" });
                        any = true;
                    }
                    if (StockBrushColorOf(raw.Part) is { } stockBrushColor)
                    {
                        row.Children.Add(new() { Name = "color", Value = $"0x{stockBrushColor:X}", ColorRef = stockBrushColor });
                        any = true;
                    }
                    return any;
                }
                case "CreatePen":
                    row.Children.Add(new() { Name = "type", Value = "OBJ_PEN (1)" });
                    row.Children.Add(new() { Name = "style", Value = PenStyleName(raw.Part) is { } penStyle ? $"{penStyle} ({raw.Part})" : raw.Part.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "width", Value = raw.State.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "color", Value = $"0x{unchecked((uint)raw.Color):X}", ColorRef = unchecked((uint)raw.Color) });
                    return true;
                case "CreateFontW":
                    row.Children.Add(new() { Name = "type", Value = "OBJ_FONT (6)" });
                    row.Children.Add(new() { Name = "height", Value = raw.Part.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "weight", Value = raw.State.ToString(CultureInfo.InvariantCulture) });
                    if (!string.IsNullOrEmpty(raw.Text))
                        row.Children.Add(new() { Name = "faceName", Value = EscapeTraceText(raw.Text) });
                    return true;
                case "CreateCompatibleBitmap":
                    row.Children.Add(new() { Name = "type", Value = "OBJ_BITMAP (7)" });
                    row.Children.Add(new() { Name = "width", Value = (raw.Right - raw.Left).ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "height", Value = (raw.Bottom - raw.Top).ToString(CultureInfo.InvariantCulture) });
                    return true;
                case "CreateRectRgn":
                    row.Children.Add(new() { Name = "type", Value = "OBJ_REGION (8)" });
                    row.Children.Add(new() { Name = "left", Value = raw.Left.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "top", Value = raw.Top.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "right", Value = raw.Right.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "bottom", Value = raw.Bottom.ToString(CultureInfo.InvariantCulture) });
                    return true;
                case "CreateCompatibleDC":
                    row.Children.Add(new() { Name = "type", Value = "OBJ_MEMDC (11)" });
                    return true;
                default:
                    return false;
            }
        }
        void SnapshotParamRows(CallParamRow row)
        {
            // Снапшот пробы SelectObject: Left — вид объекта (1 brush,
            // 2 pen, 3 extpen, 4 font, 5 bitmap, 6 region, 7 memdc,
            // 8 dc, 9 pal, 10 — прочий с сырым типом в Bottom),
            // Top/Right/Bottom — вторичные поля, State — стиль или
            // бит/пиксель, Color — цвет, Text — гарнитура шрифта.
            if (entry.Left == 0)
                return;
            var typeName = entry.Left switch
            {
                1 => "OBJ_BRUSH (2)",
                2 => "OBJ_PEN (1)",
                3 => "OBJ_EXTPEN",
                4 => "OBJ_FONT (6)",
                5 => "OBJ_BITMAP (7)",
                6 => "OBJ_REGION (8)",
                7 => "OBJ_MEMDC (11)",
                8 => "OBJ_DC",
                9 => "OBJ_PAL (5)",
                10 => entry.Bottom != 0 ? $"OBJ ({entry.Bottom})" : "OBJ_UNKNOWN",
                _ => $"OBJ_KIND {entry.Left}"
            };
            row.Children.Add(new() { Name = "type", Value = typeName });
            switch (entry.Left)
            {
                case 1:
                {
                    // Тип кисти (стиль) задаёт смысл поля цвета: у узорных
                    // кистей там хэндл растрового образа — образца цвета нет,
                    // показываем тип узора (строка style) и хэндл образа;
                    // у BS_INDEXED — индекс палитры; у BS_NULL цвета нет.
                    row.Children.Add(new() { Name = "style", Value = BrushStyleName(entry.State) is { } brushStyle ? $"{brushStyle} ({entry.State})" : entry.State.ToString(CultureInfo.InvariantCulture) });
                    if (entry.State == 2)
                    {
                        row.Children.Add(new() { Name = "hatch", Value = HatchStyleName(entry.Top) is { } hatchName ? $"{hatchName} ({entry.Top})" : entry.Top.ToString(CultureInfo.InvariantCulture) });
                        row.Children.Add(new() { Name = "color", Value = $"0x{unchecked((uint)entry.Color):X}", ColorRef = unchecked((uint)entry.Color) });
                    }
                    else if (entry.State is 3 or 5 or 6 or 7 or 8)
                    {
                        row.Children.Add(new() { Name = "bitmap", Value = $"0x{unchecked((uint)entry.Color):X}" });
                    }
                    else if (entry.State == 4)
                    {
                        row.Children.Add(new() { Name = "paletteIndex", Value = (entry.Color & 0xFFFF).ToString(CultureInfo.InvariantCulture) });
                    }
                    else if (entry.State != 1)
                    {
                        row.Children.Add(new() { Name = "color", Value = $"0x{unchecked((uint)entry.Color):X}", ColorRef = unchecked((uint)entry.Color) });
                    }
                    break;
                }
                case 2:
                case 3:
                    row.Children.Add(new() { Name = "style", Value = PenStyleName(entry.State) is { } penStyle ? $"{penStyle} ({entry.State})" : entry.State.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "width", Value = entry.Top.ToString(CultureInfo.InvariantCulture) });
                    if (entry.Left == 3 && entry.Bottom != 0)
                        row.Children.Add(new() { Name = "hatch", Value = HatchStyleName(entry.Bottom) is { } penHatch ? $"{penHatch} ({entry.Bottom})" : entry.Bottom.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "color", Value = $"0x{unchecked((uint)entry.Color):X}", ColorRef = unchecked((uint)entry.Color) });
                    break;
                case 4:
                    row.Children.Add(new() { Name = "height", Value = entry.Top.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "weight", Value = entry.Right.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "charSet", Value = CharSetName(entry.Bottom) is { } charSetName ? $"{charSetName} ({entry.Bottom})" : entry.Bottom.ToString(CultureInfo.InvariantCulture) });
                    if (!string.IsNullOrEmpty(entry.Text))
                        row.Children.Add(new() { Name = "faceName", Value = EscapeTraceText(entry.Text) });
                    break;
                case 5:
                    row.Children.Add(new() { Name = "width", Value = entry.Top.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "height", Value = entry.Right.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "bitsPerPixel", Value = entry.State.ToString(CultureInfo.InvariantCulture) });
                    break;
            }
        }

        // Текст текстового API — полностью (в карточке), обрезанный суффиксом «…».
        void Text()
        {
            if (!string.IsNullOrEmpty(entry.Text))
                rows.Add(new() { Name = "text",
                                 Value = EscapeTraceText(entry.Text) + (entry.TextLength > entry.Text.Length ? "…" : "") });
        }

        switch (name)
        {
            case "BeginPaint":
                Handle("hWnd", entry.Hwnd);
                // Поля PAINTSTRUCT: hdc, fErase, rcPaint, fIncUpdate;
                // fErase/fIncUpdate проба пакует битами в state.
                Handle("hdc", entry.Hdc);
                rows.Add(new() { Name = "fErase", Value = (entry.State & 1) != 0 ? "TRUE (1)" : "FALSE (0)" });
                Rect("rcPaint");
                rows.Add(new() { Name = "fIncUpdate", Value = (entry.State & 2) != 0 ? "TRUE (1)" : "FALSE (0)" });
                break;
            case "EndPaint":
            case "GetDC":
            case "GetDCEx":
            case "DwmExtendFrameIntoClientArea":
            case "DwmEnableBlurBehindWindow":
                Handle("hWnd", entry.Hwnd);
                break;
            case "ReleaseDC":
                Handle("hWnd", entry.Hwnd);
                Handle("hDC", entry.Hdc);
                break;
            case "AnimateWindow":
                Handle("hWnd", entry.Hwnd);
                Dec("dwFlags", entry.Part);
                break;
            case "SetClassLongPtrW":
                Handle("hWnd", entry.Hwnd);
                Dec("nIndex", entry.Part);
                break;
            case "DwmSetWindowAttribute":
                Handle("hWnd", entry.Hwnd);
                Dec("dwAttribute", entry.Part);
                break;
            case "SetWindowCompositionAttribute":
                Handle("hWnd", entry.Hwnd);
                Dec("dwAttribute", entry.Part);
                break;
            case "SelectObject":
                Handle("hdc", entry.Hdc);
                ObjectTag("hObject");
                break;
            case "DeleteObject":
                // Разворот не нужен: объект уже удалён, достаточно хэндла.
                ObjectTag("hObject", expand: false);
                break;
            case "GetObjectType":
                ObjectTag("hObject");
                break;
            case "GetObjectW":
                ObjectTag("hObject");
                Dec("bufferSize", entry.State);
                break;
            case "CreateCompatibleDC":
                // В поле Hdc записан созданный DC; исходный аргумент не записан.
                if (entry.Hdc != 0)
                {
                    rows.Add(new()
                    {
                        Name = "hdc (created)",
                        Value = FormatTraceHandle(entry.Hdc),
                        Children = { new() { Name = "type", Value = "OBJ_MEMDC (11)" } }
                    });
                }
                break;
            case "DeleteDC":
                Handle("hDC", entry.Hdc);
                break;
            case "DrawThemeBackground":
            case "DrawThemeBackgroundEx":
                Handle("hdc", entry.Hdc);
                Dec("iPartId", entry.Part);
                Dec("iStateId", entry.State);
                Rect("prc");
                break;
            case "DrawThemeText":
            case "DrawThemeTextEx":
                Handle("hdc", entry.Hdc);
                Text();
                Dec("iPartId", entry.Part);
                Dec("iStateId", entry.State);
                Rect("prcText");
                break;
            case "DrawTextW":
            case "DrawTextA":
            case "DrawTextExW":
            case "DrawTextExA":
                Handle("hdc", entry.Hdc);
                Text();
                Rect("lprc");
                Dec("format", entry.Part);
                break;
            case "ExtTextOutW":
            case "ExtTextOutA":
                Handle("hdc", entry.Hdc);
                Text();
                Dec("fuOptions", entry.Part);
                Rect("lprc");
                break;
            case "TextOutW":
            case "TextOutA":
                Handle("hdc", entry.Hdc);
                Text();
                Dec("x", entry.Left);
                Dec("y", entry.Top);
                break;
            case "TabbedTextOutW":
            case "TabbedTextOutA":
            case "SetDIBits":
            case "GetTextMetricsW":
                Handle("hdc", entry.Hdc);
                Text();
                break;
            case "DrawTextWithGlow":
                Handle("hdc", entry.Hdc);
                Text();
                Rect("prc");
                Dec("format", entry.Part);
                HexColor("color", entry.Color);
                break;
            case "PaintBackground":
                Handle("hdc", entry.Hdc);
                Rect("r1");
                break;
            case "BitBlt":
                Handle("hdc", entry.Hdc);
                BlitScalars("nXDest", "nYDest", "nWidth", "nHeight");
                RopRow("rop", entry.Part);
                break;
            case "StretchBlt":
                Handle("hdc", entry.Hdc);
                BlitScalars("nXOriginDest", "nYOriginDest", "nWidthDest", "nHeightDest");
                RopRow("rop", entry.Part);
                break;
            case "PatBlt":
                Handle("hdc", entry.Hdc);
                BlitScalars("x", "y", "nWidth", "nHeight");
                RopRow("rop", entry.Part);
                break;
            case "FillRect":
                Handle("hdc", entry.Hdc);
                Rect("lprc");
                if (entry.ObjectHandle != 0)
                    ObjectHandleRow("hbr", FormatTraceHandle(unchecked((long)entry.ObjectHandle)), unchecked((uint)entry.ObjectHandle));
                else
                    HexColor("hbr (color)", entry.Color);
                break;
            case "Rectangle":
                Handle("hdc", entry.Hdc);
                Dec("left", entry.Left);
                Dec("top", entry.Top);
                Dec("right", entry.Right);
                Dec("bottom", entry.Bottom);
                break;
            case "AlphaBlend":
            case "TransparentBlt":
                Handle("hdc", entry.Hdc);
                BlitScalars("xDest", "yDest", "wDest", "hDest");
                break;
            case "StretchDIBits":
                Handle("hdc", entry.Hdc);
                BlitScalars("XDest", "YDest", "nDestWidth", "nDestHeight");
                break;
            case "DrawIconEx":
                Handle("hdc", entry.Hdc);
                Rect("rect");
                break;
            case "DrawFrameControl":
                Handle("hdc", entry.Hdc);
                Rect("lpRect");
                Dec("state", entry.State);
                break;
            case "DrawEdge":
                Handle("hdc", entry.Hdc);
                Rect("lprc");
                break;
            case "GradientFill":
                Handle("hdc", entry.Hdc);
                Rect("bounds");
                break;
            case "GdiDrawStream":
                Handle("hdc", entry.Hdc);
                Dec("bytes", entry.Part);
                break;
            case "CreateCompatibleBitmap":
                Handle("hdc", entry.Hdc);
                Dec("width", entry.Right);
                Dec("height", entry.Bottom);
                break;
            case "GetClipRgn":
            case "SelectClipRgn":
                Handle("hdc", entry.Hdc);
                ObjectTag("hrgn");
                break;
            case "ExtSelectClipRgn":
                Handle("hdc", entry.Hdc);
                ObjectTag("hrgn");
                Dec("mode", entry.State);
                break;
            case "GetRandomRgn":
                Handle("hdc", entry.Hdc);
                ObjectTag("hrgn");
                Dec("count", entry.State);
                break;
            case "IntersectClipRect":
            case "ExcludeClipRect":
                Handle("hdc", entry.Hdc);
                Dec("left", entry.Left);
                Dec("top", entry.Top);
                Dec("right", entry.Right);
                Dec("bottom", entry.Bottom);
                break;
            case "GetLayout":
                Handle("hdc", entry.Hdc);
                Dec("layout", entry.Part);
                break;
            case "GetBoundsRect":
            case "SetBoundsRect":
                Handle("hdc", entry.Hdc);
                Rect("lpRect");
                Dec("flags", entry.Part);
                break;
            case "SetBkMode":
                Handle("hdc", entry.Hdc);
                rows.Add(new()
                {
                    Name = "mode",
                    Value = BkModeName(entry.Part) is { } modeName
                        ? $"{modeName} ({entry.Part})"
                        : entry.Part.ToString(CultureInfo.InvariantCulture)
                });
                break;
            case "SetTextColor":
                Handle("hdc", entry.Hdc);
                HexColor("color", entry.Color, force: true);
                break;
            case "SetBkColor":
                Handle("hdc", entry.Hdc);
                HexColor("crColor", entry.Color, force: true);
                break;
            case "SetDCBrushColor":
                Handle("hdc", entry.Hdc);
                HexColor("color", entry.Color, force: true);
                break;
            case "MoveToEx":
                Handle("hdc", entry.Hdc);
                Dec("x", entry.Left);
                Dec("y", entry.Top);
                break;
            case "SetTextAlign":
                Handle("hdc", entry.Hdc);
                Dec("mode", entry.Part);
                break;
            case "GetDeviceCaps":
                Handle("hdc", entry.Hdc);
                Dec("index", entry.Part);
                break;
            case "BeginBufferedPaint":
                Handle("hdcFrom", entry.Hdc);
                Rect("prc");
                break;
            case "EndBufferedPaint":
                Dec("fUpdateTarget", entry.Part);
                break;
            case "BufferedPaintClear":
                Rect("prc");
                break;
            case "BufferedPaintSetAlpha":
                Rect("prc");
                Dec("dwAlpha", entry.Color);
                break;
            case "CreateSolidBrush":
                // crColor — всегда (включая чёрный 0), листом без разворота:
                // разбор объекта-кисти — у потребляющих API (FillRect,
                // SelectObject), там свои свойства объекта.
                {
                    rows.Add(new()
                    {
                        Name = "crColor",
                        Value = $"0x{unchecked((uint)entry.Color):X}",
                        ColorRef = unchecked((uint)entry.Color)
                    });
                }
                break;
            case "CreatePen":
            {
                var styleName = PenStyleName(entry.Part);
                rows.Add(new()
                {
                    Name = "iStyle",
                    Value = styleName is null
                        ? entry.Part.ToString(CultureInfo.InvariantCulture)
                        : $"{styleName} ({entry.Part})"
                });
                rows.Add(new() { Name = "cWidth", Value = entry.State.ToString(CultureInfo.InvariantCulture) });
                HexColor("color", entry.Color, force: true);
                break;
            }
            case "CreateFontW":
                rows.Add(new() { Name = "cHeight", Value = entry.Part.ToString(CultureInfo.InvariantCulture) });
                rows.Add(new() { Name = "cWeight", Value = entry.State.ToString(CultureInfo.InvariantCulture) });
                if (!string.IsNullOrEmpty(entry.Text))
                    rows.Add(new() { Name = "faceName", Value = EscapeTraceText(entry.Text) });
                break;
            case "GetSysColor":
            {
                var colorName = ColorIndexName(entry.Part);
                var row = new CallParamRow
                {
                    Name = "nIndex",
                    Value = colorName is null
                        ? entry.Part.ToString(CultureInfo.InvariantCulture)
                        : $"{colorName} ({entry.Part})"
                };
                row.Children.Add(new() { Name = "index", Value = entry.Part.ToString(CultureInfo.InvariantCulture) });
                if (entry.ReturnValue != 0)
                    row.Children.Add(new()
                    {
                        Name = "color",
                        Value = $"0x{unchecked((uint)entry.ReturnValue):X}",
                        ColorRef = unchecked((uint)entry.ReturnValue)
                    });
                rows.Add(row);
                break;
            }
            case "GetSysColorBrush":
            {
                var colorName = ColorIndexName(entry.Part);
                rows.Add(new()
                {
                    Name = "nIndex",
                    Value = colorName is null
                        ? entry.Part.ToString(CultureInfo.InvariantCulture)
                        : $"{colorName} ({entry.Part})",
                    Children =
                    {
                        new() { Name = "index", Value = entry.Part.ToString(CultureInfo.InvariantCulture) },
                        new() { Name = "type", Value = "OBJ_BRUSH (2)" },
                    }
                });
                break;
            }
            case "GetStockObject":
            {
                var stockName = StockObjectName(entry.Part);
                var row = new CallParamRow
                {
                    Name = "fnObject",
                    Value = stockName is null
                        ? entry.Part.ToString(CultureInfo.InvariantCulture)
                        : $"{stockName} ({entry.Part})"
                };
                row.Children.Add(new() { Name = "index", Value = entry.Part.ToString(CultureInfo.InvariantCulture) });
                if (StockObjectTypeName(entry.Part) is { } stockType)
                    row.Children.Add(new() { Name = "type", Value = stockType });
                // Стоковые солидные кисти/перья имеют фиксированный цвет:
                // показываем его параметром color с образцом.
                if (StockBrushColorOf(entry.Part) is { } brushColor)
                    row.Children.Add(new()
                    {
                        Name = "color",
                        Value = $"0x{brushColor:X}",
                        ColorRef = brushColor
                    });
                rows.Add(row);
                break;
            }
            case "GetThemeColor":
                Dec("iPartId", entry.Part);
                Dec("iStateId", entry.State);
                HexColor("color", entry.Color);
                break;
            case "CreateRectRgn":
                Dec("left", entry.Left);
                Dec("top", entry.Top);
                Dec("right", entry.Right);
                Dec("bottom", entry.Bottom);
                break;
            case "OffsetRgn":
                Dec("x", entry.Left);
                Dec("y", entry.Top);
                break;
            case "SetSystemVisualStyle":
                Dec("i", entry.Part);
                break;
            case "GdiFlush":
                break;
            default:
                Handle("hWnd", entry.Hwnd);
                Handle("hdc", entry.Hdc);
                Rect("rect");
                HexColor("color", entry.Color);
                Dec("part", entry.Part);
                Dec("state", entry.State);
                break;
        }
        var returnRow = new CallParamRow { Name = "return", Value = FormatTraceHandle(entry.ReturnValue) };
        // У создающих вызовов без отдельной строки объекта разворот строки
        // return показывает тип созданного объекта; поля создания уже
        // показаны своими строками выше.
        if (objectMap is not null && entry.ReturnValue != 0 &&
            ObjectTypeNameForCreation(name, entry) is { } returnType &&
            name is not ("GetSysColor" or "GetSysColorBrush" or "GetStockObject" or "CreateSolidBrush" or "CreateCompatibleDC"))
            returnRow.Children.Add(new() { Name = "type", Value = returnType });
        rows.Add(returnRow);
        for (var i = 0; i < rows.Count; i++)
            rows[i].IsAltRow = i % 2 == 1;
        return rows;
    }

    private async Task ShowHookEditDialogAsync(TraceEventViewModel vm)
    {
        var spec = GlassPatchCatalog.FindHook(vm.Api);
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = vm.Api, FontFamily = new FontFamily("Cascadia Mono, Consolas") });
        panel.Children.Add(new TextBlock { Text = vm.Caller, Opacity = 0.8 });
        ComboBox? modeBox = null;
        if (spec?.Kind == "fill")
        {
            modeBox = new ComboBox
            {
                ItemsSource = vm.BackgroundModes,
                SelectedItem = vm.Mode ?? SelectedText(TraceModeCombo) ?? "black",
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            panel.Children.Add(modeBox);
        }
        CheckBox? alphaBox = null;
        if (vm.ShowAlphaToggle)
        {
            alphaBox = new CheckBox { Content = "alphaText", IsChecked = vm.AlphaText };
            panel.Children.Add(alphaBox);
        }
        var dialog = new ContentDialog
        {
            Title = T("Trace_HookEditTitle"),
            Content = panel,
            PrimaryButtonText = T("Dlg_Save"),
            CloseButtonText = T("Dlg_Cancel"),
            XamlRoot = Content.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;
        if (modeBox?.SelectedItem is string mode)
            vm.Mode = mode;
        if (alphaBox is not null)
            vm.AlphaText = alphaBox.IsChecked == true;
    }

    private void ApplyLanguage(bool resetStatus)
    {
        _loadingInspector = true;
        _loadingLanguage = true;
        try
        {
            AppTitleText.Text = T("App_Title");
            ShortcutHintText.Text = T("Top_ShortcutHint");
            SaveTopButton.Content = T("Btn_SaveEnable");
            LibraryTitleText.Text = T("Library_Title");
            LocalPivotItem.Header = T("Library_Local");
            CatalogPivotItem.Header = T("Library_Catalog");
            RefreshLocalButton.Content = T("Btn_Refresh");
            RefreshCatalogButton.Content = T("Btn_RefreshCatalog");
            CatalogEnableButton.Content = T("Btn_DownloadEnable");
            CatalogDisableButton.Content = T("Btn_Disable");
            CatalogHintText.Text = T("Library_CatalogHint");
            LocalCountText.Text = F("Library_LocalCountFormat", LocalPatches.Count);

            TreeTitleText.Text = T("Tree_Title");
            TreeEmptyHintText.Text = T("Tree_EmptyHint");
            ApiTreeEmptyText.Text = T(_apiTreeFilter.Length == 0 ? "ApiTree_EmptyHint" : "ApiTree_FilterEmptyHint");
            TraceEmptyText.Text = T("Trace_EmptyInstruction");
            // Смена языка не сбрасывает текущий путь: классы не локализуются,
            // а плейсхолдер применится, только если путь ещё не задан.
            RefreshPathTextTrim();
            HoverText.Text = T("Hover_None");

            ApiTreeTitleText.Text = T("ApiTree_Title");
            ApiTreeFilterBox.PlaceholderText = T("ApiTree_FilterHint");
            LogTitleText.Text = T("Log_Title");
            TraceAnalysisProgressText.Text = T("Trace_AnalysisRunning");
            RefreshTraceLogHeaders();
            RefreshTraceLogLanguage();
            CallTitleText.Text = T("Call_Card_Title");
            // Table headers and row captions are hardcoded English in XAML and
            // BuildCallParamRows/BuildElementParamRows; switching Studio language
            // must not translate only one side of a table.
            ElementTitleText.Text = T("Element_Title");
            ManageTitleText.Text = T("Manage_Title");
            PatchTitleText.Text = T("Patch_Title");
            RoleCombo.Header = T("Inspector_WindowRole");
            KindCombo.Header = T("Inspector_ControlKind");
            ParentClassBox.Header = T("Inspector_ParentClassHeader");
            ParentClassBox.PlaceholderText = T("Inspector_ParentClassPlaceholder");
            StyleMaskBox.Header = T("Inspector_StyleMaskHeader");
            StyleMaskBox.PlaceholderText = T("Inspector_StyleMaskPlaceholder");
            AllProcessesToggle.Header = T("Inspector_ScopeHeader");
            AllProcessesToggle.OnContent = T("Inspector_ScopeAll");
            AllProcessesToggle.OffContent = T("Inspector_ScopeProcess");
            AutoProbeToggle.Header = T("AutoProbe_Header");
            AutoProbeToggle.OnContent = T("AutoProbe_On");
            AutoProbeToggle.OffContent = T("AutoProbe_Off");
            ProbeManageTitleText.Text = T("Probe_ManageTitle");
            TraceStimulusLabelText.Text = T("Trace_StimulusPath");
            HookBlockedText.Text = T("HookBlocked_Text");
            AllowHooksButton.Content = T("HookBlocked_Allow");
            UnloadProbeToggle.Header = T("UnloadProbe_Header");
            UnloadProbeToggle.OnContent = T("UnloadProbe_On");
            UnloadProbeToggle.OffContent = T("UnloadProbe_Off");
            ActivateWindowToggle.Header = T("ActivateWindow_Header");
            ActivateWindowToggle.OnContent = T("ActivateWindow_On");
            ActivateWindowToggle.OffContent = T("ActivateWindow_Off");
            ActivateWindowDwellLabel.Text = T("ActivateWindow_Dwell");
            PatchMenuButton.Content = T("Btn_PatchMenu");
            TreeFilterBox.PlaceholderText = T("Tree_FilterHint");
            InspectorToggleButton.Content = T("Btn_InspectorToggle");
            UpdateScopeWords();
            DrawingHooksTitleText.Text = T("Trace_Title");
            TraceSearchHintText.Text = T("Trace_SearchHotHint");
            TraceButton.Content = T("Btn_Trace");
            TraceFilterLabel.Text = T("Trace_FilterByApi");
            if (TraceSearchBox is not null)
            {
                TraceSearchBox.PlaceholderText = T("Trace_SearchHint");
                ToolTipService.SetToolTip(TraceSearchPrevButton, T("Trace_SearchPrev"));
                ToolTipService.SetToolTip(TraceSearchNextButton, T("Trace_SearchNext"));
                ToolTipService.SetToolTip(TraceSearchCloseButton, T("Trace_SearchClose"));
                ToolTipService.SetToolTip(TraceSearchOptionsButton, T("Trace_SearchOptions"));
                TraceSearchMatchCaseItem.Text = T("Trace_SearchMatchCase");
                TraceSearchWrapItem.Text = T("Trace_SearchWrapAround");
            }
            TraceRoleAllRadio.Content = T("Trace_RoleAll");
            TraceRoleTextRadio.Content = T("Trace_RoleText");
            TraceRoleBackgroundRadio.Content = T("Trace_RoleBackground");
            TraceModeCombo.Header = T("Trace_Mode");
            TraceStatusText.Text = T("Trace_StatusInitial");
            ApplyRuleButton.Content = T("Btn_ApplyRule");
            AutoPreviewButton.Content = T("Btn_AutoPreview");
            SaveEnableButton.Content = T("Btn_SaveEnable");
            TestTempButton.Content = T("Btn_TestTemp");
            AcceptTempButton.Content = T("Btn_AcceptTemp");
            DiscardTempButton.Content = T("Btn_DiscardTemp");

            var previousRole = SelectedRole();
            var previousKind = SelectedKind();
            _roleOptions = BuildRoleOptions();
            _kindOptions = BuildKindOptions();
            RoleCombo.ItemsSource = _roleOptions;
            KindCombo.ItemsSource = _kindOptions;
            SelectRole(string.IsNullOrEmpty(previousRole) ? "Control" : previousRole);
            SelectKind(string.IsNullOrEmpty(previousKind) ? "Unknown" : previousKind);
            PopulateKindTiles();

            TargetPillText.Text = T("Top_NoTarget");
            UpdateProbeStateUi();
            RefreshPlatformToggle();
        }
        finally
        {
            _loadingInspector = false;
            _loadingLanguage = false;
        }

        if (_selected is null)
        {
            ResetInspector();
        }
        else
        {
            UpdateElementCard(_selected);
            if (DocMatchesInfo(_doc, _selected))
                LoadInspector(_selected);
            else
            {
                ApplyRuleButton.IsEnabled = false;
            }
        }
        RefreshLocalLibrary();
        RefreshCatalogStates();
        UpdatePatchSummaryText();
        UpdateTempButtons();
        UpdateArchWarning();
        UpdateApiTreeEmptyState();
        UpdateWindowTreeEmptyState();
        UpdateTraceUiState();
        if (resetStatus)
            StatusText.Text = T("Status_Ready");
    }

    // ── Probe events ─────────────────────────────────────────────────────────
    private void UpdateProbeStateUi()
    {
        switch (_probeState)
        {
            case ProbeService.ProbeState.Idle:
                ProbeStateText.Text = T(_probe.HotkeyRegistered ? "Probe_ReadyHotkey" : "Probe_ReadyHudOnly");
                break;
            case ProbeService.ProbeState.Aim:
                ProbeStateText.Text = T("Probe_StateAim");
                break;
            case ProbeService.ProbeState.Interact:
                ProbeStateText.Text = T("Probe_StateInteract");
                break;
            case ProbeService.ProbeState.Locked:
                ProbeStateText.Text = T("Probe_StateLocked");
                break;
        }
    }

    private void OnProbeStateChanged(ProbeService.ProbeState state)
    {
        // Hovering a new target replaces the captured snapshot with a live
        // ancestor chain, so the old process must no longer drive this tree.
        if (state == ProbeService.ProbeState.Aim || state == ProbeService.ProbeState.Interact)
            StopCaptureAvailabilityMonitoring();
        _probeState = state;
        StudioLog.Info("probe state -> " + state);
        UpdateProbeStateUi();
        switch (state)
        {
            case ProbeService.ProbeState.Aim:
                StatusText.Text = T("Status_Aim");
                break;
            case ProbeService.ProbeState.Interact:
                StatusText.Text = T("Status_Interact");
                break;
        }
    }

    private void OnProbeHoverChanged(WindowElement? info)
    {
        if (_probeState != ProbeService.ProbeState.Aim)
            return;
        if (info is null)
        {
            HoverText.Text = T("Hover_None");
            return;
        }
        HoverText.Text = F("Hover_Format", info.DisplayName, info.ExeName, info.ProcessArch);
        TargetPillText.Text = info.ExeName + " · " + info.ProcessArch;
        // Этап 4: при ведении — только цепочка предков (подъём по GetParent);
        // полное дерево строится один раз после захвата и в фоне.
        ShowAncestorChain(info);
        UpdateElementCard(info);
        SetPathText(BuildPathText(_treeNodes.TryGetValue(info.Hwnd, out var node) && node.Content is WindowNode wn
            ? wn : null));
    }

    private async void OnProbeLocked(WindowElement info)
    {
        // async void: исключение после первого await не возвращается в
        // guard PostToUi, а улетает в UnhandledException студии. Поэтому
        // тело — в Core, а здесь ловим и пишем в crash log.
        try
        {
            await OnProbeLockedCore(info);
        }
        catch (Exception ex)
        {
            StopCaptureAvailabilityMonitoring();
            App.LogCrash("MainWindow.OnProbeLocked", ex);
            StudioLog.Error("probe lock handling failed: " + ex);
        }
    }

    private async Task OnProbeLockedCore(WindowElement info)
    {
        StartCaptureAvailabilityMonitoring(info);
        var captureRequest = _captureRequestSerial;
        HoverText.Text = F("Locked_Format", info.DisplayName, info.ExeName, info.ProcessArch);
        TargetPillText.Text = info.ExeName + " · " + info.ProcessArch;
        // Лог предыдущей цели не должен переживать захват новой: при
        // выключенном «Авто зондирование» нижнее окно остаётся пустым,
        // пока не соберут трассу кнопкой.
        ClearTraceThreads();

        // Keep the current edited document for this process instead of dropping
        // unsaved rules when the user locks another element of the same app.
        if (_doc is null || !DocMatchesInfo(_doc, info) || _doc.Rules.Count == 0)
        {
            _doc = PatchStore.FindForProcess(info.ExeName)
                   ?? PatchStore.CreateForProcess(info.ExeName);
        }
        StudioLog.Info($"lock: class={info.ClassName} exe={info.ExeName} arch={info.ProcessArch} " +
                       $"doc={_doc.Id} rules={_doc.Rules.Count} hasChildren={WindowProbe.HasChildWindows(info.Hwnd)}");
        // Этап 4: полное дерево — один раз после захвата и в фоне (HWND-вызовы
        // BuildTree не обязаны идти на UI-потоке); при ведении выше — только цепочка.
        var rootOwner = info.RootOwnerHwnd != IntPtr.Zero ? info.RootOwnerHwnd : info.Hwnd;
        var selected = info.Hwnd;
        WindowNode? root = null;
        try
        {
            root = await Task.Run(() => WindowProbe.BuildTree(rootOwner, selected));
        }
        catch (Exception ex)
        {
            StudioLog.Warn("background tree build failed: " + ex.Message);
        }
        if (captureRequest != _captureRequestSerial || !ReferenceEquals(_capturedElement, info))
            return;
        if (root is not null)
        {
            _treeRoot = root;
            ComputeNodeGlyphs(root);
            ApplyTree(root, selected, WindowNode.SelectedHighlightBrush);
        }
        _captureAvailabilityReady = true;
        RefreshCapturedTargetAvailability();
        if (_capturedElement is null)
            return;
        SelectNodeForEditing(info, _treeNodes.TryGetValue(info.Hwnd, out var tn) ? tn.Content as WindowNode : null);
        StatusText.Text = F("Status_LockedFormat", info.DisplayName);
        StudioLog.Info($"tree built: root={(_treeRoot?.ClassName ?? "")} nodes={(_treeRoot is null ? 0 : CountNodes(_treeRoot))}");
        _previewSucceeded = false;
        if (_autoProbe)
            _ = RunTraceAsync();
        else
            StudioLog.Info("auto probe off: tree only; trace on demand via Collect API trace");
    }

    private void OnProbeCancelled()
    {
        // ProbeService keeps the selected snapshot after Cancel; availability
        // monitoring must continue while that snapshot is still displayed.
        StatusText.Text = T("Status_ProbeExited");
        StudioLog.Info("probe session ended");
    }

    private void OnProbeFaulted(string message)
    {
        // Keep checking the last captured target: a probe fault can be the
        // first visible sign that its process or window has disappeared.
        StatusText.Text = F("Status_ProbeErrorFormat", message);
    }

    private void OnProbeArchMismatch(WindowElement? info)
    {
        _archMismatchInfo = info;
        UpdateArchWarning();
    }

    private void UpdateArchWarning()
    {
        if (_archMismatchInfo is null)
        {
            ArchWarningBar.IsOpen = false;
            return;
        }
        var info = _archMismatchInfo;
        ArchWarningBar.Title = T("ArchWarningTitle");
        ArchWarningBar.Message = F("ArchWarningMessageFormat", info.ExeName, info.ProcessArch, PatchPaths.Arch);
        ArchWarningBar.IsOpen = true;
    }


    // Этап 3: окно уже 1000px — инспектор сворачивается в выдвижную панель.
    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        ApplyInspectorWidth(e.NewSize.Width);

    private void InspectorToggle_Click(object sender, RoutedEventArgs e)
    {
        _inspectorShownNarrow = !_inspectorShownNarrow;
        ApplyInspectorWidth(RootGrid.ActualWidth);
    }

    private void ApplyInspectorWidth(double width)
    {
        var narrow = width > 0 && width < 1000;
        InspectorToggleButton.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        // Сворачивается только правая колонка (инспектор, индекс 4); центр
        // всегда растягивается (Width="*" из XAML) и никогда не фиксируется.
        var inspector = WorkspaceGrid.ColumnDefinitions[4];
        var hidden = narrow && !_inspectorShownNarrow;
        inspector.Width = new GridLength(hidden ? 0 : _rightWidth);
        inspector.MinWidth = hidden ? 0 : Math.Min(_rightWidth, 300);
        SplitterRight.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RestoreLayout()
    {
        var (left, right, centerTop, leftTop) = StudioLayout.Load();
        if (left > 0)
        {
            _leftWidth = Math.Clamp(left, 220, 480);
            WorkspaceGrid.ColumnDefinitions[0].Width = new GridLength(_leftWidth);
            WorkspaceGrid.ColumnDefinitions[0].MinWidth = 220;
        }
        if (right > 0)
        {
            _rightWidth = Math.Clamp(right, 240, 520);
            WorkspaceGrid.ColumnDefinitions[4].Width = new GridLength(_rightWidth);
            WorkspaceGrid.ColumnDefinitions[4].MinWidth = Math.Min(_rightWidth, 300);
        }
        if (centerTop >= 120)
            CenterGrid.RowDefinitions[0].Height = new GridLength(centerTop);
        if (leftTop >= 120)
            LeftGrid.RowDefinitions[0].Height = new GridLength(leftTop);
    }

    // ── Draggable splitters (как в макете: перетаскивание + сохранение) ──
    // ── Cursor: ProtectedCursor via UnsafeAccessor (Files app pattern).
    // InputSystemCursor.Create gives a framework-managed InputCursor;
    // the hit-test/capture logic is the framework's own. ──
    private static readonly InputCursor CursorSizeWe =
        InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    private static readonly InputCursor CursorSizeNs =
        InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
    private static readonly InputCursor CursorArrow =
        InputSystemCursor.Create(InputSystemCursorShape.Arrow);
    private static readonly InputCursor CursorHand =
        InputSystemCursor.Create(InputSystemCursorShape.Hand);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ProtectedCursor")]
    private static extern void SetProtectedCursor(UIElement uiElement, InputCursor cursor);

    private static void SetSplitterCursor(UIElement? element, string? kind)
    {
        if (element is null)
            return;
        SetProtectedCursor(element, kind switch
        {
            "left" or "right" => CursorSizeWe,
            "center" or "leftTop" => CursorSizeNs,
            _ => CursorArrow,
        });
    }

    private void Splitter_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is not Border { Tag: string kind })
            return;
        _dragSplitter = kind;
        _dragStart = e.GetCurrentPoint(RootGrid).Position;
        // Базовые размеры — фактические (не кэшированные), иначе первый drag
        // «прыгает» от угаданного значения к реальному размеру.
        _dragStartLeft = WorkspaceGrid.ColumnDefinitions[0].ActualWidth > 0
            ? (int)WorkspaceGrid.ColumnDefinitions[0].ActualWidth : _leftWidth;
        _dragStartRight = WorkspaceGrid.ColumnDefinitions[4].ActualWidth > 0
            ? (int)WorkspaceGrid.ColumnDefinitions[4].ActualWidth : _rightWidth;
        _dragStartCenterTop = CenterGrid.RowDefinitions[0].ActualHeight > 0
            ? CenterGrid.RowDefinitions[0].ActualHeight : 240;
        _dragStartLeftTop = LeftGrid.RowDefinitions[0].ActualHeight > 0
            ? LeftGrid.RowDefinitions[0].ActualHeight : 240;
        (sender as UIElement)?.CapturePointer(e.Pointer);
        SetSplitterCursor(sender as UIElement, kind);
        e.Handled = true;
    }

    private void Splitter_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_dragSplitter is null)
            return;
        var pos = e.GetCurrentPoint(RootGrid).Position;
        var dx = pos.X - _dragStart.X;
        var dy = pos.Y - _dragStart.Y;
        switch (_dragSplitter)
        {
            case "left":
                _leftWidth = (int)Math.Clamp(_dragStartLeft + dx, 220, 480);
                WorkspaceGrid.ColumnDefinitions[0].Width = new GridLength(_leftWidth);
                break;
            case "right":
                _rightWidth = (int)Math.Clamp(_dragStartRight - dx, 240, 520);
                WorkspaceGrid.ColumnDefinitions[4].Width = new GridLength(_rightWidth);
                WorkspaceGrid.ColumnDefinitions[4].MinWidth = Math.Min(_rightWidth, 300);
                break;
            case "center":
                var max = Math.Max(120, CenterGrid.ActualHeight - 140);
                CenterGrid.RowDefinitions[0].Height =
                    new GridLength(Math.Clamp(_dragStartCenterTop + dy, 120, max));
                break;
            case "leftTop":
                var leftMax = Math.Max(120, LeftGrid.ActualHeight - 140);
                LeftGrid.RowDefinitions[0].Height =
                    new GridLength(Math.Clamp(_dragStartLeftTop + dy, 120, leftMax));
                break;
        }
        e.Handled = true;
    }

    private void Splitter_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_dragSplitter is null)
            return;
        _dragSplitter = null;
        (sender as UIElement)?.ReleasePointerCapture(e.Pointer);
        SetSplitterCursor(sender as UIElement, null);
        var centerTop = CenterGrid.RowDefinitions[0].Height.IsAbsolute
            ? (int)CenterGrid.RowDefinitions[0].Height.Value : 0;
        var leftTop = LeftGrid.RowDefinitions[0].Height.IsAbsolute
            ? (int)LeftGrid.RowDefinitions[0].Height.Value : 0;
        StudioLayout.Save(_leftWidth, _rightWidth, centerTop, leftTop);
        e.Handled = true;
    }

    private void Splitter_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is Border { Tag: string kind })
            SetSplitterCursor(sender as UIElement, kind);
        if (sender is Border { Child: Border grip })
            grip.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x5B, 0x6B, 0x7A));
    }

    private void Splitter_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_dragSplitter is null)
            SetSplitterCursor(sender as UIElement, null);
        if (sender is Border { Child: Border grip })
            grip.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x9A, 0xA8, 0xB8));
    }

    // Резервный выход из захвата: ESC в UI-потоке (если фокус на окне студии),
    // когда глобальный клавиатурный хук не сработал.
    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Ctrl+F — только когда фокус в списке трассы (дерево снимка или
        // его строки): при фокусе в других полях сочетание не перехватываем.
        // Общий VirtualKey.Control через GetKeyStateForCurrentThread
        // состояние не даёт — проверяем левый/правый.
        if (e.Key == VirtualKey.F &&
            (IsVirtualKeyDown(VirtualKey.LeftControl) || IsVirtualKeyDown(VirtualKey.RightControl)) &&
            IsTraceLogFocused())
        {
            e.Handled = true;
            SetTraceSearchBarVisible(TraceSearchBar.Visibility != Visibility.Visible);
            return;
        }
        if (e.Key == VirtualKey.Escape && TraceSearchBar.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            SetTraceSearchBarVisible(false);
            return;
        }
        if (e.Key == VirtualKey.Escape && _probeState != ProbeService.ProbeState.Idle)
            _probe.CancelProbe();
    }

    // ── Captured target availability ─────────────────────────────────────────
    private void StartCaptureAvailabilityMonitoring(WindowElement info)
    {
        StopCaptureAvailabilityMonitoring();
        _capturedElement = info;
        _captureAvailabilityReady = false;
        _captureAvailabilityTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _captureAvailabilityTimer.Tick += OnCaptureAvailabilityTick;
        _captureAvailabilityTimer.Start();
    }

    private void StopCaptureAvailabilityMonitoring()
    {
        // Invalidate an in-flight BuildTree continuation as well as the timer.
        _captureRequestSerial++;
        _captureAvailabilityReady = false;
        if (_captureAvailabilityTimer is not null)
        {
            _captureAvailabilityTimer.Stop();
            _captureAvailabilityTimer.Tick -= OnCaptureAvailabilityTick;
            _captureAvailabilityTimer = null;
        }
        _capturedElement = null;
    }

    private void OnCaptureAvailabilityTick(object? sender, object? e) =>
        RefreshCapturedTargetAvailability();

    private void RefreshCapturedTargetAvailability()
    {
        if (!_captureAvailabilityReady || _capturedElement is not { } info)
            return;
        var availability = WindowProbe.GetCapturedProcessAvailability(info);
        if (availability == CapturedProcessAvailability.NotFound)
        {
            ClearCapturedTarget();
            return;
        }

        var root = _treeRoot;
        if (root is null)
            return;
        if (availability == CapturedProcessAvailability.Exited ||
            !NativeMethods.IsWindow(root.Hwnd))
        {
            // An exited target keeps its snapshot visible with every node red.
            // A missing root makes the whole captured hierarchy unavailable.
            WindowProbe.MarkWindowTreeUnavailable(root);
        }
        else
        {
            // Check every captured HWND, not only the root/selected element.
            WindowProbe.RefreshWindowTreeAvailability(root);
        }
    }

    private void ClearCapturedTarget()
    {
        StopCaptureAvailabilityMonitoring();
        _treeRoot = null;
        _selectedNode = null;
        _selected = null;
        _treeNodes.Clear();
        WindowTreeView.RootNodes.Clear();
        UpdateWindowTreeEmptyState();
        SetPathText("");
        HoverText.Text = T("Hover_None");
        TargetPillText.Text = T("Top_NoTarget");
        StatusText.Text = T("Status_ProbeExited");
        _probe.SetHighlight(IntPtr.Zero);
        ResetInspector();
        StudioLog.Info("captured process not found; window tree cleared");
    }

    // ── Window tree ──────────────────────────────────────────────────────────
    // Ховер прицела: только цепочка предков до корня (дёшево, на каждое движение).
    private void ShowAncestorChain(WindowElement info)
    {
        StopCaptureAvailabilityMonitoring();
        var chainRoot = WindowProbe.BuildAncestorChain(info.Hwnd);
        _treeRoot = chainRoot;
        ComputeNodeGlyphs(chainRoot);
        ApplyTree(chainRoot, info.Hwnd, WindowNode.HoverHighlightBrush);
    }

    private void ApplyTree(WindowNode root, IntPtr selectedHwnd, Brush highlightBrush)
    {
        // Перестроение дерева не должно быть видно: свёртываем TreeView на
        // момент сборки RootNodes и восстанавливаем в том же UI-батче —
        // промежуточного кадра с пустым/частичным деревом нет. Центровка
        // отложена через DispatcherQueue и выполняется после восстановления.
        WindowTreeView.Visibility = Visibility.Collapsed;
        try
        {
            _treeNodes.Clear();
            WindowTreeView.RootNodes.Clear();

            var selectedWindowNode = FindNode(root, selectedHwnd);
            _windowTreeStripeIndex = 0;
            AddTreeNodes(WindowTreeView.RootNodes, root, selectedWindowNode, 0, highlightBrush, true);
            if (selectedWindowNode is not null && _treeNodes.TryGetValue(selectedHwnd, out var selectedTreeNode))
            {
                try
                {
                    WindowTreeView.SelectedNode = selectedTreeNode;
                }
                catch
                {
                    // runtime TreeView versions differ; highlighting does not depend on selection
                }
                // Узел захваченного/выбранного элемента — по вертикальному центру дерева.
                CenterTreeNodeOnScreen(selectedTreeNode);
            }
        }
        finally
        {
            UpdateWindowTreeEmptyState();
        }
    }

    private void UpdateWindowTreeEmptyState()
    {
        if (WindowTreeView is null || TreeEmptyHintText is null)
            return;
        var hasNodes = WindowTreeView.RootNodes.Count > 0;
        WindowTreeView.Visibility = hasNodes ? Visibility.Visible : Visibility.Collapsed;
        TreeEmptyHintText.Visibility = hasNodes ? Visibility.Collapsed : Visibility.Visible;
    }

    private static int CountNodes(WindowNode node)
    {
        var count = 1;
        foreach (var child in node.Children)
            count += CountNodes(child);
        return count;
    }

    private static bool SubtreeHasHidden(WindowNode node)
    {
        foreach (var child in node.Children)
        {
            if (!NativeMethods.IsWindowVisible(child.Hwnd) || SubtreeHasHidden(child))
                return true;
        }
        return false;
    }

    // Прокрутка дерева так, чтобы узел захваченного/выбранного элемента
    // был по вертикальному центру видимой области дерева.
    private void CenterTreeNodeOnScreen(TreeViewNode treeNode)
    {
        DispatcherQueue.TryEnqueue(() => CenterTreeNodeAttempt(treeNode, 0));
    }

    private void CenterTreeNodeAttempt(TreeViewNode treeNode, int attempt)
    {
        try
        {
            var item = FindTreeItem(WindowTreeView, treeNode);
            if (item is not null)
            {
                var itemScroll = FindAncestor<ScrollViewer>(item);
                if (itemScroll is null || item.ActualHeight <= 0 || itemScroll.ViewportHeight <= 0)
                {
                    if (attempt < 5)
                        RetryCenter(treeNode, attempt + 1);
                    return;
                }
                // Уже виден целиком — не прокручиваем.
                var pos = item.TransformToVisual(itemScroll).TransformPoint(new Windows.Foundation.Point(0, 0));
                if (pos.Y >= 0 && pos.Y + item.ActualHeight <= itemScroll.ViewportHeight)
                {
                    StudioLog.Info("tree center: already visible, no scroll");
                    return;
                }
                var target = itemScroll.VerticalOffset + pos.Y -
                             itemScroll.ViewportHeight / 2.0 + item.ActualHeight / 2.0;
                var maxOffset = Math.Max(0.0, itemScroll.ExtentHeight - itemScroll.ViewportHeight);
                // disableAnimation: true — мгновенная прокрутка без
                // анимации, иначе перестроение заметно дёргается.
                itemScroll.ChangeView(null, Math.Clamp(target, 0.0, maxOffset), null, true);
                StudioLog.Info($"tree centered hwnd=0x{(treeNode.Content as WindowNode)?.Hwnd.ToInt64():X} " +
                               $"offset={itemScroll.VerticalOffset:F0}");
                return;
            }
            // Контейнер не материализован (виртуализация): прокрутка по модели
            // дерева (видимые строки, равномерная высота), затем доводка.
            if (attempt < 3)
            {
                CenterTreeNodeByModel(treeNode);
                RetryCenter(treeNode, attempt + 1);
            }
            else
            {
                StudioLog.Warn($"tree center: item not found after {attempt} attempts");
            }
        }
        catch (Exception ex)
        {
            StudioLog.Warn("center tree node failed: " + ex.Message);
        }
    }

    private void RetryCenter(TreeViewNode treeNode, int attempt)
    {
        System.Threading.Tasks.Task.Delay(80).ContinueWith(
            _ => DispatcherQueue.TryEnqueue(() => CenterTreeNodeAttempt(treeNode, attempt)),
            System.Threading.Tasks.TaskContinuationOptions.None);
    }

    // Смещение по модели: все видимые строки (ветки раскрыты) имеют
    // одинаковую высоту; считаем позицию цели и ставим offset так,
    // чтобы она оказалась по вертикальному центру viewport.
    private void CenterTreeNodeByModel(TreeViewNode target)
    {
        var scrollViewer = FindDescendant<ScrollViewer>(WindowTreeView);
        if (scrollViewer is null || scrollViewer.ViewportHeight <= 0)
            return;
        var rowHeight = EstimateRowHeight();
        double y = 0;
        double? targetTop = null;
        void Walk(TreeViewNode node)
        {
            if (targetTop is not null)
                return;
            if (ReferenceEquals(node, target))
            {
                targetTop = y;
                return;
            }
            y += rowHeight;
            if (node.IsExpanded)
            {
                foreach (var child in node.Children)
                    Walk(child);
            }
        }
        foreach (var root in WindowTreeView.RootNodes)
            Walk(root);
        if (targetTop is null)
            return;
        if (targetTop.Value >= scrollViewer.VerticalOffset &&
            targetTop.Value + rowHeight <= scrollViewer.VerticalOffset + scrollViewer.ViewportHeight)
        {
            StudioLog.Info("tree center by model: already visible, no scroll");
            return;
        }
        var targetOffset = targetTop.Value + rowHeight / 2.0 - scrollViewer.ViewportHeight / 2.0;
        var maxOffset = Math.Max(0.0, scrollViewer.ExtentHeight - scrollViewer.ViewportHeight);
        scrollViewer.ChangeView(null, Math.Clamp(targetOffset, 0.0, maxOffset), null, true);
        StudioLog.Info($"tree center by model hwnd=0x{(target.Content as WindowNode)?.Hwnd.ToInt64():X} " +
                       $"top={targetTop.Value:F0} rowH={rowHeight:F0}");
    }

    private double EstimateRowHeight()
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(WindowTreeView);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is TreeViewItem { ActualHeight: > 0 } item)
                return item.ActualHeight;
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return TraceLogRowViewModel.RowHeight; // Shared 28 px tree row box.
    }

    private static TreeViewItem? FindTreeItem(DependencyObject root, TreeViewNode treeNode)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is TreeViewItem { Content: TreeViewNode node } && ReferenceEquals(node, treeNode))
                return (TreeViewItem)current;
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return null;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : FrameworkElement
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is T found)
                return found;
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return null;
    }

    private static T? FindAncestor<T>(DependencyObject node) where T : FrameworkElement
    {
        var current = VisualTreeHelper.GetParent(node);
        while (current is not null)
        {
            if (current is T found)
                return found;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private static void SetTreeHighlight(WindowNode root, WindowNode? highlighted, Brush brush)
    {
        root.HighlightBrush = ReferenceEquals(root, highlighted) ? brush : WindowNode.NoHighlightBrush;
        foreach (var child in root.Children)
            SetTreeHighlight(child, highlighted, brush);
    }

    private void AddTreeNodes(IList<TreeViewNode> target, WindowNode node, WindowNode? selected, int depth,
        Brush highlightBrush, bool inVisibleProjection)
    {
        if (!NodeVisibleInFilter(node))
            return;
        var onPath = IsOnPath(node, selected);
        // Цветная рамка узла, как рамка окна при наведении «крестика».
        node.HighlightBrush = ReferenceEquals(node, selected) ? highlightBrush : WindowNode.NoHighlightBrush;
        // Полосатость по видимому порядку строк, как у дерева трассы:
        // считаются только строки, видимые при текущем раскрытии веток.
        node.IsAltRow = inVisibleProjection && (_windowTreeStripeIndex++ & 1) == 1;
        var treeNode = new TreeViewNode
        {
            Content = node,
            // Узлы со скрытыми элементами сворачиваются (кроме корня, пути
            // к захваченному и режима фильтра).
            IsExpanded = depth == 0 || onPath || _treeFilter.Length > 0 ||
                !(depth > 0 && !onPath && _treeFilter.Length == 0 && SubtreeHasHidden(node)),
        };
        target.Add(treeNode);
        _treeNodes[node.Hwnd] = treeNode;
        foreach (var child in node.Children)
            AddTreeNodes(treeNode.Children, child, selected, depth + 1, highlightBrush,
                inVisibleProjection && treeNode.IsExpanded);
    }

    // Фильтр дерева (этап 3): узел виден, если сам совпал или совпал потомок.
    private bool NodeVisibleInFilter(WindowNode node)
    {
        if (_treeFilter.Length == 0)
            return true;
        if (NodeMatchesFilter(node))
            return true;
        foreach (var child in node.Children)
        {
            if (NodeVisibleInFilter(child))
                return true;
        }
        return false;
    }

    private bool NodeMatchesFilter(WindowNode node) =>
        node.ClassName.Contains(_treeFilter, StringComparison.OrdinalIgnoreCase) ||
        node.Title.Contains(_treeFilter, StringComparison.OrdinalIgnoreCase);

    private void TreeFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        _treeFilter = TreeFilterBox.Text.Trim();
        if (_treeRoot is not null)
            ApplyTree(_treeRoot, _selected?.Hwnd ?? IntPtr.Zero,
                _selected is not null ? WindowNode.SelectedHighlightBrush : WindowNode.NoHighlightBrush);
        else
            UpdateWindowTreeEmptyState();
    }

    // ── Значки состояния узлов (этап 3) ──────────────────────────────────────
    // ⛔ заблокирован (зеркало RootBackdropPolicy::IsNormalizedClassBackdropExempt,
    // паритет — контрактный тест) > 🧩 патч (правило текущего документа) >
    // 🟦 платформа (известный платформенный класс) > ○ неклассифицирован.
    private static readonly HashSet<string> HardBlockedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "IME", "DcppUserAdapterWindowClass", "SystemUserAdapterWindowClass",
        "Shell Preview Extension Host Foreground Msg", "URL Moniker Notification Window",
        "Chrome_WidgetWin_0", "Chrome_WidgetWin_1", "Chrome_MessageWindow",
        "CLIPBRDWNDCLASS", "OleMainThreadWndClass", "Base_PowerMessageWindow",
        "CicMarshalWndClass", "MITMessageOnlyWindowClass", "MSCTFIME UI", "WorkerW",
        "Progman", "SCENIC_DROPSHADOW_WINDOW_CLASS", "SysShadow", "Xaml_WindowedPopupClass",
        "XamlExplorerHostIslandWindow", "Windows.UI.Core.CoreWindow", "ControlCenterWindow",
        "Windows.UI.Input.InputSite.WindowClass", "WinUI_urlmonMessageWindow",
        "crashpad_SessionEndWatcher", "ApplicationFrameInputSinkWindow", "ANIMATION_TIMER_HWND",
        "Message", "WndCompat.ControlWindow", "BlackWindowManagerWorkerW",
        "GlassWin10TrayBorderOverlay", "RainmeterMeterWindow", "RainmeterSystem",
        "DummyRainWClass", "GDI+ Hook Window Class", "Event Viewer Snapin Synch",
        "UIAInvokeHelperWndClass", "XCPTimerClass", "Shell_InputSwitchTopLevelWindow",
        "Shell_InputSwitchDismissOverlay", "Shell_LightDismissMessageWindow",
        "Shell_LightDismissOverlay", "TopLevelWindowForOverflowXamlIsland",
        "WinUIDesktopWin32WindowClass",
    };

    private static readonly HashSet<string> PlatformClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "Static", "Edit", "ListBox", "ComboBox", "ComboLBox", "#32768", "#57610",
        "SysListView32", "SysTreeView32", "SysTabControl32", "SysHeader32", "ToolbarWindow32",
        "ReBarWindow32", "tooltips_class32", "msctls_progress32", "msctls_trackbar32",
        "msctls_updown32", "msctls_slider32", "HTreeView", "SysMonthCal32", "SysDateTimePick32",
    };

    private void ComputeNodeGlyphs(WindowNode root)
    {
        var exact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prefixes = new List<string>();
        if (_doc is not null)
        {
            foreach (var rule in _doc.Rules)
            {
                var cls = rule.Match.Class ?? "";
                if (cls.Length == 0)
                    continue;
                exact.Add(cls); // v2: только точное совпадение
            }
        }
        ApplyGlyphs(root, exact, prefixes);
    }

    private void ApplyGlyphs(WindowNode node, HashSet<string> patchExact, List<string> patchPrefixes,
        bool blockedByParent = false, bool parentShown = true)
    {
        node.StateKind = GlyphFor(node.ClassName, patchExact, patchPrefixes);
        node.EyeBlocked = blockedByParent;
        // Скрытый родитель: потомок показывает закрытый глаз, клик блокируется.
        node.IsHidden = blockedByParent || _probe.IsElementHidden(node.Hwnd);
        // Эффективная видимость в соответствие с глазом: заблокированный
        // скрытым родителем или находящийся под скрытым предком потомок —
        // скрыт (серый маркер, закрытый глаз), иначе по факту окна. Дальше
        // состояние в реальном времени ведёт таймер доступности.
        node.VisibilityKind = !NativeMethods.IsWindow(node.Hwnd) ? "missing"
            : !parentShown || blockedByParent || !NativeMethods.IsWindowVisible(node.Hwnd) ? "hidden"
            : "visible";
        foreach (var child in node.Children)
            ApplyGlyphs(child, patchExact, patchPrefixes, node.IsHidden,
                node.VisibilityKind == "visible");
    }

    private static string GlyphFor(string className, HashSet<string> patchExact, List<string> patchPrefixes)
    {
        // Нормализация как у классификатора грубо: хвост после последнего ':' —
        // класс без префикса приложения (Afx:.../ATL:...).
        var tail = className;
        var colon = className.LastIndexOf(':');
        if (colon >= 0 && colon + 1 < className.Length)
            tail = className[(colon + 1)..];
        if (HardBlockedClasses.Contains(className) || HardBlockedClasses.Contains(tail) ||
            className.StartsWith("WPF_HwndWrapper", StringComparison.OrdinalIgnoreCase))
            return "blocked";
        foreach (var prefix in patchPrefixes)
        {
            if (className.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return "patch";
        }
        if (patchExact.Contains(className) || patchExact.Contains(tail))
            return "patch";
        if (PlatformClasses.Contains(className) || PlatformClasses.Contains(tail))
            return "platform";
        return "";
    }

    private static bool IsOnPath(WindowNode candidate, WindowNode? selected)
    {
        for (var n = selected; n is not null; n = n.Parent)
        {
            if (ReferenceEquals(n, candidate))
                return true;
        }
        return false;
    }

    private static WindowNode? FindNode(WindowNode node, IntPtr hwnd)
    {
        if (node.Hwnd == hwnd)
            return node;
        foreach (var child in node.Children)
        {
            var found = FindNode(child, hwnd);
            if (found is not null)
                return found;
        }
        return null;
    }

    private static string BuildPathText(WindowNode? node)
    {
        if (node is null)
            return T("Tree_PathPlaceholder");
        var parts = new List<string>();
        for (var n = node; n is not null; n = n.Parent)
            parts.Add(n.ClassName);
        parts.Reverse();
        return string.Join(" › ", parts);
    }

    // Строка пути над деревом окна: строго одна строка по ширине панели.
    // Длинный путь сокращается по середине («A › B › … › X › Y»), а не по
    // концу, как TextTrimming.CharacterEllipsis. Полный текст хранится в
    // _pathTextFull, поэтому смена ширины панели просто пересчитывает срез.
    private void SetPathText(string full)
    {
        _pathTextFull = full;
        RefreshPathTextTrim();
    }

    // Ширину строки пути берём от левой колонки целиком (не от самого
    // TextBlock): перетаскивание сплиттера меняет колонку, и путь сразу
    // перекомпоновывается под её фактическую ширину минус отступы сетки
    // (12+12) и рамки строки пути (10+10).
    private void LeftGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        RefreshPathTextTrim(Math.Max(0, e.NewSize.Width - 44));

    // Без явной ширины берём её от левой колонки (не от самого TextBlock,
    // чья ActualWidth в момент пересчёта может отставать от колонки).
    private void RefreshPathTextTrim() =>
        RefreshPathTextTrim(Math.Max(0, (LeftGrid?.ActualWidth ?? 0) - 44));

    private void RefreshPathTextTrim(double available)
    {
        if (PathText is null)
            return;
        var full = string.IsNullOrEmpty(_pathTextFull) ? T("Tree_PathPlaceholder") : _pathTextFull;
        if (available <= 0)
        {
            PathText.Text = full;
            return;
        }
        var fullWidth = MeasurePathTextWidth(full);
        // Замер недоступен (не конечен) — строку не режем в одну букву:
        // показываем целиком, следующий SizeChanged пересчитает по факту.
        if (!double.IsFinite(fullWidth) || fullWidth <= available)
        {
            PathText.Text = full;
            return;
        }
        PathText.Text = FitPathToWidth(full, available);
    }

    private static string MiddleTruncatePath(string text, int kept)
    {
        if (kept >= text.Length)
            return text;
        var head = (kept + 1) / 2;
        var tail = kept - head;
        return tail > 0 ? text[..head] + "…" + text[^tail..] : text[..head] + "…";
    }

    // Сокращение пути по сегментам между шевронами «›»: строку ломаем только
    // между шевронами — сначала ужимаются средние сегменты, полностью
    // схлопнутые заменяются одним сегментом «…» (шевроны остаются видимыми:
    // «WindowClass › … › Button»). Крайние сегменты ужимаются с внешних
    // сторон только если и с плейсхолдером не помещается.
    private string FitPathToWidth(string full, double available)
    {
        if (MeasurePathTextWidth(full) <= available)
            return full;
        var segments = full.Split(" › ");
        if (segments.Length < 2)
            return MiddleTruncateToWidth(full, available);
        if (segments.Length == 2)
            return FitPathEnds(segments[0], segments[1], available, placeholder: false, full);

        string RenderInner(int innerKeep)
        {
            var parts = new List<string> { segments[0] };
            var anyMiddle = false;
            foreach (var segment in segments.Skip(1).Take(segments.Length - 2))
            {
                if (innerKeep <= 0)
                    break;
                parts.Add(MiddleTruncatePath(segment, Math.Min(innerKeep, segment.Length)));
                anyMiddle = true;
            }
            if (!anyMiddle)
                parts.Add("…");
            parts.Add(segments[^1]);
            return string.Join(" › ", parts);
        }

        var maxInner = segments.Skip(1).Take(segments.Length - 2).Max(segment => segment.Length);
        var lo = 0;
        var hi = maxInner;
        var best = 0;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (MeasurePathTextWidth(RenderInner(mid)) <= available)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        var rendered = RenderInner(best);
        return MeasurePathTextWidth(rendered) <= available
            ? rendered
            : FitPathEnds(segments[0], segments[^1], available, placeholder: true, full);
    }

    private string FitPathEnds(string first, string last, double available, bool placeholder, string full)
    {
        string Render(int headKeep, int tailKeep)
        {
            var head = headKeep >= first.Length ? first : first[..headKeep] + "…";
            var tail = tailKeep >= last.Length ? last : "…" + last[^tailKeep..];
            return head + (placeholder ? " › … › " : " › ") + tail;
        }

        var lo = 0;
        var hi = 1000;
        var best = 0;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            var headKeep = (int)Math.Round(first.Length * mid / 1000.0);
            var tailKeep = (int)Math.Round(last.Length * mid / 1000.0);
            if (MeasurePathTextWidth(Render(headKeep, tailKeep)) <= available)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        if (best <= 0)
            return MiddleTruncateToWidth(full, available);
        var result = Render((int)Math.Round(first.Length * best / 1000.0),
                            (int)Math.Round(last.Length * best / 1000.0));
        return MeasurePathTextWidth(result) <= available
            ? result
            : MiddleTruncateToWidth(full, available);
    }

    // Запасной вариант для очень узких ширин: символьное сокращение всей
    // строки бинарным поиском (ширина монотонна по числу символов).
    private string MiddleTruncateToWidth(string full, double available)
    {
        var lo = 1;
        var hi = full.Length;
        var best = 1;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (MeasurePathTextWidth(MiddleTruncatePath(full, mid)) <= available)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return MiddleTruncatePath(full, best);
    }

    // Ширину меряем самим PathText (тот же шрифт и стиль, что у строки):
    // отдельный пробный TextBlock вне визуального дерева возвращал мусорную
    // ширину, и путь урезался до одного символа с многоточием.
    private double MeasurePathTextWidth(string text)
    {
        PathText.Text = text;
        PathText.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        return PathText.DesiredSize.Width;
    }

    // Глаз узла дерева. События кнопки в шаблоне TreeViewItem в WinUI 3
    // не доставляются, а шаблон помечает PointerPressed Handled до
    // всплытия — обработчики на кнопке/контейнере не срабатывают. Поэтому
    // обработчики регистрируются на самом TreeView с handledEventsToo, а
    // глаз определяется геометрией кнопки под курсором.
    private void OnTreeViewPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is not TreeView treeView || FindEyeButtonAtPoint(treeView, e, out var eyeButton) is null)
            return; // обычный клик по строке — выбор через ItemInvoked
        StudioLog.Info("tree eye: pressed");
        var node = ResolveEyeNode(eyeButton);
        if (node is null)
        {
            StudioLog.Warn("tree eye: node unresolved");
            return;
        }
        if (node.EyeBlocked)
        {
            StudioLog.Info($"tree eye blocked (parent hidden) hwnd=0x{node.Hwnd.ToInt64():X}");
            return;
        }
        e.Handled = true; // не превращать клик по глазу в выбор узла
        ToggleEyeVisibility(node);
    }

    // Над глазом — курсор «палец» (как над HUD), над строкой — стрелка.
    private void OnTreeViewPointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is not TreeView treeView)
            return;
        var overEye = FindEyeButtonAtPoint(treeView, e, out var eyeButton) is not null &&
            ResolveEyeNode(eyeButton)?.EyeBlocked != true;
        if (overEye == _eyeHover)
            return;
        _eyeHover = overEye;
        SetProtectedCursor(treeView, overEye ? CursorHand : CursorArrow);
    }

    private static WindowNode? ResolveEyeNode(FrameworkElement? eyeButton)
    {
        if (eyeButton is null)
            return null;
        if (eyeButton.DataContext is TreeViewNode treeNode)
            return treeNode.Content as WindowNode;
        return eyeButton.Tag as WindowNode;
    }

    private void OnTreeViewPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is TreeView treeView && _eyeHover)
        {
            _eyeHover = false;
            SetProtectedCursor(treeView, CursorArrow);
        }
    }

    // Кнопка-глаз под курсором: самый глубокий TreeViewItem, содержащий
    // точку, затем проверка границ кнопки в координатах TreeView.
    private static FrameworkElement? FindEyeButtonAtPoint(TreeView treeView,
        Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e, out FrameworkElement? eyeButton)
    {
        eyeButton = null;
        var point = e.GetCurrentPoint(treeView).Position;
        TreeViewItem? best = null;
        double bestArea = double.MaxValue;
        var stack = new Stack<DependencyObject>();
        stack.Push(treeView);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is TreeViewItem item && BoundsContain(item, treeView, point))
            {
                var area = item.ActualWidth * item.ActualHeight;
                if (area < bestArea)
                {
                    bestArea = area;
                    best = item;
                }
            }
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        if (best is null)
            return null;
        var button = FindEyeButton(best);
        if (button is not null && BoundsContain(button, treeView, point))
        {
            eyeButton = button;
            return button;
        }
        return null;
    }

    private static bool BoundsContain(FrameworkElement element, TreeView treeView, Windows.Foundation.Point point)
    {
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0)
            return false;
        try
        {
            var origin = element.TransformToVisual(treeView).TransformPoint(new Windows.Foundation.Point(0, 0));
            return point.X >= origin.X && point.X <= origin.X + element.ActualWidth &&
                   point.Y >= origin.Y && point.Y <= origin.Y + element.ActualHeight;
        }
        catch
        {
            return false;
        }
    }

    private static FrameworkElement? FindEyeButton(DependencyObject root)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is FrameworkElement { Name: "EyeButton" })
                return (FrameworkElement)current;
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return null;
    }

    private void SetSubtreeEyeBlocked(WindowNode node, bool blocked, bool parentShown = true)
    {
        foreach (var child in node.Children)
        {
            child.EyeBlocked = blocked;
            child.IsHidden = blocked || _probe.IsElementHidden(child.Hwnd);
            // Маркер и глаз следуют за эффективной видимостью: заблокированный
            // из подбора или находящийся под скрытым предком — скрыт, иначе
            // по фактической видимости окна; дальше ведёт таймер доступности.
            child.VisibilityKind = !NativeMethods.IsWindow(child.Hwnd) ? "missing"
                : blocked || !parentShown || !NativeMethods.IsWindowVisible(child.Hwnd) ? "hidden"
                : "visible";
            SetSubtreeEyeBlocked(child, blocked, child.VisibilityKind == "visible");
        }
    }

    // Как в CV.au3: ControlHide / ControlShow по _WinAPI_IsWindowVisible —
    // один ShowWindow, без прямого трогания стиля окна.
    private void ToggleEyeVisibility(WindowNode node)
    {
        if (!NativeMethods.IsWindow(node.Hwnd))
        {
            node.VisibilityKind = "missing";
            StudioLog.Info($"eye: hwnd gone 0x{node.Hwnd.ToInt64():X}");
            return;
        }
        if (NativeMethods.IsWindowVisible(node.Hwnd))
            NativeMethods.ShowWindow(node.Hwnd, NativeMethods.SW_HIDE);
        else
            NativeMethods.ShowWindow(node.Hwnd, NativeMethods.SW_SHOWNOACTIVATE);
        var nowVisible = NativeMethods.IsWindowVisible(node.Hwnd);
        node.IsHidden = !nowVisible;
        _probe.SetElementHidden(node.Hwnd, !nowVisible);
        node.VisibilityKind = nowVisible ? "visible" : "hidden";
        // Скрытие родителя закрывает глаза всего поддерева; показ родителя
        // возвращает потомкам собственное состояние (probe-сет).
        SetSubtreeEyeBlocked(node, !nowVisible, nowVisible);
        StudioLog.Info($"eye toggled hwnd=0x{node.Hwnd.ToInt64():X} nowVisible={nowVisible}");
    }

    private void WindowTreeView_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        WindowNode? node = args.InvokedItem as WindowNode;
        if (node is null && args.InvokedItem is TreeViewNode treeNode)
            node = treeNode.Content as WindowNode;
        node ??= WindowTreeView.SelectedNode?.Content as WindowNode;
        if (node is null)
            return;
        if (!NativeMethods.IsWindow(node.Hwnd))
        {
            StatusText.Text = T("Status_SnapshotHwndGone");
            StudioLog.Info($"clicked destroyed snapshot hwnd=0x{node.Hwnd.ToInt64():X} class={node.ClassName}");
            return;
        }
        var info = WindowProbe.Describe(node.Hwnd);
        StudioLog.Info($"tree node selected hwnd=0x{info.Hwnd.ToInt64():X} class={info.ClassName} style=0x{info.Style:X8}");
        SelectNodeForEditing(info, node, highlight: true);
        if (_treeRoot is not null)
        {
            // Цветная рамка узла и центровка, как после захвата.
            SetTreeHighlight(_treeRoot, node, WindowNode.SelectedHighlightBrush);
            if (_treeNodes.TryGetValue(node.Hwnd, out var selectedTreeNode))
                CenterTreeNodeOnScreen(selectedTreeNode);
        }
    }

    private void SelectNodeForEditing(WindowElement info, WindowNode? node, bool highlight = true)
    {
        _selected = info;
        _selectedNode = node;
        UpdateElementCard(info);
        if (highlight)
            _probe.SetHighlight(info.Hwnd);
        SetPathText(BuildPathText(node));
        TargetPillText.Text = info.ExeName + " · " + info.ProcessArch;

        if (DocMatchesInfo(_doc, info))
        {
            LoadInspector(info);
            ApplyRuleButton.IsEnabled = true;
        }
        else
        {
            ApplyRuleButton.IsEnabled = false;
            PatchSummaryText.Text = _doc is null
                ? T("Inspector_ApplyNeedsLock")
                : F("Inspector_LoadedOtherProcessFormat", _doc.Id);
        }
        SaveEnableButton.IsEnabled = _doc is not null && _doc.Rules.Count > 0;
        SaveTopButton.IsEnabled = SaveEnableButton.IsEnabled;
        UpdateTempButtons();
    }

    private void UpdateTempButtons()
    {
        var hasTemp = _doc is not null && PatchStore.HasTemp(_doc.Id) || _sessionPreview is not null;
        TestTempButton.IsEnabled = _doc is not null && _doc.Rules.Count > 0;
        AcceptTempButton.IsEnabled = hasTemp;
        DiscardTempButton.IsEnabled = hasTemp;
    }

    private static bool DocMatchesInfo(GlassPatchDocument? doc, WindowElement info)
    {
        if (doc is null)
            return false;
        if (doc.Scope == "all")
            return true;
        return doc.Process is not null &&
               string.Equals(doc.Process.Exe, info.ExeName, StringComparison.OrdinalIgnoreCase);
    }

    // ── Копирование параметров таблиц ─────────────────────────────────────
    // Выделение текста — нативное для TextBlock с IsTextSelectionEnabled:
    // двойной клик выбирает слово, протяжка с зажатой кнопкой — диапазон.
    // Копирование: Ctrl+C (PreviewKeyDown списка — детерминированно, в
    // отличие от плавающего поведения встроенного копирования TextBlock)
    // или пункт «Копировать» контекстного меню ячейки. Без выделения меню
    // копирует полный текст ячейки.
    private void ParamList_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.C)
            return;
        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        if ((ctrl & Windows.UI.Core.CoreVirtualKeyStates.Down) == 0)
            return;
        if (FindSelectedParamText(sender as DependencyObject) is { } textBlock)
        {
            CopyParamText(textBlock);
            e.Handled = true;
        }
    }

    private void ParamList_ContextRequested(object sender, ContextRequestedEventArgs e)
    {
        if (FindParamTextBlock(e.OriginalSource as DependencyObject) is not { } textBlock)
            return;
        var item = new MenuFlyoutItem { Text = "Копировать", Tag = textBlock };
        item.Click += CopyParamMenuItem_Click;
        var flyout = new MenuFlyout();
        flyout.Items.Add(item);
        // WASDK 2.1: позиция — TryGetPosition (как в GlassSettings), прямого
        // GetPosition у ContextRequestedEventArgs в этой проекции нет.
        if (e.TryGetPosition(textBlock, out var position))
            flyout.ShowAt(textBlock, position);
        else
            flyout.ShowAt(textBlock);
        e.Handled = true;
    }

    private void CopyParamMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: TextBlock textBlock })
            CopyParamText(textBlock);
    }

    private static void CopyParamText(TextBlock textBlock)
    {
        var text = !string.IsNullOrEmpty(textBlock.SelectedText) ? textBlock.SelectedText : textBlock.Text;
        if (string.IsNullOrEmpty(text))
            return;
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
    }

    private static TextBlock? FindParamTextBlock(DependencyObject? source)
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is TextBlock textBlock)
                return textBlock;
        }
        return null;
    }

    private static TextBlock? FindSelectedParamText(DependencyObject? root)
    {
        if (root is null)
            return null;
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is TextBlock textBlock && !string.IsNullOrEmpty(textBlock.SelectedText))
                return textBlock;
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return null;
    }

    private static List<CallParamRow> BuildElementParamRows(WindowElement info)
    {
        var rect = info.HighlightRect;
        var rows = new List<CallParamRow>
        {
            new() { Name = "Class name", Value = info.ClassName },
            new() { Name = "HWND", Value = "0x" + info.Hwnd.ToInt64().ToString("X") },
            new() { Name = "Size", Value = $"{info.Rect.Width} × {info.Rect.Height}" },
            new() { Name = "Position", Value = $"{info.Rect.Left}, {info.Rect.Top}" },
            new() { Name = "Screen coordinates",
                    Value = $"{rect.Left}, {rect.Top}, {rect.Right}, {rect.Bottom}" },
            new() { Name = "Window text", Value = string.IsNullOrWhiteSpace(info.Title) ? "—" : info.Title },
            new() { Name = "Process",
                    Value = $"{info.ExeName} · {info.ProcessArch} · PID {info.ProcessId}" },
            // Стиль и расширенный стиль — строки самой таблицы (захардкоженные
            // английские имена), а не повторяющие их записи под таблицей.
            new() { Name = "Style", Value = FormatStyleValue(info.Style, WsStyleBits) },
            new() { Name = "ExStyle", Value = FormatStyleValue(ExStyleOf(info.Hwnd), WsExStyleBits) },
        };
        for (var i = 0; i < rows.Count; i++)
            rows[i].IsAltRow = i % 2 == 1;
        return rows;
    }

    private static uint ExStyleOf(IntPtr hwnd)
    {
        try { return unchecked((uint)NativeMethods.GetWindowLong32(hwnd, NativeMethods.GWL_EXSTYLE)); }
        catch { return 0; /* окно закрылось */ }
    }

    // Значение строки стиля: hex-маска и расшифровка известных битов одним
    // списком через « | » — длинная строка живёт в таблице с горизонтальной
    // прокруткой, а не чипами под ней.
    private static string FormatStyleValue(uint style, (uint Bit, string Name)[] bits)
    {
        var names = new List<string>();
        foreach (var (bit, name) in bits)
        {
            if ((style & bit) != 0)
                names.Add(name);
        }
        var hex = "0x" + style.ToString("X8");
        return names.Count == 0 ? hex : hex + " (" + string.Join(" | ", names) + ")";
    }

    private void UpdateElementCard(WindowElement info)
    {
        // Карточка — только таблица параметров, включая строки Style/ExStyle;
        // дублирующих записей (мета, прямоугольник, чипы стилей) под ней нет.
        ElementTitleText.Text = T("Element_Title");
        ElementParamsList.Items.Clear();
        foreach (var row in BuildElementParamRows(info))
            ElementParamsList.Items.Add(row);
        RefreshPlatformToggle();
        RefreshWhyNot(info);
    }

    private static readonly (uint Bit, string Name)[] WsStyleBits =
    [
        (0x80000000, "WS_POPUP"), (0x40000000, "WS_CHILD"), (0x10000000, "WS_VISIBLE"),
        (0x2000000, "WS_CLIPCHILDREN"), (0x4000000, "WS_CLIPSIBLINGS"), (0x8000000, "WS_DISABLED"),
        (0xC00000, "WS_CAPTION"), (0x800000, "WS_BORDER"), (0x400000, "WS_DLGFRAME"),
        (0x100000, "WS_HSCROLL"), (0x200000, "WS_VSCROLL"), (0x80000, "WS_SYSMENU"),
        (0x40000, "WS_THICKFRAME"), (0x20000, "WS_MINIMIZEBOX"), (0x10000, "WS_MAXIMIZEBOX"),
    ];

    private static readonly (uint Bit, string Name)[] WsExStyleBits =
    [
        (0x00000008, "WS_EX_TOPMOST"), (0x00000020, "WS_EX_TRANSPARENT"),
        (0x00000080, "WS_EX_TOOLWINDOW"), (0x00080000, "WS_EX_LAYERED"),
        (0x08000000, "WS_EX_NOACTIVATE"), (0x00000100, "WS_EX_CLIENTEDGE"),
        (0x00000200, "WS_EX_STATICEDGE"), (0x00000800, "WS_EX_WINDOWEDGE"),
        (0x00004000, "WS_EX_DOCKED"), (0x00008000, "WS_EX_PALETTEWINDOW"),
        (0x00010000, "WS_EX_APPWINDOW"), (0x00080000, "WS_EX_COMPOSITED"),
        (0x00200000, "WS_EX_NOREDIRECTIONBITMAP"),
    ];

    private void ClearElementCard()
    {
        ElementParamsList.Items.Clear();
        ElementParamsList.Items.Add(new CallParamRow
        {
            Name = "Class name",
            Value = "No element selected",
        });
    }

    // ── «Почему не действует» ────────────────────────────────────────────────
    // Причина определяется снимком состояния процесса (ProcessStateQuery):
    // не подключён / не Full / повышен / класс заблокирован / конфликт правил.
    // Показываем одну строку и одну кнопку действия под конкретную причину.

    private void RefreshWhyNot(WindowElement info)
    {
        var serial = ++_whyQuerySerial;
        _processState = null;
        _whyAction = "";
        WhyText.Visibility = Visibility.Collapsed;
        WhyActionButton.Visibility = Visibility.Collapsed;
        _ = Task.Run(() =>
        {
            ProcessStateInfo? state = null;
            try
            {
                state = ProcessStateQuery.Query(info);
            }
            catch (Exception ex)
            {
                StudioLog.Info($"WhyNot query failed for {info.ExeName}: {ex.Message}");
            }
            DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    ApplyWhyNot(info, serial, state);
                }
                catch (Exception ex)
                {
                    App.LogCrash("MainWindow.ApplyWhyNot", ex);
                    StudioLog.Error("ApplyWhyNot failed: " + ex);
                }
            });
        });
    }

    private void ApplyWhyNot(WindowElement info, int serial, ProcessStateInfo? state)
    {
        if (serial != _whyQuerySerial || _selected is null || _selected.Hwnd != info.Hwnd)
            return;
        _processState = state;
        TargetPillText.Text = state is null
            ? info.ExeName + " · " + info.ProcessArch
            : info.ExeName + " · " + info.ProcessArch + " · " + WhyModeName(state.Mode);

        string? text = null;
        string? button = null;
        var action = "";
        if (state is null)
        {
            if (!WindowProbe.MatchesStudioArch(info.Hwnd))
            {
                text = T("Why_ArchMismatch");
            }
            else
            {
                text = F("Why_NotAttachedFormat", info.ExeName);
                button = T("Why_BtnEnableFull");
                action = "enableFull";
            }
        }
        else if (state.Has(ProcessStateInfo.FlagInBlockList))
        {
            // Платформа отказывает во внедрении этому exe (BlockList) —
            // ни постоянный патч, ни предпросмотр не применятся.
            text = F("Why_InBlockListFormat", info.ExeName);
        }
                else if (state.Has(ProcessStateInfo.FlagClassHardBlocked))
        {
            // Жёстко заблокированный класс: только отчёт, действия нет.
            text = F("Why_HardBlockedFormat", info.ClassName);
        }
        else if (state.Has(ProcessStateInfo.FlagRuleConflict))
        {
            text = F("Why_ConflictFormat", state.ConflictPatchId, info.ClassName);
            button = T("Why_BtnShowConflict");
            action = "showConflict";
        }
        else if (state.Has(ProcessStateInfo.FlagTargetElevated) && !StudioElevated)
        {
            text = F("Why_ElevatedFormat", info.ExeName);
        }
        else if (state.Mode != 2)
        {
            // Постоянный патч требует Full; temp-предпросмотр работает и в PopupOnly.
            text = state.Has(ProcessStateInfo.FlagFromPreviewPatch)
                ? F("Why_PreviewPopupOnlyFormat", info.ExeName)
                : F("Why_NotFullFormat", info.ExeName, WhyModeName(state.Mode));
            button = T("Why_BtnEnableFull");
            action = "enableFull";
        }

        _whyAction = action;
        _whyExe = info.ExeName;
        if (text is null)
        {
            WhyText.Visibility = Visibility.Collapsed;
            WhyActionButton.Visibility = Visibility.Collapsed;
            return;
        }
        WhyText.Text = text;
        WhyText.Visibility = Visibility.Visible;
        WhyActionButton.Content = button;
        WhyActionButton.Visibility = button is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string WhyModeName(uint mode) => mode switch
    {
        0u => T("Why_ModeForbidden"),
        1u => T("Why_ModePopupOnly"),
        2u => T("Why_ModeFull"),
        _ => mode.ToString(CultureInfo.InvariantCulture),
    };

    // ── Платформа: ToggleButton в шапке ─────────────────────────────────────
    // Состояние — Instance-мьютекс хоста битности выбранной цели (без цели —
    // битности самой студии); текст кнопки следует за состоянием, а не
    // остаётся «Запустить» при уже запущенной платформе. Опрос таймером
    // (2 с) ловит и внешние start/stop (Планировщик, LogViewer).

    private string PlatformArchForToggle() =>
        _selected?.ProcessArch ?? (Environment.Is64BitProcess ? "x64" : "x86");

    private void RefreshPlatformToggle()
    {
        if (_platformBusy)
            return;
        var arch = PlatformArchForToggle();
        // Единственный признак — Instance-мьютекс хоста (критерий самой
        // платформы). Control-окно цели здесь НЕ запасной вариант: в
        // зависшей/невыгрузившейся цели оно остаётся после остановки и
        // даёт ложное «запущена».
        var running = PlatformLauncher.IsPlatformRunning(arch);
        if (running != _platformRunningShown)
        {
            _platformRunningShown = running;
            StudioLog.Info($"platform toggle state arch={arch} running={running}");
        }
        // Зондовая выгрузка при работающей платформе бессмысленна: образ
        // GlassCore принадлежит движку, выгружать его нельзя.
        UnloadProbeToggle.IsEnabled = !running;
        _syncingPlatformToggle = true;
        try
        {
            PlatformToggleButton.IsChecked = running; // IsOn есть только у ToggleSwitch
            PlatformToggleButton.Content = F(running ? "Btn_StopPlatformFormat" : "Btn_StartPlatformFormat", arch);
        }
        finally
        {
            _syncingPlatformToggle = false;
        }
    }

    private void PlatformToggle_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingPlatformToggle)
            return;
        // Надпись меняется сразу по клику, не дожидаясь подтверждения
        // состоянием; финальный RefreshPlatformToggle сверит с фактом.
        PlatformToggleButton.Content = F("Btn_StopPlatformFormat", PlatformArchForToggle());
        _ = SetPlatformAsync(start: true);
    }

    private void PlatformToggle_Unchecked(object sender, RoutedEventArgs e)
    {
        if (_syncingPlatformToggle)
            return;
        PlatformToggleButton.Content = F("Btn_StartPlatformFormat", PlatformArchForToggle());
        _ = SetPlatformAsync(start: false);
    }

    private async Task SetPlatformAsync(bool start)
    {
        var arch = PlatformArchForToggle();
        var info = _selected;
        _platformBusy = true;
        PlatformToggleButton.IsEnabled = false;
        try
        {
            if (start)
            {
                StatusText.Text = F("Platform_StartingFormat", arch);
                StudioLog.Info($"platform toggle ON arch={arch} pid={info?.ProcessId}");
                // Зонд внутри GlassCore останавливаем до старта движка:
                // два набора Detours в одной цепочке портят вызовы. DLL
                // при этом не выгружаем — образ нужен движку.
                if (info is not null && !await _traceClient.StopProbeAsync(info.ProcessId))
                {
                    StatusText.Text = T("Platform_ProbeStopFailed");
                    StudioLog.Warn($"platform start blocked pid={info.ProcessId}: probe is still active");
                    return;
                }
                var started = await Task.Run(() => PlatformLauncher.TryStartPlatform(arch, out _));
                if (!started)
                {
                    StatusText.Text = T("Platform_StartFailed");
                    return;
                }
                var connected = false;
                if (info is not null)
                {
                    for (var i = 0; i < 40 && !connected; i++)
                    {
                        await Task.Delay(250);
                        connected = PlatformLauncher.HasControlWindow(info.ProcessId);
                    }
                    StudioLog.Info($"platform launch arch={arch} connected={connected}");
                    StatusText.Text = connected
                        ? F("Platform_ConnectedFormat", info.ExeName)
                        : F("Platform_StartedNotConnectedFormat", info.ExeName);
                    if (connected)
                        RefreshWhyNot(info);
                    if (connected)
                        _ = RunTraceAsync();
                }
                else
                {
                    StatusText.Text = F("Platform_StartingFormat", arch);
                }
            }
            else
            {
                StatusText.Text = F("Platform_StoppingFormat", arch);
                StudioLog.Info($"platform toggle OFF arch={arch} pid={info?.ProcessId}");
                var requested = await Task.Run(() => PlatformLauncher.TryStopPlatform(arch, out _));
                if (!requested)
                {
                    StatusText.Text = T("Platform_StopFailed");
                    return;
                }
                for (var i = 0; i < 40 && PlatformLauncher.IsPlatformRunning(arch); i++)
                    await Task.Delay(250);
                StatusText.Text = T("Platform_Stopped");
                StudioLog.Info($"platform stop arch={arch} running={PlatformLauncher.IsPlatformRunning(arch)}");
                if (info is not null)
                    RefreshWhyNot(info);
            }
        }
        finally
        {
            _platformBusy = false;
            PlatformToggleButton.IsEnabled = true;
            RefreshPlatformToggle();
        }
    }

    // После захвата карточка трассы — сразу под карточкой элемента и список
    // прокручивается в видимую область: результат захвата должен быть виден
    // без ручного поиска по инспектору.
    private void ScrollToTraceCard()
    {
        try
        {
            // ScrollToElement в WinUI3 нет: позиция карточки в координатах
            // содержимого ScrollViewer через TransformToVisual + ChangeView.
            var pos = TraceCard.TransformToVisual(InspectorScroll)
                .TransformPoint(new Windows.Foundation.Point(0, 0));
            if (double.IsFinite(pos.Y))
                InspectorScroll.ChangeView(null, pos.Y, null);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("scroll to trace card failed: " + ex.Message);
        }
    }

    private void WhyAction_Click(object sender, RoutedEventArgs e)
    {
        if (_whyAction == "enableFull")
        {
            if (ProcessStateQuery.TryEnableFullForExe(_whyExe, out var error))
            {
                var message = F("Why_EnabledFullRestartFormat", _whyExe);
                StatusText.Text = message;
                WhyText.Text = message;
                _whyAction = "";
                WhyActionButton.Visibility = Visibility.Collapsed;
                StudioLog.Info($"WhyNot: AttachList Full enabled for {_whyExe} (restart app required)");
            }
            else
            {
                StatusText.Text = F("Why_EnableFullFailedFormat", _whyExe, error);
                StudioLog.Info($"WhyNot: AttachList write failed for {_whyExe}: {error}");
            }
        }
        else if (_whyAction == "showConflict")
        {
            var patchId = _processState?.ConflictPatchId ?? "";
            LibraryPivot.SelectedIndex = 0;
            var local = LocalPatches.FirstOrDefault(p =>
                string.Equals(p.Id, patchId, StringComparison.OrdinalIgnoreCase));
            if (local is not null)
                LocalList.SelectedItem = local;
            StatusText.Text = F("Why_ConflictShownFormat", patchId);
            StudioLog.Info($"WhyNot: show conflicting patch '{patchId}'");
        }
    }

    private void ResetInspector()
    {
        ClearElementCard();
        ApplyRuleButton.IsEnabled = false;
        SaveEnableButton.IsEnabled = _doc is not null && _doc.Rules.Count > 0;
        SaveTopButton.IsEnabled = SaveEnableButton.IsEnabled;
        _whyQuerySerial++;
        _processState = null;
        _whyAction = "";
        WhyText.Visibility = Visibility.Collapsed;
        WhyActionButton.Visibility = Visibility.Collapsed;
        PatchSummaryText.Text = _doc is null ? T("Inspector_Empty") : "";
        UpdateTempButtons();
    }

    private void UpdatePatchSummaryText()
    {
        if (_doc is null)
        {
            if (_selected is null)
                PatchSummaryText.Text = T("Inspector_Empty");
            return;
        }
        var scope = _doc.Scope == "all" ? T("Inspector_AllProcesses") : (_doc.Process?.Exe ?? "");
        var state = _doc.Rules.Any(r => r.Verified) ? T("Inspector_Verified") : T("Inspector_Unverified");
        PatchSummaryText.Text = F("Inspector_PatchSummaryFormat", _doc.Id, _doc.Rules.Count, scope, state);
        UpdateScopeWords();
    }

    // Объяснение области действия словами (этап 3): документ, иначе тоггл.
    private void UpdateScopeWords()
    {
        if (_doc is not null && _doc.Scope == "all")
        {
            ScopeHintText.Text = T("Scope_AllWords");
        }
        else if (_doc is not null && _doc.Process is not null && !string.IsNullOrEmpty(_doc.Process.Exe))
        {
            ScopeHintText.Text = F("Scope_ProcessWordsFormat", _doc.Process.Exe, PatchPaths.Arch);
        }
        else
        {
            ScopeHintText.Text = AllProcessesToggle.IsOn
                ? T("Scope_AllWords")
                : T("Inspector_ScopeHint");
        }
    }

    // ── Inspector ────────────────────────────────────────────────────────────
    private static bool TryParseMask(string? text, out uint value, out string normalized)
    {
        value = 0;
        normalized = "";
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            s = s[2..];
        if (!uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
            return false;
        normalized = "0x" + value.ToString("X8", CultureInfo.InvariantCulture);
        return true;
    }

    private static string? SelectedText(ComboBox combo) => combo.SelectedItem as string;

    private static void SelectText(ComboBox combo, string? value)
    {
        if (combo.ItemsSource is not IEnumerable<string> items)
        {
            combo.SelectedIndex = -1;
            return;
        }
        var index = 0;
        foreach (var item in items)
        {
            if (string.Equals(item, value, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = index;
                return;
            }
            ++index;
        }
        combo.SelectedIndex = combo.Items.Count > 0 ? 0 : -1;
    }

    private void LoadInspector(WindowElement info)
    {
        if (_doc is null)
            return;
        _loadingInspector = true;
        try
        {
            var style = info.Style;
            var parentClass = !string.IsNullOrEmpty(info.ParentClassName)
                ? info.ParentClassName
                : _selectedNode?.Parent?.ClassName ?? "";
            var rule = _doc.Rules.FirstOrDefault(r => RuleMatches(r, info, parentClass, style));

            if (rule is not null)
            {
                SelectRole(rule.Classify.Role);
                SelectKind(rule.Classify.Kind);
                ParentClassBox.Text = rule.Match.ParentClass ?? "";
                StyleMaskBox.Text = rule.Match.StyleMask ?? "";
                AllProcessesToggle.IsOn = _doc.Scope == "all";
                SetTraceFromRule(rule);
            }
            else
            {
                // Align defaults with platform fallback:
                // WS_CHILD -> Control/Unknown (WinEvent Unknown => Root_Attach),
                // popup -> Popup/Unknown, top-level -> Root/NativeTopLevelRoot.
                var isChild = (style & NativeMethods.WS_CHILD) != 0;
                var isRoot = info.Hwnd == info.RootOwnerHwnd && !info.IsPopup && !isChild;
                SelectRole(isChild ? "Control" : info.IsPopup ? "Popup" : isRoot ? "Root" : "Control");
                SelectKind(isRoot ? "NativeTopLevelRoot" : "Unknown");
                ParentClassBox.Text = "";
                StyleMaskBox.Text = "";
                AllProcessesToggle.IsOn = _doc.Scope == "all";
                TraceEvents.Clear();
                TraceStatusText.Text = T("Trace_StatusInitial");
            }
        }
        finally
        {
            _loadingInspector = false;
        }
        UpdateTracePreview();
        ApplyRuleButton.IsEnabled = true;
        StudioLog.Info($"inspector: class={info.ClassName} kind={SelectedKind()} role={SelectedRole()} " +
                       $"traceEvents={TraceEvents.Count} " +
                       $"children={(NativeMethods.IsWindow(info.Hwnd) ? WindowProbe.HasChildWindows(info.Hwnd) : false)}");
    }

    private void SetTraceFromRule(GlassPatchRule rule)
    {
        TraceEvents.Clear();
        foreach (var hook in rule.Sessions.AllHooks())
        {
            var isFill = GlassPatchCatalog.IsFill(hook.Api);
            var mode = isFill ? (hook.Mode ?? "black") : null;
            var vm = new TraceEventViewModel
            {
                Api = hook.Api,
                Caller = hook.Caller.Module,
                Count = 0,
                Sample = "saved rule",
                Mode = mode,
                AlphaText = !isFill,
                Supported = GlassPatchCatalog.FindHook(hook.Api) is not null,
                Selected = true,
            };
            vm.LoadConditions(hook.Conditions);
            vm.Edited = UpdateTracePreview;
            TraceEvents.Add(vm);
        }
        TraceStatusText.Text = TraceEvents.Count == 0 ? T("Trace_StatusInitial") : T("Trace_HooksFromRule");
    }

    private GlassPatchSessions BuildHooksFromTrace(out string error)
    {
        error = "";
        var sessions = new GlassPatchSessions();
        var mode = SelectedText(TraceModeCombo) ?? "black";
        foreach (var ev in TraceEvents)
        {
            if (ev.IsSessionHeader)
                continue;
            // Без настоящего вызывателя в правило строке делать нечего
            // (v2: модуль не разрезолвился — Caller пуст/«?»); чекбокс и так
            // отключён, это страховочный барьер.
            if (!ev.Selected || !ev.CanSelect || string.IsNullOrEmpty(ev.Caller) || ev.Caller == "?")
                continue;
            var spec = GlassPatchCatalog.FindHook(ev.Api);
            if (spec is null)
            {
                error = "API is not in the hook catalog: " + ev.Api;
                return new GlassPatchSessions();
            }
            if (!GlassPatchCodec.IsValidModule(ev.Caller))
            {
                error = "Caller module is invalid: " + ev.Caller;
                return new GlassPatchSessions();
            }
            var isFill = spec.Kind == "fill";
            var hookMode = isFill ? (ev.Mode ?? mode) : null;
            var conditions = !isFill ? ev.BuildConditions() : null;
            var target = spec.DefaultSession switch
            {
                "paint" => sessions.Paint,
                "postpaint" => sessions.PostPaint,
                "compatdc" => sessions.CompatDC,
                _ => sessions.GetDC,
            };
            var existing = target.FirstOrDefault(h => h.Api == spec.Api && h.Caller.Module == ev.Caller);
            if (existing is not null)
            {
                if (!isFill && conditions is not null && existing.Conditions is null)
                    existing.Conditions = conditions;
                continue;
            }
            target.Add(new GlassPatchHook
            {
                Api = spec.Api,
                Mode = hookMode,
                Conditions = conditions,
                Caller = new GlassPatchCaller { Module = ev.Caller, Match = "direct" },
            });
        }
        return sessions;
    }

    private void UpdateTracePreview()
    {
        if (_loadingInspector)
            return;
        var sessions = BuildHooksFromTrace(out var error);
        if (!string.IsNullOrEmpty(error))
        {
            HooksPreviewText.Text = F("Inspector_HooksErrorFormat", error);
            return;
        }
        var selected = TraceEvents.Where(e => e.Selected && e.Supported).ToList();
        if (selected.Count == 0)
        {
            HooksPreviewText.Text = T("Inspector_HooksNone");
            return;
        }
        HooksPreviewText.Text = T("Inspector_HooksPrefixManual") + "\n" + string.Join("\n",
            sessions.AllHooks().Select(h => h.Mode is null
                ? $"{h.Api} ← {h.Caller.Module}"
                : $"{h.Api} [{h.Mode}] ← {h.Caller.Module}"));
    }

    private void Trace_Click(object sender, RoutedEventArgs e) => _ = RunTraceAsync();

    // Низкоуровневый хук мыши запрещён документированным параметром
    // HKCU\Control Panel\Desktop\LowLevelHooksTimeout: при значении 1
    // Windows не успевает вызвать колбэк LL-хука (таймаут 1 мс) и сбрасывает
    // хук — прицеливание невозможно. Карточка зонда при этом заменяется
    // панелью с объяснением и кнопкой разрешения (ставит 1000).
    private bool IsMouseHookProhibited()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", writable: false);
            return key?.GetValue("LowLevelHooksTimeout") is int v && v <= 1;
        }
        catch (Exception ex)
        {
            StudioLog.Warn("low-level hooks timeout read failed: " + ex.Message);
            return false;
        }
    }

    private void RefreshHookBlockedState()
    {
        var blocked = IsMouseHookProhibited();
        ProbeManageContent.Visibility = blocked ? Visibility.Collapsed : Visibility.Visible;
        HookBlockedPanel.Visibility = blocked ? Visibility.Visible : Visibility.Collapsed;
        if (blocked)
            StudioLog.Warn("probe card blocked: LowLevelHooksTimeout=1 prohibits the mouse hook");
    }

    private void AllowHooks_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", writable: true);
            key?.SetValue("LowLevelHooksTimeout", 1000, RegistryValueKind.DWord);
            StudioLog.Info("low-level mouse hook allowed: LowLevelHooksTimeout=1000");
        }
        catch (Exception ex)
        {
            StudioLog.Warn("allow low-level hooks failed: " + ex.Message);
        }
        RefreshHookBlockedState();
    }

    private void AutoProbe_Toggled(object sender, RoutedEventArgs e)
    {
        _autoProbe = AutoProbeToggle.IsOn;
        StudioAutoProbe.Save(_autoProbe);
        // Манипуляции физическим курсором при захвате цели (увод за
        // пределы элемента) — только в авто-режиме: в ручном студия
        // курсор не трогает, трасса собирается кнопкой.
        if (_probe is not null)
            _probe.MoveCursorAwayOnLock = _autoProbe;
        // При включённой авто-трассировке ручная кнопка не нужна: трасса
        // собирается автоматически при захвате цели.
        TraceButton.IsEnabled = !_autoProbe && !_traceAnalysisRunning;
        StudioLog.Info($"auto probe {(_autoProbe ? "on" : "off")}");
    }

    private void UnloadProbe_Toggled(object sender, RoutedEventArgs e)
    {
        _unloadProbeAfterTrace = UnloadProbeToggle.IsOn;
        _traceClient.UnloadAfterTrace = _unloadProbeAfterTrace;
        StudioProbeUnload.Save(_unloadProbeAfterTrace);
        StudioLog.Info($"unload probe after trace {(_unloadProbeAfterTrace ? "on" : "off")}");
    }

    private void ActivateWindow_Toggled(object sender, RoutedEventArgs e)
    {
        _activateWindowBeforeTrace = ActivateWindowToggle.IsOn;
        ActivateWindowDwellBox.IsEnabled = _activateWindowBeforeTrace;
        StudioActivateWindow.Save(_activateWindowBeforeTrace, _activateWindowDwellMs);
        if (_probe is not null)
            _probe.ActivateWindowOnDwell = _activateWindowBeforeTrace;
        StudioLog.Info($"activate window before trace {(_activateWindowBeforeTrace ? "on" : "off")} dwellMs={_activateWindowDwellMs}");
    }

    private void ActivateWindowDwell_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncingActivateWindow || double.IsNaN(args.NewValue))
            return;
        _activateWindowDwellMs = (int)Math.Clamp(Math.Round(args.NewValue), 0, 10000);
        StudioActivateWindow.Save(_activateWindowBeforeTrace, _activateWindowDwellMs);
        if (_probe is not null)
            _probe.ActivateWindowDwellMs = _activateWindowDwellMs;
        StudioLog.Info($"activate window dwellMs={_activateWindowDwellMs}");
    }

    private bool ShowTraceAnalysisOverlay()
    {
        if (_traceAnalysisOverlayDepth++ > 0)
            return false;
        TraceAnalysisProgressText.Text = T("Trace_AnalysisRunning");
        TraceAnalysisProgressBar.Value = 0;
        TraceAnalysisProgressRing.IsActive = true;
        TraceAnalysisOverlay.Visibility = Visibility.Visible;
        return true;
    }

    private void SetTraceAnalysisProgress(double value) =>
        TraceAnalysisProgressBar.Value = Math.Clamp(value, 0, 100);

    private void HideTraceAnalysisOverlay()
    {
        if (_traceAnalysisOverlayDepth == 0 || --_traceAnalysisOverlayDepth > 0)
            return;
        TraceAnalysisProgressRing.IsActive = false;
        TraceAnalysisOverlay.Visibility = Visibility.Collapsed;
    }

    // Фоновая остановка зонда могла найти в кольце запись, дописанную
    // после снапшота. Клиент публикует исправленный анализ только для
    // актуального поколения; здесь перестраиваем ту же трассу с
    // исправленными данными на UI-потоке.
    private void OnProbeTraceCorrected(long generation, TraceAnalysisResult corrected)
    {
        if (generation != _activeProbeGeneration)
            return;
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (generation != _activeProbeGeneration)
                return;
            try
            {
                await RefreshTraceLog(corrected.Raw, activateStudioBeforeAnalysis: true);
            }
            catch (Exception ex)
            {
                App.LogCrash("MainWindow.OnProbeTraceCorrected", ex);
            }
        });
    }

    // Этап 3: отпускание прицела = захват + трасса (ProbeService Locked).
    private async Task RunTraceAsync()
    {
        if (_traceAnalysisRunning)
            return;
        if (_selected is null || !NativeMethods.IsWindow(_selected.Hwnd))
        {
            TraceStatusText.Text = T("Status_NeedLocked");
            return;
        }
        var info = _selected;
        _traceAnalysisRunning = true;
        TraceButton.IsEnabled = false;
        TraceStatusText.Text = T("Trace_StatusRunning");
        if (ShowTraceAnalysisOverlay())
            SetTraceAnalysisProgress(5);
        StudioLog.Info($"trace requested pid={info.ProcessId} hwnd=0x{info.Hwnd.ToInt64():X} class={info.ClassName}");
        try
        {
            // Let the shroud and spinner render before native injection/stop.
            await Task.Yield();
            var progress = new Progress<double>(value =>
                SetTraceAnalysisProgress(10 + Math.Clamp(value, 0, 1) * 60));
            IReadOnlyList<TraceRawEntry> raw;
            IReadOnlyList<TraceEventInfo> events;
            // Платформа в процессе: трасса идёт только через PaintTrace (сессия).
            // Probe поверх неё не ставим: у Probe и GlassCore отдельные копии
            // Detours, и снятие не в обратном порядке восстанавливает чужие байты
            // (две копии Detours в цепочке портят вызовы, дамп 86976).
            // Признак платформы — только control-окно: GlassCore.dll после
            // probe-инжекта остаётся загруженной в процессе, но Engine не
            // запущен, и повторный зонд на неё безопасен (ApiProbe::Start
            // идемпотентен).
            var platformPresent = PlatformLauncher.HasControlWindow(info.ProcessId);
            StudioLog.Info($"trace branch={(platformPresent ? "session" : "probe")} pid={info.ProcessId}");
            ActivateTargetWindowBeforeTrace(info);
            if (platformPresent)
            {
                var sessionResult = await RunSessionTraceAsync(info, progress, _traceStimulusMode);
                if (sessionResult is null || sessionResult.Events.Count == 0)
                {
                    TraceStatusText.Text = FormatTraceEmptyReason();
                    StudioLog.Warn("session trace empty; keeping previous trace list, Probe not injected (platform present)");
                    return;
                }
                events = sessionResult.Events;
                raw = sessionResult.Raw;
            }
            else
            {
                _activeProbeGeneration = -1;
                var result = await _traceClient.TraceAsync(info.ProcessId, info.ProcessArch, info.Hwnd, 3000,
                    CheckedApiFilterIds(), progress: progress, stimulus: _traceStimulusMode);
                if (!result.Ok)
                {
                    TraceStatusText.Text = F("Trace_StatusErrorFormat", result.Error);
                    StudioLog.Warn("trace failed: " + result.Error);
                    return;
                }
                events = result.Events;
                raw = result.Raw ?? Array.Empty<TraceRawEntry>();
                // Фоновая остановка зонда ещё идёт: если её пост-проверка
                // найдёт дописанную запись, клиент пришлёт исправление
                // именно для этого поколения.
                _activeProbeGeneration = _traceClient.CurrentTraceGeneration;
            }

            // RefreshTraceLog builds the plain projection on a worker and only
            // then applies it to XAML on this UI continuation.
            _currentTraceTargetPid = info.ProcessId;
            _currentTraceTargetHwnd = info.Hwnd.ToInt64();
            _currentTraceTargetClass = info.ClassName;
            SetTraceAnalysisProgress(78);
            await RefreshTraceLog(raw, activateStudioBeforeAnalysis: !platformPresent);
            SetTraceAnalysisProgress(96);
            // Конструктор патчей не заполняется автоматически: собранная
            // трасса кладётся только в нижний «Снимок трассы». Хуки в
            // конструктор попадают из сохранённого правила (SetTraceFromRule).
            StudioLog.Info($"trace log projection: raw={raw.Count} rows={TraceThreads.Sum(thread => GetVisibleTraceRows(thread).Count)} threads={TraceThreads.Count}");
            TraceStatusText.Text = F("Trace_StatusFoundFormat", events.Count);
            StudioLog.Info($"trace result: events={events.Count} " +
                           string.Join("; ", events.Select(x => $"{x.Api}<-{x.Caller} x{x.Count}")));
            SetTraceAnalysisProgress(100);
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.RunTraceAsync", ex);
            StudioLog.Warn("trace failed: " + ex);
            TraceStatusText.Text = F("Trace_StatusErrorFormat", ex.Message);
        }
        finally
        {
            HideTraceAnalysisOverlay();
            TraceButton.IsEnabled = !_autoProbe;
            _traceAnalysisRunning = false;
        }
    }

    private List<TraceEventViewModel> _allTraceEvents = [];
    private string? _traceApiFilter;
    private int[]? _lastTraceDbg;
    private TraceLogTimeAnchor? _traceLogTimeAnchor;

    private string? _traceRoleFilter; // "text" | "background" | null

    // Список трассы — зеркало стадий платформы: заголовок paint-сессии
    // (Dispatcher: BeginPaint/GetDC), под ним группы API этой сессии
    // (включённые хуки), каждая строка — обработчик с ролью (текст/фон),
    // вызывающим модулем и образцом первого вызова (rect/цвет/part/state).
    // Видимая проекция _allTraceEvents по фильтрам API и роли; заголовок
    // сессии показывается только если под ним есть видимые строки.
    private void RebuildTraceView()
    {
        if (_allTraceEvents.Count == 0)
            return;
        TraceEvents.Clear();
        TraceEventViewModel? pendingHeader = null;
        var headerShown = false;
        foreach (var vm in _allTraceEvents)
        {
            if (vm.IsSessionHeader)
            {
                pendingHeader = vm;
                headerShown = false;
                continue;
            }
            var role = vm.IsBackground ? "background" : "text";
            var visible = (_traceApiFilter is null || vm.Api == _traceApiFilter) &&
                          (_traceRoleFilter is null || role == _traceRoleFilter);
            if (!visible)
                continue;
            if (pendingHeader is not null && !headerShown)
            {
                TraceEvents.Add(pendingHeader);
                headerShown = true;
            }
            TraceEvents.Add(vm);
        }
        UpdateTracePreview();
    }

    private void TraceApiFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_allTraceEvents.Count == 0)
            return;
        var selected = TraceApiFilterCombo.SelectedItem as string;
        _traceApiFilter = selected is null || selected == T("Trace_FilterAllApis") ? null : selected;
        RebuildTraceView();
    }

    // Фильтр по роли: только текст / только фон / все (зеркало ролей хуков).
    private void TraceRoleFilter_Checked(object sender, RoutedEventArgs e)
    {
        if (_allTraceEvents.Count == 0)
            return;
        _traceRoleFilter = TraceRoleTextRadio.IsChecked == true ? "text"
            : TraceRoleBackgroundRadio.IsChecked == true ? "background" : null;
        RebuildTraceView();
    }


    // Шестерёнка строки: диалог редактирования перехвата (D10) в стиле
    // GlassSettings (ContentDialog). Режим фона / alphaText — здесь;
    // условия по флагам и заливке остаются в строке (inline-редактор).
    private async void TraceHookEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TraceEventViewModel vm } || vm.IsSessionHeader)
            return;
        await ShowHookEditDialogAsync(vm);
    }

    // Клик по строке: подсветка rect первого вызова группы (этап 3).
    private void TraceRect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TraceEventViewModel vm } || !vm.HasRect || _selected is null)
            return;
        var hwnd = _selected.Hwnd;
        var tl = new NativeMethods.POINT { X = vm.RectLeft!.Value, Y = vm.RectTop!.Value };
        var br = new NativeMethods.POINT { X = vm.RectRight!.Value, Y = vm.RectBottom!.Value };
        if (!NativeMethods.ClientToScreen(hwnd, ref tl) || !NativeMethods.ClientToScreen(hwnd, ref br))
            return;
        _probe.SetRectHighlight(new NativeMethods.RECT
        {
            Left = tl.X, Top = tl.Y, Right = br.X, Bottom = br.Y,
        });
    }

    // Объяснение пустой трассы по счётчикам причин (этап 1): главный
    // отбрасывающий счётчик важнее общего текста; при записанных событиях
    // и нуле BeginPaint окно просто не перерисовалось за время ожидания.
    private string FormatTraceEmptyReason()
    {
        var dbg = _lastTraceDbg ?? _sessionPreview?.TraceDbgValues;
        if (dbg is null || dbg.Length < 8)
            return T("Trace_StatusSessionEmpty");
        var reasons = new (int Index, string Key)[]
        {
            (1, "Trace_ReasonDisabled"), (2, "Trace_ReasonHwnd"), (3, "Trace_ReasonThread"),
            (4, "Trace_ReasonDcOwner"), (5, "Trace_ReasonReentry"),
        };
        var best = "";
        var bestCount = 0;
        foreach (var (index, key) in reasons)
        {
            if (dbg[index] > bestCount)
            {
                bestCount = dbg[index];
                best = T(key);
            }
        }
        if (bestCount > 0)
            return T("Trace_StatusSessionEmpty") + " " + best;
        if (dbg[0] == 0 && dbg[6] == 0 && dbg[7] == 0)
            return T("Trace_StatusSessionEmpty") + " " + T("Trace_ReasonNoRepaint");
        return T("Trace_StatusSessionEmpty");
    }

    // Сессионная трасса через PaintTrace: цель в секцию, старт, перерисовка,
    // пауза на запись кольца, стоп. Возвращает null при отказе сессии.
    private async Task<TraceAnalysisResult?> RunSessionTraceAsync(WindowElement info, IProgress<double>? progress = null,
        TraceStimulusMode stimulus = TraceStimulusMode.Default)
    {
        // Сессионная трасса заменяет пробную на экране: фоновое исправление
        // пробного снапшота больше не должно перестраивать дерево.
        _activeProbeGeneration = -1;
        PatchSessionClient? session = null;
        var ownSession = false;
        var mouseBlocked = false;
        if (_sessionPreview is not null && _sessionPreview.TargetPid == info.ProcessId)
        {
            session = _sessionPreview;
        }
        else
        {
            try
            {
                session = new PatchSessionClient(info.ProcessId);
                ownSession = true;
            }
            catch (Exception ex)
            {
                StudioLog.Warn("session trace: client failed: " + ex.Message);
                return null;
            }
        }
        try
        {
            session.SetTraceTarget(info.Hwnd);
            session.ResetTraceDbg();
            // Блокировка движения — на время активации зонда (StartTrace) и
            // сбора при любом режиме: физический курсор уже уведён в LockAt,
            // движение не должно завести цель в hover/скролл-состояние посреди
            // трассы. Снимается после окна сбора (finally — при сбоях старта).
            _probe.SetMouseMoveBlocked(true);
            mouseBlocked = true;
            StudioLog.Info($"session trace: client ready pid={info.ProcessId}, starting");
            progress?.Report(0.05);
            var (traceStarted, traceError) = await session.StartTraceAsync();
            StudioLog.Info($"session trace: start returned ok={traceStarted} error=\"{traceError}\"");
            if (!traceStarted)
            {
                StudioLog.Warn("session trace start failed: " + traceError);
                return null;
            }
            progress?.Report(0.20);
            IntPtr hoverHit = IntPtr.Zero;
            TraceStimulus.ScrollState? scrollSave = null;
            if (stimulus == TraceStimulusMode.Hover)
            {
                // Settle как на probe-пути: дать уже идущей hover-
                // анимации завершиться и сбросить кольцо, чтобы её
                // закрыватели CompatDC не попали в голову трассы без
                // открывателей.
                var settleStart = Environment.TickCount64;
                await TraceStimulus.WaitForQuietAsync(() => session!.TraceCountRaw,
                    TraceStimulus.HoverSettleQuietMs, TraceStimulus.HoverSettleTimeoutMs);
                session.SetTraceEnabled(false);
                session.ResetTraceRing();
                session.ResetTraceDbg();
                session.SetTraceEnabled(true);
                StudioLog.Info($"session trace stimulus=hover settleMs={Environment.TickCount64 - settleStart}");
            }
            var stimulusStart = Environment.TickCount64;
            switch (stimulus)
            {
                case TraceStimulusMode.Hover:
                    hoverHit = TraceStimulus.SendHover(info.Hwnd);
                    await Task.Delay(150);
                    TraceStimulus.MoveHoverWithin(info.Hwnd, hoverHit);
                    StudioLog.Info($"session trace stimulus=hover hit=0x{hoverHit.ToInt64():X}");
                    break;
                case TraceStimulusMode.Select:
                    hoverHit = TraceStimulus.SendSelect(info.Hwnd);
                    StudioLog.Info($"session trace stimulus=select hit=0x{hoverHit.ToInt64():X}");
                    break;
                case TraceStimulusMode.Scroll:
                    scrollSave = TraceStimulus.SendScroll(info.Hwnd);
                    StudioLog.Info($"session trace stimulus=scroll saved={(scrollSave is null ? "none" : $"owner=0x{scrollSave.Owner.ToInt64():X} vert={scrollSave.VertPos} horz={scrollSave.HorzPos}")}");
                    break;
                default:
                    WindowProbe.Repaint(info.Hwnd);
                    var root = NativeMethods.GetAncestor(info.Hwnd, NativeMethods.GA_ROOT);
                    if (root != IntPtr.Zero && root != info.Hwnd)
                        WindowProbe.Repaint(root);
                    break;
            }
            // Фиксированная пауза пропускала медленный paint: ждём первую
            // запись кольца (до 2.5 с), затем короткий хвост на докраску.
            // Hover: хвост — не фикс, а ожидание конца анимации элемента
            // (минимум HoverMinimumMs от стимула и HoverQuietMs тишины
            // кольца), иначе запись оборвётся посреди fade-анимации и
            // оставит открыватели CompatDC без закрывателей.
            for (var waited = 0; waited < 2500 && session.TraceCountRaw <= 0; waited += 50)
                await Task.Delay(50);
            if (stimulus == TraceStimulusMode.Hover)
            {
                await TraceStimulus.WaitForQuietAsync(() => session!.TraceCountRaw,
                    TraceStimulus.HoverQuietMs, 6000,
                    startTick64: stimulusStart, minimumElapsedMs: TraceStimulus.HoverMinimumMs);
            }
            else
            {
                await Task.Delay(300);
            }
            progress?.Report(0.35);
            StudioLog.Info($"session trace: before stop count={session.TraceCountRaw} " +
                           $"head={session.TraceHeadRaw} enabled={session.TraceEnabledRaw}");

            // Capture first, then issue the platform stop command. A detour
            // may still be finishing a record, so verify the ring metadata
            // after stop and recapture if it changed during the first copy.
            session.SetTraceEnabled(false);
            if (mouseBlocked)
            {
                _probe.SetMouseMoveBlocked(false);
                mouseBlocked = false;
            }
            var snapshot = await Task.Run(() => session!.CaptureTraceSnapshot());
            // Восстановление состояния цели после синтетического стимула:
            // запись уже выключена, восстановительные перерисовки в трассу
            // не попадают.
            if (stimulus == TraceStimulusMode.Hover && hoverHit != IntPtr.Zero)
                await Task.Run(() => TraceStimulus.RestoreHover(hoverHit));
            else if (stimulus == TraceStimulusMode.Select && hoverHit != IntPtr.Zero)
                await Task.Run(() => TraceStimulus.RestoreSelect(hoverHit));
            else if (stimulus == TraceStimulusMode.Scroll && scrollSave is not null)
                await Task.Run(() => TraceStimulus.RestoreScroll(scrollSave));
            progress?.Report(0.40);
            var (traceStopped, traceStopError) = await session.StopTraceWithResultAsync();
            progress?.Report(0.55);
            if (!traceStopped)
                StudioLog.Warn($"session trace: stop failed: {traceStopError}; reading the retained ring for diagnostics");
            if (snapshot.Head != snapshot.Total ||
                snapshot.Head != session.TraceHeadRaw || snapshot.Total != session.TraceCountRaw)
                snapshot = await Task.Run(() => session!.CaptureTraceSnapshot());
            progress?.Report(0.65);
            StudioLog.Info("session trace: stopped, analyzing snapshot");
            var analysis = await Task.Run(() => session!.AnalyzeTraceSnapshot(info.ProcessId, snapshot));
            _lastTraceDbg = analysis.DebugValues;
            progress?.Report(0.90);
            StudioLog.Info($"session trace: after read count={session.TraceCountRaw} " +
                           $"head={session.TraceHeadRaw} raw={analysis.Raw.Count} " +
                           $"dbg=[{string.Join(",", _lastTraceDbg)}]");
            return analysis;
        }
        finally
        {
            if (mouseBlocked)
                _probe.SetMouseMoveBlocked(false);
            if (ownSession)
                session?.Dispose();
        }
    }

    // Зеркало GlassShared::GlassPatchWindowMatches (этап 3): класс exact/prefix,
    // родитель, popup (info.IsPopup считается тем же правилом, что нативно),
    // styleMask. Нормализация класса остаётся платформенной (её в студии нет).
    private static bool RuleMatches(GlassPatchRule rule, WindowElement info, string parentClass, uint style)
    {
        var classOk = string.Equals(rule.Match.Class, info.ClassName, StringComparison.OrdinalIgnoreCase);
        if (!classOk)
            return false;
        if (!string.IsNullOrEmpty(rule.Match.ParentClass) &&
            !string.Equals(rule.Match.ParentClass, parentClass, StringComparison.OrdinalIgnoreCase))
            return false;
        if (rule.Match.Popup is { } popup && popup != info.IsPopup)
            return false;
        if (!string.IsNullOrEmpty(rule.Match.StyleMask))
        {
            if (!TryParseMask(rule.Match.StyleMask, out var mask, out _) || (style & mask) != mask)
                return false;
        }
        return true;
    }

    private void InspectorField_Changed(object sender, RoutedEventArgs e)
    {
        // classification fields only; trace hooks are independent.
        // Тоггл области действия сразу перерисовывает объяснение словами.
        UpdateScopeWords();
    }

    private void InspectorField_Changed(object sender, SelectionChangedEventArgs e)
    {
    }

    private void KindCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loadingInspector)
            StudioLog.Info("kind selected: " + SelectedKind());
    }

    private void InspectorText_Changed(object sender, TextChangedEventArgs e)
    {
    }

    private bool _traceStimulusWide = true;

    // Комбобокс пути и кнопка трассы — в одной строке, пока хватает ширины
    // (минимумы контролов + отступ); уже — в две строки во всю ширину.
    private void TraceStimulusRow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var wide = e.NewSize.Width >= TraceStimulusCombo.MinWidth + TraceButton.MinWidth + 8;
        if (wide == _traceStimulusWide)
            return;
        _traceStimulusWide = wide;
        if (wide)
        {
            Grid.SetRow(TraceStimulusCombo, 0);
            Grid.SetColumn(TraceStimulusCombo, 0);
            Grid.SetColumnSpan(TraceStimulusCombo, 1);
            Grid.SetRow(TraceButton, 0);
            Grid.SetColumn(TraceButton, 1);
            Grid.SetColumnSpan(TraceButton, 1);
            TraceButton.Margin = new Thickness(8, 0, 0, 6);
        }
        else
        {
            Grid.SetRow(TraceStimulusCombo, 0);
            Grid.SetColumn(TraceStimulusCombo, 0);
            Grid.SetColumnSpan(TraceStimulusCombo, 2);
            Grid.SetRow(TraceButton, 1);
            Grid.SetColumn(TraceButton, 0);
            Grid.SetColumnSpan(TraceButton, 2);
            TraceButton.Margin = new Thickness(0, 6, 0, 6);
        }
    }

    private void TraceStimulus_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TraceStimulusCombo.SelectedIndex < 0)
            return;
        _traceStimulusMode = (TraceStimulusMode)TraceStimulusCombo.SelectedIndex;
        if (_probe is not null)
            _probe.MoveCursorAwayOnLock = _autoProbe;
        StudioLog.Info($"trace stimulus mode={_traceStimulusMode}");
    }

    private void TraceMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingInspector)
            return;
        UpdateTracePreview();
    }

    // Служебные вызовы paint-цикла: ничего не рисуют, в вердикт «Авто» не входят.
    private static bool IsServiceApi(string api) => api switch
    {
        "user32!BeginPaint" or "user32!EndPaint" or "user32!GetDC" or
        "user32!ReleaseDC" or "gdi32!SetBkColor" => true,
        _ => false,
    };

    // Блиты готового bitmap: признак рисования в буфер мимо темы.
    private static bool IsBlitApi(string api) => api switch
    {
        "gdi32!BitBlt" or "gdi32!StretchBlt" or "gdi32!StretchDIBits" or
        "gdi32!TransparentBlt" or "msimg32!AlphaBlend" => true,
        _ => false,
    };

    // Имя GlassControlKind для статус-текстов исхода предпросмотра
    // (значения — GlassShared/include/GlassControlKind.h).
    private static string PreviewKindName(int kind) => kind switch
    {
        1 => "Button", 2 => "WinForms_Button", 3 => "Static", 4 => "ComboLBox",
        5 => "ComboBox", 6 => "Toolbar", 7 => "MonthCal", 8 => "DirectUI",
        9 => "TreeView", 10 => "ListView", 11 => "Rebar", 12 => "TabControl",
        13 => "Header", 14 => "WinForms_ListView", 15 => "WinForms_Window",
        16 => "NetUI", 17 => "NetUiToolWindow", 18 => "InternetExplorer_Server",
        19 => "Edit", 20 => "WinForms_Edit", 21 => "RichEdit20W",
        22 => "WinForms_RichEdit20W", 23 => "RichEdit50W", 24 => "WinForms_RichEdit50W",
        25 => "ScrollBar", 26 => "ListBox", 27 => "WinForms_ListBox",
        28 => "StatusBar", 29 => "ProgressBar", 30 => "DateTimePicker",
        32 => "TrackBar", 33 => "WinForms_Static", 34 => "WinForms_ComboBox",
        35 => "WinForms_DateTimePicker", 36 => "UpDown", 37 => "Root",
        _ => "#" + kind,
    };

    private async void AutoPreview_Click(object sender, RoutedEventArgs e)
    {
        StudioLog.Info("auto preview clicked");
        if (_doc is null || _selected is null)
        {
            StatusText.Text = T("Status_NeedLocked");
            return;
        }
        var info = _selected;
        var role = SelectedRole();
        var kind = SelectedKind();
        if (string.IsNullOrEmpty(role) || string.IsNullOrEmpty(kind))
        {
            StatusText.Text = T("Status_SelectRoleKind");
            return;
        }
        if (kind != "Unknown")
        {
            // «Авто» — только для неклассифицированных элементов: платформа
            // сама классифицирует окно по временному правилу. Известному типу
            // нужно ручное правило с хуками (иначе Auto затёр бы его пустыми).
            StatusText.Text = T("Auto_HintManualKind");
            return;
        }
        uint styleMask = 0;
        var styleText = StyleMaskBox.Text;
        if (!string.IsNullOrWhiteSpace(styleText) && !TryParseMask(styleText, out styleMask, out _))
        {
            StatusText.Text = T("Status_InvalidStyleMask");
            return;
        }
        if (AllProcessesToggle.IsOn)
        {
            _doc.Scope = "all";
            _doc.Process = null;
        }
        else
        {
            _doc.Scope = "process";
            if (_doc.Process is null ||
                !string.Equals(_doc.Process.Exe, info.ExeName, StringComparison.OrdinalIgnoreCase))
                _doc.Process = new GlassPatchProcess { Exe = info.ExeName };
        }
        var parentClass = ParentClassBox.Text.Trim();
        var normalizedMask = string.IsNullOrWhiteSpace(styleText) ? "" : "0x" + styleMask.ToString("X8");
        var existing = _doc.Rules.FindIndex(r =>
            string.Equals(r.Match.Class, info.ClassName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Match.ParentClass ?? "", parentClass, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Match.StyleMask ?? "", normalizedMask, StringComparison.OrdinalIgnoreCase));
        var previousRule = existing >= 0 ? _doc.Rules[existing] : null;
        if (previousRule is not null && previousRule.Sessions.Count > 0)
        {
            var confirm = new ContentDialog
            {
                Title = T("Auto_ConfirmReplaceTitle"),
                Content = T("Auto_ConfirmReplaceText"),
                PrimaryButtonText = T("Auto_ConfirmReplacePrimary"),
                CloseButtonText = T("Dlg_Cancel"),
                XamlRoot = Content.XamlRoot,
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary)
            {
                StatusText.Text = T("Status_AutoManualKept");
                return;
            }
        }
        var rule = new GlassPatchRule
        {
            Match = new GlassPatchMatch
            {
                Class = info.ClassName,
                ParentClass = parentClass.Length == 0 ? null : parentClass,
                StyleMask = normalizedMask.Length == 0 ? null : normalizedMask,
                Popup = previousRule?.Match.Popup,
            },
            Classify = new GlassPatchClassification { Role = role, Kind = kind },
            Sessions = new GlassPatchSessions(),
            Origin = "auto",
            Verified = false,
        };
        CaptureUndo();
        if (existing >= 0)
            _doc.Rules[existing] = rule;
        else
            _doc.Rules.Add(rule);
        if (!GlassPatchCodec.Validate(_doc, out var error))
        {
            if (previousRule is not null)
                _doc.Rules[existing] = previousRule;
            else
                _doc.Rules.Remove(rule);
            _undoSnapshots.Clear();
            UpdateUndoButtons();
            StatusText.Text = F("Status_RuleRejectedFormat", error);
            return;
        }
        // Этап 2: сначала PatchSession (секция студии в целевом процессе, временная
        // классификация по HWND); temp-файл — fallback, если сессии нет.
        PatchSessionClient? session = null;
        var sessionApplied = false;
        var sessionError = "";
        PatchSessionClient.PreviewOutcome? outcome = null;
        try
        {
            var candidate = new PatchSessionClient(info.ProcessId);
            outcome = await candidate.ApplyPreviewAsync(info.Hwnd, _doc);
            var oc = outcome.Value;
            if (oc.Connected)
            {
                session = candidate;
                sessionApplied = true;
            }
            else
            {
                sessionError = oc.RequiresRestart
                    ? T("Status_PreviewRequiresRestart")
                    : string.IsNullOrEmpty(oc.Error) ? T("Status_PreviewNotAttached") : oc.Error;
                candidate.Dispose();
            }
        }
        catch (Exception ex)
        {
            sessionError = ex.Message;
        }
        if (!sessionApplied)
            StudioLog.Warn("PatchSession preview unavailable, temp file fallback: " + sessionError);

        var tempPath = "";
        if (!sessionApplied && !PatchStore.SaveTemp(_doc, out tempPath, out error))
        {
            StatusText.Text = F("Status_SaveFailedFormat", error);
            return;
        }
        if (sessionApplied && session is not null)
        {
            var previous = _sessionPreview;
            _sessionPreview = session;
            previous?.Dispose();
        }
        if (NativeMethods.IsWindow(info.Hwnd))
        {
            WindowProbe.Repaint(info.Hwnd);
            var root = NativeMethods.GetAncestor(info.Hwnd, NativeMethods.GA_ROOT);
            if (root != IntPtr.Zero && root != info.Hwnd)
                WindowProbe.Repaint(root);
        }
        StatusText.Text = sessionApplied && outcome is not null
            ? outcome.Value.PreviewKind != 0
                ? F("Status_PreviewConnectedFormat", PreviewKindName((int)outcome.Value.PreviewKind))
                : T("Status_PreviewConnected")
            : F("Status_AutoPreviewTempOnlyFormat", sessionError, tempPath);
        StudioLog.Info($"auto preview: class={info.ClassName} -> {role}/{kind}, hooks=empty, session={sessionApplied}, temp={tempPath}");
        SaveEnableButton.IsEnabled = true;
        SaveTopButton.IsEnabled = true;
        UpdateTempButtons();
        UpdatePatchSummaryText();
        RefreshLocalLibrary();
        UpdateTempButtons();

        // Auto verdict aid: collect one repaint trace for the previewed HWND and
        // show how many observed call groups have IAT patch support.
        // Трасса вердикта: PaintTrace из PatchSession; Probe — только без платформы.
        if (NativeMethods.IsWindow(info.Hwnd))
        {
            if (ShowTraceAnalysisOverlay())
                SetTraceAnalysisProgress(5);
            try
            {
                IProgress<double> autoProgress = new Progress<double>(value =>
                    SetTraceAnalysisProgress(10 + Math.Clamp(value, 0, 1) * 80));
                IReadOnlyList<TraceEventInfo>? events = null;
                if (sessionApplied && _sessionPreview is not null)
                {
                    var previewSession = _sessionPreview;
                    autoProgress.Report(0.05);
                    var (traceStarted, traceError) = await previewSession.StartTraceAsync();
                    if (traceStarted)
                    {
                        WindowProbe.Repaint(info.Hwnd);
                        var traceRoot = NativeMethods.GetAncestor(info.Hwnd, NativeMethods.GA_ROOT);
                        if (traceRoot != IntPtr.Zero && traceRoot != info.Hwnd)
                            WindowProbe.Repaint(traceRoot);
                        await Task.Delay(700);
                        autoProgress.Report(0.35);
                        previewSession.SetTraceEnabled(false);
                        var snapshot = await Task.Run(() => previewSession.CaptureTraceSnapshot());
                        autoProgress.Report(0.40);
                        var (traceStopped, traceStopError) = await previewSession.StopTraceWithResultAsync();
                        autoProgress.Report(0.55);
                        if (!traceStopped)
                            StudioLog.Warn($"auto preview: session stop failed: {traceStopError}");
                        if (snapshot.Head != snapshot.Total ||
                            snapshot.Head != previewSession.TraceHeadRaw || snapshot.Total != previewSession.TraceCountRaw)
                            snapshot = await Task.Run(() => previewSession.CaptureTraceSnapshot());
                        autoProgress.Report(0.65);
                        var analysis = await Task.Run(() => previewSession.AnalyzeTraceSnapshot(info.ProcessId, snapshot));
                        autoProgress.Report(0.90);
                        events = analysis.Events;
                    }
                    else
                    {
                        StudioLog.Warn("session trace failed: " + traceError);
                    }
                }
                if ((events is null || events.Count == 0) &&
                    !sessionApplied && !PlatformLauncher.HasControlWindow(info.ProcessId))
                {
                    // Probe-трасса разрешена только без платформы в процессе:
                    // поверх PaintTrace её ставить нельзя (две копии Detours).
                    var trace = await _traceClient.TraceAsync(info.ProcessId, info.ProcessArch, info.Hwnd, 700,
                        CheckedApiFilterIds(), progress: autoProgress);
                    if (trace.Ok)
                        events = trace.Events;
                    else
                        StudioLog.Warn("auto preview trace failed: " + trace.Error);
                }
                else if (events is null || events.Count == 0)
                {
                    StudioLog.Warn("session trace empty; Probe fallback skipped (platform present), keeping previous trace list");
                    TraceStatusText.Text = T("Trace_StatusSessionEmpty");
                }
                if (events is not null && events.Count > 0)
                {
                    var mode = SelectedText(TraceModeCombo) ?? "black";
                    TraceEvents.Clear();
                    foreach (var ev in events)
                    {
                        var spec = GlassPatchCatalog.FindHook(ev.Api);
                        TraceEvents.Add(new TraceEventViewModel
                        {
                            Api = ev.Api,
                            Caller = ev.Caller,
                            Count = ev.Count,
                            Sample = ev.Sample,
                            Mode = spec?.Kind == "fill" ? mode : null,
                            Supported = spec is not null,
                            HandledByPlatform = ev.HandledByPlatform,
                            IsService = IsServiceApi(ev.Api),
                            CanSelect = !string.IsNullOrEmpty(ev.Caller) && ev.Caller != "?",
                            Selected = false,
                        });
                    }
                    // Вердикт — по НЕслужебным группам: BeginPaint/GetDC и т.п.
                    // ничего не рисуют и не должны делать «Сработал» недостижимым.
                    // Handled — штатный путь платформы обработал окно (маркер);
                    // одни блиты готового bitmap без обработки — GDI+/Direct2D/буфер.
                    var drawing = TraceEvents.Where(e => !e.IsService).ToList();
                    var supported = drawing.Count(e => e.Supported);
                    var outside = drawing.Count - supported;
                    var handledAny = drawing.Any(e => e.HandledByPlatform);
                    var bufferedOnly = drawing.Count > 0 && !handledAny &&
                                       drawing.All(e => IsBlitApi(e.Api));
                    var verdictKey = drawing.Count == 0
                        ? "AutoVerdict_NotWorked"
                        : bufferedOnly ? "AutoVerdict_Buffered"
                        : outside == 0 ? "AutoVerdict_Worked"
                        : handledAny || supported > 0 ? "AutoVerdict_Partial"
                        : "AutoVerdict_NotWorked";
                    var verdict = T(verdictKey);
                    TraceStatusText.Text = F("Trace_StatusFoundFormat", TraceEvents.Count);
                    ScrollToTraceCard();
                    StatusText.Text = F("Status_AutoVerdictFormat", verdict, drawing.Count, supported, outside);
                    PatchSummaryText.Text = StatusText.Text;
                    StudioLog.Info($"auto preview trace: groups={drawing.Count} patchable={supported} " +
                                   $"outside={outside} handled={handledAny} verdict={verdictKey}");
                }
                else
                {
                    // Трассы нет (цель недоступна) — прежний список не затираем.
                    StudioLog.Warn("auto preview trace unavailable; keeping previous trace list");
                }
            }
            catch (Exception ex)
            {
                StudioLog.Warn("auto preview trace failed: " + ex);
                TraceStatusText.Text = F("Trace_StatusErrorFormat", ex.Message);
            }
            finally
            {
                HideTraceAnalysisOverlay();
            }
        }
        // Успех предпросмотра — только подтверждённое платформой подключение;
        // падение цели на перерисовке или отказ переподключения успехом не считаются.
        _previewSucceeded = sessionApplied
            ? outcome?.Connected == true
            : NativeMethods.IsWindow(info.Hwnd);
    }

    private void CaptureUndo()
    {
        if (_doc is null)
            return;
        try
        {
            _undoSnapshots.Push(GlassPatchCodec.Serialize(_doc));
            _redoSnapshots.Clear();
            UpdateUndoButtons();
        }
        catch
        {
            // snapshot is best-effort
        }
    }

    private void UpdateUndoButtons()
    {
        UndoButton.IsEnabled = _undoSnapshots.Count > 0;
        RedoButton.IsEnabled = _redoSnapshots.Count > 0;
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => RestoreSnapshot(undo: true);
    private void Redo_Click(object sender, RoutedEventArgs e) => RestoreSnapshot(undo: false);

    private void RestoreSnapshot(bool undo)
    {
        if (_doc is null)
            return;
        var from = undo ? _undoSnapshots : _redoSnapshots;
        var to = undo ? _redoSnapshots : _undoSnapshots;
        if (from.Count == 0)
            return;
        var current = GlassPatchCodec.Serialize(_doc);
        var text = from.Pop();
        if (!GlassPatchCodec.Deserialize(text, out var doc, out var error) || doc is null)
        {
            StatusText.Text = F("Status_RuleRejectedFormat", error);
            return;
        }
        to.Push(current);
        _doc = doc;
        _previewSucceeded = false;
        UpdatePatchSummaryText();
        UpdateTempButtons();
        UpdateUndoButtons();
        if (_selected is not null && DocMatchesInfo(_doc, _selected))
            LoadInspector(_selected);
        StatusText.Text = T(undo ? "Inspector_Undo" : "Inspector_Redo");
        StudioLog.Info((undo ? "undo" : "redo") + $" doc={doc.Id} rules={doc.Rules.Count}");
    }

    private void ApplyRule_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null || _selected is null)
        {
            StatusText.Text = T("Status_NeedLocked");
            return;
        }
        var info = _selected;
        var role = SelectedRole();
        var kind = SelectedKind();
        if (string.IsNullOrEmpty(role) || string.IsNullOrEmpty(kind))
        {
            StatusText.Text = T("Status_SelectRoleKind");
            return;
        }

        uint styleMask = 0;
        var styleText = StyleMaskBox.Text;
        if (!string.IsNullOrWhiteSpace(styleText) && !TryParseMask(styleText, out styleMask, out _))
        {
            StatusText.Text = T("Status_InvalidStyleMask");
            return;
        }

        var sessions = BuildHooksFromTrace(out var error);
        if (!string.IsNullOrEmpty(error))
        {
            StatusText.Text = error;
            return;
        }

        if (AllProcessesToggle.IsOn)
        {
            _doc.Scope = "all";
            _doc.Process = null;
        }
        else
        {
            _doc.Scope = "process";
            if (_doc.Process is null ||
                !string.Equals(_doc.Process.Exe, info.ExeName, StringComparison.OrdinalIgnoreCase))
            {
                _doc.Process = new GlassPatchProcess { Exe = info.ExeName };
            }
        }

        var parentClass = ParentClassBox.Text.Trim();
        var existing = _doc.Rules.FindIndex(r =>
            string.Equals(r.Match.Class, info.ClassName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Match.ParentClass ?? "", parentClass, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Match.StyleMask ?? "", string.IsNullOrWhiteSpace(styleText) ? "" : "0x" + styleMask.ToString("X8"),
                StringComparison.OrdinalIgnoreCase));
        var previousRule = existing >= 0 ? _doc.Rules[existing] : null;

        var rule = new GlassPatchRule
        {
            Match = new GlassPatchMatch
            {
                Class = info.ClassName,
                // Preserve non-UI selector fields of an edited rule.
                ParentClass = parentClass.Length == 0 ? null : parentClass,
                StyleMask = string.IsNullOrWhiteSpace(styleText) ? null : "0x" + styleMask.ToString("X8"),
                Popup = previousRule?.Match.Popup,
            },
            Classify = new GlassPatchClassification { Role = role, Kind = kind },
            Sessions = sessions,
            Origin = "manual",
            Verified = false,
        };

        if (existing >= 0)
            _doc.Rules[existing] = rule;
        else
            _doc.Rules.Add(rule);

        if (!GlassPatchCodec.Validate(_doc, out error))
        {
            if (previousRule is not null)
                _doc.Rules[existing] = previousRule;
            else
                _doc.Rules.Remove(rule);
            StatusText.Text = F("Status_RuleRejectedFormat", error);
            StudioLog.Warn($"rule rejected: {error}");
            return;
        }
        SaveEnableButton.IsEnabled = true;
        SaveTopButton.IsEnabled = true;
        UpdateTempButtons();
        UpdatePatchSummaryText();
        StatusText.Text = F("Status_RuleAppliedFormat", info.ClassName, role, kind, sessions.Count);
        StudioLog.Info($"rule applied: class={info.ClassName} role={role} kind={kind} " +
                       $"scope={_doc.Scope} origin={rule.Origin} hooks={sessions.Count} " +
                       $"parent=\"{rule.Match.ParentClass ?? ""}\" mask=\"{rule.Match.StyleMask ?? ""}\"");
    }

    private void SaveEnable_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null || _doc.Rules.Count == 0)
        {
            StatusText.Text = T("Status_NoRulesToSave");
            return;
        }
        if (!PatchStore.SaveLocalAndEnable(_doc, out var localPath, out var enabledPath, out var error))
        {
            StatusText.Text = F("Status_SaveFailedFormat", error);
            StudioLog.Error($"save failed: {error}");
            return;
        }
        PatchSummaryText.Text = F("Inspector_SavedSummaryFormat", _doc.Id, enabledPath);
        StatusText.Text = F("Status_SaveEnabledFormat", localPath);
        // Хост перестраивает индекс патчей (этап 3/6): новые процессы
        // подхватят патч при старте.
        PlatformLauncher.RebuildPatchIndex(PatchPaths.Arch, out _);
        StudioLog.Info($"saved id={_doc.Id} rules={_doc.Rules.Count} local={localPath} enabled={enabledPath}");
        RefreshLocalLibrary();
        UpdateTempButtons();
    }

    private async void TestTemp_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null || _doc.Rules.Count == 0)
        {
            StatusText.Text = T("Status_NoRulesToSave");
            return;
        }
        // Этап 3: ручное правило — тоже через PatchSession (как «Авто»):
        // хуки выбранных строк трассы доходят до платформы, статус честный.
        // Temp-файл — fallback, когда сессии нет; сам по себе он ничего не
        // доказывает (платформа могла окно не подключить).
        PatchSessionClient? session = null;
        PatchSessionClient.PreviewOutcome oc = default;
        var connected = false;
        var sessionError = "";
        if (_selected is not null)
        {
            try
            {
                var candidate = new PatchSessionClient(_selected.ProcessId);
                oc = await candidate.ApplyPreviewAsync(_selected.Hwnd, _doc);
                if (oc.Connected)
                {
                    session = candidate;
                    connected = true;
                }
                else
                {
                    sessionError = oc.RequiresRestart
                        ? T("Status_PreviewRequiresRestart")
                        : string.IsNullOrEmpty(oc.Error) ? T("Status_PreviewNotAttached") : oc.Error;
                    candidate.Dispose();
                }
            }
            catch (Exception ex)
            {
                sessionError = ex.Message;
            }
        }
        var tempPath = "";
        if (!connected && !PatchStore.SaveTemp(_doc, out tempPath, out var error))
        {
            StatusText.Text = F("Status_SaveFailedFormat", error);
            StudioLog.Error($"temp save failed: {error}");
            return;
        }
        if (session is not null)
        {
            var previous = _sessionPreview;
            _sessionPreview = session;
            previous?.Dispose();
        }
        if (_selected is not null && NativeMethods.IsWindow(_selected.Hwnd))
        {
            WindowProbe.Repaint(_selected.Hwnd);
            var root = NativeMethods.GetAncestor(_selected.Hwnd, NativeMethods.GA_ROOT);
            if (root != IntPtr.Zero && root != _selected.Hwnd)
                WindowProbe.Repaint(root);
        }
        StatusText.Text = connected
            ? oc.PreviewKind != 0
                ? F("Status_PreviewConnectedFormat", PreviewKindName((int)oc.PreviewKind))
                : T("Status_PreviewConnected")
            : F("Status_TempSavedFormat", tempPath);
        StudioLog.Info($"manual preview: id={_doc.Id} connected={connected} kind={oc.PreviewKind} " +
                       $"temp={tempPath} sessionError={sessionError}");
        RefreshLocalLibrary();
        UpdateTempButtons();
        // Успех — только подтверждённое платформой подключение (этап 2/3):
        // temp-файл или живое окно успехом не считаются.
        _previewSucceeded = connected;
    }

    private async void AcceptTemp_Click(object sender, RoutedEventArgs e)
    {
        // Один путь для сессионного предпросмотра и temp-файла: принять можно
        // любой из них (прежде требовался именно temp, и сессионный preview
        // принять было нельзя).
        var hasTemp = _doc is not null && PatchStore.HasTemp(_doc.Id);
        if (_doc is null || (!hasTemp && _sessionPreview is null))
        {
            StatusText.Text = T("Status_NoTempPatch");
            return;
        }
        // Этап 4: verified — только после явного подтверждения успешности preview.
        var markVerified = false;
        if (_doc.Rules.Any(r => !r.Verified))
        {
            var dialog = new ContentDialog
            {
                Title = T("Verify_Title"),
                Content = _previewSucceeded ? T("Verify_AskAfterPreview") : T("Verify_AskNoPreview"),
                PrimaryButtonText = T("Verify_Confirm"),
                SecondaryButtonText = T("Verify_AcceptUnverified"),
                CloseButtonText = T("Dlg_Cancel"),
                IsPrimaryButtonEnabled = _previewSucceeded,
                XamlRoot = Content.XamlRoot,
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.None)
                return;
            markVerified = result == ContentDialogResult.Primary;
        }
        // verified пишется ДО файла: иначе на диске останется Verified=false,
        // а в памяти — true, и следующее открытие прочитает ложь.
        var previousVerified = _doc.Rules.Select(r => r.Verified).ToList();
        if (markVerified)
        {
            foreach (var rule in _doc.Rules)
                rule.Verified = true;
        }
        if (!PatchStore.AcceptTemp(_doc, out var localPath, out var enabledPath, out var error))
        {
            for (var i = 0; i < _doc.Rules.Count; i++)
                _doc.Rules[i].Verified = previousVerified[i];
            StatusText.Text = F("Status_SaveFailedFormat", error);
            StudioLog.Error($"temp accept failed: {error}");
            return;
        }
        // Постоянный патч записан — временное сессионное состояние больше не нужно.
        if (_sessionPreview is not null)
        {
            await _sessionPreview.ClearPreviewAsync();
            _sessionPreview.Dispose();
            _sessionPreview = null;
        }
        _previewSucceeded = false;
        StatusText.Text = F("Status_TempAcceptedFormat", enabledPath);
        StudioLog.Info($"temp patch accepted id={_doc.Id} local={localPath} enabled={enabledPath}");
        UpdatePatchSummaryText();
        RefreshLocalLibrary();
        UpdateTempButtons();
    }

    private async void DiscardTemp_Click(object sender, RoutedEventArgs e)
    {
        // Один путь отмены для temp-файла и PatchSession: раньше при наличии
        // temp сессия не снималась, и предпросмотр оставался висеть в секции.
        if (_doc is null)
        {
            StatusText.Text = T("Status_NoTempPatch");
            return;
        }
        var hasTemp = PatchStore.HasTemp(_doc.Id);
        if (!hasTemp && _sessionPreview is null)
        {
            StatusText.Text = T("Status_NoTempPatch");
            return;
        }
        var path = PatchPaths.TempPath(_doc.Id);
        if (hasTemp && !PatchStore.DiscardTemp(_doc.Id, out var error))
        {
            StatusText.Text = F("Status_SaveFailedFormat", error);
            return;
        }
        if (_sessionPreview is not null)
        {
            await _sessionPreview.ClearPreviewAsync();
            _sessionPreview.Dispose();
            _sessionPreview = null;
        }
        _previewSucceeded = false;
        StatusText.Text = hasTemp
            ? F("Status_TempDiscardedFormat", path)
            : T("Status_SessionPreviewCleared");
        StudioLog.Info($"temp discarded id={_doc.Id} file={hasTemp} sessionCleared=true");
        RefreshLocalLibrary();
        UpdateTempButtons();
    }

    // ── Local library ────────────────────────────────────────────────────────
    private void RefreshLocal_Click(object sender, RoutedEventArgs e) => RefreshLocalLibrary();

    private void RefreshLocalLibrary()
    {
        _refreshingLists = true;
        try
        {
            LocalPatches.Clear();
            foreach (var item in PatchStore.ListLocalPatches())
                LocalPatches.Add(item);
            LocalCountText.Text = F("Library_LocalCountFormat", LocalPatches.Count);
        }
        finally
        {
            _refreshingLists = false;
        }
    }

    private void LocalList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingLists || LocalList.SelectedItem is not LocalPatchInfo item)
            return;
        if (!PatchStore.LoadFile(item.Path, out var doc, out var error) || doc is null)
        {
            StatusText.Text = F("Status_CannotLoadPatchFormat", error);
            StudioLog.Warn($"local patch load failed: {item.Path}: {error}");
            return;
        }
        _doc = doc;
        _previewSucceeded = false;
        UpdatePatchSummaryText();
        SaveEnableButton.IsEnabled = _doc.Rules.Count > 0;
        SaveTopButton.IsEnabled = SaveEnableButton.IsEnabled;
        UpdateTempButtons();
        StatusText.Text = F("Status_LoadedLocalPatchFormat", _doc.Id);
        StudioLog.Info($"local patch loaded id={_doc.Id} rules={_doc.Rules.Count} path={item.Path}");
        PatchFlyout.Hide();
        if (_selected is not null && DocMatchesInfo(_doc, _selected))
        {
            LoadInspector(_selected);
        }
        else
        {
            ApplyRuleButton.IsEnabled = false;
            PatchSummaryText.Text += T("Inspector_ProbeThisApp");
        }
    }

    // ── Catalog ──────────────────────────────────────────────────────────────
    private void LibraryPivot_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || LibraryPivot.SelectedIndex != 1 || _catalogLoaded || _catalogBusy)
            return;
        _ = LoadCatalogAsync();
    }

    private async void RefreshCatalog_Click(object sender, RoutedEventArgs e) => await LoadCatalogAsync();

    private async Task LoadCatalogAsync()
    {
        if (_catalogBusy)
            return;
        _catalogBusy = true;
        CatalogStatusText.Text = T("Catalog_Loading");
        CatalogEnableButton.IsEnabled = false;
        CatalogDisableButton.IsEnabled = false;
        StudioLog.Info("catalog fetch started");
        try
        {
            var result = await PatchCatalogClient.FetchAsync();
            CatalogItems.Clear();
            foreach (var item in result.Items)
                CatalogItems.Add(item);
            if (!string.IsNullOrEmpty(result.Error))
            {
                CatalogStatusText.Text = F("Catalog_FetchErrorFormat", result.Error);
                StudioLog.Warn("catalog fetch failed: " + result.Error);
            }
            else
            {
                var source = T(result.FromCache ? "Catalog_OfflineCache" : "Catalog_Online");
                CatalogStatusText.Text = F("Catalog_LoadedFormat", source, CatalogItems.Count);
                StudioLog.Info($"catalog loaded: items={CatalogItems.Count} fromCache={result.FromCache}");
            }
        }
        finally
        {
            _catalogBusy = false;
            _catalogLoaded = true;
            CatalogEnableButton.IsEnabled = true;
            CatalogDisableButton.IsEnabled = true;
        }
    }

    private void RefreshCatalogStates()
    {
        var items = CatalogItems.ToList();
        CatalogItems.Clear();
        foreach (var item in items)
            CatalogItems.Add(item);
    }

    private async void CatalogEnable_Click(object sender, RoutedEventArgs e)
    {
        if (CatalogList.SelectedItem is not PatchCatalogEntry entry)
        {
            CatalogStatusText.Text = T("Catalog_SelectFirst");
            return;
        }
        if (_catalogBusy)
            return;
        _catalogBusy = true;
        CatalogEnableButton.IsEnabled = false;
        CatalogDisableButton.IsEnabled = false;
        CatalogStatusText.Text = F("Catalog_DownloadingFormat", entry.Title);
        StudioLog.Info($"catalog enable requested id={entry.Id} sha256={entry.Sha256}");
        try
        {
            var (ok, message) = await PatchCatalogClient.DownloadAndEnableAsync(entry);
            CatalogStatusText.Text = ok ? message : F("Catalog_EnableFailedFormat", message);
            StatusText.Text = CatalogStatusText.Text;
            if (ok)
            {
                StudioLog.Info("catalog patch enabled id=" + entry.Id);
                PlatformLauncher.RebuildPatchIndex(PatchPaths.Arch, out _);
                RefreshLocalLibrary();
            }
            else
            {
                StudioLog.Warn($"catalog enable failed id={entry.Id}: {message}");
            }
            RefreshCatalogStates();
        }
        finally
        {
            _catalogBusy = false;
            CatalogEnableButton.IsEnabled = true;
            CatalogDisableButton.IsEnabled = true;
        }
    }

    private void CatalogDisable_Click(object sender, RoutedEventArgs e)
    {
        if (CatalogList.SelectedItem is not PatchCatalogEntry entry)
        {
            CatalogStatusText.Text = T("Catalog_SelectFirst");
            return;
        }
        if (!PatchCatalogClient.Disable(entry.Id, out var error))
        {
            CatalogStatusText.Text = F("Catalog_DisableFailedFormat", error);
            StudioLog.Warn($"catalog disable failed id={entry.Id}: {error}");
            return;
        }
        CatalogStatusText.Text = F("Catalog_DisabledFormat", entry.Title, entry.Id);
        StatusText.Text = CatalogStatusText.Text;
        StudioLog.Info("catalog patch disabled id=" + entry.Id);
        RefreshCatalogStates();
        RefreshLocalLibrary();
    }

    private void CatalogList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Selection is read lazily by the action buttons.
    }
}
