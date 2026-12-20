#pragma once

// Индекс пользовательских правил классификации (.glasspatch).
// Load() собирает индекс из %LOCALAPPDATA%\GlassPlatform\Patches (fail-open);
// TryClassify — первый матч для нормализованного класса, вызывается из
// WindowClassifier::Classify после hard-block. Load() — синхронный, дёшевый:
// вызывается из Initialize() каждого процесса с WndCompat и из
// WndCompat_ReloadPatches (сигнал 0x800).

#include <optional>
#include <string>

#include <windows.h>

#include "Tracker/WindowClassifier.h"  // ClassifyResult / WindowRole / ControlKind

namespace WndCompat::PatchLibrary
{
    // Полная (пере)загрузка индекса. Любая ошибка → пустой индекс (fail-open):
    // пользовательские правила просто перестают работать, классификация — нет.
    void Load() noexcept;

    // Есть ли после Load() хоть одно правило для текущего процесса.
    // Быстрый пропуск в Classify: один atomic-загруз до каких-либо проверок.
    [[nodiscard]] bool HasRules() noexcept;

    // Первое совпадение правил для нормализованного класса cls
    // (ASCII case-insensitive; порядок: имя файла → индекс правила).
    // nullopt — патч не применяется, вызывающий продолжает штатный пайплайн.
    [[nodiscard]] std::optional<ClassifyResult> TryClassify(HWND hwnd,
                                                            const std::wstring& cls);
}
