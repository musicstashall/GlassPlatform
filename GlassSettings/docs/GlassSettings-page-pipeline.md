# GlassSettings — Page Operation Pipeline (Serialized Pipeline)

**For assistants:** Every **atomic** user operation on a detail page that touches **animation**, **registry writes**, **cosmetic UI** (preview, indicators), and a **notice** must use this pipeline — do **not** bypass it or reorder its phases.

Related documents: [GlassSettings-notices.md](GlassSettings-notices.md) (notice/defer), [DwmColorizationPage.md](DwmColorizationPage.md) (reference implementation: Composition), [GlassSettings-slider-commit.md](GlassSettings-slider-commit.md) (live sliders are **outside** the pipeline).

Code: [`SettingsPageOperationGate`](../../GlassSettings/Services/SettingsPageOperationGate.cs), [`SettingsPageOperationSequence`](../../GlassSettings/Services/SettingsPageOperationGate.cs); host: [`SettingsPageShell.Operations`](../../GlassSettings/Controls/SettingsPageShell.xaml.cs).

---

## Purpose

| Problem without the pipeline | Pipeline behavior |
|---|---|
| Notice flashes on every `MarkDirty` inside a transaction | One `FlushSessionNotice` in **NoticeSync** |
| RegWatch / external sync races our write | Defer evaluate/commit during gate phases |
| Preview and pivot animations interrupt each other | Serial queue + explicit phases + deferred preview timer |
| Concurrent pivot/toggle operations break the UI | `SemaphoreSlim(1)` — the second `RunSequenceAsync` **waits** |

---

## Required phase order

```mermaid
sequenceDiagram
    participant Caller
    participant Gate as SettingsPageOperationGate
    participant Anim as Animating
    participant Reg as RegistryMutation
    participant Cos as Cosmetic
    participant Notice as NoticeSync
    participant Idle as Idle

    Caller->>Gate: RunSequenceAsync
    Gate->>Anim: AnimatingAsync optional
    Gate->>Reg: RegistryMutationAsync
    Note over Reg: Write/Delete Reload settle x2 fingerprint
    Gate->>Cos: CosmeticAsync optional
    Gate->>Notice: NoticeSyncAsync optional
    Gate->>Idle: finally Phase=Idle Release
```

| # | Phase | Allowed | Forbidden |
|---|---|---|---|
| 0 | **Idle** | Live preview timer, notice, registry watch | — |
| 1 | **Animating** | Pivot transition, collapse expander, **parallel** UI animations (`Task.WhenAll`) | `WriteDwm*` / `DeleteDwm*`, `FlushSessionNotice` |
| 2 | **RegistryMutation** | `WriteDwm*` / `DeleteDwm*`, `Reload*`, `_loading`, `MarkDirty` | Cosmetic preview crossfade as the final notice flush |
| 3 | **Cosmetic** | Read-only refresh: preview states, indicators, chrome | Further registry writes; `FlushSessionNotice` |
| 4 | **NoticeSync** | **One** `FlushSessionNotice` / `RefreshProgrammatic` | — |
| 5 | **Idle** | Entered automatically in `finally` | — |

**Skipping phases** is allowed (e.g. a bool toggle without Animating). **Reordering phases** is not.

---

## API

```csharp
await PageShell.Operations.RunSequenceAsync(async seq =>
{
    // Optionally cancel competing legacy timers before the phases
    CancelExternalPreviewRefresh();

    await seq.AnimatingAsync(async () => { /* UI animation */ });

    await seq.RegistryMutationAsync(async () =>
    {
        SettingsSession.Current.WriteDwmDword(...);
        _loading = true;
        try { ReloadSomething(); }
        finally { _loading = false; }
    });

    await seq.CosmeticAsync(() => { /* preview, indicators */ });
    // Or: await seq.CosmeticAsync(async () => { await LongRunningCosmetic(); });

    await seq.NoticeSyncAsync(() => PageShell.FlushSessionNotice());
});
```

