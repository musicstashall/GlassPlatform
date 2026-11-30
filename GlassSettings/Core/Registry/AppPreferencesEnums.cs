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
    MicaAlt = 3,

    /// <summary>
    /// Легаси blur (SWCA ET3). На Win11 не предлагается и деградирует до
    /// <see cref="Acrylic"/>; на Win10 это единственный «второй» материал, отличимый от акрила.
    /// </summary>
    Blur = 4
}

public static class AppWindowBackdropModeExtensions
{
    /// <summary>
    /// Режим, реально применимый на этой ОС. Mica/MicaAlt существуют только с Windows 11,
    /// поэтому значение, сохранённое на другой машине (реестр, .glassbackup), на Windows 10
    /// деградирует до <see cref="AppWindowBackdropMode.Acrylic"/> (Desktop Acrylic
    /// поддерживается с WinAppSDK 1.2), а не до сплошного фона.
    /// </summary>
    public static AppWindowBackdropMode NormalizeForCurrentOs(this AppWindowBackdropMode mode)
    {
        if (GlassSettings.Core.Platform.WindowsOsHelper.IsWindows11OrGreater())
            return mode == AppWindowBackdropMode.Blur ? AppWindowBackdropMode.Acrylic : mode;

        return mode == AppWindowBackdropMode.Mica || mode == AppWindowBackdropMode.MicaAlt
            ? AppWindowBackdropMode.Acrylic
            : mode;
    }
}

/// <summary>Стиль шторы WindowBusyOverlay (реестр WindowBusyOverlayMode).</summary>
public enum WindowBusyOverlayMode : uint
{
    AcrylicChrome = 0,
    Dim = 1
}
