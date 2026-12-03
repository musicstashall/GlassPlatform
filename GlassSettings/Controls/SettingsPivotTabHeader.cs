using GlassSettings.Core.Snapshot;
using GlassSettings.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace GlassSettings.Controls;

/// <summary>Заголовок вкладки Pivot: точка несохранённых изменений перед подписью.</summary>
public sealed class SettingsPivotTabHeader
{
    public UnsavedIndicatorDot Dot { get; }

    public FrameworkElement Root => _root;

    private readonly Border _root;
    private readonly TextBlock _label;
    private readonly TextBlock _parallelMarker;
    private bool _hasParallelFill;

    private SettingsPivotTabHeader(
        UnsavedIndicatorDot dot,
        TextBlock label,
        TextBlock parallelMarker,
        Border root)
    {
        Dot = dot;
        _label = label;
        _parallelMarker = parallelMarker;
        _root = root;
        _root.ActualThemeChanged += (_, _) => RefreshThemeChrome();
    }

    public static SettingsPivotTabHeader Create(string labelText, bool padForFill = false)
    {
        var dot = new UnsavedIndicatorDot
        {
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Severity = SettingsNoticeSeverity.Warning
        };
        var label = new TextBlock
        {
            Text = labelText,
            VerticalAlignment = VerticalAlignment.Center
        };
        var titleLine = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { dot, label }
        };
        var parallelMarker = new TextBlock
        {
            Foreground = AppThemeVisualResolver.ResolveThemeBrush("SystemFillColorCautionBrush"),
            Style = Application.Current.Resources["CaptionTextBlockStyle"] as Style,
            Visibility = Visibility.Collapsed
        };
        var content = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 1,
            Children = { titleLine, parallelMarker }
        };
        var root = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = padForFill ? new Thickness(8, 2, 8, 2) : new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Child = content
        };
        return new SettingsPivotTabHeader(dot, label, parallelMarker, root);
    }

    public void SetLabel(string labelText) => _label.Text = labelText;

    public void SetUnsavedVisible(bool visible)
    {
        Dot.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible)
            Dot.RefreshChrome();
    }

    public void SetParallelBranchWarning(bool visible, string? markerText, string? toolTip)
    {
        _parallelMarker.Text = markerText ?? string.Empty;
        _parallelMarker.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(_parallelMarker, visible ? toolTip : null);
    }

    /// <summary>Мягкая заливка вкладки без обводки (не конфликтует с точкой несохранённых изменений).</summary>
    public void SetParallelFillWarning(bool visible, string? toolTip)
    {
        _hasParallelFill = visible;
        ApplyParallelFillChrome();
        ToolTipService.SetToolTip(_root, visible ? toolTip : null);
    }

    public void RefreshThemeChrome()
    {
        _parallelMarker.Foreground = AppThemeVisualResolver.ResolveThemeBrush("SystemFillColorCautionBrush");
        ApplyParallelFillChrome();
        if (Dot.Visibility == Visibility.Visible)
            Dot.RefreshChrome();
    }

    private void ApplyParallelFillChrome()
    {
        _root.Background = _hasParallelFill
            ? SettingsIndicatorChrome.ResolveBackgroundBrush(SettingsNoticeSeverity.Warning)
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    public void RefreshUnsaved(SettingsCommitScope? scope)
    {
        var pending = scope is { } s && SettingsSession.Current.HasUnsavedInScope(s);
        Dot.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        if (pending)
            Dot.RefreshChrome();
    }
}
