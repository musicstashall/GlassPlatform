using System.Buffers.Binary;
using System.Text;

namespace GlassSettings.Services;

public sealed record MinidumpModuleInfo(
    ulong BaseAddress,
    uint SizeOfImage,
    uint TimeDateStamp,
    uint CheckSum,
    string FullPath,
    string BaseName,
    string FileVersion,
    string? PdbFileName,
    string? PdbId,
    bool IsGlass,
    bool IsSystem,
    bool IsKnownHook,
    string ProductVersion = "");

public sealed record MinidumpUnloadedModuleInfo(
    ulong BaseAddress,
    uint SizeOfImage,
    uint TimeDateStamp,
    uint CheckSum,
    string FullPath,
    string BaseName,
    bool IsGlass);

public sealed record MinidumpExceptionInfo(
    uint ThreadId,
    uint ExceptionCode,
    uint ExceptionFlags,
    ulong ExceptionAddress,
    IReadOnlyList<ulong> Parameters);

public sealed record GlassCrashBreadcrumb(uint Event, uint UptimeSeconds);

public sealed record GlassCrashUserSnapshot(
    uint ArchBits,
    uint Pid,
    uint Tid,
    uint ExceptionCode,
    uint CaptureSite,
    ulong ExceptionAddress,
    uint FaultGlassMask,
    uint GlassLoadedMask,
    uint HostPid,
    uint EventFlags,
    uint SlotKind,
    uint SlotPath,
    uint SlotState,
    uint SlotModuleBits,
    uint SlotUnloadResult,
    uint SlotDiagFlags,
    uint SlotDiagLifecycle,
    uint SlotShutdownPhase,
    uint SlotSubclassWindowTotal,
    ulong SlotSubclassKindMask,
    DateTime? TimestampUtc,
    string FaultModuleName,
    uint ExplorerCrashSeriesCount,
    uint DumpTier = 0,
    uint DumpTypeFlags = 0,
    uint BreadcrumbSequence = 0,
    uint BreadcrumbFlags = 0,
    IReadOnlyList<GlassCrashBreadcrumb>? Breadcrumbs = null);

public sealed record MinidumpMetadata(
    string DumpPath,
    long FileSizeBytes,
    DateTime? DumpTimeUtc,
    ulong MinidumpFlags,
    ushort ProcessorArchitecture,
    bool Is64BitProcess,
    bool IsWow64,
    ushort NumberOfProcessors,
    uint OsMajor,
    uint OsMinor,
    uint OsBuild,
    uint? ProcessId,
    DateTime? ProcessCreateTimeUtc,
    MinidumpExceptionInfo? Exception,
    IReadOnlyList<MinidumpModuleInfo> Modules,
    IReadOnlyList<MinidumpUnloadedModuleInfo> UnloadedModules,
    GlassCrashUserSnapshot? GlassSnapshot,
    string GlassStreamStatus = "not-present",
    string? GlassStreamError = null,
    IReadOnlyList<uint>? StreamTypes = null,
    bool StreamDirectoryValid = true,
    uint DeclaredStreamCount = 0,
    string InventoryStatus = "Unknown",
    string UnloadStatus = "Unknown",
    bool ExceptionContextValid = false);

/// <summary>
/// Безопасный C#-парсер потоков Windows Minidump (SystemInfo, MiscInfo, Exception, ModuleList + RSDS,
/// UnloadedModuleList и пользовательского потока GlassCompat <c>0x474C0001</c>).
/// </summary>
public static class MinidumpReader
{
    private const uint MinidumpSignature = 0x504D444Du; // 'MDMP'
    private const uint StreamTypeModuleList = 4u;
    private const uint StreamTypeException = 6u;
    private const uint StreamTypeSystemInfo = 7u;
    private const uint StreamTypeUnloadedModuleList = 14u;
    private const uint StreamTypeMiscInfo = 15u;
    private const uint StreamTypeGlassCrashSnapshot = 0x474C0001u;

