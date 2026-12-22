using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using GlassUIStudio.Models;

namespace GlassUIStudio.Services;

public static class GlassPatchCodec
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Regex IdRegex = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,79}$", RegexOptions.Compiled);
    private static readonly Regex VersionRegex = new(@"^\d{1,5}(\.\d{1,5}){0,3}$", RegexOptions.Compiled);

    public static string Serialize(GlassPatchDocument doc) =>
        JsonSerializer.Serialize(doc, JsonOptions) + "\n";

    public static bool Deserialize(string json, out GlassPatchDocument? doc, out string error)
    {
        doc = null;
        error = "";
        if (Encoding.UTF8.GetByteCount(json) > 256 * 1024)
        {
            error = "patch file is too large";
            return false;
        }
        try
        {
            doc = JsonSerializer.Deserialize<GlassPatchDocument>(json, JsonOptions);
            if (doc is null)
            {
                error = "patch is empty";
                return false;
            }
        }
        catch (JsonException ex)
        {
            error = "invalid patch JSON: " + ex.Message;
            return false;
        }
        if (!Validate(doc, out error))
            return false;
        return true;
    }

    public static bool Validate(GlassPatchDocument? doc, out string error)
    {
        error = "";
        if (doc is null)
        {
            error = "patch is null";
            return false;
        }
        if (doc.Schema != "glasspatch/1")
        {
            error = "schema must be \"glasspatch/1\"";
            return false;
        }
        if (doc.Arch is not ("x64" or "x86"))
        {
            error = "arch must be 'x64' or 'x86'";
            return false;
        }
        if (!IdRegex.IsMatch(doc.Id ?? ""))
        {
            error = "id must match [A-Za-z0-9][A-Za-z0-9._-]{0,79}";
            return false;
        }
        if (string.IsNullOrWhiteSpace(doc.Name) || doc.Name.Length > 120)
        {
            error = "name is required (1..120 characters)";
            return false;
        }
        if ((doc.Description?.Length ?? 0) > 1000 || (doc.Notes?.Length ?? 0) > 4000)
        {
            error = "description/notes are too long";
            return false;
        }

        if (doc.Scope == "process")
        {
            if (doc.Process is null || !IsValidModule(doc.Process.Exe))
            {
                error = "process.exe is required for scope 'process'";
                return false;
            }
            if (!string.IsNullOrEmpty(doc.Process.Arch) &&
                !new[] { "x64", "x86", "any" }.Contains(doc.Process.Arch, StringComparer.OrdinalIgnoreCase))
            {
                error = "process.arch must be x64, x86 or any";
                return false;
            }
            if (!string.IsNullOrEmpty(doc.Process.Arch) &&
                !string.Equals(doc.Process.Arch, "any", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(doc.Process.Arch, doc.Arch, StringComparison.OrdinalIgnoreCase))
            {
                error = "process.arch must match patch arch";
                return false;
            }
            if ((doc.Process.Product?.Length ?? 0) > 256)
            {
                error = "process.product is too long";
                return false;
            }
            if (doc.Process.Version is { } version)
            {
                if (!string.IsNullOrEmpty(version.Min) && !VersionRegex.IsMatch(version.Min))
                {
                    error = "process.version.min must be numeric";
                    return false;
                }
                if (!string.IsNullOrEmpty(version.Max) && !VersionRegex.IsMatch(version.Max))
                {
                    error = "process.version.max must be numeric";
                    return false;
                }
            }
            if (!string.IsNullOrEmpty(doc.Process.Sha256) && !IsHex64(doc.Process.Sha256))
            {
                error = "process.sha256 must be 64 hex characters";
                return false;
            }
        }
        else if (doc.Scope == "all")
        {
            if (doc.Process is not null &&
                (!string.IsNullOrEmpty(doc.Process.Exe) || !string.IsNullOrEmpty(doc.Process.Arch) ||
                 !string.IsNullOrEmpty(doc.Process.Product) || doc.Process.Version is not null ||
                 !string.IsNullOrEmpty(doc.Process.Sha256)))
            {
                error = "process must be null for scope 'all'";
                return false;
            }
        }
        else
        {
            error = "scope must be 'all' or 'process'";
            return false;
        }

        if (doc.Rules is null || doc.Rules.Count is < 1 or > 128)
        {
            error = "rules must contain 1..128 entries";
            return false;
        }
        foreach (var rule in doc.Rules)
        {
            if (rule.Match is null || !IsValidClass(rule.Match.Class))
            {
                error = "match.class is required (max 256 characters)";
                return false;
            }
            if (!string.IsNullOrEmpty(rule.Match.ParentClass) && !IsValidClass(rule.Match.ParentClass))
            {
                error = "match.parentClass is invalid";
                return false;
            }
            if (rule.Match.Match is not ("exact" or "prefix"))
            {
                error = "match.match must be 'exact' or 'prefix'";
                return false;
            }
            if (rule.Classify is null || !GlassPatchCatalog.Roles.Contains(rule.Classify.Role, StringComparer.OrdinalIgnoreCase))
            {
                error = "unknown WindowRole in classify.role";
                return false;
            }
            if (!GlassPatchCatalog.Kinds.Contains(rule.Classify.Kind, StringComparer.OrdinalIgnoreCase))
            {
                error = "unknown ControlKind in classify.kind";
                return false;
            }
            if (rule.Origin is not ("auto" or "manual"))
            {
                error = "rule.origin must be 'auto' or 'manual'";
                return false;
            }
            if (rule.Hooks is null)
            {
                error = "rule.hooks is required";
                return false;
            }
            rule.Hooks.Background ??= [];
            rule.Hooks.Text ??= [];
            if (rule.Hooks.Background.Count > 16 || rule.Hooks.Text.Count > 16 ||
                rule.Hooks.Background.Count + rule.Hooks.Text.Count > 32)
            {
                error = "too many hooks in a rule";
                return false;
            }

            var selectors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (hook, isBackground) in rule.Hooks.Background.Select(h => (h, true))
                         .Concat(rule.Hooks.Text.Select(h => (h, false))))
            {
                var spec = GlassPatchCatalog.FindHook(hook.Api);
                if (spec is null)
                {
                    error = "unknown hook api: " + hook.Api;
                    return false;
                }
                if (spec.Role != (isBackground ? "background" : "text"))
                {
                    error = "hook api has a different role in the catalog: " + hook.Api;
                    return false;
                }
                if (isBackground)
                {
                    if (hook.Mode is not ("opaqueBlack" or "alphaBrush"))
                    {
                        error = "hook.mode must be 'opaqueBlack' or 'alphaBrush'";
                        return false;
                    }
                    if (hook.Mode == "opaqueBlack" && !spec.OpaqueBlack)
                    {
                        error = "hook api does not support opaqueBlack: " + hook.Api;
                        return false;
                    }
                    if (hook.Mode == "alphaBrush" && !spec.AlphaBrush)
                    {
                        error = "hook api does not support alphaBrush: " + hook.Api;
                        return false;
                    }
                }
                else if (hook.Mode is not null)
                {
                    error = "text hook must not have a mode: " + hook.Api;
                    return false;
                }

                if (hook.Caller is null || !IsValidModule(hook.Caller.Module))
                {
                    error = "caller.module must be a module basename (no path)";
                    return false;
                }
                if (hook.Caller.Match is not ("direct" or "stack"))
                {
                    error = "caller.match must be 'direct' or 'stack'";
                    return false;
                }
                if (hook.Caller.MaxDepth is int depth && depth is < 1 or > 32)
                {
                    error = "caller.maxDepth must be 1..32";
                    return false;
                }
                var selector = hook.Api.ToLowerInvariant() + "|" + hook.Caller.Module.ToLowerInvariant() +
                               "|" + hook.Caller.Match;
                if (!selectors.Add(selector))
                {
                    error = "duplicate hook api/caller selector: " + hook.Api;
                    return false;
                }
            }
        }
        return true;
    }

    public static bool IsValidModule(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 128 || name[0] == ' ' || name[^1] == ' ')
            return false;
        if (name is "." or "..")
            return false;
        return name.All(c => c >= 0x20 && c is not ('\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|'));
    }

    private static bool IsValidClass(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length <= 256 && value.All(c => c >= 0x20);

    private static bool IsHex64(string value) =>
        value.Length == 64 && value.All(Uri.IsHexDigit);

    public static string Sha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string SanitizeIdPart(string text)
    {
        var builder = new StringBuilder();
        foreach (var c in text)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
                builder.Append(c);
        }
        var result = builder.ToString().TrimStart('.', '-', '_');
        if (result.Length == 0)
            result = "patch";
        return result.Length > 48 ? result[..48] : result;
    }
}

