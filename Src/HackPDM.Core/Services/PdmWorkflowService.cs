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
	Task<IReadOnlyList<int>> GetDirectoryEntryIdsAsync( int directoryId, bool withSubdirectories, bool withDeleted = false );
	Task<IReadOnlyList<int>> GetDirectoryEntryIdsAsync( int directoryId, bool withSubdirectories, bool withDeleted, CancellationToken token )
		=> GetDirectoryEntryIdsAsync( directoryId, withSubdirectories, withDeleted ).WaitAsync( token );
	Task GetLatestAsync( IReadOnlyList<int> entryIds );
	Task GetLatestAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> GetLatestAsync( entryIds ).WaitAsync( token );
	Task CheckoutAsync( IReadOnlyList<int> entryIds );
	Task CheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> CheckoutAsync( entryIds ).WaitAsync( token );
	Task CheckoutAsync( IReadOnlyList<int> entryIds, bool includeDependencies, CancellationToken token = default )
		=> CheckoutAsync( entryIds, token );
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
	Task CommitAsync( IEnumerable<HackFile> hackFiles );
	Task CommitAsync( IEnumerable<HackFile> hackFiles, CancellationToken token )
		=> CommitAsync( hackFiles ).WaitAsync( token );
	Task<HashSet<HackFile>> CollectCommitFilesAsync( IEnumerable<EntryRow> entries, CancellationToken token = default );
	Task<List<HackFile>> CollectFolderCommitFilesAsync( string folderPath, CancellationToken token = default );
	Task LogicalDeleteAsync( IReadOnlyList<int> entryIds );
	Task LogicalDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> LogicalDeleteAsync( entryIds ).WaitAsync( token );
	Task RestoreDeletedInDirectoryAsync( int directoryId, bool withSubdirectories = false );
	Task RestoreDeletedInDirectoryAsync( int directoryId, bool withSubdirectories, CancellationToken token )
		=> RestoreDeletedInDirectoryAsync( directoryId, withSubdirectories ).WaitAsync( token );
	Task<bool> IsCurrentUserPdmAdminAsync();
	Task<bool> IsCurrentUserPdmAdminAsync( CancellationToken token )
		=> IsCurrentUserPdmAdminAsync().WaitAsync( token );
	Task<bool> PermanentDeleteAsync( IReadOnlyList<int> entryIds );
	Task<bool> PermanentDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> PermanentDeleteAsync( entryIds ).WaitAsync( token );
	Task<VersionDownloadPlan?> PlanVersionDownloadAsync( int versionId );
	Task<VersionDownloadPlan?> PlanVersionDownloadAsync( int versionId, CancellationToken token )
		=> PlanVersionDownloadAsync( versionId ).WaitAsync( token );
	Task<IReadOnlyList<int>> DownloadVersionsAsync( IReadOnlyList<int> versionIds );
	Task<IReadOnlyList<int>> DownloadVersionsAsync( IReadOnlyList<int> versionIds, CancellationToken token )
		=> DownloadVersionsAsync( versionIds ).WaitAsync( token );
	DownloadResumeState? GetResumableDownload();
	Task<bool> ResumeDownloadAsync();
	Task<bool> ResumeDownloadAsync( CancellationToken token )
		=> ResumeDownloadAsync().WaitAsync( token );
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

	private IDisposable AcquireOperationLock( string operationName ) => _operationLock.AcquireOrThrow( operationName );

	private void Log( StatusMessage status, string message ) => reporter.Log( status, message );

	public Task<IReadOnlyList<int>> GetDirectoryEntryIdsAsync( int directoryId, bool withSubdirectories, bool withDeleted = false )
		=> GetDirectoryEntryIdsAsync( directoryId, withSubdirectories, withDeleted, CancellationToken.None );

	public async Task<IReadOnlyList<int>> GetDirectoryEntryIdsAsync( int directoryId, bool withSubdirectories, bool withDeleted, CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		Result<IReadOnlyList<int>> ids = await HpDirectory.GetDirectoryEntryIDsAsync( directoryId, withSubdirectories, withDeleted, token ).ConfigureAwait( false );
		if( !ids.Ok )
			Log( StatusMessage.ERROR, $"Could not list the directory's entries: {ids.Error}" );
		return ids.ValueOr( [] );
	}

	private static CancellationTokenRegistration LinkExternalCancellation( CancellationToken externalToken, CancellationTokenSource operationCts )
		=> externalToken.CanBeCanceled
			? externalToken.Register( static s => ( (CancellationTokenSource)s! ).Cancel(), operationCts )
			: default;
}
