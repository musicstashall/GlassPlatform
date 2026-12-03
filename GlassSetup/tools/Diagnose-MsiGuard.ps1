#Requires -Version 5.1
<#
.SYNOPSIS
    Диагностика MSI-guard GlassPlatform (только чтение, ничего не изменяет).

.DESCRIPTION
    Собирает данные для разбора отказа вида:
      "Snapshot refused unverified MSI paths: product={...} detail=component {...} (state=-7) status=2"
    и для проверки гипотезы «новый установщик не узнаёт старые пакеты»:

    1. Состояние MSI, свойства (VersionString/LocalPackage/InstallLocation/PackageCode)
       и ARP-записи всех управляемых продуктов (текущих, legacy, upgrade-кодов, Resources, SUT).
    2. Для установленного кэшированного MSI каждого продукта:
       - проверка «запретных» таблиц guard'а (CustomAction/RemoveFile/... — GlassInstallMsi.cpp);
       - проверка схемы Component.Condition / File.FileSize (нужны инспектору с 02.12, c6c4609);
       - экспорт таблиц Component/File/FeatureComponents/Feature/CreateFolder/Directory/
         MsiFileHash/Property/RemoveFile/CustomAction в текстовые файлы;
       - состояния MsiGetComponentPathW для всех компонентов (тот же SQL, что у guard'а)
         и симуляция вердикта CheckProductFileRoots;
       - для «аномальных» компонентов (состояние не LOCAL/ABSENT, в частности -7 NOTUSED):
         ключи реестра HKCR\Installer\Components и Features, ключевой путь, файлы компонента,
         состояние его фичи, нахождение пути под InstallLocation.
    3. Состояние кэша обслуживания C:\ProgramData\Packages\GlassPlatform
       (Installer\Active + хэш GlassSetup.exe, Current\GlassSetup.exe, Work-*) —
       для разбора молчаливого отказа кнопки «Открыть обслуживание» в GlassSettings.
    4. Реестр GlassSettings (Software\StanislavKa\GlassPlatform\GlassSettings):
       GlassUpdatePending* и смежные значения.
    5. Копии последних журналов GlassSetup из C:\Windows\Temp.

    Результат: папка $OutRoot (журнал diagnostic.log, таблицы, копии MSI) и ZIP-архив рядом.

.PARAMETER OutRoot
    Папка для журнала и артефактов. По умолчанию %TEMP%\GlassMsiDiag-<timestamp>.

.PARAMETER SkipPackageCopies
    Не копировать кэшированные MSI в выходную папку (архив получается меньше;
    экспортов таблиц при этом достаточно для разбора схемы и состояний).

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\Diagnose-MsiGuard.ps1
    Запускать от администратора: чтение HKCR\Installer\Components/Features без прав
    может дать неполную картину.

.NOTES
    Все операции только читают реестр/MSI и копируют файлы. Установка/удаление не выполняется.
#>
[CmdletBinding()]
param(
    [string]$OutRoot,
    [switch]$SkipPackageCopies
)

$ErrorActionPreference = 'Continue'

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
    Add-Content -LiteralPath $script:LogPath -Value $line -Encoding UTF8
}

function Write-Section {
    param([string]$Text)
    Write-Log ''
    Write-Log ('==== ' + $Text + ' ====')
}

# ---------------------------------------------------------------------------
# Кортеж interop к msi.dll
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
    public static extern uint MsiDatabaseExportW(IntPtr db, string table, string file, uint codePage);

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

    // Первая строка, первая колонка: значение | "<null>" | "<no rows>" | "ERR:<code>"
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

    // Все строки, одна колонка -> значения через '\n'. "ERR:<code>" при ошибке.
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
    // + swapPairs(G4)+swapPairs(G5). Ввод: "{XXXXXXXX-YYYY-ZZZZ-AAAA-BBBBBBBBBBBB}".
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
    Write-Log ('FATAL: не удалось скомпилировать interop: ' + $_.Exception.Message)
    exit 1
}

