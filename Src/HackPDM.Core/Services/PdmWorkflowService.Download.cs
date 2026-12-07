using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Services;

public sealed partial class PdmWorkflowService
{
	private static string CurrentAccountKey()
	{
		OdooDefaults? odoo = OdooDefaults.Instance;
		HackDefaults? hack = HackDefaults.Instance;
		return DownloadResumeStore.BuildAccountKey( odoo?.OdooUrl, odoo?.OdooDb, odoo?.OdooUser, hack?.PwaPathAbsolute );
	}

	public static DownloadResumeState? GetStoredResumableDownload( DownloadResumeStore? store = null )
	{
		if( !( HackDefaults.Instance?.PersistDownloadResume ?? true ) )
			return null;
		return ( store ?? DownloadResumeStore.Default ).LoadForAccount( CurrentAccountKey() );
	}

	public DownloadResumeState? GetResumableDownload()
		=> GetStoredResumableDownload( _resumeStore );

	public void ClearResumableDownload()
	{
		using IDisposable operationLease = AcquireOperationLock( "Clear Saved Download" );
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
		if( entryIds is null or { Count: < 1 } )
		{
			_operationLock.ThrowIfLockedByOther( lockName );
			return null;
		}
		using IDisposable operationLease = AcquireOperationLock( lockName );

		IReadOnlyList<int>? ids = preExpandedIds;
		bool downloadSucceeded = false;
		bool completed = await RunDownloadSessionAsync(
			"Get Latest",
			() =>
			{
				DownloadCheckpointTracker checkpoint = new(
					_resumeStore,
					enabled: true,
					accountKey: CurrentAccountKey(),
					vaultPath: HackDefaults.Instance?.PwaPathAbsolute ?? string.Empty,
					operationKind: resumeKind,
					label: resumeKind == DownloadResumeKind.CheckoutLatest ? "Checkout & Get Latest" : "Get Latest",
					pendingEntryIds: entryIds,
					checkoutEntryIds: checkoutEntryIds );
				checkpoint.InitializePendingEntries( flushNow: true );
				return checkpoint;
			},
			async ( pause, checkpoint, token ) =>
			{
				if( ids is null )
				{
					Log( StatusMessage.INFO, $"Finding Entry Dependencies for {entryIds.Count} entries..." );
					ids = await PdmDependencyQueries.ExpandWithDependenciesAsync( entryIds, Log, token, pause ).ConfigureAwait( false );
				}
				downloadSucceeded = await DownloadLatestAsync( ids, token, pause, checkpoint ).ConfigureAwait( false );
			},
			externalToken: externalToken ).ConfigureAwait( false );
		return completed && downloadSucceeded ? ids : null;
	}

	/// <summary>
	/// Runs one pausable download operation: suspends the file watcher, creates the resume checkpoint (when resume is
	/// enabled) with <paramref name="createCheckpoint"/>, logs pause changes, then runs <paramref name="beforeRun"/> and
	/// <paramref name="run"/> under <paramref name="caption"/>. Returns false when the download was cancelled internally.
	/// </summary>
	private async Task<bool> RunDownloadSessionAsync(
		string caption,
		Func<DownloadCheckpointTracker> createCheckpoint,
		Func<OperationPauseController?, DownloadCheckpointTracker?, CancellationToken, Task> run,
		Action? beforeRun = null,
		CancellationToken externalToken = default )
	{
		externalToken.ThrowIfCancellationRequested();
		CancellationTokenSource cancellation = reporter.BeginOperation( canPause: true );
		using CancellationTokenRegistration extReg = LinkExternalCancellation( externalToken, cancellation );
		OperationPauseController? pause = reporter.PauseController;
		using IDisposable? watcherPause = localFiles?.Suspend();
		bool persistEnabled = HackDefaults.Instance?.PersistDownloadResume ?? true;
		DownloadCheckpointTracker? checkpoint = persistEnabled ? createCheckpoint() : null;

		Action<OperationPauseState>? pauseHandler = BeginDownloadSession( pause, checkpoint, persistEnabled );

		try
		{
			beforeRun?.Invoke();
			bool completed = await AsyncHelper.AsyncRunner( async () =>
			{
				await OperationPauseController.WaitIfPausedAsync( pause, cancellation.Token ).ConfigureAwait( false );
				await run( pause, checkpoint, cancellation.Token ).ConfigureAwait( false );
			}, caption, cancellation ).ConfigureAwait( false );
			if( !completed )
			{
				await HandleDownloadCancellationAsync( checkpoint, externalToken ).ConfigureAwait( false );
				externalToken.ThrowIfCancellationRequested();
			}
			return completed;
		}
		catch( OperationCanceledException )
		{
			await HandleDownloadCancellationAsync( checkpoint, externalToken ).ConfigureAwait( false );
			externalToken.ThrowIfCancellationRequested();
			return false;
		}
		finally
		{
			EndDownloadSession( pause, pauseHandler, checkpoint );
		}
	}

