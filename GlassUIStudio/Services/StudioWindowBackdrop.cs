using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace GlassUIStudio.Services;

/// <summary>
/// Материал окна студии на Composition-контроллерах — минимальная версия
/// GlassSettings.Services.GlassWindowBackdrop без Win10 SWCA-хоста.
/// XAML-классы MicaBackdrop/DesktopAcrylicBackdrop выбора MicaKind не дают,
/// поэтому Mica/MicaAlt задаются через MicaController.Kind
/// (Microsoft.UI.Composition.SystemBackdrops.MicaKind).
/// Тема материала следует за ActualTheme корня окна; appearance-свойства
/// контроллеров сознательно не трогаем (иначе контроллер перестанет сам
/// переключать Light/Dark по SystemBackdropConfiguration.Theme).
/// </summary>
public sealed class StudioWindowBackdrop : SystemBackdrop
{
    private readonly StudioBackdropMode _mode;
    private readonly FrameworkElement? _themeRoot;
    private MicaController? _mica;
    private DesktopAcrylicController? _acrylic;
    private ICompositionSupportsSystemBackdrop? _target;
    private SystemBackdropConfiguration? _configuration;

    public StudioWindowBackdrop(StudioBackdropMode mode, FrameworkElement? themeRoot)
    {
        _mode = StudioBackdrop.Normalize(mode);
        _themeRoot = themeRoot;
        if (_themeRoot is not null)
            _themeRoot.ActualThemeChanged += OnThemeRootActualThemeChanged;
    }

    private void OnThemeRootActualThemeChanged(FrameworkElement sender, object args) => SynchronizeConfigurationTheme();

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        // Подключение цели — единственный незащищённый путь с параметром
        // "target" (E_INVALIDARG при реконнекте цели фреймворком): сбой
        // материала окна не должен ронять студию.
        try
        {
            base.OnTargetConnected(connectedTarget, xamlRoot);
            _target = connectedTarget;
            _configuration = GetDefaultSystemBackdropConfiguration(connectedTarget, xamlRoot);
            if (_themeRoot is not null)
            {
                // После дисконнекта подписка на тему снята (см. ниже) —
                // при реконнекте возвращаем её идемпотентно.
                _themeRoot.ActualThemeChanged -= OnThemeRootActualThemeChanged;
                _themeRoot.ActualThemeChanged += OnThemeRootActualThemeChanged;
            }
            SynchronizeConfigurationTheme();
            RebuildController();
        }
        catch (Exception ex)
        {
            StudioLog.Warn("studio backdrop connect failed: " + ex);
            ReleaseController();
            _target = null;
            _configuration = null;
        }
    }

    // Базовая реализация бросает E_INVALIDARG ("target") при смене темы,
    // когда конфигурация цели уже не зарегистрирована (известный баг
    // WinUI для кастомных backdrop). Тема материала синхронизируется
    // через ActualThemeChanged -> SynchronizeConfigurationTheme, базу не дёргаем.
    protected override void OnDefaultSystemBackdropConfigurationChanged(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        try
        {
            ReleaseController();
            if (_themeRoot is not null)
                _themeRoot.ActualThemeChanged -= OnThemeRootActualThemeChanged;
            _target = null;
            _configuration = null;
            base.OnTargetDisconnected(disconnectedTarget);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("studio backdrop disconnect failed: " + ex);
            _target = null;
            _configuration = null;
        }
    }

    private bool ResolveMaterialDarkTheme()
    {
        if (_themeRoot is not null && _themeRoot.ActualTheme != ElementTheme.Default)
            return _themeRoot.ActualTheme == ElementTheme.Dark;

        return Application.Current?.RequestedTheme == ApplicationTheme.Dark;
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

    private void RebuildController()
    {
        ReleaseController();
        if (_target is null || _configuration is null)
            return;

        try
        {
            if (_mode is StudioBackdropMode.Mica or StudioBackdropMode.MicaAlt && SafeMicaSupported())
            {
                _mica = new MicaController
                {
                    Kind = _mode == StudioBackdropMode.MicaAlt ? MicaKind.BaseAlt : MicaKind.Base
                };
                if (_mica.AddSystemBackdropTarget(_target))
                    _mica.SetSystemBackdropConfiguration(_configuration);
                else
                    ReleaseController();
            }
            else if (_mode == StudioBackdropMode.Acrylic && SafeAcrylicSupported())
            {
                _acrylic = new DesktopAcrylicController();
                if (_acrylic.AddSystemBackdropTarget(_target))
                    _acrylic.SetSystemBackdropConfiguration(_configuration);
                else
                    ReleaseController();
            }
        }
        catch (Exception ex)
        {
            ReleaseController();
            StudioLog.Warn("studio backdrop controller failed: " + ex.Message);
        }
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
