using System.Text.RegularExpressions;
using Microsoft.UI.Dispatching;

namespace GlassSettings.Services;

/// <summary>
/// Уведомления о новых автоотчётах платформы (нативный путь HostCrashAutoReport).
/// Следит за каталогом отчётов; тост показывается только для свежих отчётов,
/// сформированных автоматически хостовым процессом, — точная пара строк
/// заголовка и Collector в начале файла (см. IsHostAutoReport). Ручная генерация
/// пользователем в GlassSettings такой строки не пишет и не уведомляется.
/// Нативный фильтр пропускает только дампы с полным инвентарем без Glass-модулей.
/// Тост подтверждает автоматическую генерацию хостовым коллектором, но не доказывает
/// инъекцию или участие Glass-модуля в exception path: Unknown inventory также может
/// привести к отчёту. Кнопка тоста добавляет процесс в BlockList (исключения платформы).
/// </summary>
public sealed class CrashAutoReportNotifyService : IDisposable
{
    private static readonly Regex NativeReportNameRegex = new(
        @"^(.+\.exe)\.\d+$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Маркер хост-автоотчёта: вторую строку пишет только нативный коллектор
    // GlassSettings.Native (GlassSettings_GenerateCrashReportFileV1), который
    // запускает хостовый процесс через rundll32. Managed-отчёты ручной
    // генерации в GlassSettings такой строки не содержат.
    private const string HostReportHeaderLine = "GLASS PLATFORM CRASH REPORT (v1)";
    private const string HostCollectorLine =
        "Collector: GlassSettings.Native (GlassSettings_GenerateCrashReportFileV1)";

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
            // Уведомляем только об автоотчётах хостового процесса. Ручные
            // отчёты, сформированные пользователем в GlassSettings, не
            // уведомляем: у них нет строки Collector нативного коллектора.
            // Companion здесь больше не маркер ручной генерации (диалог его
            // не пишет, а удаляет как legacy), поэтому его не используем.
            if (!IsHostAutoReport(reportPath))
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
    /// Признак автоотчёта хостового процесса: в шапке файла нативный коллектор
    /// GlassSettings.Native пишет точный заголовок и строку Collector (первые две строки отчёта).
    /// Управляемые отчёты ручной генерации такую пару строк не содержат. Читаем только
    /// две строки шапки, не ищем маркер в произвольном тексте отчёта; сбой чтения —
    /// не автоотчёт (fail-closed: тост не показываем, чтобы вручную созданный
    /// отчёт не уведомлялся).
    /// </summary>
    private static bool IsHostAutoReport(string reportPath)
    {
        try
        {
            using var stream = new FileStream(
                reportPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var headerLine = reader.ReadLine();
            var collectorLine = reader.ReadLine();
            if (string.Equals(headerLine?.Trim(), HostReportHeaderLine, StringComparison.Ordinal) &&
                string.Equals(collectorLine?.Trim(), HostCollectorLine, StringComparison.Ordinal))
                return true;
        }
        catch
        {
            // Не смогли прочитать шапку — не считаем отчёт хост-автоотчётом.
        }
        return false;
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
