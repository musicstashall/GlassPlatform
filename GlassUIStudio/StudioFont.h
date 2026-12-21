#pragma once

#include <windows.h>

// ─────────────────────────────────────────────────────────────────────────────
//  StudioFont — системный шрифт сообщений (Segoe UI) для всех контролов
//  GlassUIStudio. Кнопки/статики/редакты, созданные вручную через
//  CreateWindow, без WM_SETFONT рисуются системным шрифтом «по умолчанию»
//  и выглядят (или не читаются) неправильно — рассылаем шрифт по детям окна.
// ─────────────────────────────────────────────────────────────────────────────
namespace StudioFont
{
    // Шрифт живёт весь срок процесса (один инстанс, освобождение не требуется).
    [[nodiscard]] inline HFONT Get()
    {
        static HFONT font = []() -> HFONT {
            NONCLIENTMETRICSW ncm{};
            ncm.cbSize = sizeof(ncm);
            if (SystemParametersInfoW(
                    SPI_GETNONCLIENTMETRICS, sizeof(ncm), &ncm, 0))
            {
                return CreateFontIndirectW(&ncm.lfMessageFont);
            }
            return static_cast<HFONT>(GetStockObject(DEFAULT_GUI_FONT));
        }();
        return font;
    }

    // WM_SETFONT всем дочерним окнам (кнопки, статики, редакты, tree, list).
    inline void Apply(HWND parent)
    {
        if (!parent)
            return;
        const HFONT font = Get();
        EnumChildWindows(
            parent,
            [](HWND child, LPARAM lParam) -> BOOL {
                SendMessageW(
                    child, WM_SETFONT, static_cast<WPARAM>(lParam), TRUE);
                return TRUE;
            },
            reinterpret_cast<LPARAM>(font));
    }
}
