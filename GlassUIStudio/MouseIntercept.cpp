#include "MouseIntercept.h"

#include <map>
#include <utility>

namespace
{
    HHOOK g_hook = nullptr;
    std::map<HWND, MouseIntercept::Handler> g_handlers;

    LRESULT CALLBACK LowLevelProc(int code, WPARAM wParam, LPARAM lParam)
    {
        if (code == HC_ACTION)
        {
            const auto* info = reinterpret_cast<const MSLLHOOKSTRUCT*>(lParam);
            const UINT msg = static_cast<UINT>(wParam);

            // Копия: обработчик может регистрировать/снимать себя во время
            // рассылки (например, завершить pick и снять хук).
            auto snapshot = g_handlers;
            for (auto& entry : snapshot)
            {
                if (entry.second && entry.second(msg, info->pt))
                    return 1; // поглощено — дальше не передаём
            }
        }
        return CallNextHookEx(g_hook, code, wParam, lParam);
    }
}

namespace MouseIntercept
{
    void SetHandler(HWND widget, Handler handler)
    {
        if (!widget)
            return;

        if (handler)
        {
            g_handlers[widget] = std::move(handler);
            if (!g_hook)
            {
                g_hook = SetWindowsHookExW(
                    WH_MOUSE_LL, &LowLevelProc, GetModuleHandleW(nullptr), 0);
                if (!g_hook)
                    g_handlers.erase(widget);
            }
            return;
        }

        g_handlers.erase(widget);
        if (g_handlers.empty() && g_hook)
        {
            UnhookWindowsHookEx(g_hook);
            g_hook = nullptr;
        }
    }
}
