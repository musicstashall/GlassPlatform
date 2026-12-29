using Microsoft.UI.Xaml;

namespace GlassUIStudio.Services;

// Строка плоского вида трассы: неизменяемая, без дерева и без INotifyPropertyChanged.
// Создаётся на рабочем потоке или при приходе батча кольца и добавляется в
// ObservableCollection без пересборки уже показанных строк. Raw — та же запись,
// из которой карточка вызова строит параметры, поэтому выбор в плоском списке
// и выбор в дереве ведут в один и тот же путь UpdateTraceUiState.
public sealed record TraceFlatRow(
    string NumberText,
    string TimeText,
    string Caller,
    string ApiText,
    string ThreadText,
    Visibility StripeVisibility,
    TraceRawEntry Raw);
