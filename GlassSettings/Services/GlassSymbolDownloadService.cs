using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GlassSettings.Core.Platform;

namespace GlassSettings.Services;

public sealed record GlassSymbolModuleEvidence(string Status, string? Source = null, string? Detail = null);

public sealed record GlassSymbolPrepareResult(
    int RequestedModules,
    int AlreadyCachedCount,
    int ExtractedFromLocalCount,
    int DownloadedFromReleaseCount,
    string? DownloadedReleaseTag,
    IReadOnlyList<string> MissingModules,
    string? DiagnosticNote,
    IReadOnlyDictionary<string, GlassSymbolModuleEvidence>? Modules = null)
{
    public static GlassSymbolPrepareResult NotNeeded { get; } = new(0, 0, 0, 0, null, [], null);

    public int ResolvedCount => RequestedModules - MissingModules.Count;

    public string? FormatShortSummary()
    {
        if (RequestedModules <= 0)
            return null;

        if (MissingModules.Count == 0)
        {
            if (DownloadedFromReleaseCount > 0 && !string.IsNullOrWhiteSpace(DownloadedReleaseTag))
                return $"GlassPlatform PDB cache {ResolvedCount}/{RequestedModules} ({DownloadedReleaseTag})";
            if (ExtractedFromLocalCount > 0)
                return $"GlassPlatform PDB cache {ResolvedCount}/{RequestedModules} (local archive)";
            return $"GlassPlatform PDB cache {ResolvedCount}/{RequestedModules} (cached)";
        }

        var missing = string.Join(", ", MissingModules);
        if (!string.IsNullOrWhiteSpace(DiagnosticNote))
            return $"GlassPlatform PDB cache {ResolvedCount}/{RequestedModules} (not verified by service: {missing}; {DiagnosticNote})";
        return $"GlassPlatform PDB cache {ResolvedCount}/{RequestedModules} (not verified by service: {missing})";
    }
}

/// <summary>
/// Получает и кэширует PDB-символы модулей GlassPlatform в общесистемный кэш
/// <c>%SystemDrive%\Symbols\&lt;PdbName&gt;\&lt;PdbId&gt;\&lt;PdbName&gt;</c> (формат SymSrv).
/// Покрывает ровно 7 нативных модулей: 6 модулей платформы + <c>GlassSettings.Native.dll</c>
/// (без <c>GlassShellExt</c> и <c>GlassShellHost</c>).
/// </summary>
public static class GlassSymbolDownloadService
{
    private const string ReleaseDownloadPrefix =
        "https://github.com/musicstashall/GlassPlatform/releases/download/";

    private const string LatestCatalogUrl =
        "https://github.com/musicstashall/GlassPlatform/releases/latest/download/version.json";

    private const int MaxCatalogBytes = 1024 * 1024;
    private const long MinZipBytes = 512;
    private const long MaxZipBytes = 256L * 1024 * 1024;
    private const long MaxSinglePdbBytes = 256L * 1024 * 1024;
    private const int CatalogTimeoutSeconds = 10;
    private const int DownloadTimeoutSeconds = 60;
    private const int LockWaitTimeoutMs = 30_000;

    // The fixed-width escape keeps the following D and S out of the hex escape.
    private static readonly byte[] Msf7Magic =
        Encoding.ASCII.GetBytes("Microsoft C/C++ MSF 7.00\r\n\u001aDS\0\0\0");

    /// <summary>Ровно 7 нативных модулей, чьи PDB упаковываются в <c>GlassSymbols-{x64,x86}.zip</c>.</summary>
    public static readonly IReadOnlyList<string> PackagedModuleNames =
    [
        "GlassCompat.dll",
        "GlassCore.dll",
        "WndCompat.dll",
        "ExplorerCompat.dll",
        "TaskbarCompat.dll",
        "UICompat.dll",
        "GlassSettings.Native.dll",
    ];

