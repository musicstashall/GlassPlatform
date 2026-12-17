using System.Globalization;
using GlassSettings.Controls;
using GlassSettings.Core.Registry;
using GlassSettings.Services;
using GlassSettings.Strings;
using Microsoft.UI.Xaml;

namespace GlassSettings.Pages;

public sealed partial class SystemPage
{
    private bool _crashReportSuppress;
    private bool _crashReportWinDbgSubscribed;

    private void ApplyCrashReportStrings()
    {
        var symbolCacheDir = SymbolCacheService.GetCacheDirectory();
        CrashReportExpander.IconGlyph = "\uE9D9";
        CrashReportExpander.Title = GlassSettingsResources.Get("System_CrashReportTitle");
        CrashReportExpander.Description = GlassSettingsResources.Get("System_CrashReportDescription");
        CrashReportPanel.Description = GlassSettingsResources.Get("System_CrashReportPanelDescription");
        CrashReportPanel.SetDefaultActionState(showDefaultAction: false, disableDefaultButton: true);

        CrashReportPermissionsHeading.Text = GlassSettingsResources.Get("System_CrashReportPermissionsHeading");
        CrashReportAllowWinDbgCheck.Content = GlassSettingsResources.Get("System_CrashReportAllowWinDbg");
        CrashReportAllowSymbolsCheck.Content = string.Format(
            CultureInfo.CurrentCulture,
            GlassSettingsResources.Get("System_CrashReportAllowSymbols"),
            symbolCacheDir);
        CrashReportAutoGenerateCheck.Content = GlassSettingsResources.Get("System_CrashReportAutoGenerate");

        CrashReportContentHeading.Text = GlassSettingsResources.Get("System_CrashReportContentHeading");
        CrashReportIncludeSystemCheck.Content = GlassSettingsResources.Get("System_CrashReportIncludeSystem");
        CrashReportIncludeModulesCheck.Content = GlassSettingsResources.Get("System_CrashReportIncludeModules");
        CrashReportIncludeExtendedCheck.Content = GlassSettingsResources.Get("System_CrashReportIncludeExtended");
        CrashReportRedactPathsCheck.Content = GlassSettingsResources.Get("System_CrashReportRedactPaths");

        CrashReportWinDbgInstallButton.Content = GlassSettingsResources.Get("System_CrashReportWinDbgInstallAction");
        CrashReportWinDbgCancelButton.Content = GlassSettingsResources.Get("System_CrashReportWinDbgCancelAction");
        CrashReportClearSymbolsButton.Content = GlassSettingsResources.Get("System_CrashReportClearSymbols");
        CrashReportWinDbgNotice.ActionButtonText = GlassSettingsResources.Get("System_CrashReportWinDbgInstallAction");
        CrashReportWinDbgNotice.ActionRequested += (_, _) => _ = InstallCrashReportWinDbgAsync();
    }

    private void LoadCrashReportSettings()
    {
        var opts = GlassSettingsRegistry.ReadCrashReportOptions();
        _crashReportSuppress = true;
        try
        {
            CrashReportExpander.IsGateOn = opts.Enabled;
            if (!opts.Enabled)
                CrashReportExpander.IsExpanded = false;

            CrashReportAllowWinDbgCheck.IsChecked = opts.AllowWinDbgDownload;
            CrashReportAllowSymbolsCheck.IsChecked = opts.AllowSymbolDownload;
            CrashReportAutoGenerateCheck.IsChecked = opts.AutoGenerateOnCrash;
            CrashReportIncludeSystemCheck.IsChecked = opts.IncludeSystemInfo;
            CrashReportIncludeModulesCheck.IsChecked = opts.IncludeModules;
            CrashReportIncludeExtendedCheck.IsChecked = opts.IncludeExtendedContext;
            CrashReportRedactPathsCheck.IsChecked = opts.RedactUserPaths;
            WindowsNotificationsSwitch.IsOn = GlassSettingsRegistry.ReadWindowsNotificationsEnabled();
        }
        finally
        {
            _crashReportSuppress = false;
        }
    }

    private void WindowsNotificationsSwitch_OnToggled(object sender, RoutedEventArgs e)
    {
        if (_crashReportSuppress)
            return;

        var enabled = WindowsNotificationsSwitch.IsOn;
        GlassSettingsRegistry.WriteWindowsNotificationsEnabled(enabled);
        SettingsRecentSectionsService.RecordChangedPage(typeof(SystemPage));
        if (enabled)
            WindowsNotificationService.EnsureAumidRegistered();
    }

