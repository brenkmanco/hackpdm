# HackPDM Architecture

## 1. Repository & Layer Map

```
wyrmpdm/
├── Src/
│   ├── HackPDM.Core/         # Pure .NET 10 domain, Odoo JSON-RPC, PDM workflows, SolidWorks & Graph algorithms
│   ├── HackPDM/              # Uno Platform / WinUI 3 cross-platform desktop UI (MVVM + SRP controllers + UI policies)
│   ├── HackPDM.SmokeTests/   # Compiled into HackPDM when -p:EnableSmokeTests=true (in-process smoke harness)
│   └── HackPDM.Tests/        # xUnit tests (Core, Graph, Automation, + LinkedClient\ pure-C# UI policies)
├── Odoo/addons/hackpdm/      # Odoo 16.0.1.2.0 server addon (models, ACLs, record rules, cron)
├── tools/WyrmpdmSync.Tests/  # Sync tooling unit tests
└── tests/e2e/                # Python E2E / client automation / Odoo integration test suite
```

### Dependency Direction
1. **`HackPDM.Core`** has **zero** UI dependencies (`Microsoft.UI.Xaml`, Uno, or `CommunityToolkit.Mvvm`). All RPC calls, file hashing, local file watching, PDM state transitions, SolidWorks compound-file parsing, and layered graph layout run headlessly and are tested directly in `HackPDM.Tests`.
2. **`HackPDM`** references `HackPDM.Core` and wires concrete implementations in `AppComposition`. Each feature area separates:
   - **Pure-C# Policy/Logic (`*Policy.cs`, `*Logic.cs`, `*Model.cs`, `LogDrainBuffer.cs`, `DirectoryTreePlan.cs`)** — pure BCL + `HackPDM.Core` with zero UI types, linked directly into `HackPDM.Tests` via `LinkedClient\` `<Compile Include>` links so UI state machines and business rules are verified without launching WinUI.
   - **MVVM ViewModels (`*ViewModel.cs`)** — `ObservableObject` state, `[RelayCommand]` entry points, and cancellation management via `CtsHelper`.
   - **UI Controllers & Views (`*Controller.cs`, `*Manager.cs`, `*Overlay.cs`, `*.xaml.cs`)** — WinUI visual tree, splitter/drag handling, dispatcher-sliced materialization, and modal dialogs.

---

## 2. Feature & SRP Breakdown

### File Manager (`Src/HackPDM/FileManager/`)
`HackFileManagerView` and `HackFileManagerViewModel` coordinate focused modules:
- **Pure `LinkedClient` Policies**:
  - `DirectoryTreePlan` — builds immutable `DirectoryTreePlanNode` snapshots (paths, origins, sibling flags, `AncestorContinuations`) off the UI thread under `_treeLock`.
  - `WatcherBatchPolicy` — merges `FileSystemWatcher` bursts, classifies local folder/file changes under `_treeLock`, and indexes entry names with `PwaPaths.PathComparer`.
  - `EntryListPresentationLogic` — sorts rows, partitions `LocalPending`/`RemotePending`/`Modified`, formats status counters, and reconciles selection across reloads.
  - `FileManagerActionPolicy` — prompt construction (`CheckoutPlan`, delete confirmation), completion notices, post-delete local-file checks, and command enablement predicates.
  - `WorkspaceLayoutPolicy`, `EntryColumnLayoutPolicy`, `SelectionRangePlanner`, `FolderBadgePolicy`.
- **WinUI / MVVM Coordinators**:
  - `WorkspaceLayoutManager` (splitter dragging, pane dock zones, debounced layout persistence), `EntryListColumnManager` (column setup & deferred flyout items), `GroupedEntryListController` (collapsible groups & guarded batch selection), `DirectoryTreeViewController` (time-sliced tree population & filtering), `FolderChangeBadgeOverlay` (coalesced badge bursts), `FileWatcherCoordinator` (batched watcher drain), `EntryDetailTabController` (history/parents/children/properties tabs & CSV export), `EntryPreviewController` + `PreviewPipController` (image loading + floating PiP), and `FileManagerPdmCommandHandler` (dependency prompts, serialized PDM workflows, and directory/selection actions).

### Status & Operation Reporting (`Src/HackPDM/Status/`)
- `LogDrainBuffer` (`LinkedClient`) — sequence-ordered dual queue (priority vs. transient) that coalesces bursty `StatusMessage.PROCESSING` updates within `ObservableRingBuffer`'s incremental batch threshold (`<= 10`) to prevent UI list resets.
- `TransferProgressModel` (`LinkedClient`) — thread-safe progress, EMA ETA, Mbps transfer rate, `long` operation token isolation (rejecting stale progress updates), per-operation outcome/warning/error isolation, and outer-scope multi-phase auto-close gating (`BeginOuterScope` / `EndOuterScope`).
- `StatusWindowReporter` — implements `IOperationReporter`, creates `OperationScope`s for multi-phase PDM commands, and deduplicates final completion/cancel dialogs.
- `StatusDialogViewModel`, `StatusDialogView`, and `StatusHoverPopupController`.

