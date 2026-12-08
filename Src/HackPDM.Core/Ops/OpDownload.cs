using System.Collections.Concurrent;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;

namespace HackPDM.Core.Ops;

/// <summary>Dependency resolution, RAM-aware batching, checksum guards, and parallel version downloads (Prep -> Execute -> Finish).</summary>
public static class OpDownload
{
	private const int DependencyTimeoutMs = 1_000_000;
	private const int MetadataChunkSize = 2000;

	internal static readonly string[] LatestVersionIncludedFields =
	[
		nameof( HpVersion.id ),
		nameof( HpVersion.name ),
		nameof( HpVersion.checksum ),
		nameof( HpVersion.file_size ),
		nameof( HpVersion.windows_complete_name ),
		nameof( HpVersion.entry_id ),
		nameof( HpVersion.checkout_user ),
	];

	public static long MaxBatchBytes { get; set; } = TransferThrottle.MaxAdaptiveBatchBytes;
	public static long MinThroughputBytesPerSecond
	{
		get => ContentTransfer.MinThroughputBytesPerSecond;
		set => ContentTransfer.MinThroughputBytesPerSecond = value;
	}
	public static int MaxAttempts { get; set; } = 3;

	public static LatestOp Latest { get; } = new();
	public static VersionsOp Versions { get; } = new();

	public sealed class CheckpointSlot
	{
		internal DownloadCheckpointTracker? Tracker;
	}

	public readonly record struct LatestRequest(
		IReadOnlyList<int>? EntryIds = null,
		IReadOnlyList<int>? PreExpandedIds = null,
		DownloadResumeState? ResumeState = null,
		string Caption = "Get Latest",
		CheckpointSlot? Checkpoint = null )
	{
		internal bool IsResume => ResumeState is not null;
	}

	public readonly record struct LatestPlan(
		bool IsResume,
		string Caption,
		IReadOnlyList<int>? ExpandedIds,
		HpVersion[] Versions,
		List<HpVersion> ToDownload,
		DownloadSummary Summary,
		int TotalCount,
		bool NoVersionsFound,
		CheckpointSlot? Checkpoint );

	public readonly record struct LatestOutcome(
		bool IsResume,
		bool Succeeded,
		bool NoVersionsFound,
		bool ThrewAndNotified,
		IReadOnlyList<int>? ExpandedIds,
		DownloadSummary Summary,
		string Caption,
		CheckpointSlot? Checkpoint );

	public readonly record struct LatestResult( bool Succeeded, IReadOnlyList<int>? ExpandedIds );

	public readonly record struct VersionsRequest( int[] RequestedIds, CheckpointSlot? Checkpoint );

	public readonly record struct VersionsPlan( HpVersion[] Versions, CheckpointSlot? Checkpoint );

	public sealed class DownloadSummary
	{
		private int _downloaded;
		private int _skipped;

		public int Downloaded => _downloaded;
		public int Skipped => _skipped;
		public ConcurrentQueue<string> Failed { get; } = new();
		public ConcurrentQueue<string> KeptLocalChanges { get; } = new();
		internal ConcurrentBag<int> FailedIds { get; } = [];

		internal void AddDownloaded() => Interlocked.Increment( ref _downloaded );
		internal void AddSkipped() => Interlocked.Increment( ref _skipped );
	}

