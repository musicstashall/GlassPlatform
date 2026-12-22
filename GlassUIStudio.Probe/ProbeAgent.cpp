#include <windows.h>
#include <uxtheme.h>
#include <detours.h>
#include <tlhelp32.h>

#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <mutex>
#include <string>
#include <vector>

namespace
{
    struct Event
    {
        std::wstring api;
        std::wstring caller;
        unsigned count = 0;
        std::wstring sample;
    };

    struct TlsFrame
    {
        HWND hwnd = nullptr;
        HDC hdc = nullptr;
    };

    // Типы оригиналов — только decltype(&::Api). Ручные сигнатуры uxtheme
    // дважды расходились с настоящими прототипами (DrawThemeTextEx: 9
    // параметров, HTHEME первым, DWORD flags перед rect) и роняли целевые
    // процессы. Шаблонный AttachOne требует совпадения типа детура с
    // decltype-оригиналом на этапе компиляции.
    using BeginPaintFn = decltype(&::BeginPaint);
    using EndPaintFn = decltype(&::EndPaint);
    using GetDCFn = decltype(&::GetDC);
    using ReleaseDCFn = decltype(&::ReleaseDC);
    using ExtTextOutWFn = decltype(&::ExtTextOutW);
    using DrawTextWFn = decltype(&::DrawTextW);
    using DrawTextExWFn = decltype(&::DrawTextExW);
    using TextOutWFn = decltype(&::TextOutW);
    using FillRectFn = decltype(&::FillRect);
    using PatBltFn = decltype(&::PatBlt);
    using DrawThemeBackgroundFn = decltype(&::DrawThemeBackground);
    using DrawThemeTextExFn = decltype(&::DrawThemeTextEx);
    using SetBkColorFn = decltype(&::SetBkColor);
    using GetSysColorBrushFn = decltype(&::GetSysColorBrush);
    using CreateSolidBrushFn = decltype(&::CreateSolidBrush);

    BeginPaintFn g_beginPaint = nullptr;
    EndPaintFn g_endPaint = nullptr;
    GetDCFn g_getDC = nullptr;
    ReleaseDCFn g_releaseDC = nullptr;
    ExtTextOutWFn g_extTextOutW = nullptr;
    DrawTextWFn g_drawTextW = nullptr;
    DrawTextExWFn g_drawTextExW = nullptr;
    TextOutWFn g_textOutW = nullptr;
    FillRectFn g_fillRect = nullptr;
    PatBltFn g_patBlt = nullptr;
    DrawThemeBackgroundFn g_drawThemeBackground = nullptr;
    DrawThemeTextExFn g_drawThemeTextEx = nullptr;
    SetBkColorFn g_setBkColor = nullptr;
    GetSysColorBrushFn g_getSysColorBrush = nullptr;
    CreateSolidBrushFn g_createSolidBrush = nullptr;

    thread_local TlsFrame t_stack[32];
    thread_local int t_depth = 0;

    std::mutex g_mutex;
    std::map<std::pair<std::wstring, std::wstring>, Event> g_events;
    volatile LONG g_traceActive = 0;
    HWND g_target = nullptr;
    bool g_hooksInstalled = false;

    // Число активных вызовов хуков: ShutdownAgent ждёт нуля перед
    // FreeLibraryAndExitThread, чтобы код детуров не выгрузился под ногами
    // исполняющегося потока (этап 4).
    volatile LONG g_inHook = 0;
    HMODULE g_module = nullptr;
    // Detours 4.0.1 НЕ дублирует HANDLE в DetourUpdateThread: хранит значение
    // как есть, а Commit делает ResumeThread по нему. Закрытие хэндла между
    // Update и Commit => ResumeThread бьёт в мёртвый хэндл (ошибка молча
    // игнорируется), потоки цели остаются подвешенными НАВСЕГДА (лог 87180:
    // bodies=0, CPU 0%). Хэндлы живут в этом массиве до конца транзакции.
    HANDLE g_updThreadHandles[512]{};
    DWORD g_updThreadCount = 0;

    void CloseUpdatedThreadHandles() noexcept
    {
        for (DWORD i = 0; i < g_updThreadCount; ++i)
            CloseHandle(g_updThreadHandles[i]);
        g_updThreadCount = 0;
    }
    // Диагностика пустой трассы (дамп/лог 80740): входы в тела хуков,
    // прошедшие фильтр Record и отфильтрованные по владельцу DC.
    volatile LONG g_cntHookBodies = 0;
    volatile LONG g_cntRecordPass = 0;
    volatile LONG g_cntRecordFiltered = 0;
    // Shutdown: после установки хуки идут транзитом и не считаются —
    // дренаж перед detach-транзакцией видит только уже вошедших (лог 80740:
    // зависание было на снятии, потоки оставались подвешенными).
    volatile LONG g_detaching = 0;

