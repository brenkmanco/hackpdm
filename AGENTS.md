# AGENTS.md — WyrmPDM (HackPDM) Engineering Contract

Mandatory operating rules for AI coding agents working in `wyrmpdm`. Follow every rule literally; never bypass architecture, concurrency, security, formatting, or test standards.

---

## 1. Repository Topology & Active Architecture

Desktop client & `.NET 10` Core repository (`moonxbears/wyrmpdm`), paired with the external Odoo 16.0 server repository [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo):

| Location | Role | Key Contents & Boundary |
|---|---|---|
| `Src/HackPDM.Core/` | Pure `.NET 10` (C# 14) Core engine (`104` `.cs` files) | Odoo JSON-RPC & typed models, PDM primitives, `Ops` (`OpRunner`/`IOp`), read-side `Queries`, `Services`, `SolidWorks` parsers, Sugiyama `Graph` engine, `Credentials`, `Configuration` (`HackLogger`, `AtomicFileStore`, `UiSettings`, `DiagnosticsBundleExporter`, `SingleInstanceGuard`), `Theming` models, headless `Automation`. **Zero UI/Uno/WinUI/`CommunityToolkit.Mvvm` dependencies.** |
| `Src/HackPDM/` | Desktop client (`Uno.Sdk 6.7.30`, `104` `.cs`, `24` `.xaml`, `22` `*Rules.cs`) | `net10.0-windows10.0.26100.0` (WinUI 3, primary Windows dev/test/shipping target) & `net10.0-desktop` (Uno Skia Desktop). Composed via `AppComposition`; holds Views, Controls, Windowing, ViewModels, UI Automation commands, and pure-C# `*Rules.cs` / pure UI state models. |
| `Src/HackPDM.Tests/` | xUnit v2 (`2.9.3`, `net10.0`, `74` `.cs` files + `17` linked client files) | `Characterization` (`7`), `Compatibility` (`1`: `CredentialStoreTests`), `Core` (`41`), `Integration` (`6`), `Mocks` (`1`: `TestMocks`), `Operations` (`15`), `TestHelpers` (`3`: `AutomationPipeClient`, `GlobalUsings`, `TestFs`), plus `HackPDM.Tests.csproj` (which links `16` `*Rules.cs` + `CollectionBatchCoordinator.cs` from `Src/HackPDM/`). Hand-rolled test doubles only. |
| `deps/odoo/` *(gitignored, optional)* | Companion Odoo 16.0 server repo (`moonxbears/wyrmpdm-odoo`) | **Not a git submodule** and **not checked into `wyrmpdm`** (`/deps/odoo/` is in `.gitignore`). Holds `addons/hackpdm/` (v`16.0.1.2.0`), test-only `addons/hackpdm_test/`, Docker/Caddy/nginx deploy stack, `deploy/publish_client_release.py`, `ci/Dockerfile`, and server addon tests. Checked out automatically in CI workflows (`odoo-integration.yml`, `release.yml`, `rollout-update.yml`). |
| `installer/`, `packaging/linux/` | Release packaging | Windows Inno Setup 6.3+ (`installer/HackPDM.iss`), Linux `.desktop` entry and installer script (`packaging/linux/`). |

### Solution, Toolchain & Naming

- **Single solution:** `HackPDM.sln` (`Debug`/`Release` × `Any CPU`, `x64`, `x86`, `ARM64`) builds `HackPDM`, `HackPDM.Core`, and `HackPDM.Tests`.
- **Pinned toolchain:** `global.json` pins `.NET SDK 10.0.103` and `Uno.Sdk 6.7.30`; `Directory.Build.props` sets `LangVersion=14` and single version source `HackPdmVersion` (overridden by `vX.Y.Z` tags in CI).
- **Server boundary:** Never assume an in-repo `Odoo/` directory exists. Server-side addon code, migrations, deploy configs, and `publish_client_release.py` belong in `moonxbears/wyrmpdm-odoo` and must be committed/pushed in that repository separately.
- **Reference docs:** Consult [README.md](README.md), [ARCHITECTURE.md](ARCHITECTURE.md), [API.md](API.md), [CODEBASE_MAP.md](CODEBASE_MAP.md), and [docs/AUTOMATION.md](docs/AUTOMATION.md) before modifying unfamiliar subsystems. Treat source code, `.csproj` files, and `.github/workflows/` as authoritative, and update affected docs when changing public contracts or layouts.

| Naming Surface | Prefix / Namespace | Examples |
|---|---|---|
| Assemblies, solution, namespaces, UI, release assets, env vars | `HackPDM*` / `HACKPDM_*` | `HackPDM.sln`, `HackPDM.Core`, `HackPDM.exe`, `HackPDM-<ver>-*`, `HACKPDM_ALLOW_MULTI_INSTANCE`, `HACKPDM_AUTOMATION*`, `HACKPDM_CREDENTIAL_STORE`, `HACKPDM_X11_RENDERER`, `HACKPDM_LOG_LEVEL`, `HACKPDM_CONFIG_DIR`, `HACKPDM_DATA_DIR`, `HACKPDM_TEST_KEYRING`, `HACKPDM_BIG_FILE_MB` |
| Repositories & product banner | `WyrmPDM` / `wyrmpdm` | `moonxbears/wyrmpdm` (client), `moonxbears/wyrmpdm-odoo` (server) |

---

## 2. Scalability, Decoupling & Module Boundaries

### Scalability, Decoupling & Uniform Execution Contracts

- **Build for scalability & decoupling (HIGH IMPORTANCE):** Decoupled, extensible architecture is a core design mandate. Program against narrow interfaces (`IPdmWorkflowService`, `IPdmOperationLock`, `IEntryFileService`, `ILocalFileWatcher`, `IOperationReporter`, `IQueryTree`, `IQueryEntryList`, `IQueryEntryDetails`, `IQuerySearch`, `ISettingsProvider`, `ICredentialStore`, `ISwDocumentReader`, `IDialogService`, `IFilePickerService`, `IAutomationPlugin`), favor composition and explicit constructor injection wired in `AppComposition`, and isolate pure stateless rules (`*Rules.cs`) and immutable snapshot DTOs. Adding a new PDM operation, query, UI feature, or automation command MUST add a self-contained unit rather than expanding monolithic switch statements or central god-classes.
- **Uniform phase-execution interfaces for peer processes:** All state-changing PDM operations (`OpCheckout`, `OpCommit`, `OpDownload`, `OpDelete`, etc.) MUST implement `IOp<TReq, TPlan, TOutcome, TRes>` (`PrepAsync -> ExecuteAsync -> FinishAsync / RollbackAsync`) and run through `OpRunner.RunAsync` (`Src/HackPDM.Core/Ops/OpRunner.cs`) so operation locking, pause/resume, cancellation linking, `LocalFileWatcher` suspension, and rollback are enforced uniformly rather than through bespoke one-off pipelines.

### Layer & Ownership Matrix

| Layer | Location | Owns | Allowed Direct Dependencies |
|---|---|---|---|
| **0: External Odoo Server** | `moonxbears/wyrmpdm-odoo` (`addons/hackpdm/`, optional gitignored `deps/odoo/`) | 17 concrete `hp.*` models, 3-tier RBAC (`group_pdm_viewer` -> `group_pdm_user` -> `group_pdm_admin`), `hp.domain.guard`, `hp.admin.only`, `ResUsersDomainGuard`, `hp.upload`, `hp.pdm.commit`, `hp.entry.dependency_graph`, `deploy/publish_client_release.py` | Separate repository (Odoo 16.0 `base` + PostgreSQL 15). Never import or deploy `hackpdm_test`. |
| **1: Core Engine** | `Src/HackPDM.Core/` (`net10.0`) | `Configuration`, `Credentials`, `SolidWorks`, `Odoo` (`OdooRpc`, `OdooTransport`, `Models/`), `Pdm`, `Ops`, `Queries`, `Services`, `Graph`, `Theming`, headless `Automation` | Pure `net10.0` only. **Zero** `Microsoft.UI.*`, `Uno.*`, or `CommunityToolkit.Mvvm` dependencies. |
| **2: Pure UI Rules** | `22` `Src/HackPDM/**/*Rules.cs` modules + pure UI state models (`AppSettingsBackend`, `TreeBranchGeometry`, `LogDrainBuffer`, `TransferProgressModel`, `UiLockRules`, `PathCopyRules`, etc.) | Pure, stateless UI decision logic, layout math, selection/filter rules, validation, and state models | `HackPDM.Core` and BCL only. **Zero** WinUI/Uno types, **zero** disk I/O, **zero** ambient static reads. |
| **3: Desktop UI** | `Src/HackPDM/` (`AppComposition`, ViewModels, Views, Controls, Windowing, `Automation/`) | `AppComposition` wiring, MVVM ViewModels (`ObservableObject` / `OperationLockedViewModelBase`, `[RelayCommand]`), XAML Views/Controls (`x:Load` lazy regions, time-sliced rendering), UI Automation commands | `HackPDM.Core` + Uno/WinUI 3 + `CommunityToolkit.Mvvm` + `WinUI.TableView`. |

### Leakage Closures & SRP Rules

- **Pure `*Rules` & testable logic:** Zero `Microsoft.UI.Xaml.*`/`Uno.*` types, zero filesystem I/O (`System.IO.File`/`Directory`), and zero ambient static reads (`OdooDefaults.Instance`, `HackDefaults.Instance`, `AppSettingsStore.FilePath`) inside any `*Rules` class or pure UI state model. Pass all snapshots and dependencies explicitly. `HackPDM.Tests.csproj` references `HackPDM.Core` directly and links `17` pure-C# client files (`16` `*Rules.cs` + `CollectionBatchCoordinator.cs`); place reusable domain or cross-layer rules inside `HackPDM.Core` rather than duplicating logic across layers.
- **Contain composition in `AppComposition`; inject collaborators:** Wire concrete services and ViewModel factories in `AppComposition.cs` rather than calling `AppComposition.*` as an ambient service locator from inside ViewModels, domain services, or reusable controls. Program against Core interfaces and avoid introducing new mutable global static singletons (existing singletons such as `OdooDefaults.Instance`, `HackDefaults.Instance`, and `PdmConstants.TemporaryPath` are initialized in `AppComposition.InitializeDefaults()` — do not scatter new static state or mutate them casually).
- **No WinUI types in Core or ViewModels:** Keep `Microsoft.UI.Xaml.*`, `Uno.*`, and brush/control types (e.g., `SolidColorBrush`) inside Views, Controls, `Themes/`, and converters — never inside `HackPDM.Core`, `*Rules`, or ViewModels.
- **Forbid god-objects:** Never expand monolithic Views, ViewModels, or orchestrators. Split distinct responsibilities (command dispatch, projection/filtering, layout/rendering, transport framing, persistence) into focused single-responsibility types or cohesive partials (following `HackFileManagerView` / `HackFileManagerViewModel`).

### Active Product & Shipping Invariants

- **Cross-platform CAD parsing:** Default SolidWorks parsing MUST work cross-platform via managed pure-C# OLE/CFBF stream readers (`SwFileReader` / `ISwDocumentReader` in `Src/HackPDM.Core/SolidWorks/`). Optional Windows COM `SwDocMgr` (`Src/HackPDM.Core/SolidWorks/SWDocMgr.cs`, `#if HAS_SWDOCMGR`) is disabled by default (`EnableSwDocMgr=false`) with `SolidWorks.Interop.swdocumentmgr.dll` stripped from the repository; explicit opt-in requires a user-supplied DLL at `Src/HackPDM.Core/lib/SolidWorks.Interop.swdocumentmgr.dll` and `-p:EnableSwDocMgr=true`. It MUST remain runtime OS-guarded (`OperatingSystem.IsWindows()`) and optional so Linux, macOS, and non-SolidWorks Windows environments never break.
- **Fail-closed OS keychains:** Store credentials exclusively in OS keychains via `CrossPlatformCredentialManager` (Win32 Credential Manager, macOS `Security` Keychain, Linux `libsecret` Secret Service). When no OS keychain is available or `HACKPDM_CREDENTIAL_STORE=memory` is set, fail closed to the session-only in-memory store (`IsDegraded` / `DegradedWarning`), migrating entries back to the keychain if it becomes available. **Never write credential files to disk or persist plaintext secrets.**
- **PDM & Odoo contract safety semantics:**
  - Enforce `user + node` checkout ownership; protect `LocalModified` files from overwrite unless explicitly confirmed; serialize mutations via `IPdmOperationLock` / `OpRunner`; enforce segment-level symlink/`ReparsePoint` vault containment via `PwaPaths.IsInside` / `ResolveVaultPath`.
  - Keep client RPC and server-setting contracts compatible with `moonxbears/wyrmpdm-odoo` (`hp.*` models, `protocol_version`, `enforce_sandbox_isolation` / `HackResult.SandboxedDependency`, `client_releases_json`, RBAC, immutable `hp.version` fields, and `hp.upload` chunked spooling).
- **Opt-in Automation Bridge safety:** The built-in bridge (`Src/HackPDM.Core/Automation/` + `Src/HackPDM/Automation/`, `87` commands: `4` built-ins + `51` Core + `32` UI) MUST remain dormant unless explicitly enabled (`HACKPDM_AUTOMATION=1` or `AutomationBridgeEnabled`), bind a `CurrentUserOnly` Named Pipe / Unix Domain Socket with `0600` discovery metadata, require `initialize` token authentication, and enforce `AutomationPolicy` (`ReadOnly`, `AllowDestructive`, `Denied`) uniformly across all commands.
- **Direct2D-safe SVGs & bundled assets** (packaged via `GenerateAssetMap` in `Src/HackPDM/HackPDM.csproj`):

| Asset Set | Location | Current Inventory | Constraints |
|---|---|---|---|
| Root Assets | `Src/HackPDM/Assets/` | `8` files | `hackpdm-icon.ico`, `loading.gif`, `SplashScreen.scale-200.png`, `Square150x150Logo.scale-200.png`, `Square44x44Logo.scale-200.png`, `Square44x44Logo.targetsize-24_altform-unplated.png`, `StoreLogo.png`, `Wide310x150Logo.scale-200.png` |
| Bundled Fonts | `Src/HackPDM/Assets/Fonts/` | `16` `.ttf` + `4` `.ttf.manifest` | Bundled with desktop client (`Inter`, `Barlow`, `OpenSans`, `IBMPlexSans` via `AccessibilityService`) |
| File-Type Icons | `Src/HackPDM/Assets/Icons/` | `222` `.svg` | `viewBox="0 0 24 24"`, Direct2D-safe: forbid `transform-box`, `bx:`, `<image`, `<filter`, `<text` |
| Status Icons | `Src/HackPDM/Assets/StatusIcons/` | `10` `.svg` + `10` `.png` (`cm, co, ds, dt, ft, if, lm, lo, nv, ro`) | SVGs use `viewBox="0 0 16 16"`, Direct2D-safe + forbid `fill-opacity`; no `*_640.png`, `ExtensionIcons/`, or `FolderIcons/` |

- **Release & packaging contracts:**
  - Preserve `HackPdmVersion` in `Directory.Build.props`, `installer/HackPDM.iss` (`AppId={{A996291B-F998-4B0D-BF43-24A28399F485}}`, `PrivilegesRequired=lowest`, `OutputBaseFilename=HackPDM-{#AppVersion}-win-x64-setup`, `HackPDM.exe`), `packaging/linux/hackpdm.desktop` (`Exec=HackPDM`), and `packaging/linux/install-desktop-entry.sh`.
  - Preserve `ClientUpdate` / `HackUpdater` compatibility with Schema-1 `hp.settings.client_releases_json` (`DefaultEdition = "lite"`, per-RID manifest) and legacy scalar `hp.settings` fallbacks (`client_version`, `client_latest_version`, `client_download_url`, `client_download_sha256`), with streaming SHA-256 verification before launching any installer. CI rollouts (`release.yml`, `rollout-update.yml`) sparse-checkout `deploy/publish_client_release.py` from `moonxbears/wyrmpdm-odoo` into `deps/odoo/` (`--edition lite --rid win-x64 --update-legacy-scalars`, plus `linux-x64`, `osx-arm64`, and `osx-x64` without `--update-legacy-scalars`).

---

## 3. Code Structure, Typing, Naming, SLAP & Style

### Structural Discipline, Readability & Fail-Fast Boundaries

- **Single Level of Abstraction (SLAP):** Every function, operation, query, automation handler, and ViewModel method MUST stay at one consistent abstraction level. Extract low-level mechanics — byte framing, NDJSON/JSON parsing, path/filesystem I/O, checksums, RPC query assembly, lock/status checks, and result shaping — into dedicated lower-level helpers or services.
- **Visual execution tracks (top-down layout):** Organize code into linear, easy-to-follow visual tracks. Keep sequential phase steps (`PrepAsync -> ExecuteAsync -> FinishAsync / RollbackAsync`, or `Plan` and `Execute` counterparts) and tightly coupled helper tracks physically adjacent in top-down reading order so readers follow execution linearly without jumping across distant regions.
- **Avoid deep nesting:** Keep control flow flat. Prefer early-return guard clauses, fail-fast throws, switch expressions, and extracted helpers over deeply nested `if`/`else`/`try` pyramids.
- **Avoid long functions and classes:** Constrain method and class length strictly. Split oversized methods, ViewModels, Views, and orchestrators whenever a unit grows beyond one focused responsibility or mixes lifecycle phases.
- **SLOC discipline (zero bloat, zero cramming):** Avoid boilerplate, ceremony, and redundant wrappers by favoring concise, deduplicated abstractions and deleting superseded code. **Strictly forbid SLOC line-cramming** (never pack multi-statement blocks/catches onto single lines or strip XML docs to shrink line counts).
- **Fail-fast boundary validation:** Validate inputs at every public API, command handler, and rule entry point; throw immediately (`ArgumentNullException.ThrowIfNull`, `ArgumentException`, `ArgumentOutOfRangeException` for null, empty, out-of-range, or non-finite `double`/`float` values). Never silently clamp, swallow, or coerce invalid inputs.

### Strong Typing, Generics & Performant Types

- **Avoid `object` wrappers and untyped bags:** Do not use `object`, `dynamic`, `Dictionary<string, object>`, or generic `object`-backed wrapper types as shortcuts for polymorphism, registries, event payloads, or state containers.
- **Default to generics and low-allocation types:** Use strongly typed generic APIs (`<T>` with explicit constraints) and allocation-conscious types (`readonly struct`, `readonly record struct`, `Span<T>` / `ReadOnlySpan<T>`, `ReadOnlyMemory<byte>`, `ArrayPool<byte>`, `ImmutableArray<T>`, `FrozenDictionary<TKey, TValue>`, `ValueTask<T>`) to preserve compile-time safety and eliminate boxing, unboxing, and avoidable heap allocations.
- **Contain unavoidable type erasure:** When heterogeneous storage, plugin/extension registries, JSON-RPC serialization, or external interop genuinely requires internal type erasure, isolate it behind a strongly typed generic facade (e.g., `OdooFieldMap<T>`, `HpRecord<TSelf>`, `SchemaBuilder`, typed keys/tokens, or generic `Register<T>` / `Resolve<T>`) so runtime casting (`as`, `(T)`) never leaks into consumer code.
- **Eliminate wrappers during refactors:** When modifying legacy code that relies on `object` boxing or runtime downcasting, replace it with strongly typed generic equivalents unless blocked by an external API contract (which must be noted briefly in place).

### Canonical Vocabulary & Predictable Naming

- **No synonym drift across related processes:** Mandate one canonical vocabulary per domain concept across models, services, operations, UI commands, and automation commands — never mix synonyms (e.g., `Fetch`/`Load`/`Pull` or `Remove`/`Purge`/`Delete`) for the same domain operation.
- **Predictable naming schemes:** Keep naming families uniform and immediately recognizable across layers:

| Layer / Surface | Canonical Naming Family |
|---|---|
| Core workflow & query services | `IPdmWorkflowService` / `PdmWorkflowService` (`Plan<Op>Async`, `<Op>Async`), `IQuery<Domain>` / `Query<Domain>` |
| Core state-changing operations | `Op<Domain>` implementing `IOp<TReq, TPlan, TOutcome, TRes>` via `OpRunner` |
| Odoo typed models & server models | `Hp<Entity>` inheriting `HpRecord<TSelf>` (`hp.<entity>` in `moonxbears/wyrmpdm-odoo`) |
| Pure UI rules, ViewModels & Views | `<Feature>Rules`, `<Feature>ViewModel`, `<Feature>View` |
| Automation commands | `<category>.<action>` registered via `AutomationRegistry` / `CommandGroup` |

### Manual `.editorconfig` & Line-Ending Compliance

CI does NOT run `dotnet format` or `EnforceCodeStyleInBuild` — apply manually on every edit:

| Area | Mandatory Rule |
|---|---|
| Whitespace & EOL | `*.cs`: **tabs** (width `4`), **CRLF**, **no trailing newline** (`insert_final_newline = false`). `.gitattributes` sets `* text=auto`, `*.sh text eol=lf`, `*.desktop text eol=lf`, and `*.dll binary` (plus other binary extensions); preserve **LF** on `*.sh` and `packaging/linux/hackpdm.desktop`. |
| Types & `this.` | Explicit types everywhere (**no `var`**). Qualify all instance fields, properties, methods, and events with **`this.`**. |
| Braces | **Allman** (newline before `{`) on `types,methods` ONLY; **K&R** (same-line `{`) on control blocks; `else`/`catch`/`finally` on same line as `}`; braces required when multiline. |
| Spacing | **No space** after control-flow keywords (`if(`, `foreach(`, `while(`, `lock(`, `using(`, `catch(`); **spaces inside** non-empty parens/brackets (`Foo( a, b )`, `if( x )`, `arr[ i ]`); no spaces inside empty `()`/`[]`. |
| Structure & Naming | File-scoped namespaces; `System` usings first outside namespace with blank-line separated groups; `_camelCase` private/internal instance fields, `s_camelCase` static private/internal fields, `IPascalCase`, `PascalCase`, `camelCase`. |
| Modern C# | Prefer `System.Threading.Lock`, primary constructors, and expression-bodied properties/accessors/indexers (block bodies for methods, ctors, operators). |

```csharp
public int ResolveIndex( string[] items, int target )
{
	ArgumentNullException.ThrowIfNull( items );
	if( target < 0 || target >= items.Length ) {
		HackLogger.Warn( nameof( ResolveIndex ), $"Index {target} out of range." );
		throw new ArgumentOutOfRangeException( nameof( target ) );
	}

	string key = items[ target ];
	int slot = this.FindSlot( key );
	if( slot >= 0 ) {
		HackLogger.Debug( nameof( ResolveIndex ), $"Resolved slot {slot} for {key}." );
	} else {
		HackLogger.Warn( nameof( ResolveIndex ), $"Slot missing for {key}." );
	}

	return slot;
}
```

---

## 4. Asynchronous Programming, Concurrency & Race-Condition Safety

### 4.1 Choosing the Right Async Return Type

| Return Type | When to Use | Mandatory Invariants |
|---|---|---|
| `Task` / `Task<T>` | **Default** for all asynchronous operations, public service contracts, and methods that usually complete asynchronously (RPC, disk I/O, locks). | Safe to await, compose (`Task.WhenAll`), or cache. Always suffix method names with `Async`. |
| `ValueTask` / `ValueTask<T>` | **Hot paths only** where the operation frequently completes synchronously (cache hits, buffered reads, `IOp.PrepAsync`/`FinishAsync`, pooled state checks) and allocation reduction matters. | **Single-consumption contract:** MUST be awaited at most once, MUST NOT be stored in fields, MUST NOT be passed to concurrent consumers, and MUST NOT call `.GetAwaiter().GetResult()` before `IsCompleted == true`. Call `.AsTask()` if fan-out (`Task.WhenAll`) or repeated observation is needed. |
| `IAsyncEnumerable<T>` | Streaming multi-item async queries, paged RPC reads, or continuous event streams. | Accept `[EnumeratorCancellation] CancellationToken cancellationToken = default` and forward it inside the iterator. |
| `async void` | **Banned everywhere** except top-level UI event handlers where the framework signature mandates `void`. | Inside an `async void` UI handler, wrap the entire body in `try/catch` that logs via `HackLogger` and surfaces failure state so unobserved exceptions never terminate the process. |

### 4.2 When to Use `async`/`await` vs. Task Elision

- **Default to `async`/`await`:** Use `async`/`await` whenever a method contains `using` / `await using`, `try`/`catch`/`finally`, lock/semaphore release logic, multiple awaits, argument validation before async work, or post-await shaping.
- **Never elide inside resource or error scopes:** Returning a `Task` directly inside a `using`, `try`, or lock block disposes the resource or exits the `catch` handler *before* the asynchronous operation completes.
- **Permitted elision:** Returning a `Task` directly (`return this._entryDetails.GetPreviewImageAsync( versionId, cancellationToken );`) is permitted ONLY for pure, trivial single-line pass-through wrappers with no `using`, `try`, lock, or follow-up work.

### 4.3 `Task.Run` Boundary Rules

- **NEVER use `Task.Run` in `HackPDM.Core` or pure `*Rules`:**
  - Never wrap synchronous work in `Task.Run` to fabricate a fake async API ("async-over-sync"). Expose synchronous CPU-bound operations as synchronous methods so UI callers decide scheduling.
  - Never wrap already-asynchronous I/O or RPC calls in `Task.Run`.
- **DO use `Task.Run` at Desktop UI boundaries (`Src/HackPDM/`)** **only** to offload genuinely CPU-bound or blocking local work (e.g., SolidWorks OLE/CFBF parsing, file hashing, `DirectoryNode` mutations/scans, `LocalFileWatcher.Watch`, `GraphLayout`, `LinkRaster`, `PngEncoder.FromBgra`) off the UI `DispatcherQueue` thread, passing `cancellationToken` and awaiting the result before marshaling UI updates back.
- **NEVER use unowned fire-and-forget (`_ = Task.Run( ... )` or `_ = SomeAsync()`):** Every background task MUST have an explicit lifecycle owner (scoped `CancellationTokenSource`, hosted worker, or `Channel<T>` consumer) and deterministic exception observation/logging.

### 4.4 `SynchronizationContext`, Thread Affinity & Zero Sync-over-Async

- **Core `ConfigureAwait( false )`:** Every `await` inside `HackPDM.Core` MUST use `.ConfigureAwait( false )`.
- **Explicit UI-thread marshaling & responsive rendering:** In `Src/HackPDM/`, never mutate UI elements, `ObservableCollection<T>`, or data-bound properties from a thread-pool continuation. Marshal all UI-bound mutations via `UiDispatcher.RunOrPost` / `UiDispatcher.RunAsync` (resolving to `InlineUiDispatcher` in headless tests), or keep UI-layer continuations on the UI context intentionally. Preserve time-sliced UI work (`DirectoryTreeBuilder.BuildSlicedAsync`, `TreeBranchGuides`, `NodeGraphView`) and `x:Load` lazy regions for hidden panes/tabs.
- **Zero sync-over-async:** Strictly ban `.Result`, `.Wait()`, and `.GetAwaiter().GetResult()` on tasks in production code — blocking a thread on an async operation causes UI deadlocks and thread-pool starvation. Make the call chain async end-to-end.

### 4.5 Cancellation & Bounded Concurrency

- **End-to-end cancellation propagation:** Every async method MUST accept `CancellationToken cancellationToken = default` as its final parameter and forward it to every downstream I/O, RPC, lock, delay, and loop boundary (`cancellationToken.ThrowIfCancellationRequested()`).
- **Do not treat cancellation as failure:** Let `OperationCanceledException` propagate (or handle it explicitly at UI/automation boundaries as a clean cancel). Never log expected cancellations as errors or swallow them into `false`/`null` silently.
- **Bound fan-out concurrency:** Never run unbounded `Task.WhenAll` over arbitrary user-selected file lists, CAD assemblies, or RPC batches. Enforce explicit concurrency limits via `Parallel.ForEachAsync` (`new ParallelOptions { MaxDegreeOfParallelism = ..., CancellationToken = cancellationToken }`) or a bounded `SemaphoreSlim`.

### 4.6 Race-Condition Prevention & Synchronization Primitive Matrix

Choose the weakest, safest primitive that enforces the invariant — **never leave shared mutable state unguarded across threads**:

| Concurrency Scenario | Required Primitive / Pattern | Critical Guardrail |
|---|---|---|
| Shared read-heavy state / snapshots | **Immutability + atomic swap** (`readonly record struct`, `ImmutableArray<T>`, `Interlocked.Exchange`) | Preferred first choice. Readers see a consistent snapshot with zero lock contention. |
| Short, synchronous in-memory critical section | `System.Threading.Lock` (`lock( this._gate )`) | Keep hold duration tiny. **NEVER** `await`, perform I/O, or invoke unknown external callbacks/events while holding a `Lock` (prevents deadlocks and lock-order inversions). |
| Critical section that must span `await` | `SemaphoreSlim( 1, 1 )` (`await this._gate.WaitAsync( cancellationToken )`) | Always release in `finally`. `SemaphoreSlim` is **non-reentrant** — never call a helper that re-acquires the same semaphore. |
| Cross-operation PDM mutations | `IPdmOperationLock` / `OpRunner` | All Core PDM mutations MUST serialize through `IPdmOperationLock` via `OpRunner`; never invent ad-hoc static locks around workflows. |
| Single counters, flags, state transitions | `Interlocked` (`Increment`, `Exchange`, `CompareExchange`) | Never use `volatile` alone for compound read-modify-write invariants (`if( !this._flag ) { this._flag = true; }`). |
| Concurrent key-value cache/registry | `ConcurrentDictionary<TKey, TValue>` (`GetOrAdd`, `AddOrUpdate`) | Avoid check-then-act (`ContainsKey` -> `Add`). Note: `GetOrAdd`'s value factory can execute concurrently for the same key; wrap expensive or side-effecting initialization in `Lazy<T>` or serialize creation. |
| Producer-consumer queues & event pipelines | `System.Threading.Channels.Channel<T>` | Prefer `Channel.CreateBounded<T>` with an explicit `BoundedChannelFullMode` backpressure policy over `lock` + `Queue<T>` polling loops. |
| Stale async UI updates (search, filter, selection, graph reload) | **Latest-wins `CtsHelper` or monotonic sequence guard** | Cancel & dispose the previous `CancellationTokenSource` (`CtsHelper.Replace`) before starting the new load, AND/OR capture `long version = Interlocked.Increment( ref this._loadVersion )` and discard stale completions if `version != Volatile.Read( ref this._loadVersion )`. |

```csharp
public async Task<DependencyGraph> ReloadAsync( IReadOnlyList<int> rootIds, CancellationToken cancellationToken = default )
{
	ArgumentNullException.ThrowIfNull( rootIds );

	long requestVersion = Interlocked.Increment( ref this._reloadVersion );
	CancellationTokenSource linkedCts = this.ReplaceActiveReloadCts( cancellationToken );
	try {
		DependencyGraph graph = await DependencyGraphLoader
			.LoadAsync( rootIds, linkedCts.Token )
			.ConfigureAwait( false );

		if( requestVersion != Volatile.Read( ref this._reloadVersion ) ) {
			throw new OperationCanceledException( linkedCts.Token );
		}

		return graph;
	} finally {
		this.ReleaseReloadCts( linkedCts );
	}
}
```

### 4.7 Resource Lifetime & Deterministic Disposal

- **Single owner per disposable:** Every `IDisposable` / `IAsyncDisposable` (`FileStream`, `CancellationTokenSource`, `SemaphoreSlim`, event subscriptions, `LocalFileWatcher`, `Channel` writers) MUST have one clear owner and deterministic teardown via `using`, `await using`, or parent `Dispose`/`DisposeAsync`.
- **Safe disposal under concurrency:** Guard `Dispose` idempotently (`Interlocked.Exchange( ref this._disposed, 1 ) == 0`) so concurrent teardown paths never double-dispose or throw `ObjectDisposedException` mid-shutdown.

---

## 5. Production Resilience: Error Boundaries, Diagnostics & Safe File I/O

- **Strict exception hygiene:**
  - Catch only specific, recoverable exceptions inside `HackPDM.Core`. Never use empty `catch` blocks or broad `catch( Exception )` that hide bugs or corrupt state.
  - Broad `catch( Exception ex )` is permitted ONLY at top-level execution boundaries (UI command/event boundaries, `AutomationBridgeServer` dispatchers, `OpRunner` rollback/error boundaries, background loop roots) where it MUST log via `HackLogger`, preserve invariants, and translate the failure into a structured `Result<T>`, `AutomationResult`, or user-facing error dialog.
  - Always rethrow with `throw;` (never `throw ex;`) to preserve original stack traces; capture cross-thread exceptions with `ExceptionDispatchInfo.Capture( ex ).Throw()` when needed.
- **Diagnostics & secret redaction:**
  - Use `HackLogger` (`HackLogger.Debug/Info/Warn/Error( category, message, ex )`) for rolling-file diagnostics and `IOperationReporter` for user-facing operation status logs.
  - Never pass passwords, Odoo API keys, session cookies, automation auth tokens (`HACKPDM_AUTOMATION_TOKEN`, `bridge-<pid>.json` token), keychain payloads, SolidWorks license keys, or raw authorization headers into log messages — `LogRedactor` is defense-in-depth, not permission to log secrets.
- **Crash-safe PDM file I/O & path hygiene:**
  - Use `AtomicFileStore` / `LocalFileWriter` (write sibling temp file, flush to disk, replace atomically) so crashes or cancellations never leave half-written workspace, CAD, settings, or discovery files. Maintain `0600` / user-only ACL permissions on sensitive local files (such as `bridge-<pid>.json`), and never write credentials to disk.
  - Open async file streams with `FileOptions.Asynchronous` and explicit `FileShare` modes; rent `ArrayPool<byte>` buffers for large streaming transfers (`ContentTransfer`).
  - Always canonicalize and validate vault paths through `PwaPaths.ResolveVaultPath` / `PwaPaths.IsInside` (segment-level symlink/`ReparsePoint` protection and cross-platform `PwaPaths.PathComparer` / `PathComparison`).

---

## 6. Redesigns, Legacy Replacement & Deletion Policy

- **Replace cleanly; avoid shims:** Prefer clean replacement over backwards-compatibility shims, dual code paths, or workarounds unless explicitly requested by the user.
- **Atomic deletion in the same change:** When replacing or refactoring a component, delete all superseded source files, dead helpers, duplicate utilities, unused `<PackageReference>`/`<Compile Include>` entries, unused config/MSBuild keys, and stale documentation (`README.md`, `ARCHITECTURE.md`, `API.md`, `CODEBASE_MAP.md`) in the same change.
- **Zero dead or test-only production code:** Never add or retain unused production methods, constructors, flags, or `#if` branches solely to support tests.
- **Zero reflection/stringly-typed escapes:** Never introduce reflection hacks (`Type.GetType()`, `GetConstructors()`, string member lookups) to bypass layer boundaries or `OdooFieldMap<T>`'s zero-reflection contract. Expose clean typed interfaces or factories instead.

---

## 7. Non-Negotiable Hard Bans

1. **Hardcoding & Magic Workarounds**
   - Never commit personal/developer strings, local machine paths (including hardcoded paths to `deps/odoo`), unrelated host container names, or placeholder all-zero digests as runtime fallbacks.
   - Never mask broken invariants with silent fallbacks or write credential fallback files to disk.

2. **Fake or Tautological Tests**
   - Never write mock-return-only tests that merely assert a stub's canned output.
   - Never treat auto-skipped tests (`[OdooFact]`/`[OdooTheory]`, `[SecretServiceFact]`, `[BigFileFact]`, `[UnixFact]`) as passing coverage — report exact pass/fail/skip counts.
   - Never write brittle `File.ReadAllText`/`IndexOf` source-grep tests where behavioral tests belong.
   - Never synchronize tests with wall-clock `Task.Delay` sleeps (use deterministic signals/fakes), and never mutate shared statics (`OdooDefaults.Instance`, `HackDefaults.Instance`, `PdmConstants.TemporaryPath`, process env vars) outside `[Collection(SharedStateCollection.Name)]` or `[Collection(OdooCollection.Name)]`.
   - Use hand-rolled test doubles only — **never add Moq, NSubstitute, or FakeItEasy**.

3. **Partial Implementations**
   - Never leave `TODO`/`NotImplementedException` stubs, placeholder handlers, or half-wired `AppComposition`, UI, or `AutomationRegistry` command registrations and report work complete.

4. **Orphaned Legacy Code & Boilerplate Bloat**
   - Never leave commented-out code blocks, parallel `_old`/`_v2` classes, copy-pasted duplicate helpers/encoders, unused NuGet packages, or orphaned files after a refactor.
   - Never bloat SLOC with redundant wrappers/ceremony, and never game line counts via SLOC line-cramming or stripping XML docs.

5. **Unverified Completion**
   - Never claim a task is done without executing real build, format, and test commands for every affected target (`HackPDM.sln`, `HackPDM.Tests`, and publish or live `[OdooFact]` integration tests when applicable).
   - Always report exact pass/fail/skip counts and explicitly state any suites not executed in the current environment.

6. **Coupled Monoliths, Ad-Hoc Peer Pipelines & Naming Drift**
   - Never bolt new PDM operations, queries, UI features, or automation commands into monolithic switches, god-classes, or bespoke one-off peer pipelines; extend through `IOp`/`OpRunner`, narrow interfaces, pure `*Rules`, and `AutomationRegistry`.
   - Never introduce synonym drift across related operations or bury control flow in deeply nested pyramids or oversized functions/classes.

7. **Async Deadlocks, Fire-and-Forget & Concurrency Races**
   - Never block on async code (`.Result`, `.Wait()`, `.GetAwaiter().GetResult()`), never write `async void` outside guarded UI event handlers, and never use `Task.Run` in `HackPDM.Core` or for unowned fire-and-forget work.
   - Never hold `System.Threading.Lock` across `await`/I/O/callbacks, never await a `ValueTask` twice, never mutate shared state or UI collections without synchronization/marshaling, and never swallow exceptions or cancellation tokens.

---

## 8. Mandatory Agent Workflow, Verification Commands & Definition of Done

### 5-Step Execution Loop

1. **Inspect:** Read target files, `.csproj` references, relevant tests, and `.editorconfig` conventions before editing.
2. **Plan:** Outline the exact change, affected layer boundaries, decoupled extension points/phase interfaces, concurrency/cancellation ownership, and an explicit removal/migration list for all superseded code, packages, and docs.
3. **Implement:** Write decoupled, flat, compact, strongly typed, race-free async/sync code with top-down visual tracks, canonical naming, narrow interfaces, SLAP, fail-fast validation, atomic file I/O, and `.editorconfig` formatting.
4. **Delete & Reconcile:** Atomically remove all superseded files, dead helpers, duplicate utilities, unused packages/refs, and stale docs.
5. **Verify:** Run real build, format, test, and (when applicable) publish or live Odoo integration verification commands and confirm end-to-end behavior from actual output.

### Canonical Verification Commands

```powershell
# 1. Build & run solution or individual desktop heads (net10.0-windows10.0.26100.0 is primary on Windows; unpackaged WindowsPackageType=None by default)
dotnet build HackPDM.sln -c Release
dotnet build Src/HackPDM/HackPDM.csproj -f net10.0-windows10.0.26100.0 -p:Platform=x64
dotnet run --project Src/HackPDM/HackPDM.csproj -f net10.0-windows10.0.26100.0 -p:Platform=x64
dotnet build Src/HackPDM/HackPDM.csproj -f net10.0-desktop

# 2. Run unit, characterization, compatibility & operations tests
#    ([OdooFact], [OdooTheory], [SecretServiceFact], [BigFileFact] auto-skip unless
#     ODOO_URL, HACKPDM_TEST_KEYRING=1, or HACKPDM_BIG_FILE_MB are set)
dotnet test Src/HackPDM.Tests/HackPDM.Tests.csproj -c Release
dotnet test Src/HackPDM.Tests/HackPDM.Tests.csproj --filter "FullyQualifiedName!~Integration"

# 3. Scoped format verification (manual — CI does not run dotnet format)
dotnet format HackPDM.sln --verify-no-changes --include <changed-files>
```

**Self-contained release publish audit** (required for `.csproj`, MSBuild, `Assets/`, or packaging edits):

```powershell
# Windows WinUI 3 unpackaged (win-x64, primary shipping target; WindowsPackageType=None is the project default)
dotnet publish Src/HackPDM/HackPDM.csproj -c Release -f net10.0-windows10.0.26100.0 -p:Platform=x64 -p:RuntimeIdentifier=win-x64 -p:SelfContained=true -p:WindowsPackageType=None -o publish/HackPDM

# Desktop Skia (linux-x64 / osx-arm64 / osx-x64; use -p:Platform=ARM64 for osx-arm64)
dotnet publish Src/HackPDM/HackPDM.csproj -c Release -f net10.0-desktop -p:Platform=x64 -r <RID> --self-contained true -o publish/HackPDM
```

**Live Odoo integration tests (via external `moonxbears/wyrmpdm-odoo` checkout at gitignored `deps/odoo/` + Docker, matching `.github/workflows/odoo-integration.yml`):**

```bash
# Optional local checkout of companion Odoo server repo (gitignored at /deps/odoo/)
git clone https://github.com/moonxbears/wyrmpdm-odoo.git deps/odoo
docker build -f deps/odoo/ci/Dockerfile --target ci -t hackpdm-odoo:16.0-ci deps/odoo

# After starting postgres:15 + hackpdm-odoo:16.0-ci and seeding /opt/hackpdm/seed_smoke_data.py:
ODOO_URL=http://localhost:8069 ODOO_DB=hackpdm_ci ODOO_USER=admin ODOO_PASSWORD=admin \
  dotnet test Src/HackPDM.Tests/HackPDM.Tests.csproj
```

*(Odoo server addon tests and Docker production stacks live in `moonxbears/wyrmpdm-odoo`.)*

### Definition of Done

- [ ] All edits obey layer boundaries (zero UI deps in `HackPDM.Core`, zero WinUI/disk/static leakage in `*Rules`, zero WinUI types in ViewModels, zero assumptions of an in-repo `Odoo/` directory) and extend via narrow interfaces, `IOp`/`OpRunner`, pure `*Rules`, and `AutomationRegistry`.
- [ ] Every modified unit upholds SLAP, top-down visual tracks, flat control flow, compact functions/classes, SLOC discipline (no bloat, no line-cramming), strong typing and low-allocation generics, canonical naming, fail-fast validation, and `.editorconfig` rules (scoped `dotnet format HackPDM.sln --verify-no-changes` passes; `*.sh` and `packaging/linux/hackpdm.desktop` remain LF).
- [ ] All async and concurrent code obeys return-type contracts (`Task` vs. `ValueTask` vs. `IAsyncEnumerable`), safe `async`/`await` scoping, `Task.Run` boundary rules, `HackPDM.Core` `ConfigureAwait( false )`, UI-thread marshaling (`UiDispatcher`), zero sync-over-async, end-to-end `CancellationToken` propagation, bounded concurrency, proper synchronization primitives, and deterministic disposal.
- [ ] Error handling, `HackLogger`/`IOperationReporter` diagnostics (zero secret leakage), fail-closed OS keychain / in-memory credential handling, atomic/validated PDM file I/O (`AtomicFileStore`, `LocalFileWriter`, `PwaPaths`), and `wyrmpdm-odoo` server contract compatibility (`protocol_version`, `enforce_sandbox_isolation`, `client_releases_json`) are production-safe.
- [ ] All superseded code, dead helpers, duplicate utilities, unused packages/refs, and stale docs are deleted atomically; zero `TODO` stubs or commented-out code remain.
- [ ] All affected builds and test suites pass (`HackPDM.sln`, `HackPDM.Tests`, plus publish or live `[OdooFact]` integration tests when applicable), with exact pass/fail/skip counts reported.
