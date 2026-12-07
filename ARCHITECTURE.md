# HackPDM (`wyrmpdm`) Architecture

High-level production architecture for the HackPDM desktop client, pure `.NET 10` core engine, Odoo 16.0 `hackpdm` server addon, and supporting tools. For a complete file-by-file catalog of **names, purposes, responsibilities, callers, and callees**, see [`CODEBASE_MAP.md`](CODEBASE_MAP.md).

---

## 1. System Topology & Solution Layout

```text
wyrmpdm/
├── Src/
│   ├── HackPDM.Core/         # Pure .NET 10 domain, Odoo JSON-RPC, PDM engine, SolidWorks, Graph, Credentials, Updater, Automation
│   ├── HackPDM/              # Uno Platform (net10.0-desktop) & WinUI 3 (net10.0-windows10.0.26100.0) desktop client
│   ├── HackPDM.SmokeTests/   # In-process smoke runner compiled into HackPDM when -p:EnableSmokeTests=true
│   └── HackPDM.Tests/        # xUnit suite (Core, Graph, Automation, live [OdooFact] tests, + LinkedClient\ pure-C# UI policies)
├── Odoo/
│   ├── addons/hackpdm/       # Production Odoo 16.0.1.2.0 server addon (models, RBAC, guards, cron, migrations)
│   ├── addons/hackpdm_test/  # Test-only addon helpers (NEVER deploy to production)
│   ├── deploy/               # Docker Compose prod stack, Caddy/nginx configs, backup/restore/healthcheck, release publisher
│   ├── config/               # Production odoo.conf.example
│   └── ci/                   # CI Odoo 16.0 image (Dockerfile) and smoke data seeder
├── tools/
│   ├── WyrmpdmSync/          # `wyrmpdm-sync` bidirectional Penpot <-> XAML/ThemePresets sync CLI
│   └── WyrmpdmSync.Tests/    # xUnit tests for WyrmpdmSync
├── tests/e2e/                # Opaque-box Python 3.12 stdlib E2E test harness (Odoo security + Desktop UI/PDM/perf)
├── installer/                # Windows Inno Setup 6.3+ script (HackPDM.iss)
└── packaging/linux/          # Linux .desktop entry and installer script
```

```mermaid
flowchart LR
    UI["Desktop Client<br/>Src/HackPDM (Uno Skia / WinUI 3)"] -->|"AppComposition / Services"| Core["Core Engine<br/>Src/HackPDM.Core (.NET 10)"]
    Core -->|"HTTPS JSON-RPC (/jsonrpc)"| Proxy["TLS Reverse Proxy<br/>Caddy / nginx"]
    Proxy -->|"127.0.0.1:8069"| Odoo["Odoo 16.0 Server<br/>Odoo/addons/hackpdm"]
    Odoo --> PG[("PostgreSQL 15<br/>Metadata & ACLs")]
    Odoo --> FS[("Odoo Filestore<br/>Attachments & Upload Spools")]
    Core <-->|"OS Keychain / DPAPI"| Creds["Credential Stores<br/>Win32 / SecretService / Keychain"]
    Core <-->|"SwFileReader / SWDocMgr COM"| CAD["Local Vault (PWA)<br/>& SolidWorks Files"]
    UI <-->|"NDJSON Pipe / Unix Socket"| Auto["Automation Bridge<br/>& MCP Clients"]
    UI -->|"HTTPS + SHA-256"| Updates["GitHub Releases<br/>or Internal Share"]
```

