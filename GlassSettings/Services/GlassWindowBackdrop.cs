using GlassSettings.Core.Platform;
using GlassSettings.Core.Registry;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace GlassSettings.Services;

/// <summary>
/// Единственный backdrop окна GlassSettings: Mica / MicaAlt / Desktop Acrylic поверх одного объекта.
///
/// Контракт (см. <c>GlassSettings/docs/GlassSettings-startup-window-plan.md</c>, Э1):
/// 1. объект присваивается <c>Window.SystemBackdrop</c> ровно один раз и до <c>Activate()</c>:
///    WinUI подключает цель при готовке острова, поэтому материал попадает в первый кадр.
///    Переприсваивание (XamlIsland::UpdateSystemBackdrop) рвёт связь с целью и выключает
///    прозрачность острова — отсюда «opaque→acrylic→opaque» в журналах старта;
/// 2. смена режима — <see cref="TryApplyMode"/>: пересоздаётся только контроллер внутри
///    уже подключённой цели;
/// 3. <c>Window.SystemBackdrop</c> не обнуляется, пока материал поддерживается (null вернул
///    бы остров непрозрачным);
/// 4. <see cref="MicaController.FallbackColor"/> задаётся явно: состояние Fallback (окно
///    неактивно, «эффекты прозрачности» выключены, Mica недоступна) не должно выглядеть серым дефектом.
///
/// Контроллер принадлежит только этому объекту и закрывается (<c>Dispose</c>) при отключении
/// цели либо при смене материала — как в деструкторе C++-аналога WinUI
/// (<c>RemoveSystemBackdropTarget</c> + <c>Close</c>).
/// </summary>
public sealed class GlassWindowBackdrop : SystemBackdrop
{
    private MicaController? _mica;
    private DesktopAcrylicController? _acrylic;
    private ICompositionSupportsSystemBackdrop? _target;
    private SystemBackdropConfiguration? _configuration;
    private AppWindowBackdropMode _mode;

    public GlassWindowBackdrop(AppWindowBackdropMode mode) => _mode = mode;

    public AppWindowBackdropMode Mode => _mode;

    // До подключения цели фон не нужен: контроллер создаст OnTargetConnected.
    // Win10 при этом «нет контроллера» = материал ставит SWCA-путь, а не отказ:
    // фоном до первого применения владеет WindowBackdropService, дальше — Win10SwcaBackdropService.
    internal bool NeedsSolidFallback => _target is not null && _mica is null && _acrylic is null;

    /// <summary>
    /// Материал ставит живой контроллер (WinUI). На Win10 это единственный источник материала:
    /// accent policy SWCA даёт обрезку и тинт, но не размытие (журнал 18363, ET3 ≡ ET4).
    /// </summary>
    internal bool HasLiveController => _mica is not null || _acrylic is not null;

