# HackPDM API & Data Model Reference

Current reference for `HackPDM.Core` (`.NET 10`), client service/rule contracts (`Src/HackPDM/`), and the client's expected Odoo 16.0 `hackpdm` (`16.0.1.2.0`) RPC contract hosted in [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo).

---

## 1. Odoo RPC & Model Layer (`HackPDM.Core.Odoo`)

### Transport & Session
- `OdooEndpoint` ([`Src/HackPDM.Core/Odoo/OdooEndpoint.cs`](Src/HackPDM.Core/Odoo/OdooEndpoint.cs)) — normalizes target URL, database, username, and timeout settings; blocks plain HTTP to non-loopback hosts unless explicitly opted out (`InsecureReason`).
- `OdooTransport` & `OdooRpc` ([`Src/HackPDM.Core/Odoo/OdooTransport.cs`](Src/HackPDM.Core/Odoo/OdooTransport.cs), [`OdooRpc.cs`](Src/HackPDM.Core/Odoo/OdooRpc.cs)) — JSON-RPC 2.0 client for Odoo `/jsonrpc` (`common.login`/`version`, `object.execute`) featuring pooled request serialization (`PooledBufferWriter` / `PooledJsonContent`), **zero-`Clone()` response parsing** (`SendJsonAsync<TResult>` / `CallAndParseAsync` / `ExecuteAndParseAsync` parse directly from the live `JsonDocument`), streaming base64 encoding for `ReadOnlyMemory<byte>` values, cancellation/timeouts (`CommonTimeout`, `ObjectTimeout`, `LongTimeout`, `BulkTimeout`), transient transport retries on `16` `IdempotentObjectMethods` plus `common.version`, and `Result<T>` error mapping.
- `OdooDefaults` ([`Src/HackPDM.Core/Odoo/OdooDefaults.cs`](Src/HackPDM.Core/Odoo/OdooDefaults.cs)) — holds `OdooConnectionSettings` and immutable session-scoped `OdooLookupCache` (`HpTypes`, `HpCategories`, `HpProperties`, `HpEntryNameFilters`, `HpSettings`, `MyNode`, `HpDirectoryRoot`, `RestrictTypes`, `RestrictProperties`, `EnforceSandboxIsolation`, `ProtocolVersion`, `ClientReleasesJson`, `SwApi`, `MaxBatchSize`, `MaxConcurrency`, `ExtToType`, `ExtToCat`, `NameToCategory`, `IdToProp`, `IdToUser`).
- `OdooDomain` & `OdooValues` ([`Src/HackPDM.Core/Odoo/OdooDomain.cs`](Src/HackPDM.Core/Odoo/OdooDomain.cs), [`OdooValues.cs`](Src/HackPDM.Core/Odoo/OdooValues.cs)) — fluent domain builder and RPC value conversion helpers for Odoo `search` / `search_read` predicates.

### Typed Models (`HackPDM.Core.Odoo.Models`)
All domain records inherit `HpRecord<TSelf>` ([`HpRecord.cs`](Src/HackPDM.Core/Odoo/Models/HpRecord.cs)), implement `IOdooModel<TSelf>`, and map fields through zero-reflection `OdooFieldMap<T>`, `FieldSelection`, and `Repository<T>`:
- `HpModel` — base record reference holding `int? id`.
- `Many2One` — `[id, display_name]` relation wrapper with implicit conversions to `int?` and `string?`.
- `One2Many` / `Many2Many` (inheriting `MultiRecord`) — x2many id-array wrappers (`IdValues`).
- Core domain models:
  - `HpDirectory` (`hp.directory`) — `name`, `parent_path`, `parent_id`, `default_cat`, `deleted`, `sandboxed`; RPC helpers `LastAvailableDirectory`, `CreateNew`, `GetSubdirectoriesAsync`, `GetDirectSubdirectoriesAsync` (returns `DirectSubdirectoryDto(Id, Name, HasChildren)`), `GetEntriesAsync`, `GetDirectoryEntryIDsAsync`, `LogicalDeleteAsync`, `PermanentDeleteAsync`, and `RestoreAsync` (`DirectoryDeleteResult`).
  - `HpEntry` (`hp.entry`) — `name`, `windows_complete_name`, `checkout_date`, `deleted`, `is_checked_out`, `latest_version_id`, `dir_id`, `type_id`, `checkout_user`, `checkout_node`, `cat_id`.
  - `HpVersion` (`hp.version`) — `name`, `file_ext`, `checksum`, `windows_complete_name`, `entry_id`, `node_id`, `dir_id`, `checkout_user`, `attachment_id`, `parent_ids`, `child_ids`, `file_modify_stamp`, `file_size`, `preview_image`, `file_contents`.
  - `HpVersionProperty` (`hp.version.property`) — per-version metadata values linked to `hp.property`.
  - `HpPDMCommit` (`hp.pdm.commit`) — atomic commit transaction header (`name`, `node_by`, `committed_at`, `commit_finished_at`, `committed`, `errored`, `message_exception`, `commit_summary`, `staged_ids`), `ServerCommit` (`start_commit` with idempotent outcome polling on transient failures), and `ServerClear` (`clear_commit`).
  - Lookup & support models ([`HpLookupModels.cs`](Src/HackPDM.Core/Odoo/Models/HpLookupModels.cs)): `HpCategory` (`hp.category`), `HpEntryNameFilter` (`hp.entry.name.filter`), `HpNode` (`hp.node`), `HpProperty` (`hp.property`), `HpSetting` (`hp.settings`), `HpType` (`hp.type`), `HpUser` (`res.users`), `HpRecordStaged` (`hp.record.staged`), `HpVersionRelationship` (`hp.version.relationship`), `IrAttachment` (`ir.attachment`), plus lightweight DTOs `RemoteEntryDto`, `SubdirectoryDto`, `DirectSubdirectoryDto`, and `DirectoryDeleteResult`.

---

## 2. PDM Domain & Operations (`HackPDM.Core.Pdm`, `HackPDM.Core.Ops`)

