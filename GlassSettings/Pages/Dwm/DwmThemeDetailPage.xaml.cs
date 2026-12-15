using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;
using GlassSettings.Core.Customization;
using GlassSettings.Core.Layout;
using GlassSettings.Controls;
using GlassSettings.Core.Dwm;
using GlassSettings.Core.Registry;
using GlassSettings.Core.Snapshot;
using GlassSettings.Strings;
using GlassSettings.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.Foundation;

namespace GlassSettings.Pages.Dwm;

public sealed partial class DwmThemeDetailPage : Page, ISettingsCommitScopeProvider, IExternalRegistrySyncReloadable
{
    private const string ReflectionRegistryKey = "CustomThemeReflection";
    private const string MaterialRegistryKey = "CustomThemeMaterial";
    private const string AtlasRegistryKey = "CustomThemeAtlas";
    private const string LegacyAtlasRegistryKey = "AtlasThemeImage";
    private const string ReflectionIntensityKey = "ColorizationGlassReflectionIntensity";
    private const string MaterialOpacityKey = "MaterialOpacity";
    private const string ParallaxKey = "ColorizationGlassReflectionParallaxIntensity";
    private const string PolicyRegistryKey = "ColorizationGlassReflectionPolicy";
    private const string DefaultReflectionTilePath = "__glasssettings_default_reflection__";
    private const string DefaultMaterialTilePath = "__glasssettings_default_material__";

    /// <summary>Категория «Другие»: растровые изображения и плитка «По умолчанию».</summary>
    private const int ReflectionOtherCategory = 2;
    private const double HeroColumnGap = 24;
    private const double PolicyCardStackedThreshold = 450;
    private const double PolicyCardBesidePreviewMinWidth = 340;
    private const double PolicyLayoutHysteresis = 16;
    private const double GridTileWidth = 150;
    private const double AtlasGridTileWidth = 212;
    private const double GridTileGap = 12;
    private const int MaxTileColumns = 5;
    private const int MaxAtlasTileColumns = 4;

    private readonly ObservableCollection<ReflectionImageTileModel> _reflectionItems = [];
    private readonly ObservableCollection<ReflectionImageTileModel> _materialItems = [];
    private readonly ObservableCollection<AtlasImageTileModel> _atlasItems = [];
    private readonly DwmOpacityGroupRow _reflectionRow;
    private readonly DwmOpacityGroupRow _reflectionMaxRow;
    private Button _reflectionConfigureButton = null!;
    private Slider _intensitySlider = null!;
    private TextBlock _intensityValueText = null!;
    private Slider _parallaxSlider = null!;
    private TextBlock _parallaxValueText = null!;
    private Slider _materialOpacitySlider = null!;
    private TextBlock _materialOpacityValueText = null!;
    private Grid _reflectionHeaderSlider = null!;
    private Grid _materialHeaderSlider = null!;
    private Grid _parallaxHeaderSlider = null!;
    private Button? _exportAtlasButton;
    private FontIcon? _exportAtlasIcon;
    private TextBlock? _exportAtlasLabel;
    private const string ExportAtlasGlyph = "\uE74E";
    private bool _inactive;
    private bool _loading;
    private int _lastPivotIndex;
    private string? _currentReflectionPath;
    private string? _currentMaterialPath;
    private string? _currentAtlasPath;
    private bool _heroSideBySide = true;
    private bool _policyLayoutUpdating;
    private PolicyLayoutMode _policyLayoutMode = PolicyLayoutMode.Inline;
    private PolicyChromeLayoutState? _appliedLayoutState;
    private bool? _policyCardHeightLocked;
    private EventHandler<DesktopEnvironmentChangedEventArgs>? _environmentChangedHandler;
    private DispatcherQueueTimer? _wallpaperRefreshTimer;
    private DispatcherQueueTimer? _themeReloadTimer;
    private bool _reflectionUiReady;
    private int _themeReloadGeneration;
    private int _displayReflectionRevision;
    private readonly SemaphoreSlim _dynamicColorProfileRefreshGate = new(1, 1);
    private string? _pendingDisplayReflectionSource;
    private int _reflectionApplyDepth;
    private bool _reflectionCanvasMissing;
    private string? _reflectionRecipeSource;
    private ReflectionRenderState.State? _lastAppliedReflectionRecipe;
    private string? _lastThemeFilePath;
    private DwmRegistryHive _hive = DwmRegistryHive.Hkcu;

    private sealed class ActiveTileDownload
    {
        public double Progress { get; set; }
        public bool IsIndeterminate { get; set; } = true;
    }

    private readonly Dictionary<string, ActiveTileDownload> _activeTileDownloads =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<CancellationTokenSource> _pageDownloadCtsList = new();
    private bool _reflectionShowAll;
    private bool _materialShowAll;
    private bool _atlasShowAll;
    private bool _updatingScopeCombos;

    private readonly struct PolicyChromeLayoutState(
        bool heroSideBySide,
        PolicyLayoutMode mode) : IEquatable<PolicyChromeLayoutState>
    {
        public bool HeroSideBySide { get; } = heroSideBySide;
        public PolicyLayoutMode Mode { get; } = mode;

        public bool Equals(PolicyChromeLayoutState other) =>
            HeroSideBySide == other.HeroSideBySide && Mode == other.Mode;

        public override bool Equals(object? obj) => obj is PolicyChromeLayoutState other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(HeroSideBySide, Mode);
    }

    public DwmThemeDetailPage()
    {
        InitializeComponent();
        ConfigureSliderUi();
        ApplyLocalizedStrings();
        ConfigureCollectionExpanders();

        _reflectionRow = CreateOpacityRow(GlassSettingsResources.Get("Dwm_ReflectionOpacity"), "ColorizationGlassReflectionOpacity");
        _reflectionMaxRow = CreateOpacityRow(GlassSettingsResources.Get("Dwm_ReflectionOpacityMax"), "ColorizationGlassReflectionOpacityMaximized");
        _reflectionRow.Hive = _hive;
        _reflectionMaxRow.Hive = _hive;
        OpacityTabPanel.Children.Add(_reflectionRow);
        OpacityTabPanel.Children.Add(_reflectionMaxRow);
        ApplyUnsavedScopes();

        ReflectionItems.ItemsSource = _reflectionItems;
        _reflectionUiReady = true;
        MaterialItems.ItemsSource = _materialItems;
        AtlasItems.ItemsSource = _atlasItems;

        HeroLayoutHost.SizeChanged += (_, _) => UpdateHeroLayout();
        SizeChanged += (_, _) => SyncCollectionHeaderSliderLayout();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _hive = DwmNavigationContext.FromNavigationParameter(e.Parameter).Hive;
        HiveScopeBanner.Hive = _hive;
        ApplyUnsavedScopes();
        _reflectionRow.Hive = _hive;
        _reflectionMaxRow.Hive = _hive;
        RefreshParallelBranchWarnings();
        _ = RefreshHkcuConflictNoticeAsync();
    }

    private void ConfigureSliderUi()
    {
        ParallaxRow.IconGlyph = "\uE799";

        _intensitySlider = SettingsSliderFactory.Create();
        _intensityValueText = CreateSliderValueText();
        _reflectionHeaderSlider = SettingsSliderFactory.CreateSliderValueSuffixPanel(
            _intensitySlider,
            _intensityValueText);

        _materialOpacitySlider = SettingsSliderFactory.Create();
        _materialOpacityValueText = CreateSliderValueText();
        _materialHeaderSlider = SettingsSliderFactory.CreateSliderValueSuffixPanel(
            _materialOpacitySlider,
            _materialOpacityValueText);

        // Use one header-controls table. HeaderActions would activate the legacy bridge
        // and replace the directly populated intensity cell on Loaded.
        _reflectionConfigureButton = new Button();
        _reflectionConfigureButton.Click += ReflectionConfigure_OnClick;
        ReflectionCollectionExpander.HeaderControlsTable.StackFixedActionBelowSlider = true;
        ReflectionCollectionExpander.HeaderControlsTable.SetCell(0, null, _reflectionConfigureButton);
        ReflectionCollectionExpander.HeaderControlsTable.SetCell(
            1,
            GlassSettingsResources.Get("Dwm_Intensity"),
            _reflectionHeaderSlider);
        MaterialCollectionExpander.HeaderControlsTable.SetCell(
            0,
            GlassSettingsResources.Get("Dwm_Intensity"),
            _materialHeaderSlider);

        _parallaxSlider = SettingsSliderFactory.Create();
        _parallaxValueText = CreateSliderValueText();
        _parallaxHeaderSlider = SettingsSliderFactory.CreateSliderValueSuffixPanel(
            _parallaxSlider,
            _parallaxValueText);
        ParallaxRow.HeaderControlsTable.SetCell(
            0,
            GlassSettingsResources.Get("Dwm_Intensity"),
            _parallaxHeaderSlider);

        AttachGateSliders();
    }

    private void AttachGateSliders()
    {
        SettingsSliderCommit.Attach(
            _intensitySlider,
            () => !_loading && ReflectionCollectionExpander.IsGateOn,
            _ =>
            {
                UpdateValueLabels();
                LayeredPreview.RefreshLayerEffects();
            },
            value => SettingsSession.Current.WriteDwmDwordOrDelete(
                _hive,
                ReflectionIntensityKey, (uint)value, v => v == 0, livePreview: true),
            SettingsSliderCommit.CommitMode.LiveImmediate,
            onGestureCommitted: () => SettingsSession.Current.MarkDirty());

        SettingsSliderCommit.Attach(
            _parallaxSlider,
            () => !_loading && ParallaxRow.IsGateOn,
            _ => UpdateValueLabels(),
            value => SettingsSession.Current.WriteDwmDwordOrDelete(
                _hive,
                ParallaxKey, (uint)value, v => v == 13, livePreview: true),
            SettingsSliderCommit.CommitMode.LiveImmediate,
            onGestureCommitted: () => SettingsSession.Current.MarkDirty());

        SettingsSliderCommit.Attach(
            _materialOpacitySlider,
            () => !_loading && MaterialCollectionExpander.IsGateOn,
            _ =>
            {
                UpdateValueLabels();
                LayeredPreview.RefreshLayerEffects();
            },
            value => SettingsSession.Current.WriteDwmDwordOrDelete(
                _hive,
                MaterialOpacityKey, (uint)value, v => v == 0, livePreview: true),
            SettingsSliderCommit.CommitMode.LiveImmediate,
            onGestureCommitted: () => SettingsSession.Current.MarkDirty());
    }

