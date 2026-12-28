#pragma once

#include <windows.h>

#include <cstdint>
#include <string>
#include <vector>

#include "GlassPatch.h"

namespace GlassShared
{
    // Индекс патчей в общей памяти (этап 3, D2). Хост один раз разбирает
    // Patches\Enabled и строит неизменяемый, версионированный индекс;
    // каждый процесс при старте открывает индекс и копирует только свои
    // записи. Локального разбора файлов процессами нет: индекс отсутствует,
    // устарел или версия не совпадает — процесс работает без патчей.
    //
    // Формат указателе-свободный и стабильный между разрядностями:
    // заголовок, таблица записей (exe + смещения/длины JSON-документов),
    // пул UTF-16-ключей и UTF-8 JSON. Заголовок имеет фиксированный wire-
    // размер 40 байт: generation занимает 8 байт, а trailing reserved — 4;
    // reserved должен быть нулевым. Двойной буфер A/B: запись идёт в
    // неактивный слот, коммит-флаг выставляется последним; читатель берёт
    // валидный слот с большей генерацией. Ключ "*" — документы scope=all.
    inline constexpr uint32_t kGlassPatchIndexMagic = 0x31504947; // 'GPI1'
    inline constexpr uint32_t kGlassPatchIndexVersion = 1;
    inline constexpr wchar_t kGlassPatchIndexMappingA[] = L"Local\\GlassPatchIndex.A";
    inline constexpr wchar_t kGlassPatchIndexMappingB[] = L"Local\\GlassPatchIndex.B";
    inline constexpr uint32_t kGlassPatchIndexHeaderBytes = 40;
    inline constexpr uint32_t kGlassPatchIndexEntryBytes = 16;

    // Хост: разобрать enabledDirectory (только *.glasspatch), построить
    // индекс. При ошибке возвращает false и заполняет error.
    [[nodiscard]] bool GlassPatchIndexBuild(const std::wstring& enabledDirectory, std::wstring* error);

    // Процесс: скопировать документы для exeLower (регистронезависимо) и
    // scope=all. Возвращает false, если индекс отсутствует, повреждён или
    // версия не совпадает. Успех с пустым списком — индекс валиден, но для
    // этого процесса патчей нет.
    [[nodiscard]] bool GlassPatchIndexLoadForProcess(
        const std::wstring& exeLower, std::vector<GlassPatchDocument>& outDocs,
        uint64_t* generationOut = nullptr);
}
