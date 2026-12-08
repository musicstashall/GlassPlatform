using Microsoft.Win32;

namespace GlassSettings.Services;

/// <summary>Снимок пользовательских настроек видимости Проводника для одного обхода каталога.</summary>
internal readonly record struct ExecutableFilePickerVisibility(bool ShowHidden, bool ShowSystem)
{
    private const string AdvancedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";

    public FileAttributes AttributesToSkip =>
        (ShowHidden ? (FileAttributes)0 : FileAttributes.Hidden)
        | (ShowSystem ? (FileAttributes)0 : FileAttributes.System);

    public bool IsVisible(FileAttributes attributes) => (attributes & AttributesToSkip) == 0;

    // Только чтение: настройки показа не являются разрешениями доступа к файлам.
    // При ошибке/отсутствии значений используем безопасные стандартные значения Windows.
    public static ExecutableFilePickerVisibility Read()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AdvancedKey);
            return new ExecutableFilePickerVisibility(
                key?.GetValue("Hidden") is int hidden && hidden == 1,
                key?.GetValue("ShowSuperHidden") is int system && system == 1);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            System.Diagnostics.Debug.WriteLine($"File picker visibility settings unavailable: {ex}");
            return new ExecutableFilePickerVisibility(false, false);
        }
    }
}
