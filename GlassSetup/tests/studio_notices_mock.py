#!/usr/bin/env python3
"""Portable checks for the Studio notice system (MainWindow.Notices.cs).

Windows is not available in the portable environment, so the two-step show is
mirrored by a tiny model below and the source/XAML checks keep the production
paths in place.

Contract (taken from GlassSettings: Services/NoticePresentationPolicy.cs and the
notice/mirror pair):
- three categories with fixed colours: red (critical), yellow (caution),
  green (informational);
- a notice is shown in the dropdown mirror first, over the middle window column,
  and its width is that column's width;
- after a dwell it moves to the regular place under the ribbon and stretches to
  the full window width;
- closing the mirror with X cancels pinning: such a notice never reaches the
  regular place;
- a green notice without an action button is not pinned at all — mirror only;
- an action button sits before the X, both in the mirror and in the pinned bar,
  and running the action closes the notice.
"""
from __future__ import annotations

import re

from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


NOTICES = read("GlassUIStudio/MainWindow.Notices.cs")
XAML = read("GlassUIStudio/MainWindow.xaml")
PROBE = read("GlassUIStudio/MainWindow.Probe.cs")
PROJECT_MODE = read("GlassUIStudio/MainWindow.ProjectMode.cs")
TRACE_CUSTOM = read("GlassUIStudio/MainWindow.TraceCustom.cs")
MAIN_CS = read("GlassUIStudio/MainWindow.xaml.cs")
WINDOW_TREE = read("GlassUIStudio/MainWindow.WindowTree.cs")

checks = 0


def check(condition: bool, message: str) -> None:
    global checks
    assert condition, message
    checks += 1


def resources(language: str) -> dict[str, str]:
    import xml.etree.ElementTree as ET

    root = ET.fromstring(read(f"GlassUIStudio/Strings/{language}/Resources.resw"))
    return {d.get("name"): (d.findtext("value") or "") for d in root.findall("data")}


EN = resources("en-US")
RU = resources("ru-RU")


# --- 1. Two-step presentation -------------------------------------------------
class Notice:
    """Mirror of StudioNotice plus the show/pin state machine."""

    def __init__(self, severity: str, action: str = "") -> None:
        self.severity = severity
        self.action = action
        self.dismissed = False
        self.in_mirror = False
        self.pinned = False


def mirror_only(notice: Notice) -> bool:
    """GlassSettings IsInformationalMirrorOnly: green and nothing to save/do."""
    return notice.severity == "success" and not notice.action


def show(notice: Notice) -> None:
    if notice.dismissed or notice.pinned:
        return
    notice.in_mirror = True


def mirror_closed(notice: Notice) -> None:
    notice.dismissed = True
    notice.in_mirror = False


def dwell(notice: Notice) -> None:
    """What the dwell timer does once it fires."""
    if not notice.in_mirror or notice.dismissed:
        return
    notice.in_mirror = False
    if mirror_only(notice):
        return
    notice.pinned = True


red = Notice("critical")
show(red)
check(red.in_mirror and not red.pinned, "a notice starts in the mirror, not in the strip")
dwell(red)
check(red.pinned and not red.in_mirror, "after the dwell the notice moves to the strip")
check(not mirror_only(red), "a red notice is never mirror-only")

green = Notice("success")
show(green)
dwell(green)
check(not green.pinned and not green.in_mirror,
      "a green notice without an action is mirror-only and is never pinned")

green_action = Notice("success", "Find window")
show(green_action)
dwell(green_action)
check(green_action.pinned, "a green notice with an action still moves to the strip")

closed = Notice("caution", "Restore")
show(closed)
mirror_closed(closed)
dwell(closed)
check(not closed.pinned, "closing the mirror cancels pinning")
check(closed.dismissed, "the closed notice stays dismissed for its condition")

print_probe = Notice("caution")
show(print_probe)
mirror_closed(print_probe)
show(print_probe)
check(not print_probe.in_mirror and not print_probe.pinned,
      "a dismissed notice is not re-shown until its condition changes")

check('private const int NoticeMirrorDwellMs = 3000;' in NOTICES,
      "the mirror needs a dwell before pinning")
