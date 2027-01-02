using System.Globalization;
using System.IO;
using GlassUIStudio.Services;
using GlassUIStudio.Services.Project;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace GlassUIStudio;

// Single source of stimulus-mode accent colors: the hint plate tint
// (MainWindow.Patch), the node badge and the flyout markers all use it.
internal static class TraceStimulusColors
{
    public static (byte R, byte G, byte B) For(TraceStimulusMode mode) => mode switch
    {
        TraceStimulusMode.Hover => ((byte)0, (byte)122, (byte)215),
        TraceStimulusMode.Scroll => ((byte)18, (byte)178, (byte)128),
        TraceStimulusMode.Select => ((byte)124, (byte)96, (byte)230),
        TraceStimulusMode.Custom => ((byte)220, (byte)38, (byte)38),
        _ => ((byte)122, (byte)134, (byte)153),
    };

    public static SolidColorBrush ToBrush(TraceStimulusMode mode, byte alpha = 255)
    {
        var (r, g, b) = For(mode);
        return new SolidColorBrush(Windows.UI.Color.FromArgb(alpha, r, g, b));
    }

    public static string NameOf(int mode) =>
        Enum.IsDefined(typeof(TraceStimulusMode), mode)
            ? ((TraceStimulusMode)mode).ToString()
            : "mode " + mode.ToString(CultureInfo.InvariantCulture);
}

// Stage 4: per-node draft-trace marks and offline nodes.
//
// Badge: number of stimulus modes with stored traces; its accent follows
// the most recently captured mode. The chevron opens a flyout listing the
// stored modes (color marker, capture time, entry count) with per-row
// delete and "delete all". A node whose HWND is gone but has stored traces
// stays selectable through an offline stub WindowElement: no probe
// highlight, no collection on a dead HWND, stored-trace loading works.
public sealed partial class MainWindow
{
    // Set while the selected element is an offline stub (dead HWND);
    // collection buttons consult it, selection and loading do not.
    private bool _selectedOffline;

    private void QueueDraftMarksRefresh() => _ = RefreshDraftMarksAsync();

    private async Task RefreshDraftMarksAsync()
    {
        try
        {
            var root = _treeRoot;
            if (root is null)
                return;
            // (node, id) pairs are cheap model walks on the UI thread;
            // header reads and IsWindow checks go to the pool. Nodes without
            // a map id (hover chains) carry no marks by construction.
            var items = new List<(WindowNode Node, string Id)>();
            CollectDraftMarkItems(root, items);
            var index = _draftViewIndex;
            var marks = await Task.Run(() => ComputeDraftMarks(items, index)).ConfigureAwait(true);
            // Ховер прицела подменяет _treeRoot цепочкой предков: чужие
            // результаты отбрасываем (со stash они вообще не пересекаются).
            if (!ReferenceEquals(_treeRoot, root))
                return;
            var marked = 0;
            foreach (var (node, count, latest, unsaved) in marks)
            {
                node.TraceModeCount = count;
                node.TraceBadgeBrush = TraceStimulusColors.ToBrush(latest);
                // Этап 5: янтарная точка — черновик новее baseline проекта
                // или отсутствует в нём; в свободном анализе всегда пусто.
                node.HasUnsavedTraces = unsaved;
                if (count > 0)
                    marked++;
            }
            if (index is not null)
                StudioLog.Info(
                    $"draft marks: {marked}/{marks.Count} nodes carry stored traces.");
        }
        catch (Exception ex)
        {
            StudioLog.Warn("draft marks refresh failed: " + ex.Message);
        }
    }

    private static void CollectDraftMarkItems(
        WindowNode node, List<(WindowNode Node, string Id)> items)
    {
        if (node.MapId.Length != 0)
            items.Add((node, node.MapId));
        foreach (var child in node.Children)
            CollectDraftMarkItems(child, items);
    }