public static class PatchPaths
{
    public static string Arch { get; } = Environment.Is64BitProcess ? "x64" : "x86";

    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlatform");

    public static string LocalDir => Ensure(Path.Combine(Root, "Patches", "Local", Arch));
    public static string EnabledDir => Ensure(Path.Combine(Root, "Patches", "Enabled", Arch));
    public static string CacheDir => Ensure(Path.Combine(Root, "Cache", "Resources", "Patches"));

    private static string Ensure(string path)
    {
        Directory.CreateDirectory(path);
        return path;
    }

    public static string LocalPath(string id) => Path.Combine(LocalDir, id + ".glasspatch");
    public static string EnabledPath(string id) => Path.Combine(EnabledDir, id + ".glasspatch");
    public static string TempPath(string id) => Path.Combine(EnabledDir, "temp." + id + ".glasspatch");
    public static string CachePath(string id) => Path.Combine(CacheDir, id + ".glasspatch");
    public static string CatalogCachePath => Path.Combine(CacheDir, "catalog.json");
}

public sealed class PatchStore
{
    public static bool LoadFile(string path, out GlassPatchDocument? doc, out string error)
    {
        doc = null;
        error = "";
        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            if (!GlassPatchCodec.Deserialize(text, out doc, out error))
                return false;
            if (doc is not null && !string.Equals(doc.Arch, PatchPaths.Arch, StringComparison.OrdinalIgnoreCase))
            {
                error = $"patch arch {doc.Arch} does not match studio arch {PatchPaths.Arch}";
                doc = null;
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool SaveFile(string path, GlassPatchDocument doc, out string error)
    {
        error = "";
        if (!GlassPatchCodec.Validate(doc, out error))
            return false;
        if (!string.Equals(doc.Arch, PatchPaths.Arch, StringComparison.OrdinalIgnoreCase))
        {
            error = $"patch arch {doc.Arch} does not match studio/platform arch {PatchPaths.Arch}";
            return false;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var text = GlassPatchCodec.Serialize(doc);
            var temp = path + ".write." + Environment.ProcessId + "." + Environment.TickCount64;
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool SaveLocalAndEnable(GlassPatchDocument doc, out string localPath, out string enabledPath, out string error)
    {
        localPath = PatchPaths.LocalPath(doc.Id);
        enabledPath = PatchPaths.EnabledPath(doc.Id);
        if (!SaveFile(localPath, doc, out error))
            return false;
        if (!SaveFile(enabledPath, doc, out error))
            return false;
        return true;
    }

    public static bool SetEnabled(GlassPatchDocument doc, bool enabled, out string error)
    {
        error = "";
        var path = PatchPaths.EnabledPath(doc.Id);
        if (enabled)
            return SaveFile(path, doc, out error);
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool IsEnabled(string id) => File.Exists(PatchPaths.EnabledPath(id));

    public static bool HasTemp(string id) => !string.IsNullOrEmpty(id) && File.Exists(PatchPaths.TempPath(id));

    public static bool SaveTemp(GlassPatchDocument doc, out string tempPath, out string error)
    {
        tempPath = PatchPaths.TempPath(doc.Id);
        return SaveFile(tempPath, doc, out error);
    }

    public static bool AcceptTemp(GlassPatchDocument doc, out string localPath, out string enabledPath, out string error)
    {
        localPath = enabledPath = "";
        if (!SaveLocalAndEnable(doc, out localPath, out enabledPath, out error))
            return false;
        TryDeleteFile(PatchPaths.TempPath(doc.Id));
        return true;
    }

    public static bool DiscardTemp(string id, out string error)
    {
        error = "";
        var path = PatchPaths.TempPath(id);
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // best effort; refresh will show if temp remains
        }
    }

    public static GlassPatchDocument CreateForProcess(string exe, string arch)
    {
        var baseName = exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;
        var id = "local." + GlassPatchCodec.SanitizeIdPart(baseName) + "." +
                 (Environment.TickCount & 0xFFFFFFFF).ToString("X8");
        return new GlassPatchDocument
        {
            Arch = PatchPaths.Arch,
            Id = id,
            Name = exe + " — local patch",
            Scope = "process",
            Process = new GlassPatchProcess { Exe = exe, Arch = PatchPaths.Arch },
        };
    }

    public static GlassPatchDocument? FindForProcess(string exe, string arch)
    {
        foreach (var dir in new[] { PatchPaths.EnabledDir, PatchPaths.LocalDir })
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.glasspatch"))
            {
                if (!LoadFile(file, out var doc, out _) || doc is null)
                    continue;
                if (doc.Scope == "process" && doc.Process is not null &&
                    string.Equals(doc.Process.Exe, exe, StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrEmpty(doc.Process.Arch) || doc.Process.Arch == "any" ||
                     string.Equals(doc.Process.Arch, arch, StringComparison.OrdinalIgnoreCase)))
                {
                    return doc;
                }
            }
        }
        return null;
    }

    public static List<LocalPatchInfo> ListLocalPatches()
    {
        var map = new Dictionary<string, LocalPatchInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var (dir, isEnabledDir) in new[] { (PatchPaths.EnabledDir, true), (PatchPaths.LocalDir, false) })
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.glasspatch"))
            {
                if (!LoadFile(file, out var doc, out _) || doc is null)
                    continue;
                var fileName = System.IO.Path.GetFileName(file);
                var isTemp = fileName.StartsWith("temp.", StringComparison.OrdinalIgnoreCase);
                var enabled = isEnabledDir || IsEnabled(doc.Id);
                var app = doc.Scope == "all" ? StudioResources.Get("Scope_AllProcesses") : (doc.Process?.Exe ?? "?");
                map[doc.Id] = new LocalPatchInfo
                {
                    Id = doc.Id, Name = doc.Name, Application = app, Scope = doc.Scope,
                    Enabled = enabled, IsTemp = isTemp, Path = file,
                };
            }
        }
        return map.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
}

    public sealed class LocalPatchInfo
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Application { get; set; } = "";
        public string Scope { get; set; } = "";
        public bool Enabled { get; set; }
        public bool IsTemp { get; set; }
        public string Path { get; set; } = "";
        public string StateText => StudioResources.Get(IsTemp
            ? "PatchState_Temp"
            : Enabled ? "PatchState_Enabled" : "PatchState_Disabled");
    }
