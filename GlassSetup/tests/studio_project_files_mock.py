#!/usr/bin/env python3
"""Portable checks for the ribbon open/save split sections.

Windows is not available in the portable environment, so the recent-projects rules
are mirrored in the model below and the source checks keep the production paths in
place.

Contract:
- «Открыть» is a split section: the button opens the file dialog, its second half
  lists the ten most recent projects;
- «Сохранить» is a split section: a plain press saves silently into the file the
  open project already has, its second half offers «Сохранить как…»;
- the recent list lives in the studio registry key (REG_MULTI_SZ), newest first,
  without duplicates and capped at ten; a project that no longer exists is dropped
  from the list and reported instead of being opened.
"""
from __future__ import annotations

import re

from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


XAML = read("GlassUIStudio/MainWindow.xaml")
MAIN_CS = read("GlassUIStudio/MainWindow.xaml.cs")
RECENT_CS = read("GlassUIStudio/MainWindow.RecentProjects.cs")
STORE = read("GlassUIStudio/Services/StudioRecentProjects.cs")
SETTINGS = read("GlassUIStudio/Services/StudioSettings.cs")
PROJECT_MODE = read("GlassUIStudio/MainWindow.ProjectMode.cs")
PROBE = read("GlassUIStudio/MainWindow.Probe.cs")
DOCS = read("GlassUIStudio/docs/StudioUi.md")

checks = 0


def check(condition: bool, message: str) -> None:
    global checks
    assert condition, message
    checks += 1


# --- 1. Recent-list model --------------------------------------------------
MAX = 10


class Recents:
    """Mirror of StudioRecentProjects: newest first, unique, capped at ten."""

    def __init__(self, stored: list[str] | None = None) -> None:
        self.paths = list(stored or [])

    def load(self) -> list[str]:
        # The registry array is trusted only up to the cap and without duplicates.
        unique: list[str] = []
        for path in self.paths:
            key = path.casefold()
            if any(existing.casefold() == key for existing in unique):
                continue
            unique.append(path)
            if len(unique) == MAX:
                break
        return unique

    def remember(self, path: str) -> None:
        paths = [p for p in self.load() if p.casefold() != path.casefold()]
        paths.insert(0, path)
        self.paths = paths[:MAX]

    def forget(self, path: str) -> None:
        self.paths = [p for p in self.load() if p.casefold() != path.casefold()]

    def open(self, path: str, exists: bool) -> str:
        """Mirror of RecentProject_Click: open, or drop and report."""
        if not exists:
            self.forget(path)
            return "missing"
        return "opened"


recents = Recents()
recents.remember(r"C:\work\one.glassproj")
check(recents.load() == [r"C:\work\one.glassproj"], "the first project is stored")

recents.remember(r"C:\work\two.glassproj")
check(recents.load()[0] == r"C:\work\two.glassproj", "the newest project comes first")
check(len(recents.load()) == 2, "both projects are stored")

recents.remember(r"C:\work\one.glassproj")
check(len(recents.load()) == 2, "saving an old project does not duplicate it")
check(recents.load()[0] == r"C:\work\one.glassproj", "the re-saved project moves to the front")

recents.remember(r"c:\WORK\TWO.glassproj")
check(len(recents.load()) == 2, "paths cannot be duplicated by case")

for index in range(15):
    recents.remember(rf"C:\work\p{index}.glassproj")
check(len(recents.load()) == MAX, "the list keeps exactly ten projects")
check(recents.load()[0] == r"C:\work\p14.glassproj", "the last saved project is first")
check(r"C:\work\one.glassproj" not in recents.load(), "older projects fall out of the list")

check(recents.open(r"C:\work\p14.glassproj", exists=False) == "missing",
      "a project that disappeared is not opened")
check(r"C:\work\p14.glassproj" not in recents.load(), "and it is dropped from the list")
check(len(recents.load()) == MAX - 1, "the list shrinks by one")

check(recents.open(r"C:\work\p13.glassproj", exists=True) == "opened",
      "an existing project from the list opens")
check(len(recents.load()) == MAX - 1, "opening does not reorder the list by itself")


