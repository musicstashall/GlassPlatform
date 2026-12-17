using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Xml.Linq;
using Windows.ApplicationModel;
using Windows.Management.Deployment;

namespace GlassSettings.Services;

public sealed record WinDbgInstallInfo(
    bool IsInstalled,
    string? Version,
    string? InstallRoot,
    string? CdbX64Path,
    string? CdbX86Path,
    bool IsStorePackage)
{
    public string? SelectCdbForArchitecture(bool dumpIs64Bit)
    {
        if (dumpIs64Bit)
            return CdbX64Path ?? CdbX86Path;
        return CdbX86Path ?? CdbX64Path;
    }
}

public enum WinDbgInstallStage
{
    Checking,
    FetchingManifest,
    Downloading,
    Verifying,
    Installing,
    Completed,
    Failed,
    Cancelled
}

public readonly record struct WinDbgInstallProgress(
    WinDbgInstallStage Stage,
    double Percent,
    long BytesDownloaded,
    long? TotalBytes,
    string? Detail = null);

public sealed record WinDbgInstallResult(
    bool Succeeded,
    bool Cancelled,
    WinDbgInstallInfo Info,
    string? ErrorMessage = null);

/// <summary>
/// Поиск установленного WinDbg (Microsoft Store MSIX или Windows SDK Debuggers) и безопасная
/// автоматическая установка актуальной версии по официальному appinstaller-манифесту Microsoft.
/// </summary>
public static class WinDbgInstallerService
{
    public const string WinDbgPackageFamilyName = "Microsoft.WinDbg_8wekyb3d8bbwe";
    public const string OfficialAppInstallerUrl = "https://aka.ms/windbg/download";

    private const int MaxRedirects = 8;
    private const int MaxDownloadRetries = 3;
    private const int MaxRangeSegments = 4096;

    private static readonly SemaphoreSlim InstallGate = new(1, 1);

    private static readonly HttpClient Http = CreateHttpClient();

    /// <summary>
    /// Обнаруживает установленный <c>cdb.exe</c> без жёсткой привязки к версии пакета.
    /// </summary>
    public static WinDbgInstallInfo DetectInstalled()
    {
        var store = TryDetectStorePackage();
        if (store is not null)
            return store;

        var sdk = TryDetectWindowsSdkDebuggers();
        if (sdk is not null)
            return sdk;

        return new WinDbgInstallInfo(
            IsInstalled: false,
            Version: null,
            InstallRoot: null,
            CdbX64Path: null,
            CdbX86Path: null,
            IsStorePackage: false);
    }

