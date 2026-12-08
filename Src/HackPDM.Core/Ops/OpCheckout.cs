using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;

namespace HackPDM.Core.Ops;

/// <summary>Summary of releasing checkouts on a set of entries.</summary>
public readonly record struct UnCheckoutSummary( int ReleasedCount, int KeptModifiedCount );

/// <summary>Checks entries out to this user/node and releases checkouts, toggling local read-only state (Prep -> Execute -> Finish).</summary>
public static class OpCheckout
{
	private static readonly string[] HeavyEntryFields = [ nameof( HpEntry.type_id ), nameof( HpEntry.cat_id ) ];

	public static WorkflowOp Workflow { get; } = new();

	public readonly record struct WorkflowRequest(
		IReadOnlyList<int> EntryIds,
		bool Checkout,
		bool IncludeDependencies,
		bool RevertLocalChanges,
		IReadOnlyList<int>? PreExpandedIds,
		string Title );

	public readonly record struct WorkflowPlan(
		bool Checkout,
		bool RevertLocalChanges,
		int CurrentUserId,
		IReadOnlyList<HpEntry> Entries,
		IReadOnlyList<HpEntry> OtherUserEntries,
		string? ErrorMessage,
		string Title );

	public readonly record struct WorkflowOutcome(
		string? ErrorMessage,
		string Title,
		bool HasEntries,
		UnCheckoutSummary Summary );

	public sealed class WorkflowOp : IOp<WorkflowRequest, WorkflowPlan, WorkflowOutcome, UnCheckoutSummary>
	{
		public async ValueTask<WorkflowPlan> PrepAsync( WorkflowRequest request, OpContext context )
		{
			int me = OdooDefaults.Instance.OdooId;
			IReadOnlyList<int> ids = request.PreExpandedIds
				?? ( request.IncludeDependencies
					? await QueryDependencies.ExpandWithDependenciesAsync( request.EntryIds, context.Log, context.Token ).ConfigureAwait( false )
					: request.EntryIds );

			Result<List<HpEntry>> entriesResult = await QueryDependencies.SearchEntriesByIdChunksAsync(
				ids,
				request.Checkout ? null : OdooDomain.Where( nameof( HpEntry.checkout_user ), Operators.Equal, me ),
				new( Excluded: HeavyEntryFields ),
				context.Token ).ConfigureAwait( false );
			if( !entriesResult.Ok )
			{
				string message = $"Could not fetch entries to {( request.Checkout ? "check out" : "undo check out of" )}: {entriesResult.Error}";
				return new WorkflowPlan( request.Checkout, request.RevertLocalChanges, me, [], [], message, request.Title );
			}

			IReadOnlyList<HpEntry> others = [];
			if( !request.Checkout )
			{
				Result<List<HpEntry>> othersResult = await QueryDependencies.SearchEntriesByIdChunksAsync(
					ids,
					OdooDomain.Where( nameof( HpEntry.checkout_user ), Operators.NotEqual, me ).And( nameof( HpEntry.checkout_user ), Operators.NotEqual, false ),
					FieldSelection.Only( nameof( HpEntry.id ), nameof( HpEntry.name ), nameof( HpEntry.checkout_user ) ),
					context.Token ).ConfigureAwait( false );
				if( !othersResult.Ok )
				{
					string message = $"Could not check who has entries checked out: {othersResult.Error}";
					return new WorkflowPlan( request.Checkout, request.RevertLocalChanges, me, [], [], message, request.Title );
				}
				others = othersResult.Value!;
			}

			return new WorkflowPlan( request.Checkout, request.RevertLocalChanges, me, entriesResult.Value ?? [], others, ErrorMessage: null, request.Title );
		}

