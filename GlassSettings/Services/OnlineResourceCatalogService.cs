using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GlassSettings.Core.Platform;

namespace GlassSettings.Services;

public sealed class OnlineResourceFile
{
    public required string RelativePath { get; init; }
    public required string Sha256 { get; init; }
    public required long Size { get; init; }

    public string LocalPath =>
        OnlineResourceCatalogService.ResolveSafeCachePath(RelativePath);
}

public sealed class OnlineResourceItem
{
    public required ThemeResourceCollection Collection { get; init; }
    public required string SubCategory { get; init; }
    public required string Title { get; init; }
    public required string PrimaryPath { get; init; }
    public required IReadOnlyList<OnlineResourceFile> Files { get; init; }

    public string LocalPrimaryPath =>
        OnlineResourceCatalogService.ResolveSafeCachePath(PrimaryPath);
}

public sealed class OnlineResourceCatalog
{
    public int SchemaVersion { get; init; }
    public required IReadOnlyList<OnlineResourceItem> Items { get; init; }
}

public readonly record struct ResourceSyncProgress(int Completed, int Total, int Percent);

public sealed record ResourceSyncResult(
    bool Skipped,
    bool Offline,
    bool TimedOut,
    int DownloadedCount,
    int FailedCount);

/// <summary>
/// Загрузка, верификация SHA-256 и кэширование онлайн-ресурсов OpenGlass из
/// <c>https://raw.githubusercontent.com/musicstashall/GlassPlatform/master/Resources/</c>
/// в <c>%LOCALAPPDATA%\GlassPlatform\Cache\Resources\</c>.
/// Поддерживает per-collection <c>.ignore</c>, ETag-кэш каталога и атомарную загрузку пар файлов (PNG + .layout).
/// </summary>
public static class OnlineResourceCatalogService
{
    public const string RawResourcesBaseUrl =
        "https://raw.githubusercontent.com/musicstashall/GlassPlatform/master/Resources/";

    public static string EffectiveResourcesBaseUrl => ResolveResourcesBaseUrl();

    public static string CatalogUrl => EffectiveResourcesBaseUrl + "catalog.json";

