# Pure behavior tests. No network, GitHub writes, MSI, signing or platform operations.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\scripts\ReleaseNotes.ps1')
function Assert([bool]$Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
function Reject([scriptblock]$Action) {
    $failed = $false
    try { & $Action | Out-Null } catch { $failed = $true }
    Assert $failed 'Expected validation failure.'
}
$summary = "- Improvement`n- Important compatibility warning"
$wiki = "# Changelog`n`n## 2.0.0.0134`n`n### Fixed`n- Details`n`n## 2.0.0.0133`nOlder"
$notes = Get-GlassReleaseNotes -BuildNumber '2.0.0.0134' -Summary $summary -WikiText $wiki -PreviousTag 'v2.0.0.0133'
Assert ($notes.Contains($summary)) 'Summary/warning was changed.'
Assert ($notes.Contains('/wiki/Changelog#2000134')) 'Wrong Wiki anchor.'
Assert ($notes.Contains('/compare/v2.0.0.0133...v2.0.0.0134')) 'Wrong compare URL.'
Assert (-not $notes.Contains('- Details')) 'Detailed Wiki content leaked into release.'
$first = Get-GlassReleaseNotes -BuildNumber '2.0.0.0134' -Summary $summary -WikiText $wiki
Assert (-not $first.Contains('/compare/')) 'First release must not invent a prior tag.'
$dated = $wiki.Replace('## 2.0.0.0134', '## 2.0.0.0134 - 2026-12-08').Replace("`n", "`r`n")
Get-GlassReleaseNotes -BuildNumber '2.0.0.0134' -Summary $summary -WikiText $dated | Out-Null
foreach ($bad in @('## 2.0.0.01340', '### 2.0.0.0134', '## 2.0.0.0134-other')) {
    Reject { Get-GlassReleaseNotes -BuildNumber '2.0.0.0134' -Summary $summary -WikiText "$bad`nWrong" }
}
foreach ($empty in @("## 2.0.0.0134`n", "## 2.0.0.0134`n<!-- TODO -->`n### Fixed`n")) {
    Reject { Get-GlassReleaseNotes -BuildNumber '2.0.0.0134' -Summary $summary -WikiText $empty }
}
Reject { Get-GlassReleaseNotes -BuildNumber '2.0.0.0134' -Summary $summary -WikiText ($wiki + "`n## 2.0.0.0134`nDuplicate") }
foreach ($badSummary in @('Only one paragraph', '- One point', "- 1`n- 2`n- 3`n- 4`n- 5`n- 6", (('- ' + ('x' * 3000)) + "`n- two"))) {
    Reject { Get-GlassReleaseNotes -BuildNumber '2.0.0.0134' -Summary $badSummary -WikiText $wiki }
}
Reject { Get-GlassReleaseNotes -BuildNumber '2.0.0.0134' -Summary $summary -WikiText $wiki -PreviousTag 'bad/link' }
# Exercise non-ASCII summary text without relying on PS5.1 source-file decoding.
$unicode = '- ' + [char]0x0418 + [char]0x0441 + [char]0x043F + "`n- Fix"
$notes = Get-GlassReleaseNotes -BuildNumber '2.0.0.0134' -Summary $unicode -WikiText $wiki
Assert ($notes.Contains($unicode)) 'Unicode text was not preserved.'
Write-Host 'PASS: release summary, exact Wiki sections, anchors, comparison, warnings, Unicode and fail-closed validation'
