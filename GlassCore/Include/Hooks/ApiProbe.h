#pragma once

#include <windows.h>

// ApiProbe (этап 5, D7): зонд в GlassCore. Detours на API галереи
// DebugDetourHooks и дополнительные GDI-вызовы (галерея удалена в этапе 8)
// + собственные детуры-отслеживатели сессий
// (BeginPaint/EndPaint/GetDC/GetDCEx/ReleaseDC/CreateCompatibleDC/
// DeleteDC, thread_local стек). Запись — в кольцо GlassPatchSession.
// Режим «только зонд» при незапущенной платформе: GlassCore_ProbeOnlyInit
// (маркер Local\GlassCore.ProbeOnly.<pid>, DllMain пропускает Engine).
namespace GlassCore::ApiProbe
{
    // Фильтр детуров зонда по дереву API студии: только перечисленные
    // apiId (GlassPatchTraceApi) из галереи устанавливаются. count == 0 —
    // все детуры. Детуюры сессий (BeginPaint/EndPaint/GetDC/ReleaseDC/
    // CreateCompatibleDC/DeleteDC) ставятся всегда — без них студия не
    // строит дерево лога. Студия выставляет фильтр ДО ProbeOnlyInit.
    struct ProbeApiFilter
    {
        uint32_t count = 0;
        uint32_t ids[256] = {};
    };

    [[nodiscard]] bool SetApiFilter(const ProbeApiFilter* filter) noexcept;

    // Установить все детуры зонда. Идемпотентно; false — секция сессии
    // недоступна или установка не удалась.
    [[nodiscard]] bool Start() noexcept;

    // Ступень 1 выгрузки зонда (единая для probe-only и платформенного
    // стопа): флаги остановки -> ожидание ухода активных детуров ->
    // detach-транзакция -> устойчивая тишина детуров -> закрытие секции.
    // false means that hooks or active detour threads still require
    // another stop attempt; образ выгружать нельзя.
    [[nodiscard]] bool Stop() noexcept;

    // true, пока детур установлен или вызов детура ещё исполняется.
    [[nodiscard]] bool IsActive() noexcept;
}
