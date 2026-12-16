using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using GlassSettings.Controls;
using GlassSettings.Core.Registry;
using GlassSettings.Strings;
using Microsoft.UI.Xaml;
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

        var isExistingMode = existingReportEntry is not null;
        string? activeReportPath = existingReportEntry?.FullPath;
        string currentReport = string.Empty;
        CrashDumpReportSummary? currentSummary = null;
        var suppressTextChanged = false;
        var hasUnsavedEdits = false;

        string? pendingFeedbackAttachmentPath = null;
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
            var progressText = new TextBlock
            {
                Text = string.Format(
                    CultureInfo.CurrentCulture,
                    GlassSettingsResources.Get("CrashReportDialog_Analyzing"),
                    titleFileName),
                Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
                TextWrapping = TextWrapping.Wrap,
            };
            var progressBar = new ProgressBar { IsIndeterminate = true };
            progressPanel.Children.Add(progressText);
            progressPanel.Children.Add(progressBar);
            topStack.Children.Add(progressPanel);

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
                summaryOwnerVal.Text = summary.LikelyOwner;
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
                    ct).ConfigureAwait(true);

                if (ct.IsCancellationRequested || dialogCts.IsCancellationRequested)
                    return;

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

                SetReportContent(result.ReportText, result.Summary);
            }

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
                    var dir = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrWhiteSpace(dir))
                        Directory.CreateDirectory(dir);

                    await File.WriteAllTextAsync(
                        targetPath,
                        currentReport,
                        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                        dialogCts.Token).ConfigureAwait(true);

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

                string? targetPath;
                if (isExistingMode && !string.IsNullOrWhiteSpace(activeReportPath))
                {
                    targetPath = activeReportPath;
                }
                else
                {
                    var defaultPath = ResolveDefaultReportPath();
                    var defaultDir = Path.GetDirectoryName(defaultPath);
                    if (!string.IsNullOrWhiteSpace(defaultDir))
                    {
                        try { Directory.CreateDirectory(defaultDir); } catch { }
                    }

                    targetPath = TryPickSavePath(defaultPath);
                    if (string.IsNullOrWhiteSpace(targetPath))
                        return;
                }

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

                pendingFeedbackAttachmentPath = savedPath;
                pendingFeedbackSummary = currentSummary;
                hostContext?.CloseDismissed();
            };

            rebuildButton.Click += (_, _) => _ = RunAnalysisAsync();

            var spec = new HostedDialogSpec
            {
                Title = $"{GlassSettingsResources.Get("CrashReportDialog_Title")} — {titleFileName}",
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
            try { dialogCts.Cancel(); } catch { }
            try { runCts?.Cancel(); } catch { }
            runCts?.Dispose();
            _isShowing = false;
        }

        if (!string.IsNullOrWhiteSpace(pendingFeedbackAttachmentPath) &&
            App.ShellWindow?.Content?.XamlRoot is { } xamlRoot)
        {
            await FeedbackDialogService.ShowAsync(
                xamlRoot,
                initialAttachmentPath: pendingFeedbackAttachmentPath,
                crashReportSummary: pendingFeedbackSummary).ConfigureAwait(true);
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

    /// <summary>
    /// Win32 <c>GetSaveFileNameW</c>: надёжно работает в elevated WinUI 3 процессе без ограничений WinRT FileSavePicker.
    /// </summary>
    private static string? TryPickSavePath(string defaultFullPath)
    {
        try
        {
            var initialDir = Path.GetDirectoryName(defaultFullPath) ?? string.Empty;
            var initialName = Path.GetFileName(defaultFullPath);

            var filterText = GlassSettingsResources.Get("CrashReportDialog_SaveFilterText");
            var filterAll = GlassSettingsResources.Get("CrashReportDialog_SaveFilterAll");
            var filter = $"{filterText}\0*.txt\0{filterAll}\0*.*\0\0";

            const int maxChars = 1024;
            var fileBuf = Marshal.AllocHGlobal(maxChars * sizeof(char));
            try
            {
                for (var i = 0; i < maxChars; i++)
                    Marshal.WriteInt16(fileBuf, i * 2, 0);

                var nameChars = initialName.ToCharArray();
                var copyCount = Math.Min(nameChars.Length, maxChars - 1);
                Marshal.Copy(nameChars, 0, fileBuf, copyCount);

                var hwnd = App.ShellWindow is not null
                    ? WinRT.Interop.WindowNative.GetWindowHandle(App.ShellWindow)
                    : IntPtr.Zero;

                var ofn = new OPENFILENAMEW
                {
                    lStructSize = Marshal.SizeOf<OPENFILENAMEW>(),
                    hwndOwner = hwnd,
                    lpstrFilter = filter,
                    nFilterIndex = 1,
                    lpstrFile = fileBuf,
                    nMaxFile = maxChars,
                    lpstrInitialDir = initialDir,
                    lpstrDefExt = "txt",
                    Flags = 0x00000002u | 0x00000800u | 0x00000008u, // OFN_OVERWRITEPROMPT | OFN_PATHMUSTEXIST | OFN_NOCHANGEDIR
                };

                if (GetSaveFileNameW(ref ofn))
                    return Marshal.PtrToStringUni(fileBuf);
                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(fileBuf);
            }
        }
        catch
        {
            return defaultFullPath;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OPENFILENAMEW
    {
        public int lStructSize;
        public IntPtr hwndOwner;
        public IntPtr hInstance;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpstrFilter;
        public IntPtr lpstrCustomFilter;
        public int nMaxCustFilter;
        public int nFilterIndex;
        public IntPtr lpstrFile;
        public int nMaxFile;
        public IntPtr lpstrFileTitle;
        public int nMaxFileTitle;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpstrInitialDir;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpstrTitle;
        public uint Flags;
        public short nFileOffset;
        public short nFileExtension;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpstrDefExt;
        public IntPtr lCustData;
        public IntPtr lpfnHook;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpTemplateName;
        public IntPtr pvReserved;
        public int dwReserved;
        public int FlagsEx;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSaveFileNameW(ref OPENFILENAMEW lpofn);
}
