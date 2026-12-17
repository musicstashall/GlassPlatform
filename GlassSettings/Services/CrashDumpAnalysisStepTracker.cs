namespace GlassSettings.Services;

internal enum CrashDumpAnalysisStepState
{
    Pending,
    Active,
    Completed,
    Skipped,
}

internal readonly record struct CrashDumpAnalysisStep(
    CrashDumpAnalysisStage Stage,
    CrashDumpAnalysisStepState State,
    string? SkipReason = null);

/// <summary>Monotonic checklist state; an explicitly skipped stage never becomes completed.</summary>
internal sealed class CrashDumpAnalysisStepTracker
{
    public const int Count = 8;

    private readonly CrashDumpAnalysisStep[] _steps = new CrashDumpAnalysisStep[Count];

    public CrashDumpAnalysisStepTracker() => Reset();

    public CrashDumpAnalysisStage? CurrentStage { get; private set; }

    public CrashDumpAnalysisStep Get(CrashDumpAnalysisStage stage) => _steps[(int)stage];

    public void Reset()
    {
        CurrentStage = null;
        for (var index = 0; index < Count; index++)
            _steps[index] = new CrashDumpAnalysisStep((CrashDumpAnalysisStage)index, CrashDumpAnalysisStepState.Pending);
    }

    public bool Update(CrashDumpAnalysisProgress progress)
    {
        var stage = progress.Stage;
        if (stage < CrashDumpAnalysisStage.Worker || stage > CrashDumpAnalysisStage.Complete
            || CurrentStage.HasValue && stage < CurrentStage.Value)
            return false;

        var changed = CurrentStage != stage;
        if (changed)
        {
            for (var index = 0; index < (int)stage; index++)
            {
                if (_steps[index].State is CrashDumpAnalysisStepState.Pending or CrashDumpAnalysisStepState.Active)
                {
                    _steps[index] = _steps[index] with { State = CrashDumpAnalysisStepState.Completed };
                    changed = true;
                }
            }
        }

        CurrentStage = stage;
        var current = _steps[(int)stage];
        var skipReason = GetSkipReason(stage, progress.Detail);
        if (stage == CrashDumpAnalysisStage.Complete)
            current = current with { State = CrashDumpAnalysisStepState.Completed, SkipReason = null };
        else if (skipReason is not null)
            current = current with { State = CrashDumpAnalysisStepState.Skipped, SkipReason = skipReason };
        else if (current.State != CrashDumpAnalysisStepState.Skipped || !string.IsNullOrWhiteSpace(progress.Detail))
            current = current with { State = CrashDumpAnalysisStepState.Active, SkipReason = null };

        if (_steps[(int)stage] == current)
            return changed;

        _steps[(int)stage] = current;
        return true;
    }

    public static string? GetSkipReason(CrashDumpAnalysisStage stage, string? detail) => (stage, detail) switch
    {
        (CrashDumpAnalysisStage.WinDbg, "CrashReportDialog_DetailWinDbgDisabled" or "CrashReportDialog_DetailWinDbgMissing") => detail,
        (CrashDumpAnalysisStage.Native, "CrashReportDialog_DetailNativeSkip") => detail,
        (CrashDumpAnalysisStage.Managed, "CrashReportDialog_DetailManagedDisabled") => detail,
        _ => null,
    };
}