    private static string ResolveResourcesBaseUrl()
    {
#if DEBUG
        var env = Environment.GetEnvironmentVariable("GLASS_ONLINE_RESOURCES_BASE_URL")?.Trim();
        if (!string.IsNullOrEmpty(env)
            && Uri.TryCreate(env, UriKind.Absolute, out var uri)
            && ((uri.Scheme == Uri.UriSchemeHttps && string.Equals(uri.Host, "raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
                || (uri.Scheme == Uri.UriSchemeHttp && (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)))))
        {
            var normalized = env.EndsWith('/') ? env : env + "/";
            return normalized;
        }
#endif
        return RawResourcesBaseUrl;
    }

    private static void LogDebug(string message) =>
        System.Diagnostics.Debug.WriteLine($"[OnlineResources] {message}");

    private const int SupportedSchemaVersion = 1;
    private const int MaxCatalogBytes = 512 * 1024;
    private const long MaxAssetBytes = 16L * 1024 * 1024;
    private const int MaxConcurrentDownloads = 6;
    private const int MaxTransientAttempts = 4;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan PerRequestHeadersTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan PerReadChunkTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Абсолютный потолок безопасности для пакетной синхронизации (основной контроль ведёт <see cref="DownloadHealthWatchdog"/>).</summary>
    public static readonly TimeSpan BatchMaxDuration = TimeSpan.FromMinutes(5);

    /// <summary>Абсолютный потолок безопасности для точечной загрузки одного элемента.</summary>
    public static readonly TimeSpan SingleItemMaxDuration = TimeSpan.FromSeconds(90);

    private static readonly Regex Sha256Pattern = new(
        @"\A[0-9a-f]{64}\z",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly object CatalogGate = new();
    private static readonly object IgnoreGate = new();
    private static readonly ConcurrentDictionary<HashCacheKey, string> HashCache = new();

    private static OnlineResourceCatalog? _memoryCatalog;
    private static long _memoryCatalogTicks = -1;
    private static long _memoryCatalogLength = -1;

    private readonly record struct HashCacheKey(string FullPath, long Length, long WriteTicks);

    private sealed class SyncStateFile
    {
        public string? CatalogEtag { get; set; }
        public DateTime? LastCheckedUtc { get; set; }
    }

    public static string CatalogFilePath =>
        Path.Combine(PlatformPaths.OnlineResourcesCacheDirectory, "catalog.json");

    public static string SyncStateFilePath =>
        Path.Combine(PlatformPaths.OnlineResourcesCacheDirectory, "sync-state.json");

    /// <summary>
    /// Преобразует проверенный относительный путь из <c>catalog.json</c> в путь внутри
    /// <c>%LOCALAPPDATA%\GlassPlatform\Cache\Resources</c>. Бросает <see cref="InvalidDataException"/>
    /// при попытке выхода за пределы кэша.
    /// </summary>
    public static string ResolveSafeCachePath(string relativePath)
    {
        if (!IsSafeRelativePath(relativePath))
            throw new InvalidDataException($"Unsafe resource relative path: {relativePath}");

        var root = Path.GetFullPath(PlatformPaths.OnlineResourcesCacheDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var combined = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Resource path escapes cache root: {relativePath}");

        return combined;
    }

    public static bool IsSafeRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return false;
        if (relativePath.StartsWith('/') || relativePath.EndsWith('/') || relativePath.Contains('\\'))
            return false;
        if (relativePath.Contains(':'))
            return false;

        var segments = relativePath.Split('/');
        if (segments.Length < 2)
            return false;

        foreach (var seg in segments)
        {
            if (string.IsNullOrWhiteSpace(seg) || seg is "." or "..")
                return false;
            foreach (var ch in seg)
            {
                if (ch < 0x20 || ch is '<' or '>' or '"' or '|' or '?' or '*')
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Чтение локального <c>catalog.json</c> без сетевых запросов.
    /// Возвращает null, если OpenGlass не установлен или кэша каталога ещё нет.
    /// </summary>
    public static OnlineResourceCatalog? TryReadCachedCatalog()
    {
        if (!ThemeResourcePolicy.IsOpenGlassAvailable())
            return null;

        try
        {
            var path = CatalogFilePath;
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is <= 0 or > MaxCatalogBytes)
                return null;

            lock (CatalogGate)
            {
                if (_memoryCatalog is not null
                    && _memoryCatalogTicks == info.LastWriteTimeUtc.Ticks
                    && _memoryCatalogLength == info.Length)
                {
                    return _memoryCatalog;
                }
            }

            var text = File.ReadAllText(path, Encoding.UTF8);
            if (!TryParseCatalogJson(text, out var catalog) || catalog is null)
                return null;

            lock (CatalogGate)
            {
                _memoryCatalog = catalog;
                _memoryCatalogTicks = info.LastWriteTimeUtc.Ticks;
                _memoryCatalogLength = info.Length;
            }

            return catalog;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("OnlineResourceCatalogService: failed to read cached catalog: {0}", ex.Message);
            return null;
        }
    }

    /// <summary>Поиск элемента каталога по его локальному пути в кэше.</summary>
    public static OnlineResourceItem? FindCatalogItemByLocalPath(ThemeResourceCollection collection, string? localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath) || !ThemeResourcePolicy.IsOpenGlassAvailable())
            return null;

        var catalog = TryReadCachedCatalog();
        if (catalog is null)
            return null;

        string full;
        try { full = Path.GetFullPath(localPath); }
        catch { return null; }

        foreach (var item in catalog.Items)
        {
            if (item.Collection != collection)
                continue;
            if (string.Equals(item.LocalPrimaryPath, full, StringComparison.OrdinalIgnoreCase))
                return item;
        }

        return null;
    }

    /// <summary>Проверяет, что все файлы элемента существуют в кэше и их размер + SHA-256 совпадают с каталогом.</summary>
    public static bool IsItemLocallyValid(OnlineResourceItem item)
    {
        if (!ThemeResourcePolicy.IsOpenGlassAvailable())
            return false;

        foreach (var file in item.Files)
        {
            if (!IsFileLocallyValid(file))
                return false;
        }

        return true;
    }

    public static bool IsFileLocallyValid(OnlineResourceFile file)
    {
        try
        {
            var fullPath = file.LocalPath;
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length != file.Size || info.Length is <= 0 or > MaxAssetBytes)
                return false;

            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;

            var key = new HashCacheKey(fullPath, info.Length, info.LastWriteTimeUtc.Ticks);
            if (!HashCache.TryGetValue(key, out var sha))
            {
                sha = ComputeSha256Hex(fullPath);
                if (HashCache.Count > 512)
                    HashCache.Clear();
                HashCache[key] = sha;
            }

            return string.Equals(sha, file.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Возвращает элементы каталога данной коллекции, отсутствующие в кэше (или с несовпадающим SHA-256)
    /// для показа карточек с кнопкой загрузки. При <paramref name="includeIgnored"/> == false (режим «Мои»)
    /// элементы из <c>.ignore</c> исключаются; при true (режим «Все») возвращаются безусловно все.
    /// </summary>
    public static IReadOnlyList<OnlineResourceItem> GetMissingCatalogItems(
        ThemeResourceCollection collection,
        string? subCategoryFilter = null,
        bool includeIgnored = false) =>
        GetMissingCatalogItems(
            collection,
            subCategoryFilter is null
                ? null
                : item => string.Equals(item.SubCategory, subCategoryFilter, StringComparison.OrdinalIgnoreCase),
            includeIgnored);

    /// <summary>
    /// Перегрузка <see cref="GetMissingCatalogItems(ThemeResourceCollection, string?, bool)"/> с произвольным
    /// фильтром подкатегории (в том числе для подраздела «Другие» у отражений).
    /// </summary>
    public static IReadOnlyList<OnlineResourceItem> GetMissingCatalogItems(
        ThemeResourceCollection collection,
        Func<OnlineResourceItem, bool>? predicate,
        bool includeIgnored = false)
    {
        if (!ThemeResourcePolicy.IsOpenGlassAvailable())
            return Array.Empty<OnlineResourceItem>();

        var catalog = TryReadCachedCatalog();
        if (catalog is null)
            return Array.Empty<OnlineResourceItem>();

        var ignored = includeIgnored ? null : ReadIgnoreSet(collection);
        var missing = new List<OnlineResourceItem>();
        foreach (var item in catalog.Items)
        {
            if (item.Collection != collection)
                continue;
            if (predicate is not null && !predicate(item))
                continue;
            if (ignored is not null && ignored.Contains(NormalizeIgnoreKey(item.PrimaryPath)))
                continue;
            if (!IsItemLocallyValid(item))
                missing.Add(item);
        }

        return missing;
    }

    /// <summary>
    /// Возвращает множество локальных путей файлов коллекции из <c>catalog.json</c>,
    /// которые присутствуют на диске, но имеют несовпадающий размер/SHA-256 (чтобы UI показал их как облачко).
    /// </summary>
    public static HashSet<string> GetCorruptCatalogPrimaryPaths(ThemeResourceCollection collection)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!ThemeResourcePolicy.IsOpenGlassAvailable())
            return result;

        var catalog = TryReadCachedCatalog();
        if (catalog is null)
            return result;

        foreach (var item in catalog.Items)
        {
            if (item.Collection != collection)
                continue;
            if (File.Exists(item.LocalPrimaryPath) && !IsItemLocallyValid(item))
                result.Add(item.LocalPrimaryPath);
        }

        return result;
    }

    /// <summary>Добавляет удалённый пользователем файл в <c>.ignore</c> его коллекции, если он входит в каталог.</summary>
    public static void MarkDeletedInIgnoreIfCatalogItem(ThemeResourceCollection collection, string localFilePath)
    {
        if (!ThemeResourcePolicy.IsOpenGlassAvailable())
            return;

        var item = FindCatalogItemByLocalPath(collection, localFilePath);
        if (item is null)
            return;

        AddToIgnore(collection, item.PrimaryPath);
    }

    public static void AddToIgnore(ThemeResourceCollection collection, string primaryPath)
    {
        if (!ThemeResourcePolicy.IsOpenGlassAvailable() || string.IsNullOrWhiteSpace(primaryPath))
            return;

        var key = NormalizeIgnoreKey(primaryPath);
        lock (IgnoreGate)
        {
            try
            {
                var set = ReadIgnoreSetUnlocked(collection);
                if (!set.Add(key))
                    return;

                WriteIgnoreSetUnlocked(collection, set);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("OnlineResourceCatalogService: failed to update .ignore: {0}", ex.Message);
            }
        }
    }

    public static void RemoveFromIgnore(ThemeResourceCollection collection, string primaryPath)
    {
        if (string.IsNullOrWhiteSpace(primaryPath))
            return;
        RemoveManyFromIgnore(collection, [primaryPath]);
    }

    /// <summary>Пакетно удаляет указанные ресурсы из <c>.ignore</c> за одну атомарную запись.</summary>
    public static void RemoveManyFromIgnore(ThemeResourceCollection collection, IEnumerable<string> primaryPaths)
    {
        if (!ThemeResourcePolicy.IsOpenGlassAvailable())
            return;

        var keys = new List<string>();
        foreach (var path in primaryPaths)
        {
            if (!string.IsNullOrWhiteSpace(path))
                keys.Add(NormalizeIgnoreKey(path));
        }

        if (keys.Count == 0)
            return;

        lock (IgnoreGate)
        {
            try
            {
                var set = ReadIgnoreSetUnlocked(collection);
                var removedAny = false;
                foreach (var key in keys)
                {
                    if (set.Remove(key))
                        removedAny = true;
                }

                if (!removedAny)
                    return;

                WriteIgnoreSetUnlocked(collection, set);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("OnlineResourceCatalogService: failed to remove from .ignore: {0}", ex.Message);
            }
        }
    }

    /// <summary>Очищает <c>.ignore</c> только для указанной коллекции (кнопка «Обновить»).</summary>
    public static void ClearIgnore(ThemeResourceCollection collection)
    {
        if (!ThemeResourcePolicy.IsOpenGlassAvailable())
            return;

        lock (IgnoreGate)
        {
            try
            {
                var path = ThemeResourcePolicy.GetIgnoreFilePath(collection);
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("OnlineResourceCatalogService: failed to clear .ignore for {0}: {1}",
                    collection, ex.Message);
            }
        }
    }

    /// <summary>Загружает актуальный <c>catalog.json</c> (с ETag и автопереподключением при обрывах) или возвращает кэш при оффлайне.</summary>
    public static Task<OnlineResourceCatalog?> RefreshCatalogAsync(CancellationToken ct = default) =>
        RefreshCatalogInternalAsync(watchdog: null, ct);

    private static async Task<OnlineResourceCatalog?> RefreshCatalogInternalAsync(
        DownloadHealthWatchdog? watchdog,
        CancellationToken ct)
    {
        if (!ThemeResourcePolicy.IsOpenGlassAvailable())
            return null;

        var cached = TryReadCachedCatalog();
        if (!NetworkConnectivityService.IsInternetAvailable())
        {
            LogDebug($"catalog refresh skipped (offline), cached={(cached is not null)}");
            return cached;
        }

        var catalogUrl = CatalogUrl;
        var state = ReadSyncState();

        for (var attempt = 0; attempt < MaxTransientAttempts; attempt++)
        {
            if (attempt > 0)
            {
                LogDebug($"catalog refresh interrupted; reconnecting (attempt {attempt + 1}/{MaxTransientAttempts})");
                await PauseTransientRetryAsync(attempt, ct).ConfigureAwait(false);
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, catalogUrl);
                if (cached is not null && !string.IsNullOrWhiteSpace(state.CatalogEtag))
                    request.Headers.TryAddWithoutValidation("If-None-Match", state.CatalogEtag);

                LogDebug($"GET {catalogUrl}");
                using var headersCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headersCts.CancelAfter(PerRequestHeadersTimeout);

                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headersCts.Token)
                    .ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.NotModified && cached is not null)
                {
                    LogDebug("catalog 304 NotModified (using cache)");
                    watchdog?.ReportActivity();
                    WriteSyncState(new SyncStateFile
                    {
                        CatalogEtag = state.CatalogEtag,
                        LastCheckedUtc = DateTime.UtcNow
                    });
                    return cached;
                }

                if (!response.IsSuccessStatusCode)
                {
                    LogDebug($"catalog HTTP {(int)response.StatusCode} {response.ReasonPhrase} for {catalogUrl}");
                    if (IsTransientHttpStatus(response.StatusCode) && attempt + 1 < MaxTransientAttempts)
                        continue;
                    return cached;
                }

                watchdog?.ReportActivity();
                var bytes = await ReadBoundedBytesAsync(response.Content, MaxCatalogBytes, watchdog, ct).ConfigureAwait(false);
                if (bytes is null)
                {
                    LogDebug("catalog response empty or exceeded size limit");
                    return cached;
                }

                var text = Encoding.UTF8.GetString(bytes);
                if (!TryParseCatalogJson(text, out var parsed) || parsed is null)
                {
                    LogDebug("catalog JSON schema validation failed");
                    return cached;
                }

                LogDebug($"catalog loaded: {parsed.Items.Count} item(s)");

                EnsureCacheDirectory(PlatformPaths.OnlineResourcesCacheDirectory);
                WriteFileAtomic(CatalogFilePath, bytes);

                var info = new FileInfo(CatalogFilePath);
                lock (CatalogGate)
                {
                    _memoryCatalog = parsed;
                    _memoryCatalogTicks = info.Exists ? info.LastWriteTimeUtc.Ticks : -1;
                    _memoryCatalogLength = info.Exists ? info.Length : -1;
                }

                var etag = response.Headers.ETag?.ToString();
                WriteSyncState(new SyncStateFile
                {
                    CatalogEtag = etag,
                    LastCheckedUtc = DateTime.UtcNow
                });

                return parsed;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsTransientTransportException(ex, ct))
            {
                LogDebug($"catalog transient error: {ex.GetType().Name}: {ex.Message}");
                if (attempt + 1 < MaxTransientAttempts)
                    continue;
                return cached;
            }
            catch (Exception ex)
            {
                LogDebug($"catalog refresh exception: {ex.GetType().Name}: {ex.Message}");
                System.Diagnostics.Trace.TraceWarning("OnlineResourceCatalogService: catalog refresh failed: {0}", ex.Message);
                return cached;
            }
        }

