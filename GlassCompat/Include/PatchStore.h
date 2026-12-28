#pragma once

#include <windows.h>

#include <cstdint>
#include <memory>
#include <string>
#include <vector>

#include <GlassPatch.h>

// Центр патчей (этап 3, D2/D3). Магазина-модуля нет: внутренняя часть
// GlassCompat. Загрузка — один раз на процесс, в DoInitialize, до загрузки
// GlassCore и WndCompat: только чтение индекса хоста в общей памяти и
// копирование своих записей. Файлы Patches процесс не открывает.
namespace GlassCompat::PatchStore
{
    struct Snapshot
    {
        std::vector<GlassShared::GlassPatchDocument> docs; // только для текущего процесса
        bool temp = false;                                 // активен временный патч из %TEMP%
        uint64_t generation = 0;                           // генерация индекса хоста
    };

    // Вызывается в DoInitialize до LoadLibrary(GlassCore). При недоступном
    // или устаревшем индексе — пустой снимок, без локального разбора.
    void LoadForCurrentProcess();

    // Снимок текущего процесса (тот же процесс, та же DLL).
    std::shared_ptr<const Snapshot> GetSnapshot() noexcept;

    // Временный патч из %TEMP% (D3): путь обязан быть в %TEMP%, документ —
    // для текущего процесса. Атомарно подменяет снимок; откат — ClearTemp.
    bool ApplyTemp(const wchar_t* path);

    // Откат к постоянному снимоку из индекса хоста.
    void ClearTemp();

    // Диагностика для студии: есть ли активные документы для процесса.
    bool ProcessMatches() noexcept;
}