# --- 2. Source: split sections in the ribbon ------------------------------
check('x:Name="CommandOpenButton" Icon="OpenFile" Click="CommandBar_Open_Click"' in XAML,
      "«Открыть» must keep opening the dialog")
check('x:Name="CommandOpenRecentButton"' in XAML,
      "«Открыть» needs a split half")
check('<MenuFlyout x:Name="RecentProjectsMenu"' in XAML and
      'Opening="RecentProjectsMenu_Opening"' in XAML,
      "the open split half shows the recent projects menu")
check('x:Name="CommandSaveButton" Icon="Save" Click="CommandBar_Save_Click"' in XAML,
      "«Сохранить» must keep the plain press")
check('x:Name="CommandSaveMenuButton"' in XAML, "«Сохранить» needs a split half")

# The split halves are narrow buttons with a small chevron rather than full-size
# AppBarButton pairs: at icon size the chevron read as a second checkmark next to
# the Apply button (Accept).
for name in ("CommandOpenRecentButton", "CommandSaveMenuButton"):
    tag = re.search(r'<Button x:Name="' + name + r'".*?>(.*?)</Button>', XAML, re.S)
    check(tag is not None, f"{name} is a plain narrow button")
    opening = re.search(r'<Button x:Name="' + name + r'"[^>]*>', XAML, re.S).group(0)
    check('Width="22"' in opening, f"{name} takes a narrow split zone")
    # 36, not 32: the labelled half's visible box is the AppBarButton inner border,
    # inset 6 px top and bottom inside the 48 px bar, so a 32-high half looked
    # shorter than the button it belongs to.
    check('Height="36"' in opening, f"{name} matches the labelled half's visible box")
    check('Style="{StaticResource SubtleButtonStyle}"' in opening,
          f"{name} stays a subtle icon button")
    check('<FontIcon Glyph="&#xE70D;" FontSize="9" />' in tag.group(1),
          f"{name} draws the chevron small")
    check("AppBarButton" not in opening, f"{name} is not a full-size AppBarButton")
check('<AppBarButton x:Name="CommandApplyButton" Icon="Accept"' in XAML,
      "the Apply button keeps the real checkmark, so the two shapes cannot be confused")
check(XAML.count('Glyph="&#xE70D;" FontSize="9"') == 2,
      "only the two split halves carry the small chevron")

# Both halves of a pair must sit on the same axis. AppBarElementContainer aligns
# its content to the top by default (VerticalContentAlignment=Top), so the chevron
# used to stand eight pixels above the icon of the button it belongs to; the
# containers of the pairs therefore centre their content explicitly.
for name in ("CommandOpenRecentButton", "CommandSaveMenuButton"):
    pair = re.search(
        r'<AppBarElementContainer VerticalContentAlignment="Center">\s*'
        r'<StackPanel Orientation="Horizontal" VerticalAlignment="Center">.*?'
        r'<Rectangle Width="1" Height="18"[^>]*/>\s*'
        r'<Button x:Name="' + name + r'"', XAML, re.S)
    check(pair is not None,
          f"{name} must share the ribbon centre line with its labelled half")

# Two divider heights, so the ribbon reads as pairs: half a button inside a pair,
# a button between the pairs. The groups have no hairline at all - the divider
# between Save and Apply was removed on review.
dividers = re.findall(r'<Rectangle Width="1"[^>]*/>', XAML, re.S)
check(len(dividers) == 3,
      "the ribbon carries three hairlines: two inside the pairs and one between them")
for divider in dividers:
    check('Fill="{ThemeResource DividerStrokeColorDefaultBrush}"' in divider,
          "every ribbon divider uses the shared divider brush")
inside_pair = [d for d in dividers if 'Height="18"' in d]
between_pairs = [d for d in dividers if 'Height="36"' in d]
check(len(inside_pair) == 2,
      "the divider inside a pair is half the button height")
check(len(between_pairs) == 1,
      "the divider between the pairs is exactly the button height")
check('Height="32"' not in "".join(dividers) and 'Width="22" Height="32"' not in XAML,
      "the shorter 32 px split geometry is gone")
check(all('Height="' in d for d in dividers),
      "both divider heights are fixed; nothing stretches over the bar")
check('<AppBarElementContainer VerticalContentAlignment="Stretch">' not in XAML,
      "no container may stretch its content over the ribbon bar")
