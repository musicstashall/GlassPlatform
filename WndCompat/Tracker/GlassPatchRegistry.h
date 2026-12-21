#pragma once
#include <windows.h>

#include <string>

#include "WindowClassifier.h"

// Применение включённых *.glasspatch к классификатору WndCompat.
// Источник — %LOCALAPPDATA%\GlassPlatform\Patches\Enabled. Исполнение хуков
// отрисовки относится к GlassCore; здесь используется только classification.
namespace WndCompat::GlassPatchRegistry
{
    void Initialize();
    void Shutdown();
    void ReloadFromDisk();
    void HandleReloadMessage();

    // Возвращает true, если активно rule из включённого патча.
    bool TryClassify(HWND hwnd, const std::wstring& normalizedClass, ClassifyResult& out);
}
