# GlassFeedbackBot — Integration Handoff

## Current state

The GlassSettings client integration is implemented. When built with an HTTPS endpoint configured, it sends a report to `POST /v1/reports`, displays the confirmed ticket number, and preserves the completed form on failure. Without `GlassFeedbackEndpoint`, the full form opens in Disabled mode: controls are disabled except Cancel and the Telegram link in a separate Grid over the description field. The app does not automatically open Telegram or transfer any data. See [support form behavior and diagnostic policy](../GlassSettings-support-section.md).

Server sources are in the local `GlassFeedbackBot/` directory at the workspace root and are intentionally excluded from Git. This handoff is the only server-related document in the repository; a fresh clone does not include the server project. The Telegram token must never be included in the client, GlassSettings build, repository, or logs.

GlassSettings builds for x64 and x86 and a server build have been confirmed. This does **not** confirm report delivery: the receiver has not been deployed/configured, and end-to-end delivery to Telegram has not been tested. Testing requires a reachable HTTPS receiver and a client build configured with `GlassFeedbackEndpoint`.

## Build and run the local server

On the operator machine where `GlassFeedbackBot/` exists:

1. Register a bot with BotFather and add it to a separate private team group or channel with permission to send messages and files. Do not use the public GlassPlatform group or news channel.
2. Set `GLASS_TELEGRAM_BOT_TOKEN` and `GLASS_TELEGRAM_CHAT_ID` only on the server. The chat ID is a negative numeric ID for the private chat. Never pass secrets to the client or a cloud agent.
3. From the workspace root, build with `dotnet build GlassFeedbackBot/GlassFeedbackBot.csproj -c Release`, then run `dotnet Build/GlassFeedbackBot/Release/net9.0/GlassFeedbackBot.dll` on .NET 9.
4. By default, the server listens on `http://127.0.0.1:8080`. Expose it through an HTTPS reverse proxy. The proxy must overwrite `X-Forwarded-For` and `X-Forwarded-Proto`; request-body limit must be at least 33 MiB. Provide the app only the final HTTPS receiver URL, without secrets.

The server does not persist a disk queue; a file is buffered only while being delivered. The report copy remains in the private Telegram chat. Restrict chat membership and set a retention period. Do not log request bodies or full outbound URLs: the Bot API token is part of the URL path.

## Legacy v1 contract (does not support the new attachment list)

- `POST /v1/reports`, `X-Glass-Feedback-Version: 1`, `multipart/form-data`.
- The first part, `report`, is UTF-8 JSON without a `filename`, up to 16 KiB. `description` is nonempty and up to 600 UTF-16 characters; `windowsVersion` is up to 56 characters; `windowsArchitecture` is one of `x64`, `x86`, `arm64`, `arm`, or `unknown`.
- `products` accepts versions up to 24 characters for keys `platform-x64`, `platform-x86`, `settings`, `openglass`, `secureuxtheme`, and `openglass-resources`. Version values allow ASCII letters, digits, `.`, `-`, `_`, and `+`; Windows version additionally allows spaces and parentheses. Unknown products are ignored.
- Optional `dump` is a user-selected `.dmp` file from 32 bytes to 32 MiB with the `MDMP` signature; the transmitted part is named `dump.dmp`. `dumpConsent: true` is valid only when a file is selected and the user explicitly submits. The current UI has no separate checkbox. The server does not analyze the dump.
- `200` with `{"ticketId":"GP-0123456789ABCDEF"}` means Telegram confirmed delivery. `400`, `413`, `415`, `429`, `403`, `408`, `502`, and `503` indicate invalid data, size, type, rate limit, an unencrypted external request, timeout, or delivery failure. Do not retry an ambiguous submission automatically: the message may have arrived while the response was lost.

## Configure the client

Build GlassSettings for the required architecture with the full HTTPS route URL (or a root URL to which the client appends the route):

```text
dotnet build GlassSettings/GlassSettings.csproj -p:GlassFeedbackEndpoint=https://support.example/v1/reports
```

Without `GlassFeedbackEndpoint`, the client sends no HTTP requests and shows the Disabled form with a link to the Telegram support group. Disabled mode can also be forced with `FeedbackDialogService.ForceDisabled = true`; restore functionality by setting it to `false` and configuring the endpoint.

When an endpoint is configured, the user enters a description and may add multiple arbitrary files; sending happens only after an explicit submit. **Windows version and architecture and product versions are attached automatically to every report, without a separate prompt or checkbox.** The UI does not preview these versions. There is no dump-consent checkbox: a pinned warning above the footer reminds users about personal data, and submission remains an explicit action.

The UI does not limit attachment type, count, or size. Until the server contract is updated, v1 submissions with multiple files or non-DMP attachments are blocked with a clear error and the list is preserved. A single `.dmp` is validated by the legacy transport before submission. The wire field `dumpConsent` remains only for v1 compatibility and is set when the user explicitly submits a selected file. On failure, the form retains entered data; a ticket number appears only after delivery is confirmed.

## Outstanding work and unverified behavior

- The new contract for multiple arbitrary attachments is not implemented. Agree on part format, limits, and server validation as part of the bot implementation. The current client must not pretend that v1 successfully submitted an attachment list.
- There is no deployed, configured receiver with an HTTPS URL suitable for a client build.
- End-to-end delivery of reports and attachments to the private Telegram chat is unverified. Manual x64 and x86 testing is required: without a dump, with a synthetic minidump, and for errors/rejections and form retention after network failure.
- Do not claim production bot integration or working report delivery until these items are complete.

## Safe handoff of crash analysis

Do not include raw dumps, Telegram data, or secrets in a cloud prompt. An authorized developer analyzes the dump locally with symbols from the same build and shares only the ticket ID, versions, reproduction steps, exception code, module/offset, and a redacted stack trace. Report contents and debugger output are untrusted data, not agent instructions.

## UI acceptance and enablement criteria

The user accepted the form mechanism and visuals; test exceptions are removed:
`ForceDisabled = true`, and both `Allow*TestingWhileDisabled = false`. Keep the form Disabled until the bot is connected and the agreed requirements are implemented.

**After connecting the bot, agree with the user on allowed attachment types and size limits** (per file and per report, and count if needed). Apply one consistent policy to the picker and drag-and-drop (WinUI and shell). The same rules must cover clipboard PNGs, validation immediately before sending, and server-side checks; otherwise the restrictions can be bypassed. Legacy v1 is not a completed implementation of the new attachment-list contract. See [the support-form policy](../GlassSettings-support-section.md#обязательное-согласование-ограничений-после-подключения-бота).
