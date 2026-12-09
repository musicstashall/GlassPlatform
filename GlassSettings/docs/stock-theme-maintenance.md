# Stock Theme Preparation Before SecureUxTheme Removal

## Supported apply path and Native helper

WinUI applies a theme through `VisualStyleThemeManager.ApplyTheme` → `ThemeManager2.TryAddAndSelectTheme`. Calling `SetSystemVisualStyle` directly is not equivalent: it does not apply the complete `.theme` and must not replace the full-theme preparation required before removal. Resolving the correct `.msstyles` path alone does not prove that theme colors were applied.

`Native/StockVisualStyle.h` implements the primary Settings path in a native process:

1. Run on a dedicated STA thread outside loader lock; call `CoInitializeEx` / `CoUninitialize`.
2. Use the same CLSID/IID and `IThemeManager2` vtable slot order as C# `ThemeManager2`.
3. Call `Init(0)` → `AddAndSelectTheme(%WINDIR%\Resources\Themes\aero.theme)` with `IgnoreScreensaver` (32), `Silent` (4), and the same COM class context. Do **not** use `IgnoreColor`: system colors must change with the stock theme.
4. After selecting the theme, call `GetCurrentTheme` and `SetCurrentTheme` with `applyNow=1` and the same flags 32/4. Recording the selection alone is insufficient for this maintenance operation. Failure to obtain the index or apply immediately blocks MSI removal.
5. Only when `EnableSystemFont` is set, call ordinal 65 with flags=65 after ThemeManager succeeds, matching Settings. An ordinal-only fallback is intentionally not used for removal because it previously allowed partial application/errors.
6. Require success from every call and verify the exact current Windows `aero.msstyles` path. API failure cannot be converted to success just because the path matches.
7. After path verification, broadcast `WM_THEMECHANGED` and `WM_SYSCOLORCHANGE` with `SendMessageTimeout` / `SMTO_ABORTIFHUNG` so existing windows can invalidate theme and system-color caches. A hung foreign window does not block MSI removal; delivery is not proof of the visible result.

This applies the complete stock `.theme`, including its personalization (wallpaper, colors, sounds), except screensaver. Preservation of custom wallpaper is not promised. On failure/rollback, the previous custom theme is not restored.

## Export contract

Setup calls `GlassSettings_SecureUxThemePrepareRemovalV2W` through the trusted installed Native helper matching the OS bitness. WOW64 on x64 refuses the operation. External/legacy installation and query errors also block switching/removal.

V2 is no longer an alias for V1: when SUT is active, it applies the stock theme through the pipeline above and returns 0 on success or the actual HRESULT on failure. Old Setup accepts only a zero result; new Setup does not mask errors with a `0xC` bitmask. V1 retains its prior bitmask ABI but uses the same new apply helper for its reset path. Neither export removes IFEO/COM entries or files. After preparation succeeds, Setup repeats profile, state, and original vendor MSI checks, and only then proceeds with removal.

This does not fix the general custom-theme apply path in GlassSettings-x86 on x64. Native must be rebuilt as part of Settings for both architectures using the normal solution build order; no additional export is required.

## Installed Native freshness

A Native change must reach the **installed** GlassSettings helper; vendor-only removal does not run the DLL from Setup's source/build directory. Compare the installed Native payload against the verified offered MSI even when ProductVersion is unchanged.

Versioned PE files are commonly absent from MSI `MsiFileHash`, and an inner join may return only other MSI files. Therefore, the harvest step calls `MsiGetFileHashW` for the **actual staged Native file** (size=20) and stores the four DWORDs in `GLASSNATIVEMSIHASH` inside the signed MSI. If Native metadata is missing, ambiguous, or hash calculation fails, Settings packaging must stop. The older table-based method remains only as a fallback for older packages; never substitute an old hash for a failed current hash. Setup logs whether hashes were compared/different and both MSI content hashes. Missing metadata is reported with an explicit reason.

The installed-vs-offered prerequisite is not bypassed to avoid a version badge or because ProductVersion is unchanged.

## User-profile safety

Only loaded user hives under HKU are considered. Do not use account-deletion lookups, offline hive mounting, hive unloading, ACL rewrites, privilege bypass, or profile deletion. General cleanup of offline inventory is outside this procedure.

- Enumerate names directly under HKU read-only before opening SIDs.
- Skip a SID only when namespace enumeration confirms it is absent. If enumeration is unknown/fails, block removal.
- Open an enumerated SID with `KEY_READ` only; modify separately opened child theme/selector keys, not the hive root.
- If a key disappears between enumeration and open, enumerate again before treating it as absent. If it still exists but is unreadable, block removal.
- A missing theme selector key is not evidence of a custom-theme reference and must not be created for a retained user's profile. Open existing selector keys with `KEY_QUERY_VALUE | KEY_SET_VALUE`; never call `RegCreateKeyEx` in this path. Skip a confirmed missing key during readback and log that no key was created. Do not ignore `ERROR_ACCESS_DENIED` for existing keys.
- Read back with `KEY_QUERY_VALUE`; distinguish `open`, `set`, and `readback` errors in diagnostics. Existing values still require successful write and verification.

## Diagnostics and validation limits

A non-authorizing diagnostic mapping between Setup and the OS-native helper uses a fixed-width 32-byte payload with no pointers, a local PID/tick-based name, and a default same-user DACL. It reports separate active/HRESULT/COM/force/font/read/pathVerified results. Setup writes the result to its normal log after the helper exits. This data does not replace exit-code or style/profile checks; it is not persisted to disk or registry. An older Native helper rejects the new diagnostic argument, so removal stops; install the rebuilt helper rather than bypassing the check.

`pathVerified` means only that the path matched; it does **not** prove visible appearance or correct colors. An inactive no-op is reported separately. Detailed HRESULTs are available through DebugLog in debug Native builds; Setup logs the helper result in Release as well.

Linux mocks exercise the actual header/export and check ABI parity with C#, flags, STA, call order, fonts, failures/cleanup/readback, profile inventory, missing-key behavior, and Setup packaging metadata. They do not replace Windows validation of colors/scrollbars or a real uninstall. ASan/UBSan passes on the profile-inventory mock; Windows/MSVC/WiX acceptance must be performed on Windows. A mock PASS is not visual acceptance.
