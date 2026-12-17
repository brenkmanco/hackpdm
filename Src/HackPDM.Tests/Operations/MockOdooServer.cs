using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace HackPDM.Tests.Operations;

internal sealed record RpcCall( string Service, string Method, string? Model, string? ModelMethod, JsonElement Args )
{
	public bool Is( string model, string method ) => Model == model && ModelMethod == method;
	public string DomainJson => Args[ 5 ].GetRawText();
	public string FieldsJson => Args[ 6 ].GetRawText();
	public int IntArg( int index ) => Args[ index ].GetInt32();
	public int[] IntArrayArg( int index )
		=> Args[ index ].ValueKind == JsonValueKind.Array
			? [ .. Args[ index ].EnumerateArray().Select( static e => e.GetInt32() ) ]
			: [];
}

internal sealed record MockHttpResponse(
	int StatusCode, string StatusText, string Body,
	bool CloseConnection = false, bool TruncateBody = false, string HttpVersion = "HTTP/1.1", int DelayMs = 0 );

/// <summary>A loopback HTTP server that speaks just enough Odoo JSON-RPC for the operation tests.</summary>
internal sealed class MockOdooServer : IAsyncDisposable
{
	private readonly TcpListener _listener = new( IPAddress.Loopback, 0 );
	private readonly CancellationTokenSource _stop = new();
	private readonly Task _acceptLoop;
	private readonly Func<RpcCall, MockHttpResponse> _handler;
	private int _connections;

	public ConcurrentQueue<RpcCall> Calls { get; } = new();
	public ConcurrentQueue<Exception> HandlerExceptions { get; } = new();
	public bool ThrowOnHandlerExceptions { get; set; } = true;
	public int Connections => Volatile.Read( ref this._connections );
	public string BaseUrl => $"http://127.0.0.1:{( (IPEndPoint)_listener.LocalEndpoint ).Port}";
	public string JsonRpcUrl => $"{BaseUrl}/jsonrpc";

	public MockOdooServer( Func<RpcCall, object?> jsonResultHandler )
		: this( call => jsonResultHandler( call ) switch
		{
			MockHttpResponse raw => raw,
			var payload => new MockHttpResponse( 200, "OK", JsonRpc.SerializeJsonRpcResult( payload ) )
		} ) { }

	public MockOdooServer( Func<RpcCall, MockHttpResponse> handler )
	{
		_handler = handler;
		_listener.Start();
		_acceptLoop = AcceptLoopAsync();
	}

	public void ClearCalls() => Calls.Clear();

	private async Task AcceptLoopAsync()
	{
		try
		{
			while( !_stop.IsCancellationRequested )
			{
				TcpClient client = await _listener.AcceptTcpClientAsync( _stop.Token );
				Interlocked.Increment( ref _connections );
				_ = Task.Run( () => ServeClientAsync( client ), _stop.Token );
			}
		}
		catch( Exception ex ) when( ex is OperationCanceledException or SocketException )
		{
		}
	}

	private async Task ServeClientAsync( TcpClient client )
	{
		using TcpClient owned = client;
		NetworkStream stream = client.GetStream();
		byte[] buffer = new byte[ 64 * 1024 ];
		List<byte> pending = [];

		while( !_stop.IsCancellationRequested && await ReadRequestBodyAsync( stream, buffer, pending ) is byte[] bodyBytes )
		{
			MockHttpResponse r = Dispatch( bodyBytes );
			byte[] body = Encoding.UTF8.GetBytes( r.Body );
			bool isHttp10 = r.HttpVersion == "HTTP/1.0";
			bool close = r.CloseConnection || r.TruncateBody || isHttp10;
			string conn = isHttp10 ? "" : $"Connection: {( close ? "close" : "keep-alive" )}\r\n";
			byte[] head = Encoding.ASCII.GetBytes(
				$"{r.HttpVersion} {r.StatusCode} {r.StatusText}\r\nContent-Type: application/json\r\n"
				+ $"Content-Length: {( r.TruncateBody ? body.Length + 50 : body.Length )}\r\n{conn}\r\n" );
			await stream.WriteAsync( head, _stop.Token );
			await stream.WriteAsync( body, _stop.Token );
			await stream.FlushAsync( _stop.Token );
			if( r.DelayMs > 0 )
				await Task.Delay( r.DelayMs, _stop.Token );
			if( close )
				return;
		}
	}

