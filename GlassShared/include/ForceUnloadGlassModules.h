#pragma once

#include <Windows.h>

namespace Shared::ForceUnloadGlassModules
{
    enum class ForceUnloadResult : int
    {
        Failed = 0,
        Ok = 1,
        /// GS x64 / иной native x64: цель WOW64 — CreateRemoteThread(FreeLibrary) здесь невозможен.
        NeedsX86Agent = 2,
        BlockedHost = 3,
        /// В целевом PID идёт shutdown (фаза 1..6): слепой FreeLibrary снял бы
        /// образ под выполняющимся потоком (дамп SEH 17.11.2026). Повторить,
        /// когда shutdown завершится (фаза CompatDone/CompatKept) или не начнётся.
        ShutdownInProgress = 4,
    };

    /// Unlocker-стиль: CreateRemoteThread(FreeLibrary) для всех Glass*.dll в целевом PID
    /// (same-bitness): TaskbarCompat/ExplorerCompat/UICompat включены наравне с остальными;
    /// накопленные IXDE LoadLibrary-ссылки снимаются повторными decrement-проходами,
    /// успех — только по физическому отсутствию всех модулей в целевом процессе.
    [[nodiscard]] ForceUnloadResult ForceUnload(DWORD pid) noexcept;

    [[nodiscard]] bool IsWow64ProcessPid(DWORD pid) noexcept;
}
