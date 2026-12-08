#Requires -Version 5.1
# Publishes existing signed artifacts only. Never builds, signs or installs anything.
# ASCII-only for Windows PowerShell 5.1 compatibility.
[CmdletBinding()]
param(
    [string]$BuildNumber,
    [string]$PackageDirectory = '',
    [string]$TargetCommit = 'HEAD',
    [switch]$CheckOnly
)
Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
# Resolve defaults at execution time, not during parameter binding.
if ([string]::IsNullOrWhiteSpace($PackageDirectory)) {
    $PackageDirectory = Join-Path $PSScriptRoot '..\..\Build\GlassSetup\Release'
}
# Git and gh emit UTF-8; preserve Cyrillic release notes in Windows PowerShell.
$OutputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$repo = 'musicstashall/GlassPlatform'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).ProviderPath
$thumbprint = 'A801E5F5F430D6D19164C856F79B8EFD23F83EB8'
function Invoke-Gh([string[]]$Arguments) {
    $result = & gh @Arguments
    if ($LASTEXITCODE -ne 0) { throw "gh failed: $($Arguments -join ' ')" }
    return $result
}
function Invoke-Git([string[]]$Arguments) {
    $result = & git -C $root @Arguments
    if ($LASTEXITCODE -ne 0) { throw "git failed: $($Arguments -join ' ')" }
    return $result
}
if ($env:OS -ne 'Windows_NT') { throw 'Run this script on Windows (MSI inspection and Authenticode required).' }
Get-Command gh, git, powershell.exe -ErrorAction Stop | Out-Null
if (-not $BuildNumber) { $BuildNumber = Read-Host 'Build number (e.g. 132 or 2.0.0.0132)' }
$BuildNumber = $BuildNumber.Trim()
if ($BuildNumber -match '^\d{1,5}$') {
    $BuildNumber = '2.0.0.{0:D4}' -f [int]$BuildNumber
}
$numberMatch = [regex]::Match($BuildNumber, '^2\.0\.0\.(\d{4,5})$')
if (-not $numberMatch.Success -or [int]$numberMatch.Groups[1].Value -gt 65535 -or [int]$numberMatch.Groups[1].Value -lt 1) {
    throw 'Expected build 1..65535 or full version 2.0.0.NNNN.'
}
$tag = "v$BuildNumber"
$version = [version]$BuildNumber
$directory = (Resolve-Path -LiteralPath $PackageDirectory).ProviderPath
$files = @('Glass-x64.msi', 'Glass-x86.msi', 'GlassSettings-x64.msi', 'GlassSettings-x86.msi', 'OpenGlassResources-x64.msi', 'GlassSetup.exe')
$paths = @($files | ForEach-Object { Join-Path $directory $_ })
foreach ($path in $paths) {
    $item = Get-Item -LiteralPath $path
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Not a regular artifact: $path" }
}
Invoke-Gh @('auth', 'status') | Out-Host
$sha = (Invoke-Git @('rev-parse', '--verify', "$TargetCommit^{commit}")).Trim()
if (Invoke-Git @('status', '--porcelain')) { throw 'Working tree must be clean.' }
Invoke-Gh @('api', "repos/$repo/commits/$sha", '--jq', '.sha') | Out-Null
# A successful list query distinguishes absent releases/tags from network/auth errors.
$releases = (Invoke-Gh @('api', '--paginate', "repos/$repo/releases?per_page=100", '--jq', '.[].tag_name'))
$tags = (Invoke-Gh @('api', '--paginate', "repos/$repo/git/matching-refs/tags/", '--jq', '.[].ref'))
if ($tag -in @($releases) -or "refs/tags/$tag" -in @($tags)) { throw "Tag/release $tag already exists; this script never overwrites releases." }
foreach ($existing in @($releases)) {
    if ($existing -match '^v(\d+\.\d+\.\d+\.\d+)$' -and [version]$Matches[1] -ge $version) {
        throw "New version must be newer than existing release $existing."
    }
}
$changelog = (Invoke-Git @('show', "${sha}:CHANGELOG.md")) -join "`n"
# Markdown editors may escape either bracket in a heading.
$pattern = '(?ms)^##[ \t]+\\?\[' + [regex]::Escape($BuildNumber) + '\\?\][^\r\n]*\r?\n(.*?)(?=^##[ \t]+|\z)'
$section = [regex]::Match($changelog, $pattern)
if (-not $section.Success -or -not $section.Groups[1].Value.Trim()) { throw "Missing CHANGELOG section for $BuildNumber in $sha." }

