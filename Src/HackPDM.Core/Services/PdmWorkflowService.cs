using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;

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
	Task<IReadOnlyList<int>> GetDirectoryEntryIdsAsync( int directoryId, bool withSubdirectories, bool withDeleted = false, CancellationToken token = default );
	Task GetLatestAsync( IReadOnlyList<int> entryIds );
	Task GetLatestAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> GetLatestAsync( entryIds ).WaitAsync( token );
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
	Task UnCheckoutAsync( IReadOnlyList<int> entryIds, bool includeDependencies, bool revertLocalChanges = false, CancellationToken token = default )
		=> UnCheckoutAsync( entryIds, token );
	Task<CheckoutPlan> PlanCheckoutAsync( IReadOnlyList<int> entryIds, bool checkout, bool includeDependencies = false, CancellationToken token = default )
		=> Task.FromResult( new CheckoutPlan( entryIds, [], [] ) );
	Task CommitAsync( IEnumerable<HackFile> hackFiles, CancellationToken token = default );
	Task<HashSet<HackFile>> CollectCommitFilesAsync( IEnumerable<EntryRow> entries, CancellationToken token = default );
	Task<List<HackFile>> CollectFolderCommitFilesAsync( string folderPath, CancellationToken token = default );
	Task LogicalDeleteAsync( IReadOnlyList<int> entryIds );
	Task LogicalDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> LogicalDeleteAsync( entryIds ).WaitAsync( token );
	Task RestoreDeletedInDirectoryAsync( int directoryId, bool withSubdirectories = false, CancellationToken token = default );
	Task<bool> IsCurrentUserPdmAdminAsync( CancellationToken token = default );
	Task<bool> PermanentDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken token = default );
	Task<VersionDownloadPlan?> PlanVersionDownloadAsync( int versionId, CancellationToken token = default );
	Task<IReadOnlyList<int>> DownloadVersionsAsync( IReadOnlyList<int> versionIds, CancellationToken token = default );
	DownloadResumeState? GetResumableDownload();
	Task<bool> ResumeDownloadAsync( CancellationToken token = default );
	void ClearResumableDownload();
	bool PrepareForShutdown();
	Task WaitActiveCommitCleanupAsync( TimeSpan timeout );
}

