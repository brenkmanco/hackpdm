using System.Collections;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace HackPDM.Tests.Operations;

internal sealed record RpcCall( string Service, string Method, string? Model, string? ModelMethod, JsonElement Args )
{
	public bool Is( string model, string method ) => Model == model && ModelMethod == method;

	public int[] IntArrayArg( int index )
	{
		JsonElement el = Args[ index ];
		return el.ValueKind == JsonValueKind.Array
			? [ .. el.EnumerateArray().Select( static e => e.GetInt32() ) ]
			: [];
	}
}

internal sealed record MockHttpResponse(
	int StatusCode, string StatusText, string Body, bool CloseConnection = false, bool TruncateBody = false );

/// <summary>A loopback HTTP server that speaks just enough Odoo JSON-RPC for the operation tests.</summary>
internal sealed class MockOdooServer : IAsyncDisposable
{
	private readonly TcpListener _listener = new( IPAddress.Loopback, 0 );
	private readonly CancellationTokenSource _stop = new();
	private readonly Task _acceptLoop;
	private readonly Func<RpcCall, MockHttpResponse> _handler;

	public ConcurrentQueue<RpcCall> Calls { get; } = new();
	public string BaseUrl => $"http://127.0.0.1:{( (IPEndPoint)_listener.LocalEndpoint ).Port}";

	public MockOdooServer( Func<RpcCall, object?> jsonResultHandler )
		: this( call =>
		{
			object? payload = jsonResultHandler( call );
			return payload is MockHttpResponse raw
				? raw
				: new MockHttpResponse( 200, "OK", JsonRpc.SerializeJsonRpcResult( payload ) );
		} )
	{
	}

	public MockOdooServer( Func<RpcCall, MockHttpResponse> handler )
	{
		_handler = handler;
		_listener.Start();
		_acceptLoop = AcceptLoopAsync();
	}

	public void ClearCalls() => Calls.Clear();

	public static MockOdooServer CreateCommitServer( int commitId = 900, Action<RpcCall>? onStagedCreate = null )
	{
		int nextStagedId = 1000;
		return new MockOdooServer( call =>
		{
			if( call.Is( HpPDMCommit.ModelName, "create" ) )
				return commitId;
			if( call.Is( HpDirectory.ModelName, "last_available_directory" ) )
				return new Dictionary<string, object?> { [ "index" ] = 0, [ "dir_id" ] = 1 };
			if( call.Is( HpDirectory.ModelName, "read" ) )
				return new object[] { new Dictionary<string, object?> { [ "id" ] = 1, [ "name" ] = "root" } };
			if( call.Is( HpRecordStaged.ModelName, "create" ) )
			{
				onStagedCreate?.Invoke( call );
				return Interlocked.Increment( ref nextStagedId );
			}
			if( call.Is( HpPDMCommit.ModelName, "start_commit" ) )
				return OdooRows.CommitOutcome( commitId, committed: true, errored: false );
			if( call.Is( HpPDMCommit.ModelName, "clear_commit" ) )
				return true;
			return Array.Empty<object>();
		} );
	}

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
					if( pending.Count >= headerEnd + 4 + contentLength )
						break;
				}

				int read;
				try
				{
					read = await stream.ReadAsync( buffer, _stop.Token );
				}
				catch
				{
					return;
				}
				if( read == 0 )
					return;
				for( int i = 0; i < read; i++ )
					pending.Add( buffer[ i ] );
			}

			int bodyStart = headerEnd + 4;
			byte[] bodyBytes = [ .. pending.GetRange( bodyStart, contentLength ) ];
			pending.RemoveRange( 0, bodyStart + contentLength );

			MockHttpResponse response = Dispatch( bodyBytes );
			byte[] respBody = Encoding.UTF8.GetBytes( response.Body );
			int advertisedLength = response.TruncateBody ? respBody.Length + 50 : respBody.Length;
			string conn = response.CloseConnection || response.TruncateBody ? "close" : "keep-alive";
			byte[] head = Encoding.ASCII.GetBytes(
				$"HTTP/1.1 {response.StatusCode} {response.StatusText}\r\n" +
				$"Content-Type: application/json\r\nContent-Length: {advertisedLength}\r\nConnection: {conn}\r\n\r\n" );
			await stream.WriteAsync( head, _stop.Token );
			await stream.WriteAsync( respBody, _stop.Token );
			await stream.FlushAsync( _stop.Token );

			if( response.CloseConnection || response.TruncateBody )
				return;
		}
	}

	private MockHttpResponse Dispatch( byte[] bodyBytes )
	{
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
			return _handler( call );
		}
		catch( Exception ex )
		{
			return JsonRpc.Error( "ServerError", ex.Message );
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
		try
		{
			await _acceptLoop;
		}
		catch { }
		_stop.Dispose();
	}
}

