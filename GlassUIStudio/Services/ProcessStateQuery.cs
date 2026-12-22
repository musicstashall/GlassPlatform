using System.Runtime.InteropServices;

namespace GlassUIStudio.Services;

/// <summary>
/// Снимок состояния целевого процесса глазами WndCompat («почему не действует»).
/// Заполняется платформенной стороной по WM_COPYDATA-запросу; см.
/// GlassShared/include/GlassProcessState.h (раскладка фиксирована, совпадение
/// полей C++/C# проверяется GlassSetup/tests/glass_patch_contract.py).
/// </summary>
public sealed class ProcessStateInfo
{
    public const uint FlagAttached = 0x00000001;
    public const uint FlagInBlockList = 0x00000002;
    public const uint FlagClassHardBlocked = 0x00000004;
    public const uint FlagRuleConflict = 0x00000008;
    public const uint FlagTargetElevated = 0x00000010;
    public const uint FlagFromPreviewPatch = 0x00000020;

    /// <summary>InjectionMode процесса: 0 Forbidden, 1 PopupOnly, 2 Full.</summary>
    public uint Mode { get; init; }

    /// <summary>Значение AttachList для exe; uint.MaxValue — записи нет (дефолт PopupOnly).</summary>
    public uint AttachListMode { get; init; }

    public uint Flags { get; init; }
    public string ConflictPatchId { get; init; } = "";
    public string ConflictClass { get; init; } = "";

    public bool Has(uint flag) => (Flags & flag) != 0;
}

/// <summary>
/// Запрос состояния процесса у WndCompat в целевом приложении: WM_COPYDATA
/// на скрытое control-окно "WndCompat.ControlWindow" выбранного процесса,
/// ответ — обратным WM_COPYDATA на reply-окно студии (создаётся на UI-потоке
/// в конструкторе, см. EnsureReplyWindow).
/// </summary>
public static class ProcessStateQuery
{
    private const uint CopyDataId = 0x47505331; // 'GPS1', GlassShared::kGlassCopyDataProcessState
    private const uint QueryVersion = 1;
    private const string ControlWindowClass = "WndCompat.ControlWindow";
    private const string ReplyWindowClass = "GlassUIStudio.ProcessStateReply";

    // Зеркало HKCU\Software\StanislavKa\GlassPlatform\AttachList
    // (GlassShared/include/DefaultProcessLists.h, kAttachListSubkey).
    private const string AttachListSubkey = @"Software\StanislavKa\GlassPlatform\AttachList";
    private const uint ModeFull = 2;

    private static readonly NativeMethods.WndProc s_wndProc = StaticWndProc;
    private static readonly ManualResetEventSlim s_replyEvent = new(false);
    private static readonly object s_queryLock = new();
    private static readonly byte[] s_replyBuffer = new byte[Marshal.SizeOf<GlassProcessStateQuery>()];
    private static IntPtr s_replyHwnd;
    private static bool s_classRegistered;

    // Порядок и типы полей обязаны совпадать с GlassProcessStateQuery в C++.
    [StructLayout(LayoutKind.Sequential, Pack = 8, CharSet = CharSet.Unicode)]
    private struct GlassProcessStateQuery
    {
        public uint version;
        public uint pid;
        public ulong hwnd;
        public uint reserved;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string className;

        public uint mode;
        public uint attachListMode;
        public uint flags;
        public uint reserved2;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string conflictPatchId;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string conflictClass;
    }

    /// <summary>Создаёт скрытое reply-окно. Вызывать один раз на UI-потоке (конструктор MainWindow).</summary>
    public static void EnsureReplyWindow()
    {
        if (s_replyHwnd != IntPtr.Zero)
            return;

        var instance = NativeMethods.GetModuleHandleW(null);
        if (!s_classRegistered)
        {
            var wc = new NativeMethods.WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
                lpfnWndProc = s_wndProc,
                hInstance = instance,
                lpszClassName = ReplyWindowClass,
            };
            var atom = NativeMethods.RegisterClassExW(ref wc);
            s_classRegistered = atom != 0 || Marshal.GetLastWin32Error() == 1410;
            if (!s_classRegistered)
                return;
        }

