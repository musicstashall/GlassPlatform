using System.Collections.Concurrent;
using System.Text;
using GlassSettings.Core.Registry;

namespace GlassSettings.Services;

/// <summary>
/// Фоновый сервис автоматического формирования текстовых отчётов (<c>*.report.txt</c>)
/// при появлении новых минидампов в каталогах платформы и WER, когда включены
/// главный переключатель отчётов и разрешение на автоматическое формирование.
/// </summary>
public sealed class CrashDumpAutoReportService : IDisposable
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _workerGate = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileSystemWatcher> _watchers = [];
    private CancellationTokenSource? _cts;
    private DateTime _activatedUtc;
    private bool _disposed;

    public void Start()
    {
        GlassSettingsRegistry.CrashReportSettingsChanged += OnSettingsChanged;
        ApplyCurrentSettings();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        GlassSettingsRegistry.CrashReportSettingsChanged -= OnSettingsChanged;
        StopWatchers();
        _workerGate.Dispose();
    }

    private void OnSettingsChanged(object? sender, EventArgs e) => ApplyCurrentSettings();

    private void ApplyCurrentSettings()
    {
        var opts = GlassSettingsRegistry.ReadCrashReportOptions();
        if (opts.Enabled && opts.AutoGenerateOnCrash)
            StartWatchers();
        else
            StopWatchers();
    }

    private void StartWatchers()
    {
        lock (_gate)
        {
            if (_disposed || _watchers.Count > 0)
                return;

            _cts = new CancellationTokenSource();
            _activatedUtc = DateTime.UtcNow;

            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var platform = CrashDumpCatalog.ResolvePlatformFolder();
            if (!string.IsNullOrWhiteSpace(platform))
                folders.Add(platform);
            var system = CrashDumpCatalog.ResolveSystemFolder();
            if (!string.IsNullOrWhiteSpace(system))
                folders.Add(system);

            foreach (var folder in folders)
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    var watcher = new FileSystemWatcher(folder, "*.dmp")
                    {
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.LastWrite,
                        IncludeSubdirectories = false,
                        EnableRaisingEvents = true,
                    };
                    watcher.Created += OnDumpFileEvent;
                    watcher.Renamed += OnDumpFileRenamed;
                    _watchers.Add(watcher);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"CrashDumpAutoReportService watcher failed for '{folder}': {ex.Message}");
                }
            }
        }
    }

    private void StopWatchers()
    {
        CancellationTokenSource? oldCts;
        List<FileSystemWatcher> oldWatchers;
        lock (_gate)
        {
            oldCts = _cts;
            _cts = null;
            oldWatchers = [.. _watchers];
            _watchers.Clear();
        }

        try { oldCts?.Cancel(); } catch { }
        oldCts?.Dispose();

        foreach (var w in oldWatchers)
        {
            try
            {
                w.EnableRaisingEvents = false;
                w.Created -= OnDumpFileEvent;
                w.Renamed -= OnDumpFileRenamed;
                w.Dispose();
            }
            catch
            {
            }
        }
    }

    private void OnDumpFileEvent(object sender, FileSystemEventArgs e) => EnqueueDump(e.FullPath);

    private void OnDumpFileRenamed(object sender, RenamedEventArgs e)
    {
        if (e.FullPath.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase))
            EnqueueDump(e.FullPath);
    }

    private void EnqueueDump(string dumpPath)
    {
        if (string.IsNullOrWhiteSpace(dumpPath))
            return;
        if (!_inFlight.TryAdd(dumpPath, 0))
            return;

        CancellationToken token;
        DateTime activatedUtc;
        lock (_gate)
        {
            if (_disposed || _cts is null)
            {
                _inFlight.TryRemove(dumpPath, out _);
                return;
            }
            token = _cts.Token;
            activatedUtc = _activatedUtc;
        }

        _ = Task.Run(() => ProcessDumpAsync(dumpPath, activatedUtc, token), token);
    }

    private async Task ProcessDumpAsync(string dumpPath, DateTime activatedUtc, CancellationToken ct)
    {
        try
        {
            // Ждём завершения записи дампа на диск (стабилизация размера файла).
            if (!await WaitForFileStableAsync(dumpPath, ct).ConfigureAwait(false))
                return;

            var info = new FileInfo(dumpPath);
            if (!info.Exists || info.Length < 64)
                return;
            if (info.LastWriteTimeUtc < activatedUtc.AddSeconds(-5))
                return;

            var reportPath = CrashDumpReportService.GetDefaultReportFilePath(dumpPath);
            if (File.Exists(reportPath))
                return;

            await _workerGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var options = GlassSettingsRegistry.ReadCrashReportOptions();
                if (!options.Enabled || !options.AutoGenerateOnCrash)
                    return;
                if (File.Exists(reportPath))
                    return;

                var result = await CrashDumpReportService.GenerateReportAsync(dumpPath, options, null, ct)
                    .ConfigureAwait(false);
                if (result.Succeeded && !string.IsNullOrWhiteSpace(result.ReportText))
                {
                    await File.WriteAllTextAsync(
                        reportPath,
                        result.ReportText,
                        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                        ct).ConfigureAwait(false);
                }
            }
            finally
            {
                _workerGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"CrashDumpAutoReportService failed for '{dumpPath}': {ex.Message}");
        }
        finally
        {
            _inFlight.TryRemove(dumpPath, out _);
        }
    }

    private static async Task<bool> WaitForFileStableAsync(string path, CancellationToken ct)
    {
        long previousLength = -1;
        for (var i = 0; i < 12; i++)
        {
            await Task.Delay(500, ct).ConfigureAwait(false);
            if (!File.Exists(path))
                return false;

            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var len = fs.Length;
                if (len > 0 && len == previousLength)
                    return true;
                previousLength = len;
            }
            catch (IOException)
            {
                previousLength = -1;
            }
        }

        return previousLength > 0;
    }
}
