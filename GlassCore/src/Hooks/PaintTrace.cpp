#include "CorePch.h"

#include <Hooks/PaintTrace.h>

#include <GlassPatchSession.h>

#include <detours.h>

#include <DebugLog.h>

// Реализация PaintTrace: см. PaintTrace.h. Все детуры тонкие: записать вызов
// в кольцо (если сессия пишет и HWND совпадает) и передать управление цепочке.
namespace GlassCore::PaintTrace
{
    namespace
    {
        using namespace GlassShared;

        GlassPatchSession* g_view = nullptr;
        HANDLE g_mapping = nullptr;
        volatile LONG g_installed = 0;
        volatile LONG64 g_lastOpenTryTick = 0;

        // Открыть представление секции (без установки хуков). Повторные попытки
        // при отсутствии секции — не чаще раза в секунду (PaintTrace на горячем пути).
        bool OpenViewIfNeeded(bool force) noexcept
        {
            if (g_view)
                return g_view->version == kGlassPatchSessionVersion;
            const ULONGLONG now = GetTickCount64();
            if (!force)
            {
                const LONG64 last = InterlockedCompareExchange64(&g_lastOpenTryTick, 0, 0);
                if (last != 0 && now - static_cast<ULONGLONG>(last) < 1000)
                    return false;
            }
            InterlockedExchange64(&g_lastOpenTryTick, static_cast<LONG64>(now));

            wchar_t name[96]{};
            wsprintfW(name, L"%s%u", kGlassPatchSessionSectionPrefix, GetCurrentProcessId());
            HANDLE mapping = OpenFileMappingW(FILE_MAP_ALL_ACCESS, FALSE, name);
            if (!mapping)
                return false;
            auto* view = static_cast<GlassPatchSession*>(
                MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(GlassPatchSession)));
            if (!view || view->version != kGlassPatchSessionVersion)
            {
                if (view)
                    UnmapViewOfFile(view);
                CloseHandle(mapping);
                return false;
            }
            g_mapping = mapping;
            g_view = view;
            return true;
        }

        thread_local bool g_inRecord = false;

        struct DcEntry
        {
            HDC hdc = nullptr;
            HWND hwnd = nullptr;
        };
        thread_local DcEntry g_dcStack[64] = {};
        thread_local int g_dcCount = 0;

        void PushDc(HDC hdc, HWND hwnd) noexcept
        {
            if (!hdc || !hwnd || g_dcCount >= 64)
                return;
            g_dcStack[g_dcCount++] = { hdc, hwnd };
        }

        void PopDc(HDC hdc) noexcept
        {
            for (int i = g_dcCount - 1; i >= 0; --i)
            {
                if (g_dcStack[i].hdc == hdc)
                {
                    for (int j = i + 1; j < g_dcCount; ++j)
                        g_dcStack[j - 1] = g_dcStack[j];
                    --g_dcCount;
                    return;
                }
            }
        }

        [[nodiscard]] HWND HwndForDc(HDC hdc) noexcept
        {
            for (int i = g_dcCount - 1; i >= 0; --i)
            {
                if (g_dcStack[i].hdc == hdc)
                    return g_dcStack[i].hwnd;
            }
            return nullptr;
        }

        [[nodiscard]] bool RecordingNow() noexcept
        {
            return g_view && g_view->traceEnabled && g_view->targetHwnd != 0;
        }

        void Record(DWORD apiId, HWND hwnd) noexcept
        {
            if (g_inRecord || !hwnd || !RecordingNow())
                return;
            GlassPatchSession* view = g_view;
            if (reinterpret_cast<UINT_PTR>(hwnd) != static_cast<UINT_PTR>(view->targetHwnd))
                return;
            DWORD ownerThread = 0;
            GetWindowThreadProcessId(hwnd, &ownerThread);
            if (ownerThread != GetCurrentThreadId())
                return;

            g_inRecord = true;
            const DWORD index = static_cast<DWORD>(InterlockedExchangeAdd(
                reinterpret_cast<volatile LONG*>(&view->traceHead), 1) %
                static_cast<LONG>(kGlassPatchSessionTraceCapacity));
            GlassPatchSessionTraceEntry& entry = view->trace[index];
            entry.apiId = apiId;
            entry.threadId = GetCurrentThreadId();
            entry.hwnd = reinterpret_cast<UINT64>(hwnd);
            entry.tick64 = GetTickCount64();
            entry.reserved0 = 0;
            entry.reserved1 = 0;
            const LONG total = InterlockedIncrement(reinterpret_cast<volatile LONG*>(&view->traceCount));
            g_inRecord = false;
            // Диагностика первых записей: не чаще одного раза на API за процесс.
            static volatile LONG g_firstLogged[21] = {};
            if (apiId >= 1 && apiId <= 21 &&
                InterlockedCompareExchange(&g_firstLogged[apiId - 1], 1, 0) == 0)
            {
                DebugLog(DBG_IMPORTANT,
                    L"[GlassCore][PaintTrace] record api=%u hwnd=0x%p count=%ld",
                    apiId, hwnd, total);
            }
        }

