# Build signing: author key, PC migration, and recovery

The user-facing contract (what is signed and how to verify it) is in the root
`README.md`, “Build signing” section. Build mechanics are in
`Shared/GlassSign.targets` and `GlassSetup/README.md`. This document covers
operations by the key owner.

## What is stored where

| | |
|---|---|
| Certificate | `CN=Stanislav K.`, SHA-1 `A801E5F5F430D6D19164C856F79B8EFD23F83EB8`, valid through 2031-11-01 |
| Private key | Only in the author's Windows machine certificate store: `Cert:\CurrentUser\My\A801E5F5…3EB8` |
| Key backup | `DeveloperCodeSigning.pfx` (password-protected), outside the repository on external media/cloud; store the password separately |
| Public certificate | `Shared/certs/DeveloperCodeSigning.cer` — in the repository; contains no secrets |
| Thumbprint pin | `Shared/GlassSign.targets` → `<GlassSignThumbprint>` and the table in `README.md` |

There must be no `*.pfx` files in the working copy (`.gitignore` excludes them, but
do not put them there in the first place).

The same certificate signs the shell context-menu sparse MSIX
(`GlassShellSparse\GlassShellSparse.msix`), and its Subject **must equal**
`Identity@Publisher` in both `GlassShellExt/Package/AppxManifest*.xml`
(`CN=Stanislav K.`), as required by MSIX. This determines package family
`GlassProject.GlassShellMenu_83517z3ecdax2` (`GlassShellMenuConstants.h`); verify
with `python GlassSetup/tests/sparse_identity_mock.py`. There is no separate
“dev” certificate for MSIX. Without the author's key, the MSIX is unsigned
(classic menu fallback on Windows 11).

## Windows 11 compact menu: developer certificate on the user's machine

Windows registers the sparse package only if its publisher's certificate is in
`LocalMachine\TrustedPeople`. Installing the certificate is always an explicit
user choice:

- **Setup** (Windows 11 x64) displays a separate “Developer certificate” page
  explaining what the certificate is and why it is needed; the user can decline.
  With consent, the helper (`GlassSettings_ShellSignerTrustSetupV1W`) adds the
  certificate from the `GlassShellSparse.msix` signature to
  `LocalMachine\TrustedPeople` — the only code path that writes it
  (`ShellSparsePackage::TrustSparseSigner`). If declined, normal operation
  continues with the classic menu.
- **GlassSettings → System:** an untrusted-certificate notice has a link to “Install
  developer certificate and enable compact menu” and a link to the folder
  containing the certificate file.
- **EULA** (RU/EN, “Developer certificate” section) explains the certificate, its
  purpose, and the right not to install it.
- **GlassUnins never removes the certificate** — it remains in the store until the
  user manually removes it through `certlm.msc` → Trusted People.
- The build does not create or export certificates (`New-SelfSignedCertificate`,
  `Import-Certificate`, etc. are prohibited).

Manual fallback procedure (for the author only) uses the same file:

```powershell
Import-Certificate -FilePath .\Shared\certs\DeveloperCodeSigning.cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople
```

User instructions are in `Shared/certs/DeveloperCodeSigning.txt` (installed in the
platform root next to the `.cer`).

## Moving to a new PC or reinstalling Windows

Required: `DeveloperCodeSigning.pfx`, its password, and a repository clone. Nothing
else from the old system is needed.

1. Install Visual Studio with the C++ workload and Windows SDK (`signtool.exe` is
   included in the SDK), and WiX as for a normal build.
