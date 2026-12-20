namespace GlassPatchStudio.Core;

using System.Diagnostics;

/// <summary>
/// Сеанс <c>--analyze &lt;pid|path&gt;</c>: цель Probe-HUD, заданная командной строкой.
/// Второй экземпляр с теми же аргументами их теряет (упрощённая одиночность Phase 0) —
/// активируется уже открытое окно.
/// </summary>
public static class AnalyzeSession
{
    /// <summary>PID цели или null, если --analyze не задан.</summary>
    public static int? TargetPid { get; private set; }

    /// <summary>Подпись цели для UI («explorer.exe (PID 1234)»).</summary>
    public static string? TargetDisplay { get; private set; }

    public static bool IsActive => TargetPid is > 0;

    public static void Parse(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (!args[i].Equals("--analyze", StringComparison.OrdinalIgnoreCase) &&
                !args[i].Equals("-analyze", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var arg = args[i + 1].Trim('"');
            if (int.TryParse(arg, out var pid))
            {
                TargetPid = pid;
                TargetDisplay = $"PID {pid}";
                return;
            }

            // Путь к образу → живой процесс по имени без расширения.
            var exeName = Path.GetFileNameWithoutExtension(arg);
            if (string.IsNullOrEmpty(exeName))
                return;
            try
            {
                var procs = Process.GetProcessesByName(exeName);
                if (procs.Length > 0)
                {
                    TargetPid = procs[0].Id;
                    TargetDisplay = $"{exeName}.exe (PID {procs[0].Id})";
                    return;
                }
            }
            catch
            {
                // недоступный процесс — показываем как есть
            }

            TargetDisplay = $"{arg} (процесс не найден)";
            return;
        }
    }
}
