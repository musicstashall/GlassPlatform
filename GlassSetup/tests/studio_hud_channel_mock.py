#!/usr/bin/env python3
"""Portable checks for the cross-instance HUD channel.

Windows is not available in the portable environment, so the small model below
mirrors the interaction, and source checks keep the production paths in place.

What matters is not the record but the hooks: a studio owns the HUD while its
WH_MOUSE_LL / WH_KEYBOARD_LL hooks are installed, and Windows calls the hooks of
every process. One owner record therefore has to mean one hook holder.

The HUD switch is the only permit for input capture: while it is off the studio
installs no hooks of either kind and does not register the global hotkey; while it
is on it owns the HUD, the hotkey and the hooks, and turning it off ends a running
capture.

The channel: the owner publishes its address (pid, hwnd, process start time) into
the studio registry key. A studio that switches the HUD on reads that address,
checks that the pid and the window still exist, sends a registered window message
to that window with a synchronous SendMessage. The call returns only after the
owner has cancelled its capture session (that is what unhooks it), hidden the HUD,
cleared the record and answered whether the hooks are gone, so there is no
timeout, no queue and no half-released state. Only a confirmed release transfers
ownership; an owner that answers "not released" (or is blocked by UIPI) keeps the
record, and the claimant keeps its HUD off. A record whose process and window are gone holds no hooks, so
any studio may drop it and write itself in place.
"""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


CHANNEL = read("GlassUIStudio/Services/Project/StudioHudChannel.cs")
WINDOW = read("GlassUIStudio/MainWindow.HudChannel.cs")
PROBE = read("GlassUIStudio/Services/ProbeService.cs")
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
        self.hooks = False       # WH_MOUSE_LL / WH_KEYBOARD_LL installed
        self.can_release = True  # its overlay thread can cancel the session
        self.hotkey = False      # RegisterHotKey succeeded for this process
        self.ticks = 100 + pid

    @property
    def hwnd(self) -> int:
        return 1000 + self.pid

    def set_hud(self, enabled: bool) -> None:
        """Owner side of the switch: HUD off ends the capture and drops the key."""
        self.hud = enabled
        self.hotkey = enabled
        if not enabled:
            self.hooks = False

    def block_moves(self) -> bool:
        """The trace-time move block is a mouse hook, so it needs the HUD as well."""
        if not self.hud:
            return False
        self.hooks = True
        return True

    def start_capture(self) -> bool:
        """Aim without ownership must stay impossible."""
        if not self.hud:
            return False
        self.hooks = True
        return True

    def release(self, record: dict) -> int:
        """Owner side of the release message: reply 1 only if the hooks are gone."""
        if not self.can_release:
            return 0
        self.set_hud(False)         # cancel session == UninstallHooks, key released
        self.hooks = False
        if record.get("pid") == self.pid:
            record.clear()
        return 1


def is_live(record: dict, alive: dict[int, int], windows: set[int]) -> bool:
    """Mirror of StudioHudChannel.IsLive: pid, start time and window."""
    pid = record.get("pid")
    if pid is None or record.get("hwnd") not in windows:
        return False
    return alive.get(pid) == record.get("ticks")


def claim(who: Studio, record: dict, alive: dict[int, int], windows: set[int]) -> tuple[bool, int]:
    """Mirror of StudioHudChannel.Claim: (acquired, holder pid)."""
    previous = 0
    if record:
        if record.get("pid") == who.pid and record.get("hwnd") == who.hwnd:
            return True, 0
        if is_live(record, alive, windows):
            holder = studios[record["pid"]]
            if holder.release(record) != 1:
                # No confirmation: the holder still has its hooks.
                return False, holder.pid
            previous = holder.pid
        else:
            # No process and no window -> no hooks behind the record.
            record.clear()
    record.update(pid=who.pid, hwnd=who.hwnd, ticks=who.ticks)
    windows.add(who.hwnd)
    who.hud = True
    who.hooks = False   # hooks appear with the capture session, not with the toggle
    return True, previous


record: dict = {}
alive = {1: 101, 2: 102, 3: 103}
windows: set[int] = set()
a, b, c = Studio(1, "A"), Studio(2, "B"), Studio(3, "C")
studios = {studio.pid: studio for studio in (a, b, c)}