### PDM Primitives (`HackPDM.Core.Pdm`)
- `PwaPaths` — converts between local vault paths (`PwaPaths.Vault`), server names (`root\dir\file`), and server directory paths (`root / dir / sub`), using platform-aware `PwaPaths.PathComparer` / `PathComparison` and segment-level symlink/`ReparsePoint` containment guards (`IsInside`, `ResolveVaultPath`).
- `DirectoryNode` & `DirectoryRef` — merged local + remote directory tree node (`Name`, `DirectoryId`, `ExistsLocally`, `ChildrenLoaded`, `HasChildrenHint`, `HasSubfolders`, `Children`, `FindBySegments`, `EnsureLocalPath`, `MarkLocalDeleted`, `MergeChildrenLayer`, `Filter`, `CountRecursive`) and immutable UI-free folder selection record.
- `HackFile` & `Checksums` — local file wrapper (path, relative name, extension, SHA-1 checksum, size, timestamps) and SHA-1/SHA-256 helpers.
- `EntryStatusResolver` — computes `FileStatus` (`Ok`, `Lo`, `Ro`, `Lm`, `Cm`, `Nv`, `Co`, `Dt`, `Ds`, `If`, `Ft`, `NoVersions`, `Unknown`).
- `ContentTransfer` — chunked upload (`hp.upload`, renting `ArrayPool<byte>` buffers and streaming `ReadOnlyMemory<byte>` slices) and chunked download (`hp.version.read_contents`) for files larger than `InlineLimitBytes` (`4 MiB`).
- `TransferThrottle` & `TransferRateTracker` — EWMA + RAM-aware adaptive batch/chunk sizing (`MaxServerChunkBytes = 8 MiB`) and active-window Mbps tracking.
- `VersionFileService` & `LocalFileWriter` — single/batch version downloads (using `FileContentsOnlyFields` fast path when `HasDownloadMetadata` is already present), `DeltaProgressCoalescer`, batched un-checkout (`ReleaseCheckoutsAsync`), and safe vault file writes blocking symlinks/escapes.
- `DependencyScanner` & `ClientUpdate` — shared-`ScanContext` recursive SolidWorks dependency collection (`HackResult.SandboxedDependency` enforcement) and verified auto-updater (`SupportedManifestSchema = 1`, `DefaultEdition = "lite"`, `CurrentRuntimeIdentifier`, `ResolveRequiredVersion`, `ResolveLatestVersion`, `ResolveServerUpdateInfo` for Schema-1 `client_releases_json` with legacy scalar fallback, `CheckVersion`, `DownloadInstallerAsync`, `CheckGitHubLatestReleaseAsync`).

### State-Changing Operations (`HackPDM.Core.Ops`)
- `OpRunner` (`IOp<TReq, TPlan, TOutcome, TRes>`, `OpContext`, `OpRunOptions`) — standardizes `PrepAsync -> ExecuteAsync -> FinishAsync / RollbackAsync`, operation locking, pause/resume wiring, cancellation linking, and file-watcher suspension.
- `OpCheckout` — batched checkout (`CheckoutBatchSize = 500` via `hp.version.checkout_entry` with parallel per-entry fallback) and checkout release.
- `OpCommit` & `OpCommitStaging` — parallel staging with shared `SwReferenceResolver`, single-open SolidWorks metadata (`SwFileReader.OpenStore`), chunked upload spooling, combined `MultiCreateAsync` for relationships + properties, and atomic commit execution.
- `OpDownload` & `OpDownloadResume` — dependency-expanded **Get Latest** / historical downloads with checkpoint persistence (`DownloadResumeState`, `DownloadCheckpointTracker`).
- `OpDelete` — logical delete (`deleted = true` on entries; `LogicalDeleteDirectoriesAsync` on directories), directory restore (`RestoreDirectoriesAsync`), and admin permanent delete workflows (`PermanentDeleteEntry`, `PermanentDeleteDirectoriesAsync`).

---

## 3. Queries, Application Services & Client Rule Contracts

Consumed via `AppComposition` by ViewModels and automation commands:

