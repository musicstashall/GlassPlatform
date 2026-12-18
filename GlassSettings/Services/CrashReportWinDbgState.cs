using GlassSettings.Core.Registry;

namespace GlassSettings.Services;

/// <summary>Shared installation state so System and Home show the same result and never start duplicate installs.</summary>
internal static class CrashReportWinDbgState
{
    private static readonly object Gate = new();
    private static Task? _detection;
    private static Task<WinDbgInstallResult>? _installation;
    private static CancellationTokenSource? _installCts;
    private static CancellationToken _installToken;
    private static WinDbgInstallInfo? _info;
    private static WinDbgInstallProgress? _progress;
    private static string? _error;
    private static bool _installing;
    private static int _generation;

    public static event EventHandler? Changed;
    /// <summary>Detection or an installation transition changed notice eligibility or action availability.</summary>
    public static event EventHandler? NoticeChanged;

    public static WinDbgInstallInfo? Info { get { lock (Gate) return _info; } }
    public static WinDbgInstallProgress? Progress { get { lock (Gate) return _progress; } }
    public static string? Error { get { lock (Gate) return _error; } }
    public static bool IsInstalling { get { lock (Gate) return _installing; } }

    public static bool ShouldShowNotice()
    {
        var opts = GlassSettingsRegistry.ReadCrashReportOptions();
        if (!opts.Enabled || !opts.AllowWinDbgDownload)
            return false;
        lock (Gate)
            return _info is not { IsInstalled: true } && (_installing || _info is { IsInstalled: false });
    }

    public static Task RefreshAsync()
    {
        Task task;
        lock (Gate)
        {
            if (_installing)
                return Task.CompletedTask;
            if (_detection is { IsCompleted: false })
                return _detection;
            var generation = _generation;
            _detection = task = Task.Run(() =>
            {
                WinDbgInstallInfo detected;
                try { detected = WinDbgInstallerService.DetectInstalled(); }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"WinDbg detection failed: {ex.GetType().Name}");
                    return;
                }
                bool noticeChanged;
                lock (Gate)
                {
                    if (_installing || generation != _generation)
                        return;
                    noticeChanged = _info?.IsInstalled != detected.IsInstalled;
                    _info = detected;
                }
                Publish();
                if (noticeChanged)
                    PublishNotice();
            });
        }
        return task;
    }

    public static Task<WinDbgInstallResult> InstallAsync()
    {
        Task<WinDbgInstallResult> task;
        lock (Gate)
        {
            if (_installation is { IsCompleted: false } && _installing)
                return _installation;
            _installing = true;
            _generation++;
            _error = null;
            _progress = new WinDbgInstallProgress(WinDbgInstallStage.Checking, 0, 0, null);
            _installCts = new CancellationTokenSource();
            var token = _installToken = _installCts.Token;
            _installation = task = Task.Run(() => InstallCoreAsync(token));
        }
        Publish();
        PublishNotice();
        return task;
    }

    public static void Cancel()
    {
        CancellationTokenSource? cts;
        lock (Gate)
            cts = _installCts;
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private static void Publish() => Changed?.Invoke(null, EventArgs.Empty);

    private static void PublishNotice() => NoticeChanged?.Invoke(null, EventArgs.Empty);

    private static async Task<WinDbgInstallResult> InstallCoreAsync(CancellationToken token)
    {
        var progress = new Progress<WinDbgInstallProgress>(value =>
        {
            lock (Gate)
            {
                if (!_installing || _installToken != token)
                    return;
                _progress = value;
            }
            Publish();
        });
        try
        {
            var result = await WinDbgInstallerService.InstallAsync(progress, token).ConfigureAwait(false);
            lock (Gate)
            {
                _info = result.Info;
                _error = result.Succeeded || result.Cancelled ? null : result.ErrorMessage;
                _progress = null;
                _installing = false;
                _installCts?.Dispose();
                _installCts = null;
                _installToken = default;
            }
            Publish();
            PublishNotice();
            return result;
        }
        catch (Exception ex)
        {
            lock (Gate)
            {
                _error = ex.Message;
                _progress = null;
                _installing = false;
                _installCts?.Dispose();
                _installCts = null;
                _installToken = default;
            }
            Publish();
            PublishNotice();
            return new WinDbgInstallResult(false, false, Info ?? new WinDbgInstallInfo(false, null, null, null, null, false), ex.Message);
        }
    }
}
