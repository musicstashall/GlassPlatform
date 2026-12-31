using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using GlassUIStudio.Models;
using GlassUIStudio.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using System.Runtime.CompilerServices;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace GlassUIStudio;

public sealed partial class MainWindow : Window
{

    private List<CallParamRow> _callParamRoots = [];
    // Выбранный вызов и карта объектов: переключатель Before в шапке карточки
    // перестраивает строки из той же записи, не перечитывая трассу.
    private TraceRawEntry? _callParamEntry;
    private IReadOnlyDictionary<uint, TraceLogRowViewModel>? _callParamObjectMap;
    private bool _callParamShowBefore;

    // Развёрнутая проекция карточки: плоский список видимых строк с
    // пересчётом полос по видимому порядку (как в дереве трассы).
    private List<CallParamRow> FlattenCallParams()
    {
        var flat = new List<CallParamRow>();
        void Walk(IReadOnlyList<CallParamRow> rows, int level)
        {
            foreach (var paramRow in rows)
            {
                paramRow.Level = level;
                paramRow.IsAltRow = (flat.Count & 1) == 1;
                flat.Add(paramRow);
                if (paramRow.IsExpanded && paramRow.HasChildren)
                    Walk(paramRow.Children, level + 1);
            }
        }
        Walk(_callParamRoots, 0);
        return flat;
    }

    private void RefreshCallParamsList() =>
        CallParamsList.ItemsSource = FlattenCallParams();

    private bool _callParamToggleAnimating;
    private CancellationTokenSource? _callParamAnimCts;

    // Режим столбца значений: до вызова оригинала вместо значений после вызова.
    // Строки строятся заново из сохранённой записи; трасса и объектная карта не
    // пересобираются, а состояние режима переживает выбор другой строки.
    private void CallParamBeforeToggle_Click(object sender, RoutedEventArgs e)
    {
        _callParamShowBefore = CallParamBeforeToggle.IsChecked == true;
        // Подпись столбца не меняется: режим показывает сама кнопка, а длинная
        // подпись в узкой шапке переносилась на вторую строку.
        if (_callParamEntry is not { } entry)
            return;
        _callParamRoots = BuildCallParamRows(entry, _callParamObjectMap, _callParamShowBefore);
        RefreshCallParamsList();
    }

