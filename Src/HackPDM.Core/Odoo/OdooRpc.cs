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
		"read_contents", "upload_chunk", "has_group",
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

	public static async Task<Result<JsonElement>> CallAsync(
		string service,
		string method,
		IReadOnlyList<object?> args,
		int? timeoutMs = null,
		CancellationToken token = default )
	{
		if( OdooEndpoint.InsecureReason( Settings.OdooUrl, allowPlainHttp: !Settings.OdooUseHttps ) is { } insecure )
			return Result<JsonElement>.Fail( insecure );

		List<object?> rpcArgs = new( args.Count );
		for( int i = 0; i < args.Count; i++ )
			rpcArgs.Add( OdooValues.ToRpc( args[ i ] ) );

		JsonRpcRequest request = new()
		{
			Params = new()
			{
				Service = service,
				Method = method,
				Args = rpcArgs,
			},
		};

		int maxAttempts = IsIdempotentCall( service, method, args ) ? 3 : 1;
		for( int attempt = 1; attempt <= maxAttempts; attempt++ )
		{
			try
			{
				JsonRpcResponse? response = await request.SendJsonAsync(
					Settings.OdooUrl + JsonRpcEndpoint,
					timeoutMs ?? ObjectTimeout,
					token: token ).ConfigureAwait( false );
				if( response is null )
					return Result<JsonElement>.Fail( "no response from the server" );
				if( response.Error is not null )
					return Result<JsonElement>.Fail( response.Error.Describe() );
				return Result<JsonElement>.Success( response.Result ?? default );
			}
			catch( OperationCanceledException ) when( token.IsCancellationRequested )
			{
				throw;
			}
			catch( Exception e ) when( attempt < maxAttempts && IsTransientTransportError( e, token ) )
			{
				int delayMs = attempt == 1 ? 250 : 750;
				HackLogger.Warn( nameof( OdooRpc ), $"Transient RPC error on {service}.{method} (attempt {attempt}/{maxAttempts}), retrying in {delayMs}ms: {Describe( e )}" );
				await Task.Delay( delayMs, token ).ConfigureAwait( false );
			}
			catch( Exception e )
			{
				string detail = Describe( e );
				HackLogger.Error( nameof( OdooRpc ), $"RPC transport error on {service}.{method}: {detail}", e );
				return Result<JsonElement>.Fail( detail );
			}
		}
		return Result<JsonElement>.Fail( "no response from the server" );
	}

	public static async Task<Result<T>> ExecuteAsync<T>(
		string model,
		string method,
		IReadOnlyList<object?> args,
		int? timeoutMs = null,
		CancellationToken token = default )
	{
		Result<JsonElement> raw = await CallAsync(
			"object",
			"execute",
			[ Settings.OdooDb, Settings.OdooId, Settings.OdooPass, model, method, .. args ],
			timeoutMs,
			token ).ConfigureAwait( false );
		return raw.Ok ? Convert<T>( raw.Value ) : Result<T>.Fail( raw.Error );
	}

	public static async Task<Result<int>> LoginAsync( int? timeoutMs = null, CancellationToken token = default )
	{
		if( string.IsNullOrEmpty( Settings.OdooDb )
			|| string.IsNullOrEmpty( Settings.OdooUser )
			|| string.IsNullOrEmpty( Settings.OdooPass ) )
		{
			Settings.OdooId = 0;
			return Result<int>.Fail( "the database, user name and password must be set" );
		}

		Result<JsonElement> raw = await CallAsync(
			"common",
			"login",
			[ Settings.OdooDb, Settings.OdooUser, Settings.OdooPass ],
			timeoutMs ?? CommonTimeout,
			token ).ConfigureAwait( false );
		if( !raw.Ok )
		{
			Settings.OdooId = 0;
			return Result<int>.Fail( raw.Error );
		}

		int uid = raw.Value.ValueKind switch
		{
			JsonValueKind.Number => raw.Value.GetInt32(),
			JsonValueKind.String when int.TryParse( raw.Value.GetString(), out int parsed ) => parsed,
			_ => 0,
		};
		if( uid <= 0 )
		{
			Settings.OdooId = 0;
			return Result<int>.Fail( "login username or password failed" );
		}

		Settings.OdooId = uid;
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
		string model,
		OdooDomain? domain = null,
		int? limit = null,
		int? timeoutMs = null,
		CancellationToken token = default )
		=> ExecuteAsync<IReadOnlyList<int>>(
			model,
			"search",
			limit is null ? [ domain ?? OdooDomain.All ] : [ domain ?? OdooDomain.All, 0, limit ],
			timeoutMs,
			token );

	public static Task<Result<int>> SearchCountAsync(
		string model,
		OdooDomain? domain = null,
		int? timeoutMs = null,
		CancellationToken token = default )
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
	public static int ChunkParallelism => Math.Clamp( OdooDefaults.Instance?.ConcurrencySize ?? OdooLookupCache.DefaultConcurrency, 2, 4 );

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
		{
			await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );
			token.ThrowIfCancellationRequested();
			using( OperationPauseController.EnterScope( pause ) )
				return [ await fetch( items, token ).ConfigureAwait( false ) ];
		}

		TPage[] pages = new TPage[ ( items.Count + chunkSize - 1 ) / chunkSize ];
		await Parallel.ForEachAsync(
			Enumerable.Range( 0, pages.Length ),
			new ParallelOptions { MaxDegreeOfParallelism = parallelism ?? ChunkParallelism, CancellationToken = token },
			async ( chunkIndex, ct ) =>
			{
				await OperationPauseController.WaitIfPausedAsync( pause, ct ).ConfigureAwait( false );
				using OperationPauseController.WorkScope _ = OperationPauseController.EnterScope( pause );
				pages[ chunkIndex ] = await fetch( SliceChunk( items, chunkIndex * chunkSize, chunkSize ), ct ).ConfigureAwait( false );
			} ).ConfigureAwait( false );
		return pages;
	}

	/// <summary>Joins the non-null <paramref name="pages"/> into one array, in order.</summary>
	public static T[] Flatten<T>( T[]?[] pages )
	{
		int total = 0;
		for( int i = 0; i < pages.Length; i++ )
			total += pages[ i ]?.Length ?? 0;
		if( total == 0 )
			return [];

		T[] all = new T[ total ];
		int pos = 0;
		for( int i = 0; i < pages.Length; i++ )
		{
			if( pages[ i ] is { Length: > 0 } page )
			{
				Array.Copy( page, 0, all, pos, page.Length );
				pos += page.Length;
			}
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
			: new ValueTask<Result<IReadOnlyList<OdooRow>>>( ExecuteAsync<IReadOnlyList<OdooRow>>( model, "read", [ ids, fields ?? [] ], timeoutMs, token ) );

	public static Task<Result<IReadOnlyList<OdooRow>>> SearchReadAsync(
		string model,
		OdooDomain? domain = null,
		IReadOnlyList<string>? fields = null,
		int? limit = null,
		int? timeoutMs = null,
		CancellationToken token = default )
		=> ExecuteAsync<IReadOnlyList<OdooRow>>(
			model,
			"search_read",
			limit is null
				? [ domain ?? OdooDomain.All, fields ?? [] ]
				: [ domain ?? OdooDomain.All, fields ?? [], 0, limit ],
			timeoutMs,
			token );

	public static Task<Result<int>> CreateAsync(
		string model,
		IReadOnlyDictionary<string, object?> values,
		int? timeoutMs = null,
		CancellationToken token = default )
		=> ExecuteAsync<int>( model, "create", [ values ], timeoutMs, token );

	public static Task<Result<IReadOnlyList<int>>> CreateManyAsync(
		string model,
		IEnumerable<IReadOnlyDictionary<string, object?>> values,
		int? timeoutMs = null,
		CancellationToken token = default )
		=> ExecuteAsync<IReadOnlyList<int>>( model, "create", [ values.ToList() ], timeoutMs, token );

	public static Task<Result<bool>> WriteAsync(
		string model,
		IReadOnlyList<int> ids,
		IReadOnlyDictionary<string, object?> values,
		int? timeoutMs = null,
		CancellationToken token = default )
		=> ExecuteAsync<bool>( model, "write", [ ids, values ], timeoutMs, token );

	public static ValueTask<Result<bool>> UnlinkAsync(
		string model,
		IReadOnlyList<int> ids,
		int? timeoutMs = null,
		CancellationToken token = default )
		=> ids.Count == 0
			? ValueTask.FromResult( Result<bool>.Success( true ) )
			: new ValueTask<Result<bool>>( ExecuteAsync<bool>( model, "unlink", [ ids ], timeoutMs, token ) );

	public static Task<Result<int>> CreateCommitAsync( int? timeoutMs = null, CancellationToken token = default )
	{
		Dictionary<string, object?> values = Settings.MyNode?.id is int nodeId and > 0
			? new Dictionary<string, object?> { [ nameof( HpPDMCommit.node_by ) ] = nodeId }
			: [];
		return CreateAsync( HpPDMCommit.ModelName, values, timeoutMs, token );
	}

	internal static Result<T> Convert<T>( JsonElement json )
	{
		try
		{
			if( typeof( T ) == typeof( JsonElement ) )
				return Result<T>.Success( Unsafe.As<JsonElement, T>( ref json ) );
			if( typeof( T ) == typeof( bool ) )
			{
				bool b = json.ValueKind == JsonValueKind.True;
				return Result<T>.Success( Unsafe.As<bool, T>( ref b ) );
			}
			if( typeof( T ) == typeof( int ) )
			{
				int n = json.ValueKind == JsonValueKind.Number ? json.GetInt32() : 0;
				return Result<T>.Success( Unsafe.As<int, T>( ref n ) );
			}
			if( typeof( T ) == typeof( string ) )
			{
				string? s = json.ValueKind == JsonValueKind.String ? json.GetString() : null;
				return Result<T>.Success( Unsafe.As<string?, T>( ref s )! );
			}
			if( typeof( T ) == typeof( IReadOnlyList<int> ) )
			{
				IReadOnlyList<int> ids = IntList( json );
				return Result<T>.Success( Unsafe.As<IReadOnlyList<int>, T>( ref ids ) );
			}
			if( typeof( T ) == typeof( IReadOnlyList<OdooRow> ) )
			{
				IReadOnlyList<OdooRow> rows = Rows( json );
				return Result<T>.Success( Unsafe.As<IReadOnlyList<OdooRow>, T>( ref rows ) );
			}
			if( typeof( T ) == typeof( OdooRow ) )
			{
				OdooRow? row = json.ValueKind == JsonValueKind.Object ? Row( json ) : null;
				return Result<T>.Success( Unsafe.As<OdooRow?, T>( ref row )! );
			}
			if( typeof( T ) == typeof( object ) )
			{
				object? obj = OdooValues.FromJson( json );
				return Result<T>.Success( (T)obj! );
			}

			return Result<T>.Fail( $"unsupported RPC result type {typeof( T ).Name}" );
		}
		catch( Exception e ) when( e is JsonException or InvalidOperationException or FormatException or InvalidCastException )
		{
			return Result<T>.Fail( $"unexpected result for {typeof( T ).Name}: {e.Message}" );
		}
	}

	private static IReadOnlyList<int> IntList( JsonElement json )
	{
		if( json.ValueKind != JsonValueKind.Array )
			return [];
		int count = json.GetArrayLength();
		if( count == 0 )
			return [];
		List<int> ids = new( count );
		foreach( JsonElement item in json.EnumerateArray() )
		{
			if( item.ValueKind == JsonValueKind.Number && item.TryGetInt32( out int id ) )
				ids.Add( id );
		}
		return ids;
	}

	private static IReadOnlyList<OdooRow> Rows( JsonElement json )
	{
		if( json.ValueKind != JsonValueKind.Array )
			return [];
		int count = json.GetArrayLength();
		if( count == 0 )
			return [];
		List<OdooRow> rows = new( count );
		foreach( JsonElement item in json.EnumerateArray() )
		{
			if( item.ValueKind == JsonValueKind.Object )
				rows.Add( Row( item ) );
		}
		return rows;
	}

	private static OdooRow Row( JsonElement json )
	{
		OdooRow row = [];
		foreach( JsonProperty property in json.EnumerateObject() )
			row[ property.Name ] = OdooValues.FromJson( property.Value );
		return row;
	}
}