### Dependency Direction & Testability Contract
1. **`HackPDM.Core`** targets `net10.0` with **zero UI dependencies** (no `Microsoft.UI.Xaml`, Uno, or `CommunityToolkit.Mvvm`). All RPC transport, hashing, local file watching, PDM state transitions, SolidWorks compound-file parsing, credential management, Sugiyama graph layout, and the automation bridge server run headlessly and are unit-tested directly in `HackPDM.Tests`.
2. **`HackPDM`** references `HackPDM.Core` and wires singleton/factory services in [`AppComposition`](Src/HackPDM/AppComposition.cs). Every feature area follows a strict three-tier split:
   - **Pure-C# Policy/Logic (`LinkedClient`)** — `24` WinUI-free modules (`*Policy.cs`, `*Logic.cs`, `AppSettingsBackend.cs`, `DirectoryTreePlan.cs`, `LogDrainBuffer.cs`, `TransferProgressModel.cs`, `ViewModelDiscoveryPolicy.cs`) compiled directly into `Src/HackPDM.Tests/HackPDM.Tests.csproj` via `<Compile Include="..\HackPDM\..." Link="LinkedClient\..." />` so UI state machines, layout math, and validation are unit-tested without launching WinUI.
   - **MVVM ViewModels (`*ViewModel.cs`)** — `ObservableObject` state, `[RelayCommand]` entry points, and cancellation via `CtsHelper`.
   - **UI Controllers & Views (`*Controller.cs`, `*Manager.cs`, `*Overlay.cs`, `*.xaml.cs`)** — WinUI visual tree management, splitter/docking orchestration, dispatcher-sliced rendering, and modal dialogs.

---

## 2. Subsystem Architecture

### Desktop Client (`Src/HackPDM/`)
- **Entry & Lifecycle (`Platforms/Desktop/Program.cs`, `App.xaml.cs`, `AppComposition.cs`, `MainWindow.xaml.cs`):**
  - On non-Windows desktop (`#if !WINDOWS`), `Program.Main` configures `HACKPDM_X11_RENDERER` (defaulting to `software` to avoid GPU/driver crashes in Uno 6.7; supports `opengl` and `vulkan`) and boots `UnoPlatformHostBuilder`.
  - `HackApp` registers crash handlers (`HackLogger.WriteCrashDump`), applies startup Material theme resources, starts async settings preload (`AppSettingsStore.StartPreload`), opens `MainWindow` immediately before awaiting config preload, mounts `HomeView`, initializes `AutomationHost`, and optionally runs `SmokeTestRunner` (`-p:EnableSmokeTests=true`).
  - Shutdown (`MainWindow_Closing`, `Window_Closed`, `ShutdownForUpdateAsync`) cancels/cleans up active commits safely, captures window/workspace presets, flushes `UIStorage` and `HackLogger`, disposes `LocalFileWatcher`, and tears down `AutomationHost` asynchronously without blocking the UI thread.
- **File Manager (`Src/HackPDM/FileManager/`):** `HackFileManagerView` and `HackFileManagerViewModel` delegate to focused SRP modules:
  - *Pure `LinkedClient` policies:* `DirectoryTreePlan`, `WatcherBatchPolicy`, `EntryListPresentationLogic`, `FileManagerActionPolicy`, `WorkspaceLayoutPolicy`, `EntryColumnLayoutPolicy`, `SelectionRangePlanner`, `FolderBadgePolicy`.
  - *UI coordinators:* `WorkspaceLayoutManager`, `EntryListColumnManager`, `GroupedEntryListController`, `DirectoryTreeViewController`, `FolderChangeBadgeOverlay`, `FileWatcherCoordinator`, `EntryDetailTabController`, `EntryPreviewController`, `PreviewPipController`, and `FileManagerPdmCommandHandler`.
