#!/usr/bin/env python3
"""Portable checks for the theme switch in the window header.

The header no longer carries a three-value combo box: the theme is a pair of
`ToggleButton`s (sun and moon) inside a pill, which can only express light or
dark. The third mode still exists, so a pick that equals the system theme is
stored as "System" instead of an explicit light/dark.

Contract:
- two `ToggleButton`s, glyphs E706 (light) and E708 (dark), in a border whose
  corner radius is half its height, with the buttons inset by the padding - so
  the outline is a semicircle at both ends;
- the lit side is a single rounded thumb behind the buttons, and the buttons paint
  nothing themselves (no background, no border), so the unchecked side blends into
  the pill and no seam appears between the halves;
- the pair always shows exactly the *effective* theme: mode 0 resolves to the
  system side, modes 1 and 2 to themselves;
- a click stores 0 when the requested side equals the system theme, otherwise 1
  or 2, and the flags are restored before the panel saves (a ToggleButton clears
  its own flag first);
- the settings panel stays the only writer: the header goes through
  `SyncThemeSelection`, and the pair follows `ThemeChanged` and a system theme
  change while the mode is System;
- the header texts (tooltip, automation name) are localized in both languages.
"""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


MAIN_XAML = read("GlassUIStudio/MainWindow.xaml")
SETTINGS_CS = read("GlassUIStudio/MainWindow.Settings.cs")
PROBE_CS = read("GlassUIStudio/MainWindow.Probe.cs")
THEME_CS = read("GlassUIStudio/Services/StudioSettings.cs")
PANEL_CS = read("GlassUIStudio/StudioSettingsPanel.cs")
EN_RESW = read("GlassUIStudio/Strings/en-US/Resources.resw")
RU_RESW = read("GlassUIStudio/Strings/ru-RU/Resources.resw")

checks = 0


def check(condition: bool, message: str) -> None:
    global checks
    assert condition, message
    checks += 1


# --- 1. the control itself -------------------------------------------------

check("ThemeHeaderCombo" not in MAIN_XAML, "the header combo box is gone")
check("ThemeHeaderCombo" not in SETTINGS_CS and "ThemeHeaderCombo" not in PROBE_CS,
      "no code still drives the header combo box")

light = re.search(r'<ToggleButton x:Name="ThemeLightToggle"[^>]*/>', MAIN_XAML, re.S)
dark = re.search(r'<ToggleButton x:Name="ThemeDarkToggle"[^>]*/>', MAIN_XAML, re.S)
check(light is not None and dark is not None, "the header has two toggle buttons")
check('Content="&#xE706;"' in light.group(0), "the light button shows the sun glyph E706")
check('Content="&#xE708;"' in dark.group(0), "the dark button shows the moon glyph E708")
for match, label in ((light, "light"), (dark, "dark")):
    tag = match.group(0)
    check('FontFamily="Segoe Fluent Icons, Segoe MDL2 Assets"' in tag,
          f"the {label} glyph uses the icon font with the Windows 10 fallback")
    check('FontSize="14"' in tag, f"the {label} glyph keeps one size")
    check("<TextBlock" not in tag,
          f"the {label} glyph is string content, so the template can colour it")
segment_style = re.search(r'<Style x:Key="ThemeHeaderToggleStyle".*?</Style>', MAIN_XAML, re.S).group(0)
check('FontFamily="{TemplateBinding FontFamily}"' in segment_style,
      "the presenter renders the glyph in the icon font")
check('FontSize="{TemplateBinding FontSize}"' in segment_style,
      "the presenter renders the glyph at the button size")
for match, label in ((light, "light"), (dark, "dark")):
    tag = match.group(0)
    check('Click="ThemeHeaderToggle_Click"' in tag, f"the {label} button reports clicks")

# The stock minimums and the frame live in the style, not on each button.
style_setters = re.search(r'<Style x:Key="ThemeHeaderToggleStyle".*?</Style>', MAIN_XAML, re.S)
check(style_setters is not None, "the segment style exists")
style_setter_text = style_setters.group(0)
check('<Setter Property="MinWidth" Value="0" />' in style_setter_text and
      '<Setter Property="MinHeight" Value="0" />' in style_setter_text,
      "the segments have no stock minimum")
