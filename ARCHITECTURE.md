# HackPDM (`wyrmpdm`) Architecture

High-level production architecture for the HackPDM desktop client, pure `.NET 10` core engine, and external Odoo 16.0 `hackpdm` server contract ([`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo)). For a complete file-by-file catalog of **names, purposes, responsibilities, callers, and callees**, see [`CODEBASE_MAP.md`](CODEBASE_MAP.md).

---

## 1. System Topology & Solution Layout

```text
wyrmpdm/
├── Src/
│   ├── HackPDM.Core/         # Pure .NET 10 (C# 14) Core engine: Odoo JSON-RPC, Queries, Ops, PDM, SolidWorks, Graph, Credentials, Theming, Automation
│   ├── HackPDM/              # Primary Windows WinUI 3 (net10.0-windows10.0.26100.0) & cross-platform Uno Skia Desktop (net10.0-desktop) client
│   └── HackPDM.Tests/        # xUnit v2 (2.9.3, net10.0) suite: 37 .cs files across Characterization, Compatibility, Core, Integration, Mocks, Operations, TestHelpers
├── installer/                # Windows Inno Setup 6.3+ script (HackPDM.iss)
├── packaging/linux/          # Linux .desktop entry and desktop-entry installer script
├── docs/                     # Quickstart, Admin Runbook, Releasing, Automation, and audit reports
├── support_files/            # CAD test fixtures (assembly/part pairs & signatures)
└── deps/odoo/ (gitignored)   # Optional local or CI sparse/full checkout of external moonxbears/wyrmpdm-odoo
```

```mermaid
flowchart LR
    UI["Desktop Client - Src/HackPDM (WinUI 3 primary on Windows / Uno Skia Desktop)"] -->|"AppComposition / Queries / Services"| Core["Core Engine - Src/HackPDM.Core (.NET 10)"]
    Core -->|"HTTPS JSON-RPC (/jsonrpc)"| Proxy["TLS Reverse Proxy (Caddy / nginx)"]
    Proxy -->|"127.0.0.1:8069"| Odoo["External Odoo 16.0 Server (moonxbears/wyrmpdm-odoo)"]
    Odoo --> PG[("PostgreSQL 15 Metadata & ACLs")]
    Odoo --> FS[("Odoo Filestore Attachments & Upload Spools")]
    Core <-->|"Fail-Closed OS Keychains (Memory Fallback)"| Creds["Win32 Credential Manager / macOS Keychain / Linux libsecret"]
    Core <-->|"SwFileReader + SwStreamStore / Optional SWDocMgr COM"| CAD["Local Vault (PWA) & SolidWorks Files"]
    UI <-->|"NDJSON Pipe / Unix Socket"| Auto["Automation Bridge (87 Commands)"]
    UI -->|"HTTPS + SHA-256"| Updates["GitHub Releases or Internal Share"]
```

### Dependency Direction & Testability Contract

1. **`HackPDM.Core`** ([`Src/HackPDM.Core/HackPDM.Core.csproj`](Src/HackPDM.Core/HackPDM.Core.csproj)) targets `net10.0` (C# 14, pinned by [`Directory.Build.props`](Directory.Build.props) and [`global.json`](global.json)) with **zero UI dependencies** (no `Microsoft.UI.*`, `Uno.*`, or `CommunityToolkit.Mvvm`). All RPC transport, hashing, local file watching, query/operation pipelines, SolidWorks compound-file/chunked parsing, credential management, theming models, Sugiyama graph layout/rasterization, and the headless automation server run independently and are tested directly in [`Src/HackPDM.Tests/HackPDM.Tests.csproj`](Src/HackPDM.Tests/HackPDM.Tests.csproj) (`37` `.cs` files via `InternalsVisibleTo`).
2. **`HackPDM`** ([`Src/HackPDM/HackPDM.csproj`](Src/HackPDM/HackPDM.csproj), `Uno.Sdk` `6.7.30`) targets `net10.0-windows10.0.26100.0` (WinUI 3, `WindowsAppSDKSelfContained=true`, `DefaultLanguage=en-US`, `PublishReadyToRun=True` outside Debug — the primary Windows development, testing, and shipping target) alongside `net10.0-desktop` (Uno Skia Desktop for cross-platform Linux, macOS, and Windows). Services and ViewModel factories are wired in [`AppComposition`](Src/HackPDM/AppComposition.cs) following a strict three-tier split:
   - **Pure-C# Rules & State Models (`*Rules.cs` + pure UI state models)** — `22` WinUI-free stateless rule modules (`ActionRules`, `ColumnRules`, `DialogRules`, `EntryListRules`, `EntrySelectionRules`, `FolderBadgeRules`, `GraphViewRules`, `HackSettingsRules`, `LayoutRules`, `OdooFileTypeRules`, `OdooSettingsRules`, `PathCopyRules`, `ProfileStatusRules`, `SearchRules`, `SelectionRules`, `ThemeRules`, `TreeRules`, `UiLockRules`, `UpdateRules`, `ViewModelRules`, `WatcherRules`, `WindowPresetRules`) plus pure-C# UI state models (`AppSettingsBackend`, `TreeBranchGeometry`, `LogDrainBuffer`, `TransferProgressModel`).
   - **MVVM ViewModels (`*ViewModel.cs`)** — `ObservableObject` / `OperationViewModel` state, `[RelayCommand]` entry points, and cancellation via `CtsHelper` (zero WinUI XAML/brush types).
   - **Views, Controls, Windowing & Infrastructure (`*.xaml.cs`, `Controls/`, `Windowing/`, `Infrastructure/`)** — WinUI/Uno visual tree management, splitter/docking orchestration, dispatcher-sliced rendering, and modal dialogs.
3. **External Odoo Server Boundary (`moonxbears/wyrmpdm-odoo`)**: Server-side Odoo 16.0 addon code (`addons/hackpdm/` v`16.0.1.2.0`), Docker/Caddy/nginx deploy stacks, `deploy/publish_client_release.py`, and Odoo CI images live in [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo). `/deps/odoo/` is gitignored in `wyrmpdm` and populated only when checked out optionally for local server work or by CI workflows ([`.github/workflows/odoo-integration.yml`](.github/workflows/odoo-integration.yml), [`.github/workflows/windows-release.yml`](.github/workflows/windows-release.yml), [`.github/workflows/rollout-update.yml`](.github/workflows/rollout-update.yml)).

---

## 2. Subsystem Architecture

### Desktop Client (`Src/HackPDM/`)

Feature directories: `Assets`, `Automation`, `Controls`, `Dialogs`, `FileManager`, `Graph`, `Infrastructure`, `Login`, `Platforms`, `Properties`, `Search`, `Settings`, `Shell`, `Status`, `Storage`, `Styles`, `Themes`, `Windowing`.

- **Entry, Startup & Lifecycle (`Platforms/Desktop/Program.cs`, `App.xaml.cs`, `AppComposition.cs`, `MainWindow.xaml.cs`, `Shell/`):**
  - On non-Windows desktop (`#if !WINDOWS`), `Program.Main` configures `HACKPDM_X11_RENDERER` (defaulting to `software` to avoid GPU/driver crashes in Uno 6.7; supports `opengl` and `vulkan`) and boots `UnoPlatformHostBuilder`.
  - `HackApp()` begins `AppSettingsStore.StartPreload()`, registers crash handlers (`HackLogger.WriteCrashDump`), configures Uno font/progress-ring/bindable-metadata providers on `#if !WINDOWS`, and resolves initial `RequestedTheme`.
  - `HackApp.OnLaunched` awaits `AppSettingsStore.EnsureLoadedAsync()`, applies saved theme & accessibility resources (`ApplySavedThemeAndAccessibility`), initializes `AppComposition.InitializeDefaults()`, applies the saved startup window preset (`WindowHelper.ApplyMainWindowStartupState`), mounts `HomeView` into `MainWindow.ContentFrame`, attaches `AppComposition.Theme`, calls `Window.Activate()` + `WindowHelper.FinishActivation`, and initializes `AutomationHost.Initialize(Window)` (deferring bridge startup until after first frame / `HomeView.Loaded`).
  - Shutdown (`MainWindow_Closing`, `Window_Closed`, `ShutdownForUpdateAsync`) confirms/waits on active commits safely, captures tracked window/workspace layouts, flushes `UIStorage` and `HackLogger`, disposes `LocalFileWatcher`, and stops `AutomationHost`.
- **File Manager (`Src/HackPDM/FileManager/`):**
  - `HackFileManagerView` is split across focused partials (`HackFileManagerView.xaml.cs`, `.EntryList.cs`, `.Layout.cs`, `.Tree.cs`), paired with `HackFileManagerViewModel` partials (`.cs`, `.Commands.cs`, `.Inspector.cs`, `.Watcher.cs`) and pure rule modules (`ActionRules`, `ColumnRules`, `EntryListRules`, `FolderBadgeRules`, `LayoutRules`, `PathCopyRules`, `SelectionRules`, `TreeRules`, `WatcherRules`).
  - **Shallow / lazy folder tree loading:** Initial tree load uses `QueryTree.LoadRootLayerAsync` + `ReloadExpandedLayersAsync` so only the root and previously expanded branches are fetched (`HpDirectory.GetDirectSubdirectoriesAsync`). Expanding an unrealized node (`FolderTreeView.NodeExpansionChanged` -> `EnsureNodeLayerMaterializedAsync` -> `LoadDirectoryLayerAsync` -> `DirectoryTreeBuilder.PopulateChildrenLayerAsync`) materializes that layer on demand; typing in the folder filter calls `EnsureFullTreeForFilterAsync` (`QueryTree.LoadAsync`) when needed.
  - **Lazy visual tree (`x:Load`) & inspector RPC gating:** `OdooEntryList` (`IsFlatTableLoaded`), `GroupedEntryContainer` (`IsGroupedListLoaded`), `ChangesTabContent` (`IsChangesTabLoaded`), and `VersionTabs`/`PreviewWell` (`IsInspectorLoaded`) remain unloaded until revealed. `EntryDetailStore` memoizes loaded detail tabs per `(Id, LatestId, FullName)` entry key, and `HackFileManagerViewModel.SetInspectorVisibility` defers detail/preview RPCs while Details or Preview panes are collapsed (keeping Preview active while `PipWindow` is open).
- **Reusable Controls & Styling (`Src/HackPDM/Controls/`, `Styles/HackControls.xaml`, `App.xaml`):**
  - `FolderTreeView` + `TreeData` (`DirectoryTreeBuilder.BuildSlicedAsync` / `PopulateChildrenLayerAsync`) + `TreeBranchGuides` (`TreeBranchGeometry`) keep WinUI 3 `TreeView` in `IsContentMode` (`ItemsSource` of `TreeData`), sync `TreeViewItem.HasUnrealizedChildren`, and coalesce mouse-wheel bursts with a `DispatcherQueueTimer`.
  - `EntryTableView` (`EntrySelectionRules`), `EntryListGrouping`, `EntryDetailStore`, `EntryDetailTabs` (`ThemeResources.Set` for selected tab foreground), `DetailCellTemplates`, `PaneSplitter`, and `RowSizing` — applying theme-aware alternating row tinting (`UseAlternatingRowColors`, `TableViewRowBackgroundAlternate`) across flat tables, detail tables, and grouped lists. On Windows (`net10.0-windows10.0.26100.0`), `EntryTableView` preserves `WinUI.TableView`'s `DefaultTableViewRowStyle` (`ContentTemplateRoot`), whereas `#if !WINDOWS` applies `LeanTableViewRowStyle` (both targets use `LeanTableViewCellStyle`).
- **Windowing & Operation Locking (`Src/HackPDM/Windowing/`):**
  - `UiLockRules` classifies windows into `PartialMainShell` (`MainWindow` / `HomeView`), `Exempt` (`StatusDialogView` / `MessageBox`), or `LockEntireWindow` (secondary windows). `UiLockCoordinator` tracks secondary windows and disables input, reduces opacity (`0.65`), and closes open popups while `IPdmOperationLock` is held, keeping Status and modal dialogs interactive.
  - `WindowHelper`, `WindowPresetRules`, `WindowStateTracker`, `PipWindow`, and `X11WindowInterop` manage window sizing, layout capture, and X11 render-child synchronization.
- **Status, Search, Graph, Login, Settings, Themes & Storage:**
  - `Status/`: `LogDrainBuffer` (dual queue coalescing `PROCESSING` bursts at `IncrementalBatchCap = 10` on `75ms` flushes; full drain on completion), `TransferProgressModel`, `StatusWindowReporter`, `StatusDialogViewModel`, `StatusDialogView` (`x:Load="{x:Bind IsFullMode}"`).
  - `Search/`: `SearchRules`, `SearchOdooViewModel` (`[RelayCommand(AllowConcurrentExecutions = true)]` + `CtsHelper.Replace`), `SearchOdooView` (phased `x:Load` regions).
  - `Graph/`: `GraphViewRules`, `DependencyGraphViewModel`, `DependencyGraphView`, `NodeGraphView` (`40ms` raster debounce, `4ms` node realization slice budget, `MaxDetailedNodes = 150` Windows / `60` non-Windows).
  - `Login/` & `Settings/`: `ProfileManagerViewModel` (`CancelOperationCommand`), `ProfileStatusRules`, `HackUpdater`, `UpdateRules`, `ConfigurationView`, `OdooSettingsViewModel`/`OdooSettingsRules`, `HackSettingsViewModel`/`HackSettingsRules`, `OdooFileTypeManagerViewModel`/`OdooFileTypeRules`, `StatusSettingsViewModel`, `AboutUpdatesViewModel`, `AccessibilitySettingsView`, `ApplicationSettingsView`.
  - `Themes/`, `Storage/`, `Dialogs/`, `Infrastructure/`, `Automation/`: `ThemeService` (`BranchLinesChanged`, `30ms` color-picker coalesce), `ThemeRules`, `ThemeEditorViewModel`; `AppSettingsStore` + `AppSettingsBackend` (`250ms` trailing debounce, UI-thread snapshot serialization, monotonic sequence guards, atomic writes); `DialogService`/`DialogRules`/`FilePickerService`; `AccessibilityService` (`16` `.ttf` + `4` `.ttf.manifest` bundled fonts in `Assets/Fonts/`); `Assets` (`222` `.svg` file-type icons in `Assets/Icons/`, `10` `.svg` + `10` `.png` status icons in `Assets/StatusIcons/`); `AutomationHost`, `UiAutomationCommands*`, `UiInspector`, `UiThread`, `ViewModelAutomation`, `ViewModelRules`.

### Core Library (`Src/HackPDM.Core/`)

Directories: `Automation`, `Configuration`, `Credentials`, `Graph`, `Odoo` (`Models/`), `Ops`, `Pdm`, `Queries`, `Services`, `SolidWorks` (`Format/`), `Theming`, `lib`.

- **Odoo JSON-RPC (`HackPDM.Core.Odoo`):**
  - `OdooEndpoint` normalizes host/port/scheme and blocks plain HTTP to non-loopback hosts unless explicitly opted out (`InsecureReason`).
  - `OdooTransport` + `OdooRpc` dispatch `/jsonrpc` (`common.*`, `object.execute`) using pooled request buffers (`PooledBufferWriter` / `PooledJsonContent`), **zero-`Clone()` streaming response parsing** (`SendJsonAsync<TResult>` / `OdooTransport.ParseRpcResult`), direct base64 streaming for `ReadOnlyMemory<byte>`, and up to 3 automatic retries on transient transport errors for `16` `IdempotentObjectMethods` plus `common.version`.
  - `OdooDefaults` maintains `OdooConnectionSettings` and `OdooLookupCache` (`HpTypes`, `HpCategories`, `HpProperties`, `HpEntryNameFilters`, `HpSettings`, `MyNode`, `HpDirectoryRoot`, `RestrictTypes`, `RestrictProperties`, `EnforceSandboxIsolation`, `ProtocolVersion`, `ClientReleasesJson`). Typed zero-reflection `HpRecord<TSelf>` / `OdooFieldMap<T>` / `Repository<T>` models cover `HpDirectory` (including `GetDirectSubdirectoriesAsync`, `LogicalDeleteAsync`, `PermanentDeleteAsync`, `RestoreAsync`), `HpEntry`, `HpVersion`, `HpVersionProperty`, `HpPDMCommit`, `HpRecordStaged`, `HpVersionRelationship`, `IrAttachment`, `HpCategory`, `HpEntryNameFilter`, `HpNode`, `HpProperty`, `HpSetting`, `HpType`, `HpUser`, `RemoteEntryDto`, `SubdirectoryDto`, `DirectSubdirectoryDto`, and `DirectoryDeleteResult`.
- **Read-Side Queries (`HackPDM.Core.Queries`):**
  - `QueryTree` (`IQueryTree`) supports both shallow/lazy layer loading (`LoadRootLayerAsync`, `LoadChildrenLayerAsync`, `EnsurePathLoadedAsync`) via `HpDirectory.GetDirectSubdirectoriesAsync` + shallow local directory scans, and full-tree loading (`LoadAsync` -> `Shape`) via `GetSubdirectoriesAsync`.
  - `QueryEntryList` (`IQueryEntryList`) loads vault folders in parallel with local directory scans, skips disk hashing via `TryFastChecksum` when size/status allow, and caches `(Length, LastWriteUtcTicks) -> SHA-1` in a bounded `_checksumCache` (up to `10,000` entries).
  - `QueryEntryDetails` (`IQueryEntryDetails`) loads entry inspector tabs using narrowed field projections (`HistoryIncludedFields`, `VersionInfoIncludedFields`) and dotted `related_browse("version_ids.version_property_ids")`.
  - `QuerySearch` (`IQuerySearch`) and `QueryDependencies`.
- **State-Changing Operations (`HackPDM.Core.Ops`):**
  - `OpRunner` (`IOp<TReq, TPlan, TOutcome, TRes>`, `OpContext`, `OpRunOptions`) standardizes operation locking, pause/resume wiring, cancellation linking, watcher suspension, and rollback across `OpCheckout` (`CheckoutBatchSize = 500`), `OpCommit`, `OpCommitStaging`, `OpDownload`, `OpDownloadResume`, and `OpDelete` (entries and directories).
- **PDM Primitives & Services (`HackPDM.Core.Pdm`, `HackPDM.Core.Services`):**
  - `PwaPaths` enforces segment-level symlink/`ReparsePoint` containment below the canonicalized vault root (`IsInside`, `ResolveVaultPath`).
  - `DirectoryNode` (with `ChildrenLoaded`, `HasChildrenHint`, `HasSubfolders`, `MergeChildrenLayer`), `HackFile`, `Checksums`, `EntryStatusResolver`, `LocalFileWriter`, `ContentTransfer` (`ArrayPool<byte>` + `ReadOnlyMemory<byte>` streaming for `hp.upload` / `read_contents`), `TransferThrottle`, `VersionFileService`, `DependencyScanner`, and `ClientUpdate` (`SupportedManifestSchema = 1`, `DefaultEdition = "lite"` per-RID resolution + legacy scalar fallback + streaming SHA-256 verification).
  - Services: `PdmWorkflowService` (`IPdmWorkflowService`), `EntryFileService` (`IEntryFileService`), `LoginSession`, `FileManagerState`, `LocalFileWatcher` (`ILocalFileWatcher`), `IOperationReporter`, `OperationPauseController`, `PdmOperationLock` (`IPdmOperationLock`, async-flow-reentrant `AsyncLocal` lock), `ObservableRingBuffer`, `ProfileStore`, `RowModels`.
- **SolidWorks, Graph, Credentials, Configuration, Theming & Automation:**
  - `HackPDM.Core.SolidWorks`: `ISwDocumentReader` implemented by cross-platform `SwFileReader` (`Format/ConfigHeaderReader`, `OlePropertySet`, `SwStreamStore` — OLE pre-2015 + Modern 2015+ chunked parser with file-backed on-demand streaming above `DefaultInMemoryThresholdBytes = 4 MiB` and single-open `OpenStore`) and optional OS-guarded Windows COM `SWDocMgr`, plus `SwReferenceResolver`.
  - `HackPDM.Core.Graph`: `DependencyGraphLoader` -> Sugiyama pipeline (`GraphLayout`, `GraphLayerAssigner`, `GraphCrossingMinimizer`, `GraphCoordinateAssigner`, `GraphEdgeRouter`, `GraphFilter`) -> `LinkPath` / `LinkRaster` (`ArrayPool<byte>.Shared` coverage buffers + bounding-box culling).
  - `HackPDM.Core.Credentials`: `CrossPlatformCredentialManager` (`WindowsCredentialStore`, `MacKeychainStore`, `SecretServiceStore`) failing closed to a session-only in-memory store (`IsDegraded` / `DegradedWarning`, or `HACKPDM_CREDENTIAL_STORE=memory`) without ever writing credentials to disk; entries held in memory are migrated back to the OS keychain on read once available.
  - `HackPDM.Core.Configuration` & `HackPDM.Core.Theming`: `AppDataPaths`, `JsonFileSettingsProvider`, `AtomicFileStore`, `HackDefaults`, `UiSettings`, `HackLogger` (`LogRedactor`), `MaterialRoles`, `ThemePresets`, `ThemeSettings`.
  - `HackPDM.Core.Automation`: `AutomationBridgeServer`, `AutomationRegistry`, `AutomationEventHub`, `SchemaBuilder`, `CoreAutomationCommands*`, `PngEncoder` — exposing `87` total commands (`4` built-ins + `51` Core + `32` UI) over local NDJSON JSON-RPC 2.0. See [`docs/AUTOMATION.md`](docs/AUTOMATION.md).

### External Odoo 16.0 Server Companion (`moonxbears/wyrmpdm-odoo`)

The backend lives in [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo) (`addons/hackpdm/` v`16.0.1.2.0`) and implements the server side of the client's RPC contract:
- `17` concrete `hp.*` models (`hp.directory`, `hp.entry`, `hp.entry.name.filter`, `hp.version`, `hp.version.property`, `hp.category`, `hp.category.property`, `hp.property`, `hp.type`, `hp.node`, `hp.settings`, `hp.release`, `hp.release.version.rel`, `hp.release.review`, `hp.upload`, `hp.record.staged`, `hp.pdm.commit`), cumulative 3-tier RBAC (`group_pdm_viewer` -> `group_pdm_user` -> `group_pdm_admin`), `hp.domain.guard`, `hp.admin.only`, `ResUsersDomainGuard`, chunked `hp.upload` spooling, atomic `hp.pdm.commit.start_commit`, and `deploy/publish_client_release.py`.

---

## 3. Core Execution Flows

1. **Startup, Login & Version Gate:**
   `HackApp()` starts `AppSettingsStore.StartPreload()` -> `OnLaunched` awaits preload, applies saved theme/accessibility and window preset, mounts `HomeView`, attaches `ThemeService`, activates `MainWindow`, and initializes `AutomationHost` -> `ProfileManagerViewModel.LoginAsync` (cancellable via `CancelOperationCommand`) -> `LoginSession` authenticates over `OdooRpc` -> `OdooDefaults` warms lookup caches (`OdooLookupCache.LoadAsync`) -> `HackUpdater.EnsureUpdatedAsync` enforces `client_version` / `client_releases_json.required_version` and evaluates Schema-1 `client_releases_json` (`DefaultEdition = "lite"`, per-RID) or legacy scalars for verified SHA-256 updates via `ClientUpdate.DownloadInstallerAsync`.
2. **Shallow / Lazy Vault Browse, Status Resolution & Inspector:**
   `HackFileManagerViewModel` -> `QueryTree.LoadRootLayerAsync` + `ReloadExpandedLayersAsync` loads root and expanded layers using `HpDirectory.GetDirectSubdirectoriesAsync` -> `TreeRules` builds immutable `TreePlanNode` snapshots (`HasUnrealizedChildren`) off the UI thread -> `DirectoryTreeBuilder.BuildSlicedAsync` populates `FolderTreeView` (`IsContentMode`) -> expanding a collapsed folder triggers `EnsureNodeLayerMaterializedAsync` -> `QueryTree.LoadChildrenLayerAsync` -> `PopulateChildrenLayerAsync` (while typing in the folder filter loads the full tree via `EnsureFullTreeForFilterAsync`) -> `QueryEntryList` merges remote entries with local scans (`TryFastChecksum` + `_checksumCache`) -> `EntryStatusResolver` computes `FileStatus` -> `LocalFileWatcher` + `WatcherRules` apply incremental deltas -> selecting an entry loads only visible inspector panes via `EntryDetailStore`.
3. **Check Out & Undo Check Out:**
   `HackFileManagerViewModel.Commands` -> `PdmWorkflowService.PlanCheckoutAsync` checks local modifications and optional dependencies -> `OpCheckout` batches checkouts (up to `500` per `hp.version.checkout_entry` RPC) or releases via `VersionFileService.ReleaseCheckoutsAsync` -> local read-only attributes update accordingly (default undo preserves writable local edits unless `revertLocalChanges` is requested).
4. **Commit (Staged + Chunked Streaming Upload):**
   `PdmWorkflowService.CommitAsync` -> `OpCommit` + `DependencyScanner` + `ISwDocumentReader` (`SwFileReader.OpenStore` + `SwStreamStore`, or optional Windows `SWDocMgr`) extract SolidWorks references, custom properties, and thumbnails -> large files (`> 4 MiB`) stream `ReadOnlyMemory<byte>` chunks from `ArrayPool<byte>` via `ContentTransfer` to `hp.upload` -> `OpCommitStaging` stages `hp.record.staged` rows -> `HpPDMCommit.ServerCommit` invokes `hp.pdm.commit.start_commit` (with idempotent outcome polling on transient failure) to create immutable `hp.version`s atomically and mark local files read-only.
5. **Get Latest & Resumable Download:**
   `PdmWorkflowService.GetLatestAsync` / `DownloadVersionsAsync` -> `OpDownload` expands transitive dependencies via `QueryDependencies`, persists checkpoints in `OpDownloadResume` (`DownloadCheckpointTracker` when `PersistDownloadResume` is enabled), adapts batch/chunk sizes via `TransferThrottle`, uses `VersionFileService` (`FileContentsOnlyFields` fast path or `read_contents` streaming), verifies SHA-1 checksums, writes safely inside `PwaPaths.Vault` via `LocalFileWriter`, and updates read-only flags.
6. **Dependency Graph:**
   `DependencyGraphViewModel` -> `DependencyGraphLoader` calls `hp.entry.dependency_graph` -> `GraphLayout` computes Sugiyama layers/crossings/coordinates/routes off the UI thread -> `NodeGraphView` renders pooled/culled `LinkRaster` bitmaps (`40ms` debounce) and time-sliced or overview node cards.
7. **Automation Bridge:**
   When `HACKPDM_AUTOMATION=1` (or `AutomationBridgeEnabled`), `AutomationHost` starts `AutomationBridgeServer` (after first frame / `HomeView.Loaded`) on a `CurrentUserOnly` Named Pipe / Unix domain socket, writes `0600` discovery metadata to `<AppDataPaths.Data>/automation/bridge-<pid>.json`, authenticates clients via `initialize`, enforces `AutomationPolicy` (`ReadOnly`, `AllowDestructive`, `Denied`), and dispatches `87` registered built-in, Core, and UI commands.

---

## 4. Threading, Performance & Platform Constraints

- **No blocking I/O on the UI thread:** Directory scans, `DirectoryNode` mutations (guarded by `_treeLock`), `TreeRules` tree planning, `LocalFileWatcher.Watch`, `PngEncoder.FromBgra`, `OdooFileTypeManagerViewModel.LoadFromCacheAsync`, `LinkRaster` rendering, and `GraphLayout` execute off the UI thread via `Task.Run`.
- **Time-sliced UI work & lazy XAML (`x:Load`):** `DirectoryTreeBuilder.BuildSlicedAsync` (`8ms` in FileManager / `4ms` default), `TreeBranchGuides` (`5ms` slice budget), `NodeGraphView` node realization (`4ms` slice budget), `EntryTableView.DrainCellRepairs`, grouped list slicing, and `HackFileManagerViewModel.LoadEntriesAsync` yield between small batches, while `x:Load` defers hidden panes/tabs (`OdooEntryList`, `GroupedEntryContainer`, `ChangesTabContent`, `VersionTabs`/`PreviewWell`, `FullStatusRoot`, and phased `SearchOdooView`/`ThemeEditorView` regions).
- **Coalesced Dispatcher, Theme, Status & Settings Writes:**
  - ViewModels marshal updates through `UiDispatcher.RunOrPost` (resolving to `InlineUiDispatcher` in headless tests).
  - `AppSettingsBackend` coalesces UI config saves with a `250ms` trailing debounce (`UIStorage.SaveSafe()`), UI-thread snapshot serialization, monotonic sequence guards, and atomic writes; `HackFileManagerViewModel` debounces rapid layout/splitter changes (`300ms`).
  - `ThemeService` coalesces color-picker drags (`30ms`), prewarms theme dictionary bindings at low priority, and raises `BranchLinesChanged` separately so toggling tree guides does not recolor the app.
  - `StatusDialogViewModel` flushes incremental log/progress updates every `75ms` (`LogDrainBuffer` cap `10` for `PROCESSING`) and drains all remaining priority logs on completion.
- **Platform Differences (`net10.0-windows10.0.26100.0` Primary vs. `net10.0-desktop`):**
  - `SWDocMgr` COM interop and `GroupedEntryList.SelectRange(ItemIndexRange)` are `#if WINDOWS` only; `net10.0-desktop` uses `SwFileReader` and `Items` batch selection fallback.
  - `EntryTableView` uses `WinUI.TableView`'s `DefaultTableViewRowStyle` (`ContentTemplateRoot`) on Windows and `LeanTableViewRowStyle` on `#if !WINDOWS`, and `NodeGraphView.MaxDetailedNodes` is `150` on Windows vs. `60` on non-Windows.
  - Non-Windows desktop defaults to X11 software rendering (`HACKPDM_X11_RENDERER=software`) to avoid Uno 6.7 / NVIDIA Vulkan and GLX crashes; `X11WindowInterop` keeps child render surfaces synchronized with top-level X11 windows.
