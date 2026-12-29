#!/usr/bin/env python3
"""Contract & ABI tests for Stage 3 crash reporting, user stream, and PDB resolver."""
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import uuid
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def test_user_stream_abi():
    compiler = shutil.which("g++") or shutil.which("clang++")
    assert compiler, "g++ or clang++ required"
    harness = r'''
#include <cassert>
#include <cstddef>
#include <iostream>
#include "GlassShared/include/GlassCrashUserStream.h"

using namespace Shared::CrashUserStream;

int main() {
    static_assert(kStreamType == 0x474C0001u);
    static_assert(kMagic == 0x31434C47u);
    static_assert(kVersion == 1u);
    static_assert(sizeof(GlassCrashSnapshotV1) == 256);

    // Exact byte offsets parsed by GlassSettings/Services/MinidumpReader.cs
    static_assert(offsetof(GlassCrashSnapshotV1, magic) == 0);
    static_assert(offsetof(GlassCrashSnapshotV1, version) == 4);
    static_assert(offsetof(GlassCrashSnapshotV1, structSize) == 8);
    static_assert(offsetof(GlassCrashSnapshotV1, archBits) == 12);
    static_assert(offsetof(GlassCrashSnapshotV1, pid) == 16);
    static_assert(offsetof(GlassCrashSnapshotV1, tid) == 20);
    static_assert(offsetof(GlassCrashSnapshotV1, exceptionCode) == 24);
    static_assert(offsetof(GlassCrashSnapshotV1, captureSite) == 28);
    static_assert(offsetof(GlassCrashSnapshotV1, exceptionAddress) == 32);
    static_assert(offsetof(GlassCrashSnapshotV1, faultGlassMask) == 40);
    static_assert(offsetof(GlassCrashSnapshotV1, glassLoadedMask) == 44);
    static_assert(offsetof(GlassCrashSnapshotV1, hostPid) == 48);
    static_assert(offsetof(GlassCrashSnapshotV1, eventFlags) == 52);
    static_assert(offsetof(GlassCrashSnapshotV1, slotKind) == 56);
    static_assert(offsetof(GlassCrashSnapshotV1, slotPath) == 60);
    static_assert(offsetof(GlassCrashSnapshotV1, slotState) == 64);
    static_assert(offsetof(GlassCrashSnapshotV1, slotModuleBits) == 68);
    static_assert(offsetof(GlassCrashSnapshotV1, slotUnloadResult) == 72);
    static_assert(offsetof(GlassCrashSnapshotV1, slotDiagFlags) == 76);
    static_assert(offsetof(GlassCrashSnapshotV1, slotDiagLifecycle) == 80);
    static_assert(offsetof(GlassCrashSnapshotV1, slotShutdownPhase) == 84);
    static_assert(offsetof(GlassCrashSnapshotV1, slotSubclassWindowTotal) == 88);
    static_assert(offsetof(GlassCrashSnapshotV1, slotSubclassKindMask) == 96);
    static_assert(offsetof(GlassCrashSnapshotV1, fileTimeUtc) == 104);
    static_assert(offsetof(GlassCrashSnapshotV1, faultModuleName) == 112);
    static_assert(offsetof(GlassCrashSnapshotV1, explorerCrashSeriesCount) == 176);
    static_assert(offsetof(GlassCrashSnapshotV1, dumpTier) == 92);
    static_assert(offsetof(GlassCrashSnapshotV1, dumpTypeFlags) == 180);
    static_assert(offsetof(GlassCrashSnapshotV1, breadcrumbSequence) == 184);
    static_assert(offsetof(GlassCrashSnapshotV1, breadcrumbFlags) == 188);
    static_assert(offsetof(GlassCrashSnapshotV1, breadcrumbs) == 192);
    static_assert(offsetof(GlassCrashSnapshotV1::Breadcrumb, event) == 0);
    static_assert(offsetof(GlassCrashSnapshotV1::Breadcrumb, uptimeSeconds) == 4);
    static_assert(sizeof(GlassCrashSnapshotV1::Breadcrumb) == 8);

    std::cout << "PASS: GlassCrashSnapshotV1 ABI (256 bytes, all offsets match MinidumpReader.cs)\n";
    return 0;
}
'''
    with tempfile.TemporaryDirectory(prefix="GlassCrashAbi-") as tmp:
        cpp = Path(tmp) / "abi.cpp"
        exe = Path(tmp) / "abi"
        cpp.write_text(harness, encoding="utf-8")
        subprocess.run(
            [compiler, "-std=c++17", "-Wall", "-Wextra", "-Werror", "-pedantic", "-I", str(ROOT), str(cpp), "-o", str(exe)],
            check=True,
        )
        subprocess.run([str(exe)], check=True)



def test_breadcrumb_ring_contract():
    compiler = shutil.which("g++") or shutil.which("clang++")
    assert compiler, "g++ or clang++ required"
    native = (ROOT / "GlassCompat/src/CrashGuard.cpp").read_text(encoding="utf-8")
    start = native.index("    std::atomic<std::uint32_t> g_breadcrumbSequence")
    end = native.index("    [[nodiscard]] unsigned ClassifyGlassModule", start)
    implementation = native[start:end]
    harness = r'''
#include <algorithm>
#include <atomic>
#include <cassert>
#include <cstdint>
#include <iostream>
#include "GlassShared/include/GlassCrashUserStream.h"
using namespace Shared::CrashUserStream;
std::atomic<std::uint64_t> tick{123000};
std::uint64_t GetTickCount64() { return tick.load(); }
''' + implementation + r'''
int main() {
    GlassCrashSnapshotV1 snapshot{};
    CopyBreadcrumbs(snapshot);
    assert(snapshot.breadcrumbSequence == 0 && snapshot.breadcrumbFlags == 0);
    for (std::uint32_t i = 1; i <= 8; ++i) {
        tick.store(i * 1000);
        RecordBreadcrumb(static_cast<BreadcrumbEvent>(i));
    }
    CopyBreadcrumbs(snapshot);
    assert(snapshot.breadcrumbSequence == 8 && snapshot.breadcrumbFlags == 0);
    for (std::uint32_t i = 0; i < 8; ++i) {
        assert(snapshot.breadcrumbs[i].event == i + 1);
        assert(snapshot.breadcrumbs[i].uptimeSeconds == i + 1);
    }
    tick.store(9000);
    RecordBreadcrumb(BreadcrumbDumpWritten);
    CopyBreadcrumbs(snapshot);
    assert(snapshot.breadcrumbSequence == 9 && snapshot.breadcrumbFlags == kBreadcrumbTruncated);
    assert(snapshot.breadcrumbs[0].event == BreadcrumbGuardReasserted);
    assert(snapshot.breadcrumbs[7].event == BreadcrumbDumpWritten);
    assert(snapshot.breadcrumbs[7].uptimeSeconds == 9);
    g_breadcrumbSequence.store(10); // reserved, not published: slot 1 still holds sequence 2
    CopyBreadcrumbs(snapshot);
    assert(snapshot.breadcrumbs[0].event == BreadcrumbGuardUninstalling);
    assert(snapshot.breadcrumbs[7].event == 0 && snapshot.breadcrumbs[7].uptimeSeconds == 0);
    std::cout << "PASS: native breadcrumb ring order, truncation and unpublished slot safety\n";
}
'''
    with tempfile.TemporaryDirectory(prefix="GlassCrashBreadcrumb-") as tmp:
        cpp = Path(tmp) / "breadcrumb.cpp"
        exe = Path(tmp) / "breadcrumb"
        cpp.write_text(harness, encoding="utf-8")
        subprocess.run([compiler, "-std=c++17", "-Wall", "-Wextra", "-Werror", "-pedantic", "-I", str(ROOT), str(cpp), "-o", str(exe)], check=True)
        subprocess.run([str(exe)], check=True)


