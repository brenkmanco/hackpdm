using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Ops;

/// <summary>Logical delete/restore and permanent deletion operations.</summary>
public static class OpDelete
{
	private const int DeleteTimeoutMs = 100_000;
	private const int EntryReadChunkSize = 10_000;
	private const int EntryReadTimeoutMs = 90_000;
	private static readonly string[] DeleteExcludedFields =
		[ nameof( HpEntry.type_id ), nameof( HpEntry.cat_id ), nameof( HpEntry.checkout_node ) ];

	/// <summary>Permanently deletes entries with their versions, properties, stored files and links in one server transaction.</summary>
	public static Task<bool> PermanentDeleteEntry(
		IReadOnlyList<int>? entryIds, Action<StatusMessage, string>? log = null, CancellationToken token = default )
		=> PermanentDeleteEntry( entryIds, forceReleased: false, log, token );

	/// <summary>
	/// Permanently deletes entries with their versions, properties, stored files and links in one server transaction.
	/// Set <paramref name="forceReleased"/> to <see langword="true"/> (admin only) to override released-item immutability.
	/// </summary>
	public static async Task<bool> PermanentDeleteEntry(
		IReadOnlyList<int>? entryIds,
		bool forceReleased,
		Action<StatusMessage, string>? log = null,
		CancellationToken token = default )
	{
		if( entryIds is not { Count: > 0 } ) {
			return false;
		}
		int[] ids = [ .. entryIds.Where( static id => id > 0 ).Distinct() ];
		if( ids.Length == 0 ) {
			return false;
		}
		string idList = string.Join( ", ", ids );
		log?.Invoke( StatusMessage.PROCESSING, $"Permanently deleting entries: {idList}..." );
		object?[] rpcArgs = forceReleased ? [ ids, true ] : [ ids ];
		Result<bool> deleted = await OdooRpc.ExecuteAsync<bool>(
			HpEntry.ModelName, "permanent_delete", rpcArgs, DeleteTimeoutMs, token ).ConfigureAwait( false );
		if( deleted.ValueOr( false ) ) {
			log?.Invoke( StatusMessage.SUCCESS, $"Deleted entries: {idList}" );
			return true;
		}
		string reason = FormatDeleteError( deleted.Error, isPermanentDelete: true );
		log?.Invoke( StatusMessage.ERROR, $"Unable to delete entries: {reason}" );
		return false;
	}

	/// <summary>Soft-deletes directories and all active subtree directories and entries in one server transaction.</summary>
	public static async Task<Result<DirectoryDeleteResult>> LogicalDeleteDirectoriesAsync(
		IReadOnlyList<int>? directoryIds,
		Action<StatusMessage, string>? log = null,
		CancellationToken token = default )
	{
		if( directoryIds is not { Count: > 0 } ) {
			return Result<DirectoryDeleteResult>.Fail( "No directories specified." );
		}
		int[] ids = [ .. directoryIds.Where( static id => id > 0 ).Distinct() ];
		if( ids.Length == 0 ) {
			return Result<DirectoryDeleteResult>.Fail( "No valid directory IDs specified." );
		}

		log?.Invoke( StatusMessage.PROCESSING, $"Logically deleting {ids.Length} directory(ies)..." );
		Result<DirectoryDeleteResult> result = await HpDirectory.LogicalDeleteAsync( ids, token ).ConfigureAwait( false );
		if( result.Ok ) {
			DirectoryDeleteResult value = result.Value ?? DirectoryDeleteResult.Empty;
			log?.Invoke(
				StatusMessage.SUCCESS,
				$"Deleted {value.DeletedDirectoryIds.Count} directory(ies) and {value.DeletedEntryIds.Count} entry(ies)." );
			return Result<DirectoryDeleteResult>.Success( value );
		}

		string reason = FormatDeleteError( result.Error, isPermanentDelete: false );
		log?.Invoke( StatusMessage.ERROR, $"Unable to delete directories: {reason}" );
		return Result<DirectoryDeleteResult>.Fail( reason );
	}

