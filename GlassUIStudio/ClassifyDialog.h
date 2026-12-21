#pragma once

#include <windows.h>

#include <functional>
#include <string>

// ─────────────────────────────────────────────────────────────────────────────
//  ClassifyDialog — modeless-диалог принудительной классификации выбранного
//  элемента: роль, тип, условия (parentClass / styleMask), live-предпросмотр
//  стиля. Apply → OnApply с полями; Esc → закрытие без сохранения.
// ─────────────────────────────────────────────────────────────────────────────
class ClassifyDialog
{
public:
    struct Fields
    {
        std::wstring role;
        std::wstring kind;
        std::wstring parentClass;
        bool hasStyleMask = false;
        UINT styleMask = 0;
    };

    using ApplyCallback = std::function<void(const Fields&)>;

    [[nodiscard]] bool Show(HINSTANCE instance, HWND owner, HWND target,
                            Fields initial, ApplyCallback onApply);
    void Close() noexcept;
    [[nodiscard]] bool IsOpen() const noexcept { return m_hwnd != nullptr; }
    [[nodiscard]] HWND Hwnd() const noexcept { return m_hwnd; }

    // HWND целевого элемента (для обновления при переключении selection).
    void SetTarget(HWND target) noexcept { m_target = target; }

    // HWND целевого элемента на момент диалога.
    [[nodiscard]] HWND Target() const noexcept { return m_target; }

private:
    static INT_PTR CALLBACK DlgProc(HWND, UINT, WPARAM, LPARAM);
    INT_PTR HandleMessage(HWND dlg, UINT msg, WPARAM wParam, LPARAM lParam);
    void OnInit(HWND dlg);
    void OnApply(HWND dlg);
    void UpdatePreview(HWND dlg);

    HWND m_hwnd = nullptr;
    HWND m_owner = nullptr;
    HWND m_target = nullptr;
    ApplyCallback m_onApply;
};
