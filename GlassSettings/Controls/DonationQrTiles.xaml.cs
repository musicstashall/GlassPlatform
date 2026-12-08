using GlassSettings.Services;
using GlassSettings.Strings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace GlassSettings.Controls;

public sealed partial class DonationQrTiles : UserControl
{
    private sealed record DonationMethod(string Key, string QrAsset, string? PaymentUrl = null);

    private static readonly DonationMethod[] Methods =
    [
        new("Sber", "donation-sber.png"),
        new("Ozon", "donation-ozon.png", GlassSupportLinks.DonateOzon),
        new("YouMoney", "donation-yoomoney.png", GlassSupportLinks.DonateYouMoney)
    ];

    private static int _lastSelectedIndex;
    private readonly Dictionary<DonationMethod, Task<BitmapImage?>> _qrLoads = [];
    private int _selectedIndex = -1;
    private bool _switchingMethod;

    public DonationQrTiles()
    {
        InitializeComponent();
        ApplyLocalizedStrings();
        MethodTabs.SelectedIndex = _lastSelectedIndex;
        SelectMethod(_lastSelectedIndex);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private static string Text(string suffix) => GlassSettingsResources.Get("Dialog_Donation" + suffix);

    private static string MethodName(DonationMethod method) => Text(method.Key == "Ozon" ? "OzonBank" : method.Key);

    private void ApplyLocalizedStrings()
    {
        ThanksText.Text = Text("Thanks");
        IntroText.Text = Text("Intro");
        HowToText.Text = Text("HowTo");
        HelpText.Text = Text("HelpText");
        DisclaimerText.Text = Text("Disclaimer");
        PurposeText.Text = Text("Purpose");
        MinimumText.Text = Text("Minimum");
        SberTab.Header = Text("Sber");
        OzonLabel.Text = Text("Ozon");
        SbpLabel.Text = Text("Sbp");
        YouMoneyTab.Header = Text("YouMoney");
        PaymentLink.Content = Text("PaymentLink");
        QrStatus.Text = Text("QrUnavailable");

        AutomationProperties.SetName(MethodTabs, Text("Methods"));
        AutomationProperties.SetName(OzonTab, $"{OzonLabel.Text}, {Text("SbpName")}");
        AutomationProperties.SetName(HelpButton, Text("HelpName"));
        AutomationProperties.SetName(PaymentLink, Text("PaymentLinkTip"));
        GlassSettingsToolTipService.SetToolTip(HelpButton, Text("HelpName"));
        GlassSettingsToolTipService.SetToolTip(OzonHeader, Text("SbpName"));
        GlassSettingsToolTipService.SetToolTip(PaymentLink, Text("PaymentLinkTip"));
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        MethodTabs.ApplyTemplate();
        if (FindStaticHeader(MethodTabs) is { } header)
            header.HorizontalAlignment = HorizontalAlignment.Center;

        MethodTabs.SelectedIndex = _selectedIndex;
        MethodTabs.SelectionChanged += MethodTabs_OnSelectionChanged;
        _ = LoadQrAsync(Methods[_selectedIndex]);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) =>
        MethodTabs.SelectionChanged -= MethodTabs_OnSelectionChanged;

    private static PivotHeaderPanel? FindStaticHeader(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is PivotHeaderPanel { Name: "StaticHeader" } header)
                return header;

            if (FindStaticHeader(child) is { } nested)
                return nested;
        }

        return null;
    }

    private void SelectMethod(int index)
    {
        _selectedIndex = index;
        var method = Methods[index];
        var name = MethodName(method);
        AutomationProperties.SetName(ScanQr, GlassSettingsResources.Format("Dialog_DonationQrName", name));
        var qrLinkTip = GlassSettingsResources.Format("Dialog_DonationQrLinkTip", name);
        AutomationProperties.SetName(QrLink, qrLinkTip);
        GlassSettingsToolTipService.SetToolTip(QrLink, method.PaymentUrl is null ? null : qrLinkTip);
        PaymentLink.Visibility = method.PaymentUrl is null ? Visibility.Collapsed : Visibility.Visible;
        InstructionText.Text = Text(method.Key + "Instruction");
        if (IsLoaded)
            _ = LoadQrAsync(method);
        else
            DisplayQr(method, image: null, isLoading: true);
    }

    private async Task LoadQrAsync(DonationMethod method)
    {
        if (!_qrLoads.TryGetValue(method, out var pending))
        {
            pending = DonationQrCache.LoadAsync(DispatcherQueue, GlassSupportLinks.Site + "assets/" + method.QrAsset);
            _qrLoads.Add(method, pending);
        }

        if (!pending.IsCompleted)
            DisplayQr(method, image: null, isLoading: true);

        BitmapImage? image;
        try
        {
            image = await pending.ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"GlassSettings donation QR load failed: {ex}");
            image = null;
        }

        if (IsLoaded && Methods[_selectedIndex] == method)
            DisplayQr(method, image, isLoading: false);
    }

    private void DisplayQr(DonationMethod method, BitmapImage? image, bool isLoading)
    {
        var isLink = method.PaymentUrl is not null;
        ScanQr.Source = isLink ? null : image;
        LinkedQr.Source = isLink ? image : null;
        ScanQr.Visibility = !isLink && image is not null ? Visibility.Visible : Visibility.Collapsed;
        QrLink.Visibility = isLink && image is not null ? Visibility.Visible : Visibility.Collapsed;
        QrProgress.IsActive = isLoading;
        QrProgress.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        var unavailable = !isLoading && image is null;
        QrStatus.Visibility = unavailable ? Visibility.Visible : Visibility.Collapsed;
        InstructionText.Text = unavailable
            ? GlassSettingsResources.Format("Dialog_DonationMethodUnavailable", MethodName(method))
            : Text(method.Key + "Instruction");
    }

    private async void MethodTabs_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var index = MethodTabs.SelectedIndex;
        if (!IsLoaded || index < 0)
            return;

        _lastSelectedIndex = index;
        HelpFlyout.Hide();
        if (_switchingMethod || index == _selectedIndex)
            return;

        _switchingMethod = true;
        try
        {
            while (IsLoaded)
            {
                var nextIndex = MethodTabs.SelectedIndex;
                if (nextIndex < 0 || nextIndex == _selectedIndex)
                    break;

                await PivotTabContentTransition.AnimateTabChangeAsync(MethodContent, _selectedIndex, nextIndex, () =>
                {
                    if (IsLoaded)
                        SelectMethod(nextIndex);
                }).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"GlassSettings donation tab transition failed: {ex}");
            if (IsLoaded && MethodTabs.SelectedIndex >= 0)
                SelectMethod(MethodTabs.SelectedIndex);
        }
        finally
        {
            _switchingMethod = false;
        }
    }

    private void OpenPayment_OnClick(object sender, RoutedEventArgs e)
    {
        if (!_switchingMethod && MethodTabs.SelectedIndex == _selectedIndex && Methods[_selectedIndex].PaymentUrl is { } url)
            GlassSupportLinks.Open(url);
    }
}
