# HackPDM automation surface (for MCP / agent integrations)

The desktop client exposes almost everything it can do as a catalog of **automation commands**. These include navigating the UI, reading and acting on view models, querying and writing Odoo, PDM workflows (get latest, checkout, commit, delete…), dialogs, screenshots and events. Each command has a JSON Schema input and MCP-style behavior hints.

The client hosts **no MCP server** itself. A separate MCP project connects to the client over a local JSON-RPC bridge, and turns each catalog entry into an MCP tool.

```
 MCP host (Claude, …) ──MCP──▶ your MCP server project ──JSON-RPC/ndjson over local pipe──▶ HackPDM client
                                                                                            └─ AutomationRegistry (87 commands)
```

Code layout:

| Where | What |
|---|---|
| `Src/HackPDM.Core/Automation/` | UI-independent pieces: registry, command/result/args types, schema builder, JSON walker, event hub, policy, options, bridge server, dialog scope, core (Odoo/PDM/vault) commands, off-UI-thread `PngEncoder`, plugin loader |
| `Src/HackPDM/Automation/` | UI pieces: `AutomationHost` (boot + async shutdown + event wiring), UI-thread marshalling, visual-tree inspector, view-model reflection, UI/nav/dialog/file-manager/session commands |
| `Src/HackPDM.Tests/Core/AutomationTests.cs`, `Src/HackPDM.Tests/Automation/` | Registry, policy, JSON, args, dialog-scope, real-pipe bridge hardening, core command cancellation/validation, and `PngEncoder` tests |

## Enabling the bridge

Nothing listens unless the bridge is enabled. The in-process registry always exists, but no socket is opened.

