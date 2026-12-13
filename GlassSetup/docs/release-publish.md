# Publishing a GlassPlatform release

Instructions for an agent when the user asks to publish an already-built bundle or
individual files. Manual build, signing, and Windows gates are in the
[release checklist](release-checklist.md). Version semantics are in
[msi-product-versions.md](msi-product-versions.md). Signing is covered by
[docs/signing.md](../../docs/signing.md).

## Required rules for AI agents

- A local agent publishes a **new full bundle only with the standard script**:
  [glass-release](../../contributing/skills/glass-release/SKILL.md). Do not recreate
  the draft, uploads, and release manually by following sections of this guide.
- Before each release, first compare the solution's technical documentation with
  the code and update it; then use it to verify the Wiki documentation and the
  site's [Documentation page](https://glass-platform.ru/docs.html). Show the user
  discrepancies and exact proposed Wiki/site changes and obtain agreement **before
  editing**. Only local agents edit the site; a cloud agent is limited to review
  and proposals. Do not report unavailable sources or pending edits as verified;
  if reconciliation is incomplete, pause the release and ask the user how to
  proceed. The glass-release skill above contains the detailed procedure and
  report format. The script does not perform these checks.
- All agents maintain Unreleased according to
  [glass-changelog](../../contributing/skills/glass-changelog/SKILL.md). After bug
  fix/refactor acceptance and when preparing a merge, propose the final text to the
  user; do not change the Wiki until the exact text is explicitly approved.
- Before **every** publication, compare the entire changelog with the latest
  published tag and target commit. Cancelled, regressed, or changed results must
  not be published as previous promises. Agree on the full changelog text and corrections in
  advance. The script checks structure, not whether descriptions are true.

The instructions below for individual files/manual operations are technical
reference and recovery guidance, not an alternative path for routine publication.
Replacing assets in an old release requires separate explicit permission; stop if
in doubt.

The catalog script only reads files and writes `version.json`. It does not upload
to GitHub.

## When to use

- “Publish the installer”, “publish the packages”, “replace files in the release”;
- a new bundle, when the user explicitly asks to release it and the bundle number
  is already in the build.

Do not start or stop the platform. Do not terminate processes. Do not start a new
build: publish files the user has already built and signed. Commit/push follows the
current AGENTS.md rules; permission to send code does not grant permission to
publish a release or make unapproved Wiki changes.

## Publication destination

