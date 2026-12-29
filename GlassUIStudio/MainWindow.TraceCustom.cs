using System.Collections.ObjectModel;
using System.Globalization;
using GlassUIStudio.Models;
using GlassUIStudio.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace GlassUIStudio;

// Ручной (Custom) режим трассы и вид трассы «Плоский список / Дерево».
//
// Жизненный цикл: «Активировать зонд» ставит детуры один раз и оставляет их;
// «Записать» включает запись в кольцо, читатель TraceRingReader забирает
// записи своим ритмом и добавляет строки в плоский список без пересборки;
// «Остановить запись» выключает запись, дочитывает хвост кольца и оставляет
// собранную трассу. «Снять зонд» снимает детуры. Потолок записей — потолок
// собранной трассы в студии; переполнение кольца (читатель отстал) тоже
// останавливает запись, чтобы потеря не выглядела как норма.
//
// Вид: во время записи — только плоский список; дерево строится по запросу
// из собранного массива (RefreshTraceLog) под шторкой с прогрессом.
public sealed partial class MainWindow
{
    // Потолок собранных записей ручного захвата. Нативное кольцо остаётся
    // 16384 записей (буфер между целью и читателем); этот потолок — размер
    // трассы в памяти студии.
    private const int CustomTraceMaxRecords = 300_000;
    private const int CustomTraceAliveCheckMs = 1000;
    // Пакет строк плоского списка на один проход UI-потока при перестройке:
    // между пакетами шторка с бубликом получает кадры.
    private const int FlatRebuildChunk = 8192;

    private enum TraceViewKind
    {
        Flat,
        Tree,
    }

    private TraceViewKind _traceView = TraceViewKind.Tree;
    private bool _customCapturing;
    private bool _customOverflow;
    private List<TraceRawEntry> _customRaw = new();
    private TraceRingReader? _customReader;
    private DispatcherQueueTimer? _customAliveTimer;
    private TraceLogTimeAnchor? _customAnchor;
    // Исходные массивы, из которых уже построены плоский список и дерево.
    // Сравнение по ссылке позволяет переключать вид без повторной сборки.
    private object? _flatRawBuilt;
    private object? _treeRawBuilt;
    // Ключ ресурса причины последней остановки записи/зонда (или пусто).
    private string _customStopNote = "";
    private readonly ObservableCollection<TraceFlatRow> _flatTraceRows = new();

    private bool IsCustomMode => _traceStimulusMode == TraceStimulusMode.Custom;

    // ── Кнопка трассы и кнопка снятия зонда ─────────────────────────────────

    private void UpdateTraceButtonState()
    {
        if (TraceButton is null || TraceCustomDeactivateButton is null)
            return;
        var busy = _traceAnalysisRunning;
        if (!IsCustomMode)
        {
            TraceButton.Content = T("Btn_Trace");
            TraceButton.IsEnabled = !_autoProbe && !busy;
            TraceCustomDeactivateButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            if (_customCapturing)
            {
                TraceButton.Content = T("Trace_CustomStop");
                TraceButton.IsEnabled = !busy;
            }
            else if (_traceClient.IsCustomActive)
            {
                TraceButton.Content = T("Trace_CustomRecord");
                TraceButton.IsEnabled = !busy;
            }
            else
            {
                TraceButton.Content = T("Trace_CustomActivate");
                TraceButton.IsEnabled = !busy && _selected is not null;
            }
            TraceCustomDeactivateButton.Content = T("Trace_CustomDeactivate");
            TraceCustomDeactivateButton.Visibility =
                _traceClient.IsCustomActive && !_customCapturing ? Visibility.Visible : Visibility.Collapsed;
            TraceCustomDeactivateButton.IsEnabled = !busy;
        }
        UpdateTraceViewToggles();
        UpdateCustomStatus();
    }

    private void TraceCustomDeactivate_Click(object sender, RoutedEventArgs e) => _ = CustomDeactivateAsync();

    // Общий вход кнопки трассы в ручном режиме: состояние выбирает действие.
    private async Task RunCustomTraceButtonAsync(WindowElement? info)
    {
        if (_customCapturing)
        {
            await CustomStopCaptureAsync("Trace_StopManual", manageBusy: true);
            return;
        }
        if (_traceClient.IsCustomActive)
        {
            await CustomStartCaptureAsync();
            return;
        }
        if (info is null || !NativeMethods.IsWindow(info.Hwnd))
            return;
        await CustomActivateAsync(info);
    }

    // ── Активация и деактивация зонда ───────────────────────────────────────

