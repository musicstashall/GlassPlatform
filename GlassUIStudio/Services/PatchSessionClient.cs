using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using GlassUIStudio.Models;

namespace GlassUIStudio.Services;

// Клиент PatchSession (этап 2): секция Local\GlassPlatform.PatchSession.<pid>
// целевого процесса. Раскладка фиксирована (GlassShared/include/GlassPatchSession.h,
// паритет офсетов проверяется контрактным тестом). Studio пишет JSON патча и
// команду, постит WM_GLASS_PATCH_SESSION в control-окно WndCompat целевого
// процесса и ждёт status; потоки приложения студию никогда не ждут. Heartbeat:
// фоновый цикл обновляет heartbeatTick64 каждые 500 мс, пока клиент жив;
// молчание студии дольше 3 с платформа трактует как автооткат предпросмотра.
public sealed class PatchSessionClient : IDisposable
{
    private const int OffVersion = 0;
    private const int OffCommand = 4;
    private const int OffStatus = 8;
    private const int OffErrorCode = 12;
    private const int OffTargetPid = 16;
    private const int OffPreviewKind = 20;
    private const int OffTargetHwnd = 24;
    private const int OffHeartbeat = 32;
    private const int OffPatchJsonBytes = 40;
    private const int OffTraceEnabled = 44;
    private const int OffTraceHead = 48;
    private const int OffTraceCount = 52;
    private const int OffErrorText = 56;
    private const int OffPatchJson = 312; // 56 + 128 wchar
    private const int JsonBufferBytes = 16384;
    private const int OffTrace = OffPatchJson + JsonBufferBytes;
    private const int TraceEntrySize = 712; // v7: v6 + класс темы (themeClass) в хвосте (GlassPatchSession.h)
    // Mirror kGlassPatchSessionTraceCapacity. The larger ring keeps the observed
    // 7272-record capture, including its opening BeginPaint.
    internal const int TraceCapacity = 16384;
    private const int TraceDbgCapacityCount = 8; // kGlassPatchTraceDbgCapacity
    private const int TraceDbgOffset = OffTrace + TraceCapacity * TraceEntrySize; // хвост (этап 1)
    private const int SectionSize = TraceDbgOffset + TraceDbgCapacityCount * 4;

    private const uint Version = 7; // зеркало kGlassPatchSessionVersion
    private const uint CmdNone = 0;
    private const uint CmdApplyPreview = 1;
    private const uint CmdClearPreview = 2;
    private const uint CmdStartTrace = 3;
    private const uint CmdStopTrace = 4;
    private const uint StatusIdle = 0;
    private const uint StatusOk = 1;
    private const uint StatusError = 2;
    private const uint StatusPending = 3;
    private const int ErrRequiresRestart = 1; // зеркало kGlassPatchSessionErrRequiresRestart

    private const uint WM_GLASS_PATCH_SESSION = 0x8000 + 0xE11;

    // Имена API в каталожной форме "модуль!Имя" (как Probe-трасса): каталог и
    // вердикт Auto считают группы по этим строкам.
    // Порядок — зеркало GlassShared::GlassPatchTraceApi (GlassPatchSession.h).
    internal static readonly string[] TraceApiNames =
    {
        "", "user32!BeginPaint", "user32!EndPaint", "user32!GetDC", "user32!ReleaseDC",
        "gdi32!ExtTextOutW", "user32!DrawTextW", "user32!DrawTextExW", "gdi32!TextOutW",
        "user32!FillRect", "gdi32!PatBlt", "uxtheme!DrawThemeTextEx", "gdi32!SetBkColor",
        "gdi32!BitBlt", "gdi32!StretchBlt", "msimg32!AlphaBlend", "msimg32!TransparentBlt",
        "gdi32!StretchDIBits", "user32!DrawFrameControl", "user32!DrawEdge",
        "user32!DrawIconEx", "msimg32!GradientFill",
        "uxtheme!DrawThemeBackground", "uxtheme!DrawThemeBackgroundEx",
        // ApiProbe (этап 5)
        "user32!GetDCEx", "gdi32!CreateCompatibleDC", "gdi32!DeleteDC",
        "user32!DrawTextA", "user32!DrawTextExA", "gdi32!ExtTextOutA", "gdi32!TextOutA",
        "gdi32!TabbedTextOutW", "gdi32!TabbedTextOutA", "uxtheme!DrawThemeText",
        "user32!GetSysColor", "gdi32!CreateSolidBrush", "user32!GetSysColorBrush",
        "user32!GetStockObject", "gdi32!SetDCBrushColor", "gdi32!SetDIBits",
        "dwmapi!DwmSetWindowAttribute", "user32!SetWindowCompositionAttribute",
        "dwmapi!DwmExtendFrameIntoClientArea", "dwmapi!DwmEnableBlurBehindWindow",
        "user32!AnimateWindow", "uxtheme!BeginBufferedPaint", "uxtheme!EndBufferedPaint",
        "uxtheme!BufferedPaintClear", "uxtheme!BufferedPaintSetAlpha",
        "uxtheme!SetSystemVisualStyle", "user32!SetClassLongPtrW",
        "uxtheme!DrawTextWithGlow", "dui70!PaintBackground", "gdi32!Rectangle",
        "gdi32!GdiDrawStream", "uxtheme!GetThemeColor",
        "gdi32!SelectObject", "gdi32!DeleteObject", "gdi32!CreateCompatibleBitmap",
        "gdi32!GetObjectW", "gdi32!GetObjectType", "gdi32!CreateRectRgn",
        "gdi32!GetClipRgn", "gdi32!SelectClipRgn", "gdi32!ExtSelectClipRgn",
        "gdi32!IntersectClipRect", "gdi32!ExcludeClipRect", "gdi32!GetRandomRgn",
        "gdi32!OffsetRgn", "gdi32!GetLayout", "gdi32!GetBoundsRect",
        "gdi32!SetBoundsRect", "gdi32!SetBkMode", "gdi32!SetTextColor",
        "gdi32!GetTextMetricsW", "gdi32!MoveToEx", "gdi32!SetTextAlign",
        "gdi32!GetDeviceCaps", "gdi32!GdiFlush", "gdi32!CreatePen", "gdi32!CreateFontW",
    };

