using System.Collections.Concurrent;
using System.Text.Json;

using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.Core.Queries;

/// <summary>Chunked dependency, entry, version, and ownership RPC queries (LoadAsync -> Shape).</summary>
internal static class QueryDependencies
{
	private const int RpcIdChunkSize = 10_000;
	private const int DependencyTimeoutMs = 1_000_000;
	private const int VersionReadChunkSize = 2000;
	private static readonly ConcurrentDictionary<string, byte> NoDirectDependencyServerUrls = new( StringComparer.OrdinalIgnoreCase );
	private static readonly string[] LatestVersionIdFields = [ nameof( HpEntry.latest_version_id ) ];
	private static readonly string[] EntryOwnershipFields = [ nameof( HpEntry.id ), nameof( HpEntry.checkout_user ) ];

	public static async Task<IReadOnlyList<int>> ExpandWithDependenciesAsync(
		IReadOnlyList<int> entryIds,
		Action<StatusMessage, string> log,
		CancellationToken token = default,
		OperationPauseController? pause = null )
	{
		HashSet<int> allIds = [ .. entryIds ];
		string serverKey = OdooDefaults.Instance?.OdooUrl ?? "";
		bool useDirectEntryRpc = string.IsNullOrEmpty( serverKey ) || !NoDirectDependencyServerUrls.ContainsKey( serverKey );

		if( useDirectEntryRpc && entryIds.Count > 0 )
		{
			await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );
			token.ThrowIfCancellationRequested();
			IReadOnlyList<int> firstChunk = entryIds.Count <= RpcIdChunkSize ? entryIds : OdooRpc.SliceChunk( entryIds, 0, RpcIdChunkSize );
			Result<IReadOnlyList<int>> firstDirect;
			using( OperationPauseController.EnterScope( pause ) )
				firstDirect = await OdooRpc.ExecuteAsync<IReadOnlyList<int>>( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries", [ firstChunk ], DependencyTimeoutMs, token ).ConfigureAwait( false );
			if( firstDirect.Ok )
			{
				if( firstDirect.Value is { Count: > 0 } depIds )
					allIds.UnionWith( depIds );
				if( entryIds.Count > RpcIdChunkSize )
				{
					int checkedEntries = firstChunk.Count;
					IReadOnlyList<int>?[] remainingDeps = await OdooRpc.FetchChunksAsync(
						OdooRpc.SliceChunk( entryIds, RpcIdChunkSize, entryIds.Count - RpcIdChunkSize ),
						RpcIdChunkSize,
						pause,
						async ( chunk, ct ) =>
						{
							Result<IReadOnlyList<int>> direct = await OdooRpc.ExecuteAsync<IReadOnlyList<int>>( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries", [ chunk ], DependencyTimeoutMs, ct ).ConfigureAwait( false );
							int done = Interlocked.Add( ref checkedEntries, chunk.Count );
							log( StatusMessage.PROCESSING, $"Checked dependencies for {done}/{entryIds.Count} entries..." );
							return direct.Ok ? direct.Value : null;
						},
						token ).ConfigureAwait( false );
					ShapeUnionPages( allIds, remainingDeps );
				}
				return [ .. allIds ];
			}
			if( IsMissingMethodError( firstDirect.Error ) && !string.IsNullOrEmpty( serverKey ) )
				NoDirectDependencyServerUrls.TryAdd( serverKey, 0 );
		}

		if( entryIds.Count == 0 )
			return [ .. allIds ];

		List<int>?[] versionIdPages = await OdooRpc.FetchChunksAsync( entryIds, RpcIdChunkSize, pause, ReadLatestVersionIdsAsync, token ).ConfigureAwait( false );
		List<int> versionIds = new( entryIds.Count );
		for( int i = 0; i < versionIdPages.Length; i++ )
		{
			if( versionIdPages[ i ] is { Count: > 0 } page )
				versionIds.AddRange( page );
		}

		if( versionIds.Count > 0 )
		{
			IReadOnlyList<int>?[] depPages = await OdooRpc.FetchChunksAsync(
				versionIds,
				RpcIdChunkSize,
				pause,
				async ( chunk, ct ) =>
				{
					Result<IReadOnlyList<int>> dependencies = await OdooRpc.ExecuteAsync<IReadOnlyList<int>>( HpVersion.ModelName, "get_recursive_dependency_entries", [ chunk ], DependencyTimeoutMs, ct ).ConfigureAwait( false );
					if( dependencies.Ok )
						return dependencies.Value;
					log( StatusMessage.WARNING, $"Dependencies could not be listed: {dependencies.Error}" );
					return null;
				},
				token ).ConfigureAwait( false );
			ShapeUnionPages( allIds, depPages );
		}

		return [ .. allIds ];
	}

	public static async Task<HpVersion[]> FetchVersionsByIdsChunkedAsync(
		IReadOnlyList<int> versionIds,
		string[] includedFields,
		OperationPauseController? pause,
		CancellationToken token )
	{
		if( versionIds.Count == 0 )
			return [];
		HpVersion[]?[] pages = await OdooRpc.FetchChunksAsync(
			versionIds,
			VersionReadChunkSize,
			pause,
			async ( chunk, ct ) => await HpVersion.GetRecordsByIdsAsync( chunk, includedFields: includedFields, token: ct ).ConfigureAwait( false ),
			token ).ConfigureAwait( false );
		return OdooRpc.Flatten( pages );
	}

	/// <summary>
	/// Resolves parent <see cref="HpEntry.checkout_user"/> for historical versions whose own <c>checkout_user</c>
	/// is empty (since Odoo stores checkout only on <c>latest_version_id</c>), keeping local edits writable when the
	/// current user holds the entry checkout.
	/// </summary>
	public static async Task PopulateEntryCheckoutOwnershipAsync(
		IReadOnlyList<HpVersion> versions,
		CancellationToken token )
	{
		if( versions.Count == 0 )
			return;
		int me = OdooDefaults.Instance?.OdooId ?? 0;
		if( me <= 0 )
			return;

		List<int> entryIds = [];
		HashSet<int> seen = [];
		for( int i = 0; i < versions.Count; i++ )
		{
			HpVersion v = versions[ i ];
			if( v.checkout_user?.id is null && v.entry_id?.id is int eid and > 0 && seen.Add( eid ) )
				entryIds.Add( eid );
		}
		if( entryIds.Count == 0 )
			return;

		Result<List<HpEntry>> entriesResult = await SearchEntriesByIdChunksAsync(
			entryIds,
			extraFilter: null,
			FieldSelection.Only( EntryOwnershipFields ),
			token ).ConfigureAwait( false );
		if( !entriesResult.Ok || entriesResult.Value is not { Count: > 0 } entries )
			return;

		ShapeCheckoutOwnership( versions, entries, me );
	}

	public static async Task<Result<List<HpEntry>>> SearchEntriesByIdChunksAsync(
		IReadOnlyList<int> entryIds,
		OdooDomain? extraFilter,
		FieldSelection fields,
		CancellationToken token )
	{
		if( entryIds.Count == 0 )
			return Result<List<HpEntry>>.Success( [] );

		Result<HpEntry[]>[] pages = await OdooRpc.FetchChunksAsync(
			entryIds,
			RpcIdChunkSize,
			pause: null,
			( chunk, ct ) => Repository<HpEntry>.SearchReadAsync(
				extraFilter is null ? OdooDomain.IdIn( chunk ) : extraFilter.And( nameof( HpEntry.id ), Operators.In, chunk ),
				fields,
				token: ct ),
			token ).ConfigureAwait( false );

		List<HpEntry> entries = new( entryIds.Count );
		for( int i = 0; i < pages.Length; i++ )
		{
			Result<HpEntry[]> batch = pages[ i ];
			if( !batch.Ok )
				return Result<List<HpEntry>>.Fail( batch.Error );
			if( batch.Value is { Length: > 0 } rows )
				entries.AddRange( rows );
		}
		return Result<List<HpEntry>>.Success( entries );
	}

	internal static void ShapeCheckoutOwnership( IReadOnlyList<HpVersion> versions, IReadOnlyList<HpEntry> entries, int currentUserId )
	{
		Dictionary<int, int?> checkoutHolderByEntryId = new( entries.Count );
		for( int i = 0; i < entries.Count; i++ )
		{
			HpEntry e = entries[ i ];
			if( e.id is int eid and > 0 )
				checkoutHolderByEntryId[ eid ] = e.checkout_user?.id;
		}

		for( int i = 0; i < versions.Count; i++ )
		{
			HpVersion v = versions[ i ];
			if( v.checkout_user?.id is null
				&& v.entry_id?.id is int eid
				&& checkoutHolderByEntryId.TryGetValue( eid, out int? holder ) )
			{
				v.IsEntryCheckedOutToCurrentUser = holder == currentUserId;
			}
		}
	}

	private static void ShapeUnionPages( HashSet<int> ids, IReadOnlyList<int>?[] pages )
	{
		for( int i = 0; i < pages.Length; i++ )
		{
			if( pages[ i ] is { Count: > 0 } page )
				ids.UnionWith( page );
		}
	}

	private static async Task<List<int>?> ReadLatestVersionIdsAsync( IReadOnlyList<int> entryIds, CancellationToken token )
	{
		Result<JsonElement> rows = await OdooRpc.ExecuteAsync<JsonElement>(
			HpEntry.ModelName,
			"read",
			[ entryIds, LatestVersionIdFields ],
			90_000,
			token ).ConfigureAwait( false );
		if( !rows.Ok || rows.Value.ValueKind != JsonValueKind.Array )
			return null;
		List<int> pageIds = new( entryIds.Count );
		foreach( JsonElement row in rows.Value.EnumerateArray() )
		{
			if( row.ValueKind != JsonValueKind.Object || !row.TryGetProperty( nameof( HpEntry.latest_version_id ), out JsonElement lv ) )
				continue;
			int vid = lv.ValueKind switch
			{
				JsonValueKind.Array when lv.GetArrayLength() > 0 && lv[ 0 ].ValueKind == JsonValueKind.Number && lv[ 0 ].TryGetInt32( out int a ) => a,
				JsonValueKind.Number when lv.TryGetInt32( out int n ) => n,
				_ => 0,
			};
			if( vid > 0 )
				pageIds.Add( vid );
		}
		return pageIds;
	}

	private static bool IsMissingMethodError( string? error )
		=> error is { Length: > 0 }
			&& ( error.Contains( "AttributeError", StringComparison.OrdinalIgnoreCase )
				|| error.Contains( "has no attribute", StringComparison.OrdinalIgnoreCase )
				|| error.Contains( "doesn't exist", StringComparison.OrdinalIgnoreCase )
				|| error.Contains( "does not exist", StringComparison.OrdinalIgnoreCase )
				|| error.Contains( "not found", StringComparison.OrdinalIgnoreCase ) );
}
