#pragma once

#include "GlassInstallWatch.h"
#include <windows.h>
#include <string>
#include <vector>

namespace GlassInstallUnlock {

using ModuleHolder = GlassInstallWatch::ModuleHolder;

std::vector<ModuleHolder> CollectHolders(
    const std::wstring& x64Dir,
    const std::wstring& x86Dir,
    bool scanNativeX64,
    bool& nativeScanFailed,
    const std::atomic_bool* cancelRequested = nullptr) noexcept;

std::wstring FormatHolders(const std::vector<ModuleHolder>& holders);
bool TargetIsWow64(DWORD pid) noexcept;

bool ForceUnloadHolder(
    const ModuleHolder& holder,
    const std::wstring& x64Dir,
    const std::wstring& x86Dir) noexcept;

/// Этап 2 по одному держателю: штатная остановка (WM_CLOSE + ожидание, при
/// зависании — TerminateProcess). explorer.exe не завершается: мягкий запрос
/// выгрузки и закрытие окон проводника. Реализация — общая с GlassSettings
/// (Shared::GlassModuleRelease через Native-экспорт
/// GlassSettings_ReleaseHolderStage), не дублируется в Setup.
bool UnlockProcess(DWORD, const wchar_t*, const std::atomic_bool* = nullptr) noexcept;

/// Этап 2 по списку: по каждому держателю UnlockProcess, затем следующий.
/// true — хотя бы для одного держателя действие выполнено.
bool UnlockProcesses(
    const std::vector<ModuleHolder>& holders,
    const std::atomic_bool* cancelRequested = nullptr) noexcept;

/// Этап 1: принудительная выгрузка по списку. Возвращает число держателей,
/// у которых выгрузка отчиталась успехом (0 — ни одного).
unsigned ForceUnloadHolders(
    const std::vector<ModuleHolder>& holders,
    const std::wstring& x64Dir,
    const std::wstring& x86Dir,
    const std::atomic_bool* cancelRequested = nullptr) noexcept;

} // namespace GlassInstallUnlock
