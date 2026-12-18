using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using GlassSettings.Core.Registry;

namespace GlassSettings.Services;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CrashReportDiagnosticSnapshot))]
[JsonSerializable(typeof(CrashReportModuleSymbolEvidence))]
[JsonSerializable(typeof(GlassCrashBreadcrumb))]
internal partial class CrashReportJsonContext : JsonSerializerContext { }

public sealed record CrashDumpReportSummary(
    string Engine,
    string SymbolMode,
    string ProcessDisplay,
    string ExceptionDisplay,
    string FaultingModuleDisplay,
    string LikelyOwner,
    bool GlassInFaultingStack,
    bool GlassLoadedInProcess,
    CrashReportDiagnosticSnapshot? Diagnostics = null);

public sealed record CrashDumpReportResult(
    bool Succeeded,
    bool Cancelled,
    string ReportText,
    CrashDumpReportSummary? Summary,
    string? ErrorMessage = null);

public sealed record CrashDumpWorkerRequest(
    string DumpPath,
    string OutputReportPath,
    string OutputMetaPath,
    CrashReportOptions Options);

/// <summary>
/// Гибридный генератор отчётов по минидампам: запускает изолированный дочерний воркер
/// (<c>GlassSettings.exe --analyze-dump ...</c>), который использует WinDbg <c>cdb.exe</c>
/// (при наличии) с прозрачным fallback на встроенный SEH-защищённый движок
/// <c>GlassSettings.Native.dll</c> (<c>StackWalkEx</c>) и объединяет результаты с
/// <c>MinidumpReader</c> (<c>RSDS</c>, <c>UnloadedModules</c>, user-stream <c>0x474C0001</c>,
/// <c>.managed.log</c>, системной информацией и редакцией путей).
/// </summary>
public static class CrashDumpReportService
{
    public const string WorkerArgFlag = "--analyze-dump";
    public const string AutoReportArgFlag = "--auto-report";
    public const string CheckUpdatesSilentArgFlag = "--check-updates-silent";

    private const string AutoReportMutexName = @"Local\GlassPlatform.AutoReport.Lock";
    private const int CdbTimeoutMs = 120_000;
    private const int WorkerTimeoutMs = 240_000;
    private const int MaxWindbgExcerptChars = 12 * 1024;
    private const int MaxManagedDiagnosticsChars = 8 * 1024;
    private const int MaxCdbErrorChars = 64 * 1024;
    private const long MaxHashBytes = 1024L * 1024 * 1024;
    private const long MaxCompanionBytes = CrashReportCompanion.MaxBytes;

    private static readonly Regex UserProfileSegmentRegex = new(
        @"(?i)(\\Users\\)([^\\\r\n]+)(\\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex CdbMarkerRegex = new(
        @"^[ \t]*(?:[0-9A-Fa-f]+:[0-9A-Fa-f]+>[ \t]*)?===GLASS_[A-Z_]+===[ \t]*\r?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline);
    private static readonly Regex CdbPromptRegex = new(
        @"^[0-9A-Fa-f]+:[0-9A-Fa-f]+>[ \t]*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CdbCommandRegex = new(
        @"^(?:\.echo\b|!analyze\b|!sym\b|!pe\b|!clrstack\b|\.loadby\b|\.ecxr\b|r(?:[ \t;]|$)|kP\b|u[ \t]+@(?:rip|eip)\b|~\*k\b|q(?:[ \t;]|$))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex CdbStackFrameRegex = new(
        @"^(?:#?[ \t]*[0-9A-Fa-f]{2,}[ \t]+(?:0x)?[0-9A-Fa-f`']{8,}[ \t]+\S|(?:0x)?[0-9A-Fa-f`']{8,}[ \t]+(?:0x)?[0-9A-Fa-f`']{8,}[ \t]+\S|\(Inline Function\)[ \t]+(?:0x)?[0-9A-Fa-f`'-]{8,}[ \t]+\S)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CdbFrameModuleRegex = new(
        @"(?:^|[ \t:])(?<module>[A-Za-z0-9_.-]+)(?:!|\+(?:0x)?[0-9A-Fa-f]+\b)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CdbNamedSymbolRegex = new(
        @"(?:^|[ \t:])(?<module>[A-Za-z_][A-Za-z0-9_.-]*)!(?<symbol>[^ \t\r\n:]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CdbGlassCrashSymbolRegex = new(
        @"(?:^|[ \t:])GlassCompat(?:\.dll)?!(?:`anonymous namespace'::|[^ \t()]*::)*(?<symbol>GlassVectoredDumpHandler|ExplorerCrashGuardFilter|TryWriteProcessMiniDump|BuildCrashSnapshot|TryReadSlotForPid|FindSlotByPid)(?=[+( \t]|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex NativeGlassCrashSymbolRegex = new(
        @"(?:^|::)(?<symbol>GlassVectoredDumpHandler|ExplorerCrashGuardFilter|TryWriteProcessMiniDump|BuildCrashSnapshot|TryReadSlotForPid|FindSlotByPid)(?=[+( \t]|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// Запускает изолированный анализ дампа в отдельном процессе <c>GlassSettings.exe --analyze-dump</c>.
    /// Падение или зависание <c>DbgHelp</c>/<c>cdb.exe</c> не затрагивает UI-процесс.
    /// </summary>
    public static async Task<CrashDumpReportResult> GenerateReportAsync(
        string dumpPath,
        CrashReportOptions options,
        IProgress<string>? statusProgress = null,
        CancellationToken cancellationToken = default,
        IProgress<CrashDumpAnalysisProgress>? analysisProgress = null)
    {
        if (!options.Enabled)
            return new CrashDumpReportResult(false, false, string.Empty, null, "Crash report generation is disabled.");
        if (cancellationToken.IsCancellationRequested)
            return new CrashDumpReportResult(false, true, string.Empty, null);
        if (string.IsNullOrWhiteSpace(dumpPath) || !File.Exists(dumpPath))
            return new CrashDumpReportResult(false, false, string.Empty, null, "Dump file not found.");

        if (CrashDumpIgnoreList.IsDumpFileIgnored(dumpPath))
            return new CrashDumpReportResult(false, false, string.Empty, null, "Process is in ignore list.");

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            // Крайний fallback на in-process, если ProcessPath недоступен.
            return await AnalyzeInProcessAsync(dumpPath, options, cancellationToken, analysisProgress).ConfigureAwait(false);
        }

        var token = Guid.NewGuid().ToString("N");
        var tempDir = Path.GetTempPath();
        var outReportPath = Path.Combine(tempDir, $"GlassCrashReport-{token}.txt");
        var outMetaPath = Path.Combine(tempDir, $"GlassCrashReport-{token}.meta.json");

        try
        {
            var starting = CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Worker);
            statusProgress?.Report("Starting isolated dump analysis worker...");
            analysisProgress?.Report(starting);

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add(WorkerArgFlag);
            psi.ArgumentList.Add(dumpPath);
            psi.ArgumentList.Add("--out");
            psi.ArgumentList.Add(outReportPath);
            psi.ArgumentList.Add("--meta");
            psi.ArgumentList.Add(outMetaPath);
            psi.ArgumentList.Add("--flags");
            psi.ArgumentList.Add(EncodeOptionsFlags(options).ToString(CultureInfo.InvariantCulture));

            using var proc = Process.Start(psi);
            if (proc is null)
                return new CrashDumpReportResult(false, false, string.Empty, null, "Failed to start dump analysis worker.");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(WorkerTimeoutMs);

            var stdoutTask = ReadWorkerProgressAsync(proc.StandardOutput, timeoutCts.Token, value =>
            {
                statusProgress?.Report(value.Detail ?? value.Stage.ToString());
                analysisProgress?.Report(value);
            });
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKillTree(proc);
                try { await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false); } catch { }
                if (cancellationToken.IsCancellationRequested)
                    return new CrashDumpReportResult(false, true, string.Empty, null);
                return new CrashDumpReportResult(false, false, string.Empty, null, "Dump analysis timed out after 240 seconds.");
            }

            string stderr = string.Empty;
            try { stderr = (await stderrTask.ConfigureAwait(false)).Trim(); } catch { }
            try { await stdoutTask.ConfigureAwait(false); } catch { }

            if (proc.ExitCode != 0 || !File.Exists(outReportPath))
            {
                var err = !string.IsNullOrWhiteSpace(stderr)
                    ? stderr
                    : $"Dump analysis worker exited with code {proc.ExitCode}.";
                return new CrashDumpReportResult(false, false, string.Empty, null, err);
            }

            var reportText = await File.ReadAllTextAsync(outReportPath, Encoding.UTF8, cancellationToken)
                .ConfigureAwait(false);
            CrashDumpReportSummary? summary = null;
            if (File.Exists(outMetaPath))
            {
                try
                {
                    var metaJson = await File.ReadAllTextAsync(outMetaPath, Encoding.UTF8, cancellationToken)
                        .ConfigureAwait(false);
                    summary = ParseSummaryJson(metaJson);
                }
                catch
                {
                }
            }

