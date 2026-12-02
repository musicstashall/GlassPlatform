using System.Runtime.InteropServices;

namespace GlassSettings.Services;

/// <summary>
/// Нативный контракт backdrop окна: read-only зонд состояния/политики, измерение пикселей
/// и проверяемая запись собственного WCA_ACCENT_POLICY для GlassSettings на Windows 10.
/// </summary>
public static partial class NativeHostInterop
{
    internal static bool InstallNativeCrashDiagnostics(string? logPath)
    {
        if (string.IsNullOrWhiteSpace(logPath))
            return false;

        try { return Native_InstallCrashDiagnostics(logPath); }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        catch (BadImageFormatException) { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WindowBackdropProbe
    {
        public uint BuildNumber;
        public int HasAccentPolicy;
        public uint AccentState;
        public uint AccentFlags;
        public uint GradientAbgr;
        public int NoRedirectionBitmap;
        public uint Style;
        public uint ExStyle;
        public int DwmCloaked;
        public int HighContrast;
        public int TransparencyEnabled;
        public int RemoteSession;
        public int OnAcPower;
        public int BatterySaver;
        public int WindowVisible;
        public int ForegroundWindow;
        public uint LastError;
    }

    public static bool TryQueryWindowBackdropState(IntPtr hwnd, out WindowBackdropProbe probe)
    {
        if (hwnd != IntPtr.Zero)
            return TryQueryBackdropState(hwnd, out probe);

        probe = default;
        return false;
    }

    internal static bool TryReadWin10BackdropPolicy(out WindowBackdropProbe probe) =>
        TryQueryBackdropState(IntPtr.Zero, out probe);

    private static bool TryQueryBackdropState(IntPtr hwnd, out WindowBackdropProbe probe)
    {
        probe = default;
        try
        {
            return Native_QueryWindowBackdropState(hwnd, ref probe);
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WindowBackdropWriteResult
    {
        public int SetAttempted;
        public int SetSucceeded;
        public uint SetError;
        public uint AccentState;
        public uint AccentFlags;
        public uint TintAbgr;
        public int ClipRequired;
        public int ClipResult;

        public readonly bool IsApplied =>
            SetAttempted != 0 && SetSucceeded != 0 && (ClipRequired == 0 || ClipResult >= 0);
    }

    internal static WindowBackdropWriteResult WriteWin10WindowBackdrop(
        IntPtr hwnd, bool darkMode, int effectType, uint tintAbgr)
    {
        try
        {
            Native_WriteWin10WindowBackdropV1(hwnd, darkMode, effectType, tintAbgr, out var result);
            return result;
        }
        catch (DllNotFoundException)
        {
            return new WindowBackdropWriteResult { SetError = 126 };
        }
        catch (EntryPointNotFoundException)
        {
            return new WindowBackdropWriteResult { SetError = 127 };
        }
        catch (BadImageFormatException)
        {
            return new WindowBackdropWriteResult { SetError = 193 };
        }
    }

    internal static bool CommitWin10WindowBackdrop(IntPtr hwnd, bool flush)
    {
        if (hwnd == IntPtr.Zero)
            return false;

        try { return Native_CommitWin10WindowBackdropV1(hwnd, flush); }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        catch (BadImageFormatException) { return false; }
    }

    internal enum Win10BackdropGeometryPhase
    {
        WindowPosChanged = 0,
        EnterSizeMove = 1,
        ExitSizeMove = 2,
    }

    private static bool _win10GeometrySyncAvailable = true;

    internal static bool SyncWin10WindowBackdropGeometry(
        IntPtr hwnd,
        Win10BackdropGeometryPhase phase)
    {
        if (hwnd == IntPtr.Zero || !_win10GeometrySyncAvailable)
            return false;

        try { return Native_SyncWin10WindowBackdropGeometryV1(hwnd, phase); }
        catch (DllNotFoundException)
        {
            _win10GeometrySyncAvailable = false;
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            _win10GeometrySyncAvailable = false;
            return false;
        }
        catch (BadImageFormatException)
        {
            _win10GeometrySyncAvailable = false;
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WindowPixelStats
    {
        public int Ok;
        public int Captured;
        public uint Width;
        public uint Height;
        public int Contrast;
        public int Levels;
        public int Alpha;
        public int Luma;
        public uint LastError;
    }

    /// <summary>
    /// Снять окно и вернуть статистику пикселей. <paramref name="fromScreen"/> = false —
    /// PrintWindow окна, true — копия экрана в прямоугольнике клиента (то, что видит пользователь).
    /// </summary>
    public static bool TryMeasureWindowPixels(IntPtr hwnd, bool fromScreen, out WindowPixelStats stats)
    {
        stats = default;
        if (hwnd == IntPtr.Zero)
            return false;

        try
        {
            return Native_MeasureWindowPixels(hwnd, fromScreen, ref stats);
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    [DllImport(
        Dll,
        EntryPoint = "GlassSettings_InstallCrashDiagnosticsV1",
        ExactSpelling = true,
        CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_InstallCrashDiagnostics(
        [MarshalAs(UnmanagedType.LPWStr)] string logPath);

    [DllImport(Dll, EntryPoint = "GlassSettings_MeasureWindowPixels")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_MeasureWindowPixels(
        IntPtr hwnd,
        [MarshalAs(UnmanagedType.Bool)] bool fromScreen,
        ref WindowPixelStats stats);

    [DllImport(Dll, EntryPoint = "GlassSettings_QueryWindowBackdropState")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_QueryWindowBackdropState(
        IntPtr hwnd,
        ref WindowBackdropProbe probe);

    [DllImport(Dll, EntryPoint = "GlassSettings_WriteWin10WindowBackdropV1", ExactSpelling = true)]
    private static extern void Native_WriteWin10WindowBackdropV1(
        IntPtr hwnd,
        [MarshalAs(UnmanagedType.Bool)] bool darkMode,
        int effectType,
        uint tintAbgr,
        out WindowBackdropWriteResult result);

    [DllImport(Dll, EntryPoint = "GlassSettings_CommitWin10WindowBackdropV1", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_CommitWin10WindowBackdropV1(
        IntPtr hwnd,
        [MarshalAs(UnmanagedType.Bool)] bool flush);

    [DllImport(Dll, EntryPoint = "GlassSettings_SyncWin10WindowBackdropGeometryV1", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_SyncWin10WindowBackdropGeometryV1(
        IntPtr hwnd,
        Win10BackdropGeometryPhase phase);
}
