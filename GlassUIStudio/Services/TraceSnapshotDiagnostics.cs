using System.Globalization;
using System.Text;
using System.Text.Json;

namespace GlassUIStudio.Services;

// Temporary raw-snapshot export for trace order/session diagnosis.
// This is deliberately separate from LogViewer's Windows process minidump.
internal static class TraceSnapshotDiagnostics
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static long _sequence;

    public static void TryWrite(uint targetPid, TraceSnapshot snapshot)
    {
        // Диагностика никогда не должна задерживать получение трассы:
        // сериализация кольца и запись файла идут на фоновой задаче,
        // захват получает снапшот сразу. Полностью отключается
        // GLASS_TRACE_SNAPSHOTS=0. Строка "trace snapshot exported" при
        // этом асинхронна и может появиться после строк построения
        // трассы — её позиция в логе неупорядочена (см. StudioUi.md,
        // "Trace log order").
        if (string.Equals(
                Environment.GetEnvironmentVariable("GLASS_TRACE_SNAPSHOTS"), "0", StringComparison.Ordinal))
            return;
        _ = Task.Run(() =>
        {
            try
            {
                var timeAnchor = TraceLogTimeAnchor.Capture();
                var directory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "GlassPlatform", "Logs", "TraceSnapshots");
                Directory.CreateDirectory(directory);

                var sequence = Interlocked.Increment(ref _sequence);
                var timestamp = timeAnchor.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff", CultureInfo.InvariantCulture);
                var path = Path.Combine(directory,
                    $"GlassUIStudio-trace-studio{Environment.ProcessId}-target{targetPid}-{timestamp}-{sequence}.json");
                var payload = new
                {
                    CapturedUtc = timeAnchor.UtcNow,
                    CaptureTick64 = timeAnchor.TickCount64,
                    TargetPid = targetPid,
                    Snapshot = snapshot,
                };
                var json = JsonSerializer.Serialize(payload, JsonOptions);
                File.WriteAllText(path, json + "\n", new UTF8Encoding(false));
                StudioLog.Info($"trace snapshot exported path=\"{path}\" entries={snapshot.Entries.Count} " +
                               $"head={snapshot.Head} total={snapshot.Total}");
            }
            catch (Exception ex)
            {
                // Diagnostics must never interrupt or fail an otherwise valid trace.
                StudioLog.Warn($"trace snapshot export failed pid={targetPid}: {ex.Message}");
            }
        });
    }
}
