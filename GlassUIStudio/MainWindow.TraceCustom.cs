using System.Collections.ObjectModel;
using System.Globalization;
using GlassUIStudio.Models;
using GlassUIStudio.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace GlassUIStudio;

// Ручной (Custom) режим трассы и вид трассы «Плоский список / Дерево».
//
// Модель: одна кнопка трассы. «Активировать зонд» ставит детуры и сразу
// включает запись; читатель TraceRingReader забирает записи своим ритмом и
// добавляет строки в плоский список без пересборки. «Деактивировать зонд»
// выключает запись, дочитывает хвост кольца, снимает детуры и оставляет
// собранную трассу. Тем же путём завершаются потолок записей, переполнение
// кольца и выход цели: запись останавливается, зонд снимается, причина
// показывается в строке состояния.
//
// Вид: во время записи — только плоский список; дерево строится по запросу
// из собранного массива (RefreshTraceLog) под шторкой с прогрессом.
//
// Авто-трассировка в ручном режиме выключена и заблокирована; пользовательский
// выбор сохраняется отдельно и возвращается при выходе из режима.
public sealed partial class MainWindow
{
    // Потолок собранных записей ручного захвата. Нативное кольцо остаётся
    // 16384 записей (буфер между целью и читателем); этот потолок — размер
    // трассы в памяти студии.
    private const int CustomTraceMaxRecords = 300_000;
    private const int CustomTraceAliveCheckMs = 1000;
    // Строки плоского списка добавляются пакетами при перестройке: между
    // пакетами шторка с бубликом получает кадры.
    private const int FlatRebuildChunk = 8192;

    private enum TraceViewKind
    {
        Flat,
        Tree,
    }

    private TraceViewKind _traceView = TraceViewKind.Tree;
    private bool _customCapturing;
    private bool _customOverflow;
    private bool _customStopRequested;
    private List<TraceRawEntry> _customRaw = new();
    private TraceRingReader? _customReader;
    private DispatcherQueueTimer? _customAliveTimer;
    private TraceLogTimeAnchor? _customAnchor;
    // Исходные массивы, из которых уже построены плоский список и дерево.
    // Сравнение по ссылке позволяет переключать вид без повторной сборки.
    private object? _flatRawBuilt;
    private object? _treeRawBuilt;
    // Ключ ресурса причины последней остановки записи (или пусто).
    private string _customStopNote = "";
    private readonly ObservableCollection<TraceFlatRow> _flatTraceRows = new();
    private ScrollViewer? _flatScrollViewer;

    // Пользовательский выбор авто-трассировки (сохраняется в реестре).
    // _autoProbe — действующее значение: в ручном режиме всегда false.
    private bool _autoProbeChoice = true;
    private bool _syncingAutoProbe;

    private bool IsCustomMode => _traceStimulusMode == TraceStimulusMode.Custom;

    // ── Кнопка трассы ───────────────────────────────────────────────────────

    private void UpdateTraceButtonState()
    {
        if (TraceButton is null)
            return;
        var busy = _traceAnalysisRunning;
        if (!IsCustomMode)
        {
            TraceButton.Content = T("Btn_Trace");
            TraceButton.IsEnabled = !_autoProbe && !busy;
        }
        else if (_traceClient.IsCustomActive)
        {
            TraceButton.Content = T("Trace_CustomDeactivate");
            TraceButton.IsEnabled = !busy;
        }
        else
        {
            TraceButton.Content = T("Trace_CustomActivate");
            TraceButton.IsEnabled = !busy && _selected is not null;
        }
        UpdateTraceViewToggles();
        UpdateCustomStatus();
    }

    // Вход кнопки трассы в ручном режиме: активен зонд — деактивация,
    // иначе — активация (с немедленным стартом записи).
    private async Task RunCustomTraceButtonAsync(WindowElement? info)
    {
        if (_traceClient.IsCustomActive)
        {
            await CustomDeactivateAsync("Trace_StopManual");
            return;
        }
        if (info is null || !NativeMethods.IsWindow(info.Hwnd))
            return;
        await CustomActivateAsync(info);
    }

    // ── Авто-трассировка и режим ────────────────────────────────────────────

    // Действующее значение авто-трассировки зависит от режима. В ручном режиме
    // тумблер выключен и заблокирован; при выходе возвращается выбор пользователя.
    private void ApplyAutoProbeForMode()
    {
        var effective = !IsCustomMode && _autoProbeChoice;
        _autoProbe = effective;
        if (AutoProbeToggle is not null)
        {
            _syncingAutoProbe = true;
            try
            {
                AutoProbeToggle.IsEnabled = !IsCustomMode;
                AutoProbeToggle.IsOn = effective;
            }
            finally
            {
                _syncingAutoProbe = false;
            }
        }
        if (_probe is not null)
            _probe.MoveCursorAwayOnLock = _autoProbe;
        UpdateTraceButtonState();
    }

