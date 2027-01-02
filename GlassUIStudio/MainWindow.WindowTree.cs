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


    // Этап 3: окно уже 1000px — инспектор сворачивается в выдвижную панель.
    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        ApplyInspectorWidth(e.NewSize.Width);

    private void InspectorToggle_Click(object sender, RoutedEventArgs e)
    {
        _inspectorShownNarrow = !_inspectorShownNarrow;
        ApplyInspectorWidth(RootGrid.ActualWidth);
    }

    private void ApplyInspectorWidth(double width)
    {
        var narrow = width > 0 && width < 1000;
        InspectorToggleButton.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        // Сворачивается только правая колонка (инспектор, индекс 4); центр
        // всегда растягивается (Width="*" из XAML) и никогда не фиксируется.
        var inspector = WorkspaceGrid.ColumnDefinitions[4];
        var hidden = narrow && !_inspectorShownNarrow;
        inspector.Width = new GridLength(hidden ? 0 : _rightWidth);
        inspector.MinWidth = hidden ? 0 : Math.Min(_rightWidth, 300);
        SplitterRight.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RestoreLayout()
    {
        var (left, right, centerTop, leftTop) = StudioLayout.Load();
        if (left > 0)
        {
            _leftWidth = Math.Clamp(left, 220, 480);
            WorkspaceGrid.ColumnDefinitions[0].Width = new GridLength(_leftWidth);
            WorkspaceGrid.ColumnDefinitions[0].MinWidth = 220;
        }
        if (right > 0)
        {
            _rightWidth = Math.Clamp(right, 240, 520);
            WorkspaceGrid.ColumnDefinitions[4].Width = new GridLength(_rightWidth);
            WorkspaceGrid.ColumnDefinitions[4].MinWidth = Math.Min(_rightWidth, 300);
        }
        if (centerTop >= 120)
            CenterGrid.RowDefinitions[0].Height = new GridLength(centerTop);
        if (leftTop >= 120)
            LeftGrid.RowDefinitions[0].Height = new GridLength(leftTop);
    }

    // ── Draggable splitters (как в макете: перетаскивание + сохранение) ──
    // ── Cursor: ProtectedCursor via UnsafeAccessor (Files app pattern).
    // InputSystemCursor.Create gives a framework-managed InputCursor;
    // the hit-test/capture logic is the framework's own. ──
    private static readonly InputCursor CursorSizeWe =
        InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    private static readonly InputCursor CursorSizeNs =
        InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
    private static readonly InputCursor CursorArrow =
        InputSystemCursor.Create(InputSystemCursorShape.Arrow);
    private static readonly InputCursor CursorHand =
        InputSystemCursor.Create(InputSystemCursorShape.Hand);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ProtectedCursor")]
    private static extern void SetProtectedCursor(UIElement uiElement, InputCursor cursor);

    private static void SetSplitterCursor(UIElement? element, string? kind)
    {
        if (element is null)
            return;
        SetProtectedCursor(element, kind switch
        {
            "left" or "right" => CursorSizeWe,
            "center" or "leftTop" => CursorSizeNs,
            _ => CursorArrow,
        });
    }

    // Перетаскивание сплиттеров — в реальном времени, как разделители
    // колонок лога: ширина/высота меняется сразу, текст в панелях
    // смещается в процессе перетаскивания. Оптимизация без призраков и
    // без откладывания на отпускание: PointerMoved только запоминает
    // последнюю позицию, а применение — не чаще раза за кадр
    // (CompositionTarget.Rendering) и только если округлённое значение
    // реально изменилось. Иначе каждое событие мыши (сотни в секунду)
    // запускало полный layout рабочей области с переизмерением дерева
    // трассы, и сплиттеры двигались с трудом. Финальная позиция на
    // отпускании применяется сразу; отрисовка трассы не меняется.
    private void Splitter_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is not Border { Tag: string kind })
            return;
        _dragSplitter = kind;
        _dragStart = e.GetCurrentPoint(RootGrid).Position;
        _dragLastPos = _dragStart;
        _splitterFramePending = false;
        // Базовые размеры — фактические (не кэшированные), иначе первый drag
        // «прыгает» от угаданного значения к реальному размеру.
        _dragStartLeft = WorkspaceGrid.ColumnDefinitions[0].ActualWidth > 0
            ? (int)WorkspaceGrid.ColumnDefinitions[0].ActualWidth : _leftWidth;
        _dragStartRight = WorkspaceGrid.ColumnDefinitions[4].ActualWidth > 0
            ? (int)WorkspaceGrid.ColumnDefinitions[4].ActualWidth : _rightWidth;
        _dragStartCenterTop = CenterGrid.RowDefinitions[0].ActualHeight > 0
            ? CenterGrid.RowDefinitions[0].ActualHeight : 240;
        _dragStartLeftTop = LeftGrid.RowDefinitions[0].ActualHeight > 0
            ? LeftGrid.RowDefinitions[0].ActualHeight : 240;
        CompositionTarget.Rendering -= OnSplitterDragRendering;
        CompositionTarget.Rendering += OnSplitterDragRendering;
        if (sender is Border { Child: Border grip })
            AnimateSplitterGrip(grip, kind, hover: true);
        (sender as UIElement)?.CapturePointer(e.Pointer);
        SetSplitterCursor(sender as UIElement, kind);
        e.Handled = true;
    }

    private void Splitter_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_dragSplitter is null)
            return;
        // Layout здесь не запускаем: позицию применит ближайший кадр.
        _dragLastPos = e.GetCurrentPoint(RootGrid).Position;
        _splitterFramePending = true;
        e.Handled = true;
    }

    private void OnSplitterDragRendering(object? sender, object? e)
    {
        if (_dragSplitter is null || !_splitterFramePending)
            return;
        _splitterFramePending = false;
        ApplySplitterFromPoint(_dragSplitter, _dragLastPos);
    }

    private void ApplySplitterFromPoint(string kind, Windows.Foundation.Point pos)
    {
        var dx = pos.X - _dragStart.X;
        var dy = pos.Y - _dragStart.Y;
        switch (kind)
        {
            case "left":
            {
                var width = (int)Math.Clamp(_dragStartLeft + dx, 220, 480);
                var column = WorkspaceGrid.ColumnDefinitions[0];
                if (!column.Width.IsAbsolute || (int)column.Width.Value != width)
                {
                    _leftWidth = width;
                    column.Width = new GridLength(width);
                }
                break;
            }
            case "right":
            {
                var width = (int)Math.Clamp(_dragStartRight - dx, 240, 520);
                var column = WorkspaceGrid.ColumnDefinitions[4];
                var minWidth = Math.Min(width, 300);
                if (!column.Width.IsAbsolute || (int)column.Width.Value != width || column.MinWidth != minWidth)
                {
                    _rightWidth = width;
                    column.Width = new GridLength(width);
                    column.MinWidth = minWidth;
                }
                break;
            }
            case "center":
            {
                var max = Math.Max(120, CenterGrid.ActualHeight - 140);
                var height = Math.Clamp(_dragStartCenterTop + dy, 120, max);
                var row = CenterGrid.RowDefinitions[0];
                if (!row.Height.IsAbsolute || row.Height.Value != height)
                    row.Height = new GridLength(height);
                break;
            }
            case "leftTop":
            {
                var leftMax = Math.Max(120, LeftGrid.ActualHeight - 140);
                var height = Math.Clamp(_dragStartLeftTop + dy, 120, leftMax);
                var row = LeftGrid.RowDefinitions[0];
                if (!row.Height.IsAbsolute || row.Height.Value != height)
                    row.Height = new GridLength(height);
                break;
            }
        }
    }

    private void Splitter_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) =>
        EndSplitterDrag(sender, e, applyFinal: true);

    private void Splitter_PointerCanceled(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) =>
        EndSplitterDrag(sender, e, applyFinal: false);

    private void EndSplitterDrag(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e, bool applyFinal)
    {
        if (_dragSplitter is null)
            return;
        var kind = _dragSplitter;
        _dragSplitter = null;
        _splitterFramePending = false;
        CompositionTarget.Rendering -= OnSplitterDragRendering;
        try
        {
            (sender as UIElement)?.ReleasePointerCapture(e.Pointer);
        }
        catch
        {
        }
        SetSplitterCursor(sender as UIElement, null);
        if (applyFinal)
            ApplySplitterFromPoint(kind, e.GetCurrentPoint(RootGrid).Position);
        // Размеры уже применены в реальном времени; здесь только сохранение.
        var centerTop = CenterGrid.RowDefinitions[0].Height.IsAbsolute
            ? (int)CenterGrid.RowDefinitions[0].Height.Value : 0;
        var leftTop = LeftGrid.RowDefinitions[0].Height.IsAbsolute
            ? (int)LeftGrid.RowDefinitions[0].Height.Value : 0;
        StudioLayout.Save(_leftWidth, _rightWidth, centerTop, leftTop);
        e.Handled = true;
    }

    private void Splitter_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is not Border { Tag: string kind, Child: Border grip })
            return;
        SetSplitterCursor(sender as UIElement, kind);
        grip.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x80, 0x5B, 0x6B, 0x7A));
        AnimateSplitterGrip(grip, kind, hover: true);
    }

    private void Splitter_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is not Border { Tag: string kind, Child: Border grip })
            return;
        if (_dragSplitter is null)
        {
            SetSplitterCursor(sender as UIElement, null);
            AnimateSplitterGrip(grip, kind, hover: false);
        }
        grip.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x9A, 0xA8, 0xB8));
    }

    // Полоска-ручка посредине сплиттера: в покое — короткий отрезок
    // (44 px), при наведении на зону сплиттера плавно вытягивается во
    // всю длину полосы, при уходе курсора так же плавно возвращается.
    // Сам сплиттер прозрачен — видна только полоска. Анимация —
    // покадровая интерполяция длины в Rendering-цикле (тот же приём,
    // что у перетаскивания): прямой шаг к цели каждый кадр надёжно
    // двигает Height/Width полоски без Storyboard из кода.
    private readonly Dictionary<string, Border> _gripByKind = [];
    private readonly Dictionary<string, double> _gripCurrent = [];
    private readonly Dictionary<string, double> _gripTarget = [];
    private bool _gripAnimationRunning;

    private void AnimateSplitterGrip(Border grip, string kind, bool hover)
    {
        try
        {
            var vertical = kind is "left" or "right";
            var band = grip.Parent as FrameworkElement;
            var target = hover
                ? (vertical
                    ? band?.ActualHeight ?? 0
                    // Левый горизонтальный сплиттер: вытянутая полоска не
                    // касается левого края окна (отступ по 8 px с краёв,
                    // полоска по центру полосы сплиттера).
                    : (band?.ActualWidth ?? 0) - (kind == "leftTop" ? 16 : 0))
                : 44;
            if (target <= 0)
                return;
            _gripByKind[kind] = grip;
            if (!_gripCurrent.TryGetValue(kind, out var current))
            {
                current = vertical ? grip.ActualHeight : grip.ActualWidth;
                if (current <= 0)
                    current = 44;
                _gripCurrent[kind] = current;
            }
            _gripTarget[kind] = target;
            if (!_gripAnimationRunning)
            {
                _gripAnimationRunning = true;
                CompositionTarget.Rendering += OnSplitterGripRendering;
            }
        }
        catch
        {
        }
    }

    private void OnSplitterGripRendering(object? sender, object? e)
    {
        var finished = true;
        foreach (var kind in _gripTarget.Keys.ToList())
        {
            if (!_gripByKind.TryGetValue(kind, out var grip))
            {
                _gripTarget.Remove(kind);
                continue;
            }
            var target = _gripTarget[kind];
            var current = _gripCurrent.TryGetValue(kind, out var value) ? value : 44;
            var next = current + (target - current) * 0.35;
            if (Math.Abs(target - next) < 0.75)
                next = target;
            _gripCurrent[kind] = next;
            if (kind is "left" or "right")
                grip.Height = next;
            else
                grip.Width = next;
            if (next != target)
                finished = false;
            else
                _gripTarget.Remove(kind);
        }
        if (finished)
        {
            _gripAnimationRunning = false;
            CompositionTarget.Rendering -= OnSplitterGripRendering;
        }
    }

    // Резервный выход из захвата: ESC в UI-потоке (если фокус на окне студии),
    // когда глобальный клавиатурный хук не сработал.
    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && IsConfirmDialogOpen)
        {
            e.Handled = true;
            CloseConfirmDialog(StudioDialogResult.Dismissed);
            return;
        }
        if (e.Key == VirtualKey.Escape &&
            SettingsDialogHost.Visibility == Visibility.Visible &&
            !SettingsPanel.IsCapturingHotkey)
        {
            e.Handled = true;
            HideSettingsDialog();
            return;
        }
        // Ctrl+F — только когда фокус в списке трассы (дерево снимка или
        // его строки): при фокусе в других полях сочетание не перехватываем.
        // Общий VirtualKey.Control через GetKeyStateForCurrentThread
        // состояние не даёт — проверяем левый/правый.
        if (e.Key == VirtualKey.F &&
            (IsVirtualKeyDown(VirtualKey.LeftControl) || IsVirtualKeyDown(VirtualKey.RightControl)) &&
            IsTraceLogFocused())
        {
            e.Handled = true;
            SetTraceSearchBarVisible(TraceSearchBar.Visibility != Visibility.Visible);
            return;
        }
        if (e.Key == VirtualKey.Escape && TraceSearchBar.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            SetTraceSearchBarVisible(false);
            return;
        }
        if (e.Key == VirtualKey.Escape && _probeState != ProbeService.ProbeState.Idle)
            _probe.CancelProbe();
    }

    // ── Captured target availability ─────────────────────────────────────────
    private void StartCaptureAvailabilityMonitoring(WindowElement info)
    {
        StopCaptureAvailabilityMonitoring();
        _capturedElement = info;
        _captureAvailabilityReady = false;
        _captureAvailabilityTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _captureAvailabilityTimer.Tick += OnCaptureAvailabilityTick;
        _captureAvailabilityTimer.Start();
    }

    private void StopCaptureAvailabilityMonitoring()
    {
        // Invalidate an in-flight BuildTree continuation as well as the timer.
        _captureRequestSerial++;
        _captureAvailabilityReady = false;
        if (_captureAvailabilityTimer is not null)
        {
            _captureAvailabilityTimer.Stop();
            _captureAvailabilityTimer.Tick -= OnCaptureAvailabilityTick;
            _captureAvailabilityTimer = null;
        }
        _capturedElement = null;
    }

    private void OnCaptureAvailabilityTick(object? sender, object? e) =>
        RefreshCapturedTargetAvailability();

    private void RefreshCapturedTargetAvailability()
    {
        if (!_captureAvailabilityReady || _capturedElement is not { } info)
            return;
        var availability = WindowProbe.GetCapturedProcessAvailability(info);
        if (availability == CapturedProcessAvailability.NotFound)
        {
            ClearCapturedTarget();
            return;
        }

        // Лес групп: маркеры считаются по каждой группе отдельно (свёрнутая
        // цель — жёлтая, закрытое окно — красное, остальные живут), поэтому
        // единого прохода по корню здесь нет.
        if (_windowGroups.Count > 0)
        {
            if (availability == CapturedProcessAvailability.Exited)
            {
                // Процесс цели завершился: все окна закрыты, модели остаются.
                foreach (var group in _windowGroups)
                {
                    group.LastState = TargetWindowState.Absent;
                    WindowProbe.MarkWindowTreeUnavailable(group.Root);
                }
                return;
            }
            RefreshAllGroupMarkers();
            return;
        }
        var root = _treeRoot;
        if (root is null)
            return;
        // Свёрнутое окно цели: узлы на экране отсутствуют, но окно живо —
        // маркеры жёлтые. Возврат окна снимает наложение.
        ApplyTargetWindowMarkers(root);
        if (availability == CapturedProcessAvailability.Exited ||
            !NativeMethods.IsWindow(root.Hwnd))
        {
            // An exited target keeps its snapshot visible with every node red.
            // A missing root makes the whole captured hierarchy unavailable.
            WindowProbe.MarkWindowTreeUnavailable(root);
        }
        else
        {
            // Check every captured HWND, not only the root/selected element.
            WindowProbe.RefreshWindowTreeAvailability(root);
        }
    }

    private void ClearCapturedTarget()
    {
        StopCaptureAvailabilityMonitoring();
        // Группы не выбрасываются: окна закрылись, а их модели и трассы
        // остаются в проекте (монитор и уведомления считают их закрытыми).
        foreach (var group in _windowGroups)
        {
            group.Hwnd = IntPtr.Zero;
            group.LastState = TargetWindowState.Absent;
        }
        _treeRoot = null;
        _selectedNode = null;
        _selected = null;
        UpdateTraceButtonState();
        HideHoverAvailabilityNotice();
        _treeNodes.Clear();
        WindowTreeView.RootNodes.Clear();
        UpdateWindowTreeEmptyState();
        SetPathText("");
        TargetPillText.Text = T("Top_NoTarget");
        StatusText.Text = T("Status_ProbeExited");
        _probe.SetHighlight(IntPtr.Zero);
        StudioLog.Info("captured process not found; window tree cleared");
    }

    // ── Window tree ──────────────────────────────────────────────────────────
    private void ApplyTree(WindowNode root, IntPtr selectedHwnd, Brush highlightBrush)
    {
        // Перестроение дерева не должно быть видно: свёртываем TreeView на
        // момент сборки RootNodes и восстанавливаем в том же UI-батче —
        // промежуточного кадра с пустым/частичным деревом нет. Центровка
        // отложена через DispatcherQueue и выполняется после восстановления.
        WindowTreeView.Visibility = Visibility.Collapsed;
        try
        {
            _treeNodes.Clear();
            WindowTreeView.RootNodes.Clear();

            var selectedWindowNode = FindNode(root, selectedHwnd);
            _windowTreeStripeIndex = 0;
            AddTreeNodes(WindowTreeView.RootNodes, root, selectedWindowNode, 0, highlightBrush, true);
            if (selectedWindowNode is not null && _treeNodes.TryGetValue(selectedHwnd, out var selectedTreeNode))
            {
                try
                {
                    WindowTreeView.SelectedNode = selectedTreeNode;
                }
                catch
                {
                    // runtime TreeView versions differ; highlighting does not depend on selection
                }
                // Узел захваченного/выбранного элемента — по вертикальному центру дерева.
                CenterTreeNodeOnScreen(selectedTreeNode);
            }
        }
        finally
        {
            UpdateWindowTreeEmptyState();
        }
    }

    private void UpdateWindowTreeEmptyState()
    {
        if (WindowTreeView is null || TreeEmptyHintText is null)
            return;
        var hasNodes = WindowTreeView.RootNodes.Count > 0;
        WindowTreeView.Visibility = hasNodes ? Visibility.Visible : Visibility.Collapsed;
        TreeEmptyHintText.Visibility = hasNodes ? Visibility.Collapsed : Visibility.Visible;
    }

    private static int CountNodes(WindowNode node)
    {
        var count = 1;
        foreach (var child in node.Children)
            count += CountNodes(child);
        return count;
    }

    private static bool SubtreeHasHidden(WindowNode node)
    {
        foreach (var child in node.Children)
        {
            // Контейнер леса и закрытые группы окнами не являются: иначе
            // IsWindowVisible(0) считал бы их скрытыми и ветка схлопывалась бы.
            if (child.Hwnd != IntPtr.Zero && !NativeMethods.IsWindowVisible(child.Hwnd))
                return true;
            if (SubtreeHasHidden(child))
                return true;
        }
        return false;
    }

    // Прокрутка дерева так, чтобы узел захваченного/выбранного элемента
    // был по вертикальному центру видимой области дерева.
    private void CenterTreeNodeOnScreen(TreeViewNode treeNode)
    {
        DispatcherQueue.TryEnqueue(() => CenterTreeNodeAttempt(treeNode, 0));
    }

    private void CenterTreeNodeAttempt(TreeViewNode treeNode, int attempt)
    {
        try
        {
            var item = FindTreeItem(WindowTreeView, treeNode);
            if (item is not null)
            {
                var itemScroll = FindAncestor<ScrollViewer>(item);
                if (itemScroll is null || item.ActualHeight <= 0 || itemScroll.ViewportHeight <= 0)
                {
                    if (attempt < 5)
                        RetryCenter(treeNode, attempt + 1);
                    return;
                }
                // Уже виден целиком — не прокручиваем.
                var pos = item.TransformToVisual(itemScroll).TransformPoint(new Windows.Foundation.Point(0, 0));
                if (pos.Y >= 0 && pos.Y + item.ActualHeight <= itemScroll.ViewportHeight)
                {
                    StudioLog.Info("tree center: already visible, no scroll");
                    return;
                }
                var target = itemScroll.VerticalOffset + pos.Y -
                             itemScroll.ViewportHeight / 2.0 + item.ActualHeight / 2.0;
                var maxOffset = Math.Max(0.0, itemScroll.ExtentHeight - itemScroll.ViewportHeight);
                // disableAnimation: true — мгновенная прокрутка без
                // анимации, иначе перестроение заметно дёргается.
                itemScroll.ChangeView(null, Math.Clamp(target, 0.0, maxOffset), null, true);
                StudioLog.Info($"tree centered hwnd=0x{(treeNode.Content as WindowNode)?.Hwnd.ToInt64():X} " +
                               $"offset={itemScroll.VerticalOffset:F0}");
                return;
            }
            // Контейнер не материализован (виртуализация): прокрутка по модели
            // дерева (видимые строки, равномерная высота), затем доводка.
            if (attempt < 3)
            {
                CenterTreeNodeByModel(treeNode);
                RetryCenter(treeNode, attempt + 1);
            }
            else
            {
                StudioLog.Warn($"tree center: item not found after {attempt} attempts");
            }
        }
        catch (Exception ex)
        {
            StudioLog.Warn("center tree node failed: " + ex.Message);
        }
    }

    private void RetryCenter(TreeViewNode treeNode, int attempt)
    {
        System.Threading.Tasks.Task.Delay(80).ContinueWith(
            _ => DispatcherQueue.TryEnqueue(() => CenterTreeNodeAttempt(treeNode, attempt)),
            System.Threading.Tasks.TaskContinuationOptions.None);
    }

    // Смещение по модели: все видимые строки (ветки раскрыты) имеют
    // одинаковую высоту; считаем позицию цели и ставим offset так,
    // чтобы она оказалась по вертикальному центру viewport.
    private void CenterTreeNodeByModel(TreeViewNode target)
    {
        var scrollViewer = FindDescendant<ScrollViewer>(WindowTreeView);
        if (scrollViewer is null || scrollViewer.ViewportHeight <= 0)
            return;
        var rowHeight = EstimateRowHeight();
        double y = 0;
        double? targetTop = null;
        void Walk(TreeViewNode node)
        {
            if (targetTop is not null)
                return;
            if (ReferenceEquals(node, target))
            {
                targetTop = y;
                return;
            }
            y += rowHeight;
            if (node.IsExpanded)
            {
                foreach (var child in node.Children)
                    Walk(child);
            }
        }
        foreach (var root in WindowTreeView.RootNodes)
            Walk(root);
        if (targetTop is null)
            return;
        if (targetTop.Value >= scrollViewer.VerticalOffset &&
            targetTop.Value + rowHeight <= scrollViewer.VerticalOffset + scrollViewer.ViewportHeight)
        {
            StudioLog.Info("tree center by model: already visible, no scroll");
            return;
        }
        var targetOffset = targetTop.Value + rowHeight / 2.0 - scrollViewer.ViewportHeight / 2.0;
        var maxOffset = Math.Max(0.0, scrollViewer.ExtentHeight - scrollViewer.ViewportHeight);
        scrollViewer.ChangeView(null, Math.Clamp(targetOffset, 0.0, maxOffset), null, true);
        StudioLog.Info($"tree center by model hwnd=0x{(target.Content as WindowNode)?.Hwnd.ToInt64():X} " +
                       $"top={targetTop.Value:F0} rowH={rowHeight:F0}");
    }

    private double EstimateRowHeight()
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(WindowTreeView);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is TreeViewItem { ActualHeight: > 0 } item)
                return item.ActualHeight;
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return TraceLogRowViewModel.RowHeight; // Shared 28 px tree row box.
    }

    private static TreeViewItem? FindTreeItem(DependencyObject root, TreeViewNode treeNode)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is TreeViewItem { Content: TreeViewNode node } && ReferenceEquals(node, treeNode))
                return (TreeViewItem)current;
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return null;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : FrameworkElement
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is T found)
                return found;
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return null;
    }

    private static T? FindAncestor<T>(DependencyObject node) where T : FrameworkElement
    {
        var current = VisualTreeHelper.GetParent(node);
        while (current is not null)
        {
            if (current is T found)
                return found;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private static void SetTreeHighlight(WindowNode root, WindowNode? highlighted, Brush brush)
    {
        root.HighlightBrush = ReferenceEquals(root, highlighted) ? brush : WindowNode.NoHighlightBrush;
        foreach (var child in root.Children)
            SetTreeHighlight(child, highlighted, brush);
    }

    private void AddTreeNodes(IList<TreeViewNode> target, WindowNode node, WindowNode? selected, int depth,
        Brush highlightBrush, bool inVisibleProjection)
    {
        if (!NodeVisibleInFilter(node))
            return;
        var onPath = IsOnPath(node, selected);
        // Цветная рамка узла, как рамка окна при наведении «крестика».
        node.HighlightBrush = ReferenceEquals(node, selected) ? highlightBrush : WindowNode.NoHighlightBrush;
        // Полосатость по видимому порядку строк, как у дерева трассы:
        // считаются только строки, видимые при текущем раскрытии веток.
        node.IsAltRow = inVisibleProjection && (_windowTreeStripeIndex++ & 1) == 1;
        var treeNode = new TreeViewNode
        {
            Content = node,
            // Узлы со скрытыми элементами сворачиваются (кроме корня, пути
            // к захваченному и режима фильтра).
            IsExpanded = depth == 0 || onPath || _treeFilter.Length > 0 ||
                !(depth > 0 && !onPath && _treeFilter.Length == 0 && SubtreeHasHidden(node)),
        };
        target.Add(treeNode);
        // Этап 5: узлы офлайн-снимка проекта делят Hwnd zero — в реестр
        // их не заносим, иначе ключи столкнутся (центровка по ним тихо
        // пропускается, выбор идёт через модель).
        if (node.Hwnd != IntPtr.Zero)
            _treeNodes[node.Hwnd] = treeNode;
        foreach (var child in node.Children)
            AddTreeNodes(treeNode.Children, child, selected, depth + 1, highlightBrush,
                inVisibleProjection && treeNode.IsExpanded);
    }

    // Фильтр дерева (этап 3): узел виден, если сам совпал или совпал потомок.
    private bool NodeVisibleInFilter(WindowNode node)
    {
        if (_treeFilter.Length == 0)
            return true;
        if (NodeMatchesFilter(node))
            return true;
        foreach (var child in node.Children)
        {
            if (NodeVisibleInFilter(child))
                return true;
        }
        return false;
    }

    private bool NodeMatchesFilter(WindowNode node) =>
        node.ClassName.Contains(_treeFilter, StringComparison.OrdinalIgnoreCase) ||
        node.Title.Contains(_treeFilter, StringComparison.OrdinalIgnoreCase);

    private void TreeFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        _treeFilter = TreeFilterBox.Text.Trim();
        if (_treeRoot is not null)
            ApplyTree(_treeRoot, _selected?.Hwnd ?? IntPtr.Zero,
                _selected is not null ? WindowNode.SelectedHighlightBrush : WindowNode.NoHighlightBrush);
        else
            UpdateWindowTreeEmptyState();
    }

    // ── Значки состояния узлов (этап 3) ──────────────────────────────────────
    // ⛔ заблокирован (зеркало RootBackdropPolicy::IsNormalizedClassBackdropExempt,
    // паритет — контрактный тест) > 🧩 патч (правило текущего документа) >
    // 🟦 платформа (известный платформенный класс) > ○ неклассифицирован.
    private static readonly HashSet<string> HardBlockedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "IME", "DcppUserAdapterWindowClass", "SystemUserAdapterWindowClass",
        "Shell Preview Extension Host Foreground Msg", "URL Moniker Notification Window",
        "Chrome_WidgetWin_0", "Chrome_WidgetWin_1", "Chrome_MessageWindow",
        "CLIPBRDWNDCLASS", "OleMainThreadWndClass", "Base_PowerMessageWindow",
        "CicMarshalWndClass", "MITMessageOnlyWindowClass", "MSCTFIME UI", "WorkerW",
        "Progman", "SCENIC_DROPSHADOW_WINDOW_CLASS", "SysShadow", "Xaml_WindowedPopupClass",
        "XamlExplorerHostIslandWindow", "Windows.UI.Core.CoreWindow", "ControlCenterWindow",
        "Windows.UI.Input.InputSite.WindowClass", "WinUI_urlmonMessageWindow",
        "crashpad_SessionEndWatcher", "ApplicationFrameInputSinkWindow", "ANIMATION_TIMER_HWND",
        "Message", "WndCompat.ControlWindow", "BlackWindowManagerWorkerW",
        "GlassWin10TrayBorderOverlay", "RainmeterMeterWindow", "RainmeterSystem",
        "DummyRainWClass", "GDI+ Hook Window Class", "Event Viewer Snapin Synch",
        "UIAInvokeHelperWndClass", "XCPTimerClass", "Shell_InputSwitchTopLevelWindow",
        "Shell_InputSwitchDismissOverlay", "Shell_LightDismissMessageWindow",
        "Shell_LightDismissOverlay", "TopLevelWindowForOverflowXamlIsland",
        "WinUIDesktopWin32WindowClass",
    };

    private static readonly HashSet<string> PlatformClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "Static", "Edit", "ListBox", "ComboBox", "ComboLBox", "#32768", "#57610",
        "SysListView32", "SysTreeView32", "SysTabControl32", "SysHeader32", "ToolbarWindow32",
        "ReBarWindow32", "tooltips_class32", "msctls_progress32", "msctls_trackbar32",
        "msctls_updown32", "msctls_slider32", "HTreeView", "SysMonthCal32", "SysDateTimePick32",
    };

    private void ComputeNodeGlyphs(WindowNode root)
    {
        var exact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prefixes = new List<string>();
        ApplyGlyphs(root, exact, prefixes);
        // Состояние окна цели — поверх посчитанных маркеров: свёрнутое окно
        // жёлтое, а не красное (оно не исчезло), и это единственное, что
        // говорит о доступности цели: строки дерева не гаснут.
        ApplyTargetWindowMarkers(root);
    }

    // Состояние окна цели: на экране, свёрнуто, отсутствует. От него зависят
    // только маркеры дерева — дерево, трассы и карточки остаются рабочими.
    private enum TargetWindowState { Live, Minimized, Absent }

    // Для живого дерева корень уже известен (перечисление окон не нужно),
    // для снимка цель ищется по exe проекта. Существование окна проверяется
    // всегда: у закрытого окна HWND остаётся в модели, IsIconic на нём молчит,
    // и без IsWindow студия считала бы закрытую цель живой.
    private TargetWindowState CurrentTargetWindowState()
    {
        // Лес групп: цель жива, пока на экране хотя бы одно её окно. Все
        // захваченные окна свёрнуты — свёрнуто и состояние цели; ни одного
        // живого нет — окна нет (снимок остаётся рабочим).
        if (_windowGroups.Count > 0)
        {
            var anyMinimized = false;
            foreach (var group in _windowGroups)
            {
                switch (GroupStateOf(group))
                {
                    case TargetWindowState.Live:
                        return TargetWindowState.Live;
                    case TargetWindowState.Minimized:
                        anyMinimized = true;
                        break;
                }
            }
            return anyMinimized ? TargetWindowState.Minimized : TargetWindowState.Absent;
        }
        var root = _treeRoot;
        if (root is not null && root.Hwnd != IntPtr.Zero && NativeMethods.IsWindow(root.Hwnd))
            return NativeMethods.IsIconic(root.Hwnd)
                ? TargetWindowState.Minimized : TargetWindowState.Live;
        var exe = _draftViewExe;
        if (exe.Length == 0)
            return TargetWindowState.Absent;
        var target = FindLiveTargetRoot(exe);
        if (target == IntPtr.Zero)
            return TargetWindowState.Absent;
        return NativeMethods.IsIconic(target)
            ? TargetWindowState.Minimized : TargetWindowState.Live;
    }

    private void ApplyTargetWindowMarkers(WindowNode? root)
    {
        if (root is null)
            return;
        // Лес групп: у каждой группы своё окно и свой маркер, общий флаг
        // «свёрнуто» врал бы (одно окно на экране, другое свернули).
        if (_windowGroups.Count > 0)
        {
            RefreshAllGroupMarkers();
            return;
        }
        SetTargetMinimized(root, CurrentTargetWindowState() == TargetWindowState.Minimized);
    }

    // Только свойства модели: ни одного вызова Win32 на узел, поэтому
    // обновление состояния окна дешёвое и не трогает дерево.
    private static void SetTargetMinimized(WindowNode? node, bool minimized)
    {
        // Дерева может не быть (проект только открывается) — маркеров тогда тоже нет.
        if (node is null)
            return;
        node.TargetMinimized = minimized;
        foreach (var child in node.Children)
            SetTargetMinimized(child, minimized);
    }

    private void ApplyGlyphs(WindowNode node, HashSet<string> patchExact, List<string> patchPrefixes,
        bool blockedByParent = false, bool parentShown = true)
    {
        node.StateKind = GlyphFor(node.ClassName, patchExact, patchPrefixes);
        node.EyeBlocked = blockedByParent;
        // Скрытый родитель: потомок показывает закрытый глаз, клик блокируется.
        node.IsHidden = blockedByParent || _probe.IsElementHidden(node.Hwnd);
        // Эффективная видимость в соответствие с глазом: заблокированный
        // скрытым родителем или находящийся под скрытым предком потомок —
        // скрыт (серый маркер, закрытый глаз), иначе по факту окна. Дальше
        // состояние в реальном времени ведёт таймер доступности.
        node.VisibilityKind = !NativeMethods.IsWindow(node.Hwnd) ? "missing"
            : !parentShown || blockedByParent || !NativeMethods.IsWindowVisible(node.Hwnd) ? "hidden"
            : "visible";
        foreach (var child in node.Children)
            ApplyGlyphs(child, patchExact, patchPrefixes, node.IsHidden,
                node.VisibilityKind == "visible");
    }

    private static string GlyphFor(string className, HashSet<string> patchExact, List<string> patchPrefixes)
    {
        // Нормализация как у классификатора грубо: хвост после последнего ':' —
        // класс без префикса приложения (Afx:.../ATL:...).
        var tail = className;
        var colon = className.LastIndexOf(':');
        if (colon >= 0 && colon + 1 < className.Length)
            tail = className[(colon + 1)..];
        if (HardBlockedClasses.Contains(className) || HardBlockedClasses.Contains(tail) ||
            className.StartsWith("WPF_HwndWrapper", StringComparison.OrdinalIgnoreCase))
            return "blocked";
        foreach (var prefix in patchPrefixes)
        {
            if (className.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return "patch";
        }
        if (patchExact.Contains(className) || patchExact.Contains(tail))
            return "patch";
        if (PlatformClasses.Contains(className) || PlatformClasses.Contains(tail))
            return "platform";
        return "";
    }

    private static bool IsOnPath(WindowNode candidate, WindowNode? selected)
    {
        for (var n = selected; n is not null; n = n.Parent)
        {
            if (ReferenceEquals(n, candidate))
                return true;
        }
        return false;
    }

    private static WindowNode? FindNode(WindowNode node, IntPtr hwnd)
    {
        if (node.Hwnd == hwnd)
            return node;
        foreach (var child in node.Children)
        {
            var found = FindNode(child, hwnd);
            if (found is not null)
                return found;
        }
        return null;
    }

    private static string BuildPathText(WindowNode? node)
    {
        if (node is null)
            return T("Tree_PathPlaceholder");
        var parts = new List<string>();
        for (var n = node; n is not null; n = n.Parent)
            parts.Add(n.ClassName);
        parts.Reverse();
        return string.Join(" › ", parts);
    }

    // Строка пути над деревом окна: строго одна строка по ширине панели.
    // Длинный путь сокращается по середине («A › B › … › X › Y»), а не по
    // концу, как TextTrimming.CharacterEllipsis. Полный текст хранится в
    // _pathTextFull, поэтому смена ширины панели просто пересчитывает срез.
    private void SetPathText(string full)
    {
        _pathTextFull = full;
        RefreshPathTextTrim();
    }

    // Ширину строки пути берём от левой колонки целиком (не от самого
    // TextBlock): перетаскивание сплиттера меняет колонку, и путь сразу
    // перекомпоновывается под её фактическую ширину минус отступы сетки
    // (12+2.5) и рамки строки пути (10+10).
    private void LeftGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        RefreshPathTextTrim(Math.Max(0, e.NewSize.Width - 34.5));

    // Без явной ширины берём её от левой колонки (не от самого TextBlock,
    // чья ActualWidth в момент пересчёта может отставать от колонки).
    private void RefreshPathTextTrim() =>
        RefreshPathTextTrim(Math.Max(0, (LeftGrid?.ActualWidth ?? 0) - 34.5));

    private void RefreshPathTextTrim(double available)
    {
        if (PathText is null)
            return;
        var full = string.IsNullOrEmpty(_pathTextFull) ? T("Tree_PathPlaceholder") : _pathTextFull;
        if (available <= 0)
        {
            PathText.Text = full;
            return;
        }
        var fullWidth = MeasurePathTextWidth(full);
        // Замер недоступен (не конечен) — строку не режем в одну букву:
        // показываем целиком, следующий SizeChanged пересчитает по факту.
        if (!double.IsFinite(fullWidth) || fullWidth <= available)
        {
            PathText.Text = full;
            return;
        }
        PathText.Text = FitPathToWidth(full, available);
    }

    private static string MiddleTruncatePath(string text, int kept)
    {
        if (kept >= text.Length)
            return text;
        var head = (kept + 1) / 2;
        var tail = kept - head;
        return tail > 0 ? text[..head] + "…" + text[^tail..] : text[..head] + "…";
    }

    // Сокращение пути по сегментам между шевронами «›»: строку ломаем только
    // между шевронами — сначала ужимаются средние сегменты, полностью
    // схлопнутые заменяются одним сегментом «…» (шевроны остаются видимыми:
    // «WindowClass › … › Button»). Крайние сегменты ужимаются с внешних
    // сторон только если и с плейсхолдером не помещается.
    private string FitPathToWidth(string full, double available)
    {
        if (MeasurePathTextWidth(full) <= available)
            return full;
        var segments = full.Split(" › ");
        if (segments.Length < 2)
            return MiddleTruncateToWidth(full, available);
        if (segments.Length == 2)
            return FitPathEnds(segments[0], segments[1], available, placeholder: false, full);

        string RenderInner(int innerKeep)
        {
            var parts = new List<string> { segments[0] };
            var anyMiddle = false;
            foreach (var segment in segments.Skip(1).Take(segments.Length - 2))
            {
                if (innerKeep <= 0)
                    break;
                parts.Add(MiddleTruncatePath(segment, Math.Min(innerKeep, segment.Length)));
                anyMiddle = true;
            }
            if (!anyMiddle)
                parts.Add("…");
            parts.Add(segments[^1]);
            return string.Join(" › ", parts);
        }

        var maxInner = segments.Skip(1).Take(segments.Length - 2).Max(segment => segment.Length);
        var lo = 0;
        var hi = maxInner;
        var best = 0;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (MeasurePathTextWidth(RenderInner(mid)) <= available)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        var rendered = RenderInner(best);
        return MeasurePathTextWidth(rendered) <= available
            ? rendered
            : FitPathEnds(segments[0], segments[^1], available, placeholder: true, full);
    }

    private string FitPathEnds(string first, string last, double available, bool placeholder, string full)
    {
        string Render(int headKeep, int tailKeep)
        {
            var head = headKeep >= first.Length ? first : first[..headKeep] + "…";
            var tail = tailKeep >= last.Length ? last : "…" + last[^tailKeep..];
            return head + (placeholder ? " › … › " : " › ") + tail;
        }

        var lo = 0;
        var hi = 1000;
        var best = 0;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            var headKeep = (int)Math.Round(first.Length * mid / 1000.0);
            var tailKeep = (int)Math.Round(last.Length * mid / 1000.0);
            if (MeasurePathTextWidth(Render(headKeep, tailKeep)) <= available)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        if (best <= 0)
            return MiddleTruncateToWidth(full, available);
        var result = Render((int)Math.Round(first.Length * best / 1000.0),
                            (int)Math.Round(last.Length * best / 1000.0));
        return MeasurePathTextWidth(result) <= available
            ? result
            : MiddleTruncateToWidth(full, available);
    }

    // Запасной вариант для очень узких ширин: символьное сокращение всей
    // строки бинарным поиском (ширина монотонна по числу символов).
    private string MiddleTruncateToWidth(string full, double available)
    {
        var lo = 1;
        var hi = full.Length;
        var best = 1;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (MeasurePathTextWidth(MiddleTruncatePath(full, mid)) <= available)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return MiddleTruncatePath(full, best);
    }

    // Ширину меряем самим PathText (тот же шрифт и стиль, что у строки):
    // отдельный пробный TextBlock вне визуального дерева возвращал мусорную
    // ширину, и путь урезался до одного символа с многоточием.
    private double MeasurePathTextWidth(string text)
    {
        // Кэш по строке: ширина детерминирована фиксированным шрифтом
        // строки пути, а при перетаскивании левого сплиттера одни и те
        // же варианты меряются на каждое движение.
        if (_pathTextWidthCache.TryGetValue(text, out var cached))
            return cached;
        PathText.Text = text;
        PathText.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var width = PathText.DesiredSize.Width;
        if (_pathTextWidthCache.Count > 4096)
            _pathTextWidthCache.Clear();
        _pathTextWidthCache[text] = width;
        return width;
    }

    // Глаз узла дерева. События кнопки в шаблоне TreeViewItem в WinUI 3
    // не доставляются, а шаблон помечает PointerPressed Handled до
    // всплытия — обработчики на кнопке/контейнере не срабатывают. Поэтому
    // обработчики регистрируются на самом TreeView с handledEventsToo, а
    // глаз определяется геометрией кнопки под курсором.
    private void OnTreeViewPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is not TreeView treeView)
            return;
        if (FindTemplateButtonAtPoint(treeView, e, "EyeButton", out var eyeButton) is not null)
        {
            StudioLog.Info("tree eye: pressed");
            var eyeNode = ResolveEyeNode(eyeButton);
            if (eyeNode is null)
            {
                StudioLog.Warn("tree eye: node unresolved");
                return;
            }
            if (eyeNode.EyeBlocked)
            {
                StudioLog.Info($"tree eye blocked (parent hidden) hwnd=0x{eyeNode.Hwnd.ToInt64():X}");
                return;
            }
            e.Handled = true; // не превращать клик по глазу в выбор узла
            ToggleEyeVisibility(eyeNode);
            return;
        }
        // Этап 4: шеврон трасс узла — открывает flyout режимов, выбор не меняется.
        if (FindTemplateButtonAtPoint(treeView, e, "NodeTraceButton", out var traceButton) is not null &&
            traceButton is not null)
        {
            var traceNode = ResolveEyeNode(traceButton);
            if (traceNode is null)
            {
                StudioLog.Warn("tree traces: node unresolved");
                return;
            }
            e.Handled = true;
            StudioLog.Info("tree traces: flyout opened");
            OpenNodeTraceFlyout(traceNode, traceButton);
            return;
        }
        // обычный клик по строке — выбор через ItemInvoked
    }

    // Над глазом и шевроном трасс — курсор «палец» (как над HUD), над строкой — стрелка.
    private void OnTreeViewPointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is not TreeView treeView)
            return;
        var overEye = FindTemplateButtonAtPoint(treeView, e, "EyeButton", out var eyeButton) is not null &&
            ResolveEyeNode(eyeButton)?.EyeBlocked != true;
        var overButton = overEye ||
            FindTemplateButtonAtPoint(treeView, e, "NodeTraceButton", out _) is not null;
        if (overButton == _eyeHover)
            return;
        _eyeHover = overButton;
        SetProtectedCursor(treeView, overButton ? CursorHand : CursorArrow);
    }

    private static WindowNode? ResolveEyeNode(FrameworkElement? eyeButton)
    {
        if (eyeButton is null)
            return null;
        if (eyeButton.DataContext is TreeViewNode treeNode)
            return treeNode.Content as WindowNode;
        return eyeButton.Tag as WindowNode;
    }

    private void OnTreeViewPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is TreeView treeView && _eyeHover)
        {
            _eyeHover = false;
            SetProtectedCursor(treeView, CursorArrow);
        }
    }

    // Кнопка шаблона под курсором (глаз, шеврон трасс): самый глубокий
    // TreeViewItem, содержащий точку, затем проверка границ кнопки
    // с заданным именем в координатах TreeView.
    private static FrameworkElement? FindTemplateButtonAtPoint(TreeView treeView,
        Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e, string buttonName, out FrameworkElement? button)
    {
        button = null;
        var point = e.GetCurrentPoint(treeView).Position;
        TreeViewItem? best = null;
        double bestArea = double.MaxValue;
        var stack = new Stack<DependencyObject>();
        stack.Push(treeView);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is TreeViewItem item && BoundsContain(item, treeView, point))
            {
                var area = item.ActualWidth * item.ActualHeight;
                if (area < bestArea)
                {
                    bestArea = area;
                    best = item;
                }
            }
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        if (best is null)
            return null;
        var found = FindNamedButton(best, buttonName);
        if (found is not null && BoundsContain(found, treeView, point))
        {
            button = found;
            return found;
        }
        return null;
    }

    private static bool BoundsContain(FrameworkElement element, TreeView treeView, Windows.Foundation.Point point)
    {
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0)
            return false;
        try
        {
            var origin = element.TransformToVisual(treeView).TransformPoint(new Windows.Foundation.Point(0, 0));
            return point.X >= origin.X && point.X <= origin.X + element.ActualWidth &&
                   point.Y >= origin.Y && point.Y <= origin.Y + element.ActualHeight;
        }
        catch
        {
            return false;
        }
    }

    private static FrameworkElement? FindNamedButton(DependencyObject root, string name)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is FrameworkElement element && element.Name == name)
                return element;
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return null;
    }

    private void SetSubtreeEyeBlocked(WindowNode node, bool blocked, bool parentShown = true)
    {
        foreach (var child in node.Children)
        {
            child.EyeBlocked = blocked;
            child.IsHidden = blocked || _probe.IsElementHidden(child.Hwnd);
            // Маркер и глаз следуют за эффективной видимостью: заблокированный
            // из подбора или находящийся под скрытым предком — скрыт, иначе
            // по фактической видимости окна; дальше ведёт таймер доступности.
            child.VisibilityKind = !NativeMethods.IsWindow(child.Hwnd) ? "missing"
                : blocked || !parentShown || !NativeMethods.IsWindowVisible(child.Hwnd) ? "hidden"
                : "visible";
            SetSubtreeEyeBlocked(child, blocked, child.VisibilityKind == "visible");
        }
    }

    // Переключение видимости окна: один ShowWindow по фактической видимости
    // (NativeMethods.IsWindowVisible), без прямого трогания стиля окна.
    private void ToggleEyeVisibility(WindowNode node)
    {
        if (!NativeMethods.IsWindow(node.Hwnd))
        {
            node.VisibilityKind = "missing";
            StudioLog.Info($"eye: hwnd gone 0x{node.Hwnd.ToInt64():X}");
            return;
        }
        if (NativeMethods.IsWindowVisible(node.Hwnd))
            NativeMethods.ShowWindow(node.Hwnd, NativeMethods.SW_HIDE);
        else
            NativeMethods.ShowWindow(node.Hwnd, NativeMethods.SW_SHOWNOACTIVATE);
        var nowVisible = NativeMethods.IsWindowVisible(node.Hwnd);
        node.IsHidden = !nowVisible;
        _probe.SetElementHidden(node.Hwnd, !nowVisible);
        node.VisibilityKind = nowVisible ? "visible" : "hidden";
        // Скрытие родителя закрывает глаза всего поддерева; показ родителя
        // возвращает потомкам собственное состояние (probe-сет).
        SetSubtreeEyeBlocked(node, !nowVisible, nowVisible);
        StudioLog.Info($"eye toggled hwnd=0x{node.Hwnd.ToInt64():X} nowVisible={nowVisible}");
    }

    // Контекстное меню узла дерева окна: Перерисовать / Скрыть-Отобразить /
    // разделитель / Задать правило. Логика подключена у всех пунктов, кроме
    // «Задать правило» (реализуется позже). Узел под курсором ищем обходом
    // визуального дерева, как кнопку-глаз: шаблон помечает PointerPressed
    // handled, поэтому обработчик висит на самом TreeView.
    private void WindowTreeView_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is not TreeView treeView)
            return;
        var item = FindTreeItemAtPoint(treeView, e);
        var node = item is null ? null : ResolveWindowNode(item);
        if (node is null)
            return;
        var isRoot = ReferenceEquals(node, _treeRoot);
        if (node.Hwnd == IntPtr.Zero || !NativeMethods.IsWindow(node.Hwnd))
        {
            // Офлайн-снимок проекта (HWND нет ни у одного узла) или узел, окно
            // которого уже разрушено: меню есть у каждого узла, но без действий
            // над живым окном — «Перерисовать» и «Скрыть/Отобразить» требуют
            // HWND. Остаются «Задать правило» и, на корне проекта, «Найти окно».
            // Раньше меню здесь открывалось только на корне, и дерево открытого
            // проекта выглядело так, будто контекстных меню у узлов нет вовсе.
            var offline = new MenuFlyout();
            var offlineRule = new MenuFlyoutItem { Text = T("TreeMenu_SetRule"), Tag = node };
            offlineRule.Click += (s, _) =>
                StudioLog.Info("tree menu: set rule (not implemented yet)");
            offline.Items.Add(offlineRule);
            if (isRoot && _projectManifest is not null)
            {
                offline.Items.Add(new MenuFlyoutSeparator());
                offline.Items.Add(CreateFindWindowMenuItem());
            }
            if (e.TryGetPosition(treeView, out var offlinePosition))
                offline.ShowAt(treeView, offlinePosition);
            else
                offline.ShowAt(treeView);
            e.Handled = true;
            StudioLog.Info($"tree menu: offline node class={node.ClassName} root={isRoot}");
            return;
        }

        var flyout = new MenuFlyout();

        var redraw = new MenuFlyoutItem { Text = T("TreeMenu_Redraw"), Tag = node };
        redraw.Click += (s, _) =>
        {
            if (s is MenuFlyoutItem { Tag: WindowNode n })
                WindowProbe.Repaint(n.Hwnd);
        };
        flyout.Items.Add(redraw);

        // Пункт следует фактической видимости окна; заблокированный скрытым
        // родителем узел глазом не переключается — пункт недоступен.
        var visible = NativeMethods.IsWindowVisible(node.Hwnd);
        var toggle = new MenuFlyoutItem
        {
            Text = T(visible ? "TreeMenu_Hide" : "TreeMenu_Show"),
            Tag = node,
            IsEnabled = !node.EyeBlocked,
        };
        toggle.Click += (s, _) =>
        {
            if (s is MenuFlyoutItem { Tag: WindowNode n })
                ToggleEyeVisibility(n);
        };
        flyout.Items.Add(toggle);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var setRule = new MenuFlyoutItem { Text = T("TreeMenu_SetRule"), Tag = node };
        setRule.Click += (s, _) =>
            StudioLog.Info("tree menu: set rule (not implemented yet)");
        flyout.Items.Add(setRule);

        // Корень проекта: «Найти окно» — то же действие, что у уведомления о
        // пропавшем окне проекта.
        if (isRoot && _projectManifest is not null)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(CreateFindWindowMenuItem());
        }

        if (e.TryGetPosition(treeView, out var position))
            flyout.ShowAt(treeView, position);
        else
            flyout.ShowAt(treeView);
        e.Handled = true;
    }

    // Пункт «Найти окно»: ищет окно цели проекта и возобновляет анализ.
    private MenuFlyoutItem CreateFindWindowMenuItem()
    {
        var item = new MenuFlyoutItem { Text = T("Project_FindWindowAction") };
        item.Click += (_, _) => FindProjectWindow();
        return item;
    }

    private static TreeViewItem? FindTreeItemAtPoint(TreeView treeView, ContextRequestedEventArgs e)
    {
        // У ContextRequestedEventArgs нет GetCurrentPoint: позиция — TryGetPosition.
        if (!e.TryGetPosition(treeView, out var point))
            return null;
        TreeViewItem? best = null;
        double bestArea = double.MaxValue;
        var stack = new Stack<DependencyObject>();
        stack.Push(treeView);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is TreeViewItem item && BoundsContain(item, treeView, point))
            {
                var area = item.ActualWidth * item.ActualHeight;
                if (area < bestArea)
                {
                    bestArea = area;
                    best = item;
                }
            }
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return best;
    }

    private static WindowNode? ResolveWindowNode(TreeViewItem item)
    {
        if (item.Content is TreeViewNode treeNode)
            return treeNode.Content as WindowNode;
        if (item.DataContext is TreeViewNode node)
            return node.Content as WindowNode;
        return item.DataContext as WindowNode;
    }

    private void WindowTreeView_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        WindowNode? node = args.InvokedItem as WindowNode;
        if (node is null && args.InvokedItem is TreeViewNode treeNode)
            node = treeNode.Content as WindowNode;
        node ??= WindowTreeView.SelectedNode?.Content as WindowNode;
        if (node is null)
            return;
        // Узел становится выбранным (строка, карточка, подсветка окна, путь):
        // null — выбор отклонён (мёртвый HWND без снимка и без трасс).
        if (SelectNodeInTree(node) is not { } info)
            return;
        // Этап 3: выбор узла подменяет вид сохранённой трассой (узел, режим).
        // Комбобокс режима следует за сохранённой трассой узла.
        SyncStimulusModeToStoredTrace(node, info);
        LoadStoredTraceForNode(info, node);
    }

    // Узел как выбранный элемент вида: строка выбрана в дереве, узел несёт
    // рамку выбранного и прокручен в вид, карточка, путь и (у живой цели)
    // подсветка окна — по этому узлу. Один путь и для клика по строке, и для
    // пункта меню узла (выбор сохранённой трассы из шеврона): без него
    // комбобокс и загруженная трасса относились бы к узлу, который в дереве не
    // выделен и которого не видно. Возвращает элемент для карточки; null —
    // выбор отклонён.
    private WindowElement? SelectNodeInTree(WindowNode node)
    {
        WindowElement info;
        if (!NativeMethods.IsWindow(node.Hwnd))
        {
            // Снимок проекта окна не требует: выбирается любой узел, даже без
            // сохранённой трассы — карточка говорит, что она показывает снимок,
            // а список остаётся пустым. Подсветка зонда не ставится, сбор на
            // таком узле запрещён флагом _selectedOffline.
            var snapshotTree = IsShowingSnapshotTree();
            if (!snapshotTree && !HasStoredDraftTraces(node))
            {
                StatusText.Text = T("Status_SnapshotHwndGone");
                StudioLog.Info($"clicked destroyed snapshot hwnd=0x{node.Hwnd.ToInt64():X} class={node.ClassName}");
                return null;
            }
            // Этап 5b: id — из модели (у снимка проекта Hwnd нулевой у всех,
            // привязка трасс — MapId карты окон).
            info = DraftElementForNode(node);
            _selectedOffline = true;
            StatusText.Text = T(snapshotTree ? "Status_SnapshotNode" : "Status_OfflineNodeTrace");
            StudioLog.Info($"offline node selected hwnd=0x{info.Hwnd.ToInt64():X} class={info.ClassName} snapshot={snapshotTree}");
            SelectNodeForEditing(info, node, highlight: false);
        }
        else
        {
            _selectedOffline = false;
            // Через DraftElementForNode: у свёрнутой цели живая геометрия —
            // припаркованный (-32000) мусор, подменяется сохранённым снимком.
            info = DraftElementForNode(node);
            StudioLog.Info($"tree node selected hwnd=0x{info.Hwnd.ToInt64():X} class={info.ClassName} style=0x{info.Style:X8}");
            SelectNodeForEditing(info, node, highlight: true);
        }
        SelectTreeNodeRow(node);
        return info;
    }

    // Строка дерева для узла модели: выбор, рамка выбранного и центровка.
    // Реестр _treeNodes ключуется HWND, а у офлайн-снимка проекта HWND нулевой
    // у всех узлов, поэтому там строка ищется по ссылке на модель.
    private void SelectTreeNodeRow(WindowNode node)
    {
        if (_treeRoot is null)
            return;
        // Цветная рамка узла и центровка, как после захвата.
        SetTreeHighlight(_treeRoot, node, WindowNode.SelectedHighlightBrush);
        if (FindTreeNodeFor(node) is not { } treeNode)
            return;
        try
        {
            WindowTreeView.SelectedNode = treeNode;
        }
        catch
        {
            // runtime TreeView versions differ; highlighting does not depend on selection
        }
        CenterTreeNodeOnScreen(treeNode);
    }

    private TreeViewNode? FindTreeNodeFor(WindowNode node)
    {
        if (node.Hwnd != IntPtr.Zero && _treeNodes.TryGetValue(node.Hwnd, out var byHwnd) &&
            ReferenceEquals(byHwnd.Content, node))
            return byHwnd;
        foreach (var root in WindowTreeView.RootNodes)
        {
            if (FindTreeNodeFor(root, node) is { } found)
                return found;
        }
        return null;
    }

    private static TreeViewNode? FindTreeNodeFor(TreeViewNode parent, WindowNode node)
    {
        if (ReferenceEquals(parent.Content, node))
            return parent;
        foreach (var child in parent.Children)
        {
            if (FindTreeNodeFor(child, node) is { } found)
                return found;
        }
        return null;
    }

    private void SelectNodeForEditing(WindowElement info, WindowNode? node, bool highlight = true)
    {
        _selected = info;
        UpdateTraceButtonState();
        _selectedNode = node;
        UpdateElementCard(info);
        if (highlight)
            _probe.SetHighlight(info.Hwnd);
        SetPathText(BuildPathText(node));
        TargetPillText.Text = info.ExeName + " · " + info.ProcessArch;
        UpdateHoverAvailabilityNotice();
    }
}
