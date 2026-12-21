using System.Collections.ObjectModel;
using System.Globalization;
using GlassUIStudio.Models;
using GlassUIStudio.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace GlassUIStudio;

public sealed partial class MainWindow : Window
{
    private const string None = "(none)";

    public ObservableCollection<PatchStore.LocalPatchInfo> LocalPatches { get; } = [];
    public ObservableCollection<PatchCatalogEntry> CatalogItems { get; } = [];

    private readonly ProbeService _probe;
    private readonly List<string> _backgroundChoices = [None];
    private readonly List<string> _textChoices = [None];

    private GlassPatchDocument? _doc;
    private WindowElement? _selected;
    private WindowNode? _selectedNode;
    private WindowNode? _treeRoot;
    private readonly Dictionary<IntPtr, TreeViewNode> _treeNodes = [];
    private bool _loadingInspector;
    private bool _loaded;
    private bool _probeArmed;
    private bool _sessionLocked;
    private bool _catalogBusy;
    private bool _catalogLoaded;
    private bool _refreshingLists;

    public MainWindow()
    {
        InitializeComponent();
        Title = "GlassUI Studio";
        TrySetBackdropAndSize();

        _loadingInspector = true;
        _backgroundChoices.AddRange(GlassPatchCatalog.BackgroundHooks.Select(h => h.Api));
        _textChoices.AddRange(GlassPatchCatalog.TextHooks.Select(h => h.Api));
        RoleCombo.ItemsSource = GlassPatchCatalog.Roles;
        KindCombo.ItemsSource = GlassPatchCatalog.Kinds;
        BackgroundApiCombo.ItemsSource = _backgroundChoices;
        TextApiCombo.ItemsSource = _textChoices;
        _loadingInspector = false;

        _probe = new ProbeService(DispatcherQueue);
        _probe.ArmedChanged += OnProbeArmedChanged;
        _probe.HoverChanged += OnProbeHoverChanged;
        _probe.Locked += OnProbeLocked;
        _probe.Cancelled += OnProbeCancelled;
        _probe.Faulted += OnProbeFaulted;
        Closed += (_, _) =>
        {
            SetStudioNoActivate(false);
            _probe.Dispose();
        };

        _loaded = true;
        _probe.Start();
        RefreshLocalLibrary();
        ResetInspector();
        ProbeStateText.Text = _probe.HotkeyRegistered
            ? "Probe: ready · HUD or Ctrl+Alt+Shift+P"
            : "Probe: ready · HUD only (hotkey is busy)";
        StatusText.Text = "Ready. Press the round HUD grip or Ctrl+Alt+Shift+P, hover a control and click to lock it. Esc cancels.";
    }

    private void TrySetBackdropAndSize()
    {
        try
        {
            SystemBackdrop = new MicaBackdrop();
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var id = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            Microsoft.UI.Windowing.AppWindow.GetFromWindowId(id).Resize(new Windows.Graphics.SizeInt32(1480, 940));
        }
        catch
        {
            // Backdrop/AppWindow APIs are optional; the window remains usable without them.
        }
    }

    // ── Probe events ─────────────────────────────────────────────────────────
    private void OnProbeArmedChanged(bool armed)
    {
        _probeArmed = armed;
        if (armed)
            _sessionLocked = false;
        ProbeButton.Content = armed || _sessionLocked ? "Cancel probe" : "Probe";
        ProbeStateText.Text = armed ? "Probe: armed — hover and click to lock" :
            _sessionLocked ? "Probe: locked — Esc exits" : "Probe: ready";
        if (armed)
            StatusText.Text = "Probe armed. Target keeps foreground; click a control to lock, Esc cancels.";
    }

    private void OnProbeHoverChanged(WindowElement? info)
    {
        if (!_probeArmed)
            return;
        if (info is null)
        {
            HoverText.Text = "Hover: —";
            return;
        }
        HoverText.Text = "Hover: " + info.DisplayName + " · " + info.ExeName + " · " + info.ProcessArch;
        TargetPillText.Text = info.ExeName + " · " + info.ProcessArch;
        ShowTree(info, selectHovered: true);
        UpdateElementCard(info);
        PathText.Text = BuildPathText(_treeNodes.TryGetValue(info.Hwnd, out var node) && node.Content is WindowNode wn
            ? wn : null) + (info.IsMenu && !string.IsNullOrEmpty(info.MenuItemText) ? " → " + info.MenuItemText : "");
    }