    private static readonly HashSet<string> PackagedModuleSet = new(
        PackagedModuleNames,
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> PackagedPdbSet = new(
        PackagedModuleNames.Select(static name => Path.ChangeExtension(name, ".pdb")!),
        StringComparer.OrdinalIgnoreCase);

    private static readonly HttpClient Http = CreateHttpClient();

    private sealed record RequiredPdb(
        string ModuleName,
        string ModuleFullPath,
        string PdbFileName,
        string PdbId,
        string ProductVersion,
        string CachedPath);

    internal sealed record SymbolArchiveAsset(
        string Version,
        string FileName,
        string Url,
        string Sha256,
        long Size);

    private sealed record CatalogCandidate(
        string Url,
        string? TagLabel,
        bool IsLatestFallback);

    private sealed class ArchivePdbObservation
    {
        public bool Seen { get; set; }
        public bool Unreadable { get; set; }
        public bool CacheFailed { get; set; }
        public string? EntryFailure { get; set; }
        public HashSet<string> Ids { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record PdbArchiveExtraction(int ResolvedCount, IReadOnlyList<string> Diagnostics);

    /// <summary>
    /// Проверяет наличие PDB для модулей GlassPlatform из минидампа в <c>%SystemDrive%\Symbols</c>;
    /// при отсутствии пробует локальные PDB/архивы <c>GlassSymbols-{arch}.zip</c>, а при
    /// <paramref name="allowRemoteDownload"/> = <see langword="true"/> скачивает проверенный по SHA-256
    /// архив из соответствующего GitHub Release <c>v&lt;BundleVersion&gt;</c>.
    /// </summary>
    public static async Task<GlassSymbolPrepareResult> EnsureSymbolsForDumpAsync(
        MinidumpMetadata meta,
        bool allowRemoteDownload,
        CancellationToken cancellationToken,
        IProgress<CrashDumpAnalysisProgress>? progress = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var symbolProgress = new CrashDumpSymbolDownloadProgress(progress);
        var required = CollectRequiredModules(meta);
        if (required.Count == 0)
        {
            symbolProgress.Report(43, "CrashReportDialog_SymbolNone", transferActive: false);
            return GlassSymbolPrepareResult.NotNeeded;
        }

        var evidence = new Dictionary<string, GlassSymbolModuleEvidence>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<RequiredPdb>();
        var alreadyCached = 0;
        foreach (var item in required)
        {
            cancellationToken.ThrowIfCancellationRequested();
            symbolProgress.Report(25, "CrashReportDialog_SymbolCacheCheck", item.PdbFileName);
            if (IsValidCachedPdb(item.CachedPath, item.PdbId))
            {
                alreadyCached++;
                evidence[item.ModuleName] = new("matched", "symbol cache", "PDB GUID/Age matched");
                symbolProgress.Report(26, "CrashReportDialog_SymbolCached", item.PdbFileName);
            }
            else
                missing.Add(item);
        }

        if (missing.Count == 0)
        {
            symbolProgress.Report(43, "CrashReportDialog_SymbolReady", $"{alreadyCached}/{required.Count}", transferActive: false);
            return new GlassSymbolPrepareResult(
                RequestedModules: required.Count,
                AlreadyCachedCount: alreadyCached,
                ExtractedFromLocalCount: 0,
                DownloadedFromReleaseCount: 0,
                DownloadedReleaseTag: null,
                MissingModules: [],
                DiagnosticNote: null,
                Modules: evidence);
        }

        symbolProgress.Report(26, "CrashReportDialog_SymbolCacheLock");
        await using var cacheLock = await AcquireCacheLockAsync(cancellationToken).ConfigureAwait(false);
        if (cacheLock is null)
            symbolProgress.Report(26, "CrashReportDialog_SymbolCacheLockUnavailable");

        // Повторная проверка под блокировкой — параллельный воркер мог уже распаковать нужные PDB.
        var stillMissing = new List<RequiredPdb>(missing.Count);
        foreach (var item in missing)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsValidCachedPdb(item.CachedPath, item.PdbId))
            {
                alreadyCached++;
                evidence[item.ModuleName] = new("matched", "symbol cache", item.CachedPath);
                symbolProgress.Report(26, "CrashReportDialog_SymbolCached", item.PdbFileName);
            }
            else
                stillMissing.Add(item);
        }

        if (stillMissing.Count == 0)
        {
            symbolProgress.Report(43, "CrashReportDialog_SymbolReady", $"{alreadyCached}/{required.Count}", transferActive: false);
            return new GlassSymbolPrepareResult(
                RequestedModules: required.Count,
                AlreadyCachedCount: alreadyCached,
                ExtractedFromLocalCount: 0,
                DownloadedFromReleaseCount: 0,
                DownloadedReleaseTag: null,
                MissingModules: [],
                DiagnosticNote: null,
                Modules: evidence);
        }

        var arch = meta.Is64BitProcess ? "x64" : "x86";
        var extractedLocal = 0;

        // Шаг 1: соседние .pdb рядом с DLL на диске (например, на машине сборки/теста).
        symbolProgress.Report(27, "CrashReportDialog_SymbolAdjacent");
        extractedLocal += TryPopulateFromAdjacentPdbs(stillMissing, evidence, cancellationToken, symbolProgress);

        // Шаг 2: локальные архивы GlassSymbols-{arch}.zip (для тестовых/неопубликованных сборок и оффлайн-режима).
        if (stillMissing.Count > 0)
            extractedLocal += TryPopulateFromLocalArchives(arch, stillMissing, evidence, cancellationToken, symbolProgress);

        // Шаг 3: загрузка проверенного ZIP из GitHub Release (только если пользователь разрешил загрузку символов).
        var downloadedCount = 0;
        string? downloadedTag = null;
        string? diagnosticNote = null;

        if (stillMissing.Count > 0)
        {
            if (!allowRemoteDownload)
            {
                diagnosticNote = "remote symbol download disabled";
            }
            else
            {
                (downloadedCount, downloadedTag, diagnosticNote) =
                    await TryPopulateFromGitHubReleaseAsync(arch, stillMissing, evidence, cancellationToken, symbolProgress)
                        .ConfigureAwait(false);
            }
        }

        if (stillMissing.Count == 0)
            symbolProgress.Report(43, "CrashReportDialog_SymbolReady", $"{required.Count - stillMissing.Count}/{required.Count}", transferActive: false);
        else
            symbolProgress.Report(43, allowRemoteDownload ? "CrashReportDialog_SymbolMissing" : "CrashReportDialog_SymbolOfflineMissing",
                string.Join(", ", stillMissing.Select(static item => item.PdbFileName)), transferActive: false);

        return new GlassSymbolPrepareResult(
            RequestedModules: required.Count,
            AlreadyCachedCount: alreadyCached,
            ExtractedFromLocalCount: extractedLocal,
            DownloadedFromReleaseCount: downloadedCount,
            DownloadedReleaseTag: downloadedTag,
            MissingModules: stillMissing.Select(static m => m.PdbFileName).ToList(),
            DiagnosticNote: diagnosticNote,
            Modules: evidence);
    }

    private static List<RequiredPdb> CollectRequiredModules(MinidumpMetadata meta)
    {
        var result = new List<RequiredPdb>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in meta.Modules)
        {
            if (!PackagedModuleSet.Contains(mod.BaseName))
                continue;
            if (!SymbolCacheService.IsSafePdbFileName(mod.PdbFileName)
                || !SymbolCacheService.IsValidPdbId(mod.PdbId))
                continue;

            var pdbName = mod.PdbFileName!;
            if (!PackagedPdbSet.Contains(pdbName))
                continue;

            var pdbId = mod.PdbId!.ToUpperInvariant();
            var dedupKey = pdbName + "|" + pdbId;
            if (!seen.Add(dedupKey))
                continue;

            var cachedPath = SymbolCacheService.TryGetCachedPdbPath(pdbName, pdbId);
            if (cachedPath is null)
                continue;

            result.Add(new RequiredPdb(
                ModuleName: mod.BaseName,
                ModuleFullPath: mod.FullPath,
                PdbFileName: pdbName,
                PdbId: pdbId,
                ProductVersion: mod.ProductVersion,
                CachedPath: cachedPath));
        }

        return result;
    }

