#include "CorePch.h"

#include <Hooks/ApiProbe.h>

#include <GlassPatchSession.h>
#include <GlassControlKind.h>

#include <detours.h>
#include <intrin.h>
#include <tlhelp32.h>
#include <type_traits>

#include <DebugLog.h>
#include <Helpers/ThemeHelper.h>

// ApiProbe (этап 5, D7): зонд в GlassCore. Detours на API бывшей галереи
// DebugDetourHooks и дополнительных GDI-вызовов + собственные
// детуры-отслеживатели сессий (BeginPaint/EndPaint/GetDC/GetDCEx/
// ReleaseDC/CreateCompatibleDC/DeleteDC). Запись — в кольцо
// GlassPatchSession
// (тот же формат, что PaintTrace), фильтрация по targetHwnd/процессу.
// Работает и при незапущенной платформе (GlassCore_ProbeOnlyInit): только
// ApiProbe, без Hooks::Install, провайдеров и реестра тем.
namespace GlassCore::ApiProbe
{
    namespace
    {
        using namespace GlassShared;

        // Возвращаемое значение вызова в UINT64 для записи кольца:
        // хендлы/указатели — через UINT_PTR, арифметические типы
        // (BOOL/HRESULT/int/COLORREF) — прямым static_cast
        // (reinterpret_cast между целочисленными типами запрещён).
        // Перегрузка для указателей/хендлов (HDC, HBRUSH, ...).
        template <typename T, std::enable_if_t<std::is_pointer_v<T>, int> = 0>
        UINT64 ReturnValueOf(T value) noexcept
        {
            return static_cast<UINT64>(reinterpret_cast<UINT_PTR>(value));
        }

        // Перегрузка для арифметических возвратов (BOOL, HRESULT, int, ...).
        template <typename T, std::enable_if_t<!std::is_pointer_v<T>, int> = 0>
        UINT64 ReturnValueOf(T value) noexcept
        {
            return static_cast<UINT64>(value);
        }

        // Объявление до InstallAll/UninstallAll: определение — у Stop().
        [[nodiscard]] bool ApiEnabled(DWORD apiId) noexcept;

        GlassPatchSession* g_view = nullptr;
        HANDLE g_mapping = nullptr;
        volatile LONG g_installed = 0;
        SRWLOCK g_lifecycleLock = SRWLOCK_INIT;
        struct LifecycleGuard
        {
            LifecycleGuard() noexcept { AcquireSRWLockExclusive(&g_lifecycleLock); }
            ~LifecycleGuard() noexcept { ReleaseSRWLockExclusive(&g_lifecycleLock); }
        };
        // Число потоков, сейчас внутри детуров. Stop() ждёт тишины, прежде
        // чем размонтировать вид и (в ProbeUnload) выгрузить образ:
        // поток, ещё исполняющий код детура, упадёт в размапленный
        // GlassCore.dll (execute fault в unloaded GlassCore.dll).
        volatile LONG g_inDetour = 0;
        // Глубина детуров именно этого потока. Record вызывается после
        // оригинального API, поэтому вложенные вызовы записываются раньше
        // родителя; Studio восстанавливает дерево по этой глубине.
        thread_local DWORD g_traceCallDepth = 0;
        struct DetourGuard
        {
            DetourGuard() noexcept
            {
                InterlockedIncrement(&g_inDetour);
                ++g_traceCallDepth;
            }
            ~DetourGuard() noexcept
            {
                --g_traceCallDepth;
                InterlockedDecrement(&g_inDetour);
            }
        };
        HMODULE g_selfModule = nullptr; // GlassCore.dll: вызовы из движка не записываем

        // ApiProbe uses the same diagnostic tail as PaintTrace. This makes a
        // dropped probe event visible even when the ring is empty.
        void DbgInc(DWORD index) noexcept
        {
            if (g_view && index < kGlassPatchTraceDbgCapacity)
            {
                (void)InterlockedIncrement(
                    reinterpret_cast<volatile LONG*>(&g_view->traceDbg[index]));
            }
        }

        bool OpenViewIfNeeded() noexcept
        {
            if (g_view)
                return g_view->version == kGlassPatchSessionVersion;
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

        enum class SessionKind : DWORD { Paint, GetDC, CompatDC };

        DWORD CurrentTraceCallDepth() noexcept
        {
            return g_traceCallDepth > 0 ? g_traceCallDepth - 1 : 0;
        }

        struct SessionEntry
        {
            SessionKind kind = SessionKind::Paint;
            HDC hdc = nullptr;
            HWND hwnd = nullptr;
            DWORD callDepth = 0;
        };
        thread_local SessionEntry g_stack[64] = {};
        thread_local int g_stackCount = 0;

        // The returned HDC is not available until the original BeginPaint or
        // GetDC returns. Retain its HWND while nested detours execute so their
        // records are not dropped before PushSession.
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

        HWND PendingOwner() noexcept
        {
            return g_pendingOwnerCount > 0 ? g_pendingOwners[g_pendingOwnerCount - 1] : nullptr;
        }

        void RemoveSessionAt(int index) noexcept
        {
            for (int j = index + 1; j < g_stackCount; ++j)
                g_stack[j - 1] = g_stack[j];
            --g_stackCount;
        }

        int TopSessionIndex() noexcept
        {
            int matched = -1;
            for (int i = g_stackCount - 1; i >= 0; --i)
            {
                if (matched < 0 || g_stack[i].callDepth > g_stack[matched].callDepth)
                    matched = i;
            }
            return matched;
        }

        int SessionIndexForDc(HDC hdc) noexcept
        {
            int matched = -1;
            for (int i = g_stackCount - 1; i >= 0; --i)
            {
                if (g_stack[i].hdc == hdc &&
                    (matched < 0 || g_stack[i].callDepth > g_stack[matched].callDepth))
                    matched = i;
            }
            return matched;
        }

        void PushSession(SessionKind kind, HDC hdc, HWND hwnd) noexcept
        {
            if (!hdc || !hwnd)
                return;
            const DWORD callDepth = CurrentTraceCallDepth();
            // A nested opener has a greater depth. Equal depth with the same
            // HDC/kind is stale reuse and must not hide the new session.
            for (int i = g_stackCount - 1; i >= 0; --i)
            {
                if (g_stack[i].hdc == hdc && g_stack[i].kind == kind &&
                    g_stack[i].callDepth == callDepth)
                {
                    RemoveSessionAt(i);
                    break;
                }
            }
            if (g_stackCount >= 64)
                return;
            g_stack[g_stackCount++] = { kind, hdc, hwnd, callDepth };
            ++g_sessionSeq;
        }

        void PopSession(HDC hdc, SessionKind kind, DWORD callDepth) noexcept
        {
            // Openers are recorded after the original returns, so raw
            // insertion order is not invocation order. Prefer the opener at
            // the closer's own depth; if there is only one candidate, it is
            // unambiguous even across detour depths. With multiple candidates
            // and no exact depth, leave the session active as an anomaly.
            int matched = -1;
            int matchingCount = 0;
            for (int i = g_stackCount - 1; i >= 0; --i)
            {
                if (g_stack[i].hdc != hdc || g_stack[i].kind != kind)
                    continue;
                ++matchingCount;
                if (g_stack[i].callDepth == callDepth)
                {
                    matched = i;
                    break;
                }
            }
            if (matched < 0 && matchingCount == 1)
            {
                for (int i = g_stackCount - 1; i >= 0; --i)
                {
                    if (g_stack[i].hdc == hdc && g_stack[i].kind == kind)
                    {
                        matched = i;
                        break;
                    }
                }
            }
            if (matched >= 0)
                RemoveSessionAt(matched);
        }

        HWND HwndForDc(HDC hdc) noexcept
        {
            const int index = SessionIndexForDc(hdc);
            return index >= 0 ? g_stack[index].hwnd : nullptr;
        }

        HWND TopSessionHwnd() noexcept
        {
            const int index = TopSessionIndex();
            return index >= 0 ? g_stack[index].hwnd : nullptr;
        }

        HWND OwnerForDc(HDC hdc) noexcept
        {
            HWND hwnd = HwndForDc(hdc);
            if (!hwnd)
                hwnd = WindowFromDC(hdc);
            if (!hwnd)
                hwnd = PendingOwner();
            if (!hwnd)
                hwnd = TopSessionHwnd();
            return hwnd;
        }

        // DC самой внешней открытой сессии (BeginPaint/GetDC): вызовы без
        // DC в сигнатуре (GetSysColorBrush, GetStockObject, ...) рисуют
        // на основном DC, а не на вложенном CreateCompatibleDC — иначе
        // студия отнесла бы их к последней открытой (совместимой) сессии.
        HDC BaseSessionDc() noexcept
        {
            int matched = -1;
            for (int i = 0; i < g_stackCount; ++i)
            {
                if (matched < 0 || g_stack[i].callDepth < g_stack[matched].callDepth)
                    matched = i;
            }
            return matched >= 0 ? g_stack[matched].hdc : nullptr;
        }

        HDC TopSessionDc() noexcept
        {
            const int index = TopSessionIndex();
            return index >= 0 ? g_stack[index].hdc : nullptr;
        }

        [[nodiscard]] bool RecordingNow() noexcept
        {
            // g_installed сбрасывается до DetourTransactionBegin в Stop().
            // Детур, вошедший во время detach, не должен заново включать
            // запись в кольцо; дренаж g_inDetour защищает его код до unmap.
            return InterlockedCompareExchange(&g_installed, 0, 0) != 0 &&
                   g_view && g_view->traceEnabled && g_view->targetHwnd != 0;
        }

        DWORD SolidBrushColor(HBRUSH brush) noexcept
        {
            LOGBRUSH lb{};
            return brush && GetObjectW(brush, sizeof(lb), &lb) && lb.lbStyle == BS_SOLID
                       ? static_cast<DWORD>(lb.lbColor)
                       : 0;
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

        DWORD CopyTraceTextA(wchar_t* dst, DWORD cap, LPCSTR src, int count) noexcept
        {
            if (!dst || cap == 0)
                return 0;
            dst[0] = L'\0';
            if (!src)
                return 0;
            DWORD original = count < 0 ? 0 : static_cast<DWORD>(count);
            if (count < 0)
                original = static_cast<DWORD>(strlen(src));
            const int written = MultiByteToWideChar(CP_ACP, 0, src, count,
                                                    dst, static_cast<int>(cap));
            if (written > 0)
                dst[(static_cast<DWORD>(written) < cap ? static_cast<DWORD>(written) : cap - 1)] = L'\0';
            return original;
        }


        // Цель трассы — окно и его потомки: Repaint(hwnd) с
        // RDW_ALLCHILDREN перерисовывает всё дерево, а Record раньше
        // принимал только ровно targetHwnd, отбрасывая дочерние paint'ы.
        bool IsTargetOrDescendant(HWND hwnd, HWND target) noexcept
        {
            if (!hwnd || !target)
                return false;
            HWND p = hwnd;
            for (int depth = 0; depth < 32 && p; ++depth)
            {
                if (p == target)
                    return true;
                p = GetParent(p);
            }
            return false;
        }

        // Значения аргументов, снятые ДО вызова оригинала (этап B): указатели,
        // которые API заполняет, кольцо иначе видит только после записи.
        // Снимок — несколько выгрузок в стек-локаль, без аллокаций и локов.
        struct Prefetched
        {
            UINT64 pre0 = 0;
            UINT64 pre1 = 0;
            LONG arg0 = 0;
            DWORD flags = 0; // bit0: pre0 снят; bit1: pre1 снят; bit2: arg0 снят
        };

        // Пара 32-битных значений в один слот «до вызова»: первое — младшие
        // 32 бита, второе — старшие (так в слот помещается пара LONG из RECT).
        [[nodiscard]] UINT64 PackPair(LONG first, LONG second) noexcept
        {
            return (static_cast<UINT64>(static_cast<DWORD>(second)) << 32) |
                   static_cast<UINT64>(static_cast<DWORD>(first));
        }

        void Record(DWORD apiId, HWND hwnd, const RECT* rect = nullptr, DWORD color = 0,
                    LONG themePart = 0, LONG themeState = 0, void* returnAddress = nullptr,
                    HDC hdc = nullptr, UINT64 returnValue = 0,
                    const wchar_t* text = nullptr, DWORD textLength = 0,
                    UINT64 rectPointer = 0, UINT64 objectHandle = 0,
                    const Prefetched& pre = Prefetched{},
                    const wchar_t* themeClass = nullptr) noexcept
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
                if (g_view && g_view->traceEnabled && !g_view->targetHwnd)
                    DbgInc(kGlassPatchTraceDbgDisabled);
                return;
            }
            GlassPatchSession* view = g_view;
            if (!IsTargetOrDescendant(hwnd, reinterpret_cast<HWND>(static_cast<UINT_PTR>(view->targetHwnd))))
            {
                DbgInc(kGlassPatchTraceDbgHwndMismatch);
                return;
            }
            // Трасса ограничена окном/деревом цели, а не только его GUI-потоком:
            // GDI-вызовы могут выполняться на worker-потоке с тем же HWND/DC.
            // GetWindowThreadProcessId возвращает thread id, а через out —
            // process id; сравниваем именно process id.
            DWORD ownerProcess = 0;
            (void)GetWindowThreadProcessId(hwnd, &ownerProcess);
            if (ownerProcess != GetCurrentProcessId())
            {
                DbgInc(kGlassPatchTraceDbgThreadMismatch);
                return;
            }
            // Вызывающий модуль определяем до записи: вызовы из самого
            // GlassCore.dll (перерисовка движка при запущенной платформе)
            // не записываем — это не отрисовка приложения, а шум зонда.
            UINT64 callerBase = 0;
            DWORD callerOffset = 0;
            if (returnAddress)
            {
                HMODULE mod = nullptr;
                if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                                           GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                                       reinterpret_cast<LPCWSTR>(returnAddress), &mod))
                {
                    if (!g_selfModule)
                        g_selfModule = GetModuleHandleW(L"GlassCore.dll");
                    if (mod == g_selfModule)
                        return;
                    callerBase = reinterpret_cast<UINT64>(mod);
                    callerOffset = static_cast<DWORD>(
                        reinterpret_cast<UINT_PTR>(returnAddress) - reinterpret_cast<UINT_PTR>(mod));
                }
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
            if (rect)
            {
                entry.rectLeft = rect->left;
                entry.rectTop = rect->top;
                entry.rectRight = rect->right;
                entry.rectBottom = rect->bottom;
            }
            else
            {
                // Слот кольца переиспользуется: без обнуления студия видела
                // прямоугольник прошлого круга записи.
                entry.rectLeft = entry.rectTop = entry.rectRight = entry.rectBottom = 0;
            }
            entry.color = color;
            entry.themePart = themePart;
            entry.themeState = themeState;
            entry.callerModuleBase = callerBase;
            entry.reserved0 = callerOffset;
            // DC вызова: студия собирает дерево по одноименному DC
            // (открыватель/закрыватель и внутренние вызовы), а не по
            // глубине стека — иначе все вызовы после CreateCompatibleDC
            // уходили бы под сессию совместимого DC.
            entry.hdc = reinterpret_cast<UINT64>(hdc);
            entry.returnValue = returnValue;
            entry.rectPointer = rectPointer;
            entry.objectHandle = objectHandle;
            // Слот кольца переиспользуется: хвост «до вызова» обнуляется, а
            // значения снимает сам детур до вызова оригинала.
            entry.pre0 = pre.pre0;
            entry.pre1 = pre.pre1;
            entry.arg0 = pre.arg0;
            entry.preFlags = pre.flags;
            // Класс темы: у вызовов без темы слот пуст, иначе запись,
            // переиспользованная кольцом, показала бы чужой класс.
            entry.themeClass[0] = L'\0';
            if (themeClass && themeClass[0] != L'\0')
            {
                const DWORD themeCap = static_cast<DWORD>(_countof(entry.themeClass));
                DWORD themeCopied = 0;
                while (themeCopied + 1 < themeCap && themeClass[themeCopied] != L'\0')
                {
                    entry.themeClass[themeCopied] = themeClass[themeCopied];
                    ++themeCopied;
                }
                entry.themeClass[themeCopied] = L'\0';
            }
            entry.text[0] = L'\0';
            entry.textLength = 0;
            if (text && textLength > 0)
            {
                const DWORD cap = static_cast<DWORD>(_countof(entry.text));
                DWORD copied = 0;
                while (copied + 1 < cap && text[copied] != L'\0')
                {
                    entry.text[copied] = text[copied];
                    ++copied;
                }
                entry.text[copied] = L'\0';
                entry.textLength = textLength;
            }
            // reserved1: bit0 — окно подключено платформой; bit1 — сессия
            // GetDC; bit2 — сессия CompatDC (CreateCompatibleDC); bit3 —
            // присутствует глубина; bits 4..27 — номер сессии; bits 28..31 —
            // глубина детура. Глубина локальна для потока и не меняет layout.
            const DWORD callDepth = CurrentTraceCallDepth();
            const int topSession = TopSessionIndex();
            entry.reserved1 = (GlassGetWindowKind(hwnd) != GlassControlKind::None ? 1u : 0u) |
                              (topSession >= 0 && g_stack[topSession].kind == SessionKind::GetDC ? 2u : 0u) |
                              (topSession >= 0 && g_stack[topSession].kind == SessionKind::CompatDC ? 4u : 0u) |
                              kGlassPatchTraceDepthFlag |
                              ((g_sessionSeq & 0x00FFFFFFu) << 4) |
                              ((callDepth & kGlassPatchTraceDepthMask) << kGlassPatchTraceDepthShift);
            (void)InterlockedIncrement(reinterpret_cast<volatile LONG*>(&view->traceCount));
            DbgInc(kGlassPatchTraceDbgRecorded);
            g_inRecord = false;
        }

