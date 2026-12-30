#!/usr/bin/env python3
"""Portable checks for the cross-instance HUD ownership rule.

Windows is not available in the portable environment, so the small model below
mirrors the rule, and source checks keep the production paths in place.

Rule under test: the HUD belongs to the user, not to a process. Whoever switches
it on last owns it; every other studio that has the HUD on turns it off on its
next ownership check. There is no queue, no refusal and no timeout.
"""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


ARBITER = read("GlassUIStudio/Services/Project/StudioArbiter.cs")
OWNERSHIP = read("GlassUIStudio/MainWindow.HudOwnership.cs")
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
class OwnerCard:
    """Mirror of the single owner card: last writer wins."""

    def __init__(self) -> None:
        self.card: str | None = None

    def publish(self, who: str) -> None:
        self.card = who

    def release(self, who: str) -> None:
        if self.card == who:
            self.card = None

    def owner(self, alive: set[str]) -> str | None:
        if self.card is None or self.card not in alive:
            return None
        return self.card


ALIVE = {"A", "B", "C"}
card = OwnerCard()

card.publish("A")
check(card.owner(ALIVE) == "A", "the first studio owns the HUD")
card.publish("B")
check(card.owner(ALIVE) == "B", "the last studio to switch it on owns the HUD")
check(card.card == "B", "the previous owner no longer holds the card")
card.publish("C")
check(card.owner(ALIVE) == "C", "the third claimant wins the same way")

# A studio that is not the card owner must turn its own HUD off.
def hud_after_check(who: str, owner: str | None) -> bool:
    return owner is None or owner == who


check(hud_after_check("A", card.owner(ALIVE)) is False,
      "an older owner turns its own HUD off")
check(hud_after_check("C", card.owner(ALIVE)) is True,
      "the current owner keeps its HUD on")

# Releasing only touches the own card.
card.release("A")
check(card.owner(ALIVE) == "C", "a non-owner release leaves the card alone")
card.release("C")
check(card.owner(ALIVE) is None, "the owner releases the card")

# A dead owner is not an owner: nobody has to wait for it.
card.publish("A")
check(card.owner({"B", "C"}) is None, "a dead owner stops being the owner")
check(hud_after_check("B", card.owner({"B", "C"})) is True,
      "another studio can take the HUD without waiting")


# --- 2. Source: arbiter stays simple --------------------------------------
check('private const string OwnerCardName = "hud-owner.json";' in ARBITER,
      "the arbiter must keep a single owner card")
check("public static void PublishHudOwner(string projectPath, IntPtr mainWindow)" in ARBITER,
      "publishing ownership is part of the channel")
check("File.Move(temp, HudOwnerCardPath, overwrite: true);" in ARBITER,
      "the card must be written whole (temp+move): last writer wins")
check("public static void ReleaseHudOwner()" in ARBITER,
      "releasing ownership is part of the channel")
check("owner.Pid != Environment.ProcessId" in ARBITER,
      "releasing must never delete a foreign owner card")
check("process.StartTime.ToUniversalTime().Ticks == info.OwnerStartTicks" in ARBITER,
      "the owner card must be validated against pid reuse")
for absent in ("Mutex", "StandDown", "AbandonedMutexException",
               "RegisterWaitForSingleObject", "ClaimTimeout", "occupied"):
    check(absent not in ARBITER, f"the arbiter must not keep the old {absent} machinery")


# --- 3. Source: UI wiring --------------------------------------------------
check("private void HudToggle_Checked(object sender, RoutedEventArgs e) => ClaimHudOwnership();"
      in OWNERSHIP,
      "the toggle must claim ownership")
check("StudioArbiter.PublishHudOwner(_projectFilePath ?? \"\", _studioHwnd);" in OWNERSHIP,
      "claiming must write the owner card")
check("_hudOwnershipTimer.Start();" in OWNERSHIP,
      "ownership must be re-checked while the HUD is on")
check("private const int HudOwnershipCheckMs = 300;" in OWNERSHIP,
      "the ownership check interval must stay short")
check("if (owner.Pid == Environment.ProcessId)" in OWNERSHIP and
      "SetHudEnabled(false);" in OWNERSHIP,
      "a studio that lost ownership must turn its own HUD off")
check("SetHudToggleChecked(false);" in OWNERSHIP,
      "the toggle must follow the lost ownership")
check("Hud_TakenOverFormat" in OWNERSHIP, "a yielded HUD must be reported")
check("if (!StudioArbiter.TryReadHudOwner(out var owner) || owner is null)" in OWNERSHIP,
      "a missing card must be re-published, not treated as a takeover")
check("_hudOwnershipTimer?.Stop();" in OWNERSHIP.split("private void ReleaseHudOwnership()")[1],
      "turning the HUD off must stop the ownership checks")
check("StudioArbiter.ReleaseHudOwner();" in MAIN_CS,
      "closing the studio must release its owner card")
check("RefreshHudOwnerCard();" in PROJECT_MODE,
      "the owner card must follow project open/close")
check("HudToggle_Checked" not in MAIN_PROBE,
      "the old non-exclusive toggle handler must stay gone")


# --- 4. Localization and docs ---------------------------------------------
for language in ("en-US", "ru-RU"):
    resw = read(f"GlassUIStudio/Strings/{language}/Resources.resw")
    check('name="Hud_TakenOverFormat"' in resw, f"{language} is missing Hud_TakenOverFormat")
    for absent in ("Hud_OccupiedFormat", "Hud_OccupiedUnknown", "Hud_TakenOverUnknown"):
        check(f'name="{absent}"' not in resw,
              f"{language} still carries the removed refusal string {absent}")

check("last" in DOCS and "owner" in DOCS, "the last-writer rule must be documented")
check("RegisterHotKey" in DOCS, "the docs must say how the hotkey relates to the HUD")

print(f"studio_hud_ownership_mock: {checks} checks passed")