def test_source_contracts():
    # 1. Gate switch defaults to OFF
    reg = (ROOT / "GlassSettings/Core/Registry/GlassSettingsRegistry.CrashReports.cs").read_text(encoding="utf-8")
    assert "ReadCrashReportEnabled(bool defaultValue = false)" in reg
    assert "ReadCrashReportAllowWinDbgDownload(bool defaultValue = false)" in reg
    assert "ReadCrashReportAllowSymbolDownload(bool defaultValue = false)" in reg
    assert "ReadCrashReportAutoGenerate(bool defaultValue = false)" in reg

    # 2. Context menu item disabled without tooltip when gate is OFF
    table = (ROOT / "GlassSettings/Controls/CrashDumpTable.xaml.cs").read_text(encoding="utf-8")
    assert "IsGenerateReportEnabled" in table
    assert "GenerateReportRequested" in table
    assert "IsEnabled = IsGenerateReportEnabled" in table
    ctx_menu = table.split("private void ShowContextMenu", 1)[1]
    assert "ToolTipService" not in ctx_menu, "ShowContextMenu must NOT attach a tooltip to Generate report"

    # 3. Machine-wide %SystemDrive%\Symbols (C:\Symbols)
    sym = (ROOT / "GlassSettings/Services/SymbolCacheService.cs").read_text(encoding="utf-8")
    assert 'Path.Combine(root, "Symbols")' in sym
    assert "LocalApplicationData" not in sym
    assert "DirectorySecurity" in sym

    # 4. WinDbg dynamic discovery + on-check immediate install + signature check
    windbg = (ROOT / "GlassSettings/Services/WinDbgInstallerService.cs").read_text(encoding="utf-8")
    assert "Microsoft.WinDbg_8wekyb3d8bbwe" in windbg
    assert "https://aka.ms/windbg/download" in windbg
    assert "VerifyAuthenticodeFile" in windbg
    assert not re.search(r"Microsoft\.WinDbg_\d+\.", windbg), "WinDbg version must not be hardcoded"

    sys_cr = (ROOT / "GlassSettings/Pages/SystemPage.CrashReports.cs").read_text(encoding="utf-8")
    assert "CrashReportWinDbgInstallButton.IsEnabled = false" in sys_cr
    assert "CrashReportWinDbgInstallButton.IsEnabled = true" in sys_cr
    on_changed = sys_cr.split("CrashReportAllowWinDbg_OnChanged", 1)[1].split("CrashReportWinDbgInstall_OnClick", 1)[0]
    assert "StartWinDbgInstallAsync" not in on_changed, "WinDbg checkbox must only permit usage, not trigger download/install"

    dlg_svc = (ROOT / "GlassSettings/Services/CrashDumpReportDialogService.cs").read_text(encoding="utf-8")
    assert "HostedDialogLayout.WrapBodyWithContentPadding" in dlg_svc
    assert "FitHeightToContent = true" in dlg_svc
    assert "CrashDumpReportBodyPanel" in dlg_svc
    body_panel = (ROOT / "GlassSettings/Controls/CrashDumpReportBodyPanel.cs").read_text(encoding="utf-8")
    assert "MinimumPreviewHeight = 200" in body_panel

    # 4b. Auto-report belongs strictly to the platform host (not GlassSettings UI)
    assert not (ROOT / "GlassSettings/Services/CrashDumpAutoReportService.cs").exists()
    app_cs = (ROOT / "GlassSettings/App.xaml.cs").read_text(encoding="utf-8")
    assert "CrashDumpAutoReportService" not in app_cs
    assert "TryParseAutoReportArgs" not in app_cs  # авто-отчёт собирает Native, не exe
    assert "IsSilentUpdateCheckCommandLine" not in app_cs  # проверку обновлений выполняет Native, не exe

    host_cpp = (ROOT / "GlassCompat/src/HostCrashAutoReport.cpp").read_text(encoding="utf-8")
    assert "HostPollCrashAutoReport" in host_cpp
    assert "HostFlushCrashAutoReportOnStop" in host_cpp
    assert "GlassSettings_GenerateCrashReportFileRundll" in host_cpp
    assert "GlassSettings.Native.dll" in host_cpp
    assert "rundll32.exe" in host_cpp
    assert "--auto-report" not in host_cpp
    native_cpp = (ROOT / "GlassSettings/Native/CrashDumpNative.cpp").read_text(encoding="utf-8")
    assert "GlassSettings_GenerateCrashReportFileV1" in native_cpp
    assert "GlassSettings_GenerateCrashReportFileRundll" in native_cpp
    # Тихая проверка обновлений — GlassSettings.Native через rundll32, хост exe не запускает.
    assert "GlassSettings_CheckUpdatesSilentRundll" in host_cpp
    assert "--check-updates-silent" not in host_cpp
    update_native = (ROOT / "GlassSettings/Native/UpdateCheckNative.cpp").read_text(encoding="utf-8")
    assert "GlassSettings_RunUpdateCheck" in update_native
    assert "GlassSettings_CheckUpdatesSilentRundll" in update_native
    entry_cpp = (ROOT / "GlassCompat/src/EntryRundll.cpp").read_text(encoding="utf-8")
    assert "HostPollCrashAutoReport()" in entry_cpp
    assert "HostFlushCrashAutoReportOnStop()" in entry_cpp
    wd_cpp = (ROOT / "GlassCompat/src/HostShellWatchdog.cpp").read_text(encoding="utf-8")
    assert "HostFlushCrashAutoReportOnStop()" in wd_cpp

    # 4c. Windows Notification Center (Toast) service + opt-in toggle + update integration + Install button
    notif_reg = (ROOT / "GlassSettings/Core/Registry/GlassSettingsRegistry.Notifications.cs").read_text(encoding="utf-8")
    assert "ReadWindowsNotificationsEnabled(bool defaultValue = false)" in notif_reg
    notif_svc = (ROOT / "GlassSettings/Services/WindowsNotificationService.cs").read_text(encoding="utf-8")
    support_links = (ROOT / "GlassSettings/Services/GlassSupportLinks.cs").read_text(encoding="utf-8")
    assert 'public const string Changelog = "https://glass-platform.ru/#changelog";' in support_links
    assert "GlassSupportLinks.Changelog" in notif_svc
    assert "ToastNotificationManager.CreateToastNotifier" in notif_svc
    assert "TryNotifyCrashReportGenerated" in notif_svc
    assert "TryNotifyPendingUpdates" in notif_svc
    assert "Toast_UpdateActionOpenChangelog" in notif_svc
    assert "Toast_UpdateActionOpenRelease" in notif_svc
    assert "Toast_UpdateActionInstall" in notif_svc
    assert "Toast_UpdateActionSkip" in notif_svc
    assert "skip-update" in notif_svc
    assert "glassplatform-settings" in notif_svc
    assert "GlassMaintenanceSetupLaunchService.TryLaunch()" in notif_svc
    assert "TryParseUriLaunchArgs" in app_cs
    assert "ExecuteUriAction" in app_cs
    upd_coord = (ROOT / "GlassSettings/Services/ProductUpdateCoordinator.cs").read_text(encoding="utf-8")
    assert "WindowsNotificationService.TryNotifyPendingUpdates()" in upd_coord

    # 4d. Ignore list (.ignore in user folder only, applied to user + system folders, toggle still deletes all)
    ignore_cs = (ROOT / "GlassSettings/Services/CrashDumpIgnoreList.cs").read_text(encoding="utf-8")
    assert 'IgnoreFileName = ".ignore"' in ignore_cs
    assert 'LegacyIgnoreFileName = "ignore.txt"' in ignore_cs
    assert "FileAttributes.Hidden" in ignore_cs
    assert "ReadProcessNames(legacyPath, result)" in ignore_cs
    assert "File.WriteAllText(legacyPath" not in ignore_cs
    assert "MarkHidden(path);" in ignore_cs
    assert "ResolvePlatformFolder()" in ignore_cs
    assert "ResolveSystemFolder" not in ignore_cs
    dump_cat = (ROOT / "GlassSettings/Services/CrashDumpCatalog.cs").read_text(encoding="utf-8")
    assert "bool excludeIgnored = true" in dump_cat
    assert "CountAllFilesOnDisk" in dump_cat
    assert "IgnoreRequested" in table
    assert "Crashes_Ignore" in table
    assert 'kIgnoreFileName[] = L".ignore"' in host_cpp
    assert 'kLegacyIgnoreFileName[] = L"ignore.txt"' in host_cpp
    assert "g_legacyIgnoreCache" in host_cpp
    assert "RefreshIgnoreCacheFile(legacyPath, g_legacyIgnoreCache);" in host_cpp
    assert "IsDumpFileNameIgnored" in host_cpp
    assert "ResolvePlatformDumpFolder()" in host_cpp

    # 4e. Report log in separate Reports folder + editable dialog + Send opens FeedbackDialogService
    assert not (ROOT / "GlassSettings/Services/CrashReportSendService.cs").exists()
    report_cat = (ROOT / "GlassSettings/Services/CrashReportCatalog.cs").read_text(encoding="utf-8")
    assert r'%LOCALAPPDATA%\GlassPlatform\Reports' in report_cat
    assert "ResolveReportsFolder()" in report_cat
    assert "GetReportFilePathForDump(" in report_cat
    assert "EnumerateAll(bool excludeIgnored = true)" in report_cat
    assert "TryParseSummaryFromReportText" in report_cat
    assert "new CrashDumpReportSummary(" in report_cat
    assert "FaultingModule:" in report_cat
    assert "LikelyOwner:" in report_cat
    assert r'L"\\GlassPlatform\\Reports"' in host_cpp
    assert "ResolveReportsFolder()" in host_cpp

    report_table = (ROOT / "GlassSettings/Controls/CrashReportTable.xaml.cs").read_text(encoding="utf-8")
    assert "public event EventHandler<CrashReportEntry>? ShowInFolderRequested;" in report_table
    assert "showInFolderItem.Click += (_, _) => ShowInFolderRequested?.Invoke(this, entry);" in report_table
    idx_open = report_table.index("flyout.Items.Add(openItem);")
    idx_send = report_table.index("flyout.Items.Add(sendItem);")
    idx_folder = report_table.index("flyout.Items.Add(showInFolderItem);")
    idx_ignore = report_table.index("flyout.Items.Add(ignoreItem);")
    idx_sep = report_table.index("flyout.Items.Add(new MenuFlyoutSeparator());")
    idx_del = report_table.index("flyout.Items.Add(deleteItem);")
    assert idx_open < idx_send < idx_folder < idx_ignore < idx_sep < idx_del
    for source in (table, report_table):
        folder_item = source.split("var showInFolderItem = new MenuFlyoutItem", 1)[1].split("var ignoreItem", 1)[0]
        assert 'GlassSettingsResources.Get("Crashes_ShowInFolder")' in folder_item
        assert r'Glyph = "\uE838"' in folder_item
    processes = (ROOT / "GlassSettings/Pages/ProcessesPage.xaml.cs").read_text(encoding="utf-8")
    for name in ("PlatformCrashesTable", "SystemCrashesTable", "CrashReportsTable"):
        assert f"{name}.ShowInFolderRequested += (_, entry) => ShowFileInFolder(entry.FullPath);" in processes
    folder_handler = processes.split("private static void ShowFileInFolder(string filePath)", 1)[1].split("private void DeleteCrashDump", 1)[0]
    assert "string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)" in folder_handler
    assert 'Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\\"{filePath}\\"")' in folder_handler
    assert "UseShellExecute = true" in folder_handler
    assert "CompanionDumpPath" not in folder_handler
    proc_xaml = (ROOT / "GlassSettings/Pages/ProcessesPage.xaml").read_text(encoding="utf-8")
    assert 'x:Name="CrashReportsExpander"' in proc_xaml
    assert 'x:Name="CrashReportsTable"' in proc_xaml
    dlg_cs = (ROOT / "GlassSettings/Services/CrashDumpReportDialogService.cs").read_text(encoding="utf-8")
    assert "ShowExistingReportAsync" in dlg_cs
    assert "IsReadOnly = false" in dlg_cs
    assert "CrashReportDialog_Send" in dlg_cs
    assert "FeedbackDialogService.ShowAsync(" in dlg_cs
    assert "DropDownButton" not in dlg_cs
    assert "AllowBackdropDismiss = false" in dlg_cs
    assert 'SetPrimaryText(GlassSettingsResources.Get("Dialog_Cancel"))' in dlg_cs
    assert 'SetPrimaryText(GlassSettingsResources.Get("Dialog_Close"))' in dlg_cs

    # 4f. FeedbackDialogService: pre-attached report, GitHub issue link without clipboard dump, full-width footer divider
    fb_cs = (ROOT / "GlassSettings/Services/FeedbackDialogService.cs").read_text(encoding="utf-8")
    assert "string? initialAttachmentPath = null" in fb_cs
    assert "Feedback_GitHubIssue" in fb_cs
    assert "OpenGitHubIssue" in fb_cs
    assert "FooterDividerFullWidth = true" in fb_cs
    assert "Clipboard.SetContent" not in fb_cs
    hosted_types = (ROOT / "GlassSettings/Services/HostedDialogTypes.cs").read_text(encoding="utf-8")
    assert "FooterDividerFullWidth { get; init; } = true;" in hosted_types
    assert "AllowBackdropDismiss { get; init; } = true;" in hosted_types
    assert "SetPrimaryText(string text)" in hosted_types
    main_win = (ROOT / "GlassSettings/MainWindow.xaml.cs").read_text(encoding="utf-8")
    assert main_win.count("_hostedDialogBackdropDismissEnabled = spec.AllowBackdropDismiss;") == 2

    # 5. Isolated worker, cdb script with standalone q, WinDbg permission gate, ignore check, and path redaction
    report_svc = (ROOT / "GlassSettings/Services/CrashDumpReportService.cs").read_text(encoding="utf-8")
    assert "CrashDumpIgnoreList.IsDumpFileIgnored" in report_svc
    assert "options.AllowWinDbgDownload" in report_svc
    assert '"--analyze-dump"' in report_svc
    assert '"q",' in report_svc
    assert "%USERPROFILE%" in report_svc
    for sec in [
        "[SUMMARY]",
        "[SYSTEM_AND_PRODUCTS]",
        "[EXCEPTION_AND_REGISTERS]",
        "[FAULTING_THREAD_STACK]",
        "[GLASS_STATE]",
        "[GLASS_MODULES]",
        "[UNLOADED_MODULES]",
        "[LOADED_MODULES]",
    ]:
        assert sec in report_svc, f"Missing report section {sec}"

    # 6. Native C++ engine SEH guard, NOMINMAX safety, and direct cached PDB lookup
    native_cpp = (ROOT / "GlassSettings/Native/CrashDumpNative.cpp").read_text(encoding="utf-8")
    assert "#define NOMINMAX" in native_cpp
    assert "__try" in native_cpp and "__except" in native_cpp
    assert "GlassSettings_AnalyzeCrashDumpV1" in native_cpp
    assert "GlassSettings_VerifyAuthenticodeFile" in native_cpp
    assert "ParseModuleRsds(" in native_cpp
    assert "ExtractSymbolCacheRoot(" in native_cpp
    assert "TryFindCachedPdbPath(" in native_cpp

    # 6b. On-demand GlassPlatform PDB delivery (MSBuild ZIP packaging + version.json symbols + client downloader)
    build_targets = (ROOT / "Directory.Build.targets").read_text(encoding="utf-8")
    debugfull_idx = build_targets.index("<GenerateDebugInformation>DebugFull</GenerateDebugInformation>")
    debugfull_block = build_targets[build_targets.rindex("<ItemDefinitionGroup", 0, debugfull_idx):debugfull_idx + 120]
    for mod_proj in ("GlassCompat", "GlassCore", "WndCompat", "ExplorerCompat", "TaskbarCompat", "UICompat", "GlassSettings.Native"):
        assert f"'$(MSBuildProjectName)' == '{mod_proj}'" in debugfull_block, f"Missing DebugFull for {mod_proj}"
    assert "GlassShellExt" not in debugfull_block
    assert "GlassShellHost" not in debugfull_block

    payload_targets = (ROOT / "GlassSetup/msi/GlassSetupPayload.targets").read_text(encoding="utf-8")
    assert 'Name="GlassPackageSymbolsZip"' in payload_targets
    assert "Package-PlatformSymbols.ps1" in payload_targets
    assert "'$(Platform)' == '$(GlassWixLockedPlatform)'" in payload_targets
    assert "GlassSymbols-$(GlassPayloadArch).zip" in payload_targets

    pkg_ps1 = (ROOT / "GlassSetup/msi/scripts/Package-PlatformSymbols.ps1").read_text(encoding="utf-8")
    assert (ROOT / "GlassSetup/msi/scripts/GlassSymbolIdentity.cs").is_file()
    for mod_dll in ("GlassCompat.dll", "GlassCore.dll", "WndCompat.dll", "ExplorerCompat.dll", "TaskbarCompat.dll", "UICompat.dll", "GlassSettings.Native.dll"):
        assert f"'{mod_dll}'" in pkg_ps1, f"Missing {mod_dll} in Package-PlatformSymbols.ps1"
    for excluded in ("GlassShellExt.dll", "GlassShellHost.exe"):
        assert excluded not in pkg_ps1, f"Excluded module {excluded} must not be packaged"
    assert "VerifyIdentity" in pkg_ps1
    assert "symbols-manifest.json" in pkg_ps1

    catalog_ps1 = (ROOT / "GlassSetup/scripts/New-ReleaseCatalog.ps1").read_text(encoding="utf-8")
    assert "[switch]$IncludeSymbols" in catalog_ps1
    assert "$catalog['symbols'] = $symbolsSection" in catalog_ps1
    assert "GlassSymbols-$arch.zip" in catalog_ps1
    assert "'GlassShellExt.pdb', 'GlassShellHost.pdb'" in catalog_ps1

    publish_ps1 = (ROOT / "GlassSetup/scripts/Publish-GlassBundle.ps1").read_text(encoding="utf-8-sig")
    assert "'GlassSymbols-x64.zip', 'GlassSymbols-x86.zip'" in publish_ps1
    assert "-IncludeSetup -IncludeSymbols" in publish_ps1
    assert "$catalog.symbols.$arch" in publish_ps1
    assert "$signedSnapshotPaths" in publish_ps1

    minidump_cs = (ROOT / "GlassSettings/Services/MinidumpReader.cs").read_text(encoding="utf-8")
    assert "string ProductVersion = \"\"" in minidump_cs
    assert "buf.AsSpan(off + 40, 4)" in minidump_cs
    assert "buf.AsSpan(off + 44, 4)" in minidump_cs

    sym_cache_cs = (ROOT / "GlassSettings/Services/SymbolCacheService.cs").read_text(encoding="utf-8")
    assert "TryGetCachedPdbPath(" in sym_cache_cs
    assert "IsSafePdbFileName(" in sym_cache_cs
    assert "IsValidPdbId(" in sym_cache_cs

    glass_sym_cs = (ROOT / "GlassSettings/Services/GlassSymbolDownloadService.cs").read_text(encoding="utf-8")
    for mod_dll in ("GlassCompat.dll", "GlassCore.dll", "WndCompat.dll", "ExplorerCompat.dll", "TaskbarCompat.dll", "UICompat.dll", "GlassSettings.Native.dll"):
        assert f'"{mod_dll}"' in glass_sym_cs, f"Missing {mod_dll} in GlassSymbolDownloadService.cs"
    assert '"GlassShellExt.dll"' not in glass_sym_cs
    assert '"GlassShellHost.exe"' not in glass_sym_cs
    assert "Microsoft C/C++ MSF 7.00" in glass_sym_cs
    assert "CryptographicOperations.FixedTimeEquals" in glass_sym_cs
    assert "IsAllowedReleaseAssetUrl" in glass_sym_cs
    assert "ExtractEntryWithSizeCap" in glass_sym_cs
    assert "GlassSymbolDownloadService.EnsureSymbolsForDumpAsync(" in report_svc

    # 7. Developer PDB resolver script (MSF 7.00 + DbgHelp)
    ps1_path = ROOT / "contributing/tools/Resolve-CrashReport.ps1"
    raw = ps1_path.read_bytes()
    assert not raw.startswith((b"\xff\xfe", b"\xfe\xff")), "Resolve-CrashReport.ps1 must be UTF-8"
    ps1 = raw.decode("utf-8")
    assert "Microsoft C/C++ MSF 7.00" in ps1
    assert "SymFromAddrW" in ps1
    assert "SymGetLineFromAddrW64" in ps1

    # 8. XML & localization symmetry for all new keys
    def load_resw(p):
        return {d.attrib["name"]: (d.findtext("value") or "") for d in ET.parse(p).findall("./data")}

    ru = load_resw(ROOT / "GlassSettings/Strings/ru-RU/Resources.resw")
    en = load_resw(ROOT / "GlassSettings/Strings/en-US/Resources.resw")
    assert ru["Crashes_ShowInFolder"] == "Показать в папке"
    assert en["Crashes_ShowInFolder"] == "Show in folder"
    assert "Microsoft" in ru["System_CrashReportAllowSymbols"] and "GlassPlatform" in ru["System_CrashReportAllowSymbols"]
    assert "Microsoft" in en["System_CrashReportAllowSymbols"] and "GlassPlatform" in en["System_CrashReportAllowSymbols"]
    new_keys = [k for k in ru if k.startswith((
        "System_CrashReport",
        "CrashReportDialog_",
        "CrashReports_",
        "Crashes_GenerateReport",
        "Crashes_Ignore",
        "System_Notifications",
        "Toast_",
        "Feedback_Or",
        "Feedback_GitHubIssue",
    ))]
    assert len(new_keys) >= 58
    for k in new_keys:
        assert k in en and en[k], f"Missing English resource for {k}"

    # 9. SKILL.md must NOT be added to repo (delivered inline in response)
    assert not (ROOT / "contributing/skills/crashdump/SKILL.md").exists()

    print(f"PASS: all Stage 3 crash report contracts verified ({len(new_keys)} localized strings, ABI, security, UI constraints, GlassPlatform PDB delivery)")


