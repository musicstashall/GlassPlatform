using System.Text;
using GlassUIStudio.Services;

namespace GlassUIStudio.Services.Project;

// Распакованная рабочая копия проекта: baseline project\ + оверлей draft\.
// Чистая файловая логика без UI: распаковка валидированного бандла и сборка
// бандла для сохранения (слияние черновика поверх baseline). Вынесено из
// MainWindow ради headless-контрактных тестов (этап 5).
public static class ProjectWorkingCopy
{
    // Unpacks a validated bundle (TryLoad already rejected unsafe names and
    // duplicates) into the project baseline dir: manifest + snapshot +
    // traces + patches + unknown entries round-trip through plain files so
    // Save can re-zip the merged working copy (stage 6).
    public static bool UnpackBundle(ProjectBundle bundle, string projectDir, out string error)
    {
        error = "";
        try
        {
            ProjectWorkspace.TryDeleteTree(projectDir);
            Directory.CreateDirectory(projectDir);
            var noBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            File.WriteAllText(
                Path.Combine(projectDir, "project.json"),
                StudioProjectJson.SerializeManifest(bundle.Manifest), noBom);
            File.WriteAllText(
                Path.Combine(projectDir, "tree.json"),
                StudioProjectJson.SerializeTree(bundle.Tree), noBom);
            foreach (var (entryName, data) in bundle.Traces)
                WriteUnpackedFile(projectDir, entryName, data);
            foreach (var (fileName, data) in bundle.Patches)
                WriteUnpackedFile(projectDir, "patches/" + fileName, data);
            foreach (var (entryName, data) in bundle.Unknown)
                WriteUnpackedFile(projectDir, entryName, data);
            return true;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void WriteUnpackedFile(string projectDir, string entryName, byte[] data)
    {
        var filePath = Path.Combine(projectDir, entryName.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        File.WriteAllBytes(filePath, data);
    }

    // Save core (stage 6 owns the dialog): merges the draft overlay over the
    // unpacked baseline and builds the bundle to re-zip. Newest tree snapshot
    // wins (draft capture beats the open-time baseline); unknown entries ride
    // along untouched, draft winning on name clashes.
    public static bool TryBuildBundle(
        string projectDir, string draftDir, out ProjectBundle? bundle, out string error)
    {
        bundle = null;
        error = "";
        try
        {
            var result = new ProjectBundle();
            var manifestPath = Path.Combine(projectDir, "project.json");
            if (!File.Exists(manifestPath))
            {
                error = "project.json is missing from the unpacked project";
                return false;
            }
            if (!StudioProjectJson.TryParseManifest(
                    File.ReadAllText(manifestPath, Encoding.UTF8), out var manifest, out error) ||
                manifest is null)
                return false;
            result.Manifest = manifest;
            var treePath = Path.Combine(draftDir, "tree.json");
            if (!File.Exists(treePath))
                treePath = Path.Combine(projectDir, "tree.json");
            if (!File.Exists(treePath))
            {
                error = "tree.json is missing from the unpacked project";
                return false;
            }
            if (!StudioProjectJson.TryParseTree(
                    File.ReadAllText(treePath, Encoding.UTF8), out var tree, out error) ||
                tree is null)
                return false;
            result.Tree = tree;
            // Надгробия черновика (ProjectIndex.TombstonePath) выкидывают
            // удалённые трассы baseline; в бандл сами надгробия не попадают
            // (маска *.trace их не берёт, MergeOtherFiles пропускает traces/).
            var tombstones = new HashSet<string>(StringComparer.Ordinal);
            var draftTraces = Path.Combine(draftDir, "traces");
            if (Directory.Exists(draftTraces))
            {
                foreach (var file in Directory.EnumerateFiles(draftTraces, "*.trace" + ProjectIndex.TombstoneSuffix, SearchOption.TopDirectoryOnly))
                    tombstones.Add(Path.GetFileName(file)[..^ProjectIndex.TombstoneSuffix.Length]);
            }
            foreach (var (relative, data) in MergeContentFiles(projectDir, draftDir, "traces", "*.trace"))
            {
                if (tombstones.Contains(relative) &&
                    !File.Exists(Path.Combine(draftTraces, relative)))
                    continue;
                result.Traces.Add(("traces/" + relative, data));
            }
            // Patch files are flat (validated names carry no separators);
            // a nested file keeps only its name so the bundle stays valid.
            foreach (var (relative, data) in MergeContentFiles(projectDir, draftDir, "patches", "*.glasspatch"))
                result.Patches.Add((Path.GetFileName(relative.Replace('/', Path.DirectorySeparatorChar)), data));
            foreach (var (relative, data) in MergeOtherFiles(projectDir, draftDir))
                result.Unknown.Add((relative, data));
            bundle = result;
            return true;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    // Merges one content subtree (baseline + draft, draft wins), keyed by
    // '/'-joined relative path. Format v2 is flat (traces/<id>.<mode>.trace,
    // patches/<id>.glasspatch): a single level, no recursion.
    private static List<(string Relative, byte[] Data)> MergeContentFiles(
        string projectDir, string draftDir, string subtree, string pattern)
    {
        var merged = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var root in new[] { projectDir, draftDir })
        {
            var dir = Path.Combine(root, subtree);
            if (!Directory.Exists(dir))
                continue;
            foreach (var file in Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly))
            {
                var relative = Path.GetRelativePath(dir, file).Replace(Path.DirectorySeparatorChar, '/');
                try
                {
                    merged[relative] = File.ReadAllBytes(file);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    StudioLog.Warn($"save merge skipped {file}: {ex.Message}");
                }
            }
        }
        return merged.Select(kv => (kv.Key, kv.Value)).ToList();
    }

    // Everything else in the working copy (unknown zip entries preserved by
    // UnpackBundle, plus anything the user dropped in): project.json,
    // tree.json, traces/ and patches/ are owned by the merge above.
    private static List<(string Relative, byte[] Data)> MergeOtherFiles(string projectDir, string draftDir)
    {
        var merged = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var root in new[] { projectDir, draftDir })
        {
            if (!Directory.Exists(root))
                continue;
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
                if (relative.Equals("project.json", StringComparison.OrdinalIgnoreCase) ||
                    relative.Equals("tree.json", StringComparison.OrdinalIgnoreCase) ||
                    relative.StartsWith("traces/", StringComparison.OrdinalIgnoreCase) ||
                    relative.StartsWith("patches/", StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    merged[relative] = File.ReadAllBytes(file);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    StudioLog.Warn($"save merge skipped {file}: {ex.Message}");
                }
            }
        }
        return merged.Select(kv => (kv.Key, kv.Value)).ToList();
    }
}