    // Имя API («user32!FillRect») -> id записи кольца (индекс в TraceApiNames).
    // Для фильтра детуров зонда по дереву API студии.
    public static bool TryApiIdForName(string api, out uint id)
    {
        for (uint i = 0; i < (uint)TraceApiNames.Length; i++)
        {
            if (string.Equals(TraceApiNames[i], api, StringComparison.OrdinalIgnoreCase))
            {
                id = i;
                return true;
            }
        }
        id = 0;
        return false;
    }

    private readonly uint _pid;
    private readonly IntPtr _mapping;
    private readonly IntPtr _view;
    private CancellationTokenSource? _heartbeatCts;
    private ManualResetEventSlim? _heartbeatDone;
    private bool _disposed;

    public PatchSessionClient(uint targetPid)
    {
        _pid = targetPid;
        TargetPid = targetPid;
        var name = $"Local\\GlassPlatform.PatchSession.{targetPid}";
        var (attributes, descriptor) = BuildSecurityAttributes();
        try
        {
            _mapping = NativeMethods.CreateFileMappingW(
                IntPtr.Zero, attributes, NativeMethods.PAGE_READWRITE, 0, SectionSize, name);
        }
        finally
        {
            if (descriptor != IntPtr.Zero)
                NativeMethods.LocalFree(descriptor);
            if (attributes != IntPtr.Zero)
                Marshal.FreeHGlobal(attributes);
        }
        if (_mapping == IntPtr.Zero)
            throw new InvalidOperationException(
                $"CreateFileMapping(PatchSession,{targetPid}) failed: {Marshal.GetLastWin32Error()}");
        _view = NativeMethods.MapViewOfFile(_mapping, NativeMethods.FILE_MAP_ALL_ACCESS, 0, 0,
            (UIntPtr)SectionSize);
        if (_view == IntPtr.Zero)
        {
            NativeMethods.CloseHandle(_mapping);
            throw new InvalidOperationException(
                $"MapViewOfFile(PatchSession,{targetPid}) failed: {Marshal.GetLastWin32Error()}");
        }
        WriteInt32(OffVersion, (int)Version);
        WriteInt32(OffTargetPid, (int)targetPid);
        WriteInt32(OffCommand, (int)CmdNone);
        WriteInt32(OffStatus, (int)StatusIdle);
        TouchHeartbeat();
    }