check('private static bool IsMirrorOnlyNotice(StudioNotice notice) =>' in NOTICES and
      'notice.Severity == StudioNoticeSeverity.Success && notice.Action is null;' in NOTICES,
      "the mirror-only rule must follow the GlassSettings policy")
check("StartNoticeMirrorDwell(notice);" in NOTICES and "PinNotice(notice);" in NOTICES,
      "the dwell must end in the strip")
check("if (IsMirrorOnlyNotice(notice))" in NOTICES and "HideNoticeMirror();" in NOTICES,
      "green mirror-only notices must leave the mirror without pinning")

# --- 2. Categories and colours ------------------------------------------------
for severity, brush in (
        ("Critical", "SystemFillColorCritical"),
        ("Caution", "SystemFillColorCaution"),
        ("Success", "SystemFillColorSuccess")):
    check(f'NoticeBrush("{brush}BackgroundBrush")' in NOTICES,
          f"{severity} needs the {brush} background")
    check(f'NoticeBrush("{brush}Brush")' in NOTICES,
          f"{severity} needs the {brush} accent")
check("StudioNoticeSeverity.Critical => InfoBarSeverity.Error," in NOTICES,
      "red notices map to the error bar")
check("StudioNoticeSeverity.Caution => InfoBarSeverity.Warning," in NOTICES,
      "yellow notices map to the warning bar")
check("_ => InfoBarSeverity.Success," in NOTICES,
      "green notices map to the success bar")

# --- 3. Mirror geometry and the full-width strip ------------------------------
check('x:Name="NoticeStripHost" Grid.Row="1" Spacing="8"' in XAML,
      "the pinned strip sits under the ribbon")
check("NoticeStripHost" in XAML and 'Margin=' not in XAML.split('x:Name="NoticeStripHost"')[1].split('/>')[0],
      "the pinned strip must span the whole window width, without side margins")
check('x:Name="CenterGrid"' in XAML and 'SizeChanged="CenterGrid_SizeChanged"' in XAML,
      "the middle column must report its width to the mirror")
check("var width = CenterGrid.ActualWidth;" in NOTICES,
      "the mirror takes the middle column width")
check("NoticeMirrorCard.Width = width;" in NOTICES,
      "the mirror must be as wide as the middle column")
check("CenterGrid.TransformToVisual(NoticePopupHost)" in NOTICES,
      "the mirror must stand over the middle column, not over the window")
check("HorizontalAlignment = HorizontalAlignment.Stretch," in NOTICES and
      "Margin = new Thickness(0)," in NOTICES,
      "pinned notices stretch to the full window width")

# --- 4. Action button, close button and wording -------------------------------
mirror = XAML.split('x:Name="NoticeMirrorCard"')[1].split("</Border>")[0]
check('x:Name="NoticeMirrorAction"' in mirror and 'x:Name="NoticeMirrorClose"' in mirror,
      "the mirror needs an action button and a close button")
check(mirror.index('x:Name="NoticeMirrorAction"') < mirror.index('x:Name="NoticeMirrorClose"'),
      "the action button stands to the left of the X")
check('Click="NoticeMirrorClose_Click"' in mirror and 'Click="NoticeMirrorAction_Click"' in mirror,
      "both mirror buttons need handlers")
check("bar.ActionButton = action;" in NOTICES,
      "the pinned bar must carry the same action")
check("Margin = new Thickness(0, 0, 8, 0)," in NOTICES,
      "the pinned action button keeps its distance from the X")
check("HideNotice(notice.Key);\n        action?.Invoke();" in NOTICES,
      "running the action closes the notice")

check("notice.Dismissed = true;" in NOTICES and "notice.OnDismissed?.Invoke();" in NOTICES,
      "the mirror X must dismiss the notice for its condition")
check("_mirrorDwell?.Stop();" in NOTICES, "the dwell must stop with the mirror")

# --- 5. Where the notices come from -------------------------------------------
check('const string key = "arch-mismatch";' in PROBE and
      "StudioNoticeSeverity.Critical" in PROBE,
      "the bitness mismatch is a red notice")
check("ShowNotice(MinimizedNoticeKey, StudioNoticeSeverity.Caution" in PROJECT_MODE,
      "the minimized target is a yellow notice")
