using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace GlassUIStudio.Services;

public sealed class WindowElement
{
    public IntPtr Hwnd { get; set; }
    public string ClassName { get; set; } = "";
    public string Title { get; set; } = "";
    public uint ProcessId { get; set; }
    public string ExeName { get; set; } = "";
    public string ProcessArch { get; set; } = "x64";
    public NativeMethods.RECT Rect { get; set; }
    public NativeMethods.RECT HighlightRect { get; set; }
    public IntPtr RootOwnerHwnd { get; set; }
    public bool IsPopup { get; set; }
    // Captured at lock time so the rule can be edited after the popup HWND closes.
    public uint Style { get; set; }
    public uint ExStyle { get; set; }
    public string ParentClassName { get; set; } = "";
    // Откуда карточка берёт размеры и позицию: пусто — окно прочитано прямо
    // сейчас; иначе причина, по которой показан сохранённый снимок (окно
    // свёрнуто или уже закрыто). Карточка называет это строкой Geometry.
    public string GeometrySource { get; set; } = "";
    public string DisplayName => ClassName;
}

public enum CapturedProcessAvailability
{
    Alive,
    // The process object still exists, but the target has exited/crashed.
    Exited,
    // The captured process is no longer present (or its PID was reused).
    NotFound,
    // The OS could not answer; keep the last known tree rather than guessing.
    Unknown,
}

public sealed class WindowNode : INotifyPropertyChanged
{
    public IntPtr Hwnd { get; set; }
    public string ClassName { get; set; } = "";
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public bool IsPopup { get; set; }
    public WindowNode? Parent { get; set; }
    public List<WindowNode> Children { get; } = [];

    // Контейнер групп: не окно, а общая вершина нескольких захваченных
    // корневых окон (и закрытых групп из карты). У него нет HWND, маркеры
    // окна на нём не рисуются, а дети обновляются как обычно.
    public bool IsGroupContainer { get; init; }

    // Id карты окон (формат v2): привязка трасс узла. Назначается при захвате
    // (ResolveIds против рабочей карты) и при построении офлайн-модели из
    // tree.json; у ховер-деревьев и несопоставленного — пусто (меток нет).
    public string MapId { get; set; } = "";

    // Полные данные окна для офлайн-карточки и карты: снимаются в BuildNode,
    // хранятся в tree.json, переживают смерть окна.
    public uint Style { get; set; }
    public uint ExStyle { get; set; }
    public NativeMethods.RECT Rect { get; set; }
    public int ControlId { get; set; }

