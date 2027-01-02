using GlassUIStudio.Services;

namespace GlassUIStudio;

// Удаление трассы крестиком вкладки потока в режиме проекта: подтверждение
// диалогом, затем трасса выбранного узла и текущего пути удаляется из проекта
// (DeleteStoredTrace), а дерево приводится в соответствие — счётчик трасс на
// узле и пункты меню шеврона перестраиваются из индекса черновика
// (QueueDraftMarksRefresh внутри DeleteStoredTrace). Вне проекта или без
// сохранённой трассы закрытие вкладки, как раньше, убирает только поток с экрана.
public sealed partial class MainWindow
{
    private bool _traceDeleteDialogOpen;

    // Сохранённая в проекте трасса, которую показывает карточка: узел выбран,
    // проект открыт, в оверлее есть трасса текущего режима (черновик или baseline).
    private WindowNode? StoredTraceNodeOnScreen()
    {
        if (_projectManifest is null || _selectedNode is not { } node || node.MapId.Length == 0)
            return null;
        var index = _draftViewIndex;
        if (index is null || !index.CanDeleteTrace(node.MapId, (int)_traceStimulusMode))
            return null;
        return node;
    }

    // true — трасса проекта удалена (или удаление отменено): вызывающий
    // ничего больше не делает. false — трассы проекта на экране нет, поток
    // закрывается обычным путём.
    private async Task<bool> TryDeleteStoredTraceFromTabAsync()
    {
        if (StoredTraceNodeOnScreen() is not { } node)
            return false;
        if (_traceDeleteDialogOpen)
            return true;
        var mode = _traceStimulusMode;
        var confirmed = await ConfirmTraceDeleteAsync(mode, node.ClassName);
        if (!confirmed)
        {
            StudioLog.Info($"trace delete cancelled: mode={mode} node={node.ClassName}");
            return true;
        }
        // Узел и режим могли смениться, пока диалог был открыт: удаляем
        // ровно то, о чём спрашивали.
        DeleteStoredTrace(node, (int)mode);
        return true;
    }

    // Hosted-диалог студии (MainWindow.ConfirmDialog): штора + панель, как в
    // GlassSettings; «Удалить» — акцентная справа, «Отмена» — слева от неё.
    private async Task<bool> ConfirmTraceDeleteAsync(TraceStimulusMode mode, string className)
    {
        _traceDeleteDialogOpen = true;
        try
        {
            var result = await ShowConfirmDialogAsync(
                T("Trace_DeleteDialogTitle"),
                F("Trace_DeleteDialogBody", mode.ToString(), className),
                T("Trace_DeleteDialogConfirm"),
                T("Trace_DeleteDialogCancel"));
            return result == StudioDialogResult.Primary;
        }
        finally
        {
            _traceDeleteDialogOpen = false;
        }
    }
}