	public sealed class LatestOp : IOp<LatestRequest, LatestPlan, LatestOutcome, LatestResult>
	{
		public async ValueTask<LatestPlan> PrepAsync( LatestRequest request, OpContext context )
		{
			await context.WaitIfPausedAsync().ConfigureAwait( false );

			DownloadSummary summary = new();
			if( request.ResumeState is { } saved )
			{
				HpVersion[] versions = await QueryDependencies.FetchVersionsByIdsChunkedAsync(
					saved.RemainingVersionIds,
					LatestVersionIncludedFields,
					context.Pause,
					context.Token ).ConfigureAwait( false );
				if( versions.Length == 0 )
					return new LatestPlan( true, request.Caption, null, [], [], summary, 0, NoVersionsFound: true, request.Checkpoint );

				if( string.Equals( saved.OperationKind, DownloadResumeKind.DownloadVersions, StringComparison.Ordinal ) )
					await QueryDependencies.PopulateEntryCheckoutOwnershipAsync( versions, context.Token ).ConfigureAwait( false );

				List<HpVersion> resumeToDownload = await FilterVersionsAsync( versions, summary, context ).ConfigureAwait( false );
				return new LatestPlan(
					IsResume: true,
					request.Caption,
					ExpandedIds: null,
					versions,
					resumeToDownload,
					summary,
					Math.Max( saved.TotalCount, versions.Length ),
					NoVersionsFound: false,
					request.Checkpoint );
			}

			IReadOnlyList<int> entryIds = request.EntryIds ?? [];
			IReadOnlyList<int> ids = request.PreExpandedIds
				?? await ExpandWithLoggingAsync( entryIds, context ).ConfigureAwait( false );

			await context.WaitIfPausedAsync().ConfigureAwait( false );
			context.Log( StatusMessage.FOUND, $"{ids.Count} entries" );
			context.Log( StatusMessage.PROCESSING, "Retrieving all latest versions associated with entries..." );

			HpVersion[]? fetched = await GetLatestVersionsAsync(
				ids, excludedFields: null, token: context.Token, includedFields: LatestVersionIncludedFields, log: context.Log, pause: context.Pause ).ConfigureAwait( false );
			context.Reporter.SetTotal( fetched?.Length ?? 0 );

			if( fetched is not { Length: > 0 } )
				return new LatestPlan( false, request.Caption, ids, [], [], summary, 0, NoVersionsFound: true, request.Checkpoint );

			context.Log( StatusMessage.INFO, $"Retrieved {fetched.Length} version(s); checking local files..." );
			List<HpVersion> toDownload = await FilterVersionsAsync( fetched, summary, context ).ConfigureAwait( false );
			return new LatestPlan(
				IsResume: false,
				request.Caption,
				ids,
				fetched,
				toDownload,
				summary,
				fetched.Length,
				NoVersionsFound: false,
				request.Checkpoint );
		}

		public async Task<LatestOutcome> ExecuteAsync( LatestPlan plan, OpContext context )
		{
			if( plan.NoVersionsFound )
			{
				return new LatestOutcome(
					plan.IsResume,
					Succeeded: plan.IsResume,
					NoVersionsFound: true,
					ThrewAndNotified: false,
					plan.ExpandedIds,
					plan.Summary,
					plan.Caption,
					plan.Checkpoint );
			}

			if( plan.ToDownload.Count > 0 )
			{
				try
				{
					await TransferResolvedAsync(
						plan.ToDownload,
						plan.TotalCount,
						plan.Summary,
						logStart: !plan.IsResume,
						context,
						plan.Checkpoint?.Tracker ).ConfigureAwait( false );
				}
				catch( Exception ex ) when( ex is not OperationCanceledException && !plan.IsResume )
				{
					context.Log( StatusMessage.ERROR, $"download failed: {ex}" );
					await context.Reporter.NotifyAsync( $"Download failed: {ex.Message}", plan.Caption ).ConfigureAwait( false );
					return new LatestOutcome(
						plan.IsResume,
						Succeeded: false,
						NoVersionsFound: false,
						ThrewAndNotified: true,
						plan.ExpandedIds,
						plan.Summary,
						plan.Caption,
						plan.Checkpoint );
				}
			}

			return new LatestOutcome(
				plan.IsResume,
				Succeeded: true,
				NoVersionsFound: false,
				ThrewAndNotified: false,
				plan.ExpandedIds,
				plan.Summary,
				plan.Caption,
				plan.Checkpoint );
		}

		public async ValueTask<LatestResult> FinishAsync( LatestOutcome outcome, OpContext context )
		{
			DownloadCheckpointTracker? checkpoint = outcome.Checkpoint?.Tracker;
			if( outcome.NoVersionsFound )
			{
				checkpoint?.Clear();
				context.Reporter.Complete();
				string notice = outcome.IsResume
					? "Completed! All remaining files were already up to date."
					: "Cancelled Download... No Versions to Process";
				await context.Reporter.NotifyAsync( notice ).ConfigureAwait( false );
				return new LatestResult( outcome.IsResume, outcome.ExpandedIds );
			}

			if( outcome.ThrewAndNotified )
				return new LatestResult( false, outcome.ExpandedIds );

			bool reportedOk = await ReportDownloadAsync(
				outcome.Summary,
				checkpoint,
				context,
				outcome.Caption,
				listKeptOnFailure: !outcome.IsResume ).ConfigureAwait( false );
			return new LatestResult( outcome.Succeeded && reportedOk, outcome.ExpandedIds );
		}

