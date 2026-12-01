using GlassSettings.Core.Registry;

namespace GlassSettings.Services;

/// <summary>
/// Материал окна GlassSettings на Windows 10 в терминах SWCA accent policy:
/// <c>EffectType</c> (3 — размытие, 4 — классический акрил, 5 — современный акрил) и тинт
/// <c>GradientColor</c> в ABGR.
/// <para>
/// Тинт по умолчанию — <b>тот же, что у эффектов платформы</b>
/// (<c>RootSwcaRegistryQuery::kDefaultLightGradientArgb / kDefaultDarkGradientArgb</c>):
/// светлая <c>#DDDDDD</c> α 0.62, тёмная <c>#2B2B2B</c> α 0.25. Раньше здесь стояла плотность
/// системного WinUI-акрила (α 0.88/0.90) — она на Win10 в SWCA-акриле читается как сплошная
/// плита: «акрил вообще не просвечивает». Решение от 2026-11-30: параметры по умолчанию,
/// как в ET (см. docs/win10-glasssettings-backdrop-plan.md §7.3).
/// </para>
/// <para>
/// Политика обоев (<c>Root</c>) при этом не читается: цвета — константы дефолта ET, применяемые
/// к окну GS. Если пользователь менял тинт root-окон, окно настроек это не повторяет.
/// </para>
/// </summary>
internal readonly record struct Win10BackdropProfile(int EffectType, uint TintAbgr)
{
    /// <summary>SWCA ACCENT_ENABLE_BLURBEHIND — размытие (режим «Размытие»).</summary>
    private const int EffectTypeBlur = 3;

    /// <summary>SWCA ACCENT_ENABLE_ACRYLICBLURBEHIND — классический акрил.</summary>
    private const int EffectTypeAcrylic = 4;

    /// <summary>То же состояние (4) + MODERN_ACRYLIC_RECIPE — «Современный акрил» (режим по умолчанию).</summary>
    private const int EffectTypeAcrylicModern = 5;

    /// <summary>
    /// Светлая тема: <c>#F0F0F0</c> α 0.45 (0x73 F0F0F0). Дефолт ET для светлой темы
    /// (<c>kDefaultLightGradientArgb</c> 0x9E DDDDDD, α 0.62) в окне читается как сплошная
    /// белёсая плита, а α 0.30 — как «слишком прозрачно» (решение 2026-11-30: плотность выше).
    /// </summary>
    private const uint LightTintAbgr = 0x73F0F0F0;

    /// <summary>
    /// Тёмная тема: α 0.40 (0x66 2B2B2B) вместо дефолтных 0.25 — при 0.25 акрил выглядел
    /// слишком прозрачным (решение 2026-11-30). Цвет — дефолт ET (<c>kDefaultDarkGradientArgb</c>).
    /// </summary>
    private const uint DarkTintAbgr = 0x662B2B2B;

    /// <summary>Профиль под сохранённый режим и текущую тему окна.</summary>
    public static Win10BackdropProfile Resolve(AppWindowBackdropMode mode, bool darkMode)
    {
        var tint = darkMode ? DarkTintAbgr : LightTintAbgr;

        // ET3 — размытие, ET4 — классический акрил, ET5 — современный акрил (тот же AccentState,
        // в SwcaBackdrop для Win10 он снимает MODERN_ACRYLIC_RECIPE, т.е. ET5 ≈ ET4 по факту).
        var effectType = mode switch
        {
            AppWindowBackdropMode.Blur => EffectTypeBlur,
            AppWindowBackdropMode.Acrylic => EffectTypeAcrylic,
            _ => EffectTypeAcrylicModern,
        };

        return new Win10BackdropProfile(effectType, tint);
    }
}
