# GlassSettings — Support and Feedback

The **Help** button was removed from the window title bar. GlassSettings pages share a support section at the bottom: an expandable area with page-specific links and support actions. The Overview donation card opens a separate window with QR codes.

Implementation: `Controls/SettingsSupportSection.xaml(.cs)`, `Services/GlassSupportCatalog.cs`, `Services/GlassSupportLinks.cs`, `Services/FeedbackDialogService.cs`, `Services/FeedbackClient.cs`, `Services/FeedbackEndpoint.cs`, and `Services/FeedbackSystemInfo.cs`.

## Support section

The bottom of each page has the shared **Related support** section with a 2×2 link grid: **Get help**, **Send feedback**, **Make a donation**, and **Report a problem**. “Send feedback” opens the project website. URLs and Telegram links are centralized in `GlassSupportLinks`. The Processes topic keeps its process configuration links but does not list a minidump destination; the shared **Report a problem** action remains available.

The donation card loads QR images through `DonationQrCache`, caches them for 7 days under `%LOCALAPPDATA%\GlassPlatform\Cache\Donation`, and displays them in a separate window using `DonationQrTiles`. If images cannot be loaded, the website support link remains available.

## Report-a-problem dialog

The dialog uses one form in both `Enabled` and `Disabled` modes. The preferred **“What happened”** field height is 214 px. When vertical space is limited, it shrinks to 100 px; if the body still overflows, the body scrolls through `FeedbackDialogBodyPanel`. The footer remains outside the clipped body. Dialog width and size constraints are retained.

### Disabled mode

Disabled mode is automatic when `GlassFeedbackEndpoint` is absent, or can be forced with `FeedbackDialogService.ForceDisabled = true`.

- Category, description input, attachment selection/removal, and Submit are disabled. Cancel and the close button remain available.
- The description field is excluded from Tab navigation and cannot receive focus.
- A separate Grid overlays the description field; it is not a row above the field or content inside the `TextBox`. It displays the centered `Feedback_Unavailable` text (“This feature is not implemented yet. Please contact us in the”) followed by the clickable `Feedback_TelegramChat` link (“Telegram chat”) and `Feedback_Or` + `Feedback_GitHubIssue` (“or open a GitHub issue”). When the dialog is opened from a crash report, the raw `.dmp` is pre-attached when it still exists; otherwise the saved `.report.txt` is pre-attached as a fallback card. The saved report path is passed separately for the GitHub link. Clicking it opens a pre-titled issue template without copying the report text to the clipboard; the template asks for the saved text report and, when available, the raw dump; it does not request JSON. See [crash reports](GlassSettings-crash-reports.md) for save behavior and legacy companion cleanup.
- The footer separator uses `FooterDividerFullWidth = true` (edge-to-edge without horizontal insets).
- Disabled mode does not automatically open Telegram and does not send HTTP requests.

### Enabled mode and report metadata

To enable the form, set `ForceDisabled = false` and build with a configured HTTPS `GlassFeedbackEndpoint`. The full form works without layout changes. Submission occurs only after the user explicitly presses Submit. A ticket number is shown only after confirmed delivery; on failure, entered data remains in the form.

**Windows version and architecture and product versions are attached automatically to every submitted report.** No additional prompt, consent checkbox, version preview, “Included with report” label, or diagnostics toggle is used. This is not background submission: no metadata is sent before Submit or while the form is Disabled. There is no attachment-consent checkbox; the user chooses files and explicitly submits the report.

### Attachments UI

The section is titled **Attachments**. It does not show an empty-state message or the former “If sending fails…” hint. Below the description field is a full-row “Attachments:” heading, followed by a Grid with `*` and `Auto` columns: compact attachment cards appear on the left, and the **Choose file…** button (`Feedback_DumpPick`) stays pinned on the right.

Each card is 20 px high and contains a file-type icon (generic document icon if unavailable), the filename including extension, and a detach button. The icon is 12 px, text 11 px, and the 16×16 px close button uses `SubtleButtonStyle`. Long names are ellipsized and available in a tooltip.

The helper text is: “Attach screenshots, process crash minidumps, or other useful files to your message (size may be limited)” (`Feedback_DumpWarning`). A pinned-in-body warning says: “Attachments may contain personal data. Review files before sending.” The warning is part of the scrollable body, not the hosted dialog's fixed `FooterNotice`. The helper and warning use one TextBlock/paragraph, separated by a space with normal multiline wrapping—no forced line break, single-line truncation, or ellipsis. There is no separate text below the Choose file button.

