#pragma once

#include <windows.h>

// PatchProvider (этап 4, D5): провайдер патча GlassCore поверх
// PaintDispatcher. Регистрирует четыре канала сессий (paint, postpaint,
// getdc, compatdc) и на каждой сессии включает IAT-хуки патча только на
// время сессии (PatchHookDispatcher + PatchHookTable), затем отключает.
// Заменяет Root::ApplyPatchHooks и PatchPaintRuntime: один путь для root,
// контролов, popup и предпросмотра студии. Карта HookDispatcher по карте
// патча строится один раз при старте (PatchHookTable::Build).
namespace GlassCore::PatchProvider
{
    // Engine::Startup: построить таблицу и подписаться на PaintDispatcher.
    void Startup() noexcept;

    // Снять все включённые сессии текущего потока (shutdown).
    void Shutdown() noexcept;
}
