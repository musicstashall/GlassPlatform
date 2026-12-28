#pragma once

#include <windows.h>

#include <GlassPatch.h>

#include <string_view>

// PatchHookTable (этап 4): runtime-вариант таблицы зависимостей
// HookDispatcher для патчевых API. Таблица api -> (OHK-слот, вид)
// собирается один раз при старте (PatchProvider::Startup) из единого
// каталога GlassPatchApiCatalog и дальше только читается. ANSI-варианты
// (DrawTextA и т.п.) в каталоге есть, но IAT-слоты платформы пока
// W-only: Lookup для них возвращает false, как раньше MapApi.
namespace GlassCore::PatchHookTable
{
    // Собрать таблицу один раз (идемпотентно).
    void Build();

    struct PatchHookSlot
    {
        bool custom = false; // true — слот CustomHooks, false — OHK_* RootGdiHooks
        size_t index = 0;
    };

    // api вида "user32!DrawTextW" -> слот и вид. false — API не
    // поддерживается платформой (ANSI-варианты без слотов, см. заголовок).
    [[nodiscard]] bool Lookup(std::wstring_view api, PatchHookSlot& slot,
                              GlassShared::GlassPatchApiKind& kind);
}
