#!/usr/bin/env python3
"""Portable checks for the workspace sweep of dead studio instances (stage 8).

Windows is not available in the portable environment, so the pid/lock rules are
mirrored in the model below and the source checks keep the production paths in
place.

Contract:
- a root under %TEMP%\\GlassPlatform\\GlassUIStudio belongs to one studio process
  and is named by its pid (optionally `pid_tick`);
- the sweep removes a root only when its owner is dead: no such process, or the
  pid was reused by the OS (the process start time no longer matches the value in
  `session.lock`);
- a live process keeps its root even when the lock cannot be read (a starting
  instance may not have taken it yet);
- a directory of an unknown shape is left alone and reported;
- every decision is logged: removed, kept, failed, and a summary line.
"""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


WORKSPACE = read("GlassUIStudio/Services/Project/ProjectWorkspace.cs")
DOCS = read("GlassUIStudio/docs/StudioUi.md")

checks = 0


def check(condition: bool, message: str) -> None:
    global checks
    assert condition, message
    checks += 1


# --- 1. Sweep model --------------------------------------------------------
class Root:
    def __init__(self, name: str, lock_ticks: str | None) -> None:
        self.name = name
        self.lock_ticks = lock_ticks


def is_live_owner(pid: int, lock_ticks: str | None, alive: dict[int, str]) -> bool:
    """Mirror of ProjectWorkspace.IsLiveOwner."""
    if pid not in alive:
        return False
    if lock_ticks is None:
        return True          # owner is alive, the lock is simply unreadable yet
    return alive[pid] == lock_ticks


def sweep(roots: list[Root], alive: dict[int, str], undeletable: set[str] | None = None):
    undeletable = undeletable or set()
    report = {"scanned": 0, "removed": 0, "kept": 0, "failed": 0}
    log: list[str] = []
    for root in roots:
        report["scanned"] += 1
        pid_text = root.name.split("_")[0]
        if not pid_text.isdigit() or int(pid_text) <= 0:
            report["kept"] += 1
            log.append(f"skipped foreign directory {root.name}")
            continue
        if is_live_owner(int(pid_text), root.lock_ticks, alive):
            report["kept"] += 1
            continue
        if root.name in undeletable:
            report["failed"] += 1
            log.append(f"could not remove orphan pid={pid_text} dir={root.name}")
            continue
        report["removed"] += 1
        log.append(f"removed orphan pid={pid_text} dir={root.name}")
    return report, log


alive = {4242: "1000", 777: "2000"}
roots = [
    Root("4242", "1000"),          # live, lock matches
    Root("777", "2000"),           # live, lock matches
    Root("999", "3000"),           # dead process
    Root("4242_55", "1000"),       # same live pid, fallback name
    Root("4242_999", "123"),       # pid reused by the OS: another start time
    Root("888", None),             # dead process, no lock at all
    Root("scratch-folder", None),  # not our naming scheme
]
report, log = sweep(roots, alive)

check(report["scanned"] == len(roots), "every directory is scanned")
check(report["removed"] == 3, "only the dead roots are removed")
check(report["kept"] == 4, "live roots and foreign directories are kept")
check(report["failed"] == 0, "nothing failed here")
check(report["scanned"] == report["removed"] + report["kept"] + report["failed"],
      "the report adds up")
check(any("999" in line and "removed" in line for line in log), "the dead pid is reported")
check(any("4242_999" in line and "removed" in line for line in log),
      "a reused pid is treated as an orphan")
check(any("4242_55" in line for line in log) is False, "a live pid is never reported as removed")
check(any("scratch-folder" in line and "skipped" in line for line in log),
      "a foreign directory is reported as skipped")

# A live owner whose lock is missing stays untouched: a starting instance has not
# taken the lock yet.
alive[555] = "4000"
report, log = sweep([Root("555", None)], alive)
check(report["kept"] == 1 and report["removed"] == 0, "an unreadable lock of a live pid keeps the root")

# A root that cannot be deleted is counted and does not stop the sweep.
report, log = sweep([Root("111", "1"), Root("222", "2")], alive, undeletable={"111"})
check(report["failed"] == 1, "the undeletable root is counted as failed")
check(report["removed"] == 1, "the sweep continues with the next root")
check(report["scanned"] == 2, "both roots were scanned")


# --- 2. Source checks ------------------------------------------------------
check("public readonly record struct SweepReport(int Scanned, int Removed, int Kept, int Failed);" in WORKSPACE,
      "the sweep must report what it did")
check("public static SweepReport SweepOrphans()" in WORKSPACE, "the sweep must return the report")
check('StudioLog.Info($"workspace sweep: removed orphan pid={pid} dir={name}");' in WORKSPACE,
      "a removed orphan must be logged")
check('StudioLog.Warn($"workspace sweep: could not remove orphan pid={pid} dir={name}");' in WORKSPACE,
      "a failed removal must be logged")
check('StudioLog.Warn("workspace sweep: skipped foreign directory " + name);' in WORKSPACE,
      "a foreign directory must be logged")
check("workspace sweep: removed={sweep.Removed} kept={sweep.Kept}" in WORKSPACE,
      "a summary must be logged")
check("if (IsLiveOwner(pid, dir))" in WORKSPACE, "a live owner is never touched")
check("Directory.Delete(BaseRoot" not in WORKSPACE, "the shared base root is never deleted")
check("var sweep = SweepOrphans();" in WORKSPACE, "the workspace takes the report at startup")
check("StudioLog" in WORKSPACE, "the sweep must write to the studio log")

for key in ("removed orphan", "could not remove orphan", "skipped foreign directory"):
    check(key in WORKSPACE, f"missing log line: {key}")

check("sweep" in DOCS.lower(), "the sweep must be documented")

print(f"studio_workspace_sweep_mock: {checks} checks passed")
