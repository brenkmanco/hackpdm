# HackPDM (`wyrmpdm`) — Production Audit, Hardening & Architecture Status Report

**Report Date:** 2026-12-15  
**Repository Baseline:** `HEAD` `67e421d` (*"Split Odoo server and streamline client"*, 2026-12-15) + active Windows WinUI 3 / Accessibility & desktop CI parity work in progress (`Src/HackPDM/`, `.gitattributes`, `.github/workflows/desktop-release.yml`)  
**Scope:** Client and Core repositories ([Src/HackPDM.Core](../../Src/HackPDM.Core), [Src/HackPDM](../../Src/HackPDM), [Src/HackPDM.Tests](../../Src/HackPDM.Tests)), CI/CD ([.github/workflows](../../.github/workflows)), packaging ([installer/HackPDM.iss](../../installer/HackPDM.iss), [packaging/linux](../../packaging/linux)), and boundary reconciliation with the companion Odoo 16.0 server repository [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo).  
**Methodology Note:** This 2026-12-15 refresh is a static repository and diff audit synchronized across all project documentation. Live `dotnet build` / `dotnet test` execution is owned concurrently by the parallel Windows SDK parity engineering swarm (`75839bc2`); historical test counts from earlier M5 / E2E gates are labeled explicitly as historical baselines.

---

## 1. Executive Summary & Current Repository Health

