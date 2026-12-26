using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace GlassUIStudio.Services;

/// <summary>Registry contract for GlassUIStudio (same root style as GlassSettings).</summary>
public static class StudioRegistry
{
    public const string SubKey = @"Software\StanislavKa\GlassPlatform\GlassUIStudio";
    public const string UiLanguageValue = "UiLanguage";
    public const string MainWindowPlacementValue = "MainWindowPlacement";
    public const string LayoutLeftWidthValue = "LayoutLeftWidth";
    public const string LayoutRightWidthValue = "LayoutRightWidth";
    public const string LayoutCenterTopHeightValue = "LayoutCenterTopHeight";
    public const string LayoutLeftTopHeightValue = "LayoutLeftTopHeight";
    public const string AutoProbeValue = "AutoProbe";
    public const string UnloadProbeValue = "UnloadProbeAfterTrace";
    // Выбранные API зонда списком имён через запятую (устойчиво к росту
    // и перестановкам ProbeApis). Позиционная QWord-маска — легаси:
    // читается один раз при миграции, пишется для старых сборок.
    // Отсутствует и то и другое — все включены (как по умолчанию).
    public const string ProbeApisNamesValue = "ProbeApisNames";
    public const string ProbeApisMaskValue = "ProbeApisMask";
}

/// <summary>Draggable panel layout (splitters) in HKCU, mirroring the preview mockup's localStorage.</summary>
public static class StudioLayout
{
    public static (int Left, int Right, int CenterTop, int LeftTop) Load()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StudioRegistry.SubKey, writable: false);
            int Read(string name, int fallback) =>
                key?.GetValue(name) is int v && v > 0 ? v : fallback;
            return (Read(StudioRegistry.LayoutLeftWidthValue, 0),
                    Read(StudioRegistry.LayoutRightWidthValue, 0),
                    Read(StudioRegistry.LayoutCenterTopHeightValue, 0),
                    Read(StudioRegistry.LayoutLeftTopHeightValue, 0));
        }
        catch (Exception ex)
        {
            StudioLog.Warn("layout load failed: " + ex.Message);
            return (0, 0, 0, 0);
        }
    }

    public static void Save(int left, int right, int centerTop, int leftTop)
    {
        if (left <= 0 || right <= 0)
            return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(StudioRegistry.SubKey, writable: true);
            key?.SetValue(StudioRegistry.LayoutLeftWidthValue, left, RegistryValueKind.DWord);
            key?.SetValue(StudioRegistry.LayoutRightWidthValue, right, RegistryValueKind.DWord);
            key?.SetValue(StudioRegistry.LayoutCenterTopHeightValue, centerTop, RegistryValueKind.DWord);
            key?.SetValue(StudioRegistry.LayoutLeftTopHeightValue, leftTop, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("layout save failed: " + ex.Message);
        }
    }
}

