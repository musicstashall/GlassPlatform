using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using GlassUIStudio.Models;
using GlassUIStudio.Services;
using GlassUIStudio.Services.Project;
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
    public ObservableCollection<TraceThreadLogViewModel> TraceThreads { get; } = [];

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
    private uint _currentTraceTargetPid;
    private long _currentTraceTargetHwnd;
    private string _currentTraceTargetClass = "";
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
    // Последняя позиция указателя при перетаскивании сплиттера: размер
    // применяется в реальном времени, но не чаще раза за кадр.
    private Windows.Foundation.Point _dragLastPos;
    private bool _splitterFramePending;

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
    // Кэш замеров ширин текста строки пути: шрифт строки фиксирован,
    // а во время drag’а левого сплиттера одна строка пути меряется
    // десятками раз за событие (бинарный поиск сокращений).
    private readonly Dictionary<string, double> _pathTextWidthCache = [];
    // Курсор «палец» над глазом дерева (состояние для SetProtectedCursor).
    private bool _eyeHover;
    private ProbeService.ProbeState _probeState = ProbeService.ProbeState.Idle;
    private WindowElement? _archMismatchInfo;
    // Крестик полосы расхождения разрядности отклоняет уведомление только
    // для того окна (0 — отклонения нет). Другая цель снова показывает полосу.
    private long _archWarningDismissedHwnd;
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
    // Закрытие студии с выгрузкой зонда: шторка уже показана и выгрузка
    // идёт в фоне (повторный Closing не должен стартовать вторую).
    private bool _shutdownUnloadStarted;
    private bool _probeUnloadedOnClose;
    private bool _platformRunningShown;
    private static readonly bool StudioElevated = ProcessStateQuery.IsCurrentProcessElevated();

    public MainWindow()
    {
        InitializeComponent();
        try { ExtendsContentIntoTitleBar = true; }
        catch { /* TitleBar API может быть недоступен */ }
        WireSettingsPanel();
        ApplyStudioTheme(StudioTheme.Load());
        ApplyStudioBackdrop(StudioBackdrop.Load());
        ApplyBusyOverlayFills();
        RestoreLayout();
        _autoProbeChoice = StudioAutoProbe.Load();
        _autoProbe = _autoProbeChoice;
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
        // Вкладки потоков: ThreadTabHost держит список каждого потока в
        // визуальном дереве постоянно (переключение — только Visibility);
        // события списков и заголовков колонок пробрасываются сюда.
        TraceThreadTabView.ItemsSource = TraceThreads;
        TraceThreadTabView.TraceListLoaded += TraceList_Loaded;
        TraceThreadTabView.TraceListUnloaded += TraceList_Unloaded;
        TraceThreadTabView.TraceListSizeChanged += TraceList_SizeChanged;
        TraceThreadTabView.TraceListDataContextChanged += TraceList_DataContextChanged;
        TraceThreadTabView.TraceListPreviewKeyDown += (s, a) => TraceList_KeyDown(s, (KeyRoutedEventArgs)a);
        TraceThreadTabView.TraceListSelectionChanged += TraceList_SelectionChanged;
        TraceThreadTabView.TraceListContextRequested += (s, a) => TraceList_ContextRequested(s, (ContextRequestedEventArgs)a);
        TraceThreadTabView.TraceListContainerContentChanging += TraceList_ContainerContentChanging;
        TraceThreadTabView.TraceLogExpanderClick += TraceLogExpander_Click;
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
        // HWND студии кэшируем здесь: активация после трассы идёт с
        // рабочего потока зонда, куда WinRT-интероп окна не ходит.
        try
        {
            _studioHwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        }
        catch
        {
        }

        // Канал HUD: главное окно принимает сообщение «отпусти HUD» от других
        // экземпляров студии (нужен hwnd, поэтому сразу после его получения).
        InstallHudChannel();

        // Зеркало уведомления уходит в штатное место по первой активности
        // пользователя в окне, поэтому слушаем корень окна с самого начала.
        InstallNoticeActivityHandlers();

        Activated += OnWindowActivatedApplyTitleBar;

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
        _probe.TargetRejectedChanged += OnProbeTargetRejected;
        _probe.MoveCursorAwayOnLock = _autoProbe;
        _probe.ActivateWindowOnDwell = _activateWindowBeforeTrace;
        _probe.ActivateWindowDwellMs = _activateWindowDwellMs;
        _probeOptionsReady = true;
        StudioLog.Info($"trace stimulus initial mode={_traceStimulusMode} cursorAwayOnLock={_probe.MoveCursorAwayOnLock}");
        _traceClient.MouseMoveBlockChanged = blocked => _probe.SetMouseMoveBlocked(blocked);
        _traceClient.TraceSnapshotReady += OnProbeTraceSnapshotReady;
        Closed += (_, _) =>
        {
            // Канал HUD: снимаем свою запись владельца и сабкласс окна, чтобы
            // другая студия сразу могла занять HUD.
            CloseHudChannel();
            StopCaptureAvailabilityMonitoring();
            _probe.Dispose();
            // Выгрузка при закрытии уже выполнена под шторкой (см.
            // OnAppWindowClosing): повторный Dispose только задержит выход.
            if (!_probeUnloadedOnClose)
                _traceClient.Dispose();
            ShutdownDraftSupport();
        };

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
        // Контекстное меню узла дерева окна: шаблон TreeViewItem помечает
        // PointerPressed handled, ContextRequested ловим на самом TreeView.
        WindowTreeView.AddHandler(UIElement.ContextRequestedEvent,
            new Windows.Foundation.TypedEventHandler<UIElement, ContextRequestedEventArgs>(WindowTreeView_ContextRequested), true);
        // Командная строка: кнопка платформы актуальна без перезапуска студии —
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
        // Клавиша регистрируется только при включённом HUD (тумблер — глобальное
        // владение), поэтому на старте её нет: предупреждать не о чем, о
        // недоступной клавише сообщает включение HUD.
        // Черновики свободного анализа (этап 2): свой корень %TEMP% на PID
        // студии, тихая чистка чужих мёртвых корней.
        InitDraftSupport();
    }

    private static string T(string key) => StudioResources.Get(key);
    private static string F(string key, params object?[] args) => StudioResources.Format(key, args);

    private bool _titleBarAttached;

    // TitleBar как заголовок окна: после первого показа окна подключаем
    // элемент как системный title bar (drag-зона и системные кнопки окна
    // у правого края), до этого заголовок работает как обычная панель.
    // Паттерн GlassSettings (ApplyDeferredWindowChrome).
    private void OnWindowActivatedApplyTitleBar(object sender, WindowActivatedEventArgs args)
    {
        if (_titleBarAttached)
            return;
        _titleBarAttached = true;
        try
        {
            SetTitleBar(AppTitleBar);
        }
        catch { return; }
        HideTitleBarSearchField();
    }

    // Поля поиска в заголовке студии нет и не добавляем (поиск по трассе —
    // Ctrl+F, фильтры деревьев — в карточках); если шаблон TitleBar
    // принесёт собственное поле поиска, прячем его.
    private void HideTitleBarSearchField()
    {
        if (AppTitleBar is null)
            return;
        var stack = new Stack<DependencyObject>();
        stack.Push(AppTitleBar);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is FrameworkElement fe &&
                fe.Name.Contains("Search", StringComparison.OrdinalIgnoreCase))
                fe.Visibility = Visibility.Collapsed;
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var k = count - 1; k >= 0; --k)
                stack.Push(VisualTreeHelper.GetChild(current, k));
        }
    }

    // Лента под заголовком. Открыть: нативный диалог, разбор пакета в режим
    // проекта (ошибки — в строке состояния). Сохранить: сборка пакета
    // (проект — слияние оверлея с базой; свободный анализ — черновик exe+arch
    // с синтезированным манифестом), нативный диалог, повторное открытие для
    // привязки вида. Применить — заглушка: конструктора патчей в продукте
    // пока нет, смысл кнопки ждёт решения пользователя.
    private void CommandBar_Open_Click(object sender, RoutedEventArgs e)
    {
        var initialDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!NativeMethods.TryGetOpenFileName(
                _studioHwnd, T("Command_Open"), initialDir,
                "GlassUI project (*.glassproj)\0*.glassproj\0",
                out var path, out var extendedError))
        {
            if (extendedError != 0)
                StudioLog.Warn("command bar: open dialog failed, error " + extendedError);
            return;
        }
        if (string.IsNullOrWhiteSpace(path))
            return;
        StudioLog.Info("command bar: opening " + path);
        OpenProjectFile(path);
    }

    // Простое нажатие: молча пишем в файл открытого проекта, если он уже был
    // сохранён. Иначе (новый проект или свободный анализ) это «Сохранить как…».
    private void CommandBar_Save_Click(object sender, RoutedEventArgs e) => SaveProject(askForPath: false);

    // Пункт меню второй половины кнопки: всегда спрашиваем путь.
    private void CommandBar_SaveAs_Click(object sender, RoutedEventArgs e) => SaveProject(askForPath: true);

    private async void SaveProject(bool askForPath) => await SaveProjectAsync(askForPath);

    // true — файл записан. false — отмена диалога пути, нечего сохранять или
    // сбой (причина уже в статусе и логе). Диалог закрытия окна ждёт результат.
    private async Task<bool> SaveProjectAsync(bool askForPath)
    {
        var ws = _workspace;
        if (ws is null)
        {
            StatusText.Text = F("Project_SaveFailed", "workspace unavailable");
            return false;
        }
        string suggestedName;
        Func<(ProjectBundle? Bundle, string Error)> build;
        if (_projectManifest is not null)
        {
            suggestedName = Path.GetFileName(_projectFilePath ?? "");
            if (string.IsNullOrWhiteSpace(suggestedName))
                suggestedName = (string.IsNullOrWhiteSpace(_projectManifest.Name) ? "project" : _projectManifest.Name) + ".glassproj";
            build = () =>
            {
                var ok = ProjectWorkingCopy.TryBuildBundle(
                    ws.ProjectDir, ws.DraftDir, out var bundle, out var error);
                return (bundle, ok ? "" : error);
            };
        }
        else
        {
            var exe = _draftViewExe;
            var arch = _draftViewArch;
            var dir = string.IsNullOrEmpty(exe) || string.IsNullOrEmpty(arch)
                ? null : DraftContentDirFor(exe, arch);
            if (dir is null || !File.Exists(Path.Combine(dir, "tree.json")))
            {
                StatusText.Text = T("Project_NothingToSave");
                StudioLog.Info("command bar: save — nothing to save.");
                return false;
            }
            var stem = Path.GetFileNameWithoutExtension(exe);
            suggestedName = (string.IsNullOrEmpty(stem) ? "project" : stem) + ".glassproj";
            var name = Path.GetFileNameWithoutExtension(suggestedName);
            build = () =>
            {
                var ok = TryBuildFreeBundle(dir, exe, arch, name, out var bundle, out var error);
                return (bundle, ok ? "" : error);
            };
        }
        // Тихий путь: проект открыт из файла и уже сохранялся — диалога нет.
        var hasPath = !string.IsNullOrWhiteSpace(_projectFilePath);
        var silent = !askForPath && _projectManifest is not null && hasPath;
        string path;
        if (silent)
        {
            path = _projectFilePath!;
        }
        else
        {
            var initialPath = askForPath && hasPath
                ? _projectFilePath!
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), suggestedName);
            if (!NativeMethods.TryGetSaveFileName(
                    _studioHwnd, T("Command_Save"), initialPath,
                    "GlassUI project (*.glassproj)\0*.glassproj\0", "glassproj",
                    out path, out var extendedError))
            {
                if (extendedError != 0)
                    StudioLog.Warn("command bar: save dialog failed, error " + extendedError);
                return false;
            }
            if (string.IsNullOrWhiteSpace(path))
                return false;
        }
        var (bundle, buildError) = await Task.Run(build).ConfigureAwait(true);
        if (bundle is null)
        {
            StatusText.Text = F("Project_SaveFailed", buildError);
            StudioLog.Warn("command bar: save build failed: " + buildError);
            return false;
        }
        string saveError = "";
        var saved = await Task.Run(
            () => StudioProjectFormat.TrySave(path, bundle, out saveError)).ConfigureAwait(true);
        if (!saved)
        {
            StatusText.Text = F("Project_SaveFailed", saveError);
            StudioLog.Warn("command bar: save failed: " + saveError);
            return false;
        }
        StudioLog.Info((silent ? "project saved silently: " : "project saved: ") + path);
        StudioRecentProjects.Remember(path);
        // Зелёное общее уведомление: файл записан. Действия нет — в штатном
        // месте оно не закрепляется, остаётся зеркало.
        ShowNotice("project-saved", StudioNoticeSeverity.Success,
            title: "", message: F("Project_SavedFormat", Path.GetFileName(path)));
        if (silent)
        {
            // Вид уже привязан к этому файлу — переоткрывать нечего. Но рабочий
            // каталог остался прежним: baseline — старый, черновик — с только
            // что записанными трассами, поэтому янтарные точки «несохранено»
            // жили бы дальше, хотя расхождения с файлом больше нет. Пересборка
            // рабочей копии гасит их без переоткрытия: дерево, выделение и
            // показанная трасса остаются на месте.
            await RebaseWorkingCopyAfterSaveAsync(ws, bundle);
            StatusText.Text = F("Project_SavedFormat", Path.GetFileName(path));
            return true;
        }
        StatusText.Text = F("Project_SavedFormat", Path.GetFileName(path));
        // Привязка вида к сохранённому файлу: точки/заголовок/сессия — как
        // после открытия (свободный анализ тоже становится проектом). Зелёное
        // уведомление уже сказало «проект сохранён», поэтому открытие молчит.
        OpenProjectFile(path, announce: false);
        return true;
    }

    private void CommandBar_Apply_Click(object sender, RoutedEventArgs e) =>
        StudioLog.Info("command bar: apply (not wired yet)");

    private void InitializeStudioWindow()
    {
        // SystemBackdrop назначает только ApplyStudioBackdrop (конструктор,
        // по реестру). Повторное назначение здесь отсоединяло кастомный
        // backdrop от цели, и первая же смена темы падала с
        // E_INVALIDARG ("target") в базовом обработчике конфигурации.
        try
        {
            var (showCmd, left, top, width, height) = StudioWindowPlacement.LoadOrDefault();
            var appWindow = AppWindow;
            // Иконка окна и панели задач: exe несёт app.ico, но у распакованной
            // сборки окно берёт её у AppWindow — задаём явно, если файл на месте.
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(iconPath))
            {
                try
                {
                    appWindow.SetIcon(iconPath);
                }
                catch (Exception iconError)
                {
                    StudioLog.Warn("window icon: " + iconError.Message);
                }
            }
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
        // Несохранённые изменения проекта: закрытие отменяется, вопрос
        // «сохранить?» задаётся диалогом, и окно закрывается повторно уже
        // с решением пользователя (MainWindow.CloseConfirm).
        if (ShouldAskToSaveBeforeClose())
        {
            args.Cancel = true;
            _ = AskToSaveAndCloseAsync();
            return;
        }
        // Живой читатель ручного зонда отпускаем до фоновой выгрузки.
        CustomShutdownForClose();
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
        var theme = mode switch
        {
            1 => ElementTheme.Light,
            2 => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        RootGrid.RequestedTheme = theme;
        // Цветовая схема значений: кисти создаются здесь (UI-поток) и дальше
        // только читаются — строки трассы собираются на фоновом потоке.
        // «Системная» тема — это тема приложения, а не ElementTheme.Default.
        ParamPalette.ApplyTheme(theme == ElementTheme.Default
            ? Application.Current?.RequestedTheme == ApplicationTheme.Dark
            : theme == ElementTheme.Dark);
    }

    // Текст назначенной комбинации для статусных строк футера:
    // подсказка в заголовке убрана как дубль футера.
    private string ProbeHotkeyText() =>
        _hotkeyVk == 0
            ? T("Settings_HotkeyNone")
            : StudioHotkey.Describe(_hotkeyModifiers, _hotkeyVk);

    // Строка «Готово»: без включённого HUD глобальная клавиша не работает и
    // хуков нет, поэтому подсказка сначала просит включить HUD, а не подаёт
    // комбинацию как готовую к нажатию. Читает сам тумблер, поэтому строка не
    // может разойтись с ним: включили HUD — в футере уже обычная подсказка с
    // комбинацией, выключили — снова просьба включить.
    private string ReadyStatusText() =>
        HudToggle?.IsChecked == true
            ? F("Status_ReadyFormat", ProbeHotkeyText())
            : F("Status_ReadyHudOffFormat", ProbeHotkeyText());

    // Подсказки пустых полей («Окно», «Снимок трассы»): комбинация в них —
    // та же переменная ProbeHotkeyText(), чтобы всегда совпадала с настройкой.
    private void RefreshEmptyTexts()
    {
        TreeEmptyHintText.Text = F("Tree_EmptyHintFormat", ProbeHotkeyText());
        TraceEmptyText.Text = F("Trace_EmptyInstructionFormat", ProbeHotkeyText());
    }

    // Регистрация/комбинация горячей клавиши изменилась: панель настроек
    // показывает подсказку о занятости, пустые поля перечитывают комбинацию.
    private void RefreshHotkeyTexts()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(RefreshHotkeyTexts);
            return;
        }
        var hudOn = HudToggle.IsChecked == true;
        StudioLog.Info($"hotkey state: hud={hudOn} registered={_probe.HotkeyRegistered} vk=0x{_hotkeyVk:X}");
        SettingsPanel.SetProbeHotkeyRegistered(_probe.HotkeyRegistered, hudOn);
        if (hudOn && _hotkeyVk != 0 && !_probe.HotkeyRegistered)
        {
            // HUD включён, но сочетание занято другим приложением: остаётся HUD.
            StudioLog.Warn($"global hotkey {StudioHotkey.Describe(_hotkeyModifiers, _hotkeyVk)} was not registered while the HUD is on");
            StatusText.Text = T("Status_HotkeyUnavailable");
        }
        RefreshEmptyTexts();
    }

}
