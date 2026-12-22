using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace HackPDM.Core.Odoo;

public sealed class JsonRpcRequest
{
	public string Version { get; set; } = "2.0";
	public string Method { get; set; } = "call";
	public JsonRpcParams Params { get; set; } = new();
}

public sealed class JsonRpcParams
{
	public string? Service { get; set; }
	public string? Method { get; set; }
	public List<object?>? Args { get; set; }
}

public sealed class JsonRpcResponse
{
	public string? Version { get; set; }
	public string? ID { get; set; }
	public JsonElement? Result { get; set; }
	public JsonRpcError? Error { get; set; }
}

public sealed class JsonRpcError
{
	public JsonElement? Code { get; set; }
	public string? Message { get; set; }
	public JsonRpcData? Data { get; set; }

	public string Describe()
		=> !string.IsNullOrEmpty( Data?.Message )
			? ( string.IsNullOrEmpty( Data?.Name ) ? Data!.Message! : $"{Data!.Name}: {Data.Message}" )
			: Message ?? "unknown error";
}

public sealed class JsonRpcData
{
	public string? Name { get; set; }
	public string? Debug { get; set; }
	public string? Message { get; set; }
	public List<object?>? Args { get; set; }
	public Dictionary<string, JsonElement>? Context { get; set; }
}

/// <summary>HTTP transport for Odoo JSON-RPC with connection pooling and HTTP/1.0 Werkzeug fallback.</summary>
public static class OdooTransport
{
	private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds( 100 );
	private static readonly ConcurrentDictionary<(IWebProxy? Proxy, bool Pooled), Lazy<HttpClient>> HttpClients = new();
	private static readonly ConcurrentDictionary<string, bool> ClosesConnections = new( StringComparer.OrdinalIgnoreCase );

	private static HttpClient CreateHttpClient( IWebProxy? proxy, bool pooled )
	{
		SocketsHttpHandler handler = new()
		{
			AllowAutoRedirect = false,
			AutomaticDecompression = DecompressionMethods.All,
			PooledConnectionLifetime = pooled ? TimeSpan.FromMinutes( 5 ) : TimeSpan.Zero,
			ConnectTimeout = TimeSpan.FromSeconds( 15 ),
		};
		if( proxy is not null )
		{
			handler.Proxy = proxy;
			handler.UseProxy = true;
		}
		return new HttpClient( handler ) { Timeout = Timeout.InfiniteTimeSpan };
	}

	private static HttpClient HttpClientFor( IWebProxy? proxy, bool pooled )
		=> HttpClients.GetOrAdd(
			( proxy, pooled ),
			static key => new Lazy<HttpClient>( () => CreateHttpClient( key.Proxy, key.Pooled ), LazyThreadSafetyMode.ExecutionAndPublication ) ).Value;

	private static string AuthorityOf( string url ) => new Uri( url ).GetLeftPart( UriPartial.Authority );

	internal static bool ServerClosesConnections( string url )
		=> !ClosesConnections.IsEmpty && ClosesConnections.ContainsKey( AuthorityOf( url ) );

	private static void NoteConnectionReuse( string url, HttpResponseMessage response )
	{
		string authority = AuthorityOf( url );
		if( response.Version < HttpVersion.Version11 ) {
			if( response.Headers.Connection.Contains( "keep-alive", StringComparer.OrdinalIgnoreCase ) ) {
				ClosesConnections.TryRemove( authority, out _ );
			} else {
				ClosesConnections.TryAdd( authority, true );
			}
			return;
		}
		if( response.Headers.ConnectionClose != true ) {
			ClosesConnections.TryRemove( authority, out _ );
		}
	}

	private static CancellationTokenSource RequestTimeout( int timeoutMs )
		=> new( timeoutMs > 0 ? TimeSpan.FromMilliseconds( timeoutMs ) : DefaultRequestTimeout );

	public static Task<JsonRpcResponse?> SendJsonAsync(
		this JsonRpcRequest request,
		string url,
		int timeout = 0,
		IWebProxy? proxy = null,
		CancellationToken token = default )
		=> request.SendJsonAsync( url, ParseResponse, timeout, proxy, token );

