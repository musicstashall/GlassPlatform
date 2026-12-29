namespace GlassUIStudio.Services;

// Трасса одного потока: записи в порядке поступления. Список и дерево потока
// строятся только из неё; общего снимка для всех потоков нет.
public sealed class ThreadTrace
{
    public ThreadTrace(uint threadId)
    {
        ThreadId = threadId;
    }

    public uint ThreadId { get; }

    public List<TraceRawEntry> Entries { get; } = new();
}
