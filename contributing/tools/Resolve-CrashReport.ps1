<#
.SYNOPSIS
    Resolves RVA stack frames in a Glass Platform crash report (.txt) using local PDB files
    verified strictly by MSF 7.00 GUID + Age (RSDS identifier).

.DESCRIPTION
    Users generate text crash reports in GlassSettings without shipping private Glass Platform PDBs.
    Each report records module RSDS identifiers (GUID + Age) and Module+0xRVA addresses.
    This developer tool scans local build outputs and/or symbol stores, verifies every candidate PDB's
    internal MSF 7.00 GUID + Age against the report's RSDS ID, and resolves exact function names,
    inline frames, and source file/line numbers via DbgHelp.dll — without needing the original .dmp.

.EXAMPLE
    .\contributing\tools\Resolve-CrashReport.ps1 -ReportPath .\explorer.exe.41104.report.txt

.EXAMPLE
    .\contributing\tools\Resolve-CrashReport.ps1 -ReportPath .\crash.report.txt `
        -SymbolRoots @("D:\Symbols\Releases\2.0.0.140", "Build\x64\Release", "Build\x86\Release") `
        -OutputPath .\crash.resolved.txt
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string]$ReportPath,

    [string[]]$SymbolRoots = @(),

    [string]$SymbolStore = '',

    [string]$OutputPath = '',

    [switch]$Json,

    [switch]$Strict
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $ReportPath -PathType Leaf)) {
    throw "Crash report not found: $ReportPath"
}

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if ($SymbolRoots.Count -eq 0) {
    $defaultCandidates = @(
        (Join-Path $repoRoot 'Build\x64\Release'),
        (Join-Path $repoRoot 'Build\x86\Release'),
        (Join-Path $repoRoot 'Build\x64\Debug'),
        (Join-Path $repoRoot 'Build\x86\Debug')
    )
    $SymbolRoots = @($defaultCandidates | Where-Object { Test-Path -LiteralPath $_ -PathType Container })
}

$helperSource = @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

public static class GlassCrashPdbResolver
{
    private static readonly byte[] Msf7Magic = System.Text.Encoding.ASCII.GetBytes("Microsoft C/C++ MSF 7.00\r\n\u001aDS\0\0\0");

    public sealed class PdbIdentity
    {
        public string Path { get; set; }
        public Guid Guid { get; set; }
        public uint Age { get; set; }
        public string RsdsId { get; set; }
    }

    public sealed class ResolvedSymbol
    {
        public string Function { get; set; }
        public ulong Displacement { get; set; }
        public string SourceFile { get; set; }
        public uint SourceLine { get; set; }
        public bool IsInline { get; set; }
    }

