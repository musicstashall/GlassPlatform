using System.Diagnostics;
using System.Globalization;
using System.Text;
using GlassSettings.Controls;
using GlassSettings.Core.Registry;
using GlassSettings.Strings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace GlassSettings.Services;

/// <summary>
/// Hosted-диалог формирования, просмотра, редактирования, копирования, сохранения и отправки
/// текстового отчёта по минидампу (используется и при генерации из списка дампов, и при открытии
/// готовых отчётов из «Журнала отчётов»).
/// </summary>
internal static class CrashDumpReportDialogService
{
    private const double DialogMinWidth = 440;
    private const double AnalyzingDialogMaxWidth = 500;
    private const double ReportReadyDialogMaxWidth = 680;
    private const double DialogMaxHeight = 680;
    private const int CompletionDwellMs = 450;
    private const int UnknownTransferMarkerPercent = 35;

    private static bool _isShowing;

    /// <summary>Сформировать отчёт по минидампу и показать его в диалоге.</summary>
    public static Task ShowAsync(CrashDumpEntry entry)
    {
        if (entry is null)
            return Task.CompletedTask;

        return ShowCoreAsync(
            titleFileName: entry.FileName,
            sourceDumpPath: entry.FullPath,
            existingReportEntry: null);
    }

    /// <summary>Открыть готовый отчёт из «Журнала отчётов» для просмотра, редактирования и отправки.</summary>
    public static Task ShowExistingReportAsync(CrashReportEntry reportEntry)
    {
        if (reportEntry is null)
            return Task.CompletedTask;

        return ShowCoreAsync(
            titleFileName: reportEntry.FileName,
            sourceDumpPath: reportEntry.CompanionDumpPath,
            existingReportEntry: reportEntry);
    }

