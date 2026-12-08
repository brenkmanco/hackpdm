using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Ops;

/// <summary>Logical delete/restore and permanent deletion operations (Prep -> Execute -> Finish).</summary>
public static class OpDelete
{
	private const int DeleteTimeoutMs = 100_000;
	private static readonly string[] DeleteExcludedFields = [ nameof( HpEntry.type_id ), nameof( HpEntry.cat_id ), nameof( HpEntry.checkout_node ) ];

	public static PermanentOp Permanent { get; } = new();
	public static LogicalOp Logical { get; } = new();
	public static LogicalByIdsOp LogicalByIds { get; } = new();
	public static RestoreDirectoryOp RestoreDirectory { get; } = new();

	public readonly record struct PermanentRequest( IReadOnlyList<int>? EntryIds );
	public readonly record struct PermanentPlan( int[]? EntryIds );
	public readonly record struct PermanentOutcome( int[]? EntryIds, bool Succeeded, string? Error );

	public readonly record struct LogicalRequest( HpEntry[]? Entries, bool Deleted );
	public readonly record struct LogicalByIdsRequest( IReadOnlyList<int> EntryIds, bool Deleted );
	public readonly record struct LogicalPlan( HpEntry[]? Entries, List<int> Ids, bool Deleted );
	public readonly record struct LogicalOutcome(
		bool ReturnValue,
		bool Deleted,
		List<HpEntry> Succeeded,
		List<(HpEntry Entry, string? Error)> Failed );

	public readonly record struct RestoreDirectoryRequest( int DirectoryId, bool WithSubdirectories );

	/// <summary>Permanently deletes entries with their versions, properties, stored files and links in one server transaction.</summary>
	public static Task<bool> PermanentDeleteEntry( IReadOnlyList<int>? entryIds, Action<StatusMessage, string>? log = null, CancellationToken token = default )
		=> OpRunner.RunDirectAsync( Permanent, new PermanentRequest( entryIds ), log, token );

	public static Task<bool> SetDeletedAsync( HpEntry[]? entries, bool deleted, Action<StatusMessage, string>? log = null, CancellationToken token = default )
		=> OpRunner.RunDirectAsync( Logical, new LogicalRequest( entries, deleted ), log, token );

	public sealed class PermanentOp : IOp<PermanentRequest, PermanentPlan, PermanentOutcome, bool>
	{
		public ValueTask<PermanentPlan> PrepAsync( PermanentRequest request, OpContext context )
			=> ValueTask.FromResult( new PermanentPlan( request.EntryIds is { Count: > 0 } ids ? [ .. ids ] : null ) );

		public async Task<PermanentOutcome> ExecuteAsync( PermanentPlan plan, OpContext context )
		{
			if( plan.EntryIds is not { Length: > 0 } ids )
				return new PermanentOutcome( null, false, null );
			context.Log( StatusMessage.PROCESSING, $"Permanently deleting entries: {string.Join( ", ", ids )}..." );
			Result<bool> deleted = await OdooRpc.ExecuteAsync<bool>(
				HpEntry.ModelName, "permanent_delete", [ ids ], DeleteTimeoutMs, context.Token ).ConfigureAwait( false );
			return new PermanentOutcome( ids, deleted.ValueOr( false ), deleted.Error );
		}

		public ValueTask<bool> FinishAsync( PermanentOutcome outcome, OpContext context )
		{
			if( outcome.EntryIds is not { Length: > 0 } ids )
				return ValueTask.FromResult( false );
			if( outcome.Succeeded )
				context.Log( StatusMessage.SUCCESS, $"Deleted entries: {string.Join( ", ", ids )}" );
			else
				context.Log( StatusMessage.ERROR, $"Unable to delete entries: {outcome.Error ?? "refused"}" );
			return ValueTask.FromResult( outcome.Succeeded );
		}
	}

	public sealed class LogicalOp : IOp<LogicalRequest, LogicalPlan, LogicalOutcome, bool>
	{
		public ValueTask<LogicalPlan> PrepAsync( LogicalRequest request, OpContext context )
		{
			if( request.Entries is not { Length: > 0 } entries )
				return ValueTask.FromResult( new LogicalPlan( null, [], request.Deleted ) );

			List<int> ids = new( entries.Length );
			foreach( HpEntry entry in entries )
			{
				if( entry.id is int id and not 0 )
					ids.Add( id );
			}
			return ValueTask.FromResult( new LogicalPlan( entries, ids, request.Deleted ) );
		}

