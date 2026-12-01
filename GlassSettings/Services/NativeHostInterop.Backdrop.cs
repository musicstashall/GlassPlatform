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

    /// <summary>
    /// Win10 (&lt; 22000): поставить окну материал по профилю GS (<paramref name="effectType"/> 3/4
    /// и тинт ABGR). Вызывать только на UI-потоке окна. false — не Win10, окно или профиль не подошли.
    /// </summary>
    public static bool TryApplyWin10WindowBackdrop(IntPtr hwnd, bool darkMode, int effectType, uint tintAbgr)
    {
        if (hwnd == IntPtr.Zero)
            return false;

        try
        {
            return Native_ApplyWin10WindowBackdrop(hwnd, darkMode, effectType, tintAbgr);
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

    /// <summary>
    /// Win10: «эталонное» применение accent без обвязки платформы (без blur-rect/1px-толчка).
    /// Диагностика: если акрил виден только так — виновата обвязка, а не ОС.
    /// </summary>
    public static bool TryApplyWin10RawAccent(IntPtr hwnd, int accentState, uint tintAbgr)
    {
        if (hwnd == IntPtr.Zero)
            return false;

        try
        {
            return Native_ApplyWin10RawAccent(hwnd, accentState, tintAbgr);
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

    /// <summary>
    /// Статистика пикселей окна: единственное измерение «что реально на экране».
    /// Спрашивать у DWM «применён ли accent» на 18363 бессмысленно (GWCA отвечает err=87),
    /// поэтому материал подтверждается содержимым кадра.
    /// </summary>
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

    /// <summary>Win10: снять SWCA-акрил окна (ACCENT_DISABLED + сброс области обрезки).</summary>
    public static void ClearWin10WindowBackdrop(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return;

        try
        {
            Native_ClearWin10WindowBackdrop(hwnd);
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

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

    [DllImport(Dll, EntryPoint = "GlassSettings_ApplyWin10WindowBackdrop")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_ApplyWin10WindowBackdrop(
        IntPtr hwnd,
        bool darkMode,
        int effectType,
        uint tintAbgr);

    [DllImport(Dll, EntryPoint = "GlassSettings_ApplyWin10RawAccent")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_ApplyWin10RawAccent(
        IntPtr hwnd,
        int accentState,
        uint tintAbgr);

    [DllImport(Dll, EntryPoint = "GlassSettings_ClearWin10WindowBackdrop")]
    private static extern void Native_ClearWin10WindowBackdrop(IntPtr hwnd);
}