    // ── Активация и деактивация зонда ───────────────────────────────────────

    private async Task CustomActivateAsync(WindowElement info)
    {
        _traceAnalysisRunning = true;
        UpdateTraceButtonState();
        try
        {
            if (_traceClient.IsCustomActive && _traceClient.CustomPid != info.ProcessId)
                await CustomDeactivateCoreAsync("Trace_StopManual");

            StudioLog.Info($"custom probe activate pid={info.ProcessId} hwnd=0x{info.Hwnd.ToInt64():X} class={info.ClassName}");
            var result = await _traceClient.ActivateAsync(info.ProcessId, info.ProcessArch, info.Hwnd, CheckedApiFilterIds());
            if (!result.Ok)
            {
                StudioLog.Warn("custom probe activate failed: " + result.Error);
                StatusText.Text = result.Error;
                return;
            }

            var session = _traceClient.CustomSession;
            if (session is null)
                return;
            _customReader = new TraceRingReader(session);
            _customReader.BatchReady += CustomBatchReady;
            _currentTraceTargetPid = info.ProcessId;
            _currentTraceTargetHwnd = info.Hwnd.ToInt64();
            _currentTraceTargetClass = info.ClassName;
            _customStopNote = "";
            _customStopRequested = false;
            ResetCustomTraceData();

            _customAliveTimer ??= DispatcherQueue.CreateTimer();
            _customAliveTimer.Interval = TimeSpan.FromMilliseconds(CustomTraceAliveCheckMs);
            _customAliveTimer.Tick -= CustomAliveTimer_Tick;
            _customAliveTimer.Tick += CustomAliveTimer_Tick;
            _customAliveTimer.Start();

            // Запись включается сразу после активации: отдельного старта нет.
            if (!await StartRecordingCoreAsync())
                await CustomDeactivateCoreAsync("Trace_StopManual");
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.CustomActivateAsync", ex);
            StudioLog.Warn("custom probe activate failed: " + ex);
        }
        finally
        {
            _traceAnalysisRunning = false;
            UpdateTraceButtonState();
        }
    }

    // reasonKey — ресурс причины, которая попадёт в строку состояния.
    private async Task CustomDeactivateAsync(string reasonKey)
    {
        if (!_traceClient.IsCustomActive && _customReader is null)
            return;
        _traceAnalysisRunning = true;
        UpdateTraceButtonState();
        try
        {
            await CustomDeactivateCoreAsync(reasonKey);
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.CustomDeactivateAsync", ex);
            StudioLog.Warn("custom probe deactivate failed: " + ex);
        }
        finally
        {
            _traceAnalysisRunning = false;
            UpdateTraceButtonState();
        }
    }

    // Без владения busy-флагом: вызывается из уже занятых путей (активация
    // с другой целью, деактивация по кнопке).
    private async Task CustomDeactivateCoreAsync(string reasonKey)
    {
        _customStopNote = reasonKey;
        _customAliveTimer?.Stop();
        if (_customCapturing)
            await StopRecordingCoreAsync();
        await FlushCustomReaderAsync();
        _customReader = null;
        await _traceClient.DeactivateAsync(_unloadProbeAfterTrace);
        StudioLog.Info($"custom probe deactivated records={_customRaw.Count} reason={reasonKey} overflow={_customOverflow}");
    }

    // ── Запись (включается активацией, выключается деактивацией) ────────────

    private async Task<bool> StartRecordingCoreAsync()
    {
        if (_customReader is null)
            return false;
        var result = await _traceClient.StartCaptureAsync();
        if (!result.Ok)
        {
            StudioLog.Warn("custom capture start failed: " + result.Error);
            StatusText.Text = result.Error;
            return false;
        }
        _customAnchor = TraceLogTimeAnchor.Capture();
        _customReader.Reset();
        _customReader.Start();
        _customCapturing = true;
        // Во время записи вид — плоский список: дерево не строится.
        _traceView = TraceViewKind.Flat;
        ApplyTraceViewVisibility();
        StudioLog.Info("custom capture started");
        return true;
    }

