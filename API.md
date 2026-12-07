# HackPDM API & Data Model Reference

Current reference for `HackPDM.Core` (`.NET 10`), client service/policy contracts (`Src/HackPDM/`), and the Odoo `hackpdm` addon (`16.0.1.2.0`, `Odoo/addons/hackpdm/`).

---

## 1. Odoo RPC & Model Layer (`HackPDM.Core.Odoo`)

### Transport & Session
- `OdooEndpoint` (`Src/HackPDM.Core/Odoo/OdooEndpoint.cs`) — holds target URL, database, username, and timeout settings; blocks plain HTTP to non-loopback hosts unless `InsecureReason` / explicit opt-out is set.
- `OdooRpc` / `JsonRpc` (`Src/HackPDM.Core/Odoo/OdooRpc.cs`, `JsonRpc.cs`) — JSON-RPC 2.0 client for Odoo `/jsonrpc` (`authenticate`, `execute_kw`, model RPC dispatch, cancellation & timeout support, transient failure / serialization retries, and `Result<T>` error mapping).
- `OdooDefaults` (`Src/HackPDM.Core/Odoo/OdooDefaults.cs`) — session-scoped lookup cache (`OdooLookupCache`), user/node resolution, file-type & category maps (`ExtToType`, `ExtToCat`, `NameToCategory`), and searchable property lookup (`IdToProp`).
- `OdooDomain` (`Src/HackPDM.Core/Odoo/OdooDomain.cs`) — fluent domain builder for Odoo `search` / `search_read` predicates.

### Typed Models (`HackPDM.Core.Odoo.Models`)
All models inherit `HpRecord<TSelf>` and implement `IOdooModel<TSelf>` (`ModelName`, `AllFields`, `TrySetField`, `ToOdoo`):
- `HpModel` — base record reference holding `int? id`.
- `Many2One` — `[id, display_name]` relation wrapper with implicit conversions to `int?` and `string?`.
- `One2Many` / `Many2Many` (inheriting `MultiRecord`) — x2many id-array wrappers (`IdValues`).
- Domain models:
  - `HpDirectory` (`hp.directory`) — `name`, `parent_path`, `parent_id`, `default_cat`, `deleted`, `sandboxed`; RPC helpers `LastAvailableDirectory`, `CreateNew`, `GetSubdirectoriesAsync`.
  - `HpEntry` (`hp.entry`) — `name`, `windows_complete_name`, `checkout_date`, `deleted`, `is_checked_out`, `latest_version_id`, `dir_id`, `type_id`, `checkout_user`, `checkout_node`, `cat_id`.
  - `HpVersion` (`hp.version`) — `name`, `file_ext`, `checksum`, `windows_complete_name`, `entry_id`, `node_id`, `dir_id`, `checkout_user`, `attachment_id`, `parent_ids`, `child_ids`, `file_modify_stamp`, `file_size`, `preview_image`, `file_contents`.
  - `HpVersionProperty` (`hp.version.property`) — per-version metadata values linked to `hp.property`.
  - `HpPDMCommit` (`hp.pdm.commit`) — atomic commit transaction header (`name`, `node_by`, `committed_at`, `commit_finished_at`, `committed`, `errored`, `message_exception`, `commit_summary`, `staged_ids`, plus `hp.record.staged` staging and `start_commit` / `clear_commit` RPCs).
  - Lookup/support models in `HpLookupModels.cs`: `HpCategory` (`hp.category`), `HpEntryNameFilter` (`hp.entry.name.filter`), `HpNode` (`hp.node`), `HpProperty` (`hp.property`), `HpSettings` (`hp.settings`), `HpType` (`hp.type`), `HpUser` (`res.users`).

---

## 2. PDM Domain & Path Utilities (`HackPDM.Core.Pdm`)

- `PwaPaths` — converts between local vault paths (`PwaPaths.Vault`), server names (`root\dir\file`), and server directory paths (`root / dir / sub`), using platform-aware `PwaPaths.PathComparer` / `PathComparison` and path-traversal / symlink-containment guards.
- `DirectoryNode` — merged local + remote directory tree node (`Name`, `DirectoryId`, `ExistsLocally`, `IsRemote`, `Children`, `FindBySegments`, `EnsureLocalPath`, `MarkLocalDeleted`, `Filter`, `CountRecursive`).
- `DirectoryRef` — immutable UI-free folder selection record (`Name`, `DirectoryId`, `TreePath`, `IsRemoteOnly`).
- `HackFile` — local file wrapper (path, relative name, extension, SHA-1 checksum, size, timestamps).
- `EntryStatusResolver` — computes `FileStatus` (`Ok`, `Lo`, `Ro`, `Lm`, `Cm`, `Nv`, `Co`, `Dt`, `Ds`, `If`, `Ft`, `NoVersions`, `Unknown`).
- `DownloadResumeStore` / `Transfer` / `CheckoutOperations` / `CommitOperations` / `DownloadOperations` / `DeleteOperations` — batch transfer and RPC workflow primitives.

