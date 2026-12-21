#include "PickerOverlay.h"

#include "CrosshairHandle.h"   // StudioMsg::WM_STUDIO_STATUS
#include "MouseIntercept.h"

#include <wil.h>

#include <algorithm>
#include <array>
#include <utility>

namespace
{
    constexpr wchar_t kClassName[] = L"GlassUIStudio.PickWidget";
    constexpr int kWidth = 96;
    constexpr int kHeight = 64;
    constexpr int kGripHeight = 20;   // верхняя полоса перетаскивания

    struct State
    {
        HWND hwnd = nullptr;
        HWND notify = nullptr;
        PickerOverlay::PickedCallback callback;
        HINSTANCE instance = nullptr;
        bool active = false;
        bool dragging = false;
        POINT dragOffset{ 0, 0 };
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
        wil::unique_handle process(
            OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid));
        if (!process)
            return {};
        DWORD size = MAX_PATH;
        const BOOL ok = QueryFullProcessImageNameW(process.get(), 0, path, &size);
        return ok ? std::wstring(path) : std::wstring{};
    }

    void Notify(const wchar_t* text)
    {
        if (g_state.notify && IsWindow(g_state.notify))
        {
            // Синхронно: строка-литерал живёт дольше доставки.
            SendMessageW(g_state.notify, StudioMsg::WM_STUDIO_STATUS, 0,
                         reinterpret_cast<LPARAM>(text));
        }
    }

    void Cleanup()
    {
        if (g_state.hwnd)
        {
            MouseIntercept::SetHandler(g_state.hwnd, nullptr);
            ShowWindow(g_state.hwnd, SW_HIDE);
        }
        g_state.active = false;
        g_state.dragging = false;
    }

    void Complete(std::wstring exePath, DWORD pid)
    {
        auto callback = std::move(g_state.callback);
        g_state.callback = nullptr;
        Cleanup();
        if (callback)
            callback(pid, std::move(exePath));
    }

    void CancelImpl()
    {
        if (!g_state.active)
            return;
        Complete(L"", 0);
    }

    // Захват: скрыть виджет → WindowFromPoint видит реальное окно.
    void CaptureAt(POINT pt)
    {
        ShowWindow(g_state.hwnd, SW_HIDE);

        HWND hit = WindowFromPoint(pt);
        HWND root = hit ? GetAncestor(hit, GA_ROOT) : nullptr;
        if (!root)
            root = hit;

        DWORD pid = 0;
        if (root)
            GetWindowThreadProcessId(root, &pid);

        wchar_t cls[128]{};
        if (root)
            GetClassNameW(root, cls, 128);

        const DWORD selfPid = GetCurrentProcessId();
        std::wstring exe;
        if (root && pid != 0 && pid != selfPid && !IsExcludedClass(cls))
            exe = QueryExePath(pid);

        if (exe.empty())
        {
            // Не цель — вернуть виджет и остаться во взведённом состоянии.
            SetWindowPos(
                g_state.hwnd, HWND_TOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            Notify(L"Pick: not a valid target (own/shell window) — try again.");
            return;
        }
        Complete(std::move(exe), pid);
    }

    void MoveWidgetTo(POINT pt)
    {
        // Полностью внутри виртуального экрана.
        const int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        const int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        const int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        const int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        int x = pt.x;
        int y = pt.y;
        if (vw > 0)
        {
            x = (std::max)(vx, (std::min)(x, vx + vw - kWidth));
            y = (std::max)(vy, (std::min)(y, vy + vh - kHeight));
        }
        SetWindowPos(
            g_state.hwnd, HWND_TOPMOST, x, y, 0, 0,
            SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOZORDER);
    }

    // ── Обработчик WH_MOUSE_LL: поглощаем клики только по виджету ───────────
    bool HandleIntercept(UINT msg, POINT pt)
    {
        if (!g_state.active || !g_state.hwnd || !IsWindow(g_state.hwnd))
            return false;

        RECT wr{};
        GetWindowRect(g_state.hwnd, &wr);
        const bool inWidget = PtInRect(&wr, pt);
        const bool inGrip =
            inWidget && pt.y < wr.top + kGripHeight;
        const bool inAim = inWidget && !inGrip;

        switch (msg)
        {
        case WM_LBUTTONDOWN:
            if (inGrip)
            {
                g_state.dragging = true;
                g_state.dragOffset.x = pt.x - wr.left;
                g_state.dragOffset.y = pt.y - wr.top;
                return true;
            }
            if (inAim)
            {
                CaptureAt(pt);
                return true;
            }
            return false; // мимо виджета — клик проходит как обычно

        case WM_MOUSEMOVE:
            if (!g_state.dragging)
                return false;
            MoveWidgetTo(POINT{ pt.x - g_state.dragOffset.x,
                                pt.y - g_state.dragOffset.y });
            return true;

        case WM_LBUTTONUP:
            if (g_state.dragging)
            {
                g_state.dragging = false;
                return true;
            }
            return false;

        case WM_RBUTTONDOWN:
            if (inWidget)
            {
                CancelImpl();
                return true;
            }
            return false;

        default:
            return false;
        }
    }

    void Paint(HWND hwnd)
    {
        PAINTSTRUCT ps{};
        HDC dc = BeginPaint(hwnd, &ps);
        RECT rc{};
        GetClientRect(hwnd, &rc);

        // Фон виджета.
        HBRUSH bg = CreateSolidBrush(RGB(30, 30, 34));
        FillRect(dc, &rc, bg);
        DeleteObject(bg);

        // Гриппер: три короткие горизонтальные полосы.
        HPEN pen = CreatePen(PS_SOLID, 2, RGB(140, 140, 150));
        HGDIOBJ oldPen = SelectObject(dc, pen);
        const int cx = (rc.right - rc.left) / 2;
        for (int i = 0; i < 3; ++i)
        {
            const int y = 5 + i * 4;
            MoveToEx(dc, cx - 12, y, nullptr);
            LineTo(dc, cx + 12, y);
        }
        // Разделительная линия под гриппером.
        SelectObject(dc, GetStockObject(HOLLOW_BRUSH));
        MoveToEx(dc, 0, kGripHeight, nullptr);
        LineTo(dc, rc.right, kGripHeight);

        // Прицел: круг + перекрестие в нижней зоне.
        const int ax = cx;
        const int ay = kGripHeight + (rc.bottom - kGripHeight) / 2;
        const int r = 12;
        HPEN cross = CreatePen(PS_SOLID, 2, RGB(255, 176, 0));
        SelectObject(dc, cross);
        HGDIOBJ oldBrush = SelectObject(dc, GetStockObject(HOLLOW_BRUSH));
        Ellipse(dc, ax - r, ay - r, ax + r, ay + r);
        MoveToEx(dc, ax - r - 5, ay, nullptr);
        LineTo(dc, ax + r + 5, ay);
        MoveToEx(dc, ax, ay - r - 5, nullptr);
        LineTo(dc, ax, ay + r + 5);

        SelectObject(dc, oldBrush);
        SelectObject(dc, oldPen);
        DeleteObject(cross);
        DeleteObject(pen);
        EndPaint(hwnd, &ps);
    }

    LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam)
    {
        switch (msg)
        {
        case WM_PAINT:
            Paint(hwnd);
            return 0;
        case WM_ERASEBKGND:
            return 1;
        case WM_SETCURSOR:
            SetCursor(LoadCursorW(nullptr, IDC_CROSS));
            return TRUE;
        case WM_CLOSE:
            CancelImpl();
            return 0;
        case WM_DESTROY:
            MouseIntercept::SetHandler(hwnd, nullptr);
            g_state.hwnd = nullptr;
            return 0;
        default:
            break;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }
}

namespace PickerOverlay
{
    bool Start(HINSTANCE instance, HWND notify, PickedCallback callback)
    {
        if (g_state.active)
            return false;

        g_state.instance = instance;
        g_state.notify = notify;
        g_state.callback = std::move(callback);
        g_state.active = true;
        g_state.dragging = false;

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
                WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                kClassName, L"", WS_POPUP,
                0, 0, kWidth, kHeight, nullptr, nullptr, instance, nullptr);
            if (!g_state.hwnd)
            {
                g_state.active = false;
                g_state.callback = nullptr;
                return false;
            }
        }

        // Появиться у курсора — там, куда пользователь целится.
        POINT cursor{};
        GetCursorPos(&cursor);
        MoveWidgetTo(POINT{ cursor.x + 24, cursor.y + 24 });

        // NOACTIVATE: показ без активации — фокус (и открытое меню) не трогаем.
        SetWindowPos(
            g_state.hwnd, HWND_TOPMOST, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);

        MouseIntercept::SetHandler(g_state.hwnd, &HandleIntercept);
        Notify(L"Pick widget: drag the grip to aim, click the crosshair to capture, RMB/Esc to cancel.");
        return true;
    }

    void Cancel()
    {
        CancelImpl();
    }
}