    // DACL: текущий пользователь + AppContainer (AU в SDDL). При неудаче — IntPtr.Zero
    // (дефолтная DACL секции, т.е. только владелец). Возвращает unmanaged
    // SECURITY_ATTRIBUTES (вызывающий освобождает) и descriptor (LocalFree).
    private static (IntPtr attributes, IntPtr descriptor) BuildSecurityAttributes()
    {
        IntPtr descriptor = IntPtr.Zero;
        try
        {
            if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(),
                    NativeMethods.TOKEN_QUERY, out var token))
                return (IntPtr.Zero, IntPtr.Zero);
            try
            {
                _ = NativeMethods.GetTokenInformationBuffer(token, NativeMethods.TokenUser, IntPtr.Zero, 0, out var length);
                if (length == 0)
                    return (IntPtr.Zero, IntPtr.Zero);
                var buffer = Marshal.AllocHGlobal((int)length);
                try
                {
                    if (!NativeMethods.GetTokenInformationBuffer(token, NativeMethods.TokenUser, buffer, length, out _))
                        return (IntPtr.Zero, IntPtr.Zero);
                    var sid = Marshal.ReadIntPtr(buffer);
                    if (sid == IntPtr.Zero ||
                        !NativeMethods.ConvertSidToStringSidW(sid, out var sidString))
                        return (IntPtr.Zero, IntPtr.Zero);
                    try
                    {
                        var sidText = Marshal.PtrToStringUni(sidString);
                        if (string.IsNullOrEmpty(sidText))
                            return (IntPtr.Zero, IntPtr.Zero);
                        // AppContainer: числовой SID S-1-15-2-1 (ALL APPLICATION PACKAGES),
                        // без алиасов — конвертер обязан принять.
                        var sddl = $"D:P(A;;GA;;;{sidText})(A;;GA;;;S-1-15-2-1)";
                        if (!NativeMethods.ConvertStringSecurityDescriptorToSecurityDescriptorW(
                                sddl, 1, out descriptor, out _))
                        {
                            // На неудаче значение descriptor не определено API:
                            // никогда не отдавать его вызывающему (иначе LocalFree по мусору).
                            descriptor = IntPtr.Zero;
                            return (IntPtr.Zero, IntPtr.Zero);
                        }
                    }
                    finally
                    {
                        NativeMethods.LocalFree(sidString);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                NativeMethods.CloseHandle(token);
            }

            var attrs = new NativeMethods.SECURITY_ATTRIBUTES
            {
                nLength = (uint)Marshal.SizeOf<NativeMethods.SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = descriptor,
                bInheritHandle = false,
            };
            var ptr = Marshal.AllocHGlobal(Marshal.SizeOf<NativeMethods.SECURITY_ATTRIBUTES>());
            Marshal.StructureToPtr(attrs, ptr, false);
            return (ptr, descriptor);
        }
        catch
        {
            if (descriptor != IntPtr.Zero)
                NativeMethods.LocalFree(descriptor);
            return (IntPtr.Zero, IntPtr.Zero);
        }
    }

    // Исход предпросмотра: Connected — платформа подтвердила подключение окна
    // (PreviewKind — GlassControlKind, 0 — подключено без маркера); Error —
    // текст причины из секции; RequiresRestart — прежний kind окна не имеет
    // полного detach, нужен перезапуск приложения.
    public readonly record struct PreviewOutcome(bool Connected, uint PreviewKind, bool RequiresRestart, string Error);

    public Task<PreviewOutcome> ApplyPreviewAsync(IntPtr hwnd, GlassPatchDocument doc)
    {
        return Task.Run(() =>
        {
            var json = Encoding.UTF8.GetBytes(GlassPatchCodec.Serialize(doc));
            if (json.Length == 0 || json.Length > JsonBufferBytes)
            {
                return new PreviewOutcome(false, 0, false,
                    $"patch JSON is {json.Length} bytes (buffer {JsonBufferBytes})");
            }
            Marshal.Copy(json, 0, IntPtr.Add(_view, OffPatchJson), json.Length);
            WriteInt64(OffTargetHwnd, hwnd.ToInt64());
            WriteInt32(OffPatchJsonBytes, json.Length);
            WriteInt32(OffTraceEnabled, 0);
            return SendPreviewCommand(CmdApplyPreview);
        });
    }

    public Task<PreviewOutcome> ClearPreviewAsync() => Task.Run(() => SendPreviewCommand(CmdClearPreview));

    private PreviewOutcome SendPreviewCommand(uint command)
    {
        if (SendCommandCore(command, 5000, out var error, out var code, out var kind))
            return new PreviewOutcome(true, kind, false, "");
        return new PreviewOutcome(false, 0, code == ErrRequiresRestart, error);
    }

    public Task<(bool Ok, string Error)> StartTraceAsync() =>
        Task.Run(() =>
        {
            var ok = TryStartTrace(out var error);
            return (ok, error);
        });

    public Task StopTraceAsync() => Task.Run(StopTrace);

    public Task<(bool Ok, string Error)> StopTraceWithResultAsync() =>
        Task.Run(() =>
        {
            var ok = TryStopTrace(out var error);
            return (ok, error);
        });

    public bool TryStartTrace(out string error)
    {
        error = "";
        var control = FindControlWindow(_pid);
        if (control == IntPtr.Zero)
        {
            error = "WndCompat control window not found";
            return false;
        }
        // StopTrace leaves detours attached but disables recording. Explicitly
        // disable it before resetting so a previous session cannot append to
        // the new ring while the start command is being prepared.
        SetTraceEnabled(false);
        ResetTraceRing();
        // Attach детуров приостанавливает все потоки цели: в большом процессе
        // это дольше 2 с. Короткий таймаут рвал протокол (StopTrace поверх
        // ещё идущего StartTrace терял обе команды, трасса оставалась пустой).
        return SendCommand(CmdStartTrace, 15000, out error);
    }