	/// <summary>Permanently deletes directories and all subtree entries/versions/releases in one server transaction (admin only).</summary>
	public static async Task<Result<DirectoryDeleteResult>> PermanentDeleteDirectoriesAsync(
		IReadOnlyList<int>? directoryIds,
		bool forceReleased = false,
		Action<StatusMessage, string>? log = null,
		CancellationToken token = default )
	{
		if( directoryIds is not { Count: > 0 } ) {
			return Result<DirectoryDeleteResult>.Fail( "No directories specified." );
		}
		int[] ids = [ .. directoryIds.Where( static id => id > 0 ).Distinct() ];
		if( ids.Length == 0 ) {
			return Result<DirectoryDeleteResult>.Fail( "No valid directory IDs specified." );
		}

		log?.Invoke( StatusMessage.PROCESSING, $"Permanently deleting {ids.Length} directory(ies)..." );
		Result<DirectoryDeleteResult> result = await HpDirectory
			.PermanentDeleteAsync( ids, forceReleased, token ).ConfigureAwait( false );
		if( result.Ok ) {
			DirectoryDeleteResult value = result.Value ?? DirectoryDeleteResult.Empty;
			log?.Invoke(
				StatusMessage.SUCCESS,
				$"Permanently deleted {value.DeletedDirectoryIds.Count} directory(ies) and {value.DeletedEntryIds.Count} entry(ies)." );
			return Result<DirectoryDeleteResult>.Success( value );
		}

		string reason = FormatDeleteError( result.Error, isPermanentDelete: true );
		log?.Invoke( StatusMessage.ERROR, $"Unable to permanently delete directories: {reason}" );
		return Result<DirectoryDeleteResult>.Fail( reason );
	}

	/// <summary>Restores deleted directories (and optionally deleted descendant directories).</summary>
	public static async Task<Result<IReadOnlyList<int>>> RestoreDirectoriesAsync(
		IReadOnlyList<int>? directoryIds,
		bool recursive = true,
		Action<StatusMessage, string>? log = null,
		CancellationToken token = default )
	{
		if( directoryIds is not { Count: > 0 } ) {
			return Result<IReadOnlyList<int>>.Fail( "No directories specified." );
		}
		int[] ids = [ .. directoryIds.Where( static id => id > 0 ).Distinct() ];
		if( ids.Length == 0 ) {
			return Result<IReadOnlyList<int>>.Fail( "No valid directory IDs specified." );
		}

		log?.Invoke( StatusMessage.PROCESSING, $"Restoring {ids.Length} directory(ies)..." );
		Result<IReadOnlyList<int>> result = await HpDirectory.RestoreAsync( ids, recursive, token ).ConfigureAwait( false );
		if( result.Ok ) {
			IReadOnlyList<int> restored = result.ValueOr( [] );
			log?.Invoke( StatusMessage.SUCCESS, $"Restored {restored.Count} directory(ies)." );
			return Result<IReadOnlyList<int>>.Success( restored );
		}

		string reason = result.Error ?? "refused by the server";
		log?.Invoke( StatusMessage.ERROR, $"Could not restore directories: {reason}" );
		return Result<IReadOnlyList<int>>.Fail( reason );
	}

	/// <summary>Returns <see langword="true"/> when a server delete error is caused by released-item immutability.</summary>
	public static bool IsReleasedImmutabilityError( string? serverError )
	{
		if( string.IsNullOrWhiteSpace( serverError ) ) {
			return false;
		}
		return serverError.Contains( "released versions", StringComparison.OrdinalIgnoreCase )
			|| serverError.Contains( "released entries", StringComparison.OrdinalIgnoreCase )
			|| serverError.Contains( "force_released", StringComparison.OrdinalIgnoreCase );
	}

	internal static string FormatDeleteError( string? serverError, bool isPermanentDelete )
	{
		if( string.IsNullOrWhiteSpace( serverError ) ) {
			return "refused";
		}
		if( !IsReleasedImmutabilityError( serverError ) ) {
			return serverError;
		}
		return isPermanentDelete
			? $"Released items are protected from permanent deletion. Unrelease them first or retry with force-delete (admin only). Server detail: {serverError}"
			: $"Released items cannot be deleted. Unrelease them first or contact a PDM administrator. Server detail: {serverError}";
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
		if( entryIds is not { Count: > 0 } )
			return false;
		Result<List<HpEntry>> readResult = await ReadEntriesByIdChunksAsync(
			entryIds, extraFilter: null, context.Token ).ConfigureAwait( false );
		if( !readResult.Ok ) {
			context.Log( StatusMessage.ERROR,
				$"Could not load entries to {( deleted ? "delete" : "restore" )}: {readResult.Error}" );
			return false;
		}
		return await SetDeletedAsync( [ .. readResult.Value! ], deleted, context.Log, context.Token ).ConfigureAwait( false );
	}

