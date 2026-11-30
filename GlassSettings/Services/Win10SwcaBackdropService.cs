using GlassSettings.Core.Platform;
using GlassSettings.Core.Registry;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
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
    private static IntPtr _hwnd;
    private static Win32WindowSubclass.Proc? _subclassProc;
    private static IntPtr _subclassFn;
    private static DispatcherQueueTimer? _reapplyTimer;
    private static bool _attached;
    private static string? _lastAppliedKey;

    /// <summary>Нужен ли SWCA-путь: Win10 и есть штатный материал (иначе действует solid-подложка).</summary>
    public static bool IsApplicable() =>
        !WindowsOsHelper.IsWindows11OrGreater() && GlassWindowBackdrop.IsAnyMaterialSupported();

    /// <summary>Подписка на события окна. Идемпотентно; снимается в <see cref="Detach"/>.</summary>
    public static void Attach(Window window)
    {
        if (!IsApplicable())
            return;

        _window = window;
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
        _hwnd = IntPtr.Zero;
        _window = null;
    }

    /// <summary>Применить сразу (окно уже видно и активно). false — окно не подошло.</summary>
    public static bool ApplyNow()
    {
        if (!IsApplicable() || _hwnd == IntPtr.Zero || _window is null)
            return false;

        var hwnd = WindowNative.GetWindowHandle(_window);
        if (hwnd == IntPtr.Zero)
            return false;

        var dark = AppThemeVisualResolver.ResolveIsDarkMode();
        if (!NativeHostInterop.TryApplyWin10WindowBackdrop(hwnd, dark))
            return false;

        _lastAppliedKey = CurrentKey();
        WindowBackdropDiagnostics.Trace(_window, $"win10-swca:apply dark={(dark ? 1 : 0)}");
        return true;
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
        if (string.Equals(_lastAppliedKey, key, StringComparison.Ordinal) && HasAccentPolicy())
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

    private static bool HasAccentPolicy()
    {
        if (_hwnd == IntPtr.Zero)
            return false;

        return NativeHostInterop.TryQueryWindowBackdropState(_hwnd, out var probe)
            && probe.HasAccentPolicy != 0;
    }

    private static string CurrentKey()
    {
        var dark = AppThemeVisualResolver.ResolveIsDarkMode();
        var zoomed = _hwnd != IntPtr.Zero && IsZoomed(_hwnd);
        return $"{(dark ? 1 : 0)}|{(zoomed ? 1 : 0)}|{GlassSettingsRegistry.ReadWindowBackdrop()}";
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr hwnd);
}
