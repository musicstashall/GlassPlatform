---
name: glass-release
description: Script-only publication after checking code, solution documentation, Wiki, website, and approved release notes.
---

# Publication rules for the local agent

Publish a **new complete bundle** only with
`GlassSetup/scripts/Publish-GlassBundle.ps1`. Do not reproduce its steps manually.
Apply this skill when the user explicitly requests publication of an already-built
bundle. Merging a PR does not authorize publication. PR and merge procedures
belong exclusively to [glass-merge](../glass-merge/SKILL.md); this skill does not replace its gates.

## Temporary notes and verification matrices

For multi-stage tasks, keep a brief action/results log, technical decision rationale,
and verification matrix in `.agent-temp/<task>/`. Record facts and engineering
rationale, not hidden internal reasoning. The directory is ignored by Git; do not
include its contents in a commit, push, PR, or merge. Before finishing, reconcile
the matrix with checks actually performed; keep permanent tests/documents outside
the temporary directory.


## Documentation language prerequisite

Before creating or editing documentation, read the shared
[documentation standard](../../documentation.md). Chat replies are Russian;
documentation and skill prose are English. Before committing, review new prose
and run `python3 contributing/check_documentation.py`; before merging, repeat it
with `--base <merge-base-sha>` for the full PR. UTF-8 is not a language check.
Report justified exceptions and unavailable sources; do not claim that cloud
inspection verified local-only symlink targets. Do not bulk-translate legacy files.

## Mandatory documentation review before every publication

Complete this review **before publication**, not after release. It applies to all
agents preparing a release. Permission to publish does not authorize Wiki or website edits.

The direction is strictly **code implementation → solution technical documentation
→ Wiki and website documentation**. Do not adapt code to an outdated page or
treat Wiki/website claims as evidence of implemented behavior.

1. Establish the target release commit. Compare module READMEs, `ARCHITECTURE.md`,
   technical documents under `docs/`, and project directories with the actual
   code: architecture, component inventory, installation, updates, settings,
   supported systems, and limitations. First reconcile documentation **in the
   solution repository** using the normal workflow. Do not describe plans as
   implemented features or remove honest test limitations. Do not edit frozen
   areas without separate permission.