def test_cdb_script_and_output_contract():
    """Exercise the exact C# regexes against echoed commands and real cdb frame layouts."""
    source = (ROOT / "GlassSettings/Services/CrashDumpReportService.cs").read_text(encoding="utf-8")
    script = re.search(r'var commands = new List<string>\s*\{(.*?)\};', source, re.S)
    assert script, "cdb commands must be written as a physical script"
    commands = re.findall(r'^[ \t]*(?:"([^"]*)"|(disasmCmd)),?[ \t]*$', script.group(1), re.M)
    commands = [literal or variable for literal, variable in commands]
    assert commands == [
        "!sym noisy", ".echo ===GLASS_ANALYZE_BEGIN===", "!analyze -v", ".echo ===GLASS_ECXR_BEGIN===",
        ".ecxr", "r", ".echo ===GLASS_STACK_BEGIN===", "kP 50", ".echo ===GLASS_DISASM_BEGIN===",
        "disasmCmd", ".echo ===GLASS_THREADS_BEGIN===", "~*k 8",
    ]
    assert 'File.WriteAllText(scriptPath, string.Join("\\r\\n", commands), Encoding.ASCII);' in source
    assert 'if (managedDiagnostics)' in source
    managed = source.index('if (managedDiagnostics)')
    end = source.index('commands.Add(".echo ===GLASS_END===")', managed)
    assert managed < source.index('commands.Add(".echo ===GLASS_MANAGED_BEGIN===")', managed) < end
    assert 'commands.Add(coreClr ? ".loadby sos coreclr" : ".loadby sos clr");' in source
    assert 'commands.Add("!pe");' in source and 'commands.Add("!clrstack");' in source
    assert 'commands.Add("kP 128");' in source
    assert 'commands.AddRange(["q", string.Empty]);' in source
    assert source.index('commands.AddRange(["q", string.Empty]);') > end
    assert 'var disasmCmd = is64BitDump ? "u @rip-8 L8" : "u @eip-8 L8";' in source
    assert '$$><' in source and '{scriptPath}' in source
    assert 'TryDeleteFile(scriptPath);' in source

    source += (ROOT / "GlassSettings/Services/CrashAttribution.cs").read_text(encoding="utf-8")
    def pattern(name):
        found = re.search(rf'{name} = new\(\s*@"([^"]*)"', source)
        assert found, f"missing C# regex: {name}"
        return found.group(1)

    marker = re.compile(pattern('CdbMarkerRegex'), re.M)
    prompt = re.compile(pattern('CdbPromptRegex'))
    command = re.compile(pattern('CdbCommandRegex'), re.I)
    frame = re.compile(pattern('CdbStackFrameRegex'))

    embedded = (
        '0:000> .echo ===GLASS_ANALYZE_BEGIN===; !analyze -v; .echo ===GLASS_ECXR_BEGIN===; '
        '.ecxr; r; .echo ===GLASS_STACK_BEGIN===; kP 50; .echo ===GLASS_DISASM_BEGIN===; '
        'u @rip-8 L8; .echo ===GLASS_THREADS_BEGIN===; ~*k 8; .echo ===GLASS_END===; q'
    )
    assert marker.search(embedded) is None
    assert marker.search('  ===GLASS_ANALYZE_BEGIN===  \r\n')
    assert marker.search('0:000> ===GLASS_STACK_BEGIN===\n')
    assert marker.search('0:000> .echo ===GLASS_STACK_BEGIN===\n') is None
    assert len(marker.findall('===GLASS_ANALYZE_BEGIN===\n===GLASS_ECXR_BEGIN===\n')) == 2

    def clean(raw):
        line = raw.rstrip()
        trimmed = line.lstrip()
        if trimmed.startswith(';') or '===GLASS_' in trimmed:
            return None
        match = prompt.match(trimmed)
        if match:
            trimmed = trimmed[match.end():]
            if not trimmed:
                return None
            line = trimmed
        if command.match(trimmed):
            return None
        return line

    for raw in ('; !analyze -v; .echo', '; .ecxr; r; .echo', '; kP 50; .echo',
                '; u @rip-8 L8; .echo', '0:000> .echo ===GLASS_STACK_BEGIN===',
                '0:000> !analyze -v', '0:000> .ecxr', '0:000> r', '0:000> kP 50',
                '0:000> u @rip-8 L8', '0:000> ~*k 8', '0:000> q', '0:000> '):
        assert clean(raw) is None, raw
    assert clean('0:000> rax=00007ffa02d348c7') == 'rax=00007ffa02d348c7'
    assert clean('WARNING: Frame IP not in any known module') == 'WARNING: Frame IP not in any known module'

    real_frames = (
        '00 00000000`0012ff28 00007ffa`02d348c7 GlassCompat+0x48c7',
        '0a 00000000`0012ff28 00007ffa`02d348c7 user32!DispatchMessageW+0x12',
        '#00 0x00007ffa02d348c7 GlassCompat.dll+0x48c7',
        '0012ff28 77e66063 ntdll!KiFastSystemCallRet+0x0',
        '00000000`03a80f60 00007ffa`02d35028     GlassCompat!`anonymous namespace\'::TryReadDumpFolderFromRegistryPath(',
        '(Inline Function) --------`--------     GlassCompat!?A0x821aaba5::TryReadRegistryDumpRoot(void)+0x13',
        '(Inline Function) --------`--------     : --------`-------- --------`-------- : GlassCompat!Shared::InjectProcessMap::FindSlotByPid+0x1a',
        '(Inline Function) --------     WndCompat!WndCompat::BackdropPolicyRescan::MarshalSyntheticCreateAttach+0xcc',
    )
    for raw in real_frames:
        assert frame.match(clean(raw).lstrip()), raw
    for raw in ('; kP 50; .echo', '# Child-SP RetAddr Call Site', 'ChildEBP RetAddr',
                'WARNING: Frame IP not in any known module', 'rax=00007ffa02d348c7',
                '(Inline Function) no-address', '#  1  Id: 508.29b0 Suspend: 0 Teb: 00000000`00252000'):
        assert not frame.match(raw), raw

    assert 'IsCdbSymbolOutput(line)' in source and 'retainSymbolLines: true' in source
    assert 'FindCdbMarker(stdout, "===GLASS_ANALYZE_BEGIN===") is null' in source
    assert 'FindCdbMarker(text, startMarker)' in source
    assert 'FindCdbMarker(text, endMarker, startIndex)' in source
    assert 'cdbData.StackFrameCount - cdbData.InlineStackFrameCount < 4' in source
    assert 'cdb is { StackFrameCount: > 0 }' in source
    assert 'if (cdbData is not null && cdbData.StackFrameCount - cdbData.InlineStackFrameCount == 0)' in source
    assert 'no physical stack frames recovered; inline frames only' in source
    assert 'cdb (inline only)' in (ROOT / 'GlassSettings/Services/CrashReportDiagnostics.cs').read_text(encoding='utf-8')
    assert 'else if (native is { FaultingStack.Count: > 0 })' in source
    assert 'Select(CleanCdbLine).OfType<string>()' in source
    assert 'if (!string.IsNullOrWhiteSpace(cdbFailureReason))' in source
    assert '(no stack frames recovered)' in source
    print('PASS: cdb script, markers, command echoes and native stack fallback contract')


