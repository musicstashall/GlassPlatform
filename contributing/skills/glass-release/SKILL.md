---
name: glass-release
description: Publish with the standard script after auditing code, Solution documentation, Wiki, website, and approving changelog text.
---

# Publishing: local-agent procedure

For a **new complete bundle**, all technical publishing must be done by
`GlassSetup/scripts/Publish-GlassBundle.ps1`. Do not reproduce its steps manually.
Use it only when the user explicitly asks to publish an already-built bundle.
Merging a PR does not authorize publication.

For multi-stage tasks, keep a brief action/results log, technical decision rationale,
and verification matrix in `.agent-temp/<task>/`. Record facts and engineering
rationale, not hidden internal reasoning. The directory is ignored by Git; do not
include its contents in a commit, push, PR, or merge. Before finishing, reconcile
the matrix with checks actually performed; keep permanent tests/documents outside
the temporary directory.

## Language policy

Keep internal reasoning in English and do not expose private reasoning. Write
scripts and tests in English, including their names, comments, descriptions, and
messages. Preserve exact existing identifiers, commands, and localized product
strings when a test or script must refer to them. Plans shown to the user and all
user-facing responses must be **in Russian only**. Changelog entries remain in
Russian as required by the glass-changelog skill.

## Mandatory documentation audit before every release

Perform this step **before starting publication**, not after release. It applies to
all agents preparing a release; technical permission to publish a bundle does not
automatically authorize changes to the Wiki or website.

The order is strictly one-way: **implementation in code → Solution technical
documentation → Wiki and website documentation**. Do not adapt code to an outdated
page or treat the Wiki/website as proof of implemented behavior.

1. Determine the target release commit. Check that the relevant module READMEs,
   `ARCHITECTURE.md`, and technical documents in `docs/` and project directories
   match this code's actual behavior: architecture, component set, installation,
   updates, settings, supported systems, and limitations. First bring the
   documentation **in the Solution repository** into agreement with the
   implementation through the normal workflow. Do not describe plans as completed
   features or remove honest testing limitations. Do not edit frozen areas without
   separate authorization.
