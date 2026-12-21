#include <windows.h>
#include <commctrl.h>
#include <shellapi.h>

#include <GlassPatch.h>

#include "MainWindow.h"

#include <cstdio>
#include <string>

#pragma comment(lib, "comctl32.lib")
#pragma comment(lib, "shell32.lib")

// ─────────────────────────────────────────────────────────────────────────────
//  Glass UI Studio — standalone-конструктор патчей для стекла.
//  Точка входа: --validate <file> проверяет *.glasspatch без запуска UI
//  (используется контрактными тестами); иначе запускается главное окно.
// ─────────────────────────────────────────────────────────────────────────────

namespace
{
    int RunValidate(const wchar_t* path)
    {
        GlassShared::GlassPatchDocument doc;
        std::wstring error;
        bool ok = GlassShared::LoadGlassPatchFile(path, doc, &error);
        if (ok)
        {
            const std::string serialized = GlassShared::SerializeGlassPatchJson(doc);
            GlassShared::GlassPatchDocument roundTrip;
            ok = GlassShared::ParseGlassPatchJson(serialized, roundTrip, &error);
            if (!ok)
                error = L"round-trip failed: " + error;
        }
        if (!ok && AttachConsole(ATTACH_PARENT_PROCESS))
        {
            std::fwprintf(stderr, L"GlassPatch validation failed: %s\n",
                          error.empty() ? L"invalid patch" : error.c_str());
            FreeConsole();
        }
        return ok ? 0 : 2;
    }
}

int APIENTRY wWinMain(HINSTANCE instance, HINSTANCE, LPWSTR, int showCmd)
{
    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (argv)
    {
        if (argc >= 3 && _wcsicmp(argv[1], L"--validate") == 0)
        {
            const int result = RunValidate(argv[2]);
            LocalFree(argv);
            return result;
        }
        LocalFree(argv);
    }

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
