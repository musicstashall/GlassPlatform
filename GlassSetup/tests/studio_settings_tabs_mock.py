#!/usr/bin/env python3
"""Portable checks for the settings dialog: fixed size and studio-style tabs.

The studio settings dialog is a hosted surface in the main window. It must not
change its size when the user switches tabs, and the tabs are the studio's own
`TabView` strip rather than a `Pivot`. Windows is not available here, so the
checks read the XAML and the panel code and keep the layout rules in place.

Contract:
- the hosted surface keeps the GlassSettings width range (580..660) and takes its
  height from the body; no size is typed in, and the only ceiling is the room in
  the window, as `HostedDialogBoundsHelper` clamps it for GlassSettings;
- the panel uses a `TabView` strip with non-closable items; every page lives
  outside the `TabView` in one host whose height is the measured maximum of the
  pages, so a half-empty page cannot shrink the dialog;
- selecting a tab shows exactly one page (index 0..2), and the handler tolerates
  the event that `InitializeComponent` raises before the pages exist;
- the tab headers are localized with the keys used before the change;
- the project-files card says only what the switch does, and the switch itself is
  labelled On/Off (Вкл./Выкл.), not with the previous descriptive pair.
"""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


PANEL_XAML = read("GlassUIStudio/StudioSettingsPanel.xaml")
PANEL_CS = read("GlassUIStudio/StudioSettingsPanel.cs")
MAIN_XAML = read("GlassUIStudio/MainWindow.xaml")
MAIN_CS = read("GlassUIStudio/MainWindow.Settings.cs")
EN_RESW = read("GlassUIStudio/Strings/en-US/Resources.resw")
RU_RESW = read("GlassUIStudio/Strings/ru-RU/Resources.resw")

checks = 0


def check(condition: bool, message: str) -> None:
    global checks
    assert condition, message
    checks += 1


def resw_value(resw: str, key: str) -> str:
    match = re.search(
        r'<data name="' + re.escape(key) + r'" xml:space="preserve"><value>(.*?)</value></data>',
        resw,
        re.S,
    )
    assert match is not None, f"missing resource {key}"
    return match.group(1)


# --- 1. size comes from the content, as in GlassSettings ------------------

host_start = MAIN_XAML.index('x:Name="SettingsDialogHost"')
host_end = MAIN_XAML.index("</Grid>", MAIN_XAML.index('x:Name="SettingsDialogPrimaryButton"'))
host = MAIN_XAML[host_start:host_end]

# GlassSettings requests 580..660 for the app-settings dialog and lets the height
# follow the body; HostedDialogBoundsHelper only clamps it to the container.
check('MinWidth="580"' in host and 'MaxWidth="660"' in host,
      "the surface keeps the GlassSettings width range")
check('x:Name="SettingsDialogPanel"' in host, "the surface is nameable for the clamp")
panel_tag = re.search(r'<Border x:Name="SettingsDialogPanel".*?>', MAIN_XAML, re.S).group(0)
for attribute in ("Width", "Height", "MaxHeight", "MinHeight"):
    # MinWidth/MaxWidth are the GlassSettings width range, not a typed size.
    check(re.search(r'(?<![A-Za-z])' + attribute + r'="', panel_tag) is None,
          f"the surface does not hard-code {attribute}")
check('Background="{ThemeResource AcrylicInAppFillColorDefaultBrush}"' in panel_tag,
      "the surface is still the hosted dialog panel")
check('HorizontalAlignment="Center"' in panel_tag and 'VerticalAlignment="Center"' in panel_tag,
      "the surface stays centred over the scrim")
check('SizeChanged="SettingsDialogHost_SizeChanged"' in MAIN_XAML,
      "the surface height is bounded by the available space")

# The only ceiling is the room in the window, computed, never a constant.
check("private const double DialogEdgeMargin = 20;" in MAIN_CS, "the edge margin is a named constant")
check("var ceiling = e.NewSize.Height - DialogEdgeMargin * 2;" in MAIN_CS,
      "the ceiling follows the window instead of a fixed number")
