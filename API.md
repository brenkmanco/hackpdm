# HackPDM API & Data Model Reference

Current reference for `HackPDM.Core` (`.NET 10`), client service/policy contracts (`Src/HackPDM/`), and the Odoo `hackpdm` addon (`16.0.1.2.0`, `Odoo/addons/hackpdm/`).

---

## 1. Odoo RPC & Model Layer (`HackPDM.Core.Odoo`)

### Transport & Session
- `OdooEndpoint` — holds target URL, database, username, and timeout settings.
- `OdooRpc` / `JsonRpc` — JSON-RPC client for Odoo `/jsonrpc` (`authenticate`, `execute_kw`, model RPC dispatch, cancellation & timeout support, and `Result<T>` error mapping).
- `OdooDefaults` — session-scoped lookup cache (`OdooLookupCache`), user/node resolution, file-type & category maps (`ExtToType`, `ExtToCat`, `NameToCategory`), and searchable property lookup (`IdToProp`).
- `OdooDomain` — fluent domain builder for Odoo `search` / `search_read` predicates.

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
  - `HpPDMCommit` (`hp.pdm.commit`) — atomic commit transaction header (`commit_message`, version staging/confirmation RPCs).
  - Lookup/support models in `HpLookupModels.cs`: `HpCategory` (`hp.category`), `HpEntryNameFilter` (`hp.entry.name.filter`), `HpNode` (`hp.node`), `HpProperty` (`hp.property`), `HpSettings` (`hp.settings`), `HpType` (`hp.type`), `HpUser` (`res.users`).

---

## 2. PDM Domain & Path Utilities (`HackPDM.Core.Pdm`)

- `PwaPaths` — converts between local vault paths (`PwaPaths.Vault`), server names (`root\dir\file`), and server directory paths (`root / dir / sub`), using platform-aware `PwaPaths.PathComparer` / `PathComparison` and path-traversal guards.
- `DirectoryNode` — merged local + remote directory tree node (`Name`, `DirectoryId`, `ExistsLocally`, `IsRemote`, `Children`, `FindBySegments`, `EnsureLocalPath`, `MarkLocalDeleted`, `Filter`, `CountRecursive`).
- `DirectoryRef` — immutable UI-free folder selection record (`Name`, `DirectoryId`, `TreePath`, `IsRemoteOnly`).
- `HackFile` — local file wrapper (path, relative name, extension, SHA-1 checksum, size, timestamps).
- `EntryStatusResolver` — computes `FileStatus` (`Ok`, `Lo`, `Ro`, `Lm`, `Cm`, `Nv`, `Co`, `Dt`, `If`, `Ft`).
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
  - `DependencyGraphLoader` — invokes Odoo `hp.entry.dependency_graph` and builds `DependencyGraph`.
  - `GraphLayerAssigner`, `GraphCrossingMinimizer`, `GraphCoordinateAssigner`, `GraphEdgeRouter`, `GraphFilter`, `GraphLayout`, `LinkRaster` — layered Sugiyama-style layout and edge routing.
- `HackPDM.Core.Configuration` & `HackPDM.Core.Credentials`:
  - `HackDefaults`, `AppSettings`, `UiSettings` (`UIStorage` JSON persistence + `WorkspaceLayoutSettings`, `OdooEntryColumnID`).
  - `CrossPlatformCredentialManager` (`WindowsCredentialStore`, `MacKeychainStore`, `SecretServiceStore`).
- `HackPDM.Core.Automation`:
  - `AutomationBridgeServer`, `AutomationRegistry`, `CoreAutomationCommands` — headless & UI automation command/event bridge (paired with `Src/HackPDM/Automation/UiAutomationCommands*.cs`).

---

## 5. Odoo `hackpdm` Addon Models & Key RPCs (`Odoo/addons/hackpdm/`)

Module manifest: `name: 'hackpdm'`, `version: '16.0.1.2.0'`, `depends: ['base']`.

- **Core PDM models (`models/`)**:
  - `hp.directory` (`hp_directory.py`) — directory hierarchy with `last_available_directory` and `get_children_directories_by_id`.
  - `hp.entry` (`hp_entry.py`) — logical file entries with `checkout_*` related fields, `latest_version_id`, and `hp.entry.name.filter`.
  - `hp.version` (`hp_version.py`) — immutable file revisions storing attachment, checksum, `file_modify_stamp`, and many2many parent/child assembly links (`parent_ids`, `child_ids`).
  - `hp.entry.dependency_graph` (`hp_dependency_graph.py`, `_inherit = "hp.entry"`) — exposes `@api.model def dependency_graph(self, entry_ids, direction="children"|"parents"|"both", max_depth=50, max_nodes=2000)` returning `{roots, nodes, edges, truncated}`.
  - `hp.pdm.commit` (`hp_pdm_commit.py`) — commit staging & finalization.
  - `hp.property` (`hp_property.py`), `hp.version.property` — metadata keys (`prop_type`: `text`, `number`, `yesno`, `date`) and version values.
  - `hp.category`, `hp.type`, `hp.node`, `hp.settings`, `hp.guard`, `hp.release`, `hp.release.review`, `hp.record.staged`, `hp.upload`, `res.users`.
