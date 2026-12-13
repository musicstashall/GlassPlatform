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

    def test_russian_console_encoding(self):
        for name in ('Publish-GlassBundle', 'PublishVersion', 'ReleaseCreation',
                     'ReleaseNotes', 'Complete-GlassChangelog'):
            raw = (ROOT / f'GlassSetup/scripts/{name}.ps1').read_bytes()
            self.assertTrue(raw.startswith(b'\xef\xbb\xbf'), name)
            text = raw.decode('utf-8-sig')
            self.assertRegex(text, r'[\u0400-\u04ff]')
        source = (ROOT / 'GlassSetup/scripts/Publish-GlassBundle.ps1').read_text(encoding='utf-8-sig')
        self.assertIn("$confirmDelete.Trim() -ine 'y'", source)

    def test_version_default_and_single_prompt(self):
        source = (ROOT / 'GlassSetup/scripts/Publish-GlassBundle.ps1').read_text()
        self.assertIn("$PSBoundParameters.ContainsKey('BuildNumber')", source)
        self.assertIn('Read-GlassPublishCounter -Root $root', source)
        self.assertEqual(source.count('Read-Host'), 2)  # Version selection and destructive replacement only
        prompt = source.index('$answer = Read-Host')
        self.assertLess(source.index('if (-not $CheckOnly)'), prompt)
        self.assertIn('if (-not [string]::IsNullOrWhiteSpace($answer))', source)
        self.assertNotIn('Publication cancelled.', source)
        self.assertNotIn('Type $tag', source)
        helper = (ROOT / 'GlassSetup/scripts/PublishVersion.ps1').read_text()
        helper.encode('utf-8')
        self.assertIn('GlassBundleBuildNumber.txt', helper)
        self.assertNotIn('WriteAllText', helper)
        self.assertNotIn('Set-Content', helper)
        self.assertIn('65535', helper)

    def test_confirmed_replacement_after_validation(self):
        source = (ROOT / 'GlassSetup/scripts/Publish-GlassBundle.ps1').read_text()
        delete = source.index("'--method','DELETE'")
        self.assertLess(source.index('if ($CheckOnly)'), delete)
        self.assertLess(source.index('Get-FileHash'), delete)
        self.assertLess(source.index('$confirmDelete = Read-Host'), delete)
        self.assertLess(source.index("$confirmDelete.Trim() -ine 'y'"), delete)
        self.assertLess(source.index('-cne $replacementSnapshot'), delete)
        self.assertLess(delete, source.index("'--method','POST'"))
        self.assertIn('$null -eq $replacement -and -not $hasExistingTag -and $existing -match', source)
        self.assertIn('[version]$Matches[1] -lt $version', source)
        self.assertIn('TargetCommit', source)
        self.assertNotIn('git/refs/tags/', source)
        self.assertNotIn("'--cleanup-tag'", source)
        self.assertNotIn('$newRelease = Get-ExistingRelease -TagName $tag', source)
        self.assertIn('$newRelease = Read-GlassCreatedRelease', source)
        self.assertNotIn('"repos/$repo/releases/tags/$tag"', source)
        self.assertIn('if ($reuseWikiPage)', source)
        self.assertIn('\u0421\u0443\u0449\u0435\u0441\u0442\u0432\u0443\u044e\u0449\u0430\u044f \u0441\u0442\u0440\u0430\u043d\u0438\u0446\u0430 \u0432\u0435\u0440\u0441\u0438\u0438 \u0432 Wiki \u0441\u043e\u0445\u0440\u0430\u043d\u0435\u043d\u0430; Unreleased \u043d\u0435 \u0438\u0437\u043c\u0435\u043d\u0451\u043d.', source)

    def test_draft_id_comes_from_creation_response(self):
        source = (ROOT / 'GlassSetup/scripts/Publish-GlassBundle.ps1').read_text()
        start = source.index("'--method','POST'")
        end = source.index('$responsePath =', start)
        creation = source[start:end]
        self.assertNotIn('Get-ExistingRelease', creation)
        self.assertIn('-Json ($createdResponse -join', creation)
        self.assertIn('$releaseId = [long]$newRelease.id', creation)
        self.assertIn('body = $notes', source)
        self.assertIn('target_commitish = $sha', source)
        helper = (ROOT / 'GlassSetup/scripts/ReleaseCreation.ps1').read_text()
        helper.encode('utf-8')
        for check in ('$release.tag_name -cne $TagName', '$release.target_commitish -cne $TargetCommit',
                      '$release.draft -isnot [bool]', '[long]::Parse', "'^[1-9][0-9]*$'"):
            self.assertIn(check, helper)

    def test_unreleased_contract(self):
        helper = (ROOT / 'GlassSetup/scripts/ReleaseNotes.ps1').read_text()
        pattern = re.search(r"\$pattern = '([^']*)'", helper)[1].replace(r'\z', r'\Z')
        for newline in ('\n', '\r\n'):
            text = newline.join(['<!-- Unreleased -->', '', 'Details', '## 2.0.0.0133', 'Older'])
            self.assertEqual(re.search(pattern, text)[1].strip(), 'Details')
        for text in ('## Unreleased-other\nWrong', '### Unreleased\nWrong'):
            self.assertIsNone(re.search(pattern, text))
        self.assertIn('$sections.Count -ne 1', helper)
        self.assertIn('if (-not $body)', helper)
        self.assertNotIn('$Summary', helper)
        self.assertIn('$details = Convert-GlassUnreleased', helper)
        self.assertIn('$notes = $details.TrimEnd()', helper)
        self.assertFalse((ROOT / 'CHANGELOG.md').exists())
        self.assertIn('/wiki/Changelog', (ROOT / 'README.md').read_text())

    def test_full_wiki_body_without_summary_limits(self):
        helper = (ROOT / 'GlassSetup/scripts/ReleaseNotes.ps1').read_text()
        self.assertIn('$details = Convert-GlassUnreleased -BuildNumber $BuildNumber -WikiText $WikiText', helper)
        self.assertIn('$notes = $details.TrimEnd()', helper)
        for old_limit in ('$Summary', '$points', '3000', 'Substring(0, 3000)'):
            self.assertNotIn(old_limit, helper)
        for name in ('GlassSetup/docs/release-publish.md',
                     'contributing/skills/glass-release/SKILL.md'):
            text = (ROOT / name).read_text()
            self.assertNotIn('-SummaryFile', text)
            self.assertNotIn('release-summary.md', text)

    def test_no_duplicate_wiki_page_titles(self):
        helper = (ROOT / 'GlassSetup/scripts/ReleaseNotes.ps1').read_text()
        self.assertNotIn('return "# $BuildNumber', helper)
        self.assertIn('return $section.Groups[1].Value.Trim()', helper)
        self.assertIn("'Changelog-Unreleased.md' = \"<!-- Unreleased -->`n\"", helper)
        self.assertNotIn('# Unreleased`n', helper)

    def test_finalize_only_after_publication_and_no_force(self):
        source = (ROOT / 'GlassSetup/scripts/Publish-GlassBundle.ps1').read_text()
        self.assertLess(source.index("'--draft=false'"), source.index("& (Join-Path $PSScriptRoot 'Complete-GlassChangelog.ps1')"))
        finalizer = (ROOT / 'GlassSetup/scripts/Complete-GlassChangelog.ps1').read_text()
        finalizer.encode('utf-8')
        self.assertIn('$release.draft -or -not $release.published_at', finalizer)
        self.assertIn('$head -ne $ExpectedWikiRevision', finalizer)
        self.assertIn('${ExpectedWikiRevision}:Changelog-Unreleased.md', finalizer)
        self.assertIn('if ($alreadyDone)', finalizer)
        self.assertNotIn('--force', finalizer)
        self.assertIn('No force, pull/rebase or retry', finalizer)
        self.assertIn('if ($published)', source)
        self.assertIn('\u041d\u0415', source)
        self.assertLess(source.index('if ($CheckOnly)'), source.index("& (Join-Path $PSScriptRoot 'Complete-GlassChangelog.ps1')"))
        self.assertIn("'push','origin','HEAD'", finalizer)
        self.assertLess(finalizer.index('$head -ne $ExpectedWikiRevision'), finalizer.index("'commit','-m'"))

    def test_publication_renders_separate_pages_atomically(self):
        helper = (ROOT / 'GlassSetup/scripts/ReleaseNotes.ps1').read_text()
        for value in ('"Changelog-$BuildNumber.md"', "'Changelog-Unreleased.md'", "'Changelog.md'", "'_Sidebar.md'", '<!-- releases -->'):
            self.assertIn(value, helper)
        publisher = (ROOT / 'GlassSetup/scripts/Publish-GlassBundle.ps1').read_text()
        self.assertLess(publisher.index('$null = Get-GlassChangelogPages'), publisher.index("'--method','POST'"))
        finalizer = (ROOT / 'GlassSetup/scripts/Complete-GlassChangelog.ps1').read_text()
        self.assertLess(finalizer.index('$head -ne $ExpectedWikiRevision'), finalizer.index('[IO.File]::WriteAllText'))
        self.assertIn('\u043f\u0435\u0440\u0435\u0437\u0430\u043f\u0438\u0441\u044c', finalizer)
        self.assertIn('foreach ($file in $pages.Keys)', finalizer)

    def test_wiki_is_only_notes_source_before_remote_mutation(self):
        source = (ROOT / 'GlassSetup/scripts/Publish-GlassBundle.ps1').read_text()
        self.assertNotIn('$SummaryFile', source)
        self.assertNotIn('$summaryPath', source)
        self.assertIn('[Text.UTF8Encoding]::new($false, $true)', source)
        self.assertIn('GlassPlatform.wiki.git', source)
        self.assertIn("'--quiet','--depth','1'", source)
        self.assertIn('Get-GlassReleaseNotes -BuildNumber', source)
        self.assertNotIn(':CHANGELOG.md', source)
        self.assertNotIn("'push'", source)
        check = source.index('$notes = Get-GlassReleaseNotes')
        self.assertLess(check, source.index('if ($CheckOnly)'))
        self.assertLess(check, source.index("'--method','POST'"))
        helper = (ROOT / 'GlassSetup/scripts/ReleaseNotes.ps1').read_text()
        helper.encode('utf-8')
        self.assertIn('/wiki/Changelog-$BuildNumber', helper)
        self.assertIn('/compare/${PreviousTag}...v$BuildNumber', helper)

    def test_catalog_process_and_cleanup(self):
        source = (ROOT / 'GlassSetup/scripts/Publish-GlassBundle.ps1').read_text()
        self.assertNotIn("& (Join-Path $PSScriptRoot 'New-ReleaseCatalog.ps1')", source)
        launch = source.index('& powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand')
        check = source.index("if ($LASTEXITCODE -ne 0) { throw '\u041d\u0435 \u0443\u0434\u0430\u043b\u043e\u0441\u044c \u0441\u0444\u043e\u0440\u043c\u0438\u0440\u043e\u0432\u0430\u0442\u044c \u043a\u0430\u0442\u0430\u043b\u043e\u0433 \u0440\u0435\u043b\u0438\u0437\u0430.' }")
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
        self.assertIn('$notes = Get-GlassReleaseNotes', source)
        self.assertNotIn('## Packages', source)
        self.assertNotIn('$notes = "# GlassPlatform', source)
        self.assertIn('--progress-bar', source)
        self.assertIn('$start.RedirectStandardInput = $true', source)
        self.assertIn('$process.StandardInput.WriteLine', source)
        args = next(line for line in source.splitlines() if '$start.Arguments =' in line)
        self.assertNotIn('$token', args)
        self.assertNotIn('Authorization', args)
        self.assertIn('if ($process.ExitCode -ne 0)', source)
        self.assertIn("$asset.state -ne 'uploaded'", source)
        self.assertIn(' -f ($i + 1), $uploadPaths.Count', source)

    def test_safety_gates(self):
        source = (ROOT / 'GlassSetup/scripts/Publish-GlassBundle.ps1').read_text(encoding='utf-8')
        source.encode('utf-8')  # UTF-8 runtime messages; BOM is checked separately
        for text in ('-Mode Verify -Policy Require', '-RequireFiles',
                     'draft = $true', "'--draft=false'", '[switch]$CheckOnly',
                     '$product.Count -ne 1', 'Get-FileHash',
                     '$hasExistingTag', "Invoke-Git @('status', '--porcelain')",
                     'New-ReleaseCatalog.ps1', 'Get-GlassReleaseNotes'):
            self.assertIn(text, source)
        packages = source.index('Send-ReleaseAsset -Path $uploadPath')
        catalog = source.index('$uploadPaths = @($snapshotPaths) + @($manifestPath)')
        download = source.index("Invoke-Gh @('release','download'")
        verify = source.index('if ($actual -ne $hashes[$file])')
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