    private static List<(WindowNode Node, int Count, TraceStimulusMode Latest, bool Unsaved)> ComputeDraftMarks(
        List<(WindowNode Node, string Id)> items, ProjectIndex? index)
    {
        var result = new List<(WindowNode, int, TraceStimulusMode, bool)>(items.Count);
        foreach (var (node, id) in items)
        {
            var modes = index?.GetModes(id);
            if (modes is null || modes.Count == 0 || index is null)
            {
                result.Add((node, 0, TraceStimulusMode.Default, false));
                continue;
            }
            var latest = TraceStimulusMode.Default;
            var latestUtc = DateTime.MinValue;
            var count = 0;
            var unsaved = false;
            foreach (var mode in modes)
            {
                if (!index.TryGetTraceFile(id, mode, out var filePath))
                    continue;
                count++;
                try
                {
                    using var stream = new FileStream(
                        filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (TraceDocument.TryReadHeader(stream, out var header, out _) &&
                        header is not null && header.CapturedUtc > latestUtc &&
                        Enum.IsDefined(typeof(TraceStimulusMode), header.CaptureMode))
                    {
                        latestUtc = header.CapturedUtc;
                        latest = (TraceStimulusMode)header.CaptureMode;
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // Best effort: an unreadable file keeps its mode slot;
                    // the loader reports it if the user opens that trace.
                }
                // Этап 5: точка, если хоть один режим узла расходится с baseline.
                // Вызовы идут на пуле, внутри только чтения заголовков.
                if (!unsaved && index.IsUnsavedTrace(id, mode))
                    unsaved = true;
            }
            result.Add((node, count, latest, unsaved));
        }
        return result;
    }

    private bool HasStoredDraftTraces(WindowNode node) =>
        node.MapId.Length != 0 && (_draftViewIndex?.GetModes(node.MapId).Count ?? 0) > 0;

    // Element for selection: live HWNDs describe as usual, dead ones become
    // offline stubs stamped with the shown tree's target identity so the
    // card, pill and stored-trace loader keep working without a window.
    // Стиль, прямоугольник и тексты — из сохранённых данных узла (карта),
    // поэтому офлайн-карточка заполнена, как у живого окна.
    private WindowElement DraftElementForNode(WindowNode node)
    {
        if (!NativeMethods.IsWindow(node.Hwnd))
            return OfflineDraftElement(node);
        var live = WindowProbe.Describe(node.Hwnd);
        // The target was minimized after the tree was built: live geometry
        // is parked (-32000) junk. Show the stored snapshot rect instead —
        // same card, last-good position.
        if (WindowProbe.IsParkedRect(live.Rect) && node.MapId.Length != 0)
        {
            var stored = _draftViewMap?.Entries.FirstOrDefault(e => e.Id == node.MapId);
            if (stored is not null)
            {
                var rect = new NativeMethods.RECT
                {
                    Left = stored.Left,
                    Top = stored.Top,
                    Right = stored.Right,
                    Bottom = stored.Bottom,
                };
                live.Rect = rect;
                live.HighlightRect = rect;
                // Карточка говорит, что размеры — сохранённые, а не с экрана:
                // у свёрнутого окна живая геометрия припаркована.
                live.GeometrySource = "window minimized";
                StudioLog.Info($"element card: parked live rect replaced with stored snapshot for {node.MapId}.");
            }
        }
        return live;
    }

    private WindowElement OfflineDraftElement(WindowNode node) => new()
    {
        Hwnd = node.Hwnd,
        ClassName = node.ClassName,
        Title = node.Title,
        ProcessId = _draftViewPid,
        ExeName = _draftViewExe,
        ProcessArch = _draftViewArch,
        IsPopup = node.IsPopup,
        Style = node.Style,
        ExStyle = node.ExStyle,
        Rect = node.Rect,
        HighlightRect = node.Rect,
        // Офлайн-узел: размеры и позиция — из сохранённого снимка, не с экрана.
        // Причина — по состоянию окна цели: свёрнутое окно не «закрыто».
        GeometrySource = node.TargetMinimized ? "window minimized" : "window closed",
    };

    private void OpenNodeTraceFlyout(WindowNode node, FrameworkElement anchor)
    {
        var id = node.MapId;
        var index = _draftViewIndex;
        if (id.Length == 0 || index is null)
            return;
        var rows = new List<(int Mode, TraceDocumentHeader Header)>();
        foreach (var mode in index.GetModes(id))
        {
            if (!index.TryGetTraceFile(id, mode, out var filePath))
                continue;
            try
            {
                using var stream = new FileStream(
                    filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (TraceDocument.TryReadHeader(stream, out var header, out _) && header is not null)
                    rows.Add((mode, header));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                StudioLog.Warn("stored trace header unreadable (" + filePath + "): " + ex.Message);
            }
        }
        if (rows.Count == 0)
            return;
        rows.Sort((a, b) => b.Header.CapturedUtc.CompareTo(a.Header.CapturedUtc));

        // Ширину меню задаёт содержимое: строки сами по себе короткие, и
        // фиксированный минимум (300 px) оставлял справа пустое поле.
        var panel = new StackPanel { Spacing = 0 };
        // Заголовок меню выделяется: класс — полужирным, ниже (если
        // есть) приглушённый титул окна, затем разделитель перед пунктами.
        // Отступ слева 12px — вровень с текстом пунктов (маркер 4 +
        // интервал колонок 8); разделитель ниже идёт на всю ширину.
        panel.Children.Add(new TextBlock
        {
            Text = node.ClassName,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(12, 2, 0, 2),
        });
        if (!string.IsNullOrEmpty(node.Title))
        {
            panel.Children.Add(new TextBlock
            {
                Text = node.Title,
                FontSize = 12,
                Opacity = 0.6,
                MaxWidth = 380,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(12, 0, 0, 2),
            });
        }
        panel.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(0, 4, 0, 4),
            Background = ThemeBrushOr(
                ["DividerStrokeColorDefaultBrush", "ControlStrokeColorDefaultBrush"],
                Windows.UI.Color.FromArgb(255, 128, 128, 128)),
        });
        // Корзинка есть у каждой трассы: копия черновика удаляется файлом,
        // трасса baseline — надгробием в черновике до «Сохранить»
        // (ProjectIndex.TombstonePath). «Удалить всё» — если удалять есть что.
        var hasDraftTraces = rows.Any(r => index.CanDeleteTrace(id, r.Mode));
        Flyout? flyout = null;
        foreach (var (mode, header) in rows)
        {
            var modeName = string.IsNullOrEmpty(header.CaptureModeName)
                ? TraceStimulusColors.NameOf(mode)
                : header.CaptureModeName;
            var rowText = $"{modeName} · " +
                          $"{header.CapturedUtc.ToLocalTime():g} · " +
                          $"{header.EntryCount:N0}";
            var isDraft = index.CanDeleteTrace(id, mode);
            panel.Children.Add(MakeFlyoutMenuRow(
                TraceStimulusColors.ToBrush(
                    Enum.IsDefined(typeof(TraceStimulusMode), mode)
                        ? (TraceStimulusMode)mode
                        : TraceStimulusMode.Default),
                rowText,
                rowText,
                onPick: () =>
                {
                    flyout?.Hide();
                    // Пункт меню — тот же выбор элемента, что клик по строке:
                    // узел становится выбранным в дереве (рамка, прокрутка,
                    // карточка, путь), иначе комбобокс и загруженная трасса
                    // относились бы к узлу, которого в дереве не видно.
                    if (SelectNodeInTree(node) is not { } info)
                        return;
                    SelectStimulusMode(mode);
                    LoadStoredTraceForNode(info, node);
                },
                onDelete: isDraft
                    ? () =>
                    {
                        flyout?.Hide();
                        DeleteStoredTrace(node, mode);
                    }
                    : null,
                deleteTip: T("Trace_NodeDeleteTrace"),
                unsaved: index.IsUnsavedTrace(id, mode)));
        }
        if (hasDraftTraces)
        {
            var deleteAllText = T("Trace_NodeDeleteAll");
            panel.Children.Add(MakeFlyoutMenuRow(
                null,
                deleteAllText,
                deleteAllText,
                onPick: () =>
                {
                    flyout?.Hide();
                    DeleteStoredTrace(node, null);
                },
                onDelete: null,
                deleteTip: null,
                textMargin: new Thickness(12, 0, 0, 0)));
        }

        // Обнуляем только внутренний паддинг презентера; остальное (фон,
        // рамка, скругления) наследуем от стиля по умолчанию, иначе меню
        // теряет скруглённые углы.
        var presenterStyle = new Style(typeof(FlyoutPresenter));
        var appResources = Application.Current.Resources;
        if (appResources.TryGetValue("DefaultFlyoutPresenterStyle", out var namedPresenter) &&
            namedPresenter is Style namedStyle)
            presenterStyle.BasedOn = namedStyle;
        else if (appResources.TryGetValue(typeof(FlyoutPresenter), out var implicitPresenter) &&
            implicitPresenter is Style implicitStyle)
            presenterStyle.BasedOn = implicitStyle;
        presenterStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));

