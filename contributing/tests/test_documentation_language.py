"""Language heuristic tests, including a real disposable Git repository."""
import importlib.util
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

SCRIPT = Path(__file__).resolve().parents[1] / 'check_documentation.py'
spec = importlib.util.spec_from_file_location('documentation_check', SCRIPT)
check = importlib.util.module_from_spec(spec)
spec.loader.exec_module(check)
RU = '\u0422\u0435\u043a\u0441\u0442'


class DocumentationCheckTests(unittest.TestCase):
    def test_scope(self):
        for path in ('AGENTS.md', 'contributing/skills/example/SKILL.md', 'docs/page.html', 'docs/note.txt'):
            self.assertTrue(check.is_documentation(path))
        self.assertFalse(check.is_documentation('src/example.cpp'))
        self.assertFalse(check.is_documentation('res/slideshow.html'))

    def test_only_added_lines(self):
        self.assertEqual(check.findings(RU + '\nEnglish\n', {2}), [])
        self.assertEqual(check.findings(RU + '\nEnglish\n', {1}), [1])

    def test_diff_line_numbers(self):
        diff = '@@ -2,2 +2,3 @@\n-old\n+new\n+second\n same\n@@ -8 +9 @@\n-old\n+third\n'
        self.assertEqual(check.added_lines(diff), {2, 3, 9})

    def test_literals_and_link_labels(self):
        self.assertEqual(check.findings(f'`{RU}` https://example.com/{RU}\n[English]({RU})', {1, 2}), [])
        self.assertEqual(check.findings(f'[{RU}](page)', {1}), [1])

    def test_fences_and_comments(self):
        text = f'```text\n{RU}\n```\n<!--\n{RU}\n--> {RU}'
        self.assertEqual(check.findings(text, set(range(1, 7))), [6])

    def test_html_body_is_checked(self):
        self.assertEqual(check.findings(f'<p>{RU}</p>', {1}), [1])

    def test_exception_is_single_line_with_english_reason(self):
        text = f'<!-- doc-language: allow Literal UI label -->\n{RU}\n{RU}'
        self.assertEqual(check.findings(text, {1, 2, 3}), [3])
        text = f'<!-- doc-language: allow {RU} -->\n{RU}'
        self.assertEqual(check.findings(text, {1, 2}), [2])

    def test_real_git_baseline_untracked_and_utf8(self):
        parent = SCRIPT.parents[1] / '.claude' / 'tmp'
        parent.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(prefix='documentation-test-', dir=parent) as work:
            def git(*args):
                return subprocess.check_output(['git', '-C', work, *args], stderr=subprocess.DEVNULL)
            def run(*args):
                return subprocess.run([sys.executable, str(SCRIPT), *args], cwd=work,
                                      capture_output=True, text=True)
            git('init')
            git('config', 'user.email', 'test@example.invalid')
            git('config', 'user.name', 'Documentation Test')
            doc = Path(work) / 'README.md'
            doc.write_text(RU + '\nEnglish\n', encoding='utf-8')
            git('add', '.')
            git('commit', '-m', 'Baseline')
            base = git('rev-parse', 'HEAD').decode().strip()
            doc.write_text(RU + '\nNew English\n', encoding='utf-8')
            self.assertEqual(run().returncode, 0)
            git('add', '.')
            git('commit', '-m', 'English change')
            self.assertEqual(run('--base', base).returncode, 0)
            other = Path(work) / 'SKILL.md'
            other.write_text(RU, encoding='utf-8')
            self.assertEqual(run().returncode, 1)
            other.write_bytes(b'\xff\xfeInvalid')
            self.assertIn('invalid UTF-8', run().stdout)
            other.unlink()
            self.assertEqual(run('--base', 'missing-ref').returncode, 2)


if __name__ == '__main__':
    unittest.main()
