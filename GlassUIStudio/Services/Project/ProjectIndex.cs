using System.Text;

namespace GlassUIStudio.Services.Project;

// Индекс содержимого одного рабочего каталога (project\, draft\ или
// free\<exe>.<arch>\): какие трассы лежат у каких узлов карты. Тела трасс не
// читаются — только имена файлов; количество записей берётся из заголовка
// дешёвым TryReadHeader на этапе показа (дерево/флайаут узла).
//
// Формат v2: привязка — по Id карты окон (traces/<id>.<mode>.trace плоско),
// не по путям-папкам. Ключи Id — Ordinal (регистр значим).
//
// Режим проекта: индекс-оверлей поверх двух каталогов — распакованного
// baseline (project\) и черновика (draft\). Traces хранит слияние с победой
// черновика; BaselineTraces — только baseline, для точек «несохранено»
// (черновик новее baseline или отсутствует в нём). Map — слияние карт
// (WindowMap.Merge): рабочая карта вида, в которую ResolveIds вписывает
// новые окна при захвате.
public sealed class ProjectIndex
{
    // Id узла -> (режим -> полный путь файла .trace).
    public Dictionary<string, Dictionary<int, string>> Traces { get; } =
        new(StringComparer.Ordinal);

    // Та же раскладка, но только файлы baseline. Пуст для индекса одного
    // каталога (свободный анализ): там черновик и есть истина, точек нет.
    public Dictionary<string, Dictionary<int, string>> BaselineTraces { get; } =
        new(StringComparer.Ordinal);

    public List<TreeSnapshotNode> Nodes { get; } = [];

    // Рабочая карта вида (слияние baseline+draft для оверлея).
    public WindowMap Map { get; private set; } = new();

    public List<string> PatchFiles { get; } = [];

    public bool HasTreeSnapshot { get; private set; }

    // Надгробие удалённой трассы baseline: пустой файл рядом с местом, где в
    // черновике лежала бы её копия, — traces/<id>.<mode>.trace.deleted.
    // Оверлей скрывает такую трассу baseline, сборка проекта при «Сохранить»
    // её не берёт, а после пересборки рабочей копии черновик пуст — надгробий
    // не остаётся. Новый захват того же (id, режим) надгробие снимает.
    public const string TombstoneSuffix = ".deleted";

    public static string TombstonePath(string draftDir, string windowId, int captureMode) =>
        Path.Combine(draftDir, StudioProjectFormat.TraceEntryName(windowId, captureMode) + TombstoneSuffix);

    // (Id, режим), скрытые надгробием в оверлее: трасса есть в baseline,
    // копии в черновике нет, надгробие есть.
    public bool IsDeletedTrace(string windowId, int captureMode) =>
        _deletedModes.Contains(new DraftModeKey(windowId, captureMode));

    // Можно ли удалить трассу из вида проекта: копия черновика — удалением
    // файла, трасса baseline — надгробием. Для индекса одного каталога
    // (свободный анализ) — любая трасса, она и есть черновик.
    public bool CanDeleteTrace(string windowId, int captureMode) =>
        IsDraftTrace(windowId, captureMode) ||
        (BaselineTraces.TryGetValue(windowId, out var modes) && modes.ContainsKey(captureMode)) ||
        (BaselineTraces.Count == 0 && TryGetTraceFile(windowId, captureMode, out _));

    public IReadOnlySet<int> GetModes(string windowId) =>
        Traces.TryGetValue(windowId, out var modes)
            ? modes.Keys.ToHashSet()
            : new HashSet<int>();

    public bool TryGetTraceFile(string windowId, int captureMode, out string filePath)
    {
        filePath = "";
        return Traces.TryGetValue(windowId, out var modes) &&
               modes.TryGetValue(captureMode, out filePath!);
    }

    public bool TryGetBaselineTraceFile(string windowId, int captureMode, out string filePath)
    {
        filePath = "";
        return BaselineTraces.TryGetValue(windowId, out var modes) &&
               modes.TryGetValue(captureMode, out filePath!);
    }

    // (Id, режим) из черновика оверлея. Для индекса одного каталога —
    // всегда false: точек «несохранено» в свободном анализе нет.
    public bool IsDraftTrace(string windowId, int captureMode) =>
        _draftModes.Contains(new DraftModeKey(windowId, captureMode));

    // Несохранённая трасса: файл есть в черновике, а в baseline его нет
    // либо заголовки различаются (CapturedUtc + Tick + Entries: любой
    // повторный захват считается изменением). Чтение только заголовков.
    public bool IsUnsavedTrace(string windowId, int captureMode)
    {
        if (!IsDraftTrace(windowId, captureMode))
            return false;
        if (!TryGetTraceFile(windowId, captureMode, out var draftFile) ||
            !TryGetBaselineTraceFile(windowId, captureMode, out var baselineFile))
            return true;
        return TraceHeadersDiffer(draftFile, baselineFile);
    }

    // Есть ли в черновике хоть одна трасса, отличающаяся от baseline (новая
    // или перезаписанная): проект изменён относительно файла. Удалённая копия
    // черновика сюда не попадает — после удаления виден baseline, расхождения нет.
    public bool HasUnsavedTraces()
    {
        if (_deletedModes.Count > 0)
            return true;
        foreach (var key in _draftModes)
        {
            if (IsUnsavedTrace(key.Id, key.Mode))
                return true;
        }
        return false;
    }

