---
name: glass-changelog
description: Maintain Wiki Unreleased entries for all AI agents: release boundary, result selection, approval of changelog text before merge, and pre-publication audit.
---

# Unreleased: required procedure for all agents

Applies to local and cloud agents, any IDE, and any module. This is a standing
instruction, not a plan for a specific task.

## Language policy

Keep internal reasoning in English and do not expose private reasoning. Write
scripts and tests in English, including their names, comments, descriptions, and
messages. Preserve exact existing identifiers, commands, and localized product
strings when a test or script must refer to them. Plans shown to the user and all
user-facing responses must be **in Russian only**. Changelog entries must be written
in English, as required below.

## Temporary notes and verification matrices

For multi-stage changes, keep a brief action/results log, technical decision
rationale, and test matrix in `.agent-temp/<task>/`. Record verifiable facts and
engineering rationale, not hidden internal reasoning. `.agent-temp/` is ignored by
Git and must never be included in a commit, push, PR, or merge. Before finishing,
reconcile the matrix with checks actually performed; permanent tests and project
documents belong outside the temporary directory.

## Pre-merge exception: non-code changes only

If the **entire final PR diff against its base** contains only documentation,
skills, agent instructions, or other files unrelated to code and does not change
product, build, installation, or publishing behavior, then on the **user's first
request to merge**, perform the normal pre-merge preparation and merge **without a
Unreleased entry and without separately asking approval to omit one**. Do not invent
a changelog item or delay the merge with a question about one. This exception takes
precedence over the general changelog gate below.

Determine the nature of the changes from the content of the whole diff, not merely
file extensions or the latest commit. Executable scripts, test code, configuration,
resources, and build projects that affect behavior do not become documentation by
name. A mixed PR that changes code is not covered. If uncertain, inspect the diff
rather than automatically treating it as non-code.

Cleanup, documentation updates, applicable checks, commit/push, CI review, and the
prohibition against bypassing merge blocks remain required. This is not permission
to merge without the user's request or to publish a release. Briefly report in Russian
that the changes are limited to documentation/instructions and require no changelog entry.

## Commit message language

Write every commit subject and body in English. This applies to all agents and all
repositories they change for this project. Preserve code identifiers and product
names as written; do not translate source code, UI strings, or user-facing content
unless explicitly requested. Do not rewrite existing commit history just to
translate old commit messages.

## Short rule

**After completing a bug fix or refactor → wait for user acceptance → when preparing
an authorized merge, draft a clear summary → get approval for the exact text → write
the approved entry to the Wiki → merge.**

Code acceptance, permission to commit/push, permission to merge, and approval of
changelog wording are separate. One does not imply another. Do not edit the Wiki
before the wording is approved. If the PR is not covered by the non-code exception
above and the user has authorized a merge but the text is not approved, show the
text and ask a specific question; defer the merge. Do not ask for approval at every
intermediate edit.

Always follow this procedure after accepted bug-fix or refactoring work. Do not
silently skip the task. If the result is entirely internal and does not merit an
entry, explain that to the user and obtain approval to omit it; do not fill the
changelog with fabricated value or a list of changed files.

## Changelog location and permitted edits

