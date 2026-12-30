#!/usr/bin/env python3
"""Portable checks for the cross-instance HUD channel.

Windows is not available in the portable environment, so the small model below
mirrors the interaction, and source checks keep the production paths in place.

The channel: one owner record for all studios. The current owner publishes its
address (pid, hwnd, process start time) into the studio registry key. A studio
that switches the HUD on reads that address, verifies that the pid and the window
still exist, sends a registered window message to that window, and the owner
releases the HUD. A record whose process and window are gone is dead: any studio
may drop it and write itself in its place. There is no file card, no polling and
no settle delay.
"""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


CHANNEL = read("GlassUIStudio/Services/Project/StudioHudChannel.cs")
WINDOW = read("GlassUIStudio/MainWindow.HudChannel.cs")
MAIN_CS = read("GlassUIStudio/MainWindow.xaml.cs")
MAIN_PROBE = read("GlassUIStudio/MainWindow.Probe.cs")
PROJECT_MODE = read("GlassUIStudio/MainWindow.ProjectMode.cs")
NATIVE = read("GlassUIStudio/Services/NativeMethods.cs")
SETTINGS = read("GlassUIStudio/Services/StudioSettings.cs")
DOCS = read("GlassUIStudio/docs/StudioUi.md")

checks = 0


def check(condition: bool, message: str) -> None:
    global checks
    assert condition, message
    checks += 1


# --- 1. Interaction model --------------------------------------------------
class Studio:
    def __init__(self, pid: int, name: str) -> None:
        self.pid = pid
        self.name = name
        self.hud = False
        self.ticks = 100 + pid

    @property
    def hwnd(self) -> int:
        return 1000 + self.pid

    def release(self, record: dict) -> None:
        """Owner side of the release message."""
        if not self.hud:
            return
        self.hud = False
        if record.get("pid") == self.pid:
            record.clear()


def is_live(record: dict, alive: dict[int, int], windows: set[int]) -> bool:
    """Mirror of StudioHudChannel.IsLive: pid, start time and window."""
    pid = record.get("pid")
    if pid is None or record.get("hwnd") not in windows:
        return False
    return alive.get(pid) == record.get("ticks")


def claim(who: Studio, record: dict, alive: dict[int, int], windows: set[int]) -> int:
    """Mirror of StudioHudChannel.Claim: returns the pid that was asked."""
    previous = 0
    if record:
        if record.get("pid") == who.pid and record.get("hwnd") == who.hwnd:
            return 0
        if is_live(record, alive, windows):
            previous = record["pid"]
            by_pid(previous).release(record)
        else:
            # Dead record: any studio may drop it and write itself in place.
            record.clear()
    record.update(pid=who.pid, hwnd=who.hwnd, ticks=who.ticks)
    windows.add(who.hwnd)
    who.hud = True
    return previous


def clear(record: dict, self_pid: int, self_hwnd: int,
          alive: dict[int, int], windows: set[int]) -> bool:
    """Mirror of StudioHudChannel.ClearOwner: ours, or a dead record."""
    if not record:
        return False
    ours = record.get("pid") == self_pid and record.get("hwnd") == self_hwnd
    if not ours and is_live(record, alive, windows):
        return False
    record.clear()
    return True


record: dict = {}
alive = {1: 101, 2: 102, 3: 103}
windows: set[int] = set()
a, b, c = Studio(1, "A"), Studio(2, "B"), Studio(3, "C")
studios = {studio.pid: studio for studio in (a, b, c)}
by_pid = lambda pid: studios[pid]  # noqa: E731

check(claim(a, record, alive, windows) == 0, "the first studio takes the HUD itself")
check(a.hud and record["pid"] == 1, "the record points at the first studio")

check(claim(b, record, alive, windows) == 1, "the second studio asks the first one")
check(b.hud is True, "the second studio gets the HUD")
check(a.hud is False, "the previous owner released the HUD on the message")
check(record["pid"] == 2, "one record, one holder: it now points at the second studio")

check(claim(c, record, alive, windows) == 2, "the third studio asks the second one")
check(c.hud is True and b.hud is False, "the third studio wins the same way")
check(record["pid"] == 3, "the record follows the last claimant")

check(claim(c, record, alive, windows) == 0, "re-claiming costs no message")
check(c.hud is True and record["pid"] == 3, "the owner keeps its record")

# A dead owner is not asked; the dead record is simply replaced.
c.hud = False
windows.discard(c.hwnd)
alive.pop(3)
check(is_live(record, alive, windows) is False, "a dead window invalidates the record")
check(claim(a, record, alive, windows) == 0, "nobody is asked when the owner is dead")
check(a.hud is True and record["pid"] == 1, "the dead record was overwritten in place")

# A live foreign record is never deleted by a non-owner.
record.clear()
record.update(pid=2, hwnd=b.hwnd, ticks=b.ticks)
windows.add(b.hwnd)
check(clear(record, self_pid=1, self_hwnd=a.hwnd, alive=alive, windows=windows) is False,
      "a live foreign record survives")