acquired, holder = claim(a, record, alive, windows)
check(acquired and holder == 0, "the first studio takes the HUD itself")
check(a.hud and record["pid"] == 1, "the record points at the first studio")

# The HUD off means no ownership: no capture, no hotkey, no hooks.
check(a.start_capture() is True, "the owner may aim")
check(a.hooks is True, "aiming installs the hooks")
a.set_hud(False)
check(a.hooks is False, "turning the HUD off unhooks the input")
check(a.hotkey is False, "turning the HUD off drops the global key")
check(a.start_capture() is False, "a studio without the HUD cannot aim")
check(a.hooks is False, "and installs no hooks at all")
check(a.block_moves() is False, "the trace-time move block needs the HUD too")
check(a.hooks is False, "so it installs no mouse hook either")
a.set_hud(True)
claim(a, record, alive, windows)
check(a.hotkey is True, "the switch registers the global key")

# The first studio is aiming again: its hooks are live.
a.start_capture()
check(a.hooks is True, "aiming installs the hooks")

acquired, holder = claim(b, record, alive, windows)
check(acquired and holder == 1, "the second studio asks the first one")
check(a.hooks is False, "the previous holder released its hooks before the handover")
check(b.hud is True and a.hud is False, "exactly one studio has the HUD")
check(a.hotkey is False, "the previous holder lost the global key with the HUD")
check(a.start_capture() is False, "and cannot start a capture of its own")
check(record["pid"] == 2, "one record, one holder: it now points at the second studio")

# The holder answers that it could not release: no handover.
b.start_capture()
b.can_release = False
acquired, holder = claim(c, record, alive, windows)
check(acquired is False, "a holder that did not release its hooks blocks the claim")
check(c.hud is False, "the claimant keeps its own HUD off")
check(b.hooks is True, "the refusing holder still holds the hooks")
check(record["pid"] == 2, "the record still belongs to that holder")
check(is_live(record, alive, windows), "the holder is still alive and recorded")

# Next time it releases, the same claim succeeds and the hooks go first.
b.can_release = True
acquired, holder = claim(c, record, alive, windows)
check(acquired and holder == 2, "the retry takes over once the holder released")
check(b.hooks is False and b.hud is False, "the old holder has nothing left running")
check(record["pid"] == 3 and c.hud is True, "the record follows the confirmed handover")

# A record without a process and a window holds no hooks: anyone may replace it.
c.hud = False
windows.discard(c.hwnd)
alive.pop(3)
check(is_live(record, alive, windows) is False, "a dead window invalidates the record")
acquired, holder = claim(a, record, alive, windows)
check(acquired and holder == 0, "nobody is asked when the record is dead")
check(a.hud is True and record["pid"] == 1, "the dead record was overwritten in place")


# --- 2. Source: hooks are the contract ------------------------------------
check("public bool HooksInstalled => _mouseHook != IntPtr.Zero || _keyboardHook != IntPtr.Zero;" in PROBE,
      "the probe must expose whether the hooks are installed")
advance_body = PROBE.split("private void AdvanceState()")[1].split("private void Arm()")[0]
check("if (!_hudEnabled)" in advance_body,
      "a capture must not start while the HUD is off")
arm_body = PROBE.split("private void Arm()")[1].split("// Aim -> Interact")[0]
check("if (!_hudEnabled)" in arm_body,
      "arming must also refuse without the HUD")
hud_body = PROBE.split("private void HandleSetHud(bool enabled)")[1].split("private void CancelSession()")[0]
check("CancelSession();" in hud_body and "RestoreProbeCursor();" in hud_body,
      "turning the HUD off must end the capture and restore the cursor")
check("ApplyHotkeyRegistration();" in hud_body,
      "the hotkey must follow the HUD switch")
hotkey_body = PROBE.split("private void ApplyHotkeyRegistration()")[1].split("public void CancelProbe()")[0]
check("var shouldRegister = _hudEnabled && _hotkeyVk != 0;" in hotkey_body,
      "the hotkey may be registered only by the HUD owner")
check("_hotkeyRegistered = _hotkeyVk != 0 && NativeMethods.RegisterHotKey(" not in PROBE,
      "no other path may register the hotkey without the HUD")
mouse_install_body = PROBE.split("private void InstallMouseHook()")[1].split("private void InstallHooks()")[0]
check("if (!_hudEnabled)" in mouse_install_body,
      "the single mouse-hook install point must refuse without the HUD")
