---
name: glass-merge
description: Mandatory shared PR and merge procedure covering the full diff, Unreleased approval, Wiki/code reconciliation, cleanup, checks, CI, and MERGED verification.
---

# PRs and merges: one procedure for every agent

This skill applies to local and cloud agents, regardless of IDE. The canonical
version is tracked here in Git; local symlinks are entry points only. Do not
modify those connections or create independent copies of the rules. If a local
skill is unavailable, read this file directly rather than acting from memory.

## Documentation language prerequisite

Before creating or editing documentation, read the shared
[documentation standard](../../documentation.md). Chat replies are Russian;
documentation and skill prose are English. Before committing, review new prose
and run `python3 contributing/check_documentation.py`; before merging, repeat it
with `--base <merge-base-sha>` for the full PR. UTF-8 is not a language check.
Report justified exceptions and unavailable sources; do not claim that cloud
inspection verified local-only symlink targets. Do not bulk-translate legacy files.

## When to read and what is authorized

**On every request to create a PR, prepare a merge, merge, or create and merge a
PR, reread this file from disk BEFORE PR operations.** Do not rely on memory of
these rules; a previously completed preparation counts only as described under
"Preparation triggers" below. The AGENTS.md link is mandatory even if skill
discovery missed it.

### Preparation triggers — a direct merge command never skips preparation

Preparation runs on an explicit preparation request and on a merge command:

- **No preparation completed for the current PR head** — including when the very
  first instruction is a direct "merge the pull request": perform the full
  procedure (sections 1–5) before running the merge command. Never jump from a
  merge command straight to `gh pr merge`; executing the gates first is the
  point of this skill.
- **Preparation already completed** on an explicit preparation request for the
  same PR head: repeating sections 1–5 on the later merge command is redundant.
  Reread this file from disk, refresh only the time-sensitive facts — PR head/base
  and mergeability, working-tree cleanliness, current CI status,
  `check_documentation.py --base <merge-base>` and `git diff --check` over the
  whole PR — restate the refreshed gates briefly as the section 5 report, and
  proceed to section 6. If the head, base, Wiki pages, or approved Unreleased
  text changed since preparation, reopen and redo the affected gates.

A PR-only request authorizes creation, not merging. Preparation does not authorize
merging. An explicit merge request authorizes the operation without asking again
whether to merge, but does not waive any gate below. If Unreleased approval is
missing, ask about the exact text, not about permission to merge again. Approval
of a plan, code, or instructions is not permission to merge or publish a release.

For a PR-only request, perform available preparation checks, create the PR, and
explicitly report open gates. PR creation does not establish merge readiness.
When a subsequent merge request arrives, reread this file from disk and follow
"Preparation triggers": full preparation when it was not completed for the
current head, refresh only when it was.

For multi-stage work, keep factual action/results notes, technical rationale,
and a verification matrix in `.agent-temp/<task>/`, as required by AGENTS.md.
Never store private reasoning, secrets, or the only source copy there. Reconcile
checks actually performed, then remove task-created temporary materials before
merging; never commit or push them. Preserve permanent tests and required documents.

## 1. Establish scope and inspect the ENTIRE final diff

- Check the current branch, working tree, and user request. Do not switch branches
  or interfere with someone else's uncommitted changes.
- Obtain the PR's current base/head. If no PR exists, establish the target branch
  and comparison base. Inspect the full PR diff, for example
  `git diff <base>...<head>`, its file list, and uncommitted local changes. If the
  base/history is unavailable, retrieve it or stop with a specific question.
- Read the diff, not just its statistics. The last commit, PR title, file
  extensions, and earlier acceptance do not establish the scope of the full PR.
- Record the head SHA under review. If head or base changes, recheck affected
  conclusions and the applicability of previous checks before merging.

## 2. Mandatory Unreleased gate

Choose exactly one basis using the **entire** diff:

