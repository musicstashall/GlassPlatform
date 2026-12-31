# Window groups: several windows of one process in a project

Status: **stages A and B implemented** (capture is additive, the forest, the
per-group monitor and the aggregate notice are in the studio); stages C–E are
still a design. §4.2 keeps the stored-key vocabulary for stage D, while the
shipped matcher recognises a window by its **model** and needs no new stored
field — see §5.1. The checklist at the end stays a plan, not an acceptance
matrix: items move into [StudioAcceptance.md](StudioAcceptance.md) when their
stage lands.

Related: [ProjectFormat.md](ProjectFormat.md) (archive and window map),
[StudioUi.md](StudioUi.md) (tree, markers, notices),
[TraceAnalysisPipeline.md](TraceAnalysisPipeline.md) (capture and projection).

## 1. Handles and `tree.json`

`tree.json` carries **no window handles and must never carry them**. A node is
`{id, parentId, class, title, controlId, isPopup, style, exStyle, left, top,
right, bottom}` (`TreeSnapshotNode`); the v1 `hwnd` field was dropped from the
format, and `studio_projects_contract.py` pins that the snapshot model does not
mention a handle at all.

Handles live only in memory, in `WindowNode.Hwnd`, for the tree that is currently
shown. What happens when the target window is found in an open project:

1. `BindLiveProjectTargetCoreAsync` builds a live tree from the target window
   (`WindowProbe.BuildTree`) — every node gets the handle it has **right now**.
2. `AssignLiveMapIds` converts that tree into `MapWindow` data (no handles) and
   calls `WindowMap.ResolveIds`, which hands out stored ids to the nodes that
   match and fresh `wNNNN` ids to the rest.
3. The working map (`_draftViewMap`) is updated: matched entries get the new
   `title`, `style` and rectangle of the live window under the **same** id, new
   nodes are appended, entries with no live counterpart stay in the map as dead
   and are grafted into the shown tree as offline nodes.
4. `tree.json` is written from that map (`BuildMapSnapshot` → `ToSnapshot`) on
   the next save — again without a single handle.

So a project survives the target process restarting, moving the window, or
recreating every HWND: nothing in the archive depends on a handle. Two handles are
written at all: `targetHwnd` (with `targetPid` and `targetClass`) inside a
`.trace` header, and `mainWindow` in the session card, which names the studio's own
window and lives in the working copy rather than in the archive. Both are
explicitly diagnostic — the authoritative trace binding is `windowId`, the
window-map id. Old traces keep an old handle; nothing reads it for identity.

**Decision: handles stay out of the project.** An HWND is process-scoped and the
system recycles the value for unrelated windows, so a stored handle is both
useless after a restart and dangerous before one — it would silently point at
somebody else's window. If a handle is ever useful for support, it belongs in
`StudioLog`, not in the archive.

The consequence worth stating up front: the project cannot tell *which* window of
the process it belongs to from handles, and today it does not try — that is the
defect in §3.

## 2. What identifies a node today

Inside one window, identity is the map id, and matching a live tree to the map is
positional inside groups keyed by `(normalised class, controlId)`; the title is
deliberately not part of the key because it changes per document. This works
because the tree under one top-level window is a hierarchy, where position plus
class is a good fingerprint.

The *root* of that hierarchy is matched by exactly the same pair
(`WindowMap.IsSameWindow`: class and controlId), and only **one** stored root is
considered at a time (`roots.FirstOrDefault(r => IsSameWindow(r, root))`). That
is where a process with several windows breaks.

## 3. The defect: several windows of one process

Reference case A — Explorer. Several folder windows are top-level
`CabinetWClass` windows, and their `ControlId` is 0. Consequences:

- `FindLiveTargetRoot` returns the first visible top-level window of the exe in
  z-order, so which folder window the studio analyses depends on the z-order and
  changes while the user works.
