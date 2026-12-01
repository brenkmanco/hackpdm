using System.Collections;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

using HackPDM.Tests.Integration;

namespace HackPDM.Tests.Operations;

internal sealed record RpcCall( string Service, string Method, string? Model, string? ModelMethod, JsonElement Args );

internal sealed record MockHttpResponse( int StatusCode, string StatusText, string Body, bool CloseConnection = false, bool TruncateBody = false );

/// <summary>A loopback HTTP server that speaks just enough Odoo JSON-RPC for the operation tests.</summary>
internal sealed class MockOdooServer : IAsyncDisposable
{
	private readonly TcpListener _listener = new( IPAddress.Loopback, 0 );
	private readonly CancellationTokenSource _stop = new();
	private readonly Task _acceptLoop;
	private readonly Func<RpcCall, MockHttpResponse> _handler;

	public ConcurrentQueue<RpcCall> Calls { get; } = new();

	public MockOdooServer( Func<RpcCall, object?> jsonResultHandler )
		: this( call =>
		{
			object? payload = jsonResultHandler( call );
			if( payload is MockHttpResponse raw )
				return raw;
			string json = JsonRpc.SerializeJsonRpcResult( payload );
			return new MockHttpResponse( 200, "OK", json );
		} )
	{
	}

	public MockOdooServer( Func<RpcCall, MockHttpResponse> handler )
	{
		_handler = handler;
		_listener.Start();
		_acceptLoop = AcceptLoopAsync();
	}

	public string BaseUrl => $"http://127.0.0.1:{( (IPEndPoint)_listener.LocalEndpoint ).Port}";

	public void ClearCalls() => Calls.Clear();

	private async Task AcceptLoopAsync()
	{
		try
		{
			while( !_stop.IsCancellationRequested )
			{
				TcpClient client = await _listener.AcceptTcpClientAsync( _stop.Token );
				_ = Task.Run( () => ServeClientAsync( client ), _stop.Token );
			}
		}
		catch( OperationCanceledException ) { }
		catch( SocketException ) { }
	}

	private async Task ServeClientAsync( TcpClient client )
	{
		using TcpClient owned = client;
		NetworkStream stream = client.GetStream();
		byte[] buffer = new byte[ 64 * 1024 ];
		List<byte> pending = [];

		while( !_stop.IsCancellationRequested )
		{
			int headerEnd = -1;
			int contentLength = 0;

			while( true )
			{
				headerEnd = FindHeaderEnd( pending );
				if( headerEnd >= 0 )
				{
					string headers = Encoding.ASCII.GetString( [ .. pending.GetRange( 0, headerEnd ) ] );
					contentLength = ParseContentLength( headers );
					int needed = headerEnd + 4 + contentLength;
					if( pending.Count >= needed )
						break;
				}

				int read;
				try { read = await stream.ReadAsync( buffer, _stop.Token ); }
				catch { return; }
				if( read == 0 )
					return;
				for( int i = 0; i < read; i++ )
					pending.Add( buffer[ i ] );
			}

			int bodyStart = headerEnd + 4;
			byte[] bodyBytes = [ .. pending.GetRange( bodyStart, contentLength ) ];
			pending.RemoveRange( 0, bodyStart + contentLength );

			MockHttpResponse response;
			try
			{
				using JsonDocument doc = JsonDocument.Parse( bodyBytes );
				JsonElement p = doc.RootElement.GetProperty( "params" );
				string service = p.GetProperty( "service" ).GetString() ?? "";
				string method = p.GetProperty( "method" ).GetString() ?? "";
				JsonElement args = p.GetProperty( "args" ).Clone();
				string? model = service == "object" && args.GetArrayLength() > 3 ? args[ 3 ].GetString() : null;
				string? modelMethod = service == "object" && args.GetArrayLength() > 4 ? args[ 4 ].GetString() : null;
				RpcCall call = new( service, method, model, modelMethod, args );
				Calls.Enqueue( call );
				response = _handler( call );
			}
			catch( Exception ex )
			{
				response = new MockHttpResponse( 200, "OK", JsonRpc.JsonRpcErrorBody( "ServerError", ex.Message ) );
			}

			byte[] respBody = Encoding.UTF8.GetBytes( response.Body );
			int advertisedLength = response.TruncateBody ? respBody.Length + 50 : respBody.Length;
			string connHeader = response.CloseConnection || response.TruncateBody ? "Connection: close\r\n" : "Connection: keep-alive\r\n";
			byte[] head = Encoding.ASCII.GetBytes(
				$"HTTP/1.1 {response.StatusCode} {response.StatusText}\r\nContent-Type: application/json\r\nContent-Length: {advertisedLength}\r\n{connHeader}\r\n" );
			await stream.WriteAsync( head, _stop.Token );
			await stream.WriteAsync( respBody, _stop.Token );
			await stream.FlushAsync( _stop.Token );

			if( response.CloseConnection || response.TruncateBody )
				return;
		}
	}