---

## 3. Application Services & Workflows (`HackPDM.Core.Services`)

Consumed via DI / `AppComposition` by ViewModels and controllers:

| Interface | Implementation | Responsibility |
|---|---|---|
| `ILoginSession` | `LoginSession` | Profile validation, Odoo auth, `OdooDefaults` warmup, credential persistence (`ICredentialStore`). |
| `IDirectoryTreeService` | `DirectoryTreeService` | Fetches remote directory tree & merges local vault directories into `DirectoryNode`. |
| `IEntryListService` | `EntryListService` | Lists remote + local entries (`LoadAsync` with `IProgress<EntryLoadProgress>`), computes statuses (`EntryListResult`), refreshes individual rows (`RefreshRowAsync`). |
| `IEntryDetailsService` | `EntryDetailsService` | Loads `VersionRow`, `ParentRow`, `ChildrenRow`, `PropertiesRow`, and `PreviewImage` for a selected `EntryRow`. |
| `IEntryFileService` | `EntryFileService` | Opens local files/folders, downloads & opens latest remote files (`OpenLatestRemoteAsync`), exports CSV/history versions (`DownloadVersionAsync`, `PlanMove`, `ExecuteMoveAsync`). |
| `IEntrySearchService` | `EntrySearchService` | Executes `EntrySearchQuery` against Odoo or local vault (`SearchAsync` and non-throwing `SearchWithStatusAsync` -> `Result<List<SearchRow>>`). |
| `IPdmWorkflowService` | `PdmWorkflowService` | High-level workflows: `PlanCheckoutAsync` -> `CheckoutPlan`, `CheckoutAsync`, `CheckoutLatestAsync`, `UnCheckoutAsync`, `GetLatestAsync`, `CommitAsync`, `LogicalDeleteAsync`, `PermanentDeleteAsync`, `RestoreDeletedInDirectoryAsync`, `PlanVersionDownloadAsync`, `DownloadVersionsAsync`, `ResumeDownloadAsync`. |
| `IOperationReporter` | `StatusWindowReporter` | Streams logs (`BasicStatusMessage`), progress counts, transfer bytes, pause/cancel scopes, and `OperationScope` outer-phase lifecycle. |
| `FileManagerState` | `FileManagerState` | Session-scoped navigation/cache/selection state across File Manager, Search, and Dependency Graph (`LocateRequested`, `PendingGraphRoots`, `MarkStale`). |

---

## 4. SolidWorks, Graph, Configuration & Automation (`HackPDM.Core.*`)

- `HackPDM.Core.SolidWorks`:
  - `ISwDocumentReader` — abstracts SolidWorks reference & custom property extraction.
  - `SwFileReader` — cross-platform compound-file / stream parser (`Format/ConfigHeaderReader`, `OlePropertySet`, `SwStreamStore`).
  - `SWDocMgr` — Windows COM `SwDocumentMgr` integration (`SolidWorks.Interop.swdocumentmgr.dll`).
  - `DependencyScanner` / `SwReferenceResolver` — recursive dependency collection for commit and checkout/get-latest.
- `HackPDM.Core.Graph`:
  - `DependencyGraphLoader` — invokes Odoo `hp.entry.dependency_graph` (`hp.entry.dependency_graph`) and builds `DependencyGraph`.
  - `GraphLayerAssigner`, `GraphCrossingMinimizer`, `GraphCoordinateAssigner`, `GraphEdgeRouter`, `GraphFilter`, `GraphLayout`, `LinkRaster` — layered Sugiyama-style layout and edge routing.
- `HackPDM.Core.Configuration` & `HackPDM.Core.Credentials`:
  - `HackDefaults`, `AppSettings`, `UiSettings` (`UIStorage` JSON persistence + `WorkspaceLayoutSettings`, `OdooEntryColumnID`).
  - `CrossPlatformCredentialManager` (`WindowsCredentialStore`, `MacKeychainStore`, `SecretServiceStore`).