    private static bool TraceHeadersDiffer(string draftFile, string baselineFile)
    {
        try
        {
            using var draftStream = new FileStream(
                draftFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var baselineStream = new FileStream(
                baselineFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!TraceDocument.TryReadHeader(draftStream, out var draftHeader, out _) ||
                draftHeader is null ||
                !TraceDocument.TryReadHeader(baselineStream, out var baselineHeader, out _) ||
                baselineHeader is null)
                return true;
            return draftHeader.CapturedUtc != baselineHeader.CapturedUtc ||
                   draftHeader.CaptureTick64 != baselineHeader.CaptureTick64 ||
                   draftHeader.EntryCount != baselineHeader.EntryCount;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            return true;
        }
    }

    // Слияние baseline + draft: режимы черновика побеждают; происхождение
    // запоминается для точек. Карта — WindowMap.Merge (записи черновика
    // побеждают по Id); Nodes — записи merged-карты.
    public static bool TryBuildOverlay(
        string baselineDir, string draftDir, out ProjectIndex? index, out string error)
    {
        index = null;
        error = "";
        if (!TryBuild(baselineDir, out var baseline, out error) || baseline is null)
            return false;
        if (!TryBuild(draftDir, out var draft, out error) || draft is null)
            return false;
        var result = new ProjectIndex();
        foreach (var (id, modes) in baseline.Traces)
        {
            result.BaselineTraces[id] = new Dictionary<int, string>(modes);
            var visible = new Dictionary<int, string>();
            foreach (var (mode, file) in modes)
            {
                var key = new DraftModeKey(id, mode);
                // Надгробие без копии в черновике скрывает трассу baseline;
                // при копии в черновике оно устарело и не учитывается.
                if (draft._tombstones.Contains(key) &&
                    !(draft.Traces.TryGetValue(id, out var draftModes) && draftModes.ContainsKey(mode)))
                {
                    result._deletedModes.Add(key);
                    continue;
                }
                visible[mode] = file;
            }
            if (visible.Count > 0)
                result.Traces[id] = visible;
        }
        foreach (var (id, modes) in draft.Traces)
        {
            if (!result.Traces.TryGetValue(id, out var merged))
            {
                merged = new Dictionary<int, string>();
                result.Traces[id] = merged;
            }
            foreach (var (mode, file) in modes)
            {
                merged[mode] = file;
                result._draftModes.Add(new DraftModeKey(id, mode));
            }
        }
        result.Map = WindowMap.Merge(
            WindowMap.FromNodes(baseline.Nodes), WindowMap.FromNodes(draft.Nodes));
        result.Nodes.AddRange(result.Map.Entries);
        result.HasTreeSnapshot =
            result.Map.Entries.Count > 0 &&
            (baseline.HasTreeSnapshot || draft.HasTreeSnapshot);
        result.PatchFiles.AddRange(baseline.PatchFiles);
        result.PatchFiles.AddRange(draft.PatchFiles);
        index = result;
        return true;
    }

    private readonly HashSet<DraftModeKey> _draftModes = new(DraftModeKey.Comparer);

    // Надгробия этого каталога (TryBuild) и скрытые ими трассы baseline (оверлей).
    private readonly HashSet<DraftModeKey> _tombstones = new(DraftModeKey.Comparer);
    private readonly HashSet<DraftModeKey> _deletedModes = new(DraftModeKey.Comparer);

    private readonly record struct DraftModeKey(string Id, int Mode)
    {
        public static IEqualityComparer<DraftModeKey> Comparer { get; } = new RelayComparer();

        private sealed class RelayComparer : IEqualityComparer<DraftModeKey>
        {
            public bool Equals(DraftModeKey x, DraftModeKey y) =>
                x.Mode == y.Mode &&
                string.Equals(x.Id, y.Id, StringComparison.Ordinal);

            public int GetHashCode(DraftModeKey obj) =>
                HashCode.Combine(
                    StringComparer.Ordinal.GetHashCode(obj.Id), obj.Mode);
        }
    }

    public static bool TryBuild(string contentRoot, out ProjectIndex? index, out string error)
    {
        index = null;
        error = "";
        var result = new ProjectIndex();
        try
        {
            if (!Directory.Exists(contentRoot))
            {
                index = result;
                return true;
            }
            var treePath = Path.Combine(contentRoot, "tree.json");
            if (File.Exists(treePath))
            {
                var text = File.ReadAllText(treePath, Encoding.UTF8);
                if (!StudioProjectJson.TryParseTree(text, out var tree, out error) || tree is null)
                    return false;
                result.Nodes.AddRange(tree.Nodes);
                result.HasTreeSnapshot = true;
            }
            // Формат v2: traces/ плоский, один уровень, <id>.<mode>.trace.
            var tracesDir = Path.Combine(contentRoot, "traces");
            if (Directory.Exists(tracesDir))
            {
                foreach (var file in Directory.EnumerateFiles(tracesDir, "*.trace", SearchOption.TopDirectoryOnly))
                {
                    if (!StudioProjectFormat.TryParseTraceEntryName(
                            "traces/" + Path.GetFileName(file), out var windowId, out var mode))
                        continue;
                    if (!result.Traces.TryGetValue(windowId, out var modes))
                    {
                        modes = new Dictionary<int, string>();
                        result.Traces[windowId] = modes;
                    }
                    modes[mode] = file;
                }
                foreach (var file in Directory.EnumerateFiles(tracesDir, "*.trace" + TombstoneSuffix, SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileName(file);
                    if (StudioProjectFormat.TryParseTraceEntryName(
                            "traces/" + name[..^TombstoneSuffix.Length], out var windowId, out var mode))
                        result._tombstones.Add(new DraftModeKey(windowId, mode));
                }
            }
            result.Map = WindowMap.FromNodes(result.Nodes);
            var patchesDir = Path.Combine(contentRoot, "patches");
            if (Directory.Exists(patchesDir))
            {
                foreach (var file in Directory.EnumerateFiles(patchesDir, "*.glasspatch"))
                    result.PatchFiles.Add(file);
            }
            index = result;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }
}