    private static TextBlock CreateSliderValueText() =>
        new() { Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], VerticalAlignment = VerticalAlignment.Center };

    private void ApplyLocalizedStrings()
    {
        ParallaxRow.Title = GlassSettingsResources.Get("Dwm_ReflectionParallax");
        ParallaxRow.Description = GlassSettingsResources.Get("Dwm_ReflectionParallaxDesc");
        PolicyTitleText.Text = GlassSettingsResources.Get("Dwm_ReflectionPolicyLabel");
        PolicyDescText.Text = GlassSettingsResources.Get("Dwm_ReflectionPolicyDesc");
        SetPolicyCheckboxLabel(PolicyTitlebarCheck, GlassSettingsResources.Get("Dwm_ReflectionPolicyTitlebar"));
        SetPolicyCheckboxLabel(PolicyAeroPeekCheck, GlassSettingsResources.Get("Dwm_ReflectionPolicyAeroPeek"));
        SetPolicyCheckboxLabel(PolicyAeroSnapCheck, GlassSettingsResources.Get("Dwm_ReflectionPolicyAeroSnap"));
        EmptyText.Text = GlassSettingsResources.Get("Dwm_ReflectionEmpty");
        MaterialEmptyText.Text = GlassSettingsResources.Get("Dwm_MaterialEmpty");
        AtlasEmptyText.Text = GlassSettingsResources.Get("Dwm_AtlasEmpty");
        ConfigureScopeCombo(ReflectionScopeCombo, _reflectionShowAll);
        ConfigureScopeCombo(MaterialScopeCombo, _materialShowAll);
        ConfigureScopeCombo(AtlasScopeCombo, _atlasShowAll);
        UpdateReflectionSyncBanner();
        ReflectionInfoBlock.Title = GlassSettingsResources.Get("Dwm_ReflectionInfoTitle");
        ReflectionInfoBlock.Message = GlassSettingsResources.Get("Dwm_ReflectionInfoMessage");
        AdvancedExpander.Title = GlassSettingsResources.Get("Dwm_AdvancedColorizationTitle");

        ReflectionCollectionExpander.HeaderControlsTable.GetCell(1)!.Label =
            GlassSettingsResources.Get("Dwm_Intensity");
        MaterialCollectionExpander.HeaderControlsTable.GetCell(0)!.Label =
            GlassSettingsResources.Get("Dwm_Intensity");
        ParallaxRow.HeaderControlsTable.GetCell(0)!.Label =
            GlassSettingsResources.Get("Dwm_Intensity");
        SyncCollectionHeaderSliderLayout();

        if (ActivePivot.Items.Count >= 2)
        {
            ((PivotItem)ActivePivot.Items[0]).Header = GlassSettingsResources.Get("Dwm_PivotActive");
            ((PivotItem)ActivePivot.Items[1]).Header = GlassSettingsResources.Get("Dwm_PivotInactive");
        }
    }

    private void ConfigureScopeCombo(ComboBox combo, bool showAll)
    {
        _updatingScopeCombos = true;
        try
        {
            combo.Items.Clear();
            combo.Items.Add(GlassSettingsResources.Get("Dwm_ResourceScopeMine"));
            combo.Items.Add(GlassSettingsResources.Get("Dwm_ResourceScopeAll"));
            combo.SelectedIndex = showAll ? 1 : 0;
        }
        finally
        {
            _updatingScopeCombos = false;
        }
    }

    private static void SetPolicyCheckboxLabel(CheckBox checkBox, string text)
    {
        checkBox.Content = new TextBlock
        {
            Text = text,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
    }

    private void ConfigureCollectionExpanders()
    {
        ReflectionTexturesTab.Header = GlassSettingsResources.Get("Reflection_TabTextures");
        ReflectionPatternTab.Header = GlassSettingsResources.Get("Reflection_TabPattern");
        ReflectionOtherTab.Header = GlassSettingsResources.Get("Reflection_TabOther");
        _reflectionConfigureButton.Content = GlassSettingsResources.Get("Reflection_Configure");
        ReflectionCollectionExpander.IconGlyph = SettingsSectionGlyphs.Image;
        ReflectionCollectionExpander.Title = GlassSettingsResources.Get("Dwm_ReflectionCollection");
        ReflectionCollectionExpander.Description = GlassSettingsResources.Get("Dwm_ReflectionImageDesc");

        MaterialCollectionExpander.IconGlyph = SettingsSectionGlyphs.Image;
        MaterialCollectionExpander.Title = GlassSettingsResources.Get("Dwm_MaterialCollection");
        MaterialCollectionExpander.Description = GlassSettingsResources.Get("Dwm_MaterialCollectionDesc");

        AtlasCollectionExpander.IconGlyph = SettingsSectionGlyphs.Image;
        AtlasCollectionExpander.Title = GlassSettingsResources.Get("Dwm_AtlasCollection");
        AtlasCollectionExpander.Description = GlassSettingsResources.Get("Dwm_AtlasImageDesc");
        AtlasCollectionExpander.HeaderActions = BuildAtlasExportButton();
    }

    private Button BuildAtlasExportButton()
    {
        _exportAtlasIcon = new FontIcon { Glyph = ExportAtlasGlyph, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
        _exportAtlasLabel = new TextBlock
        {
            Text = GlassSettingsResources.Get("Dwm_ExportAtlasButton"),
            VerticalAlignment = VerticalAlignment.Center
        };

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        content.Children.Add(_exportAtlasIcon);
        content.Children.Add(_exportAtlasLabel);

        _exportAtlasButton = new Button
        {
            Content = content,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(_exportAtlasButton, GlassSettingsResources.Get("Dwm_ExportAtlasTooltip"));
        _exportAtlasButton.Click += ExportAtlasButton_OnClick;
        return _exportAtlasButton;
    }

    private async void ExportAtlasButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_exportAtlasButton is null)
            return;

        _exportAtlasButton.IsEnabled = false;
        try
        {
            var result = await ThemeAtlasExportService.SaveCurrentThemeAtlasAsync();
            switch (result.Status)
            {
                case ThemeAtlasExportService.ExportStatus.Saved:
                    LoadAtlasImages();
                    UpdateAtlasTilesLayout();
                    await ShowExportFeedbackAsync("\uE73E", GlassSettingsResources.Get("Dwm_ExportAtlasSaved"));
                    break;
                case ThemeAtlasExportService.ExportStatus.Failed:
                    await ShowExportFeedbackAsync("\uEA39", GlassSettingsResources.Get("Dwm_ExportAtlasFailed"));
                    break;
            }
        }
        finally
        {
            _exportAtlasButton.IsEnabled = true;
        }
    }

    private async Task ShowExportFeedbackAsync(string glyph, string text)
    {
        if (_exportAtlasIcon is null || _exportAtlasLabel is null)
            return;

        _exportAtlasIcon.Glyph = glyph;
        _exportAtlasLabel.Text = text;
        await Task.Delay(2200);
        _exportAtlasIcon.Glyph = ExportAtlasGlyph;
        _exportAtlasLabel.Text = GlassSettingsResources.Get("Dwm_ExportAtlasButton");
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        SettingsSession.Current.DirtyChanged += Session_OnDirtyChanged;
        LoadReflectionImages();
        LoadMaterialImages();
        LoadAtlasImages();
        // A topology change can happen while neither the platform nor this page runs.
        // Reconcile the applied value with the record of the current profile before the
        // selection is read, so the gallery shows what OpenGlass actually uses.
        await SynchronizeReflectionProfileAsync();
        Reload();
        _lastPivotIndex = ActivePivot.SelectedIndex;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, UpdateHeroLayout);
        RefreshPolicyUnsavedIndicator();
        AdvancedExpander.RefreshUnsavedIndicator();
        UpdateReflectionTilesLayout();
        UpdateMaterialTilesLayout();
        UpdateAtlasTilesLayout();
        RefreshParallelBranchWarnings();
        HookEnvironmentWatcher();
        _ = RefreshHkcuConflictNoticeAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        SettingsSession.Current.DirtyChanged -= Session_OnDirtyChanged;
        UnhookEnvironmentWatcher();
        _themeReloadTimer?.Stop();
        CancelActivePageDownloads();
        // Уход со страницы во время подготовки полотна не должен оставить штору
        // висеть на следующей странице.
        while (Interlocked.Exchange(ref _reflectionApplyDepth, 0) > 0)
            WindowBusyOverlayService.Pop();
    }

    private void CancelActivePageDownloads()
    {
        var active = _pageDownloadCtsList.ToArray();
        _pageDownloadCtsList.Clear();
        _activeTileDownloads.Clear();
        foreach (var cts in active)
        {
            try { cts.Cancel(); } catch { /* ignore */ }
            cts.Dispose();
        }
    }

    private void HookEnvironmentWatcher()
    {
        if (_environmentChangedHandler is not null)
            return;

        if (DesktopEnvironmentWatcher.Current is not { } watcher)
        {
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, HookEnvironmentWatcher);
            return;
        }

        _lastThemeFilePath = TryGetCurrentThemeRegistryPathNormalized();

        _environmentChangedHandler = (_, e) =>
            DispatcherQueue.TryEnqueue(() => OnDesktopEnvironmentChanged(e));
        watcher.Changed += _environmentChangedHandler;
    }

    private static string? TryGetCurrentThemeRegistryPathNormalized()
    {
        if (!VisualStyleThemeManager.TryGetCurrentThemeRegistryFilePath(out var path)
            || string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        return path;
    }

    private void UnhookEnvironmentWatcher()
    {
        if (_environmentChangedHandler is null ||
            DesktopEnvironmentWatcher.Current is not { } watcher)
        {
            return;
        }

        watcher.Changed -= _environmentChangedHandler;
        _environmentChangedHandler = null;
    }

    private void OnDesktopEnvironmentChanged(DesktopEnvironmentChangedEventArgs e)
    {
        if (!IsLoaded)
            return;

        if (e.DisplayChanged)
            _ = RebindReflectionToDisplayAsync();
        if (e.ThemeChanged || e.AccentChanged)
        {
            ScheduleThemeChangeReload();
            // The watcher has already debounced and fingerprinted this event. Start
            // color regeneration now instead of waiting for the UI reload timer; a
            // display rebind owns synchronization when topology changed at the same time.
            if (!e.DisplayChanged)
                _ = SynchronizeReflectionProfileAsync();
        }

        if (e.WallpaperChanged)
            ScheduleWallpaperLayerRefresh();
    }

    /// <summary>
    /// Keeps OpenGlass on the image GlassSettings knows about. The applied value is
    /// reconciled with the record of the current display profile using the same ABI
    /// decision table as the optional platform helper: re-apply the profile canvas,
    /// rebuild it from the stored recipe when the canvas is missing, or remove the
    /// value so OpenGlass falls back to its default reflection. An image that is not
    /// one of our published canvases is never overwritten.
    /// </summary>
    private async Task SynchronizeReflectionProfileAsync()
    {
        if (_hive != DwmRegistryHive.Hkcu) return;
        try
        {
            string profile = ReflectionDisplayProfile.Capture().Key;
            var record = ReflectionRenderState.ReadProfileRecord();
            var ready = ReflectionRenderState.ReadReadyProfile();
            if (ready is null && record is { } legacyRecord
                && legacyRecord.Profile == profile
                && ReflectionCanvasPath.IsLegacyCanvasForProfile(legacyRecord.Output, profile)
                && ReflectionRenderState.IsLegacyProfileOutputReference(legacyRecord.Output)
                && ReflectionRenderState.CanRegenerate(legacyRecord))
            {
                // Migrate a verified legacy PNG, or rebuild from the recorded source if
                // its hash is no longer valid. No filename/location-only adoption.
                try { await ReflectionTextureService.PrepareAsync(legacyRecord.Source, legacyRecord.Settings, profile); }
                catch (Exception error)
                {
                    System.Diagnostics.Trace.TraceWarning("Legacy reflection migration failed: {0}", error);
                }
            }

            // The display topology may have changed while the legacy canvas was checked
            // or rebuilt; make the decision from a fresh profile/state snapshot.
            profile = ReflectionDisplayProfile.Capture().Key;
            record = ReflectionRenderState.ReadProfileRecord();
            ready = ReflectionRenderState.ReadReadyProfile();
            await RefreshDynamicColorCanvasIfStaleAsync(profile);
            record = ReflectionRenderState.ReadProfileRecord();
            ready = ReflectionRenderState.ReadReadyProfile();
            var active = DwmRegistryStore.ReadString(_hive, ReflectionRegistryKey);
            var decision = ReflectionProfilePolicy.DecideForRegistry(
                active, ready?.Output, record is not null && ReflectionRenderState.CanRegenerate(record));
            if (decision.Action == ReflectionProfileAction.None) return;

            bool changed;
            using (var publication = new Mutex(false, ReflectionDisplayProfile.PublicationMutex))
            {
                bool held;
                try { held = publication.WaitOne(TimeSpan.FromSeconds(10)); }
                catch (AbandonedMutexException) { held = true; }
                if (!held) return;
                try
                {
                    changed = decision.Action switch
                    {
                        ReflectionProfileAction.Adopt => ReflectionRenderState.AdoptReadyProfile(),
                        ReflectionProfileAction.Regenerate => await RegenerateProfileCanvasAsync(record, profile),
                        _ => ReflectionRenderState.ClearAppliedProfile(active)
                    };
                }
                finally { publication.ReleaseMutex(); }
            }
            if (!changed) return;
            System.Diagnostics.Debug.WriteLine(
                $"[ReflectionConfigure] synchronize: {decision.Action} profile={profile}");
            // A running OpenGlass must re-read immediately: the value changed under it.
            Core.Platform.LiveReloadScheduler.NotifyThemeChangedNow();
            // The value we wrote is not an unsaved edit: the baseline follows it.
            SettingsSession.Current.SyncScopeBaseline(DwmThemeScopeCatalog.ReflectionCollectionScope());
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Reflection profile synchronize: {0}", error);
        }
    }

    /// <summary>
    /// Rebuilds a current, ready accent- or theme-following canvas when its render
    /// stamp no longer matches Windows. The reload is sent only after publication and
    /// only when that exact output is currently applied.
    /// </summary>
    private async Task RefreshDynamicColorCanvasIfStaleAsync(string profile)
    {
        if (_hive != DwmRegistryHive.Hkcu) return;
        await _dynamicColorProfileRefreshGate.WaitAsync();
        try
        {
            if (_hive != DwmRegistryHive.Hkcu || !IsLoaded
                || ReflectionDisplayProfile.Capture().Key != profile) return;
            var ready = ReflectionRenderState.ReadReadyProfile();
            if (ready is null || ready.Profile != profile) return;
            if (!ReflectionTextureService.IsDynamicColorCanvasStale(ready)) return;

            var previousAccentRgb = ready.RenderedAccentRgb;
            var previousThemeIsDark = ready.RenderedThemeIsDark;
            var output = ready.Output;
            bool RecipeIsStillCurrent()
            {
                var current = ReflectionRenderState.ReadProfileRecord();
                return current is { Version: 2, Ready: true }
                    && current.Profile == ready.Profile
                    && current.Width == ready.Width && current.Height == ready.Height
                    && SamePath(current.Output, ready.Output)
                    && SamePath(current.Source, ready.Source)
                    && current.SourceHash == ready.SourceHash
                    && current.OutputHash == ready.OutputHash
                    && current.Settings.Normalize() == ready.Settings.Normalize()
                    && current.RenderedAccentRgb == ready.RenderedAccentRgb
                    && current.RenderedThemeIsDark == ready.RenderedThemeIsDark;
            }
            await ReflectionTextureService.PrepareAsync(
                ready.Source, ready.Settings, profile, canPublish: RecipeIsStillCurrent);
            if (_hive != DwmRegistryHive.Hkcu || ReflectionDisplayProfile.Capture().Key != profile) return;

            var refreshed = ReflectionRenderState.ReadReadyProfile();
            if (refreshed is null || refreshed.Profile != profile || !SamePath(refreshed.Output, output)
                || !SamePath(refreshed.Source, ready.Source)
                || refreshed.Settings.Normalize() != ready.Settings.Normalize()
                || (refreshed.RenderedAccentRgb == previousAccentRgb
                    && refreshed.RenderedThemeIsDark == previousThemeIsDark)
                || ReflectionTextureService.IsDynamicColorCanvasStale(refreshed)) return;

            if (SamePath(DwmRegistryStore.ReadString(_hive, ReflectionRegistryKey), refreshed.Output))
                Core.Platform.LiveReloadScheduler.NotifyThemeChangedNow();
        }
        catch (OperationCanceledException)
        {
            // A newer recipe or color update won the publication race; no retry is needed here.
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Dynamic-color reflection canvas refresh failed: {0}", error);
        }
        finally { _dynamicColorProfileRefreshGate.Release(); }
    }

    /// <summary>
    /// The profile has a recipe but no canvas: build the canvas again from the stored
    /// source and settings, then apply it. Returns false when the recipe cannot be
    /// rendered any more; the decision table then falls back to removing the value.
    /// </summary>
    private async Task<bool> RegenerateProfileCanvasAsync(ReflectionRenderState.State? record, string profile)
    {
        if (record is null) return false;
        try
        {
            await ReflectionTextureService.PrepareAsync(record.Source, record.Settings, profile);
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Reflection canvas regeneration failed: {0}", error);
            return ReflectionRenderState.ClearAppliedProfile(
                DwmRegistryStore.ReadString(_hive, ReflectionRegistryKey));
        }
        if (ReflectionRenderState.AdoptReadyProfile()) return true;
        return ReflectionRenderState.ClearAppliedProfile(
            DwmRegistryStore.ReadString(_hive, ReflectionRegistryKey));
    }

    private async Task RebindReflectionToDisplayAsync()
    {
        if (_hive != DwmRegistryHive.Hkcu) { Reload(); return; }
        int revision = ++_displayReflectionRevision;
        var activeAtSignal = DwmRegistryStore.ReadString(_hive, ReflectionRegistryKey);
        // Transfer only a current-SID canvas or an exact per-user legacy profile
        // reference; legacy bytes themselves are trusted only by the migration hash check.
        if (!ReflectionProfilePolicy.IsPublishedCanvas(activeAtSignal)
            && !ReflectionProfilePolicy.IsLegacyRepairCandidate(activeAtSignal)
            && ReflectionRenderState.ReadReadyProfile() is null) { Reload(); return; }
        var previous = ReflectionRenderState.ReadRecipeForOutput(_currentReflectionPath) ?? _lastAppliedReflectionRecipe;
        if (previous is null) { Reload(); return; }
        string? selectedPath = _currentReflectionPath;
        try
        {
            string profile = ReflectionDisplayProfile.Capture().Key;
            var matching = ReflectionRenderState.Read();
            var recipe = matching ?? previous;
            _pendingDisplayReflectionSource = recipe.Source;
            UpdateReflectionTileSelection();
            bool StillSelected()
            {
                if (!IsLoaded || revision != _displayReflectionRevision || _hive != DwmRegistryHive.Hkcu) return false;
                var active = NormalizePath(DwmRegistryStore.ReadString(_hive, ReflectionRegistryKey));
                // Host may already have restored this profile, or selected default
                // while GS builds the missing canvas. Never replace an external image.
                return (ReflectionProfilePolicy.IsPublishedCanvas(active)
                        || ReflectionProfilePolicy.IsLegacyRepairCandidate(active))
                    && (SamePath(active, selectedPath) || (matching is not null && SamePath(active, matching.Output))
                        || string.IsNullOrWhiteSpace(active));
            }
            await ApplyReflectionSourceAsync(recipe.Source, recipe.Settings, profile, StillSelected, activeAtSignal);
            // Whatever the transfer produced, the applied value must end up matching
            // the record of this profile - the same table, not a second hot-plug rule.
            await SynchronizeReflectionProfileAsync();
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Reflection display rebind failed: {0}", error);
        }
        finally
        {
            if (revision == _displayReflectionRevision)
            {
                _pendingDisplayReflectionSource = null;
                if (IsLoaded) Reload();
            }
        }
    }

    private void ScheduleThemeChangeReload()
    {
        _themeReloadTimer ??= DispatcherQueue.CreateTimer();
        // DesktopEnvironmentWatcher already applies a 110 ms fingerprint debounce;
        // this short coalescing timer is a settle retry, not the render's start delay.
        _themeReloadTimer.Interval = TimeSpan.FromMilliseconds(250);
        _themeReloadTimer.IsRepeating = false;
        _themeReloadGeneration++;
        _themeReloadTimer.Tick -= OnThemeReloadTick;
        _themeReloadTimer.Tick += OnThemeReloadTick;
        _themeReloadTimer.Stop();
        _themeReloadTimer.Start();
    }

    private void OnThemeReloadTick(DispatcherQueueTimer sender, object args)
    {
        sender.Tick -= OnThemeReloadTick;
        if (!IsLoaded)
            return;

        var generation = _themeReloadGeneration;
        try
        {
            if (!IsLoaded || generation != _themeReloadGeneration)
                return;

            _lastThemeFilePath = TryGetCurrentThemeRegistryPathNormalized();
            Reload();
            _ = SynchronizeReflectionProfileAsync(); // Retry once against settled theme/accent values.
            RefreshPolicyUnsavedIndicator();
            PageShell.RefreshSessionNoticeProgrammatic();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"GlassSettings DwmThemeDetailPage.OnThemeReloadTick: {ex}");
        }
    }

    private void ScheduleWallpaperLayerRefresh()
    {
        _wallpaperRefreshTimer ??= DispatcherQueue.CreateTimer();
        _wallpaperRefreshTimer.Interval = TimeSpan.FromMilliseconds(120);
        _wallpaperRefreshTimer.IsRepeating = false;
        _wallpaperRefreshTimer.Tick -= OnWallpaperLayerRefreshTick;
        _wallpaperRefreshTimer.Tick += OnWallpaperLayerRefreshTick;
        _wallpaperRefreshTimer.Stop();
        _wallpaperRefreshTimer.Start();
    }

    private void OnWallpaperLayerRefreshTick(DispatcherQueueTimer sender, object args)
    {
        sender.Tick -= OnWallpaperLayerRefreshTick;
        if (!IsLoaded)
            return;

        LayeredPreview.RefreshWallpaperLayer();
    }

    private void Session_OnDirtyChanged(object? sender, EventArgs e)
    {
        RefreshPolicyUnsavedIndicator();
        AdvancedExpander.RefreshUnsavedIndicator();
        RefreshParallelBranchWarnings();
        _ = RefreshHkcuConflictNoticeAsync();
    }

    private void ApplyUnsavedScopes()
    {
        AdvancedExpander.UnsavedScope = DwmThemeScopeCatalog.AdvancedScope(_hive);
        ParallaxRow.UnsavedScope = DwmThemeScopeCatalog.ParallaxScope(_hive);
        _reflectionRow.UnsavedScope = DwmThemeScopeCatalog.ReflectionOpacityScope(_hive);
        _reflectionMaxRow.UnsavedScope = DwmThemeScopeCatalog.ReflectionMaxOpacityScope(_hive);
        ReflectionCollectionExpander.UnsavedScope = SettingsCommitScope.ForDwmKeys(
            _hive,
            [ReflectionRegistryKey, ReflectionIntensityKey]);
        MaterialCollectionExpander.UnsavedScope = SettingsCommitScope.ForDwmKeys(
            _hive,
            [MaterialRegistryKey, MaterialOpacityKey]);
        AtlasCollectionExpander.UnsavedScope = DwmThemeScopeCatalog.AtlasScope(_hive);
    }

    private void RefreshParallelBranchWarnings()
    {
        ApplySectionParallelWarning(
            (visible, tooltip, marker) => ParallaxRow.SetParallelBranchWarning(visible, tooltip, marker),
            [ParallaxKey]);
        ApplySectionParallelWarning(
            (visible, tooltip, marker) => _reflectionRow.SetParallelBranchWarning(visible, tooltip, marker),
            DwmThemeScopeCatalog.ReflectionOpacityKeys);
        ApplySectionParallelWarning(
            (visible, tooltip, marker) => _reflectionMaxRow.SetParallelBranchWarning(visible, tooltip, marker),
            DwmThemeScopeCatalog.ReflectionMaxOpacityKeys);
        ApplySectionParallelWarning(
            (visible, tooltip, marker) => ReflectionCollectionExpander.SetParallelBranchWarning(visible, tooltip, marker),
            [ReflectionRegistryKey, ReflectionIntensityKey]);
        ApplySectionParallelWarning(
            (visible, tooltip, marker) => MaterialCollectionExpander.SetParallelBranchWarning(visible, tooltip, marker),
            [MaterialRegistryKey, MaterialOpacityKey]);
        ApplySectionParallelWarning(
            (visible, tooltip, marker) => AtlasCollectionExpander.SetParallelBranchWarning(visible, tooltip, marker),
            [AtlasRegistryKey, LegacyAtlasRegistryKey]);
        SyncCollectionHeaderSliderLayout();
    }

    private void SyncCollectionHeaderSliderLayout()
    {
        SpoilerHeaderControlsTable.SyncLabelColumnWidthsAcross([
            ReflectionCollectionExpander.HeaderControlsTable,
            MaterialCollectionExpander.HeaderControlsTable,
            ParallaxRow.HeaderControlsTable]);
        ReflectionCollectionExpander.RefreshHeaderActionsLayout(resetStackState: true);
        MaterialCollectionExpander.RefreshHeaderActionsLayout(resetStackState: true);
        ParallaxRow.RefreshHeaderLayout();
    }

    private void RefreshPolicyUnsavedIndicator()
    {
        var pending = SettingsSession.Current.HasUnsavedInScope(DwmThemeScopeCatalog.PolicyScope(_hive));
        PolicyUnsavedDot.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
    }

    private static DwmOpacityGroupRow CreateOpacityRow(string title, string regBase)
    {
        var row = new DwmOpacityGroupRow
        {
            Title = title,
            Description = GlassSettingsResources.Get("Dwm_ReflectionOpacityDesc"),
            IconGlyph = SettingsSectionGlyphs.ForKind(SettingsSectionGlyphs.SectionKind.Opacity),
            RegistryValueName = regBase,
            UseOpenGlassOpacitySemantics = true,
            UseSliderValueSuffix = true,
            UseParentGate = false
        };
        row.BuildControls();
        return row;
    }

    private void LoadReflectionImages()
    {
        PopulateCollection(
            _reflectionItems,
            BuildReflectionItemsWithDefault(),
            EmptyStateHost,
            ReflectionItems,
            UpdateReflectionTilesLayout,
            model => _ = TryDeleteReflectionImageAsync(model),
            () => _ = StartBatchDownloadCurrentListAsync(ThemeResourceCollection.GlassReflection));
        UpdateReflectionTileSelection();
    }

    private void LoadMaterialImages() =>
        PopulateCollection(
            _materialItems,
            BuildMaterialItemsWithDefault(),
            MaterialEmptyStateHost,
            MaterialItems,
            UpdateMaterialTilesLayout,
            model => _ = TryDeleteMaterialImageAsync(model),
            () => _ = StartBatchDownloadCurrentListAsync(ThemeResourceCollection.ThemeMaterial));

    private void LoadAtlasImages()
    {
        var items = BuildAtlasItemsWithCloud();
        AtlasPreviewTrace.PageLoad(items.Count);
        PopulateAtlasCollection(items);

        var localItems = items.Where(i => !i.IsCloudPlaceholder).ToList();
        if (localItems.Count > 0)
            _ = GenerateAtlasPreviewsAsync(localItems);
    }

    private IReadOnlyList<ThemeImageItem> BuildAtlasItemsWithCloud()
    {
        var local = ThemeImageCatalog.LoadAtlasImages();
        var missing = OnlineResourceCatalogService.GetMissingCatalogItems(
            ThemeResourceCollection.AtlasTheme,
            subCategoryFilter: null,
            includeIgnored: _atlasShowAll);
        return MergeLocalAndCloudItems(local, missing);
    }

    private static List<ThemeImageItem> MergeLocalAndCloudItems(
        IEnumerable<ThemeImageItem> localItems,
        IReadOnlyList<OnlineResourceItem> missingCloudItems)
    {
        var list = new List<ThemeImageItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in localItems)
        {
            var normalized = NormalizePath(item.FilePath) ?? item.FilePath;
            if (seen.Add(normalized))
                list.Add(item);
        }

        foreach (var cloud in missingCloudItems)
        {
            var normalized = NormalizePath(cloud.LocalPrimaryPath) ?? cloud.LocalPrimaryPath;
            if (!seen.Add(normalized))
                continue;

            list.Add(new ThemeImageItem
            {
                Title = cloud.Title,
                FilePath = cloud.LocalPrimaryPath,
                OnlineCatalogItem = cloud,
            });
        }

        list.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Title, b.Title));
        return list;
    }

    private void PopulateAtlasCollection(IReadOnlyList<ThemeImageItem> items)
    {
        _atlasItems.Clear();

        if (items.Count == 0)
        {
            AtlasEmptyStateHost.Visibility = Visibility.Visible;
            AtlasItems.Visibility = Visibility.Collapsed;
            return;
        }

        foreach (var item in items)
        {
            var model = new AtlasImageTileModel(item);
            model.DeleteRequested += (_, _) => _ = TryDeleteAtlasImageAsync(model);
            model.DownloadAllRequested += (_, _) => _ = StartBatchDownloadCurrentListAsync(ThemeResourceCollection.AtlasTheme);
            var key = NormalizePath(model.FilePath) ?? model.FilePath;
            if (model.IsCloudDownload && _activeTileDownloads.TryGetValue(key, out var active))
                model.SetDownloading(active.Progress, active.IsIndeterminate);
            _atlasItems.Add(model);
        }

        AtlasEmptyStateHost.Visibility = Visibility.Collapsed;
        AtlasItems.Visibility = Visibility.Visible;
        AtlasPreviewTrace.PagePopulate(_atlasItems.Count);
        UpdateAtlasTilesLayout();
    }

    private async System.Threading.Tasks.Task GenerateAtlasPreviewsAsync(IReadOnlyList<ThemeImageItem> items)
    {
        foreach (var item in items)
        {
            try
            {
                var pngBytes = await System.Threading.Tasks.Task.Run(() =>
                    ThemeImageCatalog.TryGenerateAtlasPreviewBytes(item.FilePath));

                Microsoft.UI.Xaml.Media.ImageSource? image = null;
                if (pngBytes is not null)
                    image = await ThemeImageCatalog.DecodeAtlasPreviewAsync(pngBytes);

                var finalImage = image;
                DispatcherQueue.TryEnqueue(() =>
                {
                    var model = _atlasItems.FirstOrDefault(m => m.FilePath == item.FilePath);
                    if (model == null)
                    {
                        AtlasPreviewTrace.UiUpdate(item.Title, "skip", "model not found in collection");
                        return;
                    }

                    if (finalImage != null)
                    {
                        model.UpdateImage(finalImage);
                        AtlasPreviewTrace.UiUpdate(item.Title, "Ready");
                    }
                    else
                    {
                        model.SetPreviewFailed();
                        AtlasPreviewTrace.UiUpdate(item.Title, "Failed");
                    }
                });
            }
            catch (Exception ex)
            {
                AtlasPreviewTrace.Exception($"GenerateAtlasPreviewsAsync:{item.Title}", ex);
                DispatcherQueue.TryEnqueue(() =>
                {
                    var model = _atlasItems.FirstOrDefault(m => m.FilePath == item.FilePath);
                    model?.SetPreviewFailed();
                    AtlasPreviewTrace.UiUpdate(item.Title, "Failed", ex.Message);
                });
            }
        }
    }

    private void PopulateCollection(
        ObservableCollection<ReflectionImageTileModel> target,
        IReadOnlyList<ThemeImageItem> items,
        Border emptyHost,
        ItemsView itemsView,
        Action updateLayout,
        Action<ReflectionImageTileModel> onDeleteRequested,
        Action onDownloadAllRequested)
    {
        target.Clear();

        if (items.Count == 0)
        {
            emptyHost.Visibility = Visibility.Visible;
            itemsView.Visibility = Visibility.Collapsed;
            return;
        }

        foreach (var item in items)
        {
            var model = new ReflectionImageTileModel(item);
            model.DeleteRequested += (_, _) => onDeleteRequested(model);
            model.DownloadAllRequested += (_, _) => onDownloadAllRequested();
            var key = NormalizePath(model.FilePath) ?? model.FilePath;
            if (model.IsCloudDownload && _activeTileDownloads.TryGetValue(key, out var active))
                model.SetDownloading(active.Progress, active.IsIndeterminate);
            target.Add(model);
        }

        emptyHost.Visibility = Visibility.Collapsed;
        itemsView.Visibility = Visibility.Visible;
        updateLayout();
    }

    private IReadOnlyList<ThemeImageItem> BuildReflectionItemsWithDefault()
    {
        var category = Math.Max(0, ReflectionCategoryPivot.SelectedIndex);
        var local = ThemeImageCatalog.LoadReflectionImages()
            .Where(item => ReflectionCategory(item.FilePath) == category);
        Func<OnlineResourceItem, bool> subFilter = category switch
        {
            0 => static item => string.Equals(item.SubCategory, "Textured", StringComparison.OrdinalIgnoreCase),
            1 => static item => string.Equals(item.SubCategory, "Pattern", StringComparison.OrdinalIgnoreCase),
            _ => static item => !string.Equals(item.SubCategory, "Textured", StringComparison.OrdinalIgnoreCase)
                                && !string.Equals(item.SubCategory, "Pattern", StringComparison.OrdinalIgnoreCase),
        };
        var missing = OnlineResourceCatalogService.GetMissingCatalogItems(
            ThemeResourceCollection.GlassReflection, subFilter, includeIgnored: _reflectionShowAll);
        var items = MergeLocalAndCloudItems(local, missing);
        if (category != ReflectionOtherCategory) return items;
        // Системное отражение OpenGlass — не «рисунок», а вариант по умолчанию,
        // поэтому плитка живёт в «Другие» рядом с прочими растровыми изображениями.
        items.Insert(0, new ThemeImageItem
        {
            Title = GlassSettingsResources.Get("Dwm_DefaultReflectionTile"),
            FilePath = DefaultReflectionTilePath,
            ImageStyle = ThemeImageStyle.DefaultReflection
        });
        return items;
    }

    /// <summary>
    /// Плитка системного материала — маркер: изображение декодирует сама плитка, чтобы
    /// сборка списка на UI-потоке не ждала ресурс Windows.
    /// </summary>
    private IReadOnlyList<ThemeImageItem> BuildMaterialItemsWithDefault()
    {
        var local = ThemeImageCatalog.LoadMaterialImages();
        var missing = OnlineResourceCatalogService.GetMissingCatalogItems(
            ThemeResourceCollection.ThemeMaterial,
            subCategoryFilter: null,
            includeIgnored: _materialShowAll);
        var items = MergeLocalAndCloudItems(local, missing);
        items.Insert(0, new ThemeImageItem
        {
            Title = GlassSettingsResources.Get("Dwm_DefaultMaterialTile"),
            FilePath = DefaultMaterialTilePath,
            ImageStyle = ThemeImageStyle.DefaultMaterial
        });
        return items;
    }

    private void Reload()
    {
        _loading = true;
        UpdateReflectionSyncBanner();
        _currentReflectionPath = NormalizePath(DwmRegistryStore.ReadStringForPage(_hive, ReflectionRegistryKey));
        var appliedRecipe = ReflectionRenderState.ReadRecipeForOutput(_currentReflectionPath);
        if (appliedRecipe is not null) _lastAppliedReflectionRecipe = appliedRecipe;
        _currentMaterialPath = NormalizePath(DwmRegistryStore.ReadStringForPage(_hive, MaterialRegistryKey));
        _currentAtlasPath = NormalizePath(DwmRegistryStore.ReadStringForPage(_hive, AtlasRegistryKey));
        if (string.IsNullOrWhiteSpace(_currentAtlasPath))
            _currentAtlasPath = NormalizePath(DwmRegistryStore.ReadStringForPage(_hive, LegacyAtlasRegistryKey));
        ApplyOpacityRegistryNames();

        ReflectionCollectionExpander.IsGateOn = IsReflectionCollectionGateOn();
        MaterialCollectionExpander.IsGateOn = IsMaterialCollectionGateOn();
        ReloadIntensityRow();
        ReloadParallaxRow();
        ReloadMaterialOpacityRow();
        ReloadPolicy();
        _reflectionRow.Reload();
        _reflectionMaxRow.Reload();

        var hasActiveAtlas = DwmRegistryStore.HasAnyPresentForPage(
            _hive,
            [AtlasRegistryKey, LegacyAtlasRegistryKey]);
        AtlasCollectionExpander.IsGateOn = hasActiveAtlas;
        AtlasCollectionExpander.IsExpansionEnabled = hasActiveAtlas;
        ApplyPolicyGateVisual(PolicyGateSwitch.IsOn);

        UpdateValueLabels();
        var reflectionSource = string.IsNullOrEmpty(_currentReflectionPath) ? DefaultReflectionTilePath
            : ReflectionTextureService.ResolveSource(_currentReflectionPath);
        var activeCategory = ReflectionCategory(reflectionSource);
        if (ReflectionCategoryPivot.SelectedIndex != activeCategory)
        {
            ReflectionCategoryPivot.SelectedIndex = activeCategory;
            LoadReflectionImages();
        }
        UpdateReflectionTileSelection();
        UpdateMaterialTileSelection();
        UpdateAtlasTileSelection();
        RefreshParallelBranchWarnings();
        _ = RefreshHkcuConflictNoticeAsync();
        LayeredPreview.RefreshLayers();
        _loading = false;
    }

    private bool IsReflectionCollectionGateOn() =>
        DwmRegistryStore.HasAnyPresentForPage(_hive, [ReflectionRegistryKey, ReflectionIntensityKey]);

    private bool IsMaterialCollectionGateOn() =>
        DwmRegistryStore.HasAnyPresentForPage(_hive, [MaterialRegistryKey, MaterialOpacityKey]);

    private void ReloadIntensityRow()
    {
        var opt = DwmRegistryStore.ReadDwordForPage(_hive, ReflectionIntensityKey);
        _intensitySlider.Value = Math.Clamp(opt ?? DwmDefaults.DefaultWhenKeyAbsent(ReflectionIntensityKey), 0u, 100u);
        _intensitySlider.IsEnabled = ReflectionCollectionExpander.IsGateOn;
        SettingsSliderCommit.SyncCommittedValue(_intensitySlider, _intensitySlider.Value);
    }

    private void ReloadParallaxRow()
    {
        var opt = DwmRegistryStore.ReadDwordForPage(_hive, ParallaxKey);
        ParallaxRow.IsGateOn = DwmRegistryStore.ValueExistsForPage(_hive, ParallaxKey);
        _parallaxSlider.Value = Math.Clamp(opt ?? DwmDefaults.DefaultWhenKeyAbsent(ParallaxKey), 0u, 100u);
        _parallaxSlider.IsEnabled = ParallaxRow.IsGateOn;
        SettingsSliderCommit.SyncCommittedValue(_parallaxSlider, _parallaxSlider.Value);
    }

    private void ReloadMaterialOpacityRow()
    {
        var opt = DwmRegistryStore.ReadDwordForPage(_hive, MaterialOpacityKey);
        _materialOpacitySlider.Value = Math.Clamp(opt ?? DwmDefaults.DefaultWhenKeyAbsent(MaterialOpacityKey), 0u, 100u);
        _materialOpacitySlider.IsEnabled = MaterialCollectionExpander.IsGateOn;
        SettingsSliderCommit.SyncCommittedValue(_materialOpacitySlider, _materialOpacitySlider.Value);
    }

    /// <summary>
    /// Explains the state the reconciliation left OpenGlass in: which canvas is
    /// applied for this display profile, or that the profile has a recipe but no
    /// canvas yet and it can be generated right here.
    /// </summary>
    private void UpdateReflectionSyncBanner()
    {
        var record = _hive == DwmRegistryHive.Hkcu ? ReflectionRenderState.ReadProfileRecord() : null;
        _reflectionCanvasMissing = record is not null && ReflectionRenderState.ReadReadyProfile() is null;
        _reflectionRecipeSource = _reflectionCanvasMissing && ReflectionRenderState.CanRegenerate(record)
            ? record!.Source
            : null;
        if (!_reflectionCanvasMissing)
        {
            ReflectionSyncBanner.Visibility = Visibility.Collapsed;
            return;
        }
        ReflectionSyncBanner.Visibility = Visibility.Visible;
        ReflectionSyncBannerText.Text = _reflectionRecipeSource is null
            ? GlassSettingsResources.Get("Dwm_ReflectionCanvasUnavailable")
            : GlassSettingsResources.Get("Dwm_ReflectionCanvasMissing");
        ReflectionSyncBannerButton.Content = GlassSettingsResources.Get("Dwm_ReflectionCanvasGenerate");
        ReflectionSyncBannerButton.Visibility = _reflectionRecipeSource is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void ReflectionSyncBannerButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_reflectionRecipeSource is null) return;
        ReflectionSyncBannerButton.IsEnabled = false;
        try
        {
            string profile = ReflectionDisplayProfile.Capture().Key;
            var record = ReflectionRenderState.ReadProfileRecord();
            if (record is null) return;
            await ReflectionTextureService.PrepareAsync(record.Source, record.Settings, profile);
            await SynchronizeReflectionProfileAsync();
            Reload();
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Reflection canvas generation failed: {0}", error);
            await HostedConfirmationDialogService.ConfirmAsync(new HostedConfirmationSpec
            {
                Title = GlassSettingsResources.Get("Dialog_ReflectionPrepareFailedTitle"),
                Body = HostedConfirmationDialogService.CreateBody(
                    GlassSettingsResources.Format("Dialog_ReflectionPrepareFailedBody",
                        GlassSettings.Core.Platform.PlatformPaths.ReflectionAppliedDirectory,
                        error.Message)),
                Footer = HostedConfirmationDialogService.CreateFooter(
                    GlassSettingsResources.Get("Dialog_Understood"))
            });
        }
        finally
        {
            ReflectionSyncBannerButton.IsEnabled = true;
            UpdateReflectionSyncBanner();
        }
    }

    private void UpdateReflectionTileSelection()
    {
        var source = _pendingDisplayReflectionSource
            ?? (_currentReflectionPath is { } path ? ReflectionTextureService.ResolveSource(path) : null);
        UpdateDefaultAwareTileSelection(_reflectionItems, source, DefaultReflectionTilePath);
        _reflectionConfigureButton.IsEnabled = _pendingDisplayReflectionSource is null && source is not null &&
            _reflectionItems.Any(item => !item.IsCloudDownload && SamePath(item.FilePath, source)) &&
            ReflectionCategory(source) == ReflectionCategoryPivot.SelectedIndex &&
            (ReflectionTextureService.IsTexture(source) || SvgReflectionRenderer.IsPattern(source));
    }

    private static int ReflectionCategory(string path)
    {
        if (path == DefaultReflectionTilePath) return ReflectionOtherCategory;
        var parent = Path.GetFileName(Path.GetDirectoryName(path));
        if (string.Equals(parent, "Textured", StringComparison.OrdinalIgnoreCase)) return 0;
        return string.Equals(parent, "Pattern", StringComparison.OrdinalIgnoreCase) ? 1 : ReflectionOtherCategory;
    }

    private void ReflectionCategory_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_reflectionUiReady || _loading) return;
        LoadReflectionImages();
    }

    private async void ReflectionConfigure_OnClick(object sender, RoutedEventArgs e)
    {
        if (_currentReflectionPath is null) return;
        var source = ReflectionTextureService.ResolveSource(_currentReflectionPath);
        if (!ReflectionTextureService.IsTexture(source) && !SvgReflectionRenderer.IsPattern(source)) return;
        try
        {
            var settings = await ReflectionSettingsDialog.ShowAsync(source);
            string profile = ReflectionDisplayProfile.Capture().Key;
            if (settings is not null)
            {
                await ApplyReflectionSourceAsync(source, settings, profile);
            }
        }
        catch (Exception error)
        {
            // Preserve normal unhandled-error reporting after emitting the full
            // managed exception; never silently treat a broken dialog as Cancel.
            System.Diagnostics.Debug.WriteLine($"[ReflectionConfigure] failed: {error}");
            throw;
        }
    }

    private void UpdateMaterialTileSelection()
    {
        var displayPath = AppliedThemeResourceService.ResolveSourceForDisplay(
            ThemeResourceCollection.ThemeMaterial, _currentMaterialPath);
        UpdateDefaultAwareTileSelection(_materialItems, displayPath, DefaultMaterialTilePath);
    }

    private void UpdateAtlasTileSelection()
    {
        var displayPath = AppliedThemeResourceService.ResolveSourceForDisplay(
            ThemeResourceCollection.AtlasTheme, _currentAtlasPath);
        UpdateAtlasTileSelection(_atlasItems, displayPath);
    }

    private static void UpdateDefaultAwareTileSelection(
        ObservableCollection<ReflectionImageTileModel> items,
        string? currentPath,
        string defaultTilePath)
    {
        var hasCustomPath = !string.IsNullOrWhiteSpace(currentPath);
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.IsCloudDownload)
            {
                item.IsSelected = false;
                continue;
            }
            item.IsSelected = string.Equals(item.FilePath, defaultTilePath, StringComparison.Ordinal)
                ? !hasCustomPath
                : hasCustomPath && SamePath(item.FilePath, currentPath);
        }
    }

    private static void UpdateAtlasTileSelection(ObservableCollection<AtlasImageTileModel> items, string? currentPath)
    {
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            item.IsSelected = !item.IsCloudDownload
                && !string.IsNullOrWhiteSpace(currentPath)
                && SamePath(item.FilePath, currentPath);
        }
    }

    private async void ActivePivot_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;

        var newIndex = ActivePivot.SelectedIndex;
        var previousIndex = _lastPivotIndex;
        if (previousIndex == newIndex) return;

        await PivotTabContentTransition.AnimateTabChangeAsync(
            TabContentHost,
            previousIndex,
            newIndex,
            () =>
            {
                _inactive = newIndex == 1;
                ApplyOpacityRegistryNames();
                _reflectionRow.Reload();
                _reflectionMaxRow.Reload();
            }).ConfigureAwait(true);

        _lastPivotIndex = newIndex;
        RefreshParallelBranchWarnings();
    }

    private void ApplyOpacityRegistryNames()
    {
        _inactive = ActivePivot.SelectedIndex == 1;
        _reflectionRow.RegistryValueName = _inactive
            ? "ColorizationGlassReflectionOpacityInactive"
            : "ColorizationGlassReflectionOpacity";
        _reflectionMaxRow.RegistryValueName = _inactive
            ? "ColorizationGlassReflectionOpacityInactiveMaximized"
            : "ColorizationGlassReflectionOpacityMaximized";
    }

    private void UpdateValueLabels()
    {
        _intensityValueText.Text = GlassSettingsResources.Format("Dwm_ReflectionPercentFormat", (uint)_intensitySlider.Value);
        _parallaxValueText.Text = GlassSettingsResources.Format("Dwm_ReflectionPercentFormat", (uint)_parallaxSlider.Value);
        _materialOpacityValueText.Text = GlassSettingsResources.Format("Dwm_ReflectionPercentFormat", (uint)_materialOpacitySlider.Value);
    }

    private void ReloadPolicy()
    {
        var policy = DwmRegistryStore.ReadDwordForPage(_hive, PolicyRegistryKey);
        var gateOn = DwmRegistryStore.ValueExistsForPage(_hive, PolicyRegistryKey);
        if (PolicyGateSwitch.IsOn != gateOn)
            PolicyGateSwitch.IsOn = gateOn;

        var titlebar = policy is null || policy == DwmDefaults.PriorityAuto || (policy.Value & 0x1) != 0;
        var aeroPeek = policy is null || policy == DwmDefaults.PriorityAuto || (policy.Value & 0x4) != 0;
        var aeroSnap = policy is null || policy == DwmDefaults.PriorityAuto || (policy.Value & 0x8) != 0;

        if (PolicyTitlebarCheck.IsChecked != titlebar)
            PolicyTitlebarCheck.IsChecked = titlebar;
        if (PolicyAeroPeekCheck.IsChecked != aeroPeek)
            PolicyAeroPeekCheck.IsChecked = aeroPeek;
        if (PolicyAeroSnapCheck.IsChecked != aeroSnap)
            PolicyAeroSnapCheck.IsChecked = aeroSnap;
    }

    private static Brush GetThemeBrush(string key) =>
        Application.Current.Resources[key] is Brush brush
            ? brush
            : new SolidColorBrush(Microsoft.UI.Colors.Gray);

    /// <summary>
    /// Gate выкл.: заголовок/описание/иконка — tertiary; весь блок чекбоксов приглушается единым
    /// Opacity и снимается hit-test. Единый вид «заблокировано» НЕ зависит от checked/unchecked
    /// (нативный IsEnabled-disabled рисует пустой и заполненный чекбоксы по-разному → один кажется
    /// тусклее). Метод вызывается только при init/toggle (не в layout) — мерцания при resize/scroll нет.
    /// Toggle снаружи gated-контента, всегда активен.
    /// </summary>
    private void ApplyPolicyGateVisual(bool gateOn)
    {
        PolicyTitleText.Foreground = GetThemeBrush(gateOn ? "TextFillColorPrimaryBrush" : "TextFillColorTertiaryBrush");
        PolicyDescText.Foreground = GetThemeBrush(gateOn ? "TextFillColorSecondaryBrush" : "TextFillColorTertiaryBrush");
        PolicyIcon.Foreground = GetThemeBrush(gateOn ? "TextFillColorSecondaryBrush" : "TextFillColorTertiaryBrush");

        PolicyTitlebarCheck.IsEnabled = true;
        PolicyAeroPeekCheck.IsEnabled = true;
        PolicyAeroSnapCheck.IsEnabled = true;
        PolicyCheckboxesGrid.Opacity = gateOn ? 1.0 : 0.5;
        PolicyCheckboxesGrid.IsHitTestVisible = gateOn;
        PolicyGateSwitch.IsEnabled = true;
    }

    private uint ComputePolicyMask()
    {
        uint mask = 0;
        if (PolicyTitlebarCheck.IsChecked == true) mask |= 0x1;
        if (PolicyAeroPeekCheck.IsChecked == true) mask |= 0x4;
        if (PolicyAeroSnapCheck.IsChecked == true) mask |= 0x8;
        return mask;
    }

    private void PolicyCheckbox_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || !PolicyGateSwitch.IsOn) return;
        CommitPolicyMask(ComputePolicyMask());
    }

    private void CommitPolicyMask(uint mask)
    {
        SettingsSession.Current.WriteDwmDword(
            _hive,
            PolicyRegistryKey,
            mask,
            liveDwm: true,
            dwmNotifyImmediate: true);

        PageSessionNoticeState.InvalidateDismissOnMutation();
        HomeSessionNoticeState.InvalidateDismissOnMutation();
    }

    private void AdvancedExpander_OnExpanded(object sender, RoutedEventArgs e)
    {
        if (!AdvancedExpander.IsExpanded)
            return;

        RefreshOpacityRowsHeaderLayout();
    }

    private void RefreshOpacityRowsHeaderLayout()
    {
        _reflectionRow.RefreshHeaderLayout();
        _reflectionMaxRow.RefreshHeaderLayout();
    }

    private void ApplyCollectionIntensityDefault(string intensityKey, Slider slider)
    {
        var def = DwmDefaults.DefaultWhenKeyAbsent(intensityKey);
        slider.Value = def;
        SettingsSession.Current.WriteDwmDwordLivePreview(_hive, intensityKey, def);
        SettingsSliderCommit.SyncCommittedValue(slider, slider.Value);
        UpdateValueLabels();
        SettingsSession.Current.MarkDirty();
        PageSessionNoticeState.InvalidateDismissOnMutation();
        HomeSessionNoticeState.InvalidateDismissOnMutation();
    }

    private async void ReflectionCollectionExpander_OnGateToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        if (ReflectionCollectionExpander.IsGateOn)
        {
            _intensitySlider.IsEnabled = true;
            ApplyCollectionIntensityDefault(ReflectionIntensityKey, _intensitySlider);
            await SyncCollectionOnGateEnabledAsync(ThemeResourceCollection.GlassReflection).ConfigureAwait(true);
            if (IsLoaded) Reload();
            return;
        }

        SettingsSession.Current.DeleteDwmValue(_hive, ReflectionRegistryKey, liveDwm: true);
        SettingsSession.Current.DeleteDwmValue(_hive, ReflectionIntensityKey, liveDwm: true);
        AppliedThemeResourceService.CleanupWorkingFilesOnToggleOff(ThemeResourceCollection.GlassReflection, _hive);
        Reload();
    }

    private async void MaterialCollectionExpander_OnGateToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        if (MaterialCollectionExpander.IsGateOn)
        {
            _materialOpacitySlider.IsEnabled = true;
            ApplyCollectionIntensityDefault(MaterialOpacityKey, _materialOpacitySlider);
            await SyncCollectionOnGateEnabledAsync(ThemeResourceCollection.ThemeMaterial).ConfigureAwait(true);
            if (IsLoaded) Reload();
            return;
        }

        SettingsSession.Current.DeleteDwmValue(_hive, MaterialRegistryKey, liveDwm: true);
        SettingsSession.Current.DeleteDwmValue(_hive, MaterialOpacityKey, liveDwm: true);
        AppliedThemeResourceService.CleanupWorkingFilesOnToggleOff(ThemeResourceCollection.ThemeMaterial, _hive);
        Reload();
    }

    private void ParallaxRow_OnGateToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        _parallaxSlider.IsEnabled = ParallaxRow.IsGateOn;
        if (ParallaxRow.IsGateOn)
        {
            SettingsSession.Current.WriteDwmDwordLivePreview(_hive, ParallaxKey, (uint)_parallaxSlider.Value);
            SettingsSession.Current.MarkDirty();
            PageSessionNoticeState.InvalidateDismissOnMutation();
            HomeSessionNoticeState.InvalidateDismissOnMutation();
            return;
        }

        SettingsSession.Current.DeleteDwmValue(_hive, ParallaxKey, liveDwm: true);
        ReloadParallaxRow();
        PageSessionNoticeState.InvalidateDismissOnMutation();
        HomeSessionNoticeState.InvalidateDismissOnMutation();
    }

    private void PolicyGateSwitch_OnToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        ApplyPolicyGateVisual(PolicyGateSwitch.IsOn);

        if (_appliedLayoutState is { } layoutState)
        {
            _policyCardHeightLocked = null;
            ApplyPolicyCardHeight(layoutState);
        }

        if (!PolicyGateSwitch.IsOn)
        {
            SettingsSession.Current.DeleteDwmValue(_hive, PolicyRegistryKey, liveDwm: true);
            _loading = true;
            ReloadPolicy();
            _loading = false;
            PageSessionNoticeState.InvalidateDismissOnMutation();
            HomeSessionNoticeState.InvalidateDismissOnMutation();
            return;
        }

        CommitPolicyMask(ComputePolicyMask());
    }

    private async void AtlasCollectionExpander_OnGateToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        if (AtlasCollectionExpander.IsGateOn)
        {
            AtlasCollectionExpander.IsExpansionEnabled = true;
            await SyncCollectionOnGateEnabledAsync(ThemeResourceCollection.AtlasTheme).ConfigureAwait(true);
            return;
        }

        AtlasCollectionExpander.IsExpansionEnabled = false;
        SettingsSession.Current.DeleteDwmValue(_hive, AtlasRegistryKey, liveDwm: true);
        if (DwmRegistryStore.ValueExists(_hive, LegacyAtlasRegistryKey))
            SettingsSession.Current.DeleteDwmValue(_hive, LegacyAtlasRegistryKey, liveDwm: false);
        AppliedThemeResourceService.CleanupWorkingFilesOnToggleOff(ThemeResourceCollection.AtlasTheme, _hive);
        Reload();
    }

    private async void ReflectionScopeCombo_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingScopeCombos) return;
        _reflectionShowAll = ReflectionScopeCombo.SelectedIndex == 1;
        ReloadSingleCollectionUi(ThemeResourceCollection.GlassReflection);
        if (_reflectionShowAll)
            await EnsureCatalogForScopeAllAsync(ThemeResourceCollection.GlassReflection).ConfigureAwait(true);
    }

    private async void MaterialScopeCombo_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingScopeCombos) return;
        _materialShowAll = MaterialScopeCombo.SelectedIndex == 1;
        ReloadSingleCollectionUi(ThemeResourceCollection.ThemeMaterial);
        if (_materialShowAll)
            await EnsureCatalogForScopeAllAsync(ThemeResourceCollection.ThemeMaterial).ConfigureAwait(true);
    }

    private async void AtlasScopeCombo_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingScopeCombos) return;
        _atlasShowAll = AtlasScopeCombo.SelectedIndex == 1;
        ReloadSingleCollectionUi(ThemeResourceCollection.AtlasTheme);
        if (_atlasShowAll)
            await EnsureCatalogForScopeAllAsync(ThemeResourceCollection.AtlasTheme).ConfigureAwait(true);
    }

    private async Task EnsureCatalogForScopeAllAsync(ThemeResourceCollection collection)
    {
        if (!ThemeResourcePolicy.IsOpenGlassAvailable())
            return;
        if (OnlineResourceCatalogService.TryReadCachedCatalog() is not null)
            return;
        if (!NetworkConnectivityService.IsInternetAvailable())
            return;

        var cts = new CancellationTokenSource();
        _pageDownloadCtsList.Add(cts);
        try
        {
            var catalog = await OnlineResourceCatalogService.RefreshCatalogAsync(cts.Token).ConfigureAwait(true);
            if (catalog is not null && IsLoaded)
                ReloadSingleCollectionUi(collection);
        }
        catch (OperationCanceledException)
        {
            // Page unloaded.
        }
        finally
        {
            if (_pageDownloadCtsList.Remove(cts))
                cts.Dispose();
        }
    }

    private async Task SyncCollectionOnGateEnabledAsync(ThemeResourceCollection collection)
    {
        if (!ThemeResourcePolicy.IsOpenGlassAvailable())
            return;

        if (!NetworkConnectivityService.IsInternetAvailable())
        {
            if (IsLoaded)
                ReloadSingleCollectionUi(collection);
            return;
        }

        await WindowBusyOverlayService.RunWithTimeoutAsync(
            ct => OnlineResourceCatalogService.SyncCollectionsAsync([collection], clearIgnore: false, progress: null, ct),
            timeout: OnlineResourceCatalogService.BatchMaxDuration,
            showProgress: true).ConfigureAwait(true);

        if (IsLoaded)
            ReloadSingleCollectionUi(collection);
    }

    private async Task StartSingleTileDownloadAsync(ThemeResourceCollection collection, OnlineResourceItem cloudItem)
    {
        if (!ThemeResourcePolicy.IsOpenGlassAvailable())
            return;

        var key = NormalizePath(cloudItem.LocalPrimaryPath) ?? cloudItem.LocalPrimaryPath;
        if (_activeTileDownloads.ContainsKey(key))
            return;

        _activeTileDownloads[key] = new ActiveTileDownload();
        UpdateLiveTileDownloadState(collection, key, 0.0, isIndeterminate: true);

        var cts = new CancellationTokenSource();
        _pageDownloadCtsList.Add(cts);

        var progress = new Progress<double>(pct =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!IsLoaded) return;
                if (_activeTileDownloads.TryGetValue(key, out var active))
                {
                    active.IsIndeterminate = false;
                    active.Progress = pct;
                }
                UpdateLiveTileDownloadState(collection, key, pct, isIndeterminate: false);
            });
        });

        var downloaded = false;
        try
        {
            downloaded = await OnlineResourceCatalogService.DownloadSingleItemAsync(cloudItem, progress, cts.Token)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            downloaded = false;
        }
        finally
        {
            if (_pageDownloadCtsList.Remove(cts))
                cts.Dispose();
            _activeTileDownloads.Remove(key);
            if (IsLoaded)
                FinishLiveTileDownload(collection, cloudItem, key, downloaded);
        }
    }

    /// <summary>
    /// Запускает одновременное скачивание в отдельных потоках всех незакачанных ресурсов
    /// в текущем видимом списке коллекции (для отражений — только в открытом подразделе).
    /// </summary>
    private async Task StartBatchDownloadCurrentListAsync(ThemeResourceCollection collection)
    {
        if (!ThemeResourcePolicy.IsOpenGlassAvailable())
            return;

        var pending = CollectPendingCloudItemsInCurrentList(collection);
        if (pending.Count == 0)
            return;

        foreach (var item in pending)
        {
            var key = NormalizePath(item.LocalPrimaryPath) ?? item.LocalPrimaryPath;
            _activeTileDownloads[key] = new ActiveTileDownload();
            UpdateLiveTileDownloadState(collection, key, 0.0, isIndeterminate: true);
        }

        var cts = new CancellationTokenSource();
        _pageDownloadCtsList.Add(cts);
        try
        {
            await OnlineResourceCatalogService.DownloadItemsConcurrentlyAsync(
                pending,
                onItemProgress: (item, pct) =>
                {
                    var key = NormalizePath(item.LocalPrimaryPath) ?? item.LocalPrimaryPath;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!IsLoaded) return;
                        if (_activeTileDownloads.TryGetValue(key, out var active))
                        {
                            active.IsIndeterminate = false;
                            active.Progress = pct;
                        }
                        UpdateLiveTileDownloadState(collection, key, pct, isIndeterminate: false);
                    });
                },
                onItemCompleted: (item, ok) =>
                {
                    var key = NormalizePath(item.LocalPrimaryPath) ?? item.LocalPrimaryPath;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        _activeTileDownloads.Remove(key);
                        if (!IsLoaded) return;
                        FinishLiveTileDownload(collection, item, key, ok);
                    });
                },
                ct: cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Handled per-item in onItemCompleted.
        }
        finally
        {
            if (_pageDownloadCtsList.Remove(cts))
                cts.Dispose();
        }
    }

    private List<OnlineResourceItem> CollectPendingCloudItemsInCurrentList(ThemeResourceCollection collection)
    {
        var items = new List<OnlineResourceItem>();
        switch (collection)
        {
            case ThemeResourceCollection.GlassReflection:
                foreach (var model in _reflectionItems)
                {
                    if (model.CloudItem is { } cloud && !model.IsDownloading)
                    {
                        var key = NormalizePath(cloud.LocalPrimaryPath) ?? cloud.LocalPrimaryPath;
                        if (!_activeTileDownloads.ContainsKey(key))
                            items.Add(cloud);
                    }
                }
                break;
            case ThemeResourceCollection.ThemeMaterial:
                foreach (var model in _materialItems)
                {
                    if (model.CloudItem is { } cloud && !model.IsDownloading)
                    {
                        var key = NormalizePath(cloud.LocalPrimaryPath) ?? cloud.LocalPrimaryPath;
                        if (!_activeTileDownloads.ContainsKey(key))
                            items.Add(cloud);
                    }
                }
                break;
            case ThemeResourceCollection.AtlasTheme:
                foreach (var model in _atlasItems)
                {
                    if (model.CloudItem is { } cloud && !model.IsDownloading)
                    {
                        var key = NormalizePath(cloud.LocalPrimaryPath) ?? cloud.LocalPrimaryPath;
                        if (!_activeTileDownloads.ContainsKey(key))
                            items.Add(cloud);
                    }
                }
                break;
        }

        return items;
    }

    private void UpdateLiveTileDownloadState(
        ThemeResourceCollection collection,
        string normalizedKey,
        double progress,
        bool isIndeterminate)
    {
        switch (collection)
        {
            case ThemeResourceCollection.GlassReflection:
                FindReflectionModel(_reflectionItems, normalizedKey)?.SetDownloading(progress, isIndeterminate);
                break;
            case ThemeResourceCollection.ThemeMaterial:
                FindReflectionModel(_materialItems, normalizedKey)?.SetDownloading(progress, isIndeterminate);
                break;
            case ThemeResourceCollection.AtlasTheme:
                FindAtlasModel(normalizedKey)?.SetDownloading(progress, isIndeterminate);
                break;
        }
    }

    private void FinishLiveTileDownload(
        ThemeResourceCollection collection,
        OnlineResourceItem cloudItem,
        string normalizedKey,
        bool downloaded)
    {
        if (downloaded)
            ReflectionImageCache.Invalidate(cloudItem.LocalPrimaryPath);

        switch (collection)
        {
            case ThemeResourceCollection.GlassReflection:
            {
                var model = FindReflectionModel(_reflectionItems, normalizedKey);
                if (model is null) break;
                if (downloaded)
                {
                    model.MarkDownloaded();
                    UpdateReflectionTileSelection();
                }
                else
                {
                    model.ClearDownloading();
                }
                break;
            }
            case ThemeResourceCollection.ThemeMaterial:
            {
                var model = FindReflectionModel(_materialItems, normalizedKey);
                if (model is null) break;
                if (downloaded)
                {
                    model.MarkDownloaded();
                    UpdateMaterialTileSelection();
                }
                else
                {
                    model.ClearDownloading();
                }
                break;
            }
            case ThemeResourceCollection.AtlasTheme:
            {
                var model = FindAtlasModel(normalizedKey);
                if (model is null) break;
                if (downloaded)
                {
                    model.MarkDownloaded();
                    UpdateAtlasTileSelection();
                    _ = GenerateAtlasPreviewsAsync([new ThemeImageItem
                    {
                        Title = model.Title,
                        FilePath = model.FilePath
                    }]);
                }
                else
                {
                    model.ClearDownloading();
                }
                break;
            }
        }
    }

    private static ReflectionImageTileModel? FindReflectionModel(
        ObservableCollection<ReflectionImageTileModel> list,
        string normalizedKey)
    {
        foreach (var model in list)
        {
            if (SamePath(model.FilePath, normalizedKey))
                return model;
        }
        return null;
    }

    private AtlasImageTileModel? FindAtlasModel(string normalizedKey)
    {
        foreach (var model in _atlasItems)
        {
            if (SamePath(model.FilePath, normalizedKey))
                return model;
        }
        return null;
    }

    private void ReloadSingleCollectionUi(ThemeResourceCollection collection)
    {
        switch (collection)
        {
            case ThemeResourceCollection.GlassReflection:
                LoadReflectionImages();
                UpdateReflectionTileSelection();
                break;
            case ThemeResourceCollection.ThemeMaterial:
                LoadMaterialImages();
                UpdateMaterialTileSelection();
                break;
            case ThemeResourceCollection.AtlasTheme:
                LoadAtlasImages();
                UpdateAtlasTileSelection();
                break;
        }
    }

    private async void AtlasItems_OnItemInvoked(ItemsView sender, ItemsViewItemInvokedEventArgs e)
    {
        if (e.InvokedItem is not AtlasImageTileModel model) return;
        if (model.IsDownloading) return;
        if (model.CloudItem is { } cloudItem)
        {
            await StartSingleTileDownloadAsync(ThemeResourceCollection.AtlasTheme, cloudItem).ConfigureAwait(true);
            return;
        }
        TrySelectCustomImage(AtlasRegistryKey, model.FilePath);
    }

    private async void ReflectionItems_OnItemInvoked(ItemsView sender, ItemsViewItemInvokedEventArgs e)
    {
        if (e.InvokedItem is not ReflectionImageTileModel model) return;
        if (model.IsDownloading) return;
        if (model.CloudItem is { } cloudItem)
        {
            await StartSingleTileDownloadAsync(ThemeResourceCollection.GlassReflection, cloudItem).ConfigureAwait(true);
            return;
        }
        await ApplyReflectionSourceAsync(model.FilePath);
    }

    private async Task ApplyReflectionSourceAsync(string source, ReflectionRenderSettings? settings = null,
        string? expectedProfile = null, Func<bool>? canApply = null, string? baselineAtSignal = null)
    {
        if (canApply is null)
        {
            ++_displayReflectionRevision;
            _pendingDisplayReflectionSource = null;
            _lastAppliedReflectionRecipe = null;
        }

        // PNG-текстура и особенно SVG рендерятся секундами на большом профиле. Пока идёт
        // подготовка, показываем «бублик» и запираем галерею: иначе пользователь успевает
        // накликать несколько применений, и они выстраиваются в очередь друг за другом.
        var showProgress = IsLoaded;
        if (showProgress)
        {
            Interlocked.Increment(ref _reflectionApplyDepth);
            WindowBusyOverlayService.Push(showProgress: true);
            ReflectionItems.IsEnabled = false;
            MaterialItems.IsEnabled = false;
            _reflectionConfigureButton.IsEnabled = false;
        }

        Exception? preparationError = null;
        try
        {
            await PageShell.Operations.RunSequenceAsync(async seq =>
            {
                await seq.RegistryMutationAsync(async () =>
                {
                    // Generate successfully before changing the applied registry path.
                    if (canApply is not null && !canApply()) return;
                    string path;
                    try
                    {
                        path = await ReflectionTextureService.PrepareAsync(source, settings, expectedProfile);
                        TrySelectCustomImage(ReflectionRegistryKey, path, refreshNotice: false, canApply: canApply);
                        // Only the display-change rebind passes canApply; manual tile or
                        // Configure Apply selections stay unsaved as before.
                        if (canApply is not null
                            && SamePath(DwmRegistryStore.ReadString(_hive, ReflectionRegistryKey), path))
                            SettingsSession.Current.AcceptAutomaticReflectionBaseline(baselineAtSignal, path);
                    }
                    catch (Exception error)
                    {
                        System.Diagnostics.Trace.TraceError("Reflection generation failed: {0}", error);
                        preparationError = error;
                        return;
                    }
                });
                await seq.NoticeSyncAsync(() => PageShell.RefreshSessionNoticeProgrammatic());
            });
        }
        finally
        {
            if (showProgress) EndReflectionApplyProgress();
        }

        if (preparationError is not null)
            await ShowReflectionPrepareFailedAsync(preparationError);
    }

    /// <summary>
    /// Счётчик вложенности: прогресс снимается только после последнего применения,
    /// а галерея снова становится доступной один раз.
    /// </summary>
    private void EndReflectionApplyProgress()
    {
        if (Interlocked.Decrement(ref _reflectionApplyDepth) > 0)
            return;
        WindowBusyOverlayService.Pop();
        if (!IsLoaded) return;
        ReflectionItems.IsEnabled = true;
        MaterialItems.IsEnabled = true;
        UpdateReflectionTileSelection();
    }

    private async Task ShowReflectionPrepareFailedAsync(Exception error) =>
        await HostedConfirmationDialogService.ConfirmAsync(new HostedConfirmationSpec
        {
            Title = GlassSettingsResources.Get("Dialog_ReflectionPrepareFailedTitle"),
            Body = HostedConfirmationDialogService.CreateBody(
                GlassSettingsResources.Format("Dialog_ReflectionPrepareFailedBody",
                    GlassSettings.Core.Platform.PlatformPaths.ReflectionAppliedDirectory,
                    error.Message)),
            Footer = HostedConfirmationDialogService.CreateFooter(
                GlassSettingsResources.Get("Dialog_Understood"))
        });

    private async void MaterialItems_OnItemInvoked(ItemsView sender, ItemsViewItemInvokedEventArgs e)
    {
        if (e.InvokedItem is not ReflectionImageTileModel model) return;
        if (model.IsDownloading) return;
        if (model.CloudItem is { } cloudItem)
        {
            await StartSingleTileDownloadAsync(ThemeResourceCollection.ThemeMaterial, cloudItem).ConfigureAwait(true);
            return;
        }
        TrySelectCustomImage(MaterialRegistryKey, model.FilePath);
    }

    private async Task TryDeleteReflectionImageAsync(ReflectionImageTileModel model) =>
        await TryDeleteThemeImageAsync(
            model.Title,
            model.FilePath,
            _currentReflectionPath is { } path ? ReflectionTextureService.ResolveSource(path) : null,
            ThemeImageCatalog.TryDeleteReflectionImage,
            LoadReflectionImages,
            skipDelete: model.IsCloudDownload
                || string.Equals(model.FilePath, DefaultReflectionTilePath, StringComparison.Ordinal)).ConfigureAwait(true);

    private async Task TryDeleteMaterialImageAsync(ReflectionImageTileModel model) =>
        await TryDeleteThemeImageAsync(
            model.Title,
            model.FilePath,
            AppliedThemeResourceService.ResolveSourceForDisplay(ThemeResourceCollection.ThemeMaterial, _currentMaterialPath),
            ThemeImageCatalog.TryDeleteMaterialImage,
            LoadMaterialImages,
            skipDelete: model.IsCloudDownload
                || string.Equals(model.FilePath, DefaultMaterialTilePath, StringComparison.Ordinal)).ConfigureAwait(true);

    private async Task TryDeleteAtlasImageAsync(AtlasImageTileModel model) =>
        await TryDeleteThemeImageAsync(
            model.Title,
            model.FilePath,
            AppliedThemeResourceService.ResolveSourceForDisplay(ThemeResourceCollection.AtlasTheme, _currentAtlasPath),
            ThemeImageCatalog.TryDeleteAtlasImage,
            LoadAtlasImages,
            skipDelete: model.IsCloudDownload).ConfigureAwait(true);

    private static async Task TryDeleteThemeImageAsync(
        string title,
        string filePath,
        string? currentSelectedPath,
        Func<string, bool> deleteFile,
        Action reloadCollection,
        bool skipDelete = false)
    {
        if (skipDelete)
            return;

        if (SamePath(NormalizePath(currentSelectedPath), filePath))
        {
            await ThemeImageDeleteDialogService.ShowInUseAsync(title).ConfigureAwait(true);
            return;
        }

        if (!await ThemeImageDeleteDialogService.ConfirmDeleteAsync(title).ConfigureAwait(true))
            return;

        if (!deleteFile(filePath))
        {
            // Без сообщения отказ выглядел как «ничего не произошло»: пользователь
            // нажимал «Удалить» и не понимал, почему плитка на месте.
            System.Diagnostics.Trace.TraceWarning("Theme image delete refused: {0}", filePath);
            await ThemeImageDeleteDialogService.ShowDeleteFailedAsync(title).ConfigureAwait(true);
            reloadCollection();
            return;
        }

        // Drop the decoded copy first: a cached entry would keep the old tile alive
        // even though the file no longer exists.
        ReflectionImageCache.Invalidate(filePath);
        reloadCollection();
    }

    private void TrySelectCustomImage(string registryKey, string filePath, bool refreshNotice = true, Func<bool>? canApply = null)
    {
        if (registryKey != ReflectionRegistryKey)
        {
            SelectCustomImageCore(registryKey, filePath, refreshNotice);
            return;
        }
        using var publication = new Mutex(false, ReflectionDisplayProfile.PublicationMutex);
        bool held;
        try { held = publication.WaitOne(TimeSpan.FromSeconds(10)); }
        catch (AbandonedMutexException) { held = true; }
        if (!held) throw new IOException("Reflection profile is busy.");
        try
        {
            if (canApply is not null && !canApply()) return;
            if (ReflectionProfilePolicy.IsCurrentUserCanvas(filePath)
                && !SamePath(ReflectionRenderState.Read()?.Output, filePath))
                throw new IOException("Display profile changed before Apply; reopen reflection settings.");
            SelectCustomImageCore(registryKey, filePath, refreshNotice);
        }
        finally { publication.ReleaseMutex(); }
    }

    private void SelectCustomImageCore(string registryKey, string filePath, bool refreshNotice)
    {
        if (IsDefaultSelection(registryKey, filePath))
        {
            if (registryKey == ReflectionRegistryKey) ReflectionRenderState.ReleaseManagement();
            SettingsSession.Current.DeleteDwmValue(_hive, registryKey, liveDwm: true);
            PageSessionNoticeState.InvalidateDismissOnMutation();
            HomeSessionNoticeState.InvalidateDismissOnMutation();
            Reload();
            if (refreshNotice) PageShell.RefreshSessionNoticeProgrammatic();
            return;
        }

        // Публикуем файл из пользовательского кэша в %PROGRAMDATA%\OpenGlass\Presets\Resources\<SID>\,
        // чтобы dwm.exe (Window Manager\DWM-1) имел право на чтение.
        var appliedPath = PublishResourcePathForDwm(registryKey, filePath);

        SettingsSession.Current.WriteDwmString(_hive, registryKey, appliedPath, liveDwm: true);
        if (!SamePath(NormalizePath(DwmRegistryStore.ReadString(_hive, registryKey)), appliedPath))
            return;

        if (string.Equals(registryKey, AtlasRegistryKey, StringComparison.Ordinal)
            && DwmRegistryStore.ValueExists(_hive, LegacyAtlasRegistryKey))
        {
            SettingsSession.Current.DeleteDwmValue(_hive, LegacyAtlasRegistryKey, liveDwm: false);
        }

        if (registryKey == ReflectionRegistryKey)
        {
            if (_hive == DwmRegistryHive.Hkcu && ReflectionRenderState.Read()?.Output is { } managed && SamePath(managed, appliedPath))
                ReflectionRenderState.MarkManaged(appliedPath);
            else ReflectionRenderState.ReleaseManagement();
        }
        PageSessionNoticeState.InvalidateDismissOnMutation();
        HomeSessionNoticeState.InvalidateDismissOnMutation();
        Reload();
        if (refreshNotice) PageShell.RefreshSessionNoticeProgrammatic();
    }

    private string PublishResourcePathForDwm(string registryKey, string filePath)
    {
        try
        {
            if (string.Equals(registryKey, MaterialRegistryKey, StringComparison.Ordinal))
                return AppliedThemeResourceService.PublishForDwm(ThemeResourceCollection.ThemeMaterial, filePath, _hive);

            if (string.Equals(registryKey, AtlasRegistryKey, StringComparison.Ordinal))
                return AppliedThemeResourceService.PublishForDwm(ThemeResourceCollection.AtlasTheme, filePath, _hive);

            if (string.Equals(registryKey, ReflectionRegistryKey, StringComparison.Ordinal)
                && !ReflectionProfilePolicy.IsCurrentUserCanvas(filePath))
            {
                return AppliedThemeResourceService.PublishForDwm(ThemeResourceCollection.GlassReflection, filePath, _hive);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("PublishResourcePathForDwm failed for {0}: {1}", filePath, ex.Message);
        }

        return filePath;
    }

    private static bool IsDefaultSelection(string registryKey, string filePath)
    {
        if (string.Equals(registryKey, ReflectionRegistryKey, StringComparison.Ordinal))
            return string.Equals(filePath, DefaultReflectionTilePath, StringComparison.Ordinal);

        if (string.Equals(registryKey, MaterialRegistryKey, StringComparison.Ordinal))
            return string.Equals(filePath, DefaultMaterialTilePath, StringComparison.Ordinal);

        return false;
    }

    private void ReflectionItemsHost_OnSizeChanged(object sender, SizeChangedEventArgs e) => UpdateReflectionTilesLayout();

    private void MaterialItemsHost_OnSizeChanged(object sender, SizeChangedEventArgs e) => UpdateMaterialTilesLayout();

    private void AtlasItemsHost_OnSizeChanged(object sender, SizeChangedEventArgs e) => UpdateAtlasTilesLayout();

    private void UpdateHeroLayout()
    {
        var width = HeroLayoutHost.ActualWidth;
        if (width <= 0) return;

        var minHeroBeside = HeroPreviewLayoutMetrics.FootprintWidth + HeroColumnGap + PolicyCardBesidePreviewMinWidth;

        bool sideBySide;
        if (_heroSideBySide)
        {
            // side-by-side → stacked: переход при width < minHeroBeside
            if (width < minHeroBeside)
            {
                sideBySide = false;
            }
            else
            {
                sideBySide = true;
            }
        }
        else
        {
            // stacked → side-by-side: возврат при width >= minHeroBeside (симметрично переносу)
            sideBySide = width >= minHeroBeside;
        }

        if (sideBySide != _heroSideBySide)
        {
            _heroSideBySide = sideBySide;
            _appliedLayoutState = null;
            _policyCardHeightLocked = null;

            if (sideBySide)
            {
                PreviewColumn.Width = GridLength.Auto;
                PolicyColumn.Width = new GridLength(2, GridUnitType.Star);

                Grid.SetColumn(PreviewCard, 0);
                Grid.SetRow(PreviewCard, 0);
                Grid.SetColumnSpan(PreviewCard, 1);

                Grid.SetColumn(PolicyCard, 1);
                Grid.SetRow(PolicyCard, 0);
                Grid.SetColumnSpan(PolicyCard, 1);
            }
            else
            {
                PreviewColumn.Width = GridLength.Auto;
                PolicyColumn.Width = new GridLength(1, GridUnitType.Star);

                Grid.SetColumn(PreviewCard, 0);
                Grid.SetRow(PreviewCard, 0);
                Grid.SetColumnSpan(PreviewCard, 2);

                Grid.SetColumn(PolicyCard, 0);
                Grid.SetRow(PolicyCard, 1);
                Grid.SetColumnSpan(PolicyCard, 2);
            }
        }

        UpdatePolicyLayout();
    }

    private enum PolicyLayoutMode
    {
        Inline,
        Stacked
    }

    private void UpdatePolicyLayout()
    {
        if (_policyLayoutUpdating)
            return;

        var cardWidth = PolicyCard.ActualWidth;
        if (cardWidth <= 0)
            return;

        _policyLayoutUpdating = true;
        try
        {
            var mode = ResolvePolicyLayoutMode(cardWidth);
            var next = new PolicyChromeLayoutState(_heroSideBySide, mode);

            if (_appliedLayoutState is { } applied && applied.Equals(next))
                return;

            if (_appliedLayoutState is not { } previous || previous.Mode != next.Mode)
            {
                ApplyPolicyCheckboxLayout(next.Mode);
                ApplyPolicyContentPlacement(next.Mode);
                _policyLayoutMode = next.Mode;
            }

            ApplyPolicyCardHeight(next);
            _appliedLayoutState = next;
        }
        finally
        {
            _policyLayoutUpdating = false;
        }
    }

    private PolicyLayoutMode ResolvePolicyLayoutMode(double cardWidth)
    {
        if (_policyLayoutMode == PolicyLayoutMode.Stacked)
        {
            return cardWidth >= PolicyCardStackedThreshold + PolicyLayoutHysteresis
                ? PolicyLayoutMode.Inline
                : PolicyLayoutMode.Stacked;
        }

        return cardWidth < PolicyCardStackedThreshold
            ? PolicyLayoutMode.Stacked
            : PolicyLayoutMode.Inline;
    }

    private void ApplyPolicyContentPlacement(PolicyLayoutMode mode)
    {
        if (mode == PolicyLayoutMode.Inline)
        {
            PolicyContentMainRow.Height = new GridLength(1, GridUnitType.Star);
            PolicyContentStackRow.Height = new GridLength(0);

            Grid.SetRow(PolicyTextHost, 0);
            Grid.SetColumn(PolicyTextHost, 0);
            Grid.SetColumnSpan(PolicyTextHost, 1);

            Grid.SetRow(PolicyChecksHost, 0);
            Grid.SetColumn(PolicyChecksHost, 1);
            Grid.SetColumnSpan(PolicyChecksHost, 1);

            PolicyTextColumn.Width = new GridLength(1, GridUnitType.Star);
            PolicyChecksColumn.Width = new GridLength(1, GridUnitType.Star);

            return;
        }

        PolicyContentMainRow.Height = GridLength.Auto;
        PolicyContentStackRow.Height = GridLength.Auto;

        Grid.SetRow(PolicyTextHost, 0);
        Grid.SetColumn(PolicyTextHost, 0);
        Grid.SetColumnSpan(PolicyTextHost, 2);

        Grid.SetRow(PolicyChecksHost, 1);
        Grid.SetColumn(PolicyChecksHost, 0);
        Grid.SetColumnSpan(PolicyChecksHost, 2);

        PolicyTextColumn.Width = new GridLength(1, GridUnitType.Star);
        PolicyChecksColumn.Width = new GridLength(0);
    }

    private void ApplyPolicyCheckboxLayout(PolicyLayoutMode mode)
    {
        if (mode == PolicyLayoutMode.Inline)
        {
            PolicyCheckCol0.Width = new GridLength(1, GridUnitType.Star);
            PolicyCheckCol1.Width = new GridLength(1, GridUnitType.Star);
            PolicyCheckCol2.Width = new GridLength(0);
            PolicyCheckboxesSecondRow.Height = GridLength.Auto;

            Grid.SetRow(PolicyTitlebarCheck, 0);
            Grid.SetColumn(PolicyTitlebarCheck, 0);
            Grid.SetRow(PolicyAeroPeekCheck, 0);
            Grid.SetColumn(PolicyAeroPeekCheck, 1);
            Grid.SetRow(PolicyAeroSnapCheck, 1);
            Grid.SetColumn(PolicyAeroSnapCheck, 0);
            Grid.SetColumnSpan(PolicyAeroSnapCheck, 2);
            return;
        }

        PolicyCheckCol0.Width = new GridLength(1, GridUnitType.Star);
        PolicyCheckCol1.Width = new GridLength(1, GridUnitType.Star);
        PolicyCheckCol2.Width = new GridLength(1, GridUnitType.Star);
        PolicyCheckboxesSecondRow.Height = new GridLength(0);

        Grid.SetRow(PolicyTitlebarCheck, 0);
        Grid.SetColumn(PolicyTitlebarCheck, 0);
        Grid.SetRow(PolicyAeroPeekCheck, 0);
        Grid.SetColumn(PolicyAeroPeekCheck, 1);
        Grid.SetRow(PolicyAeroSnapCheck, 0);
        Grid.SetColumn(PolicyAeroSnapCheck, 2);
        Grid.SetColumnSpan(PolicyAeroSnapCheck, 1);
    }

    private void ApplyPolicyCardHeight(PolicyChromeLayoutState state)
    {
        var lockHeight = state.HeroSideBySide
            && PolicyGateSwitch.IsOn
            && state.Mode == PolicyLayoutMode.Inline;

        if (_policyCardHeightLocked == lockHeight)
            return;

        _policyCardHeightLocked = lockHeight;
        var heroHeight = HeroPreviewLayoutMetrics.OuterHeight;
        PolicyCard.MinHeight = heroHeight;

        if (!lockHeight)
        {
            PolicyCard.ClearValue(FrameworkElement.MaxHeightProperty);
            return;
        }

        PolicyCard.MaxHeight = heroHeight;
    }

    private void UpdateReflectionTilesLayout() =>
        UpdateTilesLayout(_reflectionItems.Count, ReflectionItemsHost, ReflectionItems);

    private void UpdateMaterialTilesLayout() =>
        UpdateTilesLayout(_materialItems.Count, MaterialItemsHost, MaterialItems);

    private void UpdateAtlasTilesLayout() =>
        UpdateTilesLayout(_atlasItems.Count, AtlasItemsHost, AtlasItems, AtlasGridTileWidth, MaxAtlasTileColumns);

    private static void UpdateTilesLayout(
        int itemCount,
        Grid host,
        ItemsView itemsView,
        double tileWidth = GridTileWidth,
        int maxTileColumns = MaxTileColumns)
    {
        if (itemCount == 0) return;

        var hostWidth = host.ActualWidth;
        if (hostWidth <= 0) return;

        var tileUnit = tileWidth + GridTileGap;
        var maxColumns = Math.Clamp((int)((hostWidth + GridTileGap) / tileUnit), 1, maxTileColumns);
        // Ширина ряда по числу «условных» слотов (maxColumns), чтобы коллекции с 1–4 плитками
        // выравнивались по левому краю с полными рядами (отражение ↔ материал).
        var gridWidth = maxColumns * tileWidth + Math.Max(0, maxColumns - 1) * GridTileGap;

        if (itemsView.Layout is UniformGridLayout layout)
            layout.MaximumRowsOrColumns = maxColumns;

        itemsView.Width = gridWidth;
        itemsView.HorizontalAlignment = HorizontalAlignment.Center;
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    private static bool SamePath(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) &&
        !string.IsNullOrWhiteSpace(right) &&
        string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.OrdinalIgnoreCase);

    private void ApplySectionParallelWarning(Action<bool, string?, string?> setWarning, IEnumerable<string> keys) =>
        DwmParallelBranchUi.ApplySectionWarning(_hive, keys, setWarning);

    private async Task RefreshHkcuConflictNoticeAsync()
    {
        var stack = PageShell.PageNoticeStack;
        var strip = stack.ActionNotice;
        var showConflict = _hive == DwmRegistryHive.Hkcu
                           && DwmRegistryStore.HasAnyPresent(
                               DwmRegistryHive.Hklm,
                               DwmSnapshotCatalog.GetKeys(DwmSnapshotPartition.Theme));
        if (showConflict)
        {
            strip.AllowDismiss = false;
            var host = SettingsNoticeCoordinator.CreateShellHost(stack, PageShell.PageScrollViewer);
            await SettingsNoticeCoordinator.PresentAsync(host, new SettingsNoticeCoordinator.NoticePresentRequest
            {
                Strip = strip,
                Severity = SettingsNoticeSeverity.Error,
                Message = GlassSettingsResources.Get("Dwm_HkcuConflictNotice"),
                MirrorSuppressKey = "dwm.hkcu-conflict.theme",
                ShowSave = false,
                ShowAction = false,
                Animate = !strip.IsVisuallyOpen
            }).ConfigureAwait(true);
            return;
        }

        strip.AllowDismiss = true;
        await stack.CloseActionNoticeAsync().ConfigureAwait(true);
    }

    public SettingsCommitScope GetCommitScope() =>
        SettingsCommitScope.ForDwmHiveArea(CustomizationAreaId.DwmTheme, _hive);

    public void ReloadFromExternalRegistrySync() => Reload();
}