        // returnAddress обязан быть получен в самом детуре через
        // _ReturnAddress(): если взять его здесь, он укажет на GlassCore.dll,
        // и Record отфильтрует вызов как собственный вызов зонда.
        void RecordForDc(DWORD apiId, HDC hdc, void* returnAddress,
                         const RECT* rect = nullptr, DWORD color = 0,
                         LONG themePart = 0, LONG themeState = 0, UINT64 returnValue = 0,
                         const wchar_t* text = nullptr, DWORD textLength = 0,
                         UINT64 rectPointer = 0, UINT64 objectHandle = 0,
                         const Prefetched& pre = Prefetched{},
                         const wchar_t* themeClass = nullptr) noexcept
        {
            if (!RecordingNow())
                return;
            const HWND hwnd = OwnerForDc(hdc);
            // Memory DC не имеет WindowFromDC. OwnerForDc также использует
            // pending BeginPaint/GetDC owner, иначе nested вызовы до возврата
            // оригинала молча терялись из кольца.
            if (hwnd)
                Record(apiId, hwnd, rect, color, themePart, themeState, returnAddress, hdc,
                       returnValue, text, textLength, rectPointer, objectHandle, pre, themeClass);
            else
                DbgInc(kGlassPatchTraceDbgNoDcOwner);
        }

        // API buffered paint и SetSystemVisualStyle не содержат HDC/HWND в
        // сигнатуре. В активной paint-сессии использовать её владельца, как
        // для остальных DC-less вызовов зонда.
        void RecordForCurrentSession(DWORD apiId, void* returnAddress,
                                     const RECT* rect = nullptr, DWORD color = 0,
                                     LONG themePart = 0, LONG themeState = 0,
                                     UINT64 returnValue = 0,
                                     const wchar_t* text = nullptr, DWORD textLength = 0,
                                     UINT64 rectPointer = 0, UINT64 objectHandle = 0) noexcept
        {
            if (!RecordingNow())
                return;
            if (HWND hwnd = TopSessionHwnd())
                Record(apiId, hwnd, rect, color, themePart, themeState,
                       returnAddress, BaseSessionDc(), returnValue, text, textLength, rectPointer, objectHandle);
            else
                DbgInc(kGlassPatchTraceDbgNoDcOwner);
        }


        // ── Оригиналы: только decltype(&::Api) ────────────────────────────
        decltype(&::BeginPaint) g_origBeginPaint = ::BeginPaint;
        decltype(&::EndPaint) g_origEndPaint = ::EndPaint;
        decltype(&::GetDC) g_origGetDC = ::GetDC;
        decltype(&::GetDCEx) g_origGetDCEx = ::GetDCEx;
        decltype(&::ReleaseDC) g_origReleaseDC = ::ReleaseDC;
        decltype(&::CreateCompatibleDC) g_origCreateCompatibleDC = ::CreateCompatibleDC;
        decltype(&::DeleteDC) g_origDeleteDC = ::DeleteDC;

        decltype(&::DrawThemeBackground) g_origDrawThemeBackground = ::DrawThemeBackground;
        decltype(&::DrawThemeBackgroundEx) g_origDrawThemeBackgroundEx = ::DrawThemeBackgroundEx;
        decltype(&::DrawThemeText) g_origDrawThemeText = ::DrawThemeText;
        decltype(&::DrawThemeTextEx) g_origDrawThemeTextEx = ::DrawThemeTextEx;
        decltype(&::DrawTextW) g_origDrawTextW = ::DrawTextW;
        decltype(&::DrawTextA) g_origDrawTextA = ::DrawTextA;
        decltype(&::DrawTextExW) g_origDrawTextExW = ::DrawTextExW;
        decltype(&::DrawTextExA) g_origDrawTextExA = ::DrawTextExA;
        decltype(&::ExtTextOutW) g_origExtTextOutW = ::ExtTextOutW;
        decltype(&::ExtTextOutA) g_origExtTextOutA = ::ExtTextOutA;
        decltype(&::TextOutW) g_origTextOutW = ::TextOutW;
        decltype(&::TextOutA) g_origTextOutA = ::TextOutA;
        decltype(&::TabbedTextOutW) g_origTabbedTextOutW = ::TabbedTextOutW;
        decltype(&::TabbedTextOutA) g_origTabbedTextOutA = ::TabbedTextOutA;
        decltype(&::BitBlt) g_origBitBlt = ::BitBlt;
        decltype(&::PatBlt) g_origPatBlt = ::PatBlt;
        decltype(&::FillRect) g_origFillRect = ::FillRect;
        decltype(&::Rectangle) g_origRectangle = ::Rectangle;
        decltype(&::StretchBlt) g_origStretchBlt = ::StretchBlt;
        decltype(&::SetBkColor) g_origSetBkColor = ::SetBkColor;
        decltype(&::SetDCBrushColor) g_origSetDCBrushColor = ::SetDCBrushColor;
        decltype(&::CreateSolidBrush) g_origCreateSolidBrush = ::CreateSolidBrush;
        decltype(&::CreatePen) g_origCreatePen = ::CreatePen;
        decltype(&::CreateFontW) g_origCreateFontW = ::CreateFontW;
        decltype(&::GetSysColorBrush) g_origGetSysColorBrush = ::GetSysColorBrush;
        decltype(&::GetStockObject) g_origGetStockObject = ::GetStockObject;
        decltype(&::GetSysColor) g_origGetSysColor = ::GetSysColor;
        decltype(&::SetDIBits) g_origSetDIBits = ::SetDIBits;
        decltype(&::AnimateWindow) g_origAnimateWindow = ::AnimateWindow;
        decltype(&::SetClassLongPtrW) g_origSetClassLongPtrW = ::SetClassLongPtrW;
        decltype(&::BeginBufferedPaint) g_origBeginBufferedPaint = ::BeginBufferedPaint;
        decltype(&::EndBufferedPaint) g_origEndBufferedPaint = ::EndBufferedPaint;
        decltype(&::BufferedPaintClear) g_origBufferedPaintClear = ::BufferedPaintClear;
        decltype(&::BufferedPaintSetAlpha) g_origBufferedPaintSetAlpha = ::BufferedPaintSetAlpha;
        decltype(&::DwmExtendFrameIntoClientArea) g_origDwmExtendFrameIntoClientArea = ::DwmExtendFrameIntoClientArea;
        decltype(&::DwmSetWindowAttribute) g_origDwmSetWindowAttribute = ::DwmSetWindowAttribute;
        decltype(&::DwmEnableBlurBehindWindow) g_origDwmEnableBlurBehindWindow = ::DwmEnableBlurBehindWindow;
        // SetWindowCompositionAttribute / WINDOWCOMPOSITIONATTRIBDATA не
        // объявлены в winuser.h при текущем WINVER: своя раскладка + резолв
        // через GetProcAddress (как в SwcaBackdrop / TaskbarHooks).
        struct SwcaData
        {
            DWORD dwAttribute;
            PVOID pvData;
            SIZE_T cbData;
        };
        using SetWindowCompositionAttribute_fn = BOOL(WINAPI*)(HWND, SwcaData*);
        SetWindowCompositionAttribute_fn g_origSetWindowCompositionAttribute = nullptr;
        decltype(&::GradientFill) g_origGradientFill = ::GradientFill;
        // GdiDrawStream не объявлен в заголовках при текущем WINVER:
        // резолв через GetProcAddress (как ordinal-only API ниже).
        using GdiDrawStream_fn = BOOL(WINAPI*)(HDC, ULONG, void*);
        GdiDrawStream_fn g_origGdiDrawStream = nullptr;
        decltype(&::GetThemeColor) g_origGetThemeColor = ::GetThemeColor;

        // Хэндл темы и её класс вместе: хэндл уходит в objectHandle (студия
        // показывает его строкой hTheme), класс — в собственный слот записи,
        // потому что HTHEME чужого процесса не читается.
        struct ThemeRef
        {
            UINT64 handle = 0;
            wchar_t className[32] = {};
        };

        // Класс темы читает общий Shared::ThemeHelper::GetThemeClass (uxtheme,
        // ординал 74) — тот же вызов, что и во всех перехватах Theme-API в
        // GlassCore. SEH вынесен в отдельную функцию по той же причине, что и в
        // ListBoxHooks: на чужом или уже закрытом хэндле вызов падает в AV, а
        // зонд не имеет права уронить подопытный процесс (__try нельзя в
        // функции с C++-объектами).
        bool TryThemeClassSafe(HTHEME theme, wchar_t* buffer, int capacity, HRESULT* result) noexcept
        {
            __try
            {
                *result = Shared::ThemeHelper::GetThemeClass(theme, buffer, capacity);
                return true;
            }
            __except (EXCEPTION_EXECUTE_HANDLER)
            {
                return false;
            }
        }

        ThemeRef ThemeOf(HTHEME theme) noexcept
        {
            ThemeRef themeRef;
            themeRef.handle = reinterpret_cast<UINT64>(theme);
            // Вне записи класс не нужен: детур не трогает uxtheme зря, а вызов
            // идёт по каждой отрисовке кнопки.
            if (!theme || !RecordingNow())
                return themeRef;
            wchar_t resolved[64] = {};
            HRESULT classNameResult = E_FAIL;
            if (!TryThemeClassSafe(theme, resolved, static_cast<int>(_countof(resolved)),
                                   &classNameResult) ||
                FAILED(classNameResult))
                return themeRef;
            // Слот записи короче буфера: имя обрезается, как и текст вызова
            // (text[256] у длинного DrawText).
            const DWORD capacity = static_cast<DWORD>(_countof(themeRef.className));
            DWORD copied = 0;
            while (copied + 1 < capacity && resolved[copied] != L'\0')
            {
                themeRef.className[copied] = resolved[copied];
                ++copied;
            }
            themeRef.className[copied] = L'\0';
            return themeRef;
        }

        // Objects / regions / DC state. These are probe-only pass-through
        // detours: they never change object selection or DC state themselves.
        decltype(&::SelectObject) g_origSelectObject = ::SelectObject;
        decltype(&::DeleteObject) g_origDeleteObject = ::DeleteObject;
        decltype(&::CreateCompatibleBitmap) g_origCreateCompatibleBitmap = ::CreateCompatibleBitmap;
        decltype(&::GetObjectW) g_origGetObjectW = ::GetObjectW;
        decltype(&::GetObjectType) g_origGetObjectType = ::GetObjectType;
        decltype(&::CreateRectRgn) g_origCreateRectRgn = ::CreateRectRgn;
        decltype(&::GetClipRgn) g_origGetClipRgn = ::GetClipRgn;
        decltype(&::SelectClipRgn) g_origSelectClipRgn = ::SelectClipRgn;
        decltype(&::ExtSelectClipRgn) g_origExtSelectClipRgn = ::ExtSelectClipRgn;
        decltype(&::IntersectClipRect) g_origIntersectClipRect = ::IntersectClipRect;
        decltype(&::ExcludeClipRect) g_origExcludeClipRect = ::ExcludeClipRect;
        decltype(&::GetRandomRgn) g_origGetRandomRgn = ::GetRandomRgn;
        decltype(&::OffsetRgn) g_origOffsetRgn = ::OffsetRgn;
        decltype(&::GetLayout) g_origGetLayout = ::GetLayout;
        decltype(&::GetBoundsRect) g_origGetBoundsRect = ::GetBoundsRect;
        decltype(&::SetBoundsRect) g_origSetBoundsRect = ::SetBoundsRect;
        decltype(&::SetBkMode) g_origSetBkMode = ::SetBkMode;
        decltype(&::SetTextColor) g_origSetTextColor = ::SetTextColor;
        decltype(&::GetTextMetricsW) g_origGetTextMetricsW = ::GetTextMetricsW;
        decltype(&::MoveToEx) g_origMoveToEx = ::MoveToEx;
        decltype(&::SetTextAlign) g_origSetTextAlign = ::SetTextAlign;
        decltype(&::GetDeviceCaps) g_origGetDeviceCaps = ::GetDeviceCaps;
        decltype(&::GdiFlush) g_origGdiFlush = ::GdiFlush;