    private static async Task ShowCoreAsync(
        string titleFileName,
        string? sourceDumpPath,
        CrashReportEntry? existingReportEntry)
    {
        if (_isShowing || App.ShellWindow is null)
            return;

        _isShowing = true;
        using var dialogCts = new CancellationTokenSource();
        CancellationTokenSource? runCts = null;
        HostedDialogHostContext? hostContext = null;
        Microsoft.UI.Dispatching.DispatcherQueueTimer? elapsedTimer = null;

        var isExistingMode = existingReportEntry is not null;
        string? activeReportPath = existingReportEntry?.FullPath;
        string currentReport = string.Empty;
        CrashDumpReportSummary? currentSummary = null;
        var suppressTextChanged = false;
        var hasUnsavedEdits = false;

        string? pendingFeedbackAttachmentPath = null;
        string? pendingFeedbackReportPath = null;
        CrashDumpReportSummary? pendingFeedbackSummary = null;

        try
        {
            var topStack = new StackPanel { Spacing = 12 };

            // Индикатор прогресса (виден во время генерации/пересборки из дампа)
            var progressPanel = new StackPanel
            {
                Spacing = 8,
                Visibility = isExistingMode ? Visibility.Collapsed : Visibility.Visible,
            };
            var progressHeader = new Grid { ColumnSpacing = 12 };
            progressHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            progressHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var progressText = new TextBlock
            {
                Text = GlassSettingsResources.Get("CrashReportDialog_Analyzing"),
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = AppThemeVisualResolver.ResolveThemeBrush("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var progressElapsed = new TextBlock { Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = AppThemeVisualResolver.ResolveThemeBrush("TextFillColorSecondaryBrush"), TextAlignment = TextAlignment.Right,
                Text = string.Format(CultureInfo.CurrentCulture, GlassSettingsResources.Get("CrashReportDialog_Elapsed"), "00:00") };
            Grid.SetColumn(progressElapsed, 1);
            progressHeader.Children.Add(progressText);
            progressHeader.Children.Add(progressElapsed);

            var progressMetrics = new Grid { ColumnSpacing = 12 };
            progressMetrics.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            progressMetrics.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var progressStage = new TextBlock { Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = AppThemeVisualResolver.ResolveThemeBrush("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
            var progressPercent = new TextBlock { Text = "0%", Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = AppThemeVisualResolver.ResolveThemeBrush("AccentTextFillColorPrimaryBrush"),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextAlignment = TextAlignment.Right };
            Grid.SetColumn(progressPercent, 1);
            progressMetrics.Children.Add(progressStage);
            progressMetrics.Children.Add(progressPercent);
            // WinUI binds the template's inner Grid.Height to MinHeight; zero hides both track and fill.
            var progressForeground = AppThemeVisualResolver.ResolveThemeResourceBrush("AccentFillColorDefaultBrush")
                ?? AppThemeVisualResolver.ResolveThemeBrush("AccentTextFillColorPrimaryBrush");
            var progressBackground = AppThemeVisualResolver.ResolveThemeResourceBrush("ControlStrongStrokeColorDefaultBrush")
                ?? new SolidColorBrush(AppThemeVisualResolver.ResolveIsDarkMode()
                    ? Windows.UI.Color.FromArgb(0x8B, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0x72, 0, 0, 0));
            var progressBar = new ProgressBar { Minimum = 0, Maximum = 100, Value = 0, IsIndeterminate = false,
                Height = 4, MinHeight = 4, HorizontalAlignment = HorizontalAlignment.Stretch,
                Foreground = progressForeground, Background = progressBackground };
            AutomationProperties.SetName(progressBar, GlassSettingsResources.Get("CrashReportDialog_Progress"));

            var operation = new Grid { ColumnSpacing = 8, MinHeight = 34, Margin = new Thickness(0, 4, 0, 4) };
            operation.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            operation.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            operation.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var operationIcon = new FontIcon { Glyph = "\uE9D9", FontSize = 18, Width = 22, Height = 22,
                Foreground = AppThemeVisualResolver.ResolveThemeBrush("AccentTextFillColorPrimaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetAccessibilityView(operationIcon, AccessibilityView.Raw);
            Grid.SetColumn(operationIcon, 0);
            operation.Children.Add(operationIcon);
            var progressDetail = new TextBlock { Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = AppThemeVisualResolver.ResolveThemeBrush("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
                VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetLiveSetting(progressDetail, AutomationLiveSetting.Polite);
            Grid.SetColumn(progressDetail, 1);
            operation.Children.Add(progressDetail);

            var transferPanel = new StackPanel { Spacing = 1, MinWidth = 68, MaxWidth = 125,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
            var transferPercent = new TextBlock { Text = "—", FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = AppThemeVisualResolver.ResolveThemeBrush("AccentTextFillColorPrimaryBrush"), HorizontalAlignment = HorizontalAlignment.Right };
            var transferBar = new ProgressBar { Minimum = 0, Maximum = 100, IsIndeterminate = false,
                Width = 52, MinWidth = 0, Height = 3, MinHeight = 3, HorizontalAlignment = HorizontalAlignment.Right,
                Foreground = progressForeground, Background = progressBackground };
            AutomationProperties.SetName(transferBar, GlassSettingsResources.Get("CrashReportDialog_SymbolTransferTitle"));
            var transferBytes = new TextBlock { FontSize = 9, Foreground = AppThemeVisualResolver.ResolveThemeBrush("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Right, MaxWidth = 125 };
            transferPanel.Children.Add(transferPercent);
            transferPanel.Children.Add(transferBar);
            transferPanel.Children.Add(transferBytes);
            Grid.SetColumn(transferPanel, 2);
            operation.Children.Add(transferPanel);

            var steps = new CrashDumpAnalysisSteps();
            progressPanel.Children.Add(progressHeader);
            progressPanel.Children.Add(progressMetrics);
            progressPanel.Children.Add(progressBar);
            progressPanel.Children.Add(operation);
            progressPanel.Children.Add(steps);
            topStack.Children.Add(progressPanel);
            var elapsedWatch = new Stopwatch();
            elapsedTimer = App.ShellWindow.DispatcherQueue.CreateTimer();
            elapsedTimer.Interval = TimeSpan.FromSeconds(1);
            elapsedTimer.IsRepeating = true;
            elapsedTimer.Tick += (_, _) => progressElapsed.Text = string.Format(CultureInfo.CurrentCulture,
                GlassSettingsResources.Get("CrashReportDialog_Elapsed"), elapsedWatch.Elapsed.ToString(@"mm\:ss"));
            var lastProgress = -1;
            CrashDumpAnalysisStage? lastStage = null;
            string? transferName = null;
            int? transferPercentValue = null;
            long? transferBytesValue = null;
            long? transferTotalValue = null;

            void ResetTransfer()
            {
                transferName = null;
                transferPercentValue = null;
                transferBytesValue = null;
                transferTotalValue = null;
                transferPanel.Visibility = Visibility.Collapsed;
                transferPercent.Text = "—";
                transferBar.Value = 0;
                transferBar.IsIndeterminate = false;
                transferBytes.Text = string.Empty;
                GlassSettingsToolTipService.SetToolTip(transferPanel, null);
                AutomationProperties.SetName(transferPanel, GlassSettingsResources.Get("CrashReportDialog_SymbolTransferTitle"));
            }

            void UpdateProgress(CrashDumpAnalysisProgress progress)
            {
                if (dialogCts.IsCancellationRequested || lastStage.HasValue && progress.Stage < lastStage.Value)
                    return;
                var stageChanged = lastStage != progress.Stage;
                if (stageChanged)
                    ResetTransfer();
                lastStage = progress.Stage;
                lastProgress = Math.Max(lastProgress, Math.Clamp(progress.Percent, 0, 100));
                progressBar.Value = lastProgress;
                progressPercent.Text = lastProgress.ToString(CultureInfo.InvariantCulture) + "%";
                var stageText = GlassSettingsResources.Get(progress.ResourceKey);
                if (stageChanged)
                {
                    var stageCount = string.Format(CultureInfo.CurrentCulture, GlassSettingsResources.Get("CrashReportDialog_StageCount"),
                        progress.StepNumber, CrashDumpAnalysisStepTracker.Count);
                    progressStage.Text = stageCount;
                    AutomationProperties.SetName(progressStage, $"{stageCount} · {stageText}");
                    GlassSettingsToolTipService.SetToolTip(progressStage, stageText);
                }
                var detail = string.IsNullOrWhiteSpace(progress.Detail) ? stageText
                    : CrashDumpAnalysisProgress.IsDetailResource(progress.Detail)
                        ? string.Format(CultureInfo.CurrentCulture, GlassSettingsResources.Get(progress.Detail), progress.Argument ?? string.Empty).Trim()
                        : progress.Detail ?? stageText;
                if (string.IsNullOrWhiteSpace(detail))
                    detail = stageText;
                if (progressDetail.Text != detail)
                {
                    progressDetail.Text = detail;
                    GlassSettingsToolTipService.SetToolTip(progressDetail, detail);
                }
                steps.Update(progress);

                var transferWasVisible = transferPanel.Visibility == Visibility.Visible;
                if (progress.TransferActive is false)
                    ResetTransfer();
                else if (progress.TransferActive is true)
                {
                    if (progress.Argument is not null && !string.Equals(transferName, progress.Argument, StringComparison.OrdinalIgnoreCase))
                    {
                        if (transferName is not null)
                        {
                            transferPercentValue = null;
                            transferBytesValue = null;
                            transferTotalValue = null;
                        }
                        transferName = progress.Argument;
                    }
                    if (progress.TransferPercent.HasValue)
                        transferPercentValue = Math.Clamp(progress.TransferPercent.Value, 0, 100);
                    if (progress.TransferBytes.HasValue)
                        transferBytesValue = progress.TransferBytes.Value;
                    if (progress.TransferTotal.HasValue)
                        transferTotalValue = progress.TransferTotal.Value;
                    if (!transferPercentValue.HasValue && transferBytesValue.HasValue && transferTotalValue is > 0)
                        transferPercentValue = CrashDumpSymbolProgress.Percent(transferBytesValue.Value, transferTotalValue.Value);
                    transferPanel.Visibility = Visibility.Visible;
                    transferBar.IsIndeterminate = !transferPercentValue.HasValue && ExpanderBodyTransition.ShouldAnimate();
                    // A fixed marker keeps unknown-size transfers visible when animations are disabled; text still says unknown.
                    transferBar.Value = transferPercentValue ?? (transferBar.IsIndeterminate ? 0 : UnknownTransferMarkerPercent);
                    transferPercent.Text = transferPercentValue.HasValue ? $"{transferPercentValue.Value}%" : "—";
                    var unknown = GlassSettingsResources.Get("CrashReportDialog_SymbolTransferUnknown");
                    var transferInfo = transferBytesValue.HasValue && transferTotalValue.HasValue
                        ? string.Format(CultureInfo.CurrentCulture, GlassSettingsResources.Get("CrashReportDialog_SymbolTransferBytes"),
                            CrashDumpSymbolProgress.FormatBytes(transferBytesValue.Value), CrashDumpSymbolProgress.FormatBytes(transferTotalValue.Value))
                        : transferBytesValue.HasValue
                            ? string.Format(CultureInfo.CurrentCulture, GlassSettingsResources.Get("CrashReportDialog_SymbolTransferBytesOnly"),
                                CrashDumpSymbolProgress.FormatBytes(transferBytesValue.Value))
                                + " · " + GlassSettingsResources.Get(transferPercentValue.HasValue ? "CrashReportDialog_SymbolTransferPercentOnly"
                                    : "CrashReportDialog_SymbolTransferUnknown")
                            : GlassSettingsResources.Get(transferPercentValue.HasValue ? "CrashReportDialog_SymbolTransferPercentOnly"
                                : "CrashReportDialog_SymbolTransferWaiting");
                    transferBytes.Text = transferBytesValue.HasValue && transferTotalValue.HasValue ? transferInfo
                        : transferBytesValue.HasValue ? string.Format(CultureInfo.CurrentCulture,
                            GlassSettingsResources.Get("CrashReportDialog_SymbolTransferBytesOnly"), CrashDumpSymbolProgress.FormatBytes(transferBytesValue.Value))
                        : unknown;
                    GlassSettingsToolTipService.SetToolTip(transferPanel, transferInfo);
                    var transferTitle = GlassSettingsResources.Get("CrashReportDialog_SymbolTransferTitle");
                    AutomationProperties.SetName(transferPanel, transferPercentValue.HasValue
                        ? $"{transferTitle} · {transferPercentValue.Value}% · {transferInfo}" : $"{transferTitle} · {transferInfo}");
                }

                var transferVisible = transferPanel.Visibility == Visibility.Visible;
                operationIcon.Glyph = progress.Stage == CrashDumpAnalysisStage.Complete ? "\uE73E"
                    : transferVisible ? "\uE896" : "\uE9D9";
                operationIcon.Foreground = AppThemeVisualResolver.ResolveThemeBrush(progress.Stage == CrashDumpAnalysisStage.Complete
                    ? "SystemFillColorSuccessBrush" : transferVisible && !transferPercentValue.HasValue && !transferBytesValue.HasValue
                        ? "TextFillColorTertiaryBrush" : "AccentTextFillColorPrimaryBrush");
                if (stageChanged || transferWasVisible != transferVisible)
                {
                    progressPanel.InvalidateMeasure();
                    hostContext?.RequestBoundsRefresh();
                    HostedDialogService.RefreshDialogClip();
                }
                if (progress.Stage == CrashDumpAnalysisStage.Complete)
                {
                    elapsedWatch.Stop();
                    elapsedTimer?.Stop();
                    progressElapsed.Text = string.Format(CultureInfo.CurrentCulture,
                        GlassSettingsResources.Get("CrashReportDialog_Elapsed"), elapsedWatch.Elapsed.ToString(@"mm\:ss"));
                }
            }

            // Сообщение об ошибке / сохранении
            var infoBar = new InfoBar
            {
                IsClosable = false,
                Visibility = Visibility.Collapsed,
            };
            topStack.Children.Add(infoBar);

            // Сводная карточка
            var summaryGrid = new Grid { RowSpacing = 4, ColumnSpacing = 12 };
            summaryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            summaryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var summaryProcessVal = AddSummaryRow(summaryGrid, 0, GlassSettingsResources.Get("CrashReportDialog_LabelProcess"));
            var summaryExceptionVal = AddSummaryRow(summaryGrid, 1, GlassSettingsResources.Get("CrashReportDialog_LabelException"));
            var summaryModuleVal = AddSummaryRow(summaryGrid, 2, GlassSettingsResources.Get("CrashReportDialog_LabelModule"));
            var summaryOwnerVal = AddSummaryRow(summaryGrid, 3, GlassSettingsResources.Get("CrashReportDialog_LabelOwner"));
            var summaryEngineVal = AddSummaryRow(summaryGrid, 4, GlassSettingsResources.Get("CrashReportDialog_LabelEngine"));

            var summaryCard = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 10, 12, 10),
                Background = AppThemeVisualResolver.ResolveThemeBrush("LayerFillColorAltBrush"),
                BorderBrush = AppThemeVisualResolver.ResolveThemeBrush("CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
                Child = summaryGrid,
                Visibility = Visibility.Collapsed,
            };
            topStack.Children.Add(summaryCard);

            // Панель действий
            var copyButton = new Button
            {
                Content = GlassSettingsResources.Get("CrashReportDialog_Copy"),
                IsEnabled = false,
            };
            var saveButton = new Button
            {
                Content = GlassSettingsResources.Get("CrashReportDialog_Save"),
                IsEnabled = false,
            };
            var sendButton = new Button
            {
                Content = GlassSettingsResources.Get("CrashReportDialog_Send"),
                IsEnabled = false,
            };

            var canRebuild = !string.IsNullOrWhiteSpace(sourceDumpPath)
                && File.Exists(sourceDumpPath)
                && (!isExistingMode || GlassSettingsRegistry.ReadCrashReportEnabled());

            var rebuildButton = new Button
            {
                Content = GlassSettingsResources.Get("CrashReportDialog_Rebuild"),
                IsEnabled = false,
                Visibility = canRebuild ? Visibility.Visible : Visibility.Collapsed,
            };

            var actionsBar = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Visibility = Visibility.Collapsed,
                Children = { copyButton, saveButton, sendButton, rebuildButton },
            };
            topStack.Children.Add(actionsBar);

            // Редактируемое моноширинное поле отчёта в 1* Grid (высота 200..360 px через CrashDumpReportBodyPanel)
            var previewBox = new TextBox
            {
                IsReadOnly = false,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                FontSize = 11.5,
                Height = double.NaN,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            ScrollViewer.SetHorizontalScrollBarVisibility(previewBox, ScrollBarVisibility.Auto);
            ScrollViewer.SetVerticalScrollBarVisibility(previewBox, ScrollBarVisibility.Auto);

            previewBox.TextChanged += (_, _) =>
            {
                if (suppressTextChanged)
                    return;
                currentReport = CrashDumpReportService.NormalizeLineEndings(previewBox.Text ?? string.Empty);
                hasUnsavedEdits = true;
                var hasText = !string.IsNullOrEmpty(currentReport);
                copyButton.IsEnabled = hasText;
                saveButton.IsEnabled = hasText;
                sendButton.IsEnabled = hasText;
            };

            var previewHost = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Visibility = Visibility.Collapsed,
            };
            previewHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            previewHost.Children.Add(previewBox);

            var bodyPanel = new CrashDumpReportBodyPanel(topStack, previewHost);

            void ShowInfo(InfoBarSeverity severity, string title, string message)
            {
                infoBar.Severity = severity;
                infoBar.Title = title;
                infoBar.Message = message;
                infoBar.Visibility = Visibility.Visible;
                infoBar.IsOpen = true;
                bodyPanel.InvalidateMeasure();
                hostContext?.RequestBoundsRefresh();
                HostedDialogService.RefreshDialogClip();
            }

            void ApplySummary(CrashDumpReportSummary? summary)
            {
                currentSummary = summary;
                if (summary is null)
                {
                    summaryCard.Visibility = Visibility.Collapsed;
                    return;
                }

                summaryProcessVal.Text = summary.ProcessDisplay;
                summaryExceptionVal.Text = summary.ExceptionDisplay;
                summaryModuleVal.Text = summary.FaultingModuleDisplay;
                summaryOwnerVal.Text = summary.Attribution?.Summary ?? summary.LikelyOwner;
                if (summary.Attribution is { } attribution)
                {
                    if (attribution.GlassParticipation == "NotObserved" && attribution.GlassPresence == "Absent" &&
                        attribution.StackNegativeEvidenceEligible == "Yes")
                        ShowInfo(InfoBarSeverity.Success,
                            GlassSettingsResources.Get("CrashReportDialog_GlassNotObservedTitle"),
                            GlassSettingsResources.Get("CrashReportDialog_GlassNotObservedMessage"));
                    else if (attribution.GlassAtExceptionAddress == "Yes" &&
                        attribution.ExceptionContext == "Verified" && attribution.EvidenceConflict == "NoneDetected")
                        ShowInfo(InfoBarSeverity.Error,
                            GlassSettingsResources.Get("CrashReportDialog_GlassDirectTitle"),
                            string.Format(CultureInfo.CurrentCulture,
                                GlassSettingsResources.Get("CrashReportDialog_GlassDirectMessage"), attribution.ExceptionOriginModule));
                    else if (attribution.GlassParticipation == "Observed")
                        ShowInfo(InfoBarSeverity.Warning,
                            GlassSettingsResources.Get("CrashReportDialog_GlassObservedTitle"),
                            GlassSettingsResources.Get("CrashReportDialog_GlassObservedMessage"));
                    else if (attribution.GlassParticipation == "Unknown" || attribution.GlassPresence != "Absent")
                        ShowInfo(InfoBarSeverity.Warning,
                            GlassSettingsResources.Get("CrashReportDialog_GlassUnknownTitle"),
                            GlassSettingsResources.Get("CrashReportDialog_GlassUnknownMessage"));
                }
                summaryEngineVal.Text = string.IsNullOrWhiteSpace(summary.SymbolMode) || summary.SymbolMode == "—"
                    ? summary.Engine
                    : $"{summary.Engine} · {summary.SymbolMode}";
                summaryCard.Visibility = Visibility.Visible;
            }

            void SetReportContent(string text, CrashDumpReportSummary? summary)
            {
                currentReport = CrashDumpReportService.NormalizeLineEndings(text);
                hasUnsavedEdits = false;
                ApplySummary(summary);
                suppressTextChanged = true;
                try
                {
                    previewBox.Text = currentReport;
                }
                finally
                {
                    suppressTextChanged = false;
                }

                previewHost.Visibility = Visibility.Visible;
                actionsBar.Visibility = Visibility.Visible;
                var hasText = !string.IsNullOrEmpty(currentReport);
                copyButton.IsEnabled = hasText;
                saveButton.IsEnabled = hasText;
                sendButton.IsEnabled = hasText;
                rebuildButton.IsEnabled = canRebuild;
                bodyPanel.ResetScrollAndInvalidate();
                hostContext?.UpdateMaxWidth(ReportReadyDialogMaxWidth);
                HostedDialogService.RefreshDialogClip();
            }

            async Task LoadExistingReportAsync()
            {
                if (existingReportEntry is null)
                    return;

                try
                {
                    var text = await File.ReadAllTextAsync(
                        existingReportEntry.FullPath,
                        Encoding.UTF8,
                        dialogCts.Token).ConfigureAwait(true);

                    if (dialogCts.IsCancellationRequested)
                        return;

                    var summary = CrashReportCatalog.TryParseSummaryFromReportText(text, existingReportEntry);
                    SetReportContent(text, summary);
                }
                catch (Exception ex)
                {
                    actionsBar.Visibility = Visibility.Visible;
                    rebuildButton.IsEnabled = canRebuild;
                    ShowInfo(
                        InfoBarSeverity.Error,
                        GlassSettingsResources.Get("CrashReportDialog_ErrorTitle"),
                        ex.Message);
                }
            }

            async Task RunAnalysisAsync()
            {
                if (string.IsNullOrWhiteSpace(sourceDumpPath))
                    return;

                runCts?.Cancel();
                runCts?.Dispose();
                runCts = CancellationTokenSource.CreateLinkedTokenSource(dialogCts.Token);
                var ct = runCts.Token;

                currentReport = string.Empty;
                currentSummary = null;
                hasUnsavedEdits = false;
                infoBar.Visibility = Visibility.Collapsed;
                infoBar.IsOpen = false;
                summaryCard.Visibility = Visibility.Collapsed;
                actionsBar.Visibility = Visibility.Collapsed;
                previewHost.Visibility = Visibility.Collapsed;
                progressPanel.Visibility = Visibility.Visible;
                steps.Reset();
                lastProgress = -1;
                lastStage = null;
                ResetTransfer();
                elapsedWatch.Restart();
                elapsedTimer?.Start();
                progressElapsed.Text = string.Format(CultureInfo.CurrentCulture,
                    GlassSettingsResources.Get("CrashReportDialog_Elapsed"), "00:00");
                UpdateProgress(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Worker));
                copyButton.IsEnabled = false;
                saveButton.IsEnabled = false;
                sendButton.IsEnabled = false;
                rebuildButton.IsEnabled = false;
                hostContext?.SetPrimaryText(GlassSettingsResources.Get("Dialog_Cancel"));
                bodyPanel.ResetScrollAndInvalidate();
                hostContext?.UpdateMaxWidth(AnalyzingDialogMaxWidth);
                HostedDialogService.RefreshDialogClip();

                var options = GlassSettingsRegistry.ReadCrashReportOptions();
                var result = await CrashDumpReportService.GenerateReportAsync(
                    sourceDumpPath,
                    options,
                    statusProgress: null,
                    cancellationToken: ct,
                    analysisProgress: new Progress<CrashDumpAnalysisProgress>(value =>
                    {
                        if (!ct.IsCancellationRequested && runCts?.Token == ct)
                            UpdateProgress(value);
                    })).ConfigureAwait(true);

                elapsedTimer?.Stop();
                elapsedWatch.Stop();
                if (ct.IsCancellationRequested || dialogCts.IsCancellationRequested)
                    return;

                if (result.Succeeded)
                {
                    UpdateProgress(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Complete));
                    try { await Task.Delay(CompletionDwellMs, ct).ConfigureAwait(true); }
                    catch (OperationCanceledException) { return; }
                    if (ct.IsCancellationRequested || dialogCts.IsCancellationRequested)
                        return;
                }

                progressPanel.Visibility = Visibility.Collapsed;
                actionsBar.Visibility = Visibility.Visible;
                rebuildButton.IsEnabled = canRebuild;
                hostContext?.SetPrimaryText(GlassSettingsResources.Get("Dialog_Close"));

                if (!result.Succeeded)
                {
                    ShowInfo(
                        InfoBarSeverity.Error,
                        GlassSettingsResources.Get("CrashReportDialog_ErrorTitle"),
                        result.ErrorMessage ?? string.Empty);
                    return;
                }

                if (IsConfidentlyUnrelatedToGlass(result.Summary?.Attribution))
                {
                    currentReport = string.Empty;
                    currentSummary = result.Summary;
                    previewHost.Visibility = Visibility.Collapsed;
                    summaryCard.Visibility = Visibility.Collapsed;
                    actionsBar.Visibility = Visibility.Collapsed;
                    copyButton.IsEnabled = false;
                    saveButton.IsEnabled = false;
                    sendButton.IsEnabled = false;
                    hostContext?.SetPrimaryText(GlassSettingsResources.Get("Dialog_Close"));
                    ShowInfo(InfoBarSeverity.Success,
                        GlassSettingsResources.Get("CrashReportDialog_GlassReportSuppressedTitle"),
                        GlassSettingsResources.Get("CrashReportDialog_GlassReportSuppressedMessage"));
                    return;
                }

                SetReportContent(result.ReportText, result.Summary);
            }

            static bool IsConfidentlyUnrelatedToGlass(CrashAttribution? attribution) =>
                attribution is { GlassPresence: "Absent", GlassParticipation: "NotObserved",
                    StackNegativeEvidenceEligible: "Yes", EvidenceConflict: "NoneDetected" } &&
                attribution.FailureClassification is "WindowsComponent" or "HostApplication" or "ThirdPartyModule" or "ExternalUnresolved";

            string ResolveDefaultReportPath() =>
                !string.IsNullOrWhiteSpace(activeReportPath)
                    ? activeReportPath
                    : !string.IsNullOrWhiteSpace(sourceDumpPath)
                        ? CrashDumpReportService.GetDefaultReportFilePath(sourceDumpPath)
                        : CrashReportCatalog.GetReportFilePathForDump(titleFileName);

            async Task<string?> WriteReportFileAsync(string targetPath, bool showSavedNotice)
            {
                try
                {
                    await CrashDumpReportService.WriteReportFileAtomicAsync(targetPath, currentReport, dialogCts.Token)
                        .ConfigureAwait(true);

                    CrashDumpReportService.TryRemoveLegacyCompanion(targetPath);
                    activeReportPath = targetPath;
                    hasUnsavedEdits = false;
                    if (showSavedNotice)
                    {
                        ShowInfo(
                            InfoBarSeverity.Success,
                            string.Empty,
                            string.Format(
                                CultureInfo.CurrentCulture,
                                GlassSettingsResources.Get("CrashReportDialog_SavedNotice"),
                                targetPath));
                    }
                    return targetPath;
                }
                catch (Exception ex)
                {
                    ShowInfo(
                        InfoBarSeverity.Error,
                        GlassSettingsResources.Get("CrashReportDialog_ErrorTitle"),
                        ex.Message);
                    return null;
                }
            }

            async Task SaveCurrentReportInteractiveAsync()
            {
                if (string.IsNullOrEmpty(currentReport))
                    return;

                if (hostContext is null || App.ShellWindow is null)
                    return;
                var targetPath = await ExecutableFilePickerDialogService.PickSavePathAsync(
                    hostContext, App.ShellWindow.DispatcherQueue, ResolveDefaultReportPath(), activeReportPath).ConfigureAwait(true);
                if (string.IsNullOrWhiteSpace(targetPath))
                    return;

                _ = await WriteReportFileAsync(targetPath, showSavedNotice: true).ConfigureAwait(true);
            }

            copyButton.Click += async (_, _) =>
            {
                if (string.IsNullOrEmpty(currentReport))
                    return;
                try
                {
                    var pkg = new DataPackage();
                    pkg.SetText(currentReport);
                    Clipboard.SetContent(pkg);
                    copyButton.Content = GlassSettingsResources.Get("CrashReportDialog_Copied");
                    await Task.Delay(1800, dialogCts.Token).ConfigureAwait(true);
                    if (!dialogCts.IsCancellationRequested)
                        copyButton.Content = GlassSettingsResources.Get("CrashReportDialog_Copy");
                }
                catch
                {
                }
            };

            saveButton.Click += (_, _) => _ = SaveCurrentReportInteractiveAsync();

            sendButton.Click += async (_, _) =>
            {
                if (string.IsNullOrEmpty(currentReport))
                    return;

                // Перед открытием диалога «Сообщить о проблеме» гарантированно сохраняем
                // актуальный файл отчёта в выделенный каталог отчётов, чтобы прикрепить его файлом.
                var targetPath = ResolveDefaultReportPath();
                string? savedPath;
                if (!hasUnsavedEdits && !string.IsNullOrWhiteSpace(activeReportPath) && File.Exists(activeReportPath))
                {
                    savedPath = activeReportPath;
                }
                else
                {
                    savedPath = await WriteReportFileAsync(targetPath, showSavedNotice: false).ConfigureAwait(true);
                }

                if (string.IsNullOrWhiteSpace(savedPath))
                    return;

                pendingFeedbackReportPath = savedPath;
                pendingFeedbackAttachmentPath = !string.IsNullOrWhiteSpace(sourceDumpPath) && File.Exists(sourceDumpPath)
                    ? sourceDumpPath : null;
                pendingFeedbackSummary = currentSummary;
                hostContext?.CloseDismissed();
            };

            rebuildButton.Click += (_, _) => _ = RunAnalysisAsync();

            var spec = new HostedDialogSpec
            {
                Title = $"{GlassSettingsResources.Get("CrashReportDialog_Title")} —\n{titleFileName}",
                Body = HostedDialogLayout.WrapBodyWithContentPadding(bodyPanel),
                Footer = new HostedDialogFooterSpec
                {
                    PrimaryButtonText = GlassSettingsResources.Get(isExistingMode ? "Dialog_Close" : "Dialog_Cancel"),
                    PrimaryButtonWidth = 104,
                    IsPrimaryEnabled = true,
                },
                AllowBackdropDismiss = false,
                MinWidth = DialogMinWidth,
                MaxWidth = isExistingMode ? ReportReadyDialogMaxWidth : AnalyzingDialogMaxWidth,
                MaxHeight = DialogMaxHeight,
                FitHeightToContent = true,
                BodyHandlesScroll = true,
                FooterDividerFullWidth = true,
                FooterDividerTopMargin = 12,
            };

            await HostedDialogService.ShowAsync(spec, host =>
            {
                hostContext = host;
                if (isExistingMode)
                    _ = LoadExistingReportAsync();
                else
                    _ = RunAnalysisAsync();
            }).ConfigureAwait(true);
        }
        finally
        {
            elapsedTimer?.Stop();
            try { dialogCts.Cancel(); } catch { }
            try { runCts?.Cancel(); } catch { }
            runCts?.Dispose();
            _isShowing = false;
        }

        if ((!string.IsNullOrWhiteSpace(pendingFeedbackAttachmentPath) || !string.IsNullOrWhiteSpace(pendingFeedbackReportPath)) &&
            App.ShellWindow?.Content?.XamlRoot is { } xamlRoot)
        {
            await FeedbackDialogService.ShowAsync(
                xamlRoot,
                initialAttachmentPath: pendingFeedbackAttachmentPath,
                crashReportSummary: pendingFeedbackSummary,
                crashReportPath: pendingFeedbackReportPath).ConfigureAwait(true);
        }
    }

    private static TextBlock AddSummaryRow(Grid grid, int row, string label)
    {
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var lbl = new TextBlock
        {
            Text = label,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = AppThemeVisualResolver.ResolveThemeBrush("TextFillColorSecondaryBrush"),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Top,
        };
        Grid.SetRow(lbl, row);
        Grid.SetColumn(lbl, 0);
        grid.Children.Add(lbl);

        var val = new TextBlock
        {
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = AppThemeVisualResolver.ResolveThemeBrush("TextFillColorPrimaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            VerticalAlignment = VerticalAlignment.Top,
        };
        Grid.SetRow(val, row);
        Grid.SetColumn(val, 1);
        grid.Children.Add(val);
        return val;
    }
}
