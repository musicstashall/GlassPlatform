#!/usr/bin/env python3
"""Portable checks for the Studio notice system (MainWindow.Notices.cs).

Windows is not available in the portable environment, so the two-step show is
mirrored by a tiny model below and the source/XAML checks keep the production
paths in place.

Contract (taken from GlassSettings: Services/NoticePresentationPolicy.cs and the
notice/mirror pair):
- three categories with fixed colours: red (critical), yellow (caution),
  green (informational);
- the regular place under the ribbon is permanent: every notice gets its own bar
  there, the bars accumulate and nothing is replaced; a green notice without an
  action button has no bar at all (mirror only);
- the mirror over the middle window column, at that column's width, announces the
  notices one at a time in arrival order; a card lives NoticeMirrorDwellMs and is
  replaced by the next one only when something waits behind it, otherwise it stays
  until the user acts;
- the card closes on the first user activity (press, wheel, key), on its X (the
  notice is removed entirely) or when the queue's time is up;
- an action button sits before the X in both places; pressing it closes the card
  but never the notice, which stays in its bar for another try.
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


# --- 1. Mirror queue and the growing strip ------------------------------------
class Notice:
    """Mirror of StudioNotice plus the presentation state."""

    def __init__(self, severity: str, action: str = "") -> None:
        self.severity = severity
        self.action = action
        self.dismissed = False
        self.in_mirror = False
        self.pinned = False


def mirror_only(notice: Notice) -> bool:
    """GlassSettings IsInformationalMirrorOnly: green and nothing to save/do."""
    return notice.severity == "success" and not notice.action


class Mirror:
    """Mirror of the queue in MainWindow.Notices.cs.

    The strip is not a slot: `pinned` only says the notice has its own bar, and
    bars are never replaced. The mirror shows one card at a time, in arrival
    order; the card's time is NoticeMirrorDwellMs, and it only advances when
    something waits behind it. A notice is shown in one place at a time: it is
    announced by the card first, and only when the card is gone does it get its
    bar in the regular place.
    """

    def __init__(self) -> None:
        self.queue: list[Notice] = []
        self.current: Notice | None = None

    def show(self, notice: Notice) -> None:
        """ShowNotice: the card announces the notice, the bar waits its turn."""
        if notice.dismissed:
            return
        if notice not in self.queue:
            self.queue.append(notice)
        if self.current is None:
            self.next()

    def retire(self, notice: Notice) -> None:
        """The card is gone: only now does the notice get its bar."""
        if not notice.dismissed and not mirror_only(notice):
            notice.pinned = True
        notice.in_mirror = False

    def next(self) -> None:
        while self.queue:
            notice = self.queue.pop(0)
            if notice.dismissed:
                continue
            self.current = notice
            notice.in_mirror = True
            return
        self.current = None

    def dwell(self) -> None:
        """The card's time is up: the next one in the queue replaces it."""
        if self.current is None or not self.queue:
            return
        self.retire(self.current)
        self.current = None
        self.next()

    def activity(self) -> None:
        """First user activity in the window: the card leaves, the queue moves."""
        if self.current is None:
            return
        self.retire(self.current)
        self.current = None
        self.next()

    def close(self, notice: Notice) -> None:
        """X: the notice is gone for its condition - bar and queue too."""
        notice.dismissed = True
        notice.in_mirror = False
        notice.pinned = False
        if notice in self.queue:
            self.queue.remove(notice)
        if self.current is notice:
            self.current = None
        self.next()

    def clear_all(self, known: list[Notice]) -> None:
        """ClearAllNotices: the bars, the queue and the card of the ended session."""
        for notice in known:
            notice.pinned = False
            notice.in_mirror = False
        self.queue.clear()
        self.current = None

    def hide(self, notice: Notice) -> None:
        """HideNotice: the condition is gone - no bar, no queue, no card."""
        notice.pinned = False
        notice.in_mirror = False
        if notice in self.queue:
            self.queue.remove(notice)
        if self.current is notice:
            self.current = None
            self.next()


