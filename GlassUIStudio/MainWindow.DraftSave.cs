// Stage 2: free-analysis drafts (capture → draft/%TEMP% overlay).
// No UI here: workspace lifecycle, window-path computation, snapshot and
// trace-file writers. Failures are logged and never break the visible trace.
using System.Text;
using GlassUIStudio.Services;
using GlassUIStudio.Services.Project;

namespace GlassUIStudio;

public sealed partial class MainWindow
{
    private ProjectWorkspace? _workspace;

    // Context of the last collected (non-custom) trace, for corrected re-save.
    private sealed record DraftTraceContext(string FilePath, TraceDocumentHeader Header);

    // Custom-recording target snapshot: selection may change during recording,
    // so the target is frozen at activation time. WindowId binds the trace to
    // the window map (format v2); WindowDisplay is the frozen display path.
    private sealed record DraftTarget(
        uint Pid,
        string Exe,
        string Arch,
        long Hwnd,
        string Class,
        string WindowId,
        string WindowDisplay);

    private DraftTraceContext? _lastDraftTrace;
    private DraftTarget? _customDraftTarget;

    private static string StudioVersionString()
        => typeof(MainWindow).Assembly.GetName().Version?.ToString() ?? string.Empty;

    // Enables drafts once at startup. A failure only lands in the log —
    // the studio keeps working without drafts.
    private void InitDraftSupport()
    {
        if (!ProjectWorkspace.TryCreate(out var ws, out var error))
        {
            StudioLog.Warn("draft workspace unavailable: " + error);
            return;
        }
        _workspace = ws;
        // Визитка экземпляра пишется сразу: маршрутизация двойного клика
        // (этап 7) ищет открытый проект по session.json, а не по окнам.
        WriteProjectSessionInfo();
    }

    private void ShutdownDraftSupport()
    {
        try
        {
            _workspace?.Dispose();
        }
        catch
        {
            // Nothing to report: the workspace root is best-effort cleanup.
        }
        finally
        {
            _workspace = null;
        }
    }

