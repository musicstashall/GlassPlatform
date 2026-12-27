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


    // ── API перехватов (левая колонка, верх) ────────────────────────────────
    // Каталог 16 API сгруппирован по DLL; чекбокс листа синхронизируется
    // с выбранными строками TraceList (Selected -> UpdateTracePreview).
    private sealed class ApiTreeNode : INotifyPropertyChanged
    {
        private bool _isChecked;
        public bool IsGroup { get; set; }
        public string Header { get; set; } = "";
        public string? Api { get; set; }
        public string SessionTag { get; set; } = "";
        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked == value) return;
                _isChecked = value;
                OnPropertyChanged(nameof(IsChecked));
            }
        }
        public CheckBox? Box { get; set; }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged(string name) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private sealed class ApiGroupState
    {
        public required TextBlock Chevron { get; init; }
        public string ModuleName { get; set; } = "";
        public Border? HeaderSurface { get; set; }
        public CheckBox? Box { get; set; }
        public List<ApiTreeNode> Children { get; } = [];
        public List<UIElement> Rows { get; } = [];
        public bool Expanded { get; set; } = true;
    }

    // Все узлы дерева API (для фильтра детуров зонда: отмеченные —
    // единственные устанавливаемые в подопытном процессе).
    private readonly List<ApiTreeNode> _apiTreeNodes = [];
    private readonly List<ApiGroupState> _apiTreeGroups = [];
    private bool _apiTreeSelectionChanging;
    private string _apiTreeFilter = "";

    // id отмеченных в дереве API; пустой список — фильтр не задан
    // (ApiProbe ставит все детуры).
    private List<uint> CheckedApiFilterIds()
    {
        var ids = new List<uint>();
        foreach (var node in _apiTreeNodes)
        {
            if (node.IsChecked && node.Api is not null &&
                PatchSessionClient.TryApiIdForName(node.Api, out var id))
                ids.Add(id);
        }
        return ids;
    }

    // Все детуры зонда (DebugDetourHooks + сессии + GradientFill): дерево
    // выбора для фильтра зонда. Патчевые API (каталог) дополнительно
    // переключают Selected в конструкторе патчей.
    // Сессионные API (BeginPaint/EndPaint/GetDC/GetDCEx/ReleaseDC/
    // CreateCompatibleDC/DeleteDC) в список не попадают: их детуры
    // ставятся всегда, независимо от выбора (как в PaintDispatcher).
    private static readonly (string Api, string Session)[] ProbeApis =
    [
        ("uxtheme!DrawThemeBackground", "paint"),
        ("uxtheme!DrawThemeBackgroundEx", "paint"),
        ("uxtheme!DrawThemeText", "getdc"),
        ("uxtheme!DrawThemeTextEx", "getdc"),
        ("uxtheme!GetThemeColor", ""),
        ("uxtheme!DrawTextWithGlow", "getdc"),
        ("uxtheme!SetSystemVisualStyle", ""),
        ("uxtheme!BeginBufferedPaint", ""),
        ("uxtheme!EndBufferedPaint", ""),
        ("uxtheme!BufferedPaintClear", ""),
        ("uxtheme!BufferedPaintSetAlpha", ""),
        ("user32!DrawTextW", "getdc"),
        ("user32!DrawTextA", "getdc"),
        ("user32!DrawTextExW", "getdc"),
        ("user32!DrawTextExA", "getdc"),
        ("user32!FillRect", "paint"),
        ("user32!AnimateWindow", ""),
        ("user32!SetClassLongPtrW", ""),
        ("user32!GetSysColorBrush", ""),
        ("user32!GetStockObject", ""),
        ("user32!GetSysColor", ""),
        ("gdi32!SetDCBrushColor", ""),
        ("user32!SetWindowCompositionAttribute", ""),
        ("gdi32!ExtTextOutW", "getdc"),
        ("gdi32!ExtTextOutA", "getdc"),
        ("gdi32!TextOutW", "getdc"),
        ("gdi32!TextOutA", "getdc"),
        ("gdi32!TabbedTextOutW", "getdc"),
        ("gdi32!TabbedTextOutA", "getdc"),
        ("gdi32!BitBlt", "paint"),
        ("gdi32!PatBlt", "paint"),
        ("gdi32!Rectangle", "paint"),
        ("gdi32!SetBkColor", "paint"),
        ("gdi32!CreateSolidBrush", ""),
        ("gdi32!SetDIBits", "paint"),
        ("gdi32!GdiDrawStream", "paint"),
        ("dwmapi!DwmExtendFrameIntoClientArea", ""),
        ("dwmapi!DwmEnableBlurBehindWindow", ""),
        ("dwmapi!DwmSetWindowAttribute", ""),
        ("msimg32!GradientFill", "paint"),
        ("dui70!PaintBackground", "paint"),
        ("gdi32!SelectObject", "paint"),
        ("gdi32!DeleteObject", ""),
        ("gdi32!CreateCompatibleBitmap", "paint"),
        ("gdi32!GetObjectW", ""),
        ("gdi32!GetObjectType", ""),
        ("gdi32!CreateRectRgn", "paint"),
        ("gdi32!GetClipRgn", "paint"),
        ("gdi32!SelectClipRgn", "paint"),
        ("gdi32!ExtSelectClipRgn", "paint"),
        ("gdi32!IntersectClipRect", "paint"),
        ("gdi32!ExcludeClipRect", "paint"),
        ("gdi32!GetRandomRgn", "paint"),
        ("gdi32!OffsetRgn", "paint"),
        ("gdi32!GetLayout", "paint"),
        ("gdi32!GetBoundsRect", "paint"),
        ("gdi32!SetBoundsRect", "paint"),
        ("gdi32!SetBkMode", "paint"),
        ("gdi32!SetTextColor", "paint"),
        ("gdi32!GetTextMetricsW", "paint"),
        ("gdi32!MoveToEx", "paint"),
        ("gdi32!SetTextAlign", "paint"),
        ("gdi32!GetDeviceCaps", "paint"),
        ("gdi32!GdiFlush", ""),
        ("gdi32!CreatePen", ""),
        ("gdi32!CreateFontW", ""),
    ];

    // Тот же жёлтый asset, что используется в GlassSettings file dialog.
    // Сначала читаем файл из каталога unpackaged app, затем используем
    // ms-appx fallback для packaged-сценария.
    private static ImageSource? LoadApiFolderIcon()
    {
        try
        {
            var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Assets", "folder.png"));
            if (File.Exists(path))
                return new BitmapImage(new Uri($"file:///{path.Replace('\\', '/')}"));
        }
        catch
        {
            // fallback ниже
        }
        try
        {
            return new BitmapImage(new Uri("ms-appx:///Assets/folder.png"));
        }
        catch
        {
            return null;
        }
    }

    private void BuildApiTree()
    {
        ApiTreePanel.Children.Clear();
        _apiTreeNodes.Clear();
        _apiTreeGroups.Clear();
        var catalogSession = GlassPatchCatalog.Hooks.ToDictionary(
            h => h.Api, h => h.DefaultSession, StringComparer.OrdinalIgnoreCase);
        // Маска выбора из реестра: бит i — ProbeApis[i]. Нет значения —
        // все включены (как по умолчанию).
        var savedMask = StudioProbeApis.Load();
        var probeApiIndex = ProbeApis.Select((p, i) => (p, i))
            .ToDictionary(x => x.p.Api, x => x.i, StringComparer.OrdinalIgnoreCase);
        var folderIcon = LoadApiFolderIcon();
        foreach (var group in ProbeApis
                     .GroupBy(p => p.Api.Split('!')[0], StringComparer.OrdinalIgnoreCase)
                     .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var state = new ApiGroupState
            {
                ModuleName = group.Key,
                Chevron = new TextBlock { Text = "▾", FontSize = 10, Width = 14, VerticalAlignment = VerticalAlignment.Center }
            };
            var groupBox = new CheckBox
            {
                IsThreeState = true,
                Height = TraceLogRowViewModel.RowHeight,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Tag = state,
            };
            state.Box = groupBox;
            _apiTreeGroups.Add(state);
            var header = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Height = TraceLogRowViewModel.RowHeight,
                MinHeight = TraceLogRowViewModel.RowHeight,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            header.Children.Add(groupBox);
            header.Children.Add(state.Chevron);
            header.Children.Add(new Image
            {
                Source = folderIcon,
                // Larger than the 20 px group checkbox; keep child rows
                // aligned with the group label below.
                Width = 24,
                Height = 24,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
            });
            header.Children.Add(new TextBlock
            {
                Text = group.Key + ".dll",
                Style = (Style)RootGrid.Resources["ApiGroupHeaderStyle"],
                VerticalAlignment = VerticalAlignment.Center,
            });
            header.Tag = state;
            header.Tapped += ApiGroupHeader_Tapped;
            var headerSurface = CreateApiTreeSurface(header);
            state.HeaderSurface = headerSurface;
            ApiTreePanel.Children.Add(headerSurface);

            foreach (var probeApi in group.OrderBy(p => p.Api, StringComparer.OrdinalIgnoreCase))
            {
                var node = new ApiTreeNode
                {
                    IsGroup = false,
                    Header = probeApi.Api.Split('!')[1],
                    Api = probeApi.Api,
                    // Тег сессии: из каталога патчей, если API патчевый,
                    // иначе из таблицы ProbeApis.
                    SessionTag = catalogSession.TryGetValue(probeApi.Api, out var sessionTag) ? sessionTag : probeApi.Session,
                };
                _apiTreeNodes.Add(node);
                state.Children.Add(node);
                var row = new Grid
                {
                    ColumnSpacing = 6,
                    Height = TraceLogRowViewModel.RowHeight,
                    MinHeight = TraceLogRowViewModel.RowHeight,
                    // Parent row has a 24 px folder column (8 px wider than
                    // the previous icon); preserve the label/checkbox alignment.
                    Margin = new Thickness(44, 0, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                // Сохранённая маска из реестра; нет значения — все включены.
                // Индексы ≥64 в одну QWord-маску не помещаются и всегда
                // включены (порядок ProbeApis — контракт маски, см. docs).
                var enabled = savedMask is null || probeApiIndex[probeApi.Api] >= 64 ||
                              (savedMask.Value & (1UL << probeApiIndex[probeApi.Api])) != 0;
                var box = new CheckBox
                {
                    Height = TraceLogRowViewModel.RowHeight,
                    MinWidth = 0,
                    MinHeight = 0,
                    Padding = new Thickness(0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Tag = node,
                    IsChecked = enabled,
                };
                box.Checked += ApiTreeToggle_Click;
                box.Unchecked += ApiTreeToggle_Click;
                node.Box = box;
                node.IsChecked = enabled;
                row.Children.Add(box);
                var nameText = new TextBlock
                {
                    Text = node.Header,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.NoWrap,
                };
                Grid.SetColumn(nameText, 1);
                row.Children.Add(nameText);
                var (bg, fg) = SessionPillColors(node.SessionTag);
                var tag = new Border
                {
                    Padding = new Thickness(6, 2, 6, 2),
                    CornerRadius = new CornerRadius(8),
                    Background = new SolidColorBrush(bg),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(tag, 2);
                tag.Child = new TextBlock
                {
                    Text = node.SessionTag,
                    FontSize = 10,
                    Foreground = new SolidColorBrush(fg),
                };
                row.Children.Add(tag);
                var surface = CreateApiTreeSurface(row);
                state.Rows.Add(surface);
                ApiTreePanel.Children.Add(surface);
            }

            // A group checkbox is indeterminate when only part of its subtree
            // is selected. Attach handlers after restoring the saved mask so
            // initialization cannot recursively toggle the group.
            groupBox.IsChecked = GetApiGroupCheckState(state.Children);
            groupBox.Checked += ApiTreeGroupToggle_Click;
            groupBox.Unchecked += ApiTreeGroupToggle_Click;
            groupBox.Indeterminate += ApiTreeGroupToggle_Click;
        }
        ApplyApiTreeFilter();
    }

    private Border CreateApiTreeSurface(UIElement content)
    {
        var layout = new Grid { Height = TraceLogRowViewModel.RowHeight };
        layout.Children.Add(content);
        var highlight = new Border
        {
            Margin = new Thickness(1),
            BorderThickness = new Thickness(3),
            CornerRadius = new CornerRadius(6),
            BorderBrush = WindowNode.NoHighlightBrush,
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
            IsHitTestVisible = false,
        };
        layout.Children.Add(highlight);
        var surface = new Border
        {
            Height = TraceLogRowViewModel.RowHeight,
            MinHeight = TraceLogRowViewModel.RowHeight,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = layout,
            Tag = highlight,
        };
        surface.PointerEntered += ApiTreeRow_PointerEntered;
        surface.PointerExited += ApiTreeRow_PointerExited;
        return surface;
    }

    private void UpdateApiTreeEmptyState()
    {
        if (ApiTreeScroll is null || ApiTreeEmptyText is null)
            return;
        var hasNodes = _apiTreeFilter.Length == 0
            ? _apiTreeNodes.Count > 0
            : _apiTreeGroups.Any(g => g.HeaderSurface?.Visibility == Visibility.Visible);
        ApiTreeScroll.Visibility = hasNodes ? Visibility.Visible : Visibility.Collapsed;
        ApiTreeEmptyText.Visibility = hasNodes ? Visibility.Collapsed : Visibility.Visible;
        ApiTreeEmptyText.Text = T(_apiTreeFilter.Length == 0 ? "ApiTree_EmptyHint" : "ApiTree_FilterEmptyHint");
    }

    private static readonly Brush ApiTreeTransparentBrush =
        new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));

    // Полосатость дерева API по видимому порядку строк, как у дерева трассы:
    // чередование пересчитывается при построении и при сворачивании /
    // разворачивании групп, чтобы скрытые строки не сдвигали чётность.
    private void UpdateApiTreeStripes()
    {
        if (ApiTreePanel is null)
            return;
        var altBrush = Application.Current?.Resources["SubtleFillColorTertiaryBrush"] as Brush;
        var index = 0;
        foreach (var child in ApiTreePanel.Children)
        {
            if (child is not Border surface)
                continue;
            var visible = surface.Visibility != Visibility.Collapsed;
            surface.Background = visible && (index++ & 1) == 1 && altBrush is not null
                ? altBrush
                : ApiTreeTransparentBrush;
        }
    }

    private static (Windows.UI.Color Bg, Windows.UI.Color Fg) SessionPillColors(string session) =>
        session switch
        {
            "paint" => (Windows.UI.Color.FromArgb(36, 46, 125, 50), Windows.UI.Color.FromArgb(255, 27, 94, 32)),
            "getdc" => (Windows.UI.Color.FromArgb(36, 123, 31, 162), Windows.UI.Color.FromArgb(255, 74, 20, 140)),
            "compatdc" => (Windows.UI.Color.FromArgb(36, 21, 101, 192), Windows.UI.Color.FromArgb(255, 13, 71, 161)),
            _ => (Windows.UI.Color.FromArgb(36, 97, 97, 97), Windows.UI.Color.FromArgb(255, 66, 66, 66)),
        };

    // Фильтр дерева API — аналогично фильтру дерева окна: совпадение по
    // имени API показывает строку и её группу; совпадение по имени модуля
    // показывает группу целиком со всеми детьми. Пустой фильтр возвращает
    // обычное состояние (раскрытие групп как до фильтра).
    private void ApiTreeFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        _apiTreeFilter = ApiTreeFilterBox.Text.Trim();
        ApplyApiTreeFilter();
    }

    private void ApplyApiTreeFilter()
    {
        var filter = _apiTreeFilter;
        foreach (var group in _apiTreeGroups)
        {
            var moduleMatches = filter.Length > 0 &&
                (group.ModuleName + ".dll").Contains(filter, StringComparison.OrdinalIgnoreCase);
            var groupVisible = filter.Length == 0 || moduleMatches ||
                group.Children.Any(child => ApiTreeNodeMatchesFilter(child, filter));
            if (group.HeaderSurface is { } headerSurface)
                headerSurface.Visibility = groupVisible ? Visibility.Visible : Visibility.Collapsed;
            for (var i = 0; i < group.Children.Count; i++)
            {
                var childVisible = filter.Length == 0
                    ? group.Expanded
                    : moduleMatches || ApiTreeNodeMatchesFilter(group.Children[i], filter);
                group.Rows[i].Visibility = childVisible ? Visibility.Visible : Visibility.Collapsed;
            }
            group.Chevron.Text = filter.Length == 0 && !group.Expanded ? "▸" : "▾";
        }
        UpdateApiTreeEmptyState();
        UpdateApiTreeStripes();
    }

    private static bool ApiTreeNodeMatchesFilter(ApiTreeNode node, string filter) =>
        node.Header.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        (node.Api is not null && node.Api.Contains(filter, StringComparison.OrdinalIgnoreCase));

    private void ApiGroupHeader_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        // A parent checkbox must not also collapse/expand its group.
        if (e.OriginalSource is DependencyObject source &&
            (source is CheckBox || FindAncestor<CheckBox>(source) is not null))
            return;
        if (sender is not StackPanel { Tag: ApiGroupState state })
            return;
        // При активном фильтре раскрытие задаёт фильтр, а не ручной тоггл.
        if (_apiTreeFilter.Length > 0)
            return;
        state.Expanded = !state.Expanded;
        state.Chevron.Text = state.Expanded ? "▾" : "▸";
        foreach (var row in state.Rows)
            row.Visibility = state.Expanded ? Visibility.Visible : Visibility.Collapsed;
        UpdateApiTreeStripes();
    }

    private static bool? GetApiGroupCheckState(IReadOnlyList<ApiTreeNode> children)
    {
        if (children.Count == 0)
            return false;
        var allChecked = true;
        var allUnchecked = true;
        foreach (var child in children)
        {
            allChecked &= child.IsChecked;
            allUnchecked &= !child.IsChecked;
        }
        if (allChecked)
            return true;
        if (allUnchecked)
            return false;
        return null;
    }

    private void SetApiNodeChecked(ApiTreeNode node, bool isChecked)
    {
        node.IsChecked = isChecked;
        if (node.Box is { } box && box.IsChecked != isChecked)
            box.IsChecked = isChecked;
        foreach (var vm in TraceEvents.Where(v => !v.IsSessionHeader &&
                     string.Equals(v.Api, node.Api, StringComparison.OrdinalIgnoreCase)))
        {
            vm.Selected = isChecked;
        }
        // Selected -> NotifyEdited -> UpdateTracePreview
    }

    private void UpdateApiGroupCheckState(ApiGroupState? state)
    {
        if (state is null || state.Box is not { } box)
            return;
        box.IsChecked = GetApiGroupCheckState(state.Children);
    }

    private void SaveApiTreeSelection()
    {
        // Выбор API зонда запоминается исключительно маской
        // ProbeApisMask (бит i — ProbeApis[i]); индексы ≥64 в неё не
        // помещаются и не сохраняются (при загрузке всегда включены).
        ulong mask = 0;
        for (var i = 0; i < ProbeApis.Length; i++)
        {
            if (i < 64 && _apiTreeNodes.FirstOrDefault(n => string.Equals(n.Api, ProbeApis[i].Api, StringComparison.OrdinalIgnoreCase))?.IsChecked == true)
                mask |= 1UL << i;
        }
        StudioProbeApis.Save(mask);
    }

    private void ApiTreeToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_apiTreeSelectionChanging || sender is not CheckBox box ||
            box.Tag is not ApiTreeNode node || node.Api is null)
            return;
        _apiTreeSelectionChanging = true;
        try
        {
            // CheckBox меняет своё состояние раньше обработчика, а ApiTreeNode —
            // отдельный источник для CheckedApiFilterIds и сохраняемой маски.
            SetApiNodeChecked(node, box.IsChecked == true);
            UpdateApiGroupCheckState(_apiTreeGroups.FirstOrDefault(g => g.Children.Contains(node)));
        }
        finally
        {
            _apiTreeSelectionChanging = false;
        }
        SaveApiTreeSelection();
    }

    private void ApiTreeGroupToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_apiTreeSelectionChanging || sender is not CheckBox box ||
            box.Tag is not ApiGroupState state)
            return;
        _apiTreeSelectionChanging = true;
        try
        {
            // Checking a parent is an explicit select-all operation for its
            // complete subtree. Programmatic indeterminate updates are filtered
            // by _apiTreeSelectionChanging and never reach this handler.
            var isChecked = box.IsChecked == true;
            foreach (var child in state.Children)
                SetApiNodeChecked(child, isChecked);
            box.IsChecked = isChecked;
        }
        finally
        {
            _apiTreeSelectionChanging = false;
        }
        SaveApiTreeSelection();
    }

    private static Brush GetTreeRowHoverBackground()
    {
        try
        {
            if (Application.Current.Resources["TreeViewItemBackgroundPointerOver"] is Brush brush)
                return brush;
        }
        catch (KeyNotFoundException)
        {
            // The fallback keeps the manual API rows usable in a minimal
            // ResourceDictionary as well as in the normal WinUI theme.
        }
        return new SolidColorBrush(Windows.UI.Color.FromArgb(32, 0, 120, 215));
    }

    private void ApiTreeRow_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Border surface)
            return;
        surface.Background = GetTreeRowHoverBackground();
        if (surface.Tag is Border highlight)
            highlight.BorderBrush = WindowNode.HoverHighlightBrush;
    }

    private void ApiTreeRow_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Border surface)
            return;
        surface.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        if (surface.Tag is Border highlight)
            highlight.BorderBrush = WindowNode.NoHighlightBrush;
    }
}