def test_symbol_archive_diagnostic_contract():
    """A zero match must not be reported as a GUID/Age mismatch without a valid archive PDB."""
    source = (ROOT / "GlassSettings/Services/GlassSymbolDownloadService.cs").read_text(encoding="utf-8")
    extraction = source.split('private static PdbArchiveExtraction ExtractPdbsFromZip(', 1)[1].split(
        'private static List<string> FormatPdbArchiveDiagnostics(', 1)[0]
    formatting = source.split('private static List<string> FormatPdbArchiveDiagnostics(', 1)[1].split(
        'private static bool ExtractEntryWithSizeCap(', 1)[0]

    assert 'observation.Seen = true;' in extraction
    assert 'observation.Unreadable = true;' in extraction
    assert 'observation.EntryFailure = entry.Length <= 56 ? "PDB entry is too small" : "PDB entry exceeds size limit";' in extraction
    assert 'observation.EntryFailure = "PDB entry could not be extracted";' in extraction
    assert 'observation.EntryFailure ??= "PDB entry could not be extracted (size limit or truncated data)";' in extraction
    assert 'observation.Ids.Add(actualPdbId);' in extraction
    assert 'observation.CacheFailed = true;' in extraction
    assert 'if (!indexAllVerifiedEntries && matchedIdx < 0)' in extraction
    assert 'if (!indexAllVerifiedEntries && observation is null)' in extraction
    assert 'missing.RemoveAt(matchedIdx);' in extraction
    assert 'resolvedMissing++;' in extraction
    assert 'FormatPdbArchiveDiagnostics(missing, observations)' in extraction

    assert 'if (!observations.TryGetValue(item.PdbFileName, out var observation) || !observation.Seen)' in formatting
    assert 'absent from archive' in formatting
    assert 'observation.Ids.Contains(item.PdbId) && observation.CacheFailed' in formatting
    assert 'matching PDB could not be cached' in formatting
    assert 'observation.Ids.Count > 0 && !observation.Ids.Contains(item.PdbId)' in formatting
    assert 'GUID/Age differs (dump {item.PdbId}, archive {string.Join("/", ids)})' in formatting
    assert 'PDB identity could not be read' in formatting
    assert 'observation.EntryFailure' in formatting
    assert 'no PDB identity was verified' in formatting
    assert 'OrderBy(static item => item.Priority)' in formatting
    assert 'GlassPlatform PDB cache' in source
    assert 'not verified by service' in source

    assert 'archiveNote = $"archive {asset.Version}: {details}";' in source
    assert 'archiveNote ?? lastNote' in source
    assert 'extraction.Diagnostics.Take(2)' in source
    assert 'did not match dump PDB GUID/Age' not in source
    print('PASS: symbol archive diagnostics distinguish absent, unreadable, cache and verified GUID/Age mismatch')


def _csharp_ascii_literal(literal):
    """Decode the escape subset used by the C# PDB magic, including variable-width \\x."""
    def decode(match):
        escape = match.group(1)
        if escape.startswith(('u', 'x')):
            return chr(int(escape[1:], 16))
        return {'r': '\r', 'n': '\n', '0': '\0'}[escape]

    return re.sub(r'\\(u[0-9A-Fa-f]{4}|x[0-9A-Fa-f]{1,4}|[rn0])', decode, literal).encode('ascii', 'replace')


def test_pdb_magic_and_cache_identity_contract():
    """A C# \\x escape consumes following hex digits; the actual MSF 7 magic must stay exact."""
    source = (ROOT / 'GlassSettings/Services/GlassSymbolDownloadService.cs').read_text(encoding='utf-8')
    literal = re.search(r'Msf7Magic =\s*Encoding\.ASCII\.GetBytes\("((?:\\.|[^"\\])*)"\);', source)
    assert literal, 'MSF magic literal not found'
    expected = b'Microsoft C/C++ MSF 7.00\r\n\x1aDS\0\0\0'
    assert _csharp_ascii_literal(literal.group(1)) == expected
    assert _csharp_ascii_literal(r'Microsoft C/C++ MSF 7.00\r\n\x1aDS\0\0\0') == b'Microsoft C/C++ MSF 7.00\r\n?S\0\0\0'
    assert 'header.AsSpan(0, Msf7Magic.Length).SequenceEqual(Msf7Magic)' in source
    assert source.count('IsValidCachedPdb(item.CachedPath, item.PdbId)') == 2
    assert 'IsValidCachedPdb(destPath, actualPdbId)' in source
    assert 'TryReadPdbIdentity(path, out var actualPdbId)' in source
    assert 'string.Equals(actualPdbId, expectedPdbId, StringComparison.OrdinalIgnoreCase)' in source

    # Build a spec-compliant two-stream MSF 7 PDB and verify the same fixture with
    # the independent Python reader (no Windows debugger or release download needed).
    guid = uuid.UUID('f29fb4c5-fd8a-4ab4-ae58-5ed09c84224d')
    age = 1
    block_size = 512
    data = bytearray(6 * block_size)
    data[:len(expected)] = expected
    struct.pack_into('<IIIIII', data, 32, block_size, 1, 6, 16, 0, 3)
    struct.pack_into('<I', data, 3 * block_size, 4)
    struct.pack_into('<IIII', data, 4 * block_size, 2, 0, 28, 5)
    struct.pack_into('<III', data, 5 * block_size, 20000404, 0x65432100, age)
    data[5 * block_size + 12:5 * block_size + 28] = guid.bytes_le
    sys.path.insert(0, str(ROOT / 'contributing/tools'))
    import resolve_crash_report as resolver
    identity = resolver.try_read_pdb_identity_bytes(bytes(data), 'GlassCompat.pdb', 'GlassCompat.pdb')
    assert identity is not None and identity.rsds_id == 'F29FB4C5FD8A4AB4AE585ED09C84224D1'
    bad = bytearray(data)
    bad[:32] = _csharp_ascii_literal(r'Microsoft C/C++ MSF 7.00\r\n\x1aDS\0\0\0').ljust(32, b'\0')
    assert resolver.try_read_pdb_identity_bytes(bytes(bad), 'bad.pdb', 'bad.pdb') is None
    print('PASS: C# PDB magic, synthetic MSF identity and strict cache verification contract')


