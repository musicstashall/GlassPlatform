# AGENTS — GlassProject

Response language: **Russian**.

## Arena cloud branch

Do not create `_backups/` or one-off HTML mockups in Arena: changes are saved in a
separate Git branch. The local backup requirements below apply to local agents. Do
not delete working application HTML resources. **After every approved change, before
user testing, commit and push to the current branch without additional approval; do
not wait for visual acceptance before pushing code. This does not authorize a GitHub
Release or Wiki changes without approval of the text.** Report the commit hash, push
result, and any checks still outstanding. Do not stop and wait for approval unless
you have a specific question.

After analyzing user-uploaded log files, preserve necessary findings and delete the
original log files from the incoming-attachments directory. Do not accumulate
copies in the repository. Images and other attachments are not logs and must not be
automatically deleted by this rule.

## Required preparation before every merge

Before **any** PR merge, without waiting for a user reminder:

**Exception for non-code PRs:** if the entire final diff contains only
documentation, skills, instructions, or other non-code files and does not change
product/build/installation/publishing behavior, then on the user's first request to
merge, perform the merge **without a changelog entry and without asking separately
to approve its omission**. Pre-merge cleanup, checks, and pushing changes remain
required as usual. Judge the entire diff by its content; mixed PRs containing code
are not covered. This exception takes precedence over the changelog gate below.

**Changelog gate:** after user acceptance, when preparing to merge, follow
[glass-changelog](contributing/skills/glass-changelog/SKILL.md): draft the final
Unreleased text, show it to the user, and obtain explicit approval **before writing
to the Wiki and before merging**. Merge approval does not approve the wording. This
step is always required for bug fixes/refactors; if there is no user-facing result
to record, get approval to omit an entry rather than filling the changelog with
internal work.

1. Review the complete branch diff against its base. Remove temporary files,
   one-off scripts, preview mockups, plans, step logs, intermediate reports, and
   other work artifacts created during the task — including ignored files. Do not
   remove user data, working application resources, or permanent tests.
2. Stop temporary previews started by the agent and remove their artifacts. Do not
   start or stop the platform as part of cleanup.
3. Remove temporary/excess diagnostics, debugging workarounds, and experimental
   code. Keep required security checks, error messages, and normal logs.
4. Bring current documentation into line with final behavior. Remove obsolete plans,
   descriptions of intermediate implementations, and agent work history; preserve
   architectural decisions, instructions, and honest testing limitations.
5. Run applicable checks and `git diff --check`; inspect the change set and PR/CI
   status. Never report checks that were not run or did not pass as successful.
6. Commit and push cleanup to the current branch. **Only then** perform a merge
   authorized by the user. Report cleanup, checks, and merge results. Do not modify
   unrelated files or silently bypass merge blocks.

## Reading order