        void RecordForDc(DWORD apiId, HDC hdc) noexcept
        {
            if (!RecordingNow())
                return;
            if (HWND hwnd = HwndForDc(hdc))
                Record(apiId, hwnd);
        }

        // ── Типы и оригиналы ──────────────────────────────────────────────────
        using PfnBeginPaint = HDC(WINAPI*)(HWND, LPPAINTSTRUCT);
        using PfnEndPaint = BOOL(WINAPI*)(HWND, const PAINTSTRUCT*);
        using PfnGetDC = HDC(WINAPI*)(HWND);
        using PfnReleaseDC = int(WINAPI*)(HWND, HDC);
        using PfnExtTextOutW = BOOL(WINAPI*)(HDC, int, int, UINT, const RECT*, LPCWSTR, UINT, const INT*);
        using PfnDrawTextW = int(WINAPI*)(HDC, LPCWSTR, int, LPRECT, UINT);
        using PfnDrawTextExW = int(WINAPI*)(HDC, LPWSTR, int, LPRECT, UINT, DRAWTEXTPARAMS*);
        using PfnTextOutW = BOOL(WINAPI*)(HDC, int, int, LPCWSTR, int);
        using PfnFillRect = int(WINAPI*)(HDC, const RECT*, HBRUSH);
        using PfnPatBlt = BOOL(WINAPI*)(HDC, int, int, int, int, DWORD);
        using PfnDrawThemeTextEx = HRESULT(WINAPI*)(HDC, HMODULE, int, int, LPCWSTR, int, const RECT*, DRAWTEXTPARAMS*);
        using PfnSetBkColor = COLORREF(WINAPI*)(HDC, COLORREF);
        using PfnBitBlt = BOOL(WINAPI*)(HDC, int, int, int, int, HDC, int, int, DWORD);
        using PfnStretchBlt = BOOL(WINAPI*)(HDC, int, int, int, int, HDC, int, int, int, int, DWORD);
        using PfnAlphaBlend = BOOL(WINAPI*)(HDC, int, int, int, int, HDC, int, int, int, int, BLENDFUNCTION);
        using PfnTransparentBlt = BOOL(WINAPI*)(HDC, int, int, int, int, HDC, int, int, int, int, UINT);
        using PfnStretchDIBits = int(WINAPI*)(HDC, int, int, int, int, int, int, int, int, const BITMAPINFO*, UINT, DWORD);
        using PfnDrawFrameControl = BOOL(WINAPI*)(HDC, LPRECT, UINT, UINT);
        using PfnDrawEdge = BOOL(WINAPI*)(HDC, LPRECT, UINT, UINT);
        using PfnDrawIconEx = BOOL(WINAPI*)(HDC, int, int, HICON, int, int, UINT, HBRUSH, UINT);
        using PfnGradientFill = BOOL(WINAPI*)(HDC, PTRIVERTEX, ULONG, PVOID, ULONG, ULONG);

