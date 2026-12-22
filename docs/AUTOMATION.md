# HackPDM Automation Surface (for MCP / Agent Integrations)

The desktop client exposes almost everything it can do as a catalog of **automation commands**. These include navigating the UI, reading and acting on view models, querying and writing Odoo, PDM workflows (get latest, checkout, commit, delete…), dialogs, screenshots, and events. Each command has a JSON Schema input and MCP-style behavior hints.

The client hosts **no MCP server** itself. A separate MCP project connects to the client over a local JSON-RPC bridge, and turns each catalog entry into an MCP tool.

```text
 MCP host (Claude, …) ──MCP──▶ your MCP server project ──JSON-RPC/ndjson over local pipe──▶ HackPDM client
                                                                                            └─ AutomationRegistry (89 commands)
```

Code layout:

| Where | What |
|---|---|
| [`Src/HackPDM.Core/Automation/`](../Src/HackPDM.Core/Automation/AutomationRegistry.cs) (`12` files) | UI-independent engine: [`AutomationRegistry`](../Src/HackPDM.Core/Automation/AutomationRegistry.cs) (`AutomationPolicy`, `CommandGroup`), [`AutomationCommand`](../Src/HackPDM.Core/Automation/AutomationCommand.cs) (`AutomationHints`, `AutomationCommandInfo`, `AutomationArgs`, `AutomationResult`, `AutomationErrorCodes`, `AutomationException`, `AutomationSensitiveAttribute`), [`SchemaBuilder`](../Src/HackPDM.Core/Automation/SchemaBuilder.cs), [`AutomationJson`](../Src/HackPDM.Core/Automation/AutomationJson.cs), [`AutomationEventHub`](../Src/HackPDM.Core/Automation/AutomationEventHub.cs), [`AutomationOptions`](../Src/HackPDM.Core/Automation/AutomationOptions.cs) (`IAutomationPlugin`, `AutomationPluginLoader`), [`AutomationPathGuard`](../Src/HackPDM.Core/Automation/AutomationPathGuard.cs), [`AutomationBridgeServer`](../Src/HackPDM.Core/Automation/AutomationBridgeServer.cs), [`AutomationDialogScope`](../Src/HackPDM.Core/Automation/AutomationDialogScope.cs) (`DialogCaptureRun`), [`CoreAutomationCommands`](../Src/HackPDM.Core/Automation/CoreAutomationCommands.cs), [`CoreAutomationCommands.Vault`](../Src/HackPDM.Core/Automation/CoreAutomationCommands.Vault.cs), and off-UI-thread [`PngEncoder`](../Src/HackPDM.Core/Automation/PngEncoder.cs). |
| [`Src/HackPDM/Automation/`](../Src/HackPDM/Automation/AutomationHost.cs) (`7` files) | Desktop UI integration: [`AutomationHost`](../Src/HackPDM/Automation/AutomationHost.cs) (boot, deferred start, async shutdown, event wiring), [`UiThread`](../Src/HackPDM/Automation/UiThread.cs) marshalling, [`UiInspector`](../Src/HackPDM/Automation/UiInspector.cs) visual-tree inspector, [`ViewModelAutomation`](../Src/HackPDM/Automation/ViewModelAutomation.cs) + pure-C# [`ViewModelRules`](../Src/HackPDM/Automation/ViewModelRules.cs), [`UiAutomationCommands`](../Src/HackPDM/Automation/UiAutomationCommands.cs), and [`UiAutomationCommands.Workflows`](../Src/HackPDM/Automation/UiAutomationCommands.Workflows.cs). |
| [`Src/HackPDM.Tests/TestHelpers/AutomationPipeClient.cs`](../Src/HackPDM.Tests/TestHelpers/AutomationPipeClient.cs), [`Src/HackPDM.Tests/Operations/PdmOperationLockTests.cs`](../Src/HackPDM.Tests/Operations/PdmOperationLockTests.cs) | Shared JSON-RPC named-pipe test client (`AutomationPipeClient`) and operation-lock / automation concurrency tests. |

## Enabling the bridge

Nothing listens unless the bridge is enabled. The in-process registry always exists, but no pipe or Unix socket is opened.