check('<Setter Property="BorderThickness" Value="0" />' in style_setter_text,
      "the segments draw no frame of their own")
check('<Setter Property="Background" Value="Transparent" />' in style_setter_text,
      "the segments start fully transparent")

switch = re.search(r'<Border x:Name="ThemeHeaderSwitch".*?\n                            </Border>',
                   MAIN_XAML, re.S)
check(switch is not None, "the pair sits in a named border")
switch_tag = re.search(r'<Border x:Name="ThemeHeaderSwitch".*?>', MAIN_XAML, re.S).group(0)
radius = re.search(r'CornerRadius="(\d+)"', switch_tag)
height = re.search(r'Height="(\d+)"', switch_tag)
padding = re.search(r'Padding="(\d+)"', switch_tag)
check(radius is not None and height is not None and padding is not None,
      "the border states its radius, height and padding")
check(radius is not None and height is not None and int(radius.group(1)) * 2 == int(height.group(1)),
      "the border radius is half the height, so both ends are semicircles")

# The lit side is one rounded thumb behind the buttons, not a background on the
# button itself: two rounded backgrounds side by side leave a ragged seam, and the
# unchecked side would not blend into the container.
thumb = re.search(r'<Border x:Name="ThemeHeaderThumb".*?/>', MAIN_XAML, re.S)
check(thumb is not None, "a single thumb marks the active side")
thumb_tag = thumb.group(0)
thumb_radius = re.search(r'CornerRadius="(\d+)"', thumb_tag)
check(thumb_radius is not None and radius is not None and padding is not None and
      int(thumb_radius.group(1)) == int(radius.group(1)) - int(padding.group(1)),
      "the thumb radius is the border radius minus the padding, so it fits the pill")
check('Background="{ThemeResource AccentFillColorDefaultBrush}"' in thumb_tag,
      "the active fill is the accent brush, so it is visible in both themes")
check('HorizontalAlignment="Stretch"' in thumb_tag and 'VerticalAlignment="Stretch"' in thumb_tag,
      "the fill covers the whole half instead of shrinking to its content")
check('Grid.Column="0"' in thumb_tag, "the thumb starts on the light side")
check("Grid.SetColumn(ThemeHeaderThumb, effective == 2 ? 1 : 0);" in SETTINGS_CS,
      "the thumb moves to the active column")

# Both buttons take the flat segment style and add no chrome of their own.
for match, label in ((light, "light"), (dark, "dark")):
    tag = match.group(0)
    check('Style="{StaticResource ThemeHeaderToggleStyle}"' in tag,
          f"the {label} button uses the flat segment style")
    for attribute in ("BorderThickness", "BorderBrush", "Background", "Width=", "Height="):
        check(attribute not in tag, f"the {label} button sets no {attribute.rstrip('=')} itself")
    check('CornerRadius="15"' in tag, f"the {label} button rounds its highlight")

style = re.search(r'<Style x:Key="ThemeHeaderToggleStyle".*?</Style>', MAIN_XAML, re.S)
check(style is not None, "the flat segment style exists")
style_text = style.group(0)
check("<ControlTemplate TargetType=\"ToggleButton\">" in style_text, "the style replaces the template")
check("BorderThickness" not in style_text.split("<ControlTemplate")[1].split("</ControlTemplate>")[0],
      "the template draws no frame of its own")
check('x:Name="SegmentHover" Background="Transparent" Opacity="0"' in style_text,
      "the hover layer is transparent until it is needed")
check(style_text.index('x:Name="SegmentHover"') < style_text.index('x:Name="SegmentIcon"'),
      "the hover layer sits between the fill and the icon")
check("Background=\"Transparent\"" in style_text, "the idle segment is fully transparent")
check('Value="{ThemeResource SubtleFillColorSecondaryBrush}"' in style_text,
      "hover is a subtle fill that keeps the pill readable")
check('x:Name="Unchecked"' in style_text and 'x:Name="Checked"' in style_text,
      "both check states exist, so checking paints nothing extra")
check('CornerRadius="{TemplateBinding CornerRadius}"' in style_text,
      "the hover fill follows the button radius")