        PfnBeginPaint g_origBeginPaint = nullptr;
        PfnEndPaint g_origEndPaint = nullptr;
        PfnGetDC g_origGetDC = nullptr;
        PfnReleaseDC g_origReleaseDC = nullptr;
        PfnExtTextOutW g_origExtTextOutW = nullptr;
        PfnDrawTextW g_origDrawTextW = nullptr;
        PfnDrawTextExW g_origDrawTextExW = nullptr;
        PfnTextOutW g_origTextOutW = nullptr;
        PfnFillRect g_origFillRect = nullptr;
        PfnPatBlt g_origPatBlt = nullptr;
        PfnDrawThemeTextEx g_origDrawThemeTextEx = nullptr;
        PfnSetBkColor g_origSetBkColor = nullptr;
        PfnBitBlt g_origBitBlt = nullptr;
        PfnStretchBlt g_origStretchBlt = nullptr;
        PfnAlphaBlend g_origAlphaBlend = nullptr;
        PfnTransparentBlt g_origTransparentBlt = nullptr;
        PfnStretchDIBits g_origStretchDIBits = nullptr;
        PfnDrawFrameControl g_origDrawFrameControl = nullptr;
        PfnDrawEdge g_origDrawEdge = nullptr;
        PfnDrawIconEx g_origDrawIconEx = nullptr;
        PfnGradientFill g_origGradientFill = nullptr;

        bool g_attachedBits[21] = {};

        HDC WINAPI MyBeginPaint(HWND hwnd, LPPAINTSTRUCT ps)
        {
            HDC hdc = g_origBeginPaint(hwnd, ps);
            if (hdc)
            {
                PushDc(hdc, hwnd);
                Record(GlassPatchTraceBeginPaint, hwnd);
            }
            return hdc;
        }

        BOOL WINAPI MyEndPaint(HWND hwnd, const PAINTSTRUCT* ps)
        {
            Record(GlassPatchTraceEndPaint, hwnd);
            if (ps)
                PopDc(ps->hdc);
            return g_origEndPaint(hwnd, ps);
        }

        HDC WINAPI MyGetDC(HWND hwnd)
        {
            HDC hdc = g_origGetDC(hwnd);
            if (hdc && hwnd)
            {
                PushDc(hdc, hwnd);
                Record(GlassPatchTraceGetDC, hwnd);
            }
            return hdc;
        }

        int WINAPI MyReleaseDC(HWND hwnd, HDC hdc)
        {
            Record(GlassPatchTraceReleaseDC, hwnd);
            PopDc(hdc);
            return g_origReleaseDC(hwnd, hdc);
        }

        BOOL WINAPI MyExtTextOutW(HDC hdc, int x, int y, UINT opt, const RECT* lpr,
                                  LPCWSTR s, UINT c, const INT* dx)
        {
            RecordForDc(GlassPatchTraceExtTextOutW, hdc);
            return g_origExtTextOutW(hdc, x, y, opt, lpr, s, c, dx);
        }

        int WINAPI MyDrawTextW(HDC hdc, LPCWSTR text, int count, LPRECT rect, UINT format)
        {
            RecordForDc(GlassPatchTraceDrawTextW, hdc);
            return g_origDrawTextW(hdc, text, count, rect, format);
        }

        int WINAPI MyDrawTextExW(HDC hdc, LPWSTR text, int count, LPRECT rect, UINT format,
                                 DRAWTEXTPARAMS* params)
        {
            RecordForDc(GlassPatchTraceDrawTextExW, hdc);
            return g_origDrawTextExW(hdc, text, count, rect, format, params);
        }

        BOOL WINAPI MyTextOutW(HDC hdc, int x, int y, LPCWSTR text, int count)
        {
            RecordForDc(GlassPatchTraceTextOutW, hdc);
            return g_origTextOutW(hdc, x, y, text, count);
        }

        int WINAPI MyFillRect(HDC hdc, const RECT* rect, HBRUSH brush)
        {
            RecordForDc(GlassPatchTraceFillRect, hdc);
            return g_origFillRect(hdc, rect, brush);
        }

        BOOL WINAPI MyPatBlt(HDC hdc, int x, int y, int w, int h, DWORD rop)
        {
            RecordForDc(GlassPatchTracePatBlt, hdc);
            return g_origPatBlt(hdc, x, y, w, h, rop);
        }

        HRESULT WINAPI MyDrawThemeTextEx(HDC hdc, HMODULE theme, int partId, int stateId,
                                         LPCWSTR text, int textLen, const RECT* rect,
                                         DRAWTEXTPARAMS* params)
        {
            RecordForDc(GlassPatchTraceDrawThemeTextEx, hdc);
            return g_origDrawThemeTextEx(hdc, theme, partId, stateId, text, textLen, rect, params);
        }

