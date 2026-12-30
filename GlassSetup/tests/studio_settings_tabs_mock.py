#!/usr/bin/env python3
"""Portable checks for the settings dialog: fixed size and studio-style tabs.

The studio settings dialog is a hosted surface in the main window. It must not
change its size when the user switches tabs, and the tabs are the studio's own
`TabView` strip rather than a `Pivot`. Windows is not available here, so the
checks read the XAML and the panel code and keep the layout rules in place.

Contract:
- the width keeps the GlassSettings range (580..660); the height is the room the
  main window gives minus the edge margin, so the dialog is pulled to the
  available height and no page can change it;
- what does not fit scrolls inside the dialog body, so the last card is always
  reachable (a measured page height used to clip it);
- the panel uses a `TabView` strip with non-closable items; every page lives
  outside the `TabView` in one host with no height of its own;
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


# --- 1. width from GlassSettings, height from the main window --------------

host_start = MAIN_XAML.index('x:Name="SettingsDialogHost"')
host_end = MAIN_XAML.index("</Grid>", MAIN_XAML.index('x:Name="SettingsDialogPrimaryButton"'))
host = MAIN_XAML[host_start:host_end]

check('MinWidth="580"' in host and 'MaxWidth="660"' in host,
      "the surface keeps the GlassSettings width range")
check('x:Name="SettingsDialogPanel"' in host, "the surface is nameable for the height rule")
panel_tag = re.search(r'<Border x:Name="SettingsDialogPanel".*?>', MAIN_XAML, re.S).group(0)
for attribute in ("Width", "Height", "MaxHeight", "MinHeight"):
    # MinWidth/MaxWidth are the GlassSettings width range, not a typed size.
    check(re.search(r'(?<![A-Za-z])' + attribute + r'="', panel_tag) is None,
          f"the surface does not hard-code {attribute}")
check('HorizontalAlignment="Center"' in panel_tag and 'VerticalAlignment="Center"' in panel_tag,
      "the surface stays centred over the scrim")
check('SizeChanged="SettingsDialogHost_SizeChanged"' in MAIN_XAML,
      "the surface follows the window size")

# Height = the room the main window gives, minus the edge margin, and never a
# strip: the window decides, the page does not.
check("private void ApplySettingsDialogHeight()" in MAIN_CS, "the height rule exists")
check("var available = SettingsDialogHost.ActualHeight;" in MAIN_CS,
      "the rule asks the dialog host for its height")
check("available = RootGrid.ActualHeight;" in MAIN_CS,
      "before the host is laid out the window root is used")
check("var height = Math.Max(DialogMinHeight, available - DialogEdgeMargin * 2);" in MAIN_CS,
      "the height fills the window minus the edge margin")
check("SettingsDialogPanel.Height = height;" in MAIN_CS, "the height is applied to the surface")
check("private const double DialogMinHeight = 280;" in MAIN_CS, "a tiny window cannot collapse it")
show_body = MAIN_CS[MAIN_CS.index("private void ShowSettingsDialog()"):]
show_body = show_body[: show_body.index("\n    }")]
check(show_body.index("ApplySettingsDialogHeight();") < show_body.index("SettingsDialogHost.Visibility"),
      "the height is set before the dialog becomes visible")
check("ApplySettingsDialogHeight();" in MAIN_CS[MAIN_CS.index("private void SettingsDialogHost_SizeChanged"):][:400],
      "a window resize re-applies the height")
check("MaxHeight" not in MAIN_CS, "no ceiling constant survives the switch to filling the window")
check('MaxHeight="720"' not in host, "the old fixed height cap is gone")

# --- 1b. the body scrolls -------------------------------------------------

scroll = re.search(r'<ScrollViewer Grid.Row="1".*?>', MAIN_XAML, re.S).group(0)
check('VerticalScrollBarVisibility="Auto"' in scroll, "the dialog body scrolls")
check('x:Name="SettingsPanel"' in host, "the panel lives inside that scroll viewer")
check(host.index('<ScrollViewer Grid.Row="1"') < host.index('x:Name="SettingsPanel"'),
      "the panel is the scroll viewer content")
check('Margin="24,0,24,4"' in host, "the panel keeps a bottom inset inside the scroll area")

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

# --- 3. pages never dictate the size -------------------------------------

check('x:Name="SettingsPageHost"' in PANEL_XAML, "the pages share one host")
host_tag = re.search(r'<Grid x:Name="SettingsPageHost".*?>', PANEL_XAML, re.S).group(0)
check("Height=" not in host_tag, "the shared host has no height")
check("SizeChanged=" not in host_tag, "the host does not re-measure itself")
for name in ("GeneralPage", "HotkeysPage", "TracePage"):
    check(f'x:Name="{name}"' in PANEL_XAML, f"page {name} exists")
check(PANEL_XAML.count('VerticalAlignment="Top"') >= 3, "pages do not stretch to fill the host")
check(re.search(r'x:Name="HotkeysPage"[^>]*Visibility="Collapsed"', PANEL_XAML, re.S) is not None,
      "the hotkey page starts hidden")
check(re.search(r'x:Name="TracePage"[^>]*Visibility="Collapsed"', PANEL_XAML, re.S) is not None,
      "the trace page starts hidden")
check(re.search(r'x:Name="GeneralPage"(?![^>]*Visibility="Collapsed")', PANEL_XAML) is not None,
      "the general page is the visible one")
check(PANEL_XAML.count('MinWidth="580"') == 1, "only the panel root sets the content width")

# The clipping that a measured page height caused is gone: the panel has no
# measuring code at all, the visible page simply grows and the body scrolls.
for gone in ("RefreshPageHeight", "SettingsPageHost.Height", "SettingsPageHost_SizeChanged",
             "_measuringPageHeight", "page.Measure("):
    check(gone not in PANEL_CS, f"the panel no longer contains {gone}")
check("Math.Max(" not in PANEL_CS, "no height arithmetic is left in the panel")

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
check("ApplyPageVisibility();" in PANEL_CS, "the handler switches the page")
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
