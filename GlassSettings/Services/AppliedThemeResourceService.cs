using GlassSettings.Core.Platform;
using GlassSettings.Core.Registry;

namespace GlassSettings.Services;

/// <summary>
/// Публикация рабочих копий выбранных ресурсов OpenGlass в DWM-читаемый каталог
/// <c>%PROGRAMDATA%\OpenGlass\Presets\Resources\&lt;SID&gt;\</c> (защищённая DACL с чтением для <c>S-1-5-90-0</c>),
/// очистка рабочих копий при выключении тумблера (с проверкой параллельной ветки HKCU/HKLM)
/// и восстановление рабочих копий при <see cref="SettingsSession.Revert"/> / закрытии без сохранения.
/// Пользовательский кэш в <c>%LOCALAPPDATA%\GlassPlatform\Cache\Resources\</c> при выключении тумблера не удаляется.
/// </summary>
public static class AppliedThemeResourceService
{
    private sealed record StagedFileBackup(string DestPath, byte[] Bytes);

    private static readonly object RevertGate = new();
    private static readonly List<StagedFileBackup> StagedFileBackups = [];
    private static ReflectionRenderState.RevertSnapshot? _stagedReflectionState;

    /// <summary>True, если путь расположен внутри пользовательского кэша онлайн-ресурсов.</summary>
    public static bool IsUnderOnlineCache(string? path) =>
        IsPathUnderRoot(path, PlatformPaths.OnlineResourcesCacheDirectory);

    /// <summary>True, если путь расположен внутри рабочего каталога <c>%PROGRAMDATA%\OpenGlass\Presets\Resources\&lt;SID&gt;</c>.</summary>
    public static bool IsUnderCurrentUserAppliedRoot(string? path)
    {
        try { return IsPathUnderRoot(path, PlatformPaths.AppliedResourcesDirectory); }
        catch { return false; }
    }

