#include <windows.h>
#include <commctrl.h>

#include "MainWindow.h"

#pragma comment(lib, "comctl32.lib")

// ─────────────────────────────────────────────────────────────────────────────
//  Glass UI Studio — standalone-конструктор патчей для стекла (см.
//  docs/glass-ui-studio.md). Точка входа: инициализация общих контролов
//  (v6 из манифеста) и запуск главного окна.
// ─────────────────────────────────────────────────────────────────────────────

int APIENTRY wWinMain(HINSTANCE instance, HINSTANCE, LPWSTR, int showCmd)
{
    INITCOMMONCONTROLSEX icc{ sizeof(icc), ICC_LISTVIEW_CLASSES | ICC_TREEVIEW_CLASSES };
    InitCommonControlsEx(&icc);

    MainWindow window;
    if (!window.Create(instance, showCmd))
    {
        MessageBoxW(nullptr, L"Failed to create main window.", L"Glass UI Studio",
                    MB_ICONERROR);
        return 1;
    }
    return window.Run();
}
