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

	private static readonly ConcurrentDictionary<string, byte> NoDirectDependencyServerUrls =
		new( StringComparer.OrdinalIgnoreCase );
	private static readonly string[] LatestVersionIdFields = [ nameof( HpEntry.latest_version_id ) ];
	private static readonly string[] EntryOwnershipFields = [ nameof( HpEntry.id ), nameof( HpEntry.checkout_user ) ];
	private static readonly string[] MissingMethodHints =
		[ "AttributeError", "has no attribute", "doesn't exist", "does not exist", "not found" ];

	public static OdooDomain BuildILikeOrDomain( string field, IReadOnlyList<string> values )
	{
		OdooDomain filter = OdooDomain.Where( field, Operators.ILikeEqual, PwaPaths.EscapeLikeLiteral( values[ 0 ] ) );
		for( int i = 1; i < values.Count; i++ )
			filter |= OdooDomain.Where( field, Operators.ILikeEqual, PwaPaths.EscapeLikeLiteral( values[ i ] ) );
		return filter;
	}

	public static async Task<HpVersion[]> FetchVersionsChunkedAsync(
		IReadOnlyList<int> versionIds, string[] includedFields, int chunkSize = VersionReadChunkSize,
		OperationPauseController? pause = null, int? maxParallelism = null, string? throwErrorPrefix = null,
		CancellationToken token = default )
	{
		if( versionIds.Count == 0 )
			return [];

		HpVersion[]?[] pages = await OdooRpc.FetchChunksAsync(
			versionIds, chunkSize, pause,
			async ( chunk, ct ) =>
			{
				if( throwErrorPrefix is null )
					return await HpVersion.GetRecordsByIdsAsync( chunk, includedFields: includedFields, token: ct )
						.ConfigureAwait( false );
				Result<HpVersion[]> res = await Repository<HpVersion>.ReadAsync(
					chunk, FieldSelection.Only( includedFields ), token: ct ).ConfigureAwait( false );
				return res.Ok ? res.Value : throw new OdooException( $"{throwErrorPrefix}: {res.Error}" );
			}, token, maxParallelism ).ConfigureAwait( false );
		return OdooRpc.Flatten( pages );
	}

	public static async Task<Dictionary<int, HpVersion>> FetchVersionsMapAsync(
		IReadOnlyList<int> versionIds, string[] includedFields, int chunkSize,
		OperationPauseController? pause, int? maxParallelism, string? throwErrorPrefix, CancellationToken token )
	{
		HpVersion[] versions = await FetchVersionsChunkedAsync(
			versionIds, includedFields, chunkSize, pause, maxParallelism, throwErrorPrefix, token ).ConfigureAwait( false );
		Dictionary<int, HpVersion> map = new( versions.Length );
		foreach( HpVersion v in versions )
		{
			if( v.id is int vid and > 0 )
				map[ vid ] = v;
		}
		return map;
	}

	public static async Task<IReadOnlyList<int>> ExpandWithDependenciesAsync(
		IReadOnlyList<int> entryIds, Action<StatusMessage, string> log,
		CancellationToken token = default, OperationPauseController? pause = null )
	{
		if( entryIds.Count == 0 )
			return [];
		HashSet<int> allIds = [ .. entryIds ];
		string serverKey = OdooDefaults.Instance?.OdooUrl ?? "";

		if( string.IsNullOrEmpty( serverKey ) || !NoDirectDependencyServerUrls.ContainsKey( serverKey ) )
		{
			IReadOnlyList<int> firstChunk = entryIds.Count <= RpcIdChunkSize
				? entryIds : OdooRpc.SliceChunk( entryIds, 0, RpcIdChunkSize );
			Result<IReadOnlyList<int>> firstDirect = await OperationPauseController.RunScopedAsync( pause,
				() => OdooRpc.ExecuteAsync<IReadOnlyList<int>>( HpVersion.ModelName,
					"get_recursive_dependency_entries_by_entries", [ firstChunk ], DependencyTimeoutMs, token ),
				token ).ConfigureAwait( false );

			if( firstDirect.Ok )
			{
				if( firstDirect.Value is { Count: > 0 } depIds )
					allIds.UnionWith( depIds );
				if( entryIds.Count > RpcIdChunkSize )
				{
					int checkedEntries = firstChunk.Count;
					await FetchAndUnionDepsAsync(
						"get_recursive_dependency_entries_by_entries",
						OdooRpc.SliceChunk( entryIds, RpcIdChunkSize, entryIds.Count - RpcIdChunkSize ),
						allIds, pause,
						count => log( StatusMessage.PROCESSING,
							$"Checked dependencies for {Interlocked.Add( ref checkedEntries, count )}/{entryIds.Count} entries..." ),
						null, token ).ConfigureAwait( false );
				}
				return [ .. allIds ];
			}
			if( IsMissingMethodError( firstDirect.Error ) && !string.IsNullOrEmpty( serverKey ) )
				NoDirectDependencyServerUrls.TryAdd( serverKey, 0 );
		}

		List<int>?[] versionIdPages = await OdooRpc.FetchChunksAsync(
			entryIds, RpcIdChunkSize, pause, ReadLatestVersionIdsAsync, token ).ConfigureAwait( false );
		List<int> versionIds = [ .. versionIdPages.OfType<List<int>>().SelectMany( static p => p ) ];
		if( versionIds.Count > 0 )
		{
			await FetchAndUnionDepsAsync(
				"get_recursive_dependency_entries", versionIds, allIds, pause, null,
				err => log( StatusMessage.WARNING, $"Dependencies could not be listed: {err}" ), token )
				.ConfigureAwait( false );
		}
		return [ .. allIds ];
	}

	/// <summary>Resolves parent <see cref="HpEntry.checkout_user"/> for historical versions whose own checkout_user is empty.</summary>
	public static async Task PopulateEntryCheckoutOwnershipAsync( IReadOnlyList<HpVersion> versions, CancellationToken token )
	{
		int me = OdooDefaults.Instance?.OdooId ?? 0;
		if( versions.Count == 0 || me <= 0 )
			return;
		int[] entryIds = [ .. versions
			.Where( static v => v.checkout_user?.id is null && v.entry_id?.id is > 0 )
			.Select( static v => v.entry_id!.id!.Value )
			.Distinct() ];
		if( entryIds.Length == 0 )
			return;

		Result<List<HpEntry>> entriesResult = await SearchEntriesByIdChunksAsync(
			entryIds, extraFilter: null, FieldSelection.Only( EntryOwnershipFields ), token ).ConfigureAwait( false );
		if( entriesResult.Ok && entriesResult.Value is { Count: > 0 } entries )
			ShapeCheckoutOwnership( versions, entries, me );
	}

	public static async Task<Result<List<HpEntry>>> SearchEntriesByIdChunksAsync(
		IReadOnlyList<int> entryIds, OdooDomain? extraFilter, FieldSelection fields, CancellationToken token )
	{
		if( entryIds.Count == 0 )
			return Result<List<HpEntry>>.Success( [] );

		Result<HpEntry[]>[] pages = await OdooRpc.FetchChunksAsync(
			entryIds, RpcIdChunkSize, pause: null,
			( chunk, ct ) => Repository<HpEntry>.SearchReadAsync(
				extraFilter is null ? OdooDomain.IdIn( chunk ) : extraFilter.And( nameof( HpEntry.id ), Operators.In, chunk ),
				fields, token: ct ),
			token ).ConfigureAwait( false );

		List<HpEntry> entries = new( entryIds.Count );
		foreach( Result<HpEntry[]> batch in pages )
		{
			if( !batch.Ok )
				return Result<List<HpEntry>>.Fail( batch.Error );
			if( batch.Value is { Length: > 0 } rows )
				entries.AddRange( rows );
		}
		return Result<List<HpEntry>>.Success( entries );
	}

	internal static void ShapeCheckoutOwnership(
		IReadOnlyList<HpVersion> versions, IReadOnlyList<HpEntry> entries, int currentUserId )
	{
		Dictionary<int, int?> checkoutHolderByEntryId = new( entries.Count );
		foreach( HpEntry e in entries )
		{
			if( e.id is int eid and > 0 )
				checkoutHolderByEntryId[ eid ] = e.checkout_user?.id;
		}
		foreach( HpVersion v in versions )
		{
			if( v.checkout_user?.id is null && v.entry_id?.id is int eid
				&& checkoutHolderByEntryId.TryGetValue( eid, out int? holder ) )
				v.IsEntryCheckedOutToCurrentUser = holder == currentUserId;
		}
	}

	private static async Task FetchAndUnionDepsAsync(
		string method, IReadOnlyList<int> ids, HashSet<int> target, OperationPauseController? pause,
		Action<int>? onChunkDone, Action<string?>? onError, CancellationToken token )
	{
		IReadOnlyList<int>?[] pages = await OdooRpc.FetchChunksAsync(
			ids, RpcIdChunkSize, pause,
			async ( chunk, ct ) =>
			{
				Result<IReadOnlyList<int>> res = await OdooRpc.ExecuteAsync<IReadOnlyList<int>>(
					HpVersion.ModelName, method, [ chunk ], DependencyTimeoutMs, ct ).ConfigureAwait( false );
				onChunkDone?.Invoke( chunk.Count );
				if( res.Ok )
					return res.Value;
				onError?.Invoke( res.Error );
				return null;
			}, token ).ConfigureAwait( false );

		foreach( IReadOnlyList<int>? page in pages )
		{
			if( page is { Count: > 0 } )
				target.UnionWith( page );
		}
	}

	private static async Task<List<int>?> ReadLatestVersionIdsAsync( IReadOnlyList<int> entryIds, CancellationToken token )
	{
		Result<JsonElement> rows = await OdooRpc.ExecuteAsync<JsonElement>(
			HpEntry.ModelName, "read", [ entryIds, LatestVersionIdFields ], 90_000, token ).ConfigureAwait( false );
		if( !rows.Ok || rows.Value.ValueKind != JsonValueKind.Array )
			return null;

		List<int> pageIds = new( entryIds.Count );
		foreach( JsonElement row in rows.Value.EnumerateArray() )
		{
			if( row.ValueKind != JsonValueKind.Object
				|| !row.TryGetProperty( nameof( HpEntry.latest_version_id ), out JsonElement lv ) )
				continue;
			int vid = lv.ValueKind switch
			{
				JsonValueKind.Array when lv.GetArrayLength() > 0
					&& lv[ 0 ].ValueKind == JsonValueKind.Number && lv[ 0 ].TryGetInt32( out int a ) => a,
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
			&& Array.Exists( MissingMethodHints, h => error.Contains( h, StringComparison.OrdinalIgnoreCase ) );
}
