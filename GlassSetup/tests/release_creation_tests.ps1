# Offline response-validation tests. No GitHub writes or network calls.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\scripts\ReleaseCreation.ps1')
function Assert([bool]$Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
function Reject([scriptblock]$Action) {
    $failed = $false
    try { & $Action | Out-Null } catch { $failed = $true }
    Assert $failed 'Expected validation failure.'
}
$tag = 'v2.0.0.0136'
$sha = 'dff83d2a7acbbdbb04fb0613ceb7e40be616bb2c'
$valid = @{ id = 480368571; tag_name = $tag; target_commitish = $sha; draft = $true }
$result = Read-GlassCreatedRelease -Json ($valid | ConvertTo-Json) -TagName $tag -TargetCommit $sha
Assert ($result.id -eq 480368571) 'Response ID changed.'
foreach ($field in @('id','tag_name','target_commitish','draft')) {
    $bad = $valid.Clone()
    $bad.Remove($field)
    Reject { Read-GlassCreatedRelease -Json ($bad | ConvertTo-Json) -TagName $tag -TargetCommit $sha }
}
foreach ($id in @(-1, 0, 'invalid', '999999999999999999999999999999999999')) {
    $bad = $valid.Clone(); $bad.id = $id
    Reject { Read-GlassCreatedRelease -Json ($bad | ConvertTo-Json) -TagName $tag -TargetCommit $sha }
}
foreach ($draft in @($false, 'true', $null)) {
    $bad = $valid.Clone(); $bad.draft = $draft
    Reject { Read-GlassCreatedRelease -Json ($bad | ConvertTo-Json) -TagName $tag -TargetCommit $sha }
}
Reject { Read-GlassCreatedRelease -Json ($valid | ConvertTo-Json) -TagName 'v2.0.0.0137' -TargetCommit $sha }
Reject { Read-GlassCreatedRelease -Json ($valid | ConvertTo-Json) -TagName $tag -TargetCommit ('0' * 40) }
foreach ($json in @('null', '[]', '[{},{}]', '{invalid')) {
    Reject { Read-GlassCreatedRelease -Json $json -TagName $tag -TargetCommit $sha }
}
Write-Host 'PASS: creation response ID, draft state, identity, missing fields and malformed responses'