	internal static async Task<bool> RestoreDirectoryAsync( int directoryId, bool withSubdirectories, OpContext context )
	{
		Result<IReadOnlyList<int>> dirRestore = await HpDirectory.RestoreAsync(
			[ directoryId ], recursive: withSubdirectories, token: context.Token ).ConfigureAwait( false );
		if( !dirRestore.Ok ) {
			context.Log( StatusMessage.ERROR, $"Could not restore directory {directoryId}: {dirRestore.Error}" );
			return false;
		}
		int restoredDirCount = dirRestore.ValueOr( [] ).Count;

		HpEntry[] entries;
		if( withSubdirectories ) {
			Result<IReadOnlyList<int>> idsResult = await HpDirectory.GetDirectoryEntryIDsAsync(
				directoryId, withSubEntries: true, withDeleted: true, token: context.Token ).ConfigureAwait( false );
			if( !idsResult.Ok ) {
				context.Log( StatusMessage.ERROR, $"Could not list the directory's entries: {idsResult.Error}" );
				return false;
			}
			IReadOnlyList<int> ids = idsResult.ValueOr( [] );
			if( ids.Count == 0 ) {
				return restoredDirCount > 0;
			}
			Result<List<HpEntry>> entriesResult = await ReadEntriesByIdChunksAsync(
				ids, OdooDomain.Where( nameof( HpEntry.deleted ), true ), context.Token ).ConfigureAwait( false );
			if( !entriesResult.Ok ) {
				context.Log( StatusMessage.ERROR, $"Could not load deleted entries to restore: {entriesResult.Error}" );
				return false;
			}
			entries = [ .. entriesResult.Value! ];
		} else {
			OdooDomain filter = OdooDomain.Where( nameof( HpEntry.deleted ), true )
				.And( nameof( HpEntry.dir_id ), directoryId );
			Result<HpEntry[]> entriesResult = await Repository<HpEntry>.SearchReadAsync(
				filter, new FieldSelection( Excluded: DeleteExcludedFields ), timeoutMs: EntryReadTimeoutMs, token: context.Token )
				.ConfigureAwait( false );
			if( !entriesResult.Ok ) {
				context.Log( StatusMessage.ERROR, $"Could not load deleted entries to restore: {entriesResult.Error}" );
				return false;
			}
			entries = entriesResult.Value ?? [];
		}
		if( entries.Length == 0 ) {
			return restoredDirCount > 0;
		}
		return await SetDeletedAsync( entries, deleted: false, context.Log, context.Token ).ConfigureAwait( false );
	}

	private static async Task<Result<List<HpEntry>>> ReadEntriesByIdChunksAsync(
		IReadOnlyList<int> entryIds, OdooDomain? extraFilter, CancellationToken token )
	{
		if( entryIds.Count == 0 )
			return Result<List<HpEntry>>.Success( [] );
		FieldSelection fields = new( Excluded: DeleteExcludedFields );
		Result<HpEntry[]>[] pages = await OdooRpc.FetchChunksAsync(
			entryIds, EntryReadChunkSize, pause: null,
			( chunk, ct ) => extraFilter is null
				? Repository<HpEntry>.ReadAsync( chunk, fields, timeoutMs: EntryReadTimeoutMs, token: ct ).AsTask()
				: Repository<HpEntry>.SearchReadAsync(
					extraFilter.And( nameof( HpEntry.id ), Operators.In, chunk ), fields, timeoutMs: EntryReadTimeoutMs, token: ct ),
			token ).ConfigureAwait( false );

		List<HpEntry> entries = new( entryIds.Count );
		foreach( Result<HpEntry[]> page in pages ) {
			if( !page.Ok )
				return Result<List<HpEntry>>.Fail( page.Error, page.FailureKind );
			if( page.Value is { Length: > 0 } rows )
				entries.AddRange( rows );
		}
		return Result<List<HpEntry>>.Success( entries );
	}

	private static void ApplyDeleteResult(
		HpEntry entry, bool deleted, bool succeeded, string? error, Action<StatusMessage, string>? log )
	{
		if( succeeded ) {
			entry.LastError = null;
			entry.deleted = deleted;
		} else {
			entry.LastError = error;
			string detail = deleted && IsReleasedImmutabilityError( error )
				? FormatDeleteError( error, isPermanentDelete: false )
				: error ?? "refused by the server";
			log?.Invoke( StatusMessage.ERROR,
				$"Could not mark {entry.name} {( deleted ? "deleted" : "restored" )}: {detail}" );
		}
	}
}