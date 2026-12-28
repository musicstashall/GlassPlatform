using System.Text.RegularExpressions;
using Microsoft.UI.Dispatching;

namespace GlassSettings.Services;

/// <summary>
/// Уведомления о новых автоотчётах платформы (нативный путь HostCrashAutoReport).
/// Следит за каталогом отчётов; тост показывается только для свежих отчётов
/// БЕЗ companion — ручная генерация через диалог companion пишет и повторно
/// не уведомляется. Нативный фильтр причастности (этап 4) уже отсёк дампы,
/// где Glass-модулей в процессе не было, поэтому сам факт тоста означает
/// «платформа была инжектнута в упавший процесс». Кнопка тоста добавляет
/// процесс в BlockList (исключения платформы).
/// </summary>
public sealed class CrashAutoReportNotifyService : IDisposable
{
    private static readonly Regex NativeReportNameRegex = new(
        @"^(.+\.exe)\.\d+$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly object _gate = new();
    private readonly HashSet<string> _seenReports = new(StringComparer.OrdinalIgnoreCase);
    private CrashDumpFolderWatcher? _watcher;
    private bool _disposed;

    public void Start(DispatcherQueue dispatcherQueue)
    {
        lock (_gate)
        {
            if (_disposed || _watcher is not null)
                return;

            PrimeSeenReports();

            _watcher = new CrashDumpFolderWatcher(dispatcherQueue);
            _watcher.Changed += OnReportsFolderChanged;
            _watcher.Start(CrashReportCatalog.ResolveReportsFolder(), CrashReportCatalog.SearchPattern);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_watcher is not null)
            {
                _watcher.Changed -= OnReportsFolderChanged;
                _watcher.Dispose();
                _watcher = null;
            }
        }
    }

    private void PrimeSeenReports()
    {
        try
        {
            var folder = CrashReportCatalog.ResolveReportsFolder();
            if (!Directory.Exists(folder))
                return;
            foreach (var path in Directory.EnumerateFiles(folder, CrashReportCatalog.SearchPattern))
                _seenReports.Add(path);
        }
        catch
        {
            // Каталог ещё не создан — watcher создаст при Start.
        }
    }

    private void OnReportsFolderChanged(object? sender, EventArgs e)
    {
        List<string> fresh;
        lock (_gate)
        {
            if (_disposed)
                return;

            fresh = [];
            try
            {
                var folder = CrashReportCatalog.ResolveReportsFolder();
                if (!Directory.Exists(folder))
                    return;
                foreach (var path in Directory.EnumerateFiles(folder, CrashReportCatalog.SearchPattern))
                {
                    if (_seenReports.Add(path))
                        fresh.Add(path);
                }
            }
            catch
            {
                return;
            }
        }

        foreach (var path in fresh)
            NotifyIfAutoReport(path);
    }

    private static void NotifyIfAutoReport(string reportPath)
    {
        try
        {
            // Ручные отчёты (диалог) имеют companion — не уведомляем повторно.
            if (File.Exists(CrashReportCatalog.GetCompanionJsonPath(reportPath)))
                return;

            var exeName = TryExtractExeName(reportPath);
            WindowsNotificationService.TryNotifyCrashReportGenerated(reportPath, summary: null, excludeExeName: exeName);
        }
        catch
        {
            // Тост — ancillary: падение уведомления не должно ломать watcher.
        }
    }

    /// <summary>
    /// Имя exe из нативного имени отчёта "{Exe}.exe.{pid}.report.txt".
    /// Имена чужих guard'ов (eh_...) RPC не разбираются — кнопка исключения
    /// тогда не добавляется, тост остаётся с Open/Open folder.
    /// </summary>
    private static string? TryExtractExeName(string reportPath)
    {
        var name = Path.GetFileName(reportPath);
        const string suffix = ".report.txt";
        if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            name = name[..^suffix.Length];

        var match = NativeReportNameRegex.Match(name);
        if (!match.Success)
            return null;

        var candidate = match.Groups[1].Value;
        return WindowsNotificationService.IsValidExcludeProcessName(candidate) ? candidate : null;
    }
}
