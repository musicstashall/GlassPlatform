namespace GlassUIStudio;

/// <summary>
/// ВРЕМЕННАЯ ДИАГНОСТИКА краша MeasureOverride (E_FAIL внутри содержимого
/// ThreadTabHost). Поставьте true у нужного переключателя, пересоберите
/// студию и повторите тест: по тому, исчезнет краш или нет, станет ясно,
/// какой элемент виновен. После локализации этот файл и его использование
/// в ThreadTabHost.xaml.cs УДАЛИТЬ.
/// </summary>
internal static class DiagMeasureToggles
{
    /// true — скрыть заголовки потоков (ItemsRepeater вверху хоста).
    public const bool HideHeaders = false;

    /// true — скрыть панель с деревьями потоков (HostPanel целиком).
    public const bool HideHost = false;

    /// true — скрыть дерево трассы внутри шаблона потока.
    public const bool HideTree = false;

    /// true — скрыть шапку колонок внутри шаблона потока.
    public const bool HideTreeHeader = false;

    /// true — заменить шаблон потока пустым (Grid без содержимого):
    /// изоляция самого шаблона от презентера/панели хоста.
    public const bool HideTemplate = false;

    /// true — пошаговая диагностика измерения внутри хоста: при E_FAIL
    /// перемеряет детей по одному и пишет в журнал, какой элемент отказывает.
    public const bool ProbeMeasure = false;
}
