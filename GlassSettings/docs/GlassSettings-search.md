# GlassSettings — Settings Search

This document describes the implemented search behavior in `MainWindow` and the
`GlassSettings.Search` namespace. Search suggests destinations in the existing
settings UI; it does not edit settings or render a separate results page.

## UI placement

`MainWindow.xaml` defines one `AutoSuggestBox` named `SearchBox`. It uses the
`DisplayText` property for both `TextMemberPath` and its item template, disables
`UpdateTextOnSelect`, and opts out of the title-bar drag region.

`NavigationSearchLayout.Apply` moves the same control between two hosts:

- In Medium and Wide layouts, it is in the title bar at
  `SettingsWindowLayout.TitleSearchWidthDefault` (360 DIP), right-aligned and
  vertically centered.
- In Narrow layout, it moves into the navigation-pane search host. That host is
  visible only while the pane is open; the search box stretches to its host width.

When the search box is in the title bar, `MainWindow.ApplyTitleBarSearchCaret`
locates its inner `TextBox` and applies the I-beam cursor. The navigation-pane
version keeps the normal TextBox cursor.

## Query and debounce behavior

`MainWindow.FinishDeferredInitializationPreNav` creates a non-repeating
`DispatcherQueueTimer` with a 1000 ms interval. `SearchBox_OnTextChanged` handles
only user-input changes: it stops the timer and closes the current suggestion list.
For non-whitespace input it starts the timer again; empty/whitespace input clears
`ItemsSource` immediately. When the timer fires, `SearchDebounceTimer_OnTick` reads
the current `SearchBox.Text`, runs the search, and opens the suggestion list only
when results exist.

`SettingsSearchCatalog.Search` normalizes the query first. A normalized query
shorter than two characters returns no suggestions; the lazy index is not built
until a query of at least that length reaches the catalog.

## Catalog and indexed text

`SettingsSearchCatalog` contains an explicit list of destinations and resource
keys. The index is constructed once, on first eligible search, using
`Lazy<IReadOnlyList<IndexedEntry>>`. It does not inspect the visual tree or infer
routes from page contents.

For each entry, the index includes its title in both `ru-RU` and `en-US`, its ID,
selected resource strings, and explicit aliases. Resource strings are fetched
through `GlassSettingsResources.GetForLanguage`, independent of the active UI
language. `SettingsSearchResourceKeys` supplies additional per-destination keys;
resource keys whose names contain excluded markers such as `Description`,
`Subtitle`, `Action`, `Tooltip`, `Dialog`, `Status`, `Error`, or `Preview` are
filtered out unless they are the entry's title or location key. This is a curated
resource-key index, not a scan of every localized string.

The catalog covers System, Processes, Glass, root windows, popups, taskbar,
adjacent windows, DWM, DWM colorization/glass/theme, visual styles, theme colors,
desktop background, and text/fonts. Routes are explicit. Detail destinations use
the existing navigation and breadcrumb/context mechanisms rather than embedding
controls in suggestions.

The Processes destination also has dedicated section suggestions for the process
list, block list, runtime, and crashes. `ProcessesSearchAnchors` maps the resource
keys to the `process-list`, `block-list`, `runtime`, and `crashes` anchors. A
section suggestion navigates to Processes and passes its anchor through the
existing navigation path.

## Normalization, matching, and ranking

Normalization is implemented in `SettingsSearchCatalog.Normalize`:

1. Convert to invariant lowercase and replace `ё` with `е`.
2. Normalize to Unicode Form D and remove non-spacing marks.
3. Replace every non-letter/non-digit character with a space and collapse
   whitespace.

All query words must match words in the same indexed entry. Matching runs in two
passes: exact word matches first, then prefix matches. A prefix match requires an
indexed word to start with the query word; it is not an arbitrary substring match.

Candidates receive a base score of 12 for exact matching or 4 for prefix matching,
plus the query word count. A title match adds 20, and a contiguous normalized
phrase in the indexed text adds 24. Duplicate indexed entries with the same ID are
reduced to their highest-scoring match. Results sort by score descending, then by
ID ordinally. The displayed title and location use the active resource language;
if a localized value is missing, display falls back to English and then to the key.

## Availability and navigation safety

`MainWindow.SearchSettings` filters catalog results before they are shown:

- Destinations whose IDs start with `dwm` are visible only when
  `OpenGlassUiPolicy.IsFeatureExposedInUi()` allows DWM navigation.
- Glass destinations (`glass`, `root-windows`, `popup`, `taskbar`, `adjacent`) are
  visible only when the platform is installed. In dual-architecture UI, either
  installed x86 or x64 platform makes shared Glass destinations available; in
  single-architecture UI, the native architecture is checked. Exceptions while
  checking platform presence make those destinations unavailable.

When the suggestion list is open, changes from `OpenGlassUiPolicy.Changed` or
`PlatformPresenceService.PresenceChanged` re-run the filter against the current
query. On selection/submission, the popup is closed before navigation. The
availability check is repeated after popup closure and again by the destination
navigation method. If the destination became unavailable, the list is refreshed
instead of navigating to a hidden page.

`SearchBox_OnQuerySubmitted` uses the chosen suggestion, or the first current
match when the user submits without choosing one. After navigation, the search
text and suggestions are cleared at low dispatcher priority. Navigation exceptions
are written to Debug output.

## Source files

- [`MainWindow.xaml`](../MainWindow.xaml) — search control and suggestion template.
- [`MainWindow.xaml.cs`](../MainWindow.xaml.cs) — timer, filtering, selection,
  availability rechecks, and navigation.
- [`SettingsSearchCatalog.cs`](../Search/SettingsSearchCatalog.cs) — destinations,
  lazy bilingual index, normalization, matching, and ranking.
- [`SettingsSearchResourceKeys.cs`](../Search/SettingsSearchResourceKeys.cs) —
  curated resource keys by destination.
- [`SettingsSearchSuggestion.cs`](../Search/SettingsSearchSuggestion.cs) — result
  model and display text.
- [`NavigationSearchLayout.cs`](../Core/Layout/NavigationSearchLayout.cs) —
  responsive placement of the shared search control.
- [`SettingsWindowLayout.cs`](../Core/Layout/SettingsWindowLayout.cs) — layout
  breakpoints and title-bar search width.

No dedicated search-specific automated test was found under `GlassSetup/tests`.
