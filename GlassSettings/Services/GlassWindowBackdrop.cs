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

    // ICompositionSupportsSystemBackdrop принимает кисть системного compositor, а не
    // Microsoft.UI.Composition. WinUI DispatcherQueue для него недостаточно: на Win10
    // нужен Windows.System.DispatcherQueue на UI-потоке. Controller и compositor живут
    // до конца процесса, чтобы прозрачный target не потерял устройство между темами.
    private static Windows.UI.Composition.Compositor? _win10Compositor;
    private static IntPtr _windowsDispatcherQueueController;

    public GlassWindowBackdrop(AppWindowBackdropMode mode) => _mode = mode;

    private FrameworkElement? _themeRoot;

    /// <summary>
    /// Привязать источник темы материала к корню окна — тому же элементу, от которого WinUI
    /// вычисляет ActualTheme карточек. Вызывается до назначения SystemBackdrop, поэтому
    /// первый же контроллер создаётся под верную тему.
    /// </summary>
    internal void AttachThemeRoot(FrameworkElement root)
    {
        // На Win10 тему ведёт Win10SwcaBackdropService, а корень темы контролов — ThemeSceneRoot,
        // а не RootGrid: подписку там не ставим, чтобы не разойтись с ними.
        if (_win10 || ReferenceEquals(_themeRoot, root))
            return;

        if (_themeRoot is not null)
            _themeRoot.ActualThemeChanged -= OnThemeRootActualThemeChanged;

        _themeRoot = root;
        _themeRoot.ActualThemeChanged += OnThemeRootActualThemeChanged;
        ApplyThemeColors();
    }

    /// <summary>
    /// Смена темы корня окна — сигнал, который WinUI поднимает и для смены темы в системных
    /// Параметрах, и для выбора AppTheme внутри GlassSettings. Обработчик обновляет живой
    /// контроллер сразу, не дожидаясь перерисовки контролов.
    /// </summary>
    private void OnThemeRootActualThemeChanged(FrameworkElement sender, object args) => ApplyThemeColors();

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

    /// <summary>
    /// Тема материала окна. Источник — <c>ActualTheme</c> корня окна: ровно то значение, по
    /// которому WinUI раскрашивает карточки, включая случаи, когда тема окна задана отдельно от
    /// темы приложения. Реестр AppTheme используется только как фолбэк до подключения корня.
    /// </summary>
    private bool ResolveMaterialDarkTheme()
    {
        if (_themeRoot is not null && _themeRoot.ActualTheme != ElementTheme.Default)
            return _themeRoot.ActualTheme == ElementTheme.Dark;

        return AppThemeVisualResolver.ResolveIsDarkMode();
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
            {
                _mica = new MicaController
                {
                    Kind = _mode == AppWindowBackdropMode.MicaAlt ? MicaKind.BaseAlt : MicaKind.Base
                };
                if (_mica.AddSystemBackdropTarget(_target))
                    _mica.SetSystemBackdropConfiguration(_configuration);
                else
                    ReleaseController();
            }
            else if (SafeAcrylicSupported())
            {
                _acrylic = new DesktopAcrylicController();
                if (_acrylic.AddSystemBackdropTarget(_target))
                    _acrylic.SetSystemBackdropConfiguration(_configuration);
                else
                    ReleaseController();
            }
        }
        catch
        {
            ReleaseController();
            throw;
        }

        ApplyThemeColors();
    }

    /// <summary>
    /// Синхронизация темы материала с темой окна.
    /// <para>
    /// appearance-свойства контроллера (TintColor/TintOpacity/LuminosityOpacity/FallbackColor)
    /// здесь сознательно не выставляются: по контракту Windows App SDK контроллер переключает
    /// Light/Dark сам по <c>SystemBackdropConfiguration.Theme</c>, но лишается этого режима,
    /// как только любое из этих свойств изменено. Именно прежний <c>FallbackColor</c> и был
    /// причиной бага на Windows 11: карточки меняли тему, а материал окна оставался прежним,
    /// пока перезапуск не создавал контроллер заново.
    /// </para>
    /// Поэтому здесь задаётся только <c>SystemBackdropConfiguration.Theme</c> — системные
    /// значения appearance-свойств учитывают тему сами.
    /// </summary>
    private void ApplyThemeColors()
    {
        SynchronizeConfigurationTheme();
    }

    private void ReleaseController()
    {
        DisposeController(_mica);
        _mica = null;
        DisposeController(_acrylic);
        _acrylic = null;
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