| Contract / Type | Implementation / Location | Responsibility |
|---|---|---|
| `IQueryTree` | `QueryTree` (`HackPDM.Core.Queries`) | Shallow/lazy tree loading (`LoadRootLayerAsync`, `LoadChildrenLayerAsync`, `EnsurePathLoadedAsync`) via `HpDirectory.GetDirectSubdirectoriesAsync`, plus full-tree `LoadAsync` (`Shape`). |
| `IQueryEntryList` | `QueryEntryList` (`HackPDM.Core.Queries`) | Lists remote + local entries (`LoadAsync` with `IProgress<EntryLoadProgress>`), uses direct folder matching, `TryFastChecksum`, and bounded `_checksumCache` (up to `10,000` entries), and refreshes single rows (`RefreshRowAsync`). |
| `IQueryEntryDetails` | `QueryEntryDetails` (`HackPDM.Core.Queries`) | Loads `HistoryRow`, `ParentRow`, `ChildrenRow`, `PropertiesRow` (1-RPC dotted `related_browse`), `VersionRow` (narrowed `VersionInfoIncludedFields` / `HistoryIncludedFields` without binary blobs), and preview images (`GetPreviewImageAsync`, `GetLocalPreviewImageAsync`, `UploadPreviewImageAsync`). |
| `IQuerySearch` | `QuerySearch` (`HackPDM.Core.Queries`) | Executes `EntrySearchQuery` against Odoo or local vault (`SearchAsync` and non-throwing `SearchWithStatusAsync` -> `Result<List<SearchRow>>`). |
| *(static)* | `QueryDependencies` (`HackPDM.Core.Queries`) | Expands recursive dependency entry/version closures and chunked `hp.entry` / `hp.version` lookups. |
| *(concrete)* | `LoginSession` (`HackPDM.Core.Services`) | Profile validation, Odoo authentication, `OdooDefaults` warmup, and credential persistence (`CrossPlatformCredentialManager`). |
| `IEntryFileService` | `EntryFileService` (`HackPDM.Core.Services`) | Opens local/latest-remote files and containing folders, deletes local copies, and downloads/moves historical versions (`DownloadVersionAsync`, `PlanMove`, `ExecuteMoveAsync`). |
| `IPdmWorkflowService` | `PdmWorkflowService` (`HackPDM.Core.Services`) | High-level workflows: `GetDirectoryEntryIdsAsync`, `PlanCheckoutAsync` -> `CheckoutPlan`, `CheckoutAsync`, `CheckoutLatestAsync`, `UnCheckoutAsync`, `GetLatestAsync`, `CommitAsync`, `CollectCommitFilesAsync`, `CollectFolderCommitFilesAsync`, `LogicalDeleteAsync`, `RestoreDeletedInDirectoryAsync`, `IsCurrentUserPdmAdminAsync`, `PermanentDeleteAsync`, `LogicalDeleteDirectoriesAsync`, `PermanentDeleteDirectoriesAsync`, `RestoreDirectoriesAsync`, `PlanVersionDownloadAsync`, `DownloadVersionsAsync`, `GetResumableDownload`, `ResumeDownloadAsync`, `ClearResumableDownload`, `PrepareForShutdown`, `WaitActiveCommitCleanupAsync`. |
| `IOperationReporter` | `StatusWindowReporter` (`Src/HackPDM/Status/`) | Streams logs (`BasicStatusMessage`), progress counts, transfer bytes, pause/cancel scopes, and `OperationScope` outer-phase lifecycle. |
| `IPdmOperationLock` | `PdmOperationLock` (`HackPDM.Core.Services`) | Exclusive, async-flow-reentrant (`AsyncLocal`) lock serializing mutating PDM operations (`OperationLockInfo`, `PdmOperationInProgressException`). |
| `ILocalFileWatcher` | `LocalFileWatcher` (`HackPDM.Core.Services`) | Debounces local vault filesystem events into batched directory/file deltas. |
| *(concrete)* | `FileManagerState` (`HackPDM.Core.Services`) | Session-scoped navigation/tree/cache/selection state across File Manager, Search, and Dependency Graph (`TreeLock`, `LocateRequested`, `PendingGraphRoots`, `MarkStale`). |
| `UiLockRules` / `UiLockCoordinator` | [`Src/HackPDM/Windowing/UiLockRules.cs`](Src/HackPDM/Windowing/UiLockRules.cs), [`UiLockCoordinator.cs`](Src/HackPDM/Windowing/UiLockCoordinator.cs) | Classifies windows (`PartialMainShell`, `Exempt`, `LockEntireWindow`) and disables non-exempt secondary windows while `IPdmOperationLock` is held. |
| `PathCopyRules` | [`Src/HackPDM/FileManager/PathCopyRules.cs`](Src/HackPDM/FileManager/PathCopyRules.cs) | Pure-C# resolution and formatting of relative (breadcrumb/vault) and absolute paths for folders and entries. |
| `FolderTreeView` / `TreeData` | [`Src/HackPDM/Controls/FolderTreeView.xaml.cs`](Src/HackPDM/Controls/FolderTreeView.xaml.cs), [`TreeData.cs`](Src/HackPDM/Controls/TreeData.cs) | Lazy `TreeView` (`IsContentMode`, `HasUnrealizedChildren`, `DirectoryTreeBuilder.BuildSlicedAsync` / `PopulateChildrenLayerAsync`, wheel-burst coalescing). |

---

## 4. SolidWorks, Graph, Credentials, Configuration, Theming & Automation (`HackPDM.Core.*`)

- `HackPDM.Core.SolidWorks`:
  - `ISwDocumentReader` — abstracts SolidWorks reference, preview, and custom property extraction.
  - `SwFileReader` — cross-platform parser ([`Format/ConfigHeaderReader.cs`](Src/HackPDM.Core/SolidWorks/Format/ConfigHeaderReader.cs), [`OlePropertySet.cs`](Src/HackPDM.Core/SolidWorks/Format/OlePropertySet.cs), [`SwStreamStore.cs`](Src/HackPDM.Core/SolidWorks/Format/SwStreamStore.cs); `OpenStore` reads preview, dependencies, and custom properties in a single file open; `SwStreamStore` supports both OLE pre-2015 and Modern 2015+ chunked formats and streams files larger than `DefaultInMemoryThresholdBytes = 4 MiB` on demand from disk).
  - `SWDocMgr` — optional OS-guarded Windows COM `SwDocumentMgr` integration (`Src/HackPDM.Core/lib/SolidWorks.Interop.swdocumentmgr.dll`).
  - `SwReferenceResolver` — resolves SolidWorks relative/vault paths against `PwaPaths.Vault`.
- `HackPDM.Core.Graph`:
  - `DependencyGraphLoader` — invokes Odoo `hp.entry.dependency_graph` and builds `DependencyGraph`.
  - `GraphLayerAssigner`, `GraphCrossingMinimizer`, `GraphCoordinateAssigner`, `GraphEdgeRouter`, `GraphFilter`, `GraphLayout`, `GraphTheme`, `LinkPath`, `LinkRaster` (`ArrayPool<byte>.Shared` coverage buffers + layout-Y/bounding-box culling).
- `HackPDM.Core.Credentials`:
  - `CrossPlatformCredentialManager` (`ICredentialStore`: `WindowsCredentialStore` via Win32 Credential Manager, `MacKeychainStore` via macOS Security.framework `SecItem*` Keychain, `SecretServiceStore` via Linux/FreeBSD `libsecret` Secret Service). Fails closed to a session-only in-memory store (`IsDegraded`, `DegradedWarning`, or `HACKPDM_CREDENTIAL_STORE=memory`) when no OS keychain is available, migrating entries back into the OS keychain on read if it becomes available. **Never writes credential files to disk.**
- `HackPDM.Core.Configuration` & `HackPDM.Core.Theming`:
  - `AppDataPaths`, `JsonFileSettingsProvider`, `AtomicFileStore`, `HackDefaults`, `HackLogger` (`LogRedactor`), `UiSettings` (`UIStorage`, `AppUiConfig`, `WorkspaceLayoutSettings`, `OdooEntryColumnID`).
  - `MaterialRoles`, `ThemePresets` (including `AlternateRowTint`), `ThemeSettings`.
