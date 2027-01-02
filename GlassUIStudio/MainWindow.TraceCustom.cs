using System.Collections.ObjectModel;
using System.Globalization;
using GlassUIStudio.Models;
using GlassUIStudio.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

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
    // Потолок собранных записей ручного захвата (настройка «Трасса», шаг 100).
    // Нативное кольцо остаётся 16384 записей (буфер между целью и читателем);
    // этот потолок — размер трассы в памяти студии. Читается при активации зонда:
    // изменение в настройках действует со следующего захвата.
    private int _customMaxRecords = StudioTraceLimit.Default;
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
    // Сколько записей кольцо перезаписало, пока читатель до них не дошёл:
    // число попадает в уведомление о переполнении, иначе причина остановки
    // («почему на 24 964 записях, если лимит 300 000») остаётся невидимой.
    private long _customLostRecords;
    private bool _customStopRequested;
    // Трассы потоков (в порядке первого появления) — единственный источник для списка,
    // дерева и экспорта. Общего снимка нет.
    private readonly List<ThreadTrace> _threadTraces = new();
    private readonly Dictionary<uint, ThreadTrace> _threadTraceById = new();
    private int _traceTotal;
    // Версия трассы: список и дерево перестраиваются, только если их версия отстаёт.
    private int _traceVersion;
    private int _flatBuiltVersion = -1;
    private int _treeBuiltVersion = -1;
    private TraceRingReader? _customReader;
    private DispatcherQueueTimer? _customAliveTimer;
    private TraceLogTimeAnchor? _customAnchor;
    // Ключ ресурса причины последней остановки записи (или пусто).
    private string _customStopNote = "";
    // Плоский вид: вкладка на поток (как в дереве). Строки потока — в его списке.
    private readonly ObservableCollection<TraceFlatThread> _flatThreads = new();
    private readonly Dictionary<uint, TraceFlatThread> _flatThreadById = new();
    private readonly Dictionary<TraceFlatThread, ListView> _flatViews = new();
    // Последняя известная вертикальная прокрутка списка: уменьшение = пользователь ушёл вверх.
    private readonly Dictionary<TraceFlatThread, double> _flatScrollOffsets = new();
    private int _flatTotal;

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
        // Кнопка — тумблер: включена, пока зонд активен (идёт запись в цели
        // или ещё не завершён разовый сбор).
        TraceButton.IsChecked = ProbeActiveForButton();
        if (!IsCustomMode)
        {
            TraceButton.Content = T("Btn_Trace");
            // Этап 4: на офлайн-заглушке (мёртвый HWND) собирать нечего.
            TraceButton.IsEnabled = !_autoProbe && !busy && !_selectedOffline;
        }
        else if (_traceClient.IsCustomActive)
        {
            TraceButton.Content = T("Trace_CustomDeactivate");
            TraceButton.IsEnabled = !busy;
        }
        else
        {
            TraceButton.Content = T("Trace_CustomActivate");
            TraceButton.IsEnabled = !busy && _selected is not null && !_selectedOffline;
        }
        UpdateTraceViewToggles();
        UpdateCustomStatus();
    }

    // «Зонд активен» для тумблера трассы: идёт запись в цели (ручной режим),
    // идёт разовый сбор или ещё не завершена активация.
    private bool ProbeActiveForButton() =>
        _traceClient.IsCustomActive || _customCapturing || _traceAnalysisRunning;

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
        // Этап 2: прошлая цель недействительна, пока новая не зафиксирована ниже.
        _customDraftTarget = null;
        UpdateTraceButtonState();
        try
        {
            if (_traceClient.IsCustomActive && _traceClient.CustomPid != info.ProcessId)
                await CustomDeactivateCoreAsync("Trace_StopManual");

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
            // Этап 2: замораживаем цель записи — выбор за время записи может
            // смениться, а трасса привязана к окну активации.
            // Этап 5b: привязка — WindowId карты окон, путь — замороженный
            // отображаемый текст для заголовка трассы.
            var customId = MapIdForTarget(info);
            if (customId is null)
                StudioLog.Warn("custom draft disabled: target is not bound to the window map.");
            else
                _customDraftTarget = new DraftTarget(
                    info.ProcessId, info.ExeName, info.ProcessArch,
                    info.Hwnd.ToInt64(), info.ClassName,
                    customId, DisplayPathOrId(customId));
            _customStopNote = "";
            _customStopRequested = false;
            _customMaxRecords = StudioTraceLimit.Load();
            // Новая запись снимает уведомления прошлой.
            HideNotice(TraceOverflowNoticeKey);
            HideNotice(TraceLimitNoticeKey);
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
        // Остановка по переполнению или лимиту — явное уведомление; ручная остановка — без него.
        if (reasonKey == "Trace_StopOverflow")
            ShowNotice(TraceOverflowNoticeKey, StudioNoticeSeverity.Critical,
                T("Trace_NoticeOverflowTitle"),
                F("Trace_NoticeOverflowBody", _customLostRecords.ToString("N0", CultureInfo.CurrentCulture)));
        else if (reasonKey == "Trace_StopLimit")
            ShowNotice(TraceLimitNoticeKey, StudioNoticeSeverity.Caution,
                T("Trace_NoticeLimitTitle"), T("Trace_NoticeLimitBody"));
        _customAliveTimer?.Stop();
        if (_customCapturing)
            await StopRecordingCoreAsync();
        await FlushCustomReaderAsync();
        _customReader = null;
        await _traceClient.DeactivateAsync(_unloadProbeAfterTrace);
        // Этап 2: запись уходит в слот Custom окна активации (молча заменяет
        // старую). Пустую запись не сохраняем — она не должна затирать трассу.
        if (_customDraftTarget is not null)
        {
            var entries = _threadTraces.SelectMany(t => t.Entries).ToList();
            await SaveCustomTraceAsync(entries, _customAnchor ?? TraceLogTimeAnchor.Capture());
        }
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
        foreach (var thread in _flatThreads)
            thread.FollowTail = true;
        _customCapturing = true;
        // Во время записи вид — плоский список: дерево не строится.
        _traceView = TraceViewKind.Flat;
        ApplyTraceViewVisibility();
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
        // Все строки уже на месте: подписи вкладок получают точное число.
        RefreshFlatLineCounts();
    }

    private void RefreshFlatLineCounts()
    {
        foreach (var thread in _flatThreads)
            thread.FlushLineCount(thread.Rows.Count);
    }

    // Вызывается на рабочем потоке читателя: только постановка в UI-очередь.
    private void CustomBatchReady(TraceRingBatch batch)
    {
        DispatcherQueue.TryEnqueue(() => ApplyCustomBatch(batch));
    }

    private void ApplyCustomBatch(TraceRingBatch batch)
    {
        if (batch.GapCount > 0)
        {
            _customOverflow = true;
            _customLostRecords += batch.GapCount;
        }
        var anchor = _customAnchor ?? TraceLogTimeAnchor.Capture();
        var wasEmpty = _flatTotal == 0;
        var followTail = _customCapturing && SelectedFlatThread() is { FollowTail: true };
        var limitHit = false;
        foreach (var entry in batch.Entries)
        {
            if (_traceTotal >= _customMaxRecords)
            {
                limitHit = true;
                break;
            }
            // Запись попадает в трассу своего потока; номер строки — внутри потока.
            var trace = ThreadTraceFor(entry.ThreadId);
            trace.Entries.Add(entry);
            _traceTotal++;
            AddFlatRow(entry.ThreadId, MakeFlatRow(trace.Entries.Count, entry, anchor));
        }
        BumpTraceVersion(keepFlatInSync: true);
        if (wasEmpty && _flatTotal > 0)
            UpdateTraceUiState();
        if (followTail)
            ScrollFlatListToTail();
        UpdateCustomStatus();
        if (!_customCapturing || _customStopRequested)
            return;
        // Переполнение кольца и потолок записей останавливают запись так же,
        // как ручная деактивация: зонд снимается, трасса остаётся.
        if (_customOverflow || limitHit || _traceTotal >= _customMaxRecords)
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
        ClearTraceSession();
        _customOverflow = false;
        _customLostRecords = 0;
        EnsureFlatListBound();
    }

    private void EnsureFlatListBound()
    {
        BindFlatTabs();
        FillFlatHeaderLabels();
        ApplyFlatColumnWidths();
    }

    // Привязка вкладок к потокам и выбор первой. Выбор на непривязанном TabView
    // не сохраняется, поэтому вызывается и после привязки, и после каждого добавления.
    private void BindFlatTabs()
    {
        if (TraceFlatTabView is null)
            return;
        var bound = ReferenceEquals(TraceFlatTabView.TabItemsSource, _flatThreads);
        if (!bound)
            TraceFlatTabView.TabItemsSource = _flatThreads;
        // Выбор переживает перестройку только если он указывает на вкладку из
        // нового набора: после очистки в SelectedItem мог остаться закрытый
        // поток, и тогда ни одна вкладка не выбрана — контента не видно.
        var selected = TraceFlatTabView.SelectedItem as TraceFlatThread;
        if (_flatThreads.Count > 0 && (selected is null || !_flatThreads.Contains(selected)))
            TraceFlatTabView.SelectedItem = _flatThreads[0];
        RefreshThreadTabTints();
    }

    // Язычки вкладок подкрашиваются, только когда потоков несколько: один
    // поток различать не с чем. Оттенок — по номеру потока, поэтому он один
    // и тот же у дерева и у плоского списка.
    private void RefreshThreadTabTints()
    {
        var flatTinted = _flatThreads.Count > 1;
        foreach (var thread in _flatThreads)
            thread.TabTint = flatTinted ? TabTintBrush(OrdinalForThread(thread.ThreadId)) : null;
        var treeTinted = TraceThreads.Count > 1;
        foreach (var thread in TraceThreads)
            thread.TabTint = treeTinted ? TabTintBrush(OrdinalForThread(thread.ThreadId)) : null;
    }

    // Кисти оттенков живут здесь и создаются только на UI-потоке: SolidColorBrush —
    // объект XAML, а проекция дерева строится на потоке пула. Кисть на поток
    // оттенка одна и та же, поэтому повторное присваивание привязку не дёргает.
    private readonly Brush?[] _tabTintBrushes = new Brush?[TraceThreadTabStyle.PaletteSize];

    private Brush TabTintBrush(int ordinal)
    {
        var index = TraceThreadTabStyle.TintIndexFor(ordinal);
        if (_tabTintBrushes[index] is { } cached)
            return cached;
        var brush = new SolidColorBrush(TraceThreadTabStyle.TintColorAt(index));
        _tabTintBrushes[index] = brush;
        return brush;
    }

    // Выбор вкладки потока: какой список сейчас показан.
    private void TraceFlatTabView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var thread = TraceFlatTabView.SelectedItem as TraceFlatThread;
        // Список на невидимой вкладке не прокручивался: догоняем хвост при показе.
        if (_customCapturing && thread is { FollowTail: true })
            ScrollFlatListToTail();
    }

    private void FillFlatHeaderLabels()
    {
        foreach (var text in CollectByTag<TextBlock>(TraceFlatTabView, "FlatColNumber"))
            text.Text = T("Log_ColNumber");
        foreach (var text in CollectByTag<TextBlock>(TraceFlatTabView, "FlatColTime"))
            text.Text = T("Log_ColTime");
        foreach (var text in CollectByTag<TextBlock>(TraceFlatTabView, "FlatColModule"))
            text.Text = T("Log_ColModule");
        foreach (var text in CollectByTag<TextBlock>(TraceFlatTabView, "FlatColApi"))
            text.Text = T("Log_ColApi");
    }

    // Список потока создаётся шаблоном вкладки: подключаем подписки и ширины.
    private void TraceFlatList_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ListView list || list.DataContext is not TraceFlatThread thread)
            return;
        list.ContainerContentChanging -= TraceFlatList_ContainerContentChanging;
        list.ContainerContentChanging += TraceFlatList_ContainerContentChanging;
        _flatViews[thread] = list;
        // Горизонтальная прокрутка списка синхронизирует шапку потока.
        if (FindVisualDescendant<ScrollViewer>(list) is { } inner)
        {
            inner.ViewChanged -= FlatInnerScroll_ViewChanged;
            inner.ViewChanged += FlatInnerScroll_ViewChanged;
        }
        FillFlatHeaderLabels();
        ApplyFlatColumnWidths();
    }

    private void FlatInnerScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (sender is not ScrollViewer inner || FindTagAncestor(inner, "FlatThreadRoot") is not { } root)
            return;
        if (root.DataContext is TraceFlatThread thread)
            UpdateFlatFollow(thread, inner);
        foreach (var header in CollectByTag<ScrollViewer>(root, "FlatHeaderScroll"))
        {
            if (Math.Abs(header.HorizontalOffset - inner.HorizontalOffset) > 0.5)
                header.ChangeView(inner.HorizontalOffset, null, null, true);
        }
    }

    // Следование за хвостом: сброс при движении вверх (колесо, клавиши, полоса),
    // включение при достижении конца. Рост ScrollableHeight при записи не меняет флаг:
    // он растёт, а смещение остаётся прежним.
    private void UpdateFlatFollow(TraceFlatThread thread, ScrollViewer inner)
    {
        var previous = _flatScrollOffsets.GetValueOrDefault(thread, 0);
        var offset = inner.VerticalOffset;
        _flatScrollOffsets[thread] = offset;
        if (thread.FollowTail && offset < previous - 0.5)
        {
            thread.FollowTail = false;
        }
        else if (!thread.FollowTail && offset >= inner.ScrollableHeight - 40)
        {
            thread.FollowTail = true;
        }
    }

    // Список выбранного потока (null, если вкладка ещё не загружена).
    private ListView? SelectedFlatView()
    {
        var thread = SelectedFlatThread();
        return thread is not null && _flatViews.TryGetValue(thread, out var view) ? view : null;
    }

    // Выбранный поток — только из текущего набора: после очистки в SelectedItem
    // может остаться закрытый поток, и тогда выбор — первый существующий.
    private TraceFlatThread? SelectedFlatThread()
    {
        var selected = TraceFlatTabView?.SelectedItem as TraceFlatThread;
        return selected is not null && _flatThreads.Contains(selected)
            ? selected
            : _flatThreads.FirstOrDefault();
    }

    // Порядковый номер потока в сеансе. Букву вкладки выдают обе проекции —
    // дерево и плоский список, — поэтому она берётся отсюда, а не из порядка
    // построения вида: один поток читается одинаково в обоих.
    private readonly Dictionary<uint, int> _threadOrdinals = [];
    private int _nextThreadOrdinal;

    private int OrdinalForThread(uint threadId)
    {
        if (_threadOrdinals.TryGetValue(threadId, out var ordinal))
            return ordinal;
        ordinal = _nextThreadOrdinal++;
        _threadOrdinals[threadId] = ordinal;
        return ordinal;
    }

    // Вкладка потока: буква, оттенок язычка и ThreadId в тултипе. Число строк
    // приходит из строк трассы — оно же у дерева и у плоского списка.
    private void DecorateFlatTab(TraceFlatThread thread) =>
        DecorateTab(thread.ThreadId, (label, tint, tip) =>
        {
            thread.TabLabel = label;
            thread.TabTint = tint;
            thread.TabTooltip = tip;
        });

    private void DecorateTreeTab(TraceThreadLogViewModel thread) =>
        DecorateTab(thread.ThreadId, (label, tint, tip) =>
        {
            thread.TabLabel = label;
            thread.TabTint = tint;
            thread.TabTooltip = tip;
        });

    private void DecorateTab(uint threadId, Action<string, Brush?, string> apply)
    {
        var ordinal = OrdinalForThread(threadId);
        apply(TraceThreadTabStyle.LetterFor(ordinal),
            TabTintBrush(ordinal),
            F("Trace_ThreadHeaderFormat", threadId));
    }

    private TraceFlatThread FlatThreadFor(uint threadId)
    {
        if (_flatThreadById.TryGetValue(threadId, out var existing))
            return existing;
        var thread = new TraceFlatThread(threadId)
        {
            Header = F("Trace_ThreadHeaderFormat", threadId),
            CanClose = !_customCapturing,
        };
        DecorateFlatTab(thread);
        _flatThreadById[threadId] = thread;
        _flatThreads.Add(thread);
        BindFlatTabs();
        return thread;
    }

    private void AddFlatRow(uint threadId, TraceFlatRow row)
    {
        var thread = FlatThreadFor(threadId);
        thread.Rows.Add(row);
        // «N lines» на вкладке: строк ровно столько, сколько записей потока
        // (подпись обновляется с троттлингом, точное число ставит конец сбора).
        thread.NoteLineCount(thread.Rows.Count);
        if (row.ApiText.Length > thread.MaxApiChars)
            thread.MaxApiChars = row.ApiText.Length;
        thread.ContentWidth = FlatThreadContentWidth(thread);
        _flatTotal++;
    }

    // Закрытие вкладки плоского списка: трасса потока (строки и записи) удаляется.
    // Во время сбора закрытие запрещено.
    private async void TraceFlatTabView_TabCloseRequested(object sender, TabViewTabCloseRequestedEventArgs args)
    {
        var thread = args.Item as TraceFlatThread ?? args.Tab.Tag as TraceFlatThread;
        if (thread is null || !thread.CanClose || !_flatThreads.Contains(thread))
            return;
        // Трасса проекта: подтверждение и удаление из проекта (см. TraceDelete).
        if (await TryDeleteStoredTraceFromTabAsync())
            return;
        if (!_flatThreads.Contains(thread))
            return;
        RemoveTraceThreadData(thread.ThreadId);
    }

    // Закрытие вкладки (дерево или плоский список) удаляет трассу потока целиком:
    // его записи в общей трассе, строки плоского списка и данные дерева.
    private void RemoveTraceThreadData(uint threadId)
    {
        if (_flatThreadById.TryGetValue(threadId, out var flat))
        {
            _flatThreads.Remove(flat);
            _flatThreadById.Remove(threadId);
            _flatViews.Remove(flat);
            _flatScrollOffsets.Remove(flat);
            _flatSelectedRows.Remove(flat);
            _flatTotal -= flat.Rows.Count;
        }
        if (_threadTraceById.Remove(threadId, out var trace))
        {
            _threadTraces.Remove(trace);
            _traceTotal -= trace.Entries.Count;
        }
        BumpTraceVersion(keepFlatInSync: true);
        if (_threadTraces.Count == 0)
        {
            ClearTraceSession();
            return;
        }
        BindFlatTabs();
        UpdateTraceUiState();
        UpdateCustomStatus();
    }

    // Трасса потоков: создание, замена, версии.
    private ThreadTrace ThreadTraceFor(uint threadId)
    {
        if (!_threadTraceById.TryGetValue(threadId, out var trace))
        {
            trace = new ThreadTrace(threadId);
            _threadTraceById[threadId] = trace;
            _threadTraces.Add(trace);
        }
        return trace;
    }

    private void ClearTraceStore()
    {
        _threadTraces.Clear();
        _threadTraceById.Clear();
        // Буквы вкладок принадлежат трассе: новая трасса начинается с A.
        _threadOrdinals.Clear();
        _nextThreadOrdinal = 0;
        _traceTotal = 0;
        _traceVersion++;
    }

    // Автоматический разбор: общий снимок раскладывается по трассам потоков.
    private void ReplaceTraceStore(IReadOnlyList<TraceRawEntry> raw)
    {
        ClearTraceStore();
        foreach (var entry in raw)
            ThreadTraceFor(entry.ThreadId).Entries.Add(entry);
        _traceTotal = raw.Count;
        _traceVersion++;
    }

    // Версия трассы растёт при каждом изменении. Если список был актуален
    // и не перестраивался, он остаётся актуальным (keepFlatInSync).
    private void BumpTraceVersion(bool keepFlatInSync)
    {
        var flatInSync = _flatBuiltVersion == _traceVersion;
        _traceVersion++;
        if (keepFlatInSync && flatInSync)
            _flatBuiltVersion = _traceVersion;
    }

    // Полный сброс сессии: вкладки, строки, трассы потоков. Вызывается при смене
    // цели, новом сборе и когда не осталось ни одной трассы.
    private void ClearTraceSession()
    {
        ClearTraceThreads();
        ClearTraceStore();
        // Этап 4: сессия сброшена — выбора нет, офлайн-флаг тоже.
        _selectedOffline = false;
        // Якорь принадлежит содержимому: новая цель/сбор — новый якорь
        // (иначе построение подхватило бы чужое время через ??=).
        _traceLogTimeAnchor = null;
        _flatBuiltVersion = _traceVersion;
        _treeBuiltVersion = -1;
    }

    // Уведомления трассы живут в общей системе (MainWindow.Notices.cs): переполнение
    // кольца — красное (данные потеряны), лимит записей — жёлтое.
    private const string TraceOverflowNoticeKey = "trace-overflow";
    private const string TraceLimitNoticeKey = "trace-limit";

    // Контекстное меню плоского списка: то же, что у дерева (копирование ячейки/строки, экспорт).
    private void TraceFlatList_ContextRequested(object sender, ContextRequestedEventArgs e)
    {
        if (sender is not ListView list || e.OriginalSource is not DependencyObject source ||
            FindAncestor<ListViewItem>(source) is not { } item || item.Content is not TraceFlatRow row)
            return;
        list.SelectedItem = row;
        var x = e.TryGetPosition(item, out var position) ? position.X : 0;
        // Границы колонок: №, время, вызыватель (колонка «Модуль»), API; разделители по 6 px.
        var numberEnd = _logNumberWidth + 6;
        var timeEnd = numberEnd + _logTimeWidth + 6;
        var callerEnd = timeEnd + _logModuleWidth + 6;
        var cell = x < numberEnd ? row.NumberText
                 : x < timeEnd ? row.TimeText
                 : x < callerEnd ? row.Caller
                 : row.ApiText;
        ShowTraceRowMenu(item, e, cell,
            $"{row.NumberText}\t{row.TimeText}\t{row.Caller}\t{row.ApiText}");
    }

    private void ClearFlatThreads()
    {
        // Выбор вкладки указывает на удалённый поток: без сброса TabView держал
        // бы ссылку на него и после новой привязки не показал бы ничего.
        if (TraceFlatTabView is not null)
            TraceFlatTabView.SelectedItem = null;
        _flatThreads.Clear();
        _flatThreadById.Clear();
        _flatViews.Clear();
        _flatScrollOffsets.Clear();
        _flatSelectedRows.Clear();
        _flatTotal = 0;
    }

    // Ширина содержимого — по той же формуле, что у дерева: колонки, разделители
    // и ширина API по самой длинной строке потока.
    private double FlatThreadContentWidth(TraceFlatThread thread) =>
        TraceLogColumnPixels(new GridLength(_logNumberWidth)) +
        TraceLogColumnPixels(new GridLength(_logTimeWidth)) +
        TraceLogColumnPixels(new GridLength(_logModuleWidth)) +
        18 + 8 +
        Math.Min(thread.MaxApiChars, TraceLogApiMaxEstimateChars) * TraceApiCharWidth();

    private static TraceFlatRow MakeFlatRow(int number, TraceRawEntry entry, TraceLogTimeAnchor anchor) =>
        new(
            number.ToString(CultureInfo.InvariantCulture),
            FormatTraceLogTime(entry.Tick64, anchor),
            string.IsNullOrEmpty(entry.Caller) ? "—" : entry.Caller,
            FormatTraceLogApi(entry),
            (number & 1) == 0 ? Visibility.Visible : Visibility.Collapsed,
            entry);

    // Плоский список для уже собранной трассы (после записи или для
    // автоматической трассы). Строки готовятся на рабочем потоке, а добавляются
    // пакетами на UI с отдачей кадров — шторка с бубликом продолжает крутиться.
    private async Task RebuildFlatRowsAsync(TraceLogTimeAnchor? timeAnchor = null)
    {
        // Вкладки должны быть привязаны до добавления потоков: иначе выбор
        // вкладки теряется, и список остаётся пустым.
        BindFlatTabs();
        // Снапшот из черновика (этап 3) передаёт свой якорь, чтобы время
        // совпало с исходным сбором; свежие построения — как раньше.
        var anchor = timeAnchor ?? TraceLogTimeAnchor.Capture();
        var traces = _threadTraces.ToList();
        var rows = await Task.Run(() =>
        {
            var built = new List<(uint ThreadId, TraceFlatRow Row)>();
            foreach (var trace in traces)
            {
                for (var i = 0; i < trace.Entries.Count; i++)
                    built.Add((trace.ThreadId, MakeFlatRow(i + 1, trace.Entries[i], anchor)));
            }
            return built;
        });
        ClearFlatThreads();
        for (var i = 0; i < rows.Count; i++)
        {
            AddFlatRow(rows[i].ThreadId, rows[i].Row);
            if ((i + 1) % FlatRebuildChunk == 0)
                await Task.Yield();
        }
        // Строки построены: подписи вкладок получают точное число строк.
        RefreshFlatLineCounts();
        _flatBuiltVersion = _traceVersion;
        // Строки построены — состояние вида пересчитывается здесь же. Видимость
        // области, пустая подсказка и карточка вызова зависят от их наличия, а
        // до этой строки плоский вид оставался в том виде, в каком его оставила
        // очистка: загруженная сохранённая трасса была в данных, но не на экране
        // (лечилось только переключением вида, которое пересчитывает состояние).
        EnsureFlatListBound();
        UpdateTraceUiState();
    }

    private void ScrollFlatListToTail()
    {
        var thread = SelectedFlatThread();
        if (thread is null || thread.Rows.Count == 0 || !_flatViews.TryGetValue(thread, out var view))
            return;
        view.ScrollIntoView(thread.Rows[^1]);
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

    // Выделение плоского списка по потоку: штатный фон Selected контейнера
    // перекрывается зеброй строк, поэтому выделение рисует оверлей
    // FlatSelectBorder поверх содержимого — как HighlightBrush у дерева.
    private readonly Dictionary<TraceFlatThread, TraceFlatRow> _flatSelectedRows = [];

    private void TraceFlatList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ListView list)
            return;
        SyncFlatSelectionOverlay(list);
        if (list.SelectedItem is not TraceFlatRow row)
            return;
        // Карточка вызова работает от Node.Entry; без владельца-потока карта
        // объектов строится только по записи (как для вызова без дерева).
        UpdateTraceUiState(new TraceLogRowViewModel
        {
            Node = new TraceLogNode { Entry = row.Raw },
        });
    }

    private void SyncFlatSelectionOverlay(ListView list)
    {
        if (list.DataContext is not TraceFlatThread thread)
            return;
        var selected = list.SelectedItem as TraceFlatRow;
        if (_flatSelectedRows.TryGetValue(thread, out var old) && !ReferenceEquals(old, selected))
        {
            if (list.ContainerFromItem(old) is ListViewItem oldContainer &&
                FindFlatSelectionBorder(oldContainer) is { } oldBorder)
                oldBorder.Visibility = Visibility.Collapsed;
            _flatSelectedRows.Remove(thread);
        }
        if (selected is not null)
        {
            _flatSelectedRows[thread] = selected;
            if (list.ContainerFromItem(selected) is ListViewItem container)
                ShowFlatSelectionBorder(container);
        }
    }

    private void ShowFlatSelectionBorder(ListViewItem container)
    {
        if (FindFlatSelectionBorder(container) is { } border)
        {
            border.BorderBrush = WindowNode.SelectedHighlightBrush;
            border.Visibility = Visibility.Visible;
        }
    }

    // ── Вид: переключатели и перестройка ────────────────────────────────────

    private void TraceViewToggle_Click(object sender, RoutedEventArgs e)
    {
        var target = ReferenceEquals(sender, TraceViewFlatToggle) ? TraceViewKind.Flat : TraceViewKind.Tree;
        _ = SetTraceViewAsync(target);
    }

    private async Task SetTraceViewAsync(TraceViewKind target)
    {
        if (target == _traceView || _customCapturing || _traceAnalysisRunning)
        {
            UpdateTraceViewToggles();
            return;
        }
        // Вид можно выбрать до сбора: пустая трасса — просто смена вида без построения.
        if (_traceTotal == 0)
        {
            _traceView = target;
            ApplyTraceViewVisibility();
            UpdateTraceViewToggles();
            return;
        }
        _traceAnalysisRunning = true;
        UpdateTraceButtonState();
        ShowTraceViewBuildPanel(T("Trace_ViewRebuilding"));
        IProgress<double> progress = new Progress<double>(ReportTraceViewProgress);
        progress.Report(0);
        try
        {
            // Дать шторке отрисоваться до тяжёлой работы.
            await Task.Yield();
            if (target == TraceViewKind.Tree)
            {
                if (_treeBuiltVersion == _traceVersion)
                    _traceView = TraceViewKind.Tree;
                else
                {
                    await BuildTreeFromTracesAsync(progress);
                    await WaitForActiveTraceListBoundAsync(progress: progress);
                    progress.Report(1);
                }
            }
            else
            {
                if (_flatBuiltVersion != _traceVersion)
                    await RebuildFlatRowsAsync();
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
            HideTraceViewBuildPanel();
            _traceAnalysisRunning = false;
            ApplyTraceViewVisibility();
            UpdateTraceButtonState();
        }
    }

    // Перестройка вида: список карточки очищается, показываются бублик, полоска и строка.
    private bool _traceViewBuildActive;

    private void ShowTraceViewBuildPanel(string text)
    {
        if (TraceViewBuildPanel is null)
            return;
        _traceViewBuildActive = true;
        TraceViewBuildBar.Value = 0;
        TraceViewBuildText.Text = text;
        TraceViewBuildRing.IsActive = true;
        TraceViewBuildPanel.Visibility = Visibility.Visible;
        UpdateTraceUiState();
    }

    // Доля работы (0..1) -> полоска панели.
    private void ReportTraceViewProgress(double fraction)
    {
        if (TraceViewBuildBar is null)
            return;
        TraceViewBuildBar.Value = Math.Clamp(fraction, 0, 1) * 100;
    }

    private void HideTraceViewBuildPanel()
    {
        _traceViewBuildActive = false;
        if (TraceViewBuildPanel is null)
            return;
        TraceViewBuildRing.IsActive = false;
        TraceViewBuildPanel.Visibility = Visibility.Collapsed;
    }

    // Список материализуется асинхронно: шаблон применяется на проходе
    // layout. Шторку снимаем только после того, как список активной вкладки
    // привязан к видимой проекции, иначе на короткое время видна пустая область.
    // Шаблон презентера применяется асинхронно, поэтому ждём привязки
    // (ограниченно по времени).
    private async Task WaitForActiveTraceListBoundAsync(int timeoutMs = 5000, IProgress<double>? progress = null)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            var thread = GetActiveTraceThread();
            if (thread is null || thread.VisibleRows.Count == 0)
                return;
            var list = FindTraceLists(thread).FirstOrDefault(candidate => candidate.IsLoaded);
            if (list is not null && ReferenceEquals(list.ItemsSource, thread.VisibleRows))
                return;
            if (Environment.TickCount64 >= deadline)
            {
                StudioLog.Warn("trace list bind wait timed out; showing the view anyway");
                return;
            }
            progress?.Report(0.9);
            TraceThreadTabView.UpdateLayout();
            await Task.Delay(16);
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
        // Вид выбирается и до сбора трассы; недоступен только во время записи и анализа.
        var enabled = !_customCapturing && !_traceAnalysisRunning;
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
            var count = _traceTotal.ToString("N0", CultureInfo.CurrentCulture);
            if (_customCapturing)
                text = F("Trace_CaptureStatusRecording", count, _customMaxRecords.ToString("N0", CultureInfo.CurrentCulture));
            else if (_traceClient.IsCustomActive)
                text = F("Trace_CaptureStatusActive", count);
            else if (_traceTotal > 0)
                text = F("Trace_CaptureStatusStopped", count);
        }
        else if (_traceTotal > 0)
            text = F("Trace_CaptureStatusStopped", _traceTotal.ToString("N0", CultureInfo.CurrentCulture));
        TraceCaptureStatusText.Text = text;
        TraceCaptureStatusText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        // Текст счётчика изменился — проверить, помещается ли шапка в одну строку.
        TraceCaptureStatusText.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        UpdateTraceHeaderLayout(TraceHeaderGrid.ActualWidth);
    }
}
