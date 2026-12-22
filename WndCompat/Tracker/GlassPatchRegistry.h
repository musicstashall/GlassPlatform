#pragma once
#include <windows.h>

#include <string>

#include <GlassProcessState.h>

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
    // При temp-предпросмотре out.fromPreviewPatch = true.
    bool TryClassify(HWND hwnd, const std::wstring& normalizedClass, ClassifyResult& out);

    // Победившее правило для HWND — именно temp-предпросмотр (не ничья, не постоянный патч).
    // Используется хостами с собственным mode-гейтом (ReBar/CoolBar): превью в PopupOnly.
    [[nodiscard]] bool IsTempPreviewFor(HWND hwnd) noexcept;

    // Заполняет out-поля запроса состояния процесса для студии («почему не действует»).
    // Вызывать на потоке-владельце control-окна (обработчик WM_COPYDATA).
    void FillProcessState(GlassShared::GlassProcessStateQuery& query) noexcept;
}
