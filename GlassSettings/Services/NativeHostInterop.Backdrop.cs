using System.Runtime.InteropServices;

namespace GlassSettings.Services;

/// <summary>
/// Зонд состояния бэкдропа окна (GlassSettings.Native → accent policy, политика ОС).
/// Только чтение: материал применяет WinAppSDK, зонд ничего не меняет.
/// План: GlassSettings/docs/win10-glasssettings-backdrop-plan.md (Э0).
/// </summary>
public static partial class NativeHostInterop
{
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
        probe = default;
        if (hwnd == IntPtr.Zero)
            return false;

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
    }

    [DllImport(Dll, EntryPoint = "GlassSettings_QueryWindowBackdropState")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_QueryWindowBackdropState(
        IntPtr hwnd,
        ref WindowBackdropProbe probe);
}
