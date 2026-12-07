using System.Diagnostics;
using GlassSettings.Controls.Processes;
using GlassSettings.Strings;
using Microsoft.UI.Dispatching;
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
/// Диалог «Сообщить о проблеме»: описание, версии Windows/продуктов, необязательный минидамп
/// и явное согласие. Отправка — в приёмник GlassFeedbackBot (<c>docs/GlassFeedbackBot</c>);
/// если адрес в сборке не задан, текст копируется в буфер обмена и открывается Telegram-группа.
/// </summary>
internal static class FeedbackDialogService
{
    /// <summary>Лимит сервера: описание до 600 символов UTF-16.</summary>
    private const int MaxDescriptionLength = 600;
    private const double CompactDialogMinWidth = 520;

    private static bool _isShowing;

    public static async Task ShowAsync(XamlRoot? xamlRoot)
    {
        _ = xamlRoot;

        if (_isShowing)
            return;

        _isShowing = true;
        try
        {
            var dispatcher = DispatcherQueue.GetForCurrentThread();
            var isServerConfigured = FeedbackEndpoint.IsConfigured;

            var body = new StackPanel { Spacing = 12 };

            body.Children.Add(CreateText(
                GlassSettingsResources.Get(isServerConfigured ? "Feedback_IntroServer" : "Feedback_Intro"),
                "BodyTextBlockStyle"));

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
                Height = 132,
                MaxLength = MaxDescriptionLength,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            body.Children.Add(text);

            // Контекст хост-диалога появляется в configure; строке дампа он нужен лениво.
            HostedDialogHostContext? hostContext = null;

            DumpSelection dump = new();
            if (isServerConfigured)
            {
                body.Children.Add(CreateVersionsPreview());
                body.Children.Add(BuildDumpRow(dispatcher, dump, () => hostContext));
            }

            var diagnosticsToggle = new CheckBox
            {
                Content = GlassSettingsResources.Get("Feedback_AttachDiagnostics"),
                IsChecked = true
            };
            ToolTipService.SetToolTip(diagnosticsToggle, GlassSettingsResources.Get("Feedback_AttachDiagnosticsTip"));
            body.Children.Add(diagnosticsToggle);

            body.Children.Add(CreateText(
                GlassSettingsResources.Get(isServerConfigured ? "Feedback_HintServer" : "Feedback_Hint"),
                "CaptionTextBlockStyle",
                secondary: true));

            var footer = new HostedDialogFooterSpec
            {
                PrimaryButtonText = GlassSettingsResources.Get(isServerConfigured ? "Feedback_Submit" : "Feedback_SubmitTelegram"),
                PrimaryButtonWidth = 148,
                SecondaryButtonText = GlassSettingsResources.Get("Dialog_Cancel"),
                SecondaryButtonWidth = 108,
                IsPrimaryEnabled = false
            };

            var spec = new HostedDialogSpec
            {
                Title = GlassSettingsResources.Get("Feedback_Title"),
                Body = HostedDialogLayout.WrapBodyWithContentPadding(body),
                Footer = footer,
                MinWidth = CompactDialogMinWidth,
                MaxWidth = 680,
                MaxHeight = 620
            };

            var result = await HostedDialogService.ShowAsync(spec, context =>
            {
                hostContext = context;
                text.TextChanged += (_, _) =>
                    context.SetPrimaryEnabled(!string.IsNullOrWhiteSpace(text.Text));
            }).ConfigureAwait(true);

            if (result != HostedDialogResult.Primary)
                return;

            await SubmitAsync(
                (FeedbackCategory)Math.Max(category.SelectedIndex, 0),
                text.Text,
                diagnosticsToggle.IsChecked == true,
                dump.Path,
                dump.Consent).ConfigureAwait(true);
        }
        finally
        {
            _isShowing = false;
        }
    }

    /// <summary>Выбранный минидамп и явное согласие на его отправку.</summary>
    private sealed class DumpSelection
    {
        public string? Path { get; set; }

        public CheckBox? ConsentToggle { get; set; }

        /// <summary>Файл уходит только при явном согласии.</summary>
        public bool Consent => ConsentToggle?.IsChecked == true;
    }

    /// <summary>Предпросмотр того, что уйдёт вместе с описанием: версии, без путей.</summary>
    private static Border CreateVersionsPreview()
    {
        var products = FeedbackSystemInfo.GetProducts();
        var lines = new List<string>
        {
            string.Concat(
                GlassSettingsResources.Get("Feedback_SystemPreview"),
                ": ",
                FeedbackSystemInfo.GetWindowsVersion(),
                " · ",
                FeedbackSystemInfo.GetArchitecture())
        };
        foreach (var (id, version) in products)
            lines.Add($"{id}: {version}");

        var panel = new StackPanel { Spacing = 2 };
        foreach (var line in lines)
            panel.Children.Add(CreateText(line, "CaptionTextBlockStyle"));

        return new Border
        {
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(4),
            Background = AppThemeVisualResolver.ResolveThemeBrush("SubtleFillColorSecondaryBrush"),
            Child = panel
        };
    }

