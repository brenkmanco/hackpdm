using System.Collections.Frozen;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Services;

namespace HackPDM.Core.Odoo;

/// <summary>Typed Odoo JSON-RPC client with idempotent transport retries.</summary>
public static class OdooRpc
{
	public const string JsonRpcEndpoint = "/jsonrpc";

	public static int CommonTimeout { get; set; } = 3000;
	public static int ObjectTimeout { get; set; } = 5000;
	public const int LongTimeout = 10000;
	/// <summary>Timeout for calls whose cost grows with the payload (bulk create/write, inline file reads, commit bookkeeping).</summary>
	public const int BulkTimeout = 120_000;

	private static OdooDefaults Settings => OdooDefaults.Instance;

	private static readonly FrozenSet<string> IdempotentObjectMethods = new HashSet<string>( StringComparer.Ordinal )
	{
		"search", "search_read", "read", "search_count", "smart_read", "related_browse",
		"get_entries", "get_all_entry_ids", "get_children_directories_by_id",
		"get_recursive_dependency_versions", "get_recursive_dependency_entries",
		"get_recursive_dependency_entries_by_entries", "dependency_graph",
		"read_contents", "upload_chunk", "bundle_chunk", "has_group",
	}.ToFrozenSet( StringComparer.Ordinal );

	private static bool IsIdempotentCall( string service, string method, IReadOnlyList<object?> args )
	{
		if( service == "common" && method == "version" )
			return true;
		if( service == "object" && method == "execute" && args.Count >= 5 && args[ 4 ] is string modelMethod )
			return IdempotentObjectMethods.Contains( modelMethod );
		return false;
	}

	private static bool IsTransientTransportError( Exception e, CancellationToken callerToken )
		=> !callerToken.IsCancellationRequested
			&& ( e is TaskCanceledException
				|| e is HttpIOException
				|| e is IOException
				|| ( e is HttpRequestException http
					&& http.StatusCode is null
						or HttpStatusCode.BadGateway
						or HttpStatusCode.ServiceUnavailable
						or HttpStatusCode.GatewayTimeout
						or HttpStatusCode.RequestTimeout ) );

	public static Task<Result<JsonElement>> CallAsync(
		string service,
		string method,
		IReadOnlyList<object?> args,
		int? timeoutMs = null,
		CancellationToken token = default )
		=> CallAndParseAsync(
			service, method, args,
			static el => Result<JsonElement>.Success( el.ValueKind == JsonValueKind.Undefined ? default : el.Clone() ),
			timeoutMs, token );

	internal static async Task<Result<T>> CallAndParseAsync<T>(
		string service,
		string method,
		IReadOnlyList<object?> args,
		Func<JsonElement, Result<T>> parse,
		int? timeoutMs = null,
		CancellationToken token = default )
	{
		OdooConnectionSettings conn = Settings.Connection;
		if( OdooEndpoint.InsecureReason( conn.OdooUrl, allowPlainHttp: !conn.OdooUseHttps ) is { } insecure )
			return Result<T>.Fail( insecure );

		JsonRpcRequest request = new()
		{
			Params = new() { Service = service, Method = method, Args = [ .. args.Select( OdooValues.ToRpc ) ] },
		};

		string logCategory = service == "object"
			&& method is "execute" or "execute_kw"
			&& args.Count >= 4
			&& args[ 3 ] is "hp.error.group" or "hp.diagnostics.bundle"
			? "Telemetry"
			: nameof( OdooRpc );

		int maxAttempts = IsIdempotentCall( service, method, args ) ? 3 : 1;
		for( int attempt = 1; attempt <= maxAttempts; attempt++ )
		{
			try
			{
				return await request.SendJsonAsync(
					conn.OdooUrl + JsonRpcEndpoint,
					root => OdooTransport.ParseRpcResult( root, parse ),
					timeoutMs ?? ObjectTimeout,
					token: token ).ConfigureAwait( false );
			}
			catch( OperationCanceledException ) when( token.IsCancellationRequested )
			{
				throw;
			}
			catch( Exception e ) when( attempt < maxAttempts && IsTransientTransportError( e, token ) )
			{
				int delayMs = attempt == 1 ? 250 : 750;
				HackLogger.Warn( logCategory, $"Transient RPC error on {service}.{method} (attempt {attempt}/{maxAttempts}), retrying in {delayMs}ms: {Describe( e )}" );
				await Task.Delay( delayMs, token ).ConfigureAwait( false );
			}
			catch( Exception e )
			{
				string detail = Describe( e );
				HackLogger.Error( logCategory, $"RPC transport error on {service}.{method}: {detail}", e );
				return Result<T>.FailTransport( detail );
			}
		}
		return Result<T>.FailTransport( "no response from the server" );
	}

