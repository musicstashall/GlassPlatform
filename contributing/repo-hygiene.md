# Repository hygiene

The repository contains source, build files, and documentation. The assistant must
not leave work artifacts in the project tree.

## Where files belong

| Purpose | Path |
|---|---|
| Source, projects, documentation | `GlassCore/`, `WndCompat/`, project READMEs and `docs/`, solution root |
| Backups before edits | `_backups/<YYYY-MM-DD_HHMM>/` |
| **One-off assistant scripts** | **`.claude/tmp/`** |
| Permanent repository utilities | `tools/`, `scripts/` (as requested by the user) |
| Scripts outside the repository | `%TEMP%` / `$env:TEMP` |

## Required for assistants

1. Do **not** create `_tmp*.py`, `write_*.py`, or `.ps1` files in the `GlassProject/`
   **root**, `GlassCore/`, `WndCompat/`, `.cursor/skills/`, etc.
2. One-off scripts in the repository belong only in `.claude/tmp/` (for example,
   `fix-encoding-2026-06-01.py`).
3. **Delete** the script and all temporary artifacts it creates **immediately after**
   use.
4. State in the task report that temporary files were removed (if any were created).
5. Do not commit one-off scripts.

## Before merging

Clean the branch before every merge, without waiting for a reminder. Exception: a
PR containing only documentation, skills, and other non-code changes is merged on
the user's first request without writing a changelog entry or separately asking to
approve the absence of one. Evaluate the entire diff; behavior changes and mixed
PRs are not covered by the exception. Cleanup and checks are still required.
For other PRs, after the work is accepted and before merge, propose and obtain
approval for Unreleased text using [glass-changelog](skills/glass-changelog/SKILL.md).
Do not clutter the changelog with cleanup, documentation, or internal work. Merge
authorization does not approve changelog text.
Full checklist: [AGENTS.md](../AGENTS.md#обязательная-подготовка-перед-каждым-слиянием).
Check both the committable diff and ignored artifacts created by the assistant:
temporary previews, scripts, plans, and step logs. Documentation should describe
the final behavior, not the assistant's sequence of work. Remove temporary
diagnostics; keep required production logs and security checks.

## Example

```bat
mkdir .claude\tmp 2>nul
python .claude\tmp\convert-md-utf8.py
del .claude\tmp\convert-md-utf8.py
```

Alternatively, use a one-line `python -c "..."` without a file in the repository.

## Do not

- Leave scripts in the root or next to source files.
- Duplicate utilities in `tools/` without a request.
- Create helper files in `.cursor/skills/` (only `SKILL.md` belongs there).

## Related

- [file-encoding.md](file-encoding.md)
- [workflow.md](workflow.md)
