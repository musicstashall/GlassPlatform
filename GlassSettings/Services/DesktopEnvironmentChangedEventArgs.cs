namespace GlassSettings.Services;

/// <summary>Детализация изменений рабочего стола (обои / тема / акцент / системные шрифты).</summary>
public sealed class DesktopEnvironmentChangedEventArgs : EventArgs
{
    public bool DisplayChanged { get; init; }

    public bool WallpaperChanged { get; init; }

    public bool ThemeChanged { get; init; }

    public bool AccentChanged { get; init; }

    /// <summary>WM_SETTINGCHANGE после SPI (в т.ч. SPI_SETNONCLIENTMETRICS с SpifSendChange).</summary>
    public bool FontsChanged { get; init; }

    /// <summary>
    /// Сменилась политика материалов ОС: «эффекты прозрачности», экономия заряда (WM_POWERBROADCAST),
    /// удалённый сеанс. Контроллер бэкдропа в состоянии Fallback сам не оживает —
    /// нужен повторный <c>ReapplyMaterial</c> (microsoft-ui-xaml#9764).
    /// </summary>
    public bool MaterialPolicyChanged { get; init; }
}