/// <summary>JSON-RPC envelope and stub-row builders shared across operation tests.</summary>
internal static class JsonRpc
{
	public static MockHttpResponse Error( string name, string message )
		=> new( 200, "OK", JsonRpcErrorBody( name, message ) );

	public static string SerializeJsonRpcResult( object? result )
		=> WriteEnvelope( writer =>
		{
			writer.WritePropertyName( "result" );
			WriteValue( writer, result );
		} );

	public static string JsonRpcErrorBody( string name, string message )
		=> WriteEnvelope( writer =>
		{
			writer.WriteStartObject( "error" );
			writer.WriteNumber( "code", 200 );
			writer.WriteString( "message", "Odoo Server Error" );
			writer.WriteStartObject( "data" );
			writer.WriteString( "name", name );
			writer.WriteString( "message", message );
			writer.WriteEndObject();
			writer.WriteEndObject();
		} );

	private static string WriteEnvelope( Action<Utf8JsonWriter> writePayload )
	{
		using MemoryStream ms = new();
		using( Utf8JsonWriter writer = new( ms ) )
		{
			writer.WriteStartObject();
			writer.WriteString( "jsonrpc", "2.0" );
			writer.WriteNull( "id" );
			writePayload( writer );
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

/// <summary>Concise builders for mock Odoo RPC row payloads.</summary>
internal static class OdooRows
{
	public static object[] M2O( int id, string name ) => [ id, name ];

	public static Dictionary<string, object?> Version(
		int id, string name, byte[]? bytes = null, string? checksum = null, int? size = null,
		string? wcn = null, bool includeContents = false, int? entryId = null,
		object? checkoutUser = null, object? createUid = null, object? dirId = null )
	{
		Dictionary<string, object?> row = new()
		{
			[ "id" ] = id,
			[ "name" ] = name,
			[ "checksum" ] = checksum ?? ( bytes is not null ? TestKit.Sha1Hex( bytes ) : null ),
			[ "file_size" ] = size ?? bytes?.Length ?? 0,
			[ "windows_complete_name" ] = wcn ?? $@"root\{name}",
		};
		SetIf( row, "file_contents", includeContents && bytes is not null ? Convert.ToBase64String( bytes ) : null );
		SetIf( row, "entry_id", entryId is int eid ? M2O( eid, name ) : null );
		SetIf( row, "checkout_user", checkoutUser );
		SetIf( row, "create_uid", createUid );
		SetIf( row, "dir_id", dirId );
		return row;
	}

	public static Dictionary<string, object?> Entry(
		int id, string name, int? latestVersionId = null, string? wcn = null,
		object? checkoutUser = null, bool deleted = false, object? dirId = null, string? dirCompleteName = null )
	{
		Dictionary<string, object?> row = new() { [ "id" ] = id, [ "name" ] = name, [ "deleted" ] = deleted };
		SetIf( row, "latest_version_id", latestVersionId is int vid ? M2O( vid, "v1" ) : null );
		SetIf( row, "windows_complete_name", wcn );
		SetIf( row, "checkout_user", checkoutUser );
		SetIf( row, "dir_id", dirId );
		SetIf( row, "directory_complete_name", dirCompleteName );
		return row;
	}

	public static Dictionary<string, object?> DirNode( int id, string name, Dictionary<string, object?>? dirs = null ) => new()
	{
		[ "id" ] = id, [ "name" ] = name, [ "directories" ] = dirs ?? [], [ "entries" ] = new Dictionary<string, object?>(),
	};

	public static Dictionary<string, object?> GetEntriesItem(
		int id, string type, string fullName, int size, int latest, object? checksum, bool deleted = false, int checkout = 0 ) => new()
	{
		[ "id" ] = id, [ "type" ] = type, [ "checkout" ] = checkout, [ "fullname" ] = fullName,
		[ "size" ] = size, [ "latest" ] = latest, [ "release" ] = 0, [ "latest_checksum" ] = checksum, [ "deleted" ] = deleted,
	};

	public static object[] CommitOutcome( int id, bool committed, bool errored, string? messageException = null )
	{
		Dictionary<string, object?> row = new() { [ "id" ] = id, [ "committed" ] = committed, [ "errored" ] = errored };
		SetIf( row, "message_exception", messageException );
		return [ row ];
	}

	private static void SetIf( Dictionary<string, object?> row, string key, object? value )
	{
		if( value is not null )
			row[ key ] = value;
	}
}

/// <summary>Points HackDefaults/OdooDefaults at a fresh temp vault and loopback server, restoring everything on dispose.</summary>
internal sealed class ScopedOdooEnvironment : IDisposable
{
	private readonly record struct DefaultsSnapshot(
		ISettingsProvider? HackSettings, string PwaAbs, string PwaRel, string TempPath,
		ISettingsProvider? OdooSettings, string? Address, string? Port, string? Db,
		bool Https, string? Url, string? User, string? Pass, int Id, OdooLookupCache Lookups )
	{
		public static DefaultsSnapshot Capture()
		{
			HackDefaults hack = HackDefaults.Instance;
			OdooDefaults odoo = OdooDefaults.Instance;
			return new(
				hack.SettingsProvider, hack.PwaPathAbsolute, hack.PwaPathRelative, PdmConstants.TemporaryPath,
				odoo.Settings, odoo.OdooAddress, odoo.OdooPort, odoo.OdooDb,
				odoo.OdooUseHttps, odoo.OdooUrl, odoo.OdooUser, odoo.OdooPass, odoo.OdooId, odoo.Lookups );
		}

		public void Apply()
		{
			OdooDefaults odoo = OdooDefaults.Instance;
			odoo.Settings = OdooSettings;
			odoo.OdooAddress = Address;
			odoo.OdooPort = Port;
			odoo.OdooDb = Db;
			odoo.OdooUseHttps = Https;
			odoo.OdooUrl = Url;
			odoo.OdooUser = User;
			odoo.OdooPass = Pass;
			odoo.OdooId = Id;
			odoo.Lookups = Lookups;

			HackDefaults hack = HackDefaults.Instance;
			hack.SettingsProvider = HackSettings;
			hack.PwaPathAbsolute = PwaAbs;
			hack.PwaPathRelative = PwaRel;
			PdmConstants.TemporaryPath = TempPath;
		}
	}

	private readonly TempDir _root = new( "optest" );
	private readonly DefaultsSnapshot _saved;
	private OpDownloadResume? _resumeStore;

	public string Vault { get; }
	public string TempDir { get; }
	public OpDownloadResume ResumeStore => _resumeStore ??= new OpDownloadResume( _root.Combine( "download-resume.json" ) );

	public ScopedOdooEnvironment( string? baseUrl = null )
	{
		Vault = _root.SubDir( "PWA" );
		TempDir = _root.SubDir( "Temp" );
		_saved = DefaultsSnapshot.Capture();

		new DefaultsSnapshot(
			new InMemorySettingsProvider(), Vault, "PWA", TempDir,
			new InMemorySettingsProvider(), "127.0.0.1", "", "testdb",
			false, baseUrl, "alice", "secret", 10, OdooLookupCache.Empty ).Apply();
	}

	public string WriteVaultText( string relativePath, string content ) => _root.WriteText( $"PWA/{relativePath}", content );
	public string WriteVaultBytes( string relativePath, byte[] content ) => _root.WriteBytes( $"PWA/{relativePath}", content );

	public void Dispose()
	{
		_saved.Apply();
		_root.Dispose();
	}
}

/// <summary>Combines MockOdooServer and ScopedOdooEnvironment for concise single-using RPC tests.</summary>
internal sealed class OdooTestHost : IAsyncDisposable
{
	public MockOdooServer Server { get; }
	public ScopedOdooEnvironment Env { get; }
	public ConcurrentQueue<RpcCall> Calls => Server.Calls;
	public string Vault => Env.Vault;
	public OpDownloadResume ResumeStore => Env.ResumeStore;

	public OdooTestHost( Func<RpcCall, object?> handler ) : this( new MockOdooServer( handler ) ) { }
	public OdooTestHost( Func<RpcCall, MockHttpResponse> handler ) : this( new MockOdooServer( handler ) ) { }

	public OdooTestHost( MockOdooServer server )
	{
		Server = server;
		Env = new ScopedOdooEnvironment( server.BaseUrl );
	}

	public string WriteVaultText( string relativePath, string content ) => Env.WriteVaultText( relativePath, content );
	public string WriteVaultBytes( string relativePath, byte[] content ) => Env.WriteVaultBytes( relativePath, content );
	public void ClearCalls() => Server.ClearCalls();

	public async ValueTask DisposeAsync()
	{
		Env.Dispose();
		await Server.DisposeAsync();
	}
}
