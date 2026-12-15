#Requires -Version 5.1
# Packages verified full linker PDBs for the 6 platform modules plus GlassSettings.Native
# into GlassSymbols-{x64,x86}.zip next to the built MSI packages. Never includes vc*.pdb,
# third-party PDBs, GlassShellExt, or GlassShellHost.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidateSet('x64', 'x86')][string]$Architecture,
    [Parameter(Mandatory = $true)][string]$SourceDirectory,
    [Parameter(Mandatory = $true)][string]$OutputZipPath,
    [Parameter(Mandatory = $true)][string]$StatePath,
    [Parameter(Mandatory = $true)][string]$Version,
    [switch]$Force
)
Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

$utf8 = [Text.UTF8Encoding]::new($false)
[void][version]::Parse($Version)

if (-not ('GlassSymbolIdentity' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot 'GlassSymbolIdentity.cs')
}
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$source = [IO.Path]::GetFullPath($SourceDirectory)
$outputZip = [IO.Path]::GetFullPath($OutputZipPath)
$stateFile = [IO.Path]::GetFullPath($StatePath)

# Exact 7 shipped native modules covered by the crash report symbol archive.
$modules = @(
    'GlassCompat.dll',
    'GlassCore.dll',
    'WndCompat.dll',
    'ExplorerCompat.dll',
    'TaskbarCompat.dll',
    'UICompat.dll',
    'GlassSettings.Native.dll'
)

$entries = @()
foreach ($binaryName in $modules) {
    $binaryPath = Join-Path $source $binaryName
    $pdbName = [IO.Path]::ChangeExtension($binaryName, '.pdb')
    $pdbPath = Join-Path $source $pdbName
    foreach ($path in @($binaryPath, $pdbPath)) {
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "Missing required module or PDB for GlassSymbols-${Architecture}: $path"
        }
        $item = Get-Item -LiteralPath $path
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Not a regular module/symbol file: $path"
        }
    }

    $id = [GlassSymbolIdentity]::VerifyIdentity($binaryPath, $pdbPath, $Architecture)
    $pdbInfo = Get-Item -LiteralPath $pdbPath
    $entries += [ordered]@{
        binary       = $binaryName
        pdb          = $pdbName
        pdbId        = $id.PdbId
        identity     = $id.ToString()
        sha256       = (Get-FileHash -LiteralPath $pdbPath -Algorithm SHA256).Hash.ToLowerInvariant()
        binarySha256 = (Get-FileHash -LiteralPath $binaryPath -Algorithm SHA256).Hash.ToLowerInvariant()
        size         = [long]$pdbInfo.Length
    }
}

# Hash packaging rules as well as validated module/PDB content.
$rules = @(
    (Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash.ToLowerInvariant(),
    (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'GlassSymbolIdentity.cs') -Algorithm SHA256).Hash.ToLowerInvariant()
)

$description = [ordered]@{
    schemaVersion = 1
    architecture  = $Architecture
    version       = $Version
    entries       = $entries
    rules         = $rules
}
$descriptionJson = $description | ConvertTo-Json -Depth 6
$hasher = [Security.Cryptography.SHA256]::Create()
try {
    $fingerprint = [BitConverter]::ToString($hasher.ComputeHash($utf8.GetBytes($descriptionJson))).Replace('-', '').ToLowerInvariant()
} finally {
    $hasher.Dispose()
}

$oldState = $null
if (Test-Path -LiteralPath $stateFile -PathType Leaf) {
    try { $oldState = Get-Content -LiteralPath $stateFile -Raw | ConvertFrom-Json } catch { $oldState = $null }
}

$isCurrent = $false
try {
    $isCurrent = -not $Force -and $null -ne $oldState -and
        $oldState.fingerprint -eq $fingerprint -and
        (Test-Path -LiteralPath $outputZip -PathType Leaf) -and
        $oldState.zipSha256 -eq (Get-FileHash -LiteralPath $outputZip -Algorithm SHA256).Hash.ToLowerInvariant()
} catch {
    $isCurrent = $false
}

if ($isCurrent) {
    Write-Host "GlassSymbols-${Architecture}.zip unchanged: symbol archive is current ($Version)."
    return
}

$outDir = Split-Path -Parent $outputZip
if (-not (Test-Path -LiteralPath $outDir)) {
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
}
$stateDir = Split-Path -Parent $stateFile
if (-not (Test-Path -LiteralPath $stateDir)) {
    New-Item -ItemType Directory -Force -Path $stateDir | Out-Null
}

$manifest = [ordered]@{
    schemaVersion = 1
    architecture  = $Architecture
    version       = $Version
    entries       = @($entries | ForEach-Object {
        [ordered]@{
            binary = $_.binary
            pdb    = $_.pdb
            pdbId  = $_.pdbId
            sha256 = $_.sha256
            size   = $_.size
        }
    })
}
$manifestJson = $manifest | ConvertTo-Json -Depth 6

$tempZip = "$outputZip." + [guid]::NewGuid().ToString('N') + '.tmp'
try {
    $fs = New-Object IO.FileStream($tempZip, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        $archive = New-Object IO.Compression.ZipArchive($fs, [IO.Compression.ZipArchiveMode]::Create, $false)
        try {
            foreach ($entry in $entries) {
                $pdbPath = Join-Path $source $entry.pdb
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                    $archive,
                    $pdbPath,
                    $entry.pdb,
                    [IO.Compression.CompressionLevel]::Optimal)
            }

            $manifestEntry = $archive.CreateEntry('symbols-manifest.json', [IO.Compression.CompressionLevel]::Optimal)
            $manifestStream = $manifestEntry.Open()
            try {
                $manifestBytes = $utf8.GetBytes($manifestJson)
                $manifestStream.Write($manifestBytes, 0, $manifestBytes.Length)
            } finally {
                $manifestStream.Dispose()
            }
        } finally {
            $archive.Dispose()
        }
    } finally {
        $fs.Dispose()
    }

    # Re-verify source outputs did not change during archiving (guards concurrent rebuilds).
    foreach ($entry in $entries) {
        $pdbPath = Join-Path $source $entry.pdb
        $binaryPath = Join-Path $source $entry.binary
        if ((Get-FileHash -LiteralPath $pdbPath -Algorithm SHA256).Hash.ToLowerInvariant() -ne $entry.sha256 -or
            (Get-FileHash -LiteralPath $binaryPath -Algorithm SHA256).Hash.ToLowerInvariant() -ne $entry.binarySha256) {
            throw "Build outputs changed while packaging GlassSymbols-${Architecture}.zip. Finish module builds first."
        }
    }

    if ([IO.File]::Exists($outputZip)) {
        [IO.File]::Replace($tempZip, $outputZip, [NullString]::Value)
    } else {
        [IO.File]::Move($tempZip, $outputZip)
    }

    $zipSha256 = (Get-FileHash -LiteralPath $outputZip -Algorithm SHA256).Hash.ToLowerInvariant()
    $stateObj = [ordered]@{
        fingerprint = $fingerprint
        version     = $Version
        zipSha256   = $zipSha256
    }
    [IO.File]::WriteAllText($stateFile, ($stateObj | ConvertTo-Json -Depth 4), $utf8)
    $sizeMb = (Get-Item -LiteralPath $outputZip).Length / 1MB
    Write-Host ("GlassSymbols-{0}.zip packaged ({1} PDBs, {2:N1} MiB, {3})." -f $Architecture, $entries.Count, $sizeMb, $Version)
} finally {
    if ([IO.File]::Exists($tempZip)) {
        [IO.File]::Delete($tempZip)
    }
}
