using System.Collections.Concurrent;

using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;

namespace HackPDM.Core.Ops;

/// <summary>Dependency resolution, RAM-aware batching, checksum guards, and parallel version downloads.</summary>
public static class OpDownload
{
	private const int DependencyTimeoutMs = 1_000_000;
	private const int MetadataChunkSize = 2000;

	internal static readonly string[] LatestVersionIncludedFields =
	[
		nameof( HpVersion.id ), nameof( HpVersion.name ), nameof( HpVersion.checksum ),
		nameof( HpVersion.file_size ), nameof( HpVersion.windows_complete_name ),
		nameof( HpVersion.entry_id ), nameof( HpVersion.checkout_user ),
		nameof( HpVersion.file_modify_stamp ),
	];

	public static long MaxBatchBytes { get; set; } = TransferThrottle.MaxAdaptiveBatchBytes;
	public static long MinThroughputBytesPerSecond
	{
		get => ContentTransfer.MinThroughputBytesPerSecond;
		set => ContentTransfer.MinThroughputBytesPerSecond = value;
	}
	public static int MaxAttempts { get; set; } = 3;

	public sealed class DownloadSummary
	{
		private int _downloaded;
		private int _skipped;

		public int Downloaded => this._downloaded;
		public int Skipped => this._skipped;
		public ConcurrentQueue<string> Failed { get; } = new();
		public ConcurrentQueue<string> KeptLocalChanges { get; } = new();
		internal ConcurrentBag<int> FailedIds { get; } = [];

		internal void AddDownloaded() => Interlocked.Increment( ref this._downloaded );
		internal void AddSkipped() => Interlocked.Increment( ref this._skipped );
	}

	private static void RestoreResumeProgress( DownloadResumeState? resumeState, OpContext context )
	{
		if( resumeState is not { } resume )
			return;
		int initialProcessed = Math.Max( 0, resume.CompletedCount - resume.SkippedCount );
		context.Reporter.RestoreProgress(
			Math.Max( resume.TotalCount, resume.RemainingVersionIds.Length ),
			initialProcessed, resume.SkippedCount, resume.DownloadedBytes );
		context.Log( StatusMessage.INFO,
			$"Resuming saved download ({resume.RemainingVersionIds.Length} remaining version(s))..." );
	}

	internal static async Task<(bool Succeeded, IReadOnlyList<int>? ExpandedIds)> RunLatestAsync(
		IReadOnlyList<int>? entryIds, DownloadResumeState? resumeState, string caption,
		Func<DownloadCheckpointTracker?> getCheckpoint, OpContext context )
	{
		bool isResume = resumeState is not null;
		RestoreResumeProgress( resumeState, context );

		await context.WaitIfPausedAsync().ConfigureAwait( false );
		DownloadSummary summary = new();
		IReadOnlyList<int>? expandedIds = null;
		HpVersion[]? versions;
		int totalCount;

		if( resumeState is { } saved ) {
			versions = await QueryDependencies.FetchVersionsChunkedAsync(
				saved.RemainingVersionIds, LatestVersionIncludedFields, pause: context.Pause,
				throwErrorPrefix: "Could not load saved download versions", token: context.Token, timeoutMs: 90_000 )
				.ConfigureAwait( false );
			totalCount = Math.Max( saved.TotalCount, versions.Length );
		} else {
			IReadOnlyList<int> requested = entryIds ?? [];
			context.Log( StatusMessage.INFO, $"Finding Entry Dependencies for {requested.Count} entries..." );
			expandedIds = await QueryDependencies.ExpandWithDependenciesAsync(
				requested, context.Log, context.Token, context.Pause ).ConfigureAwait( false );
			await context.WaitIfPausedAsync().ConfigureAwait( false );
			context.Log( StatusMessage.FOUND, $"{expandedIds.Count} entries" );
			context.Log( StatusMessage.PROCESSING, "Retrieving all latest versions associated with entries..." );
			versions = await GetLatestVersionsAsync(
				expandedIds, excludedFields: null, token: context.Token,
				includedFields: LatestVersionIncludedFields, log: context.Log, pause: context.Pause )
				.ConfigureAwait( false );
			totalCount = versions?.Length ?? 0;
			context.Reporter.SetTotal( totalCount );
		}

		DownloadCheckpointTracker? checkpoint = getCheckpoint();
		if( versions is not { Length: > 0 } ) {
			checkpoint?.Clear();
			context.Reporter.Complete();
			await context.Reporter.NotifyAsync( isResume
				? "Completed! All remaining files were already up to date."
				: "Cancelled Download... No Versions to Process" ).ConfigureAwait( false );
			return ( isResume, expandedIds );
		}

		if( !isResume )
			context.Log( StatusMessage.INFO, $"Retrieved {versions.Length} version(s); checking local files..." );

		List<HpVersion> toDownload = await FilterVersionsToDownloadAsync(
			versions, context.Token, summary, context.Log,
			( processed, skipped ) => context.Reporter.Advance( processed, skipped ) ).ConfigureAwait( false );

		if( toDownload.Count > 0 ) {
			try {
				await TransferResolvedAsync( toDownload, totalCount, summary, !isResume, expandedIds, context, checkpoint )
					.ConfigureAwait( false );
			} catch( Exception ex ) when( ex is not OperationCanceledException and not OdooException && !isResume ) {
				context.Log( StatusMessage.ERROR, $"download failed: {ex}" );
				await context.Reporter.NotifyAsync( $"Download failed: {ex.Message}", caption ).ConfigureAwait( false );
				return ( false, expandedIds );
			}
		}

		bool ok = await ReportDownloadAsync( summary, checkpoint, context, caption, listKeptOnFailure: !isResume )
			.ConfigureAwait( false );
		return ( ok, expandedIds );
	}