		public async Task<WorkflowOutcome> ExecuteAsync( WorkflowPlan plan, OpContext context )
		{
			if( plan.ErrorMessage is not null )
				return new WorkflowOutcome( plan.ErrorMessage, plan.Title, HasEntries: false, default );

			foreach( HpEntry other in plan.OtherUserEntries )
				context.Log( StatusMessage.ERROR, $"Cannot undo the check out of {other.name}: it is checked out to {other.checkout_user?.name ?? "another user"}" );

			if( plan.Entries.Count == 0 )
				return new WorkflowOutcome( null, plan.Title, HasEntries: false, default );

			context.Reporter.SetTotal( plan.Entries.Count );
			HpEntry[] entryArray = [ .. plan.Entries ];
			UnCheckoutSummary summary = default;
			if( plan.Checkout )
			{
				await CheckOutEntriesAsync( entryArray, context.Log, ( p, _ ) => context.Reporter.SetProcessed( p ), context.Token ).ConfigureAwait( false );
			}
			else
			{
				summary = await UnCheckOutEntriesDetailedAsync(
					entryArray,
					plan.CurrentUserId,
					context.Log,
					( p, _ ) => context.Reporter.SetProcessed( p ),
					verifyLocalChanges: true,
					revertLocalChanges: plan.RevertLocalChanges,
					token: context.Token ).ConfigureAwait( false );
			}
			return new WorkflowOutcome( null, plan.Title, HasEntries: true, summary );
		}

		public async ValueTask<UnCheckoutSummary> FinishAsync( WorkflowOutcome outcome, OpContext context )
		{
			if( outcome.ErrorMessage is { Length: > 0 } err )
			{
				context.Log( StatusMessage.ERROR, err );
				await context.Reporter.NotifyAsync( err, outcome.Title ).ConfigureAwait( false );
				return default;
			}
			if( !outcome.HasEntries )
				return default;

			string completionNotice = outcome.Summary.KeptModifiedCount > 0
				? $"Completed! ({outcome.Summary.KeptModifiedCount} file(s) with local edits kept writable.)"
				: "Completed!";
			context.Reporter.Complete();
			await context.Reporter.NotifyAsync( completionNotice ).ConfigureAwait( false );
			return outcome.Summary;
		}
	}

