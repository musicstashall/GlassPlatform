using System.Text.Encodings.Web;
using System.Text.Json;

namespace GlassUIStudio.Services;

// Экспорт трассы в JSON: исходные записи одного потока (GlassPlatform.Trace v2,
// Kind = "thread-raw"). Формат не зависит от вида (список / дерево) и не требует
// построенного дерева. Файл пишется только по явной команде пользователя.
public static class TraceJsonExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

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
}
