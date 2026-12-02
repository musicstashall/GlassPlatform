using GlassSettings.Core.Registry;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace GlassSettings.Services;

/// <summary>
/// Backdrop окна GlassSettings (один <see cref="GlassWindowBackdrop"/> на окно) и in-app acrylic
/// для overlay UI. Порядок старта: [GlassSettings-startup-window-plan.md](../docs/GlassSettings-startup-window-plan.md).
/// </summary>
public static class WindowBackdropService
{
    /// <summary>
    /// Подключить composition host до <c>Activate()</c> только для material-режимов.
    /// Win10 System остаётся обычным opaque XAML-окном без SystemBackdrop; ET3/ET4 получают host.
    /// На Win11 создаётся штатный контроллер. При показе shell backdrop не переприсваивается.
    /// </summary>
    public static void AttachStartupBackdrop(Window window, Grid rootGrid)
    {
        if (window.SystemBackdrop is not null)
            return;

        var win10 = Win10SwcaBackdropService.IsApplicable();
        var startupMode = GlassSettingsRegistry.ReadWindowBackdrop().NormalizeForCurrentOs();

        if (win10 && startupMode == AppWindowBackdropMode.System)
        {
            // System на Win10 — реальное отсутствие эффекта: не подключаем прозрачный
            // SystemBackdrop host и оставляем штатную opaque XAML-island surface.
            ApplySolidRootBackground(rootGrid);
            WindowBackdropDiagnostics.TraceWin10Snapshot(
                window,
                rootGrid,
                "backdrop:startup-system-opaque");
            return;
        }

        if (win10 || GlassWindowBackdrop.IsAnyMaterialSupported())
        {
            try
            {
                // Здесь Win10 уже только ET3/ET4; System вышел ранним opaque-путём выше.
                var backdrop = new GlassWindowBackdrop(
                    win10 ? startupMode : AppWindowBackdropMode.Acrylic);
                window.SystemBackdrop = backdrop;
                WindowBackdropDiagnostics.TraceWin10Snapshot(window, rootGrid, "backdrop:host-connected");
                // Win10: контроллера быть не должно, но target обязан иметь явно прозрачную
                // кисть. ET3/ET4 применит Win10SwcaBackdropService сразу после Activate().
                if (win10
                    ? backdrop.IsTargetConnected && !backdrop.NeedsSolidFallback
                    : !backdrop.NeedsSolidFallback)
                {
                    WindowBackdropDiagnostics.TraceShort(window, "backdrop:startup");
                    return;
                }

                WindowBackdropDiagnostics.Trace(window, "backdrop:startup-solid");
            }
            catch (Exception ex)
            {
                WindowBackdropDiagnostics.WriteLine($"attach failed: {ex.GetType().Name}: {ex.Message}");
                WindowBackdropDiagnostics.TraceShort(window, "backdrop:startup-exception");
            }
        }
        else
        {
            WindowBackdropDiagnostics.WriteLine(
                $"no material support: {WindowBackdropDiagnostics.DescribeSupport()}");
            WindowBackdropDiagnostics.TraceShort(window, "backdrop:startup-unsupported");
        }

        // Composition target/контроллер не подключился: фон корня выставляется до первого
        // кадра, чтобы прозрачный остров не оставил «дырку» в desktop.
        ApplySolidRootBackground(rootGrid);
    }

    public static void ReapplyMaterial(Window window, Grid rootGrid, bool materialPolicyChanged = false)
    {
        WindowBackdropDiagnostics.WriteLine(
            $"reapply: policyChanged={materialPolicyChanged} "
            + $"mode={GlassSettingsRegistry.ReadWindowBackdrop().NormalizeForCurrentOs()} "
            + WindowBackdropDiagnostics.DescribeRootBackground(rootGrid));
        if (Win10SwcaBackdropService.IsApplicable())
        {
            Win10SwcaBackdropService.Refresh(materialPolicyChanged);
            return;
        }

        if (window.SystemBackdrop is not GlassWindowBackdrop backdrop)
            return;

        try { backdrop.ReapplyMaterial(); }
        catch (Exception ex)
        {
            WindowBackdropDiagnostics.WriteLine($"reapply failed: {ex.GetType().Name}: {ex.Message}");
            return;
        }

        SyncRootBackground(window, rootGrid);
    }

