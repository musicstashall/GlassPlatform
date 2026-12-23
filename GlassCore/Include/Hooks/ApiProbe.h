#pragma once

#include <windows.h>

// ApiProbe (этап 5, D7): зонд в GlassCore. Detours на всех 41 слотах
// DebugDetourHooks (паритет; DebugDetourHooks не изменяется и удаляется
// сразу, как ApiProbe заработает) + собственные детуры-отслеживатели
// сессий (BeginPaint/EndPaint/GetDC/GetDCEx/ReleaseDC/CreateCompatibleDC/
// DeleteDC, thread_local стек). Запись — в кольцо GlassPatchSession.
// Режим «только зонд» при незапущенной платформе: GlassCore_ProbeOnlyInit
// (маркер Local\GlassCore.ProbeOnly.<pid>, DllMain пропускает Engine).
namespace GlassCore::ApiProbe
{
    // Установить все детуры зонда. Идемпотентно; false — секция сессии
    // недоступна или установка не удалась.
    [[nodiscard]] bool Start() noexcept;

    // Снять все детуры зонда и закрыть представление секции.
    void Stop() noexcept;

    [[nodiscard]] bool IsActive() noexcept;
}
