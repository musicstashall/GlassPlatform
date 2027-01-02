using GlassUIStudio.Services;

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
        _closeDialogOpen = true;
        StudioDialogResult result;
        try
        {
            var name = string.IsNullOrWhiteSpace(_projectFilePath)
                ? ProjectDisplayName()
                : Path.GetFileName(_projectFilePath);
            // Hosted-диалог студии: «Сохранить» — акцентная справа, «Отмена»,
            // левее — «Не сохранять» (третья кнопка).
            result = await ShowConfirmDialogAsync(
                T("Project_CloseDialogTitle"),
                F("Project_CloseDialogBody", name),
                T("Project_CloseDialogSave"),
                T("Project_CloseDialogCancel"),
                T("Project_CloseDialogDiscard"));
        }
        catch (Exception ex)
        {
            StudioLog.Warn("close dialog failed: " + ex.Message);
            result = StudioDialogResult.Dismissed;
        }
        finally
        {
            _closeDialogOpen = false;
        }
        switch (result)
        {
            case StudioDialogResult.Primary:
                // Сохранение может спросить путь; отмена там — отмена закрытия.
                if (!await SaveProjectAsync(askForPath: false))
                {
                    StudioLog.Info("close: save cancelled or failed, window stays open");
                    return;
                }
                StudioLog.Info("close: project saved");
                break;
            case StudioDialogResult.Tertiary:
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
