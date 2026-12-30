using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace GlassUIStudio.Services.Project;

// Манифест проекта: корень архива project.json.
public sealed class ProjectManifest
{
    public string Format { get; set; } = StudioProjectFormat.FormatName;
    public int Version { get; set; } = StudioProjectFormat.Version;
    public string TargetExe { get; set; } = "";
    public string TargetArch { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public string StudioVersion { get; set; } = "";
    public string Name { get; set; } = "";
}

// Один узел карты окон (tree.json, формат v2). Адресация — через стабильный
// Id ("w0001"); дерево строится по ParentId, порядок массива — порядок обхода
// (родители раньше детей). Hwnd/SiblingIndex v1 выброшены: первый протухает,
// второй плывёт при каждом перезахвате. ControlId входит в ключ сопоставления
// живого окна с записью карты (см. WindowMap).
public sealed class TreeSnapshotNode
{
    public string Id { get; set; } = "";
    public string ParentId { get; set; } = "";
    public string Class { get; set; } = "";
    public string Title { get; set; } = "";
    public int ControlId { get; set; }
    public bool IsPopup { get; set; }
    // Полные данные узла для офлайн-карточки (аддитивно к v2: старые файлы
    // читаются, недостающее — нули): стили и прямоугольник окна.
    public uint Style { get; set; }
    public uint ExStyle { get; set; }
    public int Left { get; set; }
    public int Top { get; set; }
    public int Right { get; set; }
    public int Bottom { get; set; }
}

// Карта окон цели для офлайн-показа и привязки трасс: плоский список записей.
// Трассы лежат отдельно (traces/<id>.<mode>.trace) и ссылаются на Id.
public sealed class TreeSnapshot
{
    public string Format { get; set; } = StudioProjectFormat.TreeFormatName;
    public int Version { get; set; } = StudioProjectFormat.Version;
    public string TargetExe { get; set; } = "";
    public string TargetArch { get; set; } = "";
    public DateTime CapturedUtc { get; set; }
    public List<TreeSnapshotNode> Nodes { get; set; } = [];
}

// Визитка живого экземпляра студии (session.json в корне его workspace).
// Нужна дабл-клику: новый процесс ищет уже открытый проект, не опрашивая окна.
public sealed class StudioSessionInfo
{
    public int Pid { get; set; }
    public long OwnerStartTicks { get; set; }
    public string Arch { get; set; } = "";
    public string StudioVersion { get; set; } = "";
    public string ProjectPath { get; set; } = "";
    public long MainWindow { get; set; }
}

// Source-gen контекст: Release публикуется с PublishTrimmed=True, reflection
// System.Text.Json там отключён. Модели проекта сериализуются только через
// этот контекст (хелперы ниже); reflection-вызовы Serialize/Deserialize для
// этих типов запрещены.
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ProjectManifest))]
[JsonSerializable(typeof(TreeSnapshot))]
[JsonSerializable(typeof(TraceDocumentHeader))]
[JsonSerializable(typeof(StudioSessionInfo))]
internal sealed partial class StudioProjectJsonContext : JsonSerializerContext
{
}

internal static class StudioProjectJson
{
    // Relaxed-escaping нельзя задать атрибутом, поэтому контекст собирается
    // поверх опций вручную (документированный паттерн source-gen).
    private static StudioProjectJsonContext ContextFor()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            TypeInfoResolver = StudioProjectJsonContext.Default,
        };
        return new StudioProjectJsonContext(options);
    }

    public static string SerializeManifest(ProjectManifest manifest) =>
        JsonSerializer.Serialize(manifest, ContextFor().ProjectManifest);

    public static string SerializeTree(TreeSnapshot tree) =>
        JsonSerializer.Serialize(tree, ContextFor().TreeSnapshot);

    public static string SerializeHeader(TraceDocumentHeader header) =>
        JsonSerializer.Serialize(header, ContextFor().TraceDocumentHeader);

    public static string SerializeSession(StudioSessionInfo session) =>
        JsonSerializer.Serialize(session, ContextFor().StudioSessionInfo);

    public static bool TryParseManifest(string json, out ProjectManifest? manifest, out string error) =>
        TryParse(json, ContextFor().ProjectManifest, out manifest, out error);

    public static bool TryParseTree(string json, out TreeSnapshot? tree, out string error) =>
        TryParse(json, ContextFor().TreeSnapshot, out tree, out error);

    public static bool TryParseHeader(string json, out TraceDocumentHeader? header, out string error) =>
        TryParse(json, ContextFor().TraceDocumentHeader, out header, out error);

    public static bool TryParseSession(string json, out StudioSessionInfo? session, out string error) =>
        TryParse(json, ContextFor().StudioSessionInfo, out session, out error);

    private static bool TryParse<T>(string json, JsonTypeInfo<T> typeInfo, out T? value, out string error)
    {
        value = default;
        error = "";
        if (Encoding.UTF8.GetByteCount(json) > StudioProjectFormat.MaxJsonBytes)
        {
            error = "document is too large";
            return false;
        }
        try
        {
            value = JsonSerializer.Deserialize(json, typeInfo);
            if (value is null)
            {
                error = "document is empty";
                return false;
            }
        }
        catch (JsonException ex)
        {
            error = "invalid JSON: " + ex.Message;
            return false;
        }
        return true;
    }
}
