using System.Security.AccessControl;
using System.Security.Principal;

namespace GlassSettings.Services;

public readonly record struct SymbolCacheStats(int FileCount, long TotalBytes);

/// <summary>
/// Общесистемный кэш отладочных символов Microsoft в корне системного диска (<c>%SystemDrive%\Symbols</c>,
/// обычно <c>C:\Symbols</c>), разделяемый между всеми пользователями и инструментами (WinDbg / DbgHelp).
/// </summary>
public static class SymbolCacheService
{
    public const string MicrosoftSymbolServerUrl = "https://msdl.microsoft.com/download/symbols";

    /// <summary>Путь общесистемного кэша символов: <c>%SystemDrive%\Symbols</c>.</summary>
    public static string GetCacheDirectory()
    {
        var root = Path.GetPathRoot(Environment.SystemDirectory);
        if (string.IsNullOrWhiteSpace(root))
            root = @"C:\";
        return Path.Combine(root, "Symbols");
    }

    /// <summary>
    /// Строит строку <c>_NT_SYMBOL_PATH</c> с учётом разрешения на загрузку символов из сети.
    /// </summary>
    public static string BuildSymbolPath(bool allowRemoteSymbols)
    {
        var cacheDir = GetCacheDirectory();
        if (allowRemoteSymbols)
        {
            TryEnsureCacheDirectoryReady();
            return $"srv*{cacheDir}*{MicrosoftSymbolServerUrl}";
        }

        return Directory.Exists(cacheDir)
            ? $"cache*{cacheDir}"
            : string.Empty;
    }

    /// <summary>Проверяет, что имя PDB является плоским безопасным именем файла.</summary>
    public static bool IsSafePdbFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 128)
            return false;
        if (!fileName.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
            return false;
        if (fileName.Contains("..", StringComparison.Ordinal)
            || fileName.IndexOfAny(['\\', '/', ':']) >= 0)
            return false;
        return fileName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }

    /// <summary>Проверяет канонический идентификатор SymSrv (<c>32 hex GUID + 1..8 hex Age</c>).</summary>
    public static bool IsValidPdbId(string? pdbId)
    {
        if (string.IsNullOrWhiteSpace(pdbId) || pdbId.Length is < 33 or > 40)
            return false;
        foreach (var ch in pdbId)
        {
            if (ch is not ((>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F')))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Возвращает стандартный путь SymSrv в общесистемном кэше:
    /// <c>%SystemDrive%\Symbols\&lt;PdbFileName&gt;\&lt;PdbId&gt;\&lt;PdbFileName&gt;</c>.
    /// </summary>
    public static string? TryGetCachedPdbPath(string? pdbFileName, string? pdbId)
    {
        if (!IsSafePdbFileName(pdbFileName) || !IsValidPdbId(pdbId))
            return null;

        var cacheRoot = Path.GetFullPath(GetCacheDirectory());
        var normalizedId = pdbId!.ToUpperInvariant();
        var candidate = Path.GetFullPath(Path.Combine(cacheRoot, pdbFileName!, normalizedId, pdbFileName!));
        var rootWithSep = cacheRoot.EndsWith(Path.DirectorySeparatorChar)
            ? cacheRoot
            : cacheRoot + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            return null;
        return candidate;
    }

    /// <summary>
    /// Создаёт <c>%SystemDrive%\Symbols</c> и задаёт безопасный общемашинный DACL
    /// (SYSTEM и Administrators — полный доступ, Users — чтение и выполнение).
    /// </summary>
    public static bool TryEnsureCacheDirectoryReady()
    {
        try
        {
            var dir = GetCacheDirectory();
            var info = Directory.CreateDirectory(dir);
            ApplyMachineWideAcl(info);
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"SymbolCacheService.TryEnsureCacheDirectoryReady failed: {ex.Message}");
            return Directory.Exists(GetCacheDirectory());
        }
    }

    public static Task<SymbolCacheStats> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var dir = GetCacheDirectory();
            if (!Directory.Exists(dir))
                return new SymbolCacheStats(0, 0);

            var count = 0;
            long bytes = 0;
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };

            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*", opts))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        bytes += new FileInfo(file).Length;
                        count++;
                    }
                    catch
                    {
                        // Пропускаем занятые/недоступные файлы.
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }

            return new SymbolCacheStats(count, bytes);
        }, cancellationToken);
    }

    public static Task<bool> ClearCacheAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var dir = GetCacheDirectory();
            if (!Directory.Exists(dir))
                return true;

            var allDeleted = true;
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var attrs = File.GetAttributes(entry);
                        if ((attrs & FileAttributes.ReparsePoint) != 0)
                            continue;
                        if ((attrs & FileAttributes.Directory) != 0)
                            Directory.Delete(entry, recursive: true);
                        else
                            File.Delete(entry);
                    }
                    catch
                    {
                        allDeleted = false;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }

            return allDeleted;
        }, cancellationToken);
    }

    private static void ApplyMachineWideAcl(DirectoryInfo dirInfo)
    {
        try
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

            security.AddAccessRule(new FileSystemAccessRule(
                systemSid,
                FileSystemRights.FullControl,
                inheritance,
                PropagationFlags.None,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                adminsSid,
                FileSystemRights.FullControl,
                inheritance,
                PropagationFlags.None,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                usersSid,
                FileSystemRights.ReadAndExecute,
                inheritance,
                PropagationFlags.None,
                AccessControlType.Allow));

            dirInfo.SetAccessControl(security);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"SymbolCacheService.ApplyMachineWideAcl skipped: {ex.Message}");
        }
    }
}