Choosing files appends them rather than replacing the list. Cards flow within the remaining left column and wrap onto additional rows when needed (`FeedbackAttachmentPanel`, 6 px horizontal and 4 px row spacing). Removing a card affects only that file. Re-adding the same path is ignored case-insensitively. The picker defaults to **All files** and permits arbitrary files, including files without extensions. Adding files does not enforce type, count, or size limits, and does not inspect dump signatures. The attachment picker supports extended selection: Ctrl+A selects the current list, Ctrl-click toggles an item, and Shift-click selects a range. Confirming adds all selected files at once; folders remain available for navigation and are not attached. The list persists across picker openings. Adding a file does not automatically search for or read its contents.

### Current transport boundary

The current client transport uses the legacy v1 contract, which accepts only one `.dmp` file (32 bytes–32 MiB, `MDMP`). The UI may collect other files, but this does not mean v1 can transmit them. Submitting multiple files or a non-DMP file through v1 produces a clear error and preserves all cards. The client must not silently send only the first file or send a report without its attachments. Existing validation for a single `.dmp` remains until a new bot contract is implemented. Future transport limits and contract must be agreed separately.

## Build and integration status

GlassSettings x64/x86 builds and a server-project build have been confirmed; this does not confirm end-to-end delivery.

`GlassFeedbackBot` source is kept locally under `GlassFeedbackBot/` and excluded from Git. The repository contains only its handoff guide, [AGENT_HANDOFF.md](GlassFeedbackBot/AGENT_HANDOFF.md); a fresh clone does not include the receiver source.

**Integration with a running bot is not complete:** no HTTPS receiver is deployed/configured, no `GlassFeedbackEndpoint` has been provided for a verification build, and delivery of a report and attachments to Telegram has not been tested. Completion requires deploying the receiver with a private Telegram chat, building the client with its HTTPS URL, and manually verifying the full flow on x64 and x86. Do not treat delivery as verified before then.

The form mechanism and visuals were accepted by the user. Keep `ForceDisabled = true` and `AllowAttachmentTestingWhileDisabled = false`, `AllowMessageFieldTestingWhileDisabled = false` until the bot is connected and the requirements below are met. In Disabled mode, selection/removal, Ctrl+V, drop, category selection, typing, and submission are blocked; the overlay, Cancel, close button, and Telegram link remain available. The native drop target is not attached while Disabled, so the form does not advertise file acceptance via `WS_EX_ACCEPTFILES`.

<a id="обязательное-согласование-ограничений-после-подключения-бота"></a>

## Attachment policy required before enabling the bot

After connecting the bot, agree with the user on allowed file types and attachment limits: per-file size, total report size, and count if needed. Do not choose these limits unilaterally or treat legacy v1 limits as final.

Apply one consistent validation policy to:

1. File picker: type filters and validation for every selected item.
2. Drag-and-drop into the field: identical checks for WinUI and native shell drop.
3. Clipboard image paste (Ctrl+V): validate the generated PNG so clipboard input cannot bypass other paths.
4. Pre-submit and server-side validation: recheck type and size, including files that changed after selection. Picker extension filters alone are insufficient.

Explain rejection reasons clearly and preserve valid attachments and the description. Until the policy is agreed and implemented, the form remains forced Disabled. Removing Disabled alone does not make legacy v1 ready for multiple arbitrary files; the attachment-list transport and bot require separate implementation and end-to-end verification.

## Clipboard image attachments

While the form is open, Ctrl+V adds a clipboard bitmap to the attachment list as a separate PNG. It works when focus is on a button or card and does not require focus in the disabled description field. An active TextBox also handles its normal Paste event/command; ordinary text is not intercepted and is pasted normally.

Clipboard access occurs only on explicit paste. There is no `Clipboard.ContentChanged` listener or background monitoring; clipboard contents are not cleared or modified. Links, paths, or HTML without `StandardDataFormats.Bitmap` are not imported automatically.

Images use the shared card-creation path; no type/size/count limit is added specifically for pasted images. Sending, file selection, and repeated paste are blocked while a read/encode operation is busy; paste into the parent form is not handled while a child picker is open. Disabled-mode behavior follows `AllowAttachmentTestingWhileDisabled`; with the test flag off, paste is blocked. Legacy v1 does not gain PNG support: the transport returns a clear error and preserves the list.

`FeedbackClipboardImages` encodes the bitmap as PNG and stores temporary copies under `%LOCALAPPDATA%\GlassPlatform\Cache\Feedback\<dialog-id>`. Removing a card deletes only the temporary file owned by that dialog. Closing the form best-effort deletes its PNGs and directory. User-selected source files are never deleted. Closing during asynchronous paste cancels adding the file and deletes an incomplete output; keyboard handlers are removed in `finally`. Cleanup after an unexpected process exit is not guaranteed.