	private async Task<byte[]?> ReadRequestBodyAsync( NetworkStream stream, byte[] buffer, List<byte> pending )
	{
		while( true )
		{
			int headerEnd = CollectionsMarshal.AsSpan( pending ).IndexOf( "\r\n\r\n"u8 );
			if( headerEnd >= 0 )
			{
				int len = ParseContentLength( Encoding.ASCII.GetString( CollectionsMarshal.AsSpan( pending )[ ..headerEnd ] ) );
				int start = headerEnd + 4;
				if( pending.Count >= start + len )
				{
					byte[] body = [ .. pending.GetRange( start, len ) ];
					pending.RemoveRange( 0, start + len );
					return body;
				}
			}
			int read;
			try
			{
				read = await stream.ReadAsync( buffer, _stop.Token );
			}
			catch
			{
				return null;
			}
			if( read == 0 )
				return null;
			pending.AddRange( buffer.AsSpan( 0, read ) );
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
			bool isObj = service == "object";
			RpcCall call = new(
				service, method,
				isObj && args.GetArrayLength() > 3 ? args[ 3 ].GetString() : null,
				isObj && args.GetArrayLength() > 4 ? args[ 4 ].GetString() : null,
				args );
			Calls.Enqueue( call );
			return _handler( call );
		}
		catch( Exception ex )
		{
			this.HandlerExceptions.Enqueue( ex );
			return JsonRpc.Error( "ServerError", ex.Message );
		}
	}

	private static int ParseContentLength( string headers )
	{
		foreach( string line in headers.Split( "\r\n", StringSplitOptions.RemoveEmptyEntries ) )
			if( line.StartsWith( "Content-Length:", StringComparison.OrdinalIgnoreCase )
				&& int.TryParse( line[ "Content-Length:".Length.. ].Trim(), out int len ) )
				return len;
		return 0;
	}

	public async ValueTask DisposeAsync()
	{
		this._stop.Cancel();
		this._listener.Stop();
		try {
			await this._acceptLoop;
		} catch {
		}
		this._stop.Dispose();
		if( this.ThrowOnHandlerExceptions && !this.HandlerExceptions.IsEmpty ) {
			throw new AggregateException( "MockOdooServer handler threw unexpected exception(s).", this.HandlerExceptions );
		}
	}
}

/// <summary>Fluent declarative route-table builder for <see cref="MockOdooServer"/> and <see cref="OdooTestHost"/>.</summary>
internal sealed class OdooMock
{
	private readonly Dictionary<(string Target, string Method), Func<RpcCall, object?>> _routes = [];
	private Func<RpcCall, object?> _fallback = static _ => Array.Empty<object>();

	public static OdooMock Create() => new();
	public static OdooMock Commit( int commitId = 900, Action<RpcCall>? onStagedCreate = null )
	{
		int nextStagedId = 1000;
		return Create()
			.On( HpPDMCommit.ModelName, "create", commitId )
			.On( HpDirectory.ModelName, "last_available_directory", new { index = 0, dir_id = 1 } )
			.OnRows( HpDirectory.ModelName, "read", new { id = 1, name = "root" } )
			.On( HpRecordStaged.ModelName, "create", call =>
			{
				onStagedCreate?.Invoke( call );
				return Interlocked.Increment( ref nextStagedId );
			} )
			.On( HpPDMCommit.ModelName, "start_commit", OdooRows.CommitOutcome( commitId, committed: true, errored: false ) )
			.On( HpPDMCommit.ModelName, "clear_commit", true );
	}