    private static StackPanel BuildDumpRow(
        DispatcherQueue dispatcher,
        DumpSelection state,
        Func<HostedDialogHostContext?> getHost)
    {

        var status = CreateText(GlassSettingsResources.Get("Feedback_DumpNone"), "CaptionTextBlockStyle");
        status.TextWrapping = TextWrapping.Wrap;

        var pick = new Button { Content = GlassSettingsResources.Get("Feedback_DumpPick") };
        var clear = new Button
        {
            Content = GlassSettingsResources.Get("Feedback_DumpClear"),
            Visibility = Visibility.Collapsed
        };

        var consent = new CheckBox
        {
            Content = GlassSettingsResources.Get("Feedback_DumpConsent"),
            Visibility = Visibility.Collapsed
        };
        ToolTipService.SetToolTip(consent, GlassSettingsResources.Get("Feedback_DumpConsentTip"));
        state.ConsentToggle = consent;

        void Refresh()
        {
            var hasDump = !string.IsNullOrEmpty(state.Path);
            clear.Visibility = hasDump ? Visibility.Visible : Visibility.Collapsed;
            consent.Visibility = hasDump ? Visibility.Visible : Visibility.Collapsed;
            if (!hasDump)
                consent.IsChecked = false;
        }

        Refresh();

        pick.Click += async (_, _) =>
        {
            var path = await PickDumpAsync(dispatcher, getHost()).ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(path))
                return;

            if (!FeedbackClient.TryValidateDump(path, out var sizeBytes))
            {
                await ShowMessageAsync(
                    GlassSettingsResources.Get("Feedback_DumpInvalidTitle"),
                    GlassSettingsResources.Get("Feedback_DumpInvalid")).ConfigureAwait(true);
                return;
            }

            state.Path = path;
            status.Text = string.Concat(
                Path.GetFileName(path),
                " · ",
                CrashDumpCatalog.FormatSize(sizeBytes));
            Refresh();
        };

        clear.Click += (_, _) =>
        {
            state.Path = null;
            status.Text = GlassSettingsResources.Get("Feedback_DumpNone");
            Refresh();
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8
        };
        buttons.Children.Add(pick);
        buttons.Children.Add(clear);

        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(CreateText(GlassSettingsResources.Get("Feedback_DumpHeader"), "BodyStrongTextBlockStyle"));
        panel.Children.Add(status);
        panel.Children.Add(buttons);
        panel.Children.Add(consent);
        panel.Children.Add(CreateText(GlassSettingsResources.Get("Feedback_DumpWarning"), "CaptionTextBlockStyle", secondary: true));

