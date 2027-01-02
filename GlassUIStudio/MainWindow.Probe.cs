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
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace GlassUIStudio;

public sealed partial class MainWindow : Window
{

    private void ApplyLanguage(bool resetStatus)
    {
        try
        {
            AppTitleText.Text = T("App_Title");
            StudioSubtitleText.Text = T("App_Subtitle");
            RefreshHotkeyTexts();
            ToolTipService.SetToolTip(SettingsButton, T("Settings_Title"));
            SettingsDialogTitleText.Text = T("Settings_Title");
            SettingsDialogPrimaryButton.Content = T("Settings_Close");
            SettingsPanel.RefreshLocalizedContent();
            RefreshThemeHeaderToggle();

            TreeTitleText.Text = T("Tree_Title");
            RefreshEmptyTexts();
            ApiTreeEmptyText.Text = T(_apiTreeFilter.Length == 0 ? "ApiTree_EmptyHint" : "ApiTree_FilterEmptyHint");
            // Смена языка не сбрасывает текущий путь: классы не локализуются,
            // а плейсхолдер применится, только если путь ещё не задан.
            RefreshPathTextTrim();

            ApiTreeTitleText.Text = T("ApiTree_Title");
            ApiTreeFilterBox.PlaceholderText = T("ApiTree_FilterHint");
            LogTitleText.Text = T("Log_Title");
            TraceAnalysisProgressText.Text = T("Trace_AnalysisRunning");
            RefreshTraceLogHeaders();
            RefreshTraceLogLanguage();
            CallTitleText.Text = T("Call_Card_Title");
            // Table headers and row captions are hardcoded English in XAML and
            // BuildCallParamRows/BuildElementParamRows; switching Studio language
            // must not translate only one side of a table.
            ElementTitleText.Text = T("Element_Title");
            AutoProbeToggle.Header = T("AutoProbe_Header");
            AutoProbeToggle.OnContent = T("AutoProbe_On");
            AutoProbeToggle.OffContent = T("AutoProbe_Off");
            ProbeManageTitleText.Text = T("Probe_ManageTitle");
            TraceStimulusLabelText.Text = T("Trace_StimulusPath");
            UpdateTraceStimulusHint();
            UpdateTraceStimulusLayout(TraceStimulusRow.ActualWidth);
            UpdateHoverAvailabilityNotice();
            HookBlockedText.Text = T("HookBlocked_Text");
            AllowHooksButton.Content = T("HookBlocked_Allow");
            UnloadProbeToggle.Header = T("UnloadProbe_Header");
            UnloadProbeToggle.OnContent = T("UnloadProbe_On");
            UnloadProbeToggle.OffContent = T("UnloadProbe_Off");
            ActivateWindowToggle.Header = T("ActivateWindow_Header");
            ActivateWindowToggle.OnContent = T("ActivateWindow_On");
            ActivateWindowToggle.OffContent = T("ActivateWindow_Off");
            ActivateWindowDwellLabel.Text = T("ActivateWindow_Dwell");
            TreeFilterBox.PlaceholderText = T("Tree_FilterHint");
            InspectorToggleButton.Content = T("Btn_InspectorToggle");
            DrawingHooksTitleText.Text = T("Trace_Title");
            PatchConstructorHintText.Text = T("Trace_PatchConstructorHint");
            CommandOpenButton.Label = T("Command_Open");
            CommandSaveButton.Label = T("Command_Save");
            CommandApplyButton.Label = T("Command_Apply");
            // Сплит-секции ленты: вторая половина каждой кнопки.
            ToolTipService.SetToolTip(CommandOpenRecentButton, T("Command_OpenRecent"));
            ToolTipService.SetToolTip(CommandSaveMenuButton, T("Command_SaveMenu"));
            // Узкие половины сплит-секций несут только мелкий шеврон: без имени
            // они безымянны и для средств автоматизации, и для диктора.
            AutomationProperties.SetName(CommandOpenRecentButton, T("Command_OpenRecent"));
            AutomationProperties.SetName(CommandSaveMenuButton, T("Command_SaveMenu"));
            SaveAsMenuItem.Text = T("Command_SaveAs");
            HudToggle.Label = T("Hud_ToggleLabel");
            ToolTipService.SetToolTip(HudToggle, T("Hud_ToggleTooltip"));
            TraceSearchHintText.Text = T("Trace_SearchHotHint");
            UpdateTraceButtonState();
            if (TraceSearchBox is not null)
            {
                TraceSearchBox.PlaceholderText = T("Trace_SearchHint");
                ToolTipService.SetToolTip(TraceSearchPrevButton, T("Trace_SearchPrev"));
                ToolTipService.SetToolTip(TraceSearchNextButton, T("Trace_SearchNext"));
                ToolTipService.SetToolTip(TraceSearchCloseButton, T("Trace_SearchClose"));
                ToolTipService.SetToolTip(TraceSearchOptionsButton, T("Trace_SearchOptions"));
                TraceSearchMatchCaseItem.Text = T("Trace_SearchMatchCase");
                TraceSearchWrapItem.Text = T("Trace_SearchWrapAround");
            }


            TargetPillText.Text = T("Top_NoTarget");
            RefreshPlatformToggle();
        }
        finally
        {
        }

        if (_selected is not null)
            UpdateElementCard(_selected);
        UpdateArchWarning();
        // Уведомления проекта (свёрнутая цель, пропавшее окно) — тоже на лету.
        RefreshProjectNotices();
        UpdateApiTreeEmptyState();
        UpdateWindowTreeEmptyState();
        UpdateTraceUiState();
        if (resetStatus)
            StatusText.Text = ReadyStatusText();
    }

