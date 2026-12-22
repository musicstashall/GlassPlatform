using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace GlassUIStudio.Services;

/// <summary>Registry contract for GlassUIStudio (same root style as GlassSettings).</summary>
public static class StudioRegistry
{
    public const string SubKey = @"Software\StanislavKa\GlassPlatform\GlassUIStudio";
    public const string UiLanguageValue = "UiLanguage";
    public const string MainWindowPlacementValue = "MainWindowPlacement";
}

/// <summary>
/// Window size/position persistence in HKCU\Software\StanislavKa\GlassPlatform\GlassUIStudio.
/// Binary layout mirrors GlassSettings WindowPlacementStore (44 bytes).
/// </summary>
public static class StudioWindowPlacement
{
    public const int MinWindowW = 1000;
    public const int MinWindowH = 620;
    private const int DefaultWindowW = 1180;
    private const int DefaultWindowH = 720;
    private const int MinVisiblePx = 64;

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const int SpiGetWorkArea = 0x0030;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint param, ref NativeRect value, uint winIni);

    public static (int showCmd, int left, int top, int width, int height) LoadOrDefault()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StudioRegistry.SubKey, writable: false);
            if (key?.GetValue(StudioRegistry.MainWindowPlacementValue) is byte[] { Length: >= 44 } blob)
            {
                var show = BitConverter.ToInt32(blob, 8);
                var left = BitConverter.ToInt32(blob, 24);
                var top = BitConverter.ToInt32(blob, 28);
                var right = BitConverter.ToInt32(blob, 32);
                var bottom = BitConverter.ToInt32(blob, 36);
                if (right > left && bottom > top)
                    return Sanitize((show, left, top, right - left, bottom - top));
            }
        }
        catch (Exception ex)
        {
            StudioLog.Warn("window placement load failed: " + ex.Message);
        }
        return DefaultPlacement();
    }

    public static void Save(int showCmd, int left, int top, int width, int height)
    {
        if (width <= 0 || height <= 0 || !IsVisibleOnSomeScreen(left, top, width, height))
            return;
        try
        {
            var blob = new byte[44];
            BitConverter.GetBytes(44).CopyTo(blob, 0);
            BitConverter.GetBytes(showCmd).CopyTo(blob, 8);
            BitConverter.GetBytes(left).CopyTo(blob, 24);
            BitConverter.GetBytes(top).CopyTo(blob, 28);
            BitConverter.GetBytes(left + width).CopyTo(blob, 32);
            BitConverter.GetBytes(top + height).CopyTo(blob, 36);
            using var key = Registry.CurrentUser.CreateSubKey(StudioRegistry.SubKey, writable: true);
            key?.SetValue(StudioRegistry.MainWindowPlacementValue, blob, RegistryValueKind.Binary);
            StudioLog.Info($"window placement saved: {width}x{height} @ {left},{top}");
        }
        catch (Exception ex)
        {
            StudioLog.Warn("window placement save failed: " + ex.Message);
        }
    }

    private static (int showCmd, int left, int top, int width, int height) DefaultPlacement()
    {
        if (!TryGetPrimaryWorkArea(out var wx, out var wy, out var ww, out var wh))
            return (1, 100, 100, DefaultWindowW, DefaultWindowH);

        var width = Math.Min(DefaultWindowW, Math.Max(Math.Min(MinWindowW, ww), ww - 60));
        var height = Math.Min(DefaultWindowH, Math.Max(Math.Min(MinWindowH, wh), wh - 60));
        return (
            1,
            wx + Math.Max(0, (ww - width) / 2),
            wy + Math.Max(0, (wh - height) / 2),
            Math.Max(1, width),
            Math.Max(1, height));
    }

    private static (int showCmd, int left, int top, int width, int height) Sanitize(
        (int showCmd, int left, int top, int width, int height) placement)
    {
        if (IsVisibleOnSomeScreen(placement.left, placement.top, placement.width, placement.height))
            return placement;
        return DefaultPlacement();
    }

    private static bool IsVisibleOnSomeScreen(int left, int top, int width, int height)
    {
        var vx = GetSystemMetrics(SmXVirtualScreen);
        var vy = GetSystemMetrics(SmYVirtualScreen);
        var vw = GetSystemMetrics(SmCxVirtualScreen);
        var vh = GetSystemMetrics(SmCyVirtualScreen);
        if (vw <= 0 || vh <= 0)
            return true;
        var overlapX = Math.Min(left + width, vx + vw) - Math.Max(left, vx);
        var overlapY = Math.Min(top + height, vy + vh) - Math.Max(top, vy);
        return overlapX >= MinVisiblePx && overlapY >= MinVisiblePx;
    }

    private static bool TryGetPrimaryWorkArea(out int left, out int top, out int width, out int height)
    {
        var rect = default(NativeRect);
        left = top = width = height = 0;
        if (!SystemParametersInfo(SpiGetWorkArea, 0, ref rect, 0))
            return false;
        left = rect.Left;
        top = rect.Top;
        width = Math.Max(0, rect.Right - rect.Left);
        height = Math.Max(0, rect.Bottom - rect.Top);
        return width > 0 && height > 0;
    }
}
