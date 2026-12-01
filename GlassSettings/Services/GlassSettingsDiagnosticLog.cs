using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using GlassSettings.Core.Registry;
using Microsoft.UI.Xaml;

namespace GlassSettings.Services;

/// <summary>
/// Постоянный диагностический журнал GlassSettings. Файл находится на рабочем столе и
/// открывается в append-режиме: новый запуск не стирает предыдущие сеансы.
/// </summary>
internal static class GlassSettingsDiagnosticLog
{
    private const string FileName = "GlassSettings-diagnostics.log";
    private static readonly object Gate = new();
    private static StreamWriter? _writer;
    private static Channel<string>? _channel;
    private static Task? _pump;
    private static string? _path;
    private static bool _initialized;

    public static string? Path
    {
        get
        {
            EnsureInitialized();
            return _path;
        }
    }

    public static void BeginSession()
    {
        EnsureInitialized();
        var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "unknown";
        Write("Session", new string('=', 88));
        Write("Session", $"BEGIN pid={Environment.ProcessId} version={version} "
            + $"os={Environment.OSVersion.VersionString} process={RuntimeInformation.ProcessArchitecture} "
            + $"framework={RuntimeInformation.FrameworkDescription} path={_path ?? "unavailable"}");
        Write(
            "Session",
            $"native-fault-diagnostics={(NativeHostInterop.InstallNativeCrashDiagnostics(_path) ? "installed" : "unavailable")}");
        WriteStartupThemeSnapshot("launch");
    }

    /// <summary>Допечатать конец сессии и дать фоновой очереди короткое время на flush.</summary>
    public static void EndSession()
    {
        Write("Session", $"END pid={Environment.ProcessId}");
        Channel<string>? channel;
        Task? pump;
        lock (Gate)
        {
            channel = _channel;
            pump = _pump;
            channel?.Writer.TryComplete();
        }

        try { _ = pump?.Wait(TimeSpan.FromSeconds(1)); }
        catch (Exception ex) { Debug.WriteLine($"[GlassSettings][Diagnostics] flush failed: {ex.Message}"); }
    }

    public static void WriteStartupThemeSnapshot(string phase)
    {
        try
        {
            var appsLight = WindowsPersonalizationService.ReadAppsUseLightTheme();
            var systemLight = WindowsPersonalizationService.ReadSystemUsesLightTheme();
            var appMode = GlassSettingsRegistry.ReadAppTheme();
            var backdrop = GlassSettingsRegistry.ReadWindowBackdrop().NormalizeForCurrentOs();
            var requested = TryGetApplicationRequestedTheme();
            Write("Theme", $"{phase}: windowsApps={LightDark(appsLight)} "
                + $"windowsSystem={LightDark(systemLight)} gsMode={appMode} "
                + $"resolvedGs={(AppThemeVisualResolver.ResolveIsDarkMode() ? "Dark" : "Light")} "
                + $"applicationRequested={requested} backdrop={backdrop} "
                + $"transparency={(WindowsPersonalizationService.ReadTransparencyEffects() ? "on" : "off")}");
        }
        catch (Exception ex)
        {
            WriteException("Theme", $"{phase}: startup theme snapshot failed", ex);
        }
    }

    public static void Write(string category, string message)
    {
        EnsureInitialized();
        var normalized = message.Replace('\r', ' ').Replace('\n', ' ');
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} "
            + $"[pid:{Environment.ProcessId} tid:{Environment.CurrentManagedThreadId}] "
            + $"[{category}] {normalized}";

        Debug.WriteLine($"[GlassSettings][{category}] {normalized}");

        // Диск не блокирует UI-поток смены темы: порядок строк сохраняет single-reader channel.
        _channel?.Writer.TryWrite(line);
    }

    public static void WriteException(string category, string context, Exception exception) =>
        Write(category, $"{context}: 0x{exception.HResult:X8} {exception.GetType().Name}: "
            + $"{exception.Message} | {exception.StackTrace ?? "stack=none"}");

    private static void EnsureInitialized()
    {
        if (_initialized)
            return;

        lock (Gate)
        {
            if (_initialized)
                return;

            _initialized = true;
            try
            {
                var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (string.IsNullOrWhiteSpace(desktop))
                    throw new DirectoryNotFoundException("DesktopDirectory is empty.");

                Directory.CreateDirectory(desktop);
                _path = System.IO.Path.Combine(desktop, FileName);
                var stream = new FileStream(
                    _path,
                    FileMode.Append,
                    FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
                _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
                {
                    AutoFlush = true
                };
                _channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
                {
                    SingleReader = true,
                    SingleWriter = false,
                    AllowSynchronousContinuations = false
                });
                _pump = Task.Run(PumpAsync);
            }
            catch (Exception ex)
            {
                _path = null;
                Debug.WriteLine($"[GlassSettings][Diagnostics] open desktop log failed: {ex}");
                DisposeWriterNoThrow();
            }
        }
    }

    private static async Task PumpAsync()
    {
        var channel = _channel;
        var writer = _writer;
        if (channel is null || writer is null)
            return;

        try
        {
            await foreach (var line in channel.Reader.ReadAllAsync().ConfigureAwait(false))
                writer.WriteLine(line);
            writer.Flush();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GlassSettings][Diagnostics] write failed: {ex}");
        }
        finally
        {
            lock (Gate)
            {
                _channel = null;
                DisposeWriterNoThrow();
            }
        }
    }

    private static string TryGetApplicationRequestedTheme()
    {
        try { return Application.Current?.RequestedTheme.ToString() ?? "none"; }
        catch (Exception ex) { return $"unavailable(0x{ex.HResult:X8})"; }
    }

    private static string LightDark(bool light) => light ? "Light" : "Dark";

    private static void DisposeWriterNoThrow()
    {
        try { _writer?.Dispose(); }
        catch { /* logging must never terminate the app */ }
        _writer = null;
    }
}
