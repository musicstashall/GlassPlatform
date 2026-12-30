using System.Runtime.InteropServices;
using Microsoft.Win32;
using Windows.System;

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
    public const string ActivateWindowBeforeTraceValue = "ActivateWindowBeforeTrace";
    public const string ActivateWindowDwellMsValue = "ActivateWindowDwellMs";
    public const string TraceMaxRecordsValue = "TraceMaxRecords";
    // Маска выбранных API зонда: один QWord, бит i — ProbeApis[i] включён.
    // Отсутствует — все включены (как по умолчанию).
    public const string ProbeApisMaskValue = "ProbeApisMask";
    public const string ThemeValue = "StudioTheme";
    public const string WindowBackdropValue = "WindowBackdrop";
    public const string WindowBusyOverlayModeValue = "WindowBusyOverlayMode";
    public const string ProbeHotkeyModifiersValue = "ProbeHotkeyModifiers";
    public const string ProbeHotkeyVkValue = "ProbeHotkeyVk";
    // Владелец HUD между экземплярами студии: "pid;hwnd;время старта процесса".
    // Через это значение новый владелец находит окно, которому отправляет
    // сообщение «отпусти HUD».
    public const string HudOwnerValue = "HudOwner";
    // Последние проекты (до десяти путей, свежие первыми) — для сплит-меню
    // «Открыть» в ленте.
    public const string RecentProjectsValue = "RecentProjects";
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

/// <summary>Активация исследуемого окна перед трассировкой: тумблер
/// (по умолчанию вкл.) и dwell-пауза HUD-курсора над окном, мс
/// (по умолчанию 1000).</summary>
public static class StudioActivateWindow
{
    public static bool LoadEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StudioRegistry.SubKey, writable: false);
            return key?.GetValue(StudioRegistry.ActivateWindowBeforeTraceValue) is int v ? v != 0 : true;
        }
        catch (Exception ex)
        {
            StudioLog.Warn("activate window load failed: " + ex.Message);
            return true;
        }
    }

    public static int LoadDwellMs()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StudioRegistry.SubKey, writable: false);
            return key?.GetValue(StudioRegistry.ActivateWindowDwellMsValue) is int v && v >= 0 ? v : 1000;
        }
        catch (Exception ex)
        {
            StudioLog.Warn("activate window dwell load failed: " + ex.Message);
            return 1000;
        }
    }

    public static void Save(bool enabled, int dwellMs)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(StudioRegistry.SubKey, writable: true);
            key?.SetValue(StudioRegistry.ActivateWindowBeforeTraceValue, enabled ? 1 : 0, RegistryValueKind.DWord);
            key?.SetValue(StudioRegistry.ActivateWindowDwellMsValue, Math.Clamp(dwellMs, 0, 10000), RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("activate window save failed: " + ex.Message);
        }
    }
}

/// <summary>Маска выбранных API зонда (бит i — ProbeApis[i] включён).
/// Одно QWord-значение; отсутствует — все включены.</summary>
public static class StudioProbeApis
{
    public static ulong? Load()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StudioRegistry.SubKey, writable: false);
            return key?.GetValue(StudioRegistry.ProbeApisMaskValue) switch
            {
                long v => (ulong)v,
                ulong v => v,
                _ => null,
            };
        }
        catch (Exception ex)
        {
            StudioLog.Warn("probe apis mask load failed: " + ex.Message);
            return null;
        }
    }

    public static void Save(ulong mask)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(StudioRegistry.SubKey, writable: true);
            key?.SetValue(StudioRegistry.ProbeApisMaskValue, mask, RegistryValueKind.QWord);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("probe apis mask save failed: " + ex.Message);
        }
    }
}

