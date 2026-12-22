#pragma once
#include <windows.h>

namespace GlassCompat::Detail
{
    // Состояние реентерабельности crash-guard. ОБЫЧНЫЙ глобальный объект,
    // НЕ thread_local: VEH/UEF-обработчик обязан работать даже на потоке,
    // у которого TLS-массив недоступен/не инициализирован (дамп 98264:
    // фолт обработчика на `mov ecx, fs:[0x2C]` при нулевом TLS-указателе
    // уходил на повторный dispatch — бесконечная рекурсия исключений,
    // процесс выглядел зависшим). Владелец — tid потока внутри обработчика;
    // второй поток на момент разбора тоже получает отказ (для crash-guard
    // достаточно одного разбирающего потока).
    struct CrashGuardReentryState
    {
        volatile LONG ownerThreadId = 0;

        [[nodiscard]] bool TryEnter() noexcept
        {
            const LONG tid = static_cast<LONG>(GetCurrentThreadId());
            if (tid == 0)
                return false;
            LONG expected = 0;
            return InterlockedCompareExchange(&ownerThreadId, tid, expected) == 0;
        }

        void Leave() noexcept
        {
            const LONG tid = static_cast<LONG>(GetCurrentThreadId());
            if (tid != 0)
                (void)InterlockedCompareExchange(&ownerThreadId, 0, tid);
        }
    };
}
