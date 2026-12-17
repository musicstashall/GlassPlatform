#pragma once

#include <cstdint>

namespace Shared::CrashUserStream
{
    // Custom MINIDUMP_STREAM_TYPE (> LastReservedStream = 0xFFFF): 'GL' + version 1.
    inline constexpr std::uint32_t kStreamType = 0x474C0001u;
    // Little-endian 'GLC1'.
    inline constexpr std::uint32_t kMagic = 0x31434C47u;
    inline constexpr std::uint32_t kVersion = 1u;

    enum CaptureSite : std::uint32_t
    {
        CaptureSiteUnknown = 0,
        CaptureSiteVeh = 1,
        CaptureSiteUef = 2,
    };

    enum EventFlags : std::uint32_t
    {
        EventStopOpen = 1u << 0,
        EventStopSignaled = 1u << 1,
        EventHostShutdownOpen = 1u << 2,
        EventHostShutdownSignaled = 1u << 3,
        EventUnloadRequestOpen = 1u << 4,
        EventUnloadRequestSignaled = 1u << 5,
        EventInjectSlotFound = 1u << 6,
        EventIsExplorer = 1u << 7,
    };

    enum BreadcrumbEvent : std::uint32_t
    {
        BreadcrumbGuardInstalled = 1,
        BreadcrumbGuardReasserted = 2,
        BreadcrumbGuardUninstalling = 3,
        BreadcrumbGuardUninstalled = 4,
        BreadcrumbVehEntered = 5,
        BreadcrumbUefEntered = 6,
        BreadcrumbDumpAttempt = 7,
        BreadcrumbDumpThrottled = 8,
        BreadcrumbDumpWritten = 9,
        BreadcrumbDumpFailed = 10,
        BreadcrumbSnapshotBuilt = 11,
        BreadcrumbReentryBlocked = 12,
        BreadcrumbGuardException = 13,
    };

    inline constexpr std::uint32_t kBreadcrumbCapacity = 8;
    inline constexpr std::uint32_t kBreadcrumbTruncated = 1u << 0;

    enum GlassModuleMask : std::uint32_t
    {
        GlassModCompat = 1u << 0,
        GlassModCore = 1u << 1,
        GlassModWnd = 1u << 2,
        GlassModExplorer = 1u << 3,
        GlassModTaskbar = 1u << 4,
        GlassModUiCompat = 1u << 5,
        GlassModOther = 1u << 6,
    };

#pragma pack(push, 4)
    // Fixed-size POD micro-snapshot written by GlassCompat CrashGuard into
    // MINIDUMP_USER_STREAM (zero heap allocations on the crashing thread).
    struct GlassCrashSnapshotV1
    {
        std::uint32_t magic;
        std::uint32_t version;
        std::uint32_t structSize;
        std::uint32_t archBits;            // 64 or 32
        std::uint32_t pid;
        std::uint32_t tid;
        std::uint32_t exceptionCode;
        std::uint32_t captureSite;         // CaptureSite (VEH / UEF)
        std::uint64_t exceptionAddress;
        std::uint32_t faultGlassMask;      // GlassModuleMask for faulting IP module
        std::uint32_t glassLoadedMask;     // GlassModuleMask currently loaded in process
        std::uint32_t hostPid;             // Local\GlassHostPid.{x64,x86}
        std::uint32_t eventFlags;          // EventFlags bitmask
        std::uint32_t slotKind;            // InjectProcessMap::Kind
        std::uint32_t slotPath;            // InjectProcessMap::Slot::path
        std::uint32_t slotState;           // InjectProcessMap::State
        std::uint32_t slotModuleBits;      // InjectProcessMap::ModuleBits
        std::uint32_t slotUnloadResult;    // InjectProcessMap::Slot::unloadResult
        std::uint32_t slotDiagFlags;       // InjectProcessMap::DiagFlags
        std::uint32_t slotDiagLifecycle;   // InjectProcessMap::DiagLifecycle
        std::uint32_t slotShutdownPhase;   // InjectProcessMap::ShutdownPhase
        std::uint32_t slotSubclassWindowTotal;
        std::uint32_t dumpTier;            // 1/2/3 when recorded; 0 = older snapshot
        std::uint64_t slotSubclassKindMask;
        std::uint64_t fileTimeUtc;         // FILETIME as uint64
        char faultModuleName[64];          // ASCII/UTF-8 base filename, NUL-terminated
        std::uint32_t explorerCrashSeriesCount;
        std::uint32_t dumpTypeFlags;       // MINIDUMP_TYPE flags for the successful attempt; 0 = older snapshot
        std::uint32_t breadcrumbSequence;  // monotonically increasing process-local sequence
        std::uint32_t breadcrumbFlags;
        struct Breadcrumb
        {
            std::uint32_t event;           // BreadcrumbEvent
            std::uint32_t uptimeSeconds;   // GetTickCount64()/1000, low 24 bits (wrap ~194 days)
        } breadcrumbs[kBreadcrumbCapacity];
    };
#pragma pack(pop)

    static_assert(sizeof(GlassCrashSnapshotV1) == 256, "GlassCrashSnapshotV1 size must match C# MinidumpReader");
}