    // Выключаем запись в цели, дочитываем хвост кольца и фиксируем собранную
    // трассу. Вызывается только из деактивации.
    private async Task StopRecordingCoreAsync()
    {
        _customCapturing = false;
        var result = await _traceClient.StopCaptureAsync();
        if (!result.Ok)
            StudioLog.Warn("custom capture stop: " + result.Error);
        await FlushCustomReaderAsync();
        _currentTraceRaw = _customRaw;
        _traceView = TraceViewKind.Flat;
        ApplyTraceViewVisibility();
    }

    // Останавливает читателя (с финальным проходом) и ждёт, пока UI-очередь
    // отработает пакеты, поставленные до остановки. Очередь FIFO: маркер
    // выполняется позже всех уже поставленных пакетов.
    private async Task FlushCustomReaderAsync()
    {
        var reader = _customReader;
        if (reader is null)
            return;
        await reader.StopAsync();
        var marker = new TaskCompletionSource();
        if (DispatcherQueue.TryEnqueue(() => marker.TrySetResult()))
            await marker.Task;
    }

    // Вызывается на рабочем потоке читателя: только постановка в UI-очередь.
    private void CustomBatchReady(TraceRingBatch batch)
    {
        DispatcherQueue.TryEnqueue(() => ApplyCustomBatch(batch));
    }

    private void ApplyCustomBatch(TraceRingBatch batch)
    {
        if (batch.GapCount > 0)
            _customOverflow = true;
        var anchor = _customAnchor ?? TraceLogTimeAnchor.Capture();
        var wasEmpty = _flatTraceRows.Count == 0;
        var followTail = _customCapturing && IsFlatListAtTail();
        var limitHit = false;
        foreach (var entry in batch.Entries)
        {
            if (_customRaw.Count >= CustomTraceMaxRecords)
            {
                limitHit = true;
                break;
            }
            _customRaw.Add(entry);
            _flatTraceRows.Add(MakeFlatRow(_customRaw.Count, entry, anchor));
        }
        if (wasEmpty && _flatTraceRows.Count > 0)
            UpdateTraceUiState();
        if (followTail && _flatTraceRows.Count > 0)
            ScrollFlatListToTail();
        UpdateCustomStatus();
        if (!_customCapturing || _customStopRequested)
            return;
        // Переполнение кольца и потолок записей останавливают запись так же,
        // как ручная деактивация: зонд снимается, трасса остаётся.
        if (_customOverflow || limitHit || _customRaw.Count >= CustomTraceMaxRecords)
        {
            _customStopRequested = true;
            var reason = _customOverflow ? "Trace_StopOverflow" : "Trace_StopLimit";
            _ = CustomDeactivateAsync(reason);
        }
    }

