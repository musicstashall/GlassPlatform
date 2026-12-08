#Requires -Version 5.1
# Executable fixture tests. Does not build/install MSI or access GitHub.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$scripts = Join-Path $repo 'GlassSetup\msi\scripts'
Add-Type -Path (Join-Path $scripts 'GlassSymbolIdentity.cs')
$work = Join-Path ([IO.Path]::GetTempPath()) ('glass-symbols-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
function Assert($Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
function Must-Fail([scriptblock]$Action) {
    $failed = $false
    try { & $Action | Out-Null } catch { $failed = $true }
    Assert $failed 'Expected failure was not raised'
}
function Put32([byte[]]$Data, [int]$Offset, [uint32]$Value) { [BitConverter]::GetBytes($Value).CopyTo($Data, $Offset) }
function Put16([byte[]]$Data, [int]$Offset, [uint16]$Value) { [BitConverter]::GetBytes($Value).CopyTo($Data, $Offset) }
function Write-Pair([string]$Binary, [guid]$Guid, [uint32]$Age, [string]$Architecture) {
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Binary) | Out-Null
    $pdb = [IO.Path]::ChangeExtension($Binary, '.pdb')
    $b = New-Object byte[] 2048
    Put16 $b 0 0x5a4d; Put32 $b 0x3c 0x80; Put32 $b 0x80 0x4550
    $machine = if ($Architecture -eq 'x64') { 0x8664 } else { 0x14c }
    Put16 $b 0x84 $machine; Put16 $b 0x86 1
    $optSize = if ($Architecture -eq 'x64') { 240 } else { 224 }
    $magic = if ($Architecture -eq 'x64') { 0x20b } else { 0x10b }
    $num = if ($Architecture -eq 'x64') { 108 } else { 92 }
    Put16 $b 0x94 $optSize; Put16 $b 0x98 $magic
    Put32 $b (0x98 + $num) 16
    Put32 $b (0x98 + $num + 4 + 48) 0x1000
    Put32 $b (0x98 + $num + 4 + 52) 28
    $section = 0x98 + $optSize
    Put32 $b ($section + 12) 0x1000; Put32 $b ($section + 16) 1024; Put32 $b ($section + 20) 512
    $name = [Text.Encoding]::UTF8.GetBytes('D:\build machine\' + [IO.Path]::GetFileName($pdb) + [char]0)
    Put32 $b (512 + 12) 2; Put32 $b (512 + 16) (24 + $name.Length); Put32 $b (512 + 24) 576
    Put32 $b 576 0x53445352; $Guid.ToByteArray().CopyTo($b, 580); Put32 $b 596 $Age
    $name.CopyTo($b, 600)
    [IO.File]::WriteAllBytes($Binary, $b)
    $p = New-Object byte[] 3072
    [Text.Encoding]::ASCII.GetBytes("Microsoft C/C++ MSF 7.00`r`n" + [char]0x1a + "DS`0`0`0").CopyTo($p, 0)
    Put32 $p 32 512; Put32 $p 40 6; Put32 $p 44 16; Put32 $p 52 1
    Put32 $p 512 2 # directory block
    Put32 $p 1024 2; Put32 $p 1028 0; Put32 $p 1032 28; Put32 $p 1036 4
    Put32 $p 2048 20000404; Put32 $p 2056 $Age; $Guid.ToByteArray().CopyTo($p, 2060)
    [IO.File]::WriteAllBytes($pdb, $p)
}
try {
    $binary = Join-Path $work 'identity.dll'
    $guid = [guid]::NewGuid()
    foreach ($arch in @('x64','x86')) {
        Write-Pair $binary $guid 2 $arch
        $pdb = [IO.Path]::ChangeExtension($binary, '.pdb')
        Assert ([GlassSymbolIdentity]::Verify($binary,$pdb,$arch) -eq ($guid.ToString('N') + ':2')) 'Identity mismatch'
        $other = if ($arch -eq 'x64') { 'x86' } else { 'x64' }
        Must-Fail { [GlassSymbolIdentity]::Verify($binary,$pdb,$other) }
        $bad = [IO.File]::ReadAllBytes($pdb); Put32 $bad 2056 3; [IO.File]::WriteAllBytes($pdb,$bad)
        Must-Fail { [GlassSymbolIdentity]::Verify($binary,$pdb,$arch) }
        Write-Pair $binary $guid 2 $arch
        $bad = [IO.File]::ReadAllBytes($pdb); $bad[2060] = $bad[2060] -bxor 1; [IO.File]::WriteAllBytes($pdb,$bad)
        Must-Fail { [GlassSymbolIdentity]::Verify($binary,$pdb,$arch) }
        [IO.File]::WriteAllBytes($pdb, (New-Object byte[] 20))
        Must-Fail { [GlassSymbolIdentity]::ReadPdb($pdb) }
        [IO.File]::WriteAllBytes($binary, (New-Object byte[] 20))
        Must-Fail { [GlassSymbolIdentity]::ReadPe($binary,$arch) }
    }
    $source = Join-Path $work "build's outputs"
    $modules = @('GlassCompat.dll','GlassCore.dll','WndCompat.dll','ExplorerCompat.dll','TaskbarCompat.dll','UICompat.dll',
        'GlassShellSparse\GlassShellExt.dll','GlassShellSparse\GlassShellHost.exe')
    foreach ($module in $modules) { Write-Pair (Join-Path $source $module) ([guid]::NewGuid()) 1 'x64' }
    $parameters = @{
        Architecture='x64'; SourceDirectory=$source; StageDirectory=(Join-Path $work 'stage');
        HarvestPath=(Join-Path $work 'obj\symbols.wxs'); StatePath=(Join-Path $work 'obj\state.json');
        MsiPath=(Join-Path $work 'symbols.msi'); Version='2.0.0.134'
    }
    $stageScript = Join-Path $scripts 'Stage-PlatformSymbols.ps1'
    & $stageScript @parameters
    Assert (-not (Test-Path -LiteralPath $parameters.StatePath)) 'Failed/unbuilt package must not have a committed state'
    [IO.File]::WriteAllText($parameters.MsiPath, 'fixture MSI stand-in')
    & $stageScript @parameters -Commit
    $before = (Get-Item -LiteralPath $parameters.HarvestPath).LastWriteTimeUtc
    & $stageScript @parameters
    Assert ((Get-Item -LiteralPath $parameters.HarvestPath).LastWriteTimeUtc -eq $before) 'Unchanged package rewrote harvest'
    Assert (Test-Path -LiteralPath $parameters.MsiPath) 'Unchanged package removed MSI'
    # Same GUID+age, different contents: must rebuild based on content, not identity alone.
    $pdb = Join-Path $source 'GlassCore.pdb'; $bytes = [IO.File]::ReadAllBytes($pdb); $bytes[3000] = 1
    [IO.File]::WriteAllBytes($pdb,$bytes)
    [IO.File]::WriteAllText((Join-Path $parameters.StageDirectory 'obsolete.pdb'), 'old')
    & $stageScript @parameters
    Assert (-not (Test-Path -LiteralPath $parameters.MsiPath)) 'Changed symbols retained old MSI'
    Assert (-not (Test-Path -LiteralPath (Join-Path $parameters.StageDirectory 'obsolete.pdb'))) 'Obsolete staging file retained'
    [IO.File]::WriteAllText($parameters.MsiPath, 'new MSI stand-in'); & $stageScript @parameters -Commit
    & $stageScript @parameters -Force
    Assert (-not (Test-Path -LiteralPath $parameters.MsiPath)) 'Force did not invalidate MSI'
    [IO.File]::WriteAllText($parameters.MsiPath, 'new MSI stand-in'); & $stageScript @parameters -Commit
    $parameters.Version = '2.0.0.135'
    & $stageScript @parameters
    Assert (-not (Test-Path -LiteralPath $parameters.MsiPath)) 'Version change did not invalidate MSI'
    Remove-Item -LiteralPath (Join-Path $source 'GlassCore.pdb')
    Must-Fail { & $stageScript @parameters }
    Write-Host 'Platform symbols identity and incremental staging tests passed.'
} finally { Remove-Item -LiteralPath $work -Recurse -Force }
