# Product states and actions in Setup

Setup displays installed and available products separately: Platform x64/x86,
Settings x64/x86, OpenGlass, OpenGlass Resources x64, and SecureUxTheme. Rules come
from `GlassSetup/src/GlassProductPlan.h`; discovery, package source, and execution
authorization are rechecked before changes, independently of UI state.

- An installed product with no selected action remains unchanged (Keep). Clearing a
  selection does not mean removal; Remove must be selected explicitly.
- Install/Update/Repair and Remove apply to individual products and architectures.
  Operations and dependencies appear in the summary; the presence of a product is
  not consent to modify it. Required warnings do not add a product automatically.
- Resources is a separate x64 MSI containing graphics files, not OpenGlass itself.
  Installing Resources requires a suitable OpenGlass state; orphaned Resources can
  be removed separately. The planner validates contents, source, and constraints.
- OpenGlass is serviced through the official EXE, and SecureUxTheme through its
  vendor-specific path; their transactions are not atomic parts of first-party
  MSI operations. Partial success and warnings must be shown, not presented as a
  single rollback. See [OpenGlass](openglass-official-install.md) for details.
- Optional global settings cleanup is offered separately and is unchecked by
  default. Profile cleanup and visual-style preparation during SecureUxTheme
  removal are different procedures: [cache and profiles](cache-profile-maintenance-contract.md).
- Original MSI locations and servicing, controller handoff, and trust boundaries
  are described in the [servicing policy](installer-servicing-policy.md). MSIs and
  the Windows Installer cache must not be treated as interchangeable.

The product action plan (`GlassProductPlan` / `GlassProcedurePlan`) is part of the
running wizard, not a development document. Actual MSI/vendor-installer behavior,
ACLs, profiles, and cancellation require [Windows VM testing](controller-windows-acceptance.md);
portable mocks simulate APIs and do not prove Windows behavior.