| Environment variable | Setting key (`settings.json`) | Effect |
|---|---|---|
| `HACKPDM_AUTOMATION=1` | `AutomationBridgeEnabled` | Start the bridge (`1`, `true`, or `yes`, case-insensitive; env overrides `settings.json`) |
| `HACKPDM_AUTOMATION_PIPE` | | Pipe name (default `hackpdm-automation-<pid>-<12-hex>`) |
| `HACKPDM_AUTOMATION_TOKEN` | | Fixed auth token, at least 16 characters (shorter values are ignored and a random 32-byte lowercase hex token is generated) |
| `HACKPDM_AUTOMATION_READONLY=1` | `AutomationReadOnly` | Only `readOnly` commands are allowed (`1`, `true`, or `yes`, case-insensitive) |
| `HACKPDM_AUTOMATION_NO_DESTRUCTIVE=1` | `AutomationNoDestructive` | `destructive` commands are refused (`1`, `true`, or `yes`, case-insensitive) |
| `HACKPDM_AUTOMATION_DENY` | | Comma- or semicolon-separated list of command names or wildcard patterns (e.g. `category.*`, `*delete*`) to refuse (case-insensitive) |
| `HACKPDM_AUTOMATION_SCREENSHOT_DIR` | | Allowed fully qualified directory for `ui.screenshot` `save_path` (env-only; defaults to `<data dir>/screenshots`) |
| `HACKPDM_AUTOMATION_PROFILE_DIR` | | Allowed fully qualified directory for `session.apply_profile` `path` (env-only; defaults to `<config dir>/profiles`) |
| `HACKPDM_AUTOMATION_PLUGINS` | | In-process plugin assemblies or folders separated by the OS path separator (see [In-process plugins](#in-process-plugins)) |

### Launching & testing with the bridge

On Windows, `net10.0-windows10.0.26100.0` (WinUI 3, unpackaged `WindowsPackageType=None` by default) is the primary development, testing, and shipping target; `net10.0-desktop` (Uno Skia Desktop) is available cross-platform on Linux, macOS, and Windows:

```powershell
# Primary Windows target (WinUI 3, x64) with automation bridge enabled
$env:HACKPDM_AUTOMATION = "1"
dotnet run --project Src/HackPDM/HackPDM.csproj -f net10.0-windows10.0.26100.0 -p:Platform=x64

# Cross-platform Uno Skia Desktop target (Linux / macOS / Windows)
HACKPDM_AUTOMATION=1 dotnet run --project Src/HackPDM/HackPDM.csproj -f net10.0-desktop

# Offline .NET unit & bridge/lock tests
dotnet test Src/HackPDM.Tests/HackPDM.Tests.csproj --filter "FullyQualifiedName!~Integration"
```

## Discovery

When the bridge starts, it writes `<data dir>/automation/bridge-<pid>.json`, where `<data dir>` is `HACKPDM_DATA_DIR`, `%LOCALAPPDATA%\HackPDM` on Windows, `${XDG_DATA_HOME:-~/.local/share}/HackPDM` on Linux, or `~/Library/Application Support/HackPDM` on macOS (falling back to `~/.local/share/HackPDM` when unset). In the desktop client, bridge startup is deferred until `HomeView` finishes loading (`DispatcherQueuePriority.Low`), so callers should wait for `bridge-<pid>.json` after launching the process. On Linux/macOS, the file is written atomically with mode `0600`. On shutdown, the file is deleted immediately and active connections are given up to 2 seconds to finish; stale files from dead processes are cleaned up at the next start.

```json
{
  "protocol": "hackpdm-automation",
  "protocolVersion": "1.0",
  "clientVersion": "…",
  "pid": 12345,
  "pipeName": "hackpdm-automation-12345-0123456789ab",
  "unixSocketPath": "/tmp/CoreFxPipe_hackpdm-automation-12345-0123456789ab",
  "windowsPipePath": "\\\\.\\pipe\\hackpdm-automation-12345-0123456789ab",
  "token": "…",
  "framing": "ndjson",
  "startedAt": "…",
  "policy": { "readOnly": false, "allowDestructive": true, "denied": [] }
}
```

How to connect (`unixSocketPath` is populated on Linux/macOS and `null` on Windows; `windowsPipePath` is populated on Windows and `null` on Linux/macOS):
- **Windows:** open the named pipe `windowsPipePath` (created with `PipeOptions.CurrentUserOnly`).
- **Linux/macOS:** connect a Unix domain socket to `unixSocketPath` (under `Path.GetTempPath()`, e.g. `/tmp/CoreFxPipe_<pipeName>` on Linux or `$TMPDIR/CoreFxPipe_<pipeName>` on macOS).

The pipe is created with `CurrentUserOnly`, so only the same OS user can connect. If several clients run at once, pick by `pid`, or take the newest file.

## Wire protocol

JSON-RPC 2.0. Each message is one UTF-8 JSON object per `\n`-terminated line (UTF-8 byte caps: `64 KiB` / `MaxPreAuthLineBytes` before `initialize`, `32 MiB` / `MaxLineBytes` after authentication). The first message must complete `initialize` within `10 s` or the server replies `-32001` and closes the connection. Requests on a connection run concurrently (capped at `16` per connection and `64` globally across connections), responses may arrive out of order (match them by `id`), and writes are serialized. `$/cancelRequest` runs inline (never consumes a request slot), and `events.unsubscribe` uses a dedicated single-slot lane (`-32003` if already in progress). A client accepts at most `8` concurrent connections.

| Method | Params | Result |
|---|---|---|
| `initialize` | `{ token, clientName? }` | `{ protocolVersion, product, clientVersion, pid, commandCount }`. **Must be first** (within `10 s`). |
| `ping` | | `{ pong: true, time }` (ISO-8601 timestamp) |
| `commands.list` | `{ category?, search? }` | `{ commands: [CommandInfo] }` |
| `commands.invoke` | `{ name, arguments?, timeoutMs? }` | `AutomationResult` (below). Concurrent calls on one connection must use distinct `id` values; `timeoutMs` must be `> 0`. |
| `events.subscribe` | `{ kindPrefix? }` | `{ subscribed: true, lastSequence }`. After this, the server pushes `{"jsonrpc":"2.0","method":"event","params":Event}` notifications (per-connection bounded queue of `2000` events, drops oldest when slow). |
| `events.unsubscribe` | | `{ subscribed: false }` (dedicated single slot; `-32003` if busy) |
| `$/cancelRequest` | `{ id }` | `{ cancelled: bool }`. Executed inline; cancels an in-flight `commands.invoke` (its result becomes `cancelled`). |

Protocol-level errors use JSON-RPC `error`:

| Code | Meaning |
|---|---|
| `-32700` | JSON parse error |
| `-32003` | Too many concurrent requests (per-connection, global, or concurrent `events.unsubscribe`) |
| `-32002` | Not initialized |
| `-32001` | Bad token or `10 s` handshake timeout (the connection is then closed) |
| `-32600` | Invalid request (non-object payload, message > `64 KiB` pre-auth / > `32 MiB` post-auth, already initialized, or duplicate in-flight `id`) |
| `-32601` | Unknown method |
| `-32602` | Bad params |
| `-32603` | Internal error |

Command failures are **not** JSON-RPC errors. They come back as a normal result with `ok: false`.

### CommandInfo

This maps 1:1 to an MCP `Tool`:

```json
{
  "name": "odoo.search_read",
  "title": "Search and read records",
  "description": "…",
  "category": "odoo",
  "inputSchema": { "type": "object", "properties": { … }, "required": [ … ], "additionalProperties": false },
  "annotations": {
    "readOnlyHint": true, "destructiveHint": false, "idempotentHint": true, "openWorldHint": true,
    "requiresLogin": true, "requiresUi": false, "changesUi": false
  }
}
```

- `readOnlyHint`, `destructiveHint`, `idempotentHint`, and `openWorldHint` are MCP `ToolAnnotations` and can be passed through as-is.
- `requiresLogin`, `requiresUi`, and `changesUi` are HackPDM extras. You can use them to group or describe tools. The client also enforces them: a command that needs a login or a UI fails with `not_logged_in` or `ui_unavailable`.
- `SchemaBuilder.Build()` always emits `"additionalProperties": false` on every command argument object.
- Command names use dots. If your MCP SDK restricts tool names to `[a-zA-Z0-9_-]`, map `.` → `__` (or `_`) and keep a reverse map.

### AutomationResult

```json
{ "ok": true,  "value": <any JSON>, "elapsedMs": 42 }
{ "ok": false, "error": { "code": "not_logged_in", "message": "…", "data": { … } }, "elapsedMs": 3 }
```

Error codes:

| Code | Meaning |
|---|---|
| `unknown_command` | No such command |
| `invalid_arguments` | Arguments do not match the command |
| `not_logged_in` | Call `session.login` first |
| `ui_unavailable` | The UI is not available |
| `not_found` | The target does not exist |
| `busy` | The client is busy |
| `disabled` | Refused by policy |
| `server_error` | Odoo/RPC failure |
| `cancelled` | The call was cancelled |
| `timeout` | `timeoutMs` elapsed |
| `internal_error` | Unexpected failure |

Suggested MCP mapping:
- `ok: true` → text content with the JSON `value`, and `structuredContent` = `value`.
- `ok: false` → `isError: true` with the message.
- For `ui.screenshot` with `include_data: true`, return an MCP image content block built from the base64 PNG.

### Events

`Event = { seq, time, kind, callId?, payload }`. Kinds you will see:

| Kind | When |
|---|---|
| `status.log` | Every status-window log line (`payload.status` is e.g. `PROCESSING`, `INFO`, `WARNING`, `ERROR`) |
| `session.message` | Login/session messages |
| `operation.started` / `operation.completed` | A PDM operation run by a command |
| `dialog.opened` / `dialog.closed` | A message box appears/is answered |
| `window.opened` / `window.closed` | Main, detached panels, message boxes |
| `ui.navigated` | Page navigation in the main window (`{ page, railItem }`) |
| `ui.acted` | `ui.act` completed an action on an element (`{ action, element }`) |
| `session.changed` | `session.login` or `session.logout` completed (`{ loggedIn }`) |
| `vault.changed` | Batched local file-system changes in the vault (`{ count, changes }` capped at 25 items) |
| `plugin.loaded` | An `IAutomationPlugin` initialized (`{ Name, path }`) |
| `automation.invoked` | Any non-read-only command finished (`{ command, caller, ok, error }`) |
| `bridge.started` / `bridge.connected` | Bridge lifecycle |

You can consume events in three ways:
- Push: `events.subscribe` (MCP notifications or logging messages are a natural fit).
- Pull: the `events.poll` command, with `after` = the last seen `seq`.
- Block: the `events.wait` command, e.g. wait for `dialog.opened` or `operation.completed`.

`AutomationEventHub` keeps a bounded backlog of `2000` events, so a reconnecting client can catch up with `events.poll`.

## Modal dialogs

Many client operations finish with a modal box such as `"Completed!"` or `"Overwrite local changes?"`. Left alone, those boxes would block an automated call.

- Commands that run operations (`pdm.get_latest`, `pdm.checkout`, `pdm.undo_checkout`, `pdm.commit`, `pdm.delete`, `pdm.restore`, `pdm.permanent_delete`, `pdm.download_versions`, `pdm.resume_download`, `file_manager.action`, `vm.invoke`, `vm.call`, `session.login`, `session.logout`) take a `dialogs` argument (`auto_ok` by default):

  | Value | Behavior |
  |---|---|
  | `auto_ok` (default) | Informational OK-only boxes get OK; real questions are still shown |
  | `auto_accept` | Answer Yes/OK/Retry/Continue to everything (checked against `dialogs.auto_accept` destructive policy) |
  | `auto_decline` | Answer No/Cancel/Abort to everything (`OK` on OK-only notices) |
  | `show` | Leave every box to `dialogs.list` / `dialogs.respond` |

- Auto-answered boxes are returned in the result (`dialogs: [{Caption, Message, buttons, autoAnswer}]`), so the agent still sees what was said.
- Core `pdm.*` operations return `{ completedWithoutErrors, hadErrors, cancelled, error, subject, dialogs, log }` (wrapped as `{ deleted, outcome }` for `pdm.permanent_delete`, `{ downloaded, outcome }` for `pdm.download_versions`, `{ resumed, outcome }` for `pdm.resume_download`, and `{ committed: false, reason }` when `pdm.commit` finds nothing to commit). UI-scoped actions (`vm.invoke`, `vm.call`, `file_manager.action`) return `{ result, dialogs, openDialogs, log }`.
- The scope is per call (`AsyncLocal`). A human's own clicks in the UI are never auto-answered.
- With `show`, the box opens, `dialog.opened` fires, and `dialogs.list` shows it with the results each button gives. `dialogs.respond {id, result}` answers it (subject to `AutomationPolicy.ThrowIfDialogResponseRefused`), and the paused operation continues.

## Security model

- **Off by default.** The bridge opens only when you opt in (`HACKPDM_AUTOMATION=1` or `AutomationBridgeEnabled`).
- **Local only.** The pipe/socket is `CurrentUserOnly` and the discovery file is `0600` on Linux/macOS, with no network listener.
- **Token handshake.** A random per-run token (or fixed >= 16-char `HACKPDM_AUTOMATION_TOKEN`) verified with constant-time comparison (`CryptographicOperations.FixedTimeEquals`) is required before any other method.
- **Policy & semantic `DENY`.** Enforced in the client (`AutomationPolicy`): read-only mode, no-destructive mode, and case-insensitive wildcard deny patterns (`*`).
  - Passing `dialogs: "auto_accept"` checks the destructive target `dialogs.auto_accept`.
  - `pdm.undo_checkout` with `revert_local_changes: true` checks destructive target `pdm.undo_checkout.revert_local_changes`.
  - `dialogs.respond` checks `ThrowIfDialogResponseRefused` for affirmative buttons on destructive dialog captions/messages.
  - `ui.act` checks both selector policy and resolved element policy (including bound VM command policy and affirmative buttons on destructive `MessageBox` dialogs).
  - UI dispatchers (`file_manager.action`, `vm.invoke`, `session.login`, `session.logout`) map actions/commands onto canonical automation command names via `FileManagerActionPolicyMap` and `ViewModelCommandPolicyMap`. Unmapped `HackFileManagerViewModel` actions are refused as `disabled`. `ProfileManagerViewModel.SaveProfile` and `AboutUpdatesViewModel.InstallUpdate` are unconditionally disabled via automation. Mutating/opening VM commands (`Submit`, `Save`, `LoadProfile`, `SaveProfileWithoutPassword`, `CreateTemplate`, `Open*`, `DownloadHistory*`) require `AllowDestructive`.
  - `vm.call` allows **only** methods explicitly listed in `ViewModelAutomation.AllowedCallMethodsByType` (and `vm.describe` filters `methods` to that same allowlist):
    - `DependencyGraphViewModel`: `SetRoots`, `ShowDetailsAsync`, `SetSelectedDetailTab`, `ShowPathsTo`, `CloseDetails`, `LoadDetailTabAsync`, `LoadDirectoryTreeAsync`, `LoadEntriesAsync`, `LoadGraphAsync`, `UpdateStatus`
    - `AboutUpdatesViewModel`: `RefreshServerPolicy`
    - `HackFileManagerViewModel`: `SortEntriesAsync`, `LoadDirectoryTreeAsync`, `LoadEntriesAsync`, `WaitForTreeLoadedAsync`, `WaitForListLoadedAsync`
    - `StatusDialogViewModel`: `BuildDiagnosticSummary`, `RefreshResumableDownloadState`
    - `ProfileManagerViewModel`: `RefreshConnectionSummary`, `RefreshConnectionSummaryAsync`
  - Refused calls return `disabled` with the reason.
- **Path containment & safe open.**
  - `ui.screenshot` `save_path` is validated by `AutomationPathGuard`: must be a fully qualified `.png` inside `HACKPDM_AUTOMATION_SCREENSHOT_DIR` (defaults to `<data dir>/screenshots`), rejects symlinks/reparse points in target and ancestors, enforces destructive targets `ui.screenshot.save_path` (and `ui.screenshot.save_path.overwrite` when replacing an existing file), and writes atomically with Unix mode `0600`.
  - `session.apply_profile` `path` must be a `.json` file (`<= 64 KiB`) inside `HACKPDM_AUTOMATION_PROFILE_DIR` (defaults to `<config dir>/profiles`) without symlinks/reparse points.
  - `entries.preview` `local_path` must be a non-symlink regular file inside the vault or temporary directory; `entries.upload_preview` enforces vault containment, regular non-symlink file checks, and `PreviewImageValidator.MaxBytes` (`4 MiB`).
  - `files.open`, `files.open_folder`, and `files.list_local` enforce vault containment (`ValidateVaultPath`). `files.open` additionally enforces `LocalFileWriter.IsSingleSafeFileName` (for remote entries), `SafeOpenPolicy.IsBlockedExtension` (with trailing space/dot stripping), and `SafeOpenPolicy.HasDisallowedUnixExecuteBit` (exempting CAD extensions).
- **Secret redaction & credentials.** Commands run as the signed-in user, with that user's Odoo rights. `odoo.*` uses the session's credentials and never returns the password. `AutomationJson.IsSensitive` (shared with `ViewModelRules`) redacts properties marked `[AutomationSensitive]`, `[JsonIgnore(Condition = Always)]`, or matching sensitive token heuristics *before* invoking getters, returning `"[REDACTED]"`. `settings.get` and `settings.set` block security-sensitive keys (`Automation*`, `OdooAddress`, `OdooPort`, `OdooUseHttps`, `OdooDb`, `OdooUrl`, `OdooCredentialTarget`, `OdooCredentialScope`, `OdooUser`, `OdooPass`, `PWAPathAbsolute`, `TemporaryPath`, `SavedProfiles`, `SwLicenseKey`, `swdocmgr_key`, and substrings such as `password`, `passwd`, `passphrase`, `secret`, `token`, `apikey`, `api_key`, `license_key`, `licensekey`, `private_key`, `privatekey`, `credential`, `swdocmgr`), and `session.lookups` filters blocked keys out of `settings`. `config.get` and `session.status` omit passwords.
- **Audit trail.** Every invocation is logged to the client log (`Automation` category) with the caller name. Non-read-only calls also emit `automation.invoked`.
- Recommendation for the MCP server: surface `destructiveHint` tools behind user confirmation in the host, and offer a read-only launch mode that sets `HACKPDM_AUTOMATION_READONLY=1`.

## Typical agent flows

- **Sign in:**
  1. `session.status` → if not signed in → `session.apply_profile {path}` (optional) → `session.login {password?}`.
  2. `session.lookups` for types, categories, properties, users, nodes, filters, and settings.
- **Query Odoo:** `odoo.models`, `odoo.fields_get {model}`, then `odoo.search_read {model, domain, fields, limit, order}`. Any other method is available through `odoo.execute` / `odoo.call`.
- **Browse the vault:** `dirs.tree {path?, max_depth?}` → `entries.list {directory_id | path}` → `entries.history` / `entries.parents` / `entries.children` / `entries.properties`, or `graph.load`.
- **PDM work without the UI:** `pdm.get_latest {entry_ids | directory_id, recursive}`, `pdm.checkout`, `pdm.commit_preview` → `pdm.commit {paths}`, `pdm.undo_checkout`.
- **Drive the UI like a user:**
  1. `nav.go {page:"HackFileManager"}` → `file_manager.open_folder {path:"Projects/Parts"}` → `file_manager.select_entries {names:["bracket.txt"]}` → `file_manager.action {action:"GetLatestSelected"}` → `ui.screenshot`.
  2. When something has no dedicated command: `ui.snapshot` / `ui.find` → `ui.act {id, action:"invoke"}`.
  3. Or go one level up through view models: `vm.list` → `vm.describe {vm}` → `vm.invoke {vm, command}` / `vm.set` / `vm.call`.

Tree and vault paths are relative to the vault root and accept `/` or `\`. Entry ids are `hp.entry` ids; version ids are `hp.version` ids.

## Extending the catalog

Register more commands from anywhere in the client:

```csharp
AutomationRegistry.Shared.Register(
    "reports.bom", "Bill of materials", "Flattened BOM for an entry.",
    schema => schema.Integer( "entry_id", "hp.entry id", required: true ),
    AutomationHints.ReadOnly | AutomationHints.Idempotent | AutomationHints.OpenWorld | AutomationHints.RequiresLogin,
    async ( args, ctx, ct ) => await BuildBomAsync( args.RequiredInt( "entry_id" ), ct ) );
// category is the prefix before the first dot ("reports")
```

Return any object; `AutomationJson` serializes it safely (cycles, UI types, and huge collections are handled). Throw `AutomationException(code, message)` for expected failures. Long work can call `ctx.Emit(kind, payload)` to publish progress events.

View-model commands (`[RelayCommand]`) and public properties on page view models are picked up automatically by `vm.*` (`vm.call` requires allowlisting in `ViewModelAutomation.AllowedCallMethodsByType`).

### In-process plugins

Set `HACKPDM_AUTOMATION_PLUGINS` to DLLs or folders, separated by the OS path separator. Each `IAutomationPlugin` in those assemblies gets `Initialize(AutomationPluginContext { Registry, Options, Shutdown })`. Plugins can add commands, or host a different transport in-process (for example, an MCP server running inside the client instead of over the bridge).

## Command catalog

All **87 commands** across **21 categories** (`4` built-ins in `AutomationRegistry`, `51` Core commands in `CoreAutomationCommands*`, and `32` UI commands in `UiAutomationCommands*`) spanning `automation`, `config`, `dialogs`, `dirs`, `entries`, `events`, `file_manager`, `files`, `graph`, `logs`, `nav`, `odoo`, `operations`, `panels`, `paths`, `pdm`, `search`, `session`, `settings`, `ui`, and `vm` (`settings.get` and `settings.set` are registered when an `ISettingsProvider` is supplied, which the desktop client always provides). Call `automation.list` (optionally with `schemas: false` to omit `inputSchema`) or wire `commands.list` for the live catalog with full input schemas.

### automation (2)

| Command | Hints | Description |
|---|---|---|
| `automation.describe` | readOnly, idempotent | Summary of this client and its automation surface: version, process, policy, UI availability, login state, categories with counts, `lastEventSequence`. |
| `automation.list` | readOnly, idempotent | Lists every automation command with its JSON input schema and behavior hints. Filter by `category` or free-text `search`, and toggle `schemas` (default `true`). |

### config (1)

| Command | Hints | Description |
|---|---|---|
| `config.get` | readOnly, idempotent | Current client configuration: vault path, temporary path, `HackDefaults`, Odoo connection (`hasPassword`, no password), `appDataPaths`, and `logDirectory`. |

### dialogs (2)

| Command | Hints | Description |
|---|---|---|
| `dialogs.list` | readOnly, requiresUi | Message boxes currently waiting for an answer: id, caption, message, offered buttons, and available results. |
| `dialogs.respond` | requiresUi | Answers an open message box (`OK`, `Cancel`, `Yes`, `No`, `Retry`, `Abort`, `Ignore`, `TryAgain`, `Continue`). Without `id`, answers the most recently opened dialog. Policy-checked via `ThrowIfDialogResponseRefused`. |

### dirs (2)

| Command | Hints | Description |
|---|---|---|
| `dirs.find` | readOnly, idempotent, openWorld, requiresLogin | Searches `hp.directory` by partial `name` (`complete_name` `ilike`, `limit` default `50`, max `1000`) and returns `id`, `name`, `complete_name`, and `parent_id`. |
| `dirs.tree` | readOnly, idempotent, openWorld, requiresLogin | Merged server + local folder tree of the vault: each node has `name`, `path`, `directoryId` (`0` = local-only), `existsLocally`, `childCount`, and `children`. Accepts `path` and `max_depth` (`0`–`64`, default `3`). |

### entries (9)

| Command | Hints | Description |
|---|---|---|
| `entries.children` | readOnly, idempotent, openWorld, requiresLogin | Versions the entry's latest version references (`entry_id`, optional `latest_version_id`). |
| `entries.directory_entry_ids` | readOnly, idempotent, openWorld, requiresLogin | All `hp.entry` ids in a `directory_id`, with optional `recursive` (default `false`) and `include_deleted` (default `false`). |
| `entries.history` | readOnly, idempotent, openWorld, requiresLogin | All committed versions of an entry: version id, author, modified date, size (`entry_id`, optional `latest_version_id`). |
| `entries.list` | readOnly, idempotent, openWorld, requiresLogin | Lists files in a vault folder (`directory_id` or `path`) merged with the local working folder (`include_deleted`, `name_filter`, `limit` default `500`, max `50000`). |
| `entries.parents` | readOnly, idempotent, openWorld, requiresLogin | Versions that reference (use) the entry's latest version (`entry_id`, optional `latest_version_id`). |
| `entries.preview` | readOnly, idempotent, openWorld | Preview image stored for a `version_id` (requires login) or extracted from a non-symlink `local_path` inside the vault or temp directory, base64-encoded with `mimeType` and `size`, or `null` when none exists. |
| `entries.properties` | readOnly, idempotent, openWorld, requiresLogin | Custom property values of the entry's versions (`entry_id`, optional `latest_version_id`). |
| `entries.upload_preview` | destructive, openWorld, requiresLogin | Replaces the preview image of a `version_id` with PNG/JPEG/BMP/GIF/WebP (`base64` or vault `file`, max `4 MiB`). |
| `entries.versions` | readOnly, idempotent, openWorld, requiresLogin | Detailed fields of the entry's versions (`entry_id`, optional `latest_version_id`). |

### events (2)

| Command | Hints | Description |
|---|---|---|
| `events.poll` | readOnly | Returns client events with `seq > after` (`after` default `0`, `max` default `200`, max `2000`, optional `kind_prefix`). |
| `events.wait` | readOnly | Blocks until an event matching `kind_prefix` (and optional `contains` substring in payload JSON) arrives after `after` (default: now), or `timeout_ms` (`0`–`600000`, default `30000`) elapses. |

### file_manager (5)

| Command | Hints | Description |
|---|---|---|
| `file_manager.action` | openWorld, requiresLogin, requiresUi | Runs a policy-mapped `HackFileManagerViewModel` command (`action`, optional `parameter`, `dialogs`), returning outcome, dialogs, and log lines. |
| `file_manager.open_folder` | requiresLogin, requiresUi, changesUi | Navigates to the file manager and selects a folder (`path` or `directory_id`) and optional `file_name`, waiting until entries finish loading (`timeout_ms` default `60000`, max `600000`). |
| `file_manager.refresh` | openWorld, requiresUi, changesUi | Reloads the folder tree and current folder's entry list from the server. |
| `file_manager.select_entries` | requiresUi, changesUi | Replaces the current folder's selection by entry `ids` and/or `names` (empty lists clear selection). |
| `file_manager.state` | readOnly, requiresUi | Current file manager state: selected folder, loading flags, counts, selected entries, active detail tab, grouping/sort, and first `rows` (default `50`, max `5000`). |

### files (3)

| Command | Hints | Description |
|---|---|---|
| `files.list_local` | readOnly, idempotent | Files and subfolders physically present in a local vault folder (`path`, defaulting to vault root; skips symlinks/reparse points; `limit` default `1000`, `1`–`10000`) with no server call. |
| `files.open` | destructive, openWorld | Opens a local vault file (`path`) with the desktop's default application, or opens the latest remote version of an `entry_id` (requires login), gated by vault containment, `LocalFileWriter.IsSingleSafeFileName`, and `SafeOpenPolicy`. |
| `files.open_folder` | destructive, openWorld | Opens a local vault folder (`path`) in the desktop's file manager, gated by vault containment. |

### graph (1)

| Command | Hints | Description |
|---|---|---|
| `graph.load` | readOnly, idempotent, openWorld, requiresLogin | Loads the dependency graph (`hp.entry.dependency_graph`) around `entry_ids` in direction `Children` (default), `Parents`, or `Both`. |

### logs (1)

| Command | Hints | Description |
|---|---|---|
| `logs.tail` | readOnly, idempotent | Last `lines` (`1`–`5000`, default `200`) of the latest `hackpdm-*.log` file, optionally filtered by `contains` (secrets are redacted by `LogRedactor`). |

### nav (4)

| Command | Hints | Description |
|---|---|---|
| `nav.back` | requiresUi, changesUi | Navigates back to the previously shown page (the rail's Back button). |
| `nav.current` | readOnly, requiresUi | Current page in the main window, selected rail item, whether status/search drawers are open, `loggedIn`, and all open windows. |
| `nav.go` | requiresUi, changesUi | Navigates to a `NavigatePageMenu` page (`HackFileManager`, `DependencyGraph`, `ProfileManager`, `Configuration`, `Settings`) and waits up to `timeout_ms` (default `10000`, max `60000`). |
| `nav.pages` | readOnly, requiresUi | Lists available navigation rail pages, their view types, and whether they require login. |

### odoo (12)

| Command | Hints | Description |
|---|---|---|
| `odoo.call` | destructive, openWorld | Lowest-level escape hatch: POSTs a raw JSON-RPC call (`service`, `method`, `args`, `timeout_ms`) to `/jsonrpc`. |
| `odoo.create` | destructive, openWorld, requiresLogin | Creates one record (`values`) or multiple (`values_list`) in `model` with optional `context` and returns the new id(s). |
| `odoo.execute` | destructive, openWorld, requiresLogin | Calls any public method of an Odoo model (`execute_kw`) with `args`, `kwargs`, and optional `timeout_ms` (`1000`–`600000`). |
| `odoo.fields_get` | readOnly, idempotent, openWorld, requiresLogin | Returns field metadata (`string`, `type`, `relation`, `required`, `readonly`, `selection`, `help` by default) for `model`. |
| `odoo.models` | readOnly, idempotent | Lists the 17 Odoo model descriptions registered in `CoreAutomationCommands.KnownOdooModels`. |
| `odoo.read` | readOnly, idempotent, openWorld, requiresLogin | Reads `fields` for record `ids` of `model` (optional `context`). |
| `odoo.search` | readOnly, idempotent, openWorld, requiresLogin | Returns record ids of `model` matching `domain` (`limit` default `1000`, `offset`, `order`, `context`). |
| `odoo.search_count` | readOnly, idempotent, openWorld, requiresLogin | Returns the count of `model` records matching `domain` (optional `context`). |
| `odoo.search_read` | readOnly, idempotent, openWorld, requiresLogin | Searches and reads `model` records matching `domain` with `fields`, `limit` (default `80`, max `100000`), `offset`, `order`, and `context`. |
| `odoo.unlink` | destructive, openWorld, requiresLogin | Permanently deletes records `ids` of `model` (optional `context`). Prefer `pdm.delete` for vault files. |
| `odoo.version` | readOnly, idempotent, openWorld | Calls `common.version` on the configured Odoo server (works without signing in). |
| `odoo.write` | destructive, openWorld, requiresLogin | Updates `values` on records `ids` of `model` (optional `context`). |

### operations (3)

| Command | Hints | Description |
|---|---|---|
| `operations.cancel` | requiresUi | Cancels the running PDM operation (silent by default unless `silent: false`). |
| `operations.status` | readOnly, requiresUi | Progress of the current/last PDM operation from `StatusDialogViewModel`, recent `status.log` lines (`lines` default `30`, max `1000`), and `openDialogs`. |
| `operations.toggle_pause` | requiresUi | Pauses the running PDM operation, or resumes it if paused. |

### panels (2)

| Command | Hints | Description |
|---|---|---|
| `panels.search` | requiresUi, changesUi | Controls the Search Vault panel (`action`: `show`, `close`, `toggle`, `detach`, `dock`, `minimal`, `full`). |
| `panels.status` | requiresUi, changesUi | Controls the Status Log panel (`action`: `show`, `close`, `toggle`, `detach`, `dock`, `minimal`, `full`). |

### paths (1)

| Command | Hints | Description |
|---|---|---|
| `paths.convert` | readOnly, idempotent | Converts between `server_path` (`hp.directory` / entry path) and `local_path` in the vault, reporting `insideVault` and `serverDirectory`. |

### pdm (15)

| Command | Hints | Description |
|---|---|---|
| `pdm.checkout` | openWorld, requiresLogin | Checks out `entry_ids` or `directory_id` (`recursive` default `true`, `latest` default `true`, `include_dependencies` default `false`, `dialogs`). |
| `pdm.clear_resumable_download` | destructive, idempotent | Discards any saved interrupted-download state. |
| `pdm.commit` | destructive, openWorld, requiresLogin | Commits local files/folders (`paths` inside the vault) as new versions, scanning SolidWorks dependencies (`dialogs`). |
| `pdm.commit_preview` | readOnly, openWorld, requiresLogin | Lists the files `pdm.commit` would send for `paths` (including scanned dependencies) without committing. |
| `pdm.delete` | destructive, openWorld, requiresLogin | Logically deletes `entry_ids` or `directory_id` on the server (`recursive` default `true`, `dialogs`; restorable with `pdm.restore`). |
| `pdm.download_versions` | destructive, openWorld, requiresLogin | Downloads specific `version_ids` into the vault, overwriting local copies (`dialogs`). |
| `pdm.get_latest` | openWorld, requiresLogin | Downloads the latest committed version of `entry_ids` or `directory_id` (`recursive` default `true`, `dialogs`) and referenced dependencies while preserving `LocalModified` files. |
| `pdm.has_active_commit` | readOnly, idempotent | Returns `{ active: bool }` indicating whether a commit is currently running or paused. |
| `pdm.is_admin` | readOnly, idempotent, openWorld, requiresLogin | Returns `{ isAdmin: bool }` for the signed-in user. |
| `pdm.permanent_delete` | destructive, openWorld, requiresLogin | Permanently removes `entry_ids` and all their versions from the server (PDM administrators only; `dialogs`). |
| `pdm.plan_version_download` | readOnly, idempotent, openWorld, requiresLogin | Plans download of a `version_id`, reporting whether it is latest and all dependency version ids it would fetch. |
| `pdm.restore` | openWorld, requiresLogin | Restores logically deleted entries in `directory_id` (`recursive` default `false`, `dialogs`). |
| `pdm.resumable_download` | readOnly, idempotent | Returns the saved state of an interrupted Get Latest, or `null`. |
| `pdm.resume_download` | openWorld, requiresLogin | Resumes the interrupted Get Latest saved in `pdm.resumable_download` (`dialogs`). |
| `pdm.undo_checkout` | openWorld, requiresLogin | Releases this user's checkout of `entry_ids` or `directory_id` (`recursive` default `true`, `include_dependencies` default `false`, `revert_local_changes` default `false`, `dialogs`). Setting `revert_local_changes: true` requires destructive policy target `pdm.undo_checkout.revert_local_changes`. |

### search (2)

| Command | Hints | Description |
|---|---|---|
| `search.entries` | readOnly, idempotent, openWorld, requiresLogin | Searches vault entries by `file_name`, `comparer` (`ilike`, `=ilike`, `like`, `=like`, `=`, `not ilike`), scope flags (`checked_out_to_me`, `deleted`, `local_only`), `max_results` (`1`–`100000`, default `200`), and `properties` filters. |
| `search.properties` | readOnly, idempotent, openWorld, requiresLogin | Lists `hp.property` definitions (`id`, `name`, `IsTextOrDate`) usable in `search.entries`. |

### session (5: 2 Core + 3 UI)

| Command | Hints | Description |
|---|---|---|
| `session.apply_profile` | destructive, requiresUi | Applies a saved HackPDM profile JSON file (`path`, `<= 64 KiB`) inside `HACKPDM_AUTOMATION_PROFILE_DIR`. Call `session.login` afterwards. |
| `session.login` | openWorld, requiresUi | Signs in to Odoo with optional overrides (`address`, `port`, `https`, `database`, `user`, `password`, `vault_path`, `timeout_ms` default `120000`, `dialogs`); endpoint/database/vault overrides require `AllowDestructive` and persist only after login succeeds. |
| `session.logout` | destructive, requiresUi, changesUi | Signs out of the current Odoo session (accepts `dialogs`). |
| `session.lookups` | readOnly, idempotent, requiresLogin | Returns loaded lookup tables (`types`, `categories`, `properties`, `users`, `nodes`, `filters`, `settings` with sensitive keys filtered out; optional `tables` subset). |
| `session.status` | readOnly, idempotent | Current sign-in status, server connection info (no password), node, root directory, vault path, client version, version mismatch, lookup counts, and recent messages (`messages` default `20`, `0`–`200`). |

### settings (2)

| Command | Hints | Description |
|---|---|---|
| `settings.get` | readOnly, idempotent | Reads one `key` from `settings.json` via `ISettingsProvider` (security-sensitive keys are blocked). |
| `settings.set` | destructive, idempotent | Writes one `key`/`value` to `settings.json` (serialized under `IPdmOperationLock`; policy-checked as `settings.set.<key>` and security-sensitive keys are blocked). |

### telemetry (2)

| Command | Hints | Description |
|---|---|---|
| `telemetry.flush` | openWorld, requiresLogin | Attempts to flush pending rolled-up errors and outbox crash reports to Odoo immediately (`hp.error.group.ingest_batch`), returning updated counts and delivery health. |
| `telemetry.status` | readOnly, idempotent | Reports `generalLoggingEnabled`, `logLevel`, effective error/crash telemetry policy (`serverMode`, `localPreference`, `envDisabled`, `effectiveMode`), pending rollup/outbox counts, `totalAccepted`, `totalDropped`, `lastFlushUtc`, `lastError`, `rateLimited`, `diagnosticsUploadEnabled`, `maxBundleMb`, `retentionDays`, and human-readable `summary`. |

### ui (7)

| Command | Hints | Description |
|---|---|---|
| `ui.act` | requiresUi | Acts on a UI element by `id` or selector (`invoke`, `toggle`, `set_text`, `set_value`, `select`, `expand`, `collapse`, `focus`, `scroll_into_view`; `settle_ms` default `150`, max `10000`). Policy-checked on both selector and resolved element. |
| `ui.close_window` | requiresUi, changesUi | Closes a secondary window (`window_id`); refuses to close the main window. |
| `ui.element` | readOnly, requiresUi | Full description of one element by `id`, including data context type and ancestor chain. |
| `ui.find` | readOnly, requiresUi | Finds elements matching `name`, `type`, `text`, `automation_id`, `window_id`, `root_id`, `interactive_only`, `include_hidden` (`max` default `50`). |
| `ui.screenshot` | readOnly, requiresUi | Captures a window or `element_id` as a PNG, returning base64 data (`include_data` default `true`) and/or writing a `.png` inside `HACKPDM_AUTOMATION_SCREENSHOT_DIR` to `save_path` (validated by `AutomationPathGuard`; requires `AllowDestructive`; written atomically with mode `0600` on Unix). |
| `ui.snapshot` | readOnly, requiresUi | Describes the current visual tree (`mode`: `flat` or `tree`, `interactive_only`, `include_text`, `include_hidden`, `max_depth` default `64`, `max_nodes` default `1500`, max `20000`). |
| `ui.wait_for` | readOnly, requiresUi | Waits until an element matching the selector appears (or disappears when `gone: true`; `timeout_ms` default `10000`, max `300000`). |

### vm (6)

| Command | Hints | Description |
|---|---|---|
| `vm.call` | requiresUi | Calls an allowlisted public method on a live view model (`vm`, `method`, `args`, `dialogs`). |
| `vm.describe` | readOnly, requiresUi | Lists a live view model's commands, properties (redacting sensitive values; toggle `values` default `true`), and allowlisted public methods. |
| `vm.get` | readOnly, requiresUi | Reads one property of a live view model (collections paged with `offset`/`max_items`, default `100`, max `5000`). |
| `vm.invoke` | requiresUi | Executes a `[RelayCommand]` on a live view model (`vm`, `command`, `parameter`, `wait` default `true`, `dialogs`), returning result, dialogs, and log lines. |
| `vm.list` | readOnly, requiresUi | Lists live view models (plus always-present `StatusDialogViewModel` and `SearchOdooViewModel`) and their exposed commands. |
| `vm.set` | requiresUi, changesUi | Sets a writable property on a live view model (`vm`, `property`, `value`). |