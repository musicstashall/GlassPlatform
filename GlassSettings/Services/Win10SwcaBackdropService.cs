using GlassSettings.Core.Platform;
using GlassSettings.Core.Registry;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinRT.Interop;

namespace GlassSettings.Services;

/// <summary>
/// Акрил окна GlassSettings на Windows 10 (&lt; 22000).
/// <para>
/// Наблюдение (журнал 18363): после <c>Activate()</c> accent policy на HWND отсутствует
/// (<c>accent=none</c>) — WinAppSDK 2.1.3 в этой сборке не включает host backdrop, поэтому
/// прозрачный остров висит над пустым фоном и акрила не видно. На Win10 accent policy ставит
/// сама GlassSettings тем же кодом платформы, что и для root-окон
/// (<c>Shared::SwcaBackdrop</c>, паритет с LogViewer), а WinUI-контроллер отвечает только за
/// прозрачность острова. На Win11 сервис выключен полностью.
/// </para>
/// <para>
/// Почему сервис нужен после показа: accent policy переживает не все события окна —
/// смена размера/состояния (maximize↔restore), активация, смена темы и акцента, а также
/// включение «эффектов прозрачности» требуют повторного применения. Все вызовы идут на
/// UI-потоке: 1px-толчок внутри <c>SwcaBackdrop</c> требует поток-владелец окна.
/// </para>
/// </summary>
internal static class Win10SwcaBackdropService
{
    private static readonly UIntPtr SubclassId = new(0x4753_5731); // GSW1

    private static Window? _window;
    private static Grid? _rootGrid;
    private static IntPtr _hwnd;
    private static Win32WindowSubclass.Proc? _subclassProc;
    private static IntPtr _subclassFn;
    private static DispatcherQueueTimer? _reapplyTimer;
    private static bool _attached;
    private static string? _lastAppliedKey;

    /// <summary>
    /// Материал окна сейчас рисует SWCA (accent policy стоит и не в состоянии DISABLED).
    /// Пока это так, <c>RootGrid.Background</c> держит этот сервис: иначе снятый фон из
    /// <c>WindowBackdropService.SyncRootBackground</c> превратился бы в «дырку» в desktop,
    /// если политика платформы выключит root-эффект уже после первого применения.
    /// </summary>
    public static bool OwnsMaterial { get; private set; }

    /// <summary>
    /// Нужен ли SWCA-путь: любая сборка Win10 (&lt; 22000). Поддержка материала WinAppSDK здесь
    /// не проверяется намеренно — accent policy ставит платформа, а не WinAppSDK; если SWCA
    /// окажется выключен политикой, окно само вернётся к сплошному фону (`OwnsMaterial=false`).
    /// </summary>
    public static bool IsApplicable() => !WindowsOsHelper.IsWindows11OrGreater();

    /// <summary>Подписка на события окна. Идемпотентно; снимается в <see cref="Detach"/>.</summary>
    public static void Attach(Window window, Grid rootGrid)
    {
        if (!IsApplicable())
            return;

        _window = window;
        _rootGrid = rootGrid;
        _hwnd = WindowNative.GetWindowHandle(window);
        if (_hwnd == IntPtr.Zero)
            return;

        if (!_attached)
        {
            _subclassProc ??= OnSubclassMessage;
            if (Win32WindowSubclass.Install(_hwnd, _subclassProc, SubclassId, out _subclassFn))
                _attached = true;

            try { window.Activated += OnWindowActivated; } catch { /* WinUI может быть уже закрыт */ }
            try { window.AppWindow.Changed += OnAppWindowChanged; } catch { /* presenter недоступен */ }
        }

        _reapplyTimer ??= window.DispatcherQueue.CreateTimer();
    }

