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
using Microsoft.UI.Xaml;

namespace GlassUIStudio;

public sealed partial class MainWindow
{
    private string? _projectFilePath;
    private ProjectManifest? _projectManifest;

    // True while the shown tree is bound to the project overlay
    // (workspace project\ baseline + draft\), not to a free draft.
    private bool _draftViewIsOverlay;

    // Крестик уведомления «окно цели свёрнуто»: не возвращаем до смены состояния.
    private bool _minimizedNoticeDismissed;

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
        // Новый проект — новый лес: группы прошлого проекта здесь не живут
        // (свои окна придут из карты и живого окна этого проекта).
        ClearWindowGroups();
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
    // announce: false — открытие сразу после сохранения: зелёное уведомление о
    // записи файла уже показано, второе на ту же секунду только мигало бы.
    public void OpenProjectFile(string filePath, bool announce = true) =>
        _ = OpenProjectFileAsync(filePath, announce);

    private async Task OpenProjectFileAsync(string filePath, bool announce)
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
            _minimizedNoticeDismissed = false;
            _projectTargetFound = false;
            _projectTargetMinimized = false;
            _projectTreeUnavailable = false;
            _closedGroupsNoticeShown = -1;
            // Новая сессия — чистый лист: всё, что успело накопиться за прошлый
            // сеанс (полосы, очередь зеркала, карточка), снимается до того, как
            // проект покажет своё. Крестик не имитируем, поэтому условие, которое
            // ещё в силе, поднимется заново на дереве проекта.
            ClearAllNotices();
            _archWarningDismissedHwnd = 0;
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
            // Без живого окна сохранённые корневые записи карты показываются
            // закрытыми группами — теми же окнами цели, что были захвачены, с
            // доступными трассами. Это не один синтетический контейнер: монитор
            // и уведомления работают по группам, и вернувшееся окно обновляет
            // свою группу на месте.
            if (!liveBound)
            {
                StopCaptureAvailabilityMonitoring();
                _capturedElement = null;
                _selected = null;
                _selectedNode = null;
                _selectedOffline = false;
                // BindOfflineForest показывает лес и сам ставит метки трасс.
                BindOfflineForest();
            }
            // Списки трасс принадлежат открытому проекту: всё, что в них осталось
            // от прошлого сеанса или другого опыта, закрывается здесь же.
            ResetTraceListsForProject();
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
            // Зелёное общее уведомление: проект открыт. Кнопки действия нет,
            // поэтому в штатном месте оно не закрепляется — только зеркало.
            // Объявляется первым: очередь зеркала идёт в порядке показа, и
            // событие («проект открыт») стоит перед состоянием («окно цели не
            // найдено»). Иначе жёлтая карточка успевала выехать раньше зелёной и
            // уезжала в штатное место, не додержав свои три секунды.
            if (announce)
                ShowNotice("project-opened", StudioNoticeSeverity.Success,
                    title: "", message: F("Project_OpenedFormat", projectName, traceCount));
            // Отсюда и до закрытия проекта состояние окна цели ведётся
            // таймером: маркеры и возврат к живому дереву.
            StartProjectTargetMonitoring();
            StatusText.Text = F("Project_OpenedFormat", projectName, traceCount);
            // Окно цели не найдено — жёлтое уведомление с кнопкой «Найти окно»:
            // анализ возобновится, как только пользователь запустит процесс.
            // Решает это состояние, посчитанное автопоиском (StartProjectTargetMonitoring
            // выше), а не отдельная проверка процесса здесь.
            ApplyProjectTargetNotices();
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.OpenProjectFileAsync", ex);
            StudioLog.Warn("project open failed: " + ex.Message);
        }
    }

    // ── Уведомления проекта ────────────────────────────────────────────────

    // Ключи уведомлений проекта: одно и то же состояние не плодит полосы.
    private const string MinimizedNoticeKey = "project-minimized";
    private const string TargetMissingNoticeKey = "project-target-missing";
    // Сводное уведомление по группам окон: одно на состояние, а не по одному
    // на закрытое окно (окон может быть много, полоса одна).
    private const string ClosedGroupsNoticeKey = "project-groups-closed";

    // ── Состояние окна цели ────────────────────────────────────────────────
    //
    // Одно состояние на весь проект: окно цели найдено или нет, и свёрнуто ли
    // оно. Ставит его автопоиск (RefreshProjectTargetWindowState, раз в секунду),
    // а уведомления цели лишь подстраиваются под флаги в ApplyProjectTargetNotices.
    // Отдельных проверок «есть ли окно» больше нет: раньше каждый показ решал это
    // заново и уведомление об отсутствии окна переживало находку.
    private bool _projectTargetFound;
    private bool _projectTargetMinimized;
    // Группы окон цели: сколько закрыто из скольких — из этого считается
    // сводное уведомление.
    private int _projectClosedGroups;
    private int _projectTotalGroups;
    private int _closedGroupsNoticeShown = -1;

    // Единственное место, где решается судьба уведомлений цели. Окно нашлось —
    // «Найти окно» уничтожается совсем: и полоса в штатном месте, и карточка,
    // если на тот момент существует только она. Состояние на месте — уведомление
    // не переобъявляется, иначе карточка заново отсчитывала бы свой срок каждую
    // секунду и висела бы вечно.
    private void ApplyProjectTargetNotices()
    {
        if (_projectManifest is null)
            return;
        if (_projectTargetFound)
            HideProjectTargetMissingNotice();
        else if (!_notices.ContainsKey(TargetMissingNoticeKey))
            ShowProjectTargetMissingNotice();
        if (_projectTargetFound && _projectTargetMinimized)
        {
            if (!_notices.ContainsKey(MinimizedNoticeKey))
                ShowMinimizedTargetNotice();
        }
        else
            HideMinimizedTargetNotice();
        // Часть окон цели закрыта, часть на экране: одно сводное уведомление на
        // состояние. Переобъявляется только при смене счёта, иначе карточка
        // зеркала начинала бы свой срок заново каждую секунду.
        if (_projectTargetFound && _projectTotalGroups > 1 && _projectClosedGroups > 0)
        {
            if (_closedGroupsNoticeShown != _projectClosedGroups)
            {
                _closedGroupsNoticeShown = _projectClosedGroups;
                ShowClosedGroupsNotice();
            }
        }
        else if (_closedGroupsNoticeShown != -1)
        {
            _closedGroupsNoticeShown = -1;
            HideNotice(ClosedGroupsNoticeKey);
        }
    }

    // Жёлтое уведомление «часть окон цели закрыта»: узлы и трассы закрытых
    // окон остаются в проекте, а вернувшееся окно оживляет свою группу на
    // месте. Кнопки действия нет: искать нечего — окна закрыты сами.
    private void ShowClosedGroupsNotice()
    {
        var manifest = _projectManifest;
        if (manifest is null)
            return;
        ShowNotice(ClosedGroupsNoticeKey, StudioNoticeSeverity.Caution,
            T("Project_ClosedGroupsTitle"),
            F("Project_ClosedGroupsBody",
                _projectClosedGroups, _projectTotalGroups, manifest.TargetExe),
            condition: () => _projectClosedGroups > 0);
    }

    // Флаги состояния и уведомления — одним проходом, чтобы они не разъезжались.
    private void UpdateProjectTargetState(TargetWindowState state)
    {
        _projectTargetFound = state != TargetWindowState.Absent;
        _projectTargetMinimized = state == TargetWindowState.Minimized;
        // Счёт закрытых групп считается в том же проходе: уведомления цели не
        // должны разъезжаться с состоянием окна.
        (_projectClosedGroups, _projectTotalGroups) = CountClosedWindowGroups();
        ApplyProjectTargetNotices();
    }

    // Жёлтое уведомление, пока окно цели проекта свёрнуто: дерево — снимок,
    // анализ невозможен. Кнопка «Восстановить» разворачивает окно и сразу
    // подключает живое дерево.
    private void ShowMinimizedTargetNotice()
    {
        var manifest = _projectManifest;
        if (manifest is null || _minimizedNoticeDismissed)
            return;
        ShowNotice(MinimizedNoticeKey, StudioNoticeSeverity.Caution,
            title: "",
            message: F("Project_MinimizedTargetBody",
                ProjectDisplayName(), manifest.TargetExe),
            actionText: T("Project_RestoreWindowAction"),
            action: RestoreProjectTargetWindow,
            onDismissed: () => _minimizedNoticeDismissed = true,
            condition: () => _projectTargetMinimized);
    }

    private void HideMinimizedTargetNotice()
    {
        HideNotice(MinimizedNoticeKey);
        // Условие ушло: закрытое крестиком уведомление снова доступно.
        _minimizedNoticeDismissed = false;
    }

    // «Восстановить»: разворачиваем окно цели и сразу подключаем живое дерево.
    // Развернуть нечего — показываем уведомление «Найти окно».
    private async void RestoreProjectTargetWindow()
    {
        var manifest = _projectManifest;
        if (manifest is null)
            return;
        var root = FindLiveTargetRoot(manifest.TargetExe);
        if (root == IntPtr.Zero)
        {
            // Окно не нашлось — состояние (и его уведомление) ставится одним
            // проходом, как у автопоиска: устаревший флаг «окно есть» иначе
            // погасил бы только что показанное уведомление.
            UpdateProjectTargetState(TargetWindowState.Absent);
            return;
        }
        if (NativeMethods.IsIconic(root))
            NativeMethods.ShowWindow(root, NativeMethods.SW_RESTORE);
        if (await TryBindLiveProjectTargetAsync(manifest))
            ResetTraceListsForProject();
    }

    // Жёлтое уведомление «окно проекта не найдено» с кнопкой «Найти окно»:
    // после загрузки проекта без живого окна анализ возобновляется, как только
    // пользователь запустит процесс.
    private void ShowProjectTargetMissingNotice()
    {
        var manifest = _projectManifest;
        if (manifest is null)
            return;
        ShowNotice(TargetMissingNoticeKey, StudioNoticeSeverity.Caution,
            T("Project_TargetMissingTitle"),
            F("Project_TargetMissingBody", manifest.TargetExe, ProjectDisplayName()),
            actionText: T("Project_FindWindowAction"),
            action: FindProjectWindow,
            // Окно нашлось — уведомление не возвращается ни полосой, ни карточкой:
            // условием владеет автопоиск, а не каждый показ заново.
            condition: () => !_projectTargetFound);
    }

    private void HideProjectTargetMissingNotice() => HideNotice(TargetMissingNoticeKey);

    // «Найти окно» (уведомление и меню корневого узла дерева): ищем окно цели
    // среди окон верхнего уровня, разворачиваем свёрнутое и подключаем живое
    // дерево к анализу; не нашли — строка состояния просит запустить процесс.
    private async void FindProjectWindow()
    {
        var manifest = _projectManifest;
        if (manifest is null)
        {
            StatusText.Text = T("Project_NoProject");
            return;
        }
        var root = FindLiveTargetRoot(manifest.TargetExe);
        if (root == IntPtr.Zero)
        {
            StatusText.Text = F("Project_TargetMissingStatus", manifest.TargetExe);
            UpdateProjectTargetState(TargetWindowState.Absent);
            return;
        }
        if (NativeMethods.IsIconic(root))
            NativeMethods.ShowWindow(root, NativeMethods.SW_RESTORE);
        var bound = await TryBindLiveProjectTargetAsync(manifest);
        if (!bound)
            return;
        // Окно нашлось: флаг и уведомления — там же, где их ведёт автопоиск.
        UpdateProjectTargetState(TargetWindowState.Live);
        // Дерево сменилось на живое: списки трасс снова принадлежат проекту и
        // показывают трассу узла с выделением по умолчанию — ровно как при
        // открытии проекта, когда окно нашлось сразу. Дальше клики по узлам
        // идут тем же путём, что и там.
        ResetTraceListsForProject();
        StatusText.Text = F("Project_TargetConnectedFormat", manifest.TargetExe);
    }

    // Смена языка: живые уведомления проекта пересобираются из T()/F().
    // Состояние пересчитывается тем же путём, что и у автопоиска, поэтому
    // устаревшее уведомление здесь появиться не может.
    private void RefreshProjectNotices()
    {
        if (_projectManifest is null)
            return;
        UpdateProjectTargetState(CurrentTargetWindowState());
        // Стоящие уведомления перечитывают текст: тот же ключ обновляет полосу и
        // карточку на месте.
        if (!_projectTargetFound)
            ShowProjectTargetMissingNotice();
        else if (_projectTargetMinimized)
            ShowMinimizedTargetNotice();
    }

    // Снимок: за строками нет живого окна — его не было вовсе (проект открыт без
    // цели) или оно закрылось, а HWND в модели остался. Такой «мёртвый» корень
    // считается снимком в том числе для автопоиска: новое окно цели привяжется
    // тем же путём, что и при открытии проекта.
    private bool IsShowingSnapshotTree() =>
        _treeRoot is null ||
        (_windowGroups.Count > 0
            // Лес — снимок, только когда ни одно его окно не живо.
            ? !HasLiveGroupWindow()
            : _treeRoot.Hwnd == IntPtr.Zero || !NativeMethods.IsWindow(_treeRoot.Hwnd));

    // Списки трасс принадлежат проекту: и при открытии, и когда живое дерево
    // привязывается позже (кнопки «Найти окно» и «Восстановить»).
    // Строки, вкладки потоков и плоский вид закрываются сразу, а затем
    // показывается сохранённая трасса узла, который выделен по умолчанию, —
    // первого узла показанного дерева. Если у него трассы нет, списки остаются
    // пустыми: чужой или прошлой трассы в них быть не может.
    private void ResetTraceListsForProject()
    {
        // Недочитанная трасса прошлого сеанса не должна приехать поверх проекта.
        _snapshotLoadGeneration++;
        HideTraceViewBuildPanel();
        ClearTraceSession();
        // Счётчик потерянных записей принадлежит прошлой сессии: пока запись не
        // идёт, он сбрасывается вместе со списками.
        if (!_customCapturing)
        {
            _customOverflow = false;
            _customLostRecords = 0;
        }
        UpdateTraceUiState();
        UpdateCustomStatus();
        var node = DefaultSelectedNode();
        if (node is null)
        {
            StudioLog.Info("project opened: no tree node to show, trace lists are empty.");
            return;
        }
        var mode = _traceStimulusMode;
        var hasTrace = node.MapId.Length != 0 &&
            _draftViewIndex?.TryGetTraceFile(node.MapId, (int)mode, out _) == true;
        StudioLog.Info($"project opened: trace lists reset for node id={node.MapId} " +
            $"mode={(TraceStimulusMode)mode} stored={hasTrace}.");
        // Режим — как у клика по узлу: показывается то, что сохранено у этого
        // узла, а не то, что осталось в комбобоксе от прошлого опыта.
        var info = DraftElementForNode(node);
        SyncStimulusModeToStoredTrace(node, info);
        LoadStoredTraceForNode(info, node);
    }

    // Узел с выделением по умолчанию: выбранный, иначе первый узел дерева —
    // дерево строит именно его и выделение стоит на нём до первого клика.
    private WindowNode? DefaultSelectedNode()
    {
        if (_selectedNode is { } selected)
            return selected;
        foreach (var treeNode in WindowTreeView.RootNodes)
        {
            // Лес групп: корень может быть контейнером — тогда берётся первое
            // окно первой группы, у контейнера трасс не бывает.
            if (treeNode.Content is WindowNode node)
                return FirstWindowNode(node) ?? node;
        }
        return _treeRoot is null ? null : FirstWindowNode(_treeRoot) ?? _treeRoot;
    }

    // Live rebind on open: the lock path without capture side effects.
    // Builds the live tree of a running target, binds map ids (stored
    // traces graft, gone-since-save nodes stay offline) and arms capture
    // monitoring so a fresh trace can be collected right after open.
    // Never starts a trace; the draft view stays on the project overlay.
    private async Task<bool> TryBindLiveProjectTargetAsync(ProjectManifest manifest)
    {
        // Тик состояния окна и кнопки «Найти окно»/«Восстановить» не должны
        // строить дерево одновременно: второй вход отвечает «не вышло».
        if (_projectLiveBindRunning)
            return false;
        _projectLiveBindRunning = true;
        try
        {
            return await BindLiveProjectTargetCoreAsync(manifest);
        }
        finally
        {
            _projectLiveBindRunning = false;
        }
    }

    private bool _projectLiveBindRunning;

    private async Task<bool> BindLiveProjectTargetCoreAsync(ProjectManifest manifest)
    {
        var root = FindLiveTargetRoot(manifest.TargetExe);
        if (root == IntPtr.Zero)
            return false;
        // Окно нашлось — это и есть состояние проекта: уведомление об отсутствии
        // окна (полоса или карточка) снимается сразу, не дожидаясь конца привязки.
        var minimized = NativeMethods.IsIconic(root);
        UpdateProjectTargetState(minimized
            ? TargetWindowState.Minimized
            : TargetWindowState.Live);
        if (minimized)
        {
            StudioLog.Info("project live bind declined: target is minimized.");
            return false;
        }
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
        // Привязка id и поиск сохранённых трасс читают черновик проекта
        // (baseline + draft). Открытие проекта их уже прочитало, но живое
        // дерево связывается и позже — кнопкой «Найти окно» и «Восстановить»,
        // когда в виде мог остаться чужой (или пустой) индекс: тогда узлы
        // получали id, которых нет в проекте, и сохранённые трассы не
        // находились. Лечим вид здесь, до раздачи id.
        if (!_draftViewIsOverlay || _draftViewDir is null ||
            _draftViewIndex is null || _draftViewMap is null)
        {
            StudioLog.Warn("project live bind: draft view is not the project overlay; rebinding it.");
            BindProjectDraftView();
        }
        // Привязка идёт тем же путём, что захват: окно становится группой леса,
        // прочие независимые окна цели собираются рядом, а закрытые записи карты
        // (в том числе других окон) остаются группами со своими трассами.
        ClearWindowGroups();
        AdoptCapturedWindow(tree, rootOwner);
        await CaptureSiblingWindowsAsync(info.ProcessId, rootOwner);
        // Новое дерево собрано с живого окна: пометка «окна нет» снята вместе с ним.
        _projectTreeUnavailable = false;
        PresentWindowForest(info.Hwnd);
        QueueDraftMarksRefresh();
        TargetPillText.Text = info.ExeName + " · " + info.ProcessArch;
        StartCaptureAvailabilityMonitoring(info);
        SelectNodeForEditing(info,
            _treeNodes.TryGetValue(info.Hwnd, out var tn) ? tn.Content as WindowNode : null);
        StudioLog.Info($"project live bound: root={info.ClassName} nodes={CountNodes(tree)} " +
            $"overlay={_draftViewIsOverlay} map={_draftViewMap?.Entries.Count ?? 0} " +
            $"index={(_draftViewIndex is null ? "none" : "ok")}");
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

    // Состояние окна цели проверяется раз в секунду, пока проект открыт.
    // Маркеры дерева (жёлтые у свёрнутой цели) и переход на живое дерево,
    // когда окно снова на экране, — единственное, что от него зависит:
    // снимок остаётся рабочим деревом с доступными трассами.
    private DispatcherTimer? _projectTargetTimer;

    private void StartProjectTargetMonitoring()
    {
        StopProjectTargetMonitoring();
        _projectTargetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _projectTargetTimer.Tick += OnProjectTargetTick;
        _projectTargetTimer.Start();
        RefreshProjectTargetWindowState();
    }

    private void StopProjectTargetMonitoring()
    {
        if (_projectTargetTimer is null)
            return;
        _projectTargetTimer.Stop();
        _projectTargetTimer.Tick -= OnProjectTargetTick;
        _projectTargetTimer = null;
    }

    private void OnProjectTargetTick(object? sender, object? e) =>
        RefreshProjectTargetWindowState();

    private void RefreshProjectTargetWindowState()
    {
        var manifest = _projectManifest;
        if (manifest is null)
            return;
        var state = CurrentTargetWindowState();
        // Флаги «окно есть/нет» и уведомления цели ведёт этот тик — больше никто.
        UpdateProjectTargetState(state);
        // Лес групп: маркеры ставит каждая группа по своему окну, общего флага
        // «свёрнуто» нет (одно окно на экране, другое свернули).
        if (_windowGroups.Count == 0)
            SetTargetMinimized(_treeRoot, state == TargetWindowState.Minimized);
        // Окно закрылось или вернулось: маркеры говорят об этом сразу, не
        // дожидаясь, пока автопоиск пересоберёт живое дерево.
        ApplyProjectTreeAvailability(state);
        // Снимок — не приговор: окно цели снова на экране, значит студия
        // снова показывает живое дерево, и карточки возвращаются к живой
        // геометрии. Свёрнутое или закрытое окно бинд не проходит, а идущая
        // запись или разбор дерево под собой не меняют.
        if (state != TargetWindowState.Live || !IsShowingSnapshotTree())
            return;
        if (_customCapturing || _traceAnalysisRunning)
            return;
        _ = BindProjectLiveTreeAsync(manifest);
    }

    // Дерево, оставшееся от закрытого окна, не должно выглядеть живым: узлы
    // получают красный маркер missing, а когда окно вернулось — снова настоящие.
    // Строки при этом остаются рабочими: выбор, трассы и карточки доступны.
    // Работаем только на переходах: пока окно на месте, перечисление HWND не
    // повторяется каждый тик.
    private bool _projectTreeUnavailable;

    private void ApplyProjectTreeAvailability(TargetWindowState state)
    {
        // Лес групп: у каждой группы своё окно, поэтому и маркеры у неё свои.
        // Закрытие одного окна не гасит остальные, а его собственные трассы
        // остаются доступны.
        if (_windowGroups.Count > 0)
        {
            _projectTreeUnavailable = state == TargetWindowState.Absent;
            RefreshAllGroupMarkers();
            return;
        }
        var root = _treeRoot;
        if (root is null || root.Hwnd == IntPtr.Zero)
            return;
        if (state == TargetWindowState.Absent)
        {
            if (_projectTreeUnavailable)
                return;
            _projectTreeUnavailable = true;
            WindowProbe.MarkWindowTreeUnavailable(root);
            return;
        }
        if (!_projectTreeUnavailable)
            return;
        _projectTreeUnavailable = false;
        WindowProbe.RefreshWindowTreeAvailability(root);
    }

    // Живой бинд по возвращении окна идёт тем же путём, что «Найти окно» и
    // «Восстановить»: тот же бинд и те же списки трасс проекта после него.
    private async Task BindProjectLiveTreeAsync(ProjectManifest manifest)
    {
        if (!await TryBindLiveProjectTargetAsync(manifest))
            return;
        StudioLog.Info("project target window is back; live tree bound.");
        // Уведомления цели уже сняты биндом (UpdateProjectTargetState): окно
        // найдено, значит «Найти окно» и «Восстановить» больше не о чем.
        ResetTraceListsForProject();
    }

    // Сохранение поверх открытого файла не переоткрывает проект, поэтому
    // рабочая копия приводится к записанному здесь же: baseline пересобирается
    // из того же бандла, что ушёл в архив, черновик очищается, индекс вида и
    // точки узлов перечитываются. Иначе baseline оставался старым, черновик —
    // с записанными трассами, и янтарная точка «несохранено» продолжала
    // гореть при уже сохранённом проекте. Дерево, выделение и показанная
    // трасса не трогаются: содержимое то же, меняется только происхождение.
    private async Task RebaseWorkingCopyAfterSaveAsync(ProjectWorkspace workspace, ProjectBundle bundle)
    {
        var rebased = await Task.Run(() =>
        {
            if (!ProjectWorkingCopy.UnpackBundle(bundle, workspace.ProjectDir, out var error))
            {
                StudioLog.Warn("project save: baseline rebase failed: " + error);
                return false;
            }
            ProjectWorkspace.TryDeleteTree(workspace.DraftDir);
            try
            {
                // Каталог черновика остаётся на месте, пустым: его наличие —
                // часть раскладки рабочей копии, и следующий захват пишет в него.
                Directory.CreateDirectory(workspace.DraftDir);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                StudioLog.Warn("project save: draft dir recreate failed: " + ex.Message);
            }
            return true;
        }).ConfigureAwait(true);
        if (!rebased)
            return;
        // Индекс — оверлей baseline+черновик; после пересборки baseline в нём
        // не остаётся ни одной черновой трассы, поэтому точек больше нет.
        RefreshDraftViewIndex();
        QueueDraftMarksRefresh();
        StudioLog.Info("project save: working copy rebased, unsaved marks cleared.");
    }

    // Закрытие проекта — возврат к состоянию старта: ни цели, ни дерева, ни
    // трасс, ни уведомлений, ни выбранного элемента. Файл проекта остаётся на
    // диске, рабочая копия в workspace больше не нужна и удаляется.
    public void CloseProject()
    {
        StopProjectTargetMonitoring();
        // Захват и запись принадлежат прежнему состоянию: закрытый проект не
        // оставляет ни прицела, ни идущей записи.
        if (_probeState != ProbeService.ProbeState.Idle)
            _probe.CancelProbe();
        if (_customCapturing)
            _ = CustomDeactivateAsync("Trace_StopManual");
        _probe.ClearTargetFilter();
        _projectFilePath = null;
        _projectManifest = null;
        _draftViewIsOverlay = false;
        _draftViewDir = null;
        _draftViewIndex = null;
        _draftViewMap = null;
        ClearWindowGroups();
        _stashedAimTreeRoot = null;
        _hoverRootHwnd = IntPtr.Zero;
        _draftViewExe = "";
        _draftViewArch = "";
        _draftViewPid = 0;
        _minimizedNoticeDismissed = false;
        // Состояния цели у закрытого проекта нет: флаги автопоиска — исходные.
        _projectTargetFound = false;
        _projectTargetMinimized = false;
        _projectTreeUnavailable = false;
        // Счёт групп закрытого проекта не переживает: сводное уведомление
        // объявится заново, только когда его снова будет о чём сказать.
        _projectClosedGroups = 0;
        _projectTotalGroups = 0;
        _closedGroupsNoticeShown = -1;
        // Окно — как после запуска студии: уведомления сняты, списки трасс
        // пусты, дерево и выбранный элемент убраны, поиск закрыт, фильтр снят.
        ClearAllNotices();
        ClearTraceSession();
        ClearCapturedTarget();
        ClearElementCard();
        SetTraceSearchBarVisible(false);
        if (TreeFilterBox is not null)
            TreeFilterBox.Text = "";
        _selectedOffline = false;
        UpdateTraceUiState();
        UpdateTraceViewToggles();
        // Рабочая копия проекта (baseline и черновик) — не нужна до следующего
        // открытия, при котором проект распакуется заново.
        var ws = _workspace;
        if (ws is not null)
        {
            ProjectWorkspace.TryDeleteTree(ws.ProjectDir);
            ProjectWorkspace.TryDeleteTree(ws.DraftDir);
            // Каталоги остаются на месте, пустыми: их наличие — часть раскладки
            // рабочей копии экземпляра.
            try
            {
                Directory.CreateDirectory(ws.ProjectDir);
                Directory.CreateDirectory(ws.DraftDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                StudioLog.Warn("project workspace dirs unavailable after close: " + ex.Message);
            }
        }
        RefreshProjectTitle();
        WriteProjectSessionInfo();
        // Badges/dots belonged to the project index; recompute against
        // nothing so the live tree (if any) shows a clean state.
        QueueDraftMarksRefresh();
        StatusText.Text = ReadyStatusText();
        // Снятие прицела отвечает своей строкой состояния асинхронно: строку
        // старта возвращаем уже после неё.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_projectFilePath is null && _probeState == ProbeService.ProbeState.Idle)
                StatusText.Text = ReadyStatusText();
        });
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

    // Показ снимка вместо живого дерева: единственное состояние проекта,
    // которое держит уведомление. Отдельного уведомления «цель вне проекта»
    // нет — такая ситуация в рабочем сценарии не возникает: чужая цель просто
    // отклоняется курсором запрета и отказом захвата.
    private void OnProbeTargetRejected(WindowElement? info)
    {
        // Состояние снимка проверяем на уходе курсора с чужой цели: под
        // курсором ничего не изменилось, а перечисление окон стоит времени.
        if (info is not null)
            return;
        var manifest = _projectManifest;
        if (manifest is null || !IsShowingSnapshotTree())
            return;
        // Состояние цели считает тот же автопоиск, а уведомления подстраиваются
        // под его флаг: свёрнутая цель — жёлтое уведомление, и только оно.
        UpdateProjectTargetState(CurrentTargetWindowState());
    }
}
