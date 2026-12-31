# Studio acceptance run on Windows

The portable checks (`GlassSetup/tests/studio_*`) read sources and run small
models; they cannot prove that WinUI, the shell or the hooks behave. This is the
manual matrix for one pass on a real machine. Run it after a Release build of
`GlassUIStudio.csproj`; do not install anything — the studio is not part of the
installer yet.

Record for every item: `pass`, `fail` with the observed behaviour, or `blocked`
with the reason. Attach the studio log for every `fail`.

## 0. Build and launch

1. Build `GlassUIStudio.csproj` for x64 and x86. Expected: no warnings promoted
   to errors, both `.ico` files copied next to the executable.
2. Start the unpackaged output from `Build\<arch>\<config>\GlassUIStudioUnpackaged\`.
   Expected: the window shows the scope icon in the title bar and in the taskbar
   view (Win11 grouped view), not the default application icon.
3. Start two instances. Expected: separate windows; each has its own
   `%TEMP%\GlassPlatform\GlassUIStudio\<pid>\` directory.

## 1. Open and Save split sections

4. Press **Open**. Expected: the file dialog opens; the project loads; the window
   tree appears.
5. Press the chevron next to **Open** with fewer than ten projects used so far.
   Expected: exactly the projects used, newest first, no duplicates.
6. Use ten or more projects, then reopen the chevron. Expected: ten entries, the
   oldest dropped.
7. Delete one file from the chevron list, then select it. Expected: the entry is
   dropped from the list and a notice says the project is gone; no empty window
   and no exception.
8. With a loaded, previously saved project, press **Save** without changing
   anything. Expected: no dialog, no confirmation, the file timestamp changes.
9. Change the tree or add a trace and press **Save**. Expected: silent save; after
   closing and reopening the file the change is there. The amber unsaved dot of
   every captured node goes out at that press, while the tree, the selection and
   the shown trace stay exactly as they were — another capture raises the dot
   again, because it is genuinely newer than the file.
10. Press the chevron next to **Save** and choose the save-as item. Expected: the
    dialog appears and the new path becomes the project of this window; the path
    row shows it.
11. Open a project that was never saved, press **Save**. Expected: the path dialog
    appears once, and the file is written where it was asked.
12. With the project unsaved, press **Apply**. Expected: nothing happens; Apply is
    still a stub and must not look like it did something.

## 2. Project files and the shell

13. In settings, associate `.glassproj`. Expected: the double-click opens the
    project; Explorer shows the aperture icon for the file.
14. Double-click a project that is already open in a live studio. Expected: that
    window is activated, no second process stays alive.
15. Double-click a project whose recorded instance was killed with Task Manager.
    Expected: a new instance opens the project; the stale card is ignored.
16. Remove the association in settings. Expected: `.glassproj` returns to the
    previous handler; nothing else in `HKCU\Software\Classes` is touched.
17. Open a project from a different user profile after associating it there.
    Expected: the association is per user, nothing is visible to other users and no
    elevation prompt appears.

## 3. Workspace and sweep

18. Kill a studio with Task Manager, then start a new one. Expected: the log shows
    `workspace sweep: removed=… kept=… failed=… scanned=…`, the dead root is gone,
    the live root (second instance) is kept.
19. Close a studio normally. Expected: its `%TEMP%` root is removed.
20. Put a foreign file in `%TEMP%\GlassPlatform\GlassUIStudio\`. Expected: it is
    kept and reported, never deleted.

## 4. Window map and traces

21. Capture a target, save the project, close the studio, reopen the file with the
    target closed. Expected: the tree is shown from `tree.json`, the element cards
    show the stored style and rectangle, traces of nodes open offline.
22. Reopen with the target running and restart it between saves so that window
    handles differ. Expected: traces stay attached to the same nodes (ids come from
    the map, not from handles).
23. Open a second window of the same class in the target, recapture. Expected: the
    new window gets a new id and its own node group, the old window keeps its ids
    and traces.
24. Save a project twice in a row. Expected: the second save leaves a valid
    archive (open it again) and no `*.write.*` files remain next to it.
25. Truncate a `.glassproj` copy and open it. Expected: a readable error naming the
    problem, no partial tree, the previous project of the window still intact.

## 5. Trace and tree sync

26. Select a node with stored traces. Expected: its traces are listed and the
    trace-type combobox switches to the type of the shown trace.
27. Select a different trace type on that node. Expected: the combobox follows.
    Then open the chevron menu of another node that has several stored traces and
    pick one. Expected: the combobox moves to that trace's type, that trace loads,
    and the node itself becomes the selected row — selected frame, scrolled into
    view, its card, path and window highlight — instead of the node that was
    selected before.
28. Select a node without traces. Expected: the list is empty and the combobox
    keeps a valid default instead of an empty string.

## 6. HUD ownership

29. Enable the HUD in instance A. Expected: the HUD appears, the hotkey aims.
30. Enable the HUD in instance B. Expected: B owns the HUD, A's HUD hides, A's
    toggle drops, and A's hotkey no longer aims.
31. Hold a capture in A and enable the HUD in B. Expected: A's capture ends
    (cursor restored, ESC no longer swallowed), then B takes over.
32. With the HUD off in every instance, press the hotkey. Expected: nothing
    happens and no hook is installed (a low-level hook has no other symptom; the
    probe must not react either).
33. Kill the owner with Task Manager, enable the HUD in the other instance.
    Expected: the dead record is replaced and the HUD works; no dialog about a
    blocked owner.
34. Enable the HUD with a hotkey already taken by another application. Expected:
    the unavailable-key warning appears when the HUD is switched on.

## 7. Notices and panels

35. Trigger a notice, press its X. Expected: the bar closes and does not return on
    the next refresh of the same window.
36. Resize the window with long trace rows. Expected: horizontal scrolling works,
    no clipped columns, the striped tree keeps its striping.
37. Open the settings dialog and switch all three tabs. Expected: the dialog keeps
    the same rectangle - its height comes from the tallest page, not from the
    selected one - and sits in the vertical centre of the window; the hotkey and
    trace pages, which are almost empty, do not shrink it, and the strip shows one
    selected tab with no close buttons. On the general page the last card must be
    fully visible, not cut at the bottom. Make the window shorter than about 756 px
    and scroll the body: the last card must be reachable, and making the window
    taller again must restore the full height without the dialog growing with it.
38. Press the theme pair in the title bar with a light system theme: the sun keeps
    the window light and the stored mode becomes System (the settings combo shows
    the system mode), the moon switches to an explicit dark. Repeat with a dark
    system theme, where the moon stores System. The pair must never end with both
    sides unlit, and the outline must stay a semicircle at both ends.
    Zoom in on the switch: the inactive half must blend into the pill (no frame, no
    background of its own), the active half must be one accent fill with no seam
    between the halves, both glyphs must sit in the centre of their halves, and
    hovering either half - including the active one - must show a clear highlight
    without a jagged inner edge. Click near the edges of a half, not only on the
    glyph: the whole half must respond.
39. Toggle the project-files switch and read the card. Expected: the card says only
    that project files of the extension open with the studio, the switch reads on
    and off, and the result line appears under the card without moving the dialog.
40. Look at Open/Save next to Apply: the chevron of a split half must be clearly
    smaller than the Apply checkmark and the half itself narrower than the labelled
    button, so the two shapes cannot be confused at a glance. Hover both halves and
    open their menus with the keyboard (Tab to them, press Space or Enter): the
    recent projects list and the save-as item must appear. The chevron must also
    sit level with the icon of its labelled half, not above it, and the hairlines
    must differ in height: half a button inside a pair, a full button height
    between the pairs. Between Save and Apply there must be no hairline at all,
    only the gap.

41. Watch a notice appear. Expected: its bar is already below the ribbon at the
    full window width, and the card slides down over the middle column at that
    column's width. With nothing behind it the card stays; click anywhere in the
    window (or press a key, or turn the wheel) and the card slides up while its bar
    stays. Hovering must not move it, and pressing the notice's own buttons must
    not either. Colours follow the category: red for the bitness mismatch and the
    trace ring overflow, yellow for a minimized target, the record limit and a
    missing project window, green for a project that just opened or saved. Close a
    yellow notice in the mirror with its X: the card must vanish at once, without
    the slide-up, and its bar must disappear too. A green notice never gets a bar:
    the X or the activity simply removes it. Several notices at once must all have
    their own bar below the ribbon — nothing replaces anything.
42. Raise four or more notices in a row. Expected: the regular place shows three
    bars and, as soon as there are more, a vertical scrollbar; the workspace below
    keeps its height instead of being squeezed. Scrolling to the oldest notices and
    getting a new one must not jump the list back; sitting at the end must follow
    the new bar. A bar removed from the middle must not leave the list scrolled
    into empty space.
43. Open a project whose window is closed. Expected: a yellow notice says the window
    was not found and asks to start the process; its «Find window» button searches
    again, connects the window when it appears and reports the result. Start the
    process, then use «Find window» in the context menu of the tree root: same
    result. After the window is connected, clicking the tree nodes must load the
    project's stored traces exactly as in a project whose window was found at open
    — the lists follow the newly bound tree at once, and a node without a trace
    shows the empty state, not a stale trace of the snapshot.
44. Minimize the project target and reopen the project. Expected: a yellow notice
    says the analysis is impossible and offers «Restore»; the button restores the
    window and binds the live tree without reopening the project.
45. Look at «Collect API trace»: it must read as a pressed toggle while the probe is
    active and release itself when the capture stops on its own.
46. Wait for a notice to be pinned below the ribbon. Expected: the bar keeps the
    same gap above (towards the ribbon divider) as below (towards the column
    cards), no side margins, and its text and icon sit centred in the bar.
47. Collect a manual trace with the record limit well above what is reached.
    Expected: the capture continues until the limit or a manual stop; if the
    target's call stream outruns the reader, the red notice names the number of
    records the ring wrapped past the reader, and it must never be confused with
    the limit notice.
48. Switch the HUD on and off. Expected: the footer's status line changes on the
    same click — on: the usual ready hint with the chord, off: the hint that the
    HUD has to be switched on first — and so does the hotkey hint in the settings
    panel; the line must never keep saying "switch the HUD on first" while the
    toggle is already on. Start a second studio with its HUD off and switch the HUD
    on there — the first studio reports the takeover with the other pid, while a
    studio whose HUD was already off says nothing about a takeover.
49. Start the studio with a single instance and read the footer before touching
    anything. Expected: the ready line asks to switch the HUD on first and does not
    present the global chord as ready to press; it must not mention another studio.
    Switch the HUD on: the line becomes the usual ready hint with the chord.
50. Capture traces in free mode, then open a project whose first node has a
    stored trace. Expected: no trace, no thread tab and no flat row of the
    previous session survives the open; the lists show the stored trace of the
    node the tree selected by default (the first one). Open a project whose first
    node has no stored trace: the lists are empty — the empty-state hint and no
    tab at all, in the tree view and in the flat view alike, never a trace of
    another experiment — and the mode follows what that node has, not what the
    combo showed before.
51. Raise notices in a free session (ring overflow, bitness mismatch, a minimized
    target, a saved-project confirmation), then open a project. Expected: not one
    of those is left — no bar below the ribbon, no queued card, no card on screen
    — and the only notices after the open are the project's own («project
    opened», and «start the process» when the target is not running). A condition
    that is still true after the open (the same mismatched target) shows its
    notice again rather than staying suppressed.
52. Show a yellow notice with an action («Restore» or «Find window») and press the
    button while its condition still holds (the window is still gone). No notice
    may ever be visible in the mirror and below the ribbon at the same time: the
    card comes first, and the bar with the same button appears when the card is
    gone. Pressed in the mirror: the card leaves and the queue moves on, while the
    bar below the ribbon keeps the same button. Pressed in that bar: the bar stays with its
    button for another try. In both cases the notice disappears only when the
    window is bound, the project is closed, or its X is pressed.
53. Open a project while the trace view is on the flat list (the left toggle of
    the view pair) and the session before it held a free trace with more threads
    than one (ring overflow on two of them). Expected: the stored trace of the
    node the tree selected appears in the flat list as soon as it is loaded — no
    view switch (list -> tree) is needed to make it visible — and a node without
    a trace shows the empty-state hint instead of the previous rows.
54. Open the Open menu while a project is open. Expected: after a separator, the
    last entry is the close item (`Command_CloseProject`); it is greyed out with
    no project open. Pressing it returns the window to its start state: no target
    pill, no window tree, no traces, no notices, no selected element, no tree
    filter, no trace search, the title back to no-project and the footer to the
    ready line. A capture in flight is cancelled, and opening a project
    afterwards works as the first time.
55. Minimize the target window of an open project whose live tree is shown.
    Expected: every marker of the tree turns amber (not red) except the rows the
    target itself hides — those stay grey, since they were hidden before the
    window was minimized; the rows stay fully
    readable and selectable, and the element card of a node says `Geometry:
    snapshot · window minimized` while its sizes are the stored ones. Restore the
    target: within a second the markers return to green/grey, the card says
    `Geometry: live` again.
56. Open a project while its target window is minimized, then click nodes with
    and without stored traces. Expected: nothing in the tree is dimmed or
    disabled; every node selects, the card reports the snapshot and the trace
    list shows the stored trace or the empty-state hint. Restoring the window
    binds the live tree without pressing «Restore».
57. Open the chevron menu of a node. Expected: the menu is as wide as its
    content (no empty band on the right) and the badge, the chevron and the eye
    of the node row stand close together.
58. Capture a trace with more than one thread. Expected: tabs read `A`, `B`, `C`
    with the line count in a small caption on the letter's own line at the tab's
    right edge — one row, never wrapped under the letter — with the gap to the
    close button kept as the header's right padding. Each tab tongue is tinted
    differently, the text stays readable in both themes, and the tooltip of a tab
    names its thread id. With a single thread no tint is applied.
59. Save a project and open another one. Expected: a green card confirms each
    action at the middle column's width, and its bar (if it has one) is below the
    ribbon. When a state notice appears in the same moment (the target window is
    missing or minimized), that notice is announced by its card and gets its bar
    below the ribbon, button included, only after that card is gone; the green
    card is shown first and the next card takes over after three seconds, not
    instantly. Saving followed by the automatic reopen
    must confirm once («project saved»), not twice.
60. Open a project whose target window is not running. Expected: the green
    «project opened» card is announced first and holds its three seconds; the
    yellow «Find window» notice is the next card and only then moves into the
    regular place — the yellow card never leaves the mirror before its own three
    seconds are up, and the strip never holds the yellow bar while the green card
    is still arriving. Then wait until the yellow notice has moved from the card
    into the regular place. Start the target process. Expected: within a second the notice is gone
    from the window completely — the bar leaves the strip, the card (when the
    window is found while the card is still the only place holding the notice)
    flies away, and no bar of that notice appears afterwards. Then restore the
    normal case: with the yellow card still on screen and no bar yet, start the
    process and confirm the card goes away instead of being pinned as a stale bar.
    The live tree binds in both cases and the log names it.
61. Open a project with its live tree bound, then close the target window.
    Expected: within a second the state of the target is reported — the yellow
    «Find window» notice is announced, every marker of the tree turns red
    (`missing`), and the tree stays readable and selectable, its stored traces
    included. Start the target again: the live tree binds by itself, the notice
    goes away and the markers are real again. The one-second loop keeps running
    the whole time; it is never restarted by hand.
62. Open a project, then pick a node that has a stored trace. Expected: the tree
    view shows the trace at once; switching to the flat list and back shows it as
    well. The same must hold when the flat list was the view that was built first:
    both views read the same projection, so no view can be empty while the other
    has rows.

63. **Additive capture.** With a project open on a target that has several
    independent top-level windows (two Explorer folders are enough), lock the
    first, then the second one. Expected: the tree gains a second node group
    instead of replacing the first; both groups stay selectable and the first
    one's traces still open; re-locking the first window updates its own group
    instead of adding a third one. Locking a window of a different target starts a
    fresh forest.
64. **Per-group monitor.** With two groups captured, close one window. Expected:
    within a second that group's markers turn red, the other group stays green,
    and one yellow notice reports how many of how many target windows are closed;
    the closed group's stored traces still open. Reopen the window: the group
    revives in place and the notice goes away. Close both: the existing «Find
    window» notice replaces the aggregate one.
65. **Groups survive the project.** Save a project with two groups, close the
    studio and the target, reopen the file. Expected: one group per stored
    top-level window, both shown at once, their traces reachable offline.
66. **Tab tongue and caption.** With three or more threads in one trace, look at
    the tabs. Expected: the tint covers the entire tab tongue — from edge to edge
    and under the close button, with no unpainted margin on the sides — and reads
    as a light wash (12%), not a saturated block; the line-count caption stands
    at the right edge of the content area, immediately left of the X, on the
    letter's line. Selecting a tab drops its bottom line, hovering washes it
    slightly, and a tab that cannot be closed shows no X. With one thread there is
    no tint at all.
67. **Theme call parameters.** Capture a trace from a themed window that calls
    `GetThemeColor`, select such a row. Expected: the log line reads
    `GetThemeColor (0, 0, …)` — part and state are positional and are shown even
    at `0` — and the card lists `iPartId`, `iStateId`, `iPropId` (decimal and
    hex), `pColor` and `return`. A colour the call wrote has a colour swatch and,
    when it overwrote something, a dimmed `was 0x…` suffix. A lookup that failed
    (`return 0x80070490`) shows the buffer bytes with `not written`, **no**
    swatch — `0x0` is not reported as black — and its `return` value reads
    `0x80070490 (E_PROP_ID_UNSUPPORTED)`.
68. **Before/after around the call.** With the same trace, pick a `GetBoundsRect`
    row and a `BeginPaint` row. Expected: `lpRect` / `rcPaint` show the value the
    call left, with a `was (l, t), (r, b)` suffix when the caller's buffer held a
    different rectangle. Save the project, reopen it and the trace: the suffix is
    still there, and a trace saved by an older studio (a v1 `.trace` file) still
    opens, without the suffix.
69. **Before/after column.** Press the `Before` toggle in the API Parameters
    header. Expected: the `pColor` and `lpRect`/`rcPaint` rows show what the call
    received and their suffix flips to `now 0x…`, every other row keeps its value,
    and pressing it again restores the post-call column. The `Value` caption does
    not change and the header keeps its single-line height at any card width.
    Selecting another call keeps the chosen mode.
70. **Theme APIs keep part/state.** Capture a trace from a themed window and look
    at `DrawThemeBackground`, `DrawThemeText` and `GetThemeColor`. Expected: the
    `iPartId` and `iStateId` rows are present even when both are `0` (a property at
    the class level), and the log line shows `part, state` for the same calls —
    `DrawThemeBackground (hTheme, hdc, 0, 0, …)` — instead of dropping them.
71. **Names live on the expansion, numbers in the table.** Inspect the `return`
    row of a few calls. Expected: the row itself is the plain number (`0x0`,
    `0x1`, `0x2`, `0x7`), and expanding it shows the kind of constant and its name
    where the code is a known enumeration — `HRESULT S_OK` for a theme draw,
    `BOOL TRUE` for `FillRect`, `region type SIMPLEREGION` for `SelectClipRgn`,
    `OBJ_BITMAP` for `GetObjectType`, `BkMode TRANSPARENT` for `SetBkMode`. No row
    anywhere reads `NAME (number)`, and an unexpected value expands into nothing.
72. **The theme handle and its class.** Capture a trace from a themed window and
    open a `GetThemeColor` call, then a `DrawThemeBackground` call. Expected: the
    first row is `hTheme` with the handle the call received, and expanding it
    shows `class Button` (or whichever class the target uses — `Explorer::TreeView`,
    `DarkMode::Menu`, …). The log line starts its argument list with the same
    handle. Save the trace, reopen it, select the same call: the class is
    still there. A call whose handle the probe could not resolve reads
    `class —`, never a class derived from the window or from the part numbers.
73. **Every parameter is a number, and the colour has a patch.** Open
    `GetSysColor`, `GetStockObject`, `SetBkMode`, `CreatePen` and `GetThemeColor`
    calls. Expected: each argument in the table and in the trace list is a number
    (a handle or a colour as `0x…`) — `nIndex 15`, `fnObject 0`, `mode 1`,
    `iStyle 0`, `iPropId 2379` — while the names appear one level down:
    `index COLOR_SCROLLBAR`, `index WHITE_BRUSH` + `type OBJ_BRUSH`,
    `mode TRANSPARENT`, `style PS_SOLID` + `type OBJ_PEN` + `width` +
    `color` + a rectangle filled with that colour, and
    `hex 0xEDB` for `iPropId`. Text parameters stay text (`lpString "Hello"`).
    The colour patch is a filled rectangle wide enough to read the colour, never a
    patch without a colour the call actually produced: `GetThemeColor` on an
    unsupported property shows `0x0` + `not written` and no patch.
74. **Colours of the values.** Look at a trace with text (`ExtTextOutW`), a theme
    class (`hTheme` expansion) and a named constant (`return`, `style`,
    `nIndex`). Expected: the quoted text in the list, the `text`/`faceName` rows
    and `class Button` are saturated orange; the constant names (`S_OK`,
    `PS_SOLID`, `COLOR_SCROLLBAR`, `OBJ_PEN`) are burgundy; numbers, handles and
    `0x…` colours stay ordinary text. The same role has the same colour in the
    list and in the table. Switch the studio theme: the colours change with the
    window theme (the light pair is deeper) and no row loses its colour or its
    expansion — the scheme lives in `Services/ParamPalette.cs`.
75. **Hover on a button is unchanged.** Trace a push button, a check box and an
    edit field with Hover. Expected: the log line reads
    `type=Button strategy=centre+nudge`, the trace holds the hot transition (and
    the fade for themed buttons), and the control is back to normal afterwards —
    `note=` is empty.
76. **Hover on a tree view enters a row.** Trace a tree view (Explorer's tree, a
    dialog tree) with Hover. Expected: `type=TreeView strategy=tree-row` (or
    `item-rect` when the accessibility tree answered), the trace holds the row
    hot paint, the horizontal empty area of the control is never used as a point,
    and a tree without `TVS_TRACKSELECT` logs `note=no-track-select` before its
    first attempt.
77. **Hover on a list view enters an item, not the header.** Trace a report
    `ListView` with Hover. Expected: `type=ListView strategy=list-row` or
    `item-rect`, no point inside the header's child window, and an icon-view list
    gets a `list-slot` point instead of a row.
78. **Hover on a header stays between dividers.** Trace a `SysHeader32` (the
    report list's header, or a standalone one). Expected:
    `type=Header strategy=header-item`, the hot item changes, and the cursor is
    never parked on a divider (no `type=Header` trace whose only point is within
    4 px of one). A header without `HDS_HOTTRACK` logs `note=no-hot-track` and
    reports `no-records` if nothing paints.
79. **An element painted by composition says so.** Trace a WinUI/UWP element
    (`DirectUIHWND`, `Microsoft.UI.Content.*`) with Hover. Expected: no mouse
    message is posted at all, the log reads `type=CompositionOnly
    note=no-gdi-paint`, the card explains the empty trace, and the collection
    falls back to the plain repaint instead of waiting for a ring that never
    fills. An unknown class instead shows `type=Unknown` with the number of
    attempts and finishes with `sweep=1` when the sweep had to run.

## 7a. Stimulus checklist source

Items 75-79 follow [TraceStimulusPlan.md](TraceStimulusPlan.md): the hover
stimulus picks its points from the type of the element, and every expectation
below names the log line that proves which strategy ran.

## 8. What this pass does not cover

- The installer and `GlassSetup` integration: out of scope until the studio is
  declared installable.
- The patch constructor and real **Apply** behaviour.
- Fault injection on a working machine; use a test VM for item 25 and item 33.
