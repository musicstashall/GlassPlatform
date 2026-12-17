#pragma once

namespace GlassCompat::Detail
{
    // Тривиальное состояние: thread_local объект с {} обнуляется без динамической инициализации.
    struct CrashGuardReentryState
    {
        bool active;

        [[nodiscard]] bool TryEnter() noexcept
        {
            if (active)
                return false;
            active = true;
            return true;
        }

        void Leave() noexcept
        {
            active = false;
        }
    };
}