        // Ordinal-only (не импортируются линкером): резолв в Start().
        using DrawTextWithGlow_t = HRESULT(WINAPI*)(HDC, LPCWSTR, int, LPRECT, UINT,
                                                    UINT, UINT, UINT, UINT, BOOL,
                                                    DTT_CALLBACK_PROC, LPARAM);
        using SetSystemVisualStyle_t = HRESULT(WINAPI*)(LPCWSTR, LPCWSTR, LPCWSTR, int);
        using DuiPaintBackground_t = void(*)(void*, HDC, void*, const RECT*, const RECT*,
                                             const RECT*, const RECT*);
        DrawTextWithGlow_t g_origDrawTextWithGlow = nullptr;
        SetSystemVisualStyle_t g_origSetSystemVisualStyle = nullptr;
        DuiPaintBackground_t g_origDuiPaintBackground = nullptr;

        // ── Сессии ─────────────────────────────────────────────────────────
        HDC WINAPI Probe_BeginPaint(HWND hWnd, LPPAINTSTRUCT lpPaint)
        {
            DetourGuard _detourGuard;
            PendingOwnerScope pendingOwner(hWnd);
            // rcPaint — out-поле PAINTSTRUCT: «до вызова» показывает, что в
            // структуре вызывающего было раньше (переиспользованный буфер).
            Prefetched pre;
            if (lpPaint)
            {
                pre.pre0 = PackPair(lpPaint->rcPaint.left, lpPaint->rcPaint.top);
                pre.pre1 = PackPair(lpPaint->rcPaint.right, lpPaint->rcPaint.bottom);
                pre.flags |= 3u;
            }
            HDC hdc = g_origBeginPaint(hWnd, lpPaint);
            if (hdc)
            {
                PushSession(SessionKind::Paint, hdc, hWnd);
                if (RecordingNow())
                    DbgInc(kGlassPatchTraceDbgBeginPaint);
                // rcPaint — указатель аргумента (как у прочих RECT-API);
                // fErase/fIncUpdate пакуем битами в state.
                Record(GlassPatchTraceBeginPaint, hWnd, lpPaint ? &lpPaint->rcPaint : nullptr, 0, 0,
                    lpPaint ? ((lpPaint->fErase ? 1 : 0) | (lpPaint->fIncUpdate ? 2 : 0)) : 0,
                    _ReturnAddress(), hdc, ReturnValueOf(hdc), nullptr, 0,
                    lpPaint ? reinterpret_cast<UINT64>(&lpPaint->rcPaint) : 0, 0, pre);
            }
            return hdc;
        }

        BOOL WINAPI Probe_EndPaint(HWND hWnd, const PAINTSTRUCT* lpPaint)
        {
            DetourGuard _detourGuard;
            BOOL r = g_origEndPaint(hWnd, lpPaint);
            if (lpPaint && lpPaint->hdc)
                PopSession(lpPaint->hdc, SessionKind::Paint, CurrentTraceCallDepth());
            Record(GlassPatchTraceEndPaint, hWnd, nullptr, 0, 0, 0, _ReturnAddress(),
                   lpPaint ? lpPaint->hdc : nullptr, ReturnValueOf(r));
            return r;
        }

        HDC WINAPI Probe_GetDC(HWND hWnd)
        {
            DetourGuard _detourGuard;
            PendingOwnerScope pendingOwner(hWnd);
            HDC hdc = g_origGetDC(hWnd);
            if (hdc)
            {
                PushSession(SessionKind::GetDC, hdc, hWnd);
                if (RecordingNow())
                    DbgInc(kGlassPatchTraceDbgGetDc);
                Record(GlassPatchTraceGetDC, hWnd, nullptr, 0, 0, 0, _ReturnAddress(), hdc,
                    ReturnValueOf(hdc));
            }
            return hdc;
        }

        HDC WINAPI Probe_GetDCEx(HWND hWnd, HRGN hrgnClip, DWORD flags)
        {
            DetourGuard _detourGuard;
            PendingOwnerScope pendingOwner(hWnd);
            HDC hdc = g_origGetDCEx(hWnd, hrgnClip, flags);
            if (hdc)
            {
                PushSession(SessionKind::GetDC, hdc, hWnd);
                if (RecordingNow())
                    DbgInc(kGlassPatchTraceDbgGetDc);
                Record(GlassPatchTraceGetDCEx, hWnd, nullptr, 0, 0, 0, _ReturnAddress(), hdc,
                    ReturnValueOf(hdc));
            }
            return hdc;
        }

        int WINAPI Probe_ReleaseDC(HWND hWnd, HDC hDC)
        {
            DetourGuard _detourGuard;
            int r = g_origReleaseDC(hWnd, hDC);
            PopSession(hDC, SessionKind::GetDC, CurrentTraceCallDepth());
            Record(GlassPatchTraceReleaseDC, hWnd, nullptr, 0, 0, 0, _ReturnAddress(), hDC, ReturnValueOf(r));
            return r;
        }

        HDC WINAPI Probe_CreateCompatibleDC(HDC hdc)
        {
            DetourGuard _detourGuard;
            HDC out = g_origCreateCompatibleDC(hdc);
            if (out)
            {
                const HWND host = OwnerForDc(hdc);
                if (host)
                    PushSession(SessionKind::CompatDC, out, host);
                Record(GlassPatchTraceCreateCompatibleDC, host, nullptr, 0, 0, 0, _ReturnAddress(), out,
                    ReturnValueOf(out));
            }
            return out;
        }

        BOOL WINAPI Probe_DeleteDC(HDC hDC)
        {
            DetourGuard _detourGuard;
            // Окно — до вызова оригинала: после DeleteDC WindowFromDC
            // вернёт NULL, а PopSession уже уберёт сессию из стека.
            const HWND host = OwnerForDc(hDC);
            BOOL r = g_origDeleteDC(hDC);
            PopSession(hDC, SessionKind::CompatDC, CurrentTraceCallDepth());
            // Закрыватель совместимого DC: без записи сессия CompatDC
            // в логе осталась бы без конца.
            if (host)
                Record(GlassPatchTraceDeleteDC, host, nullptr, 0, 0, 0, _ReturnAddress(), hDC, ReturnValueOf(r));
            return r;
        }

        // ── Тема и текст ────────────────────────────────────────────────────
        // Сигнатуры — ровно decltype(&::Api) (как в PaintTrace): у темы
        // несколько перегрузок, берётся первая объявленная.
        HRESULT WINAPI Probe_DrawThemeBackground(HTHEME hTheme, HDC hdc, int iPartId,
                                                 int iStateId, const RECT* prc,
                                                 const RECT* prcClip)
        {
            DetourGuard _detourGuard;
            const ThemeRef theme = ThemeOf(hTheme);
            auto result = g_origDrawThemeBackground(hTheme, hdc, iPartId, iStateId, prc, prcClip);
            RecordForDc(GlassPatchTraceDrawThemeBackground, hdc, _ReturnAddress(), prc, 0, iPartId, iStateId, ReturnValueOf(result), nullptr, 0, reinterpret_cast<UINT64>(prc), theme.handle, Prefetched{}, theme.className);
            return result;
        }

        HRESULT WINAPI Probe_DrawThemeBackgroundEx(HTHEME hTheme, HDC hdc, int iPartId,
                                                   int iStateId, const RECT* prc,
                                                   const DTBGOPTS* pdtbo)
        {
            DetourGuard _detourGuard;
            const ThemeRef theme = ThemeOf(hTheme);
            auto result = g_origDrawThemeBackgroundEx(hTheme, hdc, iPartId, iStateId, prc, pdtbo);
            RecordForDc(GlassPatchTraceDrawThemeBackgroundEx, hdc, _ReturnAddress(), prc, 0, iPartId, iStateId, ReturnValueOf(result), nullptr, 0, reinterpret_cast<UINT64>(prc), theme.handle, Prefetched{}, theme.className);
            return result;
        }

        HRESULT WINAPI Probe_DrawThemeText(HTHEME hTheme, HDC hdc, int iPartId, int iStateId,
                                            LPCWSTR pszText, int cchText,
                                            DWORD iTextFlags, DWORD iTextFlagsEx, LPRECT prcText)
        {
            DetourGuard _detourGuard;
            wchar_t traceText[256] = {};
            const DWORD traceTextLength = RecordingNow() ? CopyTraceTextW(traceText, _countof(traceText), pszText, cchText) : 0;
            const ThemeRef theme = ThemeOf(hTheme);
            auto result = g_origDrawThemeText(hTheme, hdc, iPartId, iStateId, pszText, cchText,
                                       iTextFlags, iTextFlagsEx, prcText);
            RecordForDc(GlassPatchTraceDrawThemeText, hdc, _ReturnAddress(), prcText, 0, iPartId, iStateId, ReturnValueOf(result), traceTextLength ? traceText : nullptr, traceTextLength, reinterpret_cast<UINT64>(prcText), theme.handle, Prefetched{}, theme.className);
            return result;
        }

        HRESULT WINAPI Probe_DrawThemeTextEx(HTHEME hTheme, HDC hdc, int iPartId, int iStateId,
                                              LPCWSTR pszText, int cchText,
                                              DWORD iTextFlags, LPRECT prcText,
                                              const DTTOPTS* pdtto)
        {
            DetourGuard _detourGuard;
            wchar_t traceText[256] = {};
            const DWORD traceTextLength = RecordingNow() ? CopyTraceTextW(traceText, _countof(traceText), pszText, cchText) : 0;
            const ThemeRef theme = ThemeOf(hTheme);
            auto result = g_origDrawThemeTextEx(hTheme, hdc, iPartId, iStateId, pszText, cchText,
                                         iTextFlags, prcText, pdtto);
            RecordForDc(GlassPatchTraceDrawThemeTextEx, hdc, _ReturnAddress(), prcText, 0, iPartId, iStateId, ReturnValueOf(result), traceTextLength ? traceText : nullptr, traceTextLength, reinterpret_cast<UINT64>(prcText), theme.handle, Prefetched{}, theme.className);
            return result;
        }

        int WINAPI Probe_DrawTextW(HDC hdc, LPCWSTR lpchText, int nCount, LPRECT lprc, UINT uFormat)
        {
            DetourGuard _detourGuard;
            wchar_t traceText[256] = {};
            const DWORD traceTextLength = RecordingNow() ? CopyTraceTextW(traceText, _countof(traceText), lpchText, nCount) : 0;
            auto result = g_origDrawTextW(hdc, lpchText, nCount, lprc, uFormat);
            RecordForDc(GlassPatchTraceDrawTextW, hdc, _ReturnAddress(), lprc, 0, static_cast<LONG>(uFormat), 0, ReturnValueOf(result), traceTextLength ? traceText : nullptr, traceTextLength, reinterpret_cast<UINT64>(lprc));
                        return result;
        }

        int WINAPI Probe_DrawTextA(HDC hdc, LPCSTR lpchText, int nCount, LPRECT lprc, UINT uFormat)
        {
            DetourGuard _detourGuard;
            wchar_t traceText[256] = {};
            const DWORD traceTextLength = RecordingNow() ? CopyTraceTextA(traceText, _countof(traceText), lpchText, nCount) : 0;
            auto result = g_origDrawTextA(hdc, lpchText, nCount, lprc, uFormat);
            RecordForDc(GlassPatchTraceDrawTextA, hdc, _ReturnAddress(), lprc, 0, static_cast<LONG>(uFormat), 0, ReturnValueOf(result), traceTextLength ? traceText : nullptr, traceTextLength, reinterpret_cast<UINT64>(lprc));
                        return result;
        }

        int WINAPI Probe_DrawTextExW(HDC hdc, LPWSTR lpchText, int nCount, LPRECT lprc,
                                     UINT uFormat, LPDRAWTEXTPARAMS lpdtp)
        {
            DetourGuard _detourGuard;
            wchar_t traceText[256] = {};
            const DWORD traceTextLength = RecordingNow() ? CopyTraceTextW(traceText, _countof(traceText), lpchText, nCount) : 0;
            auto result = g_origDrawTextExW(hdc, lpchText, nCount, lprc, uFormat, lpdtp);
            RecordForDc(GlassPatchTraceDrawTextExW, hdc, _ReturnAddress(), lprc, 0, static_cast<LONG>(uFormat), 0, ReturnValueOf(result), traceTextLength ? traceText : nullptr, traceTextLength, reinterpret_cast<UINT64>(lprc));
                        return result;
        }

        int WINAPI Probe_DrawTextExA(HDC hdc, LPSTR lpchText, int nCount, LPRECT lprc,
                                     UINT uFormat, LPDRAWTEXTPARAMS lpdtp)
        {
            DetourGuard _detourGuard;
            wchar_t traceText[256] = {};
            const DWORD traceTextLength = RecordingNow() ? CopyTraceTextA(traceText, _countof(traceText), lpchText, nCount) : 0;
            auto result = g_origDrawTextExA(hdc, lpchText, nCount, lprc, uFormat, lpdtp);
            RecordForDc(GlassPatchTraceDrawTextExA, hdc, _ReturnAddress(), lprc, 0, static_cast<LONG>(uFormat), 0, ReturnValueOf(result), traceTextLength ? traceText : nullptr, traceTextLength, reinterpret_cast<UINT64>(lprc));
                        return result;
        }

        BOOL WINAPI Probe_ExtTextOutW(HDC hdc, int x, int y, UINT fuOptions, const RECT* lprc,
                                      LPCWSTR lpString, UINT cchString, const INT* lpDx)
        {
            DetourGuard _detourGuard;
            wchar_t traceText[256] = {};
            const DWORD traceTextLength = RecordingNow() ? CopyTraceTextW(traceText, _countof(traceText), lpString, static_cast<int>(cchString)) : 0;
            auto result = g_origExtTextOutW(hdc, x, y, fuOptions, lprc, lpString, cchString, lpDx);
            RecordForDc(GlassPatchTraceExtTextOutW, hdc, _ReturnAddress(), lprc, 0, static_cast<LONG>(fuOptions), 0, ReturnValueOf(result), traceTextLength ? traceText : nullptr, traceTextLength, reinterpret_cast<UINT64>(lprc));
                        return result;
        }

