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

    // Зеркало GlassShared::GlassPatchWindowMatches (этап 3): класс exact/prefix,
    // родитель, popup (info.IsPopup считается тем же правилом, что нативно),
    // styleMask. Нормализация класса остаётся платформенной (её в студии нет).
    private static bool RuleMatches(GlassPatchRule rule, WindowElement info, string parentClass, uint style)
    {
        var classOk = string.Equals(rule.Match.Class, info.ClassName, StringComparison.OrdinalIgnoreCase);
        if (!classOk)
            return false;
        if (!string.IsNullOrEmpty(rule.Match.ParentClass) &&
            !string.Equals(rule.Match.ParentClass, parentClass, StringComparison.OrdinalIgnoreCase))
            return false;
        if (rule.Match.Popup is { } popup && popup != info.IsPopup)
            return false;
        if (!string.IsNullOrEmpty(rule.Match.StyleMask))
        {
            if (!TryParseMask(rule.Match.StyleMask, out var mask, out _) || (style & mask) != mask)
                return false;
        }
        return true;
    }

    private void InspectorField_Changed(object sender, RoutedEventArgs e)
    {
        // classification fields only; trace hooks are independent.
        // Тоггл области действия сразу перерисовывает объяснение словами.
        UpdateScopeWords();
    }

    private void InspectorField_Changed(object sender, SelectionChangedEventArgs e)
    {
    }

    private void KindCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loadingInspector)
            StudioLog.Info("kind selected: " + SelectedKind());
    }

    private void InspectorText_Changed(object sender, TextChangedEventArgs e)
    {
    }

    private bool _traceStimulusWide = true;

    // Подпись «Путь трассировки» и комбобокс — в одной строке напротив
    // друг друга, пока хватает ширины (подпись + отступ + минимум
    // комбобокса); уже — комбобокс уходит на вторую строку во всю
    // ширину карточки. Кнопка трассы живёт внизу карточки отдельно.
    private void TraceStimulusRow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateTraceStimulusLayout(e.NewSize.Width);
    }

    private void UpdateTraceStimulusLayout(double availableWidth)
    {
        if (availableWidth <= 0)
            return;
        var wide = availableWidth >= TraceStimulusLabelText.ActualWidth + 8 + TraceStimulusCombo.MinWidth;
        if (wide == _traceStimulusWide)
            return;
        _traceStimulusWide = wide;
        if (wide)
        {
            Grid.SetRow(TraceStimulusCombo, 0);
            Grid.SetColumn(TraceStimulusCombo, 1);
            Grid.SetColumnSpan(TraceStimulusCombo, 1);
        }
        else
        {
            Grid.SetRow(TraceStimulusCombo, 1);
            Grid.SetColumn(TraceStimulusCombo, 0);
            Grid.SetColumnSpan(TraceStimulusCombo, 2);
        }
    }

    // Подсказка под комбобоксом: что анализируется в выбранном режиме
    // и как с ним работать. Обновляется при выборе режима и при смене
    // языка (ApplyLanguage).
    private void UpdateTraceStimulusHint()
    {
        TraceStimulusHint.Text = T(_traceStimulusMode switch
        {
            TraceStimulusMode.Hover => "Trace_StimulusHintHover",
            TraceStimulusMode.Scroll => "Trace_StimulusHintScroll",
            TraceStimulusMode.Select => "Trace_StimulusHintSelect",
            _ => "Trace_StimulusHintDefault",
        });
    }

    private void TraceStimulus_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TraceStimulusCombo.SelectedIndex < 0)
            return;
        _traceStimulusMode = (TraceStimulusMode)TraceStimulusCombo.SelectedIndex;
        UpdateTraceStimulusHint();
        if (_probe is not null)
            _probe.MoveCursorAwayOnLock = _autoProbe;
        StudioLog.Info($"trace stimulus mode={_traceStimulusMode}");
    }

    private void TraceMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingInspector)
            return;
        UpdateTracePreview();
    }

    // Служебные вызовы paint-цикла: ничего не рисуют, в вердикт «Авто» не входят.
    private static bool IsServiceApi(string api) => api switch
    {
        "user32!BeginPaint" or "user32!EndPaint" or "user32!GetDC" or
        "user32!ReleaseDC" or "gdi32!SetBkColor" => true,
        _ => false,
    };

    // Блиты готового bitmap: признак рисования в буфер мимо темы.
    private static bool IsBlitApi(string api) => api switch
    {
        "gdi32!BitBlt" or "gdi32!StretchBlt" or "gdi32!StretchDIBits" or
        "gdi32!TransparentBlt" or "msimg32!AlphaBlend" => true,
        _ => false,
    };

    // Имя GlassControlKind для статус-текстов исхода предпросмотра
    // (значения — GlassShared/include/GlassControlKind.h).
    private static string PreviewKindName(int kind) => kind switch
    {
        1 => "Button", 2 => "WinForms_Button", 3 => "Static", 4 => "ComboLBox",
        5 => "ComboBox", 6 => "Toolbar", 7 => "MonthCal", 8 => "DirectUI",
        9 => "TreeView", 10 => "ListView", 11 => "Rebar", 12 => "TabControl",
        13 => "Header", 14 => "WinForms_ListView", 15 => "WinForms_Window",
        16 => "NetUI", 17 => "NetUiToolWindow", 18 => "InternetExplorer_Server",
        19 => "Edit", 20 => "WinForms_Edit", 21 => "RichEdit20W",
        22 => "WinForms_RichEdit20W", 23 => "RichEdit50W", 24 => "WinForms_RichEdit50W",
        25 => "ScrollBar", 26 => "ListBox", 27 => "WinForms_ListBox",
        28 => "StatusBar", 29 => "ProgressBar", 30 => "DateTimePicker",
        32 => "TrackBar", 33 => "WinForms_Static", 34 => "WinForms_ComboBox",
        35 => "WinForms_DateTimePicker", 36 => "UpDown", 37 => "Root",
        _ => "#" + kind,
    };

    private async void AutoPreview_Click(object sender, RoutedEventArgs e)
    {
        StudioLog.Info("auto preview clicked");
        if (_doc is null || _selected is null)
        {
            StatusText.Text = T("Status_NeedLocked");
            return;
        }
        var info = _selected;
        var role = SelectedRole();
        var kind = SelectedKind();
        if (string.IsNullOrEmpty(role) || string.IsNullOrEmpty(kind))
        {
            StatusText.Text = T("Status_SelectRoleKind");
            return;
        }
        if (kind != "Unknown")
        {
            // «Авто» — только для неклассифицированных элементов: платформа
            // сама классифицирует окно по временному правилу. Известному типу
            // нужно ручное правило с хуками (иначе Auto затёр бы его пустыми).
            StatusText.Text = T("Auto_HintManualKind");
            return;
        }
        uint styleMask = 0;
        var styleText = StyleMaskBox.Text;
        if (!string.IsNullOrWhiteSpace(styleText) && !TryParseMask(styleText, out styleMask, out _))
        {
            StatusText.Text = T("Status_InvalidStyleMask");
            return;
        }
        if (AllProcessesToggle.IsOn)
        {
            _doc.Scope = "all";
            _doc.Process = null;
        }
        else
        {
            _doc.Scope = "process";
            if (_doc.Process is null ||
                !string.Equals(_doc.Process.Exe, info.ExeName, StringComparison.OrdinalIgnoreCase))
                _doc.Process = new GlassPatchProcess { Exe = info.ExeName };
        }
        var parentClass = ParentClassBox.Text.Trim();
        var normalizedMask = string.IsNullOrWhiteSpace(styleText) ? "" : "0x" + styleMask.ToString("X8");
        var existing = _doc.Rules.FindIndex(r =>
            string.Equals(r.Match.Class, info.ClassName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Match.ParentClass ?? "", parentClass, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Match.StyleMask ?? "", normalizedMask, StringComparison.OrdinalIgnoreCase));
        var previousRule = existing >= 0 ? _doc.Rules[existing] : null;
        if (previousRule is not null && previousRule.Sessions.Count > 0)
        {
            var confirm = new ContentDialog
            {
                Title = T("Auto_ConfirmReplaceTitle"),
                Content = T("Auto_ConfirmReplaceText"),
                PrimaryButtonText = T("Auto_ConfirmReplacePrimary"),
                CloseButtonText = T("Dlg_Cancel"),
                XamlRoot = Content.XamlRoot,
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary)
            {
                StatusText.Text = T("Status_AutoManualKept");
                return;
            }
        }
        var rule = new GlassPatchRule
        {
            Match = new GlassPatchMatch
            {
                Class = info.ClassName,
                ParentClass = parentClass.Length == 0 ? null : parentClass,
                StyleMask = normalizedMask.Length == 0 ? null : normalizedMask,
                Popup = previousRule?.Match.Popup,
            },
            Classify = new GlassPatchClassification { Role = role, Kind = kind },
            Sessions = new GlassPatchSessions(),
            Origin = "auto",
            Verified = false,
        };
        CaptureUndo();
        if (existing >= 0)
            _doc.Rules[existing] = rule;
        else
            _doc.Rules.Add(rule);
        if (!GlassPatchCodec.Validate(_doc, out var error))
        {
            if (previousRule is not null)
                _doc.Rules[existing] = previousRule;
            else
                _doc.Rules.Remove(rule);
            _undoSnapshots.Clear();
            UpdateUndoButtons();
            StatusText.Text = F("Status_RuleRejectedFormat", error);
            return;
        }
        // Этап 2: сначала PatchSession (секция студии в целевом процессе, временная
        // классификация по HWND); temp-файл — fallback, если сессии нет.
        PatchSessionClient? session = null;
        var sessionApplied = false;
        var sessionError = "";
        PatchSessionClient.PreviewOutcome? outcome = null;
        try
        {
            var candidate = new PatchSessionClient(info.ProcessId);
            outcome = await candidate.ApplyPreviewAsync(info.Hwnd, _doc);
            var oc = outcome.Value;
            if (oc.Connected)
            {
                session = candidate;
                sessionApplied = true;
            }
            else
            {
                sessionError = oc.RequiresRestart
                    ? T("Status_PreviewRequiresRestart")
                    : string.IsNullOrEmpty(oc.Error) ? T("Status_PreviewNotAttached") : oc.Error;
                candidate.Dispose();
            }
        }
        catch (Exception ex)
        {
            sessionError = ex.Message;
        }
        if (!sessionApplied)
            StudioLog.Warn("PatchSession preview unavailable, temp file fallback: " + sessionError);

        var tempPath = "";
        if (!sessionApplied && !PatchStore.SaveTemp(_doc, out tempPath, out error))
        {
            StatusText.Text = F("Status_SaveFailedFormat", error);
            return;
        }
        if (sessionApplied && session is not null)
        {
            var previous = _sessionPreview;
            _sessionPreview = session;
            previous?.Dispose();
        }
        if (NativeMethods.IsWindow(info.Hwnd))
        {
            WindowProbe.Repaint(info.Hwnd);
            var root = NativeMethods.GetAncestor(info.Hwnd, NativeMethods.GA_ROOT);
            if (root != IntPtr.Zero && root != info.Hwnd)
                WindowProbe.Repaint(root);
        }
        StatusText.Text = sessionApplied && outcome is not null
            ? outcome.Value.PreviewKind != 0
                ? F("Status_PreviewConnectedFormat", PreviewKindName((int)outcome.Value.PreviewKind))
                : T("Status_PreviewConnected")
            : F("Status_AutoPreviewTempOnlyFormat", sessionError, tempPath);
        StudioLog.Info($"auto preview: class={info.ClassName} -> {role}/{kind}, hooks=empty, session={sessionApplied}, temp={tempPath}");
        SaveEnableButton.IsEnabled = true;
        SaveTopButton.IsEnabled = true;
        UpdateTempButtons();
        UpdatePatchSummaryText();
        RefreshLocalLibrary();
        UpdateTempButtons();

        // Auto verdict aid: collect one repaint trace for the previewed HWND and
        // show how many observed call groups have IAT patch support.
        // Трасса вердикта: PaintTrace из PatchSession; Probe — только без платформы.
        if (NativeMethods.IsWindow(info.Hwnd))
        {
            if (ShowTraceAnalysisOverlay())
                SetTraceAnalysisProgress(5);
            try
            {
                IProgress<double> autoProgress = new Progress<double>(value =>
                    SetTraceAnalysisProgress(10 + Math.Clamp(value, 0, 1) * 80));
                IReadOnlyList<TraceEventInfo>? events = null;
                if (sessionApplied && _sessionPreview is not null)
                {
                    var previewSession = _sessionPreview;
                    autoProgress.Report(0.05);
                    var (traceStarted, traceError) = await previewSession.StartTraceAsync();
                    if (traceStarted)
                    {
                        WindowProbe.Repaint(info.Hwnd);
                        var traceRoot = NativeMethods.GetAncestor(info.Hwnd, NativeMethods.GA_ROOT);
                        if (traceRoot != IntPtr.Zero && traceRoot != info.Hwnd)
                            WindowProbe.Repaint(traceRoot);
                        await Task.Delay(700);
                        autoProgress.Report(0.35);
                        previewSession.SetTraceEnabled(false);
                        var snapshot = await Task.Run(() => previewSession.CaptureTraceSnapshot());
                        autoProgress.Report(0.40);
                        var (traceStopped, traceStopError) = await previewSession.StopTraceWithResultAsync();
                        autoProgress.Report(0.55);
                        if (!traceStopped)
                            StudioLog.Warn($"auto preview: session stop failed: {traceStopError}");
                        if (snapshot.Head != snapshot.Total ||
                            snapshot.Head != previewSession.TraceHeadRaw || snapshot.Total != previewSession.TraceCountRaw)
                            snapshot = await Task.Run(() => previewSession.CaptureTraceSnapshot());
                        autoProgress.Report(0.65);
                        var analysis = await Task.Run(() => previewSession.AnalyzeTraceSnapshot(info.ProcessId, snapshot));
                        autoProgress.Report(0.90);
                        events = analysis.Events;
                    }
                    else
                    {
                        StudioLog.Warn("session trace failed: " + traceError);
                    }
                }
                if ((events is null || events.Count == 0) &&
                    !sessionApplied && !PlatformLauncher.HasControlWindow(info.ProcessId))
                {
                    // Probe-трасса разрешена только без платформы в процессе:
                    // поверх PaintTrace её ставить нельзя (две копии Detours).
                    var trace = await _traceClient.TraceAsync(info.ProcessId, info.ProcessArch, info.Hwnd, 700,
                        CheckedApiFilterIds(), progress: autoProgress);
                    if (trace.Ok)
                        events = trace.Events;
                    else
                        StudioLog.Warn("auto preview trace failed: " + trace.Error);
                }
                else if (events is null || events.Count == 0)
                {
                    StudioLog.Warn("session trace empty; Probe fallback skipped (platform present), keeping previous trace list");
                    TraceStatusText.Text = T("Trace_StatusSessionEmpty");
                }
                if (events is not null && events.Count > 0)
                {
                    var mode = SelectedText(TraceModeCombo) ?? "black";
                    TraceEvents.Clear();
                    foreach (var ev in events)
                    {
                        var spec = GlassPatchCatalog.FindHook(ev.Api);
                        TraceEvents.Add(new TraceEventViewModel
                        {
                            Api = ev.Api,
                            Caller = ev.Caller,
                            Count = ev.Count,
                            Sample = ev.Sample,
                            Mode = spec?.Kind == "fill" ? mode : null,
                            Supported = spec is not null,
                            HandledByPlatform = ev.HandledByPlatform,
                            IsService = IsServiceApi(ev.Api),
                            CanSelect = !string.IsNullOrEmpty(ev.Caller) && ev.Caller != "?",
                            Selected = false,
                        });
                    }
                    // Вердикт — по НЕслужебным группам: BeginPaint/GetDC и т.п.
                    // ничего не рисуют и не должны делать «Сработал» недостижимым.
                    // Handled — штатный путь платформы обработал окно (маркер);
                    // одни блиты готового bitmap без обработки — GDI+/Direct2D/буфер.
                    var drawing = TraceEvents.Where(e => !e.IsService).ToList();
                    var supported = drawing.Count(e => e.Supported);
                    var outside = drawing.Count - supported;
                    var handledAny = drawing.Any(e => e.HandledByPlatform);
                    var bufferedOnly = drawing.Count > 0 && !handledAny &&
                                       drawing.All(e => IsBlitApi(e.Api));
                    var verdictKey = drawing.Count == 0
                        ? "AutoVerdict_NotWorked"
                        : bufferedOnly ? "AutoVerdict_Buffered"
                        : outside == 0 ? "AutoVerdict_Worked"
                        : handledAny || supported > 0 ? "AutoVerdict_Partial"
                        : "AutoVerdict_NotWorked";
                    var verdict = T(verdictKey);
                    TraceStatusText.Text = F("Trace_StatusFoundFormat", TraceEvents.Count);
                    ScrollToTraceCard();
                    StatusText.Text = F("Status_AutoVerdictFormat", verdict, drawing.Count, supported, outside);
                    PatchSummaryText.Text = StatusText.Text;
                    StudioLog.Info($"auto preview trace: groups={drawing.Count} patchable={supported} " +
                                   $"outside={outside} handled={handledAny} verdict={verdictKey}");
                }
                else
                {
                    // Трассы нет (цель недоступна) — прежний список не затираем.
                    StudioLog.Warn("auto preview trace unavailable; keeping previous trace list");
                }
            }
            catch (Exception ex)
            {
                StudioLog.Warn("auto preview trace failed: " + ex);
                TraceStatusText.Text = F("Trace_StatusErrorFormat", ex.Message);
            }
            finally
            {
                HideTraceAnalysisOverlay();
            }
        }
        // Успех предпросмотра — только подтверждённое платформой подключение;
        // падение цели на перерисовке или отказ переподключения успехом не считаются.
        _previewSucceeded = sessionApplied
            ? outcome?.Connected == true
            : NativeMethods.IsWindow(info.Hwnd);
    }

    private void CaptureUndo()
    {
        if (_doc is null)
            return;
        try
        {
            _undoSnapshots.Push(GlassPatchCodec.Serialize(_doc));
            _redoSnapshots.Clear();
            UpdateUndoButtons();
        }
        catch
        {
            // snapshot is best-effort
        }
    }

    private void UpdateUndoButtons()
    {
        UndoButton.IsEnabled = _undoSnapshots.Count > 0;
        RedoButton.IsEnabled = _redoSnapshots.Count > 0;
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => RestoreSnapshot(undo: true);
    private void Redo_Click(object sender, RoutedEventArgs e) => RestoreSnapshot(undo: false);

    private void RestoreSnapshot(bool undo)
    {
        if (_doc is null)
            return;
        var from = undo ? _undoSnapshots : _redoSnapshots;
        var to = undo ? _redoSnapshots : _undoSnapshots;
        if (from.Count == 0)
            return;
        var current = GlassPatchCodec.Serialize(_doc);
        var text = from.Pop();
        if (!GlassPatchCodec.Deserialize(text, out var doc, out var error) || doc is null)
        {
            StatusText.Text = F("Status_RuleRejectedFormat", error);
            return;
        }
        to.Push(current);
        _doc = doc;
        _previewSucceeded = false;
        UpdatePatchSummaryText();
        UpdateTempButtons();
        UpdateUndoButtons();
        if (_selected is not null && DocMatchesInfo(_doc, _selected))
            LoadInspector(_selected);
        StatusText.Text = T(undo ? "Inspector_Undo" : "Inspector_Redo");
        StudioLog.Info((undo ? "undo" : "redo") + $" doc={doc.Id} rules={doc.Rules.Count}");
    }

    private void ApplyRule_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null || _selected is null)
        {
            StatusText.Text = T("Status_NeedLocked");
            return;
        }
        var info = _selected;
        var role = SelectedRole();
        var kind = SelectedKind();
        if (string.IsNullOrEmpty(role) || string.IsNullOrEmpty(kind))
        {
            StatusText.Text = T("Status_SelectRoleKind");
            return;
        }

        uint styleMask = 0;
        var styleText = StyleMaskBox.Text;
        if (!string.IsNullOrWhiteSpace(styleText) && !TryParseMask(styleText, out styleMask, out _))
        {
            StatusText.Text = T("Status_InvalidStyleMask");
            return;
        }

        var sessions = BuildHooksFromTrace(out var error);
        if (!string.IsNullOrEmpty(error))
        {
            StatusText.Text = error;
            return;
        }

        if (AllProcessesToggle.IsOn)
        {
            _doc.Scope = "all";
            _doc.Process = null;
        }
        else
        {
            _doc.Scope = "process";
            if (_doc.Process is null ||
                !string.Equals(_doc.Process.Exe, info.ExeName, StringComparison.OrdinalIgnoreCase))
            {
                _doc.Process = new GlassPatchProcess { Exe = info.ExeName };
            }
        }

        var parentClass = ParentClassBox.Text.Trim();
        var existing = _doc.Rules.FindIndex(r =>
            string.Equals(r.Match.Class, info.ClassName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Match.ParentClass ?? "", parentClass, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Match.StyleMask ?? "", string.IsNullOrWhiteSpace(styleText) ? "" : "0x" + styleMask.ToString("X8"),
                StringComparison.OrdinalIgnoreCase));
        var previousRule = existing >= 0 ? _doc.Rules[existing] : null;

        var rule = new GlassPatchRule
        {
            Match = new GlassPatchMatch
            {
                Class = info.ClassName,
                // Preserve non-UI selector fields of an edited rule.
                ParentClass = parentClass.Length == 0 ? null : parentClass,
                StyleMask = string.IsNullOrWhiteSpace(styleText) ? null : "0x" + styleMask.ToString("X8"),
                Popup = previousRule?.Match.Popup,
            },
            Classify = new GlassPatchClassification { Role = role, Kind = kind },
            Sessions = sessions,
            Origin = "manual",
            Verified = false,
        };

        if (existing >= 0)
            _doc.Rules[existing] = rule;
        else
            _doc.Rules.Add(rule);

        if (!GlassPatchCodec.Validate(_doc, out error))
        {
            if (previousRule is not null)
                _doc.Rules[existing] = previousRule;
            else
                _doc.Rules.Remove(rule);
            StatusText.Text = F("Status_RuleRejectedFormat", error);
            StudioLog.Warn($"rule rejected: {error}");
            return;
        }
        SaveEnableButton.IsEnabled = true;
        SaveTopButton.IsEnabled = true;
        UpdateTempButtons();
        UpdatePatchSummaryText();
        StatusText.Text = F("Status_RuleAppliedFormat", info.ClassName, role, kind, sessions.Count);
        StudioLog.Info($"rule applied: class={info.ClassName} role={role} kind={kind} " +
                       $"scope={_doc.Scope} origin={rule.Origin} hooks={sessions.Count} " +
                       $"parent=\"{rule.Match.ParentClass ?? ""}\" mask=\"{rule.Match.StyleMask ?? ""}\"");
    }

    private void SaveEnable_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null || _doc.Rules.Count == 0)
        {
            StatusText.Text = T("Status_NoRulesToSave");
            return;
        }
        if (!PatchStore.SaveLocalAndEnable(_doc, out var localPath, out var enabledPath, out var error))
        {
            StatusText.Text = F("Status_SaveFailedFormat", error);
            StudioLog.Error($"save failed: {error}");
            return;
        }
        PatchSummaryText.Text = F("Inspector_SavedSummaryFormat", _doc.Id, enabledPath);
        StatusText.Text = F("Status_SaveEnabledFormat", localPath);
        // Хост перестраивает индекс патчей (этап 3/6): новые процессы
        // подхватят патч при старте.
        PlatformLauncher.RebuildPatchIndex(PatchPaths.Arch, out _);
        StudioLog.Info($"saved id={_doc.Id} rules={_doc.Rules.Count} local={localPath} enabled={enabledPath}");
        RefreshLocalLibrary();
        UpdateTempButtons();
    }

    private async void TestTemp_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null || _doc.Rules.Count == 0)
        {
            StatusText.Text = T("Status_NoRulesToSave");
            return;
        }
        // Этап 3: ручное правило — тоже через PatchSession (как «Авто»):
        // хуки выбранных строк трассы доходят до платформы, статус честный.
        // Temp-файл — fallback, когда сессии нет; сам по себе он ничего не
        // доказывает (платформа могла окно не подключить).
        PatchSessionClient? session = null;
        PatchSessionClient.PreviewOutcome oc = default;
        var connected = false;
        var sessionError = "";
        if (_selected is not null)
        {
            try
            {
                var candidate = new PatchSessionClient(_selected.ProcessId);
                oc = await candidate.ApplyPreviewAsync(_selected.Hwnd, _doc);
                if (oc.Connected)
                {
                    session = candidate;
                    connected = true;
                }
                else
                {
                    sessionError = oc.RequiresRestart
                        ? T("Status_PreviewRequiresRestart")
                        : string.IsNullOrEmpty(oc.Error) ? T("Status_PreviewNotAttached") : oc.Error;
                    candidate.Dispose();
                }
            }
            catch (Exception ex)
            {
                sessionError = ex.Message;
            }
        }
        var tempPath = "";
        if (!connected && !PatchStore.SaveTemp(_doc, out tempPath, out var error))
        {
            StatusText.Text = F("Status_SaveFailedFormat", error);
            StudioLog.Error($"temp save failed: {error}");
            return;
        }
        if (session is not null)
        {
            var previous = _sessionPreview;
            _sessionPreview = session;
            previous?.Dispose();
        }
        if (_selected is not null && NativeMethods.IsWindow(_selected.Hwnd))
        {
            WindowProbe.Repaint(_selected.Hwnd);
            var root = NativeMethods.GetAncestor(_selected.Hwnd, NativeMethods.GA_ROOT);
            if (root != IntPtr.Zero && root != _selected.Hwnd)
                WindowProbe.Repaint(root);
        }
        StatusText.Text = connected
            ? oc.PreviewKind != 0
                ? F("Status_PreviewConnectedFormat", PreviewKindName((int)oc.PreviewKind))
                : T("Status_PreviewConnected")
            : F("Status_TempSavedFormat", tempPath);
        StudioLog.Info($"manual preview: id={_doc.Id} connected={connected} kind={oc.PreviewKind} " +
                       $"temp={tempPath} sessionError={sessionError}");
        RefreshLocalLibrary();
        UpdateTempButtons();
        // Успех — только подтверждённое платформой подключение (этап 2/3):
        // temp-файл или живое окно успехом не считаются.
        _previewSucceeded = connected;
    }

    private async void AcceptTemp_Click(object sender, RoutedEventArgs e)
    {
        // Один путь для сессионного предпросмотра и temp-файла: принять можно
        // любой из них (прежде требовался именно temp, и сессионный preview
        // принять было нельзя).
        var hasTemp = _doc is not null && PatchStore.HasTemp(_doc.Id);
        if (_doc is null || (!hasTemp && _sessionPreview is null))
        {
            StatusText.Text = T("Status_NoTempPatch");
            return;
        }
        // Этап 4: verified — только после явного подтверждения успешности preview.
        var markVerified = false;
        if (_doc.Rules.Any(r => !r.Verified))
        {
            var dialog = new ContentDialog
            {
                Title = T("Verify_Title"),
                Content = _previewSucceeded ? T("Verify_AskAfterPreview") : T("Verify_AskNoPreview"),
                PrimaryButtonText = T("Verify_Confirm"),
                SecondaryButtonText = T("Verify_AcceptUnverified"),
                CloseButtonText = T("Dlg_Cancel"),
                IsPrimaryButtonEnabled = _previewSucceeded,
                XamlRoot = Content.XamlRoot,
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.None)
                return;
            markVerified = result == ContentDialogResult.Primary;
        }
        // verified пишется ДО файла: иначе на диске останется Verified=false,
        // а в памяти — true, и следующее открытие прочитает ложь.
        var previousVerified = _doc.Rules.Select(r => r.Verified).ToList();
        if (markVerified)
        {
            foreach (var rule in _doc.Rules)
                rule.Verified = true;
        }
        if (!PatchStore.AcceptTemp(_doc, out var localPath, out var enabledPath, out var error))
        {
            for (var i = 0; i < _doc.Rules.Count; i++)
                _doc.Rules[i].Verified = previousVerified[i];
            StatusText.Text = F("Status_SaveFailedFormat", error);
            StudioLog.Error($"temp accept failed: {error}");
            return;
        }
        // Постоянный патч записан — временное сессионное состояние больше не нужно.
        if (_sessionPreview is not null)
        {
            await _sessionPreview.ClearPreviewAsync();
            _sessionPreview.Dispose();
            _sessionPreview = null;
        }
        _previewSucceeded = false;
        StatusText.Text = F("Status_TempAcceptedFormat", enabledPath);
        StudioLog.Info($"temp patch accepted id={_doc.Id} local={localPath} enabled={enabledPath}");
        UpdatePatchSummaryText();
        RefreshLocalLibrary();
        UpdateTempButtons();
    }

    private async void DiscardTemp_Click(object sender, RoutedEventArgs e)
    {
        // Один путь отмены для temp-файла и PatchSession: раньше при наличии
        // temp сессия не снималась, и предпросмотр оставался висеть в секции.
        if (_doc is null)
        {
            StatusText.Text = T("Status_NoTempPatch");
            return;
        }
        var hasTemp = PatchStore.HasTemp(_doc.Id);
        if (!hasTemp && _sessionPreview is null)
        {
            StatusText.Text = T("Status_NoTempPatch");
            return;
        }
        var path = PatchPaths.TempPath(_doc.Id);
        if (hasTemp && !PatchStore.DiscardTemp(_doc.Id, out var error))
        {
            StatusText.Text = F("Status_SaveFailedFormat", error);
            return;
        }
        if (_sessionPreview is not null)
        {
            await _sessionPreview.ClearPreviewAsync();
            _sessionPreview.Dispose();
            _sessionPreview = null;
        }
        _previewSucceeded = false;
        StatusText.Text = hasTemp
            ? F("Status_TempDiscardedFormat", path)
            : T("Status_SessionPreviewCleared");
        StudioLog.Info($"temp discarded id={_doc.Id} file={hasTemp} sessionCleared=true");
        RefreshLocalLibrary();
        UpdateTempButtons();
    }

    // ── Local library ────────────────────────────────────────────────────────
    private void RefreshLocal_Click(object sender, RoutedEventArgs e) => RefreshLocalLibrary();

    private void RefreshLocalLibrary()
    {
        _refreshingLists = true;
        try
        {
            LocalPatches.Clear();
            foreach (var item in PatchStore.ListLocalPatches())
                LocalPatches.Add(item);
            LocalCountText.Text = F("Library_LocalCountFormat", LocalPatches.Count);
        }
        finally
        {
            _refreshingLists = false;
        }
    }

    private void LocalList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingLists || LocalList.SelectedItem is not LocalPatchInfo item)
            return;
        if (!PatchStore.LoadFile(item.Path, out var doc, out var error) || doc is null)
        {
            StatusText.Text = F("Status_CannotLoadPatchFormat", error);
            StudioLog.Warn($"local patch load failed: {item.Path}: {error}");
            return;
        }
        _doc = doc;
        _previewSucceeded = false;
        UpdatePatchSummaryText();
        SaveEnableButton.IsEnabled = _doc.Rules.Count > 0;
        SaveTopButton.IsEnabled = SaveEnableButton.IsEnabled;
        UpdateTempButtons();
        StatusText.Text = F("Status_LoadedLocalPatchFormat", _doc.Id);
        StudioLog.Info($"local patch loaded id={_doc.Id} rules={_doc.Rules.Count} path={item.Path}");
        PatchFlyout.Hide();
        if (_selected is not null && DocMatchesInfo(_doc, _selected))
        {
            LoadInspector(_selected);
        }
        else
        {
            ApplyRuleButton.IsEnabled = false;
            PatchSummaryText.Text += T("Inspector_ProbeThisApp");
        }
    }

    // ── Catalog ──────────────────────────────────────────────────────────────
    private void LibraryPivot_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || LibraryPivot.SelectedIndex != 1 || _catalogLoaded || _catalogBusy)
            return;
        _ = LoadCatalogAsync();
    }

    private async void RefreshCatalog_Click(object sender, RoutedEventArgs e) => await LoadCatalogAsync();

    private async Task LoadCatalogAsync()
    {
        if (_catalogBusy)
            return;
        _catalogBusy = true;
        CatalogStatusText.Text = T("Catalog_Loading");
        CatalogEnableButton.IsEnabled = false;
        CatalogDisableButton.IsEnabled = false;
        StudioLog.Info("catalog fetch started");
        try
        {
            var result = await PatchCatalogClient.FetchAsync();
            CatalogItems.Clear();
            foreach (var item in result.Items)
                CatalogItems.Add(item);
            if (!string.IsNullOrEmpty(result.Error))
            {
                CatalogStatusText.Text = F("Catalog_FetchErrorFormat", result.Error);
                StudioLog.Warn("catalog fetch failed: " + result.Error);
            }
            else
            {
                var source = T(result.FromCache ? "Catalog_OfflineCache" : "Catalog_Online");
                CatalogStatusText.Text = F("Catalog_LoadedFormat", source, CatalogItems.Count);
                StudioLog.Info($"catalog loaded: items={CatalogItems.Count} fromCache={result.FromCache}");
            }
        }
        finally
        {
            _catalogBusy = false;
            _catalogLoaded = true;
            CatalogEnableButton.IsEnabled = true;
            CatalogDisableButton.IsEnabled = true;
        }
    }

    private void RefreshCatalogStates()
    {
        var items = CatalogItems.ToList();
        CatalogItems.Clear();
        foreach (var item in items)
            CatalogItems.Add(item);
    }

    private async void CatalogEnable_Click(object sender, RoutedEventArgs e)
    {
        if (CatalogList.SelectedItem is not PatchCatalogEntry entry)
        {
            CatalogStatusText.Text = T("Catalog_SelectFirst");
            return;
        }
        if (_catalogBusy)
            return;
        _catalogBusy = true;
        CatalogEnableButton.IsEnabled = false;
        CatalogDisableButton.IsEnabled = false;
        CatalogStatusText.Text = F("Catalog_DownloadingFormat", entry.Title);
        StudioLog.Info($"catalog enable requested id={entry.Id} sha256={entry.Sha256}");
        try
        {
            var (ok, message) = await PatchCatalogClient.DownloadAndEnableAsync(entry);
            CatalogStatusText.Text = ok ? message : F("Catalog_EnableFailedFormat", message);
            StatusText.Text = CatalogStatusText.Text;
            if (ok)
            {
                StudioLog.Info("catalog patch enabled id=" + entry.Id);
                PlatformLauncher.RebuildPatchIndex(PatchPaths.Arch, out _);
                RefreshLocalLibrary();
            }
            else
            {
                StudioLog.Warn($"catalog enable failed id={entry.Id}: {message}");
            }
            RefreshCatalogStates();
        }
        finally
        {
            _catalogBusy = false;
            CatalogEnableButton.IsEnabled = true;
            CatalogDisableButton.IsEnabled = true;
        }
    }

    private void CatalogDisable_Click(object sender, RoutedEventArgs e)
    {
        if (CatalogList.SelectedItem is not PatchCatalogEntry entry)
        {
            CatalogStatusText.Text = T("Catalog_SelectFirst");
            return;
        }
        if (!PatchCatalogClient.Disable(entry.Id, out var error))
        {
            CatalogStatusText.Text = F("Catalog_DisableFailedFormat", error);
            StudioLog.Warn($"catalog disable failed id={entry.Id}: {error}");
            return;
        }
        CatalogStatusText.Text = F("Catalog_DisabledFormat", entry.Title, entry.Id);
        StatusText.Text = CatalogStatusText.Text;
        StudioLog.Info("catalog patch disabled id=" + entry.Id);
        RefreshCatalogStates();
        RefreshLocalLibrary();
    }

    private void CatalogList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Selection is read lazily by the action buttons.
    }
}
