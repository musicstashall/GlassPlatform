#pragma once

#include "WindowClassifier.h"

#include <windows.h>

// ─────────────────────────────────────────────────────────────────────────────
//  PatchOverlay — оверлей классификатора из файлов патчей GlassUIStudio
//  (%LOCALAPPDATA%\GlassPlatform\Patches\*.glasspatch).
//
//  Патч принудительно классифицирует нестандартные классы окон приложения:
//  WindowClassifier::Classify после safety-проверок consult TryClassify и
//  возвращает role/kind из патча. Файлы читаются один раз при старте
//  WndCompat (до начального скана окон); watcher каталога перечитывает их
//  по WM_GLASS_PATCH_RELOAD и запускает rescan затронутых процессов.
// ─────────────────────────────────────────────────────────────────────────────
namespace WndCompat::PatchOverlay
{
    // Загрузка всех включённых *.glasspatch (до WinEventHook_Initialize).
    void LoadFromDisk() noexcept;

    // Запуск watcher-потока каталога патчей (после создания control window).
    void StartWatcher() noexcept;

    // Остановка watcher и освобождение данных (ExecuteShutdownCore).
    void Shutdown() noexcept;

    // Быстрый оверлей для WindowClassifier::Classify.
    // Вызывается после safety-проверок (hard block, Tray, shell-subtree и т.п.).
    // true → out.role/out.kind заполнены из совпавшей записи патча.
    [[nodiscard]] bool TryClassify(
        HWND hwnd, const std::wstring& normalizedCls, ClassifyResult& out) noexcept;

    // WM_GLASS_PATCH_RELOAD на control window (GUI-поток):
    // перечитать файлы, снять флаг pending, rescan окон затронутых процессов.
    void HandleReloadMessage() noexcept;
}