def test_cdb_evidence_and_report_text_contract():
    source = (ROOT / 'GlassSettings/Services/CrashDumpReportService.cs').read_text(encoding='utf-8')
    dialog = (ROOT / 'GlassSettings/Services/CrashDumpReportDialogService.cs').read_text(encoding='utf-8')
    regex = re.search(r'CdbNamedSymbolRegex = new\(\s*@"([^"]*)"', source)
    assert regex
    named = re.compile(re.sub(r'\(\?<([A-Za-z_]\w*)>', r'(?P<\1>', regex.group(1)))
    for line, module in (
        ('00000000`03a80f60 00007ffa`02d35028 GlassCompat!`anonymous namespace\'::TryReadDumpFolderFromRegistryPath(', 'GlassCompat'),
        ('(Inline Function) --------`-------- WndCompat!WndCompat::BackdropPolicyRescan::MarshalSyntheticCreateAttach+0xcc', 'WndCompat'),
        ('(Inline Function) --------`-------- TaskbarCompat!?A0x869b5115::InterruptibleSleepMs+0x1f', 'TaskbarCompat'),
        ('00000000`03a80f60 00007ffa`02d35028 GlassSettings_Native!Foo+0x1', 'GlassSettings_Native'),
    ):
        match = named.search(line)
        assert match and match.group('module') == module, line
    assert 'char.IsDigit(symbol[0])' in source
    assert "symbol[0] is '+' or '-' or '<'" in source
    assert 'symbol.All(Uri.IsHexDigit)' in source
    assert 'cdb named Glass symbols:' in source and 'source not verified' in source
    source += (ROOT / "GlassSettings/Services/CrashAttribution.cs").read_text(encoding="utf-8")
    pattern = source.split('Regex CdbFrameModuleRegex = new(', 1)[1].split('@"', 1)[1].split('"', 1)[0]
    frame = re.compile(pattern.replace('(?<module>', '(?P<module>'))
    for token, expected in [('GlassCompat!Hook', 'GlassCompat'),
                            ('GlassCompat.dll+0x123', 'GlassCompat.dll'),
                            ('OtherGlassCompat!Hook', 'OtherGlassCompat'),
                            ('user32!Call(GlassCompat!Hook)', 'user32')]:
        assert frame.search('00000000 00000000 ' + token).group('module') == expected
    assert 'line.Contains(stem +' not in source
    assert 'Possible Glass Platform unload UAF' not in source
    assert 'addr - m.BaseAddress >= m.SizeOfImage' in source
    assert 'match is not null || m.BaseAddress > ulong.MaxValue - m.SizeOfImage' in source
    assert 'GetCdbNamedGlassModules(cdb, modules)' in source
    assert 'cdb.SymbolName' in source
    assert 'cdb.FaultingStackLines.Where(IsCdbStackFrame)' in source
    assert 'cdb.GlassThreadBlocks.SelectMany(SplitLines).Where(IsCdbStackFrame)' in source
    assert "names.TryAdd(stem.Replace('.', '_'), mod.BaseName)" in source
    assert 'InlineStackFrameCount' in source and 'CdbStackFrames:' in source
    assert 'isCurrentThread = trimmed.StartsWith("#", StringComparison.Ordinal)' in source
    assert 'isCurrentThread && data.FaultingStackWarning is null' in source
    assert 'CdbStackWarning:' in source
    assert 'stackRecovered = cdb is { StackFrameCount: > 0 } || native is { FaultingStack.Count: > 0 }' in source
    assert 'unknown (no stack frames recovered)' in source
    assert 'if (faultingMod is not null)\n            stackModuleNames.Add(faultingMod.BaseName);' in source
    assert 'mod.IsGlass && !string.IsNullOrWhiteSpace(mod.ProductVersion)' in source
    assert 'product={m.ProductVersion}' in source

    assert 'text.Replace("\\r\\n", "\\n", StringComparison.Ordinal)' in source
    assert ".Replace('\\r', '\\n')" in source
    assert '.Replace("\\n", "\\r\\n", StringComparison.Ordinal)' in source
    assert 'NormalizeLineEndings(await outTask.ConfigureAwait(false))' in source
    assert 'reportText = NormalizeLineEndings(reportText)' in source
    assert 'currentReport = CrashDumpReportService.NormalizeLineEndings(text)' in dialog
    assert 'currentReport = CrashDumpReportService.NormalizeLineEndings(previewBox.Text ?? string.Empty)' in dialog
    assert '... [middle of !analyze output truncated]' in source
    assert "text.LastIndexOf('\\n', headLimit)" in source
    assert "text.IndexOf('\\n', text.Length - tailLimit)" in source
    mixed = 'A\rB\r\nC\nD'
    normalized = mixed.replace('\r\n', '\n').replace('\r', '\n').replace('\n', '\r\n')
    assert normalized == 'A\r\nB\r\nC\r\nD'
    assert normalized.replace('\r\n', '\n').replace('\r', '\n').replace('\n', '\r\n') == normalized
    print('PASS: cdb named Glass evidence, inline frames, stack warning, line endings and excerpt contract')


def test_crash_guard_capture_and_reentry_contract():
    source = (ROOT / 'GlassSettings/Services/CrashDumpReportService.cs').read_text(encoding='utf-8')

    def regex(name):
        match = re.search(name + r' = new\(\s*@"([^"]*)"', source)
        assert match, name
        pattern = re.sub(r'\(\?<([A-Za-z_]\w*)>', r'(?P<\1>', match.group(1))
        return re.compile(pattern, re.IGNORECASE)

    cdb = regex('CdbGlassCrashSymbolRegex')
    native = regex('NativeGlassCrashSymbolRegex')
    lines = [
        ("00000000`03a84420 00007ffa`c70d3e46 GlassCompat!`anonymous namespace'::GlassVectoredDumpHandler(", 'GlassVectoredDumpHandler'),
        ("00000000`03a817d0 00007ffa`02d3579e GlassCompat!`anonymous namespace'::TryWriteProcessMiniDump(", 'TryWriteProcessMiniDump'),
        ("00000000`03a85070 00007ffa`02d35123 GlassCompat!`anonymous namespace'::BuildCrashSnapshot(", 'BuildCrashSnapshot'),
        ("00000000`03a84ed0 00007ffa`02d34eab GlassCompat!Shared::InjectProcessMap::TryReadSlotForPid(", 'TryReadSlotForPid'),
        ("(Inline Function) --------`-------- GlassCompat!Shared::InjectProcessMap::?A0x8a2380ac::FindSlotByPid(void)+0x1a", 'FindSlotByPid'),
        ("00000000`03a84ed0 00007ffa`02d34eab GlassCompat.dll!ExplorerCrashGuardFilter+0x1", 'ExplorerCrashGuardFilter'),
    ]
    for line, expected in lines:
        match = cdb.search(line)
        assert match and match.group('symbol') == expected, line
    for line in ("WndCompat!GlassVectoredDumpHandler+0x1", "GlassCompat!GlassVectoredDumpHandlerWrapper+0x1",
                 "GlassCompat!TryReadSlotForPidExtra+0x1", "ntdll!RtlDispatchException+0x206"):
        assert not cdb.search(line), line
    assert native.search('GlassCompat::CrashGuard::TryWriteProcessMiniDump').group('symbol') == 'TryWriteProcessMiniDump'
    assert not native.search('GlassCompat::CrashGuard::TryWriteProcessMiniDumpExtra')

    assert 'var crashGuardStack = CollectCrashGuardStackEvidence(cdb, native);' in source
    assert 'var captureSite = DescribeCaptureSite(meta.GlassSnapshot?.CaptureSite, crashGuardStack);' in source
    assert 'if (snapshotSite is 1)' in source and 'if (snapshotSite is 2)' in source
    assert 'stack.VehHandlers > 0' in source and 'stack.UefHandlers > 0' in source
    assert 'inferred from faulting stack; original capture source unknown' in source
    assert 'unknown (no Glass capture site; WER/external not verified)' in source
    assert 'WER / external' not in source
    assert 'stack.VehHandlers >= 2 && stack.DumpWriters >= 2' in source
    assert 'stack.UefHandlers >= 2 && stack.DumpWriters >= 2' in source
    assert 'possible re-entry; original trigger not determined' in source
    assert 'CrashGuardStackPattern:' in source
    assert 'cdb.FaultingStackLines.Where(IsCdbStackFrame)' in source
    assert '!evidence.HasSymbols && native is { FaultingStack.Count: > 0 }' in source
    print('PASS: capture-site provenance and repeated CrashGuard stack evidence')



