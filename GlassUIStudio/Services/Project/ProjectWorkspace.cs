using System.Diagnostics;
using System.Text;

namespace GlassUIStudio.Services.Project;

// Рабочий каталог студии в %TEMP%:
//   %TEMP%\GlassPlatform\GlassUIStudio\<pid-студии>\
//     session.lock   — эксклюзивно удерживается живым экземпляром
//     session.json   — визитка экземпляра (дабл-клик ищет открытый проект)
//     project\       — распакованный открытый проект (пусто, если проект не открыт)
//     draft\         — черновик рядом с проектом (несохранённые изменения)
//     free\<exe>.<arch>\ — черновики свободного анализа (ключ exe + разрядность)
//
// Уровень <pid-студии> обязателен: экземпляров может быть несколько, и два
// экземпляра с одной целью (exe+arch) иначе делили бы один черновик.
// При закрытии студия молча удаляет свой корень; sweep при старте подчищает
// остатки падений. Чужой живой черновик не трогаем никогда: session.lock.
public sealed class ProjectWorkspace : IDisposable
{
    public string InstanceRoot { get; }
    public string ProjectDir => Path.Combine(InstanceRoot, "project");
    public string DraftDir => Path.Combine(InstanceRoot, "draft");

    private FileStream? _lock;
    private bool _disposed;

    private ProjectWorkspace(string root, FileStream lockStream)
    {
        InstanceRoot = root;
        _lock = lockStream;
    }

    public static string BaseRoot { get; } =
        Path.Combine(Path.GetTempPath(), "GlassPlatform", "GlassUIStudio");

