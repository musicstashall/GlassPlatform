using GlassSettings.Controls;
using GlassSettings.Strings;
using Microsoft.UI.Xaml;

namespace GlassSettings.Services;

/// <summary>Диалог настроек самого приложения GlassSettings.</summary>
public static class AppSettingsDialogService
{
    private static AppSettingsPanel? _activePanel;
    private static bool _isShowing;

    public static async Task ShowAsync(XamlRoot xamlRoot)
    {
        _ = xamlRoot;

        if (_isShowing)
        {
            GlassSettingsDiagnosticLog.Write("Dialog", "app-settings-dialog: duplicate ignored");
            return;
        }

        _isShowing = true;
        try
        {
            var panel = new AppSettingsPanel();
            _activePanel = panel;
            GlassSettingsDiagnosticLog.Write("Theme", "app-settings-dialog: opening");
            _ = await HostedDialogService.ShowAsync(new HostedDialogSpec
            {
                Title = GlassSettingsResources.Get("Dialog_AppSettingsTitle"),
                Body = HostedDialogLayout.WrapBodyWithContentPadding(panel),
                MinWidth = 580,
                MaxWidth = 660
            });
        }
        finally
        {
            GlassSettingsDiagnosticLog.Write("Theme", "app-settings-dialog: closed");
            _activePanel = null;
            _isShowing = false;
        }
    }

    internal static void ApplyToActiveDialog()
    {
        if (_activePanel is null)
            return;

        GlassSettingsDiagnosticLog.Write("Theme", "app-settings-dialog: apply-active-theme");
        App.ShellWindow?.ApplyHostedDialogTheme();
    }

    internal static void RefreshActiveDialog()
    {
        if (_activePanel is null)
            return;

        App.ShellWindow?.RefreshHostedDialogTitle(GlassSettingsResources.Get("Dialog_AppSettingsTitle"));
        _activePanel.RefreshLocalizedContent();
        App.ShellWindow?.ApplyHostedDialogTheme();
    }

    internal static string DescribeActiveThemeState() =>
        _activePanel?.DescribeThemeDiagnostics() ?? "settingsPanel=closed";
}