    public static async Task<WinDbgInstallResult> InstallAsync(
        IProgress<WinDbgInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await InstallGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? tempBundlePath = null;
        try
        {
            progress?.Report(new WinDbgInstallProgress(WinDbgInstallStage.Checking, 0, 0, null));
            var existing = DetectInstalled();
            if (existing.IsInstalled)
            {
                progress?.Report(new WinDbgInstallProgress(WinDbgInstallStage.Completed, 100, 0, null, existing.Version));
                return new WinDbgInstallResult(true, false, existing);
            }

            // 1. Скачать официальный .appinstaller (только доверенные домены Microsoft).
            progress?.Report(new WinDbgInstallProgress(WinDbgInstallStage.FetchingManifest, 5, 0, null));
            var manifestXml = await FetchTrustedStringAsync(new Uri(OfficialAppInstallerUrl), cancellationToken)
                .ConfigureAwait(false);

            var bundleUri = ParseMainBundleUri(manifestXml);
            if (bundleUri is null || !IsTrustedMicrosoftDownloadUri(bundleUri))
            {
                return new WinDbgInstallResult(
                    false,
                    false,
                    existing,
                    "Official WinDbg manifest did not contain a trusted Microsoft package URL.");
            }

            // 2. Скачать .msixbundle во временный файл с динамическим watchdog и переподключением.
            var ext = Path.GetExtension(bundleUri.AbsolutePath);
            if (string.IsNullOrWhiteSpace(ext) || ext.Length > 16)
                ext = ".msixbundle";
            tempBundlePath = Path.Combine(Path.GetTempPath(), $"GlassSettings-WinDbg-{Guid.NewGuid():N}{ext}");

            await DownloadTrustedFileAsync(bundleUri, tempBundlePath, progress, cancellationToken)
                .ConfigureAwait(false);

            // 3. Проверка цифровой подписи Microsoft через WinVerifyTrust.
            progress?.Report(new WinDbgInstallProgress(WinDbgInstallStage.Verifying, 82, 0, null));
            var verifyHr = NativeHostInterop.VerifyAuthenticodeFile(tempBundlePath, out var signer);
            if (verifyHr < 0 || string.IsNullOrWhiteSpace(signer) ||
                !signer.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
            {
                return new WinDbgInstallResult(
                    false,
                    false,
                    existing,
                    $"WinDbg package signature verification failed (HR=0x{unchecked((uint)verifyHr):X8}, signer='{signer}').");
            }

            // 4. Установка через WinRT PackageManager.
            progress?.Report(new WinDbgInstallProgress(WinDbgInstallStage.Installing, 88, 0, null));
            var pm = new PackageManager();
            var op = pm.AddPackageAsync(new Uri(tempBundlePath), null, DeploymentOptions.None);
            op.Progress = (_, deployProgress) =>
            {
                var pct = 88.0 + (Math.Clamp(deployProgress.percentage, 0u, 100u) * 0.11);
                progress?.Report(new WinDbgInstallProgress(WinDbgInstallStage.Installing, pct, 0, null));
            };

            var deployResult = await op.AsTask(cancellationToken).ConfigureAwait(false);
            if (deployResult.ExtendedErrorCode is not null)
            {
                var msg = !string.IsNullOrWhiteSpace(deployResult.ErrorText)
                    ? deployResult.ErrorText
                    : deployResult.ExtendedErrorCode.Message;
                return new WinDbgInstallResult(false, false, DetectInstalled(), msg);
            }

            var installed = DetectInstalled();
            if (!installed.IsInstalled)
            {
                return new WinDbgInstallResult(
                    false,
                    false,
                    installed,
                    "WinDbg package installation completed, but cdb.exe could not be located.");
            }

            progress?.Report(new WinDbgInstallProgress(WinDbgInstallStage.Completed, 100, 0, null, installed.Version));
            return new WinDbgInstallResult(true, false, installed);
        }
        catch (OperationCanceledException)
        {
            progress?.Report(new WinDbgInstallProgress(WinDbgInstallStage.Cancelled, 0, 0, null));
            return new WinDbgInstallResult(false, true, DetectInstalled());
        }
        catch (Exception ex)
        {
            progress?.Report(new WinDbgInstallProgress(WinDbgInstallStage.Failed, 0, 0, null, ex.Message));
            return new WinDbgInstallResult(false, false, DetectInstalled(), ex.Message);
        }
        finally
        {
            TryDeleteQuietly(tempBundlePath);
            InstallGate.Release();
        }
    }

    internal static bool IsTrustedMicrosoftDownloadUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        var host = uri.Host;
        return host.Equals("aka.ms", StringComparison.OrdinalIgnoreCase)
            || host.Equals("microsoft.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".microsoft.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".azureedge.net", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".windowsupdate.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".msecnd.net", StringComparison.OrdinalIgnoreCase);
    }

    internal static Uri? ParseMainBundleUri(string manifestXml)
    {
        if (string.IsNullOrWhiteSpace(manifestXml))
            return null;

        try
        {
            var doc = XDocument.Parse(manifestXml);
            var root = doc.Root;
            if (root is null)
                return null;

            foreach (var elem in root.Descendants())
            {
                var local = elem.Name.LocalName;
                if (!local.Equals("MainBundle", StringComparison.OrdinalIgnoreCase) &&
                    !local.Equals("MainPackage", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var raw = elem.Attribute("Uri")?.Value?.Trim();
                if (!string.IsNullOrWhiteSpace(raw) && Uri.TryCreate(raw, UriKind.Absolute, out var uri))
                    return uri;
            }
        }
        catch
        {
        }

        return null;
    }

    private static WinDbgInstallInfo? TryDetectStorePackage()
    {
        try
        {
            var pm = new PackageManager();
            var candidates = new List<Package>();

            try
            {
                foreach (var pkg in pm.FindPackagesForUser(string.Empty, WinDbgPackageFamilyName))
                    candidates.Add(pkg);
            }
            catch
            {
            }

            if (candidates.Count == 0)
            {
                try
                {
                    foreach (var pkg in pm.FindPackages())
                    {
                        if (string.Equals(pkg.Id.FamilyName, WinDbgPackageFamilyName, StringComparison.OrdinalIgnoreCase))
                            candidates.Add(pkg);
                    }
                }
                catch
                {
                }
            }

            Package? best = null;
            foreach (var pkg in candidates)
            {
                if (best is null || CompareVersion(pkg.Id.Version, best.Id.Version) > 0)
                    best = pkg;
            }

            if (best is null)
                return null;

            string? installPath = null;
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            {
                try { installPath = best.InstalledPath; } catch { }
            }
            if (string.IsNullOrWhiteSpace(installPath))
            {
                try { installPath = best.InstalledLocation?.Path; } catch { }
            }
            if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
                return null;

            var cdbX64 = FindExistingFile(
                Path.Combine(installPath, "amd64", "cdb.exe"),
                Path.Combine(installPath, "x64", "cdb.exe"),
                Path.Combine(installPath, "cdb.exe"));
            var cdbX86 = FindExistingFile(
                Path.Combine(installPath, "x86", "cdb.exe"),
                Path.Combine(installPath, "cdbX86.exe"));

            if (cdbX64 is null && cdbX86 is null)
                return null;

            var v = best.Id.Version;
            var verStr = $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
            return new WinDbgInstallInfo(
                IsInstalled: true,
                Version: verStr,
                InstallRoot: installPath,
                CdbX64Path: cdbX64,
                CdbX86Path: cdbX86,
                IsStorePackage: true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"WinDbgInstallerService.TryDetectStorePackage failed: {ex.Message}");
            return null;
        }
    }

    private static WinDbgInstallInfo? TryDetectWindowsSdkDebuggers()
    {
        var roots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Windows Kits", "10", "Debuggers"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windows Kits", "10", "Debuggers"),
        };

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                continue;

            var cdbX64 = FindExistingFile(Path.Combine(root, "x64", "cdb.exe"));
            var cdbX86 = FindExistingFile(Path.Combine(root, "x86", "cdb.exe"));
            if (cdbX64 is null && cdbX86 is null)
                continue;

            var probe = cdbX64 ?? cdbX86!;
            PlatformModuleVersions.TryReadFileVersion(probe, out var ver);
            return new WinDbgInstallInfo(
                IsInstalled: true,
                Version: string.IsNullOrWhiteSpace(ver) ? "Windows SDK" : ver,
                InstallRoot: root,
                CdbX64Path: cdbX64,
                CdbX86Path: cdbX86,
                IsStorePackage: false);
        }

        return null;
    }