The only changelog is the [Wiki / Changelog](https://github.com/musicstashall/GlassPlatform/wiki/Changelog).
`Changelog.md` is only an index, not a place for entries. New entries go only on the
[Unreleased page](https://github.com/musicstashall/GlassPlatform/wiki/Changelog-Unreleased)
(`Changelog-Unreleased.md`), after its single marker `<!-- Unreleased -->`. Each
published release is stored separately as `Changelog-<version>.md`, for example
`Changelog-2.0.0.0133.md`. Do not create a future version page in advance, a root
CHANGELOG, or a second changelog. Do not modify released-version pages without a
separate request. Do not move history back into the index. Preserve the
`<!-- releases -->` marker in the index and sidebar; the script adds links to new
releases there.

The Wiki is a separate Git repository:
`https://github.com/musicstashall/GlassPlatform.wiki.git`. Committing source does
not save Wiki changes. Clone it temporarily only under `.claude/tmp/` and remove it
after the task. Preserve all other pages and entries. Before pushing, inspect the
diff: it must contain only the approved text in the intended section. Never
force-push. On conflict, reread the current page; do not overwrite or duplicate
other entries. If a new merge changes the approved meaning, obtain approval again.
If the entry cannot be saved, report that honestly and do not claim the workflow is
complete.

## Step 1. Establish the boundary: what has NOT shipped yet

1. Obtain the current published releases and tags. A draft or an existing tag alone
   does not prove a release was published. For a normal new bundle, determine the
   highest published numeric version `v2.0.0.NNNN`; do not use the first API result.
   Ask the user if the channel/version is ambiguous.
2. Resolve the release tag to a commit (`git rev-parse <tag>^{commit}`). This is the
   boundary of published code. Do not substitute current master, a file date,
   unverified API `TargetCommitish`, or a local build number.
3. For the current task, read the **final PR diff against its base**, not every
   action in the chat. To determine whether a change shipped earlier, compare it
   with the release boundary and existing Unreleased entries.
4. For initial population or an audit of all Unreleased, inspect
   `<last published tag>..<target release commit>` and the final files. Commit
   history is a navigation aid, not proof of current behavior.
5. If release/tag access is unavailable, history is incomplete, or the boundary is
   unclear, stop and ask a specific question. **Do not scan the entire project
   history “just in case.”**

Do not re-list features already included in published versions. An old bug may be
fixed now: record the new fix, not the old feature. The build number alone does not
prove publication.

## Step 2. Collect only final, verified results

For each candidate, determine:

- Which user scenario, component, and conditions are affected?
- What was wrong, and how should it work now? For a feature, what is newly available?
- Is it present in the final code, not just an early commit or plan?
- What confirms it: user acceptance, a test, or implementation review? What
  limitations remain?
- Was it later reverted or changed? Is the item already present?

One outcome per entry. Combine attempts to fix the same bug into one result. Group a
shared effect across components; do not conflate different conditions or
limitations. Do not describe a source-level test as a Windows test. Do not present
intent, a partial fix, or an unverified promise as a result.

## Step 3. Select and group

Typical groups: `### Added`, `### Fixed and improved`, and
`### Compatibility and limitations`. Add only relevant, nonempty groups.
Significant installation/update changes may be grouped under
`### Installation and updates`.

The changelog is not an agent work log, `git log`, or a list of PRs/files. Do not
create separate entries for:

- “documentation updated”, “README updated”, or “an AI rule was added”;
- “a script/class/file was added” or “a variable was renamed”;
- “tests were added”, “push completed”, “PR merged”, or “temporary files removed”;
- intermediate decisions, failed attempts, plans, or implementation discussion.

Documentation, tests, and scripts may support a meaningful outcome, but are not
user-facing entries by themselves. Infrastructure changes can qualify when they
substantially affect the real build/delivery/diagnostics process: describe the
effect, not the tool's name. Do not call internal refactoring a speed or reliability
improvement or a fix without evidence.

Examples:

| Poor | Good, if verified |
|---|---|
| Fixed InstallEngine.cpp and added a test | After a network error, package download can be retried without restarting the installer. |
| Added a symbols script | Platform debug symbols are available as separate optional x64 and x86 packages. |
| Refactoring and improved stability | Cancelling an update restores the previous bundle instead of leaving a mixture of versions. |
| Added publishing instructions | Do not list as a separate item; describe a substantial automation benefit separately, if there is one. |

Write entries in English, briefly and concretely. Mention Windows/architecture/mode
when relevant. Do not promise that “all issues are fixed.” Preserve material
warnings. Do not attribute OpenGlass/SecureUxTheme changes to the platform: separate
our integration behavior from fixes made by third-party authors.

## Step 4. Approve and write during merge preparation

After the user accepts the work and the agent is preparing a merge (except for the
non-code exception above):

1. Review the final diff and current Unreleased page.
2. Show the user the **exact proposed wording** and explicitly list existing entries
   to replace, combine, or remove. For purely internal work, propose omitting an
   entry and explain why.
3. In Russian, ask the user to approve the exact proposed English wording for
   Unreleased. Wait for explicit consent. Silence or a request to continue other
   work is not approval.
4. Write only what was approved. Do not add other discoveries “while there”. If the
   code or meaning changes after approval, obtain approval for the wording again.
5. Verify and push the Wiki change, perform required source pre-merge cleanup and
   checks. Merge only with the user's authorization. If merge is blocked, report
   that the Wiki entry is already saved but code is not merged; before a future
   release, recheck that entry.

Approval of changelog policy does not approve future entries.

## Step 5. Mandatory audit BEFORE EVERY release

A request to “publish” does not mean “trust the old Unreleased page.” First:

1. Compare **every entry** with the target release commit and the last published-tag
   boundary. Do not limit the audit to the latest PR diff.
2. Find duplicates already released, reverted changes, regressions, changed meaning,
   and promises absent from the release code. Ensure accepted and approved results
   were not lost. Check limitations separately.
3. If anything differs, show proposed corrections to the user, approve the exact
   revised wording, and update the Wiki. Do not publish until discrepancies are
   resolved. If unsure, request verification instead of silently deleting an item
   or calling it “fixed.”
4. Prepare a short Releases summary (2–5 items) from the verified changelog, keep
   important warnings in the summary, and get approval for its wording.
5. Only then proceed to the [glass-release](../glass-release/SKILL.md) skill.

The script checks structure and presence of text, **not whether claims are true**.
Content auditing is the agent's responsibility. After publishing, do not manually
rename Unreleased: the script creates a separate version page, clears Unreleased,
and updates the index/sidebar in one commit with protection against concurrent
changes. In a release, the link points to the page, not an index anchor.

GitHub Wiki does not support custom CSS for font size. Use ordinary Markdown lists
and subheadings; do not wrap text in `sub`/`sup` for smaller text or add filterable
HTML styles.

The page title is already displayed by GitHub Wiki; do not repeat it as a heading in
the page body. Preserve the invisible `<!-- Unreleased -->` marker on Unreleased;
it is not a visible heading.