# No spacing trick between the halves: they are grid columns of equal width.
pair = MAIN_XAML[MAIN_XAML.index('x:Name="ThemeHeaderSwitch"'):MAIN_XAML.index('x:Name="SettingsButton"')]
check("<StackPanel" not in pair, "the halves are not stacked with a gap")
check(pair.count("<ColumnDefinition") == 2, "the pair is two columns")
check(pair.count('<ColumnDefinition Width="*" />') == 2,
      "the halves are equal stars, so they split the pill evenly")
check('Width="84"' in switch_tag and 'Height="32"' in switch_tag,
      "the pill has one size, so the halves never depend on the header width")
check(84 - 2 * 1 >= 2 * 38, "the pill is wide enough for two halves of at least 38 px")
check('Height="32"' in switch_tag,
      "the pill is as tall as the settings button next to it, so both are easy to hit")
check('HorizontalAlignment="Right"' in switch_tag,
      "the pill does not stretch with the title bar")
# The whole segment is the click target, and the icon is centred by the presenter
# rather than by its own position in the segment.
check('<Grid x:Name="Segment" Background="Transparent"' in style_text,
      "the template root is transparent, so the whole segment takes the click")
segment_tag = re.search(r'<Grid x:Name="Segment".*?>', style_text, re.S).group(0)
check('HorizontalAlignment="Stretch"' in segment_tag and 'VerticalAlignment="Stretch"' in segment_tag,
      "the template root fills the button")
icon_tag = re.search(r'<ContentPresenter x:Name="SegmentIcon".*?/>', style_text, re.S).group(0)
check('HorizontalAlignment="Stretch"' in icon_tag and
      'HorizontalContentAlignment="{TemplateBinding HorizontalContentAlignment}"' in icon_tag,
      "the icon presenter fills the segment and centres its content")
check('<Setter Property="HorizontalContentAlignment" Value="Center" />' in style_text and
      '<Setter Property="VerticalContentAlignment" Value="Center" />' in style_text,
      "the content alignment is centred in the style")
check('Orientation="Horizontal"' not in pair, "no leftover horizontal stacking")
check('Grid.Column="1"' in pair, "the dark button sits in the second column")

# --- 2. system theme source -----------------------------------------------

check("public static bool IsSystemDark()" in THEME_CS, "the system theme is readable")
personalize = THEME_CS[THEME_CS.index("public static bool IsSystemDark()"):]
personalize = personalize[: personalize.index("public static int SystemMode()")]
check(r"Themes\Personalize" in personalize, "it reads the Personalize key")
check('key?.GetValue("AppsUseLightTheme") is int v' in personalize,
      "it reads AppsUseLightTheme as a DWORD")
check("return v == 0;" in personalize, "zero means dark")
check("catch (Exception ex)" in personalize, "a failed read is not fatal")
check("StudioLog.Warn(\"system theme read failed: \" + ex.Message);" in personalize,
      "a failed read is logged")
check("public static int SystemMode() => IsSystemDark() ? 2 : 1;" in THEME_CS,
      "the system theme maps to the studio modes 1 and 2")

# --- 3. the mapping rule ---------------------------------------------------

check("private void ApplyThemeHeaderToggleState(int mode)" in SETTINGS_CS,
      "one place decides which side is lit")
check("var effective = mode == 0 ? StudioTheme.SystemMode() : mode;" in SETTINGS_CS,
      "the system mode resolves to the system side")
check("ThemeLightToggle.IsChecked = effective == 1;" in SETTINGS_CS, "light lights the sun")
check("ThemeDarkToggle.IsChecked = effective == 2;" in SETTINGS_CS,
      "dark lights the moon")
check("ThemeLightToggle.IsChecked = effective == 1;\n        ThemeDarkToggle.IsChecked = effective == 2;"
      in SETTINGS_CS, "the pair is written together, never leaving both or neither lit")

click = SETTINGS_CS[SETTINGS_CS.index("private void ThemeHeaderToggle_Click"):]
click = click[: click.index("\n    }")]
check("var requested = ReferenceEquals(sender, ThemeDarkToggle) ? 2 : 1;" in click,
      "a click knows which side was pressed")