| | |
|---|---|
| Repository | `musicstashall/GlassPlatform` |
| File directory | `Build\GlassSetup\Release\` |
| Our files | `Glass-x64.msi`, `Glass-x86.msi`, `GlassSettings-x64.msi`, `GlassSettings-x86.msi`, `OpenGlassResources-x64.msi`, `GlassSymbols-x64.msi`, `GlassSymbols-x86.msi`, `GlassSetup.exe`, `version.json` |

Official OpenGlass and SecureUxTheme installers are not included in this directory
or the release asset list. Release notes link to their authors' releases.

As long as the user says the bundle version is unchanged, keep the existing tag and
title. Get them from the current GitHub release, not the next available number. Do
not run a Release|x64 build just to get the next bundle number.

Create a new tag only when the user directly asks to release a new bundle. If
`gh release create` reports that the tag already exists, do not create the release
again. `gh release view --json` has no `isLatest` field; use `gh release list` for
the release list. Delete an old release only on direct request.

## Which version to use

| Location | Version source |
|---|---|
| Release title and first line of notes | GlassPlatform bundle version, matching the tag: `GlassPlatform 2.0.0.0115` |
| `GlassSetup.exe`, `setup` and `setupPackage.version` fields | Numeric EXE FileVersion (`FileMajorPart`…`FilePrivatePart`), not ProductVersion |
| `Glass-x64.msi`, `Glass-x86.msi` | MSI ProductVersion |
| `GlassSettings-*.msi` in the release-notes table | `payloadVersion`: FileVersion of `GlassSettings.exe` from the MSI File table. x64 and x86 may differ. Do not put MSI ProductVersion in this cell. |
| `OpenGlassResources-x64.msi` | MSI ProductVersion |
| `GlassSymbols-x64.msi`, `GlassSymbols-x86.msi` | MSI ProductVersion; in a full bundle it matches the platform build number |

Do not edit `version.json` manually. Equal file size does not prove the catalog is
unchanged: version and hash strings have the same length.

## Building Setup changes x86 packages

The solution build for `GlassSetup` runs as Release|x86 and rebuilds Win32
dependencies, including `Glass-x86.msi` and `GlassSettings-x86.msi`. A request to
publish only the installer does not change that. Before generating the catalog,
compare SHA-256 for every local MSI with the already uploaded file. Upload any
changed signed MSI to the same release. Otherwise Setup rejects the package after
download: `MSI SHA-256 differs from release metadata (23)`.

An MSI hash may change while the `GlassSettings.exe` FileVersion stays the same.
Update the Settings number in the release notes only when `payloadVersion` changes.

## Signing

Before upload, compare the signing thumbprint for each of our files with the table
in [docs/signing.md](../../docs/signing.md). Do not publish `NotSigned` or
`HashMismatch`. `UnknownError` caused by an untrusted self-signed root is acceptable
when the thumbprint matches; this is documented in the signing guide. On the
publisher's machine, signing usually reports `Valid`.

## Catalog

Run the command in the current PowerShell session. Passing a single quoted
`-Products` argument through `powershell -File` breaks `ValidateSet`.

Full catalog of seven MSIs and Setup, when all these files are in
`Build\GlassSetup\Release\` and those exact bytes are to remain in the release:

```powershell
& .\GlassSetup\scripts\New-ReleaseCatalog.ps1 -ReleaseTag v<bundle> -IncludeSetup `
  -Products platform64,platform32,settings64,settings32,openglassResources,symbols64,symbols32
```

Specify `openglassResources`, `symbols64`, and `symbols32` explicitly: without
`-Products`, the catalog contains only four products. Generate the catalog after
signing and from the files that will be uploaded. Do not keep the new Setup hash
with MSI hashes from the previous publication if local MSIs have changed.

If the full set is not available locally and only part of the published catalog is
changing:

```powershell
& .\GlassSetup\scripts\New-ReleaseCatalog.ps1 -ReleaseTag v<bundle> -IncludeSetup `
  -BaseManifest <previous version.json> -Products <ids of changed products>
