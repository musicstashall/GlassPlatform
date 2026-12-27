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

    // ── Копирование параметров таблиц ─────────────────────────────────────
    // Выделение текста — нативное для TextBlock с IsTextSelectionEnabled:
    // двойной клик выбирает слово, протяжка с зажатой кнопкой — диапазон.
    // Копирование: Ctrl+C (PreviewKeyDown списка — детерминированно, в
    // отличие от плавающего поведения встроенного копирования TextBlock)
    // или пункт «Копировать» контекстного меню ячейки. Без выделения меню
    // копирует полный текст ячейки.
    private void ParamList_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.C)
            return;
        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        if ((ctrl & Windows.UI.Core.CoreVirtualKeyStates.Down) == 0)
            return;
        if (FindSelectedParamText(sender as DependencyObject) is { } textBlock)
        {
            CopyParamText(textBlock);
            e.Handled = true;
        }
    }

    private void ParamList_ContextRequested(object sender, ContextRequestedEventArgs e)
    {
        if (FindParamTextBlock(e.OriginalSource as DependencyObject) is not { } textBlock)
            return;
        var item = new MenuFlyoutItem { Text = "Копировать", Tag = textBlock };
        item.Click += CopyParamMenuItem_Click;
        var flyout = new MenuFlyout();
        flyout.Items.Add(item);
        // WASDK 2.1: позиция — TryGetPosition (как в GlassSettings), прямого
        // GetPosition у ContextRequestedEventArgs в этой проекции нет.
        if (e.TryGetPosition(textBlock, out var position))
            flyout.ShowAt(textBlock, position);
        else
            flyout.ShowAt(textBlock);
        e.Handled = true;
    }

    private void CopyParamMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: TextBlock textBlock })
            CopyParamText(textBlock);
    }

    private static void CopyParamText(TextBlock textBlock)
    {
        var text = !string.IsNullOrEmpty(textBlock.SelectedText) ? textBlock.SelectedText : textBlock.Text;
        if (string.IsNullOrEmpty(text))
            return;
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
    }

    private static TextBlock? FindParamTextBlock(DependencyObject? source)
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is TextBlock textBlock)
                return textBlock;
        }
        return null;
    }

    private static TextBlock? FindSelectedParamText(DependencyObject? root)
    {
        if (root is null)
            return null;
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is TextBlock textBlock && !string.IsNullOrEmpty(textBlock.SelectedText))
                return textBlock;
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return null;
    }

    private static List<CallParamRow> BuildElementParamRows(WindowElement info)
    {
        var rect = info.HighlightRect;
        var rows = new List<CallParamRow>
        {
            new() { Name = "Class name", Value = info.ClassName },
            new() { Name = "HWND", Value = "0x" + info.Hwnd.ToInt64().ToString("X") },
            new() { Name = "Size", Value = $"{info.Rect.Width} × {info.Rect.Height}" },
            new() { Name = "Position", Value = $"{info.Rect.Left}, {info.Rect.Top}" },
            new() { Name = "Screen coordinates",
                    Value = $"{rect.Left}, {rect.Top}, {rect.Right}, {rect.Bottom}" },
            new() { Name = "Window text", Value = string.IsNullOrWhiteSpace(info.Title) ? "—" : info.Title },
            new() { Name = "Process",
                    Value = $"{info.ExeName} · {info.ProcessArch} · PID {info.ProcessId}" },
            // Стиль и расширенный стиль — строки самой таблицы (захардкоженные
            // английские имена), а не повторяющие их записи под таблицей.
            new() { Name = "Style", Value = FormatStyleValue(info.Style, WsStyleBits) },
            new() { Name = "ExStyle", Value = FormatStyleValue(ExStyleOf(info.Hwnd), WsExStyleBits) },
        };
        for (var i = 0; i < rows.Count; i++)
            rows[i].IsAltRow = i % 2 == 1;
        return rows;
    }

    private static uint ExStyleOf(IntPtr hwnd)
    {
        try { return unchecked((uint)NativeMethods.GetWindowLong32(hwnd, NativeMethods.GWL_EXSTYLE)); }
        catch { return 0; /* окно закрылось */ }
    }

    // Значение строки стиля: hex-маска и расшифровка известных битов одним
    // списком через « | » — длинная строка живёт в таблице с горизонтальной
    // прокруткой, а не чипами под ней.
    private static string FormatStyleValue(uint style, (uint Bit, string Name)[] bits)
    {
        var names = new List<string>();
        foreach (var (bit, name) in bits)
        {
            if ((style & bit) != 0)
                names.Add(name);
        }
        var hex = "0x" + style.ToString("X8");
        return names.Count == 0 ? hex : hex + " (" + string.Join(" | ", names) + ")";
    }

    private void UpdateElementCard(WindowElement info)
    {
        // Карточка — только таблица параметров, включая строки Style/ExStyle;
        // дублирующих записей (мета, прямоугольник, чипы стилей) под ней нет.
        ElementTitleText.Text = T("Element_Title");
        ElementParamsList.Items.Clear();
        foreach (var row in BuildElementParamRows(info))
            ElementParamsList.Items.Add(row);
        RefreshPlatformToggle();
        RefreshWhyNot(info);
    }

    private static readonly (uint Bit, string Name)[] WsStyleBits =
    [
        (0x80000000, "WS_POPUP"), (0x40000000, "WS_CHILD"), (0x10000000, "WS_VISIBLE"),
        (0x2000000, "WS_CLIPCHILDREN"), (0x4000000, "WS_CLIPSIBLINGS"), (0x8000000, "WS_DISABLED"),
        (0xC00000, "WS_CAPTION"), (0x800000, "WS_BORDER"), (0x400000, "WS_DLGFRAME"),
        (0x100000, "WS_HSCROLL"), (0x200000, "WS_VSCROLL"), (0x80000, "WS_SYSMENU"),
        (0x40000, "WS_THICKFRAME"), (0x20000, "WS_MINIMIZEBOX"), (0x10000, "WS_MAXIMIZEBOX"),
    ];

    private static readonly (uint Bit, string Name)[] WsExStyleBits =
    [
        (0x00000008, "WS_EX_TOPMOST"), (0x00000020, "WS_EX_TRANSPARENT"),
        (0x00000080, "WS_EX_TOOLWINDOW"), (0x00080000, "WS_EX_LAYERED"),
        (0x08000000, "WS_EX_NOACTIVATE"), (0x00000100, "WS_EX_CLIENTEDGE"),
        (0x00000200, "WS_EX_STATICEDGE"), (0x00000800, "WS_EX_WINDOWEDGE"),
        (0x00004000, "WS_EX_DOCKED"), (0x00008000, "WS_EX_PALETTEWINDOW"),
        (0x00010000, "WS_EX_APPWINDOW"), (0x00080000, "WS_EX_COMPOSITED"),
        (0x00200000, "WS_EX_NOREDIRECTIONBITMAP"),
    ];

    private void ClearElementCard()
    {
        ElementParamsList.Items.Clear();
        ElementParamsList.Items.Add(new CallParamRow
        {
            Name = "Class name",
            Value = "No element selected",
        });
    }

    // ── «Почему не действует» ────────────────────────────────────────────────
    // Причина определяется снимком состояния процесса (ProcessStateQuery):
    // не подключён / не Full / повышен / класс заблокирован / конфликт правил.
    // Показываем одну строку и одну кнопку действия под конкретную причину.

    private void RefreshWhyNot(WindowElement info)
    {
        var serial = ++_whyQuerySerial;
        _processState = null;
        _whyAction = "";
        WhyText.Visibility = Visibility.Collapsed;
        WhyActionButton.Visibility = Visibility.Collapsed;
        _ = Task.Run(() =>
        {
            ProcessStateInfo? state = null;
            try
            {
                state = ProcessStateQuery.Query(info);
            }
            catch (Exception ex)
            {
                StudioLog.Info($"WhyNot query failed for {info.ExeName}: {ex.Message}");
            }
            DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    ApplyWhyNot(info, serial, state);
                }
                catch (Exception ex)
                {
                    App.LogCrash("MainWindow.ApplyWhyNot", ex);
                    StudioLog.Error("ApplyWhyNot failed: " + ex);
                }
            });
        });
    }

    private void ApplyWhyNot(WindowElement info, int serial, ProcessStateInfo? state)
    {
        if (serial != _whyQuerySerial || _selected is null || _selected.Hwnd != info.Hwnd)
            return;
        _processState = state;
        TargetPillText.Text = state is null
            ? info.ExeName + " · " + info.ProcessArch
            : info.ExeName + " · " + info.ProcessArch + " · " + WhyModeName(state.Mode);

        string? text = null;
        string? button = null;
        var action = "";
        if (state is null)
        {
            if (!WindowProbe.MatchesStudioArch(info.Hwnd))
            {
                text = T("Why_ArchMismatch");
            }
            else
            {
                text = F("Why_NotAttachedFormat", info.ExeName);
                button = T("Why_BtnEnableFull");
                action = "enableFull";
            }
        }
        else if (state.Has(ProcessStateInfo.FlagInBlockList))
        {
            // Платформа отказывает во внедрении этому exe (BlockList) —
            // ни постоянный патч, ни предпросмотр не применятся.
            text = F("Why_InBlockListFormat", info.ExeName);
        }
                else if (state.Has(ProcessStateInfo.FlagClassHardBlocked))
        {
            // Жёстко заблокированный класс: только отчёт, действия нет.
            text = F("Why_HardBlockedFormat", info.ClassName);
        }
        else if (state.Has(ProcessStateInfo.FlagRuleConflict))
        {
            text = F("Why_ConflictFormat", state.ConflictPatchId, info.ClassName);
            button = T("Why_BtnShowConflict");
            action = "showConflict";
        }
        else if (state.Has(ProcessStateInfo.FlagTargetElevated) && !StudioElevated)
        {
            text = F("Why_ElevatedFormat", info.ExeName);
        }
        else if (state.Mode != 2)
        {
            // Постоянный патч требует Full; temp-предпросмотр работает и в PopupOnly.
            text = state.Has(ProcessStateInfo.FlagFromPreviewPatch)
                ? F("Why_PreviewPopupOnlyFormat", info.ExeName)
                : F("Why_NotFullFormat", info.ExeName, WhyModeName(state.Mode));
            button = T("Why_BtnEnableFull");
            action = "enableFull";
        }

        _whyAction = action;
        _whyExe = info.ExeName;
        if (text is null)
        {
            WhyText.Visibility = Visibility.Collapsed;
            WhyActionButton.Visibility = Visibility.Collapsed;
            return;
        }
        WhyText.Text = text;
        WhyText.Visibility = Visibility.Visible;
        WhyActionButton.Content = button;
        WhyActionButton.Visibility = button is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string WhyModeName(uint mode) => mode switch
    {
        0u => T("Why_ModeForbidden"),
        1u => T("Why_ModePopupOnly"),
        2u => T("Why_ModeFull"),
        _ => mode.ToString(CultureInfo.InvariantCulture),
    };

    // ── Платформа: ToggleButton в шапке ─────────────────────────────────────
    // Состояние — Instance-мьютекс хоста битности выбранной цели (без цели —
    // битности самой студии); текст кнопки следует за состоянием, а не
    // остаётся «Запустить» при уже запущенной платформе. Опрос таймером
    // (2 с) ловит и внешние start/stop (Планировщик, LogViewer).

    private string PlatformArchForToggle() =>
        _selected?.ProcessArch ?? (Environment.Is64BitProcess ? "x64" : "x86");

    private void RefreshPlatformToggle()
    {
        if (_platformBusy)
            return;
        var arch = PlatformArchForToggle();
        // Единственный признак — Instance-мьютекс хоста (критерий самой
        // платформы). Control-окно цели здесь НЕ запасной вариант: в
        // зависшей/невыгрузившейся цели оно остаётся после остановки и
        // даёт ложное «запущена».
        var running = PlatformLauncher.IsPlatformRunning(arch);
        if (running != _platformRunningShown)
        {
            _platformRunningShown = running;
            StudioLog.Info($"platform toggle state arch={arch} running={running}");
        }
        // Зондовая выгрузка при работающей платформе бессмысленна: образ
        // GlassCore принадлежит движку, выгружать его нельзя.
        UnloadProbeToggle.IsEnabled = !running;
        _syncingPlatformToggle = true;
        try
        {
            PlatformToggleButton.IsChecked = running; // IsOn есть только у ToggleSwitch
            PlatformToggleButton.Content = F(running ? "Btn_StopPlatformFormat" : "Btn_StartPlatformFormat", arch);
        }
        finally
        {
            _syncingPlatformToggle = false;
        }
    }

    private void PlatformToggle_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingPlatformToggle)
            return;
        // Надпись меняется сразу по клику, не дожидаясь подтверждения
        // состоянием; финальный RefreshPlatformToggle сверит с фактом.
        PlatformToggleButton.Content = F("Btn_StopPlatformFormat", PlatformArchForToggle());
        _ = SetPlatformAsync(start: true);
    }

    private void PlatformToggle_Unchecked(object sender, RoutedEventArgs e)
    {
        if (_syncingPlatformToggle)
            return;
        PlatformToggleButton.Content = F("Btn_StartPlatformFormat", PlatformArchForToggle());
        _ = SetPlatformAsync(start: false);
    }

    private async Task SetPlatformAsync(bool start)
    {
        var arch = PlatformArchForToggle();
        var info = _selected;
        _platformBusy = true;
        PlatformToggleButton.IsEnabled = false;
        try
        {
            if (start)
            {
                StatusText.Text = F("Platform_StartingFormat", arch);
                StudioLog.Info($"platform toggle ON arch={arch} pid={info?.ProcessId}");
                // Зонд внутри GlassCore останавливаем до старта движка:
                // два набора Detours в одной цепочке портят вызовы. DLL
                // при этом не выгружаем — образ нужен движку.
                if (info is not null && !await _traceClient.StopProbeAsync(info.ProcessId))
                {
                    StatusText.Text = T("Platform_ProbeStopFailed");
                    StudioLog.Warn($"platform start blocked pid={info.ProcessId}: probe is still active");
                    return;
                }
                var started = await Task.Run(() => PlatformLauncher.TryStartPlatform(arch, out _));
                if (!started)
                {
                    StatusText.Text = T("Platform_StartFailed");
                    return;
                }
                var connected = false;
                if (info is not null)
                {
                    for (var i = 0; i < 40 && !connected; i++)
                    {
                        await Task.Delay(250);
                        connected = PlatformLauncher.HasControlWindow(info.ProcessId);
                    }
                    StudioLog.Info($"platform launch arch={arch} connected={connected}");
                    StatusText.Text = connected
                        ? F("Platform_ConnectedFormat", info.ExeName)
                        : F("Platform_StartedNotConnectedFormat", info.ExeName);
                    if (connected)
                        RefreshWhyNot(info);
                    if (connected)
                        _ = RunTraceAsync();
                }
                else
                {
                    StatusText.Text = F("Platform_StartingFormat", arch);
                }
            }
            else
            {
                StatusText.Text = F("Platform_StoppingFormat", arch);
                StudioLog.Info($"platform toggle OFF arch={arch} pid={info?.ProcessId}");
                var requested = await Task.Run(() => PlatformLauncher.TryStopPlatform(arch, out _));
                if (!requested)
                {
                    StatusText.Text = T("Platform_StopFailed");
                    return;
                }
                for (var i = 0; i < 40 && PlatformLauncher.IsPlatformRunning(arch); i++)
                    await Task.Delay(250);
                StatusText.Text = T("Platform_Stopped");
                StudioLog.Info($"platform stop arch={arch} running={PlatformLauncher.IsPlatformRunning(arch)}");
                if (info is not null)
                    RefreshWhyNot(info);
            }
        }
        finally
        {
            _platformBusy = false;
            PlatformToggleButton.IsEnabled = true;
            RefreshPlatformToggle();
        }
    }

    // После захвата карточка трассы — сразу под карточкой элемента и список
    // прокручивается в видимую область: результат захвата должен быть виден
    // без ручного поиска по инспектору.
    private void ScrollToTraceCard()
    {
        try
        {
            // ScrollToElement в WinUI3 нет: позиция карточки в координатах
            // содержимого ScrollViewer через TransformToVisual + ChangeView.
            var pos = TraceCard.TransformToVisual(InspectorScroll)
                .TransformPoint(new Windows.Foundation.Point(0, 0));
            if (double.IsFinite(pos.Y))
                InspectorScroll.ChangeView(null, pos.Y, null);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("scroll to trace card failed: " + ex.Message);
        }
    }

    private void WhyAction_Click(object sender, RoutedEventArgs e)
    {
        if (_whyAction == "enableFull")
        {
            if (ProcessStateQuery.TryEnableFullForExe(_whyExe, out var error))
            {
                var message = F("Why_EnabledFullRestartFormat", _whyExe);
                StatusText.Text = message;
                WhyText.Text = message;
                _whyAction = "";
                WhyActionButton.Visibility = Visibility.Collapsed;
                StudioLog.Info($"WhyNot: AttachList Full enabled for {_whyExe} (restart app required)");
            }
            else
            {
                StatusText.Text = F("Why_EnableFullFailedFormat", _whyExe, error);
                StudioLog.Info($"WhyNot: AttachList write failed for {_whyExe}: {error}");
            }
        }
        else if (_whyAction == "showConflict")
        {
            var patchId = _processState?.ConflictPatchId ?? "";
            LibraryPivot.SelectedIndex = 0;
            var local = LocalPatches.FirstOrDefault(p =>
                string.Equals(p.Id, patchId, StringComparison.OrdinalIgnoreCase));
            if (local is not null)
                LocalList.SelectedItem = local;
            StatusText.Text = F("Why_ConflictShownFormat", patchId);
            StudioLog.Info($"WhyNot: show conflicting patch '{patchId}'");
        }
    }

    private void ResetInspector()
    {
        ClearElementCard();
        ApplyRuleButton.IsEnabled = false;
        SaveEnableButton.IsEnabled = _doc is not null && _doc.Rules.Count > 0;
        SaveTopButton.IsEnabled = SaveEnableButton.IsEnabled;
        _whyQuerySerial++;
        _processState = null;
        _whyAction = "";
        WhyText.Visibility = Visibility.Collapsed;
        WhyActionButton.Visibility = Visibility.Collapsed;
        PatchSummaryText.Text = _doc is null ? T("Inspector_Empty") : "";
        UpdateTempButtons();
    }

    private void UpdatePatchSummaryText()
    {
        if (_doc is null)
        {
            if (_selected is null)
                PatchSummaryText.Text = T("Inspector_Empty");
            return;
        }
        var scope = _doc.Scope == "all" ? T("Inspector_AllProcesses") : (_doc.Process?.Exe ?? "");
        var state = _doc.Rules.Any(r => r.Verified) ? T("Inspector_Verified") : T("Inspector_Unverified");
        PatchSummaryText.Text = F("Inspector_PatchSummaryFormat", _doc.Id, _doc.Rules.Count, scope, state);
        UpdateScopeWords();
    }

    // Объяснение области действия словами (этап 3): документ, иначе тоггл.
    private void UpdateScopeWords()
    {
        if (_doc is not null && _doc.Scope == "all")
        {
            ScopeHintText.Text = T("Scope_AllWords");
        }
        else if (_doc is not null && _doc.Process is not null && !string.IsNullOrEmpty(_doc.Process.Exe))
        {
            ScopeHintText.Text = F("Scope_ProcessWordsFormat", _doc.Process.Exe, PatchPaths.Arch);
        }
        else
        {
            ScopeHintText.Text = AllProcessesToggle.IsOn
                ? T("Scope_AllWords")
                : T("Inspector_ScopeHint");
        }
    }

    // ── Inspector ────────────────────────────────────────────────────────────
    private static bool TryParseMask(string? text, out uint value, out string normalized)
    {
        value = 0;
        normalized = "";
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            s = s[2..];
        if (!uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
            return false;
        normalized = "0x" + value.ToString("X8", CultureInfo.InvariantCulture);
        return true;
    }

    private static string? SelectedText(ComboBox combo) => combo.SelectedItem as string;

    private static void SelectText(ComboBox combo, string? value)
    {
        if (combo.ItemsSource is not IEnumerable<string> items)
        {
            combo.SelectedIndex = -1;
            return;
        }
        var index = 0;
        foreach (var item in items)
        {
            if (string.Equals(item, value, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = index;
                return;
            }
            ++index;
        }
        combo.SelectedIndex = combo.Items.Count > 0 ? 0 : -1;
    }

    private void LoadInspector(WindowElement info)
    {
        if (_doc is null)
            return;
        _loadingInspector = true;
        try
        {
            var style = info.Style;
            var parentClass = !string.IsNullOrEmpty(info.ParentClassName)
                ? info.ParentClassName
                : _selectedNode?.Parent?.ClassName ?? "";
            var rule = _doc.Rules.FirstOrDefault(r => RuleMatches(r, info, parentClass, style));

            if (rule is not null)
            {
                SelectRole(rule.Classify.Role);
                SelectKind(rule.Classify.Kind);
                ParentClassBox.Text = rule.Match.ParentClass ?? "";
                StyleMaskBox.Text = rule.Match.StyleMask ?? "";
                AllProcessesToggle.IsOn = _doc.Scope == "all";
                SetTraceFromRule(rule);
            }
            else
            {
                // Align defaults with platform fallback:
                // WS_CHILD -> Control/Unknown (WinEvent Unknown => Root_Attach),
                // popup -> Popup/Unknown, top-level -> Root/NativeTopLevelRoot.
                var isChild = (style & NativeMethods.WS_CHILD) != 0;
                var isRoot = info.Hwnd == info.RootOwnerHwnd && !info.IsPopup && !isChild;
                SelectRole(isChild ? "Control" : info.IsPopup ? "Popup" : isRoot ? "Root" : "Control");
                SelectKind(isRoot ? "NativeTopLevelRoot" : "Unknown");
                ParentClassBox.Text = "";
                StyleMaskBox.Text = "";
                AllProcessesToggle.IsOn = _doc.Scope == "all";
                TraceEvents.Clear();
                TraceStatusText.Text = T("Trace_StatusInitial");
            }
        }
        finally
        {
            _loadingInspector = false;
        }
        UpdateTracePreview();
        ApplyRuleButton.IsEnabled = true;
        StudioLog.Info($"inspector: class={info.ClassName} kind={SelectedKind()} role={SelectedRole()} " +
                       $"traceEvents={TraceEvents.Count} " +
                       $"children={(NativeMethods.IsWindow(info.Hwnd) ? WindowProbe.HasChildWindows(info.Hwnd) : false)}");
    }

    private void SetTraceFromRule(GlassPatchRule rule)
    {
        TraceEvents.Clear();
        foreach (var hook in rule.Sessions.AllHooks())
        {
            var isFill = GlassPatchCatalog.IsFill(hook.Api);
            var mode = isFill ? (hook.Mode ?? "black") : null;
            var vm = new TraceEventViewModel
            {
                Api = hook.Api,
                Caller = hook.Caller.Module,
                Count = 0,
                Sample = "saved rule",
                Mode = mode,
                AlphaText = !isFill,
                Supported = GlassPatchCatalog.FindHook(hook.Api) is not null,
                Selected = true,
            };
            vm.LoadConditions(hook.Conditions);
            vm.Edited = UpdateTracePreview;
            TraceEvents.Add(vm);
        }
        TraceStatusText.Text = TraceEvents.Count == 0 ? T("Trace_StatusInitial") : T("Trace_HooksFromRule");
    }

    private GlassPatchSessions BuildHooksFromTrace(out string error)
    {
        error = "";
        var sessions = new GlassPatchSessions();
        var mode = SelectedText(TraceModeCombo) ?? "black";
        foreach (var ev in TraceEvents)
        {
            if (ev.IsSessionHeader)
                continue;
            // Без настоящего вызывателя в правило строке делать нечего
            // (v2: модуль не разрезолвился — Caller пуст/«?»); чекбокс и так
            // отключён, это страховочный барьер.
            if (!ev.Selected || !ev.CanSelect || string.IsNullOrEmpty(ev.Caller) || ev.Caller == "?")
                continue;
            var spec = GlassPatchCatalog.FindHook(ev.Api);
            if (spec is null)
            {
                error = "API is not in the hook catalog: " + ev.Api;
                return new GlassPatchSessions();
            }
            if (!GlassPatchCodec.IsValidModule(ev.Caller))
            {
                error = "Caller module is invalid: " + ev.Caller;
                return new GlassPatchSessions();
            }
            var isFill = spec.Kind == "fill";
            var hookMode = isFill ? (ev.Mode ?? mode) : null;
            var conditions = !isFill ? ev.BuildConditions() : null;
            var target = spec.DefaultSession switch
            {
                "paint" => sessions.Paint,
                "postpaint" => sessions.PostPaint,
                "compatdc" => sessions.CompatDC,
                _ => sessions.GetDC,
            };
            var existing = target.FirstOrDefault(h => h.Api == spec.Api && h.Caller.Module == ev.Caller);
            if (existing is not null)
            {
                if (!isFill && conditions is not null && existing.Conditions is null)
                    existing.Conditions = conditions;
                continue;
            }
            target.Add(new GlassPatchHook
            {
                Api = spec.Api,
                Mode = hookMode,
                Conditions = conditions,
                Caller = new GlassPatchCaller { Module = ev.Caller, Match = "direct" },
            });
        }
        return sessions;
    }

    private void UpdateTracePreview()
    {
        if (_loadingInspector)
            return;
        var sessions = BuildHooksFromTrace(out var error);
        if (!string.IsNullOrEmpty(error))
        {
            HooksPreviewText.Text = F("Inspector_HooksErrorFormat", error);
            return;
        }
        var selected = TraceEvents.Where(e => e.Selected && e.Supported).ToList();
        if (selected.Count == 0)
        {
            HooksPreviewText.Text = T("Inspector_HooksNone");
            return;
        }
        HooksPreviewText.Text = T("Inspector_HooksPrefixManual") + "\n" + string.Join("\n",
            sessions.AllHooks().Select(h => h.Mode is null
                ? $"{h.Api} ← {h.Caller.Module}"
                : $"{h.Api} [{h.Mode}] ← {h.Caller.Module}"));
    }
}