    struct HookScope
    {
        bool counted = false;
        HookScope() noexcept
        {
            InterlockedIncrement(&g_cntHookBodies);
            if (!g_detaching)
            {
                InterlockedIncrement(&g_inHook);
                counted = true;
            }
        }
        ~HookScope() noexcept { if (counted) InterlockedDecrement(&g_inHook); }
        HookScope(const HookScope&) = delete;
        HookScope& operator=(const HookScope&) = delete;
    };

    // Диагностический журнал вех агента (%TEMP%\GlassUIStudio.Probe.<pid>.log):
    // вызывается ТОЛЬКО из потока агента/DllMain, никогда из тел хуков.
    // Локализует зависание цели при активации: dllmain -> pipe -> install -> trace.
    void AgentLog(const char* stage, const wchar_t* extra = nullptr)
    {
        wchar_t dir[MAX_PATH]{};
        if (!GetTempPathW(_countof(dir), dir))
            return;
        wchar_t path[MAX_PATH]{};
        swprintf_s(path, L"%sGlassUIStudio.Probe.%lu.log", dir, GetCurrentProcessId());
        HANDLE h = CreateFileW(path, FILE_APPEND_DATA,
                               FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                               OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (h == INVALID_HANDLE_VALUE)
            return;
        char buf[768]{};
        const int n = std::snprintf(buf, sizeof(buf),
                                    "tick=%lu pid=%lu tid=%lu %s %ls\n",
                                    static_cast<unsigned long>(GetTickCount64() % 100000000),
                                    GetCurrentProcessId(), GetCurrentThreadId(), stage,
                                    extra ? extra : L"");
        if (n > 0)
        {
            DWORD written = 0;
            WriteFile(h, buf, static_cast<DWORD>(n), &written, nullptr);
        }
        CloseHandle(h);
    }

    std::wstring ModuleBase(HMODULE mod)
    {
        wchar_t path[MAX_PATH * 2]{};
        if (!mod || !GetModuleFileNameW(mod, path, _countof(path)))
            return L"?";
        const wchar_t* base = wcsrchr(path, L'\\');
        return base ? base + 1 : path;
    }

    // Адрес возврата обязан брать САМ хук: _ReturnAddress() внутри этого
    // хелпера указывал бы на Probe (в Debug — всегда GlassUIStudio.Probe.dll).
    std::wstring CallerModuleName(void* returnAddress)
    {
        HMODULE mod = DetourGetContainingModule(returnAddress);
        return ModuleBase(mod);
    }

    HWND HwndForHdc(HDC hdc)
    {
        if (!hdc)
            return nullptr;
        if (HWND w = WindowFromDC(hdc))
            return w;
        for (int i = t_depth - 1; i >= 0; --i)
        {
            if (t_stack[i].hdc == hdc)
                return t_stack[i].hwnd;
        }
        return t_depth > 0 ? t_stack[t_depth - 1].hwnd : nullptr;
    }

    void PushFrame(HWND hwnd, HDC hdc)
    {
        if (t_depth < static_cast<int>(std::size(t_stack)))
            t_stack[t_depth++] = { hwnd, hdc };
    }

    void PopFrame(HWND hwnd, HDC hdc)
    {
        for (int i = t_depth - 1; i >= 0; --i)
        {
            if ((!hwnd || t_stack[i].hwnd == hwnd) && (!hdc || t_stack[i].hdc == hdc))
            {
                for (int j = i; j + 1 < t_depth; ++j)
                    t_stack[j] = t_stack[j + 1];
                --t_depth;
                return;
            }
        }
    }

    void Record(const wchar_t* api, void* returnAddress, HDC hdc, const std::wstring& sample)
    {
        if (!g_traceActive)
            return;
        const HWND target = g_target;
        if (!target)
            return;
        const HWND owner = hdc ? HwndForHdc(hdc) : (t_depth > 0 ? t_stack[t_depth - 1].hwnd : nullptr);
        if (owner != target)
        {
            InterlockedIncrement(&g_cntRecordFiltered);
            return;
        }
        InterlockedIncrement(&g_cntRecordPass);
        const std::wstring caller = CallerModuleName(returnAddress);
        const std::pair<std::wstring, std::wstring> key{ api, caller };
        std::lock_guard lock(g_mutex);
        auto& e = g_events[key];
        if (e.count == 0)
        {
            e.api = api;
            e.caller = caller;
            e.sample = sample;
        }
        ++e.count;
    }

    std::wstring RectText(const RECT* rc)
    {
        if (!rc)
            return L"rect=null";
        wchar_t buf[128]{};
        swprintf_s(buf, L"rect=[%ld,%ld,%ld,%ld]", rc->left, rc->top, rc->right, rc->bottom);
        return buf;
    }

    std::wstring TextExcerpt(LPCWSTR text, int count)
    {
        if (!text || count <= 0)
            return L"";
        const int n = (std::min)(count, 48);
        std::wstring out(text, static_cast<size_t>(n));
        if (count > n)
            out += L"…";
        return out;
    }

    HDC WINAPI HookBeginPaint(HWND hwnd, LPPAINTSTRUCT ps)
    {
        HookScope hookScope;
        const HDC hdc = g_beginPaint(hwnd, ps);
        PushFrame(hwnd, hdc);
        return hdc;
    }

    BOOL WINAPI HookEndPaint(HWND hwnd, const PAINTSTRUCT* ps)
    {
        HookScope hookScope;
        PopFrame(hwnd, ps ? ps->hdc : nullptr);
        return g_endPaint(hwnd, ps);
    }

    HDC WINAPI HookGetDC(HWND hwnd)
    {
        HookScope hookScope;
        const HDC hdc = g_getDC(hwnd);
        if (hwnd)
            PushFrame(hwnd, hdc);
        return hdc;
    }

    int WINAPI HookReleaseDC(HWND hwnd, HDC hdc)
    {
        HookScope hookScope;
        PopFrame(hwnd, hdc);
        return g_releaseDC(hwnd, hdc);
    }

    BOOL WINAPI HookExtTextOutW(HDC hdc, int x, int y, UINT options, const RECT* rc,
                                LPCWSTR text, UINT count, const INT* dx)
    {
        HookScope hookScope;
        if (g_traceActive)
        {
            wchar_t head[128]{};
            swprintf_s(head, L"x=%d y=%d opt=0x%X ", x, y, options);
            Record(L"gdi32!ExtTextOutW", _ReturnAddress(), hdc,
                   std::wstring(head) + RectText(rc) + L" text=\"" + TextExcerpt(text, static_cast<int>(count)) + L"\"");
        }
        return g_extTextOutW(hdc, x, y, options, rc, text, count, dx);
    }

    int WINAPI HookDrawTextW(HDC hdc, LPCWSTR text, int count, LPRECT rc, UINT format)
    {
        HookScope hookScope;
        if (g_traceActive)
        {
            wchar_t head[96]{};
            swprintf_s(head, L"fmt=0x%X ", format);
            Record(L"user32!DrawTextW", _ReturnAddress(), hdc,
                   std::wstring(head) + RectText(rc) + L" text=\"" + TextExcerpt(text, count) + L"\"");
        }
        return g_drawTextW(hdc, text, count, rc, format);
    }

    int WINAPI HookDrawTextExW(HDC hdc, LPWSTR text, int count, LPRECT rc, UINT format, LPDRAWTEXTPARAMS params)
    {
        HookScope hookScope;
        if (g_traceActive)
        {
            wchar_t head[96]{};
            swprintf_s(head, L"fmt=0x%X ", format);
            Record(L"user32!DrawTextExW", _ReturnAddress(), hdc,
                   std::wstring(head) + RectText(rc) + L" text=\"" + TextExcerpt(text, count) + L"\"");
        }
        return g_drawTextExW(hdc, text, count, rc, format, params);
    }

    BOOL WINAPI HookTextOutW(HDC hdc, int x, int y, LPCWSTR text, int count)
    {
        HookScope hookScope;
        if (g_traceActive)
        {
            wchar_t head[64]{};
            swprintf_s(head, L"x=%d y=%d ", x, y);
            Record(L"gdi32!TextOutW", _ReturnAddress(), hdc,
                   std::wstring(head) + L"text=\"" + TextExcerpt(text, count) + L"\"");
        }
        return g_textOutW(hdc, x, y, text, count);
    }

    int WINAPI HookFillRect(HDC hdc, const RECT* rc, HBRUSH brush)
    {
        HookScope hookScope;
        if (g_traceActive)
        {
            LOGBRUSH lb{};
            GetObjectW(brush, sizeof(lb), &lb);
            wchar_t head[96]{};
            swprintf_s(head, L"color=0x%08X style=%u ", static_cast<unsigned>(lb.lbColor), lb.lbStyle);
            Record(L"user32!FillRect", _ReturnAddress(), hdc, std::wstring(head) + RectText(rc));
        }
        return g_fillRect(hdc, rc, brush);
    }

    BOOL WINAPI HookPatBlt(HDC hdc, int x, int y, int cx, int cy, DWORD rop)
    {
        HookScope hookScope;
        if (g_traceActive)
        {
            wchar_t head[128]{};
            swprintf_s(head, L"x=%d y=%d w=%d h=%d rop=0x%X", x, y, cx, cy, rop);
            Record(L"gdi32!PatBlt", _ReturnAddress(), hdc, head);
        }
        return g_patBlt(hdc, x, y, cx, cy, rop);
    }

    HRESULT WINAPI HookDrawThemeBackground(HTHEME theme, HDC hdc, int part, int state,
                                           const RECT* rect, const RECT* clip)
    {
        HookScope hookScope;
        if (g_traceActive)
        {
            wchar_t head[96]{};
            swprintf_s(head, L"part=%d state=%d ", part, state);
            Record(L"uxtheme!DrawThemeBackground", _ReturnAddress(), hdc, std::wstring(head) + RectText(rect));
        }
        return g_drawThemeBackground(theme, hdc, part, state, rect, clip);
    }

    HRESULT WINAPI HookDrawThemeTextEx(HTHEME theme, HDC hdc, int part, int state, LPCWSTR text,
                                       int count, DWORD flags, LPRECT rect, const DTTOPTS* options)
    {
        HookScope hookScope;
        if (g_traceActive)
        {
            wchar_t head[128]{};
            swprintf_s(head, L"part=%d state=%d flags=0x%X opts=0x%X ", part, state, flags,
                       (options && options->dwSize >= sizeof(DTTOPTS)) ? options->dwFlags : 0u);
            Record(L"uxtheme!DrawThemeTextEx", _ReturnAddress(), hdc,
                   std::wstring(head) + RectText(rect) + L" text=\"" + TextExcerpt(text, count) + L"\"");
        }
        return g_drawThemeTextEx(theme, hdc, part, state, text, count, flags, rect, options);
    }

    COLORREF WINAPI HookSetBkColor(HDC hdc, COLORREF color)
    {
        HookScope hookScope;
        if (g_traceActive)
        {
            wchar_t head[64]{};
            swprintf_s(head, L"color=0x%06X", static_cast<unsigned>(color));
            Record(L"gdi32!SetBkColor", _ReturnAddress(), hdc, head);
        }
        return g_setBkColor(hdc, color);
    }

    HBRUSH WINAPI HookGetSysColorBrush(int index)
    {
        HookScope hookScope;
        if (g_traceActive)
            Record(L"user32!GetSysColorBrush", _ReturnAddress(), nullptr, L"index=" + std::to_wstring(index));
        return g_getSysColorBrush(index);
    }

    HBRUSH WINAPI HookCreateSolidBrush(COLORREF color)
    {
        HookScope hookScope;
        if (g_traceActive)
        {
            wchar_t head[64]{};
            swprintf_s(head, L"color=0x%06X", static_cast<unsigned>(color));
            Record(L"gdi32!CreateSolidBrush", _ReturnAddress(), nullptr, head);
        }
        return g_createSolidBrush(color);
    }

    template <typename T>
    bool AttachOne(HMODULE mod, const char* name, T& target, T detour)
    {
        if (!mod)
            return true; // optional module not loaded
        target = reinterpret_cast<T>(GetProcAddress(mod, name));
        if (!target)
            return true; // optional export absent
        const bool okAttach = DetourAttach(reinterpret_cast<PVOID*>(&target), reinterpret_cast<PVOID>(detour)) == NO_ERROR;
        AgentLog("attach", [name, okAttach] {
            wchar_t b[128]{};
            swprintf_s(b, L"%hs %s", name, okAttach ? L"ok" : L"FAIL");
            return std::wstring(b);
        }().c_str());
        return okAttach;
    }

    // Внутри транзакции Detours обновить все потоки процесса: UI-поток цели в
    // это время рисует, и без DetourUpdateThread он может исполнить частично
    // записанный детур. Идентификаторы собираются ДО первого обновления:
    // между DetourUpdateThread и Commit/Abort нельзя выделять память и брать
    // CRT-блокировки (потоки приостановлены) — только OpenThread/CloseHandle.
    bool UpdateAllThreads()
    {
        CloseUpdatedThreadHandles(); // остатки прошлой транзакции (должна быть завершена)
        const DWORD selfId = GetCurrentThreadId();
        const DWORD selfPid = GetCurrentProcessId();
        DWORD threadIds[512]{};
        DWORD count = 0;
        HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if (snap != INVALID_HANDLE_VALUE)
        {
            THREADENTRY32 entry{};
            entry.dwSize = sizeof(entry);
            if (Thread32First(snap, &entry))
            {
                do
                {
                    if (entry.th32OwnerProcessID == selfPid &&
                        entry.th32ThreadID != selfId &&
                        count < static_cast<DWORD>(_countof(threadIds)))
                    {
                        threadIds[count++] = entry.th32ThreadID;
                    }
                }
                while (Thread32Next(snap, &entry));
            }
            CloseHandle(snap);
        }

        AgentLog("update threads: suspending");
        bool ok = DetourUpdateThread(GetCurrentThread()) == NO_ERROR;
        for (DWORD i = 0; i < count; ++i)
        {
            HANDLE thread = OpenThread(THREAD_SUSPEND_RESUME, FALSE, threadIds[i]);
            if (!thread)
                continue; // поток уже завершился — обновлять некого
            // Хэндл остаётся открытым до Commit/Abort (см. g_updThreadHandles).
            if (g_updThreadCount < static_cast<DWORD>(std::size(g_updThreadHandles)))
                g_updThreadHandles[g_updThreadCount++] = thread;
            if (DetourUpdateThread(thread) != NO_ERROR)
                ok = false;
        }
        AgentLog("update threads: suspended");
        return ok;
    }

    template <typename T>
    bool DetachOne(T& target, T detour)
    {
        if (!target)
            return true;
        return DetourDetach(reinterpret_cast<PVOID*>(&target), reinterpret_cast<PVOID>(detour)) == NO_ERROR;
    }

    // Причина отказа установки — только для текста ошибки агенту (§ ниже).
    const char* g_installRefusal = nullptr;

    bool InstallHooks()
    {
        AgentLog("install begin");
        // Две копии Detours в одном процессе (Probe + GlassCore PaintTrace)
        // цепочкой в одном вызове дают порчу аргументов и AV в оригинале
        // (дамп 86976: comctl32 -> PaintTrace -> Probe -> uxtheme, options-мусор).
        // Платформа в процессе — трасса только сессионная; Probe отказывает.
        if (GetModuleHandleW(L"GlassCore.dll"))
        {
            g_installRefusal = "GlassCore present: probe refused (double-detour)";
            AgentLog("install refused: GlassCore present");
            return false;
        }
        DetourRestoreAfterWith();
        if (DetourTransactionBegin() != NO_ERROR)
            return false;
        if (!UpdateAllThreads())
        {
            DetourTransactionAbort();
            CloseUpdatedThreadHandles();
            return false;
        }
        HMODULE user32 = GetModuleHandleW(L"user32.dll");
        HMODULE gdi32 = GetModuleHandleW(L"gdi32.dll");
        HMODULE uxtheme = GetModuleHandleW(L"uxtheme.dll");
        bool ok = true;
        ok &= AttachOne(user32, "BeginPaint", g_beginPaint, &HookBeginPaint);
        ok &= AttachOne(user32, "EndPaint", g_endPaint, &HookEndPaint);
        ok &= AttachOne(user32, "GetDC", g_getDC, &HookGetDC);
        ok &= AttachOne(user32, "ReleaseDC", g_releaseDC, &HookReleaseDC);
        ok &= AttachOne(gdi32, "ExtTextOutW", g_extTextOutW, &HookExtTextOutW);
        ok &= AttachOne(user32, "DrawTextW", g_drawTextW, &HookDrawTextW);
        ok &= AttachOne(user32, "DrawTextExW", g_drawTextExW, &HookDrawTextExW);
        ok &= AttachOne(gdi32, "TextOutW", g_textOutW, &HookTextOutW);
        ok &= AttachOne(user32, "FillRect", g_fillRect, &HookFillRect);
        ok &= AttachOne(gdi32, "PatBlt", g_patBlt, &HookPatBlt);
        ok &= AttachOne(uxtheme, "DrawThemeBackground", g_drawThemeBackground, &HookDrawThemeBackground);
        ok &= AttachOne(uxtheme, "DrawThemeTextEx", g_drawThemeTextEx, &HookDrawThemeTextEx);
        ok &= AttachOne(gdi32, "SetBkColor", g_setBkColor, &HookSetBkColor);
        ok &= AttachOne(user32, "GetSysColorBrush", g_getSysColorBrush, &HookGetSysColorBrush);
        ok &= AttachOne(gdi32, "CreateSolidBrush", g_createSolidBrush, &HookCreateSolidBrush);
        // Частичная установка запрещена: полуприменённая цепочка детуров
        // опаснее отсутствующей. Откатываем всё.
        if (!ok)
        {
            DetourTransactionAbort();
            CloseUpdatedThreadHandles();
            return false;
        }
        if (DetourTransactionCommit() != NO_ERROR)
        {
            AgentLog("install commit FAIL");
            DetourTransactionAbort();
            CloseUpdatedThreadHandles();
            return false;
        }
        CloseUpdatedThreadHandles();
        AgentLog("install ok");
        return true;
    }

    bool UninstallHooks()
    {
        AgentLog("uninstall begin");
        if (DetourTransactionBegin() != NO_ERROR)
        {
            AgentLog("uninstall: transaction begin FAIL");
            return false;
        }
        if (!UpdateAllThreads())
        {
            AgentLog("uninstall: update threads FAIL");
            DetourTransactionAbort();
            CloseUpdatedThreadHandles();
            return false;
        }
        AgentLog("uninstall: threads suspended, detaching");
        bool ok = true;
        ok &= DetachOne(g_beginPaint, &HookBeginPaint);
        ok &= DetachOne(g_endPaint, &HookEndPaint);
        ok &= DetachOne(g_getDC, &HookGetDC);
        ok &= DetachOne(g_releaseDC, &HookReleaseDC);
        ok &= DetachOne(g_extTextOutW, &HookExtTextOutW);
        ok &= DetachOne(g_drawTextW, &HookDrawTextW);
        ok &= DetachOne(g_drawTextExW, &HookDrawTextExW);
        ok &= DetachOne(g_textOutW, &HookTextOutW);
        ok &= DetachOne(g_fillRect, &HookFillRect);
        ok &= DetachOne(g_patBlt, &HookPatBlt);
        ok &= DetachOne(g_drawThemeBackground, &HookDrawThemeBackground);
        ok &= DetachOne(g_drawThemeTextEx, &HookDrawThemeTextEx);
        ok &= DetachOne(g_setBkColor, &HookSetBkColor);
        ok &= DetachOne(g_getSysColorBrush, &HookGetSysColorBrush);
        ok &= DetachOne(g_createSolidBrush, &HookCreateSolidBrush);
        if (!ok)
        {
            AgentLog("uninstall: detach FAIL, aborting");
            DetourTransactionAbort();
            CloseUpdatedThreadHandles();
            return false;
        }
        AgentLog("uninstall: commit begin");
        if (DetourTransactionCommit() != NO_ERROR)
        {
            AgentLog("uninstall: commit FAIL, aborting");
            DetourTransactionAbort();
            CloseUpdatedThreadHandles();
            return false;
        }
        CloseUpdatedThreadHandles();
        AgentLog("uninstall: commit ok");
        return true;
    }

    std::string Utf8(const std::wstring& text)
    {
        if (text.empty())
            return {};
        const int n = WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr);
        std::string out(static_cast<size_t>(n), '\0');
        WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), out.data(), n, nullptr, nullptr);
        return out;
    }

    std::string JsonEscape(const std::wstring& text)
    {
        const std::string u = Utf8(text);
        std::string out;
        out.reserve(u.size() + 16);
        for (const char c : u)
        {
            switch (c)
            {
            case '"': out += "\\\""; break;
            case '\\': out += "\\\\"; break;
            case '\n': out += "\\n"; break;
            case '\r': out += "\\r"; break;
            case '\t': out += "\\t"; break;
            default:
                if (static_cast<unsigned char>(c) < 0x20)
                {
                    char buf[8]{};
                    std::snprintf(buf, sizeof(buf), "\\u%04x", static_cast<unsigned char>(c));
                    out += buf;
                }
                else
                    out.push_back(c);
                break;
            }
        }
        return out;
    }

    bool ReadExact(HANDLE pipe, void* data, DWORD size)
    {
        auto* p = static_cast<BYTE*>(data);
        while (size > 0)
        {
            DWORD read = 0;
            if (!ReadFile(pipe, p, size, &read, nullptr) || read == 0)
                return false;
            p += read;
            size -= read;
        }
        return true;
    }

    bool WriteExact(HANDLE pipe, const void* data, DWORD size)
    {
        auto* p = static_cast<const BYTE*>(data);
        while (size > 0)
        {
            DWORD written = 0;
            if (!WriteFile(pipe, p, size, &written, nullptr) || written == 0)
                return false;
            p += written;
            size -= written;
        }
        return true;
    }

    bool ReadMessage(HANDLE pipe, std::string& out)
    {
        DWORD size = 0;
        if (!ReadExact(pipe, &size, sizeof(size)) || size == 0 || size > 1024 * 1024)
            return false;
        out.resize(size);
        return ReadExact(pipe, out.data(), size);
    }

    bool WriteMessage(HANDLE pipe, const std::string& body)
    {
        const DWORD size = static_cast<DWORD>(body.size());
        return WriteExact(pipe, &size, sizeof(size)) && WriteExact(pipe, body.data(), size);
    }

    std::string FindString(const std::string& json, const char* key)
    {
        const std::string pattern = std::string("\"") + key + "\"";
        size_t pos = json.find(pattern);
        if (pos == std::string::npos)
            return {};
        pos = json.find(':', pos + pattern.size());
        if (pos == std::string::npos)
            return {};
        pos = json.find('"', pos + 1);
        if (pos == std::string::npos)
            return {};
        const size_t end = json.find('"', pos + 1);
        return end == std::string::npos ? std::string() : json.substr(pos + 1, end - pos - 1);
    }

    unsigned long long FindUInt(const std::string& json, const char* key)
    {
        const std::string pattern = std::string("\"") + key + "\"";
        size_t pos = json.find(pattern);
        if (pos == std::string::npos)
            return 0;
        pos = json.find(':', pos + pattern.size());
        if (pos == std::string::npos)
            return 0;
        ++pos;
        while (pos < json.size() && (json[pos] == ' ' || json[pos] == '"'))
            ++pos;
        char* end = nullptr;
        if (pos + 2 <= json.size() && json[pos] == '0' && (json[pos + 1] == 'x' || json[pos + 1] == 'X'))
            return std::strtoull(json.c_str() + pos, &end, 16);
        return std::strtoull(json.c_str() + pos, &end, 10);
    }

    void HandleTrace(HANDLE pipe, const std::string& request)
    {
        const HWND hwnd = reinterpret_cast<HWND>(static_cast<uintptr_t>(FindUInt(request, "hwnd")));
        unsigned duration = static_cast<unsigned>(FindUInt(request, "durationMs"));
        if (duration < 100)
            duration = 800;
        if (duration > 10000)
            duration = 10000;
        if (!hwnd || !IsWindow(hwnd))
        {
            WriteMessage(pipe, "{\"ok\":false,\"events\":[],\"error\":\"target hwnd is invalid\"}");
            return;
        }
        {
            std::lock_guard lock(g_mutex);
            g_events.clear();
        }
        g_target = hwnd;
        InterlockedExchange(&g_cntHookBodies, 0);
        InterlockedExchange(&g_cntRecordPass, 0);
        InterlockedExchange(&g_cntRecordFiltered, 0);
        AgentLog("trace begin");
        InterlockedExchange(&g_traceActive, 1);
        // Без UPDATENOW (этап 4 фикс зависания): синхронная перерисовка
        // блокировала бы поток агента до конца paint'а цели; асинхронный
        // invalidate цель выполнит сама, Sleep(duration) ниже это покрывает.
        const BOOL rdw1 = RedrawWindow(hwnd, nullptr, nullptr,
                                     RDW_INVALIDATE | RDW_ALLCHILDREN | RDW_ERASE | RDW_FRAME);
        const HWND root = GetAncestor(hwnd, GA_ROOT);
        BOOL rdw2 = TRUE;
        if (root && root != hwnd)
            rdw2 = RedrawWindow(root, nullptr, nullptr,
                                RDW_INVALIDATE | RDW_ERASE | RDW_FRAME);
        {
            wchar_t b[160]{};
            swprintf_s(b, L"hwnd=0x%p root=0x%p rdw=%d/%d visible=%d",
                       reinterpret_cast<void*>(hwnd), reinterpret_cast<void*>(root),
                       static_cast<int>(rdw1), static_cast<int>(rdw2),
                       static_cast<int>(IsWindowVisible(hwnd)));
            AgentLog("trace redraw calls", b);
        }
        AgentLog("trace redraw done, sleeping");
        Sleep(duration);
        InterlockedExchange(&g_traceActive, 0);
        {
            wchar_t b[160]{};
            swprintf_s(b, L"bodies=%ld pass=%ld filtered=%ld",
                       InterlockedCompareExchange(&g_cntHookBodies, 0, 0),
                       InterlockedCompareExchange(&g_cntRecordPass, 0, 0),
                       InterlockedCompareExchange(&g_cntRecordFiltered, 0, 0));
            AgentLog("trace counters", b);
        }
        AgentLog("trace sleep done");

        std::vector<Event> events;
        {
            std::lock_guard lock(g_mutex);
            for (const auto& [key, e] : g_events)
                events.push_back(e);
            g_events.clear();
        }
        std::sort(events.begin(), events.end(), [](const Event& a, const Event& b)
        {
            if (a.count != b.count)
                return a.count > b.count;
            return a.api < b.api;
        });
        std::string body = "{\"ok\":true,\"events\":[";
        for (size_t i = 0; i < events.size(); ++i)
        {
            if (i)
                body += ",";
            body += "{\"api\":\"" + JsonEscape(events[i].api) + "\",\"caller\":\"" +
                    JsonEscape(events[i].caller) + "\",\"count\":" + std::to_string(events[i].count) +
                    ",\"sample\":\"" + JsonEscape(events[i].sample) + "\"}";
        }
        body += "]}";
        WriteMessage(pipe, body);
    }

    // Завершение агента (этап 4): снять хуки, дождаться выхода активных
    // вызовов и выгрузить DLL из потока агента. Иначе повторный LoadLibraryW
    // не вызовет DllMain (модуль уже загружен) и агент не подключится снова.
    [[noreturn]] void ShutdownAgent()
    {
        AgentLog("shutdown agent");
        InterlockedExchange(&g_traceActive, 0);
        InterlockedExchange(&g_detaching, 1);
        // Дренаж ДО detach (лог 80740: зависание на снятии при потоках,
        // возможно исполнявшихся в телах хуков): ждём только вошедших до флага.
        {
            const ULONGLONG deadline = GetTickCount64() + 5000;
            while (InterlockedCompareExchange(&g_inHook, 0, 0) != 0 && GetTickCount64() < deadline)
                Sleep(1);
            wchar_t b[64]{};
            swprintf_s(b, L"pre-detach drain inHook=%ld", InterlockedCompareExchange(&g_inHook, 0, 0));
            AgentLog("shutdown", b);
        }
        const bool detached = UninstallHooks();
        g_hooksInstalled = false;
        if (!detached)
        {
            // Хуки живы: выгружать модуль НЕЛЬЗЯ (точки входа укажут в пустоту).
            // Остаёмся загруженными транзитными заглушками до конца процесса.
            AgentLog("shutdown: detach failed, module stays loaded (pass-through hooks)");
            ExitThread(0);
        }
        {
            const ULONGLONG deadline = GetTickCount64() + 2000;
            while (InterlockedCompareExchange(&g_inHook, 0, 0) != 0 && GetTickCount64() < deadline)
                Sleep(1);
            wchar_t b[64]{};
            swprintf_s(b, L"post-detach drain inHook=%ld", InterlockedCompareExchange(&g_inHook, 0, 0));
            AgentLog("shutdown", b);
        }
        AgentLog("shutdown: free library + exit thread");
        if (g_module)
            FreeLibraryAndExitThread(g_module, 0);
        ExitThread(0);
    }

    DWORD WINAPI AgentThread(LPVOID)
    {
        AgentLog("agent thread start");
        wchar_t pipeName[128]{};
        swprintf_s(pipeName, L"\\\\.\\pipe\\GlassUIStudio.Probe.%lu", GetCurrentProcessId());
        for (;;)
        {
            HANDLE pipe = INVALID_HANDLE_VALUE;
            for (int attempt = 0; attempt < 200 && pipe == INVALID_HANDLE_VALUE; ++attempt)
            {
                pipe = CreateFileW(pipeName, GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
                if (pipe == INVALID_HANDLE_VALUE)
                    Sleep(50);
            }
            AgentLog(pipe == INVALID_HANDLE_VALUE ? "pipe connect FAIL" : "pipe connected");
            if (pipe == INVALID_HANDLE_VALUE)
                ShutdownAgent(); // студия не появилась за ~10 с — выгружаемся с хуками
            if (!g_hooksInstalled)
            {
                g_hooksInstalled = InstallHooks();
                if (!g_hooksInstalled)
                {
                    WriteMessage(pipe, "{\"ok\":false,\"events\":[],\"error\":\"" +
                                   std::string(g_installRefusal ? g_installRefusal : "detours install failed") + "\"}");
                    CloseHandle(pipe);
                    ShutdownAgent();
                }
            }
            bool quit = false;
            std::string request;
            while (ReadMessage(pipe, request))
            {
                const std::string cmd = FindString(request, "cmd");
                if (cmd == "trace")
                {
                    HandleTrace(pipe, request);
                }
                else if (cmd == "quit")
                {
                    WriteMessage(pipe, "{\"ok\":true}");
                    quit = true;
                    break;
                }
                else
                {
                    WriteMessage(pipe, "{\"ok\":true,\"pid\":" + std::to_string(GetCurrentProcessId()) +
                                           ",\"hooks\":" + (g_hooksInstalled ? "true" : "false") + "}");
                }
            }
            CloseHandle(pipe);
            if (quit)
                ShutdownAgent();
            Sleep(100);
        }
    }
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        AgentLog("dllmain attach");
        g_module = module;
        DisableThreadLibraryCalls(module);
        HANDLE thread = CreateThread(nullptr, 0, &AgentThread, nullptr, 0, nullptr);
        if (thread)
            CloseHandle(thread);
    }
    return TRUE;
}