/// <summary>
/// Window size/position persistence in HKCU\Software\StanislavKa\GlassPlatform\GlassUIStudio.
/// Binary layout mirrors GlassSettings WindowPlacementStore (44 bytes).
/// </summary>
public static class StudioWindowPlacement
{
    public const int MinWindowW = 1080;
    public const int MinWindowH = 620;
    private const int DefaultWindowW = 1180;
    private const int DefaultWindowH = 720;
    private const int SpiGetWorkArea = 0x0030;
    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public uint CbSize;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT point, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfoEx info);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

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
        if (width <= 0 || height <= 0)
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
        // Не просто «пересекается с виртуальным экраном», а целиком внутри
        // рабочей области монитора, ближайшего к центру окна: после смены
        // монитора/DPI окно не уезжает за край и не теряется за пределами.
        var (showCmd, left, top, width, height) = placement;
        width = Math.Max(width, 1);
        height = Math.Max(height, 1);
        var center = new POINT { X = left + width / 2, Y = top + height / 2 };
        var monitor = MonitorFromPoint(center, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
            return DefaultPlacement();
        var info = new MonitorInfoEx { CbSize = (uint)Marshal.SizeOf<MonitorInfoEx>() };
        if (!GetMonitorInfoW(monitor, ref info))
            return DefaultPlacement();
        var work = info.Work;
        var workW = Math.Max(1, work.Right - work.Left);
        var workH = Math.Max(1, work.Bottom - work.Top);
        var clampedLeft = width <= workW
            ? Math.Clamp(left, work.Left, work.Right - width)
            : work.Left;
        var clampedTop = height <= workH
            ? Math.Clamp(top, work.Top, work.Bottom - height)
            : work.Top;
        return (showCmd, clampedLeft, clampedTop, width, height);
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

/// <summary>«Авто зондирование»: авто-трасса при захвате цели (по умолчанию вкл.).</summary>
public static class StudioAutoProbe
{
    public static bool Load()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StudioRegistry.SubKey, writable: false);
            return key?.GetValue(StudioRegistry.AutoProbeValue) is int v ? v != 0 : true;
        }
        catch (Exception ex)
        {
            StudioLog.Warn("auto probe load failed: " + ex.Message);
            return true;
        }
    }

    public static void Save(bool on)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(StudioRegistry.SubKey, writable: true);
            key?.SetValue(StudioRegistry.AutoProbeValue, on ? 1 : 0, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("auto probe save failed: " + ex.Message);
        }
    }
}

/// <summary>Выгрузка зонда (GlassCore.dll) из процесса после трассировки (по умолчанию вкл.).</summary>
public static class StudioProbeUnload
{
    public static bool Load()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StudioRegistry.SubKey, writable: false);
            return key?.GetValue(StudioRegistry.UnloadProbeValue) is int v ? v != 0 : true;
        }
        catch (Exception ex)
        {
            StudioLog.Warn("probe unload load failed: " + ex.Message);
            return true;
        }
    }

    public static void Save(bool on)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(StudioRegistry.SubKey, writable: true);
            key?.SetValue(StudioRegistry.UnloadProbeValue, on ? 1 : 0, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("probe unload save failed: " + ex.Message);
        }
    }
}

/// <summary>Выбранные API зонда: список имён (устойчив к перестановкам
/// и росту ProbeApis — позиционная битовая маска при росте списка
/// молча «уезжала» и выключала чужие API). Легаси-QWord мигрирует один
/// раз при загрузке; отсутствует и то и другое — все включены.</summary>
public static class StudioProbeApis
{
    public static HashSet<string>? LoadNames(IReadOnlyList<string> allApis)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StudioRegistry.SubKey, writable: false);
            if (key?.GetValue(StudioRegistry.ProbeApisNamesValue) is string saved)
            {
                return new HashSet<string>(
                    saved.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                    StringComparer.OrdinalIgnoreCase);
            }
            var raw = key?.GetValue(StudioRegistry.ProbeApisMaskValue);
            if (raw is long or ulong)
            {
                var mask = raw is long l ? (ulong)l : (ulong)raw;
                if (mask == 0)
                    return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                // Биты за старшим установленным считаем включёнными:
                // в старую маску APIs новее неё не попадали и выглядели
                // выключенными, хотя пользователь их не трогал.
                var highest = -1;
                for (var b = 63; b >= 0; b--)
                {
                    if ((mask & (1UL << b)) != 0)
                    {
                        highest = b;
                        break;
                    }
                }
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < allApis.Count; i++)
                {
                    if (i > highest || (mask & (1UL << i)) != 0)
                        names.Add(allApis[i]);
                }
                return names;
            }
            return null;
        }
        catch (Exception ex)
        {
            StudioLog.Warn("probe apis load failed: " + ex.Message);
            return null;
        }
    }

    public static void SaveNames(IEnumerable<string> enabledNames, ulong legacyMask)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(StudioRegistry.SubKey, writable: true);
            if (key is null)
                return;
            key.SetValue(StudioRegistry.ProbeApisNamesValue,
                string.Join(",", enabledNames), RegistryValueKind.String);
            key.SetValue(StudioRegistry.ProbeApisMaskValue, legacyMask, RegistryValueKind.QWord);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("probe apis save failed: " + ex.Message);
        }
    }
}