    /// Reads MSF 7.00 PDB Info Stream (#1) and returns exact GUID + Age (RSDS ID).
    public static PdbIdentity TryReadPdbIdentity(string pdbPath)
    {
        try
        {
            using (var fs = new FileStream(pdbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var br = new BinaryReader(fs))
            {
                if (fs.Length < 64)
                    return null;

                var magic = br.ReadBytes(32);
                for (int i = 0; i < 32; i++)
                {
                    if (magic[i] != Msf7Magic[i])
                        return null;
                }

                uint blockSize = br.ReadUInt32();
                br.ReadUInt32(); // freeBlockMapBlock
                uint numBlocks = br.ReadUInt32();
                uint numDirectoryBytes = br.ReadUInt32();
                br.ReadUInt32(); // unknown
                uint blockMapAddr = br.ReadUInt32();

                if (blockSize < 512 || blockSize > 65536 || (blockSize & (blockSize - 1)) != 0)
                    return null;
                if (numDirectoryBytes == 0 || numDirectoryBytes > 64u * 1024u * 1024u)
                    return null;
                if ((long)blockMapAddr * blockSize >= fs.Length)
                    return null;

                uint dirBlockCount = (numDirectoryBytes + blockSize - 1) / blockSize;
                fs.Position = (long)blockMapAddr * blockSize;
                var dirBlocks = new uint[dirBlockCount];
                for (uint i = 0; i < dirBlockCount; i++)
                    dirBlocks[i] = br.ReadUInt32();

                var dirData = ReadBlocks(fs, blockSize, numBlocks, dirBlocks, (int)numDirectoryBytes);
                if (dirData == null || dirData.Length < 8)
                    return null;

                using (var dirMs = new MemoryStream(dirData))
                using (var dirBr = new BinaryReader(dirMs))
                {
                    uint numStreams = dirBr.ReadUInt32();
                    if (numStreams < 2 || numStreams > 100000)
                        return null;

                    var streamSizes = new uint[numStreams];
                    for (uint i = 0; i < numStreams; i++)
                        streamSizes[i] = dirBr.ReadUInt32();

                    // Skip stream 0 blocks
                    uint s0Size = streamSizes[0];
                    uint s0Blocks = (s0Size == 0xFFFFFFFFu || s0Size == 0) ? 0 : (s0Size + blockSize - 1) / blockSize;
                    dirMs.Position += (long)s0Blocks * 4;

                    // Stream 1 = PDB Info Stream (Version, Signature, Age, Guid[16])
                    uint s1Size = streamSizes[1];
                    if (s1Size == 0xFFFFFFFFu || s1Size < 28)
                        return null;
                    uint s1BlockCount = (s1Size + blockSize - 1) / blockSize;
                    var s1Blocks = new uint[s1BlockCount];
                    for (uint i = 0; i < s1BlockCount; i++)
                        s1Blocks[i] = dirBr.ReadUInt32();

                    var s1Data = ReadBlocks(fs, blockSize, numBlocks, s1Blocks, (int)Math.Min(s1Size, 64u));
                    if (s1Data == null || s1Data.Length < 28)
                        return null;

                    uint age = BitConverter.ToUInt32(s1Data, 8);
                    var guidBytes = new byte[16];
                    Buffer.BlockCopy(s1Data, 12, guidBytes, 0, 16);
                    var guid = new Guid(guidBytes);

                    return new PdbIdentity
                    {
                        Path = pdbPath,
                        Guid = guid,
                        Age = age,
                        RsdsId = guid.ToString("N").ToUpperInvariant() + age.ToString("X")
                    };
                }
            }
        }
        catch
        {
            return null;
        }
    }

    private static byte[] ReadBlocks(FileStream fs, uint blockSize, uint numBlocks, uint[] blocks, int totalBytes)
    {
        var result = new byte[totalBytes];
        int offset = 0;
        foreach (uint b in blocks)
        {
            if (b >= numBlocks)
                return null;
            int toRead = Math.Min((int)blockSize, totalBytes - offset);
            if (toRead <= 0)
                break;
            fs.Position = (long)b * blockSize;
            int read = 0;
            while (read < toRead)
            {
                int n = fs.Read(result, offset + read, toRead - read);
                if (n <= 0)
                    return null;
                read += n;
            }
            offset += toRead;
        }
        return result;
    }

    private const uint SYMOPT_UNDNAME = 0x00000002;
    private const uint SYMOPT_LOAD_LINES = 0x00000010;
    private const uint SYMOPT_FAIL_CRITICAL_ERRORS = 0x00000200;
    private const uint SYMOPT_NO_PROMPTS = 0x00080000;
    private const int MAX_SYM_NAME = 2000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct IMAGEHLP_LINEW64
    {
        public uint SizeOfStruct;
        public IntPtr Key;
        public uint LineNumber;
        public IntPtr FileName;
        public ulong Address;
    }

    [DllImport("dbghelp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint SymSetOptions(uint symOptions);

    [DllImport("dbghelp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SymInitializeW(IntPtr hProcess, string userSearchPath, [MarshalAs(UnmanagedType.Bool)] bool fInvadeProcess);

    [DllImport("dbghelp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SymCleanup(IntPtr hProcess);

    [DllImport("dbghelp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ulong SymLoadModuleExW(
        IntPtr hProcess,
        IntPtr hFile,
        string imageName,
        string moduleName,
        ulong baseOfDll,
        uint dllSize,
        IntPtr data,
        uint flags);

    [DllImport("dbghelp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SymFromAddrW(
        IntPtr hProcess,
        ulong address,
        out ulong displacement,
        IntPtr symbol);

    [DllImport("dbghelp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SymGetLineFromAddrW64(
        IntPtr hProcess,
        ulong dwAddr,
        out uint pdwDisplacement,
        ref IMAGEHLP_LINEW64 line);

    [DllImport("dbghelp.dll", SetLastError = true)]
    private static extern uint SymAddrIncludeInlineTrace(IntPtr hProcess, ulong address);

    [DllImport("dbghelp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SymQueryInlineTrace(
        IntPtr hProcess,
        ulong startAddress,
        uint startContext,
        ulong startRetAddress,
        ulong curAddress,
        out uint curContext,
        out uint curFrameIndex);

    [DllImport("dbghelp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SymFromInlineContextW(
        IntPtr hProcess,
        ulong address,
        uint inlineContext,
        out ulong displacement,
        IntPtr symbol);

    [DllImport("dbghelp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SymGetLineFromInlineContextW(
        IntPtr hProcess,
        ulong qwAddr,
        uint inlineContext,
        ulong qwModuleBaseAddress,
        out uint pdwDisplacement,
        ref IMAGEHLP_LINEW64 line);

    public static Dictionary<uint, List<ResolvedSymbol>> ResolveRvas(string pdbPath, uint imageSize, uint[] rvas)
    {
        var results = new Dictionary<uint, List<ResolvedSymbol>>();
        if (rvas == null || rvas.Length == 0)
            return results;

        IntPtr hProc = new IntPtr(0x474C5253);
        SymSetOptions(SYMOPT_UNDNAME | SYMOPT_LOAD_LINES | SYMOPT_FAIL_CRITICAL_ERRORS | SYMOPT_NO_PROMPTS);
        if (!SymInitializeW(hProc, Path.GetDirectoryName(pdbPath), false))
            return results;

        const ulong fakeBase = 0x10000000UL;
        uint effectiveSize = imageSize > 0 ? imageSize : 0x10000000u;

        // SYMBOL_INFOW header is 88 bytes, followed by MAX_SYM_NAME UTF-16 chars.
        int symHeaderSize = 88;
        int symBufSize = symHeaderSize + MAX_SYM_NAME * 2;
        IntPtr symBuf = Marshal.AllocHGlobal(symBufSize);
        try
        {
            ulong loaded = SymLoadModuleExW(hProc, IntPtr.Zero, pdbPath, null, fakeBase, effectiveSize, IntPtr.Zero, 0);
            if (loaded == 0)
                return results;

            foreach (uint rva in rvas)
            {
                if (results.ContainsKey(rva))
                    continue;
                ulong addr = loaded + rva;
                var frames = new List<ResolvedSymbol>();

                // Inline frames first (if present in PDB)
                try
                {
                    uint inlineCount = SymAddrIncludeInlineTrace(hProc, addr);
                    if (inlineCount > 0 && SymQueryInlineTrace(hProc, addr, 0, addr, addr, out uint inlineCtx, out uint _))
                    {
                        uint limit = Math.Min(inlineCount, 6u);
                        for (uint i = 0; i < limit; i++)
                        {
                            PrepareSymBuf(symBuf, symHeaderSize);
                            if (SymFromInlineContextW(hProc, addr, inlineCtx, out ulong idisp, symBuf))
                            {
                                var name = ReadSymName(symBuf);
                                var ln = new IMAGEHLP_LINEW64 { SizeOfStruct = (uint)Marshal.SizeOf<IMAGEHLP_LINEW64>() };
                                string src = null;
                                uint lineNo = 0;
                                if (SymGetLineFromInlineContextW(hProc, addr, inlineCtx, loaded, out uint _, ref ln) && ln.FileName != IntPtr.Zero)
                                {
                                    src = Marshal.PtrToStringUni(ln.FileName);
                                    lineNo = ln.LineNumber;
                                }
                                frames.Add(new ResolvedSymbol
                                {
                                    Function = name,
                                    Displacement = idisp,
                                    SourceFile = src,
                                    SourceLine = lineNo,
                                    IsInline = true
                                });
                            }
                            inlineCtx++;
                        }
                    }
                }
                catch
                {
                    // Inline trace APIs are optional.
                }

                // Parent frame
                PrepareSymBuf(symBuf, symHeaderSize);
                if (SymFromAddrW(hProc, addr, out ulong disp, symBuf))
                {
                    var name = ReadSymName(symBuf);
                    var ln = new IMAGEHLP_LINEW64 { SizeOfStruct = (uint)Marshal.SizeOf<IMAGEHLP_LINEW64>() };
                    string src = null;
                    uint lineNo = 0;
                    if (SymGetLineFromAddrW64(hProc, addr, out uint _, ref ln) && ln.FileName != IntPtr.Zero)
                    {
                        src = Marshal.PtrToStringUni(ln.FileName);
                        lineNo = ln.LineNumber;
                    }
                    frames.Add(new ResolvedSymbol
                    {
                        Function = name,
                        Displacement = disp,
                        SourceFile = src,
                        SourceLine = lineNo,
                        IsInline = false
                    });
                }

                if (frames.Count > 0)
                    results[rva] = frames;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(symBuf);
            SymCleanup(hProc);
        }

        return results;
    }

    private static void PrepareSymBuf(IntPtr buf, int headerSize)
    {
        for (int i = 0; i < headerSize; i++)
            Marshal.WriteByte(buf, i, 0);
        Marshal.WriteInt32(buf, 0, headerSize);     // SizeOfStruct = 88
        Marshal.WriteInt32(buf, 80, MAX_SYM_NAME);  // MaxNameLen at offset 80
    }

    private static string ReadSymName(IntPtr buf)
    {
        int nameLen = Marshal.ReadInt32(buf, 76);   // NameLen at offset 76
        if (nameLen <= 0 || nameLen > MAX_SYM_NAME)
            return Marshal.PtrToStringUni(IntPtr.Add(buf, 84)) ?? string.Empty;
        return Marshal.PtrToStringUni(IntPtr.Add(buf, 84), nameLen) ?? string.Empty;
    }
}
'@

if (-not ('GlassCrashPdbResolver' -as [type])) {
    Add-Type -TypeDefinition $helperSource -Language CSharp
}

$reportLines = Get-Content -LiteralPath $ReportPath -Encoding UTF8

# 1. Parse module RSDS table from report
$moduleRegex = [regex]'^(?:\[[^\]]+\]\s+)?(?<name>[^|\s]+)\s+\|\s+v=(?<ver>[^|]+?)\s+\|\s+base=0x(?<base>[0-9A-Fa-f]+)\s+\|\s+size=0x(?<size>[0-9A-Fa-f]+)\s+\|\s+ts=0x(?<ts>[0-9A-Fa-f]+)\s+\|\s+pdb=(?<pdb>\S+)(?:\s+id=(?<id>[0-9A-Fa-f]+))?'
$modulesByName = @{}
foreach ($line in $reportLines) {
    $m = $moduleRegex.Match($line.Trim())
    if (-not $m.Success) { continue }
    $baseName = $m.Groups['name'].Value
    $pdbName = $m.Groups['pdb'].Value
    $rsdsId = $m.Groups['id'].Value.ToUpperInvariant()
    if ([string]::IsNullOrWhiteSpace($rsdsId) -or $pdbName -eq '-') { continue }

    if (-not $modulesByName.ContainsKey($baseName.ToLowerInvariant())) {
        $modulesByName[$baseName.ToLowerInvariant()] = [pscustomobject]@{
            BaseName    = $baseName
            Version     = $m.Groups['ver'].Value.Trim()
            SizeOfImage = [Convert]::ToUInt32($m.Groups['size'].Value, 16)
            PdbName     = $pdbName
            RsdsId      = $rsdsId
        }
    }
}

# 2. Extract all Module+0xRVA references from stack sections
$rvaRegex = [regex]'(?<mod>[A-Za-z0-9_.\-]+\.(?:dll|exe))\+0x(?<rva>[0-9A-Fa-f]+)'
$rvasByModule = @{}
foreach ($line in $reportLines) {
    foreach ($hit in $rvaRegex.Matches($line)) {
        $modKey = $hit.Groups['mod'].Value.ToLowerInvariant()
        $rva = [Convert]::ToUInt32($hit.Groups['rva'].Value, 16)
        if (-not $rvasByModule.ContainsKey($modKey)) {
            $rvasByModule[$modKey] = New-Object 'System.Collections.Generic.HashSet[uint32]'
        }
        [void]$rvasByModule[$modKey].Add($rva)
    }
}

# 3. Index candidate PDB files by exact MSF 7.00 RSDS ID
$pdbByRsds = @{}
$pdbByName = @{}
foreach ($root in $SymbolRoots) {
    if (-not (Test-Path -LiteralPath $root -PathType Container)) { continue }
    Get-ChildItem -LiteralPath $root -Filter '*.pdb' -Recurse -File -ErrorAction SilentlyContinue | ForEach-Object {
        $id = [GlassCrashPdbResolver]::TryReadPdbIdentity($_.FullName)
        if ($null -eq $id) { return }
        if (-not $pdbByRsds.ContainsKey($id.RsdsId)) {
            $pdbByRsds[$id.RsdsId] = $id
        }
        $nKey = $_.Name.ToLowerInvariant()
        if (-not $pdbByName.ContainsKey($nKey)) {
            $pdbByName[$nKey] = @()
        }
        $pdbByName[$nKey] += $id
    }
}

function Find-MatchingPdb {
    param([pscustomobject]$Mod)
    if ($pdbByRsds.ContainsKey($Mod.RsdsId)) {
        return $pdbByRsds[$Mod.RsdsId]
    }
    if (-not [string]::IsNullOrWhiteSpace($SymbolStore)) {
        $symStoreCandidate = Join-Path (Join-Path (Join-Path $SymbolStore $Mod.PdbName) $Mod.RsdsId) $Mod.PdbName
        if (Test-Path -LiteralPath $symStoreCandidate -PathType Leaf) {
            $id = [GlassCrashPdbResolver]::TryReadPdbIdentity($symStoreCandidate)
            if ($null -ne $id -and $id.RsdsId -eq $Mod.RsdsId) {
                return $id
            }
        }
    }
    return $null
}

# 4. Resolve symbols for every referenced module that has an exact RSDS-matched PDB
$matchSummary = @()
$resolvedLookup = @{} # "modkey|rva" -> string
$missingGlassPdb = $false

foreach ($modKey in ($rvasByModule.Keys | Sort-Object)) {
    if (-not $modulesByName.ContainsKey($modKey)) { continue }
    $mod = $modulesByName[$modKey]
    $isGlass = $mod.BaseName -match '^(Glass|WndCompat|ExplorerCompat|TaskbarCompat|UICompat|OpenGlass)'
    $matched = Find-MatchingPdb -Mod $mod

    if ($null -ne $matched) {
        $rvaArray = [uint32[]]@($rvasByModule[$modKey])
        $symMap = [GlassCrashPdbResolver]::ResolveRvas($matched.Path, $mod.SizeOfImage, $rvaArray)
        foreach ($kv in $symMap.GetEnumerator()) {
            $parts = @()
            foreach ($frame in $kv.Value) {
                $inlineTag = if ($frame.IsInline) { '[inline] ' } else { '' }
                $srcTag = if (-not [string]::IsNullOrWhiteSpace($frame.SourceFile)) {
                    " [$($frame.SourceFile):$($frame.SourceLine)]"
                } else { '' }
                $parts += ("{0}{1}+0x{2:X}{3}" -f $inlineTag, $frame.Function, $frame.Displacement, $srcTag)
            }
            $resolvedLookup["$modKey|$($kv.Key)"] = ($parts -join ' -> ')
        }
        $matchSummary += [pscustomobject]@{
            Module   = $mod.BaseName
            RsdsId   = $mod.RsdsId
            Status   = 'MATCHED'
            PdbPath  = $matched.Path
            Resolved = $symMap.Count
            TotalRva = $rvaArray.Count
        }
    } else {
        $status = 'NOT_FOUND'
        $note = ''
        $nKey = $mod.PdbName.ToLowerInvariant()
        if ($pdbByName.ContainsKey($nKey)) {
            $status = 'RSDS_MISMATCH'
            $foundIds = ($pdbByName[$nKey] | ForEach-Object { $_.RsdsId } | Select-Object -Unique) -join ', '
            $note = "Found PDB(s) with different RSDS ID: $foundIds"
        }
        if ($isGlass) { $missingGlassPdb = $true }
        $matchSummary += [pscustomobject]@{
            Module   = $mod.BaseName
            RsdsId   = $mod.RsdsId
            Status   = $status
            PdbPath  = $note
            Resolved = 0
            TotalRva = $rvasByModule[$modKey].Count
        }
    }
}

# 5. Annotate report lines with resolved symbols
$annotatedLines = New-Object 'System.Collections.Generic.List[string]'
foreach ($line in $reportLines) {
    $annotations = @()
    foreach ($hit in $rvaRegex.Matches($line)) {
        $modKey = $hit.Groups['mod'].Value.ToLowerInvariant()
        $rva = [Convert]::ToUInt32($hit.Groups['rva'].Value, 16)
        $lk = "$modKey|$rva"
        if ($resolvedLookup.ContainsKey($lk)) {
            $annotations += "$($hit.Groups['mod'].Value)!$($resolvedLookup[$lk])"
        }
    }
    if ($annotations.Count -gt 0) {
        $annotatedLines.Add("$line  ==>  $($annotations -join ' ; ')")
    } else {
        $annotatedLines.Add($line)
    }
}

if ($Json) {
    $payload = [pscustomobject]@{
        ReportPath      = (Resolve-Path -LiteralPath $ReportPath).Path
        Matches         = $matchSummary
        ResolvedLookup  = $resolvedLookup
        MissingGlassPdb = $missingGlassPdb
    }
    $payload | ConvertTo-Json -Depth 6
} else {
    Write-Host "=== PDB RSDS MATCH SUMMARY ==="
    $matchSummary | Format-Table -AutoSize | Out-String | Write-Host

    if (-not [string]::IsNullOrWhiteSpace($OutputPath)) {
        [System.IO.File]::WriteAllLines($OutputPath, $annotatedLines, (New-Object System.Text.UTF8Encoding($false)))
        Write-Host "Annotated report written to: $OutputPath"
    } else {
        Write-Host "=== ANNOTATED REPORT ==="
        $annotatedLines | ForEach-Object { Write-Output $_ }
    }
}

if ($Strict -and $missingGlassPdb) {
    exit 3
}