2. Then read the current [Wiki](https://github.com/musicstashall/GlassPlatform/wiki)
   and the website's [Documentation page](https://glass-platform.ru/docs.html).
   Compare them with the verified solution documentation. Check content, not
   merely links or dates: stale/missing facts, contradictions, technical diagrams,
   component names, and parameters. Cover all affected technical material, not
   just Changelog or the latest PR.
3. If **Wiki or website** changes are needed, before editing tell the user:
   - the exact page/section that conflicts with solution documentation;
   - the behavior supported by code and where solution documentation describes it;
   - exact proposed text/replacements, or specific diagram changes;
   - which destination needs changes and who may apply them.
   Obtain explicit approval. A publication request, changelog approval, or code
   acceptance does not approve Wiki/website documentation edits.
4. Apply approved changes and recheck the result. **Only local agents may edit
   the website.** A cloud agent may inspect it and prepare proposals, but must
   not edit website sources, create a PR containing those edits, deploy it, or
   bypass this restriction through another tool. Hand approved text and affected
   sections to a local agent; do not claim completion without confirmation.
   Wiki edits also require approval, but the local-only restriction applies to the website.
5. If a source is inaccessible, permissions are missing, or local edits are still
   pending, report precisely what remains unchecked or unsynchronized. Reading
   local sources alone does not verify the live page. For material discrepancies
   or an incomplete review, pause publication and request the user's decision;
   do not silently proceed.

Report three distinct results: solution documentation, Wiki, and website, each as
"consistent", "corrected and rechecked", "awaiting approval/local agent", or
"not checked (reason)". This review is separate from Unreleased; the publication
script does not perform it. Save and push documentation changes according to
repository rules; the tree must be clean and the target commit on GitHub must
include them. Do not rebuild merely for documentation. If artifacts do not match
the target code, stop and inform the user.

## Before execution

Complete the documentation review above, then:

1. Read [glass-changelog](../glass-changelog/SKILL.md). Audit all Unreleased content
   against the target commit and last published tag (Step 5). Identify reverted,
   regressed, or changed outcomes. Obtain approval for text changes; do not publish
   with unresolved discrepancies.
2. Use the bundle counter default or specify the release number. It must match existing artifacts,
   not be chosen to bypass an existing-tag error. Do not change versions or rebuild
   just to publish.
3. Confirm Windows checks of the ready, signed bundle were performed. Otherwise
   report the gap and ask for a decision; do not claim verification. The working
   tree must be clean and the target commit available on GitHub.
4. Verify that the approved detailed description, including all important warnings,
   is present on `Changelog-Unreleased.md`. This Wiki page is the only release-notes
   source. Do not prepare a separate summary file or pre-create `Changelog-<version>.md`.
5. Windows PowerShell 5.1+, Git, and authenticated GitHub CLI with release/Wiki
   write access are required. If access is unavailable, stop; do not request secrets in chat.

## Execution

See the [complete bundle publication commands](../../../GlassSetup/docs/release-publish.md#automated-publication-of-a-new-full-bundle):
run `-CheckOnly`, then the same invocation without that flag. Parameters include
`-BuildNumber`, `-PackageDirectory`, and `-TargetCommit`. Full Unreleased content
is copied into the release body without summarization or a 2–5 bullet limit.
The interactive form is `powershell -NoProfile -ExecutionPolicy Bypass -File ...`.

Without `-BuildNumber`, the script reads `Build\GlassBundleBuildNumber.txt` and
prompts once: Enter accepts the displayed version; a typed build/full version
replaces it. Explicit `-BuildNumber` skips confirmation. `-CheckOnly` never prompts
and uses the counter when no number is supplied. There is no later full-tag prompt.
Exception: replacing an existing draft or published release requires a separate
destructive confirmation after all checks; Enter/default refuses deletion.
The script never writes the counter and still rejects artifact/version mismatches.
Review the selected version and use Ctrl+C to cancel before publication.
Defaults are `Build\GlassSetup\Release` for artifacts and HEAD for the commit.

## Do not perform publication steps manually

See [release-publish.md](../../../GlassSetup/docs/release-publish.md) for catalog,
upload-order, and automated-publication details. Do not create drafts/tags with
`gh release create`, upload assets individually, or bypass signatures, versions,
SHA-256, clean-tree, or Wiki checks. Do not build/sign artifacts or start/stop the
platform. Do not move changelog content manually: after publication the script
creates `Changelog-<version>.md`, clears `Changelog-Unreleased.md`, and updates
navigation in one commit. Do not manually overwrite releases, delete tags, or use clobber/force.
The script can replace an existing draft or published release only after a separate
explicit `y` confirmation. Explain that the release and all assets are permanently
deleted before recreation; a later failure can leave no release. Never auto-answer
this destructive prompt without explicit authorization for the exact release.
CheckOnly is not publication and never deletes anything.

## Failures and completion

After any error, first inspect release state on GitHub. Do not blindly repeat
publication: a network failure may occur after the release became public.
If the release is public but Wiki finalization failed, use only the printed
`Complete-GlassChangelog.ps1` recovery command with the **original** Wiki revision.
For Wiki conflicts, inspect changes and obtain approval for manual text corrections;
do not substitute a newer SHA blindly or force-push.

See [recovery instructions](../../../GlassSetup/docs/release-publish.md#completing-the-prerelease-changelog-and-recovery).
Servicing individual assets of an **existing** release is a separate task, not
supported by the new-bundle script. Stop and clarify explicit authorization;
do not automatically apply historical asset-replacement instructions.

Finally report the release link, tag/target commit, check results, Wiki finalization
status, and separate solution/Wiki/website documentation-review results. Remove
only agent-created temporary clones and downloads. Preserve user
artifacts and necessary logs.

## Local execution on Windows

Full Windows execution steps are in the local-only skill:
[glass-release-local](../../../.kilo/skills/glass-release-local/SKILL.md).

## Replacing an existing release

The script resolves drafts by ID through the release list (tag lookup may return
404 for drafts). It checks the new signed artifacts and Wiki text before offering
deletion, rechecks the release snapshot before deleting, and retains Git tags.
An existing tag must point to TargetCommit; otherwise stop rather than retagging.
The version counter is not incremented. New releases must still be newer than
existing ones; an explicitly confirmed replacement may reuse an older version.

If the version Wiki page already exists, replacement uses that page as the notes
source and leaves it and Unreleased unchanged. Otherwise it uses Unreleased and
finalizes Wiki after publication as usual. A version page without a matching release or verified retained tag requires manual
inspection. A retained tag with the correct commit can be reused after failed
recreation, without moving the tag or consuming unrelated Unreleased changes.
After a failure, inspect release state before retrying. Deletion is not atomic
with recreation or upload and has no automatic rollback.
