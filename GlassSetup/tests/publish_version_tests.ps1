# Offline behavior tests for publication version selection; no artifacts or network.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\scripts\PublishVersion.ps1')
function Assert([bool]$Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
function Reject([scriptblock]$Action) {
    $failed = $false
    try { & $Action | Out-Null } catch { $failed = $true }
    Assert $failed 'Expected rejection.'
}
foreach ($value in @('136', '0136', '2.0.0.0136', ' 136 ')) {
    Assert ((Resolve-GlassPublishVersion $value) -ceq '2.0.0.0136') 'Wrong normalized version.'
}
Assert ((Resolve-GlassPublishVersion '1') -ceq '2.0.0.0001') 'Wrong minimum.'
Assert ((Resolve-GlassPublishVersion '65535') -ceq '2.0.0.65535') 'Wrong maximum.'
foreach ($value in @('', '0', '65536', '-1', 'v2.0.0.0136', '2.0.1.0136', '1.5', 'abc')) {
    Reject { Resolve-GlassPublishVersion $value }
}
$root = Join-Path $PSScriptRoot ('..\..\.claude\tmp\publish-version-test-' + [guid]::NewGuid().ToString('N'))
try {
    New-Item -ItemType Directory -Force -Path (Join-Path $root 'Build') | Out-Null
    Reject { Read-GlassPublishCounter $root }
    $path = Join-Path $root 'Build\GlassBundleBuildNumber.txt'
    [IO.File]::WriteAllText($path, "136`r`n")
    Assert ((Read-GlassPublishCounter $root) -ceq '2.0.0.0136') 'Counter not read.'
    Assert ([IO.File]::ReadAllText($path) -ceq "136`r`n") 'Counter modified.'
    foreach ($bad in @('', '2.0.0.0136', '136 137', '0', '65536')) {
        [IO.File]::WriteAllText($path, $bad)
        Reject { Read-GlassPublishCounter $root }
    }
} finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
Write-Host 'PASS: normalization, bounds, counter lookup, missing/invalid counter and no counter mutation'