	public static Task<Result<T>> ExecuteAsync<T>(
		string model,
		string method,
		IReadOnlyList<object?> args,
		int? timeoutMs = null,
		CancellationToken token = default )
		=> ExecuteAndParseAsync( model, method, args, Convert<T>, timeoutMs, token );

	internal static Task<Result<T>> ExecuteAndParseAsync<T>(
		string model,
		string method,
		IReadOnlyList<object?> args,
		Func<JsonElement, Result<T>> parse,
		int? timeoutMs = null,
		CancellationToken token = default )
	{
		OdooConnectionSettings conn = Settings.Connection;
		return CallAndParseAsync(
			"object",
			"execute",
			[ conn.OdooDb, Settings.OdooId, conn.OdooPass, model, method, .. args ],
			parse,
			timeoutMs,
			token );
	}

	public static async Task<Result<int>> LoginAsync( int? timeoutMs = null, CancellationToken token = default )
	{
		long startEpoch = Settings.ConnectionEpoch;

		Result<int> FailLogin( string error )
		{
			Settings.ClearOdooIdFromLoginFailure( startEpoch );
			return Result<int>.Fail( error );
		}

		OdooConnectionSettings conn = Settings.Connection;
		if( string.IsNullOrEmpty( conn.OdooDb )
			|| string.IsNullOrEmpty( conn.OdooUser )
			|| string.IsNullOrEmpty( conn.OdooPass ) )
			return FailLogin( "the database, user name and password must be set" );

		Result<JsonElement> raw = await CallAsync(
			"common",
			"login",
			[ conn.OdooDb, conn.OdooUser, conn.OdooPass ],
			timeoutMs ?? CommonTimeout,
			token ).ConfigureAwait( false );
		if( !raw.Ok )
			return FailLogin( raw.Error );

		int uid = raw.Value.ValueKind switch
		{
			JsonValueKind.Number when raw.Value.TryGetInt32( out int parsedUid ) => parsedUid,
			JsonValueKind.String when int.TryParse( raw.Value.GetString(), out int parsed ) => parsed,
			_ => 0,
		};
		if( uid <= 0 )
			return FailLogin( "login username or password failed" );

		if( !Settings.TryCommitLogin( startEpoch, uid ) )
			return Result<int>.Fail( "connection settings changed during login" );

		return Result<int>.Success( uid );
	}

	internal static string Describe( Exception exc )
	{
		List<string> parts = [];
		for( Exception? e = exc; e is not null; e = e.InnerException )
		{
			if( parts.Count == 0 || parts[ ^1 ] != e.Message )
				parts.Add( e.Message );
		}
		return string.Join( " -> ", parts );
	}

	public static Task<Result<IReadOnlyList<int>>> SearchAsync(
		string model, OdooDomain? domain = null, int? limit = null, int? timeoutMs = null, CancellationToken token = default )
		=> ExecuteAsync<IReadOnlyList<int>>(
			model, "search", limit is null ? [ domain ?? OdooDomain.All ] : [ domain ?? OdooDomain.All, 0, limit ], timeoutMs, token );

	public static Task<Result<int>> SearchCountAsync(
		string model, OdooDomain? domain = null, int? timeoutMs = null, CancellationToken token = default )
		=> ExecuteAsync<int>( model, "search_count", [ domain ?? OdooDomain.All ], timeoutMs, token );

	public static T[] SliceChunk<T>( IReadOnlyList<T> source, int offset, int maxSize )
	{
		int count = Math.Min( maxSize, source.Count - offset );
		T[] chunk = new T[ count ];
		for( int i = 0; i < count; i++ )
			chunk[ i ] = source[ offset + i ];
		return chunk;
	}