    /// <summary>
    /// Публикует ресурс для DWM: файлы из <c>%LOCALAPPDATA%</c> копируются в защищённый каталог
    /// <c>%PROGRAMDATA%\OpenGlass\Presets\Resources\&lt;SID&gt;\&lt;Collection&gt;\</c> (для атласа — вместе с <c>.layout</c>),
    /// чтобы процесс <c>dwm.exe</c> (<c>S-1-5-90-0</c>) мог их прочитать.
    /// Внешние пользовательские пути вне <c>%LOCALAPPDATA%\GlassPlatform\Cache\Resources</c> возвращаются как есть.
    /// </summary>
    public static string PublishForDwm(ThemeResourceCollection collection, string sourcePath, DwmRegistryHive targetHive)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);

        if (!ThemeResourcePolicy.IsOpenGlassAvailable())
            return sourcePath;

        var fullSource = Path.GetFullPath(sourcePath);
        if (!IsUnderOnlineCache(fullSource))
            return fullSource;

        var appliedDir = EnsureCollectionAppliedDirectory(collection);
        var fileName = Path.GetFileName(fullSource);
        if (string.IsNullOrWhiteSpace(fileName))
            throw new IOException("Invalid resource file name.");

        var destPath = Path.Combine(appliedDir, fileName);
        CopyFileAtomic(fullSource, destPath);

        string? destLayoutPath = null;
        if (collection == ThemeResourceCollection.AtlasTheme)
        {
            var sourceLayout = ResolveLayoutSidecar(fullSource);
            if (sourceLayout is not null)
            {
                destLayoutPath = destPath + ".layout";
                CopyFileAtomic(sourceLayout, destLayoutPath);
            }
        }

        PruneUnusedAppliedFiles(collection, appliedDir, targetHive, keepPrimary: destPath, keepSidecar: destLayoutPath);
        return destPath;
    }

    /// <summary>
    /// Преобразует путь из реестра DWM обратно в путь элемента кэша для подсветки выбранной плитки в UI.
    /// </summary>
    public static string? ResolveSourceForDisplay(ThemeResourceCollection collection, string? appliedPath)
    {
        if (string.IsNullOrWhiteSpace(appliedPath))
            return appliedPath;

        try
        {
            var full = Path.GetFullPath(appliedPath);
            if (!IsUnderCurrentUserAppliedRoot(full))
                return full;

            var fileName = Path.GetFileName(full);
            if (string.IsNullOrWhiteSpace(fileName))
                return full;

            var cacheDir = ThemeResourcePolicy.GetCacheDirectory(collection);
            var candidate = Path.Combine(cacheDir, fileName);
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);

            // Для GlassReflection растровые файлы могут лежать в корне или подпапках.
            if (collection == ThemeResourceCollection.GlassReflection)
            {
                foreach (var sub in new[] { "Textured", "Pattern" })
                {
                    var nested = Path.Combine(cacheDir, sub, fileName);
                    if (File.Exists(nested))
                        return Path.GetFullPath(nested);
                }
            }

            return full;
        }
        catch
        {
            return appliedPath;
        }
    }

    /// <summary>
    /// Удаляет рабочие файлы коллекции из <c>%PROGRAMDATA%</c> при выключении тумблера.
    /// Если параллельная ветка (HKCU/HKLM) всё ещё использует эту коллекцию — рабочие файлы сохраняются.
    /// Кэш в <c>%LOCALAPPDATA%</c> не затрагивается. Для <see cref="SettingsSession.Revert"/>
    /// удалённые файлы и <see cref="ReflectionRenderState"/> резервируются в памяти до <see cref="DiscardRevertBackups"/>.
    /// </summary>
    public static void CleanupWorkingFilesOnToggleOff(ThemeResourceCollection collection, DwmRegistryHive toggledHive)
    {
        if (!ThemeResourcePolicy.IsOpenGlassAvailable())
            return;

        // Проверяем противоположную ветку: если она активна, рабочие файлы ещё нужны DWM.
        var opposite = DwmRegistryStore.Opposite(toggledHive);
        if (ThemeResourcePolicy.IsCollectionEnabledInHive(collection, opposite))
            return;

        try
        {
            var appliedDir = ThemeResourcePolicy.GetAppliedDirectory(collection);
            DeleteDirectoryFilesWithBackup(appliedDir);

            if (collection == ThemeResourceCollection.GlassReflection)
            {
                // Удаляем рендер-полотна %PROGRAMDATA%\OpenGlass\Presets\Textured\<SID>\ и сбрасываем ReflectionRenderState.
                var texturedDir = PlatformPaths.ReflectionAppliedDirectory;
                lock (RevertGate)
                {
                    _stagedReflectionState ??= ReflectionRenderState.CaptureRevertSnapshot();
                }

                DeleteDirectoryFilesWithBackup(texturedDir);
                ReflectionRenderState.ClearAllProfiles();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("AppliedThemeResourceService: cleanup on toggle OFF failed for {0}: {1}",
                collection, ex.Message);
        }
    }

    /// <summary>
    /// Восстанавливает удалённые в текущей сессии рабочие копии в <c>%PROGRAMDATA%</c> и <see cref="ReflectionRenderState"/>
    /// после отката реестра (<see cref="SettingsSession.Revert"/> / <see cref="SettingsSession.RevertSnapshotOnly"/>).
    /// </summary>
    public static void RestoreForActiveRegistryAfterRevert()
    {
        if (!ThemeResourcePolicy.IsOpenGlassAvailable())
            return;

        try
        {
            List<StagedFileBackup> backups;
            ReflectionRenderState.RevertSnapshot? reflectionState;
            lock (RevertGate)
            {
                backups = [.. StagedFileBackups];
                reflectionState = _stagedReflectionState;
                StagedFileBackups.Clear();
                _stagedReflectionState = null;
            }

            // 1. Восстанавливаем все файлы из in-memory бэкапа, на которые ссылается откаченный реестр DWM.
            var activePaths = CollectActiveDwmResourcePaths();

            foreach (var backup in backups)
            {
                var needed = activePaths.Contains(backup.DestPath)
                    || (backup.DestPath.EndsWith(".layout", StringComparison.OrdinalIgnoreCase)
                        && activePaths.Contains(backup.DestPath[..^".layout".Length]));
                if (!needed)
                    continue;

                EnsureParentSecurityForRestore(backup.DestPath);
                WriteBytesAtomic(backup.DestPath, backup.Bytes);
            }

            // 2. Если в реестре есть путь под AppliedResourcesDirectory, которого всё ещё нет на диске —
            //    перекопируем из %LOCALAPPDATA%\GlassPlatform\Cache\Resources\.
            foreach (var path in activePaths)
            {
                if (!IsUnderCurrentUserAppliedRoot(path) || File.Exists(path))
                    continue;

                TryRestoreFromOnlineCache(path);
            }

            // 3. Восстанавливаем ReflectionRenderState, если отражение снова указывает на опубликованное полотно.
            if (reflectionState is not null
                && activePaths.Any(ReflectionCanvasPath.IsCurrentUserCanvas))
            {
                ReflectionRenderState.RestoreFromRevertSnapshot(reflectionState);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("AppliedThemeResourceService: restore after revert failed: {0}", ex.Message);
        }
    }

    /// <summary>Освобождает in-memory бэкапы после сохранения изменений (<c>ApplyCommit</c>).</summary>
    public static void DiscardRevertBackups()
    {
        lock (RevertGate)
        {
            StagedFileBackups.Clear();
            _stagedReflectionState = null;
        }
    }

    private static string EnsureCollectionAppliedDirectory(ThemeResourceCollection collection)
    {
        var userSid = PlatformPaths.CurrentUserSid;
        var root = PlatformPaths.AppliedResourcesRootDirectory;
        Directory.CreateDirectory(root);
        ReflectionCanvasPath.EnsureNoReparsePoints(root);

        var userDir = PlatformPaths.GetAppliedResourcesDirectory(userSid);
        ReflectionCanvasDirectorySecurity.EnsurePrivateDirectory(userDir, userSid);

        var collectionDir = Path.Combine(userDir, ThemeResourcePolicy.GetFolderName(collection));
        Directory.CreateDirectory(collectionDir);
        ReflectionCanvasPath.EnsureNoReparsePoints(collectionDir);
        return collectionDir;
    }

    private static void EnsureParentSecurityForRestore(string destPath)
    {
        var userSid = PlatformPaths.CurrentUserSid;
        if (ReflectionCanvasPath.IsCurrentUserCanvas(destPath))
        {
            Directory.CreateDirectory(PlatformPaths.ReflectionAppliedRootDirectory);
            ReflectionCanvasDirectorySecurity.EnsurePrivateDirectory(PlatformPaths.ReflectionAppliedDirectory, userSid);
            return;
        }

        if (IsUnderCurrentUserAppliedRoot(destPath))
        {
            Directory.CreateDirectory(PlatformPaths.AppliedResourcesRootDirectory);
            ReflectionCanvasDirectorySecurity.EnsurePrivateDirectory(PlatformPaths.AppliedResourcesDirectory, userSid);
            var parent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
                ReflectionCanvasPath.EnsureNoReparsePoints(parent);
            }
        }
    }

    private static void TryRestoreFromOnlineCache(string appliedPath)
    {
        foreach (var collection in ThemeResourcePolicy.AllCollections)
        {
            var appliedDir = ThemeResourcePolicy.GetAppliedDirectory(collection);
            if (!IsPathUnderRoot(appliedPath, appliedDir))
                continue;

            var fileName = Path.GetFileName(appliedPath);
            if (string.IsNullOrWhiteSpace(fileName))
                return;

            var cacheSource = Path.Combine(ThemeResourcePolicy.GetCacheDirectory(collection), fileName);
            if (!File.Exists(cacheSource))
                return;

            EnsureCollectionAppliedDirectory(collection);
            CopyFileAtomic(cacheSource, appliedPath);

            if (collection == ThemeResourceCollection.AtlasTheme)
            {
                var layout = ResolveLayoutSidecar(cacheSource);
                if (layout is not null)
                    CopyFileAtomic(layout, appliedPath + ".layout");
            }

            return;
        }
    }

    private static void DeleteDirectoryFilesWithBackup(string directory)
    {
        if (!Directory.Exists(directory))
            return;

        ReflectionCanvasPath.EnsureNoReparsePoints(directory);
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var full = Path.GetFullPath(file);
                if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                    continue;

                var info = new FileInfo(full);
                if (info.Length is > 0 and <= 32L * 1024 * 1024)
                {
                    var bytes = File.ReadAllBytes(full);
                    lock (RevertGate)
                    {
                        StagedFileBackups.RemoveAll(b => string.Equals(b.DestPath, full, StringComparison.OrdinalIgnoreCase));
                        StagedFileBackups.Add(new StagedFileBackup(full, bytes));
                    }
                }

                File.Delete(full);
                ReflectionImageCache.Invalidate(full);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("AppliedThemeResourceService: failed to remove {0}: {1}", file, ex.Message);
            }
        }
    }

    private static void PruneUnusedAppliedFiles(
        ThemeResourceCollection collection,
        string appliedDir,
        DwmRegistryHive targetHive,
        string keepPrimary,
        string? keepSidecar)
    {
        try
        {
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(keepPrimary) };
            if (!string.IsNullOrWhiteSpace(keepSidecar))
                keep.Add(Path.GetFullPath(keepSidecar));

            // Сохраняем файл, если на него ссылается противоположная ветка реестра.
            var opposite = DwmRegistryStore.Opposite(targetHive);
            var regKey = collection switch
            {
                ThemeResourceCollection.AtlasTheme => ThemeResourcePolicy.AtlasRegistryKey,
                ThemeResourceCollection.ThemeMaterial => ThemeResourcePolicy.MaterialRegistryKey,
                ThemeResourceCollection.GlassReflection => ThemeResourcePolicy.ReflectionRegistryKey,
                _ => null
            };
            if (regKey is not null && DwmRegistryStore.ReadString(opposite, regKey) is { Length: > 0 } oppositePath)
            {
                try
                {
                    var fullOpposite = Path.GetFullPath(oppositePath.Trim().Trim('"'));
                    keep.Add(fullOpposite);
                    if (collection == ThemeResourceCollection.AtlasTheme)
                        keep.Add(fullOpposite + ".layout");
                }
                catch { }
            }

            foreach (var file in Directory.EnumerateFiles(appliedDir, "*", SearchOption.TopDirectoryOnly))
            {
                var full = Path.GetFullPath(file);
                if (keep.Contains(full))
                    continue;
                try
                {
                    File.Delete(full);
                    ReflectionImageCache.Invalidate(full);
                }
                catch { }
            }
        }
        catch { }
    }

    private static HashSet<string> CollectActiveDwmResourcePaths()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var hive in new[] { DwmRegistryHive.Hkcu, DwmRegistryHive.Hklm })
        {
            foreach (var key in new[]
                     {
                         ThemeResourcePolicy.AtlasRegistryKey,
                         ThemeResourcePolicy.LegacyAtlasRegistryKey,
                         ThemeResourcePolicy.MaterialRegistryKey,
                         ThemeResourcePolicy.ReflectionRegistryKey
                     })
            {
                var raw = DwmRegistryStore.ReadString(hive, key)?.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(raw) || !Path.IsPathFullyQualified(raw))
                    continue;
                try { paths.Add(Path.GetFullPath(raw)); }
                catch { }
            }
        }

        return paths;
    }

    private static string? ResolveLayoutSidecar(string atlasPath)
    {
        var lower = atlasPath + ".layout";
        if (File.Exists(lower))
            return lower;
        var upper = atlasPath + ".Layout";
        return File.Exists(upper) ? upper : null;
    }

    private static void CopyFileAtomic(string sourcePath, string destPath)
    {
        var bytes = File.ReadAllBytes(sourcePath);
        WriteBytesAtomic(destPath, bytes);
    }

    private static void WriteBytesAtomic(string destPath, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(destPath)
            ?? throw new IOException("Applied resource path has no parent directory.");
        var tempPath = Path.Combine(dir, $".pub-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(tempPath, bytes);
            ReflectionCanvasPath.EnsureNoReparsePoints(destPath);
            File.Move(tempPath, destPath, overwrite: true);
            ReflectionImageCache.Invalidate(destPath);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch { }
        }
    }

    private static bool IsPathUnderRoot(string? path, string rootPath)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return false;

        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetFullPath(rootPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(root + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
