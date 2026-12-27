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

    // Разворот строки карточки — как у дерева трассы: компенсируем
    // скачок layout контр-сдвигом следующих строк и анимируем
    // смещение/прозрачность за 180 мс (см. AnimateTraceLogToggleAsync).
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

    // Якорь прокрутки карточки — как у дерева трассы (RestoreTraceLogScroll):
    // запоминаем offset и позицию разворачиваемой строки в содержимом списка.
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
        TraceEmptyText.Visibility = hasSnapshot ? Visibility.Collapsed : Visibility.Visible;
        TraceThreadTabView.Visibility = hasSnapshot ? Visibility.Visible : Visibility.Collapsed;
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
            _callParamRoots = BuildCallParamRows(row.Raw, map);
            RefreshCallParamsList();
        }
        else
        {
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
        // Фолбэк по последнему выбранному дереву — напрямую по полю:
        // GetActiveTraceLogTree() сам зовёт GetActiveTraceThread(), и при
        // отсутствии активной вкладки (SelectedIndex=-1, например после
        // закрытия последней вкладки потока) это была взаимная рекурсия
        // до переполнения стека. Владельца валидируем по TraceThreads:
        // презентер закрытого потока уже убран из хоста.
        if (_selectedTraceLogTree is { } tree &&
            TraceThreadForTree(tree) is { } owner &&
            TraceThreads.Contains(owner))
            return owner;
        return _selectedTraceLogRow?.Owner;
    }

    private TreeView? GetActiveTraceLogTree()
    {
        // Дерево активного потока постоянно в хосте (ThreadTabHost) —
        // достаточно найти его в визуальном дереве по владельцу-потоку.
        if (GetActiveTraceThread() is { } thread)
        {
            foreach (var candidate in FindTraceLogTrees(thread))
                if (candidate.IsLoaded)
                    return candidate;
        }
        return _selectedTraceLogTree;
    }

    // WASDK 2.1: у KeyRoutedEventArgs нет KeyModifiers — модификаторы
    // читаем из состояния клавиатуры текущего потока.
    private static bool IsVirtualKeyDown(VirtualKey key) =>
        (int)InputKeyboardSource.GetKeyStateForCurrentThread(key) != 0;

    // Фокус внутри дерева снимка трассы (само дерево или его строки)?
    // Чужие деревья (окно слева) сюда не относятся: у них нет потока трассы.
    private bool IsTraceLogFocused()
    {
        var focused = Content is FrameworkElement content
            ? FocusManager.GetFocusedElement(content.XamlRoot) as DependencyObject
            : null;
        for (var current = focused; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is TreeView tree && TraceThreadForTree(tree) is not null)
                return true;
            if (current is TabView)
                break;
        }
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
            GetActiveTraceLogTree()?.Focus(FocusState.Programmatic);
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
        if (GetActiveTraceLogTree() is { } tree)
            RevealTraceLogRow(tree, _traceSearchMatches[_traceSearchIndex]);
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

    // Смещение строки в контенте по модели: порядковый номер среди видимых
    // строк (все предки раскрыты) * высота строки. Работает и для строк
    // вне вьюпорта, контейнеры которых виртуализация ещё не создала.
    private static double? VisibleRowTop(TraceThreadLogViewModel thread, TraceLogRowViewModel target)
    {
        var index = 0;
        foreach (var candidate in thread.Rows)
        {
            if (!IsTraceRowVisible(candidate))
                continue;
            if (ReferenceEquals(candidate, target))
                return index * TraceLogRowViewModel.RowHeight;
            index++;
        }
        return null;
    }

    private static bool IsTraceRowVisible(TraceLogRowViewModel row)
    {
        for (var parent = row.NativeNode?.Parent; parent is not null; parent = parent.Parent)
            if (parent.Content is TraceLogRowViewModel parentRow && !parentRow.Node.Expanded)
                return false;
        return true;
    }

    private void RevealTraceLogRow(TreeView tree, TraceLogRowViewModel row)
    {
        var native = row.NativeNode;
        if (native is null)
            return;
        // Предков раскрываем штатным SetTraceNodeExpanded (обновляет полосы
        // и сохраняет якорь прокрутки), затем выбираем строку и после
        // раскладки раскрытых ветвей доводим её прокруткой.
        var ancestors = new List<TraceLogRowViewModel>();
        for (var parent = native.Parent; parent is not null; parent = parent.Parent)
            if (parent.Content is TraceLogRowViewModel parentRow)
                ancestors.Add(parentRow);
        foreach (var ancestor in ancestors)
            if (!ancestor.Node.Expanded)
                SetTraceNodeExpanded(tree, ancestor, true);
        // WASDK 2.1: у UIElement нет BringIntoView. Видимость строки считаем
        // до смены выделения: если строка уже во вьюпорте — только перемещаем
        // выделение, список не трогаем; если вне — после выделения доводим
        // строку к середине списка (насколько позволяет запас прокрутки).
        DispatcherQueue.TryEnqueue(() =>
        {
            tree.UpdateLayout();
            var scroll = FindDescendant<ScrollViewer>(tree);
            // Смещение строки: по реализованному контейнеру, если он есть;
            // иначе по модели видимых строк. После первой прокрутки к
            // далёким совпадениям контейнеры ещё не реализованы
            // виртуализацией — без модельного смещения прокручивать некуда
            // и дальнейшие переходы к скрытым строкам молча не срабатывали.
            double? rowTop = null;
            if (scroll is not null &&
                tree.ContainerFromNode(native) is FrameworkElement container)
                rowTop = TraceLogContentOffset(container, scroll);
            rowTop ??= row.Owner is { } owner ? VisibleRowTop(owner, row) : null;
            var wasVisible = scroll is not null && rowTop is { } top &&
                             top >= scroll.VerticalOffset &&
                             top + TraceLogRowViewModel.RowHeight <= scroll.VerticalOffset + scroll.ViewportHeight;
            tree.SelectedNode = native;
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
                // виртуализацией): выделение заставит дерево её показать —
                // следующим проходом доводим строку к середине списка.
                DispatcherQueue.TryEnqueue(() =>
                {
                    tree.UpdateLayout();
                    if (tree.ContainerFromNode(native) is FrameworkElement centeredContainer &&
                        FindDescendant<ScrollViewer>(tree) is { } centeredScroll &&
                        TraceLogContentOffset(centeredContainer, centeredScroll) is { } centeredTop)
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
               BuildCallParamRows(entry).Any(param =>
                   param.Name.Contains(query, comparison) ||
                   param.Value.Contains(query, comparison));
    }

    // ── Копирование из списка трассы ────────────────────────────────────────
    // Меню по ячейке: колонка — по позиции курсора в строке (№/время/модуль/
    // API), строка целиком — все колонки через табуляцию.
    private void TraceList_ContextRequested(object sender, ContextRequestedEventArgs e)
    {
        if (sender is not TreeView tree ||
            e.OriginalSource is not DependencyObject source ||
            FindAncestor<TreeViewItem>(source) is not { } item ||
            FindTraceLogRow(source) is not { } row)
            return;
        if (row.NativeNode is not null)
            tree.SelectedNode = row.NativeNode;
        var cell = TraceLogCellValue(row, e.TryGetPosition(item, out var position) ? position.X : 0);
        var cellItem = new MenuFlyoutItem { Text = "Копировать ячейку" };
        cellItem.Click += (_, _) => CopyTextToClipboard(cell);
        var rowItem = new MenuFlyoutItem { Text = "Копировать строку" };
        rowItem.Click += (_, _) => CopyTextToClipboard(
            $"{row.Number.ToString(CultureInfo.InvariantCulture)}\t{row.TimeText}\t{row.Module}\t{row.ApiText}");
        var exportItem = new MenuFlyoutItem { Text = "Экспортировать в файл" };
        exportItem.Click += async (_, _) => await ExportTraceToFileAsync();
        var flyout = new MenuFlyout();
        flyout.Items.Add(cellItem);
        flyout.Items.Add(rowItem);
        flyout.Items.Add(exportItem);
        if (e.TryGetPosition(item, out var showPosition))
            flyout.ShowAt(item, showPosition);
        else
            flyout.ShowAt(item);
        e.Handled = true;
    }

    // Штатный экспорт текущей трассы в JSON через диалог сохранения:
    // формат собирает TraceJsonExporter из сохранённого raw-набора и
    // строк проекции; запись — только по команде пользователя.
    private async Task ExportTraceToFileAsync()
    {
        if (!HasTraceSnapshot() || _currentTraceRaw.Count == 0)
            return;
        var activeThread = GetActiveTraceThread();
        IReadOnlyList<TraceThreadLogViewModel> threadsForExport = activeThread is not null
            ? new[] { activeThread } : TraceThreads;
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
                    $"glass-trace-{_currentTraceTargetPid}{(activeThread is null ? "" : $"-t{activeThread.ThreadId}")}-{DateTime.Now:yyyyMMdd-HHmmss}.json",
                    "JSON trace (*.json)\0*.json\0All files (*.*)\0*.*\0\0", "json",
                    out var path, out var extendedError))
            {
                if (extendedError != 0)
                    StudioLog.Warn($"trace export dialog failed: extendedError={extendedError}");
                return;
            }
            var json = TraceJsonExporter.Serialize(
                _currentTraceRaw, threadsForExport,
                _currentTraceTargetPid, _currentTraceTargetHwnd, _currentTraceTargetClass);
            await Task.Run(() => File.WriteAllText(path, json, new System.Text.UTF8Encoding(false)));
            StudioLog.Info($"trace exported path=\"{path}\" entries={_currentTraceRaw.Count} thread={(activeThread is null ? "-" : activeThread.ThreadId.ToString())}");
        }
        catch (Exception ex)
        {
            StudioLog.Warn($"trace export failed: {ex.GetType().Name} (0x{ex.HResult:X8}): {ex}");
        }
    }

    private static TraceLogRowViewModel? FindTraceLogRow(DependencyObject? node)
    {
        if (node is TreeViewItem { Content: TraceLogTreeNode { Row: { } direct } })
            return direct;
        for (var current = node; current is not null && current is not TreeViewItem;
             current = VisualTreeHelper.GetParent(current))
            if (current is FrameworkElement { DataContext: TraceLogTreeNode { Row: { } row } })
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

    private async void TraceLogTree_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not TreeView tree || e.Key is not (VirtualKey.Left or VirtualKey.Right) ||
            tree.SelectedNode?.Content is not TraceLogRowViewModel row || !row.ShowExpander)
            return;
        var expand = e.Key == VirtualKey.Right;
        if (expand == row.Node.Expanded)
            return; // Let Left/Right navigate to a parent/child in the other state.
        e.Handled = true;
        try
        {
            await ToggleTraceLogNodeAsync(tree, row);
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.TraceLogTree_KeyDown", ex);
        }
    }

    private void TraceLogTree_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TreeView tree)
            return;
        if (ReferenceEquals(_selectedTraceLogTree, tree))
            SetSelectedTraceLogRow(null, null);
        _traceLogTreeVersions[tree] = _traceLogTreeVersions.GetValueOrDefault(tree) + 1;
        CancelTraceLogAnimation(tree);
        if (!_traceLogAnimating.Contains(tree))
            _traceLogTreeVersions.Remove(tree);
        foreach (var pair in _traceLogScrollOwners.Where(pair => ReferenceEquals(pair.Value, tree)).ToList())
        {
            pair.Key.ViewChanged -= TraceLogScroll_ViewChanged;
            _traceLogScrollOwners.Remove(pair.Key);
        }
    }

    private void EnsureTraceLogScrollSync(TreeView tree)
    {
        var scroll = FindDescendant<ScrollViewer>(tree);
        if (scroll is null)
            return;
        if (_traceLogScrollOwners.TryGetValue(scroll, out var oldTree) &&
            !ReferenceEquals(oldTree, tree))
        {
            scroll.ViewChanged -= TraceLogScroll_ViewChanged;
            _traceLogScrollOwners.Remove(scroll);
        }
        if (!_traceLogScrollOwners.ContainsKey(scroll))
        {
            _traceLogScrollOwners.Add(scroll, tree);
            scroll.ViewChanged += TraceLogScroll_ViewChanged;
        }
        SyncTraceLogHeaderScroll(tree, scroll);
    }

    private void SyncTraceLogHeaderScroll(TreeView tree, ScrollViewer? scroll = null)
    {
        scroll ??= FindDescendant<ScrollViewer>(tree);
        var header = FindTraceLogHeaderScroll(tree);
        if (scroll is null || header is null)
            return;
        // Никакого синхронного UpdateLayout: метод зовётся из ViewChanged
        // скролла дерева и из конца RebuildTraceTree, то есть вокруг прохода
        // раскладки. Принудительный вложенный проход оттуда ломал нативное
        // измерение (E_FAIL из MeasureOverride хоста вкладок). ChangeView
        // без этого работает: шапка раскладывается обычным ближайшим тиком.
        // ChangeView тоже не синхронно: метод зовётся из ViewChanged во
        // время манипуляции скроллом дерева; синхронное движение второго
        // скроллера оттуда — реентрантность нативной прокрутки. Ставим на
        // Low-приоритет и читаем смещение к моменту исполнения (актуальное).
        DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () =>
            {
                if (!scroll.IsLoaded || !header.IsLoaded)
                    return;
                var horizontalOffset = Math.Max(0, scroll.HorizontalOffset);
                if (Math.Abs(header.HorizontalOffset - horizontalOffset) > 0.5)
                    header.ChangeView(horizontalOffset, null, null, disableAnimation: true);
            });
    }

    private void TraceLogScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (sender is ScrollViewer scroll &&
            _traceLogScrollOwners.TryGetValue(scroll, out var tree))
            SyncTraceLogHeaderScroll(tree, scroll);
    }

    private void RebuildTraceTree(TreeView tree, TraceThreadLogViewModel thread)
    {
        var scroll = FindDescendant<ScrollViewer>(tree);
        var oldOffset = scroll?.VerticalOffset ?? 0;
        var oldHorizontalOffset = scroll?.HorizontalOffset ?? 0;
        _traceLogTreeVersions[tree] = _traceLogTreeVersions.GetValueOrDefault(tree) + 1;
        CancelTraceLogAnimation(tree);
        foreach (var row in thread.Rows)
        {
            row.AnimationOffsetY = 0;
            row.AnimationOpacity = 1;
        }
        _suppressTraceTreeEvents.Add(tree);
        try
        {
            tree.RootNodes.Clear();
            foreach (var row in thread.RootRows)
                tree.RootNodes.Add(BuildTraceNativeNode(row));
            // Не форсим синхронный layout на свежем дереве (старый офсет 0):
            // UpdateLayout по тысячам раскрытых узлов — главный тормоз Apply
            // на больших Scroll-трассах. Офсет восстанавливаем только там,
            // где был реальный прокрут (пересборка при смене языка и т.п.).
            if (scroll is not null &&
                (Math.Abs(oldOffset) > 0.5 || Math.Abs(oldHorizontalOffset) > 0.5))
            {
                tree.UpdateLayout();
                if (Math.Abs(scroll.VerticalOffset - oldOffset) > 0.5 ||
                    Math.Abs(scroll.HorizontalOffset - oldHorizontalOffset) > 0.5)
                    scroll.ChangeView(oldHorizontalOffset, oldOffset, null, disableAnimation: true);
            }
        }
        finally
        {
            _suppressTraceTreeEvents.Remove(tree);
            if (!_traceLogAnimating.Contains(tree))
                _traceLogTreeVersions.Remove(tree);
        }
        EnsureTraceLogScrollSync(tree);
        StudioLog.Info($"trace tree rebuilt thread={thread.ThreadId} rootRows={thread.RootRows.Count} rootNodes={tree.RootNodes.Count}");
    }

    private static TreeViewNode BuildTraceNativeNode(TraceLogRowViewModel row)
    {
        var native = new TraceLogTreeNode(row);
        row.NativeNode = native;
        foreach (var child in row.Children)
            native.Children.Add(BuildTraceNativeNode(child));
        // Leaves are not expandable even though their model defaults to
        // Expanded=true; this keeps native Left/Right navigation predictable.
        native.IsExpanded = row.Node.Expanded && row.ShowExpander;
        return native;
    }

    private void ClearTraceThreads()
    {
        SetSelectedTraceLogRow(null, null);
        // A capture can replace the models while a frame loop is awaiting
        // Task.Delay. Invalidate that loop before dropping its owner thread.
        foreach (var tree in _traceLogAnimationCancellation.Keys.ToList())
        {
            _traceLogTreeVersions[tree] = _traceLogTreeVersions.GetValueOrDefault(tree) + 1;
            CancelTraceLogAnimation(tree);
        }
        foreach (var scroll in _traceLogScrollOwners.Keys.ToList())
            scroll.ViewChanged -= TraceLogScroll_ViewChanged;
        _traceLogScrollOwners.Clear();
        TraceThreads.Clear();
        _currentTraceRaw = [];
        UpdateTraceUiState();
    }

    private void CancelTraceLogAnimation(TreeView tree)
    {
        // Rebuild/unload can interrupt the frame loop between native and
        // model updates. Commit the requested state first so the next tree
        // construction does not resurrect the old expanded/collapsed branch.
        if (_traceLogAnimationTargets.TryGetValue(tree, out var target))
        {
            target.Row.Node.Expanded = target.Expanded;
            target.Row.NotifyExpansionChanged();
            if (target.Row.Owner is not null)
                UpdateTraceRowStripes(target.Row.Owner);
        }
        if (_traceLogAnimationCancellation.TryGetValue(tree, out var cancellation))
            cancellation.Cancel();
    }

    private async void TraceLogExpander_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not TraceLogNode node ||
            node.ViewRow is not { } row || row.Owner is null)
            return;
        var tree = FindAncestor<TreeView>(button);
        if (tree is null)
            return;
        try
        {
            await ToggleTraceLogNodeAsync(tree, row);
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.TraceLogExpander_Click", ex);
        }
    }

    private async Task ToggleTraceLogNodeAsync(TreeView tree, TraceLogRowViewModel row)
    {
        if (row.Owner is null || !_traceLogAnimating.Add(tree))
            return;
        using var cancellation = new CancellationTokenSource();
        _traceLogAnimationCancellation[tree] = cancellation;
        try
        {
            await AnimateTraceLogToggleAsync(tree, row, cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            // Rebuild/unload cancels the frame loop; the animation finally
            // block still restores row properties and commits a consistent state.
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.ToggleTraceLogNodeAsync", ex);
        }
        finally
        {
            if (_traceLogAnimationCancellation.TryGetValue(tree, out var current) &&
                ReferenceEquals(current, cancellation))
                _traceLogAnimationCancellation.Remove(tree);
            _traceLogAnimationTargets.Remove(tree);
            _traceLogAnimating.Remove(tree);
            _traceLogTreeVersions.Remove(tree);
        }
    }

    private async Task AnimateTraceLogToggleAsync(
        TreeView tree, TraceLogRowViewModel row, CancellationToken cancellationToken)
    {
        var expanding = !row.Node.Expanded;
        _traceLogAnimationTargets[tree] = (row, expanding);
        var before = GetVisibleTraceRows(row.Owner!);
        var oldExpanded = row.Node.Expanded;
        row.Node.Expanded = expanding;
        var after = GetVisibleTraceRows(row.Owner!);
        row.Node.Expanded = oldExpanded;
        // Use the target projection immediately so following rows already have
        // the correct stripe while their transforms animate into place.
        UpdateTraceRowStripes(row.Owner!, after);

        var beforeSet = before.ToHashSet();
        var afterSet = after.ToHashSet();
        var added = after.Where(item => !beforeSet.Contains(item)).ToList();
        var removed = before.Where(item => !afterSet.Contains(item)).ToList();
        var addedSet = added.ToHashSet();
        var removedSet = removed.ToHashSet();
        var union = before.Concat(after).Distinct().ToList();
        var beforeIndex = before.Select((item, index) => (item, index))
            .ToDictionary(pair => pair.item, pair => pair.index);
        var afterIndex = after.Select((item, index) => (item, index))
            .ToDictionary(pair => pair.item, pair => pair.index);
        var startOffsets = new Dictionary<TraceLogRowViewModel, double>(union.Count);
        var targetOffsets = new Dictionary<TraceLogRowViewModel, double>(union.Count);

        foreach (var item in union)
        {
            var start = 0d;
            var target = 0d;
            if (expanding && beforeSet.Contains(item))
            {
                // Native expand inserts rows and moves following containers.
                // Counter-translate them so their visual position stays put.
                var shift = added.Count(addedRow => afterIndex[addedRow] < afterIndex[item])
                            * TraceLogRowViewModel.RowHeight;
                start = -shift;
            }
            else if (!expanding && afterSet.Contains(item))
            {
                // Native collapse removes rows at the end of the animation.
                // Move following rows to the same final positions meanwhile.
                var shift = removed.Count(removedRow => beforeIndex[removedRow] < beforeIndex[item])
                            * TraceLogRowViewModel.RowHeight;
                target = -shift;
            }
            startOffsets[item] = start;
            targetOffsets[item] = target;
            item.AnimationOffsetY = start;
            item.AnimationOpacity = expanding && addedSet.Contains(item) ? 0 : 1;
        }

        var nativeApplied = false;
        var version = _traceLogTreeVersions.GetValueOrDefault(tree);
        try
        {
            if (expanding)
            {
                SetTraceNodeExpanded(tree, row, expanded: true);
                nativeApplied = true;
                tree.UpdateLayout();
                await AnimateTraceLogRowsAsync(union, startOffsets, targetOffsets,
                    addedSet, removedSet, expanding, cancellationToken);
            }
            else
            {
                await AnimateTraceLogRowsAsync(union, startOffsets, targetOffsets,
                    addedSet, removedSet, expanding, cancellationToken);
                SetTraceNodeExpanded(tree, row, expanded: false);
                nativeApplied = true;
                tree.UpdateLayout();
            }
        }
        finally
        {
            var stale = _traceLogTreeVersions.GetValueOrDefault(tree) != version;
            if (!stale)
            {
                try
                {
                    if (!nativeApplied)
                        SetTraceNodeExpanded(tree, row, expanding);
                    tree.UpdateLayout();
                }
                catch (Exception ex)
                {
                    App.LogCrash("MainWindow.AnimateTraceLogToggleAsync.finalize", ex);
                }
            }
            foreach (var item in union)
            {
                item.AnimationOffsetY = 0;
                item.AnimationOpacity = 1;
            }
            row.NotifyExpansionChanged();
        }
    }

    private static async Task AnimateTraceLogRowsAsync(
        IReadOnlyList<TraceLogRowViewModel> rows,
        IReadOnlyDictionary<TraceLogRowViewModel, double> startOffsets,
        IReadOnlyDictionary<TraceLogRowViewModel, double> targetOffsets,
        HashSet<TraceLogRowViewModel> added,
        HashSet<TraceLogRowViewModel> removed,
        bool expanding,
        CancellationToken cancellationToken)
    {
        if (!TraceLogAnimationsEnabled())
            return;
        const int durationMs = 180;
        const int frameMs = 16;
        var startTicks = Environment.TickCount64;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var elapsed = Environment.TickCount64 - startTicks;
            var linear = Math.Min(1d, elapsed / (double)durationMs);
            var eased = 1 - Math.Pow(1 - linear, 3);
            foreach (var row in rows)
            {
                var start = startOffsets[row];
                var target = targetOffsets[row];
                row.AnimationOffsetY = start + (target - start) * eased;
                if (added.Contains(row))
                    row.AnimationOpacity = expanding ? eased : 1;
                else if (removed.Contains(row))
                    row.AnimationOpacity = expanding ? 1 : 1 - eased;
            }
            if (linear >= 1)
                break;
            await Task.Delay(frameMs, cancellationToken);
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

    private void SetTraceNodeExpanded(TreeView tree, TraceLogRowViewModel row, bool expanded)
    {
        var native = row.NativeNode;
        var scroll = FindDescendant<ScrollViewer>(tree);
        var offsetBefore = scroll?.VerticalOffset ?? 0;
        var anchorBefore = native is null ? null : tree.ContainerFromNode(native) as FrameworkElement;
        var anchorYBefore = anchorBefore is null || scroll is null
            ? null : TraceLogContentOffset(anchorBefore, scroll);
        _suppressTraceTreeEvents.Add(tree);
        try
        {
            if (native is not null)
            {
                // Close is already a child in the native hierarchy. Expand and
                // collapse the node only; never insert/remove a second visual
                // sibling behind the native TreeView's back.
                if (expanded)
                {
                    if (!native.IsExpanded)
                        tree.Expand(native);
                }
                else
                {
                    if (native.IsExpanded)
                        tree.Collapse(native);
                }
            }
            row.Node.Expanded = expanded;
            row.NotifyExpansionChanged();
            if (row.Owner is not null)
                UpdateTraceRowStripes(row.Owner);
            tree.UpdateLayout();
            var anchorAfter = native is null ? null : tree.ContainerFromNode(native) as FrameworkElement;
            RestoreTraceLogScroll(scroll, offsetBefore, anchorAfter, anchorYBefore);
        }
        finally
        {
            _suppressTraceTreeEvents.Remove(tree);
        }
    }

    private static double? TraceLogContentOffset(FrameworkElement element, ScrollViewer scroll)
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

    private static void RestoreTraceLogScroll(ScrollViewer? scroll, double offsetBefore,
        FrameworkElement? anchorAfter, double? anchorYBefore)
    {
        if (scroll is null)
            return;
        var horizontalBefore = scroll.HorizontalOffset;
        scroll.UpdateLayout();
        if (anchorAfter is not null && anchorYBefore is double beforeY &&
            TraceLogContentOffset(anchorAfter, scroll) is double afterY)
        {
            var target = offsetBefore + afterY - beforeY;
            if (Math.Abs(scroll.VerticalOffset - target) > 0.5 ||
                Math.Abs(scroll.HorizontalOffset - horizontalBefore) > 0.5)
                scroll.ChangeView(horizontalBefore, target, null, disableAnimation: true);
            return;
        }
        if (Math.Abs(scroll.VerticalOffset - offsetBefore) > 0.5 ||
            Math.Abs(scroll.HorizontalOffset - horizontalBefore) > 0.5)
            scroll.ChangeView(horizontalBefore, offsetBefore, null, disableAnimation: true);
    }

    private void TraceLogTree_Expanding(TreeView sender, TreeViewExpandingEventArgs args)
    {
        if (_suppressTraceTreeEvents.Contains(sender) || _traceLogAnimating.Contains(sender) ||
            args.Node.Content is not TraceLogRowViewModel row)
            return;
        SetTraceNodeExpanded(sender, row, expanded: true);
    }

    private void TraceLogTree_Collapsed(TreeView sender, TreeViewCollapsedEventArgs args)
    {
        if (_suppressTraceTreeEvents.Contains(sender) || _traceLogAnimating.Contains(sender) ||
            args.Node.Content is not TraceLogRowViewModel row)
            return;
        SetTraceNodeExpanded(sender, row, expanded: false);
    }

    private void TraceLogTree_SelectionChanged(TreeView sender, TreeViewSelectionChangedEventArgs args)
    {
        var row = sender.SelectedNode?.Content as TraceLogRowViewModel;
        SetSelectedTraceLogRow(sender, row);
        if (row is not null)
            ShowTraceLogRow(row);
    }

    private async void TraceLogTree_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is not TreeView tree)
            return;
        var row = TraceRowFromTreeSource(tree, e.OriginalSource as DependencyObject) ??
                  tree.SelectedNode?.Content as TraceLogRowViewModel;
        if (row is not null)
        {
            SetSelectedTraceLogRow(tree, row);
            await ShowCallDetailsDialogAsync(row);
        }
    }

    private static TraceLogRowViewModel? TraceRowFromTreeSource(TreeView tree, DependencyObject? source)
    {
        var item = source as TreeViewItem ?? (source is null ? null : FindAncestor<TreeViewItem>(source));
        if (item is not null && tree.NodeFromContainer(item) is { } node)
            return node.Content as TraceLogRowViewModel;
        return null;
    }

    private void ShowTraceLogRow(TraceLogRowViewModel row)
    {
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
                 "DrawThemeBackground" or "DrawThemeBackgroundEx" or
                 "DrawThemeText" or "DrawThemeTextEx" or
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
                // source-DC argument is not recorded); the theme text/background
                // APIs store their second argument, the HDC, after the theme
                // handle, which the ring entry does not carry.
                if (entry.Hdc != 0)
                    parts.Add(FormatTraceHandle(entry.Hdc));
                break;
            case "CreateRectRgn" or "OffsetRgn" or "CreateSolidBrush" or
                 "GetSysColor" or "GetSysColorBrush" or "GetStockObject" or
                 "GetThemeColor" or "GdiFlush" or "GetObjectW" or
                 "EndBufferedPaint" or "BufferedPaintClear" or
                 "BufferedPaintSetAlpha" or "SetSystemVisualStyle":
                break;
            default:
                if (entry.Hwnd != 0)
                    parts.Add(FormatTraceHandle(entry.Hwnd));
                break;
        }
        if (!string.IsNullOrEmpty(entry.Text))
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
            // rop продюсеры пишут в Part; показываем имя, как API Monitor.
            parts.Add(RopName((uint)entry.Part) ?? entry.Part.ToString(CultureInfo.InvariantCulture));
        }
        else if (name == "FillRect" && entry.ObjectHandle != 0)
            parts.Add(FormatTraceHandle(unchecked((long)entry.ObjectHandle)));
        else if (entry.Color != 0 || name is "SetBkColor" or "SetTextColor" or "SetDCBrushColor")
            // COLORREF — в hex-представлении, как принято.
            parts.Add($"0x{entry.Color:X}");
        if ((entry.Part != 0 || entry.State != 0) && name is not ("BitBlt" or "PatBlt" or "StretchBlt" or "BeginPaint"))
        {
            // Индексы с именованными значениями показываем именем, как API Monitor.
            var partText = name switch
            {
                "GetSysColor" or "GetSysColorBrush" => ColorIndexName(entry.Part) ?? entry.Part.ToString(CultureInfo.InvariantCulture),
                "GetStockObject" => StockObjectName(entry.Part) ?? entry.Part.ToString(CultureInfo.InvariantCulture),
                "SetBkMode" => BkModeName(entry.Part) ?? entry.Part.ToString(CultureInfo.InvariantCulture),
                _ => entry.Part.ToString(CultureInfo.InvariantCulture),
            };
            parts.Add(partText);
            parts.Add(entry.State.ToString(CultureInfo.InvariantCulture));
        }
        return parts.Count == 0 ? name : $"{name} ({string.Join(", ", parts)})";
    }

    // Двойной клик по вызову — та же таблица параметров, что в карточке
    // «Параметры API», в диалоге «Выбранный вызов» (патч-конструктор
    // открывается из верхнего списка трассы, а не из снимка трассы).

    private async Task ShowCallDetailsDialogAsync(TraceLogRowViewModel logRow)
    {
        var entry = logRow.Raw;
        // Та же таблица, что в карточке «Параметры API»: строки
        // «имя — значение» строим кодом (без DataTemplate и без
        // Application.Current.Resources: стили живут в Grid.Resources
        // корня окна, lookup оттуда возвращает null и ронял студию).
        var panel = new StackPanel { Spacing = 2 };
        foreach (var param in BuildCallParamRows(entry))
        {
            var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var nameText = new TextBlock
            {
                Text = param.Name,
                FontSize = 12,
                Opacity = 0.7,
            };
            nameText.SetValue(Grid.ColumnProperty, 0);
            nameText.VerticalAlignment = VerticalAlignment.Center;
            var valueText = new TextBlock
            {
                Text = param.Value,
                FontSize = 12,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                TextWrapping = TextWrapping.Wrap,
            };
            valueText.SetValue(Grid.ColumnProperty, 1);
            valueText.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(nameText);
            row.Children.Add(valueText);
            panel.Children.Add(row);
        }
        var dialog = new ContentDialog
        {
            Title = T("Call_Title"),
            Content = panel,
            PrimaryButtonText = T("Dlg_Close"),
            XamlRoot = Content.XamlRoot,
        };
        await dialog.ShowAsync();
    }

    // Параметры записи кольца по сигнатуре API: имена и число строк — как у
    // выбранного вызова (DrawTextW — hdc/lprc/format, а не generic Part/State
    // из слотов записи). Значения берутся из тех же полей, что разбирает
    // FormatTraceLogApi; слоты Part/State/Color у разных API несут разные
    // параметры (format у DrawText*, fuOptions у ExtTextOut*, rop у BitBlt,
    // nIndex у GetSysColor*, ...), поэтому строки строятся switch'ем по API,
    // а не дампом ненулевых полей. Параметры, которых нет в записи (текст,
    // hTheme, dwTime, ...), строк не получают. Финальная строка «return» —
    // значение возврата, не параметр. Нулевые слоты пропускаются (как в
    // строке лога), кроме return.
    // Table captions are deliberately hardcoded English, independent of the
    // Studio language selected by the user.
    // Именованные значения индексов (как в API Monitor): список показывает
    // имя, карточка — имя с числовым индексом в скобках.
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
        0 or 1 or 2 or 3 or 4 or 5 or 18 => "OBJ_BRUSH (2)",
        6 or 7 or 8 or 19 => "OBJ_PEN (1)",
        10 or 11 or 12 or 13 or 14 or 16 or 17 => "OBJ_FONT (6)",
        15 => "OBJ_PAL (5)",
        _ => null
    };

    private static string? ObjectTypeNameForCreation(string apiName, TraceRawEntry entry) => apiName switch
    {
        "CreateSolidBrush" or "GetSysColorBrush" => "OBJ_BRUSH (2)",
        "CreateCompatibleBitmap" => "OBJ_BITMAP (7)",
        "CreateRectRgn" or "CreateRectRgnIndirect" => "OBJ_REGION (8)",
        "CreateCompatibleDC" => "OBJ_MEMDC (11)",
        "CreatePen" => "OBJ_PEN (1)",
        "CreateFontW" => "OBJ_FONT (6)",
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

    private static List<CallParamRow> BuildCallParamRows(TraceRawEntry entry,
        IReadOnlyDictionary<uint, TraceLogRowViewModel>? objectMap = null)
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
        void HexColor(string paramName, long value, bool force = false)
        {
            // force — COLORREF-аргумент API всегда показывается, включая
            // чёрный 0 (без force строка цвета пропадала целиком).
            if (force || value != 0)
                rows.Add(new() { Name = paramName, Value = $"0x{unchecked((uint)value):X}", ColorRef = unchecked((uint)value) });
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
            var ropName = RopName(unchecked((uint)rop));
            rows.Add(new()
            {
                Name = paramName,
                Value = ropName is null
                    ? rop.ToString(CultureInfo.InvariantCulture)
                    : $"{ropName} ({unchecked((uint)rop)})"
            });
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
        void Rect(string paramName)
        {
            if (entry.RectPointer != 0 || entry.Left != 0 || entry.Top != 0 || entry.Right != 0 || entry.Bottom != 0)
            {
                // Родитель — хэндл/указатель переменной вызывающего (или
                // числовой кортеж для скалярных координат); разворот
                // показывает составляющие и производные ширину/высоту.
                rows.Add(new()
                {
                    Name = paramName,
                    Value = entry.RectPointer != 0
                        ? FormatTraceHandle(unchecked((long)entry.RectPointer))
                        : $"({entry.Left}, {entry.Top}, {entry.Right}, {entry.Bottom})",
                    Children =
                    {
                        new() { Name = "left", Value = entry.Left.ToString(CultureInfo.InvariantCulture) },
                        new() { Name = "top", Value = entry.Top.ToString(CultureInfo.InvariantCulture) },
                        new() { Name = "right", Value = entry.Right.ToString(CultureInfo.InvariantCulture) },
                        new() { Name = "bottom", Value = entry.Bottom.ToString(CultureInfo.InvariantCulture) },
                        new() { Name = "width", Value = (entry.Right - entry.Left).ToString(CultureInfo.InvariantCulture) },
                        new() { Name = "height", Value = (entry.Bottom - entry.Top).ToString(CultureInfo.InvariantCulture) },
                    }
                });
            }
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
                row.Children.Add(new() { Name = "type", Value = "OBJ_BRUSH (2)" });
                row.Children.Add(new() { Name = "style", Value = "BS_SOLID (0)" });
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
                    row.Children.Add(new() { Name = "type", Value = "OBJ_BRUSH (2)" });
                    row.Children.Add(new() { Name = "style", Value = "BS_SOLID (0)" });
                    row.Children.Add(new() { Name = "color", Value = $"0x{unchecked((uint)raw.Color):X}", ColorRef = unchecked((uint)raw.Color) });
                    return true;
                case "GetSysColorBrush":
                    row.Children.Add(new() { Name = "type", Value = "OBJ_BRUSH (2)" });
                    row.Children.Add(new() { Name = "nIndex", Value = ColorIndexName(raw.Part) is { } colorIndex ? $"{colorIndex} ({raw.Part})" : raw.Part.ToString(CultureInfo.InvariantCulture) });
                    return true;
                case "GetStockObject":
                {
                    var any = false;
                    if (StockObjectTypeName(raw.Part) is { } stockTypeName)
                    {
                        row.Children.Add(new() { Name = "type", Value = stockTypeName });
                        any = true;
                    }
                    if (raw.Part is 6 or 7 or 8)
                    {
                        row.Children.Add(new() { Name = "style", Value = raw.Part == 8 ? "PS_NULL (5)" : "PS_SOLID (0)" });
                        any = true;
                    }
                    if (raw.Part == 5)
                    {
                        // NULL_BRUSH: кисть без заливки, цвета нет.
                        row.Children.Add(new() { Name = "style", Value = "BS_NULL (1)" });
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
                    row.Children.Add(new() { Name = "type", Value = "OBJ_PEN (1)" });
                    row.Children.Add(new() { Name = "style", Value = PenStyleName(raw.Part) is { } penStyle ? $"{penStyle} ({raw.Part})" : raw.Part.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "width", Value = raw.State.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "color", Value = $"0x{unchecked((uint)raw.Color):X}", ColorRef = unchecked((uint)raw.Color) });
                    return true;
                case "CreateFontW":
                    row.Children.Add(new() { Name = "type", Value = "OBJ_FONT (6)" });
                    row.Children.Add(new() { Name = "height", Value = raw.Part.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "weight", Value = raw.State.ToString(CultureInfo.InvariantCulture) });
                    if (!string.IsNullOrEmpty(raw.Text))
                        row.Children.Add(new() { Name = "faceName", Value = EscapeTraceText(raw.Text) });
                    return true;
                case "CreateCompatibleBitmap":
                    row.Children.Add(new() { Name = "type", Value = "OBJ_BITMAP (7)" });
                    row.Children.Add(new() { Name = "width", Value = (raw.Right - raw.Left).ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "height", Value = (raw.Bottom - raw.Top).ToString(CultureInfo.InvariantCulture) });
                    return true;
                case "CreateRectRgn":
                    row.Children.Add(new() { Name = "type", Value = "OBJ_REGION (8)" });
                    row.Children.Add(new() { Name = "left", Value = raw.Left.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "top", Value = raw.Top.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "right", Value = raw.Right.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "bottom", Value = raw.Bottom.ToString(CultureInfo.InvariantCulture) });
                    return true;
                case "CreateCompatibleDC":
                    row.Children.Add(new() { Name = "type", Value = "OBJ_MEMDC (11)" });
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
                1 => "OBJ_BRUSH (2)",
                2 => "OBJ_PEN (1)",
                3 => "OBJ_EXTPEN",
                4 => "OBJ_FONT (6)",
                5 => "OBJ_BITMAP (7)",
                6 => "OBJ_REGION (8)",
                7 => "OBJ_MEMDC (11)",
                8 => "OBJ_DC",
                9 => "OBJ_PAL (5)",
                10 => entry.Bottom != 0 ? $"OBJ ({entry.Bottom})" : "OBJ_UNKNOWN",
                _ => $"OBJ_KIND {entry.Left}"
            };
            row.Children.Add(new() { Name = "type", Value = typeName });
            switch (entry.Left)
            {
                case 1:
                {
                    // Тип кисти (стиль) задаёт смысл поля цвета: у узорных
                    // кистей там хэндл растрового образа — образца цвета нет,
                    // показываем тип узора (строка style) и хэндл образа;
                    // у BS_INDEXED — индекс палитры; у BS_NULL цвета нет.
                    row.Children.Add(new() { Name = "style", Value = BrushStyleName(entry.State) is { } brushStyle ? $"{brushStyle} ({entry.State})" : entry.State.ToString(CultureInfo.InvariantCulture) });
                    if (entry.State == 2)
                    {
                        row.Children.Add(new() { Name = "hatch", Value = HatchStyleName(entry.Top) is { } hatchName ? $"{hatchName} ({entry.Top})" : entry.Top.ToString(CultureInfo.InvariantCulture) });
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
                    row.Children.Add(new() { Name = "style", Value = PenStyleName(entry.State) is { } penStyle ? $"{penStyle} ({entry.State})" : entry.State.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "width", Value = entry.Top.ToString(CultureInfo.InvariantCulture) });
                    if (entry.Left == 3 && entry.Bottom != 0)
                        row.Children.Add(new() { Name = "hatch", Value = HatchStyleName(entry.Bottom) is { } penHatch ? $"{penHatch} ({entry.Bottom})" : entry.Bottom.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "color", Value = $"0x{unchecked((uint)entry.Color):X}", ColorRef = unchecked((uint)entry.Color) });
                    break;
                case 4:
                    row.Children.Add(new() { Name = "height", Value = entry.Top.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "weight", Value = entry.Right.ToString(CultureInfo.InvariantCulture) });
                    row.Children.Add(new() { Name = "charSet", Value = CharSetName(entry.Bottom) is { } charSetName ? $"{charSetName} ({entry.Bottom})" : entry.Bottom.ToString(CultureInfo.InvariantCulture) });
                    if (!string.IsNullOrEmpty(entry.Text))
                        row.Children.Add(new() { Name = "faceName", Value = EscapeTraceText(entry.Text) });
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
                rows.Add(new() { Name = "text",
                                 Value = EscapeTraceText(entry.Text) + (entry.TextLength > entry.Text.Length ? "…" : "") });
        }

        switch (name)
        {
            case "BeginPaint":
                Handle("hWnd", entry.Hwnd);
                // Поля PAINTSTRUCT: hdc, fErase, rcPaint, fIncUpdate;
                // fErase/fIncUpdate проба пакует битами в state.
                Handle("hdc", entry.Hdc);
                rows.Add(new() { Name = "fErase", Value = (entry.State & 1) != 0 ? "TRUE (1)" : "FALSE (0)" });
                Rect("rcPaint");
                rows.Add(new() { Name = "fIncUpdate", Value = (entry.State & 2) != 0 ? "TRUE (1)" : "FALSE (0)" });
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
                        Children = { new() { Name = "type", Value = "OBJ_MEMDC (11)" } }
                    });
                }
                break;
            case "DeleteDC":
                Handle("hDC", entry.Hdc);
                break;
            case "DrawThemeBackground":
            case "DrawThemeBackgroundEx":
                Handle("hdc", entry.Hdc);
                Dec("iPartId", entry.Part);
                Dec("iStateId", entry.State);
                Rect("prc");
                break;
            case "DrawThemeText":
            case "DrawThemeTextEx":
                Handle("hdc", entry.Hdc);
                Text();
                Dec("iPartId", entry.Part);
                Dec("iStateId", entry.State);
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
                Handle("hdc", entry.Hdc);
                Rect("lpRect");
                Dec("flags", entry.Part);
                break;
            case "SetBkMode":
                Handle("hdc", entry.Hdc);
                rows.Add(new()
                {
                    Name = "mode",
                    Value = BkModeName(entry.Part) is { } modeName
                        ? $"{modeName} ({entry.Part})"
                        : entry.Part.ToString(CultureInfo.InvariantCulture)
                });
                break;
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
                    rows.Add(new()
                    {
                        Name = "crColor",
                        Value = $"0x{unchecked((uint)entry.Color):X}",
                        ColorRef = unchecked((uint)entry.Color)
                    });
                }
                break;
            case "CreatePen":
            {
                var styleName = PenStyleName(entry.Part);
                rows.Add(new()
                {
                    Name = "iStyle",
                    Value = styleName is null
                        ? entry.Part.ToString(CultureInfo.InvariantCulture)
                        : $"{styleName} ({entry.Part})"
                });
                rows.Add(new() { Name = "cWidth", Value = entry.State.ToString(CultureInfo.InvariantCulture) });
                HexColor("color", entry.Color, force: true);
                break;
            }
            case "CreateFontW":
                rows.Add(new() { Name = "cHeight", Value = entry.Part.ToString(CultureInfo.InvariantCulture) });
                rows.Add(new() { Name = "cWeight", Value = entry.State.ToString(CultureInfo.InvariantCulture) });
                if (!string.IsNullOrEmpty(entry.Text))
                    rows.Add(new() { Name = "faceName", Value = EscapeTraceText(entry.Text) });
                break;
            case "GetSysColor":
            {
                var colorName = ColorIndexName(entry.Part);
                var row = new CallParamRow
                {
                    Name = "nIndex",
                    Value = colorName is null
                        ? entry.Part.ToString(CultureInfo.InvariantCulture)
                        : $"{colorName} ({entry.Part})"
                };
                row.Children.Add(new() { Name = "index", Value = entry.Part.ToString(CultureInfo.InvariantCulture) });
                if (entry.ReturnValue != 0)
                    row.Children.Add(new()
                    {
                        Name = "color",
                        Value = $"0x{unchecked((uint)entry.ReturnValue):X}",
                        ColorRef = unchecked((uint)entry.ReturnValue)
                    });
                rows.Add(row);
                break;
            }
            case "GetSysColorBrush":
            {
                var colorName = ColorIndexName(entry.Part);
                rows.Add(new()
                {
                    Name = "nIndex",
                    Value = colorName is null
                        ? entry.Part.ToString(CultureInfo.InvariantCulture)
                        : $"{colorName} ({entry.Part})",
                    Children =
                    {
                        new() { Name = "index", Value = entry.Part.ToString(CultureInfo.InvariantCulture) },
                        new() { Name = "type", Value = "OBJ_BRUSH (2)" },
                    }
                });
                break;
            }
            case "GetStockObject":
            {
                var stockName = StockObjectName(entry.Part);
                var row = new CallParamRow
                {
                    Name = "fnObject",
                    Value = stockName is null
                        ? entry.Part.ToString(CultureInfo.InvariantCulture)
                        : $"{stockName} ({entry.Part})"
                };
                row.Children.Add(new() { Name = "index", Value = entry.Part.ToString(CultureInfo.InvariantCulture) });
                if (StockObjectTypeName(entry.Part) is { } stockType)
                    row.Children.Add(new() { Name = "type", Value = stockType });
                // Стоковые солидные кисти/перья имеют фиксированный цвет:
                // показываем его параметром color с образцом.
                if (StockBrushColorOf(entry.Part) is { } brushColor)
                    row.Children.Add(new()
                    {
                        Name = "color",
                        Value = $"0x{brushColor:X}",
                        ColorRef = brushColor
                    });
                rows.Add(row);
                break;
            }
            case "GetThemeColor":
                Dec("iPartId", entry.Part);
                Dec("iStateId", entry.State);
                HexColor("color", entry.Color);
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
        var returnRow = new CallParamRow { Name = "return", Value = FormatTraceHandle(entry.ReturnValue) };
        // У создающих вызовов без отдельной строки объекта разворот строки
        // return показывает тип созданного объекта; поля создания уже
        // показаны своими строками выше.
        if (objectMap is not null && entry.ReturnValue != 0 &&
            ObjectTypeNameForCreation(name, entry) is { } returnType &&
            name is not ("GetSysColor" or "GetSysColorBrush" or "GetStockObject" or "CreateSolidBrush" or "CreateCompatibleDC"))
            returnRow.Children.Add(new() { Name = "type", Value = returnType });
        rows.Add(returnRow);
        for (var i = 0; i < rows.Count; i++)
            rows[i].IsAltRow = i % 2 == 1;
        return rows;
    }

    private async Task ShowHookEditDialogAsync(TraceEventViewModel vm)
    {
        var spec = GlassPatchCatalog.FindHook(vm.Api);
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = vm.Api, FontFamily = new FontFamily("Cascadia Mono, Consolas") });
        panel.Children.Add(new TextBlock { Text = vm.Caller, Opacity = 0.8 });
        ComboBox? modeBox = null;
        if (spec?.Kind == "fill")
        {
            modeBox = new ComboBox
            {
                ItemsSource = vm.BackgroundModes,
                SelectedItem = vm.Mode ?? SelectedText(TraceModeCombo) ?? "black",
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            panel.Children.Add(modeBox);
        }
        CheckBox? alphaBox = null;
        if (vm.ShowAlphaToggle)
        {
            alphaBox = new CheckBox { Content = "alphaText", IsChecked = vm.AlphaText };
            panel.Children.Add(alphaBox);
        }
        var dialog = new ContentDialog
        {
            Title = T("Trace_HookEditTitle"),
            Content = panel,
            PrimaryButtonText = T("Dlg_Save"),
            CloseButtonText = T("Dlg_Cancel"),
            XamlRoot = Content.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;
        if (modeBox?.SelectedItem is string mode)
            vm.Mode = mode;
        if (alphaBox is not null)
            vm.AlphaText = alphaBox.IsChecked == true;
    }
}