| Scope or decision | Required action before merging |
|---|---|
| Documentation, skills, instructions, and other non-code files only, with no product, build, installation, or publication behavior changes | Do not write Unreleased or request approval to omit an entry. Continue the remaining checks on the first merge request. |
| Code or mixed PR with a meaningful outcome requiring an Unreleased change | After user acceptance, propose the exact final entry, obtain explicit approval, and save it to Wiki. |
| Internal changes with no worthwhile changelog outcome, or approved text already covers the final outcome without edits | Briefly state why no Unreleased change is needed and continue. Do not request approval to omit an entry or reconfirm unchanged approved text. Do not invent benefits. |
| The user explicitly excludes these particular changes from history | Do not add an entry. Record that decision as the basis and continue checks; do not extend it to other tasks. |

Executable scripts, test code, configuration, resources, and build projects that
change behavior are not documentation merely because of their names. Mixed PRs
do not qualify for the non-code exception. Investigate the diff when in doubt.

**If no Unreleased change is required, do not stop or ask the user for confirmation.**
This applies to internal tooling/process fixes as well as documentation-only work,
and to an outcome already accurately covered by approved text. Determine this from
the full diff and, when relying on existing coverage, the current Unreleased page.
State the reason briefly and continue all remaining merge gates under the existing
merge authorization. Do not ask "may I omit an entry?" or "shall I merge now?".
This rule supersedes any earlier requirement to obtain approval for an omission.
If no substantive outcome needs a new entry, do not create artificial wording.

If an entry must be added, removed, or changed in meaning, exact-text approval is
still mandatory before editing Wiki or merging. Never classify user-facing fixes
or new functionality as internal merely to avoid approval. If it is genuinely
unclear whether existing text remains accurate, resolve that factual uncertainty;
do not silently skip a necessary changelog change. A no-change decision does not
waive cleanup, checks, CI restrictions, or the requirement for merge authorization.

Use [glass-changelog](../glass-changelog/SKILL.md) when an entry is required:

1. Confirm user acceptance of the work. Read the current Unreleased page.
2. Show the **exact text**, including replacements, consolidations, and deletions.
3. Wait for explicit approval of that text. A merge/continue request, acceptance
   of code, plan approval, or approval of a different wording is not sufficient.
4. Before approval, do not edit Wiki or merge. Ask a specific question and stop;
   do not proceed to the merge command.
5. Save only approved text, inspect the Wiki diff, push, and verify persistence.
   A source commit does not save the separate Wiki repository. If Wiki is
   inaccessible or its push fails, postpone merging and explain the reason.
6. If the outcome's meaning changes after approval, obtain approval again. After
   resuming work, do not assume earlier validation is still current.

If the PR is blocked after the entry is saved, report that Wiki was updated but
code was not merged. Do not edit historical releases or move Unreleased under a
future version: that belongs to the separate publication procedure.

## 3. Pre-merge cleanup and documentation

Without waiting for a reminder:

- Inspect the full diff and agent-created files, including ignored artifacts.
  Remove temporary scripts, mockups, plans, step histories, intermediate reports,
  and generated scratch files. Preserve user data, shared-skill symlinks, local
  settings, working resources, permanent tests, and necessary logs. Do not blindly
  run `git clean -fdx` over the repository. Follow the cleanup rules in this section; do not restore removed legacy workflow documents.
- Stop temporary previews started by the agent and remove their artifacts. Do not
  start/stop the platform or interfere with user processes.
- Remove temporary diagnostics, experimental workarounds, and debugging code;
  retain security checks and required operational error messages.
- Reconcile documentation with the final implementation. Remove obsolete plans
  and intermediate solutions from permanent instructions; preserve architectural
  rationale and honest testing limitations. Do not edit frozen areas without permission.

### Wiki / implementation drift audit

- For every PR, determine whether GitHub Wiki has pages covering the affected
  behavior. For code/mixed PRs or documentation that changes technical claims,
  compare the relevant published Wiki pages with the final implementation and
  tracked documentation. Check the separate Wiki repository as well as `docs/wiki/`
  when sources exist; they can differ. Do not infer conformance from the changelog,
  commit messages, or the mere existence of a page.
- Record which claims match, which are outdated or missing, and the evidence:
  Wiki page/section and source path. Look for changed defaults, paths, workflows,
  and technical contracts relevant to the PR. If there is no relevant Wiki page,
  state why; do not invent a changelog entry or edit unrelated pages.