        return cached;
    }

    /// <summary>Стартовая синхронизация: только включённые коллекции и только когда OpenGlass установлен.</summary>
    public static Task<ResourceSyncResult> SyncStartupCollectionsAsync(
        IProgress<ResourceSyncProgress>? progress = null,
        CancellationToken ct = default)
    {
        var enabled = ThemeResourcePolicy.GetStartupEnabledCollections();
        return SyncCollectionsAsync(enabled, clearIgnore: false, progress, ct);
    }

    /// <summary>Обновление одной коллекции по кнопке «Обновить» (очищает только её <c>.ignore</c>).</summary>
    public static Task<ResourceSyncResult> RefreshCollectionAsync(
        ThemeResourceCollection collection,
        CancellationToken ct = default) =>
        SyncCollectionsAsync([collection], clearIgnore: true, progress: null, ct);

    /// <summary>
    /// Синхронизирует выбранные коллекции: при <paramref name="clearIgnore"/> == true предварительно
    /// очищает их <c>.ignore</c>. Использует динамический <see cref="DownloadHealthWatchdog"/>
    /// (отмена только при зависании или явном замедлении), переподключение с <c>Range</c> и проверку SHA-256.
    /// </summary>
    public static async Task<ResourceSyncResult> SyncCollectionsAsync(
        IReadOnlyList<ThemeResourceCollection> collections,
        bool clearIgnore = false,
        IProgress<ResourceSyncProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!ThemeResourcePolicy.IsOpenGlassAvailable() || collections.Count == 0)
            return new ResourceSyncResult(Skipped: true, Offline: false, TimedOut: false, DownloadedCount: 0, FailedCount: 0);

        if (clearIgnore)
        {
            foreach (var col in collections)
                ClearIgnore(col);
        }

        if (!NetworkConnectivityService.IsInternetAvailable())
            return new ResourceSyncResult(Skipped: false, Offline: true, TimedOut: false, DownloadedCount: 0, FailedCount: 0);

        using var watchdog = new DownloadHealthWatchdog(ct, maxAbsoluteDuration: BatchMaxDuration);
        var syncCt = watchdog.Token;

        OnlineResourceCatalog? catalog;
        try
        {
            catalog = await RefreshCatalogInternalAsync(watchdog, syncCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new ResourceSyncResult(Skipped: false, Offline: false, TimedOut: true, DownloadedCount: 0, FailedCount: 0);
        }

        if (catalog is null)
            return new ResourceSyncResult(Skipped: false, Offline: false, TimedOut: false, DownloadedCount: 0, FailedCount: 1);

        var targetSet = new HashSet<ThemeResourceCollection>(collections);
        var ignoreByCollection = new Dictionary<ThemeResourceCollection, HashSet<string>>();
        foreach (var col in targetSet)
            ignoreByCollection[col] = ReadIgnoreSet(col);

        var toDownload = new List<OnlineResourceItem>();
        foreach (var item in catalog.Items)
        {
            if (!targetSet.Contains(item.Collection))
                continue;
            if (ignoreByCollection[item.Collection].Contains(NormalizeIgnoreKey(item.PrimaryPath)))
                continue;
            if (!IsItemLocallyValid(item))
                toDownload.Add(item);
        }

        if (toDownload.Count == 0)
        {
            LogDebug($"sync up to date for [{string.Join(", ", targetSet)}]");
            progress?.Report(new ResourceSyncProgress(1, 1, 100));
            return new ResourceSyncResult(Skipped: false, Offline: false, TimedOut: false, DownloadedCount: 0, FailedCount: 0);
        }

        var totalItems = toDownload.Count;
        long totalBytes = 0;
        foreach (var item in toDownload)
        {
            foreach (var f in item.Files)
                totalBytes += f.Size;
        }
        totalBytes = Math.Max(1, totalBytes);

        LogDebug($"sync starting: {totalItems} item(s), {totalBytes / 1024.0:0.0} KB for [{string.Join(", ", targetSet)}]");

        var completed = 0;
        var downloaded = 0;
        var failed = 0;
        var timedOutFlag = 0;
        long receivedBytes = 0;
        var lastReportedPercent = 0;

        progress?.Report(new ResourceSyncProgress(0, totalItems, 0));

        void OnBytesDelta(long delta)
        {
            var cur = Interlocked.Add(ref receivedBytes, delta);
            if (progress is null)
                return;

            var done = Volatile.Read(ref completed);
            var pct = Math.Clamp((int)Math.Floor(Math.Max(0, cur) * 100.0 / totalBytes), 0, 99);
            var prev = Volatile.Read(ref lastReportedPercent);
            if (pct != prev && Interlocked.CompareExchange(ref lastReportedPercent, pct, prev) == prev)
                progress.Report(new ResourceSyncProgress(done, totalItems, pct));
        }

        using var concurrency = new SemaphoreSlim(MaxConcurrentDownloads, MaxConcurrentDownloads);
        var tasks = toDownload.Select(async item =>
        {
            var acquired = false;
            try
            {
                await concurrency.WaitAsync(syncCt).ConfigureAwait(false);
                acquired = true;

                var ok = await DownloadItemCoreAsync(item, watchdog, OnBytesDelta, syncCt).ConfigureAwait(false);
                if (ok)
                    Interlocked.Increment(ref downloaded);
                else
                    Interlocked.Increment(ref failed);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Exchange(ref timedOutFlag, 1);
            }
            finally
            {
                if (acquired)
                    concurrency.Release();

                var done = Interlocked.Increment(ref completed);
                if (done >= totalItems && !syncCt.IsCancellationRequested && Volatile.Read(ref timedOutFlag) == 0)
                {
                    Volatile.Write(ref lastReportedPercent, 100);
                    progress?.Report(new ResourceSyncProgress(done, totalItems, 100));
                }
            }
        }).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);
        var cancelledByWatchdog = watchdog.CancelReason is WatchdogCancelReason.Stall
            or WatchdogCancelReason.TooSlow
            or WatchdogCancelReason.MaxDuration;

        return new ResourceSyncResult(
            Skipped: false,
            Offline: false,
            TimedOut: Volatile.Read(ref timedOutFlag) != 0 || cancelledByWatchdog || ct.IsCancellationRequested,
            DownloadedCount: downloaded,
            FailedCount: failed);
    }

    /// <summary>
    /// Точечная загрузка одного элемента каталога (клик по карточке ресурса).
    /// Снимает элемент с <c>.ignore</c> своей коллекции, скачивает все файлы пары с переподключением и проверкой SHA-256.
    /// </summary>
    public static Task<bool> DownloadSingleItemAsync(OnlineResourceItem item, CancellationToken ct = default) =>
        DownloadSingleItemAsync(item, progress: null, ct);

    /// <summary>Точечная загрузка одного элемента каталога с побайтовым прогрессом (0..100).</summary>
    public static async Task<bool> DownloadSingleItemAsync(
        OnlineResourceItem item,
        IProgress<double>? progress,
        CancellationToken ct = default)
    {
        if (!ThemeResourcePolicy.IsOpenGlassAvailable())
            return false;

        if (!NetworkConnectivityService.IsInternetAvailable())
            return false;

        RemoveFromIgnore(item.Collection, item.PrimaryPath);

        long totalBytes = 0;
        foreach (var f in item.Files)
            totalBytes += f.Size;
        totalBytes = Math.Max(1, totalBytes);

        long receivedBytes = 0;
        var lastReportedPct = -1;

        void OnBytesDelta(long delta)
        {
            var cur = Interlocked.Add(ref receivedBytes, delta);
            if (progress is null)
                return;

            var pct = Math.Clamp((int)Math.Floor(Math.Max(0, cur) * 100.0 / totalBytes), 0, 99);
            var prev = Volatile.Read(ref lastReportedPct);
            if (pct != prev && Interlocked.CompareExchange(ref lastReportedPct, pct, prev) == prev)
                progress.Report(pct);
        }

        using var watchdog = new DownloadHealthWatchdog(ct, maxAbsoluteDuration: SingleItemMaxDuration);
        try
        {
            var ok = await DownloadItemCoreAsync(item, watchdog, OnBytesDelta, watchdog.Token).ConfigureAwait(false);
            if (ok)
                progress?.Report(100.0);
            return ok;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Одновременно скачивает все переданные элементы в отдельных потоках (без последовательной очереди),
    /// предварительно снимая их с <c>.ignore</c> своих коллекций и сообщая побайтовый прогресс и результат
    /// для каждой карточки независимо.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, bool>> DownloadItemsConcurrentlyAsync(
        IReadOnlyList<OnlineResourceItem> items,
        Action<OnlineResourceItem, double>? onItemProgress = null,
        Action<OnlineResourceItem, bool>? onItemCompleted = null,
        CancellationToken ct = default)
    {
        var results = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (!ThemeResourcePolicy.IsOpenGlassAvailable() || items.Count == 0)
            return results;

        if (!NetworkConnectivityService.IsInternetAvailable())
        {
            foreach (var item in items)
            {
                results[item.PrimaryPath] = false;
                onItemCompleted?.Invoke(item, false);
            }
            return results;
        }

        foreach (var group in items.GroupBy(static i => i.Collection))
            RemoveManyFromIgnore(group.Key, group.Select(static i => i.PrimaryPath));

        LogDebug($"parallel batch download starting: {items.Count} item(s)");

        using var watchdog = new DownloadHealthWatchdog(ct, maxAbsoluteDuration: BatchMaxDuration);
        var groupCt = watchdog.Token;

        var tasks = new Task[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            tasks[i] = Task.Run(async () =>
            {
                long totalBytes = 0;
                foreach (var f in item.Files)
                    totalBytes += f.Size;
                totalBytes = Math.Max(1, totalBytes);

                long receivedBytes = 0;
                var lastReportedPct = -1;

                void OnBytesDelta(long delta)
                {
                    var cur = Interlocked.Add(ref receivedBytes, delta);
                    if (onItemProgress is null)
                        return;

                    var pct = Math.Clamp((int)Math.Floor(Math.Max(0, cur) * 100.0 / totalBytes), 0, 99);
                    var prev = Volatile.Read(ref lastReportedPct);
                    if (pct != prev && Interlocked.CompareExchange(ref lastReportedPct, pct, prev) == prev)
                        onItemProgress(item, pct);
                }

                var ok = false;
                try
                {
                    ok = await DownloadItemCoreAsync(item, watchdog, OnBytesDelta, groupCt).ConfigureAwait(false);
                    if (ok)
                        onItemProgress?.Invoke(item, 100.0);
                }
                catch (OperationCanceledException)
                {
                    ok = false;
                }
                finally
                {
                    results[item.PrimaryPath] = ok;
                    onItemCompleted?.Invoke(item, ok);
                }
            }, CancellationToken.None);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return results;
    }

    private static async Task<bool> DownloadItemCoreAsync(
        OnlineResourceItem item,
        DownloadHealthWatchdog watchdog,
        Action<long>? onBytesDelta,
        CancellationToken ct)
    {
        var staged = new List<(string TempPath, string DestPath)>(item.Files.Count);
        try
        {
            foreach (var file in item.Files)
            {
                ct.ThrowIfCancellationRequested();

                var destPath = file.LocalPath;
                var dir = Path.GetDirectoryName(destPath);
                if (string.IsNullOrEmpty(dir))
                    return false;

                EnsureCacheDirectory(dir);
                var url = BuildResourceUrl(file.RelativePath);

                var bytes = await DownloadBytesWithReconnectAsync(
                    url, file.Size, MaxAssetBytes, watchdog, onBytesDelta, ct).ConfigureAwait(false);
                if (bytes is null || bytes.LongLength != file.Size)
                {
                    LogDebug($"asset size mismatch for {file.RelativePath}: expected={file.Size}, actual={(bytes?.LongLength ?? -1)}");
                    return false;
                }

                var actualSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                if (!string.Equals(actualSha, file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    LogDebug($"asset SHA-256 mismatch for {file.RelativePath}");
                    return false;
                }

                var tempPath = Path.Combine(dir, $".dl-{Guid.NewGuid():N}.tmp");
                await File.WriteAllBytesAsync(tempPath, bytes, ct).ConfigureAwait(false);
                staged.Add((tempPath, destPath));
            }

            foreach (var (tempPath, destPath) in staged)
            {
                ReflectionCanvasPath.EnsureNoReparsePoints(destPath);
                File.Move(tempPath, destPath, overwrite: true);
                ReflectionImageCache.Invalidate(destPath);
            }

            staged.Clear();
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogDebug($"asset download exception for {item.PrimaryPath}: {ex.GetType().Name}: {ex.Message}");
            System.Diagnostics.Trace.TraceWarning("OnlineResourceCatalogService: download failed for {0}: {1}",
                item.PrimaryPath, ex.Message);
            return false;
        }
        finally
        {
            foreach (var (tempPath, _) in staged)
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                    // best-effort cleanup of temp file
                }
            }
        }
    }

    /// <summary>
    /// Загрузка файла с автоматическим переподключением (до 4 попыток, backoff 500 → 1000 → 2000 мс)
    /// и докачкой через <c>Range: bytes=&lt;offset&gt;-</c> при обрыве установленного соединения (как в GlassSetup).
    /// </summary>
    private static async Task<byte[]?> DownloadBytesWithReconnectAsync(
        string url,
        long expectedSize,
        long maxBytes,
        DownloadHealthWatchdog watchdog,
        Action<long>? onBytesDelta,
        CancellationToken ct)
    {
        using var memory = new MemoryStream(expectedSize is > 0 and <= 4 * 1024 * 1024 ? (int)expectedSize : 0);
        long reportedBytes = 0;
        var rangeRestarted = false;
        var buffer = new byte[32768];

        void ResetPartialBuffer()
        {
            memory.SetLength(0);
            if (reportedBytes > 0)
            {
                onBytesDelta?.Invoke(-reportedBytes);
                reportedBytes = 0;
            }
        }

        for (var attempt = 0; attempt < MaxTransientAttempts; attempt++)
        {
            if (attempt > 0)
            {
                LogDebug($"reconnecting {url} (attempt {attempt + 1}/{MaxTransientAttempts}, offset={memory.Length})");
                await PauseTransientRetryAsync(attempt, ct).ConfigureAwait(false);
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                var resumeFrom = memory.Length;
                if (resumeFrom > 0)
                    request.Headers.Range = new RangeHeaderValue(resumeFrom, null);

                using var headersCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headersCts.CancelAfter(PerRequestHeadersTimeout);

                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headersCts.Token)
                    .ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && resumeFrom > 0 && !rangeRestarted)
                {
                    rangeRestarted = true;
                    ResetPartialBuffer();
                    attempt--; // Немедленный повтор с 0, как в GlassReleaseClient.
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    LogDebug($"asset HTTP {(int)response.StatusCode} {response.ReasonPhrase} for {url}");
                    if (IsTransientHttpStatus(response.StatusCode) && attempt + 1 < MaxTransientAttempts)
                        continue;
                    return null;
                }

                if (response.StatusCode == HttpStatusCode.OK && resumeFrom > 0)
                {
                    // Сервер проигнорировал Range и отдал файл с начала — сбрасываем буфер.
                    ResetPartialBuffer();
                    resumeFrom = 0;
                }
                else if (resumeFrom > 0 && response.StatusCode != HttpStatusCode.PartialContent)
                {
                    LogDebug($"unexpected status {(int)response.StatusCode} for Range request on {url}");
                    return null;
                }

                if (response.Content.Headers.ContentLength is { } contentLen
                    && resumeFrom + contentLen > maxBytes)
                {
                    return null;
                }

                watchdog.ReportActivity();
                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

                while (true)
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readCts.CancelAfter(PerReadChunkTimeout);

                    var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), readCts.Token)
                        .ConfigureAwait(false);
                    if (read == 0)
                        break;

                    if (memory.Length + read > maxBytes)
                        return null;

                    memory.Write(buffer, 0, read);
                    watchdog.ReportBytes(read);
                    reportedBytes += read;
                    onBytesDelta?.Invoke(read);
                }

                if (expectedSize > 0 && memory.Length != expectedSize)
                {
                    LogDebug($"truncated download for {url}: got={memory.Length}, expected={expectedSize}");
                    if (memory.Length > expectedSize)
                        ResetPartialBuffer();
                    if (attempt + 1 < MaxTransientAttempts)
                        continue;
                    return null;
                }

                return memory.Length > 0 ? memory.ToArray() : null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsTransientTransportException(ex, ct))
            {
                LogDebug($"download interrupted for {url} at offset={memory.Length}: {ex.GetType().Name}: {ex.Message}");
                if (attempt + 1 < MaxTransientAttempts)
                    continue;
                return null;
            }
        }

        return null;
    }

    private static Task PauseTransientRetryAsync(int attempt, CancellationToken ct)
    {
        // Экспоненциальная пауза 500 → 1000 → 2000 мс (как PauseTransientRetry в GlassReleaseClient).
        var shift = attempt is > 0 and < 4 ? attempt - 1 : 2;
        var delayMs = 500 << shift;
        return Task.Delay(delayMs, ct);
    }

    private static bool IsTransientHttpStatus(HttpStatusCode status) => status switch
    {
        HttpStatusCode.RequestTimeout => true,
        HttpStatusCode.TooManyRequests => true,
        HttpStatusCode.InternalServerError => true,
        HttpStatusCode.BadGateway => true,
        HttpStatusCode.ServiceUnavailable => true,
        HttpStatusCode.GatewayTimeout => true,
        _ => false
    };

    private static bool IsTransientTransportException(Exception ex, CancellationToken operationToken)
    {
        if (operationToken.IsCancellationRequested)
            return false;

        if (ex is OperationCanceledException or TimeoutException)
            return true;

        if (ex is IOException or AuthenticationException)
            return true;

        if (ex is HttpRequestException httpEx)
        {
            if (httpEx.InnerException is SocketException sock)
            {
                if (sock.SocketErrorCode == SocketError.ConnectionRefused)
                    return false;
                if (sock.SocketErrorCode is SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData
                    && !NetworkConnectivityService.IsInternetAvailable())
                {
                    return false;
                }
                return true;
            }

            if (httpEx.InnerException is IOException or AuthenticationException)
                return true;

            // Обрыв соединения, сброс HTTP/2 или TLS-канала — транзиентная ошибка.
            return httpEx.StatusCode is null || IsTransientHttpStatus(httpEx.StatusCode.Value);
        }

        return false;
    }

    public static string BuildResourceUrl(string relativePath)
    {
        if (!IsSafeRelativePath(relativePath))
            throw new InvalidDataException($"Unsafe resource path: {relativePath}");

        var escaped = string.Join("/", relativePath.Split('/').Select(Uri.EscapeDataString));
        return EffectiveResourcesBaseUrl + escaped;
    }

    public static bool TryParseCatalogJson(string jsonText, out OnlineResourceCatalog? catalog)
    {
        catalog = null;
        try
        {
            using var doc = JsonDocument.Parse(jsonText);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            if (!root.TryGetProperty("schemaVersion", out var schemaEl)
                || schemaEl.ValueKind != JsonValueKind.Number
                || schemaEl.GetInt32() != SupportedSchemaVersion)
            {
                return false;
            }

            if (!root.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
                return false;

            var items = new List<OnlineResourceItem>();
            var seenPrimaryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var itemEl in itemsEl.EnumerateArray())
            {
                if (itemEl.ValueKind != JsonValueKind.Object)
                    return false;

                var collectionStr = itemEl.TryGetProperty("collection", out var colEl) ? colEl.GetString() : null;
                if (!ThemeResourcePolicy.TryParseCollection(collectionStr, out var collection))
                    return false;

                var subCategory = itemEl.TryGetProperty("subCategory", out var subEl) && subEl.ValueKind == JsonValueKind.String
                    ? subEl.GetString() ?? string.Empty
                    : string.Empty;
                var title = itemEl.TryGetProperty("title", out var titleEl) ? titleEl.GetString() : null;
                var primaryPath = itemEl.TryGetProperty("primaryPath", out var primEl) ? primEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(title) || !IsSafeRelativePath(primaryPath))
                    return false;

                var expectedPrefix = ThemeResourcePolicy.GetFolderName(collection) + "/";
                if (!primaryPath!.StartsWith(expectedPrefix, StringComparison.Ordinal))
                    return false;

                if (!seenPrimaryPaths.Add(primaryPath))
                    return false;

                if (!itemEl.TryGetProperty("files", out var filesEl)
                    || filesEl.ValueKind != JsonValueKind.Array
                    || filesEl.GetArrayLength() == 0)
                {
                    return false;
                }

                var files = new List<OnlineResourceFile>();
                var hasPrimary = false;
                var hasLayout = false;

                foreach (var fileEl in filesEl.EnumerateArray())
                {
                    if (fileEl.ValueKind != JsonValueKind.Object)
                        return false;

                    var relPath = fileEl.TryGetProperty("path", out var pathEl) ? pathEl.GetString() : null;
                    var sha = fileEl.TryGetProperty("sha256", out var shaEl) ? shaEl.GetString() : null;
                    if (!IsSafeRelativePath(relPath)
                        || !relPath!.StartsWith(expectedPrefix, StringComparison.Ordinal)
                        || string.IsNullOrWhiteSpace(sha)
                        || !Sha256Pattern.IsMatch(sha))
                    {
                        return false;
                    }

                    if (!fileEl.TryGetProperty("size", out var sizeEl)
                        || sizeEl.ValueKind != JsonValueKind.Number
                        || !sizeEl.TryGetInt64(out var size)
                        || size <= 0
                        || size > MaxAssetBytes)
                    {
                        return false;
                    }

                    if (string.Equals(relPath, primaryPath, StringComparison.Ordinal))
                        hasPrimary = true;
                    if (string.Equals(relPath, primaryPath + ".layout", StringComparison.OrdinalIgnoreCase))
                        hasLayout = true;

                    files.Add(new OnlineResourceFile
                    {
                        RelativePath = relPath,
                        Sha256 = sha.ToLowerInvariant(),
                        Size = size
                    });
                }

                if (!hasPrimary)
                    return false;
                if (collection == ThemeResourceCollection.AtlasTheme && !hasLayout)
                    return false;

                items.Add(new OnlineResourceItem
                {
                    Collection = collection,
                    SubCategory = subCategory,
                    Title = title.Trim(),
                    PrimaryPath = primaryPath,
                    Files = files
                });
            }

            catalog = new OnlineResourceCatalog
            {
                SchemaVersion = SupportedSchemaVersion,
                Items = items
            };
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static HashSet<string> ReadIgnoreSet(ThemeResourceCollection collection)
    {
        lock (IgnoreGate)
            return ReadIgnoreSetUnlocked(collection);
    }

    private static HashSet<string> ReadIgnoreSetUnlocked(ThemeResourceCollection collection)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var path = ThemeResourcePolicy.GetIgnoreFilePath(collection);
            if (!File.Exists(path))
                return set;

            foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                var line = raw.Trim();
                if (line.Length > 0 && !line.StartsWith('#'))
                    set.Add(NormalizeIgnoreKey(line));
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("OnlineResourceCatalogService: failed to read .ignore for {0}: {1}",
                collection, ex.Message);
        }

        return set;
    }

    private static void WriteIgnoreSetUnlocked(ThemeResourceCollection collection, HashSet<string> set)
    {
        var path = ThemeResourcePolicy.GetIgnoreFilePath(collection);
        if (set.Count == 0)
        {
            if (File.Exists(path))
                File.Delete(path);
            return;
        }

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            EnsureCacheDirectory(dir);

        var sorted = set.OrderBy(static s => s, StringComparer.OrdinalIgnoreCase);
        var bytes = Encoding.UTF8.GetBytes(string.Join("\n", sorted) + "\n");
        WriteFileAtomic(path, bytes);
    }

    private static string NormalizeIgnoreKey(string relativePath) =>
        relativePath.Trim().Replace('\\', '/').ToLowerInvariant();

    private static SyncStateFile ReadSyncState()
    {
        try
        {
            var path = SyncStateFilePath;
            if (!File.Exists(path))
                return new SyncStateFile();

            var text = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<SyncStateFile>(text) ?? new SyncStateFile();
        }
        catch
        {
            return new SyncStateFile();
        }
    }

    private static void WriteSyncState(SyncStateFile state)
    {
        try
        {
            EnsureCacheDirectory(PlatformPaths.OnlineResourcesCacheDirectory);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(state, new JsonSerializerOptions { WriteIndented = true });
            WriteFileAtomic(SyncStateFilePath, bytes);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("OnlineResourceCatalogService: failed to write sync-state.json: {0}", ex.Message);
        }
    }

    private static void EnsureCacheDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        ReflectionCanvasPath.EnsureNoReparsePoints(directory);
    }

    private static void WriteFileAtomic(string destinationPath, byte[] content)
    {
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            EnsureCacheDirectory(dir);

        var tempPath = Path.Combine(dir ?? PlatformPaths.OnlineResourcesCacheDirectory, $".tmp-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllBytes(tempPath, content);
            ReflectionCanvasPath.EnsureNoReparsePoints(destinationPath);
            File.Move(tempPath, destinationPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // best-effort cleanup
            }
        }
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static async Task<byte[]?> ReadBoundedBytesAsync(
        HttpContent content,
        long maxBytes,
        DownloadHealthWatchdog? watchdog,
        CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } expected && expected > maxBytes)
            return null;

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[16384];
        long total = 0;

        while (true)
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(PerReadChunkTimeout);

            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), readCts.Token).ConfigureAwait(false);
            if (read == 0)
                break;

            total += read;
            if (total > maxBytes)
                return null;

            memory.Write(buffer, 0, read);
            watchdog?.ReportBytes(read);
        }

        return memory.Length > 0 ? memory.ToArray() : null;
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = ConnectTimeout,
            MaxConnectionsPerServer = 64,
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        })
        {
            // Пооперационные таймауты (заголовки, чтение чанков) и адаптивный DownloadHealthWatchdog
            // управляют отменой через CancellationToken, не обрывая живой поток на большом файле.
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("GlassSettings", "1.0"));
        return client;
    }
}