    /// <summary>Есть ли на этой ОС системный материал вообще (Mica или Desktop Acrylic).</summary>
    /// <remarks>
    /// Desktop Acrylic поддерживается на Windows 10 с WinAppSDK 1.2 (у нас 2.1.3, min 17763),
    /// Mica — только с Win11. Если ни один контроллер не поддержан, окно получает непрозрачный
    /// solid-фон (см. <see cref="WindowBackdropService"/>), а не «дырку» в desktop.
    /// Разбор фолбэков: docs/win10-glasssettings-backdrop-plan.md.
    /// </remarks>
    public static bool IsAnyMaterialSupported() => SafeMicaSupported() || SafeAcrylicSupported();

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);

        _target = connectedTarget;
        // Theme / IsInputActive / IsHighContrast ведёт фреймворк — конфигурация не наша.
        _configuration = GetDefaultSystemBackdropConfiguration(connectedTarget, xamlRoot);
        RebuildController();
        // Зонд Э7: материал активен с этого момента. Сравнивать нужно с кадровой меткой запуска
        // (`splash:frame-rendered` / `shell:frame-rendered`, `CompositionTarget.Rendered`): если она
        // раньше подключения цели, кадр ушёл без материала — это и есть «стартует без акрила».
        StartupPhaseTrace.Mark($"backdrop:target-connected {DescribeController()}");
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        base.OnTargetDisconnected(disconnectedTarget);

        ReleaseController();
        _target = null;
        _configuration = null;
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        base.OnDefaultSystemBackdropConfigurationChanged(target, xamlRoot);

        // Явный FallbackColor отключает автоматическую смену тона контроллером по теме
        // (docs/api-specs/XamlBackdrop/xaml-backdrop-api.md) — синхронизируем вручную.
        ApplyThemeColors();
    }

    /// <summary>
    /// Пересчитать Fallback/Tint по текущей теме приложения. Фреймворк сам зовёт
    /// <see cref="OnDefaultSystemBackdropConfigurationChanged"/> при смене темы XamlRoot, но
    /// принудительная тема из реестра GlassSettings может не изменить «системную» конфигурацию —
    /// вызываем после RootGrid.ActualThemeChanged.
    /// </summary>
    public void RefreshThemeColors() => ApplyThemeColors();

    /// <summary>
    /// Сменить материал, не трогая <c>Window.SystemBackdrop</c>. false — ничего делать не
    /// нужно (режим тот же и контроллер жив уже или цель ещё не подключена).
    /// </summary>
    public bool TryApplyMode(AppWindowBackdropMode mode)
    {
        // Смена режима пересобирает контроллер на любой ОС. На Win10 контроллер есть только
        // у «Акрила» (и у Win11-режимов): для «Размытия»/«Системного» RebuildController сам его
        // снимет, и канал WCA останется за SWCA-путём.
        if (_mode == mode && (_mica is not null || _acrylic is not null || _target is null))
            return false;

        _mode = mode;
        RebuildController();
        StartupPhaseTrace.Mark($"backdrop:mode={mode} {DescribeController()}");
        return true;
    }

    /// <summary>
    /// Повторно предъявить активный материал системе.
    /// </summary>
    /// <remarks>
    /// Нужен после смены политики ОС: акрил, включённый пользователем уже после старта приложения
    /// (эффекты прозрачности / экономия заряда), не появляется сам — контроллер остаётся в
    /// состоянии Fallback (microsoft-ui-xaml#9764). Пересоздаём контроллер внутри уже
    /// подключённой цели: <c>Window.SystemBackdrop</c> не трогаем (Э1).
    /// </remarks>
    internal void ReapplyMaterial()
    {
        // Обе ОС: пересоздать контроллер внутри уже подключённой цели (Fallback сам не оживает).
        if (_target is null || _configuration is null)
            return;

        // Уже живой контроллер не трогаем: пересоздание — это disconnect+reconnect цели,
        // то есть гарантированный непрозрачный кадр на каждом событии темы/политики ОС.
        // В журнале 7 это была пачка `backdrop:reapply` (20 с, 5 с, 3.6 с, 0.9 с…).
        if (HasLiveController)
            return;

        RebuildController();
        StartupPhaseTrace.Mark($"backdrop:reapply {DescribeController()}");
    }

    private string DescribeController() =>
        _mica is not null ? ($"mica kind={_mica.Kind}")
        : _acrylic is not null ? "acrylic"
        // Win10: контроллер отказал — материал в этом случае ставит только SWCA-путь.
        : !WindowsOsHelper.IsWindows11OrGreater() ? "swca(win10,no-controller)"
        : "none(solid)";

    private void RebuildController()
    {
        ReleaseController();

        if (_target is null || _configuration is null)
            return;

        // Windows 10: контроллер Desktop Acrylic СОЗДАЁТСЯ (как было до 8c12d79). Это и есть
        // «акрил из ранних коммитов»: полный рецепт — контроллер на цели + прозрачный остров
        // (SetHasTransparentBackground от put_SystemBackdrop) + accent policy SWCA для HWND.
        // Отказ от контроллера (8c12d79) оставлял accent policy единственным источником
        // материала, а на 18363 udwm не собирает шейдер CAccentAcrylicBlurBehind для этого
        // окна: в кадр попадает ровный тинт. Отсюда все симптомы — в светлой теме белый тинт
        // α 0.22 над обоями неотличим от сплошного фона, а ET3 и ET4 выглядят одинаково
        // (журнал 6: размытия нет ни в одном из режимов). В тёмной теме тот же тинт α 0.75
        // давал «похоже на акрил», из-за чего дефект читался как «только светлая тема».
        // Тон Fallback (единственный видимый при отказе контроллера) уже совпадает с
        // подложкой shell — ApplyThemeColors ниже.
        var win10 = !WindowsOsHelper.IsWindows11OrGreater();

        // «Системный» на Win10 — отказ от бэкдропа (см. Win10BackdropProfile): контроллер здесь
        // нарисовал бы акрил и вернул ровно тот дефект, который лечили — «Системный» выглядел
        // как «Акрил». На Win11 Mica остаётся материалом системного режима.
        if (win10 && Win10BackdropProfile.IsNoneMode())
        {
            WindowBackdropDiagnostics.WriteLine("win10: system mode -> no controller");
            ApplyThemeColors();
            return;
        }

        // «Размытие» на Win10 — ЛЕГАСИ ACCENT_ENABLE_BLURBEHIND, и он живёт только в accent
        // policy: Desktop Acrylic контроллер в этом режиме не нужен, а его presence мешает —
        // нечем отличить режимы. Поэтому канал WCA у «Размытия» ведёт SWCA-путь один.
        if (win10 && _mode == AppWindowBackdropMode.Blur)
        {
            WindowBackdropDiagnostics.WriteLine("win10: blur mode -> accent only, no controller");
            ApplyThemeColors();
            return;
        }

        if (win10)
            WindowBackdropDiagnostics.WriteLine($"win10: controller (mode={_mode})");

        // System → Mica, если доступен, иначе Desktop Acrylic. Для явно выбранного
        // Acrylic не подменяем материал на Mica: при отсутствии акрила фон даст RootGrid.
        // На Win10 Mica нет: сохранённый с другой машины Mica/MicaAlt (реестр, .glassbackup)
        // деградирует до Acrylic, а не до сплошного фона — «Акрил» в UI есть на любой ОС.
        try
        {
            // Mica — только System/Mica/MicaAlt. Acrylic и Blur (Win11: NormalizeForCurrentOs → Acrylic)
            // должны получить именно Desktop Acrylic, без подмены на Mica.
            var wantMica = _mode is AppWindowBackdropMode.System
                or AppWindowBackdropMode.Mica
                or AppWindowBackdropMode.MicaAlt;

            if (wantMica && SafeMicaSupported())
            {
                _mica = new MicaController();
                _mica.Kind = _mode == AppWindowBackdropMode.MicaAlt ? MicaKind.BaseAlt : MicaKind.Base;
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
            else
            {
                WindowBackdropDiagnostics.WriteLine(
                    $"no material: mode={_mode} mica={SafeMicaSupported()} acrylic={SafeAcrylicSupported()} -> solid");
            }

            if (_mica is null && _acrylic is null)
            {
                // Сюда попадаем и когда контроллер создан, но отказал AddSystemBackdropTarget.
                WindowBackdropDiagnostics.WriteLine($"target rejected: mode={_mode} -> solid");
            }
            else if (wantMica && _mica is null)
            {
                // Win10 (или Mica недоступна): режим Mica/MicaAlt не должен оставлять окно без материала.
                WindowBackdropDiagnostics.WriteLine($"mode={_mode} -> acrylic (mica unavailable)");
            }
        }
        catch (Exception ex)
        {
            WindowBackdropDiagnostics.WriteLine($"controller failed: mode={_mode} {ex.GetType().Name}: {ex.Message}");
            ReleaseController();
            throw;
        }

        ApplyThemeColors();
    }

    private void ApplyThemeColors()
    {
        // Тон SolidBackgroundFillColorBase: Fallback совпадает с подложкой shell → не виден как артефакт.
        var dark = AppThemeVisualResolver.ResolveIsDarkMode();
        var fallback = dark
            ? Color.FromArgb(255, 0x20, 0x20, 0x20)
            : Color.FromArgb(255, 0xF3, 0xF3, 0xF3);

        try
        {
            if (_mica is not null)
                _mica.FallbackColor = fallback;
            if (_acrylic is not null)
            {
                _acrylic.FallbackColor = fallback;

                // На Win10 плотность раньше задавал accent policy (тинт 0x38FFFFFF / 0xBF2B2B2B).
                // Канал WCA теперь у контроллера, поэтому тон и плотность переезжают сюда —
                // иначе «Акрил» стал бы системным акрилом по умолчанию, игнорируя настройку.
                if (!WindowsOsHelper.IsWindows11OrGreater())
                {
                    var profile = Win10BackdropProfile.Resolve(
                        GlassSettingsRegistry.ReadWindowBackdrop().NormalizeForCurrentOs(),
                        dark);
                    // Профиль хранит тинт в ABGR (формат accent policy), а Color.FromArgb ждёт
                    // R,G,B — поэтому B (младший байт) идёт последним, R (биты 16..23) первым.
                    var tint = profile.TintAbgr;
                    var alpha = (byte)((tint >> 24) & 0xFF);
                    _acrylic.TintColor = Color.FromArgb(
                        255, (byte)((tint >> 16) & 0xFF), (byte)((tint >> 8) & 0xFF), (byte)(tint & 0xFF));
                    // TintOpacity — float: деление на 255.0 даёт double (CS0266).
                    _acrylic.TintOpacity = alpha / 255f;
                }
            }
        }
        catch
        {
            /* кастомизация материала не влияет на корректность backdrop */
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
            /* teardown best-effort */
        }
    }

    private static bool SafeMicaSupported()
    {
        try
        {
            return MicaController.IsSupported();
        }
        catch
        {
            return false;
        }
    }

    private static bool SafeAcrylicSupported()
    {
        try
        {
            return DesktopAcrylicController.IsSupported();
        }
        catch
        {
            return false;
        }
    }
}
