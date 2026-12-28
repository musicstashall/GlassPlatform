#pragma once

#include <Windows.h>
#include <cstddef>
#include <cstdint>
#include <cstdio>

namespace Shared::InjectProcessMap
{
#if defined(_WIN64)
    inline constexpr wchar_t kMappingName[] = L"Local\\GlassPlatform.InjectMap.x64";
#else
    inline constexpr wchar_t kMappingName[] = L"Local\\GlassPlatform.InjectMap.x86";
#endif
    /// Legacy имя (до dual-arch); GS читает как fallback x64.
    inline constexpr wchar_t kMappingNameLegacy[] = L"Local\\GlassPlatform.InjectMap";
    inline constexpr wchar_t kMappingNameX64[] = L"Local\\GlassPlatform.InjectMap.x64";
    inline constexpr wchar_t kMappingNameX86[] = L"Local\\GlassPlatform.InjectMap.x86";

    inline constexpr DWORD kMagic = 0x4D504947u; // 'GIPM' LE
    inline constexpr DWORD kVersion = 2u;
    inline constexpr DWORD kSlotCount = 512u;
    inline constexpr DWORD kExeNameChars = 64u;

    enum class Kind : std::uint8_t
    {
        None = 0,
        ActiveGui = 1,
        RejectedBlockList = 2,
        RejectedForbidden = 3,
    };

    enum class State : std::uint8_t
    {
        Empty = 0,
        Alive = 1,
        Unloading = 2,
        Unloaded = 3,
    };

    enum ModuleBits : std::uint32_t
    {
        ModuleCompat = 1u << 0,
        ModuleCore = 1u << 1,
        ModuleWnd = 1u << 2,
        ModuleExplorer = 1u << 3,
        ModuleTaskbar = 1u << 4,
        ModuleUICompat = 1u << 5,
    };

    /// Флаги подсистем (пишут Startup/Shutdown / Install/Uninstall владельцы).
    /// DiagTaskbar описывает загруженный TaskbarCompat; DiagTaskbarVisualTree —
    /// отдельно подтверждённую публикацию TAP после успешного Advise;
    /// DiagTaskbarIconEffects — отдельную подсистему анимации иконок таскбара
    /// (включена настройками и прикреплена к живым кнопкам).
    enum DiagFlags : std::uint32_t
    {
        DiagHooks = 1u << 0,
        DiagPaintDispatcher = 1u << 1,
        DiagModuleHandler = 1u << 2,
        DiagExplorer = 1u << 3,
        DiagTaskbar = 1u << 4,
        DiagWinEventProc = 1u << 5, // WndCompat WinEventHook tracker
        DiagCrashGuard = 1u << 6,   // GlassCompat CrashGuard
        DiagUICompat = 1u << 7,     // UICompat CoreWindow IXDE
        DiagLoader = 1u << 8,       // Loader: загрузка/выгрузка модулей
        DiagTaskbarVisualTree = 1u << 9, // Taskbar TAP: Advise completed and session published
        DiagTaskbarIconEffects = 1u << 10, // Taskbar icon animation: enabled and attached to buttons
    };

    /// Фазы выгрузки модулей (координация shutdown через shared memory).
    /// GlassCompat пишет фазу; модули читают для синхронизации.
    enum ShutdownPhase : std::uint32_t
    {
        ShutdownPhaseNone             = 0,
        ShutdownPhaseCoreDetaching    = 1,  // GlassCore снимает subclass'ы
        ShutdownPhaseCoreDone         = 2,  // GlassCore готов к FreeLibrary
        ShutdownPhaseUiDetaching      = 3,  // UICompat останавливает COM callbacks
        ShutdownPhaseUiDone           = 4,  // UICompat готов к FreeLibrary
        ShutdownPhaseWndDetaching     = 5,  // WndCompat снимает subclass'ы
        ShutdownPhaseWndDone          = 6,  // WndCompat готов к FreeLibrary
        // ExecuteShutdown завершился ЦЕЛИКОМ, включая решения «оставить модуль»
        // (stale-колбэки / живой воркер лога). Только после этой фазы слепой
        // ForceUnload снаружи снова разрешён (дамп SEH 17.11.2026).
        // Если хоть один модуль оставлен, публикуется CompatKept (8) вместо него.
        ShutdownPhaseCompatDone       = 7,
        // ExecuteShutdown завершился целиком, но часть модулей оставлена
        // (kept): внутрипроцессный shutdown выполнен, удержание — только
        // LoadLibrary-ссылки (IXDE-пины). Явный ForceUnload снаружи разрешён
        // так же, как после CompatDone; фазы 1..6 (shutdown идёт) блокируют.
        ShutdownPhaseCompatKept       = 8,
    };