	internal static async Task<TResult> SendJsonAsync<TResult>(
		this JsonRpcRequest request,
		string url,
		Func<JsonElement, TResult> parseRoot,
		int timeout = 0,
		IWebProxy? proxy = null,
		CancellationToken token = default )
	{
		using CancellationTokenSource cts = RequestTimeout( timeout );
		using CancellationTokenRegistration link = token.CanBeCanceled
			? token.UnsafeRegister( static state => ( (CancellationTokenSource)state! ).Cancel(), cts )
			: default;
		HttpClient httpClient = HttpClientFor( proxy, pooled: !ServerClosesConnections( url ) );

		using HttpContent body = SerializeRequest( request );
		using HttpRequestMessage message = new( HttpMethod.Post, url )
		{
			Content = body,
		};
		using HttpResponseMessage response = await httpClient.SendAsync(
			message,
			HttpCompletionOption.ResponseHeadersRead,
			cts.Token ).ConfigureAwait( false );
		if( (int)response.StatusCode is >= 300 and < 400 )
		{
			string dest = response.Headers.Location is { } loc
				? ( loc.IsAbsoluteUri ? $"{loc.Scheme}://{loc.Authority}" : "a relative location" )
				: "an unknown location";
			throw new HttpRequestException(
				$"Server responded with redirect HTTP {(int)response.StatusCode} to {dest}; redirects are disabled to protect credentials. Update the server URL and HTTPS setting.",
				inner: null,
				response.StatusCode );
		}
		response.EnsureSuccessStatusCode();
		NoteConnectionReuse( url, response );
		Stream stream = await response.Content.ReadAsStreamAsync( cts.Token ).ConfigureAwait( false );
		await using( stream.ConfigureAwait( false ) )
		{
			using JsonDocument doc = await JsonDocument.ParseAsync( stream, cancellationToken: cts.Token ).ConfigureAwait( false );
			return parseRoot( doc.RootElement );
		}
	}

	internal static HttpContent SerializeRequest( JsonRpcRequest request )
	{
		using PooledBufferWriter buffer = new( 1024 );
		using( Utf8JsonWriter writer = new( buffer ) )
		{
			writer.WriteStartObject();
			writer.WriteString( "jsonrpc", request.Version );
			writer.WriteString( "method", request.Method );
			writer.WriteStartObject( "params" );
			writer.WriteString( "service", request.Params.Service );
			writer.WriteString( "method", request.Params.Method );
			writer.WritePropertyName( "args" );
			WriteRpcValue( writer, request.Params.Args );
			writer.WriteEndObject();
			writer.WriteEndObject();
		}

		(byte[] rented, int length) = buffer.DetachBuffer();
		PooledJsonContent content = new( rented, length );
		try
		{
			content.Headers.ContentType = new MediaTypeHeaderValue( "application/json" ) { CharSet = "utf-8" };
			return content;
		}
		catch
		{
			content.Dispose();
			throw;
		}
	}

	private sealed class PooledBufferWriter( int initialCapacity ) : IBufferWriter<byte>, IDisposable
	{
		private byte[]? _buffer = ArrayPool<byte>.Shared.Rent( Math.Max( 256, initialCapacity ) );
		private int _written;

		public void Advance( int count )
		{
			ArgumentOutOfRangeException.ThrowIfNegative( count );
			byte[] current = this._buffer ?? throw new ObjectDisposedException( nameof( PooledBufferWriter ) );
			if( count > current.Length - this._written )
				throw new ArgumentOutOfRangeException( nameof( count ) );
			this._written += count;
		}

		public Memory<byte> GetMemory( int sizeHint = 0 )
		{
			this.EnsureCapacity( sizeHint );
			return this._buffer!.AsMemory( this._written );
		}

		public Span<byte> GetSpan( int sizeHint = 0 )
		{
			this.EnsureCapacity( sizeHint );
			return this._buffer!.AsSpan( this._written );
		}

