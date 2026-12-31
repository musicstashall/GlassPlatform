# `.glassproj` project format and the studio workspace

This is the contract of the project file the studio reads and writes, and of the
scratch space the studio keeps next to it. It is the file-level source of truth for
`Services/Project/*`; `GlassSetup/tests/studio_projects_contract.py` checks that the
constants below still match the code.

## 1. Archive layout (format v2)

A project is a plain zip archive with the extension `.glassproj`. Nothing is
encrypted, nothing is signed, and no path is absolute.

| Entry | Content |
| --- | --- |
| `project.json` | Manifest: `format`, `version`, `targetExe`, `targetArch`, `createdUtc`, `studioVersion`, `name` |
| `tree.json` | Window map snapshot: `format`, `version`, `targetExe`, `targetArch`, `capturedUtc`, `nodes[]` |
| `traces/<id>.<mode>.trace` | One stored trace of the window-map node `<id>` in capture mode `<mode>` |
| `patches/<name>` | Patch document owned by the patch store (it names them `<name>.glasspatch`); the archive only carries it |
| anything else | Preserved verbatim and written back on save |

`format` is `GlassStudio.Project` for the manifest and `GlassStudio.Tree` for the
snapshot; both carry `version: 2`. A file whose format or version differs is
refused as a whole instead of being partially imported.

Capture modes and their file names: `0 default`, `1 hover`, `2 scroll`,
`3 select`, `4 custom`. Any other name under `traces/` makes the project invalid,
so a mode is never guessed. Trace entries are flat: nested directories below
`traces/` belonged to v1 and are rejected.

Node ids are ASCII letters and digits plus `_` and `-`, at most 64 characters.
Everything that addresses a node (trace file names, patch file names, map
entries) uses the id, never HWND, sibling index or window path: the first dies
with the target process and the second moves on every recapture.

## 2. Window map (`tree.json`)

A node is `{id, parentId, class, title, controlId, isPopup, style, exStyle,
left, top, right, bottom}`. The array is in traversal order, so a parent always
precedes its children; the tree in the UI is rebuilt from `parentId`.

Matching a live window tree to the map is positional inside groups with the key
`(normalised class, controlId)`. `title` is deliberately not part of the key: it
changes from document to document. A matched window keeps the stored id and with
it the trace history; a new window gets a fresh id; a record without a live
counterpart stays in the map as dead and is restored for offline display only.
Class names are normalised exactly like the platform's
`WndCompat::NormalizeWindowClass`, otherwise the same window would get two
identities.

Handles are not part of the map, and that is a rule rather than a gap: a window
handle dies with its process and the system recycles the value for unrelated
windows, so an archive that stored one would point at somebody else's window on
the next run. Handles exist only in the live tree held in memory; the map is
refreshed with the titles, styles and rectangles of the windows that matched,
under their stored ids. The only handles anywhere are `targetHwnd` in a `.trace`
header and `mainWindow` in the session card of the working copy, and both are
diagnostic: the binding of a trace is `windowId`, and the session card names the
studio's own window, never the target's.

A project is bound to one executable, and one executable may show several
top-level windows (two Explorer folders, two WinUI windows). A snapshot currently
describes a single window; the multi-window design — a synthetic `windowKey` per
window group, one-to-one group matching, a forest in the tree and format v3 — is
specified in [WindowGroupsPlan.md](WindowGroupsPlan.md).

## 3. Trace files (`traces/<id>.<mode>.trace`)

A trace file is `magic` (little-endian `0x31545347`, the bytes `GST1`), the length
of the JSON header, the header itself in UTF-8, then the body: a deduplicated
string table followed by fixed-size 148-byte records. The binary body exists
because a 300 000-entry custom trace would cost roughly 120 MB as JSON while the
binary form is four to five times smaller and needs no intermediate DOM.
JSON export stays an explicit user command (`TraceJsonExporter`).

Version 2 added the 24-byte "before the call" tail (`pre0`, `pre1`, `arg0`,
`preFlags`); version 3 added a fourth string-table index for the record's theme
class, so the class of an `hTheme` row survives a saved trace. A version 2 file
keeps 144-byte records, a version 1 file 120-byte ones; both still open, with the
theme class empty. New files are always written as the current version.

