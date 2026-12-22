#pragma once
#include "WndPch.h"
#include "WindowClassifier.h"
#include <GlassControlKind.h>

namespace WndCompat
{
    // Переклассификация уже подключённого контрола на потоке-владельце:
    // отцепляем прежний kind по маркеру GlassControlKind и повторяем synthetic create.
    [[nodiscard]] bool DetachRecordedKind(HWND hWnd, GlassShared::GlassControlKind kind) noexcept;
    [[nodiscard]] bool MarkerMatchesKind(GlassShared::GlassControlKind marker, ControlKind kind) noexcept;
    void HandleOwnerThreadReattach(HWND hWnd) noexcept;
}