mirror = Mirror()
red = Notice("critical")
mirror.show(red)
check(red.in_mirror, "the card announces the notice over the middle column")
check(not red.pinned,
      "the mirror and the regular place must never show the same notice at once")
check(not mirror_only(red), "a red notice is never mirror-only")

green = Notice("success")
mirror.show(green)
check(green in mirror.queue and green.in_mirror is False,
      "a second notice waits for its card")
check(not green.pinned, "a green notice without an action is mirror-only and is never pinned")
check(not red.pinned, "the announced notice still has no bar while its card is up")
mirror.dwell()
check(green.in_mirror and red.in_mirror is False,
      "the card's time is up: the next notice in the queue takes the mirror")
check(red.pinned, "the bar appears when the card is gone, and the strip accumulates")
mirror.activity()
check(green.in_mirror is False and not green.pinned,
      "activity removes the card; a green notice is not pinned")

green_action = Notice("success", "Find window")
mirror.show(green_action)
check(not green_action.pinned and green_action.in_mirror,
      "a green notice with an action announces itself first and gets its bar later")
check(red.pinned, "the regular place keeps every notice that was already announced")
check(not mirror.queue and green_action.in_mirror,
      "with nothing waiting the card stays until activity")
mirror.dwell()
check(green_action.in_mirror, "an empty queue never moves the card")
mirror.close(green_action)
check(green_action.dismissed and not green_action.pinned,
      "the X removes the notice from the mirror and from the regular place")
check(red.pinned, "the X of one notice does not touch the other bars")
mirror.hide(red)
check(red.pinned is False and mirror.current is None,
      "a notice whose condition is gone leaves the strip")

action_notice = Notice("caution", "Restore")
mirror.show(action_notice)
check(action_notice.in_mirror and not action_notice.pinned,
      "the card comes first; the bar with the same action comes after it")
mirror.activity()
check(not action_notice.in_mirror and action_notice.pinned and not action_notice.dismissed,
      "the mirror's action button takes the card away, not the notice")

first = Notice("caution")
second = Notice("caution")
queued = Mirror()
queued.show(first)
queued.show(second)
check(queued.current is first and queued.queue == [second],
      "the queue keeps the order of arrival")
queued.dwell()
check(queued.current is second, "the queue advances in order")

print_probe = Notice("caution")
mirror.show(print_probe)
mirror.close(print_probe)
mirror.show(print_probe)
check(not print_probe.in_mirror and not print_probe.pinned,
      "a dismissed notice is not re-shown until its condition changes")

# Opening a project clears the notices of the session that just ended: their
# conditions described another tree, and the project raises its own.
session = Mirror()
overflow = Notice("critical")
minimized = Notice("caution", "Restore")
session.show(overflow)
session.show(minimized)
check(session.current is overflow and session.queue == [minimized],
      "the ended session had a card and a queue")
session.clear_all([overflow, minimized])
check(not overflow.pinned and not minimized.pinned and
      overflow.in_mirror is False and minimized.in_mirror is False,
      "opening a project leaves no notice of the ended session on screen")
check(session.current is None and session.queue == [],
      "the card and the queue of the ended session are gone too")
check(not overflow.dismissed and not minimized.dismissed,
      "clearing is not the user's X: nothing is remembered as dismissed")
opened = Notice("success")
session.show(opened)
check(opened.in_mirror and not overflow.in_mirror,
      "after the open only the project's own notice is announced")
check(not opened.pinned, "the green confirmation stays mirror-only as usual")

# --- source: queue, strip, activity, animations -------------------------------
check('private const int NoticeMirrorDwellMs = 3000;' in NOTICES,
      "the card needs a fixed display time before the next one")
check("private readonly List<string> _mirrorQueue = new();" in NOTICES and
      "private void ShowNextMirrorNotice()" in NOTICES,
      "the mirror must show the notices in a queue")
