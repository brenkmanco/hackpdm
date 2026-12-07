# WyrmPDM / HackPDM Codebase Map

> Authoritative architectural reference mapping every source, configuration, script, workflow, documentation, and test file across the WyrmPDM / HackPDM repository—documenting **Name**, **Purpose**, **Responsibilities**, **Callers**, and **Callees**.

---

## Table of Contents

1. [High-Level System Overview ("What Happens Where")](#1-high-level-system-overview-what-happens-where)
   - [Subsystem Boundary Table](#subsystem-boundary-table)
   - [System Architecture Diagram](#system-architecture-diagram)
2. [Key End-to-End Execution Flows](#2-key-end-to-end-execution-flows)
   - [2.1 App Startup & Login](#21-app-startup--login)
   - [2.2 Vault Browse & File Status Resolution](#22-vault-browse--file-status-resolution)
   - [2.3 Checkout & Un-checkout](#23-checkout--un-checkout)
   - [2.4 Commit / Staged Upload](#24-commit--staged-upload)
   - [2.5 Get Latest / Resumable Download](#25-get-latest--resumable-download)
   - [2.6 Delete & Restore](#26-delete--restore)
   - [2.7 Dependency Graph Load & Layout](#27-dependency-graph-load--layout)
   - [2.8 Client Auto-Update](#28-client-auto-update)
   - [2.9 Automation Bridge RPC](#29-automation-bridge-rpc)
   - [2.10 Penpot Design Sync](#210-penpot-design-sync)
3. [Desktop Client (`Src/HackPDM`)](#3-desktop-client-srchackpdm)
   - [3.1 Entry, Composition, Project & Manifests](#31-entry-composition-project--manifests)
   - [3.2 Shell (`Src/HackPDM/Shell/`)](#32-shell-srchackpdmshell)
   - [3.3 File Manager (`Src/HackPDM/FileManager/`)](#33-file-manager-srchackpdmfilemanager)
   - [3.4 Login & Updates (`Src/HackPDM/Login/`)](#34-login--updates-srchackpdmlogin)
   - [3.5 Search (`Src/HackPDM/Search/`)](#35-search-srchackpdmsearch)
   - [3.6 Dependency Graph UI (`Src/HackPDM/Graph/`)](#36-dependency-graph-ui-srchackpdmgraph)
   - [3.7 Settings (`Src/HackPDM/Settings/`)](#37-settings-srchackpdmsettings)
   - [3.8 Status & Progress (`Src/HackPDM/Status/`)](#38-status--progress-srchackpdmstatus)
   - [3.9 Themes (`Src/HackPDM/Themes/`)](#39-themes-srchackpdmthemes)
   - [3.10 UI Automation (`Src/HackPDM/Automation/`)](#310-ui-automation-srchackpdmautomation)
   - [3.11 Common UI Infrastructure (`Src/HackPDM/Common/`)](#311-common-ui-infrastructure-srchackpdmcommon)
   - [3.12 Styles & Bundled Assets (`Src/HackPDM/Styles/`, `Src/HackPDM/Assets/`)](#312-styles--bundled-assets-srchackpdmstyles-srchackpdmassets)
4. [Core Library (`Src/HackPDM.Core`)](#4-core-library-srchackpdmcore)
   - [4.1 Project Definition & Native Interop](#41-project-definition--native-interop)
   - [4.2 Core Automation (`Src/HackPDM.Core/Automation/`)](#42-core-automation-srchackpdmcoreautomation)
   - [4.3 Configuration & Logging (`Src/HackPDM.Core/Configuration/`)](#43-configuration--logging-srchackpdmcoreconfiguration)
   - [4.4 Cross-Platform Credentials (`Src/HackPDM.Core/Credentials/`)](#44-cross-platform-credentials-srchackpdmcorecredentials)
   - [4.5 Dependency Graph Engine (`Src/HackPDM.Core/Graph/`)](#45-dependency-graph-engine-srchackpdmcoregraph)
   - [4.6 Odoo Transport & Typed Models (`Src/HackPDM.Core/Odoo/`)](#46-odoo-transport--typed-models-srchackpdmcoreodoo)
   - [4.7 PDM Domain Engine (`Src/HackPDM.Core/Pdm/`)](#47-pdm-domain-engine-srchackpdmcorepdm)
   - [4.8 Application Services (`Src/HackPDM.Core/Services/`)](#48-application-services-srchackpdmcoreservices)
   - [4.9 SolidWorks Readers (`Src/HackPDM.Core/SolidWorks/`)](#49-solidworks-readers-srchackpdmcoresolidworks)
   - [4.10 Theming (`Src/HackPDM.Core/Theming/`)](#410-theming-srchackpdmcoretheming)
5. [Odoo 16.0 Backend (`Odoo/addons/hackpdm` & `Odoo/addons/hackpdm_test`)](#5-odoo-160-backend-odooaddonshackpdm--odooaddonshackpdm_test)
   - [5.1 Addon Bootstrap, Security, Views, Data & Migrations](#51-addon-bootstrap-security-views-data--migrations)
   - [5.2 Odoo Models (`Odoo/addons/hackpdm/models/`)](#52-odoo-models-odooaddonshackpdmmodels)
   - [5.3 Test-Only Addon (`Odoo/addons/hackpdm_test/`)](#53-test-only-addon-odooaddonshackpdm_test)
6. [Production Deployment, Packaging, Installer, CI/CD, Docs & Root Config](#6-production-deployment-packaging-installer-cicd-docs--root-config)
   - [6.1 Production Deployment, Reverse Proxies & Odoo Scripts (`Odoo/deploy/`, `Odoo/config/`, `Odoo/ci/`, `Odoo/*.sh`)](#61-production-deployment-reverse-proxies--odoo-scripts-odoodeploy-odooconfig-odooci-odoosh)
   - [6.2 Installer, Linux Packaging & GitHub Actions Workflows](#62-installer-linux-packaging--github-actions-workflows)
   - [6.3 Root Build, Workspace Config & Repository Documentation](#63-root-build-workspace-config--repository-documentation)
7. [Design Sync Tool (`tools/WyrmpdmSync` & `design/`)](#7-design-sync-tool-toolswyrmpdmsync--design)
   - [7.1 CLI, Penpot Client & Transit Codecs (`tools/WyrmpdmSync/Penpot/`)](#71-cli-penpot-client--transit-codecs-toolswyrmpdmsyncpenpot)
   - [7.2 Sync Engine & Design Manifest (`tools/WyrmpdmSync/Sync/`, `design/`)](#72-sync-engine--design-manifest-toolswyrmpdmsyncsync-design)
8. [Automated Test Suites](#8-automated-test-suites)
   - [8.1 Unit, Characterization, Compatibility, Client & Integration Tests (`Src/HackPDM.Tests/`)](#81-unit-characterization-compatibility-client--integration-tests-srchackpdmtests)
   - [8.2 Live Desktop Smoke Runner (`Src/HackPDM.SmokeTests/`)](#82-live-desktop-smoke-runner-srchackpdmsmoketests)
   - [8.3 Design Sync Tests (`tools/WyrmpdmSync.Tests/`)](#83-design-sync-tests-toolswyrmpdmsynctests)
   - [8.4 Odoo Server Unit & Security Tests (`Odoo/addons/hackpdm/tests/`)](#84-odoo-server-unit--security-tests-odooaddonshackpdmtests)
   - [8.5 End-to-End Docker, Security & Client Suites (`tests/e2e/`)](#85-end-to-end-docker-security--client-suites-testse2e)
9. [Cross-Layer Dependency Matrix](#9-cross-layer-dependency-matrix)
   - [9.1 Desktop Client (`Src/HackPDM`) ↔ Core Library (`Src/HackPDM.Core`) & OS APIs](#91-desktop-client-srchackpdm--core-library-srchackpdmcore--os-apis)
   - [9.2 Core Library & Tooling ↔ Odoo 16.0 Backend (`Odoo/addons/hackpdm`)](#92-core-library--tooling--odoo-160-backend-odooaddonshackpdm)
   - [9.3 Penpot Sync (`tools/WyrmpdmSync`) ↔ Core, UI & Penpot](#93-penpot-sync-toolswyrmpdmsync--core-ui--penpot)

---

## 1. High-Level System Overview ("What Happens Where")

WyrmPDM / HackPDM is a cross-platform engineering Product Data Management (PDM) suite built around an **Uno Platform (.NET 10 / WinUI 3 / Skia X11 / macOS)** desktop client (`Src/HackPDM`), a UI-agnostic **Core Engine** (`Src/HackPDM.Core`), and an **Odoo 16.0** server addon (`Odoo/addons/hackpdm`). Supporting sidecars handle CAD dependency/property extraction (SolidWorks Document Manager COM or cross-platform OLE2/ZIP binary parser), local IPC automation (`AutomationBridgeServer`), SHA-256-verified client updates, bidirectional Penpot UI/token sync (`tools/WyrmpdmSync`), container/reverse-proxy production deployment, installers, and multi-tier automated test suites.

### Subsystem Boundary Table

| Subsystem | Root Location | Primary Runtime / Stack | Core Responsibilities | Primary Upstream Callers | Primary Downstream Callees |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **Desktop UI Client** | `Src/HackPDM` | C# / .NET 10 (`Uno.Sdk` 6.7.30: WinUI 3 + Uno Skia Desktop) | Windowing, left-rail navigation shell, Material themes, File Manager, Dependency Graph canvas, Search, Profile/Login, Settings, Status/Progress drawer, UI automation hooks | OS launcher (`Program.Main` / WinUI `Main`), `AutomationHost` | `AppComposition`, `Src/HackPDM.Core` services/models, `UIStorage` / `AppSettingsStore` |
| **Core Engine** | `Src/HackPDM.Core` | C# / .NET 10 class library (`AllowUnsafeBlocks=true`) | Reflection-free Odoo JSON-RPC transport, PDM workflows (checkout, staged commit, resumable download, delete/restore), vault path/checksum/status resolution, local file watcher, Sugiyama graph layout + BGRA rasterizer, OS credential stores, redacted rolling logger | `Src/HackPDM`, `Src/HackPDM.Tests`, `Src/HackPDM.SmokeTests`, `tools/WyrmpdmSync` | Odoo `/jsonrpc` (`OdooRpc`), local vault filesystem (`PwaPaths`, `LocalFileWriter`), OS keyrings, `SolidWorks` readers |
| **Odoo 16.0 Backend** | `Odoo/addons/hackpdm` (+ `hackpdm_test`) | Python 3 / Odoo 16.0 ORM & PostgreSQL 15 | 17 `hp.*` domain models (`hp.entry`, `hp.version`, `hp.directory`, `hp.pdm.commit`, `hp.upload`, `hp.record.staged`, `hp.settings`, etc.), 3-tier RBAC groups/ACLs/rules, `hp.domain.guard` + `res.users` anti-oracle guards, `FOR UPDATE` commit serialization, chunked spool uploads, daily GC cron | `OdooRpc` from `HackPDM.Core`, Odoo web/cron, `tests/e2e`, `publish_client_release.py` | PostgreSQL, Odoo `ir.attachment` / filestore |
| **SolidWorks Reader** | `Src/HackPDM.Core/SolidWorks` | C# (.NET + Windows COM / cross-platform binary parser) | Extract SolidWorks custom properties, configurations, PNG thumbnails, and assembly/drawing references (Windows COM `SWDocMgr` or cross-platform OLE2/ZIP `SwFileReader`) | `CommitStaging`, `DependencyScanner`, `EntryDetailsService`, `SolidWorksUtil` | `SolidWorks.Interop.swdocumentmgr.dll` (Windows), `SwStreamStore` / `OlePropertySet` / `ConfigHeaderReader` |
| **Automation Bridge** | `Src/HackPDM.Core/Automation` & `Src/HackPDM/Automation` | Named pipe / Unix domain socket NDJSON-RPC 2.0 server | Exposes **87** commands (`4` built-ins + `51` `core.*` + `32` `ui.*`), live XAML visual-tree inspection/PNG capture, ViewModel reflection, bounded event stream, and in-process plugins behind `AutomationRegistry` policy | External E2E drivers (`tests/e2e/harness/client_driver.py`), local automation clients, unit tests | `AutomationRegistry`, `CoreAutomationCommands`, `UiAutomationCommands`, `UiInspector`, `ViewModelAutomation` |
| **Updater & Releases** | `Src/HackPDM/Login/HackUpdater.cs`, `Src/HackPDM.Core/Pdm/ClientUpdate.cs`, `Odoo/deploy/publish_client_release.py` | C# + Python 3 | Enforces `hp.settings` `client_version` compatibility, checks `client_latest_version` or GitHub Releases, downloads & SHA-256 verifies installers, publishes release metadata to Odoo | `ProfileManagerViewModel`, `AboutUpdatesViewModel`, CI release workflows | Odoo `hp.settings`, GitHub Releases API, OS installer launcher |
| **Penpot Design Sync** | `tools/WyrmpdmSync` + `design/` | C# CLI + Penpot Transit/JSON API | Bidirectional 3-way sync between Penpot design file and `ThemePresets.cs`, XAML styles (`HackControls.xaml`, `App.xaml`), and marked `pp:Id` XAML views via `design/penpot-sync.json` | Developers / designers via `wyrmpdm-sync` CLI | Penpot HTTPS API (`PenpotClient`), `HackPDM.Core.Theming`, `Src/HackPDM` XAML files |
| **Deploy, Packaging & CI** | `Odoo/deploy`, `Odoo/ci`, `Odoo/config`, `docker-compose.yaml`, `installer/`, `packaging/`, `.github/workflows/` | Docker Compose, Caddy/Nginx, Bash, Inno Setup 6.3+, GitHub Actions | Production container & bare-metal stacks, TLS reverse proxies, DB/filestore backup & restore, healthchecks, Windows Inno Setup & Linux desktop packaging, CI build/test/rollout | Operators, GitHub Actions events/tags | Docker/Odoo/Postgres services, `dotnet publish`, `ISCC.exe`, `publish_client_release.py` |
| **Automated Test Suites** | `Src/HackPDM.Tests`, `Src/HackPDM.SmokeTests`, `Odoo/addons/hackpdm/tests`, `tests/e2e`, `tools/WyrmpdmSync.Tests` | xUnit v2, Python `unittest` harness, Odoo `TransactionCase`, in-app smoke runner | Unit/characterization/linked-client/mock-Odoo/integration tests, Sync CLI tests, Odoo RBAC/attack/transfer tests, full ephemeral-Docker + live-client E2E & security suites | `dotnet test`, `odoo --test-tags /hackpdm`, `tests/e2e/run_e2e.py`, `--smoke` / `HACKPDM_SMOKE_TEST=1` | `HackPDM.Core`, `HackPDM`, `WyrmpdmSync`, ephemeral Odoo container, `AutomationBridgeServer` |

### System Architecture Diagram

```mermaid
flowchart LR
    User["Engineer / Operator"] --> UI["Desktop Client (Src/HackPDM)"]
    AutoClient["External Automation / E2E Driver"] <-->|"Named Pipe / UDS NDJSON-RPC"| Bridge["Automation Bridge (AutomationHost + AutomationBridgeServer)"]
    Bridge <--> UI
    Bridge --> Core

    UI -->|"AppComposition DI & ViewModels"| Core["Core Engine (Src/HackPDM.Core)"]
    Core -->|"SolidWorks COM / Cross-Platform OLE2+ZIP"| SW["SolidWorks Readers (SWDocMgr / SwFileReader)"]
    Core -->|"Vault I/O & FileSystemWatcher"| LocalFS["Local Vault Workspace (PwaPaths / LocalFileWriter)"]
    Core -->|"OS Keyring (Win32 / SecretService / Keychain)"| Creds["CrossPlatformCredentialManager"]
    Core -->|"HTTP/HTTPS POST /jsonrpc"| Odoo["Odoo 16.0 Backend (Odoo/addons/hackpdm)"]

    Odoo -->|"ORM + PostgreSQL 15"| PG["PostgreSQL + Odoo Filestore"]
    Odoo -->|"hp.settings client_version / download_url"| Updater["Client Updater (HackUpdater + ClientUpdate)"]
    Updater -->|"HTTPS + SHA-256 Verify"| Releases["GitHub Releases / Update Server"]

    SyncCLI["WyrmpdmSync CLI (tools/WyrmpdmSync)"] <-->|"Penpot Transit API"| Penpot["Penpot Design File"]
    SyncCLI <-->|"3-Way Sync (Tokens, Styles, Views)"| UI

    CI["CI/CD & Packaging (.github/workflows, installer/, packaging/)"] -->|"Builds & Publishes"| Releases
    CI -->|"publish_client_release.py (/xmlrpc/2)"| Odoo
    Deploy["Prod Stack (Odoo/deploy, Caddy/Nginx, Backup/Restore)"] --> Odoo
    Tests["Test Suites (xUnit, Odoo Tests, tests/e2e, SmokeTests)"] --> Core
    Tests --> Bridge
    Tests --> Odoo
```

---

## 2. Key End-to-End Execution Flows

### 2.1 App Startup & Login

1. **Host & Application Boot**:
   - On non-Windows desktop targets, `Program.Main` (`Src/HackPDM/Platforms/Desktop/Program.cs`) selects the X11 renderer (`software` default via `ConfigureX11Renderer`) and runs `HackApp` in `UnoPlatformHostBuilder`.
   - `HackApp` constructor (`Src/HackPDM/App.xaml.cs`) installs crash handlers (`RegisterCrashHandlers`), resolves startup theme via `ThemeService.StartupTheme`, applies startup XAML resources (`ThemeService.ApplyStartupResources`), and starts `AppSettingsStore.StartPreload()`.
   - `HackApp.OnLaunched` creates `MainWindow`, initializes `UiDispatcher` (`AppComposition.Initialize`), awaits `AppSettingsStore.EnsureLoadedAsync()`, initializes `HackDefaults`/`OdooDefaults` (`AppComposition.InitializeDefaults`), restores window state (`WindowHelper.ApplyMainWindowStartupState`), mounts `HomeView`, attaches `ThemeService`, and boots `AutomationHost.Initialize` (which defers `AutomationBridgeServer.Start()` until `HomePage.Loaded` at `DispatcherQueuePriority.Low`).
   - `HomeView` (`Src/HackPDM/Shell/HomeView.xaml.cs`) defaults navigation to `ProfileManagerView`.
2. **Authentication & Session Bootstrap**:
   - User triggers `ProfileManagerViewModel.LoginCommand` (`LoginAsync` -> `AbleToLoginAsync` in `Src/HackPDM/Login/ProfileManagerViewModel.cs`).
   - Validates endpoint policy (`OdooEndpoint.InsecureReason`), host DNS/TCP reachability (`OdooConnection`), and authenticates via `OdooRpc.LoginAsync` (`POST /jsonrpc`, `common.login`), setting `OdooDefaults.OdooId`.
   - `OdooLookupCache.LoadAsync` loads `hp.node` (registering the workstation node), `hp.directory` (`id=1`), `res.users`, `hp.property`, `hp.type`, `hp.category`, `hp.entry.name.filter`, and `hp.settings`.
   - Enforces client version policy via `HackUpdater.EnsureUpdatedAsync` -> `ClientUpdate.CheckVersion`; if blocked, `LoginSession.VersionMismatchMessage` locks PDM routes (`NotLoggedInView`).
   - On success, updates `LoginSession.LoggedInAs`, saves credentials via `OdooDefaults.SaveCredentials` -> `CrossPlatformCredentialManager`, triggers `SearchOdooViewModel.LoadLookups`, calls `AppComposition.OnVaultPathChangedAsync` (starts `LocalFileWatcher.Watch`), and navigates to `HackFileManagerView`.

### 2.2 Vault Browse & File Status Resolution

1. `HackFileManagerView` / `HackFileManagerViewModel` requests folder tree and entry listings (and listens to `FileManagerState` staleness and `FileWatcherCoordinator` incremental updates).
2. **Directory Tree**: `DirectoryTreeService.LoadAsync` calls `HpDirectory.GetSubdirectoriesAsync` (`hp.directory.get_children_directories_by_id`) in parallel with `LocalTreePathSet` scanning `PwaPathAbsolute`, merges remote and local-only folders via `DirectoryTreeMerger.AddLocalDirectories` into `DirectoryNode` trees, and projects filtered trees via `DirectoryTreePlan`.
3. **Directory Entries & Status**: `EntryListService.LoadAsync` calls `HpDirectory.GetEntriesAsync` (`hp.directory.get_entries`) in parallel with `ScanLocalDirectory`. Matched local files are SHA-1 hashed (`Checksums`, bounded 10,000-entry cache) when needed, and `EntryStatusResolver` assigns each `EntryRow`'s `FileStatus` (`Ok`, `Cm`, `Co`, `Lm`, `Nv`, `Lo`, `Ro`, `Dt`, `Ft`, `If`, `NoVersions`, `Unknown`).

### 2.3 Checkout & Un-checkout

1. `FileManagerPdmCommandHandler` previews impact via `IPdmWorkflowService.PlanCheckoutAsync` (`PdmWorkflowService.Checkout.cs`), optionally expanding dependencies via `PdmDependencyQueries.ExpandWithDependenciesAsync` (`hp.version.get_recursive_dependency_entries_by_entries`) and hashing local files to detect uncommitted edits on un-checkout.
2. **Checkout** (`CheckoutAsync` or `CheckoutLatestAsync`, which runs `GetLatestCoreAsync` first): `ChangeCheckoutAsync` suspends `LocalFileWatcher`, delegates to `CheckoutOperations.CheckOutEntryAsync` (`hp.version.checkout_entry` with user + `MyNode`), and clears the local file read-only attribute via `LocalFileWriter`.
3. **Un-checkout** (`UnCheckoutAsync`): `CheckoutOperations.UnCheckOutEntriesDetailedAsync` writes `checkout_user=null`, `checkout_date=null`, `checkout_node=null`, `is_checked_out=false` onto `hp.entry`; if `revertLocalChanges` is chosen, re-downloads latest version bytes via `DownloadOperations`/`VersionFileService` and marks local files read-only (otherwise keeping modified files writable with a warning).

### 2.4 Commit / Staged Upload

1. `FileManagerPdmCommandHandler` gathers files (`CollectCommitFilesAsync` / `CollectFolderCommitFilesAsync`, calling `DependencyScanner` for SolidWorks trees) and invokes `IPdmWorkflowService.CommitAsync` (`PdmWorkflowService.Commit.cs`).
2. `CommitOperations.FilterAndSegmentCommitFilesAsync` classifies candidates into `localOnly`, `remoteExisting`, and `unchanged` (using checksums, `hp.entry.name.filter`, `restrict_types`, and checkout state); if only unchanged checked-out files exist, `CheckInUnchangedAsync` releases checkouts.
3. Creates a commit header (`HpPDMCommit.CreateCommitAsync` -> `hp.pdm.commit.create`) and ensures missing `HpDirectory` paths exist (`PreResolveDirectoriesAsync` -> `hp.directory.last_available_directory` + `hp.directory.create`).
4. **Staging & Upload**: `CommitStaging` extracts SolidWorks metadata/previews/dependencies (`SolidWorksUtil` -> `SWDocMgr` or `SwFileReader`), uploads files `> ContentTransfer.InlineLimitBytes` (`4 MiB`) via `ContentTransfer` (`hp.upload.upload_begin` / `upload_chunk` / `upload_finish`, max 8 MiB chunk) or small inline payloads, and creates `hp.record.staged` rows for entries, versions, properties, and relationships.
5. **Atomic Server Execution**: `HpPDMCommit.ServerCommit` invokes `hp.pdm.commit.start_commit` (with resilient `ReadOutcomeAsync` polling on mid-transit network errors). Odoo processes staged rows inside a PostgreSQL savepoint (`hp.version.create` locks `hp_entry` `FOR UPDATE`), attaches spooled uploads (`hp.upload._attach_to`), clears prior checkouts, and cleans up staged rows (with `ir_cron_hp_upload_gc` sweeping orphan spools daily).

### 2.5 Get Latest / Resumable Download

1. `FileManagerPdmCommandHandler` (or `StatusDialogViewModel` resume action) calls `IPdmWorkflowService.GetLatestAsync` or `ResumeDownloadAsync` (`PdmWorkflowService.Download.cs`).
2. `RunDownloadSessionAsync` opens a pausable/cancellable `OperationPauseController` scope, suspends `LocalFileWatcher`, and initializes a `DownloadCheckpointTracker` backed by `DownloadResumeStore` (`<Data>/download-resume.json`).
3. `PdmDependencyQueries.ExpandWithDependenciesAsync` resolves recursive dependencies, `FetchVersionsByIdsChunkedAsync` retrieves latest `HpVersion` metadata, and `DownloadOperations` compares local SHA-1 checksums (`Checksums.OfFile`), interleaving downloads via `InterleavedDownloadQueue` / `AdaptiveTransferController`.
4. Missing or stale files are fetched inline (`hp.version.read`) or chunked via `ContentTransfer` (`hp.version.read_contents`, up to 4 MiB adaptive chunks within Odoo's 8 MiB limit), verified against expected SHA-1/size, and written atomically via `LocalFileWriter` while updating `DownloadCheckpointTracker` (persisted on pause/cancel/shutdown for later `ResumeDownloadAsync`).

### 2.6 Delete & Restore

1. **Logical Delete**: `PdmWorkflowService.LogicalDeleteAsync` (`PdmWorkflowService.Delete.cs`) fetches `HpEntry` records and calls `DeleteOperations.SetDeletedAsync(..., true)` -> `hp.entry.write` (`deleted=True`, subject to `hp_guard` checkout/permission checks, with per-entry fallback on partial batch failure).
2. **Restore**: `PdmWorkflowService.RestoreDeletedInDirectoryAsync` queries deleted entries in the target directory (optionally recursive via `HpDirectory.GetDirectoryEntryIDsAsync`) and calls `DeleteOperations.SetDeletedAsync(..., false)`.
3. **Permanent Delete**: `PdmWorkflowService.IsCurrentUserPdmAdminAsync` checks `hackpdm.group_pdm_admin` via `res.users.has_group`; `PermanentDeleteAsync` calls `DeleteOperations.PermanentDeleteEntry` -> `hp.entry.permanent_delete` in Odoo (atomically unlinking releases, reviews, properties, versions, and the entry).

### 2.7 Dependency Graph Load & Layout

1. `DependencyGraphView` / `DependencyGraphViewModel` (`Src/HackPDM/Graph/`) calls `DependencyGraphLoader.LoadAsync(entryIds, direction)` (`Src/HackPDM.Core/Graph/DependencyGraphLoader.cs`).
2. `DependencyGraphLoader` invokes `OdooRpc.ExecuteAsync<OdooRow>("hp.entry", "dependency_graph", [entryIds, dir])`, triggering `HpDependencyGraph` (`Odoo/addons/hackpdm/models/hp_dependency_graph.py`) bidirectional BFS traversal and returning `{roots, nodes, edges, truncated}`.
3. `GraphFilter.Filter` applies depth/breadth limits and `paths_to` reachability; `GraphLayout.Compute` executes the 6-stage Sugiyama pipeline (`GraphLayerAssigner` -> `GraphCrossingMinimizer` -> `GraphCoordinateAssigner` -> `GraphEdgeRouter`).
4. `DependencyGraphViewModel` emits `GraphArranged` to `NodeGraphView` (`Src/HackPDM/Graph/NodeGraphView.cs`), which rasterizes background grid/edges/overview LoD via `LinkRaster` + `LinkPath` into a `WriteableBitmap`, virtualizes visible node boxes, and loads selected-node details via `EntryDetailsService` and `PreviewImageLoader`.

### 2.8 Client Auto-Update

1. **Release Publishing (CI/Ops)**: `.github/workflows/windows-release.yml` (`rollout-odoo` job) or `.github/workflows/rollout-update.yml` runs `Odoo/deploy/publish_client_release.py`, which authenticates over `/xmlrpc/2/common` and upserts `hp.settings` (`client_version`, `client_latest_version`, `client_download_url`, `client_download_sha256`).
2. **Client Check & Install**:
   - At login (`ProfileManagerViewModel`) or manually in `AboutUpdatesViewModel`, `HackUpdater.EnsureUpdatedAsync` / `CheckForUpdateAsync` validates `ClientUpdate.Current` against `hp.settings` via `ClientUpdate.CheckVersion` and `UpdatePolicyLogic.ResolveServerUpdateInfo` (falling back to `ClientUpdate.CheckGitHubLatestReleaseAsync` on manual checks).
   - When the user confirms, `HackUpdater.InstallUpdateAsync` calls `ClientUpdate.DownloadInstallerAsync` (streams package, verifies exact 64-char SHA-256 hex digest), runs `HackApp.ShutdownForUpdateAsync` to flush layout/settings/automation/logs, and launches the Windows Inno Setup `.exe` (`/CLOSEAPPLICATIONS`) or opens the download folder on Linux/macOS.

### 2.9 Automation Bridge RPC

1. `AutomationHost.Initialize` (`Src/HackPDM/Automation/AutomationHost.cs`) reads `AutomationOptions.FromEnvironment` (`HACKPDM_AUTOMATION`, `HACKPDM_AUTOMATION_TOKEN`, `HACKPDM_AUTOMATION_READONLY`, `HACKPDM_AUTOMATION_NO_DESTRUCTIVE`, `HACKPDM_AUTOMATION_DENY`), registers **87** commands (`4` built-ins + `51` `CoreAutomationCommands` + `32` `UiAutomationCommands`), hooks `AutomationEventHub` (`2000`-event capacity), loads `IAutomationPlugin`s, and starts `AutomationBridgeServer` after `HomePage.Loaded` when `BridgeEnabled` is true.
2. External clients (such as `tests/e2e/harness/client_driver.py`) read the `0600` `bridge-<pid>.json` discovery file, connect over named pipe / Unix domain socket, authenticate with `initialize` + token, and send NDJSON-RPC 2.0 requests (`commands.list`, `commands.invoke`, `$/cancelRequest`, `events.subscribe`).
3. `AutomationRegistry` enforces `ReadOnly`/`AllowDestructive`/`Denied`/`RequiresUi`/`RequiresLogin` gates, dispatches `core.*`/`odoo.*`/`pdm.*` commands to Core services (inside `AutomationDialogScope`) and `ui.*`/`nav.*`/`vm.*`/`file_manager.*` commands onto `UiThread` (`UiInspector`, `ViewModelAutomation`).

### 2.10 Penpot Design Sync

1. Developers or designers run `wyrmpdm-sync <whoami|init|fetch|status|pull|push>` (`tools/WyrmpdmSync/Program.cs`), authenticating with `PENPOT_TOKEN` or `design/.penpot-token`.
2. `PenpotClient` fetches (`get-file`) or mutates (`update-file`) the Penpot file (`3db45ae8-1dfd-81ce-8009-0028caf8f15e` on `https://design.penpot.app` or local `docker-compose.yaml`) via `application/transit+json` (`Transit`, `TransitWriter`, `PenpotFile`, `ChangeBuilder`, `ShapeFactory`, `ShapeTree`).
3. `SyncManifest` (`design/penpot-sync.json`) tracks 3-way `(penpot, code, synced)` baselines (`ThreeWay`):
   - **Tokens**: `TokenSync` syncs 90 color tokens + 16 shape tokens with `Src/HackPDM.Core/Theming/ThemePresets.cs` (`ThemePresetsSource`).
   - **Components**: `ComponentSync` syncs 19 component links with `Src/HackPDM/Styles/HackControls.xaml` and `Src/HackPDM/App.xaml` (`XamlStyles`).
   - **Layouts**: `LayoutSync` / `LayoutCreate` syncs 10 Penpot frame links across 8 `pp:Id`-annotated XAML views (`XamlView`).

---

## 3. Desktop Client (`Src/HackPDM`)

Multi-targeted `Uno.Sdk` 6.7.30 application (`net10.0-windows10.0.26100.0` WinUI 3 and `net10.0-desktop` Uno Skia) containing 138 non-asset files plus 591 bundled assets under `Assets/`.

### 3.1 Entry, Composition, Project & Manifests

- **Name**: `Src/HackPDM/Platforms/Desktop/Program.cs` (`HackPDM.Program`)
  - **Purpose**: Desktop application entry point (`#if !WINDOWS`) configuring the Uno Skia renderer and launching `HackApp`.
  - **Responsibilities**: Reads `HACKPDM_X11_RENDERER` (`software` default, `opengl`, `vulkan`) and `HACKPDM_X11_OPENGL=1` to select X11 rendering order; builds `UnoPlatformHostBuilder` across `.UseX11()`, `.UseLinuxFrameBuffer()`, `.UseMacOS()`, `.UseWin32()`; catches fatal startup/run exceptions to write a crash dump and dispose watchers.
  - **Callers**: OS process launcher on non-Windows desktop targets (`net10.0-desktop`).
  - **Callees**: `Uno.UI.Hosting.UnoPlatformHostBuilder`, `HackApp`, `AppComposition.DisposeLocalFilesIfCreated()`, `HackLogger.WriteCrashDump(...)`, `HackLogger.Critical(...)`.

- **Name**: `Src/HackPDM/App.xaml` & `Src/HackPDM/App.xaml.cs` (`HackPDM.HackApp : Application`)
  - **Purpose**: Application root initializing global XAML styles/resources, crash reporting, theme/accessibility scaling, settings preload, main window lifecycle, and graceful shutdown.
  - **Responsibilities**:
    - `App.xaml`: Merges `XamlControlsResources`, `MaterialToolkitTheme` (`ToolkitResources` + `MaterialFonts` + Roboto overrides), `Compact.xaml`, `WinUI.TableView` dictionaries, `Styles/HackControls.xaml`, and `Common/DetailCellTemplates.xaml`; defines `ThemeDictionaries` for `HackSurfaceContainer*`, `TableViewRowBackground*`, panel strokes/corners, and dense `CompactTableView*` styles.
    - `App.xaml.cs`: Exposes `HomePage`, `Window`, and `ShutdownForUpdateAsync()`; sets Roboto default font and `SupplementalBindableMetadataProvider.Install()` on `!WINDOWS`; hooks unhandled exception handlers (non-fatal under `SMOKE_TESTS`); preloads `AppSettingsStore`; applies startup theme & `AccessibilityService.ApplyStartupTextScale()`; initializes `MainWindow`, `AppComposition`, `X11WindowInterop.KeepRenderChildInSync`, `HackDefaults`/`OdooDefaults`/`TemporaryPath`, `ProfileManager` window preset, and `AutomationHost`; intercepts `AppWindow.Closing` and `Window.Closed` to confirm active commit abort, prepare workflow shutdown, save window/FileManager layout, flush `UIStorage`, dispose watchers, stop `AutomationHost`, and flush `HackLogger`.
  - **Callers**: `Platforms/Desktop/Program.cs` (desktop) or WinUI generated `Main` (Windows); `HackUpdater.LaunchWindowsInstaller` (`ShutdownForUpdateAsync`).
  - **Callees**: `AppComposition`, `MainWindow`, `HomeView`, `AppSettingsStore`, `ThemeService`, `AccessibilityService`, `SupplementalBindableMetadataProvider`, `WindowHelper`, `WindowStateTracker`, `X11WindowInterop`, `AutomationHost`, `HackLogger`, `PdmConstants`.

- **Name**: `Src/HackPDM/AppComposition.cs` (`HackPDM.AppComposition`)
  - **Purpose**: Central UI composition root owning lazy shared services/ViewModels and factory methods for page ViewModels.
  - **Responsibilities**: Holds singletons for `Settings`, `Dialogs`, `FilePickers`, `Navigation`, `Theme`, `Reporter` (`StatusWindowReporter`), `Workflow` (`PdmWorkflowService`), `EntryFiles`, `EntryDetails`, `Session` (`LoginSession`), `FileManagerState`, `LocalFiles` (`LocalFileWatcher` marshaled via `UiDispatcher`), `StatusLog` (`StatusDialogViewModel`), and `SearchOdoo` (`SearchOdooViewModel`); exposes factories `CreateProfileManager()`, `CreateFileManager()`, `CreateHackSettings()`, `CreateOdooSettings()`, `CreateStatusSettings()`, `CreateThemeEditor()`; handles `Initialize()`, `InitializeDefaults()`, `OnVaultPathChangedAsync()`, `LocateInFileManagerAsync()`, `DisposeLocalFilesIfCreated()`, and `InspectSettingsStatus()`.
  - **Callers**: `HackApp`, `HomeView`, all page code-behinds, `StatusWindowReporter`, `OdooSettingsViewModel`, `HackSettingsViewModel`, `ProfileManagerViewModel`, `SearchOdooViewModel`, `StatusDialogViewModel`, `AccessibilityService`, `AutomationHost`, `UiAutomationCommands`.
  - **Callees**: `Src/HackPDM.Core` services/configuration (`AppSettingsStore`, `PdmWorkflowService`, `EntryFileService`, `EntryDetailsService`, `EntrySearchService`, `DirectoryTreeService`, `EntryListService`, `LoginSession`, `LocalFileWatcher`, `DownloadResumeStore`, `HackDefaults`, `OdooDefaults`, `PdmConstants`) and UI services (`DialogService`, `FilePickerService`, `NavigationService`, `ThemeService`, `StatusWindowReporter`, `UiDispatcher`).

- **Name**: `Src/HackPDM/MainWindow.xaml` & `Src/HackPDM/MainWindow.xaml.cs` (`HackPDM.MainWindow : Window`)
  - **Purpose**: Primary application window hosting `RootFrame` (`ContentFrame`) with Windows `MicaBackdrop` and the HackPDM app icon.
  - **Responsibilities**: Configures `MicaBackdrop` in XAML; exposes `internal Frame ContentFrame => RootFrame`; calls `WindowHelper.ApplyAppIcon(this)` on construction.
  - **Callers**: `HackApp.OnLaunched`.
  - **Callees**: `WindowHelper.ApplyAppIcon`, `Microsoft.UI.Xaml.Media.MicaBackdrop`.

- **Name**: `Src/HackPDM/HackPDM.csproj` & `Src/HackPDM/HackPDM.csproj.user`
  - **Purpose**: Multi-targeted `Uno.Sdk` project definition targeting `net10.0-windows10.0.26100.0` and `net10.0-desktop`, plus local IDE debug preferences (`.csproj.user`).
  - **Responsibilities**: Configures `UnoFeatures=Svg;Material;Toolkit`, references `HackPDM.Core`, `CommunityToolkit.Mvvm` (8.4.2), `WinUI.TableView` (1.5.1), `Microsoft.WindowsAppSDK` (1.8.260529003); conditionally compiles `../HackPDM.SmokeTests/*.cs` when `EnableSmokeTests=true`; runs `RemoveTransitiveWindowsDesktopDependenciesForExe` and `GenerateAssetMap` (emitting `AssetMap.g.cs` for `Assets/**/*`).
  - **Callers**: MSBuild / `dotnet build` / `dotnet publish` / `HackPDM.sln`.
  - **Callees**: `Src/HackPDM.Core/HackPDM.Core.csproj`, `Src/HackPDM.SmokeTests/SmokeTestRunner.cs`, `Assets/**/*`, `app.manifest`, `Package.appxmanifest`.

- **Name**: `Src/HackPDM/app.manifest`
  - **Purpose**: Windows executable manifest declaring Windows 10 compatibility and PerMonitorV2 DPI awareness.
  - **Responsibilities**: Declares `supportedOS` GUID and `<dpiAwareness>PerMonitorV2</dpiAwareness>`.
  - **Callers**: Windows loader / `HackPDM.csproj` (`ApplicationManifest`).
  - **Callees**: Windows OS shell/DPI subsystem.

- **Name**: `Src/HackPDM/Package.appxmanifest`
  - **Purpose**: MSIX packaging manifest for Windows Store/sideloaded packaging builds.
  - **Responsibilities**: Declares app identity (`Publisher="CN=justin"`), visual tile/splash assets under `Assets/`, `Windows.Universal` / `Windows.Desktop` MinVersion `10.0.17763.0`, and `runFullTrust` + `internetClient` capabilities.
  - **Callers**: MSIX build/packaging pipeline.
  - **Callees**: `Assets/Square*`, `Assets/StoreLogo*`, `Assets/SplashScreen*`, `Assets/LockScreenLogo*`, `Assets/Wide310x150Logo*`.

- **Name**: `Src/HackPDM/Properties/launchSettings.json`, `Src/HackPDM/Properties/PublishProfiles/win-x64.pubxml`, `Src/HackPDM/Properties/PublishProfiles/win-x86.pubxml` & `Src/HackPDM/Properties/PublishProfiles/win-arm64.pubxml`
  - **Purpose**: IDE debug launch profiles (`MsixPackage`, `Project`) and Windows self-contained publish profiles (`win-x64.pubxml`, `win-x86.pubxml`, `win-arm64.pubxml`).
  - **Responsibilities**: Defines `HackPDM (Package)`/`HackPDM (Unpackaged)` launch targets and `Release` / `SelfContained=true` / `WindowsPackageType=None` publish settings per architecture.
  - **Callers**: `dotnet publish` / Visual Studio / IDE debuggers.
  - **Callees**: MSBuild publish pipeline.

### 3.2 Shell (`Src/HackPDM/Shell/`)

- **Name**: `Src/HackPDM/Shell/HomeView.xaml` & `Src/HackPDM/Shell/HomeView.xaml.cs` (`HackPDM.Shell.HomeView : Page`, `NavigatePageMenu`)
  - **Purpose**: Persistent application shell hosting the 80px left navigation rail, main content `NavFrame`, dockable Search & Status drawers, and hover card overlay canvas.
  - **Responsibilities**: Owns `NavRail` (`Alt+Left` back, `Files` `Ctrl+1`, `Graph` `Ctrl+2`, `Profiles` `Ctrl+3`, `Configs` `Ctrl+4`, `Search` `Ctrl+F`, `Status` `Alt+S`, `Settings` `Ctrl+5`); gates protected routes via `LoginSession.IsVersionMismatch` and `IsLoggedIn` redirecting to `NotLoggedInView`; manages `DockedSearchDrawer` and `DockedStatusDrawer` splitters/minimal modes/detachment and `ShellOverlayCanvas`; coordinates `WindowPresetService` resize settle before `NavFrame.Navigate`, runs `NavigationTransitions.Play`, and emits `PageNavigated`.
  - **Callers**: `HackApp.OnLaunched`, `NavigationService`, `DialogService`, `StatusHoverPopupController`, `UiAutomationCommands`.
  - **Callees**: `AppComposition`, `ProfileManagerView`, `HackFileManagerView`, `DependencyGraphView`, `ConfigurationView`, `ApplicationSettingsView`, `NotLoggedInView`, `SearchOdooView`, `StatusDialogView`, `WindowPresetService`, `WindowStateTracker`, `NavigationTransitions`, `KeyboardHelper`.

- **Name**: `Src/HackPDM/Shell/NavigationService.cs` (`INavigationService`, `NavigationService`)
  - **Purpose**: Decoupled navigation service routing ViewModels and services to top-level pages in `HomeView`.
  - **Responsibilities**: Stores a `WeakReference<HomeView>` attached via `Attach(HomeView)` and forwards `NavigateTo(NavigatePageMenu)`.
  - **Callers**: `AppComposition.Navigation`, `ProfileManagerViewModel`, `HackFileManagerView`, `DependencyGraphView`, `NotLoggedInView`, `SearchOdooView`, `UiAutomationCommands`.
  - **Callees**: `HomeView.Select` / `HomeView.NavigateTo`.

- **Name**: `Src/HackPDM/Shell/NotLoggedInView.xaml` & `Src/HackPDM/Shell/NotLoggedInView.xaml.cs` (`HackPDM.Shell.NotLoggedInView : Page`)
  - **Purpose**: Gatekeeper page displayed when signed out or blocked by a server client-version policy mismatch.
  - **Responsibilities**: Displays context-specific guidance for signed-out vs `Session.IsVersionMismatch` states and routes directly to `ProfileManager` and `Configuration`.
  - **Callers**: `HomeView` when protected-page access is blocked.
  - **Callees**: `AppComposition.Session`, `AppComposition.Navigation`, `HackUpdater`.

### 3.3 File Manager (`Src/HackPDM/FileManager/`)

- **Name**: `Src/HackPDM/FileManager/HackFileManagerView.xaml` & `Src/HackPDM/FileManager/HackFileManagerView.xaml.cs` (`HackPDM.FileManager.HackFileManagerView : Page`)
  - **Purpose**: Primary PDM workspace view orchestrating the folder toolbar, folder tree, flat/grouped entry list, Changes tab, 5-tab detail inspector, image preview/PiP, and drag-to-dock workspace panes.
  - **Responsibilities**: Top toolbar (`ToggleFolderPaneButton`, `Alt+Up`, `OdooDirectoryBreadcrumb`, `CurrentFolderOriginPill`, `Copy path`, `Subfolders`, `Layout`, download-resume banner); Folders pane (`FoldersDragGrip`, branch-line toggle, expand/collapse/refresh `F5`, `FolderFilterBox`, `OdooDirectoryTree` w/ recursive PDM actions, `TreeBranchGuides`, `FolderIcon`); Main Entries card (`Entries`/`Changes` tabs, `Grouped`/`Inactive`/`Pin`/`Refresh`/`Search` chips, `Manage File Types` & `Status Log` menu, phased `x:Load` `OdooEntryList` `EntryTableView` + fallback `GroupedEntryContainer`, `HackChangesList`/`OdooChangesList`); Inspector host (drag-to-dock `DetailsPaneCard` 5-tab inspector & `PreviewPaneCard` + `DockDropOverlay`).
  - **Callers**: `HomeView` (`NavigatePageMenu.HackFileManager`), `UiAutomationCommands.FileManager`.
  - **Callees**: `AppComposition.CreateFileManager()`, `HackFileManagerViewModel`, `WorkspaceLayoutManager`, `EntryListColumnManager`, `GroupedEntryListController`, `DirectoryTreeViewController`, `FolderChangeBadgeOverlay`, `PreviewPipController`, `AppComposition.Dialogs`, `AppComposition.Navigation`, `AppComposition.Theme`, `WindowHelper.CreateWindowAndPageAsync<OdooFileTypeManagerView>`, `TreeBranchGuides`, `ClipboardHelper`, `RowSizing`.

- **Name**: `Src/HackPDM/FileManager/HackFileManagerViewModel.cs` (`HackPDM.FileManager.HackFileManagerViewModel : OperationViewModel, IDisposable`)
  - **Purpose**: State container and command coordinator for File Manager tree loading, sliced entry/changes rendering, detail/preview loading, sorting/grouping, and serialized PDM commands.
  - **Responsibilities**: Manages `ObservableProperty` loading/filter/grouping/phased-load flags, `RangeObservableCollection`s (`Entries`, `FlatEntries`, `LocalChanges`, `RemoteChanges`, `OHistories`, `OParents`, `OChildren`, `OProperties`, `OVersions`), debounced `UIStorage` save timer, single-flight `_operationGate`, sliced UI insertion, `FileManagerState` persistence, and 27 `RelayCommand`s.
  - **Callers**: `HackFileManagerView`, `AppComposition.CreateFileManager()`, `DirectoryTreeViewController`, `GroupedEntryListController`, `PreviewPipController`, `UiAutomationCommands.FileManager`.
  - **Callees**: `FileManagerState`, `IPdmWorkflowService`, `IEntryFileService`, `IEntryDetailsService`, `IDirectoryTreeService`, `IEntryListService`, `ILocalFileWatcher`, `IFilePickerService`, `FileWatcherCoordinator`, `EntryDetailTabController`, `EntryPreviewController`, `FileManagerPdmCommandHandler`, `FileManagerActionPolicy`, `DirectoryTreePlan`, `EntryListPresentationLogic`, `EntryRowKeys`, `UIStorage`, `HackLogger`.

- **Name**: `Src/HackPDM/FileManager/DirectoryTreeViewController.cs` (`DirectoryTreeViewController : IDisposable`)
  - **Purpose**: Controls `OdooDirectoryTree` population, filtered incremental expansion, breadcrumb/subfolder/origin pill UI, and folder selection/locate synchronization.
  - **Responsibilities**: Builds tree nodes via `DirectoryTreeBuilder` + `DirectoryTreePlan`; debounces `FolderFilterBox` (150ms); lazily materializes child `TreeViewNode`s on expansion; updates `BreadcrumbPath`, `NavigateUpButton`, `CopyPathButton`, `SubfolderMenuButton`, and `CurrentFolderOriginPill`; handles right-click selection, locate requests, and entry reloads.
  - **Callers**: `HackFileManagerView`.
  - **Callees**: `HackFileManagerViewModel`, `DirectoryTreeBuilder`, `DirectoryTreePlan`, `GroupedEntryListController`, `FolderChangeBadgeOverlay`, `TreeBranchGuides`, `PwaPaths`, `UiDispatcher`.

- **Name**: `Src/HackPDM/FileManager/DirectoryTreePlan.cs` (`DirectoryTreePlanNode`, `FolderOriginDisplay`, `DirectoryTreePlan`)
  - **Purpose**: Pure-C# planner projecting filtered `DirectoryNode` hierarchies, origin display metadata, breadcrumbs, and child subfolder lists.
  - **Responsibilities**: Projects `DirectoryNode` into `DirectoryTreePlanNode` preserving expanded paths, merges partial filter matches, and formats Synced/Local/Remote origin labels and colors.
  - **Callers**: `HackFileManagerViewModel`, `DirectoryTreeViewController`, `M4_2FileManagerPolicyTests`.
  - **Callees**: `DirectoryNode`, `FolderOriginKind`, `PwaPaths`.

- **Name**: `Src/HackPDM/FileManager/GroupedEntryListController.cs` (`GroupedEntryListController : IDisposable`)
  - **Purpose**: Coordinates flat `EntryTableView` sorting/selection and cross-platform grouped `ListView` building, sliced rendering, header toggling, and selection reconciliation.
  - **Responsibilities**: Switches between `EntryTableView` (`EntryListGrouping` on Windows) and `GroupedEntryList` (background group/flatten + yielded slice apply on `!WINDOWS`), toggles group headers, dispatches column sorts, and preserves selection across row replacements.
  - **Callers**: `HackFileManagerView`, `DirectoryTreeViewController`.
  - **Callees**: `HackFileManagerViewModel`, `EntryTableView`, `EntryListGrouping`, `EntryRowKeys`, `SelectionRangePlanner`, `UIStorage`, `UiDispatcher`, `CtsHelper`.

- **Name**: `Src/HackPDM/FileManager/EntryListColumnManager.cs` (`EntryListColumnManager`)
  - **Purpose**: Manages persisted column widths, headers, visibility toggles, display order, and Group By flyout menus on `OdooEntryList`.
  - **Responsibilities**: Applies `UIStorage.ColumnsInfo` layout to `EntryTableView`, builds column-visibility header menus and `GroupBy` flyouts from `EntryRowKeys.Names`, and saves layout deltas with debounced callbacks.
  - **Callers**: `HackFileManagerView`.
  - **Callees**: `EntryColumnLayoutPolicy`, `EntryTableView`, `EntryRowKeys`, `UIStorage`.

- **Name**: `Src/HackPDM/FileManager/EntryColumnLayoutPolicy.cs` (`ResolvedColumnConfig`, `EntryColumnLayoutPolicy`)
  - **Purpose**: Pure-C# defaults and clamping policy for entry table column titles, widths, visibility, and order indices.
  - **Responsibilities**: Resolves default titles and clamped widths (`MinWidth=24`), maps sort member paths to header fallbacks, and tracks `ColumnInfo` updates.
  - **Callers**: `EntryListColumnManager`, `M4_2FileManagerPolicyTests`.
  - **Callees**: `ColumnInfo` (`UiSettings`), `EntryRowKeys`.

- **Name**: `Src/HackPDM/FileManager/EntryListPresentationLogic.cs` (`EntryLabelsSnapshot`, `PreparedEntriesPresentation`, `EntryListPresentationLogic`)
  - **Purpose**: Pure-C# formatter and sorter converting `EntryListResult` into sorted rows, Pending Local/Remote change lists, status counts, and selection summaries.
  - **Responsibilities**: Formats `EntriesLabel*` and `ChangesTabHeader`, sorts rows case-insensitively with `SafeComparableComparer`, partitions `LocalPending`/`RemotePending` changes and `ModifiedCount`, computes `SelectionLabel`, and restores prior selection by folder+name.
  - **Callers**: `HackFileManagerViewModel`, `FileWatcherCoordinator`, `M4_2FileManagerPolicyTests`.
  - **Callees**: `EntryListResult`, `EntryRow`, `EntryRowKeys`, `FileStatus`, `SafeComparableComparer`, `Converters.FormatFileSize`.

- **Name**: `Src/HackPDM/FileManager/EntryDetailTabController.cs` (`EntryDetailTabController : IDisposable`)
  - **Purpose**: Loads single-entry detail collections (`History`, `Where Used`, `Dependents`, `Properties`, `Info`) lazily by active inspector tab with cancellation safety.
  - **Responsibilities**: Clears detail collections safely under `IsClearingDetails`, queries `IEntryDetailsService` for `History` first, and loads the active tab immediately or on demand when switching tabs.
  - **Callers**: `HackFileManagerViewModel`.
  - **Callees**: `IEntryDetailsService`, `HistoryRow`, `ParentRow`, `ChildrenRow`, `PropertiesRow`, `VersionRow`, `CtsHelper`, `HackLogger`.

- **Name**: `Src/HackPDM/FileManager/EntryPreviewController.cs` (`EntryPreviewController : IDisposable`)
  - **Purpose**: Manages async image preview fetching for entries/versions and custom preview image upload via file picker.
  - **Responsibilities**: Serializes/cancels preview requests (`LoadEntryPreviewAsync`, `PreviewVersionAsync`) and validates file readability + 4 MiB limit in `UploadPreviewImageAsync` before calling `IEntryDetailsService.UploadPreviewImageAsync`.
  - **Callers**: `HackFileManagerViewModel`.
  - **Callees**: `IEntryDetailsService`, `IDialogService`, `IOperationReporter`, `IFilePickerService`, `EntryRow`, `HistoryRow`, `CtsHelper`, `HackLogger`.

- **Name**: `Src/HackPDM/FileManager/PreviewPipController.cs` (`PreviewPipController : IDisposable`)
  - **Purpose**: Decodes `EntryPreview` bytes or shell thumbnails into `ImageSource` and manages the detachable Picture-in-Picture (`PipWindow`) preview.
  - **Responsibilities**: Cancels superseded decodes; decodes `ImageBytes` (`PreviewImageLoader.FromBytesAsync`) or falls back to local file icon (`FromFileIconAsync`); opens/closes/synchronizes `PipWindow`; handles version preview selection from detail tables.
  - **Callers**: `HackFileManagerView`.
  - **Callees**: `HackFileManagerViewModel`, `IPreviewImageLoader`, `PreviewImageLoader`, `PipWindow`, `PwaPaths`, `CtsHelper`, `HackLogger`.

- **Name**: `Src/HackPDM/FileManager/FileManagerPdmCommandHandler.cs` (`EntryOpenMode`, `FileManagerPdmCommandHandler`)
  - **Purpose**: Executes confirmed, serialized PDM operations from File Manager commands with pre-checks, dependency prompts, watcher batch updates, and external file opening.
  - **Responsibilities**: Implements directory and entry `GetLatest`, `Checkout`, `UndoCheckout` (via `PlanCheckoutAsync` + revert prompt), `Commit` (SolidWorks/CAD scan + prompt), `LocalDelete`, `LogicalDelete`, `Restore`, `PermanentDelete`, `ResumeSavedDownload`/`ClearSavedDownload`, `Open`, `Show in Dependency Graph`, and version history download/open/move actions.
  - **Callers**: `HackFileManagerViewModel`.
  - **Callees**: `FileManagerState`, `IPdmWorkflowService`, `IEntryFileService`, `ILocalFileWatcher`, `IDialogService`, `IOperationReporter`, `FileManagerActionPolicy`, `DownloadResumeState`, `ShellLauncher`, `OdooDefaults`, `HackLogger`.

- **Name**: `Src/HackPDM/FileManager/FileManagerActionPolicy.cs` (`FileManagerActionPolicy`)
  - **Purpose**: Pure-C# authorization and confirmation-prompt policy for File Manager context menu and command availability.
  - **Responsibilities**: Computes `Can*` command gates across selected directory and entries plus `BuildUncheckoutRevertPrompt` text.
  - **Callers**: `HackFileManagerViewModel`, `FileManagerPdmCommandHandler`, `M4_2FileManagerPolicyTests`.
  - **Callees**: `DirectoryRef`, `EntryRow`, `FileStatus`, `OdooDefaults`.

- **Name**: `Src/HackPDM/FileManager/FileWatcherCoordinator.cs` (`FileWatcherCoordinator : IDisposable`)
  - **Purpose**: Coalesces live filesystem watcher notifications and applies incremental tree/entry-list/badge updates without full reloads.
  - **Responsibilities**: Subscribes to `ILocalFileWatcher.Changed`, debounces batches at 120ms via `WatcherBatchPolicy`, refreshes current-folder `EntryRow`s via `IEntryListService`, emits `FolderChanged` badges, and falls back to ancestor folders when an open local folder is deleted.
  - **Callers**: `HackFileManagerViewModel`.
  - **Callees**: `FileManagerState`, `IEntryListService`, `ILocalFileWatcher`, `WatcherBatchPolicy`, `EntryListPresentationLogic`, `EntryRowKeys`, `PwaPaths`, `UiDispatcher`.

- **Name**: `Src/HackPDM/FileManager/WatcherBatchPolicy.cs` (`ClassifiedWatcherBatch`, `WatcherBatchPolicy`)
  - **Purpose**: Pure-C# batch merger and tree/folder classifier for `LocalFileChange` events.
  - **Responsibilities**: Merges repeated path events (`LocalChangeBatcher.Merge`), builds case-aware entry name indices, updates `DirectoryNode` local folder nodes, partitions file vs directory events, and resolves fallback ancestor paths.
  - **Callers**: `FileWatcherCoordinator`, `M4_2FileManagerPolicyTests`.
  - **Callees**: `LocalFileChange`, `LocalChangeBatcher`, `DirectoryNode`, `EntryRow`, `PwaPaths`.

- **Name**: `Src/HackPDM/FileManager/FolderChangeBadgeOverlay.cs` & `Src/HackPDM/FileManager/FolderBadgePolicy.cs` (`FolderChangeBadgeOverlay`, `FolderBadgeVisual`, `FolderBadgePolicy`)
  - **Purpose**: Displays transient animated `( + )`, `( . )`, or `( - )` badges on `TreeViewItem`s when local files change in background folders.
  - **Responsibilities**: `FolderBadgePolicy` maps `LocalChangeKind` to glyph/color/title; `FolderChangeBadgeOverlay` attaches/fades `TextBlock` badges on `OdooDirectoryTree` nodes (~2.4s).
  - **Callers**: `HackFileManagerView`, `DirectoryTreeViewController`, `M4_2FileManagerPolicyTests`.
  - **Callees**: `LocalChangeKind`, `TreeData`, `PwaPaths`, `UiColors`, `CtsHelper`.

- **Name**: `Src/HackPDM/FileManager/SelectionRangePlanner.cs` (`IndexRange`, `SelectionRangePlanner`)
  - **Purpose**: Pure-C# helper computing contiguous index ranges, reconciled selection replacements, and collapsed groups needing expansion.
  - **Responsibilities**: Provides `ComputeContiguousRanges`, `ReconcileSelection`, and `FindGroupIndicesToExpand`.
  - **Callers**: `GroupedEntryListController`, `M4_2FileManagerPolicyTests`.
  - **Callees**: `EntryRow`.

- **Name**: `Src/HackPDM/FileManager/WorkspaceLayoutManager.cs` & `Src/HackPDM/FileManager/WorkspaceLayoutPolicy.cs` (`WorkspaceLayoutControls`, `WorkspaceLayoutManager`, `WorkspaceLayoutPolicy`)
  - **Purpose**: Manages File Manager workspace pane docking, splitter resizing, preset switching, and pointer-driven drag-to-dock overlays.
  - **Responsibilities**: `WorkspaceLayoutPolicy` defines min/max pane clamps (`Folders` 190–520, `Details` height 140–520 / right width 260–720, `Preview` 180–560 / 150–460), splitter delta math, and drop-zone mutation rules; `WorkspaceLayoutManager` rebuilds Grid definitions from `UIStorage.WorkspaceLayout`, drives splitters, hit-tests `DockDropOverlay` zones, and saves layout changes.
  - **Callers**: `HackFileManagerView`, `M4_2FileManagerPolicyTests`.
  - **Callees**: `WorkspaceLayoutSettings`, `WorkspaceLayoutPreset`, `UIStorage`, `PaneSplitter`, `UiHelpers.SetGrid`.

### 3.4 Login & Updates (`Src/HackPDM/Login/`)

- **Name**: `Src/HackPDM/Login/ProfileManagerView.xaml` & `Src/HackPDM/Login/ProfileManagerView.xaml.cs` (`HackPDM.Login.ProfileManagerView : Page`)
  - **Purpose**: Startup and authentication view displaying the active profile badge, connection diagnostics, message log, and login/profile actions.
  - **Responsibilities**: Renders Active Profile card with `Sign Out`, dynamic `ResultBanner`, busy `ProgressBar`, filterable `StatusMessages` `EntryTableView`, `Configurations…`, `Test Connection`, `Odoo Login`, and JSON Profile menu (`Load`, `Save w/ or w/o password`, `Create Template`).
  - **Callers**: `HomeView` (`NavigatePageMenu.ProfileManager`), `NotLoggedInView`.
  - **Callees**: `AppComposition.CreateProfileManager()`, `ProfileManagerViewModel`, `EntryTableView`, `HackControls.xaml`.

- **Name**: `Src/HackPDM/Login/ProfileManagerViewModel.cs` (`HackPDM.Login.ProfileManagerViewModel : ObservableObject, IDisposable`)
  - **Purpose**: Orchestrates connection testing, Odoo authentication, automatic client-update enforcement, profile JSON import/export, and status message buffering.
  - **Responsibilities**: Subscribes to `LoginSession`; runs `TestConnectionCommand` (endpoint policy -> DNS -> TCP -> `common.version`), `LoginCommand` (`AbleToLoginAsync` -> `OdooDefaults` -> `HackUpdater.EnsureUpdatedAsync` -> navigate `HackFileManager`), `LogoutCommand`, `OpenSettingsCommand`, `LoadProfileCommand`/`SaveProfile*`, and status table filtering.
  - **Callers**: `ProfileManagerView`, `AppComposition.CreateProfileManager()`, `UiAutomationCommands.Session`.
  - **Callees**: `LoginSession`, `IDialogService`, `INavigationService`, `IFilePickerService`, `ProfileStore`, `ProfileStatusLogic`, `HackUpdater`, `OdooDefaults`, `OdooConnection`, `OdooRpc`, `OdooEndpoint`, `SearchOdooViewModel`, `AppComposition.Settings`.

- **Name**: `Src/HackPDM/Login/ProfileStatusLogic.cs` (`StatusCounts`, `ProfileStatusLogic`)
  - **Purpose**: Pure-C# filtering, counting, area extraction, and formatting helpers for `ProfileManagerViewModel` status logs.
  - **Responsibilities**: Computes `StatusCounts` (info/warning/error/total), extracts distinct areas, matches category/level filters, and formats connection summary labels.
  - **Callers**: `ProfileManagerViewModel`, `M3_2LoginUpdaterTests`.
  - **Callees**: `BasicStatusMessage`, `StatusMessage`.

- **Name**: `Src/HackPDM/Login/HackUpdater.cs` & `Src/HackPDM/Login/UpdatePolicyLogic.cs` (`HackUpdater`, `UpdatePolicyLogic`)
  - **Purpose**: Enforces server-mandated or GitHub-published client updates with SHA-256 verification and installer launch/handoff.
  - **Responsibilities**: `UpdatePolicyLogic.ResolveServerUpdateInfo` validates mandatory (`client_version`) vs recommended (`client_latest_version`) updates against `ClientUpdate.Current` and `client_download_url`/`sha256`; `HackUpdater` prompts via `IDialogService`, downloads/verifies via `ClientUpdate.DownloadInstallerAsync`, calls `HackApp.ShutdownForUpdateAsync()`, and launches the Windows `.exe` (`/CLOSEAPPLICATIONS`) or opens the download folder on Unix.
  - **Callers**: `ProfileManagerViewModel`, `AboutUpdatesViewModel`, `NotLoggedInView`, `M3_2LoginUpdaterTests`.
  - **Callees**: `ClientUpdate`, `UpdateInfo`, `OdooDefaults`, `IDialogService`, `HackApp.ShutdownForUpdateAsync`, `ShellLauncher`, `Process.Start`, `HackLogger`.

### 3.5 Search (`Src/HackPDM/Search/`)

- **Name**: `Src/HackPDM/Search/SearchOdooView.xaml` & `Src/HackPDM/Search/SearchOdooView.xaml.cs` (`HackPDM.Search.SearchOdooView : Page, IDockablePanel`)
  - **Purpose**: Dockable, minimal-collapsible, or detachable search workspace supporting filename/scope queries, multi-rule property filters, and quick vault file actions.
  - **Responsibilities**: Provides full mode (query builder, `Max Results`, `Checked Out to Me`/`Local Only`/`Deleted on Server`, responsive Property Filter Builder, `Active Rules` & `Results` `EntryTableView`s w/ context menu) and minimal bar mode (`MiniBarPanel`); implements `IDockablePanel` and `Ctrl+F`/Enter/Escape shortcuts.
  - **Callers**: `DialogService` (docked in `HomeView.DockedSearchDrawer` or floating window).
  - **Callees**: `AppComposition.SearchOdoo`, `SearchOdooViewModel`, `AppComposition.Dialogs`, `AppComposition.EntryFiles`, `AppComposition.LocateInFileManagerAsync`, `EntryTableView`.

- **Name**: `Src/HackPDM/Search/SearchOdooViewModel.cs` (`SearchOdooViewModel : OperationViewModel, IDisposable`)
  - **Purpose**: Holds search criteria, property rules, operator lists, and search results, and executes vault searches + checkout/open actions.
  - **Responsibilities**: Owns `NameFilter`, `MaxResults`, `SelectedNameOp`, scope flags, property filter builder state, `SearchResults`, and commands (`AddRule`, `RemoveRule`, `Search`, `Clear`, `Checkout`, `CheckoutAndOpen`, `UndoCheckout`); lazily loads `HpProperty` definitions via `IEntrySearchService`.
  - **Callers**: `SearchOdooView`, `AppComposition.SearchOdoo`, `ProfileManagerViewModel`, `OdooSettingsViewModel`, `UiAutomationCommands`.
  - **Callees**: `IEntrySearchService`, `IPdmWorkflowService`, `IEntryFileService`, `IDialogService`, `IOperationReporter`, `SearchQueryLogic`, `HpProperty`.

- **Name**: `Src/HackPDM/Search/SearchQueryLogic.cs` (`SearchQueryLogic`)
  - **Purpose**: Pure-C# query validation and `EntrySearchQuery` builder for search inputs and typed property filter rules.
  - **Responsibilities**: Exposes operator lists, parses typed property values (`PropertyType`), determines `CanSearch`, and builds `EntrySearchQuery`.
  - **Callers**: `SearchOdooViewModel`, `M4_2SearchAndCommonLogicTests`.
  - **Callees**: `EntrySearchQuery`, `Operators`, `PropertyType`, `HpProperty`.

### 3.6 Dependency Graph UI (`Src/HackPDM/Graph/`)

- **Name**: `Src/HackPDM/Graph/DependencyGraphView.xaml` & `Src/HackPDM/Graph/DependencyGraphView.xaml.cs` (`HackPDM.Graph.DependencyGraphView : Page`)
  - **Purpose**: Interactive assembly/part dependency graph workspace combining a collapsible folder/file picker, virtualized zoomable `NodeGraphView` canvas, and a 5-tab node details inspector.
  - **Responsibilities**: Hosts header toolbar (`Folders`/`Files` toggles, `Refresh` `F5`), searchable `FoldersTree` (`TreeBranchGuides` + `FolderIcon`) & multi-select `FilesList`, center canvas (direction chips, zoom controls, `Limits` flyout, `Clear` path-focus pill, `NodeGraphView` w/ context menu), and bottom `DetailsPanel` (thumbnail via `PreviewImageLoader`, `Graph around it`, `Show in file manager`, 5-tab `VersionTabs`).
  - **Callers**: `HomeView` (`NavigatePageMenu.DependencyGraph`), `FileManagerPdmCommandHandler` (`ShowSelectedInGraph`).
  - **Callees**: `DependencyGraphViewModel`, `NodeGraphView`, `GraphViewLogic`, `AppComposition.EntryDetails`, `AppComposition.LocateInFileManagerAsync`, `AppComposition.Theme`, `DirectoryTreeBuilder`, `TreeBranchGuides`, `PreviewImageLoader`, `ClipboardHelper`.

- **Name**: `Src/HackPDM/Graph/DependencyGraphViewModel.cs` (`DependencyGraphViewModel : ObservableObject, IDisposable`)
  - **Purpose**: Manages graph tree/file data, background `DependencyGraphLoader` expansion, direction/depth/breadth filtering, layout calculation, and selected-node detail loading.
  - **Responsibilities**: Loads `DirectoryNode` tree + folder `HpEntry` lists; loads `DependencyGraph` via `DependencyGraphLoader.LoadAsync`; filters & lays out graph via `GraphFilter` and `GraphLayout`; tracks path-isolation focus and detail collections (`HistoryRows`, `ParentRows`, `ChildRows`, `PropertyRows`, `VersionRows`); consumes `FileManagerState.TakePendingGraphRoots()`.
  - **Callers**: `DependencyGraphView`.
  - **Callees**: `IDirectoryTreeService`, `IEntryDetailsService`, `FileManagerState`, `DependencyGraphLoader`, `GraphFilter`, `GraphLayout`, `GraphViewLogic`, `HpDirectory.GetEntriesAsync`, `HackLogger`.

- **Name**: `Src/HackPDM/Graph/GraphViewLogic.cs` (`GraphViewLogic`)
  - **Purpose**: Pure-C# formatting and path-isolation helpers for the Dependency Graph UI.
  - **Responsibilities**: Maps `GraphDirection`, formats node counts and detail subtitles, and computes `ComputePathNodeIds` (ancestors + descendants + root).
  - **Callers**: `DependencyGraphViewModel`, `DependencyGraphView`, `M3_2GraphLogicTests`.
  - **Callees**: `DependencyGraph`, `GraphDirection`, `GraphTheme`, `GraphThemes`.

- **Name**: `Src/HackPDM/Graph/NodeGraphView.cs` (`NodeGraphView : Grid`)
  - **Purpose**: High-performance custom pan/zoom interactive DAG canvas with background link rasterization, virtualized node boxes, and overview LoD rendering.
  - **Responsibilities**: Tracks `PanX`/`PanY`/`Zoom` (`0.1`–`4.0`); uses `LinkRaster` + `WriteableBitmap` on a background thread for grid dots, cubic Bezier edges, lit paths, and overview thumbnails above `MaxDetailedNodes`; virtualizes node boxes inside viewport bounds; handles pointer pan/drag/hover/double-click/wheel zoom, focus dimming, context menus, and `ZoomToFit`/`ZoomToNode`/`ZoomBy`.
  - **Callers**: `DependencyGraphView`.
  - **Callees**: `GraphLayout`, `GraphLayoutModels`, `LinkRaster`, `GraphTheme`, `GraphThemes`, `WriteableBitmap`, `HackLogger`.

### 3.7 Settings (`Src/HackPDM/Settings/`)

- **Name**: `Src/HackPDM/Settings/ApplicationSettingsView.xaml` & `Src/HackPDM/Settings/ApplicationSettingsView.xaml.cs` (`HackPDM.Settings.ApplicationSettingsView : Page`)
  - **Purpose**: Tabbed preferences hub hosting Theme, Status, Accessibility, and About & Updates sections.
  - **Responsibilities**: Hosts `SettingsSections` (`TabView`) and `SectionFrame` embedding `ThemeEditorView`, `StatusSettingsView`, `AccessibilitySettingsView`, and `AboutUpdatesView`, refreshing `StatusSettingsView` when opened.
  - **Callers**: `HomeView` (`NavigatePageMenu.Settings`).
  - **Callees**: `ThemeEditorView`, `StatusSettingsView`, `AccessibilitySettingsView`, `AboutUpdatesView`.

- **Name**: `Src/HackPDM/Settings/AccessibilitySettingsView.xaml` & `Src/HackPDM/Settings/AccessibilitySettingsView.xaml.cs` (`HackPDM.Settings.AccessibilitySettingsView : Page`)
  - **Purpose**: Provides live UI controls for text scale, high-contrast text mode, and comfortable row spacing.
  - **Responsibilities**: Binds `TextSizeCombo`, `HighContrastToggle`, and `RowSpacingToggle` directly to `AccessibilityService` and `ThemeService`.
  - **Callers**: `ApplicationSettingsView` (`AccessibilityTab`).
  - **Callees**: `AccessibilityService`, `AccessibilitySettings`, `AppComposition.Theme`, `UIStorage`.

- **Name**: `Src/HackPDM/Settings/AboutUpdatesView.xaml`, `Src/HackPDM/Settings/AboutUpdatesView.xaml.cs` & `Src/HackPDM/Settings/AboutUpdatesViewModel.cs` (`AboutUpdatesView : Page`, `AboutUpdatesViewModel : ObservableObject, IDisposable`)
  - **Purpose**: Displays client build/runtime/license metadata, logs/documentation links, and manual update checking/installation.
  - **Responsibilities**: Displays `ClientVersion`, `RuntimeInfo`, server update policy, `Check for Updates`, `Download & Install`, `Release Notes`, `Open Logs Folder`, and `Project Documentation`; updates on `Session` version checks.
  - **Callers**: `ApplicationSettingsView` (`AboutTab`).
  - **Callees**: `HackUpdater`, `ClientUpdate`, `AppComposition.Session`, `AppComposition.Dialogs`, `ShellLauncher`, `HackLogger.LogDirectory`.

- **Name**: `Src/HackPDM/Settings/ConfigurationView.xaml` & `Src/HackPDM/Settings/ConfigurationView.xaml.cs` (`HackPDM.Settings.ConfigurationView : Page`)
  - **Purpose**: Settings container stacking the Odoo Connection (`OdooSettingsView`) and Local Folders (`HackSettingsView`) cards.
  - **Responsibilities**: Hosts scrollable layout embedding `OdooSettingsView` and `HackSettingsView`.
  - **Callers**: `HomeView` (`NavigatePageMenu.Configuration`), `NotLoggedInView`, `ProfileManagerViewModel`.
  - **Callees**: `OdooSettingsView`, `HackSettingsView`.

- **Name**: `Src/HackPDM/Settings/OdooSettingsView.xaml`, `Src/HackPDM/Settings/OdooSettingsView.xaml.cs`, `Src/HackPDM/Settings/OdooSettingsViewModel.cs` & `Src/HackPDM/Settings/OdooSettingsLogic.cs`
  - **Purpose**: Manages Odoo server address, port, HTTPS toggle, database, user login, and password/API key configuration.
  - **Responsibilities**: View/ViewModel binds endpoint and credential fields (`PasswordBox` synchronized cleanly without cursor jump); `OdooSettingsLogic` normalizes endpoints, warns on plain HTTP to non-loopback hosts, persists credentials via `OdooDefaults.SaveCredentials()`, and notifies `ProfileManagerViewModel`.
  - **Callers**: `ConfigurationView`, `M3_2OdooSettingsLogicTests`.
  - **Callees**: `AppComposition.CreateOdooSettings()`, `AppComposition.Dialogs`, `AppComposition.Settings`, `OdooDefaults`, `OdooEndpoint`, `UIStorage`, `ProfileManagerViewModel`.

- **Name**: `Src/HackPDM/Settings/HackSettingsView.xaml`, `Src/HackPDM/Settings/HackSettingsView.xaml.cs`, `Src/HackPDM/Settings/HackSettingsViewModel.cs` & `Src/HackPDM/Settings/HackSettingsLogic.cs`
  - **Purpose**: Configures the local workspace vault (`PWA`) folder and temporary preview/download folder with validation against nested/overlapping paths.
  - **Responsibilities**: View/ViewModel binds paths, opens folder pickers, saves settings, and calls `AppComposition.OnVaultPathChangedAsync` on PWA change; `HackSettingsLogic` normalizes paths, blocks overlapping/nested PWA & Temp paths (`IsSameOrNestedPath`), and checks writeability.
  - **Callers**: `ConfigurationView`, `M3_2HackSettingsLogicTests`.
  - **Callees**: `AppComposition.CreateHackSettings()`, `AppComposition.Dialogs`, `AppComposition.FilePickers`, `AppComposition.OnVaultPathChangedAsync`, `HackDefaults`, `UIStorage`.

- **Name**: `Src/HackPDM/Settings/OdooFileTypeManagerView.xaml`, `Src/HackPDM/Settings/OdooFileTypeManagerView.xaml.cs`, `Src/HackPDM/Settings/OdooFileTypeManagerViewModel.cs` & `Src/HackPDM/Settings/OdooFileTypeLogic.cs`
  - **Purpose**: Secondary tool window displaying read-only server-configured `hp.type` file types and `hp.entry.name.filter` exclusion rules.
  - **Responsibilities**: Loads `OdooLookupCache` entries, debounces (120ms) search filtering via `OdooFileTypeLogic`, binds `FilteredTypes` & `FilteredFilters` `EntryTableView`s, and closes on `Escape`.
  - **Callers**: `HackFileManagerView`, `M3_2OdooFileTypeLogicTests`.
  - **Callees**: `OdooLookupCache`, `WindowHelper.CloseWindowAsync`, `EntryTableView`, `HpType`, `HpEntryNameFilter`.

- **Name**: `Src/HackPDM/Settings/StatusSettingsView.xaml`, `Src/HackPDM/Settings/StatusSettingsView.xaml.cs` & `Src/HackPDM/Settings/StatusSettingsViewModel.cs`
  - **Purpose**: Configures Status Log retention limits, auto-close preference, download resume persistence, and clears saved download state or status logs.
  - **Responsibilities**: Edits `LogHistoryLimit` (10–1,000,000), `AutoCloseAfterSuccess`, `PersistDownloadState`; invokes `ClearSavedDownloadCommand`, `ClearStatusLogsCommand`, and `SaveCommand` updating `AppComposition.StatusLog`.
  - **Callers**: `ApplicationSettingsView` (`StatusTab`), `StatusDialogView`.
  - **Callees**: `AppComposition.CreateStatusSettings()`, `AppComposition.StatusLog`, `AppComposition.Dialogs`, `AppComposition.Workflow`, `UIStorage`.

### 3.8 Status & Progress (`Src/HackPDM/Status/`)

- **Name**: `Src/HackPDM/Status/StatusDialogView.xaml` & `Src/HackPDM/Status/StatusDialogView.xaml.cs` (`HackPDM.Status.StatusDialogView : Page, IDockablePanel`)
  - **Purpose**: Dockable/detachable live PDM operation console showing resumable downloads, multi-pane logs, byte/file counters, ETA, pause/cancel controls, and minimal status-strip hover pills.
  - **Responsibilities**: Full mode renders Resumable Download banner, `Operations` / `Info` / `Warnings & Errors` panes, `ProgressBar` + throughput/ETA chips, `Auto-close`, `Pause`/`Resume`, `Cancel`, `Logs Folder`, `Copy Diagnostics`, `Configure Settings`, `Minimal`, `Dock`/`Detach`, and `Close`; Minimal strip (`MiniBarPanel`) exposes clickable hover pills wired to `StatusHoverPopupController`.
  - **Callers**: `DialogService` (docked in `HomeView.DockedStatusDrawer` or floating window).
  - **Callees**: `AppComposition.StatusLog`, `StatusDialogViewModel`, `StatusHoverPopupController`, `AppComposition.Dialogs`, `ShellLauncher.OpenFolder`, `ClipboardHelper`, `HackLogger`.

- **Name**: `Src/HackPDM/Status/StatusDialogViewModel.cs` (`StatusDialogViewModel : ObservableObject, IDisposable`)
  - **Purpose**: Aggregates streamed operation logs (`LogDrainBuffer`) and progress/throughput metrics (`TransferProgressModel`) with pause/cancel/diagnostics/auto-close controls.
  - **Responsibilities**: Routes live `StatusMessage` logs into `ObservableRingBuffer` collections, drains on UI dispatcher, computes ETA/throughput via `TransferProgressModel`, manages `OperationCts` & `OperationPauseController`, exports redacted diagnostics (`HackLogger`), handles resumable download actions, and raises `OperationCompleted`.
  - **Callers**: `AppComposition.StatusLog`, `StatusDialogView`, `StatusWindowReporter`, `StatusHoverPopupController`, `StatusSettingsViewModel`, `HackFileManagerViewModel`, `UiAutomationCommands`.
  - **Callees**: `LogDrainBuffer`, `TransferProgressModel`, `IPdmWorkflowService`, `ObservableRingBuffer<T>`, `OperationPauseController`, `LogRedactor`, `UIStorage`, `HackLogger`, `UiDispatcher`.

- **Name**: `Src/HackPDM/Status/StatusHoverPopupController.cs` (`StatusHoverPopupController : IDisposable`)
  - **Purpose**: Renders interactive hover/pinned floating cards above the minimal status strip inside `HomeView`'s `ShellOverlayCanvas`.
  - **Responsibilities**: Debounces 160ms hover enter/leave across status pills, supports click-to-pin, clamps positioning inside `ShellOverlayCanvas`, and displays recent entries with Clear/Hide actions.
  - **Callers**: `StatusDialogView`.
  - **Callees**: `HomeView.ShowOverlay`/`HideOverlay`, `StatusDialogViewModel`, `UiColors`.

- **Name**: `Src/HackPDM/Status/StatusWindowReporter.cs` (`StatusWindowReporter : IOperationReporter`)
  - **Purpose**: Implements Core's `IOperationReporter` to bridge background PDM progress/logs/dialogs to the UI status drawer and message boxes.
  - **Responsibilities**: Streams `StatusMessage` logs, manages `BeginOperation()` / `BeginTrackingScope()` / `Complete()` / `SetTotal` / `SetProcessed` / `SetBytesTransferred` / `PauseController` / `ShowWindow` / `NotifyAsync` / `ConfirmAsync`, and holds `CreateSilent(...)` for background/automation use.
  - **Callers**: `AppComposition.Reporter`, `PdmWorkflowService`, `EntryFileService`, `EntryPreviewController`, `FileManagerPdmCommandHandler`, `SearchOdooViewModel`.
  - **Callees**: `StatusDialogViewModel`, `IDialogService`, `HackLogger`.

- **Name**: `Src/HackPDM/Status/LogDrainBuffer.cs` (`LogDrainBuffer`)
  - **Purpose**: Thread-safe, lock-free coalescing log buffer decoupling high-rate background logs from bounded UI collection drains.
  - **Responsibilities**: Queues log items and returns throttled drain snapshots enforcing `MaxHistory`.
  - **Callers**: `StatusDialogViewModel`, `M4_2StatusLogicTests`.
  - **Callees**: `BasicStatusMessage`, `StatusMessage`.

- **Name**: `Src/HackPDM/Status/TransferProgressModel.cs` (`TransferProgressModel`, `TransferOperationToken`, `ProgressSnapshot`, `TransferUnit`)
  - **Purpose**: Pure-C# state machine tracking token-gated operations, bytes/items counts, moving throughput, ETA formatting, and per-operation error isolation.
  - **Responsibilities**: Issues `TransferOperationToken`s preventing stale callbacks from earlier cancelled runs from clobbering active progress and formats ETA, byte totals, and overall percentages.
  - **Callers**: `StatusDialogViewModel`, `M4_2StatusLogicTests`.
  - **Callees**: `Converters.FormatFileSize`, `Stopwatch`.

### 3.9 Themes (`Src/HackPDM/Themes/`)

- **Name**: `Src/HackPDM/Themes/ThemeEditorView.xaml`, `Src/HackPDM/Themes/ThemeEditorView.xaml.cs` & `Src/HackPDM/Themes/ThemeEditorViewModel.cs`
  - **Purpose**: Live theme customization editor pairing palette/corner-style presets, color role pickers, and a phased live Material component preview gallery.
  - **Responsibilities**: Binds `PaletteName` (`Light`/`Dark`/`NavyBlue`/`System`), `FormName` (`Compact`/`Default`/`Fancy`), `ShowTreeBranchLines`, color role list, `ColorPicker` + hex `TextBox`, `Save`/`Revert`/`ResetPalette`/`ResetAll` commands, and phased `x:Load` preview gallery.
  - **Callers**: `ApplicationSettingsView` (`ThemeTab`), `AppComposition.CreateThemeEditor()`.
  - **Callees**: `ThemeService`, `ThemeLogic`, `MaterialRoles`, `ThemePresets`, `AppComposition.Dialogs`, `TreeBranchGuides`, `EntryTableView`.

- **Name**: `Src/HackPDM/Themes/ThemeService.cs` (`ThemeService`)
  - **Purpose**: Applies Material color palettes, shape styles (`Compact`/`Default`/`Fancy`), high-contrast overrides, and per-role custom hex overrides across the live XAML resource tree.
  - **Responsibilities**: Applies startup `Compact.xaml` resource removal or custom shape/palette resources (`ApplyStartupResources`, `Attach`, `SetPalette`, `SetForm`, `SetHighContrastText`, `SetShowTreeBranchLines`, `SetColor`, `Save`, `Revert`); recolors live `ThemeDictionaries`, coalesces slider updates (30ms), computes `ActiveGraphTheme`, raises `ThemeChanged`, and persists `UIStorage.GlobalData.Theme`.
  - **Callers**: `HackApp`, `AppComposition.Theme`, `ThemeEditorViewModel`, `AccessibilityService`, `HackFileManagerView`, `DependencyGraphView`, `SmokeTestRunner`.
  - **Callees**: `ThemeLogic`, `ThemePresets`, `MaterialRoles`, `GraphThemes`, `UIStorage`, `UiColors`, `HackLogger`.

- **Name**: `Src/HackPDM/Themes/ThemeLogic.cs` (`ThemeLogic`)
  - **Purpose**: Pure-C# helper functions for theme preset/scheme resolution, equality checks, and restart detection.
  - **Responsibilities**: Provides `EffectiveScheme`, `DisplayScheme`, `CloneSettings`, `SettingsEqual`, `DictionariesEqual`, `DropUnknownOverrides`, `ResolveStartupDark`, `NeedsRestart`, `PresetApplies`, and `StyleNeedsRestart`.
  - **Callers**: `ThemeService`, `ThemeEditorViewModel`, `HackApp`, `M3_1ThemeLogicTests`.
  - **Callees**: `ThemeSettings`, `ThemePresets`, `ThemeForm`, `ThemeMode`.

### 3.10 UI Automation (`Src/HackPDM/Automation/`)

- **Name**: `Src/HackPDM/Automation/AutomationHost.cs` (`AutomationHost`)
  - **Purpose**: Bootstraps the in-process UI/Core automation bridge server, plugin loader, window registry, and live event hooks.
  - **Responsibilities**: Parses `AutomationOptions.FromEnvironment()`; fills `AutomationRegistry.Shared` with `CoreAutomationCommands` (51) + `UiAutomationCommands` (32) + built-ins (4); subscribes to `StatusLog`, `Session`, `MessageBox`, `AutomationWindows`, `HomeView.PageNavigated`, `AppComposition.VaultChanged`; tracks windows; loads `IAutomationPlugin`s; defers `AutomationBridgeServer` start until `HomePage.Loaded` (`DispatcherQueuePriority.Low`).
  - **Callers**: `HackApp.OnLaunched`, `HackApp.MainWindow_Closing`, `HackApp.ShutdownForUpdateAsync`, `WindowHelper`.
  - **Callees**: `AutomationOptions`, `AutomationRegistry`, `AutomationBridgeServer`, `CoreAutomationCommands`, `UiAutomationCommands`, `AutomationPluginLoader`, `AutomationWindows`, `AppComposition`, `HackLogger`.

- **Name**: `Src/HackPDM/Automation/UiAutomationCommands.cs`, `Src/HackPDM/Automation/UiAutomationCommands.FileManager.cs` & `Src/HackPDM/Automation/UiAutomationCommands.Session.cs`
  - **Purpose**: Registers 32 UI, Navigation, Panel, Dialog, ViewModel, Operation, FileManager, and Session RPC commands on `AutomationRegistry`.
  - **Responsibilities**:
    - `UiAutomationCommands.cs`: `nav.*`, `panels.*`, `ui.snapshot/find/element/act/wait_for/screenshot/close_window`, `dialogs.list/respond`, `vm.list/describe/get/set/invoke/call`, `operations.cancel/toggle_pause/status`.
    - `UiAutomationCommands.FileManager.cs`: `file_manager.state`, `file_manager.open_folder`, `file_manager.select_entries`, `file_manager.action`, `file_manager.refresh`.
    - `UiAutomationCommands.Session.cs`: `session.login`, `session.logout`, `session.apply_profile`.
  - **Callers**: `AutomationHost.Initialize`.
  - **Callees**: `AutomationRegistry`, `UiInspector`, `UiThread`, `AutomationWindows`, `ViewModelAutomation`, `AppComposition`, `HomeView`, `HackFileManagerView`, `ProfileManagerViewModel`, `MessageBox`.

- **Name**: `Src/HackPDM/Automation/UiInspector.cs`, `Src/HackPDM/Automation/UiInspector.Actions.cs` & `Src/HackPDM/Automation/UiInspector.Capture.cs` (`UiInspector`)
  - **Purpose**: Inspects live XAML visual trees, synthesizes user interactions (`click`/`set_text`/`select`/`toggle`/`expand`/`focus`), and captures PNG screenshots.
  - **Responsibilities**: Walks XAML visual tree assigning deterministic element IDs (`Snapshot`, `Find`, `DescribeElement`); performs UI actions via `AutomationPeer`s and control fallbacks (`PerformAsync`); captures element screenshots via `RenderTargetBitmap` + `PngEncoder.FromBgra` (`CapturePngAsync`).
  - **Callers**: `UiAutomationCommands`.
  - **Callees**: `UiThread`, `AutomationWindows`, `PngEncoder`, `RenderTargetBitmap`, `VisualTreeHelper`, `FrameworkElementAutomationPeer`.

- **Name**: `Src/HackPDM/Automation/UiThread.cs` (`UiThread`, `AutomationWindows`)
  - **Purpose**: Marshals automation inspection/actions onto the WinUI/Uno dispatcher thread and maintains weak-referenced open window tracking.
  - **Responsibilities**: `UiThread.RunAsync`/`WaitUntilAsync` via `DispatcherQueue`; `AutomationWindows` tracks registered windows and raises `WindowOpened`/`WindowClosed`.
  - **Callers**: `AutomationHost`, `UiAutomationCommands`, `UiInspector`, `ViewModelAutomation`, `WindowHelper`, `PipWindow`.
  - **Callees**: `UiDispatcher`, `HackApp.Window`, `DispatcherQueue`.

- **Name**: `Src/HackPDM/Automation/ViewModelAutomation.cs` & `Src/HackPDM/Automation/ViewModelDiscoveryPolicy.cs`
  - **Purpose**: Reflection-based command/property/method inspector and invoker for live ViewModels, pruning heavy UI framework properties.
  - **Responsibilities**: Lists live ViewModel instances; inspects/reads/writes properties, invokes `ICommand`s, and calls methods with JSON coercion; `ViewModelDiscoveryPolicy` filters out `DependencyObject` / `ICommand` framework clutter.
  - **Callers**: `UiAutomationCommands` (`vm.*`), `ViewModelDiscoveryPolicyTests`.
  - **Callees**: `UiThread`, `AppComposition`, `HomeView`, `CommunityToolkit.Mvvm.Input.IRelayCommand`.

### 3.11 Common UI Infrastructure (`Src/HackPDM/Common/`)

- **Name**: `Src/HackPDM/Common/AccessibilityService.cs` (`AccessibilityService`)
  - **Purpose**: Applies live accessibility preferences (`TextSize`, `HighContrastText`, `ComfortableRowSpacing`) and persists them.
  - **Responsibilities**: Sets `Uno.UI.FeatureConfiguration.Font.TextScaleFactor` + updates Uno font scale via reflection on `!WINDOWS`; triggers `RowSizing.RefreshAll()`, delegates high contrast to `ThemeService.SetHighContrastText`, and persists `UIStorage.GlobalData.Accessibility`.
  - **Callers**: `HackApp`, `AccessibilitySettingsView`, `RowSizing`.
  - **Callees**: `AccessibilitySettings`, `AppComposition.Theme`, `RowSizing`, `UIStorage`, `HackLogger`.

- **Name**: `Src/HackPDM/Common/AppSettingsBackend.cs` & `Src/HackPDM/Common/AppSettingsStore.cs` (`AppSettingsBackend`, `AppSettingsStore`, `UIStorage`)
  - **Purpose**: Unified settings storage (`settings.json` + `ui-config.json`) with async preload, debounced atomic writes, backup recovery, and legacy config migration.
  - **Responsibilities**: Manages `GlobalSettings` (`WindowState`, `Columns`, `Theme`, `Hack`, `Odoo`, `OdooCredentials`, `Status`, `Accessibility`) and `WorkspaceLayoutSettings`; preloads off-UI thread; debounces writes (50ms); recovers corrupt JSON section-by-section; migrates legacy `AppConfig.json` and UWP `LocalSettings`.
  - **Callers**: `HackApp`, `AppComposition`, `ThemeService`, `AccessibilityService`, `WindowStateTracker`, `EntryListColumnManager`, `WorkspaceLayoutManager`, `HackSettingsViewModel`, `OdooSettingsViewModel`, `StatusSettingsViewModel`, `StatusDialogViewModel`, `M3_1AppSettingsStoreTests`.
  - **Callees**: `AppDataPaths.Config`, `JsonFileSettingsProvider`, `AppUiConfig`, `HackLogger`.

- **Name**: `Src/HackPDM/Common/Assets.cs` (`Assets` partial + `EntryIcons`, `TypeIconConverter`, `StatusIconConverter`, `FileStatusDescriptionConverter`)
  - **Purpose**: Resolves bundled SVG/PNG assets (`AssetMap.g.cs`), server `HpType.icon` images, and entry status icons with in-memory caching.
  - **Responsibilities**: Loads `ms-appx:///Assets/...` and optional user overrides under `AppDataPaths.Data/Assets/Images`; caches `SvgImageSource`/`BitmapImage` and base64 server type icons; supplies icon/description converters for `FileStatus` codes.
  - **Callers**: `HackFileManagerView`, `SearchOdooView`, `OdooFileTypeManagerView`, `DependencyGraphView`.
  - **Callees**: `AssetMap.g.cs`, `AppDataPaths.Data`, `OdooLookupCache`, `FileStatus`, `UiDispatcher`, `HackLogger`.

- **Name**: `Src/HackPDM/Common/Converters.cs` (`FileSizeConverter`, `LocalDateTimeConverter`, `OperatorConverter`, `HexToBrushConverter`, `BoolToVisibilityConverter`, `StatusBrushes`, `StatusRowBackgroundConverter`, `StatusTextBrushConverter`)
  - **Purpose**: Shared XAML value converters and status-aware row tint/text brush providers.
  - **Responsibilities**: Formats byte counts, local timestamps, `Operators` labels, hex brushes, bool->Visibility, and status row gradient/text brushes across themes.
  - **Callers**: `HackFileManagerView`, `DetailCellTemplates`, `SearchOdooView`, `ThemeEditorView`, `StatusDialogViewModel`, `TransferProgressModel`, `ProfileManagerViewModel`, `EntryListPresentationLogic`.
  - **Callees**: `FileStatus`, `Operators`, `UiColors`, `ThemeService`.

- **Name**: `Src/HackPDM/Common/DetailCellTemplates.xaml` & `Src/HackPDM/Common/DetailCellTemplates.xaml.cs` (`DetailCellTemplates : ResourceDictionary`)
  - **Purpose**: Compiled `x:DataType` `DataTemplate` library for `HistoryRow`, `ParentRow`, `ChildrenRow`, `PropertiesRow`, and `VersionRow` columns.
  - **Responsibilities**: Defines detail inspector table cell templates shared across `HackFileManagerView` and `DependencyGraphView`.
  - **Callers**: `App.xaml`, `HackFileManagerView`, `DependencyGraphView`.
  - **Callees**: `HackPDM.Core.Services.*Row`, `Converters.cs`.

- **Name**: `Src/HackPDM/Common/DialogPolicy.cs` & `Src/HackPDM/Common/DialogService.cs` (`PanelToggleAction`, `DialogPolicy`, `IDialogService`, `DialogService`, `DockablePanelController<TPage>`)
  - **Purpose**: Central dialog and dockable/detachable tool-window controller for `MessageBox`, `StatusDialogView`, and `SearchOdooView`.
  - **Responsibilities**: Shows modal `MessageBox` (honoring `AutomationDialogScope` and Win32 `MessageBoxW` fallback via `DialogPolicy`); toggles Search and Status panels between `HomeView` docked drawers and detached `Window`s.
  - **Callers**: `AppComposition.Dialogs`, `HomeView`, `ProfileManagerViewModel`, `HackFileManagerView`, `SearchOdooView`, `StatusDialogView`, `OdooSettingsViewModel`, `HackSettingsViewModel`, `HackUpdater`, `UiAutomationCommands`, `M3_1DialogPolicyTests`.
  - **Callees**: `MessageBox`, `HomeView`, `StatusDialogView`, `SearchOdooView`, `WindowHelper`, `AutomationDialogScope`, `UIStorage`, `UiDispatcher`, `user32.dll MessageBoxW`.

- **Name**: `Src/HackPDM/Common/EntryListGrouping.cs` (`EntryGroupHeader`, `EntryGroupTemplateSelector`, `EntryListGrouping`)
  - **Purpose**: Implements cross-platform entry grouping (`CollectionViewSource` on Windows vs flattened header+row `ListView` models on Uno Desktop).
  - **Responsibilities**: Groups entries by key selector, maintains `IsExpanded` + chevron glyph + count text on `EntryGroupHeader`, and selects header/row templates.
  - **Callers**: `GroupedEntryListController`, `HackFileManagerView`.
  - **Callees**: `EntryRow`, `WinUI.TableView.TableView` (`#if WINDOWS`).

- **Name**: `Src/HackPDM/Common/EntrySelectionLogic.cs` & `Src/HackPDM/Common/EntryTableView.cs` (`EntrySelectionLogic`, `EntryTableView : WinUI.TableView.TableView`)
  - **Purpose**: Fixes `WinUI.TableView` selection and rendering quirks on Uno/WinUI with deterministic click/Shift/Ctrl selection, batched updates, and custom selection highlights.
  - **Responsibilities**: `EntrySelectionLogic` plans single/toggle/Shift-range selections; `EntryTableView` intercepts row clicks, overlays crisp selection/hover visuals, avoids selection churn via `SetSelectionBatch`, and repairs `TableViewRow` layout via `[UnsafeAccessor]` on `!WINDOWS`.
  - **Callers**: `HackFileManagerView`, `GroupedEntryListController`, `ProfileManagerView`, `SearchOdooView`, `DependencyGraphView`, `OdooFileTypeManagerView`, `M4_2SearchAndCommonLogicTests`.
  - **Callees**: `EntrySelectionLogic`, `SelectionExtensions`, `UiHelpers`, `RowSizing`, `WinUI.TableView`.

- **Name**: `Src/HackPDM/Common/FilePickerService.cs` (`IFilePickerService`, `FilePickerService`)
  - **Purpose**: Abstracts WinRT/Uno file-open, file-save, and folder pickers with `MainWindow` HWND initialization on Windows.
  - **Responsibilities**: Wraps `FileOpenPicker`, `FileSavePicker`, and `FolderPicker`, initializing window handles on Windows.
  - **Callers**: `AppComposition.FilePickers`, `ProfileManagerViewModel`, `EntryPreviewController`, `HackSettingsViewModel`.
  - **Callees**: `Windows.Storage.Pickers.*`, `WinRT.Interop`, `HackApp.Window`.

- **Name**: `Src/HackPDM/Common/FolderIcon.xaml` & `Src/HackPDM/Common/FolderIcon.xaml.cs` (`FolderIcon : UserControl`)
  - **Purpose**: Vector folder icon control visualizing open/closed states, vault root, and Synced / LocalOnly (`+`) / RemoteOnly (dot) badges.
  - **Responsibilities**: Exposes `Origin`, `IsOpen`, `IsRoot`, `IconSize` dependency properties and toggles vector styles/badges.
  - **Callers**: `HackFileManagerView`, `DependencyGraphView`.
  - **Callees**: `FolderOriginKind` (`TreeData.cs`).

- **Name**: `Src/HackPDM/Common/MessageBox.xaml` & `Src/HackPDM/Common/MessageBox.xaml.cs` (`MessageBox : Page`, `MessageBoxButtons`, `MessageBoxIcon`, `DialogResult`)
  - **Purpose**: Asynchronous themed modal dialog window with keyboard shortcuts, automation hooks, and Windows native fallback.
  - **Responsibilities**: Renders dynamic buttons/icons, handles Enter/Escape, tracks `OpenDialogs` & `DialogChanged` + `RespondForAutomation(...)`, and falls back to Win32 `MessageBoxW` on Windows.
  - **Callers**: `DialogService`, `UiAutomationCommands` (`dialogs.*`).
  - **Callees**: `DialogPolicy`, `WindowHelper`, `UiDispatcher`, `user32.dll MessageBoxW`, `HackLogger`.

- **Name**: `Src/HackPDM/Common/NavigationTransitions.cs` (`NavigationSlideAxis`, `NavigationTransitions`)
  - **Purpose**: Applies subtle Windows Storyboard fade+slide transitions on page navigation while keeping Uno Desktop crisp and immediate.
  - **Responsibilities**: Animates `Opacity`/`TranslateTransform` on `#if WINDOWS` or clears transforms immediately on `!WINDOWS`.
  - **Callers**: `HomeView`.
  - **Callees**: `Microsoft.UI.Xaml.Media.Animation.Storyboard`.

- **Name**: `Src/HackPDM/Common/NavRailItem.cs` (`NavRailItem : Button`)
  - **Purpose**: Custom navigation-rail `Button` control with `Glyph`, `Label`, and `IsSelected` visual-state indicator.
  - **Responsibilities**: Exposes `GlyphProperty`, `LabelProperty`, `IsSelectedProperty`, transitioning between `Selected` and `Unselected` visual states.
  - **Callers**: `HomeView.xaml`, `Styles/HackControls.xaml` (`HackNavRailItemStyle`).
  - **Callees**: `VisualStateManager`.

- **Name**: `Src/HackPDM/Common/OperationViewModel.cs` (`RangeObservableCollection<T>`, `OperationViewModel : ObservableObject`)
  - **Purpose**: Shared MVVM base providing batched observable collections and guarded/reported async operation execution.
  - **Responsibilities**: `RangeObservableCollection<T>` provides `ReplaceAll`/`AddRange`; `OperationViewModel` provides `GuardAsync`, `RunOperationAsync`, `RunOnIdsAsync`, and `RemoteIds`.
  - **Callers**: `HackFileManagerViewModel`, `SearchOdooViewModel`, `HackFileManagerView`, `GroupedEntryListController`, `DependencyGraphViewModel`.
  - **Callees**: `IDialogService`, `IOperationReporter`, `EntryRow`, `HackLogger`.

- **Name**: `Src/HackPDM/Common/PaneSplitter.cs` (`PaneSplitter : UserControl`)
  - **Purpose**: Pointer-captured draggable horizontal/vertical splitter bar emitting drag deltas and completion notifications.
  - **Responsibilities**: Captures pointer drags, sets resize cursor on Windows, draws visual grip, and raises `DragDelta` / `DragCompleted`.
  - **Callers**: `HomeView`, `HackFileManagerView`, `DependencyGraphView`.
  - **Callees**: `Microsoft.UI.Input.InputSystemCursor`, `Application.Current.Resources`.

- **Name**: `Src/HackPDM/Common/PipWindow.xaml` & `Src/HackPDM/Common/PipWindow.xaml.cs` (`PipWindow : Window`)
  - **Purpose**: Compact always-on-top Picture-in-Picture preview window for inspecting selected entry/version thumbnails alongside CAD apps.
  - **Responsibilities**: Configures `CompactOverlay` on Windows (or `IsAlwaysOnTop` on Desktop), registers with `AutomationWindows`, displays preview/status text, and raises `ReturnRequested`.
  - **Callers**: `PreviewPipController`.
  - **Callees**: `WindowHelper.ApplyAppIcon`, `WindowStateTracker`, `AutomationWindows`, `AppComposition.Theme`.

- **Name**: `Src/HackPDM/Common/PreviewImageLoader.cs` (`IPreviewImageLoader`, `PreviewImageLoader`)
  - **Purpose**: Decodes entry preview byte arrays and extracts Windows shell file thumbnails into `ImageSource`.
  - **Responsibilities**: Decodes `byte[]` via `InMemoryRandomAccessStream` + `BitmapImage.SetSourceAsync`, or loads file thumbnails via `StorageFile.GetThumbnailAsync` on Windows with `EntryIcons` fallback on Unix.
  - **Callers**: `PreviewPipController`, `DependencyGraphView`.
  - **Callees**: `BitmapImage`, `InMemoryRandomAccessStream`, `StorageFile.GetThumbnailAsync`, `EntryIcons`.

- **Name**: `Src/HackPDM/Common/RowSizing.cs` (`GroupedEntryColumnWidths`, `RowSizing`)
  - **Purpose**: Scales list/table/tree row heights, font sizes, and grouped column widths dynamically from `AccessibilitySettings`.
  - **Responsibilities**: Tracks weak-referenced targets for `BaseHeight`, `BaseFontSize`, and `ScalesColumns` refreshed by `RefreshAll()`.
  - **Callers**: `HackFileManagerView`, `DependencyGraphView`, `EntryTableView`, `AccessibilityService`.
  - **Callees**: `AccessibilityService`, `UIStorage`, `Windows.UI.ViewManagement.UISettings`.

- **Name**: `Src/HackPDM/Common/SupplementalBindableMetadataProvider.cs` (`SupplementalBindableMetadataProvider`)
  - **Purpose**: `#if !WINDOWS` Uno metadata provider supplement supplying bindable accessors for third-party controls (`ToolTipService`, `TableViewFilterItem`).
  - **Responsibilities**: Wraps `Uno.UI.DataBinding.BindableMetadata.Provider` in `HackApp` constructor so bindings succeed on Desktop targets.
  - **Callers**: `HackApp` (`#if !WINDOWS`).
  - **Callees**: `Uno.UI.DataBinding.BindableMetadata`, `ToolTipService`, `WinUI.TableView.TableViewFilterItem`.

- **Name**: `Src/HackPDM/Common/TreeBranchGeometry.cs` & `Src/HackPDM/Common/TreeBranchGuides.cs` (`TreeBranchGeometry`, `TreeBranchGuides : Canvas`)
  - **Purpose**: Draws crisp tree-view connector lines and highlights active-path ancestry in `TreeView` controls.
  - **Responsibilities**: `TreeBranchGeometry` calculates ancestor continuation flags and segment coordinates; `TreeBranchGuides` pools `Line` elements on `TreeViewItem`s and toggles visibility via `ThemeService.ShowTreeBranchLines`.
  - **Callers**: `HackFileManagerView`, `DependencyGraphView`, `DirectoryTreeViewController`, `ThemeEditorViewModel`, `M4_2SearchAndCommonLogicTests`.
  - **Callees**: `TreeData`, `AppComposition.Theme`, `UIStorage`.

- **Name**: `Src/HackPDM/Common/TreeData.cs` (`FolderOriginKind`, `TreeData : ObservableObject`, `TreeViewExtensions`, `DirectoryTreeBuilder`)
  - **Purpose**: Observable tree-node view model and synchronous/sliced-async builder turning `DirectoryNode`s into `TreeViewNode`s.
  - **Responsibilities**: Exposes `DirectoryRef`, `Origin`, `IsRootNode`, `IsExpanded`, `HasUnrealizedChildren`, `SubfolderCountText`, `TooltipText`; builds tree structures asynchronously in slices and resolves nodes by full path.
  - **Callers**: `HackFileManagerView`, `DirectoryTreeViewController`, `DependencyGraphView`, `TreeBranchGuides`, `FolderIcon`, `FolderChangeBadgeOverlay`.
  - **Callees**: `DirectoryNode`, `DirectoryRef`, `DirectoryTreePlanNode`, `FolderOriginDisplay`, `PwaPaths`, `UiDispatcher`.

- **Name**: `Src/HackPDM/Common/UiDispatcher.cs` (`IUiDispatcher`, `UiDispatcher`, `UiThreadProgress<T>`)
  - **Purpose**: Dispatcher-thread marshaling abstraction with 75ms progress coalescing and low-priority UI slice yielding.
  - **Responsibilities**: Provides `RunOrPost`, `Post`, `InvokeAsync`, `YieldSliceAsync`, and `UiThreadProgress<T>`.
  - **Callers**: `AppComposition`, `HackFileManagerView*`, `DirectoryTreeViewController`, `GroupedEntryListController`, `FileWatcherCoordinator`, `StatusDialogViewModel`, `TreeData`, `UiThread`, `DialogService`, `MessageBox`, `Assets`.
  - **Callees**: `Microsoft.UI.Dispatching.DispatcherQueue`.

- **Name**: `Src/HackPDM/Common/UiHelpers.cs` (`IDockablePanel`, `SelectionExtensions`, `UiColors`, `CtsHelper`, `VisibilityExtensions`, `ThemeResources`, `ClipboardHelper`, `KeyboardHelper`, `BitmapImageLoader`, `VisualTreeExtensions`, `SafeComparableComparer`)
  - **Purpose**: Shared cross-feature UI utilities for docking panels, colors, cancellation sources, clipboard, keyboard modifiers, visual tree traversal, and null-safe sorting.
  - **Responsibilities**: Defines `IDockablePanel`, `CtsHelper`, `ClipboardHelper`, `KeyboardHelper`, `UiColors`, `FindAncestor<T>`, and `SafeComparableComparer`.
  - **Callers**: Nearly every View, ViewModel, and Controller across `Src/HackPDM`.
  - **Callees**: `Windows.ApplicationModel.DataTransfer.Clipboard`, `InputKeyboardSource`, `VisualTreeHelper`, `Application.Current.Resources`, `HackLogger`.

- **Name**: `Src/HackPDM/Common/WindowHelper.cs`, `Src/HackPDM/Common/WindowPresetPolicy.cs`, `Src/HackPDM/Common/WindowPresetService.cs` & `Src/HackPDM/Common/WindowStateTracker.cs`
  - **Purpose**: Manages secondary window creation, per-page adaptive sizing presets, work-area clamping, and debounced persistent window bounds.
  - **Responsibilities**: `WindowHelper` creates styled secondary windows (`CreateWindowAndPageAsync`), resolves `DisplayArea` work-area rects, and calls `user32.dll` (`GetWindowLong`/`SetWindowLong`/`GetDpiForWindow`/`LoadImage`/`SendMessage`); `WindowPresetPolicy`/`WindowPresetService` map and apply route presets; `WindowStateTracker` persists bounds to `UIStorage.WindowStates`.
  - **Callers**: `HackApp`, `HomeView`, `DialogService`, `HackFileManagerView`, `OdooFileTypeManagerView`, `PipWindow`, `MessageBox`, `M3_1WindowPresetTests`.
  - **Callees**: `UIStorage`, `X11WindowInterop`, `AutomationWindows`, `AppWindow`, `DisplayArea`, `user32.dll`, `HackLogger`.

- **Name**: `Src/HackPDM/Common/X11WindowInterop.cs` (`X11WindowInterop`, `#if HAS_UNO`)
  - **Purpose**: Linux X11 window interop synchronizing Uno's native render-child window dimensions and querying screen geometry.
  - **Responsibilities**: P/Invokes `libX11.so.6` (`XOpenDisplay`, `XQueryTree`, `XGetWindowAttributes`, `XResizeWindow`, `XMoveResizeWindow`, `XFlush`, `XCloseDisplay`) to resize top-level windows, keep child render surfaces aligned, and query screen dimensions.
  - **Callers**: `HackApp.OnLaunched`, `WindowHelper`, `WindowStateTracker`.
  - **Callees**: `libX11.so.6`, `Uno.UI.NativeElementHosting` / `WindowNative`.

### 3.12 Styles & Bundled Assets (`Src/HackPDM/Styles/`, `Src/HackPDM/Assets/`)

- **Name**: `Src/HackPDM/Styles/HackControls.xaml` (`ResourceDictionary`)
  - **Purpose**: Central Penpot/Material component style library defining surfaces, toolbars, banners, chips, buttons, tabs, tables, trees, and navigation rail styles.
  - **Responsibilities**: Defines `HackPaneTintedStyle`, `HackPaneOutlinedStyle`, `HackToolbarStyle`, `HackPaneTitleStyle`, `HackCaptionStyle`, `HackBanner{Info,Warning,Error}Style`, `HackOutlinedComboBoxStyle`, `PaneIconButtonStyle`, `PaneIconToggleButtonStyle`, `AssistChipButtonStyle`, `GroupedBarTextButtonStyle`, `GroupedSortHeaderButtonStyle`, `HackSecondaryTabForegroundSelectedBrush`, `TabView*`/`TableViewHeader*`/`TreeViewItem*` overrides, and `HackNavRailItemStyle` (directly synced by `WyrmpdmSync`).
  - **Callers**: `App.xaml`, all XAML views, `tools/WyrmpdmSync/Sync/XamlStyles.cs`.
  - **Callees**: Theme brush keys (`SurfaceBrush`, `HackSurfaceContainer*Brush`, `OutlineVariantBrush`, `PrimaryBrush`, etc.), `NavRailItem`, Uno Material `ToolkitResources`.

- **Name**: Root App Branding & Bundled Assets (`Src/HackPDM/Assets/`) — 12 root files + 579 subfolder icons
  - **Root files**: `Src/HackPDM/Assets/delete_image_button.png`, `Src/HackPDM/Assets/hackpdm-icon.ico`, `Src/HackPDM/Assets/loading.gif`, `Src/HackPDM/Assets/LockScreenLogo.scale-200.png`, `Src/HackPDM/Assets/SplashScreen.scale-200.png`, `Src/HackPDM/Assets/Square150x150Logo.scale-200.png`, `Src/HackPDM/Assets/Square44x44Logo.scale-200.png`, `Src/HackPDM/Assets/Square44x44Logo.targetsize-24_altform-unplated.png`, `Src/HackPDM/Assets/square_empty.png`, `Src/HackPDM/Assets/StoreLogo.png`, `Src/HackPDM/Assets/UnknownImage.png`, `Src/HackPDM/Assets/Wide310x150Logo.scale-200.png` (plus `Assets/ExtensionIcons/` [86], `Assets/FolderIcons/` [7], `Assets/Icons/` [456], `Assets/StatusIcons/` [30]).
  - **Purpose**: Bundled application icons, Windows Store/tile/splash branding, UI placeholders, file-extension thumbnails, folder icons, and PDM status overlays.
  - **Responsibilities**: Packaged as `Content` by `HackPDM.csproj`, indexed at compile time by `GenerateAssetMap` into `AssetMap.g.cs` (`HackPDM.Common.Assets.BundledImages`), and referenced by MSIX/installer/desktop packaging.
  - **Callers**: `Common/Assets.cs`, `Common/WindowHelper.cs`, `Package.appxmanifest`, `HackPDM.csproj`, `installer/HackPDM.iss`, `packaging/linux/install-desktop-entry.sh`.
  - **Callees**: None (static binary/vector assets).

---

## 4. Core Library (`Src/HackPDM.Core`)

UI-framework-agnostic .NET 10 class library (`AllowUnsafeBlocks=true`) containing 101 C# source files, `HackPDM.Core.csproj`, and `lib/SolidWorks.Interop.swdocumentmgr.dll`. Exposes internals to `HackPDM` and `HackPDM.Tests`.

### 4.1 Project Definition & Native Interop

- **Name**: `Src/HackPDM.Core/HackPDM.Core.csproj`
  - **Purpose**: Defines the UI-independent .NET 10 library build, NuGet dependencies, friend assemblies, and SolidWorks COM interop reference.
  - **Responsibilities**: Declares `TargetFramework=net10.0`, `AllowUnsafeBlocks=true`, `InternalsVisibleTo` (`HackPDM`, `HackPDM.Tests`), NuGet packages (`Meziantou.Framework.Win32.CredentialManager` 1.7.15, `System.IO.Hashing` 10.0.12, `System.Security.Cryptography.ProtectedData` 10.0.12), and reference to `lib/SolidWorks.Interop.swdocumentmgr.dll`.
  - **Callers**: `Src/HackPDM/HackPDM.csproj`, `Src/HackPDM.Tests/HackPDM.Tests.csproj`, `tools/WyrmpdmSync/WyrmpdmSync.csproj`, `HackPDM.sln`.
  - **Callees**: .NET 10 SDK, NuGet packages, `Src/HackPDM.Core/lib/SolidWorks.Interop.swdocumentmgr.dll`.

- **Name**: `Src/HackPDM.Core/lib/SolidWorks.Interop.swdocumentmgr.dll`
  - **Purpose**: Primary Interop Assembly (PIA) exposing SolidWorks Document Manager COM interfaces (`SwDMClassFactory`, `SwDMApplication`, `SwDMDocument`) on Windows.
  - **Responsibilities**: Enables high-speed Windows COM reading of SolidWorks references, configurations, custom properties, and preview bitmaps when SolidWorks Document Manager and a valid `swdocmgr_key` are available.
  - **Callers**: `Src/HackPDM.Core/SolidWorks/SWDocMgr.cs`, `Src/HackPDM.Core/HackPDM.Core.csproj`.
  - **Callees**: Windows COM / SolidWorks Document Manager runtime (`SwDocumentMgr.dll`).

### 4.2 Core Automation (`Src/HackPDM.Core/Automation/`)

- **Name**: `Src/HackPDM.Core/Automation/AutomationBridgeServer.cs` (`AutomationBridgeServer`)
  - **Purpose**: Hosts the local current-user-only named-pipe / Unix-domain-socket JSON-RPC 2.0 server and discovery file lifecycle.
  - **Responsibilities**: Enforces `ProtocolVersion="1.0"`, `MaxConnections=8`, `MaxLineBytes=32 MiB`, `ChannelCapacity=2000` (`DropOldest`), `CurrentUserOnly` ACLs, atomic `0600` `<Data>/automation/bridge-<pid>.json` discovery lifecycle, token handshake (`initialize`), `ping`, `commands.list`, concurrent `commands.invoke`, `events.subscribe`/`unsubscribe`, and `$/cancelRequest`.
  - **Callers**: `Src/HackPDM/Automation/AutomationHost.cs`, `AutomationTests`, `AutomationBridgeHardeningTests`, `CoreAutomationCommandsTests`.
  - **Callees**: `AutomationRegistry`, `AutomationOptions`, `AutomationEventHub`, `HackDefaults.ClientVersion`, `HackLogger`, `AppDataPaths`, `NamedPipeServerStream`.

- **Name**: `Src/HackPDM.Core/Automation/AutomationCommand.cs` (`AutomationHints`, `AutomationCommandInfo`, `IAutomationCommand`, `DelegateAutomationCommand`, `AutomationContext`, `AutomationException`, `AutomationErrorCodes`, `AutomationResult`, `AutomationArgs`)
  - **Purpose**: Defines core automation command contracts, behavior hints, typed argument reader, context, and structured result/error types.
  - **Responsibilities**: Maps `AutomationHints` flags to `AutomationCommandInfo` schemas, validates/coerces typed arguments (`AutomationArgs`), and defines standard error codes.
  - **Callers**: `AutomationRegistry`, `CoreAutomationCommands*`, `AutomationBridgeServer`, `UiAutomationCommands*`, `AutomationTests`.
  - **Callees**: `AutomationJson`, `SchemaBuilder`, `AutomationEventHub`.

- **Name**: `Src/HackPDM.Core/Automation/AutomationDialogScope.cs` (`AutomationDialogMode`, `CapturedDialog`, `AutomationDialogScope`)
  - **Purpose**: Propagates per-invocation modal dialog handling policy via `AsyncLocal` without affecting human UI clicks.
  - **Responsibilities**: Parses `show`/`auto_ok`/`auto_accept`/`auto_decline`, records `CapturedDialog`s, and auto-answers prompts via `TryAutoAnswer`.
  - **Callers**: `CoreAutomationCommands.RunOperationAsync`, `UiAutomationCommands`, `MessageBox.xaml.cs`, `DialogService.cs`, `AutomationTests`.
  - **Callees**: `PdmEnums` (`DialogResult`, `MessageBoxButtons`, `MessageBoxIcon`).

- **Name**: `Src/HackPDM.Core/Automation/AutomationEventHub.cs` (`AutomationEvent`, `AutomationEventHub`)
  - **Purpose**: Thread-safe bounded event bus backing `events.poll`, `events.wait`, and `events.subscribe`.
  - **Responsibilities**: Assigns monotonic sequence numbers (`seq`), caps backlog (`capacity = 2000`), and supports prefix-filtered polling, waiting, and channel fan-out.
  - **Callers**: `AutomationRegistry`, `AutomationContext.Emit`, `AutomationBridgeServer`, `AutomationPluginLoader`, `AutomationHost`, `AutomationTests`.
  - **Callees**: `System.Threading.Channels`, `AutomationJson`.

- **Name**: `Src/HackPDM.Core/Automation/AutomationJson.cs` (`AutomationJson`, `SnapshotLimits`)
  - **Purpose**: Safely serializes arbitrary .NET/UI/Odoo objects and cycles into depth/size-capped JSON nodes and converts typed arguments.
  - **Responsibilities**: Enforces `SnapshotLimits`, guards against cycles/opaque handles/getter exceptions, converts `OdooRow`/`JsonElement`, and powers `ConvertTo`.
  - **Callers**: `AutomationBridgeServer`, `AutomationCommand`, `AutomationEventHub`, `AutomationRegistry`, `ViewModelAutomation`, `AutomationTests`.
  - **Callees**: `OdooValues` (`OdooRow`), `System.Reflection`, `System.Text.Json`.

- **Name**: `Src/HackPDM.Core/Automation/AutomationOptions.cs` (`AutomationOptions`)
  - **Purpose**: Loads opt-in bridge startup switches, token/pipe settings, and execution policy from environment variables and `ISettingsProvider`.
  - **Responsibilities**: Parses `HACKPDM_AUTOMATION*` env vars (overriding `settings.json`), enforces `>= 16`-char token or generates random 32-byte hex, parses `HACKPDM_AUTOMATION_DENY`, and resolves `DiscoveryDirectory`.
  - **Callers**: `AutomationBridgeServer`, `AutomationHost`, `AutomationTests`, `AutomationBridgeHardeningTests`.
  - **Callees**: `AppDataPaths`, `ISettingsProvider`, `AutomationPolicy`, `RandomNumberGenerator`.

- **Name**: `Src/HackPDM.Core/Automation/AutomationPlugins.cs` (`IAutomationPlugin`, `AutomationPluginContext`, `AutomationPluginLoader`)
  - **Purpose**: Discovers and initializes external in-process automation plugins from `HACKPDM_AUTOMATION_PLUGINS`.
  - **Responsibilities**: Scans specified `.dll` files or directories via `AssemblyLoadContext.Default`, invokes `IAutomationPlugin.Initialize`, logs, and emits `plugin.loaded`.
  - **Callers**: `AutomationHost.Initialize`.
  - **Callees**: `AutomationRegistry`, `AutomationOptions`, `AutomationEventHub`, `HackLogger`, `AssemblyLoadContext`.

- **Name**: `Src/HackPDM.Core/Automation/AutomationRegistry.cs` (`AutomationPolicy`, `AutomationRegistry`)
  - **Purpose**: Central thread-safe command catalog, policy enforcer, execution pipeline, and built-in discovery/event command registrar.
  - **Responsibilities**: Registers 4 built-ins (`automation.list`, `automation.describe`, `events.poll`, `events.wait`), enforces `ReadOnly`/`AllowDestructive`/`Denied`/`RequiresUi`/`RequiresLogin` gates, and raises `Invoked`.
  - **Callers**: `AutomationBridgeServer`, `CoreAutomationCommands`, `AutomationHost`, `UiAutomationCommands*`, `AutomationTests`, `AutomationRegistryHardeningTests`.
  - **Callees**: `AutomationCommand`, `AutomationEventHub`, `AutomationJson`, `HackDefaults`, `OdooDefaults`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Automation/CoreAutomationCommands.cs` (`OperationOutcome`, `CoreAutomationServices`, `CoreAutomationCommands`)
  - **Purpose**: Entry point for registering all 51 core commands and shared PDM operation tracking/serialization helpers.
  - **Responsibilities**: Delegates to `RegisterVault`, `RegisterOdoo`, `RegisterPdm`; implements `RunOperationAsync` (dialog scope, cancellation, state refresh, `operation.*` events, log tail capture) and `EntryToJson`.
  - **Callers**: `AutomationHost.Initialize`, `CoreAutomationCommandsTests`, `AutomationRegistryHardeningTests`, `M4_1CoreHardeningTests`.
  - **Callees**: `CoreAutomationCommands.Vault.cs`, `CoreAutomationCommands.Odoo.cs`, `CoreAutomationCommands.Pdm.cs`, `AutomationDialogScope`, `AutomationRegistry`, `EntryRow`.

- **Name**: `Src/HackPDM.Core/Automation/CoreAutomationCommands.Odoo.cs` (`CoreAutomationCommands` partial, 12 `odoo.*` commands)
  - **Purpose**: Exposes direct Odoo JSON-RPC model metadata, queries, CRUD, and generic `object.execute` / `/jsonrpc` calls to automation.
  - **Responsibilities**: Registers `odoo.models`, `odoo.version`, `odoo.search_read`, `odoo.search`, `odoo.search_count`, `odoo.read`, `odoo.fields_get`, `odoo.create`, `odoo.write`, `odoo.unlink`, `odoo.execute`, and `odoo.call`.
  - **Callers**: `CoreAutomationCommands.Register`, `AutomationRegistryHardeningTests`.
  - **Callees**: `OdooRpc`, `OdooDefaults`, `OdooDomain`.

- **Name**: `Src/HackPDM.Core/Automation/CoreAutomationCommands.Pdm.cs` (`CoreAutomationCommands` partial, 15 `pdm.*` commands)
  - **Purpose**: Exposes PDM workflow operations (get latest, checkout, undo checkout, commit, commit preview, delete, restore, permanent delete, resume download, admin check) to automation.
  - **Responsibilities**: Registers `pdm.get_latest`, `pdm.checkout`, `pdm.undo_checkout`, `pdm.commit`, `pdm.commit_preview`, `pdm.delete`, `pdm.restore`, `pdm.permanent_delete`, `pdm.is_admin`, `pdm.plan_version_download`, `pdm.download_versions`, `pdm.resumable_download`, `pdm.resume_download`, `pdm.clear_resumable_download`, `pdm.has_active_commit`.
  - **Callers**: `CoreAutomationCommands.Register`, `CoreAutomationCommandsTests`, `M4_1CoreHardeningTests`.
  - **Callees**: `IPdmWorkflowService`, `IEntryListService`, `PwaPaths`, `HackFile`, `RunOperationAsync`.

- **Name**: `Src/HackPDM.Core/Automation/CoreAutomationCommands.Vault.cs` (`CoreAutomationCommands` partial, 24 vault/session/search/graph/settings/log commands)
  - **Purpose**: Exposes read and targeted write commands over session state, directories, entries, versions, local files, search, dependency graph, path conversion, config, settings, and client logs.
  - **Responsibilities**: Registers `session.*`, `dirs.*`, `entries.*`, `files.*`, `search.*`, `graph.load`, `paths.convert`, `config.get`, conditional `settings.get`/`settings.set`, and `logs.tail`.
  - **Callers**: `CoreAutomationCommands.Register`, `CoreAutomationCommandsTests`, `M4_1CoreHardeningTests`.
  - **Callees**: `OdooDefaults`, `OdooRpc`, `HpDirectory`, `HpEntry`, `HpVersion`, `IDirectoryTreeService`, `IEntryListService`, `IEntryDetailsService`, `IEntryFileService`, `IEntrySearchService`, `IPdmWorkflowService`, `DependencyGraphLoader`, `PwaPaths`, `ShellLauncher`, `ISettingsProvider`, `HackLogger`, `AppDataPaths`.

- **Name**: `Src/HackPDM.Core/Automation/PngEncoder.cs` (`PngEncoder`)
  - **Purpose**: Encodes raw BGRA8888 pixel buffers into standard RGBA PNG byte arrays off the UI thread.
  - **Responsibilities**: Unpremultiplies alpha and writes PNG signature, `IHDR`, zlib `IDAT`, `IEND`, and CRC-32.
  - **Callers**: `UiInspector.Capture.cs`, `PngEncoderTests`.
  - **Callees**: `System.IO.Compression.ZLibStream`, `System.IO.Hashing.Crc32`.

- **Name**: `Src/HackPDM.Core/Automation/SchemaBuilder.cs` (`SchemaBuilder`)
  - **Purpose**: Fluent JSON Schema builder for automation command `inputSchema` definitions.
  - **Responsibilities**: Builds `type: "object"` schemas with typed fields, `required` arrays, `@enum` constraints, and `additionalProperties`.
  - **Callers**: `AutomationRegistry`, `CoreAutomationCommands*`, `UiAutomationCommands*`.
  - **Callees**: `System.Text.Json.Nodes`.

### 4.3 Configuration & Logging (`Src/HackPDM.Core/Configuration/`)

- **Name**: `Src/HackPDM.Core/Configuration/AppDataPaths.cs` (`AppDataPaths`)
  - **Purpose**: Resolves platform-standard configuration and local data root directories for HackPDM.
  - **Responsibilities**: Resolves `Config` (`HACKPDM_CONFIG_DIR` or `ApplicationData`/Unix `~/.config` + `HackPDM`) and `Data` (`HACKPDM_DATA_DIR` or `LocalApplicationData`/Unix `~/.local/share` + `HackPDM`).
  - **Callers**: `AppSettings`, `HackLogger`, `AutomationOptions`, `DownloadResumeStore`, `CoreAutomationCommands.Vault.cs`, `Assets.cs`, `Program.cs`, `PlatformCompatibilityTests`.
  - **Callees**: `System.Environment`, `System.IO.Path`.

- **Name**: `Src/HackPDM.Core/Configuration/AppSettings.cs` (`AppSettingsJsonContext`, `ISettingsProvider`, `JsonFileSettingsProvider`)
  - **Purpose**: Thread-safe, cross-process-synchronized JSON file replacement for UWP/WinUI `LocalSettings`.
  - **Responsibilities**: Stores settings in `<Config>/settings.json` with AOT source-generated JSON, cross-process named `Mutex`, atomic writes via `FileOps.WriteAtomic`, external modification merge/reload, corrupt-file backup, overwrite protection, and `ImportMissing` migration.
  - **Callers**: `AppSettingsBackend.cs`, `AppSettingsStore.cs`, `HackDefaults`, `OdooDefaults`, `CoreAutomationCommands.Vault.cs`, `JsonFileSettingsProviderTests`, `M3_1AppSettingsStoreTests`.
  - **Callees**: `AppDataPaths`, `LocalFileWriter` (`FileOps`), `HackLogger`, `System.Threading.Mutex`, `System.Text.Json`.

- **Name**: `Src/HackPDM.Core/Configuration/ColorNames.cs` (`ColorNames`)
  - **Purpose**: Maps legacy named UI status/accent colors and parses hex/named strings to packed ARGB integers.
  - **Responsibilities**: Defines `StandardColors` map and `TryParse` for named colors, `#RGB`, `#RRGGBB`, `#AARRGGBB`.
  - **Callers**: `UiSettings`, `Converters.cs`, `UiHelpers.cs`.
  - **Callees**: `System.Globalization`.

- **Name**: `Src/HackPDM.Core/Configuration/HackDefaults.cs` (`HackDefaults`)
  - **Purpose**: Singleton repository of client workspace and behavioral defaults backed by `ISettingsProvider`.
  - **Responsibilities**: Manages `ClientVersion`, `PwaPathAbsolute`, `PwaPathRelative`, `ByteSizeMultiplier`, `PersistDownloadResume`, `StatusLogMaxCount`, etc., persisting via attached `ISettingsProvider`.
  - **Callers**: `AppComposition`, `PwaPaths`, `DownloadResumeStore`, `AutomationRegistry`, `AutomationBridgeServer`, `CoreAutomationCommands.Vault`, `EntryListService`, `CommitStaging`, `ProfileStore`, `HackSettingsViewModel`, `HackPDM.Tests`.
  - **Callees**: `ISettingsProvider`, `PdmConstants`.

- **Name**: `Src/HackPDM.Core/Configuration/HackLogger.cs` (`HackLogLevel`, `LogRedactor`, `HackLogger`)
  - **Purpose**: Asynchronous rolling file logger with secret/credential redaction and crash-dump diagnostics.
  - **Responsibilities**: Drains unbounded `Channel<string>` batches to `<Data>/logs/hackpdm-yyyyMMdd.log`, rotates at 10 MiB (keeping 10 files), honors `HACKPDM_LOG_LEVEL`, redacts passwords/tokens/cookies/URL userinfo/large base64 (`LogRedactor`), and writes crash dumps (`WriteCrashDump`).
  - **Callers**: Used across nearly all `HackPDM.Core` and `Src/HackPDM` modules, `CoreAutomationCommands.Vault` (`logs.tail`), `HackLoggerTests`.
  - **Callees**: `AppDataPaths`, `LocalFileWriter`, `System.Threading.Channels`.

- **Name**: `Src/HackPDM.Core/Configuration/UiSettings.cs` (`Vector4<T>`, JSON converters, layout/column/theme enums, `WindowPresetKeys`, `OdooEntryColumns`, `ColorSettingsData`, `WindowConfigData`, `WindowSettingsData`, `WorkspaceLayoutSettings`, `AccessibilitySettings`, `AppUiConfig`, `AppUiConfigJsonContext`)
  - **Purpose**: Defines the AOT source-generated UI/workspace/accessibility/window/color configuration schema stored in `ui-config.json`.
  - **Responsibilities**: Provides safe enum JSON converters, clamps/sanitizes workspace layout & window bounds, defines accessibility text-size scaling, and holds root `AppUiConfig`.
  - **Callers**: `AppSettingsBackend.cs`, `AppSettingsStore.cs`, `WindowPreset*`, `AccessibilityService.cs`, `WorkspaceLayout*`, `EntryColumnLayoutPolicy.cs`, `Themes/*`, `Settings/*`, `UiSettingsTests`, `Vector4Tests`, `M3_1AppSettingsStoreTests`, `M4_2FileManagerPolicyTests`.
  - **Callees**: `ThemeSettings`, `GraphTheme`, `ColorNames`, `PdmConstants`.

### 4.4 Cross-Platform Credentials (`Src/HackPDM.Core/Credentials/`)

- **Name**: `Src/HackPDM.Core/Credentials/ICredentialStore.cs` (`StoredCredential`, `ICredentialStore`, `CredentialSecretPayload`, `CredentialEntry`, `CredentialJsonContext`, `CredentialSecret`)
  - **Purpose**: Defines the OS credential store abstraction and shared AOT-safe UTF-8 JSON credential payload serializer.
  - **Responsibilities**: Declares `Save`/`Load`/`Delete` and packs/unpacks `(UserName, Password)` payloads with legacy fallback decoding.
  - **Callers**: `CrossPlatformCredentialManager`, `WindowsCredentialStore`, `MacKeychainStore`, `SecretServiceStore`, `CredentialStoreTests`.
  - **Callees**: `System.Text.Json`.

- **Name**: `Src/HackPDM.Core/Credentials/CrossPlatformCredentialManager.cs` (`CrossPlatformCredentialManager`)
  - **Purpose**: Public facade selecting the active platform keychain or `HACKPDM_CREDENTIAL_STORE=file` fallback and transparently migrating legacy fallback credentials.
  - **Responsibilities**: Routes Windows -> `WindowsCredentialStore`, macOS -> `MacKeychainStore`, Linux -> `SecretServiceStore`; migrates legacy `~/.hackpdm/credentials.dat`; secures fallback file with DPAPI + `advapi32.dll` user ACL on Windows or `0600` + AES-CBC on Unix under cross-process locking.
  - **Callers**: `OdooDefaults`, `OdooSettingsViewModel`, `CredentialStoreTests`, `PlatformCompatibilityTests`.
  - **Callees**: `WindowsCredentialStore`, `MacKeychainStore`, `SecretServiceStore`, `ICredentialStore`, `CredentialSecret`, `HackLogger`, `ProtectedData`, `advapi32.dll`, `Aes`.

- **Name**: `Src/HackPDM.Core/Credentials/WindowsCredentialStore.cs` (`WindowsCredentialStore`, `CredentialLog`)
  - **Purpose**: `ICredentialStore` adapter backed by Windows Credential Manager (`Meziantou.Framework.Win32.CredentialManager`).
  - **Responsibilities**: Saves, loads, and deletes `Generic` credentials scoped to `CredentialPersistence.LocalMachine`.
  - **Callers**: `CrossPlatformCredentialManager`, `CredentialStoreTests`.
  - **Callees**: `Meziantou.Framework.Win32.CredentialManager`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Credentials/MacKeychainStore.cs` (`MacKeychainStore`)
  - **Purpose**: `ICredentialStore` adapter calling macOS `Security.framework` and `CoreFoundation.framework` P/Invoke APIs.
  - **Responsibilities**: Queries, adds/updates, and deletes generic passwords (`SecItemAdd`, `SecItemCopyMatching`, `SecItemUpdate`, `SecItemDelete`).
  - **Callers**: `CrossPlatformCredentialManager`, `CredentialStoreTests`.
  - **Callees**: `Security.framework`, `CoreFoundation.framework`, `CredentialSecret`.

- **Name**: `Src/HackPDM.Core/Credentials/SecretServiceStore.cs` (`SecretServiceStore`)
  - **Purpose**: `ICredentialStore` adapter calling Linux `libsecret-1.so.0` and `libglib-2.0.so.0` via P/Invoke.
  - **Responsibilities**: Defines schema `org.hackpdm.Credential`, calls `secret_password_{store,lookup,clear}_sync`, and detects unavailable DBus/Secret Service daemons cleanly.
  - **Callers**: `CrossPlatformCredentialManager`, `CredentialStoreTests`.
  - **Callees**: `libsecret-1.so.0`, `libglib-2.0.so.0`, `CredentialSecret`, `HackLogger`.

### 4.5 Dependency Graph Engine (`Src/HackPDM.Core/Graph/`)

- **Name**: `Src/HackPDM.Core/Graph/DependencyGraph.cs` (`GraphDirection`, `GraphNode`, `GraphEdge`, `DependencyGraph`)
  - **Purpose**: Immutable graph domain data structures representing files, directories, and parent/child BOM relationships.
  - **Responsibilities**: Holds root ids, direction (`Children`, `Parents`, `Both`), `GraphNode` metadata, and directed `GraphEdge`s.
  - **Callers**: `DependencyGraphLoader`, `GraphFilter`, `GraphLayout`, `CoreAutomationCommands.Vault`, `FileManagerState`, `Src/HackPDM/Graph/*`, `Graph*Tests`.
  - **Callees**: None (pure domain models).

- **Name**: `Src/HackPDM.Core/Graph/DependencyGraphLoader.cs` (`DependencyGraphLoader`)
  - **Purpose**: Fetches and parses a dependency graph around one or more entries from Odoo.
  - **Responsibilities**: Calls `OdooRpc.ExecuteAsync<OdooRow>("hp.entry", "dependency_graph", [entryIds, dir])` and parses `nodes`, `edges`, `roots`, `truncated` into `DependencyGraph`.
  - **Callers**: `CoreAutomationCommands.Vault` (`graph.load`), `DependencyGraphViewModel`, `DependencyGraphLoaderTests`.
  - **Callees**: `OdooRpc`, `OdooValues` (`OdooRow`), `DependencyGraph`.

- **Name**: `Src/HackPDM.Core/Graph/GraphLayoutModels.cs` (`LayoutOptions`, `NodeBox`, `EdgeRoute`, `GraphLayoutResult`)
  - **Purpose**: Holds configuration options and geometric outputs (`NodeBox`, `EdgeRoute`, canvas bounds) for graph arrangement.
  - **Responsibilities**: Stores node padding, layer gaps, box bounds, edge control points, and arrow tips.
  - **Callers**: `GraphLayout`, `GraphLayerAssigner`, `GraphCoordinateAssigner`, `GraphEdgeRouter`, `LinkPath`, `LinkRaster`, `Src/HackPDM/Graph/*`.
  - **Callees**: `DependencyGraph`.

- **Name**: `Src/HackPDM.Core/Graph/GraphLayout.cs` (`GraphLayout`)
  - **Purpose**: Executes the Sugiyama-style layered DAG/cyclic graph layout pipeline and computes size-scaled box geometry.
  - **Responsibilities**: Handles `Children`, `Parents`, and `Both` directions; breaks cycles, assigns layers, inserts dummy nodes, minimizes crossings, assigns coordinates, routes edges around boxes, and scales box sizes.
  - **Callers**: `DependencyGraphViewModel`, `NodeGraphView`, `GraphLayoutTests`, `GraphThemeTests`.
  - **Callees**: `GraphLayerAssigner`, `GraphCrossingMinimizer`, `GraphCoordinateAssigner`, `GraphEdgeRouter`, `GraphLayoutModels`, `GraphTheme`, `DependencyGraph`.

- **Name**: `Src/HackPDM.Core/Graph/GraphLayerAssigner.cs` (`GraphLayerAssigner`)
  - **Purpose**: Performs cycle removal and longest-path / balanced layer assignment with cycle depth guards.
  - **Responsibilities**: Identifies back edges via DFS and assigns integer layers safely on cyclic or multi-root graphs.
  - **Callers**: `GraphLayout`.
  - **Callees**: `DependencyGraph`.

- **Name**: `Src/HackPDM.Core/Graph/GraphCrossingMinimizer.cs` (`GraphCrossingMinimizer`)
  - **Purpose**: Reorders nodes within layers via barycenter/median sweeps and adjacent swaps to minimize edge crossings.
  - **Responsibilities**: Runs forward/backward sweeps across layers including dummy corridor nodes.
  - **Callers**: `GraphLayout`.
  - **Callees**: `GraphLayoutModels`.

- **Name**: `Src/HackPDM.Core/Graph/GraphCoordinateAssigner.cs` (`GraphCoordinateAssigner`)
  - **Purpose**: Computes concrete `(X, Y)` positions for nodes and dummy bends while respecting column widths and node heights.
  - **Responsibilities**: Aligns parents with children, avoids node overlaps, and separates disconnected components.
  - **Callers**: `GraphLayout`.
  - **Callees**: `GraphLayoutModels`.

- **Name**: `Src/HackPDM.Core/Graph/GraphEdgeRouter.cs` (`GraphEdgeRouter`, `EdgeChain`)
  - **Purpose**: Converts dummy-node chains and back edges into smooth/corridor-routed polyline/cubic waypoints.
  - **Responsibilities**: Collapses dummy waypoints, clears widest boxes on back-edges, emits corridor bends, and computes arrow tips.
  - **Callers**: `GraphLayout`.
  - **Callees**: `GraphLayoutModels`.

- **Name**: `Src/HackPDM.Core/Graph/GraphFilter.cs` (`GraphLimits`, `FilteredGraph`, `GraphFilter`)
  - **Purpose**: Filters large dependency graphs by depth, per-node child breadth, and target `paths_to` reachability.
  - **Responsibilities**: Prunes `Children`/`Parents`/`Both` subtrees up to `Depth`, caps siblings at `Breadth`, and isolates paths to selected targets.
  - **Callers**: `DependencyGraphViewModel`, `GraphFilterTests`.
  - **Callees**: `DependencyGraph`.

- **Name**: `Src/HackPDM.Core/Graph/GraphTheme.cs` (`HeaderStyle`, `LinkStyle`, `NodeKind`, `GraphPalette`, `GraphForm`, `GraphTheme`, `GraphThemes`)
  - **Purpose**: Derives dependency graph visual styles (colors, node kind accents, typography, spacing, header/link style) from `ThemePresets` and `ThemeSettings`.
  - **Responsibilities**: Maps extensions to `NodeKind`, selects readable header contrast, and resolves `GraphPalette`/`GraphForm`/`GraphTheme`.
  - **Callers**: `GraphLayout`, `LinkRaster`, `UiSettings`, `ThemeService`, `Src/HackPDM/Graph/*`, `GraphThemeTests`, `UiSettingsTests`, `M3_2GraphLogicTests`.
  - **Callees**: `ThemePresets`, `MaterialRoles`, `ThemeSettings`, `ColorNames`.

- **Name**: `Src/HackPDM.Core/Graph/LinkPath.cs` (`ILinkPathSink`, `LinkPath`)
  - **Purpose**: Converts routed `EdgeRoute` waypoints into Bezier/line geometry emitted into an `ILinkPathSink`.
  - **Responsibilities**: Emits `MoveTo`, `LineTo`, `CubicTo`, or elbow segments (`LinkStyle.Curves` vs `Elbows`).
  - **Callers**: `LinkRaster`, `NodeGraphView`, `LinkRasterTests`.
  - **Callees**: `GraphLayoutModels`, `GraphTheme`.

- **Name**: `Src/HackPDM.Core/Graph/LinkRaster.cs` (`LinkRasterRequest`, `RasterBox`, `LinkRasterImage`, `LinkRaster`)
  - **Purpose**: Off-thread CPU software rasterizer drawing dependency graph grid lines, node fill masks, and anti-aliased edge curves into premultiplied BGRA buffers.
  - **Responsibilities**: Scales output up to maximum canvas caps, clips to visible tiles, renders background grid + links + masked node shadows, and supports `CancellationToken`.
  - **Callers**: `NodeGraphView`, `LinkRasterTests`.
  - **Callees**: `LinkPath`, `GraphLayoutModels`, `GraphTheme`.

### 4.6 Odoo Transport & Typed Models (`Src/HackPDM.Core/Odoo/`)

- **Name**: `Src/HackPDM.Core/Odoo/JsonRpc.cs` (`JsonRpcRequest`, `JsonRpcParams`, `JsonRpcResponse`, `JsonRpcError`, `JsonRpcData`)
  - **Purpose**: Defines JSON-RPC 2.0 wire envelopes and executes HTTP POST `/jsonrpc` requests via `OdooTransport`.
  - **Responsibilities**: Serializes `service`/`method`/`args`, parses `result` vs `error` envelopes, and enforces timeouts.
  - **Callers**: `OdooRpc`, `RpcConnectionReuseTests`, `MockOdooServer`.
  - **Callees**: `OdooTransport`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Odoo/OdooTransport.cs` (`OdooTransport`)
  - **Purpose**: Hand-written reflection-free `Utf8JsonWriter` / `JsonDocument` serializer and pooled HTTP/1.1 / Werkzeug HTTP/1.0-tolerant `SocketsHttpHandler` pipeline.
  - **Responsibilities**: Serializes `OdooDomain`, dictionaries, arrays, primitives, and `HpRecord` values without reflection (AOT-safe) and handles Werkzeug HTTP/1.0 connection closes safely.
  - **Callers**: `JsonRpc`, `OdooRpc`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `SocketsHttpHandler`, `System.Text.Json`, `OdooDomain`, `OdooValues`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Odoo/OdooEndpoint.cs` (`OdooEndpoint`, `OdooConnection`)
  - **Purpose**: Parses, normalizes, and security-validates Odoo server addresses, ports, schemes, and URLs.
  - **Responsibilities**: Defaults to HTTPS; rejects plain HTTP on non-loopback hosts unless `allowPlainHttp` (`!OdooUseHttps`); strips/rejects embedded userinfo, query strings, fragments, and invalid ports; exposes `BuildUrl`, `ResolveEndpoint`, `InsecureReason`, `CorrectOdooAddress`, `CorrectOdooPort`.
  - **Callers**: `OdooDefaults`, `OdooRpc`, `ProfileManagerViewModel`, `OdooSettingsLogic`, `OdooSettingsViewModel`, `OdooEndpointTests`.
  - **Callees**: `System.Uri`, `System.Net.IPAddress`.

- **Name**: `Src/HackPDM.Core/Odoo/OdooDefaults.cs` (`OdooConnectionSettings`, `OdooLookupCache`, `OdooDefaults`)
  - **Purpose**: Holds active Odoo session credentials, connection configuration, workstation node registration, and cached server lookup tables.
  - **Responsibilities**: Manages `OdooUrl`, `OdooDb`, `OdooUser`, `OdooPass` (persisted via `CrossPlatformCredentialManager`), `OdooId`, `MyNode`, and `OdooLookupCache` (`HpNodes`, `MyNode`, `HpDirectoryRoot`, `HpUsers`, `HpProperties`, `HpTypes`, `HpCategories`, `HpEntryNameFilters`, `HpSettings`, `ExtToType`, `ExtToCat`, `ExtToProp`, `IdToProp`, `IdToUser`, `NameToCategory`); serializes concurrent `InitializeLoginAsync` calls.
  - **Callers**: `AppComposition`, `OdooRpc`, `LoginSession`, `ProfileStore`, `PdmWorkflowService*`, `CommitOperations`, `CommitStaging`, `CheckoutOperations`, `DownloadOperations`, `DirectoryTreeService`, `EntryListService`, `EntryDetailsService`, `EntrySearchService`, `CoreAutomationCommands*`, `Src/HackPDM/Login/*`, `Src/HackPDM/Settings/*`, `HackPDM.Tests`.
  - **Callees**: `OdooRpc`, `OdooEndpoint`, `CrossPlatformCredentialManager`, `HpLookupModels`, `HpDirectory`, `ISettingsProvider`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Odoo/OdooDomain.cs` (`Operators`, `OperatorNames`, `DomainTerm`, `OdooDomain`)
  - **Purpose**: Fluent immutable builder for Odoo prefix-notation search domains (`[field, op, value]`, `&`, `|`, `!`).
  - **Responsibilities**: Constructs typed terms, combines domains via `And` (`&`) / `Or` (`|`) / `Not` (`!`), and converts to raw lists for `OdooTransport`.
  - **Callers**: `OdooRpc`, `HpRecord`, `CommitOperations`, `CommitStaging`, `EntrySearchService`, `CoreAutomationCommands.Vault`, `SearchQueryLogic`, `OdooDomainTests`, `EntrySearchDomainTests`.
  - **Callees**: None.

- **Name**: `Src/HackPDM.Core/Odoo/OdooRpc.cs` (`OdooRpc`)
  - **Purpose**: High-level static RPC client wrapping `/jsonrpc` calls (`common.login`, `common.version`, `object.execute`) with idempotent transport retries and chunked fetching.
  - **Responsibilities**: Provides `LoginAsync`, `CallAsync` (3-attempt transient transport retry for `IdempotentObjectMethods` + `common.version`), `ExecuteAsync<T>`, `SearchAsync`, `SearchReadAsync`, `SearchCountAsync`, `ReadAsync`, `CreateAsync`, `MultiCreateAsync`, `WriteAsync`, `UnlinkAsync`, `FetchChunksAsync` (pausable/parallel), and reflection-free `Convert<T>`.
  - **Callers**: `OdooDefaults`, `HpRecord` & subclasses, `DependencyGraphLoader`, `CheckoutOperations`, `CommitOperations`, `CommitStaging`, `ContentTransfer`, `DeleteOperations`, `DownloadOperations`, `VersionFileService`, `PdmDependencyQueries`, `PdmWorkflowService*`, `EntryDetailsService`, `EntrySearchService`, `CoreAutomationCommands*`, `HackPDM.Tests`.
  - **Callees**: `JsonRpc`, `OdooTransport`, `OdooEndpoint`, `OdooValues`, `OdooDefaults`, `OdooDomain`, `OperationPauseController`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Odoo/OdooValues.cs` (`Result<T>`, `OdooException`, `OdooRow`, `OdooValues`)
  - **Purpose**: Shared error-value envelope (`Result<T>`), RPC exception type, row dictionary (`OdooRow`), and strict wire-value codecs.
  - **Responsibilities**: Converts between `JsonElement` and `OdooRow`/`Many2One`/primitives, treating Odoo `false` safely as null.
  - **Callers**: `OdooRpc`, `OdooTransport`, `HpRecord` & subclasses, `Services/*`, `DependencyGraphLoader`, `CoreAutomationCommands*`, `OdooRowParsingTests`.
  - **Callees**: `HpRecord` (`Many2One`, `Many2Many`).

- **Name**: `Src/HackPDM.Core/Odoo/Models/HpRecord.cs` (`HpModel`, `Many2One`, `MultiRecord`, `Many2Many`, `One2Many`, `IOdooModel<TSelf>`, `HpRecordBase`, `HpRecord<T>`, `RecordIds`, `FieldSelection`, `Repository<T>`, `RemoteEntryDto`, `SubdirectoryDto`, `LastAvailableDirectory`)
  - **Purpose**: Base Active-Record/Repository ORM machinery and lightweight DTOs mapping Odoo `hp.*` records without reflection.
  - **Responsibilities**: Defines `Many2One`/`Many2Many` relation wrappers; provides `Repository<T>` (`SearchReadAsync`, `ReadAsync`, `RelatedBrowseAsync`, `MultiCreateAsync`) calling `search_read`, `read`, `create`, `write`, `related_browse`; stages `hp.record.staged` payloads via `PreStageRec`; maps directory/entry DTOs.
  - **Callers**: All `Hp*` models, `CommitStaging`, `OdooDefaults`, `DirectoryTreeService`, `EntryListService`, `EntryDetailsService`, `EntrySearchService`, `OdooRowParsingTests`.
  - **Callees**: `OdooRpc`, `OdooValues`, `OdooDomain`.

- **Name**: `Src/HackPDM.Core/Odoo/Models/HpDirectory.cs` (`HpDirectory`)
  - **Purpose**: Typed ORM model and RPC adapter for Odoo `hp.directory`.
  - **Responsibilities**: Maps directory fields (`name`, `complete_name`, `parent_id`, `sandbox_id`); wraps `get_children_directories_by_id`, `get_entries`, `get_all_entry_ids`, `last_available_directory`, and recursive `CreateNew` directory creation.
  - **Callers**: `OdooDefaults`, `DirectoryTreeService`, `EntryListService`, `EntrySearchService`, `PdmWorkflowService`, `CommitOperations`, `CoreAutomationCommands.Vault`, `DirectoryCreationTests`, `DirectoryNavigationTests`, `PathAndTreeCaseTests`.
  - **Callees**: `HpRecord<HpDirectory>`, `OdooRpc`, `PwaPaths`.

- **Name**: `Src/HackPDM.Core/Odoo/Models/HpEntry.cs` (`HpEntry`)
  - **Purpose**: Typed ORM model for Odoo `hp.entry` (a versioned file inside a directory).
  - **Responsibilities**: Maps `name`, `dir_id`, `type_id`, `cat_id`, `latest_version_id`, `checkout_user`, `checkout_node`, `deleted`, `windows_complete_name`, `latest_release_id`.
  - **Callers**: `CommitOperations`, `CommitStaging`, `CheckoutOperations`, `DeleteOperations`, `PdmDependencyQueries`, `EntryDetailsService`, `EntrySearchService`, `OdooRowParsingTests`, `M4_1CoreHardeningTests`, `PdmDeleteOperationsValidationTests`.
  - **Callees**: `HpRecord<HpEntry>`, `PwaPaths`.

- **Name**: `Src/HackPDM.Core/Odoo/Models/HpLookupModels.cs` (`HpCategory`, `HpEntryNameFilter`, `HpNode`, `HpProperty`, `HpRecordStaged`, `HpSetting`, `HpType`, `HpUser`, `HpVersionRelationship`, `IrAttachment`)
  - **Purpose**: Typed ORM models for Odoo lookup/configuration tables, staged commit records, file relationships, and attachments.
  - **Responsibilities**: Maps `hp.category`, `hp.entry.name.filter`, `hp.node`, `hp.property`, `hp.record.staged`, `hp.settings`, `hp.type`, `res.users`, `hp.version.relationship`, and `ir.attachment`.
  - **Callers**: `OdooDefaults`, `CommitStaging`, `PdmDependencyQueries`, `EntryListService`, `EntryDetailsService`, `EntrySearchService`, `RowModels`, `OdooFileTypeManagerViewModel`, `OdooIntegrationTests`.
  - **Callees**: `HpRecord<T>`, `OdooRpc`, `OdooValues`.

- **Name**: `Src/HackPDM.Core/Odoo/Models/HpPDMCommit.cs` (`HpPDMCommit`)
  - **Purpose**: Typed ORM model and atomic server-commit execution coordinator for `hp.pdm.commit`.
  - **Responsibilities**: Creates staged commit headers (`CreateCommitAsync`); runs `hp.pdm.commit.start_commit` (`ServerCommit`) with `ReadOutcomeAsync` poll recovery on mid-transit errors; clears batches via `hp.pdm.commit.clear_commit` (`ServerClear`).
  - **Callers**: `CommitStaging`, `CommitOperations`, `PdmWorkflowService.Commit`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `HpRecord<HpPDMCommit>`, `OdooRpc`, `OdooDefaults`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Odoo/Models/HpVersion.cs` (`HpVersion`)
  - **Purpose**: Typed ORM model for Odoo `hp.version` (immutable committed file snapshot).
  - **Responsibilities**: Maps `name`, `file_ext`, `checksum`, `windows_complete_name`, `entry_id`, `node_id`, `dir_id`, `checkout_user`, `attachment_id`, `parent_ids`, `child_ids`, `file_modify_stamp`, `file_size`, `preview_image`, `file_contents`; derives `WinPathway`.
  - **Callers**: `VersionFileService`, `DownloadOperations`, `CheckoutOperations`, `CommitOperations`, `CommitStaging`, `PdmDependencyQueries`, `EntryDetailsService`, `CoreAutomationCommands.*`, `OdooRowParsingTests`, `VersionPreviewTests`.
  - **Callees**: `HpRecord<HpVersion>`, `PwaPaths`, `OdooValues`.

- **Name**: `Src/HackPDM.Core/Odoo/Models/HpVersionProperty.cs` (`HpVersionProperty`)
  - **Purpose**: Typed ORM model for Odoo `hp.version.property` (SolidWorks/CAD custom metadata on a version).
  - **Responsibilities**: Maps configuration name, property id/name, and typed value columns (`yesno_value`, `number_value`, `text_value`, `date_value`).
  - **Callers**: `CommitStaging`, `EntryDetailsService`, `EntrySearchService`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `HpRecord<HpVersionProperty>`, `PdmEnums` (`PropertyType`), `OdooDefaults`.

### 4.7 PDM Domain Engine (`Src/HackPDM.Core/Pdm/`)

- **Name**: `Src/HackPDM.Core/Pdm/PdmEnums.cs` (`FileStatus`, `EntryReturnType`, `EntryReprType`, `ChecksumType`, `HackResult`, `PropertyType`, `StatusMessage`, `NavigatePageMenu`, `DialogResult`, `MessageBoxButtons`, `MessageBoxIcon`, `ProfileStatusCategory`, `PdmConstants`, `ByteSize`)
  - **Purpose**: Shared PDM domain enumerations, constants, UI navigation/dialog enums, and byte-size formatting helpers.
  - **Responsibilities**: Defines file sync status codes (`Ok`, `Cm`, `Co`, `Lm`, `Nv`, `Lo`, `Ro`, `Dt`, `Ft`, `If`, `Ds`, `NoVersions`, `Unknown`), `PdmConstants` (`ClientVersionKey`, `SwKeyName`, temp paths), and dialog/status enums.
  - **Callers**: Used across `HackPDM.Core.*`, `Src/HackPDM/*`, `HackPDM.Tests`.
  - **Callees**: None.

- **Name**: `Src/HackPDM.Core/Pdm/Checksums.cs` (`Checksums`)
  - **Purpose**: Computes canonical lowercase SHA-1 hex digests for local files and byte buffers.
  - **Responsibilities**: Computes streaming `SHA1` with `FileShare.ReadWrite | Delete` retry logic and returns canonical lowercase hex.
  - **Callers**: `HackFile`, `ContentTransfer`, `DownloadOperations`, `VersionFileService`, `EntryListService`, `CheckoutOperations`, `PdmWorkflowService.Checkout`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `System.Security.Cryptography.SHA1`.

- **Name**: `Src/HackPDM.Core/Pdm/PwaPaths.cs` (`PwaPaths`)
  - **Purpose**: Bidirectional path translation and traversal/symlink-escape security guard between Odoo vault paths and the local working folder.
  - **Responsibilities**: Converts Odoo `dir.complete_name` (`"root / a / b"`), server `\` paths, tree relative paths, and local OS paths; blocks `..` traversal and out-of-vault symlinks (`ResolveLocalDirectory`); supplies platform `PathComparer`.
  - **Callers**: `HackFile`, `LocalFileWriter`, `SwReferenceResolver`, `CommitOperations`, `CommitStaging`, `DownloadOperations`, `VersionFileService`, `DirectoryTreeService`, `EntryListService`, `EntryFileService`, `EntrySearchService`, `CoreAutomationCommands.*`, `Src/HackPDM/FileManager/*`, `PathConversionTests`, `WorkingFolderTests`, `PathAndTreeCaseTests`.
  - **Callees**: `HackDefaults`, `OdooDefaults`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Pdm/LocalFileWriter.cs` (`FileOps`, `LocalFileWriter`)
  - **Purpose**: Atomic crash-safe local file writer (`FileOps.WriteAtomic`) and PDM checkout-aware read-only/writable local file placement (`LocalFileWriter`).
  - **Responsibilities**: Writes temp files and atomically replaces destinations; verifies vault symlink containment; toggles read-only vs writable file attributes safely.
  - **Callers**: `AppSettings`, `DownloadResumeStore`, `ProfileStore`, `CrossPlatformCredentialManager`, `DownloadOperations`, `VersionFileService`, `CheckoutOperations`, `CommitOperations`, `HackLoggerTests`, `WorkingFolderTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `PwaPaths`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Pdm/HackFile.cs` (`HackFile`)
  - **Purpose**: Represents a local/vault file snapshot with lazy or eager SHA-1 checksum, timestamps, extension, and relative path identity.
  - **Responsibilities**: Constructs from disk `FileInfo`, path string, or downloaded fields; caches relative path under `PwaPaths`; identifies restricted extensions; implements path equality.
  - **Callers**: `DependencyScanner`, `CommitOperations`, `CommitStaging`, `EntryListService`, `PdmWorkflowService.Commit`, `CoreAutomationCommands.Pdm`, `HackFileConstructionTests`, `CommitDirectorySegmentsTests`, `PdmWorkflowTests`.
  - **Callees**: `PwaPaths`, `Checksums`, `OdooDefaults`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Pdm/DirectoryNode.cs` (`DirectoryRef`, `DirectoryNode`, `DirectoryTreeMerger`)
  - **Purpose**: Hierarchical directory tree model representing merged remote Odoo directories and local workspace folders.
  - **Responsibilities**: Tracks `Name`, `DirectoryId` (`0` = local-only), `ExistsLocally`, child nodes, recursive counts, case-insensitive subtree lookup/filtering, and in-place watcher mutations (`DirectoryTreeMerger`).
  - **Callers**: `DirectoryTreeService`, `FileManagerState`, `LocalFileWatcher`, `CoreAutomationCommands.Vault`, `Src/HackPDM/Common/TreeData.cs`, `Src/HackPDM/FileManager/*`, `EntryStatusAndTreeTests`, `FileManagerStateTests`, `PathAndTreeCaseTests`.
  - **Callees**: `PwaPaths`.

- **Name**: `Src/HackPDM.Core/Pdm/EntryStatusResolver.cs` (`EntryStatusResolver`, `EntryOpenTarget`, `FileStatusPolicy`, `PreviewImageValidator`)
  - **Purpose**: Pure status classification rules, open-action target selection, and magic-byte image validation for previews.
  - **Responsibilities**: Resolves `FileStatus` from deleted flags, checkout user, checksums, and timestamps; decides local vs remote open; validates PNG/JPEG/BMP/GIF/WebP headers and 4 MiB limits.
  - **Callers**: `EntryListService`, `EntryFileService`, `EntryDetailsService`, `EntryStatusAndTreeTests`, `FileStatusPolicyTests`, `PreviewImageValidatorTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `PdmEnums`, `Checksums`, `HackFile`.

- **Name**: `Src/HackPDM.Core/Pdm/AdaptiveTransferController.cs` (`TransferRateTracker`, `AdaptiveTransferController`, `InterleavedDownloadQueue`)
  - **Purpose**: Dynamically tunes RPC batch size, chunk size, and download ordering based on live transfer throughput, file sizes, and memory pressure.
  - **Responsibilities**: Tracks moving average throughput, scales batch (`<=50`) and chunk sizes (`<=4 MiB` adaptive within server limit), and interleaves large/medium/small versions.
  - **Callers**: `DownloadOperations`, `ContentTransfer`, `TransferProgressModel`, `AdaptiveTransferTests`, `PauseAndDownloadResumeTests`.
  - **Callees**: `HpVersion`, `OdooDefaults`.

- **Name**: `Src/HackPDM.Core/Pdm/ContentTransfer.cs` (`ContentTransfer`)
  - **Purpose**: Chunked RPC upload (`hp.upload`) and chunked RPC download (`hp.version.read_contents`) for files `> ContentTransfer.InlineLimitBytes` (`4 MiB`).
  - **Responsibilities**: Streams large uploads (`upload_begin` / `upload_chunk` / `upload_finish`) and downloads (`hp.version.read_contents` into `.part` files -> atomic `LocalFileWriter`), enforcing SHA-1 integrity and pause/cancellation.
  - **Callers**: `CommitStaging`, `DownloadOperations`, `VersionFileService`, `PauseAndDownloadResumeTests`, `RpcAndWorkflowProductionTests`, `PdmWorkflowTests`.
  - **Callees**: `OdooRpc`, `OdooDefaults`, `Checksums`, `LocalFileWriter`, `AdaptiveTransferController`, `OperationPauseController`.

- **Name**: `Src/HackPDM.Core/Pdm/DownloadOperations.cs` (`DownloadOperations`, `DeltaProgressCoalescer`, `DownloadSummary`)
  - **Purpose**: Orchestrates batch "Get Latest" and dependency-resolved version downloads with adaptive concurrency and resume checkpointing.
  - **Responsibilities**: Expands version/entry dependencies, skips up-to-date or locally modified uncommitted files, downloads inline vs chunked versions, verifies SHA-1 checksums, updates `DownloadCheckpointTracker`, and honors `OperationPauseController`.
  - **Callers**: `PdmWorkflowService.Download`, `PdmWorkflowService.Checkout`, `CoreAutomationCommands.Pdm`, `GetLatestDownloadTests`, `PauseAndDownloadResumeTests`, `M4_1CoreHardeningTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `OdooRpc`, `HpVersion`, `ContentTransfer`, `AdaptiveTransferController`, `DownloadResumeStore`, `LocalFileWriter`, `PwaPaths`, `OperationPauseController`, `IOperationReporter`.

- **Name**: `Src/HackPDM.Core/Pdm/DownloadResumeStore.cs` (`DownloadResumeKind`, `DownloadResumeState`, `DownloadResumeJsonContext`, `DownloadResumeStore`, `DownloadCheckpointTracker`)
  - **Purpose**: Persists interrupted Get Latest download checkpoints per Odoo account/vault so downloads resume cleanly after app shutdown/restart.
  - **Responsibilities**: Atomically persists pending/completed version IDs under `<Data>/download-resume.json`, scoped by server URL + DB + user + vault root.
  - **Callers**: `AppComposition`, `DownloadOperations`, `PdmWorkflowService.Download`, `PauseAndDownloadResumeTests`.
  - **Callees**: `AppDataPaths`, `LocalFileWriter` (`FileOps`), `HackDefaults`, `OdooDefaults`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Pdm/VersionFileService.cs` (`VersionFileService`)
  - **Purpose**: Single-version file download, preview extraction/download, local path lookup, and safe local file copy/move helpers.
  - **Responsibilities**: Downloads inline (`hp.version.read`) or large (`ContentTransfer`) payloads with SHA-1 verification and writes version files enforcing read-only vs checkout ownership and symlink safety.
  - **Callers**: `DownloadOperations`, `PdmWorkflowService.Download`, `EntryFileService`, `WorkingFolderTests`, `RpcAndWorkflowProductionTests`, `M4_1CoreHardeningTests`.
  - **Callees**: `OdooRpc`, `HpVersion`, `ContentTransfer`, `DownloadOperations`, `Checksums`, `LocalFileWriter`, `PwaPaths`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Pdm/CheckoutOperations.cs` (`UnCheckoutSummary`, `CheckoutOperations`)
  - **Purpose**: Checks out entries (`hp.version.checkout_entry`) and releases checkouts (`hp.entry.write`), toggling local read-only file flags safely.
  - **Responsibilities**: Validates `MyNode` and target version, executes checkout RPC and clears local read-only flag; releases checkouts clearing `checkout_*`/`is_checked_out` while optionally reverting uncommitted local modifications.
  - **Callers**: `PdmWorkflowService.Checkout`, `M4_1CoreHardeningTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `OdooRpc`, `OdooDefaults`, `HpVersion`, `HpEntry`, `VersionFileService`, `LocalFileWriter`, `Checksums`.

- **Name**: `Src/HackPDM.Core/Pdm/CommitOperations.cs` (`CommitOperations`)
  - **Purpose**: Plans directory segmentation, detects unchanged/duplicate/deleted-entry collisions, and drives atomic file commits (`hp.pdm.commit`).
  - **Responsibilities**: Filters against `restrict_types` & name filters, segments commit files by directory, creates missing `HpDirectory` paths, delegates to `CommitStaging` + `HpPDMCommit`, and marks committed local files read-only.
  - **Callers**: `PdmWorkflowService.Commit`, `CommitDirectorySegmentsTests`, `AttackTests`, `RpcAndWorkflowProductionTests`, `M4_1CoreHardeningTests`.
  - **Callees**: `CommitStaging`, `HpDirectory`, `HpEntry`, `HpVersion`, `HpPDMCommit`, `OdooRpc`, `HackFile`, `PwaPaths`, `LocalFileWriter`, `OperationPauseController`.

- **Name**: `Src/HackPDM.Core/Pdm/CommitStaging.cs` (`CommitStaging`)
  - **Purpose**: Prepares and uploads version contents, SolidWorks preview PNGs, custom properties, and staged `hp.record.staged` rows for a commit batch.
  - **Responsibilities**: Uploads large files via `ContentTransfer` or inline base64, extracts SolidWorks preview images and custom properties via `SolidWorksUtil`, links `HpVersionRelationship` edges, writes `HpRecordStaged` rows, and handles rollback (`clear_commit`).
  - **Callers**: `CommitOperations`, `PdmWorkflowService.Commit`, `SwFileReaderTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `HpPDMCommit`, `HpEntry`, `HpVersion`, `HpVersionProperty`, `HpLookupModels` (`HpRecordStaged`, `HpVersionRelationship`), `ContentTransfer`, `SolidWorksUtil`, `OdooRpc`, `PwaPaths`, `Checksums`.

- **Name**: `Src/HackPDM.Core/Pdm/DeleteOperations.cs` (`DeleteOperations`)
  - **Purpose**: Performs logical delete/restore (`hp.entry.write`) and permanent admin deletion (`hp.entry.permanent_delete`).
  - **Responsibilities**: Validates positive entry IDs, falls back to per-entry `WriteAsync` on partial batch failure, and invokes `hp.entry.permanent_delete`.
  - **Callers**: `PdmWorkflowService.Delete`, `PdmDeleteOperationsValidationTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `OdooRpc`, `HpEntry`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Pdm/DependencyScanner.cs` (`BrokenDependency`, `DependencyScanner`)
  - **Purpose**: Recursively walks SolidWorks assemblies/drawings in the local vault before commit, resolving foreign paths and reporting broken/missing references.
  - **Responsibilities**: Reads external references via `SolidWorksUtil`, resolves them against local vault folders via `SwReferenceResolver`, and reports broken dependency trees.
  - **Callers**: `PdmWorkflowService.Commit`, `CoreAutomationCommands.Pdm`, `SwReferenceResolverTests`, `WorkingFolderTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `SolidWorksUtil`, `SwFileReader`, `SwDocumentTypes`, `SwReferenceResolver`, `HackFile`, `PwaPaths`.

- **Name**: `Src/HackPDM.Core/Pdm/ClientUpdate.cs` (`VersionCheckResult`, `UpdateInfo`, `ClientUpdate`)
  - **Purpose**: Checks client compatibility against `hp.settings` (`client_version`), queries GitHub Releases, downloads installer/archive updates, and verifies SHA-256 checksums.
  - **Responsibilities**: Parses version ranges (`CheckVersion`, `IsOutdated`), downloads payloads from HTTP/HTTPS/`file://` URIs (`DownloadInstallerAsync`), verifies exact SHA-256 digests, and cleans up failed partials.
  - **Callers**: `HackUpdater`, `AboutUpdatesViewModel`, `HackApp`, `Program`, `CoreAutomationCommands.Vault`, `ClientUpdateTests`, `AddonSeedDataTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `OdooDefaults`, `HackDefaults`, `ShellLauncher`, `HttpClient`, `SHA256`.

### 4.8 Application Services (`Src/HackPDM.Core/Services/`)

- **Name**: `Src/HackPDM.Core/Services/RowModels.cs` (`BasicStatusMessage`, `RowData`, `EntryRow`, `EntryRowKeys`, `EntryListResult`, `HistoryRow`, `ParentRow`, `ChildrenRow`, `PropertiesRow`, `VersionRow`, `SearchRow`, `SearchPropertiesRow`, `OperatorsRow`, `FileTypeRow`, `FileTypeEntryFilterRow`)
  - **Purpose**: Presentation-independent row DTOs, status log message records, and entry-list summary contracts.
  - **Responsibilities**: Provides strongly typed row records for file manager, entry detail tabs, search results/filters, file-type admin grids, and session status logs.
  - **Callers**: All `Services/*`, `CoreAutomationCommands*`, `Src/HackPDM/FileManager/*`, `Search/*`, `Settings/*`, `Login/*`, `Status/*`.
  - **Callees**: `PdmEnums`, `HpLookupModels`.

- **Name**: `Src/HackPDM.Core/Services/ProfileStore.cs` (`SavedProfileData`, `ProfileJsonContext`, `ProfileStore`)
  - **Purpose**: Reads, writes, and applies portable connection + workspace `.json` profile files.
  - **Responsibilities**: Atomically writes profile snapshots via `FileOps.WriteAtomic` and applies profile settings to `OdooDefaults` and `HackDefaults`.
  - **Callers**: `ProfileManagerViewModel`, `UiAutomationCommands.Session`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `OdooDefaults`, `HackDefaults`, `LocalFileWriter` (`FileOps`), `System.Text.Json`.

- **Name**: `Src/HackPDM.Core/Services/LoginSession.cs` (`LoginSession`)
  - **Purpose**: Tracks login status, workstation account switches, version mismatch lock, and bounded connection status logs (`MessageLogged`).
  - **Responsibilities**: Emits `BasicStatusMessage` notifications capped at 200 messages, tracks `IsLoggedIn`/`VersionMismatchMessage`/`Account`, and detects account switches across re-login (`LoggedInAs`).
  - **Callers**: `AppComposition`, `AutomationHost`, `UiAutomationCommands.Session`, `Src/HackPDM/Login/*`, `Src/HackPDM/Shell/*`, `ProfileStatusSessionTests`, `M3_2OdooFileTypeLogicTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `RowModels` (`BasicStatusMessage`), `PdmEnums`.

- **Name**: `Src/HackPDM.Core/Services/IOperationReporter.cs` (`IOperationReporter`, `ShellLauncher`, `AsyncHelper`)
  - **Purpose**: Abstracts operation status reporting (`IOperationReporter`), OS file/folder launching (`ShellLauncher`), and async task runners (`AsyncHelper`).
  - **Responsibilities**: Decouples core workflows from UI dialogs; opens local files/folders cross-platform (`UseShellExecute`, `xdg-open`, `open`); provides `AsyncHelper.AsyncRunner` and polling helpers.
  - **Callers**: `PdmWorkflowService*`, `DownloadOperations`, `CommitOperations`, `CommitStaging`, `CheckoutOperations`, `DeleteOperations`, `ClientUpdate`, `CoreAutomationCommands.Vault`, `StatusWindowReporter`, `AsyncHelperTests`, `PauseAndDownloadResumeTests`.
  - **Callees**: `OperationPauseController`, `PdmEnums`, `System.Diagnostics.Process`.

- **Name**: `Src/HackPDM.Core/Services/OperationPauseController.cs` (`OperationPauseState`, `OperationPauseController`, `WorkScope`)
  - **Purpose**: Thread-safe cooperative pause/resume/cancel state machine for long-running downloads and commits.
  - **Responsibilities**: Transitions through `Running`/`Pausing`/`Paused`/`Cancelled`, suspends workers via `WaitIfPausedAsync`, and tracks active `WorkScope` guards.
  - **Callers**: `IOperationReporter`, `OdooRpc`, `ContentTransfer`, `DownloadOperations`, `CommitOperations`, `PdmWorkflowService*`, `Src/HackPDM/Status/*`, `PauseAndDownloadResumeTests`, `PdmWorkflowTests`.
  - **Callees**: `TaskCompletionSource`.

- **Name**: `Src/HackPDM.Core/Services/ObservableRingBuffer.cs` (`ObservableRingBuffer<T>`)
  - **Purpose**: Thread-safe bounded `INotifyCollectionChanged` / `IList` circular buffer supporting `OldestFirst` and `NewestFirst` display ordering.
  - **Responsibilities**: Implements WinUI-compatible `IList` with O(1) append/prepend, oldest eviction, `AddRange`, and live `Resize`.
  - **Callers**: `StatusDialogViewModel`, `ObservableRingBufferTests`, `M4_2StatusLogicTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `INotifyCollectionChanged`.

- **Name**: `Src/HackPDM.Core/Services/LocalFileWatcher.cs` (`LocalChangeKind`, `LocalFileChange`, `LocalChangeBatcher`, `ILocalFileWatcher`, `NoOpDisposable`, `LocalFileWatcher`)
  - **Purpose**: Watches the active vault folder for filesystem changes and coalesces bursts into debounced batches.
  - **Responsibilities**: Filters SolidWorks lock/temp files, coalesces bursts (`LocalChangeBatcher`), emits `Changed` batches, and supports `Suspend()` scopes.
  - **Callers**: `AppComposition`, `AutomationHost`, `FileWatcherCoordinator`, `LocalFileWatcherTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `FileSystemWatcher`, `PwaPaths`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Services/FileManagerState.cs` (`GraphViewSnapshot`, `FileManagerRefresh`, `FileManagerState`)
  - **Purpose**: Preserves file manager navigation context, cached directory tree, bounded entry rows, and pending locate/graph requests across page visits.
  - **Responsibilities**: Tracks selected directory/filter/entry snapshots, bumps `StaleVersion` on writes (`MarkStale`), handles `RequestLocateAsync`, and caches `GraphViewSnapshot`.
  - **Callers**: `AppComposition`, `CoreAutomationCommands`, `Src/HackPDM/FileManager/*`, `Src/HackPDM/Graph/*`, `Src/HackPDM/Search/*`, `FileManagerStateTests`.
  - **Callees**: `DirectoryNode`, `DependencyGraph`, `GraphFilter`, `RowModels` (`EntryRow`).

- **Name**: `Src/HackPDM.Core/Services/DirectoryTreeService.cs` (`IDirectoryTreeService`, `DirectoryTreeService`)
  - **Purpose**: Builds the merged remote + local directory hierarchy for the file manager and `dirs.tree` command.
  - **Responsibilities**: Fetches `HpDirectory.GetSubdirectoriesAsync` in parallel with local enumeration (`LocalTreePathSet`), merges local-only directories (`DirectoryTreeMerger`), and sorts recursively.
  - **Callers**: `AppComposition`, `CoreAutomationCommands.Vault` (`dirs.tree`), `DirectoryTreeViewController`, `HackFileManagerViewModel`, `DependencyGraphViewModel`, `PathAndTreeCaseTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `HpDirectory`, `DirectoryNode`, `OdooDefaults`, `HackDefaults`, `PwaPaths`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Services/EntryListService.cs` (`EntryLoadProgress`, `IEntryListService`, `EntryListService`)
  - **Purpose**: Merges Odoo entries (`HpDirectory.GetEntriesAsync`) and local files in a directory, resolves sync statuses, and caches file checksums.
  - **Responsibilities**: Scans local directory parallel to RPC, matches entries by case-aware path rules, bounds parallel SHA-1 hashing (`MaxCachedChecksums=10_000`), applies `EntryStatusResolver`, and provides `RefreshRowAsync`.
  - **Callers**: `AppComposition`, `CoreAutomationCommands.*`, `HackFileManagerViewModel`, `FileWatcherCoordinator`, `EntryListServiceTests`, `PathAndTreeCaseTests`, `M4_1CoreHardeningTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `HpDirectory`, `OdooDefaults`, `PwaPaths`, `Checksums`, `EntryStatusResolver`, `RowModels`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Services/EntryDetailsService.cs` (`IEntryDetailsService`, `EntryDetailsService`)
  - **Purpose**: Loads entry detail tabs (version history, parent assemblies, child dependencies, custom properties, version info) and reads/uploads preview images.
  - **Responsibilities**: Uses `related_browse` excluding heavy blobs, builds detail row DTOs, reads/extracts local or remote previews, and validates/uploads `preview_image`.
  - **Callers**: `AppComposition`, `CoreAutomationCommands.Vault`, `EntryDetailTabController`, `EntryPreviewController`, `HackFileManagerViewModel`, `DependencyGraphViewModel`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `HpEntry`, `HpVersion`, `HpVersionProperty`, `OdooRpc`, `OdooDefaults`, `OdooValues`, `EntryStatusResolver` (`PreviewImageValidator`), `SolidWorksUtil`, `RowModels`.

- **Name**: `Src/HackPDM.Core/Services/EntryFileService.cs` (`EntryOpenMode`, `VersionMovePlan`, `IEntryFileService`, `EntryFileService`)
  - **Purpose**: Handles opening vault files locally or via temporary remote download, opening containing folders, deleting local files, checking conflicts, and moving version paths.
  - **Responsibilities**: Computes open mode (`FileStatusPolicy`), downloads single versions on demand, checks uncommitted local conflicts, deletes local files safely, and plans vault moves.
  - **Callers**: `AppComposition`, `CoreAutomationCommands.Vault`, `HackFileManagerViewModel`, `FileManagerPdmCommandHandler`, `SearchOdooViewModel`, `WorkingFolderTests`, `M4_1CoreHardeningTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `VersionFileService`, `EntryStatusResolver`, `LocalFileWriter`, `PwaPaths`, `Checksums`, `ShellLauncher`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Services/EntrySearchService.cs` (`EntrySearchQuery`, `IEntrySearchService`, `EntrySearchService`)
  - **Purpose**: Searches Odoo entries by filename, directory/extension/type/category/status, and typed custom property filters (`hp.version.property`).
  - **Responsibilities**: Builds typed property domains, filters `LocalOnly` files, surfaces RPC errors cleanly, and returns `SearchRow` results.
  - **Callers**: `AppComposition`, `CoreAutomationCommands.Vault` (`search.*`), `SearchOdooViewModel`, `EntrySearchDomainTests`, `M4_1CoreHardeningTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `OdooRpc`, `OdooDomain`, `OdooDefaults`, `HpEntry`, `HpVersionProperty`, `PwaPaths`, `RowModels`.

- **Name**: `Src/HackPDM.Core/Services/PdmDependencyQueries.cs` (`PdmDependencyQueries`)
  - **Purpose**: Batch-queries latest versions and recursive SolidWorks dependency trees from Odoo for workflow planning.
  - **Responsibilities**: Batches `hp.entry.read` and `hp.version` dependency RPCs via `OdooRpc.FetchChunksAsync` under `OperationPauseController`.
  - **Callers**: `PdmWorkflowService`, `PdmWorkflowService.Checkout`, `PdmWorkflowService.Download`.
  - **Callees**: `OdooRpc`, `HpEntry`, `HpVersion`, `DownloadOperations`, `OperationPauseController`.

- **Name**: `Src/HackPDM.Core/Services/PdmWorkflowService.cs` (`VersionDownloadPlan`, `CheckoutPlan`, `IPdmWorkflowService`, `PdmWorkflowService` base)
  - **Purpose**: Public workflow facade coordinating all PDM actions (download, checkout, commit, delete/restore, dependency planning) for UI and automation.
  - **Responsibilities**: Serializes `CommitAsync` via `HasActiveCommit` guard, exposes `GetDirectoryEntryIdsAsync` / `PlanCheckoutAsync` / `PlanVersionDownloadAsync`, and forwards progress/errors to `IOperationReporter`.
  - **Callers**: `AppComposition`, `CoreAutomationCommands.Pdm`, `FileManagerPdmCommandHandler`, `HackFileManagerViewModel`, `SearchOdooViewModel`, `StatusSettingsViewModel`, `PdmWorkflowTests`, `M4_1CoreHardeningTests`, `PauseAndDownloadResumeTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `PdmDependencyQueries`, `HpDirectory`, `OdooRpc`, `IOperationReporter`, `PdmWorkflowService.*.cs`.

- **Name**: `Src/HackPDM.Core/Services/PdmWorkflowService.Checkout.cs` (`PdmWorkflowService` partial: `CheckoutAsync`, `CheckoutLatestAsync`, `UnCheckoutAsync`, `PlanCheckoutAsync`)
  - **Purpose**: Implements entry checkout (optionally fetching latest & dependencies first) and checkout release workflows.
  - **Responsibilities**: Expands dependency entries via `PdmDependencyQueries`, downloads missing/stale files when requested, invokes `CheckoutOperations`, and reports local modifications.
  - **Callers**: `PdmWorkflowService`, `CoreAutomationCommands.Pdm`, `FileManagerPdmCommandHandler`, `M4_1CoreHardeningTests`, `PdmWorkflowTests`.
  - **Callees**: `CheckoutOperations`, `DownloadOperations`, `PdmDependencyQueries`, `Checksums`, `IOperationReporter`.

- **Name**: `Src/HackPDM.Core/Services/PdmWorkflowService.Commit.cs` (`PdmWorkflowService` partial: `CommitAsync`, `CollectCommitFilesAsync`, `CollectFolderCommitFilesAsync`, `WaitActiveCommitCleanupAsync`)
  - **Purpose**: Implements SolidWorks dependency-aware commit collection and full staged commit workflow.
  - **Responsibilities**: Scans directories/files via `DependencyScanner`, blocks commit when any dependency is broken, enforces pause/cancellation gates, drives `CommitOperations` + `CommitStaging` + `HpPDMCommit`, and tracks active commit shutdown cleanup.
  - **Callers**: `PdmWorkflowService`, `CoreAutomationCommands.Pdm`, `FileManagerPdmCommandHandler`, `HackApp`, `PdmWorkflowTests`, `PauseAndDownloadResumeTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `DependencyScanner`, `CommitOperations`, `CommitStaging`, `HpPDMCommit`, `HackFile`, `OperationPauseController`, `IOperationReporter`.

- **Name**: `Src/HackPDM.Core/Services/PdmWorkflowService.Delete.cs` (`PdmWorkflowService` partial: `LogicalDeleteAsync`, `RestoreDeletedInDirectoryAsync`, `PermanentDeleteAsync`, `IsCurrentUserPdmAdminAsync`)
  - **Purpose**: Implements logical delete, directory restore, permanent deletion, and `hackpdm.group_pdm_admin` privilege checking.
  - **Responsibilities**: Queries `res.users.has_group("hackpdm.group_pdm_admin")`, resolves directory entries for restore, and delegates to `DeleteOperations`.
  - **Callers**: `PdmWorkflowService`, `CoreAutomationCommands.Pdm`, `FileManagerPdmCommandHandler`, `PdmDeleteOperationsValidationTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `DeleteOperations`, `HpDirectory`, `HpEntry`, `OdooRpc`, `IOperationReporter`.

- **Name**: `Src/HackPDM.Core/Services/PdmWorkflowService.Download.cs` (`PdmWorkflowService` partial: `GetLatestAsync`, `PlanVersionDownloadAsync`, `DownloadVersionsAsync`, `GetResumableDownload`, `ResumeDownloadAsync`, `ClearResumableDownload`, `PrepareForShutdown`)
  - **Purpose**: Implements Get Latest (entries & transitive dependencies), explicit version downloads, and resumable download management.
  - **Responsibilities**: Expands dependency graph versions, initializes/flushes `DownloadCheckpointTracker` / `DownloadResumeStore`, drives `DownloadOperations`, and returns downloaded version IDs.
  - **Callers**: `PdmWorkflowService`, `CoreAutomationCommands.Pdm`, `FileManagerPdmCommandHandler`, `HackApp`, `PauseAndDownloadResumeTests`, `GetLatestDownloadTests`, `PdmWorkflowTests`, `M4_1CoreHardeningTests`.
  - **Callees**: `DownloadOperations`, `DownloadResumeStore`, `VersionFileService`, `PdmDependencyQueries`, `OperationPauseController`, `IOperationReporter`.

### 4.9 SolidWorks Readers (`Src/HackPDM.Core/SolidWorks/`)

- **Name**: `Src/HackPDM.Core/SolidWorks/ISwDocumentReader.cs` (`ISwDocumentReader`)
  - **Purpose**: Abstracts SolidWorks document inspection operations (`GetDependencies`, `GetConfigurationNames`, `GetProperties`, `GetPreviewPng`) across Windows COM and managed implementations.
  - **Responsibilities**: Defines uniform read contract regardless of host OS or Document Manager COM availability.
  - **Callers**: `SolidWorksUtil`, `DependencyScanner`, `CommitStaging`, `EntryDetailsService`, `SwFileReaderTests`, `PlatformCompatibilityTests`.
  - **Callees**: `SwDependencies`, `SwFileReader` (`SwProperty`).

- **Name**: `Src/HackPDM.Core/SolidWorks/SolidWorksUtil.cs` (`SolidWorksUtil`)
  - **Purpose**: Process-wide locator and lazy factory selecting `SwDocMgr` (Windows COM) or managed `SwFileReader` fallback.
  - **Responsibilities**: Exposes `DocMgr` (`Lazy<ISwDocumentReader>`), supports test overrides, and avoids COM crashes on Linux/macOS or when Document Manager is absent.
  - **Callers**: `DependencyScanner`, `CommitStaging`, `EntryDetailsService`, `SwFileReaderTests`, `PlatformCompatibilityTests`.
  - **Callees**: `ISwDocumentReader`, `SwDocMgr`, `SwFileReader`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/SolidWorks/SwDocumentTypes.cs` (`SwDocumentTypes`)
  - **Purpose**: Maps SolidWorks file extensions (`.sldprt`, `.sldasm`, `.slddrw`, templates) and distinguishes assemblies/parts/drawings.
  - **Responsibilities**: Provides `IsSolidWorks`, `FromExtension`, and extension classification helpers.
  - **Callers**: `SwDocMgr`, `SwFileReader`, `DependencyScanner`, `EntryDetailsService`.
  - **Callees**: None.

- **Name**: `Src/HackPDM.Core/SolidWorks/SwDependencies.cs` (`SwDependencies`, `Reference`)
  - **Purpose**: Domain model for SolidWorks external file dependencies (`FileName`, `FullPath`, configuration/suppression metadata).
  - **Responsibilities**: Stores parsed direct dependency paths for a SolidWorks document.
  - **Callers**: `ISwDocumentReader`, `SwDocMgr`, `SwFileReader`, `DependencyScanner`, `SwReferenceResolver`, `SwFileReaderTests`.
  - **Callees**: None.

- **Name**: `Src/HackPDM.Core/SolidWorks/SWDocMgr.cs` (`SWDocMgr`)
  - **Purpose**: Windows-only `ISwDocumentReader` implementation backed by SolidWorks Document Manager COM interop (`SwDMClassFactory`), falling back to `SwFileReader` on unsupported platforms/missing COM.
  - **Responsibilities**: Extracts dependencies (`GetAllExternalReferences4`), configuration names, document/configuration properties, and PNG/BMP previews via COM SAFEARRAYs with explicit COM cleanup.
  - **Callers**: `SolidWorksUtil`, `SwFileReaderTests`.
  - **Callees**: `SolidWorks.Interop.swdocumentmgr.dll`, `SwFileReader`, `SwDocumentTypes`, `SwDependencies`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/SolidWorks/SwFileReader.cs` (`SwFileReader`, `SwProperty`)
  - **Purpose**: Pure managed cross-platform `ISwDocumentReader` parsing SolidWorks OLE2 and ZIP/modern containers directly without SolidWorks installed.
  - **Responsibilities**: Reads external references from `Header2`, configuration names (`ConfigHeaderReader`), OLE summary/custom property sets (`OlePropertySet`), and embedded PNG previews, preserving Unicode paths.
  - **Callers**: `SolidWorksUtil`, `SwDocMgr` (fallback), `DependencyScanner`, `SwFileReaderTests`, `PlatformCompatibilityTests`, `VersionPreviewTests`, `SolidWorksLifecycleTests`.
  - **Callees**: `SwStreamStore`, `ConfigHeaderReader`, `OlePropertySet`, `SwDocumentTypes`, `SwDependencies`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/SolidWorks/SwReferenceResolver.cs` (`SwReferenceResolver`)
  - **Purpose**: Maps stored Windows machine reference paths from SolidWorks headers to actual local vault files cleanly and thread-safely.
  - **Responsibilities**: Translates foreign drive/vault prefixes into `PwaPaths.Vault`, searches sibling directories, normalizes `..`/`.` segments blocking vault escapes, and handles concurrent indexing.
  - **Callers**: `DependencyScanner`, `SwReferenceResolverTests`.
  - **Callees**: `PwaPaths`, `SwDependencies`.

- **Name**: `Src/HackPDM.Core/SolidWorks/Format/ConfigHeaderReader.cs` (`ConfigHeaderReader`)
  - **Purpose**: Binary parser extracting configuration names and active configuration markers from SolidWorks `Config` / `Header2` streams.
  - **Responsibilities**: Reads UTF-16/UTF-8/C-string headers with bounds guarding against truncated/corrupt length prefixes.
  - **Callers**: `SwFileReader`, `SwFileReaderTests`.
  - **Callees**: `System.Buffers.Binary`.

- **Name**: `Src/HackPDM.Core/SolidWorks/Format/OlePropertySet.cs` (`OlePropertySet`, `VarType`)
  - **Purpose**: Binary parser for Windows Compound File OLE Property Set streams (`\x05SummaryInformation`, `\x05DocumentSummaryInformation`).
  - **Responsibilities**: Decodes section headers, codepage strings, `FILETIME`, numbers, booleans, and custom property dictionaries (`VT_*`).
  - **Callers**: `SwFileReader`, `SwFileReaderTests`.
  - **Callees**: `System.Text.Encoding`.

- **Name**: `Src/HackPDM.Core/SolidWorks/Format/SwStreamStore.cs` (`SwStreamStore`, `ContainerFormat`)
  - **Purpose**: Opens both legacy OLE2 Compound Documents and modern SolidWorks ZIP-packaged containers and enumerates/reads internal streams safely.
  - **Responsibilities**: Parses FAT/DIFAT/MiniFAT sectors (detecting cyclic DIFAT, truncated headers, oversized streams without OOM), opens ZIP entries, selects intact stream copies, and opens files with `FileShare.ReadWrite`.
  - **Callers**: `SwFileReader`, `SwFileReaderTests`, `SwReferenceResolverTests`.
  - **Callees**: `System.IO.Compression.ZipArchive`, `System.Buffers.Binary`.

### 4.10 Theming (`Src/HackPDM.Core/Theming/`)

- **Name**: `Src/HackPDM.Core/Theming/MaterialRoles.cs` (`MaterialRoles`)
  - **Purpose**: Canonical registry of all 30 Material 3 color role names, packed ARGB `Scheme(...)` constructor, and WinUI/Uno `AppBrushes` / `FluentBrushes` key mappings.
  - **Responsibilities**: Defines role constants (`Primary` .. `OutlineVariant`), maps each role to `Hack<Role>Brush` and Uno/WinUI brush keys, and validates role names.
  - **Callers**: `ThemePresets`, `ThemeSettings`, `GraphTheme`, `Src/HackPDM/Themes/*`, `ThemePresetsSource.cs`, `StyleValues.cs`, `LayoutCreate.cs`, `ThemePresetsTests`, `M3_1ThemeLogicTests`, `GraphThemeTests`.
  - **Callees**: None.

- **Name**: `Src/HackPDM.Core/Theming/ThemePresets.cs` (`PaletteName`, `FormName`, `AppPalette`, `AppForm`, `ThemePresets`)
  - **Purpose**: Single source of truth for built-in palettes (`Dark`, `Light`, `NavyBlue`), layout forms (`Compact`, `Default`, `Modern`, `Fancy`), and color contrast/blending math.
  - **Responsibilities**: Stores 30-color `MaterialRoles.Scheme` dictionaries and form metrics; implements WCAG `Contrast`, `HighContrastText`, and `Blend` utilities; source text is directly synced by `WyrmpdmSync`.
  - **Callers**: `ThemeSettings`, `GraphTheme`, `Src/HackPDM/Themes/*`, `App.xaml.cs`, `ThemePresetsSource.cs`, `SyncManifest.cs`, `TokenSync.cs`, `ThemePresetsTests`, `UiSettingsTests`, `GraphThemeTests`, `M3_1ThemeLogicTests`, `WyrmpdmSync.Tests`.
  - **Callees**: `MaterialRoles`.

- **Name**: `Src/HackPDM.Core/Theming/ThemeSettings.cs` (`SafeEnumJsonConverter<TEnum>`, `AppThemeMode`, `ThemeSettings`, `ArgbColor`, `ThemeColorKey`, `ThemeColorCatalog`)
  - **Purpose**: Runtime theme preferences (mode/palette/form/color overrides/high-contrast toggle), JSON enum converters, and theme-editor color catalog.
  - **Responsibilities**: Validates enum values against out-of-range casts/JSON numbers, holds user color overrides keyed by `MaterialRoles`, and powers live theme editing.
  - **Callers**: `UiSettings`, `GraphTheme`, `Src/HackPDM/Themes/*`, `Src/HackPDM/Settings/*`, `UiSettingsTests`, `M3_1ThemeLogicTests`, `ThemePresetsTests`.
  - **Callees**: `ThemePresets`, `MaterialRoles`, `ColorNames`.

---

## 5. Odoo 16.0 Backend (`Odoo/addons/hackpdm` & `Odoo/addons/hackpdm_test`)

Server-side Python 3 / Odoo 16.0 PDM domain models, security groups/ACLs/record rules, migrations, views, and isolated test-only addon.

### 5.1 Addon Bootstrap, Security, Views, Data & Migrations

- **Name**: `Odoo/addons/hackpdm/__manifest__.py` (`hackpdm` v16.0.1.2.0 manifest)
  - **Purpose**: Declares production `hackpdm` Odoo 16.0 addon metadata, dependencies, data load order, and post-init hook.
  - **Responsibilities**: Declares `depends: ['base']`, `installable: True`, `application: True`, `post_init_hook: 'post_init_hook'`, and loads `security/`, `views/`, and `data/` files in deterministic order.
  - **Callers**: Odoo module loader (`odoo -i hackpdm` / `-u hackpdm` in `docker-compose.prod.yml`, `run_local_smoke.sh`, `docker_stack.py`, `odoo-integration.yml`).
  - **Callees**: `Odoo/addons/hackpdm/__init__.py`, all listed XML/CSV data files, `base` addon.

- **Name**: `Odoo/addons/hackpdm/__init__.py` (`post_init_hook`)
  - **Purpose**: Imports addon models and seeds the vault root directory (`id = 1`) on fresh installation.
  - **Responsibilities**: Imports `models`; `post_init_hook(cr, registry)` creates `hp.directory` `{"name": "root"}` when `browse(1)` and `parent_id = False, name =ilike 'root'` do not already exist.
  - **Callers**: Odoo module installer via `__manifest__.py`.
  - **Callees**: `Odoo/addons/hackpdm/models/__init__.py`, `hp.directory`.

- **Name**: `Odoo/addons/hackpdm/models/__init__.py`
  - **Purpose**: Registers all 17 Odoo model modules in dependency order.
  - **Responsibilities**: Imports `hp_guard`, `res_users`, `hp_common_model`, `hp_category`, `hp_entry`, `hp_property`, `hp_release`, `hp_type`, `hp_version`, `hp_node`, `hp_directory`, `hp_settings`, `hp_release_review`, `hp_record_staged`, `hp_upload`, `hp_dependency_graph`, and `hp_pdm_commit`.
  - **Callers**: `Odoo/addons/hackpdm/__init__.py`.
  - **Callees**: All 17 Python modules in `Odoo/addons/hackpdm/models/`.

- **Name**: `Odoo/addons/hackpdm/security/hackpdm_groups.xml` (`module_category_hackpdm`, `group_pdm_viewer`, `group_pdm_user`, `group_pdm_admin`)
  - **Purpose**: Defines the 3-tier HackPDM RBAC group hierarchy and default internal user group assignment.
  - **Responsibilities**: Defines `group_pdm_viewer` (implies `base.group_user`), `group_pdm_user` ("Engineer", implies `group_pdm_viewer`), `group_pdm_admin` ("Administrator", implies `group_pdm_user`), wires `base.group_system` -> `group_pdm_admin`, and assigns `group_pdm_user` to `base.default_user`.
  - **Callers**: Odoo security registry, `ir.model.access.csv`, `hackpdm_rules.xml`, `hp_guard.is_pdm_admin()`, `PdmWorkflowService.Delete.cs` (`res.users.has_group`).
  - **Callees**: `base.group_user`, `base.group_system`, `base.default_user`.

- **Name**: `Odoo/addons/hackpdm/security/ir.model.access.csv`
  - **Purpose**: Grants per-group CRUD permissions (`read`, `write`, `create`, `unlink`) across all 17 `hp.*` models.
  - **Responsibilities**: Grants `group_pdm_viewer` read-only on 16 models (`hp.node` gets `create`, no access on `hp.upload`); `group_pdm_user` read/create on `hp.node`/`hp.directory`/`hp.upload`, read/write/create on `hp.entry`/`hp.version`/`hp.pdm.commit`/`hp.record.staged`, read-only on lookup/config/release models; `group_pdm_admin` full CRUD on all 17 models.
  - **Callers**: Odoo ORM `check_access_rights()` on every RPC.
  - **Callees**: `hackpdm_groups.xml`, `ir.model` definitions for all `hp.*` models.

- **Name**: `Odoo/addons/hackpdm/security/hackpdm_rules.xml` (`ir.rule` record rules)
  - **Purpose**: Isolates uncommitted commits, staged rows, and chunked uploads per creator while allowing administrators full visibility.
  - **Responsibilities**: Restricts `hp.record.staged` (`committing_id.create_uid = user.id`), `hp.upload` (`create_uid = user.id`), and `hp.pdm.commit` (`create_uid = user.id`) for non-admins; grants `group_pdm_admin` `[(1, '=', 1)]`.
  - **Callers**: Odoo ORM `search`/`read`/`write`/`unlink`/`check_access_rule()`.
  - **Callees**: `hp.record.staged`, `hp.upload`, `hp.pdm.commit`, `hackpdm_groups.xml`.

- **Name**: `Odoo/addons/hackpdm/data/hp_settings_data.xml` (`noupdate="1"` `hp.settings` seeds)
  - **Purpose**: Seeds default server-enforced policy and client-update `hp.settings` records without overwriting admin changes on upgrade.
  - **Responsibilities**: Seeds `restrict_properties` (`bool=True`), `restrict_types` (`bool=True`), `client_version` (`char='>=1.1.0, <2.0.0'`), `client_latest_version` (`char`), `client_download_url` (`char`), and `client_download_sha256` (`char`).
  - **Callers**: `hp_entry.py`, `hp_pdm_commit.py`, `publish_client_release.py`, `OdooDefaults.cs`, `ClientUpdate.cs`, `HackUpdater.cs`, `AddonSeedDataFileTests.cs`.
  - **Callees**: `hp.settings`.

- **Name**: `Odoo/addons/hackpdm/data/hp_upload_cron.xml` (`ir_cron_hp_upload_gc`)
  - **Purpose**: Schedules daily garbage collection of committed and expired `hp.upload` records and spool files.
  - **Responsibilities**: Invokes `model._gc_uploads()` on `hp.upload` every 1 day (`numbercall=-1`, `active=True`).
  - **Callers**: Odoo cron runner (`--max-cron-threads=1`).
  - **Callees**: `hp.upload._gc_uploads()`.

- **Name**: `Odoo/addons/hackpdm/views/hp_directory_views.xml`
  - **Purpose**: Defines the Odoo web UI tree view, window action, and top-level `hackpdm` menu for `hp.directory`.
  - **Responsibilities**: Declares `hp_directory_view_tree`, `action_hp_directory`, `hack_menu_root`, and `hack_menu_directory`.
  - **Callers**: Odoo web client.
  - **Callees**: `hp.directory`.

- **Name**: `Odoo/addons/hackpdm/views/hp_entry_views.xml`
  - **Purpose**: Defines the Odoo web UI form view and window action for `hp.entry`.
  - **Responsibilities**: Declares `hp_entry_view_form` and `ir_actions_act_window_hp_entry`.
  - **Callers**: Odoo web client.
  - **Callees**: `hp.entry`.

- **Name**: `Odoo/addons/hackpdm/views/hp_version_views.xml`
  - **Purpose**: Defines the Odoo web UI form view and window action for `hp.version`.
  - **Responsibilities**: Declares `hp_version_view_form` and `ir_actions_act_window_hp_version`.
  - **Callers**: Odoo web client.
  - **Callees**: `hp.version`.

- **Name**: `Odoo/addons/hackpdm/migrations/16.0.1.1.0/post-migrate.py` (`migrate`)
  - **Purpose**: Migrates legacy `hp_entry` checkout columns onto each checked-out entry's latest `hp_version` row during upgrade to `16.0.1.1.0`.
  - **Responsibilities**: Inspects `information_schema.columns` on `hp_entry` and copies active checkouts to the latest `hp_version` per `entry_id`.
  - **Callers**: Odoo migration manager on module upgrade; `Odoo/addons/hackpdm/tests/test_functions.py`.
  - **Callees**: PostgreSQL `hp_entry` and `hp_version` tables.

- **Name**: `Odoo/addons/hackpdm/migrations/16.0.1.2.0/post-migrate.py` (`migrate`)
  - **Purpose**: Upgrades pre-RBAC databases by adding all existing internal users to `hackpdm.group_pdm_user`.
  - **Responsibilities**: Searches `res.users` (`active_test=False`, `share=False`) and adds `hackpdm.group_pdm_user`.
  - **Callers**: Odoo migration manager on module upgrade to `16.0.1.2.0`.
  - **Callees**: `res.users`, `hackpdm.group_pdm_user`.

### 5.2 Odoo Models (`Odoo/addons/hackpdm/models/`)

- **Name**: `Odoo/addons/hackpdm/models/hp_guard.py` (`hp.domain.guard`, guard helpers)
  - **Purpose**: Provides central RBAC, path-safe filename validation, case-insensitive SQL unique index creation, and domain/field-traversal anti-oracle guards.
  - **Responsibilities**: `is_pdm_admin`/`require_admin`; `name_problem`/`check_name` (blocks traversal, illegal chars, trailing dots/spaces, Windows device stems); `create_case_insensitive_unique_index`; `check_field_path`/`check_domain`/`check_order_spec`/`check_read_group_args` enforcing `_SAFE_RES_USERS_TRAVERSAL_FIELDS`, `_SAFE_IR_ATTACHMENT_TRAVERSAL_FIELDS`, `_SENSITIVE_*`, and `_FORBIDDEN_TRAVERSAL_MODELS`; overrides `_search`, `_read_group_raw`, `_name_search` on `hp.domain.guard`.
  - **Callers**: `hp_common_model.py`, `res_users.py`, `hp_settings.py`, `hp_upload.py`, and all `hp_*.py` models.
  - **Callees**: Odoo `models.AbstractModel`, `odoo.tools.sql`, PostgreSQL cursor.

- **Name**: `Odoo/addons/hackpdm/models/res_users.py` (`ResUsersDomainGuard`, `_inherit = "res.users"`)
  - **Purpose**: Prevents non-admin credential/login/group enumeration on `res.users` while avoiding schema DDL locks during `hackpdm` module init/upgrade.
  - **Responsibilities**: Skips `_auto_init` when `context.get("module") == "hackpdm"`; restricts non-admin `read` of other users to `_SAFE_RES_USERS_TRAVERSAL_FIELDS`; validates `_search`, `read_group`, `_read_group_raw`, `_name_search` (name-only for non-admins).
  - **Callers**: `OdooDefaults` (`res.users` `search_read`), `PdmWorkflowService.Delete.cs` (`has_group`), Odoo ORM, `hp.common.model` traversals.
  - **Callees**: `hp_guard`, `base` `res.users`.

- **Name**: `Odoo/addons/hackpdm/models/hp_common_model.py` (`hp.common.model`, `AbstractModel`, `_inherit = "hp.domain.guard"`)
  - **Purpose**: Base abstract model shared by most `hp.*` models providing `commit_id` provenance and guarded RPC read helpers.
  - **Responsibilities**: Defines `commit_id`; exposes `smart_read(domain, ids, fields)`, `fast_read(ids, fields)`, and `related_browse(ids, field_name, fields)` with `hp_guard` validation.
  - **Callers**: `Repository<T>.RelatedAsync` (`HpRecord.cs`), `EntryDetailsService`, `OdooRpc` (`smart_read`/`related_browse`), `Odoo/addons/hackpdm/tests`, `tests/e2e/security/`.
  - **Callees**: `hp_guard`, `hp.pdm.commit`, Odoo ORM `search`/`browse`/`read`.

- **Name**: `Odoo/addons/hackpdm/models/hp_category.py` (`hp.category`, `hp.category.property`)
  - **Purpose**: Defines file categories (`track_version`, `track_depends`) and category-to-property mappings editable only by administrators.
  - **Responsibilities**: Defines `hp.category` and `hp.category.property`; enforces `hp_guard.require_admin` in `create`/`write`/`unlink`.
  - **Callers**: `OdooDefaults` (`HpCategory`), `hp.directory.default_cat`, `hp.type.cat_id`, `hp.entry.cat_id`.
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.property`.

- **Name**: `Odoo/addons/hackpdm/models/hp_property.py` (`hp.property`)
  - **Purpose**: Defines searchable custom property definitions (`name`, `prop_type`, `active`) editable only by administrators.
  - **Responsibilities**: Defines `name`, `prop_type` (`text`/`number`/`yesno`/`date`), `active`; enforces `hp_guard.require_admin` on `create`/`write`/`unlink`.
  - **Callers**: `OdooDefaults` (`HpProperty`), `EntrySearchService`, `hp.version.property`, `hp.category.property`, `hp.pdm.commit`.
  - **Callees**: `hp_guard`, `hp.common.model`.

- **Name**: `Odoo/addons/hackpdm/models/hp_type.py` (`hp.type`)
  - **Purpose**: Defines allowed vault file extensions, MIME/regex hints, icons, and default categories editable only by administrators.
  - **Responsibilities**: Defines `description`, `file_ext`, `type_regex`, `icon`, `cat_id`; enforces `hp_guard.require_admin` on `create`/`write`/`unlink`.
  - **Callers**: `OdooDefaults` (`HpType`), `OdooFileTypeManagerViewModel`, `hp.entry.type_id`, `hp.entry._check_restricted_type()`.
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.category`.

- **Name**: `Odoo/addons/hackpdm/models/hp_node.py` (`hp.node`)
  - **Purpose**: Represents client workstation machines (`name`, `node_latest_ids`) registered by users at login.
  - **Responsibilities**: Stores machine node names and latest-version links; blocks non-admins from supplying `node_latest_ids` on `create`.
  - **Callers**: `OdooLookupCache.LoadAsync`, `CheckoutOperations`, `HpPDMCommit` (`node_by`).
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.version`.

- **Name**: `Odoo/addons/hackpdm/models/hp_directory.py` (`hp.directory`)
  - **Purpose**: Hierarchical vault folder model (`_parent_store = True`) providing tree traversal, entry listing, and commit path lookup RPCs.
  - **Responsibilities**: Enforces `hp_directory_parent_name_ci_uniq` index, path-safe names, valid non-deleted parent/ancestor checks, and CTE cascading `deleted=True`; exposes `get_children_directories_by_id`, `get_entries`, `get_all_entry_ids`, and `last_available_directory`.
  - **Callers**: `HpDirectory` (`HpDirectory.cs`), `DirectoryTreeService`, `EntryListService`, `PdmWorkflowService`, `CommitOperations`, `DependencyGraphViewModel`.
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.entry`, `hp.category`, PostgreSQL `hp_directory`.

- **Name**: `Odoo/addons/hackpdm/models/hp_entry.py` (`hp.entry.name.filter`, `hp.entry`)
  - **Purpose**: Represents logical vault files, filename filter rules, checkout proxy fields, latest version/release resolution, and atomic permanent delete.
  - **Responsibilities**: Enforces `hp_entry_dir_name_ci_uniq` and `hp_entry_windows_complete_name_ci_idx` indexes, `hp.entry.name.filter` regexes, `restrict_types`, non-deleted `dir_id` + ancestors, and `_HOLDER_ONLY_FIELDS` checkout lock; clearing `is_checked_out=False` clears `checkout_*`; exposes admin-only `permanent_delete(entry_ids)`.
  - **Callers**: `HpEntry`, `DeleteOperations`, `CheckoutOperations`, `EntrySearchService`, `PdmDependencyQueries`, `CommitOperations`.
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.directory`, `hp.type`, `hp.version`, `hp.release`, `hp.release.review`, `hp.release.version.rel`, `hp.version.property`, `hp.settings`.

- **Name**: `Odoo/addons/hackpdm/models/hp_dependency_graph.py` (`hp.entry` extension)
  - **Purpose**: Computes multi-direction dependency graphs across latest file versions for the client Dependency Graph view.
  - **Responsibilities**: Exposes `dependency_graph(entry_ids, direction="children", max_depth=50, max_nodes=2000)` using level-by-level bidirectional BFS (`_walk_bidirectional`) returning `{roots, nodes, edges, truncated}`.
  - **Callers**: `DependencyGraphLoader` (`Src/HackPDM.Core/Graph/DependencyGraphLoader.cs`), `TestDependencyGraph`, `tests/e2e`.
  - **Callees**: `hp.entry`, `hp.version` (`child_ids`, `latest_version_id`).

- **Name**: `Odoo/addons/hackpdm/models/hp_version.py` (`hp.version`, `hp.version.property`)
  - **Purpose**: Stores immutable file revisions, binary attachments, preview thumbnails, dependency links, checkout state, recursive dependency queries, chunked downloads, and filestore GC.
  - **Responsibilities**: Locks `hp_entry` `FOR UPDATE` on `create` (MVCC `40001` safe), requires prior checkout for `v2+`, enforces `_IMMUTABLE_VERSION_FIELDS` and `preview_image` validation (`<= 4 MiB` PNG/JPEG/GIF/BMP/WebP); exposes `get_recursive_dependency*` CTEs, `read_contents` (`<= 8 MiB`), `checkout_entry`, and admin-only `cleanup_filestore`.
  - **Callers**: `HpVersion`, `CheckoutOperations`, `ContentTransfer`, `DownloadOperations`, `PdmDependencyQueries`, `VersionFileService`, `EntryDetailsService`, `hp.pdm.commit`.
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.entry`, `hp.node`, `hp.release`, `hp.upload`, `ir.attachment`, PostgreSQL `hp_version_relationship`.

- **Name**: `Odoo/addons/hackpdm/models/hp_settings.py` (`hp.settings`, `_inherit = "hp.domain.guard"`)
  - **Purpose**: Stores typed server configuration key-value pairs (`restrict_types`, `restrict_properties`, `client_version*`, `client_download_*`, `max_batch_size`, `max_concurrency`, `swdocmgr_key`).
  - **Responsibilities**: Enforces unique `name` SQL constraint across typed columns (`bool`/`int`/`char`/`float`/`date`) and exposes `get_bool(name, default=False)`.
  - **Callers**: `OdooLookupCache.LoadAsync`, `HackUpdater` / `AboutUpdatesViewModel`, `publish_client_release.py`, `hp.entry`, `hp.pdm.commit`.
  - **Callees**: `hp_guard`.

- **Name**: `Odoo/addons/hackpdm/models/hp_release.py` (`hp.release`, `hp.release.version.rel`)
  - **Purpose**: Records approved file version releases and related release version links, restricted to administrator mutation.
  - **Responsibilities**: Defines release metadata/relations and enforces `hp_guard.require_admin` on `create`/`write`/`unlink`.
  - **Callers**: `hp.release.review.reviewer_decision()`, `hp.entry`, `hp.version`.
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.version`, `hp.release.review`, `res.users`.

- **Name**: `Odoo/addons/hackpdm/models/hp_release_review.py` (`hp.release.review`)
  - **Purpose**: Tracks release review requests and exposes an atomic administrator approval/rejection RPC.
  - **Responsibilities**: Restricts CRUD to admins and exposes `reviewer_decision(review_id, accepted, note=None)` creating `hp.release` and linking `version.release_id` on approval.
  - **Callers**: Odoo web UI / admin RPC (`tests/e2e`), `hp.entry.permanent_delete()`.
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.release`, `hp.version`, `hp.entry`.

- **Name**: `Odoo/addons/hackpdm/models/hp_record_staged.py` (`hp.record.staged`, `TransientModel`)
  - **Purpose**: Ephemeral staging table (`_transient_max_hours = 24.0`) holding JSON payloads for an in-progress `hp.pdm.commit` batch.
  - **Responsibilities**: Restricts non-admins to their own commit, validates dict payloads, and enforces `_STAGEABLE` model allowlist.
  - **Callers**: `CommitStaging`, `HpRecord.PreStageRec`, `hp.pdm.commit`.
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.pdm.commit`.

- **Name**: `Odoo/addons/hackpdm/models/hp_upload.py` (`hp.upload`, `_inherit = "hp.domain.guard"`)
  - **Purpose**: Implements chunked binary file uploads spooled to `<filestore>/hackpdm_uploads/` so large files bypass single JSON-RPC body limits and DB bloat.
  - **Responsibilities**: Exposes `upload_begin(size, checksum)` (`MAX_FILE_BYTES = 2^31 - 1`, `8 MiB` chunks), `upload_chunk(upload_id, offset, data)` (`FOR UPDATE` contiguous/idempotent offset check), `upload_finish(upload_id)` (SHA-1 verification), `_committable`/`_attach_to` (hard-link/copy without text indexing), and `_gc_uploads()`.
  - **Callers**: `ContentTransfer`, `hp.pdm.commit`, `hp.version.cleanup_filestore()`, `ir_cron_hp_upload_gc`.
  - **Callees**: `hp_guard`, `ir.attachment`, `odoo.tools.config.filestore`, `python-magic`.

- **Name**: `Odoo/addons/hackpdm/models/hp_pdm_commit.py` (`hp.pdm.commit`)
  - **Purpose**: Coordinates atomic all-or-nothing multi-model PDM commits and staged-batch resets.
  - **Responsibilities**: Enforces commit ownership; exposes `clear_commit(rec_id)` and `start_commit(commit_ids)` executing staged `model_order` inside a DB savepoint, attaching uploads, clearing prior checkouts, re-raising transient PG `40001`/`40P01`/`55P03` errors, or recording `handle_commit_failure`.
  - **Callers**: `OdooRpc`, `HpPDMCommit` (`HpPDMCommit.cs`), `CommitOperations`, `PdmWorkflowService.Commit`.
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.record.staged`, `hp.directory`, `hp.entry`, `hp.version`, `hp.version.property`, `hp.upload`, `hp.settings`, `hp.entry.name.filter`, `hp.property`.

### 5.3 Test-Only Addon (`Odoo/addons/hackpdm_test/`)

| Name | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- |
| `Odoo/addons/hackpdm_test/__manifest__.py` | Isolated dev/CI test addon manifest (`hackpdm_test` v16.0.1.0.0) | Declares `depends: ['hackpdm']`, `application: False`, loads ACL CSV and XML test data (excluded from prod & E2E) | Dev/CI installs only | `hackpdm`, `Odoo/addons/hackpdm_test/__init__.py` |
| `Odoo/addons/hackpdm_test/__init__.py` | Addon Python package initializer | Imports `models` subpackage | Odoo addon loader | `Odoo/addons/hackpdm_test/models/__init__.py` |
| `Odoo/addons/hackpdm_test/models/__init__.py` | Test model subpackage initializer | Imports `hp_test` module | `Odoo/addons/hackpdm_test/__init__.py` | `Odoo/addons/hackpdm_test/models/hp_test.py` |
| `Odoo/addons/hackpdm_test/models/hp_test.py` | Sandbox `hp.test` model (`_inherit = "hp.common.model"`) | Exercises every Odoo field type (`Binary`, `Json`, `Html`, `Monetary`, M2O/O2M/M2M, `_parent_store`) | Dev/test fixtures when installed | `hp.common.model`, `res.currency` |
| `Odoo/addons/hackpdm_test/data/hp_test_data.xml` | Seed fixture data for `hp.test` | Creates `hp_test_data_one` and `hp_test_data_two` sample records | Odoo data loader (`hackpdm_test`) | `hp.test` |
| `Odoo/addons/hackpdm_test/security/ir.model.access.csv` | Access control list for `hp.test` | Restricts `hp.test` full CRUD strictly to `hackpdm.group_pdm_admin` | Odoo ORM access checks | `hp.test`, `hackpdm.group_pdm_admin` |

---

## 6. Production Deployment, Packaging, Installer, CI/CD, Docs & Root Config

### 6.1 Production Deployment, Reverse Proxies & Odoo Scripts (`Odoo/deploy/`, `Odoo/config/`, `Odoo/ci/`, `Odoo/*.sh`)

| Name | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- |
| `Odoo/deploy/docker-compose.prod.yml` | Production Docker Compose stack (`postgres`, `odoo`, `caddy`) | Runs `postgres:15-alpine` (SCRAM-SHA-256), builds `Odoo/ci/Dockerfile` mounting only `../addons/hackpdm:ro`, writes `/var/lib/odoo/.odoo-prod.conf`, exposes `caddy:2-alpine` on 80/443 | Operators (`docker compose -f docker-compose.prod.yml`) | `Odoo/deploy/.env`, `Odoo/ci/Dockerfile`, `Odoo/deploy/caddy/Caddyfile`, `Odoo/addons/hackpdm/` |
| `Odoo/deploy/.env.example` | Production Compose environment template | Documents `HACKPDM_DOMAIN`, `ODOO_DB`, `POSTGRES_*`, `ODOO_ADMIN_PASSWD`, `ODOO_WORKERS`, and PostgreSQL tuning vars | Operators creating `.env` | `Odoo/deploy/docker-compose.prod.yml` |
| `Odoo/deploy/caddy/Caddyfile` | Caddy 2 production TLS reverse proxy config | Terminates automatic HTTPS (TLS 1.2+/1.3), sets security headers, `160MB` body limit, blocks `/web/database*` (403), proxies `/websocket*` (`8072`) & `/` (`8069`) with 1200s timeouts | `caddy` container in `docker-compose.prod.yml` | `odoo:8069`, `odoo:8072` |
| `Odoo/deploy/nginx/hackpdm.conf` | Bare-metal Nginx TLS reverse proxy config | Redirects 80->443, enforces TLS 1.2/1.3 + security headers, `160m` body limit, blocks `/web/database`, rate-limits login (`5r/m`) & `/jsonrpc` (`30r/s`), proxies to loopback Odoo | Bare-metal Nginx service | `127.0.0.1:8069`, `127.0.0.1:8072` |
| `Odoo/deploy/backup.sh` | Atomic DB + filestore backup script | Runs `pg_dump -Fc`, tars filestore, emits `SHA256SUMS` (`0600`), supports bare-metal or `DOCKER_PG`/`DOCKER_ODOO`, prunes backups older than `RETENTION_DAYS` | Cron / systemd timer | `pg_dump`, `tar`, `sha256sum`, Docker or `DATA_DIR` |
| `Odoo/deploy/restore.sh` | Disaster-recovery DB + filestore restore script | Verifies `SHA256SUMS`, creates `TARGET_DB`, runs `pg_restore`, restores matching filestore (bare-metal or `DOCKER_PG`/`DOCKER_ODOO`) | Operator DR procedures | `sha256sum`, `createdb`, `pg_restore`, `tar` |
| `Odoo/deploy/healthcheck.sh` | Nagios-compatible health/cert/disk monitor | Checks `/web/health`, HTTP->HTTPS redirect, `/web/database/manager` block, TLS cert expiry (`CERT_MIN_DAYS`), and disk usage (`DISK_WARN_PCT`/`DISK_CRIT_PCT`) | Cron / monitoring agent | `curl`, `openssl`, `df`, HTTPS endpoint |
| `Odoo/deploy/publish_client_release.py` | XML-RPC client release metadata publisher | Validates version spec, 64-char SHA-256, and `https://`/UNC URL; authenticates `/xmlrpc/2/common`; upserts `hp.settings` `client_*` keys | `windows-release.yml`, `rollout-update.yml`, operator CLI | Odoo `/xmlrpc/2/common`, `/xmlrpc/2/object` (`hp.settings`) |
| `Odoo/deploy/logrotate-odoo` | Bare-metal Odoo log rotation config | Daily rotation, 30 compressed logs, `copytruncate`, `create 0640 odoo odoo` | `Odoo/setup.sh`, system `logrotate` | `/var/log/odoo/odoo.log` |
| `Odoo/deploy/README.md` | Production server deployment & ops runbook | Documents Docker Compose & bare-metal setup, RBAC/firewall checklist, backup/restore/healthcheck, logrotate, and `publish_client_release.py` | Operators / admins | `Odoo/deploy/*`, `Odoo/config/odoo.conf.example`, `Odoo/setup.sh` |
| `Odoo/config/odoo.conf.example` | Bare-metal production `odoo.conf` template | Sets loopback binding (`127.0.0.1`), `proxy_mode=True`, `list_db=False`, `without_demo=all`, `workers=5`, 1200s timeouts, memory limits | Operators configuring `/etc/odoo/odoo.conf` | Odoo 16.0 server |
| `Odoo/setup.sh` | Hardened Ubuntu/Debian bare-metal installer | Installs deps & PG non-superuser role, clones Odoo 16.0 + `venv` + `python-magic`, writes `/etc/odoo/odoo.conf` (`0600`), installs `logrotate-odoo` and `odoo.service` | Server provisioning admin | `apt-get`, `postgresql`, `git`, `systemd`, `Odoo/deploy/logrotate-odoo` |
| `Odoo/launch_odoo_gui.sh` | Developer convenience local Odoo launcher | Restarts local Odoo inside `gnome-terminal` with `-u hackpdm` | Local Linux developer | `/opt/odoo/odoo-bin`, `config/odoo.conf` |
| `Odoo/pyrightconfig.json` | Pyright Python 3.11 analysis configuration | Sets `extraPaths` (`addons`, `odoo-app/addons`, `odoo-app/odoo`) with `typeCheckingMode: off` | VS Code / Pyright | `Odoo/addons/` |
| `Odoo/ci/Dockerfile` | Odoo 16.0 + `python-magic` Docker image | Extends `odoo:16.0` installing `python-magic` via `pip3` | `docker-compose.prod.yml`, `run_local_smoke.sh`, `docker_stack.py`, `odoo-integration.yml` | `odoo:16.0` base image |
| `Odoo/ci/run_local_smoke.sh` | Local mirror of `odoo-integration.yml` | Boots `hackpdm-smoke-*` PG + Odoo, runs `/hackpdm` tests, seeds data, runs `HackPDM.Tests`, builds & runs multi-theme `xvfb-run` smoke tests | Developers (`--tests-only` / `--smoke-only`) | `docker`, `Odoo/ci/Dockerfile`, `seed_smoke_data.py`, `HackPDM.Tests`, `HackPDM` |
| `Odoo/ci/seed_smoke_data.py` | XML-RPC CI/smoke vault seeder | Idempotently ensures `root` (`id=1`), types, properties, `~$*` filter, text files, and 5-file CAD assembly DAG | `odoo-integration.yml`, `run_local_smoke.sh` | Odoo `/xmlrpc/2/common`, `/xmlrpc/2/object` |

### 6.2 Installer, Linux Packaging & GitHub Actions Workflows

| Name | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- |
| `installer/HackPDM.iss` | Inno Setup 6.3+ Windows x64 installer script | Packages self-contained publish into per-user `{localappdata}\Programs\HackPDM` (`PrivilegesRequired=lowest`, `CloseApplications=yes`, LZMA2) | `windows-release.yml`, `ISCC.exe` | `publish/HackPDM/*`, `Src/HackPDM/Assets/hackpdm-icon.ico`, `LICENSE` |
| `packaging/linux/hackpdm.desktop` | XDG desktop entry template for Linux tarballs | Declares desktop launcher metadata (`Exec=HackPDM`, `Icon=hackpdm`, `StartupWMClass=HackPDM`) | `desktop-release.yml`, `install-desktop-entry.sh` | `HackPDM` executable |
| `packaging/linux/install-desktop-entry.sh` | Per-user Linux desktop entry installer | Copies `Square150x150Logo.scale-200.png` icon, rewrites `Exec=` to `$APP_DIR/HackPDM`, runs `update-desktop-database` | Linux end users | `hackpdm.desktop`, `Assets/Square150x150Logo.scale-200.png` |
| `.github/workflows/windows-release.yml` | Windows CI build, test, signing, GitHub Release & Odoo rollout | Runs `HackPDM.Tests`, publishes `win-x64`, optionally Authenticode-signs `.exe`/installer, releases `.zip` + `-setup.exe` + `.sha256` on `v*`, runs `publish_client_release.py` | GitHub `push`/`pull_request`/`workflow_dispatch` | `HackPDM.Tests`, `HackPDM`, `HackPDM.iss`, `signtool.exe`, `publish_client_release.py` |
| `.github/workflows/desktop-release.yml` | Linux & macOS CI build, test, tarball & GitHub Release | Runs `HackPDM.Tests`, publishes `net10.0-desktop` (`linux-x64`, `osx-arm64`, `osx-x64`), bundles `packaging/linux/*`, uploads `.tar.gz` + `.sha256` on `v*` | GitHub `push` (`v*` tags), `workflow_dispatch` | `HackPDM.Tests`, `HackPDM`, `packaging/linux/*`, `gh-release` |
| `.github/workflows/odoo-integration.yml` | Full Odoo 16.0 + .NET + WinUI Smoke CI pipeline | Builds `Odoo/ci/Dockerfile`, runs `--test-tags /hackpdm`, seeds `seed_smoke_data.py`, runs `dotnet test HackPDM.Tests`, runs `xvfb-run` `SmokeTestRunner`, uploads `TestResults` | GitHub `push`/`pull_request` on `Odoo/**` or `Src/**`, `workflow_dispatch` | `Odoo/ci/*`, `Odoo/addons/hackpdm/`, `HackPDM.Tests`, `HackPDM` |
| `.github/workflows/rollout-update.yml` | Manual release-to-Odoo rollout/rollback workflow | Downloads `<SETUP_NAME>.sha256` from GitHub Release, computes `client_version` rule (`soft`/`mandatory`/`exact`/`custom`), calls `publish_client_release.py` | Operators via GitHub `workflow_dispatch` | GitHub Releases (`gh`), `publish_client_release.py`, Odoo `hp.settings` |

### 6.3 Root Build, Workspace Config & Repository Documentation

| Name | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- |
| `HackPDM.sln` | Visual Studio / `dotnet` solution file | Registers `HackPDM`, `HackPDM.Core`, `HackPDM.Tests`, `tools/WyrmpdmSync`, and `tools/WyrmpdmSync.Tests` | `dotnet` CLI, Visual Studio, `.agents/environment.json` | All 5 `.csproj` files |
| `global.json` | Pins .NET SDK (`10.0.103`) & `Uno.Sdk` (`6.7.30`) | Guarantees reproducible .NET 10 / Uno SDK builds across local & CI | `dotnet` CLI, GitHub Actions workflows | .NET SDK 10.0.103, Uno.Sdk 6.7.30 |
| `Directory.Build.props` | Shared MSBuild version & C# 14 properties | Sets `LangVersion=14`, default `HackPdmVersion=1.1.0`, `AssemblyVersion`/`FileVersion`/`InformationalVersion`/`ApplicationDisplayVersion` | MSBuild / all `.csproj` projects | `Src/*/*.csproj`, `tools/*/*.csproj` |
| `docker-compose.yaml` | Local self-hosted Penpot 2.18 design stack | Runs Penpot frontend (`:9001`), backend, admin, MCP, exporter, Postgres 15, Valkey, Mailpit (`:8025`) for design sync | Designers/devs (`docker compose up`) | Penpot 2.18 images, `tools/WyrmpdmSync` |
| `.editorconfig` | Repository-wide C# / XAML formatting & analyzer rules | Enforces tab indentation, CRLF for C#, naming, style rules, and analyzer severities | IDE / Roslyn analyzers / `dotnet build` | All `.cs`/`.xaml` files |
| `.gitattributes` | Git line-ending and binary-file handling rules | Marks `* text=auto` and binary attributes for `.psd`, `.xcf`, `.ico`, `.png`, `.jpg`, `.gif`, `.SLDPRT`, `.SLDASM`, `.dll` | Git checkout/diff/merge | Repo files |
| `.gitignore` | Git ignore rules for build/IDE/secret artifacts | Excludes `bin/`, `obj/`, `.vs/`, `TestResults/`, `design/.penpot-token`, `design/.cache/`, credentials, and local logs | Git CLI / IDE | Working tree |
| `LICENSE` | Repository open-source software license | Declares legal licensing terms; bundled in Windows installer | Legal / `installer/HackPDM.iss` / `AboutUpdatesView` | None |
| `.agents/environment.json` | Linux agent sandbox bootstrap script | Installs .NET SDK (`global.json`), restores `HackPDM.sln`, configures PG 15, clones Odoo 16.0, builds `uv` `odoo-venv` | Coding agent sandbox init | `global.json`, `HackPDM.sln`, Odoo 16.0 |
| `.junie/mcp/mcp.json` | JetBrains Junie MCP server configuration | Registers `UnoApp` (`uno.devserver`) and `UnoDocs` (`mcp.platform.uno/v1`) MCP endpoints | JetBrains Junie | `uno.devserver`, `mcp.platform.uno` |
| `.vscode/extensions.json` | VS Code extension recommendations | Recommends `unoplatform.vscode` | VS Code | `unoplatform.vscode` |
| `.vscode/settings.json` | VS Code workspace settings | Sets `python.languageServer: "None"` to avoid conflicts with `Odoo/pyrightconfig.json` | VS Code | `Odoo/pyrightconfig.json` |
| `.vscode/launch.json` | VS Code debugger launch configuration template | Placeholder launch configuration file for workspace debugging | VS Code Debugger | None |
| `.vscode/tasks.json` | VS Code workspace tasks template | Placeholder task configuration file for IDE builds/tasks | VS Code Tasks | None |
| `README.md` | Top-level project overview & documentation index | Summarizes WyrmPDM architecture, quickstart, build/test commands, and links to all repository docs | Engineers, operators, contributors | `CODEBASE_MAP.md`, `ARCHITECTURE.md`, `API.md`, `ROADMAP.md`, `docs/*` |
| `ARCHITECTURE.md` | System architecture & design guide | Explains desktop client, `HackPDM.Core`, Odoo 16.0 backend, `WyrmpdmSync`, and key data flows | Engineers, architects | `CODEBASE_MAP.md`, `Src/*`, `Odoo/*`, `tools/WyrmpdmSync` |
| `API.md` | Odoo JSON-RPC & model API specification | Documents all 17 `hp.*` models, custom RPC signatures, 3-tier RBAC ACL/rule matrices, chunked transfers, `hp.settings`, and retry semantics | Client devs, integrators, security reviewers | `Odoo/addons/hackpdm/`, `Src/HackPDM.Core/Odoo/` |
| `ROADMAP.md` | Penpot design sync & UI modernization roadmap | Tracks Penpot cloud sync milestones, linked views vs `pp:Id` anchors, and remaining UI/settings backlog | UI devs, designers | `design/penpot-sync.json`, `tools/WyrmpdmSync`, `Src/HackPDM/` |
| `CODEBASE_MAP.md` | Comprehensive codebase map (this document) | Maps name, purpose, responsibilities, callers, and callees for every file and end-to-end flow in the repository | Engineers, agents, reviewers | All repository subsystems |
| `docs/ADMIN_RUNBOOK.md` | Production administrator & security operations runbook | Covers RBAC provisioning, `hp.settings` policy keys, migrations, backup/restore, healthchecks, logrotate, filestore GC, and client log/credential paths | System/PDM administrators | `Odoo/addons/hackpdm/`, `Odoo/deploy/*`, `AppDataPaths` |
| `docs/AUTOMATION.md` | Automation Bridge IPC & command reference | Documents env/token configuration, UDS/pipe NDJSON-RPC 2.0 protocol, event hub, dialog scopes, and all 87 commands | Test engineers, plugin/automation authors | `Src/HackPDM.Core/Automation/`, `Src/HackPDM/Automation/` |
| `docs/ENGINEER_QUICKSTART.md` | End-user engineer onboarding & workflow guide | Walks through installation, config/login, File Manager status codes, checkout/commit/get-latest/undo, SolidWorks workflows, Search, Graph, PiP, and logs | Mechanical/CAD engineers | `Src/HackPDM/` workflows & UI views |
| `docs/RELEASING.md` | Client build, signing, packaging & release rollout guide | Documents `Directory.Build.props`, `HackPDM.iss`, Linux packaging, CI release workflows, `publish_client_release.py`, and `HackUpdater` behavior | Release engineers | `Directory.Build.props`, `installer/`, `packaging/`, `.github/workflows/*`, `publish_client_release.py` |
| `docs/analysis/AUDIT_REPORT.md` | Historical codebase audit report | Records earlier architectural/code quality/stability audit findings and remediation notes | Engineering maintainers | `Src/*`, `Odoo/*` |
| `docs/analysis/PRODUCTION_AUDIT_REPORT.md` | Production readiness & security audit report | Records production security, concurrency, transport, and reliability audit findings across client, core, and Odoo | Engineering/security maintainers | `Src/*`, `Odoo/*`, `Odoo/deploy/*` |

---

## 7. Design Sync Tool (`tools/WyrmpdmSync` & `design/`)

Bidirectional CLI tool (`wyrmpdm-sync`) synchronizing Penpot design tokens, library colors, components, and view layer trees with `ThemePresets.cs`, XAML resource styles, and `pp:Id`-anchored XAML views via `design/penpot-sync.json`.

### 7.1 CLI, Penpot Client & Transit Codecs (`tools/WyrmpdmSync/Penpot/`)

- **Name**: `tools/WyrmpdmSync/WyrmpdmSync.csproj` (`wyrmpdm-sync`, `net10.0`)
  - **Purpose**: Executable CLI project referencing `HackPDM.Core`.
  - **Responsibilities**: Links `Src/HackPDM.Core/HackPDM.Core.csproj` directly so palette/form/role definitions are never duplicated, and exposes internals to `WyrmpdmSync.Tests`.
  - **Callers**: `dotnet run --project tools/WyrmpdmSync`, `tools/WyrmpdmSync.Tests/WyrmpdmSync.Tests.csproj`, `HackPDM.sln`.
  - **Callees**: `Src/HackPDM.Core/HackPDM.Core.csproj`.

- **Name**: `tools/WyrmpdmSync/Program.cs` (`Cli`, `XamlFiles`, `XamlViews`)
  - **Purpose**: CLI dispatcher implementing `whoami`, `init`, `fetch`, `status`, `pull`, and `push` commands.
  - **Responsibilities**: Parses `--file <id>`, `--cached`, `--all`, `--dry-run`, `--prefer penpot|code` (`DefaultFileId = 3db45ae8-1dfd-81ce-8009-0028caf8f15e`); coordinates token, component style, Dark/Light theme drift, and view layout sync; returns exit `2` on `status` diffs and `1` if `push` skips all changes.
  - **Callers**: Developer CLI (`wyrmpdm-sync <command>`).
  - **Callees**: `RepoPaths`, `PenpotClient`, `PenpotFile`, `ChangeBuilder`, `SyncManifest`, `ThemePresetsSource`, `TokenSync`, `ComponentSync`, `LayoutSync`, `LayoutCreate`, `XamlStyles`, `XamlView`.

- **Name**: `tools/WyrmpdmSync/RepoPaths.cs` (`RepoPaths`, `SyncException`)
  - **Purpose**: Locates repository root (`HackPDM.sln`), design artifact paths (`penpot-sync.json`, `.penpot-token`, `.cache/penpot-file.json`), and user-facing error exception.
  - **Responsibilities**: Resolves normalized forward-slash repo-relative paths stored in `design/penpot-sync.json`.
  - **Callers**: `Cli`, `PenpotClient`, `ThemePresetsSource`, `WyrmpdmSync.Tests`.
  - **Callees**: `System.IO`.

- **Name**: `tools/WyrmpdmSync/Penpot/PenpotClient.cs` (`PenpotClient`)
  - **Purpose**: Authenticated HTTP client for Penpot's `/api/main/methods/*` RPC API using Transit and JSON payloads.
  - **Responsibilities**: Reads `PENPOT_TOKEN` or `design/.penpot-token` without leaking secrets; implements `GetProfileAsync` (`get-profile`), `GetFileAsync` (`get-file` via `application/transit+json`), and `UpdateFileAsync` (`update-file` via `TransitWriter` with optimistic `revn`/`vern`).
  - **Callers**: `Cli`, `BasicsTests`.
  - **Callees**: `RepoPaths`, `PenpotFile`, `Transit`, `TransitWriter`, `HttpClient`.

- **Name**: `tools/WyrmpdmSync/Penpot/PenpotFile.cs` (`PenpotToken`, `PenpotTokenSet`, `PenpotLibraryColor`, `PenpotComponent`, `PenpotPage`, `PenpotFile`)
  - **Purpose**: Parses decoded Penpot `get-file` payloads into pages, shapes, tokens, sets, library colors, active themes/sets, and component variants.
  - **Responsibilities**: Lazily decodes `fdata/objects-map` Transit strings, discovers token sets recursively, excludes deleted components, and resolves `MainShape`/`FindShape`.
  - **Callers**: `Cli`, `ChangeBuilder`, `TokenSync`, `ComponentSync`, `LayoutSync`, `LayoutCreate`, `Fakes`, `TransitTests`.
  - **Callees**: `Transit`.

- **Name**: `tools/WyrmpdmSync/Penpot/Transit.cs` (`Transit`)
  - **Purpose**: Decodes Penpot Transit-JSON responses (including bounded 1936-entry string key cache) into `System.Text.Json.Nodes`.
  - **Responsibilities**: Converts keywords (`~:`), UUIDs (`~u`), instants (`~m`), numbers, booleans, sets/lists, `ordered-map`/`cmap`, and tagged records while matching writer cache indexing.
  - **Callers**: `PenpotClient`, `PenpotFile`, `TransitTests`.
  - **Callees**: `System.Text.Json.Nodes`, `RepoPaths` (`SyncException`).

- **Name**: `tools/WyrmpdmSync/Penpot/TransitWriter.cs` (`TransitWriter`)
  - **Purpose**: Encodes change batches back into Penpot Transit-JSON so Clojure keywords, UUIDs, sets, and tagged records survive `update-file`.
  - **Responsibilities**: Converts camelCase keys to kebab-case, emits `~u`/`~:`/`~#set`/`~#tag` tokens, and leaves text `content` trees as plain strings.
  - **Callers**: `PenpotClient`, `TransitTests`, `LayoutSyncTests`.
  - **Callees**: `System.Text.Json.Nodes`.

- **Name**: `tools/WyrmpdmSync/Penpot/ShapeTree.cs` (`ShapeTree`)
  - **Purpose**: Walks and queries Penpot page `objects` maps in visual flex order and extracts/updates plain single-run text content.
  - **Responsibilities**: Reverses bottom-first `shapes` arrays for visual order, resolves/builds `"#n"` disambiguated layer paths, and reads/updates single-run text.
  - **Callers**: `LayoutSync`, `LayoutCreate`, `ElementValues`, `StyleValues`, `ChangeBuilder`, `LayoutSyncTests`.
  - **Callees**: `System.Text.Json.Nodes`.

- **Name**: `tools/WyrmpdmSync/Penpot/ShapeFactory.cs` (`ShapeFactory`, `NewLayer`)
  - **Purpose**: Constructs new Penpot frame, text-template clone, and linked component-copy object trees for `push`.
  - **Responsibilities**: Populates geometry (`selrect`/`points`/`matrix`), flex/grid frames, cloned text shapes, component instances, and ordered `add-obj` batches.
  - **Callers**: `LayoutCreate`, `LayoutSyncTests`.
  - **Callees**: `System.Text.Json.Nodes`.

- **Name**: `tools/WyrmpdmSync/Penpot/ChangeBuilder.cs` (`ChangeSet`, `ChangeBuilder`)
  - **Purpose**: Translates pending token and component pushes into atomic Penpot `update-file` operation batches.
  - **Responsibilities**: Generates `set-token-set`, `set-token`, `set-tokens-status`, `mod-color`, and `mod-obj` updates on token-bound shapes, component main instances, untouched copies, and detached styled view layers.
  - **Callers**: `Cli`, `LayoutSync.PushChanges`, `ChangeBuilderTests`, `ComponentSyncTests`, `LayoutSyncTests`.
  - **Callees**: `PenpotFile`, `ShapeTree`, `TokenSync`, `ComponentSync`, `LayoutSync`, `StyleValues`, `ElementValues`, `Hex`.

### 7.2 Sync Engine & Design Manifest (`tools/WyrmpdmSync/Sync/`, `design/`)

- **Name**: `tools/WyrmpdmSync/Sync/SyncManifest.cs` (`SyncManifest`, `PenpotTarget`, `TokenLink`, `ColorLink`, `ShapeLink`)
  - **Purpose**: Serialization model for `design/penpot-sync.json` (`version: 1`) mapping Penpot targets, token baselines, components, and view frames.
  - **Responsibilities**: Loads/validates/saves deterministically sorted manifest JSON and resolves `TokenLink` Penpot set names from `ThemePresets`.
  - **Callers**: `Cli`, `TokenSync`, `ComponentSync`, `LayoutSync`, `LayoutCreate`, `TokenSyncTests`, `Fakes`.
  - **Callees**: `HackPDM.Core.Theming`, `Hex`, `ThemePresetsSource`.

- **Name**: `tools/WyrmpdmSync/Sync/ThreeWay.cs` (`SyncState`, `ThreeWay`)
  - **Purpose**: Pure three-way diff classifier comparing `(penpot, code, synced)` baselines.
  - **Responsibilities**: Classifies values into `InSync`, `ChangedInPenpot`, `ChangedInCode`, `Conflict`, `Unlinked`, `MissingInPenpot`, `MissingInCode`.
  - **Callers**: `TokenSync`, `ComponentSync`, `LayoutSync`, `BasicsTests`.
  - **Callees**: None.

- **Name**: `tools/WyrmpdmSync/Sync/Hex.cs` (`Hex`)
  - **Purpose**: Canonical Penpot `#RRGGBB` / `#RRGGBBAA` hex color codec and parser to packed `0xAARRGGBB` ints.
  - **Responsibilities**: Converts `#RGB`/`#RRGGBB`/`#RRGGBBAA` <-> `uint` ARGB.
  - **Callers**: `ColorLink`, `ThemePresetsSource`, `StyleValues`, `ChangeBuilder`, `LayoutCreate`, `BasicsTests`, `TokenSyncTests`.
  - **Callees**: None.

- **Name**: `tools/WyrmpdmSync/Sync/ThemePresetsSource.cs` (`SourceLiteral`, `ThemePresetsSource`, `Number`)
  - **Purpose**: Regex-anchored in-place source reader and editor for `Src/HackPDM.Core/Theming/ThemePresets.cs`.
  - **Responsibilities**: Parses 30 hex color literals per `PaletteName` and 4 form properties per `FormName` directly from disk source text and applies offset edits.
  - **Callers**: `Cli`, `TokenSync`, `StyleValues`, `ElementValues`, `LayoutCreate`, `TokenSyncTests`, `ChangeBuilderTests`, `Fakes`.
  - **Callees**: `HackPDM.Core.Theming`, `RepoPaths`, `Hex`.

- **Name**: `tools/WyrmpdmSync/Sync/TokenSync.cs` (`TokenReport`, `Prefer`, `TokenSync`)
  - **Purpose**: Links, compares, pulls, and pushes `ThemePresets.cs` palette colors and shape form tokens against Penpot tokens.
  - **Responsibilities**: Matches tokens by ID/case-insensitive name, creates missing links on `init`, computes 3-way diffs, and applies pulled values to `ThemePresetsSource`.
  - **Callers**: `Cli`, `TokenSyncTests`, `ChangeBuilderTests`, `Fakes`.
  - **Callees**: `HackPDM.Core.Theming`, `SyncManifest`, `PenpotFile`, `ThemePresetsSource`, `ThreeWay`.

- **Name**: `tools/WyrmpdmSync/Sync/ComponentLink.cs` (`ComponentLink`, `ComponentMap`)
  - **Purpose**: Manifest model linking Penpot component variants to XAML style keys (`HackControls.xaml` / `App.xaml` or null-file Uno Material references) and default component map.
  - **Responsibilities**: Defines `ComponentMap.Defaults` (13 synced styles across `HackControls.xaml` & `App.xaml` + 6 Uno Material reference entries).
  - **Callers**: `ComponentSync`, `ChangeBuilder`, `LayoutCreate`, `SyncManifest`.
  - **Callees**: `XamlStyles`.

- **Name**: `tools/WyrmpdmSync/Sync/StyleValues.cs` (`StyleValues`)
  - **Purpose**: Translates component style properties (`Background`, `BorderBrush`, `Padding`, `CornerRadius`, pull-only `Width`/`Height`/`RowHeight`/`FontSize`) between XAML and Penpot.
  - **Responsibilities**: Maps `{ThemeResource Hack*Brush}` <-> Material roles, normalizes thicknesses <-> Penpot `p1..p4`, and reads corner radii/row heights/font sizes.
  - **Callers**: `ComponentSync`, `ElementValues`, `ChangeBuilder`, `LayoutSync`, `LayoutCreate`, `ComponentSyncTests`.
  - **Callees**: `HackPDM.Core.Theming`, `ShapeTree`, `ThemePresetsSource`, `Hex`.

- **Name**: `tools/WyrmpdmSync/Sync/ComponentSync.cs` (`ComponentReport`, `ComponentSync`)
  - **Purpose**: Links Penpot components to XAML styles, compares against Light variant, applies pulled setters, and reports Dark/Light variant drift.
  - **Responsibilities**: Populates default component links, resolves variants, detects non-source theme drift (`FindThemeDrift`), and updates XAML setter literals.
  - **Callers**: `Cli`, `ChangeBuilder`, `LayoutCreate`, `ComponentSyncTests`.
  - **Callees**: `ComponentLink`, `ComponentMap`, `StyleValues`, `XamlStyles`, `PenpotFile`, `ThreeWay`.

- **Name**: `tools/WyrmpdmSync/Sync/XamlStyles.cs` (`XamlStyles`)
  - **Purpose**: Source-preserving parser and offset editor for `<Style x:Key="…">` and `<Setter Property="…" Value="…" />` in XAML resource files.
  - **Responsibilities**: Masks XML comments while computing exact `SourceLiteral` offsets and edits setter values in `HackControls.xaml` and `App.xaml`.
  - **Callers**: `Cli`, `ComponentLink`, `ComponentSync`, `ComponentSyncTests`.
  - **Callees**: `ThemePresetsSource` (`SourceLiteral`), `RepoPaths` (`SyncException`).

- **Name**: `tools/WyrmpdmSync/Sync/LayoutLink.cs` (`FrameLink`, `ElementLink`)
  - **Purpose**: Manifest schema linking XAML view files to Penpot Light/Dark frames and `pp:Id` anchored elements to shape IDs/paths.
  - **Responsibilities**: Persists layer paths, Light/Dark shape GUIDs, baseline values, and `children: true` container sync flags.
  - **Callers**: `SyncManifest`, `LayoutSync`, `LayoutCreate`, `Cli`.
  - **Callees**: None.

- **Name**: `tools/WyrmpdmSync/Sync/ElementValues.cs` (`ElementValues`)
  - **Purpose**: Translates view-element properties (`Padding`, `Spacing`, `RowSpacing`, `ColumnSpacing`, `CornerRadius`, `Width`, `Height`, `Background`, `BorderBrush`, `Text`, `Style`) between XAML and Penpot shapes.
  - **Responsibilities**: Maps text per control tag (`TextBlock.Text`, `NavRailItem.Label`, `Button`/`Chip.Content`), skips `{x:Bind}` wiring, marks `Width`/`Height`/`Style` pull-only, and inspects flex gaps.
  - **Callers**: `LayoutSync`, `LayoutCreate`, `ChangeBuilder`, `LayoutSyncTests`.
  - **Callees**: `StyleValues`, `ShapeTree`, `XamlView`, `ThemePresetsSource`.

- **Name**: `tools/WyrmpdmSync/Sync/LayoutSync.cs` (`ElementReport`, `FrameContext`, `LayoutSync`)
  - **Purpose**: Resolves frame links, compares anchored view elements, generates XAML pull edits and Light+Dark Penpot push changes, and detects Dark/detached-frame drift.
  - **Responsibilities**: Links element paths to Light/Dark shape GUIDs, generates `SetAttribute` edits, updates Light+Dark twin shapes, and reports Dark/detached drift.
  - **Callers**: `Cli`, `LayoutCreate`, `ChangeBuilder`, `LayoutSyncTests`.
  - **Callees**: `LayoutLink`, `ElementValues`, `StyleValues`, `ChangeBuilder`, `ShapeTree`, `XamlView`, `PenpotFile`, `ThreeWay`.

- **Name**: `tools/WyrmpdmSync/Sync/LayoutCreate.cs` (`LayoutCreate`, `NewXaml`, `NewLayer`)
  - **Purpose**: Bidirectional element creation inside `children: true` synced containers when layers are added in Penpot or marked XAML elements are added in code.
  - **Responsibilities**: Converts new Penpot components/text/icons/frames/grids into `pp:Id`-anchored XAML (`FromPenpot`) and builds Light+Dark Penpot nodes (`FromCode`).
  - **Callers**: `Cli`, `LayoutSyncTests`.
  - **Callees**: `LayoutSync`, `ShapeFactory`, `ShapeTree`, `ElementValues`, `StyleValues`, `ComponentSync`, `MaterialRoles`, `XamlView`, `Hex`.

- **Name**: `tools/WyrmpdmSync/Sync/XamlView.cs` (`XamlAttribute`, `XamlElement`, `XamlView`)
  - **Purpose**: Offset-accurate XAML view parser and editor tracking `pp:Id` anchors, element trees, attributes, and `urn:wyrmpdm:penpot-sync` namespace declarations.
  - **Responsibilities**: Validates unique `pp:Id` anchors, ignores XML comments, and edits attributes/elements/namespaces in place without reformatting.
  - **Callers**: `Cli`, `LayoutSync`, `LayoutCreate`, `ElementValues`, `LayoutSyncTests`.
  - **Callees**: `ThemePresetsSource` (`SourceLiteral`), `RepoPaths` (`SyncException`).

- **Name**: `design/penpot-sync.json` & `design/README.md`
  - **Purpose**: Committed Penpot 3-way sync state manifest (`penpot-sync.json`, `version: 1`) and design-sync contributor guide (`design/README.md`).
  - **Responsibilities**: `penpot-sync.json` stores 90 color token links, 16 shape token links, 19 component links, and 10 frame links across 8 views; `design/README.md` documents `wyrmpdm-sync` CLI workflow, manifest layout, `pp:Id` conventions, and Penpot setup.
  - **Callers**: `tools/WyrmpdmSync` (`SyncManifest`, `Cli`), UI developers/designers.
  - **Callees**: `ThemePresets.cs`, `HackControls.xaml`, `App.xaml`, 8 `pp:Id`-anchored views in `Src/HackPDM/`.

---

## 8. Automated Test Suites

### 8.1 Unit, Characterization, Compatibility, Client & Integration Tests (`Src/HackPDM.Tests/`)

- **Name**: `Src/HackPDM.Tests/HackPDM.Tests.csproj`
  - **Purpose**: xUnit v2 (`2.9.3`) test assembly (`net10.0`) testing `HackPDM.Core` plus 24 pure-logic client files linked from `Src/HackPDM/` under `LinkedClient/`.
  - **Responsibilities**: Configures `Microsoft.NET.Test.Sdk` (`18.0.1`), `coverlet.collector` (`6.0.4`), `HackPDM.Core` project reference, and 24 linked pure-C# UI policy/logic files; executed via `dotnet test Src/HackPDM.Tests/HackPDM.Tests.csproj` locally and in `windows-release.yml`, `desktop-release.yml`, and `odoo-integration.yml`.
  - **Callers**: `dotnet test`, `Odoo/ci/run_local_smoke.sh`, GitHub Actions CI workflows, `HackPDM.sln`.
  - **Callees**: `Src/HackPDM.Core/HackPDM.Core.csproj`, 24 linked files in `Src/HackPDM/`, `xunit`.

| Name | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- |
| `Src/HackPDM.Tests/Automation/AutomationBridgeHardeningTests.cs` | Verifies `AutomationBridgeServer` lifecycle/security hardening | Tests `DisposeAsync`, discovery cleanup, cancel races, malformed payloads, `timeoutMs` | `dotnet test` | `AutomationBridgeServer`, `AutomationOptions`, `AutomationRegistry` |
| `Src/HackPDM.Tests/Automation/AutomationRegistryHardeningTests.cs` | Verifies `AutomationRegistry` policy enforcement | Tests `AllowDestructive=false`, `Denied` patterns, cancel mapping, `odoo.*` schemas | `dotnet test` | `AutomationRegistry`, `CoreAutomationCommands` |
| `Src/HackPDM.Tests/Automation/CoreAutomationCommandsTests.cs` | Verifies `CoreAutomationCommands` execution & redaction | Tests pre/mid-flight cancel, error codes, `config.get` password omission, `RunOperationAsync` | `dotnet test` | `CoreAutomationCommands`, `AutomationRegistry`, `AutomationBridgeServer` |
| `Src/HackPDM.Tests/Automation/PngEncoderTests.cs` | Verifies `PngEncoder.FromBgra` encoding | Tests PNG header, CRC-32, alpha unpremultiplication, span/array parity | `dotnet test` | `PngEncoder` |
| `Src/HackPDM.Tests/Automation/ViewModelDiscoveryPolicyTests.cs` | Verifies `ViewModelDiscoveryPolicy` pruning | Tests VM property discovery caching and visual-subtree pruning | `dotnet test` | `ViewModelDiscoveryPolicy` (`Src/HackPDM`) |
| `Src/HackPDM.Tests/Characterization/CommitDirectorySegmentsTests.cs` | Verifies commit directory segmentation | Tests `CommitOperations` + `HackFile` segmentation for subfolder/root/outside-vault | `dotnet test` | `CommitOperations`, `HackFile`, `SharedStateCollection` |
| `Src/HackPDM.Tests/Characterization/EntrySearchDomainTests.cs` | Verifies `EntrySearchService` domain building | Tests domain construction, local-only filtering, and typed property filters | `dotnet test` | `EntrySearchService`, `OdooDefaults`, `PwaPaths` |
| `Src/HackPDM.Tests/Characterization/HackFileConstructionTests.cs` | Verifies `HackFile` construction & checksums | Tests factories, lazy SHA-1 calculation, and path equality | `dotnet test` | `HackFile`, `SharedStateCollection` |
| `Src/HackPDM.Tests/Characterization/OdooDomainTests.cs` | Verifies `OdooDomain` prefix syntax | Tests operators, combinators, and serialization | `dotnet test` | `OdooDomain` |
| `Src/HackPDM.Tests/Characterization/OdooRowParsingTests.cs` | Verifies `OdooValues` & DTO row parsing | Tests `FromJson`, `OdooRpc.Convert<T>`, `HpEntry`, `HpVersion`, directory/entry DTOs | `dotnet test` | `OdooValues`, `OdooRpc`, `HpEntry`, `HpVersion`, `HpRecord` |
| `Src/HackPDM.Tests/Characterization/PathConversionTests.cs` | Verifies `PwaPaths` path conversions | Tests bidirectional vault/server/tree conversions & `IsInside` prefix guard | `dotnet test` | `PwaPaths`, `SharedStateCollection` |
| `Src/HackPDM.Tests/Characterization/SharedStateCollection.cs` | Defines sequential `SharedStateCollection` & `PwaScope` | Isolates `HackDefaults`/`OdooDefaults` mutations with `InMemorySettingsProvider` + temp vault | Sequential test classes | `HackDefaults`, `OdooDefaults`, `OdooIntegrationTests` |
| `Src/HackPDM.Tests/Client/M3_1AppSettingsStoreTests.cs` | Tests linked `AppSettingsBackend` & `JsonFileSettingsProvider` | Tests preload idempotency, save serialization, legacy migration, corrupt backup | `dotnet test` | `AppSettingsBackend`, `AppUiConfig`, `JsonFileSettingsProvider` |
| `Src/HackPDM.Tests/Client/M3_1DialogPolicyTests.cs` | Tests linked `DialogPolicy` | Tests confirmation rules, panel toggle state machine, dialog sizing bounds | `dotnet test` | `DialogPolicy` (`Src/HackPDM`) |
| `Src/HackPDM.Tests/Client/M3_1ThemeLogicTests.cs` | Tests linked `ThemeLogic` | Tests scheme overrides, high-contrast boosts, restart detection, deep equality | `dotnet test` | `ThemeLogic`, `MaterialRoles`, `ThemePresets` |
| `Src/HackPDM.Tests/Client/M3_1WindowPresetTests.cs` | Tests linked `WindowPresetPolicy` | Tests saved bounds, display work-area clamping, minimum sizes, DPI math | `dotnet test` | `WindowPresetPolicy` (`Src/HackPDM`) |
| `Src/HackPDM.Tests/Client/M3_2GraphLogicTests.cs` | Tests linked `GraphViewLogic` & `GraphTheme` | Tests theme transitions, focus planning, and status formatting | `dotnet test` | `GraphViewLogic`, `GraphTheme` |
| `Src/HackPDM.Tests/Client/M3_2HackSettingsLogicTests.cs` | Tests linked `HackSettingsLogic` | Tests folder validation, overlap/symlink detection, case sensitivity | `dotnet test` | `HackSettingsLogic` (`Src/HackPDM`) |
| `Src/HackPDM.Tests/Client/M3_2LoginUpdaterTests.cs` | Tests linked `ProfileStatusLogic` & `UpdatePolicyLogic` | Tests message cap/eviction (200) and mandatory/optional update rules | `dotnet test` | `ProfileStatusLogic`, `UpdatePolicyLogic` |
| `Src/HackPDM.Tests/Client/M3_2OdooFileTypeLogicTests.cs` | Tests linked `OdooFileTypeLogic` & `LoginSession` | Tests file type sorting/filtering, cache checks, session epoch invalidation | `dotnet test` | `OdooFileTypeLogic`, `LoginSession`, `OdooDefaults` |
| `Src/HackPDM.Tests/Client/M3_2OdooSettingsLogicTests.cs` | Tests linked `OdooSettingsLogic` | Tests endpoint normalization, credential handling, connection diffing | `dotnet test` | `OdooSettingsLogic` (`Src/HackPDM`) |
| `Src/HackPDM.Tests/Client/M4_2FileManagerPolicyTests.cs` | Tests 8 linked File Manager policy/logic classes | Tests `WorkspaceLayoutPolicy`, `EntryColumnLayoutPolicy`, `SelectionRangePlanner`, `FolderBadgePolicy`, `DirectoryTreePlan`, `WatcherBatchPolicy`, `EntryListPresentationLogic`, `FileManagerActionPolicy` | `dotnet test` | Linked `Src/HackPDM/FileManager/*`, `DirectoryNode`, `PwaPaths`, `UiSettings` |
| `Src/HackPDM.Tests/Client/M4_2SearchAndCommonLogicTests.cs` | Tests linked `SearchQueryLogic`, `TreeBranchGeometry`, `EntrySelectionLogic` | Tests typed query building, tree branch connectors, table click/range selection | `dotnet test` | `SearchQueryLogic`, `TreeBranchGeometry`, `EntrySelectionLogic` |
| `Src/HackPDM.Tests/Client/M4_2StatusLogicTests.cs` | Tests linked `LogDrainBuffer`, `TransferProgressModel`, `ObservableRingBuffer` | Tests log drain coalescing, ETA/throughput math, out-of-order token isolation | `dotnet test` | `LogDrainBuffer`, `TransferProgressModel`, `ObservableRingBuffer` |
| `Src/HackPDM.Tests/Compatibility/CredentialStoreTests.cs` | Tests cross-platform credential stores | Tests `CrossPlatformCredentialManager` routing, legacy migration, `0600` file store, `libsecret` fallback | `dotnet test` | `CrossPlatformCredentialManager`, OS credential stores |
| `Src/HackPDM.Tests/Compatibility/PlatformCompatibilityTests.cs` | Tests cross-platform OS compatibility | Tests fallback encryption, `PwaPaths` separators, `AppDataPaths`, `SolidWorksUtil`/`SwFileReader` | `dotnet test` | `CrossPlatformCredentialManager`, `PwaPaths`, `AppDataPaths`, `SolidWorksUtil` |
| `Src/HackPDM.Tests/Core/AdaptiveTransferTests.cs` | Tests `AdaptiveTransferController` & queues | Tests `TransferRateTracker`, batch/chunk scaling, `InterleavedDownloadQueue` | `dotnet test` | `AdaptiveTransferController` |
| `Src/HackPDM.Tests/Core/AsyncHelperTests.cs` | Tests `AsyncHelper` async utilities | Tests `AsyncHelper.WaitUntil` completion, timeout, cancellation | `dotnet test` | `IOperationReporter` (`AsyncHelper`) |
| `Src/HackPDM.Tests/Core/AutomationTests.cs` | Tests Core `Automation*` subsystems end-to-end | Tests registry, JSON serializer, args, dialog scope, and real pipe `AutomationBridgeServer` | `dotnet test` | `Automation*` |
| `Src/HackPDM.Tests/Core/EntryListServiceTests.cs` | Tests `EntryListService` | Tests local-only listing and cancellation | `dotnet test` | `EntryListService` |
| `Src/HackPDM.Tests/Core/EntryStatusAndTreeTests.cs` | Tests `EntryStatusResolver` & `DirectoryTreeMerger` | Tests status precedence rules and directory tree sorting/filtering | `dotnet test` | `EntryStatusResolver`, `DirectoryNode` |
| `Src/HackPDM.Tests/Core/FileManagerStateTests.cs` | Tests `FileManagerState` | Tests context preservation, stale invalidation, locate requests, `GraphViewSnapshot` | `dotnet test` | `FileManagerState` |
| `Src/HackPDM.Tests/Core/FileStatusPolicyTests.cs` | Tests `FileStatusPolicy` | Tests local vs remote open rules | `dotnet test` | `EntryStatusResolver` (`FileStatusPolicy`) |
| `Src/HackPDM.Tests/Core/GraphFilterTests.cs` | Tests `GraphFilter` | Tests depth/breadth limits, `paths_to` reachability, bidirectional cycles | `dotnet test` | `GraphFilter`, `DependencyGraph` |
| `Src/HackPDM.Tests/Core/GraphLayoutTests.cs` | Tests `GraphLayout` Sugiyama pipeline | Tests orientation, cycle breaking, overlap prevention, back-edge routing, determinism | `dotnet test` | `GraphLayout`, `DependencyGraph` |
| `Src/HackPDM.Tests/Core/GraphThemeTests.cs` | Tests `GraphTheme` | Tests contrast selection, fallbacks, live overrides | `dotnet test` | `GraphTheme`, `MaterialRoles`, `ThemePresets` |
| `Src/HackPDM.Tests/Core/HackLoggerTests.cs` | Tests `HackLogger`, `LogRedactor`, `LocalFileWriter` | Tests secret redaction, log rotation/pruning, crash dumps, atomic writes | `dotnet test` | `HackLogger`, `LocalFileWriter` |
| `Src/HackPDM.Tests/Core/JsonFileSettingsProviderTests.cs` | Tests `JsonFileSettingsProvider` | Tests persistence, external change merging, backup recovery, overwrite protection, mutex | `dotnet test` | `AppSettings` (`JsonFileSettingsProvider`) |
| `Src/HackPDM.Tests/Core/LinkRasterTests.cs` | Tests `LinkRaster` & `LinkPath` | Tests BGRA software rasterization, tile clipping, grid drawing, cancellation | `dotnet test` | `LinkRaster`, `LinkPath` |
| `Src/HackPDM.Tests/Core/LocalFileWatcherTests.cs` | Tests `LocalFileWatcher` & `LocalChangeBatcher` | Tests OS event debouncing, lock-file filtering, suspend/resume, burst recovery | `dotnet test` | `LocalFileWatcher` |
| `Src/HackPDM.Tests/Core/ObservableRingBufferTests.cs` | Tests `ObservableRingBuffer<T>` | Tests WinUI `IList` semantics, wrapping, resizing, ordering | `dotnet test` | `ObservableRingBuffer<T>` |
| `Src/HackPDM.Tests/Core/PathAndTreeCaseTests.cs` | Tests case-variant paths & trees | Tests `PwaPaths`, `LocalFileWriter`, `DirectoryTreeService`, `EntryListService` case rules | `dotnet test` | `PwaPaths`, `LocalFileWriter`, `DirectoryTreeService`, `EntryListService` |
| `Src/HackPDM.Tests/Core/PreviewImageValidatorTests.cs` | Tests `PreviewImageValidator` | Tests magic-byte headers & 4 MiB limits | `dotnet test` | `EntryStatusResolver` (`PreviewImageValidator`) |
| `Src/HackPDM.Tests/Core/ProfileStatusSessionTests.cs` | Tests `LoginSession` | Tests log capping, events, logout/re-login account switch detection | `dotnet test` | `LoginSession` |
| `Src/HackPDM.Tests/Core/SwFileReaderTests.cs` | Tests `SwFileReader`, `SwStreamStore`, `ConfigHeaderReader`, `OlePropertySet`, `CommitStaging` | Tests OLE2/ZIP fixtures, corrupt streams, previews, `SWDocMgr` fallback | `dotnet test` | `SolidWorks/*`, `CommitStaging`, `support_files/` |
| `Src/HackPDM.Tests/Core/SwReferenceResolverTests.cs` | Tests `SwReferenceResolver` & `DependencyScanner` | Tests foreign path mapping, vault escape blocking, concurrent assembly resolution | `dotnet test` | `SwReferenceResolver`, `DependencyScanner` |
| `Src/HackPDM.Tests/Core/ThemePresetsTests.cs` | Tests `ThemePresets` & `MaterialRoles` | Tests palette/form integrity, WCAG contrast, blending, enum clamping | `dotnet test` | `ThemePresets`, `MaterialRoles`, `ThemeSettings` |
| `Src/HackPDM.Tests/Core/UiSettingsTests.cs` | Tests `AppUiConfig` & `WorkspaceLayoutSettings` | Tests JSON round-tripping and sanitization | `dotnet test` | `UiSettings`, `GraphTheme`, `ThemePresets` |
| `Src/HackPDM.Tests/Core/WorkingFolderTests.cs` | Tests vault path containment | Tests symlink-escape blocking across `PwaPaths`, `LocalFileWriter`, `VersionFileService`, `EntryFileService`, `DependencyScanner` | `dotnet test` | `PwaPaths`, `LocalFileWriter`, `VersionFileService`, `EntryFileService`, `DependencyScanner` |
| `Src/HackPDM.Tests/Domain/Vector4Tests.cs` | Tests `Vector4<T>` | Tests constructor, indexer, tuple conversion, bounds checking | `dotnet test` | `UiSettings` (`Vector4<T>`) |
| `Src/HackPDM.Tests/Integration/OdooIntegrationTests.cs` | Live Odoo fixture & core smoke tests (`[OdooFact]`/`[BigFileFact]`) | Defines `OdooTestServer`, `InMemorySettingsProvider`, `OdooCollection`; tests auth, errors, settings, category CRUD | `dotnet test` (when `ODOO_URL` set) | `OdooRpc`, `OdooDefaults`, `HpCategory` |
| `Src/HackPDM.Tests/Integration/LiveVaultTests.cs` | Abstract live-vault test fixture | Manages temp vault setup/teardown and `PdmWorkflowService` instance | Live `Integration/*` tests | `PdmWorkflowService`, `HackDefaults`, `OdooDefaults` |
| `Src/HackPDM.Tests/Integration/AddonSeedDataTests.cs` | Live `hp.settings` & addon isolation checks | Cross-checks `hp.settings` and verifies `hp.test` is absent | `dotnet test` (`ODOO_URL`) | `OdooRpc`, `hp.settings`, `ClientUpdate` |
| `Src/HackPDM.Tests/Integration/AttackTests.cs` | Live 2-user security/permission tests | Exercises Alice/Bob permission & guard scenarios via Core RPC/workflow | `dotnet test` (`ODOO_URL`) | `PdmWorkflowService`, `CommitOperations`, `OdooRpc` |
| `Src/HackPDM.Tests/Integration/ConcurrencyLoadTests.cs` | Live multi-user concurrency & race tests | Tests concurrent reads, checkout serialization, unique constraints | `dotnet test` (`ODOO_URL`) | `OdooRpc`, `HpEntry`, `HpVersion` |
| `Src/HackPDM.Tests/Integration/DirectoryCreationTests.cs` | Live nested directory creation tests | Tests `HpDirectory.CreateNew` nested server folders | `dotnet test` (`ODOO_URL`) | `HpDirectory` |
| `Src/HackPDM.Tests/Integration/DirectoryNavigationTests.cs` | Live directory/entry/version load tests | Tests `HpDirectory` & `HpVersion` tree/entry loading & decoding | `dotnet test` (`ODOO_URL`) | `HpDirectory`, `HpVersion` |
| `Src/HackPDM.Tests/Integration/FolderActionsTests.cs` | Live recursive folder workflow tests | Tests folder commit, get latest, checkout, undo, delete, restore | `dotnet test` (`ODOO_URL`) | `PdmWorkflowService`, `EntryListService` |
| `Src/HackPDM.Tests/Integration/GetLatestDownloadTests.cs` | Live download batching & timeout tests | Tests `DownloadOperations` batching, timeout scaling, error reporting | `dotnet test` (`ODOO_URL`) | `DownloadOperations`, `PdmWorkflowService` |
| `Src/HackPDM.Tests/Integration/PdmWorkflowTests.cs` | Live full `PdmWorkflowService` lifecycle tests | Tests commit, chunked large upload/download, SW dependencies, checkout, delete/restore/purge | `dotnet test` (`ODOO_URL`) | `PdmWorkflowService`, `RecordingReporter` |
| `Src/HackPDM.Tests/Integration/SolidWorksLifecycleTests.cs` | Live SolidWorks assembly/part lifecycle test | Tests `PdmWorkflowService` + `SwFileReader` + `EntryListService` end-to-end | `dotnet test` (`ODOO_URL`) | `PdmWorkflowService`, `SwFileReader`, `EntryListService` |
| `Src/HackPDM.Tests/Integration/VersionPreviewTests.cs` | Live SolidWorks preview round-trip test | Verifies `SwFileReader` preview extraction stored & read via `HpVersion.preview_image` | `dotnet test` (`ODOO_URL`) | `SwFileReader`, `HpVersion`, `EntryDetailsService` |
| `Src/HackPDM.Tests/Mocks/MockStatusLogger.cs` | Thread-safe operation log spy | Records `(StatusMessage, string)` callbacks from PDM operations | `HackPDM.Tests` | `PdmEnums` |
| `Src/HackPDM.Tests/Operations/MockOdooServer.cs` | Offline loopback HTTP mock Odoo JSON-RPC server | Simulates Odoo responses, HTTP/1.0 connection closes, truncated bodies | `Operations/*` tests | `System.Net.Sockets`, `System.Text.Json` |
| `Src/HackPDM.Tests/Operations/AddonSeedDataFileTests.cs` | Offline XML validation for `hp_settings_data.xml` | Ensures seed file declares only `hp.settings` records | `dotnet test` | `Odoo/addons/hackpdm/data/hp_settings_data.xml` |
| `Src/HackPDM.Tests/Operations/ClientUpdateTests.cs` | Offline `ClientUpdate` tests | Tests version range checks, SHA-256 verification, failed-download cleanup | `dotnet test` | `ClientUpdate` |
| `Src/HackPDM.Tests/Operations/DependencyGraphLoaderTests.cs` | Offline `DependencyGraphLoader` tests | Tests `hp.entry.dependency_graph` response parsing via `MockOdooServer` | `dotnet test` | `DependencyGraphLoader`, `MockOdooServer` |
| `Src/HackPDM.Tests/Operations/M4_1CoreHardeningTests.cs` | Offline Core hardening tests | Tests `OdooDefaults`, `CommitOperations`, `CheckoutOperations`, `DownloadOperations`, `Entry*Service`, `CoreAutomationCommands` | `dotnet test` | Core Services/PDM, `MockOdooServer` |
| `Src/HackPDM.Tests/Operations/OdooEndpointTests.cs` | Offline `OdooEndpoint` validation tests | Tests HTTPS defaults, port/scheme/userinfo/query rejection | `dotnet test` | `OdooEndpoint` |
| `Src/HackPDM.Tests/Operations/PauseAndDownloadResumeTests.cs` | Offline pause/resume/checkpoint tests | Tests `OperationPauseController`, `DownloadResumeStore`, `DownloadOperations`, `ContentTransfer` | `dotnet test` | `OperationPauseController`, `DownloadResumeStore`, `MockOdooServer` |
| `Src/HackPDM.Tests/Operations/PdmDeleteOperationsValidationTests.cs` | Offline `DeleteOperations` validation tests | Tests positive ID validation, batch partial-failure fallback, cancellation | `dotnet test` | `DeleteOperations`, `MockOdooServer` |
| `Src/HackPDM.Tests/Operations/RpcAndWorkflowProductionTests.cs` | Comprehensive offline production contract suite (42 `[Fact]`) | Tests `OdooRpc`, `OdooTransport`, `HpPDMCommit` recovery, staging, transfer, workflows, watcher, `ClientUpdate` | `dotnet test` | `MockOdooServer`, Core `Odoo`/`Pdm`/`Services` |
| `Src/HackPDM.Tests/Operations/RpcConnectionReuseTests.cs` | Offline HTTP/1.0 delayed-FIN socket close test | Verifies `JsonRpcRequest.SendJsonAsync` handles Werkzeug connection closes cleanly | `dotnet test` | `JsonRpc`, `OdooTransport`, `MockOdooServer` |

### 8.2 Live Desktop Smoke Runner (`Src/HackPDM.SmokeTests/`)

- **Name**: `Src/HackPDM.SmokeTests/SmokeTestRunner.cs` (`SmokeTestRunner`)
  - **Purpose**: Drives the real WinUI/Uno desktop client end-to-end against a live Odoo server when `HACKPDM_SMOKE_TEST=1` (compiled into `HackPDM` when `-p:EnableSmokeTests=true`).
  - **Responsibilities**: Configures server/vault from `HACKPDM_*` env vars, logs in, navigates pages, loads tree/entries, verifies `LocalFileWatcher` updates, executes PDM write flows, renders/zooms `DependencyGraphView`, captures screenshots / optional accessibility (`HACKPDM_SMOKE_A11Y`) or responsiveness (`HACKPDM_SMOKE_PERF`) runs, detects UI thread stalls, and exits `0`/`1`/`2` writing `smoke-report.json`.
  - **Callers**: `Src/HackPDM/HackPDM.csproj` (`EnableSmokeTests=true`), `HackApp`, `ThemeService`, `odoo-integration.yml`, `run_local_smoke.sh`.
  - **Callees**: `HackPDM.*` UI pages/ViewModels/controllers and `HackPDM.Core.*` services/models.

### 8.3 Design Sync Tests (`tools/WyrmpdmSync.Tests/`)

- **Trigger / Runner**: `dotnet test tools/WyrmpdmSync.Tests` (completely offline, no `PENPOT_TOKEN` required).

| Name | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- |
| `tools/WyrmpdmSync.Tests/WyrmpdmSync.Tests.csproj` | xUnit v2 (`2.9.3`) test project for `WyrmpdmSync` | Configures xUnit and references `WyrmpdmSync.csproj` | `dotnet test`, `HackPDM.sln` | `tools/WyrmpdmSync/WyrmpdmSync.csproj` |
| `tools/WyrmpdmSync.Tests/Fakes.cs` | Deterministic test fixture helpers | Loads live `ThemePresets.cs` in memory and constructs fake `PenpotFile` & `SyncManifest` objects | `WyrmpdmSync.Tests` | `ThemePresetsSource`, `PenpotFile`, `SyncManifest` |
| `tools/WyrmpdmSync.Tests/BasicsTests.cs` | Tests core `WyrmpdmSync` primitives & client | Tests `Hex`, `ThreeWay`, `PenpotClient` auth/error token redaction, `RepoPaths.Find` | `dotnet test` | `Hex`, `ThreeWay`, `PenpotClient`, `RepoPaths` |
| `tools/WyrmpdmSync.Tests/TransitTests.cs` | Tests Transit codecs & `objects-map` decoding | Tests `Transit.Decode`, `TransitWriter.Encode`, key-cache stability, `PenpotFile` `objects-map` | `dotnet test` | `Transit`, `TransitWriter`, `PenpotFile` |
| `tools/WyrmpdmSync.Tests/TokenSyncTests.cs` | Tests palette/shape token 3-way sync | Tests `ThemePresetsSource`, `TokenSync` case-insensitive linking, diffs, and `SyncManifest` round-trips | `dotnet test` | `ThemePresetsSource`, `TokenSync`, `SyncManifest` |
| `tools/WyrmpdmSync.Tests/ChangeBuilderTests.cs` | Tests Penpot token batch generation | Tests `ChangeBuilder.ForTokens` token-set creation, library colors, bound shape repainting | `dotnet test` | `ChangeBuilder`, `PenpotFile`, `TokenSync` |
| `tools/WyrmpdmSync.Tests/ComponentSyncTests.cs` | Tests XAML style <-> Penpot component sync | Tests `XamlStyles`, `StyleValues`, `ComponentSync`, `ChangeBuilder.ForComponents` | `dotnet test` | `XamlStyles`, `StyleValues`, `ComponentSync`, `ChangeBuilder` |
| `tools/WyrmpdmSync.Tests/LayoutSyncTests.cs` | Tests view <-> frame sync & creation | Tests `XamlView`, `ShapeTree`, `ElementValues`, `LayoutSync`, `LayoutCreate`, `ShapeFactory`, `TransitWriter` | `dotnet test` | `XamlView`, `ShapeTree`, `ElementValues`, `LayoutSync`, `LayoutCreate`, `ShapeFactory` |

### 8.4 Odoo Server Unit & Security Tests (`Odoo/addons/hackpdm/tests/`)

- **Trigger / Runner**: `odoo --test-enable --test-tags /hackpdm` (run in `Odoo/ci/run_local_smoke.sh` and `.github/workflows/odoo-integration.yml`).

| Name | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- |
| `Odoo/addons/hackpdm/tests/__init__.py` | Addon test package initializer | Imports all 5 Odoo test modules | Odoo `--test-enable` runner | `test_safeguards`, `test_functions`, `test_attacks`, `test_transfer`, `test_dependency_graph` |
| `Odoo/addons/hackpdm/tests/common.py` | Shared `TransactionCase` helpers (`HackpdmCase`, `b64`) | Simulates RPC boundaries (`_next_rpc`, `_create_user`, `_checkout`, `_commit`, `_stage`) | All 5 Odoo test modules | `odoo.tests.TransactionCase`, `hp.version`, `hp.pdm.commit`, `hp.record.staged` |
| `Odoo/addons/hackpdm/tests/test_safeguards.py` | Tests server-side domain/path/lock safeguards (`TestSafeguards`) | Verifies path safety, CI unique indexes, `_like_literal`, `hp.version` immutability, `smart_read`/`fast_read`/`related_browse`, deleted-dir guards, `cleanup_filestore` | Odoo `/hackpdm` runner | `hp_guard`, `hp.directory`, `hp.entry`, `hp.version`, `hp.pdm.commit` |
| `Odoo/addons/hackpdm/tests/test_functions.py` | Tests all client-facing server RPCs (`TestServerFunctions`) | Verifies commits, checkouts, `16.0.1.1.0` migration, directory/entry/dependency RPCs, `reviewer_decision`, `preview_image`, `permanent_delete`, `40001` retry | Odoo `/hackpdm` runner | `hp.directory`, `hp.entry`, `hp.version`, `hp.pdm.commit`, `hp.release.review` |
| `Odoo/addons/hackpdm/tests/test_attacks.py` | White-box RPC privilege-escalation & oracle suite (`TestAttacks`) | Verifies commit/upload hijacking blocks, domain/read_group/web_read_group secret-oracle blocks, `res.users` blocks, admin-only guards, `_auto_init` | Odoo `/hackpdm` runner | `hp_guard`, `res.users`, all `hp.*` models |
| `Odoo/addons/hackpdm/tests/test_transfer.py` | Tests chunked upload/download & spool GC (`TestTransfer`) | Verifies >8 MiB chunked transfers, non-indexed attachments, SHA-1 dedup, idempotent chunk retries, savepoint spool preservation, `_gc_uploads` `SKIP LOCKED` | Odoo `/hackpdm` runner | `hp.upload`, `hp.version`, `hp.pdm.commit`, `ir.attachment` |
| `Odoo/addons/hackpdm/tests/test_dependency_graph.py` | Tests `hp.entry.dependency_graph` traversal (`TestDependencyGraph`) | Verifies `children`/`parents`/`both` traversal, cycle handling, `max_depth`, `max_nodes` fairness, bad-arg rejection | Odoo `/hackpdm` runner | `hp.entry`, `hp.version` |

### 8.5 End-to-End Docker, Security & Client Suites (`tests/e2e/`)

- **Trigger / Runner**: `python3 tests/e2e/run_e2e.py [--suite all|security|client|self-check] [--tier 1,2,3,4]` (ephemeral `e2e_*` Docker PostgreSQL 15 + Odoo 16.0 stack + real `net10.0-desktop` client via Automation Bridge).

| Name | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- |
| `tests/e2e/__init__.py` | E2E package root marker | Marks `tests.e2e` Python package | `python3 -m tests.e2e` / `run_e2e.py` | None |
| `tests/e2e/README.md` | E2E harness & suite documentation | Documents CLI flags, `HACKPDM_E2E_*` env vars, isolation guards, and security/client suites | Engineers, CI maintainers | `run_e2e.py`, `harness/*`, `security/*`, `client/*` |
| `tests/e2e/run_e2e.py` | Unified E2E CLI runner | Orchestrates ephemeral Docker stack, vault seeding, desktop build, self-checks, tier/substring filtering, and JSON report output | Operators, CI | `tests/e2e/harness/*`, `security/*`, `client/*` |
| `tests/e2e/harness/__init__.py` | Harness public re-exports | Exports config, Docker stack, RPC client, bridge driver, reporting, and seeder APIs | `tests/e2e/` modules | `tests/e2e/harness/*.py` |
| `tests/e2e/harness/config.py` | `E2EConfig` & container/port isolation guard | Loads `HACKPDM_E2E_*` env/CLI config; blocks non-`e2e_` prefixes, dev containers, and ports `8069`/`5432` | `run_e2e.py`, `docker_stack.py`, `client_driver.py`, `_helpers.py` | `os.environ`, `HackPDM.csproj` |
| `tests/e2e/harness/docker_stack.py` | `EphemeralOdooStack` Docker lifecycle manager | Starts isolated `e2e_*` Postgres 15 + Odoo 16.0 mounting only `Odoo/addons/hackpdm:ro`, polls `/web/health`, captures logs, tears down cleanly | `run_e2e.py`, `client/_helpers.py` | `docker`, `Odoo/ci/Dockerfile`, `Odoo/addons/hackpdm/` |
| `tests/e2e/harness/odoo_rpc.py` | Opaque-box HTTP `/jsonrpc` 2.0 client | Implements `OdooJsonRpcClient`, `AuthenticatedSession`, and `OdooRpcFault` parsing | `run_e2e.py`, `seed_e2e.py`, `security/*`, `client/*` | Odoo `/jsonrpc` |
| `tests/e2e/harness/client_driver.py` | `DesktopClientProcess` & `AutomationBridgeClient` | Builds & launches isolated `HackPDM` under Xvfb/X11, connects to `0600` `bridge-*.json` UDS NDJSON-RPC, probes UI stall latency, shuts down cleanly | `run_e2e.py`, `tests/e2e/client/*` | `dotnet`, `xvfb-run`, `wmctrl`, `xprop`, `HackPDM` (`AutomationBridgeServer`) |
| `tests/e2e/harness/reporting.py` | Tier/feature test registry & reporter | Provides `@tier`/`@feature` decorators, `TestRegistry`, `E2ERunner`, and `E2ESuiteReport` JSON output | `run_e2e.py`, all E2E test classes | Python `unittest` |
| `tests/e2e/harness/seed_e2e.py` | Deterministic JSON-RPC vault seeder (`seed_vault`) | Seeds 4 RBAC roles (`e2e_viewer`, `e2e_engineer`, `e2e_engineer2`, `e2e_pdm_admin`, `e2e_sys_admin`), CAD DAG, releases, filters, `hp.settings` | `run_e2e.py`, `security/_helpers.py`, `client/_helpers.py` | `OdooJsonRpcClient` (`/jsonrpc`) |
| `tests/e2e/security/__init__.py` | Security suite package initializer | Marks `tests.e2e.security` package | `TestRegistry` discovery | None |
| `tests/e2e/security/_helpers.py` | Shared security contexts, fault assertions & fixtures | Caches role sessions, provides `assert_rpc_fault`, `upload_bytes`, `stage_and_commit`, image fixtures, settings restore | `tests/e2e/security/test_*.py` | `tests/e2e/harness/*` |
| `tests/e2e/security/test_rbac_acls.py` | Live RBAC hierarchy & 17-model ACL suite (`TestRbacAndAcls`) | Tests viewer/engineer/`pdm_admin`/`sys_admin` permissions, auth failures, `_method` & `hp.test` blocks | `run_e2e.py --suite security` | `OdooJsonRpcClient`, `hackpdm` ACLs/groups |
| `tests/e2e/security/test_record_rules_and_guards.py` | Live record-rule & guard suite (`TestRecordRulesAndGuards`) | Tests user isolation on commits/staged/uploads, version immutability, preview/settings/type/property guards, `res.users` blocks | `run_e2e.py --suite security` | `OdooJsonRpcClient`, `hackpdm_rules.xml`, `hp_guard.py`, `res_users.py` |
| `tests/e2e/security/test_rpc_injection_and_input.py` | Live injection, traversal & malformed RPC suite (`TestRpcInjectionAndInput`) | Tests path traversal, CI uniqueness, LIKE escaping, SQLi domains, malformed JSON-RPC, `smart_read`/`fast_read`/`related_browse` | `run_e2e.py --suite security` | `OdooJsonRpcClient`, `hp_guard.py`, `hp_common_model.py`, `hp_*.py` |
| `tests/e2e/security/test_server_rpcs_and_invariants.py` | Live RPC invariant & Tier 4 security suite (`TestServerRpcsAndInvariants`) | Tests recursive dependencies, `read_contents`, `dependency_graph`, `reviewer_decision`, chunked uploads/commits, `FOR UPDATE`, `SKIP LOCKED` GC | `run_e2e.py --suite security` | `OdooJsonRpcClient`, all `hackpdm` RPCs |
| `tests/e2e/client/__init__.py` | Client E2E suite package initializer | Marks `tests.e2e.client` package | `TestRegistry` discovery | None |
| `tests/e2e/client/_helpers.py` | Client E2E fixtures, bridge login & CAD fixture builders | Provides `E2EContext`, `SharedClientTestCase`, `spawn_client`, `login_bridge`, KitBot/large-file helpers, X11 helpers | `tests/e2e/client/test_*.py` | `tests/e2e/harness/*`, `support_files/` |
| `tests/e2e/client/test_automation_bridge.py` | F4 Automation Bridge protocol & policy E2E tests | Tests `0600` discovery, handshake, 17 `odoo.models`, events, cancellation, `READONLY`/`NO_DESTRUCTIVE`/`DENY`, shutdown | `run_e2e.py --suite client` | `DesktopClientProcess`, `AutomationBridgeClient`, `AutomationBridgeServer` |
| `tests/e2e/client/test_startup_settings_shell.py` | F5 Startup/Settings & F6 Shell/Dialogs E2E tests | Tests <250ms startup, `settings.*`, corrupt JSON/legacy migration, `nav.*`, `panels.*`, `dialogs.*`, `PipWindow` | `run_e2e.py --suite client` | `DesktopClientProcess`, `AutomationBridgeClient`, Shell/Settings views |
| `tests/e2e/client/test_auth_updater_themes.py` | F7 Auth, Updater & Themes E2E tests | Tests profiles, connection diagnostics, `client_version` block, `credentials.dat` `0600` relogin, theme persistence | `run_e2e.py --suite client` | `DesktopClientProcess`, `AutomationBridgeClient`, `HackUpdater`, `ThemeEditorViewModel` |
| `tests/e2e/client/test_graph_and_filemanager_async.py` | F8 Graph & F9 Async File Manager E2E tests | Tests `graph.load`, theme switch preservation, 150-entry sorting/grouping/filtering/screenshots with <=250ms UI latency | `run_e2e.py --suite client` | `DesktopClientProcess`, `AutomationBridgeClient`, `DependencyGraphViewModel`, `HackFileManagerViewModel` |
| `tests/e2e/client/test_pdm_workflows.py` | F10 End-to-End Desktop PDM Workflows tests | Tests get latest, checkout/undo, KitBot SolidWorks commit, delete/restore/purge, >8 MiB chunked transfer, redaction | `run_e2e.py --suite client` | `DesktopClientProcess`, `AutomationBridgeClient`, `PdmWorkflowService`, `SwFileReader`, `ContentTransfer` |
| `tests/e2e/client/test_pairwise_tier3.py` | Tier 3 cross-feature pairwise E2E tests | Tests RBAC x workflows, `$/cancelRequest` x bulk get-latest, account/theme x graph, X11 resize x panels, release x purge | `run_e2e.py --suite client --tier 3` | `DesktopClientProcess`, `AutomationBridgeClient`, `OdooJsonRpcClient` |
| `tests/e2e/client/test_scenarios_tier4.py` | Tier 4 multi-actor end-to-end scenarios (1–6) | Tests multi-user CAD assembly lifecycle, checkout conflict, >8 MiB chunked stall probing, graph+search+back, release+purge, lockdown | `run_e2e.py --suite client --tier 4` | `DesktopClientProcess`, `AutomationBridgeClient`, `OdooJsonRpcClient` |

---

## 9. Cross-Layer Dependency Matrix

### 9.1 Desktop Client (`Src/HackPDM`) ↔ Core Library (`Src/HackPDM.Core`) & OS APIs

| Desktop Client Surface (`Src/HackPDM`) | Core / Platform Target | Direction & Contract |
| :--- | :--- | :--- |
| `AppComposition`, `HackFileManagerViewModel`, `FileManagerPdmCommandHandler`, `SearchOdooViewModel`, `StatusSettingsViewModel` | `IPdmWorkflowService` / `PdmWorkflowService` | UI -> Core: `GetLatestAsync`, `CheckoutAsync`, `CheckoutLatestAsync`, `PlanCheckoutAsync`, `UnCheckoutAsync`, `CommitAsync`, `CollectCommitFilesAsync`, `LogicalDeleteAsync`, `RestoreDeletedInDirectoryAsync`, `PermanentDeleteAsync`, `ResumeDownloadAsync`, `PrepareForShutdown` |
| `AppComposition`, `HackFileManagerViewModel`, `FileManagerPdmCommandHandler`, `SearchOdooViewModel` | `IEntryFileService` / `EntryFileService` | UI -> Core: Vault path resolution, single-version download/copy, open local/temp files, delete local files |
| `AppComposition`, `EntryDetailTabController`, `EntryPreviewController`, `DependencyGraphViewModel` | `IEntryDetailsService` / `EntryDetailsService` | UI -> Core: Load `HistoryRow`/`ParentRow`/`ChildrenRow`/`PropertiesRow`/`VersionRow` tabs, previews, `UploadPreviewImageAsync` |
| `AppComposition`, `HackFileManagerViewModel`, `DirectoryTreeViewController`, `DependencyGraphViewModel` | `IDirectoryTreeService` / `DirectoryTreeService` | UI -> Core: Load merged server + local vault `DirectoryNode` tree |
| `AppComposition`, `HackFileManagerViewModel`, `FileWatcherCoordinator` | `IEntryListService` / `EntryListService` | UI -> Core: Load folder `EntryListResult` rows/statuses and refresh individual local changes |
| `AppComposition`, `SearchOdooViewModel` | `IEntrySearchService` / `EntrySearchService` | UI -> Core: Execute `EntrySearchQuery` searches and load `HpProperty` filter definitions |
| `AppComposition`, `HackFileManagerViewModel`, `FileWatcherCoordinator` | `ILocalFileWatcher` / `LocalFileWatcher`, `LocalChangeBatcher` | Bidirectional: Watch `PwaPaths.Vault` and consume coalesced `LocalFileChange` batches |
| `AppComposition`, `ProfileManagerViewModel`, `NotLoggedInView`, `AboutUpdatesViewModel`, `HomeView` | `LoginSession`, `ProfileStore`, `OdooDefaults`, `HackDefaults`, `OdooEndpoint`, `OdooConnection` | Bidirectional: Login/logout lifecycle, DNS/TCP/endpoint checks, JSON profile load/save, keyring persistence, `VersionMismatchMessage` gating |
| `OdooFileTypeManagerViewModel`, `Common/Assets.cs` | `OdooLookupCache`, `HpDirectory`, `HpType`, `HpEntryNameFilter`, `HpProperty`, `HpEntry`, `HpVersion` | UI -> Core: Refresh/read cached lookup tables, query folder entries in Graph, resolve custom type icons |
| `DependencyGraphViewModel`, `NodeGraphView`, `ThemeService` | `DependencyGraphLoader`, `GraphFilter`, `GraphLayout`, `LinkRaster`, `LinkPath`, `GraphTheme` | UI -> Core: Fetch graph, filter depth/breadth/paths, Sugiyama layout, CPU BGRA rasterization & graph palettes |
| `HackUpdater`, `AboutUpdatesViewModel`, `NotLoggedInView` | `ClientUpdate`, `UpdateInfo`, `VersionCheckResult` | UI -> Core: Check `client_version` / GitHub latest release, download & SHA-256 verify installers (`DownloadInstallerAsync`) |
| `AppSettingsBackend`, `AppSettingsStore`, `ThemeService`, `AccessibilityService`, `StatusDialogViewModel` | `AppDataPaths`, `JsonFileSettingsProvider`, `AppUiConfig`, `PwaPaths`, `ThemePresets`, `MaterialRoles` | UI -> Core: Atomic `settings.json` / `ui-config.json` storage, vault/temp path rules, Material palette/form definitions |
| `HackApp`, `Program`, `StatusDialogViewModel`, `StatusWindowReporter` | `HackLogger`, `LogRedactor`, `IOperationReporter`, `OperationPauseController`, `ObservableRingBuffer<T>` | Bidirectional: Buffered redacted logs, crash dumps, operation progress/pause/cancel streaming |
| `AutomationHost`, `UiAutomationCommands*`, `UiInspector*`, `ViewModelAutomation`, `MessageBox`, `DialogService` | `AutomationOptions`, `AutomationRegistry`, `AutomationBridgeServer`, `CoreAutomationCommands`, `AutomationPluginLoader`, `AutomationDialogScope`, `PngEncoder` | Bidirectional: Expose 87 Core + UI commands, live events, screenshots, and `AsyncLocal` dialog auto-answering |
| `FilePickerService`, `WindowHelper`, `MessageBox`, `AccessibilityService`, `X11WindowInterop` | WinRT Pickers / `AppWindow` / `user32.dll` / Linux `libX11.so.6` | UI -> OS: Native file pickers, Win32 fallback dialogs/DPI/icons, Linux X11 render-child sync and screen geometry |

### 9.2 Core Library & Tooling ↔ Odoo 16.0 Backend (`Odoo/addons/hackpdm`)

| Core / Tooling Caller | Odoo Endpoint / Model & Method | Direction & Purpose |
| :--- | :--- | :--- |
| `OdooRpc.LoginAsync`, `ProfileManagerViewModel.TestConnectionAsync` | `POST /jsonrpc` (`common.login`, `common.version`) | Authenticate user UID and probe Odoo server version |
| `OdooRpc`, `Repository<T>`, `CoreAutomationCommands.Odoo` | `object.execute` (`search`, `search_count`, `search_read`, `read`, `create`, `write`, `unlink`, `fields_get`, `related_browse`) | Guarded ORM CRUD and relation projection (`hp_common_model.py`, `hp_guard.py`) |
| `PdmWorkflowService.Delete` | `res.users.has_group("hackpdm.group_pdm_admin")` | Check administrator privilege before permanent delete |
| `OdooLookupCache.LoadAsync` | `res.users`, `hp.node`, `hp.settings`, `hp.category`, `hp.type`, `hp.property`, `hp.entry.name.filter`, `hp.directory(1)` | Warm session lookup caches and register workstation `hp.node` |
| `Odoo/deploy/publish_client_release.py` | `/xmlrpc/2/common`, `/xmlrpc/2/object` (`hp.settings`) | Upsert `client_version`, `client_latest_version`, `client_download_url`, `client_download_sha256` |
| `HpDirectory` (`DirectoryTreeService`, `EntryListService`, `PdmWorkflowService`, `CommitOperations`) | `hp.directory`: `get_children_directories_by_id`, `get_entries`, `get_all_entry_ids`, `last_available_directory`, `create` | Browse directory tree, list entries, expand directory IDs, create nested folders |
| `DeleteOperations` (`PdmWorkflowService.Delete`) | `hp.entry`: `write` (`deleted`), `permanent_delete` | Soft delete/restore and atomic admin purge |
| `DependencyGraphLoader` (`DependencyGraphViewModel`, `CoreAutomationCommands.Vault`) | `hp.entry.dependency_graph` | Bidirectional BFS dependency graph (`roots`, `nodes`, `edges`, `truncated`) |
| `CheckoutOperations` (`PdmWorkflowService.Checkout`) | `hp.version.checkout_entry`; `hp.entry.write` (`is_checked_out=False`, `checkout_*=null`) | Check out entry to user + node or release checkout lock |
| `DownloadOperations`, `PdmDependencyQueries` | `hp.version`: `get_recursive_dependency_entries`, `get_recursive_dependency_entries_by_entries`, `get_recursive_dependency_versions` | Resolve transitive assembly/drawing dependencies |
| `ContentTransfer`, `VersionFileService`, `EntryDetailsService` | `hp.version`: `read`, `read_contents` (`<= 8 MiB`), `write` (`preview_image`); `hp.version.property.read` | Inline/chunked binary downloads, property inspection, and preview upload |
| `ContentTransfer`, `CommitStaging`, `HpPDMCommit` | `hp.upload`: `upload_begin`, `upload_chunk`, `upload_finish`; `hp.record.staged.create`; `hp.pdm.commit`: `create`, `start_commit`, `clear_commit`, `read` | Chunked spool upload (`> 4 MiB`), multi-model staging, atomic commit execution & transit-error polling |
| `hp.release.review` / `hp.version` (Admin RPC / Odoo Web / E2E) | `hp.release.review.reviewer_decision`, `hp.version.cleanup_filestore`, `hp.common.model` (`smart_read`, `fast_read`) | Admin release approval/rejection, orphan filestore GC, and guarded read RPCs |

### 9.3 Penpot Sync (`tools/WyrmpdmSync`) ↔ Core, UI & Penpot

| Source / Side A | Interface / Mechanism | Side B / Target | Purpose / Notes |
| :--- | :--- | :--- | :--- |
| `tools/WyrmpdmSync/WyrmpdmSync.csproj` | `<ProjectReference>` | `Src/HackPDM.Core/HackPDM.Core.csproj` (`HackPDM.Core.Theming`) | Consumes `MaterialRoles`, `PaletteName`, `FormName`, `AppForm`, `ThemePresets` directly |
| `ThemePresetsSource` (`TokenSync`) | Regex offset reader & in-place editor | `Src/HackPDM.Core/Theming/ThemePresets.cs` | Syncs 30 ARGB color literals per palette (`Dark`, `Light`, `NavyBlue`) & 4 form metrics per form |
| `XamlStyles` (`ComponentSync`) | Offset-preserving `<Style>` / `<Setter>` editor | `Src/HackPDM/Styles/HackControls.xaml`, `Src/HackPDM/App.xaml` (`CompactTableView*`) | Syncs component setters (`Background`, `BorderBrush`, `Padding`, `CornerRadius`, pull-only `Width`/`Height`/`RowHeight`/`FontSize`) |
| `XamlView` (`LayoutSync`, `LayoutCreate`) | `pp:Id` (`urn:wyrmpdm:penpot-sync`) offset editor | 8 `pp:Id`-anchored XAML views in `Src/HackPDM/` | Two-way property sync and `children: true` container element creation |
| `SyncManifest`, `RepoPaths`, `Cli` | JSON manifest & git-ignored token/cache | `design/penpot-sync.json`, `design/.penpot-token`, `design/.cache/penpot-file.json` | Persists 3-way baselines (90 colors, 16 shapes, 19 components, 10 frames) |
| `PenpotClient`, `Transit`, `TransitWriter`, `ChangeBuilder` | HTTPS POST `/api/main/methods/{get-profile,get-file,update-file}` (`application/transit+json`) | Penpot (`design.penpot.app` or local `docker-compose.yaml`) | Pulls file/tokens/shapes with Transit IDs and pushes atomic `update-file` batches |
