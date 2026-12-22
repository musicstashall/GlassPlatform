using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GlassUIStudio.Models;

namespace GlassUIStudio.Services;

public sealed class PatchCatalogEntry
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Arch { get; set; } = "";
    public string? Author { get; set; }
    public string? Description { get; set; }
    public string Scope { get; set; } = "process";
    public string? Application { get; set; }
    public string? MinPlatformVersion { get; set; }
    public string File { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
    public string? Changelog { get; set; }

    [JsonIgnore] public bool Enabled => PatchStore.IsEnabled(Id);
    [JsonIgnore] public bool Cached => System.IO.File.Exists(PatchPaths.CachePath(Id));

    public string StateText => Enabled
        ? StudioResources.Get("PatchState_Enabled")
        : Cached ? StudioResources.Get("PatchState_Cached") : StudioResources.Get("PatchState_NotDownloaded");
    public string ScopeText => Scope == "all"
        ? StudioResources.Get("Scope_AllProcesses")
        : (string.IsNullOrWhiteSpace(Application) ? StudioResources.Get("Scope_ThisProcess") : Application);
}

public sealed record CatalogFetchResult(IReadOnlyList<PatchCatalogEntry> Items, bool FromCache, string Error);

public static class PatchCatalogClient
{
    public const string BaseUrl = "https://raw.githubusercontent.com/musicstashall/GlassPlatform/master/";
    public const string CatalogUrl = BaseUrl + "Resources/Patches/catalog.json";