After confirmed submission, temporary PNGs are deleted immediately. On any form close, cleanup runs in `finally` before the success message opens. Failed submissions keep files for retry. Detaching a card removes only its temporary copy. File-system errors and process crashes prevent guaranteed cleanup.

## Drag-and-drop and temporary image lifecycle

Clipboard PNG names use a short per-dialog sequence (`Screenshot-1.png`, `Screenshot-2.png`, …); a per-dialog GUID directory ensures uniqueness across forms.

The body accepts multiple dropped files through WinUI drag/drop as `StorageItems` with Copy semantics. Only `StorageFile` items with local paths are added through the shared card list. Folders are not traversed or attached; URLs, HTML, and text are not imported. Duplicate paths are ignored. No new attachment count, size, or type limits are imposed; source files are never copied, moved, or deleted. Drop is ignored while sending, selecting, pasting, or closing. Disabled mode uses the same temporary test flag.

### Elevated shell drop

Because the application requires administrator privileges, ordinary OLE drop from a non-elevated Explorer may be blocked by UIPI. `FeedbackFileDropTarget` temporarily enables shell `WM_DROPFILES` and narrow, window-specific filters for `WM_DROPFILES` and `WM_COPYGLOBALDATA`. It does not allow `WM_COPYDATA` or other commands/messages.

Files are read, never executed. The target checks that the drop point is inside the body using DPI-aware coordinates and the current form state; it releases HDROP with `DragFinish`. Adding files is queued to the UI thread and state is checked again. On close, drop acceptance is disabled, subclasses are removed, and changed filters are reset (filters already allowed before attachment are left untouched). `WM_NCDESTROY` removes a subclass from a disappearing child HWND before the form closes. The UAC manifest and requested execution level are unchanged.

Shell drop attaches to the top-level HWND and its child HWNDs, including WinUI input/content windows; the list is checked again when the form is loaded. Per-window subclass/delegate, original `WS_EX_ACCEPTFILES`, and changed filters are preserved and restored on close.

`DragQueryPoint` returns coordinates for the receiving HWND. Convert them through screen coordinates to the main HWND's client coordinates, then to DIPs before checking body bounds. Otherwise the cursor can indicate acceptance while `WM_DROPFILES` is not handled or the point is rejected. For `DragQueryPoint` returning `FALSE`, the `DROPFILES` point is in screen coordinates (`fNC`); do not reject it unconditionally. Map client points with `ClientToScreen` first, then map both routes through `ScreenToClient`, DPI conversion, and the same body-bounds check. This does not relax state or drop-area checks; an out-of-body point is still rejected.

The WinUI path uses `IStorageItem.IsOfType(File)` rather than relying on `OfType<StorageFile>` or a specific WinRT projection. If file items arrive but no local paths can be obtained, show an error rather than silently succeeding. Both coordinate routes, DPI, negative screen coordinates, x64/x86, and distinct body areas require Windows verification.

## Debug-only drop diagnostics

By user decision, diagnostics are **Debug-only**, written with `System.Diagnostics.Debug.WriteLine` to Visual Studio's **Output → Debug** pane. No files, log directories, or rotation are used.

`FeedbackDropTrace.Write/Changed/Error` are marked `[Conditional("DEBUG")]`; Release builds omit the calls and argument evaluation. Session state, counters, constructor-time diagnostic collection, and `Dispose` contents are also guarded by `#if DEBUG`. Do not log attachment names/paths, report text, clipboard contents, or window-message payloads. Log exception type + HRESULT; capture Win32 errors immediately after failed calls.

Diagnostic events use the `[GlassSettings][FeedbackDrop]` tag and cover session/mode, native init/subclass/filter/accept/enumeration, surface load, WinUI enter/over/leave/drop, shell messages and coordinate mapping, UI dispatch, import/storage/card outcomes, and teardown. Repeated DragOver events log state changes and a summary count at close, not every mouse movement.

For local diagnosis, run a Debug build under Visual Studio, open **Output → Debug**, open the form, drop one ordinary local file, and close the form. Capture the tagged output from `session.begin` through `session.end`. Diagnostics are a troubleshooting aid, not evidence that every drag/drop path is fixed. Previously created diagnostic files are not modified or cleaned by newer builds.

## Message-field hint

