---
name: glass-changelog
description: Shared Unreleased maintenance, release boundaries, outcome selection, exact-text approval before merging, and pre-publication review.
---

# Unreleased: mandatory procedure for every agent

Applies to local and cloud agents, every IDE, and every module. These are permanent
instructions, not a task-specific plan.

## Temporary notes and verification matrices

For multi-stage changes, keep a brief action/results log, technical decision
rationale, and test matrix in `.agent-temp/<task>/`. Record verifiable facts and
engineering rationale, not hidden internal reasoning. `.agent-temp/` is ignored by
Git and must never be included in a commit, push, PR, or merge. Before finishing,
reconcile the matrix with checks actually performed; permanent tests and project
documents belong outside the temporary directory.


## Documentation language prerequisite

Before creating or editing documentation, read the shared
[documentation standard](../../documentation.md). Chat replies are Russian;
documentation and skill prose are English. Before committing, review new prose
and run `python3 contributing/check_documentation.py`; before merging, repeat it
with `--base <merge-base-sha>` for the full PR. UTF-8 is not a language check.
Report justified exceptions and unavailable sources; do not claim that cloud
inspection verified local-only symlink targets. Do not bulk-translate legacy files.

## Enter through the merge procedure

For a PR or merge request, first reread [glass-merge](../glass-merge/SKILL.md).
Only that skill defines merge gates, the non-code exception, no-change decisions,
and explicit user exclusions. This skill governs changelog content, not an
alternative merge procedure. The last commit is not the scope of the entire PR.

When glass-merge requires an entry, prepare it after user acceptance while
preparing the merge, not after every intermediate edit. Do not edit Wiki before
explicit approval of the exact text. Code/plan/merge approval is not text approval.
If subsequent code changes invalidate the entry's meaning, obtain approval again.
Do not invent benefits just to fill an entry.

## Location and editing scope

