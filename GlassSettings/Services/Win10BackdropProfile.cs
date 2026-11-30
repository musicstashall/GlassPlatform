using GlassSettings.Core.Registry;

namespace GlassSettings.Services;

/// <summary>
/// Материал окна GlassSettings на Windows 10 в терминах SWCA accent policy:
/// <c>EffectType</c> (3 — легаси blur, 4 — акрил) и тинт <c>GradientColor</c> в ABGR.
/// <para>
/// Тинт задаётся здесь, а не берётся из <c>Root\Active|Inactive</c>: у окна GS своя поверхность,
/// и политика обоев пользователя (включая <c>EffectType=0</c> для root-окон) не должна ни
/// отключать, ни перекрашивать материал настроек. Плотности повторяют системный акрил WinUI:
/// светлая <c>#F3F3F3</c> α 0.88, тёмная <c>#202020</c> α 0.90 (по решению от 2026-11-30 —
/// «как системный акрил»); радиуса/шума/сатурации в SWCA-акриле Win10 нет, регулируется тинт.
/// </para>
/// </summary>
internal readonly record struct Win10BackdropProfile(int EffectType, uint TintAbgr)
{
    /// <summary>SWCA ACCENT_ENABLE_BLURBEHIND — легаси blur (режим «Размытие»).</summary>
    private const int EffectTypeBlur = 3;

    /// <summary>SWCA ACCENT_ENABLE_ACRYLICBLURBEHIND — акрил (все остальные режимы).</summary>
    private const int EffectTypeAcrylic = 4;

    /// <summary>Альфа тинта системного акрила: светлая тема (0.88).</summary>
    private const byte LightAlpha = 0xE0;

    /// <summary>Альфа тинта системного акрила: тёмная тема (0.90).</summary>
    private const byte DarkAlpha = 0xE6;

    /// <summary>Профиль под сохранённый режим и текущую тему окна.</summary>
    public static Win10BackdropProfile Resolve(AppWindowBackdropMode mode, bool darkMode)
    {
        var tint = darkMode ? DarkTint(DarkAlpha) : LightTint(LightAlpha);

        // Blur (ET3) на Win10 — легаси blur: тот же тинт, другой материал (мягче, без «молочного» слоя).
        return new Win10BackdropProfile(
            mode == AppWindowBackdropMode.Blur ? EffectTypeBlur : EffectTypeAcrylic,
            tint);
    }

    /// <summary>
    /// Тинт акрила в ABGR: <c>SwcaBackdrop::SetWindowBackdrop</c> ждёт именно этот порядок
    /// (<c>0xAABBGGRR</c>), поэтому серый цвет не зависит от перестановки каналов.
    /// </summary>
    private static uint LightTint(byte alpha) => PackAbgr(alpha, 0xF3, 0xF3, 0xF3);

    private static uint DarkTint(byte alpha) => PackAbgr(alpha, 0x20, 0x20, 0x20);

    private static uint PackAbgr(byte a, byte r, byte g, byte b) =>
        ((uint)a << 24) | ((uint)b << 16) | ((uint)g << 8) | r;
}
