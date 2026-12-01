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
    /// Светлая тема: <c>#FFFFFF</c> α 0.30 (0x4D FFFFFF).
    /// </summary>
    /// <remarks>
    /// Тинт <b>не был</b> причиной «в светлой теме акрила нет»: α 0.62, 0.45 и 0.30 проверены на
    /// 18363 при <c>primed=1</c> — картинка не менялась. Плотную светлую плиту давало не это,
    /// а слои XAML поверх материала (Light-значения WinUI почти непрозрачны, перекрыты в
    /// App.xaml/ThemeDictionaries, см. §7.8 плана). Поэтому здесь держим среднюю плотность:
    /// материал виден потому, что слои стали полупрозрачными, а не потому что тинт почти пустой.
    /// </remarks>
    private const uint LightTintAbgr = 0x4DFFFFFF;

    /// <summary>
    /// Тёмная тема: α 0.55 (0x8C 2B2B2B) — по замечанию «уплотнить материал» (было 0.40, до этого
    /// 0.25). Цвет — дефолт ET (<c>kDefaultDarkGradientArgb</c>).
    /// </summary>
    private const uint DarkTintAbgr = 0x8C2B2B2B;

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