check("SettingsDialogPanel.MaxHeight = ceiling;" in MAIN_CS, "the ceiling is applied to the surface")
check('MaxHeight="720"' not in host, "the old fixed height cap is gone")
check(re.search(r'SettingsDialogPanel[^\n]*Height="[0-9]', MAIN_XAML) is None,
      "no numeric height is attached to the panel")

# --- 2. tabs instead of a Pivot -------------------------------------------

check("<TabView" in PANEL_XAML, "the panel has a TabView strip")
check("<Pivot" not in PANEL_XAML and "<PivotItem" not in PANEL_XAML,
      "the Pivot is gone")
check('x:Name="SettingsTabs"' in PANEL_XAML, "the strip has a name for the selection handler")
check('IsAddTabButtonVisible="False"' in PANEL_XAML, "settings tabs are not addable")
check(PANEL_XAML.count('IsClosable="False"') == 3, "the three settings tabs are not closable")
for name in ("GeneralTab", "HotkeysTab", "TraceTab"):
    check(f'x:Name="{name}"' in PANEL_XAML, f"tab {name} exists")

# Every TabViewItem carries an empty Grid: the content is hosted outside, so the
# strip contributes only its header height.
tab_items = re.findall(r"<TabViewItem\b.*?</TabViewItem>", PANEL_XAML, re.S)
check(len(tab_items) == 3, "exactly three TabViewItems")
for item in tab_items:
    check("<Grid />" in item, "the TabViewItem hosts nothing but an empty Grid")

# --- 3. one page host, height measured from the pages ---------------------

check('x:Name="SettingsPageHost"' in PANEL_XAML, "the pages share one host")
host_tag = re.search(r'<Grid x:Name="SettingsPageHost".*?>', PANEL_XAML, re.S).group(0)
check("Height=" not in host_tag, "the shared host has no height in XAML")
check('x:Name="SettingsPanelRoot"' in PANEL_XAML, "the panel root is nameable for the fallback width")
for name in ("GeneralPage", "HotkeysPage", "TracePage"):
    check(f'x:Name="{name}"' in PANEL_XAML, f"page {name} exists")
check(PANEL_XAML.count('VerticalAlignment="Top"') >= 3, "pages do not stretch to fill the host")
check(re.search(r'x:Name="HotkeysPage"[^>]*Visibility="Collapsed"', PANEL_XAML, re.S) is not None,
      "the hotkey page starts hidden")
check(re.search(r'x:Name="TracePage"[^>]*Visibility="Collapsed"', PANEL_XAML, re.S) is not None,
      "the trace page starts hidden")
check(re.search(r'x:Name="GeneralPage"(?![^>]*Visibility="Collapsed")', PANEL_XAML) is not None,
      "the general page is the visible one")

# The shared height is the maximum of the three pages, measured, not typed.
check("private void RefreshPageHeight()" in PANEL_CS, "the page height is computed")
check("var pages = new FrameworkElement[] { GeneralPage, HotkeysPage, TracePage };" in PANEL_CS,
      "all three pages are measured")
check("pages[i].Visibility = Visibility.Visible;" in PANEL_CS,
      "a hidden page is shown for the measure pass")
check("page.Measure(new Size(width, double.PositiveInfinity));" in PANEL_CS,
      "pages measure unconstrained in height")
check("height = Math.Max(height, page.DesiredSize.Height);" in PANEL_CS,
      "the shared height is the tallest page")
check("SettingsPageHost.Height = height;" in PANEL_CS, "the host takes the measured height")
check("pages[i].Visibility = previous[i];" in PANEL_CS, "the selection is restored after measuring")
check("double.IsNaN(current)" in PANEL_CS, "an unset Height (NaN) is handled")
check("width = SettingsPanelRoot.MinWidth;" in PANEL_CS,
      "before the first layout the panel width is the measurement width")
refresh_body = PANEL_CS[PANEL_CS.index("public void RefreshLocalizedContent()"):]
refresh_body = refresh_body[: refresh_body.index("\n    }")]
check("RefreshPageHeight();" in refresh_body, "a language change re-measures the pages")
check("RefreshPageHeight();" in PANEL_CS[PANEL_CS.index("private void OnLoaded"):][:400],
      "the first layout measures the pages once the widths are known")
