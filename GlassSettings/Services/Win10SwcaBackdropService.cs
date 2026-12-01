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
/// <para>
/// Против лавины переприменений (окно «висит» на заставке) стоят четыре заслонки:
/// 1. применение идемпотентно по ключу тема + zoomed + режим + тинт;
/// 2. события окна включаются лишь после показа shell — <see cref="EnableWindowEvents"/>;
/// 3. изменения окна игнорируются 400 мс после нашего же 1px-толчка — <c>_suppressUntil</c>;
/// 4. не больше 4 переприменений в секунду и лог только при смене состояния.
/// Без этого получалась петля «применение -> DidSizeChange -> переприменение».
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
    private static string? _lastLoggedKey;

    /// <summary>
    /// События окна учитываются только после показа shell. На заставке идёт построение дерева:
    /// любое переприменение там бессмысленно (материал уже стоит) и опасно — см. <see cref="_suppressUntil"/>.
    /// </summary>
    private static bool _eventsEnabled;

    /// <summary>
    /// До какого момента игнорировать изменения окна: их причина — наш же 1px-толчок внутри
    /// <c>SwcaBackdrop</c> (пересборка accent). Без этого получалась петля
    /// «применение → толчок → DidSizeChange → переприменение» — окно не отвечало.
    /// </summary>
    private static long _suppressUntil;

    /// <summary>Метки последних применений: не чаще одного раза в 150 мс и не более 4 в секунду.</summary>
    private static readonly Queue<long> RecentApplies = new();

    /// <summary>Защита от реентерабельности: применение идёт с UI-потока и двигает окно.</summary>
    private static bool _applying;

    /// <summary>Однократный досыл материала после кадра (акрил Win10 инициализируется на ресайзе).</summary>
    private static bool _reassertPending;

    /// <summary>
    /// До какого момента обычный путь не трогает accent: на экране диагностический эталон
    /// (<see cref="NativeHostInterop.TryApplyWin10RawAccent"/>). Только для сборки Debug и только
    /// по явному вызову из диагностики.
    /// </summary>
    private static long _rawFreezeUntil;

    private static long NowMs => Environment.TickCount64;

    /// <summary>
    /// Материал окна сейчас должен быть в кадре. Пока это так, <c>RootGrid.Background</c>
    /// держит этот сервис: <c>null</c> — чтобы XAML не заливал клиент, иначе материал не виден.
    /// <para>
    /// С 8c12d79 значение считается здесь, но реально материал ставит композитор, и на 18363
    /// accent policy САМА не рисует ничего (шейдер акрила не собирается — журнал 6: ET3 и ET4
    /// одинаковы). Поэтому «владеем» производное от живого контроллера WinUI
    /// (<see cref="GlassWindowBackdrop.HasLiveController"/>): если контроллер отказал, прозрачный
    /// корень дал бы «дырку» в desktop, и фон обязан остаться сплошным.
    /// </para>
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

        // Accent policy живёт на HWND и умирает вместе с окном, поэтому на выходе её не снимаем:
        // лишний вызов показал бы «пустое» окно под шторой в последние ~100 мс жизни процесса.
        _reapplyTimer?.Stop();
        _reapplyTimer = null;
        _lastAppliedKey = null;
        _lastLoggedKey = null;
        _eventsEnabled = false;
        _reassertPending = false;
        RecentApplies.Clear();
        OwnsMaterial = false;
        _rootGrid = null;
        _hwnd = IntPtr.Zero;
        _window = null;
    }

    /// <summary>
    /// Применить материал к уже показанному окну (заставка или shell). Повтор при том же
    /// ключе (тема/zoomed/режим/тинт) не делается никогда: каждое применение — это реальный
    /// 1px <c>SetWindowPos</c> внутри <c>SwcaBackdrop</c>, а их лавина вешала окно на заставке.
    /// Явная смена режима/темы меняет ключ, поэтому проходит сама.
    /// </summary>
    public static bool ApplyNow()
    {
        if (!IsApplicable() || _hwnd == IntPtr.Zero || _window is null)
            return false;

        // Диагностический эталон (DescribeRawAccentProbe) ставит accent напрямую, без нашего
        // blur-rect/толчка. Пока он «на экране», обычный путь не должен его перебивать —
        // иначе проверить эталон невозможно.
        if (NowMs < _rawFreezeUntil)
            return false;

        // Реентерабельность: применение двигает окно (1px-толчок), и синхронные события
        // (AppWindow.Changed, WM_SIZE) могли вернуться сюда же.
        if (_applying)
            return false;

        // Идемпотентность: тот же материал при том же ключе повторять нечего — 1px-толчок
        // внутри SwcaBackdrop это реальный SetWindowPos, на пачке вызовов окно «висит».
        var currentKey = CurrentKey();
        if (string.Equals(_lastAppliedKey, currentKey, StringComparison.Ordinal))
            return false;

        // Последняя линия обороны: не больше 4 применений в секунду. Считаем только реальные
        // вызовы, поэтому проверка стоит после дешёвых отсечек по ключу.
        var now = NowMs;
        while (RecentApplies.Count > 0 && now - RecentApplies.Peek() > 1000)
            RecentApplies.Dequeue();
        if (RecentApplies.Count >= 4)
            return false;
        RecentApplies.Enqueue(now);

        var hwnd = WindowNative.GetWindowHandle(_window);
        if (hwnd == IntPtr.Zero)
            return false;

        var dark = AppThemeVisualResolver.ResolveIsDarkMode();
        // Материал окна GS — свой профиль (ET 3/4 + тинт по теме), а не Root\Active|Inactive:
        // политика обоев не должна ни отключать, ни перекрашивать поверхность настроек.
        var profile = Win10BackdropProfile.Resolve(
            GlassSettingsRegistry.ReadWindowBackdrop().NormalizeForCurrentOs(),
            dark);

        // «Системный» на Win10 — это отсутствие материала, а не ещё один акрил: снимаем accent
        // policy и отдаём окно дефолтному системному фону (On = false, сплошная кисть ниже).
        // Раньше сюда приходил ET5, поэтому пункт «Системный» визуально дублировал «Акрил».
        if (profile.IsNone)
            return ApplyNone(hwnd, currentKey);

        // КАНАЛ WCA ОДИН. WinAppSDK держит host backdrop окна через ту же WCA_ACCENT_POLICY (19)
        // (план §2 п.4), поэтому наше SetWindowCompositionAttribute затирает материал
        // контроллера и переводит его в Fallback: в кадре оказывается непрозрачный
        // FallbackColor (#F3F3F3 в светлой / #202020 в тёмной). В журнале 7 это видно по времени
        // (`backdrop:mode=Blur` +127191 → наш accent +127274) и по `pix` (l=225 / l=47 при
        // контрастных обоях). Поэтому при живом контроллере accent policy не трогаем вообще:
        // режим «Акрил» целиком ведёт контроллер.
        if ((_window?.SystemBackdrop as GlassWindowBackdrop)?.HasLiveController == true)
        {
            // Контроллер мог только что подключиться (смена режима) — состояние публикуем.
            OwnsMaterial = true;
            SyncRootOwnership();
            _lastAppliedKey = currentKey;
            if (!string.Equals(_lastLoggedKey, "controller|" + currentKey, StringComparison.Ordinal))
            {
                _lastLoggedKey = "controller|" + currentKey;
                WindowBackdropDiagnostics.Trace(
                    _window,
                    $"win10-swca:controller-owns accent=untouched dark={(dark ? 1 : 0)} "
                    + $"et={profile.EffectType} wants=0x{profile.TintAbgr:X8} owns=1 "
                    + WindowBackdropDiagnostics.DescribeRootBackground(_rootGrid));
            }

            return true;
        }

        // 1px-толчок внутри SwcaBackdrop придёт к нам как DidSizeChange/WM_SIZE: на это время
        // изменения окна игнорируются, иначе получается бесконечная петля переприменений.
        // Подавление снимается по таймеру, а не сразу: события приходят и после возврата
        // размера (асинхронная доставка WM_SIZE / AppWindow.Changed).
        _applying = true;
        _suppressUntil = NowMs + 400;
        var applied = false;
        try
        {
            applied = NativeHostInterop.TryApplyWin10WindowBackdrop(
                hwnd, dark, profile.EffectType, profile.TintAbgr);
        }
        finally
        {
            _applying = false;
        }

        if (!applied)
        {
            // Ключ не фиксируем: материал не встал, значит следующий сигнал должен попробовать снова
            // (иначе одна неудача на старте глушит материал до смены темы/режима).
            _lastAppliedKey = null;
            return false;
        }

        _lastAppliedKey = currentKey;
        var hasAccent = TryProbeAccent(out var probe);
        // «Владеем» = материал реально есть в кадре, а не «accent, возможно, стоит».
        // На 18363 GWCA отвечает err=87, поэтому прежняя формула (!hasAccent → владеем) снимала
        // сплошной фон даже когда материал не рисовался, и окно оставалось с ровным тинтом.
        // Источник правды — живой контроллер WinUI (Desktop Acrylic).
        // Смена режима пересобирает контроллер (WindowBackdropService.ApplyModeFromRegistry
        // вызывает TryApplyMode ДО этого метода) — OwnsMaterial читается заново, а не по кэшу.
        OwnsMaterial = (_window?.SystemBackdrop as GlassWindowBackdrop)?.HasLiveController == true;
        SyncRootOwnership();
        // Журнал переприменений — лавина в файл лога. Печатаем только смену состояния.
        var logKey = $"{dark}|{profile.EffectType}|{profile.TintAbgr:X8}|{OwnsMaterial}"
            + (hasAccent ? $"|{probe.AccentState}|{probe.AccentFlags:X}|{probe.GradientAbgr:X8}" : "|nopolicy");
        if (string.Equals(_lastLoggedKey, logKey, StringComparison.Ordinal))
            return true;

        _lastLoggedKey = logKey;
        var bg = WindowBackdropDiagnostics.DescribeRootBackground(_rootGrid);
        WindowBackdropDiagnostics.Trace(
            _window,
            hasAccent
                ? $"win10-swca:apply primed=1 dark={(dark ? 1 : 0)} et={profile.EffectType} "
                    + $"accent={probe.AccentState}/0x{probe.AccentFlags:X} tint=0x{probe.GradientAbgr:X8} "
                    + $"want=0x{profile.TintAbgr:X8} owns={(OwnsMaterial ? 1 : 0)} {bg}"
                : $"win10-swca:apply primed=1 dark={(dark ? 1 : 0)} et={profile.EffectType} accent=nopolicy "
                    + $"want=0x{profile.TintAbgr:X8} owns={(OwnsMaterial ? 1 : 0)} {bg}");
        return true;
    }

    /// <summary>
    /// Режим «Системный»: снять accent policy с окна и показать дефолтный системный фон.
    /// Идемпотентно по тому же ключу — повторные события окна ничего не делают.
    /// </summary>
    private static bool ApplyNone(IntPtr hwnd, string key)
    {
        if (string.Equals(_lastAppliedKey, key, StringComparison.Ordinal))
            return false;

        _applying = true;
        _suppressUntil = NowMs + 400;
        try
        {
            NativeHostInterop.ClearWin10WindowBackdrop(hwnd);
        }
        finally
        {
            _applying = false;
        }

        _lastAppliedKey = key;
        OwnsMaterial = false;
        SyncRootOwnership();

        var bg = WindowBackdropDiagnostics.DescribeRootBackground(_rootGrid);
        if (!string.Equals(_lastLoggedKey, "none|" + bg, StringComparison.Ordinal))
        {
            _lastLoggedKey = "none|" + bg;
            WindowBackdropDiagnostics.Trace(
                _window,
                $"win10-swca:none off=1 owns=0 {bg} "
                + $"theme={(AppThemeVisualResolver.ResolveIsDarkMode() ? "dark" : "light")}");
        }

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

        // Материала нет (контроллер не встал): сплошной фон. Прозрачный корень без материала —
        // это «дырка» в desktop, что хуже плотного окна.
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

    /// <summary>
    /// Заморозить обычный путь на <paramref name="ms"/>, чтобы диагностический эталон акрила
    /// остался на экране. Вызывается только диагностикой.
    /// </summary>
    public static void FreezeForDiagnostics(int ms)
    {
        _rawFreezeUntil = NowMs + Math.Max(0, ms);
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

        // На заставке события окна не обрабатываются, но явный досыл материала — да.
        if (!_eventsEnabled && !_reassertPending)
            return;

        if (NowMs < _suppressUntil)
        {
            // Досыл откладываем, а не теряем: толчок мог ещё не осесть.
            if (_reassertPending)
                ScheduleReapply(200);
            return;
        }

        if (_reassertPending)
        {
            // Досыл = «сделать ещё раз при том же ключе»: пересборка accent на уже отрисованном окне.
            // Для «Системного» повтор бессмысленен (снимать нечего), но и вреден: ApplyNone
            // увидел бы тот же ключ и не тронул состояние — поэтому сбрасываем ключ только когда
            // материал должен быть.
            _reassertPending = false;
            if (!Win10BackdropProfile.IsNoneMode())
                _lastAppliedKey = null;
        }

        // Ключ (тема|zoomed|режим|тинт) и частоту проверяет ApplyNow. Раньше здесь стояла ещё
        // проверка через GetWindowCompositionAttribute, но на Win10 18363 она отвечает ошибкой,
        // из-за чего dedup не срабатывал и каждое событие окна давало новое применение.
        ApplyNow();
    }

    /// <summary>Разрешить события окна: вызывается при показе shell, после построения дерева.</summary>
    public static void EnableWindowEvents()
    {
        _eventsEnabled = true;
        // Материал ставился под заставку; shell мог сменить тему/режим — сверяемся один раз.
        ScheduleReapply(120);
    }

    /// <summary>
    /// Дослать материал после кадра: на Win10 акрил иногда не проявляется, пока окно не
    /// переживёт изменение размера (шейдер <c>CAccentAcrylicBlurBehind</c> инициализируется
    /// на первом изменении размера). Один досыл после кадра, с подавлением само-событий.
    /// </summary>
    public static void ReassertAfterFrame()
    {
        if (!IsApplicable() || _window is null)
            return;

        _reassertPending = true;
        ScheduleReapply(150);
    }

    // Тинт active/inactive раздаёт сам SwcaBackdrop (Root\Active|Inactive), поэтому
    // переприменяем на любой активации — без разбора состояния.
    private static void OnWindowActivated(object? sender, WindowActivatedEventArgs e)
    {
        if (!_eventsEnabled)
            return;

        ScheduleReapply(60);
    }

    private static void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!_eventsEnabled)
            return;

        // Наша собственная пересборка accent двигает окно на 1px: это не повод применять снова.
        if (NowMs < _suppressUntil)
            return;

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

        if (NowMs < _suppressUntil)
            return Win32WindowSubclass.CallDef(hWnd, uMsg, wParam, lParam);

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