The header carries `format: GlassStudio.Trace`, `version: 3`, the capture mode,
the time anchor (`capturedUtc` plus `captureTick64`), the collection branch
(`probe` or platform patch `session`), the target identity, the probe API mask, the
`windowId` that binds the trace to the map, and the entry and thread counts. The
time anchor is mandatory: without it the time column drifts after loading.
Without a valid magic the whole project is refused.

## 4. Size and safety limits

| Limit | Value |
| --- | --- |
| Entries per archive | 100 000 |
| One entry | 512 MiB |
| Archive total | 2 GiB |
| `project.json` / `tree.json` | 64 MiB |
| Records per trace | 1 000 000 |

Loading refuses, with the entry name in the message: an entry with a backslash,
an absolute or drive-qualified name, an empty, `.` or `..` segment, a segment
ending in a dot or a space, a duplicate name, and an archive over the limits.
Saving writes `<file>.write.<pid>.<tick>.<count>` next to the target and moves it
over the target, so a failed save never leaves a half-written project. The
temporary file is deleted in every path.

## 5. Working copy

The studio never edits the archive in place. It unpacks it into
`%TEMP%\GlassPlatform\GlassUIStudio\<pid>\`:

| Path | Content |
| --- | --- |
| `session.lock` | Held exclusively for the lifetime of the instance |
| `session.json` | Instance card: `pid`, `ownerStartTicks`, `arch`, `studioVersion`, `projectPath`, `mainWindow` |
| `project\` | Baseline unpacked from the archive |
| `draft\` | Overlay with unsaved changes, same layout as the baseline |
| `free\<exe>.<arch>\` | Draft of a free analysis that has no project yet |

The `<pid>` level is not optional: several instances may run at once, and two of
them looking at the same target would otherwise share one draft. Reads show the
draft on top of the baseline, so a node with a trace only in the draft is marked
unsaved. Saving merges both layers, then rewrites the archive.

A save into the file the project was opened from does not reopen the project, so
it also rebases the working copy: the bundle it just wrote is unpacked over
`project\` and `draft\` is emptied (the directory stays, the dot goes). The
baseline is therefore the archive again, no file is left marked unsaved, the
view index and the node marks are recomputed, and the shown tree, the selection
and the loaded trace stay as they were. A save-as needs no rebase of its
own — it binds the written file by opening it, which unpacks a fresh baseline
and drops the draft.

`session.json` is what makes a second double-click cheap: `StudioInstanceRouter`
scans those directories, ignores records of dead processes and of reused pids
(start time mismatch), asks the live instance to activate its window and exits
without creating a workspace of its own. A stale card therefore never blocks
opening the same project.

For the same reason the arch and exe name, not the window titles, key a free
draft: the draft belongs to a target build, not to one of its windows.

## 6. Sweep on start

Every start scans `%TEMP%\GlassPlatform\GlassUIStudio\` before taking its own
root. A directory whose card names a dead or reused process is removed; a live
one is kept; a directory that belongs to something else is kept and reported.
The result is logged as `workspace sweep: removed=… kept=… failed=… scanned=…`
with one line per decision, and the sweep never deletes a live instance's root.

## 7. Registry entries

| Key | Purpose |
| --- | --- |
| `HKCU\Software\StanislavKa\GlassPlatform\GlassUIStudio` | Settings, window placement, `RecentProjects`, HUD owner record |
| `...\GlassUIStudio\RecentProjects` | `REG_MULTI_SZ`, newest first, no duplicates, at most 10 |
| `HKCU\Software\Classes\GlassPlatform.StudioProject` | Per-user ProgID for `.glassproj`, default icon `Assets\glassproj.ico` |

Opening a project from the shell goes through the ordinary command line
(`"<exe>" "%1"`), which means a running studio still takes the file over instead
of a second copy being started. Association is per user, never elevated, and only
the studio's own entries are ever removed.

## 8. Stability rules

- An entry the studio does not know is written back unchanged. A newer studio may
  add entries without breaking this one, and a save by this version loses nothing.
- Unknown *fields* inside `project.json` and `tree.json` are not preserved (the
  serialiser uses a source-generated model, which is required by the trimmed
  release build); new fields must therefore be additive with defaults, as `style`
  and the rectangle were added to v2 nodes.
- The archive is only written through `StudioProjectFormat.TrySave`: validation
  happens before the temporary file is created, so a rejected bundle leaves the
  previous file untouched.
