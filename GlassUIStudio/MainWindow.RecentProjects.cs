// Сплит-секции ленты: «Открыть» открывает диалог, её вторая половина — список
// последних проектов; «Сохранить» при простом нажатии молча пишет в тот же
// файл, вторая половина даёт «Сохранить как…».
using GlassUIStudio.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace GlassUIStudio;

public sealed partial class MainWindow
{
    // Меню строится перед каждым показом: список живёт в реестре и меняется
    // другими действиями (открытие, сохранение, пропавший файл).
    private void RecentProjectsMenu_Opening(object? sender, object e)
    {
        RecentProjectsMenu.Items.Clear();
        var paths = StudioRecentProjects.Load();
        if (paths.Count == 0)
        {
            RecentProjectsMenu.Items.Add(new MenuFlyoutItem
            {
                Text = T("Project_RecentEmpty"),
                IsEnabled = false,
            });
            return;
        }
        // Одинаковые имена файлов в разных папках различаем папкой.
        var duplicated = paths
            .GroupBy(p => Path.GetFileNameWithoutExtension(p), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrWhiteSpace(name))
                name = path;
            var item = new MenuFlyoutItem
            {
                Text = duplicated.Contains(name)
                    ? name + " — " + Path.GetFileName(Path.GetDirectoryName(path) ?? "")
                    : name,
                Tag = path,
            };
            ToolTipService.SetToolTip(item, path);
            item.Click += RecentProject_Click;
            RecentProjectsMenu.Items.Add(item);
        }
    }

    // Пропавший проект не открываем: убираем его из списка и говорим об этом
    // в строке состояния.
    private void RecentProject_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: string path })
            return;
        if (!File.Exists(path))
        {
            StudioRecentProjects.Forget(path);
            StatusText.Text = F("Project_RecentMissingFormat", path);
            StudioLog.Warn("command bar: recent project is gone: " + path);
            return;
        }
        StudioLog.Info("command bar: opening recent project " + path);
        OpenProjectFile(path);
    }
}
