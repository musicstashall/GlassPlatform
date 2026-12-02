namespace GlassSettings.Services;

/// <summary>Собственный профиль backdrop окна GlassSettings на Windows 10.</summary>
internal static class Win10BackdropProfile
{
    public const int EffectTypeNone = 0;
    public const int EffectTypeBlur = 3;
    public const int EffectTypeAcrylic = 4;

    private const uint DarkTint = 0xBF2B2B2Bu;
    private const uint LightAcrylicTint = 0x38FFFFFFu;
    private const uint LightBlurTint = 0x52FFFFFFu;

    // Acrylic Light остаётся хорошо просвечивающим (alpha 0.22). У Blur нет acrylic noise/tint
    // layer, поэтому в Light ему нужен чуть более плотный белый tint (alpha 0.32).
    public static uint ResolveTint(bool dark, int effectType)
    {
        if (dark)
            return DarkTint;

        return effectType == EffectTypeBlur ? LightBlurTint : LightAcrylicTint;
    }
}
