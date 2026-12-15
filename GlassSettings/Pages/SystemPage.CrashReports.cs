using System.Globalization;
using GlassSettings.Core.Registry;
using GlassSettings.Services;
using GlassSettings.Strings;
using Microsoft.UI.Xaml;

namespace GlassSettings.Pages;

public sealed partial class SystemPage
{
    private bool _crashReportSuppress;
    private bool _winDbgInstalling;
    private WinDbgInstallInfo? _lastWinDbgInfo;
    private CancellationTokenSource? _winDbgInstallCts;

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
        }
        finally
        {
            _crashReportSuppress = false;
        }
    }

    private async Task RefreshCrashReportEnvironmentAsync()
    {
        var winDbg = await Task.Run(WinDbgInstallerService.DetectInstalled).ConfigureAwait(true);
        _lastWinDbgInfo = winDbg;
        if (!_winDbgInstalling)
            UpdateWinDbgStatusUi(winDbg, errorMessage: null);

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

    private void UpdateWinDbgStatusUi(WinDbgInstallInfo info, string? errorMessage)
    {
        CrashReportWinDbgProgress.Visibility = Visibility.Collapsed;
        CrashReportWinDbgCancelButton.Visibility = Visibility.Collapsed;
        CrashReportAllowWinDbgCheck.IsEnabled = true;

        if (info.IsInstalled)
        {
            CrashReportWinDbgStatusText.Text = string.Format(
                CultureInfo.CurrentCulture,
                GlassSettingsResources.Get("System_CrashReportWinDbgInstalled"),
                info.Version ?? "WinDbg");
            CrashReportWinDbgInstallButton.Visibility = Visibility.Collapsed;
            return;
        }

        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            CrashReportWinDbgStatusText.Text = string.Format(
                CultureInfo.CurrentCulture,
                GlassSettingsResources.Get("System_CrashReportWinDbgFailed"),
                errorMessage);
        }
        else
        {
            CrashReportWinDbgStatusText.Text = GlassSettingsResources.Get("System_CrashReportWinDbgNotInstalled");
        }

        CrashReportWinDbgInstallButton.Visibility = CrashReportAllowWinDbgCheck.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void CrashReportExpander_OnGateToggled(object? sender, RoutedEventArgs e)
    {
        if (_crashReportSuppress)
            return;

        var enabled = CrashReportExpander.IsGateOn;
        GlassSettingsRegistry.WriteCrashReportEnabled(enabled);
        SettingsRecentSectionsService.RecordChangedPage(typeof(SystemPage));

        if (enabled)
            _ = RefreshCrashReportEnvironmentAsync();
        else
            CancelPendingWinDbgInstall();
    }

    private async void CrashReportAllowWinDbg_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_crashReportSuppress)
            return;

        var allowed = CrashReportAllowWinDbgCheck.IsChecked == true;
        GlassSettingsRegistry.WriteCrashReportAllowWinDbgDownload(allowed);
        SettingsRecentSectionsService.RecordChangedPage(typeof(SystemPage));

        if (!allowed)
        {
            CancelPendingWinDbgInstall();
            if (_lastWinDbgInfo is not null)
                UpdateWinDbgStatusUi(_lastWinDbgInfo, errorMessage: null);
            return;
        }

        var detected = await Task.Run(WinDbgInstallerService.DetectInstalled).ConfigureAwait(true);
        _lastWinDbgInfo = detected;
        if (detected.IsInstalled)
        {
            UpdateWinDbgStatusUi(detected, errorMessage: null);
            return;
        }

        // По требованию пользователя: при включении галки сразу скачиваем и устанавливаем WinDbg.
        await StartWinDbgInstallAsync().ConfigureAwait(true);
    }

    private async void CrashReportWinDbgInstall_OnClick(object sender, RoutedEventArgs e)
    {
        if (_winDbgInstalling)
            return;
        await StartWinDbgInstallAsync().ConfigureAwait(true);
    }

    private void CrashReportWinDbgCancel_OnClick(object sender, RoutedEventArgs e) =>
        CancelPendingWinDbgInstall();

    private async Task StartWinDbgInstallAsync()
    {
        if (_winDbgInstalling)
            return;

        _winDbgInstalling = true;
        _winDbgInstallCts?.Dispose();
        _winDbgInstallCts = new CancellationTokenSource();
        var ct = _winDbgInstallCts.Token;

        CrashReportAllowWinDbgCheck.IsEnabled = false;
        CrashReportWinDbgInstallButton.Visibility = Visibility.Collapsed;
        CrashReportWinDbgCancelButton.Visibility = Visibility.Visible;
        CrashReportWinDbgProgress.IsIndeterminate = true;
        CrashReportWinDbgProgress.Value = 0;
        CrashReportWinDbgProgress.Visibility = Visibility.Visible;
        CrashReportWinDbgStatusText.Text = GlassSettingsResources.Get("System_CrashReportWinDbgFetching");

        var progress = new Progress<WinDbgInstallProgress>(p =>
        {
            if (!_winDbgInstalling)
                return;

            switch (p.Stage)
            {
                case WinDbgInstallStage.Checking:
                case WinDbgInstallStage.FetchingManifest:
                    CrashReportWinDbgProgress.IsIndeterminate = true;
                    CrashReportWinDbgStatusText.Text = GlassSettingsResources.Get("System_CrashReportWinDbgFetching");
                    break;
                case WinDbgInstallStage.Downloading:
                    CrashReportWinDbgProgress.IsIndeterminate = p.TotalBytes is null or <= 0;
                    CrashReportWinDbgProgress.Value = p.Percent;
                    CrashReportWinDbgStatusText.Text = string.Format(
                        CultureInfo.CurrentCulture,
                        GlassSettingsResources.Get("System_CrashReportWinDbgDownloading"),
                        p.Percent);
                    break;
                case WinDbgInstallStage.Verifying:
                    CrashReportWinDbgProgress.IsIndeterminate = true;
                    CrashReportWinDbgStatusText.Text = GlassSettingsResources.Get("System_CrashReportWinDbgVerifying");
                    break;
                case WinDbgInstallStage.Installing:
                    CrashReportWinDbgProgress.IsIndeterminate = false;
                    CrashReportWinDbgProgress.Value = p.Percent;
                    CrashReportWinDbgStatusText.Text = GlassSettingsResources.Get("System_CrashReportWinDbgInstalling");
                    break;
            }
        });

        try
        {
            var result = await WinDbgInstallerService.InstallAsync(progress, ct).ConfigureAwait(true);
            _lastWinDbgInfo = result.Info;
            UpdateWinDbgStatusUi(result.Info, result.Succeeded || result.Cancelled ? null : result.ErrorMessage);
        }
        finally
        {
            _winDbgInstalling = false;
        }
    }

    private void CancelPendingWinDbgInstall()
    {
        try { _winDbgInstallCts?.Cancel(); } catch { }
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