HackPDM (`wyrmpdm`) is an open-source, local-first Product Data Management (PDM) desktop client targeting **Windows WinUI 3 (`net10.0-windows10.0.26100.0`, primary dev/test/shipping target)** and **cross-platform Uno Platform Skia Desktop (`net10.0-desktop`)**, paired over JSON-RPC 2.0 (`/jsonrpc`) with an external Odoo 16.0 + PostgreSQL 15 server repository ([`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo)).

### What Changed Since the Pre-Split M1–M5 Audit

1. **Odoo Server Split (`67e421d`, 2026-12-15):** All Odoo 16.0 server addon code (`addons/hackpdm/`, `addons/hackpdm_test/`), Docker/Caddy/nginx deployment stacks, `deploy/publish_client_release.py`, `ci/Dockerfile`, and server addon tests were moved out of `wyrmpdm` into [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo). CI workflows ([odoo-integration.yml](../../.github/workflows/odoo-integration.yml), [windows-release.yml](../../.github/workflows/windows-release.yml), [rollout-update.yml](../../.github/workflows/rollout-update.yml)) check out `moonxbears/wyrmpdm-odoo` into the gitignored `deps/odoo/` directory on demand.
2. **Legacy & Test Harness Streamlining (`67e421d`):** Removed the in-process `SmokeTests` (`EnableSmokeTests`), the Python E2E harness (`tests/e2e/`), `LinkedClient` file-linking inside `HackPDM.Tests.csproj`, `SmoothScroll*`, `tools/WyrmpdmSync*`, and legacy `Odoo/` paths. Focused .NET regression coverage remains in [Src/HackPDM.Tests](../../Src/HackPDM.Tests) (`38` files: `HackPDM.Tests.csproj` + `37` `.cs` files).
3. **Architecture & UI Modernization (`6a20633` → `1395cf6` → `67e421d`):**
   - Core state-changing PDM workflows now run through unified `IOp<TReq, TPlan, TOutcome, TRes>` phase pipelines via [OpRunner.cs](../../Src/HackPDM.Core/Ops/OpRunner.cs) (`OpCheckout`, `OpCommit`, `OpCommitStaging`, `OpDelete`, `OpDownload`, `OpDownloadResume`), with `Query*` read-side services and explicit interfaces (`IPdmWorkflowService`, `IPdmOperationLock`, `IEntryFileService`, `IQuery*`).
   - Credential handling uses fail-closed OS keychains (`CrossPlatformCredentialManager`: Win32 Credential Manager, Linux `libsecret`, macOS `Security` keychain) with session-only in-memory degradation (`IsDegraded` / `DegradedWarning`), never writing credential files to disk.
   - Cross-platform SolidWorks CFBF/OLE metadata and reference parsing (`SwFileReader`, `SwStreamStore`, `SwReferenceResolver`) runs on all platforms with Windows COM `SWDocMgr` strictly runtime-guarded.
   - `222` Direct2D-safe file-type `.svg` icons, `10` `.svg` + `10` `.png` status icons, and `16` bundled `.ttf` fonts (`Inter`, `Barlow`, `OpenSans`, `IBMPlexSans`) are packaged cleanly via `GenerateAssetMap` in [HackPDM.csproj](../../Src/HackPDM/HackPDM.csproj).
4. **Active In-Flight Work (2026-12-15 Parity Edits):** A parallel engineering swarm (`75839bc2`) is actively resolving a `DefaultTableViewRowStyle` Accessibility crash on `net10.0-windows10.0.26100.0` and aligning WinUI 3 vs Uno Skia (`net10.0-desktop`) & desktop CI parity across `Src/HackPDM/`, `.gitattributes`, and `.github/workflows/desktop-release.yml` (detailed in Section 6).

---

## 2. Verified Current Architecture & Inventory

### 2.1 Toolchain & Solution Topology

| Artifact | Verified Configuration | Source |
|---|---|---|
| **Solution** | `HackPDM.sln` (`Debug`/`Release` × `Any CPU`, `x64`, `x86`, `ARM64`) | [HackPDM.sln](../../HackPDM.sln) |
| **SDKs** | `.NET SDK 10.0.103`, `Uno.Sdk 6.7.30` | [global.json](../../global.json) |
| **Language & Version** | `LangVersion=14`, `HackPdmVersion=1.1.0` (overridden by `v*` tags in CI) | [Directory.Build.props](../../Directory.Build.props) |
| **Target Frameworks** | `net10.0-windows10.0.26100.0` (primary Windows WinUI 3, `WindowsAppSDK 1.8.260529003`), `net10.0-desktop` (Uno Skia Desktop) | [HackPDM.csproj](../../Src/HackPDM/HackPDM.csproj) |
| **Core Engine** | `Src/HackPDM.Core/` (`94` files, pure `net10.0`; zero UI/Uno/WinUI/`CommunityToolkit.Mvvm` refs) | [HackPDM.Core.csproj](../../Src/HackPDM.Core/HackPDM.Core.csproj) |
| **Desktop Client** | `Src/HackPDM/` (`134` tracked non-asset files + `274` bundled `Assets/`; `CommunityToolkit.Mvvm 8.4.2`, `WinUI.TableView 1.5.1`) | [HackPDM.csproj](../../Src/HackPDM/HackPDM.csproj) |
| **Test Suite** | `Src/HackPDM.Tests/` (`38` files: `HackPDM.Tests.csproj` + `37` `.cs` files; xUnit `2.9.3`, `net10.0`, hand-rolled doubles only) | [HackPDM.Tests.csproj](../../Src/HackPDM.Tests/HackPDM.Tests.csproj) |

### 2.2 Layering & Decoupling Boundaries

1. **Layer 0 — External Odoo 16.0 Server (`moonxbears/wyrmpdm-odoo`):** 17 `hp.*` models, 3-tier RBAC (`group_pdm_viewer` → `group_pdm_user` → `group_pdm_admin`), `hp.domain.guard`, `ResUsersDomainGuard`, immutable `hp.version` fields, `hp.upload` chunked spooling, `hp.pdm.commit`, `hp.entry.dependency_graph`, and `deploy/publish_client_release.py`.
2. **Layer 1 — Pure `.NET 10` Core (`Src/HackPDM.Core/`):**
   - `Ops/` (`OpRunner`, `OpCheckout`, `OpCommit`, `OpCommitStaging`, `OpDelete`, `OpDownload`, `OpDownloadResume`)
   - `Queries/` (`QueryTree`, `QueryEntryList`, `QueryEntryDetails`, `QueryDependencies`, `QuerySearch`)
   - `Services/` (`PdmWorkflowService`, `PdmOperationLock`, `EntryFileService`, `FileManagerState`, `LocalFileWatcher`, `LoginSession`, `ProfileStore`, `OperationPauseController`, `RowModels`)
   - `Pdm/` (`PwaPaths`, `Checksums`, `ClientUpdate`, `ContentTransfer`, `DependencyScanner`, `DirectoryNode`, `EntryStatusResolver`, `HackFile`, `LocalFileWriter`, `TransferThrottle`, `VersionFileService`)
   - `Odoo/` (`OdooRpc`, `OdooTransport`, `OdooDomain`, `OdooEndpoint`, `OdooDefaults`, `OdooValues`, `Models/Hp*`)
   - `SolidWorks/` (`SwFileReader`, `SwReferenceResolver`, `SwContracts`, `SWDocMgr`, `Format/{ConfigHeaderReader,OlePropertySet,SwStreamStore}`)
   - `Credentials/` (`CrossPlatformCredentialManager`, `ICredentialStore`, `MacKeychainStore`, `SecretServiceStore`)
   - `Configuration/` (`AppSettings`, `AtomicFileStore`, `HackDefaults`, `HackLogger`, `UiSettings`, `ColorNames`)
   - `Graph/` & `Theming/` & `Automation/` (`AutomationBridgeServer`, `AutomationRegistry`, `CoreAutomationCommands*`, `PngEncoder`, `SchemaBuilder`)
3. **Layer 2 — Pure UI Rules (`22` `*Rules.cs` modules in `Src/HackPDM/`):** Stateless, WinUI-free decision and layout modules (`ActionRules`, `ColumnRules`, `DialogRules`, `EntryListRules`, `EntrySelectionRules`, `FolderBadgeRules`, `GraphViewRules`, `HackSettingsRules`, `LayoutRules`, `OdooFileTypeRules`, `OdooSettingsRules`, `PathCopyRules`, `ProfileStatusRules`, `SearchRules`, `SelectionRules`, `ThemeRules`, `TreeRules`, `UiLockRules`, `UpdateRules`, `ViewModelRules`, `WatcherRules`, `WindowPresetRules`) alongside pure UI state models (`AppSettingsBackend`, `TreeBranchGeometry`, `LogDrainBuffer`, `TransferProgressModel`).
4. **Layer 3 — Desktop UI (`Src/HackPDM/`):** Composition root in [AppComposition.cs](../../Src/HackPDM/AppComposition.cs), MVVM ViewModels, lazy/time-sliced XAML Views & Controls, `Windowing/`, `Themes/`, and UI Automation integration ([Src/HackPDM/Automation](../../Src/HackPDM/Automation)).

---

## 3. Reconciliation of Prior Audit Findings (M1–M5 & Post-Audit Commits)

Every subsystem audited in the 2026-12-01 baseline (`S1–S7` + `N-01..N-03`) has been resolved, superseded by architecture refactors, or transferred to the external Odoo repository:

| Prior Audit Track | Current Disposition (2026-12-15) | Authoritative Verification / Location |
|---|---|---|
| **Core PDM Workflows (`S1-03..S1-09`, `S6-01..S6-15`)** | **Resolved & Refactored.** State-changing flows migrated into `Ops/Op*.cs` + `OpRunner`; read-only files marked cleanly post-commit; `PlanCheckoutAsync` defaults `includeDependencies: false` with conflict checks; `PwaPaths.ResolveVaultPath` & `PwaPaths.IsInside` enforce segment-level symlink/junction containment and cross-platform casing; `DownloadOperations` replaced by `OpDownload` / `OpDownloadResume` with checksum verification and `ContentTransfer` streaming. | [Ops/](../../Src/HackPDM.Core/Ops), [PwaPaths.cs](../../Src/HackPDM.Core/Pdm/PwaPaths.cs), [PdmWorkflowService.cs](../../Src/HackPDM.Core/Services/PdmWorkflowService.cs) |
| **Credentials & Profile Security (`S6-16`, `S6-17`)** | **Resolved (Fail-Closed).** Removed plaintext/DPAPI file fallback; `CrossPlatformCredentialManager` uses OS keychains and fails closed to session-only memory (`IsDegraded` / `DegradedWarning`), migrating entries back if a keychain becomes available. | [CrossPlatformCredentialManager.cs](../../Src/HackPDM.Core/Credentials/CrossPlatformCredentialManager.cs), [CredentialStoreTests.cs](../../Src/HackPDM.Tests/Compatibility/CredentialStoreTests.cs) |
| **SolidWorks Parsing (`S6-18`)** | **Resolved Cross-Platform.** `SwFileReader`, `SwStreamStore`, `OlePropertySet`, and `SwReferenceResolver` parse CFBF streams in managed C# with bounded reads; Windows COM `SWDocMgr` remains runtime OS-guarded and optional. | [SwFileReader.cs](../../Src/HackPDM.Core/SolidWorks/SwFileReader.cs), [SwFileReaderTests.cs](../../Src/HackPDM.Tests/Core/SwFileReaderTests.cs) |
| **Search & Entry Queries (`S4-01..S4-05`, `S6-19..S6-22`)** | **Resolved.** `QuerySearch` returns explicit `Result<T>` failures, validates typed `number`/`yesno`/`date` property filters on `latest_version_id`, escapes `ilike` wildcards, filters `deleted=False` for active searches, and aligns `LocalOnly` / `DeletedRemotely` semantics. | [QuerySearch.cs](../../Src/HackPDM.Core/Queries/QuerySearch.cs), [EntrySearchDomainTests.cs](../../Src/HackPDM.Tests/Characterization/EntrySearchDomainTests.cs) |
| **UI Responsiveness, Shell, Graph & Settings (`S2-01..S2-15`, `S3-01..S3-21`, `S4-06..S4-08`, `S5-01..S5-17`, `N-01`)** | **Resolved & Streamlined.** God-classes decomposed into partials, `22` pure `*Rules.cs` modules, `Controls/`, and `Windowing/`; `OperationViewModel` + `UiLockCoordinator` + `UiLockRules` guard command errors and operation locking; `AppSettingsStore` + `AppSettingsBackend` provide async preload/debounced persistence; `NodeGraphView` + `GraphLayout` (`GraphLayerAssigner`, `GraphCrossingMinimizer`, `GraphCoordinateAssigner`, `GraphEdgeRouter`) + `LinkRaster` render dependency graphs off-thread. `SmoothScroll` / `SmoothScrollRules` were removed in `67e421d`. | [HackFileManagerViewModel.cs](../../Src/HackPDM/FileManager/HackFileManagerViewModel.cs), [AppSettingsBackend.cs](../../Src/HackPDM/Storage/AppSettingsBackend.cs), [NodeGraphView.cs](../../Src/HackPDM/Graph/NodeGraphView.cs) |
| **Automation Bridge (`docs/AUTOMATION.md`)** | **Hardened (`87` Commands).** `AutomationBridgeServer` uses `InFlightRequest` (`Lock _gate`), bounded `Channel<AutomationEvent>(2000)`, `CurrentUserOnly` pipes/UDS, `0600` `bridge-<pid>.json` discovery, `initialize` constant-time token check, `AutomationPolicy`, and end-to-end `CancellationToken` propagation (`4` built-ins + `51` Core + `32` UI). | [AutomationBridgeServer.cs](../../Src/HackPDM.Core/Automation/AutomationBridgeServer.cs), [docs/AUTOMATION.md](../AUTOMATION.md) |
| **Odoo 16.0 Server, RBAC & Deploy (`S7-01..S7-21`)** | **Resolved & Transferred.** All M1/M5 server security hardening (`hp.domain.guard`, `ResUsersDomainGuard`, `hp.version` immutability, `hp.upload` spool GC, deleted-ancestor checks, `post_init_hook` root directory, `noupdate="1"` settings, nginx/Compose fixes) lives in [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo). | [odoo-integration.yml](../../.github/workflows/odoo-integration.yml), [docs/ADMIN_RUNBOOK.md](../ADMIN_RUNBOOK.md) |
| **Removed Legacy Harnesses (`SmokeTests`, `tests/e2e`, `LinkedClient`, `WyrmpdmSync*`)** | **Retired (`67e421d`).** In-process `SmokeTestRunner` (`N-01..N-03`), Python E2E suite, `LinkedClient` compile links, and `tools/WyrmpdmSync*` were removed during client streamlining; regression coverage is consolidated in `Src/HackPDM.Tests/`. | [Src/HackPDM.Tests/](../../Src/HackPDM.Tests) |

---

## 4. Security Posture & Safety Contracts

| Security Control | Verified Implementation |
|---|---|
| **Credential Storage (Zero Disk Secrets)** | [CrossPlatformCredentialManager.cs](../../Src/HackPDM.Core/Credentials/CrossPlatformCredentialManager.cs) stores credentials exclusively in OS keychains (Win32 Credential Manager, `SecretServiceStore`, `MacKeychainStore`). When unavailable or `HACKPDM_CREDENTIAL_STORE=memory` is set, it fails closed to a session-only in-memory dictionary (`IsDegraded`, `DegradedWarning`). No plaintext or DPAPI fallback files are written to disk. |
| **Vault Containment & Atomic File I/O** | [PwaPaths.cs](../../Src/HackPDM.Core/Pdm/PwaPaths.cs) validates segment-level `ReparsePoint`/symlink containment below canonicalized vault roots (`IsInside`, `ResolveVaultPath`). Writes go through [AtomicFileStore.cs](../../Src/HackPDM.Core/Configuration/AtomicFileStore.cs) and [LocalFileWriter.cs](../../Src/HackPDM.Core/Pdm/LocalFileWriter.cs) using sibling temp files and atomic replacement. |
| **Automation Bridge Isolation** | Dormant unless `HACKPDM_AUTOMATION=1` or `AutomationBridgeEnabled` is set. Binds `PipeOptions.CurrentUserOnly` Named Pipe / Unix Domain Socket, writes `0600` `bridge-<pid>.json` discovery metadata, authenticates `initialize` with `CryptographicOperations.FixedTimeEquals`, and enforces `AutomationPolicy` (`ReadOnly`, `AllowDestructive`, `Denied`). |
| **Client Update Integrity** | [ClientUpdate.cs](../../Src/HackPDM.Core/Pdm/ClientUpdate.cs) and [HackUpdater.cs](../../Src/HackPDM/Login/HackUpdater.cs) parse Schema-1 `hp.settings.client_releases_json` (`DefaultEdition = "lite"`, per-RID manifest) with legacy scalar fallbacks, and enforce streaming SHA-256 verification before launching an installer. |
| **Diagnostics Redaction** | [HackLogger.cs](../../Src/HackPDM.Core/Configuration/HackLogger.cs) writes rolling logs with secret redaction defense-in-depth and async flush support. |

---

## 5. Test Suite, CI/CD & Packaging Inventory

### 5.1 `.NET` Test Inventory ([Src/HackPDM.Tests/](../../Src/HackPDM.Tests))

`Src/HackPDM.Tests/` contains **`38` files** (`HackPDM.Tests.csproj` + `37` `.cs` files) totaling **`345` test methods** (`289` `[Fact]`, `31` `[Theory]`, `23` `[OdooFact]`, `1` `[SecretServiceFact]`, `1` `[BigFileFact]`):

- **Characterization (`7`):** `CommitDirectorySegmentsTests`, `EntrySearchDomainTests`, `HackFileConstructionTests`, `OdooDomainTests`, `OdooRowParsingTests`, `PathConversionTests`, `SharedStateCollection`
- **Compatibility (`1`):** `CredentialStoreTests` (includes `[SecretServiceFact]`)
- **Core (`10`):** `EntryStatusAndTreeTests`, `GraphFilterTests`, `GraphLayoutTests`, `HackLoggerTests`, `JsonFileSettingsProviderTests`, `PathAndTreeCaseTests`, `PreviewImageValidatorTests`, `SwFileReaderTests`, `SwReferenceResolverTests`, `WorkingFolderTests`
- **Operations (`9`):** `ClientUpdateTests`, `DependencyGraphLoaderTests`, `MockOdooServer`, `OdooEndpointTests`, `PauseAndDownloadResumeTests`, `PdmDeleteOperationsValidationTests`, `PdmOperationLockTests`, `RpcAndWorkflowProductionTests`, `RpcConnectionReuseTests`
- **Integration (`6`, opt-in `[OdooFact]`/`[BigFileFact]`):** `FolderActionsTests`, `LiveVaultTests`, `OdooIntegrationTests`, `PdmWorkflowTests`, `SolidWorksLifecycleTests`, `VersionPreviewTests`
- **Test Infrastructure (`4`):** `Mocks/TestMocks.cs`, `TestHelpers/{AutomationPipeClient.cs,GlobalUsings.cs,TestFs.cs}`

> [!NOTE]
> `[OdooFact]`, `[SecretServiceFact]`, and `[BigFileFact]` auto-skip unless `ODOO_URL`, `HACKPDM_TEST_KEYRING=1`, or `HACKPDM_BIG_FILE_MB` are configured. Historically, the pre-split M5 Phase 2 verification gate recorded `753/755` passing tests in `HackPDM.Tests` (against ephemeral Odoo), `135/135` Odoo addon tests, and `151/151` E2E tests; post-`67e421d`, unit/operations and live integration suites are exercised by CI workflows below and by the active Windows parity swarm.

### 5.2 CI/CD & Release Packaging

| Workflow / Artifact | Purpose |
|---|---|
| [windows-release.yml](../../.github/workflows/windows-release.yml) | Primary Windows CI: runs `HackPDM.Tests` on `windows-latest`, publishes self-contained `net10.0-windows10.0.26100.0` (`win-x64`), builds Inno Setup installer (`HackPDM-<ver>-win-x64-setup.exe` via [HackPDM.iss](../../installer/HackPDM.iss)) + zip + `.sha256`, optionally signs with Authenticode, publishes GitHub Releases on `v*` tags, and triggers Odoo `hp.settings` rollout via `deps/odoo/deploy/publish_client_release.py`. |
| [desktop-release.yml](../../.github/workflows/desktop-release.yml) | Cross-platform Skia CI: runs `desktop-ci` (`net10.0-desktop` build + unit tests on `ubuntu-latest`) on `push`/`pull_request`, and on `v*` tags / `workflow_dispatch` tests and publishes `net10.0-desktop` (`linux-x64`, `osx-arm64` with `Platform=ARM64`, `osx-x64` on `macos-15-intel`) tarballs + `.sha256`, bundling [hackpdm.desktop](../../packaging/linux/hackpdm.desktop) and [install-desktop-entry.sh](../../packaging/linux/install-desktop-entry.sh) on Linux. |
| [odoo-integration.yml](../../.github/workflows/odoo-integration.yml) | Clones `moonxbears/wyrmpdm-odoo` into `deps/odoo`, builds `deps/odoo/ci/Dockerfile`, boots PostgreSQL 15 + Odoo 16.0 (`hackpdm`), seeds `/opt/hackpdm/seed_smoke_data.py`, and runs `HackPDM.Tests` end-to-end. |
| [rollout-update.yml](../../.github/workflows/rollout-update.yml) | Manual `workflow_dispatch` rollout/rollback updating `hp.settings` (`--edition lite --rid win-x64 --update-legacy-scalars`). |

---

## 6. Active In-Flight Work & Remaining Known Gaps

### 6.1 Active In-Flight Work (`2026-12-15` Parallel Swarm `75839bc2`)

Active uncommitted edits across `Src/HackPDM/`, `.gitattributes`, and `.github/workflows/desktop-release.yml` address **`DefaultTableViewRowStyle` Accessibility crashes on `net10.0-windows10.0.26100.0`** and **Windows WinUI 3 vs Uno Skia (`net10.0-desktop`) & desktop CI parity**, establishing `net10.0-windows10.0.26100.0` as the primary Windows dev/test/shipping target while keeping `net10.0-desktop` working cleanly:

- **Safe XBF Resource Mutation:** [UiHelpers.cs](../../Src/HackPDM/Infrastructure/UiHelpers.cs) adds `ThemeResources.Set(...)` (removing existing keys before re-assignment to prevent WinUI 3 `E_FAIL` on XBF-compiled dictionaries), adopted by [ThemeService.cs](../../Src/HackPDM/Themes/ThemeService.cs), [AccessibilityService.cs](../../Src/HackPDM/Infrastructure/AccessibilityService.cs), and [EntryDetailTabs.cs](../../Src/HackPDM/Controls/EntryDetailTabs.cs).
- **Startup & Control Template Parity:** [App.xaml](../../Src/HackPDM/App.xaml) and [App.xaml.cs](../../Src/HackPDM/App.xaml.cs) defer runtime theme/accessibility dictionary mutations cleanly past constructor initialization; [HackControls.xaml](../../Src/HackPDM/Styles/HackControls.xaml) aligns `HackOutlinedComboBoxStyle` and `HackNavRailItemStyle` template/VisualStateManager ordering; [Converters.cs](../../Src/HackPDM/Infrastructure/Converters.cs) adds `StatusBrushes.DefaultTextBrush()` fallback.
- **WinUI 3 Tree, Packaging & CI Parity:** [FolderTreeView.xaml.cs](../../Src/HackPDM/Controls/FolderTreeView.xaml.cs) / [FolderTreeView.xaml](../../Src/HackPDM/Controls/FolderTreeView.xaml) / [TreeData.cs](../../Src/HackPDM/Controls/TreeData.cs) bind `FolderTree.ItemsSource` to `_treeItems` (`IsContentMode` parity) and sync `HasUnrealizedChildren`; `EntryTableView` retains `LeanTableViewRowStyle` behind `#if !WINDOWS` so Windows uses `DefaultTableViewRowStyle`; [HackPDM.csproj](../../Src/HackPDM/HackPDM.csproj) defaults `WindowsPackageType=None` on Windows, sets `UnoDisableVSWarnWindowsIsFirst=true`, conditional `Platform` (`x64` default), and `<DefaultLanguage>en-US</DefaultLanguage>`; [.gitattributes](../../.gitattributes) enforces `*.sh text eol=lf`, `*.desktop text eol=lf`, and `*.dll binary`; and [desktop-release.yml](../../.github/workflows/desktop-release.yml) adds `desktop-ci` on `push`/`pull_request` and updates `osx-x64` to `macos-15-intel`.

### 6.2 Remaining Product & Scope Gaps (Non-Blocking)

1. **Release Management Client UI:** Server models `hp.release` and `hp.release.review` exist in `moonxbears/wyrmpdm-odoo`, but the desktop client and `CoreAutomationCommands*` do not yet expose release submission/review UI or commands.
2. **Read-Only File Type Manager View:** [OdooFileTypeManagerView.xaml](../../Src/HackPDM/Settings/OdooFileTypeManagerView.xaml) intentionally displays server `hp.type` and `hp.entry.name.filter` rules read-only; editing remains in Odoo's web UI (`group_pdm_admin`).
3. **`OdooEntryColors` UI Editor:** `AppUiConfig.EColors` / `OdooEntryColors` in [UiSettings.cs](../../Src/HackPDM.Core/Configuration/UiSettings.cs) has no in-app editor ([ThemeEditorView.xaml](../../Src/HackPDM/Themes/ThemeEditorView.xaml) edits Material `ThemeSettings` roles only).
4. **Live Windows Verification Pending Parity Completion:** Verification of the `net10.0-windows10.0.26100.0` `DefaultTableViewRowStyle` Accessibility fix and Windows build/test pass is actively executing under the parallel engineering swarm.