	public static OdooMock UploadStore( Action<int, string?>? onBegin = null, Action<byte[]>? onFinished = null )
	{
		byte[] store = [];
		int nextId = 76;
		return Create()
			.On( "hp.upload", "upload_begin", call =>
			{
				store = new byte[ call.IntArg( 5 ) ];
				int id = Interlocked.Increment( ref nextId );
				onBegin?.Invoke( id, call.Args.GetArrayLength() > 6 ? call.Args[ 6 ].GetString() : null );
				return new { id, chunk_size = 1024 };
			} )
			.On( "hp.upload", "upload_chunk", call =>
			{
				int offset = call.IntArg( 6 );
				byte[] chunk = Convert.FromBase64String( call.Args[ 7 ].GetString()! );
				if( store.Length >= offset + chunk.Length )
					Array.Copy( chunk, 0, store, offset, chunk.Length );
				return offset + chunk.Length;
			} )
			.On( "hp.upload", "upload_finish", _ =>
			{
				onFinished?.Invoke( store );
				return true;
			} )
			.On( HpVersion.ModelName, "read_contents", call =>
			{
				int offset = call.IntArg( 6 );
				int len = Math.Min( call.IntArg( 7 ), store.Length - offset );
				return new { data = Convert.ToBase64String( store, offset, len ), size = store.Length };
			} )
			.Default( (object?)null );
	}

	public OdooMock On( string target, string method, Func<RpcCall, object?> handler )
	{
		_routes[ ( target, method ) ] = handler;
		return this;
	}

	public OdooMock On( string target, string method, object? result ) => On( target, method, _ => result );
	public OdooMock OnRows( string model, string method, params object[] rows ) => On( model, method, _ => rows );
	public OdooMock OnError( string model, string method, string name, string message )
		=> On( model, method, _ => JsonRpc.Error( name, message ) );
	public OdooMock WithLogin( int uid ) => On( "common", "login", uid );
	public OdooMock OnGated( string model, string method, RpcGate gate, object? result )
		=> On( model, method, _ => gate.Enter( result ) );

	public OdooMock Default( Func<RpcCall, object?> fallback )
	{
		_fallback = fallback;
		return this;
	}
	public OdooMock Default( object? result ) => Default( _ => result );

