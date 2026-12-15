namespace GlassSettings.Controls;

/// <summary>Модель плитки коллекции изображений стилизации, поддерживающая удаление.</summary>
public interface IThemeImageTileModel
{
    event EventHandler? DeleteRequested;

    void RequestDelete();
}