        return panel;
    }

    /// <summary>
    /// Выбор .dmp дочерним диалогом поверх формы обращения (штору держит форма —
    /// новый Push не нужен, иначе стопка шторы разрастётся).
    /// </summary>
    private static async Task<string?> PickDumpAsync(
        DispatcherQueue dispatcher,
        HostedDialogHostContext? host)
    {
        var panel = new ExecutableFilePickerPanel(
            dispatcher,
            [
                new ExecutableFilePickerExtensionFilterItem
                {
                    Extensions = [".dmp"],
                    DisplayName = GlassSettingsResources.Get("Feedback_DumpFilter")
                }
            ]);

        var spec = new HostedDialogSpec
        {
            Title = GlassSettingsResources.Get("Feedback_DumpPickTitle"),
            Body = panel,
            MinWidth = ExecutableFilePickerLayoutMetrics.CompactDialogMinWidth,
            MaxWidth = 900,
            MaxHeight = 560,
            BodyHandlesScroll = true,
            DeferPrimaryCloseToHost = true,
            Footer = new HostedDialogFooterSpec
            {
                PrimaryButtonText = GlassSettingsResources.Get("Attach_FilePickerSelect"),
                PrimaryButtonWidth = 108,
                IsPrimaryEnabled = false
            }
        };

        try
        {
            // Дочерний диалог поверх формы: контекст (primary, combo фильтра) подключает хост.
            var result = host is not null
                ? await host.ShowChildDialogAsync(spec, panel.AttachDialogContext).ConfigureAwait(true)
                : await HostedDialogService.ShowAsync(spec, panel.AttachDialogContext).ConfigureAwait(true);

            return result == HostedDialogResult.Primary ? panel.GetSelectedFilePath() : null;
        }
        finally
        {
            panel.PersistLastDirectory();
        }
    }

    private static Task ShowMessageAsync(string title, string message) =>
        HostedConfirmationDialogService.ConfirmAsync(new HostedConfirmationSpec
        {
            Title = title,
            Body = HostedConfirmationDialogService.CreateBody(message),
            Footer = HostedConfirmationDialogService.CreateFooter(GlassSettingsResources.Get("Dialog_Close"))
        });

    private static async Task SubmitAsync(
        FeedbackCategory category,
        string userText,
        bool includeDiagnostics,
        string? dumpPath,
        bool dumpConsent)
    {
        if (!FeedbackEndpoint.IsConfigured)
        {
            OpenTelegram(BuildTelegramPayload(category, userText, includeDiagnostics));
            return;
        }

        // Только известные серверу ключи: IReadOnlyDictionary → новый словарь (копия безопасна).
        var products = includeDiagnostics
            ? FeedbackSystemInfo.GetProducts().ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);

        var report = new FeedbackReportPayload(
            ComposeDescription(category, userText),
            includeDiagnostics ? FeedbackSystemInfo.GetWindowsVersion() : "unknown",
            FeedbackSystemInfo.GetArchitecture(),
            products,
            DumpConsent: dumpConsent && !string.IsNullOrWhiteSpace(dumpPath));

        WindowBusyOverlayService.Push(showProgress: true);
        FeedbackSendResult result;
        try
        {
            var dumpToSend = dumpConsent ? dumpPath : null;
            result = await FeedbackClient.SendAsync(report, dumpToSend, CancellationToken.None).ConfigureAwait(true);
        }
        finally
        {
            WindowBusyOverlayService.Pop();
        }

        if (result.IsDelivered)
        {
            await ShowMessageAsync(
                GlassSettingsResources.Get("Feedback_SentTitle"),
                string.Concat(GlassSettingsResources.Get("Feedback_Sent"), " ", result.TicketId)).ConfigureAwait(true);
            return;
        }

        var failure = GlassSettingsResources.Get($"Feedback_Error_{result.Status}");

        if (result.Status is FeedbackSendStatus.NotConfigured)
        {
            OpenTelegram(BuildTelegramPayload(category, userText, includeDiagnostics));
            return;
        }

        var retry = await HostedConfirmationDialogService.ConfirmAsync(new HostedConfirmationSpec
        {
            Title = GlassSettingsResources.Get("Feedback_FailedTitle"),
            Body = HostedConfirmationDialogService.CreateBody(
                string.Concat(failure, Environment.NewLine, Environment.NewLine, GlassSettingsResources.Get("Feedback_KeepForm"))),
            Footer = HostedConfirmationDialogService.CreateCancelConfirmFooter(
                GlassSettingsResources.Get("Feedback_SendToTelegram"),
                148)
        }).ConfigureAwait(true);

        // Автоматически не повторяем: заявка могла дойти до потери ответа.
        if (retry)
            OpenTelegram(BuildTelegramPayload(category, userText, includeDiagnostics));
    }

    private static string ComposeDescription(FeedbackCategory category, string userText)
    {
        var header = string.Concat(CategoryLabel(category), ": ");
        var trimmed = userText.Trim();
        var room = MaxDescriptionLength - header.Length;
        if (trimmed.Length > room)
            trimmed = trimmed[..room].TrimEnd();
        return string.Concat(header, trimmed);
    }

    /// <summary>Резервный путь без сервера: текст в буфер обмена + Telegram-группа проекта.</summary>
    internal static string BuildTelegramPayload(FeedbackCategory category, string userText, bool includeDiagnostics)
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
            lines.Add(string.Concat(
                FeedbackSystemInfo.GetWindowsVersion(),
                " · ",
                FeedbackSystemInfo.GetArchitecture()));
            foreach (var (id, version) in FeedbackSystemInfo.GetProducts())
                lines.Add($"{id}: {version}");
            foreach (var line in PlatformModuleVersions.DescribeForFeedback())
                lines.Add(line);
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string CategoryLabel(FeedbackCategory category) => category switch
    {
        FeedbackCategory.Bug => GlassSettingsResources.Get("Feedback_CategoryBug"),
        FeedbackCategory.Suggestion => GlassSettingsResources.Get("Feedback_CategorySuggestion"),
        _ => GlassSettingsResources.Get("Feedback_CategoryOther")
    };

    /// <summary>
    /// Предзаполнить текст в группе Telegram нельзя, поэтому копируем его в буфер обмена
    /// и открываем группу — пользователь вставляет текст (Ctrl+V) и отправляет.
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

    private static TextBlock CreateText(string text, string styleKey, bool secondary = false)
    {
        var block = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.WrapWholeWords,
            Style = Application.Current.Resources[styleKey] as Style
        };
        if (secondary)
            block.Foreground = AppThemeVisualResolver.ResolveThemeBrush("TextFillColorSecondaryBrush");
        return block;
    }
}