        BOOL WINAPI Probe_ExtTextOutA(HDC hdc, int x, int y, UINT fuOptions, const RECT* lprc,
                                      LPCSTR lpString, UINT cchString, const INT* lpDx)
        {
            DetourGuard _detourGuard;
            wchar_t traceText[256] = {};
            const DWORD traceTextLength = RecordingNow() ? CopyTraceTextA(traceText, _countof(traceText), lpString, static_cast<int>(cchString)) : 0;
            auto result = g_origExtTextOutA(hdc, x, y, fuOptions, lprc, lpString, cchString, lpDx);
            RecordForDc(GlassPatchTraceExtTextOutA, hdc, _ReturnAddress(), lprc, 0, static_cast<LONG>(fuOptions), 0, ReturnValueOf(result), traceTextLength ? traceText : nullptr, traceTextLength, reinterpret_cast<UINT64>(lprc));
                        return result;
        }

        int WINAPI Probe_TextOutW(HDC hdc, int x, int y, LPCWSTR lpString, int cchString)
        {
            DetourGuard _detourGuard;
            wchar_t traceText[256] = {};
            const DWORD traceTextLength = RecordingNow() ? CopyTraceTextW(traceText, _countof(traceText), lpString, cchString) : 0;
            const RECT point{ x, y, x, y };
            auto result = g_origTextOutW(hdc, x, y, lpString, cchString);
            RecordForDc(GlassPatchTraceTextOutW, hdc, _ReturnAddress(), &point, 0, 0, 0, ReturnValueOf(result), traceTextLength ? traceText : nullptr, traceTextLength);
                        return result;
        }

        int WINAPI Probe_TextOutA(HDC hdc, int x, int y, LPCSTR lpString, int cchString)
        {
            DetourGuard _detourGuard;
            wchar_t traceText[256] = {};
            const DWORD traceTextLength = RecordingNow() ? CopyTraceTextA(traceText, _countof(traceText), lpString, cchString) : 0;
            const RECT point{ x, y, x, y };
            auto result = g_origTextOutA(hdc, x, y, lpString, cchString);
            RecordForDc(GlassPatchTraceTextOutA, hdc, _ReturnAddress(), &point, 0, 0, 0, ReturnValueOf(result), traceTextLength ? traceText : nullptr, traceTextLength);
                        return result;
        }

        int WINAPI Probe_TabbedTextOutW(HDC hdc, int lX, int lY, LPCWSTR lpString, int cchString,
                                        int nTabCount, const int* lpnTabStopPositions, int nBaseLine)
        {
            DetourGuard _detourGuard;
            wchar_t traceText[256] = {};
            const DWORD traceTextLength = RecordingNow() ? CopyTraceTextW(traceText, _countof(traceText), lpString, cchString) : 0;
            auto result = g_origTabbedTextOutW(hdc, lX, lY, lpString, cchString, nTabCount, lpnTabStopPositions, nBaseLine);
            RecordForDc(GlassPatchTraceTabbedTextOutW, hdc, _ReturnAddress(), nullptr, 0, 0, 0, ReturnValueOf(result), traceTextLength ? traceText : nullptr, traceTextLength);
                        return result;
        }

        int WINAPI Probe_TabbedTextOutA(HDC hdc, int lX, int lY, LPCSTR lpString, int cchString,
                                        int nTabCount, const int* lpnTabStopPositions, int nBaseLine)
        {
            DetourGuard _detourGuard;
            wchar_t traceText[256] = {};
            const DWORD traceTextLength = RecordingNow() ? CopyTraceTextA(traceText, _countof(traceText), lpString, cchString) : 0;
            auto result = g_origTabbedTextOutA(hdc, lX, lY, lpString, cchString, nTabCount, lpnTabStopPositions, nBaseLine);
            RecordForDc(GlassPatchTraceTabbedTextOutA, hdc, _ReturnAddress(), nullptr, 0, 0, 0, ReturnValueOf(result), traceTextLength ? traceText : nullptr, traceTextLength);
                        return result;
        }

        HRESULT WINAPI Probe_DrawTextWithGlow(HDC hdc, LPCWSTR pszText, int cchText, LPRECT prc,
                                              UINT format, UINT textColor, UINT glowColor,
                                              UINT glowRadius, UINT glowIntensity,
                                              BOOL bPreMultiply, DTT_CALLBACK_PROC pfn,
                                              LPARAM lParam)
        {
            DetourGuard _detourGuard;
            wchar_t traceText[256] = {};
            const DWORD traceTextLength = RecordingNow() ? CopyTraceTextW(traceText, _countof(traceText), pszText, cchText) : 0;
            auto result = g_origDrawTextWithGlow(hdc, pszText, cchText, prc, format, textColor,
                                         glowColor, glowRadius, glowIntensity, bPreMultiply, pfn, lParam);
            RecordForDc(GlassPatchTraceDrawTextWithGlow, hdc, _ReturnAddress(), prc, textColor, static_cast<LONG>(format), 0, ReturnValueOf(result), traceTextLength ? traceText : nullptr, traceTextLength, reinterpret_cast<UINT64>(prc));
                        return result;
        }

        void Probe_DuiPaintBackground(void* pThis, HDC hdc, void* pValue, const RECT* r1,
                                      const RECT* r2, const RECT* r3, const RECT* r4)
        {
            DetourGuard _detourGuard;
            g_origDuiPaintBackground(pThis, hdc, pValue, r1, r2, r3, r4);
            // Как и остальные детуры, записываем после оригинала: вложенные
            // вызовы тогда идут в кольцо до родителя (post-order).
            RecordForDc(GlassPatchTracePaintBackground, hdc, _ReturnAddress(), r1, 0, 0, 0, 0, nullptr, 0, reinterpret_cast<UINT64>(r1));
        }

        // ── GDI / заливки ──────────────────────────────────────────────────
        BOOL WINAPI Probe_BitBlt(HDC hdc, int x, int y, int cx, int cy, HDC hdcSrc,
                                 int xSrc, int ySrc, DWORD rop)
        {
            DetourGuard _detourGuard;
            RECT r{ x, y, x + cx, y + cy };
            auto result = g_origBitBlt(hdc, x, y, cx, cy, hdcSrc, xSrc, ySrc, rop);
            RecordForDc(GlassPatchTraceBitBlt, hdc, _ReturnAddress(), &r, 0, static_cast<LONG>(rop), 0, ReturnValueOf(result));
                        return result;
        }

        BOOL WINAPI Probe_PatBlt(HDC hdc, int x, int y, int cx, int cy, DWORD rop)
        {
            DetourGuard _detourGuard;
            RECT r{ x, y, x + cx, y + cy };
            auto result = g_origPatBlt(hdc, x, y, cx, cy, rop);
            RecordForDc(GlassPatchTracePatBlt, hdc, _ReturnAddress(), &r, 0, static_cast<LONG>(rop), 0, ReturnValueOf(result));
                        return result;
        }

        BOOL WINAPI Probe_FillRect(HDC hdc, const RECT* lprc, HBRUSH hbr)
        {
            DetourGuard _detourGuard;
            auto result = g_origFillRect(hdc, lprc, hbr);
            RecordForDc(GlassPatchTraceFillRect, hdc, _ReturnAddress(), lprc, SolidBrushColor(hbr), 0, 0, ReturnValueOf(result), nullptr, 0, reinterpret_cast<UINT64>(lprc), reinterpret_cast<UINT64>(hbr));
                        return result;
        }

        BOOL WINAPI Probe_Rectangle(HDC hdc, int l, int t, int r, int b)
        {
            DetourGuard _detourGuard;
            RECT rect{ l, t, r, b };
            auto result = g_origRectangle(hdc, l, t, r, b);
            RecordForDc(GlassPatchTraceRectangle, hdc, _ReturnAddress(), &rect, 0, 0, 0, ReturnValueOf(result));
                        return result;
        }

        BOOL WINAPI Probe_StretchBlt(HDC hdc, int xDest, int yDest, int cxDest, int cyDest,
                                     HDC hdcSrc, int xSrc, int ySrc, int cxSrc, int cySrc,
                                     DWORD rop)
        {
            DetourGuard _detourGuard;
            RECT r{ xDest, yDest, xDest + cxDest, yDest + cyDest };
            auto result = g_origStretchBlt(hdc, xDest, yDest, cxDest, cyDest, hdcSrc, xSrc, ySrc, cxSrc, cySrc, rop);
            RecordForDc(GlassPatchTraceStretchBlt, hdc, _ReturnAddress(), &r, 0, static_cast<LONG>(rop), 0, ReturnValueOf(result));
                        return result;
        }

        COLORREF WINAPI Probe_SetBkColor(HDC hdc, COLORREF crColor)
        {
            DetourGuard _detourGuard;
            auto result = g_origSetBkColor(hdc, crColor);
            RecordForDc(GlassPatchTraceSetBkColor, hdc, _ReturnAddress(), nullptr, crColor, 0, 0, ReturnValueOf(result));
                        return result;
        }

        COLORREF WINAPI Probe_SetDCBrushColor(HDC hdc, COLORREF color)
        {
            DetourGuard _detourGuard;
            auto result = g_origSetDCBrushColor(hdc, color);
            RecordForDc(GlassPatchTraceSetDCBrushColor, hdc, _ReturnAddress(), nullptr, color, 0, 0, ReturnValueOf(result));
                        return result;
        }

        HBRUSH WINAPI Probe_CreateSolidBrush(COLORREF crColor)
        {
            DetourGuard _detourGuard;
            auto result = g_origCreateSolidBrush(crColor);
            // DC-less вызов: группируем под внешней сессией (BeginPaint),
            // а не под вложенным CreateCompatibleDC.
            if (HWND host = TopSessionHwnd())
                Record(GlassPatchTraceCreateSolidBrush, host, nullptr, crColor, 0, 0, _ReturnAddress(),
                       BaseSessionDc(), ReturnValueOf(result));
            return result;
        }

        HPEN WINAPI Probe_CreatePen(int iStyle, int cWidth, COLORREF color)
        {
            DetourGuard _detourGuard;
            auto result = g_origCreatePen(iStyle, cWidth, color);
            // Стиль/ширина/цвет — в part/state/color: разворот объекта
            // в студии показывает их параметрами создания.
            if (HWND host = TopSessionHwnd())
                Record(GlassPatchTraceCreatePen, host, nullptr, color, iStyle, cWidth, _ReturnAddress(),
                       BaseSessionDc(), ReturnValueOf(result));
            return result;
        }

        HFONT WINAPI Probe_CreateFontW(int cHeight, int cWidth, int cEscapement, int cOrientation,
                                       int cWeight, BYTE bItalic, BYTE bUnderline, BYTE bStrikeOut,
                                       BYTE iCharSet, BYTE iOutPrecision, BYTE iClipPrecision,
                                       BYTE iQuality, BYTE iPitchAndFamily, LPCWSTR pszFaceName)
        {
            DetourGuard _detourGuard;
            // Имя гарнитуры — в текстовое поле записи; высота/вес —
            // в part/state. Остальные поля LOGFONT в слоты записи не влезают.
            wchar_t faceName[64] = {};
            DWORD faceLength = 0;
            if (pszFaceName)
            {
                faceLength = static_cast<DWORD>(wcslen(pszFaceName));
                const DWORD copied = faceLength < _countof(faceName) - 1 ? faceLength : _countof(faceName) - 1;
                for (DWORD i = 0; i < copied; ++i)
                    faceName[i] = pszFaceName[i];
            }
            auto result = g_origCreateFontW(cHeight, cWidth, cEscapement, cOrientation, cWeight,
                                            bItalic, bUnderline, bStrikeOut, iCharSet, iOutPrecision,
                                            iClipPrecision, iQuality, iPitchAndFamily, pszFaceName);
            if (HWND host = TopSessionHwnd())
                Record(GlassPatchTraceCreateFontW, host, nullptr, 0, cHeight, cWeight, _ReturnAddress(),
                       BaseSessionDc(), ReturnValueOf(result),
                       faceLength ? faceName : nullptr, faceLength);
            return result;
        }

        HBRUSH WINAPI Probe_GetSysColorBrush(int nIndex)
        {
            DetourGuard _detourGuard;
            auto result = g_origGetSysColorBrush(nIndex);
            if (HWND host = TopSessionHwnd())
                Record(GlassPatchTraceGetSysColorBrush, host, nullptr, 0, nIndex, 0, _ReturnAddress(),
                       BaseSessionDc(), ReturnValueOf(result));
            return result;
        }

        HGDIOBJ WINAPI Probe_GetStockObject(int fnObject)
        {
            DetourGuard _detourGuard;
            auto result = g_origGetStockObject(fnObject);
            if (HWND host = TopSessionHwnd())
                Record(GlassPatchTraceGetStockObject, host, nullptr, 0, fnObject, 0, _ReturnAddress(),
                       BaseSessionDc(), ReturnValueOf(result));
            return result;
        }

        COLORREF WINAPI Probe_GetSysColor(int nIndex)
        {
            DetourGuard _detourGuard;
            auto result = g_origGetSysColor(nIndex);
            if (HWND host = TopSessionHwnd())
                Record(GlassPatchTraceGetSysColor, host, nullptr, 0, nIndex, 0, _ReturnAddress(),
                       BaseSessionDc(), ReturnValueOf(result));
            return result;
        }

        int WINAPI Probe_SetDIBits(HDC hdc, HBITMAP hbm, UINT uStartIndex, UINT cDIBits,
                                   const VOID* lpBits, const BITMAPINFO* lpbmi, UINT fuUsage)
        {
            DetourGuard _detourGuard;
            auto result = g_origSetDIBits(hdc, hbm, uStartIndex, cDIBits, lpBits, lpbmi, fuUsage);
            RecordForDc(GlassPatchTraceSetDIBits, hdc, _ReturnAddress(), nullptr, 0, 0, 0, ReturnValueOf(result));
                        return result;
        }

        BOOL WINAPI Probe_GradientFill(HDC hdc, PTRIVERTEX pVertex, ULONG nVertex,
                                       PVOID pMesh, ULONG nMesh, ULONG dwMode)
        {
            DetourGuard _detourGuard;
            BOOL result = g_origGradientFill(hdc, pVertex, nVertex, pMesh, nMesh, dwMode);
            RECT bounds{ 0, 0, 0, 0 };
            if (pVertex && nVertex)
            {
                const ULONG n = nVertex < 64 ? nVertex : 64;
                bounds = { pVertex[0].x, pVertex[0].y, pVertex[0].x, pVertex[0].y };
                for (ULONG vi = 1; vi < n; ++vi)
                {
                    if (pVertex[vi].x < bounds.left) bounds.left = pVertex[vi].x;
                    if (pVertex[vi].y < bounds.top) bounds.top = pVertex[vi].y;
                    if (pVertex[vi].x > bounds.right) bounds.right = pVertex[vi].x;
                    if (pVertex[vi].y > bounds.bottom) bounds.bottom = pVertex[vi].y;
                }
                RecordForDc(GlassPatchTraceGradientFill, hdc, _ReturnAddress(), &bounds, 0, 0, 0,
                            ReturnValueOf(result));
            }
            else
            {
                RecordForDc(GlassPatchTraceGradientFill, hdc, _ReturnAddress(), nullptr, 0, 0, 0,
                            ReturnValueOf(result));
            }
            return result;
        }

