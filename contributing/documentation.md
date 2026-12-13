# Documentation standard

## Language and scope

**Conversation with the user is in Russian. Documentation is written in English.**
These are independent requirements. The language of a request or an existing file
never overrides the documentation language.

Use English for new or rewritten prose in technical documentation, READMEs,
architecture documents, agent instructions and `SKILL.md` files, Wiki documentation,
and website documentation. This applies to local and cloud agents alike.
Do not silently translate product UI resources: localization is a separate concern.

Read this standard **before creating or editing documentation**. Do not wait until
merge preparation. Follow [glass-merge](skills/glass-merge/SKILL.md) for PRs/merges
and [glass-release](skills/glass-release/SKILL.md) for publication.

## Existing documents and authorized editing

- Write added or substantively rewritten passages in English, even in a legacy
  non-English document. Do not imitate the language of adjacent legacy text.
- Do not bulk-translate unrelated existing content. A task-specific correction
  does not authorize translation of the entire repository or frozen documents.
- Preserve behavior, facts, warnings, commands, paths, identifiers, markers, and
  existing URL anchors during translation. Translating a link label must not break
  a target whose heading has not been translated.
- Wiki text changes require exact-text approval. Website changes require approval
  and may be applied only by local agents. This standard grants no new edit,
  deployment, merge, publication, or frozen-area permissions.

## Legitimate non-English content

Literal localized UI strings, user-approved quotations, historical names, source
paths, identifiers, existing URL anchors, and realistic code examples may retain
non-English text when changing it would misrepresent the source or break behavior.
Explain non-obvious exceptions in English. Do not use quotations, code fences, or
inline code to disguise ordinary non-English documentation prose.

Existing historical content outside the current diff is not a language-check
failure. A new entry is not historical content merely because it discusses an
older release.

## Before commit and before merge

1. Identify all documentation files changed by the task, including agent skills.
2. Review added/rewritten prose for English and meaning. UTF-8 validates encoding,
   **not language**. Check facts, links, and consistency separately.
3. Run the helper from the repository root:

   ```bash
   python3 contributing/check_documentation.py
   ```

   It compares the working tree to HEAD and includes non-ignored untracked files.
   After committing, or when reviewing the full PR, specify its merge-base SHA:

   ```bash
   python3 contributing/check_documentation.py --base <merge-base-sha>
   ```

   This compares that baseline with the current working tree, including committed
   and uncommitted changes. Use the actual PR merge base, not just the last commit.
4. Review each finding. Correct documentation prose, or retain a justified literal
   exception. If needed, put `<!-- doc-language: allow REASON IN ENGLISH -->` directly
   before the one exceptional line. Do not use broad file-level suppressions.
5. Report the changed documentation scope, language-review/check result, and any
   exceptions or inaccessible sources. Do not claim a local/Wiki/website check
   when only repository files were inspected.

The helper checks added lines in Markdown, reStructuredText, and documentation
text/HTML files. It flags Cyrillic prose and invalid UTF-8, excluding fenced code,
inline code, URLs/link destinations, HTML tags/comments, and explained single-line
exceptions. It is a heuristic, **not proof of English grammar or factual accuracy**;
other languages written in Latin characters can evade it. Review remains mandatory.
The helper does not replace `git diff --check`, tests, or approval gates.
It is not installed as a hook or required GitHub check by this change.

## Local shared-skill connections

Local-only directories may be symlink entry points and are intentionally ignored.
Do not remove them from `.gitignore`, recreate them from the cloud, or infer that
a local instruction does not exist just because it is absent from a cloud clone.
A local agent must verify that shared-skill links resolve to the current canonical
tracked files, and report stale or conflicting language instructions for correction.
Cloud agents read the tracked standard directly and explicitly report that local
symlink targets could not be verified. Never claim to have completed that audit
without access to those targets.