The message field uses a shared Grid with a separate heading and overlay layer. In an enabled/test field, the overlay displays a short instruction to describe the issue and drop files. It is centered in both axes and hidden when the field receives focus or contains any text. On focus loss, it returns only if the field is empty; clearing text while focus remains does not show it again. The hint is not TextBox content and is never submitted; the TextBox placeholder is empty. `IsHitTestVisible = false` lets clicks, focus, Ctrl+V, and drop pass through. The real Disabled overlay retains its active Telegram link and existing disabled behavior.

The empty-field hint, Disabled overlay (including its link), and footer helper paragraph use `CreateFeedbackHint`: 11 DIP and the themed gray `TextFillColorSecondaryBrush`. User-entered text size/color is unchanged. Normal wrapping is retained; the instruction is limited to 360 DIP, Disabled text to 250 DIP, centered in the area without the heading.

## Layout and scrolling

`FeedbackDialogBodyPanel` measures the upper content and attachment block at natural height. The message field receives the remaining space, clamped to 100–214 px. If the body still exceeds the viewport at 100 px, an inner ScrollViewer scrolls the body; the footer remains separate. Lower controls and helper text remain reachable rather than being clipped. Horizontal scrolling is disabled. `BodyHandlesScroll = true` disables the hosted dialog's outer scroll because the body owns scrolling.

The actual viewport height is passed to the inner panel separately from the ScrollViewer's infinite measurement height. During arrange, the field must not grow back to 214 px based on the scroll extent. When the window grows, the field returns to 214 px and overflow/scrollbar disappear when content fits. Viewport changes invalidate measurement even if width is unchanged, so vertical resize works.

WinUI uses an overlay scrollbar. `ContentPanel` first measures at full width, shrinking the field to 100 px if necessary. If the body still overflows, a second measurement reserves 20 DIP at the right for the scrollbar and gap. Without overflow, the inset is zero and content uses full width. Arrange uses the same reduced width. Each check starts from full width rather than the previous inset, so removing attachments or enlarging the window cannot leave a stale scrollbar/inset. Do not change margins or repeatedly toggle layout properties during measure.

## File-picker filters and visibility

Available filters are **Crash dumps (*.dmp)** and **All files**; All files is selected by default and includes extensionless files. Hidden/System visibility follows Explorer settings using the shared file-picker policy; see [hosted file-picker visibility](GlassSettings-hosted-dialog.md#file-visibility-in-the-hosted-file-picker).

Adding files does not restrict extension, size, or signature. Attachment listing/preview is separate from the legacy v1 transport described above.

## Windows verification checklist

- Without an endpoint: verify the Disabled form, 214–100 px field, disabled category/actions, enabled Cancel/close, no focus via click or Tab, and the Telegram link in the overlay Grid. Check message centering and 250 px width while resizing, changing DPI, and switching themes.
- With an endpoint and `ForceDisabled = false`: verify input, attachment selection, automatic Windows/product metadata, and form retention after errors. With `ForceDisabled = true`, verify the same build blocks the form again.
- Verify the close button remains available in other hosted dialogs (`IsCloseButtonEnabled` defaults to `true`).
- Add a `.dmp`, image, text file, and extensionless file; check icons/names/close buttons, repeated-path deduplication, removal of only the chosen card, and hiding the container after removing the last card.
- Test wrap at different window widths, themes and DPI, with long filenames and multiple rows. The Choose file button remains in the right column; there is no horizontal scroll. The footer helper and warning remain one normally wrapped paragraph.
- Test extended selection in list/table/large-icon views and search results: Ctrl+A, Ctrl-click (including deselection), and Shift-click in both directions. Folders are not added; selection clears on folder/filter changes. Other file/folder pickers remain single-select by default.
- Test vertical resize with both modes and multiple card rows: field shrinks to 100 px before body scrolling; scroll to the final cards and warning, then enlarge and confirm the field returns to 214 px and the scrollbar/inset disappear when content fits.
- Test scrollbar appearance/disappearance during resize, attachment add/remove, hover and scrollbar dragging. Content must not overlap the bar and must regain full width when there is no overflow.
- Test Ctrl+V with focus in the field, Choose file, and Cancel; ordinary text paste, empty/busy clipboard, bitmap plus text format, repeated paste, closing during paste, and no paste handling after close. Confirm PNG cleanup and that source files remain intact.
- Test Explorer (non-elevated) → GlassSettings (elevated), one/multiple files, duplicate files, folders, drops inside/outside the body and after closing. Verify DPI, original-file integrity, no duplicate cards across WinUI/shell routes, and preservation of paste and picker multi-select.
- Test shell drop to the field, outside the field, after scrolling, during a child picker, and after close. Verify x64/x86, scaling, and no accepted drop outside the body. Legacy v1 does not send PNG or attachment lists.