2. Import the key into the current user's store (no administrator privileges):

   ```powershell
   Import-PfxCertificate -FilePath <path>\DeveloperCodeSigning.pfx `
     -CertStoreLocation Cert:\CurrentUser\My -Exportable -Password (Read-Host -AsSecureString 'PFX password')
   ```

   `-Exportable` allows creating another backup from this machine.
3. Verify that the key is present and is the expected certificate:

   ```powershell
   Get-Item Cert:\CurrentUser\My\A801E5F5F430D6D19164C856F79B8EFD23F83EB8 | Format-List Subject, HasPrivateKey, NotAfter
   ```

   Expected: `HasPrivateKey : True`. If `Get-Item` finds nothing, the import went
   to another store (for example, under another user or with administrator
   privileges into `LocalMachine`).
4. **Rebuild** Release|x64, then Release|x86. Output should contain lines such as
   `GlassSign: [Project] signed (timestamp …)`.
5. Verify the complete artifact set:

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\Shared\scripts\Test-GlassSignatures.ps1
   ```

   The final line should be
   `RESULT: all first-party artifacts are signed by the expected certificate.`

Do **not** run `New-GlassSelfSignedCert.ps1` when migrating: it creates a new key
with a different thumbprint.

## Old PC

If the old system will remain in use but no longer needs to sign builds, remove the
key and private portion:

```powershell
Remove-Item Cert:\CurrentUser\My\A801E5F5F430D6D19164C856F79B8EFD23F83EB8 -DeleteKey
```

Before doing so, verify that the `.pfx` opens with its password (for example,
`Get-PfxCertificate <path>\DeveloperCodeSigning.pfx`).

## Key lost (neither store nor `.pfx` available)

The key cannot be recovered; issue a new certificate. This is a user-visible event.

1. Run `powershell -NoProfile -ExecutionPolicy Bypass -File .\Shared\scripts\New-GlassSelfSignedCert.ps1` (`-Force` is not needed on a machine without the old key).
2. Immediately back up the new key (the script prints the command).
3. Update the pin in `Shared/GlassSign.targets` → `<GlassSignThumbprint>` and the
   certificate table in `README.md`. Do not remove the old thumbprint from README;
   move it to “previous certificates” with dates, since previously published builds
   are signed with it.
4. Commit the new `Shared/certs/DeveloperCodeSigning.cer` (the old `.cer` may be
   kept alongside with a date suffix) and update the thumbprint/validity in
   `Shared/certs/DeveloperCodeSigning.txt`.
5. If the Subject changed, update `Publisher` in both `AppxManifest*.xml` files,
   `kSparsePublisher`, and `kSparsePackageFamilyName` in
   `GlassShellMenuConstants.h` (the new family is printed by
   `sparse_identity_mock.py`). Existing sparse-package registrations are not
   migrated.
6. Rebuild both architectures and run `Test-GlassSignatures.ps1`.

## Expiration (2031-11-01)

Timestamped signatures remain valid after the certificate expires; old releases do
not “break”. Issue a new certificate 1–2 months before that date for new builds,
following “Key lost” above. The old key can be removed after the first successful
release.

## Build-signing errors

| Message | Cause | Action |
|---|---|---|
| `warning GSIGN001` | Pinned key not found in `CurrentUser\My` / `LocalMachine\My` | Follow steps 2–3 above; the build proceeds unsigned |
| `error GSIGN107` | Store contains a `CN=Stanislav K.` key with a different thumbprint | Wrong `.pfx` imported, or a new key was created accidentally — remove the extra key (`Remove-Item … -DeleteKey`) |
| `error GSIGN101` | `signtool.exe` not found | Install Windows SDK or set `GLASS_SIGNTOOL` to its full path |
| `warning GSIGN002` | No timestamp server responded | Network unavailable; for a deliberate offline build use `GlassSignNoTimestamp=true`, otherwise retry later |
| `error GSIGN106` in GlassSetup | Unsigned MSI/DLL was included in the payload | Rebuild the phase that creates it (x64 for `*-x64.msi`, x86 for `*-x86.msi`) |

## Migrating to SignPath (or another external signer)

Signing points and verification remain unchanged: CI builds with `GlassSign=Skip`,
the signer signs the same files in the same order (PE and MSI, then
`GlassSetup.exe`), and `Test-GlassSignatures.ps1 -Thumbprint <new>` verifies the
bundle. Repository changes are limited to the pin in `GlassSign.targets`, README
table, `.cer`/`.txt`, and — if the Subject changes — Publisher/package family for
the sparse package (see above).
