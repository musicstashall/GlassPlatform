using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32;

namespace GlassUIStudio.Services.Project;

// Канал взаимодействия экземпляров студии по поводу HUD.
//
// Правило: HUD у пользователя один, и владеет им тот, кто включил последним.
// Важна не запись, а хуки: держатель навешивает WH_MOUSE_LL и WH_KEYBOARD_LL,
// и Windows зовёт хуки всех процессов — пока прежний держатель их не снял, две
// студии делят курсор, ESC и прицел. Поэтому владение переходит только после
// того, как прежний держатель подтвердил, что отпустил захват.
//
// Обмен — через окно владельца, без файлов и без опроса:
//   1. новый владелец читает запись (pid;hwnd;время старта процесса) из реестра
//      студии — это адрес, куда отправить сообщение;
//   2. проверяет, живы ли pid и окно (окно должно принадлежать тому же pid);
//   3. отправляет в это окно зарегистрированное сообщение «отпусти HUD»
//      синхронным SendMessage и ждёт возврата: к этому моменту держатель уже
//      отменил сессию захвата (снял хуки), погасил HUD, стёр запись и ответил,
//      что хуков больше нет. Никаких таймаутов и очередей — синхронный вызов и
//      есть полная синхронизация экземпляров;
//   4. только после ответа записывает себя владельцем и включает HUD.
// Не подтвердил (overlay-поток держателя не смог снять захват, окно чужого
// уровня целостности) — владение НЕ переходит: HUD остаётся выключенным, запись
// остаётся за держателем.
// Запись, у которой уже нет ни процесса, ни окна, не считается владельцем:
// хуков за ней тоже нет, поэтому любой экземпляр вправе стереть её и записать
// себя — падение студии ничего не блокирует.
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

    // Чем закончилась просьба освободить захват.
    public enum HudReleaseOutcome
    {
        // Никого не просили: владельца не было или его окно уже умерло.
        NoOwner,
        // Держатель ответил, что хуки сняты, — владение можно забирать.
        Released,
        // Держатель ответил, что снять захват не удалось: хуки ещё его.
        Failed,
    }

    // Итог захвата: acquired — HUD можно включать; heldByPid — кто держит хуки.
    public readonly record struct HudClaim(
        bool Acquired, int HeldByPid, HudReleaseOutcome Release, bool RecordFailed);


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

    // Захват HUD: спросить живого владельца, дождаться, пока он снимет хуки,
    // и только тогда записать себя. Хуки важнее записи: без подтверждения
    // владение не переходит, иначе на экране окажутся два захвата.
    public static HudClaim Claim(IntPtr hwnd)
    {
        var mine = hwnd.ToInt64();
        var released = HudReleaseOutcome.NoOwner;
        var heldBy = 0;
        if (TryParseOwner(CurrentRaw(), out var owner))
        {
            if (owner.Pid == Environment.ProcessId && owner.Hwnd == mine)
            {
                // Мы и так владелец: ничего не спрашиваем и не перезаписываем.
                // HeldByPid здесь 0: захвата не было, и строка состояния не
                // должна сообщать «забран у другой студии» про самих себя.
                return new HudClaim(true, 0, HudReleaseOutcome.NoOwner, false);
            }
            if (IsLive(owner))
            {
                heldBy = owner.Pid;
                released = RequestRelease(owner);
                if (released == HudReleaseOutcome.NoOwner)
                {
                    // Окно умерло между проверкой и отправкой: хуков тоже нет.
                    DeleteRecord();
                    StudioLog.Info($"hud channel: pid={owner.Pid} went away; record replaced.");
                }
                else if (released != HudReleaseOutcome.Released)
                {
                    // Держатель не снял хуки: свой HUD не включаем и чужую
                    // запись не трогаем.
                    StudioLog.Warn($"hud channel: pid={owner.Pid} did not release its hooks ({released}); HUD stays off here.");
                    return new HudClaim(false, heldBy, released, false);
                }
            }
            else
            {
                // Ни процесса, ни окна — значит, и хуков нет: запись мёртвая, её
                // вправе стереть любой экземпляр и сразу записать на себя.
                DeleteRecord();
                StudioLog.Info($"hud channel: stale owner record replaced pid={owner.Pid} hwnd=0x{owner.Hwnd:X}.");
            }
        }
        if (!PublishOwner(hwnd))
        {
            // Без записи мы были бы держателем, о котором никто не знает.
            StudioLog.Warn("hud channel: owner record was not saved; HUD stays off here.");
            return new HudClaim(false, 0, released, true);
        }
        return new HudClaim(true, heldBy, released, false);
    }

    // Запись владельца: перезаписывается целиком, побеждает последний.
    public static bool PublishOwner(IntPtr hwnd)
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
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                                   ex is IOException)
        {
            StudioLog.Warn("hud channel: owner record write failed: " + ex.Message);
            return false;
        }
    }

    // Запись описывает это окно этого процесса (и процесс ещё тот самый).
    public static bool IsOwner(IntPtr hwnd, out StudioHudOwner owner)
    {
        if (!TryReadOwner(out owner))
            return false;
        return owner.Pid == Environment.ProcessId && owner.Hwnd == hwnd.ToInt64();
    }

    // Просит владельца отпустить захват. SendMessage синхронный: возврат
    // означает, что обработчик держателя отработал целиком — он уже отменил
    // сессию захвата и снял хуки (или ответил, что не смог).
    public static HudReleaseOutcome RequestRelease(StudioHudOwner owner)
    {
        var hwnd = new IntPtr(owner.Hwnd);
        if (!NativeMethods.IsWindow(hwnd))
            return HudReleaseOutcome.NoOwner;
        var requester = new IntPtr(Environment.ProcessId);
        var reply = NativeMethods.SendMessageW(hwnd, ReleaseMessage, requester, IntPtr.Zero);
        if (reply != IntPtr.Zero)
        {
            StudioLog.Info($"hud channel: pid={owner.Pid} released its hooks.");
            return HudReleaseOutcome.Released;
        }
        StudioLog.Warn($"hud channel: pid={owner.Pid} could not release its hooks; HUD stays off here.");
        return HudReleaseOutcome.Failed;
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