    /// <summary>Снять подписки и убрать accent policy окна.</summary>
    public static void Detach()
    {
        if (_window is not null)
        {
            try { _window.Activated -= OnWindowActivated; } catch { /* ignore */ }
            try { _window.AppWindow.Changed -= OnAppWindowChanged; } catch { /* ignore */ }
        }

        if (_attached && _hwnd != IntPtr.Zero)
        {
            Win32WindowSubclass.Remove(_hwnd, _subclassFn, SubclassId);
            _subclassFn = IntPtr.Zero;
            _attached = false;
        }

        _reapplyTimer?.Stop();
        _reapplyTimer = null;
        _lastAppliedKey = null;
        OwnsMaterial = false;
        _rootGrid = null;
        _hwnd = IntPtr.Zero;
        _window = null;
    }

    /// <summary>Применить материал к уже показанному окну (заставка или shell).</summary>
    public static bool ApplyNow()
    {
        if (!IsApplicable() || _hwnd == IntPtr.Zero || _window is null)
            return false;

        var hwnd = WindowNative.GetWindowHandle(_window);
        if (hwnd == IntPtr.Zero)
            return false;

        var dark = AppThemeVisualResolver.ResolveIsDarkMode();
        // Материал окна GS — свой профиль (ET 3/4 + тинт по теме), а не Root\Active|Inactive:
        // политика обоев не должна ни отключать, ни перекрашивать поверхность настроек.
        var profile = Win10BackdropProfile.Resolve(
            GlassSettingsRegistry.ReadWindowBackdrop().NormalizeForCurrentOs(),
            dark);
        if (!NativeHostInterop.TryApplyWin10WindowBackdrop(
                hwnd, dark, profile.EffectType, profile.TintAbgr))
            return false;

        _lastAppliedKey = CurrentKey();
        // Материал ставит наш профиль, но окно всё равно обязано иметь сплошной фон, если accent
        // в итоге выключен (например, окно не подошло под SWCA). GWCA может не отдать политику и
        // после успешного применения (на 18363 он отвечал err=87 на окне без accent), поэтому
        // «не прочитали» = «владеем»: сплошная кисть поверх акрила хуже прозрачного окна.
        // Не владеем только при явном DISABLED.
        var hasAccent = TryProbeAccent(out var probe);
        OwnsMaterial = !hasAccent || probe.AccentState is > 0u and <= 5u;
        SyncRootOwnership();
        // Фон корня печатается всегда: «плотный фон» бывает и от кисти поверх материала.
        var bg = WindowBackdropDiagnostics.DescribeRootBackground(_rootGrid);
        WindowBackdropDiagnostics.Trace(
            _window,
            hasAccent
                ? $"win10-swca:apply dark={(dark ? 1 : 0)} et={profile.EffectType} "
                    + $"accent={probe.AccentState}/0x{probe.AccentFlags:X} tint=0x{probe.GradientAbgr:X8} "
                    + $"want=0x{profile.TintAbgr:X8} owns={(OwnsMaterial ? 1 : 0)} {bg}"
                : $"win10-swca:apply dark={(dark ? 1 : 0)} et={profile.EffectType} accent=nopolicy "
                    + $"want=0x{profile.TintAbgr:X8} owns={(OwnsMaterial ? 1 : 0)} {bg}");
        return true;
    }

    /// <summary>
    /// Фон корня принадлежит сервису, пока он владеет материалом: акрил рисует DWM,
    /// поэтому <c>RootGrid.Background</c> должен быть пустым; иначе — сплошной фон темы.
    /// </summary>
    private static void SyncRootOwnership()
    {
        if (_rootGrid is null)
            return;

        if (OwnsMaterial)
            _rootGrid.Background = null;
        else
            WindowBackdropService.ApplySolidRootBackground(_rootGrid);
    }

    /// <summary>
    /// Повторное применение с задержкой: maximize/restore и активация приходят пачками,
    /// а 1px-толчок внутри SwcaBackdrop не бесплатный.
    /// </summary>
    public static void ScheduleReapply(int delayMs = 120)
    {
        if (!IsApplicable() || _window is null)
            return;

        var queue = _window.DispatcherQueue;
        _reapplyTimer ??= queue.CreateTimer();
        _reapplyTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _reapplyTimer.IsRepeating = false;
        _reapplyTimer.Tick -= OnReapplyTick;
        _reapplyTimer.Tick += OnReapplyTick;
        _reapplyTimer.Stop();
        _reapplyTimer.Start();
    }