    /// <summary>
    /// Смена режима backdrop (панель настроек приложения или внешний WM_SETTINGCHANGE):
    /// материал меняется внутри уже подключённого backdrop — без переприсваивания
    /// <c>Window.SystemBackdrop</c> и без мигания.
    /// </summary>
    public static void ApplyModeFromRegistry(Window window, Grid rootGrid, bool forceNativeWrite = false)
    {
        var mode = GlassSettingsRegistry.ReadWindowBackdrop().NormalizeForCurrentOs();
        WindowBackdropDiagnostics.WriteLine(
            $"apply-mode: begin mode={mode} "
            + WindowBackdropDiagnostics.DescribeRootBackground(rootGrid));
        if (Win10SwcaBackdropService.IsApplicable())
        {
            Win10SwcaBackdropService.ApplyMode(mode, forceNativeWrite);
            WindowBackdropDiagnostics.WriteLine(
                $"apply-mode: end mode={mode} owner={Win10SwcaBackdropService.Owner} "
                + WindowBackdropDiagnostics.DescribeRootBackground(rootGrid));
            return;
        }

        if (window.SystemBackdrop is GlassWindowBackdrop backdrop)
        {
            try { backdrop.TryApplyMode(mode); }
            catch (Exception ex) { WindowBackdropDiagnostics.WriteLine($"mode apply failed: {ex.GetType().Name}"); }
        }

        SyncRootBackground(window, rootGrid);
        if (window.SystemBackdrop is GlassWindowBackdrop applied)
            WindowBackdropDiagnostics.Trace(
                window,
                applied.NeedsSolidFallback ? "backdrop:mode-solid" : "backdrop:mode-applied");
        WindowBackdropDiagnostics.WriteLine(
            $"apply-mode: end mode={mode} "
            + WindowBackdropDiagnostics.DescribeRootBackground(rootGrid));
    }

    /// <summary>
    /// Синхронизация подложки после смены темы (RootGrid.ActualThemeChanged): пока материал
    /// активен — transparent root (сквозь него видно системный материал), иначе — solid текущей темы;
    /// заодно пересчитывается FallbackColor контроллера.
    /// </summary>
    public static void SyncRootBackground(Window window, Grid rootGrid)
    {
        if (Win10SwcaBackdropService.IsApplicable())
        {
            Win10SwcaBackdropService.Refresh();
            return;
        }

        if (window.SystemBackdrop is GlassWindowBackdrop backdrop)
        {
            if (backdrop.HasLiveController)
            {
                backdrop.RefreshThemeColors();
                rootGrid.Background = null;
                return;
            }
        }
        else if (window.SystemBackdrop is not null)
        {
            return;
        }

        ApplySolidRootBackground(rootGrid);
    }

    /// <summary>
    /// Сплошная подложка темы: единственный «нет материала» фон окна.
    /// Цвет создаётся явно, а не берётся как Brush из неактивного Application theme dictionary:
    /// после runtime-переключения темы такой Brush сохранял цвет стартовой темы (LogViewer-8:
    /// configTheme=Dark, но bg=#FFF3F3F3).
    /// </summary>
    internal static void ApplySolidRootBackground(Grid rootGrid, bool? dark = null)
    {
        var useDark = dark ?? AppThemeVisualResolver.ResolveIsDarkMode();
        rootGrid.Background = new SolidColorBrush(useDark
            ? Color.FromArgb(255, 0x20, 0x20, 0x20)
            : Color.FromArgb(255, 0xF3, 0xF3, 0xF3));
    }