    // Free-analysis draft only (keyed by exe+arch). Project mode routes
    // through ResolveContentDir (stage 5: project target -> draft\ overlay).
    private string? DraftContentDirFor(string exe, string arch)
    {
        var ws = _workspace;
        if (ws is null)
        {
            return null;
        }
        try
        {
            return ws.FreeDraftDir(exe, arch);
        }
        catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is UnauthorizedAccessException)
        {
            StudioLog.Warn("free draft dir unavailable for " + exe + " (" + arch + "): " + ex.Message);
            return null;
        }
    }

    // Full window-map snapshot for offline display (tree.json, format v2):
    // the live tree resolved against the working map, serialized whole
    // (ids keep trace history across captures; recounting starts from the
    // map, not from scratch). Runs on the UI thread: it walks _treeRoot.
    private TreeSnapshot BuildMapSnapshot(string exe, string arch)
    {
        var snapshot = new TreeSnapshot
        {
            TargetExe = exe,
            TargetArch = arch,
            CapturedUtc = DateTime.UtcNow,
        };
        var map = _draftViewMap;
        if (map is null)
        {
            return snapshot;
        }
        // Id раздаются по всем группам леса: снимок хранит все захваченные окна
        // цели, а не только то, что было последним под курсором.
        if (_windowGroups.Count > 0)
        {
            ResolveForestIds(out _);
        }
        else if (_treeRoot is { } root)
        {
            var live = ToMapWindow(root);
            var idsByNode = new Dictionary<MapWindow, string>();
            map.ResolveIds(live, idsByNode, new List<TreeSnapshotNode>());
            ApplyMapIds(live, root, idsByNode);
        }
        var built = map.ToSnapshot(exe, arch);
        // Припаркованные (-32000) прямоугольники свёрнутых окон в файл не пишем:
        // при чтении они выглядели бы позицией с большими отрицательными значениями.
        var zeroed = 0;
        foreach (var entry in built.Nodes)
        {
            if (!WindowProbe.IsParkedRect(entry.Left, entry.Top))
                continue;
            entry.Left = entry.Top = entry.Right = entry.Bottom = 0;
            zeroed++;
        }
        if (zeroed > 0)
            StudioLog.Warn($"snapshot: {zeroed} parked rect(s) zeroed before writing tree.json.");
        return built;
    }

    // Checked API checkboxes, mirroring SaveApiTreeSelection (mask over the
    // same ProbeApis order; indexes >= 64 do not fit the mask) plus names.
    private (ulong Mask, List<string> Names) CurrentProbeApiSelection()
    {
        ulong mask = 0;
        var names = new List<string>();
        for (var i = 0; i < ProbeApis.Length; i++)
        {
            var node = _apiTreeNodes.FirstOrDefault(n =>
                string.Equals(n.Api, ProbeApis[i].Api, StringComparison.OrdinalIgnoreCase));
            if (node?.IsChecked != true)
            {
                continue;
            }
            if (i < 64)
            {
                mask |= 1UL << i;
            }
            if (node.Api is not null)
            {
                names.Add(node.Api);
            }
        }
        return (mask, names);
    }

    private TraceDocumentHeader BuildTraceHeader(
        string exe, string arch, uint pid, long hwnd, string klass,
        string windowId, string windowDisplay,
        TraceStimulusMode mode, string branch, TraceLogTimeAnchor anchor)
    {
        var (mask, names) = CurrentProbeApiSelection();
        return new TraceDocumentHeader
        {
            CaptureMode = (int)mode,
            CaptureModeName = mode.ToString(),
            CapturedUtc = anchor.UtcNow,
            CaptureTick64 = anchor.TickCount64,
            Branch = branch,
            TargetExe = exe,
            TargetArch = arch,
            TargetPid = (int)pid,
            TargetHwnd = hwnd,
            TargetClass = WindowIdentity.NormalizeClass(klass),
            WindowId = windowId,
            WindowPath = windowDisplay,
            ProbeApisMask = mask,
            ProbeApiNames = names,
            StudioVersion = StudioVersionString(),
            WindowsBuild = Environment.OSVersion.Version.Build,
        };
    }

    // Format v2: flat trace files bound by window-map id.
    private static string DraftTraceFilePath(string contentDir, string windowId, TraceStimulusMode mode)
        => Path.Combine(contentDir, StudioProjectFormat.TraceEntryName(windowId, (int)mode));

    private static bool WriteDraftTraceFile(string filePath, TraceDocumentHeader header, IReadOnlyList<TraceRawEntry> entries)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            // Новый захват снимает надгробие удалённой трассы baseline того же
            // (id, режим): копия черновика побеждает, надгробие больше не нужно.
            var tombstone = filePath + ProjectIndex.TombstoneSuffix;
            if (File.Exists(tombstone))
                File.Delete(tombstone);
            var temp = filePath + ".write." + Environment.ProcessId;
            try
            {
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    if (!TraceDocument.TrySave(stream, header, entries, out var error))
                    {
                        StudioLog.Warn("draft trace save failed: " + error);
                        return false;
                    }
                }
                File.Move(temp, filePath, overwrite: true);
                return true;
            }
            finally
            {
                try
                {
                    if (File.Exists(temp))
                    {
                        File.Delete(temp);
                    }
                }
                catch
                {
                    // Best effort: a stale temp file never blocks the next save.
                }
            }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            StudioLog.Warn("draft trace save failed: " + ex.Message);
            return false;
        }
    }

    private static void WriteDraftSnapshot(string contentDir, TreeSnapshot snapshot)
    {
        try
        {
            var filePath = Path.Combine(contentDir, "tree.json");
            Directory.CreateDirectory(contentDir);
            var temp = filePath + ".write." + Environment.ProcessId;
            try
            {
                // Без BOM: строгие JSON-парсеры отвергают BOM; запись zip
                // этапа 1 тоже идёт без него.
                File.WriteAllText(temp, StudioProjectJson.SerializeTree(snapshot),
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(temp, filePath, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(temp))
                    {
                        File.Delete(temp);
                    }
                }
                catch
                {
                    // Best effort, same as above.
                }
            }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            StudioLog.Warn("draft snapshot save failed: " + ex.Message);
        }
    }

    // Saves a collected (non-custom) trace into the free draft.
    // Runs on the UI thread for path/header/snapshot, writes files on the pool.
    // Empty collections are skipped: a failed run must not wipe a good trace.
    private async Task SaveCollectedTraceAsync(
        WindowElement info, TraceStimulusMode mode, string branch,
        IReadOnlyList<TraceRawEntry> raw, TraceLogTimeAnchor anchor)
    {
        if (raw.Count == 0)
        {
            return;
        }
        // Этап 5: в режиме проекта захваты цели проекта пишутся в оверлей
        // draft\, а не в свободный черновик.
        var contentDir = ResolveContentDir(info.ExeName, info.ProcessArch);
        if (contentDir is null)
        {
            return;
        }
        var windowId = MapIdForTarget(info);
        if (windowId is null)
        {
            StudioLog.Warn("draft save skipped: target is not bound to the window map.");
            return;
        }
        var header = BuildTraceHeader(
            info.ExeName, info.ProcessArch, info.ProcessId, info.Hwnd.ToInt64(),
            info.ClassName, windowId, DisplayPathOrId(windowId), mode, branch, anchor);
        var snapshot = BuildMapSnapshot(info.ExeName, info.ProcessArch);
        var filePath = DraftTraceFilePath(contentDir, windowId, mode);
        _lastDraftTrace = new DraftTraceContext(filePath, header);
        var copy = raw.ToList();
        await Task.Run(() =>
        {
            WriteDraftTraceFile(filePath, header, copy);
            WriteDraftSnapshot(contentDir, snapshot);
        }).ConfigureAwait(true);
        // Этап 3: индекс вида обновляется после записи (черновики малы).
        RefreshDraftViewIndex();
        // Этап 4: бейдж узла и шеврон появляются сразу после сохранения.
        QueueDraftMarksRefresh();
    }

    // Free-analysis bundle for Save-As (stage 6): tree.json + flat
    // traces/patches from the free draft, manifest synthesized from the
    // bound target (no baseline exists in free mode). Stray files that do
    // not parse as valid entries are skipped with a log line; TrySave
    // re-validates the assembled bundle before zipping.
    private static bool TryBuildFreeBundle(
        string contentDir, string exe, string arch, string name,
        out ProjectBundle? bundle, out string error)
    {
        bundle = null;
        error = "";
        try
        {
            var treePath = Path.Combine(contentDir, "tree.json");
            if (!File.Exists(treePath))
            {
                error = "tree.json is missing from the free draft";
                return false;
            }
            if (!StudioProjectJson.TryParseTree(
                    File.ReadAllText(treePath, Encoding.UTF8), out var tree, out error) ||
                tree is null)
                return false;
            var result = new ProjectBundle
            {
                Manifest = new ProjectManifest
                {
                    TargetExe = exe,
                    TargetArch = arch,
                    CreatedUtc = DateTime.UtcNow,
                    StudioVersion = StudioVersionString(),
                    Name = name,
                },
                Tree = tree,
            };
            var tracesDir = Path.Combine(contentDir, "traces");
            if (Directory.Exists(tracesDir))
            {
                foreach (var file in Directory.EnumerateFiles(tracesDir, "*.trace"))
                {
                    var entryName = "traces/" + Path.GetFileName(file);
                    if (!StudioProjectFormat.TryParseTraceEntryName(entryName, out _, out _))
                    {
                        StudioLog.Warn("project save skipped stray trace file: " + file);
                        continue;
                    }
                    result.Traces.Add((entryName, File.ReadAllBytes(file)));
                }
            }
            var patchesDir = Path.Combine(contentDir, "patches");
            if (Directory.Exists(patchesDir))
            {
                foreach (var file in Directory.EnumerateFiles(patchesDir, "*.glasspatch"))
                    result.Patches.Add((Path.GetFileName(file), File.ReadAllBytes(file)));
            }
            bundle = result;
            return true;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    // Re-saves the last collected trace after a corrected probe result
    // arrives for the same run (the corrected handler already filtered
    // stale generations).
    private async Task ResaveCorrectedDraftAsync(IReadOnlyList<TraceRawEntry> raw)
    {
        var context = _lastDraftTrace;
        if (context is null || raw.Count == 0)
        {
            return;
        }
        var copy = raw.ToList();
        await Task.Run(() => WriteDraftTraceFile(context.FilePath, context.Header, copy))
            .ConfigureAwait(true);
    }

    // Saves a custom recording into the free draft at deactivation.
    private async Task SaveCustomTraceAsync(IReadOnlyList<TraceRawEntry> entries, TraceLogTimeAnchor anchor)
    {
        var target = _customDraftTarget;
        if (target is null || entries.Count == 0)
        {
            return;
        }
        // Этап 5: та же маршрутизация в оверлей draft\ для цели проекта.
        var contentDir = ResolveContentDir(target.Exe, target.Arch);
        if (contentDir is null)
        {
            return;
        }
        var header = BuildTraceHeader(
            target.Exe, target.Arch, target.Pid, target.Hwnd,
            target.Class, target.WindowId, target.WindowDisplay,
            TraceStimulusMode.Custom, "probe", anchor);
        var snapshot = BuildMapSnapshot(target.Exe, target.Arch);
        var filePath = DraftTraceFilePath(contentDir, target.WindowId, TraceStimulusMode.Custom);
        var copy = entries.ToList();
        await Task.Run(() =>
        {
            WriteDraftTraceFile(filePath, header, copy);
            WriteDraftSnapshot(contentDir, snapshot);
        }).ConfigureAwait(true);
        RefreshDraftViewIndex();
        // Этап 4: бейдж узла и шеврон появляются сразу после сохранения.
        QueueDraftMarksRefresh();
    }
}