check("private void SettingsPageHost_SizeChanged(object sender, SizeChangedEventArgs e)" in PANEL_CS,
      "a width change re-measures the pages")
check("if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 0.5)" in PANEL_CS,
      "only a width change triggers the re-measure")
check("private bool _measuringPageHeight;" in PANEL_CS, "the measure pass is guarded against itself")
check(PANEL_XAML.count('MinWidth="580"') == 1, "only the panel root sets the content width")

# --- 4. selection handler -------------------------------------------------

check('SelectionChanged="SettingsTabs_SelectionChanged"' in PANEL_XAML,
      "the strip reports selection")
check("private void SettingsTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)"
      in PANEL_CS, "the handler exists")
for page in ("GeneralPage", "HotkeysPage", "TracePage"):
    check(f"{page}.Visibility = " in PANEL_CS, f"{page} visibility is switched")
check(PANEL_CS.count("Visibility.Visible : Visibility.Collapsed") == 3,
      "each of the three pages toggles both ways")
check("if (GeneralPage is null || HotkeysPage is null || TracePage is null)" in PANEL_CS,
      "the handler survives the event raised during InitializeComponent")
check("if (_measuringPageHeight)" in PANEL_CS,
      "the selection handler ignores the measure pass")
check("private void ApplyPageVisibility()" in PANEL_CS and
      "var index = SettingsTabs.SelectedIndex;" in PANEL_CS,
      "pages follow the selected index")

# --- 5. localized tab headers --------------------------------------------

for key in ("Settings_TabGeneral", "Settings_TabHotkeys", "Settings_TabTrace"):
    check(f'"{key}"' in PANEL_CS, f"tab header uses {key}")
    check(f'name="{key}"' in EN_RESW and f'name="{key}"' in RU_RESW, f"{key} exists in both languages")
check("GeneralTab.Header = G(" in PANEL_CS and "HotkeysTab.Header = G(" in PANEL_CS and
      "TraceTab.Header = G(" in PANEL_CS, "headers are assigned from resources")
check("SettingsPivot" not in PANEL_CS, "the old pivot name is gone from the panel code")

# --- 6. project-files card wording ---------------------------------------

for resw, description, on_label, off_label in (
    (EN_RESW, "Open “.glassproj” project files", "On", "Off"),
    (RU_RESW, "Открывать файлы проектов «.glassproj»", "Вкл.", "Выкл."),
):
    check(resw_value(resw, "Settings_FileAssociationDescription") == description,
          "the card says only what the switch does")
    check(resw_value(resw, "Settings_FileAssociationOn") == on_label, "the switch says On")
    check(resw_value(resw, "Settings_FileAssociationOff") == off_label, "the switch says Off")

for resw in (EN_RESW, RU_RESW):
    description = resw_value(resw, "Settings_FileAssociationDescription")
    check("Windows user" not in description and "пользовател" not in description,
          "the per-user explanation left the card")
    check(".glassproj" in description, "the card names the extension")
    check('«.glassproj»' in description or '“.glassproj”' in description,
          "the extension is quoted")

check('FileAssociationSwitch.OnContent = G("Settings_FileAssociationOn");' in PANEL_CS and
      'FileAssociationSwitch.OffContent = G("Settings_FileAssociationOff");' in PANEL_CS,
      "the switch takes the On/Off labels from resources")
check('x:Name="FileAssociationSwitch"' in PANEL_XAML and
      'Toggled="FileAssociationSwitch_Toggled"' in PANEL_XAML,
      "the switch and its handler are untouched")

# --- 7. resource parity ---------------------------------------------------

en_keys = set(re.findall(r'<data name="([^"]+)"', EN_RESW))
ru_keys = set(re.findall(r'<data name="([^"]+)"', RU_RESW))
check(en_keys == ru_keys, f"resource keys differ: {sorted(en_keys ^ ru_keys)}")
check(len(en_keys) > 100, "the resource set is the full studio set")

print(f"studio_settings_tabs_mock: {checks} checks passed")
