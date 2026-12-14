using System.Diagnostics;

namespace GlassSettings.Services;

public enum WatchdogCancelReason
{
    None,
    External,
    Stall,
    TooSlow,
    MaxDuration
}

/// <summary>
/// Динамический мониторинг состояния сетевой загрузки по фактическому потоку байт:
/// не ограничивает время загрузки жёстким коротким таймером, пока данные приходят с нормальной
/// скоростью, и отменяет операцию только при явном зависании (отсутствии байт в течение
/// <see cref="StallTimeout"/>), устойчивом замедлении ниже <see cref="MinBytesPerSecond"/>
/// или достижении абсолютного потолка безопасности <see cref="MaxAbsoluteDuration"/>.
/// </summary>
public sealed class DownloadHealthWatchdog : IDisposable
{
    public const int WindowSeconds = 8;

    private readonly CancellationTokenSource _linkedCts;
    private readonly CancellationToken _externalToken;
    private readonly PeriodicTimer _timer;
    private readonly Task _monitorTask;
    private readonly long[] _byteBuckets = new long[WindowSeconds];
    private readonly object _gate = new();

    private readonly long _startTimestamp;
    private long _lastActivityTimestamp;
    private long _currentSecondIndex;
    private int _consecutiveSlowSeconds;
    private int _cancelReason;
    private int _disposed;

    public TimeSpan StallTimeout { get; }
    public TimeSpan WarmupDuration { get; }
    public TimeSpan SlowGraceTimeout { get; }
    public TimeSpan MaxAbsoluteDuration { get; }
    public long MinBytesPerSecond { get; }

    public WatchdogCancelReason CancelReason => (WatchdogCancelReason)Volatile.Read(ref _cancelReason);
    public CancellationToken Token => _linkedCts.Token;

    public DownloadHealthWatchdog(
        CancellationToken externalToken,
        TimeSpan? stallTimeout = null,
        TimeSpan? warmupDuration = null,
        TimeSpan? slowGraceTimeout = null,
        TimeSpan? maxAbsoluteDuration = null,
        long minBytesPerSecond = 16 * 1024)
    {
        StallTimeout = stallTimeout is { } s && s > TimeSpan.Zero ? s : TimeSpan.FromSeconds(15);
        WarmupDuration = warmupDuration is { } w && w >= TimeSpan.Zero ? w : TimeSpan.FromSeconds(5);
        SlowGraceTimeout = slowGraceTimeout is { } g && g > TimeSpan.Zero ? g : TimeSpan.FromSeconds(12);
        MaxAbsoluteDuration = maxAbsoluteDuration is { } m && m > TimeSpan.Zero ? m : TimeSpan.FromMinutes(5);
        MinBytesPerSecond = Math.Max(1024, minBytesPerSecond);

        _externalToken = externalToken;
        _linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        _startTimestamp = Stopwatch.GetTimestamp();
        _lastActivityTimestamp = _startTimestamp;
        _timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        _monitorTask = Task.Run(MonitorLoopAsync);
    }

    /// <summary>Фиксирует поступление <paramref name="byteCount"/> байт и сбрасывает таймер зависания.</summary>
    public void ReportBytes(int byteCount)
    {
        if (byteCount <= 0)
            return;

        var now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            _lastActivityTimestamp = now;
            AdvanceBucketsLocked(now);
            _byteBuckets[_currentSecondIndex % WindowSeconds] += byteCount;
        }
    }

    /// <summary>
    /// Фиксирует успешный шаг протокола (например, получение HTTP-ответа или завершение файла
    /// без нового трафика, как 304 NotModified) — сбрасывает таймер зависания.
    /// </summary>
    public void ReportActivity()
    {
        var now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            _lastActivityTimestamp = now;
            AdvanceBucketsLocked(now);
        }
    }

    private async Task MonitorLoopAsync()
    {
        try
        {
            while (await _timer.WaitForNextTickAsync(_linkedCts.Token).ConfigureAwait(false))
            {
                var now = Stopwatch.GetTimestamp();
                var elapsed = Stopwatch.GetElapsedTime(_startTimestamp, now);
                TimeSpan idle;
                long windowBytes;

                lock (_gate)
                {
                    AdvanceBucketsLocked(now);
                    idle = Stopwatch.GetElapsedTime(_lastActivityTimestamp, now);
                    windowBytes = 0;
                    for (var i = 0; i < WindowSeconds; i++)
                        windowBytes += _byteBuckets[i];
                }

                if (elapsed >= MaxAbsoluteDuration)
                {
                    TriggerCancel(WatchdogCancelReason.MaxDuration,
                        $"max duration {MaxAbsoluteDuration.TotalSeconds:0}s reached");
                    return;
                }

                if (idle >= StallTimeout)
                {
                    TriggerCancel(WatchdogCancelReason.Stall,
                        $"stalled for {idle.TotalSeconds:0.0}s without data");
                    return;
                }

                if (elapsed >= WarmupDuration)
                {
                    var effectiveWindow = Math.Min(WindowSeconds, Math.Max(1.0, elapsed.TotalSeconds));
                    var bytesPerSecond = windowBytes / effectiveWindow;
                    if (bytesPerSecond < MinBytesPerSecond)
                    {
                        _consecutiveSlowSeconds++;
                        if (_consecutiveSlowSeconds >= SlowGraceTimeout.TotalSeconds)
                        {
                            TriggerCancel(WatchdogCancelReason.TooSlow,
                                $"sustained slow speed {bytesPerSecond / 1024.0:0.1} KB/s (< {MinBytesPerSecond / 1024.0:0} KB/s) for {_consecutiveSlowSeconds}s");
                            return;
                        }
                    }
                    else
                    {
                        _consecutiveSlowSeconds = 0;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (_externalToken.IsCancellationRequested)
                Interlocked.CompareExchange(ref _cancelReason, (int)WatchdogCancelReason.External, (int)WatchdogCancelReason.None);
        }
        catch (ObjectDisposedException)
        {
            // Watchdog disposed cleanly.
        }
    }

    private void AdvanceBucketsLocked(long nowTimestamp)
    {
        var secondIndex = (long)Stopwatch.GetElapsedTime(_startTimestamp, nowTimestamp).TotalSeconds;
        if (secondIndex <= _currentSecondIndex)
            return;

        var delta = secondIndex - _currentSecondIndex;
        if (delta >= WindowSeconds)
        {
            Array.Clear(_byteBuckets);
        }
        else
        {
            for (var s = _currentSecondIndex + 1; s <= secondIndex; s++)
                _byteBuckets[s % WindowSeconds] = 0;
        }

        _currentSecondIndex = secondIndex;
    }

    private void TriggerCancel(WatchdogCancelReason reason, string detail)
    {
        Interlocked.CompareExchange(ref _cancelReason, (int)reason, (int)WatchdogCancelReason.None);

        Debug.WriteLine($"[OnlineResources] watchdog cancelled sync ({reason}): {detail}");
        try
        {
            _linkedCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _timer.Dispose();
        try { _linkedCts.Cancel(); } catch { /* ignore */ }
        _linkedCts.Dispose();
        _ = _monitorTask;
    }
}
