// Stage 5: project mode vs free analysis.
//
// Free mode (default): drafts keyed by exe+arch under free\, no baseline,
// no unsaved dots, no target filter — the stage 2-4 behavior.
//
// Project mode: a .glassproj unpacked to workspace project\ (read-only
// baseline) plus workspace draft\ (overlay for new captures). The view index
// is the overlay (draft wins); unsaved dots mark draft traces newer than or
// absent from the baseline. The probe rejects foreign-exe targets (forbidden
// cursor + yellow InfoBar while aiming, lock refused). Saving (merge draft
// over baseline + re-zip) is stage 6; the merge core lives in
// ProjectWorkingCopy (headless-testable, no UI).
using System.Diagnostics;
using GlassUIStudio.Services;
using GlassUIStudio.Services.Project;

namespace GlassUIStudio;

public sealed partial class MainWindow
{
    private string? _projectFilePath;
    private ProjectManifest? _projectManifest;

    // True while the shown tree is bound to the project overlay
    // (workspace project\ baseline + draft\), not to a free draft.
    private bool _draftViewIsOverlay;

    private bool IsProjectTarget(string exe) =>
        _projectManifest is not null &&
        exe.Equals(_projectManifest.TargetExe, StringComparison.OrdinalIgnoreCase);

    // Write-dir routing: captures for the project target land in the draft\
    // overlay; everything else keeps the free-draft behavior.
    private string? ResolveContentDir(string exe, string arch)
    {
        var ws = _workspace;
        if (ws is null)
            return null;
        if (IsProjectTarget(exe))
        {
            try
            {
                Directory.CreateDirectory(ws.DraftDir);
                return ws.DraftDir;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                StudioLog.Warn("project draft dir unavailable: " + ex.Message);
                return null;
            }
        }
        return DraftContentDirFor(exe, arch);
    }

    // View binding for the project overlay: identity stamped from the
    // manifest (pid 0 — the target may be dead), tree.json from the draft
    // when a fresh capture exists, else from the unpacked baseline.
    private void BindProjectDraftView()
    {
        var ws = _workspace;
        var manifest = _projectManifest;
        if (ws is null || manifest is null)
            return;
        _draftViewExe = manifest.TargetExe;
        _draftViewArch = manifest.TargetArch;
        _draftViewPid = 0;
        _draftViewIsOverlay = true;
        try
        {
            Directory.CreateDirectory(ws.DraftDir);
            _draftViewDir = ws.DraftDir;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            StudioLog.Warn("project draft dir unavailable: " + ex.Message);
            _draftViewDir = null;
        }
        RefreshDraftViewIndex();
    }

    // Test enabler + future association/CLI entry (stage 7 owns routing).
    public void OpenProjectFile(string filePath) => _ = OpenProjectFileAsync(filePath);