- `IsSameWindow` compares class and controlId only, so **any** folder window
  matches the stored root. The stored subtree of folder `Documents` is therefore
  re-bound, node by node, onto the live tree of folder `Downloads`: stored nodes
  reuse their ids (positional `(class, controlId)` matching), `title` is
  overwritten on save, and the stored traces of one document appear under the
  other. History is not lost from disk, but it is silently aliased to a different
  window.
- Locking another window of the same process (the probe locks a window, and the
  project filter only checks the exe name) runs the same path: `OnProbeLockedCore`
  → `AssignLiveMapIds` → the same aliasing.
- If the second window has a different class (`ExploreWClass`, a dialog, a UWP
  `ApplicationFrameWindow`), the map takes the opposite branch: nothing matches,
  every live node gets a fresh id, and the whole stored map becomes dead — all
  trace history detaches at once.

Reference case B — a WinUI or UWP app with two windows (`ApplicationFrameWindow`,
normalised to `WinUI_Frame`): the same failure with the same cause.

None of this is visible in the UI: the target pill says `exe · arch`, the window
tree shows one window, and nothing tells the user which window of the process is
being analysed or that a second one exists.

## 4. Architecture: window groups

### 4.1 Vocabulary

| Term | Meaning |
| --- | --- |
| Process target | `targetExe` + `targetArch` — what the project is bound to; unchanged |
| Window group | One top-level window (the *owner*), its owned popups and its whole child hierarchy — exactly what `WindowProbe.BuildTree(owner, hwnd)` produces |
| Active group | The group whose tree the studio currently shows and whose window the probe aims at |
| Stored group | A group recorded in the map: its root entry plus its subtree |
| Forest | All groups of the target that the project knows: live, minimized and closed |

A project is therefore a *process build plus a forest of window groups*, not a
single window. A node id remains globally unique inside a project, and a group is
the subtree hanging from one root entry (`parentId` empty).

### 4.2 Group identity

Group identity follows the same philosophy as node identity: a synthetic id is
asserted once and then matched by content, never re-derived from volatile data.

- The map stores a synthetic `windowKey` (`g0001`, `g0002`, …) on the root entry,
  generated like `wNNNN` ids. It never changes for a group.
