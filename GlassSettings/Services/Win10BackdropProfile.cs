using GlassSettings.Core.Registry;

namespace GlassSettings.Services;

/// <summary>Собственный профиль backdrop окна GlassSettings на Windows 10.</summary>
internal static class Win10BackdropProfile
{
    public const int EffectTypeNone = 0;
    public const int EffectTypeBlur = 3;
    public const int EffectTypeAcrylic = 4;

    /// <summary>0 означает чтение длительности из Root\StateTintAnimationDuration в GlassShared.</summary>
    public const uint StateTransitionDurationFromRegistry = 0;
    public const uint DefaultStateTransitionDurationMs = 200;

    /// <summary>
    /// Непрозрачность системного шума (NoiseAsset_256x256_PNG.png) для режима Blur (ET3).
    /// У Win10 ET3 нет собственного слоя шума, как у Acrylic, поэтому для ощутимой фактуры
    /// матового стекла требуется более выраженная непрозрачность (7% Dark / 9% Light) с
    /// мягким приглушением на неактивном окне.
    /// </summary>
    private const float DarkBlurActiveNoiseOpacity = 0.07f;
    private const float LightBlurActiveNoiseOpacity = 0.09f;
    private const float DarkBlurInactiveNoiseOpacity = 0.025f;
    private const float LightBlurInactiveNoiseOpacity = 0.03f;

    private const uint DarkActiveTint = 0xBF2B2B2Bu;
    private const uint LightAcrylicActiveTint = 0x38FFFFFFu;
    private const uint LightBlurActiveTint = 0x66FFFFFFu;

    // Неактивный fallback для Acrylic совпадает с Win11 DesktopAcrylicController/MicaController
    // FallbackColor и ApplySolidRootBackground (#FF202020 / #FFF3F3F3; нейтральный серый, ARGB == ABGR).
    private const uint DarkAcrylicInactiveTint = 0xFF202020u;
    private const uint LightAcrylicInactiveTint = 0xFFF3F3F3u;

    // Для неактивного Blur (ET3) сохраняем лёгкую полупрозрачность (~88% итоговой плотности:
    // 0xE0 в Dark и 0xD9 + 0x33 host-кисть в Light), чтобы окно приглушалось, не теряя полностью размытие.
    private const uint DarkBlurInactiveTint = 0xE0202020u;
    private const uint LightBlurInactiveTint = 0xD9F3F3F3u;

    // Acrylic Light остаётся хорошо просвечивающим (alpha 0.22). У Blur нет acrylic noise/tint
    // layer, поэтому в Light ему нужен более плотный белый tint (alpha 0.40).
    // При деактивации Acrylic переходит в непрозрачный fallback темы, а Blur — в приглушённый полупрозрачный.
    public static uint ResolveTint(bool dark, int effectType, bool isActive = true)
    {
        if (!isActive)
        {
            if (effectType == EffectTypeBlur)
                return dark ? DarkBlurInactiveTint : LightBlurInactiveTint;
            return dark ? DarkAcrylicInactiveTint : LightAcrylicInactiveTint;
        }

        if (dark)
            return DarkActiveTint;

        return effectType == EffectTypeBlur ? LightBlurActiveTint : LightAcrylicActiveTint;
    }

    public static float ResolveBlurNoiseOpacity(bool dark, bool isActive)
    {
        if (dark)
            return isActive ? DarkBlurActiveNoiseOpacity : DarkBlurInactiveNoiseOpacity;
        return isActive ? LightBlurActiveNoiseOpacity : LightBlurInactiveNoiseOpacity;
    }

    public static uint ReadStateTransitionDurationMs()
    {
        var stored = GlassRegistry.ReadDword("Root", "StateTintAnimationDuration")
            ?? DefaultStateTransitionDurationMs;
        return Math.Clamp(stored, 50u, 1000u);
    }
}
