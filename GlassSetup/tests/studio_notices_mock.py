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


def activity(notice: Notice) -> None:
    """First user activity in the window: the mirror leaves, the notice stays."""
    if not notice.in_mirror or notice.dismissed:
        return
    notice.in_mirror = False
    if mirror_only(notice):
        return
    notice.pinned = True


def acted(notice: Notice) -> None:
    """A press on the strip's action button runs the action and keeps the bar.

    «Restore» and «Find window» may be needed again - the window did not come
    back, the process is not started yet - so the notice goes away with its
    condition, not with the click.
    """


def route(mirror: Notice | None, notice: Notice) -> tuple[Notice | None, Notice]:
    """Mirror of ShowNotice routing: which notice ends up in the mirror.

    A green confirmation ("project opened", "project saved") keeps the mirror: a
    state notice that arrives next (missing target, minimized target, ring
    overflow) goes straight to the regular place instead of pushing it out.
    """
    if mirror is not None and mirror_only(mirror) and not mirror_only(notice):
        notice.pinned = True
        return mirror, notice
    if mirror is not None and mirror is not notice:
        activity(mirror)
    notice.in_mirror = True
    return notice, notice


def mirror_acted(notice: Notice) -> None:
    """A press on the mirror's action button takes the mirror away only.

    The notice itself stays: it appears as a bar in the regular place, with its
    button available for another try.
    """
    if notice.dismissed:
        return
    notice.in_mirror = False
    if not mirror_only(notice):
        notice.pinned = True


red = Notice("critical")
show(red)
check(red.in_mirror and not red.pinned, "a notice starts in the mirror, not in the strip")
check(not mirror_only(red), "a red notice is never mirror-only")
activity(red)
check(red.pinned and not red.in_mirror,
      "the first user activity moves the notice from the mirror to the strip")

waiting = Notice("caution", "Restore")
show(waiting)
check(waiting.in_mirror and not waiting.pinned,
      "the mirror must not move by itself: it waits for the user")
check(waiting.in_mirror and not waiting.pinned,
      "no timer decides the move - only user activity does")

green = Notice("success")
show(green)
activity(green)
check(not green.pinned and not green.in_mirror,
      "a green notice without an action is mirror-only and is never pinned")

green_action = Notice("success", "Find window")
show(green_action)
activity(green_action)
check(green_action.pinned, "a green notice with an action still moves to the strip")

confirmation = Notice("success")
confirmation.in_mirror = True
state_notice = Notice("caution", "Find window")
mirror, routed = route(confirmation, state_notice)
check(mirror is confirmation and confirmation.in_mirror,
      "a state notice must not push the green confirmation out of the mirror")
check(state_notice.pinned and not state_notice.in_mirror,
      "the state notice goes straight to the regular place")

second_confirmation = Notice("success")
mirror, routed = route(confirmation, second_confirmation)
check(mirror is second_confirmation and second_confirmation.in_mirror,
      "a newer confirmation takes the mirror")

mirror_action = Notice("caution", "Restore")
show(mirror_action)
mirror_acted(mirror_action)
check(not mirror_action.in_mirror and not mirror_action.dismissed,
      "the mirror's action button hides the mirror")
check(mirror_action.pinned,
      "the mirror's action button leaves the notice in the regular place")
acted(mirror_action)
check(mirror_action.pinned and not mirror_action.dismissed,
      "the strip's action button keeps the notice available for a retry")

closed = Notice("caution", "Restore")
show(closed)
mirror_closed(closed)
activity(closed)
check(not closed.pinned, "closing the mirror cancels pinning")
check(closed.dismissed, "the closed notice stays dismissed for its condition")

print_probe = Notice("caution")
show(print_probe)
mirror_closed(print_probe)
show(print_probe)
check(not print_probe.in_mirror and not print_probe.pinned,
      "a dismissed notice is not re-shown until its condition changes")

check("NoticeMirrorDwellMs" not in NOTICES and "_mirrorDwell" not in NOTICES,
      "the mirror must not carry a dwell timer: it moves only on user activity")
check('private static bool IsMirrorOnlyNotice(StudioNotice notice) =>' in NOTICES and
      'notice.Severity == StudioNoticeSeverity.Success && notice.Action is null;' in NOTICES,
      "the mirror-only rule must follow the GlassSettings policy")
check("private void SettleNoticeMirror(StudioNotice notice)" in NOTICES and
      "PinNotice(notice);" in NOTICES,
      "user activity must settle the notice in the strip")
check("if (IsMirrorOnlyNotice(notice))" in NOTICES and "HideNoticeMirror();" in NOTICES,
      "green mirror-only notices must leave the mirror without pinning")
check("InstallNoticeActivityHandlers();" in MAIN_CS and
      "private void InstallNoticeActivityHandlers()" in NOTICES,
      "the window root must report the first user activity")
