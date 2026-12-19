#include "pch.h"
#include "MainWindow.h"

int APIENTRY wWinMain(HINSTANCE /*hInstance*/, HINSTANCE /*hPrevInstance*/, LPWSTR /*lpCmdLine*/, int nCmdShow)
{
    const HRESULT hrCom = ::CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE);
    auto uninitCom = wil::scope_exit([&] {
        if (SUCCEEDED(hrCom))
            ::CoUninitialize();
    });

    INITCOMMONCONTROLSEX icc{};
    icc.dwSize = sizeof(icc);
    icc.dwICC = ICC_WIN95_CLASSES
        | ICC_BAR_CLASSES
        | ICC_COOL_CLASSES
        | ICC_DATE_CLASSES
        | ICC_LINK_CLASS
        | ICC_STANDARD_CLASSES
        | ICC_USEREX_CLASSES
        | ICC_INTERNET_CLASSES
        | ICC_HOTKEY_CLASS
        | ICC_ANIMATE_CLASS
        | ICC_PAGESCROLLER_CLASS
        | ICC_NATIVEFNTCTL_CLASS;
    ::InitCommonControlsEx(&icc);

    // Загружаем RichEdit DLL, чтобы суперклассы ATL:RichEdit20W и ATL:RICHEDIT50W
    // нашли базовые классы при создании контролов.
    wil::unique_hmodule rich20{ ::LoadLibraryW(L"riched20.dll") };
    wil::unique_hmodule rich50{ ::LoadLibraryW(L"msftedit.dll") };

    CAtlMainWindow mainWindow;
    RECT rcInit{ 80, 60, 1200, 800 };
    if (!mainWindow.Create(nullptr, rcInit, L"ATL Controls Gallery (GlassPlatform Test)"))
    {
        ::MessageBoxW(nullptr, L"Failed to create main AtlGallery window.", L"AtlGallery", MB_OK | MB_ICONERROR);
        return 1;
    }

    mainWindow.ShowWindow(nCmdShow);
    mainWindow.UpdateWindow();

    MSG msg{};
    while (::GetMessageW(&msg, nullptr, 0, 0) > 0)
    {
        if (msg.message == WM_KEYDOWN && msg.wParam == VK_F5)
        {
            mainWindow.RefreshInspector();
            continue;
        }
        ::TranslateMessage(&msg);
        ::DispatchMessageW(&msg);
    }

    return static_cast<int>(msg.wParam);
}
