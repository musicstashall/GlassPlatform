using GlassSettings.Controls.Processes;
using GlassSettings.Core.Registry;
using GlassSettings.Strings;
using Microsoft.UI.Dispatching;

namespace GlassSettings.Services;

/// <summary>Hosted-диалог выбора файла/папки (TreeView + BreadcrumbBar, без IFileOpenDialog).</summary>
public static class ExecutableFilePickerDialogService
{
    private static readonly HashSet<string> SupportedExecutableExtensions =
        new(ExecutableFilePickerCatalog.SupportedExecutableExtensions, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> SupportedImageExtensions =
        new(ExecutableFilePickerCatalog.SupportedImageExtensions, StringComparer.OrdinalIgnoreCase);

    /// <summary>Attach-list: штора сразу; при выборе может остаться открытой.</summary>
    public static async Task<string?> PickAttachListAsync(
        DispatcherQueue dispatcherQueue,
        bool retainOverlayAfterSelection = false)
    {
        var retainOverlay = false;
        WindowBusyOverlayService.Push(showProgress: true);
        try
        {
            var picked = await PickExecutableAsync(dispatcherQueue).ConfigureAwait(true);
            retainOverlay = retainOverlayAfterSelection && picked is not null;
            return picked;
        }
        finally
        {
            if (!retainOverlay)
                WindowBusyOverlayService.Pop();
        }
    }

    /// <summary>Block-list: штора на время диалога.</summary>
    public static async Task<string?> PickBlockListAsync(DispatcherQueue dispatcherQueue)
    {
        WindowBusyOverlayService.Push(showProgress: true);
        try
        {
            return await PickExecutableAsync(dispatcherQueue).ConfigureAwait(true);
        }
        finally
        {
            WindowBusyOverlayService.Pop();
        }
    }

    /// <summary>Фон рабочего стола: полный путь к изображению (jpg/png/…).</summary>
    public static async Task<string?> PickImageAsync(DispatcherQueue dispatcherQueue)
    {
        WindowBusyOverlayService.Push(showProgress: true);
        try
        {
            while (true)
            {
                var panel = new ExecutableFilePickerPanel(
                    dispatcherQueue,
                    ExecutableFilePickerCatalog.GetImageExtensionFilters());

                try
                {
                    var result = await HostedDialogService.ShowAsync(
                        new HostedDialogSpec
                        {
                            Title = GlassSettingsResources.Get("Themes_Bg_FilePickerTitle"),
                            Body = panel,
                            MinWidth = ExecutableFilePickerLayoutMetrics.CompactDialogMinWidth,
                            MaxWidth = ExecutableFilePickerLayoutMetrics.DialogMaxWidth,
                            MaxHeight = ExecutableFilePickerLayoutMetrics.DialogMaxHeight,
                            ManageOverlay = false,
                            BodyHandlesScroll = true,
                            DeferPrimaryCloseToHost = true,
                            Footer = new HostedDialogFooterSpec
                            {
                                PrimaryButtonText = GlassSettingsResources.Get("Attach_FilePickerSelect"),
                                PrimaryButtonWidth = 108,
                                IsPrimaryEnabled = false
                            }
                        },
                        panel.AttachDialogContext).ConfigureAwait(true);

                    if (result != HostedDialogResult.Primary)
                        return null;

                    var path = panel.GetSelectedFilePath();
                    if (string.IsNullOrWhiteSpace(path))
                        return null;

                    if (!IsSupportedImagePath(path))
                    {
                        await ShowInvalidImageTypeDialogAsync().ConfigureAwait(true);
                        continue;
                    }

                    return path;
                }
                finally
                {
                    panel.PersistLastDirectory();
                }
            }
        }
        finally
        {
            WindowBusyOverlayService.Pop();
        }
    }

    /// <summary>Слайд-шоу: полный путь к папке альбома (только каталоги, без фильтров расширений).</summary>
    public static async Task<string?> PickFolderAsync(
        DispatcherQueue dispatcherQueue,
        string? initialDirectory = null)
    {
        WindowBusyOverlayService.Push(showProgress: true);
        try
        {
            var panel = new ExecutableFilePickerPanel(
                dispatcherQueue,
                foldersOnly: true,
                initialDirectory);

            var result = await HostedDialogService.ShowAsync(
                new HostedDialogSpec
                {
                    Title = GlassSettingsResources.Get("Themes_Bg_FolderPickerTitle"),
                    Body = panel,
                    MinWidth = ExecutableFilePickerLayoutMetrics.CompactDialogMinWidth,
                    MaxWidth = ExecutableFilePickerLayoutMetrics.DialogMaxWidth,
                    MaxHeight = ExecutableFilePickerLayoutMetrics.DialogMaxHeight,
                    ManageOverlay = false,
                    BodyHandlesScroll = true,
                    DeferPrimaryCloseToHost = true,
                    Footer = new HostedDialogFooterSpec
                    {
                        PrimaryButtonText = GlassSettingsResources.Get("Attach_FilePickerSelect"),
                        PrimaryButtonWidth = 108,
                        IsPrimaryEnabled = false
                    }
                },
                panel.AttachDialogContext).ConfigureAwait(true);

            if (result != HostedDialogResult.Primary)
                return null;

            var path = panel.GetSelectedFolderPath();
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        finally
        {
            WindowBusyOverlayService.Pop();
        }
    }

    /// <summary>Резервная копия: только .glassbackup, старт в «Документы» или в прошлом каталоге этого диалога.</summary>
    public static async Task<string?> PickBackupAsync(DispatcherQueue dispatcherQueue)
    {
        WindowBusyOverlayService.Push(showProgress: true);
        try
        {
            var initial = GlassSettingsRegistry.ReadBackupFilePickerLastPath();
            if (string.IsNullOrWhiteSpace(initial) || !ExecutableFilePickerCatalog.IsValidDirectory(initial))
                initial = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

            var panel = new ExecutableFilePickerPanel(
                dispatcherQueue,
                [
                    new ExecutableFilePickerExtensionFilterItem
                    {
                        Extension = SettingsRegistryBackupService.FileExtension,
                        DisplayName = GlassSettingsResources.Get("System_BackupFileFilter")
                    }
                ],
                initial);
            panel.UsePrivateDirectoryMemory();

            try
            {
                var result = await HostedDialogService.ShowAsync(
                    new HostedDialogSpec
                    {
                        Title = GlassSettingsResources.Get("System_BackupFilePickerTitle"),
                        Body = panel,
                        MinWidth = ExecutableFilePickerLayoutMetrics.CompactDialogMinWidth,
                        MaxWidth = ExecutableFilePickerLayoutMetrics.DialogMaxWidth,
                        MaxHeight = ExecutableFilePickerLayoutMetrics.DialogMaxHeight,
                        ManageOverlay = false,
                        BodyHandlesScroll = true,
                        DeferPrimaryCloseToHost = true,
                        Footer = new HostedDialogFooterSpec
                        {
                            PrimaryButtonText = GlassSettingsResources.Get("Attach_FilePickerSelect"),
                            PrimaryButtonWidth = 108,
                            IsPrimaryEnabled = false
                        }
                    },
                    panel.AttachDialogContext).ConfigureAwait(true);

                if (result != HostedDialogResult.Primary)
                    return null;

                var path = panel.GetSelectedFilePath();
                if (string.IsNullOrWhiteSpace(path)
                    || !path.EndsWith(SettingsRegistryBackupService.FileExtension, StringComparison.OrdinalIgnoreCase))
                    return null;
                return path;
            }
            finally
            {
                var directory = panel.CurrentDirectory;
                if (!string.IsNullOrWhiteSpace(directory))
                    GlassSettingsRegistry.WriteBackupFilePickerLastPath(directory);
            }
        }
        finally
        {
            WindowBusyOverlayService.Pop();
        }
    }

    /// <summary>Hosted save dialog. Its last folder is independent from all open/folder modes.</summary>
    public static async Task<string?> PickSavePathAsync(
        HostedDialogHostContext parent,
        DispatcherQueue dispatcherQueue,
        string defaultFullPath,
        string? overwriteExemptPath = null)
    {
        var preferredPath = defaultFullPath;
        var preferSelectedDirectory = false;
        while (true)
        {
            var defaultDir = Path.GetDirectoryName(preferredPath);
            if (!string.IsNullOrWhiteSpace(defaultDir))
            {
                try { Directory.CreateDirectory(defaultDir); } catch { }
            }
            var stored = GlassSettingsRegistry.ReadSaveFilePickerLastPath();
            var initial = preferSelectedDirectory || (!string.IsNullOrWhiteSpace(overwriteExemptPath) && File.Exists(overwriteExemptPath))
                ? defaultDir
                : !string.IsNullOrWhiteSpace(stored) && ExecutableFilePickerCatalog.IsValidDirectory(stored)
                    ? stored : defaultDir;
            var panel = new ExecutableFilePickerPanel(dispatcherQueue,
                new[]
                {
                    new ExecutableFilePickerExtensionFilterItem
                    {
                        Extension = ".txt", DisplayName = GlassSettingsResources.Get("CrashReportDialog_SaveFilterText")
                    },
                    new ExecutableFilePickerExtensionFilterItem
                    {
                        Extensions = null, DisplayName = GlassSettingsResources.Get("CrashReportDialog_SaveFilterAll")
                    },
                }, initial, Path.GetFileName(preferredPath));
            var result = await parent.ShowChildDialogAsync(new HostedDialogSpec
            {
                Title = GlassSettingsResources.Get("CrashReportDialog_SaveTitle"),
                Body = panel,
                MinWidth = ExecutableFilePickerLayoutMetrics.CompactDialogMinWidth,
                MaxWidth = ExecutableFilePickerLayoutMetrics.DialogMaxWidth,
                MaxHeight = ExecutableFilePickerLayoutMetrics.DialogMaxHeight,
                ManageOverlay = false,
                BodyHandlesScroll = true,
                FooterDividerFullWidth = true,
                FooterDividerTopMargin = 0,
                Footer = new HostedDialogFooterSpec
                {
                    PrimaryButtonText = GlassSettingsResources.Get("CrashReportDialog_SaveConfirm"),
                    SecondaryButtonText = GlassSettingsResources.Get("Dialog_Cancel"),
                    PrimaryButtonWidth = 112, SecondaryButtonWidth = 112, IsPrimaryEnabled = false,
                },
                DeferPrimaryCloseToHost = true,
            }, panel.AttachDialogContext).ConfigureAwait(true);
            if (result != HostedDialogResult.Primary || panel.GetSaveFilePath() is not { } selected)
                return null;
            if (File.Exists(selected) && !string.Equals(selected, overwriteExemptPath, StringComparison.OrdinalIgnoreCase))
            {
                var overwrite = await parent.ShowChildDialogAsync(new HostedDialogSpec
                {
                    Title = GlassSettingsResources.Get("FilePicker_SaveOverwriteTitle"),
                    Body = HostedDialogLayout.WrapBodyWithContentPadding(HostedConfirmationDialogService.CreateBody(
                        GlassSettingsResources.Format("FilePicker_SaveOverwriteBody", Path.GetFileName(selected)))),
                    Footer = HostedConfirmationDialogService.CreateCancelConfirmFooter(
                        GlassSettingsResources.Get("FilePicker_SaveOverwriteConfirm")),
                    MinWidth = 420, MaxWidth = 480, ManageOverlay = false,
                }).ConfigureAwait(true);
                if (overwrite != HostedDialogResult.Primary)
                {
                    preferredPath = selected;
                    preferSelectedDirectory = true;
                    continue;
                }
            }
            return selected;
        }
    }

    private static async Task<string?> PickExecutableAsync(DispatcherQueue dispatcherQueue)
    {
        while (true)
        {
            var panel = new ExecutableFilePickerPanel(dispatcherQueue);

            try
            {
                var result = await HostedDialogService.ShowAsync(
                    new HostedDialogSpec
                    {
                        Title = GlassSettingsResources.Get("Attach_FilePickerTitle"),
                        Body = panel,
                        MinWidth = ExecutableFilePickerLayoutMetrics.CompactDialogMinWidth,
                        MaxWidth = ExecutableFilePickerLayoutMetrics.DialogMaxWidth,
                        MaxHeight = ExecutableFilePickerLayoutMetrics.DialogMaxHeight,
                        ManageOverlay = false,
                        BodyHandlesScroll = true,
                        DeferPrimaryCloseToHost = true,
                        Footer = new HostedDialogFooterSpec
                        {
                            PrimaryButtonText = GlassSettingsResources.Get("Attach_FilePickerSelect"),
                            PrimaryButtonWidth = 108,
                            IsPrimaryEnabled = false
                        }
                    },
                    panel.AttachDialogContext).ConfigureAwait(true);

                if (result != HostedDialogResult.Primary)
                    return null;

                var path = panel.GetSelectedFilePath();
                if (string.IsNullOrWhiteSpace(path))
                    return null;

                if (!IsSupportedExecutablePath(path))
                {
                    await ShowInvalidFileTypeDialogAsync().ConfigureAwait(true);
                    continue;
                }

                var exeName = AttachListRegistry.NormalizeExeName(Path.GetFileName(path));
                await Task.Run(() => ProcessIconResolver.RegisterKnownExecutablePath(path)).ConfigureAwait(true);
                await ProcessIconResolver.PreloadExeAssetsAsync(exeName).ConfigureAwait(true);
                return exeName;
            }
            finally
            {
                panel.PersistLastDirectory();
            }
        }
    }

    private static bool IsSupportedExecutablePath(string path)
    {
        var extension = Path.GetExtension(path);
        return SupportedExecutableExtensions.Contains(extension);
    }

    private static bool IsSupportedImagePath(string path)
    {
        var extension = Path.GetExtension(path);
        return SupportedImageExtensions.Contains(extension);
    }

    private static Task ShowInvalidFileTypeDialogAsync() =>
        HostedConfirmationDialogService.ConfirmAsync(new HostedConfirmationSpec
        {
            Title = GlassSettingsResources.Get("Attach_FilePickerInvalidTypeTitle"),
            Body = HostedConfirmationDialogService.CreateBody(
                GlassSettingsResources.Get("Attach_FilePickerInvalidTypeBody")),
            Footer = HostedConfirmationDialogService.CreateFooter(
                GlassSettingsResources.Get("Dialog_Understood"),
                primaryButtonWidth: 108),
            ManageOverlay = false,
            MinWidth = 420,
            MaxWidth = 480
        });

    private static Task ShowInvalidImageTypeDialogAsync() =>
        HostedConfirmationDialogService.ConfirmAsync(new HostedConfirmationSpec
        {
            Title = GlassSettingsResources.Get("Themes_Bg_FilePickerInvalidTypeTitle"),
            Body = HostedConfirmationDialogService.CreateBody(
                GlassSettingsResources.Get("Themes_Bg_FilePickerInvalidTypeBody")),
            Footer = HostedConfirmationDialogService.CreateFooter(
                GlassSettingsResources.Get("Dialog_Understood"),
                primaryButtonWidth: 108),
            ManageOverlay = false,
            MinWidth = 420,
            MaxWidth = 480
        });
}