		public (byte[] Buffer, int Length) DetachBuffer()
		{
			byte[]? buf = Interlocked.Exchange( ref this._buffer, null )
				?? throw new ObjectDisposedException( nameof( PooledBufferWriter ) );
			return ( buf, this._written );
		}

		public void Dispose()
		{
			if( Interlocked.Exchange( ref this._buffer, null ) is { } buf )
				ArrayPool<byte>.Shared.Return( buf, clearArray: true );
		}

		private void EnsureCapacity( int sizeHint )
		{
			byte[] current = this._buffer ?? throw new ObjectDisposedException( nameof( PooledBufferWriter ) );
			int needed = Math.Max( sizeHint, 1 );
			if( current.Length - this._written >= needed )
				return;

			int nextSize = Math.Max( current.Length * 2, this._written + needed );
			byte[] next = ArrayPool<byte>.Shared.Rent( nextSize );
			try
			{
				current.AsSpan( 0, this._written ).CopyTo( next );
			}
			catch
			{
				ArrayPool<byte>.Shared.Return( next, clearArray: true );
				throw;
			}
			this._buffer = next;
			ArrayPool<byte>.Shared.Return( current, clearArray: true );
		}
	}

	private sealed class PooledJsonContent( byte[] buffer, int length ) : HttpContent
	{
		private byte[]? _buffer = buffer;
		private readonly int _length = length;

		protected override Task SerializeToStreamAsync( Stream stream, TransportContext? context )
			=> this.SerializeToStreamAsync( stream, context, CancellationToken.None );

		private byte[] BufferOrThrow()
			=> Volatile.Read( ref this._buffer ) ?? throw new ObjectDisposedException( nameof( PooledJsonContent ) );

		protected override Task SerializeToStreamAsync( Stream stream, TransportContext? context, CancellationToken cancellationToken )
			=> stream.WriteAsync( this.BufferOrThrow().AsMemory( 0, this._length ), cancellationToken ).AsTask();

		protected override Task<Stream> CreateContentReadStreamAsync( CancellationToken cancellationToken )
			=> Task.FromResult<Stream>( new MemoryStream( this.BufferOrThrow(), 0, this._length, writable: false ) );

		protected override bool TryComputeLength( out long length )
		{
			length = this._length;
			return true;
		}

		protected override void Dispose( bool disposing )
		{
			if( Interlocked.Exchange( ref this._buffer, null ) is { } buf )
				ArrayPool<byte>.Shared.Return( buf, clearArray: true );
			base.Dispose( disposing );
		}
	}

	private static void WriteRpcValue( Utf8JsonWriter writer, object? value )
	{
		if( value is null )
			writer.WriteNullValue();
		else if( value is bool b )
			writer.WriteBooleanValue( b );
		else if( value is string s )
			writer.WriteStringValue( s );
		else if( value is int or long or short or byte )
			writer.WriteNumberValue( Convert.ToInt64( value ) );
		else if( value is uint or ulong )
			writer.WriteNumberValue( Convert.ToUInt64( value ) );
		else if( value is float f )
			writer.WriteNumberValue( f );
		else if( value is double d )
			writer.WriteNumberValue( d );
		else if( value is decimal m )
			writer.WriteNumberValue( m );
		else if( value is byte[] bytes )
			writer.WriteBase64StringValue( bytes );
		else if( value is ReadOnlyMemory<byte> mem )
			writer.WriteBase64StringValue( mem.Span );
		else if( value is DateTime dt )
			writer.WriteStringValue( OdooValues.OutDateTime( dt ) );
		else if( value is DateTimeOffset dto )
			writer.WriteStringValue( dto );
		else if( value is Guid g )
			writer.WriteStringValue( g );
		else if( value is JsonElement je )
			je.WriteTo( writer );
		else if( value is JsonDocument jd )
			jd.RootElement.WriteTo( writer );
		else if( value is OdooDomain domain )
			WriteRpcValue( writer, domain.ToRpc() );
		else if( value is DomainTerm term )
			WriteRpcValue( writer, term.ToRpc() );
		else if( value is IReadOnlyDictionary<string, object?> roDict )
		{
			writer.WriteStartObject();
			foreach( var (k, v) in roDict )
			{
				writer.WritePropertyName( k );
				WriteRpcValue( writer, v );
			}
			writer.WriteEndObject();
		}
		else if( value is IDictionary dict )
		{
			writer.WriteStartObject();
			foreach( DictionaryEntry entry in dict )
			{
				writer.WritePropertyName( entry.Key?.ToString() ?? "" );
				WriteRpcValue( writer, entry.Value );
			}
			writer.WriteEndObject();
		}
		else if( value is IEnumerable items )
		{
			writer.WriteStartArray();
			foreach( object? item in items )
				WriteRpcValue( writer, item );
			writer.WriteEndArray();
		}
		else
			writer.WriteStringValue( value.ToString() );
	}