	internal static async Task<IReadOnlyList<int>> RunVersionsAsync(
		int[] requestedIds, Func<DownloadCheckpointTracker?> getCheckpoint, OpContext context,
		DownloadResumeState? resumeState = null )
	{
		RestoreResumeProgress( resumeState, context );
		await context.WaitIfPausedAsync().ConfigureAwait( false );
		HpVersion[] versions = await QueryDependencies.FetchVersionsChunkedAsync(
			requestedIds, LatestVersionIncludedFields, pause: context.Pause,
			throwErrorPrefix: "Could not load versions", token: context.Token, timeoutMs: 90_000 )
			.ConfigureAwait( false );
		if( resumeState is null )
			context.Reporter.SetTotal( versions.Length );

		DownloadCheckpointTracker? checkpoint = getCheckpoint();
		if( versions.Length == 0 ) {
			checkpoint?.Clear();
			return [];
		}

		await QueryDependencies.PopulateEntryCheckoutOwnershipAsync( versions, context.Token ).ConfigureAwait( false );
		checkpoint?.SetResolvedVersions( versions, versions.Length, skippedDelta: 0 );
		using DisposeAction _ = context.TrackTransfer( upload: false );
		List<HpVersion> failed = await versions.DownloadAllAsync(
			context.Token, pause: context.Pause,
			onVersionCompleted: ( vid, bytes ) => checkpoint?.MarkVersionCompleted( vid, bytes ),
			onProgress: ( processed, skipped ) => context.Reporter.Advance( processed, skipped ),
			onBytesDownloaded: bytes => context.Reporter.AddDownloadedBytes( bytes ),
			log: context.Log ).ConfigureAwait( false );
		int[] failedIds = failed.Ids();
		if( failedIds.Length > 0 )
			checkpoint?.SaveFailedOnly( failedIds );
		else
			checkpoint?.Clear();
		return failedIds;
	}

	internal static Task<Result<IReadOnlyList<int>>> QueryRecursiveDependenciesAsync(
		string method, IReadOnlyList<int> ids, CancellationToken token = default )
		=> OdooRpc.ExecuteAsync<IReadOnlyList<int>>( HpVersion.ModelName, method, [ ids ], DependencyTimeoutMs, token );

	public static Task<Result<IReadOnlyList<int>>> GetAllEntriesAndDependenciesListAsync(
		IReadOnlyList<int> versionIds, CancellationToken token = default )
		=> QueryRecursiveDependenciesAsync( "get_recursive_dependency_entries", versionIds, token );

	public static Task<Result<IReadOnlyList<int>>> GetAllEntriesAndDependenciesByEntriesAsync(
		IReadOnlyList<int> entryIds, CancellationToken token = default )
		=> QueryRecursiveDependenciesAsync( "get_recursive_dependency_entries_by_entries", entryIds, token );

	public static Task<Result<IReadOnlyList<int>>> GetVersionListAsync(
		IReadOnlyList<int> versionIds, CancellationToken token = default )
		=> QueryRecursiveDependenciesAsync( "get_recursive_dependency_versions", versionIds, token );

