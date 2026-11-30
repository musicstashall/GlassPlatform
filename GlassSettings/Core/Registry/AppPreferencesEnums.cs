namespace GlassSettings.Core.Registry;

/// <summary>Тема интерфейса GlassSettings (реестр AppTheme).</summary>
public enum AppThemeMode : uint
{
    System = 0,
    Light = 1,
    Dark = 2
}

/// <summary>Backdrop окна GlassSettings (реестр WindowBackdrop).</summary>
public enum AppWindowBackdropMode : uint
{
    System = 0,
    Acrylic = 1,
    Mica = 2,
    MicaAlt = 3
}

public static class AppWindowBackdropModeExtensions
{
    /// <summary>
    /// Режим, реально применимый на этой ОС. Mica/MicaAlt существуют только с Windows 11,
    /// поэтому значение, сохранённое на другой машине (реестр, .glassbackup), на Windows 10
    /// деградирует до <see cref="AppWindowBackdropMode.Acrylic"/> (Desktop Acrylic
    /// поддерживается с WinAppSDK 1.2), а не до сплошного фона.
    /// </summary>
    public static AppWindowBackdropMode NormalizeForCurrentOs(this AppWindowBackdropMode mode) =>
        GlassSettings.Core.Platform.WindowsOsHelper.IsWindows11OrGreater()
            || mode is AppWindowBackdropMode.System or AppWindowBackdropMode.Acrylic
            ? mode
            : AppWindowBackdropMode.Acrylic;
}

/// <summary>Стиль шторы WindowBusyOverlay (реестр WindowBusyOverlayMode).</summary>
public enum WindowBusyOverlayMode : uint
{
    AcrylicChrome = 0,
    Dim = 1
}
