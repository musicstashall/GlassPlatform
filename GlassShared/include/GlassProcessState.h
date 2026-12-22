#pragma once
#include <windows.h>

// Запрос состояния процесса для GlassUIStudio («почему не действует»).
// Канал: WM_COPYDATA на скрытое control-окно WndCompat в целевом процессе
// (класс окна "WndCompat.ControlWindow"), ответ — обратным WM_COPYDATA
// на reply-окно студии. Раскладка структуры фиксирована и одинакова в C++
// и C# (GlassUIStudio/Services/ProcessStateQuery.cs); совпадение полей
// проверяется в GlassSetup/tests/glass_patch_contract.py. Все поля —
// DWORD/UINT64/wchar_t-массивы: размеры не зависят от разрядности процесса.
namespace GlassShared
{
    inline constexpr UINT_PTR kGlassCopyDataProcessState = 0x47505331; // 'GPS1'
    inline constexpr DWORD kGlassProcessStateVersion = 1;

    enum GlassProcessStateFlags : DWORD
    {
        GlassProcessStateAttached      = 0x00000001, // control-окно ответило
        GlassProcessStateInBlockList   = 0x00000002, // exe во встроенном/реестровом BlockList
        GlassProcessStateClassHardBlocked = 0x00000004, // класс окна в жёстком блок-листе классификатора
        GlassProcessStateRuleConflict  = 0x00000008, // ничья правил патчей на выбранном HWND
        GlassProcessStateTargetElevated = 0x00000010, // целевой процесс повышен (свой токен)
        GlassProcessStateFromPreviewPatch = 0x00000020, // выбранное окно классифицирует temp-предпросмотр
    };

    struct GlassProcessStateQuery
    {
        DWORD version = kGlassProcessStateVersion; // in
        DWORD pid = 0;                             // in: должен совпасть с процессом-владельцем
        UINT64 hwnd = 0;                           // in: выбранное окно студии (0 — только процесс)
        DWORD reserved = 0;                        // in: резерв
        wchar_t className[256] = {};               // in: класс выбранного окна (для диагностики)
        DWORD mode = 0;                            // out: InjectionMode (0 Forbidden, 1 PopupOnly, 2 Full)
        DWORD attachListMode = 0xFFFFFFFFu;        // out: значение AttachList для exe; 0xFFFFFFFF — записи нет
        DWORD flags = 0;                           // out: GlassProcessStateFlags
        DWORD reserved2 = 0;                       // out: резерв
        wchar_t conflictPatchId[64] = {};          // out: id патча из конфликтующей пары правил (пусто — нет)
        wchar_t conflictClass[128] = {};           // out: класс конфликтующего правила
    };
}