        COLORREF WINAPI MySetBkColor(HDC hdc, COLORREF color)
        {
            RecordForDc(GlassPatchTraceSetBkColor, hdc);
            return g_origSetBkColor(hdc, color);
        }

        BOOL WINAPI MyBitBlt(HDC hdc, int x, int y, int w, int h, HDC src, int sx, int sy, DWORD rop)
        {
            RecordForDc(GlassPatchTraceBitBlt, hdc);
            return g_origBitBlt(hdc, x, y, w, h, src, sx, sy, rop);
        }

        BOOL WINAPI MyStretchBlt(HDC hdc, int x, int y, int w, int h,
                                 HDC src, int sx, int sy, int sw, int sh, DWORD rop)
        {
            RecordForDc(GlassPatchTraceStretchBlt, hdc);
            return g_origStretchBlt(hdc, x, y, w, h, src, sx, sy, sw, sh, rop);
        }

        BOOL WINAPI MyAlphaBlend(HDC hdc, int x, int y, int w, int h,
                                 HDC src, int sx, int sy, int sw, int sh, BLENDFUNCTION blend)
        {
            RecordForDc(GlassPatchTraceAlphaBlend, hdc);
            return g_origAlphaBlend(hdc, x, y, w, h, src, sx, sy, sw, sh, blend);
        }

        BOOL WINAPI MyTransparentBlt(HDC hdc, int x, int y, int w, int h,
                                     HDC src, int sx, int sy, int sw, int sh, UINT colorKey)
        {
            RecordForDc(GlassPatchTraceTransparentBlt, hdc);
            return g_origTransparentBlt(hdc, x, y, w, h, src, sx, sy, sw, sh, colorKey);
        }

        int WINAPI MyStretchDIBits(HDC hdc, int xDest, int yDest, int wDest, int hDest,
                                   int xSrc, int ySrc, int wSrc, int hSrc,
                                   const BITMAPINFO* info, UINT usage, DWORD rop)
        {
            RecordForDc(GlassPatchTraceStretchDIBits, hdc);
            return g_origStretchDIBits(hdc, xDest, yDest, wDest, hDest,
                                       xSrc, ySrc, wSrc, hSrc, info, usage, rop);
        }

        BOOL WINAPI MyDrawFrameControl(HDC hdc, LPRECT rect, UINT type, UINT state)
        {
            RecordForDc(GlassPatchTraceDrawFrameControl, hdc);
            return g_origDrawFrameControl(hdc, rect, type, state);
        }

        BOOL WINAPI MyDrawEdge(HDC hdc, LPRECT rect, UINT edge, UINT flags)
        {
            RecordForDc(GlassPatchTraceDrawEdge, hdc);
            return g_origDrawEdge(hdc, rect, edge, flags);
        }

        BOOL WINAPI MyDrawIconEx(HDC hdc, int x, int y, HICON icon, int w, int h,
                                 UINT step, HBRUSH brush, UINT flags)
        {
            RecordForDc(GlassPatchTraceDrawIconEx, hdc);
            return g_origDrawIconEx(hdc, x, y, icon, w, h, step, brush, flags);
        }

        BOOL WINAPI MyGradientFill(HDC hdc, PTRIVERTEX vertices, ULONG count,
                                  PVOID mesh, ULONG meshCount, ULONG mode)
        {
            RecordForDc(GlassPatchTraceGradientFill, hdc);
            return g_origGradientFill(hdc, vertices, count, mesh, meshCount, mode);
        }

        [[nodiscard]] FARPROC Proc(HMODULE module, const char* name) noexcept
        {
            return module ? GetProcAddress(module, name) : nullptr;
        }