- **Status, Search, Graph, Login, Settings & Themes:**
  - `Status/`: `LogDrainBuffer` (sequence-ordered dual queue coalescing `PROCESSING` bursts to `<= 10` items), `TransferProgressModel` (operation-token-isolated progress, EMA ETA, Mbps, and `BeginOuterScope`/`EndOuterScope` auto-close gating), `StatusWindowReporter` (`IOperationReporter`), `StatusDialogViewModel`, `StatusDialogView`, and `StatusHoverPopupController`.
  - `Search/`: `SearchQueryLogic` (`LinkedClient`), `SearchOdooViewModel`, `SearchOdooView` (survives dock/detach reparenting without cancelling active searches).
  - `Graph/`: `GraphViewLogic` (`LinkedClient`), `DependencyGraphViewModel`, `DependencyGraphView`, `NodeGraphView` (background rasterized links via `LinkRaster` and viewport overview rendering above `MaxDetailedNodes`).
  - `Login/` & `Settings/`: `ProfileManagerViewModel`, `ProfileStatusLogic`, `HackUpdater`, `UpdatePolicyLogic`, `ConfigurationView`, `OdooSettingsViewModel`/`OdooSettingsLogic`, `HackSettingsViewModel`/`HackSettingsLogic`, `OdooFileTypeManagerViewModel`/`OdooFileTypeLogic`, `StatusSettingsViewModel`, `AboutUpdatesViewModel`, `AccessibilitySettingsView`, `ApplicationSettingsView`.
  - `Themes/` & `Common/`: `ThemeService`, `ThemeLogic`, `ThemeEditorViewModel`, `AppSettingsStore`, `UiDispatcher`, `DialogService`, `WindowHelper`, `WindowPresetService`, `WindowStateTracker`, `X11WindowInterop`, `TreeData`, `TreeBranchGuides`, `EntryTableView`.

### Core Library (`Src/HackPDM.Core/`)
- **Odoo JSON-RPC (`HackPDM.Core.Odoo`):**
  - `OdooEndpoint` normalizes host/port/scheme and enforces HTTPS for all non-loopback servers (`InsecureReason` blocks plain HTTP unless explicitly overridden).
  - `OdooRpc`, `JsonRpc`, and `OdooTransport` dispatch `/jsonrpc` (`common.login` / `authenticate` and `object.execute_kw`) with cancellation, timeouts, and structured `Result<T>` error handling.
  - `OdooDefaults` maintains session-scoped lookup caches (`HpTypes`, `HpCategories`, `HpProperties`, `HpEntryNameFilters`, `HpSettings`, `MyNode`, `HpDirectoryRoot`) and typed `HpRecord<TSelf>` models (`HpDirectory`, `HpEntry`, `HpVersion`, `HpVersionProperty`, `HpPDMCommit`, `HpNode`, `HpCategory`, `HpType`, `HpProperty`, `HpSettings`, `HpUser`).
- **PDM Engine (`HackPDM.Core.Pdm` & `HackPDM.Core.Services`):**
  - `PwaPaths` translates between local OS paths, Odoo directory paths (`root / ...`), and Windows-style complete names (`root\...`), enforcing segment-level symlink/`ReparsePoint` containment strictly below the canonicalized vault root (`IsInside`, `ResolveVaultPath`).
  - `DirectoryNode` merges local vault folders and remote `hp.directory` records; `EntryStatusResolver` resolves `FileStatus` (`Ok`, `Cm`, `Co`, `Lm`, `Nv`, `Lo`, `Ro`, `If`, `Ft`, `Dt`, `Ds`); `LocalFileWatcher` debounces filesystem changes into batched deltas.
  - `PdmWorkflowService` (partial classes `.Checkout`, `.Commit`, `.Delete`, `.Download`) and `PdmDependencyQueries` orchestrate `CheckoutOperations`, `CommitOperations`/`CommitStaging`, `DownloadOperations`/`DownloadResumeStore` (with resumable download persistence and `ContentTransfer` adaptive chunk sizing), and `DeleteOperations`.
