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

	internal static bool ServerClosesConnections( string url )
		=> !ClosesConnections.IsEmpty && ClosesConnections.ContainsKey( new Uri( url ).GetLeftPart( UriPartial.Authority ) );

	private static void NoteConnectionReuse( string url, HttpResponseMessage response )
	{
		bool keepAlive = response.Version >= HttpVersion.Version11
			? response.Headers.ConnectionClose != true
			: response.Headers.Connection.Contains( "keep-alive", StringComparer.OrdinalIgnoreCase );
		if( !keepAlive )
			ClosesConnections.TryAdd( new Uri( url ).GetLeftPart( UriPartial.Authority ), true );
	}

	private static CancellationTokenSource RequestTimeout( int timeoutMs )
		=> new( timeoutMs > 0 ? TimeSpan.FromMilliseconds( timeoutMs ) : DefaultRequestTimeout );

	public static async Task<JsonRpcResponse?> SendJsonAsync(
		this JsonRpcRequest request,
		string url,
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
		NoteConnectionReuse( url, response );
		response.EnsureSuccessStatusCode();
		Stream stream = await response.Content.ReadAsStreamAsync( cts.Token ).ConfigureAwait( false );
		await using( stream.ConfigureAwait( false ) )
		{
			using JsonDocument doc = await JsonDocument.ParseAsync( stream, cancellationToken: cts.Token ).ConfigureAwait( false );
			return ParseResponse( doc.RootElement );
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
			writer.WritePropertyName( "params" );
			writer.WriteStartObject();
			if( request.Params.Service is null )
				writer.WriteNull( "service" );
			else
				writer.WriteString( "service", request.Params.Service );
			if( request.Params.Method is null )
				writer.WriteNull( "method" );
			else
				writer.WriteString( "method", request.Params.Method );
			writer.WritePropertyName( "args" );
			if( request.Params.Args is null )
			{
				writer.WriteNullValue();
			}
			else
			{
				writer.WriteStartArray();
				for( int i = 0; i < request.Params.Args.Count; i++ )
					WriteRpcValue( writer, request.Params.Args[ i ] );
				writer.WriteEndArray();
			}
			writer.WriteEndObject();
			writer.WriteEndObject();
		}

		var (rented, length) = buffer.DetachBuffer();
		PooledJsonContent content = new( rented, length );
		content.Headers.ContentType = new MediaTypeHeaderValue( "application/json" ) { CharSet = "utf-8" };
		return content;
	}

	private sealed class PooledBufferWriter( int initialCapacity ) : IBufferWriter<byte>, IDisposable
	{
		private byte[]? _buffer = ArrayPool<byte>.Shared.Rent( Math.Max( 256, initialCapacity ) );
		private int _written;

		public void Advance( int count )
		{
			ArgumentOutOfRangeException.ThrowIfNegative( count );
			_written += count;
		}

		public Memory<byte> GetMemory( int sizeHint = 0 )
		{
			EnsureCapacity( sizeHint );
			return _buffer!.AsMemory( _written );
		}

		public Span<byte> GetSpan( int sizeHint = 0 )
		{
			EnsureCapacity( sizeHint );
			return _buffer!.AsSpan( _written );
		}

		public (byte[] Buffer, int Length) DetachBuffer()
		{
			byte[]? buf = Interlocked.Exchange( ref _buffer, null )
				?? throw new ObjectDisposedException( nameof( PooledBufferWriter ) );
			return ( buf, _written );
		}

		public void Dispose()
		{
			if( Interlocked.Exchange( ref _buffer, null ) is { } buf )
				ArrayPool<byte>.Shared.Return( buf );
		}

		private void EnsureCapacity( int sizeHint )
		{
			byte[] current = _buffer ?? throw new ObjectDisposedException( nameof( PooledBufferWriter ) );
			int needed = Math.Max( sizeHint, 1 );
			if( current.Length - _written >= needed )
				return;

			int nextSize = Math.Max( current.Length * 2, _written + needed );
			byte[] next = ArrayPool<byte>.Shared.Rent( nextSize );
			current.AsSpan( 0, _written ).CopyTo( next );
			_buffer = next;
			ArrayPool<byte>.Shared.Return( current );
		}
	}

	private sealed class PooledJsonContent( byte[] buffer, int length ) : HttpContent
	{
		private byte[]? _buffer = buffer;
		private readonly int _length = length;

		protected override Task SerializeToStreamAsync( Stream stream, TransportContext? context )
			=> SerializeToStreamAsync( stream, context, CancellationToken.None );

		protected override Task SerializeToStreamAsync( Stream stream, TransportContext? context, CancellationToken cancellationToken )
		{
			byte[] buf = Volatile.Read( ref _buffer ) ?? throw new ObjectDisposedException( nameof( PooledJsonContent ) );
			return stream.WriteAsync( buf.AsMemory( 0, _length ), cancellationToken ).AsTask();
		}

		protected override Task<Stream> CreateContentReadStreamAsync( CancellationToken cancellationToken )
		{
			byte[] buf = Volatile.Read( ref _buffer ) ?? throw new ObjectDisposedException( nameof( PooledJsonContent ) );
			return Task.FromResult<Stream>( new MemoryStream( buf, 0, _length, writable: false ) );
		}

		protected override bool TryComputeLength( out long length )
		{
			length = _length;
			return true;
		}

		protected override void Dispose( bool disposing )
		{
			if( disposing && Interlocked.Exchange( ref _buffer, null ) is { } buf )
				ArrayPool<byte>.Shared.Return( buf );
			base.Dispose( disposing );
		}
	}

	private static void WriteRpcValue( Utf8JsonWriter writer, object? value )
	{
		switch( value )
		{
			case null:
				writer.WriteNullValue();
				break;
			case bool b:
				writer.WriteBooleanValue( b );
				break;
			case string s:
				writer.WriteStringValue( s );
				break;
			case int i:
				writer.WriteNumberValue( i );
				break;
			case long l:
				writer.WriteNumberValue( l );
				break;
			case float f:
				writer.WriteNumberValue( f );
				break;
			case double d:
				writer.WriteNumberValue( d );
				break;
			case decimal m:
				writer.WriteNumberValue( m );
				break;
			case uint u:
				writer.WriteNumberValue( u );
				break;
			case ulong ul:
				writer.WriteNumberValue( ul );
				break;
			case short sh:
				writer.WriteNumberValue( sh );
				break;
			case byte by:
				writer.WriteNumberValue( by );
				break;
			case byte[] bytes:
				writer.WriteBase64StringValue( bytes );
				break;
			case DateTime dt:
				writer.WriteStringValue( OdooValues.OutDateTime( dt ) );
				break;
			case DateTimeOffset dto:
				writer.WriteStringValue( dto );
				break;
			case Guid g:
				writer.WriteStringValue( g );
				break;
			case JsonElement je:
				je.WriteTo( writer );
				break;
			case JsonDocument jd:
				jd.RootElement.WriteTo( writer );
				break;
			case OdooDomain domain:
				WriteRpcValue( writer, domain.ToRpc() );
				break;
			case DomainTerm term:
				WriteRpcValue( writer, term.ToRpc() );
				break;
			case IReadOnlyDictionary<string, object?> roDict:
				writer.WriteStartObject();
				foreach( var (k, v) in roDict )
				{
					writer.WritePropertyName( k );
					WriteRpcValue( writer, v );
				}
				writer.WriteEndObject();
				break;
			case IDictionary dict:
				writer.WriteStartObject();
				foreach( DictionaryEntry entry in dict )
				{
					writer.WritePropertyName( entry.Key?.ToString() ?? "" );
					WriteRpcValue( writer, entry.Value );
				}
				writer.WriteEndObject();
				break;
			case IEnumerable items:
				writer.WriteStartArray();
				foreach( object? item in items )
					WriteRpcValue( writer, item );
				writer.WriteEndArray();
				break;
			default:
				writer.WriteStringValue( value.ToString() );
				break;
		}
	}

	internal static JsonRpcResponse? ParseResponse( JsonElement root )
	{
		if( root.ValueKind == JsonValueKind.Null )
			return null;
		if( root.ValueKind != JsonValueKind.Object )
			throw new JsonException( $"Expected JSON-RPC response object, got {root.ValueKind}." );

		JsonRpcResponse response = new() { Version = OptionalString( root, "jsonrpc" ) };
		if( root.TryGetProperty( "id", out JsonElement id ) )
		{
			response.ID = id.ValueKind switch
			{
				JsonValueKind.String => id.GetString(),
				JsonValueKind.Null or JsonValueKind.Undefined => null,
				_ => id.GetRawText(),
			};
		}
		if( root.TryGetProperty( "result", out JsonElement res ) )
			response.Result = res.Clone();
		if( root.TryGetProperty( "error", out JsonElement err ) && err.ValueKind == JsonValueKind.Object )
			response.Error = ParseError( err );
		return response;
	}

	private static JsonRpcError ParseError( JsonElement err )
	{
		JsonRpcError error = new() { Message = OptionalString( err, "message" ) };
		if( err.TryGetProperty( "code", out JsonElement code ) )
			error.Code = code.Clone();
		if( err.TryGetProperty( "data", out JsonElement data ) && data.ValueKind == JsonValueKind.Object )
			error.Data = ParseErrorData( data );
		return error;
	}

	private static JsonRpcData ParseErrorData( JsonElement data )
	{
		JsonRpcData parsed = new()
		{
			Name = OptionalString( data, "name" ),
			Debug = OptionalString( data, "debug" ),
			Message = OptionalString( data, "message" ),
		};
		if( data.TryGetProperty( "arguments", out JsonElement args ) && args.ValueKind == JsonValueKind.Array )
		{
			List<object?> list = new( args.GetArrayLength() );
			foreach( JsonElement item in args.EnumerateArray() )
				list.Add( OdooValues.FromJson( item ) );
			parsed.Args = list;
		}
		if( data.TryGetProperty( "context", out JsonElement ctx ) && ctx.ValueKind == JsonValueKind.Object )
		{
			Dictionary<string, JsonElement> map = [];
			foreach( JsonProperty prop in ctx.EnumerateObject() )
				map[ prop.Name ] = prop.Value.Clone();
			parsed.Context = map;
		}
		return parsed;
	}

	private static string? OptionalString( JsonElement obj, string property )
		=> obj.TryGetProperty( property, out JsonElement el ) && el.ValueKind == JsonValueKind.String
			? el.GetString()
			: null;
}
