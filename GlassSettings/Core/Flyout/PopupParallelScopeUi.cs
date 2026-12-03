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
}
