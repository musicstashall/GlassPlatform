using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Runtime.CompilerServices;
using GlassUIStudio.Models;
using Microsoft.UI.Xaml.Media;

namespace GlassUIStudio.Services;

public sealed record TraceEventInfo(string Api, string Caller, int Count, string Sample, bool HandledByPlatform = false);

// Сырая запись сессионной трассы (этап 2): rect/color/theme + caller/session/handled.
public sealed record TraceRawEntry(
    string Api,
    int Left, int Top, int Right, int Bottom,
    uint Color, int Part, int State,
    long CallerModuleBase, uint CallerOffset,
    uint SessionId, bool HandledByPlatform, string Caller = "");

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
    public static IReadOnlyList<string> BackgroundModes { get; } = ["opaqueBlack", "alphaBrush"];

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
        }
    }

    // Заголовок paint-сессии в списке (не строка вызова): группировка зеркалит
    // платформенный PaintDispatcher (сессия BeginPaint/GetDC -> хуки -> тела).
    public bool IsSessionHeader { get; set; }
    public string HeaderText { get; set; } = "";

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
        }
    }

    // Условия перехвата (BWM-пресет по API), действуют при AlphaText.
    private GlassPatchHookConditions? _conditions;
    public GlassPatchHookConditions? Conditions
    {
        get => _conditions;
        set
        {
            if (ReferenceEquals(_conditions, value))
                return;
            _conditions = value;
            OnPropertyChanged(nameof(Detail));
        }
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
            if (!IsBackground && AlphaText)
            {
                text += " [alphaText]";
                if (Conditions is { } c)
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
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException
                                       or UnauthorizedAccessException or JsonException)
        {
            StudioLog.Error($"probe trace failed pid={pid}: {ex.Message}");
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
        var injectError = InjectDll(pid, dll);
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
