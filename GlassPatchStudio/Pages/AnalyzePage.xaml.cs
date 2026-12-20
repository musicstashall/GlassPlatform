namespace GlassPatchStudio.Pages;

using GlassPatchStudio.Core;
using GlassPatchStudio.Probe;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

/// <summary>
/// Цель --analyze &lt;pid|path&gt; + управление Probe-HUD. Смерть целевого процесса:
/// остановить сеанс и автосохранить накопленные черновики (autosave-*.glasspatch).
/// </summary>
public sealed partial class AnalyzePage : Page
{
    private ProbeHudWindow? _hud;
    private DispatcherQueueTimer? _aliveTimer;

    public AnalyzePage()
    {
        InitializeComponent();
        // Кэш экземпляра: таймер жизни цели и ссылка на HUD не пересоздаются
        // при каждом показе страницы.
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        // HUD — отдельное окно, переживает переключение страниц; Unloaded не закрываем.
        Loaded += (_, _) => StartSession();
    }

    private void StartSession()
    {
        TargetText.Text = AnalyzeSession.TargetDisplay is { } display
            ? $"Цель: {display}"
            : "Цель не задана — Probe-HUD можно открыть вручную для ручного захвата.";

        if (_aliveTimer is null && AnalyzeSession.IsActive && AnalyzeSession.TargetPid is int pid)
        {
            // Проверка жизни цели раз в секунду (не дублируется при повторном Loaded).
            _aliveTimer = DispatcherQueue.CreateTimer();
            _aliveTimer.Interval = TimeSpan.FromSeconds(1);
            _aliveTimer.Tick += (_, _) => CheckTargetAlive(pid);
            _aliveTimer.Start();
        }
    }

    private void CheckTargetAlive(int pid)
    {
        var alive = true;
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            alive = !p.HasExited;
        }
        catch
        {
            alive = false;
        }

        if (alive)
            return;

        _aliveTimer?.Stop();
        _aliveTimer = null;

        // Цель умерла: остановить сеанс + автосохранить черновики.
        var drafts = _hud?.Drafts.ToList() ?? new List<string>();
        StopHud(autosave: false);
        StatusText.Text = "Цель завершилась — сеанс остановлен";
        if (drafts.Count > 0)
        {
            try
            {
                Directory.CreateDirectory(GlassPatchPaths.UserDataDir);
                var path = Path.Combine(GlassPatchPaths.UserDataDir,
                    $"autosave-{DateTime.Now:yyyyMMdd-HHmmss}.glasspatch");
                var body = string.Join(Environment.NewLine + "," + Environment.NewLine,
                    drafts.Select(d => "    " + d.Trim()));
                var doc = "{\n  \"schemaVersion\": 1,\n  \"exe\": \"autosave\",\n  \"rules\": [\n" +
                          body + "\n  ]\n}\n";
                // exe-имя не валидируется здесь: autosave — черновик для ручного переноса.
                File.WriteAllText(path, doc, StudioJson.Utf8NoBom);
                StatusText.Text = $"Цель завершилась — {drafts.Count} черновик(ов) автосохранено: {path}";
            }
            catch (Exception ex)
            {
                StatusText.Text = "Цель завершилась, автосохранение не удалось: " + ex.Message;
            }
        }
    }

    private void OpenProbe_Click(object sender, RoutedEventArgs e)
    {
        _hud ??= new ProbeHudWindow(AnalyzeSession.TargetPid);
        _hud.Activate();
        StatusText.Text = "Probe-HUD открыт — перетащите целик на объект; при открытом меню схватите целик с пада (Esc — отмена)";
    }

    private void StopProbe_Click(object sender, RoutedEventArgs e)
    {
        _aliveTimer?.Stop();
        _aliveTimer = null;
        StopHud(autosave: true);
        StatusText.Text = "Сеанс остановлен";
    }

    private void StopHud(bool autosave)
    {
        if (_hud is null)
            return;
        if (autosave && _hud.Drafts.Count > 0)
            Autosave(_hud.Drafts);
        _hud.Close();
        _hud = null;
    }

    private static void Autosave(IReadOnlyList<string> drafts)
    {
        try
        {
            Directory.CreateDirectory(GlassPatchPaths.UserDataDir);
            var path = Path.Combine(GlassPatchPaths.UserDataDir,
                $"autosave-{DateTime.Now:yyyyMMdd-HHmmss}.glasspatch");
            var body = string.Join(Environment.NewLine + "," + Environment.NewLine,
                drafts.Select(d => "    " + d.Trim()));
            var doc = "{\n  \"schemaVersion\": 1,\n  \"exe\": \"autosave\",\n  \"rules\": [\n" +
                      body + "\n  ]\n}\n";
            File.WriteAllText(path, doc, StudioJson.Utf8NoBom);
        }
        catch
        {
            // fail-open: автосохранение не должно ронять сеанс
        }
    }
}