    private async Task RefreshCrashReportEnvironmentAsync()
    {
        if (!_crashReportWinDbgSubscribed)
        {
            _crashReportWinDbgSubscribed = true;
            CrashReportWinDbgState.Changed += OnCrashReportWinDbgChanged;
            GlassSettingsRegistry.CrashReportSettingsChanged += OnCrashReportWinDbgSettingsChanged;
        }
        RefreshCrashReportWinDbgUi();
        await CrashReportWinDbgState.RefreshAsync().ConfigureAwait(true);
        await RefreshSymbolCacheStatsUiAsync().ConfigureAwait(true);
    }

    private async Task RefreshSymbolCacheStatsUiAsync()
    {
        var cacheDir = SymbolCacheService.GetCacheDirectory();
        var stats = await SymbolCacheService.GetStatsAsync().ConfigureAwait(true);
        if (stats.FileCount > 0)
        {
            CrashReportSymbolsStatusText.Text = string.Format(
                CultureInfo.CurrentCulture,
                GlassSettingsResources.Get("System_CrashReportSymbolsStats"),
                cacheDir,
                stats.FileCount,
                CrashDumpCatalog.FormatSize(stats.TotalBytes));
            CrashReportClearSymbolsButton.Visibility = Visibility.Visible;
        }
        else
        {
            CrashReportSymbolsStatusText.Text = string.Format(
                CultureInfo.CurrentCulture,
                GlassSettingsResources.Get("System_CrashReportSymbolsEmpty"),
                cacheDir);
            CrashReportClearSymbolsButton.Visibility = Visibility.Collapsed;
        }
    }

    private void OnCrashReportWinDbgChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(RefreshCrashReportWinDbgUi);

    private void OnCrashReportWinDbgSettingsChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(RefreshCrashReportWinDbgUi);

    private void RefreshCrashReportWinDbgUi()
    {
        if (!IsLoaded)
            return;
        var info = CrashReportWinDbgState.Info;
        var progress = CrashReportWinDbgState.Progress;
        var installing = CrashReportWinDbgState.IsInstalling;
        var opts = GlassSettingsRegistry.ReadCrashReportOptions();
        if (info is null && !installing)
            return;

        if (opts.Enabled && opts.AllowWinDbgDownload && info?.IsInstalled != true)
            CrashReportWinDbgNotice.OpenImmediate(SettingsNoticeSeverity.Warning,
                GlassSettingsResources.Get("System_CrashReportWinDbgNotice"), false, true,
                GlassSettingsResources.Get("System_CrashReportWinDbgInstallAction"));
        else
            CrashReportWinDbgNotice.CloseImmediate();

        CrashReportWinDbgNotice.SetActionEnabled(!installing);
        if (installing && progress is { } p)
        {
            CrashReportWinDbgProgress.Visibility = Visibility.Visible;
            CrashReportWinDbgProgress.IsIndeterminate = p.Stage is WinDbgInstallStage.Checking or WinDbgInstallStage.FetchingManifest or WinDbgInstallStage.Verifying
                || (p.Stage == WinDbgInstallStage.Downloading && p.TotalBytes is null or <= 0);
            CrashReportWinDbgProgress.Value = p.Percent;
            CrashReportWinDbgCancelButton.Visibility = Visibility.Visible;
            CrashReportWinDbgInstallButton.Visibility = Visibility.Collapsed;
            CrashReportWinDbgStatusText.Text = FormatWinDbgProgress(p);
            return;
        }

        if (info is null)
            return;
        var error = CrashReportWinDbgState.Error;
        CrashReportWinDbgProgress.Visibility = Visibility.Collapsed;
        CrashReportWinDbgCancelButton.Visibility = Visibility.Collapsed;
        CrashReportWinDbgInstallButton.Visibility = Visibility.Visible;
        if (info.IsInstalled)
            CrashReportWinDbgInstallButton.IsEnabled = false;
        else
            CrashReportWinDbgInstallButton.IsEnabled = true;
        CrashReportWinDbgStatusText.Text = error is not null
            ? string.Format(CultureInfo.CurrentCulture, GlassSettingsResources.Get("System_CrashReportWinDbgFailed"), error)
            : info.IsInstalled
                ? string.Format(CultureInfo.CurrentCulture, GlassSettingsResources.Get("System_CrashReportWinDbgInstalled"), info.Version ?? "—")
                : GlassSettingsResources.Get("System_CrashReportWinDbgNotInstalled");
    }

