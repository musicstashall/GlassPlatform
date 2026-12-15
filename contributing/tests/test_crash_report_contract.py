#!/usr/bin/env python3
"""Contract & ABI tests for Stage 3 crash reporting, user stream, and PDB resolver."""
import re
import shutil
import subprocess
import tempfile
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
    assert "TryParseAutoReportArgs" in app_cs
    assert "IsSilentUpdateCheckCommandLine" in app_cs

    host_cpp = (ROOT / "GlassCompat/src/HostCrashAutoReport.cpp").read_text(encoding="utf-8")
    assert "HostPollCrashAutoReport" in host_cpp
    assert "HostFlushCrashAutoReportOnStop" in host_cpp
    assert "--auto-report" in host_cpp
    assert "--check-updates-silent" in host_cpp
    entry_cpp = (ROOT / "GlassCompat/src/EntryRundll.cpp").read_text(encoding="utf-8")
    assert "HostPollCrashAutoReport()" in entry_cpp
    assert "HostFlushCrashAutoReportOnStop()" in entry_cpp
    wd_cpp = (ROOT / "GlassCompat/src/HostShellWatchdog.cpp").read_text(encoding="utf-8")
    assert "HostFlushCrashAutoReportOnStop()" in wd_cpp

    # 4c. Windows Notification Center (Toast) service + opt-in toggle + update integration + Install button
    notif_reg = (ROOT / "GlassSettings/Core/Registry/GlassSettingsRegistry.Notifications.cs").read_text(encoding="utf-8")
    assert "ReadWindowsNotificationsEnabled(bool defaultValue = false)" in notif_reg
    notif_svc = (ROOT / "GlassSettings/Services/WindowsNotificationService.cs").read_text(encoding="utf-8")
    assert "ToastNotificationManager.CreateToastNotifier" in notif_svc
    assert "TryNotifyCrashReportGenerated" in notif_svc
    assert "TryNotifyPendingUpdates" in notif_svc
    assert "Toast_UpdateActionOpenRelease" in notif_svc
    assert "Toast_UpdateActionInstall" in notif_svc
    assert "glassplatform-settings" in notif_svc
    assert "GlassMaintenanceSetupLaunchService.TryLaunch()" in notif_svc
    assert "TryParseUriLaunchArgs" in app_cs
    assert "ExecuteUriAction" in app_cs
    upd_coord = (ROOT / "GlassSettings/Services/ProductUpdateCoordinator.cs").read_text(encoding="utf-8")
    assert "WindowsNotificationService.TryNotifyPendingUpdates()" in upd_coord

    # 4d. Ignore list (ignore.txt in user folder only, applied to user + system folders, toggle still deletes all)
    ignore_cs = (ROOT / "GlassSettings/Services/CrashDumpIgnoreList.cs").read_text(encoding="utf-8")
    assert 'IgnoreFileName = "ignore.txt"' in ignore_cs
    assert "ResolvePlatformFolder()" in ignore_cs
    assert "ResolveSystemFolder" not in ignore_cs
    dump_cat = (ROOT / "GlassSettings/Services/CrashDumpCatalog.cs").read_text(encoding="utf-8")
    assert "bool excludeIgnored = true" in dump_cat
    assert "CountAllFilesOnDisk" in dump_cat
    assert "IgnoreRequested" in table
    assert "Crashes_Ignore" in table
    assert 'kIgnoreFileName[] = L"ignore.txt"' in host_cpp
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
    idx_open = report_table.index("flyout.Items.Add(openItem);")
    idx_send = report_table.index("flyout.Items.Add(sendItem);")
    idx_ignore = report_table.index("flyout.Items.Add(ignoreItem);")
    idx_sep = report_table.index("flyout.Items.Add(new MenuFlyoutSeparator());")
    idx_del = report_table.index("flyout.Items.Add(deleteItem);")
    assert idx_open < idx_send < idx_ignore < idx_sep < idx_del
    proc_xaml = (ROOT / "GlassSettings/Pages/ProcessesPage.xaml").read_text(encoding="utf-8")
    assert 'x:Name="CrashReportsExpander"' in proc_xaml
    assert 'x:Name="CrashReportsTable"' in proc_xaml
    dlg_cs = (ROOT / "GlassSettings/Services/CrashDumpReportDialogService.cs").read_text(encoding="utf-8")
    assert "ShowExistingReportAsync" in dlg_cs
    assert "IsReadOnly = false" in dlg_cs
    assert "CrashReportDialog_Send" in dlg_cs
    assert "FeedbackDialogService.ShowAsync(" in dlg_cs
    assert "DropDownButton" not in dlg_cs

    # 4f. FeedbackDialogService: pre-attached report, GitHub issue link without clipboard dump, full-width footer divider
    fb_cs = (ROOT / "GlassSettings/Services/FeedbackDialogService.cs").read_text(encoding="utf-8")
    assert "string? initialAttachmentPath = null" in fb_cs
    assert "Feedback_GitHubIssue" in fb_cs
    assert "OpenGitHubIssue" in fb_cs
    assert "FooterDividerFullWidth = true" in fb_cs
    assert "Clipboard.SetContent" not in fb_cs
    hosted_types = (ROOT / "GlassSettings/Services/HostedDialogTypes.cs").read_text(encoding="utf-8")
    assert "FooterDividerFullWidth { get; init; } = true;" in hosted_types

    # 5. Isolated worker, cdb single-command with '; q', WinDbg permission gate, ignore check, and path redaction
    report_svc = (ROOT / "GlassSettings/Services/CrashDumpReportService.cs").read_text(encoding="utf-8")
    assert "CrashDumpIgnoreList.IsDumpFileIgnored" in report_svc
    assert "options.AllowWinDbgDownload" in report_svc
    assert '"--analyze-dump"' in report_svc
    assert "; q\"" in report_svc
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

    # 6. Native C++ engine SEH guard & NOMINMAX safety
    native_cpp = (ROOT / "GlassSettings/Native/CrashDumpNative.cpp").read_text(encoding="utf-8")
    assert "#define NOMINMAX" in native_cpp
    assert "__try" in native_cpp and "__except" in native_cpp
    assert "GlassSettings_AnalyzeCrashDumpV1" in native_cpp
    assert "GlassSettings_VerifyAuthenticodeFile" in native_cpp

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

    print(f"PASS: all Stage 3 crash report contracts verified ({len(new_keys)} localized strings, ABI, security, UI constraints)")


if __name__ == "__main__":
    test_user_stream_abi()
    test_source_contracts()