- A stored group also keeps the attributes it was matched by: `class` (already on
  the entry), `title`, `controlId`, `windowOrdinal` (1-based index among the
  process's windows of the same class at capture time, in `EnumWindows` order).
- Matching a set of live windows to stored groups is a one-to-one assignment by
  score, computed in this order:
  1. normalised `class` must be equal (hard filter);
  2. title signal: exact equal → 3, case-insensitive/trimmed equal → 2, one
     contains the other → 1, else 0;
  3. `windowOrdinal` equal → +1;
  4. stored group equal to the remembered `preferredWindowKey` → +1;
  5. ties: lower ordinal, then older `windowKey` — deterministic, no z-order.
  A pair is accepted above a threshold (title signal ≥ 1, or exact ordinal with an
  empty title on both sides). Unmatched live windows create new groups with fresh
  keys; unmatched stored groups become **closed** and keep their key, their
  subtree and their traces.
- The last rule is the fix: a stored group is never re-bound to a window whose
  identity did not match, so one Explorer folder can no longer steal another's
  ids and traces. The user keeps a manual override (4.4) for renames and edge
  cases.
- Inside a matched group the existing positional matching is used unchanged.

Titles are a *signal*, not a key: renaming a folder keeps the group because the
ordinal, class and the preferred flag usually still match; if nothing matches, the
group stays closed and the user can bind it by hand instead of losing data
silently.

**What shipped in stage A instead of the stored key.** The in-memory group
identity is a *model signature*: normalised root class, trimmed title and the
shape of the hierarchy (normalised class and `controlId` of every node, in walk
order, hashed). Reopening the same window reproduces the model, so its group is
updated in place; a different folder, document or dialog produces a different
model and therefore a new group. Pairing a live window with a stored map root is
one-to-one: the class is the hard filter, the title is the signal (exact → 2,
trimmed/case-insensitive → 1, different → 0), and a claimed entry is never handed
out twice. Consequence, which is the actual defect fix: two `CabinetWClass`
windows can no longer share one stored root, an extra window of the same class gets
fresh `wNNNN` ids, and a stored root with no live counterpart stays dead (it
becomes a closed group). No new field is written, so the format stays v2 and
`windowKey`/`windowOrdinal` remain stage D work.

### 4.3 In-memory model and the tree

```
MainWindow
└── TargetForest (target process: exe · arch · pid)
    ├── TargetWindowGroup  g0001  CabinetWClass "Documents"  Live       ← active
    ├── TargetWindowGroup  g0002  CabinetWClass "Downloads"  Minimized
    └── TargetWindowGroup  g0003  CabinetWClass "Archive"    Closed (stored only)
```

- `TargetWindowGroup`: `Hwnd` (zero for a closed group), `Key`, `Root`
  (`WindowNode` live or offline), `State`, `IsActive`. Shipped as
  `MainWindow.CapturedWindowGroup` (`Hwnd`, `Root`, `Signature`, `ClassName`,
  `Title`, `MapId`, `LastState`) in `MainWindow.WindowGroups.cs`; the group list
  order is the capture order and therefore the tree order.
- `_treeRoot` becomes the forest root: with exactly one group it *is* that
  group's root (today's look, no new level); with several it is a synthetic
  container node naming the target (`exe · pid`), whose children are the group
  roots. The container is a `WindowNode` with `IsGroupContainer = true` and no
  handle: it carries no marker of its own, and the availability walk skips it
  instead of calling `IsWindowVisible(0)`. The offline path builds the same
  container from the closed groups, so a project without a live window shows the
  windows it was captured with (`BindOfflineForest`) rather than one synthetic
  node per snapshot.
- Group rows use the existing markers; a closed group is a container row with the
  red `missing` marker and its stored subtree under it, fully selectable.

### 4.4 Active group, selector and pill

- The **active group** is the analysis root: the tree shown, the element card, the
  trace lists and the capture target.
- It is chosen by: the locked window (the user aims and locks a window of the
  process — the most natural gesture), the selector, or the remembered choice on
  open (`preferredWindowKey` from the archive, then `activeWindowKey` from the
  session card).
- The **selector** is a flyout in the tree card header next to the path row: one
  row per group with its label (`title` or class), its class and its state
  (`live`, `minimized`, `closed`). Choosing a closed group shows its offline tree;
  choosing a live one binds it. A secondary command on a closed group binds it to
  a live window of the same class when the automatic match declined (manual
  override for renames).
- The **pill** reads `exe · arch` with one group, and `exe · arch · N windows`
  with several, so the multiplicity is visible without opening anything.

### 4.5 State, markers and notices

The one-second loop introduced for the single target (`RefreshProjectTargetWindowState`,
`UpdateProjectTargetState`, `ApplyProjectTargetNotices`) is extended, not
replaced: one enumeration per tick produces the forest, each group gets a
`TargetWindowState` (`Live`, `Minimized`, `Closed`), markers are applied per group,
and an aggregate state drives the notices:

| Aggregate | Notice |
| --- | --- |
| No window of the process | existing yellow «start the process» / «Find window» (unchanged) |
| Some groups closed | yellow «N of M target windows are closed» with an action that opens the selector; closed groups are also red in the tree |
| Some groups minimized | existing minimized notice, naming the active or the minimized group |
| All live | no state notice |

Every notice keeps the condition mechanism (`StudioNotice.Condition`) so a notice
never outlives the state it describes. The auto-bind rule stays: a group whose
window appears is bound by the same loop, and the tree of a group whose window
disappeared keeps working offline.

### 4.6 Map ids, traces, capture