- **SolidWorks Reader (`HackPDM.Core.SolidWorks`):**
  - `ISwDocumentReader` is implemented by `SwFileReader` (pure-C# compound-file/OLE stream reader parsing `ConfigHeaderReader`, `OlePropertySet`, `SwStreamStore` cross-platform) and `SWDocMgr` (Windows COM interop via `SolidWorks.Interop.swdocumentmgr.dll`).
  - `DependencyScanner` and `SwReferenceResolver` recursively collect referenced parts/assemblies/drawings during Commit, Check Out, and Get Latest.
- **Dependency Graph (`HackPDM.Core.Graph`):**
  - `DependencyGraphLoader` invokes Odoo's `hp.entry.dependency_graph` RPC and builds `DependencyGraph`.
  - Layered Sugiyama layout pipeline: `GraphLayout` -> `GraphLayerAssigner` -> `GraphCrossingMinimizer` -> `GraphCoordinateAssigner` -> `GraphEdgeRouter`, rendered via `LinkPath` / `LinkRaster` and `GraphTheme`.
- **Credential Stores (`HackPDM.Core.Credentials`):**
  - `CrossPlatformCredentialManager` selects the platform `ICredentialStore`: `WindowsCredentialStore` (Win32 Credential Manager), `SecretServiceStore` (Linux `libsecret`), or `MacKeychainStore` (macOS Keychain).
  - When `HACKPDM_CREDENTIAL_STORE=file` or no keychain is reachable, credentials use a user-only fallback file (`~/.hackpdm/credentials.dat` or `$HACKPDM_CONFIG_DIR/credentials.dat`), protected by Windows DPAPI + user-only DACL on Windows or `0600` permissions on Unix.
- **Configuration, Logging, Updater & Automation (`HackPDM.Core.Configuration`, `.Pdm`, `.Automation`):**
  - `AppDataPaths` (`HACKPDM_CONFIG_DIR`, `HACKPDM_DATA_DIR`), `JsonFileSettingsProvider` (cross-process gate, atomic temp-file swap, `.unreadable-*` backup protection), and `HackLogger` (unbounded channel writer, 10 MiB rolling rotation, `crash-*.log` dumps, and `LogRedactor` for credentials and large base64 payloads).
  - `ClientUpdate` validates `client_version` ranges, streams downloads while hashing SHA-256 incrementally (deleting on mismatch), and queries GitHub Releases (`moonxbears/wyrmpdm`) as fallback.
  - `AutomationBridgeServer` + `AutomationRegistry` + `AutomationEventHub` + `CoreAutomationCommands*` + off-UI-thread `PngEncoder` expose the local NDJSON JSON-RPC 2.0 automation surface (paired with `Src/HackPDM/Automation/AutomationHost`, `UiAutomationCommands*`, `UiInspector*`, `ViewModelAutomation`). See [`docs/AUTOMATION.md`](docs/AUTOMATION.md).

### Odoo 16.0 Backend (`Odoo/addons/hackpdm/`)
- **Core Vault & Metadata Models:**
  - `hp.directory` (`hp_directory.py`): Hierarchical `_parent_store` tree with case-insensitive `(parent_id, lower(name))` unique index (`hp_directory_parent_name_ci_uniq`), Windows-safe segment validation, recursive soft-delete cascade, and `last_available_directory` / `get_children_directories_by_id` RPCs.
  - `hp.entry` (`hp_entry.py`) & `hp.entry.name.filter`: Logical file entries with functional case-insensitive index `hp_entry_windows_complete_name_ci_idx`, `latest_version_id`, checkout fields delegated to latest version, `hp.entry.name.filter` regex enforcement, cycle-safe `_has_deleted_directory()` guard, and admin-only `permanent_delete()`.
  - `hp.version` (`hp_version.py`): Immutable file snapshots (`_IMMUTABLE_VERSION_FIELDS` protects `entry_id`, `file_contents`, `attachment_id`, `node_id`, `child_ids`, `parent_ids`, `version_property_ids`, `release_id`, `node_latest_ids`); `FOR UPDATE` locking + `write_date` touch serializes concurrent first-version creates; validates preview images (`<= 4 MiB`, PNG/JPEG/GIF/BMP/WebP magic bytes); handles `checkout_entry`, dependency traversal (`get_recursive_dependency*`), and admin `cleanup_filestore()`.
  - `hp.entry.dependency_graph` (`hp_dependency_graph.py`): `_inherit = "hp.entry"` exposing `@api.model def dependency_graph(entry_ids, direction, max_depth=50, max_nodes=2000)` with level-interleaved bidirectional traversal.
  - `hp.property` & `hp.version.property`, `hp.category` & `hp.category.property`, `hp.type`, `hp.node`, `hp.settings`, `hp.release`, `hp.release.version.rel`, `hp.release.review` (`reviewer_decision()`).
- **RBAC & Security Guards (`security/`, `models/hp_guard.py`, `models/res_users.py`):**
  - Cumulative groups in `hackpdm_groups.xml`: `group_pdm_viewer` -> `group_pdm_user` -> `group_pdm_admin` (implied by `base.group_system`).
  - Record rules in `hackpdm_rules.xml` isolate `hp.record.staged`, `hp.upload`, and `hp.pdm.commit` rows to their owner for non-admins.
  - `hp.domain.guard` (inherited by all `hp.*` models via `hp.common.model` or directly) + `ResUsersDomainGuard` (`res.users`) enforce `check_field_path`, `check_domain`, `check_order_spec`, and `check_read_group_args` across `_search`, `read_group`, `_read_group_raw`, `_name_search`, `smart_read`, `fast_read`, `related_browse`, and cross-user `res.users.read()`.
- **Staged Uploads, Commits, Cron & Migrations:**
  - `hp.upload` (`hp_upload.py`): Streams chunks up to `MAX_CHUNK_BYTES = 8 MiB` into `<filestore>/hackpdm_uploads/<id>-<token>` (`MAX_FILE_BYTES = 2^31 - 1`), verifies size + SHA-1 in `upload_finish`, locks rows `FOR UPDATE` in `_committable`, and defers spool removal to `cr.postcommit` (`_remove_file_if_used`) so savepoint rollbacks never delete active spools.
  - `hp.pdm.commit` + `hp.record.staged`: Stages vault creations (`_STAGEABLE`), validates `commit_id == committing_id` and `restrict_properties`, re-raises transient PostgreSQL serialization/deadlock `OperationalError`s (`40001`, `40P01`, `55P03`) for Odoo retry, and finalizes versions atomically.
  - Cron & Hooks: `__init__.py` `post_init_hook` seeds the root `hp.directory`; `data/hp_upload_cron.xml` runs `hp.upload._gc_uploads()` daily (`FOR UPDATE SKIP LOCKED` + post-commit unlink); `migrations/16.0.1.1.0` and `16.0.1.2.0` handle checkout-column and RBAC upgrades.

### Design Sync Tool (`tools/WyrmpdmSync/`)
- `wyrmpdm-sync` is a `.NET 10` CLI tool (`Tools/WyrmpdmSync/Program.cs`) sharing `HackPDM.Core` (`ThemePresets.cs`) that keeps the Penpot design file (`design/penpot-sync.json`) and codebase (`ThemePresets.cs`, `Styles/HackControls.xaml`, and `pp:Id`-annotated views) synchronized using Penpot's native Transit protocol (`Penpot/Transit.cs`, `TransitWriter.cs`) and three-way merge (`Sync/ThreeWay.cs`).
- Root [`docker-compose.yaml`](docker-compose.yaml) defines an optional local **Penpot 2.18** stack (`penpot-frontend` on port `9001`, `penpot-backend`, `penpot-mcp`, `penpot-postgres`, `penpot-valkey`), independent of the production Odoo stack in `Odoo/deploy/docker-compose.prod.yml`. See [`design/README.md`](design/README.md).

---

## 3. Core Execution Flows

1. **Startup, Login & Version Gate:**
   `App.OnLaunched` -> `AppSettingsStore.EnsureLoadedAsync` -> `ProfileManagerViewModel.LoginAsync` -> `LoginSession` authenticates over `OdooRpc` -> `OdooDefaults` warms types/categories/properties/filters/`hp.settings` -> `HackUpdater.EnsureUpdatedAsync` enforces `hp.settings.client_version` and prompts for `client_latest_version` (verifying SHA-256 via `ClientUpdate.DownloadInstallerAsync` before launching).
2. **Vault Browse & Status Resolution:**
   `HackFileManagerViewModel` -> `DirectoryTreeService` merges remote `hp.directory` tree with local vault directories -> `DirectoryTreePlan` builds immutable snapshots off the UI thread -> `EntryListService` loads remote `hp.entry`/`hp.version` + local `HackFile`s -> `EntryStatusResolver` computes `FileStatus` -> `FileWatcherCoordinator` + `WatcherBatchPolicy` incrementally update rows and folder badges on disk edits.
3. **Check Out & Undo Check Out:**
   `FileManagerPdmCommandHandler` -> `PdmWorkflowService.PlanCheckoutAsync` checks local modifications (and optional dependencies) -> `CheckoutOperations` invokes `hp.version.checkout_entry` (or un-checkout) -> local file read-only attributes update accordingly (default undo preserves writable local edits unless `revert_local_changes` is requested).
4. **Commit (Staged + Chunked Upload):**
   `PdmWorkflowService.CommitAsync` collects selected/modified files -> `DependencyScanner` + `ISwDocumentReader` (`SwFileReader` / `SWDocMgr`) extract SolidWorks references, custom properties, and thumbnails -> large/binary files stream via `hp.upload` (`upload_begin` / `upload_chunk` / `upload_finish`) -> `CommitOperations` stages `hp.record.staged` rows -> `hp.pdm.commit.start_commit` creates immutable `hp.version`s, links attachments/properties/dependencies, releases checkouts, and marks local files read-only.
5. **Get Latest & Resumable Download:**
   `PdmWorkflowService.GetLatestAsync` / `DownloadVersionsAsync` resolves transitive dependencies via `PdmDependencyQueries`, persists progress in `DownloadResumeStore` (when `PersistDownloadResume` is enabled), fetches contents in `ContentTransfer`-sized batches, verifies SHA-1 checksums, writes safely inside `PwaPaths.Vault` via `LocalFileWriter` (blocking symlinks/escapes), and marks files read-only (unless checked out to the current user).
6. **Dependency Graph:**
   `DependencyGraphViewModel` -> `DependencyGraphLoader` calls `hp.entry.dependency_graph` -> `GraphLayout` computes layers/crossings/coordinates/routes off the UI thread -> `NodeGraphView` renders `LinkRaster` links and virtualized/overview node cards.
7. **Automation Bridge:**
   When `HACKPDM_AUTOMATION=1` (or `AutomationBridgeEnabled`), `AutomationHost` starts `AutomationBridgeServer` on a `CurrentUserOnly` Named Pipe / Unix domain socket, writes `0600` discovery metadata to `<AppDataPaths.Data>/automation/bridge-<pid>.json`, authenticates clients via `initialize`, enforces `AutomationOptions` (`ReadOnly`, `NoDestructive`, `Deny`), and dispatches `87` registered core and UI commands.

---

## 4. Threading, Performance & Platform Constraints

- **No blocking I/O on the UI thread:** Directory scans, `DirectoryNode` mutations (guarded by `_treeLock`), `DirectoryTreePlan`, `LocalFileWatcher.Watch`, `PngEncoder.FromBgra`, `OdooFileTypeManagerViewModel.LoadFromCacheAsync`, and `GraphLayout` execute off the UI thread via `Task.Run`.
- **Time-sliced UI work (`<= 8ms` frame budget):** `DirectoryTreeBuilder.BuildSlicedAsync`, `TreeBranchGuides`, `EntryTableView.DrainCellRepairs`, and `HackFileManagerViewModel.LoadEntriesAsync` yield via `UiDispatcher.YieldAsync` / `YieldSliceAsync` between small batches so user input and E2E responsiveness probes remain under `< 250ms` stall budgets.
- **Dispatcher & Settings Concurrency:** ViewModels marshal updates through `UiDispatcher.RunOrPost` (resolving to `InlineUiDispatcher` in headless tests). Layout, splitter, and column edits coalesce through trailing timers (`~300ms`) in `AppSettingsBackend` and flush atomically via monotonic sequence guards on deactivate/shutdown.
- **Platform Differences:**
  - `SWDocMgr` COM interop and `ListViewBase.SelectRange(ItemIndexRange)` (`GroupedEntryListController`) are `#if WINDOWS` only; Uno Desktop (`net10.0-desktop`) uses `SwFileReader` and `Items` batch selection fallback.
  - Linux desktop defaults to software rendering (`HACKPDM_X11_RENDERER=software`) to avoid Uno 6.7 / NVIDIA Vulkan and GLX crashes; `X11WindowInterop` synchronizes child render surface sizing with top-level X11 windows.
