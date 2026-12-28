# Signing Glass Platform builds

A summary for the repository page is in the [README](../README.md). This document
covers the full set of signed artifacts and how signing is enabled during builds.

The author signs official Release builds with the Code Signing certificate
**`CN=Stanislav K.`**. It is currently a **temporary self-signed certificate**
(the private key exists only on the author's machine); migration to SignPath in CI
is planned. Signing points and verification procedures will remain unchanged; only
the fingerprint in the table below will change. With a self-signed certificate,
SmartScreen and UAC show “Unknown publisher”; this is expected. The signature
confirms the file's **authorship and integrity**, not the publisher's reputation.

**Signed artifacts:** all platform DLLs/EXEs (`Build\x64|x86\Release`),
`GlassSettings.exe` and `GlassUIStudio.exe` (single-file publish),
`GlassSettings.Native.dll`, `GlassUnins.exe`, four first-party MSIs (Glass and
GlassSettings x64/x86), and `GlassSetup.exe`. OpenGlass is installed using
the official upstream EXE, not a custom MSI; SecureUxTheme uses its official
upstream MSI. Visual resources for OpenGlass (`Resources/`) are delivered online
by `GlassSettings` rather than via an MSI. These packages are not signed with the Glass certificate; third-party
files inside them (OpenGlass, SecureUxTheme, WinUI/.NET/CRT) retain their authors'
signatures. The shell sparse-menu MSIX (`GlassShellSparse\GlassShellSparse.msix`)
is signed with the same developer certificate. Windows 11 registers the compact
menu only when this certificate is in the user's Trusted People store; otherwise,
the “Glass” item is registered as a classic menu item (under “Show more options”).
The installer does **not** add the certificate; the public
`DeveloperCodeSigning.cer` and instructions in `DeveloperCodeSigning.txt` are in
the install directory.

**Official developer certificate:**

| | |
|---|---|
| Subject | `CN=Stanislav K.` |
| SHA-1 thumbprint | `A801E5F5F430D6D19164C856F79B8EFD23F83EB8` |
| SHA-256 fingerprint | `1295F4BD2E1E7D710B380ECE573E8C3C021AE1E21C0E77174E5307E68A7DC93D` |
| Public certificate | `Shared/certs/DeveloperCodeSigning.cer` |
| Validity | 2026-11-01 .. 2031-11-01 |
| Builds signed | Builds dated 2026-11-01 and later |

**Verify a file:**

```powershell
Get-AuthenticodeSignature .\GlassSetup.exe |
  Format-List Status, StatusMessage,
    @{n='Thumbprint'; e={$_.SignerCertificate.Thumbprint}},
    @{n='Subject';    e={$_.SignerCertificate.Subject}},
    @{n='Timestamp';  e={$_.TimeStamperCertificate.Subject}}
```

- Authenticity is determined by matching **Thumbprint** against the table. For a
  self-signed certificate, `Status` will be `UnknownError`, not `Valid`, with a
  message about an untrusted root certificate. This is normal: Windows does not
  trust the publisher, but the signature is intact and belongs to this key.
- `HashMismatch` means the file was modified after signing; `NotSigned` means the
  file is not from an author-signed build. Do not run either file.
- In Explorer: file properties → “Digital Signatures” → “Details” → “View
  Certificate” → “Details” → **Thumbprint**.
- Do **not** install the `.cer` in “Trusted Root Certification Authorities”; it
  is unnecessary and not recommended.

**How build signing works:** `Shared/GlassSign.targets` (imported by
`Directory.Build.targets`; `GlassUnins`, where that import is disabled, imports the
file directly) and `Shared/scripts/Invoke-GlassSign.ps1` are the single entry point
for all artifacts. `GlassSign` modes (MSBuild property or `GLASS_SIGN` environment
variable): `Local` — default in Release; sign if the author's key is in
`CurrentUser\My`, otherwise emit warning `GSIGN001` and build unsigned (contributor
build); `Require` — key is mandatory; `Skip` — do not sign (Debug always uses
`Skip`). If the key is found, any signing failure fails the build. Before embedding
artifacts, `GlassSetup` also verifies MSI and Native DLL signatures. Verify the
complete set before publishing with:
`powershell -NoProfile -ExecutionPolicy Bypass -File Shared\scripts\Test-GlassSignatures.ps1`.

### Maintenance shell on a clean PC

On first launch, Setup publishes the maintenance shell to a protected
directory, even if the local and server versions match. It uses the same
self-signed contract as first-party MSIs: the certificate must exactly match the
signer of the running Setup, and Authenticode verification must succeed or return
only `CERT_E_UNTRUSTEDROOT` (`0x800B0109`). The same contract applies to a
downloaded Setup update after its size and SHA-256 are checked against the release
catalog; the Authenticode status and signer-comparison result are logged. Missing
signatures, corrupted files, a different signer, and all other verification errors
are rejected. Installing the certificate into the root store is not required for
this check; the check does not modify the certificate store. Separate explicit
consent to add the certificate to Trusted People for the compact MSIX menu is not
part of this process.
