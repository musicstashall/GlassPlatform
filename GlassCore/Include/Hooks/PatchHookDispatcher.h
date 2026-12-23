#pragma once

#include <windows.h>

#include <GlassPatch.h>

#include <vector>

#include <Hooks/PatchHooks.h>

// PatchHookDispatcher (этап 4): включение/отключение IAT-хуков одной
// сессии патча для HWND через существующий HookDispatcher (EnableRootHook,
// ref-counted по паре module+OHK) и регистрация активного состояния для
// тел Root_My*/Custom_* (PatchHooks::IsActive/GetActiveMode).
namespace GlassCore::PatchHookDispatcher
{
    // Включить хуки сессии: EnableRootHook на каждый ResolvedHook и
    // RegisterActiveSession. Возвращает число включённых хуков.
    size_t EnableSession(HWND hwnd, GlassShared::GlassPatchSessionKind session,
                         const std::vector<PatchHooks::ResolvedHook>& hooks) noexcept;

    // Выключить хуки сессии: симметричный DisableRootHook + снять активную
    // запись сессии. Порядок — обратный EnableSession (LIFO по стеку).
    void DisableSession(HWND hwnd, GlassShared::GlassPatchSessionKind session,
                        const std::vector<PatchHooks::ResolvedHook>& hooks) noexcept;
}
