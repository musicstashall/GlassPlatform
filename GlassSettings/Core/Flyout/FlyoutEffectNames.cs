using GlassSettings.Core.Platform;
using GlassSettings.Strings;
using Microsoft.UI.Xaml.Controls;

namespace GlassSettings.Core.Flyout;

public static class FlyoutEffectNames
{
    private const string ComboItemsResourceKey = "Combo_EffectTypeItems";
    private const string NamesResourceKey = "Combo_EffectTypeNames";

    /// <summary>На Win10 (&lt;22000) поддержаны только SWCA-эффекты 0–4 (отключить .. классический акрил).</summary>
    public const uint MaxWin10EffectTypeIndex = 4;
    public const uint MaxWin11EffectTypeIndex = 8;

    /// <summary>ET3 «Размытие (SWCA)» не поддерживается на Win11: пункт виден, но заблокирован.</summary>
    public const uint Win11UnsupportedSwcaBlurIndex = 3;

    public static uint MaxSupportedEffectTypeIndex =>
        WindowsOsHelper.IsWindows11OrGreater() ? MaxWin11EffectTypeIndex : MaxWin10EffectTypeIndex;

    public static uint ClampComboIndex(uint index) =>
        Math.Min(index, MaxSupportedEffectTypeIndex);

    public static string Get(uint index)
    {
        var names = GlassSettingsResources.GetSemicolonList(NamesResourceKey);
        if (index < names.Length)
            return names[index];
        return GlassSettingsResources.Format("Effect_Unknown", index);
    }

    public static void PopulateCombo(ComboBox combo)
    {
        combo.Items.Clear();
        var items = GlassSettingsResources.GetSemicolonList(ComboItemsResourceKey);
        var maxCount = Math.Min(items.Length, (int)MaxSupportedEffectTypeIndex + 1);
        var win11 = WindowsOsHelper.IsWindows11OrGreater();
        for (var i = 0; i < maxCount; i++)
        {
            combo.Items.Add(new ComboBoxItem
            {
                Content = items[i],
                IsEnabled = !(win11 && i == Win11UnsupportedSwcaBlurIndex),
            });
        }
    }
}