- `HackPDM.Core.Automation`:
  - `AutomationBridgeServer`, `AutomationRegistry`, `CoreAutomationCommands` — headless & UI automation command/event bridge (paired with `Src/HackPDM/Automation/UiAutomationCommands*.cs`).

---

## 5. Odoo `hackpdm` Addon Reference (`Odoo/addons/hackpdm/`)

Module manifest (`Odoo/addons/hackpdm/__manifest__.py`): `name: 'hackpdm'`, `version: '16.0.1.2.0'`, `depends: ['base']`, `post_init_hook` ensures the root `hp.directory` record (`{"name": "root"}`) exists at install time.

### 5.1 Base & Guard Models (`hp_guard.py`, `hp_common_model.py`, `res_users.py`)

- **`hp.domain.guard`** (`models/hp_guard.py`, `AbstractModel`) — inherited by `hp.common.model`. Guards `_search`, `_read_group_raw`, and `_name_search` against unprivileged traversal (`hp_guard.check_domain`, `check_order_spec`, `check_read_group_args`, `check_field_path`).
  - Blocks non-admin traversal into `_FORBIDDEN_TRAVERSAL_MODELS` (19 sensitive/internal Odoo models such as `ir.config_parameter`, `res.partner`, `res.company`, `ir.model`, `ir.rule`, `res.users.apikeys`, etc.).
  - Restricts non-admin traversal into `res.users` to `_SAFE_RES_USERS_TRAVERSAL_FIELDS` (`id`, `name`, `display_name`, `active`), `ir.attachment` to `_SAFE_IR_ATTACHMENT_TRAVERSAL_FIELDS` (`id`, `name`, `display_name`, `checksum`, `file_size`, `mimetype`, `res_model`, `res_field`, `res_id`, `type`), and blocks `_SENSITIVE_MODEL_FIELDS` (`("hp.upload", "token")` and `ir.attachment` raw/data/url/access_token fields).
  - Enforces Windows-compatible vault name validation (`check_name` / `name_problem`): rejects empty names, `.`/`..`, names > 255 chars, `<>:"/\|?*`, ASCII control chars `0x00–0x1F` / `0x7F`, trailing spaces/dots, and Windows reserved device stems (`CON`, `PRN`, `AUX`, `NUL`, `COM1–9`, `LPT1–9`).
- **`res.users`** (`models/res_users.py`, `_inherit = 'res.users'`) — `ResUsersDomainGuard`:
  - Blocks non-admin users from reading fields outside `("id", "name", "display_name", "active")` on any user other than `self.env.uid`.
  - Validates `_search`, `read_group`, and `_read_group_raw` domains/groupby/orderby via `hp_guard`; restricts non-admin `_name_search` to `name` only.
- **`hp.common.model`** (`models/hp_common_model.py`, `AbstractModel`, `_inherit = 'hp.domain.guard'`) — inherited by the `hp.*` concrete models (except `hp.upload`). Adds:
  - Field: `commit_id` (`Many2one('hp.pdm.commit')`).
  - `@api.model smart_read(domain, ids, fields) -> list[dict]` — validates domain (`check_domain`) and every dotted field path (`check_field_path`), executes `search` / `browse` under ACL + `ir.rule`, and returns `[{"id": int, "<field_or_path>": ...}, ...]`. Plain fields return raw values; relational fields return `{"id", "name", "model"}` (or list of dicts for x2many); dotted traversals include `"path"`. Returns `[]` when both `domain` and `ids` are empty.
  - `@api.model fast_read(ids, fields) -> dict[str, dict]` — validates positive `ids` and readable fields (silently omits unknown model fields, rejects unauthorized fields for non-admins), calls `records.read(known)`, and returns `{"<id>": {field: value}}` (or `{}`).
  - `@api.model related_browse(ids, field_name, fields) -> list[dict]` — validates relational `field_name` path, checks `_FORBIDDEN_TRAVERSAL_MODELS` and safe `res.users` / `ir.attachment` allowlists for non-admins, reads `recordset.mapped(field_name).read(fields)`.

### 5.2 Complete `hp.*` Model Inventory

All 17 concrete models (`models/`):

