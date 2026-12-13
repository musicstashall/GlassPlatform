# IDA: `SystemBackdrop::OnTargetConnected` call chain in `Microsoft.UI.Xaml.dll`

**Date:** 2026-05-08
**Binary:** `Microsoft.UI.Xaml.dll` from the **Windows App Runtime** installation (on the investigated machine, the same module found in GlassCore stacks/logs; offsets and names may shift when WASR is updated, though the call-chain logic is typical).
**Goal:** avoid repeating the investigation from scratch: trace from `put_SystemBackdrop` / Island hosts to `OnTargetConnectedImpl`, and retain practical IDA 9.x notes.

Related documents: [ExplorerXamlPopupPatchingAttempts.md](ExplorerXamlPopupPatchingAttempts.md), [ExplorerXamlIslands.md](../../ExplorerXamlIslands.md).

---

## 1. IDA navigation notes

| Situation | Action |
|---|---|
| List contains **60k+** functions | Do not browse **Functions**. Use **View → Names** (**Shift+F4**) and **Ctrl+F** for a substring (`OnTargetConnected`, `SystemBackdrop`, `interface_forwarder`). |
| **Address column on the left is missing** | The **Graph** view may be open (**Space**). Press **Space** again for the **text** listing, with addresses on the left. |
| Function is **collapsed** to one `COLLAPSED FUNCTION` line | Hover the line and press **Ctrl+NumPad+** to expand. Without a numpad, right-click the line and choose **Expand** or the equivalent command. |
| **`X` gives the wrong result or nothing** | In this environment, cross-references use **Ctrl+X**, not bare **X**. Put the cursor on the **address** of the first instruction (the `.text:…` column), not on operand **`arg_0`** or only on **`arg_0`**; otherwise IDA shows references to a stack slot inside the function. |
| Need **all references to a symbol** | **Names** → right-click the name → cross-references / jump to xref (wording depends on version). |
| Move from the **xref dialog** to a caller | Double-click or press **Enter** on a row containing **`call` / `jmp`**; the listing cursor moves to that instruction. |
| Go back | **Alt+Left** (navigation history). |
| **Ctrl+X** shows only **`.rdata` / `vftable` / `dd rva`** | These are pointers and vtables, not direct `call`s. Public WinRT code often calls indirectly through a vtable; look for **code** references (`p`) or start from a `…::put_*Impl` method where `.text` calls are visible. |

---

## 2. Call chain (top to bottom)

Levels from the **public backdrop setter** down to the implementation:

0. **Who calls `DesktopWindowXamlSource::put_SystemBackdropImpl` (DWXS):**
   - **`ctl::interface_forwarder<… IDesktopWindowXamlSource, DesktopWindowXamlSourceGenerated>::put_SystemBackdrop`** (**+0x13**) — the **WinRT/COM** path (external `put_SystemBackdrop` on the interface).
   - **`DirectUI::DesktopWindowImpl::put_SystemBackdropImpl`** (**+0x1C**) — the generic implementation for a “desktop” window delegates to `DesktopWindowXamlSource::put_SystemBackdropImpl`.

1. **`DirectUI::DesktopWindowXamlSource::put_SystemBackdropImpl`** and, in parallel, **`DirectUI::XamlIsland::put_SystemBackdropImpl`** both call **`InvokeOnTargetConnected`** around **+0x163** from entry (a similar generated pattern).

2. **`DirectUI::SystemBackdrop::InvokeOnTargetConnectedFromCore`** (**+0x7D**) — an internal path from the XAML core (`CDependencyObject*` in the signature), also calling `InvokeOnTargetConnected`.

3. **`DirectUI::SystemBackdrop::InvokeOnTargetConnected`** — a thin wrapper: `OnTargetConnectedProtected` → check `HRESULT`; call `OnFailure_404_` on failure.