- `HackPDM.Core.Automation`:
  - `AutomationBridgeServer`, `AutomationRegistry`, `AutomationEventHub`, `SchemaBuilder`, `CoreAutomationCommands*`, `PngEncoder` — headless & UI NDJSON JSON-RPC 2.0 automation surface (`87` total commands when paired with [`Src/HackPDM/Automation/UiAutomationCommands.cs`](Src/HackPDM/Automation/UiAutomationCommands.cs) and [`UiAutomationCommands.Workflows.cs`](Src/HackPDM/Automation/UiAutomationCommands.Workflows.cs): `4` built-ins + `51` Core + `32` UI).

---

## 5. Expected Odoo `hackpdm` Server Contract (`moonxbears/wyrmpdm-odoo`)

> [!NOTE]
> This section documents the **client's expected [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo) (`addons/hackpdm/` v`16.0.1.2.0`) RPC and server-side contract**, rather than local `Odoo/` source files in `wyrmpdm`. Server-side Python/XML sources live in the external `wyrmpdm-odoo` repository (optionally checked out into gitignored `deps/odoo/`).

Module manifest (`addons/hackpdm/__manifest__.py` in `wyrmpdm-odoo`): `name: 'hackpdm'`, `version: '16.0.1.2.0'`, `license: 'LGPL-3'`, `depends: ['base']`, `post_init_hook` ensures the root `hp.directory` record (`{"name": "root"}`) exists at install time.

### 5.1 Base & Guard Models (`hp_guard.py`, `hp_common_model.py`, `res_users.py` in `wyrmpdm-odoo`)

- **`hp.domain.guard`** (`AbstractModel`) — inherited by all `hp.*` concrete models (via `hp.common.model`, or directly on `hp.upload` and `hp.settings`). Guards `_search`, `_read_group_raw`, and `_name_search` against unprivileged traversal (`check_domain`, `check_order_spec`, `check_read_group_args`, `check_field_path`).
  - Blocks non-admin traversal into `_FORBIDDEN_TRAVERSAL_MODELS` (sensitive/internal Odoo models such as `ir.config_parameter`, `ir.mail_server`, `ir.cron`, `ir.logging`, `ir.rule`, `ir.model.access`, `res.users.apikeys*`, `res.users.log`, `res.users.identitycheck`, `auth_totp.*`, `change.password.*`, `res.groups`, `res.partner`, `res.company`).
  - Restricts non-admin traversal into `res.users` to `_SAFE_RES_USERS_TRAVERSAL_FIELDS` (`id`, `name`, `display_name`, `active`), `ir.attachment` to `_SAFE_IR_ATTACHMENT_TRAVERSAL_FIELDS` (`id`, `name`, `display_name`, `checksum`, `file_size`, `mimetype`, `res_model`, `res_field`, `res_id`, `type`), and blocks `_SENSITIVE_MODEL_FIELDS` (`("hp.upload", "token")` and `ir.attachment` raw/datas/db_datas/store_fname/index_content/url/access_token fields).
  - Enforces Windows-compatible vault name validation (`check_name` / `name_problem`): rejects empty names, `.`/`..`, names > 255 chars, `<>:"/\|?*`, ASCII control chars `0x00–0x1F` / `0x7F`, trailing spaces/dots, and Windows reserved device stems (`CON`, `PRN`, `AUX`, `NUL`, `COM1–9`, `LPT1–9`).
- **`hp.admin.only`** (`AbstractModel`) — blocks non-admin `create`, `write`, and `unlink` in Python (`AccessError`) on catalog and release models (`hp.category`, `hp.category.property`, `hp.property`, `hp.type`, `hp.release`, `hp.release.version.rel`, `hp.release.review`).
- **`res.users`** (`ResUsersDomainGuard`, `_inherit = 'res.users'`) — blocks non-admin users from reading fields outside `("id", "name", "display_name", "active")` on any user other than `self.env.uid`, and validates domains/groupby/orderby/name searches.
- **`hp.common.model`** (`AbstractModel`, `_inherit = 'hp.domain.guard'`) — inherited by 15 of the 17 concrete `hp.*` models (all except `hp.upload` and `hp.settings`, which inherit `hp.domain.guard` directly). Adds `commit_id` (`Many2one('hp.pdm.commit')`), `smart_read(domain, ids, fields)`, `fast_read(ids, fields)`, and `related_browse(ids, field_name, fields)`.

### 5.2 Complete `hp.*` Model Inventory

All 17 concrete models expected by `HackPDM.Core`:

