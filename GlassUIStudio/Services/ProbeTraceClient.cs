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

// Сырая запись сессионной трассы (этап 2): rect/color/theme + caller/session/handled.
public sealed record TraceRawEntry(
    string Api,
    int Left, int Top, int Right, int Bottom,
    uint Color, int Part, int State,
    long CallerModuleBase, uint CallerOffset,
    uint SessionId, bool HandledByPlatform, string Caller = "", bool SessionFromGetDc = false);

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
    public IReadOnlyList<string> BackgroundModes { get; } = ["opaqueBlack", "alphaBrush"];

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

    public bool SupportsAlphaText => GlassPatchCatalog.FindHook(Api)?.AlphaText == true;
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

    public bool IsBackground =>
        string.Equals(GlassPatchCatalog.FindHook(Api)?.Role, "background", StringComparison.OrdinalIgnoreCase);

    public string Detail
    {
        get
        {
            if (IsSessionHeader)
                return HeaderText;
            var text = IsBackground
                ? $"{Caller} ×{Count} [{Mode ?? "opaqueBlack"}] · {Sample}"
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

public sealed record TraceResult(bool Ok, string Error, IReadOnlyList<TraceEventInfo> Events);

/// <summary>
/// Injects GlassUIStudio.Probe into the target process and requests an API trace
/// for one HWND over a per-process named pipe. Agent stays loaded and reconnects
/// when Studio reopens; hooks are active only during a trace request.
/// </summary>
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

    // GetProcAddress has no A/W variants; ExactSpelling avoids probing GetProcAddressW.
    [DllImport("kernel32.dll", EntryPoint = "GetProcAddress", CharSet = CharSet.Ansi,
        ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private NamedPipeServerStream? _pipe;
    private uint _pid;

    public async Task<TraceResult> TraceAsync(uint pid, string arch, IntPtr hwnd, int durationMs = 900,
        CancellationToken ct = default)
    {
        if (!string.Equals(arch, PatchPaths.Arch, StringComparison.OrdinalIgnoreCase))
            return new TraceResult(false,
                $"architecture mismatch: studio {PatchPaths.Arch} cannot trace {arch} target", []);
        // Последняя линия обороны: GlassCore в процессе — Probe не инжектим
        // (две копии Detours в цепочке портят вызовы; дамп 86976).
        if (PlatformLauncher.HasGlassCoreLoaded(pid))
            return new TraceResult(false,
                "platform present (GlassCore loaded): probe injection refused, use session trace", []);
        await _gate.WaitAsync(ct);
        try
        {
            var connectError = await EnsureConnectedAsync(pid, arch, ct);
            if (connectError is not null)
                return new TraceResult(false, connectError, []);

            var request = $"{{\"cmd\":\"trace\",\"hwnd\":{hwnd.ToInt64()},\"durationMs\":{durationMs}}}";
            await WriteMessageAsync(_pipe!, request, ct);
            var response = await ReadMessageAsync(_pipe!, ct);
            StudioLog.Info($"probe trace response pid={pid} hwnd=0x{hwnd.ToInt64():X} bytes={response.Length}");
            using var doc = JsonDocument.Parse(response);
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            {
                var err = root.TryGetProperty("error", out var e) ? e.GetString() : "trace failed";
                return new TraceResult(false, err ?? "trace failed", []);
            }
            var events = new List<TraceEventInfo>();
            if (root.TryGetProperty("events", out var evs) && evs.ValueKind == JsonValueKind.Array)
            {
                foreach (var ev in evs.EnumerateArray())
                {
                    var api = ev.TryGetProperty("api", out var a) ? a.GetString() ?? "" : "";
                    var caller = ev.TryGetProperty("caller", out var c) ? c.GetString() ?? "" : "";
                    var count = ev.TryGetProperty("count", out var n) ? n.GetInt32() : 0;
                    var sample = ev.TryGetProperty("sample", out var s) ? s.GetString() ?? "" : "";
                    events.Add(new TraceEventInfo(api, caller, count, sample));
                }
            }
            return new TraceResult(true, "", events);
        }
        catch (Exception ex)
        {
            // Раньше фильтр пропускал прочие исключения (например, форму JSON)
            // наружу с потерей стека. Теперь любой сбой трассы — в crash log.
            App.LogCrash("ProbeTraceClient.TraceAsync", ex);
            StudioLog.Error($"probe trace failed pid={pid}: {ex}");
            await DisconnectAsync();
            return new TraceResult(false, ex.Message, []);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await DisconnectAsync();
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    private async Task DisconnectAsync()
    {
        if (_pipe is null)
            return;
        try
        {
            if (_pipe.IsConnected)
            {
                await WriteMessageAsync(_pipe, "{\"cmd\":\"quit\"}", CancellationToken.None);
            }
        }
        catch
        {
            // target may already be gone
        }
        _pipe.Dispose();
        _pipe = null;
        _pid = 0;
    }

    private async Task<string?> EnsureConnectedAsync(uint pid, string arch, CancellationToken ct)
    {
        if (_pipe is not null && _pipe.IsConnected && _pid == pid)
            return null;
        await DisconnectAsync();

        var dll = FindProbeDll(arch);
        if (dll is null)
            return "probe agent GlassUIStudio.Probe.dll not found near studio";
        if (!File.Exists(dll))
            return "probe agent is missing: " + dll;

        var pipeName = $"GlassUIStudio.Probe.{pid}";
        var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        var waitTask = server.WaitForConnectionAsync(timeout.Token);
        // Инжекция синхронная (WaitForSingleObject до 5 с): на UI-потоке это
        // мгновенное зависание студии при старте трассы — только в пул.
        var injectError = await Task.Run(() => InjectDll(pid, dll));
        if (injectError is not null)
        {
            server.Dispose();
            return injectError;
        }
        try
        {
            await waitTask;
        }
        catch (OperationCanceledException)
        {
            server.Dispose();
            return "probe agent did not connect to pipe (target protected or injection blocked?)";
        }
        _pipe = server;
        _pid = pid;
        StudioLog.Info($"probe agent connected pid={pid} arch={arch} dll={dll}");
        return null;
    }

    private static string? FindProbeDll(string arch)
    {
        if (!string.Equals(arch, PatchPaths.Arch, StringComparison.OrdinalIgnoreCase))
            return null;
        // x64/x86 — разные продукты в разных каталогах: имя одно, без разрядности.
        var fileName = "GlassUIStudio.Probe.dll";
        var baseDir = AppContext.BaseDirectory;
        var candidate = Path.Combine(baseDir, fileName);
        return File.Exists(candidate) ? candidate : null;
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

    private static async Task WriteMessageAsync(Stream stream, string text, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(text);
        var header = BitConverter.GetBytes((uint)body.Length);
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    private static async Task<string> ReadMessageAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        var size = BitConverter.ToUInt32(header, 0);
        if (size == 0 || size > 1024 * 1024)
            throw new IOException("invalid probe response size");
        var body = new byte[size];
        await stream.ReadExactlyAsync(body, ct);
        return Encoding.UTF8.GetString(body);

        // unreachable
    }
}