/// <summary>Тема оформления студии: 0 — системная, 1 — светлая, 2 — тёмная
/// (по образцу AppTheme из GlassSettings).</summary>
public static class StudioTheme
{
    public static int Load()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StudioRegistry.SubKey, writable: false);
            return key?.GetValue(StudioRegistry.ThemeValue) is int v ? Math.Clamp(v, 0, 2) : 0;
        }
        catch (Exception ex)
        {
            StudioLog.Warn("studio theme load failed: " + ex.Message);
            return 0;
        }
    }

    public static void Save(int mode)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(StudioRegistry.SubKey, writable: true);
            key?.SetValue(StudioRegistry.ThemeValue, Math.Clamp(mode, 0, 2), RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("studio theme save failed: " + ex.Message);
        }
    }

    // Системная тема приложений — зеркало ThemeRegistry GlassSettings
    // (Personalize\AppsUseLightTheme: 0 — тёмная). Нужна шапке: у пары
    // ToggleButton нет третьего состояния, поэтому выбор стороны, совпавшей с
    // системной, сохраняется как режим 0 («Системная»).
    public static bool IsSystemDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
            if (key?.GetValue("AppsUseLightTheme") is int v)
                return v == 0;
            if (key?.GetValue("AppsUseLightTheme") is uint u)
                return u == 0;
        }
        catch (Exception ex)
        {
            StudioLog.Warn("system theme read failed: " + ex.Message);
        }
        return false;
    }

    // Действующая тема в терминах режима: 1 — светлая, 2 — тёмная.
    public static int SystemMode() => IsSystemDark() ? 2 : 1;
}

/// <summary>Backdrop окна студии (реестр WindowBackdrop) — зеркало
/// AppWindowBackdropMode из GlassSettings без Blur: SWCA-движка в студии нет.
/// Mica/MicaAlt существуют только с Windows 11 и на Windows 10 деградируют
/// до Acrylic — как NormalizeForCurrentOs в GlassSettings.</summary>
public enum StudioBackdropMode : uint
{
    System = 0,
    Acrylic = 1,
    Mica = 2,
    MicaAlt = 3,
}

public static class StudioBackdrop
{
    public static bool IsWindows11OrGreater() =>
        Environment.OSVersion.Version.Build >= 22000;

    public static StudioBackdropMode Load()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StudioRegistry.SubKey, writable: false);
            // Дефолт без сохранённого выбора — Mica (прежний стартовый вид со
            // штатным MicaBackdrop); Normalize ниже уведёт её в Acrylic на Win10.
            var mode = key?.GetValue(StudioRegistry.WindowBackdropValue) is int v && v >= 0 && v <= 3
                ? (StudioBackdropMode)(uint)v
                : StudioBackdropMode.Mica;
            return Normalize(mode);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("studio backdrop load failed: " + ex.Message);
            return StudioBackdropMode.System;
        }
    }

    public static void Save(StudioBackdropMode mode)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(StudioRegistry.SubKey, writable: true);
            key?.SetValue(StudioRegistry.WindowBackdropValue, unchecked((int)mode), RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("studio backdrop save failed: " + ex.Message);
        }
    }

    public static StudioBackdropMode Normalize(StudioBackdropMode mode) =>
        !IsWindows11OrGreater() && mode is StudioBackdropMode.Mica or StudioBackdropMode.MicaAlt
            ? StudioBackdropMode.Acrylic
            : mode;
}

/// <summary>Стиль шторки окна (реестр WindowBusyOverlayMode) — зеркало
/// WindowBusyOverlayMode из GlassSettings: одна шторка на все поверхности.
/// AcrylicChrome — акриловая заливка, Dim — затенение (Opacity 0.58).</summary>
public enum StudioBusyOverlayMode : uint
{
    AcrylicChrome = 0,
    Dim = 1,
}