        BOOL WINAPI Probe_GdiDrawStream(HDC dc, ULONG bytes, void* stream)
        {
            DetourGuard _detourGuard;
            BOOL result = g_origGdiDrawStream(dc, bytes, stream);
            // bytes -> themePart-слот (как флаги в text-out API).
            RecordForDc(GlassPatchTraceGdiDrawStream, dc, _ReturnAddress(), nullptr, 0,
                        static_cast<LONG>(bytes), 0, ReturnValueOf(result));
            return result;
        }

        HRESULT WINAPI Probe_GetThemeColor(HTHEME hTheme, int iPartId, int iStateId,
                                            int iPropId, COLORREF* pColor)
        {
            DetourGuard _detourGuard;
            // pColor — out-аргумент: значение, которое там лежало до вызова,
            // снимается здесь, иначе после записи оно потеряно. iPropId кольцу
            // показать негде, ему отдан слот arg0.
            Prefetched pre;
            if (pColor)
            {
                pre.pre0 = static_cast<UINT64>(*pColor);
                pre.flags |= 1u;
            }
            pre.arg0 = iPropId;
            pre.flags |= 4u;
            const ThemeRef theme = ThemeOf(hTheme);
            HRESULT result = g_origGetThemeColor(hTheme, iPartId, iStateId, iPropId, pColor);
            // Без DC в сигнатуре: под внешней сессией (BeginPaint/GetDC),
            // цвет — только при успехе; part/state — partId/stateId.
            if (HWND host = TopSessionHwnd())
                Record(GlassPatchTraceGetThemeColor, host, nullptr,
                       SUCCEEDED(result) && pColor ? *pColor : 0, iPartId, iStateId,
                       _ReturnAddress(), BaseSessionDc(), ReturnValueOf(result),
                       nullptr, 0, 0, theme.handle, pre, theme.className);
            return result;
        }

        // ── Объекты, регионы и состояние DC ────────────────────────────────
        LONG ObjectTag(const void* object) noexcept
        {
            // В 88-байтовой записи нет второго 64-битного поля. Младшие 32
            // бита дескриптора достаточно для диагностики; возврат API остаётся
            // полным 64-битным значением в returnValue.
            return static_cast<LONG>(reinterpret_cast<UINT_PTR>(object));
        }

        void RecordForObject(DWORD apiId, void* returnAddress,
                             const RECT* rect, LONG part, LONG state,
                             UINT64 returnValue, UINT64 objectHandle = 0) noexcept
        {
            if (HWND host = TopSessionHwnd())
                Record(apiId, host, rect, 0, part, state, returnAddress,
                       TopSessionDc(), returnValue, nullptr, 0, 0, objectHandle);
            else
                DbgInc(kGlassPatchTraceDbgNoDcOwner);
        }

        HGDIOBJ WINAPI Probe_SelectObject(HDC hdc, HGDIOBJ object)
        {
            DetourGuard _detourGuard;
            // Снапшот содержимого объекта в момент выбора: объект мог быть
            // создан до начала трассы или вне paint-сессии и отсутствовать
            // в карте создания студии. Вид объекта (1 brush, 2 pen,
            // 3 extpen, 4 font, 5 bitmap, 6 region, 7 memdc, 8 dc,
            // 9 pal, 10 — прочий с сырым типом в bottom) — в rect-слоты,
            // стиль — в state, цвет — в color; у шрифта имя гарнитуры
            // идёт в текстовое поле записи. Читаем через g_orig*:
            // собственные детуры GetObject* не должны писать лишних строк.
            RECT snap{ 0, 0, 0, 0 };
            DWORD snapColor = 0;
            LONG snapState = 0;
            wchar_t faceName[64] = {};
            DWORD faceLength = 0;
            if (object)
            {
                switch (g_origGetObjectType(object))
                {
                    case OBJ_BRUSH:
                    {
                        LOGBRUSH lb{};
                        snap.left = 1;
                        if (g_origGetObjectW(object, sizeof(lb), &lb))
                        {
                            snap.top = static_cast<LONG>(lb.lbHatch);
                            snapColor = static_cast<DWORD>(lb.lbColor);
                            snapState = static_cast<LONG>(lb.lbStyle);
                        }
                        break;
                    }
                    case OBJ_PEN:
                    {
                        LOGPEN lp{};
                        snap.left = 2;
                        if (g_origGetObjectW(object, sizeof(lp), &lp))
                        {
                            snap.top = lp.lopnWidth.x;
                            snap.right = lp.lopnWidth.y;
                            snapColor = static_cast<DWORD>(lp.lopnColor);
                            snapState = lp.lopnStyle;
                        }
                        break;
                    }
                    case OBJ_EXTPEN:
                    {
                        // EXTLOGPEN переменной длины (elpStyle[]): буфер
                        // с запасом; читаем поля заголовка до elpHatch.
                        BYTE buf[64] = {};
                        snap.left = 3;
                        if (g_origGetObjectW(object, sizeof(buf), buf) >= 20)
                        {
                            const auto* elp = reinterpret_cast<const EXTLOGPEN*>(buf);
                            snap.top = static_cast<LONG>(elp->elpWidth);
                            snap.bottom = static_cast<LONG>(elp->elpHatch);
                            snapColor = static_cast<DWORD>(elp->elpColor);
                            snapState = static_cast<LONG>(elp->elpPenStyle);
                        }
                        break;
                    }
                    case OBJ_FONT:
                    {
                        LOGFONTW lf{};
                        snap.left = 4;
                        if (g_origGetObjectW(object, sizeof(lf), &lf))
                        {
                            snap.top = lf.lfHeight;
                            snap.right = lf.lfWeight;
                            snap.bottom = lf.lfCharSet;
                            faceLength = static_cast<DWORD>(wcslen(lf.lfFaceName));
                            const DWORD copied = faceLength < _countof(faceName) - 1 ? faceLength : _countof(faceName) - 1;
                            for (DWORD i = 0; i < copied; ++i)
                                faceName[i] = lf.lfFaceName[i];
                        }
                        break;
                    }
                    case OBJ_BITMAP:
                    {
                        BITMAP bm{};
                        snap.left = 5;
                        if (g_origGetObjectW(object, sizeof(bm), &bm))
                        {
                            snap.top = bm.bmWidth;
                            snap.right = bm.bmHeight;
                            snap.bottom = bm.bmPlanes;
                            snapState = bm.bmBitsPixel;
                        }
                        break;
                    }
                    case OBJ_REGION: snap.left = 6; break;
                    case OBJ_MEMDC: snap.left = 7; break;
                    case OBJ_DC: snap.left = 8; break;
                    case OBJ_PAL: snap.left = 9; break;
                    default:
                        snap.left = 10;
                        snap.bottom = g_origGetObjectType(object);
                        break;
                }
            }
            auto result = g_origSelectObject(hdc, object);
            RecordForDc(GlassPatchTraceSelectObject, hdc, _ReturnAddress(),
                        snap.left ? &snap : nullptr,
                        snapColor, ObjectTag(object), snapState, ReturnValueOf(result),
                        faceLength ? faceName : nullptr, faceLength, 0,
                        reinterpret_cast<UINT64>(object));
            return result;
        }

        BOOL WINAPI Probe_DeleteObject(HGDIOBJ object)
        {
            DetourGuard _detourGuard;
            auto result = g_origDeleteObject(object);
            RecordForObject(GlassPatchTraceDeleteObject, _ReturnAddress(),
                            nullptr, ObjectTag(object), 0, ReturnValueOf(result), reinterpret_cast<UINT64>(object));
            return result;
        }

        HBITMAP WINAPI Probe_CreateCompatibleBitmap(HDC hdc, int width, int height)
        {
            DetourGuard _detourGuard;
            auto result = g_origCreateCompatibleBitmap(hdc, width, height);
            RECT rect{ 0, 0, width, height };
            RecordForDc(GlassPatchTraceCreateCompatibleBitmap, hdc, _ReturnAddress(),
                        &rect, 0, 0, 0, ReturnValueOf(result));
            return result;
        }

        int WINAPI Probe_GetObjectW(HGDIOBJ object, int bufferSize, LPVOID buffer)
        {
            DetourGuard _detourGuard;
            auto result = g_origGetObjectW(object, bufferSize, buffer);
            RecordForObject(GlassPatchTraceGetObjectW, _ReturnAddress(),
                            nullptr, ObjectTag(object), bufferSize, ReturnValueOf(result), reinterpret_cast<UINT64>(object));
            return result;
        }

        int WINAPI Probe_GetObjectType(HGDIOBJ object)
        {
            DetourGuard _detourGuard;
            auto result = g_origGetObjectType(object);
            RecordForObject(GlassPatchTraceGetObjectType, _ReturnAddress(),
                            nullptr, ObjectTag(object), 0, ReturnValueOf(result), reinterpret_cast<UINT64>(object));
            return result;
        }

        HRGN WINAPI Probe_CreateRectRgn(int left, int top, int right, int bottom)
        {
            DetourGuard _detourGuard;
            auto result = g_origCreateRectRgn(left, top, right, bottom);
            RECT rect{ left, top, right, bottom };
            RecordForObject(GlassPatchTraceCreateRectRgn, _ReturnAddress(),
                            &rect, 0, 0, ReturnValueOf(result));
            return result;
        }

        int WINAPI Probe_GetClipRgn(HDC hdc, HRGN region)
        {
            DetourGuard _detourGuard;
            auto result = g_origGetClipRgn(hdc, region);
            RecordForDc(GlassPatchTraceGetClipRgn, hdc, _ReturnAddress(), nullptr,
                        0, ObjectTag(region), 0, ReturnValueOf(result));
            return result;
        }

        int WINAPI Probe_SelectClipRgn(HDC hdc, HRGN region)
        {
            DetourGuard _detourGuard;
            auto result = g_origSelectClipRgn(hdc, region);
            RecordForDc(GlassPatchTraceSelectClipRgn, hdc, _ReturnAddress(), nullptr,
                        0, ObjectTag(region), 0, ReturnValueOf(result));
            return result;
        }

        int WINAPI Probe_ExtSelectClipRgn(HDC hdc, HRGN region, int mode)
        {
            DetourGuard _detourGuard;
            auto result = g_origExtSelectClipRgn(hdc, region, mode);
            RecordForDc(GlassPatchTraceExtSelectClipRgn, hdc, _ReturnAddress(), nullptr,
                        0, ObjectTag(region), mode, ReturnValueOf(result));
            return result;
        }

        int WINAPI Probe_IntersectClipRect(HDC hdc, int left, int top, int right, int bottom)
        {
            DetourGuard _detourGuard;
            auto result = g_origIntersectClipRect(hdc, left, top, right, bottom);
            RECT rect{ left, top, right, bottom };
            RecordForDc(GlassPatchTraceIntersectClipRect, hdc, _ReturnAddress(),
                        &rect, 0, 0, 0, ReturnValueOf(result));
            return result;
        }

        int WINAPI Probe_ExcludeClipRect(HDC hdc, int left, int top, int right, int bottom)
        {
            DetourGuard _detourGuard;
            auto result = g_origExcludeClipRect(hdc, left, top, right, bottom);
            RECT rect{ left, top, right, bottom };
            RecordForDc(GlassPatchTraceExcludeClipRect, hdc, _ReturnAddress(),
                        &rect, 0, 0, 0, ReturnValueOf(result));
            return result;
        }

        int WINAPI Probe_GetRandomRgn(HDC hdc, HRGN region, int count)
        {
            DetourGuard _detourGuard;
            auto result = g_origGetRandomRgn(hdc, region, count);
            RecordForDc(GlassPatchTraceGetRandomRgn, hdc, _ReturnAddress(), nullptr,
                        0, ObjectTag(region), count, ReturnValueOf(result));
            return result;
        }

        int WINAPI Probe_OffsetRgn(HRGN region, int x, int y)
        {
            DetourGuard _detourGuard;
            auto result = g_origOffsetRgn(region, x, y);
            RECT rect{ x, y, x, y };
            RecordForObject(GlassPatchTraceOffsetRgn, _ReturnAddress(),
                            &rect, 0, 0, ReturnValueOf(result));
            return result;
        }

        DWORD WINAPI Probe_GetLayout(HDC hdc)
        {
            DetourGuard _detourGuard;
            auto result = g_origGetLayout(hdc);
            RecordForDc(GlassPatchTraceGetLayout, hdc, _ReturnAddress(), nullptr,
                        0, static_cast<LONG>(result), 0, ReturnValueOf(result));
            return result;
        }

        UINT WINAPI Probe_GetBoundsRect(HDC hdc, LPRECT rect, UINT flags)
        {
            DetourGuard _detourGuard;
            // rect — out-аргумент: «до вызова» здесь осмысленно, буфер вызова
            // обычно хранит предыдущие границы DC.
            Prefetched pre;
            if (rect)
            {
                pre.pre0 = PackPair(rect->left, rect->top);
                pre.pre1 = PackPair(rect->right, rect->bottom);
                pre.flags |= 3u;
            }
            auto result = g_origGetBoundsRect(hdc, rect, flags);
            RecordForDc(GlassPatchTraceGetBoundsRect, hdc, _ReturnAddress(), rect,
                        0, static_cast<LONG>(flags), 0, ReturnValueOf(result), nullptr, 0,
                        reinterpret_cast<UINT64>(rect), 0, pre);
            return result;
        }

        UINT WINAPI Probe_SetBoundsRect(HDC hdc, const RECT* rect, UINT flags)
        {
            DetourGuard _detourGuard;
            auto result = g_origSetBoundsRect(hdc, rect, flags);
            RecordForDc(GlassPatchTraceSetBoundsRect, hdc, _ReturnAddress(), rect,
                        0, static_cast<LONG>(flags), 0, ReturnValueOf(result), nullptr, 0, reinterpret_cast<UINT64>(rect));
            return result;
        }

        int WINAPI Probe_SetBkMode(HDC hdc, int mode)
        {
            DetourGuard _detourGuard;
            auto result = g_origSetBkMode(hdc, mode);
            RecordForDc(GlassPatchTraceSetBkMode, hdc, _ReturnAddress(), nullptr,
                        0, mode, 0, ReturnValueOf(result));
            return result;
        }