1. [CLAUDE.md](CLAUDE.md) — rules, anti-patterns, workflow (local; path mirror below)
2. [ARCHITECTURE.md](ARCHITECTURE.md) — processes, mutexes/events, InjectMap, peer-DLL linking
3. Module index — project-directory README (see [Modules](#modules))
4. GlassCompat unload:
   [GlassCompat/docs/GlassCompat-unload.md](GlassCompat/docs/GlassCompat-unload.md) —
   **do not break** path=1 vs BlockList

**GlassSettings (detail pages, UI+registry+notice transactions):**
[GlassSettings/docs/GlassSettings-page-pipeline.md](GlassSettings/docs/GlassSettings-page-pipeline.md)
— serial `RunSequenceAsync` pipeline; phase order Animating → RegistryMutation →
Cosmetic → NoticeSync.

## Profile (brief)

| Setting | Value |
|---|---|
| Development priority | 1) GlassCore, 2) WndCompat |
| Frozen areas | `ExplorerCompat/docs/frozen/explorer-xaml/*` — read-only without an explicit request |
| Common tasks | Add/edit `*Hooks.cpp` |
| Plan before coding | Always, except for clearly minor changes |
| Backup | `_backups/<YYYY-MM-DD_HHMM>/` — only if Git is unavailable; do not create when Git is connected (use Git to roll back) |
| Build | x64 Debug from solution root → `Build\x64\Debug\` |

## Modules

| Module | README | Key guides |
|---|---|---|
| GlassCompat | [GlassCompat/README.md](GlassCompat/README.md) | [unload](GlassCompat/docs/GlassCompat-unload.md) |
| GlassCore | [GlassCore/README.md](GlassCore/README.md) | [hooks-and-paint](GlassCore/docs/hooks-and-paint.md) |
| WndCompat | [WndCompat/README.md](WndCompat/README.md) | — |
| ExplorerCompat | [ExplorerCompat/README.md](ExplorerCompat/README.md) | [ExplorerXamlIslands](ExplorerCompat/docs/ExplorerXamlIslands.md) |
| TaskbarCompat | [TaskbarCompat/README.md](TaskbarCompat/README.md) | [TaskbarBorders](TaskbarCompat/docs/TaskbarBorders.md) |
| UICompat | [UICompat/README.md](UICompat/README.md) | [UICompat-CoreWindow](UICompat/docs/UICompat-CoreWindow.md) |
| GlassSettings | [GlassSettings/README.md](GlassSettings/README.md) | [WinUI](GlassSettings/docs/GlassSettings-WinUI.md), [page-pipeline](GlassSettings/docs/GlassSettings-page-pipeline.md) |
| GlassSetup | [GlassSetup/README.md](GlassSetup/README.md) | [publishing](GlassSetup/docs/release-publish.md), [docs](GlassSetup/docs/) |
| GlassShared | [GlassShared/README.md](GlassShared/README.md) | [gdi-alpha](GlassShared/docs/gdi-alpha.md) |
| LogViewer | [LogViewer/README.md](LogViewer/README.md) | — |
| GlassShellExt | [GlassShellExt/README.md](GlassShellExt/README.md) | — |

## Build

Use the **build** skill (`.cursor/skills/build/SKILL.md`). Build only from the
solution root. **Do not** start/stop the platform; for LNK1168, ask the user and
wait for a response ([contributing/build.md](contributing/build.md)).

A local Windows agent publishes a new complete bundle only by running the standard
`GlassSetup/scripts/Publish-GlassBundle.ps1`, following the tracked
[glass-release](contributing/skills/glass-release/SKILL.md) skill. Do not reproduce
its steps with manual GitHub commands. **Before every** publication, audit all
Unreleased entries against the code being released: changes may have been reverted,
degraded, or changed in meaning. Structural script checks are insufficient.
Before each release, also follow this sequence: **code → Solution technical
documentation (update first) → compare with the Wiki and the website's
“Documentation” page, https://glass-platform.ru/docs.html**. Show discrepancies
with exact proposed edits and obtain approval before editing. **Only local agents
may edit the website**; cloud agents may review and propose, but must not change its
source or deploy it. Explicitly report unchecked/uncompleted work; do not continue
publishing silently with an incomplete audit. Full procedure is in the skill above.
Details and recovery: [release-publish.md](GlassSetup/docs/release-publish.md).
Do not start a new build for publication. Changes to assets in an old release need
separate explicit authorization and are not handled by the new-bundle script.

## Changelog and release notes

The detailed history of published builds is kept only in the GitHub Wiki,
[Changelog](https://github.com/musicstashall/GlassPlatform/wiki/Changelog).
All AI agents must follow the tracked
[glass-changelog](contributing/skills/glass-changelog/SKILL.md) skill: identify the
latest published-build boundary, select and group final results, avoid duplicating
released work, and keep internal activity out of the changelog.

- After accepted bug-fix/refactoring work, prepare an appropriate result when
  preparing to merge. **Any entry or meaning-level edit requires approval of the
  exact text from the user.**
- Do not write entries during intermediate work. First acceptance, then propose,
  approve, and write. Code/merge approval is not text approval. If wording is not
  approved, ask and defer the merge.
- Wiki `Changelog.md` is an index. Entries go only on the separate
  `Changelog-Unreleased.md` page after `<!-- Unreleased -->`. Released versions use
  separate `Changelog-<version>.md` pages; do not create these early or edit them
  without a request. Do not create a root CHANGELOG; preserve `<!-- releases -->`
  navigation markers.
- Before publishing, check **every** entry against target code; remove obsolete
  promises and already-released changes, and get approval for corrections. Also
  approve the short UTF-8 Releases summary (2–5 items); keep warnings in the summary.
- Only after successful publication does the script create a version page, clear
  Unreleased, and update the index/sidebar in one commit. `-CheckOnly` does not
  modify the Wiki. Do not bypass Wiki conflicts by overwriting.

## Encoding

After creating a file, verify UTF-8 (not UTF-16). Fix it immediately while empty or
short: [contributing/file-encoding.md](contributing/file-encoding.md).

## Agent-session temporary materials

For multi-stage tasks, keep a brief action/results log, technical rationale for
decisions (not hidden internal reasoning), and a verification/test matrix in
`.agent-temp/<task>/`. This directory is only for session work materials: do not put
user data, secrets, or the only copy of needed source files there. `.agent-temp/` is
ignored by Git and its contents must **never** be included in a commit, push, PR, or
merge. Before finishing, reconcile the matrix with checks actually performed; keep
permanent tests and required project documentation in normal tracked directories,
not in the temporary folder.

## Repository hygiene

One-off scripts belong only in `.claude/tmp/` and must be removed after the task. Do
not create `_tmp*.py` in the root. See
[contributing/repo-hygiene.md](contributing/repo-hygiene.md).

## Do not touch without an explicit request

- `ExplorerCompat/docs/frozen/**`

## Prohibited approaches (do not suggest again)

- **Desktop context-menu items must be registered through the DLL.** The classic
  Win32 menu (`IContextMenu`) is created/removed exclusively by
  `DllRegisterServer`/`DllUnregisterServer` in `GlassShellExt.dll`, through
  `regsvr32 /s` / `regsvr32 /u /s` (always on Windows 10; on Windows 11 only as a
  fallback when sparse registration is unavailable). The Windows 11 compact menu
  is only the sparse package (`AppxManifest.xml`). Manually writing
  `…\DesktopBackground\shellex\ContextMenuHandlers\…`,
  `CLSID\…\InprocServer32`, `ExplorerCommandHandler`, or similar keys from
  GlassSettings.Native, Setup, GlassUnins, or scripts is **prohibited**; reject
  such proposals. Details: [GlassShellExt/README.md](GlassShellExt/README.md);
  verification: `GlassSetup/tests/verify_resources.py`.
- **Install the developer certificate only with the user's explicit choice.** The
  only code that adds it to `LocalMachine\TrustedPeople` is
  `ShellSparsePackage::TrustSparseSigner`, called from Setup's “Developer
  certificate” page or the GlassSettings → System link. The build must not create
  or export certificates (`New-SelfSignedCertificate`, `Import-Certificate`, etc.
  are prohibited); GlassUnins does not remove the certificate. Do not suggest
  manual steps (regedit, certlm, PowerShell) when a button is available.
- **The only platform folder in the user profile is `%LOCALAPPDATA%\GlassPlatform`**
  (logs in `Logs\`, dumps in `Crashes\`). Do not create `AppData\Local\GlassProject`
  or other directories.
- **SecureUxTheme is a separate per-machine MSI** (System32/SysWOW64, IFEO/COM via
  package custom action). Before removal, GlassSettings and GlassUnins only switch
  the current user's normal style (`GlassSettings_SecureUxThemeSetupV1W`); remove
  hooks/files by uninstalling the MSI. The GlassSettings toggle installs/removes
  the MSI from `%ProgramData%\Packages\GlassPlatform\Current`.
- **Installer starts selected OpenGlass when its startup snapshot is valid; there is
  no Windows-build/23H2 launch gate** (user decision 2026-12-13, superseding the
  2026-11-27 `autostartAllowed && valid` policy and the 2026-11-03
  `!filesPresent || wasRunning` rule). This applies after install and update/reinstall,
  even if OG was not running when the wizard opened. Normal snapshot/path and
  service/task-mode checks still apply; an active DWM-guard quarantine explicitly
  suppresses automatic start. The guard is armed before launch. Older-Windows
  compatibility text is advisory and must not claim OG will not start.
  Do not restore an OS-build gate without a new explicit user decision.

## DWM crash guard (`OpenGlassDwmGuard`) — agent summary

Accepted 2026-11-27 (approved plan). Implementation:
`GlassShared/{include/OpenGlassDwmGuard{,Policy}.h, src/OpenGlassDwmGuard.cpp}`.
Bridges: `GlassSetup` (arm in `LaunchSelectedProducts` before OG startup and in
`EnsureOpenGlassBeforePlatform`; suppress by marker; wait ≤33 s; finish warning)
and `GlassSettings` (`Native/OpenGlassDwmGuardNative.cpp`,
`Services/OpenGlassDwmGuardService.cs`, Home/System notices with “Enable autostart
and launch” action; corresponding “Auto” item in `PlatformSchedulerRow` split-button
menu).

Semantics (do not change silently; only with a new user decision):

- Arm the guard BEFORE starting OG; synchronously capture baseline `dwm.exe`
  identity (PID + creation FILETIME).
- A second `dwm.exe` crash in a rolling 30-second window triggers quarantine: stop
  OG and remove autostart by setting its service and legacy task to Manual (service
  → DEMAND_START; legacy task triggers disabled, task remains enabled; preserve
  explicit Disabled; if COM fails for the legacy task, use the existing
  `schtasks /Change /DISABLE` fallback).
- An instant crash (≤5 s) enters Danger mode (the highest-risk 26H2 case): the next
  crash triggers the same quarantine; a single crash is Suspect.
- Absolute failsafe: the third crash in one watch cycle triggers quarantine
  regardless of the rolling window.
- Guard runs for up to 120 s; with no crash it exits early after 30 s;
  `SM_SHUTTINGDOWN` causes quiet exit.
- Marker `HKCU\Software\StanislavKa\GlassPlatform\OpenGlassGuard` survives
  logoff. Clear quarantine only for a strictly newer OG version (`IsVersionStrictlyGreater`
  against `OgVersion` in the marker) or manually in GlassSettings.
- Cross-process single instance uses named mutex
  `Local\GlassPlatform.OpenGlassDwmGuard.Watch` (watcher is the process that
  launched OG; no background process). State changes use event
  `Local\GlassPlatform.OpenGlassDwmGuard.StateChanged` (GS polls the marker every
  500 ms).
- The guard does not block manual OG startup. In Disabled mode, startup is blocked
  until the user changes the service/task to Auto/Manual. Setup does not start OG
  automatically while quarantine is active.
- The guard does NOT remove services/tasks/files, change DWM policy, or send
  telemetry. OG can be updated; a newer version clears quarantine automatically.

Known limits: a second DWM crash can end the session before the guard reacts; false
positives are suppressed only by checking `SM_SHUTTINGDOWN`; Setup watches for ≤33 s
(then GS/marker remains); Windows build and VM acceptance are separate
(`openglass_dwm_guard_policy_mock.py` g++ mock + `*_mock.py` source gates do not
prove Windows behavior).

## Service and task start modes (Auto / Manual / Disabled)

User decision 2026-12-03: the `OpenGlassHost` service, OpenGlass legacy tasks, and
platform tasks use one model. Mode is separate from “running”; starting must never
enable a disabled service/task as a side effect.

| Mode | Service | Task | Not running | Running |
|---|---|---|---|---|
| Auto | `SERVICE_AUTO_START` | Task and triggers enabled | “Ready”, Start | “Running”, Stop |
| Manual | `SERVICE_DEMAND_START` | Task enabled, all triggers disabled | “Manual”, Start | “Running”, Stop |
| Disabled | `SERVICE_DISABLED` | `ITaskSettings::Enabled = false` | “Disabled”, start blocked | “Running”, Stop |

- The System split-button menu has exactly two choices (modes the user can switch
  to); “Remove” was removed. Removal is only through the install toggle.
- “Disable” first stops the service/task, then disables it. A running item can be
  stopped in any mode.
- Preserve mode when recreating a task (`TrySyncAutorunTaskActionPath`). Only the
  installer (`StartPlatform(arch, enableIfDisabled)`) or the “Auto”/“Manual” menu
  can explicitly enable a disabled task.
- Native: `GlassShared::QueryTaskStartMode` / `SetTaskStartMode`,
  `GlassPlatformTask::AutorunMode`, `OpenGlassHostState::StartMode`; C#:
  `PlatformStartMode`. Details: `GlassSettings/docs/GlassSettings-development.md`,
  `GlassSettings/docs/GlassSettings-host-glass.md`.

## Project skills

Shared tracked skills (read by all agents, regardless of IDE):

- [glass-changelog](contributing/skills/glass-changelog/SKILL.md) — Unreleased,
  merge-time approval, and pre-release audit.
- [glass-release](contributing/skills/glass-release/SKILL.md) — local Windows-agent
  publication using the standard script.

These rule versions are stored in Git; local instructions cannot authorize bypassing
their approvals or checks. Other local skills — `glass-workflow`, `glass-bwm-port`,
`crashdump`, `build`, `glass-release-local` — are under `.kilo/skills/`.

For any crash/dump (`.dmp`, WER, `CrashDumps`, FailFast, CFG), read the `crashdump`
skill first.
