using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using GlassUIStudio.Models;
using GlassUIStudio.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using System.Runtime.CompilerServices;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace GlassUIStudio;

public sealed partial class MainWindow : Window
{

    private void Trace_Click(object sender, RoutedEventArgs e) => _ = RunTraceAsync();

    // Низкоуровневый хук мыши запрещён документированным параметром
    // HKCU\Control Panel\Desktop\LowLevelHooksTimeout: при значении 1
    // Windows не успевает вызвать колбэк LL-хука (таймаут 1 мс) и сбрасывает
    // хук — прицеливание невозможно. Карточка зонда при этом заменяется
    // панелью с объяснением и кнопкой разрешения (ставит 1000).
    private bool IsMouseHookProhibited()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", writable: false);
            return key?.GetValue("LowLevelHooksTimeout") is int v && v <= 1;
        }
        catch (Exception ex)
        {
            StudioLog.Warn("low-level hooks timeout read failed: " + ex.Message);
            return false;
        }
    }

    private void RefreshHookBlockedState()
    {
        var blocked = IsMouseHookProhibited();
        ProbeManageContent.Visibility = blocked ? Visibility.Collapsed : Visibility.Visible;
        HookBlockedPanel.Visibility = blocked ? Visibility.Visible : Visibility.Collapsed;
        if (blocked)
            StudioLog.Warn("probe card blocked: LowLevelHooksTimeout=1 prohibits the mouse hook");
    }

    private void AllowHooks_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", writable: true);
            key?.SetValue("LowLevelHooksTimeout", 1000, RegistryValueKind.DWord);
            StudioLog.Info("low-level mouse hook allowed: LowLevelHooksTimeout=1000");
        }
        catch (Exception ex)
        {
            StudioLog.Warn("allow low-level hooks failed: " + ex.Message);
        }
        RefreshHookBlockedState();
    }

    private void AutoProbe_Toggled(object sender, RoutedEventArgs e)
    {
        // Парсер XAML ставит IsOn="True" внутри InitializeComponent —
        // до загрузки значений из реестра в конструкторе. Без guard'а
        // этот сейв затирал сохранённые опции дефолтами (true).
        // _syncingAutoProbe — программная синхронизация из ApplyAutoProbeForMode.
        if (!_probeOptionsReady || _syncingAutoProbe)
            return;
        _autoProbeChoice = AutoProbeToggle.IsOn;
        StudioAutoProbe.Save(_autoProbeChoice);
        _autoProbe = _autoProbeChoice;
        // Манипуляции физическим курсором при захвате цели (увод за
        // пределы элемента) — только в авто-режиме: в ручном студия
        // курсор не трогает, трасса собирается кнопкой.
        if (_probe is not null)
            _probe.MoveCursorAwayOnLock = _autoProbe;
        // При включённой авто-трассировке ручная кнопка не нужна: трасса
        // собирается автоматически при захвате цели.
        UpdateTraceButtonState();
        StudioLog.Info($"auto probe {(_autoProbe ? "on" : "off")}");
    }

    private void UnloadProbe_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_probeOptionsReady)
            return;
        _unloadProbeAfterTrace = UnloadProbeToggle.IsOn;
        _traceClient.UnloadAfterTrace = _unloadProbeAfterTrace;
        StudioProbeUnload.Save(_unloadProbeAfterTrace);
        StudioLog.Info($"unload probe after trace {(_unloadProbeAfterTrace ? "on" : "off")}");
    }

    private void ActivateWindow_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_probeOptionsReady)
            return;
        _activateWindowBeforeTrace = ActivateWindowToggle.IsOn;
        // Toggled срабатывает ещё внутри InitializeComponent (парсер ставит
        // IsOn из XAML), когда поле NumberBox ещё не создано — guard.
        if (ActivateWindowDwellBox is not null)
        {
            ActivateWindowDwellBox.IsEnabled = _activateWindowBeforeTrace;
            // Деактивация NumberBox прячет его значение: при повторном
            // включении восстанавливаем отображение из поля опции.
            if (_activateWindowBeforeTrace)
            {
                _syncingActivateWindow = true;
                ActivateWindowDwellBox.Value = _activateWindowDwellMs;
                _syncingActivateWindow = false;
            }
        }
        StudioActivateWindow.Save(_activateWindowBeforeTrace, _activateWindowDwellMs);
        if (_probe is not null)
            _probe.ActivateWindowOnDwell = _activateWindowBeforeTrace;
        StudioLog.Info($"activate window before trace {(_activateWindowBeforeTrace ? "on" : "off")} dwellMs={_activateWindowDwellMs}");
    }

    private void ActivateWindowDwell_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!_probeOptionsReady || _syncingActivateWindow || double.IsNaN(args.NewValue))
            return;
        _activateWindowDwellMs = (int)Math.Clamp(Math.Round(args.NewValue), 0, 10000);
        StudioActivateWindow.Save(_activateWindowBeforeTrace, _activateWindowDwellMs);
        if (_probe is not null)
            _probe.ActivateWindowDwellMs = _activateWindowDwellMs;
        StudioLog.Info($"activate window dwellMs={_activateWindowDwellMs}");
    }

    private bool ShowTraceAnalysisOverlay(string? text = null)
    {
        if (_traceAnalysisOverlayDepth++ > 0)
            return false;
        try
        {
            TraceAnalysisProgressText.Text = text ?? T("Trace_AnalysisRunning");
            TraceAnalysisProgressBar.Value = 0;
            TraceAnalysisProgressRing.IsActive = true;
            TraceAnalysisOverlay.Visibility = Visibility.Visible;
            return true;
        }
        catch (Exception ex)
        {
            // Оверлей — косметика поверх трассы: его сбой не должен её валить.
            StudioLog.Warn("trace analysis overlay show failed: " + ex.Message);
            return false;
        }
    }

    // Индикатор прогресса не должен валить трассу: COMException 0x8000FFFF
    // (E_UNEXPECTED) из RangeBase.set_Value при отключённом/не с того потока
    // вызове убивал сбор в RunTraceAsync (crash-лог 2026-12-26). Маршалим
    // на UI-поток, guard'им null и глотаем исключения с предупреждением.
    private void SetTraceAnalysisProgress(double value)
    {
        if (TraceAnalysisProgressBar is null)
            return;
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => SetTraceAnalysisProgress(value));
            return;
        }
        try
        {
            TraceAnalysisProgressBar.Value = Math.Clamp(value, 0, 100);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("trace progress update failed: " + ex.Message);
        }
    }

    private void HideTraceAnalysisOverlay()
    {
        if (_traceAnalysisOverlayDepth == 0 || --_traceAnalysisOverlayDepth > 0)
            return;
        try
        {
            TraceAnalysisProgressRing.IsActive = false;
            TraceAnalysisOverlay.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            StudioLog.Warn("trace analysis overlay hide failed: " + ex.Message);
        }
    }

    // Сбор трассы завершён (запись выключена; в ProbeTraceClient это
    // событие поднимается до стабильного ожидания, снапшота кольца и
    // разморозки мыши): студия выводится в foreground синхронно на
    // этом рабочем потоке зонда — без маршалинга в UI-поток и без
    // фоновой задачи.
    private void OnProbeTraceSnapshotReady()
    {
        ActivateStudioWindowBeforeAnalysis();
    }

    // Фоновая остановка зонда могла найти в кольце запись, дописанную
    // после снапшота. Клиент публикует исправленный анализ только для
    // актуального поколения; здесь перестраиваем ту же трассу с
    // исправленными данными на UI-потоке.
    private void OnProbeTraceCorrected(long generation, TraceAnalysisResult corrected)
    {
        if (generation != _activeProbeGeneration)
            return;
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (generation != _activeProbeGeneration)
                return;
            try
            {
                await RefreshTraceLog(corrected.Raw, activateStudioBeforeAnalysis: true);
                // Этап 2: исправленная трасса того же запуска — перезаписываем
                // черновик, сохранённый при сборе (поколение уже проверено выше).
                await ResaveCorrectedDraftAsync(corrected.Raw);
            }
            catch (Exception ex)
            {
                App.LogCrash("MainWindow.OnProbeTraceCorrected", ex);
            }
        });
    }

    // Этап 3: отпускание прицела = захват + трасса (ProbeService Locked).
    private async Task RunTraceAsync()
    {
        if (_traceAnalysisRunning)
            return;
        // Ручной режим: кнопка сама выбирает активацию / запись / стоп.
        if (IsCustomMode)
        {
            await RunCustomTraceButtonAsync(_selected);
            return;
        }
        if (_selected is null || !NativeMethods.IsWindow(_selected.Hwnd))
        {
            return;
        }
        var info = _selected;
        _traceAnalysisRunning = true;
        TraceButton.IsEnabled = false;
        if (ShowTraceAnalysisOverlay())
            SetTraceAnalysisProgress(5);
        StudioLog.Info($"trace requested pid={info.ProcessId} hwnd=0x{info.Hwnd.ToInt64():X} class={info.ClassName}");
        try
        {
            // Let the shroud and spinner render before native injection/stop.
            await Task.Yield();
            var progress = new Progress<double>(value =>
                SetTraceAnalysisProgress(10 + Math.Clamp(value, 0, 1) * 60));
            IReadOnlyList<TraceRawEntry> raw;
            IReadOnlyList<TraceEventInfo> events;
            // Платформа в процессе: трасса идёт только через PaintTrace (сессия).
            // Probe поверх неё не ставим: у Probe и GlassCore отдельные копии
            // Detours, и снятие не в обратном порядке восстанавливает чужие байты
            // (две копии Detours в цепочке портят вызовы, дамп 86976).
            // Признак платформы — только control-окно: GlassCore.dll после
            // probe-инжекта остаётся загруженной в процессе, но Engine не
            // запущен, и повторный зонд на неё безопасен (ApiProbe::Start
            // идемпотентен).
            var platformPresent = PlatformLauncher.HasControlWindow(info.ProcessId);
            StudioLog.Info($"trace branch={(platformPresent ? "session" : "probe")} pid={info.ProcessId}");
            ActivateTargetWindowBeforeTrace(info);
            if (platformPresent)
            {
                var sessionResult = await RunSessionTraceAsync(info, progress, _traceStimulusMode);
                if (sessionResult is null || sessionResult.Events.Count == 0)
                {
                    StudioLog.Warn("session trace empty; keeping previous trace list, Probe not injected (platform present)");
                    return;
                }
                events = sessionResult.Events;
                raw = sessionResult.Raw;
            }
            else
            {
                _activeProbeGeneration = -1;
                var result = await _traceClient.TraceAsync(info.ProcessId, info.ProcessArch, info.Hwnd, 3000,
                    CheckedApiFilterIds(), progress: progress, stimulus: _traceStimulusMode);
                if (!result.Ok)
                {
                    StudioLog.Warn("trace failed: " + result.Error);
                    return;
                }
                events = result.Events;
                raw = result.Raw ?? Array.Empty<TraceRawEntry>();
                // Фоновая остановка зонда ещё идёт: если её пост-проверка
                // найдёт дописанную запись, клиент пришлёт исправление
                // именно для этого поколения.
                _activeProbeGeneration = _traceClient.CurrentTraceGeneration;
            }

            // Этап 2: черновик свободного анализа — молча заменяет трассу
            // того же режима для этого окна. Сбой не ломает видимую трассу.
            await SaveCollectedTraceAsync(
                info, _traceStimulusMode, platformPresent ? "session" : "probe",
                raw, TraceLogTimeAnchor.Capture());

            // Сбор завершён, курсор зонда освобождён (мышь разблокирована
            // внутри ProbeTraceClient): студия в foreground сразу, не
            // дожидаясь проекции в RefreshTraceLog.
            ActivateStudioWindow("after trace collection");
            // RefreshTraceLog builds the plain projection on a worker and only
            // then applies it to XAML on this UI continuation.
            _currentTraceTargetPid = info.ProcessId;
            _currentTraceTargetHwnd = info.Hwnd.ToInt64();
            _currentTraceTargetClass = info.ClassName;
            SetTraceAnalysisProgress(78);
            await RefreshTraceLog(raw, activateStudioBeforeAnalysis: !platformPresent);
            SetTraceAnalysisProgress(96);
            StudioLog.Info($"trace result: events={events.Count} " +
                           string.Join("; ", events.Select(x => $"{x.Api}<-{x.Caller} x{x.Count}")));
            SetTraceAnalysisProgress(100);
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.RunTraceAsync", ex);
            StudioLog.Warn("trace failed: " + ex);
        }
        finally
        {
            HideTraceAnalysisOverlay();
            // Курсор освобождён и при неудачном сборе: студия возвращается
            // в foreground (на успешном пути выше — no-op, уже активна).
            ActivateStudioWindow("after trace collection");
            _traceAnalysisRunning = false;
            UpdateTraceButtonState();
        }
    }

    private int[]? _lastTraceDbg;
    private TraceLogTimeAnchor? _traceLogTimeAnchor;


    // Сессионная трасса через PaintTrace: цель в секцию, старт, перерисовка,
    // пауза на запись кольца, стоп. Возвращает null при отказе сессии.
    private async Task<TraceAnalysisResult?> RunSessionTraceAsync(WindowElement info, IProgress<double>? progress = null,
        TraceStimulusMode stimulus = TraceStimulusMode.Default)
    {
        // Сессионная трасса заменяет пробную на экране: фоновое исправление
        // пробного снапшота больше не должно перестраивать дерево.
        _activeProbeGeneration = -1;
        PatchSessionClient? session = null;
        var ownSession = false;
        var mouseBlocked = false;
        try
        {
            session = new PatchSessionClient(info.ProcessId);
            ownSession = true;
        }
        catch (Exception ex)
        {
            StudioLog.Warn("session trace: client failed: " + ex.Message);
            return null;
        }
        try
        {
            session.SetTraceTarget(info.Hwnd);
            session.ResetTraceDbg();
            // Блокировка движения — на время активации зонда (StartTrace) и
            // сбора при любом режиме: физический курсор уже уведён в LockAt,
            // движение не должно завести цель в hover/скролл-состояние посреди
            // трассы. Снимается после окна сбора (finally — при сбоях старта).
            _probe.SetMouseMoveBlocked(true);
            mouseBlocked = true;
            StudioLog.Info($"session trace: client ready pid={info.ProcessId}, starting");
            progress?.Report(0.05);
            var (traceStarted, traceError) = await session.StartTraceAsync();
            StudioLog.Info($"session trace: start returned ok={traceStarted} error=\"{traceError}\"");
            if (!traceStarted)
            {
                StudioLog.Warn("session trace start failed: " + traceError);
                return null;
            }
            progress?.Report(0.20);
            IntPtr hoverHit = IntPtr.Zero;
            TraceStimulus.ScrollState? scrollSave = null;
            // Тип задан явно: условное выражение с null не должно зависеть
            // от вывода типа.
            StimulusTarget? hoverTarget = stimulus == TraceStimulusMode.Hover
                ? StimulusTarget.Read(info.Hwnd)
                : null;
            if (stimulus == TraceStimulusMode.Hover)
            {
                // Уход (S3) — до settle: fade-out уходит в тишину, а не в трассу.
                HoverStimulus.Prepare(hoverTarget!);
                // Settle как на probe-пути: дать уже идущей hover-
                // анимации завершиться и сбросить кольцо, чтобы её
                // закрыватели CompatDC не попали в голову трассы без
                // открывателей.
                var settleStart = Environment.TickCount64;
                await TraceStimulus.WaitForQuietAsync(() => session!.TraceCountRaw,
                    TraceStimulus.HoverSettleQuietMs, TraceStimulus.HoverSettleTimeoutMs);
                session.SetTraceEnabled(false);
                session.ResetTraceRing();
                session.ResetTraceDbg();
                session.SetTraceEnabled(true);
                StudioLog.Info($"session trace stimulus=hover settleMs={Environment.TickCount64 - settleStart}");
            }
            var stimulusStart = Environment.TickCount64;
            switch (stimulus)
            {
                case TraceStimulusMode.Hover:
                {
                    // Тот же планировщик, что и на пробном пути: тип элемента
                    // решает точки, лестница проверяет кольцо, sweep последний.
                    var hover = await Task.Run(
                        () => HoverStimulus.Run(hoverTarget!, () => session!.TraceCountRaw, CancellationToken.None));
                    hoverHit = hover.Hit;
                    StudioLog.Info($"session trace stimulus=hover class={hoverTarget!.ClassName} " +
                                   $"type={hover.Class} strategy={hover.Kind} attempts={hover.Attempts} " +
                                   $"point=({hover.X},{hover.Y}) recs={hover.Records} sweep={(hover.Sweep ? 1 : 0)}" +
                                   (hover.Note.Length > 0 ? $" note={hover.Note}" : "") +
                                   $" hit=0x{hoverHit.ToInt64():X}");
                    // Стимула не было (композиция или пустой прямоугольник):
                    // откат на перерисовку, как в Default, — иначе трасса
                    // осталась бы пустой без объяснения.
                    if (hover.Kind == "none")
                    {
                        WindowProbe.Repaint(info.Hwnd);
                        var hoverRoot = NativeMethods.GetAncestor(info.Hwnd, NativeMethods.GA_ROOT);
                        if (hoverRoot != IntPtr.Zero && hoverRoot != info.Hwnd)
                            WindowProbe.Repaint(hoverRoot);
                    }
                    break;
                }
                case TraceStimulusMode.Select:
                    hoverHit = TraceStimulus.SendSelect(info.Hwnd);
                    StudioLog.Info($"session trace stimulus=select hit=0x{hoverHit.ToInt64():X}");
                    break;
                case TraceStimulusMode.Scroll:
                    scrollSave = TraceStimulus.SendScroll(info.Hwnd);
                    StudioLog.Info($"session trace stimulus=scroll saved={(scrollSave is null ? "none" : $"owner=0x{scrollSave.Owner.ToInt64():X} vert={scrollSave.VertPos} horz={scrollSave.HorzPos}")}");
                    break;
                default:
                    WindowProbe.Repaint(info.Hwnd);
                    var root = NativeMethods.GetAncestor(info.Hwnd, NativeMethods.GA_ROOT);
                    if (root != IntPtr.Zero && root != info.Hwnd)
                        WindowProbe.Repaint(root);
                    break;
            }
            // Фиксированная пауза пропускала медленный paint: ждём первую
            // запись кольца (до 2.5 с), затем короткий хвост на докраску.
            // Hover: хвост — не фикс, а ожидание конца анимации элемента
            // (минимум HoverMinimumMs от стимула и HoverQuietMs тишины
            // кольца), иначе запись оборвётся посреди fade-анимации и
            // оставит открыватели CompatDC без закрывателей.
            for (var waited = 0; waited < 2500 && session.TraceCountRaw <= 0; waited += 50)
                await Task.Delay(50);
            if (stimulus == TraceStimulusMode.Hover)
            {
                await TraceStimulus.WaitForQuietAsync(() => session!.TraceCountRaw,
                    TraceStimulus.HoverQuietMs, 6000,
                    startTick64: stimulusStart, minimumElapsedMs: TraceStimulus.HoverMinimumMs);
            }
            else
            {
                await Task.Delay(300);
            }
            progress?.Report(0.35);
            StudioLog.Info($"session trace: before stop count={session.TraceCountRaw} " +
                           $"head={session.TraceHeadRaw} enabled={session.TraceEnabledRaw}");

            // Capture first, then issue the platform stop command. A detour
            // may still be finishing a record, so verify the ring metadata
            // after stop and recapture if it changed during the first copy.
            session.SetTraceEnabled(false);
            if (mouseBlocked)
            {
                _probe.SetMouseMoveBlocked(false);
                mouseBlocked = false;
            }
            var snapshot = await Task.Run(() => session!.CaptureTraceSnapshot());
            // Восстановление состояния цели после синтетического стимула:
            // запись уже выключена, восстановительные перерисовки в трассу
            // не попадают.
            if (stimulus == TraceStimulusMode.Hover && hoverHit != IntPtr.Zero)
                await Task.Run(() => TraceStimulus.RestoreHover(hoverHit));
            else if (stimulus == TraceStimulusMode.Select && hoverHit != IntPtr.Zero)
                await Task.Run(() => TraceStimulus.RestoreSelect(hoverHit));
            else if (stimulus == TraceStimulusMode.Scroll && scrollSave is not null)
                await Task.Run(() => TraceStimulus.RestoreScroll(scrollSave));
            progress?.Report(0.40);
            var (traceStopped, traceStopError) = await session.StopTraceWithResultAsync();
            progress?.Report(0.55);
            if (!traceStopped)
                StudioLog.Warn($"session trace: stop failed: {traceStopError}; reading the retained ring for diagnostics");
            if (snapshot.Head != snapshot.Total ||
                snapshot.Head != session.TraceHeadRaw || snapshot.Total != session.TraceCountRaw)
                snapshot = await Task.Run(() => session!.CaptureTraceSnapshot());
            progress?.Report(0.65);
            StudioLog.Info("session trace: stopped, analyzing snapshot");
            var analysis = await Task.Run(() => session!.AnalyzeTraceSnapshot(info.ProcessId, snapshot));
            _lastTraceDbg = analysis.DebugValues;
            progress?.Report(0.90);
            StudioLog.Info($"session trace: after read count={session.TraceCountRaw} " +
                           $"head={session.TraceHeadRaw} raw={analysis.Raw.Count} " +
                           $"dbg=[{string.Join(",", _lastTraceDbg)}]");
            return analysis;
        }
        finally
        {
            if (mouseBlocked)
                _probe.SetMouseMoveBlocked(false);
            if (ownSession)
                session?.Dispose();
        }
    }
}