	internal static Result<T> ParseRpcResult<T>( JsonElement root, Func<JsonElement, Result<T>> mapResult )
	{
		if( root.ValueKind == JsonValueKind.Null )
			return Result<T>.FailTransport( "no response from the server" );
		if( root.ValueKind != JsonValueKind.Object )
			throw new JsonException( $"Expected JSON-RPC response object, got {root.ValueKind}." );
		if( TryKind( root, "error", JsonValueKind.Object, out JsonElement err ) )
			return Result<T>.Fail( ParseError( err ).Describe(), RpcFailureKind.ServerError );
		return mapResult( root.TryGetProperty( "result", out JsonElement res ) ? res : default );
	}

	internal static JsonRpcResponse? ParseResponse( JsonElement root )
	{
		if( root.ValueKind == JsonValueKind.Null )
			return null;
		if( root.ValueKind != JsonValueKind.Object )
			throw new JsonException( $"Expected JSON-RPC response object, got {root.ValueKind}." );

		return new()
		{
			Version = OptionalString( root, "jsonrpc" ),
			ID = root.TryGetProperty( "id", out JsonElement id ) ? id.ValueKind switch
			{
				JsonValueKind.String => id.GetString(),
				JsonValueKind.Null or JsonValueKind.Undefined => null,
				_ => id.GetRawText(),
			} : null,
			Result = root.TryGetProperty( "result", out JsonElement res ) ? res.Clone() : null,
			Error = TryKind( root, "error", JsonValueKind.Object, out JsonElement err ) ? ParseError( err ) : null,
		};
	}

	private static JsonRpcError ParseError( JsonElement err )
		=> new()
		{
			Message = OptionalString( err, "message" ),
			Code = err.TryGetProperty( "code", out JsonElement code ) ? code.Clone() : null,
			Data = TryKind( err, "data", JsonValueKind.Object, out JsonElement data ) ? ParseErrorData( data ) : null,
		};

	private static JsonRpcData ParseErrorData( JsonElement data )
		=> new()
		{
			Name = OptionalString( data, "name" ),
			Debug = OptionalString( data, "debug" ),
			Message = OptionalString( data, "message" ),
			Args = TryKind( data, "arguments", JsonValueKind.Array, out JsonElement args )
				? [ .. args.EnumerateArray().Select( OdooValues.FromJson ) ]
				: null,
			Context = TryKind( data, "context", JsonValueKind.Object, out JsonElement ctx )
				? CloneObjectProperties( ctx )
				: null,
		};

	internal static Dictionary<string, JsonElement> CloneObjectProperties( JsonElement obj )
	{
		Dictionary<string, JsonElement> dict = new( StringComparer.Ordinal );
		foreach( JsonProperty prop in obj.EnumerateObject() )
			dict[ prop.Name ] = prop.Value.Clone();
		return dict;
	}

	internal static bool TryKind( JsonElement obj, string property, JsonValueKind kind, out JsonElement value )
		=> obj.TryGetProperty( property, out value ) && value.ValueKind == kind;

	internal static string? OptionalString( JsonElement obj, string property )
		=> TryKind( obj, property, JsonValueKind.String, out JsonElement el ) ? el.GetString() : null;
}