        COLORREF WINAPI Probe_SetTextColor(HDC hdc, COLORREF color)
        {
            DetourGuard _detourGuard;
            auto result = g_origSetTextColor(hdc, color);
            RecordForDc(GlassPatchTraceSetTextColor, hdc, _ReturnAddress(), nullptr,
                        color, 0, 0, ReturnValueOf(result));
            return result;
        }

        BOOL WINAPI Probe_GetTextMetricsW(HDC hdc, LPTEXTMETRICW metrics)
        {
            DetourGuard _detourGuard;
            auto result = g_origGetTextMetricsW(hdc, metrics);
            RecordForDc(GlassPatchTraceGetTextMetricsW, hdc, _ReturnAddress(), nullptr,
                        0, 0, 0, ReturnValueOf(result));
            return result;
        }

        BOOL WINAPI Probe_MoveToEx(HDC hdc, int x, int y, LPPOINT point)
        {
            DetourGuard _detourGuard;
            auto result = g_origMoveToEx(hdc, x, y, point);
            RECT rect{ x, y, x, y };
            RecordForDc(GlassPatchTraceMoveToEx, hdc, _ReturnAddress(),
                        &rect, 0, 0, 0, ReturnValueOf(result));
            return result;
        }

        UINT WINAPI Probe_SetTextAlign(HDC hdc, UINT mode)
        {
            DetourGuard _detourGuard;
            auto result = g_origSetTextAlign(hdc, mode);
            RecordForDc(GlassPatchTraceSetTextAlign, hdc, _ReturnAddress(), nullptr,
                        0, static_cast<LONG>(mode), 0, ReturnValueOf(result));
            return result;
        }

        int WINAPI Probe_GetDeviceCaps(HDC hdc, int index)
        {
            DetourGuard _detourGuard;
            auto result = g_origGetDeviceCaps(hdc, index);
            RecordForDc(GlassPatchTraceGetDeviceCaps, hdc, _ReturnAddress(), nullptr,
                        0, index, 0, ReturnValueOf(result));
            return result;
        }

        BOOL WINAPI Probe_GdiFlush()
        {
            DetourGuard _detourGuard;
            auto result = g_origGdiFlush();
            if (HWND host = TopSessionHwnd())
                Record(GlassPatchTraceGdiFlush, host, nullptr, 0, 0, 0, _ReturnAddress(),
                       TopSessionDc(), ReturnValueOf(result));
            else
                DbgInc(kGlassPatchTraceDbgNoDcOwner);
            return result;
        }

        // ── Окно / DWM / buffered paint ────────────────────────────────────
        BOOL WINAPI Probe_AnimateWindow(HWND hWnd, DWORD dwTime, DWORD dwFlags)
        {
            DetourGuard _detourGuard;
            auto result = g_origAnimateWindow(hWnd, dwTime, dwFlags);
            Record(GlassPatchTraceAnimateWindow, hWnd, nullptr, 0, static_cast<LONG>(dwFlags), 0, _ReturnAddress(), nullptr, ReturnValueOf(result));
                        return result;
        }

        // SetClassLongPtrW returns a pointer-sized ULONG_PTR; returning LONG
        // would truncate the previous class value in 64-bit processes.
        ULONG_PTR WINAPI Probe_SetClassLongPtrW(HWND hWnd, int nIndex, LONG_PTR dwNewLong)
        {
            DetourGuard _detourGuard;
            auto result = g_origSetClassLongPtrW(hWnd, nIndex, dwNewLong);
            Record(GlassPatchTraceSetClassLongPtrW, hWnd, nullptr, 0, nIndex, 0, _ReturnAddress(), nullptr, ReturnValueOf(result));
                        return result;
        }

        HRESULT WINAPI Probe_DwmExtendFrameIntoClientArea(HWND hWnd, const MARGINS* pMarInset)
        {
            DetourGuard _detourGuard;
            auto result = g_origDwmExtendFrameIntoClientArea(hWnd, pMarInset);
            Record(GlassPatchTraceDwmExtendFrameIntoClientArea, hWnd, nullptr, 0, 0, 0, _ReturnAddress(), nullptr, ReturnValueOf(result));
                        return result;
        }

        HRESULT WINAPI Probe_DwmSetWindowAttribute(HWND hWnd, DWORD dwAttribute,
                                                   LPCVOID pvAttribute, DWORD cbAttribute)
        {
            DetourGuard _detourGuard;
            auto result = g_origDwmSetWindowAttribute(hWnd, dwAttribute, pvAttribute, cbAttribute);
            Record(GlassPatchTraceDwmSetWindowAttribute, hWnd, nullptr, 0, static_cast<LONG>(dwAttribute), 0, _ReturnAddress(), nullptr, ReturnValueOf(result));
                        return result;
        }

        HRESULT WINAPI Probe_DwmEnableBlurBehindWindow(HWND hWnd, const DWM_BLURBEHIND* pBlurBehind)
        {
            DetourGuard _detourGuard;
            auto result = g_origDwmEnableBlurBehindWindow(hWnd, pBlurBehind);
            Record(GlassPatchTraceDwmEnableBlurBehindWindow, hWnd, nullptr, 0, 0, 0, _ReturnAddress(), nullptr, ReturnValueOf(result));
                        return result;
        }

        BOOL WINAPI Probe_SetWindowCompositionAttribute(HWND hWnd, SwcaData* pData)
        {
            DetourGuard _detourGuard;
            auto result = g_origSetWindowCompositionAttribute(hWnd, pData);
            Record(GlassPatchTraceSetWindowCompositionAttribute, hWnd, nullptr, 0, pData ? static_cast<LONG>(pData->dwAttribute) : 0, 0, _ReturnAddress(), nullptr, ReturnValueOf(result));
                        return result;
        }

        HPAINTBUFFER WINAPI Probe_BeginBufferedPaint(HDC hdcFrom, const RECT* prc,
                                                    BP_BUFFERFORMAT dwClearType,
                                                    BP_PAINTPARAMS* pbpp, HDC* phdc)
        {
            DetourGuard _detourGuard;
            auto result = g_origBeginBufferedPaint(hdcFrom, prc, dwClearType, pbpp, phdc);
            RecordForDc(GlassPatchTraceBeginBufferedPaint, hdcFrom, _ReturnAddress(), prc, 0, 0, 0, ReturnValueOf(result), nullptr, 0, reinterpret_cast<UINT64>(prc));
                        return result;
        }

        BOOL WINAPI Probe_EndBufferedPaint(HPAINTBUFFER hpb, BOOL fUpdateTarget)
        {
            DetourGuard _detourGuard;
            BOOL result = g_origEndBufferedPaint(hpb, fUpdateTarget);
            RecordForCurrentSession(GlassPatchTraceEndBufferedPaint, _ReturnAddress(),
                                    nullptr, 0, fUpdateTarget, 0, ReturnValueOf(result));
            return result;
        }

        HRESULT WINAPI Probe_BufferedPaintClear(HPAINTBUFFER hpb, const RECT* prc)
        {
            DetourGuard _detourGuard;
            HRESULT result = g_origBufferedPaintClear(hpb, prc);
            RecordForCurrentSession(GlassPatchTraceBufferedPaintClear, _ReturnAddress(),
                                    prc, 0, 0, 0, ReturnValueOf(result), nullptr, 0, reinterpret_cast<UINT64>(prc));
            return result;
        }

        HRESULT WINAPI Probe_BufferedPaintSetAlpha(HPAINTBUFFER hpb, const RECT* prc, BYTE dwAlpha)
        {
            DetourGuard _detourGuard;
            HRESULT result = g_origBufferedPaintSetAlpha(hpb, prc, dwAlpha);
            RecordForCurrentSession(GlassPatchTraceBufferedPaintSetAlpha, _ReturnAddress(),
                                    prc, dwAlpha, 0, 0, ReturnValueOf(result), nullptr, 0, reinterpret_cast<UINT64>(prc));
            return result;
        }

        HRESULT WINAPI Probe_SetSystemVisualStyle(LPCWSTR lpPath, LPCWSTR lpOverridePath,
                                                  LPCWSTR lpOverrideExeName, int i)
        {
            DetourGuard _detourGuard;
            HRESULT result = g_origSetSystemVisualStyle(lpPath, lpOverridePath, lpOverrideExeName, i);
            RecordForCurrentSession(GlassPatchTraceSetSystemVisualStyle, _ReturnAddress(),
                                    nullptr, 0, i, 0, ReturnValueOf(result));
            return result;
        }


        // ── Потоки цели (как в PaintTrace: DetourUpdateThread до Commit) ────
        HANDLE g_updThreadHandles[512]{};
        DWORD g_updThreadCount = 0;

        void CloseUpdatedThreadHandles() noexcept
        {
            for (DWORD i = 0; i < g_updThreadCount; ++i)
                CloseHandle(g_updThreadHandles[i]);
            g_updThreadCount = 0;
        }

        bool UpdateAllThreads() noexcept
        {
            CloseUpdatedThreadHandles();
            const DWORD selfId = GetCurrentThreadId();
            const DWORD selfPid = GetCurrentProcessId();
            DWORD threadIds[512]{};
            DWORD count = 0;
            HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
            if (snap == INVALID_HANDLE_VALUE)
                return false;
            THREADENTRY32 entry{};
            entry.dwSize = sizeof(entry);
            if (!Thread32First(snap, &entry))
            {
                CloseHandle(snap);
                return false;
            }
            do
            {
                if (entry.th32OwnerProcessID == selfPid && entry.th32ThreadID != selfId)
                {
                    if (count >= static_cast<DWORD>(_countof(threadIds)))
                    {
                        CloseHandle(snap);
                        return false; // never install/detach with a partial thread set
                    }
                    threadIds[count++] = entry.th32ThreadID;
                }
            } while (Thread32Next(snap, &entry));
            CloseHandle(snap);
            bool ok = DetourUpdateThread(GetCurrentThread()) == NO_ERROR;
            for (DWORD i = 0; i < count; ++i)
            {
                HANDLE thread = OpenThread(THREAD_SUSPEND_RESUME, FALSE, threadIds[i]);
                if (!thread)
                {
                    // The thread may have exited after the snapshot. Any
                    // other failure means not every target thread was updated.
                    if (GetLastError() != ERROR_INVALID_PARAMETER)
                        ok = false;
                    continue;
                }
                if (g_updThreadCount < static_cast<DWORD>(_countof(g_updThreadHandles)))
                    g_updThreadHandles[g_updThreadCount++] = thread;
                if (DetourUpdateThread(thread) != NO_ERROR)
                    ok = false;
            }
            return ok;
        }

        // ── Attach / Detach ─────────────────────────────────────────────────
        // Два независимых типа: decltype(&::Api) у перегруженных API
        // (тема, buffered paint) берёт первую перегрузку, и детур может
        // отличаться от неё только порядком/const-ness параметров —
        // ABI (stdcall, те же слоты) совпадает.
        template <typename Orig, typename Detour>
        bool AttachOne(Orig& orig, Detour detour)
        {
            return DetourAttach(reinterpret_cast<PVOID*>(&orig),
                                reinterpret_cast<PVOID>(detour)) == NO_ERROR;
        }

        bool ResolveOrdinalOnly() noexcept
        {
            if (HMODULE user32 = GetModuleHandleW(L"user32.dll"))
                g_origSetWindowCompositionAttribute = reinterpret_cast<SetWindowCompositionAttribute_fn>(
                    GetProcAddress(user32, "SetWindowCompositionAttribute"));
            HMODULE uxtheme = GetModuleHandleW(L"uxtheme.dll");
            if (uxtheme)
            {
                g_origDrawTextWithGlow = reinterpret_cast<DrawTextWithGlow_t>(
                    GetProcAddress(uxtheme, MAKEINTRESOURCEA(126)));
                g_origSetSystemVisualStyle = reinterpret_cast<SetSystemVisualStyle_t>(
                    GetProcAddress(uxtheme, MAKEINTRESOURCEA(65)));
            }
            HMODULE dui = GetModuleHandleW(L"dui70.dll");
            if (dui)
            {
                void* p = reinterpret_cast<void*>(GetProcAddress(
                    dui, "?PaintBackground@Element@DirectUI@@QEAAXPEAUHDC__@@PEAVValue@2@AEBUtagRECT@@222@Z"));
                g_origDuiPaintBackground = reinterpret_cast<DuiPaintBackground_t>(p);
            }
            if (HMODULE gdi32 = GetModuleHandleW(L"gdi32.dll"))
                g_origGdiDrawStream = reinterpret_cast<GdiDrawStream_fn>(
                    GetProcAddress(gdi32, "GdiDrawStream"));
            HMODULE gdi32full = GetModuleHandleW(L"gdi32full.dll");
            if (!g_origGdiDrawStream && gdi32full)
                g_origGdiDrawStream = reinterpret_cast<GdiDrawStream_fn>(
                    GetProcAddress(gdi32full, "GdiDrawStream"));
            return g_origDrawTextWithGlow != nullptr;
        }

