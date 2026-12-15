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
/// Hosted-диалог формирования, предпросмотра, копирования и сохранения текстового отчёта по минидампу.
/// </summary>
internal static class CrashDumpReportDialogService
{
    private const double DialogMinWidth = 440;
    private const double AnalyzingDialogMaxWidth = 500;
    private const double ReportReadyDialogMaxWidth = 680;
    private const double DialogMaxHeight = 680;

    private static bool _isShowing;

    public static async Task ShowAsync(CrashDumpEntry entry)
    {
        if (_isShowing || entry is null || App.ShellWindow is null)
            return;

        _isShowing = true;
        using var dialogCts = new CancellationTokenSource();
        CancellationTokenSource? runCts = null;
        HostedDialogHostContext? hostContext = null;
        string currentReport = string.Empty;

        try
        {
            var topStack = new StackPanel { Spacing = 12 };

            // Индикатор прогресса
            var progressPanel = new StackPanel { Spacing = 8 };
            var progressText = new TextBlock
            {
                Text = string.Format(
                    CultureInfo.CurrentCulture,
                    GlassSettingsResources.Get("CrashReportDialog_Analyzing"),
                    entry.FileName),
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
            var rebuildButton = new Button
            {
                Content = GlassSettingsResources.Get("CrashReportDialog_Rebuild"),
                IsEnabled = false,
            };

            var actionsBar = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Visibility = Visibility.Collapsed,
                Children = { copyButton, saveButton, rebuildButton },
            };
            topStack.Children.Add(actionsBar);

            // Моноширинный предпросмотр текста отчёта в 1* Grid, чтобы его высотой управлял CrashDumpReportBodyPanel (200..360 px)
            var previewBox = new TextBox
            {
                IsReadOnly = true,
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

            var previewHost = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Visibility = Visibility.Collapsed,
            };
            previewHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            previewHost.Children.Add(previewBox);

            var bodyPanel = new CrashDumpReportBodyPanel(topStack, previewHost);

            async Task RunAnalysisAsync()
            {
                runCts?.Cancel();
                runCts?.Dispose();
                runCts = CancellationTokenSource.CreateLinkedTokenSource(dialogCts.Token);
                var ct = runCts.Token;

                currentReport = string.Empty;
                infoBar.Visibility = Visibility.Collapsed;
                infoBar.IsOpen = false;
                summaryCard.Visibility = Visibility.Collapsed;
                actionsBar.Visibility = Visibility.Collapsed;
                previewHost.Visibility = Visibility.Collapsed;
                progressPanel.Visibility = Visibility.Visible;
                copyButton.IsEnabled = false;
                saveButton.IsEnabled = false;
                rebuildButton.IsEnabled = false;
                bodyPanel.ResetScrollAndInvalidate();
                hostContext?.UpdateMaxWidth(AnalyzingDialogMaxWidth);
                HostedDialogService.RefreshDialogClip();

                var options = GlassSettingsRegistry.ReadCrashReportOptions();
                var result = await CrashDumpReportService.GenerateReportAsync(
                    entry.FullPath,
                    options,
                    statusProgress: null,
                    ct).ConfigureAwait(true);

                if (ct.IsCancellationRequested || dialogCts.IsCancellationRequested)
                    return;

                progressPanel.Visibility = Visibility.Collapsed;
                actionsBar.Visibility = Visibility.Visible;
                rebuildButton.IsEnabled = true;

                if (!result.Succeeded)
                {
                    infoBar.Severity = InfoBarSeverity.Error;
                    infoBar.Title = GlassSettingsResources.Get("CrashReportDialog_ErrorTitle");
                    infoBar.Message = result.ErrorMessage ?? string.Empty;
                    infoBar.Visibility = Visibility.Visible;
                    infoBar.IsOpen = true;
                    bodyPanel.ResetScrollAndInvalidate();
                    hostContext?.RequestBoundsRefresh();
                    HostedDialogService.RefreshDialogClip();
                    return;
                }

                currentReport = result.ReportText;
                if (result.Summary is { } s)
                {
                    summaryProcessVal.Text = s.ProcessDisplay;
                    summaryExceptionVal.Text = s.ExceptionDisplay;
                    summaryModuleVal.Text = s.FaultingModuleDisplay;
                    summaryOwnerVal.Text = s.LikelyOwner;
                    summaryEngineVal.Text = $"{s.Engine} · {s.SymbolMode}";
                    summaryCard.Visibility = Visibility.Visible;
                }

                previewBox.Text = currentReport;
                previewHost.Visibility = Visibility.Visible;
                copyButton.IsEnabled = true;
                saveButton.IsEnabled = true;
                bodyPanel.ResetScrollAndInvalidate();
                hostContext?.UpdateMaxWidth(ReportReadyDialogMaxWidth);
                HostedDialogService.RefreshDialogClip();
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

            saveButton.Click += async (_, _) =>
            {
                if (string.IsNullOrEmpty(currentReport))
                    return;

                var defaultPath = CrashDumpReportService.GetDefaultReportFilePath(entry.FullPath);
                var chosenPath = TryPickSavePath(defaultPath);
                if (string.IsNullOrWhiteSpace(chosenPath))
                    return;

                try
                {
                    await File.WriteAllTextAsync(
                        chosenPath,
                        currentReport,
                        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                        dialogCts.Token).ConfigureAwait(true);

                    infoBar.Severity = InfoBarSeverity.Success;
                    infoBar.Title = string.Empty;
                    infoBar.Message = string.Format(
                        CultureInfo.CurrentCulture,
                        GlassSettingsResources.Get("CrashReportDialog_SavedNotice"),
                        chosenPath);
                    infoBar.Visibility = Visibility.Visible;
                    infoBar.IsOpen = true;
                    bodyPanel.InvalidateMeasure();
                    hostContext?.RequestBoundsRefresh();
                    HostedDialogService.RefreshDialogClip();
                }
                catch (Exception ex)
                {
                    infoBar.Severity = InfoBarSeverity.Error;
                    infoBar.Title = GlassSettingsResources.Get("CrashReportDialog_ErrorTitle");
                    infoBar.Message = ex.Message;
                    infoBar.Visibility = Visibility.Visible;
                    infoBar.IsOpen = true;
                    bodyPanel.InvalidateMeasure();
                    hostContext?.RequestBoundsRefresh();
                    HostedDialogService.RefreshDialogClip();
                }
            };

            rebuildButton.Click += (_, _) => _ = RunAnalysisAsync();

            var spec = new HostedDialogSpec
            {
                Title = $"{GlassSettingsResources.Get("CrashReportDialog_Title")} — {entry.FileName}",
                Body = HostedDialogLayout.WrapBodyWithContentPadding(bodyPanel),
                Footer = new HostedDialogFooterSpec
                {
                    PrimaryButtonText = GlassSettingsResources.Get("Dialog_Close"),
                    PrimaryButtonWidth = 104,
                    IsPrimaryEnabled = true,
                },
                MinWidth = DialogMinWidth,
                MaxWidth = AnalyzingDialogMaxWidth,
                MaxHeight = DialogMaxHeight,
                FitHeightToContent = true,
                BodyHandlesScroll = true,
                FooterDividerFullWidth = true,
                FooterDividerTopMargin = 12,
            };

            await HostedDialogService.ShowAsync(spec, host =>
            {
                hostContext = host;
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