    // ── Probe events ─────────────────────────────────────────────────────────
    private void OnProbeStateChanged(ProbeService.ProbeState state)
    {
        // Hovering a new target replaces the captured snapshot with a live
        // ancestor chain, so the old process must no longer drive this tree.
        if (state == ProbeService.ProbeState.Aim || state == ProbeService.ProbeState.Interact)
            StopCaptureAvailabilityMonitoring();
        _probeState = state;
        StudioLog.Info("probe state -> " + state);
        UpdateTraceButtonState();
        switch (state)
        {
            case ProbeService.ProbeState.Aim:
                // The hover chain is about to replace _treeRoot: stash the
                // shown tree so a cancel (Escape) restores it instead of
                // leaving a chain husk.
                StashTreeForAim();
                StatusText.Text = F("Status_AimFormat", ProbeHotkeyText());
                break;
            case ProbeService.ProbeState.Interact:
                StatusText.Text = F("Status_InteractFormat", ProbeHotkeyText());
                break;
            case ProbeService.ProbeState.Idle:
                // Deferred: a lock posts Idle immediately before Locked, and
                // the lock handler clears the stash first — so a deferred
                // restore only fires for a real cancel. The state re-check
                // lets a re-armed aim win over a stale restore.
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_probeState == ProbeService.ProbeState.Idle)
                        TryRestoreStashedTree();
                });
                break;
        }
    }

    // Ховер прицела: поколение фоновой сборки целого окна и его корень.
    // Дерево перестраивается только при смене окна; внутри одного окна
    // двигается лишь подсветка и выбор (раскрытие веток не теряется).
    private int _hoverTreeSerial;
    private IntPtr _hoverRootHwnd;

    private void OnProbeHoverChanged(WindowElement? info)
    {
        if (_probeState != ProbeService.ProbeState.Aim)
            return;
        if (info is null)
        {
            return;
        }
        TargetPillText.Text = info.ExeName + " · " + info.ProcessArch;
        // При ведении показывается всё целое окно со всеми контролами
        // (корень — тот же, что возьмёт захват), а не цепочка предков.
        ShowHoverWindowTree(info);
        UpdateElementCard(info);
        SetPathText(BuildPathText(_treeNodes.TryGetValue(info.Hwnd, out var node) && node.Content is WindowNode wn
            ? wn : null));
    }

    // Целое окно под курсором в фоне, с защитой поколения: ховер уже ушёл
    // дальше или прицел снят — результат молча отбрасывается. Узлы ховер-
    // дерева не несут MapId (карту не трогаем) — меток трасс на них нет.
    private void ShowHoverWindowTree(WindowElement info)
    {
        var rootOwner = info.RootOwnerHwnd != IntPtr.Zero ? info.RootOwnerHwnd : info.Hwnd;
        var root = _treeRoot;
        if (root is not null && rootOwner == _hoverRootHwnd)
        {
            var node = FindNode(root, info.Hwnd);
            if (node is not null)
            {
                SetTreeHighlight(root, node, WindowNode.HoverHighlightBrush);
                try
                {
                    if (_treeNodes.TryGetValue(info.Hwnd, out var treeNode))
                        WindowTreeView.SelectedNode = treeNode;
                }
                catch
                {
                    // highlighting does not depend on selection
                }
            }
            return;
        }
        var serial = ++_hoverTreeSerial;
        _hoverRootHwnd = rootOwner;
        _ = BuildHoverTreeAsync(serial, rootOwner, info.Hwnd, info.ClassName);
    }

    private async Task BuildHoverTreeAsync(int serial, IntPtr rootOwner, IntPtr selected, string klass)
    {
        WindowNode? tree = null;
        try
        {
            tree = await Task.Run(() => WindowProbe.BuildTree(rootOwner, selected));
        }
        catch (Exception ex)
        {
            StudioLog.Warn("hover tree build failed: " + ex.Message);
            return;
        }
        if (serial != _hoverTreeSerial || _probeState != ProbeService.ProbeState.Aim)
            return;
        _treeRoot = tree;
        ComputeNodeGlyphs(tree);
        ApplyTree(tree, selected, WindowNode.HoverHighlightBrush);
        StudioLog.Info($"hover tree: root={tree.ClassName} nodes={CountNodes(tree)}");
    }

    private async void OnProbeLocked(WindowElement info)
    {
        // async void: исключение после первого await не возвращается в
        // guard PostToUi, а улетает в UnhandledException студии. Поэтому
        // тело — в Core, а здесь ловим и пишем в crash log.
        try
        {
            await OnProbeLockedCore(info);
        }
        catch (Exception ex)
        {
            StopCaptureAvailabilityMonitoring();
            App.LogCrash("MainWindow.OnProbeLocked", ex);
            StudioLog.Error("probe lock handling failed: " + ex);
        }
    }

    private async Task OnProbeLockedCore(WindowElement info)
    {
        // A lock consumes the pre-aim stash: the live tree (with grafted
        // dead entries) replaces whatever was shown, and the deferred
        // Idle-restore must not fire afterwards.
        _stashedAimTreeRoot = null;
        // Ховер-кэш сбрасывается: следующий прицел соберёт целое окно заново
        // (дерево захвата к тому времени может устареть), а зависшая фоновая
        // сборка ховера отбрасывается по поколению и состоянию.
        _hoverRootHwnd = IntPtr.Zero;
        _hoverTreeSerial++;
        StartCaptureAvailabilityMonitoring(info);
        var captureRequest = _captureRequestSerial;
        TargetPillText.Text = info.ExeName + " · " + info.ProcessArch;
        // Лог предыдущей цели не должен переживать захват новой: при
        // выключенном «Авто зондирование» нижнее окно остаётся пустым,
        // пока не соберут трассу кнопкой.
        ClearTraceSession();
        // Этап 3: показанное дерево привязывается к своему черновику
        // свободного анализа (выбор узлов будет грузить сохранённые трассы).
        ResetDraftViewDir(info);
        _selectedOffline = false;

        StudioLog.Info($"lock: class={info.ClassName} exe={info.ExeName} arch={info.ProcessArch} " +
                       $"hasChildren={WindowProbe.HasChildWindows(info.Hwnd)}");
        // Этап 4: полное дерево — один раз после захвата и в фоне (HWND-вызовы
        // BuildTree не обязаны идти на UI-потоке); при ведении выше — только цепочка.
        var rootOwner = info.RootOwnerHwnd != IntPtr.Zero ? info.RootOwnerHwnd : info.Hwnd;
        if (NativeMethods.IsIconic(rootOwner))
        {
            // Minimized between the lock click and the tree build: its
            // geometry is parked (-32000) junk, refuse instead of saving it.
            StudioLog.Warn($"lock refused: target {info.ClassName} minimized during capture.");
            StatusText.Text = T("Probe_MinimizedLock");
            return;
        }
        var selected = info.Hwnd;
        WindowNode? root = null;
        try
        {
            root = await Task.Run(() => WindowProbe.BuildTree(rootOwner, selected));
        }
        catch (Exception ex)
        {
            StudioLog.Warn("background tree build failed: " + ex.Message);
        }
        if (captureRequest != _captureRequestSerial || !ReferenceEquals(_capturedElement, info))
            return;
        if (root is not null)
        {
            // Захват аддитивный: окно становится группой леса. Совпавшая
            // модель (переоткрыли то же окно) обновляет свою группу на месте,
            // другая модель добавляет группу рядом — прошлое дерево не
            // заменяется. Остальные независимые корни того же процесса
            // собираются сразу, чтобы монитор следил за всеми окнами цели.
            AdoptCapturedWindow(root, rootOwner);
            await CaptureSiblingWindowsAsync(info.ProcessId, rootOwner, captureRequest);
            if (captureRequest != _captureRequestSerial || !ReferenceEquals(_capturedElement, info))
                return;
            // Id карты по группам (переиспользование id сохраняет историю
            // трасс), закрытые записи — офлайн-группами, метки трасс черновика
            // и только потом показ леса: экран не видит полусобранного дерева.
            PresentWindowForest(selected);
        }
        _captureAvailabilityReady = true;
        RefreshCapturedTargetAvailability();
        if (_capturedElement is null)
            return;
        SelectNodeForEditing(info, _treeNodes.TryGetValue(info.Hwnd, out var tn) ? tn.Content as WindowNode : null);
        StatusText.Text = F("Status_LockedFormat", info.DisplayName);
        StudioLog.Info($"tree built: root={(_treeRoot?.ClassName ?? "")} nodes={(_treeRoot is null ? 0 : CountNodes(_treeRoot))}");
        if (_autoProbe && !IsCustomMode)
            _ = RunTraceAsync();
        else
            StudioLog.Info("auto probe off: tree only; trace on demand via Collect API trace");
    }

    private void OnProbeCancelled()
    {
        // ProbeService keeps the selected snapshot after Cancel; availability
        // monitoring must continue while that snapshot is still displayed.
        StatusText.Text = T("Status_ProbeExited");
        StudioLog.Info("probe session ended");
    }

    private void OnProbeFaulted(string message)
    {
        // Keep checking the last captured target: a probe fault can be the
        // first visible sign that its process or window has disappeared.
        StatusText.Text = F("Status_ProbeErrorFormat", message);
    }

    // Тумблер HUD в ленте: видимость кнопки захвата. В Aim HUD скрыт по
    // определению, поэтому включение видно в Idle/Interact. Захват эксклюзива
    // и реакция на уступку — MainWindow.HudLease.cs.
    // Тумблер HUD — глобальное владение: включённый HUD разрешает прицеливание,
    // хуки мыши и клавиатуры и регистрацию горячей клавиши; выключенный не
    // оставляет ни одного хука.
    private void SetHudEnabled(bool enabled)
    {
        try
        {
            if (_probe is not null)
                _probe.HudEnabled = enabled;
            StudioLog.Info($"hud toggle: {(enabled ? "on" : "off")}");
        }
        finally
        {
            // Подсказка в настройках и строка футера зависят от того, включён ли
            // HUD: обновляем их всегда, даже если оверлей не принял переключение.
            RefreshHotkeyTexts();
        }
    }

    private void OnProbeArchMismatch(WindowElement? info)
    {
        _archMismatchInfo = info;
        UpdateArchWarning();
    }

    // Расхождение разрядности — красное уведомление: анализ заблокирован.
    // Крестик отклоняет его только для этого окна; следующая цель с другой
    // разрядностью и повторное расхождение после снятия показываются снова.
    private void UpdateArchWarning()
    {
        const string key = "arch-mismatch";
        var info = _archMismatchInfo;
        if (info is null)
        {
            HideNotice(key);
            _archWarningDismissedHwnd = 0;
            return;
        }
        // Уведомление закрыли именно для этого окна — не возвращаем.
        if (_archWarningDismissedHwnd != 0 &&
            _archWarningDismissedHwnd == info.Hwnd.ToInt64())
            return;
        if (_archWarningDismissedHwnd != 0)
        {
            // Другая цель с расхождением: прошлый крестик к ней не относится,
            // поэтому уведомление для неё показывается снова.
            HideNotice(key);
            _archWarningDismissedHwnd = 0;
        }
        ShowNotice(key, StudioNoticeSeverity.Critical,
            T("ArchWarningTitle"),
            F("ArchWarningMessageFormat", info.ExeName, info.ProcessArch, PatchPaths.Arch),
            onDismissed: () => _archWarningDismissedHwnd = info.Hwnd.ToInt64());
    }
}