    private static string FormatWinDbgProgress(WinDbgInstallProgress progress) => progress.Stage switch
    {
        WinDbgInstallStage.Checking => GlassSettingsResources.Get("System_CrashReportWinDbgFetching"),
        WinDbgInstallStage.FetchingManifest => GlassSettingsResources.Get("System_CrashReportWinDbgFetching"),
        WinDbgInstallStage.Downloading => string.Format(CultureInfo.CurrentCulture,
            GlassSettingsResources.Get("System_CrashReportWinDbgDownloading"), progress.Percent),
        WinDbgInstallStage.Verifying => GlassSettingsResources.Get("System_CrashReportWinDbgVerifying"),
        WinDbgInstallStage.Installing => GlassSettingsResources.Get("System_CrashReportWinDbgInstalling"),
        _ => GlassSettingsResources.Get("System_CrashReportWinDbgInstalling")
    };

    private async Task InstallCrashReportWinDbgAsync()
    {
        if (CrashReportWinDbgState.IsInstalling)
            return;
        await CrashReportWinDbgState.InstallAsync().ConfigureAwait(true);
        RefreshCrashReportWinDbgUi();
    }

    private void CrashReportWinDbgInstall_OnClick(object sender, RoutedEventArgs e) =>
        _ = InstallCrashReportWinDbgAsync();

    private void CrashReportWinDbgCancel_OnClick(object sender, RoutedEventArgs e) =>
        CrashReportWinDbgState.Cancel();

    private void CrashReportExpander_OnGateToggled(object? sender, RoutedEventArgs e)
    {
        if (_crashReportSuppress)
            return;

        var enabled = CrashReportExpander.IsGateOn;
        GlassSettingsRegistry.WriteCrashReportEnabled(enabled);
        if (enabled)
        {
            LoadCrashReportSettings();
            _ = RefreshCrashReportEnvironmentAsync();
        }
        else
            CancelPendingWinDbgInstall();
        RefreshCrashReportWinDbgUi();
        SettingsRecentSectionsService.RecordChangedPage(typeof(SystemPage));
    }

    private void CancelPendingWinDbgInstall() => CrashReportWinDbgState.Cancel();

    private void DetachCrashReportWinDbgState()
    {
        if (!_crashReportWinDbgSubscribed)
            return;
        CrashReportWinDbgState.Changed -= OnCrashReportWinDbgChanged;
        GlassSettingsRegistry.CrashReportSettingsChanged -= OnCrashReportWinDbgSettingsChanged;
        _crashReportWinDbgSubscribed = false;
    }

    private void CrashReportAllowWinDbg_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_crashReportSuppress)
            return;

        var allowed = CrashReportAllowWinDbgCheck.IsChecked == true;
        GlassSettingsRegistry.WriteCrashReportAllowWinDbgDownload(allowed);
        RefreshCrashReportWinDbgUi();
        SettingsRecentSectionsService.RecordChangedPage(typeof(SystemPage));
    }

    private async void CrashReportAllowSymbols_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_crashReportSuppress)
            return;

        var allowed = CrashReportAllowSymbolsCheck.IsChecked == true;
        GlassSettingsRegistry.WriteCrashReportAllowSymbolDownload(allowed);
        SettingsRecentSectionsService.RecordChangedPage(typeof(SystemPage));

        if (allowed)
            await Task.Run(SymbolCacheService.TryEnsureCacheDirectoryReady).ConfigureAwait(true);

        await RefreshSymbolCacheStatsUiAsync().ConfigureAwait(true);
    }

    private async void CrashReportClearSymbols_OnClick(object sender, RoutedEventArgs e)
    {
        CrashReportClearSymbolsButton.IsEnabled = false;
        try
        {
            await SymbolCacheService.ClearCacheAsync().ConfigureAwait(true);
            await RefreshSymbolCacheStatsUiAsync().ConfigureAwait(true);
        }
        finally
        {
            CrashReportClearSymbolsButton.IsEnabled = true;
        }
    }

    private void CrashReportOption_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_crashReportSuppress)
            return;

        GlassSettingsRegistry.WriteCrashReportAutoGenerate(CrashReportAutoGenerateCheck.IsChecked == true);
        GlassSettingsRegistry.WriteCrashReportIncludeSystemInfo(CrashReportIncludeSystemCheck.IsChecked == true);
        GlassSettingsRegistry.WriteCrashReportIncludeModules(CrashReportIncludeModulesCheck.IsChecked == true);
        GlassSettingsRegistry.WriteCrashReportIncludeExtendedContext(CrashReportIncludeExtendedCheck.IsChecked == true);
        GlassSettingsRegistry.WriteCrashReportRedactUserPaths(CrashReportRedactPathsCheck.IsChecked == true);
        SettingsRecentSectionsService.RecordChangedPage(typeof(SystemPage));
    }
}