		private static async Task<IReadOnlyList<int>> ExpandWithLoggingAsync( IReadOnlyList<int> entryIds, OpContext context )
		{
			context.Log( StatusMessage.INFO, $"Finding Entry Dependencies for {entryIds.Count} entries..." );
			return await QueryDependencies.ExpandWithDependenciesAsync( entryIds, context.Log, context.Token, context.Pause ).ConfigureAwait( false );
		}

		private static Task<List<HpVersion>> FilterVersionsAsync( HpVersion[] versions, DownloadSummary summary, OpContext context )
			=> FilterVersionsToDownloadAsync(
				versions,
				context.Token,
				summary,
				log: context.Log,
				onProgress: ( processed, skipped ) => context.Reporter.Advance( processed, skipped ) );
	}

	public sealed class VersionsOp : IOp<VersionsRequest, VersionsPlan, int[], IReadOnlyList<int>>
	{
		public async ValueTask<VersionsPlan> PrepAsync( VersionsRequest request, OpContext context )
		{
			await context.WaitIfPausedAsync().ConfigureAwait( false );
			HpVersion[] versions = await QueryDependencies.FetchVersionsByIdsChunkedAsync(
				request.RequestedIds, LatestVersionIncludedFields, context.Pause, context.Token ).ConfigureAwait( false );
			context.Reporter.SetTotal( versions.Length );
			if( versions.Length > 0 )
				await QueryDependencies.PopulateEntryCheckoutOwnershipAsync( versions, context.Token ).ConfigureAwait( false );
			return new VersionsPlan( versions, request.Checkpoint );
		}

		public async Task<int[]> ExecuteAsync( VersionsPlan plan, OpContext context )
		{
			DownloadCheckpointTracker? checkpoint = plan.Checkpoint?.Tracker;
			if( plan.Versions.Length == 0 )
			{
				checkpoint?.Clear();
				return [];
			}

			checkpoint?.SetResolvedVersions( plan.Versions, plan.Versions.Length, skippedDelta: 0 );
			context.Reporter.BeginDownloadTransfer();
			try
			{
				List<HpVersion> failed = await plan.Versions.DownloadAllAsync(
					context.Token,
					pause: context.Pause,
					onVersionCompleted: ( vid, bytes ) => checkpoint?.MarkVersionCompleted( vid, bytes ),
					onProgress: ( processed, skipped ) => context.Reporter.Advance( processed, skipped ),
					onBytesDownloaded: bytes => context.Reporter.AddDownloadedBytes( bytes ),
					log: context.Log ).ConfigureAwait( false );
				return failed.Ids();
			}
			finally
			{
				context.Reporter.EndDownloadTransfer();
			}
		}

		public ValueTask<IReadOnlyList<int>> FinishAsync( int[] outcome, OpContext context )
			=> ValueTask.FromResult<IReadOnlyList<int>>( outcome );
	}

	public static Task<Result<IReadOnlyList<int>>> GetAllEntriesAndDependenciesListAsync( IReadOnlyList<int> versionIds, CancellationToken token = default )
		=> OdooRpc.ExecuteAsync<IReadOnlyList<int>>( HpVersion.ModelName, "get_recursive_dependency_entries", [ versionIds ], DependencyTimeoutMs, token );