public sealed class ReflectionImageTileModel : INotifyPropertyChanged, IThemeImageTileModel
{
    private bool _isSelected;
    private ImageSource? _image;
    private OnlineResourceItem? _cloudItem;
    private bool _isDownloading;
    private double _downloadProgress;
    private bool _isDownloadIndeterminate;

    public ReflectionImageTileModel(ThemeImageItem item)
    {
        Title = item.Title;
        FilePath = item.FilePath;
        ImageStyle = item.ImageStyle;
        _cloudItem = item.OnlineCatalogItem;
        _image = item.Image;
    }

    /// <summary>Откуда плитка берёт изображение: каталог, системное отражение, материал.</summary>
    public ThemeImageStyle ImageStyle { get; }

    public OnlineResourceItem? CloudItem => _cloudItem;
    public bool IsCloudDownload => _cloudItem is not null;
    public bool IsDownloading => _isDownloading;
    public double DownloadProgress => _downloadProgress;
    public bool IsDownloadIndeterminate => _isDownloadIndeterminate;

    public string TileTooltip => IsCloudDownload
        ? $"{Title} — {GlassSettingsResources.Get("Dwm_ResourceCloudDownloadTooltip")}"
        : Title;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? DeleteRequested;
    public event EventHandler? DownloadAllRequested;
    public string Title { get; }
    public string FilePath { get; }