| Model | File | Purpose & Key Fields | Constraints, Indexes & Guards |
|---|---|---|---|
| `hp.directory` | `hp_directory.py` | Hierarchical vault folder (`_parent_store = True`, `_rec_name = 'complete_name'`). Fields: `name`, `parent_path`, `complete_name` (stored computed), `full_path` (computed), `sandboxed`, `deleted`, `parent_id`, `default_cat` (`hp.category`), `child_ids`, `entry_ids`. | SQL `child_name_uniq` + DB case-insensitive unique index `hp_directory_parent_name_ci_uniq`; `check_name` enforced; non-admins restricted to `_DIRECTORY_USER_WRITABLE_FIELDS = ("deleted",)` on existing dirs; setting `deleted=True` cascades recursively via SQL to child dirs and entries. |
| `hp.entry` | `hp_entry.py` | Logical file record. Fields: `name`, `directory_complete_name`, `windows_complete_name` (stored computed `root\...`, CI-indexed `hp_entry_windows_complete_name_ci_idx`), `windows_complete_path`, `checkout_date`/`checkout_user`/`checkout_node` (writable related to `latest_version_id`), `latest_date`, `deleted`, `is_checked_out` (computed/inverse/search), `latest_file_size`, `latest_version_id`, `latest_release_id`, `dir_id` (`ondelete='restrict'`), `type_id` (`hp.type`, `ondelete='set null'`), `cat_id` (`hp.category`), `version_ids`, `release_ids`, `version_property_ids`. | CI unique index `hp_entry_dir_name_ci_uniq`; `check_name` + `hp.entry.name.filter` regex check; enforces `hp.settings` `restrict_types`; blocks `create` inside deleted dirs; non-admin `write` only allows `checkout_*`, `is_checked_out`, `deleted`, `commit_id`; `_HOLDER_ONLY_FIELDS` require no conflicting checkout holder; setting `is_checked_out=False` clears checkout only for the holder (or admin). |
| `hp.entry.name.filter` | `hp_entry.py` | Filename exclusion rules evaluated on `hp.entry` create/rename. Fields: `name_proto`, `name_regex`, `description`. | Admin-only create/write/unlink via `ir.model.access.csv`. |
| `hp.version` | `hp_version.py` | Immutable file revision (`_order = 'name desc, id desc'`). Fields: `name` (`Integer` version number), `checksum` (computed/stored from `attachment_id.checksum`), `file_ext`, `directory_complete_name`, `windows_complete_name`, `checkout_date`, `file_modify_stamp`, `file_size`, `preview_image` (Binary, max 4 MiB PNG/JPEG/BMP/GIF/WebP), `file_contents` (Binary `attachment=True`), `deleted`, `is_checked_out`, `is_checkout_version`, `is_latest_version`, `dir_id`, `entry_id` (`ondelete='cascade'`), `node_id`, `checkout_user`, `checkout_node`, `attachment_id`, `release_id`, `attachment_ids`, `parent_ids`/`child_ids` (`hp_version_relationship`), `version_property_ids`, `node_latest_ids`. | `create` locks target `hp.entry` (`SELECT id FROM hp_entry ... FOR UPDATE` + `UPDATE write_date`) to serialize concurrent commits (`40001` MVCC), enforces checkout by caller for `version >= 2`, rejects `_CREATE_FORBIDDEN_VERSION_FIELDS`; `write` forbids `_IMMUTABLE_VERSION_FIELDS` and restricts checkout edits; `unlink` admin-only; `attachment_ids` / `node_latest_ids` guarded. |
| `hp.version.property` | `hp_version.py` | Per-version metadata value (`sw_config_name`, `text_value`, `number_value`, `yesno_value`, `date_value`, `prop_name` related, `version_id` cascade, `prop_id` restrict, `entry_id` related). | Admin-only `create` and `write` in Python (`AccessError`); commits create them with `sudo()` after verifying commit ownership. |
| `hp.category` | `hp_category.py` | Vault file categories (`name`, `cat_description`, `track_version`, `track_depends`). | Admin-only `create`/`write`/`unlink` (Python + ACL). |
| `hp.category.property` | `hp_category.py` | Join model (`cat_id`, `prop_id`) linking categories to `hp.property`. | Admin-only `create`/`write`/`unlink` (Python + ACL). |
| `hp.property` | `hp_property.py` | Metadata property definitions (`name` unique, `prop_type` selection `text`/`number`/`yesno`/`date`, `active`). | Admin-only `create`/`write`/`unlink` (Python + ACL). |
| `hp.type` | `hp_type.py` | Allowed file extension/type definitions (`description`, `file_ext`, `type_regex`, `icon`, `cat_id`). | Admin-only `create`/`write`/`unlink` (Python + ACL). |
| `hp.node` | `hp_node.py` | Client workstation identity (`name` SQL-unique, `node_latest_ids` M2M to `hp.version`). | Non-admins blocked from setting `node_latest_ids` on `create`. |
| `hp.settings` | `hp_settings.py` | Typed key-value configuration (`name` SQL-unique, `description`, `type` in `bool`/`int`/`char`/`float`/`date`, `bool_value`, `int_value`, `char_value`, `float_value`, `date_value`). | Read-only for viewers/users; admin-only create/write/unlink via ACL. |
| `hp.release` | `hp_release.py` | Approved file release (`release_note`, `release_stamp`, `release_version_id`, `release_user_id`, `reviewer_user_id`, `entry_id` related, `release_review_id`). | Admin-only `create`/`write`/`unlink` (Python + ACL). |
| `hp.release.version.rel` | `hp_release.py` | Release-to-version link (`release_id`, `release_version`, `release_user`). | Admin-only `create`/`write`/`unlink` (Python + ACL). |
| `hp.release.review` | `hp_release_review.py` | Release review workflow (`review_stamp`, `review_release_version_id`, `review_user_id`, `review_deadline`, `release_note`, `reviewed`, `accepted`, `release_reviewed`, `release_user_id`, `release_id`, `release_date`, `review_note`, `entry_id` related). | Admin-only `create`/`write`/`unlink` (Python + ACL); `reviewer_decision()` creates `hp.release` and updates `version.release_id` on approval. |
| `hp.upload` | `hp_upload.py` | Server-side chunked file upload spool (`size`, `checksum`, `received`, `state` in `open`/`done`/`used`, `token` readable only by `hackpdm.group_pdm_admin`). | Does NOT inherit `hp.common.model`; viewer has NO access; user has read+create limited by `ir.rule` to own `create_uid`; direct `write`/`unlink` disallowed for non-admins. |
| `hp.record.staged` | `hp_record_staged.py` | `TransientModel` (`_transient_max_hours = 24.0`) staging commit items (`committing_id` cascade to `hp.pdm.commit`, `target_model`, `target_id`, `payload` Json). | `_STAGEABLE = {"hp.directory", "hp.entry", "hp.version", "hp.version.property", "hp.version.relationship"}`; enforces own-commit ownership on `create`/`write`. |
| `hp.pdm.commit` | `hp_pdm_commit.py` | Atomic commit header (`name`, `committed_at`, `commit_finished_at`, `committed`, `errored`, `message_exception`, `commit_summary`, `node_by`, `staged_ids`). | `ir.rule` limits viewers to own commits (`create_uid = user.id`); only `hp.directory`, `hp.entry`, `hp.version`, `hp.version.property`, `hp.version.relationship` may be committed. |

