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

light = re.search(r'<ToggleButton x:Name="ThemeLightToggle".*?</ToggleButton>', MAIN_XAML, re.S)
dark = re.search(r'<ToggleButton x:Name="ThemeDarkToggle".*?</ToggleButton>', MAIN_XAML, re.S)
check(light is not None and dark is not None, "the header has two toggle buttons")
check('Glyph="&#xE706;"' in light.group(0), "the light button shows the sun glyph E706")
check('Glyph="&#xE708;"' in dark.group(0), "the dark button shows the moon glyph E708")
for match, label in ((light, "light"), (dark, "dark")):
    tag = match.group(0)
    check('Click="ThemeHeaderToggle_Click"' in tag, f"the {label} button reports clicks")
    check('MinWidth="0"' in tag and 'MinHeight="0"' in tag, f"the {label} button has no stock minimum")
    check('BorderThickness="0"' in tag, f"the {label} button draws no frame of its own")

switch = re.search(r'<Border x:Name="ThemeHeaderSwitch".*?>', MAIN_XAML, re.S)
check(switch is not None, "the pair sits in a named border")
switch_tag = switch.group(0)
radius = re.search(r'CornerRadius="(\d+)"', switch_tag)
height = re.search(r'Height="(\d+)"', switch_tag)
padding = re.search(r'Padding="(\d+)"', switch_tag)
check(radius is not None and height is not None and padding is not None,
      "the border states its radius, height and padding")
check(radius is not None and height is not None and int(radius.group(1)) * 2 == int(height.group(1)),
      "the border radius is half the height, so both ends are semicircles")
inner_radius = re.search(r'CornerRadius="(\d+)"', light.group(0))
check(inner_radius is not None and radius is not None and padding is not None and
      int(inner_radius.group(1)) == int(radius.group(1)) - int(padding.group(1)),
      "the button radius is the border radius minus the padding, so the edge stays round")
check('Orientation="Horizontal"' in MAIN_XAML[MAIN_XAML.index('x:Name="ThemeHeaderSwitch"'):
                                            MAIN_XAML.index('x:Name="SettingsButton"')],
      "the two buttons form one row")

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
