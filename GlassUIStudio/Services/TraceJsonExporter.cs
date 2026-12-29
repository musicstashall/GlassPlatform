using System.Text.Encodings.Web;
using System.Text.Json;

namespace GlassUIStudio.Services;

// Штатный экспорт полученной трассы в JSON (пункт «Экспортировать в файл»
// контекстного меню списка трассы). Формат:
//  - заголовок с форматом/версией и метаданными цели;
//  - Entries — проанализированные записи кольца (Tick64-порядок, caller
//    уже разрешён в имя модуля), все поля TraceRawEntry как в снимке.
//    Сюда попадают только записи экспортируемых потоков (обычно —
//    активной вкладки): RawIndex строк перенумерованы под этот набор;
//  - Threads[].Rows — строки проекции в отображаемом порядке со ссылками
//    RawIndex на Entries и признаками сессий/аномалий.
// Автоматической диагностики на пути захвата здесь нет: файл пишется
// только по явной команде пользователя.
public static class TraceJsonExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public sealed record RowExport(
        int Number,
        int RawIndex,
        string Api,
        string DisplayApi,
        string Module,
        string Time,
        int Level,
        string SessionKind,
        bool IsCloser,
        bool IsUnmatchedCloser,
        bool IsUnclosed,
        bool IsBufferedCacheDc,
        string AnomalyText);

    public sealed record ThreadExport(uint ThreadId, IReadOnlyList<RowExport> Rows);

    // Исходный JSON одного потока: записи в порядке поступления, все поля
    // TraceRawEntry. Не зависит от вида (плоский список / дерево) и не требует
    // построенного дерева.
    public static string SerializeRaw(
        IReadOnlyList<TraceRawEntry> entries,
        uint threadId,
        uint targetPid,
        long targetHwnd,
        string targetClass)
    {
        var payload = new
        {
            Format = "GlassPlatform.Trace",
            Version = 2,
            Kind = "thread-raw",
            ExportedUtc = DateTime.UtcNow,
            StudioPid = Environment.ProcessId,
            TargetPid = targetPid,
            TargetHwnd = targetHwnd,
            TargetClass = targetClass,
            ThreadId = threadId,
            EntryCount = entries.Count,
            Entries = entries,
        };
        return JsonSerializer.Serialize(payload, JsonOptions) + "\n";
    }

    public static string Serialize(
        IReadOnlyList<TraceRawEntry> entries,
        IReadOnlyList<TraceThreadLogViewModel> threads,
        uint targetPid,
        long targetHwnd,
        string targetClass)
    {
        var exportedThreads = threads.ToList();
        var usedRawIndexes = new HashSet<int>();
        foreach (var thread in exportedThreads)
            foreach (var row in thread.Rows)
                usedRawIndexes.Add(row.Node.RawIndex);
        var remap = new Dictionary<int, int>();
        var exportedEntries = new List<TraceRawEntry>();
        for (var i = 0; i < entries.Count; i++)
        {
            if (!usedRawIndexes.Contains(i))
                continue;
            remap[i] = exportedEntries.Count;
            exportedEntries.Add(entries[i]);
        }
        var payload = new
        {
            Format = "GlassPlatform.Trace",
            Version = 1,
            ExportedUtc = DateTime.UtcNow,
            StudioPid = Environment.ProcessId,
            TargetPid = targetPid,
            TargetHwnd = targetHwnd,
            TargetClass = targetClass,
            Entries = exportedEntries,
            Threads = exportedThreads.Select(thread => new ThreadExport(
                thread.ThreadId,
                thread.Rows.Select(row => new RowExport(
                    row.Number,
                    remap.GetValueOrDefault(row.Node.RawIndex, row.Node.RawIndex),
                    row.Node.Entry.Api,
                    row.ApiText,
                    row.Module,
                    row.TimeText,
                    row.Level,
                    row.SessionKind.ToString(),
                    row.Node.IsCloser,
                    row.Node.IsUnmatchedCloser,
                    row.Node.IsUnclosed,
                    row.Node.IsBufferedCacheDc,
                    row.AnomalyText)).ToList())).ToList(),
        };
        return JsonSerializer.Serialize(payload, JsonOptions) + "\n";
    }
}
