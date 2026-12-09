# Workflow

## Workflow

**Interaction style: agree on the scope first, then execute.**

1. After receiving a task, the assistant first describes the **change set** — which
   files will be affected and what will change.
2. Begin work **only after explicit confirmation** (“ok”, “go ahead”, “do it”).
3. After each approved change, run available local checks, then **commit and push to
   the current branch before handing the result to the user for testing**. Do not
   wait for separate permission to commit/push or for visual approval. In the final
   report, include the commit hash, push result, checks performed, and anything the
   user still needs to verify. State clearly when Windows/visual verification is
   unavailable; that is not a reason to leave an approved, completed change
   unpublished.

Exception: small, obvious fixes (typos, one-line fixes) may be made without prior
approval when that clearly follows from context.

### Working with files

**Make all changes directly in the working repository**
`D:\VS_PROJECT\DWM\GlassProject\` — do not use worktrees.

**Before implementation**, save originals of files to be changed in a backup folder
**only if the project is not under Git** (no working repository/commits):

```
D:\VS_PROJECT\DWM\GlassProject\_backups\<YYYY-MM-DD_HHMM>\
```
If Git is available (as in this project), **do not** create `_backups/`; use
`git diff`/`git checkout`/`git stash` to roll back.
The backup directory mirrors the repository structure, for example:

```
_backups\2026-03-14_1530\
  GlassCore\src\Subsystems\Animation.cpp
  WndCompat\Popup\ComboLBox\ComboBoxSubclass.cpp
```

**Build** from the main repository:

```bat
"C:\Program Files\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\MSBuild.exe"
  GlassProject.sln /p:Configuration=Debug /p:Platform=x64
```

Use the build output directory specified in the project's `.vcxproj`. Do not build
to an output directory inside the project folder. This lets the user launch the
Visual Studio debugger and verify the result immediately, and roll back if needed
by copying originals back from `_backups\`.

**Only the user starts/stops the platform and runs tests**; the assistant does not
invoke start/stop or unload DLLs on the user's behalf. See [build.md](build.md).

### Encoding of new files

After **each creation** or full overwrite of a text file, immediately verify that
the on-disk encoding is **UTF-8 without BOM**, not UTF-16. If the file starts with
`FF FE` or the tool reports “binary”, fix it immediately; it is safer while the
file is empty or short. Details: [file-encoding.md](file-encoding.md).

### Temporary scripts and repository hygiene

Do not create one-off `.py`, `.ps1`, or `.bat` scripts in the solution root or
source directories (`GlassCore/`, `WndCompat/`, `.cursor/skills/`, etc.) to work
around encoding or automate tasks. Assistant one-off scripts belong only in
**`.claude/tmp/`** and must be **deleted** after use. Permanent project utilities
belong in **`tools/`** or **`scripts/`**. Details:
[repo-hygiene.md](repo-hygiene.md).