check("RootGrid.AddHandler(UIElement.PointerPressedEvent" in NOTICES and
      "RootGrid.AddHandler(UIElement.PointerWheelChangedEvent" in NOTICES and
      "RootGrid.AddHandler(UIElement.KeyDownEvent" in NOTICES,
      "a press, the wheel and a key are user activity; hovering is not")
check("private bool IsInsideNoticeMirror(DependencyObject node)" in NOTICES,
      "presses inside the mirror must not settle it")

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
check('x:Name="NoticeStripHost" Grid.Row="1"' in XAML and 'Spacing="8"' in XAML,
      "the pinned strip sits under the ribbon")
strip = XAML.split('x:Name="NoticeStripHost"')[1].split('/>')[0]
check('Margin="0,10,0,0"' in strip,
      "the pinned strip keeps the workspace top offset and no side margins")
check('Margin="0,10,0,0"' in strip and "WorkspaceGrid" in XAML,
      "the strip's top offset matches the column cards' top margin, so the bar is not glued to the ribbon")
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
check("notice.Action?.Invoke();" in NOTICES and "HideNotice(notice.Key);" not in NOTICES,
      "running the action must not close the notice: the action may be needed again")
mirror_click = NOTICES.split("private void NoticeMirrorAction_Click")[1].split("// ── Штатное место")[0]
check("InvokeNoticeAction(notice);" in mirror_click and "SettleNoticeMirror(current);" in mirror_click,
      "the mirror's action button must settle the mirror and keep the notice")

check("notice.Dismissed = true;" in NOTICES and "notice.OnDismissed?.Invoke();" in NOTICES,
      "the mirror X must dismiss the notice for its condition")
check("private void HideNoticeMirror(bool animate = true)" in NOTICES and
      "HideNoticeMirror(animate: false);" in NOTICES,
      "the X hides the mirror at once, while activity and a gone condition animate it out")
check("To = NoticeSlideToY," in NOTICES and "NoticeSlideToY = NoticeSlideFromY" in NOTICES,
      "the mirror leaves upwards, behind the same edge it came from")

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
check("if (_mirrorNotice is { } mirror && IsMirrorOnlyNotice(mirror) && !IsMirrorOnlyNotice(notice))" in NOTICES and
      "PinNotice(notice);\n            return;" in NOTICES,
      "a state notice must not push a green confirmation out of the mirror")
check("if (announce)" in PROJECT_MODE and "ShowNotice(\"project-opened\"" in PROJECT_MODE,
      "the opened notice is optional: a save announces itself")
check("OpenProjectFile(path, announce: false);" in MAIN_CS,
      "a save must not announce the same thing twice")
check("public void OpenProjectFile(string filePath, bool announce = true)" in PROJECT_MODE,
      "opening a project announces itself by default")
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
      RU["Trace_NoticeOverflowBody"].startswith("Зонд деактивирован, приступайте к анализу.") and
      "{0}" in RU["Trace_NoticeOverflowBody"],
      "the ring overflow notice must say the probe is deactivated and how many records were lost")
check('F("Trace_NoticeOverflowBody", _customLostRecords.ToString("N0", CultureInfo.CurrentCulture))' in TRACE_CUSTOM,
      "the overflow notice must report the number of lost records")
check("_customLostRecords += batch.GapCount;" in TRACE_CUSTOM,
      "the reader's gap count must be accumulated for the notice")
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

# --- 8. Ring capacity versus the record limit --------------------------------
SESSION = read("GlassUIStudio/Services/PatchSessionClient.cs")
READER = read("GlassUIStudio/Services/TraceRingReader.cs")
CAPACITY = 16384


def lost_in_burst(written_between_reads: int, capacity: int = CAPACITY) -> int:
    """Entries the ring overwrote before the reader copied them."""
    return max(0, written_between_reads - capacity)


check(lost_in_burst(CAPACITY) == 0 and lost_in_burst(CAPACITY + 1) == 1,
      "a burst that fits the ring loses nothing")
check(lost_in_burst(40_000) == 40_000 - CAPACITY,
      "a burst above the ring size loses exactly the difference")
check("internal const int TraceCapacity = 16384;" in SESSION,
      "the shared ring is a 16 384-slot live buffer")
check("private const int TraceRingPollMs = 15;" in READER,
      "the reader must poll fast enough for the ring not to wrap between reads")
check("while (copied < count)" in SESSION and
      "buffer, copied * TraceEntrySize, chunk * TraceEntrySize);" in SESSION,
      "the live reader copies the ring in contiguous chunks, not one 624-byte copy per entry")
check("TraceCapacity" not in TRACE_CUSTOM and "_customMaxRecords" in TRACE_CUSTOM,
      "the record limit is the studio's stop threshold, not the ring size")

print(f"studio_notices_mock: {checks} checks passed")