public sealed partial class PdmWorkflowService(
	IOperationReporter reporter,
	ILocalFileWatcher? localFiles = null,
	DownloadResumeStore? resumeStore = null,
	IPdmOperationLock? operationLock = null ) : IPdmWorkflowService
{
	private static readonly string[] HeavyEntryFields = [ nameof( HpEntry.type_id ), nameof( HpEntry.cat_id ) ];
	private static readonly string[] DeleteExcludedFields = [ nameof( HpEntry.type_id ), nameof( HpEntry.cat_id ), nameof( HpEntry.checkout_node ) ];
	private static readonly string[] LatestVersionIncludedFields =
	[
		nameof( HpVersion.id ),
		nameof( HpVersion.name ),
		nameof( HpVersion.checksum ),
		nameof( HpVersion.file_size ),
		nameof( HpVersion.windows_complete_name ),
		nameof( HpVersion.entry_id ),
		nameof( HpVersion.checkout_user ),
	];

	private readonly DownloadResumeStore _resumeStore = resumeStore ?? DownloadResumeStore.Default;
	private readonly IPdmOperationLock _operationLock = operationLock ?? new PdmOperationLock();
	private readonly Lock _stateGate = new();
	private DownloadCheckpointTracker? _activeDownloadCheckpoint;
	private bool _shutdownPreservingDownload;
	private int _activeCommitCount;
	private Task? _activeCommitTask;

	public event Action? ResumableDownloadChanged;

	public IPdmOperationLock OperationLock => _operationLock;
	public bool HasActiveCommit => Volatile.Read( ref _activeCommitCount ) > 0;

	private void Log( StatusMessage status, string message ) => reporter.Log( status, message );

	private bool HasItemsOrThrowIfLocked<T>( IReadOnlyList<T>? items, string operationName )
	{
		if( items is { Count: > 0 } )
			return true;
		_operationLock.ThrowIfLockedByOther( operationName );
		return false;
	}

	private async Task<bool> RunWorkflowAsync(
		string operationName,
		string caption,
		Func<CancellationToken, OperationPauseController?, Task> body,
		bool canPause = false,
		bool suspendWatcher = false,
		Action<OperationPauseState>? onPauseChanged = null,
		Func<CancellationToken, Task>? onCancelledAsync = null,
		Action? finallyAction = null,
		CancellationToken externalToken = default )
	{
		externalToken.ThrowIfCancellationRequested();
		using IDisposable operationLease = _operationLock.AcquireOrThrow( operationName );
		return await RunWorkflowSessionAsync(
			caption, body, canPause, suspendWatcher, onPauseChanged, onCancelledAsync, beforeRun: null, finallyAction, externalToken ).ConfigureAwait( false );
	}

	private async Task<bool> RunWorkflowSessionAsync(
		string caption,
		Func<CancellationToken, OperationPauseController?, Task> body,
		bool canPause = false,
		bool suspendWatcher = false,
		Action<OperationPauseState>? onPauseChanged = null,
		Func<CancellationToken, Task>? onCancelledAsync = null,
		Action? beforeRun = null,
		Action? finallyAction = null,
		CancellationToken externalToken = default )
	{
		externalToken.ThrowIfCancellationRequested();
		CancellationTokenSource cancellation = reporter.BeginOperation( canPause );
		using CancellationTokenRegistration extReg = externalToken.CanBeCanceled
			? externalToken.Register( static s => ( (CancellationTokenSource)s! ).Cancel(), cancellation )
			: default;
		OperationPauseController? pause = canPause ? reporter.PauseController : null;
		using IDisposable? watcherPause = suspendWatcher ? localFiles?.Suspend() : null;
		if( pause is not null && onPauseChanged is not null )
			pause.StateChanged += onPauseChanged;

		try
		{
			beforeRun?.Invoke();
			bool completed = await AsyncHelper.AsyncRunner(
				() => body( cancellation.Token, pause ),
				caption,
				cancellation ).ConfigureAwait( false );
			if( !completed )
			{
				if( onCancelledAsync is not null )
					await onCancelledAsync( externalToken ).ConfigureAwait( false );
				externalToken.ThrowIfCancellationRequested();
			}
			return completed;
		}
		catch( OperationCanceledException )
		{
			if( onCancelledAsync is not null )
				await onCancelledAsync( externalToken ).ConfigureAwait( false );
			externalToken.ThrowIfCancellationRequested();
			return false;
		}
		finally
		{
			if( pause is not null && onPauseChanged is not null )
				pause.StateChanged -= onPauseChanged;
			finallyAction?.Invoke();
			reporter.Complete();
		}
	}

	public async Task<IReadOnlyList<int>> GetDirectoryEntryIdsAsync( int directoryId, bool withSubdirectories, bool withDeleted = false, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		Result<IReadOnlyList<int>> ids = await HpDirectory.GetDirectoryEntryIDsAsync( directoryId, withSubdirectories, withDeleted, token ).ConfigureAwait( false );
		if( !ids.Ok )
			Log( StatusMessage.ERROR, $"Could not list the directory's entries: {ids.Error}" );
		return ids.ValueOr( [] );
	}

	public Task LogicalDeleteAsync( IReadOnlyList<int> entryIds )
		=> LogicalDeleteAsync( entryIds, CancellationToken.None );

	public Task LogicalDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken externalToken )
	{
		externalToken.ThrowIfCancellationRequested();
		if( !HasItemsOrThrowIfLocked( entryIds, "Delete" ) )
			return Task.CompletedTask;
		return RunWorkflowAsync(
			"Delete",
			"Logically Delete Files",
			async ( token, _ ) =>
			{
				HpEntry[]? entries = await HpEntry.GetRecordsByIdsAsync( entryIds, excludedFields: DeleteExcludedFields, token: token ).ConfigureAwait( false );
				await DeleteOperations.SetDeletedAsync( entries, true, Log, token ).ConfigureAwait( false );
			},
			externalToken: externalToken );
	}

	public Task RestoreDeletedInDirectoryAsync( int directoryId, bool withSubdirectories = false, CancellationToken externalToken = default )
		=> RunWorkflowAsync(
			"Restore",
			"Logically UnDelete Files",
			async ( token, _ ) =>
			{
				HpEntry[]? entries;
				if( withSubdirectories )
				{
					Result<IReadOnlyList<int>> idsResult = await HpDirectory.GetDirectoryEntryIDsAsync( directoryId, withSubEntries: true, withDeleted: true, token: token ).ConfigureAwait( false );
					if( !idsResult.Ok )
					{
						Log( StatusMessage.ERROR, $"Could not list the directory's entries: {idsResult.Error}" );
						return;
					}
					IReadOnlyList<int> ids = idsResult.ValueOr( [] );
					if( ids.Count == 0 )
						return;
					entries = await HpEntry.GetRecordsByIdsAsync(
						ids,
						searchFilters: OdooDomain.Where( nameof( HpEntry.deleted ), true ),
						excludedFields: DeleteExcludedFields,
						token: token ).ConfigureAwait( false );
				}
				else
				{
					entries = await HpEntry.GetRecordsByIdsAsync(
						null,
						searchFilters: OdooDomain.Where( nameof( HpEntry.deleted ), true ).And( nameof( HpEntry.dir_id ), directoryId ),
						excludedFields: DeleteExcludedFields,
						token: token ).ConfigureAwait( false );
				}

				if( entries is { Length: > 0 } )
					await DeleteOperations.SetDeletedAsync( entries, false, Log, token ).ConfigureAwait( false );
			},
			externalToken: externalToken );

	public async Task<bool> IsCurrentUserPdmAdminAsync( CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		Result<bool> result = await OdooRpc.ExecuteAsync<bool>( "res.users", "has_group", [ "hackpdm.group_pdm_admin" ], token: token ).ConfigureAwait( false );
		return result.ValueOr( false );
	}

	public async Task<bool> PermanentDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken externalToken = default )
	{
		externalToken.ThrowIfCancellationRequested();
		if( !HasItemsOrThrowIfLocked( entryIds, "Permanent Delete" ) )
			return false;
		bool deleted = false;
		bool completed = await RunWorkflowAsync(
			"Permanent Delete",
			"Permanently Delete Files",
			async ( token, _ ) =>
			{
				deleted = await DeleteOperations.PermanentDeleteEntry( entryIds, Log, token ).ConfigureAwait( false );
				if( deleted )
					Log( StatusMessage.SUCCESS, "Completed permanent delete" );
			},
			externalToken: externalToken ).ConfigureAwait( false );
		return completed && deleted;
	}
}
