#Requires -Version 5.1
# Only platform module linker PDBs, never compiler vc*.pdb or third-party files.
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][ValidateSet('x64','x86')][string]$Architecture,
    [Parameter(Mandatory=$true)][string]$SourceDirectory,
    [Parameter(Mandatory=$true)][string]$StageDirectory,
    [Parameter(Mandatory=$true)][string]$HarvestPath,
    [Parameter(Mandatory=$true)][string]$StatePath,
    [Parameter(Mandatory=$true)][string]$MsiPath,
    [Parameter(Mandatory=$true)][string]$Version,
    [string]$BuildInputs = '',
    [string]$BindOutputPath = '',
    [switch]$Commit,
    [switch]$Force
)
Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false)
$pendingPath = $StatePath + '.pending'
if ($Commit) {
    # Called only after Build and signing succeeded. Never mark failed packaging current.
    $pending = Get-Content -LiteralPath $pendingPath -Raw | ConvertFrom-Json
    $pending | Add-Member -NotePropertyName msiSha256 -NotePropertyValue (Get-FileHash -LiteralPath $MsiPath -Algorithm SHA256).Hash -Force
    [IO.File]::WriteAllText($StatePath, ($pending | ConvertTo-Json -Depth 6), $utf8)
    return
}
[void][version]::Parse($Version)
if (-not ('GlassSymbolIdentity' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'GlassSymbolIdentity.cs') }
$source = [IO.Path]::GetFullPath($SourceDirectory)
$stage = [IO.Path]::GetFullPath($StageDirectory)
if ($stage.TrimEnd('\') -eq $source.TrimEnd('\')) { throw 'Symbol staging must not be the build directory.' }
$modules = @('GlassCompat.dll','GlassCore.dll','WndCompat.dll','ExplorerCompat.dll','TaskbarCompat.dll','UICompat.dll',
    'GlassShellSparse\GlassShellExt.dll','GlassShellSparse\GlassShellHost.exe')
$entries = @()
foreach ($relative in $modules) {
    $binary = Join-Path $source $relative
    $pdbRelative = [IO.Path]::ChangeExtension($relative, '.pdb')
    $pdb = Join-Path $source $pdbRelative
    foreach ($path in @($binary,$pdb)) {
        $item = Get-Item -LiteralPath $path
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Not a regular module/symbol file: $path" }
    }
    $identity = [GlassSymbolIdentity]::Verify($binary, $pdb, $Architecture)
    $entries += [ordered]@{ file=$pdbRelative; binary=$relative; identity=$identity;
        sha256=(Get-FileHash -LiteralPath $pdb -Algorithm SHA256).Hash;
        binarySha256=(Get-FileHash -LiteralPath $binary -Algorithm SHA256).Hash }
}
# Hash packaging rules as well as content. Timestamp-only changes do not rebuild MSI.
$rules = @()
foreach ($path in @($PSCommandPath, (Join-Path $PSScriptRoot 'GlassSymbolIdentity.cs'), (Join-Path $PSScriptRoot 'Generate-HarvestWxs.ps1')) + @($BuildInputs -split ';' | Where-Object { $_ })) {
    $rules += (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
}
$description = [ordered]@{ architecture=$Architecture; version=$Version; entries=$entries; rules=$rules }
$json = $description | ConvertTo-Json -Depth 6
$hasher = [Security.Cryptography.SHA256]::Create()
try { $fingerprint = [BitConverter]::ToString($hasher.ComputeHash($utf8.GetBytes($json))).Replace('-','') }
finally { $hasher.Dispose() }
$old = $null
if (Test-Path -LiteralPath $StatePath) {
    try { $old = Get-Content -LiteralPath $StatePath -Raw | ConvertFrom-Json } catch { $old = $null }
}
$current = $false
try {
    $current = -not $Force -and $null -ne $old -and $old.fingerprint -eq $fingerprint -and
        (Test-Path -LiteralPath $MsiPath -PathType Leaf) -and (Test-Path -LiteralPath $HarvestPath -PathType Leaf) -and
        (Test-Path -LiteralPath $pendingPath -PathType Leaf) -and
        $old.msiSha256 -eq (Get-FileHash -LiteralPath $MsiPath -Algorithm SHA256).Hash -and
        $old.harvestSha256 -eq (Get-FileHash -LiteralPath $HarvestPath -Algorithm SHA256).Hash
    foreach ($entry in $entries) {
        $staged = Join-Path $stage $entry.file
        if (-not (Test-Path -LiteralPath $staged -PathType Leaf) -or (Get-FileHash -LiteralPath $staged -Algorithm SHA256).Hash -ne $entry.sha256) { $current = $false; break }
    }
} catch { $current = $false }
if ($current) {
    [IO.File]::WriteAllText($StatePath + '.current', 'true', $utf8)
    Write-Host "GlassSymbols $Architecture unchanged: MSI packaging is current."; return
}
# All identities were validated first. Fresh staging removes obsolete symbols.
if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stage | Out-Null
foreach ($entry in $entries) {
    $dest = Join-Path $stage $entry.file
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dest) | Out-Null
    Copy-Item -LiteralPath (Join-Path $source $entry.file) -Destination $dest
    if ((Get-FileHash -LiteralPath $dest -Algorithm SHA256).Hash -ne $entry.sha256 -or
        (Get-FileHash -LiteralPath (Join-Path $source $entry.binary) -Algorithm SHA256).Hash -ne $entry.binarySha256) {
        throw 'Build outputs changed during symbols staging. Finish module builds before packaging.'
    }
}
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $HarvestPath) | Out-Null
& (Join-Path $PSScriptRoot 'Generate-HarvestWxs.ps1') -StagingDir $stage -OutFile $HarvestPath -ComponentGroupId 'GlassPlatformSymbols' -RootDirectoryId 'INSTALLDIR'
# A content change forces WiX binding even when source timestamps were preserved.
Add-Content -LiteralPath $HarvestPath -Encoding UTF8 -Value "<!-- Symbols fingerprint: $fingerprint -->"
[IO.File]::WriteAllText($pendingPath, (@{fingerprint=$fingerprint; harvestSha256=(Get-FileHash -LiteralPath $HarvestPath -Algorithm SHA256).Hash} | ConvertTo-Json), $utf8)
# Prevent an old final MSI from making failed packaging appear publishable.
if (Test-Path -LiteralPath $MsiPath) { Remove-Item -LiteralPath $MsiPath -Force }
if ($BindOutputPath -and (Test-Path -LiteralPath $BindOutputPath)) { Remove-Item -LiteralPath $BindOutputPath -Force }
[IO.File]::WriteAllText($StatePath + '.current', 'false', $utf8)
Write-Host "GlassSymbols ${Architecture}: validated $($entries.Count) PDBs; rebuilding MSI."