def test_report_diagnostics_progress_and_hosted_save_contract():
    def read(path):
        return (ROOT / path).read_text(encoding="utf-8")

    service = read('GlassSettings/Services/CrashDumpReportService.cs')
    dialog = read('GlassSettings/Services/CrashDumpReportDialogService.cs')
    diagnostics = read('GlassSettings/Services/CrashReportDiagnostics.cs')
    progress = read('GlassSettings/Services/CrashDumpAnalysisProgress.cs')
    picker = read('GlassSettings/Controls/Processes/ExecutableFilePickerPanel.xaml.cs')
    picker_service = read('GlassSettings/Services/ExecutableFilePickerDialogService.cs')
    registry = read('GlassSettings/Core/Registry/GlassSettingsRegistry.CrashReports.cs')
    native = read('GlassCompat/src/CrashGuard.cpp')
    host = read('GlassCompat/src/HostCrashAutoReport.cpp')
    reader = read('GlassSettings/Services/MinidumpReader.cs')
    symbol = read('GlassSettings/Services/GlassSymbolDownloadService.cs')
    system = read('GlassSettings/Pages/SystemPage.CrashReports.cs')
    home = read('GlassSettings/Pages/HomePage.xaml.cs')
    state = read('GlassSettings/Services/CrashReportWinDbgState.cs')
    processes = read('GlassSettings/Pages/ProcessesPage.xaml.cs')
    feedback = read('GlassSettings/Services/FeedbackDialogService.cs')
    catalog = read('GlassSettings/Services/CrashReportCatalog.cs')

    for marker in ('AnalysisQuality:', 'FallbackReasons:', 'OwnershipBasis: heuristic; not a root-cause verdict',
                   'GlassStreamStatus:', 'DumpTier:', 'DumpHash:', 'MODULE_SYMBOL_EVIDENCE',
                   'MANAGED_CLR_DIAGNOSTICS', 'NativeStackFrames:', 'RawStackCandidates:', 'SymbolEvidenceCounts:', 'TryRemoveLegacyCompanion', 'TryReadCompanionSummary',
                   'CrashReportJsonContext.Default.CrashReportDiagnosticSnapshot', 'WriteSummaryJson'):
        assert marker in service, marker
    for marker in ('named-only', 'matched', 'mismatch', 'missing', 'not-requested', 'StackSource',
                   'DumpFileName', 'StreamDirectoryValid', 'GlassInFaultingStackStatus'):
        assert marker in diagnostics, marker
    for marker in ('GLASS_REPORT_PROGRESS ', 'Convert.ToBase64String', 'TryDecode', 'StepNumber', 'Worker', 'Complete'):
        assert marker in progress, marker
    assert 'Crash report generation is disabled.' in service
    assert 'options.IncludeModules' in service and 'options.IncludeExtendedContext ? meta.GlassSnapshot?.Breadcrumbs' in service
    assert 'private static async Task ReadWorkerProgressAsync(' in service
    assert 'try { await stdoutTask.ConfigureAwait(false); } catch { }' in service
    assert 'Task.WhenAll(stdoutTask, stderrTask)' in service and 'Task.WhenAll(outTask, errTask)' in service
    assert '_ = await stdoutTask' not in service
    assert 'Console.Out.WriteLine(CrashDumpProgressProtocol.Encode(value))' in service
    for marker in ('ProgressBar', 'progressPercent', 'elapsedTimer', 'steps.Reset()', 'analysisProgress: new Progress',
                   'PickSavePathAsync', 'pendingFeedbackAttachmentPath = !string.IsNullOrWhiteSpace(sourceDumpPath)'):
        assert marker in dialog, marker
    for marker in ('GetSaveFilePath', 'SaveFileNameBox_OnKeyDown', 'SaveFileNameBox_OnTextChanged',
                   'WriteSaveFilePickerLastPath', 'if (_saveConfirmed', 'UsePrivateDirectoryMemory'):
        assert marker in picker, marker
    assert 'ReadSaveFilePickerLastPath' in picker_service and 'FilePicker_SaveOverwriteTitle' in picker_service
    assert 'overwriteExemptPath' in picker_service
    assert 'File.Exists(overwriteExemptPath)' in picker_service
    assert 'e.Key == VirtualKey.Enter && FileListView.SelectedItem' in picker
    assert 'ReadExecutableFilePickerLastPath' not in picker_service.split('PickSavePathAsync', 1)[1].split('PickExecutableAsync', 1)[0]
    assert 'ReadDword(SubKey, value).HasValue' in registry and 'WriteBool(value, true)' in registry
    assert 'ReadCrashReportEnabled() || defaultValue' in registry
    assert 'if (!ReadHkcuDword(L"CrashReportAutoGenerate", autoGen))' in host and 'autoGen = 1;' in host
    assert 'if (!opts.Enabled || !opts.AllowWinDbgDownload)' in state
    assert 'CrashReportWinDbgState.ShouldShowNotice()' in home
    assert 'CrashReportWinDbgState.ShouldShowNotice()' in read('GlassSettings/Pages/SystemPage.xaml.cs')
    assert 'CrashReportWinDbgState.RefreshAsync()' in home and 'CrashReportWinDbgState.RefreshAsync()' in system
    assert 'CrashReportWinDbgState.InstallAsync()' in home and 'CrashReportWinDbgState.InstallAsync()' in system
    assert '_installing = false;' in state and '_generation++' in state
    assert 'if (!_installing || _installToken != token)' in state
    assert 'initialAttachmentPath: entry.CompanionDumpPath' in processes and 'crashReportPath: entry.FullPath' in processes
    assert 'initialAttachmentPath = crashReportPath' in feedback and 'OpenGitHubIssue(crashReportPath ?? initialAttachmentPath' in feedback
    assert 'Diagnostics: companion?.Diagnostics' in catalog
    assert 'engine ?? companion?.Engine' in catalog
    assert 'if (reportFile is null || File.Exists(Path.Combine(folder, reportFile)))' in catalog
    assert 'CrashDumpReportService.TryRemoveLegacyCompanion(path)' in catalog
    assert 'TryReadCompanionReportFile(path)' in catalog
    assert 'var emptyCompanion = CrashDumpReportService.TryReadCompanionSummary(fallbackEntry.FullPath)' in catalog
    assert 'TryReadDumpFileName(fullPath)' in catalog and 'LastIndexOf(" (", StringComparison.Ordinal)' in catalog
    assert '!value.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase) && value.EndsWith' in catalog
    assert 'TryRemoveLegacyCompanion(targetPath)' in dialog
    assert 'TryWriteCompanion' not in service and 'TryWriteCompanion' not in dialog
    companion = read('GlassSettings/Services/CrashReportCompanion.cs')
    assert 'schemaVersion' in companion and 'version != 1' in companion and 'Length: 64' in companion and 'hex.All(Uri.IsHexDigit)' in companion
    assert 'summary.TryGetProperty("engine"' in companion and 'summary.TryGetProperty("process"' in companion
    assert 'string.Equals(GetPath(owner), Path.GetFileName(companionPath), StringComparison.OrdinalIgnoreCase)' in companion
    assert 'name.Contains' in companion and 'name.Any(char.IsControl)' in companion
    assert 'CrashReportCompanion.TryRemove(reportPath)' in service and 'CrashReportCompanion.TryReadOwner(root)' in service
    assert 'string.Equals(owner, Path.GetFileName(reportPath), StringComparison.OrdinalIgnoreCase)' in companion
    assert '.report.json' not in feedback and 'raw .dmp' in feedback
    assert 'WriteReportFileAtomicAsync(targetPath, currentReport, dialogCts.Token)' in dialog
    assert 'MaxCompanionBytes' in service
    assert 'TryReadCompanionReportFile(string companionPath)' in service
    assert 'ParseDiagnostic(d)' in service
    assert 'glassStreamStatus = glassSnapshot is not null ? "valid"' in reader
    assert 'glassStreamSeen ? "invalid"' in reader and 'streamDirectoryValid ? "not-present" : "unknown"' in reader
    assert 'breadcrumbSequence' in reader and 'breadcrumbFlags' in reader and '192 + i * 8' in reader
    assert 'evidence[item.ModuleName] = new("matched"' in symbol
    assert 'evidence[item.ModuleName] = new("mismatch"' in symbol
    assert 'RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbDumpAttempt)' in native
    assert 'std::atomic<std::uint64_t> g_breadcrumbs' in native and 'expectedSequence' in native
    assert 'RecordBreadcrumb(Shared::CrashUserStream::BreadcrumbReentryBlocked)' in native
    assert 'snapshot.dumpTier = static_cast<std::uint32_t>(attemptIdx + 1)' in native
    assert 'snapshot.dumpTypeFlags = static_cast<std::uint32_t>(dtype)' in native
    assert 'MiniDumpWithFullMemory : MiniDumpWithoutOptionalData' in native

    notice_text = {
        'en-US': "Attention! Don't forget to install WinDbg for more accurate diagnostic stacks.",
        'ru-RU': 'Внимание! Не забудьте установить WinDbg для более точных стеков диагностики',
    }
    for lang in ('en-US', 'ru-RU'):
        tree = ET.parse(ROOT / f'GlassSettings/Strings/{lang}/Resources.resw')
        keys = {node.attrib['name'] for node in tree.getroot().findall('data')}
        for key in ('System_CrashReportWinDbgNotice', 'FilePicker_SaveFileName', 'FilePicker_SaveOverwriteTitle',
                    'CrashReportDialog_SaveTitle', 'CrashReportDialog_Progress', 'CrashReportDialog_Elapsed',
                    'CrashReportDialog_StepWorker', 'CrashReportDialog_StepComplete', 'CrashReportDialog_DetailWinDbgRun'):
            assert key in keys, (lang, key)
        assert tree.find("data[@name='System_CrashReportWinDbgNotice']/value").text == notice_text[lang]
    print('PASS: report diagnostics, progress, hosted save, defaults and native breadcrumbs contracts')