        bool InstallAll() noexcept
        {
            if (DetourTransactionBegin() != NO_ERROR)
                return false;
            const ULONGLONG installT0 = GetTickCount64();
            if (!UpdateAllThreads())
            {
                DetourTransactionAbort();
                CloseUpdatedThreadHandles();
                return false;
            }
            const ULONGLONG installT1 = GetTickCount64();
            bool ok = true;
            ok = AttachOne(g_origBeginPaint, Probe_BeginPaint) && ok;
            ok = AttachOne(g_origEndPaint, Probe_EndPaint) && ok;
            ok = AttachOne(g_origGetDC, Probe_GetDC) && ok;
            ok = AttachOne(g_origGetDCEx, Probe_GetDCEx) && ok;
            ok = AttachOne(g_origReleaseDC, Probe_ReleaseDC) && ok;
            ok = AttachOne(g_origCreateCompatibleDC, Probe_CreateCompatibleDC) && ok;
            ok = AttachOne(g_origDeleteDC, Probe_DeleteDC) && ok;
            if (ApiEnabled(GlassPatchTraceDrawThemeBackground)) ok = AttachOne(g_origDrawThemeBackground, Probe_DrawThemeBackground) && ok;
            if (ApiEnabled(GlassPatchTraceDrawThemeBackgroundEx)) ok = AttachOne(g_origDrawThemeBackgroundEx, Probe_DrawThemeBackgroundEx) && ok;
            if (ApiEnabled(GlassPatchTraceDrawThemeText)) ok = AttachOne(g_origDrawThemeText, Probe_DrawThemeText) && ok;
            if (ApiEnabled(GlassPatchTraceDrawThemeTextEx)) ok = AttachOne(g_origDrawThemeTextEx, Probe_DrawThemeTextEx) && ok;
            if (ApiEnabled(GlassPatchTraceDrawTextW)) ok = AttachOne(g_origDrawTextW, Probe_DrawTextW) && ok;
            if (ApiEnabled(GlassPatchTraceDrawTextA)) ok = AttachOne(g_origDrawTextA, Probe_DrawTextA) && ok;
            if (ApiEnabled(GlassPatchTraceDrawTextExW)) ok = AttachOne(g_origDrawTextExW, Probe_DrawTextExW) && ok;
            if (ApiEnabled(GlassPatchTraceDrawTextExA)) ok = AttachOne(g_origDrawTextExA, Probe_DrawTextExA) && ok;
            if (ApiEnabled(GlassPatchTraceExtTextOutW)) ok = AttachOne(g_origExtTextOutW, Probe_ExtTextOutW) && ok;
            if (ApiEnabled(GlassPatchTraceExtTextOutA)) ok = AttachOne(g_origExtTextOutA, Probe_ExtTextOutA) && ok;
            if (ApiEnabled(GlassPatchTraceTextOutW)) ok = AttachOne(g_origTextOutW, Probe_TextOutW) && ok;
            if (ApiEnabled(GlassPatchTraceTextOutA)) ok = AttachOne(g_origTextOutA, Probe_TextOutA) && ok;
            if (ApiEnabled(GlassPatchTraceTabbedTextOutW)) ok = AttachOne(g_origTabbedTextOutW, Probe_TabbedTextOutW) && ok;
            if (ApiEnabled(GlassPatchTraceTabbedTextOutA)) ok = AttachOne(g_origTabbedTextOutA, Probe_TabbedTextOutA) && ok;
            if (ApiEnabled(GlassPatchTraceBitBlt)) ok = AttachOne(g_origBitBlt, Probe_BitBlt) && ok;
            if (ApiEnabled(GlassPatchTracePatBlt)) ok = AttachOne(g_origPatBlt, Probe_PatBlt) && ok;
            if (ApiEnabled(GlassPatchTraceFillRect)) ok = AttachOne(g_origFillRect, Probe_FillRect) && ok;
            if (ApiEnabled(GlassPatchTraceRectangle)) ok = AttachOne(g_origRectangle, Probe_Rectangle) && ok;
            if (ApiEnabled(GlassPatchTraceStretchBlt)) ok = AttachOne(g_origStretchBlt, Probe_StretchBlt) && ok;
            if (ApiEnabled(GlassPatchTraceSetBkColor)) ok = AttachOne(g_origSetBkColor, Probe_SetBkColor) && ok;
            if (ApiEnabled(GlassPatchTraceSetDCBrushColor)) ok = AttachOne(g_origSetDCBrushColor, Probe_SetDCBrushColor) && ok;
            if (ApiEnabled(GlassPatchTraceCreateSolidBrush)) ok = AttachOne(g_origCreateSolidBrush, Probe_CreateSolidBrush) && ok;
            if (ApiEnabled(GlassPatchTraceCreatePen)) ok = AttachOne(g_origCreatePen, Probe_CreatePen) && ok;
            if (ApiEnabled(GlassPatchTraceCreateFontW)) ok = AttachOne(g_origCreateFontW, Probe_CreateFontW) && ok;
            if (ApiEnabled(GlassPatchTraceGetSysColorBrush)) ok = AttachOne(g_origGetSysColorBrush, Probe_GetSysColorBrush) && ok;
            if (ApiEnabled(GlassPatchTraceGetStockObject)) ok = AttachOne(g_origGetStockObject, Probe_GetStockObject) && ok;
            if (ApiEnabled(GlassPatchTraceGetSysColor)) ok = AttachOne(g_origGetSysColor, Probe_GetSysColor) && ok;
            if (ApiEnabled(GlassPatchTraceSetDIBits)) ok = AttachOne(g_origSetDIBits, Probe_SetDIBits) && ok;
            if (ApiEnabled(GlassPatchTraceGradientFill)) ok = AttachOne(g_origGradientFill, Probe_GradientFill) && ok;
            if (g_origGdiDrawStream && ApiEnabled(GlassPatchTraceGdiDrawStream)) ok = AttachOne(g_origGdiDrawStream, Probe_GdiDrawStream) && ok;
            if (ApiEnabled(GlassPatchTraceGetThemeColor)) ok = AttachOne(g_origGetThemeColor, Probe_GetThemeColor) && ok;
            if (ApiEnabled(GlassPatchTraceSelectObject)) ok = AttachOne(g_origSelectObject, Probe_SelectObject) && ok;
            if (ApiEnabled(GlassPatchTraceDeleteObject)) ok = AttachOne(g_origDeleteObject, Probe_DeleteObject) && ok;
            if (ApiEnabled(GlassPatchTraceCreateCompatibleBitmap)) ok = AttachOne(g_origCreateCompatibleBitmap, Probe_CreateCompatibleBitmap) && ok;
            if (ApiEnabled(GlassPatchTraceGetObjectW)) ok = AttachOne(g_origGetObjectW, Probe_GetObjectW) && ok;
            if (ApiEnabled(GlassPatchTraceGetObjectType)) ok = AttachOne(g_origGetObjectType, Probe_GetObjectType) && ok;
            if (ApiEnabled(GlassPatchTraceCreateRectRgn)) ok = AttachOne(g_origCreateRectRgn, Probe_CreateRectRgn) && ok;
            if (ApiEnabled(GlassPatchTraceGetClipRgn)) ok = AttachOne(g_origGetClipRgn, Probe_GetClipRgn) && ok;
            if (ApiEnabled(GlassPatchTraceSelectClipRgn)) ok = AttachOne(g_origSelectClipRgn, Probe_SelectClipRgn) && ok;
            if (ApiEnabled(GlassPatchTraceExtSelectClipRgn)) ok = AttachOne(g_origExtSelectClipRgn, Probe_ExtSelectClipRgn) && ok;
            if (ApiEnabled(GlassPatchTraceIntersectClipRect)) ok = AttachOne(g_origIntersectClipRect, Probe_IntersectClipRect) && ok;
            if (ApiEnabled(GlassPatchTraceExcludeClipRect)) ok = AttachOne(g_origExcludeClipRect, Probe_ExcludeClipRect) && ok;
            if (ApiEnabled(GlassPatchTraceGetRandomRgn)) ok = AttachOne(g_origGetRandomRgn, Probe_GetRandomRgn) && ok;
            if (ApiEnabled(GlassPatchTraceOffsetRgn)) ok = AttachOne(g_origOffsetRgn, Probe_OffsetRgn) && ok;
            if (ApiEnabled(GlassPatchTraceGetLayout)) ok = AttachOne(g_origGetLayout, Probe_GetLayout) && ok;
            if (ApiEnabled(GlassPatchTraceGetBoundsRect)) ok = AttachOne(g_origGetBoundsRect, Probe_GetBoundsRect) && ok;
            if (ApiEnabled(GlassPatchTraceSetBoundsRect)) ok = AttachOne(g_origSetBoundsRect, Probe_SetBoundsRect) && ok;
            if (ApiEnabled(GlassPatchTraceSetBkMode)) ok = AttachOne(g_origSetBkMode, Probe_SetBkMode) && ok;
            if (ApiEnabled(GlassPatchTraceSetTextColor)) ok = AttachOne(g_origSetTextColor, Probe_SetTextColor) && ok;
            if (ApiEnabled(GlassPatchTraceGetTextMetricsW)) ok = AttachOne(g_origGetTextMetricsW, Probe_GetTextMetricsW) && ok;
            if (ApiEnabled(GlassPatchTraceMoveToEx)) ok = AttachOne(g_origMoveToEx, Probe_MoveToEx) && ok;
            if (ApiEnabled(GlassPatchTraceSetTextAlign)) ok = AttachOne(g_origSetTextAlign, Probe_SetTextAlign) && ok;
            if (ApiEnabled(GlassPatchTraceGetDeviceCaps)) ok = AttachOne(g_origGetDeviceCaps, Probe_GetDeviceCaps) && ok;
            if (ApiEnabled(GlassPatchTraceGdiFlush)) ok = AttachOne(g_origGdiFlush, Probe_GdiFlush) && ok;
            if (ApiEnabled(GlassPatchTraceAnimateWindow)) ok = AttachOne(g_origAnimateWindow, Probe_AnimateWindow) && ok;
            if (ApiEnabled(GlassPatchTraceSetClassLongPtrW)) ok = AttachOne(g_origSetClassLongPtrW, Probe_SetClassLongPtrW) && ok;
            if (ApiEnabled(GlassPatchTraceDwmExtendFrameIntoClientArea)) ok = AttachOne(g_origDwmExtendFrameIntoClientArea, Probe_DwmExtendFrameIntoClientArea) && ok;
            if (ApiEnabled(GlassPatchTraceDwmSetWindowAttribute)) ok = AttachOne(g_origDwmSetWindowAttribute, Probe_DwmSetWindowAttribute) && ok;
            if (ApiEnabled(GlassPatchTraceDwmEnableBlurBehindWindow)) ok = AttachOne(g_origDwmEnableBlurBehindWindow, Probe_DwmEnableBlurBehindWindow) && ok;
            if (g_origSetWindowCompositionAttribute)
                if (ApiEnabled(GlassPatchTraceSetWindowCompositionAttribute)) ok = AttachOne(g_origSetWindowCompositionAttribute, Probe_SetWindowCompositionAttribute) && ok;
            if (ApiEnabled(GlassPatchTraceBeginBufferedPaint)) ok = AttachOne(g_origBeginBufferedPaint, Probe_BeginBufferedPaint) && ok;
            if (ApiEnabled(GlassPatchTraceEndBufferedPaint)) ok = AttachOne(g_origEndBufferedPaint, Probe_EndBufferedPaint) && ok;
            if (ApiEnabled(GlassPatchTraceBufferedPaintClear)) ok = AttachOne(g_origBufferedPaintClear, Probe_BufferedPaintClear) && ok;
            if (ApiEnabled(GlassPatchTraceBufferedPaintSetAlpha)) ok = AttachOne(g_origBufferedPaintSetAlpha, Probe_BufferedPaintSetAlpha) && ok;
            if (g_origDrawTextWithGlow)
                if (ApiEnabled(GlassPatchTraceDrawTextWithGlow)) ok = AttachOne(g_origDrawTextWithGlow, Probe_DrawTextWithGlow) && ok;
            if (g_origSetSystemVisualStyle)
                if (ApiEnabled(GlassPatchTraceSetSystemVisualStyle)) ok = AttachOne(g_origSetSystemVisualStyle, Probe_SetSystemVisualStyle) && ok;
            if (g_origDuiPaintBackground)
                if (ApiEnabled(GlassPatchTracePaintBackground)) ok = AttachOne(g_origDuiPaintBackground, Probe_DuiPaintBackground) && ok;
            const ULONGLONG installT2 = GetTickCount64();
            if (!ok || DetourTransactionCommit() != NO_ERROR)
            {
                DetourTransactionAbort();
                CloseUpdatedThreadHandles();
                return false;
            }
            const ULONGLONG installT3 = GetTickCount64();
            DebugLog(DBG_IMPORTANT,
                L"[GlassCore][ApiProbe] InstallAll updateThreadsMs=%llu attachesMs=%llu commitMs=%llu",
                installT1 - installT0, installT2 - installT1, installT3 - installT2);
            CloseUpdatedThreadHandles();
            return true;
        }

