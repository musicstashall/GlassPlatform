"""Contract tests for online OpenGlass resources delivery and OpenGlassResources-x64 retirement."""
from __future__ import annotations

import json
import subprocess
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]


def read(rel: str) -> str:
    return (REPO / rel).read_text(encoding="utf-8")


# 1. Repository layout & Resources/catalog.json integrity
assert (REPO / "Resources").is_dir(), "Resources/ directory must exist at repo root"
assert not (REPO / "OpenGlass").exists(), "Legacy OpenGlass/ directory must be removed"
assert (REPO / "Resources/catalog.json").is_file(), "Resources/catalog.json must exist"

check = subprocess.run(
    [sys.executable, str(REPO / "contributing/generate_resources_catalog.py"), "--check"],
    cwd=REPO,
    capture_output=True,
    text=True,
)
assert check.returncode == 0, f"catalog check failed: {check.stdout}\n{check.stderr}"

catalog = json.loads(read("Resources/catalog.json"))
assert catalog["schemaVersion"] == 1
assert len(catalog["items"]) >= 70
collections_present = {item["collection"] for item in catalog["items"]}
assert collections_present <= {"GlassReflection", "ThemeMaterial", "AtlasTheme"}
assert {"GlassReflection", "AtlasTheme"} <= collections_present
for item in catalog["items"]:
    assert item["primaryPath"].startswith(item["collection"] + "/")
    assert item["files"], item["primaryPath"]
    paths = [f["path"] for f in item["files"]]
    assert item["primaryPath"] in paths
    if item["collection"] == "AtlasTheme":
        assert item["primaryPath"] + ".layout" in paths, f"Atlas missing .layout pair: {item['primaryPath']}"

# 2. OpenGlassResources-x64 MSI completely retired from build/release pipeline
for removed in (
    "GlassSetup/msi/OpenGlassResources-x64.wixproj",
    "GlassSetup/msi/OpenGlassResourcesPackage.wxs",
    "GlassSetup/msi/scripts/Stage-OpenGlassResources.ps1",
):
    assert not (REPO / removed).exists(), f"Removed file still exists: {removed}"

for path in (
    "GlassProject.sln",
    "GlassSetup/msi/Directory.Build.props",
    "GlassSetup/scripts/New-ReleaseCatalog.ps1",
    "GlassSetup/scripts/Publish-GlassBundle.ps1",
):
    text = read(path)
    assert "OpenGlassResources-x64" not in text, path
    assert "openglassResources" not in text, path

# 3. Automatic legacy cleanup wired in GlassSetup
assert (REPO / "GlassSetup/src/InstallSupport/GlassLegacyResourcesCleanup.h").is_file()
assert "GlassLegacyResourcesCleanup.h" in read("GlassSetup/GlassSetup.vcxproj")
assert "GlassLegacyResourcesCleanup.h" in read("GlassSetup/GlassSetup.vcxproj.filters")
engine_cpp = read("GlassSetup/src/InstallEngine.cpp")
assert "GlassLegacyResourcesCleanup::Run" in engine_cpp
assert "kLegacyOpenGlassResourcesX64" in read("GlassSetup/src/InstallSupport/GlassInstallMsi.h")

# 4. GlassSettings paths, policy, online catalog, applied working copies, revert hooks
platform_paths = read("GlassSettings/Core/Platform/PlatformPaths.cs")
assert "OnlineResourcesCacheDirectory" in platform_paths
assert "AppliedResourcesRootDirectory" in platform_paths
assert "AppliedResourcesDirectory" in platform_paths
assert "OpenGlassUiPolicy.IsFeatureExposedInUi()" in platform_paths
assert "OpenGlassResources" not in platform_paths

policy_cs = read("GlassSettings/Services/ThemeResourcePolicy.cs")
assert "OpenGlassUiPolicy.IsFeatureExposedInUi()" in policy_cs
assert "AllCollections" in policy_cs
assert "GetStartupEnabledCollections" not in policy_cs, "Startup sync must check all collections regardless of toggles"
assert "IsCollectionEnabledInHive(" in policy_cs

catalog_cs = read("GlassSettings/Services/OnlineResourceCatalogService.cs")
assert "https://raw.githubusercontent.com/musicstashall/GlassPlatform/master/Resources/" in catalog_cs
assert "AllowAutoRedirect = false" in catalog_cs
assert "SHA256.HashData" in catalog_cs
assert "IsSafeRelativePath" in catalog_cs
assert "ClearIgnore" in catalog_cs
assert "RemoveFromIgnore" in catalog_cs
assert "MarkDeletedInIgnoreIfCatalogItem" in catalog_cs
assert "FileAttributes.Hidden" in catalog_cs
assert catalog_cs.count("MarkIgnoreFileHidden(path);") >= 2
assert "DownloadSingleItemAsync" in catalog_cs
assert "GetMissingCatalogItems" in catalog_cs
assert "bool includeIgnored = false" in catalog_cs
assert "bool IsDownloading = true" in catalog_cs
assert "EnableMultipleHttp2Connections = true" in catalog_cs
assert "GetCorruptCatalogPrimaryPaths" in catalog_cs
assert "RangeHeaderValue" in catalog_cs
assert "PauseTransientRetryAsync" in catalog_cs
assert "DownloadHealthWatchdog" in catalog_cs
assert "Timeout.InfiniteTimeSpan" in catalog_cs
assert "BatchMaxDuration" in catalog_cs
assert "SingleItemMaxDuration" in catalog_cs

