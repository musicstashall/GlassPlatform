#include "CorePch.h"

#include <Hooks/PaintTrace.h>

#include <GlassPatchSession.h>
#include <GlassControlKind.h>

#include <detours.h>
#include <intrin.h> // _ReturnAddress в детурах (адрес вызывателя v2)
#include <tlhelp32.h>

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
        thread_local DWORD g_sessionSeq = 0;
        thread_local DWORD g_sessionFromGetDc = 0; // 1 — сессия открыта через GetDC, не BeginPaint
        // PaintTrace и ApiProbe use the same post-order depth contract. The
        // depth is captured while the detour is active, including while the
        // original BeginPaint is executing and invoking another detour.
        thread_local DWORD g_traceCallDepth = 0;
        volatile LONG g_paintSessionSeq = 0;

        DWORD CurrentTraceCallDepth() noexcept
        {
            return g_traceCallDepth > 0 ? g_traceCallDepth - 1 : 0;
        }

        void DbgInc(DWORD index) noexcept
        {
            if (g_view && index < kGlassPatchTraceDbgCapacity)
            {
                (void)InterlockedIncrement(
                    reinterpret_cast<volatile LONG*>(&g_view->traceDbg[index]));
            }
        }

        enum class DcKind : DWORD { Paint, GetDC, CompatDC };

        struct DcEntry
        {
            DcKind kind = DcKind::Paint;
            HDC hdc = nullptr;
            HWND hwnd = nullptr;
            DWORD callDepth = 0;
        };
        thread_local DcEntry g_dcStack[64] = {};
        thread_local int g_dcCount = 0;

        // BeginPaint/GetDC can invoke another detour before returning. Keep a
        // pending owner so calls made inside that original call are not lost
        // merely because the returned HDC has not been pushed yet.
        thread_local HWND g_pendingOwners[64] = {};
        thread_local int g_pendingOwnerCount = 0;

        struct PendingOwnerScope
        {
            explicit PendingOwnerScope(HWND hwnd) noexcept
            {
                if (hwnd && g_pendingOwnerCount < 64)
                {
                    g_pendingOwners[g_pendingOwnerCount++] = hwnd;
                    pushed = true;
                }
            }
            ~PendingOwnerScope() noexcept
            {
                if (pushed)
                    --g_pendingOwnerCount;
            }
            PendingOwnerScope(const PendingOwnerScope&) = delete;
            PendingOwnerScope& operator=(const PendingOwnerScope&) = delete;
            bool pushed = false;
        };

        [[nodiscard]] HWND PendingOwner() noexcept
        {
            return g_pendingOwnerCount > 0 ? g_pendingOwners[g_pendingOwnerCount - 1] : nullptr;
        }

        void RemoveDcAt(int index) noexcept
        {
            for (int j = index + 1; j < g_dcCount; ++j)
                g_dcStack[j - 1] = g_dcStack[j];
            --g_dcCount;
        }

        void PushDc(DcKind kind, HDC hdc, HWND hwnd) noexcept
        {
            if (!hdc || !hwnd || g_dcCount >= 64)
                return;
            const DWORD callDepth = CurrentTraceCallDepth();
            // Equal depth means sequential HDC reuse, not a nested opener.
            // Different depths are retained: post-order recording can insert
            // an inner opener before its outer opener.
            for (int i = g_dcCount - 1; i >= 0; --i)
            {
                if (g_dcStack[i].hdc == hdc && g_dcStack[i].kind == kind &&
                    g_dcStack[i].callDepth == callDepth)
                {
                    RemoveDcAt(i);
                    break;
                }
            }
            g_dcStack[g_dcCount++] = { kind, hdc, hwnd, callDepth };
        }

        void PopDc(HDC hdc, DcKind kind, DWORD callDepth) noexcept
        {
            int matched = -1;
            int matchingCount = 0;
            // Exact depth disambiguates nested sessions sharing an HDC. A
            // single candidate is also safe when a caller closes a session
            // from a different detour depth; multiple ambiguous candidates
            // are left active and reported by Studio instead of mispaired.
            for (int i = g_dcCount - 1; i >= 0; --i)
            {
                if (g_dcStack[i].hdc != hdc || g_dcStack[i].kind != kind)
                    continue;
                ++matchingCount;
                if (g_dcStack[i].callDepth == callDepth)
                {
                    matched = i;
                    break;
                }
            }
            if (matched < 0 && matchingCount == 1)
            {
                for (int i = g_dcCount - 1; i >= 0; --i)
                {
                    if (g_dcStack[i].hdc == hdc && g_dcStack[i].kind == kind)
                    {
                        matched = i;
                        break;
                    }
                }
            }
            if (matched >= 0)
                RemoveDcAt(matched);
        }

        [[nodiscard]] HWND HwndForDc(HDC hdc) noexcept
        {
            int matched = -1;
            for (int i = g_dcCount - 1; i >= 0; --i)
            {
                if (g_dcStack[i].hdc == hdc &&
                    (matched < 0 || g_dcStack[i].callDepth > g_dcStack[matched].callDepth))
                    matched = i;
            }
            return matched >= 0 ? g_dcStack[matched].hwnd : nullptr;
        }

        [[nodiscard]] HWND TopDcHwnd() noexcept
        {
            int matched = -1;
            for (int i = g_dcCount - 1; i >= 0; --i)
            {
                if (matched < 0 || g_dcStack[i].callDepth > g_dcStack[matched].callDepth)
                    matched = i;
            }
            return matched >= 0 ? g_dcStack[matched].hwnd : nullptr;
        }

        [[nodiscard]] HWND OwnerForDc(HDC hdc) noexcept
        {
            HWND hwnd = HwndForDc(hdc);
            if (!hwnd)
                hwnd = WindowFromDC(hdc);
            if (!hwnd)
                hwnd = PendingOwner();
            if (!hwnd)
                hwnd = TopDcHwnd();
            return hwnd;
        }

        [[nodiscard]] bool RecordingNow() noexcept
        {
            return g_view && g_view->traceEnabled && g_view->targetHwnd != 0;
        }

        // The trace covers the selected window tree, not only the exact HWND
        // and its GUI thread. GDI calls may be made on a worker thread while
        // using a DC owned by one of these windows.
        [[nodiscard]] bool IsTargetOrDescendant(HWND hwnd, HWND target) noexcept
        {
            if (!hwnd || !target)
                return false;
            HWND current = hwnd;
            for (int depth = 0; depth < 32 && current; ++depth)
            {
                if (current == target)
                    return true;
                current = GetParent(current);
            }
            return false;
        }

        // Детали вызова для записи трассы (этап 3, v2): прямоугольник,
        // цвет, часть/состояние темы, адрес возврата вызывателя (берёт сам
        // детур: _ReturnAddress() в хелпере указал бы на GlassCore).
        struct TraceDetails
        {
            const RECT* rect = nullptr;
            DWORD color = 0;
            LONG themePart = 0;
            LONG themeState = 0;
            void* returnAddress = nullptr;
            const wchar_t* text = nullptr; // текст текстового API (буфер детура)
            DWORD textLength = 0;          // исходное число символов текста
            UINT64 rectPointer = 0;        // адрес аргумента RECT* вызывающего
            UINT64 objectHandle = 0;       // hbr у FillRect
        };

        [[nodiscard]] DWORD TextColorOf(HDC hdc) noexcept
        {
            if (!hdc)
                return 0;
            const DWORD c = static_cast<DWORD>(GetTextColor(hdc));
            return c == static_cast<DWORD>(CLR_INVALID) ? 0 : c;
        }

        // Текст текстовых API в запись кольца (v3): не более 255 символов
        // wchar; исходная длина возвращается отдельно (studio помечает
        // обрезку по textLength > длины буфера). Копируем до вызова
        // оригинала: DrawTextEx с DT_MODIFYSTRING модифицирует буфер.
        DWORD CopyTraceTextW(wchar_t* dst, DWORD cap, LPCWSTR src, int count) noexcept
        {
            if (!dst || cap == 0)
                return 0;
            dst[0] = L'\0';
            if (!src)
                return 0;
            const DWORD wanted = count < 0 ? 0xFFFFFFFFu : static_cast<DWORD>(count);
            DWORD copied = 0;
            while (copied + 1 < cap && copied < wanted && src[copied] != L'\0')
            {
                dst[copied] = src[copied];
                ++copied;
            }
            dst[copied] = L'\0';
            return count < 0 ? static_cast<DWORD>(wcslen(src)) : wanted;
        }


        [[nodiscard]] DWORD SolidBrushColor(HBRUSH brush) noexcept
        {
            LOGBRUSH lb{};
            return brush && GetObjectW(brush, sizeof(lb), &lb) && lb.lbStyle == BS_SOLID
                       ? static_cast<DWORD>(lb.lbColor)
                       : 0;
        }

        void Record(DWORD apiId, HWND hwnd, const TraceDetails& d = {}, HDC hdc = nullptr) noexcept
        {
            if (g_inRecord)
            {
                DbgInc(kGlassPatchTraceDbgReentry);
                return;
            }
            if (!hwnd)
                return;
            if (!RecordingNow())
            {
                // Счётчик — только аномалия «трасса включена, но цель не задана»;
                // обычный выключенный режим горячий путь не трогаем.
                if (g_view && g_view->traceEnabled && !g_view->targetHwnd)
                    DbgInc(kGlassPatchTraceDbgDisabled);
                return;
            }
            GlassPatchSession* view = g_view;
            const HWND target = reinterpret_cast<HWND>(static_cast<UINT_PTR>(view->targetHwnd));
            if (!IsTargetOrDescendant(hwnd, target))
            {
                DbgInc(kGlassPatchTraceDbgHwndMismatch);
                return;
            }
            // GetWindowThreadProcessId returns the window thread as its return
            // value and the process id through the out parameter. The trace is
            // process-scoped: a worker thread can legitimately paint a target
            // descendant DC.
            DWORD ownerProcess = 0;
            (void)GetWindowThreadProcessId(hwnd, &ownerProcess);
            if (ownerProcess != GetCurrentProcessId())
            {
                // Keep the existing diagnostic slot index for layout/log
                // compatibility; its meaning is now a process mismatch.
                DbgInc(kGlassPatchTraceDbgThreadMismatch);
                return;
            }

            g_inRecord = true;
            const DWORD index = static_cast<DWORD>(InterlockedExchangeAdd(
                reinterpret_cast<volatile LONG*>(&view->traceHead), 1) %
                static_cast<LONG>(kGlassPatchSessionTraceCapacity));
            GlassPatchSessionTraceEntry& entry = view->trace[index];
            entry.apiId = apiId;
            entry.threadId = GetCurrentThreadId();
            entry.hwnd = reinterpret_cast<UINT64>(hwnd);
            entry.tick64 = GetTickCount64();
            if (d.rect)
            {
                entry.rectLeft = d.rect->left;
                entry.rectTop = d.rect->top;
                entry.rectRight = d.rect->right;
                entry.rectBottom = d.rect->bottom;
            }
            else
            {
                // Слот кольца переиспользуется: без обнуления студия видела
                // прямоугольник прошлого круга записи.
                entry.rectLeft = entry.rectTop = entry.rectRight = entry.rectBottom = 0;
            }
            entry.color = d.color;
            entry.themePart = d.themePart;
            entry.themeState = d.themeState;
            entry.callerModuleBase = 0;
            entry.reserved0 = 0; // caller offset (этап 2-lite)
            // DC вызова обязателен для восстановления вложенных сессий.
            // RecordForDc передаёт его для обычных GDI-вызовов, а session
            // hooks — для BeginPaint/EndPaint/GetDC/ReleaseDC.
            entry.hdc = reinterpret_cast<UINT64>(hdc);
            entry.returnValue = 0; // PaintTrace возвращаемое значение не собирает
            entry.rectPointer = d.rectPointer;
            entry.objectHandle = d.objectHandle;
            // Хвост «до вызова» (v6) заполняет только ApiProbe: слот кольца
            // переиспользуется, поэтому здесь он обнуляется всегда, иначе
            // запись PaintTrace унаследовала бы чужие значения «до».
            entry.pre0 = 0;
            entry.pre1 = 0;
            entry.arg0 = 0;
            entry.preFlags = 0;
            // Класс темы (v7) пишет только ApiProbe из недокументированного
            // GetThemeClass; запись PaintTrace слот не наследует.
            entry.themeClass[0] = L'\0';
            entry.text[0] = L'\0';
            entry.textLength = 0;
            if (d.text && d.textLength > 0)
            {
                const DWORD cap = static_cast<DWORD>(_countof(entry.text));
                DWORD copied = 0;
                while (copied + 1 < cap && d.text[copied] != L'\0')
                {
                    entry.text[copied] = d.text[copied];
                    ++copied;
                }
                entry.text[copied] = L'\0';
                entry.textLength = d.textLength;
            }
            if (d.returnAddress)
            {
                HMODULE mod = nullptr;
                if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                                           GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                                       reinterpret_cast<LPCWSTR>(d.returnAddress), &mod))
                {
                    entry.callerModuleBase = reinterpret_cast<UINT64>(mod);
                    const auto offset = static_cast<DWORD>(
                        reinterpret_cast<UINT_PTR>(d.returnAddress) - reinterpret_cast<UINT_PTR>(mod));
                    entry.reserved0 = offset;
                }
            }
            // bit0: окно распознано/подключено штатным путём платформы
            // (маркер GlassControlKind) — вердикт студии отличает его от
            // «рисования мимо платформы» (GDI+/Direct2D/буферы). Bits 3 and
            // 28..31 carry the same post-order detour depth as ApiProbe.
            const DWORD callDepth = CurrentTraceCallDepth();
            entry.reserved1 = (GlassShared::GlassGetWindowKind(hwnd) != GlassShared::GlassControlKind::None
                                   ? 1u
                                   : 0u) |
                              ((g_sessionFromGetDc & 1u) << 1) |
                              kGlassPatchTraceDepthFlag |
                              ((g_sessionSeq & 0x00FFFFFFu) << 4) |
                              ((callDepth & kGlassPatchTraceDepthMask) << kGlassPatchTraceDepthShift);
            (void)InterlockedIncrement(reinterpret_cast<volatile LONG*>(&view->traceCount));
            DbgInc(kGlassPatchTraceDbgRecorded);
            g_inRecord = false;
            // Никакого DebugLog из детура: лог-клиент берёт свои блокировки,
            // а поток внутри хука в момент транзакции Detours может быть
            // приостановлен с этими блокировками — дренаж/снятие тогда
            // ждут вечно и процесс выглядит зависшим.
        }

        void RecordForDc(DWORD apiId, HDC hdc, const TraceDetails& d = {}) noexcept
        {
            if (!RecordingNow())
                return;
            const HWND hwnd = OwnerForDc(hdc);
            if (hwnd)
                Record(apiId, hwnd, d, hdc);
            else
                DbgInc(kGlassPatchTraceDbgNoDcOwner);
        }

        // Capture details at hook entry, but emit the ring entry from the
        // destructor after the original API returns. Every use is constructed
        // after HookScope, so destruction runs before the depth/g_inHook
        // decrement and DetachAll still waits for the record. This makes
        // PaintTrace post-order like ApiProbe: a child invoked by the original
        // is written before its parent, and depth reconstructs the hierarchy.
        class DeferredRecordForDc
        {
        public:
            DeferredRecordForDc(DWORD apiId, HDC hdc, const TraceDetails& d) noexcept
                : apiId_(apiId), hdc_(hdc), details_(d)
            {
                if (d.rect)
                {
                    rect_ = *d.rect;
                    details_.rect = &rect_;
                }
                if (d.text && d.textLength > 0)
                {
                    // Текст копируем в член объекта: deferred-запись живёт
                    // до выхода детура, а буфер вызывающего — тем более;
                    // копия страхует от повторного использования буфера.
                    DWORD copied = 0;
                    while (copied + 1 < _countof(text_) && d.text[copied] != L'\0')
                    {
                        text_[copied] = d.text[copied];
                        ++copied;
                    }
                    text_[copied] = L'\0';
                    details_.text = text_;
                    details_.textLength = d.textLength;
                }
            }
            ~DeferredRecordForDc() noexcept
            {
                RecordForDc(apiId_, hdc_, details_);
            }
            DeferredRecordForDc(const DeferredRecordForDc&) = delete;
            DeferredRecordForDc& operator=(const DeferredRecordForDc&) = delete;

        private:
            DWORD apiId_;
            HDC hdc_;
            TraceDetails details_;
            RECT rect_{};
            wchar_t text_[256] = {};
        };

        // ── Типы и оригиналы ──────────────────────────────────────────────────
        // Типы оригиналов — только decltype(&::Api). Ручные сигнатуры дважды
        // расходились с настоящими прототипами (DrawThemeTextEx: 9 параметров,
        // HTHEME первым; StretchDIBits: пропущен lpBits) и роняли целевые
        // процессы. Шаблонный AttachOne ниже требует совпадения типа детура
        // с decltype-оригиналом на этапе компиляции.
        using PfnBeginPaint = decltype(&::BeginPaint);
        using PfnEndPaint = decltype(&::EndPaint);
        using PfnGetDC = decltype(&::GetDC);
        using PfnGetDCEx = decltype(&::GetDCEx);
        using PfnReleaseDC = decltype(&::ReleaseDC);
        using PfnExtTextOutW = decltype(&::ExtTextOutW);
        using PfnDrawTextW = decltype(&::DrawTextW);
        using PfnDrawTextExW = decltype(&::DrawTextExW);
        using PfnTextOutW = decltype(&::TextOutW);
        using PfnFillRect = decltype(&::FillRect);
        using PfnPatBlt = decltype(&::PatBlt);
        using PfnDrawThemeTextEx = decltype(&::DrawThemeTextEx);
        using PfnSetBkColor = decltype(&::SetBkColor);
        using PfnBitBlt = decltype(&::BitBlt);
        using PfnStretchBlt = decltype(&::StretchBlt);
        using PfnAlphaBlend = decltype(&::AlphaBlend);
        using PfnTransparentBlt = decltype(&::TransparentBlt);
        using PfnStretchDIBits = decltype(&::StretchDIBits);
        using PfnDrawFrameControl = decltype(&::DrawFrameControl);
        using PfnDrawEdge = decltype(&::DrawEdge);
        using PfnDrawIconEx = decltype(&::DrawIconEx);
        using PfnGradientFill = decltype(&::GradientFill);
        using PfnDrawThemeBackground = decltype(&::DrawThemeBackground);
        using PfnDrawThemeBackgroundEx = decltype(&::DrawThemeBackgroundEx);

        PfnBeginPaint g_origBeginPaint = nullptr;
        PfnEndPaint g_origEndPaint = nullptr;
        PfnGetDC g_origGetDC = nullptr;
        PfnGetDCEx g_origGetDCEx = nullptr;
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
        PfnDrawThemeBackground g_origDrawThemeBackground = nullptr;
        PfnDrawThemeBackgroundEx g_origDrawThemeBackgroundEx = nullptr;
        using PfnCreateCompatibleDC = decltype(&::CreateCompatibleDC);
        using PfnDeleteDC = decltype(&::DeleteDC);
        PfnCreateCompatibleDC g_origCreateCompatibleDC = nullptr;
        PfnDeleteDC g_origDeleteDC = nullptr;

        bool g_attachedBits[26] = {};

        // Число активных вызовов хуков на всех потоках. DetachAll ждёт нуля
        // перед возвратом, чтобы вызывающий мог выгрузить GlassCore, не
        // оставив исполняющийся код хуков в выгружаемом модуле.
        volatile LONG g_inHook = 0;
        // Detours 4.0.1 НЕ дублирует HANDLE в DetourUpdateThread (хранение
        // verbatim; Commit резюмирует по нашему значению). Хэндлы потоков НЕ
        // закрываем до конца транзакции — иначе ResumeThread бьёт в мёртвый
        // хэндл и потоки цели остаются подвешенными навсегда (лог Probe 87180,
        // bodies=0; та же причина пустой сессионной трассы 13:13).
        HANDLE g_updThreadHandles[512]{};
        DWORD g_updThreadCount = 0;

        void CloseUpdatedThreadHandles() noexcept
        {
            for (DWORD i = 0; i < g_updThreadCount; ++i)
                CloseHandle(g_updThreadHandles[i]);
            g_updThreadCount = 0;
        }

        struct HookScope
        {
            HookScope() noexcept
            {
                InterlockedIncrement(&g_inHook);
                ++g_traceCallDepth;
            }
            ~HookScope() noexcept
            {
                --g_traceCallDepth;
                InterlockedDecrement(&g_inHook);
            }
            HookScope(const HookScope&) = delete;
            HookScope& operator=(const HookScope&) = delete;
        };

        HDC WINAPI MyBeginPaint(HWND hwnd, LPPAINTSTRUCT ps)
        {
            HookScope hookScope;
            PendingOwnerScope pendingOwner(hwnd);
            HDC hdc = g_origBeginPaint(hwnd, ps);
            if (hdc)
            {
                if (RecordingNow())
                {
                    g_sessionSeq = static_cast<DWORD>(
                        InterlockedIncrement(&g_paintSessionSeq));
                    g_sessionFromGetDc = 0;
                    DbgInc(kGlassPatchTraceDbgBeginPaint);
                }
                PushDc(DcKind::Paint, hdc, hwnd);
                Record(GlassPatchTraceBeginPaint, hwnd,
                       { ps ? &ps->rcPaint : nullptr, 0, 0,
                         ps ? ((ps->fErase ? 1 : 0) | (ps->fIncUpdate ? 2 : 0)) : 0,
                         _ReturnAddress(), nullptr, 0,
                         ps ? reinterpret_cast<UINT64>(&ps->rcPaint) : 0, 0 }, hdc);
            }
            return hdc;
        }

        BOOL WINAPI MyEndPaint(HWND hwnd, const PAINTSTRUCT* ps)
        {
            HookScope hookScope;
            const HDC hdc = ps ? ps->hdc : nullptr;
            RECT paintRect{};
            if (ps)
                paintRect = ps->rcPaint;
            const BOOL result = g_origEndPaint(hwnd, ps);
            g_sessionFromGetDc = 0;
            if (hdc)
                PopDc(hdc, DcKind::Paint, CurrentTraceCallDepth());
            Record(GlassPatchTraceEndPaint, hwnd,
                   { ps ? &paintRect : nullptr, 0, 0, 0, _ReturnAddress() }, hdc);
            return result;
        }

        HDC WINAPI MyGetDC(HWND hwnd)
        {
            HookScope hookScope;
            PendingOwnerScope pendingOwner(hwnd);
            HDC hdc = g_origGetDC(hwnd);
            if (hdc && hwnd)
            {
                if (RecordingNow())
                {
                    // GetDC тоже открывает paint-сессию: рисование вне
                    // BeginPaint (WM_PAINT через GetDC, фоновые потоки)
                    // иначе получало чужой/нулевой id сессии.
                    g_sessionSeq = static_cast<DWORD>(
                        InterlockedIncrement(&g_paintSessionSeq));
                    g_sessionFromGetDc = 1;
                    DbgInc(kGlassPatchTraceDbgGetDc);
                }
                PushDc(DcKind::GetDC, hdc, hwnd);
                Record(GlassPatchTraceGetDC, hwnd, { nullptr, 0, 0, 0, _ReturnAddress() }, hdc);
            }
            return hdc;
        }

        HDC WINAPI MyGetDCEx(HWND hwnd, HRGN hrgnClip, DWORD flags)
        {
            HookScope hookScope;
            PendingOwnerScope pendingOwner(hwnd);
            HDC hdc = g_origGetDCEx(hwnd, hrgnClip, flags);
            if (hdc && hwnd)
            {
                if (RecordingNow())
                {
                    // GetDCEx открывает ту же GetDC-сессию, что и GetDC:
                    // скролл/неклиентская отрисовка получает DC именно так
                    // (DCX_*), а ReleaseDC без этого opener выглядел
                    // закрывателем без пары.
                    g_sessionSeq = static_cast<DWORD>(
                        InterlockedIncrement(&g_paintSessionSeq));
                    g_sessionFromGetDc = 1;
                    DbgInc(kGlassPatchTraceDbgGetDc);
                }
                PushDc(DcKind::GetDC, hdc, hwnd);
                Record(GlassPatchTraceGetDCEx, hwnd, { nullptr, 0, 0, 0, _ReturnAddress() }, hdc);
            }
            return hdc;
        }

        int WINAPI MyReleaseDC(HWND hwnd, HDC hdc)
        {
            HookScope hookScope;
            const int result = g_origReleaseDC(hwnd, hdc);
            if (g_sessionFromGetDc)
                g_sessionFromGetDc = 0;
            PopDc(hdc, DcKind::GetDC, CurrentTraceCallDepth());
            Record(GlassPatchTraceReleaseDC, hwnd, { nullptr, 0, 0, 0, _ReturnAddress() }, hdc);
            return result;
        }

        HDC WINAPI MyCreateCompatibleDC(HDC hdc)
        {
            HookScope hookScope;
            HDC out = g_origCreateCompatibleDC(hdc);
            if (out)
            {
                const HWND host = OwnerForDc(hdc);
                if (host)
                {
                    PushDc(DcKind::CompatDC, out, host);
                    Record(GlassPatchTraceCreateCompatibleDC, host,
                           { nullptr, 0, 0, 0, _ReturnAddress() }, out);
                }
            }
            return out;
        }

        BOOL WINAPI MyDeleteDC(HDC hDC)
        {
            HookScope hookScope;
            // Окно — до вызова оригинала: после удаления DC не к какому
            // окну не привязан, а PopDc уберёт его из стека.
            const HWND host = OwnerForDc(hDC);
            const BOOL r = g_origDeleteDC(hDC);
            PopDc(hDC, DcKind::CompatDC, CurrentTraceCallDepth());
            if (host)
                Record(GlassPatchTraceDeleteDC, host,
                       { nullptr, 0, 0, 0, _ReturnAddress() }, hDC);
            return r;
        }

        BOOL WINAPI MyExtTextOutW(HDC hdc, int x, int y, UINT opt, const RECT* lpr,
                                  LPCWSTR s, UINT c, const INT* dx)
        {
            HookScope hookScope;
            // themePart-слот для text-out API хранит флаги вызова (opt): студия
            // показывает их развёрнутыми именами — по ним ставят условия патча.
            wchar_t traceText[256] = {};
            const DWORD traceTextLength = RecordingNow() ? CopyTraceTextW(traceText, _countof(traceText), s, static_cast<int>(c)) : 0;
            DeferredRecordForDc deferredRecord(GlassPatchTraceExtTextOutW, hdc, { lpr, TextColorOf(hdc), static_cast<LONG>(opt), 0, _ReturnAddress(), traceTextLength ? traceText : nullptr, traceTextLength, reinterpret_cast<UINT64>(lpr) });
            return g_origExtTextOutW(hdc, x, y, opt, lpr, s, c, dx);
        }

        int WINAPI MyDrawTextW(HDC hdc, LPCWSTR text, int count, LPRECT rect, UINT format)
        {
            HookScope hookScope;
            wchar_t traceText[256] = {};
            const DWORD traceTextLength = RecordingNow() ? CopyTraceTextW(traceText, _countof(traceText), text, count) : 0;
            DeferredRecordForDc deferredRecord(GlassPatchTraceDrawTextW, hdc, { rect, TextColorOf(hdc), static_cast<LONG>(format), 0, _ReturnAddress(), traceTextLength ? traceText : nullptr, traceTextLength, reinterpret_cast<UINT64>(rect) });
            return g_origDrawTextW(hdc, text, count, rect, format);
        }

        int WINAPI MyDrawTextExW(HDC hdc, LPWSTR text, int count, LPRECT rect, UINT format,
                                 DRAWTEXTPARAMS* params)
        {
            HookScope hookScope;
            wchar_t traceText[256] = {};
            const DWORD traceTextLength = RecordingNow() ? CopyTraceTextW(traceText, _countof(traceText), text, count) : 0;
            DeferredRecordForDc deferredRecord(GlassPatchTraceDrawTextExW, hdc, { rect, TextColorOf(hdc), static_cast<LONG>(format), 0, _ReturnAddress(), traceTextLength ? traceText : nullptr, traceTextLength, reinterpret_cast<UINT64>(rect) });
            return g_origDrawTextExW(hdc, text, count, rect, format, params);
        }

        BOOL WINAPI MyTextOutW(HDC hdc, int x, int y, LPCWSTR text, int count)
        {
            HookScope hookScope;
            const RECT pt{x, y, x, y};
            wchar_t traceText[256] = {};
            const DWORD traceTextLength = RecordingNow() ? CopyTraceTextW(traceText, _countof(traceText), text, count) : 0;
            DeferredRecordForDc deferredRecord(GlassPatchTraceTextOutW, hdc, { &pt, TextColorOf(hdc), 0, 0, _ReturnAddress(), traceTextLength ? traceText : nullptr, traceTextLength });
            return g_origTextOutW(hdc, x, y, text, count);
        }

        int WINAPI MyFillRect(HDC hdc, const RECT* rect, HBRUSH brush)
        {
            HookScope hookScope;
            DeferredRecordForDc deferredRecord(GlassPatchTraceFillRect, hdc, { rect, SolidBrushColor(brush), 0, 0, _ReturnAddress(), nullptr, 0, reinterpret_cast<UINT64>(rect), reinterpret_cast<UINT64>(brush) });
            return g_origFillRect(hdc, rect, brush);
        }

        BOOL WINAPI MyPatBlt(HDC hdc, int x, int y, int w, int h, DWORD rop)
        {
            HookScope hookScope;
            const RECT pr{x, y, x + w, y + h};
            DeferredRecordForDc deferredRecord(GlassPatchTracePatBlt, hdc,
                { &pr, 0, static_cast<LONG>(rop), 0, _ReturnAddress() });
            return g_origPatBlt(hdc, x, y, w, h, rop);
        }

        HRESULT WINAPI MyDrawThemeTextEx(HTHEME theme, HDC hdc, int partId, int stateId,
                                         LPCWSTR text, int textLen, DWORD textFlags,
                                         LPRECT rect, const DTTOPTS* options)
        {
            HookScope hookScope;
            wchar_t traceText[256] = {};
            const DWORD traceTextLength = RecordingNow() ? CopyTraceTextW(traceText, _countof(traceText), text, textLen) : 0;
            DeferredRecordForDc deferredRecord(GlassPatchTraceDrawThemeTextEx, hdc, { rect, 0, partId, stateId, _ReturnAddress(), traceTextLength ? traceText : nullptr, traceTextLength, reinterpret_cast<UINT64>(rect) });
            return g_origDrawThemeTextEx(theme, hdc, partId, stateId, text, textLen, textFlags, rect, options);
        }

        COLORREF WINAPI MySetBkColor(HDC hdc, COLORREF color)
        {
            HookScope hookScope;
            DeferredRecordForDc deferredRecord(GlassPatchTraceSetBkColor, hdc, { nullptr, static_cast<DWORD>(color), 0, 0, _ReturnAddress() });
            return g_origSetBkColor(hdc, color);
        }

        BOOL WINAPI MyBitBlt(HDC hdc, int x, int y, int w, int h, HDC src, int sx, int sy, DWORD rop)
        {
            HookScope hookScope;
            const RECT br{x, y, x + w, y + h};
            DeferredRecordForDc deferredRecord(GlassPatchTraceBitBlt, hdc, { &br, 0, static_cast<LONG>(rop), 0, _ReturnAddress() });
            return g_origBitBlt(hdc, x, y, w, h, src, sx, sy, rop);
        }

        BOOL WINAPI MyStretchBlt(HDC hdc, int x, int y, int w, int h,
                                 HDC src, int sx, int sy, int sw, int sh, DWORD rop)
        {
            HookScope hookScope;
            const RECT sr{x, y, x + w, y + h};
            DeferredRecordForDc deferredRecord(GlassPatchTraceStretchBlt, hdc, { &sr, 0, static_cast<LONG>(rop), 0, _ReturnAddress() });
            return g_origStretchBlt(hdc, x, y, w, h, src, sx, sy, sw, sh, rop);
        }

        BOOL WINAPI MyAlphaBlend(HDC hdc, int x, int y, int w, int h,
                                 HDC src, int sx, int sy, int sw, int sh, BLENDFUNCTION blend)
        {
            HookScope hookScope;
            const RECT ar{x, y, x + w, y + h};
            DeferredRecordForDc deferredRecord(GlassPatchTraceAlphaBlend, hdc, { &ar, 0, 0, 0, _ReturnAddress() });
            return g_origAlphaBlend(hdc, x, y, w, h, src, sx, sy, sw, sh, blend);
        }

        BOOL WINAPI MyTransparentBlt(HDC hdc, int x, int y, int w, int h,
                                     HDC src, int sx, int sy, int sw, int sh, UINT colorKey)
        {
            HookScope hookScope;
            const RECT tr{x, y, x + w, y + h};
            DeferredRecordForDc deferredRecord(GlassPatchTraceTransparentBlt, hdc, { &tr, 0, 0, 0, _ReturnAddress() });
            return g_origTransparentBlt(hdc, x, y, w, h, src, sx, sy, sw, sh, colorKey);
        }

        int WINAPI MyStretchDIBits(HDC hdc, int xDest, int yDest, int wDest, int hDest,
                                   int xSrc, int ySrc, int wSrc, int hSrc,
                                   const VOID* bits, const BITMAPINFO* info, UINT usage, DWORD rop)
        {
            HookScope hookScope;
            const RECT dr{xDest, yDest, xDest + wDest, yDest + hDest};
            DeferredRecordForDc deferredRecord(GlassPatchTraceStretchDIBits, hdc, { &dr, 0, 0, 0, _ReturnAddress() });
            return g_origStretchDIBits(hdc, xDest, yDest, wDest, hDest,
                                       xSrc, ySrc, wSrc, hSrc, bits, info, usage, rop);
        }

        BOOL WINAPI MyDrawFrameControl(HDC hdc, LPRECT rect, UINT type, UINT state)
        {
            HookScope hookScope;
            DeferredRecordForDc deferredRecord(GlassPatchTraceDrawFrameControl, hdc,
                { rect, 0, 0, static_cast<LONG>(state), _ReturnAddress() });
            return g_origDrawFrameControl(hdc, rect, type, state);
        }

        BOOL WINAPI MyDrawEdge(HDC hdc, LPRECT rect, UINT edge, UINT flags)
        {
            HookScope hookScope;
            DeferredRecordForDc deferredRecord(GlassPatchTraceDrawEdge, hdc, { rect, 0, 0, 0, _ReturnAddress() });
            return g_origDrawEdge(hdc, rect, edge, flags);
        }

        BOOL WINAPI MyDrawIconEx(HDC hdc, int x, int y, HICON icon, int w, int h,
                                 UINT step, HBRUSH brush, UINT flags)
        {
            HookScope hookScope;
            const RECT ir{x, y, x + w, y + h};
            DeferredRecordForDc deferredRecord(GlassPatchTraceDrawIconEx, hdc, { &ir, 0, 0, 0, _ReturnAddress() });
            return g_origDrawIconEx(hdc, x, y, icon, w, h, step, brush, flags);
        }

        BOOL WINAPI MyGradientFill(HDC hdc, PTRIVERTEX vertices, ULONG count,
                                  PVOID mesh, ULONG meshCount, ULONG mode)
        {
            HookScope hookScope;
            RECT gr{0, 0, 0, 0};
            if (vertices && count)
            {
                const ULONG n = count < 64 ? count : 64;
                gr = { vertices[0].x, vertices[0].y, vertices[0].x, vertices[0].y };
                for (ULONG vi = 1; vi < n; ++vi)
                {
                    if (vertices[vi].x < gr.left) gr.left = vertices[vi].x;
                    if (vertices[vi].y < gr.top) gr.top = vertices[vi].y;
                    if (vertices[vi].x > gr.right) gr.right = vertices[vi].x;
                    if (vertices[vi].y > gr.bottom) gr.bottom = vertices[vi].y;
                }
            }
            DeferredRecordForDc deferredRecord(GlassPatchTraceGradientFill, hdc, { &gr, 0, 0, 0, _ReturnAddress() });
            return g_origGradientFill(hdc, vertices, count, mesh, meshCount, mode);
        }

        HRESULT WINAPI MyDrawThemeBackground(HTHEME theme, HDC hdc, int partId, int stateId,
                                             const RECT* rect, const RECT* clipRect)
        {
            HookScope hookScope;
            DeferredRecordForDc deferredRecord(GlassPatchTraceDrawThemeBackground, hdc, { rect, 0, partId, stateId, _ReturnAddress() });
            return g_origDrawThemeBackground(theme, hdc, partId, stateId, rect, clipRect);
        }

        HRESULT WINAPI MyDrawThemeBackgroundEx(HTHEME theme, HDC hdc, int partId, int stateId,
                                                const RECT* rect, const DTBGOPTS* options)
        {
            HookScope hookScope;
            DeferredRecordForDc deferredRecord(GlassPatchTraceDrawThemeBackgroundEx, hdc, { rect, 0, partId, stateId, _ReturnAddress() });
            return g_origDrawThemeBackgroundEx(theme, hdc, partId, stateId, rect, options);
        }

        [[nodiscard]] FARPROC Proc(HMODULE module, const char* name) noexcept
        {
            HookScope hookScope;
            return module ? GetProcAddress(module, name) : nullptr;
        }

        enum class AttachOutcome
        {
            Absent, // символа нет в DLL — пропускаем, это не ошибка
            Attached,
            Failed,
        };

        // Тип детура обязан совпасть с типом оригинала (decltype(&::Api)):
        // расхождение сигнатур ловится компилятором, а не падением цели.
        template <typename Fn>
        AttachOutcome AttachOne(Fn*& original, Fn* detour) noexcept
        {
            HookScope hookScope;
            if (!original)
                return AttachOutcome::Absent;
            return DetourAttach(reinterpret_cast<PVOID*>(&original),
                                reinterpret_cast<PVOID>(detour)) == NO_ERROR
                       ? AttachOutcome::Attached
                       : AttachOutcome::Failed;
        }

        template <typename Fn>
        bool DetachOne(Fn*& original, Fn* detour) noexcept
        {
            if (!original)
                return true;
            return DetourDetach(reinterpret_cast<PVOID*>(&original),
                                reinterpret_cast<PVOID>(detour)) == NO_ERROR;
        }

        // Внутри транзакции Detours обновить все потоки процесса: UI-поток цели
        // в это время рисует, и без DetourUpdateThread он может исполнить
        // наполовину записанный детур. Идентификаторы собираются ДО первого
        // обновления: между DetourUpdateThread и Commit/Abort нельзя выделять
        // память и брать CRT-блокировки (потоки приостановлены) — только
        // OpenThread/CloseHandle.
        bool UpdateAllThreads() noexcept
        {
            CloseUpdatedThreadHandles();
            HookScope hookScope;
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

            bool ok = DetourUpdateThread(GetCurrentThread()) == NO_ERROR;
            bool loggedFailure = false;
            for (DWORD i = 0; i < count; ++i)
            {
                HANDLE thread = OpenThread(THREAD_SUSPEND_RESUME, FALSE, threadIds[i]);
                if (!thread)
                    continue; // поток уже завершился — обновлять некого
                if (g_updThreadCount < static_cast<DWORD>(_countof(g_updThreadHandles)))
                    g_updThreadHandles[g_updThreadCount++] = thread;
                const LONG err = DetourUpdateThread(thread);
                if (err != NO_ERROR)
                {
                    ok = false;
                    if (!loggedFailure)
                    {
                        loggedFailure = true;
                        DebugLog(DBG_WARNING,
                            L"[GlassCore][PaintTrace] DetourUpdateThread tid=%u failed gle=%ld",
                            threadIds[i], err);
                    }
                }
            }
            return ok;
        }

        bool AttachAttempt() noexcept;

        // Транзакция установки: до 3 попыток. Сбой одной транзакции
        // (поток в transient-состоянии / параллельная транзакция GlassCore)
        // раньше откатывал все 23 детура и трасса молча оставалась пустой.
        void AttachAll() noexcept
        {
            for (int attempt = 1; attempt <= 3; ++attempt)
            {
                if (AttachAttempt())
                    return;
                DebugLog(DBG_WARNING, L"[GlassCore][PaintTrace] attach attempt %d failed", attempt);
                Sleep(50);
            }
            InterlockedExchange(&g_installed, 0);
        }

        bool AttachAttempt() noexcept
        {
            HookScope hookScope;
            HMODULE user32 = GetModuleHandleW(L"user32.dll");
            HMODULE gdi32 = GetModuleHandleW(L"gdi32.dll");
            HMODULE msimg32 = GetModuleHandleW(L"msimg32.dll");
            HMODULE uxtheme = GetModuleHandleW(L"uxtheme.dll");
            if (!uxtheme)
                uxtheme = LoadLibraryW(L"uxtheme.dll");

            g_origBeginPaint = reinterpret_cast<PfnBeginPaint>(Proc(user32, "BeginPaint"));
            g_origEndPaint = reinterpret_cast<PfnEndPaint>(Proc(user32, "EndPaint"));
            g_origGetDC = reinterpret_cast<PfnGetDC>(Proc(user32, "GetDC"));
            g_origGetDCEx = reinterpret_cast<PfnGetDCEx>(Proc(user32, "GetDCEx"));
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
            g_origDrawThemeBackground = reinterpret_cast<PfnDrawThemeBackground>(Proc(uxtheme, "DrawThemeBackground"));
            g_origDrawThemeBackgroundEx = reinterpret_cast<PfnDrawThemeBackgroundEx>(Proc(uxtheme, "DrawThemeBackgroundEx"));
            g_origCreateCompatibleDC = reinterpret_cast<PfnCreateCompatibleDC>(Proc(gdi32, "CreateCompatibleDC"));
            g_origDeleteDC = reinterpret_cast<PfnDeleteDC>(Proc(gdi32, "DeleteDC"));

            if (DetourTransactionBegin() != NO_ERROR)
            {
                DebugLog(DBG_WARNING, L"[GlassCore][PaintTrace] DetourTransactionBegin failed");
                return false;
            }
            if (!UpdateAllThreads())
            {
                DetourTransactionAbort();
                CloseUpdatedThreadHandles();
                DebugLog(DBG_WARNING, L"[GlassCore][PaintTrace] DetourUpdateThread(all) failed, transaction aborted");
                return false;
            }

            int index = 0;
            bool failed = false;
            auto tally = [&](AttachOutcome outcome) {
                g_attachedBits[index++] = outcome == AttachOutcome::Attached;
                if (outcome == AttachOutcome::Failed)
                    failed = true;
            };

            tally(AttachOne(g_origBeginPaint, &MyBeginPaint));
            tally(AttachOne(g_origEndPaint, &MyEndPaint));
            tally(AttachOne(g_origGetDC, &MyGetDC));
            tally(AttachOne(g_origGetDCEx, &MyGetDCEx));
            tally(AttachOne(g_origReleaseDC, &MyReleaseDC));
            tally(AttachOne(g_origExtTextOutW, &MyExtTextOutW));
            tally(AttachOne(g_origDrawTextW, &MyDrawTextW));
            tally(AttachOne(g_origDrawTextExW, &MyDrawTextExW));
            tally(AttachOne(g_origTextOutW, &MyTextOutW));
            tally(AttachOne(g_origFillRect, &MyFillRect));
            tally(AttachOne(g_origPatBlt, &MyPatBlt));
            tally(AttachOne(g_origDrawThemeTextEx, &MyDrawThemeTextEx));
            tally(AttachOne(g_origSetBkColor, &MySetBkColor));
            tally(AttachOne(g_origBitBlt, &MyBitBlt));
            tally(AttachOne(g_origStretchBlt, &MyStretchBlt));
            tally(AttachOne(g_origAlphaBlend, &MyAlphaBlend));
            tally(AttachOne(g_origTransparentBlt, &MyTransparentBlt));
            tally(AttachOne(g_origStretchDIBits, &MyStretchDIBits));
            tally(AttachOne(g_origDrawFrameControl, &MyDrawFrameControl));
            tally(AttachOne(g_origDrawEdge, &MyDrawEdge));
            tally(AttachOne(g_origDrawIconEx, &MyDrawIconEx));
            tally(AttachOne(g_origGradientFill, &MyGradientFill));
            tally(AttachOne(g_origDrawThemeBackground, &MyDrawThemeBackground));
            tally(AttachOne(g_origDrawThemeBackgroundEx, &MyDrawThemeBackgroundEx));
            tally(AttachOne(g_origCreateCompatibleDC, &MyCreateCompatibleDC));
            tally(AttachOne(g_origDeleteDC, &MyDeleteDC));

            // Частичная установка запрещена: полуприменённая цепочка детуров
            // опаснее отсутствующей (см. падения целей). Откатываем всё.
            if (failed)
            {
                DetourTransactionAbort();
                CloseUpdatedThreadHandles();
                for (bool& bit : g_attachedBits)
                    bit = false;
                DebugLog(DBG_WARNING, L"[GlassCore][PaintTrace] attach failed, transaction aborted");
                return false;
            }
            if (DetourTransactionCommit() != NO_ERROR)
            {
                DetourTransactionAbort();
                CloseUpdatedThreadHandles();
                for (bool& bit : g_attachedBits)
                    bit = false;
                DebugLog(DBG_WARNING, L"[GlassCore][PaintTrace] DetourTransactionCommit failed");
                return false;
            }
            CloseUpdatedThreadHandles();
            {
                int attachedCount = 0;
                for (bool bit : g_attachedBits)
                    if (bit)
                        ++attachedCount;
                DebugLog(DBG_IMPORTANT, L"[GlassCore][PaintTrace] attached=%d/26", attachedCount);
            }
            return true;
        }

        void DetachAttached() noexcept
        {
            HookScope hookScope;
            if (InterlockedExchange(&g_installed, 0) == 0)
                return;
            if (DetourTransactionBegin() != NO_ERROR)
            {
                InterlockedExchange(&g_installed, 1);
                DebugLog(DBG_WARNING, L"[GlassCore][PaintTrace] DetourTransactionBegin (detach) failed");
                return;
            }
            if (!UpdateAllThreads())
            {
                DetourTransactionAbort();
                CloseUpdatedThreadHandles();
                InterlockedExchange(&g_installed, 1);
                DebugLog(DBG_WARNING, L"[GlassCore][PaintTrace] DetourUpdateThread(all) (detach) failed, transaction aborted");
                return;
            }

            bool ok = true;
            if (g_attachedBits[0]) ok &= DetachOne(g_origBeginPaint, &MyBeginPaint);
            if (g_attachedBits[1]) ok &= DetachOne(g_origEndPaint, &MyEndPaint);
            if (g_attachedBits[2]) ok &= DetachOne(g_origGetDC, &MyGetDC);
            if (g_attachedBits[3]) ok &= DetachOne(g_origGetDCEx, &MyGetDCEx);
            if (g_attachedBits[4]) ok &= DetachOne(g_origReleaseDC, &MyReleaseDC);
            if (g_attachedBits[5]) ok &= DetachOne(g_origExtTextOutW, &MyExtTextOutW);
            if (g_attachedBits[6]) ok &= DetachOne(g_origDrawTextW, &MyDrawTextW);
            if (g_attachedBits[7]) ok &= DetachOne(g_origDrawTextExW, &MyDrawTextExW);
            if (g_attachedBits[8]) ok &= DetachOne(g_origTextOutW, &MyTextOutW);
            if (g_attachedBits[9]) ok &= DetachOne(g_origFillRect, &MyFillRect);
            if (g_attachedBits[10]) ok &= DetachOne(g_origPatBlt, &MyPatBlt);
            if (g_attachedBits[11]) ok &= DetachOne(g_origDrawThemeTextEx, &MyDrawThemeTextEx);
            if (g_attachedBits[12]) ok &= DetachOne(g_origSetBkColor, &MySetBkColor);
            if (g_attachedBits[13]) ok &= DetachOne(g_origBitBlt, &MyBitBlt);
            if (g_attachedBits[14]) ok &= DetachOne(g_origStretchBlt, &MyStretchBlt);
            if (g_attachedBits[15]) ok &= DetachOne(g_origAlphaBlend, &MyAlphaBlend);
            if (g_attachedBits[16]) ok &= DetachOne(g_origTransparentBlt, &MyTransparentBlt);
            if (g_attachedBits[17]) ok &= DetachOne(g_origStretchDIBits, &MyStretchDIBits);
            if (g_attachedBits[18]) ok &= DetachOne(g_origDrawFrameControl, &MyDrawFrameControl);
            if (g_attachedBits[19]) ok &= DetachOne(g_origDrawEdge, &MyDrawEdge);
            if (g_attachedBits[20]) ok &= DetachOne(g_origDrawIconEx, &MyDrawIconEx);
            if (g_attachedBits[21]) ok &= DetachOne(g_origGradientFill, &MyGradientFill);
            if (g_attachedBits[22]) ok &= DetachOne(g_origDrawThemeBackground, &MyDrawThemeBackground);
            if (g_attachedBits[23]) ok &= DetachOne(g_origDrawThemeBackgroundEx, &MyDrawThemeBackgroundEx);
            if (g_attachedBits[24]) ok &= DetachOne(g_origCreateCompatibleDC, &MyCreateCompatibleDC);
            if (g_attachedBits[25]) ok &= DetachOne(g_origDeleteDC, &MyDeleteDC);

            if (!ok)
            {
                DetourTransactionAbort();
                CloseUpdatedThreadHandles();
                InterlockedExchange(&g_installed, 1);
                DebugLog(DBG_WARNING, L"[GlassCore][PaintTrace] detach failed, transaction aborted");
                return;
            }
            if (DetourTransactionCommit() != NO_ERROR)
            {
                DetourTransactionAbort();
                CloseUpdatedThreadHandles();
                InterlockedExchange(&g_installed, 1);
                DebugLog(DBG_WARNING, L"[GlassCore][PaintTrace] DetourTransactionCommit (detach) failed");
                return;
            }
            CloseUpdatedThreadHandles();
            for (bool& bit : g_attachedBits)
                bit = false;
        }

        // Закрыть представление секции. Вызывать только после дренажа
        // активных хуков: потоки внутри Record() читают g_view.
        void CloseView() noexcept
        {
            if (g_view)
            {
                UnmapViewOfFile(g_view);
                g_view = nullptr;
            }
            if (g_mapping)
            {
                CloseHandle(g_mapping);
                g_mapping = nullptr;
            }
            InterlockedExchange64(&g_lastOpenTryTick, 0);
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
            // Attach не встал (все попытки отказали) — честный отказ:
            // traceEnabled=1 без детуров давал студии пустую трассу без причины.
            return InterlockedCompareExchange(&g_installed, 0, 0) != 0;
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return false;
        }
    }

    void DetachAll() noexcept
    {
        DetachAttached();
        // Дождаться выхода активных вызовов хуков: после DetachAll вызывающий
        // вправе выгрузить GlassCore (Engine shutdown) — исполняющегося кода
        // хуков в выгружаемом модуле остаться не должно. Ожидание ограничено.
        const ULONGLONG deadline = GetTickCount64() + 10000;
        while (InterlockedCompareExchange(&g_inHook, 0, 0) != 0 &&
               GetTickCount64() < deadline)
        {
            Sleep(1);
        }
        if (InterlockedCompareExchange(&g_inHook, 0, 0) != 0)
            DebugLog(DBG_WARNING, L"[GlassCore][PaintTrace] detach drain timeout: hooks still active");
        CloseView();
    }

    bool IsRecording() noexcept
    {
        return RecordingNow();
    }

    bool IsActive() noexcept
    {
        // DetachAttached сбрасывает g_installed до транзакции и восстанавливает
        // его при любой неудаче. Пока транзакция идёт, g_inHook также не даёт
        // ProbeUnload считать образ свободным.
        return InterlockedCompareExchange(&g_installed, 0, 0) != 0 ||
               InterlockedCompareExchange(&g_inHook, 0, 0) != 0;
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