apply_block = XAML.split('<Button x:Name="CommandSaveMenuButton"')[1].split('CommandApplyButton')[0]
check('<Rectangle' not in apply_block and '<AppBarSeparator' not in apply_block,
      "Save and Apply are separated by air only, not by a hairline")
check('<AppBarSeparator' not in XAML,
      "the stock separator cannot carry the graded divider heights")
check('<MenuFlyout x:Name="SaveOptionsMenu">' in XAML and
      '<MenuFlyoutItem x:Name="SaveAsMenuItem"' in XAML and
      'Click="CommandBar_SaveAs_Click"' in XAML,
      "the save split half offers «Сохранить как…»")
check("ToolTipService.SetToolTip(CommandOpenRecentButton, T(\"Command_OpenRecent\"));" in PROBE,
      "the open split half must be explained")
check("ToolTipService.SetToolTip(CommandSaveMenuButton, T(\"Command_SaveMenu\"));" in PROBE,
      "the save split half must be explained")
check('SaveAsMenuItem.Text = T("Command_SaveAs");' in PROBE,
      "«Сохранить как…» must follow the language")

# Recent projects wiring.
check("StudioRecentProjects.Load()" in RECENT_CS, "the menu must read the stored list")
check('Text = T("Project_RecentEmpty")' in RECENT_CS and
      "IsEnabled = false" in RECENT_CS,
      "an empty list must say so instead of showing nothing")
check("File.Exists(path)" in RECENT_CS, "a project must exist before it is opened")
check("StudioRecentProjects.Forget(path);" in RECENT_CS,
      "a missing project must be dropped from the list")
check('F("Project_RecentMissingFormat", path)' in RECENT_CS,
      "a missing project must be reported")
check("OpenProjectFile(path);" in RECENT_CS, "a recent project opens like any other")
check("ToolTipService.SetToolTip(item, path);" in RECENT_CS,
      "the menu item must show the full path")

# Silent save.
save_body = MAIN_CS.split("private async void SaveProject(bool askForPath)")[1].split("private void CommandBar_Apply_Click")[0]
check("private void CommandBar_Save_Click(object sender, RoutedEventArgs e) => SaveProject(askForPath: false);" in MAIN_CS,
      "the plain press must not ask for a path")
check("private void CommandBar_SaveAs_Click(object sender, RoutedEventArgs e) => SaveProject(askForPath: true);" in MAIN_CS,
      "«Сохранить как…» must ask for a path")
check("var silent = !askForPath && _projectManifest is not null && hasPath;" in save_body,
      "the silent path needs an open project with a file")
check("path = _projectFilePath!;" in save_body,
      "the silent save must write into the project file")
dialog_branch = save_body.split("var silent = ")[1]
check(dialog_branch.index("if (silent)") < dialog_branch.index("NativeMethods.TryGetSaveFileName("),
      "the dialog must stay outside the silent path")
check("StudioRecentProjects.Remember(path);" in save_body,
      "a saved project must enter the recent list")
silent_tail = save_body.rsplit("if (silent)", 1)[1]
check("return;" in silent_tail.split("OpenProjectFile(path);")[0],
      "a silent save returns before re-binding; only a save-as re-binds the view")

# A silent save rebases the working copy: the written bundle becomes the
# baseline and the draft is emptied, so the amber "unsaved" dots go out
# without reopening the project (the tree and the selection stay).
check("await RebaseWorkingCopyAfterSaveAsync(ws, bundle);" in silent_tail,
      "a silent save must rebase the working copy after writing")
REBASE = PROJECT_MODE.split("private async Task RebaseWorkingCopyAfterSaveAsync(", 1)[1] \
    .split("public void CloseProject()", 1)[0]
check("ProjectWorkingCopy.UnpackBundle(bundle, workspace.ProjectDir, out var error)" in REBASE,
      "the rebase must unpack the written bundle over the baseline")
check("ProjectWorkspace.TryDeleteTree(workspace.DraftDir);" in REBASE,
      "the rebase must empty the draft, or the dots would stay")
check("Directory.CreateDirectory(workspace.DraftDir);" in REBASE,
      "the draft directory stays in place, empty")