    /// <summary>Снять SWCA-акрил с окна (выход из приложения/выключение материала).</summary>
    public static void Clear()
    {
        if (_hwnd == IntPtr.Zero)
            return;

        NativeHostInterop.ClearWin10WindowBackdrop(_hwnd);
        _lastAppliedKey = null;
        OwnsMaterial = false;
        SyncRootOwnership();
    }

    private static void OnReapplyTick(DispatcherQueueTimer sender, object args)
    {
        sender.Tick -= OnReapplyTick;
        sender.Stop();

        if (_window is null || !IsApplicable())
            return;

        // Ключ (тема|zoomed|режим) отсекает холостые применения после активации.
        // Но если на окне accent policy нет (частый случай на Win10: WinAppSDK её не ставит),
        // применяем независимо от ключа — иначе материал не появится никогда.
        var key = CurrentKey();
        if (string.Equals(_lastAppliedKey, key, StringComparison.Ordinal) && TryProbeAccent(out _))
            return;

        ApplyNow();
    }

    // Тинт active/inactive раздаёт сам SwcaBackdrop (Root\Active|Inactive), поэтому
    // переприменяем на любой активации — без разбора состояния.
    private static void OnWindowActivated(object? sender, WindowActivatedEventArgs e) =>
        ScheduleReapply(60);

    private static void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidSizeChange || args.DidPositionChange || args.DidVisibilityChange)
            ScheduleReapply();
    }

    private static IntPtr OnSubclassMessage(
        IntPtr hWnd,
        uint uMsg,
        IntPtr wParam,
        IntPtr lParam,
        UIntPtr uIdSubclass,
        UIntPtr dwRefData)
    {
        const uint WM_EXITSIZEMOVE = 0x0232;
        const uint WM_DPICHANGED = 0x02E0;
        const uint WM_SETTINGCHANGE = 0x001A;
        const uint WM_DWMCOLORIZATIONCOLORCHANGED = 0x0320;

        if (uMsg is WM_EXITSIZEMOVE or WM_DPICHANGED or WM_DWMCOLORIZATIONCOLORCHANGED)
            ScheduleReapply();

        // Живой ресайз (WM_ENTERSIZEMOVE..WM_EXITSIZEMOVE) намеренно не трогаем:
        // 1px-толчок внутри SwcaBackdrop дёргал бы окно на каждом кадре.
        if (uMsg == WM_SETTINGCHANGE)
            ScheduleReapply(200);

        return Win32WindowSubclass.CallDef(hWnd, uMsg, wParam, lParam);
    }

    /// <summary>Есть ли на окне accent policy (иначе применять надо всегда — это и есть случай 18363).</summary>
    private static bool TryProbeAccent(out NativeHostInterop.WindowBackdropProbe probe)
    {
        probe = default;
        if (_hwnd == IntPtr.Zero)
            return false;

        return NativeHostInterop.TryQueryWindowBackdropState(_hwnd, out probe)
            && probe.HasAccentPolicy != 0;
    }

    private static string CurrentKey()
    {
        var dark = AppThemeVisualResolver.ResolveIsDarkMode();
        var zoomed = _hwnd != IntPtr.Zero && IsZoomed(_hwnd);
        // В ключе — то, что реально меняет материал: режим (ET), тема (тинт), состояние окна.
        var profile = Win10BackdropProfile.Resolve(
            GlassSettingsRegistry.ReadWindowBackdrop().NormalizeForCurrentOs(),
            dark);
        return $"{(dark ? 1 : 0)}|{(zoomed ? 1 : 0)}|{profile.EffectType}|0x{profile.TintAbgr:X8}";
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr hwnd);
}