    private async Task OpenProjectFileAsync(string filePath)
    {
        try
        {
            var ws = _workspace;
            if (ws is null)
            {
                StatusText.Text = F("Project_OpenFailed", "workspace unavailable");
                return;
            }
            ProjectBundle? bundle = null;
            string error = "";
            bool loaded = false;
            string unpackError = "";
            await Task.Run(() =>
            {
                loaded = StudioProjectFormat.TryLoad(filePath, out bundle, out error);
                if (loaded && bundle is not null)
                    loaded = ProjectWorkingCopy.UnpackBundle(bundle, ws.ProjectDir, out unpackError);
            }).ConfigureAwait(true);
            if (!loaded || bundle is null)
            {
                StatusText.Text = F("Project_OpenFailed",
                    string.IsNullOrEmpty(unpackError) ? error : unpackError);
                StudioLog.Warn("project open failed: " + error + " " + unpackError);
                return;
            }
            // A fresh overlay: captures of a previous session must not leak
            // into the newly opened project.
            ProjectWorkspace.TryDeleteTree(ws.DraftDir);
            _projectFilePath = filePath;
            // Список последних проектов в меню «Открыть».
            StudioRecentProjects.Remember(filePath);
            _projectManifest = bundle.Manifest;
            _noticeKind = ProjectNoticeKind.None;
            _noticeDismissedHwnd = 0;
            _minimizedNoticeDismissed = false;
            _probe.ExeFilter = exe => IsProjectTarget(exe);
            BindProjectDraftView();
            RefreshProjectTitle();
            WriteProjectSessionInfo();
            var traceCount = _draftViewIndex?.Traces.Values.Sum(m => m.Count) ?? 0;
            var projectName = ProjectDisplayName();
            // Without a live target the project snapshot becomes the shown
            // tree (all-offline model, Hwnd zero everywhere; Zero nodes are
            // NOT registered in _treeNodes to avoid key collisions): stored
            // traces must be reachable without locking. Locking the live
            // target later replaces it with the live tree
            // (OnProbeLockedCore); TryBindLiveProjectTargetAsync does the
            // same immediately when the target is already running.
            // Format v2: the model is built from the merged overlay map, so
            // every node already carries its trace-binding MapId.
            // An aim stash belongs to the previously shown tree; the project
            // snapshot replaces it unconditionally.
            _stashedAimTreeRoot = null;
            _hoverRootHwnd = IntPtr.Zero;
            // After Save the target is usually still alive, but stored
            // nodes carry Hwnd zero by design — a pure snapshot then reads
            // as "everything missing". Bind the live tree when the target
            // is found (stored traces graft through the map); otherwise
            // fall back to the offline snapshot as before.
            var liveBound = await TryBindLiveProjectTargetAsync(bundle.Manifest);
            var offlineRoot = !liveBound && _draftViewMap is not null
                ? BuildOfflineModelFromMap(
                    _draftViewMap, bundle.Manifest.TargetExe)
                : null;
            if (offlineRoot is not null)
            {
                StopCaptureAvailabilityMonitoring();
                _capturedElement = null;
                _selected = null;
                _selectedNode = null;
                _selectedOffline = false;
                _treeRoot = offlineRoot;
                ComputeNodeGlyphs(offlineRoot);
                ApplyTree(offlineRoot, IntPtr.Zero, WindowNode.NoHighlightBrush);
                QueueDraftMarksRefresh();
            }
            if (liveBound)
                StudioLog.Info($"project opened: {projectName} ({traceCount} traces), target live — live tree bound.");
            else if (TargetProcessRunning(bundle.Manifest.TargetExe))
            {
                var miniRoot = FindLiveTargetRoot(bundle.Manifest.TargetExe);
                if (miniRoot != IntPtr.Zero && NativeMethods.IsIconic(miniRoot))
                    StudioLog.Info($"project opened: {projectName} ({traceCount} traces), target minimized — snapshot shown, restore it to go live.");
                else
                    StudioLog.Info($"project opened: {projectName} ({traceCount} traces), target running — snapshot shown, lock it to go live.");
            }
            else
                StudioLog.Info($"project opened: {projectName} ({traceCount} traces), target absent — offline snapshot shown.");
            StatusText.Text = F("Project_OpenedFormat", projectName, traceCount);
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.OpenProjectFileAsync", ex);
            StudioLog.Warn("project open failed: " + ex.Message);
        }
    }

    // Live rebind on open: the lock path without capture side effects.
    // Builds the live tree of a running target, binds map ids (stored
    // traces graft, gone-since-save nodes stay offline) and arms capture
    // monitoring so a fresh trace can be collected right after open.
    // Never starts a trace; the draft view stays on the project overlay.
    // Sticky yellow notice while the project target stays minimized: the
    // tree is a snapshot, not live. Re-asserted wherever the transient
    // foreign-target notice would otherwise clear the bar.
    private void ShowMinimizedTargetNotice()
    {
        var manifest = _projectManifest;
        if (manifest is null || _minimizedNoticeDismissed)
            return;
        _noticeKind = ProjectNoticeKind.Minimized;
        ProjectNoticeBar.Title = T("Project_MinimizedTargetTitle");
        ProjectNoticeBar.Message = F("Project_MinimizedTargetBody",
            ProjectDisplayName(), manifest.TargetExe);
        ProjectNoticeBar.Severity = Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning;
        ProjectNoticeBar.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        ProjectNoticeBar.IsOpen = true;
    }

    private void HideMinimizedTargetNotice()
    {
        ProjectNoticeBar.IsOpen = false;
        ProjectNoticeBar.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        // Условие ушло: закрытая крестиком полоса снова доступна.
        _minimizedNoticeDismissed = false;
        _noticeKind = ProjectNoticeKind.None;
    }

    private bool IsShowingSnapshotTree() => _treeRoot is null || _treeRoot.Hwnd == IntPtr.Zero;

