namespace GlassPatchStudio.Core;

using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Пути Studio: каталог .glasspatch (C#-зеркало GlassShared/include/GlassPatchPaths.h —
/// сверка в contributing/tests/test_glasspatch_contract.py) и собственные данные Studio.
/// </summary>
public static class GlassPatchPaths
{
    /// <summary>Относительный суффикс каталога патчей: %LOCALAPPDATA%\GlassPlatform\Patches.</summary>
    public const string DirSuffix = @"GlassPlatform\Patches";

    /// <summary>Расширение файла патча.</summary>
    public const string FileExtension = ".glasspatch";

    /// <summary>Каталог пользовательских патчей (читает WndCompat::PatchLibrary).</summary>
    public static string PatchDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GlassPlatform",
            "Patches");

    /// <summary>Собственные данные Studio: settings.json, autosave-черновики.</summary>
    public static string UserDataDir =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GlassPatchStudio");

    /// <summary>Файлы патчей, ordinal по имени (тот же порядок, что в PatchLibrary).</summary>
    public static IReadOnlyList<string> ListPatchFiles()
    {
        var dir = PatchDirectory;
        if (!Directory.Exists(dir))
            return Array.Empty<string>();
        return Directory.GetFiles(dir, "*" + FileExtension)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Каталог создаётся лениво (при первой записи).</summary>
    public static void EnsurePatchDirectory() => Directory.CreateDirectory(PatchDirectory);
}

/// <summary>JSON-стиль Studio: без BOM, UnsafeRelaxedJsonEscaping (дизайн Phase 0).</summary>
public static class StudioJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    public static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Минимальный валидный документ .glasspatch (для «Новый»).</summary>
    public static string NewDocumentTemplate(string exe) =>
        JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            exe,
            rules = new[]
            {
                new { @class = "MyCustomClass", kind = "GenericContainer", role = "control" },
            },
        }, Options) + Environment.NewLine;

    /// <summary>Черновик правила из Probe-HUD: только нужные поля, значение class — нормализованное.</summary>
    public static string RuleDraft(string normalizedClass, string kind, string role) =>
        JsonSerializer.Serialize(new
        {
            @class = normalizedClass,
            kind,
            role,
        }, Options);
}
