#pragma once
#include <windows.h>
#include <cstdint>

// PatchSession — канал предпросмотра студии в целевом процессе (этап 2).
// Студия создаёт секцию Local\GlassPlatform.PatchSession.<pid целевого процесса>
// (DACL: текущий пользователь + AppContainer), пишет JSON патча и команду,
// постит WM_GLASS_PATCH_SESSION в control-окно WndCompat; WndCompat выполняет
// команду на GUI-потоке и пишет status обратно. GlassCore PaintTrace читает ту же
// секцию по своему pid: traceEnabled включает запись трассы в кольцо.
// Раскладка фиксирована и одинакова в C++ и C# (проверяется контрактным тестом).
// Потоки приложения студию не ждут: команды применяются пост-сообщениями,
// heartbeat студии обязателен не реже 1 раза в секунду при открытой сессии.
namespace GlassShared
{
    inline constexpr DWORD kGlassPatchSessionVersion = 7; // v7: запись 712 байт — хвост «до вызова» (pre0/pre1/arg0/preFlags) и класс темы; кольцо 16384
    inline constexpr DWORD kGlassPatchSessionJsonBufferBytes = 16384;
    // Root-window repaints can produce several thousand records in the short
    // trace window. Provide headroom for the observed 7272-record capture so
    // its opening BeginPaint is not overwritten after only 4096 records.
    inline constexpr DWORD kGlassPatchSessionTraceCapacity = 16384;
    // ApiProbe и PaintTrace пишут глубину вложенного детура в свободные биты
    // reserved1. bit3 — признак новой записи; bits 28..31 — глубина (0 —
    // внешний детур, 1 — вызов внутри него). Оба продьюсера пишут post-order;
    // старые записи без признака читаются как плоский список с сессионной
    // группировкой.
    inline constexpr DWORD kGlassPatchTraceDepthFlag = 1u << 3;
    inline constexpr DWORD kGlassPatchTraceDepthShift = 28;
    inline constexpr DWORD kGlassPatchTraceDepthMask = 0x0Fu;
    inline constexpr ULONGLONG kGlassPatchSessionHeartbeatTimeoutMs = 3000;
    inline constexpr const wchar_t* kGlassPatchSessionSectionPrefix =
        L"Local\\GlassPlatform.PatchSession.";

    enum GlassPatchSessionCommand : DWORD
    {
        GlassPatchSessionCmdNone = 0,
        GlassPatchSessionCmdApplyPreview = 1, // временная классификация HWND по JSON из секции
        GlassPatchSessionCmdClearPreview = 2, // снять предпросмотр (откат по записи)
        GlassPatchSessionCmdStartTrace = 3,   // traceEnabled = 1 (кольцо сброшено при выключенной записи)
        GlassPatchSessionCmdStopTrace = 4,    // traceEnabled = 0
    };

    enum GlassPatchSessionStatus : DWORD
    {
        GlassPatchSessionStatusIdle = 0,  // команда ещё не выполнена/не принята
        GlassPatchSessionStatusOk = 1,
        GlassPatchSessionStatusError = 2,
        // Команда принята; финальный исход напишет обработчик переподключения
        // на потоке-владельце (ReportPreviewOutcome). Студия ждёт терминальный.
        GlassPatchSessionStatusPending = 3,
    };

    // Коды исхода при status=Error (поле errorCode):
    inline constexpr DWORD kGlassPatchSessionErrRequiresRestart = 1; // прежний kind без полного detach
    inline constexpr DWORD kGlassPatchSessionErrNotAttached = 2;     // платформа окно не подключила