```

`-BaseManifest` preserves the other entries. Do not omit a product that remains in
the release.

After generation, compare `setupPackage.sha256` with `GlassSetup.exe` and each
entry's `sha256` with its MSI. A script error, including rejection of a stale
Resources MSI, stops publication. Do not assemble a replacement catalog manually.

## Upload order

1. Read local sizes, timestamps, SHA-256, signatures, and versions.
2. Read the release:
   `gh release view <tag> --repo musicstashall/GlassPlatform --json name,tagName,assets,body`.
   In PowerShell, pass `--jq` expressions in single quotes.
3. Do not upload a file with the same SHA-256 again. Upload a different file only
   if its signature passes the rule above. If a file is missing or its signature
   fails, stop and tell the user what is missing.
4. Generate the catalog as described above.
5. Upload changed MSIs and `GlassSetup.exe`:

```powershell
gh release upload <tag> <files> --clobber --repo musicstashall/GlassPlatform
```

6. Update release notes if Setup FileVersion or `payloadVersion` changed. Put a
   draft only in `.claude/tmp/` and remove it after `gh release edit`. Do not change
   the title when the bundle is unchanged. Preserve the notes; change only numbers
   that actually changed. Use these external-product descriptions:

`OpenGlass` — uses the official installer from the [author's release](https://github.com/ALTaleX531/OpenGlass/releases/latest).

`SecureUxTheme` — uses the official installer from the [author's release](https://github.com/namazso/SecureUxTheme/releases/latest).

7. Upload `version.json` last, using `gh release upload --clobber` as well.
8. Download the uploaded files and `version.json` to a separate `.claude/tmp/`
   directory and compare SHA-256 with local files. Matching size without a hash is
   not verification. Delete temporary copies and the notes draft.
9. Respond with the release URL, list replaced files, and list versions that did not
   change. If Setup was already open, close and relaunch it: a running process keeps
   its old catalog snapshot, and retrying the download button does not refresh it.

Uploading `version.json` before new MSIs causes error 23 again. To recover, upload
the files, regenerate the catalog from those bytes, and upload `version.json` last
again.

## Which files to upload

| Request | Compare and upload |
|---|---|
| Full bundle | Seven MSIs, `GlassSetup.exe`, then `version.json`. Create a new tag only if the user is releasing a new bundle. |
| Setup only, all MSIs match GitHub | `GlassSetup.exe`, then `version.json`. Notes: new FileVersion. |
| Setup after a solution Win32 build | Setup and every MSI whose SHA-256 changed. Usually both x86 MSIs. Do not re-upload x64 or Resources while hashes match. |
| One product, e.g. Resources | That signed MSI and a catalog with all seven IDs. Re-upload other files only if their hashes differ. |

For every case, upload `version.json` after the packages and installer.

## Automated publication of a new full bundle

`GlassSetup/scripts/Publish-GlassBundle.ps1` runs **on Windows** from a local clone
with Git and GitHub CLI (`gh`, authenticated through `gh auth login`). It does not
build, sign, or install products. Build and sign the bundle first, run Windows
tests from the [release checklist](release-checklist.md), save changes, and push
the commit to GitHub. Keep the detailed history only in
[Wiki → Changelog](https://github.com/musicstashall/GlassPlatform/wiki/Changelog),
which is now only an index. Unreleased changes belong on the separate
[Unreleased](https://github.com/musicstashall/GlassPlatform/wiki/Changelog-Unreleased)
page (`Changelog-Unreleased.md`), after the single `<!-- Unreleased -->` marker.
The section must contain a nonempty description, not just subheadings/comments.
Do not create the new version page in advance; the script creates it after
publication. Retain significant compatibility warnings in Unreleased: its full
validated content becomes the release description, with headings and bullets
preserved. There is no separate summary file and no fixed bullet-count limit.
There is no root CHANGELOG file; the README links to the Wiki index.

Interactive run: the default version is read from `Build\GlassBundleBuildNumber.txt`
(the bundle counter, not a per-project `BuildNumber.txt`). Press Enter to accept
or type a replacement build, such as `136` or `2.0.0.0136`, and press Enter.
Ctrl+C cancels. This is the only prompt for a new release; after checks, publication proceeds without
requiring the full tag again. The counter file is never changed by publication.
A missing/invalid counter fails with a clear error; provide `-BuildNumber` explicitly
for an existing signed bundle when the local counter is unavailable.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\GlassSetup\scripts\Publish-GlassBundle.ps1
```

Check without uploading to GitHub:

```powershell
.\GlassSetup\scripts\Publish-GlassBundle.ps1 -BuildNumber 134 -CheckOnly
```

By default, files come from `Build\GlassSetup\Release`, and the tag points to the
current `HEAD`. Other paths and a commit can be specified explicitly:

```powershell
.\GlassSetup\scripts\Publish-GlassBundle.ps1 -BuildNumber 2.0.0.0134 `
    -PackageDirectory D:\Releases\0134 -TargetCommit <full-commit-hash>
