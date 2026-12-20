namespace GlassPatchStudio.Pages;

using System.Text.Json;
using System.Text.Json.Nodes;
using GlassPatchStudio.Core;
using Microsoft.UI.Xaml.Controls;

/// <summary>Элемент списка файлов (public — для XAML DisplayMemberPath).</summary>
public sealed record PatchFileInfo(string FileName, string FullPath);

/// <summary>
/// Список .glasspatch + JSON-редактор + Сохранить (атомарно .tmp→move) +
/// «Применить» = сигнал kReloadRenderFlagPatches (0x800) в работающую платформу.
/// </summary>
public sealed partial class PatchesPage : Page
{
    private string? _currentFile;

    public PatchesPage()
    {
        InitializeComponent();
        // Frame создаёт страницу по Type: кэш экземпляра сохраняет текст редактора
        // и выбранный файл при переключении страниц.
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        Loaded += (_, _) => Refresh();
    }

    public void Refresh()
    {
        var files = GlassPatchPaths.ListPatchFiles();
        FileList.ItemsSource = files
            .Select(p => new PatchFileInfo(Path.GetFileName(p), p))
            .ToList();
        StatusText.Text = files.Count == 0
            ? $"Нет файлов — {GlassPatchPaths.PatchDirectory}"
            : $"{files.Count} файл(ов) в {GlassPatchPaths.PatchDirectory}";
    }

    private void Refresh_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => Refresh();

    private void New_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        try
        {
            GlassPatchPaths.EnsurePatchDirectory();
            var path = Path.Combine(GlassPatchPaths.PatchDirectory,
                $"patch-{DateTime.Now:yyyyMMdd-HHmmss}.glasspatch");
            File.WriteAllText(path, StudioJson.NewDocumentTemplate("explorer.exe"),
                StudioJson.Utf8NoBom);
            Refresh();
            OpenFile(path);
            StatusText.Text = "Создан " + Path.GetFileName(path) + " — отредактируйте и сохраните";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Ошибка создания: " + ex.Message;
        }
    }

    private void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FileList.SelectedItem is PatchFileInfo info)
            OpenFile(info.FullPath);
    }

    private void OpenFile(string path)
    {
        try
        {
            _currentFile = path;
            Editor.Text = File.ReadAllText(path);
            StatusText.Text = Path.GetFileName(path);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Ошибка чтения: " + ex.Message;
        }
    }

    private void Save_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (_currentFile is null)
        {
            StatusText.Text = "Сначала выберите или создайте файл";
            return;
        }

        var text = Editor.Text;
        // Лёгкая валидация перед записью; полная схема — на стороне WndCompat (fail-open).
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("schemaVersion", out _) ||
                !doc.RootElement.TryGetProperty("exe", out _) ||
                !doc.RootElement.TryGetProperty("rules", out var rules) ||
                rules.ValueKind != JsonValueKind.Array || rules.GetArrayLength() == 0)
            {
                StatusText.Text = "Нужен объект со schemaVersion, exe и непустым rules[]";
                return;
            }
        }
        catch (JsonException ex)
        {
            StatusText.Text = "Ошибка JSON: " + ex.Message;
            return;
        }

        try
        {
            // Атомарная запись: .tmp → перезапись (читатели не видят полфайла).
            var tmp = _currentFile + ".tmp";
            File.WriteAllText(tmp, text, StudioJson.Utf8NoBom);
            File.Move(tmp, _currentFile, overwrite: true);
            StatusText.Text = "Сохранено: " + Path.GetFileName(_currentFile);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Ошибка записи: " + ex.Message;
        }
    }

    private void Apply_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (!PlatformReload.IsAnyGlassPlatformRunning())
        {
            StatusText.Text = "Платформа не запущена — сигнал не отправлен";
            return;
        }

        StatusText.Text = PlatformReload.SignalReloadRender(PlatformReload.FlagPatches)
            ? "Сигнал Patches (0x800) отправлен"
            : "Не удалось отправить сигнал (нет семафора ReloadRender)";
    }

    /// <summary>
    /// Черновик из Probe-HUD: вставляет правило в rules[] (парсинг через JsonNode,
    /// сериализация UnsafeRelaxedJsonEscaping). Редактор не сохраняется автоматически.
    /// </summary>
    public void InsertDraft(string draftJson)
    {
        try
        {
            var root = string.IsNullOrWhiteSpace(Editor.Text)
                ? JsonNode.Parse(StudioJson.NewDocumentTemplate("explorer.exe"))
                : JsonNode.Parse(Editor.Text);
            if (root?["rules"] is not JsonArray rules)
            {
                StatusText.Text = "В документе нет rules[] — черновик не вставлен";
                return;
            }

            var draft = JsonNode.Parse(draftJson);
            if (draft is not null)
                rules.Add(draft);

            Editor.Text = root!.ToJsonString(StudioJson.Options);
            StatusText.Text = "Черновик правила добавлен — проверьте и сохраните";
        }
        catch (JsonException ex)
        {
            StatusText.Text = "Не удалось вставить черновик: " + ex.Message;
        }
    }
}