check("actionText: T(\"Project_RestoreWindowAction\")" in PROJECT_MODE,
      "the minimized notice needs the restore button")
check("ShowNotice(TargetMissingNoticeKey, StudioNoticeSeverity.Caution" in PROJECT_MODE,
      "the missing project window is a yellow notice")
check("actionText: T(\"Project_FindWindowAction\")" in PROJECT_MODE,
      "the missing-window notice needs the find button")
check("ShowNotice(\"project-opened\", StudioNoticeSeverity.Success" in PROJECT_MODE,
      "opening a project is a green notice")
check("ShowNotice(\"project-saved\", StudioNoticeSeverity.Success" in MAIN_CS,
      "saving a project is a green notice")
check("ShowNotice(TraceOverflowNoticeKey, StudioNoticeSeverity.Critical" in TRACE_CUSTOM,
      "a ring overflow is a red notice")
check("ShowNotice(TraceLimitNoticeKey, StudioNoticeSeverity.Caution" in TRACE_CUSTOM,
      "the record limit is a yellow notice")

# --- 6. Find window: notice action and the root menu --------------------------
check("private async void FindProjectWindow()" in PROJECT_MODE,
      "the find-window action is missing")
check("NativeMethods.ShowWindow(root, NativeMethods.SW_RESTORE);" in PROJECT_MODE,
      "finding a minimized target must restore it")
check("await TryBindLiveProjectTargetAsync(manifest);" in PROJECT_MODE,
      "finding the window must rebind the live tree")
check("CreateFindWindowMenuItem()" in WINDOW_TREE and
      WINDOW_TREE.count("CreateFindWindowMenuItem()") >= 2,
      "the root menu and the offline snapshot menu share the find-window item")
check('new MenuFlyoutItem { Text = T("Project_FindWindowAction") }' in WINDOW_TREE,
      "the tree menu item must be localized")

# --- 7. Strings ---------------------------------------------------------------
check(RU["ArchWarningMessageFormat"] ==
      "Цель {0} имеет неподдерживаемую разрядность {1}, выберите цель с разрядностью {2}.",
      "the bitness notice must offer the right bitness")
check(RU["Project_MinimizedTargetBody"].startswith("Окно цели {1} проекта «{0}» свёрнуто; анализ невозможен.")
      and "«Восстановить»" in RU["Project_MinimizedTargetBody"],
      "the minimized notice must name the restore button")
check("Project_MinimizedTargetTitle" not in RU and "Project_MinimizedTargetTitle" not in EN,
      "the minimized title is merged into the body")
check("Project_ForeignTargetTitle" not in RU and "Project_ForeignTargetBody" not in RU,
      "the impossible foreign-target notice is gone")
check(RU["Trace_NoticeOverflowTitle"] == "Кольцо трассы переполнено" and
      RU["Trace_NoticeOverflowBody"] == "Зонд деактивирован, приступайте к анализу.",
      "the ring overflow notice must say the probe is deactivated")
check("HUD" in RU["Status_HotkeyUnavailable"] and "занята" in RU["Status_HotkeyUnavailable"],
      "the hotkey message must describe the busy chord, not a disabled HUD")
check("Взаимодействие" not in RU["Status_AimFormat"],
      "the aim message must not advertise the removed interact state")
check("Probe" not in RU["Status_ProbeExited"] and "патч" not in RU["Status_ProbeExited"],
      "the exit message must not mention Probe or patches")
check("Probe" not in RU["Status_ProbeErrorFormat"] and "Probe" not in RU["Status_LockedFormat"],
      "status messages must say «зонд», not Probe")
check(RU["Project_FindWindowAction"] == "Найти окно" and
      RU["Project_RestoreWindowAction"] == "Восстановить",
      "the two action buttons must be named as agreed")
for key in ("Project_TargetMissingTitle", "Project_TargetMissingBody",
            "Project_TargetMissingStatus", "Project_TargetConnectedFormat",
            "Project_NoProject"):
    check(key in EN and key in RU, f"{key} is missing from the strings")

print(f"studio_notices_mock: {checks} checks passed")
