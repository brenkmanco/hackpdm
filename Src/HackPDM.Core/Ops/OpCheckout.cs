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
			ids, checkout ? null : OdooDomain.Where( nameof( HpEntry.checkout_user ), Operators.Equal, me ),
			new( Excluded: HeavyEntryFields ), context.Token ).ConfigureAwait( false );
		if( !entriesResult.Ok )
			return await FailWorkflowAsync(
				$"Could not fetch entries to {( checkout ? "check out" : "undo check out of" )}: {entriesResult.Error}",
				title, context ).ConfigureAwait( false );

		if( !checkout )
		{
			OdooDomain othersFilter = OdooDomain.Where( nameof( HpEntry.checkout_user ), Operators.NotEqual, me )
				.And( nameof( HpEntry.checkout_user ), Operators.NotEqual, false );
			Result<List<HpEntry>> othersResult = await QueryDependencies.SearchEntriesByIdChunksAsync(
				ids, othersFilter,
				FieldSelection.Only( nameof( HpEntry.id ), nameof( HpEntry.name ), nameof( HpEntry.checkout_user ) ),
				context.Token ).ConfigureAwait( false );
			if( !othersResult.Ok )
				return await FailWorkflowAsync(
					$"Could not check who has entries checked out: {othersResult.Error}", title, context ).ConfigureAwait( false );
			foreach( HpEntry other in othersResult.Value! )
				context.Log( StatusMessage.ERROR,
					$"Cannot undo the check out of {other.name}: it is checked out to {other.checkout_user?.name ?? "another user"}" );
		}

		List<HpEntry> entries = entriesResult.Value ?? [];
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
		foreach( HpEntry entry in entries )
		{
			if( entry.CanCheckOut() )
				eligible.Add( entry );
			else if( CheckOutBlockedReason( entry, me, includeSelf: false ) is { } reason )
				log?.Invoke( StatusMessage.ERROR, $"Cannot check out {entry.name}: {reason}" );
		}

		log?.Invoke( StatusMessage.INFO, $"{eligible.Count} check outs" );
		if( eligible.Count == 0 )
			return;

		int processed = 0;
		long lastProgressTick = 0;
		long lastLogTick = 0;
		ParallelOptions opts = AsyncHelper.ParallelOptions( OdooRpc.ChunkParallelism, token );
		await Parallel.ForEachAsync( eligible, opts, async ( entry, ct ) =>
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
		progress?.Invoke( processed, eligible.Count );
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
		List<string> modifiedPaths = [];
		foreach( HpEntry entry in entries )
		{
			if( VersionFileService.IsLocalFileModified( entry, byVid, out string? localPath, out _ )
				&& localPath is not null )
				modifiedPaths.Add( localPath );
		}
		return modifiedPaths;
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

		entry.checkout_user = OdooDefaults.Instance.OdooId;
		entry.checkout_date = DateTime.UtcNow;
		entry.checkout_node = nodeId;
		entry.is_checked_out = true;
		FileOps.SetReadOnly( VersionFileService.ResolveEntryLocalPath( entry ), false );
		return true;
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
