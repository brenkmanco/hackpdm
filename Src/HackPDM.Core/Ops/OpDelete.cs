using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Ops;

/// <summary>Logical delete/restore and permanent deletion operations.</summary>
public static class OpDelete
{
	private const int DeleteTimeoutMs = 100_000;
	private static readonly string[] DeleteExcludedFields =
		[ nameof( HpEntry.type_id ), nameof( HpEntry.cat_id ), nameof( HpEntry.checkout_node ) ];

	/// <summary>Permanently deletes entries with their versions, properties, stored files and links in one server transaction.</summary>
	public static async Task<bool> PermanentDeleteEntry(
		IReadOnlyList<int>? entryIds, Action<StatusMessage, string>? log = null, CancellationToken token = default )
	{
		if( entryIds is not { Count: > 0 } )
			return false;
		int[] ids = [ .. entryIds ];
		string idList = string.Join( ", ", ids );
		log?.Invoke( StatusMessage.PROCESSING, $"Permanently deleting entries: {idList}..." );
		Result<bool> deleted = await OdooRpc.ExecuteAsync<bool>(
			HpEntry.ModelName, "permanent_delete", [ ids ], DeleteTimeoutMs, token ).ConfigureAwait( false );
		if( deleted.ValueOr( false ) )
		{
			log?.Invoke( StatusMessage.SUCCESS, $"Deleted entries: {idList}" );
			return true;
		}
		log?.Invoke( StatusMessage.ERROR, $"Unable to delete entries: {deleted.Error ?? "refused"}" );
		return false;
	}

	public static async Task<bool> SetDeletedAsync(
		HpEntry[]? entries, bool deleted, Action<StatusMessage, string>? log = null, CancellationToken token = default )
	{
		if( entries is not { Length: > 0 } )
			return false;
		int[] ids = entries.Ids();
		if( ids.Length == 0 )
			return true;

		log?.Invoke( StatusMessage.PROCESSING, $"Setting {ids.Length} entry(ies) {( deleted ? "InActive" : "Active" )}..." );
		Dictionary<string, object?> values = new() { [ nameof( HpEntry.deleted ) ] = OdooValues.OutBool( deleted ) };
		Result<bool> written = await OdooRpc.WriteAsync(
			HpEntry.ModelName, ids, values, DeleteTimeoutMs, token ).ConfigureAwait( false );
		if( written.ValueOr( false ) || ids.Length == 1 )
		{
			bool ok = written.ValueOr( false );
			foreach( HpEntry entry in entries )
				ApplyDeleteResult( entry, deleted, ok, ok ? null : written.Error, log );
			return ok;
		}

		bool allSucceeded = true;
		foreach( HpEntry entry in entries )
		{
			if( entry.id is not int entryId || entryId == 0 )
				continue;
			token.ThrowIfCancellationRequested();
			Result<bool> single = await OdooRpc.WriteAsync(
				HpEntry.ModelName, [ entryId ], values, DeleteTimeoutMs, token ).ConfigureAwait( false );
			bool ok = single.ValueOr( false );
			ApplyDeleteResult( entry, deleted, ok, single.Error, log );
			allSucceeded &= ok;
		}
		return allSucceeded;
	}

	internal static async Task<bool> SetDeletedByIdsAsync( IReadOnlyList<int> entryIds, bool deleted, OpContext context )
	{
		HpEntry[]? entries = await HpEntry.GetRecordsByIdsAsync(
			entryIds, excludedFields: DeleteExcludedFields, token: context.Token ).ConfigureAwait( false );
		return await SetDeletedAsync( entries, deleted, context.Log, context.Token ).ConfigureAwait( false );
	}

	internal static async Task<bool> RestoreDirectoryAsync( int directoryId, bool withSubdirectories, OpContext context )
	{
		HpEntry[]? entries;
		if( withSubdirectories )
		{
			Result<IReadOnlyList<int>> idsResult = await HpDirectory.GetDirectoryEntryIDsAsync(
				directoryId, withSubEntries: true, withDeleted: true, token: context.Token ).ConfigureAwait( false );
			if( !idsResult.Ok )
			{
				context.Log( StatusMessage.ERROR, $"Could not list the directory's entries: {idsResult.Error}" );
				return false;
			}
			IReadOnlyList<int> ids = idsResult.ValueOr( [] );
			if( ids.Count == 0 )
				return false;
			entries = await HpEntry.GetRecordsByIdsAsync(
				ids, searchFilters: OdooDomain.Where( nameof( HpEntry.deleted ), true ),
				excludedFields: DeleteExcludedFields, token: context.Token ).ConfigureAwait( false );
		}
		else
		{
			OdooDomain filter = OdooDomain.Where( nameof( HpEntry.deleted ), true )
				.And( nameof( HpEntry.dir_id ), directoryId );
			entries = await HpEntry.GetRecordsByIdsAsync(
				null, searchFilters: filter, excludedFields: DeleteExcludedFields, token: context.Token )
				.ConfigureAwait( false );
		}
		return await SetDeletedAsync( entries, deleted: false, context.Log, context.Token ).ConfigureAwait( false );
	}

	private static void ApplyDeleteResult(
		HpEntry entry, bool deleted, bool succeeded, string? error, Action<StatusMessage, string>? log )
	{
		if( succeeded )
		{
			entry.LastError = null;
			entry.deleted = deleted;
		}
		else
		{
			entry.LastError = error;
			log?.Invoke( StatusMessage.ERROR,
				$"Could not mark {entry.name} {( deleted ? "deleted" : "restored" )}: {error ?? "refused by the server"}" );
		}
	}
}
