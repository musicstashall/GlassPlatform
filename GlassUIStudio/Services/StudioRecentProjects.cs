using Microsoft.Win32;

namespace GlassUIStudio.Services;

// Последние проекты студии: до десяти путей в реестре студии (HKCU, REG_MULTI_SZ),
// свежие первыми. Список — только подсказка: файл могли переименовать или
// удалить, поэтому путь проверяется перед открытием, а пропавший забывается.
public static class StudioRecentProjects
{
    public const int MaxCount = 10;

    public static IReadOnlyList<string> Load()
    {
        var paths = new List<string>(MaxCount);
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StudioRegistry.SubKey, writable: false);
            if (key?.GetValue(StudioRegistry.RecentProjectsValue) is string[] stored)
            {
                foreach (var raw in stored)
                {
                    var path = Normalize(raw);
                    if (path.Length == 0 || paths.Contains(path, StringComparer.OrdinalIgnoreCase))
                        continue;
                    paths.Add(path);
                    if (paths.Count == MaxCount)
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
        {
            StudioLog.Warn("recent projects load failed: " + ex.Message);
        }
        return paths;
    }

    // Свежий проект — в начало; повторное сохранение тот же путь не дублирует.
    public static void Remember(string path)
    {
        var normalized = Normalize(path);
        if (normalized.Length == 0)
            return;
        var paths = Load().ToList();
        paths.RemoveAll(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase));
        paths.Insert(0, normalized);
        if (paths.Count > MaxCount)
            paths.RemoveRange(MaxCount, paths.Count - MaxCount);
        Save(paths);
    }

    // Пропавший файл убираем из списка, чтобы меню не врало.
    public static void Forget(string path)
    {
        var normalized = Normalize(path);
        if (normalized.Length == 0)
            return;
        var paths = Load().Where(p => !string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase)).ToList();
        Save(paths);
    }

    private static void Save(IReadOnlyList<string> paths)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(StudioRegistry.SubKey, writable: true);
            if (key is null)
                return;
            if (paths.Count == 0)
                key.DeleteValue(StudioRegistry.RecentProjectsValue, throwOnMissingValue: false);
            else
                key.SetValue(StudioRegistry.RecentProjectsValue, paths.ToArray(), RegistryValueKind.MultiString);
            StudioLog.Info($"recent projects: {paths.Count} stored");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                                   ex is IOException)
        {
            StudioLog.Warn("recent projects save failed: " + ex.Message);
        }
    }

    private static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";
        try
        {
            return Path.GetFullPath(path.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
        {
            return "";
        }
    }
}
