"""Source-level safety gates; not an end-to-end Windows/GitHub publication test."""
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parents[2]


class PublishBundleContract(unittest.TestCase):
    def test_package_default_is_resolved_after_parameter_binding(self):
        for name in ('Publish-GlassBundle.ps1', 'New-ReleaseCatalog.ps1'):
            with self.subTest(script=name):
                source = (ROOT / 'GlassSetup/scripts' / name).read_text(encoding='utf-8')
                params = source[:source.index("$ErrorActionPreference = 'Stop'")]
                self.assertIn("[string]$PackageDirectory = ''", params)
                self.assertNotIn('Join-Path $PSScriptRoot', params)
                self.assertIn('if ([string]::IsNullOrWhiteSpace($PackageDirectory))', source)
                self.assertLess(source.index("$ErrorActionPreference = 'Stop'"),
                                source.index('$PackageDirectory = Join-Path'))

    def test_changelog_headings(self):
        source = (ROOT / 'GlassSetup/scripts/Publish-GlassBundle.ps1').read_text()
        # Exercise the actual pattern from the script; Python uses \Z for .NET's \z.
        parts = re.search(r"\$pattern = '([^']*)' \+ \[regex\]::Escape\(\$BuildNumber\) \+ '([^']*)'", source)
        self.assertIsNotNone(parts)
        pattern = (parts[1] + re.escape('2.0.0.0133') + parts[2]).replace(r'\z', r'\Z')
        for heading in ('## [2.0.0.0133]', r'## \[2.0.0.0133]',
                        r'## \[2.0.0.0133\]', '## [2.0.0.0133] - 2026-12-08'):
            for newline in ('\n', '\r\n'):
                with self.subTest(heading=heading, newline=newline):
                    text = newline.join([heading, '', 'Release notes', '', '## [2.0.0.0131]', 'Old notes'])
                    match = re.search(pattern, text)
                    self.assertIsNotNone(match)
                    self.assertEqual(match[1].strip(), 'Release notes')
        text = (ROOT / 'CHANGELOG.md').read_text(encoding='utf-8')
        self.assertTrue(re.search(pattern, text)[1].strip())
        self.assertIsNone(re.search(pattern, '## [2.0.0.01330]\nWrong version'))

    def test_catalog_process_and_cleanup(self):
        source = (ROOT / 'GlassSetup/scripts/Publish-GlassBundle.ps1').read_text()
        self.assertNotIn("& (Join-Path $PSScriptRoot 'New-ReleaseCatalog.ps1')", source)
        launch = source.index('& powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand')
        check = source.index("if ($LASTEXITCODE -ne 0) { throw 'Release catalog generation failed.' }")
        read = source.index('$catalog = Get-Content')
        self.assertLess(launch, check)
        self.assertLess(check, read)
        self.assertIn('[Text.Encoding]::Unicode.GetBytes($catalogCommand)', source)
        for value in ('$catalogScript', '$work', '$tag', '$manifestPath'):
            self.assertIn(value + '.Replace("\'", "\'\'")', source)
        cleanup = source[source.rindex('} finally {'):]
        self.assertIn('try {', cleanup)
        self.assertIn('-ErrorAction Stop', cleanup)
        self.assertIn('} catch {', cleanup)
        self.assertIn('Write-Warning', cleanup)
        self.assertNotIn('throw', cleanup)

    def test_notes_and_upload_progress(self):
        source = (ROOT / 'GlassSetup/scripts/Publish-GlassBundle.ps1').read_text()
        self.assertIn('$notes = $section.Groups[1].Value.Trim()', source)
        self.assertNotIn('$notes = "# GlassPlatform', source)
        self.assertIn('--progress-bar', source)
        self.assertIn('$start.RedirectStandardInput = $true', source)
        self.assertIn('$process.StandardInput.WriteLine', source)
        args = next(line for line in source.splitlines() if '$start.Arguments =' in line)
        self.assertNotIn('$token', args)
        self.assertNotIn('Authorization', args)
        self.assertIn('if ($process.ExitCode -ne 0)', source)
        self.assertIn("$asset.state -ne 'uploaded'", source)
        self.assertIn('Uploading {0}/{1}', source)

    def test_safety_gates(self):
        source = (ROOT / 'GlassSetup/scripts/Publish-GlassBundle.ps1').read_text(encoding='utf-8')
        source.encode('ascii')  # Windows PowerShell 5.1 without BOM
        for text in ('-Mode Verify -Policy Require', '-RequireFiles',
                     "'--draft'", "'--draft=false'", '[switch]$CheckOnly',
                     'Bundle/MSI version mismatch', 'Get-FileHash',
                     'already exists', 'Working tree must be clean',
                     'New-ReleaseCatalog.ps1', 'payloadVersion'):
            self.assertIn(text, source)
        packages = source.index('Send-ReleaseAsset -Path $uploadPath')
        catalog = source.index('$uploadPaths = @($snapshotPaths) + @($manifestPath)')
        download = source.index("Invoke-Gh @('release','download'")
        verify = source.index('Uploaded SHA-256 mismatch')
        publish = source.index("Invoke-Gh @('release','edit'")
        self.assertLess(catalog, packages)
        self.assertLess(packages, download)
        self.assertLess(download, verify)
        self.assertLess(verify, publish)
        self.assertLess(source.index('if ($CheckOnly)'), packages)
        self.assertNotIn('--clobber', source)
        self.assertNotIn('-Mode Sign', source)


if __name__ == '__main__':
    unittest.main()