    private static int TryPopulateFromAdjacentPdbs(
        List<RequiredPdb> missing,
        Dictionary<string, GlassSymbolModuleEvidence> evidence,
        CancellationToken cancellationToken,
        CrashDumpSymbolDownloadProgress progress)
    {
        var resolved = 0;
        for (var i = missing.Count - 1; i >= 0; i--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = missing[i];
            if (string.IsNullOrWhiteSpace(item.ModuleFullPath))
                continue;

            try
            {
                var adjacentPdb = Path.ChangeExtension(item.ModuleFullPath, ".pdb");
                if (!IsRegularFile(adjacentPdb, MaxSinglePdbBytes))
                    continue;

                if (!TryReadPdbIdentity(adjacentPdb, out var actualId))
                {
                    evidence[item.ModuleName] = new("missing", "adjacent PDB", "PDB identity could not be read");
                    continue;
                }
                if (!string.Equals(actualId, item.PdbId, StringComparison.OrdinalIgnoreCase))
                {
                    evidence[item.ModuleName] = new("mismatch", "adjacent PDB", $"expected {item.PdbId}; found {actualId}");
                    progress.Report(27, "CrashReportDialog_SymbolMismatch", item.PdbFileName);
                    continue;
                }

                if (TryStorePdbAtomically(adjacentPdb, item.CachedPath))
                {
                    evidence[item.ModuleName] = new("matched", "adjacent PDB", "PDB GUID/Age matched");
                    progress.Report(27, "CrashReportDialog_SymbolAdjacentFound", item.PdbFileName);
                    missing.RemoveAt(i);
                    resolved++;
                }
            }
            catch
            {
                // Нефатально — переходим к следующему источнику.
            }
        }

        return resolved;
    }

    private static int TryPopulateFromLocalArchives(
        string arch,
        List<RequiredPdb> missing,
        Dictionary<string, GlassSymbolModuleEvidence> evidence,
        CancellationToken cancellationToken,
        CrashDumpSymbolDownloadProgress progress)
    {
        var zipName = $"GlassSymbols-{arch}.zip";
        progress.Report(28, "CrashReportDialog_SymbolLocalArchive", zipName);
        var candidates = new List<string>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
                return;
            try
            {
                var full = Path.GetFullPath(Path.Combine(dir, zipName));
                if (seenPaths.Add(full))
                    candidates.Add(full);
            }
            catch
            {
            }
        }

        AddCandidate(SymbolCacheService.GetCacheDirectory());
        foreach (var item in missing)
        {
            if (!string.IsNullOrWhiteSpace(item.ModuleFullPath))
            {
                try { AddCandidate(Path.GetDirectoryName(item.ModuleFullPath)); } catch { }
            }
        }
        try { AddCandidate(GlassMaintenanceSetupPaths.CurrentDirectory()); } catch { }
        AddCandidate(AppContext.BaseDirectory);
        try { AddCandidate(Path.GetDirectoryName(AppContext.BaseDirectory.TrimEnd('\\', '/'))); } catch { }