	public static int ContentsTimeoutMs( long fileBytes, int attempt = 1 )
		=> ContentTransfer.TimeoutMs( fileBytes, attempt );

	public static async Task<HpVersion[]?> GetLatestVersionsAsync(
		IReadOnlyList<int> entryIDs, string[]? excludedFields = null, CancellationToken token = default,
		string[]? includedFields = null, Action<StatusMessage, string>? log = null, OperationPauseController? pause = null )
	{
		excludedFields ??= HpVersion.UsualExcludedFields;
		int fetchedEntries = 0;
		HpVersion[] all = await OdooRpc.FetchFlatChunksAsync(
			entryIDs, MetadataChunkSize, pause,
			async ( chunk, ct ) => {
				Result<HpVersion[]> res = await Repository<HpEntry>.RelatedAsync<HpVersion>(
					chunk, nameof( HpEntry.latest_version_id ),
					new( includedFields is null ? excludedFields : null, includedFields ),
					token: ct ).ConfigureAwait( false );
				if( !res.Ok )
					throw new OdooException( $"Could not retrieve latest versions: {res.Error}" );
				if( entryIDs.Count > MetadataChunkSize ) {
					log?.Invoke( StatusMessage.PROCESSING,
						$"Retrieved version metadata for {Interlocked.Add( ref fetchedEntries, chunk.Count )}/{entryIDs.Count} entries..." );
				}
				return res.Value;
			}, token ).ConfigureAwait( false );
		return all.Length == 0 ? null : all;
	}

	public static Task DownloadAdaptiveAsync(
		IReadOnlyList<HpVersion> versions, CancellationToken cToken, DownloadSummary summary,
		int maxBatchCount = TransferThrottle.MaxAdaptiveBatchCount, int maxConcurrency = 2,
		Action<StatusMessage, string>? log = null, Action<int, int>? onProgress = null,
		Action<long>? onBytesDownloaded = null, TransferThrottle? controller = null,
		OperationPauseController? pause = null, Action<int, long>? onVersionCompleted = null )
		=> VersionFileService.DownloadAdaptiveCoreAsync(
			versions, cToken,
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
			maxBatchCount, maxConcurrency, MaxAttempts, log, onProgress, onBytesDownloaded, controller, pause );

	public static async Task<List<HpVersion>> FilterVersionsToDownloadAsync(
		IReadOnlyList<HpVersion> versions, CancellationToken cToken, DownloadSummary summary,
		Action<StatusMessage, string>? log = null, Action<int, int>? onProgress = null )
	{
		if( versions.Count == 0 )
			return [];

		DeltaProgressCoalescer progress = new( onProgress );
		(List<HpVersion> result, List<HpVersion> _) = await VersionFileService.FilterVersionsForDownloadAsync(
			versions, strictLatest: true,
			onSkip: ( reason, v, localPath ) => {
				switch( reason ) {
					case VersionSkipReason.MissingChecksum:
						log?.Invoke( StatusMessage.ERROR, $"Checksum not found for version: {v.name}" );
						RecordFilterFailure( summary, v, "checksum missing on server" );
						progress.Report( 1, 0 );
						break;
					case VersionSkipReason.BadPath:
						log?.Invoke( StatusMessage.ERROR, $"Refused invalid or unsafe local path for version: {v.name}" );
						RecordFilterFailure( summary, v, "invalid or unsafe local path" );
						progress.Report( 1, 0 );
						break;
					case VersionSkipReason.UnreadableLocal:
						log?.Invoke( StatusMessage.ERROR,
							$"Could not read local file '{localPath ?? v.name}' to verify local changes; skipping overwrite." );
						RecordFilterFailure( summary, v, "local file could not be read to verify local changes" );
						progress.Report( 1, 0 );
						break;
					case VersionSkipReason.ConflictRpcFailed:
						log?.Invoke( StatusMessage.ERROR,
							$"Could not verify local changes for '{localPath ?? v.name}'; skipping overwrite." );
						RecordFilterFailure( summary, v, "could not verify local changes against vault history" );
						progress.Report( 1, 0 );
						break;
					case VersionSkipReason.LocalModified:
						string shown = VersionFileService.DisplayPath( v );
						log?.Invoke( StatusMessage.WARNING,
							$"Kept local changes to {shown}: the local file is not a version from the vault, so it was not overwritten (commit it, or delete the local copy to get the vault's)" );
						summary.KeptLocalChanges.Enqueue( shown );
						summary.AddSkipped();
						progress.Report( 0, 1 );
						break;
					default:
						summary.AddSkipped();
						progress.Report( 0, 1 );
						break;
				}
			}, cToken, pause: null, log ).ConfigureAwait( false );

		progress.Flush();
		int upToDate = summary.Skipped - summary.KeptLocalChanges.Count;
		if( upToDate > 0 )
			log?.Invoke( StatusMessage.FOUND, $"Skipped {upToDate} up-to-date file(s)." );
		return result;
	}

