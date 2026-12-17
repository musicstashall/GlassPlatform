using System.Globalization;
using GlassSettings.Services;
using GlassSettings.Strings;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;

namespace GlassSettings.Controls;

/// <summary>Vertical crash-analysis checklist with one animated check per completed stage.</summary>
internal sealed class CrashDumpAnalysisSteps : UserControl
{
    private readonly CrashDumpAnalysisStepTracker _tracker = new();
    private readonly StepRow[] _rows = new StepRow[CrashDumpAnalysisStepTracker.Count];
    private readonly StackPanel _list = new() { Spacing = 2 };

    public CrashDumpAnalysisSteps()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Content = _list;
        AutomationProperties.SetName(this, GlassSettingsResources.Get("CrashReportDialog_Steps"));
        for (var index = 0; index < _rows.Length; index++)
        {
            var row = new StepRow((CrashDumpAnalysisStage)index, index > 0, index < _rows.Length - 1);
            _rows[index] = row;
            _list.Children.Add(row.Root);
        }

        ActualThemeChanged += (_, _) =>
        {
            foreach (var row in _rows)
                row.RefreshTheme();
        };
        Unloaded += (_, _) =>
        {
            foreach (var row in _rows)
                row.StopAnimation();
        };
    }

    public void Update(CrashDumpAnalysisProgress progress)
    {
        if (!_tracker.Update(progress))
            return;

        foreach (var row in _rows)
            row.SetState(_tracker.Get(row.Stage), animate: true);
    }

    public void Reset()
    {
        _tracker.Reset();
        foreach (var row in _rows)
            row.Reset();
    }

    private sealed class StepRow
    {
        private const double CheckLength = 17;
        private static readonly TimeSpan PopDuration = TimeSpan.FromMilliseconds(360);
        private static readonly TimeSpan DrawDuration = TimeSpan.FromMilliseconds(280);
        private static readonly TimeSpan DrawDelay = TimeSpan.FromMilliseconds(65);

        private readonly Grid _marker = new() { Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center };
        private readonly Ellipse _circle = new() { Width = 20, Height = 20, StrokeThickness = 1 };
        private readonly TextBlock _number = new() { FontSize = 8, FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        private readonly ProgressRing _ring = new() { Width = 20, Height = 20, Visibility = Visibility.Collapsed };
        private readonly XamlPath _check = new() { Width = 16, Height = 16, Stretch = Stretch.None,
            StrokeThickness = 1.8, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed };
        private readonly Border _skipMark = new() { Width = 8, Height = 1.5, CornerRadius = new CornerRadius(1),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        private readonly TextBlock _label = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly TextBlock _stateLabel = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap, Visibility = Visibility.Collapsed };
        private readonly CompositeTransform _transform = new();
        private readonly List<Border> _connectors = new();
        private readonly string _name;
        private CrashDumpAnalysisStepState? _state;
        private string? _skipReason;
        private string? _tooltip;
        private Storyboard? _storyboard;
        private bool _animateWhenLoaded;

        public StepRow(CrashDumpAnalysisStage stage, bool topConnector, bool bottomConnector)
        {
            Stage = stage;
            _name = GlassSettingsResources.Get(CrashDumpAnalysisProgress.For(stage).ResourceKey);
            _number.Text = ((int)stage + 1).ToString("00", CultureInfo.InvariantCulture);
            _label.Text = _name;

            var figure = new PathFigure { StartPoint = new Windows.Foundation.Point(3, 8), Segments = new PathSegmentCollection() };
            figure.Segments.Add(new LineSegment { Point = new Windows.Foundation.Point(6.5, 11.5) });
            figure.Segments.Add(new LineSegment { Point = new Windows.Foundation.Point(13, 4.5) });
            var geometry = new PathGeometry { Figures = new PathFigureCollection() };
            geometry.Figures.Add(figure);
            _check.Data = geometry;
            _check.StrokeDashArray = new DoubleCollection { CheckLength, CheckLength };

            _marker.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
            _marker.RenderTransform = _transform;
            AutomationProperties.SetAccessibilityView(_marker, AccessibilityView.Raw);
            _marker.Children.Add(_circle);
            _marker.Children.Add(_number);
            _marker.Children.Add(_ring);
            _marker.Children.Add(_check);
            _marker.Children.Add(_skipMark);

            var grid = new Grid { ColumnSpacing = 4 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var connector = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
            connector.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            connector.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            AutomationProperties.SetAccessibilityView(connector, AccessibilityView.Raw);
            if (topConnector)
                AddConnector(connector, 0, new Thickness(0, 0, 0, 10));
            if (bottomConnector)
                AddConnector(connector, 1, new Thickness(0, 10, 0, 0));
            Grid.SetColumn(connector, 0);
            grid.Children.Add(connector);
            Grid.SetColumn(_marker, 0);
            grid.Children.Add(_marker);
            Grid.SetColumn(_label, 1);
            grid.Children.Add(_label);
            Grid.SetColumn(_stateLabel, 2);
            grid.Children.Add(_stateLabel);

            Root = new Border { Child = grid, MinHeight = 32, Padding = new Thickness(0, 0, 8, 0),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6) };
            Root.Loaded += (_, _) =>
            {
                if (_animateWhenLoaded)
                {
                    _animateWhenLoaded = false;
                    AnimateCompletion();
                }
            };
            SetState(new CrashDumpAnalysisStep(stage, CrashDumpAnalysisStepState.Pending), animate: false);
        }

        public CrashDumpAnalysisStage Stage { get; }
        public Border Root { get; }

        public void Reset()
        {
            StopAnimation();
            _state = null;
            _skipReason = null;
            SetState(new CrashDumpAnalysisStep(Stage, CrashDumpAnalysisStepState.Pending), animate: false);
        }

        public void SetState(CrashDumpAnalysisStep step, bool animate)
        {
            if (_state == step.State && _skipReason == step.SkipReason)
                return;

            var previous = _state;
            _state = step.State;
            _skipReason = step.SkipReason;
            if (previous == CrashDumpAnalysisStepState.Completed)
                StopAnimation();
            ApplyChrome();

            if (step.State == CrashDumpAnalysisStepState.Completed && previous != CrashDumpAnalysisStepState.Completed && animate)
                AnimateCompletion();
            else if (step.State != CrashDumpAnalysisStepState.Completed)
                SetFinalVisual();
        }

        public void RefreshTheme() => ApplyChrome();

        public void StopAnimation()
        {
            var storyboard = _storyboard;
            _storyboard = null;
            _animateWhenLoaded = false;
            storyboard?.Stop();
            SetFinalVisual();
        }

        private void AddConnector(Grid grid, int row, Thickness margin)
        {
            var line = new Border { Width = 1, HorizontalAlignment = HorizontalAlignment.Center, Margin = margin, Opacity = 0.7 };
            Grid.SetRow(line, row);
            grid.Children.Add(line);
            _connectors.Add(line);
        }

        private void ApplyChrome()
        {
            var state = _state ?? CrashDumpAnalysisStepState.Pending;
            var primary = AppThemeVisualResolver.ResolveThemeBrush("TextFillColorPrimaryBrush");
            var secondary = AppThemeVisualResolver.ResolveThemeBrush("TextFillColorSecondaryBrush");
            var tertiary = AppThemeVisualResolver.ResolveThemeBrush("TextFillColorTertiaryBrush");
            var accent = AppThemeVisualResolver.ResolveThemeBrush("AccentTextFillColorPrimaryBrush");
            var success = AppThemeVisualResolver.ResolveThemeBrush("SystemFillColorSuccessBrush");
            var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

            Root.Background = state == CrashDumpAnalysisStepState.Active ? Tint(accent, 0x20) : transparent;
            Root.BorderBrush = state == CrashDumpAnalysisStepState.Active ? Tint(accent, 0x55) : transparent;
            _label.Foreground = state is CrashDumpAnalysisStepState.Active or CrashDumpAnalysisStepState.Completed ? primary
                : state == CrashDumpAnalysisStepState.Skipped ? secondary : tertiary;
            _label.FontWeight = state == CrashDumpAnalysisStepState.Active ? FontWeights.SemiBold : FontWeights.Normal;
            _number.Foreground = tertiary;
            _number.Visibility = state == CrashDumpAnalysisStepState.Pending ? Visibility.Visible : Visibility.Collapsed;
            _ring.Foreground = accent;
            _ring.Visibility = state == CrashDumpAnalysisStepState.Active ? Visibility.Visible : Visibility.Collapsed;
            _ring.IsActive = state == CrashDumpAnalysisStepState.Active && ExpanderBodyTransition.ShouldAnimate();
            _circle.Stroke = state switch
            {
                CrashDumpAnalysisStepState.Completed => success,
                CrashDumpAnalysisStepState.Active => Tint(accent, 0x70),
                _ => tertiary,
            };
            _circle.Fill = state == CrashDumpAnalysisStepState.Completed
                ? AppThemeVisualResolver.ResolveThemeBrush("SystemFillColorSuccessBackground") : transparent;
            _circle.StrokeDashArray = state == CrashDumpAnalysisStepState.Skipped
                ? new DoubleCollection { 2, 2 } : new DoubleCollection();
            _check.Stroke = success;
            _check.Visibility = state == CrashDumpAnalysisStepState.Completed ? Visibility.Visible : Visibility.Collapsed;
            _skipMark.Background = tertiary;
            _skipMark.Visibility = state == CrashDumpAnalysisStepState.Skipped ? Visibility.Visible : Visibility.Collapsed;
            _stateLabel.Foreground = secondary;
            _stateLabel.Text = state == CrashDumpAnalysisStepState.Skipped
                ? GlassSettingsResources.Get("CrashReportDialog_StateSkipped") : string.Empty;
            _stateLabel.Visibility = state == CrashDumpAnalysisStepState.Skipped ? Visibility.Visible : Visibility.Collapsed;

            foreach (var line in _connectors)
                line.Background = AppThemeVisualResolver.ResolveThemeBrush("DividerStrokeColorDefaultBrush");

            var stateName = GlassSettingsResources.Get(StateResource(state));
            var reason = _skipReason is null ? null : GlassSettingsResources.Get(_skipReason);
            var accessibleName = reason is null ? $"{_name} — {stateName}" : $"{_name} — {stateName}: {reason}";
            AutomationProperties.SetName(Root, accessibleName);
            var tooltip = reason ?? _name;
            if (_tooltip != tooltip)
            {
                _tooltip = tooltip;
                GlassSettingsToolTipService.SetToolTip(Root, tooltip);
            }
        }

        private void AnimateCompletion()
        {
            if (!ExpanderBodyTransition.ShouldAnimate())
            {
                SetFinalVisual();
                return;
            }
            if (!Root.IsLoaded)
            {
                _animateWhenLoaded = true;
                SetFinalVisual();
                return;
            }

            StopAnimation();
            _marker.Opacity = 0;
            _transform.ScaleX = 0.55;
            _transform.ScaleY = 0.55;
            _check.StrokeDashOffset = CheckLength;

            var storyboard = new Storyboard();
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            AddAnimation(storyboard, _marker, nameof(UIElement.Opacity), 0, 1, PopDuration, TimeSpan.Zero, ease);
            var popEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.3 };
            AddAnimation(storyboard, _transform, nameof(CompositeTransform.ScaleX), 0.55, 1, PopDuration, TimeSpan.Zero, popEase);
            AddAnimation(storyboard, _transform, nameof(CompositeTransform.ScaleY), 0.55, 1, PopDuration, TimeSpan.Zero, popEase);
            AddAnimation(storyboard, _check, nameof(XamlPath.StrokeDashOffset), CheckLength, 0, DrawDuration, DrawDelay, ease);
            _storyboard = storyboard;
            storyboard.Completed += (_, _) =>
            {
                if (!ReferenceEquals(_storyboard, storyboard))
                    return;
                _storyboard = null;
                SetFinalVisual();
            };
            try
            {
                storyboard.Begin();
            }
            catch
            {
                StopAnimation();
            }
        }

        private static void AddAnimation(Storyboard storyboard, DependencyObject target, string property,
            double from, double to, TimeSpan duration, TimeSpan delay, EasingFunctionBase ease)
        {
            var animation = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = duration,
                BeginTime = delay,
                EasingFunction = ease,
                FillBehavior = FillBehavior.HoldEnd,
                EnableDependentAnimation = true,
            };
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            storyboard.Children.Add(animation);
        }

        private void SetFinalVisual()
        {
            _marker.Opacity = 1;
            _transform.ScaleX = 1;
            _transform.ScaleY = 1;
            _check.StrokeDashOffset = 0;
        }

        private static Brush Tint(Brush brush, byte alpha) => brush is SolidColorBrush solid
            ? new SolidColorBrush(Color.FromArgb(alpha, solid.Color.R, solid.Color.G, solid.Color.B)) : brush;

        private static string StateResource(CrashDumpAnalysisStepState state) => state switch
        {
            CrashDumpAnalysisStepState.Active => "CrashReportDialog_StateActive",
            CrashDumpAnalysisStepState.Completed => "CrashReportDialog_StateCompleted",
            CrashDumpAnalysisStepState.Skipped => "CrashReportDialog_StateSkipped",
            _ => "CrashReportDialog_StatePending",
        };
    }
}
