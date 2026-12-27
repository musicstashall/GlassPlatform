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
    // Опции зонда ещё грузятся из реестра: парсер XAML ставит IsOn="True"
    // внутри InitializeComponent, и Toggled-сейвы затирали сохранённые
    // значения дефолтами до их загрузки в конструкторе.
    private bool _probeOptionsReady;
    // Горячая клавиша зонда (настраивается в окне настроек).
    private uint _hotkeyModifiers;
    private uint _hotkeyVk;
    private SettingsWindow? _settingsWindow;
    // Закрытие студии с выгрузкой зонда: шторка уже показана и выгрузка
    // идёт в фоне (повторный Closing не должен стартовать вторую).
    private bool _shutdownUnloadStarted;
    private bool _probeUnloadedOnClose;
    private bool _platformRunningShown;
    private static readonly bool StudioElevated = ProcessStateQuery.IsCurrentProcessElevated();

    public MainWindow()
    {
        InitializeComponent();
        ApplyStudioTheme(StudioTheme.Load());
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

        // Reply-окно для WM_COPYDATA-ответов WndCompat должно жить на UI-потоке.
        ProcessStateQuery.EnsureReplyWindow();

        StudioHotkey.Load(out _hotkeyModifiers, out _hotkeyVk);
        _probe = new ProbeService(DispatcherQueue, _hotkeyModifiers, _hotkeyVk);
        _probe.HotkeyChanged += RefreshHotkeyTexts;
        _probe.StateChanged += OnProbeStateChanged;
        _probe.HoverChanged += OnProbeHoverChanged;
        _probe.Locked += OnProbeLocked;
        _probe.Cancelled += OnProbeCancelled;
        _probe.Faulted += OnProbeFaulted;
        _probe.ArchMismatchChanged += OnProbeArchMismatch;
        _probe.MoveCursorAwayOnLock = _autoProbe;
        _probe.ActivateWindowOnDwell = _activateWindowBeforeTrace;
        _probe.ActivateWindowDwellMs = _activateWindowDwellMs;
        _probeOptionsReady = true;
        StudioLog.Info($"trace stimulus initial mode={_traceStimulusMode} cursorAwayOnLock={_probe.MoveCursorAwayOnLock}");
        _traceClient.MouseMoveBlockChanged = blocked => _probe.SetMouseMoveBlocked(blocked);
        _traceClient.TraceSnapshotReady += OnProbeTraceSnapshotReady;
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
            // Выгрузка при закрытии уже выполнена под шторкой (см.
            // OnAppWindowClosing): повторный Dispose только задержит выход.
            if (!_probeUnloadedOnClose)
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
        // Выгрузка зонда при закрытии студии может занимать секунды
        // (ожидание _gate + снятие GlassCore.dll из цели): отменяем
        // закрытие, показываем шторку «Завершение работы...» (клики по
        // окну блокируются) и выгружаем в фоне, затем закрываемся
        // повторно уже без отмены. Пока выгрузка идёт, повторные
        // закрытия тоже отменяются — окно доживёт до конца выгрузки.
        if (_shutdownUnloadStarted && !_probeUnloadedOnClose)
        {
            args.Cancel = true;
            return;
        }
        if (!_probeUnloadedOnClose && _traceClient.HasProbeLoaded)
        {
            _shutdownUnloadStarted = true;
            args.Cancel = true;
            _ = ShutdownUnloadAndCloseAsync();
            return;
        }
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

    // Фоновая выгрузка зонда при закрытии студии под шторкой: Dispose
    // ждёт освобождения _gate и снимает GlassCore.dll из цели — UI-поток
    // при этом свободен, ввод блокирует ShutdownOverlay.
    private async Task ShutdownUnloadAndCloseAsync()
    {
        try
        {
            ShowShutdownOverlay();
            // Дать шторке отрисоваться перед блокирующей выгрузкой.
            await Task.Yield();
            await Task.Run(() => _traceClient.Dispose());
        }
        catch (Exception ex)
        {
            StudioLog.Warn("probe unload on close failed: " + ex.Message);
        }
        finally
        {
            // Даже при сбое закрытие не должно заклинить: повторный
            // Closing пройдёт как обычный.
            _probeUnloadedOnClose = true;
        }
        Close();
    }

    private void ShowShutdownOverlay()
    {
        try
        {
            ShutdownProgressText.Text = T("Shutdown_InProgress");
            ShutdownProgressRing.IsActive = true;
            ShutdownOverlay.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            StudioLog.Warn("shutdown overlay show failed: " + ex.Message);
        }
    }

    // ── Localization / theme / hotkeys (окно настроек) ───────────────────────
    private void ApplyStudioTheme(int mode)
    {
        RootGrid.RequestedTheme = mode switch
        {
            1 => ElementTheme.Light,
            2 => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
    }

    // Подсказка комбинации в заголовке и статус зонда: зависят от
    // назначенной горячей клавиши и фактической регистрации.
    private void RefreshHotkeyTexts()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(RefreshHotkeyTexts);
            return;
        }
        var combo = _hotkeyVk == 0
            ? T("Settings_HotkeyNone")
            : StudioHotkey.Describe(_hotkeyModifiers, _hotkeyVk);
        ShortcutHintText.Text = F("Top_ShortcutHint", combo);
        UpdateProbeStateUi();
        _settingsWindow?.SetProbeHotkeyRegistered(_probe.HotkeyRegistered);
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsWindow is not null)
        {
            _settingsWindow.Activate();
            return;
        }
        var window = new SettingsWindow();
        _settingsWindow = window;
        window.ThemeChanged += theme => RootGrid.RequestedTheme = theme;
        window.LanguageChanged += () => ApplyLanguage(resetStatus: true);
        window.HotkeyChanged += (modifiers, vk) =>
        {
            _hotkeyModifiers = modifiers;
            _hotkeyVk = vk;
            _probe.SetHotkey(modifiers, vk);
            RefreshHotkeyTexts();
        };
        window.SetProbeHotkeyRegistered(_probe.HotkeyRegistered);
        window.Closed += (_, _) => _settingsWindow = null;
        window.Activate();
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
}
