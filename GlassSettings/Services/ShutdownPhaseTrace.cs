using System.Diagnostics;

namespace GlassSettings.Services;

/// <summary>Замеры фаз закрытия GlassSettings в Output и постоянный диагностический файл.</summary>
internal static class ShutdownPhaseTrace
{
    private static readonly Stopwatch Watch = new();
    private static long _lastMs;

    public static void Begin()
    {
        Watch.Restart();
        _lastMs = 0;
        Mark("begin");
    }

    public static void Mark(string phase)
    {
        var totalMs = Watch.ElapsedMilliseconds;
        var deltaMs = totalMs - _lastMs;
        _lastMs = totalMs;
        GlassSettingsDiagnosticLog.Write(
            "Shutdown",
            $"+{totalMs}ms (+{deltaMs}ms) {phase}");
    }
}