check(record.get("pid") == 2, "the live foreign record is intact")
# ... but a dead one may be dropped by any studio.
record.clear()
record.update(pid=2, hwnd=b.hwnd, ticks=b.ticks)
windows.discard(b.hwnd)
check(clear(record, self_pid=1, self_hwnd=a.hwnd, alive=alive, windows=windows) is True,
      "a dead record may be removed by any studio")
check(not record, "the dead record is gone")
a.release(record)
check(not record, "releasing with no HUD on leaves nothing behind")


# --- 2. Source: the channel is window messages, not files -----------------
check('private const string ReleaseMessageName = "GlassUIStudio.HudRelease";' in CHANNEL,
      "the release message must have a shared name")
check("NativeMethods.RegisterWindowMessageW(ReleaseMessageName)" in CHANNEL,
      "the message id must come from RegisterWindowMessageW")
check("NativeMethods.SendMessageTimeoutW(" in CHANNEL,
      "the owner must be asked synchronously with a timeout")
check("NativeMethods.SMTO_ABORTIFHUNG" in CHANNEL,
      "a hung owner must not stall the claimant")
check("NativeMethods.PostMessageW(hwnd, ReleaseMessage, requester, IntPtr.Zero)" in CHANNEL,
      "an owner that did not answer must get a queued message")
check("NativeMethods.GetWindowThreadProcessId(hwnd, out var windowPid)" in CHANNEL,
      "the window must be checked against the recorded pid")
check("process.StartTime.ToUniversalTime().Ticks == owner.StartTicks" in CHANNEL,
      "the record must be validated against pid reuse")
check("StudioRegistry.HudOwnerValue" in CHANNEL and "HudOwnerValue" in SETTINGS,
      "the owner record must live in the studio registry key")
check("if (!ours && IsLive(owner))" in CHANNEL,
      "a live foreign record must never be cleared")
check("hud-owner.json" not in CHANNEL and "hud-owner.json" not in WINDOW,
      "the channel must not use a file card")
check("Newtonsoft" not in CHANNEL, "no extra dependencies")

check("public static extern bool SetWindowSubclass(" in NATIVE and
      "public static extern IntPtr DefSubclassProc(" in NATIVE,
      "the main window must be subclassed to receive the message")
check("NativeMethods.SetWindowSubclass(" in WINDOW and
      "NativeMethods.DefSubclassProc(hwnd, msg, wParam, lParam)" in WINDOW,
      "the channel must install the subclass and forward other messages")
check("s_releaseMessage" in CHANNEL, "the message id is resolved once")
check("msg == StudioHudChannel.ReleaseMessage" in WINDOW,
      "the subclass proc must handle the release message")
check("private void OnHudReleaseRequested(int requesterPid)" in WINDOW,
      "the owner side must react to the release message")
release_body = WINDOW.split("private void OnHudReleaseRequested(int requesterPid)")[1]
check("StudioHudChannel.ClearOwner(_studioHwnd);" in release_body,
      "releasing must clear the owner record")
check("SetHudEnabled(false);" in release_body,
      "releasing must turn the HUD off")
check("SetHudToggleChecked(false);" in release_body,
      "releasing must drop the toggle")
check("StudioHudChannel.Claim(_studioHwnd, out var previousPid);" in WINDOW,
      "claiming must go through the channel")
check("public static bool Claim(IntPtr hwnd, out int previousPid)" in CHANNEL,
      "the claim flow must live in the channel")
check("RequestRelease(owner);" in CHANNEL.split("public static bool Claim")[1],
      "a live owner must be asked before the record is overwritten")
check("DeleteRecord();" in CHANNEL.split("public static bool Claim")[1],
      "a dead owner record must be dropped in place")
check("DispatcherTimer" not in WINDOW and "_hudSettleTimer" not in WINDOW,
      "the channel must not poll or wait after a claim")
check("previousPid" in WINDOW, "the status line must report a takeover")
check("InstallHudChannel();" in MAIN_CS and "CloseHudChannel();" in MAIN_CS,
      "the channel must be installed and closed with the window")
check("RefreshHudOwnerRecord();" in PROJECT_MODE,
      "the record must be re-published on project open/close")
check("HudToggle_Checked" not in MAIN_PROBE,
      "the old non-exclusive toggle handler must stay gone")


# --- 3. Localization and docs ---------------------------------------------
for language in ("en-US", "ru-RU"):
    resw = read(f"GlassUIStudio/Strings/{language}/Resources.resw")
    for key in ("Hud_TakenOverFormat", "Hud_TakenOverUnknown", "Hud_TookOverFormat"):
        check(f'name="{key}"' in resw, f"{language} is missing {key}")

check("release message" in DOCS, "the release message must be documented")
check("RegisterHotKey" in DOCS, "the docs must say how the hotkey relates to the HUD")

print(f"studio_hud_channel_mock: {checks} checks passed")
