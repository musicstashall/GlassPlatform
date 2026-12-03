#Requires -Version 5.1
<#
.SYNOPSIS
    GlassPlatform MSI-guard diagnostics v2 (read-only; changes nothing).

.DESCRIPTION
    Collects data to analyze refusals like:
      "Snapshot refused unverified MSI paths: product={...} detail=component {...} (state=-7) status=2"
    and to check the hypothesis "the new installer no longer understands old packages":

    1. MSI state, properties (VersionString/LocalPackage/InstallLocation/PackageCode)
       and ARP entries of all managed products (current, legacy, upgrade codes, Resources, SUT).
    2. Install roots registry HKLM\Software\GlassPlatform (InstallPathX64/InstallPathX86 -
       the fixed roots the snapshot guard uses).
    3. For each installed cached MSI:
       - guard "unsupported" table check (CustomAction/RemoveFile/... see GlassInstallMsi.cpp);
       - schema probes (Component.Condition / File.FileSize / Component.FileName / ...);
       - MsiGetComponentPathW states for all components (same SQL as the guard) plus a
         simulated CheckProductFileRoots verdict;
       - for anomalous components (state other than LOCAL/ABSENT, in particular -7 NOTUSED):
         HKCR\Installer\Components and Features registry keys, key path, component files,
         owning feature state;
       - pure-SQL dumps of Component/File/FeatureComponents/Feature/Directory/MsiFileHash
         (and CreateFolder/RemoveFile/CustomAction when present). No MsiDatabaseExportW.
    4. Maintenance cache state C:\ProgramData\Packages\GlassPlatform
       (Installer\Active + GlassSetup.exe hash, Current\GlassSetup.exe, Work-*) -
       for the silent "Open maintenance" button in GlassSettings.
    5. GlassSettings registry (Software\StanislavKa\GlassPlatform\GlassSettings):
       GlassUpdatePending* and related values.
    6. Copies of recent GlassSetup logs from C:\Windows\Temp.

    Result: $OutRoot folder (diagnostic.log, table dumps, MSI copies) and a ZIP archive
    created next to it in the finally block (attempted even if an earlier section fails).

    v2 changes (after the first VM run stopped mid-way):
    - pure ASCII file (Windows PowerShell 5.1 reads BOM-less scripts as ANSI);
    - Write-Log never throws (Add-Content retries, console fallback);
    - ErrorActionPreference=Stop + per-product/per-section try/catch + global try/finally;
    - table dumps via SQL views instead of MsiDatabaseExportW;
    - component states and registry dumps run BEFORE table dumps;
    - Summary + ZIP are created in finally, with a SCRIPT-END marker in the log.

.PARAMETER OutRoot
    Output folder for the log and artifacts. Default: %TEMP%\GlassMsiDiag-<timestamp>.

.PARAMETER SkipPackageCopies
    Do not copy cached MSIs into the output folder (smaller archive; the SQL dumps are
    still sufficient for schema/state analysis).

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\Diagnose-MsiGuard.ps1
    Run elevated: reading HKCR\Installer\Components/Features without elevation
    may return an incomplete picture.

.NOTES
    Everything only reads the registry/MSI and copies files. No install/uninstall is performed.
#>
[CmdletBinding()]
param(
    [string]$OutRoot,
    [switch]$SkipPackageCopies
)

$ErrorActionPreference = 'Stop'