### Search, Common Controls & Other Views
- `Src/HackPDM/Search/`: `SearchQueryLogic` (`LinkedClient`) handles typed filter validation (`number`, `yesno`, `date`) and query/status formatting; `SearchOdooViewModel` uses `IEntrySearchService.SearchWithStatusAsync` (`Result<T>`); `SearchOdooView` supports dock/detach reparenting without cancelling active searches or clearing selection on `Unloaded`.
- `Src/HackPDM/Common/`: `TreeBranchGuides` + `TreeBranchGeometry` (`LinkedClient`), `EntryTableView` + `EntrySelectionLogic` (`LinkedClient`), `TreeData` (recursive path-cache invalidation + `DirectoryTreeBuilder.BuildSlicedAsync`), `PreviewImageLoader`, `UiDispatcher`, `DialogService`, `WindowPresetService`.
- `Src/HackPDM/Graph/`, `Settings/`, `Login/`, `Themes/`, `Shell/`: follow the same MVVM + pure-logic split (`GraphViewLogic`, `HackSettingsLogic`, `OdooSettingsLogic`, `OdooFileTypeLogic`, `ProfileStatusLogic`, `UpdatePolicyLogic`, `ThemeLogic`).

---

## 3. Core Flows

1. **Startup & Login**: `App.xaml.cs` bootstraps `AppComposition`, restores settings/presets, optional `AutomationBridgeServer` + `SmokeTestRunner` (when built with `-p:EnableSmokeTests=true`), and opens `HomeView` / `ProfileManagerView`.
2. **Commit**: `FileManagerPdmCommandHandler` collects modified/local files -> `PdmWorkflowService.CommitAsync` scans SolidWorks references via `ISwDocumentReader` (`SwFileReader` / `SWDocMgr`), stages an Odoo `hp.pdm.commit`, uploads missing attachments & metadata, finalizes versions, and marks `FileManagerState` stale.
3. **Check Out / Get Latest / Un-Check Out**: `FileManagerPdmCommandHandler` calls `PlanCheckoutAsync(..., includeDependencies: true)` to detect referenced dependencies and modified local edits before prompting, then runs `CheckoutAsync` / `CheckoutLatestAsync` / `UnCheckoutAsync` / `GetLatestAsync` serialized through a single active operation gate with `StatusWindowReporter.BeginTrackingScope` -> `StatusDialogViewModel.BeginOuterScope`.
4. **Search & Graph Navigation**: `SearchOdooViewModel` / `DependencyGraphViewModel` call `FileManagerState.RequestLocate(...)` to highlight and scroll to the target folder/file in `HackFileManagerView`, or set `PendingGraphRoots` to open selected entries in `DependencyGraphView`.

---

## 4. Threading, Performance & UI-Dispatcher Rules

- **No blocking I/O or tree traversal on the UI thread**: directory scans, `DirectoryNode` mutations (under `_treeLock`), `DirectoryTreePlan` builds, watcher classification, and `LocalFileWatcher.Watch` run on background threads via `Task.Run`.
- **Time-sliced UI work (`<= 8ms` frame budget)**: `DirectoryTreeBuilder.BuildSlicedAsync`, `TreeBranchGuides` bulk redraws, `EntryTableView` coalesced cell repair queue, and `HackFileManagerViewModel.LoadEntriesAsync` incremental slices yield cleanly between small batches so user input and `Normal`-priority UI probes stay responsive.
- **Dispatcher abstraction**: ViewModels marshal to the UI via `UiDispatcher.RunOrPost` / `Post`, which resolves to `InlineUiDispatcher` inside headless tests.
- **Debounced settings persistence**: Layout, splitter, column, and File Manager toggle writes coalesce through trailing timers (`~300ms`, flushed on deactivate/dispose) instead of writing JSON synchronously during drag or toggle gestures.

---

## 5. Known Platform & UI Constraints

- `GroupedEntryListController` uses `ListViewBase.SelectRange(ItemIndexRange)` only under `#if WINDOWS` (`Items` batch fallback on Uno Desktop/Skia where `SelectRange` is unimplemented).
- `SWDocMgr` (SolidWorks Document Manager COM) is Windows-only; Linux/macOS and headless runs rely on `SwFileReader` (`HackPDM.Core.SolidWorks`).
- `HackPDM` UI targets `net10.0-desktop` (Uno Skia Desktop); Windows-specific WinUI behaviors (such as `X11WindowInterop` vs native Win32 window state) are isolated behind platform checks.

---

## 6. UI Automation & Testing

- **Automation Bridge**: `AutomationBridgeServer` (`HackPDM.Core.Automation`) + `UiAutomationCommands*.cs` + `ViewModelAutomation.cs` expose inspectable element trees, view/navigation commands, and File Manager / Status controls for automated E2E verification (`tests/e2e/`).
- **Smoke Harness**: Building with `-p:EnableSmokeTests=true` compiles `Src/HackPDM.SmokeTests/SmokeTestRunner.cs` to exercise end-to-end client workflows without external test drivers.
- **Pure-C# Client Tests**: New UI state/policy logic must remain pure BCL + `HackPDM.Core`, link cleanly via `<Compile Include="..\HackPDM\..." Link="LinkedClient\..." />` in `Src/HackPDM.Tests/HackPDM.Tests.csproj`, and avoid Uno/WinUI or `CommunityToolkit.Mvvm` dependencies.