	private Action<OperationPauseState>? BeginDownloadSession(
		OperationPauseController? pause,
		DownloadCheckpointTracker? checkpoint,
		bool persistEnabled )
	{
		Action<OperationPauseState>? handler = null;
		if( pause is not null )
		{
			handler = state =>
			{
				if( state == OperationPauseState.Paused )
				{
					checkpoint?.FlushSync();
					Log( StatusMessage.INFO, persistEnabled
						? "Download paused at a safe stopping point. Click Resume to continue (or close the app to resume later)."
						: "Download paused at a safe stopping point. Click Resume to continue." );
				}
				else if( state == OperationPauseState.Running )
				{
					Log( StatusMessage.INFO, "Resuming download..." );
				}
			};
			pause.StateChanged += handler;
		}

		lock( _stateGate )
		{
			_shutdownPreservingDownload = false;
			_activeDownloadCheckpoint = checkpoint;
		}
		return handler;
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

	private void EndDownloadSession(
		OperationPauseController? pause,
		Action<OperationPauseState>? handler,
		DownloadCheckpointTracker? checkpoint )
	{
		if( pause is not null && handler is not null )
			pause.StateChanged -= handler;
		lock( _stateGate )
		{
			if( ReferenceEquals( _activeDownloadCheckpoint, checkpoint ) )
				_activeDownloadCheckpoint = null;
			_shutdownPreservingDownload = false;
		}
		reporter.Complete();
		ResumableDownloadChanged?.Invoke();
	}

	private async Task<bool> DownloadLatestAsync(
		IReadOnlyList<int> entryIds,
		CancellationToken token,
		OperationPauseController? pause = null,
		DownloadCheckpointTracker? checkpoint = null )
	{
		await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );

		Log( StatusMessage.FOUND, $"{entryIds.Count} entries" );
		Log( StatusMessage.PROCESSING, "Retrieving all latest versions associated with entries..." );

		HpVersion[]? versions = await DownloadOperations.GetLatestVersionsAsync(
			entryIds, excludedFields: null, token: token, includedFields: LatestVersionIncludedFields, log: Log, pause: pause ).ConfigureAwait( false );
		reporter.SetTotal( versions?.Length ?? 0 );

		if( versions is not { Length: > 0 } )
		{
			checkpoint?.Clear();
			reporter.Complete();
			await reporter.NotifyAsync( "Cancelled Download... No Versions to Process" ).ConfigureAwait( false );
			return false;
		}

		Log( StatusMessage.INFO, $"Retrieved {versions.Length} version(s); checking local files..." );

		DownloadOperations.DownloadSummary summary = new();
		try
		{
			await TransferAsync( versions, versions.Length, summary, logStart: true, pause, checkpoint, token ).ConfigureAwait( false );
		}
		catch( Exception e ) when( e is not OperationCanceledException )
		{
			Log( StatusMessage.ERROR, $"download failed: {e}" );
			await reporter.NotifyAsync( $"Download failed: {e.Message}", "Get Latest" ).ConfigureAwait( false );
			return false;
		}
		return await ReportDownloadAsync( summary, checkpoint, "Get Latest", listKeptOnFailure: true ).ConfigureAwait( false );
	}