	private static int FindHeaderEnd( List<byte> bytes )
	{
		for( int i = 0; i <= bytes.Count - 4; i++ )
		{
			if( bytes[ i ] == '\r' && bytes[ i + 1 ] == '\n' && bytes[ i + 2 ] == '\r' && bytes[ i + 3 ] == '\n' )
				return i;
		}
		return -1;
	}

	private static int ParseContentLength( string headers )
	{
		foreach( string line in headers.Split( "\r\n", StringSplitOptions.RemoveEmptyEntries ) )
		{
			if( line.StartsWith( "Content-Length:", StringComparison.OrdinalIgnoreCase )
				&& int.TryParse( line[ "Content-Length:".Length.. ].Trim(), out int len ) )
				return len;
		}
		return 0;
	}

	public async ValueTask DisposeAsync()
	{
		_stop.Cancel();
		_listener.Stop();
		try { await _acceptLoop; } catch { }
		_stop.Dispose();
	}
}

/// <summary>JSON-RPC envelope helpers shared by the loopback Odoo server and the tests that script raw responses.</summary>
internal static class JsonRpc
{
	public static string SerializeJsonRpcResult( object? result )
	{
		using MemoryStream ms = new();
		using( Utf8JsonWriter writer = new( ms ) )
		{
			writer.WriteStartObject();
			writer.WriteString( "jsonrpc", "2.0" );
			writer.WriteNull( "id" );
			writer.WritePropertyName( "result" );
			WriteValue( writer, result );
			writer.WriteEndObject();
		}
		return Encoding.UTF8.GetString( ms.ToArray() );
	}

	public static string JsonRpcErrorBody( string name, string message )
	{
		using MemoryStream ms = new();
		using( Utf8JsonWriter writer = new( ms ) )
		{
			writer.WriteStartObject();
			writer.WriteString( "jsonrpc", "2.0" );
			writer.WriteNull( "id" );
			writer.WriteStartObject( "error" );
			writer.WriteNumber( "code", 200 );
			writer.WriteString( "message", "Odoo Server Error" );
			writer.WriteStartObject( "data" );
			writer.WriteString( "name", name );
			writer.WriteString( "message", message );
			writer.WriteEndObject();
			writer.WriteEndObject();
			writer.WriteEndObject();
		}
		return Encoding.UTF8.GetString( ms.ToArray() );
	}

	private static void WriteValue( Utf8JsonWriter writer, object? value )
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
			case double d:
				writer.WriteNumberValue( d );
				break;
			case JsonElement je:
				je.WriteTo( writer );
				break;
			case IReadOnlyDictionary<string, object?> roDict:
				writer.WriteStartObject();
				foreach( var (k, v) in roDict )
				{
					writer.WritePropertyName( k );
					WriteValue( writer, v );
				}
				writer.WriteEndObject();
				break;
			case IDictionary dict:
				writer.WriteStartObject();
				foreach( DictionaryEntry entry in dict )
				{
					writer.WritePropertyName( entry.Key?.ToString() ?? "" );
					WriteValue( writer, entry.Value );
				}
				writer.WriteEndObject();
				break;
			case IEnumerable items:
				writer.WriteStartArray();
				foreach( object? item in items )
					WriteValue( writer, item );
				writer.WriteEndArray();
				break;
			default:
				writer.WriteStringValue( value.ToString() );
				break;
		}
	}
}

