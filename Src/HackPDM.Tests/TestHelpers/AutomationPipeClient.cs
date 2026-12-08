using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

using HackPDM.Core.Automation;

namespace HackPDM.Tests.TestHelpers;

/// <summary>Shared JSON-RPC named-pipe client for AutomationBridgeServer tests.</summary>
internal sealed class AutomationPipeClient( NamedPipeClientStream pipe ) : IAsyncDisposable
{
	private readonly StreamReader _reader = new( pipe, Encoding.UTF8, false, 4096, leaveOpen: true );
	private int _nextId;

	public static async Task<AutomationPipeClient> ConnectAsync( string pipeName, int timeoutMs = 5000 )
	{
		NamedPipeClientStream pipe = new(
			".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly );
		await pipe.ConnectAsync( timeoutMs );
		return new AutomationPipeClient( pipe );
	}

	public static AutomationOptions CreateOptions( string prefix ) => new()
	{
		BridgeEnabled = true,
		PipeName = $"hackpdm-{prefix}-{Guid.NewGuid():N}"[ ..40 ],
		Token = AutomationOptions.NewToken(),
	};

	public static async Task<BridgeSession> StartSessionAsync(
		AutomationRegistry registry, string prefix, string? clientName = null, bool useTempDiscoveryDir = false )
	{
		AutomationOptions options = CreateOptions( prefix );
		TempDir? discoveryDir = useTempDiscoveryDir ? new TempDir( "disc" ) : null;
		AutomationBridgeServer server = discoveryDir is null
			? new( registry, options )
			: new( registry, options, discoveryDir.Path );
		server.Start();
		AutomationPipeClient client = await ConnectAsync( options.PipeName );
		JsonObject init = await client.InitializeAsync( options.Token, clientName );
		return new BridgeSession( server, options, client, init, discoveryDir );
	}

	public Task<JsonObject> InitializeAsync( string token, string? clientName = null )
	{
		JsonObject p = new() { [ "token" ] = token };
		if( clientName is not null )
			p[ "clientName" ] = clientName;
		return RequestAsync( "initialize", p );
	}

	public async Task<JsonObject> RequestAsync( string method, JsonObject? @params = null )
	{
		int id = Interlocked.Increment( ref _nextId );
		await SendRequestAsync( id, method, @params );
		while( true )
		{
			JsonObject msg = await ReadAsync();
			if( msg[ "id" ] is JsonValue v && v.TryGetValue( out int msgId ) && msgId == id )
				return msg;
		}
	}

	public Task SendRequestAsync( int id, string method, JsonObject? @params = null )
	{
		JsonObject req = new() { [ "jsonrpc" ] = "2.0", [ "id" ] = id, [ "method" ] = method };
		if( @params is not null )
			req[ "params" ] = @params;
		return SendAsync( req );
	}

	public async Task<JsonObject> SendRawAndReadAsync( string json )
	{
		byte[] bytes = Encoding.UTF8.GetBytes( json + "\n" );
		await pipe.WriteAsync( bytes );
		await pipe.FlushAsync();
		return await ReadAsync();
	}

	public async Task SendAsync( JsonObject msg )
	{
		byte[] bytes = Encoding.UTF8.GetBytes( msg.ToJsonString() + "\n" );
		await pipe.WriteAsync( bytes );
		await pipe.FlushAsync();
	}

	public async Task<JsonObject> ReadAsync( int timeoutMs = 10_000 )
	{
		string? line = await _reader.ReadLineAsync().WaitAsync( TimeSpan.FromMilliseconds( timeoutMs ) );
		return (JsonObject)JsonNode.Parse( line ?? throw new EndOfStreamException() )!;
	}

	public async ValueTask DisposeAsync()
	{
		_reader.Dispose();
		await pipe.DisposeAsync();
	}
}

/// <summary>Owns a started AutomationBridgeServer, initialized pipe client, and optional temp discovery dir.</summary>
internal sealed class BridgeSession(
	AutomationBridgeServer server,
	AutomationOptions options,
	AutomationPipeClient client,
	JsonObject initResponse,
	TempDir? discoveryDir ) : IAsyncDisposable
{
	public AutomationBridgeServer Server { get; } = server;
	public AutomationOptions Options { get; } = options;
	public AutomationPipeClient Client { get; } = client;
	public JsonObject InitResponse { get; } = initResponse;

	public async ValueTask DisposeAsync()
	{
		await Client.DisposeAsync();
		await Server.DisposeAsync();
		discoveryDir?.Dispose();
	}
}