The only changelog is [Wiki / Changelog](https://github.com/musicstashall/GlassPlatform/wiki/Changelog).
`Changelog.md` is an index, not an entry destination. Add entries only to
[Unreleased](https://github.com/musicstashall/GlassPlatform/wiki/Changelog-Unreleased)
(`Changelog-Unreleased.md`), after the single `<!-- Unreleased -->` marker.
Each published release has `Changelog-<version>.md`, for example
`Changelog-2.0.0.0133.md`. Do not pre-create future release pages, a root CHANGELOG,
or a second log. Do not edit published pages without a separate explicit request.
Do not move detailed history back into the index. Preserve `<!-- releases -->`
markers in the index and sidebar: publication inserts new links there.

Wiki is a separate Git repository: `https://github.com/musicstashall/GlassPlatform.wiki.git`.
A source commit does not save Wiki. Put temporary clones only in the repository-root
`tmp/` directory and remove them after the task. Preserve other pages and entries.
Before pushing, inspect the diff: only approved text in the intended section. Never
force-push.
On conflicts, reread the current page; do not overwrite or duplicate others' entries.
If consolidation changes the approved meaning, seek approval again. Report failed
persistence honestly; do not claim completion.

## Step 1. Establish what has NOT been released

1. Retrieve current published releases and tags. A draft or an existing tag alone
   is not a published release. For a normal bundle, identify the highest published
   numeric `v2.0.0.NNNN` version, not the first API result. Ask if channel/version is ambiguous.
2. Resolve that release's tag to a commit: `git rev-parse <tag>^{commit}`. This is
   the published-code boundary. Do not substitute current master, file dates,
   an unchecked API TargetCommitish, or a local build number.
3. For the current task, inspect the **final PR diff against its base**, not every
   action in the chat. Compare against the release boundary and existing Unreleased
   to determine whether an outcome has already shipped.
4. For initial population or a full Unreleased audit, inspect
   `<last-published-tag>..<target-release-commit>` and final files. Commit history
   helps navigation; it is not proof of current behavior.
5. If releases/tags are inaccessible, history is incomplete, or the boundary is
   unclear, stop with a specific question. **Do not scan all project history just in case.**

Do not re-list shipped features. An old bug may be fixed now: describe the new
fix, not the old feature. Artifact version numbers alone do not prove publication.

## Step 2. Collect only final, supported outcomes

For every candidate, establish:

- Which user scenario, component, and conditions are affected?
- What was wrong and how does it work now? For a feature, what became available?
- Is it present in the final code, not just an earlier commit or plan?
- What supports it: acceptance, tests, implementation review? What limitations remain?
- Was it reverted by later edits? Does an equivalent entry already exist?

One outcome per bullet. Consolidate repeated attempts at fixing the same bug into
one final result. Group shared effects across components, but do not conflate
different conditions or limitations. Source tests are not Windows validation.
Do not present intentions, partial fixes, or unverified promises as completed results.

## Step 3. Select and group

Typical groups: `### Added`, `### Fixed and improved`, and
`### Compatibility and limitations`. Include only relevant nonempty groups.
Significant installation/update outcomes may use `### Installation and updates`.

The changelog is not an agent activity log, git log, or list of PRs/files.
Do not add standalone entries such as:

- "edited documentation", "updated README", "added an AI rule";
- "wrote a script", "created a class/file", "renamed a variable";
- "added tests", "pushed commits", "merged PR", "removed temporary files";
- intermediate solutions, failed attempts, plans, or implementation discussions.

Documentation, tests, and scripts may support a meaningful outcome, but do not
make one by themselves. Infrastructure entries are appropriate when they materially
change the actual build, delivery, or diagnostic workflow: describe the **effect**,
not the new tool's filename. Do not call internal refactoring a performance,
reliability, or bug fix without evidence.

| Poor entry | Appropriate entry, if supported |
|---|---|
| Changed InstallEngine.cpp and added a test | Package downloads can be retried after a network failure without restarting Setup. |
| Added a symbol script | Platform debug symbols are available as optional x64 and x86 packages. |
| Refactoring and stability improvements | Cancelling an update restores the previous bundle instead of leaving mixed versions. |
| Added publication instructions | Omit as a standalone entry; describe a meaningful automation outcome separately if one exists. |

Write concise, general, user-facing English. Summarize related implementation
details under a single high-level outcome instead of listing internal mechanisms,
helper names, message names, or exhaustive class/control lists unless a detail is
essential to understanding the behavioral change, scope, or limitation. Include
Windows version, architecture, or mode when relevant. Do not promise "all issues
fixed". Retain important warnings. Do not attribute OpenGlass/SecureUxTheme
changes to the platform: distinguish our integration behavior from the third-party
authors' fixes.

## Step 4. Approve and save during merge preparation

If [glass-merge](../glass-merge/SKILL.md) determines that an entry is required:

1. Check the final diff and current Unreleased.
2. Show the **exact proposed text** and identify entries being replaced, combined, or removed.
3. Ask whether the user approves that text for Unreleased. Wait for explicit
   approval; silence or a request to continue another task is not approval.
4. Save only approved text. Do not add unrelated discoveries. Reapprove if code
   or meaning changes after approval.
5. Inspect and push Wiki, verify persistence, then return to glass-merge for the
   remaining gates. A failed save does not satisfy this step.

Approval of changelog rules does not approve future entries.

## Step 5. Mandatory audit BEFORE EVERY publication

A publication request does not mean trusting old Unreleased text. First:

1. Check **every entry** against the target release commit and last published tag.
   Do not limit the review to the latest PR.
2. Find duplicates of shipped work, reversions, regressions, changed meanings,
   and promises not implemented in the release code. Check that accepted, approved
   outcomes have not been lost. Review limitations separately.
3. Show discrepancies and exact proposed corrections to the user, obtain approval,
   then update Wiki. Do not publish with unresolved discrepancies. When uncertain,
   request verification instead of silently deleting an entry or declaring a fix.
4. Verify and approve the complete Unreleased description, including important
   warnings. The script copies it in full into Releases and uses the same checked
   content for the version's Wiki page. Do not create a separate summary file or
   shorten the description to a fixed number of bullets.
5. Only then proceed to [glass-release](../glass-release/SKILL.md).

The script validates structure and text presence, **not the truth of claims**.
The content audit is the agent's responsibility. Do not manually rename Unreleased
after publication: the script creates the version page, clears Unreleased, and
updates the index/sidebar in one commit with concurrent-edit protection.
Release links point to individual pages, not index anchors.

GitHub Wiki does not support custom font-size CSS. Use normal Markdown lists and
subheadings; do not misuse `sub`/`sup` for small text or add filtered HTML styles.
GitHub already displays the page title: do not duplicate it in the body.
Preserve the invisible `<!-- Unreleased -->` marker; it is not a visible heading.