if (-not $OutRoot) {
    $OutRoot = Join-Path $env:TEMP ('GlassMsiDiag-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}
New-Item -ItemType Directory -Path $OutRoot -Force | Out-Null
$script:LogPath = Join-Path $OutRoot 'diagnostic.log'
if (Test-Path -LiteralPath $script:LogPath) { Remove-Item -LiteralPath $script:LogPath -Force }

function Write-Log {
    param([string]$Text)
    $line = '{0:HH:mm:ss.fff} | {1}' -f (Get-Date), $Text
    Write-Host $line
    for ($attempt = 0; $attempt -lt 3; $attempt++) {
        try {
            Add-Content -LiteralPath $script:LogPath -Value $line -Encoding UTF8
            return
        } catch {
            Start-Sleep -Milliseconds 150
        }
    }
    Write-Host ('LOG-WRITE-FAILED: ' + $line)
}

function Write-Section {
    param([string]$Text)
    Write-Log ''
    Write-Log ('==== ' + $Text + ' ====')
}

# ---------------------------------------------------------------------------
# msi.dll interop
# ---------------------------------------------------------------------------
$nativeSource = @'
using System;
using System.Collections.Generic;
using System.Text;
using System.Runtime.InteropServices;

public static class GlassMsiDiagNative
{
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    public static extern int MsiQueryProductStateW(string product);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    public static extern uint MsiGetProductInfoW(string product, string property, StringBuilder value, ref int size);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    public static extern int MsiGetComponentPathW(string product, string component, StringBuilder path, ref int size);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    public static extern uint MsiOpenDatabaseW(string path, uint mode, out IntPtr db);

    [DllImport("msi.dll")]
    public static extern uint MsiCloseHandle(IntPtr handle);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    public static extern uint MsiDatabaseOpenViewW(IntPtr db, string sql, out IntPtr view);

    [DllImport("msi.dll")]
    public static extern uint MsiViewExecute(IntPtr view, IntPtr record);

    [DllImport("msi.dll")]
    public static extern uint MsiViewFetch(IntPtr view, out IntPtr record);

    [DllImport("msi.dll")]
    public static extern uint MsiViewClose(IntPtr view);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    public static extern uint MsiRecordGetStringW(IntPtr record, int field, StringBuilder buffer, ref int size);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    public static extern int MsiDatabaseIsTablePersistentW(IntPtr db, string table);

    public const int NoMoreItems = 259; // ERROR_NO_MORE_ITEMS

    public static string StateName(int state)
    {
        switch (state)
        {
            case -7: return "NOTUSED (component disabled)";
            case -6: return "BADCONFIG";
            case -5: return "INCOMPLETE";
            case -4: return "SOURCEABSENT";
            case -3: return "MOREDATA";
            case -2: return "INVALIDARG";
            case -1: return "UNKNOWN";
            case 0: return "BROKEN";
            case 1: return "ADVERTISED/REMOVED";
            case 2: return "ABSENT";
            case 3: return "LOCAL";
            case 4: return "SOURCE";
            case 5: return "DEFAULT";
            default: return "?";
        }
    }

    // First row, first column: value | "<null>" | "<no rows>" | "ERR:<code>"
    public static string QueryFirst(IntPtr db, string sql)
    {
        IntPtr view = IntPtr.Zero;
        uint rc = MsiDatabaseOpenViewW(db, sql, out view);
        if (rc != 0) return "ERR:" + rc;
        try
        {
            rc = MsiViewExecute(view, IntPtr.Zero);
            if (rc != 0) return "ERR:" + rc;
            IntPtr record = IntPtr.Zero;
            rc = MsiViewFetch(view, out record);
            if (rc == NoMoreItems) return "<no rows>";
            if (rc != 0 || record == IntPtr.Zero) return "ERR:" + rc;
            try
            {
                var buffer = new StringBuilder(4096);
                int size = buffer.Capacity;
                rc = MsiRecordGetStringW(record, 1, buffer, ref size);
                if (rc != 0) return "ERR:" + rc;
                return size == 0 ? "<null>" : buffer.ToString();
            }
            finally { MsiCloseHandle(record); }
        }
        finally { MsiViewClose(view); MsiCloseHandle(view); }
    }

    // All rows, one column -> values joined with '\n'. "ERR:<code>" on failure.
    public static string QueryColumn(IntPtr db, string sql, int column)
    {
        IntPtr view = IntPtr.Zero;
        uint rc = MsiDatabaseOpenViewW(db, sql, out view);
        if (rc != 0) return "ERR:" + rc;
        var result = new List<string>();
        try
        {
            rc = MsiViewExecute(view, IntPtr.Zero);
            if (rc != 0) return "ERR:" + rc;
            for (; ;)
            {
                IntPtr record = IntPtr.Zero;
                rc = MsiViewFetch(view, out record);
                if (rc == NoMoreItems) break;
                if (rc != 0 || record == IntPtr.Zero) return "ERR:" + rc;
                try
                {
                    var buffer = new StringBuilder(4096);
                    int size = buffer.Capacity;
                    rc = MsiRecordGetStringW(record, column, buffer, ref size);
                    result.Add(rc != 0 ? "ERR:" + rc : (size == 0 ? "<null>" : buffer.ToString()));
                }
                finally { MsiCloseHandle(record); }
            }
            return string.Join("\n", result.ToArray());
        }
        finally { MsiViewClose(view); MsiCloseHandle(view); }
    }

    // Squashed AppId (Windows Installer SDK): reverse(G1)+reverse(G2)+reverse(G3)
    // + swapPairs(G4)+swapPairs(G5). Input: "{XXXXXXXX-YYYY-ZZZZ-AAAA-BBBBBBBBBBBB}".
    public static string SquashGuid(string guid)
    {
        if (guid == null || guid.Length != 38 || guid[0] != '{' || guid[37] != '}')
            return null;
        var output = new StringBuilder(32);
        for (int i = 7; i >= 0; i--) output.Append(guid[1 + i]);
        for (int i = 3; i >= 0; i--) output.Append(guid[10 + i]);
        for (int i = 3; i >= 0; i--) output.Append(guid[15 + i]);
        for (int i = 0; i < 4; i += 2) { output.Append(guid[20 + i + 1]); output.Append(guid[20 + i]); }
        for (int i = 0; i < 12; i += 2) { output.Append(guid[25 + i + 1]); output.Append(guid[25 + i]); }
        return output.ToString();
    }
}
'@

try {
    Add-Type -TypeDefinition $nativeSource -Language CSharp
} catch {
    Write-Log ('FATAL: interop compilation failed: ' + $_.Exception.Message)
    exit 1
}

# ---------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------
function Open-RegKey {
    param([string]$Hive, [int]$View, [string]$Path)
    try {
        $hiveEnum = if ($Hive -eq 'HKLM') { [Microsoft.Win32.RegistryHive]::LocalMachine } else { [Microsoft.Win32.RegistryHive]::CurrentUser }
        $viewEnum = if ($View -eq 64) { [Microsoft.Win32.RegistryView]::Registry64 } else { [Microsoft.Win32.RegistryView]::Registry32 }
        $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey($hiveEnum, $viewEnum)
        return $base.OpenSubKey($Path, $false)
    } catch { return $null }
}

function Write-RegValueText {
    param($Key, [string]$Name)
    try {
        $kind = $Key.GetValueKind($Name)
        $value = $Key.GetValue($Name)
        switch ($kind.ToString()) {
            'String' { if ([string]::IsNullOrEmpty($value)) { return '<EMPTY STRING>' } return $value }
            'ExpandString' { if ([string]::IsNullOrEmpty($value)) { return '<EMPTY STRING>' } return $value }
            'DWord' { return ('0x{0:X8} ({1})' -f [uint32]$value, $value) }
            'QWord' { return ([uint64]$value).ToString() }
            'Binary' { return ('<binary ' + ([byte[]]$value).Length + ' bytes>') }
            'MultiString' { return (($value | ForEach-Object { '"' + $_ + '"' }) -join ', ') }
            default { return ("<" + $kind.ToString() + ">") }
        }
    } catch { return ('<read error: ' + $_.Exception.Message + '>') }
}

function Write-RegistryKeyDump {
    param([string]$Hive, [int]$View, [string]$Path, [string]$Marker)
    $key = Open-RegKey $Hive $View $Path
    if (-not $key) {
        Write-Log ("  {0} {1}\{2}View{3}: <key not found>" -f $Marker, $Hive, $Path, $View)
        return
    }
    try {
        $names = $key.GetValueNames()
        if ($names.Count -eq 0) { Write-Log ("  {0} {1}\{2}View{3}: <no values>" -f $Marker, $Hive, $Path, $View) }
        foreach ($name in $names) {
            $text = Write-RegValueText $Key $name
            if ($text.Length -gt 300) { $text = $text.Substring(0, 300) + '...' }
            Write-Log ("  {0} {1}\{2}View{3}: [{4}] = {5}" -f $Marker, $Hive, $Path, $View, $name, $text)
        }
    } finally { $key.Close() }
}

function Get-ProductInfoString {
    param([string]$Code, [string]$Property)
    $buffer = New-Object System.Text.StringBuilder 2048
    $size = $buffer.Capacity
    $rc = [GlassMsiDiagNative]::MsiGetProductInfoW($Code, $Property, $buffer, [ref]$size)
    if ($rc -eq 0) { return $buffer.ToString() }
    if ($rc -eq 234) { # ERROR_INSUFFICIENT_BUFFER
        $buffer = New-Object System.Text.StringBuilder ([Math]::Max($size + 1, 64))
        $size = $buffer.Capacity
        $rc = [GlassMsiDiagNative]::MsiGetProductInfoW($Code, $Property, $buffer, [ref]$size)
        if ($rc -eq 0) { return $buffer.ToString() }
    }
    return ('ERR:' + $rc)
}

function Quote-Sql {
    param([string]$Value)
    return "'" + $Value.Replace("'", "''") + "'"
}

# Dumps one table via per-column SQL queries (no MsiDatabaseExportW).
function Write-SqlTableDump {
    param($Db, [string]$Table, [string[]]$Columns, [string]$Dir)
    $path = Join-Path $Dir ($Table + '.txt')
    $colData = @{}
    $maxRows = 0
    foreach ($c in $Columns) {
        $sql = 'SELECT `' + $c + '` FROM `' + $Table + '`'
        $vals = [GlassMsiDiagNative]::QueryColumn($Db, $sql, 1)
        if ($vals -like 'ERR:*') {
            $colData[$c] = $null
            Write-Log ('    dump ' + $Table + '.' + $c + ' = ' + $vals)
        } else {
            $arr = @()
            if ($vals -ne '') { $arr = @($vals -split "`n") }
            $colData[$c] = $arr
            if ($arr.Count -gt $maxRows) { $maxRows = $arr.Count }
        }
    }
    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add(($Columns -join "`t"))
    for ($i = 0; $i -lt $maxRows; $i++) {
        $row = @()
        foreach ($c in $Columns) {
            $arr = $colData[$c]
            if ($null -eq $arr) { $row += '<COLUMN-MISSING>' }
            elseif ($i -lt $arr.Count) { $row += $arr[$i] }
            else { $row += '' }
        }
        $lines.Add(($row -join "`t"))
    }
    Set-Content -LiteralPath $path -Value $lines -Encoding UTF8
    Write-Log ('    dump ' + $Table + ': rows=' + $maxRows + ' -> ' + $path)
}

# ---------------------------------------------------------------------------
# Product list (GlassInstallMsi.h + the family table in GlassInstallRollback.cpp)
# ---------------------------------------------------------------------------
$Products = @(
    @{ Code = '{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5071}'; Label = 'Platform-x64' },
    @{ Code = '{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5072}'; Label = 'Platform-x86' },
    @{ Code = '{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5073}'; Label = 'OpenGlass' },
    @{ Code = '{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5074}'; Label = 'Settings-x64' },
    @{ Code = '{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5075}'; Label = 'Settings-x86' },
    @{ Code = '{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5076}'; Label = 'SecureUxTheme-x64' },
    @{ Code = '{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5077}'; Label = 'SecureUxTheme-x86' },
    @{ Code = '{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5061}'; Label = 'Legacy-Platform-x64' },
    @{ Code = '{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5062}'; Label = 'Legacy-Platform-x86' },
    @{ Code = '{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5063}'; Label = 'Legacy-OpenGlass' },
    @{ Code = '{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5010}'; Label = 'Upgrade-Platform-x64' },
    @{ Code = '{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5020}'; Label = 'Upgrade-Platform-x86' },
    @{ Code = '{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5030}'; Label = 'Upgrade-OpenGlass' },
    @{ Code = '{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5040}'; Label = 'Upgrade-Settings-x64' },
    @{ Code = '{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5050}'; Label = 'Upgrade-Settings-x86' },
    @{ Code = '{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5080}'; Label = 'Upgrade-SecureUxTheme-x64' },
    @{ Code = '{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5090}'; Label = 'Upgrade-SecureUxTheme-x86' },
    @{ Code = '{6D6046DB-6B28-4F2C-8A7D-EB6CF13CBBD9}'; Label = 'OpenGlassResources-x64' }
)

$KnownRefusalComponent = '{48A4CC32-9BF0-5A38-8087-860E72DD1060}'
$GuardTables = @('CustomAction', 'RemoveFile', 'MoveFile', 'DuplicateFile',
                 'ServiceInstall', 'ServiceControl', 'Shortcut', 'RemoveRegistry')

$summaryInstalled = @()
$summaryAnomalies = @()
$summarySchema = @()

# ---------------------------------------------------------------------------
# Main (wrapped so that Summary + ZIP always run)
# ---------------------------------------------------------------------------
try {
    Write-Log 'Diagnose-MsiGuard v2 (ASCII, crash-resistant)'
    Write-Log 'SCRIPT-START'

    # -- Environment ---------------------------------------------------------
    Write-Section 'Environment'
    Write-Log ('Script: ' + $MyInvocation.MyCommand.Path)
    Write-Log ('Local time: ' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz'))
    Write-Log ('PowerShell: ' + $PSVersionTable.PSVersion.ToString())
    try {
        $nt = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
        Write-Log ('OS: ' + $nt.ProductName + ' build ' + $nt.CurrentBuildNumber + ' ' + [Environment]::OSVersion.VersionString)
    } catch { Write-Log ('OS: <read error>') }
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    $elevated = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    Write-Log ('User: ' + $identity.Name + ' elevated=' + $elevated)
    if (-not $elevated) {
        Write-Log 'WARNING: not elevated - HKCR\Installer\Components/Features reads may be incomplete.'
    }
    Write-Log ('OutRoot: ' + $OutRoot)
    Write-Log ('SkipPackageCopies: ' + $SkipPackageCopies.IsPresent)

    # -- Install roots (the guard fixedRoot source) ---------------------------
    Write-Section 'Install roots registry (HKLM\Software\GlassPlatform)'
    foreach ($view in @(64, 32)) {
        $key = Open-RegKey 'HKLM' $view 'Software\GlassPlatform'
        if ($key) {
            foreach ($n in @('InstallPath', 'InstallPathX64', 'InstallPathX86')) {
                $v = $key.GetValue($n)
                if ($null -eq $v) { $v = '<missing>' }
                Write-Log ('  View' + $view + ': ' + $n + '=' + $v)
            }
            $key.Close()
        } else {
            Write-Log ('  View' + $view + ': <key not found>')
        }
    }

    # -- Products --------------------------------------------------------------
    foreach ($product in $Products) {
        $code = $product.Code
        $label = $product.Label
        Write-Section ('Product ' + $label + ' ' + $code)
        $db = [IntPtr]::Zero
        try {
            $state = [GlassMsiDiagNative]::MsiQueryProductStateW($code)
            Write-Log ('MSI state: ' + $state + ' (' + [GlassMsiDiagNative]::StateName($state) + ')')

            # ARP (both views, both hives)
            $arpPath = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\' + $code
            foreach ($hive in @('HKLM', 'HKCU')) {
                foreach ($view in @(64, 32)) {
                    $key = Open-RegKey $hive $view $arpPath
                    if ($key) {
                        $parts = @()
                        foreach ($n in @('DisplayName', 'DisplayVersion', 'UninstallString', 'QuietUninstallString', 'NoRemove', 'WindowsInstaller')) {
                            $v = $key.GetValue($n)
                            if ($null -ne $v) { $parts += ($n + '=' + $v) }
                        }
                        $key.Close()
                        if ($parts.Count -gt 0) { Write-Log ('ARP ' + $hive + '/View' + $view + ': ' + ($parts -join ' | ')) }
                    }
                }
            }

            if ($state -ne 5) {
                if ($state -eq 1) { Write-Log 'Product is advertised (not installed locally) - deep inspection skipped.' }
                continue
            }
            $summaryInstalled += ($label + ' ' + $code)

            # Product properties
            $versionString = Get-ProductInfoString $code 'VersionString'
            $productName = Get-ProductInfoString $code 'ProductName'
            $installLocation = Get-ProductInfoString $code 'InstallLocation'
            $packageCode = Get-ProductInfoString $code 'PackageCode'
            $localPackage = Get-ProductInfoString $code 'LocalPackage'
            Write-Log ('VersionString: ' + $versionString)
            Write-Log ('ProductName: ' + $productName)
            Write-Log ('InstallLocation: ' + $installLocation)
            Write-Log ('PackageCode: ' + $packageCode)
            Write-Log ('LocalPackage: ' + $localPackage)

            # Cached MSI copy
            $msiForDb = $null
            if ($localPackage -notlike 'ERR:*' -and $localPackage -and (Test-Path -LiteralPath $localPackage)) {
                if (-not $SkipPackageCopies) {
                    $msiDir = Join-Path $OutRoot 'msi'
                    New-Item -ItemType Directory -Path $msiDir -Force | Out-Null
                    $msiDest = Join-Path $msiDir ($label + '-' + $code.Trim('{}') + '.msi')
                    try {
                        Copy-Item -LiteralPath $localPackage -Destination $msiDest -Force
                        Write-Log ('Cached MSI copied: ' + $msiDest)
                        $msiForDb = $localPackage
                    } catch { Write-Log ('MSI copy failed: ' + $_.Exception.Message) }
                } else {
                    $msiForDb = $localPackage
                }
            } else {
                Write-Log 'LocalPackage unavailable or file missing - MSI inspection skipped.'
                continue
            }
            if (-not $msiForDb) {
                Write-Log 'No cached MSI path (copy failed) - product skipped.'
                continue
            }

            # Open the database
            $openRc = [GlassMsiDiagNative]::MsiOpenDatabaseW($msiForDb, 0, [ref]$db) # MSIDBOPEN_READONLY = 0
            if ($openRc -ne 0 -or $db -eq [IntPtr]::Zero) {
                Write-Log ('MsiOpenDatabaseW failed: rc=' + $openRc)
                continue
            }

            # Tables the guard treats as opaque (they must be absent: raw=2 NONE)
            Write-Log 'Guard tables (persistentRaw: 0=FALSE, 1=TRUE/persistent, 2=NONE/absent):'
            foreach ($t in $GuardTables) {
                $raw = [GlassMsiDiagNative]::MsiDatabaseIsTablePersistentW($db, $t)
                $note = ''
                if ($raw -ne 2) { $note = '  <-- guard would refuse: Unsupported MSI table' }
                Write-Log ('  ' + $t + ' = ' + $raw + $note)
            }
            foreach ($t in @('CreateFolder', 'MsiFileHash', 'Component', 'File', 'Feature', 'FeatureComponents', 'Directory')) {
                $raw = [GlassMsiDiagNative]::MsiDatabaseIsTablePersistentW($db, $t)
                Write-Log ('  ' + $t + ' = ' + $raw)
            }

            # Schema probes
            $probes = @(
                @('Component', 'Condition'), @('Component', 'ComponentId'), @('Component', 'Directory_'),
                @('Component', 'FileName'), @('Component', 'ComponentFlags'),
                @('File', 'File'), @('File', 'Component_'), @('File', 'FileName'),
                @('File', 'FileSize'), @('File', 'Version'), @('File', 'Language'), @('File', 'Attributes')
            )
            Write-Log 'Schema probes (first value; ERR:* = column missing, <no rows> = empty table):'
            foreach ($p in $probes) {
                $sql = 'SELECT `' + $p[1] + '` FROM `' + $p[0] + '`'
                $r = [GlassMsiDiagNative]::QueryFirst($db, $sql)
                Write-Log ('  ' + $p[0] + '.' + $p[1] + ' = ' + $r)
                $summarySchema += ($label + ' ' + $p[0] + '.' + $p[1] + ' = ' + $r)
            }

            # Output dir for dumps/CSV
            $tableDir = $null
            try {
                $tableDir = Join-Path $OutRoot ('tables\' + $code.Trim('{}'))
                New-Item -ItemType Directory -Path $tableDir -Force | Out-Null
            } catch { Write-Log ('tables dir failed: ' + $_.Exception.Message) }

            # Components: the same SQL as CheckProductFileRoots (runs BEFORE dumps)
            $fileComponentSql = 'SELECT `Component`.`ComponentId` FROM `File`, `Component` WHERE `File`.`Component_` = `Component`.`Component`'
            $joined = [GlassMsiDiagNative]::QueryColumn($db, $fileComponentSql, 1)
            $fileRowsRaw = [GlassMsiDiagNative]::QueryColumn($db, 'SELECT `Component_` FROM `File`', 1)
            if ($joined -like 'ERR:*' -or $fileRowsRaw -like 'ERR:*') {
                Write-Log ('Component query error: joined=' + $joined + ' fileRows=' + $fileRowsRaw)
            } else {
                $joinedList = @($joined -split "`n" | Where-Object { $_ -and $_ -ne '<null>' })
                $fileRowsList = @($fileRowsRaw -split "`n" | Where-Object { $_ -and $_ -ne '<null>' })
                $distinct = New-Object System.Collections.Generic.List[string]
                $seenIds = New-Object System.Collections.Generic.HashSet[string]
                foreach ($id in $joinedList) { if ($seenIds.Add($id)) { $distinct.Add($id) } }
                Write-Log ('File rows = ' + $fileRowsList.Count + ', join rows = ' + $joinedList.Count + ', distinct components = ' + $distinct.Count)
                if ($fileRowsList.Count -ne $joinedList.Count) {
                    Write-Log 'WARNING: File/join mismatch - the guard would report "Unmatched File components".'
                }

                # Component states
                $stateLines = New-Object System.Collections.Generic.List[string]
                $anomalies = New-Object System.Collections.Generic.List[object]
                $stateCount = @{}
                foreach ($id in $distinct) {
                    $pathBuf = New-Object System.Text.StringBuilder 32768
                    $size = $pathBuf.Capacity
                    $st = [GlassMsiDiagNative]::MsiGetComponentPathW($code, $id, $pathBuf, [ref]$size)
                    $p = $pathBuf.ToString()
                    $stateLines.Add(($id + ';' + $st + ';' + ($p -replace ';', ' ')))
                    if ($stateCount.ContainsKey($st)) { $stateCount[$st] = $stateCount[$st] + 1 } else { $stateCount[$st] = 1 }
                    if ($st -ne 3 -and $st -ne 2) {
                        $anomalies.Add([pscustomobject]@{ Id = $id; State = $st; Path = $p })
                    }
                }
                if ($tableDir) {
                    try {
                        $stateLines | Set-Content -LiteralPath (Join-Path $tableDir 'component-states.csv') -Encoding UTF8
                    } catch { Write-Log ('component-states.csv write failed: ' + $_.Exception.Message) }
                }
                foreach ($k in ($stateCount.Keys | Sort-Object)) {
                    Write-Log ('  state ' + $k + ' (' + [GlassMsiDiagNative]::StateName([int]$k) + '): ' + $stateCount[$k])
                }

                # Simulated guard verdict based on states
                if ($anomalies.Count -eq 0) {
                    Write-Log 'Verdict (component states): guard would PASS (all LOCAL/ABSENT).'
                } else {
                    foreach ($a in $anomalies) {
                        Write-Log ('VERDICT: guard would REFUSE - component ' + $a.Id + ' (state=' + $a.State + ')')
                        $summaryAnomalies += ($label + ' ' + $code + ' component ' + $a.Id + ' state=' + $a.State)
                    }
                }

                # Anomalies: detailed dump
                $squashed = [GlassMsiDiagNative]::SquashGuid($code)
                foreach ($a in $anomalies) {
                    Write-Log ('--- Anomalous component ' + $a.Id + ' state=' + $a.State + ' (' + [GlassMsiDiagNative]::StateName($a.State) + ')')
                    if ($a.Id -eq $KnownRefusalComponent) {
                        Write-Log '    <<< This is the component from the GlassSetup-2.log refusal (state=-7).'
                    }
                    $squashedComp = [GlassMsiDiagNative]::SquashGuid($a.Id)
                    Write-Log ('    Squashed product: ' + $squashed + ', squashed component: ' + $squashedComp)
                    Write-Log '    Components key: value name = squashed product code, data = key path (empty REG_SZ => state=-7 NOTUSED).'
                    # Locations MSI checks (ReactOS msi.c/registry.c, same layout as Windows):
                    # HKCU\Software\Microsoft\Installer\Components\<squashed> first, then HKLM\SOFTWARE\Classes\Installer\Components\<squashed>.
                    $compKeyLocations = @(
                        @('HKCU', 64, 'SOFTWARE\Microsoft\Installer\Components\' + $squashedComp),
                        @('HKCU', 32, 'SOFTWARE\Microsoft\Installer\Components\' + $squashedComp),
                        @('HKLM', 64, 'SOFTWARE\Classes\Installer\Components\' + $squashedComp),
                        @('HKLM', 32, 'SOFTWARE\Classes\Installer\Components\' + $squashedComp),
                        @('HKLM', 64, 'SOFTWARE\Classes\Installer\Components\' + $a.Id)
                    )
                    foreach ($loc in $compKeyLocations) {
                        $key = Open-RegKey $loc[0] $loc[1] $loc[2]
                        if ($key) {
                            $names = $key.GetValueNames()
                            if ($names.Count -eq 0) {
                                Write-Log ('    Components ' + $loc[0] + '/View' + $loc[1] + ' \' + $loc[2] + ': <no values>')
                            }
                            foreach ($name in $names) {
                                $text = Write-RegValueText $key $name
                                if ($text.Length -gt 300) { $text = $text.Substring(0, 300) + '...' }
                                $mark = ''
                                if ($squashed -and ($name -eq $squashed)) { $mark = '   <<< our product (key path for this component)' }
                                Write-Log ('    Components ' + $loc[0] + '/View' + $loc[1] + ': [' + $name + '] = ' + $text + $mark)
                            }
                            $key.Close()
                        } else {
                            Write-Log ('    Components ' + $loc[0] + '/View' + $loc[1] + ' \' + $loc[2] + ': <key not found>')
                        }
                    }
                    # MSI: component key, key path file name, files, features
                    $compKey = [GlassMsiDiagNative]::QueryFirst($db, 'SELECT `Component` FROM `Component` WHERE `ComponentId` = ' + (Quote-Sql $a.Id))
                    $keyPathName = [GlassMsiDiagNative]::QueryFirst($db, 'SELECT `FileName` FROM `Component` WHERE `ComponentId` = ' + (Quote-Sql $a.Id))
                    Write-Log ('    Component key = ' + $compKey + ', Component.FileName (keypath file) = ' + $keyPathName)
                    if ($compKey -notlike 'ERR:*' -and $compKey -and $compKey -ne '<null>') {
                        $fileNames = [GlassMsiDiagNative]::QueryColumn($db, 'SELECT `FileName` FROM `File` WHERE `Component_` = ' + (Quote-Sql $compKey), 1)
                        Write-Log ('    File rows of component: ' + ($fileNames -replace "`n", ', '))
                        $features = [GlassMsiDiagNative]::QueryColumn($db, 'SELECT `Feature_` FROM `FeatureComponents` WHERE `Component_` = ' + (Quote-Sql $compKey), 1)
                        Write-Log ('    Features owning component: ' + ($features -replace "`n", ', '))
                        if ($squashed) {
                            Write-RegistryKeyDump -Hive 'HKLM' -View 64 -Path ('SOFTWARE\Classes\Installer\Features\' + $squashed) -Marker '    Features (all values):'
                            if ($features -notlike 'ERR:*') {
                                $fkey = Open-RegKey 'HKLM' 64 ('SOFTWARE\Classes\Installer\Features\' + $squashed)
                                if ($fkey) {
                                    foreach ($f in ($features -split "`n" | Where-Object { $_ -and $_ -ne '<null>' })) {
                                        $v = $fkey.GetValue($f)
                                        if ($null -ne $v) { Write-Log ('    Feature ' + $f + ' state = ' + $v) }
                                    }
                                    $fkey.Close()
                                }
                            }
                        }
                    }
                    if ($a.Path) {
                        $under = '<n/a>'
                        if ($installLocation -and $installLocation -notlike 'ERR:*') {
                            $under = $a.Path.StartsWith($installLocation, [StringComparison]::OrdinalIgnoreCase).ToString()
                        }
                        $exists = Test-Path -LiteralPath $a.Path
                        Write-Log ('    KeyPath = ' + $a.Path + ' | under InstallLocation = ' + $under + ' | exists = ' + $exists)
                    } else {
                        Write-Log '    KeyPath = <empty> (state=-7/-1: empty key path - component disabled).'
                    }
                }
            }

            # Pure-SQL table dumps (last; each in its own guard)
            if ($tableDir) {
                try {
                    $dumpPlan = @(
                        @('Component', @('Component', 'ComponentId', 'Directory_', 'FileName', 'ComponentFlags', 'Condition')),
                        @('File', @('File', 'Component_', 'FileName', 'FileSize', 'Version', 'Language', 'Attributes')),
                        @('FeatureComponents', @('Feature_', 'Component_')),
                        @('Feature', @('Feature', 'Feature_Parent', 'Attributes')),
                        @('Directory', @('Directory', 'Directory_Parent', 'TargetFolder', 'DefaultDir')),
                        @('MsiFileHash', @('File_', 'Hash1', 'Hash2', 'Hash3', 'Hash4'))
                    )
                    foreach ($dp in $dumpPlan) {
                        try {
                            $raw = [GlassMsiDiagNative]::MsiDatabaseIsTablePersistentW($db, $dp[0])
                            if ($raw -eq 2) { Write-Log ('    dump ' + $dp[0] + ': table absent (raw=2)'); continue }
                            Write-SqlTableDump -Db $db -Table $dp[0] -Columns $dp[1] -Dir $tableDir
                        } catch { Write-Log ('    dump ' + $dp[0] + ' failed: ' + $_.Exception.Message) }
                    }
                    $optionalPlan = @(
                        @('CreateFolder', @('Component_', 'Directory_')),
                        @('RemoveFile', @('Component_', 'DirProperty', 'FileName')),
                        @('CustomAction', @('Action', 'Type', 'Source', 'Target'))
                    )
                    foreach ($dp in $optionalPlan) {
                        try {
                            $raw = [GlassMsiDiagNative]::MsiDatabaseIsTablePersistentW($db, $dp[0])
                            if ($raw -ne 2) { Write-SqlTableDump -Db $db -Table $dp[0] -Columns $dp[1] -Dir $tableDir }
                        } catch { Write-Log ('    dump ' + $dp[0] + ' failed: ' + $_.Exception.Message) }
                    }
                } catch { Write-Log ('SQL dumps failed: ' + $_.Exception.Message) }
            }
        } catch {
            Write-Log ('ERROR product ' + $code + ': ' + $_.Exception.Message)
        } finally {
            if ($db -ne [IntPtr]::Zero) {
                try { [GlassMsiDiagNative]::MsiCloseHandle($db) | Out-Null } catch { }
            }
        }
    }

    # -- Maintenance cache (GlassSettings "Open maintenance") ------------------
    try {
        Write-Section 'Maintenance cache C:\ProgramData\Packages\GlassPlatform'
        $pkgRoot = 'C:\ProgramData\Packages\GlassPlatform'
        if (Test-Path -LiteralPath $pkgRoot) {
            try {
                Get-ChildItem -LiteralPath $pkgRoot -Force | ForEach-Object {
                    if ($_.PSIsContainer) { Write-Log ('  [dir]  ' + $_.Name) }
                    else { Write-Log ('  [file] ' + $_.Name + ' ' + $_.Length) }
                }
            } catch { Write-Log ('  listing error: ' + $_.Exception.Message) }

            $currentSetup = Join-Path $pkgRoot 'Current\GlassSetup.exe'
            if (Test-Path -LiteralPath $currentSetup) {
                try {
                    $h = (Get-FileHash -LiteralPath $currentSetup -Algorithm SHA256).Hash.ToLowerInvariant()
                    $v = (Get-Item -LiteralPath $currentSetup).VersionInfo.FileVersion
                    Write-Log ('  Current\GlassSetup.exe: present, FileVersion=' + $v + ', sha256=' + $h)
                } catch { Write-Log ('  Current\GlassSetup.exe: <error ' + $_.Exception.Message + '>') }
            } else {
                Write-Log '  Current\GlassSetup.exe: MISSING (legacy path used by older GlassSettings without Installer\Active)'
            }

            $active = Join-Path $pkgRoot 'Installer\Active'
            if (Test-Path -LiteralPath $active -PathType Leaf) {
                try {
                    $record = [System.IO.File]::ReadAllText($active).Trim()
                    Write-Log ('  Installer\Active: length=' + $record.Length)
                    if ($record.Length -eq 128 -and $record -match '^[0-9a-fA-F]+$') {
                        $folder = Join-Path $pkgRoot ('Installer\' + $record.Substring(0, 64))
                        $setup = Join-Path $folder 'GlassSetup.exe'
                        if (Test-Path -LiteralPath $setup) {
                            $h = (Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash.ToLowerInvariant()
                            $match = ($h -eq $record.Substring(0, 64).ToLowerInvariant()).ToString()
                            $v = (Get-Item -LiteralPath $setup).VersionInfo.FileVersion
                            Write-Log ('  Installer\<' + $record.Substring(0, 64) + '>\GlassSetup.exe: present, FileVersion=' + $v + ', pointerMatch=' + $match)
                        } else {
                            Write-Log ('  Installer\<' + $record.Substring(0, 64) + '>\GlassSetup.exe: MISSING')
                        }
                    } else {
                        Write-Log '  Installer\Active: bad format (expected 128 hex chars) - GlassSettings would return an empty path.'
                    }
                } catch { Write-Log ('  Installer\Active: <error ' + $_.Exception.Message + '>') }
            } elseif (Test-Path -LiteralPath $active) {
                Write-Log '  Installer\Active: exists but is not a file (directory?) - GlassSettings would return an empty path.'
            } else {
                Write-Log '  Installer\Active: MISSING - only legacy Current\GlassSetup.exe remains.'
            }

            try {
                Get-ChildItem -LiteralPath $pkgRoot -Directory -Filter 'Work-*' -ErrorAction SilentlyContinue | ForEach-Object {
                    Get-ChildItem -LiteralPath $_.FullName -Filter '*.msi' -ErrorAction SilentlyContinue | ForEach-Object {
                        Write-Log ('  ' + $_.Directory.Name + '\' + $_.Name + ' ' + $_.Length)
                    }
                }
            } catch { Write-Log ('  Work-* listing error: ' + $_.Exception.Message) }
        } else {
            Write-Log ('  ' + $pkgRoot + ' is missing')
        }
    } catch { Write-Log ('Maintenance cache section failed: ' + $_.Exception.Message) }

    # -- GlassSettings registry -------------------------------------------------
    try {
        Write-Section 'GlassSettings registry (Software\StanislavKa\GlassPlatform)'
        # Root values used by the guard/rollback for OpenGlass (InstallPath / OpenGlassInstallPath)
        foreach ($hive in @('HKLM', 'HKCU')) {
            $key = Open-RegKey $hive 64 'Software\StanislavKa\GlassPlatform'
            if (-not $key) { continue }
            try {
                foreach ($n in @('InstallPath', 'OpenGlassInstallPath')) {
                    $v = $key.GetValue($n)
                    if ($null -eq $v) { $v = '<missing>' }
                    Write-Log ('  ' + $hive + '\Software\StanislavKa\GlassPlatform: ' + $n + '=' + $v)
                }
            } finally { $key.Close() }
        }
        foreach ($hive in @('HKCU', 'HKLM')) {
            foreach ($view in @(64, 32)) {
                $key = Open-RegKey $hive $view 'Software\StanislavKa\GlassPlatform\GlassSettings'
                if (-not $key) {
                    Write-Log ('  ' + $hive + '/View' + $view + ': <key not found>')
                    continue
                }
                try {
                    foreach ($name in $key.GetValueNames()) {
                        $text = Write-RegValueText $key $name
                        if ($text.Length -gt 300) { $text = $text.Substring(0, 300) + '...' }
                        Write-Log ('  ' + $hive + '/View' + $view + ': [' + $name + '] = ' + $text)
                    }
                } finally { $key.Close() }
            }
        }
    } catch { Write-Log ('GlassSettings registry section failed: ' + $_.Exception.Message) }

    # -- Setup logs --------------------------------------------------------------
    try {
        Write-Section 'Recent GlassSetup logs'
        $logsDir = Join-Path $OutRoot 'setuplogs'
        New-Item -ItemType Directory -Path $logsDir -Force | Out-Null
        $copied = 0
        Get-ChildItem -LiteralPath 'C:\Windows\Temp' -Directory -Filter 'GlassSetupLogs-*' -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending | Select-Object -First 3 | ForEach-Object {
            Get-ChildItem -LiteralPath $_.FullName -Filter '*.log' -ErrorAction SilentlyContinue | ForEach-Object {
                try {
                    Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $logsDir ($_.Directory.Name + '__' + $_.Name)) -Force
                    $copied++
                } catch { Write-Log ('  log copy failed: ' + $_.Exception.Message) }
            }
        }
        Get-ChildItem -LiteralPath 'C:\Windows\Temp' -File -Filter 'GlassSetup*.log' -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -First 5 | ForEach-Object {
            try {
                Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $logsDir ('temp__' + $_.Name)) -Force
                $copied++
            } catch { Write-Log ('  log copy failed: ' + $_.Exception.Message) }
        }
        Write-Log ('  logs copied: ' + $copied)
    } catch { Write-Log ('Setup logs section failed: ' + $_.Exception.Message) }
} catch {
    Write-Log ('FATAL: ' + $_.Exception.Message)
    if ($_.InvocationInfo) { Write-Log ('  at: ' + $_.InvocationInfo.PositionMessage) }
} finally {
    # -- Summary and archive (always attempted) ----------------------------------
    try {
        Write-Section 'Summary'
        Write-Log 'Installed products:'
        if ($summaryInstalled.Count -eq 0) { Write-Log '  <none>' }
        foreach ($s in $summaryInstalled) { Write-Log ('  ' + $s) }
        Write-Log 'Anomalous component states (guard would refuse):'
        if ($summaryAnomalies.Count -eq 0) { Write-Log '  <none>' }
        foreach ($s in $summaryAnomalies) { Write-Log ('  ' + $s) }
        Write-Log 'Key schema probes (Component.Condition / File.FileSize):'
        foreach ($s in ($summarySchema | Where-Object { $_ -match 'Condition|FileSize' })) { Write-Log ('  ' + $s) }
    } catch { Write-Host 'Summary failed' }

    try {
        $zipPath = ($OutRoot.TrimEnd('\')) + '.zip'
        if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
        Compress-Archive -Path (Join-Path $OutRoot '*') -DestinationPath $zipPath -CompressionLevel Optimal
        $sizeMb = [Math]::Round((Get-Item -LiteralPath $zipPath).Length / 1MB, 1)
        Write-Log ('Archive: ' + $zipPath + ' (' + $sizeMb + ' MB)')
        if ($sizeMb -gt 150) {
            Write-Log 'Archive is large: re-run with -SkipPackageCopies if needed (dumps and registry data are sufficient for analysis).'
        }
    } catch {
        Write-Log ('Archive creation failed: ' + $_.Exception.Message + ' - send the folder ' + $OutRoot + ' instead.')
    }
    Write-Log 'SCRIPT-END'
    Write-Log 'DONE. Please send the archive (or folder) for analysis.'
}