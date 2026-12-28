#pragma once
#include <windows.h>

#include <string>

#include <GlassProcessState.h>

#include "WindowClassifier.h"

// Применение включённых *.glasspatch к классификатору WndCompat.
// Источник (этап 3) — индекс хоста в общей памяти, скопированный
// GlassCompat::PatchStore в DoInitialize; файлы процесс не читает.
// Исполнение хуков отрисовки относится к GlassCore; здесь используется
// только classification.
namespace WndCompat::GlassPatchRegistry
{
    void Initialize();
    void Shutdown();

    // PatchSession (этап 2): команда студии из секции процесса (control-поток).
    void HandleSessionMessage();

    // Проверка heartbeat PatchSession (таймер control-окна): студия молчит
    // дольше 3 с при активном preview/трассе — автооткат на обычную классификацию.
    void ProcessSessionHeartbeat();

    // Исход переподключения превью (поток-владелец, после ForceReattach):
    // фактический терминальный статус в секцию + paint-runtime при подключении.
    // reattachResult — ControlReattach::ReattachResult как int.
    void ReportPreviewOutcome(HWND hwnd, int reattachResult) noexcept;

    // Paint-runtime патчевых IAT-хуков GlassCore поверх назначенного kind:
    // вызывается после *_Attach контрола и перед detach (этап 3). Без вызовов
    // слоты сохранённого патча для обычных контролов не включались никогда.
    bool ApplyPaintRuntime(HWND hwnd);
    void ReleasePaintRuntime(HWND hwnd);

    // Представление PatchSession для GlassCore PaintTrace (nullptr — сессии нет).
    [[nodiscard]] void* EnsureSessionView() noexcept;

    // JSON временного preview для HWND (temp-правило для GlassCore PatchHooks).
    bool TryGetPreviewJsonFor(HWND hwnd, std::string& outJson) noexcept;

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
