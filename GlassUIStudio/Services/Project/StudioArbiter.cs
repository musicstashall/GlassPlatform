using System.Diagnostics;

namespace GlassUIStudio.Services.Project;

// Согласование между экземплярами студии: ресурс, которым в системе может
// владеть только один процесс.
//
// Зачем: LL-хуки мыши и клавиатуры ставит каждый процесс сам, и Windows не
// связывает их с «владельцем» — система вызывает все установленные хуки.
// Два экземпляра, включённые одновременно, делят курсор, ESC, клики и
// прицеливание, и ОС этого не предотвращает. Глобальная горячая клавиша уже
// эксклюзивна (RegisterHotKey), а HUD — нет: у каждого экземпляра своя кнопка.
// Поэтому HUD согласуется явно.
//
// Устройство (в пределах сессии пользователя, префикс Local\):
//   Local\GlassPlatform.GlassUIStudio.Hud            — мьютекс-токен владения;
//   Local\GlassPlatform.GlassUIStudio.Hud.StandDown.<pid> — «уступи HUD»;
//   %TEMP%\GlassPlatform\GlassUIStudio\hud-owner.json — карточка владельца
//        (формат session.json: pid, время старта, проект, hwnd).
//
// Мьютекс снимает сама ОС, если процесс умер (abandoned) — токен не залипает.
// Карточка проверяется по pid + времени старта, поэтому мусор от прошлого
// запуска не мешает. Захват атомарен: двух владельцев не бывает.
public static class StudioArbiter
{
    private const string HudTokenName = @"Local\GlassPlatform.GlassUIStudio.Hud";
    private const string HudStandDownPrefix = @"Local\GlassPlatform.GlassUIStudio.Hud.StandDown.";

    // Карточка владельца лежит рядом с рабочими каталогами, но файлом:
    // стартовая чистка перебирает только каталоги и её не трогает.
    public static string HudOwnerCardPath =>
        Path.Combine(ProjectWorkspace.BaseRoot, "hud-owner.json");