    public static bool TryCreate(out ProjectWorkspace? workspace, out string error)
    {
        workspace = null;
        error = "";
        try
        {
            Directory.CreateDirectory(BaseRoot);
            var sweep = SweepOrphans();
            if (sweep.Removed > 0 || sweep.Failed > 0)
                StudioLog.Info($"workspace sweep: removed={sweep.Removed} kept={sweep.Kept} " +
                               $"failed={sweep.Failed} scanned={sweep.Scanned}");
            var root = Path.Combine(BaseRoot, Environment.ProcessId.ToString());
            if (!TryTakeRoot(root, out var lockStream))
            {
                // Живой чужой владелец при нашем pid невозможен (pid уникален),
                // но запасной суффикс дешевле диагностики гонки.
                root = Path.Combine(BaseRoot, Environment.ProcessId + "_" + Environment.TickCount64);
                if (!TryTakeRoot(root, out lockStream))
                {
                    error = "cannot take workspace lock";
                    return false;
                }
            }
            Directory.CreateDirectory(Path.Combine(root, "project"));
            Directory.CreateDirectory(Path.Combine(root, "draft"));
            workspace = new ProjectWorkspace(root, lockStream!);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    // Черновик свободного анализа: exe + разрядность, чтобы перезапуск цели
    // продолжал тот же черновик.
    public string FreeDraftDir(string exe, string arch)
    {
        if (!arch.Equals("x64", StringComparison.OrdinalIgnoreCase) &&
            !arch.Equals("x86", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentOutOfRangeException(nameof(arch));
        var safeExe = GlassPatchCodec.SanitizeIdPart(exe);
        var dir = Path.Combine(InstanceRoot, "free", safeExe + "." + arch.ToLowerInvariant());
        Directory.CreateDirectory(dir);
        return dir;
    }

    // Визитка для дабл-клика (этап 7): путь открытого проекта и окно.
    // projectPath пуст, если проект не открыт.
    public void WriteSessionInfo(string projectPath, IntPtr mainWindow)
    {
        var info = new StudioSessionInfo
        {
            Pid = Environment.ProcessId,
            OwnerStartTicks = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks,
            Arch = PatchPaths.Arch,
            StudioVersion = StudioVersion(),
            ProjectPath = projectPath,
            MainWindow = mainWindow.ToInt64(),
        };
        var temp = Path.Combine(InstanceRoot, "session.json.write");
        // Без BOM, как остальные JSON проекта (этап 2: BOM ломал строгие парсеры).
        File.WriteAllText(temp, StudioProjectJson.SerializeSession(info),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, SessionPath(InstanceRoot), overwrite: true);
    }

    public static bool TryReadSessionInfo(string instanceRoot, out StudioSessionInfo? info, out string error)
    {
        info = null;
        error = "";
        try
        {
            var text = File.ReadAllText(SessionPath(instanceRoot), Encoding.UTF8);
            return StudioProjectJson.TryParseSession(text, out info, out error) && info is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    // Итог sweep: сколько корней просмотрено, удалено, оставлено живым и не
    // поддалось удалению. Нужен для журнала: без него пропавший черновик
    // выглядит как «студия сама всё стёрла».
    public readonly record struct SweepReport(int Scanned, int Removed, int Kept, int Failed);

    // Удаление остатков упавших экземпляров. Сирота: pid мёртв, либо pid
    // переиспользован ОС (время старта процесса не совпало с записанным).
    // Живой pid не трогаем никогда — даже без lock'а (гонка со стартующим
    // экземпляром, который lock ещё не взял).
    public static SweepReport SweepOrphans()
    {
        string[] dirs;
        try
        {
            if (!Directory.Exists(BaseRoot))
                return new SweepReport(0, 0, 0, 0);
            dirs = Directory.GetDirectories(BaseRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StudioLog.Warn("workspace sweep: cannot list " + BaseRoot + ": " + ex.Message);
            return new SweepReport(0, 0, 0, 0);
        }
        var scanned = 0;
        var removed = 0;
        var kept = 0;
        var failed = 0;
        foreach (var dir in dirs)
        {
            scanned++;
            var name = Path.GetFileName(dir);
            try
            {
                var pidText = name.Contains('_') ? name[..name.IndexOf('_')] : name;
                if (!int.TryParse(pidText, out var pid) || pid <= 0)
                {
                    // Не наш формат каталога: чужое не удаляем, но и не считаем
                    // живым — просто оставляем и говорим об этом в журнале.
                    kept++;
                    StudioLog.Warn("workspace sweep: skipped foreign directory " + name);
                    continue;
                }
                if (IsLiveOwner(pid, dir))
                {
                    kept++;
                    continue;
                }
                if (TryDeleteTree(dir))
                {
                    removed++;
                    StudioLog.Info($"workspace sweep: removed orphan pid={pid} dir={name}");
                }
                else
                {
                    failed++;
                    StudioLog.Warn($"workspace sweep: could not remove orphan pid={pid} dir={name}");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // best effort: один битый каталог не останавливает sweep
                failed++;
                StudioLog.Warn($"workspace sweep: {name}: {ex.Message}");
            }
        }
        return new SweepReport(scanned, removed, kept, failed);
    }

    public static bool TryDeleteTree(string path)
    {
        try
        {
            if (!Directory.Exists(path))
                return true;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                    File.Delete(file);
                }
                catch
                {
                    return false;
                }
            }
            Directory.Delete(path, recursive: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            _lock?.Dispose();
            _lock = null;
            // Свои черновики при закрытии удаляем молча — сохранение только
            // по явной кнопке «Сохранить».
            TryDeleteTree(InstanceRoot);
        }
        catch
        {
            // best effort
        }
    }

    private static string SessionPath(string root) => Path.Combine(root, "session.json");

    private static bool TryTakeRoot(string root, out FileStream? lockStream)
    {
        lockStream = null;
        try
        {
            Directory.CreateDirectory(root);
            var lockPath = Path.Combine(root, "session.lock");
            lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var ticks = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks.ToString();
            var bytes = Encoding.ASCII.GetBytes(ticks);
            lockStream.SetLength(0);
            lockStream.Write(bytes, 0, bytes.Length);
            lockStream.Flush();
            return true;
        }
        catch
        {
            lockStream?.Dispose();
            lockStream = null;
            return false;
        }
    }

    private static bool IsLiveOwner(int pid, string dir)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(pid);
        }
        catch
        {
            return false;
        }
        using (process)
        {
            // Lock занят — владелец жив (или это мы сами).
            if (!TryReadLockTicks(dir, out var lockTicks))
                return true;
            try
            {
                // Lock свободен, но pid жив: сверяем время старта против
                // переиспользования pid операционной системой.
                return process.StartTime.ToUniversalTime().Ticks.ToString() == lockTicks;
            }
            catch
            {
                return false;
            }
        }
    }

    private static bool TryReadLockTicks(string dir, out string ticks)
    {
        ticks = "";
        try
        {
            using var stream = new FileStream(Path.Combine(dir, "session.lock"),
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.ASCII);
            ticks = reader.ReadToEnd().Trim();
            return ticks.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static string StudioVersion() =>
        typeof(ProjectWorkspace).Assembly.GetName().Version?.ToString() ?? "";
}