    // Состояние узла (этап 3): "blocked" / "patch" / "platform" / "".
    // Выставляется студией при построении дерева; в шаблоне — цветная точка.
    private string _stateKind = "";
    public string StateKind
    {
        get => _stateKind;
        set
        {
            if (_stateKind == value)
                return;
            _stateKind = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StateBrush));
        }
    }

    public Brush StateBrush => _stateKind switch
    {
        "blocked" => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xD1, 0x34, 0x38)),
        "patch" => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x10, 0x7C, 0x10)),
        "platform" => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x0F, 0x6C, 0xBD)),
        _ => new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
    };

    // Видимость элемента: visible / hidden / missing.
    // Выставляется при построении дерева и при переключении глазом.
    private string _visibilityKind = "visible";
    public string VisibilityKind
    {
        get => _visibilityKind;
        set
        {
            if (_visibilityKind == value)
                return;
            _visibilityKind = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(VisibilityBrush));
            // Глаз отражает фактическую видимость окна, а не только тумблер
            // подбора: смена состояния перерисовывает символ и прозрачность.
            OnPropertyChanged(nameof(EyeGlyph));
            OnPropertyChanged(nameof(EyeOpacity));
        }
    }

    // Свёрнутое окно цели: узлы на экране отсутствуют, но окно живо и
    // принадлежит исследуемому процессу — жёлтый маркер, а не красный
    // («окно исчезло»). Накладывается поверх посчитанного вида, поэтому
    // возврат окна восстанавливает прежний маркер без пересчёта дерева.
    // Скрытые приложением узлы наложения не получают: они были серыми и до
    // сворачивания, и сворачивание тут ни при чём (см. VisibilityBrush).
    private bool _targetMinimized;
    public bool TargetMinimized
    {
        get => _targetMinimized;
        set
        {
            if (_targetMinimized == value)
                return;
            _targetMinimized = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(VisibilityBrush));
            OnPropertyChanged(nameof(EyeGlyph));
            OnPropertyChanged(nameof(EyeOpacity));
        }
    }

    public static readonly Brush MinimizedMarkerBrush =
        new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE8, 0xA3, 0x3D));

    // Серый маркер окна, скрытого самим приложением (или скрытым предком).
    // Состояние цели к нему не примешивается: скрытый узел остаётся серым и у
    // свёрнутого окна — жёлтый говорит только про «живо, но не на экране».
    public static readonly Brush HiddenMarkerBrush =
        new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x9C, 0x9C, 0x9C));

    public Brush VisibilityBrush =>
        _targetMinimized && _visibilityKind != "hidden"
            ? MinimizedMarkerBrush
            : _visibilityKind switch
    {
        "visible" => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x10, 0x7C, 0x10)),
        "hidden" => HiddenMarkerBrush,
        "missing" => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE0, 0x00, 0x00)),
        _ => new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
    };

    // Подсветка узла в дереве, как рамка окна при наведении курсором
    // «крестик»: синяя — ховер прицела, фиолетовая — выбранный/захваченный.
    public static readonly Brush HoverHighlightBrush =
        new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x60, 0xCD, 0xFF));
    public static readonly Brush SelectedHighlightBrush =
        new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xA7, 0x8B, 0xFA));
    public static readonly Brush NoHighlightBrush =
        new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));

    private Brush _highlightBrush = NoHighlightBrush;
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

    // Иконка узла по виду: контейнер/корень — папка, лист — документ
    // (те же коды, что в дереве GlassSettings).
    public string IconGlyph => Parent is null || Children.Count > 0 ? "\uE8B7" : "\uE8A5";

    // Глаз дерева: элемент скрыт из подбора (проба проходит сквозь него
    // к тому, что под ним). Иконка одна (View), скрытое состояние — диммер.
    private bool _isHidden;
    public bool IsHidden
    {
        get => _isHidden;
        set
        {
            if (_isHidden == value)
                return;
            _isHidden = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EyeOpacity));
        }
    }

    // Два символа глаза по фактической видимости окна в исследуемом
    // процессе: отображено — открытый глаз (E890, View), скрыто или
    // уничтожено — закрытый (E7B3, Hide). Видимость живая: таймер
    // доступности пересчитывает VisibilityKind раз в секунду, а не только
    // на момент захвата, поэтому окно, скрытое/показанное самой целью,
    // меняет символ без перестройки дерева. Скрытие из подбора (_isHidden,
    // тумблер глаза) дополнительно приглушает символ прозрачностью.
    public string EyeGlyph =>
        _targetMinimized || _visibilityKind != "visible" ? "\uE7B3" : "\uE890";
    public double EyeOpacity =>
        _targetMinimized ? 0.6 : _isHidden ? 0.35 : _visibilityKind == "visible" ? 1.0 : 0.6;

    // Полосатость строк дерева окна, как у дерева трассы: чередование по
    // видимому порядку строк присваивается в MainWindow.AddTreeNodes.
    private bool _isAltRow;
    public bool IsAltRow
    {
        get => _isAltRow;
        set
        {
            if (_isAltRow == value)
                return;
            _isAltRow = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StripeVisibility));
        }
    }

    public Visibility StripeVisibility => _isAltRow ? Visibility.Visible : Visibility.Collapsed;

    // Badge of the window-tree node: how many stimulus modes have stored
    // draft traces for this node; the accent color follows the most recently
    // captured mode (single source: TraceStimulusColors in MainWindow).
    private int _traceModeCount;
    public int TraceModeCount
    {
        get => _traceModeCount;
        set
        {
            if (_traceModeCount == value)
                return;
            _traceModeCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TraceBadgeText));
            OnPropertyChanged(nameof(TraceBadgeVisibility));
            OnPropertyChanged(nameof(TraceButtonVisibility));
        }
    }

    public string TraceBadgeText => _traceModeCount > 0 ? _traceModeCount.ToString(CultureInfo.InvariantCulture) : string.Empty;

    public Visibility TraceBadgeVisibility =>
        _traceModeCount > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility TraceButtonVisibility =>
        _traceModeCount > 0 ? Visibility.Visible : Visibility.Collapsed;

    private Brush _traceBadgeBrush = NoHighlightBrush;
    public Brush TraceBadgeBrush
    {
        get => _traceBadgeBrush;
        set
        {
            if (ReferenceEquals(_traceBadgeBrush, value))
                return;
            _traceBadgeBrush = value;
            OnPropertyChanged();
        }
    }

    // Unsaved dot (stage 5, project mode only): the draft trace for this
    // node is newer than the project baseline or absent from it. Free
    // analysis has no baseline, so the index never reports it there.
    private bool _hasUnsavedTraces;
    public bool HasUnsavedTraces
    {
        get => _hasUnsavedTraces;
        set
        {
            if (_hasUnsavedTraces == value)
                return;
            _hasUnsavedTraces = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(UnsavedDotVisibility));
        }
    }

    public Visibility UnsavedDotVisibility =>
        _hasUnsavedTraces ? Visibility.Visible : Visibility.Collapsed;

    // Глаз заблокирован скрытым родителем: потомки скрытого элемента
    // показывают закрытый глаз, клики по ним не обрабатываются.
    private bool _eyeBlocked;
    public bool EyeBlocked
    {
        get => _eyeBlocked;
        set
        {
            if (_eyeBlocked == value)
                return;
            _eyeBlocked = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public string Header => string.IsNullOrWhiteSpace(Title) ? ClassName : $"{ClassName} — {Title}";
    public string Detail
    {
        get
        {
            var hex = "0x" + Hwnd.ToInt64().ToString("X");
            return string.IsNullOrEmpty(Subtitle) ? hex : $"{hex} · {Subtitle}";
        }
    }

    public override string ToString() => $"{Header}   {Detail}";
}

public static class WindowProbe
{
    private const int MaxNodes = 2000;

    public static string ClassNameOf(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return "";
        var buffer = new StringBuilder(256);
        return NativeMethods.GetClassNameW(hwnd, buffer, buffer.Capacity) > 0 ? buffer.ToString() : "";
    }

    public static string TitleOf(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return "";
        var buffer = new StringBuilder(512);
        return NativeMethods.GetWindowTextW(hwnd, buffer, buffer.Capacity) > 0 ? buffer.ToString() : "";
    }

    public static bool IsOwnWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return false;
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    // Владелец всплывающего меню — по GUI-потоку окна (hwndMenuOwner):
    // GA_ROOTOWNER для #32768 ненадёжен. Целью захвата меню остаётся само
    // меню; владелец нужен только дереву (этап 4).
    public static IntPtr MenuOwnerOf(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return IntPtr.Zero;
        NativeMethods.GetWindowThreadProcessId(hwnd, out var tid);
        if (tid != 0)
        {
            var info = new NativeMethods.GUITHREADINFO
            {
                cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.GUITHREADINFO>(),
            };
            if (NativeMethods.GetGUIThreadInfo(tid, ref info) && info.hwndMenuOwner != IntPtr.Zero)
                return info.hwndMenuOwner;
        }
        return NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER);
    }

    public static IntPtr RootOwnerOf(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero &&
            ClassNameOf(hwnd).Equals("#32768", StringComparison.OrdinalIgnoreCase))
        {
            var owner = MenuOwnerOf(hwnd);
            if (owner != IntPtr.Zero)
                return owner;
        }
        var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOTOWNER);
        if (root == IntPtr.Zero)
            root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        return root == IntPtr.Zero ? hwnd : root;
    }

    // Цепочка предков окна для живого ховера прицела (этап 4): только подъём
    // по GetParent, без перечисления детей. Полное дерево строится после
    // захвата в фоне (MainWindow.OnProbeLocked).
    public static WindowNode BuildAncestorChain(IntPtr hwnd)
    {
        var chain = new List<IntPtr>();
        for (var cur = hwnd; cur != IntPtr.Zero && chain.Count < 64; cur = NativeMethods.GetParent(cur))
        {
            chain.Add(cur);
            if (NativeMethods.GetParent(cur) == IntPtr.Zero)
                break;
        }
        chain.Reverse();
        WindowNode? root = null;
        WindowNode? prev = null;
        foreach (var h in chain)
        {
            var style = (uint)NativeMethods.GetWindowLong32(h, NativeMethods.GWL_STYLE);
            var node = new WindowNode
            {
                Hwnd = h,
                ClassName = ClassNameOf(h),
                Title = TitleOf(h),
                IsPopup = IsPopupWindow(h, style, ClassNameOf(h)),
                Parent = prev,
            };
            if (prev is not null)
                prev.Children.Add(node);
            root ??= node;
            prev = node;
        }
        return root ?? new WindowNode { Hwnd = hwnd, ClassName = ClassNameOf(hwnd) };
    }

    public static bool HasChildWindows(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && NativeMethods.GetWindow(hwnd, NativeMethods.GW_CHILD) != IntPtr.Zero;

    public static CapturedProcessAvailability GetCapturedProcessAvailability(WindowElement? info)
    {
        if (info is null || info.ProcessId == 0)
            return CapturedProcessAvailability.NotFound;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(checked((int)info.ProcessId));
            // A PID can be reused by another executable. In that case the
            // captured process is gone even though GetProcessById succeeded.
            if (!IsSameCapturedProcess(process, info))
                return CapturedProcessAvailability.NotFound;
            if (process.HasExited)
                return CapturedProcessAvailability.Exited;
            return CapturedProcessAvailability.Alive;
        }
        catch (ArgumentException)
        {
            return CapturedProcessAvailability.NotFound;
        }
        catch (InvalidOperationException)
        {
            return CapturedProcessAvailability.NotFound;
        }
        catch (OverflowException)
        {
            return CapturedProcessAvailability.NotFound;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Access denied is not evidence that the target exited.
            return CapturedProcessAvailability.Unknown;
        }
        catch
        {
            return CapturedProcessAvailability.Unknown;
        }
    }

    private static bool IsSameCapturedProcess(System.Diagnostics.Process process, WindowElement info)
    {
        if (string.IsNullOrWhiteSpace(info.ExeName))
            return true;
        try
        {
            var expected = Path.GetFileNameWithoutExtension(info.ExeName) ?? "";
            var actual = process.ProcessName ?? "";
            return expected.Length == 0 || actual.Length == 0 ||
                   string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            // If the identity cannot be queried, do not destroy a valid snapshot.
            return true;
        }
    }

    public static string ProcessExeOf(uint pid)
    {
        var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero)
            return "";
        try
        {
            var buffer = new StringBuilder(32768);
            uint size = (uint)buffer.Capacity;
            if (!NativeMethods.QueryFullProcessImageNameW(handle, 0, buffer, ref size))
                return "";
            var path = buffer.ToString(0, (int)size);
            return Path.GetFileName(path);
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
    }

    private static readonly ConcurrentDictionary<uint, string> ArchCache = new();

    public static string ProcessArchOf(uint pid)
    {
        if (ArchCache.TryGetValue(pid, out var cached))
            return cached;
        var fallback = Environment.Is64BitProcess ? "x64" : "x86";
        string arch;
        var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero)
        {
            arch = fallback;
        }
        else
        {
            try
            {
                if (!NativeMethods.IsWow64Process2(handle, out var processMachine, out var nativeMachine))
                    arch = fallback;
                else if (nativeMachine == 0x014C)
                    arch = "x86";
                else
                    arch = processMachine == 0 ? "x64" : "x86";
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }
        }
        if (ArchCache.Count > 4096)
            ArchCache.Clear();
        ArchCache[pid] = arch;
        return arch;
    }

    public static bool MatchesStudioArch(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return false;
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        return pid != 0 && string.Equals(ProcessArchOf(pid), PatchPaths.Arch, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsPopupWindow(IntPtr hwnd, uint style, string className)
    {
        if ((style & NativeMethods.WS_CHILD) != 0)
            return false;
        if (NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) != IntPtr.Zero)
            return true;
        if (className.Equals("#32768", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("tooltips_class32", StringComparison.OrdinalIgnoreCase))
            return true;
        return NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT) != hwnd;
    }

    // Windows parks minimized windows near (-32000, -32000): every screen
    // coordinate of the subtree carries that offset. Such rects are real
    // API results but useless as geometry — never persist or display them
    // as window position. Real multi-monitor layouts never reach -31000.
    public static bool IsParkedRect(NativeMethods.RECT rect) =>
        IsParkedRect(rect.Left, rect.Top);

    public static bool IsParkedRect(int left, int top) =>
        left <= -31000 && top <= -31000;

    public static NativeMethods.RECT WindowRect(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
            return default;
        var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        if (root == hwnd &&
            NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
                out var frame, System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.RECT>()) == 0)
        {
            return frame;
        }
        NativeMethods.GetWindowRect(hwnd, out var rect);
        return rect;
    }

    public static uint ExStyleOf(IntPtr hwnd)
    {
        try { return unchecked((uint)NativeMethods.GetWindowLong32(hwnd, NativeMethods.GWL_EXSTYLE)); }
        catch { return 0; /* окно закрылось */ }
    }

    public static WindowElement Describe(IntPtr hwnd)
    {
        var style = (uint)NativeMethods.GetWindowLong32(hwnd, NativeMethods.GWL_STYLE);
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        var cls = ClassNameOf(hwnd);
        var rect = WindowRect(hwnd);
        var rootOwner = RootOwnerOf(hwnd);
        var isPopup = IsPopupWindow(hwnd, style, cls);
        return new WindowElement
        {
            Hwnd = hwnd,
            ClassName = cls,
            Title = TitleOf(hwnd),
            ProcessId = pid,
            ExeName = ProcessExeOf(pid),
            ProcessArch = ProcessArchOf(pid),
            Rect = rect,
            HighlightRect = rect,
            RootOwnerHwnd = rootOwner,
            IsPopup = isPopup,
            Style = style,
            ExStyle = ExStyleOf(hwnd),
            ParentClassName = ClassNameOf(NativeMethods.GetParent(hwnd)),
        };
    }

    public static WindowNode BuildTree(IntPtr rootOwner, IntPtr selectedHwnd)
    {
        var root = rootOwner != IntPtr.Zero ? rootOwner : selectedHwnd;
        var node = BuildNode(root, null, selectedHwnd, new HashSet<IntPtr>(), null, 0);
        return node ?? new WindowNode { Hwnd = root, ClassName = ClassNameOf(root) };
    }

    // Независимые корневые окна захваченного процесса: каждое живёт в дереве
    // своей группой. Окна с владельцем (попапы, диалоги, меню) корнями не
    // считаются — они ветвь своего владельца и попадают в его группу. Порядок:
    // текущий захваченный корень, затем остальные в z-порядке (как перечисляет
    // система), чтобы порядок групп в дереве был стабильным.
    public static List<WindowElement> EnumerateTargetWindows(uint processId, IntPtr primary)
    {
        var found = new List<WindowElement>();
        if (processId == 0)
            return found;
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (IsOwnWindow(hwnd))
                return true;
            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid != processId)
                return true;
            // Окно с владельцем — не отдельная цель, а часть чужой группы.
            if (NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) != IntPtr.Zero)
                return true;
            if (!NativeMethods.IsWindowVisible(hwnd))
                return true;
            var style = (uint)NativeMethods.GetWindowLong32(hwnd, NativeMethods.GWL_STYLE);
            if ((style & NativeMethods.WS_CHILD) != 0)
                return true;
            var rect = WindowRect(hwnd);
            // Свёрнутая цель и служебные окна нулевого размера группами не
            // становятся: геометрия у них мусорная, дерево строить не из чего.
            if (rect.Right - rect.Left <= 0 || rect.Bottom - rect.Top <= 0)
                return true;
            found.Add(Describe(hwnd));
            return true;
        }, IntPtr.Zero);
        // Основной корень впереди, остальные — в порядке перечисления:
        // сортировка не нужна и не должна быть нестабильной.
        var primaryElement = found.FirstOrDefault(e => e.Hwnd == primary);
        if (primaryElement is not null)
        {
            found.Remove(primaryElement);
            found.Insert(0, primaryElement);
        }
        return found;
    }

    private static WindowNode? BuildNode(IntPtr hwnd, WindowNode? parent, IntPtr selectedHwnd,
        HashSet<IntPtr> added, Dictionary<IntPtr, List<IntPtr>>? ownedPopups, int depth)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd) || added.Count >= MaxNodes ||
            depth > 64 || !added.Add(hwnd))
        {
            return null;
        }

        // Все элементы окна целиком, включая невидимые:
        // видимость показана маркером, скрытые ветки сворачиваются в дереве.
        var cls = ClassNameOf(hwnd);
        var style = (uint)NativeMethods.GetWindowLong32(hwnd, NativeMethods.GWL_STYLE);
        var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        // Полные данные узла (стиль, прямоугольник, control id) — для карты
        // и офлайн-карточки. Окно может закрыться прямо во время обхода,
        // поэтому всё, кроме стиля, снимается с защитой (нули вместо падения).
        uint exStyle = 0;
        var rect = new NativeMethods.RECT();
        var controlId = 0;
        try
        {
            exStyle = unchecked((uint)NativeMethods.GetWindowLong32(hwnd, NativeMethods.GWL_EXSTYLE));
            NativeMethods.GetWindowRect(hwnd, out rect);
            controlId = NativeMethods.GetDlgCtrlID(hwnd);
        }
        catch
        {
            // Окно умерло посреди обхода: узел останется с частичными данными.
        }
        var node = new WindowNode
        {
            Hwnd = hwnd,
            ClassName = cls,
            Title = TitleOf(hwnd),
            IsPopup = IsPopupWindow(hwnd, style, cls),
            Parent = parent,
            Style = style,
            ExStyle = exStyle,
            Rect = rect,
            ControlId = controlId,
        };

        foreach (var child in DirectChildren(hwnd))
        {
            var childNode = BuildNode(child, node, selectedHwnd, added, ownedPopups, depth + 1);
            if (childNode is not null)
                node.Children.Add(childNode);
        }

        // Popup-меню и дропдауны не являются WS_CHILD: показываем их веткой под владельцем.
        if (depth <= 32)
        {
            ownedPopups ??= CollectOwnedPopups(root, added);
            if (ownedPopups.TryGetValue(hwnd, out var popups))
            {
                foreach (var popup in popups)
                {
                    var popupNode = BuildNode(popup, node, selectedHwnd, added, ownedPopups, depth + 1);
                    if (popupNode is not null)
                        node.Children.Add(popupNode);
                }
            }
        }
        return node;
    }

    // The tree structure is a snapshot: closing one HWND must not rebuild it
    // and lose the other captured elements — destroyed branches keep the red
    // missing marker. Visibility, unlike structure, is live: every refresh
    // recomputes shown/hidden from IsWindowVisible (effective visibility:
    // own WS_VISIBLE and every ancestor shown), so windows the target shows
    // or hides itself change their eye/marker within one timer tick. HWND
    // reuse is covered the same way — a recreated window leaves "missing".
    public static void RefreshWindowTreeAvailability(WindowNode? root, bool forceUnavailable = false)
    {
        if (root is null)
            return;
        RefreshWindowTreeAvailabilityCore(root, forceUnavailable, !forceUnavailable);
    }

    private static void RefreshWindowTreeAvailabilityCore(WindowNode node, bool ancestorUnavailable, bool ancestorShown)
    {
        // Контейнер групп окном не является: своего маркера у него нет, а дети
        // наследуют состояние предка как обычно (в том числе после закрытия
        // одной группы — остальные группы остаются живыми).
        if (node.IsGroupContainer)
        {
            node.VisibilityKind = "visible";
            foreach (var child in node.Children)
                RefreshWindowTreeAvailabilityCore(child, ancestorUnavailable, ancestorShown);
            return;
        }
        var exists = !ancestorUnavailable && NativeMethods.IsWindow(node.Hwnd);
        var shown = false;
        if (!exists)
        {
            node.VisibilityKind = "missing";
        }
        else
        {
            shown = ancestorShown && NativeMethods.IsWindowVisible(node.Hwnd);
            node.VisibilityKind = shown ? "visible" : "hidden";
        }
        foreach (var child in node.Children)
            RefreshWindowTreeAvailabilityCore(child, !exists, shown);
    }

    public static void MarkWindowTreeUnavailable(WindowNode? root)
    {
        if (root is null)
            return;
        // Контейнер леса — не окно: своего маркера у него нет, дети получают
        // красный как обычно.
        if (!root.IsGroupContainer)
            root.VisibilityKind = "missing";
        foreach (var child in root.Children)
            MarkWindowTreeUnavailable(child);
    }

    private static IEnumerable<IntPtr> DirectChildren(IntPtr hwnd)
    {
        var result = new List<IntPtr>();
        for (var child = NativeMethods.GetWindow(hwnd, NativeMethods.GW_CHILD);
             child != IntPtr.Zero;
             child = NativeMethods.GetWindow(child, NativeMethods.GW_HWNDNEXT))
        {
            result.Add(child);
        }
        return result;
    }

    private static Dictionary<IntPtr, List<IntPtr>> CollectOwnedPopups(IntPtr root, HashSet<IntPtr> added)
    {
        var map = new Dictionary<IntPtr, List<IntPtr>>();
        NativeMethods.GetWindowThreadProcessId(root, out var rootPid);
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (hwnd == root || added.Contains(hwnd) ||
                IsOwnWindow(hwnd) || NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) == IntPtr.Zero)
                return true;
            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid != rootPid)
                return true;
            var owner = NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER);
            if (!map.TryGetValue(owner, out var list))
                map[owner] = list = [];
            list.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        return map;
    }

    public static void Repaint(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
            return;
        NativeMethods.RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero,
            // Этап 4: трасса должна видеть WM_ERASEBKGND (ERASE|FRAME).
            // БЕЗ UPDATENOW: синхронная перерисовка из UI-потока студии ждёт
            // paint цели — зависший/зацикленный paint цели вешал студию
            // намертво (репорт по этапу 4). Асинхронный invalidate цель
            // обработает в своём pump'е; у трассы есть своя пауза ожидания.
            NativeMethods.RDW_INVALIDATE |
            NativeMethods.RDW_ALLCHILDREN | NativeMethods.RDW_ERASE | NativeMethods.RDW_FRAME);
    }
}