4. **`DirectUI::SystemBackdropGenerated::OnTargetConnectedProtected`** — branches on `ctl::ComBase::IsComposed`:
   - **true:** `QueryInterface` → `ISystemBackdropOverrides` → `pVirtuals->OnTargetConnected` (vtable → `interface_forwarder`);
   - **false:** direct call to `SystemBackdropGenerated::OnTargetConnected`.

5. **`ctl::interface_forwarder<… ISystemBackdropOverrides, SystemBackdropGenerated>::OnTargetConnected`** — thunk adjusts `this` (including a null-aware mask) and `jmp`s to step 6.

6. **`DirectUI::SystemBackdropGenerated::OnTargetConnected`** — telemetry when `Microsoft_Windows_XAMLEnableBits` is set, checks `target` / `xamlRoot`, calls `DependencyObject::CheckThread`, then `DirectUI::SystemBackdrop::OnTargetConnectedImpl`.

7. **`DirectUI::SystemBackdrop::OnTargetConnectedImpl`** — remaining connection logic (next level to investigate in IDA if needed).

---

## 3. Recorded cross-references (reference snapshot)

- **`SystemBackdropGenerated::OnTargetConnected` (entry):**
  - `interface_forwarder::OnTargetConnected` +0x10: **`jmp`** (tail call).
  - `OnTargetConnectedProtected` +0x85: **`call`**.

- **`SystemBackdropGenerated::OnTargetConnectedProtected` (entry):**
  - `SystemBackdrop::InvokeOnTargetConnected` +0x6: **`call`**.

- **`SystemBackdrop::InvokeOnTargetConnected` (entry):**
  - `DesktopWindowXamlSource::put_SystemBackdropImpl` +0x163: **`call`**.
  - `XamlIsland::put_SystemBackdropImpl` +0x163: **`call`**.
  - `InvokeOnTargetConnectedFromCore` +0x7D: **`call`**.

- **`DesktopWindowXamlSource::put_SystemBackdropImpl` (entry), 2026-05-08:**
  - `ctl::interface_forwarder<ABI::Microsoft::UI::Xaml::Hosting::IDesktopWindowXamlSource, DirectUI::DesktopWindowXamlSourceGenerated>::put_SystemBackdrop` +0x13: **`call`** — public **vtable / WinRT ABI** path for `IDesktopWindowXamlSource::put_SystemBackdrop`, followed directly by `put_SystemBackdropImpl`.
  - `DirectUI::DesktopWindowImpl::put_SystemBackdropImpl` +0x1C: **`call`** — the generic desktop-window implementation forwards to the concrete `DesktopWindowXamlSource::put_SystemBackdropImpl`.

**Example VAs from the session snapshot:** `OnTargetConnected` — **`0x1805B44E8`**; `InvokeOnTargetConnected` — **`0x180695990`**; listing address of `call OnTargetConnectedProtected` — **`0x1805B4689`**. Do **not** rely on these addresses on other builds; use names and in-function offsets only as guides.

---

## 4. Hex-Rays pseudocode, summarized

### `interface_forwarder::OnTargetConnected`

Returns **`SystemBackdropGenerated::OnTargetConnected(adjustedThis, …)`**, where `adjustedThis` is `this` adjusted to the `SystemBackdropGenerated` base and nulled when `this == nullptr` (equivalent to `neg/sbb/and` in assembly).

### `SystemBackdropGenerated::OnTargetConnected`

- Optionally calls `XamlTelemetry::PublicApiCall` when the `Microsoft_Windows_XAMLEnableBits` bit is set (the sample checks `& 0x8000000`).
- Calls `OriginateError` when `connectedTarget` / `xamlRoot` is `nullptr` (an `E_INVALIDARG`-style code, `0x80070057`).
- Calls `DependencyObject::CheckThread`.
- Calls `SystemBackdrop::OnTargetConnectedImpl`.
- Errors go to `OnFailure_404_`.
- Repeats telemetry on exit when the same bit is set.

### `SystemBackdropGenerated::OnTargetConnectedProtected`

