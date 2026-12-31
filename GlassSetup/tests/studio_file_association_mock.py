#!/usr/bin/env python3
"""Portable checks for the per-user .glassproj association (stage 7B).

Windows is not available in the portable environment, so the registry rules are
mirrored in the model below and the source checks keep the production paths in
place.

Contract:
- the association is per user: `HKCU\\Software\\Classes` only, no HKLM, no
  installer, no elevation;
- ProgID `GlassPlatform.StudioProject` carries the friendly name, the icon and
  `shell\\open\\command` = "<studio exe>" "%1";
- `.glassproj` (default value) points at that ProgID;
- switching it off removes only our ProgID and only when the command really leads
  to this copy of the studio, and only touches `.glassproj` if it points at us;
- the shell is told to refresh associations, and the settings card reflects the
  real state instead of a stored flag.
"""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


STORE = read("GlassUIStudio/Services/StudioFileAssociation.cs")
NATIVE = read("GlassUIStudio/Services/NativeMethods.cs")
PANEL_CS = read("GlassUIStudio/StudioSettingsPanel.cs")
PANEL_XAML = read("GlassUIStudio/StudioSettingsPanel.xaml")
DOCS = read("GlassUIStudio/docs/StudioUi.md")

checks = 0


def check(condition: bool, message: str) -> None:
    global checks
    assert condition, message
    checks += 1


PROG_ID = "GlassPlatform.StudioProject"
EXTENSION = ".glassproj"


# --- 1. Registry model -----------------------------------------------------
class Classes:
    """Minimal HKCU\\Software\\Classes mirror: flat paths to their default value."""

    def __init__(self) -> None:
        self.values: dict[str, str] = {}

    def set_default(self, path: str, value: str) -> None:
        self.values[path] = value

    def default(self, path: str) -> str | None:
        return self.values.get(path)

    def remove_tree(self, prefix: str) -> None:
        for key in [k for k in self.values if k == prefix or k.startswith(prefix + "\\")]:
            del self.values[key]


def command_for(exe: str) -> str:
    return f'"{exe}" "%1"'


def register(classes: Classes, exe: str, icon: str) -> bool:
    classes.set_default(PROG_ID, "GlassUI Studio project")
    classes.set_default(PROG_ID + r"\DefaultIcon", icon + ",0")
    classes.set_default(PROG_ID + r"\shell\open\command", command_for(exe))
    classes.set_default(EXTENSION, PROG_ID)
    return True


def is_registered(classes: Classes, exe: str) -> bool:
    return (classes.default(EXTENSION) == PROG_ID and
            classes.default(PROG_ID + r"\shell\open\command") == command_for(exe))


def unregister(classes: Classes, exe: str) -> bool:
    """True when something was removed."""
    if classes.default(PROG_ID + r"\shell\open\command") != command_for(exe):
        return False          # another copy of the studio owns the ProgID
    if classes.default(EXTENSION) == PROG_ID:
        del classes.values[EXTENSION]
    classes.remove_tree(PROG_ID)
    return True


classes = Classes()
check(is_registered(classes, r"C:\apps\studio.exe") is False,
      "nothing is registered on a clean machine")

register(classes, r"C:\apps\studio.exe", r"C:\apps\Assets\glassproj.ico")
check(is_registered(classes, r"C:\apps\studio.exe") is True, "registration is readable back")
check(classes.default(EXTENSION) == PROG_ID, ".glassproj points at the studio ProgID")
check(classes.default(PROG_ID + r"\shell\open\command") == '"C:\\apps\\studio.exe" "%1"',
      "the command passes the clicked file as %1")
check(classes.default(PROG_ID + r"\DefaultIcon") == r"C:\apps\Assets\glassproj.ico,0",
      "the project icon is used when it is present")

# A copy in another folder must not consider itself the owner.
check(is_registered(classes, r"D:\other\studio.exe") is False,
      "a moved studio reads the association as not its own")
check(unregister(classes, r"D:\other\studio.exe") is False,
      "a foreign ProgID is never removed")
check(classes.default(EXTENSION) == PROG_ID, "the foreign association stays intact")

check(unregister(classes, r"C:\apps\studio.exe") is True, "the owner can remove it")
check(classes.default(EXTENSION) is None, "the extension key is cleaned up")
check(classes.default(PROG_ID) is None, "the ProgID is cleaned up")
check(is_registered(classes, r"C:\apps\studio.exe") is False, "and it is gone")

