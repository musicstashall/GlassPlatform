# Shared Settings shortcut during partial removal

## Implementation scope

Integrated with Setup and standalone GlassUnins. When removing one Settings
architecture while retaining the other, the shared
`GlassPlatform\GlassSettings.lnk` must point to the retained
`GlassSettings\GlassSettings.exe`. This is **not** a general retargeting of all user
shortcuts and is not a full GlassUnins MSI transaction.

Shared mechanisms are `GlassInstallRemoval::PrepareSettingsShortcutRetarget`,
`Commit`, and `Restore`. Setup uses its MSI/file rollback; GlassUnins coordinates
shortcut handling with the actual removal state of the selected MSI.

## What is preserved and checked

- Roots come from verified registrations, not an arbitrary shortcut. Partial
  removal is refused if both Settings architectures resolve to the same root.
- A missing shortcut is not recreated. A shortcut already pointing to the retained
  architecture is not rewritten. A foreign target, reparse point/directory, or
  unsafe path is refused before product removal.
- A modified copy of the original `.lnk` is prepared, not a new standard shortcut.
  The target and only working-directory/icon values corresponding to the original
  standard target are changed. Custom working directory/icon, arguments, description,
  hotkey/show mode, and other data are preserved by loading the original link.
- The default stream of the same object is modified under a held handle that
  prevents concurrent writing/deletion. Before writing, the original bytes,
  security, presence of an ordinary retained EXE, and path safety are rechecked.
  Owner/ACL/ADS are not replaced through delete/create. This is not a separate
  EXE signature or hash check.

## Additional GlassUnins protocol

1. For partial Settings Remove, inspect the **unselected** architecture too,
   including expected absence: MSI context, protected root, local baseline, and
   registered file paths. It is not added to the removal list.
2. Prepare/serialize the shortcut before shutdown. After cancellation is closed,
   but before any MSI operation, recheck the retained architecture's baseline and
   switch the link to it. Recheck the baseline again before each MSI being removed.
3. All normal exits and exceptions in the mutation phase go through the finalizer.
   If the selected Settings MSI was not processed or remains registered after MSI
   failure, restore the shortcut's original bytes/metadata.
4. If the selected MSI has already been removed, do **not** roll back a successful
   retarget to the removed EXE even if a later ARP/cleanup step fails. Verify the
   remaining MSI; do not turn the original operation result into success.
5. If restoration or final validation fails, preserve the protected workspace with
   the MSI baseline, original shortcut/security, and prepared shortcut. Report its
   path in the error and log; do not delete these temporary files as ordinary junk.

If the link cannot be changed before the first MSI, do not begin removal. GlassUnins
does not automatically reinstall other MSIs that were already processed; a partial
result remains partial. Do not bypass context/source checks or unsafe paths.

## Tests and remaining limits

- `tests/unins_shortcut_retarget_mock.py` exercises the actual GlassUnins commit
  boundary and finalizer with fake APIs: retained/absent MSI, errors before MSI,
  MSI failure with registration retained or already removed, later-stage failure,
  restoration/baseline-check refusal, and recovery-workspace preservation.
- `tests/shortcut_retarget_mock.py` exercises actual stream/commit/restore
  functions with a fake file API: concurrent bytes/security changes, failed/short
  writes, truncate/flush, restoration, and RAII ownership. This is not a Windows
  COM/ACL test.
- Durable journal/automatic recovery after a crash/reboot is not implemented. Do
  not claim a crash-safe or fully atomic MSI+shortcut transaction.
- This stage does not replace the earlier path for removing a shortcut when both
  Settings products are removed, and does not add safe discovery of arbitrary
  unknown installation roots.

## Windows acceptance for the new revision

In an isolated VM, install both Settings architectures; remove x64 while retaining
x86, then test the reverse. Check target, custom arguments/icon/working directory,
owner/ACL/ADS, and launch of the retained application. Repeat with missing, already
correct, foreign, and concurrently modified links; inaccessible retained EXE;
changed/inaccessible registration/cache for the other architecture; MSI, ARP, and
shortcut-write failures; cancellation before the removal boundary; and reboot
required. Verify that failed restoration preserves the specified workspace. The
new implementation has not yet been validated by these Windows tests.
