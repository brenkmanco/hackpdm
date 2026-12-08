using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Ops;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Services;

public sealed partial class PdmWorkflowService
{
	public static DownloadResumeState? GetStoredResumableDownload( OpDownloadResume? store = null )
		=> OpDownloadResume.GetStoredForCurrentAccount( store );

	public DownloadResumeState? GetResumableDownload()
		=> GetStoredResumableDownload( _resumeStore );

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

	public Task GetLatestAsync( IReadOnlyList<int> entryIds )
		=> GetLatestAsync( entryIds, CancellationToken.None );

	public Task GetLatestAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> GetLatestCoreAsync( entryIds, preExpandedIds: null, DownloadResumeKind.GetLatest, checkoutEntryIds: null, token );

	private async Task<IReadOnlyList<int>?> GetLatestCoreAsync(
		IReadOnlyList<int> entryIds,
		IReadOnlyList<int>? preExpandedIds,
		string resumeKind,
		IReadOnlyList<int>? checkoutEntryIds,
		CancellationToken externalToken )
	{
		externalToken.ThrowIfCancellationRequested();
		string lockName = resumeKind == DownloadResumeKind.CheckoutLatest ? "Checkout" : "Get Latest";
		if( !HasItemsOrThrowIfLocked( entryIds, lockName ) )
			return null;

		OpDownload.CheckpointSlot slot = new();
		OpRunResult<OpDownload.LatestResult> result = await RunDownloadOpAsync(
			lockName,
			"Get Latest",
			OpDownload.Latest,
			new OpDownload.LatestRequest( EntryIds: entryIds, PreExpandedIds: preExpandedIds, Caption: "Get Latest", Checkpoint: slot ),
			slot,
			() =>
			{
				DownloadCheckpointTracker checkpoint = CreateCheckpoint(
					resumeKind,
					resumeKind == DownloadResumeKind.CheckoutLatest ? "Checkout & Get Latest" : "Get Latest",
					pendingEntryIds: entryIds,
					checkoutEntryIds: checkoutEntryIds );
				checkpoint.FlushSync();
				return checkpoint;
			},
			beforeRun: null,
			externalToken ).ConfigureAwait( false );
		return result.Completed && result.Value.Succeeded ? result.Value.ExpandedIds : null;
	}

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
			{
				await CheckoutLatestAsync( state.PendingEntryIds, externalToken ).ConfigureAwait( false );
				return GetResumableDownload() is null;
			}
			await GetLatestAsync( state.PendingEntryIds, externalToken ).ConfigureAwait( false );
			return GetResumableDownload() is null;
		}

		OpDownload.CheckpointSlot slot = new();
		OpRunResult<OpDownload.LatestResult> result = await RunDownloadOpAsync(
			operationName: null,
			"Resume Download",
			OpDownload.Latest,
			new OpDownload.LatestRequest( ResumeState: state, Caption: "Resume Download", Checkpoint: slot ),
			slot,
			() => CreateCheckpoint(
				state.OperationKind,
				state.Label,
				checkoutEntryIds: state.CheckoutEntryIds,
				existingState: state ),
			beforeRun: () =>
			{
				int initialProcessed = Math.Max( 0, state.CompletedCount - state.SkippedCount );
				reporter.RestoreProgress( Math.Max( state.TotalCount, state.RemainingVersionIds.Length ), initialProcessed, state.SkippedCount, state.DownloadedBytes );
				Log( StatusMessage.INFO, $"Resuming saved download ({state.RemainingVersionIds.Length} remaining version(s))..." );
			},
			externalToken ).ConfigureAwait( false );
		if( !result.Completed || !result.Value.Succeeded )
			return false;

		if( string.Equals( state.OperationKind, DownloadResumeKind.CheckoutLatest, StringComparison.Ordinal ) && state.CheckoutEntryIds.Length > 0 )
			await ChangeCheckoutAsync( state.CheckoutEntryIds, checkout: true, includeDependencies: false, revertLocalChanges: false, preExpandedIds: null, externalToken ).ConfigureAwait( false );
		return true;
	}

	public async Task<VersionDownloadPlan?> PlanVersionDownloadAsync( int versionId, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( versionId is 0 )
			return null;

		HpVersion? version = ( await HpVersion.GetRecordsByIdsAsync( [ versionId ], excludedFields: HpVersion.UsualExcludedFields, token: token ).ConfigureAwait( false ) )?.FirstOrDefault();
		if( version is null )
			return null;

		HpEntry? entry = version.entry_id?.id is int entryId ? await HpEntry.GetRecordByIdAsync( entryId, token: token ).ConfigureAwait( false ) : null;
		if( entry is not null && version.checkout_user?.id is null )
			version.IsEntryCheckedOutToCurrentUser = entry.checkout_user?.id is int holder && holder == OdooDefaults.Instance?.OdooId;
		Result<IReadOnlyList<int>> dependencies = await OpDownload.GetVersionListAsync( [ versionId ], token ).ConfigureAwait( false );
		if( !dependencies.Ok )
			Log( StatusMessage.WARNING, $"Dependencies of version {versionId} could not be listed: {dependencies.Error}" );
		IReadOnlyList<int> versionIds = [ .. dependencies.ValueOr( [] ).Append( versionId ).Distinct() ];

		return new VersionDownloadPlan( version, entry?.latest_version_id == versionId, versionIds );
	}

	public async Task<IReadOnlyList<int>> DownloadVersionsAsync( IReadOnlyList<int> versionIds, CancellationToken externalToken = default )
	{
		externalToken.ThrowIfCancellationRequested();
		int[] requestedIds = versionIds is null ? [] : [ .. versionIds.Where( static id => id > 0 ).Distinct() ];
		if( !HasItemsOrThrowIfLocked( requestedIds, "Download Versions" ) )
			return [];

		OpDownload.CheckpointSlot slot = new();
		OpRunResult<IReadOnlyList<int>> result = await RunDownloadOpAsync(
			"Download Versions",
			"Download Versions",
			OpDownload.Versions,
			new OpDownload.VersionsRequest( requestedIds, slot ),
			slot,
			() =>
			{
				DownloadCheckpointTracker checkpoint = CreateCheckpoint(
					DownloadResumeKind.DownloadVersions,
					"Download Versions",
					existingState: new DownloadResumeState
					{
						TotalCount = requestedIds.Length,
						RemainingVersionIds = requestedIds,
					} );
				checkpoint.FlushSync();
				return checkpoint;
			},
			beforeRun: null,
			externalToken ).ConfigureAwait( false );
		return result.Completed ? result.Value ?? [] : [];
	}

	private DownloadCheckpointTracker CreateCheckpoint(
		string operationKind,
		string label,
		IEnumerable<int>? pendingEntryIds = null,
		IEnumerable<int>? checkoutEntryIds = null,
		DownloadResumeState? existingState = null )
		=> new(
			_resumeStore,
			enabled: true,
			accountKey: OpDownloadResume.CurrentAccountKey(),
			vaultPath: HackDefaults.Instance?.PwaPathAbsolute ?? string.Empty,
			operationKind: operationKind,
			label: label,
			pendingEntryIds: pendingEntryIds,
			checkoutEntryIds: checkoutEntryIds,
			existingState: existingState );

	private Task<OpRunResult<TRes>> RunDownloadOpAsync<TReq, TPlan, TOutcome, TRes>(
		string? operationName,
		string caption,
		IOp<TReq, TPlan, TOutcome, TRes> op,
		TReq request,
		OpDownload.CheckpointSlot slot,
		Func<DownloadCheckpointTracker> createCheckpoint,
		Action? beforeRun,
		CancellationToken externalToken )
	{
		bool persistEnabled = HackDefaults.Instance?.PersistDownloadResume ?? true;
		OpContext context = new( reporter, Log, localFiles, operationName is null ? null : _operationLock );
		return OpRunner.RunAsync(
			op,
			request,
			context,
			new OpRunOptions(
				OperationName: operationName,
				Caption: caption,
				CanPause: true,
				SuspendWatcher: true,
				OnPauseChanged: state =>
				{
					if( state == OperationPauseState.Paused )
					{
						slot.Tracker?.FlushSync();
						Log( StatusMessage.INFO, persistEnabled
							? "Download paused at a safe stopping point. Click Resume to continue (or close the app to resume later)."
							: "Download paused at a safe stopping point. Click Resume to continue." );
					}
					else if( state == OperationPauseState.Running )
					{
						Log( StatusMessage.INFO, "Resuming download..." );
					}
				},
				OnCancelledAsync: ext => HandleDownloadCancellationAsync( slot.Tracker, ext ),
				BeforeRun: _ =>
				{
					slot.Tracker = persistEnabled ? createCheckpoint() : null;
					lock( _stateGate )
					{
						_shutdownPreservingDownload = false;
						_activeDownloadCheckpoint = slot.Tracker;
					}
					beforeRun?.Invoke();
				},
				FinallyAction: () => EndDownloadSession( slot.Tracker ) ),
			externalToken );
	}

	private Task HandleDownloadCancellationAsync( DownloadCheckpointTracker? checkpoint, CancellationToken externalToken )
	{
		bool preserve;
		lock( _stateGate )
			preserve = _shutdownPreservingDownload;
		if( preserve && checkpoint is { Enabled: true } && checkpoint.HasWork() )
		{
			checkpoint.FlushSync();
			return Task.CompletedTask;
		}
		checkpoint?.Clear();
		return externalToken.IsCancellationRequested
			? Task.CompletedTask
			: reporter.NotifyAsync( "Cancelled Download" );
	}

	private void EndDownloadSession( DownloadCheckpointTracker? checkpoint )
	{
		lock( _stateGate )
		{
			if( ReferenceEquals( _activeDownloadCheckpoint, checkpoint ) )
				_activeDownloadCheckpoint = null;
			_shutdownPreservingDownload = false;
		}
		ResumableDownloadChanged?.Invoke();
	}
}
