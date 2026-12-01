namespace GlassSettings.Services;

/// <summary>Собственный профиль backdrop окна GlassSettings на Windows 10.</summary>
internal static class Win10BackdropProfile
{
    public const int EffectTypeNone = 0;
    public const int EffectTypeBlur = 3;
    public const int EffectTypeAcrylic = 4;

    // Light остаётся хорошо просвечивающим; Dark уплотнён по требованию до alpha 0.75.
    public static uint ResolveTint(bool dark) => dark ? 0xBF2B2B2Bu : 0x38FFFFFFu;
}