    private async Task<bool> TryBindLiveProjectTargetAsync(ProjectManifest manifest)
    {
        var root = FindLiveTargetRoot(manifest.TargetExe);
        if (root == IntPtr.Zero)
            return false;
        if (NativeMethods.IsIconic(root))
        {
            StudioLog.Info("project live bind declined: target is minimized.");
            ShowMinimizedTargetNotice();
            return false;
        }
        HideMinimizedTargetNotice();
        WindowElement info;
        try
        {
            info = WindowProbe.Describe(root);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("project live target describe failed: " + ex.Message);
            return false;
        }
        var rootOwner = info.RootOwnerHwnd != IntPtr.Zero ? info.RootOwnerHwnd : info.Hwnd;
        WindowNode? tree = null;
        try
        {
            tree = await Task.Run(() => WindowProbe.BuildTree(rootOwner, info.Hwnd));
        }
        catch (Exception ex)
        {
            StudioLog.Warn("project live tree build failed: " + ex.Message);
            return false;
        }
        if (tree is null)
            return false;
        StopCaptureAvailabilityMonitoring();
        _stashedAimTreeRoot = null;
        _hoverRootHwnd = IntPtr.Zero;
        _capturedElement = null;
        _selected = null;
        _selectedNode = null;
        _selectedOffline = false;
        _treeRoot = tree;
        AssignLiveMapIds(tree);
        ComputeNodeGlyphs(tree);
        ApplyTree(tree, info.Hwnd, WindowNode.SelectedHighlightBrush);
        QueueDraftMarksRefresh();
        TargetPillText.Text = info.ExeName + " · " + info.ProcessArch;
        StartCaptureAvailabilityMonitoring(info);
        SelectNodeForEditing(info,
            _treeNodes.TryGetValue(info.Hwnd, out var tn) ? tn.Content as WindowNode : null);
        StudioLog.Info($"project live bound: root={info.ClassName} nodes={CountNodes(tree)}");
        return true;
    }

    // First visible top-level window of the target exe in z-order (what the
    // user sees). Unowned mains preferred; owned popups only as fallback.
    // Minimized (iconic) windows still pass IsWindowVisible but report
    // parked (-32000) geometry, so non-iconic candidates win every tier;
    // an iconic-only match is returned for the caller to decline with
    // a notice (snapshot instead of junk). Bitness must match the manifest,
    // same guard as the aim hit-test.
    private static IntPtr FindLiveTargetRoot(string targetExe)
    {
        var iconicMain = IntPtr.Zero;
        var owned = IntPtr.Zero;
        var iconicOwned = IntPtr.Zero;
        var found = IntPtr.Zero;
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (found != IntPtr.Zero)
                return false;
            if (WindowProbe.IsOwnWindow(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
                return true;
            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (!string.Equals(WindowProbe.ProcessExeOf(pid), targetExe, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!WindowProbe.MatchesStudioArch(hwnd))
                return true;
            var isOwned = NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) != IntPtr.Zero;
            var isIconic = NativeMethods.IsIconic(hwnd);
            if (!isOwned && !isIconic)
            {
                found = hwnd;
                return false;
            }
            if (!isOwned && iconicMain == IntPtr.Zero)
                iconicMain = hwnd;
            else if (isOwned && !isIconic && owned == IntPtr.Zero)
                owned = hwnd;
            else if (isOwned && isIconic && iconicOwned == IntPtr.Zero)
                iconicOwned = hwnd;
            return true;
        }, IntPtr.Zero);
        var root = found != IntPtr.Zero ? found
            : iconicMain != IntPtr.Zero ? iconicMain
            : owned != IntPtr.Zero ? owned : iconicOwned;
        if (root != IntPtr.Zero)
            StudioLog.Info($"project live target: exe={targetExe} hwnd=0x{root.ToInt64():X} " +
                $"class={WindowProbe.ClassNameOf(root)}" +
                (NativeMethods.IsIconic(root) ? " (minimized)" : ""));
        return root;
    }

    public void CloseProject()
    {
        _probe.ClearTargetFilter();
        _projectFilePath = null;
        _projectManifest = null;
        _draftViewIsOverlay = false;
        _draftViewDir = null;
        _draftViewIndex = null;
        _draftViewMap = null;
        _stashedAimTreeRoot = null;
        _hoverRootHwnd = IntPtr.Zero;
        _draftViewExe = "";
        _draftViewArch = "";
        _draftViewPid = 0;
        ProjectNoticeBar.IsOpen = false;
        ProjectNoticeBar.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        _noticeKind = ProjectNoticeKind.None;
        _noticeDismissedHwnd = 0;
        _minimizedNoticeDismissed = false;
        RefreshProjectTitle();
        WriteProjectSessionInfo();
        // Badges/dots belonged to the project index; recompute against
        // nothing so the live tree (if any) shows a clean state.
        QueueDraftMarksRefresh();
        StudioLog.Info("project closed.");
    }