    private async void CallParamExpand_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CallParamRow paramRow } || !paramRow.HasChildren)
            return;
        try
        {
            await AnimateCallParamToggleAsync(paramRow);
        }
        catch (OperationCanceledException)
        {
            // Смена выбранного вызова отменяет анимацию; finally всё равно
            // приводит строки в согласованное состояние.
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.CallParamExpand_Click", ex);
        }
    }

    // Разворот строки карточки — компенсируем скачок layout контр-сдвигом
    // следующих строк и анимируем смещение/прозрачность за 180 мс.
    // Список трассы переключается синхронно без анимации
    // (см. ToggleTraceListNode); привязки Animation* зарезервированы
    // под будущую модель анимации.
    private async Task AnimateCallParamToggleAsync(CallParamRow row)
    {
        if (_callParamToggleAnimating)
            return;
        var expanding = !row.IsExpanded;
        var roots = _callParamRoots;
        if (!TraceLogAnimationsEnabled())
        {
            var instantScroll = FindDescendant<ScrollViewer>(CallParamsList);
            var instantAnchor = CaptureCallParamsScrollAnchor(instantScroll, FlattenCallParams(), row);
            row.IsExpanded = expanding;
            RefreshCallParamsList();
            CallParamsList.UpdateLayout();
            RestoreCallParamsScrollAnchor(instantScroll, FlattenCallParams(), row, instantAnchor);
            return;
        }
        _callParamToggleAnimating = true;
        using var cancellation = new CancellationTokenSource();
        _callParamAnimCts = cancellation;
        var before = FlattenCallParams();
        row.IsExpanded = expanding;
        var after = FlattenCallParams();
        row.IsExpanded = !expanding;
        var beforeSet = before.ToHashSet();
        var afterSet = after.ToHashSet();
        var added = after.Where(item => !beforeSet.Contains(item)).ToList();
        var removed = before.Where(item => !afterSet.Contains(item)).ToList();
        var addedSet = added.ToHashSet();
        var removedSet = removed.ToHashSet();
        var union = before.Concat(after).Distinct().ToList();
        var beforeIndex = before.Select((item, index) => (item, index)).ToDictionary(pair => pair.item, pair => pair.index);
        var afterIndex = after.Select((item, index) => (item, index)).ToDictionary(pair => pair.item, pair => pair.index);
        // Якорь прокрутки — как у дерева трассы: позиция разворачиваемой
        // строки; замена ItemsSource в Refresh может сбросить offset
        // внутреннего ScrollViewer, восстановление возвращает его на место.
        var scrollViewer = FindDescendant<ScrollViewer>(CallParamsList);
        var scrollAnchor = CaptureCallParamsScrollAnchor(scrollViewer, before, row);
        var startOffsets = new Dictionary<CallParamRow, double>(union.Count);
        var targetOffsets = new Dictionary<CallParamRow, double>(union.Count);
        var applied = false;
        try
        {
            if (expanding)
            {
                // Как у дерева трассы: контр-сдвиг выставляем ДО применения
                // проекции — пересоздаваемые контейнеры сразу рождаются на
                // месте. Высоты добавленных строк ещё не измерены: 28 (фикс).
                var heights = MeasureCallParamHeights(before);
                foreach (var item in union)
                {
                    var start = 0d;
                    if (beforeSet.Contains(item))
                    {
                        var shift = added.Where(addedRow => afterIndex[addedRow] < afterIndex[item])
                            .Sum(addedRow => heights.GetValueOrDefault(addedRow, 28d));
                        start = -shift;
                    }
                    startOffsets[item] = start;
                    targetOffsets[item] = 0d;
                    item.AnimationOffsetY = start;
                    item.AnimationOpacity = addedSet.Contains(item) ? 0 : 1;
                }
                row.IsExpanded = true;
                RefreshCallParamsList();
                applied = true;
                CallParamsList.UpdateLayout();
                RestoreCallParamsScrollAnchor(scrollViewer, after, row, scrollAnchor);
                await AnimateCallParamRowsAsync(union, startOffsets, targetOffsets, addedSet, removedSet, expanding, cancellation.Token);
            }
            else
            {
                var heights = MeasureCallParamHeights(before);
                foreach (var item in union)
                {
                    var target = 0d;
                    if (afterSet.Contains(item))
                    {
                        var shift = removed.Where(removedRow => beforeIndex[removedRow] < beforeIndex[item])
                            .Sum(removedRow => heights.GetValueOrDefault(removedRow, 28d));
                        target = -shift;
                    }
                    startOffsets[item] = 0d;
                    targetOffsets[item] = target;
                    item.AnimationOffsetY = 0d;
                    item.AnimationOpacity = 1;
                }
                await AnimateCallParamRowsAsync(union, startOffsets, targetOffsets, addedSet, removedSet, expanding, cancellation.Token);
                row.IsExpanded = false;
                if (ReferenceEquals(_callParamRoots, roots))
                {
                    RefreshCallParamsList();
                    CallParamsList.UpdateLayout();
                    RestoreCallParamsScrollAnchor(scrollViewer, after, row, scrollAnchor);
                }
                applied = true;
            }
        }
        finally
        {
            if (!applied && ReferenceEquals(_callParamRoots, roots))
            {
                row.IsExpanded = expanding;
                RefreshCallParamsList();
                CallParamsList.UpdateLayout();
                RestoreCallParamsScrollAnchor(scrollViewer, FlattenCallParams(), row, scrollAnchor);
            }
            foreach (var item in union)
            {
                item.AnimationOffsetY = 0;
                item.AnimationOpacity = 1;
            }
            if (ReferenceEquals(_callParamAnimCts, cancellation))
                _callParamAnimCts = null;
            _callParamToggleAnimating = false;
        }
    }

    private Dictionary<CallParamRow, double> MeasureCallParamHeights(IReadOnlyList<CallParamRow> rows)
    {
        var heights = new Dictionary<CallParamRow, double>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var height = 28d;
            if (CallParamsList.ContainerFromIndex(i) is FrameworkElement { ActualHeight: > 0 } container)
                height = container.ActualHeight;
            heights[rows[i]] = height;
        }
        return heights;
    }

    // Якорь прокрутки карточки — запоминаем offset и позицию
    // разворачиваемой строки в содержимом списка.
    // Собственное положение строки не зависит от её детей, поэтому после
    // перестройки проекции числовой offset сохраняется как был: строки выше
    // не двигаются, следующие строки завершают анимацию контр-сдвига ровно
    // в своих новых layout-позициях — без сдвига таблицы и без прыжка в конце.
    private (double Vertical, double Horizontal, double? RowY) CaptureCallParamsScrollAnchor(
        ScrollViewer? scrollViewer, List<CallParamRow> rows, CallParamRow toggledRow)
    {
        if (scrollViewer is null)
            return (0, 0, null);
        return (scrollViewer.VerticalOffset, scrollViewer.HorizontalOffset,
            CallParamContentY(scrollViewer, rows, toggledRow));
    }

    private void RestoreCallParamsScrollAnchor(
        ScrollViewer? scrollViewer, List<CallParamRow> rows,
        CallParamRow toggledRow, (double Vertical, double Horizontal, double? RowY) anchor)
    {
        if (scrollViewer is null || rows.Count == 0)
            return;
        scrollViewer.UpdateLayout();
        var afterY = CallParamContentY(scrollViewer, rows, toggledRow);
        var target = anchor.RowY is double beforeY && afterY is double currentY
            ? anchor.Vertical + currentY - beforeY
            : anchor.Vertical;
        if (Math.Abs(scrollViewer.VerticalOffset - target) > 0.5 ||
            Math.Abs(scrollViewer.HorizontalOffset - anchor.Horizontal) > 0.5)
            scrollViewer.ChangeView(anchor.Horizontal, target, null, disableAnimation: true);
    }

    private double? CallParamContentY(
        ScrollViewer? scrollViewer, List<CallParamRow> rows, CallParamRow row)
    {
        if (scrollViewer?.Content is not UIElement content)
            return null;
        var index = rows.IndexOf(row);
        if (index < 0)
            return null;
        if (CallParamsList.ContainerFromIndex(index) is FrameworkElement container)
        {
            try
            {
                return container.TransformToVisual(content)
                    .TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            }
            catch (Exception)
            {
                // Контейнер ещё не связан с деревом визуалов — сумма высот ниже.
            }
        }
        var heights = MeasureCallParamHeights(rows);
        var top = 0d;
        for (var i = 0; i < index; i++)
            top += heights.GetValueOrDefault(rows[i], 28d);
        return top;
    }

    private static async Task AnimateCallParamRowsAsync(
        IReadOnlyList<CallParamRow> rows,
        IReadOnlyDictionary<CallParamRow, double> startOffsets,
        IReadOnlyDictionary<CallParamRow, double> targetOffsets,
        HashSet<CallParamRow> added,
        HashSet<CallParamRow> removed,
        bool expanding,
        CancellationToken cancellationToken)
    {
        const int durationMs = 180;
        const int frameMs = 16;
        var startTicks = Environment.TickCount64;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var elapsed = Environment.TickCount64 - startTicks;
            var linear = Math.Min(1d, elapsed / (double)durationMs);
            var eased = 1 - Math.Pow(1 - linear, 3);
            foreach (var paramRow in rows)
            {
                var start = startOffsets[paramRow];
                var target = targetOffsets[paramRow];
                paramRow.AnimationOffsetY = start + (target - start) * eased;
                if (added.Contains(paramRow))
                    paramRow.AnimationOpacity = expanding ? eased : 1;
                else if (removed.Contains(paramRow))
                    paramRow.AnimationOpacity = expanding ? 1 : 1 - eased;
            }
            if (linear >= 1)
                break;
            await Task.Delay(frameMs, cancellationToken);
        }
    }

    private void UpdateTraceUiState(TraceLogRowViewModel? row = null)
    {
        if (TraceEmptyText is null || TraceThreadTabView is null ||
            CallCard is null || CallParamsList is null)
            return;
        row ??= _selectedTraceLogRow;
        var hasSnapshot = HasTraceSnapshot();
        // Во время записи список показывается сразу, даже пока строк нет:
        // иначе он появился бы только после деактивации.
        var showList = hasSnapshot || _customCapturing;
        // Пока идёт перестройка вида, область списка очищена под панель прогресса.
        // Списки остаются в раскладке (Opacity 0, без нажатий): дерево должно
        // загрузиться (Loaded) и получить размеры, иначе его не дождаться.
        var listsHidden = _traceViewBuildActive;
        TraceEmptyText.Visibility = !listsHidden && !showList ? Visibility.Visible : Visibility.Collapsed;
        TraceThreadTabView.Visibility = hasSnapshot && _traceView == TraceViewKind.Tree
            ? Visibility.Visible : Visibility.Collapsed;
        TraceThreadTabView.Opacity = listsHidden ? 0 : 1;
        TraceThreadTabView.IsHitTestVisible = !listsHidden;
        // Во время записи вкладки нельзя закрыть (трасса потока собирается).
        foreach (var thread in TraceThreads)
            thread.CanClose = !_customCapturing;
        foreach (var thread in _flatThreads)
            thread.CanClose = !_customCapturing;
        if (TraceFlatHost is not null)
        {
            TraceFlatHost.Visibility = showList && _traceView == TraceViewKind.Flat
                ? Visibility.Visible : Visibility.Collapsed;
            TraceFlatHost.Opacity = listsHidden ? 0 : 1;
            TraceFlatHost.IsHitTestVisible = !listsHidden;
        }
        CallCard.Visibility = hasSnapshot ? Visibility.Visible : Visibility.Collapsed;
        CallParamsList.Visibility = Visibility.Visible;
        // Новый выбранный вызов перестраивает строки карточки: анимацию
        // разворота старой проекции отменяем (finally приводит её в норму).
        _callParamAnimCts?.Cancel();
        if (hasSnapshot && row is not null)
        {
            var map = row.Owner is { } owner
                ? BuildTraceObjectMap(owner, owner.Rows.IndexOf(row))
                : null;
            _callParamEntry = row.Raw;
            _callParamObjectMap = map;
            _callParamRoots = BuildCallParamRows(row.Raw, map, _callParamShowBefore);
            RefreshCallParamsList();
        }
        else
        {
            _callParamEntry = null;
            _callParamObjectMap = null;
            _callParamRoots = [];
            CallParamsList.ItemsSource = Array.Empty<CallParamRow>();
        }
    }

    // ── Поиск по трассе (findbar по Ctrl+F) ─────────────────────────────────
    // Навигация без фильтрации списка: совпадения считаются по всем полям
    // строки — API, вызыватель, текст, значения параметров карточки, а для
    // числового запроса также HWND/HDC/возврат (открыватель сессии находится
    // по возвращённому HDC и сам попадает в результаты), цвет, часть/
    // состояние и прямоугольник. Enter — следующее, Shift+Enter — предыдущее.
    // Активный поток — по SelectedIndex в TraceThreads: надёжно независимо
    // от того, что именно возвращает SelectedItem у TabView (контейнер или
    // элемент данных). Остальные ветки — фолбэки.
    private TraceThreadLogViewModel? GetActiveTraceThread()
    {
        if (TraceThreadTabView is { } tabView)
        {
            if (tabView.SelectedIndex >= 0 && tabView.SelectedIndex < TraceThreads.Count)
                return TraceThreads[tabView.SelectedIndex];
            if (tabView.SelectedItem is TraceThreadLogViewModel selectedThread)
                return selectedThread;
        }
        // Фолбэк по последнему выбранному списку — напрямую по полю:
        // GetActiveTraceList() сам зовёт GetActiveTraceThread(), и при
        // отсутствии активной вкладки (SelectedIndex=-1, например после
        // закрытия последней вкладки потока) это была взаимная рекурсия
        // до переполнения стека. Владельца валидируем по TraceThreads:
        // презентер закрытого потока уже убран из хоста.
        if (_selectedTraceList is { } list &&
            TraceThreadForList(list) is { } owner &&
            TraceThreads.Contains(owner))
            return owner;
        return _selectedTraceLogRow?.Owner;
    }

    private ListView? GetActiveTraceList()
    {
        // Список активного потока постоянно в хосте (ThreadTabHost) —
        // достаточно найти его в визуальном дереве по владельцу-потоку.
        if (GetActiveTraceThread() is { } thread)
        {
            foreach (var candidate in FindTraceLists(thread))
                if (candidate.IsLoaded)
                    return candidate;
        }
        return _selectedTraceList;
    }

    // WASDK 2.1: у KeyRoutedEventArgs нет KeyModifiers — модификаторы
    // читаем из состояния клавиатуры текущего потока.
    private static bool IsVirtualKeyDown(VirtualKey key) =>
        (int)InputKeyboardSource.GetKeyStateForCurrentThread(key) != 0;

    // Фокус внутри списка снимка трассы (сам список или его строки)?
    // Чужие списки (окно слева) сюда не относятся: у них нет потока трассы.
    private bool IsTraceLogFocused()
    {
        var focused = Content is FrameworkElement content
            ? FocusManager.GetFocusedElement(content.XamlRoot) as DependencyObject
            : null;
        for (var current = focused; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is ListView list && TraceThreadForList(list) is not null)
                return true;
            if (current is TabView)
                break;
        }
        return false;
    }

    // Фокус внутри конкретного списка трассы (для возврата фокуса после тоггла).
    private bool IsFocusInsideList(ListView list)
    {
        var focused = Content is FrameworkElement content
            ? FocusManager.GetFocusedElement(content.XamlRoot) as DependencyObject
            : null;
        for (var current = focused; current is not null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, list))
                return true;
        return false;
    }

    private void SetTraceSearchBarVisible(bool visible)
    {
        TraceSearchBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible)
        {
            TraceSearchBox.Focus(FocusState.Programmatic);
            TraceSearchBox.SelectAll();
            // Открытие панели выбор в списке не трогает: переход к совпадениям —
            // только по вводу/Enter, иначе Ctrl+F возвращал выделение строки.
            if (!string.IsNullOrWhiteSpace(TraceSearchBox.Text))
                RebuildTraceSearchMatches(jumpToFirst: false);
        }
        else
        {
            ClearTraceSearchMatches();
            GetActiveTraceList()?.Focus(FocusState.Programmatic);
        }
    }

    private void TraceSearchBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
            return;
        e.Handled = true;
        GotoTraceSearchMatch(IsVirtualKeyDown(VirtualKey.LeftShift) || IsVirtualKeyDown(VirtualKey.RightShift) ? -1 : 1);
    }

    // Таймер как в поиске GlassSettings: ввод не пересчитывает совпадения на
    // каждое нажатие (полный пересчёт по всем строкам тяжёлый) — поиск
    // запускается после паузы, счётчик обновляется сразу по готовности.
    private void TraceSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        EnsureTraceSearchTimer();
        _traceSearchTimer!.Stop();
        ClearTraceSearchMatches();
        if (!string.IsNullOrWhiteSpace(TraceSearchBox.Text))
            _traceSearchTimer.Start();
    }

    private void EnsureTraceSearchTimer()
    {
        if (_traceSearchTimer is not null)
            return;
        _traceSearchTimer = DispatcherQueue.CreateTimer();
        _traceSearchTimer.Interval = TimeSpan.FromMilliseconds(1000);
        _traceSearchTimer.IsRepeating = false;
        _traceSearchTimer.Tick += TraceSearchTimer_OnTick;
    }

    private void TraceSearchTimer_OnTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        _traceSearchTimer?.Stop();
        RebuildTraceSearchMatches(jumpToFirst: true);
    }

    private void TraceSearchPrev_Click(object sender, RoutedEventArgs e) => GotoTraceSearchMatch(-1);

    private void TraceSearchNext_Click(object sender, RoutedEventArgs e) => GotoTraceSearchMatch(1);

    private void TraceSearchClose_Click(object sender, RoutedEventArgs e) => SetTraceSearchBarVisible(false);

    // ToggleMenuFlyoutItem: события Checked/Unchecked нет (WMC0011) —
    // только Click; к моменту Click элемент уже переключил IsChecked.
    private void TraceSearchMatchCase_Click(object sender, RoutedEventArgs e)
    {
        _traceSearchMatchCase = sender is ToggleMenuFlyoutItem { IsChecked: true };
        RebuildTraceSearchMatches(jumpToFirst: false);
    }

    private void TraceSearchWrap_Click(object sender, RoutedEventArgs e) =>
        _traceSearchWrap = sender is ToggleMenuFlyoutItem { IsChecked: true };

    private void ClearTraceSearchMatches()
    {
        // Поколение инвалидирует фоновый пересчёт, если он ещё идёт.
        _traceSearchGeneration++;
        _traceSearchMatches.Clear();
        _traceSearchIndex = -1;
        UpdateTraceSearchCounter();
    }

    // Совпадения считаем в фоне по снимку строк (BuildCallParamRows чист —
    // только форматирование строк), результат применяем на UI-потоке;
    // поколение отбрасывает устаревшие результаты при быстром вводе.
    private async void RebuildTraceSearchMatches(bool jumpToFirst)
    {
        var generation = ++_traceSearchGeneration;
        _traceSearchMatches.Clear();
        _traceSearchIndex = -1;
        UpdateTraceSearchCounter();
        var query = TraceSearchBox.Text.Trim();
        if (query.Length == 0 || GetActiveTraceThread() is not { } thread)
            return;
        var rows = thread.Rows.ToArray();
        var matchCase = _traceSearchMatchCase;
        var hasNumber = TryParseTraceSearchNumber(query, out var number);
        List<TraceLogRowViewModel> found;
        try
        {
            found = await Task.Run(() =>
            {
                var result = new List<TraceLogRowViewModel>();
                foreach (var row in rows)
                {
                    bool matches;
                    try { matches = TraceRowMatchesSearch(row, query, hasNumber, number, matchCase); }
                    catch { matches = false; }
                    if (matches)
                        result.Add(row);
                }
                return result;
            });
        }
        catch
        {
            return;
        }
        // Применение — строго на UI-потоке, независимо от контекста await.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (generation != _traceSearchGeneration)
                return;
            _traceSearchMatches.Clear();
            _traceSearchMatches.AddRange(found);
            UpdateTraceSearchCounter();
            if (jumpToFirst && _traceSearchMatches.Count > 0)
                GotoTraceSearchMatch(1);
        });
    }

    private void GotoTraceSearchMatch(int delta)
    {
        // Дебаунс ещё не отработал (текст введён, совпадений пока нет) —
        // запускаем поиск сейчас; переход выполнит завершение пересчёта.
        if (_traceSearchMatches.Count == 0 && !string.IsNullOrWhiteSpace(TraceSearchBox.Text))
        {
            _traceSearchTimer?.Stop();
            RebuildTraceSearchMatches(jumpToFirst: delta > 0);
            return;
        }
        if (_traceSearchMatches.Count == 0)
        {
            _traceSearchIndex = -1;
            UpdateTraceSearchCounter();
            return;
        }
        var count = _traceSearchMatches.Count;
        var nextIndex = _traceSearchIndex + delta;
        if (nextIndex < 0 || nextIndex >= count)
        {
            if (!_traceSearchWrap)
            {
                UpdateTraceSearchCounter();
                return;
            }
            nextIndex = ((nextIndex % count) + count) % count;
        }
        _traceSearchIndex = nextIndex;
        if (GetActiveTraceList() is { } list)
            RevealTraceLogRow(list, _traceSearchMatches[_traceSearchIndex]);
        UpdateTraceSearchCounter();
    }

    private void UpdateTraceSearchCounter()
    {
        if (TraceSearchCountText is null)
            return;
        TraceSearchCountText.Text = _traceSearchMatches.Count == 0
            ? (string.IsNullOrWhiteSpace(TraceSearchBox.Text) ? "" : "0 / 0")
            : $"{Math.Max(_traceSearchIndex + 1, 0)} / {_traceSearchMatches.Count}";
    }

    // Смещение строки в контенте по модели: индекс среди видимых строк
    // * высота строки. Работает и для строк вне вьюпорта, контейнеры
    // которых виртуализация ещё не создала.
    private static double? VisibleRowTop(TraceThreadLogViewModel thread, TraceLogRowViewModel target)
    {
        var index = thread.VisibleRows.IndexOf(target);
        return index >= 0 ? index * TraceLogRowViewModel.RowHeight : null;
    }

    private void RevealTraceLogRow(ListView list, TraceLogRowViewModel row)
    {
        var thread = row.Owner ?? TraceThreadForList(list);
        if (thread is null)
            return;
        // Предков раскрываем пакетно одним уведомлением, затем выбираем
        // строку; ScrollIntoView реализует её контейнер виртуализацией.
        TraceVisibleRows.ExpandAncestors(thread, row);
        // WASDK 2.1: у UIElement нет BringIntoView. Видимость строки считаем
        // до смены выделения: если строка уже во вьюпорте — только перемещаем
        // выделение, список не трогаем; если вне — после выделения доводим
        // строку к середине списка (насколько позволяет запас прокрутки).
        DispatcherQueue.TryEnqueue(() =>
        {
            list.UpdateLayout();
            var scroll = FindDescendant<ScrollViewer>(list);
            // Смещение строки: по реализованному контейнеру, если он есть;
            // иначе по модели видимых строк. После первой прокрутки к
            // далёким совпадениям контейнеры ещё не реализованы
            // виртуализацией — без модельного смещения прокручивать некуда
            // и дальнейшие переходы к скрытым строкам молча не срабатывали.
            double? rowTop = null;
            if (scroll is not null &&
                list.ContainerFromItem(row) is FrameworkElement container)
                rowTop = TraceListContentOffset(container, scroll);
            rowTop ??= VisibleRowTop(thread, row);
            var wasVisible = scroll is not null && rowTop is { } top &&
                             top >= scroll.VerticalOffset &&
                             top + TraceLogRowViewModel.RowHeight <= scroll.VerticalOffset + scroll.ViewportHeight;
            list.SelectedItem = row;
            if (!wasVisible)
            {
                // Сначала доводим список к модельному смещению (контейнер
                // строки при этом реализуется), затем проход ниже уточняет
                // центровку по фактическому контейнеру.
                if (scroll is not null && rowTop is { } estimate && scroll.ViewportHeight > 0)
                {
                    var estimateMax = Math.Max(0, scroll.ExtentHeight - scroll.ViewportHeight);
                    var estimateTarget = Math.Clamp(
                        estimate + TraceLogRowViewModel.RowHeight / 2 - scroll.ViewportHeight / 2,
                        0, estimateMax);
                    scroll.ChangeView(null, estimateTarget, null, true);
                }
                // Строка была вне экрана (или её контейнер ещё не реализован
                // виртуализацией): выделение заставит список её показать —
                // следующим проходом доводим строку к середине списка.
                DispatcherQueue.TryEnqueue(() =>
                {
                    list.UpdateLayout();
                    if (list.ContainerFromItem(row) is FrameworkElement centeredContainer &&
                        FindDescendant<ScrollViewer>(list) is { } centeredScroll &&
                        TraceListContentOffset(centeredContainer, centeredScroll) is { } centeredTop)
                    {
                        var centeredHeight = centeredContainer.ActualHeight > 0
                            ? centeredContainer.ActualHeight : TraceLogRowViewModel.RowHeight;
                        var viewportHeight = centeredScroll.ViewportHeight;
                        if (viewportHeight > 0)
                        {
                            var maxOffset = Math.Max(0, centeredScroll.ExtentHeight - viewportHeight);
                            var target = Math.Clamp(centeredTop + centeredHeight / 2 - viewportHeight / 2, 0, maxOffset);
                            centeredScroll.ChangeView(null, target, null, true);
                        }
                    }
                });
            }
        });
    }

    // Числовой запрос (десятичный или 0x-hex) дополнительно сверяется с
    // числовыми полями записи: HWND, HDC, возвратом вызова (HDC у
    // открывателей сессий), цветом, частью/состоянием, прямоугольником.
    private static bool TryParseTraceSearchNumber(string query, out ulong number)
    {
        var text = query.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return ulong.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out number);
        return ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
    }

    private static bool TraceRowMatchesSearch(TraceLogRowViewModel row, string query, bool hasNumber, ulong number, bool matchCase)
    {
        var entry = row.Raw;
        if (hasNumber)
        {
            bool EqI(long value) => number <= (ulong)long.MaxValue && (long)number == value;
            if ((ulong)entry.Hwnd == number || (ulong)entry.Hdc == number ||
                (ulong)entry.ReturnValue == number || (ulong)entry.Color == number ||
                EqI(entry.Part) || EqI(entry.State) ||
                EqI(entry.Left) || EqI(entry.Top) || EqI(entry.Right) || EqI(entry.Bottom))
                return true;
        }
        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return (!string.IsNullOrEmpty(entry.Api) && entry.Api.Contains(query, comparison)) ||
               (!string.IsNullOrEmpty(entry.Caller) && entry.Caller.Contains(query, comparison)) ||
               (!string.IsNullOrEmpty(entry.Text) && entry.Text.Contains(query, comparison)) ||
               (!string.IsNullOrEmpty(row.ApiText) && row.ApiText.Contains(query, comparison)) ||
               (!string.IsNullOrEmpty(row.Module) && row.Module.Contains(query, comparison)) ||
               // Подпись «было» в поиск не входит: это не значение аргумента.
               BuildCallParamRows(entry).Any(param =>
                   param.Name.Contains(query, comparison) ||
                   param.Value.Contains(query, comparison));
    }

    // ── Копирование из списка трассы ────────────────────────────────────────
    // Меню по ячейке: колонка — по позиции курсора в строке (№/время/модуль/
    // API), строка целиком — все колонки через табуляцию.
    private void TraceList_ContextRequested(object sender, ContextRequestedEventArgs e)
    {
        if (sender is not ListView list ||
            e.OriginalSource is not DependencyObject source ||
            FindAncestor<ListViewItem>(source) is not { } item ||
            FindTraceLogRow(source) is not { } row)
            return;
        list.SelectedItem = row;
        var cell = TraceLogCellValue(row, e.TryGetPosition(item, out var position) ? position.X : 0);
        ShowTraceRowMenu(item, e, cell,
            $"{row.Number.ToString(CultureInfo.InvariantCulture)}\t{row.TimeText}\t{row.Module}\t{row.ApiText}",
            list, TraceThreadForList(list));
    }

    // Общее меню строки трассы (дерево и плоский список): копирование ячейки и строки, экспорт.
    // У дерева добавляются пакетные операции над узлами; состояния узлов при
    // переключении видов сохраняются сами: смена вида дерево ↔ список дерево
    // не пересобирает (пересборка — только при новой версии трассы).
    private void ShowTraceRowMenu(FrameworkElement item, ContextRequestedEventArgs e, string cell, string rowText,
        ListView? treeList = null, TraceThreadLogViewModel? treeThread = null)
    {
        var cellItem = new MenuFlyoutItem { Text = "Копировать ячейку" };
        cellItem.Click += (_, _) => CopyTextToClipboard(cell);
        var rowItem = new MenuFlyoutItem { Text = "Копировать строку" };
        rowItem.Click += (_, _) => CopyTextToClipboard(rowText);
        var exportItem = new MenuFlyoutItem { Text = "Экспортировать в файл" };
        exportItem.Click += async (_, _) => await ExportTraceToFileAsync();
        var flyout = new MenuFlyout();
        flyout.Items.Add(cellItem);
        flyout.Items.Add(rowItem);
        flyout.Items.Add(exportItem);
        if (treeList is not null && treeThread is not null)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var expandItem = new MenuFlyoutItem { Text = "Развернуть всё" };
            expandItem.Click += (_, _) => SetAllTraceNodesExpanded(treeList, treeThread, true);
            var collapseItem = new MenuFlyoutItem { Text = "Свернуть всё" };
            collapseItem.Click += (_, _) => SetAllTraceNodesExpanded(treeList, treeThread, false);
            flyout.Items.Add(expandItem);
            flyout.Items.Add(collapseItem);
        }
        if (e.TryGetPosition(item, out var showPosition))
            flyout.ShowAt(item, showPosition);
        else
            flyout.ShowAt(item);
        e.Handled = true;
    }

    // Пакетное сворачивание/разворачивание всего дерева потока: флаги модели
    // по всем строкам + одна пересборка видимой проекции (Reset). Выбор,
    // скрытый операцией, переносится на первую видимую строку.
    // Высота строки дерева фиксирована стилем контейнера и шаблоном (Height=28):
    // якорь позиции при свернуть/развернуть всё считается через индекс.
    private const double TraceLogRowHeight = 28;

    private void SetAllTraceNodesExpanded(ListView list, TraceThreadLogViewModel thread, bool expanded)
    {
        var selectedBefore = list.SelectedItem as TraceLogRowViewModel;
        var scroll = FindDescendant<ScrollViewer>(list);
        var verticalBefore = scroll?.VerticalOffset ?? 0;
        var horizontalBefore = scroll?.HorizontalOffset ?? 0;
        var restoreFocus = IsFocusInsideList(list);
        // Якорь: выбранная строка должна остаться на тех же координатах
        // вьюпорта (позиция относительно самого скроллера, не контента).
        double anchorY = -1;
        if (selectedBefore is not null && scroll is not null &&
            list.ContainerFromItem(selectedBefore) is ListViewItem anchorContainer)
            anchorY = anchorContainer.TransformToVisual(scroll)
                .TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
        try
        {
            foreach (var row in thread.Rows)
            {
                if (row.Node.Expanded == expanded)
                    continue;
                row.Node.Expanded = expanded;
                row.NotifyExpansionChanged();
            }
            TraceVisibleRows.Rebuild(thread);
            UpdateTraceRowStripes(thread, thread.VisibleRows);
            // Якорь после операции: сама строка, если видима, иначе ближайший
            // видимый предок (при сворачивании всё — корень). Выделение едет
            // на якорь, а не на первую строку.
            var anchor = selectedBefore;
            while (anchor is not null && thread.VisibleRows.IndexOf(anchor) < 0)
                anchor = anchor.Parent;
            if (anchor is not null)
                list.SelectedItem = anchor;
            else if (thread.VisibleRows.Count > 0)
                list.SelectedItem = thread.VisibleRows[0];
            if (scroll is not null && anchor is not null && anchorY >= 0)
            {
                list.UpdateLayout();
                var target = thread.VisibleRows.IndexOf(anchor) * TraceLogRowHeight - anchorY;
                var clamped = Math.Clamp(target, 0, Math.Max(0, scroll.ScrollableHeight));
                scroll.ChangeView(horizontalBefore, clamped, null, disableAnimation: true);
            }
            else
            {
                if (scroll is not null &&
                    (Math.Abs(scroll.VerticalOffset - verticalBefore) > 0.5 ||
                     Math.Abs(scroll.HorizontalOffset - horizontalBefore) > 0.5))
                    scroll.ChangeView(horizontalBefore, verticalBefore, null, disableAnimation: true);
                if (list.SelectedItem is TraceLogRowViewModel selected)
                    list.ScrollIntoView(selected);
            }
            if (restoreFocus)
            {
                list.UpdateLayout();
                if (list.SelectedItem is TraceLogRowViewModel focusRow &&
                    list.ContainerFromItem(focusRow) is Control focusedContainer)
                    focusedContainer.Focus(FocusState.Programmatic);
                else
                    list.Focus(FocusState.Programmatic);
            }
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.SetAllTraceNodesExpanded", ex);
        }
    }

    // Экспорт: исходный JSON каждого потока, независимо от вида (список / дерево).
    // Один диалог сохранения задаёт папку и имя; для каждого потока к имени
    // добавляется суффикс -t<threadId>. Записи берутся из общей трассы в порядке
    // поступления, поэтому дерево для экспорта не нужно.
    private async Task ExportTraceToFileAsync()
    {
        if (!HasTraceSnapshot() || _traceTotal == 0)
            return;
        var groups = _threadTraces
            .Select(trace => (ThreadId: trace.ThreadId, Entries: trace.Entries))
            .ToList();
        try
        {
            // Диалог сохранения — классический Win32: WinRT FileSavePicker
            // в unpackaged-сборке падал с пустым сообщением исключения
            // до открытия диалога (LogViewer-9), GetSaveFileNameW — нет.
            IntPtr owner;
            try
            {
                owner = WinRT.Interop.WindowNative.GetWindowHandle(this);
            }
            catch
            {
                owner = IntPtr.Zero;
            }
            if (!NativeMethods.TryGetSaveFileName(owner, "Экспорт трассы",
                    $"glass-trace-{_currentTraceTargetPid}-{DateTime.Now:yyyyMMdd-HHmmss}.json",
                    "JSON trace (*.json)\0*.json\0All files (*.*)\0*.*\0\0", "json",
                    out var path, out var extendedError))
            {
                if (extendedError != 0)
                    StudioLog.Warn($"trace export dialog failed: extendedError={extendedError}");
                return;
            }
            var folder = Path.GetDirectoryName(path) ?? string.Empty;
            var stem = Path.GetFileNameWithoutExtension(path);
            var written = new List<string>();
            foreach (var group in groups)
            {
                var json = TraceJsonExporter.SerializeRaw(
                    group.Entries, group.ThreadId,
                    _currentTraceTargetPid, _currentTraceTargetHwnd, _currentTraceTargetClass);
                var target = Path.Combine(folder, $"{stem}-t{group.ThreadId}.json");
                await Task.Run(() => File.WriteAllText(target, json, new System.Text.UTF8Encoding(false)));
                written.Add(target);
            }
        }
        catch (Exception ex)
        {
            StudioLog.Warn($"trace export failed: {ex.GetType().Name} (0x{ex.HResult:X8}): {ex}");
        }
    }

    private static TraceLogRowViewModel? FindTraceLogRow(DependencyObject? node)
    {
        // Шаблон списка типизирован строкой: контейнер несёт её напрямую.
        if (node is ListViewItem { Content: TraceLogRowViewModel direct })
            return direct;
        for (var current = node; current is not null && current is not ListViewItem;
             current = VisualTreeHelper.GetParent(current))
            if (current is FrameworkElement { DataContext: TraceLogRowViewModel row })
                return row;
        return null;
    }

    private static string TraceLogCellValue(TraceLogRowViewModel row, double x)
    {
        var numberWidth = TraceLogColumnPixels(row.NumberWidth);
        if (x < numberWidth)
            return row.Number.ToString(CultureInfo.InvariantCulture);
        var timeEnd = numberWidth + 6 + TraceLogColumnPixels(row.TimeWidth);
        if (x < timeEnd)
            return row.TimeText;
        var moduleEnd = timeEnd + 6 + TraceLogColumnPixels(row.ModuleWidth);
        return x < moduleEnd + 6 ? row.Module : row.ApiText;
    }

    private static void CopyTextToClipboard(string text)
    {
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
    }

    private void TraceList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not ListView list || e.Key is not (VirtualKey.Left or VirtualKey.Right) ||
            list.SelectedItem is not TraceLogRowViewModel row)
            return;
        // У ListView нет штатной навигации по дереву (как была у TreeView):
        // Left/Right и переключают узел, и ходят к родителю/первому ребёнку.
        try
        {
            if (e.Key == VirtualKey.Right)
            {
                if (row.ShowExpander && !row.Node.Expanded)
                {
                    e.Handled = true;
                    ToggleTraceListNode(list, row);
                }
                else if (row.Node.Expanded && row.Children.Count > 0)
                {
                    e.Handled = true;
                    SelectTraceListRow(list, row.Children[0]);
                }
            }
            else if (row.Node.Expanded && row.ShowExpander)
            {
                e.Handled = true;
                ToggleTraceListNode(list, row);
            }
            else if (row.Parent is not null)
            {
                e.Handled = true;
                SelectTraceListRow(list, row.Parent);
            }
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.TraceList_KeyDown", ex);
        }
    }

    // Выделение строки из навигации: цель всегда видима (родитель раскрыт
    // по построению, первый ребёнок — раскрытием), доводим только вьюпорт.
    private static void SelectTraceListRow(ListView list, TraceLogRowViewModel row)
    {
        list.SelectedItem = row;
        list.ScrollIntoView(row);
    }

    private void TraceList_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ListView list)
            return;
        if (ReferenceEquals(_selectedTraceList, list))
            SetSelectedTraceLogRow(null, null);
        foreach (var pair in _traceLogScrollOwners.Where(pair => ReferenceEquals(pair.Value, list)).ToList())
        {
            pair.Key.ViewChanged -= TraceLogScroll_ViewChanged;
            _traceLogScrollOwners.Remove(pair.Key);
        }
    }

    private void EnsureTraceLogScrollSync(ListView list)
    {
        var scroll = FindDescendant<ScrollViewer>(list);
        if (scroll is null)
            return;
        if (_traceLogScrollOwners.TryGetValue(scroll, out var oldList) &&
            !ReferenceEquals(oldList, list))
        {
            scroll.ViewChanged -= TraceLogScroll_ViewChanged;
            _traceLogScrollOwners.Remove(scroll);
        }
        if (!_traceLogScrollOwners.ContainsKey(scroll))
        {
            _traceLogScrollOwners.Add(scroll, list);
            scroll.ViewChanged += TraceLogScroll_ViewChanged;
        }
        SyncTraceLogHeaderScroll(list, scroll);
    }

    private void SyncTraceLogHeaderScroll(ListView list, ScrollViewer? scroll = null)
    {
        scroll ??= FindDescendant<ScrollViewer>(list);
        var header = FindTraceLogHeaderScroll(list);
        if (scroll is null || header is null)
            return;
        // Никакого синхронного UpdateLayout: метод зовётся из ViewChanged
        // скролла списка, то есть вокруг прохода раскладки. Принудительный
        // вложенный проход оттуда ломал нативное измерение (E_FAIL из
        // MeasureOverride хоста вкладок). ChangeView без этого работает:
        // шапка раскладывается обычным ближайшим тиком. ChangeView тоже не
        // синхронно: метод зовётся из ViewChanged во время манипуляции
        // скроллом списка; синхронное движение второго скроллера оттуда —
        // реентрантность нативной прокрутки. Ставим на Low-приоритет и читаем
        // смещение к моменту исполнения (актуальное).
        DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () =>
            {
                if (!scroll.IsLoaded || !header.IsLoaded)
                    return;
                var horizontalOffset = Math.Max(0, scroll.HorizontalOffset);
                if (Math.Abs(header.HorizontalOffset - horizontalOffset) > 0.5)
                {
                    header.ChangeView(horizontalOffset, null, null, disableAnimation: true);
                }
            });
    }

    private void TraceLogScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (sender is ScrollViewer scroll &&
            _traceLogScrollOwners.TryGetValue(scroll, out var list))
            SyncTraceLogHeaderScroll(list, scroll);
    }

    private void ClearTraceThreads()
    {
        SetSelectedTraceLogRow(null, null);
        foreach (var scroll in _traceLogScrollOwners.Keys.ToList())
            scroll.ViewChanged -= TraceLogScroll_ViewChanged;
        _traceLogScrollOwners.Clear();
        TraceThreads.Clear();
        // Трассы потоков не трогаем: очистка вкладок не удаляет записи (см. ClearTraceSession).
        _treeBuiltVersion = -1;
        _flatBuiltVersion = -1;
        ClearFlatThreads();
        UpdateTraceUiState();
        UpdateCustomStatus();
    }

    private void TraceLogExpander_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not TraceLogNode node ||
            node.ViewRow is not { } row || row.Owner is null)
            return;
        var list = FindAncestor<ListView>(button);
        if (list is null)
            return;
        try
        {
            ToggleTraceListNode(list, row);
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.TraceLogExpander_Click", ex);
        }
    }

    // Синхронный тоггл без анимации (NoTraceRowAnimation — фундамент шага 2):
    // чистый план → одно изменение модели и списка → восстановление
    // прокрутки/выбора/фокуса. Аниматор (шаг 5) встанет между планом и
    // применением, точки крепления — AnimationOffsetY/AnimationOpacity строк.
    private void ToggleTraceListNode(ListView list, TraceLogRowViewModel row)
    {
        var thread = row.Owner ?? TraceThreadForList(list);
        if (thread is null)
            return;
        if (!TraceVisibleRows.TryPlanToggle(thread, row, !row.Node.Expanded, out var plan))
            return;
        var scroll = FindDescendant<ScrollViewer>(list);
        var verticalBefore = scroll?.VerticalOffset ?? 0;
        var horizontalBefore = scroll?.HorizontalOffset ?? 0;
        var restoreFocus = IsFocusInsideList(list);
        // Сворачивание прячет непрерывный диапазон за строкой: бывшее выделение
        // внутри него переносим на сам свёрнутый узел (замер шага 0: индекс
        // и офсет переживают Reset численно, но указывают уже на другую строку).
        var selectedHidden = !plan.Expand && plan.RemoveCount > 0 && _selectedTraceLogRow is { } selected &&
            thread.VisibleRows.IndexOf(selected) is int selectedIndex &&
            selectedIndex > plan.Index && selectedIndex <= plan.Index + plan.RemoveCount;
        try
        {
            TraceVisibleRows.ApplyToggle(thread, in plan);
            UpdateTraceRowStripes(thread, thread.VisibleRows, plan.Index + 1);
            if (selectedHidden)
                list.SelectedItem = plan.Row;
            if (scroll is not null &&
                (Math.Abs(scroll.VerticalOffset - verticalBefore) > 0.5 ||
                 Math.Abs(scroll.HorizontalOffset - horizontalBefore) > 0.5))
                scroll.ChangeView(horizontalBefore, verticalBefore, null, disableAnimation: true);
            if (restoreFocus)
            {
                list.UpdateLayout();
                if (list.ContainerFromItem(plan.Row) is Control focusedContainer)
                    focusedContainer.Focus(FocusState.Programmatic);
                else
                    list.Focus(FocusState.Programmatic);
            }
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.ToggleTraceListNode", ex);
        }
    }

    private static bool TraceLogAnimationsEnabled()
    {
        try
        {
            return new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        }
        catch
        {
            return true;
        }
    }

    private static double? TraceListContentOffset(FrameworkElement element, ScrollViewer scroll)
    {
        if (scroll.Content is not UIElement content)
            return null;
        try
        {
            return element.TransformToVisual(content)
                .TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void TraceList_SelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        var row = (sender as ListView)?.SelectedItem as TraceLogRowViewModel;
        SetSelectedTraceLogRow(sender as ListView, row);
        if (row is not null)
            UpdateTraceUiState(row);
    }

    // Native Tick64 is uptime. Convert it with the same wall-clock/uptime
    // anchor used for the whole projection instead of subtracting uptime from
    // an epoch timestamp.
    private static string FormatTraceLogTime(long tick64, TraceLogTimeAnchor anchor)
    {
        if (tick64 <= 0)
            return "—";
        return anchor.ToUtc(tick64)
            .ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
    }

    // Handles from a 32-bit target arrive sign-extended to 64 bits
    // (for example 0xFFFFFFFF96012F1F); show the low 32 bits instead.
    private static string FormatTraceHandle(long value)
    {
        var bits = unchecked((ulong)value);
        if (bits >> 32 == 0xFFFFFFFFUL)
            bits &= 0xFFFFFFFFUL;
        return $"0x{bits:X}";
    }

    // Имя без префикса модуля («BeginPaint», не «user32!BeginPaint») и
    // параметры позиционно, как в API Monitor: handle — hex, остальные —
    // десятичные числа (цвет — десятичный, как 16777215 для белого).
    // Первый токен — handle-аргумент, который запись действительно несёт:
    // HWND для оконных API, HDC для DC-вызовов (RecordForDc в обоих
    // продюсерах), оба — для ReleaseDC. Для DC-less API (CreateRectRgn,
    // GetSysColorBrush, ...) поля Hwnd/Hdc — назначенные продюсером
    // владелец/контекст сессии, а не аргументы вызова, и не выводятся:
    // раньше там всегда печатался HWND окна, из-за чего внутренние вызовы
    // сессии выглядели как использующие HWND вместо своего HDC.
    // Текст одной строкой для списка и карточки: управляющие символы —
    // литеральными экранами, чтобы строка не разрывалась при переносе.
    // Текст в строке дерева не должен содержать обязательных разрывов:
    // у ExtTextOutW с ETO_GLYPH_INDEX в записи лежат WORD-индексы глифов,
    // и значения VT/FF/NEL/LS/PS там встречаются как «символы» — DWrite
    // рвёт строку на них посредине текста. Такие символы заменяем пробелами
    // (\r\n\t выше экранируются литерально и разрывов не дают).
    private static string EscapeTraceText(string text) =>
        text.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t")
            .Replace('\v', ' ').Replace('\f', ' ')
            .Replace("\u0085", " ").Replace("\u2028", " ").Replace("\u2029", " ");

    // Деление строки вызова на части для подсветки текста: префикс до
    // кавычки, сам текст в кавычках (оранжевым, как в API Monitor) и хвост.
    private static (string Prefix, string Body, string Suffix) SplitTraceLogApiText(
        TraceRawEntry entry, string full)
    {
        if (string.IsNullOrEmpty(entry.Text))
            return (full, "", "");
        var quoted = $"\"{EscapeTraceText(entry.Text)}\"";
        var index = full.IndexOf(quoted, StringComparison.Ordinal);
        return index < 0
            ? (full, "", "")
            : (full[..index], quoted, full[(index + quoted.Length)..]);
    }

    private static string FormatTraceLogApi(TraceRawEntry entry)
    {
        var name = entry.Api;
        var bang = name.IndexOf('!');
        if (bang >= 0)
            name = name[(bang + 1)..];
        if (name == "SelectObject")
        {
            var objectParts = new List<string>();
            if (entry.Hdc != 0)
                objectParts.Add(FormatTraceHandle(entry.Hdc));
            objectParts.Add($"0x{unchecked((uint)entry.Part):X}");
            return $"{name} ({string.Join(", ", objectParts)})";
        }
        if (name is "DeleteObject" or "GetObjectType")
            return $"{name} (0x{unchecked((uint)entry.Part):X})";

        var parts = new List<string>();
        // Текстовые theme-API кладут текст в строку раньше общего хвоста:
        // иначе он добавился бы вторым, уже после part/state.
        var textAddedAbove = false;
        switch (name)
        {
            case "BeginPaint" or "EndPaint" or "GetDC" or "GetDCEx" or
                 "AnimateWindow" or "SetClassLongPtrW" or
                 "DwmSetWindowAttribute" or "SetWindowCompositionAttribute" or
                 "DwmExtendFrameIntoClientArea" or "DwmEnableBlurBehindWindow":
                if (entry.Hwnd != 0)
                    parts.Add(FormatTraceHandle(entry.Hwnd));
                break;
            case "ReleaseDC":
                if (entry.Hwnd != 0)
                    parts.Add(FormatTraceHandle(entry.Hwnd));
                if (entry.Hdc != 0)
                    parts.Add(FormatTraceHandle(entry.Hdc));
                break;
            case "CreateCompatibleDC" or "DeleteDC" or
                 "DrawTextW" or "DrawTextA" or "DrawTextExW" or "DrawTextExA" or
                 "ExtTextOutW" or "ExtTextOutA" or "TextOutW" or "TextOutA" or
                 "TabbedTextOutW" or "TabbedTextOutA" or
                 "DrawTextWithGlow" or "PaintBackground" or
                 "BitBlt" or "PatBlt" or "FillRect" or "Rectangle" or
                 "StretchBlt" or "SetBkColor" or "SetDCBrushColor" or
                 "SetDIBits" or "AlphaBlend" or "TransparentBlt" or
                 "StretchDIBits" or "DrawFrameControl" or "DrawEdge" or
                 "DrawIconEx" or "GradientFill" or "GdiDrawStream" or
                 "CreateCompatibleBitmap" or
                 "GetClipRgn" or "SelectClipRgn" or "ExtSelectClipRgn" or
                 "IntersectClipRect" or "ExcludeClipRect" or "GetRandomRgn" or
                 "GetLayout" or "GetBoundsRect" or "SetBoundsRect" or
                 "SetBkMode" or "SetTextColor" or "GetTextMetricsW" or
                 "MoveToEx" or "SetTextAlign" or "GetDeviceCaps" or
                 "BeginBufferedPaint":
                // CreateCompatibleDC stores the returned memory DC here (the
                // source-DC argument is not recorded).
                if (entry.Hdc != 0)
                    parts.Add(FormatTraceHandle(entry.Hdc));
                break;
            case "GetThemeColor":
                // Аргументы позиционные и показываются всегда, включая 0:
                // hTheme (класс — в развороте карточки), iPartId, iStateId,
                // iPropId (слот arg0, формат v6) и pColor — цвет после вызова,
                // а если вызов его не записал, то значение «до».
                if (entry.ObjectHandle != 0)
                    parts.Add(FormatTraceHandle(unchecked((long)entry.ObjectHandle)));
                parts.Add(entry.Part.ToString(CultureInfo.InvariantCulture));
                parts.Add(entry.State.ToString(CultureInfo.InvariantCulture));
                if (entry.HasArg0)
                    parts.Add(entry.Arg0.ToString(CultureInfo.InvariantCulture));
                if (entry.Color != 0 || entry.HasPre0)
                    parts.Add($"0x{(entry.Color != 0 ? entry.Color : unchecked((uint)entry.Pre0)):X}");
                break;
            case "DrawThemeBackground" or "DrawThemeBackgroundEx":
                // Тема: часть/состояние позиционные и показываются всегда, включая
                // 0 (свойство уровня класса), в порядке сигнатуры — после хэндла
                // темы и hdc, до ректы.
                if (entry.ObjectHandle != 0)
                    parts.Add(FormatTraceHandle(unchecked((long)entry.ObjectHandle)));
                if (entry.Hdc != 0)
                    parts.Add(FormatTraceHandle(entry.Hdc));
                parts.Add(entry.Part.ToString(CultureInfo.InvariantCulture));
                parts.Add(entry.State.ToString(CultureInfo.InvariantCulture));
                break;
            case "DrawThemeText" or "DrawThemeTextEx":
                if (entry.ObjectHandle != 0)
                    parts.Add(FormatTraceHandle(unchecked((long)entry.ObjectHandle)));
                if (entry.Hdc != 0)
                    parts.Add(FormatTraceHandle(entry.Hdc));
                if (!string.IsNullOrEmpty(entry.Text))
                {
                    parts.Add($"\"{EscapeTraceText(entry.Text)}\"");
                    textAddedAbove = true;
                }
                parts.Add(entry.Part.ToString(CultureInfo.InvariantCulture));
                parts.Add(entry.State.ToString(CultureInfo.InvariantCulture));
                break;
            case "CreateRectRgn" or "OffsetRgn" or "CreateSolidBrush" or
                 "GetSysColor" or "GetSysColorBrush" or "GetStockObject" or
                 "GdiFlush" or "GetObjectW" or
                 "EndBufferedPaint" or "BufferedPaintClear" or
                 "BufferedPaintSetAlpha" or "SetSystemVisualStyle":
                break;
            default:
                if (entry.Hwnd != 0)
                    parts.Add(FormatTraceHandle(entry.Hwnd));
                break;
        }
        if (!textAddedAbove && !string.IsNullOrEmpty(entry.Text))
            parts.Add($"\"{EscapeTraceText(entry.Text)}\"");
        // Список показывает переменные вызова: указатель на RECT вместо
        // развёрнутых координат (значения — в развороте карточки); у FillRect
        // вместо цвета кисти — сам хэндл кисти. Координаты остаются для
        // API со скалярными координатами (BitBlt, Rectangle и т.п.).
        if (entry.RectPointer != 0)
            parts.Add(FormatTraceHandle(unchecked((long)entry.RectPointer)));
        else if (name != "SelectObject" && (entry.Left != 0 || entry.Top != 0 || entry.Right != 0 || entry.Bottom != 0))
        {
            parts.Add(entry.Left.ToString(CultureInfo.InvariantCulture));
            parts.Add(entry.Top.ToString(CultureInfo.InvariantCulture));
            parts.Add(entry.Right.ToString(CultureInfo.InvariantCulture));
            parts.Add(entry.Bottom.ToString(CultureInfo.InvariantCulture));
        }
        if (name is "BitBlt" or "PatBlt" or "StretchBlt")
        {
            // rop продюсеры пишут в Part: в списке — само значение (имя ROP
            // живёт на развороте строки rop в карточке).
            parts.Add($"0x{unchecked((uint)entry.Part):X}");
        }
        else if (name == "FillRect" && entry.ObjectHandle != 0)
            parts.Add(FormatTraceHandle(unchecked((long)entry.ObjectHandle)));
        else if ((entry.Color != 0 || name is "SetBkColor" or "SetTextColor" or "SetDCBrushColor") &&
                 name != "GetThemeColor")
            // COLORREF — в hex-представлении, как принято.
            parts.Add($"0x{entry.Color:X}");
        // GetThemeColor/BeginPaint кладут в Part/State свои позиционные
        // аргументы и уже добавили их выше: второй раз они не выводятся.
        // Theme-API кладут part/state в строку выше (позиционно, даже при 0), и
        // BeginPaint пакует в State свои флаги — второй раз они не выводятся.
        if ((entry.Part != 0 || entry.State != 0) &&
            name is not ("BitBlt" or "PatBlt" or "StretchBlt" or "BeginPaint" or "GetThemeColor" or
                         "DrawThemeBackground" or "DrawThemeBackgroundEx" or
                         "DrawThemeText" or "DrawThemeTextEx"))
        {
            // Список трассы несёт только числа: имена констант (COLOR_*,
            // OBJ_*, TRANSPARENT, ...) показываются разворотом строки в
            // карточке, а не подменяют значение здесь.
            parts.Add(entry.Part.ToString(CultureInfo.InvariantCulture));
            parts.Add(entry.State.ToString(CultureInfo.InvariantCulture));
        }
        return parts.Count == 0 ? name : $"{name} ({string.Join(", ", parts)})";
    }

    // Двойной клик по вызову — та же таблица параметров, что в карточке
    // «Параметры API», в диалоге «Выбранный вызов» (патч-конструктор
    // открывается из верхнего списка трассы, а не из снимка трассы).

    // ── Имена констант для кода возврата ────────────────────────────────────
    // Win32 возвращает не «число», а перечисление: BOOL, HRESULT, тип региона,
    // OBJ_*, TA_*, DCB_*. В списке трассы и в таблице значение остаётся числом;
    // имя приходит строкой разворота вместе с видом константы («HRESULT
    // E_PROP_ID_UNSUPPORTED»). Неизвестное значение разворота не получает —
    // догадок карточка не делает.
    private static (string Kind, string Name)? ReturnConstant(string apiName, long value) => apiName switch
    {
        // uxtheme, DWM и buffered paint возвращают HRESULT.
        "DrawThemeBackground" or "DrawThemeBackgroundEx" or
        "DrawThemeText" or "DrawThemeTextEx" or "GetThemeColor" or
        "SetSystemVisualStyle" or "GdiDrawStream" or "PaintBackground" or
        "EndBufferedPaint" or "BufferedPaintClear" or "BufferedPaintSetAlpha" or
        "DwmExtendFrameIntoClientArea" or "DwmEnableBlurBehindWindow" or
        "DwmSetWindowAttribute" => NamedConstant("HRESULT", HResultName(value)),
        // Отсечение/смещение региона: 0 ERROR, 1 NULLREGION, 2 SIMPLEREGION,
        // 3 COMPLEXREGION.
        "SelectClipRgn" or "ExtSelectClipRgn" or "IntersectClipRect" or
        "ExcludeClipRect" or "OffsetRgn" or "CreateRectRgn" =>
            NamedConstant("region type", RegionTypeName(value)),
        // GetClipRgn отвечает не типом региона, а фактом выбора клипа.
        "GetClipRgn" => NamedConstant("clip", value switch
        {
            1 => "clip region selected",
            0 => "no clip region",
            -1 => "ERROR",
            _ => null
        }),
        "GetObjectType" => NamedConstant("object type", ObjectTypeName(value)),
        "SetBkMode" => NamedConstant("mode", BkModeName(unchecked((int)value))),
        "GetLayout" => NamedConstant("layout", unchecked((uint)value) switch
        {
            0 => "LTR",
            1 => "RTL",
            0xFFFFFFFFu => "GDI_ERROR",
            _ => null
        }),
        "SetTextAlign" => NamedConstant("text align", TextAlignName(value)),
        "GetBoundsRect" or "SetBoundsRect" =>
            NamedConstant("bounds flags", BoundsFlagsName(value)),
        "SelectObject" => NamedConstant("handle",
            unchecked((uint)value) == 0xFFFFFFFFu ? "HGDI_ERROR" : null),
        "ReleaseDC" => NamedConstant("result",
            value switch { 1 => "released", 0 => "not released", _ => null }),
        "GetRandomRgn" => NamedConstant("result",
            value switch { 1 => "TRUE", -1 => "ERROR", _ => null }),
        "SetBkColor" or "SetTextColor" or "SetDCBrushColor" => NamedConstant("color",
            unchecked((uint)value) == 0xFFFFFFFFu ? "CLR_INVALID" : null),
        // GetObjectW отвечает числом байт, а 0 у него — отказ.
        "GetObjectW" => NamedConstant("result", value == 0 ? "ERROR" : null),
        // BOOL-API: FALSE/TRUE, а нестандартное непустое значение тоже TRUE.
        "EndPaint" or "DeleteDC" or "ExtTextOutW" or "ExtTextOutA" or
        "TextOutW" or "TextOutA" or "FillRect" or "Rectangle" or "PatBlt" or
        "BitBlt" or "StretchBlt" or "AlphaBlend" or "TransparentBlt" or
        "DrawFrameControl" or "DrawEdge" or "DrawIconEx" or "GradientFill" or
        "DrawTextWithGlow" or "SetWindowCompositionAttribute" or "AnimateWindow" or
        "DeleteObject" or "GetTextMetricsW" or "MoveToEx" or "GdiFlush" =>
            NamedConstant("BOOL", BoolsName(value)),
        _ => null
    };

    // Вид константы без имени не нужен: разворот показывается только тогда,
    // когда у значения действительно есть известное имя.
    private static (string Kind, string Name)? NamedConstant(string kind, string? name) =>
        name is null ? null : (kind, name);

    // ── Строки разворота и цветовая схема значений ───────────────────────────
    // Роль строки решает её цвет (ParamPalette): число — обычный текст, текст
    // значения — оранжевый, имя константы — бардовый. Строки собираются
    // помощниками ниже, поэтому цвет не может разойтись между карточками.
    private static CallParamRow ConstantRow(string name, string value) =>
        new() { Name = name, Value = value, ValueRole = ParamValueRole.Constant };

    // Имя константы, если оно известно; неизвестное значение остаётся числом
    // обычного цвета — догадок карточка не делает.
    private static CallParamRow NamedRow(string name, string? constant, long number) =>
        constant is null
            ? new() { Name = name, Value = number.ToString(CultureInfo.InvariantCulture) }
            : new() { Name = name, Value = constant, ValueRole = ParamValueRole.Constant };

    // Текстовое значение: строка в кавычках, лицо шрифта, класс темы.
    private static CallParamRow TextRow(string name, string value) =>
        new() { Name = name, Value = value, ValueRole = ParamValueRole.Text };

    // Имя константы строкой разворота уже собранной строки.
    private static void AddConstant(CallParamRow row, string kind, string? name)
    {
        if (!string.IsNullOrEmpty(name))
            row.Children.Add(ConstantRow(kind, name!));
    }

    // HRESULT-коды, которые зонд видит у своих API.
    private static string? HResultName(long value) => unchecked((int)value) switch
    {
        0 => "S_OK",
        1 => "S_FALSE",
        unchecked((int)0x80004001) => "E_NOTIMPL",
        unchecked((int)0x80004005) => "E_FAIL",
        unchecked((int)0x80070005) => "E_ACCESSDENIED",
        unchecked((int)0x80070006) => "E_HANDLE",
        unchecked((int)0x80070057) => "E_INVALIDARG",
        unchecked((int)0x8007000E) => "E_OUTOFMEMORY",
        unchecked((int)0x80070490) => "E_PROP_ID_UNSUPPORTED",
        _ => null
    };

    private static string? RegionTypeName(long value) => value switch
    {
        0 => "ERROR",
        1 => "NULLREGION",
        2 => "SIMPLEREGION",
        3 => "COMPLEXREGION",
        _ => null
    };

    private static string? ObjectTypeName(long value) => value switch
    {
        1 => "OBJ_PEN",
        2 => "OBJ_BRUSH",
        3 => "OBJ_DC",
        4 => "OBJ_METADC",
        5 => "OBJ_PAL",
        6 => "OBJ_FONT",
        7 => "OBJ_BITMAP",
        8 => "OBJ_REGION",
        9 => "OBJ_METAFILE",
        10 => "OBJ_MEMDC",
        11 => "OBJ_EXTPEN",
        12 => "OBJ_ENHMETADC",
        13 => "OBJ_ENHMETAFILE",
        14 => "OBJ_COLORSPACE",
        _ => null
    };

    // BOOL не обещает ровно 1: -1 или любое другое непустое значение — TRUE.
    // Само число остаётся в таблице, имя — на развороте, поэтому числу в имени
    // места нет.
    private static string? BoolsName(long value) => value == 0 ? "FALSE" : "TRUE";

    // Предыдущее выравнивание текста: TA_* — битовое поле, поэтому имя
    // собирается из групп (горизонталь, вертикаль, UPDATECP, RTLREADING).
    private static string? TextAlignName(long value)
    {
        var bits = unchecked((uint)value);
        if (bits == 0xFFFFFFFFu)
            return "GDI_ERROR";
        var flags = new List<string>();
        switch (bits & 0x6u)
        {
            case 0: flags.Add("TA_LEFT"); break;
            case 2: flags.Add("TA_RIGHT"); break;
            case 6: flags.Add("TA_CENTER"); break;
            default: return null;
        }
        switch (bits & 0x18u)
        {
            case 0: flags.Add("TA_TOP"); break;
            case 8: flags.Add("TA_BOTTOM"); break;
            case 0x18: flags.Add("TA_BASELINE"); break;
            default: return null;
        }
        if ((bits & 0x1u) != 0)
            flags.Add("TA_UPDATECP");
        if ((bits & 0x100u) != 0)
            flags.Add("TA_RTLREADING");
        if ((bits & ~0x1FFu) != 0)
            return null;
        return string.Join(" | ", flags);
    }

    // Состояние накопленного прямоугольника DCB_*; 0 — вызов не удался.
    private static string? BoundsFlagsName(long value)
    {
        var bits = unchecked((uint)value);
        if (bits == 0)
            return "ERROR";
        var flags = new List<string>();
        if ((bits & 0x1u) != 0) flags.Add("DCB_RESET");
        if ((bits & 0x2u) != 0) flags.Add("DCB_ACCUMULATE");
        if ((bits & 0x4u) != 0) flags.Add("DCB_ENABLE");
        if ((bits & 0x8u) != 0) flags.Add("DCB_DISABLE");
        if ((bits & ~0xFu) != 0)
            flags.Add($"0x{bits & ~0xFu:X}");
        return string.Join(" | ", flags);
    }

    private static string? ColorIndexName(int index) => index switch
    {
        0 => "COLOR_SCROLLBAR", 1 => "COLOR_BACKGROUND", 2 => "COLOR_ACTIVECAPTION",
        3 => "COLOR_INACTIVECAPTION", 4 => "COLOR_MENU", 5 => "COLOR_WINDOW",
        6 => "COLOR_WINDOWFRAME", 7 => "COLOR_MENUTEXT", 8 => "COLOR_WINDOWTEXT",
        9 => "COLOR_CAPTIONTEXT", 10 => "COLOR_ACTIVEBORDER", 11 => "COLOR_INACTIVEBORDER",
        12 => "COLOR_APPWORKSPACE", 13 => "COLOR_HIGHLIGHT", 14 => "COLOR_HIGHLIGHTTEXT",
        15 => "COLOR_BTNFACE", 16 => "COLOR_BTNSHADOW", 17 => "COLOR_GRAYTEXT",
        18 => "COLOR_BTNTEXT", 19 => "COLOR_INACTIVECAPTIONTEXT", 20 => "COLOR_BTNHIGHLIGHT",
        21 => "COLOR_3DDKSHADOW", 22 => "COLOR_3DLIGHT", 23 => "COLOR_INFOTEXT",
        24 => "COLOR_INFOBK", 26 => "COLOR_HOTLIGHT", 27 => "COLOR_GRADIENTACTIVECAPTION",
        28 => "COLOR_GRADIENTINACTIVECAPTION", 29 => "COLOR_MENUHILIGHT", 30 => "COLOR_MENUBAR",
        _ => null
    };

    private static string? StockObjectName(int index) => index switch
    {
        0 => "WHITE_BRUSH", 1 => "LTGRAY_BRUSH", 2 => "GRAY_BRUSH", 3 => "DKGRAY_BRUSH",
        4 => "BLACK_BRUSH", 5 => "NULL_BRUSH", 6 => "WHITE_PEN", 7 => "BLACK_PEN",
        8 => "NULL_PEN", 10 => "OEM_FIXED_FONT", 11 => "ANSI_FIXED_FONT", 12 => "ANSI_VAR_FONT",
        13 => "SYSTEM_FONT", 14 => "DEVICE_DEFAULT_FONT", 15 => "DEFAULT_PALETTE",
        16 => "SYSTEM_FIXED_FONT", 17 => "DEFAULT_GUI_FONT", 18 => "DC_BRUSH", 19 => "DC_PEN",
        _ => null
    };

    private static string? BkModeName(int mode) => mode switch
    {
        1 => "TRANSPARENT", 2 => "OPAQUE", _ => null
    };

    private static string? RopName(uint rop) => rop switch
    {
        0x00CC0020 => "SRCCOPY",
        0x00EE0086 => "SRCPAINT",
        0x008800C6 => "SRCAND",
        0x00660046 => "SRCINVERT",
        0x00440332 => "SRCERASE",
        0x00330008 => "NOTSRCCOPY",
        0x001100A6 => "NOTSRCERASE",
        0x00AA0029 => "DSTCOPY",
        0x00550009 => "DSTINVERT",
        0x00C000CA => "MERGECOPY",
        0x00BB0226 => "MERGEPAINT",
        0x00F00021 => "PATCOPY",
        0x00FB0DB9 => "PATPAINT",
        0x005A0049 => "PATINVERT",
        0x00000042 => "BLACKNESS",
        0x00FF0062 => "WHITENESS",
        _ => null
    };

    private static string? PenStyleName(int style) => style switch
    {
        0 => "PS_SOLID", 1 => "PS_DASH", 2 => "PS_DOT", 3 => "PS_DASHDOT",
        4 => "PS_DASHDOTDOT", 5 => "PS_NULL", 6 => "PS_INSIDEFRAME",
        _ => null
    };

    private static string? BrushStyleName(int style) => style switch
    {
        0 => "BS_SOLID", 1 => "BS_NULL", 2 => "BS_HATCHED", 3 => "BS_PATTERN",
        4 => "BS_INDEXED", 5 => "BS_DIBPATTERN", 6 => "BS_DIBPATTERNPT",
        7 => "BS_PATTERN8X8", 8 => "BS_DIBPATTERN8X8",
        _ => null
    };

    private static string? HatchStyleName(int hatch) => hatch switch
    {
        0 => "HS_HORIZONTAL", 1 => "HS_VERTICAL", 2 => "HS_FDIAGONAL",
        3 => "HS_BDIAGONAL", 4 => "HS_CROSS", 5 => "HS_DIAGCROSS",
        _ => null
    };

    private static string? CharSetName(int charSet) => charSet switch
    {
        0 => "ANSI_CHARSET", 1 => "DEFAULT_CHARSET", 2 => "SYMBOL_CHARSET",
        77 => "MAC_CHARSET", 128 => "SHIFTJIS_CHARSET", 129 => "HANGUL_CHARSET",
        130 => "JOHAB_CHARSET", 134 => "GB2312_CHARSET", 136 => "CHINESEBIG5_CHARSET",
        161 => "GREEK_CHARSET", 162 => "TURKISH_CHARSET", 163 => "VIETNAMESE_CHARSET",
        177 => "HEBREW_CHARSET", 178 => "ARABIC_CHARSET", 186 => "BALTIC_CHARSET",
        204 => "RUSSIAN_CHARSET", 222 => "THAI_CHARSET", 238 => "EASTEUROPE_CHARSET",
        255 => "OEM_CHARSET",
        _ => null
    };

    private static string? StockObjectTypeName(int index) => index switch
    {
        0 or 1 or 2 or 3 or 4 or 5 or 18 => "OBJ_BRUSH",
        6 or 7 or 8 or 19 => "OBJ_PEN",
        10 or 11 or 12 or 13 or 14 or 16 or 17 => "OBJ_FONT",
        15 => "OBJ_PAL",
        _ => null
    };

    private static string? ObjectTypeNameForCreation(string apiName, TraceRawEntry entry) => apiName switch
    {
        "CreateSolidBrush" or "GetSysColorBrush" => "OBJ_BRUSH",
        "CreateCompatibleBitmap" => "OBJ_BITMAP",
        "CreateRectRgn" or "CreateRectRgnIndirect" => "OBJ_REGION",
        "CreateCompatibleDC" => "OBJ_MEMDC",
        "CreatePen" => "OBJ_PEN",
        "CreateFontW" => "OBJ_FONT",
        "GetStockObject" => StockObjectTypeName(entry.Part),
        _ => null
    };

    // Карта объектов потока: младшие 32 бита хэндла -> запись создания.
    // Ключ совпадает с ObjectTag у object-API (SelectObject и др.), где в
    // Part лежит усечённый хэндл объекта; значения — полные хэндлы из
    // ReturnValue создающих вызовов до текущей строки.
    private static Dictionary<uint, TraceLogRowViewModel> BuildTraceObjectMap(
        TraceThreadLogViewModel thread, int upToIndex)
    {
        var map = new Dictionary<uint, TraceLogRowViewModel>();
        var limit = Math.Clamp(upToIndex, 0, thread.Rows.Count);
        for (var i = 0; i < limit; i++)
        {
            var row = thread.Rows[i];
            var api = row.Raw.Api;
            var bang = api.IndexOf('!');
            if (bang >= 0)
                api = api[(bang + 1)..];
            var handle = api switch
            {
                "CreateSolidBrush" or "GetSysColorBrush" or "GetStockObject" or
                "CreateCompatibleBitmap" or "CreateRectRgn" or "CreateRectRgnIndirect" or
                "CreatePen" or "CreateFontW" =>
                    row.Raw.ReturnValue,
                "CreateCompatibleDC" => row.Raw.Hdc,
                _ => 0,
            };
            if (handle != 0)
                map[unchecked((uint)handle)] = row;
        }
        return map;
    }

    // Строки карточки «Параметры API». showBefore переключает столбец значений
    // на аргументы до вызова оригинала: подписи таблицы (Parameter/Value,
    // имена параметров, was/now) намеренно английские — как имена параметров
    // API, поэтому смена языка студии их не переводит (см. MainWindow.Probe.cs).
    private static List<CallParamRow> BuildCallParamRows(TraceRawEntry entry,
        IReadOnlyDictionary<uint, TraceLogRowViewModel>? objectMap = null, bool showBefore = false)
    {
        var rows = new List<CallParamRow>();
        var name = entry.Api;
        var bang = name.IndexOf('!');
        if (bang >= 0)
            name = name[(bang + 1)..];

        void Dec(string paramName, long value)
        {
            if (value != 0)
                rows.Add(new() { Name = paramName, Value = value.ToString(CultureInfo.InvariantCulture) });
        }
        void DecAll(string paramName, long value)
        {
            // Позиционный аргумент: 0 — допустимое значение (например часть 0
            // у свойства уровня класса), поэтому строка не скрывается.
            rows.Add(new() { Name = paramName, Value = value.ToString(CultureInfo.InvariantCulture) });
        }
        // Приписка ко значению (формат трассы v6): «было» в обычном режиме и
        // «стало» в режиме до вызова. Показывается только при отличии, иначе
        // строка дублировала бы сама себя.
        static string Hint(string label, string value, string other) =>
            value == other ? "" : $"{label} {value}";
        // Пара LONG, упакованная продюсером в слот «до вызова»: (left, top) и
        // (right, bottom) для RECT.
        string PairText(ulong packed) =>
            $"({TraceRawEntry.UnpackPair(packed).First}, {TraceRawEntry.UnpackPair(packed).Second})";
        // Прямоугольник до вызова: пара слотов -> "(left, top), (right, bottom)".
        string RectBeforeText(ulong pre0, ulong pre1) => $"{PairText(pre0)}, {PairText(pre1)}";
        string RectAfterText() => $"({entry.Left}, {entry.Top}), ({entry.Right}, {entry.Bottom})";
        // BOOL-параметр: в таблице 1/0, имя TRUE/FALSE — строкой разворота.
        void BoolRow(string paramName, bool value)
        {
            var row = new CallParamRow
            {
                Name = paramName,
                Value = value ? "1" : "0"
            };
            row.Children.Add(ConstantRow("BOOL", value ? "TRUE" : "FALSE"));
            rows.Add(row);
        }
        // Образец цвета — тоже на развороте, прямоугольником с заливкой:
        // числовое значение строки-родителя остаётся числом.
        static void AddColorSwatch(CallParamRow row, uint color)
        {
            row.Children.Add(new() { Name = "color", Value = "", ColorRef = color });
        }
        void HexColor(string paramName, long value, bool force = false)
        {
            // force — COLORREF-аргумент API всегда показывается, включая
            // чёрный 0 (без force строка цвета пропадала целиком).
            if (!force && value == 0)
                return;
            var row = new CallParamRow { Name = paramName, Value = $"0x{unchecked((uint)value):X}" };
            AddColorSwatch(row, unchecked((uint)value));
            rows.Add(row);
        }
        void BlitScalars(string xName, string yName, string wName, string hName)
        {
            // Блиты не принимают RECT: dest-координаты приходят скалярно,
            // продюсеры синтезируют прямоугольник только для записи;
            // разворот ректы тут бессмыслен — показываем скаляры.
            if (entry.Left == 0 && entry.Top == 0 && entry.Right == 0 && entry.Bottom == 0)
                return;
            rows.Add(new() { Name = xName, Value = entry.Left.ToString(CultureInfo.InvariantCulture) });
            rows.Add(new() { Name = yName, Value = entry.Top.ToString(CultureInfo.InvariantCulture) });
            rows.Add(new() { Name = wName, Value = (entry.Right - entry.Left).ToString(CultureInfo.InvariantCulture) });
            rows.Add(new() { Name = hName, Value = (entry.Bottom - entry.Top).ToString(CultureInfo.InvariantCulture) });
        }
        void RopRow(string paramName, long rop)
        {
            var row = new CallParamRow
            {
                Name = paramName,
                Value = $"0x{unchecked((uint)rop):X}"
            };
            AddConstant(row, "rop", RopName(unchecked((uint)rop)));
            rows.Add(row);
        }
        uint? StockBrushColorOf(int part) => part switch
        {
            0 => 0xFFFFFFu, // WHITE_BRUSH
            1 => 0xC0C0C0u, // LTGRAY_BRUSH
            2 => 0x808080u, // GRAY_BRUSH
            3 => 0x404040u, // DKGRAY_BRUSH
            4 => 0x000000u, // BLACK_BRUSH
            6 => 0xFFFFFFu, // WHITE_PEN
            7 => 0x000000u, // BLACK_PEN
            _ => (uint?)null
        };

        void Handle(string paramName, long value)
        {
            if (value != 0)
                rows.Add(new() { Name = paramName, Value = FormatTraceHandle(value) });
        }
        // Хэндл темы: разворачивается в класс темы (Button, Explorer::TreeView).
        // Класс снимает зонд в момент вызова через экспорт uxtheme GetThemeClass:
        // HTHEME чужого процесса не читается, поэтому без зонда его не узнать.
        void ThemeHandle(string paramName)
        {
            if (entry.ObjectHandle == 0)
                return;
            var row = new CallParamRow
            {
                Name = paramName,
                Value = FormatTraceHandle(unchecked((long)entry.ObjectHandle))
            };
            // Имя класса темы — текстовое значение: оранжевым, как и прочий
            // текст в трассе и в таблице.
            row.Children.Add(TextRow("class",
                string.IsNullOrEmpty(entry.ThemeClass) ? "—" : entry.ThemeClass));
            rows.Add(row);
        }
        // Родитель — хэндл/указатель переменной вызывающего (или числовой
        // кортеж для скалярных координат); разворот показывает составляющие и
        // производные ширину/высоту.
        CallParamRow NewRectRow(string paramName, int left, int top, int right, int bottom)
        {
            return new CallParamRow
            {
                Name = paramName,
                Value = entry.RectPointer != 0
                    ? FormatTraceHandle(unchecked((long)entry.RectPointer))
                    : $"({left}, {top}, {right}, {bottom})",
                Children =
                {
                    new() { Name = "left", Value = left.ToString(CultureInfo.InvariantCulture) },
                    new() { Name = "top", Value = top.ToString(CultureInfo.InvariantCulture) },
                    new() { Name = "right", Value = right.ToString(CultureInfo.InvariantCulture) },
                    new() { Name = "bottom", Value = bottom.ToString(CultureInfo.InvariantCulture) },
                    new() { Name = "width", Value = (right - left).ToString(CultureInfo.InvariantCulture) },
                    new() { Name = "height", Value = (bottom - top).ToString(CultureInfo.InvariantCulture) },
                }
            };
        }
        CallParamRow? Rect(string paramName)
        {
            if (entry.RectPointer != 0 || entry.Left != 0 || entry.Top != 0 || entry.Right != 0 || entry.Bottom != 0)
            {
                var rectRow = NewRectRow(paramName, entry.Left, entry.Top, entry.Right, entry.Bottom);
                rows.Add(rectRow);
                return rectRow;
            }
            return null;
        }
        // Прямоугольник с обеих сторон вызова (формат v6). В обычном режиме
        // строка показывает то, что записал вызов, с припиской «было»; в режиме
        // до вызова — байты буфера вызывающего с припиской «стало».
        void RectWithHistory(string paramName)
        {
            var hasBefore = entry.HasPre0 && entry.HasPre1;
            var beforeText = hasBefore ? RectBeforeText(entry.Pre0, entry.Pre1) : "";
            CallParamRow? rectRow;
            if (showBefore && hasBefore)
            {
                var left = TraceRawEntry.UnpackPair(entry.Pre0).First;
                var top = TraceRawEntry.UnpackPair(entry.Pre0).Second;
                var right = TraceRawEntry.UnpackPair(entry.Pre1).First;
                var bottom = TraceRawEntry.UnpackPair(entry.Pre1).Second;
                rectRow = NewRectRow(paramName, left, top, right, bottom);
                if (rectRow is not null)
                    rectRow.WasText = Hint("now", RectAfterText(), beforeText);
            }
            else
            {
                rectRow = Rect(paramName);
                if (rectRow is not null && hasBefore)
                    rectRow.WasText = Hint("was", beforeText, RectAfterText());
            }
            if (rectRow is not null)
                rows.Add(rectRow);
        }
        void ObjectTag(string paramName, bool expand = true)
        {
            // Полный хэндл объекта-аргумента (формат v4) либо усечённый
            // тег ObjectTag в Part у записей без objectHandle.
            if (entry.ObjectHandle != 0)
                ObjectHandleRow(paramName, FormatTraceHandle(unchecked((long)entry.ObjectHandle)), unchecked((uint)entry.ObjectHandle), expand, snapshot: true);
            else if (entry.Part != 0)
                ObjectHandleRow(paramName, $"0x{unchecked((uint)entry.Part):X}", unchecked((uint)entry.Part), expand, snapshot: true);
        }

        void ObjectHandleRow(string paramName, string value, uint mapKey, bool expand = true, bool snapshot = false)
        {
            var row = new CallParamRow
            {
                Name = paramName,
                Value = value
            };
            // Разбор объекта — плоский список его свойств (тип и стиль
            // кисти/пера, цвет с образцом, размеры), а не цепочка
            // происхождения: у SelectObject для кистей/перьев/шрифтов
            // сначала снапшот пробы (снятый в момент выбора, полнее записи
            // создания и покрывает объекты вне трассы), иначе запись
            // создания по карте хэндлов потока (ключ — младшие 32 бита).
            var brokenDown = false;
            if (expand && snapshot && entry.Left is >= 1 and <= 4)
            {
                SnapshotParamRows(row);
                brokenDown = row.Children.Count > 0;
            }
            if (expand && !brokenDown && objectMap is not null &&
                objectMap.TryGetValue(mapKey, out var created))
                brokenDown = ObjectBreakdownRows(row, created);
            if (expand && snapshot && !brokenDown)
                SnapshotParamRows(row);
            if (expand && !brokenDown && row.Children.Count == 0 && paramName == "hbr" && entry.Color != 0)
            {
                // Кисть FillRect создана вне трассы: известен только цвет
                // (SolidBrushColor отдаёт его лишь для BS_SOLID).
                row.Children.Add(ConstantRow("type", "OBJ_BRUSH"));
                row.Children.Add(ConstantRow("style", "BS_SOLID"));
                row.Children.Add(new() { Name = "color", Value = $"0x{unchecked((uint)entry.Color):X}", ColorRef = unchecked((uint)entry.Color) });
            }
            rows.Add(row);
        }

        bool ObjectBreakdownRows(CallParamRow row, TraceLogRowViewModel created)
        {
            var raw = created.Raw;
            var createdApi = raw.Api;
            var bangIndex = createdApi.IndexOf('!');
            if (bangIndex >= 0)
                createdApi = createdApi[(bangIndex + 1)..];
            switch (createdApi)
            {
                case "CreateSolidBrush":
                    row.Children.Add(ConstantRow("type", "OBJ_BRUSH"));
                    row.Children.Add(ConstantRow("style", "BS_SOLID"));
                    row.Children.Add(new() { Name = "color", Value = $"0x{unchecked((uint)raw.Color):X}", ColorRef = unchecked((uint)raw.Color) });
                    return true;
                case "GetSysColorBrush":
                    row.Children.Add(ConstantRow("type", "OBJ_BRUSH"));
                    row.Children.Add(NamedRow("nIndex", ColorIndexName(raw.Part), raw.Part));
                    return true;
                case "GetStockObject":
                {
                    var any = false;
                    if (StockObjectTypeName(raw.Part) is { } stockTypeName)
                    {
                        row.Children.Add(ConstantRow("type", stockTypeName));
                        any = true;
                    }
                    if (raw.Part is 6 or 7 or 8)
                    {
                        row.Children.Add(ConstantRow("style", raw.Part == 8 ? "PS_NULL" : "PS_SOLID"));
                        any = true;
                    }
                    if (raw.Part == 5)
                    {
                        // NULL_BRUSH: кисть без заливки, цвета нет.
                        row.Children.Add(ConstantRow("style", "BS_NULL"));
                        any = true;
                    }
                    if (StockBrushColorOf(raw.Part) is { } stockBrushColor)
                    {
                        row.Children.Add(new() { Name = "color", Value = $"0x{stockBrushColor:X}", ColorRef = stockBrushColor });
                        any = true;
                    }
                    return any;
                }
                case "CreatePen":
                    row.Children.Add(ConstantRow("type", "OBJ_PEN"));
                    row.Children.Add(NamedRow("style", PenStyleName(raw.Part), raw.Part));
                    row.Children.Add(new() { Name = "width", Value = raw.State.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "color", Value = $"0x{unchecked((uint)raw.Color):X}", ColorRef = unchecked((uint)raw.Color) });
                    return true;
                case "CreateFontW":
                    row.Children.Add(ConstantRow("type", "OBJ_FONT"));
                    row.Children.Add(new() { Name = "height", Value = raw.Part.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "weight", Value = raw.State.ToString(CultureInfo.InvariantCulture) });
                    if (!string.IsNullOrEmpty(raw.Text))
                        row.Children.Add(TextRow("faceName", EscapeTraceText(raw.Text)));
                    return true;
                case "CreateCompatibleBitmap":
                    row.Children.Add(ConstantRow("type", "OBJ_BITMAP"));
                    row.Children.Add(new() { Name = "width", Value = (raw.Right - raw.Left).ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "height", Value = (raw.Bottom - raw.Top).ToString(CultureInfo.InvariantCulture) });
                    return true;
                case "CreateRectRgn":
                    row.Children.Add(ConstantRow("type", "OBJ_REGION"));
                    row.Children.Add(new() { Name = "left", Value = raw.Left.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "top", Value = raw.Top.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "right", Value = raw.Right.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "bottom", Value = raw.Bottom.ToString(CultureInfo.InvariantCulture) });
                    return true;
                case "CreateCompatibleDC":
                    row.Children.Add(ConstantRow("type", "OBJ_MEMDC"));
                    return true;
                default:
                    return false;
            }
        }
        void SnapshotParamRows(CallParamRow row)
        {
            // Снапшот пробы SelectObject: Left — вид объекта (1 brush,
            // 2 pen, 3 extpen, 4 font, 5 bitmap, 6 region, 7 memdc,
            // 8 dc, 9 pal, 10 — прочий с сырым типом в Bottom),
            // Top/Right/Bottom — вторичные поля, State — стиль или
            // бит/пиксель, Color — цвет, Text — гарнитура шрифта.
            if (entry.Left == 0)
                return;
            var typeName = entry.Left switch
            {
                1 => "OBJ_BRUSH",
                2 => "OBJ_PEN",
                3 => "OBJ_EXTPEN",
                4 => "OBJ_FONT",
                5 => "OBJ_BITMAP",
                6 => "OBJ_REGION",
                7 => "OBJ_MEMDC",
                8 => "OBJ_DC",
                9 => "OBJ_PAL",
                10 => "OBJ_UNKNOWN",
                _ => "OBJ_UNKNOWN"
            };
            row.Children.Add(ConstantRow("type", typeName));
            switch (entry.Left)
            {
                case 1:
                {
                    // Тип кисти (стиль) задаёт смысл поля цвета: у узорных
                    // кистей там хэндл растрового образа — образца цвета нет,
                    // показываем тип узора (строка style) и хэндл образа;
                    // у BS_INDEXED — индекс палитры; у BS_NULL цвета нет.
                    row.Children.Add(NamedRow("style", BrushStyleName(entry.State), entry.State));
                    if (entry.State == 2)
                    {
                        row.Children.Add(NamedRow("hatch", HatchStyleName(entry.Top), entry.Top));
                        row.Children.Add(new() { Name = "color", Value = $"0x{unchecked((uint)entry.Color):X}", ColorRef = unchecked((uint)entry.Color) });
                    }
                    else if (entry.State is 3 or 5 or 6 or 7 or 8)
                    {
                        row.Children.Add(new() { Name = "bitmap", Value = $"0x{unchecked((uint)entry.Color):X}" });
                    }
                    else if (entry.State == 4)
                    {
                        row.Children.Add(new() { Name = "paletteIndex", Value = (entry.Color & 0xFFFF).ToString(CultureInfo.InvariantCulture) });
                    }
                    else if (entry.State != 1)
                    {
                        row.Children.Add(new() { Name = "color", Value = $"0x{unchecked((uint)entry.Color):X}", ColorRef = unchecked((uint)entry.Color) });
                    }
                    break;
                }
                case 2:
                case 3:
                    row.Children.Add(NamedRow("style", PenStyleName(entry.State), entry.State));
                    row.Children.Add(new() { Name = "width", Value = entry.Top.ToString(CultureInfo.InvariantCulture) });
                    if (entry.Left == 3 && entry.Bottom != 0)
                        row.Children.Add(NamedRow("hatch", HatchStyleName(entry.Bottom), entry.Bottom));
                    row.Children.Add(new() { Name = "color", Value = $"0x{unchecked((uint)entry.Color):X}", ColorRef = unchecked((uint)entry.Color) });
                    break;
                case 4:
                    row.Children.Add(new() { Name = "height", Value = entry.Top.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "weight", Value = entry.Right.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(NamedRow("charSet", CharSetName(entry.Bottom), entry.Bottom));
                    if (!string.IsNullOrEmpty(entry.Text))
                        row.Children.Add(TextRow("faceName", EscapeTraceText(entry.Text)));
                    break;
                case 5:
                    row.Children.Add(new() { Name = "width", Value = entry.Top.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "height", Value = entry.Right.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "bitsPerPixel", Value = entry.State.ToString(CultureInfo.InvariantCulture) });
                    break;
            }
        }

        // Текст текстового API — полностью (в карточке), обрезанный суффиксом «…».
        void Text()
        {
            if (!string.IsNullOrEmpty(entry.Text))
                rows.Add(TextRow("text",
                    EscapeTraceText(entry.Text) + (entry.TextLength > entry.Text.Length ? "…" : "")));
        }

        switch (name)
        {
            case "BeginPaint":
                Handle("hWnd", entry.Hwnd);
                // Поля PAINTSTRUCT: hdc, fErase, rcPaint, fIncUpdate;
                // fErase/fIncUpdate проба пакует битами в state.
                Handle("hdc", entry.Hdc);
                BoolRow("fErase", (entry.State & 1) != 0);
                // «До вызова» у BeginPaint — содержимое структуры вызывающего
                // (обычно неинициализированное или переиспользованный буфер).
                RectWithHistory("rcPaint");
                BoolRow("fIncUpdate", (entry.State & 2) != 0);
                break;
            case "EndPaint":
            case "GetDC":
            case "GetDCEx":
            case "DwmExtendFrameIntoClientArea":
            case "DwmEnableBlurBehindWindow":
                Handle("hWnd", entry.Hwnd);
                break;
            case "ReleaseDC":
                Handle("hWnd", entry.Hwnd);
                Handle("hDC", entry.Hdc);
                break;
            case "AnimateWindow":
                Handle("hWnd", entry.Hwnd);
                Dec("dwFlags", entry.Part);
                break;
            case "SetClassLongPtrW":
                Handle("hWnd", entry.Hwnd);
                Dec("nIndex", entry.Part);
                break;
            case "DwmSetWindowAttribute":
                Handle("hWnd", entry.Hwnd);
                Dec("dwAttribute", entry.Part);
                break;
            case "SetWindowCompositionAttribute":
                Handle("hWnd", entry.Hwnd);
                Dec("dwAttribute", entry.Part);
                break;
            case "SelectObject":
                Handle("hdc", entry.Hdc);
                ObjectTag("hObject");
                break;
            case "DeleteObject":
                // Разворот не нужен: объект уже удалён, достаточно хэндла.
                ObjectTag("hObject", expand: false);
                break;
            case "GetObjectType":
                ObjectTag("hObject");
                break;
            case "GetObjectW":
                ObjectTag("hObject");
                Dec("bufferSize", entry.State);
                break;
            case "CreateCompatibleDC":
                // В поле Hdc записан созданный DC; исходный аргумент не записан.
                if (entry.Hdc != 0)
                {
                    rows.Add(new()
                    {
                        Name = "hdc (created)",
                        Value = FormatTraceHandle(entry.Hdc),
                        Children = { ConstantRow("type", "OBJ_MEMDC") }
                    });
                }
                break;
            case "DeleteDC":
                Handle("hDC", entry.Hdc);
                break;
            case "DrawThemeBackground":
            case "DrawThemeBackgroundEx":
                ThemeHandle("hTheme");
                Handle("hdc", entry.Hdc);
                // Часть/состояние — позиционные аргументы: 0 — обычное
                // значение (отрисовка свойства уровня класса), строка остаётся.
                DecAll("iPartId", entry.Part);
                DecAll("iStateId", entry.State);
                Rect("prc");
                break;
            case "DrawThemeText":
            case "DrawThemeTextEx":
                ThemeHandle("hTheme");
                Handle("hdc", entry.Hdc);
                Text();
                DecAll("iPartId", entry.Part);
                DecAll("iStateId", entry.State);
                Rect("prcText");
                break;
            case "DrawTextW":
            case "DrawTextA":
            case "DrawTextExW":
            case "DrawTextExA":
                Handle("hdc", entry.Hdc);
                Text();
                Rect("lprc");
                Dec("format", entry.Part);
                break;
            case "ExtTextOutW":
            case "ExtTextOutA":
                Handle("hdc", entry.Hdc);
                Text();
                Dec("fuOptions", entry.Part);
                Rect("lprc");
                break;
            case "TextOutW":
            case "TextOutA":
                Handle("hdc", entry.Hdc);
                Text();
                Dec("x", entry.Left);
                Dec("y", entry.Top);
                break;
            case "TabbedTextOutW":
            case "TabbedTextOutA":
            case "SetDIBits":
            case "GetTextMetricsW":
                Handle("hdc", entry.Hdc);
                Text();
                break;
            case "DrawTextWithGlow":
                Handle("hdc", entry.Hdc);
                Text();
                Rect("prc");
                Dec("format", entry.Part);
                HexColor("color", entry.Color);
                break;
            case "PaintBackground":
                Handle("hdc", entry.Hdc);
                Rect("r1");
                break;
            case "BitBlt":
                Handle("hdc", entry.Hdc);
                BlitScalars("nXDest", "nYDest", "nWidth", "nHeight");
                RopRow("rop", entry.Part);
                break;
            case "StretchBlt":
                Handle("hdc", entry.Hdc);
                BlitScalars("nXOriginDest", "nYOriginDest", "nWidthDest", "nHeightDest");
                RopRow("rop", entry.Part);
                break;
            case "PatBlt":
                Handle("hdc", entry.Hdc);
                BlitScalars("x", "y", "nWidth", "nHeight");
                RopRow("rop", entry.Part);
                break;
            case "FillRect":
                Handle("hdc", entry.Hdc);
                Rect("lprc");
                if (entry.ObjectHandle != 0)
                    ObjectHandleRow("hbr", FormatTraceHandle(unchecked((long)entry.ObjectHandle)), unchecked((uint)entry.ObjectHandle));
                else
                    HexColor("hbr (color)", entry.Color);
                break;
            case "Rectangle":
                Handle("hdc", entry.Hdc);
                Dec("left", entry.Left);
                Dec("top", entry.Top);
                Dec("right", entry.Right);
                Dec("bottom", entry.Bottom);
                break;
            case "AlphaBlend":
            case "TransparentBlt":
                Handle("hdc", entry.Hdc);
                BlitScalars("xDest", "yDest", "wDest", "hDest");
                break;
            case "StretchDIBits":
                Handle("hdc", entry.Hdc);
                BlitScalars("XDest", "YDest", "nDestWidth", "nDestHeight");
                break;
            case "DrawIconEx":
                Handle("hdc", entry.Hdc);
                Rect("rect");
                break;
            case "DrawFrameControl":
                Handle("hdc", entry.Hdc);
                Rect("lpRect");
                Dec("state", entry.State);
                break;
            case "DrawEdge":
                Handle("hdc", entry.Hdc);
                Rect("lprc");
                break;
            case "GradientFill":
                Handle("hdc", entry.Hdc);
                Rect("bounds");
                break;
            case "GdiDrawStream":
                Handle("hdc", entry.Hdc);
                Dec("bytes", entry.Part);
                break;
            case "CreateCompatibleBitmap":
                Handle("hdc", entry.Hdc);
                Dec("width", entry.Right);
                Dec("height", entry.Bottom);
                break;
            case "GetClipRgn":
            case "SelectClipRgn":
                Handle("hdc", entry.Hdc);
                ObjectTag("hrgn");
                break;
            case "ExtSelectClipRgn":
                Handle("hdc", entry.Hdc);
                ObjectTag("hrgn");
                Dec("mode", entry.State);
                break;
            case "GetRandomRgn":
                Handle("hdc", entry.Hdc);
                ObjectTag("hrgn");
                Dec("count", entry.State);
                break;
            case "IntersectClipRect":
            case "ExcludeClipRect":
                Handle("hdc", entry.Hdc);
                Dec("left", entry.Left);
                Dec("top", entry.Top);
                Dec("right", entry.Right);
                Dec("bottom", entry.Bottom);
                break;
            case "GetLayout":
                Handle("hdc", entry.Hdc);
                Dec("layout", entry.Part);
                break;
            case "GetBoundsRect":
            case "SetBoundsRect":
            {
                Handle("hdc", entry.Hdc);
                // «До вызова» у GetBoundsRect осмысленно: буфер вызова обычно
                // хранит предыдущие границы DC (SetBoundsRect их только задаёт,
                // поэтому его слот не показывается).
                if (name == "GetBoundsRect")
                    RectWithHistory("lpRect");
                else
                    Rect("lpRect");
                Dec("flags", entry.Part);
                break;
            }
            case "SetBkMode":
            {
                Handle("hdc", entry.Hdc);
                var modeRow = new CallParamRow
                {
                    Name = "mode",
                    Value = entry.Part.ToString(CultureInfo.InvariantCulture)
                };
                AddConstant(modeRow, "mode", BkModeName(entry.Part));
                rows.Add(modeRow);
                break;
            }
            case "SetTextColor":
                Handle("hdc", entry.Hdc);
                HexColor("color", entry.Color, force: true);
                break;
            case "SetBkColor":
                Handle("hdc", entry.Hdc);
                HexColor("crColor", entry.Color, force: true);
                break;
            case "SetDCBrushColor":
                Handle("hdc", entry.Hdc);
                HexColor("color", entry.Color, force: true);
                break;
            case "MoveToEx":
                Handle("hdc", entry.Hdc);
                Dec("x", entry.Left);
                Dec("y", entry.Top);
                break;
            case "SetTextAlign":
                Handle("hdc", entry.Hdc);
                Dec("mode", entry.Part);
                break;
            case "GetDeviceCaps":
                Handle("hdc", entry.Hdc);
                Dec("index", entry.Part);
                break;
            case "BeginBufferedPaint":
                Handle("hdcFrom", entry.Hdc);
                Rect("prc");
                break;
            case "EndBufferedPaint":
                Dec("fUpdateTarget", entry.Part);
                break;
            case "BufferedPaintClear":
                Rect("prc");
                break;
            case "BufferedPaintSetAlpha":
                Rect("prc");
                Dec("dwAlpha", entry.Color);
                break;
            case "CreateSolidBrush":
                // crColor — всегда (включая чёрный 0), листом без разворота:
                // разбор объекта-кисти — у потребляющих API (FillRect,
                // SelectObject), там свои свойства объекта.
                {
                    HexColor("crColor", entry.Color, force: true);
                }
                break;
            case "CreatePen":
            {
                var styleRow = new CallParamRow
                {
                    Name = "iStyle",
                    Value = entry.Part.ToString(CultureInfo.InvariantCulture)
                };
                AddConstant(styleRow, "style", PenStyleName(entry.Part));
                rows.Add(styleRow);
                rows.Add(new() { Name = "cWidth", Value = entry.State.ToString(CultureInfo.InvariantCulture) });
                HexColor("color", entry.Color, force: true);
                break;
            }
            case "CreateFontW":
                rows.Add(new() { Name = "cHeight", Value = entry.Part.ToString(CultureInfo.InvariantCulture) });
                rows.Add(new() { Name = "cWeight", Value = entry.State.ToString(CultureInfo.InvariantCulture) });
                if (!string.IsNullOrEmpty(entry.Text))
                    rows.Add(TextRow("faceName", EscapeTraceText(entry.Text)));
                break;
            case "GetSysColor":
            {
                var row = new CallParamRow
                {
                    Name = "nIndex",
                    Value = entry.Part.ToString(CultureInfo.InvariantCulture)
                };
                AddConstant(row, "index", ColorIndexName(entry.Part));
                // Значение вызова — COLORREF; образец показывается его
                // разворотом, как и прочие имена.
                if (entry.ReturnValue != 0)
                    AddColorSwatch(row, unchecked((uint)entry.ReturnValue));
                rows.Add(row);
                break;
            }
            case "GetSysColorBrush":
            {
                var row = new CallParamRow
                {
                    Name = "nIndex",
                    Value = entry.Part.ToString(CultureInfo.InvariantCulture)
                };
                AddConstant(row, "index", ColorIndexName(entry.Part));
                AddConstant(row, "type", "OBJ_BRUSH");
                rows.Add(row);
                break;
            }
            case "GetStockObject":
            {
                var row = new CallParamRow
                {
                    Name = "fnObject",
                    Value = entry.Part.ToString(CultureInfo.InvariantCulture)
                };
                AddConstant(row, "index", StockObjectName(entry.Part));
                AddConstant(row, "type", StockObjectTypeName(entry.Part));
                // Стоковые солидные кисти/перья имеют фиксированный цвет:
                // его образец — на развороте, как и прочие имена.
                if (StockBrushColorOf(entry.Part) is { } brushColor)
                    AddColorSwatch(row, brushColor);
                rows.Add(row);
                break;
            }
            case "GetThemeColor":
                // Аргументы позиционные: iPartId/iStateId остаются и при 0,
                // иначе карточка вызова темы пуста; iPropId приходит в слоте
                // arg0 (формат v6). pColor показывает то, что вызов записал,
                // а если не записал — содержимое буфера вызывающего (см. ниже).
                ThemeHandle("hTheme");
                DecAll("iPartId", entry.Part);
                DecAll("iStateId", entry.State);
                if (entry.HasArg0)
                {
                    var propRow = new CallParamRow
                    {
                        Name = "iPropId",
                        Value = entry.Arg0.ToString(CultureInfo.InvariantCulture)
                    };
                    propRow.Children.Add(new()
                    {
                        Name = "hex",
                        Value = $"0x{unchecked((uint)entry.Arg0):X}"
                    });
                    rows.Add(propRow);
                }
                {
                    // Записал ли вызов pColor, решает HRESULT: у неуспешного
                    // вызова буфер вызывающего не тронут, и 0 в нём — не «чёрный
                    // цвет», а прежние байты. Поэтому образец цвета ставится
                    // только на значение, которое вызов действительно записал.
                    var wrote = unchecked((int)entry.ReturnValue) >= 0;
                    var before = entry.HasPre0 ? unchecked((uint)entry.Pre0) : (uint?)null;
                    var after = wrote ? (uint?)entry.Color : null;
                    var pColorRow = new CallParamRow { Name = "pColor" };
                    if (showBefore && before is { } passed)
                    {
                        pColorRow.Value = $"0x{passed:X}";
                        // Образец — только у цвета, который принадлежит
                        // успешному вызову: байты неудачного в буфере
                        // вызывающего цветом не являются.
                        if (wrote)
                            AddColorSwatch(pColorRow, passed);
                        if (after is { } written)
                            pColorRow.WasText = Hint("now", $"0x{written:X}", $"0x{passed:X}");
                    }
                    else if (after is { } written)
                    {
                        pColorRow.Value = $"0x{written:X}";
                        AddColorSwatch(pColorRow, written);
                        if (before is { } previous)
                            pColorRow.WasText = Hint("was", $"0x{previous:X}", $"0x{written:X}");
                    }
                    else if (before is { } untouched)
                    {
                        // Вызов ничего не записал: показываем содержимое буфера
                        // без образца цвета — это не результат вызова.
                        pColorRow.Value = $"0x{untouched:X}";
                        pColorRow.WasText = "not written";
                    }
                    else
                    {
                        pColorRow.Value = "—";
                    }
                    rows.Add(pColorRow);
                }
                break;
            case "CreateRectRgn":
                Dec("left", entry.Left);
                Dec("top", entry.Top);
                Dec("right", entry.Right);
                Dec("bottom", entry.Bottom);
                break;
            case "OffsetRgn":
                Dec("x", entry.Left);
                Dec("y", entry.Top);
                break;
            case "SetSystemVisualStyle":
                Dec("i", entry.Part);
                break;
            case "GdiFlush":
                break;
            default:
                Handle("hWnd", entry.Hwnd);
                Handle("hdc", entry.Hdc);
                Rect("rect");
                HexColor("color", entry.Color);
                Dec("part", entry.Part);
                Dec("state", entry.State);
                break;
        }
        // Код возврата — числом, как и все параметры: имя константы (HRESULT,
        // BOOL, тип региона, OBJ_*, TA_*, DCB_*) приходит строкой разворота.
        var returnRow = new CallParamRow { Name = "return", Value = FormatTraceHandle(entry.ReturnValue) };
        if (ReturnConstant(name, entry.ReturnValue) is { } returnConstant)
            returnRow.Children.Add(ConstantRow(returnConstant.Kind, returnConstant.Name));
        // У создающих вызовов без отдельной строки объекта разворот строки
        // return показывает тип созданного объекта; поля создания уже
        // показаны своими строками выше.
        if (objectMap is not null && entry.ReturnValue != 0 &&
            ObjectTypeNameForCreation(name, entry) is { } returnType &&
            name is not ("GetSysColor" or "GetSysColorBrush" or "GetStockObject" or "CreateSolidBrush" or "CreateCompatibleDC"))
            returnRow.Children.Add(ConstantRow("type", returnType));
        rows.Add(returnRow);
        for (var i = 0; i < rows.Count; i++)
            rows[i].IsAltRow = i % 2 == 1;
        return rows;
    }
}