check("RefreshDraftViewIndex();" in REBASE,
      "the rebase must rebuild the view index")
check("QueueDraftMarksRefresh();" in REBASE,
      "the rebase must refresh the node marks")
check("ResetTraceListsForProject();" not in REBASE and
      "TryBindLiveProjectTargetAsync" not in REBASE,
      "the rebase must not reopen or re-bind the shown tree")

# Storage.
check("public const int MaxCount = 10;" in STORE, "the list holds ten projects")
check("RegistryValueKind.MultiString" in STORE, "the paths must be stored as a string list")
check("RecentProjectsValue" in SETTINGS and 'RecentProjectsValue = "RecentProjects"' in SETTINGS,
      "the list must live in the studio registry key")
check("paths.Insert(0, normalized);" in STORE, "the newest project goes first")
check("paths.RemoveRange(MaxCount, paths.Count - MaxCount);" in STORE,
      "the list must be trimmed to ten")
check("StudioRecentProjects.Remember(filePath);" in PROJECT_MODE,
      "opening a project must remember it")


# --- 3. Localization and docs ---------------------------------------------
for language in ("en-US", "ru-RU"):
    resw = read(f"GlassUIStudio/Strings/{language}/Resources.resw")
    for key in ("Command_OpenRecent", "Command_SaveMenu", "Command_SaveAs",
                "Project_RecentEmpty", "Project_RecentMissingFormat"):
        check(f'name="{key}"' in resw, f"{language} is missing {key}")

check("split" in DOCS.lower(), "the ribbon split sections must be documented")
check("RecentProjects" in DOCS, "the docs must name where the recent list lives")

# --- 4. Close project ------------------------------------------------------
# «Закрыть» lives in the Open menu after a separator, is enabled only while a
# project is open, and returns the window to its start state.
check(RECENT_CS.count("AddCloseProjectItem();") == 2,
      "the close item must be appended for an empty and a filled recent list")
ADD_CLOSE = RECENT_CS.split("private void AddCloseProjectItem()", 1)[1].split("\n    }", 1)[0]
check("MenuFlyoutSeparator" in ADD_CLOSE, "the close item must follow a separator")
check(ADD_CLOSE.index("MenuFlyoutSeparator") < ADD_CLOSE.index("MenuFlyoutItem"),
      "the separator comes before the close item")
check("IsEnabled = _projectFilePath is not null," in ADD_CLOSE,
      "close is enabled only while a project is open")
check("CloseProject();" in RECENT_CS, "the item must close the project")
check('Text = T("Command_CloseProject")' in ADD_CLOSE, "the item must use the close label")

CLOSE_BODY = PROJECT_MODE.split("public void CloseProject()", 1)[1]
for reset in ("ClearAllNotices();", "ClearTraceSession();", "ClearCapturedTarget();",
              "ClearElementCard();", "SetTraceSearchBarVisible(false);",
              'TreeFilterBox.Text = "";', "UpdateTraceUiState();", "UpdateTraceViewToggles();"):
    check(reset in CLOSE_BODY, f"closing a project must reset {reset}")
check(CLOSE_BODY.index("_projectFilePath = null;") < CLOSE_BODY.index("RefreshProjectTitle();"),
      "the title goes back to no-project only after the path is dropped")
check("_probe.CancelProbe();" in CLOSE_BODY and 'CustomDeactivateAsync("Trace_StopManual")' in CLOSE_BODY,
      "a capture or an aim in flight is cancelled by the close")
check("StatusText.Text = ReadyStatusText();" in CLOSE_BODY,
      "the footer returns to the ready line")
check("ProjectWorkspace.TryDeleteTree(ws.ProjectDir);" in CLOSE_BODY and
      "ProjectWorkspace.TryDeleteTree(ws.DraftDir);" in CLOSE_BODY,
      "the working copy of the closed project is removed")
for language in ("en-US", "ru-RU"):
    resw = read(f"GlassUIStudio/Strings/{language}/Resources.resw")
    check('name="Command_CloseProject"' in resw, f"{language} is missing Command_CloseProject")
check("Close" in DOCS and "Command_CloseProject" in DOCS,
      "the close item must be documented")

print(f"studio_project_files_mock: {checks} checks passed")
