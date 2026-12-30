#!/usr/bin/env python3
"""Portable checks for the cross-instance HUD arbitration channel.

Windows is not available in the portable environment, so a small state machine
below mirrors the ownership rules, and source checks keep the production paths
(named token, stand-down signal, owner card, UI wiring) in place.

Rules under test
----------------
1. Exactly one studio instance may own the HUD; the token is acquired atomically
   and a dead owner leaves an abandoned token that the next claimant takes.
2. A claimant asks the current owner to stand down and retries briefly; the
   owner turns its own HUD off and releases, then the claimant takes over.
3. If the owner does not stand down in time, the claimant keeps its HUD off and
   reports who holds it.
4. Releasing the token clears the owner card, but only the card owned by this
   process.
"""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


ARBITER = read("GlassUIStudio/Services/Project/StudioArbiter.cs")
HUD_LEASE = read("GlassUIStudio/MainWindow.HudLease.cs")
MAIN_PROBE = read("GlassUIStudio/MainWindow.Probe.cs")
MAIN_CS = read("GlassUIStudio/MainWindow.xaml.cs")
PROJECT_MODE = read("GlassUIStudio/MainWindow.ProjectMode.cs")
DOCS = read("GlassUIStudio/docs/StudioUi.md")

checks = 0


def check(condition: bool, message: str) -> None:
    global checks
    assert condition, message
    checks += 1


# --- 1. Ownership model ----------------------------------------------------
class Token:
    """Mirror of the named mutex token plus the stand-down handshake."""

    def __init__(self) -> None:
        self.owner: str | None = None
        self.stand_down_requested = False
        self.cards: dict[str, str] = {}

    def acquire(self, who: str) -> bool:
        if self.owner is None:
            self.owner = who
            self.cards[who] = "self"
            return True
        return False

    def ask_stand_down(self) -> None:
        self.stand_down_requested = True

    def owner_yields(self) -> None:
        """The owner reacts to the request: HUD off, token released."""
        if self.owner is None:
            return
        self.cards.pop(self.owner, None)
        self.owner = None
        self.stand_down_requested = False

    def owner_dies(self) -> None:
        """OS abandons the mutex; the next waiter owns it."""
        self.owner = None
        self.stand_down_requested = False

    def claim(self, who: str, yields: bool) -> str:
        if self.acquire(who):
            return "acquired"
        self.ask_stand_down()
        if yields:
            self.owner_yields()
            return "acquired" if self.acquire(who) else "refused"
        return "refused"


token = Token()
check(token.claim("A", yields=False) == "acquired", "a free token goes to the first claimant")
check(token.owner == "A", "the first claimant owns the token")
check(token.claim("B", yields=True) == "acquired", "a yielding owner hands the token over")
check(token.owner == "B", "ownership moved to the second instance")
check("A" not in token.cards, "the previous owner card is gone after stand-down")
check(token.claim("A", yields=False) == "refused", "a silent owner makes the claim fail")
check(token.owner == "B", "a refused claim does not steal the token")
token.owner_dies()
check(token.claim("A", yields=False) == "acquired",
      "an abandoned token is taken by the next claimant")
check(token.owner == "A", "the abandoned token has a live owner again")


# --- 2. Source: arbiter ----------------------------------------------------
check('private const string HudTokenName = @"Local\\GlassPlatform.GlassUIStudio.Hud";' in ARBITER,
      "the HUD token must be a session-local named mutex")
check("new Mutex(initiallyOwned: false, HudTokenName)" in ARBITER,
      "the token must be a named mutex")
check("catch (AbandonedMutexException)" in ARBITER,
      "an abandoned token (dead owner) must be recoverable")
check("HudStandDownPrefix + Environment.ProcessId" in ARBITER,
      "the stand-down event must be addressed to the owning pid")
check("public static bool AskHudOwnerToStandDown(out StudioSessionInfo? owner)" in ARBITER,
      "asking the owner to stand down must be part of the channel")
check("hud-owner.json" in ARBITER, "the channel must publish an owner card")
check("process.StartTime.ToUniversalTime().Ticks == info.OwnerStartTicks" in ARBITER,
      "the owner card must be validated against pid reuse")
check("owner.Pid != Environment.ProcessId)" in ARBITER,
      "only the owning process may delete the owner card")
check("StudioArbiter.ClearHudOwnerCard();" in ARBITER.split("public void Dispose")[1],
      "releasing the lease must clear the owner card")
check("_mutex.ReleaseMutex();" in ARBITER and "catch (ApplicationException)" in ARBITER,
      "releasing must tolerate a release from another thread")
check("ThreadPool.RegisterWaitForSingleObject(" in ARBITER,
      "the owner must listen for the stand-down signal")


# --- 3. Source: UI wiring --------------------------------------------------
check("StudioArbiter.TryAcquireHud(out var lease)" in HUD_LEASE,
      "the toggle must claim the token")
check("StudioArbiter.AskHudOwnerToStandDown(out _hudBlocker);" in HUD_LEASE,
      "a busy token must trigger a stand-down request")
check("private const int HudClaimTimeoutMs = 1500;" in HUD_LEASE,
      "the claim must not wait forever")
check("RefuseHudClaim();" in HUD_LEASE and "Hud_OccupiedFormat" in HUD_LEASE,
      "a refused claim must be reported")
check("SetHudEnabled(false);" in HUD_LEASE.split("private void OnHudPreemptedOnUi()")[1],
      "a preempted instance must turn its own HUD off")
check("SetHudToggleChecked(false);" in HUD_LEASE,
      "a preempted or refused instance must drop its toggle")
check("DispatcherQueue.TryEnqueue(OnHudPreemptedOnUi)" in HUD_LEASE,
      "preemption must come back to the UI thread (the mutex is thread-affine)")
check("ReleaseHudLease();" in MAIN_CS,
      "closing the studio must release the token immediately")
check("ReleaseHudLease();" in HUD_LEASE.split("HudToggle_Unchecked")[1],
      "turning the toggle off must release the token")
check("RefreshHudOwnerCard();" in PROJECT_MODE,
      "the owner card must follow project open/close")
check("private void HudToggle_Checked(object sender, RoutedEventArgs e) => ClaimHud();" in HUD_LEASE,
      "the toggle handler must claim the token")
check("HudToggle_Checked" not in MAIN_PROBE,
      "the old non-exclusive toggle handler must be gone")


# --- 4. Localization and docs ---------------------------------------------
for language in ("en-US", "ru-RU"):
    resw = read(f"GlassUIStudio/Strings/{language}/Resources.resw")
    for key in ("Hud_OccupiedFormat", "Hud_OccupiedUnknown",
                "Hud_TakenOverFormat", "Hud_TakenOverUnknown"):
        check(f'name="{key}"' in resw, f"{language} is missing {key}")

check("exclusive between studio instances" in DOCS,
      "the HUD exclusivity rule must be documented")
check("Local\\GlassPlatform.GlassUIStudio.Hud" in DOCS,
      "the docs must name the arbitration token")
check("RegisterHotKey" in DOCS,
      "the docs must say how the hotkey relates to the HUD")

print(f"studio_hud_lease_mock: {checks} checks passed")
