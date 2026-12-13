# Pure behavior tests. No network, GitHub writes, MSI, signing or platform operations.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\scripts\ReleaseNotes.ps1')
function Assert([bool]$Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
function Reject([scriptblock]$Action) {
    $failed = $false
    try { & $Action | Out-Null } catch { $failed = $true }
    Assert $failed 'Expected validation failure.'
}
$wiki = "<!-- Unreleased -->`n`n### Fixed`n- Details`n`n### Compatibility`n- Important compatibility warning"
$notes = Get-GlassReleaseNotes -BuildNumber '2.0.0.0134' -WikiText $wiki -PreviousTag 'v2.0.0.0133'
Assert ($notes.Contains('Important compatibility warning')) 'Warning was lost.'
Assert ($notes.Contains('/wiki/Changelog-2.0.0.0134')) 'Wrong version page URL.'
Assert ($notes.Contains('/compare/v2.0.0.0133...v2.0.0.0134')) 'Wrong compare URL.'
Assert ($notes.Contains('- Details')) 'Detailed Wiki content was omitted.'
Assert (-not $notes.Contains('<!-- Unreleased -->')) 'Service marker leaked into release.'
$first = Get-GlassReleaseNotes -BuildNumber '2.0.0.0134' -WikiText $wiki
Assert (-not $first.Contains('/compare/')) 'First release must not invent a prior tag.'
$crlf = $wiki.Replace("`n", "`r`n")
Get-GlassReleaseNotes -BuildNumber '2.0.0.0134' -WikiText $crlf | Out-Null
foreach ($bad in @('<!-- Unreleased -->-other', '#<!-- Unreleased -->')) {
    Reject { Get-GlassReleaseNotes -BuildNumber '2.0.0.0134' -WikiText "$bad`nWrong" }
}
foreach ($empty in @("<!-- Unreleased -->`n", "<!-- Unreleased -->`n<!-- TODO -->`n### Fixed`n")) {
    Reject { Get-GlassReleaseNotes -BuildNumber '2.0.0.0134' -WikiText $empty }
}
Reject { Get-GlassReleaseNotes -BuildNumber '2.0.0.0134' -WikiText ($wiki + "`n<!-- Unreleased -->`nDuplicate") }
Reject { Get-GlassReleaseNotes -BuildNumber '2.0.0.0134' -WikiText $wiki -PreviousTag 'bad/link' }
# Exercise non-ASCII Wiki text without relying on PS5.1 source-file decoding.
$unicode = '- ' + [char]0x0418 + [char]0x0441 + [char]0x043F + "`n- Fix"
$notes = Get-GlassReleaseNotes -BuildNumber '2.0.0.0134' -WikiText ("<!-- Unreleased -->`n" + $unicode)
Assert ($notes.Contains($unicode)) 'Unicode text was not preserved.'
Write-Host 'PASS: full Wiki notes, Unreleased validation, version pages, comparison, warnings, Unicode and fail-closed validation'

$longDetails = "<!-- Unreleased -->`n### Added`n" + ("- Detailed improvement`n" * 200)
$longNotes = Get-GlassReleaseNotes -BuildNumber '2.0.0.0134' -WikiText $longDetails
Assert ($longNotes.Contains((Convert-GlassUnreleased -BuildNumber '2.0.0.0134' -WikiText $longDetails).TrimEnd())) 'Long Wiki content was truncated.'
Assert ($notes.StartsWith($unicode)) 'Wiki content was replaced by a separate summary.'

$converted = Convert-GlassUnreleased -BuildNumber '2.0.0.0134' -WikiText $wiki
Assert (-not ($converted -match '(?m)^# ' )) 'Duplicate page title.'
Assert ($converted.Contains("### Fixed`n- Details")) 'Lost pending changes.'
Reject { Convert-GlassUnreleased -BuildNumber '2.0.0.0134' -WikiText ($wiki + "`n## 2.0.0.0133`nOlder") }
$index = "# History`n<!-- releases -->`n- [Older](Changelog-2.0.0.0133)`n"
$sidebar = "- [History](Changelog)`n  <!-- releases -->`n  - [Older](Changelog-2.0.0.0133)`n"
$pages = Get-GlassChangelogPages -BuildNumber '2.0.0.0134' -WikiText $wiki -IndexText $index -SidebarText $sidebar
Assert ($pages.Count -eq 4) 'Expected four files in one commit.'
Assert ($pages['Changelog-2.0.0.0134.md'] -ceq $converted) 'Release content changed.'
Assert ($pages['Changelog-Unreleased.md'] -ceq "<!-- Unreleased -->`n") 'Pending page not reset.'
Assert ($pages['Changelog.md'].Contains("<!-- releases -->`n- [2.0.0.0134](Changelog-2.0.0.0134)")) 'Index missing new release.'
Assert ($pages['_Sidebar.md'].Contains("<!-- releases -->`n  - [2.0.0.0134](Changelog-2.0.0.0134)")) 'Sidebar missing new release.'
Assert ($pages['Changelog.md'].EndsWith("- [Older](Changelog-2.0.0.0133)`n")) 'Old navigation changed.'
Reject { Get-GlassChangelogPages -BuildNumber '2.0.0.0134' -WikiText $wiki -IndexText '# No marker' -SidebarText $sidebar }
Reject { Get-GlassChangelogPages -BuildNumber '2.0.0.0134' -WikiText $wiki -IndexText ($index + '<!-- releases -->') -SidebarText $sidebar }
Reject { Get-GlassChangelogPages -BuildNumber '2.0.0.0134' -WikiText $wiki -IndexText $pages['Changelog.md'] -SidebarText $sidebar }
Reject { Get-GlassChangelogPages -BuildNumber '2.0.0.0134' -WikiText $pages['Changelog-Unreleased.md'] -IndexText $index -SidebarText $sidebar }
Write-Host 'PASS: separate release page, pending reset, navigation, history preservation and duplicate guards'