    /// <summary>In-app acrylic для overlay UI (pane, диалоги).</summary>
    public static Brush GetAcrylicInAppChromeBrush() =>
        GetAcrylicInAppFillBrush(AppThemeVisualResolver.ResolveIsDarkMode());

    /// <summary>
    /// In-app acrylic с учётом AppTheme из реестра GlassSettings. Кисть создаётся заново:
    /// объект AcrylicBrush из theme dictionary привязан к Application.RequestedTheme старта и
    /// при runtime-смене темы мог оставить светлую непрозрачную панель в тёмном окне.
    /// </summary>
    public static void ApplyAcrylicInAppChromeBackground(Border border) =>
        border.Background = GetAcrylicInAppFillBrush(AppThemeVisualResolver.ResolveIsDarkMode());

    /// <summary>
    /// Фон hosted-диалога. На Win10 18363 <see cref="AcrylicBrush"/> переходит в полностью
    /// непрозрачный FallbackColor, поэтому используем полупрозрачный solid того же chrome-тона.
    /// На Win11 сохраняется штатный in-app acrylic.
    /// </summary>
    public static void ApplyHostedDialogChromeBackground(Border border)
    {
        var isDark = AppThemeVisualResolver.ResolveIsDarkMode();
        if (!Win10SwcaBackdropService.IsApplicable())
        {
            border.Background = GetAcrylicInAppFillBrush(isDark);
            return;
        }

        var chrome = ThemePreviewChromePalette.Create(isDark, accentColor: null).AcrylicBackground;
        var alpha = isDark ? Win10HostedDialogDarkAlpha : Win10HostedDialogLightAlpha;
        border.Background = new SolidColorBrush(Color.FromArgb(alpha, chrome.R, chrome.G, chrome.B));
    }

    private const byte Win10HostedDialogLightAlpha = 0xD9;
    private const byte Win10HostedDialogDarkAlpha = 0xC0;

    /// <summary>Чуть плотнее in-app acrylic для зеркала notice поверх контента.</summary>
    public static void ApplyMirrorNoticeChromeBackground(Border border)
    {
        var isDark = AppThemeVisualResolver.ResolveIsDarkMode();
        var colors = ThemePreviewChromePalette.Create(isDark, accentColor: null);
        var background = ScaleAlpha(colors.AcrylicBackground, MirrorNoticeAcrylicAlphaScale);
        border.Background = ThemePreviewChromeBackground.CreateBrush(background);
    }

    private const float MirrorNoticeAcrylicAlphaScale = 0.78f;

    /// <summary>
    /// Фон overlay-pane NavigationView (LeftMinimal): in-app acrylic во всех режимах backdrop окна.
    /// WinUI по умолчанию использует AcrylicInAppFillColorDefaultBrush; прозрачный pane даёт «дырку».
    /// </summary>
    public static Brush GetNavigationOverlayPaneBrush() =>
        GetAcrylicInAppFillBrush(AppThemeVisualResolver.ResolveIsDarkMode());

    private static Color ScaleAlpha(Color color, float scale)
    {
        var alpha = (byte)Math.Clamp((int)MathF.Round(color.A * scale), 0, 255);
        return Color.FromArgb(alpha, color.R, color.G, color.B);
    }

    private static Brush GetAcrylicInAppFillBrush(bool isDark)
    {
        return new AcrylicBrush
        {
            TintColor = isDark
                ? Color.FromArgb(255, 0x2C, 0x2C, 0x2C)
                : Color.FromArgb(255, 0xFC, 0xFC, 0xFC),
            TintOpacity = isDark ? 0.15 : 0.0,
            FallbackColor = isDark
                ? Color.FromArgb(255, 0x2C, 0x2C, 0x2C)
                : Color.FromArgb(255, 0xF9, 0xF9, 0xF9)
        };
    }
}
