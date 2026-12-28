#pragma once
#include <Windows.h>

extern "C" {

// Подготовка TAP-пути; после интереса трея (TrackBar/DesktopWindowContentBridge) — IXDE через ModuleHandler+поток.
[[nodiscard]] HRESULT TaskbarCompat_PrepareXamlDiagnostics() noexcept;

// Дополнительный триггер: msctls_trackbar32 под Shell_*TrayWnd (полный режим в WinEvent).
// FALSE: отклонено (TAP не готов / shutdown) — WndCompat не помечает мост «доставленным».
__declspec(dllexport) BOOL WINAPI TaskbarCompat_NotifyTrayTrackBarHwnd(HWND hwnd) noexcept;

__declspec(dllexport) BOOL WINAPI TaskbarCompat_NotifyContentBridgeWindow(HWND hwnd) noexcept;

// Пара ContentBridge_Destroy / TrackBar_Detach к BumpSurfaceInterest().
__declspec(dllexport) void WINAPI TaskbarCompat_ReleaseTrayIxdeSurfaceInterest() noexcept;

// Сбросить IXDE kick и поставить retry timer для пути, который ещё можно безопасно повторить.
__declspec(dllexport) void WINAPI TaskbarCompat_ResetIxdeSchedulingAfterFailure() noexcept;

// Повтор IXDE/TAP после неудачного AdviseVisualTreeChange (таймер marshal-окна TaskbarTapSite).
__declspec(dllexport) void WINAPI TaskbarCompat_ScheduleIxdeRetry() noexcept;

// Свежий IXDE-бёрст после полного сброса TAP-сессии (session escape): сбрасывает
// g_ixdeSucceeded и будит ожидающий IXDE STA-поток сменой поколения — поток завершает
// ожидание/CoUninitialize и хвостовая логика ставит новый поток со свежим
// InitializeXamlDiagnosticsEx (новый watcher + новый Advise через SetSite).
void TaskbarCompat_RequestFreshIxdeBurst() noexcept;

// Readiness gate шага 5: успешный IXDE либо текущий бёрст на ЭТОМ потоке
// (синхронный SetSite внутри InitializeXamlDiagnosticsEx — ждать себя нельзя).
[[nodiscard]] bool TaskbarCompat_IsIxdeSucceeded() noexcept;
[[nodiscard]] bool TaskbarCompat_IsIxdeCallActiveOnThisThread() noexcept;
// True while the IXDE install/STA thread is alive (bit 33 of
// TaskbarCompat_DebugComState: module code still executing).
[[nodiscard]] bool TaskbarCompat_IsIxdeInstallThreadActive() noexcept;

void TaskbarCompat_StopXamlDiagnostics() noexcept;

}