        flyout = new Flyout
        {
            Content = panel,
            FlyoutPresenterStyle = presenterStyle,
        };
        flyout.ShowAt(anchor);
    }

    // Цельный пункт меню: ховер — на всю ширину строки (включая текст и
    // зону корзинки), корзинка — внутри пункта справа. Кнопки остаются
    // встык к краям меню: боковых отступов нет, только вертикальные.
    // Янтарная точка «несохранено» (этап 5): та же метка, что у бейджа узла.
    private static readonly Brush UnsavedDotBrush = new SolidColorBrush(
        Windows.UI.Color.FromArgb(255, 232, 163, 61));

    private Grid MakeFlyoutMenuRow(
        Brush? marker, string text, string automationName,
        Action onPick, Action? onDelete, string? deleteTip,
        Thickness? textMargin = null, bool unsaved = false)
    {
        var transparent = new SolidColorBrush(
            Windows.UI.Color.FromArgb(0, 0, 0, 0));
        var row = new Grid
        {
            Background = transparent,
            Padding = new Thickness(0, 6, 0, 6),
            ColumnSpacing = 8,
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(1, GridUnitType.Star),
        });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (marker is not null)
        {
            var bar = new Border
            {
                Width = 4,
                Background = marker,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            bar.SetValue(Grid.ColumnProperty, 0);
            row.Children.Add(bar);
        }
        var label = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (unsaved)
        {
            label.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
            {
                Text = "● ",
                Foreground = UnsavedDotBrush,
            });
            label.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = text });
        }
        else
        {
            label.Text = text;
        }
        if (textMargin.HasValue)
            label.Margin = textMargin.Value;
        label.SetValue(Grid.ColumnProperty, 1);
        row.Children.Add(label);
        if (onDelete is not null)
        {
            // Компактная корзинка: без MinWidth кнопки по умолчанию, ровно под
            // значок — иначе Grid строки растягивался на ширину стандартной кнопки.
            var trash = new Button
            {
                Background = transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                MinWidth = 0,
                MinHeight = 0,
                Width = 28,
                Height = 24,
                VerticalAlignment = VerticalAlignment.Center,
                Content = new FontIcon { Glyph = "\uE74D", FontSize = 12 },
            };
            if (deleteTip is not null)
                ToolTipService.SetToolTip(trash, deleteTip);
            // Кнопка гасит нажатие: до строки оно не всплывает.
            trash.Click += (_, _) => onDelete();
            trash.SetValue(Grid.ColumnProperty, 2);
            row.Children.Add(trash);
        }
        // PointerEntered/Exited всплывают от детей (корзинка, подпись): уход
        // курсора с корзинки на строку приходил строке как Exited и гасил
        // ховер — подсветка мигала. Реагируем только на события самой строки.
        row.PointerEntered += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, row))
                row.Background = FlyoutMenuHoverBrush();
        };
        row.PointerExited += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, row))
                row.Background = transparent;
        };
        row.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(row).Properties.IsLeftButtonPressed)
                onPick();
        };
        // Клавиатура: пункт таб-стоп с активацией Enter/Space и именем
        // для скринридера; фокус подсвечивается тем же ховером.
        row.IsTabStop = true;
        row.GotFocus += (_, _) => row.Background = FlyoutMenuHoverBrush();
        row.LostFocus += (_, _) => row.Background = transparent;
        row.KeyDown += (_, e) =>
        {
            if (e.Key is VirtualKey.Enter or VirtualKey.Space)
            {
                e.Handled = true;
                onPick();
            }
        };
        AutomationProperties.SetName(row, automationName);
        return row;
    }

    // Штатная кисть ховера пунктов меню; запасной вариант — тихая заливка.
    private static Brush FlyoutMenuHoverBrush() => ThemeBrushOr(
        ["MenuFlyoutItemBackgroundPointerOver", "SubtleFillColorSecondaryBrush"],
        Windows.UI.Color.FromArgb(255, 128, 128, 128));

    // Кисть из ресурсов темы по первому найденному ключу.
    private static Brush ThemeBrushOr(string[] keys, Windows.UI.Color fallback)
    {
        var resources = Application.Current.Resources;
        foreach (var key in keys)
        {
            if (resources.TryGetValue(key, out var value) && value is Brush brush)
                return brush;
        }
        return new SolidColorBrush(fallback);
    }

    private void DeleteStoredTrace(WindowNode node, int? mode)
    {
        // Format v2: flat trace files, no folder pruning needed.
        var id = node.MapId;
        var index = _draftViewIndex;
        if (id.Length == 0 || index is null)
            return;
        var targets = mode.HasValue
            ? new List<int> { mode.Value }
            : new List<int>(index.GetModes(id));
        foreach (var target in targets)
        {
            if (!index.CanDeleteTrace(id, target))
                continue;
            try
            {
                // Копия черновика (или трасса свободного анализа) — удаляется файл.
                if (index.IsDraftTrace(id, target) || index.BaselineTraces.Count == 0)
                {
                    if (index.TryGetTraceFile(id, target, out var filePath) && File.Exists(filePath))
                        File.Delete(filePath);
                }
                // Трасса baseline проекта: baseline не правится до «Сохранить» —
                // в черновик ложится надгробие, оверлей и сборка бандла её скрывают.
                if (index.TryGetBaselineTraceFile(id, target, out _) && _workspace is { } ws)
                {
                    var tombstone = ProjectIndex.TombstonePath(ws.DraftDir, id, target);
                    Directory.CreateDirectory(Path.GetDirectoryName(tombstone)!);
                    if (!File.Exists(tombstone))
                        File.WriteAllBytes(tombstone, Array.Empty<byte>());
                }
                StudioLog.Info(
                    $"deleted stored {TraceStimulusColors.NameOf(target)} trace for {DisplayPathOrId(id)}.");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                StudioLog.Warn("stored trace delete failed: " + ex.Message);
            }
        }
        RefreshDraftViewIndex();
        QueueDraftMarksRefresh();
        // If the deleted trace is on screen, reload through the normal path:
        // an empty list for a missing file, the surviving trace otherwise.
        // Identity is the model node (not the HWND: offline snapshots share
        // Hwnd zero; the id comes from the model for the same reason).
        if (ReferenceEquals(_selectedNode, node) &&
            (!mode.HasValue || mode.Value == (int)_traceStimulusMode) &&
            _selected is not null)
            LoadStoredTraceForNode(_selected, node);
    }
}