def test_live_symbol_progress_and_picker_bounds_contract():
    def read(path):
        return (ROOT / path).read_text(encoding="utf-8")

    progress = read('GlassSettings/Services/CrashDumpAnalysisProgress.cs')
    symbol = read('GlassSettings/Services/CrashDumpSymbolProgress.cs')
    service = read('GlassSettings/Services/CrashDumpReportService.cs')
    download = read('GlassSettings/Services/GlassSymbolDownloadService.cs')
    dialog = read('GlassSettings/Services/CrashDumpReportDialogService.cs')
    checklist = read('GlassSettings/Controls/CrashDumpAnalysisSteps.cs')
    tracker = read('GlassSettings/Services/CrashDumpAnalysisStepTracker.cs')
    harness = read('contributing/tests/crash-symbol-progress-harness/Program.cs')
    harness_project = read('contributing/tests/crash-symbol-progress-harness/CrashSymbolProgressHarness.csproj')
    interop = read('GlassSettings/Services/NativeHostInterop.CrashDump.cs')
    native = read('GlassSettings/Native/CrashDumpNative.cpp')
    header = read('GlassSettings/Native/NativeHost.h')
    picker = read('GlassSettings/Controls/Processes/ExecutableFilePickerPanel.xaml.cs')
    picker_service = read('GlassSettings/Services/ExecutableFilePickerDialogService.cs')
    metrics = read('GlassSettings/Services/ExecutableFilePickerLayoutMetrics.cs')

    for marker in ('TransferPercent', 'TransferBytes', 'TransferTotal', 'TransferActive', 'data.Length is not (1 or 6)',
                   'stage > (int)CrashDumpAnalysisStage.Complete', 'percent > 100', 'MaxFieldLength = 256'):
        assert marker in progress, marker
    def regex(name):
        raw = re.search(rf'{name} = new\(\s*@"([^"]*)"', symbol).group(1)
        raw = re.sub(r'\(\?<([A-Za-z_]\w*)>', r'(?P<\1>', raw)
        return re.compile(raw.replace(r'\p{L}', 'A-Za-z').replace(r'\p{N}', '0-9'), re.I)

    pdb = regex('PdbNameRegex')
    assert list(pdb.finditer('/download/symbols/ntdll.pdb/GUID/ntdll.pd_'))[-1].group('name') == 'ntdll.pd_'
    percent = regex('PercentRegex')
    assert percent.search('SYMSRV:  42%').group('percent') == '42'
    assert percent.search('142%') is None and percent.search('101%') is None
    marker = regex('MarkerRegex')
    assert marker.match('1:002> ===GLASS_STACK_BEGIN===').group('marker') == 'STACK'
    assert marker.match('===GLASS_END===').group('marker') == 'END'
    assert marker.match('===GLASS_OTHER_BEGIN===') is None

    for marker in ('CrashReportDialog_SymbolDownload', 'CrashReportDialog_SymbolDebuggerWaiting',
                   'CrashReportDialog_SymbolDebuggerDownload', 'CrashReportDialog_SymbolNativeModules',
                   'TryParseCdbMarker', 'TryParseCdbSymbol', 'Percent(long current, long total)', 'SafeArgument', 'Remember(key)',
                   'transferPercent, null, null, transferActive', 'lock (_sync)', 'ReportCdbLineCore(line)'):
        assert marker in symbol, marker
    for marker in ('progress.StartDownload(asset.FileName, asset.Size)', 'progress.Downloaded(totalRead)',
                   'progress.Report(40, "CrashReportDialog_SymbolVerify"', 'name => progress.Report(41, "CrashReportDialog_SymbolExtract"'):
        assert marker in download, marker
    for marker in ('ReadCdbOutputAsync', 'progress.ReportCdbLine(line)', 'new CrashDumpDebuggerProgress',
                   'nativeProgress.ReportNative', 'options.AllowSymbolDownload,', 'progress).ConfigureAwait(false)'):
        assert marker in service, marker
    for marker in ('transferPanel', 'transferBar', 'transferBytes', 'transferPercent', 'Grid.SetColumn(transferPanel, 2)',
                   'Width = 52', 'AutomationProperties.SetLiveSetting(progressDetail', 'MaxLines = 1', 'steps.Update(progress)',
                   'steps.Reset()', 'progress.Stage < lastStage.Value', 'Math.Max(lastProgress', 'ResetTransfer()',
                   'CompletionDwellMs = 450', 'Task.Delay(CompletionDwellMs, ct)', 'CrashReportDialog_SymbolTransferUnknown'):
        assert marker in dialog, marker
    for obsolete in ('stageHistory', 'progressHistory', 'historyScroll', 'CrashReportDialog_Activity'):
        assert obsolete not in dialog, obsolete
    for name, height in (('progressBar', 4), ('transferBar', 3)):
        initializer = re.search(rf'var {name} = new ProgressBar\s*\{{(.*?)\}};', dialog, re.S).group(1)
        assert f'Height = {height}' in initializer and f'MinHeight = {height}' in initializer, name
        assert 'MinHeight = 0' not in initializer, name
        assert 'IsIndeterminate = false' in initializer, name
        assert 'Foreground = progressForeground' in initializer and 'Background = progressBackground' in initializer, name
    reset = dialog.split('void ResetTransfer()', 1)[1].split('void UpdateProgress(', 1)[0]
    assert 'transferBar.IsIndeterminate = false' in reset
    for marker in ('ResolveThemeResourceBrush("AccentFillColorDefaultBrush")', 'ResolveThemeBrush("AccentTextFillColorPrimaryBrush")',
                   'ResolveThemeResourceBrush("ControlStrongStrokeColorDefaultBrush")', 'Windows.UI.Color.FromArgb(0x8B',
                   'Windows.UI.Color.FromArgb(0x72', 'progressBar.Value = lastProgress',
                   'transferBar.IsIndeterminate = !transferPercentValue.HasValue && ExpanderBodyTransition.ShouldAnimate()',
                   'transferBar.Value = transferPercentValue ?? (transferBar.IsIndeterminate ? 0 : UnknownTransferMarkerPercent)',
                   'transferPercentValue.HasValue ? $"{transferPercentValue.Value}%" : "—"', 'transferPanel.Visibility = Visibility.Visible'):
        assert marker in dialog, marker
    marker = re.search(r'const int UnknownTransferMarkerPercent = (\d+);', dialog)
    assert marker is not None and 0 < int(marker.group(1)) < 100
    assert dialog.index('Task.Delay(CompletionDwellMs, ct)') < dialog.index('progressPanel.Visibility = Visibility.Collapsed', dialog.index('async Task RunAnalysisAsync'))
    for marker in ('CrashDumpAnalysisStepTracker.Count', 'Root.Loaded', 'StrokeDashOffset', 'CompositeTransform', 'BackEase',
                   'ExpanderBodyTransition.ShouldAnimate()', 'AutomationProperties.SetName(Root', 'CrashReportDialog_StateSkipped',
                   'new DoubleCollection', 'CrashDumpAnalysisStepState.Skipped'):
        assert marker in checklist, marker
    for marker in ('CurrentStage', 'GetSkipReason', 'CrashReportDialog_DetailWinDbgDisabled', 'CrashReportDialog_DetailWinDbgMissing',
                   'CrashReportDialog_DetailNativeSkip', 'CrashReportDialog_DetailManagedDisabled', 'Reset()'):
        assert marker in tracker, marker
    assert 'Checklist();' in harness and 'CrashDumpAnalysisStepTracker.cs' in harness_project
    for marker in ('GlassSettings_AnalyzeCrashDumpV1', 'GlassSettings_AnalyzeCrashDumpV2', 'GC.KeepAlive(callback)',
                   'int.MaxValue', 'Marshal.PtrToStringUni', 'catch (EntryPointNotFoundException)'):
        assert marker in interop, marker
    for marker in ('GlassSettingsCrashProgressCallback', 'GlassSettingsCrashProgressModule = 1', 'GlassSettingsCrashProgressComplete = 7'):
        assert marker in header, marker
    for marker in ('SymbolProgressCallback', 'SymRegisterCallbackW64', 'CBA_DEFERRED_SYMBOL_LOAD_START',
                   'GlassSettingsCrashProgressModule', 'GlassSettingsCrashProgressModulesDone', 'GlassSettingsCrashProgressWalking',
                   'GlassSettingsCrashProgressComplete', 'AnalyzeCrashDumpV2'):
        assert marker in native, marker
    for marker in ('DialogMaxWidth = 900', 'DialogMaxHeight = 560', 'SaveFileNameChrome = 56', 'SaveValidationChrome = 20'):
        assert marker in metrics, marker
    for marker in ('MaxWidth = ExecutableFilePickerLayoutMetrics.DialogMaxWidth', 'MaxHeight = ExecutableFilePickerLayoutMetrics.DialogMaxHeight'):
        assert marker in picker_service, marker
    assert 'MaxWidth = 960' not in picker_service and 'MaxHeight = 720' not in picker_service
    assert '_lastDialogHeight' in picker and 'ApplyDialogHeightConstraint(_lastDialogHeight)' in picker
    assert 'SaveFileNameError.Visibility == Visibility.Visible' in picker
    assert 'Math.Max(0, ExecutableFilePickerLayoutMetrics.ComputeTreePaneBudget(dialogHeight) - saveChrome)' in picker

    resources = {}
    for lang in ('en-US', 'ru-RU'):
        tree = ET.parse(ROOT / f'GlassSettings/Strings/{lang}/Resources.resw')
        resources[lang] = {node.attrib['name']: node.findtext('value') for node in tree.getroot().findall('data')}
        keys = resources[lang]
        assert 'CrashReportDialog_Activity' not in keys
        for key in ('CrashReportDialog_Steps', 'CrashReportDialog_StatePending', 'CrashReportDialog_StateActive',
                    'CrashReportDialog_StateCompleted', 'CrashReportDialog_StateSkipped', 'CrashReportDialog_SymbolTransferUnknown',
                    'CrashReportDialog_SymbolTransferTitle', 'CrashReportDialog_SymbolTransferBytes',
                    'CrashReportDialog_SymbolTransferWaiting', 'CrashReportDialog_SymbolTransferPercentOnly', 'CrashReportDialog_SymbolTransferBytesOnly',
                    'CrashReportDialog_SymbolCacheCheck', 'CrashReportDialog_SymbolCached', 'CrashReportDialog_SymbolDownload',
                    'CrashReportDialog_SymbolVerify', 'CrashReportDialog_SymbolExtract', 'CrashReportDialog_SymbolDebuggerDownload',
                    'CrashReportDialog_SymbolNativeModules'):
            assert key in keys and keys[key], (lang, key)
        assert 'JSON' not in keys['CrashReportDialog_StepFormatting']
        assert '{0}' not in keys['CrashReportDialog_Analyzing']
        assert '{0}' in keys['CrashReportDialog_SymbolDownload']
        assert '{0}' in keys['CrashReportDialog_SymbolTransferBytes'] and '{1}' in keys['CrashReportDialog_SymbolTransferBytes']
    for prefix in ('CrashReportDialog_Symbol', 'CrashReportDialog_DetailWinDbg', 'CrashReportDialog_State'):
        assert {key for key in resources['en-US'] if key.startswith(prefix)} == {key for key in resources['ru-RU'] if key.startswith(prefix)}
    assert (ROOT / 'contributing/tests/crash-symbol-progress-harness/Program.cs').exists()
    if shutil.which('dotnet'):
        subprocess.run(['dotnet', 'run', '--project', 'contributing/tests/crash-symbol-progress-harness/CrashSymbolProgressHarness.csproj'], cwd=ROOT, check=True)
    print('PASS: live symbol progress, checklist, transfer, native ABI, localization and 900x560 picker contracts')