	public static async Task CheckOutEntriesAsync(
		HpEntry[] entries,
		Action<StatusMessage, string>? log = null,
		Action<int, int>? progress = null,
		CancellationToken token = default )
	{
		int me = OdooDefaults.Instance.OdooId;
		List<HpEntry> eligible = new( entries.Length );
		for( int i = 0; i < entries.Length; i++ )
		{
			HpEntry entry = entries[ i ];
			if( entry.CanCheckOut() )
			{
				eligible.Add( entry );
				continue;
			}
			if( entry.deleted is true )
				log?.Invoke( StatusMessage.ERROR, $"Cannot check out {entry.name}: it is deleted" );
			else if( entry.checkout_user?.id is int holder and not 0 && holder != me )
				log?.Invoke( StatusMessage.ERROR, $"Cannot check out {entry.name}: it is checked out to {entry.checkout_user.name ?? $"user {holder}"}" );
		}

		log?.Invoke( StatusMessage.INFO, $"{eligible.Count} check outs" );
		if( eligible.Count == 0 )
			return;

		int parallelism = Math.Clamp( OdooDefaults.Instance?.ConcurrencySize ?? OdooLookupCache.DefaultConcurrency, 2, 4 );
		int processed = 0;
		long lastProgressTick = 0;
		long lastLogTick = 0;
		await Parallel.ForEachAsync(
			eligible,
			new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = token },
			async ( entry, ct ) =>
			{
				ct.ThrowIfCancellationRequested();
				long now = Environment.TickCount64;
				if( now - Volatile.Read( ref lastLogTick ) >= 100 )
				{
					Volatile.Write( ref lastLogTick, now );
					log?.Invoke( StatusMessage.PROCESSING, $"Checking out {entry.name} ({entry.id})" );
				}
				if( !await CheckOutEntryAsync( entry, ct ).ConfigureAwait( false ) )
					log?.Invoke( StatusMessage.ERROR, $"Could not check out {entry.name}: {entry.LastError ?? "refused by the server"}" );
				int current = Interlocked.Increment( ref processed );
				long progNow = Environment.TickCount64;
				if( current == eligible.Count || current % 16 == 0 || progNow - Volatile.Read( ref lastProgressTick ) >= 80 )
				{
					Volatile.Write( ref lastProgressTick, progNow );
					progress?.Invoke( current, eligible.Count );
				}
			} ).ConfigureAwait( false );
		progress?.Invoke( processed, eligible.Count );
	}

	public static Task UnCheckOutEntriesAsync(
		HpEntry[] entries,
		int currentUserId,
		Action<StatusMessage, string>? log = null,
		Action<int, int>? progress = null,
		CancellationToken token = default )
		=> UnCheckOutEntriesDetailedAsync( entries, currentUserId, log, progress, verifyLocalChanges: true, revertLocalChanges: false, token );

	internal static async Task<UnCheckoutSummary> UnCheckOutEntriesDetailedAsync(
		HpEntry[] entries,
		int currentUserId,
		Action<StatusMessage, string>? log = null,
		Action<int, int>? progress = null,
		bool verifyLocalChanges = true,
		bool revertLocalChanges = false,
		CancellationToken token = default )
	{
		(int releasedCount, int keptModifiedCount) = await VersionFileService.ReleaseCheckoutsAsync(
			entries, currentUserId, log, progress, verifyLocalChanges, revertLocalChanges, token ).ConfigureAwait( false );
		return new UnCheckoutSummary( releasedCount, keptModifiedCount );
	}

	internal static async Task<List<string>> FindModifiedLocalPathsAsync( IReadOnlyList<HpEntry> entries, CancellationToken token = default )
	{
		List<string> modifiedPaths = [];
		Dictionary<int, HpVersion> byVid = await VersionFileService.FetchLatestVersionsForExistingLocalsAsync( entries, token ).ConfigureAwait( false );
		if( byVid.Count == 0 )
			return modifiedPaths;

		for( int i = 0; i < entries.Count; i++ )
		{
			HpEntry entry = entries[ i ];
			if( entry.latest_version_id?.id is not int vid || vid <= 0 )
				continue;
			string? localPath = string.IsNullOrEmpty( entry.windows_complete_name ) ? null : PwaPaths.ToAbsolute( entry.windows_complete_name );
			if( localPath is not null
				&& File.Exists( localPath )
				&& byVid.TryGetValue( vid, out HpVersion? ver )
				&& VersionFileService.ExpectedChecksum( ver ) is { } expected
				&& Checksums.OfFile( localPath ) is { } actual
				&& !string.Equals( actual, expected, StringComparison.OrdinalIgnoreCase ) )
			{
				modifiedPaths.Add( localPath );
			}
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
			entry.LastError = entry.deleted is true
				? "entry is deleted"
				: entry.checkout_user?.id is int holder and not 0
					? $"checked out to {entry.checkout_user.name ?? $"user {holder}"}"
					: "entry cannot be checked out";
			return false;
		}
		if( entry.latest_version_id?.id is not int versionId || versionId == 0 )
		{
			entry.LastError = "entry has no committed version to check out";
			return false;
		}
		if( OdooDefaults.Instance.MyNode?.id is not int nodeId || nodeId == 0 )
		{
			entry.LastError = "workstation node (hp.node) is not registered";
			return false;
		}

		Result<bool> checkedOut = await OdooRpc.ExecuteAsync<bool>( HpVersion.ModelName, "checkout_entry", [ versionId, nodeId ], OdooRpc.LongTimeout, token ).ConfigureAwait( false );
		entry.LastError = checkedOut.Error;
		if( !checkedOut.ValueOr( false ) )
			return false;

		entry.checkout_user = OdooDefaults.Instance.OdooId;
		entry.checkout_date = DateTime.UtcNow;
		entry.checkout_node = nodeId;
		entry.is_checked_out = true;
		SetLocalReadOnly( entry, false );
		return true;
	}

	private static void SetLocalReadOnly( HpEntry entry, bool readOnly )
	{
		string? serverName = entry.windows_complete_name;
		if( string.IsNullOrEmpty( serverName ) || PwaPaths.ToAbsolute( serverName ) is not { Length: > 0 } localPath )
			return;
		FileOps.SetReadOnly( localPath, readOnly );
	}
}