    private async Task CustomActivateAsync(WindowElement info)
    {
        _traceAnalysisRunning = true;
        UpdateTraceButtonState();
        try
        {
            if (_traceClient.IsCustomActive && _traceClient.CustomPid != info.ProcessId)
                await CustomDeactivateCoreAsync();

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
            ResetCustomTraceData();

            _customAliveTimer ??= DispatcherQueue.CreateTimer();
            _customAliveTimer.Interval = TimeSpan.FromMilliseconds(CustomTraceAliveCheckMs);
            _customAliveTimer.Tick -= CustomAliveTimer_Tick;
            _customAliveTimer.Tick += CustomAliveTimer_Tick;
            _customAliveTimer.Start();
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

    private async Task CustomDeactivateAsync()
    {
        if (!_traceClient.IsCustomActive && _customReader is null)
            return;
        _traceAnalysisRunning = true;
        UpdateTraceButtonState();
        try
        {
            await CustomDeactivateCoreAsync();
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

    // Без владения busy-флагом: вызывается из CustomDeactivateAsync и из
    // смены цели в CustomActivateAsync, которые уже держат занятость.
    private async Task CustomDeactivateCoreAsync()
    {
        if (_customCapturing)
            await CustomStopCaptureAsync("Trace_StopManual", manageBusy: false);
        _customAliveTimer?.Stop();
        await FlushCustomReaderAsync();
        _customReader = null;
        await _traceClient.DeactivateAsync(_unloadProbeAfterTrace);
        StudioLog.Info($"custom probe deactivated records={_customRaw.Count}");
    }

    // ── Запись ──────────────────────────────────────────────────────────────

    private async Task CustomStartCaptureAsync()
    {
        if (_customReader is null)
            return;
        _traceAnalysisRunning = true;
        UpdateTraceButtonState();
        try
        {
            var result = await _traceClient.StartCaptureAsync();
            if (!result.Ok)
            {
                StudioLog.Warn("custom capture start failed: " + result.Error);
                StatusText.Text = result.Error;
                return;
            }
            _customStopNote = "";
            ResetCustomTraceData();
            _customAnchor = TraceLogTimeAnchor.Capture();
            _customReader.Reset();
            _customReader.Start();
            _customCapturing = true;
            // Во время записи вид — плоский список: дерево не строится.
            _traceView = TraceViewKind.Flat;
            ApplyTraceViewVisibility();
            StudioLog.Info("custom capture started");
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.CustomStartCaptureAsync", ex);
            StudioLog.Warn("custom capture start failed: " + ex);
        }
        finally
        {
            _traceAnalysisRunning = false;
            UpdateTraceButtonState();
        }
    }

    // Остановка: сначала выключаем запись в цели, потом дочитываем хвост кольца
    // и дожидаемся, пока все уже поставленные в очередь UI-пакеты применятся.
    private async Task CustomStopCaptureAsync(string reasonKey, bool manageBusy)
    {
        if (!_customCapturing)
            return;
        _customCapturing = false;
        _customStopNote = reasonKey;
        if (manageBusy)
            _traceAnalysisRunning = true;
        UpdateTraceButtonState();
        try
        {
            var result = await _traceClient.StopCaptureAsync();
            if (!result.Ok)
                StudioLog.Warn("custom capture stop: " + result.Error);
            await FlushCustomReaderAsync();
            _currentTraceRaw = _customRaw;
            _traceView = TraceViewKind.Flat;
            ApplyTraceViewVisibility();
            StudioLog.Info($"custom capture stopped records={_customRaw.Count} reason={reasonKey} overflow={_customOverflow}");
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.CustomStopCaptureAsync", ex);
            StudioLog.Warn("custom capture stop failed: " + ex);
        }
        finally
        {
            if (manageBusy)
                _traceAnalysisRunning = false;
            UpdateTraceButtonState();
        }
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
        UpdateCustomStatus();
        if (!_customCapturing)
            return;
        if (_customOverflow)
            _ = CustomStopCaptureAsync("Trace_StopOverflow", manageBusy: true);
        else if (limitHit || _customRaw.Count >= CustomTraceMaxRecords)
            _ = CustomStopCaptureAsync("Trace_StopLimit", manageBusy: true);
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
            // Цель ушла: сначала останавливаем запись, потом снимаем зонд.
            StudioLog.Warn("custom probe: target process exited");
            await CustomStopCaptureAsync("Trace_StopTargetGone", manageBusy: true);
            await CustomDeactivateAsync();
            _customStopNote = "Trace_StopTargetGone";
            UpdateCustomStatus();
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
    }

    private static TraceFlatRow MakeFlatRow(int number, TraceRawEntry entry, TraceLogTimeAnchor anchor) =>
        new(
            number.ToString(CultureInfo.InvariantCulture),
            FormatTraceLogTime(entry.Tick64, anchor),
            string.IsNullOrEmpty(entry.Caller) ? "—" : entry.Caller,
            FormatTraceLogApi(entry),
            entry.ThreadId.ToString(CultureInfo.InvariantCulture),
            entry);

    // Плоский список для уже собранной трассы (после остановки или для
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
        ShowTraceAnalysisOverlay(T("Trace_ViewRebuilding"));
        try
        {
            // Дать шторке отрисоваться до тяжёлой работы.
            await Task.Yield();
            if (target == TraceViewKind.Tree)
            {
                if (ReferenceEquals(_treeRawBuilt, raw))
                    _traceView = TraceViewKind.Tree;
                else
                    await RefreshTraceLog(raw); // RefreshTraceLog выставит Tree и _treeRawBuilt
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
            HideTraceAnalysisOverlay();
            _traceAnalysisRunning = false;
            ApplyTraceViewVisibility();
            UpdateTraceButtonState();
        }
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
        string text = "";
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
