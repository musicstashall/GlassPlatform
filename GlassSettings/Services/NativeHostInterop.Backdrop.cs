using System.Runtime.InteropServices;

namespace GlassSettings.Services;

public static partial class NativeHostInterop
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Win10BackdropPolicy
    {
        public int HighContrast;
        public int TransparencyEnabled;
        public int RemoteSession;
        public int BatterySaver;
    }

    internal static bool TryReadWin10BackdropPolicy(out Win10BackdropPolicy policy)
    {
        policy = default;
        try { return Native_ReadWin10BackdropPolicyV1(ref policy); }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        catch (BadImageFormatException) { return false; }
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
        IntPtr hwnd,
        bool darkMode,
        int effectType,
        uint tintAbgr)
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
    private static bool _win10TintAnimationAvailable = true;
    private static bool _win10BackdropMessageAvailable = true;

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

    internal static bool TryAnimateWin10WindowTint(
        IntPtr hwnd,
        bool darkMode,
        int effectType,
        uint tintAbgr,
        uint durationMs)
    {
        if (hwnd == IntPtr.Zero || !_win10TintAnimationAvailable)
            return false;

        try
        {
            return Native_AnimateWin10WindowTintV1(
                hwnd,
                darkMode,
                effectType,
                tintAbgr,
                durationMs);
        }
        catch (DllNotFoundException)
        {
            _win10TintAnimationAvailable = false;
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            _win10TintAnimationAvailable = false;
            return false;
        }
        catch (BadImageFormatException)
        {
            _win10TintAnimationAvailable = false;
            return false;
        }
    }

    internal static void CancelWin10WindowTintAnimation(IntPtr hwnd, bool clearCache = false)
    {
        if (hwnd == IntPtr.Zero || !_win10TintAnimationAvailable)
            return;

        try { Native_CancelWin10WindowTintAnimationV1(hwnd, clearCache); }
        catch (DllNotFoundException) { _win10TintAnimationAvailable = false; }
        catch (EntryPointNotFoundException) { _win10TintAnimationAvailable = false; }
        catch (BadImageFormatException) { _win10TintAnimationAvailable = false; }
    }

    internal static bool TryHandleWin10BackdropMessage(IntPtr hwnd, uint msg, IntPtr wParam)
    {
        if (hwnd == IntPtr.Zero || !_win10BackdropMessageAvailable)
            return false;

        try { return Native_HandleWin10BackdropMessageV1(hwnd, msg, wParam); }
        catch (DllNotFoundException)
        {
            _win10BackdropMessageAvailable = false;
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            _win10BackdropMessageAvailable = false;
            return false;
        }
        catch (BadImageFormatException)
        {
            _win10BackdropMessageAvailable = false;
            return false;
        }
    }

    [DllImport(Dll, EntryPoint = "GlassSettings_ReadWin10BackdropPolicyV1", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_ReadWin10BackdropPolicyV1(ref Win10BackdropPolicy policy);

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

    [DllImport(Dll, EntryPoint = "GlassSettings_AnimateWin10WindowTintV1", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_AnimateWin10WindowTintV1(
        IntPtr hwnd,
        [MarshalAs(UnmanagedType.Bool)] bool darkMode,
        int effectType,
        uint tintAbgr,
        uint durationMs);

    [DllImport(Dll, EntryPoint = "GlassSettings_CancelWin10WindowTintAnimationV1", ExactSpelling = true)]
    private static extern void Native_CancelWin10WindowTintAnimationV1(
        IntPtr hwnd,
        [MarshalAs(UnmanagedType.Bool)] bool clearCache);

    [DllImport(Dll, EntryPoint = "GlassSettings_HandleWin10BackdropMessageV1", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_HandleWin10BackdropMessageV1(
        IntPtr hwnd,
        uint msg,
        IntPtr wParam);
}
