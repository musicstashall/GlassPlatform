#pragma once

#include <windows.h>

#include <cstddef>

// CustomHooks (этап 4): IAT-хуки для API видов Other/Custom, у которых нет
// слотов в RootGdiHooks (DrawThemeText, TabbedTextOutW/A). Своя таблица
// зависимостей HookDispatcher; включение — только PatchHookDispatcher по
// сессиям патча (PatchProvider). Тела детуров — патчевые ветки в стиле
// Root_My*: проверка активности по окну-хосту сессии, условия флагов и
// непрозрачная заливка (blackness / highlight, альфа 255) перед оригиналом.
namespace GlassCore::CustomHooks
{
    // Слоты собственной таблицы (не OHK_* из RootGdiHooks).
    enum CustomOhk : size_t
    {
        OHK_CUSTOM_DRAWTTHEMETEXT = 0,
        OHK_CUSTOM_TABBEDTEXT_OUT_W,
        OHK_CUSTOM_TABBEDTEXT_OUT_A,
        OHK_CUSTOM_COUNT,
    };

    // Включить/выключить IAT-хук Custom-таблицы для модуля (ref-count,
    // как EnableRootHook).
    bool EnableCustomHook(void* baseAddress, size_t index, bool enable) noexcept;
}