### 5.3 Custom RPC Methods

| Model | Method & Exact Signature | Arguments & Semantics | Return Value / Errors |
|---|---|---|---|
| `hp.common.model` | `smart_read(domain, ids, fields)` | `domain`: Odoo domain list or `None`/`False`; `ids`: `list[int]` or `None`/`False`; `fields`: `list[str]` (supports dotted paths). | `list[dict]` with `"id"` + requested fields (`[]` if neither `domain` nor `ids`); raises `UserError` / `AccessError`. |
| `hp.common.model` | `fast_read(ids, fields)` | `ids`: `list[int]`; `fields`: `list[str]` (unknown fields ignored). | `dict[str, dict]` mapping `"<id>" -> {field: val}` (`{}` if empty). |
| `hp.common.model` | `related_browse(ids, field_name, fields)` | `ids`: `list[int]`; `field_name`: relational field or dotted path; `fields`: `list[str]`. | `list[dict]` (`read()` dicts of unique related records). |
| `hp.directory` | `get_children_directories_by_id(value, withEntries)` | `value`: positive root/folder `int` id; `withEntries`: `bool`. Excludes deleted dirs/entries. | Nested `{"id", "name", "directories": {name: <subtree>}, "entries": {name: info}}` (`{}` if missing/deleted). |
| `hp.directory` | `get_entries(value)` | `value`: `[directory_id (int), show_deleted (bool)]`. | `dict[str, dict]` keyed by filename (`id`, `type`, `checkout`, `category`, `fullname`, `size`, `latest`, `release`, `latest_checksum`, `latest_date`, `deleted`). |
| `hp.directory` | `get_all_entry_ids(value, withDeleted=False, withSubEntries=True)` | `value`: `hp.directory` id (`0`/`False`/`None` -> `[]`). Uses recursive SQL CTE over `parent_id`. | `list[int]` of matching `hp.entry` IDs. |
| `hp.directory` | `last_available_directory(paths)` | `paths`: `list[str]` (or `[[str, ...]]`); first segment is normalized to `"root"`; exact match then case-insensitive fallback. | `{"index": int, "dir_id": int, "known": list[int]}`. Raises `UserError` if root missing/empty path. |
| `hp.entry` | `permanent_delete(entry_ids)` | `entry_ids`: `int` or `list[int]`. **PDM Admin only** (`AccessError` otherwise). Cascades through versions and attachments, then runs attachment filestore GC. | `int` count of deleted entries. |
| `hp.entry` (`hp_dependency_graph.py`) | `dependency_graph(entry_ids, direction="children", max_depth=50, max_nodes=2000)` | `entry_ids`: `list[int]`; `direction`: `"children"` \| `"parents"` \| `"both"`; `max_depth` (`1..200`); `max_nodes` (`1..5000`). BFS over latest version `hp_version_relationship` excluding deleted entries. | `{"roots": list[int], "nodes": list[dict], "edges": list[dict], "truncated": bool}`. |
| `hp.version` | `get_recursive_dependency_versions(version_ids)` | `version_ids`: `int` or `list[int]`. Traverses `hp_version_relationship` recursively (ignoring deleted child entries). (Server-side `get_recursive_dependency` returns a Python `set`; RPC callers use `get_recursive_dependency_versions`.) | `list[int]` of starting + transitive dependency `hp.version` IDs. |
| `hp.version` | `get_recursive_dependency_entries(version_ids, node_id=False, update=False)` | `version_ids`: `int` or `list[int]`; `update=True` is deprecated and raises `UserError`. | `list[int]` of distinct `hp.entry` IDs across the transitive dependency closure. |
| `hp.version` | `get_recursive_dependency_entries_by_entries(entry_ids)` | `entry_ids`: `int` or `list[int]`. Resolves latest `MAX(id)` version per entry and expands recursive dependencies in one SQL CTE. | `list[int]` of input + dependency `hp.entry` IDs. |
| `hp.version` | `read_contents(version_id, offset=0, length=None)` | `version_id`: `int`; `offset`: byte offset (`>= 0`); `length`: chunk size capped at `MAX_CHUNK_BYTES` (`8 MiB`, also default when `None`). | `{"data": base64_str, "size": int, "checksum": sha1_str}`. Raises `UserError` if version/offset/length invalid. |
| `hp.version` | `checkout_entry(version_id, node)` | `version_id`: any `hp.version` id of the entry; `node`: `hp.node` id (`int`) or name (`str`). Writes `checkout_user`, `checkout_date`, `checkout_node` onto `entry.latest_version_id`. | `True`; raises `UserError` if deleted or checked out to another user. |
| `hp.version` | `cleanup_filestore()` | **PDM Admin only**. Deletes orphan `ir.attachment` rows on `hp.version`, stale `hp.upload` rows (`UPLOAD_LIFETIME = 1 day`), orphan spool files, and triggers `_gc_file_store()`. | `{"orphan_attachments_removed": int, "uploads_removed": int, "orphan_spools_removed": int}`. |
| `hp.upload` | `upload_begin(size, checksum)` | `size`: `0 .. 2^31-1`; `checksum`: required 40-char hex SHA-1 (including for 0-byte files). Creates spool file `<filestore>/hackpdm_uploads/<id>-<token>`. | `{"id": int, "chunk_size": int}` (`chunk_size` = `MAX_CHUNK_BYTES = 8 MiB`), `state='open'`. |
| `hp.upload` | `upload_chunk(upload_id, offset, data)` | `upload_id`: `int`; `offset`: must equal `upload.received`; `data`: base64 string (max decoded `8 MiB`, must not exceed `size`). Owner-only. | `int` (updated `received` byte count). |
| `hp.upload` | `upload_finish(upload_id)` | `upload_id`: `int`. Verifies `received == size` and SHA-1 match (if checksum set), transitions `state` from `open` -> `done`. Owner-only. | `bool` (`True`). |
| `hp.pdm.commit` | `start_commit(commit_ids)` | `commit_ids`: `list[int]` (or `int`). Processes `staged_ids` in fixed `model_order` (`hp.directory`, `hp.entry`, `hp.version`, `hp.version.property`, `hp.version.relationship`), enforces own-upload checks and entry locks, clears staged records on success, or sets `errored=True` + `message_exception` inside savepoint. Re-raises PG `40001`/`40P01`/`55P03` for caller retry. | `bool` (`True` on commit, `False` on handled validation/exception recorded on `commit.errored`). |
| `hp.pdm.commit` | `clear_commit(rec_id)` | `rec_id`: `hp.pdm.commit` id. Deletes staged records for that commit. | `list` of cleared staged record IDs. |
| `hp.release.review` | `reviewer_decision(review_id, accepted, note=None)` | **PDM Admin only**. `review_id`: `int`; `accepted`: `bool`; `note`: optional `str`. On `accepted=True`, creates `hp.release`, links `version.release_id`, and finalizes the review. | `{"review_id": int, "reviewed": bool, "accepted": bool, "release_id": int \| False}`. |
| `hp.settings` | `get_bool(name, default=False)` | `name`: setting key (`str`); `default`: `bool`. | `bool` (`bool_value` if `type == 'bool'`, else `default`). |