    public void RequestDelete() => DeleteRequested?.Invoke(this, EventArgs.Empty);
    public void RequestDownloadAll() => DownloadAllRequested?.Invoke(this, EventArgs.Empty);

    public void SetDownloading(double progress, bool isIndeterminate)
    {
        var changedDownloading = !_isDownloading;
        var clamped = Math.Clamp(progress, 0.0, 100.0);
        var changedProgress = Math.Abs(_downloadProgress - clamped) >= 0.05;
        var changedIndeterminate = _isDownloadIndeterminate != isIndeterminate;

        _isDownloading = true;
        _downloadProgress = clamped;
        _isDownloadIndeterminate = isIndeterminate;

        if (changedDownloading)
            Notify(nameof(IsDownloading));
        if (changedIndeterminate)
            Notify(nameof(IsDownloadIndeterminate));
        if (changedProgress)
            Notify(nameof(DownloadProgress));
    }

    public void ClearDownloading()
    {
        if (!_isDownloading && _downloadProgress == 0.0 && !_isDownloadIndeterminate)
            return;

        _isDownloading = false;
        _downloadProgress = 0.0;
        _isDownloadIndeterminate = false;
        Notify(nameof(IsDownloading));
        Notify(nameof(IsDownloadIndeterminate));
        Notify(nameof(DownloadProgress));
    }