        void AttachAll() noexcept
        {
            HMODULE user32 = GetModuleHandleW(L"user32.dll");
            HMODULE gdi32 = GetModuleHandleW(L"gdi32.dll");
            HMODULE msimg32 = GetModuleHandleW(L"msimg32.dll");
            HMODULE uxtheme = GetModuleHandleW(L"uxtheme.dll");
            if (!uxtheme)
                uxtheme = LoadLibraryW(L"uxtheme.dll");

            g_origBeginPaint = reinterpret_cast<PfnBeginPaint>(Proc(user32, "BeginPaint"));
            g_origEndPaint = reinterpret_cast<PfnEndPaint>(Proc(user32, "EndPaint"));
            g_origGetDC = reinterpret_cast<PfnGetDC>(Proc(user32, "GetDC"));
            g_origReleaseDC = reinterpret_cast<PfnReleaseDC>(Proc(user32, "ReleaseDC"));
            g_origExtTextOutW = reinterpret_cast<PfnExtTextOutW>(Proc(gdi32, "ExtTextOutW"));
            g_origDrawTextW = reinterpret_cast<PfnDrawTextW>(Proc(user32, "DrawTextW"));
            g_origDrawTextExW = reinterpret_cast<PfnDrawTextExW>(Proc(user32, "DrawTextExW"));
            g_origTextOutW = reinterpret_cast<PfnTextOutW>(Proc(gdi32, "TextOutW"));
            g_origFillRect = reinterpret_cast<PfnFillRect>(Proc(user32, "FillRect"));
            g_origPatBlt = reinterpret_cast<PfnPatBlt>(Proc(gdi32, "PatBlt"));
            g_origDrawThemeTextEx = reinterpret_cast<PfnDrawThemeTextEx>(Proc(uxtheme, "DrawThemeTextEx"));
            g_origSetBkColor = reinterpret_cast<PfnSetBkColor>(Proc(gdi32, "SetBkColor"));
            g_origBitBlt = reinterpret_cast<PfnBitBlt>(Proc(gdi32, "BitBlt"));
            g_origStretchBlt = reinterpret_cast<PfnStretchBlt>(Proc(gdi32, "StretchBlt"));
            g_origAlphaBlend = reinterpret_cast<PfnAlphaBlend>(Proc(msimg32, "AlphaBlend"));
            g_origTransparentBlt = reinterpret_cast<PfnTransparentBlt>(Proc(msimg32, "TransparentBlt"));
            g_origStretchDIBits = reinterpret_cast<PfnStretchDIBits>(Proc(gdi32, "StretchDIBits"));
            g_origDrawFrameControl = reinterpret_cast<PfnDrawFrameControl>(Proc(user32, "DrawFrameControl"));
            g_origDrawEdge = reinterpret_cast<PfnDrawEdge>(Proc(user32, "DrawEdge"));
            g_origDrawIconEx = reinterpret_cast<PfnDrawIconEx>(Proc(user32, "DrawIconEx"));
            g_origGradientFill = reinterpret_cast<PfnGradientFill>(Proc(msimg32, "GradientFill"));

            if (DetourTransactionBegin() != NO_ERROR)
            {
                DebugLog(DBG_WARNING, L"[GlassCore][PaintTrace] DetourTransactionBegin failed");
                return;
            }

            int index = 0;
            auto attach = [&](auto* original, auto* detour) {
                bool attached = false;
                if (original && *original)
                {
                    attached = DetourAttach(reinterpret_cast<PVOID*>(original),
                                            reinterpret_cast<PVOID>(detour)) == NO_ERROR;
                }
                g_attachedBits[index++] = attached;
            };

            attach(&g_origBeginPaint, &MyBeginPaint);
            attach(&g_origEndPaint, &MyEndPaint);
            attach(&g_origGetDC, &MyGetDC);
            attach(&g_origReleaseDC, &MyReleaseDC);
            attach(&g_origExtTextOutW, &MyExtTextOutW);
            attach(&g_origDrawTextW, &MyDrawTextW);
            attach(&g_origDrawTextExW, &MyDrawTextExW);
            attach(&g_origTextOutW, &MyTextOutW);
            attach(&g_origFillRect, &MyFillRect);
            attach(&g_origPatBlt, &MyPatBlt);
            attach(&g_origDrawThemeTextEx, &MyDrawThemeTextEx);
            attach(&g_origSetBkColor, &MySetBkColor);
            attach(&g_origBitBlt, &MyBitBlt);
            attach(&g_origStretchBlt, &MyStretchBlt);
            attach(&g_origAlphaBlend, &MyAlphaBlend);
            attach(&g_origTransparentBlt, &MyTransparentBlt);
            attach(&g_origStretchDIBits, &MyStretchDIBits);
            attach(&g_origDrawFrameControl, &MyDrawFrameControl);
            attach(&g_origDrawEdge, &MyDrawEdge);
            attach(&g_origDrawIconEx, &MyDrawIconEx);
            attach(&g_origGradientFill, &MyGradientFill);

            if (DetourTransactionCommit() != NO_ERROR)
            {
                for (bool& bit : g_attachedBits)
                    bit = false;
                InterlockedExchange(&g_installed, 0);
                DebugLog(DBG_WARNING, L"[GlassCore][PaintTrace] DetourTransactionCommit failed");
                return;
            }
            {
                int attachedCount = 0;
                for (bool bit : g_attachedBits)
                    if (bit)
                        ++attachedCount;
                DebugLog(DBG_IMPORTANT, L"[GlassCore][PaintTrace] attached=%d/21", attachedCount);
            }
        }

