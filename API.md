# HackPDM API & Data Model Reference

Complete current reference for `HackPDM.Core` (`.NET 10`, C# 14 — `111` `.cs` files), the `22` pure-C# client `*Rules.cs` modules and boundary contracts in `Src/HackPDM/`, and the client's expected Odoo 16.0 `hackpdm` (`16.0.1.2.0`) RPC contract hosted externally in [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo).

> [!NOTE]
> `wyrmpdm` contains no in-repo `Odoo/` directory. All server-side `hp.*` models, ACLs, record rules, and deployment scripts live in the external [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo) repository (optionally checked out into gitignored `deps/odoo/` in CI).

---

## 1. Odoo RPC & Model Layer (`HackPDM.Core.Odoo`, `HackPDM.Core.Odoo.Models`)

### Transport, Endpoints & Policies (`Src/HackPDM.Core/Odoo/`, `7` files)

| Type | File | Contract & Key Members |
|---|---|---|
| `OdooEndpoint` | [`OdooEndpoint.cs`](Src/HackPDM.Core/Odoo/OdooEndpoint.cs) | `BuildUrl(address, port, useHttps)`, `ValidateSafeUri`, `InsecureReason` — normalizes server URLs and blocks plain HTTP to non-loopback hosts unless explicitly opted out. Also contains `OdooConnection` helpers. |
| `OdooTransport` | [`OdooTransport.cs`](Src/HackPDM.Core/Odoo/OdooTransport.cs) | JSON-RPC 2.0 request/response DTOs (`JsonRpcRequest`, `JsonRpcParams`, `JsonRpcResponse`, `JsonRpcError`, `JsonRpcData`), pooled request serialization, zero-`Clone()` response parsing (`SendJsonAsync<TResult>`), and streaming base64 encoding for `ReadOnlyMemory<byte>`. |
| `OdooRpc` | [`OdooRpc.cs`](Src/HackPDM.Core/Odoo/OdooRpc.cs) | `JsonRpcEndpoint = "/jsonrpc"`; timeouts (`CommonTimeout = 3000`, `ObjectTimeout = 5000`, `LongTimeout = 10000`, `BulkTimeout = 120_000`); `CallAsync`, `ExecuteAsync<T>`, `SearchReadAsync`, `ReadAsync`; transient transport retries (up to 3 attempts, 250 ms / 750 ms backoff) on `common.version` and `17` `IdempotentObjectMethods`; logs transport errors for `hp.error.group` and `hp.diagnostics.bundle` under category `"Telemetry"` to prevent recursion. |
| `OdooDefaults` | [`OdooDefaults.cs`](Src/HackPDM.Core/Odoo/OdooDefaults.cs) | Holds `OdooConnectionSettings` (`Settings`, `Epoch`, scoped credential target/scope binding) and immutable session-scoped `OdooLookupCache` (`HpNodes`, `MyNode`, `HpDirectoryRoot`, `HpUsers`, `HpProperties`, `HpTypes`, `HpCategories`, `HpEntryNameFilters`, `HpSettings`, `RestrictTypes`, `RestrictProperties`, `EnforceSandboxIsolation`, `ProtocolVersion`, `ClientReleasesJson`, `ClientTelemetryMode`, `ClientDiagnosticsUploadEnabled`, `TelemetryRetentionDays`, `TelemetryMaxBundleMb`, `SwApi`, `MaxBatchSize`, `MaxConcurrency`, `EntryFilterRegex`, `ExtToType`, `ExtToCat`, `ExtToProp`, `IdToProp`, `IdToUser`, `NameToCategory`). |
| `OdooDomain` | [`OdooDomain.cs`](Src/HackPDM.Core/Odoo/OdooDomain.cs) | `Operators`, `OperatorNames`, `DomainTerm`, and fluent `OdooDomain` (`IReadOnlyList<object>`) builder for Odoo `search` / `search_read` predicates. |
| `OdooValues` | [`OdooValues.cs`](Src/HackPDM.Core/Odoo/OdooValues.cs) | `RpcFailureKind` (`None`, `ServerError`, `TransportUnknown`), `Result<T>(Value, Error, FailureKind)`, `OdooException`, `OdooRow : Dictionary<string, object?>`, and RPC value conversion helpers (`ToRpc`, `FromJson`, `ReadString`, `Many2OneName`). |
| `OdooSettingsPolicy` | [`OdooSettingsPolicy.cs`](Src/HackPDM.Core/Odoo/OdooSettingsPolicy.cs) | `CredentialPersistenceAction`, `EndpointValidationResult`, `CredentialSavePlan`, `ValidateAndNormalizeEndpoint`, `RequiresPlainHttpConfirmation`, `ResolveCredentials`, `HasConnectionChanged`. |

### Typed Models (`Src/HackPDM.Core/Odoo/Models/`, `7` files)

All mapped records inherit `HpRecord<TSelf> : HpRecordBase` ([`HpRecord.cs`](Src/HackPDM.Core/Odoo/Models/HpRecord.cs)), implement `IOdooModel<TSelf>`, and map fields through zero-reflection `OdooField<T>`, `OdooFieldMap<T>`, `FieldSelection`, `RecordIds`, and `Repository<T>` (`MultiCreateAsync`, `GetRecordByIdAsync`, `GetRecordsByIdsAsync`, `GetRelatedRecordByIdsAsync`, `ReadAsync`, `SearchReadAsync`, `RelatedAsync`):

- **Base & relation types**: `HpModel` (`int? id`), `Many2One` (`[id, display_name]` wrapper with implicit conversions), `MultiRecord : Collection<HpModel?>`, `One2Many`, `Many2Many`.
- **Transfer & query DTOs**: `RemoteEntryDto`, `SubdirectoryDto`, `DirectSubdirectoryDto(Id, Name, HasChildren)`, `DirectoryDeleteResult(DeletedDirectoryIds, DeletedEntryIds)`, `LastAvailableDirectory(Index, DirectoryId)`.
- **`15` mapped Odoo models in `HackPDM.Core.Odoo.Models`**:

| C# Class | Odoo Model | File | Key Fields & RPC Methods |
|---|---|---|---|
| `HpDirectory` | `hp.directory` | [`HpDirectory.cs`](Src/HackPDM.Core/Odoo/Models/HpDirectory.cs) | `name`, `parent_path`, `parent_id`, `default_cat`, `deleted`, `sandboxed`; static `LastAvailableDirectory`, `CreateNew`, `GetDirectSubdirectoriesAsync`, `GetEntriesAsync`, `GetDirectoryEntryIDsAsync`, `LogicalDeleteAsync`, `PermanentDeleteAsync`, `RestoreAsync`; instance `GetSubdirectoriesAsync(withEntries)`. |
| `HpEntry` | `hp.entry` | [`HpEntry.cs`](Src/HackPDM.Core/Odoo/Models/HpEntry.cs) | `name`, `windows_complete_name`, `checkout_date`, `deleted`, `is_checked_out`, `latest_version_id`, `dir_id`, `type_id`, `checkout_user`, `checkout_node`, `cat_id`, `returnType`, `LocalFile`; `GetLocalFile()`, `CanCheckOut()`, `CanUnCheckOut(userId?)`. |
| `HpVersion` | `hp.version` | [`HpVersion.cs`](Src/HackPDM.Core/Odoo/Models/HpVersion.cs) | `name`, `file_ext`, `checksum`, `windows_complete_name`, `entry_id`, `node_id`, `dir_id`, `checkout_user`, `attachment_id`, `parent_ids`, `child_ids`, `file_modify_stamp`, `file_size`, `preview_image`, `file_contents`; `UsualExcludedFields = [preview_image, file_contents]`. |
| `HpVersionProperty` | `hp.version.property` | [`HpVersionProperty.cs`](Src/HackPDM.Core/Odoo/Models/HpVersionProperty.cs) | `prop_name`, `sw_config_name`, `text_value`, `number_value`, `yesno_value`, `date_value`, `version_id`, `prop_id`, `entry_id`. |
| `HpPDMCommit` | `hp.pdm.commit` | [`HpPDMCommit.cs`](Src/HackPDM.Core/Odoo/Models/HpPDMCommit.cs) | `name`, `committed_at`, `commit_finished_at`, `committed`, `errored`, `message_exception`, `commit_summary`, `node_by`, `staged_ids`; `CommitTimeoutMs = 15 min`; `ServerCommit` (`start_commit` with `ResolveAfterFailedStartAsync` polling on `IsTransportUnknown`), `ServerClear` (`clear_commit`). |
| `HpCategory` | `hp.category` | [`HpLookupModels.cs`](Src/HackPDM.Core/Odoo/Models/HpLookupModels.cs) | Vault category metadata (`track_version`, `track_depends`). |
| `HpEntryNameFilter` | `hp.entry.name.filter` | [`HpLookupModels.cs`](Src/HackPDM.Core/Odoo/Models/HpLookupModels.cs) | Excluded filename pattern definitions. |
| `HpNode` | `hp.node` | [`HpLookupModels.cs`](Src/HackPDM.Core/Odoo/Models/HpLookupModels.cs) | Workstation node identity. |
| `HpProperty` | `hp.property` | [`HpLookupModels.cs`](Src/HackPDM.Core/Odoo/Models/HpLookupModels.cs) | Custom property definitions. |
| `HpRecordStaged` | `hp.record.staged` | [`HpLookupModels.cs`](Src/HackPDM.Core/Odoo/Models/HpLookupModels.cs) | Transient staged commit items. |
| `HpSetting` | `hp.settings` | [`HpLookupModels.cs`](Src/HackPDM.Core/Odoo/Models/HpLookupModels.cs) | Typed server configuration records. |
| `HpType` | `hp.type` | [`HpLookupModels.cs`](Src/HackPDM.Core/Odoo/Models/HpLookupModels.cs) | Allowed file extension/type definitions. |
| `HpUser` | `res.users` | [`HpLookupModels.cs`](Src/HackPDM.Core/Odoo/Models/HpLookupModels.cs) | Odoo user references (`id`, `name`, `login`). |
| `HpVersionRelationship` | `hp.version.relationship` | [`HpLookupModels.cs`](Src/HackPDM.Core/Odoo/Models/HpLookupModels.cs) | Version parent/child dependency links. |
| `IrAttachment` | `ir.attachment` | [`HpLookupModels.cs`](Src/HackPDM.Core/Odoo/Models/HpLookupModels.cs) | Binary storage attachment metadata. |

*(Server-side models `hp.category.property`, `hp.release`, `hp.release.version.rel`, and `hp.release.review` exist in `moonxbears/wyrmpdm-odoo` without `HackPDM.Core` `HpRecord<T>` classes yet; see [Section 6.2](#62-complete-hp-model-inventory).)*

---

## 2. PDM Domain & State-Changing Operations

### PDM Primitives (`Src/HackPDM.Core/Pdm/`, `15` files)

| File | Public Types & Key Contracts |
|---|---|
| [`Checksums.cs`](Src/HackPDM.Core/Pdm/Checksums.cs) | `Checksums` — SHA-1/SHA-256 hashing and `IsHexDigest` validation helpers. |
| [`ClientUpdate.cs`](Src/HackPDM.Core/Pdm/ClientUpdate.cs) | `VersionCheckResult`, `UpdateInfo`, `ClientUpdate`: `DefaultEdition = "lite"`, `SupportedManifestSchema = 1`, `SupportedProtocolVersion = 1`, `AllowUncUpdatesEnvVar = "HACKPDM_ALLOW_UNC_UPDATES"`, `MaxMetadataBytes = 2 MiB`, `MaxChecksumBytes = 4 KiB`, `MaxInstallerBytes = 512 MiB`, `AllowedGitHubApiHosts`, `AllowedGitHubWebHosts`, `AllowedGitHubAssetHosts`, `Current`, `CurrentText` (via internal `ResolveVersionText`), `TryCompareVersions`, `IsOutdated`, `IsVersionMismatch`, `CheckVersion`, `CheckProtocolVersion`, `CurrentRuntimeIdentifier`, `TryNormalizeHttpUrl`, `ResolveRequiredVersion`, `ResolveLatestVersion`, `ResolveServerUpdateInfo` (`Version` and `string` overloads for scalar and Schema-1 manifest + scalar fallback), `IsUncUpdatesAllowed`, `RedactUrlForLog`, `IsSafeHttpsUrl`, `IsAllowedUncPath`, `IsSafeInstallerFileName`, `DownloadInstallerAsync`, `ParseSha256File`, `CheckGitHubLatestReleaseAsync`. |
| [`ContentTransfer.cs`](Src/HackPDM.Core/Pdm/ContentTransfer.cs) | `ContentTransfer`: `DefaultChunkBytes = 4 MiB`, `InlineLimitBytes = 4 MiB`, `ChunkBytes`, `MinThroughputBytesPerSecond = 256 KiB/s`, `MaxAttempts = 3`, `IsLarge`, `TimeoutMs`, `UploadFileAsync`, `UploadAsync` (`hp.upload` with pooled `ArrayPool<byte>` buffers and `ReadOnlyMemory<byte>` slices), `DownloadAsync` (`hp.version.read_contents` with streaming SHA-1 verification). |
| [`DependencyScanner.cs`](Src/HackPDM.Core/Pdm/DependencyScanner.cs) | `BrokenDependency(FullPath, Reason)`, `DependencyScanner`: `GetFileWithDependenciesAsync(HackFile, CancellationToken)`, `GetFolderWithDependenciesAsync`, `BrokenKeyComparer`; enforces `HackResult.SandboxedDependency`. |
| [`DirectoryNode.cs`](Src/HackPDM.Core/Pdm/DirectoryNode.cs) | `DirectoryRef(Name, DirectoryId, TreePath, IsRemoteOnly)`, `DirectoryNode` (`FindChild`, `FindBySegments`, `EnsureLocalPath`, `MarkLocalDeleted`, `MergeChildrenLayer`, `SortRecursive`, `CountRecursive`, `Filter`), `DirectoryTreeMerger.AddLocalDirectories`. |
| [`EntryActionRules.cs`](Src/HackPDM.Core/Pdm/EntryActionRules.cs) | `EntryActionRules`: stateless eligibility rules (`HasLocalCopy`, `IsOpenEligible`, `IsOpenLatestRemoteEligible`, `IsOpenLatestLocalEligible`, `IsOpenContainingFolderEligible`, `IsDownloadEligible`, `IsCheckoutEligible`, `IsUndoCheckoutEligible`, `IsCommitEligible`, `IsLocalDeleteEligible`, `IsLogicalDeleteEligible`). |
| [`EntryStatusResolver.cs`](Src/HackPDM.Core/Pdm/EntryStatusResolver.cs) | `EntryStatusResolver` (`ResolveRemote`, `ResolveLocal`), `EntryOpenTarget`, `FileStatusPolicy`, `PreviewImageValidator` (`MaxBytes = 4 MiB`). |
| [`HackFile.cs`](Src/HackPDM.Core/Pdm/HackFile.cs) | `HackFile` — local file wrapper (full path, name, extension, SHA-1 checksum, size, timestamps). |
| [`LocalFileWriter.cs`](Src/HackPDM.Core/Pdm/LocalFileWriter.cs) | `FileOps` (shallow enumeration options), `LocalFileWriter` (`IsSingleSafeFileName`, safe vault writes rejecting symlinks/escapes). |
| [`PathCopyPolicy.cs`](Src/HackPDM.Core/Pdm/PathCopyPolicy.cs) | `PathCopyPolicy` (`ResolveFolderRelativePath`, `ResolveFolderAbsolutePath`, `ResolveEntryRelativePath`, `ResolveEntryAbsolutePath`, `FormatEntryPaths`, `CanCopyEntryPaths`). |
| [`PdmEnums.cs`](Src/HackPDM.Core/Pdm/PdmEnums.cs) | `FileStatus` (`Lo`, `Ro`, `Ok`, `Nv`, `Lm`, `Dt`, `Ds`, `If`, `Ft`, `Cm`, `Co`, `NoVersions`, `Unknown`), `EntryReturnType`, `EntryReprType`, `ChecksumType`, `HackResult`, `PropertyType`, `StatusMessage`, `NavigatePageMenu`, `DialogResult`, `MessageBoxButtons`, `MessageBoxIcon`, `ProfileStatusCategory`, `PdmConstants`, `ByteSize` (`Format` across `B`, `KB`, `MB`, `GB`, `TB`, `PB`, `EB`). |
| [`PwaPaths.cs`](Src/HackPDM.Core/Pdm/PwaPaths.cs) | `PwaPaths` — vault/server path conversions (`Vault`, `Root`, `PathComparer`, `PathComparison`), `DirectorySegments`, `SegmentsBelowRoot`, `SameTreePath`, and symlink/`ReparsePoint` containment guards (`IsInside`, `IsInsideDirectory`, `ResolveVaultPath`, `IsReparsePointOrSymlink`). |
| [`TransferThrottle.cs`](Src/HackPDM.Core/Pdm/TransferThrottle.cs) | `TransferRateTracker` (8 s rolling window, `CurrentMbps`, `BytesPerSecondToMbps`, `FormatMbps`), `TransferThrottle` (`TargetRpcSeconds = 2.0`, `MinAdaptiveBatchCount = 5`, `MaxAdaptiveBatchCount = 50`, `InitialBatchBytes = 5 MiB`, `MinBatchBytes = 512 KiB`, `MaxAdaptiveBatchBytes = 16 MiB`, `MinChunkBytes = 512 KiB`, `MaxServerChunkBytes = 8 MiB`, `GetMemoryPressureTier`, `EffectiveBatchBytes`, `EffectiveConcurrency`, `IsMemoryPressureHigh`), internal `InterleavedDownloadQueue`. |
| [`UpdateHandoffPolicy.cs`](Src/HackPDM.Core/Pdm/UpdateHandoffPolicy.cs) | `UpdateDownloadAction`, `UpdateHandoffPolicy` (`DefaultReleaseNotesUrl`, `TryNormalizeHttpUrl`, `CurrentRuntimeIdentifier`, `IsArchivePackage`, `IsAllowedWindowsInstallerExtension`, `GetDownloadAction`, `ResolveDownloadFolderPath`, prompt/message formatters, and `ResolveServerUpdateInfo` overloads). |
| [`VersionFileService.cs`](Src/HackPDM.Core/Pdm/VersionFileService.cs) | `VersionFileService` (`LocalDirectory`, `DownloadContentsAsync`, `DownloadFileAsync`, `DownloadAllAsync`, `ToHackFile`, `ReleaseCheckoutsAsync`; uses `FileContentsOnlyFields` fast path when `HasDownloadMetadata` is true), internal `VersionSkipReason` and `DeltaProgressCoalescer`. |

### State-Changing Operations (`Src/HackPDM.Core/Ops/`, `7` files)

All mutating PDM workflows implement `IOp<TReq, TPlan, TOutcome, TRes>` and run through `OpRunner.RunAsync`:

| File | Public Types & Key Contracts |
|---|---|
| [`OpRunner.cs`](Src/HackPDM.Core/Ops/OpRunner.cs) | `IOp<TReq, TPlan, TOutcome, TRes>` (`PrepAsync`, `ExecuteAsync`, `FinishAsync`, `RollbackAsync`), `OpRunResult<TRes>(Completed, Value)`, `OpRunOptions`, `OpContext` (`Reporter`, `LocalFiles`, `OperationLock`, `Pause`, `Token`, `Log`, `WaitIfPausedAsync`), `OpRunner.RunAsync`. Enforces locking, pause/resume, cancellation linking, `LocalFileWatcher` suspension, and rollback uniformly. |
| [`OpCheckout.cs`](Src/HackPDM.Core/Ops/OpCheckout.cs) | `UnCheckoutSummary(ReleasedCount, KeptModifiedCount)`, `OpCheckout` (`CheckoutBatchSize = 500`, `HeavyEntryFields`, `CheckOutEntriesAsync`, `UnCheckOutEntriesAsync`) — batched `hp.version.checkout_entry` with parallel per-entry fallback and local read-only toggling. |
| [`OpCommit.cs`](Src/HackPDM.Core/Ops/OpCommit.cs) | `OpCommit` (`DirectorySegments`, `CreateDirectoriesAsync`) — parallel staging with shared `SwReferenceResolver`, single-open SolidWorks metadata (`SwFileReader.OpenStore`), chunked `hp.upload` spooling, combined `MultiCreateAsync` for relationships + properties, and atomic commit execution. |
| [`OpCommitStaging.cs`](Src/HackPDM.Core/Ops/OpCommitStaging.cs) | `OpCommitStaging` (`NewEntry`, `FindRemoteEntryAsync`, `StageEntryAsync`). |
| [`OpDownload.cs`](Src/HackPDM.Core/Ops/OpDownload.cs) | `OpDownload` (`MinThroughputBytesPerSecond`, `MaxAttempts = 3`, `GetAllEntriesAndDependenciesByEntriesAsync`, `GetVersionListAsync`, `GetLatestVersionsAsync`, `DownloadAdaptiveAsync`, `FilterVersionsToDownloadAsync`), `DownloadSummary` (`Failed`, `KeptLocalChanges`). |
| [`OpDownloadResume.cs`](Src/HackPDM.Core/Ops/OpDownloadResume.cs) | `DownloadResumeKind`, `DownloadResumeState`, `OpDownloadResume` (checkpoint persistence for interrupted downloads), internal `DownloadCheckpointTracker`. |
| [`OpDelete.cs`](Src/HackPDM.Core/Ops/OpDelete.cs) | `OpDelete` (`PermanentDeleteEntry`, `LogicalDeleteDirectoriesAsync`, `PermanentDeleteDirectoriesAsync`, `RestoreDirectoriesAsync`, `IsReleasedImmutabilityError`, `SetDeletedAsync`). |

---

## 3. Queries & Application Services

### Read-Side Queries (`Src/HackPDM.Core/Queries/`, `6` files)

| Contract / Type | File | Responsibility |
|---|---|---|
| `IQueryTree` / `QueryTree` | [`QueryTree.cs`](Src/HackPDM.Core/Queries/QueryTree.cs) | Shallow/lazy tree loading (`LoadRootLayerAsync`, `LoadChildrenLayerAsync`, `EnsurePathLoadedAsync`) via `HpDirectory.GetDirectSubdirectoriesAsync`, plus full-tree `LoadAsync`. |
| `IQueryEntryList` / `QueryEntryList` | [`QueryEntryList.cs`](Src/HackPDM.Core/Queries/QueryEntryList.cs) | `EntryLoadProgress(Phase, Completed, Total)`, `LoadAsync` (direct folder matching, `TryFastChecksum`, bounded `MaxCachedChecksums = 10_000` checksum cache), `RefreshRowAsync`. |
| `IQueryEntryDetails` / `QueryEntryDetails` | [`QueryEntryDetails.cs`](Src/HackPDM.Core/Queries/QueryEntryDetails.cs) | `GetHistoryAsync`, `GetParentsAsync`, `GetChildrenAsync`, `GetPropertiesAsync` (1-RPC dotted `related_browse`), `GetVersionInfoAsync` (narrowed `VersionInfoIncludedFields` / `HistoryIncludedFields` without binary blobs), `GetPreviewImageAsync`, `GetLocalPreviewImageAsync`, `UploadPreviewImageAsync`. |
| `IQuerySearch` / `QuerySearch` | [`QuerySearch.cs`](Src/HackPDM.Core/Queries/QuerySearch.cs) | `EntrySearchQuery`, `SearchAsync`, non-throwing `SearchWithStatusAsync` (`Result<List<SearchRow>>`), `GetSearchableProperties`, `TreeSegmentsBelowRoot`. |
| `QueryDependencies` *(internal)* | [`QueryDependencies.cs`](Src/HackPDM.Core/Queries/QueryDependencies.cs) | `BuildILikeOrDomain`, `FetchVersionsChunkedAsync`, `FetchVersionsMapAsync`, `ExpandWithDependenciesAsync`, `PopulateEntryCheckoutOwnershipAsync`, `SearchEntriesByIdChunksAsync`, `ShapeCheckoutOwnership`. |
| `SearchPolicy` | [`SearchPolicy.cs`](Src/HackPDM.Core/Queries/SearchPolicy.cs) | Pure search query validation and button eligibility rules (`TryParseMaxResults`, `ValidatePropertyFilter`, `BuildQuery`, `FormatSearchStatusText`, `HasSessionOrLookupsChanged`, `CanLocateSelected`, `CanCheckout`, `CanUndoCheckout`, `CanOpen`, `CanCheckoutSubmenu`). |

### Application Services (`Src/HackPDM.Core/Services/`, `14` files)

| Contract / Type | File | Responsibility |
|---|---|---|
| `AsyncDelay` | [`AsyncDelay.cs`](Src/HackPDM.Core/Services/AsyncDelay.cs) | `WaitAsync(milliseconds, token)` returning `bool` (non-throwing cancellation helper). |
| `IEntryFileService` / `EntryFileService` | [`EntryFileService.cs`](Src/HackPDM.Core/Services/EntryFileService.cs) | `EntryOpenMode`, `VersionMovePlan(From, To, ToTemp)`, `ResolveLocalDirectory`, `OpenEntriesAsync`, `OpenContainingFolders`, `OpenFolder`, `OpenFile`, `OpenLatestRemoteAsync`, `FindLocalFiles`, `DeleteFiles`, `CountFiles`, `DeleteDirectory`, `GetVersionAsync`, `HasConflictingLocalCopy`/`Async`, `DownloadVersionAsync`, `PlanMove`, `ExecuteMoveAsync`. |
| `FileManagerState` | [`FileManagerState.cs`](Src/HackPDM.Core/Services/FileManagerState.cs) | `GraphViewSnapshot`, `FileManagerRefresh`, session-scoped navigation/tree/cache/selection state across File Manager, Search, and Dependency Graph (`TreeLock`, `LocateRequested`, `PendingGraphRoots`, `MarkStale`). |
| `IOperationReporter` / `ShellLauncher` / `AsyncHelper` | [`IOperationReporter.cs`](Src/HackPDM.Core/Services/IOperationReporter.cs) | Operation progress, transfer byte counters, pause/cancel hooks, `NotifyAsync`; safe process/path launcher helpers (`HasControlChars`, `TryNormalizeLocalPath`); async utilities. |
| `ILocalFileWatcher` / `LocalFileWatcher` | [`LocalFileWatcher.cs`](Src/HackPDM.Core/Services/LocalFileWatcher.cs) | `LocalChangeKind`, `LocalFileChange(FullPath, Kind, IsDirectory)`, `LocalChangeBatcher(quiet)` — debounces local vault filesystem events and supports `Suspend()`. |
| `LoginSession` | [`LoginSession.cs`](Src/HackPDM.Core/Services/LoginSession.cs) | Session state & status-message buffer: `IsLoggedIn`, `VersionMismatchMessage`, `IsVersionMismatch`, `LastReadinessFingerprint`, `Account`, `LastErrors`, `MessageLogged`, `MessagesCleared`, `AddStatus`, `LogInfo`, `LogWarning`, `LogError`, `ClearMessages`, `LoggedInAs`. |
| `ObservableRingBuffer<T>` | [`ObservableRingBuffer.cs`](Src/HackPDM.Core/Services/ObservableRingBuffer.cs) | Fixed-capacity ring buffer with `Add`, `AddRange`, `Clear`, `Resize`, enumeration, and indexing. |
| `OperationPauseController` | [`OperationPauseController.cs`](Src/HackPDM.Core/Services/OperationPauseController.cs) | `OperationPauseState`, `WorkScope`, `EnterScope`, `EnterScopeAsync`, `WaitIfPausedAsync`, `RequestPause`, `Resume`, `ResetForCompletion`. |
| `IPdmOperationLock` / `PdmOperationLock` | [`PdmOperationLock.cs`](Src/HackPDM.Core/Services/PdmOperationLock.cs) | `OperationLockInfo`, `PdmOperationInProgressException`, exclusive async-flow-reentrant (`AsyncLocal`) lock serializing mutating PDM operations. |
| `IPdmWorkflowService` / `PdmWorkflowService` | [`PdmWorkflowService.cs`](Src/HackPDM.Core/Services/PdmWorkflowService.cs) | `VersionDownloadPlan`, `CheckoutPlan`, `ResumableDownloadChanged`, `OperationLock`, `HasActiveCommit`, `GetDirectoryEntryIdsAsync`, `GetLatestAsync`, `CheckoutAsync`, `CheckoutLatestAsync`, `UnCheckoutAsync`, `PlanCheckoutAsync`, `CommitAsync`, `CollectCommitFilesAsync`, `CollectFolderCommitFilesAsync`, `LogicalDeleteAsync`, `RestoreDeletedInDirectoryAsync`, `IsCurrentUserPdmAdminAsync`, `PermanentDeleteAsync` (with optional `forceReleased`), `LogicalDeleteDirectoriesAsync`, `PermanentDeleteDirectoriesAsync`, `RestoreDirectoriesAsync`, `PlanVersionDownloadAsync`, `DownloadVersionsAsync`, `GetResumableDownload`, `ResumeDownloadAsync`, `ClearResumableDownload`, `PrepareForShutdown`, `WaitActiveCommitCleanupAsync`. |
| `ProfileStatusPolicy` | [`ProfileStatusPolicy.cs`](Src/HackPDM.Core/Services/ProfileStatusPolicy.cs) | `StatusCounts(Error, Warning, Info)`, `MaxStatusMessages = 200`, `Increment`, `Decrement`, `AppendCapped`, `SyncCapped`, `MatchesFilters`, `FormatCountsText`, `ClassifyErrorCategory`, `FormatConnectionTarget`. |
| `ProfileStore` | [`ProfileStore.cs`](Src/HackPDM.Core/Services/ProfileStore.cs) | `SavedProfileData`, `Template`, `Current(includePassword)`, `Apply`, `ApplyAsync`, `ReadAsync`, `WriteAsync`. |
| `RowModels` | [`RowModels.cs`](Src/HackPDM.Core/Services/RowModels.cs) | `BasicStatusMessage`, `RowData`, `EntryRow`, `EntryRowKeys`, `EntryListResult`, `HistoryRow`, `ParentRow`, `ChildrenRow`, `PropertiesRow`, `VersionRow`, `SearchRow`, `SearchPropertiesRow`, `OperatorsRow`, `FileTypeRow`, `FileTypeEntryFilterRow`. |
| `SafeOpenPolicy` | [`SafeOpenPolicy.cs`](Src/HackPDM.Core/Services/SafeOpenPolicy.cs) | `IsBlockedExtension` (strips trailing spaces/dots), `IsCadExtension`, `IsInsideVaultOrTemp`, `HasDisallowedUnixExecuteBit` (exempts CAD extensions for CIFS/FAT mounts), `CanOpenFile`, `CanOpenFolder`. |

---

## 4. SolidWorks, Graph, Credentials, Configuration, Theming & Automation (`HackPDM.Core.*`)

### SolidWorks (`Src/HackPDM.Core/SolidWorks/` & `Format/`, `8` files)
- [`SwContracts.cs`](Src/HackPDM.Core/SolidWorks/SwContracts.cs) — `ResolutionTier`, `SwReferenceResolution`, `ISwDocumentReader` (`GetDependencies`, `GetProperties`, `GetPreviewPng`), `SwDocumentTypes` (`Of`, `IsSolidWorks`, `IsDrawing`, `IsSolidWorksExtension`), `SwDependencies` (`Reference`, `Of`).
- [`SwFileReader.cs`](Src/HackPDM.Core/SolidWorks/SwFileReader.cs) — cross-platform managed parser implementing `ISwDocumentReader`; `SwProperty`, static `GetPreviewPng(SwStreamStore)`, `GetReferences`, `ReadProperties`, `ConfigurationNames`, internal `OpenStore(fileName, noInterrupt)` for single-open extraction.
- [`SWDocMgr.cs`](Src/HackPDM.Core/SolidWorks/SWDocMgr.cs) — optional opt-in (`-p:EnableSwDocMgr=true` with a user-supplied `Src/HackPDM.Core/lib/SolidWorks.Interop.swdocumentmgr.dll`), runtime OS-guarded (`OperatingSystem.IsWindows()`) COM `SwDocumentMgr` wrapper; disabled by default (`HAS_SWDOCMGR` undefined).
- [`SwReferenceResolver.cs`](Src/HackPDM.Core/SolidWorks/SwReferenceResolver.cs) — `InvalidateIndex`, `Resolve`, `ResolveDetailed`, `Segments`, `FileName` against `PwaPaths.Vault`.
- [`SolidWorksUtil.cs`](Src/HackPDM.Core/SolidWorks/SolidWorksUtil.cs) — `DocMgr` selector and `Reset()`.
- [`Format/ConfigHeaderReader.cs`](Src/HackPDM.Core/SolidWorks/Format/ConfigHeaderReader.cs), [`OlePropertySet.cs`](Src/HackPDM.Core/SolidWorks/Format/OlePropertySet.cs) (`VarType`), [`SwStreamStore.cs`](Src/HackPDM.Core/SolidWorks/Format/SwStreamStore.cs) (`ContainerFormat`: `Unknown`, `Ole`, `Modern`; `DefaultInMemoryThresholdBytes = 4 MiB`, `DefaultMaxStreamDecodedBytes = 64 MiB`, `DefaultMaxTotalDecodedBytes = 128 MiB`, `MaxDeflateExpansionRatio = 1032`, `MaxOleDepth = 64`).

### Dependency Graph (`Src/HackPDM.Core/Graph/`, `11` files)
- [`DependencyGraph.cs`](Src/HackPDM.Core/Graph/DependencyGraph.cs) — `GraphDirection`, `GraphNode`, `GraphEdge`, `DependencyGraph`, `DependencyGraphLoader` (`LoadAsync` -> Odoo `hp.entry.dependency_graph`, `Parse`).
- [`GraphLayout.cs`](Src/HackPDM.Core/Graph/GraphLayout.cs) & [`GraphLayoutModels.cs`](Src/HackPDM.Core/Graph/GraphLayoutModels.cs) — `SizeFactor`, `BoxSize`, `Arrange`; `LayoutOptions`, `NodeBox`, `EdgeRoute`, `GraphLayoutResult`.
- [`GraphLayerAssigner.cs`](Src/HackPDM.Core/Graph/GraphLayerAssigner.cs), [`GraphCrossingMinimizer.cs`](Src/HackPDM.Core/Graph/GraphCrossingMinimizer.cs), [`GraphCoordinateAssigner.cs`](Src/HackPDM.Core/Graph/GraphCoordinateAssigner.cs), [`GraphEdgeRouter.cs`](Src/HackPDM.Core/Graph/GraphEdgeRouter.cs) (`EdgeChain`) — Sugiyama layered layout pipeline.
- [`GraphFilter.cs`](Src/HackPDM.Core/Graph/GraphFilter.cs) — `GraphLimits`, `FilteredGraph`, `Apply`, `Limit`, `PathsTo`.
- [`GraphTheme.cs`](Src/HackPDM.Core/Graph/GraphTheme.cs) — `HeaderStyle`, `LinkStyle`, `NodeKind`, `GraphPalette`, `GraphForm`, `GraphTheme`, `GraphThemes`.
- [`LinkPath.cs`](Src/HackPDM.Core/Graph/LinkPath.cs) (`ILinkPathSink`, `Write`) & [`LinkRaster.cs`](Src/HackPDM.Core/Graph/LinkRaster.cs) (`LinkRasterRequest`, `RasterBox`, `LinkRasterImage`, `PixelSize`, `Render` using pooled `ArrayPool<byte>` coverage buffers and bounding-box culling).

### Credentials (`Src/HackPDM.Core/Credentials/`, `4` files)
- [`ICredentialStore.cs`](Src/HackPDM.Core/Credentials/ICredentialStore.cs) — `StoredCredential(UserName, Password)`, `ICredentialStore` (`Name`, `Read`, `Write`, `Delete`).
- [`CrossPlatformCredentialManager.cs`](Src/HackPDM.Core/Credentials/CrossPlatformCredentialManager.cs) — `StoreVariable = "HACKPDM_CREDENTIAL_STORE"`, `StoreName`, `IsDegraded`, `DegradedWarning`, `ReadCredential`, `WriteCredential`, `DeleteCredential`; dispatches to `WindowsCredentialStore` (Win32 Credential Manager), [`MacKeychainStore.cs`](Src/HackPDM.Core/Credentials/MacKeychainStore.cs) (macOS `Security.framework`), or [`SecretServiceStore.cs`](Src/HackPDM.Core/Credentials/SecretServiceStore.cs) (Linux/FreeBSD `libsecret`). Fails closed to session-only memory store (`HACKPDM_CREDENTIAL_STORE=memory` or unavailable keychain) and migrates back when available. **Never writes credential files to disk.**

### Configuration & Theming (`Src/HackPDM.Core/Configuration/`, `10` files; `Src/HackPDM.Core/Theming/`, `3` files)
- [`AppSettings.cs`](Src/HackPDM.Core/Configuration/AppSettings.cs) — `ISettingsProvider` (`Get`, `Set`, `Contains`, `Remove`, `SetOrThrow`, `SetMany`, `SetManyOrThrow`, `TrySetMany`) and `JsonFileSettingsProvider`.
- [`AtomicFileStore.cs`](Src/HackPDM.Core/Configuration/AtomicFileStore.cs) — `EnsureDirectory`, `WriteAtomic`, `WriteAtomicAsync` (optional `UnixFileMode`), `TryDelete`, `TryBackUp`, `HasBackup`.
- [`ColorNames.cs`](Src/HackPDM.Core/Configuration/ColorNames.cs) — named color lookup helpers.
- [`DiagnosticsBundleExporter.cs`](Src/HackPDM.Core/Configuration/DiagnosticsBundleExporter.cs) — `DiagnosticsBundleOptions` (`DefaultMaxFileBytes = 25 MiB`, `DefaultMaxTotalBytes = 50 MiB`), `DiagnosticsBundleResult`, atomic secret-redacted ZIP export (includes `generalLoggingEnabled` in `summary.json`).
- [`HackDefaults.cs`](Src/HackPDM.Core/Configuration/HackDefaults.cs) — `AppDataPaths` (`HACKPDM_CONFIG_DIR`, `HACKPDM_DATA_DIR`, `Config`, `Data`) and `HackDefaults` (`PersistDownloadResume`, `GeneralLoggingEnabled` default `false`, `TelemetryPreference` default `LocalTelemetryPreference.FollowServer`).
- [`HackLogger.cs`](Src/HackPDM.Core/Configuration/HackLogger.cs) — `HackLogLevel`, `LogRedactor.Redact`, `HackLogger` (`Configure`, `ResetToDefaults`, `FlushAsync`, `SetTelemetrySink`, `IsGeneralLoggingEnabled`, `ApplyGeneralLoggingOptIn`, `Debug`, `Info`, `Warn`, `Error`, `Critical`, `WriteCrashDump`, `BuildDiagnosticSummary`). Defaults to `HackLogLevel.Error` (opt-in general logging disabled by default; `HACKPDM_LOG_LEVEL` overrides general logging level). `Error`, `Critical`, and `WriteCrashDump` are ALWAYS written locally and forwarded to `ITelemetrySink` (unless category/source is `"Telemetry"`).
- [`HackSettingsPolicy.cs`](Src/HackPDM.Core/Configuration/HackSettingsPolicy.cs) — `OverlapErrorMessage`, `IsValidDirectoryPath`, `NormalizeDirectoryPath`, `ArePathsOverlapping`, `ValidateFolders`, `HasVaultPathChanged`.
- [`SingleInstanceGuard.cs`](Src/HackPDM.Core/Configuration/SingleInstanceGuard.cs) — `LockFileName = "hackpdm.instance.lock"`, `AllowMultiInstanceEnvVar = "HACKPDM_ALLOW_MULTI_INSTANCE"`, `TryAcquire`.
- [`UiLockPolicy.cs`](Src/HackPDM.Core/Configuration/UiLockPolicy.cs) — `WindowLockPolicy`, `ShellShortcutKind`, `ShellFocusTarget`, `ClassifyWindow`, `IsNavRailItemEnabled`, `IsShortcutAllowed`, `IsMainHostInputAllowed`, `ShouldEvictFocus`, `ResolveLockedFocusTarget`, `ShouldActivateWindowOnStatusShow`, `FormatLockTooltip`.
- [`UiSettings.cs`](Src/HackPDM.Core/Configuration/UiSettings.cs) — `Vector4<T>`, `Vector4IntJsonConverter`, `ArgbColorJsonConverter`, `EntrySortDirection`, `WindowKind`, `FolderDockSide`, `DetailsDockPosition`, `PreviewDockPlacement`, `WorkspaceLayoutPreset`, `WindowPresetKeys`, `GroupByField`, `OdooEntryColumn`, `OdooEntryColumnID`, `OdooEntryColumns`, `ColorSettingsData`, `WindowConfigData`, `WindowSettingsData`, `WorkspaceLayoutSettings`, `TextSize`, `UiFontFamily`, `TypographyPreset`, `AccessibilitySettings`, `AppUiConfig`.
- [`MaterialRoles.cs`](Src/HackPDM.Core/Theming/MaterialRoles.cs) — `All`, `Names`, `IsRole`, `IsAppRole`, `ColorKey`, `BrushKey`, `Scheme`, `AppBrushes`, `FluentBrushes`.
- [`ThemePresets.cs`](Src/HackPDM.Core/Theming/ThemePresets.cs) — `PaletteName`, `FormName`, `AppPalette`, `AppForm`, `Palettes`, `Forms`, `Palette`, `Form`, `PanelStroke`, `AlternateRowTint`, `Contrast`, `HighContrastText`, `Blend`.
- [`ThemeSettings.cs`](Src/HackPDM.Core/Theming/ThemeSettings.cs) — `SafeEnumJsonConverter<TEnum>`, `INamedPreset<TEnum>`, `EnumPresets`, `AppThemeMode`, `ThemeSettings`, `ArgbColor`, `ThemeColorKey`, `ThemeColorCatalog`.

### Error Telemetry & Diagnostics Upload (`Src/HackPDM.Core/Telemetry/`, `7` files)
- [`TelemetryContracts.cs`](Src/HackPDM.Core/Telemetry/TelemetryContracts.cs) — `TelemetryMode` (`Off`, `CrashesOnly`, `Errors`), `LocalTelemetryPreference` (`FollowServer`, `CrashesOnly`, `Off`), `TelemetryEventLevel` (`Error`, `Critical`, `Crash`), `TelemetryEvent`, `TelemetryIngestResponse`, `DiagnosticsUploadProgress`, `DiagnosticsUploadResult`, `TelemetryRuntimeSnapshot`, `ITelemetrySink`, `ITelemetryTransport`, `IDiagnosticsBundleUploader`, `IErrorTelemetryService`.
- [`TelemetryPolicy.cs`](Src/HackPDM.Core/Telemetry/TelemetryPolicy.cs) — `TelemetryEnvVar = "HACKPDM_TELEMETRY"`, `ParseServerMode`, `IsEnvDisabled`, `ResolveEffectiveMode`, `ShouldCapture`, `ClampRetentionDays` (`1..3650`, default `60`), `ClampMaxBundleMb` (`1..200`, default `50`), `FormatPolicySummary`.
- [`TelemetrySanitizer.cs`](Src/HackPDM.Core/Telemetry/TelemetrySanitizer.cs) — redacts secrets, Windows/Unix user paths, and vault paths; enforces server field limits (`128 KiB` batch / `50` events); generates normalized 64-char SHA-256 fingerprints.
- [`TelemetryOutboxStore.cs`](Src/HackPDM.Core/Telemetry/TelemetryOutboxStore.cs) — crash-safe atomic disk outbox (`5 MiB` FIFO cap, `flushToDisk: true` for crash dumps, skips symlinks/reparse points, mode `0600` on Unix).
- [`OdooTelemetryTransport.cs`](Src/HackPDM.Core/Telemetry/OdooTelemetryTransport.cs) — `OdooTelemetryTransport` (`hp.error.group.ingest_batch`) and internal `OdooDiagnosticsBundleTransport` (`hp.diagnostics.bundle.bundle_begin` / `bundle_chunk` / `bundle_finish`).
- [`ErrorTelemetryService.cs`](Src/HackPDM.Core/Telemetry/ErrorTelemetryService.cs) — in-memory rollup deduplication, `"Telemetry"` category & `AsyncLocal` recursion guard, pre-login crash spooling (flushed or discarded on login per server policy), `IPdmOperationLock` deferral, exponential backoff, and owned `PeriodicTimer` background flush loop (zero `Task.Run`).
- [`DiagnosticsBundleUploader.cs`](Src/HackPDM.Core/Telemetry/DiagnosticsBundleUploader.cs) — exports redacted ZIP, verifies size cap & SHA-256, uploads in pooled `4 MiB` chunks with offset resync, retries once on `checksum_mismatch`, reports `DiagnosticsUploadProgress`.

### Headless Automation Engine (`Src/HackPDM.Core/Automation/`, `12` files)
- [`AutomationBridgeServer.cs`](Src/HackPDM.Core/Automation/AutomationBridgeServer.cs), [`AutomationCommand.cs`](Src/HackPDM.Core/Automation/AutomationCommand.cs) (`AutomationSensitiveAttribute`, `AutomationHints`, `AutomationCommandInfo`, `IAutomationCommand`, `DelegateAutomationCommand`, `AutomationContext`, `AutomationException`, `AutomationErrorCodes`, `AutomationResult`, `AutomationArgs`), [`AutomationDialogScope.cs`](Src/HackPDM.Core/Automation/AutomationDialogScope.cs) (`AutomationDialogMode`, `CapturedDialog`, `AutomationDialogScope`), [`AutomationEventHub.cs`](Src/HackPDM.Core/Automation/AutomationEventHub.cs) (`AutomationEvent`, `AutomationEventHub`), [`AutomationJson.cs`](Src/HackPDM.Core/Automation/AutomationJson.cs) (`AutomationJson`, `SnapshotLimits`), [`AutomationOptions.cs`](Src/HackPDM.Core/Automation/AutomationOptions.cs) (`AutomationOptions`, `IAutomationPlugin`, `AutomationPluginContext`, `AutomationPluginLoader`), [`AutomationPathGuard.cs`](Src/HackPDM.Core/Automation/AutomationPathGuard.cs), [`AutomationRegistry.cs`](Src/HackPDM.Core/Automation/AutomationRegistry.cs) (`AutomationPolicy`, `AutomationRegistry`), [`CoreAutomationCommands.cs`](Src/HackPDM.Core/Automation/CoreAutomationCommands.cs) (`OperationOutcome`, `CoreAutomationServices`, `CoreAutomationCommands`), [`CoreAutomationCommands.Vault.cs`](Src/HackPDM.Core/Automation/CoreAutomationCommands.Vault.cs), [`PngEncoder.cs`](Src/HackPDM.Core/Automation/PngEncoder.cs), [`SchemaBuilder.cs`](Src/HackPDM.Core/Automation/SchemaBuilder.cs).
- Full wire protocol, policy, and catalog of all **`89` commands** (`4` built-ins + `53` Core + `32` UI): see [docs/AUTOMATION.md](docs/AUTOMATION.md).

---

## 5. Pure Client Rules & Key UI Boundary Contracts (`Src/HackPDM/`)

All `22` pure-C# `*Rules.cs` modules are stateless, free of WinUI/Uno types, disk I/O, and ambient static reads (delegating shared rules to `HackPDM.Core` `*Policy` classes where cross-layer xUnit coverage is needed):

| Rules Module | Namespace | Key Types / Role |
|---|---|---|
| [`ViewModelRules.cs`](Src/HackPDM/Automation/ViewModelRules.cs) | `HackPDM.Automation` | Caches `ViewModel` metadata, prunes virtualizing/leaf subtrees, delegates secret redaction to `AutomationJson`. |
| [`EntrySelectionRules.cs`](Src/HackPDM/Controls/EntrySelectionRules.cs) | `HackPDM.Controls` | Entry selection helpers. |
| [`DialogRules.cs`](Src/HackPDM/Dialogs/DialogRules.cs) | `HackPDM.Dialogs` | `PanelToggleAction`, `PanelIntent`, `DetachCleanupAction`, `PanelTransitionState`. |
| [`ActionRules.cs`](Src/HackPDM/FileManager/ActionRules.cs) | `HackPDM.FileManager` | `PromptSpec` and file-manager action eligibility/prompt planning. |
| [`ColumnRules.cs`](Src/HackPDM/FileManager/ColumnRules.cs) | `HackPDM.FileManager` | `ResolvedColumnSpec` and entry-grid column resolution. |
| [`EntryListRules.cs`](Src/HackPDM/FileManager/EntryListRules.cs) | `HackPDM.FileManager` | `EntryLabelsSnapshot`, `PreparedEntriesPresentation`, `SafeComparableComparer`. |
| [`FolderBadgeRules.cs`](Src/HackPDM/FileManager/FolderBadgeRules.cs) | `HackPDM.FileManager` | Folder status badge derivation. |
| [`LayoutRules.cs`](Src/HackPDM/FileManager/LayoutRules.cs) | `HackPDM.FileManager` | Workspace dock/split layout preset calculations. |
| [`PathCopyRules.cs`](Src/HackPDM/FileManager/PathCopyRules.cs) | `HackPDM.FileManager` | Facade over `PathCopyPolicy` for relative/absolute path copying. |
| [`SelectionRules.cs`](Src/HackPDM/FileManager/SelectionRules.cs) | `HackPDM.FileManager` | `IndexRange` and multi-select range computation. |
| [`TreeRules.cs`](Src/HackPDM/FileManager/TreeRules.cs) | `HackPDM.FileManager` | `PlannedFolderOrigin`, `TreePlanNode`, lazy tree diff planning. |
| [`WatcherRules.cs`](Src/HackPDM/FileManager/WatcherRules.cs) | `HackPDM.FileManager` | `ClassifiedWatcherBatch` and watcher event classification. |
| [`GraphViewRules.cs`](Src/HackPDM/Graph/GraphViewRules.cs) | `HackPDM.Graph` | `GraphThemeTransitionKind`, `GraphThemeTransition`, `FocusNodePlan`. |
| [`ProfileStatusRules.cs`](Src/HackPDM/Login/ProfileStatusRules.cs) | `HackPDM.Login` | Facade over `ProfileStatusPolicy` for status message counting/filtering. |
| [`UpdateRules.cs`](Src/HackPDM/Login/UpdateRules.cs) | `HackPDM.Login` | Facade over `UpdateHandoffPolicy` (`ResolveServerUpdateInfo` `string` manifest+legacy overload, extension checks, prompt/error formatting). |
| [`SearchRules.cs`](Src/HackPDM/Search/SearchRules.cs) | `HackPDM.Search` | Facade over `SearchPolicy` for Search Vault UI. |
| [`HackSettingsRules.cs`](Src/HackPDM/Settings/HackSettingsRules.cs) | `HackPDM.Settings` | Facade over `HackSettingsPolicy` for folder path validation. |
| [`OdooFileTypeRules.cs`](Src/HackPDM/Settings/OdooFileTypeRules.cs) | `HackPDM.Settings` | `OdooSessionEpoch` and file-type manager state rules. |
| [`OdooSettingsRules.cs`](Src/HackPDM/Settings/OdooSettingsRules.cs) | `HackPDM.Settings` | Facade over `OdooSettingsPolicy` for endpoint/credential form logic. |
| [`ThemeRules.cs`](Src/HackPDM/Themes/ThemeRules.cs) | `HackPDM.Themes` | Theme palette/form resolution helpers. |
| [`UiLockRules.cs`](Src/HackPDM/Windowing/UiLockRules.cs) | `HackPDM.Windowing` | Facade over `UiLockPolicy` (`ClassifyWindow`, `IsNavRailItemEnabled`, `IsShortcutAllowed`, `IsMainHostInputAllowed`, `FormatLockTooltip`). |
| [`WindowPresetRules.cs`](Src/HackPDM/Windowing/WindowPresetRules.cs) | `HackPDM.Windowing` | `ResolvedWindowBounds`, `ResolvedPresetSpec`. |

Key client boundary types wired in `AppComposition`:
- `StatusWindowReporter` ([`Src/HackPDM/Status/StatusWindowReporter.cs`](Src/HackPDM/Status/StatusWindowReporter.cs)) — implements `IOperationReporter` and exposes `OperationScope`.
- `UiLockCoordinator` ([`Src/HackPDM/Windowing/UiLockCoordinator.cs`](Src/HackPDM/Windowing/UiLockCoordinator.cs)) — disables non-exempt secondary windows while `IPdmOperationLock` is held.
- `FolderTreeView` / `TreeData` / `TreeViewExtensions` / `DirectoryTreeBuilder` ([`Src/HackPDM/Controls/FolderTreeView.xaml.cs`](Src/HackPDM/Controls/FolderTreeView.xaml.cs), [`TreeData.cs`](Src/HackPDM/Controls/TreeData.cs)) — lazy `TreeView` with `BuildSlicedAsync`, `PopulateChildrenLayerAsync`, and wheel-burst coalescing.
- UI Automation host & commands ([`Src/HackPDM/Automation/`](Src/HackPDM/Automation/AutomationHost.cs)) — `AutomationHost`, `UiAutomationCommands`, `UiAutomationCommands.Workflows`, `UiInspector`, `UiThread`, `ViewModelAutomation` (documented in [docs/AUTOMATION.md](docs/AUTOMATION.md)).

---

## 6. Expected Odoo `hackpdm` Server Contract (`moonxbears/wyrmpdm-odoo`)

Module manifest (`addons/hackpdm/__manifest__.py` in `wyrmpdm-odoo`): `name: 'hackpdm'`, `version: '16.0.1.2.0'`, `license: 'LGPL-3'`, `depends: ['base']`, `post_init_hook` ensures the root `hp.directory` record (`{"name": "root"}`) exists at install time.

### 6.1 Base & Guard Models (`hp_guard.py`, `hp_common_model.py`, `res_users.py` in `wyrmpdm-odoo`)

- **`hp.domain.guard`** (`AbstractModel`) — inherited by all `hp.*` concrete models (via `hp.common.model`, or directly on `hp.upload` and `hp.settings`). Guards `_search`, `_read_group_raw`, and `_name_search` against unprivileged traversal (`check_domain`, `check_order_spec`, `check_read_group_args`, `check_field_path`).
  - Blocks non-admin traversal into `_FORBIDDEN_TRAVERSAL_MODELS` (`ir.config_parameter`, `ir.mail_server`, `ir.cron`, `ir.logging`, `ir.rule`, `ir.model.access`, `res.users.apikeys*`, `res.users.log`, `res.users.identitycheck`, `auth_totp.*`, `change.password.*`, `res.groups`, `res.partner`, `res.company`).
  - Restricts non-admin traversal into `res.users` to `_SAFE_RES_USERS_TRAVERSAL_FIELDS` (`id`, `name`, `display_name`, `active`), `ir.attachment` to `_SAFE_IR_ATTACHMENT_TRAVERSAL_FIELDS` (`id`, `name`, `display_name`, `checksum`, `file_size`, `mimetype`, `res_model`, `res_field`, `res_id`, `type`), and blocks `_SENSITIVE_MODEL_FIELDS` (`("hp.upload", "token")` and `ir.attachment` raw/datas/db_datas/store_fname/index_content/url/access_token fields).
  - Enforces Windows-compatible vault name validation (`check_name` / `name_problem`): rejects empty names, `.`/`..`, names > 255 chars, `<>:"/\|?*`, ASCII control chars `0x00–0x1F` / `0x7F`, trailing spaces/dots, and Windows reserved device stems (`CON`, `PRN`, `AUX`, `NUL`, `COM1–9`, `LPT1–9`).
- **`hp.admin.only`** (`AbstractModel`) — blocks non-admin `create`, `write`, and `unlink` in Python (`AccessError`) on catalog and release models (`hp.category`, `hp.category.property`, `hp.property`, `hp.type`, `hp.release`, `hp.release.version.rel`, `hp.release.review`).
- **`res.users`** (`ResUsersDomainGuard`, `_inherit = 'res.users'`) — blocks non-admin users from reading fields outside `("id", "name", "display_name", "active")` on any user other than `self.env.uid`, and validates domains/groupby/orderby/name searches.
- **`hp.common.model`** (`AbstractModel`, `_inherit = 'hp.domain.guard'`) — inherited by 15 of the 17 concrete `hp.*` models (all except `hp.upload` and `hp.settings`, which inherit `hp.domain.guard` directly). Adds `commit_id` (`Many2one('hp.pdm.commit')`), `smart_read(domain, ids, fields)`, `fast_read(ids, fields)`, and `related_browse(ids, field_name, fields)`.

### 6.2 Complete `hp.*` Model Inventory

All 17 concrete models expected on the Odoo server:

| Model | Purpose & Key Fields | Constraints, Indexes & Guards |
|---|---|---|
| `hp.directory` | Hierarchical vault folder (`_parent_store = True`, `_rec_name = 'complete_name'`, `_order = 'complete_name'`). Fields: `name`, `parent_path`, `complete_name`, `full_path`, `sandboxed`, `deleted`, `parent_id`, `default_cat`, `child_ids`, `entry_ids`. | SQL `child_name_uniq` + DB CI unique index `hp_directory_parent_name_ci_uniq`; `check_name` enforced; non-admins have ACL `R, C`; `create` requires active `parent_id` and `deleted=False` for non-admins; `logical_delete`/`permanent_delete`/`restore` RPCs handle subtree operations. |
| `hp.entry` | Logical file record. Fields: `name`, `directory_complete_name`, `windows_complete_name` (CI-indexed), `windows_complete_path`, `checkout_date`/`checkout_user`/`checkout_node`, `latest_date`, `deleted`, `is_checked_out`, `latest_file_size`, `latest_version_id`, `latest_release_id`, `dir_id`, `type_id`, `cat_id`, `version_ids`, `release_ids`, `version_property_ids`. | CI unique index `hp_entry_dir_name_ci_uniq`; `check_name` + `hp.entry.name.filter` regex check; enforces `restrict_types`; blocks `create` inside deleted dirs or already checked out; non-admin `write` enforces checkout holder ownership on `_HOLDER_ONLY_FIELDS`. |
| `hp.entry.name.filter` | Filename exclusion rules (`name_proto`, `name_regex`, `description`) evaluated on `hp.entry` create/rename/commit. | Admin-only CRUD via `ir.model.access.csv`. |
| `hp.version` | Immutable file revision (`name`, `checksum`, `file_ext`, `directory_complete_name`, `windows_complete_name`, `checkout_date`, `file_modify_stamp`, `file_size`, `preview_image` max 4 MiB PNG/JPEG/GIF/BMP/WebP, `file_contents`, `deleted`, `is_checked_out`, `is_checkout_version`, `is_latest_version`, `dir_id`, `entry_id`, `node_id`, `checkout_user`, `checkout_node`, `attachment_id`, `release_id`, `parent_ids`/`child_ids`, `version_property_ids`, `node_latest_ids`). | Composite indexes `hp_version_rel_parent_child_idx` / `hp_version_rel_child_parent_idx`; `create` locks target `hp.entry` (`FOR UPDATE` + MVCC touch), enforces caller checkout for `version >= 2`; `write` forbids `_IMMUTABLE_VERSION_FIELDS`; `unlink` admin-only. |
| `hp.version.property` | Per-version metadata value (`sw_config_name`, `text_value`, `number_value`, `yesno_value`, `date_value`, `prop_name`, `version_id`, `prop_id`, `entry_id`). | Admin-only `create`/`write` in Python (`AccessError`); commits create them with `sudo()` after verifying commit ownership and `restrict_properties`. |
| `hp.category` | Vault file categories (`name`, `cat_description`, `track_version`, `track_depends`). | Inherits `hp.admin.only`. |
| `hp.category.property` | Join model (`cat_id`, `prop_id`) linking categories to `hp.property`. | Inherits `hp.admin.only`. *(Server-only; no Core model class.)* |
| `hp.property` | Metadata property definitions (`name`, `prop_type`, `active`). | Inherits `hp.admin.only`. |
| `hp.type` | Allowed file extension/type definitions (`description`, `file_ext`, `type_regex`, `icon`, `cat_id`). | Inherits `hp.admin.only`. |
| `hp.node` | Client workstation identity (`name`, `node_latest_ids` M2M to `hp.version`). | Non-admins blocked from setting `node_latest_ids` on `create`. |
| `hp.settings` | Typed key-value configuration (`name` SQL-unique, `description`, `type` in `bool`/`int`/`char`/`float`/`date`, typed value fields). | Inherits `hp.domain.guard` directly; read-only for viewers/users; admin-only CRUD via ACL. |
| `hp.release` | Approved file release (`release_note`, `release_stamp`, `release_version_id`, `release_user_id`, `reviewer_user_id`, `entry_id`, `release_review_id`). | Inherits `hp.admin.only`. *(Server-only; no Core model class.)* |
| `hp.release.version.rel` | Release-to-version link (`release_id`, `release_version`, `release_user`). | Inherits `hp.admin.only`. *(Server-only; no Core model class.)* |
| `hp.release.review` | Release review workflow (`review_stamp`, `review_release_version_id`, `review_user_id`, `review_deadline`, `release_note`, `reviewed`, `accepted`, `release_reviewed`, `release_user_id`, `release_id`, `release_date`, `review_note`, `entry_id`). | Inherits `hp.admin.only`; `reviewer_decision()` creates `hp.release` and updates `version.release_id`. *(Server-only; no Core model class.)* |
| `hp.upload` | Server-side chunked file upload spool (`size`, `checksum`, `received`, `state` in `open`/`done`/`used`, `token` admin-only). | Inherits `hp.domain.guard` directly; viewer has NO access; user `ir.rule` limits to own `create_uid`; must use `upload_begin`/`upload_chunk`/`upload_finish`. |
| `hp.record.staged` | `TransientModel` staging commit items (`committing_id`, `target_model`, `target_id`, `payload` Json). | `_STAGEABLE = {"hp.directory", "hp.entry", "hp.version", "hp.version.property", "hp.version.relationship"}`; enforces own-commit ownership. |
| `hp.pdm.commit` | Atomic commit header (`name`, `committed_at`, `commit_finished_at`, `committed`, `errored`, `message_exception`, `commit_summary`, `node_by`, `staged_ids`). | `ir.rule` limits non-admins to own commits; enforces ownership on `write`/`start_commit`/`clear_commit`. |

### 6.3 Custom RPC Methods

| Model | Method & Signature | Arguments & Semantics | Return Value / Errors |
|---|---|---|---|
| `hp.common.model` | `smart_read(domain, ids, fields)` | `domain`: Odoo domain or `None`/`False`; `ids`: `list[int]` or `None`/`False`; `fields`: `list[str]` (supports dotted paths). | `list[dict]` with `"id"` + requested fields (`[]` if neither `domain` nor `ids`); raises `UserError` / `AccessError`. |
| `hp.common.model` | `fast_read(ids, fields)` | `ids`: `list[int]`; `fields`: `list[str]` (unknown fields ignored). | `dict[str, dict]` mapping `"<id>" -> {field: val}` (`{}` if empty). |
| `hp.common.model` | `related_browse(ids, field_name, fields)` | `ids`: `list[int]`; `field_name`: relational field or dotted path (e.g. `"version_ids.version_property_ids"`); `fields`: `list[str]`. | `list[dict]` (`read()` dicts of unique related records). |
| `hp.directory` | `get_children_directories_by_id(value, withEntries)` | `value`: positive folder `int` id; `withEntries`: `bool`. Single `_parent_store` `child_of` search assembled in memory; excludes deleted dirs/entries. | Nested `{"id", "name", "directories": {name: <subtree>}, "entries": {name: info}}` (`{}` if missing/deleted). *(Shallow client browsing queries `search_read` on `parent_id` via `HpDirectory.GetDirectSubdirectoriesAsync`.)* |
| `hp.directory` | `get_entries(value)` | `value`: `[directory_id (int), show_deleted (bool)]`. | `dict[str, dict]` keyed by filename (`id`, `type`, `checkout`, `category`, `fullname`, `size`, `latest`, `release`, `latest_checksum`, `latest_date`, `deleted`). |
| `hp.directory` | `get_all_entry_ids(value, withDeleted=False, withSubEntries=True)` | `value`: `hp.directory` id (`0`/`False`/`None` -> `[]`). Recursive SQL CTE over `parent_id`. | `list[int]` of matching `hp.entry` IDs. |
| `hp.directory` | `last_available_directory(paths)` | `paths`: `list[str]` (or `[[str, ...]]`); first segment normalized to `"root"`. | `{"index": int, "dir_id": int, "known": list[int]}`. Raises `UserError` if root missing/empty path. |
| `hp.directory` | `logical_delete(dir_ids)` | `dir_ids`: `list[int]`. Soft-deletes directories and all active subtree directories and entries in one transaction. | `{"deleted_dir_ids": list[int], "deleted_entry_ids": list[int]}` (or `bool`). |
| `hp.directory` | `permanent_delete(dir_ids, force_released=False)` | **PDM Admin only**. Permanently deletes directories and all subtree entries/versions/releases. | `{"deleted_dir_ids": list[int], "deleted_entry_ids": list[int]}` (or `bool`). |
| `hp.directory` | `restore(dir_ids, recursive=True)` | `dir_ids`: `list[int]`; `recursive`: `bool`. Restores deleted directories (and optionally descendants). | `{"restored_dir_ids": list[int]}` (or `list[int]` / `bool`). |
| `hp.entry` | `permanent_delete(entry_ids, force_released=False)` | `entry_ids`: `int` or `list[int]`; optional `force_released` (`bool`). **PDM Admin only**. Cascades through releases, reviews, properties, versions, and entries. | `bool` (`True`). |
| `hp.entry` | `dependency_graph(entry_ids, direction="children", max_depth=50, max_nodes=2000)` | `direction`: `"children"` \| `"parents"` \| `"both"`; `max_depth` (`<= 50`); `max_nodes` (`<= 2000`). Level-interleaved BFS over latest version `hp_version_relationship`; nodes include `"deleted": bool`. | `{"roots": list[int], "nodes": list[dict], "edges": list[list[int]], "truncated": bool}`. |
| `hp.version` | `get_recursive_dependency_versions(version_ids)` | `version_ids`: `int` or `list[int]`. Traverses `hp_version_relationship` recursively (ignoring deleted child entries). | `list[int]` of starting + transitive dependency `hp.version` IDs. |
| `hp.version` | `get_recursive_dependency_entries(version_ids, node_id=False, update=False)` | `version_ids`: `int` or `list[int]`; `update=True` raises `UserError`. | `list[int]` of distinct `hp.entry` IDs across the closure. |
| `hp.version` | `get_recursive_dependency_entries_by_entries(entry_ids)` | `entry_ids`: `int` or `list[int]`. Resolves latest `MAX(id)` version per entry and expands dependencies in one SQL CTE. | `list[int]` of input + dependency `hp.entry` IDs. |
| `hp.version` | `read_contents(version_id, offset=0, length=None)` | `version_id`: `int`; `offset`: byte offset (`>= 0`); `length`: chunk size capped at `MAX_CHUNK_BYTES` (`8 MiB`). | `{"data": base64_str, "size": int, "checksum": sha1_str}`. |
| `hp.version` | `checkout_entry(version_id, node)` | `version_id`: `int` or `list[int]` (batched checkout); `node`: `hp.node` id (`int`) or name (`str`). Writes checkout fields onto each entry's `latest_version_id`. | `True`; raises `UserError` if missing, deleted, or checked out to another user. |
| `hp.version` | `cleanup_filestore()` | **PDM Admin only**. Deletes orphan `ir.attachment` rows on `hp.version`, stale `hp.upload` rows (`UPLOAD_LIFETIME = 1 day`), orphan spool files, and triggers `_gc_file_store()`. | `{"orphan_attachments_removed": int, "uploads_removed": int, "orphan_spools_removed": int}`. |
| `hp.upload` | `upload_begin(size, checksum)` | `size`: `0 .. 2^31-1`; `checksum`: required 40-char hex SHA-1. Creates spool file `<filestore>/hackpdm_uploads/<id>-<token>`. | `{"id": int, "chunk_size": int}` (`8 MiB`), `state='open'`. |
| `hp.upload` | `upload_chunk(upload_id, offset, data)` | `upload_id`: `int`; `offset`: `>= 0` (returns current `received` if out of sync); `data`: base64 string (max decoded `8 MiB`). Owner-only. | `int` (current/updated `received` byte count). |
| `hp.upload` | `upload_finish(upload_id)` | `upload_id`: `int`. Verifies `received == size` and SHA-1 match; resets `received = 0` and returns `False` on mismatch; sets `state = 'done'` on match. Owner-only. | `bool` (`True` on match, `False` on mismatch). |
| `hp.error.group` | `ingest_batch(events, node_name=False)` | `events`: `1..50` sanitized dicts (`<= 128 KiB` total JSON) with `fingerprint` (64-hex SHA-256), `level` (`"error"` \| `"critical"` \| `"crash"`), `category`, `client_version`, optional `exception_type`, `message`, `stack_trace`, `count` (`1..10000`), `first_seen_utc`, `last_seen_utc`, `correlation_id`, `rid`, `os_description`, `runtime_description`, `context`. Viewer+ RPC; admin-only ORM CRUD. | `{"accepted": int, "dropped": int, "disabled": bool, "rate_limited": bool, "mode": str, "group_ids": list[int]}`. |
| `hp.diagnostics.bundle` | `bundle_begin(size, sha256, filename, node_name=False, client_version=False, rid=False, os_description=False, notes=False, error_group_fingerprint=False)` | Viewer+ RPC gated by `client_diagnostics_upload_enabled`, `telemetry_max_bundle_mb`, 64-hex `sha256`, `.zip` suffix, and hourly rate limit. | `{"id": int, "chunk_size": 4194304}`. |
| `hp.diagnostics.bundle` | `bundle_chunk(bundle_id, offset, data)` | Owner-only while `state == "uploading"`; idempotent offset resync; max `4 MiB` decoded base64 chunk. | `int` (`received` byte count). |
| `hp.diagnostics.bundle` | `bundle_finish(bundle_id)` | Verifies `received == size`, streaming SHA-256, and ZIP magic bytes; attaches to filestore `ir.attachment`. | `{"ok": True, "id": int, "state": "stored", "size": int, "sha256": str}` or `{"ok": False, "id": int, "reason": "checksum_mismatch"}`. |
| `hp.pdm.commit` | `start_commit(commit_ids)` | `commit_ids`: `int` or `list[int]`. Processes `staged_ids` in fixed `model_order` inside a savepoint, marks `committed=True` or `errored=True` + `message_exception`, clears staged rows. Re-raises PG `40001`/`40P01`/`55P03`. | `list[dict]` (`records.read(_COMMIT_READ_FIELDS)`). |
| `hp.pdm.commit` | `clear_commit(rec_id)` | `rec_id`: `int` or `list[int]`. Discards staged rows and resets uncommitted commit state. Owner-only. | `bool` (`True`). |
| `hp.release.review` | `reviewer_decision(review_id, accepted, note=None)` | **PDM Admin only**. On `accepted=True`, creates `hp.release`, links `version.release_id`, and finalizes the review. | `{"review_id": int, "reviewed": bool, "accepted": bool, "release_id": int \| False}`. |
| `hp.settings` | `get_bool(name, default=False)` | `name`: non-empty setting key (`str`); `default`: `bool`. | `bool`. |

---

## 7. Security Model: Groups, ACLs & Record Rules (`wyrmpdm-odoo`)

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

## 8. Staged Upload & Chunked Transfer Flow

### Upload & Atomic Commit (`OpCommit` / `OpCommitStaging` -> `hp.upload` -> `hp.record.staged` -> `hp.pdm.commit`)
1. **Spool decision (`ContentTransfer.cs`)**: When `size > InlineLimitBytes` (`4 MiB`), the client rents pooled `ArrayPool<byte>` buffers and streams `ReadOnlyMemory<byte>` slices via `hp.upload` in `4 MiB` chunks (`ContentTransfer.DefaultChunkBytes`, server ceiling `MAX_CHUNK_BYTES = 8 MiB`); smaller payloads (`<= 4 MiB`) can be staged inline. `hp.upload` writes sequential chunks to `data_dir/filestore/<db>/hackpdm_uploads/<id>-<token>`.
2. **Spool lifecycle**:
   - `upload_begin(size, checksum)` -> `{"id": upload_id, "chunk_size": 8388608}` (`state = 'open'`).
   - `upload_chunk(upload_id, offset, base64_data)` -> appends at `offset == received` (returns current `received` for resync if out of sync).
   - `upload_finish(upload_id)` -> verifies `received == size` and SHA-1 match (`state = 'done'`, or resets `received = 0` and returns `False` for client resend up to 2 rounds).
3. **Commit staging (`OpCommitStaging`)**: Client creates `hp.pdm.commit` (`{"name": ..., "node_by": node_id}`) and stages `hp.record.staged` rows (`target_model` in `_STAGEABLE`, JSON `payload` referencing `upload_id` for spooled `hp.version` payloads; relationships and properties are combined into a single `MultiCreateAsync` batch).
4. **Atomic execution (`HpPDMCommit.ServerCommit`)**: Client invokes `hp.pdm.commit.start_commit([commit_id])` (with idempotent outcome polling on `IsTransportUnknown`). Server runs within a savepoint in dependency order:
   1. `hp.directory` (case-insensitive collision checks + root/parent validation)
   2. `hp.entry` (active directory checks, `name.filter`, `restrict_types`, duplicate check)
   3. `hp.version` (`hp.entry` `FOR UPDATE` lock + MVCC touch, caller checkout check for `version >= 2`, attaches verified `hp.upload` spool via `_attach_to()` and marks `state = 'used'`)
   4. `hp.version.property` (created with `sudo()` tied to versions created in this commit, honoring `restrict_properties`)
   5. `hp.version.relationship` (links `parent_ids`/`child_ids` using `windows_complete_name` exact match or same-directory/filename fallback)
5. **Cleanup**: Used spools are unlinked in `cr.postcommit`; stale/unused uploads expire after `UPLOAD_LIFETIME = 1 day` via `ir_cron_hp_upload_gc` (`hp.upload._gc_uploads()`, daily, `FOR UPDATE SKIP LOCKED`) or admin call to `hp.version.cleanup_filestore()`.

### Download Flow (`OpDownload` / `VersionFileService` -> `hp.version.read_contents`)
- Inline files batch through `Repository<HpVersion>.ReadAsync` (using `FileContentsOnlyFields` when `HasDownloadMetadata` is already present), while large files stream via `hp.version.read_contents(version_id, offset, length)` (`TransferThrottle` adaptive sizing, server ceiling `8 MiB`), verifying SHA-1 checksums and persisting checkpoints via `OpDownloadResume` (`DownloadCheckpointTracker`).

---

## 9. Client Release, Update & Server Settings (`hp.settings`)

Evaluated on login (`ClientUpdate.cs` / `UpdateHandoffPolicy.cs` / `UpdateRules.cs` / `HackUpdater.cs`) and updated by CI ([`.github/workflows/release.yml`](.github/workflows/release.yml), [`.github/workflows/rollout-update.yml`](.github/workflows/rollout-update.yml)) via `deploy/publish_client_release.py` from `moonxbears/wyrmpdm-odoo`:

| `hp.settings` Key | Type | Client Constant / Default | Purpose |
|---|---|---|---|
| `restrict_properties` | `bool` | `PdmConstants.RestrictPropKey` (default `true`) | Restricts version properties to predefined active `hp.property` keys. |
| `restrict_types` | `bool` | `PdmConstants.RestrictTypesKey` (default `true`) | Enforces `hp.type` matching when creating or renaming `hp.entry` records. |
| `enforce_sandbox_isolation` | `bool` | `PdmConstants.EnforceSandboxIsolationKey` (default `true`) | Enforces sandbox directory isolation during SolidWorks dependency scanning (`HackResult.SandboxedDependency`). |
| `client_telemetry_mode` | `char` | `PdmConstants.ClientTelemetryModeKey` (default `"off"`) | Server-side telemetry policy: `"off"`, `"crashes_only"`, or `"errors"`. |
| `client_diagnostics_upload_enabled` | `bool` | `PdmConstants.ClientDiagnosticsUploadEnabledKey` (default `false`) | Enables viewer+ chunked diagnostics bundle uploads via `hp.diagnostics.bundle`. |
| `telemetry_retention_days` | `int` | `PdmConstants.TelemetryRetentionDaysKey` (default `60`, clamped `1..3650`) | Retention window for server telemetry groups/events/bundles. |
| `telemetry_max_bundle_mb` | `int` | `PdmConstants.TelemetryMaxBundleMbKey` (default `50`, clamped `1..200`) | Maximum allowed diagnostics bundle upload size in MiB. |
| `protocol_version` | `char` | `PdmConstants.ProtocolVersionKey` (`SupportedProtocolVersion = 1`) | Optional server-advertised protocol version checked by `ClientUpdate.CheckProtocolVersion`. |
| `swdocmgr_key` | `char` | `PdmConstants.SwKeyName` | Optional SolidWorks Document Manager license key for Windows COM `SwDocMgr`. |
| `max_batch_size` / `max_concurrency` | `int` | `OdooLookupCache` (`50` / `2` defaults) | Optional download batch size and concurrency hints. |
| `client_releases_json` | `char` | `PdmConstants.ClientReleasesJsonKey` (`SupportedManifestSchema = 1`, `DefaultEdition = "lite"`) | Preferred multi-platform Schema-1 JSON manifest: `{"schema": 1, "required_version": "...", "release_notes_url": "...", "editions": {"lite": {"latest_version": "...", "release_notes_url": "...", "packages": {"<rid>": {"url": "...", "sha256": "..."}}}}}` covering `win-x64`, `linux-x64`, `osx-arm64`, and `osx-x64`. |
| `client_version` | `char` | `PdmConstants.ClientVersionKey` | Scalar override for the allowed client semver range (`ClientUpdate.ResolveRequiredVersion` prefers `client_version` and falls back to `client_releases_json.required_version`). |
| `client_latest_version` | `char` | `PdmConstants.ClientLatestVersionKey` | Scalar latest-version fallback when `client_releases_json` has no matching edition/RID package. |
| `client_download_url` | `char` | `PdmConstants.ClientDownloadUrlKey` | Scalar installer URL fallback. **HTTPS is required** (`http://`, `file://`, and other schemes are refused); UNC share paths are permitted only when `HACKPDM_ALLOW_UNC_UPDATES=1`/`true` (or `allowUncUpdates: true`). |
| `client_download_sha256` | `char` | `PdmConstants.ClientDownloadSha256Key` | Scalar 64-char hex SHA-256 digest verified by streaming hash check (`MaxInstallerBytes = 512 MiB`, `MaxRedirects = 5`, `IsSafeInstallerFileName`) before launching any installer. |

`ClientUpdate.CheckGitHubLatestReleaseAsync` provides an allowlisted GitHub Releases fallback (`api.github.com`, `github.com`, `objects.githubusercontent.com` / `.githubusercontent.com`, `MaxMetadataBytes = 2 MiB`, `MaxChecksumBytes = 4 KiB`).

---

## 10. Error, Concurrency & Retry Behavior

- **Odoo exceptions**:
  - `AccessError` — returned over JSON-RPC when RBAC (`ir.model.access.csv`), `ir.rule`, `hp.domain.guard` checks, `hp.admin.only` / admin-only RPC guards (`permanent_delete`, `cleanup_filestore`, `reviewer_decision`), or `hp.version.property` write protections fail.
  - `ValidationError` / `UserError` — returned for invalid IDs, illegal filenames (`check_name`), disallowed extensions (`restrict_types`), name filter matches, checkout conflicts, immutable `hp.version` field edits, or incomplete upload finishes.
- **PostgreSQL concurrency / lock errors**:
  - `hp.version.create` and `hp.pdm.commit.start_commit` re-raise `psycopg2.OperationalError` codes `40001` (`serialization_failure`), `40P01` (`deadlock_detected`), and `55P03` (`lock_not_available`) instead of swallowing them into `commit.errored`, allowing Odoo's worker transaction loop to retry cleanly.
- **Commit failure recording & idempotent recovery**:
  - Business/validation errors inside `hp.pdm.commit.start_commit` roll back to the savepoint, mark `committed = False`, `errored = True`, `commit_finished_at = now()`, `message_exception = <error>`, clear staged rows, and return the updated commit dict.
  - If `start_commit` fails with `RpcFailureKind.TransportUnknown`, `HpPDMCommit.ServerCommit` polls the commit record (`ResolveAfterFailedStartAsync`, delays `2 s`, `5 s`, `10 s`) before surfacing an error.
- **Client transport retries ([`OdooRpc.cs`](Src/HackPDM.Core/Odoo/OdooRpc.cs))**:
  - Automatically retries transient network/HTTP errors (`TaskCanceledException`, `HttpIOException`, `IOException`, HTTP `408`/`502`/`503`/`504`, or null status) up to 3 attempts (`250 ms`, `750 ms` backoff) on `common.version` and the `17` `IdempotentObjectMethods`: `search`, `search_read`, `read`, `search_count`, `smart_read`, `related_browse`, `get_entries`, `get_all_entry_ids`, `get_children_directories_by_id`, `get_recursive_dependency_versions`, `get_recursive_dependency_entries`, `get_recursive_dependency_entries_by_entries`, `dependency_graph`, `read_contents`, `upload_chunk`, `bundle_chunk`, `has_group`.