- When drift is found, show exact proposed Wiki edits and obtain explicit text
  approval before editing, even when a merge is authorized. After approval, sync
  affected tracked sources in `docs/wiki/` when present and the separate Wiki
  repository; inspect the diff and verify persistence. Preserve concurrent Wiki
  edits and do not copy unrelated pages. If relevant Wiki sources are unavailable,
  report them as unchecked; if required Wiki access or persistence is blocked, stop
  rather than claim verification. This audit is separate from the Unreleased gate.

## 4. Checks, persistence, and PR

- Run checks applicable to the diff and `git diff --check`, including the whole
  PR. For documentation, check English prose, justified exceptions, UTF-8, links, and rule consistency. For code, run
  relevant tests and available builds. A source-contract test is not Windows/GUI validation.
- Fix relevant failures. Do not mask command failure exit codes. Report skipped
  checks and reasons. If the impact of a failure on merge safety is unknown,
  stop and ask for a decision.
- Commit necessary changes and push the current branch; no empty cleanup commit
  is needed. Check tree cleanliness and that the pushed SHA matches the PR head.
  Do not silently commit other people's changes.
- Create/update the PR with correct base/head, scope, checks, and limitations.
  Inspect current CI, reviews, conflicts, and GitHub restrictions.
- Do not bypass required pending/failed checks, conflicts, or merge restrictions.
  Wait for pending checks and investigate failures. No checks is not successful
  CI; an external-service failure is not a code finding. Do not use admin bypass
  or remove protection. Report the blocker if merging is not allowed.

## 5. Mandatory report BEFORE the merge command

Briefly tell the user (this is not another request for merge permission):

- PR number, base/head, and checked SHA;
- entire-diff category: non-code, code, or mixed;
- Unreleased basis: approved text saved to Wiki, no change needed (with reason), non-code
  exception, or explicit user exclusion;
- cleanup, changed documentation scope, Wiki/code audit scope and sources, matching
  claims, discrepancies and approved/persisted edits (or why no relevant Wiki page
  exists), English review/helper results and exceptions, other checks, push results,
  and current CI status;
- known limitations and outstanding checks.

If any mandatory gate remains open, **do not merge**. Report verifiable facts, not
an automatic "everything ready" statement. Do not create a report file in the
repository. Refresh the report and checks after further changes.

## 6. Merge and verify

A merge command grants authorization, not a shortcut: when preparation was
neither completed nor refreshed for the current head, return to "Preparation
triggers" and run it first.

Only after all gates and user authorization, merge the intended PR by explicit
number. In Arena use `gh pr merge <number> --merge`, or an explicitly selected
permitted strategy. Do not substitute a local merge/push to the target branch.
Do not use `--auto` or hide the exit code. The merge command must be last in the
command chain, without a pipe, redirection, or operators that mask failure.

Verify **MERGED** status and the merge commit SHA through GitHub. PR creation,
push success, empty output, or command acceptance does not replace verification.
Finally report the PR link, merge SHA, cleanup/check results, and limitations.
Merging does not authorize release publication: that requires a separate request
and [glass-release](../glass-release/SKILL.md).

## Decision scenarios

| Situation | Correct action |
|---|---|
| Direct merge command, no preparation completed for the current head | Run the full preparation first; never go straight to `gh pr merge`. |
| Merge command after completed preparation, head unchanged | Refresh time-sensitive checks only; do not repeat sections 1–5. |
| Entire PR is documentation only | Clean/check; no entry or omission question; merge when requested. |
| Code and documentation with a changelog-worthy outcome | Approve any required Unreleased edits. |
| Last commit is README, but earlier PR changes include code | Assess the entire diff; do not automatically apply the non-code exception. |
| Merge is authorized, text is not approved | Propose exact text and stop for approval. |
| Approved text, then implementation changes | Recheck meaning and request approval again if changed. |
| Internal tooling fix needs no Unreleased change | State why and continue without an omission-approval question. |
| Current approved entry already covers the result | Verify coverage and continue without reconfirmation. |
| User explicitly excludes these changes from history | Do not write Wiki; all remaining gates apply. |
| Wiki unavailable and an entry is required | Stop; do not claim persistence. |
| Required CI fails or is pending | Do not merge or bypass; investigate or wait. |
| Windows check was not run | Report it, assess risk; stop if required or risk is unclear; do not claim PASS. |
| Only a PR was requested | Create it and report open gates; do not merge. |
