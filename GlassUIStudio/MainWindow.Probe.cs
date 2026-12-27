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

    private void ApplyLanguage(bool resetStatus)
    {
        _loadingInspector = true;
        try
        {
            AppTitleText.Text = T("App_Title");
            RefreshHotkeyTexts();
            SettingsButtonText.Text = T("Settings_Title");
            SaveTopButton.Content = T("Btn_SaveEnable");
            LibraryTitleText.Text = T("Library_Title");
            LocalPivotItem.Header = T("Library_Local");
            CatalogPivotItem.Header = T("Library_Catalog");
            RefreshLocalButton.Content = T("Btn_Refresh");
            RefreshCatalogButton.Content = T("Btn_RefreshCatalog");
            CatalogEnableButton.Content = T("Btn_DownloadEnable");
            CatalogDisableButton.Content = T("Btn_Disable");
            CatalogHintText.Text = T("Library_CatalogHint");
            LocalCountText.Text = F("Library_LocalCountFormat", LocalPatches.Count);

            TreeTitleText.Text = T("Tree_Title");
            TreeEmptyHintText.Text = T("Tree_EmptyHint");
            ApiTreeEmptyText.Text = T(_apiTreeFilter.Length == 0 ? "ApiTree_EmptyHint" : "ApiTree_FilterEmptyHint");
            TraceEmptyText.Text = T("Trace_EmptyInstruction");
            // Смена языка не сбрасывает текущий путь: классы не локализуются,
            // а плейсхолдер применится, только если путь ещё не задан.
            RefreshPathTextTrim();
            HoverText.Text = T("Hover_None");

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
            ManageTitleText.Text = T("Manage_Title");
            PatchTitleText.Text = T("Patch_Title");
            RoleCombo.Header = T("Inspector_WindowRole");
            KindCombo.Header = T("Inspector_ControlKind");
            ParentClassBox.Header = T("Inspector_ParentClassHeader");
            ParentClassBox.PlaceholderText = T("Inspector_ParentClassPlaceholder");
            StyleMaskBox.Header = T("Inspector_StyleMaskHeader");
            StyleMaskBox.PlaceholderText = T("Inspector_StyleMaskPlaceholder");
            AllProcessesToggle.Header = T("Inspector_ScopeHeader");
            AllProcessesToggle.OnContent = T("Inspector_ScopeAll");
            AllProcessesToggle.OffContent = T("Inspector_ScopeProcess");
            AutoProbeToggle.Header = T("AutoProbe_Header");
            AutoProbeToggle.OnContent = T("AutoProbe_On");
            AutoProbeToggle.OffContent = T("AutoProbe_Off");
            ProbeManageTitleText.Text = T("Probe_ManageTitle");
            TraceStimulusLabelText.Text = T("Trace_StimulusPath");
            UpdateTraceStimulusHint();
            UpdateTraceStimulusLayout(TraceStimulusRow.ActualWidth);
            HookBlockedText.Text = T("HookBlocked_Text");
            AllowHooksButton.Content = T("HookBlocked_Allow");
            UnloadProbeToggle.Header = T("UnloadProbe_Header");
            UnloadProbeToggle.OnContent = T("UnloadProbe_On");
            UnloadProbeToggle.OffContent = T("UnloadProbe_Off");
            ActivateWindowToggle.Header = T("ActivateWindow_Header");
            ActivateWindowToggle.OnContent = T("ActivateWindow_On");
            ActivateWindowToggle.OffContent = T("ActivateWindow_Off");
            ActivateWindowDwellLabel.Text = T("ActivateWindow_Dwell");
            PatchMenuButton.Content = T("Btn_PatchMenu");
            TreeFilterBox.PlaceholderText = T("Tree_FilterHint");
            InspectorToggleButton.Content = T("Btn_InspectorToggle");
            UpdateScopeWords();
            DrawingHooksTitleText.Text = T("Trace_Title");
            TraceSearchHintText.Text = T("Trace_SearchHotHint");
            TraceButton.Content = T("Btn_Trace");
            TraceFilterLabel.Text = T("Trace_FilterByApi");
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
            TraceRoleAllRadio.Content = T("Trace_RoleAll");
            TraceRoleTextRadio.Content = T("Trace_RoleText");
            TraceRoleBackgroundRadio.Content = T("Trace_RoleBackground");
            TraceModeCombo.Header = T("Trace_Mode");
            TraceStatusText.Text = T("Trace_StatusInitial");
            ApplyRuleButton.Content = T("Btn_ApplyRule");
            AutoPreviewButton.Content = T("Btn_AutoPreview");
            SaveEnableButton.Content = T("Btn_SaveEnable");
            TestTempButton.Content = T("Btn_TestTemp");
            AcceptTempButton.Content = T("Btn_AcceptTemp");
            DiscardTempButton.Content = T("Btn_DiscardTemp");

            var previousRole = SelectedRole();
            var previousKind = SelectedKind();
            _roleOptions = BuildRoleOptions();
            _kindOptions = BuildKindOptions();
            RoleCombo.ItemsSource = _roleOptions;
            KindCombo.ItemsSource = _kindOptions;
            SelectRole(string.IsNullOrEmpty(previousRole) ? "Control" : previousRole);
            SelectKind(string.IsNullOrEmpty(previousKind) ? "Unknown" : previousKind);
            PopulateKindTiles();

            TargetPillText.Text = T("Top_NoTarget");
            UpdateProbeStateUi();
            RefreshPlatformToggle();
        }
        finally
        {
            _loadingInspector = false;
        }

        if (_selected is null)
        {
            ResetInspector();
        }
        else
        {
            UpdateElementCard(_selected);
            if (DocMatchesInfo(_doc, _selected))
                LoadInspector(_selected);
            else
            {
                ApplyRuleButton.IsEnabled = false;
            }
        }
        RefreshLocalLibrary();
        RefreshCatalogStates();
        UpdatePatchSummaryText();
        UpdateTempButtons();
        UpdateArchWarning();
        UpdateApiTreeEmptyState();
        UpdateWindowTreeEmptyState();
        UpdateTraceUiState();
        if (resetStatus)
            StatusText.Text = T("Status_Ready");
    }

    // ── Probe events ─────────────────────────────────────────────────────────
    private void UpdateProbeStateUi()
    {
        switch (_probeState)
        {
            case ProbeService.ProbeState.Idle:
                ProbeStateText.Text = _hotkeyVk != 0 && _probe.HotkeyRegistered
                    ? F("Probe_ReadyHotkey", StudioHotkey.Describe(_hotkeyModifiers, _hotkeyVk))
                    : T("Probe_ReadyHudOnly");
                break;
            case ProbeService.ProbeState.Aim:
                ProbeStateText.Text = T("Probe_StateAim");
                break;
            case ProbeService.ProbeState.Interact:
                ProbeStateText.Text = T("Probe_StateInteract");
                break;
            case ProbeService.ProbeState.Locked:
                ProbeStateText.Text = T("Probe_StateLocked");
                break;
        }
    }

    private void OnProbeStateChanged(ProbeService.ProbeState state)
    {
        // Hovering a new target replaces the captured snapshot with a live
        // ancestor chain, so the old process must no longer drive this tree.
        if (state == ProbeService.ProbeState.Aim || state == ProbeService.ProbeState.Interact)
            StopCaptureAvailabilityMonitoring();
        _probeState = state;
        StudioLog.Info("probe state -> " + state);
        UpdateProbeStateUi();
        switch (state)
        {
            case ProbeService.ProbeState.Aim:
                StatusText.Text = T("Status_Aim");
                break;
            case ProbeService.ProbeState.Interact:
                StatusText.Text = T("Status_Interact");
                break;
        }
    }

    private void OnProbeHoverChanged(WindowElement? info)
    {
        if (_probeState != ProbeService.ProbeState.Aim)
            return;
        if (info is null)
        {
            HoverText.Text = T("Hover_None");
            return;
        }
        HoverText.Text = F("Hover_Format", info.DisplayName, info.ExeName, info.ProcessArch);
        TargetPillText.Text = info.ExeName + " · " + info.ProcessArch;
        // Этап 4: при ведении — только цепочка предков (подъём по GetParent);
        // полное дерево строится один раз после захвата и в фоне.
        ShowAncestorChain(info);
        UpdateElementCard(info);
        SetPathText(BuildPathText(_treeNodes.TryGetValue(info.Hwnd, out var node) && node.Content is WindowNode wn
            ? wn : null));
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
        StartCaptureAvailabilityMonitoring(info);
        var captureRequest = _captureRequestSerial;
        HoverText.Text = F("Locked_Format", info.DisplayName, info.ExeName, info.ProcessArch);
        TargetPillText.Text = info.ExeName + " · " + info.ProcessArch;
        // Лог предыдущей цели не должен переживать захват новой: при
        // выключенном «Авто зондирование» нижнее окно остаётся пустым,
        // пока не соберут трассу кнопкой.
        ClearTraceThreads();

        // Keep the current edited document for this process instead of dropping
        // unsaved rules when the user locks another element of the same app.
        if (_doc is null || !DocMatchesInfo(_doc, info) || _doc.Rules.Count == 0)
        {
            _doc = PatchStore.FindForProcess(info.ExeName)
                   ?? PatchStore.CreateForProcess(info.ExeName);
        }
        StudioLog.Info($"lock: class={info.ClassName} exe={info.ExeName} arch={info.ProcessArch} " +
                       $"doc={_doc.Id} rules={_doc.Rules.Count} hasChildren={WindowProbe.HasChildWindows(info.Hwnd)}");
        // Этап 4: полное дерево — один раз после захвата и в фоне (HWND-вызовы
        // BuildTree не обязаны идти на UI-потоке); при ведении выше — только цепочка.
        var rootOwner = info.RootOwnerHwnd != IntPtr.Zero ? info.RootOwnerHwnd : info.Hwnd;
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
            _treeRoot = root;
            ComputeNodeGlyphs(root);
            ApplyTree(root, selected, WindowNode.SelectedHighlightBrush);
        }
        _captureAvailabilityReady = true;
        RefreshCapturedTargetAvailability();
        if (_capturedElement is null)
            return;
        SelectNodeForEditing(info, _treeNodes.TryGetValue(info.Hwnd, out var tn) ? tn.Content as WindowNode : null);
        StatusText.Text = F("Status_LockedFormat", info.DisplayName);
        StudioLog.Info($"tree built: root={(_treeRoot?.ClassName ?? "")} nodes={(_treeRoot is null ? 0 : CountNodes(_treeRoot))}");
        _previewSucceeded = false;
        if (_autoProbe)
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

    private void OnProbeArchMismatch(WindowElement? info)
    {
        _archMismatchInfo = info;
        UpdateArchWarning();
    }

    private void UpdateArchWarning()
    {
        if (_archMismatchInfo is null)
        {
            ArchWarningBar.IsOpen = false;
            return;
        }
        var info = _archMismatchInfo;
        ArchWarningBar.Title = T("ArchWarningTitle");
        ArchWarningBar.Message = F("ArchWarningMessageFormat", info.ExeName, info.ProcessArch, PatchPaths.Arch);
        ArchWarningBar.IsOpen = true;
    }
}
