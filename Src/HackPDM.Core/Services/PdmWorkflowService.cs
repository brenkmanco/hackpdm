using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Ops;
using HackPDM.Core.Pdm;
using HackPDM.Core.Queries;

namespace HackPDM.Core.Services;

public sealed record VersionDownloadPlan( HpVersion Version, bool IsLatest, IReadOnlyList<int> VersionIds );

public sealed record CheckoutPlan(
	IReadOnlyList<int> SelectedEntryIds,
	IReadOnlyList<int> DependencyEntryIds,
	IReadOnlyList<string> ModifiedLocalPaths );

/// <summary>Orchestrates core PDM workflows (get latest, checkout, commit, delete, restore, historical versions).</summary>
public interface IPdmWorkflowService
{
	event Action? ResumableDownloadChanged;
	IPdmOperationLock OperationLock => PdmOperationLock.NoOp;
	bool HasActiveCommit { get; }
	Task<IReadOnlyList<int>> GetDirectoryEntryIdsAsync(
		int directoryId, bool withSubdirectories, bool withDeleted = false, CancellationToken token = default );
	Task GetLatestAsync( IReadOnlyList<int> entryIds );
	Task GetLatestAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => GetLatestAsync( entryIds ).WaitAsync( token );
	Task CheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken token );
	Task CheckoutAsync( IReadOnlyList<int> entryIds, bool includeDependencies = false, CancellationToken token = default );
	Task CheckoutLatestAsync( IReadOnlyList<int> entryIds );
	Task CheckoutLatestAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> CheckoutLatestAsync( entryIds ).WaitAsync( token );
	Task CheckoutLatestAsync( IReadOnlyList<int> entryIds, bool includeDependencies, CancellationToken token = default )
		=> CheckoutLatestAsync( entryIds, token );
	Task UnCheckoutAsync( IReadOnlyList<int> entryIds );
	Task UnCheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> UnCheckoutAsync( entryIds ).WaitAsync( token );
	Task UnCheckoutAsync(
		IReadOnlyList<int> entryIds, bool includeDependencies, bool revertLocalChanges = false,
		CancellationToken token = default ) => UnCheckoutAsync( entryIds, token );
	Task<CheckoutPlan> PlanCheckoutAsync(
		IReadOnlyList<int> entryIds, bool checkout, bool includeDependencies = false, CancellationToken token = default )
		=> Task.FromResult( new CheckoutPlan( entryIds, [], [] ) );
	Task CommitAsync( IEnumerable<HackFile> hackFiles, CancellationToken token = default );
	Task<HashSet<HackFile>> CollectCommitFilesAsync( IEnumerable<EntryRow> entries, CancellationToken token = default );
	Task<List<HackFile>> CollectFolderCommitFilesAsync( string folderPath, CancellationToken token = default );
	Task LogicalDeleteAsync( IReadOnlyList<int> entryIds );
	Task LogicalDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> LogicalDeleteAsync( entryIds ).WaitAsync( token );
	Task RestoreDeletedInDirectoryAsync(
		int directoryId, bool withSubdirectories = false, CancellationToken token = default );
	Task<bool> IsCurrentUserPdmAdminAsync( CancellationToken token = default );
	Task<bool> PermanentDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken token = default );
	Task<bool> PermanentDeleteAsync(
		IReadOnlyList<int> entryIds, bool forceReleased, CancellationToken token = default )
		=> this.PermanentDeleteAsync( entryIds, token );
	Task<Result<DirectoryDeleteResult>> LogicalDeleteDirectoriesAsync(
		IReadOnlyList<int> directoryIds, CancellationToken token = default )
		=> Task.FromResult( Result<DirectoryDeleteResult>.Success( DirectoryDeleteResult.Empty ) );
	Task<Result<DirectoryDeleteResult>> PermanentDeleteDirectoriesAsync(
		IReadOnlyList<int> directoryIds, bool forceReleased = false, CancellationToken token = default )
		=> Task.FromResult( Result<DirectoryDeleteResult>.Success( DirectoryDeleteResult.Empty ) );
	Task<Result<IReadOnlyList<int>>> RestoreDirectoriesAsync(
		IReadOnlyList<int> directoryIds, bool recursive = true, CancellationToken token = default )
		=> Task.FromResult( Result<IReadOnlyList<int>>.Success( [] ) );
	Task<VersionDownloadPlan?> PlanVersionDownloadAsync( int versionId, CancellationToken token = default );
	Task<IReadOnlyList<int>> DownloadVersionsAsync( IReadOnlyList<int> versionIds, CancellationToken token = default );
	DownloadResumeState? GetResumableDownload();
	Task<bool> ResumeDownloadAsync( CancellationToken token = default );
	void ClearResumableDownload();
	bool PrepareForShutdown();
	Task WaitActiveCommitCleanupAsync( TimeSpan timeout );
}