    private string ProjectDisplayName()
    {
        var manifest = _projectManifest;
        if (manifest is not null && !string.IsNullOrWhiteSpace(manifest.Name))
            return manifest.Name;
        return Path.GetFileNameWithoutExtension(_projectFilePath ?? "");
    }

    private void RefreshProjectTitle()
    {
        const string BaseTitle = "GlassUI Studio";
        Title = _projectFilePath is null
            ? BaseTitle
            : BaseTitle + " — " + Path.GetFileName(_projectFilePath);
    }

    // Session card for stage-7 double-click routing: which project (if any)
    // this instance holds. Best effort; a missing workspace disables it.
    private void WriteProjectSessionInfo()
    {
        try
        {
            _workspace?.WriteSessionInfo(_projectFilePath ?? "", _studioHwnd);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            StudioLog.Warn("session info write failed: " + ex.Message);
        }
    }

    private static bool TargetProcessRunning(string exe)
    {
        try
        {
            return Process.GetProcessesByName(
                Path.GetFileNameWithoutExtension(exe)).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    // Last foreign-exe hover for notice re-localization; null clears it.
    private WindowElement? _lastTargetRejected;

    // Что сейчас показывает полоса проекта. Крестик отклоняет уведомление
    // адресно: для конкретной чужой цели (hwnd) или для состояния «цель
    // свёрнута» — остальные уведомления это не подавляет.
    private enum ProjectNoticeKind { None, Foreign, Minimized }

    private ProjectNoticeKind _noticeKind;
    private long _noticeDismissedHwnd;
    private bool _minimizedNoticeDismissed;

    // Yellow project notice: shown while aiming at a foreign exe in project
    // mode, hidden as soon as the cursor returns to the target (null event).
    private void OnProbeTargetRejected(WindowElement? info)
    {
        _lastTargetRejected = info;
        var manifest = _projectManifest;
        if (info is null || manifest is null)
        {
            // Чужая цель ушла из-под курсора: отклонение полосы для неё
            // больше не действует.
            _noticeDismissedHwnd = 0;
            // The minimized-target condition outlives aim sessions: keep its
            // notice instead of clearing the bar while a snapshot is shown.
            if (manifest is not null && IsShowingSnapshotTree())
            {
                var miniRoot = FindLiveTargetRoot(manifest.TargetExe);
                if (miniRoot != IntPtr.Zero && NativeMethods.IsIconic(miniRoot))
                {
                    ShowMinimizedTargetNotice();
                    return;
                }
            }
            HideMinimizedTargetNotice();
            return;
        }
        // Полосу закрыли крестиком именно для этой чужой цели — не возвращаем.
        var foreignHwnd = info.Hwnd.ToInt64();
        if (_noticeDismissedHwnd != 0 && _noticeDismissedHwnd == foreignHwnd)
            return;
        _noticeKind = ProjectNoticeKind.Foreign;
        ProjectNoticeBar.Title = T("Project_ForeignTargetTitle");
        ProjectNoticeBar.Message = F("Project_ForeignTargetBody",
            ProjectDisplayName(),
            manifest.TargetExe,
            info.ExeName);
        ProjectNoticeBar.Severity = Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning;
        ProjectNoticeBar.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        ProjectNoticeBar.IsOpen = true;
    }

    // Крестик полосы проекта: отклоняет только показанное уведомление
    // (чужую цель — по hwnd, свёрнутую цель — по состоянию).
    private void ProjectNoticeBar_CloseButtonClick(
        Microsoft.UI.Xaml.Controls.InfoBar sender, object args)
    {
        if (_noticeKind == ProjectNoticeKind.Minimized)
            _minimizedNoticeDismissed = true;
        else if (_noticeKind == ProjectNoticeKind.Foreign && _lastTargetRejected is { } rejected)
            _noticeDismissedHwnd = rejected.Hwnd.ToInt64();
        _noticeKind = ProjectNoticeKind.None;
        sender.IsOpen = false;
        sender.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        StudioLog.Info("project notice dismissed by user");
    }
}
