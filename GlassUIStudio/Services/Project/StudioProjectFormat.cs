using System.IO.Compression;
using System.Text;

namespace GlassUIStudio.Services.Project;

// Раскладка .glassproj (zip), формат v2 — карта окон вместо каталогов-классов:
//   project.json                  — манифест (ProjectManifest)
//   tree.json                     — карта окон цели (TreeSnapshot: id/parentId)
//   traces/<id>.<m>.trace         — трассы узлов (m = default|hover|scroll|select|custom)
//   patches/<id>.glasspatch       — конструкции патчей процесса
// Имена трасс произвольны относительно классов окон: привязка — через Id карты.
// Неизвестные записи сохраняются как есть и переживают round-trip
// (форвард-совместимость). Сохранение атомарно: временный файл рядом
// с целевым + перемещение.
public static class StudioProjectFormat
{
    public const string Extension = ".glassproj";
    public const string FormatName = "GlassStudio.Project";
    public const string TreeFormatName = "GlassStudio.Tree";
    public const int Version = 2;

    private const string ManifestEntry = "project.json";
    private const string TreeEntry = "tree.json";
    private const string TracesPrefix = "traces/";
    private const string PatchesPrefix = "patches/";

    // Защита от злонамеренных/битых архивов.
    public const int MaxEntries = 100_000;
    public const long MaxEntryBytes = 512L * 1024 * 1024;
    public const long MaxTotalBytes = 2L * 1024 * 1024 * 1024;
    public const int MaxJsonBytes = 64 * 1024 * 1024;

    public static string TraceFileName(int captureMode) => captureMode switch
    {
        0 => "default.trace",
        1 => "hover.trace",
        2 => "scroll.trace",
        3 => "select.trace",
        4 => "custom.trace",
        _ => throw new ArgumentOutOfRangeException(nameof(captureMode)),
    };

    public static bool TryParseTraceFileName(string fileName, out int captureMode)
    {
        captureMode = -1;
        return fileName.ToLowerInvariant() switch
        {
            "default.trace" => SetMode(0, out captureMode),
            "hover.trace" => SetMode(1, out captureMode),
            "scroll.trace" => SetMode(2, out captureMode),
            "select.trace" => SetMode(3, out captureMode),
            "custom.trace" => SetMode(4, out captureMode),
            _ => false,
        };
    }

    private static bool SetMode(int mode, out int captureMode)
    {
        captureMode = mode;
        return true;
    }

    // Имя записи трассы: плоское, привязка к окну — через Id карты.
    public static string TraceEntryName(string windowId, int captureMode) =>
        TracesPrefix + windowId.Trim('/') + "." + TraceFileName(captureMode);

    // Разбор плоского имени: "w0042.default.trace" -> (id, mode).
    // Каталоги внутри traces/ запрещены (v1 с вложенностью не читается).
    public static bool TryParseTraceEntryName(string entryName, out string windowId, out int captureMode)
    {
        windowId = "";
        captureMode = -1;
        if (!entryName.StartsWith(TracesPrefix, StringComparison.Ordinal))
            return false;
        var fileName = entryName[TracesPrefix.Length..];
        if (fileName.Contains('/') || !fileName.EndsWith(".trace", StringComparison.Ordinal))
            return false;
        var stem = fileName[..^".trace".Length];
        var dot = stem.LastIndexOf('.');
        if (dot <= 0)
            return false;
        if (!TryParseTraceFileName(stem[(dot + 1)..] + ".trace", out captureMode))
            return false;
        windowId = stem[..dot];
        return IsWindowId(windowId);
    }

    // Id карты: непустой, без разделителей и спецсимволов zip-slip.
    public static bool IsWindowId(string id)
    {
        if (id.Length == 0 || id.Length > 64)
            return false;
        foreach (var c in id)
        {
            if (!(char.IsLetterOrDigit(c) || c == '_' || c == '-'))
                return false;
        }
        return true;
    }

