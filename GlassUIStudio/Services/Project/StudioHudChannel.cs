using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32;

namespace GlassUIStudio.Services.Project;

// Канал взаимодействия экземпляров студии по поводу HUD.
//
// Правило: HUD у пользователя один, и владеет им тот, кто включил последним.
// Обмен — через окно владельца, без файлов и без опроса:
//   1. новый владелец читает запись (pid;hwnd;время старта процесса) из реестра
//      студии — это адрес, куда отправить сообщение;
//   2. проверяет, живы ли pid и окно (окно должно принадлежать тому же pid);
//   3. шлёт в это окно зарегистрированное сообщение «отпусти HUD»; владелец
//      его получает, гасит свой HUD и стирает запись;
//   4. записывает себя владельцем — одна запись на все экземпляры, один
//      держатель HUD.
// Если окно не ответило (зависло), сообщение ставится в очередь — владелец
// отпустит HUD, когда освободится. Запись, у которой уже нет ни процесса, ни
// окна, не считается владельцем: любой экземпляр вправе стереть её и
// перезаписать на себя, поэтому падение студии ничего не блокирует.
public static class StudioHudChannel
{
    // Имя сообщения общее для всех процессов; идентификатор выдаёт система.
    private const string ReleaseMessageName = "GlassUIStudio.HudRelease";

    private static readonly uint s_releaseMessage =
        NativeMethods.RegisterWindowMessageW(ReleaseMessageName);

    // Сообщение «отпусти HUD»: отправляется в окно текущего владельца,
    // wParam — pid отправителя (для журнала и текста в строке состояния).
    public static uint ReleaseMessage => s_releaseMessage;

    // Владелец: pid для проверки живости, hwnd как адрес сообщения и время
    // старта процесса, чтобы переиспользованный pid не считался владельцем.
    public readonly record struct StudioHudOwner(int Pid, long Hwnd, long StartTicks);