        void DetachAttached() noexcept
        {
            if (InterlockedExchange(&g_installed, 0) == 0)
                return;
            if (DetourTransactionBegin() != NO_ERROR)
                return;

            int index = 0;
            auto detach = [&](auto* original, auto* detour) {
                if (g_attachedBits[index] && original && *original)
                {
                    DetourDetach(reinterpret_cast<PVOID*>(original),
                                 reinterpret_cast<PVOID>(detour));
                }
                ++index;
            };

            detach(&g_origBeginPaint, &MyBeginPaint);
            detach(&g_origEndPaint, &MyEndPaint);
            detach(&g_origGetDC, &MyGetDC);
            detach(&g_origReleaseDC, &MyReleaseDC);
            detach(&g_origExtTextOutW, &MyExtTextOutW);
            detach(&g_origDrawTextW, &MyDrawTextW);
            detach(&g_origDrawTextExW, &MyDrawTextExW);
            detach(&g_origTextOutW, &MyTextOutW);
            detach(&g_origFillRect, &MyFillRect);
            detach(&g_origPatBlt, &MyPatBlt);
            detach(&g_origDrawThemeTextEx, &MyDrawThemeTextEx);
            detach(&g_origSetBkColor, &MySetBkColor);
            detach(&g_origBitBlt, &MyBitBlt);
            detach(&g_origStretchBlt, &MyStretchBlt);
            detach(&g_origAlphaBlend, &MyAlphaBlend);
            detach(&g_origTransparentBlt, &MyTransparentBlt);
            detach(&g_origStretchDIBits, &MyStretchDIBits);
            detach(&g_origDrawFrameControl, &MyDrawFrameControl);
            detach(&g_origDrawEdge, &MyDrawEdge);
            detach(&g_origDrawIconEx, &MyDrawIconEx);
            detach(&g_origGradientFill, &MyGradientFill);

            DetourTransactionCommit();
            for (bool& bit : g_attachedBits)
                bit = false;
        }
    }

    bool EnsureSession() noexcept
    {
        __try
        {
            if (!OpenViewIfNeeded(/*force*/ true))
                return false;

            if (InterlockedCompareExchange(&g_installed, 0, 0) == 0)
            {
                if (InterlockedCompareExchange(&g_installed, 1, 0) == 0)
                    AttachAll();
            }
            return true;
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return false;
        }
    }

    void DetachAll() noexcept
    {
        DetachAttached();
    }

    bool IsRecording() noexcept
    {
        return RecordingNow();
    }

    HWND SessionTargetHwnd() noexcept
    {
        __try
        {
            if (!OpenViewIfNeeded(/*force*/ false))
                return nullptr;
            return reinterpret_cast<HWND>(static_cast<UINT_PTR>(g_view->targetHwnd));
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return nullptr;
        }
    }

    const char* SessionJsonUtf8(DWORD& outBytes) noexcept
    {
        outBytes = 0;
        __try
        {
            if (!OpenViewIfNeeded(/*force*/ false))
                return nullptr;
            const DWORD bytes = g_view->patchJsonBytes;
            if (bytes == 0 || bytes > kGlassPatchSessionJsonBufferBytes)
                return nullptr;
            outBytes = bytes;
            return g_view->patchJsonUtf8;
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            outBytes = 0;
            return nullptr;
        }
    }
}