public static class StudioBusyOverlay
{
    public static StudioBusyOverlayMode Load()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StudioRegistry.SubKey, writable: false);
            return key?.GetValue(StudioRegistry.WindowBusyOverlayModeValue) is int v && v >= 0 && v <= 1
                ? (StudioBusyOverlayMode)(uint)v
                : StudioBusyOverlayMode.AcrylicChrome;
        }
        catch (Exception ex)
        {
            StudioLog.Warn("studio busy overlay load failed: " + ex.Message);
            return StudioBusyOverlayMode.AcrylicChrome;
        }
    }

    public static void Save(StudioBusyOverlayMode mode)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(StudioRegistry.SubKey, writable: true);
            key?.SetValue(StudioRegistry.WindowBusyOverlayModeValue, unchecked((int)mode), RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("studio busy overlay save failed: " + ex.Message);
        }
    }
}

/// <summary>Горячая клавиша зонда (смена фаз прицеливания): модификаторы
/// (без MOD_NOREPEAT) и виртуальный код клавиши. vk=0 — клавиша не
/// назначена. По умолчанию Ctrl+Alt+Shift+T: прежнее Ctrl+Alt+Shift+P
/// занято сторонними приложениями (например, Kaspersky).</summary>
public static class StudioHotkey
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;
    public const uint DefaultModifiers = ModAlt | ModControl | ModShift;
    public const uint DefaultVk = 0x54; // T

    public static void Load(out uint modifiers, out uint vk)
    {
        modifiers = DefaultModifiers;
        vk = DefaultVk;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StudioRegistry.SubKey, writable: false);
            if (key?.GetValue(StudioRegistry.ProbeHotkeyVkValue) is int v)
            {
                vk = unchecked((uint)v);
                if (key.GetValue(StudioRegistry.ProbeHotkeyModifiersValue) is int m)
                    modifiers = unchecked((uint)m);
            }
        }
        catch (Exception ex)
        {
            StudioLog.Warn("probe hotkey load failed: " + ex.Message);
        }
    }

    public static void Save(uint modifiers, uint vk)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(StudioRegistry.SubKey, writable: true);
            key.SetValue(StudioRegistry.ProbeHotkeyModifiersValue, unchecked((int)modifiers), RegistryValueKind.DWord);
            key.SetValue(StudioRegistry.ProbeHotkeyVkValue, unchecked((int)vk), RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("probe hotkey save failed: " + ex.Message);
        }
    }

    // Человекочитаемое имя комбинации: «Ctrl+Alt+Shift+T».
    public static string Describe(uint modifiers, uint vk)
    {
        if (vk == 0)
            return "";
        var parts = new List<string>();
        if ((modifiers & ModControl) != 0)
            parts.Add("Ctrl");
        if ((modifiers & ModAlt) != 0)
            parts.Add("Alt");
        if ((modifiers & ModShift) != 0)
            parts.Add("Shift");
        if ((modifiers & ModWin) != 0)
            parts.Add("Win");
        parts.Add(KeyName(vk));
        return string.Join("+", parts);
    }

    private static string KeyName(uint vk) => vk switch
    {
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x70 and <= 0x7B => "F" + (vk - 0x6F),
        _ => ((VirtualKey)vk).ToString(),
    };
}

/// <summary>Лимит записей ручного захвата трассы (реестр TraceMaxRecords).
/// Шаг 100; значения вне диапазона зажимаются, не кратные 100 округляются.</summary>
public static class StudioTraceLimit
{
    public const int Default = 300_000;
    public const int Min = 100;
    public const int Max = 999_900;
    public const int Step = 100;

    public static int Normalize(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return Default;
        var rounded = (int)Math.Round(value / Step, MidpointRounding.AwayFromZero) * Step;
        return Math.Clamp(rounded, Min, Max);
    }

    public static int Load()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StudioRegistry.SubKey, writable: false);
            return key?.GetValue(StudioRegistry.TraceMaxRecordsValue) is int v ? Normalize(v) : Default;
        }
        catch (Exception ex)
        {
            StudioLog.Warn("studio trace limit load failed: " + ex.Message);
            return Default;
        }
    }

    public static void Save(int value)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(StudioRegistry.SubKey, writable: true);
            key?.SetValue(StudioRegistry.TraceMaxRecordsValue, Normalize(value), RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("studio trace limit save failed: " + ex.Message);
        }
    }
}