/// <summary>Points HackDefaults/OdooDefaults at a fresh temp vault and the loopback server, restoring everything on dispose.</summary>
internal sealed class ScopedOdooEnvironment : IDisposable
{
	private readonly string _root;
	private readonly ISettingsProvider? _prevHackSettings;
	private readonly string _prevPwaAbs;
	private readonly string _prevPwaRel;
	private readonly ISettingsProvider? _prevOdooSettings;
	private readonly string? _prevAddress;
	private readonly string? _prevPort;
	private readonly string? _prevDb;
	private readonly bool _prevHttps;
	private readonly string? _prevUrl;
	private readonly string? _prevUser;
	private readonly string? _prevPass;
	private readonly int _prevId;
	private readonly OdooLookupCache _prevLookups;
	private readonly string _prevTempPath;
	private DownloadResumeStore? _resumeStore;

	public string Vault { get; }
	public string TempDir { get; }
	public DownloadResumeStore ResumeStore => _resumeStore ??= new DownloadResumeStore( Path.Combine( _root, "download-resume.json" ) );

	public ScopedOdooEnvironment( string? baseUrl = null )
	{
		_root = Path.Combine( Path.GetTempPath(), $"hackpdm-optest-{Guid.NewGuid():N}" );
		Vault = Directory.CreateDirectory( Path.Combine( _root, "PWA" ) ).FullName;
		TempDir = Directory.CreateDirectory( Path.Combine( _root, "Temp" ) ).FullName;

		_prevHackSettings = HackDefaults.Instance.SettingsProvider;
		_prevPwaAbs = HackDefaults.Instance.PwaPathAbsolute;
		_prevPwaRel = HackDefaults.Instance.PwaPathRelative;

		OdooDefaults odoo = OdooDefaults.Instance;
		_prevOdooSettings = odoo.Settings;
		_prevAddress = odoo.OdooAddress;
		_prevPort = odoo.OdooPort;
		_prevDb = odoo.OdooDb;
		_prevHttps = odoo.OdooUseHttps;
		_prevUrl = odoo.OdooUrl;
		_prevUser = odoo.OdooUser;
		_prevPass = odoo.OdooPass;
		_prevId = odoo.OdooId;
		_prevLookups = odoo.Lookups;
		_prevTempPath = PdmConstants.TemporaryPath;

		HackDefaults.Instance.SettingsProvider = new InMemorySettingsProvider();
		HackDefaults.Instance.PwaPathAbsolute = Vault;
		HackDefaults.Instance.PwaPathRelative = "PWA";
		PdmConstants.TemporaryPath = TempDir;

		odoo.Settings = new InMemorySettingsProvider();
		odoo.OdooUseHttps = false;
		odoo.OdooAddress = "127.0.0.1";
		odoo.OdooPort = "";
		odoo.OdooUrl = baseUrl;
		odoo.OdooDb = "testdb";
		odoo.OdooUser = "alice";
		odoo.OdooPass = "secret";
		odoo.OdooId = 10;
		odoo.Lookups = OdooLookupCache.Empty;
	}

	public void Dispose()
	{
		OdooDefaults odoo = OdooDefaults.Instance;
		odoo.Settings = _prevOdooSettings;
		odoo.OdooAddress = _prevAddress;
		odoo.OdooPort = _prevPort;
		odoo.OdooDb = _prevDb;
		odoo.OdooUseHttps = _prevHttps;
		odoo.OdooUrl = _prevUrl;
		odoo.OdooUser = _prevUser;
		odoo.OdooPass = _prevPass;
		odoo.OdooId = _prevId;
		odoo.Lookups = _prevLookups;

		HackDefaults.Instance.SettingsProvider = _prevHackSettings;
		HackDefaults.Instance.PwaPathAbsolute = _prevPwaAbs;
		HackDefaults.Instance.PwaPathRelative = _prevPwaRel;
		PdmConstants.TemporaryPath = _prevTempPath;

		try { Directory.Delete( _root, recursive: true ); } catch { }
	}
}