    // Дренаж детуров на стороне платформы долгий — тот же запас времени.
    public void StopTrace() => TryStopTrace(out _);

    public bool TryStopTrace(out string error) =>
        SendCommand(CmdStopTrace, 15000, out error);

    public void ClearPreview() => SendCommand(CmdClearPreview, out _);

    // Группы по API в порядке первого появления (как ProbeTrace: Api/Count/Sample).
    // Вызыватель (v2): базовый адрес модуля из записи резолвится по TOOLHELP-
    // снимку целевого процесса; не разрезолвился — Caller пуст, и строку
    // нельзя выбрать в ручное правило (MainWindow: CanSelect=false).
    // Сырой счётчик кольца (диагностика/ожидание первых записей).
    public int TraceCountRaw => ReadInt32(OffTraceCount);
    public int TraceHeadRaw => ReadInt32(OffTraceHead);
    public int TraceEnabledRaw => ReadInt32(OffTraceEnabled);

    // Счётчики причин отброса записи трассы (этап 1): индексы — зеркало
    // kGlassPatchTraceDbg* в GlassPatchSession.h. Заполняется при каждом
    // ReadTrace(); студия сбрасывает их на старте трассы (ResetTraceDbg).
    public int[] TraceDbgValues { get; private set; } = Array.Empty<int>();

    public void ResetTraceDbg()
    {
        TraceDbgValues = Array.Empty<int>();
        if (_view == IntPtr.Zero) return;
        try
        {
            for (int i = 0; i < TraceDbgCapacityCount; i++)
                WriteInt32(TraceDbgOffset + i * 4, 0);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("session trace dbg reset failed: " + ex.Message);
        }
    }

    private int[] ReadTraceDbgBlock()
    {
        var values = new int[TraceDbgCapacityCount];
        if (_view == IntPtr.Zero) return values;
        try
        {
            for (int i = 0; i < TraceDbgCapacityCount; i++)
                values[i] = ReadInt32(TraceDbgOffset + i * 4);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("session trace dbg read failed: " + ex.Message);
        }
        return values;
    }

    // Сырые записи трассы (этап 2): окна/сессии для группировки в студии.
    // Логический порядок кольца: слоты — (head - count .. head - 1) mod
    // capacity. Чтение с физического 0 после оборачивания traceHead
    // ротирует записи (новые первыми, старые следом) — дерево лога
    // получалось «вверх ногами» по времени.
    private static int RingFirstSlot(int head, int count) =>
        ((head - count) % TraceCapacity + TraceCapacity) % TraceCapacity;