```

An explicit `-BuildNumber` skips interactive confirmation entirely. `-CheckOnly`
never prompts: it uses the explicit number or the bundle counter and never publishes.

The entered number does **not** change file versions. Glass, GlassSettings, and
Symbols MSI versions must numerically match it; Resources and Setup FileVersion
are checked/read independently. All seven MSIs and `GlassSetup.exe` are required.
The script verifies signatures with the existing `Invoke-GlassSign.ps1` and the
pinned thumbprint from `docs/signing.md`. When the official certificate changes,
update the script's thumbprint together with the documentation.

Before upload, the script reads the current Wiki through a temporary Git clone,
checks nonempty Unreleased for a new release, or uses the existing version page
when replacing/recreating the matching release,
and reports the verified Wiki revision and a recovery command. A missing
page/section, access error, or empty/invalid Unreleased content stops publication before creating a
draft. `-CheckOnly` does not change the Wiki or releases.

Release notes contain the full checked Unreleased description, including warnings,
a link to the version's Wiki page, and a comparison with the highest published
bundle version preceding the new one (not API response order). The script does not
select key points, truncate the description, or read a local summary file. The
package-version table is not generated; exact versions and hashes remain in
`version.json`. The script shows the complete prepared notes. It creates a **draft**, uploads eight files and then
`version.json`, downloads them back, verifies SHA-256, and only then publishes the
release as Latest. OpenGlass and SecureUxTheme installers are not uploaded to our
bundle; links to the authors' official releases remain in the notes. Do not
attribute third-party product changes to the platform. File snapshots and
verification downloads are temporarily stored in `.claude/tmp/` and removed on
completion.

### Completing the prerelease changelog and recovery

Only after successful publication (`--draft=false`) does the script call
`Complete-GlassChangelog.ps1`: it creates `Changelog-<version>.md` from the
verified Unreleased, clears `Changelog-Unreleased.md`, and adds links to
`Changelog.md` and `_Sidebar.md`. All four files are pushed in one commit; old
version pages are not changed. The index and sidebar must contain exactly one
`<!-- releases -->` marker; do not remove it. Example release link:
`https://github.com/musicstashall/GlassPlatform/wiki/Changelog-2.0.0.0134`.
The commit author comes from the current clone's Git identity. Wiki write access is
required. The script does not use force-push.

GitHub Release and Wiki cannot be updated in one transaction. If the release is
published but the Wiki update fails, **do not run publication again**: the release
already exists. Use the command printed before publication with the original Wiki
revision:

```powershell
.\GlassSetup\scripts\Complete-GlassChangelog.ps1 -BuildNumber 2.0.0.0134 `
    -ExpectedWikiRevision <full-Wiki-hash-from-publication-output>
```

The command checks that the public release exists and that the Wiki is at the exact
original revision. Retrying after the move has already completed is safe. If the
Wiki changed, including a concurrent edit during push, the command stops without
overwriting entries. Check the original Unreleased through Wiki history, manually
move only the released changes to the separate version page (updating index/sidebar
links), and leave new changes in Unreleased. Do not substitute a new hash without
checking; otherwise unpublished changes could be attributed to the release. Before
publication or if upload/file validation fails, Unreleased remains untouched. If
the publication command returns a network error, first check GitHub to see whether
the release became public; do not blindly retry.

The script never moves or deletes Git tags. New-release versions must be newer
than existing releases. If an error occurs after creating the draft, it remains on
GitHub for review; a retry detects it and offers deletion only after explicit
confirmation. If the final publication command ends with a network error, also
check whether the release is already public. The script never deletes a Git tag.
`-CheckOnly` performs local checks and GitHub read requests, but creates no tag or
release and uploads no files. The script does not replace manual Windows
acceptance.

The catalog generator runs in a separate Windows PowerShell process launched by
the publication script; when it exits, MSI COM handles are released before the
temporary directory is deleted. A nonzero generator exit stops publication. If
another process (for example, antivirus) still holds temporary files, cleanup
failure is reported as a warning with the folder path and does not replace the
result of the main operation. The leftover folder can be removed after the files
are released.

### Upload progress display

Uploads require `curl.exe` (included in modern Windows; checked before release
creation). Before each of the nine files, the script prints its number, name, and
size; curl then shows live transfer progress for the **current file**, not an
estimated percentage based on package count. `version.json` is sent last. In a
regular PowerShell console the indicator updates in place; redirected output may
look different. The verification download is announced as a separate stage; its
percentage is not shown.

GitHub CLI remains responsible for authentication and release management. The
token is passed to curl through standard input configuration, not process arguments
or a file. An HTTP/transfer error stops publication and leaves the draft. The
version is set only in the release title; the description starts with the changes
section, without a duplicate GlassPlatform heading.

### Testing release-note generation

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\GlassSetup\tests\release_notes_tests.ps1
```