        bool UninstallAll() noexcept
        {
            if (DetourTransactionBegin() != NO_ERROR)
                return false;
            const ULONGLONG uninstallT0 = GetTickCount64();
            if (!UpdateAllThreads())
            {
                DetourTransactionAbort();
                CloseUpdatedThreadHandles();
                return false;
            }
            const ULONGLONG uninstallT1 = GetTickCount64();
            bool ok = true;
            ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origBeginPaint), reinterpret_cast<PVOID>(Probe_BeginPaint)) == NO_ERROR && ok;
            ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origEndPaint), reinterpret_cast<PVOID>(Probe_EndPaint)) == NO_ERROR && ok;
            ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origGetDC), reinterpret_cast<PVOID>(Probe_GetDC)) == NO_ERROR && ok;
            ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origGetDCEx), reinterpret_cast<PVOID>(Probe_GetDCEx)) == NO_ERROR && ok;
            ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origReleaseDC), reinterpret_cast<PVOID>(Probe_ReleaseDC)) == NO_ERROR && ok;
            ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origCreateCompatibleDC), reinterpret_cast<PVOID>(Probe_CreateCompatibleDC)) == NO_ERROR && ok;
            ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origDeleteDC), reinterpret_cast<PVOID>(Probe_DeleteDC)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceDrawThemeBackground)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origDrawThemeBackground), reinterpret_cast<PVOID>(Probe_DrawThemeBackground)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceDrawThemeBackgroundEx)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origDrawThemeBackgroundEx), reinterpret_cast<PVOID>(Probe_DrawThemeBackgroundEx)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceDrawThemeText)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origDrawThemeText), reinterpret_cast<PVOID>(Probe_DrawThemeText)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceDrawThemeTextEx)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origDrawThemeTextEx), reinterpret_cast<PVOID>(Probe_DrawThemeTextEx)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceDrawTextW)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origDrawTextW), reinterpret_cast<PVOID>(Probe_DrawTextW)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceDrawTextA)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origDrawTextA), reinterpret_cast<PVOID>(Probe_DrawTextA)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceDrawTextExW)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origDrawTextExW), reinterpret_cast<PVOID>(Probe_DrawTextExW)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceDrawTextExA)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origDrawTextExA), reinterpret_cast<PVOID>(Probe_DrawTextExA)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceExtTextOutW)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origExtTextOutW), reinterpret_cast<PVOID>(Probe_ExtTextOutW)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceExtTextOutA)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origExtTextOutA), reinterpret_cast<PVOID>(Probe_ExtTextOutA)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceTextOutW)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origTextOutW), reinterpret_cast<PVOID>(Probe_TextOutW)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceTextOutA)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origTextOutA), reinterpret_cast<PVOID>(Probe_TextOutA)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceTabbedTextOutW)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origTabbedTextOutW), reinterpret_cast<PVOID>(Probe_TabbedTextOutW)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceTabbedTextOutA)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origTabbedTextOutA), reinterpret_cast<PVOID>(Probe_TabbedTextOutA)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceBitBlt)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origBitBlt), reinterpret_cast<PVOID>(Probe_BitBlt)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTracePatBlt)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origPatBlt), reinterpret_cast<PVOID>(Probe_PatBlt)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceFillRect)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origFillRect), reinterpret_cast<PVOID>(Probe_FillRect)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceRectangle)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origRectangle), reinterpret_cast<PVOID>(Probe_Rectangle)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceStretchBlt)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origStretchBlt), reinterpret_cast<PVOID>(Probe_StretchBlt)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceSetBkColor)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origSetBkColor), reinterpret_cast<PVOID>(Probe_SetBkColor)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceSetDCBrushColor)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origSetDCBrushColor), reinterpret_cast<PVOID>(Probe_SetDCBrushColor)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceCreateSolidBrush)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origCreateSolidBrush), reinterpret_cast<PVOID>(Probe_CreateSolidBrush)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceCreatePen)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origCreatePen), reinterpret_cast<PVOID>(Probe_CreatePen)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceCreateFontW)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origCreateFontW), reinterpret_cast<PVOID>(Probe_CreateFontW)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceGetSysColorBrush)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origGetSysColorBrush), reinterpret_cast<PVOID>(Probe_GetSysColorBrush)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceGetStockObject)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origGetStockObject), reinterpret_cast<PVOID>(Probe_GetStockObject)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceGetSysColor)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origGetSysColor), reinterpret_cast<PVOID>(Probe_GetSysColor)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceSetDIBits)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origSetDIBits), reinterpret_cast<PVOID>(Probe_SetDIBits)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceGradientFill)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origGradientFill), reinterpret_cast<PVOID>(Probe_GradientFill)) == NO_ERROR && ok;
            if (g_origGdiDrawStream && ApiEnabled(GlassPatchTraceGdiDrawStream)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origGdiDrawStream), reinterpret_cast<PVOID>(Probe_GdiDrawStream)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceGetThemeColor)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origGetThemeColor), reinterpret_cast<PVOID>(Probe_GetThemeColor)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceSelectObject)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origSelectObject), reinterpret_cast<PVOID>(Probe_SelectObject)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceDeleteObject)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origDeleteObject), reinterpret_cast<PVOID>(Probe_DeleteObject)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceCreateCompatibleBitmap)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origCreateCompatibleBitmap), reinterpret_cast<PVOID>(Probe_CreateCompatibleBitmap)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceGetObjectW)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origGetObjectW), reinterpret_cast<PVOID>(Probe_GetObjectW)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceGetObjectType)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origGetObjectType), reinterpret_cast<PVOID>(Probe_GetObjectType)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceCreateRectRgn)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origCreateRectRgn), reinterpret_cast<PVOID>(Probe_CreateRectRgn)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceGetClipRgn)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origGetClipRgn), reinterpret_cast<PVOID>(Probe_GetClipRgn)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceSelectClipRgn)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origSelectClipRgn), reinterpret_cast<PVOID>(Probe_SelectClipRgn)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceExtSelectClipRgn)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origExtSelectClipRgn), reinterpret_cast<PVOID>(Probe_ExtSelectClipRgn)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceIntersectClipRect)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origIntersectClipRect), reinterpret_cast<PVOID>(Probe_IntersectClipRect)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceExcludeClipRect)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origExcludeClipRect), reinterpret_cast<PVOID>(Probe_ExcludeClipRect)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceGetRandomRgn)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origGetRandomRgn), reinterpret_cast<PVOID>(Probe_GetRandomRgn)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceOffsetRgn)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origOffsetRgn), reinterpret_cast<PVOID>(Probe_OffsetRgn)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceGetLayout)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origGetLayout), reinterpret_cast<PVOID>(Probe_GetLayout)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceGetBoundsRect)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origGetBoundsRect), reinterpret_cast<PVOID>(Probe_GetBoundsRect)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceSetBoundsRect)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origSetBoundsRect), reinterpret_cast<PVOID>(Probe_SetBoundsRect)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceSetBkMode)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origSetBkMode), reinterpret_cast<PVOID>(Probe_SetBkMode)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceSetTextColor)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origSetTextColor), reinterpret_cast<PVOID>(Probe_SetTextColor)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceGetTextMetricsW)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origGetTextMetricsW), reinterpret_cast<PVOID>(Probe_GetTextMetricsW)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceMoveToEx)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origMoveToEx), reinterpret_cast<PVOID>(Probe_MoveToEx)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceSetTextAlign)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origSetTextAlign), reinterpret_cast<PVOID>(Probe_SetTextAlign)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceGetDeviceCaps)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origGetDeviceCaps), reinterpret_cast<PVOID>(Probe_GetDeviceCaps)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceGdiFlush)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origGdiFlush), reinterpret_cast<PVOID>(Probe_GdiFlush)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceAnimateWindow)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origAnimateWindow), reinterpret_cast<PVOID>(Probe_AnimateWindow)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceSetClassLongPtrW)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origSetClassLongPtrW), reinterpret_cast<PVOID>(Probe_SetClassLongPtrW)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceDwmExtendFrameIntoClientArea)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origDwmExtendFrameIntoClientArea), reinterpret_cast<PVOID>(Probe_DwmExtendFrameIntoClientArea)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceDwmSetWindowAttribute)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origDwmSetWindowAttribute), reinterpret_cast<PVOID>(Probe_DwmSetWindowAttribute)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceDwmEnableBlurBehindWindow)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origDwmEnableBlurBehindWindow), reinterpret_cast<PVOID>(Probe_DwmEnableBlurBehindWindow)) == NO_ERROR && ok;
            if (g_origSetWindowCompositionAttribute)
                if (ApiEnabled(GlassPatchTraceSetWindowCompositionAttribute)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origSetWindowCompositionAttribute), reinterpret_cast<PVOID>(Probe_SetWindowCompositionAttribute)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceBeginBufferedPaint)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origBeginBufferedPaint), reinterpret_cast<PVOID>(Probe_BeginBufferedPaint)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceEndBufferedPaint)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origEndBufferedPaint), reinterpret_cast<PVOID>(Probe_EndBufferedPaint)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceBufferedPaintClear)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origBufferedPaintClear), reinterpret_cast<PVOID>(Probe_BufferedPaintClear)) == NO_ERROR && ok;
            if (ApiEnabled(GlassPatchTraceBufferedPaintSetAlpha)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origBufferedPaintSetAlpha), reinterpret_cast<PVOID>(Probe_BufferedPaintSetAlpha)) == NO_ERROR && ok;
            if (g_origDrawTextWithGlow)
                if (ApiEnabled(GlassPatchTraceDrawTextWithGlow)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origDrawTextWithGlow), reinterpret_cast<PVOID>(Probe_DrawTextWithGlow)) == NO_ERROR && ok;
            if (g_origSetSystemVisualStyle)
                if (ApiEnabled(GlassPatchTraceSetSystemVisualStyle)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origSetSystemVisualStyle), reinterpret_cast<PVOID>(Probe_SetSystemVisualStyle)) == NO_ERROR && ok;
            if (g_origDuiPaintBackground)
                if (ApiEnabled(GlassPatchTracePaintBackground)) ok = DetourDetach(reinterpret_cast<PVOID*>(&g_origDuiPaintBackground), reinterpret_cast<PVOID>(Probe_DuiPaintBackground)) == NO_ERROR && ok;
            const ULONGLONG uninstallT2 = GetTickCount64();
            const bool committed = ok && DetourTransactionCommit() == NO_ERROR;
            if (!committed)
            {
                DetourTransactionAbort();
                CloseUpdatedThreadHandles();
                return false;
            }
            const ULONGLONG uninstallT3 = GetTickCount64();
            DebugLog(DBG_IMPORTANT,
                L"[GlassCore][ApiProbe] UninstallAll updateThreadsMs=%llu detachesMs=%llu commitMs=%llu",
                uninstallT1 - uninstallT0, uninstallT2 - uninstallT1, uninstallT3 - uninstallT2);
            CloseUpdatedThreadHandles();
            return true;
        }
    // Фильтр галереи (выбор в дереве API студии). count == 0 — без фильтра.
    ProbeApiFilter g_filter{};
    // InstallAll and UninstallAll must see the same mask even if a caller
    // changes the desired filter while a probe is active.
    ProbeApiFilter g_activeFilter{};

    [[nodiscard]] bool ApiEnabled(DWORD apiId) noexcept
    {
        if (g_activeFilter.count == 0)
            return true;
        for (uint32_t i = 0; i < g_activeFilter.count; ++i)
            if (g_activeFilter.ids[i] == apiId)
                return true;
        return false;
    }

        // Ждать тишины детуров: g_inDetour == 0 непрерывно в течение
        // sustainedZeroMs (0 — достаточно одного наблюдения нуля).
        // Удержание нуля нужно после DetourTransactionCommit: поток,
        // замороженный коммитом на входе детура (ещё до DetourGuard),
        // после resume успевает войти в детур и завершиться внутри окна —
        // однократная проверка нуля эту гонку пропускает, и поток
        // продолжит исполнение уже в выгруженном образе (краш при
        // выгрузке зонда без LogViewer: процедуры быстрые, окно не
        // перекрыто замедлением). Возвращает false по исчерпании бюджета.
        [[nodiscard]] bool WaitForDetourQuiescence(DWORD timeoutMs, DWORD sustainedZeroMs) noexcept
        {
            const ULONGLONG deadline = GetTickCount64() + timeoutMs;
            bool inZeroRun = false;
            ULONGLONG zeroSince = 0;
            for (;;)
            {
                if (InterlockedCompareExchange(&g_inDetour, 0, 0) != 0)
                {
                    inZeroRun = false;
                }
                else
                {
                    const ULONGLONG now = GetTickCount64();
                    if (!inZeroRun)
                    {
                        inZeroRun = true;
                        zeroSince = now;
                    }
                    if (now - zeroSince >= sustainedZeroMs)
                        return true;
                }
                if (GetTickCount64() >= deadline)
                    return false;
                Sleep(1);
            }
        }
    } // namespace

    bool SetApiFilter(const ProbeApiFilter* filter) noexcept
    {
        LifecycleGuard lifecycleGuard;
        // Invalid input must never silently turn into "trace everything".
        // Keep the previous filter and report failure to the remote caller.
        if (!filter || filter->count > sizeof(g_filter.ids) / sizeof(g_filter.ids[0]))
            return false;
        // The mask describes an installed detour transaction. Changing it
        // while active would make install and uninstall disagree; callers
        // must stop the probe first, as Studio does between captures.
        if (InterlockedCompareExchange(&g_installed, 0, 0) != 0)
            return false;
        g_filter = *filter;
        return true;
    }

    bool Start() noexcept
    {
        LifecycleGuard lifecycleGuard;
        if (InterlockedCompareExchange(&g_installed, 1, 0) != 0)
            return true; // идемпотентно
        if (!g_selfModule)
            g_selfModule = GetModuleHandleW(L"GlassCore.dll");
        if (!OpenViewIfNeeded())
        {
            InterlockedExchange(&g_installed, 0);
            return false;
        }
        if (!ResolveOrdinalOnly())
        {
            // Optional ordinal-only exports differ between Windows builds.
            // Do not silently claim full coverage when one is unavailable.
            DebugLog(DBG_WARNING,
                L"[GlassCore][ApiProbe] optional ordinal-only export unavailable; trace coverage reduced");
        }
        // Freeze the mask for both attach and the matching detach transaction.
        g_activeFilter = g_filter;
        if (!InstallAll())
        {
            g_activeFilter = ProbeApiFilter{};
            InterlockedExchange(&g_installed, 0);
            return false;
        }
        DebugLog(DBG_IMPORTANT, L"[GlassCore][ApiProbe] installed (probe detours + sessions)");
        return true;
    }

    bool Stop() noexcept
    {
        LifecycleGuard lifecycleGuard;
        const bool wasInstalled = InterlockedCompareExchange(&g_installed, 0, 1) == 1;
        // Stop — отдельная фаза до Unload. Даже если detach позже вернёт
        // false, кольцо больше не принимает новые записи, а детуры остаются
        // pinned/attached до повторной попытки, а не «реактивируются».
        if (g_view)
            g_view->traceEnabled = 0;
        if (wasInstalled)
        {
            // Фаза остановки до detach-транзакции (master ComboLBox::Shutdown:
            // g_shutdown -> дождаться ухода активных сессий -> detach): дать
            // уже исполняющимся детурам завершиться до коммита. Коммит всё
            // равно замораживает потоки, поэтому исчерпание бюджета не
            // отменяет detach — защищает пост-detach ожидание ниже; а вот
            // начинать транзакцию посреди активной записи в кольцо не надо
            // (транзакция снятия посреди paint'а вешала цели на PaintTrace).
            if (!WaitForDetourQuiescence(1000, 0))
                DebugLog(DBG_WARNING, L"[GlassCore][ApiProbe] active detours did not drain before detach; detaching anyway");
            // UninstallAll гейтит detach тем же фильтром, что и install:
            // detach не-установленного детура роняет всю транзакцию.
            if (!UninstallAll())
            {
                // The transaction was aborted. Keep the module installed and
                // do not let ProbeUnload free code that may still be hooked.
                InterlockedExchange(&g_installed, 1);
                DebugLog(DBG_WARNING, L"[GlassCore][ApiProbe] detour uninstall failed; probe remains loaded");
                return false;
            }
        }

        // Быстрый путь никогда не ставившегося зонда: детуров нет,
        // вида нет — ждать тишины некого (20 мс sustained-окна на старте
        // каждого процесса платформы — чистая потеря времени).
        if (!wasInstalled && !g_view && !g_mapping &&
            InterlockedCompareExchange(&g_inDetour, 0, 0) == 0)
        {
            g_filter = ProbeApiFilter{};
            g_activeFilter = ProbeApiFilter{};
            return true;
        }

        // A thread that entered a detour before commit can still execute its
        // code. Wait again even when a previous stop already detached hooks:
        // a drain timeout must remain retryable before unmapping or unloading.
        // Zero must hold briefly (sustained): a thread frozen by the detach
        // commit at detour entry — before DetourGuard increments — resumes,
        // enters the detour and runs to completion inside this window;
        // a single zero observation would let ProbeUnload free the image
        // under it (the stable crash on probe unload without LogViewer).
        if (!WaitForDetourQuiescence(2000, 20))
        {
            DebugLog(DBG_WARNING, L"[GlassCore][ApiProbe] detour drain timeout; probe remains loaded");
            return false;
        }

        g_filter = ProbeApiFilter{};
        g_activeFilter = ProbeApiFilter{};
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
        return true;
    }

    bool IsActive() noexcept
    {
        // Как PaintTrace::IsActive: установленный детур или ещё исполняющийся
        // вызов детура — образ в этом состоянии выгружать нельзя. Гейты
        // выгрузки (ProbeUnload, GlassCompat) полагаются на обе половины.
        return InterlockedCompareExchange(&g_installed, 0, 0) != 0 ||
               InterlockedCompareExchange(&g_inDetour, 0, 0) != 0;
    }
}
