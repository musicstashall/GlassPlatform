using System.Runtime.InteropServices;
using System.Text;

namespace GlassSettings.Services;

/// <summary>Временная диагностика file drop, включая Release. Без имён/путей пользовательских файлов.</summary>
internal sealed class FeedbackDropTrace : IDisposable
{
    private static readonly object FileLock = new();
    private const long MaxBytes = 2 * 1024 * 1024;
    private readonly string _session = Guid.NewGuid().ToString("N")[..8];
    private readonly Dictionary<string, string> _last = new();
    private readonly Dictionary<string, long> _counts = new();
    private bool _disposed;

    public static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GlassPlatform", "Logs", "GlassSettings-feedback-drop.log");

    public FeedbackDropTrace()
    {
        Write("session.begin", $"pid={Environment.ProcessId} arch={RuntimeInformation.ProcessArchitecture} " +
            $"version={typeof(FeedbackDropTrace).Assembly.GetName().Version} os={Environment.OSVersion.Version} elevated={IsUserAnAdmin()}");
    }

    public void Write(string stage, string detail)
    {
        if (_disposed)
            return;
        var line = $"{DateTime.UtcNow:O} [GlassSettings][FeedbackDrop] session={_session} {stage} {detail}";
        System.Diagnostics.Debug.WriteLine(line);
        try
        {
            lock (FileLock)
            {
                var path = LogPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length >= MaxBytes)
                    File.Move(path, path + ".previous", overwrite: true);
                File.AppendAllText(path, line + Environment.NewLine, new UTF8Encoding(false));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            System.Diagnostics.Debug.WriteLine($"FeedbackDrop log unavailable: {ex.GetType().Name} hr=0x{ex.HResult:X8}");
        }
    }

    // DragOver часто приходит на каждом движении мыши: считаем все события, пишем только смену состояния.
    public void Changed(string stage, string detail)
    {
        if (_disposed)
            return;
        _counts[stage] = _counts.GetValueOrDefault(stage) + 1;
        if (_last.TryGetValue(stage, out var previous) && previous == detail)
            return;
        _last[stage] = detail;
        Write(stage, detail);
    }

    public void Error(string stage, Exception error) =>
        Write(stage, $"exception={error.GetType().FullName} hr=0x{error.HResult:X8}");

    [DllImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsUserAnAdmin();

    public void Dispose()
    {
        if (_disposed)
            return;
        foreach (var (stage, count) in _counts)
            Write("event.count", $"stage={stage} count={count}");
        Write("session.end", "closed=true");
        _disposed = true;
    }
}
