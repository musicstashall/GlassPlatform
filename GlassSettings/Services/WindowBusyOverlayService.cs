using GlassSettings.Core.Registry;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace GlassSettings.Services;

/// <summary>Штора WindowBusyOverlay: acrylic chrome (плитки тем) или простое затенение.</summary>
public static class WindowBusyOverlayService
{
    private const float AcrylicChromeAlphaScale = 0.48f;
    private const double DimOpacity = 0.58;

    public static void ApplyFill(Shape fill, FrameworkElement themeRoot)
    {
        _ = themeRoot;
        fill.Opacity = 1.0;

        if (GlassSettingsRegistry.ReadWindowBusyOverlayMode() == WindowBusyOverlayMode.Dim)
        {
            fill.Fill = GetDimBrush();
            fill.Opacity = DimOpacity;
            return;
        }

        ApplyAcrylicChromeFill(fill);
    }

    private static void ApplyAcrylicChromeFill(Shape fill)
    {
        var isDark = AppThemeVisualResolver.ResolveIsDarkMode();
        var colors = ThemePreviewChromePalette.Create(isDark, accentColor: null);
        var background = ScaleAlpha(colors.AcrylicBackground, AcrylicChromeAlphaScale);

        // На Win10 полнооконный AcrylicBrush перекрывает SWCA своим fallback. Полупрозрачная
        // solid-кисть сохраняет тот же chrome-тон и оставляет материал окна видимым.
        fill.Fill = Win10SwcaBackdropService.IsApplicable()
            ? new SolidColorBrush(background)
            : ThemePreviewChromeBackground.CreateBrush(background);
    }

    private static Brush GetDimBrush() => Win10SwcaBackdropService.IsApplicable()
        ? new SolidColorBrush(Color.FromArgb(255, 0, 0, 0))
        : AppThemeVisualResolver.ResolveThemeResourceBrush("AcrylicInAppFillColorDefaultBrush")
            ?? WindowBackdropService.GetAcrylicInAppChromeBrush();

    private static Color ScaleAlpha(Color color, float scale)
    {
        var alpha = (byte)Math.Clamp((int)MathF.Round(color.A * scale), 0, 255);
        return Color.FromArgb(alpha, color.R, color.G, color.B);
    }

    public static readonly TimeSpan DefaultOperationTimeout = TimeSpan.FromSeconds(15);

    public static event EventHandler? OverlayBecameIdle;

    public static bool IsActive => App.ShellWindow?.IsWindowBusyOverlayActive ?? false;

    internal static void RaiseOverlayBecameIdle() => OverlayBecameIdle?.Invoke(null, EventArgs.Empty);

    /// <summary>Показать штору. Для hosted-диалогов — <c>showProgress: false</c>.</summary>
    public static void Push(bool showProgress = true) =>
        App.ShellWindow?.PushWindowBusyOverlay(showProgress);

    /// <summary>Скрыть штору (с учётом вложенности).</summary>
    public static void Pop() =>
        App.ShellWindow?.PopWindowBusyOverlay();

    /// <summary>Сброс «залипшей» шторы при смене страницы (например, после прерванного сценария).</summary>
    public static void ForceResetIfActive()
    {
        while (IsActive)
            Pop();
    }

    public static void SetProgressVisible(bool visible) =>
        App.ShellWindow?.SetWindowBusyProgressVisible(visible);

    /// <summary>Штора на время async-операции (опциональный таймаут освобождает штору, не затрагивая вложенные диалоги).</summary>
    public static async Task RunAsync(Func<Task> action, bool showProgress = false, TimeSpan? timeout = null)
    {
        Push(showProgress);
        try
        {
            if (timeout is { } limit && limit > TimeSpan.Zero)
            {
                var work = action();
                try
                {
                    await work.WaitAsync(limit).ConfigureAwait(true);
                }
                catch (TimeoutException)
                {
                    ObserveFaultsInBackground(work);
                }
            }
            else
            {
                await action().ConfigureAwait(true);
            }
        }
        finally
        {
            Pop();
        }
    }

    /// <summary>Штора на время async-операции с результатом.</summary>
    public static async Task<T?> RunAsync<T>(Func<Task<T?>> action, bool showProgress = false)
    {
        Push(showProgress);
        try
        {
            return await action().ConfigureAwait(true);
        }
        finally
        {
            Pop();
        }
    }

    /// <summary>
    /// Штора с отменой и жёстким таймаутом для сетевых/долгих операций (не для модальных диалогов и пикеров).
    /// Возвращает <c>true</c>, если операция завершилась до истечения таймаута.
    /// </summary>
    public static async Task<bool> RunWithTimeoutAsync(
        Func<CancellationToken, Task> action,
        TimeSpan? timeout = null,
        bool showProgress = true,
        CancellationToken externalCancellation = default)
    {
        var effectiveTimeout = timeout is { } t && t > TimeSpan.Zero ? t : DefaultOperationTimeout;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCancellation);
        cts.CancelAfter(effectiveTimeout);

        Push(showProgress);
        try
        {
            var work = action(cts.Token);
            try
            {
                await work.WaitAsync(cts.Token).ConfigureAwait(true);
                return true;
            }
            catch (OperationCanceledException)
            {
                ObserveFaultsInBackground(work);
                return false;
            }
        }
        finally
        {
            Pop();
        }
    }

    /// <summary>Штора с отменой, таймаутом и возвращаемым результатом.</summary>
    public static async Task<(bool Completed, T Result)> RunWithTimeoutAsync<T>(
        Func<CancellationToken, Task<T>> action,
        T fallbackOnTimeout,
        TimeSpan? timeout = null,
        bool showProgress = true,
        CancellationToken externalCancellation = default)
    {
        var effectiveTimeout = timeout is { } t && t > TimeSpan.Zero ? t : DefaultOperationTimeout;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCancellation);
        cts.CancelAfter(effectiveTimeout);

        Push(showProgress);
        try
        {
            var work = action(cts.Token);
            try
            {
                var result = await work.WaitAsync(cts.Token).ConfigureAwait(true);
                return (true, result);
            }
            catch (OperationCanceledException)
            {
                ObserveFaultsInBackground(work);
                return (false, fallbackOnTimeout);
            }
        }
        finally
        {
            Pop();
        }
    }

    /// <summary>Штора на время синхронной операции (системный picker и т.п.).</summary>
    public static T? Run<T>(Func<T?> action, bool showProgress = true)
    {
        Push(showProgress);
        try
        {
            return action();
        }
        finally
        {
            Pop();
        }
    }

    private static void ObserveFaultsInBackground(Task task) =>
        _ = task.ContinueWith(
            static t => { _ = t.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
