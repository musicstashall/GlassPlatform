# Source Cache, Profiles, and Settings

## Servicing sources

The controller and original MSIs are stored separately in a protected servicing
store. The exact MSI for an installed product may be needed for repair or rollback;
a matching version string does not prove that a different MSI is the same package.
`GlassMaintenanceCache` validates identity, context, paths, and source binding,
registers usable sources through the Windows Installer API, and conservatively
retains files when registration is unknown, validation fails, or reboot/recovery
pins are active. The system `%WINDIR%\Installer` cache is neither cleaned nor
replaced.

Cleanup after removal uses a cache lock and rechecks references. In-use, required,
or unverified files may remain; an empty Packages directory is not guaranteed. A
cleanup error does not roll back a product operation that has already completed.
For controller, journal, and trust-validation details, see the
[servicing policy](installer-servicing-policy.md).

## User-data cleanup

Global cleanup requires separate explicit consent after selecting full removal.
Profiles are checked before changes; a preflight failure stops cleanup, while an
error after cleanup begins may leave a partial result. Implementations:
`GlassProfileMaintenance.h`, `GlassUserDataCleanup.h`, `GlassSavedThemeCleanup.h`,
and `GlassShared/src/RegistrySanity.cpp`.

Inventory uses ProfileList/SID, validates paths, and opens loaded HKU hives or
private offline hives through `RegLoadAppKeyW`. An inaccessible or unsafe profile
is not reported as successfully cleaned. System/special profiles and other users'
data are not targets. Other users' sessions are not terminated automatically. For
DWM, only OpenGlass-owned values on the whitelist are handled; Windows system
colors, unknown values, the entire key, and subkeys are not deleted. A post-cleanup
check cannot prevent another process from writing values later.

## SecureUxTheme removal and visual style

Preparing the default visual style before removing SUT is distinct from optional
global cleanup. The implementation checks profiles and state, applies or prepares
default selectors, verifies the result again, and may refuse removal if the state
is unsafe or inaccessible. Handling depends on the mode; `OpenAll` supports both
checking available HKU hives and privately opening offline hives. No atomic rollback
across all profiles, prevention of new logons, or preservation of every other
process's changes is promised. Wallpapers, sounds, colors, and user theme files are
not targets of SUT removal.

`registry_cleanup_mock.py`, `user_data_cleanup_mock.py`, and the style-preparation
tests exercise individual branches through mock APIs. Real profiles, active and
disabled sessions, access-denied cases, and changes during logon require
[Windows VM acceptance](controller-windows-acceptance.md).