| Model | Purpose & Key Fields | Constraints, Indexes & Guards |
|---|---|---|
| `hp.directory` | Hierarchical vault folder (`_parent_store = True`, `_rec_name = 'complete_name'`, `_order = 'complete_name'`). Fields: `name`, `parent_path`, `complete_name`, `full_path`, `sandboxed`, `deleted`, `parent_id`, `default_cat` (`hp.category`), `child_ids`, `entry_ids`. | SQL `child_name_uniq` + DB CI unique index `hp_directory_parent_name_ci_uniq`; `check_name` enforced; non-admins have ACL `R, C` (no `write` ACL); `create` requires active `parent_id` and `deleted=False` for non-admins; `logical_delete`/`permanent_delete`/`restore` RPCs handle subtree operations. |
| `hp.entry` | Logical file record. Fields: `name`, `directory_complete_name`, `windows_complete_name` (CI-indexed `hp_entry_windows_complete_name_ci_idx`), `windows_complete_path`, `checkout_date`/`checkout_user`/`checkout_node`, `latest_date`, `deleted`, `is_checked_out`, `latest_file_size`, `latest_version_id`, `latest_release_id`, `dir_id`, `type_id`, `cat_id`, `version_ids`, `release_ids`, `version_property_ids`. | CI unique index `hp_entry_dir_name_ci_uniq`; `check_name` + `hp.entry.name.filter` regex check; enforces `hp.settings` `restrict_types`; blocks `create` inside deleted dirs or already checked out; non-admin `write` enforces checkout holder ownership on `_HOLDER_ONLY_FIELDS`. |
| `hp.entry.name.filter` | Filename exclusion rules (`name_proto`, `name_regex`, `description`) evaluated on `hp.entry` create/rename/commit. | Admin-only create/write/unlink via `ir.model.access.csv`. |
| `hp.version` | Immutable file revision (`name`, `checksum`, `file_ext`, `directory_complete_name`, `windows_complete_name`, `checkout_date`, `file_modify_stamp`, `file_size`, `preview_image` max 4 MiB PNG/JPEG/GIF/BMP/WebP, `file_contents`, `deleted`, `is_checked_out`, `is_checkout_version`, `is_latest_version`, `dir_id`, `entry_id`, `node_id`, `checkout_user`, `checkout_node`, `attachment_id`, `release_id`, `parent_ids`/`child_ids`, `version_property_ids`, `node_latest_ids`). | Composite indexes `hp_version_rel_parent_child_idx` / `hp_version_rel_child_parent_idx`; `create` locks target `hp.entry` (`FOR UPDATE` + `write_date` MVCC touch), enforces caller checkout for `version >= 2`; `write` forbids `_IMMUTABLE_VERSION_FIELDS`; `unlink` admin-only. |
| `hp.version.property` | Per-version metadata value (`sw_config_name`, `text_value`, `number_value`, `yesno_value`, `date_value`, `prop_name`, `version_id`, `prop_id`, `entry_id`). | Admin-only `create` and `write` in Python (`AccessError`); commits create them with `sudo()` after verifying commit ownership and `restrict_properties`. |
| `hp.category` | Vault file categories (`name`, `cat_description`, `track_version`, `track_depends`). | Inherits `hp.admin.only` (Python + ACL admin-only CRUD). |
| `hp.category.property` | Join model (`cat_id`, `prop_id`) linking categories to `hp.property`. | Inherits `hp.admin.only` (Python + ACL admin-only CRUD). |
| `hp.property` | Metadata property definitions (`name`, `prop_type`, `active`). | Inherits `hp.admin.only` (Python + ACL admin-only CRUD). |
| `hp.type` | Allowed file extension/type definitions (`description`, `file_ext`, `type_regex`, `icon`, `cat_id`). | Inherits `hp.admin.only` (Python + ACL admin-only CRUD). |
| `hp.node` | Client workstation identity (`name`, `node_latest_ids` M2M to `hp.version`). | Non-admins blocked from setting `node_latest_ids` on `create`. |
| `hp.settings` | Typed key-value configuration (`name` SQL-unique, `description`, `type` in `bool`/`int`/`char`/`float`/`date`, `bool_value`, `int_value`, `char_value`, `float_value`, `date_value`). | Inherits `hp.domain.guard` directly; read-only for viewers/users; admin-only create/write/unlink via ACL. |
| `hp.release` | Approved file release (`release_note`, `release_stamp`, `release_version_id`, `release_user_id`, `reviewer_user_id`, `entry_id`, `release_review_id`). | Inherits `hp.admin.only` (Python + ACL admin-only CRUD). |
| `hp.release.version.rel` | Release-to-version link (`release_id`, `release_version`, `release_user`). | Inherits `hp.admin.only` (Python + ACL admin-only CRUD). |
| `hp.release.review` | Release review workflow (`review_stamp`, `review_release_version_id`, `review_user_id`, `review_deadline`, `release_note`, `reviewed`, `accepted`, `release_reviewed`, `release_user_id`, `release_id`, `release_date`, `review_note`, `entry_id`). | Inherits `hp.admin.only`; `reviewer_decision()` creates `hp.release` and updates `version.release_id` on approval. |
| `hp.upload` | Server-side chunked file upload spool (`size`, `checksum`, `received`, `state` in `open`/`done`/`used`, `token` readable only by `hackpdm.group_pdm_admin`). | Inherits `hp.domain.guard` directly; viewer has NO access; user has read+create limited by `ir.rule` to own `create_uid`; must use `upload_begin`/`upload_chunk`/`upload_finish`. |
| `hp.record.staged` | `TransientModel` staging commit items (`committing_id`, `target_model`, `target_id`, `payload` Json). | `_STAGEABLE = {"hp.directory", "hp.entry", "hp.version", "hp.version.property", "hp.version.relationship"}`; enforces own-commit ownership on `create`/`write`. |
| `hp.pdm.commit` | Atomic commit header (`name`, `committed_at`, `commit_finished_at`, `committed`, `errored`, `message_exception`, `commit_summary`, `node_by`, `staged_ids`). | `ir.rule` limits non-admins to own commits (`create_uid = user.id`); enforces commit ownership on `write`/`start_commit`/`clear_commit`. |

### 5.3 Custom RPC Methods

