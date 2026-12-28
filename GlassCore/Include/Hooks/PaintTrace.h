#pragma once
#include <windows.h>

// PaintTrace (этап 2): Detours-хуки отрисовки, существующие только пока открыта
// PatchSession студии. Запись — в кольцо секции Local\GlassPlatform.PatchSession.
// <pid> (GlassShared::GlassPatchSession): фильтр по targetHwnd и потоку окна,
// собственный учёт HDC (BeginPaint/GetDC → стек текущего потока), фиксированный
// буфер без аллокаций в хуке, антирекурсия. Хуки цепочкой поверх Root-хуков:
// детур вызывает исходную функцию (предыдущий детур или API), поэтому
// поведение приложения при выключенной трассе не меняется.
namespace GlassCore::PaintTrace
{
    // Открыть представление PatchSession своего процесса и один раз установить
    // Detours-хуки. Вызывается новым экспортом GlassPaintTraceEnsureSession из
    // WndCompat при команде студии StartTrace. Без секции хуков нет.
    [[nodiscard]] bool EnsureSession() noexcept;

    // Снять все Detours-хуки трассы (закрытие сессии перед detach платформы).
    void DetachAll() noexcept;

    // Идёт ли запись в кольцо прямо сейчас (traceEnabled && секция открыта).
    [[nodiscard]] bool IsRecording() noexcept;

    // Detours-хуки трассы ещё установлены или detach ещё не завершён.
    // Используется перед выгрузкой общего образа GlassCore.
    [[nodiscard]] bool IsActive() noexcept;

    // HWND цели сессии (nullptr — сессии нет). Лениво открывает представление.
    [[nodiscard]] HWND SessionTargetHwnd() noexcept;

    // Текущий JSON предпросмотра из секции (пусто — сессии/preview нет).
    // Указатель годен, пока сессия открыта; PatchHooks копирует его в свой кэш.
    [[nodiscard]] const char* SessionJsonUtf8(DWORD& outBytes) noexcept;
}
