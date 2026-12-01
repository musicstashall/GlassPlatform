namespace GlassSettings.Services;

internal static class Win10BackdropProfile
{
    public const int EffectTypeNone = 0;
    public const int EffectTypeBlur = 3;

    public static uint ResolveTint(bool dark) => dark ? 0xBF2B2B2Bu : 0x38FFFFFFu;
}