    private const uint GlassSnapshotMagic = 0x31434C47u; // 'GLC1'
    private const uint RsdsSignature = 0x53445352u; // 'RSDS'

    private const ushort ArchIntel = 0;
    private const ushort ArchAmd64 = 9;
    private const ushort ArchArm64 = 12;

    private static readonly string[] KnownHookPrefixes =
    [
        "rtsshooks", "discordhook", "gameoverlayrenderer", "nvspcap", "nahimicosd",
        "explorerpatcher", "ep_", "startallback", "windhawk", "oldnewexplorer",
        "dwmblurglass", "micaforeveryone", "secureuxtheme", "themetool",
        "fraps", "graphics-hook", "avghook", "aswhook", "klhk", "bdhkm",
        "umppc", "sentinel", "detoured", "mactype", "gdipp",
    ];

    public static MinidumpMetadata Read(string dumpPath, CancellationToken cancellationToken = default)
    {
        using var fs = new FileStream(dumpPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var fileLen = fs.Length;
        if (fileLen < 32)
            throw new InvalidDataException("File is too small to be a Windows minidump.");

        var header = ReadBytes(fs, 0, 32);
        var sig = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
        if (sig != MinidumpSignature)
            throw new InvalidDataException("Invalid minidump signature (expected MDMP).");

        var streamCount = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));
        var streamDirRva = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12, 4));
        var timeDateStamp = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20, 4));
        var flags = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(24, 8));

        DateTime? dumpTimeUtc = timeDateStamp > 0
            ? DateTimeOffset.FromUnixTimeSeconds(timeDateStamp).UtcDateTime
            : null;

        var dirs = new Dictionary<uint, (uint Rva, uint Size)>();
        var streamTypes = new List<uint>();
        var streamDirectoryValid = streamDirRva > 0 && (long)streamDirRva + (long)streamCount * 12 <= fileLen;
        var glassStreamSeen = false;
        var glassStreamError = (string?)null;
        var safeStreamCount = Math.Min(streamCount, 4096u);
        if (streamDirRva > 0 && (long)streamDirRva + (long)safeStreamCount * 12 <= fileLen)
        {
            var dirBytes = ReadBytes(fs, streamDirRva, (int)(safeStreamCount * 12));
            for (var i = 0; i < safeStreamCount; i++)
            {
                var off = i * 12;
                var type = BinaryPrimitives.ReadUInt32LittleEndian(dirBytes.AsSpan(off, 4));
                var size = BinaryPrimitives.ReadUInt32LittleEndian(dirBytes.AsSpan(off + 4, 4));
                var rva = BinaryPrimitives.ReadUInt32LittleEndian(dirBytes.AsSpan(off + 8, 4));
                streamTypes.Add(type);
                if (type == StreamTypeGlassCrashSnapshot)
                {
                    glassStreamSeen = true;
                    if (size == 0 || (long)rva + size > fileLen)
                        glassStreamError = "Glass user-stream location exceeds file bounds or is empty";
                }
                if (size > 0 && (long)rva + size <= fileLen)
                    dirs[type] = (rva, size);
            }
        }

        var complete = streamDirectoryValid && safeStreamCount == streamCount;
        foreach (var duplicate in streamTypes.GroupBy(t => t).Where(g => g.Count() > 1))
        {
            dirs.Remove(duplicate.Key);
            if (duplicate.Key == StreamTypeGlassCrashSnapshot)
                glassStreamError = "Duplicate Glass snapshot streams";
        }
        // SystemInfoStream
        ushort procArch = ushort.MaxValue;
        ushort numCpus = 0;
        uint osMajor = 0, osMinor = 0, osBuild = 0;
        if (dirs.TryGetValue(StreamTypeSystemInfo, out var sysLoc) && sysLoc.Size >= 24)
        {
            var buf = ReadBytes(fs, sysLoc.Rva, (int)Math.Min(sysLoc.Size, 56u));
            procArch = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(0, 2));
            numCpus = buf[6];
            osMajor = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(8, 4));
            osMinor = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(12, 4));
            osBuild = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(16, 4));
        }

        // MiscInfoStream
        uint? pid = null;
        DateTime? createTimeUtc = null;
        if (dirs.TryGetValue(StreamTypeMiscInfo, out var miscLoc) && miscLoc.Size >= 16)
        {
            var buf = ReadBytes(fs, miscLoc.Rva, (int)Math.Min(miscLoc.Size, 32u));
            var flags1 = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(4, 4));
            if ((flags1 & 1u) != 0) // MINIDUMP_MISC1_PROCESS_ID
                pid = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(8, 4));
            if ((flags1 & 2u) != 0 && buf.Length >= 16) // MINIDUMP_MISC1_PROCESS_TIMES
            {
                var ct = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(12, 4));
                if (ct > 0)
                    createTimeUtc = DateTimeOffset.FromUnixTimeSeconds(ct).UtcDateTime;
            }
        }

        string InitialStatus(uint type) => !complete ? "Unknown" : streamTypes.Contains(type) ? "Invalid" : "Missing";
        var inventoryStatus = InitialStatus(StreamTypeModuleList);
        var unloadStatus = InitialStatus(StreamTypeUnloadedModuleList);
        var contextValid = false;

        // ExceptionStream
        MinidumpExceptionInfo? exception = null;
        uint exceptionCtxSize = 0;
        if (dirs.TryGetValue(StreamTypeException, out var exLoc) && exLoc.Size >= 168)
        {
            var buf = ReadBytes(fs, exLoc.Rva, 168);
            var tid = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(0, 4));
            // MINIDUMP_EXCEPTION starts at offset 8 (ThreadId + __alignment)
            var code = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(8, 4));
            var exFlags = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(12, 4));
            var exAddr = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(24, 8));
            var numParams = Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(32, 4)), 15u);
            var paramList = new List<ulong>((int)numParams);
            for (var i = 0; i < numParams; i++)
                paramList.Add(BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(40 + i * 8, 8)));

            exceptionCtxSize = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(160, 4));
            var contextRva = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(164, 4));
            contextValid = complete && tid != 0 && contextRva != 0 && (long)contextRva + exceptionCtxSize <= fileLen &&
                (exceptionCtxSize == 0x2CC || exceptionCtxSize >= 0x4D0) &&
                BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(32, 4)) <= 15;
            if (contextValid)
            {
                var x86 = exceptionCtxSize == 0x2CC;
                var offset = x86 ? 184 : 248; // CONTEXT.Eip / CONTEXT.Rip
                var bytes = ReadBytes(fs, (long)contextRva + offset, x86 ? 4 : 8);
                var savedIp = x86 ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt64LittleEndian(bytes);
                contextValid = (procArch == ArchAmd64 || (procArch == ArchIntel && x86)) && savedIp != 0 && savedIp == exAddr;
            }
            exception = new MinidumpExceptionInfo(tid, code, exFlags, exAddr, paramList);
        }

        // ModuleListStream (MINIDUMP_MODULE stride = 108 bytes)
        var modules = new List<MinidumpModuleInfo>();
        if (dirs.TryGetValue(StreamTypeModuleList, out var modLoc) && modLoc.Size >= 4)
        {
            var buf = ReadBytes(fs, modLoc.Rva, (int)Math.Min(modLoc.Size, 4 * 1024 * 1024u));
            var count = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(0, 4));
            var maxCount = (uint)((buf.Length - 4) / 108);
            var expectedSize = 4UL + (ulong)count * 108;
            var validStreamSize = modLoc.Size <= 4 * 1024 * 1024u && expectedSize == modLoc.Size;
            // Never turn a truncated count or trailing bytes into a complete
            // inventory. The clamp below is only for safe diagnostic display;
            // the status remains incomplete and attribution stays fail-closed.
            inventoryStatus = !complete || !validStreamSize || count > maxCount
                ? "Partial" : count == 0 ? "Empty" : "Complete";
            count = Math.Min(count, maxCount);
            modules.Capacity = (int)count;

            for (var i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var off = 4 + i * 108;
                var baseAddr = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off, 8));
                var sizeOfImg = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 8, 4));
                var checkSum = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 12, 4));
                var stamp = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 16, 4));
                var nameRva = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 20, 4));

                // VS_FIXEDFILEINFO starts at off + 24 (52 bytes):
                // dwFileVersionMS at +8 (off+32), dwFileVersionLS at +12 (off+36),
                // dwProductVersionMS at +16 (off+40), dwProductVersionLS at +20 (off+44).
                var verMs = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 32, 4));
                var verLs = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 36, 4));
                var fileVer = (verMs != 0 || verLs != 0)
                    ? $"{verMs >> 16}.{verMs & 0xFFFF}.{verLs >> 16}.{verLs & 0xFFFF}"
                    : string.Empty;
                var prodMs = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 40, 4));
                var prodLs = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 44, 4));
                var prodVer = (prodMs != 0 || prodLs != 0)
                    ? $"{prodMs >> 16}.{prodMs & 0xFFFF}.{prodLs >> 16}.{prodLs & 0xFFFF}"
                    : string.Empty;

                // CvRecord MINIDUMP_LOCATION_DESCRIPTOR at off + 76 (DataSize, Rva)
                var cvSize = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 76, 4));
                var cvRva = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 80, 4));

                var fullPath = ReadMinidumpString(fs, fileLen, nameRva) ?? string.Empty;
                var baseName = ExtractBaseName(fullPath);

                string? pdbName = null;
                string? pdbId = null;
                if (cvSize >= 24 && cvSize <= 4096 && (long)cvRva + cvSize <= fileLen)
                {
                    var cv = ReadBytes(fs, cvRva, (int)cvSize);
                    TryParseRsds(cv, out pdbName, out pdbId);
                }

                var isGlass = IsGlassModuleName(baseName);
                var isSystem = !isGlass && IsSystemModulePath(fullPath);
                var isHook = !isGlass && !isSystem && IsKnownHookModule(baseName);

                modules.Add(new MinidumpModuleInfo(
                    baseAddr,
                    sizeOfImg,
                    stamp,
                    checkSum,
                    fullPath,
                    baseName,
                    fileVer,
                    pdbName,
                    pdbId,
                    isGlass,
                    isSystem,
                    isHook,
                    prodVer));
            }
        }

        // UnloadedModuleListStream
        var unloaded = new List<MinidumpUnloadedModuleInfo>();
        if (dirs.TryGetValue(StreamTypeUnloadedModuleList, out var unlLoc) && unlLoc.Size >= 12)
        {
            var buf = ReadBytes(fs, unlLoc.Rva, (int)Math.Min(unlLoc.Size, 2 * 1024 * 1024u));
            var hdrSize = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(0, 4));
            var entrySize = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(4, 4));
            var entryCount = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(8, 4));

            var expectedSize = (ulong)hdrSize + (ulong)entryCount * entrySize;
            var validLayout = hdrSize >= 12 && entrySize >= 24 && hdrSize <= buf.Length &&
                              unlLoc.Size <= 2 * 1024 * 1024u && expectedSize == unlLoc.Size;
            if (validLayout)
            {
                var maxEntries = (uint)((buf.Length - hdrSize) / entrySize);
                unloadStatus = !complete || entryCount > maxEntries ? "Partial" : entryCount == 0 ? "Empty" : "Complete";
                entryCount = Math.Min(entryCount, maxEntries);
                for (var i = 0; i < entryCount; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var off = (int)(hdrSize + i * entrySize);
                    var baseAddr = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off, 8));
                    var sizeOfImg = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 8, 4));
                    var checkSum = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 12, 4));
                    var stamp = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 16, 4));
                    var nameRva = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 20, 4));
                    var fullPath = ReadMinidumpString(fs, fileLen, nameRva) ?? string.Empty;
                    var baseName = ExtractBaseName(fullPath);

                    unloaded.Add(new MinidumpUnloadedModuleInfo(
                        baseAddr,
                        sizeOfImg,
                        stamp,
                        checkSum,
                        fullPath,
                        baseName,
                        IsGlassModuleName(baseName)));
                }
            }
            else
            {
                // A malformed header, an oversized stream, or trailing data is
                // not an empty/complete unload inventory.
                unloadStatus = "Partial";
            }
        }

        // GlassCrashUserStream (0x474C0001)
        GlassCrashUserSnapshot? glassSnapshot = null;
        if (dirs.TryGetValue(StreamTypeGlassCrashSnapshot, out var glassLoc))
        {
            if (glassLoc.Size < 256)
                glassStreamError = $"Glass user-stream is too short ({glassLoc.Size} bytes; expected 256)";
            else
            {
                var buf = ReadBytes(fs, glassLoc.Rva, 256);
                glassSnapshot = TryParseGlassSnapshot(buf, out glassStreamError);
            }
        }
        var glassStreamStatus = glassSnapshot is not null ? "valid"
            : glassStreamSeen ? "invalid"
            : streamDirectoryValid ? "not-present" : "unknown";
        if (glassStreamStatus == "not-present" && streamCount > safeStreamCount)
        {
            glassStreamStatus = "unknown";
            glassStreamError = "Minidump stream directory exceeds the bounded scan limit";
        }
        if (glassStreamStatus == "unknown" && glassStreamError is null)
            glassStreamError = "Minidump stream directory is missing or truncated";

        // Determine process bitness accurately (including WOW64 dumps)
        var hasWow64Dll = modules.Any(m =>
            m.BaseName.Equals("wow64.dll", StringComparison.OrdinalIgnoreCase) ||
            m.FullPath.Contains(@"\SysWOW64\", StringComparison.OrdinalIgnoreCase));
        var is64 = procArch is ArchAmd64 or ArchArm64;
        if (exceptionCtxSize == 0x2CC)
            is64 = false;
        else if (exceptionCtxSize >= 0x4D0)
            is64 = true;
        else if (procArch == ArchIntel)
            is64 = false;
        else if (hasWow64Dll && modules.Count > 0 && modules[0].BaseAddress < 0x1_0000_0000UL)
            is64 = false;

        var isWow64 = !is64 && (procArch == ArchAmd64 || hasWow64Dll);

        ulong end = 0;
        foreach (var m in modules.OrderBy(m => m.BaseAddress))
        {
            if (m.BaseAddress == 0 || m.SizeOfImage == 0 || m.BaseAddress > ulong.MaxValue - m.SizeOfImage ||
                m.BaseAddress < end || string.IsNullOrWhiteSpace(m.BaseName))
                inventoryStatus = "Partial";
            end = m.BaseAddress > ulong.MaxValue - m.SizeOfImage ? ulong.MaxValue : m.BaseAddress + m.SizeOfImage;
        }
        ulong unloadedEnd = 0;
        foreach (var m in unloaded.OrderBy(m => m.BaseAddress))
        {
            if (string.IsNullOrWhiteSpace(m.BaseName) || m.SizeOfImage == 0 || m.BaseAddress == 0 ||
                m.BaseAddress > ulong.MaxValue - m.SizeOfImage || m.BaseAddress < unloadedEnd)
                unloadStatus = "Partial";
            unloadedEnd = m.BaseAddress > ulong.MaxValue - m.SizeOfImage
                ? ulong.MaxValue : m.BaseAddress + m.SizeOfImage;
        }

        return new MinidumpMetadata(
            DumpPath: dumpPath,
            FileSizeBytes: fileLen,
            DumpTimeUtc: dumpTimeUtc,
            MinidumpFlags: flags,
            ProcessorArchitecture: procArch,
            Is64BitProcess: is64,
            IsWow64: isWow64,
            NumberOfProcessors: numCpus,
            OsMajor: osMajor,
            OsMinor: osMinor,
            OsBuild: osBuild,
            ProcessId: pid,
            ProcessCreateTimeUtc: createTimeUtc,
            Exception: exception,
            Modules: modules,
            UnloadedModules: unloaded,
            GlassSnapshot: glassSnapshot,
            GlassStreamStatus: glassStreamStatus,
            GlassStreamError: glassStreamError,
            StreamTypes: streamTypes,
            StreamDirectoryValid: streamDirectoryValid,
            DeclaredStreamCount: streamCount, InventoryStatus: inventoryStatus, UnloadStatus: unloadStatus, ExceptionContextValid: contextValid);
    }

    public static bool IsGlassModuleName(string baseName)
    {
        if (string.IsNullOrWhiteSpace(baseName))
            return false;

        return baseName.Equals("GlassCompat.dll", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("GlassCore.dll", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("WndCompat.dll", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("ExplorerCompat.dll", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("TaskbarCompat.dll", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("UICompat.dll", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("GlassHost.exe", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("GlassSettings.exe", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("GlassSettings.Native.dll", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("GlassShellExt.dll", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("GlassSetup.exe", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("OpenGlass.dll", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("GlassShellHost.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSystemModulePath(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return false;

        return fullPath.Contains(@"\Windows\System32\", StringComparison.OrdinalIgnoreCase)
            || fullPath.Contains(@"\Windows\SysWOW64\", StringComparison.OrdinalIgnoreCase)
            || fullPath.Contains(@"\Windows\WinSxS\", StringComparison.OrdinalIgnoreCase)
            || fullPath.Contains(@"\Windows\Microsoft.NET\", StringComparison.OrdinalIgnoreCase)
            || fullPath.Contains(@"\Windows\SystemApps\", StringComparison.OrdinalIgnoreCase)
            || fullPath.EndsWith(@"\Windows\explorer.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsKnownHookModule(string baseName)
    {
        if (string.IsNullOrWhiteSpace(baseName))
            return false;
        foreach (var prefix in KnownHookPrefixes)
        {
            if (baseName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool TryParseRsds(byte[] cv, out string? pdbFileName, out string? pdbId)
    {
        pdbFileName = null;
        pdbId = null;
        if (cv.Length < 25)
            return false;

        var sig = BinaryPrimitives.ReadUInt32LittleEndian(cv.AsSpan(0, 4));
        if (sig != RsdsSignature)
            return false;

        var guid = new Guid(cv.AsSpan(4, 16));
        var age = BinaryPrimitives.ReadUInt32LittleEndian(cv.AsSpan(20, 4));
        var nameEnd = Array.IndexOf(cv, (byte)0, 24);
        var nameLen = nameEnd >= 24 ? nameEnd - 24 : cv.Length - 24;
        var rawPath = nameLen > 0 ? Encoding.UTF8.GetString(cv, 24, nameLen) : string.Empty;

        pdbFileName = ExtractBaseName(rawPath);
        pdbId = $"{guid:N}".ToUpperInvariant() + age.ToString("X");
        return !string.IsNullOrWhiteSpace(pdbFileName);
    }

    private static GlassCrashUserSnapshot? TryParseGlassSnapshot(byte[] buf, out string? error)
    {
        error = null;
        if (buf.Length < 256)
        {
            error = "Glass user-stream is shorter than 256 bytes";
            return null;
        }

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(0, 4));
        var version = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(4, 4));
        var structSize = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(8, 4));
        if (magic != GlassSnapshotMagic || version != 1 || structSize != 256)
        {
            error = $"Invalid Glass header (magic=0x{magic:X8}, version={version}, size={structSize}; expected GLC1/v1/256)";
            return null;
        }

        var archBits = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(12, 4));
        var pid = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(16, 4));
        var tid = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(20, 4));
        var exCode = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(24, 4));
        var captureSite = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(28, 4));
        if (archBits is not (32 or 64) || captureSite > 2)
        {
            error = $"Invalid Glass snapshot fields (arch={archBits}, captureSite={captureSite})";
            return null;
        }
        var exAddr = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(32, 8));
        var faultGlassMask = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(40, 4));
        var glassLoadedMask = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(44, 4));
        var hostPid = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(48, 4));
        var eventFlags = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(52, 4));
        var slotKind = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(56, 4));
        var slotPath = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(60, 4));
        var slotState = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(64, 4));
        var slotModuleBits = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(68, 4));
        var slotUnloadResult = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(72, 4));
        var slotDiagFlags = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(76, 4));
        var slotDiagLifecycle = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(80, 4));
        var slotShutdownPhase = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(84, 4));
        var slotSubclassTotal = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(88, 4));
        var dumpTier = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(92, 4));
        var slotSubclassMask = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(96, 8));
        var fileTimeUtc = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(104, 8));

        DateTime? tsUtc = null;
        if (fileTimeUtc > 0 && fileTimeUtc <= (ulong)long.MaxValue)
        {
            try { tsUtc = DateTime.FromFileTimeUtc((long)fileTimeUtc); } catch { }
        }

        var nameEnd = Array.IndexOf(buf, (byte)0, 112, 64);
        var nameLen = nameEnd >= 112 ? nameEnd - 112 : 64;
        var faultMod = nameLen > 0 ? Encoding.UTF8.GetString(buf, 112, nameLen) : string.Empty;
        var explorerCount = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(176, 4));
        var dumpTypeFlags = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(180, 4));
        var breadcrumbSequence = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(184, 4));
        var breadcrumbFlags = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(188, 4));
        var breadcrumbs = new List<GlassCrashBreadcrumb>(8);
        for (var i = 0; i < 8; i++)
        {
            var eventId = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(192 + i * 8, 4));
            var uptime = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(196 + i * 8, 4));
            if (eventId != 0)
                breadcrumbs.Add(new GlassCrashBreadcrumb(eventId, uptime));
        }

        return new GlassCrashUserSnapshot(
            archBits,
            pid,
            tid,
            exCode,
            captureSite,
            exAddr,
            faultGlassMask,
            glassLoadedMask,
            hostPid,
            eventFlags,
            slotKind,
            slotPath,
            slotState,
            slotModuleBits,
            slotUnloadResult,
            slotDiagFlags,
            slotDiagLifecycle,
            slotShutdownPhase,
            slotSubclassTotal,
            slotSubclassMask,
            tsUtc,
            faultMod,
            explorerCount,
            dumpTier,
            dumpTypeFlags,
            breadcrumbSequence,
            breadcrumbFlags,
            breadcrumbs);
    }

    private static string? ReadMinidumpString(FileStream fs, long fileLen, uint rva)
    {
        if (rva == 0 || (long)rva + 4 > fileLen)
            return null;
        var lenBuf = ReadBytes(fs, rva, 4);
        var byteLen = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
        if (byteLen == 0 || byteLen > 4096 || (byteLen & 1) != 0)
            return null;
        if ((long)rva + 4 + byteLen > fileLen)
            return null;
        var strBuf = ReadBytes(fs, (long)rva + 4, (int)byteLen);
        var value = Encoding.Unicode.GetString(strBuf).TrimEnd('\0');
        return value.Length == 0 || value.Contains('\uFFFD') || value.Any(char.IsControl) ? null : value;
    }

    private static byte[] ReadBytes(FileStream fs, long offset, int count)
    {
        fs.Position = offset;
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = fs.Read(buffer, read, count - read);
            if (n == 0)
                throw new EndOfStreamException("Unexpected end of minidump file.");
            read += n;
        }
        return buffer;
    }

    private static string ExtractBaseName(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        var idx = path.LastIndexOfAny(['\\', '/']);
        return idx >= 0 && idx + 1 < path.Length ? path[(idx + 1)..] : path;
    }
}