    public static bool TryReadOwner(out StudioHudOwner owner)
    {
        owner = default;
        string? raw = null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StudioRegistry.SubKey, writable: false);
            raw = key?.GetValue(StudioRegistry.HudOwnerValue) as string;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
        {
            StudioLog.Warn("hud channel: owner record unreadable: " + ex.Message);
            return false;
        }
        if (!TryParseOwner(raw, out owner))
            return false;
        return IsLive(owner);
    }

    // Запись владельца: перезаписывается целиком, побеждает последний.
    public static void PublishOwner(IntPtr hwnd)
    {
        var ticks = CurrentStartTicks();
        var raw = string.Join(';',
            Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
            hwnd.ToInt64().ToString(CultureInfo.InvariantCulture),
            ticks.ToString(CultureInfo.InvariantCulture));
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(StudioRegistry.SubKey, writable: true);
            key?.SetValue(StudioRegistry.HudOwnerValue, raw, RegistryValueKind.String);
            StudioLog.Info($"hud channel: owner record written pid={Environment.ProcessId} hwnd=0x{hwnd.ToInt64():X}");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                                   ex is IOException)
        {
            StudioLog.Warn("hud channel: owner record write failed: " + ex.Message);
        }
    }

    // Стирает запись, если она наша, либо если за ней уже нет ни процесса, ни
    // окна. Живую чужую запись не трогает: иначе уступающая студия стёрла бы
    // запись нового владельца.
    public static void ClearOwner(IntPtr hwnd)
    {
        try
        {
            if (!TryParseOwner(CurrentRaw(), out var owner))
                return;
            var ours = owner.Pid == Environment.ProcessId && owner.Hwnd == hwnd.ToInt64();
            if (!ours && IsLive(owner))
                return;
            DeleteRecord();
            StudioLog.Info(ours
                ? "hud channel: owner record cleared."
                : $"hud channel: stale owner record removed pid={owner.Pid} hwnd=0x{owner.Hwnd:X}.");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                                   ex is IOException)
        {
            StudioLog.Warn("hud channel: owner record cleanup failed: " + ex.Message);
        }
    }

    // Захват HUD: спросить живого владельца, стереть мёртвую запись, записать
    // себя. previousPid — кому ушло сообщение (0, если владельца не было).
    public static bool Claim(IntPtr hwnd, out int previousPid)
    {
        previousPid = 0;
        var mine = hwnd.ToInt64();
        if (TryParseOwner(CurrentRaw(), out var owner))
        {
            if (owner.Pid == Environment.ProcessId && owner.Hwnd == mine)
            {
                // Мы и так владелец: ничего не спрашиваем и не перезаписываем.
                return true;
            }
            if (IsLive(owner))
            {
                previousPid = owner.Pid;
                RequestRelease(owner);
            }
            else
            {
                // Ни процесса, ни окна: запись мёртвая, её вправе стереть любой
                // экземпляр — и сразу записать на себя.
                DeleteRecord();
                StudioLog.Info($"hud channel: stale owner record replaced pid={owner.Pid} hwnd=0x{owner.Hwnd:X}.");
            }
        }
        PublishOwner(hwnd);
        return true;
    }

    // Запись описывает это окно этого процесса (и процесс ещё тот самый).
    public static bool IsOwner(IntPtr hwnd, out StudioHudOwner owner)
    {
        if (!TryReadOwner(out owner))
            return false;
        return owner.Pid == Environment.ProcessId && owner.Hwnd == hwnd.ToInt64();
    }

    // Просит владельца отпустить HUD: синхронно (ждём до 1 с), при занятом
    // окне — сообщением в очередь. Возвращает false, если окна уже нет.
    public static bool RequestRelease(StudioHudOwner owner)
    {
        var hwnd = new IntPtr(owner.Hwnd);
        if (!NativeMethods.IsWindow(hwnd))
            return false;
        var requester = new IntPtr(Environment.ProcessId);
        try
        {
            var sent = NativeMethods.SendMessageTimeoutW(
                hwnd, ReleaseMessage, requester, IntPtr.Zero,
                NativeMethods.SMTO_ABORTIFHUNG, 1000, out _);
            if (sent != IntPtr.Zero)
            {
                StudioLog.Info($"hud channel: release requested from pid={owner.Pid} hwnd=0x{owner.Hwnd:X} (sync).");
                return true;
            }
            // Владелец не ответил: сообщение останется в его очереди и будет
            // обработано, когда он освободится.
            if (NativeMethods.PostMessageW(hwnd, ReleaseMessage, requester, IntPtr.Zero))
            {
                StudioLog.Warn($"hud channel: pid={owner.Pid} did not answer; release message queued.");
                return true;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception)
        {
            StudioLog.Warn("hud channel: release request failed: " + ex.Message);
        }
        return false;
    }

    private static void DeleteRecord()
    {
        using var key = Registry.CurrentUser.OpenSubKey(StudioRegistry.SubKey, writable: true);
        key?.DeleteValue(StudioRegistry.HudOwnerValue, throwOnMissingValue: false);
    }

    private static string? CurrentRaw()
    {
        using var key = Registry.CurrentUser.OpenSubKey(StudioRegistry.SubKey, writable: false);
        return key?.GetValue(StudioRegistry.HudOwnerValue) as string;
    }

    private static bool TryParseOwner(string? raw, out StudioHudOwner owner)
    {
        owner = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        var parts = raw.Split(';');
        if (parts.Length != 3)
            return false;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) ||
            !long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hwnd) ||
            !long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks))
            return false;
        if (pid <= 0 || hwnd == 0)
            return false;
        owner = new StudioHudOwner(pid, hwnd, ticks);
        return true;
    }

    // Живость: процесс тот же (pid + время старта) и окно существует и
    // принадлежит этому процессу.
    private static bool IsLive(StudioHudOwner owner)
    {
        var hwnd = new IntPtr(owner.Hwnd);
        if (!NativeMethods.IsWindow(hwnd))
            return false;
        NativeMethods.GetWindowThreadProcessId(hwnd, out var windowPid);
        if (windowPid != (uint)owner.Pid)
            return false;
        if (owner.Pid == Environment.ProcessId)
            return true;
        Process process;
        try
        {
            process = Process.GetProcessById(owner.Pid);
        }
        catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
        {
            return false;
        }
        using (process)
        {
            try
            {
                return process.StartTime.ToUniversalTime().Ticks == owner.StartTicks;
            }
            catch (Exception ex) when (ex is InvalidOperationException ||
                                       ex is System.ComponentModel.Win32Exception ||
                                       ex is NotSupportedException)
            {
                return false;
            }
        }
    }

    private static long CurrentStartTicks()
    {
        try
        {
            return Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception ex) when (ex is InvalidOperationException ||
                                   ex is System.ComponentModel.Win32Exception ||
                                   ex is NotSupportedException)
        {
            return 0;
        }
    }
}