    public void MarkDownloaded()
    {
        _cloudItem = null;
        _isDownloading = false;
        _downloadProgress = 0.0;
        _isDownloadIndeterminate = false;
        Notify(nameof(IsDownloading));
        Notify(nameof(IsDownloadIndeterminate));
        Notify(nameof(DownloadProgress));
        Notify(nameof(IsCloudDownload));
        Notify(nameof(TileTooltip));
    }

    public ImageSource? Image
    {
        get => _image;
        private set
        {
            if (_image == value) return;
            _image = value;
            Notify(nameof(Image));
        }
    }

    public void UpdateImage(ImageSource? image)
    {
        Image = image;
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            Notify(nameof(IsSelected));
            Notify(nameof(SelectedVisibility));
        }
    }

    public Visibility SelectedVisibility => IsSelected ? Visibility.Visible : Visibility.Collapsed;

    private void Notify(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public enum AtlasPreviewState
{
    Loading,
    Ready,
    Failed
}

public sealed class AtlasImageTileModel : INotifyPropertyChanged, IThemeImageTileModel
{
    private bool _isSelected;
    private ImageSource? _image;
    private AtlasPreviewState _previewState = AtlasPreviewState.Loading;
    private OnlineResourceItem? _cloudItem;
    private bool _isDownloading;
    private double _downloadProgress;
    private bool _isDownloadIndeterminate;

    public AtlasImageTileModel(ThemeImageItem item)
    {
        Title = item.Title;
        FilePath = item.FilePath;
        _cloudItem = item.OnlineCatalogItem;
        _image = item.Image;
        _previewState = item.Image is null ? AtlasPreviewState.Loading : AtlasPreviewState.Ready;
    }

    public OnlineResourceItem? CloudItem => _cloudItem;
    public bool IsCloudDownload => _cloudItem is not null;
    public bool IsDownloading => _isDownloading;
    public double DownloadProgress => _downloadProgress;
    public bool IsDownloadIndeterminate => _isDownloadIndeterminate;

    public string TileTooltip => IsCloudDownload
        ? $"{Title} — {GlassSettingsResources.Get("Dwm_ResourceCloudDownloadTooltip")}"
        : Title;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? DeleteRequested;
    public event EventHandler? DownloadAllRequested;
    public string Title { get; }
    public string FilePath { get; }

    public void RequestDelete() => DeleteRequested?.Invoke(this, EventArgs.Empty);
    public void RequestDownloadAll() => DownloadAllRequested?.Invoke(this, EventArgs.Empty);

    public void SetDownloading(double progress, bool isIndeterminate)
    {
        var changedDownloading = !_isDownloading;
        var clamped = Math.Clamp(progress, 0.0, 100.0);
        var changedProgress = Math.Abs(_downloadProgress - clamped) >= 0.05;
        var changedIndeterminate = _isDownloadIndeterminate != isIndeterminate;

        _isDownloading = true;
        _downloadProgress = clamped;
        _isDownloadIndeterminate = isIndeterminate;

        if (changedDownloading)
            Notify(nameof(IsDownloading));
        if (changedIndeterminate)
            Notify(nameof(IsDownloadIndeterminate));
        if (changedProgress)
            Notify(nameof(DownloadProgress));
    }

    public void ClearDownloading()
    {
        if (!_isDownloading && _downloadProgress == 0.0 && !_isDownloadIndeterminate)
            return;

        _isDownloading = false;
        _downloadProgress = 0.0;
        _isDownloadIndeterminate = false;
        Notify(nameof(IsDownloading));
        Notify(nameof(IsDownloadIndeterminate));
        Notify(nameof(DownloadProgress));
    }

    public void MarkDownloaded()
    {
        _cloudItem = null;
        _isDownloading = false;
        _downloadProgress = 0.0;
        _isDownloadIndeterminate = false;
        _previewState = AtlasPreviewState.Loading;
        Notify(nameof(IsDownloading));
        Notify(nameof(IsDownloadIndeterminate));
        Notify(nameof(DownloadProgress));
        Notify(nameof(PreviewState));
        Notify(nameof(IsCloudDownload));
        Notify(nameof(TileTooltip));
    }

    public ImageSource? Image
    {
        get => _image;
        private set
        {
            if (_image == value) return;
            _image = value;
            Notify(nameof(Image));
        }
    }

    public AtlasPreviewState PreviewState
    {
        get => _previewState;
        private set
        {
            if (_previewState == value) return;
            _previewState = value;
            Notify(nameof(PreviewState));
        }
    }

    public void UpdateImage(ImageSource? image)
    {
        Image = image;
        PreviewState = image != null ? AtlasPreviewState.Ready : AtlasPreviewState.Loading;
    }

    public void SetPreviewFailed()
    {
        Image = null;
        PreviewState = AtlasPreviewState.Failed;
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            Notify(nameof(IsSelected));
        }
    }

    private void Notify(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
