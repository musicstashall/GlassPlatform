using GlassSettings.Controls;
using GlassSettings.Strings;

namespace GlassSettings.Services;

public static class DonationDialogService
{
    public static async Task ShowAsync()
    {
        var spec = new HostedDialogSpec
        {
            Title = GlassSettingsResources.Get("Dialog_DonationTitle"),
            Body = HostedDialogLayout.WrapBodyWithContentPadding(new DonationQrTiles()),
            Footer = HostedConfirmationDialogService.CreateFooter(
                GlassSettingsResources.Get("Dialog_Close"),
                primaryButtonWidth: 88),
            MinWidth = 360,
            MaxWidth = 510,
            FitHeightToContent = true
        };

        _ = await HostedDialogService.ShowAsync(spec).ConfigureAwait(true);
    }
}