hooks_body = PROBE.split("private void InstallHooks()")[1].split("private void ReinstallHooks()")[0]
check("if (!_hudEnabled)" in hooks_body,
      "the keyboard hook must refuse without the HUD")
check("_blockHookInstalled = _mouseHook != IntPtr.Zero;" in PROBE,
      "the move block must record the real hook state")
check("public bool ReleaseForHandover()" in PROBE,
      "the owner needs an explicit hook-release path")
release_body = PROBE.split("public bool ReleaseForHandover()")[1].split("private static void SendOverlay")[0]
check("SendOverlay(hidden, WM_PROBE_CANCEL);" in release_body,
      "releasing must cancel the capture session (that is what unhooks)")
check("SendOverlay(hidden, WM_PROBE_SET_HUD);" in release_body,
      "releasing must hide the HUD")
check("var released = !HooksInstalled;" in release_body,
      "releasing must verify that the hooks are gone, not assume it")
check("NativeMethods.SendMessageW(hidden, msg, wParam, IntPtr.Zero);" in PROBE,
      "the overlay must be asked synchronously so the answer means something")

owner_body = WINDOW.split("private IntPtr OnHudReleaseRequested(int requesterPid)")[1]
check("_probe?.ReleaseForHandover() ?? true" in owner_body,
      "the owner must release the hooks before answering")
check("return new IntPtr(1);" in owner_body,
      "the owner must confirm the release")
check("return IntPtr.Zero;" in owner_body,
      "the owner must not confirm a release it could not perform")
check("StudioHudChannel.ClearOwner(_studioHwnd);" in owner_body.split("return new IntPtr(1);")[0],
      "the record is cleared only on a confirmed release")

# A studio whose HUD was off has nothing to report: "HUD turned off: another
# studio switched it on" would describe a switch that never happened here.
before_had_hud = owner_body.split("if (hadHud)")[0]
after_clear = owner_body.split("StudioHudChannel.ClearOwner(_studioHwnd);")[-1]
check("Hud_TakenOverFormat" not in before_had_hud and "Hud_TakenOverFormat" not in after_clear,
      "the takeover line belongs only to a studio that actually had the HUD on")
check('F("Hud_TakenOverFormat", requesterPid)' in owner_body.split("if (hadHud)")[1],
      "the studio that had the HUD on reports the takeover")
check("return new HudClaim(true, 0, HudReleaseOutcome.NoOwner, false);" in CHANNEL,
      "a studio that already owns the record must not report a takeover of itself")
unchecked_body = WINDOW.split("private void HudToggle_Unchecked")[1].split("private void ClaimHudOwnership")[0]
check("StatusText.Text = ReadyStatusText();" in unchecked_body,
      "switching the HUD off asks for it in the ready line, not a foreign owner")
claim_body = WINDOW.split("private void ClaimHudOwnership()")[1]
check('F("Hud_TookOverFormat", claim.HeldByPid)' in claim_body and
      ": ReadyStatusText();" in claim_body,
      "switching the HUD on reports either the ready line or the takeover")
# The footer must follow the switch even if the overlay fails: the line is
# written before the capture is enabled, and the call is guarded.
check(claim_body.index("StatusText.Text = claim.HeldByPid > 0") < claim_body.index("SetHudEnabled(true)"),
      "the ready line must be updated before the HUD is enabled")
check("catch (Exception ex)\n        {\n            StudioLog.Warn(\"hud toggle on failed: \"" in claim_body,
      "a failing overlay must not leave the stale hint or kill the handler")
check(unchecked_body.index("StatusText.Text = ReadyStatusText();") < unchecked_body.index("SetHudEnabled(false)"),
      "the ready line must be updated before the HUD is disabled")

check("public readonly record struct HudClaim(" in CHANNEL,
      "the claim must report whether it acquired the HUD")
check("public enum HudReleaseOutcome" in CHANNEL, "the release must report its outcome")
check("if (released != HudReleaseOutcome.Released)" in CHANNEL,
      "a claim must be refused without a confirmed release")
check("var reply = NativeMethods.SendMessageW(hwnd, ReleaseMessage, requester, IntPtr.Zero);" in CHANNEL,
      "the release must be a synchronous SendMessage")
check("if (reply != IntPtr.Zero)" in CHANNEL,
      "the reply must decide whether the hooks are gone")