| Method | How long the async queue is held |
|---|---|
| `AnimatingAsync(Func<Task>)` | Until `work` completes |
| `RegistryMutationAsync` | Plus 2× `RunAfterUiSettledAsync` + `SyncFingerprintFromSnapshot` |
| `CosmeticAsync(Action)` | Synchronous; proceeds immediately |
| `CosmeticAsync(Func<Task>)` | Until the Task completes (crossfade, etc.) |
| `NoticeSyncAsync` | Synchronous |

`SettingsPageOperationGate.Current` is the static context for the active transaction (only inside `RunSequenceAsync`).

---

## Defer flags (check in page handlers)

| Property | True during phases | Typical page behavior |
|---|---|---|
| `ShouldDeferNotices` | Animating, RegistryMutation, Cosmetic | Do not open/flash notices; accumulate dirty state in the session |
| `ShouldDeferRegistryWatch` | Animating … NoticeSync | Defer RegWatch evaluate/commit |
| `ShouldBlockPageMutation` | Animating, RegistryMutation | Set `_deferredPreviewRefresh = true` instead of starting the preview timer |
| `IsBusy` | Any phase other than Idle | Reentrancy guard |

---

## Deferred preview (Composition pattern)

During defer, `Session_OnDirtyChanged`:

```csharp
if (SettingsPageOperationGate.Current?.ShouldDeferNotices == true
    || SettingsPageOperationGate.Current?.ShouldBlockPageMutation == true)
    _deferredPreviewRefresh = true;
else
    ScheduleExternalPreviewRefresh(); // 450 ms debounce, Idle-only path
```

**Cosmetic** after RegistryMutation: `FlushDeferredExternalPreviewRefresh()` — **states only** (`RefreshCompositionPreviewStatesFromRegistry`), with no second mode/crossfade update.

On entry to `RunSequenceAsync`, call `CancelExternalPreviewRefresh()` to stop a timer from the previous Idle period.

Crossfade guard: `SetCompositionVisibleMode(animate: false)` and the timer do **not** interrupt an active `UiElementCrossfade` (`IsAnimating`).

---

## Reference: GlassType pivot ([`DwmColorizationDetailPage`](../../GlassSettings/Pages/Dwm/DwmColorizationDetailPage.xaml.cs))

The only page using the complete phase set with parallel animation.

| Phase | Actions |
|---|---|
| Entry | `CancelExternalPreviewRefresh()` |
| **Animating** | Collapse expanders; `Task.WhenAll(PivotTabContentTransition, PrepareCompositionPreviewPivotAsync)` — read **registry states before crossfade**, not the UI gate |
| **RegistryMutation** | `CommitGlassTypeFromPivot`, `Reload*` |
| **Cosmetic** | Indicators, `FlushDeferredExternalPreviewRefresh()` |
| **NoticeSync** | `FlushSessionNotice()` — mirror sync through `EvaluatePinnedMirrorPolicy` (no separate dedup) |

**NoticeSync** (`Save` button, outside `RunSequenceAsync`): [`SaveAsync`](../../GlassSettings/Controls/SettingsSessionNoticeBar.xaml.cs) retracts yellow → commits → `RunAfterUiSettledAsync` ×2 → `InformationalLayoutSettleMs` (400 ms) → green informational mirror. While an informational epoch is active, `DirtyChanged(!dirty)` does **not** call `CloseNoticeImmediate`; pinned `SyncMirror` does not deactivate the shared host.

**GlassType pivot with unsaved changes after Save:** pivot `MarkDirty` → `FlushSessionNotice` → Yellow. The coordinator **must** retract a stale Green MirrorOnly entry **before** `ProjectHostAsync`; otherwise it can briefly present Green and then Yellow.

Programmatic sync (`SyncGlassTypePivotFromRegistry` in `Reload()`): update `_lastGlassTypePivotIndex` **before** `SelectedIndex`; `GlassTypePivot_OnSelectionChanged` exits when `_loading` is true. `CommitGlassTypeFromPivot` runs only for an explicit user selection.