| Environment variable | Setting key (`settings.json`) | Effect |
|---|---|---|
| `HACKPDM_AUTOMATION=1` | `AutomationBridgeEnabled` | Start the bridge (`1`, `true`, or `yes`, case-insensitive; env overrides `settings.json`) |
| `HACKPDM_AUTOMATION_PIPE` | | Pipe name (default `hackpdm-automation-<pid>`) |
| `HACKPDM_AUTOMATION_TOKEN` | | Fixed auth token, at least 16 characters (shorter values are ignored and a random 32-byte lowercase hex token is generated) |
| `HACKPDM_AUTOMATION_READONLY=1` | `AutomationReadOnly` | Only `readOnly` commands are allowed (`1`, `true`, or `yes`, case-insensitive) |
| `HACKPDM_AUTOMATION_NO_DESTRUCTIVE=1` | `AutomationNoDestructive` | `destructive` commands are refused (`1`, `true`, or `yes`, case-insensitive) |
| `HACKPDM_AUTOMATION_DENY` | | Comma- or semicolon-separated list of command names or `category.*` patterns to refuse (case-insensitive) |
| `HACKPDM_AUTOMATION_PLUGINS` | | In-process plugin assemblies or folders separated by the OS path separator (see [In-process plugins](#in-process-plugins)) |

## Discovery

When the bridge starts, it writes `<data dir>/automation/bridge-<pid>.json`, where `<data dir>` is `HACKPDM_DATA_DIR`, `%LOCALAPPDATA%\HackPDM` on Windows, `${XDG_DATA_HOME:-~/.local/share}/HackPDM` on Linux, or `~/Library/Application Support/HackPDM` on macOS (falling back to `~/.local/share/HackPDM` when unset). In the desktop client, bridge startup is deferred until `HomePage` finishes loading (`DispatcherQueuePriority.Low`), so callers should wait for `bridge-<pid>.json` after launching the process. The file is written atomically with mode `0600`. On shutdown, the file is deleted immediately and active connections are given up to 2 seconds to finish; stale files from dead processes are cleaned up at the next start.

```json
{
  "protocol": "hackpdm-automation",
  "protocolVersion": "1.0",
  "clientVersion": "…",
  "pid": 12345,
  "pipeName": "hackpdm-automation-12345",
  "unixSocketPath": "/tmp/CoreFxPipe_hackpdm-automation-12345",
  "windowsPipePath": "\\\\.\\pipe\\hackpdm-automation-12345",
  "token": "…",
  "framing": "ndjson",
  "startedAt": "…",
  "policy": { "readOnly": false, "allowDestructive": true, "denied": [] }
}
```

How to connect:
- **Linux/macOS:** connect a Unix domain socket to `unixSocketPath` (under `Path.GetTempPath()`, e.g. `/tmp` on Linux or `$TMPDIR` on macOS).
- **Windows:** open the named pipe `windowsPipePath`.

The pipe is created with `CurrentUserOnly`, so only the same OS user can connect. If several clients run at once, pick by `pid`, or take the newest file.

## Wire protocol

JSON-RPC 2.0. Each message is one UTF-8 JSON object per `\n`-terminated line (max `32 MiB` / `33,554,432` chars per line). Requests on a connection run concurrently, responses may arrive out of order (match them by `id`), and writes are serialized. A client accepts at most `8` concurrent connections.

| Method | Params | Result |
|---|---|---|
| `initialize` | `{ token, clientName? }` | `{ protocolVersion, product, clientVersion, pid, commandCount }`. **Must be first.** |
| `ping` | | `{ pong: true, time }` (ISO-8601 timestamp) |
| `commands.list` | `{ category?, search? }` | `{ commands: [CommandInfo] }` |
| `commands.invoke` | `{ name, arguments?, timeoutMs? }` | `AutomationResult` (below). Concurrent calls on one connection must use distinct `id` values; `timeoutMs` must be `> 0`. |
| `events.subscribe` | `{ kindPrefix? }` | `{ subscribed: true, lastSequence }`. After this, the server pushes `{"jsonrpc":"2.0","method":"event","params":Event}` notifications (per-connection bounded queue of `2000` events, drops oldest when slow). |
| `events.unsubscribe` | | `{ subscribed: false }` |
| `$/cancelRequest` | `{ id }` | `{ cancelled: bool }`. Cancels an in-flight `commands.invoke` (its result becomes `cancelled`). |

Protocol-level errors use JSON-RPC `error`:

| Code | Meaning |
|---|---|
| -32700 | JSON parse error |
| -32002 | Not initialized |
| -32001 | Bad token (the connection is then closed) |
| -32600 | Invalid request (non-object payload, message > 32 MiB, already initialized, or duplicate in-flight `id`) |
| -32601 | Unknown method |
| -32602 | Bad params |
| -32603 | Internal error |

Command failures are **not** JSON-RPC errors. They come back as a normal result with `ok: false`.

### CommandInfo

This maps 1:1 to an MCP `Tool`:

```json
{
  "name": "odoo.search_read",
  "title": "Odoo search_read",
  "description": "…",
  "category": "odoo",
  "inputSchema": { "type": "object", "properties": { … }, "required": [ … ], "additionalProperties": false },
  "annotations": {
    "readOnlyHint": true, "destructiveHint": false, "idempotentHint": true, "openWorldHint": true,
    "requiresLogin": true, "requiresUi": false, "changesUi": false
  }
}
```

- `readOnlyHint`, `destructiveHint`, `idempotentHint` and `openWorldHint` are MCP `ToolAnnotations` and can be passed through as-is.
- `requiresLogin`, `requiresUi` and `changesUi` are HackPDM extras. You can use them to group or describe tools. The client also enforces them: a command that needs a login or a UI fails with `not_logged_in` or `ui_unavailable`.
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
| `session.changed` | `session.login` (when logged in) or `session.logout` completed (`{ loggedIn }`) |
| `vault.changed` | Batched local file-system changes in the vault |
| `plugin.loaded` | An `IAutomationPlugin` initialized (`{ Name, path }`) |
| `automation.invoked` | Any non-read-only command finished (`{ command, caller, ok, error }`) |
| `bridge.started` / `bridge.connected` | Bridge lifecycle |

You can consume events in three ways:
- Push: `events.subscribe` (MCP notifications or logging messages are a natural fit).
- Pull: the `events.poll` command, with `after` = the last seen `seq`.
- Block: the `events.wait` command, e.g. wait for `dialog.opened` or `operation.completed`.

`AutomationEventHub` keeps a bounded backlog of `2000` events, so a reconnecting client can catch up with `events.poll`.

## Modal dialogs

Many client operations finish with a modal box such as "Completed!" or "Overwrite local changes?". Left alone, those boxes would block an automated call.

- Commands that run operations (`pdm.get_latest`, `pdm.checkout`, `pdm.undo_checkout`, `pdm.commit`, `pdm.delete`, `pdm.restore`, `pdm.permanent_delete`, `pdm.download_versions`, `pdm.resume_download`, `file_manager.action`, `vm.invoke`, `vm.call`, `session.login`) take a `dialogs` argument (`auto_ok` by default):

  | Value | Behavior |
  |---|---|
  | `auto_ok` (default) | Informational boxes get OK; real questions are still shown |
  | `auto_accept` | Answer Yes/OK to everything |
  | `auto_decline` | Answer No/Cancel to everything |
  | `show` | Leave every box to `dialogs.list` / `dialogs.respond` |

- Auto-answered boxes are returned in the result (`dialogs: [{Caption, Message, buttons, autoAnswer}]`), so the agent still sees what was said.
- Core `pdm.*` operations return `{ completedWithoutErrors, hadErrors, cancelled, error, subject, dialogs, log }` (wrapped as `{ deleted, outcome }` for `pdm.permanent_delete`, `{ downloaded, outcome }` for `pdm.download_versions`, `{ resumed, outcome }` for `pdm.resume_download`, and `{ committed: false, reason }` when `pdm.commit` finds nothing to commit). UI-scoped actions (`vm.invoke`, `vm.call`, `file_manager.action`) return `{ result, dialogs, openDialogs, log }`.
- The scope is per call (`AsyncLocal`). A human's own clicks in the UI are never auto-answered.
- With `show`, the box opens, `dialog.opened` fires, and `dialogs.list` shows it with the results each button gives. `dialogs.respond {id, result}` answers it, and the paused operation continues.

## Security model

- **Off by default.** The bridge opens only when you opt in (env/setting).
- **Local only.** The pipe is current-user-only and the discovery file is `0600`, so there is no network listener.
- **Token handshake.** A random per-run token is required before any other method.
- **Policy.** It is enforced in the client, not in the MCP server: read-only mode, no-destructive mode, and a deny list. Refused calls return `disabled` with the reason.
- **Your own credentials.** Commands run as the signed-in user, with that user's Odoo rights. `odoo.*` uses the session's credentials and never returns the password. `config.get` omits it too.
- **Audit trail.** Every invocation is logged to the client log (`Automation` category) with the caller name. Non-read-only calls also emit `automation.invoked`.
- Recommendation for the MCP server: surface `destructiveHint` tools behind user confirmation in the host, and offer a read-only launch mode that sets `HACKPDM_AUTOMATION_READONLY=1`.

## Typical agent flows

- **Sign in:**
  1. `session.status` → if not signed in → `session.apply_profile {path}` (optional) → `session.login {password?}`.
  2. `session.lookups` for types, categories and properties.
- **Query Odoo:** `odoo.models`, `odoo.fields_get {model}`, then `odoo.search_read {model, domain, fields, limit, order}`. Any other method is available through `odoo.execute` / `odoo.call`.
- **Browse the vault:** `dirs.tree {path?, depth}` → `entries.list {directory_id | path}` → `entries.history` / `entries.parents` / `entries.children` / `entries.properties`, or `graph.load`.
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

Return any object; `AutomationJson` serializes it safely (cycles, UI types and huge collections are handled). Throw `AutomationException(code, message)` for expected failures. Long work can call `ctx.Emit(kind, payload)` to publish progress events.

View-model commands (`[RelayCommand]`) and public properties/methods on page view models are picked up automatically by `vm.*`, so new UI features are reachable without registering anything.

### In-process plugins

Set `HACKPDM_AUTOMATION_PLUGINS` to DLLs or folders, separated by the OS path separator. Each `IAutomationPlugin` in those assemblies gets `Initialize(AutomationPluginContext { Registry, Options, Shutdown })`. Plugins can add commands, or host a different transport in-process (for example, an MCP server running inside the client instead of over the bridge).

## Command catalog

All **87 commands** across **21 categories** (`automation`, `config`, `dialogs`, `dirs`, `entries`, `events`, `file_manager`, `files`, `graph`, `logs`, `nav`, `odoo`, `operations`, `panels`, `paths`, `pdm`, `search`, `session`, `settings`, `ui`, `vm`) in the desktop client (`settings.get`/`settings.set` are registered when an `ISettingsProvider` is supplied, which the desktop client always provides). Call `automation.list` (optionally with `schemas: false` to omit `inputSchema`) or wire `commands.list` for the live catalog with full input schemas.

### automation

| Command | Hints | Description |
|---|---|---|
| `automation.describe` | readOnly, idempotent | Summary of this client and its automation surface: version, process, policy, UI availability, login state, categories with counts. |
| `automation.list` | readOnly, idempotent | Lists every automation command with its JSON input schema and behavior hints. Use it to discover what the client can do. Filter by category (odoo, pdm, entries, search, graph, session, settings, logs, ui, nav, dialogs, vm, events, automation) or a free-text search. |

### config

| Command | Hints | Description |
|---|---|---|
| `config.get` | readOnly, idempotent | Current client configuration: vault path, Odoo connection (no password), and HackPDM defaults. |

### dialogs

| Command | Hints | Description |
|---|---|---|
| `dialogs.list` | readOnly, requiresUi | Message boxes currently waiting for an answer: id, caption, message, the buttons offered and the results they give. An operation that raised one is paused until it is answered with dialogs.respond. |
| `dialogs.respond` | requiresUi | Answers an open message box as if its button were clicked. 'result' is the button: OK, Cancel, Yes, No, Retry, Abort, Ignore, TryAgain, Continue. Without 'id' the most recently opened dialog is answered. |

### dirs

| Command | Hints | Description |
|---|---|---|
| `dirs.find` | readOnly, idempotent, openWorld, requiresLogin | Searches hp.directory by (partial) name or full path and returns ids and full paths. |
| `dirs.tree` | readOnly, idempotent, openWorld, requiresLogin | The merged server + local folder tree of the vault: each node has name, directoryId (0 = local-only folder), existsLocally, path and children. Use 'path' (segments below the root joined with '/') to start lower and 'max_depth' to limit size. |

### entries

| Command | Hints | Description |
|---|---|---|
| `entries.children` | readOnly, idempotent, openWorld, requiresLogin | Versions the entry's latest version references (its parts/sub-assemblies). |
| `entries.directory_entry_ids` | readOnly, idempotent, openWorld, requiresLogin | All hp.entry ids in a directory, optionally including subfolders and deleted entries. |
| `entries.history` | readOnly, idempotent, openWorld, requiresLogin | All committed versions of an entry: version id, author, modified date, size. |
| `entries.list` | readOnly, idempotent, openWorld, requiresLogin | Lists the files of one vault folder merged with the local working folder: id, name, status (e.g. Ok, Lo=local only, Ro=remote only, Lm=locally modified, Nv=newer version on server, Co checked out …), checkout user, size, type, category, local/remote dates, latest version id and local full path. Give directory_id, or 'path' relative to the vault root. |
| `entries.parents` | readOnly, idempotent, openWorld, requiresLogin | Versions that reference (use) the entry's latest version — the assemblies/drawings it is used in. |
| `entries.preview` | readOnly, idempotent, openWorld | The preview image stored for a version (or extracted from a local file), base64-encoded, or null when there is none. |
| `entries.properties` | readOnly, idempotent, openWorld, requiresLogin | Custom property values of the entry's versions (configuration, property name, value). |
| `entries.upload_preview` | destructive, openWorld, requiresLogin | Replaces the preview image of a version with the given PNG/JPEG/BMP/GIF/WebP (base64 or a local file path). |
| `entries.versions` | readOnly, idempotent, openWorld, requiresLogin | Detailed fields of the entry's versions. |

### events

| Command | Hints | Description |
|---|---|---|
| `events.poll` | readOnly | Returns client events (status log lines, navigation, dialogs opening/closing, operations starting/finishing, session changes) with a sequence number greater than 'after'. Pass the largest 'seq' you have seen to get only new ones. |
| `events.wait` | readOnly | Blocks until an event whose kind starts with 'kind_prefix' (and whose payload text contains 'contains', if given) arrives after sequence 'after', or the timeout passes. Returns the event or null. Useful to wait for 'operation.completed', 'dialog.opened' or 'ui.navigated'. |

### file_manager

| Command | Hints | Description |
|---|---|---|
| `file_manager.action` | openWorld, requiresLogin, requiresUi | Runs one of the file manager's commands (toolbar, folder and file context menus) on the current folder/selection, through the same code path as the UI. Actions ending in 'Selected' act on the selected rows (see file_manager.select_entries); 'Directory' ones on the selected folder; 'History' ones on the selected history row. Returns the outcome with status log lines and dialogs. |
| `file_manager.open_folder` | requiresLogin, requiresUi, changesUi | Navigates to the file manager and selects a folder (and optionally a file in it), like Locate in File Manager. Give 'path' relative to the vault root ('/'-separated, without the root folder name), or 'directory_id'. Waits until the list has loaded. |
| `file_manager.refresh` | openWorld, requiresUi, changesUi | Reloads the folder tree and the current folder's list from the server (the Refresh button). |
| `file_manager.select_entries` | requiresUi, changesUi | Selects rows of the current folder's entry list by entry id and/or file name (replacing the selection), as if clicked, so file_manager.action and the selection-based commands act on them. Pass empty lists to clear the selection. |
| `file_manager.state` | readOnly, requiresUi | What the file manager shows: selected folder, loading flags, counts, the selected entries, the open detail tab, grouping/sort, and the first rows of the entry list. |

### files

| Command | Hints | Description |
|---|---|---|
| `files.list_local` | readOnly, idempotent | Files and subfolders physically present in a local folder (no server call). |
| `files.open` | openWorld | Opens a local file with the desktop's default application (e.g. SolidWorks for .sldprt), or the latest remote version of an entry. |
| `files.open_folder` | openWorld | Opens a local folder in the desktop's file manager. |

### graph

| Command | Hints | Description |
|---|---|---|
| `graph.load` | readOnly, idempotent, openWorld, requiresLogin | Loads the dependency graph around the given entries: direction Children (what they use), Parents (where they are used) or Both. Returns nodes and links as the Dependency Graph page draws them. |

### logs

| Command | Hints | Description |
|---|---|---|
| `logs.tail` | readOnly, idempotent | The last lines of today's client log file (diagnostics, RPC errors, warnings). Secrets are redacted by the logger. |

### nav

| Command | Hints | Description |
|---|---|---|
| `nav.back` | requiresUi, changesUi | Goes back to the previously shown page (the rail's back button). |
| `nav.current` | readOnly, requiresUi | The page shown in the main window, the rail item selected, whether the status/search drawers are open, and all open windows. |
| `nav.go` | requiresUi, changesUi | Shows a page of the main window (like clicking its rail item) and waits until it is displayed. Pages needing login show the 'not signed in' page instead when signed out. |
| `nav.pages` | readOnly, requiresUi | The pages of the navigation rail: HackFileManager (vault browser), DependencyGraph, ProfileManager (login/profiles), Configuration (Odoo + client settings), Settings (app settings/theme). File manager and graph require login. |

### odoo

| Command | Hints | Description |
|---|---|---|
| `odoo.call` | destructive, openWorld | Lowest-level escape hatch: POSTs a JSON-RPC call (service/method/args) to the Odoo server's /jsonrpc endpoint. For 'object' service calls the db/uid/password prefix is NOT added for you; use odoo.execute for model methods. |
| `odoo.create` | destructive, openWorld, requiresLogin | Odoo create: creates one record from 'values' (or several from 'values_list') in 'model' and returns the new id(s). Prefer the pdm.* commands for vault files; writing hp.* records directly bypasses the client's safeguards. |
| `odoo.execute` | destructive, openWorld, requiresLogin | Calls any public method of an Odoo model (execute_kw) with positional 'args' and keyword 'kwargs', e.g. model=hp.directory method=get_entries. This can change or delete data depending on the method. |
| `odoo.fields_get` | readOnly, idempotent, openWorld, requiresLogin | Odoo fields_get: field names, types, labels, relations and selection values of 'model'. Use it before building domains or writes. |
| `odoo.models` | readOnly, idempotent | The Odoo models HackPDM uses, with their technical names. Any other installed model can also be queried with the odoo.* commands. |
| `odoo.read` | readOnly, idempotent, openWorld, requiresLogin | Odoo read: the given 'fields' of the records 'ids' of 'model'. |
| `odoo.search` | readOnly, idempotent, openWorld, requiresLogin | Odoo search: ids of 'model' records matching 'domain'. |
| `odoo.search_count` | readOnly, idempotent, openWorld, requiresLogin | Odoo search_count: how many 'model' records match 'domain'. |
| `odoo.search_read` | readOnly, idempotent, openWorld, requiresLogin | Odoo search_read: records of 'model' matching 'domain' with the listed 'fields'. Domains use Odoo syntax, e.g. [["name","ilike","bracket"],["deleted","=",false]]. Always pass 'fields' and a 'limit' to keep results small. Many2one fields come back as [id, display_name]. |
| `odoo.unlink` | destructive, openWorld, requiresLogin | Odoo unlink: permanently deletes the records 'ids' of 'model'. Irreversible. For vault files use pdm.delete (logical, restorable) instead. |
| `odoo.version` | readOnly, idempotent, openWorld | Calls common.version on the configured Odoo server (works without signing in) and returns its version info. |
| `odoo.write` | destructive, openWorld, requiresLogin | Odoo write: sets 'values' on the records 'ids' of 'model'. Returns true on success. |

### operations

| Command | Hints | Description |
|---|---|---|
| `operations.cancel` | requiresUi | Cancels the PDM operation in progress (download, commit, checkout …), like the status panel's Cancel button. |
| `operations.status` | readOnly, requiresUi | Progress of the current/last PDM operation as the status panel shows it (counts, bytes, rates, pause state) and the latest log lines. |
| `operations.toggle_pause` | requiresUi | Pauses the running PDM operation, or resumes it if paused. |

### panels

| Command | Hints | Description |
|---|---|---|
| `panels.search` | requiresUi, changesUi | Shows, hides or rearranges the Search Vault panel: show, close, toggle, detach (own window), dock (drawer in the main window), minimal (compact) or full. |
| `panels.status` | requiresUi, changesUi | Shows, hides or rearranges the Status Log panel: show, close, toggle, detach (own window), dock (drawer in the main window), minimal (compact) or full. |

### paths

| Command | Hints | Description |
|---|---|---|
| `paths.convert` | readOnly, idempotent | Converts between a server path (hp.directory complete_name / entry path, backslash-separated, starting with the root folder name) and the absolute local path in the vault. Give exactly one of server_path or local_path. |

### pdm

| Command | Hints | Description |
|---|---|---|
| `pdm.checkout` | openWorld, requiresLogin | Checks out the given entries to this user and workstation (locks them for editing). Accepts `entry_ids` or `directory_id` (plus `recursive`, default `true`), optional `latest` (default `true` downloads latest first), `include_dependencies` (default `false`), and `dialogs`. |
| `pdm.clear_resumable_download` | idempotent | Discards the saved interrupted-download state. |
| `pdm.commit` | openWorld, requiresLogin | Commits local files to the server as new versions. 'paths' are absolute local paths inside the vault; a folder commits every changed file in it. SolidWorks dependencies are scanned and included. Use pdm.commit_preview first to see what would be committed. |
| `pdm.commit_preview` | readOnly, openWorld, requiresLogin | Lists the files pdm.commit would send for 'paths' (including scanned dependencies) without committing anything. |
| `pdm.delete` | destructive, openWorld, requiresLogin | Marks the given entries deleted on the server (restorable with pdm.restore). Local copies are left alone. |
| `pdm.download_versions` | destructive, openWorld, requiresLogin | Downloads the given hp.version ids into the vault (overwriting the local copies). Returns the versions actually downloaded. |
| `pdm.get_latest` | openWorld, requiresLogin | Downloads the latest committed version of the given entries (and the files they depend on) into the vault. Local files with uncommitted changes are kept. Returns the operation outcome, the status log lines and any dialogs. |
| `pdm.has_active_commit` | readOnly, idempotent | Whether a commit is running or paused right now. |
| `pdm.is_admin` | readOnly, idempotent, openWorld, requiresLogin | Whether the signed-in user is a HackPDM administrator (allowed to delete permanently, manage file types, …). |
| `pdm.permanent_delete` | destructive, openWorld, requiresLogin | Permanently removes the given entries and all their versions from the server. Irreversible; PDM administrators only (see pdm.is_admin). |
| `pdm.plan_version_download` | readOnly, idempotent, openWorld, requiresLogin | For a version id: the version record, whether it is the latest, and every version id (with dependencies) a download would fetch. |
| `pdm.restore` | openWorld, requiresLogin | Restores logically deleted entries in a directory (optionally including subfolders). |
| `pdm.resumable_download` | readOnly, idempotent | The saved state of an interrupted Get Latest that can be resumed, or null. |
| `pdm.resume_download` | openWorld, requiresLogin | Resumes the interrupted Get Latest saved in pdm.resumable_download. |
| `pdm.undo_checkout` | openWorld, requiresLogin | Releases this user's checkout of the given entries without committing. Accepts `entry_ids` or `directory_id` (`recursive` default `true`), `include_dependencies` (default `false`), `revert_local_changes` (default `false`), and `dialogs`. |

### search

| Command | Hints | Description |
|---|---|---|
| `search.entries` | readOnly, idempotent, openWorld, requiresLogin | Searches vault entries by file name and/or property values, like the Search Vault panel. 'comparer' is an Odoo operator for the name (ilike = contains, =ilike = exact case-insensitive with % wildcards, = exact). Results give entry id, name and server directory. |
| `search.properties` | readOnly, idempotent, requiresLogin | The properties that search.entries can filter on: id, name and whether the value is text/date. |

### session

| Command | Hints | Description |
|---|---|---|
| `session.apply_profile` | requiresUi | Applies a saved HackPDM profile JSON file (server, database, user, vault path, optionally password) like Profile Manager's Load. Call session.login afterwards. |
| `session.login` | openWorld, requiresUi | Signs in like the Profile Manager's 'Odoo Login' button (server check, metadata sync, client compatibility check). Connection fields that are passed replace the current ones for this run; omitted ones keep the saved profile values. Returns whether it succeeded and the login status messages. |
| `session.logout` | requiresUi, changesUi | Signs out of the Odoo session (Profile Manager's Sign out). |
| `session.lookups` | readOnly, idempotent, requiresLogin | The lookup tables loaded at sign-in: file types (hp.type), categories (hp.category), properties (hp.property), users, nodes (workstations), entry name filters and server settings. Use them to interpret ids in other results. |
| `session.status` | readOnly, idempotent | Whether the client is signed in to Odoo, as whom, against which server/database, the workstation node, the vault (local working folder) root, any client/server version mismatch, and the most recent profile/connection status messages. Never returns the password. |

### settings

| Command | Hints | Description |
|---|---|---|
| `settings.get` | readOnly, idempotent | Reads one key from the app settings store (settings.json). |
| `settings.set` | idempotent | Writes one key to the app settings store. Some settings only take effect after a restart or re-login. |

### ui

| Command | Hints | Description |
|---|---|---|
| `ui.act` | requiresUi | Performs a user action on an element given by 'id' (from ui.snapshot/ui.find) or by selector (first match): invoke (click a button/menu/list item), toggle (check box/switch; value true/false or omit to flip), set_text (text/password/search boxes), set_value (number box/slider), select (combo box/list: value = index, item text, or array for multi-select; tree view: node text), expand/collapse (expanders, combo drop-downs, tree items), focus, scroll_into_view. If the action opens a dialog, the call returns at once; see dialogs.list. Prefer vm.invoke when a view-model command exists for the same action. |
| `ui.close_window` | requiresUi, changesUi | Closes a secondary window (detached panel, preview window, message box). The main window cannot be closed this way. |
| `ui.element` | readOnly, requiresUi | Full description of one element (by id from ui.snapshot/ui.find), its data context type and its parent chain. |
| `ui.find` | readOnly, requiresUi | Finds elements by x:Name, type, label/text or automation id (all optional, combined with AND). Returns their ids, labels, values and actions. |
| `ui.screenshot` | readOnly, requiresUi | Captures a window (default: the main window) or one element as a PNG. Returns base64 PNG data (when include_data is true) and/or saves it to 'save_path'. |
| `ui.snapshot` | readOnly, requiresUi | Describes what is on screen. Default: a flat list per window of interactive elements (buttons, text boxes, combo boxes, lists, toggles, tree items) plus visible text, each with an 'id' to pass to ui.act, its type, x:Name, label, value, available actions, enabled state, bounds and a landmark 'path'. Use mode='tree' for the nested structure, interactive_only=false for every element, root_id/window_id to narrow it down. Ids stay valid while the element lives. |
| `ui.wait_for` | readOnly, requiresUi | Waits until an element matching the selector appears (or disappears with gone=true), e.g. a page finishing loading or a dialog opening. |

### vm

| Command | Hints | Description |
|---|---|---|
| `vm.call` | requiresUi | Calls a public method of a live view model (see vm.describe 'methods'), e.g. HackFileManagerViewModel.SortEntriesAsync(fieldName, descending). 'args' is an array (positional) or an object (by parameter name). Row-typed arguments can be ids or names. |
| `vm.describe` | readOnly, requiresUi | A view model's commands (with canExecute/isRunning and parameter type), properties (type, writable, current value or item count) and public methods. |
| `vm.get` | readOnly, requiresUi | Reads one property of a live view model. Collections (Entries, OHistories, OStatus …) are paged with offset/max_items. |
| `vm.invoke` | requiresUi | Executes a command of a live view model — the same code path as the button or menu item — e.g. HackFileManagerViewModel.GetLatestSelectedCommand, ProfileManagerViewModel.LoginCommand, SearchOdooViewModel.SearchCommand. Waits for async commands unless wait=false. Returns the command outcome plus any status log lines and dialogs it produced. |
| `vm.list` | readOnly, requiresUi | The view models behind the pages and panels that are open (plus the always-present StatusDialogViewModel and SearchOdooViewModel), with the commands each exposes. Commands are the same actions as the buttons and context menus. Open a page with nav.go to make its view model live. |
| `vm.set` | requiresUi, changesUi | Sets a writable property of a live view model (e.g. a search text, a filter flag, ShowInactive, IsGroupingEnabled, SelectedEntries). Row-typed values can be given as an id, a name or {id}/{name}; they are looked up in the view model's lists. |