using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;

namespace HackPDM.Core.Ops;

/// <summary>Summary of releasing checkouts on a set of entries.</summary>
public readonly record struct UnCheckoutSummary( int ReleasedCount, int KeptModifiedCount );

/// <summary>Checks entries out to this user/node and releases checkouts, toggling local read-only state.</summary>
public static class OpCheckout
{
	private const int CheckoutBatchSize = 500;
	internal static readonly string[] HeavyEntryFields = [ nameof( HpEntry.type_id ), nameof( HpEntry.cat_id ) ];

	internal static async Task<UnCheckoutSummary> RunWorkflowAsync(
		IReadOnlyList<int> entryIds, bool checkout, bool includeDependencies,
		bool revertLocalChanges, IReadOnlyList<int>? preExpandedIds, string title, OpContext context )
	{
		int me = OdooDefaults.Instance.OdooId;
		IReadOnlyList<int> ids = preExpandedIds
			?? ( includeDependencies
				? await QueryDependencies.ExpandWithDependenciesAsync( entryIds, context.Log, context.Token )
					.ConfigureAwait( false )
				: entryIds );

		Result<List<HpEntry>> entriesResult = await QueryDependencies.SearchEntriesByIdChunksAsync(
			ids, checkout ? null : OdooDomain.Where( nameof( HpEntry.checkout_user ), Operators.NotEqual, false ),
			new( Excluded: HeavyEntryFields ), context.Token ).ConfigureAwait( false );
		if( !entriesResult.Ok )
			return await FailWorkflowAsync(
				$"Could not fetch entries to {( checkout ? "check out" : "undo check out of" )}: {entriesResult.Error}",
				title, context ).ConfigureAwait( false );

		List<HpEntry> entries = entriesResult.Value ?? [];
		if( !checkout )
		{
			List<HpEntry> mine = new( entries.Count );
			foreach( HpEntry entry in entries )
			{
				if( entry.checkout_user?.id == me )
					mine.Add( entry );
				else if( entry.checkout_user?.id is not ( null or 0 ) )
					context.Log( StatusMessage.ERROR,
						$"Cannot undo the check out of {entry.name}: it is checked out to {entry.checkout_user.name ?? "another user"}" );
			}
			entries = mine;
		}
		if( entries.Count == 0 )
			return default;

		context.Reporter.SetTotal( entries.Count );
		HpEntry[] entryArray = [ .. entries ];
		UnCheckoutSummary summary = default;
		if( checkout )
		{
			await CheckOutEntriesAsync(
				entryArray, context.Log, ( p, _ ) => context.Reporter.SetProcessed( p ), context.Token ).ConfigureAwait( false );
		}
		else
		{
			var (released, kept) = await VersionFileService.ReleaseCheckoutsAsync(
				entryArray, me, context.Log, ( p, _ ) => context.Reporter.SetProcessed( p ),
				verifyLocalChanges: true, revertLocalChanges, context.Token ).ConfigureAwait( false );
			summary = new UnCheckoutSummary( released, kept );
		}

		context.Reporter.Complete();
		await context.Reporter.NotifyAsync( summary.KeptModifiedCount > 0
			? $"Completed! ({summary.KeptModifiedCount} file(s) with local edits kept writable.)"
			: "Completed!" ).ConfigureAwait( false );
		return summary;
	}

	public static async Task CheckOutEntriesAsync(
		HpEntry[] entries, Action<StatusMessage, string>? log = null,
		Action<int, int>? progress = null, CancellationToken token = default )
	{
		int me = OdooDefaults.Instance.OdooId;
		List<HpEntry> eligible = new( entries.Length );
		foreach( HpEntry entry in entries ) {
			if( entry.CanCheckOut() ) {
				eligible.Add( entry );
			} else if( CheckOutBlockedReason( entry, me, includeSelf: false ) is { } reason ) {
				entry.LastError = reason;
				log?.Invoke( StatusMessage.ERROR, $"Cannot check out {entry.name}: {reason}" );
			}
		}

		log?.Invoke( StatusMessage.INFO, $"{eligible.Count} check outs" );
		if( eligible.Count == 0 )
			return;

		(List<HpEntry> remaining, int processed) = eligible.Count > 1
			&& OdooDefaults.Instance.Lookups.MyNode?.id is int nodeId and > 0
			? await TryBatchCheckOutAsync( eligible, me, nodeId, log, progress, token ).ConfigureAwait( false )
			: ( eligible, 0 );

		if( remaining.Count > 0 )
		{
			long lastProgressTick = 0;
			long lastLogTick = 0;
			ParallelOptions opts = AsyncHelper.ParallelOptions( OdooRpc.ChunkParallelism, token );
			await Parallel.ForEachAsync( remaining, opts, async ( entry, ct ) =>
			{
				ct.ThrowIfCancellationRequested();
				if( VersionFileService.TryThrottleTick( ref lastLogTick, 100 ) )
					log?.Invoke( StatusMessage.PROCESSING, $"Checking out {entry.name} ({entry.id})" );
				if( !await CheckOutEntryAsync( entry, ct ).ConfigureAwait( false ) )
					log?.Invoke( StatusMessage.ERROR,
						$"Could not check out {entry.name}: {entry.LastError ?? "refused by the server"}" );
				int current = Interlocked.Increment( ref processed );
				if( current == eligible.Count || current % 16 == 0
					|| VersionFileService.TryThrottleTick( ref lastProgressTick, 80 ) )
					progress?.Invoke( current, eligible.Count );
			} ).ConfigureAwait( false );
		}
		progress?.Invoke( processed, eligible.Count );
	}

