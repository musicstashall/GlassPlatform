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
    private const int TraceEntrySize = 32;
    private const int TraceCapacity = 512;
    private const int SectionSize = OffTrace + TraceCapacity * TraceEntrySize;

    private const uint Version = 1;
    private const uint CmdNone = 0;
    private const uint CmdApplyPreview = 1;
    private const uint CmdClearPreview = 2;
    private const uint CmdStartTrace = 3;
    private const uint CmdStopTrace = 4;
    private const uint StatusIdle = 0;
    private const uint StatusOk = 1;
    private const uint StatusError = 2;

    private const uint WM_GLASS_PATCH_SESSION = 0x8000 + 0xE11;
    private const string ControlClassName = "WndCompat.ControlWindow";
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    // Диагностика: синхронные записи шагов сессии в файл (последняя строка перед
    // крашем указывает шаг). Убрать после локализации падения на Auto preview.
    private static void Breadcrumb(string step)
    {
        StudioLog.Info("[session] " + step);
        try
        {
            File.AppendAllText(
                Path.Combine(Path.GetTempPath(), "GlassUIStudio-SessionDebug.log"),
                $"{DateTime.UtcNow:HH:mm:ss.fff} [tid={Environment.CurrentManagedThreadId}] {step}\n");
        }
        catch
        {
            // диагностика не должна влиять на работу
        }
    }

    // Имена API в каталожной форме "модуль!Имя" (как Probe-трасса): каталог и
    // вердикт Auto считают группы по этим строкам.
    private static readonly string[] TraceApiNames =
    {
        "", "user32!BeginPaint", "user32!EndPaint", "user32!GetDC", "user32!ReleaseDC",
        "gdi32!ExtTextOutW", "user32!DrawTextW", "user32!DrawTextExW", "gdi32!TextOutW",
        "user32!FillRect", "gdi32!PatBlt", "uxtheme!DrawThemeTextEx", "gdi32!SetBkColor",
        "gdi32!BitBlt", "gdi32!StretchBlt", "msimg32!AlphaBlend", "msimg32!TransparentBlt",
        "gdi32!StretchDIBits", "user32!DrawFrameControl", "user32!DrawEdge",
        "user32!DrawIconEx", "msimg32!GradientFill",
    };

    private readonly uint _pid;
    private readonly IntPtr _mapping;
    private readonly IntPtr _view;
    private CancellationTokenSource? _heartbeatCts;
    private ManualResetEventSlim? _heartbeatDone;
    private bool _disposed;

    public PatchSessionClient(uint targetPid)
    {
        _pid = targetPid;
        var name = $"Local\\GlassPlatform.PatchSession.{targetPid}";
        Breadcrumb($"ctor pid={targetPid} begin");
        var (attributes, descriptor) = BuildSecurityAttributes();
        Breadcrumb($"ctor security attrs=0x{attributes.ToInt64():X} desc=0x{descriptor.ToInt64():X}");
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
        Breadcrumb($"ctor mapping=0x{_mapping.ToInt64():X}");
        _view = NativeMethods.MapViewOfFile(_mapping, NativeMethods.FILE_MAP_ALL_ACCESS, 0, 0,
            (UIntPtr)SectionSize);
        Breadcrumb($"ctor view=0x{_view.ToInt64():X}");
        if (_view == IntPtr.Zero)
        {
            NativeMethods.CloseHandle(_mapping);
            throw new InvalidOperationException(
                $"MapViewOfFile(PatchSession,{targetPid}) failed: {Marshal.GetLastWin32Error()}");
        }
        try
        {
            var vq = NativeMethods.VirtualQuery(_view, out var mbi,
                (UIntPtr)Marshal.SizeOf<NativeMethods.MEMORY_BASIC_INFORMATION>());
            Breadcrumb($"ctor vq ret={vq} base=0x{mbi.BaseAddress.ToInt64():X} " +
                       $"alloc=0x{mbi.AllocationBase.ToInt64():X} region={mbi.RegionSize} " +
                       $"state=0x{mbi.State:X} protect=0x{mbi.Protect:X} type=0x{mbi.Type:X}");
        }
        catch (Exception ex)
        {
            Breadcrumb("ctor vq failed: " + ex.Message);
        }
        WriteInt32(OffVersion, (int)Version);
        Breadcrumb("ctor wrote version");
        WriteInt32(OffTargetPid, (int)targetPid);
        Breadcrumb("ctor wrote pid");
        WriteInt32(OffCommand, (int)CmdNone);
        WriteInt32(OffStatus, (int)StatusIdle);
        Breadcrumb("ctor wrote cmd/status");
        TouchHeartbeat();
        Breadcrumb("ctor init done");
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

    public bool TryApplyPreview(IntPtr hwnd, GlassPatchDocument doc, out string error)
    {
        error = "";
        Breadcrumb("apply begin");
        var control = FindControlWindow(_pid);
        Breadcrumb($"apply control=0x{control.ToInt64():X}");
        if (control == IntPtr.Zero)
        {
            error = "WndCompat control window not found (platform not injected or PopupOnly without it)";
            return false;
        }
        Breadcrumb("apply serialize begin");
        var json = Encoding.UTF8.GetBytes(GlassPatchCodec.Serialize(doc));
        if (json.Length == 0 || json.Length > JsonBufferBytes)
        {
            error = $"patch JSON is {json.Length} bytes (buffer {JsonBufferBytes})";
            return false;
        }
        Breadcrumb($"apply: copy json {json.Length}B to view+{OffPatchJson}");
        Marshal.Copy(json, 0, IntPtr.Add(_view, OffPatchJson), json.Length);
        WriteInt64(OffTargetHwnd, hwnd.ToInt64());
        WriteInt32(OffPatchJsonBytes, json.Length);
        WriteInt32(OffTraceEnabled, 0);
        return SendCommand(control, CmdApplyPreview, out error);
    }

    public bool TryStartTrace(out string error)
    {
        error = "";
        var control = FindControlWindow(_pid);
        if (control == IntPtr.Zero)
        {
            error = "WndCompat control window not found";
            return false;
        }
        // Сброс кольца до старта: детуры ещё выключены (traceEnabled=0).
        WriteInt32(OffTraceHead, 0);
        WriteInt32(OffTraceCount, 0);
        return SendCommand(control, CmdStartTrace, out error);
    }

    public void StopTrace()
    {
        var control = FindControlWindow(_pid);
        if (control == IntPtr.Zero)
            return;
        SendCommand(control, CmdStopTrace, out _);
    }

    public void ClearPreview()
    {
        var control = FindControlWindow(_pid);
        if (control == IntPtr.Zero)
            return;
        SendCommand(control, CmdClearPreview, out _);
    }

    // Группы по API в порядке первого появления (как ProbeTrace: Api/Count/Sample).
    // Caller кольцом не записывается (этап 2), помечается "session".
    public IReadOnlyList<TraceEventInfo> ReadTrace()
    {
        var total = ReadInt32(OffTraceCount);
        if (total <= 0)
            return Array.Empty<TraceEventInfo>();
        var start = total > TraceCapacity ? total - TraceCapacity : 0;
        var order = new List<uint>();
        var counts = new Dictionary<uint, int>();
        var samples = new Dictionary<uint, string>();
        for (var i = start; i < total; i++)
        {
            var entry = IntPtr.Add(_view, OffTrace + (i % TraceCapacity) * TraceEntrySize);
            var apiId = (uint)ReadInt32At(entry);
            if (apiId == 0 || apiId >= (uint)TraceApiNames.Length)
                continue;
            if (!counts.ContainsKey(apiId))
            {
                order.Add(apiId);
                var threadId = ReadInt32At(IntPtr.Add(entry, 4));
                var tick = ReadInt64At(IntPtr.Add(entry, 16));
                samples[apiId] = $"tid={threadId} tick={tick}";
            }
            counts[apiId] = counts.GetValueOrDefault(apiId) + 1;
        }
        var result = new List<TraceEventInfo>(order.Count);
        foreach (var apiId in order)
        {
            result.Add(new TraceEventInfo(TraceApiNames[apiId], "session",
                counts[apiId], samples[apiId]));
        }
        return result;
    }

    private bool SendCommand(IntPtr control, uint command, out string error)
    {
        error = "";
        TouchHeartbeat();
        WriteInt32(OffStatus, (int)StatusIdle);
        WriteInt32(OffErrorCode, 0);
        WriteInt32(OffCommand, (int)command);
        Breadcrumb($"send cmd={command} to 0x{control.ToInt64():X}");
        if (!NativeMethods.PostMessageW(control, WM_GLASS_PATCH_SESSION, IntPtr.Zero, IntPtr.Zero))
        {
            error = $"PostMessage(WM_GLASS_PATCH_SESSION) failed: {Marshal.GetLastWin32Error()}";
            return false;
        }
        EnsureHeartbeatLoop();
        for (var waited = 0; waited < 2000; waited += 20)
        {
            var status = (uint)ReadInt32(OffStatus);
            if (status == StatusOk)
                return true;
            if (status == StatusError)
            {
                var code = ReadInt32(OffErrorCode);
                var text = ReadErrorText();
                error = string.IsNullOrEmpty(text)
                    ? $"platform rejected command {command} (error {code})"
                    : text;
                return false;
            }
            System.Threading.Thread.Sleep(20);
        }
        error = $"no response from platform for command {command} within 2s";
        return false;
    }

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

    private static IntPtr FindControlWindow(uint pid)
    {
        var child = IntPtr.Zero;
        while (true)
        {
            Breadcrumb($"find iter begin after=0x{child.ToInt64():X}");
            child = NativeMethods.FindWindowExW(HWND_MESSAGE, child, ControlClassName, null);
            if (child == IntPtr.Zero)
            {
                Breadcrumb("find iter done: none");
                return IntPtr.Zero;
            }
            NativeMethods.GetWindowThreadProcessId(child, out var ownerPid);
            Breadcrumb($"find candidate hwnd=0x{child.ToInt64():X} owner={ownerPid}");
            if (ownerPid == pid)
                return child;
        }
    }

    // Запись в секцию — через RtlMoveMemory (pinned-буфер): и Marshal.WriteInt32/64,
    // и Marshal.Copy(byte[] -> IntPtr) падают AV на первой записи конструктора сессии
    // на x86 (крошки обрываются между "ctor view" и "ctor wrote version"), хотя
    // MapViewOfFile возвращает ненулевой адрес. Чтение (IntPtr -> byte[]) при этом
    // работает (захват BMP). Раскладка little-endian (Windows x86/x64).
    private int ReadInt32(int offset) => ReadInt32At(IntPtr.Add(_view, offset));

    private void WriteInt32(int offset, int value) => WriteBytes(offset, BitConverter.GetBytes(value));

    private void WriteInt64(int offset, long value) => WriteBytes(offset, BitConverter.GetBytes(value));

    private void WriteBytes(int offset, byte[] bytes)
    {
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            NativeMethods.CopyMemory(IntPtr.Add(_view, offset), pin.AddrOfPinnedObject(),
                (UIntPtr)bytes.Length);
        }
        finally
        {
            pin.Free();
        }
    }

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