    private static async Task<string> FetchTrustedStringAsync(Uri initialUri, CancellationToken cancellationToken)
    {
        using var response = await SendWithTrustedRedirectsAsync(initialUri, 0, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var encodings = response.Content.Headers.ContentEncoding;
        if (encodings.Any(value => string.Equals(value, "gzip", StringComparison.OrdinalIgnoreCase)) ||
            encodings.Any(value => string.Equals(value, "deflate", StringComparison.OrdinalIgnoreCase)))
        {
            await using var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using Stream decoded = encodings.Any(value => string.Equals(value, "gzip", StringComparison.OrdinalIgnoreCase))
                ? new GZipStream(content, CompressionMode.Decompress, leaveOpen: true)
                : new DeflateStream(content, CompressionMode.Decompress, leaveOpen: true);
            using var reader = new StreamReader(decoded);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task DownloadTrustedFileAsync(
        Uri initialUri,
        string destinationPath,
        IProgress<WinDbgInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var state = new WinDbgBundleDownloadState();
        var attempt = 0;
        var rangeSegments = 0;

        void ReportProgress(long downloaded, long? totalBytes)
        {
            var pct = totalBytes is > 0
                ? 10.0 + Math.Clamp((double)downloaded / totalBytes.Value, 0.0, 1.0) * 70.0
                : 35.0;
            progress?.Report(new WinDbgInstallProgress(
                WinDbgInstallStage.Downloading,
                pct,
                downloaded,
                totalBytes));
        }

        while (attempt < MaxDownloadRetries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (state.Downloaded > 0 && (!File.Exists(destinationPath) || new FileInfo(destinationPath).Length != state.Downloaded))
                state.Reset();

            using var watchdog = new DownloadHealthWatchdog(
                cancellationToken,
                stallTimeout: TimeSpan.FromSeconds(25),
                warmupDuration: TimeSpan.FromSeconds(8),
                slowGraceTimeout: TimeSpan.FromSeconds(20),
                maxAbsoluteDuration: TimeSpan.FromMinutes(20),
                minBytesPerSecond: 16 * 1024);

            try
            {
                using var response = await SendWithTrustedRedirectsAsync(
                    initialUri, state.Downloaded, watchdog.Token, state.ETag, state.LastModified).ConfigureAwait(false);
                watchdog.ReportActivity();

                var action = state.PrepareResponse(response);
                if (action == WinDbgBundleDownloadState.ResponseAction.Complete)
                {
                    if (!File.Exists(destinationPath) || new FileInfo(destinationPath).Length != state.Downloaded)
                    {
                        state.Reset();
                        throw new IOException("WinDbg download file changed before completion.");
                    }
                    ReportProgress(state.Downloaded, state.TotalBytes);
                    return;
                }

                var resumed = action == WinDbgBundleDownloadState.ResponseAction.Resume;
                await using var netStream = await response.Content.ReadAsStreamAsync(watchdog.Token)
                    .ConfigureAwait(false);
                await using var fileStream = new FileStream(
                    destinationPath,
                    resumed ? FileMode.Open : FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    WinDbgBundleDownloadState.ReadBufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (resumed)
                {
                    if (fileStream.Length != state.Downloaded)
                    {
                        state.Reset();
                        throw new IOException("WinDbg download file changed while resuming.");
                    }
                    fileStream.Seek(state.Downloaded, SeekOrigin.Begin);
                }

                if (await state.CopyAsync(netStream, fileStream, watchdog.Token, watchdog.ReportBytes, ReportProgress)
                    .ConfigureAwait(false))
                {
                    return;
                }

                if (++rangeSegments >= MaxRangeSegments)
                    throw new InvalidOperationException("WinDbg download returned too many partial responses.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (InvalidOperationException)
            {
                // Size limits and untrusted redirects are permanent failures; never proceed to signature/install.
                throw;
            }
            catch (Exception ex)
            {
                var failure = ex is OperationCanceledException
                    ? new IOException($"WinDbg download timed out ({watchdog.CancelReason}).", ex)
                    : ex;
                if (attempt + 1 >= MaxDownloadRetries)
                    throw new IOException($"WinDbg download failed after {MaxDownloadRetries} attempts: {failure.Message}", failure);

                await Task.Delay(TimeSpan.FromSeconds(attempt + 1), cancellationToken).ConfigureAwait(false);
                attempt++;
            }
        }

        throw new IOException($"WinDbg download failed after {MaxDownloadRetries} attempts.");
    }

    private static async Task<HttpResponseMessage> SendWithTrustedRedirectsAsync(
        Uri startUri,
        long rangeStart,
        CancellationToken cancellationToken,
        EntityTagHeaderValue? etag = null,
        DateTimeOffset? lastModified = null)
    {
        var current = startUri;
        for (var i = 0; i <= MaxRedirects; i++)
        {
            if (!IsTrustedMicrosoftDownloadUri(current))
                throw new InvalidOperationException($"Blocked redirect to untrusted host '{current.Host}'.");

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            if (rangeStart > 0)
            {
                request.Headers.Range = new RangeHeaderValue(rangeStart, null);
                if (etag is { IsWeak: false })
                    request.Headers.IfRange = new RangeConditionHeaderValue(etag);
                else if (lastModified.HasValue)
                    request.Headers.IfRange = new RangeConditionHeaderValue(lastModified.Value);
            }

            var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            var code = (int)response.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } loc)
            {
                var next = loc.IsAbsoluteUri ? loc : new Uri(current, loc);
                response.Dispose();
                current = next;
                continue;
            }

            return response;
        }

        throw new InvalidOperationException("Too many redirects while downloading WinDbg.");
    }

    private static int CompareVersion(PackageVersion a, PackageVersion b)
    {
        if (a.Major != b.Major) return a.Major.CompareTo(b.Major);
        if (a.Minor != b.Minor) return a.Minor.CompareTo(b.Minor);
        if (a.Build != b.Build) return a.Build.CompareTo(b.Build);
        return a.Revision.CompareTo(b.Revision);
    }

    private static string? FindExistingFile(params string[] candidates)
    {
        foreach (var path in candidates)
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                return path;
        }

        return null;
    }

    private static void TryDeleteQuietly(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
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
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };
        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("GlassSettings/2.0");
        client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("identity");
        return client;
    }
}