	private static async Task<(List<HpEntry> Remaining, int Processed)> TryBatchCheckOutAsync(
		List<HpEntry> eligible, int userId, int nodeId, Action<StatusMessage, string>? log,
		Action<int, int>? progress, CancellationToken token )
	{
		List<HpEntry> remaining = [];
		int processed = 0;
		for( int offset = 0; offset < eligible.Count; offset += CheckoutBatchSize )
		{
			token.ThrowIfCancellationRequested();
			HpEntry[] chunk = OdooRpc.SliceChunk( eligible, offset, CheckoutBatchSize );
			List<HpEntry> withVersion = new( chunk.Length );
			foreach( HpEntry entry in chunk )
				( entry.latest_version_id?.id is > 0 ? withVersion : remaining ).Add( entry );

			if( withVersion.Count > 1 )
			{
				int[] versionIds = [ .. withVersion.Select( static e => e.latest_version_id!.id!.Value ) ];
				log?.Invoke( StatusMessage.PROCESSING, $"Checking out {versionIds.Length} entry(ies)..." );
				Result<bool> batch = await OdooRpc.ExecuteAsync<bool>(
					HpVersion.ModelName, "checkout_entry", [ versionIds, nodeId ], OdooRpc.BulkTimeout, token )
					.ConfigureAwait( false );
				if( batch.ValueOr( false ) )
				{
					foreach( HpEntry entry in withVersion )
					{
						entry.LastError = null;
						ApplyLocalCheckOutState( entry, userId, nodeId );
					}
					processed += withVersion.Count;
					progress?.Invoke( processed, eligible.Count );
					continue;
				}
			}
			remaining.AddRange( withVersion );
		}
		return ( remaining, processed );
	}

	public static Task UnCheckOutEntriesAsync(
		HpEntry[] entries, int currentUserId, Action<StatusMessage, string>? log = null,
		Action<int, int>? progress = null, CancellationToken token = default )
		=> VersionFileService.ReleaseCheckoutsAsync(
			entries, currentUserId, log, progress, verifyLocalChanges: true, revertLocalChanges: false, token );

	internal static async Task<List<string>> FindModifiedLocalPathsAsync(
		IReadOnlyList<HpEntry> entries, CancellationToken token = default )
	{
		Dictionary<int, HpVersion> byVid = await VersionFileService
			.FetchLatestVersionsForExistingLocalsAsync( entries, token ).ConfigureAwait( false );
		if( byVid.Count == 0 )
			return [];
		string?[] hits = new string?[ entries.Count ];
		Parallel.For( 0, entries.Count, AsyncHelper.ParallelOptions( FileOps.DiskParallelism, token ), i =>
		{
			if( VersionFileService.IsLocalFileModified( entries[ i ], byVid, out string? localPath, out _ ) )
				hits[ i ] = localPath;
		} );
		return [ .. hits.OfType<string>() ];
	}

	public static List<HpEntry> FilterUnCheckoutEntries( IEnumerable<HpEntry> entries, int currentUserId )
		=> [ .. entries.Where( entry => entry.CanUnCheckOut( currentUserId ) ) ];

	public static async Task<bool> CheckOutEntryAsync( HpEntry? entry, CancellationToken token = default )
	{
		if( entry is null )
			return false;
		if( !entry.CanCheckOut() )
		{
			entry.LastError = CheckOutBlockedReason( entry, currentUserId: 0, includeSelf: true )
				?? "entry cannot be checked out";
			return false;
		}
		if( entry.latest_version_id?.id is not int versionId || versionId == 0 )
		{
			entry.LastError = "entry has no committed version to check out";
			return false;
		}
		if( OdooDefaults.Instance.Lookups.MyNode?.id is not int nodeId || nodeId == 0 )
		{
			entry.LastError = "workstation node (hp.node) is not registered";
			return false;
		}

		Result<bool> checkedOut = await OdooRpc.ExecuteAsync<bool>(
			HpVersion.ModelName, "checkout_entry", [ versionId, nodeId ], OdooRpc.LongTimeout, token )
			.ConfigureAwait( false );
		entry.LastError = checkedOut.Error;
		if( !checkedOut.ValueOr( false ) )
			return false;

		ApplyLocalCheckOutState( entry, OdooDefaults.Instance.OdooId, nodeId );
		return true;
	}

	private static void ApplyLocalCheckOutState( HpEntry entry, int userId, int nodeId )
	{
		entry.checkout_user = userId;
		entry.checkout_date = DateTime.UtcNow;
		entry.checkout_node = nodeId;
		entry.is_checked_out = true;
		FileOps.SetReadOnly( VersionFileService.ResolveEntryLocalPath( entry ), false );
	}

	private static string? CheckOutBlockedReason( HpEntry entry, int currentUserId, bool includeSelf )
		=> entry.deleted is true
			? ( includeSelf ? "entry is deleted" : "it is deleted" )
			: entry.checkout_user?.id is int holder and not 0 && ( includeSelf || holder != currentUserId )
				? $"{( includeSelf ? "" : "it is " )}checked out to {entry.checkout_user.name ?? $"user {holder}"}"
				: null;

	private static async Task<UnCheckoutSummary> FailWorkflowAsync( string error, string title, OpContext context )
	{
		context.Log( StatusMessage.ERROR, error );
		await context.Reporter.NotifyAsync( error, title ).ConfigureAwait( false );
		return default;
	}
}
