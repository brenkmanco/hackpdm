using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;

namespace HackPDM.Core.Pdm;

/// <summary>Logical delete/restore and permanent deletion of entries.</summary>
public static class DeleteOperations
{
	private const int DeleteTimeoutMs = 100_000;

	/// <summary>
	/// Permanently deletes entries with their versions, properties, stored files and links in one server
	/// transaction (<c>hp.entry.permanent_delete</c>), so a failure never leaves a file half deleted.
	/// </summary>
	public static async Task<bool> PermanentDeleteEntry( IReadOnlyList<int>? entryIds, Action<StatusMessage, string>? log = null, CancellationToken token = default )
	{
		if( entryIds is not { Count: > 0 } )
			return false;
		log?.Invoke( StatusMessage.PROCESSING, $"Permanently deleting entries: {string.Join( ", ", entryIds )}..." );
		Result<bool> deleted = await OdooRpc.ExecuteAsync<bool>(
			HpEntry.ModelName, "permanent_delete", [ entryIds.ToArray() ], DeleteTimeoutMs, token ).ConfigureAwait( false );
		if( deleted.ValueOr( false ) )
			log?.Invoke( StatusMessage.SUCCESS, $"Deleted entries: {string.Join( ", ", entryIds )}" );
		else
			log?.Invoke( StatusMessage.ERROR, $"Unable to delete entries: {deleted.Error ?? "refused"}" );
		return deleted.ValueOr( false );
	}

	public static async Task<bool> SetDeletedAsync( HpEntry[]? entries, bool deleted, Action<StatusMessage, string>? log = null, CancellationToken token = default )
	{
		if( entries is not { Length: > 0 } )
			return false;

		string stateLabel = deleted ? "InActive" : "Active";
		List<int> ids = new( entries.Length );
		foreach( HpEntry entry in entries )
		{
			if( entry.id is int id and not 0 )
				ids.Add( id );
		}

		if( ids.Count == 0 )
			return true;

		log?.Invoke( StatusMessage.PROCESSING, $"Setting {ids.Count} entry(ies) {stateLabel}..." );
		Dictionary<string, object?> values = new() { [ nameof( HpEntry.deleted ) ] = OdooValues.OutBool( deleted ) };
		Result<bool> written = await OdooRpc.WriteAsync(
			HpEntry.ModelName,
			ids,
			values,
			DeleteTimeoutMs,
			token ).ConfigureAwait( false );

		if( written.ValueOr( false ) )
		{
			foreach( HpEntry entry in entries )
			{
				entry.LastError = null;
				entry.deleted = deleted;
			}
			return true;
		}

		if( ids.Count == 1 )
		{
			string error = written.Error ?? "refused by the server";
			foreach( HpEntry entry in entries )
			{
				entry.LastError = written.Error;
				log?.Invoke( StatusMessage.ERROR, $"Could not mark {entry.name} {( deleted ? "deleted" : "restored" )}: {error}" );
			}
			return false;
		}

		bool allSucceeded = true;
		foreach( HpEntry entry in entries )
		{
			if( entry.id is not int entryId || entryId == 0 )
				continue;
			token.ThrowIfCancellationRequested();
			Result<bool> single = await OdooRpc.WriteAsync( HpEntry.ModelName, [ entryId ], values, DeleteTimeoutMs, token ).ConfigureAwait( false );
			if( single.ValueOr( false ) )
			{
				entry.LastError = null;
				entry.deleted = deleted;
			}
			else
			{
				allSucceeded = false;
				entry.LastError = single.Error;
				string error = single.Error ?? "refused by the server";
				log?.Invoke( StatusMessage.ERROR, $"Could not mark {entry.name} {( deleted ? "deleted" : "restored" )}: {error}" );
			}
		}
		return allSucceeded;
	}
}
