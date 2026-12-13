#!/usr/bin/env python3
"""Check added documentation lines for Cyrillic prose; not a language detector."""
import argparse
from pathlib import Path
import re
import subprocess
import sys

CYRILLIC = re.compile(r"[\u0400-\u052f]")
HUNK = re.compile(r"^@@ -\d+(?:,\d+)? \+(\d+)(?:,\d+)? @@")
ALLOW = re.compile(r"^\s*<!-- doc-language: allow (.+?) -->\s*$")


def git(*args):
    return subprocess.check_output(['git', *args])


def is_documentation(path):
    p = Path(path)
    return (p.suffix.lower() in ('.md', '.markdown', '.rst') or
            (p.suffix.lower() in ('.txt', '.html', '.htm') and
             any(part.lower() in ('docs', 'documentation') for part in p.parts)))


def added_lines(diff):
    """Return new-file line numbers, excluding diff metadata and removed lines."""
    result = set()
    number = None
    for line in diff.splitlines():
        match = HUNK.match(line)
        if match:
            number = int(match[1])
        elif number is not None:
            if line.startswith('+'):
                result.add(number)
                number += 1
            elif line.startswith(' '):
                number += 1
            elif line.startswith('diff --git'):
                number = None
    return result


def findings(text, changed):
    """Use the whole file for fence/comment context but inspect only added lines."""
    fence = None
    comment = False
    allow_next = False
    result = []
    for number, original in enumerate(text.splitlines(), 1):
        line = original
        fence_match = re.match(r'^\s*(`{3,}|~{3,})', line)
        if fence_match:
            token = fence_match[1]
            if fence is None:
                fence = token
            elif token[0] == fence[0] and len(token) >= len(fence):
                fence = None
            allow_next = False
            continue
        if fence is not None:
            continue
        allowed = allow_next
        allow_next = False
        directive = ALLOW.match(line)
        if directive and not CYRILLIC.search(directive[1]) and re.search(r'[A-Za-z]', directive[1]):
            allow_next = True
        # Strip multiline comments without discarding prose after a closing tag.
        clean = ''
        while line:
            if comment:
                end = line.find('-->')
                if end < 0:
                    line = ''
                else:
                    line = line[end + 3:]
                    comment = False
            else:
                start = line.find('<!--')
                if start < 0:
                    clean += line
                    line = ''
                else:
                    clean += line[:start]
                    line = line[start + 4:]
                    comment = True
        clean = re.sub(r'(`+).*?\1', '', clean)
        clean = re.sub(r'\]\([^)]*\)', ']', clean)
        clean = re.sub(r'https?://[^\s<>]+', '', clean)
        clean = re.sub(r'<[^>]+>', '', clean)
        if number in changed and not allowed and CYRILLIC.search(clean):
            result.append(number)
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--base', default='HEAD', help='Git baseline, e.g. PR merge-base SHA')
    args = parser.parse_args()
    try:
        root = Path(git('rev-parse', '--show-toplevel').decode().strip())
        base = git('rev-parse', '--verify', args.base + '^{commit}').decode().strip()
        tracked = git('-C', str(root), 'diff', '--name-only', '-z', '--diff-filter=ACMRT', base, '--')
        untracked = git('-C', str(root), 'ls-files', '--others', '--exclude-standard', '-z')
        new_paths = {p.decode('utf-8') for p in untracked.split(b'\0') if p}
        paths = {p.decode('utf-8') for p in tracked.split(b'\0') if p} | new_paths
        failures = 0
        checked = 0
        for path in sorted(paths):
            if not is_documentation(path):
                continue
            checked += 1
            try:
                text = (root / path).read_bytes().decode('utf-8-sig')
            except UnicodeError:
                print(f'{path}: invalid UTF-8')
                failures += 1
                continue
            if path in new_paths:
                changed = set(range(1, len(text.splitlines()) + 1))
            else:
                diff = git('-C', str(root), 'diff', '--no-ext-diff', '--no-textconv',
                           '--no-renames', '--unified=0', base, '--', path).decode('utf-8')
                changed = added_lines(diff)
            for number in findings(text, changed):
                print(f'{path}:{number}: Cyrillic documentation prose; use English or explain a literal exception')
                failures += 1
        print(f'Documentation language check: {checked} file(s), {failures} finding(s). Manual review is required.')
        return 1 if failures else 0
    except (subprocess.CalledProcessError, OSError, UnicodeError) as error:
        print(f'Documentation check could not complete: {error}', file=sys.stderr)
        return 2


if __name__ == '__main__':
    sys.exit(main())
