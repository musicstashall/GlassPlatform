using GlassSettings.Core.Registry;

namespace GlassSettings.Services;

/// <summary>
/// Материал окна GlassSettings на Windows 10 в терминах SWCA accent policy:
/// <c>EffectType</c> (0 — материала нет, 3 — размытие, 4 — акрил, 5 — современный акрил) и тинт
/// <c>GradientColor</c> в ABGR.
/// <para>
/// Режим <c>System</c> на Win10 — это <b>отказ от бэкдропа</b>: accent policy снимается
/// (<see cref="EffectTypeNone"/> → ACCENT_DISABLED), окно получает дефолтный системный фон
/// (<c>SolidBackgroundFillColorBaseBrush</c>). Раньше System деградировал до современного акрила
/// (ET5), поэтому пункт «Системный» ничего не выключал, а повторял акрил — в журнале это видно
/// как `backdrop:mode=System … et=5`.
/// </para>
/// <para>
/// Плотность по темам разная осознанно (§7.9 плана): в тёмной теме прозрачность видна всегда,
/// поэтому её уплотняем (α 0.75); в светлой белый тинт поверх светлых обоев читается как плоская
/// заливка, поэтому там α ниже (0.22) и размытие видно. Слои XAML под материалом полупрозрачные
/// (App.xaml → ThemeDictionaries).
/// <para>
/// С §7.12 тинт «Акрила» на Win10 применяет НЕ accent policy, а контроллер
/// (<c>DesktopAcrylicController.TintColor/TintOpacity</c>): канал <c>WCA_ACCENT_POLICY</c> у него
/// один, и наш SWCA-вызов переводил материал в Fallback. Значение отсюда остаётся источником
/// плотности для обоих путей: контроллер («Акрил») и accent («Размытие»).
/// </para>
/// </para>
/// </summary>
internal readonly record struct Win10BackdropProfile(int EffectType, uint TintAbgr)
{
    /// <summary>Материала нет: accent снимается, окно рисует дефолтный системный фон.</summary>
    public const int EffectTypeNone = 0;

    /// <summary>SWCA ACCENT_ENABLE_BLURBEHIND — размытие (режим «Размытие»).</summary>
    private const int EffectTypeBlur = 3;

    /// <summary>SWCA ACCENT_ENABLE_ACRYLICBLURBEHIND — акрил (режим «Акрил»).</summary>
    private const int EffectTypeAcrylic = 4;

    /// <summary>То же состояние (4) + MODERN_ACRYLIC_RECIPE; на Win10 рецепт снимается (≈ ET4).</summary>
    private const int EffectTypeAcrylicModern = 5;

    /// <summary>
    /// Светлая тема: <c>#FFFFFF</c> α 0.22 (0x38 FFFFFF).
    /// </summary>
    /// <remarks>
    /// Тинт <b>не был</b> причиной «в светлой теме акрила нет»: α 0.62, 0.45 и 0.30 проверены на
    /// 18363 при <c>primed=1</c> — картинка не менялась. Плотную светлую плиту давали слои XAML
    /// (перекрыты в App.xaml, §7.8), но белый тинт α 0.30 добавлял к ним ещё один слой «молока»
    /// поверх размытия: после правки слоёв (`surfaces=layer:0x3D card:0x57 alt:0x66`) акрил на
    /// экране всё равно не читался. Поэтому α снижена до 0.22 — суммарную плотность держат светлые
    /// тона слоёв, а не тинт.
    /// </remarks>
    private const uint LightTintAbgr = 0x38FFFFFF;

    /// <summary>
    /// Тёмная тема: α 0.75 (0xBF 2B2B2B) — «ещё больше уплотнить, сделать менее прозрачным»
    /// (было 0.55, до этого 0.40 и 0.25). Цвет — дефолт ET (<c>kDefaultDarkGradientArgb</c>).
    /// Потолок — 0.80: α 0.88/0.90 отвергнута ранее как «акрил вообще не просвечивает».
    /// </summary>
    private const uint DarkTintAbgr = 0xBF2B2B2B;

    /// <summary>Материала нет: окно должно получить дефолтный системный фон.</summary>
    public bool IsNone => EffectType == EffectTypeNone;

    /// <summary>
    /// Сохранённый режим сейчас означает «без материала». Отдельный вход для вызывающих,
    /// у которых нет профиля под рукой (досылы, события окна).
    /// </summary>
    public static bool IsNoneMode() =>
        Resolve(
            GlassSettingsRegistry.ReadWindowBackdrop().NormalizeForCurrentOs(),
            AppThemeVisualResolver.ResolveIsDarkMode()).IsNone;

    /// <summary>Профиль под сохранённый режим и текущую тему окна.</summary>
    public static Win10BackdropProfile Resolve(AppWindowBackdropMode mode, bool darkMode)
    {
        var tint = darkMode ? DarkTintAbgr : LightTintAbgr;

        // «Системный» на Win10 — не материал, а отказ от него (см. summary типа).
        // Для акрила ET4, для «Размытия» ET3. ET5 (modern acrylic) на Win10 снимает
        // MODERN_ACRYLIC_RECIPE и по факту совпадает с ET4, поэтому в список Win10 не выводится;
        // остаётся только как значение по умолчанию для нормализованных Win11-режимов (Mica).
        var effectType = mode switch
        {
            AppWindowBackdropMode.Blur => EffectTypeBlur,
            AppWindowBackdropMode.Acrylic => EffectTypeAcrylic,
            AppWindowBackdropMode.System => EffectTypeNone,
            _ => EffectTypeAcrylicModern,
        };

        return new Win10BackdropProfile(effectType, tint);
    }
}