        var totalResolved = 0;
        foreach (var zipPath in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (missing.Count == 0)
                break;

            if (!IsRegularFile(zipPath, MaxZipBytes))
                continue;

            progress.Report(28, "CrashReportDialog_SymbolLocalArchiveFound", zipName);
            try
            {
                var extraction = ExtractPdbsFromZip(
                    zipPath,
                    missing,
                    indexAllVerifiedEntries: false,
                    cancellationToken,
                    evidence,
                    $"local archive ({Path.GetFileName(zipPath)})",
                    name => progress.Report(28, "CrashReportDialog_SymbolExtract", name));
                totalResolved += extraction.ResolvedCount;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Повреждённый локальный архив пропускаем и пробуем следующий источник.
            }
        }

        return totalResolved;
    }

    private static async Task<(int DownloadedCount, string? ReleaseTag, string? DiagnosticNote)>
        TryPopulateFromGitHubReleaseAsync(
            string arch,
            List<RequiredPdb> missing,
            Dictionary<string, GlassSymbolModuleEvidence> evidence,
            CancellationToken cancellationToken,
            CrashDumpSymbolDownloadProgress progress)
    {
        var expectedVersions = CollectExpectedBundleVersions(arch, missing);
        var candidates = BuildCatalogCandidates(expectedVersions);
        var triedArchiveDigests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var totalDownloaded = 0;
        string? matchedTag = null;
        string? lastNote = null;
        string? archiveNote = null;

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (missing.Count == 0)
                break;

            var label = candidate.TagLabel ?? "latest";
            progress.Report(29, "CrashReportDialog_SymbolCatalog", label);
            SymbolArchiveAsset? asset;
            string? fetchError;
            (asset, fetchError) = await TryFetchSymbolAssetFromCatalogAsync(
                candidate.Url,
                arch,
                cancellationToken).ConfigureAwait(false);

            if (asset is null)
            {
                lastNote ??= fetchError;
                progress.Report(29, "CrashReportDialog_SymbolCatalogUnavailable", label);
                continue;
            }

            if (candidate.IsLatestFallback && expectedVersions.Count > 0)
            {
                var normalizedAssetVer = NormalizeVersionKey(asset.Version);
                if (!expectedVersions.Contains(normalizedAssetVer))
                {
                    lastNote = $"release symbols not published for {string.Join("/", expectedVersions)}";
                    progress.Report(29, "CrashReportDialog_SymbolReleaseMismatch", label);
                    continue;
                }
            }

            if (!triedArchiveDigests.Add(asset.Sha256))
                continue;

            var tempZip = Path.Combine(
                Path.GetTempPath(),
                $"GlassSymbols-{arch}-{Guid.NewGuid():N}.zip");
            try
            {
                progress.StartDownload(asset.FileName, asset.Size);
                var (ok, downloadErr) = await TryDownloadAndVerifyZipAsync(
                    asset,
                    tempZip,
                    cancellationToken,
                    progress).ConfigureAwait(false);
                if (!ok)
                {
                    lastNote = downloadErr;
                    progress.Report(40, downloadErr == "symbol archive SHA-256 mismatch" ? "CrashReportDialog_SymbolVerifyFailed"
                        : "CrashReportDialog_SymbolDownloadFailed", asset.FileName, transferActive: false);
                    continue;
                }

                SymbolCacheService.TryEnsureCacheDirectoryReady();
                var extraction = ExtractPdbsFromZip(
                    tempZip,
                    missing,
                    indexAllVerifiedEntries: true,
                    cancellationToken,
                    evidence,
                    $"GitHub release {ExtractTagFromAssetUrl(asset.Url) ?? candidate.TagLabel ?? asset.Version}",
                    name => progress.Report(41, "CrashReportDialog_SymbolExtract", name));

                if (extraction.ResolvedCount > 0)
                {
                    totalDownloaded += extraction.ResolvedCount;
                    matchedTag ??= ExtractTagFromAssetUrl(asset.Url) ?? candidate.TagLabel ?? $"v{asset.Version}";
                }
                if (extraction.Diagnostics.Count > 0)
                {
                    var details = string.Join("; ", extraction.Diagnostics.Take(2));
                    if (extraction.Diagnostics.Count > 2)
                        details += $"; {extraction.Diagnostics.Count - 2} more";
                    archiveNote = $"archive {asset.Version}: {details}";
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastNote = ex.Message;
                progress.Report(40, "CrashReportDialog_SymbolDownloadFailed", asset.FileName, transferActive: false);
            }
            finally
            {
                progress.EndDownload();
                TryDeleteFile(tempZip);
            }
        }

        return (totalDownloaded, matchedTag, missing.Count == 0 ? null : archiveNote ?? lastNote);
    }

    private static HashSet<string> CollectExpectedBundleVersions(string arch, List<RequiredPdb> missing)
    {
        var versions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in missing)
        {
            if (TryParseBundleVersion(item.ProductVersion, out var major, out var minor, out var patch, out var build)
                && build > 0)
            {
                versions.Add($"{major}.{minor}.{patch}.{build}");
            }
        }

        if (versions.Count == 0)
        {
            var productId = arch == "x86" ? "platform32" : "platform64";
            if (GlassInstalledProducts.TryReadVersion(productId, out var installed)
                && TryParseBundleVersion(installed, out var major, out var minor, out var patch, out var build)
                && build > 0)
            {
                versions.Add($"{major}.{minor}.{patch}.{build}");
            }
        }

        return versions;
    }

    private static List<CatalogCandidate> BuildCatalogCandidates(HashSet<string> expectedVersions)
    {
        var list = new List<CatalogCandidate>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string url, string? tagLabel, bool isLatest)
        {
            if (seenUrls.Add(url))
                list.Add(new CatalogCandidate(url, tagLabel, isLatest));
        }

        foreach (var ver in expectedVersions)
        {
            if (!TryParseBundleVersion(ver, out var major, out var minor, out var patch, out var build) || build <= 0)
                continue;

            // Канонический формат тега комплекта из Invoke-GlassBundleSession.ps1 / Publish-GlassBundle.ps1:
            // v2.0.0.0137 (4-значное поле номера сборки).
            var paddedTag = $"v{major}.{minor}.{patch}.{build:0000}";
            Add($"{ReleaseDownloadPrefix}{paddedTag}/version.json", paddedTag, isLatest: false);

            var plainTag = $"v{major}.{minor}.{patch}.{build}";
            if (!string.Equals(plainTag, paddedTag, StringComparison.Ordinal))
                Add($"{ReleaseDownloadPrefix}{plainTag}/version.json", plainTag, isLatest: false);
        }

        Add(LatestCatalogUrl, null, isLatest: true);
        return list;
    }

    private static async Task<(SymbolArchiveAsset? Asset, string? Error)> TryFetchSymbolAssetFromCatalogAsync(
        string catalogUrl,
        string arch,
        CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(CatalogTimeoutSeconds));

        try
        {
            using var response = await Http.GetAsync(
                catalogUrl,
                HttpCompletionOption.ResponseHeadersRead,
                cts.Token).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
                return (null, "release catalog not found");

            if (!response.IsSuccessStatusCode)
                return (null, $"catalog HTTP {(int)response.StatusCode}");

            if (!IsHttpsUri(response.RequestMessage?.RequestUri))
                return (null, "non-HTTPS redirect rejected");

            var contentLength = response.Content.Headers.ContentLength;
            if (contentLength.HasValue && contentLength.Value > MaxCatalogBytes)
                return (null, "catalog exceeds size limit");

            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[16 * 1024];
            int n;
            while ((n = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + n > MaxCatalogBytes)
                    return (null, "catalog exceeds size limit");
                ms.Write(buf, 0, n);
            }

            ms.Position = 0;
            using var doc = await JsonDocument.ParseAsync(ms, cancellationToken: cts.Token).ConfigureAwait(false);
            if (!TryParseSymbolAssetFromCatalog(doc.RootElement, arch, out var asset))
                return (null, $"no symbols.{arch} entry in catalog");

            return (asset, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    internal static bool TryParseSymbolAssetFromCatalog(
        JsonElement root,
        string arch,
        out SymbolArchiveAsset? asset)
    {
        asset = null;
        if (root.ValueKind != JsonValueKind.Object)
            return false;
        if (!root.TryGetProperty("symbols", out var symbolsEl) || symbolsEl.ValueKind != JsonValueKind.Object)
            return false;
        if (!symbolsEl.TryGetProperty(arch, out var archEl) || archEl.ValueKind != JsonValueKind.Object)
            return false;

        var expectedFile = $"GlassSymbols-{arch}.zip";
        var version = archEl.TryGetProperty("version", out var vEl) ? vEl.GetString() : null;
        var file = archEl.TryGetProperty("file", out var fEl) ? fEl.GetString() : null;
        var url = archEl.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
        var sha256 = archEl.TryGetProperty("sha256", out var hEl) ? hEl.GetString() : null;
        if (!archEl.TryGetProperty("size", out var sEl) || sEl.ValueKind != JsonValueKind.Number || !sEl.TryGetInt64(out var size))
            return false;

        if (string.IsNullOrWhiteSpace(version)
            || file is null
            || !string.Equals(file, expectedFile, StringComparison.Ordinal)
            || !IsAllowedReleaseAssetUrl(url, expectedFile)
            || !IsLowerHexSha256(sha256)
            || size < MinZipBytes
            || size > MaxZipBytes)
        {
            return false;
        }

        asset = new SymbolArchiveAsset(version.Trim(), file, url!, sha256!, size);
        return true;
    }

    private static async Task<(bool Ok, string? Error)> TryDownloadAndVerifyZipAsync(
        SymbolArchiveAsset asset,
        string tempZipPath,
        CancellationToken cancellationToken,
        CrashDumpSymbolDownloadProgress progress)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(DownloadTimeoutSeconds));

        using var response = await Http.GetAsync(
            asset.Url,
            HttpCompletionOption.ResponseHeadersRead,
            cts.Token).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            return (false, $"symbol archive HTTP {(int)response.StatusCode}");

        if (!IsHttpsUri(response.RequestMessage?.RequestUri))
            return (false, "symbol archive redirected to non-HTTPS");

        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength.HasValue && (contentLength.Value > MaxZipBytes || contentLength.Value != asset.Size))
            return (false, "symbol archive size mismatch");

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long totalRead = 0;

        await using (var remote = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
        await using (var local = new FileStream(tempZipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
        {
            var buffer = new byte[128 * 1024];
            int n;
            while ((n = await remote.ReadAsync(buffer, cts.Token).ConfigureAwait(false)) > 0)
            {
                totalRead += n;
                if (totalRead > MaxZipBytes || totalRead > asset.Size)
                    return (false, "symbol archive exceeded declared size");

                hasher.AppendData(buffer, 0, n);
                await local.WriteAsync(buffer.AsMemory(0, n), cts.Token).ConfigureAwait(false);
                progress.Downloaded(totalRead);
            }
        }

        if (totalRead != asset.Size)
            return (false, "symbol archive download truncated");

        progress.Report(40, "CrashReportDialog_SymbolVerify", asset.FileName, transferActive: false);
        var actualHex = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        if (!CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(actualHex),
            Encoding.ASCII.GetBytes(asset.Sha256)))
        {
            return (false, "symbol archive SHA-256 mismatch");
        }

        return (true, null);
    }

    private static PdbArchiveExtraction ExtractPdbsFromZip(
        string zipPath,
        List<RequiredPdb> missing,
        bool indexAllVerifiedEntries,
        CancellationToken cancellationToken,
        Dictionary<string, GlassSymbolModuleEvidence>? evidence = null,
        string? source = null,
        Action<string>? onEntry = null)
    {
        var resolvedMissing = 0;
        var observations = new Dictionary<string, ArchivePdbObservation>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in missing)
        {
            if (!observations.ContainsKey(item.PdbFileName))
                observations.Add(item.PdbFileName, new ArchivePdbObservation());
        }

        using var archive = ZipFile.OpenRead(zipPath);

        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Строго плоское имя файла из белого списка 7 PDB (полная защита от Zip Slip).
            var fullName = entry.FullName;
            if (string.IsNullOrWhiteSpace(fullName)
                || fullName.Contains('/', StringComparison.Ordinal)
                || fullName.Contains('\\', StringComparison.Ordinal)
                || fullName.Contains("..", StringComparison.Ordinal))
            {
                continue;
            }

            if (!PackagedPdbSet.Contains(fullName) || !SymbolCacheService.IsSafePdbFileName(fullName))
                continue;

            observations.TryGetValue(fullName, out var observation);
            if (observation is not null)
                observation.Seen = true;
            if (!indexAllVerifiedEntries && observation is null)
                continue;

            onEntry?.Invoke(fullName);
            if (entry.Length <= 56 || entry.Length > MaxSinglePdbBytes)
            {
                if (observation is not null)
                    observation.EntryFailure = entry.Length <= 56 ? "PDB entry is too small" : "PDB entry exceeds size limit";
                continue;
            }

            var tempPdb = Path.Combine(
                Path.GetTempPath(),
                $"GlassPdb-{Guid.NewGuid():N}.pdb");
            try
            {
                var extracted = false;
                try
                {
                    extracted = ExtractEntryWithSizeCap(entry, tempPdb, MaxSinglePdbBytes, cancellationToken);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception)
                {
                    // A ZIP/entry read failure is not a verified GUID/Age mismatch.
                    if (observation is not null)
                        observation.EntryFailure = "PDB entry could not be extracted";
                }
                if (!extracted)
                {
                    if (observation is not null)
                        observation.EntryFailure ??= "PDB entry could not be extracted (size limit or truncated data)";
                    continue;
                }

                if (!TryReadPdbIdentity(tempPdb, out var actualPdbId))
                {
                    if (observation is not null)
                        observation.Unreadable = true;
                    if (evidence is not null)
                    {
                        foreach (var item in missing.Where(m => string.Equals(m.PdbFileName, fullName, StringComparison.OrdinalIgnoreCase)))
                            evidence[item.ModuleName] = new("missing", source, "PDB identity could not be read");
                    }
                    continue;
                }
                if (observation is not null)
                    observation.Ids.Add(actualPdbId);
                if (evidence is not null)
                {
                    foreach (var item in missing.Where(m => string.Equals(m.PdbFileName, fullName, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(m.PdbId, actualPdbId, StringComparison.OrdinalIgnoreCase)))
                    {
                        evidence[item.ModuleName] = new("mismatch", source, $"expected {item.PdbId}; found {actualPdbId}");
                    }
                }

                var matchedIdx = missing.FindIndex(m =>
                    string.Equals(m.PdbFileName, fullName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(m.PdbId, actualPdbId, StringComparison.OrdinalIgnoreCase));

                if (!indexAllVerifiedEntries && matchedIdx < 0)
                    continue;

                var destPath = SymbolCacheService.TryGetCachedPdbPath(fullName, actualPdbId);
                var stored = false;
                if (destPath is not null)
                {
                    try
                    {
                        stored = IsValidCachedPdb(destPath, actualPdbId) || TryStorePdbAtomically(tempPdb, destPath);
                    }
                    catch (Exception)
                    {
                        // Cache failure is distinct from a verified identity mismatch.
                    }
                }
                if (!stored)
                {
                    if (observation is not null && matchedIdx >= 0)
                        observation.CacheFailed = true;
                    continue;
                }
                if (matchedIdx >= 0)
                {
                    if (evidence is not null)
                        evidence[missing[matchedIdx].ModuleName] = new("matched", source, actualPdbId);
                    missing.RemoveAt(matchedIdx);
                    resolvedMissing++;
                }
            }
            finally
            {
                TryDeleteFile(tempPdb);
            }
        }

        return new PdbArchiveExtraction(resolvedMissing, FormatPdbArchiveDiagnostics(missing, observations));
    }

    private static List<string> FormatPdbArchiveDiagnostics(
        List<RequiredPdb> missing,
        IReadOnlyDictionary<string, ArchivePdbObservation> observations)
    {
        var details = new List<(int Priority, string Text)>();
        foreach (var item in missing)
        {
            if (!observations.TryGetValue(item.PdbFileName, out var observation) || !observation.Seen)
                details.Add((3, $"{item.PdbFileName}: absent from archive"));
            else if (observation.Ids.Contains(item.PdbId) && observation.CacheFailed)
                details.Add((1, $"{item.PdbFileName}: matching PDB could not be cached"));
            else if (observation.Ids.Count > 0 && !observation.Ids.Contains(item.PdbId))
            {
                var ids = observation.Ids.OrderBy(static id => id, StringComparer.OrdinalIgnoreCase).Take(2);
                details.Add((0, $"{item.PdbFileName}: GUID/Age differs (dump {item.PdbId}, archive {string.Join("/", ids)})"));
            }
            else if (observation.Unreadable)
                details.Add((2, $"{item.PdbFileName}: PDB identity could not be read"));
            else if (!string.IsNullOrWhiteSpace(observation.EntryFailure))
                details.Add((2, $"{item.PdbFileName}: {observation.EntryFailure}"));
            else
                details.Add((2, $"{item.PdbFileName}: no PDB identity was verified"));
        }
        return details.OrderBy(static item => item.Priority).Select(static item => item.Text).ToList();
    }

    private static bool ExtractEntryWithSizeCap(
        ZipArchiveEntry entry,
        string destTempPath,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        using var src = entry.Open();
        using var dst = new FileStream(destTempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024);
        var buf = new byte[128 * 1024];
        long total = 0;
        int n;
        while ((n = src.Read(buf, 0, buf.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            total += n;
            if (total > maxBytes)
                return false;
            dst.Write(buf, 0, n);
        }
        return total > 56;
    }

    /// <summary>
    /// Потоковый парсер MSF 7.00 PDB: читает только superblock, stream directory и 28-байтный
    /// заголовок PDB Info Stream (без загрузки всего PDB в память) и возвращает канонический
    /// <c>PdbId</c> (<c>32 hex GUID + hex Age</c>) в формате SymSrv.
    /// </summary>
    public static bool TryReadPdbIdentity(string pdbPath, out string pdbId)
    {
        pdbId = string.Empty;
        try
        {
            using var fs = new FileStream(pdbPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var len = fs.Length;
            if (len < 56)
                return false;

            var header = new byte[56];
            if (!ReadExact(fs, 0, header))
                return false;

            if (!header.AsSpan(0, Msf7Magic.Length).SequenceEqual(Msf7Magic))
                return false;

            var blockSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(32, 4));
            var numBlocks = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(40, 4));
            var dirBytes = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(44, 4));
            var blockMapAddr = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(52, 4));

            if (blockSize < 512 || blockSize > 65536 || (blockSize & (blockSize - 1)) != 0)
                return false;
            if ((long)numBlocks * blockSize > len || dirBytes < 12 || dirBytes > 64 * 1024 * 1024)
                return false;

            var dirBlocks = ((long)dirBytes + blockSize - 1) / blockSize;
            if (dirBlocks <= 0 || dirBlocks * 4 > blockSize || blockMapAddr >= numBlocks)
                return false;

            var mapBuf = new byte[dirBlocks * 4];
            if (!ReadExact(fs, (long)blockMapAddr * blockSize, mapBuf))
                return false;

            var directory = new byte[dirBytes];
            for (var i = 0; i < dirBlocks; i++)
            {
                var blockId = BinaryPrimitives.ReadUInt32LittleEndian(mapBuf.AsSpan(i * 4, 4));
                if (blockId >= numBlocks)
                    return false;

                var chunk = (int)Math.Min(blockSize, dirBytes - (long)i * blockSize);
                if (!ReadExact(fs, (long)blockId * blockSize, directory.AsSpan((int)((long)i * blockSize), chunk)))
                    return false;
            }

            var numStreams = BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(0, 4));
            if (numStreams < 2 || numStreams > (directory.LongLength - 4) / 4)
                return false;

            var listOffset = 4L + (long)numStreams * 4L;
            var stream0Size = BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(4, 4));
            if (stream0Size != uint.MaxValue)
                listOffset += (((long)stream0Size + blockSize - 1) / blockSize) * 4L;

            var stream1Size = BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(8, 4));
            if (stream1Size < 28 || stream1Size == uint.MaxValue)
                return false;

            if (listOffset + 4 > directory.LongLength)
                return false;

            var infoBlock = BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan((int)listOffset, 4));
            if (infoBlock >= numBlocks)
                return false;

            var infoHeader = new byte[28];
            if (!ReadExact(fs, (long)infoBlock * blockSize, infoHeader))
                return false;

            var age = BinaryPrimitives.ReadUInt32LittleEndian(infoHeader.AsSpan(8, 4));
            var guid = new Guid(infoHeader.AsSpan(12, 16));
            pdbId = guid.ToString("N").ToUpperInvariant() + age.ToString("X", CultureInfo.InvariantCulture);
            return SymbolCacheService.IsValidPdbId(pdbId);
        }
        catch
        {
            pdbId = string.Empty;
            return false;
        }
    }

    private static bool ReadExact(FileStream fs, long offset, Span<byte> destination)
    {
        if (offset < 0 || offset + destination.Length > fs.Length)
            return false;
        fs.Position = offset;
        var total = 0;
        while (total < destination.Length)
        {
            var n = fs.Read(destination[total..]);
            if (n <= 0)
                return false;
            total += n;
        }
        return true;
    }

    private static bool TryStorePdbAtomically(string sourceFilePath, string destPath)
    {
        string? stagedPath = null;
        try
        {
            SymbolCacheService.TryEnsureCacheDirectoryReady();
            var destDir = Path.GetDirectoryName(destPath);
            if (string.IsNullOrWhiteSpace(destDir))
                return false;

            Directory.CreateDirectory(destDir);
            stagedPath = Path.Combine(destDir, $".{Path.GetFileName(destPath)}.{Guid.NewGuid():N}.tmp");
            File.Copy(sourceFilePath, stagedPath, overwrite: true);
            File.Move(stagedPath, destPath, overwrite: true);
            stagedPath = null;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (stagedPath is not null)
                TryDeleteFile(stagedPath);
        }
    }

    private static bool IsValidCachedPdb(string path, string expectedPdbId)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists
                && (info.Attributes & FileAttributes.ReparsePoint) == 0
                && info.Length > 56
                && info.Length <= MaxSinglePdbBytes
                && TryReadPdbIdentity(path, out var actualPdbId)
                && string.Equals(actualPdbId, expectedPdbId, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsRegularFile(string? path, long maxBytes)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            var info = new FileInfo(path);
            return info.Exists
                && (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0
                && info.Length > 56
                && info.Length <= maxBytes;
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsAllowedReleaseAssetUrl(string? url, string expectedFileName)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !url.StartsWith(ReleaseDownloadPrefix, StringComparison.Ordinal))
            return false;

        var slash = url.IndexOf('/', ReleaseDownloadPrefix.Length);
        if (slash <= ReleaseDownloadPrefix.Length)
            return false;

        var filePart = url[(slash + 1)..];
        if (!string.Equals(filePart, expectedFileName, StringComparison.Ordinal))
            return false;

        var tag = url[ReleaseDownloadPrefix.Length..slash];
        if (tag.Length == 0 || tag.Length > 128 || tag.Contains("..", StringComparison.Ordinal))
            return false;

        foreach (var ch in tag)
        {
            if (ch is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '_' or '-'))
                return false;
        }

        return true;
    }

    private static string? ExtractTagFromAssetUrl(string url)
    {
        if (!url.StartsWith(ReleaseDownloadPrefix, StringComparison.Ordinal))
            return null;
        var slash = url.IndexOf('/', ReleaseDownloadPrefix.Length);
        return slash > ReleaseDownloadPrefix.Length ? url[ReleaseDownloadPrefix.Length..slash] : null;
    }

    private static bool IsLowerHexSha256(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 64)
            return false;
        foreach (var ch in value)
        {
            if (ch is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
                return false;
        }
        return true;
    }

    private static bool IsHttpsUri(Uri? uri) =>
        uri is not null && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    private static bool TryParseBundleVersion(
        string? text,
        out uint major,
        out uint minor,
        out uint patch,
        out uint build)
    {
        major = minor = patch = build = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var cleaned = text.Trim();
        if (cleaned.StartsWith('v') || cleaned.StartsWith('V'))
            cleaned = cleaned[1..];
        var cut = cleaned.IndexOfAny(['-', '+', ' ']);
        if (cut >= 0)
            cleaned = cleaned[..cut];

        var parts = cleaned.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || parts.Length > 4)
            return false;

        if (!uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out major)
            || !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minor)
            || !uint.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out patch))
            return false;

        if (parts.Length == 4
            && !uint.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out build))
            return false;

        return true;
    }

    private static string NormalizeVersionKey(string version) =>
        TryParseBundleVersion(version, out var major, out var minor, out var patch, out var build)
            ? $"{major}.{minor}.{patch}.{build}"
            : version.Trim();

    private static async Task<FileStream?> AcquireCacheLockAsync(CancellationToken cancellationToken)
    {
        var lockPath = Path.Combine(Path.GetTempPath(), "GlassPlatform.SymbolCache.lock");
        var deadline = Environment.TickCount64 + LockWaitTimeoutMs;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (Environment.TickCount64 < deadline)
            {
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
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
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(DownloadTimeoutSeconds + 15),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("GlassSettings");
        return client;
    }
}
