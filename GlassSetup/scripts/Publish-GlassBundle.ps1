#Requires -Version 5.1
# Publishes existing signed artifacts only. Never builds, signs or installs anything.
# ASCII-only for Windows PowerShell 5.1 compatibility.
[CmdletBinding()]
param(
    [string]$BuildNumber,
    [string]$PackageDirectory = '',
    [Parameter(Mandatory = $true)][string]$SummaryFile,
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
function Send-ReleaseAsset([string]$Path, [long]$ReleaseId, [string]$ResponsePath) {
    $name = [IO.Path]::GetFileName($Path)
    $url = "https://uploads.github.com/repos/$repo/releases/$ReleaseId/assets?name=$([uri]::EscapeDataString($name))"
    # Keep credentials out of process arguments, console output and files.
    $token = (Invoke-Gh @('auth','token','--hostname','github.com')) -join ''
    if ($token -notmatch '^[A-Za-z0-9_]+$') { throw 'Unexpected GitHub token format.' }
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = (Get-Command curl.exe -ErrorAction Stop).Source
    # Windows paths cannot contain double quotes. Both paths here name files,
    # so neither can end in a backslash that would escape a closing quote.
    $start.Arguments = '--config - --progress-bar --show-error --fail --request POST --upload-file "{0}" --output "{1}" "{2}"' -f $Path, $ResponsePath, $url
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    # Inherit stderr: curl renders a live byte-based percentage directly in the
    # terminal, without PowerShell 5.1 treating stderr as terminating errors.
    $process = New-Object Diagnostics.Process
    $process.StartInfo = $start
    $started = $false
    try {
        $started = $process.Start()
        $process.StandardInput.WriteLine('header = "Authorization: Bearer ' + $token + '"')
        $process.StandardInput.WriteLine('header = "Content-Type: application/octet-stream"')
        $process.StandardInput.Close()
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) { throw "Asset upload failed: $name (curl exit $($process.ExitCode))." }
        $asset = Get-Content -LiteralPath $ResponsePath -Raw | ConvertFrom-Json
        if ($asset.name -ne $name -or $asset.state -ne 'uploaded' -or $asset.size -ne (Get-Item -LiteralPath $Path).Length) {
            throw "Unexpected upload response: $name"
        }
    } finally {
        # Do not leave an upload running if the caller is interrupted.
        if ($started -and -not $process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $process.Dispose()
        $token = $null
    }
}
if ($env:OS -ne 'Windows_NT') { throw 'Run this script on Windows (MSI inspection and Authenticode required).' }
Get-Command gh, git, powershell.exe, curl.exe -ErrorAction Stop | Out-Null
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
$files = @('Glass-x64.msi', 'Glass-x86.msi', 'GlassSettings-x64.msi', 'GlassSettings-x86.msi', 'OpenGlassResources-x64.msi', 'GlassSymbols-x64.msi', 'GlassSymbols-x86.msi', 'GlassSetup.exe')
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
$publishedReleases = (Invoke-Gh @('api', '--paginate', "repos/$repo/releases?per_page=100", '--jq', '.[] | select(.draft == false) | .tag_name'))
$tags = (Invoke-Gh @('api', '--paginate', "repos/$repo/git/matching-refs/tags/", '--jq', '.[].ref'))
if ($tag -in @($releases) -or "refs/tags/$tag" -in @($tags)) { throw "Tag/release $tag already exists; this script never overwrites releases." }
$previousTag = ''
$previousVersion = [version]'0.0.0.0'
foreach ($existing in @($releases)) {
    if ($existing -match '^v(\d+\.\d+\.\d+\.\d+)$' -and [version]$Matches[1] -ge $version) {
        throw "New version must be newer than existing release $existing."
    }
    if ($existing -in @($publishedReleases) -and $existing -match '^v(\d+\.\d+\.\d+\.\d+)$' -and [version]$Matches[1] -gt $previousVersion) {
        $previousVersion = [version]$Matches[1]
        $previousTag = $existing
    }
}
. (Join-Path $PSScriptRoot 'ReleaseNotes.ps1')
$summaryPath = (Resolve-Path -LiteralPath $SummaryFile).ProviderPath
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$summary = [IO.File]::ReadAllText($summaryPath, $utf8).TrimStart([char]0xFEFF)

$tempRoot = Join-Path $root '.claude\tmp'
New-Item -ItemType Directory -Force -Path $tempRoot | Out-Null
$work = Join-Path $tempRoot ('publish-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$created = $false
$published = $false
try {
    # Read the canonical Wiki via Git, including private-repository authentication.
    # Validation is read-only; Wiki finalization runs only after public release.
    $wikiDirectory = Join-Path $work 'wiki'
    Invoke-Git @('clone','--quiet','--depth','1','https://github.com/musicstashall/GlassPlatform.wiki.git',$wikiDirectory) | Out-Host
    $wikiPath = Join-Path $wikiDirectory 'Changelog-Unreleased.md'
    if (-not (Test-Path -LiteralPath $wikiPath -PathType Leaf)) { throw 'Wiki Unreleased page is missing.' }
    $wikiText = [IO.File]::ReadAllText($wikiPath, $utf8).TrimStart([char]0xFEFF)
    if (Test-Path -LiteralPath (Join-Path $wikiDirectory "Changelog-$BuildNumber.md")) { throw 'Version page already exists in Wiki.' }
    $indexText = [IO.File]::ReadAllText((Join-Path $wikiDirectory 'Changelog.md'), $utf8)
    $sidebarText = [IO.File]::ReadAllText((Join-Path $wikiDirectory '_Sidebar.md'), $utf8)
    $null = Get-GlassChangelogPages -BuildNumber $BuildNumber -WikiText $wikiText -IndexText $indexText -SidebarText $sidebarText
    $notes = Get-GlassReleaseNotes -BuildNumber $BuildNumber -Summary $summary -WikiText $wikiText -PreviousTag $previousTag
    $wikiRevision = (Invoke-Git @('-C',$wikiDirectory,'rev-parse','HEAD')).Trim()
    Write-Host "Wiki Unreleased checked at revision $wikiRevision"
    Write-Host "Recovery after publication: Complete-GlassChangelog.ps1 -BuildNumber $BuildNumber -ExpectedWikiRevision $wikiRevision"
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
    $catalogCommand = "& '{0}' -PackageDirectory '{1}' -ReleaseTag '{2}' -Products @('platform64','platform32','settings64','settings32','openglassResources','symbols64','symbols32') -IncludeSetup -OutputPath '{3}'" -f $catalogScript.Replace("'", "''"), $work.Replace("'", "''"), $tag.Replace("'", "''"), $manifestPath.Replace("'", "''")
    $catalogCommand = '$ErrorActionPreference = "Stop"; ' + $catalogCommand
    $encodedCommand = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($catalogCommand))
    & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand $encodedCommand
    if ($LASTEXITCODE -ne 0) { throw 'Release catalog generation failed.' }
    $catalog = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    foreach ($id in @('platform64','platform32','settings64','settings32','symbols64','symbols32')) {
        $product = @($catalog.products | Where-Object { $_.id -eq $id })
        if ($product.Count -ne 1 -or [version]$product[0].version -ne $version) { throw "Bundle/MSI version mismatch: $id vs $BuildNumber." }
    }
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
    $releaseId = [long](Invoke-Gh @('api',"repos/$repo/releases/tags/$tag",'--jq','.id'))
    $responsePath = Join-Path $work 'upload-response.json'
    $uploadPaths = @($snapshotPaths) + @($manifestPath)
    # The catalog must be the last uploaded asset.
    for ($i = 0; $i -lt $uploadPaths.Count; $i++) {
        $uploadPath = $uploadPaths[$i]
        Write-Host ("Uploading {0}/{1}: {2} ({3:N1} MiB)" -f ($i + 1), $uploadPaths.Count, [IO.Path]::GetFileName($uploadPath), ((Get-Item -LiteralPath $uploadPath).Length / 1MB))
        Send-ReleaseAsset -Path $uploadPath -ReleaseId $releaseId -ResponsePath $responsePath
        Write-Host ("Uploaded {0}/{1}" -f ($i + 1), $uploadPaths.Count)
    }
    $download = Join-Path $work 'download'
    New-Item -ItemType Directory -Path $download | Out-Null
    Write-Host 'Downloading uploaded assets for SHA-256 verification...'
    Invoke-Gh @('release','download',$tag,'--repo',$repo,'--dir',$download) | Out-Host
    foreach ($file in $allFiles) {
        $actual = (Get-FileHash -LiteralPath (Join-Path $download $file) -Algorithm SHA256).Hash
        if ($actual -ne $hashes[$file]) { throw "Uploaded SHA-256 mismatch: $file" }
    }
    Invoke-Gh @('release','edit',$tag,'--repo',$repo,'--draft=false','--latest') | Out-Host
    $published = $true
    Write-Host "Published: https://github.com/$repo/releases/tag/$tag"
    & (Join-Path $PSScriptRoot 'Complete-GlassChangelog.ps1') -BuildNumber $BuildNumber -ExpectedWikiRevision $wikiRevision

} catch {
    if ($published) { Write-Warning "Release is published. Wiki finalization failed; do NOT republish. Run Complete-GlassChangelog.ps1 -BuildNumber $BuildNumber -ExpectedWikiRevision $wikiRevision after inspecting Wiki." }
    elseif ($created) { Write-Warning "Publication did not finish. Inspect draft/release $tag on GitHub. Nothing will be deleted or overwritten automatically." }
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