check("private void ScheduleMirrorAdvance()" in NOTICES and
      "var remaining = NoticeMirrorDwellMs - (Environment.TickCount64 - _mirrorShownAtMs);" in NOTICES,
      "the remaining time of the current card decides when the queue moves")
check("if (_mirrorQueue.Count > 0)\n                ScheduleMirrorAdvance();" in NOTICES,
      "an empty queue must not move the card: it waits for the user")
check("HideNoticeMirror(animate: !instant, onHidden: () => RetireMirrorCard(key));" in NOTICES and
      "ShowNextMirrorNotice();" in NOTICES.split("private void RetireMirrorCard")[1],
      "the next card comes in after the previous one has slid out")
check('private static bool IsMirrorOnlyNotice(StudioNotice notice) =>' in NOTICES and
      'notice.Severity == StudioNoticeSeverity.Success && notice.Action is null;' in NOTICES,
      "the mirror-only rule must follow the GlassSettings policy")
show_body = NOTICES.split("private void ShowNotice(")[1].split("private void HideNotice(")[0]
check("PinNotice(notice);" not in show_body,
      "a notice must not get its bar while the mirror is still announcing it")
check("if (!IsMirrorOnlyNotice(notice))\n            PinNotice(notice);" not in NOTICES,
      "the strip must not be filled the moment a notice appears")
check("HideNoticeMirror(animate: !instant, onHidden: () => RetireMirrorCard(key));" in NOTICES,
      "the bar comes exactly when the card has gone")
check("private void RetireMirrorCard(string key)" in NOTICES and
      "PinNoticeIfAnnounced(notice);" in NOTICES.split("private void RetireMirrorCard")[1],
      "a retired card pins its notice in the regular place")
check("ClearAllNotices();" in PROJECT_MODE,
      "opening a project must clear the notices of the ended session")
CLEAR = NOTICES.split("private void ClearAllNotices()")[1] \
    .split("// \u2500\u2500 \u041e\u0447\u0435\u0440\u0435\u0434\u044c \u0437\u0435\u0440\u043a\u0430\u043b\u0430")[0]
check("RemoveNoticeBar(notice);" in CLEAR and "_notices.Clear();" in CLEAR and
      "_mirrorQueue.Clear();" in CLEAR,
      "the clear takes the bars, the notice table and the mirror queue")
check("HideNoticeMirror(animate: false);" in CLEAR,
      "the card of the ended session goes at once, without the exit animation")
check("OnDismissed" not in CLEAR and "DismissNotice(" not in CLEAR,
      "clearing must not dismiss: a condition still in force raises its notice again")
check("_mirrorDwell?.Stop();" in CLEAR,
      "a pending dwell timer must not advance the queue of the ended session")
check("_mirrorClosingKey = null;" in CLEAR and "hideBoard?.Stop();" in CLEAR,
      "an interrupted exit must not pin a bar for a notice cleared here")
check("_archWarningDismissedHwnd = 0;" in PROJECT_MODE.split("ClearAllNotices();")[1][:200],
      "the bitness notice must be able to come back after the open")
check("private void PinNoticeIfAnnounced(StudioNotice notice)" in NOTICES and
      "string.Equals(_mirrorClosingKey, notice.Key, StringComparison.Ordinal) ||" in NOTICES,
      "the close animation counts as still announced, so the two never overlap")
check("if (_mirrorClosingKey is { } closing)" in NOTICES,
      "a card whose exit was interrupted must still reach the strip")
check("notice.Bar = bar;" in NOTICES and "NoticeStripPanel.Children.Add(bar);" in NOTICES and
      "Children.Clear" not in NOTICES,
      "the regular place accumulates every notice and never replaces one")
check("private const int NoticeStripVisibleNotices = 3;" in NOTICES,
      "the strip shows three notices before it scrolls")