public sealed class PdmWorkflowService(
	IOperationReporter reporter,
	ILocalFileWatcher? localFiles = null,
	OpDownloadResume? resumeStore = null,
	IPdmOperationLock? operationLock = null ) : IPdmWorkflowService
{
	private readonly OpDownloadResume _resumeStore = resumeStore ?? OpDownloadResume.Default;
	private readonly IPdmOperationLock _operationLock = operationLock ?? new PdmOperationLock();
	private readonly Lock _stateGate = new();
	private DownloadCheckpointTracker? _activeDownloadCheckpoint;
	private bool _shutdownPreservingDownload;
	private int _activeCommitCount;
	private Task? _activeCommitTask;

	public event Action? ResumableDownloadChanged;

	public IPdmOperationLock OperationLock => _operationLock;
	public bool HasActiveCommit => Volatile.Read( ref _activeCommitCount ) > 0;

	public static DownloadResumeState? GetStoredResumableDownload( OpDownloadResume? store = null )
		=> OpDownloadResume.GetStoredForCurrentAccount( store );

	public DownloadResumeState? GetResumableDownload() => GetStoredResumableDownload( _resumeStore );

	public void ClearResumableDownload()
	{
		using IDisposable operationLease = _operationLock.AcquireOrThrow( "Clear Saved Download" );
		DownloadCheckpointTracker? active;
		lock( _stateGate )
			active = _activeDownloadCheckpoint;
		active?.Clear();
		_resumeStore.Clear();
		ResumableDownloadChanged?.Invoke();
	}

	public bool PrepareForShutdown()
	{
		bool persist = HackDefaults.Instance?.PersistDownloadResume ?? true;
		DownloadCheckpointTracker? active;
		lock( _stateGate )
		{
			active = _activeDownloadCheckpoint;
			if( active is not null && persist )
				_shutdownPreservingDownload = true;
		}
		if( active is not null )
		{
			if( persist )
				active.FlushSync();
			else
				active.Clear();
		}
		return HasActiveCommit;
	}

	public async Task WaitActiveCommitCleanupAsync( TimeSpan timeout )
	{
		Task? task;
		lock( this._stateGate )
			task = this._activeCommitTask;
		if( task is null || task.IsCompleted )
			return;
		try {
			await task.WaitAsync( timeout ).ConfigureAwait( false );
		} catch( TimeoutException ex ) {
			HackLogger.Warn(
				nameof( PdmWorkflowService ),
				$"Timed out waiting for active commit cleanup after {timeout.TotalMilliseconds:F0}ms: {ex.Message}",
				ex );
		} catch( OperationCanceledException ) {
			// Active commit wait was cancelled.
		} catch( Exception ex ) {
			HackLogger.Warn( nameof( PdmWorkflowService ), $"Active commit cleanup failed: {ex.Message}", ex );
		}
	}

	public async Task<IReadOnlyList<int>> GetDirectoryEntryIdsAsync(
		int directoryId, bool withSubdirectories, bool withDeleted = false, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		Result<IReadOnlyList<int>> ids = await HpDirectory
			.GetDirectoryEntryIDsAsync( directoryId, withSubdirectories, withDeleted, token ).ConfigureAwait( false );
		if( !ids.Ok )
			reporter.Log( StatusMessage.ERROR, $"Could not list the directory's entries: {ids.Error}" );
		return ids.ValueOr( [] );
	}

	public async Task<bool> IsCurrentUserPdmAdminAsync( CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		Result<bool> res = await OdooRpc.ExecuteAsync<bool>(
			"res.users", "has_group", [ "hackpdm.group_pdm_admin" ], token: token ).ConfigureAwait( false );
		return res.ValueOr( false );
	}

	public Task LogicalDeleteAsync( IReadOnlyList<int> entryIds ) => LogicalDeleteAsync( entryIds, CancellationToken.None );

	public Task LogicalDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken externalToken )
	{
		externalToken.ThrowIfCancellationRequested();
		return HasItemsOrThrowIfLocked( entryIds, "Delete" )
			? OpRunner.RunFuncAsync( ctx => OpDelete.SetDeletedByIdsAsync( entryIds, deleted: true, ctx ),
				CreateOpContext(), new OpRunOptions( "Delete", "Logically Delete Files" ), externalToken )
			: Task.CompletedTask;
	}

	public Task RestoreDeletedInDirectoryAsync(
		int directoryId, bool withSubdirectories = false, CancellationToken externalToken = default )
		=> OpRunner.RunFuncAsync( ctx => OpDelete.RestoreDirectoryAsync( directoryId, withSubdirectories, ctx ),
			CreateOpContext(), new OpRunOptions( "Restore", "Logically UnDelete Files" ), externalToken );

	public Task<bool> PermanentDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken externalToken = default )
	{
		return this.PermanentDeleteAsync( entryIds, forceReleased: false, externalToken );
	}

	public async Task<bool> PermanentDeleteAsync(
		IReadOnlyList<int> entryIds, bool forceReleased, CancellationToken externalToken = default )
	{
		externalToken.ThrowIfCancellationRequested();
		if( !this.HasItemsOrThrowIfLocked( entryIds, "Permanent Delete" ) )
			return false;
		OpRunResult<bool> result = await OpRunner.RunFuncAsync(
			ctx => OpDelete.PermanentDeleteEntry( entryIds, forceReleased, ctx.Log, ctx.Token ),
			this.CreateOpContext(), new OpRunOptions( "Permanent Delete", "Permanently Delete Files" ), externalToken )
			.ConfigureAwait( false );
		if( result.Completed && result.Value )
			reporter.Log( StatusMessage.SUCCESS, "Completed permanent delete" );
		return result.Completed && result.Value;
	}

	public async Task<Result<DirectoryDeleteResult>> LogicalDeleteDirectoriesAsync(
		IReadOnlyList<int> directoryIds, CancellationToken externalToken = default )
	{
		externalToken.ThrowIfCancellationRequested();
		if( !this.HasItemsOrThrowIfLocked( directoryIds, "Delete" ) )
			return Result<DirectoryDeleteResult>.Success( DirectoryDeleteResult.Empty );
		OpRunResult<Result<DirectoryDeleteResult>> result = await OpRunner.RunFuncAsync(
			ctx => OpDelete.LogicalDeleteDirectoriesAsync( directoryIds, ctx.Log, ctx.Token ),
			this.CreateOpContext(), new OpRunOptions( "Delete", "Logically Delete Directories" ), externalToken )
			.ConfigureAwait( false );
		return result.Completed ? result.Value : Result<DirectoryDeleteResult>.Fail( "Cancelled" );
	}

	public async Task<Result<DirectoryDeleteResult>> PermanentDeleteDirectoriesAsync(
		IReadOnlyList<int> directoryIds, bool forceReleased = false, CancellationToken externalToken = default )
	{
		externalToken.ThrowIfCancellationRequested();
		if( !this.HasItemsOrThrowIfLocked( directoryIds, "Permanent Delete" ) )
			return Result<DirectoryDeleteResult>.Success( DirectoryDeleteResult.Empty );
		OpRunResult<Result<DirectoryDeleteResult>> result = await OpRunner.RunFuncAsync(
			ctx => OpDelete.PermanentDeleteDirectoriesAsync( directoryIds, forceReleased, ctx.Log, ctx.Token ),
			this.CreateOpContext(), new OpRunOptions( "Permanent Delete", "Permanently Delete Directories" ), externalToken )
			.ConfigureAwait( false );
		return result.Completed ? result.Value : Result<DirectoryDeleteResult>.Fail( "Cancelled" );
	}

	public async Task<Result<IReadOnlyList<int>>> RestoreDirectoriesAsync(
		IReadOnlyList<int> directoryIds, bool recursive = true, CancellationToken externalToken = default )
	{
		externalToken.ThrowIfCancellationRequested();
		if( !this.HasItemsOrThrowIfLocked( directoryIds, "Restore" ) )
			return Result<IReadOnlyList<int>>.Success( [] );
		OpRunResult<Result<IReadOnlyList<int>>> result = await OpRunner.RunFuncAsync(
			ctx => OpDelete.RestoreDirectoriesAsync( directoryIds, recursive, ctx.Log, ctx.Token ),
			this.CreateOpContext(), new OpRunOptions( "Restore", "Restore Directories" ), externalToken )
			.ConfigureAwait( false );
		return result.Completed ? result.Value : Result<IReadOnlyList<int>>.Fail( "Cancelled" );
	}

	public Task CheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => CheckoutAsync( entryIds, false, token );

	public Task CheckoutAsync( IReadOnlyList<int> entryIds, bool includeDependencies = false, CancellationToken token = default )
		=> ChangeCheckoutAsync( entryIds, true, includeDependencies, false, null, token );

	public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds )
		=> CheckoutLatestAsync( entryIds, false, CancellationToken.None );
	public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> CheckoutLatestAsync( entryIds, false, token );

	public async Task CheckoutLatestAsync(
		IReadOnlyList<int> entryIds, bool includeDependencies, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( !HasItemsOrThrowIfLocked( entryIds, "Checkout" ) )
			return;
		using IDisposable operationLease = _operationLock.AcquireOrThrow( "Checkout" );
		IReadOnlyList<int>? expanded = await GetLatestCoreAsync(
			entryIds, DownloadResumeKind.CheckoutLatest, entryIds, token ).ConfigureAwait( false );
		if( expanded is { Count: > 0 } )
			await ChangeCheckoutAsync(
				entryIds, true, includeDependencies, false, includeDependencies ? expanded : entryIds, token )
				.ConfigureAwait( false );
	}

	public Task UnCheckoutAsync( IReadOnlyList<int> entryIds )
		=> UnCheckoutAsync( entryIds, false, false, CancellationToken.None );
	public Task UnCheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> UnCheckoutAsync( entryIds, false, false, token );

	public Task UnCheckoutAsync(
		IReadOnlyList<int> entryIds, bool includeDependencies, bool revertLocalChanges = false,
		CancellationToken token = default )
		=> ChangeCheckoutAsync( entryIds, false, includeDependencies, revertLocalChanges, null, token );

	public async Task<CheckoutPlan> PlanCheckoutAsync(
		IReadOnlyList<int> entryIds, bool checkout, bool includeDependencies = false, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( entryIds is null or { Count: 0 } )
			return new CheckoutPlan( [], [], [] );

		int[] selected = [ .. entryIds.Distinct() ];
		HashSet<int> selectedSet = [ .. selected ];
		IReadOnlyList<int> dependencyIds = includeDependencies
			? [ .. ( await QueryDependencies.ExpandWithDependenciesAsync( selected, reporter.Log, token )
				.ConfigureAwait( false ) ).Where( id => !selectedSet.Contains( id ) ) ]
			: [];
		if( checkout )
			return new CheckoutPlan( selected, dependencyIds, [] );

		Result<List<HpEntry>> entriesResult = await QueryDependencies.SearchEntriesByIdChunksAsync(
			[ .. selected, .. dependencyIds ],
			OdooDomain.Where( nameof( HpEntry.checkout_user ), Operators.Equal, OdooDefaults.Instance.OdooId ),
			new( Excluded: OpCheckout.HeavyEntryFields ), token ).ConfigureAwait( false );
		List<string> modifiedPaths = entriesResult.Ok && entriesResult.Value is { Count: > 0 } entries
			? await OpCheckout.FindModifiedLocalPathsAsync( entries, token ).ConfigureAwait( false )
			: [];
		return new CheckoutPlan( selected, dependencyIds, modifiedPaths );
	}

	public async Task CommitAsync( IEnumerable<HackFile> hackFiles, CancellationToken externalToken = default )
	{
		externalToken.ThrowIfCancellationRequested();
		List<HackFile> files = [ .. hackFiles ];
		if( !this.HasItemsOrThrowIfLocked( files, "Commit" ) )
			return;

		TaskCompletionSource commitDone = new( TaskCreationOptions.RunContinuationsAsynchronously );
		bool commitRegistered = false;
		void CleanupCommit()
		{
			lock( this._stateGate ) {
				if( commitRegistered ) {
					commitRegistered = false;
					this._activeCommitCount--;
				}
				if( ReferenceEquals( this._activeCommitTask, commitDone.Task ) )
					this._activeCommitTask = null;
			}
			commitDone.TrySetResult();
		}

		try {
			await OpRunner.RunFuncAsync(
				ctx => OpCommit.RunWorkflowAsync( files, ctx ),
				this.CreateOpContext(),
				new OpRunOptions(
					OperationName: "Commit", Caption: "Commit Files", CanPause: true, SuspendWatcher: true,
					OnPauseChanged: this.MakePauseHandler(
						"Commit paused at a safe stopping point. Click Resume to continue (commits do not persist across app restarts).",
						"Resuming commit..." ),
					OnCancelledAsync: ext => this.NotifyIfUserCancelledAsync( ext, "Cancelled Commit" ),
					BeforeRun: _ => {
						lock( this._stateGate ) {
							commitRegistered = true;
							this._activeCommitCount++;
							this._activeCommitTask = commitDone.Task;
						}
					},
					FinallyAction: CleanupCommit ),
				externalToken ).ConfigureAwait( false );
		} finally {
			CleanupCommit();
		}
	}

	public async Task<HashSet<HackFile>> CollectCommitFilesAsync(
		IEnumerable<EntryRow> entries, CancellationToken token = default )
	{
		reporter.Log( StatusMessage.PROCESSING, "checking entries and dependencies" );
		(HashSet<HackFile> hackFiles, List<BrokenDependency>? brokenDeps) = await DependencyScanner.CollectEntryFilesAsync(
			entries as EntryRow[] ?? [ .. entries ], OdooDefaults.Instance.Lookups.RestrictTypes is true, token )
			.ConfigureAwait( false );
		if( brokenDeps is { Count: > 0 } ) {
			this.LogBrokenDependencies( brokenDeps, StatusMessage.ERROR, "Commit Terminated" );
			return [];
		}
		if( hackFiles.Count == 0 ) {
			reporter.Log( StatusMessage.INFO, "no valid entries to process" );
		}
		return hackFiles;
	}

	public async Task<List<HackFile>> CollectFolderCommitFilesAsync( string folderPath, CancellationToken token = default )
	{
		(List<HackFile> files, List<BrokenDependency> broken) = await DependencyScanner.GetFolderWithDependenciesAsync( folderPath, token )
			.ConfigureAwait( false );
		if( broken.Count > 0 ) {
			string summary = broken.Any( static b => b.Reason.HasFlag( HackResult.SandboxedDependency ) )
				? "SolidWorks files with missing or sandbox-blocked references were left out of the commit"
				: "SolidWorks files with missing references were left out of the commit";
			this.LogBrokenDependencies( broken, StatusMessage.WARNING, summary );
		}
		return files;
	}

	public Task GetLatestAsync( IReadOnlyList<int> entryIds ) => GetLatestAsync( entryIds, CancellationToken.None );

	public Task GetLatestAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> GetLatestCoreAsync( entryIds, DownloadResumeKind.GetLatest, null, token );

	public async Task<bool> ResumeDownloadAsync( CancellationToken externalToken = default )
	{
		externalToken.ThrowIfCancellationRequested();
		_operationLock.ThrowIfLockedByOther( "Resume Download" );
		DownloadResumeState? state = GetResumableDownload();
		if( state is null || !state.HasRemainingWork )
		{
			_resumeStore.Clear();
			ResumableDownloadChanged?.Invoke();
			return false;
		}
		using IDisposable operationLease = _operationLock.AcquireOrThrow( "Resume Download" );

		if( state.RemainingVersionIds.Length == 0 && state.PendingEntryIds.Length > 0 )
		{
			if( string.Equals( state.OperationKind, DownloadResumeKind.CheckoutLatest, StringComparison.Ordinal ) )
				await CheckoutLatestAsync( state.PendingEntryIds, externalToken ).ConfigureAwait( false );
			else
				await GetLatestAsync( state.PendingEntryIds, externalToken ).ConfigureAwait( false );
			return GetResumableDownload() is null;
		}

		OpRunResult<(bool Succeeded, IReadOnlyList<int>? ExpandedIds)> result = await RunDownloadOpAsync(
			operationName: null, "Resume Download", state.OperationKind, state.Label,
			pendingEntryIds: null, state.CheckoutEntryIds, state, flushInitially: false,
			( ctx, getCheckpoint ) => OpDownload.RunLatestAsync( null, state, "Resume Download", getCheckpoint, ctx ),
			externalToken ).ConfigureAwait( false );
		if( !result.Completed || !result.Value.Succeeded )
			return false;

		if( string.Equals( state.OperationKind, DownloadResumeKind.CheckoutLatest, StringComparison.Ordinal )
			&& state.CheckoutEntryIds.Length > 0 )
			await ChangeCheckoutAsync( state.CheckoutEntryIds, true, false, false, null, externalToken )
				.ConfigureAwait( false );
		return true;
	}

	public async Task<VersionDownloadPlan?> PlanVersionDownloadAsync( int versionId, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( versionId is 0 )
			return null;

		HpVersion? version = ( await HpVersion.GetRecordsByIdsAsync(
			[ versionId ], excludedFields: HpVersion.UsualExcludedFields, token: token )
			.ConfigureAwait( false ) )?.FirstOrDefault();
		if( version is null )
			return null;

		HpEntry? entry = version.entry_id?.id is int entryId
			? await HpEntry.GetRecordByIdAsync( entryId, token: token ).ConfigureAwait( false )
			: null;
		if( entry is not null && version.checkout_user?.id is null )
			version.IsEntryCheckedOutToCurrentUser =
				entry.checkout_user?.id is int holder && holder == OdooDefaults.Instance?.OdooId;
		Result<IReadOnlyList<int>> deps = await OpDownload.GetVersionListAsync( [ versionId ], token )
			.ConfigureAwait( false );
		if( !deps.Ok )
			reporter.Log( StatusMessage.WARNING, $"Dependencies of version {versionId} could not be listed: {deps.Error}" );
		return new VersionDownloadPlan(
			version, entry?.latest_version_id == versionId, [ .. deps.ValueOr( [] ).Append( versionId ).Distinct() ] );
	}

	public async Task<IReadOnlyList<int>> DownloadVersionsAsync(
		IReadOnlyList<int> versionIds, CancellationToken externalToken = default )
	{
		externalToken.ThrowIfCancellationRequested();
		int[] requestedIds = DownloadCheckpointTracker.PositiveIds( versionIds );
		if( !HasItemsOrThrowIfLocked( requestedIds, "Download Versions" ) )
			return [];

		OpRunResult<IReadOnlyList<int>> result = await RunDownloadOpAsync(
			"Download Versions", "Download Versions", DownloadResumeKind.DownloadVersions, "Download Versions",
			pendingEntryIds: null, checkoutEntryIds: null,
			new DownloadResumeState { TotalCount = requestedIds.Length, RemainingVersionIds = requestedIds },
			flushInitially: true,
			( ctx, getCheckpoint ) => OpDownload.RunVersionsAsync( requestedIds, getCheckpoint, ctx ),
			externalToken ).ConfigureAwait( false );
		return result.Completed ? result.Value ?? [] : [];
	}

	private OpContext CreateOpContext( IPdmOperationLock? opLock = null )
		=> new( reporter, reporter.Log, localFiles, opLock ?? _operationLock );

	private bool HasItemsOrThrowIfLocked<T>( IReadOnlyList<T>? items, string operationName )
	{
		if( items is { Count: > 0 } )
			return true;
		_operationLock.ThrowIfLockedByOther( operationName );
		return false;
	}

	private Task NotifyIfUserCancelledAsync( CancellationToken externalToken, string message )
		=> externalToken.IsCancellationRequested ? Task.CompletedTask : reporter.NotifyAsync( message );

	private Action<OperationPauseState> MakePauseHandler(
		string pausedMessage, string resumingMessage, Action? onPaused = null )
		=> state =>
		{
			if( state == OperationPauseState.Paused )
			{
				onPaused?.Invoke();
				reporter.Log( StatusMessage.INFO, pausedMessage );
			}
			else if( state == OperationPauseState.Running )
			{
				reporter.Log( StatusMessage.INFO, resumingMessage );
			}
		};

	internal static string FormatBrokenDependencyMessage( BrokenDependency broken )
	{
		ArgumentNullException.ThrowIfNull( broken );
		if( broken.Reason.HasFlag( HackResult.SandboxedDependency ) ) {
			return broken.Reason.HasFlag( HackResult.MissingFile )
				? $"({broken.Reason}) file: {broken.FullPath} — external CAD reference outside the local vault is missing and blocked by enforce_sandbox_isolation; restore the file inside the local vault."
				: $"({broken.Reason}) file: {broken.FullPath} — external CAD reference outside the local vault is blocked by enforce_sandbox_isolation; move the file into the vault or have an administrator disable enforce_sandbox_isolation.";
		}
		return $"({broken.Reason}) file: {broken.FullPath}";
	}

	private void LogBrokenDependencies(
		IReadOnlyList<BrokenDependency> broken, StatusMessage summaryLevel, string summaryMessage )
	{
		foreach( BrokenDependency item in broken ) {
			reporter.Log( StatusMessage.ERROR, FormatBrokenDependencyMessage( item ) );
		}
		reporter.Log( summaryLevel, summaryMessage );
	}

	private Task ChangeCheckoutAsync(
		IReadOnlyList<int> entryIds, bool checkout, bool includeDependencies,
		bool revertLocalChanges, IReadOnlyList<int>? preExpandedIds, CancellationToken externalToken )
	{
		externalToken.ThrowIfCancellationRequested();
		string opName = checkout ? "Checkout" : "Undo Checkout";
		if( !HasItemsOrThrowIfLocked( entryIds, opName ) )
			return Task.CompletedTask;

		string opTitle = checkout ? "Checkout Files" : "UnCheckout Files";
		return OpRunner.RunFuncAsync(
			ctx => OpCheckout.RunWorkflowAsync(
				entryIds, checkout, includeDependencies, revertLocalChanges, preExpandedIds, opTitle, ctx ),
			CreateOpContext(),
			new OpRunOptions( opName, opTitle, SuspendWatcher: true,
				OnCancelledAsync: ext => NotifyIfUserCancelledAsync(
					ext, checkout ? "Cancelled Checkout" : "Cancelled UnCheckout" ) ),
			externalToken );
	}

	private async Task<IReadOnlyList<int>?> GetLatestCoreAsync(
		IReadOnlyList<int> entryIds, string resumeKind, IReadOnlyList<int>? checkoutEntryIds,
		CancellationToken externalToken )
	{
		externalToken.ThrowIfCancellationRequested();
		bool isCheckoutLatest = resumeKind == DownloadResumeKind.CheckoutLatest;
		string lockName = isCheckoutLatest ? "Checkout" : "Get Latest";
		if( !HasItemsOrThrowIfLocked( entryIds, lockName ) )
			return null;

		string label = isCheckoutLatest ? "Checkout & Get Latest" : "Get Latest";
		OpRunResult<(bool Succeeded, IReadOnlyList<int>? ExpandedIds)> result = await RunDownloadOpAsync(
			lockName, "Get Latest", resumeKind, label, entryIds, checkoutEntryIds,
			existingState: null, flushInitially: true,
			( ctx, getCheckpoint ) => OpDownload.RunLatestAsync( entryIds, null, "Get Latest", getCheckpoint, ctx ),
			externalToken ).ConfigureAwait( false );
		return result.Completed && result.Value.Succeeded ? result.Value.ExpandedIds : null;
	}

	private Task<OpRunResult<TRes>> RunDownloadOpAsync<TRes>(
		string? operationName, string caption, string resumeKind, string label,
		IEnumerable<int>? pendingEntryIds, IEnumerable<int>? checkoutEntryIds,
		DownloadResumeState? existingState, bool flushInitially,
		Func<OpContext, Func<DownloadCheckpointTracker?>, Task<TRes>> body, CancellationToken externalToken )
	{
		bool persistEnabled = HackDefaults.Instance?.PersistDownloadResume ?? true;
		DownloadCheckpointTracker? checkpoint = null;
		string pausedMsg = persistEnabled
			? "Download paused at a safe stopping point. Click Resume to continue (or close the app to resume later)."
			: "Download paused at a safe stopping point. Click Resume to continue.";

		return OpRunner.RunFuncAsync(
			ctx => body( ctx, () => checkpoint ),
			new OpContext( reporter, reporter.Log, localFiles, operationName is null ? null : _operationLock ),
			new OpRunOptions(
				OperationName: operationName, Caption: caption, CanPause: true, SuspendWatcher: true,
				OnPauseChanged: MakePauseHandler( pausedMsg, "Resuming download...", () => checkpoint?.FlushSync() ),
				OnCancelledAsync: ext => HandleDownloadCancellationAsync( checkpoint, ext ),
				BeforeRun: _ =>
				{
					if( persistEnabled )
					{
						checkpoint = new DownloadCheckpointTracker(
							_resumeStore, OpDownloadResume.CurrentAccountKey(),
							HackDefaults.Instance?.PwaPathAbsolute ?? string.Empty, resumeKind, label,
							pendingEntryIds, checkoutEntryIds, existingState );
						if( flushInitially )
							checkpoint.FlushSync();
					}
					lock( _stateGate )
					{
						_shutdownPreservingDownload = false;
						_activeDownloadCheckpoint = checkpoint;
					}
				},
				FinallyAction: () => {
					checkpoint?.Complete();
					lock( this._stateGate ) {
						if( ReferenceEquals( this._activeDownloadCheckpoint, checkpoint ) )
							this._activeDownloadCheckpoint = null;
						this._shutdownPreservingDownload = false;
					}
					this.ResumableDownloadChanged?.Invoke();
				} ),
			externalToken );
	}

	private Task HandleDownloadCancellationAsync( DownloadCheckpointTracker? checkpoint, CancellationToken externalToken )
	{
		bool preserve;
		lock( _stateGate )
			preserve = _shutdownPreservingDownload;
		if( preserve && checkpoint is not null && checkpoint.HasWork() )
		{
			checkpoint.FlushSync();
			return Task.CompletedTask;
		}
		checkpoint?.Clear();
		return NotifyIfUserCancelledAsync( externalToken, "Cancelled Download" );
	}
}