	/// <summary>
	/// Skips <paramref name="versions"/> that are already up to date locally and downloads the rest in adaptive batches,
	/// recording each finished file in <paramref name="checkpoint"/>.
	/// </summary>
	private async Task TransferAsync(
		HpVersion[] versions,
		int totalCount,
		DownloadOperations.DownloadSummary summary,
		bool logStart,
		OperationPauseController? pause,
		DownloadCheckpointTracker? checkpoint,
		CancellationToken token )
	{
		await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );

		List<HpVersion> toDownload = await DownloadOperations.FilterVersionsToDownloadAsync(
			versions,
			token,
			summary,
			log: Log,
			onProgress: ( processed, skipped ) => reporter.Advance( processed, skipped ) ).ConfigureAwait( false );
		if( toDownload.Count == 0 )
			return;

		checkpoint?.SetResolvedVersions( toDownload, totalCount, summary.Skipped );

		await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );

		int maxBatchCount = Math.Clamp(
			OdooDefaults.Instance.DownloadBatchSize,
			1,
			AdaptiveTransferController.MaxAdaptiveBatchCount );
		AdaptiveTransferController controller = new( maxBatchCount );

		if( logStart )
		{
			long totalBytes = 0;
			for( int i = 0; i < toDownload.Count; i++ )
				totalBytes += Math.Max( 0, (long)( toDownload[ i ].file_size ?? 0 ) );
			Log(
				StatusMessage.INFO,
				$"Downloading {toDownload.Count} file(s) ({ByteSize.Format( totalBytes )}, {summary.Skipped} skipped; adaptive ≤{maxBatchCount} files / {ByteSize.Format( controller.CurrentBatchBytes )} targeting {AdaptiveTransferController.TargetRpcSeconds:F0}s/RPC)..." );
		}

		reporter.BeginDownloadTransfer();
		try
		{
			await DownloadOperations.DownloadAdaptiveAsync(
				toDownload,
				token,
				summary,
				maxBatchCount: maxBatchCount,
				maxConcurrency: OdooDefaults.Instance.ConcurrencySize,
				log: Log,
				onProgress: ( processed, skipped ) => reporter.Advance( processed, skipped ),
				onBytesDownloaded: bytes => reporter.AddDownloadedBytes( bytes ),
				controller: controller,
				pause: pause,
				onVersionCompleted: ( vid, bytes ) => checkpoint?.MarkVersionCompleted( vid, bytes ) ).ConfigureAwait( false );
		}
		finally
		{
			reporter.EndDownloadTransfer();
		}
	}

	/// <summary>
	/// Saves the unfinished files for resume (or clears the checkpoint), completes the operation and tells the user how it went.
	/// Returns true when every file was downloaded.
	/// </summary>
	private async Task<bool> ReportDownloadAsync(
		DownloadOperations.DownloadSummary summary,
		DownloadCheckpointTracker? checkpoint,
		string caption,
		bool listKeptOnFailure )
	{
		if( summary.Failed.IsEmpty )
			checkpoint?.Clear();
		else if( checkpoint is { Enabled: true } && !summary.FailedIds.IsEmpty )
		{
			checkpoint.SaveFailedOnly( summary.FailedIds );
			Log( StatusMessage.INFO, $"{summary.FailedIds.Count} unfinished file(s) saved for resume." );
		}
		else
			checkpoint?.Clear();

		reporter.Complete();

		string kept = summary.KeptLocalChanges.IsEmpty
			? ""
			: $"\n{summary.KeptLocalChanges.Count} file(s) with local changes were kept, not overwritten:\n"
				+ string.Join( "\n", summary.KeptLocalChanges.Take( 15 ) );
		if( summary.Failed.IsEmpty )
		{
			await reporter.NotifyAsync( $"Completed! {summary.Downloaded} downloaded, {summary.Skipped - summary.KeptLocalChanges.Count} already up to date.{kept}" ).ConfigureAwait( false );
			return true;
		}

		string[] failed = [ .. summary.Failed ];
		await reporter.NotifyAsync(
			$"Completed with {failed.Length} file(s) NOT downloaded ({summary.Downloaded} downloaded, {summary.Skipped} up to date):\n"
				+ string.Join( "\n", failed.Take( 15 ) )
				+ ( failed.Length > 15 ? $"\n...and {failed.Length - 15} more (see the status log)" : "" ) + ( listKeptOnFailure ? kept : "" ),
			caption ).ConfigureAwait( false );
		return false;
	}

	public Task<bool> ResumeDownloadAsync()
		=> ResumeDownloadAsync( CancellationToken.None );

	public async Task<bool> ResumeDownloadAsync( CancellationToken externalToken )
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
		using IDisposable operationLease = AcquireOperationLock( "Resume Download" );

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

		bool succeeded = false;
		bool completed = await RunDownloadSessionAsync(
			"Resume Download",
			() => new DownloadCheckpointTracker(
				_resumeStore,
				enabled: true,
				accountKey: state.AccountKey,
				vaultPath: state.VaultPath,
				operationKind: state.OperationKind,
				label: state.Label,
				pendingEntryIds: null,
				checkoutEntryIds: state.CheckoutEntryIds,
				existingState: state ),
			async ( pause, checkpoint, token ) =>
			{
				HpVersion[] versions = await PdmDependencyQueries.FetchVersionsByIdsChunkedAsync( state.RemainingVersionIds, LatestVersionIncludedFields, pause, token ).ConfigureAwait( false );
				if( versions.Length == 0 )
				{
					checkpoint?.Clear();
					succeeded = true;
					reporter.Complete();
					await reporter.NotifyAsync( "Completed! All remaining files were already up to date." ).ConfigureAwait( false );
					return;
				}

				if( string.Equals( state.OperationKind, DownloadResumeKind.DownloadVersions, StringComparison.Ordinal ) )
					await PdmDependencyQueries.PopulateEntryCheckoutOwnershipAsync( versions, token ).ConfigureAwait( false );

				DownloadOperations.DownloadSummary summary = new();
				await TransferAsync( versions, Math.Max( state.TotalCount, versions.Length ), summary, logStart: false, pause, checkpoint, token ).ConfigureAwait( false );
				succeeded = await ReportDownloadAsync( summary, checkpoint, "Resume Download", listKeptOnFailure: false ).ConfigureAwait( false );
			},
			beforeRun: () =>
			{
				int initialProcessed = Math.Max( 0, state.CompletedCount - state.SkippedCount );
				reporter.RestoreProgress( Math.Max( state.TotalCount, state.RemainingVersionIds.Length ), initialProcessed, state.SkippedCount, state.DownloadedBytes );
				Log( StatusMessage.INFO, $"Resuming saved download ({state.RemainingVersionIds.Length} remaining version(s))..." );
			},
			externalToken: externalToken ).ConfigureAwait( false );
		if( !completed || !succeeded )
			return false;

		if( string.Equals( state.OperationKind, DownloadResumeKind.CheckoutLatest, StringComparison.Ordinal ) && state.CheckoutEntryIds.Length > 0 )
			await ChangeCheckoutAsync( state.CheckoutEntryIds, checkout: true, includeDependencies: false, revertLocalChanges: false, preExpandedIds: null, externalToken ).ConfigureAwait( false );
		return true;
	}

	public Task<VersionDownloadPlan?> PlanVersionDownloadAsync( int versionId )
		=> PlanVersionDownloadAsync( versionId, CancellationToken.None );

	public async Task<VersionDownloadPlan?> PlanVersionDownloadAsync( int versionId, CancellationToken token )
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
		Result<IReadOnlyList<int>> dependencies = await DownloadOperations.GetVersionListAsync( [ versionId ], token ).ConfigureAwait( false );
		if( !dependencies.Ok )
			Log( StatusMessage.WARNING, $"Dependencies of version {versionId} could not be listed: {dependencies.Error}" );
		IReadOnlyList<int> versionIds = [ .. dependencies.ValueOr( [] ).Append( versionId ).Distinct() ];

		return new VersionDownloadPlan( version, entry?.latest_version_id == versionId, versionIds );
	}

	public Task<IReadOnlyList<int>> DownloadVersionsAsync( IReadOnlyList<int> versionIds )
		=> DownloadVersionsAsync( versionIds, CancellationToken.None );

	public async Task<IReadOnlyList<int>> DownloadVersionsAsync( IReadOnlyList<int> versionIds, CancellationToken externalToken )
	{
		externalToken.ThrowIfCancellationRequested();
		if( versionIds is null or { Count: 0 } )
		{
			_operationLock.ThrowIfLockedByOther( "Download Versions" );
			return [];
		}

		int[] requestedIds = [ .. versionIds.Where( static id => id > 0 ).Distinct() ];
		if( requestedIds.Length == 0 )
		{
			_operationLock.ThrowIfLockedByOther( "Download Versions" );
			return [];
		}
		using IDisposable operationLease = AcquireOperationLock( "Download Versions" );

		List<HpVersion> failed = [];
		bool completed = await RunDownloadSessionAsync(
			"Download Versions",
			() =>
			{
				DownloadCheckpointTracker checkpoint = new(
					_resumeStore,
					enabled: true,
					accountKey: CurrentAccountKey(),
					vaultPath: HackDefaults.Instance?.PwaPathAbsolute ?? string.Empty,
					operationKind: DownloadResumeKind.DownloadVersions,
					label: "Download Versions",
					existingState: new DownloadResumeState
					{
						TotalCount = requestedIds.Length,
						RemainingVersionIds = requestedIds,
					} );
				checkpoint.FlushSync();
				return checkpoint;
			},
			async ( pause, checkpoint, token ) =>
			{
				HpVersion[] versions = await PdmDependencyQueries.FetchVersionsByIdsChunkedAsync( requestedIds, LatestVersionIncludedFields, pause, token ).ConfigureAwait( false );
				reporter.SetTotal( versions.Length );
				if( versions.Length == 0 )
				{
					checkpoint?.Clear();
					return;
				}

				await PdmDependencyQueries.PopulateEntryCheckoutOwnershipAsync( versions, token ).ConfigureAwait( false );

				checkpoint?.SetResolvedVersions( versions, versions.Length, skippedDelta: 0 );
				reporter.BeginDownloadTransfer();
				try
				{
					failed = await versions.DownloadAllAsync(
						token,
						pause: pause,
						onVersionCompleted: ( vid, bytes ) => checkpoint?.MarkVersionCompleted( vid, bytes ),
						onProgress: ( processed, skipped ) => reporter.Advance( processed, skipped ),
						onBytesDownloaded: bytes => reporter.AddDownloadedBytes( bytes ),
						log: Log ).ConfigureAwait( false );
				}
				finally
				{
					reporter.EndDownloadTransfer();
				}

				int[] failedIds = failed.Ids();
				if( failedIds.Length == 0 )
					checkpoint?.Clear();
				else if( checkpoint is { Enabled: true } )
					checkpoint.SaveFailedOnly( failedIds );
				else
					checkpoint?.Clear();
			},
			externalToken: externalToken ).ConfigureAwait( false );
		return completed ? failed.Ids() : [];
	}
}
