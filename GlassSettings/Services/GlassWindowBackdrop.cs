using System.Runtime.InteropServices;
using GlassSettings.Core.Platform;
using GlassSettings.Core.Registry;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace GlassSettings.Services;

/// <summary>
/// Composition host окна и системные контроллеры backdrop.
/// На Windows 10 объект нужен только для прозрачности XAML-island: материалом каждого HWND
/// единолично владеет соответствующий native SWCA-сервис через WCA_ACCENT_POLICY. На Windows 11
/// материалом по-прежнему владеют штатные Mica/DesktopAcrylicController.
/// </summary>
public sealed class GlassWindowBackdrop : SystemBackdrop
{
    private readonly bool _win10 = !WindowsOsHelper.IsWindows11OrGreater();
    private MicaController? _mica;
    private DesktopAcrylicController? _acrylic;
    private ICompositionSupportsSystemBackdrop? _target;
    private SystemBackdropConfiguration? _configuration;
    private Windows.UI.Composition.CompositionColorBrush? _win10HostBrush;
    private AppWindowBackdropMode _mode;
    /// <summary>Тема, под которую последний раз настраивался материал окна.</summary>
    private bool? _appliedDarkTheme;
    /// <summary>Тема, под которую фактически создан действующий контроллер Win11.</summary>
    private bool? _themeOfLiveController;
    /// <summary>UI-очередь окна: пересоздание контроллера откладывается за пределы тематического прохода.</summary>
    private Microsoft.UI.Dispatching.DispatcherQueue? _dispatcherQueue;
    /// <summary>
    /// Корень окна — источник темы. Тот же элемент, которым владеет MainWindow (RootGrid /
    /// ThemeSceneRoot), поэтому ActualTheme совпадает с темой карточек.
    /// </summary>
    private FrameworkElement? _rootElement;
    private bool _controllerRebuildQueued;

    // ICompositionSupportsSystemBackdrop принимает кисть системного compositor, а не
    // Microsoft.UI.Composition. WinUI DispatcherQueue для него недостаточно: на Win10
    // нужен Windows.System.DispatcherQueue на UI-потоке. Controller и compositor живут
    // до конца процесса, чтобы прозрачный target не потерял устройство между темами.
    private static Windows.UI.Composition.Compositor? _win10Compositor;
    private static IntPtr _windowsDispatcherQueueController;

    public GlassWindowBackdrop(AppWindowBackdropMode mode) => _mode = mode;

    /// <summary>
    /// Корень окна для чтения ActualTheme и очередь пересборки контроллера. Вызывается
    /// <see cref="WindowBackdropService.AttachStartupBackdrop"/> до назначения SystemBackdrop.
    /// </summary>
    internal void AttachThemeRoot(FrameworkElement root)
    {
        if (_win10 || root is null)
            return;

        _rootElement = root;
        _dispatcherQueue ??= root.DispatcherQueue;
    }

    internal event EventHandler? TargetConnectionChanged;

    internal bool IsTargetConnected => _target is not null;

    // На Win10 отсутствие контроллера штатно, но composition host-кисть обязательна:
    // без неё XAML-island сохраняет белую поверхность стартовой Application-theme. Обычно
    // кисть прозрачна; только Light Blur получает управляемый полупрозрачный tint.
    internal bool NeedsSolidFallback => _win10
        ? IsTargetConnected && _win10HostBrush is null
        : IsTargetConnected && !HasLiveController;

    internal bool HasLiveController => !_win10 && (_mica is not null || _acrylic is not null);

    public static bool IsAnyMaterialSupported() => SafeMicaSupported() || SafeAcrylicSupported();

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        _target = connectedTarget;
        _configuration = GetDefaultSystemBackdropConfiguration(connectedTarget, xamlRoot);

        if (_win10)
        {
            AttachWin10HostBrush(connectedTarget);
            SynchronizeConfigurationTheme();
            NotifyWin10TargetConnectionChanged();
        }
        else
        {
            RebuildController();
        }
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        ReleaseController();
        if (_win10)
            DetachWin10HostBrush(disconnectedTarget);
        _target = null;
        _configuration = null;
        base.OnTargetDisconnected(disconnectedTarget);