    // Идентификаторы API трассы (кольцо). Порядок стабилен между процессами.
    enum GlassPatchTraceApi : DWORD
    {
        GlassPatchTraceApiNone = 0,
        GlassPatchTraceBeginPaint,
        GlassPatchTraceEndPaint,
        GlassPatchTraceGetDC,
        GlassPatchTraceReleaseDC,
        GlassPatchTraceExtTextOutW,
        GlassPatchTraceDrawTextW,
        GlassPatchTraceDrawTextExW,
        GlassPatchTraceTextOutW,
        GlassPatchTraceFillRect,
        GlassPatchTracePatBlt,
        GlassPatchTraceDrawThemeTextEx,
        GlassPatchTraceSetBkColor,
        GlassPatchTraceBitBlt,
        GlassPatchTraceStretchBlt,
        GlassPatchTraceAlphaBlend,
        GlassPatchTraceTransparentBlt,
        GlassPatchTraceStretchDIBits,
        GlassPatchTraceDrawFrameControl,
        GlassPatchTraceDrawEdge,
        GlassPatchTraceDrawIconEx,
        GlassPatchTraceGradientFill,
        GlassPatchTraceDrawThemeBackground,
        GlassPatchTraceDrawThemeBackgroundEx,
        // ApiProbe (этап 5): остальные слоты галереи, в конец списка.
        GlassPatchTraceGetDCEx,
        GlassPatchTraceCreateCompatibleDC,
        GlassPatchTraceDeleteDC,
        GlassPatchTraceDrawTextA,
        GlassPatchTraceDrawTextExA,
        GlassPatchTraceExtTextOutA,
        GlassPatchTraceTextOutA,
        GlassPatchTraceTabbedTextOutW,
        GlassPatchTraceTabbedTextOutA,
        GlassPatchTraceDrawThemeText,
        GlassPatchTraceGetSysColor,
        GlassPatchTraceCreateSolidBrush,
        GlassPatchTraceGetSysColorBrush,
        GlassPatchTraceGetStockObject,
        GlassPatchTraceSetDCBrushColor,
        GlassPatchTraceSetDIBits,
        GlassPatchTraceDwmSetWindowAttribute,
        GlassPatchTraceSetWindowCompositionAttribute,
        GlassPatchTraceDwmExtendFrameIntoClientArea,
        GlassPatchTraceDwmEnableBlurBehindWindow,
        GlassPatchTraceAnimateWindow,
        GlassPatchTraceBeginBufferedPaint,
        GlassPatchTraceEndBufferedPaint,
        GlassPatchTraceBufferedPaintClear,
        GlassPatchTraceBufferedPaintSetAlpha,
        GlassPatchTraceSetSystemVisualStyle,
        GlassPatchTraceSetClassLongPtrW,
        GlassPatchTraceDrawTextWithGlow,
        GlassPatchTracePaintBackground,
        GlassPatchTraceRectangle,
        GlassPatchTraceGdiDrawStream,
        GlassPatchTraceGetThemeColor,
        // ApiProbe: объекты, регионы и состояние DC,visible в API Monitor.
        // Новые ID добавляются только в конец, чтобы старые кольца и фильтр
        // студии не получали сдвинутые номера API.
        GlassPatchTraceSelectObject,
        GlassPatchTraceDeleteObject,
        GlassPatchTraceCreateCompatibleBitmap,
        GlassPatchTraceGetObjectW,
        GlassPatchTraceGetObjectType,
        GlassPatchTraceCreateRectRgn,
        GlassPatchTraceGetClipRgn,
        GlassPatchTraceSelectClipRgn,
        GlassPatchTraceExtSelectClipRgn,
        GlassPatchTraceIntersectClipRect,
        GlassPatchTraceExcludeClipRect,
        GlassPatchTraceGetRandomRgn,
        GlassPatchTraceOffsetRgn,
        GlassPatchTraceGetLayout,
        GlassPatchTraceGetBoundsRect,
        GlassPatchTraceSetBoundsRect,
        GlassPatchTraceSetBkMode,
        GlassPatchTraceSetTextColor,
        GlassPatchTraceGetTextMetricsW,
        GlassPatchTraceMoveToEx,
        GlassPatchTraceSetTextAlign,
        GlassPatchTraceGetDeviceCaps,
        GlassPatchTraceGdiFlush,
        GlassPatchTraceCreatePen,
        GlassPatchTraceCreateFontW,
    };