- Ids and traces: unchanged. A trace file is `traces/<wNNNN>.<mode>.trace`, and a
  `wNNNN` belongs to exactly one group by construction (its root entry). A trace
  therefore cannot migrate between windows.
- Capture: the probe already locks a *window*, not a process, and
  `ProbeService.ExeFilter` only rejects other executables. Locking a window of
  another group switches the active group; it never re-binds ids.
- Trace header: `windowId` stays authoritative. `targetHwnd`, `targetPid`,
  `targetClass` stay diagnostic; an additive `windowKey` may be added later for
  support without breaking readers (unknown JSON fields are ignored).

### 4.7 Persistence

| File | Change |
| --- | --- |
| `tree.json` | v3: root entries carry `windowKey` and `windowOrdinal`; several roots per snapshot (the flat list already allows it); still no handles |
| `project.json` | v3: additive `preferredWindowKey` (nullable) — the group the project was saved on |
| `session.json` (working copy, not the archive) | additive `activeWindowKey` — where this instance is working now |
| `.trace` header | unchanged; optional additive `windowKey` for diagnostics |

Migration and compatibility:

- A v2 project has one root, which becomes `g0001` with an empty
  `preferredWindowKey`. Reading v2 stays allowed (`MinReadVersion = 2`), writing
  is always v3.
- On the first bind with several live windows: if the stored group matches one of
  them, it is adopted silently; otherwise the stored group stays closed and the
  best-scoring live window becomes active, with a notice naming both. Nothing is
  re-bound without a match.
- The format gate stays whole-file: an older build refuses a v3 archive instead of
  partially importing it, and this is stated in `ProjectFormat.md`.

### 4.8 Invariants and limits

- No handle, no z-order and no creation time enters the archive.
- Matching is deterministic and testable without Windows: groups are ordered by
  `EnumWindows` order at capture and by `windowKey` in storage.
- At most 32 groups per project (`MainWindow.MaxWindowGroups`, enforced while
  the sibling windows are captured); a group keeps the existing per-tree limit
  (`WindowProbe.MaxNodes` = 2000 nodes); a group with no stored traces and no
  stored nodes is not persisted.
- One project stays bound to one executable; several *processes* of the same exe
  belong to the same project only if the user saves them so (the exe is the
  project target, and a second instance of the same exe is another forest — out of
  scope here, see §6).

## 5. Delivery plan

Each stage is a separate reviewable change; later stages depend on the earlier
ones but nothing is thrown away.

### Stage A — group identity and matching (no format, no UI change) — **implemented**

Shipped as: `WindowMap.ResolveGroupIds` (one-to-one pairing over several live
roots, `BestStoredRoot` + `TitleScore`), `WindowMap.ResolveIds` as its
single-root delegate, the model signature and the group list in
`MainWindow.WindowGroups.cs`, `WindowProbe.EnumerateTargetWindows`, and
`GlassSetup/tests/studio_window_groups_mock.py` (pairing model + source pins).
`AssignLiveMapIds` is gone: the id hand-out is `ResolveForestIds`, shared by the
tree presentation and `BuildMapSnapshot`.

- `WindowIdentity`: `WindowGroupKeyFor`, title normalisation, ordinal assignment.
- `WindowGroupMatcher` (pure): live windows × stored groups → assignment, new,
  closed; deterministic tie-breaks; headless-testable.
- `WindowMap`: resolve one *group* instead of one root; stored roots are never
  re-bound; dead roots stay dead (no grafting of another group's root under the
  live one).
- `AssignLiveMapIds` and `BuildMapSnapshot` use the matcher; with one window and a
  matching class the behaviour is exactly today's.
- Tests: new `GlassSetup/tests/studio_window_groups_mock.py` mirroring the matcher
  and the Explorer case (two `CabinetWClass` windows with different titles).
- Exit: with two folder windows, opening the project on the second one leaves the
  first group's ids and traces intact — the second gets fresh ids.

### Stage B — the forest in the studio — **implemented**

