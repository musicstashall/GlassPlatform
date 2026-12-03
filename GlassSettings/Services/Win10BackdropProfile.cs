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
    /// Непрозрачность системного шума (NoiseAsset_256x256_PNG.png) для режима Blur (ET3),
    /// аналогично слою шума в WinUI 3 AcrylicBrush / Windows 11 DesktopAcrylicController (2%).
    /// </summary>
    public const float BlurNoiseOpacity = 0.02f;

    private const uint DarkActiveTint = 0xBF2B2B2Bu;
    private const uint LightAcrylicActiveTint = 0x38FFFFFFu;
    private const uint LightBlurActiveTint = 0x66FFFFFFu;

    // Неактивный fallback совпадает с Win11 DesktopAcrylicController/MicaController
    // FallbackColor и ApplySolidRootBackground (#FF202020 / #FFF3F3F3; нейтральный серый, ARGB == ABGR).
    private const uint DarkInactiveTint = 0xFF202020u;
    private const uint LightInactiveTint = 0xFFF3F3F3u;

    // Acrylic Light остаётся хорошо просвечивающим (alpha 0.22). У Blur нет acrylic noise/tint
    // layer, поэтому в Light ему нужен более плотный белый tint (alpha 0.40).
    // При деактивации окно плавно переходит в непрозрачный fallback текущей темы.
    public static uint ResolveTint(bool dark, int effectType, bool isActive = true)
    {
        if (!isActive)
            return dark ? DarkInactiveTint : LightInactiveTint;

        if (dark)
            return DarkActiveTint;

        return effectType == EffectTypeBlur ? LightBlurActiveTint : LightAcrylicActiveTint;
    }

    public static uint ReadStateTransitionDurationMs()
    {
        var stored = GlassRegistry.ReadDword("Root", "StateTintAnimationDuration")
            ?? DefaultStateTransitionDurationMs;
        return Math.Clamp(stored, 50u, 1000u);
    }
}