| Model | Method & Signature | Arguments & Semantics | Return Value / Errors |
|---|---|---|---|
| `hp.common.model` | `smart_read(domain, ids, fields)` | `domain`: Odoo domain list or `None`/`False`; `ids`: `list[int]` or `None`/`False`; `fields`: `list[str]` (supports dotted paths). | `list[dict]` with `"id"` + requested fields (`[]` if neither `domain` nor `ids`); raises `UserError` / `AccessError`. |
| `hp.common.model` | `fast_read(ids, fields)` | `ids`: `list[int]`; `fields`: `list[str]` (unknown fields ignored). | `dict[str, dict]` mapping `"<id>" -> {field: val}` (`{}` if empty). |
| `hp.common.model` | `related_browse(ids, field_name, fields)` | `ids`: `list[int]`; `field_name`: relational field or dotted path (e.g. `"version_ids.version_property_ids"`); `fields`: `list[str]`. | `list[dict]` (`read()` dicts of unique related records). |
| `hp.directory` | `get_children_directories_by_id(value, withEntries)` | `value`: positive folder `int` id; `withEntries`: `bool`. Single `_parent_store` `child_of` search assembled in memory; excludes deleted dirs/entries. | Nested `{"id", "name", "directories": {name: <subtree>}, "entries": {name: info}}` (`{}` if missing/deleted). *(Shallow client browsing instead queries `search_read` on `parent_id` via `HpDirectory.GetDirectSubdirectoriesAsync`.)* |
| `hp.directory` | `get_entries(value)` | `value`: `[directory_id (int), show_deleted (bool)]`. | `dict[str, dict]` keyed by filename (`id`, `type`, `checkout`, `category`, `fullname`, `size`, `latest`, `release`, `latest_checksum`, `latest_date`, `deleted`). |
| `hp.directory` | `get_all_entry_ids(value, withDeleted=False, withSubEntries=True)` | `value`: `hp.directory` id (`0`/`False`/`None` -> `[]`). Uses recursive SQL CTE over `parent_id`. | `list[int]` of matching `hp.entry` IDs. |
| `hp.directory` | `last_available_directory(paths)` | `paths`: `list[str]` (or `[[str, ...]]`); first segment normalized to `"root"`. | `{"index": int, "dir_id": int, "known": list[int]}`. Raises `UserError` if root missing/empty path. |
| `hp.directory` | `logical_delete(dir_ids)` | `dir_ids`: `list[int]`. Soft-deletes directories and all active subtree directories and entries in one server transaction. | `{"deleted_dir_ids": list[int], "deleted_entry_ids": list[int]}` (or `bool`). |
| `hp.directory` | `permanent_delete(dir_ids, force_released=False)` | **PDM Admin only**. Permanently deletes directories and all subtree entries/versions/releases. | `{"deleted_dir_ids": list[int], "deleted_entry_ids": list[int]}` (or `bool`). |
| `hp.directory` | `restore(dir_ids, recursive=True)` | `dir_ids`: `list[int]`; `recursive`: `bool`. Restores deleted directories (and optionally descendant directories). | `{"restored_dir_ids": list[int]}` (or `list[int]` / `bool`). |
| `hp.entry` | `permanent_delete(entry_ids, force_released=False)` | `entry_ids`: `int` or `list[int]`; optional `force_released` (`bool`). **PDM Admin only**. Cascades through `hp.release.version.rel`, `hp.release.review`, `hp.release`, `hp.version.property`, `hp.version`, and `hp.entry`. | `bool` (`True`). |
| `hp.entry` | `dependency_graph(entry_ids, direction="children", max_depth=50, max_nodes=2000)` | `entry_ids`: `int` or `list[int]`; `direction`: `"children"` \| `"parents"` \| `"both"`; `max_depth` (`<= 50`); `max_nodes` (`<= 2000`). Level-interleaved BFS over latest version `hp_version_relationship`; nodes carry `"deleted": bool`. | `{"roots": list[int], "nodes": list[dict], "edges": list[list[int]], "truncated": bool}`. |
| `hp.version` | `get_recursive_dependency_versions(version_ids)` | `version_ids`: `int` or `list[int]`. Traverses `hp_version_relationship` recursively (ignoring deleted child entries). | `list[int]` of starting + transitive dependency `hp.version` IDs. |
| `hp.version` | `get_recursive_dependency_entries(version_ids, node_id=False, update=False)` | `version_ids`: `int` or `list[int]`; `update=True` is deprecated and raises `UserError`. | `list[int]` of distinct `hp.entry` IDs across the transitive dependency closure. |
| `hp.version` | `get_recursive_dependency_entries_by_entries(entry_ids)` | `entry_ids`: `int` or `list[int]`. Resolves latest `MAX(id)` version per entry and expands recursive dependencies in one SQL CTE. | `list[int]` of input + dependency `hp.entry` IDs. |
| `hp.version` | `read_contents(version_id, offset=0, length=None)` | `version_id`: `int`; `offset`: byte offset (`>= 0`); `length`: chunk size capped at `MAX_CHUNK_BYTES` (`8 MiB`). | `{"data": base64_str, "size": int, "checksum": sha1_str}`. Raises `UserError` if version/offset/length invalid. |
| `hp.version` | `checkout_entry(version_id, node)` | `version_id`: `int` or `list[int]` (batched checkout); `node`: `hp.node` id (`int`) or name (`str`). Writes `checkout_user`, `checkout_date`, `checkout_node` onto each entry's `latest_version_id`. | `True`; raises `UserError` if node/version missing, deleted, or checked out to another user. |
| `hp.version` | `cleanup_filestore()` | **PDM Admin only**. Deletes orphan `ir.attachment` rows on `hp.version`, stale `hp.upload` rows (`UPLOAD_LIFETIME = 1 day`), orphan spool files, and triggers `_gc_file_store()`. | `{"orphan_attachments_removed": int, "uploads_removed": int, "orphan_spools_removed": int}`. |
| `hp.upload` | `upload_begin(size, checksum)` | `size`: `0 .. 2^31-1`; `checksum`: required 40-char hex SHA-1. Creates spool file `<filestore>/hackpdm_uploads/<id>-<token>`. | `{"id": int, "chunk_size": int}` (`chunk_size` = `MAX_CHUNK_BYTES = 8 MiB`), `state='open'`. |
| `hp.upload` | `upload_chunk(upload_id, offset, data)` | `upload_id`: `int`; `offset`: `>= 0` (returns current `received` if out of sync); `data`: base64 string (max decoded `8 MiB`). Owner-only. | `int` (current/updated `received` byte count). |
| `hp.upload` | `upload_finish(upload_id)` | `upload_id`: `int`. Verifies `received == size` and SHA-1 match; resets `received = 0` and returns `False` on mismatch; sets `state = 'done'` on match. Owner-only. | `bool` (`True` on match, `False` on mismatch). |
| `hp.pdm.commit` | `start_commit(commit_ids)` | `commit_ids`: `int` or `list[int]`. Processes `staged_ids` in fixed `model_order` inside a savepoint, marks `committed=True` on success or `errored=True` + `message_exception` on failure, and clears staged rows. Re-raises PG `40001`/`40P01`/`55P03` for retry. | `list[dict]` (`records.read(_COMMIT_READ_FIELDS)`). |
| `hp.pdm.commit` | `clear_commit(rec_id)` | `rec_id`: `int` or `list[int]`. Discards staged rows and resets state for an uncommitted commit. Owner-only. | `bool` (`True`). |
| `hp.release.review` | `reviewer_decision(review_id, accepted, note=None)` | **PDM Admin only**. On `accepted=True`, creates `hp.release`, links `version.release_id`, and finalizes the review. | `{"review_id": int, "reviewed": bool, "accepted": bool, "release_id": int \| False}`. |
| `hp.settings` | `get_bool(name, default=False)` | `name`: non-empty setting key (`str`); `default`: `bool`. | `bool` (`bool(rec.bool_value)` if record exists, else `default`). |