Shipped as: `AdoptCapturedWindow` / `PresentWindowForest` / `BuildForestRoot` /
`BindOfflineForest`, sibling capture in the lock path and in the project live
bind, per-group markers (`RefreshGroupMarkers` on transitions only), the
aggregate notice (`project-groups-closed`, `Project_ClosedGroupsTitle/Body` in
both `.resw`) and group-aware `CurrentTargetWindowState` /
`ApplyProjectTreeAvailability` / `IsShowingSnapshotTree`. A window that appears
while other groups are live is added by the next capture of it (or by the
project's auto-bind when every group is closed); an enumeration-driven adoption
on every tick is left to stage C together with the selector.

- `TargetWindowGroup`/`TargetForest`, enumeration per tick, container node when
  `Groups.Count > 1`, per-group state and markers, aggregate notice
  («N of M closed»), auto-bind per group.
- `RefreshProjectTargetWindowState`, `ApplyProjectTargetNotices`,
  `ApplyProjectTreeAvailability` are extended to the forest.
- Exit (manual, Windows): three Explorer windows, close one — its markers go red,
  the aggregate notice names it, the others stay live; reopen it — it binds back to
  its own ids and traces.

### Stage C — selector, active group, session memory

- Pill text, selector flyout, active-group switching (tree, card, trace lists),
  `session.json.activeWindowKey`, notices naming the group.
- Exit: switching the selector shows that window's tree and its stored traces; the
  choice survives a studio restart on the same project.

### Stage D — format v3 and migration

- `windowKey`/`windowOrdinal` on root entries, `preferredWindowKey` in the
  manifest, `Version = 3` with `MinReadVersion = 2`, saving v3 only.
- `ProjectFormat.md` v3 section, `studio_projects_contract.py` pins, migration of
  v2 projects on open.
- Exit: a v2 project opens as one group and saves as v3; the v3 archive reopens on
  the same group.

### Stage E — capture per group

- Locking a window of another group switches the active group instead of silently
  re-binding; `ExeFilter` unchanged; the trace header keeps `windowId`
  authoritative and may add `windowKey` for support.
- Exit: a capture in group A writes a trace bound to A's node; locking B and
  capturing writes B's; both reopen under their own windows.

### Not in scope

- Several *processes* of one executable in one project (a third instance of the
  same exe is a different forest). If it is ever wanted, it starts from the
  process identity (`pid` + start time), not from handles.
- Tabbing windows into one tree: an `ApplicationFrameWindow` group is one window,
  as today.
- Persisting handles anywhere (§1).

## 6. Open decisions

1. Identity signals: is the title signal (with the manual override) enough, or
   should the studio ask the platform for a document identity per class?
2. Closed groups: keep them visible in the tree container (offline, selectable) or
   hide them behind the selector until the user asks for them?
3. Container node: only when several groups exist (proposed) or always?
4. Notices with several windows: one aggregate notice (proposed) or one per group?
5. Should a group with no traces be persisted at all, or only materialise when its
   first trace is saved?
6. `preferredWindowKey` in the archive (proposed) or only in the session card?
7. Maximum number of groups (32 proposed) and whether the selector should also
   list windows of *other* processes for a quick project re-target.

## 7. Verification

- Portable models for the matcher, the group states and the reconcile rules, in
  `GlassSetup/tests/studio_window_groups_mock.py` (Stages A and B: the pairing
  model, the Explorer case, the group list, the forest container, the per-group
  monitor, the aggregate notice and its resources) and extensions to
  `studio_window_tree_mock.py` and `studio_notices_mock.py`.
- Contract pins in `studio_projects_contract.py` when the format reaches v3
  (Stage D): version constants, `windowKey` on roots, no handles in the snapshot,
  the `ProjectFormat.md` tokens.
- Manual Windows checklist per stage in §5; the items move into
  [StudioAcceptance.md](StudioAcceptance.md) with the stage that implements them.
