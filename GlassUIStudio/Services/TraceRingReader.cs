namespace GlassUIStudio.Services;

// Батч новых записей кольца для live-трассы.
// Total/Head — курсоры на момент чтения; GapCount — число записей,
// перезаписанных в кольце до того, как читатель успел их забрать;
// Reset — кольцо было сброшено (старт/очистка захвата) под читателем.
public sealed record TraceRingBatch(
    IReadOnlyList<TraceRawEntry> Entries, long Total, long Head, int GapCount, bool Reset);

// Live-читатель кольца GlassPatchSession. Кольцо пишется без блокировок
// (InterlockedExchangeAdd по traceHead, заполнение слота, InterlockedIncrement
// по traceCount), поэтому читатель может безопасно забирать хвост прямо во
// время записи: запись с порядковым номером seq < traceCount уже полностью
// видна, а слот — seq % capacity. Читатель идёт в своём ритме и не создаёт
// целевому процессу препятствий (та же идея, что у LogViewer: писатель не
// ждёт читателя, читатель сам опрашивает/читает буфер).
public sealed class TraceRingReader
{
    private readonly PatchSessionClient _session;
    private readonly int _pollMs;
    private readonly int _maxBatch;
    private long _consumedTotal;
    private CancellationTokenSource? _cts;
    private Task? _task;

    public event Action<TraceRingBatch>? BatchReady;

    // Пауза между опросами, когда читать нечего. Кольцо вмещает 16 384
    // записи и писателя не ждёт: всё, что цель запишет за паузу, должно
    // поместиться в кольцо. Пятьдесят миллисекунд — это 16 384 записи за
    // 327 000 записей в секунду, и плотный поток вызовов (перерисовка
    // тяжёлого окна) их превышал: кольцо оборачивалось под читателем, и
    // запись останавливалась «переполнением». Опрос раз в 15 мс поднимает
    // этот порог до ~1 000 000 записей в секунду, оставаясь для цели
    // незаметным: чтение — два счётчика в общей секции.
    private const int TraceRingPollMs = 15;

    public TraceRingReader(PatchSessionClient session, int pollMs = TraceRingPollMs, int maxBatch = 4096)
    {
        _session = session;
        _pollMs = Math.Max(10, pollMs);
        _maxBatch = Math.Max(1, maxBatch);
    }

    public bool IsRunning => _task is { IsCompleted: false };

    public void Start()
    {
        if (IsRunning)
            return;
        _cts = new CancellationTokenSource();
        _task = Task.Run(() => LoopAsync(_cts.Token));
    }

    public async Task StopAsync()
    {
        var cts = _cts;
        var task = _task;
        if (cts is null || task is null)
            return;
        cts.Cancel();
        try
        {
            await task.ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            StudioLog.Warn("trace ring reader stopped with error: " + ex.Message);
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(_cts, cts))
                _cts = null;
            if (ReferenceEquals(_task, task))
                _task = null;
        }
    }

    // Немедленная отмена без ожидания (для закрытия окна: синхронный StopAsync
    // на UI-потоке мог бы заблокироваться о продолжение цикла).
    public void Cancel() => _cts?.Cancel();

    // Сброс курсора читателя после сброса кольца (старт/очистка захвата).
    public void Reset() => _consumedTotal = 0;

    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                // Догоняем кольцо без паузы, пока есть непрочитанное: иначе при
                // потоке выше одного батча за опрос кольцо (16384) переполняется.
                if (Pump())
                    continue;
                try
                {
                    await Task.Delay(_pollMs, ct).ConfigureAwait(true);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            // Финальный проход: после отмены забираем то, что успело дописаться.
            Pump();
        }
    }

    // Возвращает true, если в кольце остались непрочитанные записи.
    private bool Pump()
    {
        long total = _session.TraceCountRaw;
        var reset = false;
        var gap = 0;
        if (total < _consumedTotal)
        {
            // Кольцо сброшено (новый захват/очистка) — старый курсор больше
            // не значим; накопленное должно быть очищено подписчиком.
            reset = true;
            _consumedTotal = 0;
        }
        var available = total - _consumedTotal;
        if (available > PatchSessionClient.TraceCapacity)
        {
            // Читатель отстал:  oldest-записи перезаписаны. Пропускаем их,
            // но сообщаем число потерянных, чтобы UI не выдавал дыру за норму.
            gap = (int)Math.Min(int.MaxValue, available - PatchSessionClient.TraceCapacity);
            _consumedTotal = total - PatchSessionClient.TraceCapacity;
            available = PatchSessionClient.TraceCapacity;
        }
        if (available <= 0)
        {
            if (reset)
                BatchReady?.Invoke(new TraceRingBatch(Array.Empty<TraceRawEntry>(), total, _session.TraceHeadRaw, 0, true));
            return false;
        }
        var toRead = (int)Math.Min(available, _maxBatch);
        IReadOnlyList<TraceRawEntry> entries;
        try
        {
            entries = _session.ResolveLiveCallers(_session.ReadTraceEntries(_consumedTotal, toRead));
        }
        catch (Exception ex)
        {
            // Секция могла исчезнуть вместе с процессом цели; подписчик
            // получит Faulted при следующей проверке живости.
            StudioLog.Warn("trace ring read failed: " + ex.Message);
            return false;
        }
        _consumedTotal += toRead;
        BatchReady?.Invoke(new TraceRingBatch(entries, total, _session.TraceHeadRaw, gap, reset));
        return _consumedTotal < total;
    }
}