    // Пытается стать владельцем HUD. false — токен занят другим экземпляром;
    // вызывающая сторона решает, просить ли уступку.
    public static bool TryAcquireHud(out StudioHudLease? lease)
    {
        lease = null;
        Mutex mutex;
        try
        {
            mutex = new Mutex(initiallyOwned: false, HudTokenName);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
        {
            StudioLog.Warn("hud lease: token unavailable: " + ex.Message);
            return false;
        }

        var owned = false;
        try
        {
            owned = mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            // Владелец умер, держа токен: ОС передала мьютекс нам.
            StudioLog.Warn("hud lease: previous owner abandoned the token; taking it.");
            owned = true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is InvalidOperationException)
        {
            StudioLog.Warn("hud lease: wait failed: " + ex.Message);
        }
        if (!owned)
        {
            mutex.Dispose();
            return false;
        }

        EventWaitHandle standDown;
        try
        {
            // Имя на pid: чужой сигнал уступки не может «догнать» нового
            // владельца, а после смерти процесса событие исчезает само.
            standDown = new EventWaitHandle(
                false, EventResetMode.AutoReset, HudStandDownPrefix + Environment.ProcessId);
            standDown.Reset();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
        {
            StudioLog.Warn("hud lease: stand-down event unavailable: " + ex.Message);
            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Токен снимет ОС при завершении процесса.
            }
            mutex.Dispose();
            return false;
        }

        StudioLog.Info("hud lease: acquired by pid=" + Environment.ProcessId);
        lease = new StudioHudLease(mutex, standDown);
        return true;
    }

    // Просит текущего владельца погасить HUD. false — владельца нет или
    // карточка протухла (тогда вызывающей стороне достаточно повторить захват).
    public static bool AskHudOwnerToStandDown(out StudioSessionInfo? owner)
    {
        if (!TryReadHudOwner(out owner) || owner is null)
            return false;
        try
        {
            using var standDown = new EventWaitHandle(
                false, EventResetMode.AutoReset, HudStandDownPrefix + owner.Pid);
            standDown.Set();
            StudioLog.Info($"hud lease: asked pid={owner.Pid} to stand down.");
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException ||
                                   ex is IOException || ex is NotSupportedException)
        {
            StudioLog.Warn("hud lease: stand-down signal failed: " + ex.Message);
            return false;
        }
    }

    // Карточка владельца переписывается при захвате HUD и при смене проекта:
    // по ней уступивший экземпляр и отказ получают понятное объяснение.
    public static void WriteHudOwnerCard(string projectPath, IntPtr mainWindow)
    {
        try
        {
            var info = new StudioSessionInfo
            {
                Pid = Environment.ProcessId,
                OwnerStartTicks = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks,
                Arch = PatchPaths.Arch,
                StudioVersion = typeof(StudioArbiter).Assembly.GetName().Version?.ToString() ?? "",
                ProjectPath = projectPath,
                MainWindow = mainWindow.ToInt64(),
            };
            Directory.CreateDirectory(ProjectWorkspace.BaseRoot);
            var temp = HudOwnerCardPath + ".write." + Environment.ProcessId;
            File.WriteAllText(temp, StudioProjectJson.SerializeSession(info),
                new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temp, HudOwnerCardPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            StudioLog.Warn("hud lease: owner card write failed: " + ex.Message);
        }
    }

    // Удаляет карточку, только если она наша: иначе уступивший экземпляр стёр
    // бы карточку нового владельца.
    public static void ClearHudOwnerCard()
    {
        try
        {
            var path = HudOwnerCardPath;
            if (!File.Exists(path))
                return;
            // Читаемая карточка другого живого процесса — не наша. Всё
            // остальное (наша карточка, мусор от прошлого запуска, мёртвый
            // владелец) снимаем: карточка пишется temp+move, полуфабрикатов
            // не бывает.
            if (TryReadHudOwner(out var owner, allowSelf: true) && owner is not null &&
                owner.Pid != Environment.ProcessId)
                return;
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            StudioLog.Warn("hud lease: owner card cleanup failed: " + ex.Message);
        }
    }

    // Живой владелец HUD по карточке. Карточка мёртвого/переиспользованного
    // pid игнорируется так же, как визитки в роутере.
    public static bool TryReadHudOwner(out StudioSessionInfo? owner) =>
        TryReadHudOwner(out owner, allowSelf: false);

    private static bool TryReadHudOwner(out StudioSessionInfo? owner, bool allowSelf)
    {
        owner = null;
        try
        {
            var path = HudOwnerCardPath;
            if (!File.Exists(path))
                return false;
            if (!StudioProjectJson.TryParseSession(File.ReadAllText(path), out var info, out _) ||
                info is null)
                return false;
            if (!allowSelf && info.Pid == Environment.ProcessId)
                return false;
            if (!IsLive(info))
                return false;
            owner = info;
            return true;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsLive(StudioSessionInfo info)
    {
        if (info.Pid <= 0)
            return false;
        Process process;
        try
        {
            process = Process.GetProcessById(info.Pid);
        }
        catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
        {
            return false;
        }
        using (process)
        {
            try
            {
                return process.StartTime.ToUniversalTime().Ticks == info.OwnerStartTicks;
            }
            catch (Exception ex) when (ex is InvalidOperationException ||
                                       ex is System.ComponentModel.Win32Exception ||
                                       ex is NotSupportedException)
            {
                return false;
            }
        }
    }
}

// Аренда токена HUD. Освобождать — на том же потоке, который захватил
// (мьютекс потоково-привязан): захват и отпускание идут на UI-потоке студии.
public sealed class StudioHudLease : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _standDown;
    private readonly RegisteredWaitHandle _standDownWait;
    private int _released;

    // Приходит с пула потоков, когда другой экземпляр просит уступить HUD.
    // Подписчик обязан вернуться на UI-поток и там освободить аренду.
    public event Action? Preempted;

    internal StudioHudLease(Mutex mutex, EventWaitHandle standDown)
    {
        _mutex = mutex;
        _standDown = standDown;
        _standDownWait = ThreadPool.RegisterWaitForSingleObject(
            _standDown, (_, _) => Preempted?.Invoke(), null,
            Timeout.Infinite, executeOnlyOnce: false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
            return;
        try
        {
            _standDownWait.Unregister(null);
        }
        catch (Exception ex) when (ex is ObjectDisposedException || ex is InvalidOperationException)
        {
            // Дождались уже после закрытия события — не мешает отпусканию.
        }
        // Карточку снимаем до отпускания токена: новый владелец пишет свою
        // только после того, как получит мьютекс.
        StudioArbiter.ClearHudOwnerCard();
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Отпускание не с того потока (закрытие студии): токен снимет ОС.
        }
        _standDown.Dispose();
        _mutex.Dispose();
        StudioLog.Info("hud lease released pid=" + Environment.ProcessId);
    }
}