- **Composed branch:** `do_query_interface<ISystemBackdropOverrides>` → `Release` at the end when `pVirtuals` is non-null.
- **Non-composed branch:** calls `OnTargetConnected` directly.
- `_mm_lfence` precedes `OnFailure_404_` on error paths (a typical mitigation pattern).

### `SystemBackdrop::InvokeOnTargetConnected`

One call to `OnTargetConnectedProtected`, followed by `HRESULT` handling and `OnFailure_404_` for a negative result.

### `DesktopWindowImpl::put_SystemBackdropImpl`

- `DesktopWindowXamlSource::put_SystemBackdropImpl(this->m_desktopWindowXamlSource.ptr_, systemBackdrop)` follows the chain already described (`InvokeOnTargetConnected` and below), but obtains the Island/DWXS `this` pointer from `m_desktopWindowXamlSource`.
- `_mm_lfence`; on error, `OnFailure_404_`.
- On success, it also calls `DesktopWindowImpl::SetXamlIslandRootBackground(this, nullptr, systemBackdrop)` to associate the Island root background with the supplied `ISystemBackdrop`; failure again calls `OnFailure_404_`.
- **Conclusion:** the `DesktopWindowImpl` path is not a separate backdrop implementation; it wraps DWXS `put_SystemBackdropImpl` and updates the root background.

### `DesktopWindowImpl::SetXamlIslandRootBackground`

- Has two incoming `.text` call paths:
  - `DesktopWindowImpl::put_SystemBackdropImpl(MS.UI… ISystemBackdrop *)` +0x32;
  - `DesktopWindowImpl::put_SystemBackdrop(Windows… ICompositionBrush *)` +0x3F.
  This is the shared point for the new `ISystemBackdrop` and legacy/brush (`ICompositionBrush`) background paths.
- Hex-Rays logic: get the Island root's `m_pDO`; if both backdrop and brush are absent, clear an internal flag and call `CPanel::NWSetBackgroundDirty`. Otherwise call `Theming_TryEnableHostBackdropBrush(this->m_hwnd)` and update the flag on `m_pDO`. Errors go to `OnFailure_404_`; finally release `xamlIslandRoot` via `ComPtr::InternalRelease` / `Release`.
- **Conclusion:** after `DWXS::put_SystemBackdropImpl` succeeds, the host also synchronizes the Win32 HWND (`Theming_TryEnableHostBackdropBrush`) and marks the Island root panel dirty.

**Import:** `__imp_Theming_TryEnableHostBackdropBrush` is a function from an external DLL (IAT). In `Microsoft.UI.Xaml.dll`, **Ctrl+X** on the import usually shows two rows for the same `call` (`r` / `p`: reading the IAT slot and the call itself). This module often has no other callers; check which module exports the symbol with `dumpbin /imports Microsoft.UI.Xaml.dll` or set a debugger breakpoint.

## 5. What to do next in a new investigation

1. For `DesktopWindowImpl` / `interface_forwarder::put_SystemBackdrop`, **Ctrl+X** on entry may show only `.rdata` / vtable references; use **F5** for the full path (see `DesktopWindowImpl::put_SystemBackdropImpl` above). Then search for property/generated calls or use **Ctrl+X** on methods that have `.text` calls.
2. For `InvokeOnTargetConnectedFromCore`, use **F5** and **Ctrl+X** from entry to find callers in the XAML core (reconnection, root changes, etc.).
3. For `OnTargetConnectedImpl`, use **F5** and inspect internal calls for Composition / BackdropLink (correlate with GlassCore logs `defer-pre` / `ContentExternalBackdropLink`).
4. Repeat for `XamlIsland::put_SystemBackdropImpl`: **Ctrl+X** from entry usually finds the Island's `interface_forwarder` and its own parent `…Impl`.

---

## 6. Outside the repository

Example MUX/WASR report scripts: `C:\\Users\\<user>\\Documents\\IDA-test\\mux_ida_collect.py`, `mux_ida_report.txt`. These are not part of GlassProject; update paths manually when moving to another machine.
