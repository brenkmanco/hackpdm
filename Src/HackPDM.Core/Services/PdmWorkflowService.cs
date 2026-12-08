using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Ops;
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
	OpDownloadResume? resumeStore = null,
	IPdmOperationLock? operationLock = null ) : IPdmWorkflowService
{
	private static readonly string[] HeavyEntryFields = [ nameof( HpEntry.type_id ), nameof( HpEntry.cat_id ) ];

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

	private void Log( StatusMessage status, string message ) => reporter.Log( status, message );

	private bool HasItemsOrThrowIfLocked<T>( IReadOnlyList<T>? items, string operationName )
	{
		if( items is { Count: > 0 } )
			return true;
		_operationLock.ThrowIfLockedByOther( operationName );
		return false;
	}

	private OpContext CreateOpContext( CancellationToken token = default )
		=> new( reporter, Log, localFiles, _operationLock, token: token );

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
		return OpRunner.RunAsync(
			OpDelete.LogicalByIds,
			new OpDelete.LogicalByIdsRequest( entryIds, Deleted: true ),
			CreateOpContext(),
			new OpRunOptions( OperationName: "Delete", Caption: "Logically Delete Files" ),
			externalToken );
	}

	public Task RestoreDeletedInDirectoryAsync( int directoryId, bool withSubdirectories = false, CancellationToken externalToken = default )
		=> OpRunner.RunAsync(
			OpDelete.RestoreDirectory,
			new OpDelete.RestoreDirectoryRequest( directoryId, withSubdirectories ),
			CreateOpContext(),
			new OpRunOptions( OperationName: "Restore", Caption: "Logically UnDelete Files" ),
			externalToken );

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
		OpRunResult<bool> result = await OpRunner.RunAsync(
			OpDelete.Permanent,
			new OpDelete.PermanentRequest( entryIds ),
			CreateOpContext(),
			new OpRunOptions( OperationName: "Permanent Delete", Caption: "Permanently Delete Files" ),
			externalToken ).ConfigureAwait( false );
		if( result.Completed && result.Value )
			Log( StatusMessage.SUCCESS, "Completed permanent delete" );
		return result.Completed && result.Value;
	}
}