	public OdooMock WithVersionRead(
		int versionId, string fileName, byte[] payload,
		RpcGate? gate = null, int? entryId = null, bool withRootDir = false )
	{
		if( entryId is int eid )
			On( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries", new[] { eid } );
		OnRows( HpEntry.ModelName, "related_browse",
			OdooRows.Version( versionId, fileName, payload, entryId: entryId,
				checkoutUser: false, createUid: OdooRows.M2O( 7, "tester" ) ) );
		object[] readRow = [ OdooRows.Version( versionId, fileName, payload, includeContents: true ) ];
		_ = gate is not null
			? this.On( HpVersion.ModelName, "read", call =>
				call.FieldsJson.Contains( nameof( HpVersion.file_contents ), StringComparison.Ordinal )
					? gate.Enter( readRow )
					: readRow )
			: this.On( HpVersion.ModelName, "read", readRow );
		if( withRootDir )
			On( HpDirectory.ModelName, "get_children_directories_by_id",
				new { id = 1, name = "root", child_directories = Array.Empty<object>() } );
		return this;
	}

	public OdooMock WithVersionDownloads(
		Dictionary<int, byte[]> payloads, Func<bool>? pauseEnabled = null, Action<int[]>? onContentRead = null )
		=> On( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries", new[] { 1, 2, 3, 4 } )
			.On( HpEntry.ModelName, "related_browse",
				payloads.Select( kvp => OdooRows.Version( kvp.Key, $"f{kvp.Key}.txt", kvp.Value ) ).ToArray() )
			.On( HpVersion.ModelName, "read", call =>
			{
				bool wantsContents = call.FieldsJson.Contains( nameof( HpVersion.file_contents ), StringComparison.Ordinal );
				int[] requested = call.IntArrayArg( 5 );
				if( wantsContents && ( pauseEnabled?.Invoke() ?? false ) )
					onContentRead?.Invoke( requested );
				return requested
					.Select( vid => OdooRows.Version( vid, $"f{vid}.txt", payloads[ vid ], includeContents: wantsContents ) )
					.ToArray();
			} );

	public MockOdooServer Server() => new( Dispatch );
	public OdooTestHost Host() => new( Server() );

	private object? Dispatch( RpcCall call )
	{
		if( call.Model is not null && call.ModelMethod is not null
			&& _routes.TryGetValue( ( call.Model, call.ModelMethod ), out Func<RpcCall, object?>? route ) )
			return route( call );
		return _routes.TryGetValue( ( call.Service, call.Method ), out Func<RpcCall, object?>? svc )
			? svc( call ) : _fallback( call );
	}
}

/// <summary>JSON-RPC envelope builders shared across operation tests.</summary>
internal static class JsonRpc
{
	public static MockHttpResponse Error( string name, string message ) => new( 200, "OK", JsonRpcErrorBody( name, message ) );
	public static string SerializeJsonRpcResult( object? result )
		=> JsonSerializer.Serialize( new { jsonrpc = "2.0", id = (object?)null, result } );
	public static string JsonRpcErrorBody( string name, string message )
		=> JsonSerializer.Serialize( new
		{
			jsonrpc = "2.0", id = (object?)null,
			error = new { code = 200, message = "Odoo Server Error", data = new { name, message } },
		} );
}

/// <summary>Concise builders for mock Odoo RPC row payloads.</summary>
internal static class OdooRows
{
	public static object[] M2O( int id, string name ) => [ id, name ];
	private static Dictionary<string, object?> Row( params (string Key, object? Value)[] fields )
		=> fields.Where( static f => f.Value is not null ).ToDictionary( static f => f.Key, static f => f.Value );

	public static Dictionary<string, object?> Version(
		int id, string name, byte[]? bytes = null, string? checksum = null, int? size = null,
		string? wcn = null, bool includeContents = false, int? entryId = null,
		object? checkoutUser = null, object? createUid = null, object? dirId = null, object? fileContents = null )
		=> Row(
			( "id", id ), ( "name", name ),
			( "checksum", checksum ?? ( bytes is not null ? TestKit.Sha1Hex( bytes ) : null ) ),
			( "file_size", size ?? bytes?.Length ?? 0 ),
			( "windows_complete_name", wcn ?? $@"root\{name}" ),
			( "file_contents", fileContents
				?? ( includeContents && bytes is not null ? Convert.ToBase64String( bytes ) : null ) ),
			( "entry_id", entryId is int eid ? M2O( eid, name ) : null ),
			( "checkout_user", checkoutUser ), ( "create_uid", createUid ), ( "dir_id", dirId ) );

	public static Dictionary<string, object?> Entry(
		int id, string name, int? latestVersionId = null, string? wcn = null,
		object? checkoutUser = null, bool deleted = false, object? dirId = null, string? dirCompleteName = null )
		=> Row(
			( "id", id ), ( "name", name ), ( "deleted", deleted ),
			( "latest_version_id", latestVersionId is int vid ? M2O( vid, "v1" ) : null ),
			( "windows_complete_name", wcn ), ( "checkout_user", checkoutUser ),
			( "dir_id", dirId ), ( "directory_complete_name", dirCompleteName ) );

	public static object PropHit( int id, int verId, int entryId, string entryName, string verLabel = "v1" )
		=> new { id, version_id = M2O( verId, verLabel ), entry_id = M2O( entryId, entryName ) };

	public static object DirNode( int id, string name, Dictionary<string, object?>? dirs = null )
		=> new { id, name, directories = dirs ?? [], entries = new { } };

	public static object GetEntriesItem(
		int id, string type, string fullName, int size, int latest, object? checksum, bool deleted = false, int checkout = 0 )
		=> new { id, type, checkout, fullname = fullName, size, latest, release = 0, latest_checksum = checksum, deleted };

	public static object[] CommitOutcome( int id, bool committed, bool errored, string? messageException = null )
		=> messageException is null
			? [ new { id, committed, errored } ]
			: [ new { id, committed, errored, message_exception = messageException } ];
}

/// <summary>Points HackDefaults/OdooDefaults at a fresh temp vault and loopback server, restoring everything on dispose.</summary>
internal class ScopedOdooEnvironment : IDisposable
{
	private readonly record struct Snapshot(
		ISettingsProvider? HackSettings, string PwaAbs, string PwaRel, string TempPath,
		ISettingsProvider? OdooSettings, string? Address, string? Port, string? Db,
		bool Https, string? Url, string? User, string? Pass, int Id, OdooLookupCache Lookups )
	{
		public static Snapshot Capture()
		{
			HackDefaults h = HackDefaults.Instance;
			OdooDefaults o = OdooDefaults.Instance;
			return new( h.SettingsProvider, h.PwaPathAbsolute, h.PwaPathRelative, PdmConstants.TemporaryPath,
				o.Settings, o.OdooAddress, o.OdooPort, o.OdooDb, o.OdooUseHttps,
				o.OdooUrl, o.OdooUser, o.OdooPass, o.OdooId, o.Lookups );
		}

		public void Apply()
		{
			OdooDefaults o = OdooDefaults.Instance;
			o.Settings = OdooSettings;
			o.OdooAddress = Address;
			o.OdooPort = Port;
			o.OdooDb = Db;
			o.OdooUseHttps = Https;
			o.OdooUrl = Url;
			o.OdooUser = User;
			o.OdooPass = Pass;
			o.OdooId = Id;
			o.Lookups = Lookups;
			HackDefaults h = HackDefaults.Instance;
			h.SettingsProvider = HackSettings;
			h.PwaPathAbsolute = PwaAbs;
			h.PwaPathRelative = PwaRel;
			PdmConstants.TemporaryPath = TempPath;
		}
	}

	private readonly TempDir _root = new( "optest" );
	private readonly Snapshot _saved;
	private OpDownloadResume? _resumeStore;

	public string Vault { get; }
	public string TempDir { get; }
	public OpDownloadResume ResumeStore => _resumeStore ??= new OpDownloadResume( _root.Combine( "download-resume.json" ) );

	public ScopedOdooEnvironment( string? baseUrl = null )
	{
		Vault = _root.SubDir( "PWA" );
		TempDir = _root.SubDir( "Temp" );
		_saved = Snapshot.Capture();
		new Snapshot(
			new InMemorySettingsProvider(), Vault, "PWA", TempDir, new InMemorySettingsProvider(),
			"127.0.0.1", "", "testdb", false, baseUrl, "alice", "secret", 10, OdooLookupCache.Empty ).Apply();
	}

	public string WriteVaultText( string relativePath, string content ) => _root.WriteText( $"PWA/{relativePath}", content );
	public string WriteVaultBytes( string relativePath, byte[] content ) => _root.WriteBytes( $"PWA/{relativePath}", content );
	public PdmWorkflowService Workflow( IOperationReporter? reporter = null, PdmOperationLock? opLock = null )
		=> new( reporter ?? new RecordingReporter(), resumeStore: ResumeStore, operationLock: opLock );

	public void Dispose()
	{
		_saved.Apply();
		_root.Dispose();
	}
}

/// <summary>Combines MockOdooServer and ScopedOdooEnvironment for concise single-using RPC tests.</summary>
internal sealed class OdooTestHost( MockOdooServer server ) : ScopedOdooEnvironment( server.BaseUrl ), IAsyncDisposable
{
	public MockOdooServer Server { get; } = server;
	public ConcurrentQueue<RpcCall> Calls => Server.Calls;

	public OdooTestHost( Func<RpcCall, object?> handler ) : this( new MockOdooServer( handler ) ) { }
	public OdooTestHost( Func<RpcCall, MockHttpResponse> handler ) : this( new MockOdooServer( handler ) ) { }

	public OdooTestHost WithLookups( OdooLookupCache lookups )
	{
		OdooDefaults.Instance.Lookups = lookups;
		return this;
	}
	public OdooTestHost WithNode( int id = 5, string name = "pc" )
		=> WithLookups( new OdooLookupCache { MyNode = new HpNode { id = id, name = name } } );
	public OdooTestHost WithRootDir( int id = 1, string name = "root" )
		=> WithLookups( new OdooLookupCache { HpDirectoryRoot = new HpDirectory { id = id, name = name, IsRecord = true } } );
	public OdooTestHost WithProperties( params (int Id, string Name, string Type)[] props )
		=> WithLookups( TestKit.PropCache( props ) );
	public void ClearCalls() => Server.ClearCalls();

	public async ValueTask DisposeAsync()
	{
		Dispose();
		await Server.DisposeAsync();
	}
}