    private void OnProbeLocked(WindowElement info)
    {
        _probeArmed = false;
        _sessionLocked = true;
        ProbeButton.Content = "Cancel probe";
        ProbeStateText.Text = "Probe: locked — Esc exits";
        SetStudioNoActivate(true);
        HoverText.Text = "Locked: " + info.DisplayName + " · " + info.ExeName + " · " + info.ProcessArch;
        TargetPillText.Text = info.ExeName + " · " + info.ProcessArch;

        _doc = PatchStore.FindForProcess(info.ExeName, info.ProcessArch)
               ?? PatchStore.CreateForProcess(info.ExeName, info.ProcessArch);
        ShowTree(info, selectHovered: true);
        SelectNodeForEditing(info, _treeNodes.TryGetValue(info.Hwnd, out var tn) ? tn.Content as WindowNode : null);
        StatusText.Text = $"Locked {info.DisplayName}. Target menu/popup should stay open; click a tree node to highlight it. Apply rule, then Save & enable.";
    }

    private void OnProbeCancelled()
    {
        _probeArmed = false;
        _sessionLocked = false;
        ProbeButton.Content = "Probe";
        ProbeStateText.Text = _probe.HotkeyRegistered
            ? "Probe: ready · HUD or Ctrl+Alt+Shift+P"
            : "Probe: ready · HUD only";
        SetStudioNoActivate(false);
        StatusText.Text = "Probe exited. The tree and patch remain; click tree nodes to highlight elements.";
    }

    private void OnProbeFaulted(string message)
    {
        StatusText.Text = "Probe error: " + message;
    }

    private void ProbeButton_Click(object sender, RoutedEventArgs e) => _probe.ToggleProbe();

    private void CancelProbe_Click(object sender, RoutedEventArgs e) => _probe.CancelProbe();

