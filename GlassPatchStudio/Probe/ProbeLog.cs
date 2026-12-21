namespace GlassPatchStudio.Probe;

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

/// <summary>
/// Диагностика Probe в LogViewer: клиент именованного канала
/// \\.\pipe\GlassPlatform.Log — того же, куда пишут DebugLog/GlassCompat
/// (GlassShared/include/GlassLogProtocol.h). Debug-сборка LogViewer поднимает
/// GlassLogBridge (GLASS_ENABLE_LOGGING) и показывает строки с фильтрами по
/// тегам [Модуль][Подсистема] (ParseLogTags: ровно два тега в начале строки).
///
/// Формат: "[Probe][Подсистема] сообщение"; уровни — LogPacket.h
/// (0 нормальный, 1 важный, 2 предупреждение, 3 ошибка). Если LogViewer не
/// запущен — записи копятся в ограниченной очереди, соединение пробуется
/// раз в секунду. Дубль строки идёт в OutputDebugStringW (DebugView/VS).
/// </summary>
internal static class ProbeLog
{
    private const string PipeName = "GlassPlatform.Log";
    private const int QueueCap = 2000;

    private static readonly ConcurrentQueue<(int Level, string Line)> s_queue = new();
    private static readonly AutoResetEvent s_signal = new(false);
    private static readonly object s_startLock = new();
    private static Thread? s_worker;

    /// <summary>Нормальный уровень (DBG_NORMAL).</summary>
    public static void Drag(string message) => Write(0, "Drag", message);

    public static void Hook(string message) => Write(0, "Hook", message);

    /// <summary>Предупреждение (DBG_WARNING).</summary>
    public static void Warn(string subsystem, string message) => Write(2, subsystem, message);

    public static void Write(int level, string subsystem, string message)
    {
        var line = $"[Probe][{subsystem}] {message}";
        OutputDebugStringW(line + "\r\n");

        // Очередь ограничена: без LogViewer старые записи вытесняются.
        while (s_queue.Count >= QueueCap && s_queue.TryDequeue(out _))
        {
        }

        s_queue.Enqueue((level, line));
        EnsureWorker();
        s_signal.Set();
    }

    private static void EnsureWorker()
    {
        if (s_worker != null)
            return;

        lock (s_startLock)
        {
            if (s_worker != null)
                return;
            s_worker = new Thread(WorkerProc) { IsBackground = true, Name = "ProbeLog" };
            s_worker.Start();
        }
    }

    private static void WorkerProc()
    {
        Stream? pipe = null;
        try
        {
            while (true)
            {
                if (!s_queue.TryPeek(out _))
                {
                    // Нечего отправлять — ждём записи.
                    s_signal.WaitOne(500);
                    continue;
                }

                if (pipe == null)
                {
                    pipe = TryConnect();
                    if (pipe == null)
                    {
                        // LogViewer не запущен/закрыт — пауза, записи копятся.
                        s_signal.WaitOne(1000);
                        continue;
                    }
                }

                if (!s_queue.TryDequeue(out var item))
                    continue;

                try
                {
                    WritePacket(pipe, item.Level, item.Line);
                }
                catch
                {
                    // Канал оборван (LogViewer закрыт) — переподключение дальше.
                    pipe.Dispose();
                    pipe = null;
                }
            }
        }
        finally
        {
            pipe?.Dispose();
        }
    }

    private static Stream? TryConnect()
    {
        try
        {
            var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(300);
            return client;
        }
        catch
        {
            // Канала нет (LogViewer выключен) — обычное состояние, не ошибка.
            return null;
        }
    }

    private static void WritePacket(Stream pipe, int level, string line)
    {
        // Пакет протокола: LogPacket (LogPacket.h) + MessageType::LogLine
        // (GlassLogProtocol.h) — packed-заголовок 12 байт и wchar_t-текст с NUL.
        var textBytes = Encoding.Unicode.GetBytes(line + "\0");
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)(12 + textBytes.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], 2); // MessageType::LogLine
        // Флаги: LogFlag_WideChar | (level << LogFlag_LevelShift).
        BinaryPrimitives.WriteUInt16LittleEndian(header[6..], (ushort)(0x0001 | (level << 8)));
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..], GetCurrentThreadId());

        pipe.Write(header);
        pipe.Write(textBytes);
        pipe.Flush();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern void OutputDebugStringW(string lpOutputString);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
