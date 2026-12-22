# WyrmPDM / HackPDM Codebase Map

> Authoritative architectural reference mapping every tracked source, configuration, packaging, workflow, documentation, fixture, and test file across the `wyrmpdm` repository (`2026-12-22`)—documenting **Name**, **Purpose**, **Responsibilities**, **Callers**, and **Callees**.

---

## Table of Contents

1. [High-Level System Overview ("What Happens Where")](#1-high-level-system-overview-what-happens-where)
   - [Subsystem Boundary Table](#subsystem-boundary-table)
   - [Companion Repository Boundary (`moonxbears/wyrmpdm-odoo`)](#companion-repository-boundary-moonxbearswyrmpdm-odoo)
   - [System Architecture Diagram](#system-architecture-diagram)
2. [Key End-to-End Execution Flows](#2-key-end-to-end-execution-flows)
   - [2.1 App Startup & Login](#21-app-startup--login)
   - [2.2 Vault Browse, Shallow/Lazy Tree & File Status Resolution](#22-vault-browse-shallowlazy-tree--file-status-resolution)
   - [2.3 Checkout & Un-checkout](#23-checkout--un-checkout)
   - [2.4 Commit / Staged Upload](#24-commit--staged-upload)
   - [2.5 Get Latest / Resumable Download](#25-get-latest--resumable-download)
   - [2.6 Entry & Directory Delete / Restore](#26-entry--directory-delete--restore)
   - [2.7 Dependency Graph Load & Layout](#27-dependency-graph-load--layout)
   - [2.8 Client Auto-Update](#28-client-auto-update)
   - [2.9 Automation Bridge RPC](#29-automation-bridge-rpc)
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
   - [3.11 Shared Controls (`Src/HackPDM/Controls/`)](#311-shared-controls-srchackpdmcontrols)
   - [3.12 Dialogs, Storage, Windowing & Infrastructure](#312-dialogs-storage-windowing--infrastructure)
   - [3.13 Styles & Bundled Assets (`Src/HackPDM/Styles/`, `Src/HackPDM/Assets/`)](#313-styles--bundled-assets-srchackpdmstyles-srchackpdmassets)
4. [Core Library (`Src/HackPDM.Core`)](#4-core-library-srchackpdmcore)
   - [4.1 Project Definition & Native Interop](#41-project-definition--native-interop)
   - [4.2 Core Automation (`Src/HackPDM.Core/Automation/`)](#42-core-automation-srchackpdmcoreautomation)
   - [4.3 Configuration & Logging (`Src/HackPDM.Core/Configuration/`)](#43-configuration--logging-srchackpdmcoreconfiguration)
   - [4.4 Cross-Platform Credentials (`Src/HackPDM.Core/Credentials/`)](#44-cross-platform-credentials-srchackpdmcorecredentials)
   - [4.5 Dependency Graph Engine (`Src/HackPDM.Core/Graph/`)](#45-dependency-graph-engine-srchackpdmcoregraph)
   - [4.6 Odoo Transport & Typed Models (`Src/HackPDM.Core/Odoo/`)](#46-odoo-transport--typed-models-srchackpdmcoreodoo)
   - [4.7 PDM Domain Engine (`Src/HackPDM.Core/Pdm/`)](#47-pdm-domain-engine-srchackpdmcorepdm)
   - [4.8 PDM Operations (`Src/HackPDM.Core/Ops/`)](#48-pdm-operations-srchackpdmcoreops)
   - [4.9 Read Queries (`Src/HackPDM.Core/Queries/`)](#49-read-queries-srchackpdmcorequeries)
   - [4.10 Application Services (`Src/HackPDM.Core/Services/`)](#410-application-services-srchackpdmcoreservices)
   - [4.11 SolidWorks Readers (`Src/HackPDM.Core/SolidWorks/`)](#411-solidworks-readers-srchackpdmcoresolidworks)
   - [4.12 Theming (`Src/HackPDM.Core/Theming/`)](#412-theming-srchackpdmcoretheming)
5. [External Odoo 16.0 Backend Contract (`moonxbears/wyrmpdm-odoo`)](#5-external-odoo-160-backend-contract-moonxbearswyrmpdm-odoo)
6. [Installer, Linux Packaging, CI/CD, Docs & Root Config](#6-installer-linux-packaging-cicd-docs--root-config)
   - [6.1 Installer, Linux Packaging & GitHub Actions Workflows](#61-installer-linux-packaging--github-actions-workflows)
   - [6.2 Root Build, Workspace Config & Repository Documentation](#62-root-build-workspace-config--repository-documentation)
7. [Automated Test Suites (`Src/HackPDM.Tests/` & `support_files/`)](#7-automated-test-suites-srchackpdmtests--support_files)
   - [7.1 Project Definition, Mocks & Test Helpers](#71-project-definition-mocks--test-helpers)
   - [7.2 Characterization, Compatibility, Core, Operations & Integration Suites](#72-characterization-compatibility-core-operations--integration-suites)
   - [7.3 CAD Sample Fixtures (`support_files/`)](#73-cad-sample-fixtures-support_files)
8. [Cross-Layer Dependency Matrix](#8-cross-layer-dependency-matrix)
   - [8.1 Desktop Client (`Src/HackPDM`) ↔ Core Library (`Src/HackPDM.Core`) & OS APIs](#81-desktop-client-srchackpdm--core-library-srchackpdmcore--os-apis)
   - [8.2 Core Library & CI Tooling ↔ External Odoo 16.0 Backend (`moonxbears/wyrmpdm-odoo`)](#82-core-library--ci-tooling--external-odoo-160-backend-moonxbearswyrmpdm-odoo)

---

## 1. High-Level System Overview ("What Happens Where")

WyrmPDM / HackPDM is a cross-platform engineering Product Data Management (PDM) desktop client built on **Uno Platform (`Uno.Sdk` `6.7.30` / .NET SDK `10.0.103`)** with **`net10.0-windows10.0.26100.0` (WinUI 3)** as the primary Windows development, test, and shipping target alongside **`net10.0-desktop` (Uno Skia Desktop)** for Linux and macOS. The client repository (`moonxbears/wyrmpdm`, **620** tracked files) comprises the desktop UI (`Src/HackPDM`), a UI-agnostic **Core Engine** (`Src/HackPDM.Core`), and an xUnit v2 test suite (`Src/HackPDM.Tests`, linking 17 pure UI rule/helper files) plus CAD sample fixtures (`support_files/`). Server-side Odoo 16.0 code (`addons/hackpdm` v`16.0.1.2.0`), container/reverse-proxy deploy configs, and `deploy/publish_client_release.py` live in the separate companion repository [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo).

### Subsystem Boundary Table

| Subsystem | Location | Primary Runtime / Stack | Core Responsibilities | Primary Upstream Callers | Primary Downstream Callees |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **Desktop UI Client** | `Src/HackPDM` | C# 14 / .NET 10 (`Uno.Sdk` `6.7.30`: primary `net10.0-windows10.0.26100.0` WinUI 3 + `net10.0-desktop` Uno Skia) | Windowing & UI lock coordination (`Windowing/`), left-rail navigation shell (`Shell/`), Material themes (`Themes/`), File Manager (`FileManager/`), shared tables/trees/detail tabs (`Controls/`), Dependency Graph canvas (`Graph/`), Search (`Search/`), Profile/Login (`Login/`), Settings (`Settings/`), Status/Progress drawer (`Status/`), dialogs/pickers (`Dialogs/`), debounced settings storage (`Storage/`), infrastructure (`Infrastructure/`), UI automation hooks (`Automation/`) | OS launcher (WinUI `Main` / `Program.Main`), `AutomationHost` | `AppComposition`, `Src/HackPDM.Core` (`Ops`, `Queries`, `Services`, `Pdm`, `Graph`, `Odoo`, `Theming`), `UIStorage` / `AppSettingsStore` |
| **Core Engine** | `Src/HackPDM.Core` | C# 14 / .NET 10 class library (`AllowUnsafeBlocks=true`) | Reflection-free streaming Odoo JSON-RPC transport (`Odoo/`), `OpRunner`-orchestrated PDM operations (`Ops/`), shallow/full tree & read queries (`Queries/`), `PdmOperationLock` + `PdmWorkflowService` + `LocalFileWatcher` + `SafeOpenPolicy` + `AsyncDelay` (`Services/`), vault path/checksum/status/action-rule/transfer throttling (`Pdm/`), Sugiyama graph layout + `ArrayPool` BGRA rasterizer (`Graph/`), fail-closed OS credential stores (`Credentials/`), atomic file store, `SingleInstanceGuard`, `DiagnosticsBundleExporter`, `UiLockPolicy`, `HackSettingsPolicy` & redacted rolling logger (`Configuration/`), Material theme definitions (`Theming/`) | `Src/HackPDM`, `Src/HackPDM.Tests` | External Odoo `/jsonrpc` (`OdooRpc` / `OdooTransport`), local vault filesystem (`PwaPaths`, `LocalFileWriter`, `AtomicFileStore`), OS keyrings, `SolidWorks` readers |
| **External Odoo 16.0 Backend** | `moonxbears/wyrmpdm-odoo` (optional gitignored `deps/odoo/`) | Python 3 / Odoo 16.0 ORM & PostgreSQL 15 | 17 `hp.*` domain models (`hp.entry`, `hp.version`, `hp.directory`, `hp.pdm.commit`, `hp.upload`, `hp.record.staged`, `hp.settings`, etc.), 3-tier RBAC groups/ACLs/rules, `hp.domain.guard` + `res.users` anti-oracle guards, batched `hp.version.checkout_entry`, `FOR UPDATE` commit serialization, chunked spool uploads, `publish_client_release.py` | `OdooRpc` from `HackPDM.Core`, CI release/integration workflows | PostgreSQL 15, Odoo `ir.attachment` / filestore |
| **SolidWorks Reader** | `Src/HackPDM.Core/SolidWorks` | C# (.NET + cross-platform OLE2+chunked parser / opt-in Windows COM) | Extract SolidWorks custom properties, configurations, PNG thumbnails, and assembly/drawing references (cross-platform `SwFileReader` by default, or opt-in Windows COM `SWDocMgr`) plus vault-safe reference resolution (`SwReferenceResolver`) | `OpCommit`, `OpCommitStaging`, `DependencyScanner`, `QueryEntryDetails`, `SolidWorksUtil` | `SwStreamStore` / `OlePropertySet` / `ConfigHeaderReader`, user-supplied `SolidWorks.Interop.swdocumentmgr.dll` (opt-in only via `-p:EnableSwDocMgr=true`) |
| **Automation Bridge** | `Src/HackPDM.Core/Automation` & `Src/HackPDM/Automation` | Named pipe / Unix domain socket NDJSON-RPC 2.0 server | Exposes **87** commands (`4` built-ins + `51` Core + `32` UI) via `CommandGroup` + `SchemaBuilder` DSL, `AutomationPathGuard` screenshot containment/policy checks, live XAML visual-tree inspection/PNG capture (`UiInspector`), ViewModel reflection (`ViewModelAutomation`), bounded event stream (`AutomationEventHub`), and in-process `IAutomationPlugin`s behind `AutomationRegistry` policy | External automation clients, `AutomationPipeClient` in unit tests | `AutomationRegistry`, `AutomationPathGuard`, `CoreAutomationCommands`, `UiAutomationCommands`, `UiInspector`, `ViewModelAutomation` |
| **Updater & Releases** | `Src/HackPDM/Login/HackUpdater.cs`, `UpdateRules.cs`, `Src/HackPDM.Core/Pdm/ClientUpdate.cs`, `UpdateHandoffPolicy.cs` | C# (.NET 10) | Evaluates Schema-1 `hp.settings.client_releases_json` (`DefaultEdition="lite"`, per-RID) and legacy scalar `hp.settings` (`client_version*`), queries GitHub Releases, downloads & SHA-256 verifies Windows `.exe` installers or Unix `.tar.gz` archives | `ProfileManagerViewModel`, `AboutUpdatesViewModel`, `NotLoggedInView` | Odoo `hp.settings`, GitHub Releases API, OS installer / folder launcher |
| **Packaging & CI/CD** | `installer/`, `packaging/linux/`, `.github/workflows/` | Inno Setup 6.3+, Bash/XDG desktop, GitHub Actions | Windows x64 Inno Setup packaging (`HackPDM.iss`), Linux `.desktop` entry/installer (`packaging/linux/`), orchestrated `release.yml` + reusable `windows-release.yml`, `desktop-release.yml`, `odoo-integration.yml`, and manual `rollout-update.yml` | GitHub Actions events, `v*` tags, `workflow_dispatch` | `dotnet test`, `dotnet publish`, `ISCC.exe`, sparse/full checkout of `moonxbears/wyrmpdm-odoo` into `deps/odoo/` |
| **Automated Test Suites** | `Src/HackPDM.Tests`, `support_files/` | xUnit v2 (`2.9.3`, `net10.0`), `MockOdooServer`, CAD fixtures | **74** `.cs` test/helper files covering characterization, OS credential store compatibility, Core unit/policy/SolidWorks/single-file/formatting parsing, 17 linked pure UI rule/helper files (`LinkedRules\*`), mocked-Odoo operations/locking/automation/update tests, and `[OdooFact]`/`[BigFileFact]` live Odoo integration tests | `dotnet test`, `.github/workflows/*.yml` | `HackPDM.Core`, linked UI rules, `MockOdooServer`, `OdooTestServer` (when `ODOO_URL` is configured), `support_files/` |

### Companion Repository Boundary (`moonxbears/wyrmpdm-odoo`)

- **Separate repository**: All Odoo 16.0 server modules (`addons/hackpdm/` v`16.0.1.2.0` and test-only `addons/hackpdm_test/`), PostgreSQL/Caddy/Nginx deployment files, backup/restore/healthcheck scripts, `ci/Dockerfile`, `ci/seed_smoke_data.py`, `deploy/publish_client_release.py`, and Python server tests reside in [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo).
- **Not checked into `wyrmpdm`**: `/deps/odoo/` is listed in [`.gitignore`](.gitignore) and is **not** a git submodule. No local `Odoo/` directory exists in `wyrmpdm`.
- **CI integration**: [`.github/workflows/odoo-integration.yml`](.github/workflows/odoo-integration.yml) checks out `moonxbears/wyrmpdm-odoo` into `deps/odoo/` to build the Odoo 16.0 CI container and run `HackPDM.Tests` live integration tests; [`.github/workflows/release.yml`](.github/workflows/release.yml) orchestrates `odoo-integration.yml`, `windows-release.yml`, and `desktop-release.yml` in parallel, publishes a unified GitHub Release, and (like [`.github/workflows/rollout-update.yml`](.github/workflows/rollout-update.yml)) sparse-checks out `deploy/publish_client_release.py` from `moonxbears/wyrmpdm-odoo` into `deps/odoo/` to publish release metadata to Odoo `hp.settings`.

### System Architecture Diagram

```mermaid
flowchart LR
    User["Engineer / Operator"] --> UI["Desktop Client (Src/HackPDM: WinUI 3 + Uno Skia)"]
    AutoClient["External Automation Client"] <-->|"Named Pipe / UDS NDJSON-RPC"| Bridge["Automation Bridge (AutomationHost + AutomationBridgeServer)"]
    Bridge <--> UI
    Bridge --> Core

    UI -->|"AppComposition DI & ViewModels"| Core["Core Engine (Src/HackPDM.Core: Ops, Queries, Services, Pdm, Graph)"]
    Core -->|"SolidWorks COM (Windows optional) / OLE2+ZIP"| SW["SolidWorks Readers (SWDocMgr / SwFileReader)"]
    Core -->|"Vault I/O & FileSystemWatcher"| LocalFS["Local Vault Workspace (PwaPaths / LocalFileWriter / AtomicFileStore)"]
    Core -->|"OS Keychains (Fail-Closed Session-Only Fallback)"| Creds["CrossPlatformCredentialManager"]
    Core -->|"HTTP/HTTPS POST /jsonrpc (Zero-Clone Streaming)"| Odoo["External Odoo 16.0 Server (moonxbears/wyrmpdm-odoo)"]

    Odoo -->|"ORM + PostgreSQL 15"| PG["PostgreSQL + Odoo Filestore"]
    Odoo -->|"hp.settings client_releases_json / client_version"| Updater["Client Updater (HackUpdater + UpdateRules + ClientUpdate)"]
    Updater -->|"HTTPS + SHA-256 Verify"| Releases["GitHub Releases / Update Server"]

    CI["CI/CD & Packaging (.github/workflows, installer/, packaging/)"] -->|"Builds & Publishes"| Releases
    CI -->|"Sparse checkout deps/odoo/ -> publish_client_release.py"| Odoo
    Tests["xUnit Suite (Src/HackPDM.Tests + support_files/)"] --> Core
    Tests --> Bridge
    Tests -->|"OdooFact when ODOO_URL set"| Odoo
```

---

## 2. Key End-to-End Execution Flows

### 2.1 App Startup & Login

1. **Host & Application Boot**:
   - On non-Windows desktop targets (`!WINDOWS`), `Program.Main` ([Src/HackPDM/Platforms/Desktop/Program.cs](Src/HackPDM/Platforms/Desktop/Program.cs)) configures the X11 renderer (`software` default via `HACKPDM_X11_RENDERER` or `HACKPDM_X11_OPENGL=1`) and runs `HackApp` via `UnoPlatformHostBuilder`.
   - `HackApp` constructor ([Src/HackPDM/App.xaml.cs](Src/HackPDM/App.xaml.cs)) starts `AppSettingsStore.StartPreload()` immediately before `InitializeComponent()` so `settings.json` / `ui-config.json` load off the UI thread while XAML resources initialize; sets `DefaultTextFontFamily` to `AccessibilityService.FontUriFor(UiFontFamily.Inter)` and installs `CompositionProgressRingVisualSourceProvider` + `SupplementalBindableMetadataProvider` on `!WINDOWS`; hooks crash handlers (`RegisterCrashHandlers`), records `ThemeService.SystemIsDark`, and resolves initial `RequestedTheme` from `ThemeService.StartupTheme(new ThemeSettings())`.
   - `HackApp.OnLaunched` acquires the per-data-directory `SingleInstanceGuard` (`SingleInstanceGuard.TryAcquire()`), creates `MainWindow`, initializes `UiDispatcher` (`AppComposition.Initialize`), hooks `X11WindowInterop.KeepRenderChildInSync` and close handlers (`MainWindow_Closing` / `Window_Closed` with single-shot `_workflowShutdownStarted` guard), awaits `AppSettingsStore.EnsureLoadedAsync()`, runs `ApplySavedThemeAndAccessibility()` (`ThemeService.ApplyStartupResources` + `AccessibilityService.ApplyStartupResources`), initializes `HackDefaults`/`OdooDefaults` (`AppComposition.InitializeDefaults`), applies startup window bounds (`WindowHelper.ApplyMainWindowStartupState`), mounts `HomeView` (`mainWindow.ContentFrame.Content`), calls `AppComposition.Theme.Attach(Window)` **before** `Window.Activate()` + `WindowHelper.FinishActivation()`, ensures `PdmConstants.TemporaryPath` off-thread, and initializes `AutomationHost.Initialize(Window)` (deferring `AutomationBridgeServer.Start()` until `HomePage.Loaded` at `DispatcherQueuePriority.Low`).
   - `HomeView` ([Src/HackPDM/Shell/HomeView.xaml.cs](Src/HackPDM/Shell/HomeView.xaml.cs)) defaults navigation to `ProfileManagerView` and wires `OperationLockGate` + `UiLockCoordinator` + `UiLockRules` to enforce partial-shell locking during active PDM operations.
2. **Authentication, Cancellable Busy Operations & Session Bootstrap**:
   - User triggers `ProfileManagerViewModel.TestConnectionCommand` or `LoginCommand` ([Src/HackPDM/Login/ProfileManagerViewModel.cs](Src/HackPDM/Login/ProfileManagerViewModel.cs)), both backed by a replaceable `_operationCts` and cancellable via `CancelOperationCommand`.
   - `LoginCommand` validates endpoint policy (`OdooEndpoint.InsecureReason`), tests host DNS/TCP reachability (`OdooConnection`), and authenticates via `OdooRpc.LoginAsync` (`POST /jsonrpc`, `common.login`), setting `OdooDefaults.OdooId`.
   - `OdooLookupCache.LoadAsync` loads `hp.node` (registering the workstation node), `hp.directory` (`id=1`), `res.users`, `hp.property`, `hp.type`, `hp.category`, `hp.entry.name.filter`, and `hp.settings` (`ProtocolVersion`, `EnforceSandboxIsolation`, `ClientReleasesJson`, `RestrictTypes`, `RestrictProperties`, `MaxBatchSize`, `MaxConcurrency`, `SwApi`).
   - Enforces client version policy via `HackUpdater.EnsureUpdatedAsync` → `UpdateRules.ResolveServerUpdateInfo` / `ClientUpdate.CheckVersion`; if blocked, `LoginSession.VersionMismatchMessage` locks PDM routes (`NotLoggedInView`).
   - On success, updates `LoginSession.LoggedInAs`, persists credentials via `OdooDefaults.SaveCredentials` → `CrossPlatformCredentialManager` (logging/surfacing `IsDegraded` / `DegradedWarning` if OS keychain storage is unavailable and credentials are held in memory for the session only), triggers `SearchOdooViewModel.LoadLookups`, calls `AppComposition.OnVaultPathChangedAsync` (resets `FileManagerState`, clears server icon cache, refreshes resumable download state, starts `LocalFileWatcher.Watch`), and navigates to `HackFileManagerView`.

### 2.2 Vault Browse, Shallow/Lazy Tree & File Status Resolution

1. `HackFileManagerView` ([Src/HackPDM/FileManager/HackFileManagerView.xaml.cs](Src/HackPDM/FileManager/HackFileManagerView.xaml.cs)) and `HackFileManagerViewModel` ([Src/HackPDM/FileManager/HackFileManagerViewModel.cs](Src/HackPDM/FileManager/HackFileManagerViewModel.cs)) load folders and entry listings, honoring `FileManagerState` staleness, bounded folder entry LRU caching, and `HackFileManagerViewModel.Watcher.cs` debounced incremental updates.
2. **Shallow & Lazy Directory Tree**:
   - Initial load calls `QueryTree.LoadRootLayerAsync` ([Src/HackPDM.Core/Queries/QueryTree.cs](Src/HackPDM.Core/Queries/QueryTree.cs)), which fetches only direct active children of the vault root via `HpDirectory.GetDirectSubdirectoriesAsync` (1 `hp.directory.search_read` for direct children + 1 batched `parent_id in childIds` check returning `DirectSubdirectoryDto` with `HasChildren`) in parallel with `ScanDirectLocalSubdirectories`, merging into `DirectoryNode` nodes carrying `HasChildrenHint` / `HasSubfolders`.
   - Expanding an unrealized folder triggers `HackFileManagerView.Tree.cs` `OnTreeNodeExpansionChanged` → `EnsureNodeLayerMaterializedAsync` → `HackFileManagerViewModel.LoadDirectoryLayerAsync` → `QueryTree.LoadChildrenLayerAsync` → `DirectoryNode.MergeChildrenLayer`, materializing only that folder's direct child layer (`TreeRules.BuildChildrenPlan` + `DirectoryTreeBuilder.PopulateChildrenLayerAsync`).
   - `FolderTreeView` ([Src/HackPDM/Controls/FolderTreeView.xaml.cs](Src/HackPDM/Controls/FolderTreeView.xaml.cs)) keeps WinUI 3 `TreeView` in `IsContentMode` via `_treeItems` (`ObservableCollection<TreeData>`) and syncs `TreeViewItem.HasUnrealizedChildren` on `TreeViewItem_Loaded` from `TreeData.HasUnrealizedChildren`.
   - Typing in `FolderFilterBox` triggers `HackFileManagerViewModel.EnsureFullTreeForFilterAsync`, which loads the complete merged hierarchy via `QueryTree.LoadAsync` (`HpDirectory.GetSubdirectoriesAsync` + `LocalTreePathSet` + `DirectoryTreeMerger`) once on demand so substring filtering spans the whole tree.
3. **Directory Entries & Status**: `QueryEntryList.LoadAsync` ([Src/HackPDM.Core/Queries/QueryEntryList.cs](Src/HackPDM.Core/Queries/QueryEntryList.cs)) calls `HpDirectory.GetEntriesAsync` (`hp.directory.get_entries`) in parallel with `ScanLocalDirectory`. For matched local files, `TryFastChecksum` short-circuits disk reads when the entry is deleted/checked-out, lacks a remote checksum, is empty (`Checksums.EmptySha1`), or has a size mismatch (`"!"` sentinel); remaining candidates reuse `_checksumCache` (bounded `10,000`-entry `(Length, LastWriteUtcTicks, Sha1)` cache) before computing SHA-1 in parallel (`Checksums.OfFile`), and `EntryStatusResolver` assigns each `EntryRow`'s `FileStatus` (`Ok`, `Cm`, `Co`, `Lm`, `Nv`, `Lo`, `Ro`, `Dt`, `Ft`, `If`, `NoVersions`, `Unknown`).
4. **Entry Detail Inspector & Search**:
   - `EntryDetailStore` ([Src/HackPDM/Controls/EntryDetailStore.cs](Src/HackPDM/Controls/EntryDetailStore.cs)) memoizes loaded detail tabs per `(Id, LatestId, FullName)` entry key so switching tabs or revisiting loaded tabs avoids redundant RPCs; `EntryDetailTabs` ([Src/HackPDM/Controls/EntryDetailTabs.cs](Src/HackPDM/Controls/EntryDetailTabs.cs)) lazily realizes each tab's `EntryTableView` and uses `ThemeResources.Set` for safe WinUI 3 resource updates.
   - `QueryEntryDetails` ([Src/HackPDM.Core/Queries/QueryEntryDetails.cs](Src/HackPDM.Core/Queries/QueryEntryDetails.cs)) passes explicit `includedFields` to exclude heavy binary blobs (`file_contents`, `preview_image`) and loads `Properties` in a single `related_browse` RPC via `"version_ids.version_property_ids"`.
   - `SearchOdooViewModel.SearchCommand` (`AllowConcurrentExecutions = true`) supersedes any in-flight search by atomically replacing `_searchCts` (`CtsHelper.Replace`), discarding stale results from superseded requests, while `SearchOdooView` auto-focuses the search box on `Ctrl+F`/open/mode-switch.

### 2.3 Checkout & Un-checkout

1. `HackFileManagerViewModel.Commands.cs` previews impact via `IPdmWorkflowService.PlanCheckoutAsync` ([Src/HackPDM.Core/Services/PdmWorkflowService.cs](Src/HackPDM.Core/Services/PdmWorkflowService.cs)), optionally expanding dependencies via `QueryDependencies.ExpandWithDependenciesAsync` (`hp.version.get_recursive_dependency_entries_by_entries`) and checking modified local files via `OpCheckout.FindModifiedLocalPathsAsync` (comparing file size before hashing via `VersionFileService.IsLocalFileModified`).
2. **Checkout** (`CheckoutAsync` or `CheckoutLatestAsync`, which acquires `PdmOperationLock`, runs `GetLatestCoreAsync` first, then checks out): `PdmWorkflowService.ChangeCheckoutAsync` runs `OpCheckout.RunWorkflowAsync` inside `OpRunner.RunFuncAsync` (acquiring `IPdmOperationLock` and suspending `LocalFileWatcher`). `OpCheckout.TryBatchCheckOutAsync` batches `hp.version.checkout_entry` RPCs in chunks of `500` (`[versionIds, nodeId]`), falling back to parallel per-entry `CheckOutEntryAsync` on failure, and clears the local read-only flag via `FileOps.SetReadOnly`.
3. **Un-checkout** (`UnCheckoutAsync`): `OpCheckout.RunWorkflowAsync` delegates to `VersionFileService.ReleaseCheckoutsAsync`, writing `checkout_user=false`, `checkout_date=false`, `checkout_node=false`, `is_checked_out=false` onto `hp.entry`; if `revertLocalChanges` is chosen, re-downloads latest version bytes and restores local read-only flags (otherwise keeping modified files writable with a warning).

### 2.4 Commit / Staged Upload

1. `HackFileManagerViewModel.Commands.cs` gathers candidate files (`CollectCommitFilesAsync` / `CollectFolderCommitFilesAsync`), calling `DependencyScanner` ([Src/HackPDM.Core/Pdm/DependencyScanner.cs](Src/HackPDM.Core/Pdm/DependencyScanner.cs)), which reuses a single `ScanContext` (`_depCache` + `_fileCache` + shared `SwReferenceResolver`) across multi-file and folder SolidWorks dependency walks, rejecting commits if any dependency is broken (`OutOfPWA`, `MissingFile`, `CorruptDepFile`, `SandboxedDependency`).
2. `PdmWorkflowService.CommitAsync` tracks `HasActiveCommit` and executes `OpCommit.RunWorkflowAsync` via `OpRunner.RunFuncAsync` (pausable, watcher-suspended, lock-guarded).
3. `OpCommit.SegmentCommitFilesAsync` classifies candidates into `LocalOnly`, `RemoteExisting`, and `UnchangedCheckedOut` (using `hp.entry.name.filter`, `restrict_types`, remote lookup chunks, parallel local SHA-1 hashing, and checkout state); if only unchanged checked-out files exist, `FinalizeCommittedFilesAsync` releases their checkouts without creating new versions.
4. Creates a commit header (`HpPDMCommit.CreateCommitAsync` → `hp.pdm.commit.create`) and pre-resolves missing `HpDirectory` paths (`PreResolveDirectoriesAsync` → `HpDirectory.CreateNew`).
5. **Parallel Staging & Upload**: `OpCommit.StageBatchAsync` shares one `SwReferenceResolver` across parallel workers (`OdooRpc.ChunkParallelism`). Each worker opens a SolidWorks file once (`ReadSwCommitMetadata` → `SwFileReader.OpenStore`) to extract preview PNG, external references, and custom properties; uploads files `> ContentTransfer.InlineLimitBytes` (`4 MiB`) via `ContentTransfer.UploadFileAsync` (`hp.upload.upload_begin` / `upload_chunk` using zero-copy `ReadOnlyMemory<byte>` base64 serialization / `upload_finish`, max `8 MiB` chunk) or inline payloads; creates `hp.record.staged` rows for entries and versions (`OpCommitStaging.StageEntryAsync`/`StageVersionAsync`); and stages both `hp.version.relationship` and `hp.version.property` rows in **one** batched `HpRecordStaged.MultiCreateAsync` call via `OpCommitStaging.StageMetadataAsync`.
6. **Atomic Server Execution**: `HpPDMCommit.ServerCommit` invokes `hp.pdm.commit.start_commit` (with resilient `ReadOutcomeAsync` polling on mid-transit network errors). Odoo processes staged rows inside a PostgreSQL savepoint, attaches spooled uploads, clears prior checkouts, and cleans up staged rows. On cancellation or staging error, `commit.ServerClear()` cleans up staged rows.

### 2.5 Get Latest / Resumable Download

1. `HackFileManagerViewModel.Commands.cs` (or `StatusDialogViewModel` resume action) calls `IPdmWorkflowService.GetLatestAsync`, `DownloadVersionsAsync`, or `ResumeDownloadAsync` ([Src/HackPDM.Core/Services/PdmWorkflowService.cs](Src/HackPDM.Core/Services/PdmWorkflowService.cs)).
2. `PdmWorkflowService.RunDownloadOpAsync` runs inside `OpRunner.RunFuncAsync` with `CanPause: true`, `SuspendWatcher: true`, `IPdmOperationLock`, and a `DownloadCheckpointTracker` backed by `OpDownloadResume` (`<Data>/download-resume.json` via `AtomicFileStore`).
3. `OpDownload.RunLatestAsync` expands recursive dependencies via `QueryDependencies.ExpandWithDependenciesAsync`, fetches minimal latest-version metadata (`OpDownload.LatestVersionIncludedFields`, chunked at `2000` IDs), and filters up-to-date or locally modified files (`OpDownload.FilterVersionsToDownloadAsync` → `VersionFileService.FilterVersionsForDownloadAsync`).
4. `OpDownload.TransferResolvedAsync` schedules missing/stale versions through `InterleavedDownloadQueue` + `TransferThrottle` (targeting ~`2.0s` per RPC, RAM-pressure aware). `VersionFileService` reuses already-loaded metadata (`HasDownloadMetadata`) so inline batches request only `FileContentsOnlyFields` (`id`, `file_contents`) and large files skip redundant `hp.version.read` metadata RPCs.
5. `OdooRpc.ExecuteAndParseAsync` + `OdooTransport.ParseRpcResult<T>` parse JSON responses directly from the `JsonDocument` with zero `JsonElement.Clone()` copies; large files stream via `ContentTransfer` (`hp.version.read_contents` decoded into an `ArrayPool<byte>` scratch buffer via `DecodeReadContents`), verify SHA-1/size, write atomically via `LocalFileWriter`, and checkpoint progress to `DownloadCheckpointTracker` (preserved on pause/shutdown/partial failure for `ResumeDownloadAsync`).

### 2.6 Entry & Directory Delete / Restore

1. **Logical Delete (Entries & Directories)**:
   - Entries: `PdmWorkflowService.LogicalDeleteAsync` runs `OpDelete.SetDeletedByIdsAsync(..., deleted: true)` inside `OpRunner`, fetching `HpEntry` records (excluding heavy relation fields) and calling `OpDelete.SetDeletedAsync` → `hp.entry.write` (`deleted=True`, with per-entry fallback on partial batch failure and released-item immutability guidance via `OpDelete.IsReleasedImmutabilityError`).
   - Directories: `PdmWorkflowService.LogicalDeleteDirectoriesAsync` runs `OpDelete.LogicalDeleteDirectoriesAsync` → `HpDirectory.LogicalDeleteAsync` (`hp.directory.logical_delete`) to soft-delete directories and active subtree contents in one server transaction.
2. **Restore**: `PdmWorkflowService.RestoreDeletedInDirectoryAsync` runs `OpDelete.RestoreDirectoryAsync` (`HpDirectory.RestoreAsync` + recursive/non-recursive deleted entry lookup and `SetDeletedAsync(..., deleted: false)`), while `PdmWorkflowService.RestoreDirectoriesAsync` calls `OpDelete.RestoreDirectoriesAsync` → `HpDirectory.RestoreAsync` (`hp.directory.restore`).
3. **Permanent Delete**: `PdmWorkflowService.IsCurrentUserPdmAdminAsync` checks `hackpdm.group_pdm_admin` via `res.users.has_group`; `PermanentDeleteAsync` runs `OpDelete.PermanentDeleteEntry(..., forceReleased)` → `hp.entry.permanent_delete`, and `PermanentDeleteDirectoriesAsync` runs `OpDelete.PermanentDeleteDirectoriesAsync(..., forceReleased)` → `HpDirectory.PermanentDeleteAsync` (`hp.directory.permanent_delete`).

### 2.7 Dependency Graph Load & Layout

1. `DependencyGraphView` / `DependencyGraphViewModel` ([Src/HackPDM/Graph/](Src/HackPDM/Graph/DependencyGraphView.xaml.cs)) loads the shallow root tree (`QueryTree.LoadRootLayerAsync`) with lazy folder expansion (`LoadDirectoryLayerAsync`), queries folder entries, and calls `DependencyGraphLoader.LoadAsync(entryIds, direction)` ([Src/HackPDM.Core/Graph/DependencyGraph.cs](Src/HackPDM.Core/Graph/DependencyGraph.cs)).
2. `DependencyGraphLoader` invokes `OdooRpc.ExecuteAsync<OdooRow>("hp.entry", "dependency_graph", [entryIds, dir])`, receiving `{roots, nodes, edges, truncated}`.
3. `GraphFilter.Filter` applies depth/breadth limits and `paths_to` reachability; `GraphLayout.Compute` executes the Sugiyama pipeline (`GraphLayerAssigner` → `GraphCrossingMinimizer` → `GraphCoordinateAssigner` → `GraphEdgeRouter`).
4. `DependencyGraphViewModel` emits `GraphArranged` to `NodeGraphView` ([Src/HackPDM/Graph/NodeGraphView.cs](Src/HackPDM/Graph/NodeGraphView.cs)), which rasterizes background grid/edges/overview LoD off-thread via `LinkRaster` (renting buffers from `ArrayPool<byte>.Shared`, culling out-of-viewport straight edges, skipping empty pixels, and culling overview boxes to the target `Rect`) into a `WriteableBitmap`, debounces `UpdateLitLinks()` (`RasterDebounceMs = 40`) inside `RenderLinksAsync`, virtualizes visible node boxes, and loads selected-node details via `EntryDetailStore` / `EntryDetailTabs` / `QueryEntryDetails` and `PreviewImageLoader`.

### 2.8 Client Auto-Update

1. **Release Publishing (CI / Companion Repo)**: [`.github/workflows/release.yml`](.github/workflows/release.yml) (orchestrating `odoo-integration.yml`, `windows-release.yml`, and `desktop-release.yml`) or manual [`.github/workflows/rollout-update.yml`](.github/workflows/rollout-update.yml) sparse-checks out `deploy/publish_client_release.py` from `moonxbears/wyrmpdm-odoo` into `deps/odoo/` and updates Odoo `hp.settings` (`client_releases_json` Schema-1 manifest across `win-x64`, `linux-x64`, `osx-arm64`, `osx-x64` with `--edition lite`, plus `--update-legacy-scalars` for `client_version`, `client_latest_version`, `client_download_url`, `client_download_sha256`).
2. **Client Check & Install**:
   - At login (`ProfileManagerViewModel`) or manually in `AboutUpdatesViewModel`, `HackUpdater.EnsureUpdatedAsync` / `CheckForUpdateAsync` resolves the active version constraint (`ClientUpdate.ResolveRequiredVersion` / `ResolveLatestVersion`) and evaluates Schema-1 `client_releases_json` per current RID (`win-x64`, `linux-x64`, `osx-arm64`, `osx-x64`) with fallback to legacy scalar `hp.settings` via `UpdateRules.ResolveServerUpdateInfo` / `ClientUpdate.ResolveServerUpdateInfo` (and GitHub Releases API fallback on manual checks).
   - When confirmed, `HackUpdater.InstallUpdateAsync` calls `ClientUpdate.DownloadInstallerAsync` (streams package, verifies exact 64-char SHA-256 hex digest). On Windows `.exe` packages (`UpdateDownloadAction.LaunchWindowsInstaller`), runs `HackApp.PrepareForUpdateExitAsync`, launches the Inno Setup installer (`/CLOSEAPPLICATIONS`) (calling `HackApp.AbortUpdateExit` if launch fails), and calls `HackApp.CompleteUpdateExitAsync` on success; on Unix `.tar.gz` archives (`UpdateDownloadAction.OpenArchiveFolderForManualInstall`), opens the download folder via `ShellLauncher.OpenFolder` and displays manual extraction instructions.

### 2.9 Automation Bridge RPC

1. `AutomationHost.Initialize` ([Src/HackPDM/Automation/AutomationHost.cs](Src/HackPDM/Automation/AutomationHost.cs)) reads `AutomationOptions.FromEnvironment` (`HACKPDM_AUTOMATION`, `HACKPDM_AUTOMATION_TOKEN`, `HACKPDM_AUTOMATION_READONLY`, `HACKPDM_AUTOMATION_NO_DESTRUCTIVE`, `HACKPDM_AUTOMATION_DENY`, `HACKPDM_AUTOMATION_PLUGINS`), registers **87** commands (`4` built-ins + `51` `CoreAutomationCommands` + `32` `UiAutomationCommands`) using `AutomationRegistry.Group(...)` (`CommandGroup` DSL) and `SchemaBuilder`, hooks `AutomationEventHub` (`2000`-event capacity), loads `IAutomationPlugin`s (`AutomationPluginLoader`), and starts `AutomationBridgeServer` after `HomePage.Loaded` at `DispatcherQueuePriority.Low` when `BridgeEnabled` is true.
2. External clients read the `0600` `bridge-<pid>.json` discovery file under `<Data>/automation/`, connect over a `CurrentUserOnly` Named Pipe / Unix Domain Socket, authenticate with `initialize` + token, and send NDJSON-RPC 2.0 requests (`commands.list`, `commands.invoke`, `$/cancelRequest`, `events.subscribe`).
3. `AutomationRegistry` enforces `ReadOnly`/`AllowDestructive`/`Denied`/`RequiresUi`/`RequiresLogin` gates (plus `AutomationPathGuard` containment/symlink/policy checks for `ui.screenshot` `save_path`), maps `PdmOperationInProgressException` to `Busy`, dispatches Core commands (inside `DialogCaptureRun` / `AutomationDialogScope` and `IPdmOperationLock`) and UI commands onto `UiThread` (`UiInspector`, `ViewModelAutomation`).

---

## 3. Desktop Client (`Src/HackPDM`)

Multi-targeted `Uno.Sdk` `6.7.30` application with **`net10.0-windows10.0.26100.0` (WinUI 3)** as the primary Windows target alongside **`net10.0-desktop` (Uno Skia)**, containing **135** tracked non-asset files (**104** `.cs`, **24** `.xaml`, **7** project/manifest/profile files; **22** `*Rules.cs`) plus **270** bundled assets under `Assets/` (**405** tracked files total; `HackPDM.csproj.user` is gitignored).

### 3.1 Entry, Composition, Project & Manifests

- **Name**: [Src/HackPDM/Platforms/Desktop/Program.cs](Src/HackPDM/Platforms/Desktop/Program.cs) (`HackPDM.Program`)
  - **Purpose**: Non-Windows desktop entry point (`#if !WINDOWS`) configuring the Uno Skia renderer and launching `HackApp`.
  - **Responsibilities**: Reads `HACKPDM_X11_RENDERER` (`software` default, `opengl`, `vulkan`) and `HACKPDM_X11_OPENGL=1` to select X11 rendering order; builds `UnoPlatformHostBuilder` across `.UseX11()`, `.UseLinuxFrameBuffer()`, `.UseMacOS()`, `.UseWin32()`; catches fatal startup/run exceptions to write a crash dump and dispose watchers.
  - **Callers**: OS process launcher on `net10.0-desktop`.
  - **Callees**: `Uno.UI.Hosting.UnoPlatformHostBuilder`, `HackApp`, `AppComposition.DisposeLocalFilesIfCreated()`, `HackLogger.WriteCrashDump(...)`, `HackLogger.Critical(...)`.

- **Name**: [Src/HackPDM/App.xaml](Src/HackPDM/App.xaml) & [Src/HackPDM/App.xaml.cs](Src/HackPDM/App.xaml.cs) (`HackPDM.HackApp : Application`)
  - **Purpose**: Application root initializing global XAML styles/resources, crash reporting, startup/saved theme & accessibility scaling, early settings preload, main window lifecycle, and graceful shutdown.
  - **Responsibilities**:
    - `App.xaml`: Merges `XamlControlsResources`, `MaterialToolkitTheme`, `Compact.xaml`, `WinUI.TableView` dictionaries, `Styles/HackControls.xaml`, shared `Infrastructure` value converters, and `Controls/DetailCellTemplates.xaml`; defines `ThemeDictionaries` (`Default`, `Dark`, `Light`) for `HackPanelCornerRadius`, `HackPanelBorderThickness`, `HackSurfaceContainer*`, `HackUiLockScrimBrush`, and `TableViewRowBackground*`; defines `CompactTableViewStyle` (`TableView` / `EntryTableView`) plus `LeanTableViewRowStyle` (non-Windows) and `LeanTableViewCellStyle`.
    - `App.xaml.cs`: Exposes `HomePage`, `Window`, `PrepareForUpdateExitAsync()`, `AbortUpdateExit()`, and `CompleteUpdateExitAsync()`; starts `AppSettingsStore.StartPreload()` first in constructor; sets default font (`AccessibilityService.FontUriFor(UiFontFamily.Inter)`) and installs `CompositionProgressRingVisualSourceProvider` + `SupplementalBindableMetadataProvider` on `!WINDOWS`; hooks crash handlers; resolves startup `RequestedTheme` via `ThemeService.StartupTheme`; in `OnLaunched`, acquires `SingleInstanceGuard.TryAcquire()` (releasing/re-acquiring around installer launch), awaits `AppSettingsStore.EnsureLoadedAsync()`, calls `ApplySavedThemeAndAccessibility()` (`ThemeService.ApplyStartupResources(..., deferCompactRemoval: false)` + `AccessibilityService.ApplyStartupResources`), initializes defaults (`AppComposition.InitializeDefaults`), applies startup window bounds (`WindowHelper.ApplyMainWindowStartupState`), mounts `HomeView` and calls `AppComposition.Theme.Attach(Window)` before `Window.Activate()` + `WindowHelper.FinishActivation()`, ensures `PdmConstants.TemporaryPath` off-thread, initializes `AutomationHost`, and handles `AppWindow.Closing` / `Window.Closed` flush/confirm/shutdown with single-shot `_workflowShutdownStarted` protection.
  - **Callers**: `Platforms/Desktop/Program.cs` (desktop) or WinUI generated `Main` (Windows); `HackUpdater` (`PrepareForUpdateExitAsync`, `AbortUpdateExit`, `CompleteUpdateExitAsync`).
  - **Callees**: `SingleInstanceGuard`, `AppComposition`, `MainWindow`, `HomeView`, `AppSettingsStore`, `ThemeService`, `AccessibilityService`, `CompositionProgressRingVisualSourceProvider`, `SupplementalBindableMetadataProvider`, `WindowHelper`, `WindowStateTracker`, `X11WindowInterop`, `AutomationHost`, `HackLogger`, `PdmConstants`.

- **Name**: [Src/HackPDM/AppComposition.cs](Src/HackPDM/AppComposition.cs) (`HackPDM.AppComposition`)
  - **Purpose**: Central UI composition root owning lazy shared services/ViewModels and factory methods for page ViewModels.
  - **Responsibilities**: Holds singletons for `Settings`, `Dialogs`, `FilePickers`, `Navigation`, `Theme`, `Reporter` (`StatusWindowReporter`), `OperationLock` (`PdmOperationLock`), `Workflow` (`PdmWorkflowService`), `EntryFiles` (`EntryFileService`), `EntryDetails` (`QueryEntryDetails`), `Session` (`LoginSession`), `FileManagerState`, `LocalFiles` (`LocalFileWatcher`), `StatusLog` (`StatusDialogViewModel`), and `SearchOdoo` (`SearchOdooViewModel`); exposes factories `CreateProfileManager()`, `CreateFileManager()`, `CreateHackSettings()`, `CreateOdooSettings()`, `CreateStatusSettings()`, `CreateThemeEditor()`; handles `Initialize()`, `InitializeDefaults()`, `OnVaultPathChangedAsync()`, `LocateInFileManagerAsync()`, `DisposeLocalFilesIfCreated()`, and `InspectSettingsStatus()`.
  - **Callers**: `HackApp`, `HomeView`, all page code-behinds, `StatusWindowReporter`, `ProfileManagerViewModel`, `SearchOdooViewModel`, `StatusDialogViewModel`, `AccessibilityService`, `AutomationHost`, `UiAutomationCommands`.
  - **Callees**: `Src/HackPDM.Core` (`PdmOperationLock`, `PdmWorkflowService`, `EntryFileService`, `QueryEntryDetails`, `QuerySearch`, `QueryTree`, `QueryEntryList`, `OpDownloadResume`, `LoginSession`, `LocalFileWatcher`, `HackDefaults`, `OdooDefaults`, `PdmConstants`) and UI services (`AppSettingsStore`, `DialogService`, `FilePickerService`, `NavigationService`, `ThemeService`, `StatusWindowReporter`, `UiDispatcher`).

- **Name**: [Src/HackPDM/MainWindow.xaml](Src/HackPDM/MainWindow.xaml) & [Src/HackPDM/MainWindow.xaml.cs](Src/HackPDM/MainWindow.xaml.cs) (`HackPDM.MainWindow : Window`)
  - **Purpose**: Primary application window hosting `RootFrame` (`ContentFrame`) with Windows `MicaBackdrop` and the HackPDM app icon.
  - **Responsibilities**: Configures `MicaBackdrop` in XAML; exposes `internal Frame ContentFrame => RootFrame`; calls `WindowHelper.ApplyAppIcon(this)` on construction.
  - **Callers**: `HackApp.OnLaunched`.
  - **Callees**: `WindowHelper.ApplyAppIcon`, `Microsoft.UI.Xaml.Media.MicaBackdrop`.

- **Name**: [Src/HackPDM/HackPDM.csproj](Src/HackPDM/HackPDM.csproj)
  - **Purpose**: Multi-targeted `Uno.Sdk` project definition targeting `net10.0-windows10.0.26100.0` (primary Windows target, `DefaultLanguage=en-US`, self-contained Windows App SDK) and `net10.0-desktop`.
  - **Responsibilities**: Configures `UnoFeatures=Svg;Material;Toolkit`, `UnoDisableVSWarnWindowsIsFirst=true`, conditional `Platform` (`x64` default), `WindowsPackageType=None` default on Windows when unset (gating `HasPackageAndPublishMenu` / `Msix` capability), single-file publish defaults (`PublishSingleFile`, `EnableCompressionInSingleFile`, `IncludeAllContentForSelfExtract`, `IncludeNativeLibrariesForSelfExtract` on `!osx`, `CopyOutputSymbolsToPublishDirectory=false`, and `ExcludePdbsFromSingleFilePublish`), references `HackPDM.Core`, `CommunityToolkit.Mvvm` (`8.4.2`), `WinUI.TableView` (`1.5.1`), `Microsoft.WindowsAppSDK` (`1.8.260529003`); sets `TargetPlatformMinVersion=10.0.17763.0`, `AllowUnsafeBlocks=true`, `EnableMsixTooling=true`; runs `RemoveTransitiveWindowsDesktopDependenciesForExe` and `GenerateAssetMap` (emitting `AssetMap.g.cs` in `HackPDM.Infrastructure.Assets` for `Assets/**/*`).
  - **Callers**: MSBuild / `dotnet build` / `dotnet publish` / [HackPDM.sln](HackPDM.sln).
  - **Callees**: [Src/HackPDM.Core/HackPDM.Core.csproj](Src/HackPDM.Core/HackPDM.Core.csproj), `Assets/**/*`, [Src/HackPDM/app.manifest](Src/HackPDM/app.manifest), [Src/HackPDM/Package.appxmanifest](Src/HackPDM/Package.appxmanifest).

- **Name**: [Src/HackPDM/app.manifest](Src/HackPDM/app.manifest) & [Src/HackPDM/Package.appxmanifest](Src/HackPDM/Package.appxmanifest)
  - **Purpose**: Windows executable manifest (PerMonitorV2 DPI awareness, Windows 10 compatibility) and MSIX packaging manifest (`Windows.Universal`/`Windows.Desktop` MinVersion `10.0.17763.0`, `runFullTrust` capability).
  - **Callers**: Windows loader, MSIX packaging pipeline, `HackPDM.csproj`.
  - **Callees**: `Assets/Square150x150Logo*`, `Assets/Square44x44Logo*`, `Assets/StoreLogo*`, `Assets/SplashScreen*`, `Assets/Wide310x150Logo*`.

- **Name**: [Src/HackPDM/Properties/launchSettings.json](Src/HackPDM/Properties/launchSettings.json), [Src/HackPDM/Properties/PublishProfiles/win-x64.pubxml](Src/HackPDM/Properties/PublishProfiles/win-x64.pubxml), [Src/HackPDM/Properties/PublishProfiles/win-x86.pubxml](Src/HackPDM/Properties/PublishProfiles/win-x86.pubxml) & [Src/HackPDM/Properties/PublishProfiles/win-arm64.pubxml](Src/HackPDM/Properties/PublishProfiles/win-arm64.pubxml)
  - **Purpose**: IDE debug launch profiles (`MsixPackage`, `Project`) and Windows self-contained unpackaged publish profiles (`win-x64`, `win-x86`, `win-arm64`).
  - **Callers**: `dotnet publish`, Visual Studio / IDE debuggers.
  - **Callees**: MSBuild publish pipeline.

### 3.2 Shell (`Src/HackPDM/Shell/`)

- **Name**: [Src/HackPDM/Shell/HomeView.xaml](Src/HackPDM/Shell/HomeView.xaml) & [Src/HackPDM/Shell/HomeView.xaml.cs](Src/HackPDM/Shell/HomeView.xaml.cs) (`INavigationService`, `DockPanelKind`, `NavigationService`, `HomeView : Page`, `PageSpec`)
  - **Purpose**: Persistent application shell hosting the 80px left navigation rail, main content `NavFrame`, dockable Search & Status drawers, hover overlay canvas, operation-lock overlay, and decoupled `NavigationService`.
  - **Responsibilities**: Owns `NavRail` (`Alt+Left` back, `Files` `Ctrl+1`, `Graph` `Ctrl+2`, `Profiles` `Ctrl+3`, `Configs` `Ctrl+4`, `Search` `Ctrl+F`, `Status` `Alt+S`, `Settings` `Ctrl+5`); gates protected routes via `LoginSession.IsVersionMismatch` and `IsLoggedIn` redirecting to `NotLoggedInView`; coordinates `OperationLockGate` + `UiLockRules` + `UiLockCoordinator` (locking navigation rail items, shortcuts, and page content with `MainUiLockOverlay` while leaving Status drawer and `Alt+S` active); manages `DockedSearchDrawer` and `DockedStatusDrawer` splitters/minimal modes/detachment and `ShellOverlayCanvas`; coordinates `WindowHelper` resize settle before `NavFrame.Navigate` (`ContentFrame.Navigated`), runs `NavigationTransitions.Play`, and hosts `NavigationService` (`WeakReference<HomeView>`).
  - **Callers**: `HackApp.OnLaunched`, `AppComposition.Navigation`, `DialogService`, `StatusDialogView`, `ProfileManagerViewModel`, `HackFileManagerView`, `DependencyGraphView`, `NotLoggedInView`, `SearchOdooView`, `UiAutomationCommands`.
  - **Callees**: `AppComposition`, `ProfileManagerView`, `HackFileManagerView`, `DependencyGraphView`, `ConfigurationView`, `ApplicationSettingsView`, `NotLoggedInView`, `SearchOdooView`, `StatusDialogView`, `UiLockCoordinator`, `UiLockRules`, `UiLockPolicy`, `WindowHelper`, `WindowStateTracker`, `NavigationTransitions`, `NavRailItem`, `KeyboardHelper`.

- **Name**: [Src/HackPDM/Shell/NotLoggedInView.xaml](Src/HackPDM/Shell/NotLoggedInView.xaml) & [Src/HackPDM/Shell/NotLoggedInView.xaml.cs](Src/HackPDM/Shell/NotLoggedInView.xaml.cs) (`NotLoggedInView : Page`)
  - **Purpose**: Gatekeeper page displayed when signed out or blocked by a server client-version policy mismatch.
  - **Responsibilities**: Displays context-specific guidance for signed-out vs `Session.IsVersionMismatch` states and routes directly to `ProfileManager` and `Configuration`.
  - **Callers**: `HomeView` when protected-page access is blocked.
  - **Callees**: `AppComposition.Session`, `AppComposition.Navigation`, `HackUpdater`.

### 3.3 File Manager (`Src/HackPDM/FileManager/`)

- **Name**: [Src/HackPDM/FileManager/HackFileManagerView.xaml](Src/HackPDM/FileManager/HackFileManagerView.xaml) & [Src/HackPDM/FileManager/HackFileManagerView.xaml.cs](Src/HackPDM/FileManager/HackFileManagerView.xaml.cs) (`HackFileManagerView : Page`)
  - **Purpose**: Primary PDM workspace view orchestrating the folder toolbar, reusable `FolderTreeView`, flat/grouped entry list, Changes tab, `EntryDetailTabs` 5-tab inspector, image preview/PiP, and drag-to-dock workspace panes.
  - **Responsibilities**: Wires ViewModel events, phased initial load (`PageHelpers.RunPhasedLoadAsync`), detail-table realization (`EntryDetailTabs`), preview decoding (`PreviewImageLoader`) + detachable `PipWindow`, top toolbar (`ToggleFolderPaneButton`, `Alt+Up`, breadcrumb, origin pill, `CopyPathButton` via `PathCopyRules`, subfolders menu, layout menu, download-resume banner), and context menus; delegates tree, entry-list, and layout mechanics to its three code-behind partials.
  - **Callers**: `HomeView` (`NavigatePageMenu.HackFileManager`), `UiAutomationCommands.Workflows`.
  - **Callees**: `AppComposition.CreateFileManager()`, `HackFileManagerViewModel`, `FolderTreeView`, `EntryTableView`, `EntryDetailTabs`, `EntryListGrouping`, `PathCopyRules`, `PreviewImageLoader`, `PipWindow`, `WindowHelper.CreateWindowAndPageAsync<OdooFileTypeManagerView>`, `ClipboardHelper`, `RowSizing`.

- **Name**: [Src/HackPDM/FileManager/HackFileManagerView.Tree.cs](Src/HackPDM/FileManager/HackFileManagerView.Tree.cs) (`HackFileManagerView` partial)
  - **Purpose**: Controls `FolderTreeView` population, debounced filter rebuilds (`Escape` to clear), lazy child-layer realization (`OnTreeNodeExpansionChanged` / `EnsureNodeLayerMaterializedAsync`), breadcrumbs, origin pills, and transient folder-change badges.
  - **Responsibilities**: Builds tree nodes via `DirectoryTreeBuilder` + `TreeRules`; materializes child layers lazily on expand via `HackFileManagerViewModel.LoadDirectoryLayerAsync`; loads full tree on filter via `EnsureFullTreeForFilterAsync`; debounces `FolderFilterBox`; updates `BreadcrumbPath`, `NavigateUpButton`, `CopyPathButton`, `SubfolderMenuButton`, and `CurrentFolderOriginPill`; attaches/fades transient `( + )`/`( . )`/`( - )` badges (`FolderBadgeRules`); handles locate requests and entry reloads.
  - **Callers**: `HackFileManagerView.xaml.cs`, `UiAutomationCommands.Workflows`.
  - **Callees**: `HackFileManagerViewModel`, `FolderTreeView`, `DirectoryTreeBuilder`, `TreeRules`, `FolderBadgeRules`, `TreeBranchGuides`, `PwaPaths`, `UiDispatcher`.

- **Name**: [Src/HackPDM/FileManager/HackFileManagerView.EntryList.cs](Src/HackPDM/FileManager/HackFileManagerView.EntryList.cs) (`HackFileManagerView` partial)
  - **Purpose**: Manages flat `EntryTableView` columns/sorting/selection and cross-platform grouped `ListView` sliced rendering, sort indicators, path copy actions, and alternating row tinting.
  - **Responsibilities**: Applies persisted `UIStorage.ColumnsInfo` via `ColumnRules`, builds column-visibility, path-copy (`PathCopyRules`), and `GroupBy` flyouts, switches between `EntryTableView` and sliced grouped `ListView` (`GroupedInitialSeedCount=3`, `GroupedSliceSize=3`), paints theme-aware alternating row tints on grouped rows (`ApplyGroupedRowBackground`), reconciles selections (`SelectionRules`), and exposes `SelectEntriesForAutomationAsync`.
  - **Callers**: `HackFileManagerView.xaml.cs`, `HackFileManagerView.Tree.cs`, `UiAutomationCommands.Workflows`.
  - **Callees**: `HackFileManagerViewModel`, `EntryTableView`, `EntryListGrouping`, `ColumnRules`, `SelectionRules`, `PathCopyRules`, `SuppressionCounter`, `EntryRowKeys`, `UIStorage`, `UiDispatcher`, `CtsHelper`.

- **Name**: [Src/HackPDM/FileManager/HackFileManagerView.Layout.cs](Src/HackPDM/FileManager/HackFileManagerView.Layout.cs) (`HackFileManagerView` partial)
  - **Purpose**: Manages File Manager workspace pane docking, splitter resizing, preset switching, and pointer-driven drag-to-dock overlays (`PaneDragThresholdPx = 6.0`).
  - **Responsibilities**: Rebuilds Grid definitions from `UIStorage.WorkspaceLayout` using `LayoutRules`, drives `PaneSplitter` drags, hit-tests `DockDropOverlay` zones after the 6px drag threshold, toggles hidden panes (allowing preview visibility / PiP awareness), and schedules debounced layout saves.
  - **Callers**: `HackFileManagerView.xaml.cs`.
  - **Callees**: `LayoutRules`, `WorkspaceLayoutSettings`, `UIStorage`, `PaneSplitter`, `HackFileManagerViewModel.SetInspectorVisibility`.

- **Name**: [Src/HackPDM/FileManager/HackFileManagerViewModel.cs](Src/HackPDM/FileManager/HackFileManagerViewModel.cs) (`HackFileManagerViewModel : OperationViewModel`)
  - **Purpose**: Core state container and lifecycle coordinator for shallow/lazy tree loading, on-demand full-tree filter loading, sliced entry/changes rendering, sorting/grouping, and `FileManagerState` persistence.
  - **Responsibilities**: Manages `ObservableProperty` loading/filter/grouping/phased-load flags, `RangeObservableCollection`s (`Entries`, `FlatEntries`, `LocalChanges`, `RemoteChanges`), debounced `UIStorage` save timer, `TreeLoaded`/`LocateRequested` events, `LoadDirectoryTreeAsync` (`LoadRootLayerAsync`), `LoadDirectoryLayerAsync`, `EnsureDirectoryPathLoadedAsync`, `EnsureFullTreeForFilterAsync`, `LoadEntriesAsync`, `EnsureChangesListsPopulatedAsync`, `SyncFlatEntriesSlicedAsync`, and `BuildTreePlanAsync`.
  - **Callers**: `HackFileManagerView.*`, `AppComposition.CreateFileManager()`, `UiAutomationCommands.Workflows`.
  - **Callees**: `FileManagerState`, `IPdmWorkflowService`, `IEntryFileService`, `IQueryEntryDetails`, `IQueryTree`, `IQueryEntryList`, `ILocalFileWatcher`, `IFilePickerService`, `EntryDetailStore`, `MutationEpoch`, `SuppressionCounter`, `TreeRules`, `EntryListRules`, `ActionRules`, `UIStorage`, `HackLogger`.

- **Name**: [Src/HackPDM/FileManager/HackFileManagerViewModel.Commands.cs](Src/HackPDM/FileManager/HackFileManagerViewModel.Commands.cs) (`HackFileManagerViewModel` partial)
  - **Purpose**: Implements all File Manager PDM toolbar, folder, entry, path-copy, and version-history `RelayCommand`s with confirmation prompts and `IPdmOperationLock` serialization.
  - **Responsibilities**: Executes directory and entry `GetLatest`, `Checkout`, `UndoCheckout` (via `PlanCheckoutAsync` + revert prompt), `Commit` (SolidWorks/CAD scan + prompt), `LocalDelete`, `LogicalDelete` (entries & directories), `Restore` (entries & directories), `PermanentDelete` (entries & directories), `CopySelectedRelativePath`/`CopySelectedAbsolutePath` (`PathCopyRules`), `ResumeSavedDownload`/`ClearSavedDownload`, `Open`, `Show in Dependency Graph`, and version history download/open/move actions gated by `ActionRules`.
  - **Callers**: `HackFileManagerView.xaml`, `UiAutomationCommands.Workflows`.
  - **Callees**: `IPdmWorkflowService`, `IEntryFileService`, `ILocalFileWatcher`, `IDialogService`, `IOperationReporter`, `ActionRules`, `EntryActionRules`, `PathCopyRules`, `FileManagerState`, `OdooDefaults`, `ClipboardHelper`, `HackLogger`.

- **Name**: [Src/HackPDM/FileManager/HackFileManagerViewModel.Inspector.cs](Src/HackPDM/FileManager/HackFileManagerViewModel.Inspector.cs) (`HackFileManagerViewModel` partial)
  - **Purpose**: Manages visibility-aware lazy detail-tab loading (`EntryDetailStore`), image preview fetching, and custom preview image upload.
  - **Responsibilities**: Skips detail/preview RPCs while both panes are hidden (`SetInspectorVisibility`, loading lazily when shown or PiP is active); loads active detail tabs via `EntryDetailStore` (`ShowEntryDetailsAsync`, `LoadSelectedDetailTabAsync`); fetches/cancels version/local previews (`PreviewVersionAsync`); validates file size (`<= 4 MiB`) and uploads previews via `IQueryEntryDetails.UploadPreviewImageAsync`.
  - **Callers**: `HackFileManagerView.xaml.cs`, `HackFileManagerView.Layout.cs`, `HackFileManagerViewModel.cs`.
  - **Callees**: `EntryDetailStore`, `IQueryEntryDetails`, `IDialogService`, `IOperationReporter`, `IFilePickerService`, `CtsHelper`, `HackLogger`.

- **Name**: [Src/HackPDM/FileManager/HackFileManagerViewModel.Watcher.cs](Src/HackPDM/FileManager/HackFileManagerViewModel.Watcher.cs) (`HackFileManagerViewModel` partial, `LiveBatchUpdate`)
  - **Purpose**: Coalesces live `LocalFileWatcher` notifications and applies incremental tree/entry-list/badge updates without full reloads.
  - **Responsibilities**: Classifies batches via `WatcherRules`, refreshes affected current-folder `EntryRow`s via `IQueryEntryList.RefreshRowAsync`, updates `DirectoryNode` local flags, emits folder badge events, and falls back to ancestor folders when an open local folder is deleted.
  - **Callers**: `HackFileManagerViewModel.cs`, `FileManagerState.LocalFilesChanged`.
  - **Callees**: `WatcherRules`, `EntryListRules`, `IQueryEntryList`, `FileManagerState`, `PwaPaths`, `UiDispatcher`.

- **Name**: [Src/HackPDM/FileManager/CollectionBatchCoordinator.cs](Src/HackPDM/FileManager/CollectionBatchCoordinator.cs) (`MutationEpoch`, `SuppressionCounter`)
  - **Purpose**: Pure-BCL thread-safe batch coordination helpers linked directly into `HackPDM.Tests` under `LinkedRules\`.
  - **Responsibilities**: `MutationEpoch` provides a monotonic epoch counter to supersede stale in-flight sliced collection writes; `SuppressionCounter` replaces boolean suppression flags with a reference-counted depth counter firing `onActiveChanged` strictly on `0 -> 1` / `1 -> 0` transitions outside its state lock.
  - **Callers**: `HackFileManagerViewModel.cs`, `HackFileManagerView.EntryList.cs`, `CollectionBatchCoordinatorTests`.
  - **Callees**: BCL (`System.Threading.Lock`, `Interlocked`, `Volatile`).

- **Name**: Pure-C# File Manager Policy/Rules Modules (`Src/HackPDM/FileManager/*Rules.cs`)

| Name | Types | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- | :--- |
| [Src/HackPDM/FileManager/ActionRules.cs](Src/HackPDM/FileManager/ActionRules.cs) | `PromptSpec`, `ActionRules` | Authorization & confirmation-prompt policy facade | Delegates action-eligibility gates across selected directory/entries to `EntryActionRules` and builds revert/delete confirmation prompt specs | `HackFileManagerViewModel.Commands.cs` | `EntryActionRules`, `DirectoryRef`, `EntryRow`, `FileStatus`, `PathCopyRules`, `OdooDefaults` |
| [Src/HackPDM/FileManager/ColumnRules.cs](Src/HackPDM/FileManager/ColumnRules.cs) | `ResolvedColumnSpec`, `ColumnRules` | Entry table column layout clamping & defaults | Resolves default headers, clamped widths (`MinWidth=24`), visibility, sort-member fallback, and `OdooEntryColumnID` updates | `HackFileManagerView.EntryList.cs` | `OdooEntryColumnID` (`UiSettings`), `EntryRowKeys` |
| [Src/HackPDM/FileManager/EntryListRules.cs](Src/HackPDM/FileManager/EntryListRules.cs) | `EntryLabelsSnapshot`, `PreparedEntriesPresentation`, `EntryListRules`, `SafeComparableComparer` | Entry list formatting, sorting & change partitioning | Formats status/count labels, sorts rows null/case-insensitively, partitions `LocalPending`/`RemotePending` changes, restores selection | `HackFileManagerViewModel.cs`, `HackFileManagerViewModel.Watcher.cs` | `EntryListResult`, `EntryRow`, `EntryRowKeys`, `FileStatus`, `Converters` |
| [Src/HackPDM/FileManager/FolderBadgeRules.cs](Src/HackPDM/FileManager/FolderBadgeRules.cs) | `FolderBadgeRules` | Transient folder-change badge visuals | Maps `LocalChangeKind` to `( + )`, `( . )`, `( - )` glyphs, accessible titles, and theme color roles | `HackFileManagerView.Tree.cs` | `LocalChangeKind` |
| [Src/HackPDM/FileManager/LayoutRules.cs](Src/HackPDM/FileManager/LayoutRules.cs) | `LayoutRules` | Workspace pane sizing & dock-zone mutation rules | Clamps pane dimensions (`Folders` 190–520, `Details`, `Preview`), computes splitter deltas, and mutates `WorkspaceLayoutSettings` for drop zones | `HackFileManagerView.Layout.cs` | `WorkspaceLayoutSettings`, `WorkspaceLayoutPreset` |
| [Src/HackPDM/FileManager/PathCopyRules.cs](Src/HackPDM/FileManager/PathCopyRules.cs) | `PathCopyRules` | Relative/breadcrumb & absolute vault path facade | Forwards relative (`\`-separated) and local filesystem absolute path resolution to Core's `PathCopyPolicy` | `HackFileManagerView.xaml.cs`, `HackFileManagerView.EntryList.cs`, `HackFileManagerViewModel.Commands.cs`, `ActionRules` | `PathCopyPolicy`, `EntryRow`, `PwaPaths`, `LocalFileWriter` |
| [Src/HackPDM/FileManager/SelectionRules.cs](Src/HackPDM/FileManager/SelectionRules.cs) | `IndexRange`, `SelectionRules` | Contiguous selection range & group expansion planner | Computes contiguous index ranges, reconciles row selections across refreshes, and identifies collapsed groups needing expansion | `HackFileManagerView.EntryList.cs` | `EntryRow` |
| [Src/HackPDM/FileManager/TreeRules.cs](Src/HackPDM/FileManager/TreeRules.cs) | `PlannedFolderOrigin`, `TreePlanNode`, `TreeRules` | Filtered directory tree & origin projection | Projects `DirectoryNode` hierarchies and child layers (`BuildChildrenPlan`, `HasSubfoldersHint`) into `TreePlanNode` preserving expansion state and formats Synced/Local/Remote origin display | `HackFileManagerViewModel.cs`, `HackFileManagerView.Tree.cs`, `DependencyGraphView.xaml.cs` | `DirectoryNode`, `FolderOriginKind`, `PwaPaths` |
| [Src/HackPDM/FileManager/WatcherRules.cs](Src/HackPDM/FileManager/WatcherRules.cs) | `ClassifiedWatcherBatch`, `WatcherRules` | Filesystem watcher batch classifier | Merges bursts (`LocalChangeBatcher.Merge`), updates `DirectoryNode` local flags, separates file vs directory events, resolves ancestor fallback | `HackFileManagerViewModel.Watcher.cs` | `LocalFileChange`, `LocalChangeBatcher`, `DirectoryNode`, `EntryRow`, `PwaPaths` |

### 3.4 Login & Updates (`Src/HackPDM/Login/`)

- **Name**: [Src/HackPDM/Login/ProfileManagerView.xaml](Src/HackPDM/Login/ProfileManagerView.xaml) & [Src/HackPDM/Login/ProfileManagerView.xaml.cs](Src/HackPDM/Login/ProfileManagerView.xaml.cs) (`ProfileManagerView : Page`)
  - **Purpose**: Startup and authentication view displaying the active profile badge, cancellable busy card, connection diagnostics, message log, and login/profile actions.
  - **Responsibilities**: Renders Active Profile card with `Sign Out`, dynamic `ResultBanner`, busy `ProgressBar` with `Cancel` button (`CancelOperationCommand`), filterable `StatusMessages` `EntryTableView`, `Configurations…`, `Test Connection`, `Odoo Login`, and JSON Profile menu (`Load`, `Save w/ or w/o password`, `Create Template`).
  - **Callers**: `HomeView` (`NavigatePageMenu.ProfileManager`), `NotLoggedInView`.
  - **Callees**: `AppComposition.CreateProfileManager()`, `ProfileManagerViewModel`, `EntryTableView`, `HackControls.xaml`.

- **Name**: [Src/HackPDM/Login/ProfileManagerViewModel.cs](Src/HackPDM/Login/ProfileManagerViewModel.cs) (`ProfileManagerViewModel : OperationLockedViewModelBase`)
  - **Purpose**: Orchestrates cancellable connection testing, Odoo authentication, automatic client-update enforcement, keychain degradation warnings, profile JSON import/export, and status message buffering.
  - **Responsibilities**: Subscribes to `LoginSession` and `IPdmOperationLock`; surfaces `CrossPlatformCredentialManager.IsDegraded` / `DegradedWarning` notices; runs `TestConnectionCommand` (endpoint policy → DNS → TCP → `common.version`), `LoginCommand` (`OdooDefaults` → `HackUpdater.EnsureUpdatedAsync` → navigate `HackFileManager`), `CancelOperationCommand` (cancels active `_operationCts`), `LogoutCommand`, `OpenSettingsCommand`, `LoadProfileCommand`/`SaveProfile*`, and status table filtering.
  - **Callers**: `ProfileManagerView`, `AppComposition.CreateProfileManager()`, `UiAutomationCommands.Workflows`.
  - **Callees**: `LoginSession`, `CrossPlatformCredentialManager`, `IDialogService`, `INavigationService`, `IFilePickerService`, `ProfileStore`, `ProfileStatusRules`, `HackUpdater`, `OdooDefaults`, `OdooConnection`, `OdooRpc`, `OdooEndpoint`, `SearchOdooViewModel`, `AppComposition.Settings`.

- **Name**: [Src/HackPDM/Login/ProfileStatusRules.cs](Src/HackPDM/Login/ProfileStatusRules.cs) (`ProfileStatusRules`)
  - **Purpose**: Client facade over Core's `ProfileStatusPolicy` for filtering, counting, area extraction, and formatting `ProfileManagerViewModel` status logs.
  - **Responsibilities**: Delegates ring-buffer capping, `StatusCounts`, category/level filtering, and summary formatting to `ProfileStatusPolicy`.
  - **Callers**: `ProfileManagerViewModel`.
  - **Callees**: `ProfileStatusPolicy`, `BasicStatusMessage`, `StatusMessage`.

- **Name**: [Src/HackPDM/Login/HackUpdater.cs](Src/HackPDM/Login/HackUpdater.cs) & [Src/HackPDM/Login/UpdateRules.cs](Src/HackPDM/Login/UpdateRules.cs) (`HackUpdater`, `UpdateRules`)
  - **Purpose**: Evaluates server `client_version` / Schema-1 `client_releases_json` or GitHub-published client updates with SHA-256 verification and platform-specific installer launch or archive folder handoff.
  - **Responsibilities**: `UpdateRules` delegates URL/extension validation, `UpdateDownloadAction` selection, prompt/error formatting, and manifest+legacy `ResolveServerUpdateInfo` evaluation to Core's `UpdateHandoffPolicy`; `HackUpdater` prompts via `IDialogService`, downloads/verifies via `ClientUpdate.DownloadInstallerAsync`, calls `HackApp.PrepareForUpdateExitAsync()`, launches Inno Setup `.exe` (`/CLOSEAPPLICATIONS`) on Windows (calling `HackApp.AbortUpdateExit()` on launch failure and `HackApp.CompleteUpdateExitAsync()` after launch), or opens the download folder via `ShellLauncher.OpenFolder` on Unix.
  - **Callers**: `ProfileManagerViewModel`, `AboutUpdatesViewModel`, `NotLoggedInView`.
  - **Callees**: `UpdateHandoffPolicy`, `ClientUpdate`, `UpdateInfo`, `OdooDefaults`, `IDialogService`, `HackApp.PrepareForUpdateExitAsync`, `HackApp.AbortUpdateExit`, `HackApp.CompleteUpdateExitAsync`, `ShellLauncher`, `Process.Start`, `HackLogger`.

### 3.5 Search (`Src/HackPDM/Search/`)

- **Name**: [Src/HackPDM/Search/SearchOdooView.xaml](Src/HackPDM/Search/SearchOdooView.xaml) & [Src/HackPDM/Search/SearchOdooView.xaml.cs](Src/HackPDM/Search/SearchOdooView.xaml.cs) (`SearchOdooView : Page, IDockablePanel`)
  - **Purpose**: Dockable, minimal-collapsible, or detachable search workspace supporting filename/scope queries, multi-rule property filters, and quick vault file actions.
  - **Responsibilities**: Provides full mode (query builder, `Max Results`, `Checked Out to Me`/`Local Only`/`Deleted on Server`, responsive Property Filter Builder, `Active Rules` & `Results` `EntryTableView`s w/ context menu) and minimal bar mode (`MiniBarPanel`); auto-focuses the active search box on open/`Ctrl+F`/mode change; handles Enter/Escape shortcuts (`PageHelpers.ExecuteOnEnterAsync`).
  - **Callers**: `DialogService` (docked in `HomeView.DockedSearchDrawer` or floating window).
  - **Callees**: `AppComposition.SearchOdoo`, `SearchOdooViewModel`, `AppComposition.Dialogs`, `AppComposition.EntryFiles`, `AppComposition.LocateInFileManagerAsync`, `EntryTableView`, `PageHelpers`.

- **Name**: [Src/HackPDM/Search/SearchOdooViewModel.cs](Src/HackPDM/Search/SearchOdooViewModel.cs) (`SearchOdooViewModel : OperationViewModel`, `ActionAlert`)
  - **Purpose**: Holds search criteria, property rules, operator lists, and search results, executing superseding vault searches and checkout/open actions.
  - **Responsibilities**: Owns `NameFilter`, `MaxResults`, `SelectedNameOp`, scope flags, property filter builder state, `SearchResults`, and commands (`AddProperty`, `RemoveProperty`, `Search` with `AllowConcurrentExecutions = true` + `_searchCts` superseding, `Clear`, `Checkout`, `CheckoutAndOpen`, `UndoCheckout`); lazily loads `HpProperty` definitions via `IQuerySearch`.
  - **Callers**: `SearchOdooView`, `AppComposition.SearchOdoo`, `ProfileManagerViewModel`, `OdooSettingsViewModel`, `UiAutomationCommands`.
  - **Callees**: `IQuerySearch`, `IPdmWorkflowService`, `IEntryFileService`, `IDialogService`, `IOperationReporter`, `SearchRules`, `EntryActionRules`, `HpProperty`, `CtsHelper`.

- **Name**: [Src/HackPDM/Search/SearchRules.cs](Src/HackPDM/Search/SearchRules.cs) (`SearchRules`)
  - **Purpose**: Client facade over Core's `SearchPolicy` for query validation and `EntrySearchQuery` building.
  - **Responsibilities**: Exposes operator lists and delegates `MaxResults`, typed property validation, `CanSearch`, and `EntrySearchQuery` construction to `SearchPolicy`.
  - **Callers**: `SearchOdooViewModel`.
  - **Callees**: `SearchPolicy`, `EntrySearchQuery`, `Operators`, `PropertyType`, `HpProperty`.

### 3.6 Dependency Graph UI (`Src/HackPDM/Graph/`)

- **Name**: [Src/HackPDM/Graph/DependencyGraphView.xaml](Src/HackPDM/Graph/DependencyGraphView.xaml) & [Src/HackPDM/Graph/DependencyGraphView.xaml.cs](Src/HackPDM/Graph/DependencyGraphView.xaml.cs) (`DependencyGraphView : Page`)
  - **Purpose**: Interactive assembly/part dependency graph workspace combining a lazy-expanding `FolderTreeView`/file picker, virtualized zoomable `NodeGraphView` canvas, and reusable `EntryDetailTabs` 5-tab inspector.
  - **Responsibilities**: Hosts header toolbar (`Folders`/`Files` toggles, `Refresh` `F5`), searchable `FolderTreeView` (with lazy `LoadDirectoryLayerAsync` on expand) & multi-select `EntryList`, center canvas (direction chips, zoom controls, `Limits` flyout with Reset, `Clear` path-focus pill, `NodeGraphView` w/ context menu), and bottom `DetailsPanel` (thumbnail via `PreviewImageLoader`, `Graph around it`, `Show in file manager`, `EntryDetailTabs`).
  - **Callers**: `HomeView` (`NavigatePageMenu.DependencyGraph`), `HackFileManagerViewModel.Commands.cs` (`ShowSelectedInGraph`).
  - **Callees**: `DependencyGraphViewModel`, `NodeGraphView`, `GraphViewRules`, `FolderTreeView`, `EntryDetailTabs`, `AppComposition.EntryDetails`, `AppComposition.LocateInFileManagerAsync`, `AppComposition.Theme`, `DirectoryTreeBuilder`, `PreviewImageLoader`, `ClipboardHelper`.

- **Name**: [Src/HackPDM/Graph/DependencyGraphViewModel.cs](Src/HackPDM/Graph/DependencyGraphViewModel.cs) (`GraphEntryItem`, `GraphDetailTab`, `DependencyGraphViewModel : ObservableObject, IDisposable`, `OpSlot`)
  - **Purpose**: Manages shallow/lazy graph tree & file data, background `DependencyGraphLoader` expansion, direction/depth/breadth filtering, layout calculation, and memoized selected-node detail loading (`EntryDetailStore`).
  - **Responsibilities**: Loads `DirectoryNode` root/child layers (`QueryTree.LoadRootLayerAsync` / `LoadChildrenLayerAsync`) sharing `FileManagerState.Tree` + folder `HpEntry` lists; loads `DependencyGraph` via `DependencyGraphLoader.LoadAsync`; filters & lays out graph via `GraphFilter` and `GraphLayout`; tracks path-isolation focus and `EntryDetailStore` collections; consumes `FileManagerState.TakePendingGraphRoots()`.
  - **Callers**: `DependencyGraphView`.
  - **Callees**: `QueryTree`, `IQueryEntryDetails`, `EntryDetailStore`, `FileManagerState`, `DependencyGraphLoader`, `GraphFilter`, `GraphLayout`, `GraphViewRules`, `HpDirectory.GetEntriesAsync`, `HackLogger`.

- **Name**: [Src/HackPDM/Graph/GraphViewRules.cs](Src/HackPDM/Graph/GraphViewRules.cs) (`GraphThemeTransitionKind`, `GraphThemeTransition`, `FocusNodePlan`, `GraphViewRules`)
  - **Purpose**: Pure-C# theme transition, formatting, and path-isolation helpers for the Dependency Graph UI.
  - **Responsibilities**: Classifies theme change impact (`GraphThemeTransitionKind`), maps `GraphDirection`, formats node counts and detail subtitles, and computes `FocusNodePlan` (`ComputePathNodeIds`).
  - **Callers**: `DependencyGraphViewModel`, `DependencyGraphView`.
  - **Callees**: `EntryActionRules`, `DependencyGraph`, `GraphDirection`, `GraphTheme`, `GraphThemes`.

- **Name**: [Src/HackPDM/Graph/NodeGraphView.cs](Src/HackPDM/Graph/NodeGraphView.cs) (`NodeGraphView : Grid`, `NodeVisual`, `LinkVisual`)
  - **Purpose**: High-performance custom pan/zoom interactive DAG canvas with background `LinkRaster` rasterization, virtualized node boxes, and overview LoD rendering.
  - **Responsibilities**: Tracks `PanX`/`PanY`/`Zoom` (`0.1`–`4.0`); uses `LinkRaster` + `WriteableBitmap` off-thread for grid dots, cubic Bezier edges, and viewport-culled overview thumbnails above `MaxDetailedNodes`; debounces `UpdateLitLinks()` (`RasterDebounceMs = 40`) inside `RenderLinksAsync`; virtualizes node boxes inside viewport bounds; handles pointer pan/drag/hover/double-click/wheel zoom, focus dimming, context menus, and `ZoomToFit`/`ZoomToNode`/`ZoomBy`.
  - **Callers**: `DependencyGraphView`.
  - **Callees**: `GraphLayout`, `GraphLayoutModels`, `LinkRaster`, `GraphTheme`, `GraphThemes`, `WriteableBitmap`, `HackLogger`.

### 3.7 Settings (`Src/HackPDM/Settings/`)

- **Name**: [Src/HackPDM/Settings/ApplicationSettingsView.xaml](Src/HackPDM/Settings/ApplicationSettingsView.xaml) & [Src/HackPDM/Settings/ApplicationSettingsView.xaml.cs](Src/HackPDM/Settings/ApplicationSettingsView.xaml.cs) (`ApplicationSettingsView : Page`)
  - **Purpose**: Tabbed preferences hub hosting Theme, Status, Accessibility, and About & Updates sections.
  - **Responsibilities**: Hosts `SettingsSections` (`TabView`) and `SectionFrame` embedding `ThemeEditorView`, `StatusSettingsView`, `AccessibilitySettingsView`, and `AboutUpdatesView`, refreshing `StatusSettingsView` when opened.
  - **Callers**: `HomeView` (`NavigatePageMenu.Settings`).
  - **Callees**: `ThemeEditorView`, `StatusSettingsView`, `AccessibilitySettingsView`, `AboutUpdatesView`.

- **Name**: [Src/HackPDM/Settings/AccessibilitySettingsView.xaml](Src/HackPDM/Settings/AccessibilitySettingsView.xaml) & [Src/HackPDM/Settings/AccessibilitySettingsView.xaml.cs](Src/HackPDM/Settings/AccessibilitySettingsView.xaml.cs) (`AccessibilitySettingsView : Page`)
  - **Purpose**: Provides live UI controls for typeface (`Inter`, `Barlow`, `Open Sans`, `Segoe UI`, `IBM Plex Sans`), text-size presets, fine-grained sliders (`ListFontSize`, `ChromeFontSize`, `RowHeightOverride`, `TreeRowHeight`, `CellPadX`, `Tracking`), high-contrast text, and comfortable row spacing.
  - **Responsibilities**: Binds font combo, text-size radio buttons, tuning sliders, `HighContrastToggle`, and `RowSpacingToggle` to `AccessibilityService` and `ThemeService`.
  - **Callers**: `ApplicationSettingsView` (`AccessibilityTab`).
  - **Callees**: `AccessibilityService`, `AccessibilitySettings`, `AppComposition.Theme`, `UIStorage`.

- **Name**: [Src/HackPDM/Settings/AboutUpdatesView.xaml](Src/HackPDM/Settings/AboutUpdatesView.xaml), [Src/HackPDM/Settings/AboutUpdatesView.xaml.cs](Src/HackPDM/Settings/AboutUpdatesView.xaml.cs) & [Src/HackPDM/Settings/AboutUpdatesViewModel.cs](Src/HackPDM/Settings/AboutUpdatesViewModel.cs) (`AboutUpdatesView : Page`, `AboutUpdatesViewModel : ObservableObject, IDisposable`)
  - **Purpose**: Displays client build/runtime/license metadata, logs/documentation links, redacted diagnostics bundle export, and manual update checking/installation.
  - **Responsibilities**: Displays `ClientVersion`, `RuntimeInfo`, server update policy, `Check for Updates`, `Download & Install`, `ExportDiagnosticsCommand` (off-thread `DiagnosticsBundleExporter.ExportAsync`), `Release Notes`, `Open Logs Folder`, and `Project Documentation`; refreshes on `Session` version checks.
  - **Callers**: `ApplicationSettingsView` (`AboutTab`).
  - **Callees**: `HackUpdater`, `ClientUpdate`, `DiagnosticsBundleExporter`, `AppComposition.Session`, `AppComposition.Dialogs`, `ShellLauncher`, `HackLogger.LogDirectory`.

- **Name**: [Src/HackPDM/Settings/ConfigurationView.xaml](Src/HackPDM/Settings/ConfigurationView.xaml) & [Src/HackPDM/Settings/ConfigurationView.xaml.cs](Src/HackPDM/Settings/ConfigurationView.xaml.cs) (`ConfigurationView : Page`)
  - **Purpose**: Settings container stacking the Odoo Connection (`OdooSettingsView`) and Local Folders (`HackSettingsView`) cards.
  - **Callers**: `HomeView` (`NavigatePageMenu.Configuration`), `NotLoggedInView`, `ProfileManagerViewModel`.
  - **Callees**: `OdooSettingsView`, `HackSettingsView`.

- **Name**: [Src/HackPDM/Settings/OdooSettingsView.xaml](Src/HackPDM/Settings/OdooSettingsView.xaml), [Src/HackPDM/Settings/OdooSettingsView.xaml.cs](Src/HackPDM/Settings/OdooSettingsView.xaml.cs), [Src/HackPDM/Settings/OdooSettingsViewModel.cs](Src/HackPDM/Settings/OdooSettingsViewModel.cs) & [Src/HackPDM/Settings/OdooSettingsRules.cs](Src/HackPDM/Settings/OdooSettingsRules.cs)
  - **Purpose**: Manages Odoo server address, port, HTTPS toggle, database, user login, and password/API key configuration guarded by `IPdmOperationLock`.
  - **Responsibilities**: View/ViewModel (`OperationLockedViewModelBase`) binds endpoint and credential fields (`PasswordBox` synced cleanly without cursor jump); `OdooSettingsRules` forwards endpoint validation/normalization, plain-HTTP confirmation, and credential save/delete planning to Core's `OdooSettingsPolicy`, persists credentials via `OdooDefaults.SaveCredentials()`, and notifies `ProfileManagerViewModel` / `SearchOdooViewModel`.
  - **Callers**: `ConfigurationView`.
  - **Callees**: `AppComposition.CreateOdooSettings()`, `AppComposition.Dialogs`, `OdooSettingsPolicy`, `OdooDefaults`, `OdooEndpoint`, `UIStorage`, `ProfileManagerViewModel`.

- **Name**: [Src/HackPDM/Settings/HackSettingsView.xaml](Src/HackPDM/Settings/HackSettingsView.xaml), [Src/HackPDM/Settings/HackSettingsView.xaml.cs](Src/HackPDM/Settings/HackSettingsView.xaml.cs), [Src/HackPDM/Settings/HackSettingsViewModel.cs](Src/HackPDM/Settings/HackSettingsViewModel.cs) & [Src/HackPDM/Settings/HackSettingsRules.cs](Src/HackPDM/Settings/HackSettingsRules.cs)
  - **Purpose**: Configures the local workspace vault (`PWA`) folder and temporary preview/download folder with validation against nested/overlapping paths.
  - **Responsibilities**: View/ViewModel (`OperationLockedViewModelBase`) binds paths, opens folder pickers, saves settings, and calls `AppComposition.OnVaultPathChangedAsync` on PWA change; `HackSettingsRules` delegates path validation, symlink-aware normalization, overlap blocking, and vault-change comparison to Core's `HackSettingsPolicy`.
  - **Callers**: `ConfigurationView`.
  - **Callees**: `AppComposition.CreateHackSettings()`, `AppComposition.Dialogs`, `AppComposition.FilePickers`, `AppComposition.OnVaultPathChangedAsync`, `HackSettingsPolicy`, `HackDefaults`, `UIStorage`.

- **Name**: [Src/HackPDM/Settings/OdooFileTypeManagerView.xaml](Src/HackPDM/Settings/OdooFileTypeManagerView.xaml), [Src/HackPDM/Settings/OdooFileTypeManagerView.xaml.cs](Src/HackPDM/Settings/OdooFileTypeManagerView.xaml.cs), [Src/HackPDM/Settings/OdooFileTypeManagerViewModel.cs](Src/HackPDM/Settings/OdooFileTypeManagerViewModel.cs) & [Src/HackPDM/Settings/OdooFileTypeRules.cs](Src/HackPDM/Settings/OdooFileTypeRules.cs)
  - **Purpose**: Secondary tool window displaying read-only server-configured `hp.type` file types and `hp.entry.name.filter` exclusion rules.
  - **Responsibilities**: Loads `OdooLookupCache` entries, debounces (120ms) search filtering via `OdooFileTypeRules` (`OdooSessionEpoch`), binds `FilteredTypes` & `FilteredFilters` `EntryTableView`s, and closes on `Escape`.
  - **Callers**: `HackFileManagerView`.
  - **Callees**: `OdooLookupCache`, `WindowHelper.CloseWindowAsync`, `EntryTableView`, `HpType`, `HpEntryNameFilter`.

- **Name**: [Src/HackPDM/Settings/StatusSettingsView.xaml](Src/HackPDM/Settings/StatusSettingsView.xaml), [Src/HackPDM/Settings/StatusSettingsView.xaml.cs](Src/HackPDM/Settings/StatusSettingsView.xaml.cs) & [Src/HackPDM/Settings/StatusSettingsViewModel.cs](Src/HackPDM/Settings/StatusSettingsViewModel.cs)
  - **Purpose**: Configures Status Log retention limits, auto-close preference, download resume persistence, and clears saved download state or status logs.
  - **Responsibilities**: `OperationLockedViewModelBase` editing `LogHistoryLimit` (10–1,000,000), `AutoCloseAfterSuccess`, `PersistDownloadState`; invokes `ClearSavedDownloadCommand`, `ClearStatusLogsCommand`, and `SaveCommand` updating `AppComposition.StatusLog`.
  - **Callers**: `ApplicationSettingsView` (`StatusTab`), `StatusDialogView`.
  - **Callees**: `AppComposition.CreateStatusSettings()`, `AppComposition.StatusLog`, `AppComposition.Dialogs`, `AppComposition.Workflow`, `UIStorage`.

### 3.8 Status & Progress (`Src/HackPDM/Status/`)

- **Name**: [Src/HackPDM/Status/StatusDialogView.xaml](Src/HackPDM/Status/StatusDialogView.xaml) & [Src/HackPDM/Status/StatusDialogView.xaml.cs](Src/HackPDM/Status/StatusDialogView.xaml.cs) (`StatusDialogView : Page, IDockablePanel`, `CategoryMeta`)
  - **Purpose**: Dockable/detachable live PDM operation console showing resumable downloads, `x:Load`-deferred 3-pane logs, byte/file counters, ETA, pause/cancel controls, and minimal status-strip hover popups.
  - **Responsibilities**: Defers `FullStatusRoot` via `x:Load="{x:Bind IsFullMode, Mode=OneWay}"` so minimal mode skips instantiating the 3 `EntryTableView` log tables until expanded (`WireFullStatusIfLoaded`); full mode renders Resumable Download banner, `Operations` / `Info` / `Warnings & Errors` panes, `ProgressBar` + throughput/ETA chips, `Auto-close`, `Pause`/`Resume`, `Cancel`, `Logs Folder`, `Copy Diagnostics`, `Configure Settings`, `Minimal`, `Dock`/`Detach`, and `Close`; Minimal strip (`MinimalStatusRoot`) renders clickable hover pills opening a floating `HoverCard` in `HomeView`'s `ShellOverlayCanvas` (when docked) or `StatusHoverPopup` (when detached).
  - **Callers**: `DialogService` (docked in `HomeView.DockedStatusDrawer` or floating window).
  - **Callees**: `AppComposition.StatusLog`, `StatusDialogViewModel`, `HomeView.ShowOverlay`/`HideOverlay`, `PopupPositioner`, `AppComposition.Dialogs`, `ShellLauncher.OpenFolder`, `ClipboardHelper`, `HackLogger`.

- **Name**: [Src/HackPDM/Status/StatusDialogViewModel.cs](Src/HackPDM/Status/StatusDialogViewModel.cs) (`StatusDialogViewModel : OperationLockedViewModelBase`, `DebouncedSetting<T>`)
  - **Purpose**: Aggregates streamed operation logs (`LogDrainBuffer`) and progress/throughput metrics (`TransferProgressModel`) with pause/cancel/diagnostics/auto-close controls.
  - **Responsibilities**: Routes live `StatusMessage` logs into `ObservableRingBuffer<BasicStatusMessage>` collections, drains incrementally on the UI dispatcher and in a single pass on completion (`FlushPendingLogsCore(drainAllPriority: true)`), computes ETA/throughput via `TransferProgressModel`, manages `OperationCts` & `OperationPauseController`, exports redacted diagnostics (`HackLogger`), handles resumable download actions, and raises `OperationCompleted`.
  - **Callers**: `AppComposition.StatusLog`, `StatusDialogView`, `StatusWindowReporter`, `StatusSettingsViewModel`, `HackFileManagerViewModel`, `UiAutomationCommands`.
  - **Callees**: `LogDrainBuffer`, `TransferProgressModel`, `IPdmWorkflowService`, `ObservableRingBuffer<T>`, `OperationPauseController`, `LogRedactor`, `UIStorage`, `HackLogger`, `UiDispatcher`.

- **Name**: [Src/HackPDM/Status/StatusWindowReporter.cs](Src/HackPDM/Status/StatusWindowReporter.cs) (`StatusWindowReporter : IOperationReporter`, `OperationScope`, `OperationState`)
  - **Purpose**: Implements Core's `IOperationReporter` to bridge background PDM progress/logs/dialogs to the UI status drawer and message boxes.
  - **Responsibilities**: Streams `StatusMessage` logs, manages `BeginOperation()` / `BeginTrackingScope()` / `Complete()` / `SetTotal` / `SetProcessed` / `Advance` / `AddDownloadedBytes` / `AddUploadedBytes` / `PauseController` / `ShowWindow` / `NotifyAsync` / `ConfirmAsync`, and supports silent cancellation (`CancelSilent`).
  - **Callers**: `AppComposition.Reporter`, `PdmWorkflowService`, `EntryFileService`, `HackFileManagerViewModel.*`, `SearchOdooViewModel`.
  - **Callees**: `StatusDialogViewModel`, `IDialogService`, `HackLogger`.

- **Name**: [Src/HackPDM/Status/LogDrainBuffer.cs](Src/HackPDM/Status/LogDrainBuffer.cs) (`LogDrainBatch`, `LogDrainBuffer`)
  - **Purpose**: Thread-safe coalescing log buffer decoupling high-rate background logs from bounded UI collection drains.
  - **Responsibilities**: Queues log items, caps incremental UI drain ticks (`IncrementalBatchCap`), and supports single-pass completion drain (`drainAllPriority: true`) enforcing `MaxHistory`.
  - **Callers**: `StatusDialogViewModel`.
  - **Callees**: `BasicStatusMessage`, `StatusMessage`.

- **Name**: [Src/HackPDM/Status/TransferProgressModel.cs](Src/HackPDM/Status/TransferProgressModel.cs) (`OperationOutcome`, `TransferChannelSnapshot`, `ProgressSnapshot`, `UiProgressState`, `TransferProgressModel`, `TransferChannel`)
  - **Purpose**: Pure-C# state machine tracking token-gated operations, download/upload channels, bytes/items counts, moving throughput, ETA formatting, and per-operation error isolation.
  - **Responsibilities**: Prevents stale callbacks from earlier cancelled runs from clobbering active progress and formats ETA, byte totals, Mbps rates (`TransferRateTracker`), and overall percentages.
  - **Callers**: `StatusDialogViewModel`.
  - **Callees**: `TransferRateTracker`, `ByteSize.Format`, `Stopwatch`.

### 3.9 Themes (`Src/HackPDM/Themes/`)

- **Name**: [Src/HackPDM/Themes/ThemeEditorView.xaml](Src/HackPDM/Themes/ThemeEditorView.xaml), [Src/HackPDM/Themes/ThemeEditorView.xaml.cs](Src/HackPDM/Themes/ThemeEditorView.xaml.cs) & [Src/HackPDM/Themes/ThemeEditorViewModel.cs](Src/HackPDM/Themes/ThemeEditorViewModel.cs) (`SampleRow`, `ThemeEditorView : Page`, `ThemeColorItem`, `ThemeEditorViewModel : OperationLockedViewModelBase`)
  - **Purpose**: Live theme customization editor pairing palette/corner-style presets, live `ColorPicker` role editors, and a phased live Material component preview gallery.
  - **Responsibilities**: Binds `PaletteName` (`Light`/`Dark`/`NavyBlue`/`System`), `FormName` (`Compact`/`Default`/`Modern`/`Fancy`), `ShowTreeBranchLines`, color role list, live `ColorPicker` + hex `TextBox`, `Save`/`Revert`/`ResetPalette`/`ResetAll` commands, and phased `x:Load` preview gallery.
  - **Callers**: `ApplicationSettingsView` (`ThemeTab`), `AppComposition.CreateThemeEditor()`.
  - **Callees**: `ThemeService`, `ThemeRules`, `MaterialRoles`, `ThemePresets`, `AppComposition.Dialogs`, `TreeBranchGuides`, `EntryTableView`.

- **Name**: [Src/HackPDM/Themes/ThemeService.cs](Src/HackPDM/Themes/ThemeService.cs) (`ThemeService`, `ThemeDictionaryBinding`)
  - **Purpose**: Applies Material color palettes, shape styles, high-contrast overrides, alternating table row tints (`TableViewRowBackgroundAlternate`), and per-role custom hex overrides across the live XAML resource tree.
  - **Responsibilities**: Applies startup `Compact.xaml` resource management and palette/shape resources (`ApplyStartupResources`, `Attach`, `SetPalette`, `SetForm`, `SetHighContrastText`, `SetShowTreeBranchLines`, `SetColor`, `Save`, `Revert`) using `ThemeResources.Set` so WinUI 3 XBF resource keys can be safely replaced without `E_FAIL`; recolors live `ThemeDictionaries` including alternating row brushes; coalesces color-picker drag updates (`ColorDragCoalesceMs = 30`); computes `GraphTheme`; raises `ThemeChanged` and `BranchLinesChanged`; persists `UIStorage.GlobalData.Theme`.
  - **Callers**: `HackApp`, `AppComposition.Theme`, `ThemeEditorViewModel`, `AccessibilityService`, `HackFileManagerView`, `DependencyGraphView`, `EntryTableView`.
  - **Callees**: `ThemeRules`, `ThemePresets`, `MaterialRoles`, `GraphThemes`, `ThemeResources`, `UIStorage`, `UiColors`, `HackLogger`.

- **Name**: [Src/HackPDM/Themes/ThemeRules.cs](Src/HackPDM/Themes/ThemeRules.cs) (`ThemeRules`)
  - **Purpose**: Pure-C# helper functions for theme preset/scheme resolution, equality checks, and restart detection.
  - **Responsibilities**: Provides `EffectiveScheme`, `DisplayScheme`, `CloneSettings`, `SettingsEqual`, `DictionariesEqual`, `DropUnknownOverrides`, `ResolveStartupDark`, `NeedsRestart`, `PresetApplies`, and `StyleNeedsRestart`.
  - **Callers**: `ThemeService`, `ThemeEditorViewModel`, `HackApp`.
  - **Callees**: `ThemeSettings`, `ThemePresets`, `FormName`, `AppThemeMode`.

### 3.10 UI Automation (`Src/HackPDM/Automation/`)

- **Name**: [Src/HackPDM/Automation/AutomationHost.cs](Src/HackPDM/Automation/AutomationHost.cs) (`AutomationHost`)
  - **Purpose**: Bootstraps the in-process UI/Core automation bridge server, plugin loader, window registry, and live event hooks.
  - **Responsibilities**: Parses `AutomationOptions.FromEnvironment()`; fills `AutomationRegistry.Shared` with `CoreAutomationCommands` (51) + `UiAutomationCommands` (32) + built-ins (4) = **87** commands; subscribes to `AppComposition.Reporter.Logged`, `AppComposition.Session.MessageLogged`, `MessageBox.DialogChanged`, `AutomationWindows.Changed`, `HomeView.ContentFrame.Navigated`, `AppComposition.LocalFiles.Changed`, and `registry.Invoked`; tracks windows; loads `IAutomationPlugin`s; defers `AutomationBridgeServer` start until `HomePage.Loaded` (`DispatcherQueuePriority.Low`).
  - **Callers**: `HackApp.OnLaunched`, `HackApp.MainWindow_Closing`, `HackApp.PrepareForUpdateExitAsync`, `WindowHelper`.
  - **Callees**: `AutomationOptions`, `AutomationRegistry`, `AutomationBridgeServer`, `CoreAutomationCommands`, `UiAutomationCommands`, `AutomationPluginLoader`, `AutomationWindows`, `AppComposition`, `HackLogger`.

- **Name**: [Src/HackPDM/Automation/UiAutomationCommands.cs](Src/HackPDM/Automation/UiAutomationCommands.cs) & [Src/HackPDM/Automation/UiAutomationCommands.Workflows.cs](Src/HackPDM/Automation/UiAutomationCommands.Workflows.cs) (`UiAutomationCommands` partial)
  - **Purpose**: Registers all **32** UI, Navigation, Panel, Visual-Tree, Dialog, ViewModel, Operation, FileManager, and Session RPC commands on `AutomationRegistry` using the `CommandGroup` + `AddUi`/`AddVm` DSL.
  - **Responsibilities**:
    - `UiAutomationCommands.cs` (24 commands): `nav.{current,pages,go,back}`, `panels.{status,search}`, `ui.{snapshot,find,element,act,wait_for,screenshot,close_window}`, `dialogs.{list,respond}`, `vm.{list,describe,get,set,invoke,call}`, `operations.{cancel,toggle_pause,status}`.
    - `UiAutomationCommands.Workflows.cs` (8 commands): `file_manager.{state,open_folder,select_entries,action,refresh}` and `session.{login,logout,apply_profile}` (serialized via `SessionGate` + `IPdmOperationLock`).
  - **Callers**: `AutomationHost.Initialize`.
  - **Callees**: `AutomationRegistry`, `AutomationPathGuard`, `HackSettingsPolicy`, `OdooSettingsPolicy`, `UiInspector`, `UiThread`, `AutomationWindows`, `ViewModelAutomation`, `AppComposition`, `HomeView`, `HackFileManagerView`, `ProfileManagerViewModel`, `MessageBox`, `ProfileStore`.

- **Name**: [Src/HackPDM/Automation/UiInspector.cs](Src/HackPDM/Automation/UiInspector.cs) (`UiQuery`, `UiInspector`)
  - **Purpose**: Unified live XAML visual-tree inspector, user-interaction synthesizer, and PNG screenshot capturer.
  - **Responsibilities**: Walks XAML visual tree assigning deterministic element IDs (`Snapshot`, `Find`, `Describe`, `DescribeWithAncestors`, `DescribeWindow`); executes `SupportedActions` (`invoke`/`toggle`/`set_text`/`set_value`/`select`/`expand`/`collapse`/`focus`/`scroll_into_view`) via `AutomationPeer`s and control fallbacks (`PerformAsync`); captures element/window BGRA pixels (`CapturePixelsAsync` via `RenderTargetBitmap`, encoded off-thread by `PngEncoder.FromBgra`).
  - **Callers**: `UiAutomationCommands`.
  - **Callees**: `UiThread`, `AutomationWindows`, `RenderTargetBitmap`, `VisualTreeHelper`, `FrameworkElementAutomationPeer`.

- **Name**: [Src/HackPDM/Automation/UiThread.cs](Src/HackPDM/Automation/UiThread.cs) (`UiThread`, `AutomationWindows`)
  - **Purpose**: Marshals automation inspection/actions onto the WinUI/Uno dispatcher thread and maintains weak-referenced open window tracking.
  - **Responsibilities**: `UiThread.RunAsync`/`WaitUntilAsync` via `DispatcherQueue`; `AutomationWindows` tracks registered windows and raises `Changed` (`Action<int, Window, bool>`).
  - **Callers**: `AutomationHost`, `UiAutomationCommands.*`, `UiInspector`, `ViewModelAutomation`, `WindowHelper`, `PipWindow`.
  - **Callees**: `UiDispatcher`, `HackApp.Window`, `DispatcherQueue`.

- **Name**: [Src/HackPDM/Automation/ViewModelAutomation.cs](Src/HackPDM/Automation/ViewModelAutomation.cs) & [Src/HackPDM/Automation/ViewModelRules.cs](Src/HackPDM/Automation/ViewModelRules.cs) (`LiveViewModel`, `ViewModelAutomation`, `ViewModelRules`)
  - **Purpose**: Reflection-based command/property/method inspector and invoker for live ViewModels with deterministic framework-property pruning.
  - **Responsibilities**: Lists live ViewModel instances; inspects/reads/writes properties, invokes `ICommand`s, and calls methods with JSON coercion; `ViewModelRules` filters out `DependencyObject` / `ICommand` framework clutter.
  - **Callers**: `UiAutomationCommands.*` (`vm.*`, `file_manager.action`, `operations.status`).
  - **Callees**: `UiThread`, `AppComposition`, `HomeView`, `CommunityToolkit.Mvvm.Input.IRelayCommand`.

### 3.11 Shared Controls (`Src/HackPDM/Controls/`)

- **Name**: [Src/HackPDM/Controls/DetailCellTemplates.xaml](Src/HackPDM/Controls/DetailCellTemplates.xaml) & [Src/HackPDM/Controls/DetailCellTemplates.xaml.cs](Src/HackPDM/Controls/DetailCellTemplates.xaml.cs) (`DetailCellTemplates : ResourceDictionary`)
  - **Purpose**: Compiled `x:DataType` `DataTemplate` library for `HistoryRow`, `ParentRow`, `ChildrenRow`, `PropertiesRow`, and `VersionRow` columns.
  - **Callers**: `App.xaml`, `EntryDetailTabs`.
  - **Callees**: `HackPDM.Core.Services.*Row`, `Infrastructure/Converters.cs`.

- **Name**: [Src/HackPDM/Controls/EntryDetailStore.cs](Src/HackPDM/Controls/EntryDetailStore.cs) (`EntryDetailStore`, `TableColumnSpec`, `TableColumns`)
  - **Purpose**: Shared memoized 5-tab entry detail state store and declarative `TableViewColumn` builder.
  - **Responsibilities**: Holds `History`, `Parents`, `Children`, `Properties`, and `Versions` `RangeObservableCollection`s; tracks `_loadedEntryKey` + `_loadedTabs` so re-selecting an already-loaded tab for the same entry skips duplicate RPCs; exposes `TableColumns` helper building `TableViewTemplateColumn`s from `TableColumnSpec`.
  - **Callers**: `HackFileManagerViewModel.Inspector.cs`, `DependencyGraphViewModel`, `EntryDetailTabs`, `SearchOdooView`, `StatusDialogView`, `ProfileManagerView`, `OdooFileTypeManagerView`.
  - **Callees**: `IQueryEntryDetails`, `RangeObservableCollection<T>`, `PdmConstants`, `WinUI.TableView`.

- **Name**: [Src/HackPDM/Controls/EntryDetailTabs.cs](Src/HackPDM/Controls/EntryDetailTabs.cs) (`EntryDetailTabs : TabView`, `DetailCol`, `TabSpec`)
  - **Purpose**: Reusable five-tab entry detail inspector control (`History`, `Where Used`, `Dependents`, `Properties`, `Info`) with lazy per-tab `EntryTableView` realization.
  - **Responsibilities**: Realizes each tab's `EntryTableView` only when first activated, configures shared declarative columns (`DetailCol` compact/full widths), applies `ThemeResources.Set` for `TabViewItemHeaderForegroundSelected` and `TabViewItemHeaderPadding`, applies alternating row tinting, and raises `TableRealized` for host context menus/double-click actions.
  - **Callers**: `HackFileManagerView.xaml`, `HackFileManagerView.xaml.cs`, `DependencyGraphView.xaml`, `DependencyGraphView.xaml.cs`.
  - **Callees**: `EntryDetailStore`, `EntryTableView`, `DetailCellTemplates`, `ThemeResources`, `PdmConstants`.

- **Name**: [Src/HackPDM/Controls/EntryListGrouping.cs](Src/HackPDM/Controls/EntryListGrouping.cs) (`EntryGroupHeader`, `EntryGroupTemplateSelector`, `EntryListGrouping`, `SelectorGroupDescription`)
  - **Purpose**: Implements cross-platform entry grouping (`CollectionViewSource` on Windows vs flattened header+row `ListView` models on Uno Desktop).
  - **Callers**: `HackFileManagerView.EntryList.cs`, `HackFileManagerView.xaml`.
  - **Callees**: `EntryRow`, `WinUI.TableView.TableView` (`#if WINDOWS`).

- **Name**: [Src/HackPDM/Controls/EntrySelectionRules.cs](Src/HackPDM/Controls/EntrySelectionRules.cs) & [Src/HackPDM/Controls/EntryTableView.cs](Src/HackPDM/Controls/EntryTableView.cs) (`EntrySelectionRules`, `EntryTableView : WinUI.TableView.TableView`, `RowHighlightHost`, `HighlightPalette`)
  - **Purpose**: Deterministic click/Shift/Ctrl table selection, theme-aware alternating row tinting, crisp selection/hover overlays, and platform-specific `TableView` template/layout fixes.
  - **Responsibilities**: `EntrySelectionRules` plans single/toggle/Shift-range selections; `EntryTableView` exposes `UseAlternatingRowColorsProperty`, maintains per-row `RowHighlightHost` tint/selection/hover layers synced with `ThemeService`, avoids selection churn via `SetSelectionBatch`, applies `LeanTableViewRowStyle` on `!WINDOWS` (keeping `DefaultTableViewRowStyle` on Windows where `TableView` expects `ContentTemplateRoot`), applies `LeanTableViewCellStyle`, and repairs `TableViewRow` layout via `[UnsafeAccessor]` on `!WINDOWS`.
  - **Callers**: `HackFileManagerView.*`, `EntryDetailTabs`, `ProfileManagerView`, `SearchOdooView`, `StatusDialogView`, `OdooFileTypeManagerView`, `ThemeEditorView`.
  - **Callees**: `EntrySelectionRules`, `ThemeService`, `SelectionExtensions`, `UiHelpers`, `RowSizing`, `WinUI.TableView`.

- **Name**: [Src/HackPDM/Controls/FolderIcon.xaml](Src/HackPDM/Controls/FolderIcon.xaml) & [Src/HackPDM/Controls/FolderIcon.xaml.cs](Src/HackPDM/Controls/FolderIcon.xaml.cs) (`FolderIcon : UserControl`, `FolderPalette`)
  - **Purpose**: Vector folder icon control visualizing open/closed states, vault root, and Synced / LocalOnly (`+`) / RemoteOnly (dot) badges.
  - **Callers**: `FolderTreeView.xaml`, `HackFileManagerView`, `DependencyGraphView`.
  - **Callees**: `FolderOriginKind` (`TreeData.cs`).

- **Name**: [Src/HackPDM/Controls/FolderTreeView.xaml](Src/HackPDM/Controls/FolderTreeView.xaml) & [Src/HackPDM/Controls/FolderTreeView.xaml.cs](Src/HackPDM/Controls/FolderTreeView.xaml.cs) (`FolderTreeView : UserControl`)
  - **Purpose**: Reusable folder-tree pane card with branch-guide toggle, expand/collapse controls, shared node template, loading overlay, wheel-burst smooth scrolling, and optional header/filter/empty/footer slots.
  - **Responsibilities**: Keeps WinUI 3 `TreeView` in `IsContentMode` by binding `FolderTree.ItemsSource` to `_treeItems` (`ObservableCollection<TreeData>`) so `DataTemplate<TreeData>` receives `TreeData` cleanly; syncs `TreeViewItem.HasUnrealizedChildren` from `TreeData.HasUnrealizedChildren` in `TreeViewItem_Loaded`; encapsulates `TreeView`, `FolderIcon`, `TreeBranchGuides`, loading overlay (`IsLoading`, `LoadingStatus`), and node expansion/selection events shared between File Manager and Dependency Graph.
  - **Callers**: `HackFileManagerView.xaml`, `HackFileManagerView.Tree.cs`, `DependencyGraphView.xaml`, `DependencyGraphView.xaml.cs`.
  - **Callees**: `TreeData`, `FolderIcon`, `TreeBranchGuides`, `PageHelpers`, `AppComposition.Theme`.

- **Name**: [Src/HackPDM/Controls/PaneSplitter.cs](Src/HackPDM/Controls/PaneSplitter.cs) (`PaneSplitter : UserControl`)
  - **Purpose**: Pointer-captured draggable horizontal/vertical splitter bar emitting drag deltas and completion notifications.
  - **Callers**: `HomeView`, `HackFileManagerView`, `DependencyGraphView`.
  - **Callees**: `Microsoft.UI.Input.InputSystemCursor`, `Application.Current.Resources`.

- **Name**: [Src/HackPDM/Controls/RowSizing.cs](Src/HackPDM/Controls/RowSizing.cs) (`GroupedEntryColumnWidths`, `RowSizing`)
  - **Purpose**: Scales list/table/tree row heights, font sizes, and grouped column widths dynamically from `AccessibilitySettings`.
  - **Callers**: `HackFileManagerView`, `DependencyGraphView`, `EntryTableView`, `AccessibilityService`.
  - **Callees**: `AccessibilityService`, `UIStorage`, `Windows.UI.ViewManagement.UISettings`.

- **Name**: [Src/HackPDM/Controls/TreeBranchGeometry.cs](Src/HackPDM/Controls/TreeBranchGeometry.cs) & [Src/HackPDM/Controls/TreeBranchGuides.cs](Src/HackPDM/Controls/TreeBranchGuides.cs) (`BranchAncestorNode`, `BranchRectSpec`, `BranchRowGeometryInput`, `TreeBranchGeometry`, `TreeBranchGuides : Canvas`, `CachedDrawKey`, `TreeRenderState`)
  - **Purpose**: Draws cached tree-view connector lines and highlights active-path ancestry in `TreeView` controls.
  - **Callers**: `FolderTreeView`, `HackFileManagerView.Tree.cs`, `DependencyGraphView`, `ThemeEditorViewModel`.
  - **Callees**: `TreeData`, `AppComposition.Theme`, `UIStorage`.

- **Name**: [Src/HackPDM/Controls/TreeData.cs](Src/HackPDM/Controls/TreeData.cs) (`FolderOriginKind`, `TreeData : ObservableObject`, `TreeViewExtensions`, `DirectoryTreeBuilder`)
  - **Purpose**: Observable tree-node view model and synchronous/sliced-async builder turning `TreePlanNode` hierarchies into `TreeViewNode`s with lazy layer population.
  - **Responsibilities**: Exposes `DirectoryRef`, `Origin`, `IsRootNode`, `IsExpanded`, `HasUnrealizedChildren`, `HasSubfolders`, `SubfolderCountText`, `TooltipText`; raises `OnPropertyChanged(nameof(Name))` when `Name` updates; builds tree structures asynchronously in slices (`BuildSlicedAsync`), populates child layers in place (`PopulateChildrenLayerAsync`), and resolves nodes by full path.
  - **Callers**: `FolderTreeView`, `HackFileManagerView.Tree.cs`, `DependencyGraphView`, `TreeBranchGuides`, `FolderIcon`.
  - **Callees**: `DirectoryNode`, `DirectoryRef`, `TreePlanNode`, `PlannedFolderOrigin`, `PwaPaths`, `UiDispatcher`.

### 3.12 Dialogs, Storage, Windowing & Infrastructure

| Name | Types | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- | :--- |
| [Src/HackPDM/Dialogs/DialogRules.cs](Src/HackPDM/Dialogs/DialogRules.cs) | `PanelToggleAction`, `DialogRules` | Modal dialog & dock-panel policy rules | Plans panel toggle/dock/detach transitions, dialog sizing bounds, and confirmation rules | `DialogService`, `MessageBox` | `PdmEnums` |
| [Src/HackPDM/Dialogs/DialogService.cs](Src/HackPDM/Dialogs/DialogService.cs) | `IDialogService`, `DialogService`, `PanelSpec<TPage>`, `DockablePanelController<TPage>` | Central dialog & dockable/detachable tool-window controller | Shows `MessageBox` (honoring `AutomationDialogScope` and Win32 fallback); toggles Search & Status between `HomeView` docked drawers and detached windows | `AppComposition.Dialogs`, `HomeView`, `StatusWindowReporter`, all ViewModels, `UiAutomationCommands` | `MessageBox`, `DialogRules`, `UiLockPolicy`, `HomeView`, `StatusDialogView`, `SearchOdooView`, `WindowHelper`, `AutomationDialogScope`, `UIStorage`, `UiDispatcher` |
| [Src/HackPDM/Dialogs/FilePickerService.cs](Src/HackPDM/Dialogs/FilePickerService.cs) | `IFilePickerService`, `FilePickerService` | Cross-platform file/folder picker abstraction | Wraps `FileOpenPicker`, `FileSavePicker`, and `FolderPicker` with `MainWindow` HWND initialization on Windows | `AppComposition.FilePickers`, `ProfileManagerViewModel`, `HackFileManagerViewModel.Inspector.cs`, `HackSettingsViewModel` | `Windows.Storage.Pickers.*`, `WinRT.Interop`, `HackApp.Window` |
| [Src/HackPDM/Dialogs/MessageBox.xaml](Src/HackPDM/Dialogs/MessageBox.xaml) & [Src/HackPDM/Dialogs/MessageBox.xaml.cs](Src/HackPDM/Dialogs/MessageBox.xaml.cs) | `MessageBox : Page`, `OpenDialog` | Themed async modal dialog window | Renders dynamic buttons/icons, handles Enter/Escape, tracks `OpenDialogs` & `DialogChanged` + `RespondForAutomation(...)`, and falls back to Win32 `MessageBoxW` on Windows | `DialogService`, `UiAutomationCommands` (`dialogs.*`) | `DialogRules`, `WindowHelper`, `UiDispatcher`, `user32.dll MessageBoxW`, `HackLogger` |
| [Src/HackPDM/Storage/AppSettingsBackend.cs](Src/HackPDM/Storage/AppSettingsBackend.cs) | `AppSettingsBackend` | Debounced atomic settings persistence engine | Manages preload, deadline-coalesced debounced saves (`250ms` default), section-by-section corrupt JSON recovery, backup creation, and legacy config migration | `AppSettingsStore` | `JsonFileSettingsProvider`, `AppUiConfig`, `AtomicFileStore`, `HackLogger` |
| [Src/HackPDM/Storage/AppSettingsStore.cs](Src/HackPDM/Storage/AppSettingsStore.cs) | `AppSettingsStore`, `UIStorage` | Process-wide UI/app settings facade | Exposes `StartPreload()`, `EnsureLoadedAsync()`, `GetOrOpen()`, `GlobalData` (including `Win.PresetWindowConfig`), `WorkspaceLayout`, `ColumnsInfo`, `FlushAsync()`, `BeginFlushFromUiThread()` | `HackApp`, `AppComposition`, `ThemeService`, `AccessibilityService`, `WindowStateTracker`, `HackFileManagerView.*`, `Settings/*`, `Status/*` | `AppSettingsBackend`, `AppDataPaths.Config`, `JsonFileSettingsProvider`, `AppUiConfig` |
| [Src/HackPDM/Windowing/PipWindow.xaml](Src/HackPDM/Windowing/PipWindow.xaml) & [Src/HackPDM/Windowing/PipWindow.xaml.cs](Src/HackPDM/Windowing/PipWindow.xaml.cs) | `PipWindow : Window` | Always-on-top Picture-in-Picture preview window | Configures `CompactOverlay` on Windows (or `IsAlwaysOnTop` on Desktop), registers with `AutomationWindows` and `UiLockCoordinator`, displays preview/status text, raises `ReturnRequested` | `HackFileManagerView.xaml.cs` | `WindowHelper`, `WindowStateTracker`, `UiLockCoordinator`, `UiLockRules`, `AutomationWindows`, `AppComposition.Theme` |
| [Src/HackPDM/Windowing/UiLockCoordinator.cs](Src/HackPDM/Windowing/UiLockCoordinator.cs) | `IUiLockableWindow`, `UiLockCoordinator` | Secondary-window & popup operation-lock enforcer | Tracks non-Status secondary windows, dims/disables content via `UiLockRules` while `OperationLock` is held, closes open popups/ContentDialogs, restores focus safely | `HomeView`, `WindowHelper`, `PipWindow` | `UiLockRules`, `OperationLockGate`, `AppComposition.OperationLock`, `VisualTreeHelper` |
| [Src/HackPDM/Windowing/UiLockRules.cs](Src/HackPDM/Windowing/UiLockRules.cs) | `UiLockRules` | Client facade over `UiLockPolicy` | Delegates window lock classification, nav-rail/shortcut gating, focus eviction, and lock tooltip formatting to Core's `UiLockPolicy` | `HomeView`, `PipWindow`, `UiLockCoordinator` | `UiLockPolicy`, `WindowPresetKeys` (`UiSettings`) |
| [Src/HackPDM/Windowing/WindowHelper.cs](Src/HackPDM/Windowing/WindowHelper.cs) | `WindowPreset`, `WindowHelper`, `Presets`, `WindowExtensions` | Secondary window factory, page preset applicator & Win32 interop | Creates styled secondary windows (`CreateWindowAndPageAsync`), maps page types to adaptive `WindowPreset`s (`ApplyMainWindowStartupState`, `FinishActivation`), registers windows with `UiLockCoordinator`, resolves `DisplayArea` work-area rects, calls `user32.dll` for DPI/icons/styles | `HackApp`, `HomeView`, `DialogService`, `HackFileManagerView`, `OdooFileTypeManagerView`, `PipWindow`, `MessageBox` | `WindowPresetRules`, `WindowStateTracker`, `UiLockCoordinator`, `UIStorage`, `X11WindowInterop`, `AutomationWindows`, `AppWindow`, `DisplayArea`, `user32.dll` |
| [Src/HackPDM/Windowing/WindowPresetRules.cs](Src/HackPDM/Windowing/WindowPresetRules.cs) | `ResolvedWindowBounds`, `ResolvedPresetSpec`, `WindowPresetRules` | Pure-C# window bounds & DPI clamping rules | Computes minimum dimensions per `WindowPresetKeys`, clamps bounds to work area, converts DIP ↔ physical pixels, detects programmatic resize echoes | `WindowHelper`, `WindowStateTracker` | `WindowPresetKeys`, `WindowConfigData` (`UiSettings`) |
| [Src/HackPDM/Windowing/WindowStateTracker.cs](Src/HackPDM/Windowing/WindowStateTracker.cs) | `WindowStateTracker`, `CallbackRegistration`, `TrackedWindowSession` | Debounced persistent window geometry tracker | Tracks window move/resize/maximize across sessions, captures all tracked layouts on shutdown/update, and persists bounds to `UIStorage.GlobalData.Win.PresetWindowConfig` | `HackApp`, `HomeView`, `WindowHelper`, `PipWindow` | `WindowPresetRules`, `UIStorage`, `X11WindowInterop`, `AppWindow` |
| [Src/HackPDM/Windowing/X11WindowInterop.cs](Src/HackPDM/Windowing/X11WindowInterop.cs) | `X11WindowInterop`, `RenderChildWatchState` | Linux X11 window & render-child interop (`#if HAS_UNO`) | P/Invokes `libX11.so.6` to resize top-level windows, keep Uno's native render-child surface aligned, and query screen dimensions | `HackApp.OnLaunched`, `WindowHelper`, `WindowStateTracker` | `libX11.so.6`, `Uno.UI.NativeElementHosting` |
| [Src/HackPDM/Infrastructure/AccessibilityService.cs](Src/HackPDM/Infrastructure/AccessibilityService.cs) | `AccessibilityService` | Live accessibility & typography preference applicator | Resolves bundled font URIs (`Inter`, `Barlow`, `Open Sans`, `Segoe UI`, `IBM Plex Sans`), applies `FontFamilyKeys` and chrome/tree heights via `ThemeResources.Set`, refreshes `RowSizing.RefreshAll()`, delegates high contrast to `ThemeService`, persists `UIStorage.GlobalData.Accessibility` | `HackApp`, `AccessibilitySettingsView`, `RowSizing` | `AccessibilitySettings`, `AppComposition.Theme`, `ThemeResources`, `RowSizing`, `UIStorage`, `HackLogger` |
| [Src/HackPDM/Infrastructure/Assets.cs](Src/HackPDM/Infrastructure/Assets.cs) | `Assets` (partial), `EntryIcons`, `TypeIconConverter`, `StatusIconConverter`, `FileStatusDescriptionConverter` | Bundled & server icon loader/cache | Loads `ms-appx:///Assets/...` (`AssetMap.g.cs`), user overrides under `AppDataPaths.Data/Assets/Images`, and base64 `HpType.icon` images; provides `FileStatus` icon/description converters | `App.xaml`, `HackFileManagerView`, `SearchOdooView`, `OdooFileTypeManagerView`, `DependencyGraphView`, `AppComposition` | `AssetMap.g.cs`, `AppDataPaths.Data`, `OdooLookupCache`, `FileStatus`, `UiDispatcher`, `HackLogger` |
| [Src/HackPDM/Infrastructure/CompositionProgressRingVisualSource.cs](Src/HackPDM/Infrastructure/CompositionProgressRingVisualSource.cs) | `CompositionProgressRingVisualSourceProvider` | `#if !WINDOWS` Uno progress-ring visual source | Installs animated composition visual source for `ProgressRing` on Uno Skia Desktop (`Install()`) | `HackApp` (`#if !WINDOWS`) | `Microsoft.UI.Composition`, `Uno.UI` |
| [Src/HackPDM/Infrastructure/Converters.cs](Src/HackPDM/Infrastructure/Converters.cs) | `OneWayConverter`, `ValueTextConverter`, `FileSizeConverter`, `LocalDateTimeConverter`, `OperatorConverter`, `HexToBrushConverter`, `BoolToVisibilityConverter`, `StatusBrushes`, `StatusRowBackgroundConverter`, `StatusTextBrushConverter` | Shared XAML value converters & status brushes | Formats byte counts, local timestamps, `Operators` labels, hex brushes, bool→Visibility, status row tint/text brushes, and `StatusBrushes.DefaultTextBrush()` fallback for `StatusTextBrushConverter` | `App.xaml`, `HackFileManagerView`, `DetailCellTemplates`, `SearchOdooView`, `ThemeEditorView`, `StatusDialogViewModel`, `TransferProgressModel`, `EntryListRules` | `FileStatus`, `Operators`, `UiColors`, `ThemeResources`, `ThemeService` |
| [Src/HackPDM/Infrastructure/NavigationTransitions.cs](Src/HackPDM/Infrastructure/NavigationTransitions.cs) | `NavigationSlideAxis`, `NavigationTransitions` | Subtle page navigation transition helper | Animates `Opacity`/`TranslateTransform` on `#if WINDOWS` or clears transforms immediately on `!WINDOWS` | `HomeView` | `Microsoft.UI.Xaml.Media.Animation.Storyboard` |
| [Src/HackPDM/Infrastructure/OperationViewModel.cs](Src/HackPDM/Infrastructure/OperationViewModel.cs) | `RangeObservableCollection<T>`, `OperationLockGate`, `OperationLockedViewModelBase`, `OperationViewModel` | Shared MVVM base & batched collections | Provides `ReplaceAll`/`AddRange`/`ClearIfNonEmpty`, lock-gated `OperationLockedViewModelBase` reacting to `IPdmOperationLock.StateChanged`, and `GuardAsync`/`RunWithLockAsync`/`RemoteIds` | `HackFileManagerViewModel`, `SearchOdooViewModel`, `ProfileManagerViewModel`, `StatusDialogViewModel`, `Settings/*ViewModel`, `ThemeEditorViewModel`, `EntryDetailStore`, `HomeView`, `StatusDialogView` | `IPdmOperationLock`, `IDialogService`, `IOperationReporter`, `EntryRow`, `UiDispatcher`, `HackLogger` |
| [Src/HackPDM/Infrastructure/PreviewImageLoader.cs](Src/HackPDM/Infrastructure/PreviewImageLoader.cs) | `EntryPreview`, `IPreviewImageLoader`, `PreviewImageLoader` | Entry preview decoder & shell thumbnail extractor | Decodes `byte[]` via `InMemoryRandomAccessStream` + `BitmapImage`, or loads Windows shell thumbnails via `StorageFile.GetThumbnailAsync` with `EntryIcons` fallback on Unix | `HackFileManagerView.xaml.cs`, `DependencyGraphView.xaml.cs` | `BitmapImage`, `InMemoryRandomAccessStream`, `StorageFile.GetThumbnailAsync`, `EntryIcons` |
| [Src/HackPDM/Infrastructure/SupplementalBindableMetadataProvider.cs](Src/HackPDM/Infrastructure/SupplementalBindableMetadataProvider.cs) | `SupplementalBindableMetadataProvider` | `#if !WINDOWS` Uno metadata supplement | Wraps `Uno.UI.DataBinding.BindableMetadata.Provider` so third-party bindings (`ToolTipService`, `TableViewFilterItem`) succeed on Uno Desktop | `HackApp` (`#if !WINDOWS`) | `Uno.UI.DataBinding.BindableMetadata`, `ToolTipService`, `WinUI.TableView.TableViewFilterItem` |
| [Src/HackPDM/Infrastructure/UiDispatcher.cs](Src/HackPDM/Infrastructure/UiDispatcher.cs) | `IUiDispatcher`, `UiDispatcher`, `UiFlushScheduler`, `UiThreadProgress<T>`, `InlineUiDispatcher`, `DispatcherQueueUiDispatcher` | Dispatcher-thread marshaling & coalescing scheduler | Provides `RunOrPost`, `Post`, `RunAsync`, `YieldSliceAsync`, `UiFlushScheduler`, and 75ms-coalesced `UiThreadProgress<T>` | `AppComposition`, `HackFileManagerView*`, `StatusDialogViewModel`, `TreeData`, `UiThread`, `DialogService`, `MessageBox`, `Assets` | `Microsoft.UI.Dispatching.DispatcherQueue` |
| [Src/HackPDM/Infrastructure/UiHelpers.cs](Src/HackPDM/Infrastructure/UiHelpers.cs) | `NavRailItem`, `IDockablePanel`, `SelectionExtensions`, `UiColors`, `CtsHelper`, `VisibilityExtensions`, `ThemeResources`, `ClipboardHelper`, `KeyboardHelper`, `BitmapImageLoader`, `VisualTreeExtensions`, `PopupPositioner`, `UiGuards`, `PageHelpers` | Shared cross-feature UI utilities & nav-rail item control | Defines `NavRailItem` button, `IDockablePanel`, `CtsHelper`, `ThemeResources.Set` (safe WinUI 3 key replacement avoiding `E_FAIL`), `ClipboardHelper`, `KeyboardHelper`, `PopupPositioner`, `UiGuards`, `PageHelpers`, and visual-tree helpers | Nearly every View and ViewModel across `Src/HackPDM` | `Clipboard`, `InputKeyboardSource`, `VisualTreeHelper`, `VisualStateManager`, `Application.Current.Resources`, `HackLogger` |

### 3.13 Styles & Bundled Assets (`Src/HackPDM/Styles/`, `Src/HackPDM/Assets/`)

- **Name**: [Src/HackPDM/Styles/HackControls.xaml](Src/HackPDM/Styles/HackControls.xaml) (`ResourceDictionary`)
  - **Purpose**: Central Material component style library defining surfaces, toolbars, banners, chips, buttons, tabs, tables, trees, and navigation rail styles with `VisualStateManager.VisualStateGroups` scoped cleanly inside template roots for WinUI 3 / Uno Skia parity.
  - **Responsibilities**: Defines `HackPaneTintedStyle`, `HackPaneOutlinedStyle`, `HackToolbarStyle`, `HackPaneTitleStyle`, `HackCaptionStyle`, `HackBanner{Info,Warning,Error}Style`, `HackOutlinedComboBoxStyle`, `PaneIconButtonStyle`, `PaneIconToggleButtonStyle`, `AssistChipButtonStyle`, `GroupedBarTextButtonStyle`, `GroupedSortHeaderButtonStyle`, `HackSecondaryTabForegroundSelectedBrush`, `TabView*`/`TableViewHeader*`/`TreeViewItem*` overrides, and `HackNavRailItemStyle`.
  - **Callers**: `App.xaml`, all XAML views.
  - **Callees**: Theme brush keys (`SurfaceBrush`, `HackSurfaceContainer*Brush`, `OutlineVariantBrush`, `PrimaryBrush`, etc.), `NavRailItem`, Uno Material `ToolkitResources`.

- **Name**: Bundled Assets (`Src/HackPDM/Assets/`) — **270** tracked files total:
  - **Root assets (8)**: `hackpdm-icon.ico`, `loading.gif`, `SplashScreen.scale-200.png`, `Square150x150Logo.scale-200.png`, `Square44x44Logo.scale-200.png`, `Square44x44Logo.targetsize-24_altform-unplated.png`, `StoreLogo.png`, `Wide310x150Logo.scale-200.png`.
  - **`Assets/Fonts/` (20)**: **16** `.ttf` font weights (`Regular`, `Medium`, `SemiBold`, `Bold`) + **4** `.ttf.manifest` files for `Barlow`, `IBMPlexSans`, `Inter`, and `OpenSans`.
  - **`Assets/Icons/` (222)**: **222** Direct2D-safe `viewBox="0 0 24 24"` file/folder `.svg` icons.
  - **`Assets/StatusIcons/` (20)**: **10** `.svg` (`viewBox="0 0 16 16"`, Direct2D-safe) + **10** `.png` (`cm`, `co`, `ds`, `dt`, `ft`, `if`, `lm`, `lo`, `nv`, `ro`).
  - **Responsibilities**: Packaged as `Content` by `HackPDM.csproj` and indexed at compile time by `GenerateAssetMap` into `AssetMap.g.cs` (`HackPDM.Infrastructure.Assets.BundledImages`).
  - **Callers**: `Infrastructure/Assets.cs`, `Infrastructure/AccessibilityService.cs`, `Windowing/WindowHelper.cs`, `Package.appxmanifest`, `HackPDM.csproj`, `installer/HackPDM.iss`, `packaging/linux/install-desktop-entry.sh`.
  - **Callees**: None (static binary/vector/font assets).

---

## 4. Core Library (`Src/HackPDM.Core`)

UI-framework-agnostic .NET 10 class library (`AllowUnsafeBlocks=true`) containing **104** C# source files and `HackPDM.Core.csproj` (**105** tracked files total; `lib/SolidWorks.Interop.swdocumentmgr.dll` is not bundled). Exposes internals to `HackPDM` and `HackPDM.Tests`.

### 4.1 Project Definition & Native Interop

- **Name**: [Src/HackPDM.Core/HackPDM.Core.csproj](Src/HackPDM.Core/HackPDM.Core.csproj)
  - **Purpose**: Defines the UI-independent .NET 10 library build, NuGet dependencies, friend assemblies, and SolidWorks COM interop reference.
  - **Responsibilities**: Declares `TargetFramework=net10.0`, `AllowUnsafeBlocks=true`, `InternalsVisibleTo` (`HackPDM`, `HackPDM.Tests`), NuGet packages (`Meziantou.Framework.Win32.CredentialManager` `1.7.15`, `System.IO.Hashing` `10.0.12`), and conditional `HAS_SWDOCMGR` + reference to a user-supplied `lib/SolidWorks.Interop.swdocumentmgr.dll` only when `$(EnableSwDocMgr) == 'true'` and the DLL exists (disabled by default; DLL is not bundled).
  - **Callers**: [Src/HackPDM/HackPDM.csproj](Src/HackPDM/HackPDM.csproj), [Src/HackPDM.Tests/HackPDM.Tests.csproj](Src/HackPDM.Tests/HackPDM.Tests.csproj), [HackPDM.sln](HackPDM.sln).
  - **Callees**: .NET 10 SDK, NuGet packages, optional user-supplied `Src/HackPDM.Core/lib/SolidWorks.Interop.swdocumentmgr.dll` (`-p:EnableSwDocMgr=true` only).

*(Note: `Src/HackPDM.Core/lib/SolidWorks.Interop.swdocumentmgr.dll` has been removed from the repository. Developers who supply their own licensed Primary Interop Assembly may opt in locally via `-p:EnableSwDocMgr=true`.)*

### 4.2 Core Automation (`Src/HackPDM.Core/Automation/`)

- **Name**: [Src/HackPDM.Core/Automation/AutomationBridgeServer.cs](Src/HackPDM.Core/Automation/AutomationBridgeServer.cs) (`AutomationBridgeServer`, `RpcErrorException`, `Connection`, `InFlightRequest`, `EventSubscriptionPump`)
  - **Purpose**: Hosts the local current-user-only named-pipe / Unix-domain-socket JSON-RPC 2.0 server and discovery file lifecycle.
  - **Responsibilities**: Enforces `ProtocolVersion="1.0"`, `MaxConnections=8`, `MaxLineBytes=32 MiB`, `ChannelCapacity=2000` (`DropOldest`), `CurrentUserOnly` ACLs, atomic `0600` `<Data>/automation/bridge-<pid>.json` discovery lifecycle (`AtomicFileStore`), token handshake (`initialize`), `ping`, `commands.list`, concurrent `commands.invoke`, `events.subscribe`/`unsubscribe`, and `$/cancelRequest`.
  - **Callers**: `Src/HackPDM/Automation/AutomationHost.cs`.
  - **Callees**: `AutomationRegistry`, `AutomationOptions`, `AutomationEventHub`, `AtomicFileStore`, `ClientUpdate.CurrentText`, `HackLogger`, `AppDataPaths`, `NamedPipeServerStream`.

- **Name**: [Src/HackPDM.Core/Automation/AutomationCommand.cs](Src/HackPDM.Core/Automation/AutomationCommand.cs) (`AutomationHints`, `AutomationCommandInfo`, `IAutomationCommand`, `DelegateAutomationCommand`, `AutomationContext`, `AutomationException`, `AutomationErrorCodes`, `AutomationResult`, `AutomationArgs`, `AutomationSafe`)
  - **Purpose**: Defines core automation command contracts, behavior hints, typed argument reader, safe invocation helpers, and structured result/error types.
  - **Callers**: `AutomationRegistry`, `CoreAutomationCommands*`, `AutomationBridgeServer`, `UiAutomationCommands*`.
  - **Callees**: `AutomationJson`, `SchemaBuilder`, `AutomationEventHub`.

- **Name**: [Src/HackPDM.Core/Automation/AutomationDialogScope.cs](Src/HackPDM.Core/Automation/AutomationDialogScope.cs) (`AutomationDialogMode`, `CapturedDialog`, `DialogCaptureRun`, `AutomationDialogScope`, `Scope`)
  - **Purpose**: Propagates per-invocation modal dialog handling policy via `AsyncLocal` and captures dialog + status-log transcripts without affecting human UI clicks.
  - **Callers**: `CoreAutomationCommands.RunOperationAsync`, `UiAutomationCommands`, `MessageBox.xaml.cs`, `DialogService.cs`.
  - **Callees**: `PdmEnums` (`DialogResult`, `MessageBoxButtons`, `MessageBoxIcon`), `AutomationEventHub`.

- **Name**: [Src/HackPDM.Core/Automation/AutomationEventHub.cs](Src/HackPDM.Core/Automation/AutomationEventHub.cs) (`AutomationEvent`, `AutomationEventHub`)
  - **Purpose**: Thread-safe bounded event bus backing `events.poll`, `events.wait`, and `events.subscribe` (`capacity = 2000`).
  - **Callers**: `AutomationRegistry`, `AutomationContext.Emit`, `AutomationBridgeServer`, `AutomationPluginLoader`, `AutomationHost`.
  - **Callees**: `System.Threading.Channels`, `AutomationJson`.

- **Name**: [Src/HackPDM.Core/Automation/AutomationJson.cs](Src/HackPDM.Core/Automation/AutomationJson.cs) (`AutomationJson`, `SnapshotLimits`)
  - **Purpose**: Safely serializes arbitrary .NET/UI/Odoo objects and cycles into depth/size-capped JSON nodes and converts typed arguments.
  - **Callers**: `AutomationBridgeServer`, `AutomationCommand`, `AutomationEventHub`, `AutomationRegistry`, `ViewModelAutomation`.
  - **Callees**: `OdooValues` (`OdooRow`), `System.Reflection`, `System.Text.Json`.

- **Name**: [Src/HackPDM.Core/Automation/AutomationOptions.cs](Src/HackPDM.Core/Automation/AutomationOptions.cs) (`AutomationOptions`, `IAutomationPlugin`, `AutomationPluginContext`, `AutomationPluginLoader`)
  - **Purpose**: Loads opt-in bridge startup switches (`HACKPDM_AUTOMATION*`), token/pipe settings, execution policy, and external in-process automation plugins.
  - **Callers**: `AutomationBridgeServer`, `AutomationHost`.
  - **Callees**: `AppDataPaths`, `ISettingsProvider`, `AutomationPolicy`, `AutomationRegistry`, `AutomationEventHub`, `HackLogger`, `RandomNumberGenerator`, `AssemblyLoadContext`.

- **Name**: [Src/HackPDM.Core/Automation/AutomationRegistry.cs](Src/HackPDM.Core/Automation/AutomationRegistry.cs) (`AutomationPolicy`, `CommandGroup`, `AutomationRegistry`)
  - **Purpose**: Central thread-safe command catalog, `CommandGroup` registration DSL, policy/lock error mapper, and built-in discovery/event registrar (`automation.list`, `automation.describe`, `events.poll`, `events.wait` — **4** built-ins).
  - **Callers**: `AutomationBridgeServer`, `CoreAutomationCommands`, `AutomationHost`, `UiAutomationCommands*`.
  - **Callees**: `AutomationCommand`, `AutomationEventHub`, `AutomationJson`, `PdmOperationInProgressException`, `OdooDefaults`, `ClientUpdate`, `HackLogger`.

- **Name**: [Src/HackPDM.Core/Automation/AutomationPathGuard.cs](Src/HackPDM.Core/Automation/AutomationPathGuard.cs) (`AutomationPathGuard`)
  - **Purpose**: Validates and writes automation screenshot `save_path` targets inside `AutomationOptions.ScreenshotDir` with strict `.png`, containment, symlink/reparse-point, and policy enforcement.
  - **Callers**: `Src/HackPDM/Automation/UiAutomationCommands.cs`, `AutomationBridgeSmokeTests`.
  - **Callees**: `AutomationOptions`, `AutomationPolicy`, `PwaPaths`, `ShellLauncher`, `AtomicFileStore`.

- **Name**: [Src/HackPDM.Core/Automation/CoreAutomationCommands.cs](Src/HackPDM.Core/Automation/CoreAutomationCommands.cs) (`OperationOutcome`, `CoreAutomationServices`, `CoreAutomationCommands` partial, `OdooModelDoc`)
  - **Purpose**: Entry point registering all **51** Core commands, shared lock-guarded PDM operation runner (`RunOperationAsync`), and `odoo.*` (**12**) + `pdm.*` (**15**) commands.
  - **Responsibilities**: Registers `odoo.{models,version,search_read,search,search_count,read,fields_get,create,write,unlink,execute,call}` and `pdm.{get_latest,checkout,undo_checkout,commit,commit_preview,delete,restore,permanent_delete,is_admin,plan_version_download,download_versions,resumable_download,resume_download,clear_resumable_download,has_active_commit}`.
  - **Callers**: `AutomationHost.Initialize`, `PdmOperationLockTests`.
  - **Callees**: `CoreAutomationCommands.Vault.cs`, `AutomationDialogScope`, `AutomationRegistry`, `IPdmWorkflowService`, `IPdmOperationLock`, `OdooRpc`, `OdooDefaults`, `EntryRow`.

- **Name**: [Src/HackPDM.Core/Automation/CoreAutomationCommands.Vault.cs](Src/HackPDM.Core/Automation/CoreAutomationCommands.Vault.cs) (`CoreAutomationCommands` partial, **24** commands)
  - **Purpose**: Exposes read and targeted write commands over session state, directories, entries, versions, local files, search, dependency graph, path conversion, config, settings, and client logs.
  - **Responsibilities**: Registers `session.{status,lookups}`, `dirs.{tree,find}`, `entries.{list,history,parents,children,properties,versions,preview,upload_preview,directory_entry_ids}`, `files.{open,open_folder,list_local}`, `search.{entries,properties}`, `graph.load`, `paths.convert`, `config.get`, conditional `settings.{get,set}`, and `logs.tail`.
  - **Callers**: `CoreAutomationCommands.Register`.
  - **Callees**: `OdooDefaults`, `OdooRpc`, `HpDirectory`, `HpEntry`, `HpVersion`, `IQueryTree`, `IQueryEntryList`, `IQueryEntryDetails`, `IEntryFileService`, `IQuerySearch`, `IPdmWorkflowService`, `DependencyGraphLoader`, `SafeOpenPolicy`, `PwaPaths`, `ISettingsProvider`, `HackLogger`, `AppDataPaths`.

- **Name**: [Src/HackPDM.Core/Automation/PngEncoder.cs](Src/HackPDM.Core/Automation/PngEncoder.cs) (`PngEncoder`)
  - **Purpose**: Encodes raw BGRA8888 pixel buffers into standard RGBA PNG byte arrays off the UI thread.
  - **Callers**: `UiAutomationCommands.CaptureScreenshotAsync`.
  - **Callees**: `System.IO.Compression.ZLibStream`, `System.IO.Hashing.Crc32`.

- **Name**: [Src/HackPDM.Core/Automation/SchemaBuilder.cs](Src/HackPDM.Core/Automation/SchemaBuilder.cs) (`SchemaBuilder`)
  - **Purpose**: Fluent JSON Schema builder with shared HackPDM parameter helpers (`Model`, `Domain`, `Ids`, `EntryIds`, `DirectoryId`, `VersionId`, `VaultPaths`, `TimeoutMs`, `Dialogs`, `Vm`, `WindowId`, etc.).
  - **Callers**: `AutomationRegistry`, `CoreAutomationCommands*`, `UiAutomationCommands*`.
  - **Callees**: `System.Text.Json.Nodes`.

### 4.3 Configuration & Logging (`Src/HackPDM.Core/Configuration/`)

- **Name**: [Src/HackPDM.Core/Configuration/AtomicFileStore.cs](Src/HackPDM.Core/Configuration/AtomicFileStore.cs) (`AtomicFileStore`)
  - **Purpose**: Shared atomic file write, backup, and safe-delete utility across settings, checkpoints, profiles, and IPC discovery files.
  - **Responsibilities**: Writes temp files (`CreateNew`, optional `UnixFileMode` `0600`, `flushToDisk`), atomically replaces targets via `File.Move(..., overwrite: true)`, backs up unreadable files (`TryBackUp`/`HasBackup`), and safely deletes read-only files (`TryDelete`).
  - **Callers**: `AppSettings`, `AppSettingsBackend`, `OpDownloadResume`, `ProfileStore`, `AutomationBridgeServer`.
  - **Callees**: `System.IO.File`, `System.IO.FileStream`.

- **Name**: [Src/HackPDM.Core/Configuration/AppSettings.cs](Src/HackPDM.Core/Configuration/AppSettings.cs) (`AppSettingsJsonContext`, `ISettingsProvider`, `JsonFileSettingsProvider`)
  - **Purpose**: Thread-safe, cross-process-synchronized JSON file replacement for UWP/WinUI `LocalSettings` (`<Config>/settings.json`).
  - **Callers**: `AppSettingsBackend.cs`, `AppSettingsStore.cs`, `HackDefaults`, `OdooDefaults`, `CoreAutomationCommands.Vault.cs`, `JsonFileSettingsProviderTests`.
  - **Callees**: `AppDataPaths`, `AtomicFileStore`, `HackLogger`, `System.Threading.Mutex`, `System.Text.Json`.

- **Name**: [Src/HackPDM.Core/Configuration/ColorNames.cs](Src/HackPDM.Core/Configuration/ColorNames.cs) (`ColorNames`)
  - **Purpose**: Maps legacy named UI status/accent colors and parses hex/named strings to packed ARGB integers.
  - **Callers**: `UiSettings`, `Converters.cs`, `UiHelpers.cs`.
  - **Callees**: `System.Globalization`.

- **Name**: [Src/HackPDM.Core/Configuration/DiagnosticsBundleExporter.cs](Src/HackPDM.Core/Configuration/DiagnosticsBundleExporter.cs) (`DiagnosticsBundleOptions`, `DiagnosticsBundleResult`, `DiagnosticsBundleExporter`)
  - **Purpose**: Atomically exports size-budgeted, secret-redacted ZIP bundles containing rolling logs, crash dumps, configuration JSON, and runtime summary metadata.
  - **Callers**: `Src/HackPDM/Settings/AboutUpdatesViewModel.cs`, `DiagnosticsBundleExporterTests`.
  - **Callees**: `HackLogger`, `AppDataPaths`, `AtomicFileStore`, `LogRedactor`, `SingleInstanceGuard`, `System.IO.Compression.ZipArchive`.

- **Name**: [Src/HackPDM.Core/Configuration/HackDefaults.cs](Src/HackPDM.Core/Configuration/HackDefaults.cs) (`AppDataPaths`, `HackDefaults`, `DisposeAction`)
  - **Purpose**: Resolves platform-standard configuration/data directories (`AppDataPaths` honoring `HACKPDM_CONFIG_DIR` / `HACKPDM_DATA_DIR`), stores client workspace/behavioral defaults (`PwaPathAbsolute`, `PwaPathRelative`, `PersistDownloadResume`), and provides lightweight `DisposeAction`.
  - **Callers**: `AppComposition`, `AppSettings`, `HackLogger`, `AutomationOptions`, `PwaPaths`, `OpDownloadResume`, `CoreAutomationCommands.*`, `QueryTree`, `QueryEntryList`, `OpCommit`, `ProfileStore`, `HackSettingsViewModel`.
  - **Callees**: `ISettingsProvider`, `PdmConstants`.

- **Name**: [Src/HackPDM.Core/Configuration/HackLogger.cs](Src/HackPDM.Core/Configuration/HackLogger.cs) (`HackLogLevel`, `LogRedactor`, `HackLogger`)
  - **Purpose**: Asynchronous rolling file logger (`<Data>/logs/hackpdm-yyyyMMdd.log`, 10 MiB rotation, 10 files, `HACKPDM_LOG_LEVEL`) with secret/credential redaction (`LogRedactor`) and crash-dump diagnostics (`WriteCrashDump`).
  - **Callers**: Used across `HackPDM.Core` and `Src/HackPDM`, `CoreAutomationCommands.Vault` (`logs.tail`), `HackLoggerTests`.
  - **Callees**: `AppDataPaths`, `System.Threading.Channels`.

- **Name**: [Src/HackPDM.Core/Configuration/HackSettingsPolicy.cs](Src/HackPDM.Core/Configuration/HackSettingsPolicy.cs) (`HackSettingsPolicy`)
  - **Purpose**: Pure WinUI-free folder path validation, symlink-aware normalization, PWA/Temp overlap detection, and vault-change comparison rules.
  - **Callers**: `Src/HackPDM/Settings/HackSettingsRules.cs`, `ProfileStore`, `UiAutomationCommands.Workflows.cs`, `HackSettingsPolicyTests`.
  - **Callees**: `PwaPaths`.

- **Name**: [Src/HackPDM.Core/Configuration/SingleInstanceGuard.cs](Src/HackPDM.Core/Configuration/SingleInstanceGuard.cs) (`SingleInstanceGuard`)
  - **Purpose**: Cross-platform single-instance exclusive file lock (`hackpdm.instance.lock`) keyed by `AppDataPaths.Data`, bypassable via `HACKPDM_ALLOW_MULTI_INSTANCE=1`.
  - **Callers**: `Src/HackPDM/App.xaml.cs`, `DiagnosticsBundleExporter`, `SingleInstanceGuardTests`.
  - **Callees**: `AppDataPaths`, `System.IO.FileStream`.

- **Name**: [Src/HackPDM.Core/Configuration/UiLockPolicy.cs](Src/HackPDM.Core/Configuration/UiLockPolicy.cs) (`WindowLockPolicy`, `ShellShortcutKind`, `ShellFocusTarget`, `UiLockPolicy`)
  - **Purpose**: Pure WinUI-free policy rules governing window lock classification, nav-rail/shortcut gating (`Alt+S` remains allowed), focus eviction, modal status activation, and lock tooltips.
  - **Callers**: `Src/HackPDM/Windowing/UiLockRules.cs`, `Src/HackPDM/Shell/HomeView.xaml.cs`, `Src/HackPDM/Dialogs/DialogService.cs`, `UiLockPolicyTests`.
  - **Callees**: `WindowPresetKeys` (`UiSettings`).

- **Name**: [Src/HackPDM.Core/Configuration/UiSettings.cs](Src/HackPDM.Core/Configuration/UiSettings.cs) (`Vector4<T>`, JSON converters, layout/column/theme/font enums, `UiFontFamily`, `WindowPresetKeys`, `OdooEntryColumns`, `ColorSettingsData`, `WindowConfigData`, `WindowSettingsData`, `WorkspaceLayoutSettings`, `AccessibilitySettings`, `AppUiConfig`, `AppUiConfigJsonContext`)
  - **Purpose**: Defines the AOT source-generated UI/workspace/accessibility/typography/window/color configuration schema stored in `ui-config.json`.
  - **Callers**: `AppSettingsBackend.cs`, `AppSettingsStore.cs`, `WindowPresetRules.cs`, `WindowStateTracker.cs`, `AccessibilityService.cs`, `LayoutRules.cs`, `ColumnRules.cs`, `Themes/*`, `Settings/*`.
  - **Callees**: `ThemeSettings`, `GraphTheme`, `ColorNames`, `PdmConstants`.

### 4.4 Cross-Platform Credentials (`Src/HackPDM.Core/Credentials/`)

- **Name**: [Src/HackPDM.Core/Credentials/ICredentialStore.cs](Src/HackPDM.Core/Credentials/ICredentialStore.cs) (`StoredCredential`, `ICredentialStore`, `CredentialSecretPayload`, `CredentialEntry`, `CredentialJsonContext`, `CredentialSecret`)
  - **Purpose**: Defines the OS credential store abstraction (`Read`, `Write`, `Delete`) and shared AOT-safe UTF-8 JSON credential payload serializer.
  - **Callers**: `CrossPlatformCredentialManager`, `WindowsCredentialStore`, `MacKeychainStore`, `SecretServiceStore`, `CredentialStoreTests`.
  - **Callees**: `System.Text.Json`.

- **Name**: [Src/HackPDM.Core/Credentials/CrossPlatformCredentialManager.cs](Src/HackPDM.Core/Credentials/CrossPlatformCredentialManager.cs) (`CrossPlatformCredentialManager`, `WindowsCredentialStore`)
  - **Purpose**: Fail-closed OS keychain manager with session-only in-memory fallback (no plaintext or encrypted credential files written to disk).
  - **Responsibilities**: Routes Windows → `WindowsCredentialStore` (`Meziantou.Framework.Win32.CredentialManager`), macOS → `MacKeychainStore`, Linux/FreeBSD → `SecretServiceStore`. When no OS keychain is available, the keychain write fails, or `HACKPDM_CREDENTIAL_STORE=memory` is set, fails closed to an in-memory session-only store and sets `IsDegraded` / `DegradedWarning`; migrates session-held credentials back to the OS keychain on read once reachable.
  - **Callers**: `OdooDefaults`, `OdooSettingsViewModel`, `ProfileManagerViewModel`, `CredentialStoreTests`.
  - **Callees**: `MacKeychainStore`, `SecretServiceStore`, `ICredentialStore`, `Meziantou.Framework.Win32.CredentialManager`, `HackLogger`.

- **Name**: [Src/HackPDM.Core/Credentials/MacKeychainStore.cs](Src/HackPDM.Core/Credentials/MacKeychainStore.cs) (`MacKeychainStore`)
  - **Purpose**: `ICredentialStore` adapter calling macOS `Security.framework` and `CoreFoundation.framework` P/Invoke APIs (`SecItemAdd`, `SecItemCopyMatching`, `SecItemUpdate`, `SecItemDelete`).
  - **Callers**: `CrossPlatformCredentialManager`, `CredentialStoreTests`.
  - **Callees**: `Security.framework`, `CoreFoundation.framework`, `CredentialSecret`, `HackLogger`.

- **Name**: [Src/HackPDM.Core/Credentials/SecretServiceStore.cs](Src/HackPDM.Core/Credentials/SecretServiceStore.cs) (`SecretServiceStore`)
  - **Purpose**: `ICredentialStore` adapter calling Linux `libsecret-1.so.0` and `libglib-2.0.so.0` via P/Invoke (`org.hackpdm.Credential` schema, `secret_password_{store,lookup,clear}_sync`).
  - **Callers**: `CrossPlatformCredentialManager`, `CredentialStoreTests`.
  - **Callees**: `libsecret-1.so.0`, `libglib-2.0.so.0`, `CredentialSecret`, `HackLogger`.

### 4.5 Dependency Graph Engine (`Src/HackPDM.Core/Graph/`)

- **Name**: [Src/HackPDM.Core/Graph/DependencyGraph.cs](Src/HackPDM.Core/Graph/DependencyGraph.cs) (`GraphDirection`, `GraphNode`, `GraphEdge`, `DependencyGraph`, `DependencyGraphLoader`)
  - **Purpose**: Immutable graph domain models and Odoo RPC loader (`hp.entry.dependency_graph`).
  - **Callers**: `GraphFilter`, `GraphLayout`, `CoreAutomationCommands.Vault` (`graph.load`), `FileManagerState`, `Src/HackPDM/Graph/*`, `DependencyGraphLoaderTests`, `Graph*Tests`.
  - **Callees**: `OdooRpc`, `OdooValues` (`OdooRow`).

- **Name**: [Src/HackPDM.Core/Graph/GraphLayoutModels.cs](Src/HackPDM.Core/Graph/GraphLayoutModels.cs) (`LayoutOptions`, `NodeBox`, `EdgeRoute`, `GraphLayoutResult`)
  - **Purpose**: Holds configuration options and geometric outputs for graph arrangement.
  - **Callers**: `GraphLayout`, `GraphLayerAssigner`, `GraphCoordinateAssigner`, `GraphEdgeRouter`, `LinkPath`, `LinkRaster`, `Src/HackPDM/Graph/*`.
  - **Callees**: `DependencyGraph`.

- **Name**: [Src/HackPDM.Core/Graph/GraphLayout.cs](Src/HackPDM.Core/Graph/GraphLayout.cs) (`GraphLayout`)
  - **Purpose**: Executes the Sugiyama-style layered DAG/cyclic graph layout pipeline and computes size-scaled box geometry.
  - **Callers**: `DependencyGraphViewModel`, `NodeGraphView`, `GraphLayoutTests`.
  - **Callees**: `GraphLayerAssigner`, `GraphCrossingMinimizer`, `GraphCoordinateAssigner`, `GraphEdgeRouter`, `GraphLayoutModels`, `GraphTheme`, `DependencyGraph`.

- **Name**: [Src/HackPDM.Core/Graph/GraphLayerAssigner.cs](Src/HackPDM.Core/Graph/GraphLayerAssigner.cs) (`GraphLayerAssigner`)
  - **Purpose**: Cycle removal and longest-path / balanced layer assignment with cycle depth guards.
  - **Callers**: `GraphLayout`.
  - **Callees**: `DependencyGraph`.

- **Name**: [Src/HackPDM.Core/Graph/GraphCrossingMinimizer.cs](Src/HackPDM.Core/Graph/GraphCrossingMinimizer.cs) (`GraphCrossingMinimizer`)
  - **Purpose**: Barycenter/median sweep and adjacent-swap edge crossing minimization across layers including dummy corridor nodes.
  - **Callers**: `GraphLayout`.
  - **Callees**: `GraphLayoutModels`.

- **Name**: [Src/HackPDM.Core/Graph/GraphCoordinateAssigner.cs](Src/HackPDM.Core/Graph/GraphCoordinateAssigner.cs) (`GraphCoordinateAssigner`)
  - **Purpose**: Computes concrete `(X, Y)` node and dummy-bend positions avoiding overlap and separating disconnected components.
  - **Callers**: `GraphLayout`.
  - **Callees**: `GraphLayoutModels`.

- **Name**: [Src/HackPDM.Core/Graph/GraphEdgeRouter.cs](Src/HackPDM.Core/Graph/GraphEdgeRouter.cs) (`GraphEdgeRouter`, `EdgeChain`)
  - **Purpose**: Converts dummy-node chains and back edges into smooth/corridor-routed polyline/cubic waypoints and arrow tips.
  - **Callers**: `GraphLayout`.
  - **Callees**: `GraphLayoutModels`.

- **Name**: [Src/HackPDM.Core/Graph/GraphFilter.cs](Src/HackPDM.Core/Graph/GraphFilter.cs) (`GraphLimits`, `FilteredGraph`, `GraphFilter`)
  - **Purpose**: Prunes dependency graphs by depth, per-node child breadth, and target `paths_to` reachability.
  - **Callers**: `DependencyGraphViewModel`, `GraphFilterTests`.
  - **Callees**: `DependencyGraph`.

- **Name**: [Src/HackPDM.Core/Graph/GraphTheme.cs](Src/HackPDM.Core/Graph/GraphTheme.cs) (`HeaderStyle`, `LinkStyle`, `NodeKind`, `GraphPalette`, `GraphForm`, `GraphTheme`, `GraphThemes`)
  - **Purpose**: Derives dependency graph visual styles from `ThemePresets` and `ThemeSettings`.
  - **Callers**: `GraphLayout`, `LinkRaster`, `UiSettings`, `ThemeService`, `Src/HackPDM/Graph/*`.
  - **Callees**: `ThemePresets`, `MaterialRoles`, `ThemeSettings`, `ColorNames`.

- **Name**: [Src/HackPDM.Core/Graph/LinkPath.cs](Src/HackPDM.Core/Graph/LinkPath.cs) (`ILinkPathSink`, `LinkPath`)
  - **Purpose**: Converts routed `EdgeRoute` waypoints into Bezier/line geometry emitted into an `ILinkPathSink`.
  - **Callers**: `LinkRaster`, `NodeGraphView`.
  - **Callees**: `GraphLayoutModels`, `GraphTheme`.

- **Name**: [Src/HackPDM.Core/Graph/LinkRaster.cs](Src/HackPDM.Core/Graph/LinkRaster.cs) (`LinkRasterRequest`, `RasterBox`, `LinkRasterImage`, `LinkRaster`)
  - **Purpose**: Off-thread CPU software rasterizer drawing dependency graph grid lines, node fill masks, and anti-aliased edge curves into premultiplied BGRA buffers (`ArrayPool<byte>.Shared`).
  - **Callers**: `NodeGraphView`.
  - **Callees**: `LinkPath`, `GraphLayoutModels`, `GraphTheme`, `System.Buffers.ArrayPool<byte>`.

### 4.6 Odoo Transport & Typed Models (`Src/HackPDM.Core/Odoo/`)

- **Name**: [Src/HackPDM.Core/Odoo/OdooTransport.cs](Src/HackPDM.Core/Odoo/OdooTransport.cs) (`JsonRpcRequest`, `JsonRpcParams`, `JsonRpcResponse`, `JsonRpcError`, `JsonRpcData`, `OdooTransport`, `PooledBufferWriter`, `PooledJsonContent`)
  - **Purpose**: Reflection-free JSON-RPC 2.0 wire envelopes, pooled streaming serializer, and Werkzeug HTTP/1.0-tolerant `SocketsHttpHandler` pipeline.
  - **Responsibilities**: Serializes requests into `PooledBufferWriter` / `PooledJsonContent` (including zero-copy `ReadOnlyMemory<byte>` base64 chunks), exposes `OptionalString` / `TryKind` JSON helpers, parses RPC responses directly without `JsonElement.Clone()` via `ParseRpcResult<T>`, and handles HTTP/1.0 connection closes cleanly.
  - **Callers**: `OdooRpc`, `ClientUpdate`, `RpcConnectionReuseTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `SocketsHttpHandler`, `System.Text.Json`, `OdooDomain`, `OdooValues`, `HackLogger`.

- **Name**: [Src/HackPDM.Core/Odoo/OdooEndpoint.cs](Src/HackPDM.Core/Odoo/OdooEndpoint.cs) (`OdooEndpoint`, `OdooConnection`)
  - **Purpose**: Parses, normalizes, and security-validates Odoo server addresses, ports, schemes, and URLs.
  - **Callers**: `OdooDefaults`, `OdooRpc`, `ProfileManagerViewModel`, `OdooSettingsRules`, `OdooSettingsViewModel`, `OdooEndpointTests`.
  - **Callees**: `System.Uri`, `System.Net.IPAddress`.

- **Name**: [Src/HackPDM.Core/Odoo/OdooDefaults.cs](Src/HackPDM.Core/Odoo/OdooDefaults.cs) (`OdooConnectionSettings`, `OdooLookupCache`, `OdooDefaults`)
  - **Purpose**: Holds active Odoo session credentials, connection configuration, workstation node registration, and cached server lookup tables.
  - **Responsibilities**: Manages `OdooUrl`, `OdooDb`, `OdooUser`, `OdooPass` (persisted via `CrossPlatformCredentialManager`), `OdooId`, `MyNode`, and `OdooLookupCache` (`HpNodes`, `MyNode`, `HpDirectoryRoot`, `HpUsers`, `HpProperties`, `HpTypes`, `HpCategories`, `HpEntryNameFilters`, `HpSettings`, `RestrictTypes`, `RestrictProperties`, `EnforceSandboxIsolation`, `ProtocolVersion`, `ClientReleasesJson`, `SwApi`, `MaxBatchSize`, `MaxConcurrency`, `ExtToType`, `ExtToCat`, `ExtToProp`, `IdToProp`, `IdToUser`, `NameToCategory`); serializes concurrent `InitializeLoginAsync` calls.
  - **Callers**: `AppComposition`, `OdooRpc`, `LoginSession`, `ProfileStore`, `PdmWorkflowService`, `Ops/*`, `Queries/*`, `CoreAutomationCommands*`, `Src/HackPDM/Login/*`, `Src/HackPDM/Settings/*`, `HackPDM.Tests`.
  - **Callees**: `OdooRpc`, `OdooEndpoint`, `CrossPlatformCredentialManager`, `HpLookupModels`, `HpDirectory`, `ISettingsProvider`, `HackLogger`.

- **Name**: [Src/HackPDM.Core/Odoo/OdooDomain.cs](Src/HackPDM.Core/Odoo/OdooDomain.cs) (`Operators`, `OperatorNames`, `DomainTerm`, `OdooDomain`)
  - **Purpose**: Fluent immutable builder for Odoo prefix-notation search domains (`[field, op, value]`, `&`, `|`, `!`).
  - **Callers**: `OdooRpc`, `HpRecord`, `HpDirectory`, `OpCommit`, `OpCommitStaging`, `OpCheckout`, `OpDelete`, `QuerySearch`, `QueryDependencies`, `CoreAutomationCommands.Vault`, `SearchRules`, `OdooDomainTests`, `EntrySearchDomainTests`.
  - **Callees**: None.

- **Name**: [Src/HackPDM.Core/Odoo/OdooRpc.cs](Src/HackPDM.Core/Odoo/OdooRpc.cs) (`OdooRpc`)
  - **Purpose**: High-level static RPC client wrapping `/jsonrpc` calls (`common.login`, `common.version`, `object.execute`) with zero-`Clone()` streaming parsing, idempotent transport retries, and chunked fetching.
  - **Callers**: `OdooDefaults`, `HpRecord` & subclasses, `DependencyGraphLoader`, `Ops/*`, `Queries/*`, `ContentTransfer`, `VersionFileService`, `PdmWorkflowService`, `CoreAutomationCommands*`, `HackPDM.Tests`.
  - **Callees**: `OdooTransport`, `OdooEndpoint`, `OdooValues`, `OdooDefaults`, `OdooDomain`, `OperationPauseController`, `HackLogger`.

- **Name**: [Src/HackPDM.Core/Odoo/OdooSettingsPolicy.cs](Src/HackPDM.Core/Odoo/OdooSettingsPolicy.cs) (`CredentialPersistenceAction`, `EndpointValidationResult`, `CredentialSavePlan`, `OdooSettingsPolicy`)
  - **Purpose**: Pure WinUI-free Odoo endpoint validation/normalization, plain-HTTP confirmation detection, credential save/delete planning, and settings diff rules.
  - **Callers**: `Src/HackPDM/Settings/OdooSettingsRules.cs`, `ProfileStore`, `UiAutomationCommands.Workflows.cs`, `OdooSettingsPolicyTests`.
  - **Callees**: `OdooEndpoint`.

- **Name**: [Src/HackPDM.Core/Odoo/OdooValues.cs](Src/HackPDM.Core/Odoo/OdooValues.cs) (`Result<T>`, `OdooException`, `OdooRow`, `OdooValues`)
  - **Purpose**: Shared error-value envelope (`Result<T>`), RPC exception type, row dictionary (`OdooRow`), and strict wire-value codecs (treating Odoo `false` safely as null).
  - **Callers**: `OdooRpc`, `OdooTransport`, `HpRecord` & subclasses, `Queries/*`, `Ops/*`, `DependencyGraphLoader`, `CoreAutomationCommands*`, `OdooRowParsingTests`.
  - **Callees**: `HpRecord` (`Many2One`, `Many2Many`).

- **Name**: [Src/HackPDM.Core/Odoo/Models/HpRecord.cs](Src/HackPDM.Core/Odoo/Models/HpRecord.cs) (`HpModel`, `Many2One`, `MultiRecord`, `Many2Many`, `One2Many`, `IOdooModel<TSelf>`, `HpRecordBase`, `HpRecord<T>`, `RecordIds`, `FieldSelection`, `Repository<T>`, `RemoteEntryDto`, `SubdirectoryDto`, `LastAvailableDirectory`)
  - **Purpose**: Base Active-Record/Repository ORM machinery and lightweight DTOs mapping Odoo `hp.*` records without reflection.
  - **Callers**: All `Hp*` models, `Ops/*`, `Queries/*`, `OdooDefaults`, `OdooRowParsingTests`.
  - **Callees**: `OdooRpc`, `OdooValues`, `OdooDomain`.

- **Name**: [Src/HackPDM.Core/Odoo/Models/HpDirectory.cs](Src/HackPDM.Core/Odoo/Models/HpDirectory.cs) (`DirectSubdirectoryDto`, `DirectoryDeleteResult`, `HpDirectory`)
  - **Purpose**: Typed ORM model and RPC adapter for Odoo `hp.directory`.
  - **Responsibilities**: Maps directory fields (`name`, `parent_path`, `parent_id`, `default_cat`, `deleted`, `sandboxed`); wraps `get_children_directories_by_id`, `GetDirectSubdirectoriesAsync` (direct child query + batched grandchild check returning `HasChildren`), `get_entries`, `get_all_entry_ids`, `last_available_directory`, recursive `CreateNew`, `LogicalDeleteAsync` (`logical_delete`), `PermanentDeleteAsync` (`permanent_delete`), and `RestoreAsync` (`restore`).
  - **Callers**: `OdooDefaults`, `QueryTree`, `QueryEntryList`, `QuerySearch`, `PdmWorkflowService`, `OpCommit`, `OpDelete`, `CoreAutomationCommands.Vault`, `PathAndTreeCaseTests`.
  - **Callees**: `HpRecord<HpDirectory>`, `OdooRpc`, `OdooDomain`, `PwaPaths`.

- **Name**: [Src/HackPDM.Core/Odoo/Models/HpEntry.cs](Src/HackPDM.Core/Odoo/Models/HpEntry.cs) (`HpEntry`)
  - **Purpose**: Typed ORM model for Odoo `hp.entry` (`name`, `dir_id`, `type_id`, `cat_id`, `latest_version_id`, `checkout_user`, `checkout_node`, `deleted`, `windows_complete_name`, `latest_release_id`).
  - **Callers**: `OpCommit`, `OpCommitStaging`, `OpCheckout`, `OpDelete`, `QueryDependencies`, `QueryEntryDetails`, `QuerySearch`, `OdooRowParsingTests`, `PdmDeleteOperationsValidationTests`.
  - **Callees**: `HpRecord<HpEntry>`, `PwaPaths`.

- **Name**: [Src/HackPDM.Core/Odoo/Models/HpLookupModels.cs](Src/HackPDM.Core/Odoo/Models/HpLookupModels.cs) (`HpCategory`, `HpEntryNameFilter`, `HpNode`, `HpProperty`, `HpRecordStaged`, `HpSetting`, `HpType`, `HpUser`, `HpVersionRelationship`, `IrAttachment`)
  - **Purpose**: Typed ORM models for Odoo lookup/configuration tables, staged commit records, file relationships, and attachments.
  - **Callers**: `OdooDefaults`, `OpCommitStaging`, `QueryDependencies`, `QueryEntryList`, `QueryEntryDetails`, `QuerySearch`, `RowModels`, `OdooFileTypeManagerViewModel`, `OdooIntegrationTests`.
  - **Callees**: `HpRecord<T>`, `OdooRpc`, `OdooValues`.

- **Name**: [Src/HackPDM.Core/Odoo/Models/HpPDMCommit.cs](Src/HackPDM.Core/Odoo/Models/HpPDMCommit.cs) (`HpPDMCommit`)
  - **Purpose**: Typed ORM model and atomic server-commit execution coordinator (`hp.pdm.commit`: `CreateCommitAsync`, `start_commit` with `ReadOutcomeAsync` recovery, `clear_commit`).
  - **Callers**: `OpCommitStaging`, `OpCommit`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `HpRecord<HpPDMCommit>`, `OdooRpc`, `OdooDefaults`, `HackLogger`.

- **Name**: [Src/HackPDM.Core/Odoo/Models/HpVersion.cs](Src/HackPDM.Core/Odoo/Models/HpVersion.cs) (`HpVersion`)
  - **Purpose**: Typed ORM model for Odoo `hp.version` (immutable committed file snapshot; excludes `preview_image`/`file_contents` in `UsualExcludedFields`, derives `WinPathway`).
  - **Callers**: `VersionFileService`, `OpDownload`, `OpCheckout`, `OpCommit`, `OpCommitStaging`, `QueryDependencies`, `QueryEntryDetails`, `CoreAutomationCommands.*`, `OdooRowParsingTests`, `VersionPreviewTests`.
  - **Callees**: `HpRecord<HpVersion>`, `PwaPaths`, `OdooValues`.

- **Name**: [Src/HackPDM.Core/Odoo/Models/HpVersionProperty.cs](Src/HackPDM.Core/Odoo/Models/HpVersionProperty.cs) (`HpVersionProperty`)
  - **Purpose**: Typed ORM model for Odoo `hp.version.property` (SolidWorks/CAD custom metadata on a version; constructs staged rows via `FromSwProperty`).
  - **Callers**: `OpCommitStaging`, `QueryEntryDetails`, `QuerySearch`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `HpRecord<HpVersionProperty>`, `PdmEnums` (`PropertyType`), `OdooDefaults`.

### 4.7 PDM Domain Engine (`Src/HackPDM.Core/Pdm/`)

- **Name**: [Src/HackPDM.Core/Pdm/PdmEnums.cs](Src/HackPDM.Core/Pdm/PdmEnums.cs) (`FileStatus`, `EntryReturnType`, `EntryReprType`, `ChecksumType`, `HackResult`, `PropertyType`, `StatusMessage`, `NavigatePageMenu`, `DialogResult`, `MessageBoxButtons`, `MessageBoxIcon`, `ProfileStatusCategory`, `PdmConstants`, `ByteSize`)
  - **Purpose**: Shared PDM domain enumerations, constants, UI navigation/dialog enums, and byte-size formatting helpers.
  - **Responsibilities**: Defines `FileStatus` codes (`Ok`, `Cm`, `Co`, `Lm`, `Nv`, `Lo`, `Ro`, `Dt`, `Ft`, `If`, `Ds`, `NoVersions`, `Unknown`), `HackResult` flags (including `SandboxedDependency`), `PdmConstants` (tab keys, `ClientVersionKey`, `ClientLatestVersionKey`, `ClientDownloadUrlKey`, `ClientDownloadSha256Key`, `ClientReleasesJsonKey`, `ProtocolVersionKey`, `SwKeyName`, `RestrictPropKey`, `RestrictTypesKey`, `EnforceSandboxIsolationKey`, temp paths), and dialog/status enums.
  - **Callers**: Used across `HackPDM.Core.*`, `Src/HackPDM/*`, `HackPDM.Tests`.
  - **Callees**: None.

- **Name**: [Src/HackPDM.Core/Pdm/Checksums.cs](Src/HackPDM.Core/Pdm/Checksums.cs) (`Checksums`)
  - **Purpose**: Computes canonical lowercase SHA-1 hex digests for local files and byte buffers (`EmptySha1`, `FileShare.ReadWrite | Delete` retries).
  - **Callers**: `HackFile`, `ContentTransfer`, `VersionFileService`, `QueryEntryList`, `OpCheckout`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `System.Security.Cryptography.SHA1`.

- **Name**: [Src/HackPDM.Core/Pdm/PwaPaths.cs](Src/HackPDM.Core/Pdm/PwaPaths.cs) (`PwaPaths`)
  - **Purpose**: Bidirectional path translation and traversal/symlink-escape security guard between Odoo vault paths and the local working folder.
  - **Callers**: `HackFile`, `LocalFileWriter`, `SwReferenceResolver`, `Ops/*`, `Queries/*`, `EntryFileService`, `CoreAutomationCommands.*`, `Src/HackPDM/FileManager/*`, `PathConversionTests`, `WorkingFolderTests`, `PathAndTreeCaseTests`.
  - **Callees**: `HackDefaults`, `OdooDefaults`, `HackLogger`.

- **Name**: [Src/HackPDM.Core/Pdm/LocalFileWriter.cs](Src/HackPDM.Core/Pdm/LocalFileWriter.cs) (`FileOps`, `LocalFileWriter`)
  - **Purpose**: Local filesystem enumeration/attribute utilities (`FileOps`) and PDM checkout-aware atomic local file placement (`LocalFileWriter`).
  - **Callers**: `QueryTree`, `QueryEntryList`, `QuerySearch`, `DependencyScanner`, `ContentTransfer`, `VersionFileService`, `OpCheckout`, `OpCommit`, `EntryFileService`, `PathCopyRules`, `HackLoggerTests`, `WorkingFolderTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `PwaPaths`, `AtomicFileStore`, `HackLogger`.

- **Name**: [Src/HackPDM.Core/Pdm/HackFile.cs](Src/HackPDM.Core/Pdm/HackFile.cs) (`HackFile`)
  - **Purpose**: Represents a local/vault file snapshot with lazy or eager SHA-1 checksum, timestamps, extension, and relative path identity.
  - **Callers**: `DependencyScanner`, `OpCommit`, `OpCommitStaging`, `QueryEntryList`, `PdmWorkflowService`, `CoreAutomationCommands`, `HackFileConstructionTests`, `CommitDirectorySegmentsTests`, `PdmWorkflowTests`.
  - **Callees**: `PwaPaths`, `Checksums`, `OdooDefaults`, `HackLogger`.

- **Name**: [Src/HackPDM.Core/Pdm/DirectoryNode.cs](Src/HackPDM.Core/Pdm/DirectoryNode.cs) (`DirectoryRef`, `DirectoryNode`, `DirectoryTreeMerger`)
  - **Purpose**: Hierarchical directory tree model representing merged remote Odoo directories and local workspace folders, supporting both full-tree and lazy layer merging.
  - **Responsibilities**: Tracks `Name`, `DirectoryId` (`0` = local-only), `ExistsLocally`, `ChildrenLoaded`, `HasChildrenHint`, `HasSubfolders`, child nodes, recursive counts, case-insensitive subtree lookup/filtering, in-place layer replacement preserving already-loaded subtrees (`MergeChildrenLayer`), and watcher mutations (`EnsureLocalPath`, `MarkLocalDeleted`, `DirectoryTreeMerger`).
  - **Callers**: `QueryTree`, `FileManagerState`, `LocalFileWatcher`, `CoreAutomationCommands.Vault`, `Controls/TreeData.cs`, `FileManager/*`, `Graph/*`, `EntryStatusAndTreeTests`, `PathAndTreeCaseTests`.
  - **Callees**: `PwaPaths`.

- **Name**: [Src/HackPDM.Core/Pdm/EntryActionRules.cs](Src/HackPDM.Core/Pdm/EntryActionRules.cs) (`EntryActionRules`)
  - **Purpose**: Pure stateless action-eligibility rules for entries, directories, history versions, search results, and dependency graph nodes across all `FileStatus` values and lock states.
  - **Callers**: `Src/HackPDM/FileManager/ActionRules.cs`, `HackFileManagerViewModel.Commands.cs`, `SearchPolicy`, `SearchOdooViewModel`, `GraphViewRules`, `EntryActionRulesTests`.
  - **Callees**: `PdmEnums`, `RowModels`, `DirectoryNode`, `DependencyGraph`.

- **Name**: [Src/HackPDM.Core/Pdm/EntryStatusResolver.cs](Src/HackPDM.Core/Pdm/EntryStatusResolver.cs) (`EntryStatusResolver`, `EntryOpenTarget`, `FileStatusPolicy`, `PreviewImageValidator`)
  - **Purpose**: Pure status classification rules, filename filter matching (`IsFilteredName`), open-action target selection, and magic-byte image validation for previews (PNG/JPEG/BMP/GIF/WebP, <= 4 MiB).
  - **Callers**: `QueryEntryList`, `QueryEntryDetails`, `EntryFileService`, `OpCommit`, `DependencyScanner`, `EntryStatusAndTreeTests`, `PreviewImageValidatorTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `PdmEnums`, `Checksums`, `HackFile`, `OdooDefaults`.

- **Name**: [Src/HackPDM.Core/Pdm/TransferThrottle.cs](Src/HackPDM.Core/Pdm/TransferThrottle.cs) (`TransferRateTracker`, `TransferThrottle`, `InterleavedDownloadQueue`)
  - **Purpose**: Dynamically tunes RPC batch byte/file budgets (`<= 50` files, `512 KiB`–`16 MiB` RAM-tiered), chunk sizes (`<= 8 MiB`), and interleaved download ordering targeting `2.0s/RPC`.
  - **Callers**: `OpDownload`, `VersionFileService`, `ContentTransfer`, `TransferProgressModel`, `PauseAndDownloadResumeTests`.
  - **Callees**: `HpVersion`, `ContentTransfer`.

- **Name**: [Src/HackPDM.Core/Pdm/ContentTransfer.cs](Src/HackPDM.Core/Pdm/ContentTransfer.cs) (`ContentTransfer`)
  - **Purpose**: Chunked RPC upload (`hp.upload`) and chunked RPC download (`hp.version.read_contents`) for files `> ContentTransfer.InlineLimitBytes` (`4 MiB`), using pooled `ArrayPool<byte>` buffers and SHA-1 verification.
  - **Callers**: `OpCommitStaging`, `OpDownload`, `VersionFileService`, `PauseAndDownloadResumeTests`, `RpcAndWorkflowProductionTests`, `PdmWorkflowTests`.
  - **Callees**: `OdooRpc`, `OdooDefaults`, `Checksums`, `LocalFileWriter`, `TransferThrottle`, `OperationPauseController`, `ArrayPool<byte>`.

- **Name**: [Src/HackPDM.Core/Pdm/VersionFileService.cs](Src/HackPDM.Core/Pdm/VersionFileService.cs) (`VersionFileService`)
  - **Purpose**: Core version download execution, metadata-reusing inline/large batch transfer, checkout release (`ReleaseCheckoutsAsync`), and safe local file copy/move helpers.
  - **Callers**: `OpDownload`, `OpCheckout`, `OpCommit`, `EntryFileService`, `WorkingFolderTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `OdooRpc`, `HpVersion`, `ContentTransfer`, `TransferThrottle`, `Checksums`, `LocalFileWriter`, `PwaPaths`, `OperationPauseController`, `HackLogger`.

- **Name**: [Src/HackPDM.Core/Pdm/DependencyScanner.cs](Src/HackPDM.Core/Pdm/DependencyScanner.cs) (`BrokenDependency`, `DependencyScanner`)
  - **Purpose**: Recursively walks SolidWorks assemblies/drawings in the local vault before commit, resolving foreign paths with shared caching and reporting broken/missing/sandboxed references (`OutOfPWA`, `MissingFile`, `CorruptDepFile`, `SandboxedDependency`).
  - **Callers**: `PdmWorkflowService`, `SwReferenceResolverTests`, `WorkingFolderTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `SolidWorksUtil`, `SwContracts` (`SwDocumentTypes`, `SwDependencies`), `SwReferenceResolver`, `EntryStatusResolver`, `HackFile`, `LocalFileWriter` (`FileOps`), `PwaPaths`.

- **Name**: [Src/HackPDM.Core/Pdm/PathCopyPolicy.cs](Src/HackPDM.Core/Pdm/PathCopyPolicy.cs) (`PathCopyPolicy`)
  - **Purpose**: Pure-C# resolution and formatting of relative (breadcrumb/vault) and absolute local paths for folders and entries.
  - **Callers**: `Src/HackPDM/FileManager/PathCopyRules.cs`, `PathCopyPolicyTests`.
  - **Callees**: `PwaPaths`, `LocalFileWriter`, `RowModels`.

- **Name**: [Src/HackPDM.Core/Pdm/UpdateHandoffPolicy.cs](Src/HackPDM.Core/Pdm/UpdateHandoffPolicy.cs) (`UpdateDownloadAction`, `UpdateHandoffPolicy`)
  - **Purpose**: Pure WinUI-free server update evaluation (`ResolveServerUpdateInfo`), HTTP URL validation, Windows installer extension checks, and platform handoff prompt/error formatting.
  - **Callers**: `Src/HackPDM/Login/UpdateRules.cs`, `UpdateHandoffPolicyTests`.
  - **Callees**: `ClientUpdate`, `UpdateInfo`.

- **Name**: [Src/HackPDM.Core/Pdm/ClientUpdate.cs](Src/HackPDM.Core/Pdm/ClientUpdate.cs) (`VersionCheckResult`, `UpdateInfo`, `ClientUpdate`)
  - **Purpose**: Checks client compatibility against `hp.settings` (`client_version`, Schema-1 `client_releases_json` with `DefaultEdition = "lite"`, per-RID selection, and legacy scalar fallbacks), queries GitHub Releases, downloads installer/archive updates, and verifies SHA-256 checksums.
  - **Callers**: `HackUpdater`, `UpdateRules`, `AboutUpdatesViewModel`, `HackApp`, `Program`, `AutomationRegistry`, `CoreAutomationCommands.Vault`, `ClientUpdateTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `OdooTransport`, `OdooDefaults`, `HackDefaults`, `ShellLauncher`, `HttpClient`, `SHA256`.

### 4.8 PDM Operations (`Src/HackPDM.Core/Ops/`)

- **Name**: [Src/HackPDM.Core/Ops/OpRunner.cs](Src/HackPDM.Core/Ops/OpRunner.cs) (`IOp<TReq, TPlan, TOutcome, TRes>`, `OpRunResult<TRes>`, `OpRunOptions`, `OpContext`, `OpRunner`)
  - **Purpose**: Uniform four-phase operation execution runner (`PrepAsync` → `ExecuteAsync` → `FinishAsync`, plus `RollbackAsync`) centralizing `IPdmOperationLock`, pause/resume, cancellation linking, and `ILocalFileWatcher` suspension.
  - **Callers**: `PdmWorkflowService`.
  - **Callees**: `IPdmOperationLock`, `IOperationReporter`, `ILocalFileWatcher`, `OperationPauseController`, `AsyncHelper`, `HackLogger`.

- **Name**: [Src/HackPDM.Core/Ops/OpCheckout.cs](Src/HackPDM.Core/Ops/OpCheckout.cs) (`UnCheckoutSummary`, `OpCheckout`)
  - **Purpose**: Executes batched entry checkouts (`hp.version.checkout_entry` in chunks of `500`), checkout releases, and uncommitted local modification checks (`FindModifiedLocalPathsAsync`).
  - **Callers**: `PdmWorkflowService`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `OdooRpc`, `OdooDefaults`, `HpVersion`, `HpEntry`, `QueryDependencies`, `VersionFileService`, `LocalFileWriter` (`FileOps`).

- **Name**: [Src/HackPDM.Core/Ops/OpCommit.cs](Src/HackPDM.Core/Ops/OpCommit.cs) (`OpCommit`, `SwCommitMetadata`)
  - **Purpose**: Plans directory segmentation, pre-resolves server folders, coordinates parallel SolidWorks metadata extraction & staging, and commits atomically via `hp.pdm.commit`.
  - **Callers**: `PdmWorkflowService`, `CommitDirectorySegmentsTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `OpCommitStaging`, `QueryDependencies`, `HpDirectory`, `HpEntry`, `HpVersion`, `HpPDMCommit`, `SolidWorksUtil`, `SwFileReader`, `SwReferenceResolver`, `VersionFileService`, `HackFile`, `PwaPaths`, `LocalFileWriter` (`FileOps`).

- **Name**: [Src/HackPDM.Core/Ops/OpCommitStaging.cs](Src/HackPDM.Core/Ops/OpCommitStaging.cs) (`OpCommitStaging`)
  - **Purpose**: Builds and stages entry, version, dependency relationship, and SolidWorks property records (`StageMetadataAsync`) for a commit batch.
  - **Callers**: `OpCommit`, `SwFileReaderTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `HpPDMCommit`, `HpEntry`, `HpVersion`, `HpVersionProperty`, `HpLookupModels` (`HpRecordStaged`, `HpVersionRelationship`), `ContentTransfer`, `SolidWorksUtil`, `SwContracts`, `SwReferenceResolver`, `OdooRpc`, `PwaPaths`.

- **Name**: [Src/HackPDM.Core/Ops/OpDelete.cs](Src/HackPDM.Core/Ops/OpDelete.cs) (`OpDelete`)
  - **Purpose**: Executes logical delete/restore (`hp.entry.write`, `hp.directory.logical_delete`/`restore`), permanent admin deletion (`hp.entry.permanent_delete`, `hp.directory.permanent_delete`, with `forceReleased`), and released-item immutability error formatting.
  - **Callers**: `PdmWorkflowService`, `PdmDeleteOperationsValidationTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `OdooRpc`, `HpEntry`, `HpDirectory`, `OdooDomain`.

- **Name**: [Src/HackPDM.Core/Ops/OpDownload.cs](Src/HackPDM.Core/Ops/OpDownload.cs) (`OpDownload`, `DownloadSummary`)
  - **Purpose**: Orchestrates Get Latest, explicit version downloads, recursive dependency queries, RAM-aware adaptive batching, and resume checkpoint integration.
  - **Callers**: `PdmWorkflowService`, `QueryDependencies`, `PauseAndDownloadResumeTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `QueryDependencies`, `VersionFileService`, `ContentTransfer`, `TransferThrottle`, `OpDownloadResume` (`DownloadCheckpointTracker`), `HpEntry`, `HpVersion`, `OdooRpc`, `IOperationReporter`.

- **Name**: [Src/HackPDM.Core/Ops/OpDownloadResume.cs](Src/HackPDM.Core/Ops/OpDownloadResume.cs) (`DownloadResumeKind`, `DownloadResumeState`, `DownloadResumeJsonContext`, `OpDownloadResume`, `DownloadCheckpointTracker`)
  - **Purpose**: Atomically persists interrupted download checkpoints (`<Data>/download-resume.json` via `AtomicFileStore`) scoped by server URL + DB + user + vault root; throttles flushes (`2000ms` or `25` items).
  - **Callers**: `AppComposition`, `PdmWorkflowService`, `OpDownload`, `PauseAndDownloadResumeTests`.
  - **Callees**: `AppDataPaths`, `AtomicFileStore`, `HackDefaults`, `OdooDefaults`, `HackLogger`.

### 4.9 Read Queries (`Src/HackPDM.Core/Queries/`)

- **Name**: [Src/HackPDM.Core/Queries/QueryTree.cs](Src/HackPDM.Core/Queries/QueryTree.cs) (`IQueryTree`, `QueryTree`)
  - **Purpose**: Builds merged remote + local directory hierarchies via shallow/lazy layer fetching (`LoadRootLayerAsync`, `LoadChildrenLayerAsync`, `EnsurePathLoadedAsync`) or full subtree loading (`LoadAsync` → `Shape`).
  - **Callers**: `AppComposition`, `CoreAutomationCommands.Vault` (`dirs.tree`), `HackFileManagerViewModel`, `DependencyGraphViewModel`, `PathAndTreeCaseTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `HpDirectory`, `DirectoryNode`, `OdooDefaults`, `HackDefaults`, `PwaPaths`, `LocalFileWriter` (`FileOps`), `HackLogger`.

- **Name**: [Src/HackPDM.Core/Queries/QueryEntryList.cs](Src/HackPDM.Core/Queries/QueryEntryList.cs) (`EntryLoadProgress`, `IQueryEntryList`, `QueryEntryList`, `CachedChecksum`)
  - **Purpose**: Combines Odoo directory entries (`HpDirectory.GetEntriesAsync`) with local workspace files (`LoadAsync` → `Shape`) and resolves sync statuses with fast-path checksum skipping (`TryFastChecksum`) and bounded `10,000`-entry `_checksumCache`.
  - **Callers**: `AppComposition`, `CoreAutomationCommands.*`, `HackFileManagerViewModel.*`, `PathAndTreeCaseTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `HpDirectory`, `OdooDefaults`, `PwaPaths`, `Checksums`, `EntryStatusResolver`, `LocalFileWriter` (`FileOps`), `RowModels`, `HackLogger`.

- **Name**: [Src/HackPDM.Core/Queries/QueryEntryDetails.cs](Src/HackPDM.Core/Queries/QueryEntryDetails.cs) (`IQueryEntryDetails`, `QueryEntryDetails`)
  - **Purpose**: Loads entry detail tabs (History, Where Used, Dependents, Properties in 1 `related_browse` RPC, Version Info) without heavy blobs and reads/uploads preview images under `IPdmOperationLock`.
  - **Callers**: `AppComposition`, `CoreAutomationCommands.Vault`, `EntryDetailStore`, `HackFileManagerViewModel.Inspector.cs`, `DependencyGraphViewModel`, `RpcAndWorkflowProductionTests`, `PdmOperationLockTests`.
  - **Callees**: `HpEntry`, `HpVersion`, `HpVersionProperty`, `OdooRpc`, `OdooDefaults`, `OdooValues`, `IPdmOperationLock`, `EntryStatusResolver` (`PreviewImageValidator`), `SolidWorksUtil`, `RowModels`.

- **Name**: [Src/HackPDM.Core/Queries/QuerySearch.cs](Src/HackPDM.Core/Queries/QuerySearch.cs) (`EntrySearchQuery`, `IQuerySearch`, `QuerySearch`)
  - **Purpose**: Searches Odoo entries and the local workspace folder by filename, scope flags, and typed custom property filters (`hp.version.property`).
  - **Callers**: `AppComposition`, `CoreAutomationCommands.Vault` (`search.*`), `SearchOdooViewModel`, `EntrySearchDomainTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `OdooRpc`, `OdooDomain`, `OdooDefaults`, `QueryDependencies`, `HpEntry`, `HpVersionProperty`, `PwaPaths`, `LocalFileWriter` (`FileOps`), `RowModels`.

- **Name**: [Src/HackPDM.Core/Queries/QueryDependencies.cs](Src/HackPDM.Core/Queries/QueryDependencies.cs) (`QueryDependencies`)
  - **Purpose**: Batch-queries recursive SolidWorks dependency trees, latest version metadata, entry search chunks, and parent-entry checkout ownership from Odoo.
  - **Callers**: `PdmWorkflowService`, `OpCheckout`, `OpCommit`, `OpDownload`, `QuerySearch`, `QueryDependenciesTests`.
  - **Callees**: `OdooRpc`, `OpDownload`, `HpEntry`, `HpVersion`, `OdooDomain`, `OperationPauseController`.

- **Name**: [Src/HackPDM.Core/Queries/SearchPolicy.cs](Src/HackPDM.Core/Queries/SearchPolicy.cs) (`SearchPolicy`)
  - **Purpose**: Pure WinUI-free query building, `MaxResults` & typed property filter validation, session/lookup change detection, and search action/status formatting rules.
  - **Callers**: `Src/HackPDM/Search/SearchRules.cs`, `SearchPolicyTests`.
  - **Callees**: `EntryActionRules`, `QuerySearch`, `OdooValues`, `PdmEnums`, `RowModels`.

### 4.10 Application Services (`Src/HackPDM.Core/Services/`)

- **Name**: [Src/HackPDM.Core/Services/AsyncDelay.cs](Src/HackPDM.Core/Services/AsyncDelay.cs) (`AsyncDelay`)
  - **Purpose**: Cancellation-aware delay returning `bool` (`false` when canceled) instead of throwing `TaskCanceledException` for routine debounces, cooldowns, and UI frame yields.
  - **Callers**: `HackPDM.Core` / `Src/HackPDM` timing and debounce helpers.
  - **Callees**: `System.Threading.Timer`, `CancellationToken`.

- **Name**: [Src/HackPDM.Core/Services/PdmOperationLock.cs](Src/HackPDM.Core/Services/PdmOperationLock.cs) (`OperationLockInfo`, `PdmOperationInProgressException`, `IPdmOperationLock`, `PdmOperationLock`, `OwnerToken`, `NoOpOperationLock`)
  - **Purpose**: Exclusive, `AsyncLocal`-reentrant operation lock guarding state-changing PDM workflows, settings saves, preview uploads, and file opens.
  - **Callers**: `AppComposition`, `OpRunner`, `PdmWorkflowService`, `EntryFileService`, `QueryEntryDetails`, `CoreAutomationCommands`, `UiAutomationCommands.Workflows`, `OperationLockedViewModelBase`, `HackApp`, `PdmOperationLockTests`.
  - **Callees**: `HackDefaults` (`DisposeAction`), `HackLogger`.

- **Name**: [Src/HackPDM.Core/Services/PdmWorkflowService.cs](Src/HackPDM.Core/Services/PdmWorkflowService.cs) (`VersionDownloadPlan`, `CheckoutPlan`, `IPdmWorkflowService`, `PdmWorkflowService`)
  - **Purpose**: Unified public workflow facade coordinating all PDM operations (Get Latest, Checkout/Un-checkout, Commit, Logical/Permanent Entry & Directory Delete, Restore, Version Downloads, Resume, Shutdown prep) via `OpRunner` and `Ops/*`.
  - **Callers**: `AppComposition`, `CoreAutomationCommands`, `HackFileManagerViewModel.Commands.cs`, `SearchOdooViewModel`, `StatusSettingsViewModel`, `HackApp`, `PdmWorkflowTests`, `PauseAndDownloadResumeTests`, `RpcAndWorkflowProductionTests`, `PdmOperationLockTests`.
  - **Callees**: `OpRunner`, `OpCheckout`, `OpCommit`, `OpDelete`, `OpDownload`, `OpDownloadResume`, `QueryDependencies`, `DependencyScanner`, `PdmOperationLock`, `HpDirectory`, `HpEntry`, `HpVersion`, `OdooRpc`, `IOperationReporter`.

- **Name**: [Src/HackPDM.Core/Services/EntryFileService.cs](Src/HackPDM.Core/Services/EntryFileService.cs) (`EntryOpenMode`, `VersionMovePlan`, `IEntryFileService`, `EntryFileService`)
  - **Purpose**: Handles opening vault files locally or via temporary remote download, opening containing folders, deleting local files, checking conflicts, and moving version paths under `IPdmOperationLock`.
  - **Callers**: `AppComposition`, `CoreAutomationCommands.Vault`, `HackFileManagerViewModel.*`, `SearchOdooViewModel`, `WorkingFolderTests`, `RpcAndWorkflowProductionTests`, `PdmOperationLockTests`.
  - **Callees**: `VersionFileService`, `SafeOpenPolicy`, `EntryStatusResolver`, `LocalFileWriter`, `PwaPaths`, `Checksums`, `ShellLauncher`, `IPdmOperationLock`, `HackLogger`.

- **Name**: [Src/HackPDM.Core/Services/FileManagerState.cs](Src/HackPDM.Core/Services/FileManagerState.cs) (`GraphViewSnapshot`, `FileManagerRefresh`, `FileManagerState`)
  - **Purpose**: Preserves file manager navigation context, shared `DirectoryNode` tree (`TreeLock`), bounded folder entry LRU cache (`MaxCachedEntries = 5000`, `MaxCachedFolders = 32`, `MaxTotalCachedEntries = 25,000`), and pending locate/graph requests across page visits.
  - **Callers**: `AppComposition`, `CoreAutomationCommands`, `Src/HackPDM/FileManager/*`, `Src/HackPDM/Graph/*`, `Src/HackPDM/Search/*`, `EntryStatusAndTreeTests`.
  - **Callees**: `DirectoryNode`, `DependencyGraph`, `GraphFilter`, `RowModels` (`EntryRow`, `EntryListResult`).

- **Name**: [Src/HackPDM.Core/Services/IOperationReporter.cs](Src/HackPDM.Core/Services/IOperationReporter.cs) (`IOperationReporter`, `ShellLauncher`, `AsyncHelper`, `DeltaProgressCoalescer`)
  - **Purpose**: Abstracts operation status reporting (`IOperationReporter`), OS file/folder launching (`ShellLauncher`), async task/parallelism utilities (`AsyncHelper`), and progress delta coalescing (`DeltaProgressCoalescer`).
  - **Callers**: `OpRunner`, `Ops/*`, `PdmWorkflowService`, `ClientUpdate`, `HackUpdater`, `StatusWindowReporter`, `PauseAndDownloadResumeTests`.
  - **Callees**: `OperationPauseController`, `PdmEnums`, `System.Diagnostics.Process`.

- **Name**: [Src/HackPDM.Core/Services/LocalFileWatcher.cs](Src/HackPDM.Core/Services/LocalFileWatcher.cs) (`LocalChangeKind`, `LocalFileChange`, `LocalChangeBatcher`, `ILocalFileWatcher`, `NoOpDisposable`, `LocalFileWatcher`)
  - **Purpose**: Watches the active vault folder for filesystem changes, filters SolidWorks temp/lock files, coalesces bursts (`LocalChangeBatcher`), and supports `Suspend()` scopes.
  - **Callers**: `AppComposition`, `OpRunner`, `HackFileManagerViewModel.Watcher.cs`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `FileSystemWatcher`, `PwaPaths`, `HackLogger`.

- **Name**: [Src/HackPDM.Core/Services/LoginSession.cs](Src/HackPDM.Core/Services/LoginSession.cs) (`LoginSession`)
  - **Purpose**: Tracks login status, workstation account switches, version mismatch lock, and bounded connection status logs (`MessageLogged`, capped at 200 messages).
  - **Callers**: `AppComposition`, `AutomationHost`, `UiAutomationCommands.Workflows`, `Src/HackPDM/Login/*`, `Src/HackPDM/Shell/*`, `Src/HackPDM/Settings/*`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `RowModels` (`BasicStatusMessage`), `PdmEnums`.

- **Name**: [Src/HackPDM.Core/Services/ObservableRingBuffer.cs](Src/HackPDM.Core/Services/ObservableRingBuffer.cs) (`ObservableRingBuffer<T>`)
  - **Purpose**: Thread-safe bounded `INotifyCollectionChanged` / `IList` circular buffer supporting oldest-first vs newest-first display ordering via `bool NewestFirst`.
  - **Callers**: `StatusDialogViewModel`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `INotifyCollectionChanged`.

- **Name**: [Src/HackPDM.Core/Services/OperationPauseController.cs](Src/HackPDM.Core/Services/OperationPauseController.cs) (`OperationPauseState`, `OperationPauseController`, `WorkScope`)
  - **Purpose**: Thread-safe cooperative pause/resume/cancel state machine for long-running downloads and commits.
  - **Callers**: `IOperationReporter`, `OdooRpc`, `ContentTransfer`, `VersionFileService`, `OpRunner`, `Ops/*`, `QueryDependencies`, `Src/HackPDM/Status/*`, `PauseAndDownloadResumeTests`, `PdmWorkflowTests`.
  - **Callees**: `TaskCompletionSource`.

- **Name**: [Src/HackPDM.Core/Services/ProfileStatusPolicy.cs](Src/HackPDM.Core/Services/ProfileStatusPolicy.cs) (`StatusCounts`, `ProfileStatusPolicy`)
  - **Purpose**: Pure WinUI-free profile status ring-buffer capping (`MaxStatusMessages = 200`), category/level filtering, error/warning/info counting, and connection summary classification rules.
  - **Callers**: `Src/HackPDM/Login/ProfileStatusRules.cs`, `ProfileStatusPolicyTests`.
  - **Callees**: `RowModels` (`BasicStatusMessage`), `PdmEnums` (`StatusMessage`).

- **Name**: [Src/HackPDM.Core/Services/ProfileStore.cs](Src/HackPDM.Core/Services/ProfileStore.cs) (`SavedProfileData`, `ProfileJsonContext`, `ProfileStore`)
  - **Purpose**: Atomically reads, writes, validates, and applies portable connection + workspace `.json` profile files (`AtomicFileStore.WriteAtomic`).
  - **Callers**: `ProfileManagerViewModel`, `UiAutomationCommands.Workflows`, `RpcAndWorkflowProductionTests`, `ProfileStoreValidationTests`.
  - **Callees**: `OdooSettingsPolicy`, `HackSettingsPolicy`, `OdooDefaults`, `HackDefaults`, `AtomicFileStore`, `System.Text.Json`.

- **Name**: [Src/HackPDM.Core/Services/SafeOpenPolicy.cs](Src/HackPDM.Core/Services/SafeOpenPolicy.cs) (`SafeOpenPolicy`)
  - **Purpose**: Enforces vault/temporary-directory containment, non-symlink/reparse-point checks, executable/launcher extension blocking, and Unix execute-bit checks (exempting CAD formats for CIFS/FAT mounts) before opening files.
  - **Callers**: `EntryFileService`, `CoreAutomationCommands.Vault`, `SafeOpenPolicyTests`.
  - **Callees**: `PwaPaths`.

- **Name**: [Src/HackPDM.Core/Services/RowModels.cs](Src/HackPDM.Core/Services/RowModels.cs) (`BasicStatusMessage`, `RowData`, `EntryRow`, `EntryRowKeys`, `EntryListResult`, `HistoryRow`, `ParentRow`, `ChildrenRow`, `PropertiesRow`, `VersionRow`, `SearchRow`, `SearchPropertiesRow`, `OperatorsRow`, `FileTypeRow`, `FileTypeEntryFilterRow`)
  - **Purpose**: Presentation-independent row DTOs, status log message records, and entry-list summary contracts.
  - **Callers**: `Queries/*`, `Services/*`, `CoreAutomationCommands*`, `Src/HackPDM/FileManager/*`, `Controls/*`, `Search/*`, `Settings/*`, `Login/*`, `Status/*`.
  - **Callees**: `PdmEnums`, `HpLookupModels`.

### 4.11 SolidWorks Readers (`Src/HackPDM.Core/SolidWorks/`)

- **Name**: [Src/HackPDM.Core/SolidWorks/SwContracts.cs](Src/HackPDM.Core/SolidWorks/SwContracts.cs) (`ISwDocumentReader`, `SwDocumentTypes`, `SwDependencies`, `SwDependencies.Reference`)
  - **Purpose**: Unified SolidWorks document reader contract, extension classifier (`.sldprt`/`.sldasm`/`.slddrw`), and resolved-reference domain model.
  - **Callers**: `SolidWorksUtil`, `SWDocMgr`, `SwFileReader`, `DependencyScanner`, `OpCommit`, `OpCommitStaging`, `QueryEntryDetails`, `SwFileReaderTests`.
  - **Callees**: `SolidWorks.Interop.swdocumentmgr` (`SwDmDocumentType`), `SwReferenceResolver`.

- **Name**: [Src/HackPDM.Core/SolidWorks/SolidWorksUtil.cs](Src/HackPDM.Core/SolidWorks/SolidWorksUtil.cs) (`SolidWorksUtil`)
  - **Purpose**: Process-wide locator and lazy factory returning managed `SwFileReader` by default (or opt-in Windows COM `SWDocMgr` when built with `-p:EnableSwDocMgr=true`).
  - **Callers**: `DependencyScanner`, `OpCommit`, `OpCommitStaging`, `QueryEntryDetails`, `SwContracts`, `SwFileReaderTests`.
  - **Callees**: `ISwDocumentReader`, `SWDocMgr`, `SwFileReader`, `HackLogger`.

- **Name**: [Src/HackPDM.Core/SolidWorks/SWDocMgr.cs](Src/HackPDM.Core/SolidWorks/SWDocMgr.cs) (`SWDocMgr`)
  - **Purpose**: Opt-in Windows-only `ISwDocumentReader` implementation backed by SolidWorks Document Manager COM interop (`SwDMClassFactory`), compiled only with `-p:EnableSwDocMgr=true` and a user-supplied `SolidWorks.Interop.swdocumentmgr.dll`, runtime OS-guarded, and falling back to `SwFileReader` when COM or `swdocmgr_key` is unavailable.
  - **Callers**: `SolidWorksUtil`, `SwFileReaderTests`.
  - **Callees**: user-supplied `SolidWorks.Interop.swdocumentmgr.dll` (opt-in only), `SwFileReader`, `SwContracts`, `HackLogger`.

- **Name**: [Src/HackPDM.Core/SolidWorks/SwFileReader.cs](Src/HackPDM.Core/SolidWorks/SwFileReader.cs) (`SwFileReader`, `SwProperty`)
  - **Purpose**: Pure managed cross-platform `ISwDocumentReader` parsing SolidWorks OLE2 and ZIP/modern containers directly without SolidWorks installed.
  - **Responsibilities**: Exposes single-open helpers (`OpenStore`, `GetPreviewPng`, `FormatDependencyPairs`, `ReadProperties`) used by `OpCommit`; reads external references from `Header2` and `SwDocContentMgr`, configuration names (`ConfigHeaderReader`), OLE summary/custom property sets (`OlePropertySet`) + `docProps/custom.xml`, and embedded PNG previews.
  - **Callers**: `SolidWorksUtil`, `SWDocMgr` (fallback), `OpCommit`, `OpCommitStaging`, `SwFileReaderTests`, `VersionPreviewTests`, `SolidWorksLifecycleTests`.
  - **Callees**: `SwStreamStore`, `ConfigHeaderReader`, `OlePropertySet`, `SwContracts`, `HackLogger`.

- **Name**: [Src/HackPDM.Core/SolidWorks/SwReferenceResolver.cs](Src/HackPDM.Core/SolidWorks/SwReferenceResolver.cs) (`SwReferenceResolver`)
  - **Purpose**: Maps stored Windows machine reference paths from SolidWorks headers to actual local vault files safely and thread-safely (blocking `..` escapes outside `PwaPaths.Vault`).
  - **Callers**: `DependencyScanner`, `OpCommit`, `OpCommitStaging`, `SwContracts`, `SwReferenceResolverTests`.
  - **Callees**: `PwaPaths`.

- **Name**: [Src/HackPDM.Core/SolidWorks/Format/ConfigHeaderReader.cs](Src/HackPDM.Core/SolidWorks/Format/ConfigHeaderReader.cs) (`ConfigHeaderReader`)
  - **Purpose**: Binary parser extracting configuration names and active configuration markers from SolidWorks `Config` / `Header2` streams with length-prefix bounds guarding.
  - **Callers**: `SwFileReader`, `SwFileReaderTests`.
  - **Callees**: `System.Buffers.Binary`.

- **Name**: [Src/HackPDM.Core/SolidWorks/Format/OlePropertySet.cs](Src/HackPDM.Core/SolidWorks/Format/OlePropertySet.cs) (`OlePropertySet`, `VarType`)
  - **Purpose**: Binary parser for Windows Compound File OLE Property Set streams (`\x05SummaryInformation`, `\x05DocumentSummaryInformation`).
  - **Callers**: `SwFileReader`, `SwFileReaderTests`.
  - **Callees**: `System.Text.Encoding`.

- **Name**: [Src/HackPDM.Core/SolidWorks/Format/SwStreamStore.cs](Src/HackPDM.Core/SolidWorks/Format/SwStreamStore.cs) (`SwStreamStore`, `ContainerFormat`)
  - **Purpose**: Opens both legacy OLE2 Compound Documents and modern SolidWorks ZIP-packaged containers safely (detecting cyclic DIFAT, truncated headers, oversized streams without OOM).
  - **Callers**: `SwFileReader`, `SwFileReaderTests`, `SwReferenceResolverTests`.
  - **Callees**: `System.IO.Compression.ZipArchive`, `System.Buffers.Binary`.

### 4.12 Theming (`Src/HackPDM.Core/Theming/`)

- **Name**: [Src/HackPDM.Core/Theming/MaterialRoles.cs](Src/HackPDM.Core/Theming/MaterialRoles.cs) (`MaterialRoles`)
  - **Purpose**: Canonical registry of all 30 Material 3 color role names, packed ARGB `Scheme(...)` constructor, and WinUI/Uno `AppBrushes` / `FluentBrushes` key mappings.
  - **Callers**: `ThemePresets`, `ThemeSettings`, `GraphTheme`, `Src/HackPDM/Themes/*`.
  - **Callees**: None.

- **Name**: [Src/HackPDM.Core/Theming/ThemePresets.cs](Src/HackPDM.Core/Theming/ThemePresets.cs) (`PaletteName`, `FormName`, `AppPalette`, `AppForm`, `ThemePresets`)
  - **Purpose**: Single source of truth for built-in palettes (`Dark`, `Light`, `NavyBlue`), layout forms (`Compact`, `Default`, `Modern`, `Fancy`), alternating table row tint calculation, and WCAG contrast/blending math.
  - **Callers**: `ThemeSettings`, `GraphTheme`, `Src/HackPDM/Themes/*`, `App.xaml.cs`.
  - **Callees**: `MaterialRoles`.

- **Name**: [Src/HackPDM.Core/Theming/ThemeSettings.cs](Src/HackPDM.Core/Theming/ThemeSettings.cs) (`SafeEnumJsonConverter<TEnum>`, `AppThemeMode`, `ThemeSettings`, `ArgbColor`, `ThemeColorKey`, `ThemeColorCatalog`)
  - **Purpose**: Runtime theme preferences (mode/palette/form/color overrides/high-contrast toggle), safe JSON enum converters, and theme-editor color catalog.
  - **Callers**: `UiSettings`, `GraphTheme`, `Src/HackPDM/Themes/*`, `Src/HackPDM/Settings/*`.
  - **Callees**: `ThemePresets`, `MaterialRoles`, `ColorNames`.

---

## 5. External Odoo 16.0 Backend Contract (`moonxbears/wyrmpdm-odoo`)

The Odoo 16.0 server addon (`hackpdm` v`16.0.1.2.0`), deployment stack, and release-publishing script live in the external companion repository [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo) (optionally checked out into gitignored `deps/odoo/`). The client repository (`wyrmpdm`) depends on the following stable server contracts:

- **Core `hp.*` Models (17 concrete models)**:
  - Vault structure & files: `hp.directory` (`_parent_store`, `get_children_directories_by_id`, `get_entries`, `get_all_entry_ids`, `last_available_directory`, `logical_delete`, `permanent_delete`, `restore`), `hp.entry` (`permanent_delete`, `dependency_graph`, checkout proxies, released-item guards), `hp.version` (`checkout_entry`, `get_recursive_dependency_*`, `read_contents`, `cleanup_filestore`, immutable fields, `FOR UPDATE` locking), `hp.version.property`, `hp.version.relationship`.
  - Staging & chunked uploads: `hp.pdm.commit` (`start_commit`, `clear_commit`), `hp.record.staged`, `hp.upload` (`upload_begin`, `upload_chunk`, `upload_finish`, daily `_gc_uploads` cron).
  - Lookups, workstations, releases & config: `hp.node`, `hp.type`, `hp.category`, `hp.category.property`, `hp.property`, `hp.entry.name.filter`, `hp.release`, `hp.release.version.rel`, `hp.release.review` (`reviewer_decision`), `hp.settings`.
- **Security & RBAC**: 3-tier groups (`hackpdm.group_pdm_viewer` → `hackpdm.group_pdm_user` → `hackpdm.group_pdm_admin`), creator-isolated record rules on commits/staged/uploads, `hp.domain.guard`, `hp.admin.only`, `hp.common.model` (`smart_read`, `fast_read`, `related_browse`), and `res.users` anti-oracle guards.
- **Server Settings (`hp.settings`)**: `restrict_types`, `restrict_properties`, `enforce_sandbox_isolation`, `protocol_version`, `swdocmgr_key`, `max_batch_size`, `max_concurrency`, `client_releases_json` (Schema 1 per-RID manifest), and legacy scalar fallbacks (`client_version`, `client_latest_version`, `client_download_url`, `client_download_sha256`).
- **CI Release Publisher**: `deploy/publish_client_release.py` in `moonxbears/wyrmpdm-odoo` updates `hp.settings` over `/xmlrpc/2` using `--edition lite --rid win-x64 --update-legacy-scalars`.

---

## 6. Installer, Linux Packaging, CI/CD, Docs & Root Config

### 6.1 Installer, Linux Packaging & GitHub Actions Workflows

| Name | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- |
| [installer/HackPDM.iss](installer/HackPDM.iss) | Inno Setup 6.3+ Windows x64 installer script | Packages self-contained publish into per-user `{localappdata}\Programs\HackPDM` (`AppId={{A996291B-F998-4B0D-BF43-24A28399F485}}`, default `AppVersion "1.1.0"` with `+` build metadata and `-` prerelease stripping for `AppNumericVersion`, `PrivilegesRequired=lowest`, `CloseApplications=yes`, `OutputBaseFilename=HackPDM-{#AppVersion}-win-x64-setup`, LZMA2) | `.github/workflows/windows-release.yml`, `ISCC.exe` | Publish output, `Src/HackPDM/Assets/hackpdm-icon.ico`, `LICENSE` |
| [packaging/linux/hackpdm.desktop](packaging/linux/hackpdm.desktop) | XDG desktop entry template for Linux tarballs | Declares desktop launcher metadata (`Exec=HackPDM`, `Icon=hackpdm`, `StartupWMClass=HackPDM`) | `.github/workflows/desktop-release.yml`, `install-desktop-entry.sh` | `HackPDM` executable |
| [packaging/linux/install-desktop-entry.sh](packaging/linux/install-desktop-entry.sh) | Per-user Linux desktop entry installer | Copies `Square150x150Logo.scale-200.png` icon, rewrites `Exec=` to `$APP_DIR/HackPDM`, runs `update-desktop-database` | Linux end users | `hackpdm.desktop`, `Src/HackPDM/Assets/Square150x150Logo.scale-200.png` |
| [.github/workflows/release.yml](.github/workflows/release.yml) | Unified `v*` tag / manual release orchestrator | Calls `odoo-integration.yml`, `windows-release.yml`, and `desktop-release.yml` in parallel; verifies all 10 Windows/Linux/macOS artifacts + `.sha256` digests; publishes a single GitHub Release; for stable tags with `ODOO_*` secrets, sparse-checks out `deploy/publish_client_release.py` into `deps/odoo/` to update Odoo `hp.settings` | GitHub `v*` tags, `workflow_dispatch` | `odoo-integration.yml`, `windows-release.yml`, `desktop-release.yml`, `softprops/action-gh-release`, `moonxbears/wyrmpdm-odoo` |
| [.github/workflows/windows-release.yml](.github/workflows/windows-release.yml) | Windows CI build, test, signing & installer workflow | Runs `HackPDM.Tests`, publishes self-contained `net10.0-windows10.0.26100.0` (`win-x64`), optionally Authenticode-signs `.exe`/installer, builds `HackPDM.iss` (`.zip` + `-setup.exe` + `.sha256`); reusable via `workflow_call` from `release.yml` and runs standalone on branch pushes/PRs/`workflow_dispatch` | `release.yml`, GitHub `push`/`pull_request`/`workflow_dispatch` | `HackPDM.Tests`, `HackPDM`, `HackPDM.iss`, `signtool.exe` |
| [.github/workflows/desktop-release.yml](.github/workflows/desktop-release.yml) | Linux & macOS CI build, test, signing & tarball workflow | Runs `net10.0-desktop` builds + Linux `HackPDM.Tests`; packages self-contained `linux-x64`, `osx-arm64`, and `osx-x64` `.tar.gz` + `.sha256` (bundling `packaging/linux/*` on Linux and optional macOS signing/notarization); reusable via `workflow_call` from `release.yml` and standalone on branch pushes/PRs/`workflow_dispatch` | `release.yml`, GitHub `push`/`pull_request`/`workflow_dispatch` | `HackPDM.Tests`, `HackPDM`, `packaging/linux/*` |
| [.github/workflows/odoo-integration.yml](.github/workflows/odoo-integration.yml) | Live Odoo 16.0 + `.NET` integration CI pipeline | Checks out `moonxbears/wyrmpdm-odoo` into `deps/odoo/`, builds its CI image (`deps/odoo/ci/Dockerfile`), starts Postgres 15 + Odoo 16.0, installs `hackpdm`, seeds smoke data (`/opt/hackpdm/seed_smoke_data.py`), runs `dotnet test HackPDM.Tests`, uploads `TestResults` | `release.yml`, GitHub `push`/`pull_request` on `Src/**`, `global.json`, `Directory.Build.props`, `workflow_dispatch` | `moonxbears/wyrmpdm-odoo`, `docker`, `psql`, `HackPDM.Tests` |
| [.github/workflows/rollout-update.yml](.github/workflows/rollout-update.yml) | Manual GitHub Release → Odoo `hp.settings` rollout/rollback workflow | Downloads checksums from a GitHub Release, computes `client_version` rule (`soft`/`mandatory`/`exact`/`custom`), sparse-checks out `deploy/publish_client_release.py` into `deps/odoo/`, and publishes `client_releases_json` for all available RIDs + legacy scalars for `win-x64` | Operators via GitHub `workflow_dispatch` | GitHub Releases (`gh`), `moonxbears/wyrmpdm-odoo` (`deploy/publish_client_release.py`), Odoo `hp.settings` |

### 6.2 Root Build, Workspace Config & Repository Documentation

| Name | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- |
| [HackPDM.sln](HackPDM.sln) | Visual Studio / `dotnet` solution file | Registers `HackPDM`, `HackPDM.Core`, and `HackPDM.Tests` across `Debug`/`Release` × `Any CPU`/`ARM64`/`x64`/`x86` | `dotnet` CLI, Visual Studio, `.agents/environment.json` | All 3 `.csproj` files |
| [global.json](global.json) | Pins .NET SDK (`10.0.103`) & `Uno.Sdk` (`6.7.30`) | Guarantees reproducible .NET 10 / Uno SDK builds across local & CI | `dotnet` CLI, GitHub Actions workflows | .NET SDK `10.0.103`, `Uno.Sdk` `6.7.30` |
| [Directory.Build.props](Directory.Build.props) | Shared MSBuild version & C# 14 properties | Sets `LangVersion=14`, default `HackPdmVersion=1.1.0`, `AssemblyVersion`/`FileVersion`/`InformationalVersion`/`ApplicationDisplayVersion`, GPL-3.0 metadata | MSBuild / all `.csproj` projects | `Src/*/*.csproj` |
| [.editorconfig](.editorconfig) | Repository-wide C# / XAML formatting & analyzer rules | Enforces tab indentation, CRLF for C#, no trailing newline, explicit types, `this.` qualification, naming, and analyzer severities | IDE / Roslyn analyzers / `dotnet build` | All `.cs`/`.xaml` files |
| [.gitattributes](.gitattributes) | Git line-ending and binary-file handling rules | Marks `* text=auto`, enforces LF (`text eol=lf`) on `*.sh` and `*.desktop`, and marks binary attributes for `.psd`, `.xcf`, `.ico`, `.png`, `.jpg`, `.gif`, `.SLDPRT`, `.SLDASM`, and `.dll` | Git checkout/diff/merge | Repo files |
| [.gitignore](.gitignore) | Git ignore rules for build/IDE/companion-checkout artifacts | Excludes `bin/`, `obj/`, `publish/`, `.vs/`, `.vscode/`, `*.user`, `TestResults/`, `/deps/odoo/`, generated `support_files/KitBot FRC 2026_SW2026/`, credentials, and local logs | Git CLI / IDE | Working tree |
| [LICENSE](LICENSE) | Repository open-source software license (`GPL-3.0`) | Declares legal licensing terms; bundled in Windows installer | Legal / `installer/HackPDM.iss` / `AboutUpdatesView` | None |
| [.agents/environment.json](.agents/environment.json) | Linux agent sandbox bootstrap script | Installs .NET SDK (`global.json`), restores `HackPDM.sln`, configures PG 15, clones Odoo 16.0, builds `uv` `odoo-venv` | Coding agent sandbox init | `global.json`, `HackPDM.sln`, Odoo 16.0 |
| [.junie/mcp/mcp.json](.junie/mcp/mcp.json) | JetBrains Junie MCP server configuration | Registers `UnoApp` (`uno.devserver`) and `UnoDocs` (`mcp.platform.uno/v1`) MCP endpoints | JetBrains Junie | `uno.devserver`, `mcp.platform.uno` |
| [AGENTS.md](AGENTS.md) | Engineering contract for coding agents | Defines repository topology, decoupling/layering rules, `.editorconfig` conventions, concurrency rules, and validation gates | Coding agents & reviewers | All repository subsystems |
| [README.md](README.md) | Top-level project overview & documentation index | Summarizes WyrmPDM architecture, companion Odoo repo split, quickstart, build/test commands, and doc links | Engineers, operators, contributors | `CODEBASE_MAP.md`, `ARCHITECTURE.md`, `API.md`, `docs/*` |
| [ARCHITECTURE.md](ARCHITECTURE.md) | System architecture & design guide | Explains desktop client, `HackPDM.Core`, companion Odoo 16.0 contract, and key data flows | Engineers, architects | `CODEBASE_MAP.md`, `Src/*` |
| [API.md](API.md) | Odoo JSON-RPC & model API specification | Documents all 17 `hp.*` models, custom RPC signatures, RBAC expectations, chunked transfers, `hp.settings`, and retry semantics | Client devs, integrators, security reviewers | `Src/HackPDM.Core/Odoo/`, `moonxbears/wyrmpdm-odoo` |
| [CODEBASE_MAP.md](CODEBASE_MAP.md) | Comprehensive codebase map (this document) | Maps name, purpose, responsibilities, callers, and callees for every file and end-to-end flow in the repository | Engineers, agents, reviewers | All repository subsystems |
| [docs/ADMIN_RUNBOOK.md](docs/ADMIN_RUNBOOK.md) | Production administrator & security operations runbook | Covers RBAC provisioning, `hp.settings` policy keys, companion-repo deployment/ops pointers, and client log/credential paths | System/PDM administrators | `moonxbears/wyrmpdm-odoo`, `AppDataPaths`, `CrossPlatformCredentialManager` |
| [docs/AUTOMATION.md](docs/AUTOMATION.md) | Automation Bridge IPC & command reference | Documents env/token configuration, UDS/pipe NDJSON-RPC 2.0 protocol, event hub, dialog scopes, and all 87 commands | Test engineers, plugin/automation authors | `Src/HackPDM.Core/Automation/`, `Src/HackPDM/Automation/` |
| [docs/ENGINEER_QUICKSTART.md](docs/ENGINEER_QUICKSTART.md) | End-user engineer onboarding & workflow guide | Walks through installation, config/login, File Manager status codes, checkout/commit/get-latest/undo, SolidWorks workflows, Search, Graph, PiP, and logs | Mechanical/CAD engineers | `Src/HackPDM/` workflows & UI views |
| [docs/RELEASING.md](docs/RELEASING.md) | Client build, signing, packaging & release rollout guide | Documents `Directory.Build.props`, `HackPDM.iss`, Linux packaging, CI release workflows, sparse checkout of `publish_client_release.py`, and `HackUpdater` behavior | Release engineers | `Directory.Build.props`, `installer/`, `packaging/`, `.github/workflows/*` |
| [docs/analysis/AUDIT_REPORT.md](docs/analysis/AUDIT_REPORT.md) | Architectural & codebase audit report | Records architectural/code-quality audit status, remediations, and current repo posture | Engineering maintainers | `Src/*`, `HackPDM.Tests` |
| [docs/analysis/PRODUCTION_AUDIT_REPORT.md](docs/analysis/PRODUCTION_AUDIT_REPORT.md) | Production readiness & security audit report | Records production security, concurrency, transport, credential, and reliability posture across client & core | Engineering/security maintainers | `Src/*`, `HackPDM.Tests` |

*(Note: Local gitignored `.vscode/` workspace files — `extensions.json`, `launch.json`, `settings.json`, `tasks.json` — are not tracked in git.)*

---

## 7. Automated Test Suites (`Src/HackPDM.Tests/` & `support_files/`)

`Src/HackPDM.Tests/` contains **75** tracked files (`HackPDM.Tests.csproj` + **74** `.cs` files: `Characterization=7`, `Compatibility=1`, `Core=41`, `Integration=6`, `Mocks=1`, `Operations=15`, `TestHelpers=3`) targeting `net10.0` with xUnit v2 (`2.9.3`). It references `HackPDM.Core` and links **17** pure UI rule/helper files directly from `Src/HackPDM/` under `LinkedRules\*` (`ViewModelRules`, `EntrySelectionRules`, `DialogRules`, `ActionRules`, `CollectionBatchCoordinator`, `ColumnRules`, `EntryListRules`, `FolderBadgeRules`, `LayoutRules`, `PathCopyRules`, `SelectionRules`, `TreeRules`, `WatcherRules`, `GraphViewRules`, `OdooFileTypeRules`, `ThemeRules`, `WindowPresetRules`). Live server tests decorated with `[OdooFact]`, `[OdooTheory]`, or `[BigFileFact]` skip cleanly unless `ODOO_URL` (and `HACKPDM_BIG_FILE_MB` for large-file tests) are configured.

### 7.1 Project Definition, Mocks & Test Helpers

| Name | Types | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- | :--- |
| [Src/HackPDM.Tests/HackPDM.Tests.csproj](Src/HackPDM.Tests/HackPDM.Tests.csproj) | — | xUnit v2 (`2.9.3`) test project (`net10.0`) | Configures `Microsoft.NET.Test.Sdk` (`18.0.1`), `coverlet.collector` (`6.0.4`), `HackPDM.Core` project reference, 17 linked pure UI rule/helper files (`LinkedRules\*`), and Core namespace `Using`s | `dotnet test`, `HackPDM.sln`, CI workflows | `Src/HackPDM.Core/HackPDM.Core.csproj`, 17 `Src/HackPDM/**/*Rules.cs` & `CollectionBatchCoordinator.cs` |
| [Src/HackPDM.Tests/Operations/MockOdooServer.cs](Src/HackPDM.Tests/Operations/MockOdooServer.cs) | `MockOdooServer`, `OdooTestHost`, `OdooMock`, `OdooRows`, `RpcGate`, `ScopedOdooEnvironment`, etc. | Local `HttpListener` JSON-RPC 2.0 mock server & test DSL | Routes `common.*`/`object.*` RPCs, provides deterministic `RpcGate` concurrency barriers, seeds `OdooDefaults` / `HackDefaults`, and records `RpcCall` assertions | `Operations/*Tests.cs`, `Core/PathAndTreeCaseTests.cs`, `Core/WorkingFolderTests.cs`, `Core/SwFileReaderTests.cs` | `HttpListener`, `OdooDefaults`, `HackDefaults`, `PdmWorkflowService` |
| [Src/HackPDM.Tests/Mocks/TestMocks.cs](Src/HackPDM.Tests/Mocks/TestMocks.cs) | `InMemorySettingsProvider`, `MockStatusLogger`, `RecordingReporter`, `TestKit`, `TempDir`, `PwaScope`, `SymlinkVaultScope` | Hand-rolled test doubles & isolated vault/temp-dir scopes | Provides in-memory `ISettingsProvider`, status/log/progress recorders, symlink test scopes, and SHA-1/PNG helpers | All `HackPDM.Tests` suites | `ISettingsProvider`, `IOperationReporter`, `HackDefaults` |
| [Src/HackPDM.Tests/TestHelpers/AutomationPipeClient.cs](Src/HackPDM.Tests/TestHelpers/AutomationPipeClient.cs) | `AutomationPipeClient`, `BridgeSession` | Named-pipe JSON-RPC 2.0 test client | Connects to `AutomationBridgeServer`, runs `initialize`, `commands.invoke`, `$/cancelRequest`, and manages temporary discovery directories | `PdmOperationLockTests` | `AutomationBridgeServer`, `AutomationOptions`, `NamedPipeClientStream` |
| [Src/HackPDM.Tests/TestHelpers/GlobalUsings.cs](Src/HackPDM.Tests/TestHelpers/GlobalUsings.cs) | — | Shared implicit test usings | Imports common `System.*`, `System.Text.Json*`, `HackPDM.Tests.Mocks`, and `HackPDM.Tests.TestHelpers` types | All `HackPDM.Tests/*.cs` | BCL, `TestMocks`, `TestFs` |
| [Src/HackPDM.Tests/TestHelpers/TestFs.cs](Src/HackPDM.Tests/TestHelpers/TestFs.cs) | `TestFs` | Filesystem test helpers | Restores read-only attributes before recursive temp directory deletion | `TempDir`, `TestMocks`, Core/Integration tests | `System.IO` |

### 7.2 Characterization, Compatibility, Core, Operations & Integration Suites

| Name | Test Classes | Focus & Coverage |
| :--- | :--- | :--- |
| [Src/HackPDM.Tests/Characterization/CommitDirectorySegmentsTests.cs](Src/HackPDM.Tests/Characterization/CommitDirectorySegmentsTests.cs) | `CommitDirectorySegmentsTests` | Vault directory path segmentation during commits |
| [Src/HackPDM.Tests/Characterization/EntrySearchDomainTests.cs](Src/HackPDM.Tests/Characterization/EntrySearchDomainTests.cs) | `EntrySearchDomainTests` | `QuerySearch` entry & property domain generation |
| [Src/HackPDM.Tests/Characterization/HackFileConstructionTests.cs](Src/HackPDM.Tests/Characterization/HackFileConstructionTests.cs) | `HackFileConstructionTests` | `HackFile` path, extension, and checksum construction |
| [Src/HackPDM.Tests/Characterization/OdooDomainTests.cs](Src/HackPDM.Tests/Characterization/OdooDomainTests.cs) | `OdooDomainTests` | `OdooDomain` prefix-notation operator assembly |
| [Src/HackPDM.Tests/Characterization/OdooRowParsingTests.cs](Src/HackPDM.Tests/Characterization/OdooRowParsingTests.cs) | `OdooRowParsingTests` | `OdooValues` / `OdooRow` / `HpRecord` field deserialization & Odoo `false` handling |
| [Src/HackPDM.Tests/Characterization/PathConversionTests.cs](Src/HackPDM.Tests/Characterization/PathConversionTests.cs) | `PathConversionTests` | `PwaPaths` server ↔ local path conversions |
| [Src/HackPDM.Tests/Characterization/SharedStateCollection.cs](Src/HackPDM.Tests/Characterization/SharedStateCollection.cs) | `SharedStateCollection` | xUnit non-parallel collection guarding static `OdooDefaults`/`HackDefaults`/`CrossPlatformCredentialManager` state |
| [Src/HackPDM.Tests/Compatibility/CredentialStoreTests.cs](Src/HackPDM.Tests/Compatibility/CredentialStoreTests.cs) | `UnixFactAttribute`, `SecretServiceFactAttribute`, `CredentialStoreTests` | Fail-closed OS keychain routing, `IsDegraded` / `DegradedWarning` session-only behavior, `HACKPDM_CREDENTIAL_STORE=memory`, zero disk credential writes, and session→keychain migration |
| [Src/HackPDM.Tests/Core/AtomicFileStoreTests.cs](Src/HackPDM.Tests/Core/AtomicFileStoreTests.cs) | `AtomicFileStoreTests` | Atomic temp-write, replace, backup, and read-only delete semantics |
| [Src/HackPDM.Tests/Core/AuditAutomationFixTests.cs](Src/HackPDM.Tests/Core/AuditAutomationFixTests.cs) | `AuditAutomationFixTests` | Automation command schema, policy, path-guard, and input hardening regressions |
| [Src/HackPDM.Tests/Core/AuditCoreInfraCadFixTests.cs](Src/HackPDM.Tests/Core/AuditCoreInfraCadFixTests.cs) | `AuditCoreInfraCadPureFixTests`, `AuditCoreInfraCadSharedStateFixTests` | Core infrastructure, logger, configuration, and CAD reader audit fixes |
| [Src/HackPDM.Tests/Core/AuditCoverageGapTests.cs](Src/HackPDM.Tests/Core/AuditCoverageGapTests.cs) | `AuditCoverageGapTests`, `AuditSharedStateCoverageGapTests` | Targeted pure and shared-state coverage gap tests across Core subsystems |
| [Src/HackPDM.Tests/Core/AuditSettingsFixTests.cs](Src/HackPDM.Tests/Core/AuditSettingsFixTests.cs) | `AuditSettingsFixTests` | Settings persistence, validation, and policy audit fixes |
| [Src/HackPDM.Tests/Core/AuditUiViewsFixTests.cs](Src/HackPDM.Tests/Core/AuditUiViewsFixTests.cs) | `AuditUiViewsFixTests` | Linked pure UI rule fixes for view interactions and formatting |
| [Src/HackPDM.Tests/Core/CollectionBatchCoordinatorTests.cs](Src/HackPDM.Tests/Core/CollectionBatchCoordinatorTests.cs) | `CollectionBatchCoordinatorTests` | `MutationEpoch` superseding and `SuppressionCounter` transition ordering |
| [Src/HackPDM.Tests/Core/DiagnosticsBundleExporterTests.cs](Src/HackPDM.Tests/Core/DiagnosticsBundleExporterTests.cs) | `DiagnosticsBundleExporterTests` | Atomic ZIP export, size budgets, and secret redaction in diagnostics bundles |
| [Src/HackPDM.Tests/Core/DialogTransitionRulesTests.cs](Src/HackPDM.Tests/Core/DialogTransitionRulesTests.cs) | `DialogTransitionRulesTests` | `DialogRules` dock/detach/toggle and modal transition rules |
| [Src/HackPDM.Tests/Core/EntriesFormattingAndGroupingTests.cs](Src/HackPDM.Tests/Core/EntriesFormattingAndGroupingTests.cs) | `EntriesFormattingAndGroupingTests` | Default ungrouped `OdooEntryColumns` layout, status width (`80`), and grouping preference persistence |
| [Src/HackPDM.Tests/Core/EntryActionRulesTests.cs](Src/HackPDM.Tests/Core/EntryActionRulesTests.cs) | `EntryActionRulesTests` | `EntryActionRules` eligibility matrix across all `FileStatus` and lock states |
| [Src/HackPDM.Tests/Core/EntryStatusAndTreeTests.cs](Src/HackPDM.Tests/Core/EntryStatusAndTreeTests.cs) | `EntryStatusResolverTests`, `DirectoryTreeMergerTests`, `FileManagerStateCacheTests` | `FileStatus` classification (`ResolveRemote`/`ResolveLocal`), `DirectoryTreeMerger` + `DirectoryNode` tree filtering/counts, `FileManagerState` LRU entry cache |
| [Src/HackPDM.Tests/Core/FileManagerRulesTests.cs](Src/HackPDM.Tests/Core/FileManagerRulesTests.cs) | `FileManagerRulesTests`, `FileManagerWatcherRulesTests` | Linked File Manager `ColumnRules`, `LayoutRules`, `SelectionRules`, `TreeRules`, and `WatcherRules` tests |
| [Src/HackPDM.Tests/Core/GraphFilterTests.cs](Src/HackPDM.Tests/Core/GraphFilterTests.cs) | `GraphFilterTests` | Dependency graph depth/breadth pruning & `paths_to` reachability |
| [Src/HackPDM.Tests/Core/GraphLayoutTests.cs](Src/HackPDM.Tests/Core/GraphLayoutTests.cs) | `GraphLayoutTests` | Sugiyama layered layout, cycle breaking, crossing minimization, and edge routing |
| [Src/HackPDM.Tests/Core/HackLoggerTests.cs](Src/HackPDM.Tests/Core/HackLoggerTests.cs) | `HackLoggerTests` | Rolling log writes, rotation, crash dumps, and `LogRedactor` secret masking |
| [Src/HackPDM.Tests/Core/HackSettingsPolicyTests.cs](Src/HackPDM.Tests/Core/HackSettingsPolicyTests.cs) | `HackSettingsPolicyTests` | `HackSettingsPolicy` path validation, symlink normalization, and overlap rejection |
| [Src/HackPDM.Tests/Core/JsonFileSettingsProviderTests.cs](Src/HackPDM.Tests/Core/JsonFileSettingsProviderTests.cs) | `JsonFileSettingsProviderTests` | Atomic `settings.json` persistence, external merge/reload, and corrupt-file backup recovery |
| [Src/HackPDM.Tests/Core/LinkRasterTests.cs](Src/HackPDM.Tests/Core/LinkRasterTests.cs) | `LinkRasterTests` | CPU BGRA software rasterizer output, viewport culling, and buffer sizing |
| [Src/HackPDM.Tests/Core/MacKeychainStoreTests.cs](Src/HackPDM.Tests/Core/MacKeychainStoreTests.cs) | `MacKeychainStoreTests` | `MacKeychainStore` payload encoding, key handling, and non-macOS safety checks |
| [Src/HackPDM.Tests/Core/OdooSettingsPolicyTests.cs](Src/HackPDM.Tests/Core/OdooSettingsPolicyTests.cs) | `OdooSettingsPolicyTests` | `OdooSettingsPolicy` endpoint normalization, HTTP confirmation, and credential save plans |
| [Src/HackPDM.Tests/Core/PathAndTreeCaseTests.cs](Src/HackPDM.Tests/Core/PathAndTreeCaseTests.cs) | `PathAndTreeCaseTests` | Case-insensitive/variant vault segment resolution, `QueryTree` lazy & full merging, and `QueryEntryList` merging |
| [Src/HackPDM.Tests/Core/PathCopyPolicyTests.cs](Src/HackPDM.Tests/Core/PathCopyPolicyTests.cs) | `PathCopyPolicyTests` | `PathCopyPolicy` relative/breadcrumb and absolute vault path formatting |
| [Src/HackPDM.Tests/Core/PreviewImageValidatorTests.cs](Src/HackPDM.Tests/Core/PreviewImageValidatorTests.cs) | `PreviewImageValidatorTests` | PNG/JPEG/BMP/GIF/WebP magic-byte & 4 MiB limit validation |
| [Src/HackPDM.Tests/Core/ProfileStatusPolicyTests.cs](Src/HackPDM.Tests/Core/ProfileStatusPolicyTests.cs) | `ProfileStatusPolicyTests` | `ProfileStatusPolicy` ring-buffer capping, counts, and status message filtering |
| [Src/HackPDM.Tests/Core/ProfileStoreValidationTests.cs](Src/HackPDM.Tests/Core/ProfileStoreValidationTests.cs) | `ProfileStoreValidationTests` | `ProfileStore` validation, malformed JSON rejection, and atomic round-trips |
| [Src/HackPDM.Tests/Core/QueryDependenciesTests.cs](Src/HackPDM.Tests/Core/QueryDependenciesTests.cs) | `QueryDependenciesTests` | `QueryDependencies` batching, deduplication, and checkout ownership lookup |
| [Src/HackPDM.Tests/Core/SafeOpenPolicyTests.cs](Src/HackPDM.Tests/Core/SafeOpenPolicyTests.cs) | `SafeOpenPolicyTests` | `SafeOpenPolicy` containment, blocked extensions, and Unix execute-bit checks |
| [Src/HackPDM.Tests/Core/SandboxIsolationTests.cs](Src/HackPDM.Tests/Core/SandboxIsolationTests.cs) | `SandboxIsolationTests` | `enforce_sandbox_isolation` / `SandboxedDependency` boundary handling |
| [Src/HackPDM.Tests/Core/SearchPolicyTests.cs](Src/HackPDM.Tests/Core/SearchPolicyTests.cs) | `SearchPolicyTests` | `SearchPolicy` typed property filter validation and `EntrySearchQuery` assembly |
| [Src/HackPDM.Tests/Core/SecurityPathsAndUpdaterFixTests.cs](Src/HackPDM.Tests/Core/SecurityPathsAndUpdaterFixTests.cs) | `SecurityPathsAndUpdaterFixTests` | Vault path traversal, symlink defense, and updater URL/checksum security fixes |
| [Src/HackPDM.Tests/Core/ShellLauncherTests.cs](Src/HackPDM.Tests/Core/ShellLauncherTests.cs) | `ShellLauncherTests` | `ShellLauncher` control-character rejection and safe process launch checks |
| [Src/HackPDM.Tests/Core/SingleFileAndVersioningTests.cs](Src/HackPDM.Tests/Core/SingleFileAndVersioningTests.cs) | `SingleFileAndVersioningTests` | `ClientUpdate.Current`/`CurrentText`/`ResolveVersionText`, GitHub release asset selection, single-file MSBuild flags, and `HackPDM.iss` versioning |
| [Src/HackPDM.Tests/Core/SingleInstanceGuardTests.cs](Src/HackPDM.Tests/Core/SingleInstanceGuardTests.cs) | `SingleInstanceGuardTests` | Exclusive lock contention, release/re-acquire, and env-var bypass behavior |
| [Src/HackPDM.Tests/Core/SolidWorksAndGraphFixTests.cs](Src/HackPDM.Tests/Core/SolidWorksAndGraphFixTests.cs) | `SolidWorksAndGraphFixTests` | SolidWorks parser and graph layout/filter regression fixes |
| [Src/HackPDM.Tests/Core/SwFileReaderTests.cs](Src/HackPDM.Tests/Core/SwFileReaderTests.cs) | `KitBotFactAttribute`, `SwFileReaderOleTests`, `SwFileReaderModernTests`, `SwStreamStoreChunkTests`, `SwPreviewTests`, `VersionPreviewStagingTests`, `SwHardeningTests`, `SwFileReaderRobustnessTests`, `SwFormatLoggingTests` | OLE2 & ZIP/modern SolidWorks stream parsing, custom properties, config headers, preview extraction/staging, fuzz/corruption hardening (`SwSamples`) |
| [Src/HackPDM.Tests/Core/SwReferenceResolverTests.cs](Src/HackPDM.Tests/Core/SwReferenceResolverTests.cs) | `SwReferenceResolverTests`, `KitBotDependencyTreeTests` | Foreign drive/vault reference mapping, vault-escape blocking, and KitBot assembly dependency scans |
| [Src/HackPDM.Tests/Core/UiLockPolicyTests.cs](Src/HackPDM.Tests/Core/UiLockPolicyTests.cs) | `UiLockPolicyTests` | `UiLockPolicy` window classification, shortcut gating, focus eviction, and tooltips |
| [Src/HackPDM.Tests/Core/UiPureRulesTests.cs](Src/HackPDM.Tests/Core/UiPureRulesTests.cs) | `UiPureRulesTests` | Linked pure UI rules (`ThemeRules`, `WindowPresetRules`, `ViewModelRules`, `OdooFileTypeRules`, etc.) |
| [Src/HackPDM.Tests/Core/UpdateHandoffPolicyTests.cs](Src/HackPDM.Tests/Core/UpdateHandoffPolicyTests.cs) | `UpdateHandoffPolicyTests` | `UpdateHandoffPolicy` manifest+legacy resolution, extension checks, and platform prompts |
| [Src/HackPDM.Tests/Core/WorkingFolderTests.cs](Src/HackPDM.Tests/Core/WorkingFolderTests.cs) | `WorkingFolderTests` | `PwaPaths.IsInside` boundary checks, symlink escape rejection in `LocalFileWriter`, and corrupt SolidWorks commit blocks |
| [Src/HackPDM.Tests/Operations/AuditCorePdmOpsFixTests.cs](Src/HackPDM.Tests/Operations/AuditCorePdmOpsFixTests.cs) | `AuditCorePdmOpsFixTests` | Core PDM checkout/commit/download/delete operation audit fixes against `MockOdooServer` |
| [Src/HackPDM.Tests/Operations/AutomationBridgeSmokeTests.cs](Src/HackPDM.Tests/Operations/AutomationBridgeSmokeTests.cs) | `AutomationBridgeSmokeTests`, `AutomationVaultBoundaryTests` | End-to-end automation pipe handshake, command dispatch, policy gates, and vault/screenshot boundary tests |
| [Src/HackPDM.Tests/Operations/AutomationLifecycleFixTests.cs](Src/HackPDM.Tests/Operations/AutomationLifecycleFixTests.cs) | `AutomationLifecycleFixTests` | Automation bridge startup/shutdown, cancellation, and subscription lifecycle fixes |
| [Src/HackPDM.Tests/Operations/ClientUpdateTests.cs](Src/HackPDM.Tests/Operations/ClientUpdateTests.cs) | `ClientUpdateTests`, `OdooServerSettingsParityTests` | SemVer/prerelease parsing, `CheckVersion` ranges, Schema-1 `client_releases_json` per-RID resolution, legacy scalar fallbacks, SHA-256 download verification |
| [Src/HackPDM.Tests/Operations/CoreConcurrencyFixTests.cs](Src/HackPDM.Tests/Operations/CoreConcurrencyFixTests.cs) | `CoreConcurrencyFixTests` | Race-condition, locking, cancellation, and concurrent-access fixes across Core services |
| [Src/HackPDM.Tests/Operations/CorePdmMediumHardeningTests.cs](Src/HackPDM.Tests/Operations/CorePdmMediumHardeningTests.cs) | `CorePdmMediumHardeningTests` | Core PDM hardening across transfers, retries, staging, and validation paths |
| [Src/HackPDM.Tests/Operations/DependencyGraphLoaderTests.cs](Src/HackPDM.Tests/Operations/DependencyGraphLoaderTests.cs) | `DependencyGraphLoaderTests` | `hp.entry.dependency_graph` RPC parsing and direction handling |
| [Src/HackPDM.Tests/Operations/OdooEndpointTests.cs](Src/HackPDM.Tests/Operations/OdooEndpointTests.cs) | `OdooEndpointTests` | Endpoint normalization, HTTPS enforcement, and rejection of userinfo/query/fragment URLs |
| [Src/HackPDM.Tests/Operations/OdooTransportAndRpcHardeningTests.cs](Src/HackPDM.Tests/Operations/OdooTransportAndRpcHardeningTests.cs) | `OdooTransportAndRpcHardeningTests` | Streaming JSON-RPC parsing, error handling, retry semantics, and HTTP edge cases |
| [Src/HackPDM.Tests/Operations/PauseAndDownloadResumeTests.cs](Src/HackPDM.Tests/Operations/PauseAndDownloadResumeTests.cs) | `PauseAndDownloadResumeTests` | `OperationPauseController`, adaptive download batching, and `OpDownloadResume` checkpoint persistence across pause/resume |
| [Src/HackPDM.Tests/Operations/PdmDeleteOperationsValidationTests.cs](Src/HackPDM.Tests/Operations/PdmDeleteOperationsValidationTests.cs) | `DeleteOperationsValidationTests`, `PdmDeleteOperationsValidationTests` | Null/empty ID guards, `OpDelete` entry/directory delete/restore, `forceReleased`, and released-item immutability error handling |
| [Src/HackPDM.Tests/Operations/PdmOperationLockTests.cs](Src/HackPDM.Tests/Operations/PdmOperationLockTests.cs) | `PdmOperationLockTests` | `IPdmOperationLock` mutual exclusion, `AsyncLocal` re-entrancy, and `AutomationRegistry` `Busy` mapping via `AutomationPipeClient` |
| [Src/HackPDM.Tests/Operations/RpcAndWorkflowProductionTests.cs](Src/HackPDM.Tests/Operations/RpcAndWorkflowProductionTests.cs) | `RpcAndWorkflowProductionTests` | Concurrency/retry/batching/checkout/commit/download/search/ring-buffer/profile-store regression suite against `MockOdooServer` |
| [Src/HackPDM.Tests/Operations/RpcConnectionReuseTests.cs](Src/HackPDM.Tests/Operations/RpcConnectionReuseTests.cs) | `RpcConnectionReuseTests` | `SocketsHttpHandler` connection reuse and HTTP/1.0 close tolerance |
| [Src/HackPDM.Tests/Integration/OdooIntegrationTests.cs](Src/HackPDM.Tests/Integration/OdooIntegrationTests.cs) | `OdooTestServer`, `OdooFactAttribute`, `BigFileFactAttribute`, `OdooTheoryAttribute`, `OdooCollection`, `OdooIntegrationTests` | Live Odoo login, lookup tables, and base RPC contract checks |
| [Src/HackPDM.Tests/Integration/LiveVaultTests.cs](Src/HackPDM.Tests/Integration/LiveVaultTests.cs) | `LiveVaultTests` | Shared base fixture configuring temporary vaults and `PdmWorkflowService` against live Odoo |
| [Src/HackPDM.Tests/Integration/FolderActionsTests.cs](Src/HackPDM.Tests/Integration/FolderActionsTests.cs) | `FolderActionsTests` | Live recursive vs top-only folder commit, get latest, checkout, and undo checkout on KitBot samples |
| [Src/HackPDM.Tests/Integration/PdmWorkflowTests.cs](Src/HackPDM.Tests/Integration/PdmWorkflowTests.cs) | `PdmWorkflowTests` | Live end-to-end commit, get latest, checkout/un-checkout, historical version download, and delete/restore workflows |
| [Src/HackPDM.Tests/Integration/SolidWorksLifecycleTests.cs](Src/HackPDM.Tests/Integration/SolidWorksLifecycleTests.cs) | `SolidWorksLifecycleTests` | Live SolidWorks assembly commit, checkout, property/relationship verification, and permanent delete |
| [Src/HackPDM.Tests/Integration/VersionPreviewTests.cs](Src/HackPDM.Tests/Integration/VersionPreviewTests.cs) | `VersionPreviewTests` | Live `preview_image` upload and round-trip verification |

### 7.3 CAD Sample Fixtures (`support_files/`)

- **Tracked SolidWorks Sample Fixtures (6)**: [support_files/asm.delta](support_files/asm.delta), [support_files/asm.signature](support_files/asm.signature), [support_files/new.SLDASM](support_files/new.SLDASM), [support_files/new.SLDPRT](support_files/new.SLDPRT), [support_files/old.SLDASM](support_files/old.SLDASM), [support_files/old.SLDPRT](support_files/old.SLDPRT).
- **On-Demand KitBot Fixtures (gitignored)**: `support_files/KitBot FRC 2026_SW2026/` (`10` `.SLDPRT`/`.SLDASM` files) are materialized on demand by `SwSamples.EnsureKitBot` in [Src/HackPDM.Tests/Core/SwFileReaderTests.cs](Src/HackPDM.Tests/Core/SwFileReaderTests.cs) for `SwFileReaderTests`, `SwReferenceResolverTests`, `FolderActionsTests`, and `SolidWorksLifecycleTests`.

---

## 8. Cross-Layer Dependency Matrix

### 8.1 Desktop Client (`Src/HackPDM`) ↔ Core Library (`Src/HackPDM.Core`) & OS APIs

| Desktop Client Surface (`Src/HackPDM`) | Core / Platform Target | Direction & Contract |
| :--- | :--- | :--- |
| `AppComposition`, `HackFileManagerViewModel.Commands.cs`, `SearchOdooViewModel`, `StatusSettingsViewModel`, `HackApp` | `IPdmWorkflowService` / `PdmWorkflowService`, `IPdmOperationLock` / `PdmOperationLock` | UI → Core: Lock-serialized `GetLatestAsync`, `CheckoutAsync`, `CheckoutLatestAsync`, `PlanCheckoutAsync`, `UnCheckoutAsync`, `CommitAsync`, `CollectCommitFilesAsync`, `LogicalDeleteAsync`, `LogicalDeleteDirectoriesAsync`, `RestoreDeletedInDirectoryAsync`, `RestoreDirectoriesAsync`, `PermanentDeleteAsync`, `PermanentDeleteDirectoriesAsync`, `ResumeDownloadAsync`, `PrepareForShutdown` |
| `AppComposition`, `HackFileManagerViewModel.*`, `SearchOdooViewModel` | `IEntryFileService` / `EntryFileService`, `SafeOpenPolicy`, `EntryActionRules`, `PathCopyPolicy` | UI → Core: Vault path resolution, safe-open validation, action eligibility, single-version download/copy, open local/temp files, delete local files |
| `AppComposition`, `EntryDetailStore`, `HackFileManagerViewModel.Inspector.cs`, `DependencyGraphViewModel` | `IQueryEntryDetails` / `QueryEntryDetails` | UI → Core: Blob-free `HistoryRow`/`ParentRow`/`ChildrenRow`/`PropertiesRow` (1-RPC)/`VersionRow` tabs, previews, `UploadPreviewImageAsync` |
| `AppComposition`, `HackFileManagerViewModel`, `DependencyGraphViewModel` | `IQueryTree` / `QueryTree` | UI → Core: Load shallow/lazy folder layers (`LoadRootLayerAsync`, `LoadChildrenLayerAsync`, `EnsurePathLoadedAsync`) and full merged `DirectoryNode` trees (`LoadAsync`) |
| `AppComposition`, `HackFileManagerViewModel.*` | `IQueryEntryList` / `QueryEntryList` | UI → Core: Load folder `EntryListResult` rows/statuses (`TryFastChecksum` + `_checksumCache`) and refresh individual local changes |
| `AppComposition`, `SearchOdooViewModel`, `SearchRules` | `IQuerySearch` / `QuerySearch`, `SearchPolicy` | UI → Core: Validate filters, build/execute `EntrySearchQuery` searches, and load `HpProperty` filter definitions |
| `AppComposition`, `HackFileManagerViewModel.Watcher.cs` | `ILocalFileWatcher` / `LocalFileWatcher`, `LocalChangeBatcher` | Bidirectional: Watch `PwaPaths.Vault` and consume coalesced `LocalFileChange` batches |
| `AppComposition`, `ProfileManagerViewModel`, `ProfileStatusRules`, `NotLoggedInView`, `AboutUpdatesViewModel`, `HomeView` | `LoginSession`, `ProfileStatusPolicy`, `ProfileStore`, `OdooDefaults`, `HackDefaults`, `OdooSettingsPolicy`, `HackSettingsPolicy`, `OdooEndpoint`, `OdooConnection`, `CrossPlatformCredentialManager` | Bidirectional: Cancellable login/connection checks, logout lifecycle, endpoint/folder policies, JSON profile load/save, status filtering, fail-closed OS keychain / session-only status (`IsDegraded`/`DegradedWarning`), `VersionMismatchMessage` gating |
| `OdooFileTypeManagerViewModel`, `Infrastructure/Assets.cs` | `OdooLookupCache`, `HpDirectory`, `HpType`, `HpEntryNameFilter`, `HpProperty`, `HpEntry`, `HpVersion` | UI → Core: Refresh/read cached lookup tables, query folder entries in Graph, resolve custom type icons |
| `DependencyGraphViewModel`, `NodeGraphView`, `ThemeService` | `DependencyGraphLoader`, `GraphFilter`, `GraphLayout`, `LinkRaster`, `LinkPath`, `GraphTheme` | UI → Core: Fetch graph, filter depth/breadth/paths, Sugiyama layout, `ArrayPool` CPU BGRA rasterization & graph palettes |
| `HackUpdater`, `UpdateRules`, `AboutUpdatesViewModel`, `NotLoggedInView` | `ClientUpdate`, `UpdateHandoffPolicy`, `UpdateInfo`, `VersionCheckResult` | UI → Core: Check Schema-1 `client_releases_json` / `client_version` / GitHub latest release, download & SHA-256 verify `.exe`/`.tar.gz` packages, format platform handoff prompts |
| `AppSettingsBackend`, `AppSettingsStore`, `ThemeService`, `AccessibilityService`, `StatusDialogViewModel` | `AppDataPaths`, `AtomicFileStore`, `JsonFileSettingsProvider`, `AppUiConfig`, `PwaPaths`, `ThemePresets`, `MaterialRoles` | UI → Core: Atomic `settings.json` / `ui-config.json` storage, vault/temp path rules, Material palette/form/alternating-row definitions, typography choices |
| `HackApp`, `Program`, `AboutUpdatesViewModel`, `StatusDialogViewModel`, `StatusWindowReporter`, `TransferProgressModel` | `SingleInstanceGuard`, `DiagnosticsBundleExporter`, `HackLogger`, `LogRedactor`, `IOperationReporter`, `OperationPauseController`, `ObservableRingBuffer<T>`, `TransferRateTracker`, `AsyncDelay` | Bidirectional: Single-instance lock, redacted diagnostics ZIP export, buffered redacted logs, crash dumps, operation progress/pause/cancel/rate streaming |
| `AutomationHost`, `UiAutomationCommands.*`, `UiInspector`, `ViewModelAutomation`, `MessageBox`, `DialogService` | `AutomationOptions`, `AutomationRegistry`, `AutomationBridgeServer`, `AutomationPathGuard`, `CoreAutomationCommands`, `AutomationPluginLoader`, `AutomationDialogScope`, `PngEncoder` | Bidirectional: Expose 87 Core + UI commands, screenshot containment/policy guards, live events, screenshots, and `AsyncLocal` dialog auto-answering |
| `HomeView`, `DialogService`, `UiLockCoordinator`, `UiLockRules`, `PipWindow`, `WindowHelper` | `UiLockPolicy`, `OperationLockGate`, `IPdmOperationLock`, `WindowPresetKeys` | UI ↔ Core: Enforce partial-shell & secondary-window UI locking during active PDM operations |
| `FilePickerService`, `WindowHelper`, `MessageBox`, `AccessibilityService`, `X11WindowInterop` | WinRT Pickers / `AppWindow` / `user32.dll` / Linux `libX11.so.6` | UI → OS: Native file pickers, Win32 fallback dialogs/DPI/icons, Linux X11 render-child sync and screen geometry |

### 8.2 Core Library & CI Tooling ↔ External Odoo 16.0 Backend (`moonxbears/wyrmpdm-odoo`)

| Core / CI Caller | External Odoo Endpoint / Model & Method | Direction & Purpose |
| :--- | :--- | :--- |
| `OdooRpc.LoginAsync`, `ProfileManagerViewModel.TestConnectionAsync` | `POST /jsonrpc` (`common.login`, `common.version`) | Authenticate user UID and probe Odoo server version |
| `OdooRpc`, `Repository<T>`, `CoreAutomationCommands` | `object.execute` / `execute_kw` (`search`, `search_count`, `search_read`, `read`, `create`, `write`, `unlink`, `fields_get`, `related_browse`) | Guarded ORM CRUD and zero-`Clone()` streaming relation projection |
| `PdmWorkflowService.IsCurrentUserPdmAdminAsync` | `res.users.has_group("hackpdm.group_pdm_admin")` | Check administrator privilege before permanent delete |
| `OdooLookupCache.LoadAsync` | `res.users`, `hp.node`, `hp.settings`, `hp.category`, `hp.type`, `hp.property`, `hp.entry.name.filter`, `hp.directory(1)` | Warm session lookup caches (including `client_releases_json`, `protocol_version`, `enforce_sandbox_isolation`) and register workstation `hp.node` |
| `.github/workflows/release.yml`, `rollout-update.yml` (via `deps/odoo/deploy/publish_client_release.py`) | `/xmlrpc/2/common`, `/xmlrpc/2/object` (`hp.settings`) | Upsert Schema-1 `client_releases_json` (`win-x64`, `linux-x64`, `osx-arm64`, `osx-x64`, `--edition lite`) and legacy `client_*` scalar keys |
| `HpDirectory` (`QueryTree`, `QueryEntryList`, `PdmWorkflowService`, `OpCommit`, `OpDelete`) | `hp.directory`: `search_read` (`GetDirectSubdirectoriesAsync`), `get_children_directories_by_id`, `get_entries`, `get_all_entry_ids`, `last_available_directory`, `create`, `logical_delete`, `permanent_delete`, `restore` | Shallow/full directory tree browse, entry listing, path resolution, and directory delete/restore |
| `OpDelete` (`PdmWorkflowService`) | `hp.entry`: `write` (`deleted`), `permanent_delete` (`force_released`) | Soft delete/restore and atomic admin purge |
| `DependencyGraphLoader` (`DependencyGraphViewModel`, `CoreAutomationCommands.Vault`) | `hp.entry.dependency_graph` | Bidirectional BFS dependency graph (`roots`, `nodes`, `edges`, `truncated`) |
| `OpCheckout`, `VersionFileService` (`PdmWorkflowService`) | `hp.version.checkout_entry` (single or batched `[versionIds, nodeId]`); `hp.entry.write` (`is_checked_out=False`, `checkout_*=false`) | Check out entry/batch to user + node or release checkout lock |
| `OpDownload`, `QueryDependencies` | `hp.version`: `get_recursive_dependency_entries`, `get_recursive_dependency_entries_by_entries`, `get_recursive_dependency_versions` | Resolve transitive assembly/drawing dependencies |
| `ContentTransfer`, `VersionFileService`, `QueryEntryDetails` | `hp.version`: `read` (metadata or `file_contents` only), `read_contents` (`<= 8 MiB`), `write` (`preview_image`); `hp.entry.related_browse` (`version_ids.version_property_ids`) | Inline/chunked binary downloads, 1-RPC property inspection, and preview upload |
| `ContentTransfer`, `OpCommitStaging`, `HpPDMCommit` | `hp.upload`: `upload_begin`, `upload_chunk`, `upload_finish`; `hp.record.staged.create`; `hp.pdm.commit`: `create`, `start_commit`, `clear_commit`, `read` | Chunked spool upload (`> 4 MiB`), multi-model staging, atomic commit execution & transit-error polling |
