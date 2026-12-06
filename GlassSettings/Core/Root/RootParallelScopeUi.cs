using GlassSettings.Core.Flyout;
using GlassSettings.Core.Registry;
using GlassSettings.Strings;

namespace GlassSettings.Core.Root;

public readonly record struct ParallelScopeWarning(
    bool Visible,
    string? MarkerText,
    string? ToolTip,
    bool HighlightBackground,
    string? ConflictSuffix = null)
{
    public static ParallelScopeWarning None { get; } = new(false, null, null, false, null);
}

/// <summary>
/// Двусторонняя индикация параллельных разделов Root\ («Без учёта состояния»)
/// и Root\Active / Root\Inactive («По состоянию окна»), по образцу DwmParallelBranchUi.
/// </summary>
public static class RootParallelScopeUi
{
    public const string RootRegSub = "Root";
    public const string ActiveRegSub = "Root\\Active";
    public const string InactiveRegSub = "Root\\Inactive";
    private const string DrawThemeAlphaValueName = "GlassDrawThemeConstantAlpha";
    private const string SeparateActiveInactiveValueName = "SeparateActiveInactive";

    public static bool IsPerStateDisabledExplicitly() =>
        GlassRegistry.ReadDword(RootRegSub, SeparateActiveInactiveValueName) is 0u;

    public static bool IsEffectPresent(string regSub) =>
        FlyoutEffectRegistry.IsPresent(regSub);

    public static bool IsGradientPresent(string regSub) =>
        FlyoutThemeRegistry.IsGradientPresent(regSub);

    public static bool IsBorderPresent(string regSub) =>
        FlyoutThemeRegistry.IsBorderPresent(regSub);

    public static bool IsDrawThemeAlphaPresent(string regSub) =>
        GlassRegistry.ReadDword(regSub, DrawThemeAlphaValueName).HasValue;

    public static ParallelScopeWarning EvaluateParameter(
        bool isPerWindowStateScope,
        string currentRegSub,
        Func<string, bool> isPresent)
    {
        var perStateDisabled = IsPerStateDisabledExplicitly();

        if (!isPerWindowStateScope)
        {
            var hasActive = isPresent(ActiveRegSub);
            var hasInactive = isPresent(InactiveRegSub);
            if (!hasActive && !hasInactive)
                return ParallelScopeWarning.None;

            var marker = ResolveStateTargetMarker(hasActive, hasInactive);
            if (perStateDisabled)
            {
                return new ParallelScopeWarning(
                    Visible: true,
                    MarkerText: marker,
                    ToolTip: GlassSettingsResources.Get("Root_ParallelStateIgnoredTooltip"),
                    HighlightBackground: false);
            }

            var hasRoot = isPresent(RootRegSub);
            return new ParallelScopeWarning(
                Visible: true,
                MarkerText: marker,
                ToolTip: GlassSettingsResources.Get(
                    hasRoot
                        ? "Root_ParallelOverriddenByStateTooltip"
                        : "Root_ParallelConfiguredInStateTooltip"),
                HighlightBackground: hasRoot,
                ConflictSuffix: hasRoot
                    ? GlassSettingsResources.Get("Root_ParallelConflictOverridden")
                    : null);
        }

        if (!isPresent(RootRegSub))
            return ParallelScopeWarning.None;

        var hasLocal = isPresent(currentRegSub);
        var rootMarker = GlassSettingsResources.Get("Root_ParallelStateIndependentSetMarker");

        if (!hasLocal)
        {
            return new ParallelScopeWarning(
                Visible: true,
                MarkerText: rootMarker,
                ToolTip: GlassSettingsResources.Get("Root_ParallelFallbackFromRootTooltip"),
                HighlightBackground: true);
        }

        if (perStateDisabled)
        {
            return new ParallelScopeWarning(
                Visible: true,
                MarkerText: rootMarker,
                ToolTip: GlassSettingsResources.Get("Root_ParallelStateIgnoredTooltip"),
                HighlightBackground: true,
                ConflictSuffix: GlassSettingsResources.Get("Root_ParallelConflictOverridden"));
        }

        return new ParallelScopeWarning(
            Visible: true,
            MarkerText: rootMarker,
            ToolTip: GlassSettingsResources.Get("Root_ParallelDuplicateInRootTooltip"),
            HighlightBackground: false);
    }

    private static string ResolveStateTargetMarker(bool hasActive, bool hasInactive)
    {
        if (hasActive && hasInactive)
            return GlassSettingsResources.Get("Root_ParallelSetInBothStates");

        return GlassSettingsResources.Get(
            hasActive ? "Root_ParallelSetInActive" : "Root_ParallelSetInInactive");
    }
}
