using GlassSettings.Controls;
using GlassSettings.Controls.Processes;
using GlassSettings.Strings;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace GlassSettings.Services;

internal static class FeedbackDialogService
{
    /// <summary>Лимит сервера: описание до 600 символов UTF-16.</summary>
    private const int MaxDescriptionLength = 600;
    private const double CompactDialogMinWidth = 520;
    private const double HintFontSize = 11;

    // Временное отключение формы без удаления её функциональности.
    // Для восстановления: false и настроенный GlassFeedbackEndpoint.
    private static readonly bool ForceDisabled = true;
    // Визуальная приёмка завершена: тестовые исключения Disabled выключены.
    private static readonly bool AllowAttachmentTestingWhileDisabled = false;
    private static readonly bool AllowMessageFieldTestingWhileDisabled = false;

    private enum DialogMode { Enabled, Disabled }

    private static DialogMode Mode => ForceDisabled || !FeedbackEndpoint.IsConfigured
        ? DialogMode.Disabled : DialogMode.Enabled;

    private static bool _isShowing;

    public static async Task ShowAsync(
        XamlRoot? xamlRoot,
        string? initialAttachmentPath = null,
        CrashDumpReportSummary? crashReportSummary = null,
        string? crashReportPath = null)
    {
        if (_isShowing || xamlRoot is null)
            return;

        if (string.IsNullOrWhiteSpace(initialAttachmentPath) || !File.Exists(initialAttachmentPath))
            initialAttachmentPath = crashReportPath;

        _isShowing = true;
        try
        {
            using var dropTrace = new FeedbackDropTrace();
            var isDisabled = Mode == DialogMode.Disabled;
            var messageFieldEnabled = !isDisabled || AllowMessageFieldTestingWhileDisabled;
            dropTrace.Write("dialog.mode", $"disabled={isDisabled} attachmentTest={AllowAttachmentTestingWhileDisabled} fieldTest={AllowMessageFieldTestingWhileDisabled}");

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
                SelectedIndex = 0,
                IsEnabled = !isDisabled
            };
            body.Children.Add(category);

            var text = new TextBox
            {
                Header = GlassSettingsResources.Get("Feedback_Message"),
                PlaceholderText = GlassSettingsResources.Get("Feedback_MessagePlaceholder"),
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 214,
                IsEnabled = messageFieldEnabled,
                IsTabStop = messageFieldEnabled,
                MaxLength = MaxDescriptionLength - categoryLabels.Max(label => label.Length) - 2,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            FrameworkElement messageField = CreateMessageField(
                text,
                unavailable: isDisabled && !AllowMessageFieldTestingWhileDisabled,
                initialAttachmentPath,
                crashReportSummary,
                crashReportPath);

            using var lifetime = new CancellationTokenSource();
            var cancellationToken = lifetime.Token;
            HostedDialogHostContext? hostContext = null;
            var sending = false;
            var ticketId = string.Empty;

            var feedback = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Error, Visibility = Visibility.Collapsed };
            var progress = new ProgressBar { IsIndeterminate = true, Visibility = Visibility.Collapsed };
            body.Children.Insert(0, feedback);
            body.Children.Insert(1, progress);

            using var attachments = new AttachmentSelection();
            var attachmentsRow = BuildAttachmentsRow(dispatcher, attachments, () => hostContext, RefreshPrimary,
                cancellationToken, ShowError, dropTrace, out var setAttachmentsEnabled, out var pasteImage, out var dropFiles, out var dropPaths, out var addInitialPaths);
            setAttachmentsEnabled(!isDisabled || AllowAttachmentTestingWhileDisabled);
            var lowerContent = new StackPanel { Spacing = 12 };
            lowerContent.Children.Add(attachmentsRow);
            lowerContent.Children.Add(CreateAttachmentNotice());
            var responsiveBody = new FeedbackDialogBodyPanel(body, messageField, lowerContent);

            bool CanSubmit() => !isDisabled && !sending && !attachments.IsPicking && !string.IsNullOrWhiteSpace(text.Text);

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
                category.IsEnabled = !isDisabled && !value;
                text.IsEnabled = messageFieldEnabled && !value;
                setAttachmentsEnabled((!isDisabled || AllowAttachmentTestingWhileDisabled) && !value);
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
                Body = HostedDialogLayout.WrapBodyWithContentPadding(responsiveBody),
                BodyHandlesScroll = true,
                FooterDividerFullWidth = true,
                FooterDividerTopMargin = 12,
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

            // Только явные Ctrl+V/Paste, без мониторинга буфера. Область действия — время жизни формы.
            bool TryPasteImage()
            {
                if (sending || attachments.IsPicking || (isDisabled && !AllowAttachmentTestingWhileDisabled)
                    || cancellationToken.IsCancellationRequested)
                    return false;
                try
                {
                    var data = Clipboard.GetContent();
                    if (!data.Contains(StandardDataFormats.Bitmap))
                        return false;
                    _ = pasteImage(data); // Обработчик сам сообщает ошибки и освобождает busy-state.
                    return true;
                }
                catch (Exception ex)
                {
                    ShowError(GlassSettingsResources.Get("Feedback_FailedTitle"),
                        GlassSettingsResources.Get("Feedback_ClipboardFailed"));
                    System.Diagnostics.Debug.WriteLine($"Feedback clipboard access failed: {ex}");
                    return false;
                }
            }

            void OnPaste(object sender, TextControlPasteEventArgs e)
            {
                if (TryPasteImage())
                    e.Handled = true;
            }

            void OnKeyDown(object sender, KeyRoutedEventArgs e)
            {
                if (e.Key == Windows.System.VirtualKey.V
                    && (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
                        & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0
                    && TryPasteImage())
                    e.Handled = true;
            }

            bool CanImportFiles() => !sending && !attachments.IsPicking
                && (!isDisabled || AllowAttachmentTestingWhileDisabled) && !cancellationToken.IsCancellationRequested;
            bool CanDropFiles(DataPackageView data) => CanImportFiles() && data.Contains(StandardDataFormats.StorageItems);

            string DropState() => $"sending={sending} busy={attachments.IsPicking} disabled={isDisabled} " +
                $"test={AllowAttachmentTestingWhileDisabled} cancelled={cancellationToken.IsCancellationRequested}";

            void OnDragEnter(object sender, DragEventArgs e) =>
                dropTrace.Changed("winui.enter", $"source={e.OriginalSource?.GetType().Name} {DropState()}");
            void OnDragLeave(object sender, DragEventArgs e) =>
                dropTrace.Changed("winui.leave", DropState());

            void OnDragOver(object sender, DragEventArgs e)
            {
                try
                {
                    var storage = e.DataView.Contains(StandardDataFormats.StorageItems);
                    var accepted = CanDropFiles(e.DataView);
                    dropTrace.Changed("winui.over", $"storage={storage} accepted={accepted} " +
                        $"source={e.OriginalSource?.GetType().Name} handledBefore={e.Handled} {DropState()}");
                    e.AcceptedOperation = accepted ? DataPackageOperation.Copy : DataPackageOperation.None;
                    e.Handled = true;
                }
                catch (Exception ex)
                {
                    dropTrace.Error("winui.over.error", ex);
                    e.AcceptedOperation = DataPackageOperation.None;
                    e.Handled = true;
                }
            }

            async void OnDrop(object sender, DragEventArgs e)
            {
                dropTrace.Write("winui.drop.enter", $"source={e.OriginalSource?.GetType().Name} {DropState()}");
                e.Handled = true;
                var deferral = e.GetDeferral();
                try
                {
                    if (!CanDropFiles(e.DataView))
                    {
                        dropTrace.Write("winui.drop.reject", $"storage={e.DataView.Contains(StandardDataFormats.StorageItems)} {DropState()}");
                        e.AcceptedOperation = DataPackageOperation.None;
                        return;
                    }
                    e.AcceptedOperation = DataPackageOperation.Copy;
                    await dropFiles(e.DataView).ConfigureAwait(true);
                    dropTrace.Write("winui.drop.complete", $"attachments={attachments.Paths.Count}");
                }
                catch (Exception ex) { dropTrace.Error("winui.drop.error", ex); }
                finally { deferral.Complete(); }
            }

            var fileDropSurface = messageField;
            fileDropSurface.AllowDrop = !isDisabled || AllowAttachmentTestingWhileDisabled;
            // В Disabled не рекламируем приём файлов через WS_EX_ACCEPTFILES.
            using var nativeDrop = fileDropSurface.AllowDrop
                ? new FeedbackFileDropTarget(fileDropSurface, CanImportFiles, dropPaths,
                    dropTrace, (FrameworkElement)spec.Body)
                : null;
            var enterHandler = new DragEventHandler(OnDragEnter);
            var leaveHandler = new DragEventHandler(OnDragLeave);
            fileDropSurface.AddHandler(UIElement.DragEnterEvent, enterHandler, handledEventsToo: true);
            fileDropSurface.AddHandler(UIElement.DragLeaveEvent, leaveHandler, handledEventsToo: true);
            dropTrace.Write("winui.register", $"allowDrop={fileDropSurface.AllowDrop} surface={fileDropSurface.GetType().Name} target=messageField");
            var dragHandler = new DragEventHandler(OnDragOver);
            var dropHandler = new DragEventHandler(OnDrop);
            fileDropSurface.AddHandler(UIElement.DragOverEvent, dragHandler, handledEventsToo: true);
            fileDropSurface.AddHandler(UIElement.DropEvent, dropHandler, handledEventsToo: true);

            var keyHost = xamlRoot.Content;
            var keyHandler = new KeyEventHandler(OnKeyDown);
            text.Paste += OnPaste;
            keyHost.AddHandler(UIElement.KeyDownEvent, keyHandler, handledEventsToo: true);
            HostedDialogResult result;
            try
            {
                result = await HostedDialogService.ShowAsync(spec, context =>
                {
                    hostContext = context;
                    if (!string.IsNullOrWhiteSpace(initialAttachmentPath) && File.Exists(initialAttachmentPath))
                        _ = addInitialPaths([initialAttachmentPath]);
                    text.TextChanged += (_, _) => RefreshPrimary();
                    context.PrimaryButton.Click += async (_, _) =>
                    {
                        if (!CanSubmit() || cancellationToken.IsCancellationRequested)
                            return;

                        // v1 не умеет несколько/произвольные вложения. Не отбрасывать их молча.
                        var files = attachments.Paths.ToArray();
                        if (files.Length > 1 || (files.Length == 1
                            && !string.Equals(Path.GetExtension(files[0]), ".dmp", StringComparison.OrdinalIgnoreCase)))
                        {
                            ShowError(GlassSettingsResources.Get("Feedback_FailedTitle"),
                                GlassSettingsResources.Get("Feedback_AttachmentTransportPending"));
                            return;
                        }
                        var attachment = files.FirstOrDefault();
                        var label = category.SelectedItem as string ?? categoryLabels[0];
                        var payload = new FeedbackReportPayload(
                            $"{label}: {text.Text.Trim()}",
                            windowsVersion,
                            architecture,
                            new Dictionary<string, string>(products, StringComparer.Ordinal),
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
                            attachments.ClipboardImages.Dispose();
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
                keyHost.RemoveHandler(UIElement.KeyDownEvent, keyHandler);
                text.Paste -= OnPaste;
                dropTrace.Write("dialog.close", $"attachments={attachments.Paths.Count} cancelled={cancellationToken.IsCancellationRequested}");
                fileDropSurface.RemoveHandler(UIElement.DragEnterEvent, enterHandler);
                fileDropSurface.RemoveHandler(UIElement.DragLeaveEvent, leaveHandler);
                fileDropSurface.RemoveHandler(UIElement.DragOverEvent, dragHandler);
                fileDropSurface.RemoveHandler(UIElement.DropEvent, dropHandler);
                fileDropSurface.AllowDrop = false;
                nativeDrop?.Dispose();
                lifetime.Cancel();
                attachments.ClipboardImages.Dispose();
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
    private static Grid CreateMessageField(
        TextBox text,
        bool unavailable,
        string? initialAttachmentPath,
        CrashDumpReportSummary? crashReportSummary,
        string? crashReportPath)
    {
        var field = new Grid { Height = text.Height };
        field.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        field.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var header = CreateText((string)text.Header, "BodyTextBlockStyle");
        header.Margin = new Thickness(0, 0, 0, 8);
        field.Children.Add(header);

        text.Header = null;
        text.Height = double.NaN;
        text.IsReadOnly = unavailable;
        text.PlaceholderText = string.Empty;
        Grid.SetRow(text, 1);
        field.Children.Add(text);

        // Отдельный слой в тех же координатах, добавленный ПОСЛЕ TextBox:
        // он перекрывает область ввода, но не заголовок и не меняет высоту поля.
        // Подсказка пустого поля пропускает ввод/drop в TextBox. В Disabled ссылки активны.
        var overlay = new Grid { IsHitTestVisible = unavailable };
        Grid.SetRow(overlay, 1);
        field.Children.Add(overlay);

        var message = CreateFeedbackHint(string.Empty);
        message.TextAlignment = TextAlignment.Center;
        message.HorizontalAlignment = HorizontalAlignment.Center;
        message.VerticalAlignment = VerticalAlignment.Center;
        message.MaxWidth = unavailable ? 340 : 360;
        message.Margin = new Thickness(12, 0, 12, 0);
        if (unavailable)
        {
            message.Inlines.Add(new Run { Text = GlassSettingsResources.Get("Feedback_Unavailable") + " " });
            var chatLink = new Hyperlink { Foreground = message.Foreground };
            chatLink.Inlines.Add(new Run { Text = GlassSettingsResources.Get("Feedback_TelegramChat") });
            chatLink.Click += (_, _) => GlassSupportLinks.Open(GlassSupportLinks.TelegramGroup);
            message.Inlines.Add(chatLink);

            message.Inlines.Add(new Run { Text = " " + GlassSettingsResources.Get("Feedback_Or") + " " });
            var githubLink = new Hyperlink { Foreground = message.Foreground };
            githubLink.Inlines.Add(new Run { Text = GlassSettingsResources.Get("Feedback_GitHubIssue") });
            githubLink.Click += (_, _) => OpenGitHubIssue(crashReportPath ?? initialAttachmentPath, crashReportSummary);
            message.Inlines.Add(githubLink);
        }
        else
        {
            message.Text = GlassSettingsResources.Get("Feedback_MessagePlaceholder");
            void RefreshHint() => overlay.Visibility = string.IsNullOrEmpty(text.Text)
                && text.FocusState == FocusState.Unfocused ? Visibility.Visible : Visibility.Collapsed;
            text.TextChanged += (_, _) => RefreshHint();
            text.GotFocus += (_, _) => RefreshHint();
            text.LostFocus += (_, _) => RefreshHint();
            RefreshHint();
        }
        overlay.Children.Add(message);
        return field;
    }

    private static void OpenGitHubIssue(string? attachmentPath, CrashDumpReportSummary? summary)
    {
        if (string.IsNullOrWhiteSpace(attachmentPath) && summary is null)
        {
            GlassSupportLinks.Open($"{GlassSupportLinks.Repository}/issues/new");
            return;
        }

        var fileName = !string.IsNullOrWhiteSpace(attachmentPath)
            ? Path.GetFileName(attachmentPath)
            : "crash.report.txt";

        var title = BuildGitHubIssueTitle(fileName, summary);
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("### Crash report");
        sb.AppendLine($"- Saved report file: `{fileName}`");
        if (summary is not null)
        {
            if (!string.IsNullOrWhiteSpace(summary.ProcessDisplay) && summary.ProcessDisplay != "—")
                sb.AppendLine($"- Process: `{summary.ProcessDisplay}`");
            if (!string.IsNullOrWhiteSpace(summary.ExceptionDisplay) && summary.ExceptionDisplay != "—")
                sb.AppendLine($"- Exception: `{summary.ExceptionDisplay}`");
            if (!string.IsNullOrWhiteSpace(summary.FaultingModuleDisplay) && summary.FaultingModuleDisplay != "—")
                sb.AppendLine($"- Faulting module: `{summary.FaultingModuleDisplay}`");
            if (summary.Attribution is { } attribution)
                sb.AppendLine($"- Evidence: `{attribution.Summary}` (confidence: {attribution.ClassificationConfidence}; rule: {attribution.RuleId})");
            else if (!string.IsNullOrWhiteSpace(summary.LikelyOwner) && summary.LikelyOwner != "—")
                sb.AppendLine($"- Likely source: `{summary.LikelyOwner}`");
        }
        sb.AppendLine();
        sb.AppendLine("<!-- Please attach the saved .report.txt file and, when available, the raw .dmp to this issue. -->");

        var url = $"{GlassSupportLinks.Repository}/issues/new?title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(sb.ToString())}";
        GlassSupportLinks.Open(url);
    }

    private static string BuildGitHubIssueTitle(string fileName, CrashDumpReportSummary? summary)
    {
        if (summary is not null && !string.IsNullOrWhiteSpace(summary.ProcessDisplay) && summary.ProcessDisplay != "—")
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

    /// <summary>Локальный список вложений: без ограничений типа, размера и количества до реализации бота.</summary>
    private sealed class AttachmentSelection : IDisposable
    {
        public List<string> Paths { get; } = [];
        public bool IsPicking { get; set; }
        public FeedbackClipboardImages ClipboardImages { get; } = new();
        public void Dispose() => ClipboardImages.Dispose();
    }

    private static StackPanel BuildAttachmentsRow(
        DispatcherQueue dispatcher,
        AttachmentSelection state,
        Func<HostedDialogHostContext?> getHost,
        Action refreshPrimary,
        CancellationToken cancellationToken,
        Action<string, string> showError,
        FeedbackDropTrace dropTrace,
        out Action<bool> setEnabled,
        out Func<DataPackageView, Task> pasteImage,
        out Func<DataPackageView, Task> dropFiles,
        out Func<IReadOnlyList<string>, Task> dropPaths,
        out Func<IReadOnlyList<string>, Task> addInitialPaths)
    {
        var pick = new Button { Content = GlassSettingsResources.Get("Feedback_DumpPick") };
        var cards = new FeedbackAttachmentPanel
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = Visibility.Collapsed
        };
        var removeButtons = new List<Button>();
        var attachmentsEnabled = false;
        void UpdateEnabled()
        {
            pick.IsEnabled = attachmentsEnabled && !state.IsPicking;
            foreach (var button in removeButtons)
                button.IsEnabled = attachmentsEnabled && !state.IsPicking;
        }
        setEnabled = enabled =>
        {
            attachmentsEnabled = enabled;
            UpdateEnabled();
        };

        async Task AddPathsAsync(IReadOnlyList<string> paths)
        {
            dropTrace.Write("cards.begin", $"requested={paths.Count} existing={state.Paths.Count}");
            foreach (var path in paths)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    dropTrace.Write("cards.abort", "reason=cancelled");
                    return;
                }
                if (state.Paths.Contains(path, StringComparer.OrdinalIgnoreCase))
                {
                    dropTrace.Write("cards.skip", "reason=duplicate");
                    continue;
                }

                var card = CreateAttachmentCard(path, out var remove, out var fileIcon);
                state.Paths.Add(path);
                removeButtons.Add(remove);
                cards.Children.Add(card);
                cards.Visibility = Visibility.Visible;
                dropTrace.Write("cards.added", $"total={state.Paths.Count} children={cards.Children.Count} visible={cards.Visibility}");
                remove.Click += (_, _) =>
                {
                    if (!remove.IsEnabled || cancellationToken.IsCancellationRequested)
                        return;
                    state.Paths.Remove(path);
                    state.ClipboardImages.Remove(path);
                    removeButtons.Remove(remove);
                    cards.Children.Remove(card);
                    cards.Visibility = state.Paths.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
                    refreshPrimary();
                };
                UpdateEnabled();
                try
                {
                    var icon = await ProcessIconResolver.GetFileTypeIconCopyAsync(Path.GetFileName(path), dispatcher).ConfigureAwait(true);
                    if (!cancellationToken.IsCancellationRequested && state.Paths.Contains(path) && icon is not null)
                        fileIcon.Content = new Image { Source = icon, Width = 12, Height = 12 };
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Feedback attachment icon failed: {ex}");
                }
            }
        }

        pasteImage = async data =>
        {
            if (!attachmentsEnabled || state.IsPicking || cancellationToken.IsCancellationRequested)
                return;
            state.IsPicking = true;
            UpdateEnabled();
            refreshPrimary();
            string? path = null;
            try
            {
                path = await state.ClipboardImages.SaveAsync(data, cancellationToken).ConfigureAwait(true);
                if (cancellationToken.IsCancellationRequested)
                    return;
                await AddPathsAsync([path]).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    showError(GlassSettingsResources.Get("Feedback_FailedTitle"),
                        GlassSettingsResources.Get("Feedback_ClipboardFailed"));
                    System.Diagnostics.Debug.WriteLine($"Feedback clipboard paste failed: {ex}");
                }
            }
            finally
            {
                if (path is not null && !state.Paths.Contains(path))
                    state.ClipboardImages.Remove(path);
                state.IsPicking = false;
                if (!cancellationToken.IsCancellationRequested)
                {
                    UpdateEnabled();
                    refreshPrimary();
                }
            }
        };

        async Task ImportFilesAsync(string route, Func<Task<IReadOnlyList<string>>> getPaths)
        {
            dropTrace.Write("import.begin", $"route={route} enabled={attachmentsEnabled} busy={state.IsPicking} cancelled={cancellationToken.IsCancellationRequested}");
            if (!attachmentsEnabled || state.IsPicking || cancellationToken.IsCancellationRequested)
            {
                dropTrace.Write("import.reject", $"route={route} reason=state");
                return;
            }
            state.IsPicking = true;
            UpdateEnabled();
            refreshPrimary();
            try
            {
                var paths = await getPaths().ConfigureAwait(true);
                dropTrace.Write("import.paths", $"route={route} count={paths.Count}");
                if (!cancellationToken.IsCancellationRequested)
                    await AddPathsAsync(paths).ConfigureAwait(true);
                dropTrace.Write("import.complete", $"route={route} total={state.Paths.Count}");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            { dropTrace.Write("import.cancelled", $"route={route}"); }
            catch (Exception ex)
            {
                dropTrace.Error($"import.error.{route}", ex);
                if (!cancellationToken.IsCancellationRequested)
                {
                    showError(GlassSettingsResources.Get("Feedback_FailedTitle"),
                        GlassSettingsResources.Get("Feedback_DropFailed"));
                    System.Diagnostics.Debug.WriteLine($"Feedback file drop failed: {ex}");
                }
            }
            finally
            {
                state.IsPicking = false;
                if (!cancellationToken.IsCancellationRequested)
                {
                    UpdateEnabled();
                    refreshPrimary();
                }
            }
        }
        dropFiles = data => ImportFilesAsync("WinUI", async () =>
        {
            dropTrace.Write("winui.storage.begin", "request=true");
            var items = await data.GetStorageItemsAsync();
            dropTrace.Write("winui.storage.result", $"items={items.Count}");
            var files = items.Where(item => item.IsOfType(StorageItemTypes.File)).ToArray();
            var paths = files.Select(file => file.Path).Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
            dropTrace.Write("winui.storage.paths", $"files={files.Length} localPaths={paths.Length} foldersOrOther={items.Count - files.Length}");
            if (files.Length > 0 && paths.Length == 0)
                throw new IOException("Dropped files have no local paths.");
            return paths;
        });
        dropPaths = paths => ImportFilesAsync("Shell", () => Task.FromResult(paths));
        addInitialPaths = AddPathsAsync;

        pick.Click += async (_, _) =>
        {
            if (state.IsPicking || !pick.IsEnabled || cancellationToken.IsCancellationRequested || getHost() is not { } host)
                return;

            state.IsPicking = true;
            UpdateEnabled();
            refreshPrimary();
            try
            {
                var paths = await PickAttachmentsAsync(dispatcher, host).ConfigureAwait(true);
                await AddPathsAsync(paths).ConfigureAwait(true);
            }
            finally
            {
                state.IsPicking = false;
                if (!cancellationToken.IsCancellationRequested)
                {
                    UpdateEnabled();
                    refreshPrimary();
                }
            }
        };

        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(CreateText(GlassSettingsResources.Get("Feedback_DumpHeader"), "BodyStrongTextBlockStyle"));
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        cards.VerticalAlignment = VerticalAlignment.Top;
        row.Children.Add(cards);
        pick.HorizontalAlignment = HorizontalAlignment.Right;
        pick.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(pick, 1);
        row.Children.Add(pick);
        panel.Children.Add(row);
        return panel;
    }

    private static Border CreateAttachmentCard(string path, out Button clearButton, out ContentControl iconHost)
    {
        var clear = new Button
        {
            Content = new FontIcon { Glyph = "\uE711", FontSize = 8 },
            Style = Application.Current.Resources["SubtleButtonStyle"] as Style,
            MinWidth = 0,
            MinHeight = 0,
            Width = 16,
            Height = 16,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };

        ToolTipService.SetToolTip(clear, GlassSettingsResources.Get("Feedback_DumpClear"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            clear, GlassSettingsResources.Get("Feedback_DumpClear"));

        var fileName = CreateText(Path.GetFileName(path), "CaptionTextBlockStyle");
        fileName.FontSize = 11;
        fileName.VerticalAlignment = VerticalAlignment.Center;
        fileName.TextTrimming = TextTrimming.CharacterEllipsis;
        fileName.TextWrapping = TextWrapping.NoWrap;
        var fileIcon = new ContentControl
        {
            Content = new FontIcon { Glyph = "\uE8A5", FontSize = 12 },
            Width = 12,
            Height = 12,
            VerticalAlignment = VerticalAlignment.Center,
            IsTabStop = false
        };
        var cardContent = new Grid { ColumnSpacing = 4 };
        cardContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        cardContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cardContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        cardContent.Children.Add(fileIcon);
        Grid.SetColumn(fileName, 1);
        cardContent.Children.Add(fileName);
        Grid.SetColumn(clear, 2);
        cardContent.Children.Add(clear);
        var card = new Border
        {
            Child = cardContent,
            Height = 20,
            Padding = new Thickness(4, 1, 2, 1),
            CornerRadius = new CornerRadius(3),
            Background = AppThemeVisualResolver.ResolveThemeBrush("SubtleFillColorSecondaryBrush"),
            BorderBrush = AppThemeVisualResolver.ResolveThemeBrush("ControlStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            MaxWidth = 360,
        };

        ToolTipService.SetToolTip(card, path);
        clearButton = clear;
        iconHost = fileIcon;
        return card;
    }

    /// <summary>
    /// Выбор вложения дочерним диалогом поверх формы обращения (штору держит форма —
    /// новый Push не нужен, иначе стопка шторы разрастётся).
    /// </summary>
    private static async Task<IReadOnlyList<string>> PickAttachmentsAsync(
        DispatcherQueue dispatcher,
        HostedDialogHostContext host)
    {
        var panel = new ExecutableFilePickerPanel(
            dispatcher,
            [
                new ExecutableFilePickerExtensionFilterItem
                {
                    DisplayName = GlassSettingsResources.Get("Attach_FilePickerAllFiles")
                },
                new ExecutableFilePickerExtensionFilterItem
                {
                    Extensions = [".dmp"],
                    DisplayName = GlassSettingsResources.Get("Feedback_DumpFilter")
                }
            ]) { AllowMultipleSelection = true };

        var spec = new HostedDialogSpec
        {
            Title = GlassSettingsResources.Get("Feedback_DumpPickTitle"),
            Body = panel,
            MinWidth = ExecutableFilePickerLayoutMetrics.CompactDialogMinWidth,
            MaxWidth = 900,
            MaxHeight = 560,
            BodyHandlesScroll = true,
            FooterDividerFullWidth = true,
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

            return result == HostedDialogResult.Primary ? panel.GetSelectedFilePaths() : [];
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

    private static TextBlock CreateAttachmentNotice() =>
        CreateFeedbackHint(string.Concat(GlassSettingsResources.Get("Feedback_DumpWarning"), ". ",
            GlassSettingsResources.Get("Feedback_AttachmentPrivacy")));

    private static TextBlock CreateFeedbackHint(string text)
    {
        var block = CreateText(text, "CaptionTextBlockStyle", secondary: true);
        block.FontSize = HintFontSize;
        return block;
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