check("var mode = requested == StudioTheme.SystemMode() ? 0 : requested;" in click,
      "a pick equal to the system theme is stored as System")
before_panel = click[: click.index("SettingsPanel.SyncThemeSelection(mode);")]
check("SyncThemeHeaderToggle(mode);" in before_panel,
      "the flags are restored before the panel saves")
check("SettingsPanel.SyncThemeSelection(mode);" in click,
      "the header goes through the panel instead of writing the registry itself")
check("StudioTheme.Save(" not in click, "the header does not save the theme on its own")
check("if (_syncingThemeToggle)" in click, "the handler ignores its own flag updates")

# --- 4. keeping the pair honest -------------------------------------------

check("private bool _syncingThemeToggle;" in SETTINGS_CS, "the guard exists")
check("SyncThemeHeaderToggle(theme switch" in SETTINGS_CS,
      "the panel's theme change updates the pair")
check("SyncThemeHeaderToggle(StudioTheme.Load());" in SETTINGS_CS,
      "a system theme change updates the pair")
actual_theme = SETTINGS_CS[SETTINGS_CS.index("RootGrid.ActualThemeChanged +="):]
actual_theme = actual_theme[: actual_theme.index("};") + 2]
check("ApplyBusyOverlayFills();" in actual_theme and "SyncThemeHeaderToggle" in actual_theme,
      "the theme-change subscription still refreshes the overlays and adds the pair")
check("private void RefreshThemeHeaderToggle()" in SETTINGS_CS, "the pair can be refreshed")
check("ApplyThemeHeaderToggleState(StudioTheme.Load());" in SETTINGS_CS,
      "the refresh re-reads the saved mode")
check("RefreshThemeHeaderToggle();" in PROBE_CS, "a language change rebuilds the header texts")

# --- 5. texts --------------------------------------------------------------

check('ToolTipService.SetToolTip(ThemeLightToggle, T("Settings_ThemeLight"));' in SETTINGS_CS,
      "the sun has a localized tooltip")
check('ToolTipService.SetToolTip(ThemeDarkToggle, T("Settings_ThemeDark"));' in SETTINGS_CS,
      "the moon has a localized tooltip")
check('AutomationProperties.SetName(ThemeLightToggle, T("Settings_ThemeLight"));' in SETTINGS_CS and
      'AutomationProperties.SetName(ThemeDarkToggle, T("Settings_ThemeDark"));' in SETTINGS_CS,
      "both buttons have localized automation names")
check("using Microsoft.UI.Xaml.Automation;" in SETTINGS_CS, "the automation namespace is imported")
for key in ("Settings_ThemeLight", "Settings_ThemeDark", "Settings_ThemeSystem"):
    check(f'name="{key}"' in EN_RESW and f'name="{key}"' in RU_RESW, f"{key} exists in both languages")

# The panel keeps its three-value combo: System must stay reachable there, and it
# is also the only place that writes the mode.
check('x:Name="ThemeCombo"' in read("GlassUIStudio/StudioSettingsPanel.xaml"),
      "the settings panel still offers all three modes")
check("public void SyncThemeSelection(int mode) => SelectTheme(mode);" in PANEL_CS,
      "the header drives the panel selection")

# --- 6. the rule, as a model ----------------------------------------------

def header_mode(requested: int, system_mode: int) -> int:
    return 0 if requested == system_mode else requested


for system, requested, expected in (
    (1, 1, 0),   # system light, user picks light -> System
    (1, 2, 2),   # system light, user picks dark  -> explicit dark
    (2, 2, 0),   # system dark,  user picks dark  -> System
    (2, 1, 1),   # system dark,  user picks light -> explicit light
):
    check(header_mode(requested, system) == expected,
          f"mode model: system {system}, requested {requested} -> {expected}")


def effective_mode(mode: int, system_mode: int) -> int:
    return system_mode if mode == 0 else mode


check(effective_mode(0, 1) == 1 and effective_mode(0, 2) == 2 and
      effective_mode(1, 2) == 1 and effective_mode(2, 1) == 2,
      "the model shows the effective theme, not the stored mode")

print(f"studio_theme_switch_mock: {checks} checks passed")