# ---------------------------------------------------------------------------
# Реестр: хелперы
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

# ---------------------------------------------------------------------------
# Окружение
# ---------------------------------------------------------------------------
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
    Write-Log 'WARNING: без elevation чтение HKCR\Installer\Components/Features может быть неполным.'
}
Write-Log ('OutRoot: ' + $OutRoot)
Write-Log ('SkipPackageCopies: ' + $SkipPackageCopies.IsPresent)

# ---------------------------------------------------------------------------
# Список продуктов (GlassInstallMsi.h + семейная таблица GlassInstallRollback.cpp)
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
$ExportTables = @('Component', 'File', 'FeatureComponents', 'Feature', 'CreateFolder',
                  'Directory', 'MsiFileHash', 'Property', 'RemoveFile', 'CustomAction')

$summaryInstalled = @()
$summaryAnomalies = @()
$summarySchema = @()

# ---------------------------------------------------------------------------
# Основной обход продуктов
# ---------------------------------------------------------------------------
foreach ($product in $Products) {
    $code = $product.Code
    $label = $product.Label
    Write-Section ("Product $label $code")
    try {
        $state = [GlassMsiDiagNative]::MsiQueryProductStateW($code)
        Write-Log ('MSI state: ' + $state + ' (' + [GlassMsiDiagNative]::StateName($state) + ')')

        # ARP (обе view'и обоих hive'ов)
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
            if ($state -eq 1) { Write-Log 'Продукт advertised (не установлен локально) — глубокий разбор пропущен.' }
            continue
        }
        $summaryInstalled += ($label + ' ' + $code)

        # Свойства продукта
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

        # Копия кэшированного MSI
        $msiForDb = $null
        if ($localPackage -notlike 'ERR:*' -and $localPackage -and (Test-Path -LiteralPath $localPackage)) {
            if (-not $SkipPackageCopies) {
                $msiDir = Join-Path $OutRoot 'msi'
                New-Item -ItemType Directory -Path $msiDir -Force | Out-Null
                $msiDest = Join-Path $msiDir ($label + '-' + $code.Trim('{', '}') + '.msi')
                try {
                    Copy-Item -LiteralPath $localPackage -Destination $msiDest -Force
                    Write-Log ('Кэшированный MSI скопирован: ' + $msiDest)
                    $msiForDb = $localPackage
                } catch { Write-Log ('Копия MSI не удалась: ' + $_.Exception.Message) }
            } else {
                $msiForDb = $localPackage
            }
        } else {
            Write-Log 'LocalPackage недоступен или файл отсутствует — разбор MSI пропущен.'
            continue
        }
        if (-not $msiForDb) {
            Write-Log 'Нет пути к кэшированному MSI (копия не удалась) — продукт пропущен.'
            continue
        }

        # Открытие базы
        $db = [IntPtr]::Zero
        $openRc = [GlassMsiDiagNative]::MsiOpenDatabaseW($msiForDb, 0, [ref]$db) # MSIDBOPEN_READONLY = 0
        if ($openRc -ne 0 -or $db -eq [IntPtr]::Zero) {
            Write-Log ('MsiOpenDatabaseW failed: rc=' + $openRc)
            continue
        }

        try {
            # Таблицы, которые guard считает непрозрачными (должны отсутствовать: raw=2 NONE)
            Write-Log 'Guard-таблицы (persistentRaw: 0=FALSE, 1=TRUE/persistent, 2=NONE/absent):'
            foreach ($t in $GuardTables) {
                $raw = [GlassMsiDiagNative]::MsiDatabaseIsTablePersistentW($db, $t)
                $note = ''
                if ($raw -ne 2) { $note = '  <-- guard отклонил бы: Unsupported MSI table' }
                Write-Log ('  ' + $t + ' = ' + $raw + $note)
            }
            foreach ($t in @('CreateFolder', 'MsiFileHash', 'Component', 'File', 'Feature', 'FeatureComponents', 'Directory')) {
                $raw = [GlassMsiDiagNative]::MsiDatabaseIsTablePersistentW($db, $t)
                Write-Log ('  ' + $t + ' = ' + $raw)
            }

            # Схема: колонки, требующиеся инспектором (c6c4609 от 02.12) и стандартные
            $probes = @(
                @('Component', 'Condition'), @('Component', 'ComponentId'), @('Component', 'Directory_'),
                @('Component', 'FileName'), @('Component', 'ComponentFlags'),
                @('File', 'File'), @('File', 'Component_'), @('File', 'FileName'),
                @('File', 'FileSize'), @('File', 'Version'), @('File', 'Language'), @('File', 'Attributes')
            )
            Write-Log 'Схема (первое значение колонки; ERR:* = колонки нет, <no rows> = таблица пуста):'
            foreach ($p in $probes) {
                $sql = 'SELECT `' + $p[1] + '` FROM `' + $p[0] + '`'
                $r = [GlassMsiDiagNative]::QueryFirst($db, $sql)
                Write-Log ('  ' + $p[0] + '.' + $p[1] + ' = ' + $r)
                $summarySchema += ($label + ' ' + $p[0] + '.' + $p[1] + ' = ' + $r)
            }

            # Экспорт таблиц
            $tableDir = Join-Path $OutRoot ('tables\' + $code.Trim('{', '}'))
            New-Item -ItemType Directory -Path $tableDir -Force | Out-Null
            foreach ($t in $ExportTables) {
                $raw = [GlassMsiDiagNative]::MsiDatabaseIsTablePersistentW($db, $t)
                if ($raw -eq 2) { continue }
                $file = Join-Path $tableDir ($t + '.txt')
                $erc = [GlassMsiDiagNative]::MsiDatabaseExportW($db, $t, $file, 0)
                if ($erc -ne 0) { $erc = [GlassMsiDiagNative]::MsiDatabaseExportW($db, $t, $file, 1252) }
                if ($erc -eq 0) { Write-Log ('Экспорт таблицы ' + $t + ': ok') }
                else { Write-Log ('Экспорт таблицы ' + $t + ': FAILED rc=' + $erc) }
            }

            # Компоненты: тот же SQL, что у CheckProductFileRoots
            $fileComponentSql = 'SELECT `Component`.`ComponentId` FROM `File`, `Component` WHERE `File`.`Component_` = `Component`.`Component`'
            $joined = [GlassMsiDiagNative]::QueryColumn($db, $fileComponentSql, 1)
            $fileRowsRaw = [GlassMsiDiagNative]::QueryColumn($db, 'SELECT `Component_` FROM `File`', 1)
            if ($joined -like 'ERR:*' -or $fileRowsRaw -like 'ERR:*') {
                Write-Log ('Ошибка выборки компонентов: joined=' + $joined + ' fileRows=' + $fileRowsRaw)
                continue
            }
            $joinedList = @($joined -split "`n" | Where-Object { $_ -and $_ -ne '<null>' })
            $fileRowsList = @($fileRowsRaw -split "`n" | Where-Object { $_ -and $_ -ne '<null>' })
            $distinct = New-Object System.Collections.Generic.List[string]
            $seenIds = New-Object System.Collections.Generic.HashSet[string]
            foreach ($id in $joinedList) { if ($seenIds.Add($id)) { $distinct.Add($id) } }
            Write-Log ('File rows = ' + $fileRowsList.Count + ', join rows = ' + $joinedList.Count + ', distinct components = ' + $distinct.Count)
            if ($fileRowsList.Count -ne $joinedList.Count) {
                Write-Log 'ВНИМАНИЕ: расхождение File/join — guard выдал бы "Unmatched File components".'
            }

            # Состояния компонентов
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
            $stateLines | Set-Content -LiteralPath (Join-Path $tableDir 'component-states.csv') -Encoding UTF8
            foreach ($k in ($stateCount.Keys | Sort-Object)) {
                Write-Log ('  state ' + $k + ' (' + [GlassMsiDiagNative]::StateName([int]$k) + '): ' + $stateCount[$k])
            }

            # Симуляция вердикта guard'а по состояниям
            if ($anomalies.Count -eq 0) {
                Write-Log 'Вердикт по состояниям компонентов: guard ПРОШЁЛ БЫ (все LOCAL/ABSENT).'
            } else {
                foreach ($a in $anomalies) {
                    Write-Log ('VERDICT: guard ОТКЛОНИЛ БЫ — component ' + $a.Id + ' (state=' + $a.State + ')')
                    $summaryAnomalies += ($label + ' ' + $code + ' component ' + $a.Id + ' state=' + $a.State)
                }
            }

            # Анорномалии — детальный разбор
            $squashed = [GlassMsiDiagNative]::SquashGuid($code)
            foreach ($a in $anomalies) {
                Write-Log ('--- Аномальный компонент ' + $a.Id + ' state=' + $a.State + ' (' + [GlassMsiDiagNative]::StateName($a.State) + ')')
                if ($a.Id -eq $KnownRefusalComponent) {
                    Write-Log '    <<< Это тот самый компонент из отказа GlassSetup-2.log (state=-7).'
                }
                # Реестр: Components (ключевой путь)
                Write-Log ('    Squashed product: ' + $squashed)
                foreach ($hive in @('HKLM', 'HKCU')) {
                    foreach ($view in @(64, 32)) {
                        $key = Open-RegKey $hive $view ('SOFTWARE\Classes\Installer\Components\' + $a.Id)
                        if ($key) {
                            foreach ($name in $key.GetValueNames()) {
                                $text = Write-RegValueText $key $name
                                $mark = ''
                                if ($squashed -and ($name -eq $squashed)) { $mark = '   <<< наш продукт' }
                                Write-Log ('    Components ' + $hive + '/View' + $view + ': [' + $name + '] = ' + $text + $mark)
                            }
                            $key.Close()
                        } else {
                            Write-Log ('    Components ' + $hive + '/View' + $view + ': <key not found>')
                        }
                    }
                }
                # MSI: ключ компонента, имя ключевого пути, файлы, фичи
                $compKey = [GlassMsiDiagNative]::QueryFirst($db, 'SELECT `Component` FROM `Component` WHERE `ComponentId` = ' + (Quote-Sql $a.Id))
                $keyPathName = [GlassMsiDiagNative]::QueryFirst($db, 'SELECT `FileName` FROM `Component` WHERE `ComponentId` = ' + (Quote-Sql $a.Id))
                $componentFlags = [GlassMsiDiagNative]::QueryFirst($db, 'SELECT `ComponentFlags` FROM `Component` WHERE `ComponentId` = ' + (Quote-Sql $a.Id))
                Write-Log ('    Component key = ' + $compKey + ', Component.FileName (keypath file) = ' + $keyPathName + ', flags = ' + $componentFlags)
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
                # Путь: под ли InstallLocation, существует ли
                if ($a.Path) {
                    $under = '<нет>'
                    if ($installLocation -and $installLocation -notlike 'ERR:*') {
                        $under = $a.Path.StartsWith($installLocation, [StringComparison]::OrdinalIgnoreCase).ToString()
                    }
                    $exists = Test-Path -LiteralPath $a.Path
                    Write-Log ('    KeyPath = ' + $a.Path + ' | under InstallLocation = ' + $under + ' | exists = ' + $exists)
                } else {
                    Write-Log '    KeyPath = <empty> (значит state=-7/-1: ключевой путь пуст — компонент disabled).'
                }
            }
        } finally {
            [GlassMsiDiagNative]::MsiCloseHandle($db) | Out-Null
        }
    } catch {
        Write-Log ('ERROR product ' + $code + ': ' + $_.Exception.Message)
    }
}

# ---------------------------------------------------------------------------
# Кэш обслуживания (GlassSettings "Открыть обслуживание")
# ---------------------------------------------------------------------------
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
        Write-Log '  Current\GlassSetup.exe: MISSING (legacy-путь GlassSettings без Installer\Active)'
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
                Write-Log '  Installer\Active: формат не подходит (ожидается 128 hex-символов) — GlassSettings вернёт пустой путь.'
            }
        } catch { Write-Log ('  Installer\Active: <error ' + $_.Exception.Message + '>') }
    } elseif (Test-Path -LiteralPath $active) {
        Write-Log '  Installer\Active: существует, но не файл (каталог?) — GlassSettings вернёт пустой путь.'
    } else {
        Write-Log '  Installer\Active: MISSING — остаётся только legacy Current\GlassSetup.exe.'
    }

    try {
        Get-ChildItem -LiteralPath $pkgRoot -Directory -Filter 'Work-*' -ErrorAction SilentlyContinue | ForEach-Object {
            Get-ChildItem -LiteralPath $_.FullName -Filter '*.msi' -ErrorAction SilentlyContinue | ForEach-Object {
                Write-Log ('  ' + $_.Directory.Name + '\' + $_.Name + ' ' + $_.Length)
            }
        }
    } catch { Write-Log ('  Work-* listing error: ' + $_.Exception.Message) }
} else {
    Write-Log ('  ' + $pkgRoot + ' отсутствует')
}