        var messageParent = new IntPtr(-3); // HWND_MESSAGE: окно без всплытия на рабочем столе
        s_replyHwnd = NativeMethods.CreateWindowExW(0, ReplyWindowClass, "process-state-reply",
            NativeMethods.WS_POPUP, 0, 0, 0, 0, messageParent, IntPtr.Zero, instance, IntPtr.Zero);
    }

    private static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == NativeMethods.WM_COPYDATA && lParam != IntPtr.Zero)
        {
            var cds = Marshal.PtrToStructure<NativeMethods.COPYDATASTRUCT>(lParam);
            if (cds.dwData == (UIntPtr)CopyDataId && cds.lpData != IntPtr.Zero &&
                cds.cbData > 0 && cds.cbData <= s_replyBuffer.Length)
            {
                Marshal.Copy(cds.lpData, s_replyBuffer, 0, (int)cds.cbData);
                s_replyEvent.Set();
            }
            return (IntPtr)1;
        }
        return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static IntPtr FindControlWindow(uint pid)
    {
        if (pid == 0)
            return IntPtr.Zero;
        var found = IntPtr.Zero;
        NativeMethods.EnumWindowsProc callback = (hwnd, _) =>
        {
            if (WindowProbe.ClassNameOf(hwnd) != ControlWindowClass)
                return true;
            NativeMethods.GetWindowThreadProcessId(hwnd, out var windowPid);
            if (windowPid == pid)
            {
                found = hwnd;
                return false;
            }
            return true;
        };
        NativeMethods.EnumWindows(callback, IntPtr.Zero);
        return found;
    }

    /// <summary>
    /// Синхронный запрос (вызывать с фонового потока: внутри SendMessageTimeout
    /// и ожидание ответа висят до 3 секунд). Null — платформа не ответила:
    /// control-окна нет (не инжектирована/не та разрядность) или окно занято.
    /// </summary>
    public static ProcessStateInfo? Query(WindowElement info)
    {
        if (info is null || s_replyHwnd == IntPtr.Zero)
            return null;
        var control = FindControlWindow(info.ProcessId);
        if (control == IntPtr.Zero)
            return null;

        lock (s_queryLock)
        {
            var query = new GlassProcessStateQuery
            {
                version = QueryVersion,
                pid = info.ProcessId,
                hwnd = (ulong)info.Hwnd.ToInt64(),
                reserved = 0,
                className = info.ClassName ?? "",
                mode = 0,
                attachListMode = uint.MaxValue,
                flags = 0,
                reserved2 = 0,
                conflictPatchId = "",
                conflictClass = "",
            };

            var querySize = Marshal.SizeOf<GlassProcessStateQuery>();
            var queryPtr = Marshal.AllocHGlobal(querySize);
            var cdsPtr = Marshal.AllocHGlobal(Marshal.SizeOf<NativeMethods.COPYDATASTRUCT>());
            try
            {
                Marshal.StructureToPtr(query, queryPtr, false);
                var cds = new NativeMethods.COPYDATASTRUCT
                {
                    dwData = (UIntPtr)CopyDataId,
                    cbData = (uint)querySize,
                    lpData = queryPtr,
                };
                Marshal.StructureToPtr(cds, cdsPtr, false);

                s_replyEvent.Reset();
                NativeMethods.SendMessageTimeoutW(control, NativeMethods.WM_COPYDATA,
                    s_replyHwnd, cdsPtr, NativeMethods.SMTO_ABORTIFHUNG, 1500, out _);
                if (!s_replyEvent.Wait(1500))
                    return null;

                var handle = GCHandle.Alloc(s_replyBuffer, GCHandleType.Pinned);
                try
                {
                    var reply = Marshal.PtrToStructure<GlassProcessStateQuery>(handle.AddrOfPinnedObject());
                    return new ProcessStateInfo
                    {
                        Mode = reply.mode,
                        AttachListMode = reply.attachListMode,
                        Flags = reply.flags,
                        ConflictPatchId = reply.conflictPatchId ?? "",
                        ConflictClass = reply.conflictClass ?? "",
                    };
                }
                finally
                {
                    handle.Free();
                }
            }
            finally
            {
                Marshal.FreeHGlobal(queryPtr);
                Marshal.FreeHGlobal(cdsPtr);
            }
        }
    }

    /// <summary>Текущий процесс студии повышен (свой токен, TokenElevation).</summary>
    public static bool IsCurrentProcessElevated()
    {
        if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(),
                NativeMethods.TOKEN_QUERY, out var token))
        {
            return false;
        }
        try
        {
            var elevation = new NativeMethods.TOKEN_ELEVATION();
            return NativeMethods.GetTokenInformation(token, NativeMethods.TokenElevation,
                       ref elevation, (uint)Marshal.SizeOf<NativeMethods.TOKEN_ELEVATION>(), out _) &&
                   elevation.TokenIsElevated != 0;
        }
        finally
        {
            NativeMethods.CloseHandle(token);
        }
    }

    /// <summary>
    /// Включает Full для exe в HKCU AttachList (значение 2 = InjectionMode.Full).
    /// Действует со следующего запуска приложения: уже идущий процесс не переинжектируется.
    /// </summary>
    public static bool TryEnableFullForExe(string exeName, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(exeName))
        {
            error = "empty exe name";
            return false;
        }
        var data = BitConverter.GetBytes(ModeFull);
        var status = NativeMethods.RegSetKeyValueW(NativeMethods.HKEY_CURRENT_USER,
            AttachListSubkey, exeName, NativeMethods.REG_DWORD, data, (uint)data.Length);
        if (status == 0)
            return true;
        error = new System.ComponentModel.Win32Exception((int)status).Message;
        return false;
    }
}
