using Microsoft.Win32;

namespace GlassSettings.Services;

/// <summary>Снимок пользовательских настроек видимости Проводника для одного обхода каталога.</summary>
internal readonly record struct ExecutableFilePickerVisibility(bool ShowHidden, bool ShowSystem)
{
    private const string AdvancedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";

    public bool IsVisible(FileAttributes attributes)
    {
        var hidden = (attributes & FileAttributes.Hidden) != 0;
        var system = (attributes & FileAttributes.System) != 0;
        // Защищённый скрытый объект — Hidden + System, а не любой System.
        // System без Hidden не должен исчезать при включённой защите системных файлов.
        return (!hidden || ShowHidden) && (!hidden || !system || ShowSystem);
    }

    /// <summary>
    /// Поиск с проверкой видимости ДО спуска в подпапку. AttributesToSkip не умеет
    /// отбирать сочетание Hidden+System: маска System ошибочно исключала обычные папки.
    /// </summary>
    public IEnumerable<string> EnumeratePaths(
        string root, bool foldersOnly, bool recursive, CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = 0
        };
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IEnumerator<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(pending.Pop()).EnumerateFileSystemInfos("*", options).GetEnumerator();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                continue;
            }

            using (entries)
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        if (!entries.MoveNext())
                            break;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        // Сохраняем уже найденные результаты при ошибке обхода каталога.
                        break;
                    }

                    var entry = entries.Current;
                    FileAttributes attributes;
                    try
                    {
                        attributes = entry.Attributes;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        // Один исчезнувший/недоступный объект не обрывает чтение остальных.
                        continue;
                    }
                    if (!IsVisible(attributes))
                        continue;
                    var isFolder = (attributes & FileAttributes.Directory) != 0;
                    // Junction/symlink можно показать, но не обходить рекурсивно (циклы/выход из дерева).
                    if (recursive && isFolder && (attributes & FileAttributes.ReparsePoint) == 0)
                        pending.Push(entry.FullName);
                    if (isFolder == foldersOnly)
                        yield return entry.FullName;
                }
            }
        }
    }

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