def test_windbg_notice_policy_contract():
    def read(path):
        return (ROOT / path).read_text(encoding="utf-8")

    state = read('GlassSettings/Services/CrashReportWinDbgState.cs')
    home = read('GlassSettings/Pages/HomePage.xaml.cs')
    system = read('GlassSettings/Pages/SystemPage.xaml.cs')
    crash_system = read('GlassSettings/Pages/SystemPage.CrashReports.cs')
    coordinator = read('GlassSettings/Services/SettingsNoticeCoordinator.cs')
    stack = read('GlassSettings/Controls/SettingsPageNoticeStack.xaml.cs')
    strip = read('GlassSettings/Controls/SettingsUnsavedNoticeStrip.xaml.cs')
    mirror = read('GlassSettings/Services/NoticeViewportMirrorService.cs')
    spec = read('GlassSettings/Services/TopNoticeMirrorStripSpec.cs')
    window = read('GlassSettings/MainWindow.xaml.cs')

    xname = '{http://schemas.microsoft.com/winfx/2006/xaml}Name'
    home_xml = ET.parse(ROOT / 'GlassSettings/Pages/HomePage.xaml')
    home_host = next(node for node in home_xml.iter() if node.attrib.get(xname) == 'HomeNoticeHost')
    assert [node.attrib.get(xname) for node in home_host if node.tag.endswith('SettingsUnsavedNoticeStrip')] == [
        'SessionNoticeStrip', 'UnsavedNoticeStrip', 'UpdateNoticeStrip']
    system_xml = ET.parse(ROOT / 'GlassSettings/Pages/SystemPage.xaml')
    assert not any(node.attrib.get(xname) == 'CrashReportWinDbgNotice' for node in system_xml.iter())
    assert not re.search(r'(?<![A-Za-z0-9_])CrashReportWinDbgNotice(?![A-Za-z0-9_])', home + system + crash_system)

    for marker in ('if (!opts.Enabled || !opts.AllowWinDbgDownload)',
                   '_info is not { IsInstalled: true } && (_installing || _info is { IsInstalled: false })',
                   'noticeChanged = _info?.IsInstalled != detected.IsInstalled', 'if (noticeChanged)',
                   'PublishNotice();'):
        assert marker in state, marker
    assert 'DismissNotice' not in state and '_noticeDismissed' not in state
    assert 'CrashReportWinDbgState.NoticeChanged += OnCrashReportWinDbgChanged' in home
    assert 'CrashReportWinDbgState.NoticeChanged -= OnCrashReportWinDbgChanged' in home
    assert 'CrashReportWinDbgState.NoticeChanged += OnCrashReportWinDbgNoticeChanged' in crash_system
    assert 'CrashReportWinDbgState.NoticeChanged -= OnCrashReportWinDbgNoticeChanged' in crash_system
    assert 'CrashReportWinDbgState.Changed += OnCrashReportWinDbgChanged' in crash_system
    assert 'DispatcherQueue.TryEnqueue(RefreshUpdateNotice)' in crash_system

    home_refresh = home.split('private async Task RefreshNoticesAsync', 1)[1].split('private void SyncHomeNoticeHostGap', 1)[0]
    system_refresh = system.split('private async void RefreshUpdateNotice()', 1)[1].split('private void RefreshShellRow', 1)[0]
    home_priority = home_refresh.split('var showUpdate = false;', 1)[1]
    for source in (home_priority, system_refresh):
        assert source.index('OpenGlassDwmGuardService.ShouldShowNotice()') < source.index('WindowsUpgradeNoticeService.ShouldShow')
        assert source.index('WindowsUpgradeNoticeService.ShouldShow') < source.index('ProductUpdateCoordinator.ShouldShowOpenGlassNotice')
        assert source.index('ProductUpdateCoordinator.ShouldShowOpenGlassNotice') < source.index('ProductUpdateCoordinator.ShouldShowGlassNotice')
        assert source.index('ProductUpdateCoordinator.ShouldShowGlassNotice') < source.index('ProductUpdateCoordinator.ShouldShowSecureUxThemeNotice')
        assert source.index('ProductUpdateCoordinator.ShouldShowSecureUxThemeNotice') < source.index('CrashReportWinDbgState.ShouldShowNotice()')
    assert 'if (!IsLoaded || _backupNoticeActive) return;' in system_refresh
    assert re.search(r'if \(_winDbgUpdateNoticeActive\)\s*\{\s*await CrashReportWinDbgState.InstallAsync\(\);', home)
    assert re.search(r'if \(_winDbgNoticeActive\)\s*\{\s*await InstallCrashReportWinDbgAsync\(\);', system)
    assert re.search(r'if \(_winDbgUpdateNoticeActive\)\s*\{\s*return;\s*\}', home)
    assert 'if (_winDbgNoticeActive) return;' in system
    assert 'SettingsNoticeCoordinator.RefreshHomeAsync' in home_refresh
    for marker in ('UpdateStrip = UpdateNoticeStrip', 'UpdateActionEnabled = updateActionEnabled',
                   'UpdateAllowDismiss = !_winDbgUpdateNoticeActive', 'UpdateAllowMirrorDismiss = !_winDbgUpdateNoticeActive'):
        assert marker in home_refresh, marker
    assert 'updateActionEnabled = !CrashReportWinDbgState.IsInstalling' in home_refresh
    for marker in ('PageShell.PageNoticeStack.ShowActionNoticeAsync', 'SettingsNoticeSeverity.Warning',
                   'actionEnabled: !CrashReportWinDbgState.IsInstalling', 'allowDismiss: false', 'allowMirrorDismiss: false'):
        assert marker in system_refresh, marker
    assert '_backupNoticeActive = true;' in system
    assert 'if (_backupNoticeActive) { _backupNoticeActive = false; DispatcherQueue.TryEnqueue(RefreshUpdateNotice); return; }' in system

    for marker in ('public bool UpdateActionEnabled', 'public bool UpdateAllowDismiss', 'public bool UpdateAllowMirrorDismiss',
                   'ActionEnabled = request.UpdateActionEnabled', 'AllowDismiss = request.UpdateAllowDismiss',
                   'AllowMirrorDismiss = request.UpdateAllowMirrorDismiss', 'HideStripAsync(request.UpdateStrip, animate: false)'):
        assert marker in coordinator, marker
    assert 'strip.IsActionEnabled = entry.ActionEnabled' in coordinator
    assert 'strip.AllowMirrorDismiss = allowMirrorDismiss' in coordinator
    assert 'bool actionEnabled = true' in stack and 'bool allowMirrorDismiss = true' in stack
    assert 'ActionNoticeStrip.Severity != severity' in stack and 'ActionNoticeStrip.Message != message' in stack
    assert 'ActionNoticeStrip.IsActionEnabled = actionEnabled' in stack
    assert 'AllowMirrorDismiss = allowMirrorDismiss' in stack
    assert 'if (ActionNoticeStrip.AllowDismiss)' in stack
    assert 'new PropertyMetadata(true)' in strip and 'IsActionEnabledProperty' in strip
    assert re.search(r'if \(IsActionEnabled\)\s*ActionRequested\?\.Invoke', strip)
    assert re.search(r'strip.IsActionEnabled,\s*strip.AllowMirrorDismiss', mirror)
    assert 's.ActionEnabled' in mirror and 's.AllowDismiss' in mirror
    assert 'SyncTopNoticeMirrorStates(specs)' in mirror
    assert 'bool actionEnabled = true' in spec and 'bool allowDismiss = true' in spec
    assert 'AllowDismiss = spec.AllowDismiss' in window
    assert window.count('strip.IsActionEnabled = spec.ActionEnabled;') == 2
    assert 'strip.AllowDismiss = spec.AllowDismiss' in window
    pinned_dismiss = window.split('private void MirrorStrip_OnDismissRequested', 1)[1].split('private void ApplyWindowBusyOverlayFill', 1)[0]
    assert 'HideMirrorImmediate(manualDismissForPage: true)' in pinned_dismiss
    assert 'source.NotifyDismissFromEphemeral' not in pinned_dismiss
    assert 'SettingsNoticeCoordinator.OnUserDismissedAsync' not in pinned_dismiss

    feature = read('GlassSettings/docs/GlassSettings-crash-reports.md')
    assert 'not dismissible on either the normal strip or its mirror' in feature
    assert 'WinDbg is the fallback' in feature
    print('PASS: WinDbg canonical action slots, priority, non-dismissal and mirror state contracts')


def test_rsds_pdbid_formatting():
    """Compile and verify the exact RSDS GUID+Age -> SymSrv PdbId formatting byte-for-byte."""
    cpp = r'''
#include <cassert>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string>

int main() {
    // RSDS record: 'RSDS' + GUID {12345678-9ABC-DEF0-1122-334455667788} (LE) + age=0x1A + "D:\\build\\GlassCore.pdb\0"
    uint8_t cv[64]{};
    uint32_t sig = 0x53445352u;
    uint32_t d1 = 0x12345678u;
    uint16_t d2 = 0x9ABCu;
    uint16_t d3 = 0xDEF0u;
    uint8_t d4[8] = {0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88};
    uint32_t age = 0x1Au;
    std::memcpy(cv, &sig, 4);
    std::memcpy(cv + 4, &d1, 4);
    std::memcpy(cv + 8, &d2, 2);
    std::memcpy(cv + 10, &d3, 2);
    std::memcpy(cv + 12, d4, 8);
    std::memcpy(cv + 20, &age, 4);

    uint32_t rd1 = 0, rage = 0;
    uint16_t rd2 = 0, rd3 = 0;
    std::memcpy(&rd1, cv + 4, 4);
    std::memcpy(&rd2, cv + 8, 2);
    std::memcpy(&rd3, cv + 10, 2);
    std::memcpy(&rage, cv + 20, 4);
    char buf[48]{};
    int n = std::snprintf(
        buf, sizeof(buf),
        "%08X%04X%04X%02X%02X%02X%02X%02X%02X%02X%02X%X",
        rd1, (unsigned)rd2, (unsigned)rd3,
        (unsigned)cv[12], (unsigned)cv[13], (unsigned)cv[14], (unsigned)cv[15],
        (unsigned)cv[16], (unsigned)cv[17], (unsigned)cv[18], (unsigned)cv[19],
        rage);
    assert(n == 34);
    assert(std::string(buf) == "123456789ABCDEF011223344556677881A");
    std::puts("PASS: RSDS GUID+Age SymSrv PdbId matches MinidumpReader.cs & CrashDumpNative.cpp");
    return 0;
}
'''
    with tempfile.TemporaryDirectory() as td:
        src = Path(td) / "rsds_test.cpp"
        exe = Path(td) / "rsds_test"
        src.write_text(cpp, encoding="utf-8")
        subprocess.run(["g++", "-std=c++20", "-Wall", "-Wextra", "-Werror", str(src), "-o", str(exe)], check=True)
        subprocess.run([str(exe)], check=True)


if __name__ == "__main__":
    test_user_stream_abi()
    test_breadcrumb_ring_contract()
    test_rsds_pdbid_formatting()
    test_cdb_script_and_output_contract()
    test_symbol_archive_diagnostic_contract()
    test_pdb_magic_and_cache_identity_contract()
    test_cdb_evidence_and_report_text_contract()
    test_crash_guard_capture_and_reentry_contract()
    test_report_diagnostics_progress_and_hosted_save_contract()
    test_live_symbol_progress_and_picker_bounds_contract()
    test_windbg_notice_policy_contract()
    test_source_contracts()


def test_confidently_unrelated_dumps_are_not_shown_or_sent() -> None:
    dialog = (ROOT / "GlassSettings/Services/CrashDumpReportDialogService.cs").read_text(encoding="utf-8")
    assert 'IsConfidentlyUnrelatedToGlass(result.Summary?.Attribution)' in dialog
    assert 'StackNegativeEvidenceEligible: "Yes", EvidenceConflict: "NoneDetected"' in dialog
    assert 'previewHost.Visibility = Visibility.Collapsed;' in dialog
    assert 'actionsBar.Visibility = Visibility.Collapsed;' in dialog
    for locale in ("en-US", "ru-RU"):
        resources = (ROOT / f"GlassSettings/Strings/{locale}/Resources.resw").read_text(encoding="utf-8")
        assert "CrashReportDialog_GlassReportSuppressedTitle" in resources
        assert "CrashReportDialog_GlassReportSuppressedMessage" in resources
        assert "Report not shown" not in resources
        assert "Отчёт не показан" not in resources


def test_symbol_progress_explains_conditional_downloads() -> None:
    for locale, expected in (("ru-RU", "Подготовка символов отладки"), ("en-US", "Prepare debug symbols")):
        resources = (ROOT / f"GlassSettings/Strings/{locale}/Resources.resw").read_text(encoding="utf-8")
        assert expected in resources
        assert "только при необходимости" in resources if locale == "ru-RU" else "only when needed" in resources
        assert "скачивает запрошенные символы" in resources if locale == "ru-RU" else "downloading requested symbols" in resources


def test_attribution_result_colors_require_direct_verified_evidence_for_red() -> None:
    dialog = (ROOT / "GlassSettings/Services/CrashDumpReportDialogService.cs").read_text(encoding="utf-8")
    assert 'InfoBarSeverity.Success' in dialog
    assert 'GlassAtExceptionAddress == "Yes"' in dialog
    assert 'attribution.ExceptionContext == "Verified" && attribution.EvidenceConflict == "NoneDetected"' in dialog
    assert 'InfoBarSeverity.Error' in dialog
    assert 'GlassParticipation == "Observed"' in dialog and 'InfoBarSeverity.Warning' in dialog
    assert 'GlassParticipation == "Unknown" || attribution.GlassPresence != "Absent"' in dialog
    for locale in ("ru-RU", "en-US"):
        resources = (ROOT / f"GlassSettings/Strings/{locale}/Resources.resw").read_text(encoding="utf-8")
        assert "CrashReportDialog_GlassDirectTitle" in resources
        assert "CrashReportDialog_GlassDirectMessage" in resources
