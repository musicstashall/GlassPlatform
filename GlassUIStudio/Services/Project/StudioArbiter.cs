using System.Diagnostics;

namespace GlassUIStudio.Services.Project;

// Согласование HUD между экземплярами студии: владелец всегда один — тот, кто
// включил HUD последним.
//
// Зачем это нужно: LL-хуки мыши и клавиатуры ставит каждый процесс сам, а
// Windows вызывает все установленные хуки — «чей хук» ОС не различает. Два
// включённых HUD означают два прицеливания с общим курсором, ESC и кликами.
//
// Правило простое и без очередей: включил — занял; включает другой — у
// предыдущего HUD гаснет сам; третий включил — гаснет у второго.
//
// Устройство: единственный файл-карточка владельца (формат session.json: pid,
// время старта процесса, открытый проект, hwnd) рядом с рабочими каталогами.
// Карточка пишется целиком через temp+move, поэтому «кто записал последним, тот
// и владелец». Каждый экземпляр с включённым HUD периодически сверяет карточку
// с собой и гаснет, если владельцем стал другой. Карточка мёртвого процесса
// владельцем не считается (сверка pid + времени старта), поэтому после падения
// студии ничего не залипает.
public static class StudioArbiter
{
    // В пределах сессии пользователя: владелец один у пользователя, а не у
    // системы целиком.
    private const string OwnerCardName = "hud-owner.json";

    public static string HudOwnerCardPath =>
        Path.Combine(ProjectWorkspace.BaseRoot, OwnerCardName);

    // «Занял HUD»: перезаписываем карточку собой. Прежний владелец увидит это
    // на своей следующей проверке и погасит HUD.
    public static void PublishHudOwner(string projectPath, IntPtr mainWindow)
    {
        try
        {
            var info = new StudioSessionInfo
            {
                Pid = Environment.ProcessId,
                OwnerStartTicks = CurrentStartTicks(),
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
            StudioLog.Warn("hud owner card write failed: " + ex.Message);
        }
    }

    // «Отпустил HUD»: снимаем только свою карточку, чужую не трогаем.
    public static void ReleaseHudOwner()
    {
        try
        {
            var path = HudOwnerCardPath;
            if (!File.Exists(path))
                return;
            if (TryReadHudOwner(out var owner) && owner is not null &&
                owner.Pid != Environment.ProcessId)
                return;
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            StudioLog.Warn("hud owner card cleanup failed: " + ex.Message);
        }
    }

    // Живой владелец HUD. Мёртвый или переиспользованный pid владельцем не
    // считается — карточку такого процесса можно спокойно перезаписать.
    public static bool TryReadHudOwner(out StudioSessionInfo? owner)
    {
        owner = null;
        try
        {
            var path = HudOwnerCardPath;
            if (!File.Exists(path))
                return false;
            if (!StudioProjectJson.TryParseSession(File.ReadAllText(path), out var info, out _) ||
                info is null || !IsLive(info))
                return false;
            owner = info;
            return true;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool IsCurrentHudOwner(out StudioSessionInfo? owner) =>
        TryReadHudOwner(out owner) && owner is not null && owner.Pid == Environment.ProcessId;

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
            // Время старта недоступно — карточка останется невалидной для
            // чужих проверок, но своё владение продолжит работать.
            return 0;
        }
    }

    private static bool IsLive(StudioSessionInfo info)
    {
        if (info.Pid <= 0 || info.OwnerStartTicks == 0)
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