    /// Промежуточные состояния подсистем (пишут модули при старте/остановке).
    /// Каждый бит соответствует DiagFlags: бит set = подсистема в фазе Starting.
    /// diagFlags=0 + diagLifecycle=bit → Starting (жёлтый).
    /// diagFlags=bit + diagLifecycle=0 → Running (зелёный).
    /// diagFlags=0 + diagLifecycle=0  → Unloaded (нет кружка).
    enum DiagLifecycle : std::uint32_t
    {
        DiagLifecycleHooks            = DiagHooks,
        DiagLifecyclePaintDispatcher  = DiagPaintDispatcher,
        DiagLifecycleModuleHandler    = DiagModuleHandler,
        DiagLifecycleExplorer         = DiagExplorer,
        DiagLifecycleTaskbar          = DiagTaskbar,
        DiagLifecycleWinEventProc     = DiagWinEventProc,
        DiagLifecycleCrashGuard       = DiagCrashGuard,
        DiagLifecycleUICompat         = DiagUICompat,
        DiagLifecycleLoader           = DiagLoader,
        DiagLifecycleTaskbarVisualTree = DiagTaskbarVisualTree,
        DiagLifecycleTaskbarIconEffects = DiagTaskbarIconEffects,
    };

#pragma pack(push, 4)
    struct Slot
    {
        /// Seqlock: нечётное = запись; чётное = стабильно. Доступ через atomic_ref.
        LONG seq;
        DWORD pid;
        Kind kind;
        std::uint8_t path;
        State state;
        std::uint8_t reserved;
        std::uint32_t moduleBits;
        std::uint32_t unloadResult;
        std::uint32_t diagFlags;
        std::uint32_t diagLifecycle;     // DiagLifecycle bitmask: bit set = Starting
        std::uint32_t subclassWindowTotal;
        std::uint64_t subclassKindMask;
        wchar_t exeName[kExeNameChars];
        std::uint32_t shutdownPhase;      // ShutdownPhase: координация выгрузки
        std::uint32_t reserved2;          // padding для 16-byte align
    };

    struct Header
    {
        DWORD magic;
        DWORD version;
        DWORD slotCount;
        DWORD reserved;
        Slot slots[kSlotCount];
    };
#pragma pack(pop)

    static_assert(sizeof(Slot) == 176, "InjectProcessMap::Slot stride must match GS native parse");
    static_assert(alignof(Slot) == 4, "InjectProcessMap::Slot alignment must stay at 4 bytes");
    static_assert(offsetof(Slot, seq) == 0, "InjectProcessMap::Slot sequence offset must stay at 0");
    static_assert(offsetof(Slot, pid) == 4, "InjectProcessMap::Slot PID offset must stay at 4");
    static_assert(offsetof(Slot, kind) == 8, "InjectProcessMap::Slot payload offset must stay at 8");

    [[nodiscard]] bool CreateHostResources(SECURITY_ATTRIBUTES* sa) noexcept;
    void CloseHostResources() noexcept;

    [[nodiscard]] bool TryUpsert(
        DWORD pid,
        Kind kind,
        std::uint8_t path,
        State state,
        std::uint32_t moduleBits,
        const wchar_t* exeName) noexcept;

    [[nodiscard]] bool TrySetState(DWORD pid, State state) noexcept;
    [[nodiscard]] bool TrySetModuleBits(DWORD pid, std::uint32_t moduleBits) noexcept;
    /// Прочитать moduleBits Alive-слота (0 если нет). Для host Toolhelp merge.
    [[nodiscard]] bool TryGetModuleBits(DWORD pid, std::uint32_t& outBits) noexcept;
    [[nodiscard]] bool TrySetUnloadResult(DWORD pid, std::uint32_t unloadResult) noexcept;
    [[nodiscard]] bool TrySetDiagFlag(DWORD pid, std::uint32_t flag, bool active) noexcept;
    /// Установить/сбросить бит diagLifecycle (Starting phase).
    [[nodiscard]] bool TrySetDiagLifecycle(DWORD pid, std::uint32_t lifecycleBit, bool active) noexcept;
    /// Записать фазу выгрузки (ShutdownPhase) в слот.
    [[nodiscard]] bool TrySetShutdownPhase(DWORD pid, std::uint32_t phase) noexcept;
    /// Прочитать фазу выгрузки (false — слота нет; outPhase=ShutdownPhaseNone).
    [[nodiscard]] bool TryGetShutdownPhase(DWORD pid, std::uint32_t& outPhase) noexcept;
    [[nodiscard]] bool TryPublishSubclassStats(
        DWORD pid,
        std::uint32_t windowTotal,
        std::uint64_t kindMask) noexcept;
    [[nodiscard]] bool TryClearPid(DWORD pid) noexcept;
    /// Очистка слота в конкретной карте (x64/x86/legacy) — для GS dual-arch.
    [[nodiscard]] bool TryClearPidFromMapping(const wchar_t* mappingName, DWORD pid) noexcept;

    [[nodiscard]] bool TryReadSlotForPid(DWORD pid, Slot& outSlot) noexcept;
    [[nodiscard]] bool TryReadSlots(Slot* outSlots, DWORD maxSlots, DWORD* outCount) noexcept;
    [[nodiscard]] bool TryReadSlotsFromMapping(
        const wchar_t* mappingName,
        Slot* outSlots,
        DWORD maxSlots,
        DWORD* outCount) noexcept;

    [[nodiscard]] bool IsMapAvailable() noexcept;
    [[nodiscard]] bool IsMappingAvailable(const wchar_t* mappingName) noexcept;

    inline void FormatUnloadRequestName(wchar_t* buf, size_t cch, DWORD pid) noexcept
    {
        if (!buf || cch == 0)
            return;
        (void)swprintf_s(buf, cch, L"Local\\GlassCompat.UnloadRequest.%lu", static_cast<unsigned long>(pid));
    }

    [[nodiscard]] inline HANDLE CreateUnloadRequestEvent(SECURITY_ATTRIBUTES* sa) noexcept
    {
        wchar_t name[96]{};
        FormatUnloadRequestName(name, _countof(name), GetCurrentProcessId());
        return CreateEventW(sa, FALSE, FALSE, name);
    }

    [[nodiscard]] inline bool SignalUnloadRequest(DWORD pid) noexcept
    {
        if (pid == 0)
            return false;
        wchar_t name[96]{};
        FormatUnloadRequestName(name, _countof(name), pid);
        HANDLE h = OpenEventW(EVENT_MODIFY_STATE, FALSE, name);
        if (!h)
            return false;
        const BOOL ok = SetEvent(h);
        CloseHandle(h);
        return ok != FALSE;
    }
}