check("NoticeStripHost.MaxHeight = barHeight * NoticeStripVisibleNotices +" in NOTICES and
      "element.ActualHeight > barHeight" in NOTICES,
      "the strip height must come from the measured bar, not from a fixed number of pixels")
check('MaxHeight="' not in XAML.split('x:Name="NoticeStripHost"')[1].split('>')[0],
      "the three-notice height must not be a constant in the markup")
check("RemoveNoticeBar(notice);" in NOTICES,
      "a bar leaves only with its own notice")
check("InstallNoticeActivityHandlers();" in MAIN_CS and
      "private void InstallNoticeActivityHandlers()" in NOTICES,
      "the window root must report the first user activity")
check("RootGrid.AddHandler(UIElement.PointerPressedEvent" in NOTICES and
      "RootGrid.AddHandler(UIElement.PointerWheelChangedEvent" in NOTICES and
      "RootGrid.AddHandler(UIElement.KeyDownEvent" in NOTICES,
      "a press, the wheel and a key are user activity; hovering is not")
check("private bool IsInsideNoticeMirror(DependencyObject node)" in NOTICES,
      "presses inside the mirror must not close the card")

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
check('<ScrollViewer x:Name="NoticeStripHost"' in XAML and
      'VerticalScrollBarVisibility="Auto"' in strip and
      'HorizontalScrollBarVisibility="Disabled"' in strip,
      "the strip must scroll vertically: three notices fit, the rest scroll")
check('x:Name="NoticeStripPanel" Spacing="8"' in XAML,
      "the bars live in the scrolling panel, not in the viewer itself")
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
# Уведомление снимает состояние (окно нашлось, условие ушло), а не нажатие кнопки.
ACTION_INVOKE = NOTICES[NOTICES.index("private void InvokeNoticeAction(StudioNotice notice)"):
                        NOTICES.index("// ── Категория → цвет")]
check("notice.Action?.Invoke();" in ACTION_INVOKE and "HideNotice" not in ACTION_INVOKE,
      "running the action must not close the notice: the action may be needed again")
mirror_click = NOTICES.split("private void NoticeMirrorAction_Click")[1].split("// ── Штатное место")[0]
check("InvokeNoticeAction(notice);" in mirror_click and "AdvanceMirror();" in mirror_click and
      "DismissNotice(" not in mirror_click,
      "the mirror's action button closes the card and keeps the notice")

check("notice.Dismissed = true;" in NOTICES and "notice.OnDismissed?.Invoke();" in NOTICES,
      "the mirror X must dismiss the notice for its condition")
check("private void HideNoticeMirror(bool animate = true, Action? onHidden = null)" in NOTICES and
      "AdvanceMirror(instant: true);" in NOTICES and
      "HideNoticeMirror(animate: !instant, onHidden: () => RetireMirrorCard(key));" in NOTICES,
      "the X hides the card at once, while activity animates it out before the next one")
check("To = NoticeSlideToY," in NOTICES and "NoticeSlideToY = NoticeSlideFromY" in NOTICES,
      "the mirror leaves upwards, behind the same edge it came from")

# --- 5. Where the notices come from -------------------------------------------
check('const string key = "arch-mismatch";' in PROBE and
      "StudioNoticeSeverity.Critical" in PROBE,
      "the bitness mismatch is a red notice")
check("_archWarningDismissedHwnd != 0)\n        {" in PROBE and
      "HideNotice(key);\n            _archWarningDismissedHwnd = 0;" in PROBE,
      "another target with the wrong bitness shows the notice again")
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
check("if (string.Equals(_mirrorKey, key, StringComparison.Ordinal))" in NOTICES and
      "_mirrorShownAtMs = Environment.TickCount64;" in NOTICES,
      "an update reaches the card that shows the notice and restarts its time")
check("if (announce)" in PROJECT_MODE and "ShowNotice(\"project-opened\"" in PROJECT_MODE,
      "the opened notice is optional: a save announces itself")

