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

public readonly record struct ParallelTabFillState(
    bool Highlight,
    string? ToolTip)
{
    public static ParallelTabFillState None { get; } = new(false, null);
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

    public static bool HasAnyScopedParameter(string regSub) =>
        IsEffectPresent(regSub)
        || IsGradientPresent(regSub)
        || IsBorderPresent(regSub)
        || IsDrawThemeAlphaPresent(regSub);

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

    /// <summary>Мягкая заливка вкладки RootPivot («Активное» / «Неактивное») при пересечении с Root\.</summary>
    public static ParallelTabFillState EvaluatePivotTab(string stateRegSub)
    {
        var perStateDisabled = IsPerStateDisabledExplicitly();
        Func<string, bool>[] checks =
        [
            IsEffectPresent,
            IsGradientPresent,
            IsBorderPresent,
            IsDrawThemeAlphaPresent
        ];

        var hasFallback = false;
        var hasDuplicate = false;
        foreach (var check in checks)
        {
            if (!check(RootRegSub))
                continue;

            if (check(stateRegSub))
                hasDuplicate = true;
            else
                hasFallback = true;
        }

        if (!hasFallback && !hasDuplicate)
            return ParallelTabFillState.None;

        if (perStateDisabled)
        {
            return new ParallelTabFillState(
                Highlight: true,
                ToolTip: GlassSettingsResources.Get("Root_ParallelStateIgnoredTooltip"));
        }

        return new ParallelTabFillState(
            Highlight: true,
            ToolTip: GlassSettingsResources.Get(
                hasFallback
                    ? "Root_ParallelTabFallbackTooltip"
                    : "Root_ParallelTabDuplicateTooltip"));
    }

    public static (bool SharedWarning, string? SharedToolTip, bool SeparateWarning, string? SeparateToolTip)
        EvaluateScopeBar()
    {
        var sharedHasAny = HasAnyScopedParameter(RootRegSub);
        var separateHasAny = HasAnyScopedParameter(ActiveRegSub) || HasAnyScopedParameter(InactiveRegSub);

        return (
            sharedHasAny,
            sharedHasAny ? GlassSettingsResources.Get("Root_ParallelScopeSharedTooltip") : null,
            separateHasAny,
            separateHasAny ? GlassSettingsResources.Get("Root_ParallelScopeSeparateTooltip") : null);
    }

    private static string ResolveStateTargetMarker(bool hasActive, bool hasInactive)
    {
        if (hasActive && hasInactive)
            return GlassSettingsResources.Get("Root_ParallelSetInBothStates");

        return GlassSettingsResources.Get(
            hasActive ? "Root_ParallelSetInActive" : "Root_ParallelSetInInactive");
    }
}
