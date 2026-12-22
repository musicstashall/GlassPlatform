#pragma once
#include <windows.h>

// PatchPaintRuntime (этап 4): рантайм патчевых paint-хуков для произвольного
// HWND (не только Root). Root-путь (ApplyPatchHooks в RootWindowHooks) работает
// на attach корневого окна; здесь тот же разрезолв применяется к окнам
// предпросмотра студии (PatchSession) и любым не-корневым окнам:
// PatchHooks::ResolveHooks → RegisterActive (режимы для тел Root_My*) +
// EnableRootHook по caller-модулям через HookDispatcher (IAT только там,
// где патч реально нужен, ref-counted). Непустые hooks в патче = этот рантайм
// поверх назначенного kind (классификация платформы работает независимо).
namespace GlassCore::PatchPaintRuntime
{
    // Применить набор разделанного патча для HWND. Повторный вызов сначала
    // снимает предыдущий набор этого окна. false — применимых hooks нет.
    [[nodiscard]] bool ApplyForHwnd(HWND hwnd) noexcept;

    // Снять набор HWND (сессия закрыта, предпросмотр снят, окно destroyed).
    void ReleaseForHwnd(HWND hwnd) noexcept;

    // Снять все наборы (shutdown платформы: вызывать до PaintDispatcher и
    // DetachAll трассы, без SendMessage — только откат refcount и IAT).
    void ReleaseAll() noexcept;
}