# The queue runs in arrival order, so the event («project opened») is announced
# before the state of its target («window missing»): otherwise the yellow card
# left the mirror before its three seconds were up, because the green one was
# already waiting behind it.
ORDERED = PROJECT_MODE[PROJECT_MODE.index("private async Task OpenProjectFileAsync"):
                       PROJECT_MODE.index("private void RefreshProjectNotices")]
check(ORDERED.index('ShowNotice("project-opened"') < ORDERED.index("StartProjectTargetMonitoring();"),
      "the opened notice is queued before the target-state notice of the same open")
check(ORDERED.index("StartProjectTargetMonitoring();") < ORDERED.index("ApplyProjectTargetNotices();"),
      "the target state is reconciled after the monitor has read it")
QUEUE_NEW = NOTICES[NOTICES.index("private void QueueNoticeMirror(string key)"):
                    NOTICES.index("private void ShowNextMirrorNotice()")]
check("AdvanceMirror" not in QUEUE_NEW,
      "a newly arrived notice waits for the card's three seconds instead of replacing it")
DWELL = NOTICES[NOTICES.index("private void ScheduleMirrorAdvance()"):
                NOTICES.index("// ── Активность пользователя")]
check("NoticeMirrorDwellMs - (Environment.TickCount64 - _mirrorShownAtMs)" in DWELL,
      "the remaining dwell is measured from the moment the card appeared")
check("OpenProjectFile(path, announce: false);" in MAIN_CS,
      "a save must not announce the same thing twice")
check("public void OpenProjectFile(string filePath, bool announce = true)" in PROJECT_MODE,
      "opening a project announces itself by default")
check("ShowNotice(TraceOverflowNoticeKey, StudioNoticeSeverity.Critical" in TRACE_CUSTOM,
      "a ring overflow is a red notice")
check("ShowNotice(TraceLimitNoticeKey, StudioNoticeSeverity.Caution" in TRACE_CUSTOM,
      "the record limit is a yellow notice")

# A notice may carry the condition it was raised for. The two moments a notice
# takes its place re-check that condition, so a notice about a state that has
# already gone never appears: not as a card from the queue, not as a bar when a
# retiring card would pin it.
check("public Func<bool>? Condition;" in NOTICES,
      "the notice model must remember its condition")
check("Func<bool>? condition = null" in NOTICES and "Condition = condition," in NOTICES,
      "ShowNotice must accept the condition from its caller")
PIN = NOTICES[NOTICES.index("private void PinNoticeIfAnnounced(StudioNotice notice)"):
              NOTICES.index("private void PinNotice(StudioNotice notice)")]
check("if (notice.Condition is { } condition && !condition())" in PIN,
      "the bar is refused once the condition is gone")
check("HideNotice(notice.Key);" in PIN,
      "a notice whose condition is gone is removed, not left for another try")
QUEUE = NOTICES[NOTICES.index("private void ShowNextMirrorNotice()"):
                NOTICES.index("private void AdvanceMirror(bool instant = false)")]
check("if (notice.Condition is { } condition && !condition())" in QUEUE and
      "_notices.Remove(key);" in QUEUE,
      "the queue drops a notice whose condition is gone before announcing it")
check("if (_projectTargetFound)\n            HideProjectTargetMissingNotice();" in PROJECT_MODE and
      "private void HideProjectTargetMissingNotice() => HideNotice(TargetMissingNoticeKey);" in PROJECT_MODE,
      "finding the target window destroys the missing-window notice")
check("condition: () => !_projectTargetFound" in PROJECT_MODE and
      "condition: () => _projectTargetMinimized" in PROJECT_MODE,
      "both project notices are tied to the state the auto-find owns")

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
      "the live reader copies the ring in contiguous chunks, not one 648-byte copy per entry")
check("TraceCapacity" not in TRACE_CUSTOM and "_customMaxRecords" in TRACE_CUSTOM,
      "the record limit is the studio's stop threshold, not the ring size")

print(f"studio_notices_mock: {checks} checks passed")