Vista inactive split in preview: if `ColorizationColorInactive` exists, show two tint rectangles; the split does **not** use the expander gate (see [DwmColorizationPage.md](DwmColorizationPage.md)).

Preview crossfade duration is `PivotTabContentTransition.TabChangeTotalDuration` (500 ms).

---

## Other Composition transactions (no Animating phase)

| Operation | RegistryMutation | Cosmetic | NoticeSync |
|---|---|---|---|
| Composition bool toggle | Write/Delete + Reload | Preview, chrome | Always |
| Master OFF | Delete keys + Reload | Preview, chrome | Always |

---

## What does **not** use the pipeline

| Scenario | Why |
|---|---|
| Live slider / color-picker debounce | `SettingsSliderCommit`, `Task.Run` live write; `MarkDirty` on gesture commit |
| BaseColor / BaseOpacity pivot | UI transition + reload only, no registry transaction batch |
| External registry watch → preview timer | Idle path, 450 ms debounce |
| Navigate away / page `Reload()` | Not a user transaction |

A new detail operation combining **registry write + visible UI change + notice** must use `RunSequenceAsync` following the pattern above.

---

## Anti-patterns

| Do not | Why |
|---|---|
| Call `FlushSessionNotice` during RegistryMutation or Cosmetic | Notice appears before UI settles; flicker |
| Call `RefreshCompositionPreviewFromRegistry` (mode) during crossfade | Interrupts Storyboard; preview disappears |
| Call `BuildVistaPreviewState` with a gate for split during pivot | Gate still reflects Win7; jump after Reload |
| Call `ApplyState` on both crossfade layers mid-flight + FlushDeferred | Breaks blur pipeline |
| Start a second `RunSequenceAsync` “on top” without awaiting the first | Serial queue waits correctly; bypassing the gate with direct Write is **not OK** |
| Mix registry writes into Cosmetic | Violates phase contract |
| Upsert Yellow on the session strip without retracting Green MirrorOnly | Stale Green entry is re-presented by `ProjectHostAsync` before warning (flash on GlassType pivot) |

---

## Extending to new pages

1. Wrap the handler in `PageShell.Operations.RunSequenceAsync`.
2. Separate animation → registry → read-only cosmetic update → one notice sync.
3. In `DirtyChanged` / watch handlers, check `SettingsPageOperationGate.Current?.ShouldDefer*`.
4. Document the transaction in the page guide (as in [DwmColorizationPage.md](DwmColorizationPage.md)).
5. Add an entry to the “Adopters” table below.

### Adopters (code)

| Page | File | Transactions |
|---|---|---|
| DWM Composition | `DwmColorizationDetailPage.xaml.cs` | GlassType pivot, composition toggles, master OFF |
| DWM Appearance | `DwmGlassDetailPage.xaml.cs` | General / Window / Caption section gates |
| DWM System hub | `DwmSettingsHubPage.xaml.cs` | General settings gate, battery/safety checkboxes, DisabledHooks toggles, Hooks Default (RegistryMutation + NoticeSync, no Cosmetic); `IExternalRegistrySyncReloadable`, scope `DwmSystemScopeCatalog.AllScope(Hklm)` / `DwmPlatform` for RegWatch |
| Text and Fonts | `TextAndFontsPage.xaml.cs` | System-font pivot, gate OFF, font pick (RegistryMutation + NoticeSync); pivot change (Animating); SPI apply on Save via `SystemFontsApplyService`; `WindowMetricsRegistryWatchService` |

*These are the current `RunSequenceAsync` consumers.*

---

## Cross-effects

- External-sync settling is cancelled during pipeline phases ([GlassSettings-notices.md](GlassSettings-notices.md)).
- RegistryMutation always syncs the fingerprint after settling — `SyncFingerprintFromSnapshot: cancel settle` logs during pivot are expected.
- After `finally` returns to Idle, call `TryScheduleDeferredRegistryEvaluate()` if the registry watch was deferred.