		public async Task<LogicalOutcome> ExecuteAsync( LogicalPlan plan, OpContext context )
		{
			if( plan.Entries is not { Length: > 0 } entries )
				return new LogicalOutcome( false, plan.Deleted, [], [] );
			if( plan.Ids.Count == 0 )
				return new LogicalOutcome( true, plan.Deleted, [], [] );

			string stateLabel = plan.Deleted ? "InActive" : "Active";
			context.Log( StatusMessage.PROCESSING, $"Setting {plan.Ids.Count} entry(ies) {stateLabel}..." );
			Dictionary<string, object?> values = new() { [ nameof( HpEntry.deleted ) ] = OdooValues.OutBool( plan.Deleted ) };
			Result<bool> written = await OdooRpc.WriteAsync(
				HpEntry.ModelName,
				plan.Ids,
				values,
				DeleteTimeoutMs,
				context.Token ).ConfigureAwait( false );

			if( written.ValueOr( false ) )
				return new LogicalOutcome( true, plan.Deleted, [ .. entries ], [] );

			List<(HpEntry Entry, string? Error)> failed = [];
			if( plan.Ids.Count == 1 )
			{
				foreach( HpEntry entry in entries )
					failed.Add( ( entry, written.Error ) );
				return new LogicalOutcome( false, plan.Deleted, [], failed );
			}

			List<HpEntry> succeeded = [];
			bool allSucceeded = true;
			foreach( HpEntry entry in entries )
			{
				if( entry.id is not int entryId || entryId == 0 )
					continue;
				context.Token.ThrowIfCancellationRequested();
				Result<bool> single = await OdooRpc.WriteAsync( HpEntry.ModelName, [ entryId ], values, DeleteTimeoutMs, context.Token ).ConfigureAwait( false );
				if( single.ValueOr( false ) )
				{
					succeeded.Add( entry );
				}
				else
				{
					allSucceeded = false;
					failed.Add( ( entry, single.Error ) );
				}
			}
			return new LogicalOutcome( allSucceeded, plan.Deleted, succeeded, failed );
		}

		public ValueTask<bool> FinishAsync( LogicalOutcome outcome, OpContext context )
		{
			foreach( HpEntry entry in outcome.Succeeded )
			{
				entry.LastError = null;
				entry.deleted = outcome.Deleted;
			}
			foreach( (HpEntry entry, string? error) in outcome.Failed )
			{
				entry.LastError = error;
				context.Log( StatusMessage.ERROR, $"Could not mark {entry.name} {( outcome.Deleted ? "deleted" : "restored" )}: {error ?? "refused by the server"}" );
			}
			return ValueTask.FromResult( outcome.ReturnValue );
		}
	}

	public sealed class LogicalByIdsOp : IOp<LogicalByIdsRequest, LogicalPlan, LogicalOutcome, bool>
	{
		public async ValueTask<LogicalPlan> PrepAsync( LogicalByIdsRequest request, OpContext context )
		{
			HpEntry[]? entries = await HpEntry.GetRecordsByIdsAsync( request.EntryIds, excludedFields: DeleteExcludedFields, token: context.Token ).ConfigureAwait( false );
			return await Logical.PrepAsync( new LogicalRequest( entries, request.Deleted ), context ).ConfigureAwait( false );
		}

		public Task<LogicalOutcome> ExecuteAsync( LogicalPlan plan, OpContext context )
			=> Logical.ExecuteAsync( plan, context );

		public ValueTask<bool> FinishAsync( LogicalOutcome outcome, OpContext context )
			=> Logical.FinishAsync( outcome, context );
	}

	public sealed class RestoreDirectoryOp : IOp<RestoreDirectoryRequest, LogicalPlan, LogicalOutcome, bool>
	{
		public async ValueTask<LogicalPlan> PrepAsync( RestoreDirectoryRequest request, OpContext context )
		{
			HpEntry[]? entries;
			if( request.WithSubdirectories )
			{
				Result<IReadOnlyList<int>> idsResult = await HpDirectory.GetDirectoryEntryIDsAsync(
					request.DirectoryId, withSubEntries: true, withDeleted: true, token: context.Token ).ConfigureAwait( false );
				if( !idsResult.Ok )
				{
					context.Log( StatusMessage.ERROR, $"Could not list the directory's entries: {idsResult.Error}" );
					return new LogicalPlan( null, [], Deleted: false );
				}
				IReadOnlyList<int> ids = idsResult.ValueOr( [] );
				if( ids.Count == 0 )
					return new LogicalPlan( null, [], Deleted: false );
				entries = await HpEntry.GetRecordsByIdsAsync(
					ids,
					searchFilters: OdooDomain.Where( nameof( HpEntry.deleted ), true ),
					excludedFields: DeleteExcludedFields,
					token: context.Token ).ConfigureAwait( false );
			}
			else
			{
				entries = await HpEntry.GetRecordsByIdsAsync(
					null,
					searchFilters: OdooDomain.Where( nameof( HpEntry.deleted ), true ).And( nameof( HpEntry.dir_id ), request.DirectoryId ),
					excludedFields: DeleteExcludedFields,
					token: context.Token ).ConfigureAwait( false );
			}

			return await Logical.PrepAsync( new LogicalRequest( entries, Deleted: false ), context ).ConfigureAwait( false );
		}

		public Task<LogicalOutcome> ExecuteAsync( LogicalPlan plan, OpContext context )
			=> Logical.ExecuteAsync( plan, context );

		public ValueTask<bool> FinishAsync( LogicalOutcome outcome, OpContext context )
			=> Logical.FinishAsync( outcome, context );
	}
}