# ---------------------------------------------------------------------------
# Реестр GlassSettings (pending-обновления)
# ---------------------------------------------------------------------------
Write-Section 'GlassSettings registry (Software\StanislavKa\GlassPlatform\GlassSettings)'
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

# ---------------------------------------------------------------------------
# Журналы Setup
# ---------------------------------------------------------------------------
Write-Section 'Recent GlassSetup logs'
$logsDir = Join-Path $OutRoot 'setuplogs'
New-Item -ItemType Directory -Path $logsDir -Force | Out-Null
$copied = 0
try {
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
} catch { Write-Log ('  log scan error: ' + $_.Exception.Message) }
Write-Log ('  скопировано журналов: ' + $copied)

# ---------------------------------------------------------------------------
# Сводка и архив
# ---------------------------------------------------------------------------
Write-Section 'Summary'
Write-Log 'Установленные продукты:'
if ($summaryInstalled.Count -eq 0) { Write-Log '  <нет>' }
foreach ($s in $summaryInstalled) { Write-Log ('  ' + $s) }
Write-Log 'Аномальные состояния компонентов (guard отклонил бы):'
if ($summaryAnomalies.Count -eq 0) { Write-Log '  <нет>' }
foreach ($s in $summaryAnomalies) { Write-Log ('  ' + $s) }
Write-Log 'Ключевые пробы схемы (строки Component.Condition / File.FileSize):'
foreach ($s in $summarySchema | Where-Object { $_ -match 'Condition|FileSize' }) { Write-Log ('  ' + $s) }

$zipPath = ($OutRoot.TrimEnd('\')) + '.zip'
try {
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    Compress-Archive -Path (Join-Path $OutRoot '*') -DestinationPath $zipPath -CompressionLevel Optimal
    $sizeMb = [Math]::Round((Get-Item -LiteralPath $zipPath).Length / 1MB, 1)
    Write-Log ('Архив: ' + $zipPath + ' (' + $sizeMb + ' MB)')
    if ($sizeMb -gt 150) {
        Write-Log 'Архив большой: при необходимости перезапустите со -SkipPackageCopies (таблиц и реестра хватит для разбора).'
    }
} catch {
    Write-Log ('Архив не создан: ' + $_.Exception.Message + ' — отправьте папку ' + $OutRoot)
}
Write-Log 'DONE. Пришлите, пожалуйста, архив (или папку) для разбора.'