        if (_win10)
            NotifyWin10TargetConnectionChanged();
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(
        ICompositionSupportsSystemBackdrop target,
        XamlRoot xamlRoot)
    {
        base.OnDefaultSystemBackdropConfigurationChanged(target, xamlRoot);

        if (_win10)
        {
            SynchronizeConfigurationTheme();
            UpdateWin10HostBrush();
            Win10SwcaBackdropService.OnTargetChanged(this);
        }
        else
        {
            ApplyThemeColors();
        }
    }

    public void RefreshThemeColors()
    {
        if (_win10)
        {
            SynchronizeConfigurationTheme();
            UpdateWin10HostBrush();
        }
        else
        {
            ApplyThemeColors();
        }
    }

    public bool TryApplyMode(AppWindowBackdropMode mode)
    {
        if (_win10)
            return TryApplyWin10Mode(mode);
        if (_mode == mode && (_mica is not null || _acrylic is not null || _target is null))
            return false;

        _mode = mode;
        RebuildController();
        return true;
    }

    internal void ReapplyMaterial()
    {
        if (_win10 || _target is null || _configuration is null || HasLiveController)
            return;

        RebuildController();
    }

    /// <summary>
    /// На Win10 контроллер намеренно не создаётся: DesktopAcrylicController и ручной SWCA
    /// пишут в один WCA_ACCENT_POLICY и затирают друг друга. Метод только синхронизирует режим
    /// host-объекта, его tint-кисть и подтверждает, что composition target подключена.
    /// </summary>
    internal bool TryApplyWin10Mode(AppWindowBackdropMode mode)
    {
        _mode = mode;
        ReleaseController();
        SynchronizeConfigurationTheme();
        UpdateWin10HostBrush();
        return _target is not null && _win10HostBrush is not null;
    }

    private void NotifyWin10TargetConnectionChanged()
    {
        Win10SwcaBackdropService.OnTargetChanged(this);
        try { TargetConnectionChanged?.Invoke(this, EventArgs.Empty); }
        catch { /* lifecycle observer не должен ронять composition callback */ }
    }

    private void AttachWin10HostBrush(ICompositionSupportsSystemBackdrop target)
    {
        DetachWin10HostBrush(target);
        try
        {
            var compositor = GetWin10Compositor();
            var color = ResolveWin10HostBrushColor();
            _win10HostBrush = compositor.CreateColorBrush(color);
            target.SystemBackdrop = _win10HostBrush;
        }
        catch
        {
            _win10HostBrush = null;
        }
    }

    private void UpdateWin10HostBrush()
    {
        if (_win10HostBrush is null)
            return;

        try
        {
            var color = ResolveWin10HostBrushColor();
            if (_win10HostBrush.Color != color)
                _win10HostBrush.Color = color;
        }
        catch
        {
            // Потерянный composition target будет восстановлен следующим подключением.
        }
    }

    private Color ResolveWin10HostBrushColor()
    {
        var lightBlur = _mode == AppWindowBackdropMode.Blur
            && !AppThemeVisualResolver.ResolveIsDarkMode();
        return lightBlur
            ? Color.FromArgb(Win10LightBlurHostTintAlpha, 255, 255, 255)
            : Color.FromArgb(0, 0, 0, 0);
    }

    private const byte Win10LightBlurHostTintAlpha = 0x33;

    private void DetachWin10HostBrush(ICompositionSupportsSystemBackdrop target)
    {
        try { target.SystemBackdrop = null; }
        catch { /* target может уже быть отключён compositor-ом */ }
        try { _win10HostBrush?.Dispose(); }
        catch { /* best effort */ }
        _win10HostBrush = null;
    }

    private static Windows.UI.Composition.Compositor GetWin10Compositor()
    {
        if (_win10Compositor is not null)
            return _win10Compositor;

        if (Windows.System.DispatcherQueue.GetForCurrentThread() is null)
        {
            var options = new DispatcherQueueOptions
            {
                Size = Marshal.SizeOf<DispatcherQueueOptions>(),
                ThreadType = 2,    // DQTYPE_THREAD_CURRENT
                ApartmentType = 2, // DQTAT_COM_STA
            };
            var hr = CreateDispatcherQueueController(in options, out _windowsDispatcherQueueController);
            Marshal.ThrowExceptionForHR(hr);
        }

        return _win10Compositor = new Windows.UI.Composition.Compositor();
    }