    private async void CustomAliveTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        try
        {
            if (!_traceClient.IsCustomActive)
                return;
            var alive = _traceClient.CustomSession?.IsTargetAlive() ?? false;
            if (alive)
                return;
            StudioLog.Warn("custom probe: target process exited");
            await CustomDeactivateAsync("Trace_StopTargetGone");
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.CustomAliveTimer_Tick", ex);
        }
    }

    // Закрытие окна: синхронная уборка без ожидания UI-очереди.
    private void CustomShutdownForClose()
    {
        _customAliveTimer?.Stop();
        _customReader?.Cancel();
    }

    // ── Данные и строки плоского списка ─────────────────────────────────────

    private void ResetCustomTraceData()
    {
        ClearTraceThreads();
        _customRaw = new List<TraceRawEntry>();
        _customOverflow = false;
        _flatTraceRows.Clear();
        _flatRawBuilt = _customRaw;
        _treeRawBuilt = null;
        _currentTraceRaw = _customRaw;
        EnsureFlatListBound();
    }

    private void EnsureFlatListBound()
    {
        if (TraceFlatList is not null && !ReferenceEquals(TraceFlatList.ItemsSource, _flatTraceRows))
            TraceFlatList.ItemsSource = _flatTraceRows;
        if (TraceFlatHeaderNumber is not null)
        {
            TraceFlatHeaderNumber.Text = T("Log_ColNumber");
            TraceFlatHeaderTime.Text = T("Log_ColTime");
            TraceFlatHeaderModule.Text = T("Log_ColModule");
            TraceFlatHeaderApi.Text = T("Log_ColApi");
            TraceFlatHeaderThread.Text = T("Log_ColThread");
        }
    }

    private static TraceFlatRow MakeFlatRow(int number, TraceRawEntry entry, TraceLogTimeAnchor anchor) =>
        new(
            number.ToString(CultureInfo.InvariantCulture),
            FormatTraceLogTime(entry.Tick64, anchor),
            string.IsNullOrEmpty(entry.Caller) ? "—" : entry.Caller,
            FormatTraceLogApi(entry),
            entry.ThreadId.ToString(CultureInfo.InvariantCulture),
            (number & 1) == 0 ? Visibility.Visible : Visibility.Collapsed,
            entry);

    // Плоский список для уже собранной трассы (после записи или для
    // автоматической трассы). Строки готовятся на рабочем потоке, а добавляются
    // пакетами на UI с отдачей кадров — шторка с бубликом продолжает крутиться.
    private async Task RebuildFlatRowsAsync(IReadOnlyList<TraceRawEntry> raw)
    {
        var anchor = TraceLogTimeAnchor.Capture();
        var rows = await Task.Run(() =>
        {
            var built = new TraceFlatRow[raw.Count];
            for (var i = 0; i < raw.Count; i++)
                built[i] = MakeFlatRow(i + 1, raw[i], anchor);
            return built;
        });
        _flatTraceRows.Clear();
        for (var i = 0; i < rows.Length; i++)
        {
            _flatTraceRows.Add(rows[i]);
            if ((i + 1) % FlatRebuildChunk == 0)
                await Task.Yield();
        }
        _flatRawBuilt = raw;
    }

    // Следование за хвостом: решаем по текущей прокрутке ДО добавления батча.
    // Так ход прокрутки пользователя не зависит от событий ScrollViewer, которые
    // приходят во время программной прокрутки.
    private bool IsFlatListAtTail()
    {
        if (_flatScrollViewer is null && TraceFlatList is not null)
            _flatScrollViewer = FindVisualDescendant<ScrollViewer>(TraceFlatList);
        if (_flatScrollViewer is null)
            return true;
        return _flatScrollViewer.VerticalOffset >= _flatScrollViewer.ScrollableHeight - 40;
    }

    private void ScrollFlatListToTail()
    {
        TraceFlatList.ScrollIntoView(_flatTraceRows[^1]);
    }

    private static T? FindVisualDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is T match)
                return match;
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return null;
    }

    private void TraceFlatList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TraceFlatList.SelectedItem is not TraceFlatRow row)
            return;
        // Карточка вызова работает от Node.Entry; без владельца-потока карта
        // объектов строится только по записи (как для вызова без дерева).
        UpdateTraceUiState(new TraceLogRowViewModel
        {
            Node = new TraceLogNode { Entry = row.Raw },
        });
    }

    // ── Вид: переключатели и перестройка ────────────────────────────────────

    private void TraceViewToggle_Click(object sender, RoutedEventArgs e)
    {
        var target = ReferenceEquals(sender, TraceViewFlatToggle) ? TraceViewKind.Flat : TraceViewKind.Tree;
        _ = SetTraceViewAsync(target);
    }

    private async Task SetTraceViewAsync(TraceViewKind target)
    {
        var raw = _currentTraceRaw;
        if (target == _traceView || _customCapturing || _traceAnalysisRunning || raw.Count == 0)
        {
            UpdateTraceViewToggles();
            return;
        }
        _traceAnalysisRunning = true;
        UpdateTraceButtonState();
        ShowTraceViewOverlay(T("Trace_ViewRebuilding"));
        var rebuildWatch = System.Diagnostics.Stopwatch.StartNew();
        IProgress<double> progress = new Progress<double>(fraction => ReportTraceViewProgress(fraction, rebuildWatch));
        progress.Report(0);
        try
        {
            // Дать шторке отрисоваться до тяжёлой работы.
            await Task.Yield();
            if (target == TraceViewKind.Tree)
            {
                if (ReferenceEquals(_treeRawBuilt, raw))
                    _traceView = TraceViewKind.Tree;
                else
                {
                    await RefreshTraceLog(raw, progress: progress); // RefreshTraceLog выставит Tree и _treeRawBuilt
                    await WaitForActiveTraceTreeBuiltAsync();
                    progress.Report(1);
                }
            }
            else
            {
                if (!ReferenceEquals(_flatRawBuilt, raw))
                    await RebuildFlatRowsAsync(raw);
                _traceView = TraceViewKind.Flat;
            }
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.SetTraceViewAsync", ex);
            StudioLog.Warn("trace view switch failed: " + ex);
        }
        finally
        {
            HideTraceViewOverlay();
            _traceAnalysisRunning = false;
            ApplyTraceViewVisibility();
            UpdateTraceButtonState();
        }
    }

    // Шторка карточки «Снимок трассы» (не полноэкранная): только на время
    // перестройки вида. Показ/скрытие — из UI-потока.
    private void ShowTraceViewOverlay(string text)
    {
        if (TraceViewOverlay is null)
            return;
        TraceViewProgressBar.Value = 0;
        TraceViewProgressText.Text = text;
        TraceViewProgressRing.IsActive = true;
        TraceViewOverlay.Visibility = Visibility.Visible;
    }

    // Доля работы (0..1) -> полоска и оценка оставшегося времени: прошедшее
    // время, пересчитанное на оставшуюся долю. Первые 2% — оценки ещё нет.
    private void ReportTraceViewProgress(double fraction, System.Diagnostics.Stopwatch watch)
    {
        if (TraceViewProgressBar is null)
            return;
        fraction = Math.Clamp(fraction, 0, 1);
        TraceViewProgressBar.Value = fraction * 100;
        var baseText = T("Trace_ViewRebuilding");
        string tail;
        if (fraction >= 1)
            tail = "";
        else if (fraction >= 0.95)
            tail = T("Trace_ViewFinishing");
        else if (fraction < 0.02)
            tail = T("Trace_ViewEstimating");
        else
        {
            var remaining = watch.Elapsed.TotalSeconds * (1 - fraction) / fraction;
            tail = F("Trace_ViewRemaining", Math.Max(1, Math.Ceiling(remaining)));
        }
        TraceViewProgressText.Text = tail.Length == 0 ? baseText : $"{baseText} · {tail}";
    }

    private void HideTraceViewOverlay()
    {
        if (TraceViewOverlay is null)
            return;
        TraceViewProgressRing.IsActive = false;
        TraceViewOverlay.Visibility = Visibility.Collapsed;
    }

    // Дерево материализуется асинхронно: TreeView появляется на проходе
    // раскладки, узлы строятся по Loaded/LayoutUpdated с низким приоритетом.
    // Шторку снимаем только после того, как дерево активной вкладки построено,
    // иначе на короткое время видна пустая область.
    private async Task WaitForActiveTraceTreeBuiltAsync(int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            var thread = GetActiveTraceThread();
            if (thread is null || thread.RootRows.Count == 0)
                return;
            var tree = FindTraceLogTrees(thread).FirstOrDefault(candidate => candidate.IsLoaded);
            if (tree is not null && tree.RootNodes.Count > 0)
                return;
            TraceThreadTabView.UpdateLayout();
            await Task.Delay(16);
        }
        StudioLog.Warn("trace tree build wait timed out; showing the view anyway");
    }

    // Видимость списков: «Плоский» и «Дерево» взаимоисключающи, карточка
    // вызова остаётся общей.
    private void ApplyTraceViewVisibility()
    {
        if (TraceFlatHost is null || TraceThreadTabView is null)
            return;
        EnsureFlatListBound();
        UpdateTraceUiState();
        UpdateTraceViewToggles();
    }

    private void UpdateTraceViewToggles()
    {
        if (TraceViewFlatToggle is null || TraceViewTreeToggle is null)
            return;
        var hasData = _currentTraceRaw.Count > 0;
        var enabled = !_customCapturing && !_traceAnalysisRunning && hasData;
        TraceViewFlatToggle.Content = T("Trace_ViewFlat");
        TraceViewTreeToggle.Content = T("Trace_ViewTree");
        TraceViewFlatToggle.IsChecked = _traceView == TraceViewKind.Flat;
        TraceViewTreeToggle.IsChecked = _traceView == TraceViewKind.Tree;
        TraceViewFlatToggle.IsEnabled = enabled;
        TraceViewTreeToggle.IsEnabled = enabled;
    }

    // Строка состояния ручного режима в шапке карточки.
    private void UpdateCustomStatus()
    {
        if (TraceCaptureStatusText is null)
            return;
        var text = "";
        if (IsCustomMode)
        {
            var count = _customRaw.Count.ToString("N0", CultureInfo.CurrentCulture);
            if (_customCapturing)
                text = F("Trace_CaptureStatusRecording", count, CustomTraceMaxRecords.ToString("N0", CultureInfo.CurrentCulture));
            else if (_traceClient.IsCustomActive)
                text = F("Trace_CaptureStatusActive", count);
            else if (_customRaw.Count > 0)
                text = F("Trace_CaptureStatusStopped", count);
            if (text.Length > 0 && !string.IsNullOrEmpty(_customStopNote) && !_customCapturing)
                text += " · " + T(_customStopNote);
        }
        TraceCaptureStatusText.Text = text;
        TraceCaptureStatusText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