    // Одна запись трассы (v7): 712 байт при любой разрядности.
    // Хвост (pre0/pre1/arg0/preFlags) хранит значения аргументов, снятые ДО
    // вызова оригинала: указатели, которые API заполняет, кольцо иначе видит
    // только после записи. Флаги говорят, какие слоты действительно сняты.
    // Вызыватель — базовый адрес модуля; имя резолвит студия по TOOLHELP-снимку
    // процесса-наблюдателя (строкой в кольце не хранится).
    struct GlassPatchSessionTraceEntry
    {
        DWORD apiId = 0;
        DWORD threadId = 0;
        UINT64 hwnd = 0;
        UINT64 tick64 = 0;
        LONG rectLeft = 0;
        LONG rectTop = 0;
        LONG rectRight = 0;
        LONG rectBottom = 0;
        DWORD color = 0;   // COLORREF по API (кисть/текст/фон), 0 — не применимо
        LONG themePart = 0; // для text-out API — флаги вызова (fuOptions / uFormat)
        LONG themeState = 0;
        UINT64 callerModuleBase = 0;
        DWORD reserved0 = 0; // этап 2-lite: смещение return address от базы caller-модуля (0 — нет)
        DWORD reserved1 = 0; // bit0: handled платформой; bit1: сессия из GetDC (не BeginPaint);
                              // bit2: сессия CompatDC (ApiProbe); bit3: есть глубина детура;
                              // bits 4..27: номер paint-сессии; bits 28..31: глубина детура
        UINT64 hdc = 0; // DC вызова (ApiProbe): студия собирает сессии по
                         // одноименному DC и потоку; 0 — вызов без DC
        UINT64 returnValue = 0; // возвращаемое значение вызова (ApiProbe;
                                 // детуры пишут после оригинального API)
        wchar_t text[256] = {}; // текст текстовых API (DrawText*, ExtTextOut*, ...):
                                 // первые 255 символов + NUL; L'\0' — не текстовый вызов
        DWORD textLength = 0; // исходное число символов текста (>255 — обрезка буфера)
        UINT64 rectPointer = 0; // адрес аргумента RECT* вызывающего (0 — скалярные координаты/нет рекta)
        UINT64 objectHandle = 0; // хэндл объекта-аргумента (hbr у FillRect)
        UINT64 pre0 = 0; // значение «до вызова» #0 (упаковка по API: цвет,
                          // пара LONG в младшем/старшем 32-битном поле)
        UINT64 pre1 = 0; // значение «до вызова» #1
        LONG arg0 = 0; // аргумент, которому не хватало слота (iPropId у GetThemeColor)
        DWORD preFlags = 0; // bit0: pre0 снят; bit1: pre1 снят; bit2: arg0 снят
        wchar_t themeClass[32] = {}; // класс темы (v7) из GetThemeClass: HTHEME
                                      // чужого процесса не читается, поэтому
                                      // класс снимает зонд в момент вызова;
                                      // L'\0' — вызов без темы или класс неизвестен
    };

    // Индексы диагностических счётчиков записи трассы (хвост секции, этап 1):
    // студия сбрасывает перед стартом, PaintTrace инкрементит по причинам.
    inline constexpr DWORD kGlassPatchTraceDbgRecorded = 0;     // записано в кольцо
    inline constexpr DWORD kGlassPatchTraceDbgDisabled = 1;     // пропуск: нет вида/не включено
    inline constexpr DWORD kGlassPatchTraceDbgHwndMismatch = 2; // пропуск: hwnd вне дерева targetHwnd
    inline constexpr DWORD kGlassPatchTraceDbgThreadMismatch = 3; // пропуск: окно принадлежит другому процессу (legacy slot name)
    inline constexpr DWORD kGlassPatchTraceDbgNoDcOwner = 4;    // пропуск: DC не из стека сессии
    inline constexpr DWORD kGlassPatchTraceDbgReentry = 5;      // пропуск: реентерабельность Record
    inline constexpr DWORD kGlassPatchTraceDbgBeginPaint = 6;   // paint-сессий (BeginPaint при записи)
    inline constexpr DWORD kGlassPatchTraceDbgGetDc = 7;        // GetDC при записи
    inline constexpr DWORD kGlassPatchTraceDbgCapacity = 8;

    struct GlassPatchSession
    {
        DWORD version = kGlassPatchSessionVersion;   // in: версия раскладки
        DWORD command = 0;                           // in: GlassPatchSessionCommand
        DWORD status = 0;                            // out: GlassPatchSessionStatus
        DWORD errorCode = 0;                         // out: код ошибки платформы
        DWORD targetPid = 0;                         // in: процесс-владелец секции
        DWORD previewKind = 0;                       // out: GlassControlKind подключённого превью-окна (0 — нет/неизвестно)
        UINT64 targetHwnd = 0;                       // in: HWND предпросмотра/трассы
        UINT64 heartbeatTick64 = 0;                  // in: GetTickCount64 студии (обновлять >= 1/с)
        DWORD patchJsonBytes = 0;                    // in: байтов JSON в patchJsonUtf8
        DWORD traceEnabled = 0;                      // platform: 1 — PaintTrace пишет кольцо
        DWORD traceHead = 0;                         // platform: следующая запись кольца
        DWORD traceCount = 0;                        // platform: всего записано (монотонно)
        wchar_t errorText[128] = {};                 // out: текст ошибки платформы
        char patchJsonUtf8[kGlassPatchSessionJsonBufferBytes] = {}; // in: JSON патча (UTF-8)
        GlassPatchSessionTraceEntry trace[kGlassPatchSessionTraceCapacity] = {};
        DWORD traceDbg[kGlassPatchTraceDbgCapacity] = {}; // этап 1: счётчики причин (хвост)
    };
}
