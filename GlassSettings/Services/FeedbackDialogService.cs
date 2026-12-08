using GlassSettings.Controls.Processes;
using GlassSettings.Strings;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace GlassSettings.Services;

internal static class FeedbackDialogService
{
    /// <summary>Лимит сервера: описание до 600 символов UTF-16.</summary>
    private const int MaxDescriptionLength = 600;
    private const double CompactDialogMinWidth = 520;

    private static bool _isShowing;

    public static async Task ShowAsync(XamlRoot? xamlRoot)
    {
        if (_isShowing || xamlRoot is null)
            return;

        _isShowing = true;
        try
        {
            var isConfigured = FeedbackEndpoint.IsConfigured;

            var dispatcher = DispatcherQueue.GetForCurrentThread();
            var windowsVersion = FeedbackSystemInfo.GetWindowsVersion();
            var architecture = FeedbackSystemInfo.GetArchitecture();
            var products = FeedbackSystemInfo.GetProducts();
            var body = new StackPanel { Spacing = 12 };
            body.Children.Add(CreateText(GlassSettingsResources.Get("Feedback_IntroServer"), "BodyTextBlockStyle"));

            var categoryLabels = new[]
            {
                GlassSettingsResources.Get("Feedback_CategoryBug"),
                GlassSettingsResources.Get("Feedback_CategorySuggestion"),
                GlassSettingsResources.Get("Feedback_CategoryOther")
            };
            var category = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Header = GlassSettingsResources.Get("Feedback_Category"),
                ItemsSource = categoryLabels,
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
                MaxLength = MaxDescriptionLength - categoryLabels.Max(label => label.Length) - 2,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            body.Children.Add(isConfigured ? text : CreateUnavailableMessageField(text));

            using var lifetime = new CancellationTokenSource();
            var cancellationToken = lifetime.Token;
            HostedDialogHostContext? hostContext = null;
            var sending = false;
            var ticketId = string.Empty;

            var preview = CreateVersionsPreview(windowsVersion, architecture, products);
            var diagnosticsToggle = new CheckBox
            {
                Content = GlassSettingsResources.Get("Feedback_AttachDiagnostics"),
                IsChecked = true
            };
            ToolTipService.SetToolTip(diagnosticsToggle, GlassSettingsResources.Get("Feedback_AttachDiagnosticsTip"));
            diagnosticsToggle.Checked += (_, _) => preview.Visibility = Visibility.Visible;
            diagnosticsToggle.Unchecked += (_, _) => preview.Visibility = Visibility.Collapsed;
            body.Children.Add(diagnosticsToggle);
            body.Children.Add(preview);

            var feedback = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Error, Visibility = Visibility.Collapsed };
            var progress = new ProgressBar { IsIndeterminate = true, Visibility = Visibility.Collapsed };
            body.Children.Insert(0, feedback);
            body.Children.Insert(1, progress);

            var dump = new DumpSelection();
            var dumpRow = BuildDumpRow(dispatcher, dump, () => hostContext, RefreshPrimary, ShowError, cancellationToken, out var setDumpEnabled);
            body.Children.Add(dumpRow);
            body.Children.Add(CreateText(GlassSettingsResources.Get("Feedback_HintServer"), "CaptionTextBlockStyle", secondary: true));

            bool CanSubmit() => isConfigured && !sending && !dump.IsPicking && !string.IsNullOrWhiteSpace(text.Text)
                && (dump.Path is null || dump.Consent);

            void RefreshPrimary() => hostContext?.SetPrimaryEnabled(CanSubmit());

            void ShowError(string title, string message)
            {
                feedback.Title = title;
                feedback.Message = message;
                feedback.Visibility = Visibility.Visible;
                feedback.IsOpen = true;
                dispatcher.TryEnqueue(() =>
                {
                    if (!cancellationToken.IsCancellationRequested && feedback.IsOpen)
                        feedback.StartBringIntoView();
                });
            }

            void SetSending(bool value)
            {
                sending = value;
                category.IsEnabled = text.IsEnabled = diagnosticsToggle.IsEnabled = !value;
                setDumpEnabled(!value);
                progress.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
                if (hostContext is not null)
                {
                    hostContext.PrimaryButton.Content = GlassSettingsResources.Get(value ? "Feedback_Sending" : "Feedback_Submit");
                    RefreshPrimary();
                }
            }

            var spec = new HostedDialogSpec
            {
                Title = GlassSettingsResources.Get("Feedback_Title"),
                Body = HostedDialogLayout.WrapBodyWithContentPadding(body),
                Footer = new HostedDialogFooterSpec
                {
                    PrimaryButtonText = GlassSettingsResources.Get("Feedback_Submit"),
                    PrimaryButtonWidth = 148,
                    SecondaryButtonText = GlassSettingsResources.Get("Dialog_Cancel"),
                    SecondaryButtonWidth = 108,
                    IsPrimaryEnabled = false
                },
                DeferPrimaryCloseToHost = true,
                MinWidth = CompactDialogMinWidth,
                MaxWidth = 680,
                MaxHeight = 620
            };

            HostedDialogResult result;
            try
            {
                result = await HostedDialogService.ShowAsync(spec, context =>
                {
                    hostContext = context;
                    text.TextChanged += (_, _) => RefreshPrimary();
                    context.PrimaryButton.Click += async (_, _) =>
                    {
                        if (!CanSubmit() || cancellationToken.IsCancellationRequested)
                            return;

                        var includeDiagnostics = diagnosticsToggle.IsChecked == true;
                        var attachment = dump.Consent ? dump.Path : null;
                        var label = category.SelectedItem as string ?? categoryLabels[0];
                        var payload = new FeedbackReportPayload(
                            $"{label}: {text.Text.Trim()}",
                            includeDiagnostics ? windowsVersion : "unknown",
                            includeDiagnostics ? architecture : "unknown",
                            includeDiagnostics ? new Dictionary<string, string>(products, StringComparer.Ordinal) : [],
                            DumpConsent: attachment is not null);

                        feedback.IsOpen = false;
                        feedback.Visibility = Visibility.Collapsed;
                        SetSending(true);
                        FeedbackSendResult sent;
                        try
                        {
                            sent = await FeedbackClient.SendAsync(payload, attachment, cancellationToken).ConfigureAwait(true);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            return;
                        }
                        finally
                        {
                            if (!cancellationToken.IsCancellationRequested)
                                SetSending(false);
                        }

                        if (cancellationToken.IsCancellationRequested)
                            return;

                        if (sent.IsDelivered)
                        {
                            ticketId = sent.TicketId!;
                            context.ClosePrimary();
                        }
                        else
                        {
                            ShowError(
                                GlassSettingsResources.Get("Feedback_FailedTitle"),
                                GlassSettingsResources.Get($"Feedback_Error_{sent.Status}"));
                        }
                    };
                    RefreshPrimary();
                }).ConfigureAwait(true);
            }
            finally
            {
                lifetime.Cancel();
            }

            if (result == HostedDialogResult.Primary && ticketId.Length != 0)
                await ShowMessageAsync(
                    GlassSettingsResources.Get("Feedback_SentTitle"),
                    string.Concat(GlassSettingsResources.Get("Feedback_Sent"), " ", ticketId)).ConfigureAwait(true);
        }
        finally
        {
            _isShowing = false;
        }
    }

    /// <summary>Сохраняет поле и его высоту; уведомление занимает только область ввода, без заголовка.</summary>
    private static Grid CreateUnavailableMessageField(TextBox text)
    {
        var field = new Grid { Height = text.Height };
        field.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        field.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var header = CreateText((string)text.Header, "BodyTextBlockStyle");
        header.Margin = new Thickness(0, 0, 0, 8);
        field.Children.Add(header);

        text.Header = null;
        text.Height = double.NaN;
        text.IsReadOnly = true;
        text.PlaceholderText = string.Empty;
        Grid.SetRow(text, 1);
        field.Children.Add(text);

        var message = CreateText(string.Empty, "BodyTextBlockStyle");
        message.TextAlignment = TextAlignment.Center;
        message.HorizontalAlignment = HorizontalAlignment.Stretch;
        message.VerticalAlignment = VerticalAlignment.Center;
        message.Margin = new Thickness(12);
        message.Inlines.Add(new Run
        {
            Text = GlassSettingsResources.Get("Feedback_Unavailable") + " "
        });
        var chatLink = new Hyperlink();
        chatLink.Inlines.Add(new Run { Text = GlassSettingsResources.Get("Feedback_TelegramChat") });
        chatLink.Click += (_, _) => GlassSupportLinks.Open(GlassSupportLinks.TelegramGroup);
        message.Inlines.Add(chatLink);
        Grid.SetRow(message, 1);
        field.Children.Add(message);
        return field;
    }

    /// <summary>Выбранный минидамп и явное согласие на его отправку.</summary>
    private sealed class DumpSelection
    {
        public string? Path { get; set; }

        public bool IsPicking { get; set; }

        public bool Consent { get; set; }
    }

    /// <summary>Предпросмотр того, что уйдёт вместе с описанием: версии, без путей.</summary>
    private static Border CreateVersionsPreview(
        string windowsVersion,
        string architecture,
        IReadOnlyDictionary<string, string> products)
    {
        var lines = new List<string>
        {
            GlassSettingsResources.Get("Feedback_SystemPreview"),
            $"Windows: {windowsVersion} · {architecture}"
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
        Func<HostedDialogHostContext?> getHost,
        Action refreshPrimary,
        Action<string, string> showError,
        CancellationToken cancellationToken,
        out Action<bool> setEnabled)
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
        setEnabled = enabled => pick.IsEnabled = clear.IsEnabled = consent.IsEnabled = enabled;

        void Refresh()
        {
            var hasDump = state.Path is not null;
            clear.Visibility = hasDump ? Visibility.Visible : Visibility.Collapsed;
            consent.Visibility = hasDump ? Visibility.Visible : Visibility.Collapsed;
            state.Consent = hasDump && consent.IsChecked == true;
            refreshPrimary();
        }

        consent.Checked += (_, _) => Refresh();
        consent.Unchecked += (_, _) => Refresh();
        Refresh();

        pick.Click += async (_, _) =>
        {
            if (state.IsPicking || !pick.IsEnabled || cancellationToken.IsCancellationRequested || getHost() is not { } host)
                return;

            state.IsPicking = true;
            pick.IsEnabled = clear.IsEnabled = consent.IsEnabled = false;
            refreshPrimary();
            try
            {
                var path = await PickDumpAsync(dispatcher, host).ConfigureAwait(true);
                if (string.IsNullOrWhiteSpace(path) || cancellationToken.IsCancellationRequested)
                    return;

                var sizeBytes = await Task.Run(() => FeedbackClient.GetValidDumpSize(path)).ConfigureAwait(true);
                if (cancellationToken.IsCancellationRequested)
                    return;
                if (sizeBytes is null)
                {
                    showError(
                        GlassSettingsResources.Get("Feedback_DumpInvalidTitle"),
                        GlassSettingsResources.Get("Feedback_DumpInvalid"));
                    return;
                }

                consent.IsChecked = false;
                state.Path = path;
                status.Text = string.Concat(Path.GetFileName(path), " · ", CrashDumpCatalog.FormatSize(sizeBytes.Value));
                Refresh();
            }
            finally
            {
                state.IsPicking = false;
                if (!cancellationToken.IsCancellationRequested)
                {
                    pick.IsEnabled = clear.IsEnabled = consent.IsEnabled = true;
                    refreshPrimary();
                }
            }
        };

        clear.Click += (_, _) =>
        {
            if (!clear.IsEnabled || cancellationToken.IsCancellationRequested)
                return;

            state.Path = null;
            consent.IsChecked = false;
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
        HostedDialogHostContext host)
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
            var result = await host.ShowChildDialogAsync(spec, panel.AttachDialogContext).ConfigureAwait(true);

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