---

## 6. Security Model: Groups, ACLs & Record Rules (`wyrmpdm-odoo`)

### Groups (`security/hackpdm_groups.xml` in `wyrmpdm-odoo`)
Under module category `HackPDM`:
- `hackpdm.group_pdm_viewer` (**Viewer**) — implies `base.group_user` (Internal User).
- `hackpdm.group_pdm_user` (**Engineer**) — implies `hackpdm.group_pdm_viewer`.
- `hackpdm.group_pdm_admin` (**Administrator**) — implies `hackpdm.group_pdm_user`. Implied by `base.group_system`.

### Model ACL Matrix (`security/ir.model.access.csv` in `wyrmpdm-odoo`)

| Model | Viewer (`group_pdm_viewer`) | Engineer (`group_pdm_user`) | Administrator (`group_pdm_admin`) |
|---|---|---|---|
| `hp.directory` | R | R, C | R, W, C, D |
| `hp.entry` | R | R, W, C | R, W, C, D |
| `hp.version` | R | R, W, C | R, W, C, D |
| `hp.version.property` | R | R *(writes rejected in Python)* | R, W, C, D |
| `hp.node` | R, C | R, C | R, W, C, D |
| `hp.pdm.commit` | R | R, W, C | R, W, C, D |
| `hp.record.staged` | R | R, W, C | R, W, C, D |
| `hp.upload` | *(none)* | R, C | R, W, C, D |
| `hp.category`, `hp.category.property`, `hp.property`, `hp.type`, `hp.entry.name.filter`, `hp.settings`, `hp.release`, `hp.release.version.rel`, `hp.release.review` | R | R | R, W, C, D |

### Record Rules (`security/hackpdm_rules.xml` in `wyrmpdm-odoo`)
- **`hp.record.staged`**: `group_pdm_viewer` `[('committing_id.create_uid', '=', user.id)]`; `group_pdm_admin` `[(1, '=', 1)]`.
- **`hp.upload`**: `group_pdm_user` `[('create_uid', '=', user.id)]`; `group_pdm_admin` `[(1, '=', 1)]`.
- **`hp.pdm.commit`**: `group_pdm_viewer` `[('create_uid', '=', user.id)]`; `group_pdm_admin` `[(1, '=', 1)]`.

---

## 7. Staged Upload & Chunked Transfer Flow

### Upload & Atomic Commit (`OpCommit` / `OpCommitStaging` -> `hp.upload` -> `hp.record.staged` -> `hp.pdm.commit`)
1. **Spool decision (`ContentTransfer.cs`)**: When `size > InlineLimitBytes` (`4 MiB`), the desktop client rents a pooled `ArrayPool<byte>` buffer and streams `ReadOnlyMemory<byte>` slices via `hp.upload` in `4 MiB` chunks (`ContentTransfer.DefaultChunkBytes`, server ceiling `MAX_CHUNK_BYTES = 8 MiB`), while smaller payloads (`<= 4 MiB`) can be staged inline; `hp.upload` writes sequential chunks to `data_dir/filestore/<db>/hackpdm_uploads/<id>-<token>`.
2. **Spool lifecycle**:
   - `upload_begin(size, checksum)` -> returns `{"id": upload_id, "chunk_size": 8388608}` (`state = 'open'`).
   - `upload_chunk(upload_id, offset, base64_data)` -> appends at `offset == received` (returning current `received` for client resync if out of sync), updates `received`.
   - `upload_finish(upload_id)` -> verifies `received == size` and SHA-1 match (`state = 'done'`, or resets `received = 0` and returns `False` for client resend up to 2 rounds).
3. **Commit staging (`OpCommitStaging`)**: Client creates `hp.pdm.commit` (`{"name": ..., "node_by": node_id}`) and stages `hp.record.staged` rows (`target_model` in `_STAGEABLE`, JSON `payload` referencing `upload_id` for spooled `hp.version` payloads; relationships and properties are combined into a single `MultiCreateAsync` batch).
4. **Atomic execution (`HpPDMCommit.ServerCommit`)**: Client invokes `hp.pdm.commit.start_commit([commit_id])` (with idempotent outcome polling if an in-flight RPC drops). Server runs within a savepoint in dependency order:
   1. `hp.directory` (case-insensitive collision checks + root/parent validation)
   2. `hp.entry` (directory active checks, `name.filter`, `restrict_types`, duplicate check)
   3. `hp.version` (acquires `hp.entry` `FOR UPDATE` row lock + MVCC touch, verifies caller checkout for `version >= 2`, attaches verified `hp.upload` spool via `_attach_to()` hard-link/copy into Odoo filestore and marks upload `state = 'used'`)
   4. `hp.version.property` (created with `sudo()` tied to versions created in this commit, honoring `restrict_properties`)
   5. `hp.version.relationship` (links `parent_ids`/`child_ids` using `windows_complete_name` exact match or same-directory/filename fallback)
5. **Cleanup**: Used spools are unlinked in `cr.postcommit`; stale/unused uploads expire after `UPLOAD_LIFETIME = 1 day` via scheduled cron `ir_cron_hp_upload_gc` (`hp.upload._gc_uploads()`, daily, `FOR UPDATE SKIP LOCKED`) or manual admin call to `hp.version.cleanup_filestore()`.

### Download Flow (`OpDownload` / `VersionFileService` -> `hp.version.read_contents`)
- Small/inline files batch through `Repository<HpVersion>.ReadAsync` (requesting only `FileContentsOnlyFields` when `HasDownloadMetadata` is already present from `LatestVersionIncludedFields`), while large files stream via `hp.version.read_contents(version_id, offset, length)` (`TransferThrottle` adaptive sizing, server ceiling `MAX_CHUNK_BYTES = 8 MiB`), verifying SHA-1 checksums and persisting progress via `OpDownloadResume` (`DownloadCheckpointTracker`).

