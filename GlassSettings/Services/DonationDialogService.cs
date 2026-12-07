using GlassSettings.Controls;
using GlassSettings.Strings;
using Microsoft.UI.Xaml;

namespace GlassSettings.Services;

/// <summary>Hosted-диалог QR-кодов способов поддержки проекта.</summary>
public static class DonationDialogService
{
    public static async Task ShowAsync()
    {
        var content = new DonationQrTiles
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(8)
        };
        var spec = new HostedDialogSpec
        {
            Title = GlassSettingsResources.Get("Dialog_DonationTitle"),
            Body = HostedDialogLayout.WrapBodyWithContentPadding(content),
            Footer = HostedConfirmationDialogService.CreateFooter(
                GlassSettingsResources.Get("Dialog_Close"),
                primaryButtonWidth: 88),
            MinWidth = 500,
            MaxWidth = 560,
            MaxHeight = 360
        };

        _ = await HostedDialogService.ShowAsync(spec).ConfigureAwait(true);
    }
}