check("SendMessageTimeoutW" not in CHANNEL and "PostMessageW" not in CHANNEL,
      "a release must not fall back to a timeout or to a queued message")
check("HudReleaseOutcome.Pending" not in CHANNEL and "HudReleaseOutcome.Blocked" not in CHANNEL,
      "there is no half-released state: released or not")
check("if (!PublishOwner(hwnd))" in CHANNEL,
      "the HUD must not be enabled without an owner record")
check("public static bool PublishOwner(IntPtr hwnd)" in CHANNEL,
      "the record write must report failure")
check("public static extern IntPtr SendMessageW(" in NATIVE,
      "the synchronous send must be declared")
check("if (!ours && IsLive(owner))" in CHANNEL,
      "a live foreign record must never be cleared")
check("hud-owner.json" not in CHANNEL and "hud-owner.json" not in WINDOW,
      "the channel must not use a file card")
check("DispatcherTimer" not in WINDOW and "Timer" not in WINDOW,
      "the channel must not poll or wait on a timer")
check("StudioRegistry.HudOwnerValue" in CHANNEL and "HudOwnerValue" in SETTINGS,
      "the owner record must live in the studio registry key")

check("private static IntPtr OnHudChannelMessage(" in WINDOW and
      "NativeMethods.SetWindowSubclass(" in WINDOW,
      "the main window must be subclassed to receive the message")
check("NativeMethods.RegisterWindowMessageW(ReleaseMessageName)" in CHANNEL,
      "the message id must come from RegisterWindowMessageW")
check("SMTO_ABORTIFHUNG" not in CHANNEL,
      "the release must not be a SendMessageTimeout")
check("NativeMethods.GetWindowThreadProcessId(hwnd, out var windowPid)" in CHANNEL,
      "the window must be checked against the recorded pid")
check("InstallHudChannel();" in MAIN_CS and "CloseHudChannel();" in MAIN_CS,
      "the channel must be installed and closed with the window")
check("SetProbeHotkeyRegistered(_probe.HotkeyRegistered, hudOn)" in MAIN_CS,
      "the settings hint must know whether the HUD is on")

# The first line of the footer is the ready hint. Without the HUD the global key
# does nothing and no hooks are installed, so the hint asks for the HUD instead
# of offering the chord as ready to press - and it never mentions another studio.
check("private string ReadyStatusText() =>" in MAIN_CS and
      'F("Status_ReadyHudOffFormat", ProbeHotkeyText())' in MAIN_CS,
      "the ready line must ask for the HUD first when it is off")
check('HudToggle?.IsChecked == true' in MAIN_CS,
      "the ready line must follow the HUD switch")
check("StatusText.Text = ReadyStatusText();" in MAIN_PROBE,
      "the footer must use the HUD-aware ready line")
check("другой студи" not in read("GlassUIStudio/Strings/ru-RU/Resources.resw").split("Status_ReadyHudOffFormat")[1].split("</data>")[0],
      "the ready line must not blame another studio for the HUD being off")
check("RefreshHudOwnerRecord" not in PROJECT_MODE,
      "opening a project must not overwrite a foreign owner record")
check("HudToggle_Checked" not in MAIN_PROBE,
      "the old non-exclusive toggle handler must stay gone")
check("public static extern bool SetWindowSubclass(" in NATIVE and
      "public static extern IntPtr DefSubclassProc(" in NATIVE,
      "the subclass P/Invokes must exist")


# --- 3. Localization and docs ---------------------------------------------
for language in ("en-US", "ru-RU"):
    resw = read(f"GlassUIStudio/Strings/{language}/Resources.resw")
    for key in ("Hud_TakenOverFormat", "Hud_TakenOverUnknown", "Hud_TookOverFormat",
                "Hud_HeldByFormat", "Hud_ReleaseFailed", "Hud_OwnerNotSaved",
                "Status_ReadyHudOffFormat", "Settings_HotkeyHudHint"):
        check(f'name="{key}"' in resw, f"{language} is missing {key}")

check("release message" in DOCS, "the release message must be documented")
check("hooks" in DOCS, "the docs must say that the hooks are what is being handed over")
check("RegisterHotKey" in DOCS, "the docs must say how the hotkey relates to the HUD")
check("installs no hooks" in DOCS, "the docs must say that the HUD off means no hooks")

print(f"studio_hud_channel_mock: {checks} checks passed")
