using System.Diagnostics;
#if DEBUG
using System.Runtime.InteropServices;
#endif

namespace GlassSettings.Services;

/// <summary>Диагностика file drop только в Debug → окно «Вывод» Visual Studio. Без записи файлов.</summary>
internal sealed class FeedbackDropTrace : IDisposable
{
#if DEBUG
    private readonly string _session = Guid.NewGuid().ToString("N")[..8];
    private readonly Dictionary<string, string> _last = new();
    private readonly Dictionary<string, long> _counts = new();
    private bool _disposed;
#endif

    public FeedbackDropTrace()
    {
#if DEBUG
        Write("session.begin", $"pid={Environment.ProcessId} arch={RuntimeInformation.ProcessArchitecture} " +
            $"version={typeof(FeedbackDropTrace).Assembly.GetName().Version} os={Environment.OSVersion.Version} elevated={IsUserAnAdmin()}");
#endif
    }

    [Conditional("DEBUG")]
    public void Write(string stage, string detail)
    {
#if DEBUG
        if (_disposed)
            return;
        Debug.WriteLine($"{DateTime.UtcNow:O} [GlassSettings][FeedbackDrop] session={_session} {stage} {detail}");
#endif
    }

    // DragOver часто приходит на каждом движении мыши: считаем все события, пишем только смену состояния.
    [Conditional("DEBUG")]
    public void Changed(string stage, string detail)
    {
#if DEBUG
        if (_disposed)
            return;
        _counts[stage] = _counts.GetValueOrDefault(stage) + 1;
        if (_last.TryGetValue(stage, out var previous) && previous == detail)
            return;
        _last[stage] = detail;
        Write(stage, detail);
#endif
    }

    [Conditional("DEBUG")]
    public void Error(string stage, Exception error)
    {
#if DEBUG
        Write(stage, $"exception={error.GetType().FullName} hr=0x{error.HResult:X8}");
#endif
    }

#if DEBUG
    [DllImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsUserAnAdmin();
#endif

    public void Dispose()
    {
#if DEBUG
        if (_disposed)
            return;
        foreach (var (stage, count) in _counts)
            Write("event.count", $"stage={stage} count={count}");
        Write("session.end", "closed=true");
        _disposed = true;
#endif
    }
}