    private void SynchronizeConfigurationTheme()
    {
        if (_configuration is null)
            return;

        try
        {
            var theme = ResolveMaterialDarkTheme()
                ? SystemBackdropTheme.Dark
                : SystemBackdropTheme.Light;
            if (_configuration.Theme != theme)
                _configuration.Theme = theme;
        }
        catch
        {
            // Конфигурация может быть уже отсоединена compositor-ом.
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions
    {
        public int Size;
        public int ThreadType;
        public int ApartmentType;
    }

    [DllImport("CoreMessaging.dll", ExactSpelling = true)]
    private static extern int CreateDispatcherQueueController(
        in DispatcherQueueOptions options,
        out IntPtr dispatcherQueueController);

    private void RebuildController()
    {
        ReleaseController();

        if (_target is null || _configuration is null)
            return;

        try
        {
            var wantMica = _mode is AppWindowBackdropMode.System
                or AppWindowBackdropMode.Mica
                or AppWindowBackdropMode.MicaAlt;

            if (wantMica && SafeMicaSupported())
                CreateMicaController();
            else if (SafeAcrylicSupported())
                CreateAcrylicController();
        }
        catch
        {
            ReleaseController();
            throw;
        }

        ApplyThemeColors();
    }

    /// <summary>Создать MicaController нужного Kind и подключить его к действующему target.</summary>
    private void CreateMicaController()
    {
        if (_target is null || _configuration is null)
            return;

        _mica = new MicaController
        {
            Kind = _mode == AppWindowBackdropMode.MicaAlt ? MicaKind.BaseAlt : MicaKind.Base
        };
        if (_mica.AddSystemBackdropTarget(_target))
        {
            _mica.SetSystemBackdropConfiguration(_configuration);
            // Контроллер собран под актуальную тему: appearance-свойства зафиксированы сейчас.
            _themeOfLiveController = ResolveMaterialDarkTheme();
        }
        else
        {
            ReleaseController();
        }
    }

    /// <summary>Создать DesktopAcrylicController и подключить его к действующему target.</summary>
    private void CreateAcrylicController()
    {
        if (_target is null || _configuration is null)
            return;

        _acrylic = new DesktopAcrylicController();
        if (_acrylic.AddSystemBackdropTarget(_target))
        {
            _acrylic.SetSystemBackdropConfiguration(_configuration);
            _themeOfLiveController = ResolveMaterialDarkTheme();
        }
        else
        {
            ReleaseController();
        }
    }

    private void ApplyThemeColors()
    {
        // Тема материала берётся из того же источника, что и тема контролов (карточек):
        // ActualTheme корня окна. AppThemeVisualResolver читает реестр и на смене темы из
        // системных «Параметров» может опережать уже перестроенный XAML — тогда материал
        // получал тему следующей смены, и на любом переключении окно отставало на шаг.
        var dark = ResolveMaterialDarkTheme();
        var fallback = dark
            ? Color.FromArgb(255, 0x20, 0x20, 0x20)
            : Color.FromArgb(255, 0xF3, 0xF3, 0xF3);

        if (_configuration is not null)
            SynchronizeConfigurationTheme();

        // Актуальная тема уже учтена действующим контроллером — трогать нечего.
        if (_themeOfLiveController == dark)
        {
            _appliedDarkTheme = dark;
            return;
        }

        // Тема не менялась (в т.ч. срабатывание на активацию окна) — только FallbackColor.
        if (_appliedDarkTheme == dark)
        {
            try
            {
                if (_mica is not null)
                    _mica.FallbackColor = fallback;
                if (_acrylic is not null)
                    _acrylic.FallbackColor = fallback;
            }
            catch
            {
                // Кастомизация fallback не должна ронять окно.
            }

            return;
        }

        // Win11: контроллер, у которого задан FallbackColor (это делается всегда), перестаёт
        // применять системные Light/Dark-значения при смене SystemBackdropConfiguration.Theme —
        // TintOpacity/LuminosityOpacity, вычисленные при создании, остаются от прежней темы.
        // Ни ResetProperties по уже обновлённой конфигурации, ни повторная передача конфигурации
        // их не пересчитывают, поэтому материал расходится с карточками и «лечится» только
        // перезапуском приложения. Надёжный путь — пересобрать контроллер, как при старте,
        // ровно один раз на фактическую смену темы.
        _appliedDarkTheme = dark;

        // Пересоздание снимает и ставит SystemBackdrop у окна. Внутри ActualThemeChanged
        // (тематический проход XAML) этого делать нельзя — откладываем на следующий проход
        // диспетчера, где перерисовка контролов уже зафиксирована.
        if (QueueControllerRebuild())
            return;

        RebuildControllerForThemeChange();
    }

    /// <summary>Тема материала: ActualTheme корня окна, затем реестр (до подключения target).</summary>
    private bool ResolveMaterialDarkTheme()
    {
        try
        {
            if (_rootElement?.ActualTheme is ElementTheme actual
                && actual != ElementTheme.Default)
            {
                return actual == ElementTheme.Dark;
            }
        }
        catch
        {
            // ActualTheme может быть недоступен до подключения target.
        }

        return AppThemeVisualResolver.ResolveIsDarkMode();
    }

    /// <summary>
    /// Отложенная пересборка контроллера под текущую тему. Возвращает false, если элемент
    /// ещё не привязан или очередь недоступна — тогда вызывающий пересобирает синхронно.
    /// </summary>
    private bool QueueControllerRebuild()
    {
        if (_dispatcherQueue is null || _rootElement is null)
            return false;

        // Задача уже в очереди — она сама перечитает актуальную тему, второй не нужно.
        if (_controllerRebuildQueued)
            return true;

        _controllerRebuildQueued = true;
        if (!_dispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () =>
                {
                    _controllerRebuildQueued = false;
                    // Пока задача ждала очередь, тему могли вернуть назад: пересборка не нужна,
                    // если действующий контроллер уже собран под актуальную тему.
                    if (_themeOfLiveController == ResolveMaterialDarkTheme())
                        return;

                    RebuildControllerForThemeChange();
                }))
        {
            _controllerRebuildQueued = false;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Пересобрать Mica/DesktopAcrylic под новую тему. Контроллер создаётся заново — ровно то,
    /// что даёт перезапуск GlassSettings: appearance-свойства (Tint/Opacity) вычисляются
    /// при создании и у существующего контроллера под новую тему не пересчитываются.
    /// </summary>
    private void RebuildControllerForThemeChange()
    {
        if (_target is null || _configuration is null)
            return;

        SynchronizeConfigurationTheme();
        ReleaseController();

        try
        {
            var wantMica = _mode is AppWindowBackdropMode.System
                or AppWindowBackdropMode.Mica
                or AppWindowBackdropMode.MicaAlt;

            if (wantMica && SafeMicaSupported())
                CreateMicaController();
            else if (SafeAcrylicSupported())
                CreateAcrylicController();
        }
        catch
        {
            ReleaseController();
        }

        var themedDark = ResolveMaterialDarkTheme();
        _appliedDarkTheme = themedDark;

        try
        {
            var fallback = themedDark
                ? Color.FromArgb(255, 0x20, 0x20, 0x20)
                : Color.FromArgb(255, 0xF3, 0xF3, 0xF3);
            if (_mica is not null)
                _mica.FallbackColor = fallback;
            if (_acrylic is not null)
                _acrylic.FallbackColor = fallback;
        }
        catch
        {
            // Кастомизация fallback не должна ронять окно.
        }
    }

    private void ReleaseController()
    {
        DisposeController(_mica);
        _mica = null;
        DisposeController(_acrylic);
        _acrylic = null;
        // Следующий контроллер создаётся заново под ту тему, которая будет актуальна
        // на момент создания; прежние отметки о теме сбрасываем.
        _appliedDarkTheme = null;
        _themeOfLiveController = null;
    }

    private static void DisposeController(object? controller)
    {
        if (controller is null)
            return;

        try
        {
            (controller as IDisposable)?.Dispose();
        }
        catch
        {
        }
    }

    private static bool SafeMicaSupported()
    {
        try { return MicaController.IsSupported(); }
        catch { return false; }
    }

    private static bool SafeAcrylicSupported()
    {
        try { return DesktopAcrylicController.IsSupported(); }
        catch { return false; }
    }
}
