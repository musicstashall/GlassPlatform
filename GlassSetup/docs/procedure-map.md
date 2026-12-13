# Setup: actions and operation boundaries

`GlassProductPlan.h` forms actions and constraints from detected states;
`GlassProcedurePlan.h` determines affected products, shutdown, and scanning. Before
execution, MSI, source, context, paths, and current state are checked again. This
map describes scope, not a guarantee of atomicity across different installers.

| Action | Scope |
|---|---|
| Keep | Does not authorize an MSI operation on the retained product. |
| Platform x64/x86 Apply or Remove | Affects the selected architecture and its required shutdown/scan/shell operations. |
| Settings x64/x86 Apply or Remove | Affects the selected MSI/Settings directory; shutdown and a Native scan of the corresponding platform may be required. |
| OpenGlass Apply or Remove | Official upstream installer/uninstaller and separate OpenGlass checks/shutdown; this is not a first-party MSI. |
| OpenGlass Resources Apply or Remove | Separate graphics-only x64 MSI; applicable dependencies are checked against actual and planned OpenGlass state. |
| SecureUxTheme Apply or Remove | Separate vendor path with state checks and default-style preparation on removal. |

Combinations account for selected rows and required dependency checks, but a
warning by itself does not authorize an additional action. Vendor/MSI operation
order, rollback, confirmed-change boundaries, and partial results depend on the
execution stage. Do not promise a single atomic rollback across external EXEs and
MSIs.

Source and controller policy is described in
[installer-servicing-policy.md](installer-servicing-policy.md); profile and cache
limits are in [cache-profile-maintenance-contract.md](cache-profile-maintenance-contract.md);
OpenGlass is covered in [openglass-official-install.md](openglass-official-install.md).
`procedure_plan_mock.py` and `setup_execution_plan_mock.py` do not replace
[Windows acceptance](controller-windows-acceptance.md).