    // Read the ring without resolving modules. Native Record increments Head
    // before filling an entry and Total at the end. Retry a short copy until
    // both cursors agree before and after it; a stable ring is read only once.
    // Toolhelp module resolution is deliberately left to AnalyzeTraceSnapshot.
    public TraceSnapshot CaptureTraceSnapshot()
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var snapshot = CaptureTraceSnapshotCore();
            if (snapshot.Head == snapshot.Total &&
                snapshot.Head == ReadInt32(OffTraceHead) &&
                snapshot.Total == ReadInt32(OffTraceCount))
            {
                if (snapshot.Total > TraceCapacity)
                {
                    StudioLog.Warn($"session trace ring overflow pid={_pid}: total={snapshot.Total} " +
                                   $"capacity={TraceCapacity}; oldest records were overwritten");
                }
                return snapshot;
            }
            Thread.Sleep(1);
        }
        throw new InvalidOperationException("trace ring did not become stable");
    }

    private TraceSnapshot CaptureTraceSnapshotCore()
    {
        var total = ReadInt32(OffTraceCount);
        var head = ReadInt32(OffTraceHead);
        var debug = ReadTraceDbgBlock();
        TraceDbgValues = debug;
        if (total <= 0)
        {
            StudioLog.Warn($"session trace read empty: count={total} head={head} " +
                           $"enabled={ReadInt32(OffTraceEnabled)} targetHwnd=0x{ReadInt64At(IntPtr.Add(_view, OffTargetHwnd)):X} " +
                           $"dbg=[{string.Join(",", debug)}]");
            return new TraceSnapshot(Array.Empty<TraceRawEntry>(), debug, head, total);
        }

        var count = Math.Min(total, TraceCapacity);
        var firstSlot = RingFirstSlot(head, count);
        // One contiguous copy of the ring is much cheaper than a Marshal.Copy
        // allocation for every field of every entry. The recording flag was
        // cleared by the caller before this method, so head/count are stable.
        var buffer = new byte[TraceCapacity * TraceEntrySize];
        Marshal.Copy(IntPtr.Add(_view, OffTrace), buffer, 0, buffer.Length);
        var result = new List<TraceRawEntry>(count);
        for (var k = 0; k < count; k++)
        {
            var entryOffset = ((firstSlot + k) % TraceCapacity) * TraceEntrySize;
            var entry = DecodeTraceEntry(buffer, entryOffset);
            if (entry is not null)
                result.Add(entry);
        }
        return new TraceSnapshot(result, debug, head, total);
    }

    // Декодер одной записи кольца (общая часть снимка и live-читателя).
    // Возвращает null для пустого/неизвестного apiId — такой слот просто
    // пропускается (он мог быть переиспользован или ещё не заполнен).
    internal static TraceRawEntry? DecodeTraceEntry(byte[] buffer, int entryOffset)
    {
        if (buffer.Length < entryOffset + TraceEntrySize)
            return null;
        var apiId = (uint)BitConverter.ToInt32(buffer, entryOffset);
        if (apiId == 0 || apiId >= (uint)TraceApiNames.Length)
            return null;
        var reserved1 = (uint)BitConverter.ToInt32(buffer, entryOffset + 68);
        var hasCallDepth = (reserved1 & 8) != 0;
        var callerBase = BitConverter.ToInt64(buffer, entryOffset + 56);
        return new TraceRawEntry(
            TraceApiNames[apiId],
            BitConverter.ToInt32(buffer, entryOffset + 24), BitConverter.ToInt32(buffer, entryOffset + 28),
            BitConverter.ToInt32(buffer, entryOffset + 32), BitConverter.ToInt32(buffer, entryOffset + 36),
            (uint)BitConverter.ToInt32(buffer, entryOffset + 40),
            BitConverter.ToInt32(buffer, entryOffset + 44), BitConverter.ToInt32(buffer, entryOffset + 48),
            callerBase,
            (uint)BitConverter.ToInt32(buffer, entryOffset + 64),
            (reserved1 >> 4) & 0x00FFFFFFu, (reserved1 & 1) != 0, "", (reserved1 & 2) != 0, (reserved1 & 4) != 0,
            BitConverter.ToInt64(buffer, entryOffset + 8), BitConverter.ToInt64(buffer, entryOffset + 16),
            BitConverter.ToInt64(buffer, entryOffset + 72), BitConverter.ToInt64(buffer, entryOffset + 80),
            hasCallDepth ? (int)((reserved1 >> 28) & 0x0F) : 0, hasCallDepth,
            (uint)BitConverter.ToInt32(buffer, entryOffset + 4),
            ReadTraceText(buffer, entryOffset), (uint)BitConverter.ToInt32(buffer, entryOffset + 600),
            BitConverter.ToUInt64(buffer, entryOffset + 608), BitConverter.ToUInt64(buffer, entryOffset + 616),
            // Хвост «до вызова» (v6) и класс темы (v7).
            BitConverter.ToUInt64(buffer, entryOffset + 624), BitConverter.ToUInt64(buffer, entryOffset + 632),
            BitConverter.ToInt32(buffer, entryOffset + 640), (uint)BitConverter.ToInt32(buffer, entryOffset + 644),
            // Класс темы (v7): снят зондом из HTHEME, студия его не резолвит.
            ReadTraceThemeClass(buffer, entryOffset));
    }

    // Live-читатель: прочитать `count` записей, начиная с порядкового номера
    // `firstSeq` (0 — первая запись кольца). Слот — firstSeq % capacity.
    // Безопасно во время записи: вызывающий гарантирует, что firstSeq + count
    // не превышает traceCount (запись с номером < traceCount уже видна
    // целиком, потому что traceCount инкрементируется последней).
    // Имена вызывателей для живых записей. Та же логика, что в AnalyzeTraceSnapshot:
    // базовый адрес модуля -> имя файла. Таблица модулей обновляется не чаще
    // раза в секунду, и только если в батче есть неизвестный базовый адрес.
    // Вызывается только с рабочего потока читателя.
    private Dictionary<long, string>? _liveModuleNames;
    private long _liveModuleNamesAt;
    // Переиспользуемый буфер чтения кольца живым читателем (см. ReadTraceEntries).
    private byte[] _traceReadBuffer = Array.Empty<byte>();

    public IReadOnlyList<TraceRawEntry> ResolveLiveCallers(IReadOnlyList<TraceRawEntry> entries)
    {
        var missing = false;
        foreach (var entry in entries)
        {
            if (entry.CallerModuleBase != 0 &&
                (_liveModuleNames is null || !_liveModuleNames.ContainsKey(entry.CallerModuleBase)))
            {
                missing = true;
                break;
            }
        }
        if (missing && (_liveModuleNames is null || Environment.TickCount64 - _liveModuleNamesAt > 1000))
        {
            _liveModuleNames = ResolveModuleNames(_pid);
            _liveModuleNamesAt = Environment.TickCount64;
        }
        if (_liveModuleNames is null || _liveModuleNames.Count == 0)
            return entries;
        var result = new TraceRawEntry[entries.Count];
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            result[i] = entry.CallerModuleBase != 0 && _liveModuleNames.TryGetValue(entry.CallerModuleBase, out var name)
                ? entry with { Caller = name }
                : entry;
        }
        return result;
    }

    public IReadOnlyList<TraceRawEntry> ReadTraceEntries(long firstSeq, int count)
    {
        if (count <= 0 || _view == IntPtr.Zero || firstSeq < 0)
            return Array.Empty<TraceRawEntry>();
        count = (int)Math.Min(count, TraceCapacity);
        // Слоты кольца идут подряд, поэтому нужный диапазон — не больше двух
        // смежных кусков: от слота firstSeq до конца кольца и с его начала.
        // Копируем куски целиком, а не по записи: копия на каждую запись
        // (712 байт) отнимала у читателя больше времени, чем он имеет между
        // опросами, а не успевший читатель и есть причина переполнения —
        // кольцо вмещает 16 384 записи, и всё, что записано сверх этого между
        // двумя чтениями, теряется.
        var slot = (int)(firstSeq % TraceCapacity);
        // Буфер копии живёт между чтениями: два с половиной мегабайта на
        // батч из 4096 записей попадали бы в LOH на каждом опросе, а читатель
        // и так работает в своём потоке (ResolveLiveCallers уже объявлен
        // однопоточным). Растёт только если батч стал больше.
        var needed = count * TraceEntrySize;
        if (_traceReadBuffer.Length < needed)
            _traceReadBuffer = new byte[needed];
        var buffer = _traceReadBuffer;
        var copied = 0;
        while (copied < count)
        {
            var chunk = Math.Min(count - copied, TraceCapacity - slot);
            Marshal.Copy(
                IntPtr.Add(_view, OffTrace + slot * TraceEntrySize),
                buffer, copied * TraceEntrySize, chunk * TraceEntrySize);
            copied += chunk;
            slot = 0;
        }
        var result = new List<TraceRawEntry>(count);
        for (var k = 0; k < count; k++)
        {
            var entry = DecodeTraceEntry(buffer, k * TraceEntrySize);
            if (entry is not null)
                result.Add(entry);
        }
        return result;
    }

    // Ожидание тишины курсоров кольца (сброс/стоп записи без гонки с
    // детуром, успевшим пройти проверку RecordingNow до выключения флага).
    public void WaitForRingQuiet(int quietMs = 30, int timeoutMs = 1000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        var head = TraceHeadRaw;
        var total = TraceCountRaw;
        var lastChange = Environment.TickCount64;
        while (Environment.TickCount64 < deadline)
        {
            Thread.Sleep(5);
            var nextHead = TraceHeadRaw;
            var nextTotal = TraceCountRaw;
            if (nextHead != head || nextTotal != total)
            {
                head = nextHead;
                total = nextTotal;
                lastChange = Environment.TickCount64;
            }
            else if (Environment.TickCount64 - lastChange >= quietMs)
                return;
        }
    }

    // Жив ли процесс цели (для авто-деактивации live-сессии).
    public bool IsTargetAlive()
    {
        try
        {
            return !string.IsNullOrEmpty(WindowProbe.ProcessExeOf(_pid));
        }
        catch
        {
            return false;
        }
    }

    // v3: текст текстового API — wchar_t text[256] по смещению 88 записи;
    // textLength (DWORD по смещению 600) идёт в TraceRawEntry отдельно.
    private static string ReadTraceText(byte[] buffer, int entryOffset)
    {
        var text = Encoding.Unicode.GetString(buffer, entryOffset + 88, 512);
        var end = text.IndexOf('\0');
        return end >= 0 ? text[..end] : text;
    }

    // Класс темы (v7, themeClass[32] после preFlags): пустая строка — вызов без
    // темы или класс не разрешён зондом.
    private static string ReadTraceThemeClass(byte[] buffer, int entryOffset)
    {
        var name = Encoding.Unicode.GetString(buffer, entryOffset + 648, 64);
        var end = name.IndexOf('\0');
        return end >= 0 ? name[..end] : name;
    }

    // Analyze a stable snapshot on a worker thread. Both public views are built
    // from the same entries, so there is only one ring read and one Toolhelp
    // module snapshot per capture instead of two independent reads.
    public TraceAnalysisResult AnalyzeTraceSnapshot(uint pid, TraceSnapshot snapshot)
    {
        var entries = snapshot.Entries;
        if (entries.Count == 0)
            return new TraceAnalysisResult(Array.Empty<TraceRawEntry>(), Array.Empty<TraceEventInfo>(), snapshot.DebugValues);

        var modules = ResolveModuleNames(pid);
        var raw = new List<TraceRawEntry>(entries.Count);
        foreach (var entry in entries)
        {
            var callerName = entry.CallerModuleBase != 0 && modules.TryGetValue(entry.CallerModuleBase, out var name)
                ? name
                : entry.Caller;
            raw.Add(entry with { Caller = callerName });
        }

        // Preserve the ring order for API groups, while the call-log projection
        // gets the same stable Tick64 ordering as ReadTraceRaw did previously.
        var order = new List<string>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var samples = new Dictionary<string, string>(StringComparer.Ordinal);
        var handled = new Dictionary<string, bool>(StringComparer.Ordinal);
        var callers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in raw)
        {
            if (!counts.ContainsKey(entry.Api))
            {
                order.Add(entry.Api);
                samples[entry.Api] = FormatSample(entry);
            }
            if (!callers.ContainsKey(entry.Api) && !string.IsNullOrEmpty(entry.Caller))
                callers[entry.Api] = entry.Caller;
            counts[entry.Api] = counts.GetValueOrDefault(entry.Api) + 1;
            if (entry.HandledByPlatform)
                handled[entry.Api] = true;
        }

        var events = new List<TraceEventInfo>(order.Count);
        foreach (var api in order)
        {
            events.Add(new TraceEventInfo(api, callers.GetValueOrDefault(api, ""),
                counts[api], samples[api], handled.GetValueOrDefault(api)));
        }

        // OrderBy is stable: equal timestamps retain their original ring order.
        return new TraceAnalysisResult(raw.OrderBy(e => e.Tick64).ToList(), events, snapshot.DebugValues);
    }

    public IReadOnlyList<TraceRawEntry> ReadTraceRaw() =>
        AnalyzeTraceSnapshot(_pid, CaptureTraceSnapshot()).Raw;

    public IReadOnlyList<TraceEventInfo> ReadTrace() =>
        AnalyzeTraceSnapshot(_pid, CaptureTraceSnapshot()).Events;

    // Образец вызова из первой записи группы: rect/color/part/state (v2).
    private static string FormatSample(TraceRawEntry entry)
    {
        var text = "";
        if (entry.Right != entry.Left || entry.Bottom != entry.Top)
            text = $"rect=[{entry.Left},{entry.Top},{entry.Right},{entry.Bottom}]";
        if (entry.Color != 0)
            text += (text.Length > 0 ? " " : "") + $"color=0x{entry.Color:X6}";
        if (entry.Part != 0 || entry.State != 0)
            text += (text.Length > 0 ? " " : "") + $"part={entry.Part} state={entry.State}";
        return text;
    }

    // Базовый адрес -> имя файла модуля целевого процесса (TOOLHELP-снимок).
    private static Dictionary<long, string> ResolveModuleNames(uint pid)
    {
        var map = new Dictionary<long, string>();
        var snapshot = NativeMethods.CreateToolhelp32Snapshot(
            NativeMethods.TH32CS_SNAPMODULE | NativeMethods.TH32CS_SNAPMODULE32, pid);
        if (snapshot == IntPtr.Zero || snapshot.ToInt64() == -1)
            return map;
        try
        {
            var me = new NativeMethods.MODULEENTRY32W
            {
                dwSize = (uint)Marshal.SizeOf<NativeMethods.MODULEENTRY32W>(),
            };
            if (!NativeMethods.Module32FirstW(snapshot, ref me))
                return map;
            do
            {
                if (me.modBaseAddr != IntPtr.Zero && !string.IsNullOrEmpty(me.szModule))
                    map[me.modBaseAddr.ToInt64()] = me.szModule;
                me.dwSize = (uint)Marshal.SizeOf<NativeMethods.MODULEENTRY32W>();
            }
            while (NativeMethods.Module32NextW(snapshot, ref me));
        }
        finally
        {
            NativeMethods.CloseHandle(snapshot);
        }
        return map;
    }

    // Синхронное ядро отправки: пишет команду, постит в control-окно, ждёт
    // терминальный статус (Ok/Error); Pending означает, что финал напишет
    // обработчик переподключения на потоке-владельце окна. Вызывать НЕ с
    // UI-потока (ожидание до timeoutMs) — публичные async-обёртки рядом.
    private bool SendCommandCore(uint command, int timeoutMs, out string error, out int errorCode, out uint previewKind)
    {
        error = "";
        errorCode = 0;
        previewKind = 0;
        var control = FindControlWindow(_pid);
        if (control == IntPtr.Zero)
        {
            error = "WndCompat control window not found";
            errorCode = -1;
            return false;
        }
        TouchHeartbeat();
        WriteInt32(OffStatus, (int)StatusIdle);
        WriteInt32(OffErrorCode, 0);
        WriteInt32(OffCommand, (int)command);
        if (!NativeMethods.PostMessageW(control, WM_GLASS_PATCH_SESSION, IntPtr.Zero, IntPtr.Zero))
        {
            error = $"PostMessage(WM_GLASS_PATCH_SESSION) failed: {Marshal.GetLastWin32Error()}";
            errorCode = -1;
            return false;
        }
        EnsureHeartbeatLoop();
        for (var waited = 0; waited < timeoutMs; waited += 20)
        {
            var status = (uint)ReadInt32(OffStatus);
            if (status == StatusOk)
            {
                previewKind = (uint)ReadInt32(OffPreviewKind);
                return true;
            }
            if (status == StatusError)
            {
                errorCode = ReadInt32(OffErrorCode);
                var text = ReadErrorText();
                error = string.IsNullOrEmpty(text)
                    ? $"platform rejected command {command} (error {errorCode})"
                    : text;
                return false;
            }
            Thread.Sleep(20);
        }
        error = $"no response from platform for command {command} within {timeoutMs}ms";
        errorCode = -1;
        return false;
    }

    private bool SendCommand(uint command, int timeoutMs, out string error) =>
        SendCommandCore(command, timeoutMs, out error, out _, out _);

    private bool SendCommand(uint command, out string error) => SendCommand(command, 2000, out error);

    private string ReadErrorText()
    {
        var end = OffErrorText;
        var limit = OffErrorText + 128 * 2;
        while (end + 1 < limit && ReadInt16At(IntPtr.Add(_view, end)) != 0)
            end += 2;
        return Marshal.PtrToStringUni(IntPtr.Add(_view, OffErrorText), (end - OffErrorText) / 2) ?? "";
    }

    private void EnsureHeartbeatLoop()
    {
        if (_heartbeatCts is not null)
            return;
        var cts = new CancellationTokenSource();
        _heartbeatCts = cts;
        var done = new ManualResetEventSlim(false);
        _heartbeatDone = done;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    TouchHeartbeat();
                    try
                    {
                        await Task.Delay(500, token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
            finally
            {
                done.Set();
            }
        });
    }

    private void TouchHeartbeat()
    {
        WriteInt64(OffHeartbeat, Environment.TickCount64);
    }

    // Единственный поиск control-окна — PlatformLauncher.FindControlWindow
    // (окно с HWND_MESSAGE; EnumWindows его не видит).
    private static IntPtr FindControlWindow(uint pid) => PlatformLauncher.FindControlWindow(pid);

    // Запись/чтение секции — Marshal.Copy + BitConverter (little-endian, Windows x86/x64).
    // Корень падений Auto preview был не в примитивах записи: представление секции
    // создавалось с PAGE_NOACCESS из-за неверной константы FILE_MAP_ALL_ACCESS
    // (0x001F0000 вместо 0x000F001F), что показал VirtualQuery (protect=0x1).
    private int ReadInt32(int offset) => ReadInt32At(IntPtr.Add(_view, offset));

    private void WriteInt32(int offset, int value) =>
        Marshal.Copy(BitConverter.GetBytes(value), 0, IntPtr.Add(_view, offset), 4);

    private void WriteInt64(int offset, long value) =>
        Marshal.Copy(BitConverter.GetBytes(value), 0, IntPtr.Add(_view, offset), 8);

    private static int ReadInt32At(IntPtr addr)
    {
        var bytes = new byte[4];
        Marshal.Copy(addr, bytes, 0, bytes.Length);
        return BitConverter.ToInt32(bytes, 0);
    }

    private static long ReadInt64At(IntPtr addr)
    {
        var bytes = new byte[8];
        Marshal.Copy(addr, bytes, 0, bytes.Length);
        return BitConverter.ToInt64(bytes, 0);
    }

    private static short ReadInt16At(IntPtr addr)
    {
        var bytes = new byte[2];
        Marshal.Copy(addr, bytes, 0, bytes.Length);
        return BitConverter.ToInt16(bytes, 0);
    }

    // PID цели сессии (MainWindow сравнивает клиент с выбранным процессом).
    public uint TargetPid { get; }

    // Установить целевую HWND окна трассы в секции.
    public void SetTraceTarget(IntPtr hwnd) => WriteInt64(OffTargetHwnd, hwnd.ToInt64());

    // Режим «только зонд» (этап 5): без WndCompat флаг traceEnabled ставит
    // сама студия, до GlassCore_ProbeOnlyInit.
    public void SetTraceEnabled(bool enabled) => WriteInt32(OffTraceEnabled, enabled ? 1 : 0);

    // Сбросить кольцо перед стартом ApiProbe.
    public void ResetTraceRing()
    {
        WriteInt32(OffTraceHead, 0);
        WriteInt32(OffTraceCount, 0);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            _heartbeatCts?.Cancel();
        }
        catch
        {
            // best effort
        }
        // Не анмапить представление, пока фоновый цикл может в него писать.
        _heartbeatDone?.Wait(700);
        _heartbeatDone?.Dispose();
        _heartbeatDone = null;
        _heartbeatCts?.Dispose();
        _heartbeatCts = null;
        if (_view != IntPtr.Zero)
        {
            NativeMethods.UnmapViewOfFile(_view);
            NativeMethods.CloseHandle(_mapping);
        }
    }
}
