#pragma once

#include <windows.h>

#include <functional>
#include <string>

// ─────────────────────────────────────────────────────────────────────────────
//  PickerOverlay — оверлей выбора цели (порт WindowProcessPicker из
//  GlassSettings на C++): почти невидимое fullscreen layered WS_EX_NOACTIVATE
//  окно с курсором IDC_CROSS. ЛКМ выбирает root-окно под курсором (exe + PID),
//  ПКМ/Esc отменяет; исключённые shell-окна и собственный процесс пропускаются
//  без завершения pick.
// ─────────────────────────────────────────────────────────────────────────────
namespace PickerOverlay
{
    using PickedCallback = std::function<void(DWORD pid, std::wstring exePath)>;

    // Запуск pick (оверлей живёт в основном message loop процесса).
    // Возвращает false, если pick уже активен. callback вызывается с GUI-потока
    // при выборе (пустой exe = отмена).
    bool Start(HINSTANCE instance, PickedCallback callback);

    // Отмена активного pick извне (Ctrl+Alt+Esc), если он активен.
    void Cancel();
}
