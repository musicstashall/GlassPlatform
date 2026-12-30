#!/usr/bin/env python3
"""Portable checks for the cross-instance HUD channel.

Windows is not available in the portable environment, so the small model below
mirrors the interaction, and source checks keep the production paths in place.

The channel: the current owner publishes its address (pid, hwnd, process start
time) into the studio registry key. A studio that switches the HUD on reads that
address, verifies that the pid and the window still exist, sends a registered
window message to that window, and the owner releases the HUD. There is no file
card and no polling; the only delayed step is a single short settle check that
resolves two simultaneous claims.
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
    if alive.get(pid) != record.get("ticks"):
        return False
    return True


def claim(who: Studio, record: dict, alive: dict[int, int], windows: set[int]) -> str:
    """Mirror of the claim flow in MainWindow.HudChannel."""
    previous_pid = record.get("pid")
    if record and is_live(record, alive, windows) and previous_pid != who.pid:
        # Send the release message to the owner's window.
        owner = next((studio for studio in (a, b, c) if studio.pid == previous_pid), None)
        if owner is not None:
            owner.release(record)
    record.clear()
    record.update(pid=who.pid, hwnd=1000 + who.pid, ticks=who.ticks)
    windows.add(1000 + who.pid)
    who.hud = True
    return "claimed"


record: dict = {}
alive = {1: 101, 2: 102, 3: 103}
windows: set[int] = set()
a, b, c = Studio(1, "A"), Studio(2, "B"), Studio(3, "C")

claim(a, record, alive, windows)
check(record["pid"] == 1 and a.hud, "the first studio takes the HUD")

claim(b, record, alive, windows)
check(b.hud is True, "the second studio gets the HUD")
check(a.hud is False, "the previous owner released the HUD on the message")
check(record["pid"] == 2, "the record now points at the second studio")

claim(c, record, alive, windows)
check(c.hud is True and b.hud is False, "the third studio wins the same way")
check(record["pid"] == 3, "the record follows the last claimant")

# A dead owner is not asked and does not block anything.
windows.discard(1000 + 3)
check(is_live(record, alive, windows) is False, "a dead window invalidates the record")
c.hud = False
claim(a, record, alive, windows)
check(a.hud is True and record["pid"] == 1,
      "a stale record is simply overwritten")

# Only the owner clears the record; a loser never deletes a foreign record.
record.clear()
record.update(pid=2, hwnd=1002, ticks=102)
a.release(record)
check(record["pid"] == 2, "a non-owner release leaves the record alone")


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
check("owner.Pid != Environment.ProcessId" in CHANNEL,
      "a studio must never clear a foreign owner record")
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
check("StudioHudChannel.RequestRelease(previous);" in WINDOW,
      "claiming must ask the current owner first")
check("StudioHudChannel.PublishOwner(_studioHwnd);" in WINDOW,
      "claiming must publish the new owner")
check("private const int HudSettleCheckMs = 300;" in WINDOW,
      "two simultaneous claims need one short settle check")
check("_hudSettleTimer.Stop();" in WINDOW,
      "the settle check must stay a single shot, not polling")
check("InstallHudChannel();" in MAIN_CS and "CloseHudChannel();" in MAIN_CS,
      "the channel must be installed and closed with the window")
check("RefreshHudOwnerRecord();" in PROJECT_MODE,
      "the record must be re-published on project open/close")
check("HudToggle_Checked" not in MAIN_PROBE,
      "the old non-exclusive toggle handler must stay gone")


# --- 3. Localization and docs ---------------------------------------------
for language in ("en-US", "ru-RU"):
    resw = read(f"GlassUIStudio/Strings/{language}/Resources.resw")
    for key in ("Hud_TakenOverFormat", "Hud_TakenOverUnknown"):
        check(f'name="{key}"' in resw, f"{language} is missing {key}")

check("release message" in DOCS, "the release message must be documented")
check("RegisterHotKey" in DOCS, "the docs must say how the hotkey relates to the HUD")

print(f"studio_hud_channel_mock: {checks} checks passed")