2. Then read the current [Wiki](https://github.com/musicstashall/GlassPlatform/wiki)
   and the [Documentation page on the Glass Platform website](https://glass-platform.ru/docs.html).
   Compare them against the already-verified Solution technical documentation.
   Check content, not only link presence or dates: outdated/missing information,
   contradictions, technical diagrams, component names, and settings. Cover all
   affected technical material; do not limit the review to the Changelog or latest
   PR.
3. If changes are needed **in the Wiki or on the website**, before editing tell the
   user:
   - which specific page/section differs from the Solution documentation;
   - what behavior is confirmed by code and where it is documented in the Solution;
   - the exact proposed wording/replacement, and specific diagram changes if needed;
   - where the change belongs (Wiki, website, or both) and who can make it.

   Obtain explicit approval for these changes. A release request, changelog approval,
   or code acceptance does not replace approval for Wiki/website documentation.
4. After approval, make only the authorized changes and recheck the result.
   **Only local agents may edit the website.** A cloud agent may review the site and
   prepare suggestions but must not edit its source, create a PR with website
   changes, deploy the site, or bypass this restriction through another tool. Pass
   the approved wording and list of pages/sections to a local agent; do not claim
   completion without confirmation. Wiki changes also require approval, although
   the “local agent only” restriction applies specifically to the website.
5. If a source is unavailable, permissions are missing, or a local agent has not
   applied the edits, state exactly what remains unverified/unsynchronized. Do not
   substitute assumptions or a review of local source files for reading the live
   page. If a material discrepancy exists or the audit cannot be completed, pause
   publication and ask the user how to proceed; do not continue silently.

In the report, separate the three results — Solution documentation, Wiki, and
website — as “matches / corrected and rechecked / awaiting approval or local agent /
not checked (reason).” This audit is separate from Unreleased. The publishing
script does not perform it. Save and push documentation changes under repository
rules; before running publication, the working tree must be clean and the target
commit on GitHub must include them. Do not start a new build just for documentation.
If artifacts do not match the target code, stop and tell the user.

## Commit message language

Write every commit subject and body in English. Do not rewrite existing commit
history merely to translate old commit messages.

## Before starting

First complete the documentation audit above, then:

1. Read [glass-changelog](../glass-changelog/SKILL.md). Perform the mandatory audit
   of all Unreleased entries against the target commit and latest published tag
   (Step 5 in glass-changelog). Find reverted, degraded, or changed results. Get
   user approval for any changelog wording changes; do not publish with unresolved
   discrepancies.
2. Confirm the release number if it was not provided. It must match the ready
   artifacts, not be chosen to work around an “tag exists” error. Do not change
   versions or start a new build for publishing.
3. Confirm that Windows checks for the completed signed bundle have been run. If
   not, report that and ask the user what to do; do not claim the checks passed.
   The working tree must be clean and the target commit pushed to GitHub.
4. Prepare an approved short summary (2–5 items, up to 3000 characters) in UTF-8,
   for example `.claude/tmp/release-summary.md`. Do not hide important warnings in
   the Wiki. `Changelog-Unreleased.md` must be nonempty; do not manually create the
   future `Changelog-<version>.md` page.
5. Windows PowerShell 5.1+, Git, and an authenticated GitHub CLI with release and
   Wiki write access are required. If access is unavailable, stop; never ask for
   secrets in chat.

## Run

See [Automated publication of a new full bundle](../../../GlassSetup/docs/release-publish.md#automated-publication-of-a-new-full-bundle)
for complete commands: run the `-CheckOnly` check first, then run without the flag;
parameters include `-BuildNumber`, `-SummaryFile`, `-PackageDirectory`, and
`-TargetCommit`.
Interactive form: `powershell -NoProfile -ExecutionPolicy Bypass -File ...`.

Confirm the displayed full tag only if it matches the user's request. By default,
files are taken from `Build\GlassSetup\Release`, and the commit is HEAD.

## Do NOT do manually

See [GlassSetup/docs/release-publish.md](../../../GlassSetup/docs/release-publish.md)
(“Directory”, “Upload order”, and “Automated publishing” sections). Do not create a
draft/tag with `gh release create`, upload files one at a time, bypass signature,
version, SHA-256, clean-tree, or Wiki checks, build/sign/start/stop the platform, or
move entries manually. The script creates `Changelog-<version>.md`, clears
`Changelog-Unreleased.md`, and updates navigation in one commit after publication.
Do not overwrite an old release, delete tags, or use clobber/force. Do not treat
CheckOnly as publication.

## Errors and completion

On any error, first check the release state on GitHub. Do not blindly retry
publishing: the network failure may have occurred after the release was actually
created. If the release is public but the Wiki update is incomplete, use only the
`Complete-GlassChangelog.ps1` command printed by the script, with the **original**
Wiki revision. On Wiki conflicts, review the changes and agree on a manual text fix;
do not guess a new SHA or force-push.

Recovery instructions:
[release-publish.md](../../../GlassSetup/docs/release-publish.md#completing-the-prerelease-changelog-and-recovery).
Servicing individual files in an **existing** release is a separate task; the
normal new-bundle script does not do that. Stop and clarify the scope of explicit
authorization instead of automatically applying old asset-replacement instructions.

At the end, report the release link, tag/target commit, check results, Wiki status
(complete / synchronization needed), and the separate audit results for Solution
documentation, Wiki, and website. Remove only temporary summaries/clones/downloads
created by the agent; do not remove user artifacts or required logs.

## Local execution (Windows)

For the complete Windows execution steps, see the local skill
`.kilo/skills/glass-release-local/SKILL.md` (not stored in this repository).
