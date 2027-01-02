using GlassUIStudio.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace GlassUIStudio;

// Закрытие окна студии с изменённым проектом: вопрос «сохранить проект?»
// в диалоге с тремя исходами — сохранить (и закрыть), не сохранять (закрыть),
// отмена (окно остаётся). Изменённым проект считается, когда в черновике есть
// трасса, отличающаяся от baseline (ProjectIndex.HasUnsavedTraces — те же
// янтарные точки «несохранено» на узлах дерева).
public sealed partial class MainWindow
{
    // Решение принято (сохранено или отказались): повторный Closing
    // проходит без вопроса.
    private bool _closeDecided;
    private bool _closeDialogOpen;

    private bool ShouldAskToSaveBeforeClose()
    {
        if (_closeDecided || _closeDialogOpen)
            return false;
        if (_projectManifest is null || _draftViewIndex is not { } index)
            return false;
        try
        {
            return index.HasUnsavedTraces();
        }
        catch (Exception ex)
        {
            StudioLog.Warn("unsaved check on close failed: " + ex.Message);
            return false;
        }
    }

    private async Task AskToSaveAndCloseAsync()
    {
        if (Content?.XamlRoot is not { } xamlRoot)
        {
            _closeDecided = true;
            Close();
            return;
        }
        _closeDialogOpen = true;
        ContentDialogResult result;
        try
        {
            var name = string.IsNullOrWhiteSpace(_projectFilePath)
                ? ProjectDisplayName()
                : Path.GetFileName(_projectFilePath);
            var dialog = new ContentDialog
            {
                XamlRoot = xamlRoot,
                RequestedTheme = RootGrid.RequestedTheme,
                Title = T("Project_CloseDialogTitle"),
                Content = new TextBlock
                {
                    Text = F("Project_CloseDialogBody", name),
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = T("Project_CloseDialogSave"),
                SecondaryButtonText = T("Project_CloseDialogDiscard"),
                CloseButtonText = T("Project_CloseDialogCancel"),
                DefaultButton = ContentDialogButton.Primary,
            };
            result = await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            StudioLog.Warn("close dialog failed: " + ex.Message);
            result = ContentDialogResult.None;
        }
        finally
        {
            _closeDialogOpen = false;
        }
        switch (result)
        {
            case ContentDialogResult.Primary:
                // Сохранение может спросить путь; отмена там — отмена закрытия.
                if (!await SaveProjectAsync(askForPath: false))
                {
                    StudioLog.Info("close: save cancelled or failed, window stays open");
                    return;
                }
                StudioLog.Info("close: project saved");
                break;
            case ContentDialogResult.Secondary:
                StudioLog.Info("close: unsaved project changes discarded");
                break;
            default:
                StudioLog.Info("close cancelled by user");
                return;
        }
        _closeDecided = true;
        Close();
    }
}
