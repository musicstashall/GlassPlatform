namespace GlassSettings.Controls;

/// <summary>Модель плитки коллекции изображений стилизации (удаление и групповое скачивание).</summary>
public interface IThemeImageTileModel
{
    event EventHandler? DeleteRequested;
    event EventHandler? DownloadAllRequested;

    void RequestDelete();
    void RequestDownloadAll();
}