	/// <summary>How many chunked lookups run at once: the server's concurrency setting, kept between 2 and 4.</summary>
	public static int ChunkParallelism
		=> Math.Clamp( OdooDefaults.Instance?.Lookups.ConcurrencySize ?? OdooLookupCache.DefaultConcurrency, 2, 4 );

	/// <summary>
	/// Fetches <paramref name="items"/> in chunks of at most <paramref name="chunkSize"/> and returns one page per chunk, in order.
	/// Each call first waits while <paramref name="pause"/> is paused and counts as active work while it runs.
	/// When everything fits in one chunk it is fetched inline with <paramref name="items"/> itself; otherwise
	/// <paramref name="parallelism"/> (default <see cref="ChunkParallelism"/>) chunks run at a time.
	/// </summary>
	public static async Task<TPage[]> FetchChunksAsync<TItem, TPage>(
		IReadOnlyList<TItem> items,
		int chunkSize,
		OperationPauseController? pause,
		Func<IReadOnlyList<TItem>, CancellationToken, Task<TPage>> fetch,
		CancellationToken token,
		int? parallelism = null )
	{
		if( items.Count <= chunkSize )
			return [ await OperationPauseController.RunScopedAsync( pause, () => fetch( items, token ), token )
				.ConfigureAwait( false ) ];

		TPage[] pages = new TPage[ ( items.Count + chunkSize - 1 ) / chunkSize ];
		await Parallel.ForEachAsync(
			Enumerable.Range( 0, pages.Length ),
			AsyncHelper.ParallelOptions( parallelism ?? ChunkParallelism, token ),
			async ( chunkIndex, ct ) => pages[ chunkIndex ] = await OperationPauseController.RunScopedAsync(
				pause, () => fetch( SliceChunk( items, chunkIndex * chunkSize, chunkSize ), ct ), ct ).ConfigureAwait( false ) )
			.ConfigureAwait( false );
		return pages;
	}

	internal static async Task<T[]> FetchFlatChunksAsync<TItem, T>(
		IReadOnlyList<TItem> items,
		int chunkSize,
		OperationPauseController? pause,
		Func<IReadOnlyList<TItem>, CancellationToken, Task<T[]?>> fetch,
		CancellationToken token,
		int? parallelism = null )
	{
		if( items.Count == 0 )
			return [];
		T[]?[] pages = await FetchChunksAsync( items, chunkSize, pause, fetch, token, parallelism ).ConfigureAwait( false );
		return pages.Length == 1 ? pages[ 0 ] ?? [] : Flatten( pages );
	}

	/// <summary>Joins the non-null <paramref name="pages"/> into one array, in order.</summary>
	public static T[] Flatten<T>( T[]?[] pages )
	{
		int total = pages.Sum( static p => p?.Length ?? 0 );
		if( total == 0 )
			return [];
		T[] all = new T[ total ];
		int pos = 0;
		foreach( T[]? page in pages )
		{
			if( page is not { Length: > 0 } )
				continue;
			Array.Copy( page, 0, all, pos, page.Length );
			pos += page.Length;
		}
		return all;
	}

	public static ValueTask<Result<IReadOnlyList<OdooRow>>> ReadAsync(
		string model,
		IReadOnlyList<int> ids,
		IReadOnlyList<string>? fields = null,
		int? timeoutMs = null,
		CancellationToken token = default )
		=> ids.Count == 0
			? ValueTask.FromResult( Result<IReadOnlyList<OdooRow>>.Success( [] ) )
			: new( ExecuteAsync<IReadOnlyList<OdooRow>>( model, "read", [ ids, fields ?? [] ], timeoutMs, token ) );

	public static Task<Result<IReadOnlyList<OdooRow>>> SearchReadAsync(
		string model, OdooDomain? domain = null, IReadOnlyList<string>? fields = null,
		int? limit = null, int? timeoutMs = null, CancellationToken token = default )
		=> ExecuteAsync<IReadOnlyList<OdooRow>>(
			model, "search_read",
			limit is null ? [ domain ?? OdooDomain.All, fields ?? [] ] : [ domain ?? OdooDomain.All, fields ?? [], 0, limit ],
			timeoutMs, token );

	public static Task<Result<int>> CreateAsync(
		string model, IReadOnlyDictionary<string, object?> values, int? timeoutMs = null, CancellationToken token = default )
		=> ExecuteAsync<int>( model, "create", [ values ], timeoutMs, token );