    private const int MaxCatalogBytes = 512 * 1024;
    private const int MaxPatchBytes = 256 * 1024;

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(15),
        DefaultRequestHeaders = { { "User-Agent", "GlassUIStudio/1.0" } },
    };

    private static readonly JsonSerializerOptions CatalogJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private sealed class CatalogFile
    {
        public string Schema { get; set; } = "";
        public List<PatchCatalogEntry> Items { get; set; } = [];
    }

    public static async Task<CatalogFetchResult> FetchAsync(CancellationToken ct = default)
    {
        string networkError;
        try
        {
            using var response = await Http.GetAsync(CatalogUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
            if (response.Content.Headers.ContentLength is > MaxCatalogBytes)
                throw new InvalidDataException("catalog is too large");
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length > MaxCatalogBytes)
                throw new InvalidDataException("catalog is too large");
            var text = Encoding.UTF8.GetString(bytes);
            var items = ParseCatalog(text, out var error);
            if (items is null)
                throw new InvalidDataException(error);
            WriteAtomic(PatchPaths.CatalogCachePath, bytes);
            return new CatalogFetchResult(FilterForStudioArch(items), false, "");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException
                                       or IOException or UnauthorizedAccessException)
        {
            networkError = ex is TaskCanceledException ? "request timed out" : ex.Message;
        }

        try
        {
            if (System.IO.File.Exists(PatchPaths.CatalogCachePath))
            {
                var bytes = await System.IO.File.ReadAllBytesAsync(PatchPaths.CatalogCachePath, ct);
                if (bytes.Length <= MaxCatalogBytes)
                {
                    var items = ParseCatalog(Encoding.UTF8.GetString(bytes), out var parseError);
                    if (items is not null)
                        return new CatalogFetchResult(FilterForStudioArch(items), true, "");
                    networkError += "; cache: " + parseError;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            networkError += "; cache: " + ex.Message;
        }
        return new CatalogFetchResult([], false, networkError);
    }

    private static List<PatchCatalogEntry>? ParseCatalog(string json, out string error)
    {
        error = "";
        CatalogFile? file;
        try
        {
            file = JsonSerializer.Deserialize<CatalogFile>(json, CatalogJson);
        }
        catch (JsonException ex)
        {
            error = "catalog is not valid JSON: " + ex.Message;
            return null;
        }
        if (file is null || file.Schema != "glasspatch-catalog/1" || file.Items.Count > 500)
        {
            error = "unsupported catalog format";
            return null;
        }
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in file.Items)
        {
            if (!IsSafeId(item.Id) || string.IsNullOrWhiteSpace(item.Title) || item.Title.Length > 160 ||
                item.Arch is not ("x64" or "x86") ||
                !IsSafeFile(item.File) || !IsHex64(item.Sha256) || item.Size is <= 0 or > MaxPatchBytes ||
                item.Scope is not ("all" or "process") || !ids.Add(item.Id))
            {
                error = "catalog item has invalid fields: " + item.Id;
                return null;
            }
        }
        return file.Items;
    }

    private static List<PatchCatalogEntry> FilterForStudioArch(List<PatchCatalogEntry> items) =>
        items.Where(i => string.Equals(i.Arch, PatchPaths.Arch, StringComparison.OrdinalIgnoreCase)).ToList();

    public static async Task<(bool Ok, string Message)> DownloadAndEnableAsync(
        PatchCatalogEntry entry, CancellationToken ct = default)
    {
        try
        {
            byte[]? bytes = null;
            var cachePath = PatchPaths.CachePath(entry.Id);
            if (System.IO.File.Exists(cachePath))
            {
                var cached = await System.IO.File.ReadAllBytesAsync(cachePath, ct);
                if (IsValidPatchBytes(entry, cached, out _))
                    bytes = cached;
            }
            if (bytes is null)
            {
                var url = BaseUrl + entry.File;
                using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!response.IsSuccessStatusCode)
                    return (false, $"HTTP {(int)response.StatusCode} for {entry.Id}");
                if (response.Content.Headers.ContentLength is > MaxPatchBytes)
                    return (false, "downloaded patch is too large");
                bytes = await response.Content.ReadAsByteArrayAsync(ct);
                if (bytes.Length > MaxPatchBytes)
                    return (false, "downloaded patch is too large");
                if (!IsValidPatchBytes(entry, bytes, out var verifyError))
                    return (false, verifyError);
                WriteAtomic(cachePath, bytes);
            }

            WriteAtomic(PatchPaths.EnabledPath(entry.Id), bytes);
            return (true, "Enabled: " + entry.Title + " (" + entry.Id + ")");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException
                                       or UnauthorizedAccessException)
        {
            return (false, ex is TaskCanceledException ? "request timed out" : ex.Message);
        }
    }

    private static bool IsValidPatchBytes(PatchCatalogEntry entry, byte[] bytes, out string error)
    {
        error = "";
        if (bytes.Length != entry.Size)
        {
            error = "downloaded patch size does not match catalog";
            return false;
        }
        if (!string.Equals(GlassPatchCodec.Sha256Hex(bytes), entry.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            error = "downloaded patch SHA-256 mismatch";
            return false;
        }
        if (!GlassPatchCodec.Deserialize(Encoding.UTF8.GetString(bytes), out var doc, out error) || doc is null)
            return false;
        if (!string.Equals(doc.Id, entry.Id, StringComparison.Ordinal))
        {
            error = "patch id does not match catalog entry";
            return false;
        }
        if (!string.Equals(doc.Scope, entry.Scope, StringComparison.OrdinalIgnoreCase))
        {
            error = "patch scope does not match catalog entry";
            return false;
        }
        if (!string.Equals(doc.Arch, entry.Arch, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(doc.Arch, PatchPaths.Arch, StringComparison.OrdinalIgnoreCase))
        {
            error = "patch arch does not match catalog entry or studio arch";
            return false;
        }
        return true;
    }

    public static bool Disable(string id, out string error)
    {
        error = "";
        try
        {
            var path = PatchPaths.EnabledPath(id);
            if (System.IO.File.Exists(path))
                System.IO.File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".write." + Environment.ProcessId + "." + Environment.TickCount64;
        System.IO.File.WriteAllBytes(temp, bytes);
        System.IO.File.Move(temp, path, overwrite: true);
    }

    private static bool IsSafeId(string id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 80 && char.IsAsciiLetterOrDigit(id[0]) &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static bool IsSafeFile(string file) =>
        file.Length is >= 20 and <= 256 && file.StartsWith("Resources/Patches/", StringComparison.Ordinal) &&
        !file.Contains("..") && !file.Contains('\\') && !file.Contains(':') &&
        file.All(c => c > 0x20);

    private static bool IsHex64(string value) =>
        value.Length == 64 && value.All(Uri.IsHexDigit);
}
