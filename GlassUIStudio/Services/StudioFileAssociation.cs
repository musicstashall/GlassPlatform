using Microsoft.Win32;

namespace GlassUIStudio.Services;

// Ассоциация .glassproj с этой студией — только для текущего пользователя
// (HKCU\Software\Classes), без прав администратора и без установщика: студия
// ещё не готова к установке, а выбор пользователя обратим переключателем в
// настройках.
//
// ProgID студии: GlassPlatform.StudioProject
//   (по умолчанию)        — понятное имя проекта
//   DefaultIcon           — Assets\glassproj.ico, если он есть в сборке, иначе exe
//   shell\open\command    — "<путь к студии>" "%1"
// .glassproj (по умолчанию) — GlassPlatform.StudioProject
//
// Чужую привязку не трогаем: снимаем только свой ProgID и только если команда
// ведёт в эту копию студии.
public static class StudioFileAssociation
{
    public const string Extension = ".glassproj";
    public const string ProgId = "GlassPlatform.StudioProject";
    private const string ClassesRoot = @"Software\Classes";

    public static bool IsRegistered()
    {
        try
        {
            var exe = ExecutablePath();
            if (exe.Length == 0)
                return false;
            using var classes = Registry.CurrentUser.OpenSubKey(ClassesRoot, writable: false);
            if (classes is null)
                return false;
            using var ext = classes.OpenSubKey(Extension, writable: false);
            if (!string.Equals(ext?.GetValue(null) as string, ProgId, StringComparison.OrdinalIgnoreCase))
                return false;
            using var command = classes.OpenSubKey(ProgId + @"\shell\open\command", writable: false);
            return string.Equals(
                command?.GetValue(null) as string, CommandFor(exe), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                                   ex is IOException)
        {
            StudioLog.Warn("file association check failed: " + ex.Message);
            return false;
        }
    }

    public static bool Register(out string error)
    {
        error = "";
        var exe = ExecutablePath();
        if (exe.Length == 0)
        {
            error = "studio executable is unknown";
            return false;
        }
        try
        {
            using var classes = Registry.CurrentUser.CreateSubKey(ClassesRoot, writable: true);
            if (classes is null)
            {
                error = @"HKCU\Software\Classes is unavailable";
                return false;
            }
            using (var progId = classes.CreateSubKey(ProgId, writable: true))
            {
                if (progId is null)
                {
                    error = @"could not create the ProgID key";
                    return false;
                }
                progId.SetValue(null, StudioResources.Get("Association_FriendlyName"), RegistryValueKind.String);
                using var icon = progId.CreateSubKey("DefaultIcon", writable: true);
                icon?.SetValue(null, IconSource(exe) + ",0", RegistryValueKind.String);
                using var command = progId.CreateSubKey(@"shell\open\command", writable: true);
                command?.SetValue(null, CommandFor(exe), RegistryValueKind.String);
            }
            using (var ext = classes.CreateSubKey(Extension, writable: true))
                ext?.SetValue(null, ProgId, RegistryValueKind.String);
            NotifyShell();
            StudioLog.Info($"file association registered: {Extension} -> {ProgId} ({exe})");
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                                   ex is IOException)
        {
            error = ex.Message;
            StudioLog.Warn("file association register failed: " + ex.Message);
            return false;
        }
    }

    public static void Unregister()
    {
        try
        {
            using var classes = Registry.CurrentUser.OpenSubKey(ClassesRoot, writable: true);
            if (classes is null)
                return;
            var exe = ExecutablePath();
            using (var command = classes.OpenSubKey(ProgId + @"\shell\open\command", writable: false))
            {
                var ours = string.Equals(
                    command?.GetValue(null) as string, CommandFor(exe), StringComparison.OrdinalIgnoreCase);
                if (!ours)
                {
                    // ProgID принадлежит другой копии студии — не снимаем её.
                    StudioLog.Warn("file association: the ProgID is not ours; nothing removed.");
                    return;
                }
            }
            using (var ext = classes.OpenSubKey(Extension, writable: true))
            {
                if (string.Equals(ext?.GetValue(null) as string, ProgId, StringComparison.OrdinalIgnoreCase))
                    ext!.DeleteValue("", throwOnMissingValue: false);
            }
            classes.DeleteSubKeyTree(ProgId, throwOnMissingSubKey: false);
            NotifyShell();
            StudioLog.Info($"file association removed for {Extension}.");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                                   ex is IOException)
        {
            StudioLog.Warn("file association unregister failed: " + ex.Message);
        }
    }

    private static string CommandFor(string exe) => $"\"{exe}\" \"%1\"";

    private static string ExecutablePath() => Environment.ProcessPath ?? "";

    // Иконка проекта появится на этапе иконок; до тех пор — иконка студии.
    private static string IconSource(string exe)
    {
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "glassproj.ico");
        return File.Exists(icon) ? icon : exe;
    }

    private static void NotifyShell()
    {
        NativeMethods.SHChangeNotify(
            NativeMethods.SHCNE_ASSOCCHANGED,
            NativeMethods.SHCNF_IDLIST | NativeMethods.SHCNF_FLUSH,
            IntPtr.Zero, IntPtr.Zero);
    }
}