$tempRoot = Join-Path $root '.claude\tmp'
New-Item -ItemType Directory -Force -Path $tempRoot | Out-Null
$work = Join-Path $tempRoot ('publish-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$created = $false
try {
    # Snapshot artifacts so a concurrent local rebuild cannot change uploaded bytes.
    foreach ($path in $paths) { Copy-Item -LiteralPath $path -Destination $work }
    $snapshotPaths = @($files | ForEach-Object { Join-Path $work $_ })
    & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $root 'Shared\scripts\Invoke-GlassSign.ps1') -Mode Verify -Policy Require -Thumbprint $thumbprint -RequireFiles -Paths ($snapshotPaths -join ';')
    if ($LASTEXITCODE -ne 0) { throw 'Signature verification failed.' }
    $manifestPath = Join-Path $work 'version.json'
    # Isolate Windows Installer COM handles: process exit releases MSI locks before cleanup.
    # -File cannot marshal the Products array on Windows PowerShell 5.1. Use an
    # encoded command with escaped literals (also handles spaces/apostrophes in paths).
    $catalogScript = Join-Path $PSScriptRoot 'New-ReleaseCatalog.ps1'
    $catalogCommand = "& '{0}' -PackageDirectory '{1}' -ReleaseTag '{2}' -Products @('platform64','platform32','settings64','settings32','openglassResources') -IncludeSetup -OutputPath '{3}'" -f $catalogScript.Replace("'", "''"), $work.Replace("'", "''"), $tag.Replace("'", "''"), $manifestPath.Replace("'", "''")
    $catalogCommand = '$ErrorActionPreference = "Stop"; ' + $catalogCommand
    $encodedCommand = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($catalogCommand))
    & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand $encodedCommand
    if ($LASTEXITCODE -ne 0) { throw 'Release catalog generation failed.' }
    $catalog = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    foreach ($id in @('platform64','platform32','settings64','settings32')) {
        $product = @($catalog.products | Where-Object { $_.id -eq $id })
        if ($product.Count -ne 1 -or [version]$product[0].version -ne $version) { throw "Bundle/MSI version mismatch: $id vs $BuildNumber." }
    }
    $notes = "# GlassPlatform $BuildNumber`n`n" + $section.Groups[1].Value.Trim() + "`n`n## Packages`n`n| File | Version |`n|---|---|`n"
    foreach ($product in $catalog.products) {
        $displayVersion = $product.version
        if ($product.id -in @('settings64','settings32')) { $displayVersion = $product.payloadVersion }
        $notes += "| $($product.file) | $displayVersion |`n"
    }
    $notes += "| GlassSetup.exe | $($catalog.setupPackage.version) |`n`n"
    $notes += 'OpenGlass - official installer from the [author release](https://github.com/ALTaleX531/OpenGlass/releases/latest).' + "`n`n"
    $notes += 'SecureUxTheme - official installer from the [author release](https://github.com/namazso/SecureUxTheme/releases/latest).' + "`n"
    $notesPath = Join-Path $work 'notes.md'
    [IO.File]::WriteAllText($notesPath, $notes, [Text.UTF8Encoding]::new($false))
    Write-Host $notes
    Write-Host "Repository: $repo; tag: $tag; target: $sha"
    $allFiles = @($files) + @('version.json')
    $hashes = @{}
    foreach ($file in $allFiles) { $hashes[$file] = (Get-FileHash -LiteralPath (Join-Path $work $file) -Algorithm SHA256).Hash }
    if ($CheckOnly) { Write-Host 'Checks passed. Nothing uploaded.'; return }
    if ((Read-Host "Type $tag to publish this complete bundle") -cne $tag) { throw 'Publication cancelled.' }
    Invoke-Gh @('release','create',$tag,'--repo',$repo,'--target',$sha,'--draft','--title',"GlassPlatform $BuildNumber",'--notes-file',$notesPath) | Out-Host
    $created = $true
    Invoke-Gh (@('release','upload',$tag,'--repo',$repo) + $snapshotPaths) | Out-Host
    # The catalog must be the last uploaded asset.
    Invoke-Gh @('release','upload',$tag,$manifestPath,'--repo',$repo) | Out-Host
    $download = Join-Path $work 'download'
    New-Item -ItemType Directory -Path $download | Out-Null
    Invoke-Gh @('release','download',$tag,'--repo',$repo,'--dir',$download) | Out-Host
    foreach ($file in $allFiles) {
        $actual = (Get-FileHash -LiteralPath (Join-Path $download $file) -Algorithm SHA256).Hash
        if ($actual -ne $hashes[$file]) { throw "Uploaded SHA-256 mismatch: $file" }
    }
    Invoke-Gh @('release','edit',$tag,'--repo',$repo,'--draft=false','--latest') | Out-Host
    Write-Host "Published: https://github.com/$repo/releases/tag/$tag"
} catch {
    if ($created) { Write-Warning "Publication did not finish. Inspect draft/release $tag on GitHub. Nothing will be deleted or overwritten automatically." }
    throw
} finally {
    try {
        Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction Stop
    } catch {
        # Cleanup must not turn a successful publication into a reported failure,
        # or mask the original error. Antivirus may briefly hold downloaded files.
        Write-Warning "Temporary directory could not be fully removed: $work. $($_.Exception.Message)"
    }
}