watchdog_cs = read("GlassSettings/Services/DownloadHealthWatchdog.cs")
assert "WatchdogCancelReason.Stall" in watchdog_cs
assert "WatchdogCancelReason.TooSlow" in watchdog_cs
assert "WatchdogCancelReason.MaxDuration" in watchdog_cs
assert "ReportBytes(" in watchdog_cs

applied_cs = read("GlassSettings/Services/AppliedThemeResourceService.cs")
assert "PublishForDwm" in applied_cs
assert "ResolveSourceForDisplay" in applied_cs
assert "CleanupWorkingFilesOnToggleOff" in applied_cs
assert "DwmRegistryStore.Opposite(toggledHive)" in applied_cs
assert "ReflectionCanvasDirectorySecurity.EnsurePrivateDirectory" in applied_cs
assert "RestoreForActiveRegistryAfterRevert" in applied_cs
assert "DiscardRevertBackups" in applied_cs
assert "ReflectionRenderState.CaptureRevertSnapshot()" in applied_cs
assert "ReflectionRenderState.RestoreFromRevertSnapshot(" in applied_cs
assert "ReflectionRenderState.ClearAllProfiles()" in applied_cs

session_cs = read("GlassSettings/Services/SettingsSession.cs")
assert session_cs.count("AppliedThemeResourceService.RestoreForActiveRegistryAfterRevert()") >= 2
assert session_cs.count("AppliedThemeResourceService.DiscardRevertBackups()") >= 3

theme_catalog_cs = read("GlassSettings/Services/ThemeImageCatalog.cs")
assert 'Path.Combine("Resources"' not in theme_catalog_cs
assert "ThemeResourcePolicy.IsOpenGlassAvailable()" in theme_catalog_cs
assert "OnlineResourceCatalogService.GetCorruptCatalogPrimaryPaths(" in theme_catalog_cs
assert "OnlineResourceCatalogService.MarkDeletedInIgnoreIfCatalogItem(" in theme_catalog_cs

reflection_cache_cs = read("GlassSettings/Services/ReflectionImageCache.cs")
assert "ThemeResourcePolicy.IsOpenGlassAvailable()" in reflection_cache_cs
assert "IsCollectionEnabledInAnyHive" not in reflection_cache_cs

assert "ThemeResourcePolicy.IsOpenGlassAvailable()" in read("GlassSettings/Services/ReflectionTextureService.cs")
assert "ThemeResourcePolicy.IsOpenGlassAvailable()" in read("GlassSettings/Services/ThemeAtlasExportService.cs")

# 5. GlassSettings update & telemetry cleanup
for path in (
    "GlassSettings/Services/GlassInstalledProducts.cs",
    "GlassSettings/Services/GlassReleaseUpdateService.cs",
    "GlassSettings/Services/ProductUpdateCoordinator.cs",
    "GlassSettings/Services/FeedbackSystemInfo.cs",
):
    text = read(path)
    assert "OpenGlassResources" not in text, path
    assert "openglassResources" not in text, path
    assert "GlassUpdate_Name_Resources" not in text, path

# 6. Splash screen startup ordering and WindowBusyOverlay timeout
main_xaml = read("GlassSettings/MainWindow.xaml")
assert "StartupSplashIconHost" in main_xaml
assert "StartupSplashIcon" in main_xaml
assert "StartupSplashProgressRing" in main_xaml
assert "StartupSplashProgressPanel" in main_xaml
assert 'Margin="0,164,0,0"' in main_xaml
assert "StartupSplashProgressBar" in main_xaml
assert "StartupSplashProgressText" in main_xaml

main_cs = read("GlassSettings/MainWindow.xaml.cs")
assert "StartupSplashIcon.Source" in main_cs
assert "StartupSplashIconHost.Visibility = Visibility.Collapsed" in main_cs
assert "StartupSplashProgressRing.Visibility = Visibility.Visible" in main_cs
assert "StartupSplashProgressPanel.Visibility = Visibility.Visible" in main_cs
assert "StartupResourceSyncTimeout" not in main_cs
assert "StartupRingSwapDelay" in main_cs
assert "NetworkConnectivityService.IsInternetAvailable()" in main_cs
assert "ThemeResourcePolicy.AllCollections" in main_cs
assert "GetStartupEnabledCollections" not in main_cs
assert "_windowBusyProgressStack" in main_cs
# Order check: background tasks complete BEFORE RunStartupResourceSyncAsync, which completes BEFORE RevealStartupShell.
idx_process_names = main_cs.index("await processNames.ConfigureAwait(true)")
idx_sync = main_cs.index("await RunStartupResourceSyncAsync().ConfigureAwait(true)")
idx_reveal = main_cs.index("RevealStartupShell();", idx_sync)
assert idx_process_names < idx_sync < idx_reveal, "Startup order violated"