    private void SetStudioNoActivate(bool on)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var ex = (uint)NativeMethods.GetWindowLong32(hwnd, NativeMethods.GWL_EXSTYLE);
            var next = on ? ex | NativeMethods.WS_EX_NOACTIVATE : ex & ~NativeMethods.WS_EX_NOACTIVATE;
            if (next != ex)
                NativeMethods.SetWindowLong32(hwnd, NativeMethods.GWL_EXSTYLE, unchecked((int)next));
        }
        catch
        {
            // ignore: no-activate is a best-effort aid for live popups
        }
    }

    // ── Window tree ──────────────────────────────────────────────────────────
    private void ShowTree(WindowElement info, bool selectHovered)
    {
        var rootOwner = info.RootOwnerHwnd != IntPtr.Zero ? info.RootOwnerHwnd : info.Hwnd;
        var root = WindowProbe.BuildTree(rootOwner, selectHovered ? info.Hwnd : IntPtr.Zero);
        _treeRoot = root;
        _treeNodes.Clear();
        WindowTreeView.RootNodes.Clear();

        var selectedWindowNode = FindNode(root, selectHovered ? info.Hwnd : IntPtr.Zero);
        AddTreeNodes(WindowTreeView.RootNodes, root, selectedWindowNode, 0);
        if (selectedWindowNode is not null && _treeNodes.TryGetValue(info.Hwnd, out var selectedTreeNode))
        {
            try
            {
                WindowTreeView.SelectedNode = selectedTreeNode;
            }
            catch
            {
                // runtime TreeView versions differ; highlighting does not depend on selection
            }
        }
        TreeHintText.Text = $"One tree · root {root.ClassName} · {CountNodes(root)} node(s). " +
                            "Click a node to highlight that element in the target.";
    }

    private static int CountNodes(WindowNode node)
    {
        var count = 1;
        foreach (var child in node.Children)
            count += CountNodes(child);
        return count;
    }

    private void AddTreeNodes(IList<TreeViewNode> target, WindowNode node, WindowNode? selected, int depth)
    {
        var treeNode = new TreeViewNode
        {
            Content = node,
            IsExpanded = depth == 0 || IsOnPath(node, selected),
        };
        target.Add(treeNode);
        _treeNodes[node.Hwnd] = treeNode;
        foreach (var child in node.Children)
            AddTreeNodes(treeNode.Children, child, selected, depth + 1);
    }

    private static bool IsOnPath(WindowNode candidate, WindowNode? selected)
    {
        for (var n = selected; n is not null; n = n.Parent)
        {
            if (ReferenceEquals(n, candidate))
                return true;
        }
        return false;
    }

    private static WindowNode? FindNode(WindowNode node, IntPtr hwnd)
    {
        if (node.Hwnd == hwnd)
            return node;
        foreach (var child in node.Children)
        {
            var found = FindNode(child, hwnd);
            if (found is not null)
                return found;
        }
        return null;
    }

    private static string BuildPathText(WindowNode? node)
    {
        if (node is null)
            return "root › … › element";
        var parts = new List<string>();
        for (var n = node; n is not null; n = n.Parent)
            parts.Add(n.ClassName);
        parts.Reverse();
        return string.Join(" › ", parts);
    }

    private void WindowTreeView_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        WindowNode? node = args.InvokedItem as WindowNode;
        if (node is null && args.InvokedItem is TreeViewNode treeNode)
            node = treeNode.Content as WindowNode;
        node ??= WindowTreeView.SelectedNode?.Content as WindowNode;
        if (node is null)
            return;
        var info = WindowProbe.Describe(node.Hwnd);
        SelectNodeForEditing(info, node, highlight: true);
    }

    private void SelectNodeForEditing(WindowElement info, WindowNode? node, bool highlight = true)
    {
        _selected = info;
        _selectedNode = node;
        UpdateElementCard(info);
        if (highlight)
            _probe.SetHighlight(info.Hwnd);
        PathText.Text = BuildPathText(node) +
                        (info.IsMenu && !string.IsNullOrEmpty(info.MenuItemText) ? " → " + info.MenuItemText : "");
        TargetPillText.Text = info.ExeName + " · " + info.ProcessArch;

        if (DocMatchesInfo(_doc, info))
        {
            LoadInspector(info);
            ApplyRuleButton.IsEnabled = true;
        }
        else
        {
            ApplyRuleButton.IsEnabled = false;
            PatchSummaryText.Text = _doc is null
                ? "Lock a control with Probe to create a patch document."
                : $"Loaded patch {_doc.Id} is for another process. Probe this application to edit it.";
        }
        SaveEnableButton.IsEnabled = _doc is not null && _doc.Rules.Count > 0;
        SaveTopButton.IsEnabled = SaveEnableButton.IsEnabled;
    }

    private static bool DocMatchesInfo(GlassPatchDocument? doc, WindowElement info)
    {
        if (doc is null)
            return false;
        if (doc.Scope == "all")
            return true;
        return doc.Process is not null &&
               string.Equals(doc.Process.Exe, info.ExeName, StringComparison.OrdinalIgnoreCase) &&
               (string.IsNullOrEmpty(doc.Process.Arch) || doc.Process.Arch == "any" ||
                string.Equals(doc.Process.Arch, info.ProcessArch, StringComparison.OrdinalIgnoreCase));
    }

    private void UpdateElementCard(WindowElement info)
    {
        ElementClassText.Text = info.DisplayName;
        ElementMetaText.Text = $"{info.ExeName} · {info.ProcessArch} · PID {info.ProcessId}" +
                               (info.IsPopup ? " · popup" : "") +
                               (info.IsMenu ? " · classic menu" : "");
        var rect = info.HighlightRect;
        ElementRectText.Text = $"HWND 0x{info.Hwnd.ToInt64():X} · [{rect.Left},{rect.Top} {rect.Width}×{rect.Height}]";
    }

    private void ResetInspector()
    {
        ElementClassText.Text = "No element selected";
        ElementMetaText.Text = "Lock an element with Probe or click a tree node.";
        ElementRectText.Text = "";
        ApplyRuleButton.IsEnabled = false;
        SaveEnableButton.IsEnabled = false;
        SaveTopButton.IsEnabled = false;
        RepaintButton.IsEnabled = false;
        HighlightButton.IsEnabled = false;
        PatchSummaryText.Text = "No patch loaded. Probe a control to start.";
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
            var style = (uint)NativeMethods.GetWindowLong32(info.Hwnd, NativeMethods.GWL_STYLE);
            var parentClass = _selectedNode?.Parent?.ClassName ?? "";
            var rule = _doc.Rules.FirstOrDefault(r => RuleMatches(r, info, parentClass, style));

            if (rule is not null)
            {
                SelectText(RoleCombo, rule.Classify.Role);
                SelectText(KindCombo, rule.Classify.Kind);
                ParentClassBox.Text = rule.Match.ParentClass ?? "";
                StyleMaskBox.Text = rule.Match.StyleMask ?? "";
                AllProcessesToggle.IsOn = _doc.Scope == "all";
                AutoHooksToggle.IsOn = rule.Origin == "auto";

                var bg = rule.Hooks.Background.FirstOrDefault();
                var text = rule.Hooks.Text.FirstOrDefault();
                BackgroundApiCombo.SelectedIndex = bg is null ? 0 : Math.Max(0, _backgroundChoices.FindIndex(a => string.Equals(a, bg.Api, StringComparison.OrdinalIgnoreCase)));
                PopulateModes(bg?.Mode);
                BackgroundCallerBox.Text = bg?.Caller.Module ?? info.ExeName;
                TextApiCombo.SelectedIndex = text is null ? 0 : Math.Max(0, _textChoices.FindIndex(a => string.Equals(a, text.Api, StringComparison.OrdinalIgnoreCase)));
                TextCallerBox.Text = text?.Caller.Module ?? info.ExeName;
                if (bg is not null)
                    BackgroundCallerBox.Text = bg.Caller.Module;
            }
            else
            {
                SelectText(RoleCombo, (style & NativeMethods.WS_CHILD) != 0 ? "Control" :
                    info.IsPopup ? "Popup" : info.Hwnd == info.RootOwnerHwnd ? "Root" : "Control");
                SelectText(KindCombo, (style & NativeMethods.WS_CHILD) != 0 ? "Button" : "Static");
                ParentClassBox.Text = "";
                StyleMaskBox.Text = "";
                AllProcessesToggle.IsOn = _doc.Scope == "all";
                AutoHooksToggle.IsOn = true;
                SelectText(BackgroundApiCombo, "uxtheme!DrawThemeBackground");
                PopulateModes("opaqueBlack");
                BackgroundCallerBox.Text = info.ExeName;
                SelectText(TextApiCombo, "user32!DrawTextExW");
                TextCallerBox.Text = info.ExeName;
            }
        }
        finally
        {
            _loadingInspector = false;
        }
        UpdateHooksModeUi();
        UpdateHooksPreview();
        RepaintButton.IsEnabled = NativeMethods.IsWindow(info.Hwnd);
        HighlightButton.IsEnabled = NativeMethods.IsWindow(info.Hwnd);
        ApplyRuleButton.IsEnabled = true;
    }

    private static bool RuleMatches(GlassPatchRule rule, WindowElement info, string parentClass, uint style)
    {
        if (!string.Equals(rule.Match.Class, info.ClassName, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrEmpty(rule.Match.ParentClass) &&
            !string.Equals(rule.Match.ParentClass, parentClass, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrEmpty(rule.Match.StyleMask))
        {
            if (!TryParseMask(rule.Match.StyleMask, out var mask, out _) || (style & mask) != mask)
                return false;
        }
        return true;
    }

    private void PopulateModes(string? preferred)
    {
        var spec = GlassPatchCatalog.FindHook(SelectedText(BackgroundApiCombo));
        var modes = new List<string>();
        if (spec is not null)
        {
            if (spec.OpaqueBlack)
                modes.Add("opaqueBlack");
            if (spec.AlphaBrush)
                modes.Add("alphaBrush");
        }
        var wasLoading = _loadingInspector;
        _loadingInspector = true;
        try
        {
            BackgroundModeCombo.ItemsSource = modes;
            var index = preferred is null ? -1 : modes.FindIndex(m => string.Equals(m, preferred, StringComparison.OrdinalIgnoreCase));
            BackgroundModeCombo.SelectedIndex = index >= 0 ? index : modes.Count > 0 ? 0 : -1;
            BackgroundModeCombo.IsEnabled = modes.Count > 0;
            BackgroundCallerBox.IsEnabled = spec is not null;
            BackgroundApiCombo.IsEnabled = !AutoHooksToggle.IsOn;
        }
        finally
        {
            _loadingInspector = wasLoading;
        }
    }

    private void UpdateHooksModeUi()
    {
        var auto = AutoHooksToggle.IsOn;
        ManualHooksPanel.Visibility = auto ? Visibility.Collapsed : Visibility.Visible;
        AutoHooksHint.Text = auto
            ? "Auto writes the standard background and text hooks for the selected ControlKind into the patch."
            : "Manual fixes the selected background/text API, mode and caller module. Calls from other modules pass through.";
        PopulateModes(SelectedText(BackgroundModeCombo));
    }

    private bool TryBuildHooks(out List<GlassPatchHook> hooks, out string error)
    {
        hooks = [];
        error = "";
        var kind = SelectedText(KindCombo) ?? "";
        var defaultCaller = FirstNonEmpty(BackgroundCallerBox.Text, TextCallerBox.Text, _selected?.ExeName ?? "");
        if (AutoHooksToggle.IsOn)
        {
            if (!GlassPatchCodec.IsValidModule(defaultCaller))
            {
                error = "Caller module is invalid (use a module basename such as app.exe).";
                return false;
            }
            hooks = GlassPatchCatalog.DefaultHooks(kind, defaultCaller);
            if (hooks.Count == 0)
            {
                error = $"Auto preset has no standard hooks for {kind}. Switch to Manual and pick hooks.";
                return false;
            }
            return true;
        }

        var bgApi = SelectedText(BackgroundApiCombo);
        if (!string.IsNullOrEmpty(bgApi) && bgApi != None)
        {
            var spec = GlassPatchCatalog.FindHook(bgApi);
            if (spec is null || spec.Role != "background")
            {
                error = "Background API is not in the hook catalog.";
                return false;
            }
            var mode = SelectedText(BackgroundModeCombo);
            if (mode is not ("opaqueBlack" or "alphaBrush"))
            {
                error = "Select a background mode.";
                return false;
            }
            if (!GlassPatchCodec.IsValidModule(BackgroundCallerBox.Text))
            {
                error = "Background caller module is invalid.";
                return false;
            }
            hooks.Add(new GlassPatchHook
            {
                Api = spec.Api,
                Mode = mode,
                Caller = new GlassPatchCaller { Module = BackgroundCallerBox.Text.Trim(), Match = "direct" },
            });
        }

        var textApi = SelectedText(TextApiCombo);
        if (!string.IsNullOrEmpty(textApi) && textApi != None)
        {
            var spec = GlassPatchCatalog.FindHook(textApi);
            if (spec is null || spec.Role != "text")
            {
                error = "Text API is not in the hook catalog.";
                return false;
            }
            if (!GlassPatchCodec.IsValidModule(TextCallerBox.Text))
            {
                error = "Text caller module is invalid.";
                return false;
            }
            hooks.Add(new GlassPatchHook
            {
                Api = spec.Api,
                Mode = null,
                Caller = new GlassPatchCaller { Module = TextCallerBox.Text.Trim(), Match = "direct" },
            });
        }
        return true;
    }

    private void UpdateHooksPreview()
    {
        if (_loadingInspector)
            return;
        if (!TryBuildHooks(out var hooks, out var error))
        {
            HooksPreviewText.Text = "Hooks: — " + error;
            return;
        }
        if (hooks.Count == 0)
        {
            HooksPreviewText.Text = "Hooks: none (classification only)";
            return;
        }
        var lines = hooks.Select(h =>
            h.IsBackground
                ? $"{h.Api} [{h.Mode}] ← {h.Caller.Module}"
                : $"{h.Api} ← {h.Caller.Module}");
        HooksPreviewText.Text = (AutoHooksToggle.IsOn ? "Auto preset:\n" : "Manual:\n") + string.Join("\n", lines);
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "";

    private void InspectorField_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingInspector)
            return;
        UpdateHooksPreview();
    }

    private void InspectorField_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingInspector)
            return;
        UpdateHooksPreview();
    }

    private void InspectorText_Changed(object sender, TextChangedEventArgs e)
    {
        if (_loadingInspector)
            return;
        UpdateHooksPreview();
    }

    private void HooksMode_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingInspector)
            return;
        UpdateHooksModeUi();
        UpdateHooksPreview();
    }

    private void BackgroundApi_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingInspector)
            return;
        PopulateModes(null);
        UpdateHooksPreview();
    }

    private void ApplyRule_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null || _selected is null)
        {
            StatusText.Text = "Probe and lock a control first.";
            return;
        }
        var info = _selected;
        var role = SelectedText(RoleCombo);
        var kind = SelectedText(KindCombo);
        if (string.IsNullOrEmpty(role) || string.IsNullOrEmpty(kind))
        {
            StatusText.Text = "Select a Window role and a Control kind.";
            return;
        }

        uint styleMask = 0;
        var styleText = StyleMaskBox.Text;
        if (!string.IsNullOrWhiteSpace(styleText) && !TryParseMask(styleText, out styleMask, out _))
        {
            StatusText.Text = "Style mask is invalid; use hex such as 0x10000000 or leave it empty.";
            return;
        }

        if (!TryBuildHooks(out var hooks, out var error))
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
                _doc.Process = new GlassPatchProcess { Exe = info.ExeName, Arch = info.ProcessArch };
            }
            else if (string.IsNullOrEmpty(_doc.Process.Arch) || _doc.Process.Arch == "any")
            {
                _doc.Process.Arch = info.ProcessArch;
            }
        }

        var parentClass = ParentClassBox.Text.Trim();
        var rule = new GlassPatchRule
        {
            Match = new GlassPatchMatch
            {
                Class = info.ClassName,
                Match = "exact",
                ParentClass = parentClass.Length == 0 ? null : parentClass,
                StyleMask = string.IsNullOrWhiteSpace(styleText) ? null : "0x" + styleMask.ToString("X8"),
            },
            Classify = new GlassPatchClassification { Role = role, Kind = kind },
            Hooks = new GlassPatchHooks
            {
                Background = hooks.Where(h => h.IsBackground).ToList(),
                Text = hooks.Where(h => !h.IsBackground).ToList(),
            },
            Origin = AutoHooksToggle.IsOn ? "auto" : "manual",
            Verified = false,
        };

        var existing = _doc.Rules.FindIndex(r =>
            string.Equals(r.Match.Class, rule.Match.Class, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Match.ParentClass ?? "", rule.Match.ParentClass ?? "", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Match.StyleMask ?? "", rule.Match.StyleMask ?? "", StringComparison.OrdinalIgnoreCase));
        var previousRule = existing >= 0 ? _doc.Rules[existing] : null;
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
            StatusText.Text = "Rule rejected: " + error;
            return;
        }
        SaveEnableButton.IsEnabled = true;
        SaveTopButton.IsEnabled = true;
        PatchSummaryText.Text = $"{_doc.Id} · {_doc.Rules.Count} rule(s) · " +
                                (_doc.Scope == "all" ? "all processes" : _doc.Process?.Exe) +
                                " · unsaved, not verified";
        StatusText.Text = $"Rule applied: {info.ClassName} → {role}/{kind}, {hooks.Count} hook(s). Save & enable to activate.";
    }

    private void SaveEnable_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null || _doc.Rules.Count == 0)
        {
            StatusText.Text = "No rules to save. Lock a control and apply a rule first.";
            return;
        }
        if (!PatchStore.SaveLocalAndEnable(_doc, out var localPath, out var enabledPath, out var error))
        {
            StatusText.Text = "Save failed: " + error;
            return;
        }
        PatchSummaryText.Text = $"{_doc.Id} · saved · enabled snapshot: {enabledPath}";
        StatusText.Text = $"Saved and enabled. Local: {localPath}. The platform hot-reloads Enabled snapshots.";
        RefreshLocalLibrary();
    }

    private void Repaint_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null)
            return;
        WindowProbe.Repaint(_selected.Hwnd);
        StatusText.Text = "Repaint requested for " + _selected.DisplayName + ".";
    }

    private void Highlight_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not null)
            _probe.SetHighlight(_selected.Hwnd);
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
            LocalCountText.Text = LocalPatches.Count + " patch(es)";
        }
        finally
        {
            _refreshingLists = false;
        }
    }

    private void LocalList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingLists || LocalList.SelectedItem is not PatchStore.LocalPatchInfo item)
            return;
        if (!PatchStore.LoadFile(item.Path, out var doc, out var error) || doc is null)
        {
            StatusText.Text = "Cannot load patch: " + error;
            return;
        }
        _doc = doc;
        PatchSummaryText.Text = $"{_doc.Id} · {_doc.Rules.Count} rule(s) · " +
                                (_doc.Scope == "all" ? "all processes" : _doc.Process?.Exe) +
                                (_doc.Rules.Any(r => r.Verified) ? " · verified" : " · not verified");
        SaveEnableButton.IsEnabled = _doc.Rules.Count > 0;
        SaveTopButton.IsEnabled = SaveEnableButton.IsEnabled;
        StatusText.Text = $"Loaded local patch {_doc.Id}. Probe a target control to edit its rules.";
        if (_selected is not null && DocMatchesInfo(_doc, _selected))
        {
            LoadInspector(_selected);
        }
        else
        {
            ApplyRuleButton.IsEnabled = false;
            PatchSummaryText.Text += " · probe this application to edit rules";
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
        CatalogStatusText.Text = "Loading catalog from GitHub…";
        CatalogEnableButton.IsEnabled = false;
        CatalogDisableButton.IsEnabled = false;
        try
        {
            var result = await PatchCatalogClient.FetchAsync();
            CatalogItems.Clear();
            foreach (var item in result.Items)
                CatalogItems.Add(item);
            if (!string.IsNullOrEmpty(result.Error))
            {
                CatalogStatusText.Text = "Catalog error: " + result.Error;
            }
            else
            {
                CatalogStatusText.Text = (result.FromCache ? "Offline cache: " : "Catalog: ") +
                                         CatalogItems.Count + " patch(es). Download is verified by SHA-256; Enable is explicit.";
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
            CatalogStatusText.Text = "Select a catalog patch first.";
            return;
        }
        if (_catalogBusy)
            return;
        _catalogBusy = true;
        CatalogEnableButton.IsEnabled = false;
        CatalogDisableButton.IsEnabled = false;
        CatalogStatusText.Text = "Downloading and verifying " + entry.Title + "…";
        try
        {
            var (ok, message) = await PatchCatalogClient.DownloadAndEnableAsync(entry);
            CatalogStatusText.Text = ok ? message : "Enable failed: " + message;
            StatusText.Text = CatalogStatusText.Text;
            if (ok)
                RefreshLocalLibrary();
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
            CatalogStatusText.Text = "Select a catalog patch first.";
            return;
        }
        if (!PatchCatalogClient.Disable(entry.Id, out var error))
        {
            CatalogStatusText.Text = "Disable failed: " + error;
            return;
        }
        CatalogStatusText.Text = "Disabled: " + entry.Title + " (" + entry.Id + ")";
        StatusText.Text = CatalogStatusText.Text;
        RefreshCatalogStates();
        RefreshLocalLibrary();
    }

    private void CatalogList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Selection is read lazily by the action buttons.
    }
}
