using System.Diagnostics;
using System.Globalization;
using System.Text;
using GlassSettings.Strings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace GlassSettings.Services;

/// <summary>
/// Отправка текстового отчёта о падении (GitHub Issues / Telegram) из диалога отчёта
/// или контекстного меню «Журнала отчётов».
/// </summary>
internal static class CrashReportSendService
{
    private const int MaxInlineGitHubBodyChars = 3500;
    private static bool _isShowing;

    public static bool TryCopyToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        try
        {
            var pkg = new DataPackage();
            pkg.SetText(text);
            Clipboard.SetContent(pkg);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void SendViaGitHub(
        string reportText,
        string fileName,
        CrashDumpReportSummary? summary)
    {
        TryCopyToClipboard(reportText);

        var title = BuildIssueTitle(fileName, summary);
        var body = BuildIssueBody(reportText, fileName, summary);
        var url = $"{GlassSupportLinks.Repository}/issues/new?title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(body)}";
        GlassSupportLinks.Open(url);
    }

    public static void SendViaTelegram(string reportText, string? reportFilePath)
    {
        TryCopyToClipboard(reportText);
        GlassSupportLinks.Open(GlassSupportLinks.TelegramGroup);
        if (!string.IsNullOrWhiteSpace(reportFilePath) && File.Exists(reportFilePath))
            ShowFileInExplorer(reportFilePath);
    }

    public static void ShowFileInExplorer(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
            return;

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{fullPath}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"CrashReportSendService.ShowFileInExplorer failed: {ex.Message}");
        }
    }

    public static async Task ShowSendDialogAsync(CrashReportEntry entry)
    {
        if (_isShowing || entry is null || App.ShellWindow is null)
            return;

        if (!File.Exists(entry.FullPath))
            return;

        string reportText;
        try
        {
            reportText = await File.ReadAllTextAsync(entry.FullPath, Encoding.UTF8).ConfigureAwait(true);
        }
        catch
        {
            return;
        }

        var summary = CrashReportCatalog.TryParseSummaryFromReportText(reportText, entry);

        _isShowing = true;
        try
        {
            var root = new StackPanel { Spacing = 12 };

            var intro = new TextBlock
            {
                Text = GlassSettingsResources.Get("CrashReportSend_Intro"),
                Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
                TextWrapping = TextWrapping.Wrap,
            };
            root.Children.Add(intro);

            var metaCard = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 10, 12, 10),
                Background = AppThemeVisualResolver.ResolveThemeBrush("LayerFillColorAltBrush"),
                BorderBrush = AppThemeVisualResolver.ResolveThemeBrush("CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
                Child = new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = entry.FileName,
                            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                            TextWrapping = TextWrapping.Wrap,
                        },
                        new TextBlock
                        {
                            Text = $"{entry.ProcessName} · {entry.SizeText} · {entry.DateText}",
                            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                            Foreground = AppThemeVisualResolver.ResolveThemeBrush("TextFillColorSecondaryBrush"),
                            TextWrapping = TextWrapping.Wrap,
                        },
                    },
                },
            };
            root.Children.Add(metaCard);

            var infoBar = new InfoBar
            {
                IsClosable = false,
                Severity = InfoBarSeverity.Success,
                Visibility = Visibility.Collapsed,
            };
            root.Children.Add(infoBar);

            HostedDialogHostContext? hostContext = null;

            void ShowStatus(string message)
            {
                infoBar.Message = message;
                infoBar.Visibility = Visibility.Visible;
                infoBar.IsOpen = true;
                hostContext?.RequestBoundsRefresh();
                HostedDialogService.RefreshDialogClip();
            }

            var githubButton = new Button
            {
                Content = GlassSettingsResources.Get("CrashReportSend_GitHub"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            githubButton.Click += (_, _) =>
            {
                SendViaGitHub(reportText, entry.FileName, summary);
                ShowStatus(GlassSettingsResources.Get("CrashReportSend_CopiedGitHub"));
            };

            var telegramButton = new Button
            {
                Content = GlassSettingsResources.Get("CrashReportSend_Telegram"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            telegramButton.Click += (_, _) =>
            {
                SendViaTelegram(reportText, entry.FullPath);
                ShowStatus(GlassSettingsResources.Get("CrashReportSend_CopiedTelegram"));
            };

            var showFolderButton = new Button
            {
                Content = GlassSettingsResources.Get("Crashes_ShowInFolder"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            showFolderButton.Click += (_, _) => ShowFileInExplorer(entry.FullPath);

            var buttons = new StackPanel
            {
                Spacing = 8,
                Children = { githubButton, telegramButton, showFolderButton },
            };
            root.Children.Add(buttons);

            var spec = new HostedDialogSpec
            {
                Title = GlassSettingsResources.Get("CrashReportSend_Title"),
                Body = HostedDialogLayout.WrapBodyWithContentPadding(root),
                Footer = new HostedDialogFooterSpec
                {
                    PrimaryButtonText = GlassSettingsResources.Get("Dialog_Close"),
                    PrimaryButtonWidth = 104,
                    IsPrimaryEnabled = true,
                },
                MinWidth = 420,
                MaxWidth = 500,
                MaxHeight = 520,
                FitHeightToContent = true,
                FooterDividerFullWidth = true,
                FooterDividerTopMargin = 12,
            };

            await HostedDialogService.ShowAsync(spec, host =>
            {
                hostContext = host;
            }).ConfigureAwait(true);
        }
        finally
        {
            _isShowing = false;
        }
    }

    private static string BuildIssueTitle(string fileName, CrashDumpReportSummary? summary)
    {
        if (summary is not null && !string.IsNullOrWhiteSpace(summary.ProcessDisplay))
        {
            var proc = summary.ProcessDisplay.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? fileName;
            if (!string.IsNullOrWhiteSpace(summary.ExceptionDisplay) && summary.ExceptionDisplay != "—")
            {
                var exCode = summary.ExceptionDisplay.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(exCode))
                    return $"Crash report: {proc} ({exCode})";
            }
            return $"Crash report: {proc}";
        }

        return $"Crash report: {fileName}";
    }

    private static string BuildIssueBody(string reportText, string fileName, CrashDumpReportSummary? summary)
    {
        var sb = new StringBuilder();
        sb.AppendLine("### Crash report");
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "- File: `{0}`", fileName));
        if (summary is not null)
        {
            if (!string.IsNullOrWhiteSpace(summary.ProcessDisplay) && summary.ProcessDisplay != "—")
                sb.AppendLine($"- Process: `{summary.ProcessDisplay}`");
            if (!string.IsNullOrWhiteSpace(summary.ExceptionDisplay) && summary.ExceptionDisplay != "—")
                sb.AppendLine($"- Exception: `{summary.ExceptionDisplay}`");
            if (!string.IsNullOrWhiteSpace(summary.FaultingModuleDisplay) && summary.FaultingModuleDisplay != "—")
                sb.AppendLine($"- Faulting module: `{summary.FaultingModuleDisplay}`");
            if (!string.IsNullOrWhiteSpace(summary.LikelyOwner) && summary.LikelyOwner != "—")
                sb.AppendLine($"- Likely source: `{summary.LikelyOwner}`");
        }
        sb.AppendLine();

        if (reportText.Length <= MaxInlineGitHubBodyChars)
        {
            sb.AppendLine("```text");
            sb.AppendLine(reportText.TrimEnd());
            sb.AppendLine("```");
        }
        else
        {
            sb.AppendLine("<!-- Full crash report has been copied to your clipboard. Press Ctrl+V below or attach the .report.txt file. -->");
            sb.AppendLine("```text");
            sb.AppendLine("(paste full report with Ctrl+V)");
            sb.AppendLine("```");
        }

        return sb.ToString();
    }
}
