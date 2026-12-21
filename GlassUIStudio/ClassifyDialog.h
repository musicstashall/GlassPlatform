#pragma once

#include <windows.h>

#include <GlassPatch.h>

#include <functional>
#include <string>
#include <vector>

// ─────────────────────────────────────────────────────────────────────────────
//  ClassifyDialog — диалог классификации выбранного элемента: роль, тип,
//  область действия (процесс / все процессы), условия match, авто-пресет
//  хуков или ручной фоновый/текстовый хук с вызывающим модулем.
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

        bool allProcesses = false;
        bool autoHooks = true;

        std::wstring backgroundApi;
        std::wstring backgroundMode;
        std::wstring backgroundCaller;

        std::wstring textApi;
        std::wstring textCaller;

        std::vector<GlassShared::GlassPatchHook> ResolveHooks() const;
    };

    using ApplyCallback = std::function<void(const Fields&)>;

    [[nodiscard]] bool Show(HINSTANCE instance, HWND owner, HWND target,
                            Fields initial, ApplyCallback onApply);
    void Close() noexcept;
    [[nodiscard]] bool IsOpen() const noexcept { return m_hwnd != nullptr; }
    [[nodiscard]] HWND Hwnd() const noexcept { return m_hwnd; }

    void SetTarget(HWND target) noexcept { m_target = target; }
    [[nodiscard]] HWND Target() const noexcept { return m_target; }

private:
    static INT_PTR CALLBACK DlgProc(HWND, UINT, WPARAM, LPARAM);
    INT_PTR HandleMessage(HWND dlg, UINT msg, WPARAM wParam, LPARAM lParam);
    void OnApply(HWND dlg);
    void UpdatePreview(HWND dlg);
    void UpdateAutoEnable(HWND dlg);
    void PopulateBackgroundModes(HWND dlg);

    HWND m_hwnd = nullptr;
    HWND m_owner = nullptr;
    HWND m_target = nullptr;
    ApplyCallback m_onApply;
};