---

## 6. Security Model: Groups, ACLs & Record Rules (`Odoo/addons/hackpdm/security/`)

### Groups (`security/hackpdm_groups.xml`)
Under module category `HackPDM`:
- `hackpdm.group_pdm_viewer` (**Viewer**) — implies `base.group_user` (Internal User).
- `hackpdm.group_pdm_user` (**Engineer**) — implies `hackpdm.group_pdm_viewer`. Granted by default to `base.default_user` (and internal users in migration `16.0.1.2.0`).
- `hackpdm.group_pdm_admin` (**Administrator**) — implies `hackpdm.group_pdm_user`. Implied by `base.group_system` (Odoo Administration / Settings).

### Model ACL Matrix (`security/ir.model.access.csv`)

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

### Record Rules (`security/hackpdm_rules.xml`)
- **`hp.record.staged`**:
  - `group_pdm_viewer`: `[('committing_id.create_uid', '=', user.id)]`
  - `group_pdm_admin`: `[(1, '=', 1)]`
- **`hp.upload`**:
  - `group_pdm_user`: `[('create_uid', '=', user.id)]`
  - `group_pdm_admin`: `[(1, '=', 1)]`
- **`hp.pdm.commit`**:
  - `group_pdm_viewer`: `[('create_uid', '=', user.id)]`
  - `group_pdm_admin`: `[(1, '=', 1)]`

