using GlassSettings.Services;

namespace GlassSettings.Core.Platform;

public static partial class GlassPlatformService
{
    /// <summary>Создаёт задачу автозапуска Glass (native arch).</summary>
    public static bool TryInstallGlassAutorunTask() =>
        TryInstallGlassAutorunTask(GlassPlatformNames.NativeArch);

    public static bool TryInstallGlassAutorunTask(GlassPlatformArch arch) =>
        TryInstallGlassAutorunTask(arch, applyPowerIndependence: true);

    /// <param name="applyPowerIndependence">
    /// Только для явного создания задачи пользователем. Пути, которые лишь
    /// пересинхронизируют /TR при старте платформы, флаги задачи не меняют.
    /// </param>
    private static bool TryInstallGlassAutorunTask(GlassPlatformArch arch, bool applyPowerIndependence)
    {
        var dll = ResolveGlassCompatDllPath(arch);
        if (dll is null) return false;

        var rundll = GlassModulePath.GetRundll32Path(arch);
        var taskName = GlassPlatformNames.GlassAutorunTaskNameFor(arch);
        // /TR — один аргумент; ArgumentList не требует экранирования пробелов в Program Files.
        var tr = $"\"{rundll}\" \"{dll}\",Main /start";
        var (code, _) = RunSchtasks(
            "/Create",
            "/TN",
            taskName,
            "/TR",
            tr,
            "/SC",
            "ONLOGON",
            "/RL",
            "HIGHEST",
            "/F");
        if (code != 0 || !GlassAutorunTaskExists(arch))
            return false;

        // schtasks /Create не умеет выставлять флаги питания: задача создаётся с
        // StopIfGoingOnBatteries=true и убивается при переходе на батарею.
        if (applyPowerIndependence)
            _ = TryEnsureAutorunTaskPowerIndependent(arch);
        return true;
    }

    /// <summary>
    /// Снимает зависимость задачи от питания и простоя (батарея, idle, лимит выполнения).
    /// Требует прав администратора.
    /// Автоматически не вызывается: уже существующая задача пользователя не мигрируется,
    /// флаги выставляются только при явном создании задачи из GlassSettings.
    /// </summary>
    public static bool TryEnsureAutorunTaskPowerIndependent(GlassPlatformArch arch)
    {
        if (!GlassAutorunTaskExists(arch))
            return false;
        if (NativeHostInterop.IsAutorunTaskPowerIndependent(arch))
            return true;
        return NativeHostInterop.ApplyAutorunTaskPowerIndependence(arch);
    }

    /// <summary>Остановка платформы и удаление задачи (паритет RemoveGlassAutorunTaskOnWorker).</summary>
    public static bool TryRemoveGlassAutorunTaskWithStop() =>
        TryRemoveGlassAutorunTaskWithStop(GlassPlatformNames.NativeArch);

    public static bool TryRemoveGlassAutorunTaskWithStop(GlassPlatformArch arch)
    {
        NativeHostInterop.SignalPlatformStop(arch);
        NativeHostInterop.WaitForPlatformStopped(arch, DefaultPlatformShutdownWaitMs);
        _ = RunSchtasks("/End", "/TN", GlassPlatformNames.GlassAutorunTaskNameFor(arch));
        return RemoveGlassAutorunTask(arch);
    }

    public static bool TryEnsureAutorunTaskEnabled() =>
        TryEnsureAutorunTaskEnabled(GlassPlatformNames.NativeArch);

    public static bool TryEnsureAutorunTaskEnabled(GlassPlatformArch arch)
    {
        if (!GlassAutorunTaskExists(arch))
            return TryInstallGlassAutorunTask(arch);
        return SetGlassAutorunTaskSchedulerEnabled(arch, true);
    }

    /// <summary>
    /// Перезаписать /TR задачи текущим Resolve (корень GS / InstallPath x86).
    /// Режим запуска (Авто / Вручную / Отключена) сохраняется: schtasks /Create /F создаёт
    /// задачу заново с включённым триггером, поэтому после пересоздания режим возвращается.
    /// </summary>
    public static bool TrySyncAutorunTaskActionPath(GlassPlatformArch arch)
    {
        if (ResolveGlassCompatDllPath(arch) is null)
            return false;

        if (!GlassAutorunTaskExists(arch))
        {
            // Задачи нет — создаём в режиме «Авто».
            return TryInstallGlassAutorunTask(arch, applyPowerIndependence: false);
        }

        var mode = QueryGlassAutorunMode(arch);
        // Старт платформы не должен переписывать флаги уже созданной задачи.
        if (!TryInstallGlassAutorunTask(arch, applyPowerIndependence: false))
            return false;

        if (mode is PlatformStartMode.Auto or PlatformStartMode.Manual or PlatformStartMode.Disabled
            && !SetGlassAutorunMode(arch, mode))
        {
            // Режим вернуть не удалось — не считаем задачу синхронизированной.
            return false;
        }

        return true;
    }

    private static string? ResolveGlassCompatDllPath(GlassPlatformArch arch) =>
        GlassModulePath.Resolve("GlassCompat.dll", arch);
}
