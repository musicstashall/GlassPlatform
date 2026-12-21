#include "PickerOverlay.h"

#include <shellapi.h>
#include <wil.h>
#include <cwchar>

#include <array>

#pragma comment(lib, "shell32.lib")

namespace
{
    constexpr wchar_t kClassName[] = L"GlassUIStudio.PickerOverlay";

    struct State
    {
        HWND hwnd = nullptr;
        PickerOverlay::PickedCallback callback;
        bool active = false;
    };

    State g_state;

    // Shell-окна, которые не являются целью анализа (паритет WindowProcessPicker).
    constexpr std::array<const wchar_t*, 4> kExcludedClasses = {
        L"Progman", L"WorkerW", L"Shell_TrayWnd", L"Shell_SecondaryTrayWnd",
    };

    [[nodiscard]] bool IsExcludedClass(const wchar_t* cls) noexcept
    {
        for (const auto* e : kExcludedClasses)
        {
            if (_wcsicmp(cls, e) == 0)
                return true;
        }
        return false;
    }

    [[nodiscard]] std::wstring QueryExePath(DWORD pid)
    {
        wchar_t path[MAX_PATH]{};
        // QueryFullProcessImageName без открытия процесса недоступен —
        // открываем с минимальным доступом (как в WindowProcessPicker).
        wil::unique_handle process(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid));
        if (!process)
            return {};
        DWORD size = MAX_PATH;
        const BOOL ok = QueryFullProcessImageNameW(process.get(), 0, path, &size);
        return ok ? std::wstring(path) : std::wstring{};
    }

    void Complete(std::wstring exePath, DWORD pid)
    {
        auto callback = std::move(g_state.callback);
        g_state.callback = nullptr;
        g_state.active = false;
        if (g_state.hwnd)
        {
            ShowWindow(g_state.hwnd, SW_HIDE);
        }
        if (callback)
            callback(pid, std::move(exePath));
    }

    LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam)
    {
        switch (msg)
        {
        case WM_LBUTTONDOWN:
        {
            // Скрыть оверлей → WindowFromPoint видит реальное окно.
            ShowWindow(hwnd, SW_HIDE);

            POINT pt{};
            if (!GetCursorPos(&pt))
            {
                ShowWindow(hwnd, SW_SHOWNA);
                return 0;
            }
            HWND hit = WindowFromPoint(pt);
            if (!hit)
            {
                ShowWindow(hwnd, SW_SHOWNA);
                return 0;
            }
            HWND root = GetAncestor(hit, GA_ROOT);
            if (!root)
                root = hit;

            DWORD pid = 0;
            GetWindowThreadProcessId(root, &pid);
            wchar_t cls[128]{};
            GetClassNameW(root, cls, 128);

            const DWORD selfPid = GetCurrentProcessId();
            if (pid == 0 || pid == selfPid || IsExcludedClass(cls))
            {
                ShowWindow(hwnd, SW_SHOWNA);
                return 0;
            }

            std::wstring exe = QueryExePath(pid);
            if (exe.empty())
            {
                ShowWindow(hwnd, SW_SHOWNA);
                return 0;
            }
            Complete(std::move(exe), pid);
            return 0;
        }
        case WM_RBUTTONDOWN:
            Complete(L"", 0);
            return 0;
        case WM_KEYDOWN:
            if (wParam == VK_ESCAPE)
            {
                Complete(L"", 0);
                return 0;
            }
            break;
        case WM_CLOSE:
            Complete(L"", 0);
            return 0;
        default:
            break;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }
}

namespace PickerOverlay
{
    bool Start(HINSTANCE instance, PickedCallback callback)
    {
        if (g_state.active)
            return false;
        g_state.active = true;
        g_state.callback = std::move(callback);

        if (!g_state.hwnd)
        {
            WNDCLASSEXW wc{};
            wc.cbSize = sizeof(wc);
            wc.lpfnWndProc = &WndProc;
            wc.hInstance = instance;
            wc.hCursor = LoadCursorW(nullptr, IDC_CROSS);
            wc.hbrBackground = nullptr;
            wc.lpszClassName = kClassName;
            if (!RegisterClassExW(&wc) && GetLastError() != ERROR_CLASS_ALREADY_EXISTS)
            {
                g_state.active = false;
                g_state.callback = nullptr;
                return false;
            }

            g_state.hwnd = CreateWindowExW(
                WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED,
                kClassName, L"", WS_POPUP,
                0, 0, 0, 0, nullptr, nullptr, instance, nullptr);
            if (!g_state.hwnd)
            {
                g_state.active = false;
                g_state.callback = nullptr;
                return false;
            }
        }

        // Весь виртуальный экран; почти невидимый (alpha = 1), но hit-testable.
        const int x = GetSystemMetrics(SM_XVIRTUALSCREEN);
        const int y = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int cx = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int cy = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (cx <= 0 || cy <= 0)
        {
            cx = GetSystemMetrics(SM_CXSCREEN);
            cy = GetSystemMetrics(SM_CYSCREEN);
        }

        SetWindowLongPtrW(
            g_state.hwnd, GWL_EXSTYLE,
            GetWindowLongPtrW(g_state.hwnd, GWL_EXSTYLE) | WS_EX_LAYERED);
        SetLayeredWindowAttributes(g_state.hwnd, 0, 1, LWA_ALPHA);
        SetWindowPos(
            g_state.hwnd, HWND_TOPMOST, x, y, cx, cy,
            SWP_NOACTIVATE | SWP_SHOWWINDOW);
        SetForegroundWindow(g_state.hwnd);
        SetFocus(g_state.hwnd);
        return true;
    }

    void Cancel()
    {
        if (g_state.active)
            Complete(L"", 0);
    }
}