The test checks full Unreleased content, warnings, long descriptions, validation, version-page/navigation creation,
empty/duplicate sections, pages, links, warnings, and Unicode without network or
publication. Portable source-contract checks:
`python3 GlassSetup/tests/publish_bundle_contract_test.py`. These do not replace a
real `-CheckOnly` run on Windows with signed MSIs.

### Offline version-selection test

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\GlassSetup\tests\publish_version_tests.ps1
```

This checks numeric/full-version normalization, bounds, missing/invalid bundle
counters, and read-only counter access. Source-contract tests additionally check
that only one prompt exists and is skipped for explicit numbers and CheckOnly.
The interactive Enter/override flow still requires validation on Windows.

### Confirmed replacement of a draft or published release

If the selected version already has a draft or published GitHub release, the
script reports its URL, draft state, and asset count. It validates the new signed
bundle, versions, Wiki notes, and hashes before requesting deletion. Answer `y`
to delete that release **and all its assets** and continue normal publication;
Enter or any other answer cancels without deleting. Explicit BuildNumber does not
waive this destructive confirmation. CheckOnly reports the replacement candidate
but never asks for deletion and never deletes, uploads, or publishes anything.

Deletion is irreversible and is not atomic with creation/upload. If a later step
fails, the old release and assets are not automatically restored. A subsequent
run must inspect the new draft/release state first. The script rejects changes
to the release snapshot between validation and deletion. A network error during
deletion may leave remote state uncertain; inspect GitHub before retrying.

Git tags are retained. If a tag exists, it must resolve to the selected TargetCommit;
the script refuses to move/delete a mismatched tag. A retained tag without a release may be reused only when its commit matches, which
allows retry after deletion followed by failed recreation. A replacement may reuse its existing version, including
an older published version; comparison links still use the preceding published version. Replacing an older
version does not mark it Latest when a newer published numeric bundle exists.

For a matching release with an existing Wiki version page, that page supplies the
full notes; the page and Unreleased remain unchanged. If no version page exists,
Unreleased remains the source and is finalized after publication. A version page
without a matching release or verified retained tag is not silently consumed. Draft lookup uses the release
list and numeric ID because GitHub tag lookup can return 404 for an unpublished draft.

### Draft creation response

Creation uses `POST /repos/{owner}/{repo}/releases` and obtains the numeric release
ID directly from that response, not from a subsequent list or tag lookup. This
avoids depending on list freshness immediately after a same-tag deletion/recreation.
Before uploading assets, the script validates the ID, exact tag, target commit,
and boolean draft state. A malformed or mismatched response stops uploads and
leaves remote state for inspection; never retry creation blindly after an API error.

Offline validation test (Windows PowerShell):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\GlassSetup\tests\release_creation_tests.ps1
```

The test covers valid IDs, mismatched identities, non-draft responses, missing
fields, numeric overflow, and malformed JSON. It does not perform publication.

### Console language and encoding

Publication prompts, progress, warnings, and explicit errors in the publisher and
its version, creation-response, notes, and Wiki-finalization helpers are Russian.
These five scripts use UTF-8 with BOM so Windows PowerShell 5.1 decodes Cyrillic
correctly; preserve the BOM when editing. Comments and documentation remain English.
Release content still comes from Wiki without translation. GitHub CLI, Git, curl,
other child tools, and PowerShell/.NET runtime diagnostics retain their own language.
Deletion confirmation still requires `y`; Enter refuses deletion.
