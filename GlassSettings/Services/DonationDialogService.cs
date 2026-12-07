using GlassSettings.Controls;
using GlassSettings.Strings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace GlassSettings.Services;

/// <summary>Показывает окно с QR-кодами способов поддержки проекта.</summary>
public static class DonationDialogService
{
    public static async Task ShowAsync(XamlRoot xamlRoot)
    {
        var content = new DonationQrTiles
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(8)
        };

        var dialog = new ContentDialog
        {
            Title = GlassSettingsResources.Get("Dialog_DonationTitle"),
            Content = content,
            CloseButtonText = GlassSettingsResources.Get("Dialog_Close"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = xamlRoot
        };

        _ = await dialog.ShowAsync();
    }
}