	public static Task<Result<IReadOnlyList<int>>> CreateManyAsync(
		string model, IEnumerable<IReadOnlyDictionary<string, object?>> values,
		int? timeoutMs = null, CancellationToken token = default )
		=> ExecuteAsync<IReadOnlyList<int>>( model, "create", [ values.ToList() ], timeoutMs, token );

	public static Task<Result<bool>> WriteAsync(
		string model, IReadOnlyList<int> ids, IReadOnlyDictionary<string, object?> values,
		int? timeoutMs = null, CancellationToken token = default )
		=> ExecuteAsync<bool>( model, "write", [ ids, values ], timeoutMs, token );

	public static ValueTask<Result<bool>> UnlinkAsync(
		string model, IReadOnlyList<int> ids, int? timeoutMs = null, CancellationToken token = default )
		=> ids.Count == 0
			? ValueTask.FromResult( Result<bool>.Success( true ) )
			: new( ExecuteAsync<bool>( model, "unlink", [ ids ], timeoutMs, token ) );

	public static Task<Result<int>> CreateCommitAsync( int? timeoutMs = null, CancellationToken token = default )
	{
		Dictionary<string, object?> values = Settings.Lookups.MyNode?.id is int nodeId and > 0
			? new Dictionary<string, object?> { [ nameof( HpPDMCommit.node_by ) ] = nodeId }
			: [];
		return CreateAsync( HpPDMCommit.ModelName, values, timeoutMs, token );
	}

	internal static Result<T> Convert<T>( JsonElement json )
	{
		static Result<T> Ok<TVal>( TVal val ) => Result<T>.Success( Unsafe.As<TVal, T>( ref val ) );
		try
		{
			if( typeof( T ) == typeof( JsonElement ) )
				return Ok( json.ValueKind == JsonValueKind.Undefined ? default : json.Clone() );
			if( typeof( T ) == typeof( bool ) )
				return Ok( json.ValueKind == JsonValueKind.True );
			if( typeof( T ) == typeof( int ) )
			{
				if( json.ValueKind != JsonValueKind.Number )
					return Ok( 0 );
				return json.TryGetInt32( out int intValue )
					? Ok( intValue )
					: Result<T>.Fail( $"unexpected result for {typeof( T ).Name}: value {json.GetRawText()} is outside Int32 range" );
			}
			if( typeof( T ) == typeof( string ) )
				return Ok( json.ValueKind == JsonValueKind.String ? json.GetString() : null );
			if( typeof( T ) == typeof( IReadOnlyList<int> ) )
				return Ok<IReadOnlyList<int>>( ReadInts( json ) );
			if( typeof( T ) == typeof( IReadOnlyList<OdooRow> ) )
				return Ok<IReadOnlyList<OdooRow>>( ReadRows( json ) );
			if( typeof( T ) == typeof( OdooRow ) )
				return Ok( json.ValueKind == JsonValueKind.Object ? Row( json ) : null );
			if( typeof( T ) == typeof( object ) )
				return Result<T>.Success( (T)OdooValues.FromJson( json )! );
			return Result<T>.Fail( $"unsupported RPC result type {typeof( T ).Name}" );
		}
		catch( Exception e ) when( e is JsonException or InvalidOperationException or FormatException or InvalidCastException or OverflowException )
		{
			return Result<T>.Fail( $"unexpected result for {typeof( T ).Name}: {e.Message}" );
		}
	}

	private static IReadOnlyList<int> ReadInts( JsonElement json )
	{
		if( json.ValueKind != JsonValueKind.Array || json.GetArrayLength() == 0 )
			return [];
		List<int> ids = new( json.GetArrayLength() );
		foreach( JsonElement item in json.EnumerateArray() )
		{
			if( item.ValueKind == JsonValueKind.Number && item.TryGetInt32( out int id ) )
				ids.Add( id );
		}
		return ids;
	}

	private static IReadOnlyList<OdooRow> ReadRows( JsonElement json )
		=> json.ValueKind != JsonValueKind.Array || json.GetArrayLength() == 0
			? []
			: [ .. json.EnumerateArray().Where( static e => e.ValueKind == JsonValueKind.Object ).Select( Row ) ];

	private static OdooRow Row( JsonElement json ) => OdooValues.FillJsonObject( new OdooRow(), json );
}