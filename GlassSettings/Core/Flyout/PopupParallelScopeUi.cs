using GlassSettings.Core.Root;
using GlassSettings.Strings;

namespace GlassSettings.Core.Flyout;

/// <summary>
/// Двусторонняя индикация параллельных разделов PopupHubPage:
/// «Общие» ("") ↔ «По отдельности» (Menu / DropDown / ToolTip).
/// </summary>
public static class PopupParallelScopeUi
{
    public const string GeneralRegSub = FlyoutSeparateScopeUi.GeneralRegSub;

    public static readonly (string RegSub, string LabelKey)[] AllSeparateParts =
    [
        ("Menu", "Glass_PopupMenu"),
        ("DropDown", "Glass_PopupDropDown"),
        ("ToolTip", "Glass_PopupTooltip")
    ];

    public static readonly (string RegSub, string LabelKey)[] AnimationSeparateParts =
    [
        ("Menu", "Glass_PopupMenu"),
        ("DropDown", "Glass_PopupDropDown")
    ];

    public static bool IsEffectPresent(string regSub) =>
        FlyoutSeparateScopeUi.IsStrictLocalEffectPresent(regSub);

    public static bool IsGradientPresent(string regSub) =>
        FlyoutThemeRegistry.IsGradientPresent(regSub);

    public static bool IsBorderPresent(string regSub) =>
        FlyoutThemeRegistry.IsBorderPresent(regSub);

    public static bool IsCornersPresent(string regSub) =>
        FlyoutCornerRegistry.IsAnyPresent(regSub);

    public static bool IsAnimationPresent(string regSub) =>
        FlyoutAnimRegistry.IsAnyPresent(regSub);

    public static bool HasAnyScopedParameter(string regSub, bool includeAnimation = true) =>
        IsEffectPresent(regSub)
        || IsGradientPresent(regSub)
        || IsBorderPresent(regSub)
        || IsCornersPresent(regSub)
        || (includeAnimation && IsAnimationPresent(regSub));

    public static ParallelScopeWarning EvaluateParameter(
        bool isSeparateScope,
        string currentRegSub,
        Func<string, bool> isPresent,
        bool includeTooltip = true)
    {
        if (!isSeparateScope)
        {
            var parts = includeTooltip ? AllSeparateParts : AnimationSeparateParts;
            var matchedLabels = new List<string>(parts.Length);
            foreach (var (regSub, labelKey) in parts)
            {
                if (isPresent(regSub))
                    matchedLabels.Add(GlassSettingsResources.Get(labelKey));
            }

            if (matchedLabels.Count == 0)
                return ParallelScopeWarning.None;

            var joinedParts = string.Join(", ", matchedLabels);
            var marker = string.Format(
                GlassSettingsResources.Get("Popup_ParallelSetInPartsFormat"),
                joinedParts);
            var hasGeneral = isPresent(GeneralRegSub);
            return new ParallelScopeWarning(
                Visible: true,
                MarkerText: marker,
                ToolTip: GlassSettingsResources.Get(
                    hasGeneral
                        ? "Popup_ParallelOverriddenBySeparateTooltip"
                        : "Popup_ParallelConfiguredInSeparateTooltip"),
                HighlightBackground: hasGeneral,
                ConflictSuffix: hasGeneral
                    ? GlassSettingsResources.Get("Root_ParallelConflictOverridden")
                    : null);
        }

        if (!isPresent(GeneralRegSub))
            return ParallelScopeWarning.None;

        var markerGeneral = GlassSettingsResources.Get("Popup_GeneralFallbackMarker");
        var hasLocal = isPresent(currentRegSub);
        if (!hasLocal)
        {
            return new ParallelScopeWarning(
                Visible: true,
                MarkerText: markerGeneral,
                ToolTip: GlassSettingsResources.Get("Popup_GeneralFallbackTooltip"),
                HighlightBackground: true);
        }

        return new ParallelScopeWarning(
            Visible: true,
            MarkerText: markerGeneral,
            ToolTip: GlassSettingsResources.Get("Popup_ParallelDuplicateInGeneralTooltip"),
            HighlightBackground: false);
    }

    /// <summary>Мягкая заливка вкладки PopupPivot (Menu/DropDown/ToolTip) при пересечении с «Общие».</summary>
    public static ParallelTabFillState EvaluatePivotTab(string partRegSub, bool includeAnimation)
    {
        var checks = new List<Func<string, bool>>(5)
        {
            IsEffectPresent,
            IsGradientPresent,
            IsBorderPresent,
            IsCornersPresent
        };
        if (includeAnimation)
            checks.Add(IsAnimationPresent);

        var hasFallback = false;
        var hasDuplicate = false;
        foreach (var check in checks)
        {
            if (!check(GeneralRegSub))
                continue;

            if (check(partRegSub))
                hasDuplicate = true;
            else
                hasFallback = true;
        }

        if (!hasFallback && !hasDuplicate)
            return ParallelTabFillState.None;

        return new ParallelTabFillState(
            Highlight: true,
            ToolTip: GlassSettingsResources.Get(
                hasFallback
                    ? "Popup_ParallelTabFallbackTooltip"
                    : "Popup_ParallelTabDuplicateTooltip"));
    }

    public static (bool SharedWarning, string? SharedToolTip, bool SeparateWarning, string? SeparateToolTip)
        EvaluateScopeBar()
    {
        var sharedHasAny = HasAnyScopedParameter(GeneralRegSub, includeAnimation: true);
        var separateHasAny = HasAnyScopedParameter("Menu", includeAnimation: true)
                             || HasAnyScopedParameter("DropDown", includeAnimation: true)
                             || HasAnyScopedParameter("ToolTip", includeAnimation: false);

        return (
            sharedHasAny,
            sharedHasAny ? GlassSettingsResources.Get("Popup_ParallelScopeSharedTooltip") : null,
            separateHasAny,
            separateHasAny ? GlassSettingsResources.Get("Popup_ParallelScopeSeparateTooltip") : null);
    }
}
