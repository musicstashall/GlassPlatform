using System.Diagnostics;
using System.Runtime.InteropServices;
using GlassSettings.Strings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace GlassSettings.Services;

/// <summary>Категории обращения в диалоге «Сообщить о проблеме».</summary>
internal enum FeedbackCategory
{
    Bug = 0,
    Suggestion = 1,
    Other = 2
}

/// <summary>
/// Диалог «Сообщить о проблеме» на Обзоре: собирает текст, категорию и диагностический блок
/// (версии модулей, сборка Windows) и отправляет обращение в Telegram.
/// </summary>
internal static class FeedbackDialogService
{
    /// <summary>
    /// Текст ограничен лимитом Telegram (4096 символов) с запасом на заголовок и диагностику.
    /// </summary>
    private const int MaxUserTextLength = 1500;
    private const int MaxTelegramBodyLength = 3800;

    private static bool _isShowing;

    public static async Task ShowAsync(XamlRoot? xamlRoot)
    {
        _ = xamlRoot;

        if (_isShowing)
            return;

        _isShowing = true;
        try
        {
            var body = new StackPanel { Spacing = 12 };

            body.Children.Add(new TextBlock
            {
                Text = GlassSettingsResources.Get("Feedback_Intro"),
                TextWrapping = TextWrapping.WrapWholeWords,
                Style = Application.Current.Resources["BodyTextBlockStyle"] as Style
            });

            var category = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Header = GlassSettingsResources.Get("Feedback_Category"),
                ItemsSource = new[]
                {
                    GlassSettingsResources.Get("Feedback_CategoryBug"),
                    GlassSettingsResources.Get("Feedback_CategorySuggestion"),
                    GlassSettingsResources.Get("Feedback_CategoryOther")
                },
                SelectedIndex = 0
            };
            body.Children.Add(category);

            var text = new TextBox
            {
                Header = GlassSettingsResources.Get("Feedback_Message"),
                PlaceholderText = GlassSettingsResources.Get("Feedback_MessagePlaceholder"),
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 150,
                MaxLength = MaxUserTextLength,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            body.Children.Add(text);

            var diagnosticsToggle = new CheckBox
            {
                Content = GlassSettingsResources.Get("Feedback_AttachDiagnostics"),
                IsChecked = true
            };
            ToolTipService.SetToolTip(diagnosticsToggle, GlassSettingsResources.Get("Feedback_AttachDiagnosticsTip"));
            body.Children.Add(diagnosticsToggle);

            body.Children.Add(new TextBlock
            {
                Text = GlassSettingsResources.Get("Feedback_Hint"),
                TextWrapping = TextWrapping.WrapWholeWords,
                Style = Application.Current.Resources["CaptionTextBlockStyle"] as Style,
                Foreground = AppThemeVisualResolver.ResolveThemeBrush("TextFillColorSecondaryBrush")
            });

            var footer = new HostedDialogFooterSpec
            {
                PrimaryButtonText = GlassSettingsResources.Get("Feedback_Submit"),
                PrimaryButtonWidth = 116,
                SecondaryButtonText = GlassSettingsResources.Get("Dialog_Cancel"),
                SecondaryButtonWidth = 116,
                IsPrimaryEnabled = false
            };

            var spec = new HostedDialogSpec
            {
                Title = GlassSettingsResources.Get("Feedback_Title"),
                Body = HostedDialogLayout.WrapBodyWithContentPadding(body),
                Footer = footer,
                MinWidth = 520,
                MaxWidth = 640
            };

            var result = await HostedDialogService.ShowAsync(spec, context =>
            {
                text.TextChanged += (_, _) =>
                    context.SetPrimaryEnabled(!string.IsNullOrWhiteSpace(text.Text));
            }).ConfigureAwait(true);

            if (result != HostedDialogResult.Primary)
                return;

            var payload = BuildPayload(
                (FeedbackCategory)Math.Max(category.SelectedIndex, 0),
                text.Text,
                diagnosticsToggle.IsChecked == true);

            OpenTelegram(payload);
        }
        finally
        {
            _isShowing = false;
        }
    }

    /// <summary>
    /// Собирает текст обращения. Без персональных данных: только версии и сборка ОС.
    /// </summary>
    internal static string BuildPayload(FeedbackCategory category, string userText, bool includeDiagnostics)
    {
        var lines = new List<string>
        {
            GlassSettingsResources.Get("Feedback_TelegramHeader"),
            string.Concat(GlassSettingsResources.Get("Feedback_Category"), ": ", CategoryLabel(category)),
            string.Empty,
            userText.Trim()
        };

        if (includeDiagnostics)
        {
            lines.Add(string.Empty);
            lines.Add(GlassSettingsResources.Get("Feedback_TelegramDiagnostics"));
            lines.Add(Environment.OSVersion.VersionString);
            lines.Add($"{RuntimeInformation.OSArchitecture} · {RuntimeInformation.ProcessArchitecture}");
            foreach (var line in PlatformModuleVersions.DescribeForFeedback())
                lines.Add(line);
        }

        var payload = string.Join(Environment.NewLine, lines);
        return payload.Length <= MaxTelegramBodyLength ? payload : payload[..MaxTelegramBodyLength];
    }

    private static string CategoryLabel(FeedbackCategory category) => category switch
    {
        FeedbackCategory.Bug => GlassSettingsResources.Get("Feedback_CategoryBug"),
        FeedbackCategory.Suggestion => GlassSettingsResources.Get("Feedback_CategorySuggestion"),
        _ => GlassSettingsResources.Get("Feedback_CategoryOther")
    };

    /// <summary>
    /// Telegram не поддерживает предзаполнение текста в группе, поэтому:
    /// 1) текст копируется в буфер обмена; 2) открывается группа — остаётся вставить (Ctrl+V).
    /// </summary>
    private static void OpenTelegram(string payload)
    {
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(payload);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"GlassSettings feedback clipboard failed: {ex}");
        }

        GlassSupportLinks.Open(GlassSupportLinks.TelegramGroup);
    }
}