	public static Task<Result<IReadOnlyList<int>>> GetAllEntriesAndDependenciesByEntriesAsync( IReadOnlyList<int> entryIds, CancellationToken token = default )
		=> OdooRpc.ExecuteAsync<IReadOnlyList<int>>( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries", [ entryIds ], DependencyTimeoutMs, token );

	public static Task<Result<IReadOnlyList<int>>> GetVersionListAsync( IReadOnlyList<int> versionIds, CancellationToken token = default )
		=> OdooRpc.ExecuteAsync<IReadOnlyList<int>>( HpVersion.ModelName, "get_recursive_dependency_versions", [ versionIds ], DependencyTimeoutMs, token );

	public static long EffectiveBatchBytes( long? requestedMaxBytes = null )
		=> TransferThrottle.EffectiveBatchBytes( requestedMaxBytes ?? MaxBatchBytes );

	public static int EffectiveConcurrency( int requestedConcurrency )
		=> TransferThrottle.EffectiveConcurrency( requestedConcurrency );

	public static int ContentsTimeoutMs( long fileBytes, int attempt = 1 )
		=> ContentTransfer.TimeoutMs( fileBytes, attempt );

	public static async Task<HpVersion[]?> GetLatestVersionsAsync(
		IReadOnlyList<int> entryIDs,
		string[]? excludedFields = null,
		CancellationToken token = default,
		string[]? includedFields = null,
		Action<StatusMessage, string>? log = null,
		OperationPauseController? pause = null )
	{
		excludedFields ??= HpVersion.UsualExcludedFields;
		int fetchedEntries = 0;
		HpVersion[]?[] pages = await OdooRpc.FetchChunksAsync(
			entryIDs,
			MetadataChunkSize,
			pause,
			async ( chunk, ct ) =>
			{
				HpVersion[]? page = await HpEntry.GetRelatedRecordByIdsAsync<HpVersion>(
					chunk,
					nameof( HpEntry.latest_version_id ),
					includedFields is null ? excludedFields : null,
					includedFields: includedFields,
					token: ct ).ConfigureAwait( false );
				if( entryIDs.Count > MetadataChunkSize )
				{
					int done = Interlocked.Add( ref fetchedEntries, chunk.Count );
					log?.Invoke( StatusMessage.PROCESSING, $"Retrieved version metadata for {done}/{entryIDs.Count} entries..." );
				}
				return page;
			},
			token ).ConfigureAwait( false );
		if( pages.Length == 1 )
			return pages[ 0 ];
		HpVersion[] all = OdooRpc.Flatten( pages );
		return all.Length == 0 ? null : all;
	}

	/// <summary>
	/// Downloads pre-filtered versions using interleaved dispatch (large files interleaved with medium
	/// and small inline batches) and an adaptive controller targeting ~2s per RPC for both batches and chunks.
	/// </summary>
	public static Task DownloadAdaptiveAsync(
		IReadOnlyList<HpVersion> versions,
		CancellationToken cToken,
		DownloadSummary summary,
		int maxBatchCount = TransferThrottle.MaxAdaptiveBatchCount,
		int maxConcurrency = 2,
		Action<StatusMessage, string>? log = null,
		Action<int, int>? onProgress = null,
		Action<long>? onBytesDownloaded = null,
		TransferThrottle? controller = null,
		OperationPauseController? pause = null,
		Action<int, long>? onVersionCompleted = null )
		=> VersionFileService.DownloadAdaptiveCoreAsync(
			versions,
			cToken,
			onSucceeded: ( version, bytes ) =>
			{
				summary.AddDownloaded();
				if( version.id is int id and > 0 )
					onVersionCompleted?.Invoke( id, bytes );
			},
			onFailed: ( version, reason ) =>
			{
				if( version.id is int id and > 0 )
					summary.FailedIds.Add( id );
				summary.Failed.Enqueue( $"{VersionFileService.DisplayPath( version )}: {reason}" );
			},
			maxBatchCount,
			maxConcurrency,
			MaxAttempts,
			log,
			onProgress,
			onBytesDownloaded,
			controller,
			pause );

	public static async Task<List<HpVersion>> FilterVersionsToDownloadAsync(
		IReadOnlyList<HpVersion> versions,
		CancellationToken cToken,
		DownloadSummary summary,
		Action<StatusMessage, string>? log = null,
		Action<int, int>? onProgress = null )
	{
		if( versions.Count == 0 )
			return [];

		HpVersion?[] directDownloads = new HpVersion?[ versions.Count ];
		(HpVersion Version, string LocalChecksum)?[] changedCandidates = new (HpVersion, string)?[ versions.Count ];
		DeltaProgressCoalescer progress = new( onProgress );

		int diskParallelism = Math.Clamp( Environment.ProcessorCount, 2, 8 );
		Parallel.For(
			0,
			versions.Count,
			new ParallelOptions { MaxDegreeOfParallelism = diskParallelism, CancellationToken = cToken },
			i =>
			{
				HpVersion version = versions[ i ];
				if( TryClassifyVersion( version, summary, log, progress, out (HpVersion Version, string LocalChecksum)? candidate ) )
					directDownloads[ i ] = version;
				else if( candidate is { } changed )
					changedCandidates[ i ] = changed;
			} );

		List<HpVersion> result = new( versions.Count );
		List<(HpVersion Version, string LocalChecksum)> changedLocalCandidates = [];
		for( int i = 0; i < versions.Count; i++ )
		{
			if( directDownloads[ i ] is { } v )
				result.Add( v );
			else if( changedCandidates[ i ] is { } c )
				changedLocalCandidates.Add( c );
		}

		if( changedLocalCandidates.Count > 0 )
		{
			List<HpVersion> verified = await ResolveChangedLocalCandidatesAsync(
				changedLocalCandidates, cToken, summary, log, progress ).ConfigureAwait( false );
			result.AddRange( verified );
		}

		progress.Flush();
		int upToDate = summary.Skipped - summary.KeptLocalChanges.Count;
		if( upToDate > 0 )
			log?.Invoke( StatusMessage.FOUND, $"Skipped {upToDate} up-to-date file(s)." );

		return result;
	}

	internal static void SaveOrClearCheckpoint(
		DownloadCheckpointTracker? checkpoint,
		IReadOnlyCollection<int> failedIds,
		Action<StatusMessage, string>? log,
		bool logSaved )
	{
		if( failedIds.Count > 0 && checkpoint is { Enabled: true } )
		{
			checkpoint.SaveFailedOnly( failedIds );
			if( logSaved )
				log?.Invoke( StatusMessage.INFO, $"{failedIds.Count} unfinished file(s) saved for resume." );
		}
		else
		{
			checkpoint?.Clear();
		}
	}

	private static async Task TransferResolvedAsync(
		List<HpVersion> toDownload,
		int totalCount,
		DownloadSummary summary,
		bool logStart,
		OpContext context,
		DownloadCheckpointTracker? checkpoint )
	{
		checkpoint?.SetResolvedVersions( toDownload, totalCount, summary.Skipped );
		await context.WaitIfPausedAsync().ConfigureAwait( false );

		int maxBatchCount = Math.Clamp(
			OdooDefaults.Instance.DownloadBatchSize,
			1,
			TransferThrottle.MaxAdaptiveBatchCount );
		TransferThrottle controller = new( maxBatchCount );

		if( logStart )
		{
			long totalBytes = 0;
			for( int i = 0; i < toDownload.Count; i++ )
				totalBytes += Math.Max( 0, (long)( toDownload[ i ].file_size ?? 0 ) );
			context.Log(
				StatusMessage.INFO,
				$"Downloading {toDownload.Count} file(s) ({ByteSize.Format( totalBytes )}, {summary.Skipped} skipped; adaptive ≤{maxBatchCount} files / {ByteSize.Format( controller.CurrentBatchBytes )} targeting {TransferThrottle.TargetRpcSeconds:F0}s/RPC)..." );
		}

		context.Reporter.BeginDownloadTransfer();
		try
		{
			await DownloadAdaptiveAsync(
				toDownload,
				context.Token,
				summary,
				maxBatchCount: maxBatchCount,
				maxConcurrency: OdooDefaults.Instance.ConcurrencySize,
				log: context.Log,
				onProgress: ( processed, skipped ) => context.Reporter.Advance( processed, skipped ),
				onBytesDownloaded: bytes => context.Reporter.AddDownloadedBytes( bytes ),
				controller: controller,
				pause: context.Pause,
				onVersionCompleted: ( vid, bytes ) => checkpoint?.MarkVersionCompleted( vid, bytes ) ).ConfigureAwait( false );
		}
		finally
		{
			context.Reporter.EndDownloadTransfer();
		}
	}

	private static async Task<bool> ReportDownloadAsync(
		DownloadSummary summary,
		DownloadCheckpointTracker? checkpoint,
		OpContext context,
		string caption,
		bool listKeptOnFailure )
	{
		SaveOrClearCheckpoint( checkpoint, summary.FailedIds, context.Log, logSaved: true );
		context.Reporter.Complete();

		string kept = summary.KeptLocalChanges.IsEmpty
			? ""
			: $"\n{summary.KeptLocalChanges.Count} file(s) with local changes were kept, not overwritten:\n"
				+ string.Join( "\n", summary.KeptLocalChanges.Take( 15 ) );
		if( summary.Failed.IsEmpty )
		{
			await context.Reporter.NotifyAsync( $"Completed! {summary.Downloaded} downloaded, {summary.Skipped - summary.KeptLocalChanges.Count} already up to date.{kept}" ).ConfigureAwait( false );
			return true;
		}

		string[] failed = [ .. summary.Failed ];
		await context.Reporter.NotifyAsync(
			$"Completed with {failed.Length} file(s) NOT downloaded ({summary.Downloaded} downloaded, {summary.Skipped} up to date):\n"
				+ string.Join( "\n", failed.Take( 15 ) )
				+ ( failed.Length > 15 ? $"\n...and {failed.Length - 15} more (see the status log)" : "" ) + ( listKeptOnFailure ? kept : "" ),
			caption ).ConfigureAwait( false );
		return false;
	}

	private static bool RecordSkipped( DownloadSummary summary, DeltaProgressCoalescer progress )
	{
		summary.AddSkipped();
		progress.Report( 0, 1 );
		return false;
	}

	private static bool TryClassifyVersion(
		HpVersion version,
		DownloadSummary summary,
		Action<StatusMessage, string>? log,
		DeltaProgressCoalescer progress,
		out (HpVersion Version, string LocalChecksum)? changedCandidate )
	{
		changedCandidate = null;
		if( VersionFileService.ExpectedChecksum( version ) is not { } expectedChecksum )
		{
			log?.Invoke( StatusMessage.ERROR, $"Checksum not found for version: {version.name}" );
			return RecordSkipped( summary, progress );
		}

		string? localPath = ResolveLocalPath( version );
		if( localPath is null )
		{
			log?.Invoke( StatusMessage.ERROR, $"Refused invalid or unsafe local path for version: {version.name}" );
			if( version.id is int badId and > 0 )
				summary.FailedIds.Add( badId );
			summary.Failed.Enqueue( $"{VersionFileService.DisplayPath( version )}: invalid or unsafe local path" );
			return RecordSkipped( summary, progress );
		}
		string? localChecksum = Checksums.OfFile( localPath );

		if( localChecksum is { Length: > 0 } && string.Equals( localChecksum, expectedChecksum, StringComparison.OrdinalIgnoreCase ) )
			return RecordSkipped( summary, progress );

		if( localChecksum is not null )
		{
			changedCandidate = ( version, localChecksum );
			return false;
		}

		return true;
	}

	private static async Task<List<HpVersion>> ResolveChangedLocalCandidatesAsync(
		List<(HpVersion Version, string LocalChecksum)> candidateList,
		CancellationToken cToken,
		DownloadSummary summary,
		Action<StatusMessage, string>? log,
		DeltaProgressCoalescer progress )
	{
		List<HpVersion> verified = [];
		HashSet<string> knownChecksumsByPath = await VersionFileService.FetchVaultChecksumsForPathsAsync(
			candidateList.Select( static c => ( c.Version, c.LocalChecksum, c.Version.windows_complete_name ) ).ToList(),
			cToken,
			log ).ConfigureAwait( false );
		foreach( (HpVersion version, string localChecksum) in candidateList )
		{
			cToken.ThrowIfCancellationRequested();
			string key = $"{version.windows_complete_name}\0{localChecksum}";
			if( !knownChecksumsByPath.Contains( key ) )
			{
				string shown = VersionFileService.DisplayPath( version );
				log?.Invoke(
					StatusMessage.WARNING,
					$"Kept local changes to {shown}: the local file is not a version from the vault, so it was not overwritten (commit it, or delete the local copy to get the vault's)" );
				summary.KeptLocalChanges.Enqueue( shown );
				RecordSkipped( summary, progress );
				continue;
			}

			verified.Add( version );
		}
		return verified;
	}

	private static string? ResolveLocalPath( HpVersion version )
		=> version.windows_complete_name is { Length: > 0 } complete
			? PwaPaths.ToAbsolute( complete )
			: PwaPaths.ResolveVaultSubpath( version.WinPathway, version.name, allowRoot: false );
}
