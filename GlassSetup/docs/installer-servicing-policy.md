# Controller servicing and lifecycle

The source implementation is described below. Portable mock tests do not replace
building and testing on Windows according to the
[acceptance matrix](controller-windows-acceptance.md).

## Runtime controller

- Before product operations, Checking selects the highest trusted compatible
  version among self/Active/download. On a tie, the installed Active is retained.
  A corrupt existing Active and an untrusted downloaded EXE cause refusal, not a
  downgrade.
- The protected `Installer/<SetupSHA256>` contains only Setup and Unins extracted
  from its resource. Both are checked for hash/publisher/Authenticode and
  architecture. `Active`, `Previous`, and `Pending` are strict 128 ASCII hex (two
  SHA256 hashes), published atomically through flush + rename. MSI Current/Retained
  and receipts are independent.
- A new process is launched only from the store, through CreateProcess with a
  whitelist of three inherited handles. The real parent, its publisher, canonical
  self, handles, and record are checked. READY means the window was created; the
  parent waits up to 30 seconds, publishes Active, and permits COMMIT. The message
  loop does not start before COMMIT. After COMMIT, READY is reset and reused for a
  second startup-success ACK. The parent waits up to another 30 seconds, saves
  Confirmed, and only then sends a second COMMIT to allow the child to continue
  product work.
- The child receives only the servicing protocol, permitted modify/product intent,
  no-self-update, and source-layout hint. EULA consent and product operations are
  not forwarded. The hint does not bypass independent validation of each MSI.
- The cache resolver, ARP refresh, and Settings use an independent Active; legacy
  Current is allowed only when Active is absent. Old entrypoint EXEs are removed
  after successful ARP refresh; MSI/CAB/receipts are not removed by this cleanup.
- Successful canonical startup removes old flat code directories; locked files are
  marked CleanupPending and retried on the next launch. On startup failure, verified
  Confirmed (or Previous during migration) is restored. The finalizer waits up to
  five seconds for the controller lock; if it remains held, cleanup is deferred to
  the next launch.
- Offline operation uses a trusted local controller; certificate trust must already
  be established. Authenticode uses cache-only chain retrieval without network
  revocation checking. Certificates are never added automatically.
- Removing the last product successfully through the cache-parent triggers an
  attempt to retire the controller. `GlassUnins.exe --remove-controller` retries
  that cleanup without removing products/profiles. Cleanup is refused if
  registrations remain, discovery fails, Setup/Unins is active, or a reboot pin is
  present. A locked old launcher remains inert as CleanupPending, without Active,
  process termination, or reboot-delete scheduling.

Verified by actual-source mock tests using simulated Win32 APIs, including staging,
atomic pointers, handoff, child barrier, trust gate, rollback, and locked-code GC.
This is **not** a Windows/MSVC/WiX/.NET build and does **not** validate real ACLs,
Authenticode, UAC, process races, reboot/crash recovery, or MSI acceptance. Do not
consider the full policy accepted until the
[Windows matrix](controller-windows-acceptance.md) has been completed.

## Sources, recovery, and cleanup

- Handoff v3 is marked by a separate data-only RCDATA resource. A new parent checks
  support before launch: v1/v2 Active at an equal or lower version migrates to a
  suitable new controller; a newer unsupported version is not downgraded. A new
  child launched by a verified v1 parent retains the old initial COMMIT barrier
  and confirms startup itself; the second ACK is required for a new parent; legacy
  parent compatibility is retained.
- `Confirmed` is the durable startup-success record, `Pending` is intent, and
  `Rejected` is the digest of a rejected candidate. Records use the same protected
  atomic-write format. If a transition to an unconfirmed Active is interrupted,
  verified Confirmed is restored; a rejected self/download is not selected again
  in place of a working installed controller. If no rollback target ever existed,
  only another verified forward attempt is possible; do not claim a rollback that
  cannot happen. A crash after writing Confirmed but before deleting Pending keeps
  the confirmed Active. A journal read/validation failure is not reported as a
  successful rollback.
- All new Setup/Unins processes hold a shared kernel file lease while running,
  including during MSI work and handoff. Retirement requires an exclusive lease in
  all sessions, the cache mutex, and absence of every managed/legacy registration.
  Active is revoked before best-effort code GC to avoid a reference to an incomplete
  pair. Old binaries without a lease do not gain new serialization guarantees.
- Before rotating Current, enumerate **all** its MSIs, not only products in the new
  plan. Exact originals are retained as `Retained/<distributionSHA256>.msi`; an
  existing digest target is revalidated. Retain only actual registrations or reboot
  pins; an unknown registration blocks release. A receipt stays with its MSI and
  is checked against distribution and LocalPackage digests. A legacy candidate
  without binding is never trusted automatically.
- GC re-enumerates context/SID/package identities for each source. If there is no
  registration, the MSI and sidecar may be deleted; if registration is unknown,
  retain them. On removal, source GC uses the same cache mutex as publication.
  SourceList is updated through the MSI API; the system Windows Installer cache is
  untouched.
- MSI 3010/1641 and SUT restart set a protected volatile HKLM reboot pin (single
  64-bit view). Sources/controller cannot be released before reboot. The volatile
  key disappears on reboot and does not depend on wall-clock time or process
  lifetime.
- Before launch, Settings checks owner/DACL/reparse/hash for the Active path; the
  legacy fallback also requires protected objects. The Native controller also
  checks publisher/Authenticode.

Limits: cleanup may remain Pending because of locks/unknown state; products are not
rolled back for that reason. The implementation performs bounded replay of its own
controller journal, not a universal Windows Installer crash transaction. Repair
capabilities are limited to complete original payloads actually retained. Failure
to write the reboot pin to the registry aborts the current cleanup; persistence
reliability when all system writes fail requires separate Windows fault-injection
testing.

## Catalog in the launch chain

Protocol resource v3 adds a per-launch `Catalog-<GUID>` snapshot to the protected
Installer store. It passes raw catalog bytes (up to 1 MiB), not an installation
decision. The child reads the snapshot only after validating the real parent and
canonical self; it accepts only a protected, non-reparse Catalog path and parses
the schema again with the same parser. Packages continue to be independently
checked for signature/hash/identity. If the received snapshot is empty or corrupt,
the final controller may make one bounded recovery request; explicit Retry starts
another check. The parent deletes the file after startup ACK; the finalizer removes
crash leftovers. The snapshot is not a permanent global cache shared by independent
launches.

FetchCatalog is serialized and uses an immutable result within the process;
inspection does not request `version.json` again. The bootstrapper hands off to the
final controller before expensive product-source inspection and does not transfer
an inventory report. After handoff, the child shows product inspection, not another
Setup update check. Native loading continues until WebView is ready; native
Checking is fallback only.

## Sources and product-update checks

A missing `<source>.sha256` (Win32 file/path-not-found) by itself indicates an
unbound candidate, not a publication error. Check for absence before diagnostic
TrustedPath: otherwise an opportunistic probe can poison publication context even
when rotate/register/GC succeeds. Other errors, unsafe ACL/reparse points, or
incorrect binding do not turn a legacy source into a trusted one.

The user's update run for four Settings/Platform x64/x86 MSIs completed with code 0,
but automatic module release was not accepted: Settings assistance was required.
Periodic cooperative queue wakes for actually detected holders and PID/module
logging were added to Watch. This neither hides holders nor proves that all Windows
hangs are fixed, and it is not the only mechanism: with explicit user consent, the
installer performs a two-stage release (unload, then normal shutdown with
termination of hung processes; Explorer is not terminated). See the Setup README.