            analysisProgress?.Report(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Complete));
            return new CrashDumpReportResult(true, false, reportText, summary);
        }
        catch (OperationCanceledException)
        {
            return new CrashDumpReportResult(false, true, string.Empty, null);
        }
        catch (Exception ex)
        {
            return new CrashDumpReportResult(false, false, string.Empty, null, ex.Message);
        }
        finally
        {
            TryDeleteFile(outReportPath);
            TryDeleteFile(outMetaPath);
        }
    }

    private static async Task ReadWorkerProgressAsync(
        StreamReader reader, CancellationToken cancellationToken, Action<CrashDumpAnalysisProgress> onProgress)
    {
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (CrashDumpProgressProtocol.TryDecode(line, out var progress) && progress is not null)
                onProgress(progress);
        }
    }

    public static bool IsWorkerCommandLine(string[] args) =>
        args.Any(a => string.Equals(a, WorkerArgFlag, StringComparison.OrdinalIgnoreCase));

    public static bool TryParseAutoReportArgs(string[] args, out string? dumpPath)
    {
        dumpPath = null;
        var idx = Array.FindIndex(args, a => string.Equals(a, AutoReportArgFlag, StringComparison.OrdinalIgnoreCase));
        if (idx < 0 || idx + 1 >= args.Length)
            return false;

        var candidate = args[idx + 1]?.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
            return false;

        dumpPath = candidate;
        return true;
    }

    public static bool IsSilentUpdateCheckCommandLine(string[] args) =>
        args.Any(a => string.Equals(a, CheckUpdatesSilentArgFlag, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Headless-режим для хоста платформы (<c>GlassSettings.exe --auto-report &lt;dumpPath&gt;</c>):
    /// использует те же методы анализа (<see cref="AnalyzeInProcessAsync"/>), сохраняет отчёт в папку
    /// пользователя без подтверждений и отправляет уведомление в Панель уведомлений Windows.
    /// </summary>
    public static int ExecuteAutoReportRequest(string dumpPath)
    {
        try
        {
            var options = GlassSettingsRegistry.ReadCrashReportOptions();
            if (!options.Enabled || !options.AutoGenerateOnCrash)
                return 0;

            if (string.IsNullOrWhiteSpace(dumpPath) || !File.Exists(dumpPath))
                return 0;

            if (CrashDumpIgnoreList.IsDumpFileIgnored(dumpPath))
                return 0;

            var reportPath = ResolveAutoReportOutputPath(dumpPath);
            if (string.IsNullOrWhiteSpace(reportPath))
                return 1;

            using var mutex = new Mutex(initiallyOwned: false, name: AutoReportMutexName);
            var acquired = false;
            try
            {
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromMinutes(4));
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                if (!acquired)
                    return 3;

                // Повторная проверка после входа в критическую секцию (защита от дублей).
                options = GlassSettingsRegistry.ReadCrashReportOptions();
                if (!options.Enabled || !options.AutoGenerateOnCrash)
                    return 0;
                if (CrashDumpIgnoreList.IsDumpFileIgnored(dumpPath))
                    return 0;
                if (File.Exists(reportPath))
                    return 0;

                if (!WaitForDumpFileStable(dumpPath))
                    return 0;

                var result = AnalyzeInProcessAsync(dumpPath, options, CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
                if (!result.Succeeded || string.IsNullOrWhiteSpace(result.ReportText))
                {
                    Console.Error.WriteLine(result.ErrorMessage ?? "Auto crash report failed.");
                    return 2;
                }

                var targetDir = Path.GetDirectoryName(reportPath);
                if (!string.IsNullOrWhiteSpace(targetDir))
                    Directory.CreateDirectory(targetDir);

                WriteReportFileAtomicAsync(reportPath, result.ReportText, CancellationToken.None)
                    .GetAwaiter().GetResult();
                TryRemoveLegacyCompanion(reportPath);

                WindowsNotificationService.TryNotifyCrashReportGenerated(reportPath, result.Summary);
                return 0;
            }
            finally
            {
                if (acquired)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    /// <summary>
    /// Тихая проверка обновлений, запускаемая хостом платформы по расписанию
    /// (<c>GlassSettings.exe --check-updates-silent</c>), с отправкой Windows-уведомлений.
    /// </summary>
    public static int ExecuteSilentUpdateCheck()
    {
        try
        {
            if (!GlassSettingsRegistry.ReadWindowsNotificationsEnabled())
                return 0;

            ProductUpdateCoordinator.RunStartupAsync().GetAwaiter().GetResult();
            WindowsNotificationService.TryNotifyPendingUpdates();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static string ResolveAutoReportOutputPath(string dumpPath) =>
        CrashReportCatalog.GetReportFilePathForDump(dumpPath);

    private static bool WaitForDumpFileStable(string dumpPath)
    {
        long previousLength = -1;
        for (var i = 0; i < 12; i++)
        {
            if (!File.Exists(dumpPath))
                return false;

            try
            {
                using var fs = new FileStream(dumpPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var len = fs.Length;
                if (len >= 64 && len == previousLength)
                    return true;
                previousLength = len;
            }
            catch (IOException)
            {
                previousLength = -1;
            }

            Thread.Sleep(500);
        }

        return previousLength >= 64;
    }

    public static bool TryParseWorkerArgs(string[] args, out CrashDumpWorkerRequest? request)
    {
        request = null;
        var idx = Array.FindIndex(args, a => string.Equals(a, WorkerArgFlag, StringComparison.OrdinalIgnoreCase));
        if (idx < 0 || idx + 1 >= args.Length)
            return false;

        var dumpPath = args[idx + 1];
        string? outPath = null;
        string? metaPath = null;
        uint flags = EncodeOptionsFlags(GlassSettingsRegistry.ReadCrashReportOptions());

        for (var i = idx + 2; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--out", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                outPath = args[++i];
            else if (string.Equals(args[i], "--meta", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                metaPath = args[++i];
            else if (string.Equals(args[i], "--flags", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length &&
                     uint.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                flags = parsed;
        }

        if (string.IsNullOrWhiteSpace(dumpPath) || string.IsNullOrWhiteSpace(outPath))
            return false;

        request = new CrashDumpWorkerRequest(
            dumpPath,
            outPath,
            metaPath ?? string.Empty,
            DecodeOptionsFlags(flags));
        return true;
    }

    public static int ExecuteWorkerRequest(CrashDumpWorkerRequest request)
    {
        try
        {
            var progress = new CrashDumpProgressReporter(value =>
            {
                Console.Out.WriteLine(CrashDumpProgressProtocol.Encode(value));
                Console.Out.Flush();
            });
            var result = AnalyzeInProcessAsync(request.DumpPath, request.Options, CancellationToken.None, progress)
                .GetAwaiter()
                .GetResult();
            if (!result.Succeeded)
            {
                Console.Error.WriteLine(result.ErrorMessage ?? "Dump analysis failed.");
                return 2;
            }

            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            File.WriteAllText(request.OutputReportPath, result.ReportText, utf8NoBom);
            if (!string.IsNullOrWhiteSpace(request.OutputMetaPath) && result.Summary is not null)
                File.WriteAllText(request.OutputMetaPath, WriteSummaryJson(result.Summary), utf8NoBom);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    public static async Task<CrashDumpReportResult> AnalyzeInProcessAsync(
        string dumpPath,
        CrashReportOptions options,
        CancellationToken cancellationToken,
        IProgress<CrashDumpAnalysisProgress>? progress = null)
    {
        try
        {
            if (!options.Enabled)
                return new CrashDumpReportResult(false, false, string.Empty, null, "Crash report generation is disabled.");
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Metadata));
            var meta = MinidumpReader.Read(dumpPath);
            progress?.Report(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Symbols,
                options.AllowSymbolDownload ? "CrashReportDialog_DetailSymbolsRemote" : "CrashReportDialog_DetailSymbolsOffline"));
            var glassSymbols = await GlassSymbolDownloadService.EnsureSymbolsForDumpAsync(
                meta,
                options.AllowSymbolDownload,
                cancellationToken,
                progress).ConfigureAwait(false);
            var symbolPath = SymbolCacheService.BuildSymbolPath(options.AllowSymbolDownload);
            cancellationToken.ThrowIfCancellationRequested();

            progress?.Report(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.WinDbg,
                options.AllowWinDbgDownload ? "CrashReportDialog_DetailWinDbgDetect" : "CrashReportDialog_DetailWinDbgDisabled"));
            var winDbg = options.AllowWinDbgDownload
                ? WinDbgInstallerService.DetectInstalled()
                : null;
            var cdbPath = winDbg?.SelectCdbForArchitecture(meta.Is64BitProcess);

            CdbAnalysisData? cdbData = null;
            string? cdbFailureReason = null;

            if (!string.IsNullOrWhiteSpace(cdbPath))
            {
                progress?.Report(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.WinDbg, "CrashReportDialog_DetailWinDbgRun"));
                (cdbData, cdbFailureReason) = await TryRunCdbAsync(
                    cdbPath,
                    dumpPath,
                    symbolPath,
                    meta.Is64BitProcess,
                    options.IncludeExtendedContext && ShouldRequestManagedDiagnostics(meta),
                    meta.Modules.Any(m => m.BaseName.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase)),
                    cancellationToken,
                    progress).ConfigureAwait(false);
            }

            else
            {
                cdbFailureReason = options.AllowWinDbgDownload
                    ? "WinDbg permission enabled, but no installed cdb.exe was found"
                    : "WinDbg permission disabled";
                progress?.Report(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.WinDbg, options.AllowWinDbgDownload
                    ? "CrashReportDialog_DetailWinDbgMissing" : "CrashReportDialog_DetailWinDbgDisabled"));
            }

            NativeAnalysisData? nativeData = null;
            string? nativeFailureReason = null;
            var needNative = cdbData is null || cdbData.StackFrameCount - cdbData.InlineStackFrameCount == 0
                || (options.IncludeExtendedContext && (!meta.Is64BitProcess || cdbData.StackFrameCount - cdbData.InlineStackFrameCount < 4));

            if (needNative)
            {
                progress?.Report(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Native, "CrashReportDialog_DetailNativeRun"));
                var nativeProgress = new CrashDumpDebuggerProgress(progress, CrashDumpAnalysisStage.Native);
                var nativeHr = NativeHostInterop.AnalyzeCrashDumpNative(
                    dumpPath,
                    symbolPath,
                    options.AllowSymbolDownload,
                    out var nativeJson,
                    (kind, current, total, name) => nativeProgress.ReportNative(kind, current, total, name, options.AllowSymbolDownload));
                if (nativeHr >= 0 && !string.IsNullOrWhiteSpace(nativeJson))
                    nativeData = ParseNativeJson(nativeJson);

                if (nativeData is null)
                {
                    var nativeNote = nativeHr < 0
                        ? $"Native DbgHelp fallback failed (HRESULT 0x{nativeHr:X8})."
                        : "Native DbgHelp fallback returned no usable data.";
                    nativeFailureReason = nativeNote;
                    cdbFailureReason = string.IsNullOrWhiteSpace(cdbFailureReason)
                        ? nativeNote
                        : $"{cdbFailureReason}; {nativeNote}";
                }
            }

            else
                progress?.Report(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Native, "CrashReportDialog_DetailNativeSkip"));

            if (cdbData is not null && cdbData.StackFrameCount - cdbData.InlineStackFrameCount == 0)
            {
                const string stackNote = "cdb.exe returned no usable faulting stack";
                cdbFailureReason = string.IsNullOrWhiteSpace(cdbFailureReason)
                    ? stackNote
                    : $"{stackNote}; {cdbFailureReason}";
            }

            var engineName = cdbData is not null
                ? $"WinDbg cdb.exe ({winDbg?.Version ?? "unknown"})" +
                  (cdbData.StackFrameCount - cdbData.InlineStackFrameCount == 0 && nativeData is { FaultingStack.Count: > 0 }
                      ? " + Built-in DbgHelp StackWalkEx" : string.Empty)
                : nativeData is not null
                    ? "Built-in DbgHelp StackWalkEx"
                    : "Minidump metadata only";

            var symbolMode = DescribeSymbolMode(options.AllowSymbolDownload, symbolPath, glassSymbols, cdbData, meta.Modules);
            progress?.Report(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Managed,
                options.IncludeExtendedContext ? "CrashReportDialog_DetailManagedCheck" : "CrashReportDialog_DetailManagedDisabled"));
            var managedLog = options.IncludeExtendedContext
                ? ManagedCrashLogger.TryReadSidecarForDump(dumpPath)
                : null;

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Formatting));
            var (reportText, summary) = FormatUnifiedReport(
                meta,
                options,
                engineName,
                symbolMode,
                cdbData,
                cdbFailureReason,
                nativeData,
                managedLog,
                glassSymbols,
                nativeFailureReason,
                needNative);

            if (options.RedactUserPaths)
            {
                reportText = RedactSensitivePaths(reportText);
                summary = RedactSummaryPaths(summary);
            }

            reportText = NormalizeLineEndings(reportText);
            progress?.Report(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Complete));
            return new CrashDumpReportResult(true, false, reportText, summary);
        }
        catch (OperationCanceledException)
        {
            return new CrashDumpReportResult(false, true, string.Empty, null);
        }
        catch (Exception ex)
        {
            return new CrashDumpReportResult(false, false, string.Empty, null, ex.Message);
        }
    }

    public static string GetDefaultReportFilePath(string dumpPath) =>
        CrashReportCatalog.GetReportFilePathForDump(dumpPath);

    internal static async Task WriteReportFileAtomicAsync(string reportPath, string reportText, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(reportPath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);
        var temp = reportPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, reportText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken)
                .ConfigureAwait(false);
            File.Move(temp, reportPath, overwrite: true);
        }
        finally { TryDeleteFile(temp); }
    }

    /// <summary>Removes only the old v1 companion owned by the saved text report; it is not a report artifact.</summary>
    internal static void TryRemoveLegacyCompanion(string reportPath) => CrashReportCompanion.TryRemove(reportPath);

    internal static CrashDumpReportSummary? TryReadCompanionSummary(string reportPath)
    {
        try
        {
            var path = CrashReportCatalog.GetCompanionJsonPath(reportPath);
            if (!File.Exists(path) || new FileInfo(path).Length > MaxCompanionBytes)
                return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            var owner = CrashReportCompanion.TryReadOwner(root);
            if (owner is null || !string.Equals(owner, Path.GetFileName(reportPath), StringComparison.OrdinalIgnoreCase))
                return null;
            return root.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.Object
                ? ParseSummaryJson(summary.GetRawText()) : null;
        }
        catch { return null; }
    }

    internal static string? TryReadCompanionReportFile(string companionPath) => CrashReportCompanion.TryReadOwner(companionPath);

    internal static string NormalizeLineEndings(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Replace("\n", "\r\n", StringComparison.Ordinal);

    internal static string RedactSensitivePaths(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
            text = text.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);

        var userName = Environment.UserName;
        if (!string.IsNullOrWhiteSpace(userName) && userName.Length >= 2)
        {
            text = UserProfileSegmentRegex.Replace(text, "$1%USERNAME%$3");
        }

        return text;
    }

    internal static uint EncodeOptionsFlags(CrashReportOptions o)
    {
        uint f = 0;
        if (o.Enabled) f |= 1u << 0;
        if (o.AllowWinDbgDownload) f |= 1u << 1;
        if (o.AllowSymbolDownload) f |= 1u << 2;
        if (o.AutoGenerateOnCrash) f |= 1u << 3;
        if (o.IncludeSystemInfo) f |= 1u << 4;
        if (o.IncludeModules) f |= 1u << 5;
        if (o.IncludeExtendedContext) f |= 1u << 6;
        if (o.RedactUserPaths) f |= 1u << 7;
        return f;
    }

    internal static CrashReportOptions DecodeOptionsFlags(uint f) => new(
        Enabled: (f & (1u << 0)) != 0,
        AllowWinDbgDownload: (f & (1u << 1)) != 0,
        AllowSymbolDownload: (f & (1u << 2)) != 0,
        AutoGenerateOnCrash: (f & (1u << 3)) != 0,
        IncludeSystemInfo: (f & (1u << 4)) != 0,
        IncludeModules: (f & (1u << 5)) != 0,
        IncludeExtendedContext: (f & (1u << 6)) != 0,
        RedactUserPaths: (f & (1u << 7)) != 0);

    private static string DescribeSymbolMode(
        bool allowRemote,
        string symbolPath,
        GlassSymbolPrepareResult? glassSymbols,
        CdbAnalysisData? cdb,
        IReadOnlyList<MinidumpModuleInfo> modules)
    {
        var cacheDir = SymbolCacheService.GetCacheDirectory();
        var baseMode = allowRemote
            ? $"Microsoft Symbol Server + GlassPlatform ({cacheDir})"
            : !string.IsNullOrWhiteSpace(symbolPath)
                ? $"Local symbol cache only ({cacheDir})"
                : "Offline (no symbol cache)";

        var glassNote = glassSymbols?.FormatShortSummary();
        var mode = string.IsNullOrWhiteSpace(glassNote) ? baseMode : $"{baseMode}; {glassNote}";
        var namedGlass = GetCdbNamedGlassModules(cdb, modules);
        return namedGlass.Count == 0
            ? mode
            : $"{mode}; cdb named Glass symbols: {string.Join(", ", namedGlass)} (source not verified)";
    }

    private sealed class CdbAnalysisData
    {
        public string RawAnalyzeExcerpt { get; set; } = string.Empty;
        public string? FailureBucketId { get; set; }
        public string? ImageName { get; set; }
        public string? ModuleName { get; set; }
        public string? SymbolName { get; set; }
        public List<string> RegistersLines { get; } = [];
        public List<string> FaultingStackLines { get; } = [];
        public List<string> DisasmLines { get; } = [];
        public List<string> GlassThreadBlocks { get; } = [];
        public List<string> ManagedLines { get; } = [];
        public bool ManagedDiagnosticsRequested { get; set; }
        public string ManagedDiagnosticsStatus { get; set; } = "not requested";
        public string? FaultingStackWarning { get; set; }
        public int StackFrameCount => FaultingStackLines.Count(IsCdbStackFrame);
        public int InlineStackFrameCount => FaultingStackLines.Count(IsCdbInlineFrame);
    }

    private static async Task<(CdbAnalysisData? Data, string? Error)> TryRunCdbAsync(
        string cdbPath,
        string dumpPath,
        string symbolPath,
        bool is64BitDump,
        bool managedDiagnostics,
        bool coreClr,
        CancellationToken cancellationToken,
        IProgress<CrashDumpAnalysisProgress>? progress = null)
    {
        var disasmCmd = is64BitDump ? "u @rip-8 L8" : "u @eip-8 L8";
        string? scriptPath = null;

        try
        {
            // .echo consumes the remainder of its command line in cdb. A physical
            // line per command avoids turning every subsequent command into echo text.
            scriptPath = Path.Combine(Path.GetTempPath(), $"GlassCdb-{Guid.NewGuid():N}.txt");
            var commands = new List<string>
            {
                "!sym noisy",
                ".echo ===GLASS_ANALYZE_BEGIN===",
                "!analyze -v",
                ".echo ===GLASS_ECXR_BEGIN===",
                ".ecxr",
                "r",
                ".echo ===GLASS_STACK_BEGIN===",
                "kP 50",
                ".echo ===GLASS_DISASM_BEGIN===",
                disasmCmd,
                ".echo ===GLASS_THREADS_BEGIN===",
                "~*k 8",
            };
            if (managedDiagnostics)
            {
                commands.Add(".echo ===GLASS_MANAGED_BEGIN===");
                commands.Add(coreClr ? ".loadby sos coreclr" : ".loadby sos clr");
                commands.Add("!pe");
                commands.Add("!clrstack");
                commands.Add("kP 128");
            }
            commands.Add(".echo ===GLASS_END===");
            commands.AddRange(["q", string.Empty]);
            File.WriteAllText(scriptPath, string.Join("\r\n", commands), Encoding.ASCII);

            var psi = new ProcessStartInfo
            {
                FileName = cdbPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("-z");
            psi.ArgumentList.Add(dumpPath);
            if (!string.IsNullOrWhiteSpace(symbolPath))
            {
                psi.ArgumentList.Add("-y");
                psi.ArgumentList.Add(symbolPath);
                psi.Environment["_NT_SYMBOL_PATH"] = symbolPath;
            }
            else
            {
                psi.Environment["_NT_SYMBOL_PATH"] = string.Empty;
            }

            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($"$$><\"{scriptPath}\"");

            using var proc = Process.Start(psi);
            if (proc is null)
                return (null, "Failed to launch cdb.exe");

            // Закрываем stdin, чтобы cdb никогда не завис в интерактивном ожидании.
            try { proc.StandardInput.Close(); } catch { }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(CdbTimeoutMs);

            var debuggerProgress = new CrashDumpDebuggerProgress(progress, CrashDumpAnalysisStage.WinDbg);
            var outTask = ReadCdbOutputAsync(proc.StandardOutput, cts.Token, debuggerProgress);
            var errTask = ReadCdbOutputAsync(proc.StandardError, cts.Token, debuggerProgress, retainSymbolLines: true);

            try
            {
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKillTree(proc);
                try { await Task.WhenAll(outTask, errTask).ConfigureAwait(false); } catch { }
                if (cancellationToken.IsCancellationRequested)
                    throw;
                return (null, "cdb.exe timed out (120s)");
            }

            var stdout = NormalizeLineEndings(await outTask.ConfigureAwait(false));
            var stderr = await errTask.ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(stdout) || FindCdbMarker(stdout, "===GLASS_ANALYZE_BEGIN===") is null)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? $"exit={proc.ExitCode}" : stderr.Trim();
                return (null, $"cdb.exe produced no standalone analysis markers ({detail})");
            }

            var parsed = ParseCdbOutput(stdout);
            parsed.ManagedDiagnosticsRequested = managedDiagnostics;
            if (managedDiagnostics)
                parsed.ManagedDiagnosticsStatus = HasMeaningfulManagedOutput(parsed.ManagedLines)
                    ? "requested; CLR output captured" : "requested; no usable CLR output (SOS/DAC may be unavailable)";
            return (parsed, proc.ExitCode == 0 ? null : $"cdb.exe exited with code {proc.ExitCode}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
        finally
        {
            if (scriptPath is not null)
                TryDeleteFile(scriptPath);
        }
    }

    private static async Task<string> ReadCdbOutputAsync(
        StreamReader reader, CancellationToken cancellationToken, CrashDumpDebuggerProgress progress, bool retainSymbolLines = false)
    {
        var output = new StringBuilder();
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            progress.ReportCdbLine(line);
            if (!retainSymbolLines && IsCdbSymbolOutput(line))
                continue;
            if (!retainSymbolLines || output.Length + line.Length + 2 <= MaxCdbErrorChars)
                output.AppendLine(line);
        }
        return output.ToString();
    }

    private static bool IsCdbSymbolOutput(string line)
    {
        var text = line.TrimStart();
        var prompt = CdbPromptRegex.Match(text);
        if (prompt.Success)
            text = text[prompt.Length..];
        return text.StartsWith("SYMSRV:", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("DBGHELP:", StringComparison.OrdinalIgnoreCase);
    }

    private static CdbAnalysisData ParseCdbOutput(string stdout)
    {
        var data = new CdbAnalysisData();
        var analyzeSec = ExtractSection(stdout, "===GLASS_ANALYZE_BEGIN===", "===GLASS_ECXR_BEGIN===");
        var ecxrSec = ExtractSection(stdout, "===GLASS_ECXR_BEGIN===", "===GLASS_STACK_BEGIN===");
        var stackSec = ExtractSection(stdout, "===GLASS_STACK_BEGIN===", "===GLASS_DISASM_BEGIN===");
        var disasmSec = ExtractSection(stdout, "===GLASS_DISASM_BEGIN===", "===GLASS_THREADS_BEGIN===");
        var threadsSec = FindCdbMarker(stdout, "===GLASS_MANAGED_BEGIN===") is not null
            ? ExtractSection(stdout, "===GLASS_THREADS_BEGIN===", "===GLASS_MANAGED_BEGIN===")
            : ExtractSection(stdout, "===GLASS_THREADS_BEGIN===", "===GLASS_END===");
        var managedSec = ExtractSection(stdout, "===GLASS_MANAGED_BEGIN===", "===GLASS_END===");

        if (!string.IsNullOrWhiteSpace(analyzeSec))
        {
            data.FailureBucketId = ExtractAnalyzeField(analyzeSec, "FAILURE_BUCKET_ID:");
            data.ImageName = ExtractAnalyzeField(analyzeSec, "IMAGE_NAME:");
            data.ModuleName = ExtractAnalyzeField(analyzeSec, "MODULE_NAME:");
            data.SymbolName = ExtractAnalyzeField(analyzeSec, "SYMBOL_NAME:");

            var cleaned = string.Join("\r\n", SplitLines(analyzeSec).Select(CleanCdbLine).OfType<string>()).Trim();
            data.RawAnalyzeExcerpt = TruncateAnalyzeExcerpt(cleaned);
        }

        foreach (var raw in SplitLines(ecxrSec))
        {
            var line = CleanCdbLine(raw);
            if (string.IsNullOrWhiteSpace(line))
                continue;
            data.RegistersLines.Add(line);
        }

        foreach (var raw in SplitLines(stackSec))
        {
            var line = CleanCdbLine(raw);
            if (string.IsNullOrWhiteSpace(line))
                continue;
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("# ", StringComparison.Ordinal) ||
                trimmed.StartsWith("Child-SP", StringComparison.Ordinal) ||
                trimmed.StartsWith("ChildEBP", StringComparison.Ordinal))
                continue;
            if (data.FaultingStackWarning is null && IsCdbStackWarning(line))
                data.FaultingStackWarning = trimmed;
            data.FaultingStackLines.Add(line);
        }

        foreach (var raw in SplitLines(disasmSec))
        {
            var line = CleanCdbLine(raw);
            if (string.IsNullOrWhiteSpace(line))
                continue;
            data.DisasmLines.Add(line);
        }

        if (!string.IsNullOrWhiteSpace(managedSec))
        {
            var total = 0;
            foreach (var raw in SplitLines(managedSec))
            {
                var line = CleanCdbLine(raw);
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                if (total + line.Length > MaxManagedDiagnosticsChars)
                {
                    data.ManagedLines.Add("... [managed diagnostics truncated]");
                    break;
                }
                data.ManagedLines.Add(line);
                total += line.Length + 2;
            }
        }

        // Разбираем блоки потоков из ~*k 8 и сохраняем только те, где встречаются модули Glass.
        if (!string.IsNullOrWhiteSpace(threadsSec))
        {
            var current = new StringBuilder();
            var hasGlass = false;
            var isCurrentThread = false;
            void FlushBlock()
            {
                if (hasGlass && current.Length > 0 && data.GlassThreadBlocks.Count < 12)
                    data.GlassThreadBlocks.Add(current.ToString().TrimEnd());
                current.Clear();
                hasGlass = false;
                isCurrentThread = false;
            }

            foreach (var raw in SplitLines(threadsSec))
            {
                var line = CleanCdbLine(raw);
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                var trimmed = line.TrimStart();
                if (trimmed.Contains(" Id:", StringComparison.Ordinal) &&
                    trimmed.Contains(" Suspend:", StringComparison.Ordinal))
                {
                    FlushBlock();
                    isCurrentThread = trimmed.StartsWith("#", StringComparison.Ordinal) ||
                                      trimmed.StartsWith(". ", StringComparison.Ordinal);
                }
                if (isCurrentThread && data.FaultingStackWarning is null && IsCdbStackWarning(line))
                    data.FaultingStackWarning = trimmed;

                if (line.Contains("Glass", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("WndCompat", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("ExplorerCompat", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("TaskbarCompat", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("UICompat", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("OpenGlass", StringComparison.OrdinalIgnoreCase))
                {
                    hasGlass = true;
                }

                current.AppendLine(line);
            }

            FlushBlock();
        }

        return data;
    }

    private sealed class NativeFrame
    {
        public string Pc { get; set; } = string.Empty;
        public string Module { get; set; } = string.Empty;
        public string Rva { get; set; } = string.Empty;
        public bool IsGlass { get; set; }
        public bool IsInline { get; set; }
        public string Symbol { get; set; } = string.Empty;
        public string Disp { get; set; } = string.Empty;
        public string? File { get; set; }
        public int Line { get; set; }
    }

    private sealed class NativeRawCandidate
    {
        public string Sp { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public string Module { get; set; } = string.Empty;
        public string Rva { get; set; } = string.Empty;
        public bool IsGlass { get; set; }
        public bool CallVerified { get; set; }
        public string Symbol { get; set; } = string.Empty;
        public string Disp { get; set; } = string.Empty;
    }

    private sealed class NativeGlassThread
    {
        public uint Tid { get; set; }
        public List<NativeFrame> Frames { get; } = [];
    }

    private sealed class NativeAnalysisData
    {
        public string Arch { get; set; } = "x64";
        public int ThreadCount { get; set; }
        public uint FaultingTid { get; set; }
        public string CodeBytesSource { get; set; } = string.Empty;
        public string CodeBytes { get; set; } = string.Empty;
        public List<(string Name, string Value)> Registers { get; } = [];
        public List<NativeFrame> FaultingStack { get; } = [];
        public List<NativeRawCandidate> RawCandidates { get; } = [];
        public List<NativeGlassThread> GlassThreads { get; } = [];
    }

    private static NativeAnalysisData? ParseNativeJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var okProp) || !okProp.GetBoolean())
                return null;

            var data = new NativeAnalysisData
            {
                Arch = GetStr(root, "arch", "x64"),
                ThreadCount = root.TryGetProperty("threadCount", out var tc) ? tc.GetInt32() : 0,
                FaultingTid = root.TryGetProperty("faultingTid", out var ft) ? ft.GetUInt32() : 0,
                CodeBytesSource = GetStr(root, "codeBytesSource"),
                CodeBytes = GetStr(root, "codeBytes"),
            };

            if (root.TryGetProperty("registers", out var regs) && regs.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in regs.EnumerateObject())
                    data.Registers.Add((prop.Name, prop.Value.GetString() ?? string.Empty));
            }

            if (root.TryGetProperty("faultingStack", out var fs) && fs.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in fs.EnumerateArray())
                    data.FaultingStack.Add(ReadNativeFrame(el));
            }

            if (root.TryGetProperty("rawStackCandidates", out var raws) && raws.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in raws.EnumerateArray())
                {
                    data.RawCandidates.Add(new NativeRawCandidate
                    {
                        Sp = GetStr(el, "sp"),
                        Target = GetStr(el, "target"),
                        Module = GetStr(el, "module"),
                        Rva = GetStr(el, "rva"),
                        IsGlass = GetBool(el, "isGlass"),
                        CallVerified = GetBool(el, "callVerified"),
                        Symbol = GetStr(el, "symbol"),
                        Disp = GetStr(el, "disp"),
                    });
                }
            }

            if (root.TryGetProperty("glassThreads", out var gts) && gts.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in gts.EnumerateArray())
                {
                    var gt = new NativeGlassThread
                    {
                        Tid = el.TryGetProperty("tid", out var tidP) ? tidP.GetUInt32() : 0,
                    };
                    if (el.TryGetProperty("frames", out var fl) && fl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var f in fl.EnumerateArray())
                            gt.Frames.Add(ReadNativeFrame(f));
                    }
                    data.GlassThreads.Add(gt);
                }
            }

            return data;
        }
        catch
        {
            return null;
        }
    }

    private static NativeFrame ReadNativeFrame(JsonElement el) => new()
    {
        Pc = GetStr(el, "pc"),
        Module = GetStr(el, "module"),
        Rva = GetStr(el, "rva"),
        IsGlass = GetBool(el, "isGlass"),
        IsInline = GetBool(el, "isInline"),
        Symbol = GetStr(el, "symbol"),
        Disp = GetStr(el, "disp"),
        File = el.TryGetProperty("file", out var fp) ? fp.GetString() : null,
        Line = el.TryGetProperty("line", out var lp) ? lp.GetInt32() : 0,
    };

    private static (string Text, CrashDumpReportSummary Summary) FormatUnifiedReport(
        MinidumpMetadata meta,
        CrashReportOptions options,
        string engineName,
        string symbolMode,
        CdbAnalysisData? cdb,
        string? cdbFailureReason,
        NativeAnalysisData? native,
        string? managedLog,
        GlassSymbolPrepareResult? glassSymbols,
        string? nativeFailureReason,
        bool nativeRequested)
    {
        var dumpFileName = Path.GetFileName(meta.DumpPath);
        CrashDumpCatalog.TryParseFileName(dumpFileName, out var parsedProcess, out var parsedPid);
        var mainModule = meta.Modules.FirstOrDefault();
        var processName = !string.IsNullOrWhiteSpace(mainModule?.BaseName)
            ? mainModule.BaseName
            : (!string.IsNullOrWhiteSpace(parsedProcess) ? parsedProcess : dumpFileName);
        var pid = meta.ProcessId ?? meta.GlassSnapshot?.Pid ?? parsedPid;
        var archText = meta.Is64BitProcess ? "x64" : (meta.IsWow64 ? "x86 (WOW64)" : "x86");
        var processDisplay = pid > 0 ? $"{processName} (PID={pid}, Arch={archText})" : $"{processName} (Arch={archText})";

        var exCode = meta.Exception?.ExceptionCode ?? meta.GlassSnapshot?.ExceptionCode ?? 0u;
        var exAddr = meta.Exception?.ExceptionAddress ?? meta.GlassSnapshot?.ExceptionAddress ?? 0UL;
        var exName = FormatExceptionCodeName(exCode);

        var faultingMod = FindModuleContaining(meta.Modules, exAddr);
        var faultingModDisplay = FormatFaultingModuleSummary(faultingMod, exAddr, meta.GlassSnapshot?.FaultModuleName);
        var exceptionDisplay = exCode != 0
            ? $"0x{exCode:X8} ({exName}) at {FormatAddress(exAddr, meta.Is64BitProcess)}" +
              (faultingMod is not null ? $" ({faultingMod.BaseName}+0x{exAddr - faultingMod.BaseAddress:X})" : string.Empty)
            : "No exception stream";

        var loadedGlassMods = meta.Modules.Where(m => m.IsGlass).Select(m => m.BaseName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var unloadedGlassMods = meta.UnloadedModules.Where(m => m.IsGlass).Select(m => m.BaseName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var glassInStack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stackModuleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (faultingMod is not null)
            stackModuleNames.Add(faultingMod.BaseName);

        var stackRecovered = cdb is { StackFrameCount: > 0 } || native is { FaultingStack.Count: > 0 };
        if (cdb is { StackFrameCount: > 0 })
        {
            foreach (var line in cdb.FaultingStackLines.Where(IsCdbStackFrame))
            {
                var token = CdbFrameModuleRegex.Match(line).Groups["module"].Value;
                if (token.Length == 0)
                    continue;
                foreach (var mod in meta.Modules)
                {
                    var stem = Path.GetFileNameWithoutExtension(mod.BaseName);
                    if (!token.Equals(mod.BaseName, StringComparison.OrdinalIgnoreCase) &&
                        !token.Equals(stem, StringComparison.OrdinalIgnoreCase) &&
                        !token.Equals(stem.Replace('.', '_'), StringComparison.OrdinalIgnoreCase))
                        continue;
                    stackModuleNames.Add(mod.BaseName);
                    if (mod.IsGlass)
                        glassInStack.Add(mod.BaseName);
                }
            }
        }
        else if (native is not null)
        {
            foreach (var f in native.FaultingStack)
            {
                if (!string.IsNullOrWhiteSpace(f.Module))
                {
                    stackModuleNames.Add(f.Module);
                    if (f.IsGlass)
                        glassInStack.Add(f.Module);
                }
            }
        }

        var crashGuardStack = CollectCrashGuardStackEvidence(cdb, native);
        var captureSite = DescribeCaptureSite(meta.GlassSnapshot?.CaptureSite, crashGuardStack);
        var crashGuardPattern = DescribeCrashGuardStackPattern(crashGuardStack);
        var glassStackStatus = glassInStack.Count > 0
            ? "yes (" + string.Join(", ", glassInStack) + ")"
            : stackRecovered ? "no" : "unknown (no stack frames recovered)";
        var glassLoadedStatus = loadedGlassMods.Count > 0 ? "yes (" + string.Join(", ", loadedGlassMods) + ")"
            : meta.Modules.Count > 0 ? "no" : "unknown (module list unavailable)";

        var likelyOwner = ComputeLikelyOwner(faultingMod, glassInStack, loadedGlassMods, unloadedGlassMods);
        var ownershipEvidence = new List<string>();
        if (faultingMod is not null)
            ownershipEvidence.Add($"faulting IP lies in {faultingMod.BaseName} (module range from dump)");
        if (glassInStack.Count > 0)
            ownershipEvidence.Add($"Glass modules in recovered faulting stack: {string.Join(", ", glassInStack)}");
        if (faultingMod is null && exAddr != 0)
            ownershipEvidence.Add("faulting IP could not be uniquely resolved from the module inventory");
        if (faultingMod is null && unloadedGlassMods.Count > 0)
            ownershipEvidence.Add($"Glass unloaded modules: {string.Join(", ", unloadedGlassMods)}");
        if (loadedGlassMods.Count > 0)
            ownershipEvidence.Add("Glass modules loaded; this alone does not establish fault ownership");
        var ownershipConfidence = faultingMod is { IsGlass: true } ? "medium (faulting IP module; root cause unproven)"
            : faultingMod is not null && glassInStack.Count == 0 ? "medium (faulting IP module; root cause unproven)"
            : glassInStack.Count > 0 ? "low (stack presence only)" : "low (heuristic only)";
        var cdbPhysical = cdb is null ? 0 : cdb.StackFrameCount - cdb.InlineStackFrameCount;
        var nativePhysical = native?.FaultingStack.Count(f => !f.IsInline) ?? 0;
        var nativeInline = native?.FaultingStack.Count(f => f.IsInline) ?? 0;
        var rawCandidates = native?.RawCandidates.Count ?? 0;
        var quality = CrashReportDiagnostics.Quality(cdbPhysical, nativePhysical, rawCandidates,
            cdb?.FaultingStackWarning is not null || cdb is not null && !string.IsNullOrWhiteSpace(cdbFailureReason),
            (cdb?.InlineStackFrameCount ?? 0) + nativeInline);
        var fallbacks = new List<string>();
        if (!string.IsNullOrWhiteSpace(cdbFailureReason))
            fallbacks.Add(cdbFailureReason);
        if (!string.IsNullOrWhiteSpace(nativeFailureReason) && !fallbacks.Any(reason => reason.Contains(nativeFailureReason, StringComparison.Ordinal)))
            fallbacks.Add(nativeFailureReason);
        if (nativeRequested && native is { FaultingStack.Count: > 0 } && cdb is null)
            fallbacks.Add("Native DbgHelp recovered frames after WinDbg was unavailable");
        if (nativeRequested && native is { FaultingStack.Count: > 0 } && cdb is not null && cdb.StackFrameCount - cdb.InlineStackFrameCount == 0)
            fallbacks.Add("Native DbgHelp recovered frames after cdb returned no stack");
        if (cdb?.FaultingStackWarning is not null)
            fallbacks.Add(cdb.FaultingStackWarning);
        if (cdbPhysical == 0 && nativePhysical == 0 && rawCandidates > 0)
            fallbacks.Add("Raw stack candidates are heuristic only; no verified physical stack frames");
        if (cdbPhysical == 0 && nativePhysical == 0 && rawCandidates == 0)
            fallbacks.Add((cdb?.InlineStackFrameCount ?? 0) + nativeInline > 0
                ? "No physical faulting stack recovered; inline frames only"
                : "No physical faulting stack recovered; metadata-only analysis");
        if (glassSymbols is { MissingModules.Count: > 0 })
            fallbacks.Add($"Glass PDBs not verified: {string.Join(", ", glassSymbols.MissingModules)}");
        var named = new HashSet<string>(GetCdbNamedModules(cdb, meta.Modules), StringComparer.OrdinalIgnoreCase);
        if (native is not null)
        {
            foreach (var frame in native.FaultingStack.Concat(native.GlassThreads.SelectMany(t => t.Frames)))
                if (!string.IsNullOrWhiteSpace(frame.Symbol) && !string.IsNullOrWhiteSpace(frame.Module))
                    named.Add(frame.Module);
        }
        IReadOnlyList<CrashReportModuleSymbolEvidence> symbols = options.IncludeModules
            ? CrashReportDiagnostics.BuildModuleSymbols(meta, glassSymbols, named, options.AllowSymbolDownload) : [];
        var managedStatus = !options.IncludeExtendedContext ? "disabled (extended context off)"
            : cdb is { ManagedDiagnosticsRequested: true } ? cdb.ManagedDiagnosticsStatus
            : !string.IsNullOrWhiteSpace(managedLog) ? "managed sidecar available; cdb CLR diagnostics not requested"
            : ShouldRequestManagedDiagnostics(meta) ? "not run (WinDbg unavailable; CLR evidence present)"
            : "not requested (no CLR module or managed exception evidence)";
        var dumpHash = TryHashDump(meta.DumpPath, out var hashStatus);
        var diagnostic = new CrashReportDiagnosticSnapshot(quality, CrashReportDiagnostics.StackSource(cdbPhysical, nativePhysical, rawCandidates,
            cdb?.InlineStackFrameCount ?? 0, nativeInline),
            fallbacks, captureSite, meta.GlassStreamStatus, meta.GlassStreamError, CrashReportDiagnostics.DumpTier(meta),
            meta.MinidumpFlags, dumpHash, hashStatus, likelyOwner, ownershipConfidence, ownershipEvidence, symbols,
            managedStatus, options.IncludeExtendedContext ? meta.GlassSnapshot?.Breadcrumbs ?? [] : [],
            options.IncludeExtendedContext ? meta.GlassSnapshot?.BreadcrumbSequence ?? 0 : 0,
            options.IncludeExtendedContext ? meta.GlassSnapshot?.BreadcrumbFlags ?? 0 : 0,
            crashGuardPattern, cdbPhysical, cdb?.InlineStackFrameCount ?? 0,
            nativePhysical, nativeInline, rawCandidates, Path.GetFileName(meta.DumpPath),
            meta.StreamDirectoryValid, meta.DeclaredStreamCount, meta.StreamTypes?.Count ?? 0,
            glassStackStatus, glassLoadedStatus);

        var sb = new StringBuilder(16384);
        sb.AppendLine("================================================================================");
        sb.AppendLine("GLASS PLATFORM CRASH REPORT (v1)");
        sb.AppendLine("================================================================================");
        sb.AppendLine();
        sb.AppendLine("[SUMMARY]");
        sb.AppendLine($"ReportGeneratedUtc: {DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"Engine: {engineName}");
        sb.AppendLine($"AnalysisQuality: {quality}");
        sb.AppendLine($"StackSource: {diagnostic.StackSource}");
        if (fallbacks.Count > 0)
            sb.AppendLine($"FallbackReasons: {string.Join("; ", fallbacks)}");
        if (!string.IsNullOrWhiteSpace(cdbFailureReason))
            sb.AppendLine($"WinDbgFallbackNote: {cdbFailureReason}");
        sb.AppendLine($"SymbolMode: {symbolMode}");
        var dumpTimeStr = meta.DumpTimeUtc?.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture) ?? "unknown";
        sb.AppendLine($"DumpFile: {dumpFileName} ({CrashDumpCatalog.FormatSize(meta.FileSizeBytes)}, {dumpTimeStr})");
        sb.AppendLine($"Process: {processDisplay}");
        sb.AppendLine($"Exception: {exceptionDisplay}");
        if (TryFormatAccessViolationDetail(meta.Exception, meta.Is64BitProcess) is { } avDetail)
            sb.AppendLine($"AccessViolation: {avDetail}");
        sb.AppendLine($"FaultingModule: {faultingModDisplay}");
        if (!string.IsNullOrWhiteSpace(cdb?.FailureBucketId))
            sb.AppendLine($"FailureBucket: {cdb.FailureBucketId}");
        if (cdb is not null)
            sb.AppendLine($"CdbStackFrames: {cdb.StackFrameCount} ({cdb.StackFrameCount - cdb.InlineStackFrameCount} physical, {cdb.InlineStackFrameCount} inline)");
        else if (!string.IsNullOrWhiteSpace(cdbFailureReason))
            sb.AppendLine("CdbStackFrames: unavailable");
        if (native is not null)
        {
            sb.AppendLine($"NativeStackFrames: {nativePhysical} physical, {nativeInline} inline");
            sb.AppendLine($"RawStackCandidates: {rawCandidates}");
        }
        if (options.IncludeModules && symbols.Count > 0)
            sb.AppendLine($"SymbolEvidenceCounts: matched={symbols.Count(static value => value.Status == "matched")}, mismatch={symbols.Count(static value => value.Status == "mismatch")}, missing={symbols.Count(static value => value.Status == "missing")}, named-only={symbols.Count(static value => value.Status == "named-only")}, not-requested={symbols.Count(static value => value.Status == "not-requested")}");
        if (!string.IsNullOrWhiteSpace(cdb?.FaultingStackWarning))
            sb.AppendLine($"CdbStackWarning: {cdb.FaultingStackWarning}");
        sb.AppendLine($"GlassInFaultingStack: {glassStackStatus}");
        sb.AppendLine($"GlassLoadedInProcess: {glassLoadedStatus}");
        sb.AppendLine($"GlassUnloadedRecently: {(unloadedGlassMods.Count > 0 ? string.Join(", ", unloadedGlassMods) : "none")}");
        sb.AppendLine($"CaptureSite: {captureSite}");
        sb.AppendLine($"GlassStreamStatus: {meta.GlassStreamStatus}");
        if (!string.IsNullOrWhiteSpace(meta.GlassStreamError))
            sb.AppendLine($"GlassStreamError: {meta.GlassStreamError}");
        sb.AppendLine($"DumpTier: {diagnostic.DumpTier}");
        sb.AppendLine($"DumpHeaderFlags: 0x{meta.MinidumpFlags:X}");
        sb.AppendLine($"DumpHash: {(dumpHash is null ? hashStatus : $"SHA256={dumpHash}")}");
        sb.AppendLine($"StreamDirectory: {(meta.StreamDirectoryValid ? "valid" : "invalid/truncated")}, declared={meta.DeclaredStreamCount}, scanned={meta.StreamTypes?.Count ?? 0}");
        if (crashGuardPattern is not null)
            sb.AppendLine($"CrashGuardStackPattern: {crashGuardPattern}");
        sb.AppendLine($"LikelyOwner: {likelyOwner}");
        sb.AppendLine("OwnershipBasis: heuristic; not a root-cause verdict");
        sb.AppendLine($"OwnershipConfidence: {ownershipConfidence}");
        foreach (var evidence in ownershipEvidence)
            sb.AppendLine($"OwnershipEvidence: {evidence}");

        if (options.IncludeSystemInfo)
        {
            sb.AppendLine();
            sb.AppendLine("[SYSTEM_AND_PRODUCTS]");
            sb.AppendLine($"HostOS: Windows {FeedbackSystemInfo.GetWindowsVersion()} ({FeedbackSystemInfo.GetArchitecture()})");
            if (meta.OsMajor > 0)
                sb.AppendLine($"DumpOS: {meta.OsMajor}.{meta.OsMinor}.{meta.OsBuild} (CPUs={meta.NumberOfProcessors})");
            var products = FeedbackSystemInfo.GetProducts();
            if (products.Count > 0)
                sb.AppendLine("InstalledProducts: " + string.Join(", ", products.Select(kv => $"{kv.Key}={kv.Value}")));
        }

        sb.AppendLine();
        sb.AppendLine("[EXCEPTION_AND_REGISTERS]");
        sb.AppendLine($"FaultingThreadId: {meta.Exception?.ThreadId ?? native?.FaultingTid ?? meta.GlassSnapshot?.Tid ?? 0}");
        sb.AppendLine($"ExceptionCode: 0x{exCode:X8} ({exName})");
        sb.AppendLine($"ExceptionAddress: {FormatAddress(exAddr, meta.Is64BitProcess)}");
        if (meta.Exception is { Parameters.Count: > 0 })
        {
            sb.AppendLine("ExceptionParameters: " + string.Join(", ",
                meta.Exception.Parameters.Select((p, i) => $"[{i}]={FormatAddress(p, meta.Is64BitProcess)}")));
        }

        if (cdb is { RegistersLines.Count: > 0 })
        {
            sb.AppendLine("Registers (cdb .ecxr):");
            foreach (var line in cdb.RegistersLines)
                sb.AppendLine("  " + line);
        }
        else if (native is { Registers.Count: > 0 })
        {
            sb.AppendLine("Registers:");
            for (var i = 0; i < native.Registers.Count; i += 4)
            {
                var slice = native.Registers.Skip(i).Take(4).Select(r => $"{r.Name}={r.Value}");
                sb.AppendLine("  " + string.Join("  ", slice));
            }
        }

        if (cdb is { DisasmLines.Count: > 0 })
        {
            sb.AppendLine("DisassemblyAroundIP:");
            foreach (var line in cdb.DisasmLines)
                sb.AppendLine("  " + line);
        }
        else if (native is not null && !string.IsNullOrWhiteSpace(native.CodeBytes))
        {
            sb.AppendLine($"CodeBytesAroundIP ({native.CodeBytesSource}, IP-16..IP+16): {native.CodeBytes}");
        }

        sb.AppendLine();
        sb.AppendLine("[FAULTING_THREAD_STACK]");
        if (cdb is not null && (cdbPhysical > 0 || cdb.InlineStackFrameCount > 0 && nativePhysical == 0))
        {
            foreach (var line in cdb.FaultingStackLines)
                sb.AppendLine(line);
        }
        else if (native is { FaultingStack.Count: > 0 })
        {
            for (var i = 0; i < native.FaultingStack.Count; i++)
                sb.AppendLine(FormatNativeFrame(i, native.FaultingStack[i]));
        }
        else
        {
            if (cdb is { FaultingStackLines.Count: > 0 })
            {
                foreach (var line in cdb.FaultingStackLines)
                    sb.AppendLine(line);
            }
            sb.AppendLine("(no stack frames recovered)");
        }
        if (cdbPhysical == 0 && nativePhysical == 0 && (cdb?.InlineStackFrameCount ?? 0) + nativeInline > 0)
            sb.AppendLine("(no physical stack frames recovered; inline frames only)");

        if (options.IncludeExtendedContext && native is { RawCandidates.Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("[RAW_STACK_CALL_CANDIDATES]");
            foreach (var c in native.RawCandidates)
            {
                var tag = c.CallVerified ? "CALL" : "addr";
                var glassTag = c.IsGlass ? " [Glass]" : string.Empty;
                var sym = !string.IsNullOrWhiteSpace(c.Symbol) ? $"  ({c.Symbol}+{c.Disp})" : string.Empty;
                sb.AppendLine($"  sp={c.Sp} -> {c.Target}  {c.Module}+{c.Rva} [{tag}]{glassTag}{sym}");
            }
        }

        if (cdb is { GlassThreadBlocks.Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("[GLASS_RELATED_THREADS]");
            foreach (var block in cdb.GlassThreadBlocks)
            {
                sb.AppendLine(block);
                sb.AppendLine();
            }
        }
        else if (native is { GlassThreads.Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("[GLASS_RELATED_THREADS]");
            foreach (var t in native.GlassThreads)
            {
                sb.AppendLine($"Thread TID={t.Tid}:");
                for (var i = 0; i < t.Frames.Count; i++)
                    sb.AppendLine("  " + FormatNativeFrame(i, t.Frames[i]));
            }
        }

        if (options.IncludeExtendedContext && meta.GlassSnapshot is { } gs)
        {
            sb.AppendLine();
            sb.AppendLine("[GLASS_STATE]");
            sb.AppendLine($"CaptureSite: {captureSite} (code=0x{gs.ExceptionCode:X8}, tid={gs.Tid}, arch={gs.ArchBits}bit)");
            sb.AppendLine($"FaultModuleProbe: {(string.IsNullOrWhiteSpace(gs.FaultModuleName) ? "<unknown>" : gs.FaultModuleName)} (faultGlassMask=0x{gs.FaultGlassMask:X}, glassLoadedMask=0x{gs.GlassLoadedMask:X})");
            sb.AppendLine($"HostPid: {gs.HostPid}");
            if (gs.DumpTypeFlags != 0)
                sb.AppendLine($"CaptureDumpTypeFlags: 0x{gs.DumpTypeFlags:X}");
            if (gs.BreadcrumbSequence > 0)
            {
                sb.AppendLine($"BreadcrumbSequence: {gs.BreadcrumbSequence}, truncated={HasFlag(gs.BreadcrumbFlags, 1)}");
                foreach (var crumb in gs.Breadcrumbs ?? [])
                    sb.AppendLine($"Breadcrumb: {CrashReportDiagnostics.BreadcrumbName(crumb.Event)} uptimeSeconds={crumb.UptimeSeconds}");
            }
            sb.AppendLine($"Events: StopEvent(open={HasFlag(gs.EventFlags, 1)}, signaled={HasFlag(gs.EventFlags, 2)}), " +
                          $"HostShutdown(open={HasFlag(gs.EventFlags, 4)}, signaled={HasFlag(gs.EventFlags, 8)}), " +
                          $"UnloadRequest(open={HasFlag(gs.EventFlags, 16)}, signaled={HasFlag(gs.EventFlags, 32)}), " +
                          $"Explorer={HasFlag(gs.EventFlags, 128)}");
            if (HasFlag(gs.EventFlags, 64))
            {
                sb.AppendLine($"InjectMapSlot: kind={FormatSlotKind(gs.SlotKind)} path={gs.SlotPath} state={FormatSlotState(gs.SlotState)} " +
                              $"shutdownPhase={FormatShutdownPhase(gs.SlotShutdownPhase)}");
                sb.AppendLine($"InjectMapFlags: moduleBits=0x{gs.SlotModuleBits:X} diagFlags=0x{gs.SlotDiagFlags:X} " +
                              $"diagLifecycle=0x{gs.SlotDiagLifecycle:X} unloadResult=0x{gs.SlotUnloadResult:X}");
                sb.AppendLine($"SubclassStats: windows={gs.SlotSubclassWindowTotal} kindMask=0x{gs.SlotSubclassKindMask:X}");
            }
            else
            {
                sb.AppendLine("InjectMapSlot: not found for this PID");
            }
            if (gs.ExplorerCrashSeriesCount > 0)
                sb.AppendLine($"ExplorerCrashSeriesCount: {gs.ExplorerCrashSeriesCount}");
        }

        if (options.IncludeExtendedContext && cdb is { ManagedLines.Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("[MANAGED_CLR_DIAGNOSTICS]");
            sb.AppendLine($"Status: {managedStatus}");
            foreach (var line in cdb.ManagedLines)
                sb.AppendLine(line);
        }

        if (options.IncludeExtendedContext && !string.IsNullOrWhiteSpace(managedLog))
        {
            sb.AppendLine();
            sb.AppendLine("[MANAGED_EXCEPTION]");
            sb.AppendLine(managedLog.TrimEnd());
        }

        if (options.IncludeModules && symbols.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[MODULE_SYMBOL_EVIDENCE]");
            foreach (var m in symbols)
                sb.AppendLine($"{m.Module}: {m.Status}; pdb={m.Pdb ?? "-"}; id={m.PdbId ?? "-"}; source={m.Source ?? "-"}; detail={m.Detail ?? "-"}");
        }

        if (options.IncludeModules)
        {
            var glassMods = meta.Modules.Where(m => m.IsGlass).ToList();
            if (glassMods.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("[GLASS_MODULES]");
                foreach (var m in glassMods)
                    sb.AppendLine(FormatModuleLine(m, meta.Is64BitProcess));
            }

            var interestingMods = meta.Modules
                .Where(m => !m.IsGlass && (stackModuleNames.Contains(m.BaseName) || m.IsKnownHook))
                .ToList();
            if (interestingMods.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("[STACK_AND_HOOK_MODULES]");
                foreach (var m in interestingMods)
                {
                    var role = m.IsKnownHook ? "[HOOK/OVERLAY] " : "[STACK] ";
                    sb.AppendLine(role + FormatModuleLine(m, meta.Is64BitProcess));
                }
            }
        }

        if (options.IncludeExtendedContext && meta.UnloadedModules.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[UNLOADED_MODULES]");
            foreach (var u in meta.UnloadedModules.Take(64))
            {
                var tag = u.IsGlass ? " [Glass]" : string.Empty;
                sb.AppendLine($"  {u.BaseName}{tag}  base={FormatAddress(u.BaseAddress, meta.Is64BitProcess)} size=0x{u.SizeOfImage:X} ts=0x{u.TimeDateStamp:X8}");
            }
        }

        if (options.IncludeModules && meta.Modules.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"[LOADED_MODULES] ({meta.Modules.Count})");
            foreach (var m in meta.Modules)
                sb.AppendLine(FormatModuleLine(m, meta.Is64BitProcess));
        }

        if (options.IncludeExtendedContext && cdb is not null && !string.IsNullOrWhiteSpace(cdb.RawAnalyzeExcerpt))
        {
            sb.AppendLine();
            sb.AppendLine("[WINDBG_ANALYZE_EXCERPT]");
            sb.AppendLine(cdb.RawAnalyzeExcerpt);
        }

        var summary = new CrashDumpReportSummary(
            Engine: engineName,
            SymbolMode: symbolMode,
            ProcessDisplay: processDisplay,
            ExceptionDisplay: exceptionDisplay,
            FaultingModuleDisplay: faultingModDisplay,
            LikelyOwner: likelyOwner,
            GlassInFaultingStack: glassInStack.Count > 0,
            GlassLoadedInProcess: loadedGlassMods.Count > 0,
            Diagnostics: diagnostic);

        return (sb.ToString(), summary);
    }

    private static string FormatModuleLine(MinidumpModuleInfo m, bool is64)
    {
        var ver = string.IsNullOrWhiteSpace(m.FileVersion) ? "-" : m.FileVersion;
        var rsds = !string.IsNullOrWhiteSpace(m.PdbFileName) && !string.IsNullOrWhiteSpace(m.PdbId)
            ? $"pdb={m.PdbFileName} id={m.PdbId}"
            : "pdb=-";
        var product = m.IsGlass && !string.IsNullOrWhiteSpace(m.ProductVersion)
            ? $" | product={m.ProductVersion}"
            : string.Empty;
        return $"{m.BaseName} | v={ver} | base={FormatAddress(m.BaseAddress, is64)} | size=0x{m.SizeOfImage:X} | ts=0x{m.TimeDateStamp:X8} | {rsds}{product} | {m.FullPath}";
    }

    private static string FormatNativeFrame(int index, NativeFrame f)
    {
        var modPart = !string.IsNullOrWhiteSpace(f.Module)
            ? $"{f.Module}+{f.Rva}"
            : "<unknown>";
        var symPart = !string.IsNullOrWhiteSpace(f.Symbol)
            ? $"  {f.Symbol}+{f.Disp}"
            : string.Empty;
        var srcPart = !string.IsNullOrWhiteSpace(f.File)
            ? $"  [{Path.GetFileName(f.File)}:{f.Line}]"
            : string.Empty;
        var inlineTag = f.IsInline ? " [inline]" : string.Empty;
        var glassTag = f.IsGlass ? " [Glass]" : string.Empty;
        return $"#{index:00} {f.Pc}  {modPart}{symPart}{srcPart}{inlineTag}{glassTag}";
    }

    private static string FormatFaultingModuleSummary(
        MinidumpModuleInfo? mod,
        ulong exAddr,
        string? snapshotModuleName)
    {
        if (mod is null)
        {
            return !string.IsNullOrWhiteSpace(snapshotModuleName)
                ? $"{snapshotModuleName} (outside loaded module list; possibly unloaded)"
                : "<unknown / outside loaded modules>";
        }

        var kind = mod.IsGlass ? "Glass" : (mod.IsKnownHook ? "Hook/Overlay" : (mod.IsSystem ? "System" : "Third-party"));
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(mod.FileVersion))
            parts.Add("v" + mod.FileVersion);
        if (mod.IsGlass && !string.IsNullOrWhiteSpace(mod.ProductVersion))
            parts.Add("product=" + mod.ProductVersion);
        if (!string.IsNullOrWhiteSpace(mod.PdbFileName))
            parts.Add("PDB=" + mod.PdbFileName);
        if (!string.IsNullOrWhiteSpace(mod.PdbId))
            parts.Add("ID=" + mod.PdbId);
        var rva = exAddr >= mod.BaseAddress ? $"RVA=0x{exAddr - mod.BaseAddress:X}" : string.Empty;
        if (rva.Length > 0)
            parts.Add(rva);
        return $"{mod.BaseName} ({kind})" + (parts.Count > 0 ? $" [{string.Join(", ", parts)}]" : string.Empty);
    }

    private sealed class CrashGuardStackEvidence
    {
        public int VehHandlers { get; private set; }
        public int UefHandlers { get; private set; }
        public int DumpWriters { get; private set; }
        public int Snapshots { get; private set; }
        public int MapReaders { get; private set; }
        public int MapSearches { get; private set; }

        public bool HasSymbols => VehHandlers + UefHandlers + DumpWriters + Snapshots + MapReaders + MapSearches > 0;

        public void Observe(string symbol)
        {
            switch (symbol.ToLowerInvariant())
            {
                case "glassvectoreddumphandler": ++VehHandlers; break;
                case "explorercrashguardfilter": ++UefHandlers; break;
                case "trywriteprocessminidump": ++DumpWriters; break;
                case "buildcrashsnapshot": ++Snapshots; break;
                case "tryreadslotforpid": ++MapReaders; break;
                case "findslotbypid": ++MapSearches; break;
            }
        }
    }

    private static CrashGuardStackEvidence CollectCrashGuardStackEvidence(CdbAnalysisData? cdb, NativeAnalysisData? native)
    {
        var evidence = new CrashGuardStackEvidence();
        if (cdb is { StackFrameCount: > 0 })
        {
            foreach (var line in cdb.FaultingStackLines.Where(IsCdbStackFrame))
            {
                var match = CdbGlassCrashSymbolRegex.Match(line);
                if (match.Success)
                    evidence.Observe(match.Groups["symbol"].Value);
            }
        }
        if (!evidence.HasSymbols && native is { FaultingStack.Count: > 0 })
        {
            foreach (var frame in native.FaultingStack)
            {
                if (!string.Equals(frame.Module, "GlassCompat", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(frame.Module, "GlassCompat.dll", StringComparison.OrdinalIgnoreCase))
                    continue;
                var match = NativeGlassCrashSymbolRegex.Match(frame.Symbol);
                if (match.Success)
                    evidence.Observe(match.Groups["symbol"].Value);
            }
        }
        return evidence;
    }

    private static string DescribeCaptureSite(uint? snapshotSite, CrashGuardStackEvidence stack)
    {
        if (snapshotSite is 1)
            return "GlassCompat VEH";
        if (snapshotSite is 2)
            return "GlassCompat UEF";
        if (stack.VehHandlers > 0 && stack.UefHandlers > 0)
            return "GlassCompat VEH / UEF (handlers visible in faulting stack; original capture source unknown)";
        if (stack.VehHandlers > 0)
            return "GlassCompat VEH (inferred from faulting stack; original capture source unknown)";
        if (stack.UefHandlers > 0)
            return "GlassCompat UEF (inferred from faulting stack; original capture source unknown)";
        return "unknown (no Glass capture site; WER/external not verified)";
    }

    private static string? DescribeCrashGuardStackPattern(CrashGuardStackEvidence stack)
    {
        string path;
        if (stack.VehHandlers >= 2 && stack.DumpWriters >= 2)
            path = "repeated GlassCompat VEH handler / dump writer";
        else if (stack.UefHandlers >= 2 && stack.DumpWriters >= 2)
            path = "repeated GlassCompat UEF handler / dump writer";
        else if (stack.DumpWriters >= 2 && (stack.Snapshots >= 2 || stack.MapReaders >= 2))
            path = "repeated GlassCompat dump writer / snapshot path";
        else
            return null;

        return $"{path} (handler={stack.VehHandlers + stack.UefHandlers}, writer={stack.DumpWriters}, " +
               $"snapshot={stack.Snapshots}, mapRead={stack.MapReaders}, mapSearch={stack.MapSearches}); " +
               "possible re-entry; original trigger not determined";
    }

    private static string ComputeLikelyOwner(
        MinidumpModuleInfo? faultingMod,
        HashSet<string> glassInStack,
        List<string> loadedGlassMods,
        List<string> unloadedGlassMods)
    {
        if (faultingMod is { IsGlass: true })
            return $"Glass Platform (faulting IP inside {faultingMod.BaseName})";
        if (glassInStack.Count > 0)
            return $"Undetermined (Glass observed in recovered stack: {string.Join(", ", glassInStack)})";
        if (faultingMod is null && unloadedGlassMods.Count > 0)
            return $"Undetermined (unresolved IP; historical Glass unload only: {string.Join(", ", unloadedGlassMods)})";
        if (faultingMod is { IsKnownHook: true })
            return $"Third-party hook/overlay ({faultingMod.BaseName})";
        if (loadedGlassMods.Count > 0)
            return "OS / host / third-party (Glass loaded in process, not found in faulting stack)";
        return "Undetermined (no loaded Glass module identified in available data)";
    }

    private static MinidumpModuleInfo? FindModuleContaining(IReadOnlyList<MinidumpModuleInfo> modules, ulong addr)
    {
        if (addr == 0)
            return null;
        MinidumpModuleInfo? match = null;
        foreach (var m in modules)
        {
            if (m.SizeOfImage == 0 || m.BaseAddress == 0 ||
                addr < m.BaseAddress || addr - m.BaseAddress >= m.SizeOfImage)
                continue;
            if (match is not null || m.BaseAddress > ulong.MaxValue - m.SizeOfImage)
                return null; // Ambiguous or malformed range: never select by list order.
            match = m;
        }
        return match;
    }

    private static string? TryFormatAccessViolationDetail(MinidumpExceptionInfo? ex, bool is64)
    {
        if (ex is null || ex.ExceptionCode != 0xC0000005u || ex.Parameters.Count < 2)
            return null;
        var op = ex.Parameters[0] switch
        {
            0 => "Read",
            1 => "Write",
            8 => "DEP/Execute",
            _ => $"Op({ex.Parameters[0]})"
        };
        return $"{op} of address {FormatAddress(ex.Parameters[1], is64)}";
    }

    private static string FormatExceptionCodeName(uint code) => code switch
    {
        0xC0000005u => "STATUS_ACCESS_VIOLATION",
        0xC0000409u => "STATUS_STACK_BUFFER_OVERRUN / FAST_FAIL",
        0xC0000374u => "STATUS_HEAP_CORRUPTION",
        0xC000027Bu => "STATUS_STOWED_EXCEPTION",
        0xC00000FDu => "STATUS_STACK_OVERFLOW",
        0xC000001Du => "STATUS_ILLEGAL_INSTRUCTION",
        0xC0000094u => "STATUS_INTEGER_DIVIDE_BY_ZERO",
        0xE06D7363u => "MSVC_CXX_EXCEPTION",
        0xE0434352u => "CLR_MANAGED_EXCEPTION",
        0x80000003u => "STATUS_BREAKPOINT",
        _ => "NTSTATUS"
    };

    private static string FormatAddress(ulong addr, bool is64) =>
        is64 ? $"0x{addr:X16}" : $"0x{(uint)(addr & 0xFFFFFFFFUL):X8}";

    private static string FormatSlotKind(uint v) => v switch
    {
        0 => "None",
        1 => "ActiveGui",
        2 => "RejectedBlockList",
        3 => "RejectedForbidden",
        _ => v.ToString(CultureInfo.InvariantCulture)
    };

    private static string FormatSlotState(uint v) => v switch
    {
        0 => "Empty",
        1 => "Alive",
        2 => "Unloading",
        3 => "Unloaded",
        _ => v.ToString(CultureInfo.InvariantCulture)
    };

    private static string FormatShutdownPhase(uint v) => v switch
    {
        0 => "None(0)",
        1 => "CoreDetaching(1)",
        2 => "CoreDone(2)",
        3 => "UiDetaching(3)",
        4 => "UiDone(4)",
        5 => "WndDetaching(5)",
        6 => "WndDone(6)",
        7 => "CompatDone(7)",
        _ => v.ToString(CultureInfo.InvariantCulture)
    };

    private static bool HasFlag(uint flags, uint bit) => (flags & bit) != 0;

    private static Match? FindCdbMarker(string text, string marker, int startIndex = 0)
    {
        foreach (Match match in CdbMarkerRegex.Matches(text, startIndex))
        {
            if (match.Value.Contains(marker, StringComparison.Ordinal))
                return match;
        }
        return null;
    }

    private static string ExtractSection(string text, string startMarker, string endMarker)
    {
        var start = FindCdbMarker(text, startMarker);
        if (start is null)
            return string.Empty;
        var startIndex = start.Index + start.Length;
        var end = FindCdbMarker(text, endMarker, startIndex);
        return end is not null ? text[startIndex..end.Index] : text[startIndex..];
    }

    private static string? CleanCdbLine(string raw)
    {
        var line = raw.TrimEnd();
        var trimmed = line.TrimStart();
        if (trimmed.StartsWith(";", StringComparison.Ordinal) || trimmed.Contains("===GLASS_", StringComparison.Ordinal))
            return null;

        var prompt = CdbPromptRegex.Match(trimmed);
        if (prompt.Success)
        {
            trimmed = trimmed[prompt.Length..];
            if (string.IsNullOrWhiteSpace(trimmed))
                return null;
            line = trimmed;
        }

        if (CdbCommandRegex.IsMatch(trimmed))
            return null;
        return line;
    }

    private static bool ShouldRequestManagedDiagnostics(MinidumpMetadata meta) =>
        meta.Exception?.ExceptionCode == 0xE0434352u || meta.Modules.Any(m =>
            m.BaseName.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase)
            || m.BaseName.Equals("clr.dll", StringComparison.OrdinalIgnoreCase)
            || m.BaseName.Equals("mscorwks.dll", StringComparison.OrdinalIgnoreCase)
            || m.BaseName.Equals("clrjit.dll", StringComparison.OrdinalIgnoreCase));

    private static bool HasMeaningfulManagedOutput(IReadOnlyList<string> lines) => lines.Any(line =>
        line.Contains("Exception object", StringComparison.OrdinalIgnoreCase)
        || line.Contains("Exception type", StringComparison.OrdinalIgnoreCase)
        || line.Contains("OS Thread Id", StringComparison.OrdinalIgnoreCase)
        || line.Contains("StackTrace", StringComparison.OrdinalIgnoreCase)
        || (line.Contains("!", StringComparison.Ordinal) && line.Contains("System.", StringComparison.OrdinalIgnoreCase))
        || (line.Contains("Microsoft.", StringComparison.OrdinalIgnoreCase) && line.Contains(".", StringComparison.Ordinal)));

    private static bool IsCdbStackFrame(string line) => CdbStackFrameRegex.IsMatch(line.TrimStart());

    private static bool IsCdbInlineFrame(string line) =>
        line.TrimStart().StartsWith("(Inline Function)", StringComparison.Ordinal) && IsCdbStackFrame(line);

    private static bool IsCdbStackWarning(string line)
    {
        var trimmed = line.Trim();
        return (trimmed.StartsWith("WARNING:", StringComparison.OrdinalIgnoreCase) &&
                (trimmed.Contains("stack", StringComparison.OrdinalIgnoreCase) ||
                 trimmed.Contains("unwind", StringComparison.OrdinalIgnoreCase) ||
                 trimmed.Contains("frame", StringComparison.OrdinalIgnoreCase))) ||
               trimmed.StartsWith("Stack unwind", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Stack overflow", StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> GetCdbNamedGlassModules(CdbAnalysisData? cdb, IReadOnlyList<MinidumpModuleInfo> modules) =>
        GetCdbNamedModules(cdb, modules.Where(static m => m.IsGlass).ToList());

    private static List<string> GetCdbNamedModules(CdbAnalysisData? cdb, IReadOnlyList<MinidumpModuleInfo> modules)
    {
        var result = new List<string>();
        if (cdb is null)
            return result;

        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in modules)
        {
            var stem = Path.GetFileNameWithoutExtension(mod.BaseName);
            names.TryAdd(stem, mod.BaseName);
            names.TryAdd(stem.Replace('.', '_'), mod.BaseName);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Collect(string line)
        {
            foreach (Match match in CdbNamedSymbolRegex.Matches(line))
            {
                var symbol = match.Groups["symbol"].Value;
                if (symbol.Length == 0 || char.IsDigit(symbol[0]) || symbol[0] is '+' or '-' or '<' ||
                    symbol == "?" || symbol.All(Uri.IsHexDigit))
                    continue;
                var module = match.Groups["module"].Value;
                if ((names.TryGetValue(module, out var name) ||
                     names.TryGetValue(Path.GetFileNameWithoutExtension(module), out name)) && name is not null && seen.Add(name))
                    result.Add(name);
            }
        }

        if (!string.IsNullOrWhiteSpace(cdb.SymbolName))
            Collect(cdb.SymbolName);
        foreach (var line in cdb.FaultingStackLines.Where(IsCdbStackFrame))
            Collect(line);
        foreach (var line in cdb.GlassThreadBlocks.SelectMany(SplitLines).Where(IsCdbStackFrame))
            Collect(line);
        return result;
    }

    private static string TruncateAnalyzeExcerpt(string text)
    {
        if (text.Length <= MaxWindbgExcerptChars)
            return text;

        const string marker = "\r\n... [middle of !analyze output truncated]\r\n";
        var available = MaxWindbgExcerptChars - marker.Length;
        var headLimit = available * 2 / 3;
        var tailLimit = available - headLimit;
        var headEnd = text.LastIndexOf('\n', headLimit);
        if (headEnd < 0)
            headEnd = headLimit;
        var tailStart = text.IndexOf('\n', text.Length - tailLimit);
        if (tailStart < 0)
            tailStart = text.Length - tailLimit - 1;
        return text[..headEnd].TrimEnd('\r', '\n') + marker + text[(tailStart + 1)..].TrimStart('\r', '\n');
    }

    private static string? ExtractAnalyzeField(string text, string key)
    {
        foreach (var raw in SplitLines(text))
        {
            var t = raw.Trim();
            if (t.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                return t[key.Length..].Trim();
        }
        return null;
    }

    private static IEnumerable<string> SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            yield break;
        using var sr = new StringReader(text);
        while (sr.ReadLine() is { } line)
            yield return line;
    }

    private static CrashDumpReportSummary RedactSummaryPaths(CrashDumpReportSummary summary)
    {
        var d = summary.Diagnostics;
        if (d is null)
            return summary with
            {
                SymbolMode = RedactSensitivePaths(summary.SymbolMode),
                ProcessDisplay = RedactSensitivePaths(summary.ProcessDisplay),
                ExceptionDisplay = RedactSensitivePaths(summary.ExceptionDisplay),
                FaultingModuleDisplay = RedactSensitivePaths(summary.FaultingModuleDisplay),
                LikelyOwner = RedactSensitivePaths(summary.LikelyOwner),
            };
        var symbols = d.ModuleSymbols.Select(m => m with
        {
            Source = m.Source is null ? null : RedactSensitivePaths(m.Source),
            Detail = m.Detail is null ? null : RedactSensitivePaths(m.Detail),
        }).ToList();
        return summary with
        {
            SymbolMode = RedactSensitivePaths(summary.SymbolMode),
            ProcessDisplay = RedactSensitivePaths(summary.ProcessDisplay),
            ExceptionDisplay = RedactSensitivePaths(summary.ExceptionDisplay),
            FaultingModuleDisplay = RedactSensitivePaths(summary.FaultingModuleDisplay),
            LikelyOwner = RedactSensitivePaths(summary.LikelyOwner),
            Diagnostics = d with
            {
                FallbackReasons = d.FallbackReasons.Select(RedactSensitivePaths).ToList(),
                GlassStreamError = d.GlassStreamError is null ? null : RedactSensitivePaths(d.GlassStreamError),
                LikelyOwner = RedactSensitivePaths(d.LikelyOwner),
                OwnershipEvidence = d.OwnershipEvidence.Select(RedactSensitivePaths).ToList(),
                ModuleSymbols = symbols,
            },
        };
    }

    private static string? TryHashDump(string path, out string status)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxHashBytes)
            {
                status = "skipped (input exceeds 1 GiB bounded hash limit)";
                return null;
            }
            using var sha = SHA256.Create();
            status = "computed (SHA-256 from input file; no external reference)";
            return Convert.ToHexString(sha.ComputeHash(stream));
        }
        catch (Exception ex)
        {
            status = $"unavailable ({ex.GetType().Name})";
            return null;
        }
    }

    private static string WriteSummaryJson(CrashDumpReportSummary s)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("engine", s.Engine);
            w.WriteString("symbolMode", s.SymbolMode);
            w.WriteString("process", s.ProcessDisplay);
            w.WriteString("exception", s.ExceptionDisplay);
            w.WriteString("faultingModule", s.FaultingModuleDisplay);
            w.WriteString("likelyOwner", s.LikelyOwner);
            w.WriteBoolean("glassInStack", s.GlassInFaultingStack);
            w.WriteBoolean("glassLoaded", s.GlassLoadedInProcess);
            if (s.Diagnostics is { } d)
            {
                w.WritePropertyName("diagnostics");
                JsonSerializer.Serialize(w, d, CrashReportJsonContext.Default.CrashReportDiagnosticSnapshot);
            }
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static CrashDumpReportSummary? ParseSummaryJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        return new CrashDumpReportSummary(
            Engine: GetStr(r, "engine"),
            SymbolMode: GetStr(r, "symbolMode"),
            ProcessDisplay: GetStr(r, "process"),
            ExceptionDisplay: GetStr(r, "exception"),
            FaultingModuleDisplay: GetStr(r, "faultingModule"),
            LikelyOwner: GetStr(r, "likelyOwner"),
            GlassInFaultingStack: GetBool(r, "glassInStack"),
            GlassLoadedInProcess: GetBool(r, "glassLoaded"),
            Diagnostics: r.TryGetProperty("diagnostics", out var d) && d.ValueKind == JsonValueKind.Object
                ? ParseDiagnostic(d) : null);
    }

    private static CrashReportDiagnosticSnapshot? ParseDiagnostic(JsonElement element)
    {
        try
        {
            var d = element.Deserialize(CrashReportJsonContext.Default.CrashReportDiagnosticSnapshot);
            if (d is null || d.FallbackReasons is null || d.OwnershipEvidence is null || d.ModuleSymbols is null || d.Breadcrumbs is null
                || d.FallbackReasons.Any(static value => value is null) || d.OwnershipEvidence.Any(static value => value is null)
                || d.ModuleSymbols.Any(static value => value is null) || d.Breadcrumbs.Any(static value => value is null))
                return null;
            return d;
        }
        catch { return null; }
    }

    private static string GetStr(JsonElement el, string prop, string fallback = "") =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? fallback)
            : fallback;

    private static bool GetBool(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) && v.GetBoolean();

    private static void TryKillTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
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
}