overlay_cs = read("GlassSettings/Services/WindowBusyOverlayService.cs")
assert "RunWithTimeoutAsync" in overlay_cs
assert "DefaultOperationTimeout" in overlay_cs

# 7. Stylization UI: Mine/All scope combos, single-card click download + per-tile progress, toggle ON/OFF hooks
detail_xaml = read("GlassSettings/Pages/Dwm/DwmThemeDetailPage.xaml")
assert "&#xE72C;" not in detail_xaml, "Refresh buttons must be replaced by Mine/All ComboBoxes"
assert "ReflectionScopeCombo" in detail_xaml
assert "MaterialScopeCombo" in detail_xaml
assert "AtlasScopeCombo" in detail_xaml
assert 'IsCloudDownload="{x:Bind IsCloudDownload, Mode=OneWay}"' in detail_xaml
assert 'IsDownloading="{x:Bind IsDownloading, Mode=OneWay}"' in detail_xaml
assert 'DownloadProgress="{x:Bind DownloadProgress, Mode=OneWay}"' in detail_xaml

for tile_xaml in (
    "GlassSettings/Controls/ReflectionImageTile.xaml",
    "GlassSettings/Controls/AtlasImageTile.xaml",
):
    x = read(tile_xaml)
    assert "&#xE896;" in x, tile_xaml
    assert "CloudDownloadHost" in x, tile_xaml
    assert "CloudDownloadButton" not in x, f"Separate download button must be removed from {tile_xaml}"
    assert "CloudDownloadProgressBar" in x, tile_xaml

for tile_cs in (
    "GlassSettings/Controls/ReflectionImageTile.xaml.cs",
    "GlassSettings/Controls/AtlasImageTile.xaml.cs",
):
    t = read(tile_cs)
    assert "IsCloudDownloadProperty" in t, tile_cs
    assert "IsDownloadingProperty" in t, tile_cs
    assert "DownloadProgressProperty" in t, tile_cs
    assert "CloudDownloadButton" not in t, tile_cs
    assert "if (IsCloudDownload || IsDownloading)" in t, tile_cs

detail_cs = read("GlassSettings/Pages/Dwm/DwmThemeDetailPage.xaml.cs")
assert "AppliedThemeResourceService.CleanupWorkingFilesOnToggleOff(ThemeResourceCollection.GlassReflection, _hive)" in detail_cs
assert "AppliedThemeResourceService.CleanupWorkingFilesOnToggleOff(ThemeResourceCollection.ThemeMaterial, _hive)" in detail_cs
assert "AppliedThemeResourceService.CleanupWorkingFilesOnToggleOff(ThemeResourceCollection.AtlasTheme, _hive)" in detail_cs
assert "AppliedThemeResourceService.PublishForDwm(" in detail_cs
assert "AppliedThemeResourceService.ResolveSourceForDisplay(" in detail_cs
assert "OnlineResourceCatalogService.SyncCollectionsAsync(" not in detail_cs, "Batch download belongs only to startup"
assert "OnlineResourceCatalogService.DownloadSingleItemAsync(" in detail_cs
assert "OnlineResourceCatalogService.GetMissingCatalogItems(" in detail_cs
assert "includeIgnored: _reflectionShowAll" in detail_cs
assert "includeIgnored: _materialShowAll" in detail_cs
assert "includeIgnored: _atlasShowAll" in detail_cs
assert "if (model.IsDownloading) return;" in detail_cs

# 8. Localized strings parity (ru-RU & en-US)
for resw in (
    "GlassSettings/Strings/ru-RU/Resources.resw",
    "GlassSettings/Strings/en-US/Resources.resw",
):
    tree = ET.parse(REPO / resw)
    keys = {el.attrib["name"] for el in tree.findall(".//data")}
    assert "GlassUpdate_Name_Resources" not in keys, resw
    assert "Dwm_CollectionRefreshTooltip" not in keys, resw
    assert "Dwm_ResourceDownloadAllTooltip" not in keys, resw
    for required in (
        "Startup_PreparingProgressFormat",
        "Dwm_ResourceScopeMine",
        "Dwm_ResourceScopeAll",
        "Dwm_ResourceCloudDownloadTooltip",
    ):
        assert required in keys, f"{resw} missing {required}"

print("PASS: online resources delivery, OpenGlassResources-x64 retirement, splash/overlay timeout, and Stylization UI contracts")
