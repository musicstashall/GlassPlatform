using GlassUIStudio.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace GlassUIStudio;

/// <summary>Исход hosted-диалога подтверждения студии.</summary>
internal enum StudioDialogResult
{
    /// <summary>Крестик, клик по шторе, Escape или кнопка «Отмена».</summary>
    Dismissed,
    Primary,
    Secondary,
    Tertiary,
}

// Hosted-диалог подтверждения по образцу GlassSettings
// (HostedConfirmationDialogService): штора во всё окно с той же заливкой, что у
// остальных шторок студии (ApplyBusyOverlayFills: Acrylic chrome / dim), и
// центрированная панель — шапка с крестиком, текст, разделитель, полоса кнопок.
// ContentDialog не используется (anti-pattern GlassSettings-hosted-dialog.md).
// Кнопки: primary — акцентная справа; secondary — слева от неё (обычно
// «Отмена»); tertiary — необязательная третья, ещё левее («Не сохранять»).
public sealed partial class MainWindow
{
    private TaskCompletionSource<StudioDialogResult>? _confirmDialogTcs;

    private Task<StudioDialogResult> ShowConfirmDialogAsync(
        string title, string body, string primaryText, string secondaryText, string? tertiaryText = null)
    {
        // Второй диалог поверх первого не показываем: первый получает отказ.
        _confirmDialogTcs?.TrySetResult(StudioDialogResult.Dismissed);
        var tcs = new TaskCompletionSource<StudioDialogResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _confirmDialogTcs = tcs;
        ConfirmDialogTitleText.Text = title;
        ConfirmDialogBodyText.Text = body;
        ConfirmDialogPrimaryButton.Content = primaryText;
        ConfirmDialogSecondaryButton.Content = secondaryText;
        ConfirmDialogTertiaryButton.Content = tertiaryText ?? "";
        ConfirmDialogTertiaryButton.Visibility = string.IsNullOrEmpty(tertiaryText)
            ? Visibility.Collapsed : Visibility.Visible;
        ConfirmDialogHost.Visibility = Visibility.Visible;
        ConfirmDialogPrimaryButton.Focus(FocusState.Programmatic);
        return tcs.Task;
    }

    private void CloseConfirmDialog(StudioDialogResult result)
    {
        if (ConfirmDialogHost.Visibility != Visibility.Visible)
            return;
        ConfirmDialogHost.Visibility = Visibility.Collapsed;
        var tcs = _confirmDialogTcs;
        _confirmDialogTcs = null;
        tcs?.TrySetResult(result);
    }

    private bool IsConfirmDialogOpen => ConfirmDialogHost.Visibility == Visibility.Visible;

    private void ConfirmDialogClose_Click(object sender, RoutedEventArgs e) => CloseConfirmDialog(StudioDialogResult.Dismissed);
    private void ConfirmDialogPrimary_Click(object sender, RoutedEventArgs e) => CloseConfirmDialog(StudioDialogResult.Primary);
    private void ConfirmDialogSecondary_Click(object sender, RoutedEventArgs e) => CloseConfirmDialog(StudioDialogResult.Secondary);
    private void ConfirmDialogTertiary_Click(object sender, RoutedEventArgs e) => CloseConfirmDialog(StudioDialogResult.Tertiary);

    // Клик по шторе — отказ; клик по панели сюда не доходит (панель выше шторы).
    private void ConfirmScrim_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, ConfirmDialogScrim))
            CloseConfirmDialog(StudioDialogResult.Dismissed);
    }
}