	private static void RecordFilterFailure( DownloadSummary summary, HpVersion version, string reason )
	{
		if( version.id is int id and > 0 )
			summary.FailedIds.Add( id );
		summary.Failed.Enqueue( $"{VersionFileService.DisplayPath( version )}: {reason}" );
	}

	private static async Task TransferResolvedAsync(
		List<HpVersion> toDownload, int totalCount, DownloadSummary summary,
		bool logStart, IReadOnlyList<int>? expandedEntryIds, OpContext context, DownloadCheckpointTracker? checkpoint )
	{
		checkpoint?.SetResolvedVersions( toDownload, totalCount, summary.Skipped, expandedEntryIds );
		await context.WaitIfPausedAsync().ConfigureAwait( false );

		int maxBatchCount = VersionFileService.ClampedBatchSize();
		TransferThrottle controller = new( maxBatchCount );
		if( logStart ) {
			long totalBytes = toDownload.Sum( static v => Math.Max( 0L, v.file_size ?? 0L ) );
			context.Log( StatusMessage.INFO,
				$"Downloading {toDownload.Count} file(s) ({ByteSize.Format( totalBytes )}, {summary.Skipped} skipped; adaptive ≤{maxBatchCount} files / {ByteSize.Format( controller.CurrentBatchBytes )} targeting {TransferThrottle.TargetRpcSeconds:F0}s/RPC)..." );
		}

		using DisposeAction _ = context.TrackTransfer( upload: false );
		await DownloadAdaptiveAsync(
			toDownload, context.Token, summary, maxBatchCount, OdooDefaults.Instance.Lookups.ConcurrencySize, context.Log,
			( processed, skipped ) => context.Reporter.Advance( processed, skipped ),
			bytes => context.Reporter.AddDownloadedBytes( bytes ),
			controller, context.Pause,
			( vid, bytes ) => checkpoint?.MarkVersionCompleted( vid, bytes ) ).ConfigureAwait( false );
	}

	private static async Task<bool> ReportDownloadAsync(
		DownloadSummary summary, DownloadCheckpointTracker? checkpoint, OpContext context, string caption,
		bool listKeptOnFailure )
	{
		if( summary.FailedIds.Count > 0 && checkpoint is not null ) {
			checkpoint.SaveFailedOnly( summary.FailedIds );
			context.Log( StatusMessage.INFO, $"{summary.FailedIds.Count} unfinished file(s) saved for resume." );
		} else {
			checkpoint?.Clear();
		}

		context.Reporter.Complete();
		string kept = summary.KeptLocalChanges.IsEmpty
			? ""
			: $"\n{summary.KeptLocalChanges.Count} file(s) with local changes were kept, not overwritten:\n"
				+ string.Join( "\n", summary.KeptLocalChanges.Take( 15 ) );
		if( summary.Failed.IsEmpty )
		{
			int upToDate = summary.Skipped - summary.KeptLocalChanges.Count;
			await context.Reporter
				.NotifyAsync( $"Completed! {summary.Downloaded} downloaded, {upToDate} already up to date.{kept}" )
				.ConfigureAwait( false );
			return true;
		}

		string[] failed = [ .. summary.Failed ];
		string overflow = failed.Length > 15 ? $"\n...and {failed.Length - 15} more (see the status log)" : "";
		await context.Reporter.NotifyAsync(
			$"Completed with {failed.Length} file(s) NOT downloaded ({summary.Downloaded} downloaded, {summary.Skipped} skipped):\n"
				+ string.Join( "\n", failed.Take( 15 ) ) + overflow + ( listKeptOnFailure ? kept : "" ),
			caption ).ConfigureAwait( false );
		return false;
	}
}