---

## 7. Staged Upload & Chunked Transfer Flow

### Upload & Atomic Commit (`CommitOperations` -> `hp.upload` -> `hp.record.staged` -> `hp.pdm.commit`)
1. **Spool decision (`ContentTransfer.cs`)**: When `size > InlineLimitBytes` (`4 MiB`), the desktop client streams the payload via `hp.upload` in `4 MiB` chunks (`ContentTransfer.DefaultChunkBytes`, server ceiling `MAX_CHUNK_BYTES = 8 MiB`), while smaller payloads (`<= 4 MiB`) can be staged inline; `hp.upload` writes sequential chunks to `data_dir/filestore/<db>/hackpdm_uploads/<id>-<token>`.
2. **Spool lifecycle**:
   - `upload_begin(size, checksum)` -> returns `{"id": upload_id, "chunk_size": 8388608}` (`state = 'open'`).
   - `upload_chunk(upload_id, offset, base64_data)` -> requires `offset == received`, appends to spool, updates `received`.
   - `upload_finish(upload_id)` -> verifies `received == size` and SHA-1 match, sets `state = 'done'`.
3. **Commit staging**: Client creates `hp.pdm.commit` (`{"name": ..., "node_by": node_id}`) and stages `hp.record.staged` records (`target_model` in `_STAGEABLE`, `target_id = 0` for creates or `> 0` for writes, JSON `payload` referencing `upload_id` for `hp.version` payloads).
4. **Atomic execution**: Client invokes `hp.pdm.commit.start_commit([commit_id])`. Server runs within a savepoint in dependency order:
   1. `hp.directory` (case-insensitive collision checks + root validation)
   2. `hp.entry` (directory active checks, `name.filter`, `restrict_types`, checkout holder checks)
   3. `hp.version` (acquires `hp.entry` `FOR UPDATE` row lock, verifies caller checkout for `version >= 2`, attaches verified `hp.upload` spool via `_attach_to()` hard-link/copy into Odoo filestore and marks upload `state = 'used'`)
   4. `hp.version.property` (created with `sudo()` tied to versions created in this commit)
   5. `hp.version.relationship` (links `parent_ids`/`child_ids` using `windows_complete_name` exact match or path fallback; handles new version IDs mapped during the commit)