    public static bool TrySave(string filePath, ProjectBundle bundle, out string error)
    {
        error = "";
        if (!ValidateBundle(bundle, out error))
            return false;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
            Directory.CreateDirectory(dir!);
            var temp = filePath + ".write." + Environment.ProcessId + "." + Environment.TickCount64;
            try
            {
                using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
                {
                    WriteText(zip, ManifestEntry, StudioProjectJson.SerializeManifest(bundle.Manifest),
                        CompressionLevel.Optimal);
                    WriteText(zip, TreeEntry, StudioProjectJson.SerializeTree(bundle.Tree),
                        CompressionLevel.Optimal);
                    foreach (var (name, data) in bundle.Traces.OrderBy(t => t.EntryName, StringComparer.Ordinal))
                        WriteBytes(zip, name, data, CompressionLevel.Fastest);
                    foreach (var (name, data) in bundle.Patches.OrderBy(p => p.FileName, StringComparer.Ordinal))
                        WriteBytes(zip, PatchesPrefix + name, data, CompressionLevel.Optimal);
                    foreach (var (name, data) in bundle.Unknown.OrderBy(u => u.EntryName, StringComparer.Ordinal))
                        WriteBytes(zip, name, data, CompressionLevel.Optimal);
                }
                File.Move(temp, filePath, overwrite: true);
                return true;
            }
            finally
            {
                TryDelete(temp);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool TryLoad(string filePath, out ProjectBundle? bundle, out string error)
    {
        bundle = null;
        error = "";
        byte[]? manifestBytes = null;
        byte[]? treeBytes = null;
        var result = new ProjectBundle();
        try
        {
            using var zip = ZipFile.OpenRead(filePath);
            if (zip.Entries.Count > MaxEntries)
            {
                error = $"too many entries: {zip.Entries.Count}";
                return false;
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            long total = 0;
            foreach (var entry in zip.Entries)
            {
                // Записи-каталоги пропускаем: нужные папки восстанавливаются из имён.
                if (entry.FullName.EndsWith('/'))
                    continue;
                if (!IsSafeEntryName(entry.FullName, out var nameError))
                {
                    error = $"bad entry name '{entry.FullName}': {nameError}";
                    return false;
                }
                if (!seen.Add(entry.FullName))
                {
                    error = $"duplicate entry: {entry.FullName}";
                    return false;
                }
                if (entry.Length > MaxEntryBytes)
                {
                    error = $"entry too large: {entry.FullName}";
                    return false;
                }
                total += entry.Length;
                if (total > MaxTotalBytes)
                {
                    error = "archive total size is too large";
                    return false;
                }
                using var entryStream = entry.Open();
                using var memory = new MemoryStream();
                entryStream.CopyTo(memory);
                var data = memory.ToArray();
                if (entry.FullName == ManifestEntry)
                    manifestBytes = data;
                else if (entry.FullName == TreeEntry)
                    treeBytes = data;
                else if (entry.FullName.StartsWith(TracesPrefix, StringComparison.Ordinal))
                    result.Traces.Add((entry.FullName, data));
                else if (entry.FullName.StartsWith(PatchesPrefix, StringComparison.Ordinal))
                    result.Patches.Add((entry.FullName[PatchesPrefix.Length..], data));
                else
                    result.Unknown.Add((entry.FullName, data));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            error = ex.Message;
            return false;
        }
        if (manifestBytes is null)
        {
            error = "project.json is missing";
            return false;
        }
        if (treeBytes is null)
        {
            error = "tree.json is missing";
            return false;
        }
        if (!StudioProjectJson.TryParseManifest(Encoding.UTF8.GetString(manifestBytes), out var manifest, out error) ||
            manifest is null)
            return false;
        if (!StudioProjectJson.TryParseTree(Encoding.UTF8.GetString(treeBytes), out var tree, out error) ||
            tree is null)
            return false;
        if (manifest.Format != FormatName || manifest.Version != Version)
        {
            error = $"unsupported project: {manifest.Format} v{manifest.Version}";
            return false;
        }
        if (tree.Format != TreeFormatName || tree.Version != Version)
        {
            error = $"unsupported tree snapshot: {tree.Format} v{tree.Version}";
            return false;
        }
        // Трассы проверяем по magic, не распаковывая тела целиком.
        // Имя — плоское traces/<id>.<mode>.trace (v1 с вложенностью отвергается).
        foreach (var (name, data) in result.Traces)
        {
            if (data.Length < 8 || BitConverter.ToUInt32(data, 0) != 0x31545347)
            {
                error = $"not a trace file: {name}";
                return false;
            }
            if (!TryParseTraceEntryName(name, out _, out _))
            {
                error = $"unknown trace kind: {name}";
                return false;
            }
        }
        result.Manifest = manifest;
        result.Tree = tree;
        bundle = result;
        return true;
    }

    private static bool ValidateBundle(ProjectBundle bundle, out string error)
    {
        error = "";
        if (bundle.Manifest.Format != FormatName || bundle.Manifest.Version != Version)
        {
            error = "manifest format/version mismatch";
            return false;
        }
        if (string.IsNullOrWhiteSpace(bundle.Manifest.TargetExe))
        {
            error = "target exe is required";
            return false;
        }
        foreach (var (name, _) in bundle.Traces)
            if (!IsSafeEntryName(name, out _) || !TryParseTraceEntryName(name, out _, out _))
            {
                error = $"bad trace entry name: {name}";
                return false;
            }
        foreach (var (name, _) in bundle.Patches)
            if (name.Length == 0 || name.IndexOfAny(['/', '\\']) >= 0)
            {
                error = $"bad patch file name: {name}";
                return false;
            }
        foreach (var (name, _) in bundle.Unknown)
            if (!IsSafeEntryName(name, out _))
            {
                error = $"bad entry name: {name}";
                return false;
            }
        return true;
    }

    // Zip-slip: только относительные имена с '/', без дисков, '..' и пустот.
    private static bool IsSafeEntryName(string name, out string error)
    {
        error = "";
        if (name.Length == 0 || name.Length > 4096)
        {
            error = "empty or too long";
            return false;
        }
        if (name.Contains('\\'))
        {
            error = "backslash separator";
            return false;
        }
        if (name.StartsWith('/') || (name.Length > 1 && name[1] == ':'))
        {
            error = "absolute path";
            return false;
        }
        foreach (var part in name.Split('/'))
        {
            if (part.Length == 0 || part == "." || part == "..")
            {
                error = "empty or parent segment";
                return false;
            }
            if (part.EndsWith('.') || part.EndsWith(' '))
            {
                error = "trailing dot/space segment";
                return false;
            }
        }
        return true;
    }

    private static void WriteText(ZipArchive zip, string name, string text, CompressionLevel level)
    {
        var entry = zip.CreateEntry(name, level);
        using var stream = entry.Open();
        stream.Write(Encoding.UTF8.GetBytes(text));
    }

    private static void WriteBytes(ZipArchive zip, string name, byte[] data, CompressionLevel level)
    {
        var entry = zip.CreateEntry(name, level);
        using var stream = entry.Open();
        stream.Write(data, 0, data.Length);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // best effort
        }
    }
}

// Байтовое содержимое проекта: кодек трассы (TraceDocument) и парсинг патчей
// остаются у их владельцев; здесь только раскладка архива и round-trip.
public sealed class ProjectBundle
{
    public ProjectManifest Manifest { get; set; } = new();
    public TreeSnapshot Tree { get; set; } = new();
    public List<(string EntryName, byte[] Data)> Traces { get; } = [];
    public List<(string FileName, byte[] Data)> Patches { get; } = [];
    public List<(string EntryName, byte[] Data)> Unknown { get; } = [];
}