# .glassproj pointing at another application is not touched.
classes = Classes()
classes.set_default(EXTENSION, "SomeOther.App")
check(unregister(classes, r"C:\apps\studio.exe") is False,
      "nothing to remove when the extension belongs to another application")
check(classes.default(EXTENSION) == "SomeOther.App", "the other application keeps .glassproj")


# --- 2. Source checks ------------------------------------------------------
check('public const string Extension = ".glassproj";' in STORE, "the extension must be .glassproj")
check('public const string ProgId = "GlassPlatform.StudioProject";' in STORE,
      "the ProgID must be stable")
check('private const string ClassesRoot = @"Software\\Classes";' in STORE,
      "the association must live under HKCU\\Software\\Classes")
check("Registry.CurrentUser" in STORE and "Registry.LocalMachine" not in STORE,
      "the association must be per user, never machine-wide")
check('private static string CommandFor(string exe) => $"\\"{exe}\\" \\"%1\\"";' in STORE,
      "the open command must pass %1")
check('progId.CreateSubKey(@"shell\\open\\command", writable: true)' in STORE,
      "the shell command key must be written")
check('progId.CreateSubKey("DefaultIcon", writable: true)' in STORE,
      "the icon key must be written")
check("Assets" in STORE and "glassproj.ico" in STORE and "File.Exists(icon) ? icon : exe" in STORE,
      "the project icon falls back to the studio icon until it exists")
check("classes.DeleteSubKeyTree(ProgId, throwOnMissingSubKey: false);" in STORE,
      "unregistering must remove the ProgID tree")
check('if (string.Equals(ext?.GetValue(null) as string, ProgId, StringComparison.OrdinalIgnoreCase))' in STORE,
      "the extension is cleaned only when it points at us")
check("if (!ours)" in STORE and "the ProgID is not ours" in STORE,
      "a foreign ProgID must not be removed")
check("SHCNE_ASSOCCHANGED" in STORE and "NativeMethods.SHChangeNotify(" in STORE,
      "the shell must be told about the change")
check("public const int SHCNE_ASSOCCHANGED = 0x08000000;" in NATIVE and
      "public const uint SHCNF_FLUSH = 0x1000;" in NATIVE and
      "public static extern void SHChangeNotify(" in NATIVE,
      "the shell notification must be declared")
check("StudioResources.Get(\"Association_FriendlyName\")" in STORE,
      "the ProgID friendly name must be localized")

check('x:Name="FileAssociationCard"' in PANEL_XAML and
      'x:Name="FileAssociationSwitch"' in PANEL_XAML and
      'Toggled="FileAssociationSwitch_Toggled"' in PANEL_XAML,
      "the settings must offer the association card")
check('x:Name="FileAssociationHint"' in PANEL_XAML, "the card needs a result line")
check("FileAssociationSwitch.IsOn = StudioFileAssociation.IsRegistered();" in PANEL_CS,
      "the switch must reflect the real registry state")
check("private void FileAssociationSwitch_Toggled" in PANEL_CS and
      "StudioFileAssociation.Register(out var error)" in PANEL_CS and
      "StudioFileAssociation.Unregister();" in PANEL_CS,
      "the switch must register and unregister")
check("SetFileAssociationSwitch(on: false);" in PANEL_CS,
      "a failed registration must revert the switch")
check('ApplySettingsCardHeader(FileAssociationCard, "Settings_FileAssociationHeader",' in PANEL_CS,
      "the card header must be localized")

for language in ("en-US", "ru-RU"):
    resw = read(f"GlassUIStudio/Strings/{language}/Resources.resw")
    for key in ("Settings_FileAssociationHeader", "Settings_FileAssociationDescription",
                "Settings_FileAssociationOn", "Settings_FileAssociationOff",
                "Settings_FileAssociationRegistered", "Settings_FileAssociationRemoved",
                "Settings_FileAssociationFailed", "Association_FriendlyName"):
        check(f'name="{key}"' in resw, f"{language} is missing {key}")

check("association" in DOCS.lower(), "the association must be documented")
check("GlassPlatform.StudioProject" in DOCS, "the docs must name the ProgID")

print(f"studio_file_association_mock: {checks} checks passed")