5. **Cleanup**: Stale/unused uploads expire after `UPLOAD_LIFETIME = 1 day` via scheduled cron `ir_cron_hp_upload_gc` (`hp.upload._gc_uploads()`, daily, using `FOR UPDATE SKIP LOCKED`) or manual admin call to `hp.version.cleanup_filestore()`.

### Download Flow (`DownloadOperations` -> `hp.version.read_contents`)
- Client calls `hp.version.read_contents(version_id, offset=0, length=4 MiB..8 MiB)` (server clamps `length` to `MAX_CHUNK_BYTES = 8 MiB`), verifies SHA-1 checksum against the returned `checksum`, and persists partial progress in `DownloadResumeStore` for resumable downloads.

---

## 8. Client Release & Update Configuration (`hp.settings`)

Seeded in `Odoo/addons/hackpdm/data/hp_settings_data.xml` (`noupdate="1"`) and checked on login (`ClientUpdate.cs` / `UpdatePolicyLogic.cs`) + updated by CI (`Odoo/deploy/publish_client_release.py`):

| `hp.settings` Key | Type | Default (`hp_settings_data.xml`) | Purpose |
|---|---|---|---|
| `restrict_properties` | `bool` | `True` | Controls whether only predefined `hp.property` keys are allowed. |
| `restrict_types` | `bool` | `True` | Enforces `hp.type` matching when creating `hp.entry` records. |
| `client_version` | `char` | `>=1.1.0, <2.0.0` | Allowed desktop client semver range (`UpdatePolicyLogic`). |
| `client_latest_version` | `char` | `""` | Latest available version string (e.g. `1.2.3`) published by release rollout. |
| `client_download_url` | `char` | `""` | Installer download location (`https://` URL or UNC network share path `\\server\share\...` for `publish_client_release.py`; `ClientUpdate.cs` also supports `http://`/`file://`). |
| `client_download_sha256` | `char` | `""` | Expected SHA-256 hex digest verified by `HackUpdater` before running the installer. |

`publish_client_release.py` (`Odoo/deploy/publish_client_release.py`) updates `client_version`, `client_latest_version`, `client_download_url`, and `client_download_sha256` via Odoo XML-RPC (`/xmlrpc/2/common` + `/xmlrpc/2/object`) using environment variables `ODOO_URL`, `ODOO_DB`, `ODOO_USER`, `ODOO_PASSWORD` and positional arguments `<version> <download_url> <sha256>` (plus optional `--latest-version`). `ClientUpdate.cs` can also query GitHub Releases when configured.

---

## 9. Error, Concurrency & Retry Behavior

- **Odoo exceptions**:
  - `AccessError` — returned over JSON-RPC as an Odoo Server Error when RBAC (`ir.model.access.csv`), `ir.rule`, `hp_guard` domain/field/traversal checks, admin-only guards (`permanent_delete`, `cleanup_filestore`, `reviewer_decision`, metadata CRUD), or `hp.version.property` write protections fail.
  - `ValidationError` / `UserError` — returned for invalid IDs, illegal filenames (`check_name`), disallowed extensions (`restrict_types`), name filter matches, checkout conflicts, immutable `hp.version` field edits, or stale upload offsets/checksums.
- **PostgreSQL concurrency / lock errors**:
  - `hp.version.create` and `hp.pdm.commit.start_commit` explicitly re-raise `psycopg2.OperationalError` codes `40001` (`serialization_failure`), `40P01` (`deadlock_detected`), and `55P03` (`lock_not_available`) instead of swallowing them into `commit.errored`, allowing Odoo workers and `OdooRpc` clients to retry cleanly.
- **Commit failure recording**:
  - Business/validation errors inside `hp.pdm.commit.start_commit` roll back to the savepoint, mark `committed = False`, `errored = True`, `commit_finished_at = now()`, `message_exception = <error>`, and return `False`.
- **Client transport retries (`OdooRpc.cs`)**:
  - Retries transient HTTP / socket / timeout errors and Odoo `40001` serialization failures on safe/idempotent RPC calls while mapping faults into `Result<T>`.