---

## 8. Client Release, Update & Server Settings (`hp.settings`)

Checked on login (`ClientUpdate.cs` / `UpdateRules.cs` / `HackUpdater.cs`) and updated by CI ([`.github/workflows/windows-release.yml`](.github/workflows/windows-release.yml), [`.github/workflows/rollout-update.yml`](.github/workflows/rollout-update.yml)) via `deploy/publish_client_release.py` from `moonxbears/wyrmpdm-odoo`:

| `hp.settings` Key | Type | Client Constant / Default | Purpose |
|---|---|---|---|
| `restrict_properties` | `bool` | `PdmConstants.RestrictPropKey` (default `true`) | Controls whether only predefined active `hp.property` keys are allowed. |
| `restrict_types` | `bool` | `PdmConstants.RestrictTypesKey` (default `true`) | Enforces `hp.type` matching when creating or renaming `hp.entry` records. |
| `enforce_sandbox_isolation` | `bool` | `PdmConstants.EnforceSandboxIsolationKey` (default `true`) | Enforces sandbox directory isolation during SolidWorks dependency scanning (`HackResult.SandboxedDependency`). |
| `protocol_version` | `char` | `PdmConstants.ProtocolVersionKey` | Optional server-advertised protocol version read into `OdooLookupCache.ProtocolVersion`. |
| `swdocmgr_key` | `char` | `PdmConstants.SwKeyName` | Optional SolidWorks Document Manager license key for Windows COM `SWDocMgr`. |
| `max_batch_size` / `max_concurrency` | `int` | `OdooLookupCache` (`50` / `2` defaults) | Optional download batch size and concurrency hints. |
| `client_releases_json` | `char` | `PdmConstants.ClientReleasesJsonKey` (`SupportedManifestSchema = 1`, `DefaultEdition = "lite"`) | Preferred multi-platform Schema-1 JSON manifest: `{"schema": 1, "required_version": "...", "release_notes_url": "...", "editions": {"lite": {"latest_version": "...", "release_notes_url": "...", "packages": {"<rid>": {"url": "...", "sha256": "..."}}}}}` covering `win-x64`, `linux-x64`, `osx-arm64`, and `osx-x64`. |
| `client_version` | `char` | `PdmConstants.ClientVersionKey` | Legacy/override allowed client semver range (`ClientUpdate.ResolveRequiredVersion` prefers `client_version` and falls back to `client_releases_json.required_version`). |
| `client_latest_version` | `char` | `PdmConstants.ClientLatestVersionKey` | Legacy scalar latest version fallback when `client_releases_json` has no matching edition/RID package. |
| `client_download_url` | `char` | `PdmConstants.ClientDownloadUrlKey` | Legacy scalar installer URL (`https://`, `http://`, `file://`, or UNC share path). |
| `client_download_sha256` | `char` | `PdmConstants.ClientDownloadSha256Key` | Legacy scalar SHA-256 hex digest verified by `ClientUpdate.DownloadInstallerAsync` before launch. |

`publish_client_release.py` (`deploy/publish_client_release.py` in `moonxbears/wyrmpdm-odoo`, sparse-checked out into `deps/odoo/` in CI) updates `client_releases_json` (`--edition lite --rid win-x64`) and legacy scalars (`--update-legacy-scalars`) via Odoo XML-RPC using `ODOO_URL`, `ODOO_DB`, `ODOO_USER`, and `ODOO_PASSWORD`. `ClientUpdate.CheckGitHubLatestReleaseAsync` provides a GitHub Releases fallback for on-demand update checks.

---

## 9. Error, Concurrency & Retry Behavior

- **Odoo exceptions**:
  - `AccessError` — returned over JSON-RPC when RBAC (`ir.model.access.csv`), `ir.rule`, `hp_guard` domain/field/traversal checks, `hp.admin.only` / admin-only RPC guards (`permanent_delete`, `cleanup_filestore`, `reviewer_decision`), or `hp.version.property` write protections fail.
  - `ValidationError` / `UserError` — returned for invalid IDs, illegal filenames (`check_name`), disallowed extensions (`restrict_types`), name filter matches, checkout conflicts, immutable `hp.version` field edits, or incomplete upload finishes.
- **PostgreSQL concurrency / lock errors**:
  - `hp.version.create` and `hp.pdm.commit.start_commit` re-raise `psycopg2.OperationalError` codes `40001` (`serialization_failure`), `40P01` (`deadlock_detected`), and `55P03` (`lock_not_available`) instead of swallowing them into `commit.errored`, allowing Odoo's worker transaction loop to retry cleanly.
- **Commit failure recording & idempotent recovery**:
  - Business/validation errors inside `hp.pdm.commit.start_commit` roll back to the savepoint, mark `committed = False`, `errored = True`, `commit_finished_at = now()`, `message_exception = <error>`, clear staged rows, and return the updated commit dict.
  - If `start_commit` fails in transit on the client, `HpPDMCommit.ServerCommit` polls the commit record (`ResolveAfterFailedStartAsync`) to determine whether the server finalized or failed the transaction before surfacing an error.
- **Client transport retries ([`OdooRpc.cs`](Src/HackPDM.Core/Odoo/OdooRpc.cs))**:
  - Automatically retries transient network/HTTP errors (`TaskCanceledException`, `HttpIOException`, `IOException`, HTTP `408`/`502`/`503`/`504`, or null status) up to 3 attempts (250ms, 750ms backoff) on `common.version` and the 16 `IdempotentObjectMethods` (`search`, `search_read`, `read`, `search_count`, `smart_read`, `related_browse`, `get_entries`, `get_all_entry_ids`, `get_children_directories_by_id`, `get_recursive_dependency_versions`, `get_recursive_dependency_entries`, `get_recursive_dependency_entries_by_entries`, `dependency_graph`, `read_contents`, `upload_chunk`, `has_group`), while mapping faults into `Result<T>`.
