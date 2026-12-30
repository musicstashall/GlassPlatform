#!/usr/bin/env python3
"""Portable checks for the settings dialog: fixed size and studio-style tabs.

The studio settings dialog is a hosted surface in the main window. It must not
change its size when the user switches tabs, and the tabs are the studio's own
`TabView` strip rather than a `Pivot`. Windows is not available here, so the
checks read the XAML and the panel code and keep the layout rules in place.

Contract:
- the width keeps the GlassSettings range (580..660) and the height comes from the
  content, so the dialog keeps its full height and is centred in the window; the
  only ceiling is the room in the window minus the edge margin, and the body
  scrolls once that ceiling bites (a low window never clips a card);
- the height is stable across tabs because every page stays in the layout and the
  inactive ones are transparent and inert, so the host is always as tall as the
  tallest page - no measure pass and no typed number;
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


# --- 1. width from GlassSettings, height from the content ------------------

host_start = MAIN_XAML.index('x:Name="SettingsDialogHost"')
host_end = MAIN_XAML.index("</Grid>", MAIN_XAML.index('x:Name="SettingsDialogPrimaryButton"'))
host = MAIN_XAML[host_start:host_end]

check('MinWidth="580"' in host and 'MaxWidth="660"' in host,
      "the surface keeps the GlassSettings width range")
check('x:Name="SettingsDialogPanel"' in host, "the surface is nameable for the limit rule")
panel_tag = re.search(r'<Border x:Name="SettingsDialogPanel".*?>', MAIN_XAML, re.S).group(0)
for attribute in ("Width", "Height", "MaxHeight", "MinHeight"):
    # MinWidth/MaxWidth are the GlassSettings width range, not a typed size.
    check(re.search(r'(?<![A-Za-z])' + attribute + r'="', panel_tag) is None,
          f"the surface does not hard-code {attribute}")
check('VerticalAlignment="Center"' in panel_tag and 'HorizontalAlignment="Center"' in panel_tag,
      "the dialog is centred, so its own height stays in the middle of the window")
check('SizeChanged="SettingsDialogHost_SizeChanged"' in MAIN_XAML,
      "the limit follows the window size")

# The dialog keeps its own (content) height and is only capped when the window is
# short: no stretching to the window, no typed height.
check("private void ApplySettingsDialogMaxHeight()" in MAIN_CS, "the limit rule exists")
check("var available = SettingsDialogHost.ActualHeight;" in MAIN_CS,
      "the rule asks the dialog host for its height")
check("available = RootGrid.ActualHeight;" in MAIN_CS,
      "before the host is laid out the window root is used")
check("var ceiling = Math.Max(DialogMinHeight, available - DialogEdgeMargin * 2);" in MAIN_CS,
      "the ceiling is the room in the window minus the edge margin")
check("SettingsDialogPanel.MaxHeight = ceiling;" in MAIN_CS, "the ceiling is applied as a maximum only")
check("SettingsDialogPanel.Height" not in MAIN_CS, "the dialog is never stretched to the window")
check("private const double DialogMinHeight = 280;" in MAIN_CS, "a tiny window cannot collapse it")
show_body = MAIN_CS[MAIN_CS.index("private void ShowSettingsDialog()"):]
show_body = show_body[: show_body.index("\n    }")]
check(show_body.index("ApplySettingsDialogMaxHeight();") < show_body.index("SettingsDialogHost.Visibility"),
      "the limit is set before the dialog becomes visible")
check("ApplySettingsDialogMaxHeight();" in MAIN_CS[MAIN_CS.index("private void SettingsDialogHost_SizeChanged"):][:400],
      "a window resize re-applies the limit")
check('MaxHeight="720"' not in host, "the old fixed height cap is gone")

# --- 1b. the body still scrolls when the ceiling bites --------------------

scroll = re.search(r'<ScrollViewer Grid.Row="1".*?>', MAIN_XAML, re.S).group(0)
check('VerticalScrollBarVisibility="Auto"' in scroll, "the dialog body scrolls")
check('x:Name="SettingsPanel"' in host, "the panel lives inside that scroll viewer")
check(host.index('<ScrollViewer Grid.Row="1"') < host.index('x:Name="SettingsPanel"'),
      "the panel is the scroll viewer content")
check('Margin="24,0,24,4"' in host, "the panel keeps a bottom inset inside the scroll area")
check('<RowDefinition Height="*" />' in host,
      "the body row takes the room left under the ceiling, so it scrolls instead of clipping")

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

# --- 3. the tallest page sets the height, without a measure pass ----------

check('x:Name="SettingsPageHost"' in PANEL_XAML, "the pages share one host")
host_tag = re.search(r'<Grid x:Name="SettingsPageHost".*?>', PANEL_XAML, re.S).group(0)
check("Height=" not in host_tag, "the shared host has no height")
check("SizeChanged=" not in host_tag, "the host does not re-measure itself")
for name in ("GeneralPage", "HotkeysPage", "TracePage"):
    check(f'x:Name="{name}"' in PANEL_XAML, f"page {name} exists")
check(PANEL_XAML.count('VerticalAlignment="Top"') >= 3, "pages do not stretch to fill the host")
for name in ("GeneralPage", "HotkeysPage", "TracePage"):
    page_tag = re.search(r'<ContentControl x:Name="' + name + r'".*?>', PANEL_XAML, re.S)
    check(page_tag is not None,
          f"{name} is a ContentControl: IsEnabled exists only on Control, not on a panel")
    check('Visibility="Collapsed"' not in page_tag.group(0),
          f"{name} stays in the layout, so the host keeps the tallest height")

# Inactive pages stay laid out but transparent and inert: the host is as tall as
# the tallest page in every tab, which is what keeps the dialog still.
for name in ("HotkeysPage", "TracePage"):
    tag = re.search(r'<ContentControl x:Name="' + name + r'".*?>', PANEL_XAML, re.S).group(0)
    check('Opacity="0"' in tag, f"{name} starts invisible but laid out")
    check('IsEnabled="False"' in tag, f"{name} starts inert")
    check('IsHitTestVisible="False"' in tag, f"{name} starts untouchable")
general_tag = re.search(r'<ContentControl x:Name="GeneralPage".*?>', PANEL_XAML, re.S).group(0)
check('Opacity="0"' not in general_tag, "the general page is the visible one")

check("private static void SetPageActive(Control page, bool active)" in PANEL_CS,
      "one helper switches a page, typed as Control so IsEnabled exists")
check("IsHitTestVisible" in PANEL_XAML and 'IsEnabled="False"' in PANEL_XAML,
      "the inactive pages carry both gates in XAML")
# Regression guard for the build error "Unknown member 'IsEnabled' on element
# 'StackPanel'": only elements that derive from Control may carry it.
is_enabled_tags = re.findall(r'<[A-Za-z:]+[^>]*IsEnabled="[^"]*"[^>]*>', PANEL_XAML)
check(len(is_enabled_tags) == 2, "the two inactive pages carry IsEnabled")
for tag in is_enabled_tags:
    check(tag.startswith("<ContentControl"),
          f"only a Control carries IsEnabled, not a panel: {tag.split()[0]}")
for panel in ("Grid", "StackPanel", "Border"):
    check(f'<{panel} ' not in " ".join(is_enabled_tags),
          f"no {panel} carries IsEnabled")
for line in ("page.Opacity = active ? 1 : 0;", "page.IsHitTestVisible = active;",
             "page.IsEnabled = active;"):
    check(line in PANEL_CS, f"the helper sets {line.split(' =')[0]}")
check("active ? AccessibilityView.Content : AccessibilityView.Raw" in PANEL_CS,
      "an invisible page leaves the accessibility tree")
check("SetPageActive(GeneralPage, index == 0);" in PANEL_CS and
      "SetPageActive(HotkeysPage, index == 1);" in PANEL_CS and
      "SetPageActive(TracePage, index == 2);" in PANEL_CS,
      "each page follows the selected index")
check(PANEL_XAML.count('MinWidth="580"') == 1, "only the panel root sets the content width")

# No measuring code: the layout answers the question by itself.
for gone in ("RefreshPageHeight", "SettingsPageHost.Height", "SettingsPageHost_SizeChanged",
             "_measuringPageHeight", "page.Measure(", "Math.Max("):
    check(gone not in PANEL_CS, f"the panel no longer contains {gone}")

# --- 4. selection handler -------------------------------------------------

check('SelectionChanged="SettingsTabs_SelectionChanged"' in PANEL_XAML,
      "the strip reports selection")
check("private void SettingsTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)"
      in PANEL_CS, "the handler exists")
for page in ("GeneralPage", "HotkeysPage", "TracePage"):
    check(f"SetPageActive({page}, " in PANEL_CS, f"{page} is switched")
check("Visibility.Visible : Visibility.Collapsed" not in PANEL_CS,
      "pages are not hidden, they are deactivated")
check("if (GeneralPage is null || HotkeysPage is null || TracePage is null)" in PANEL_CS,
      "the handler survives the event raised during InitializeComponent")
check("ApplyPageVisibility();" in PANEL_CS, "the handler switches the page")
check("private void ApplyPageVisibility()" in PANEL_CS and
      "var index = SettingsTabs.SelectedIndex < 0 ? 0 : SettingsTabs.SelectedIndex;" in PANEL_CS,
      "pages follow the selected index, and an empty selection shows the first page")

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
