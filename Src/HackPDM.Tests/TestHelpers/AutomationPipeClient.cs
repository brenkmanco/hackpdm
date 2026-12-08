using System.IO.Pipes;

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
			? new( registry, options ) : new( registry, options, discoveryDir.Path );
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

	public Task<JsonObject> InvokeAsync( string name, JsonObject? arguments = null, int? timeoutMs = null )
		=> RequestAsync( "commands.invoke", BuildInvokeParams( name, arguments, timeoutMs ) );

	public Task SendInvokeAsync( int id, string name, JsonObject? arguments = null, int? timeoutMs = null )
		=> SendRequestAsync( id, "commands.invoke", BuildInvokeParams( name, arguments, timeoutMs ) );

	public Task SendCancelAsync( int reqId, int? cancelId = null )
	{
		JsonObject p = new() { [ "id" ] = reqId };
		return cancelId is int cid
			? SendRequestAsync( cid, "$/cancelRequest", p )
			: SendAsync( new JsonObject { [ "jsonrpc" ] = "2.0", [ "method" ] = "$/cancelRequest", [ "params" ] = p } );
	}

	public async Task<Dictionary<int, JsonObject>> ReadRepliesAsync( params int[] ids )
	{
		Dictionary<int, JsonObject> found = new( ids.Length );
		HashSet<int> needed = [ .. ids ];
		while( found.Count < needed.Count )
		{
			JsonObject msg = await ReadAsync();
			if( msg[ "id" ] is JsonValue v && v.TryGetValue( out int msgId ) && needed.Contains( msgId ) )
				found[ msgId ] = msg;
		}
		return found;
	}

	public async Task<JsonObject> RequestAsync( string method, JsonObject? @params = null )
	{
		int id = Interlocked.Increment( ref _nextId );
		await SendRequestAsync( id, method, @params );
		return ( await ReadRepliesAsync( id ) )[ id ];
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
		await WriteLineAsync( json );
		return await ReadAsync();
	}

	public Task SendAsync( JsonObject msg ) => WriteLineAsync( msg.ToJsonString() );

	private async Task WriteLineAsync( string line )
	{
		await pipe.WriteAsync( Encoding.UTF8.GetBytes( line + "\n" ) );
		await pipe.FlushAsync();
	}

	public async Task<JsonObject> ReadAsync( int timeoutMs = 10_000 )
	{
		string? line = await _reader.ReadLineAsync().WaitAsync( TimeSpan.FromMilliseconds( timeoutMs ) );
		return (JsonObject)JsonNode.Parse( line ?? throw new EndOfStreamException() )!;
	}

	private static JsonObject BuildInvokeParams( string name, JsonObject? arguments, int? timeoutMs )
	{
		JsonObject p = new() { [ "name" ] = name };
		if( arguments is not null )
			p[ "arguments" ] = arguments;
		if( timeoutMs is int ms )
			p[ "timeoutMs" ] = ms;
		return p;
	}

	public async ValueTask DisposeAsync()
	{
		_reader.Dispose();
		await pipe.DisposeAsync();
	}
}

/// <summary>Owns a started AutomationBridgeServer, initialized pipe client, and optional temp discovery dir.</summary>
internal sealed record BridgeSession(
	AutomationBridgeServer Server, AutomationOptions Options,
	AutomationPipeClient Client, JsonObject InitResponse, TempDir? DiscoveryDir ) : IAsyncDisposable
{
	public async ValueTask DisposeAsync()
	{
		await Client.DisposeAsync();
		await Server.DisposeAsync();
		DiscoveryDir?.Dispose();
	}
}

/// <summary>Shared factory and assertion helpers for AutomationRegistry tests.</summary>
internal static class AutomationTestKit
{
	public static AutomationRegistry CreateCoreRegistry(
		CoreAutomationServices? services = null, bool allowDestructive = true, bool isLoggedIn = true )
	{
		AutomationRegistry registry = new()
		{
			Policy = new AutomationPolicy { AllowDestructive = allowDestructive },
			IsLoggedIn = () => isLoggedIn,
		};
		CoreAutomationCommands.Register(
			registry, services ?? new CoreAutomationServices { Workflow = static () => new FakeWorkflowService() } );
		return registry;
	}

	public static JsonNode AssertOk( AutomationResult result )
	{
		Assert.True( result.Ok, result.ErrorMessage );
		return result.Value!;
	}

	public static void AssertError( AutomationResult result, string expectedCode, string? message = null )
	{
		Assert.False( result.Ok, message ?? $"Expected failure with code '{expectedCode}'." );
		Assert.Equal( expectedCode, result.ErrorCode );
	}

	public static async Task<JsonNode> InvokeOkAsync( this AutomationRegistry registry, string command, string args = "{}" )
		=> AssertOk( await registry.InvokeAsync( command, args ) );

	public static async Task<AutomationResult> InvokeErrorAsync(
		this AutomationRegistry registry, string command, string args, string expectedCode,
		CancellationToken token = default, string? message = null )
	{
		AutomationResult result = await registry.InvokeAsync( command, args, token: token );
		AssertError( result, expectedCode, message );
		return result;
	}

	public static void AssertRpcError( JsonObject reply, int expectedCode )
		=> Assert.Equal( expectedCode, reply[ "error" ]![ "code" ]!.GetValue<int>() );

	public static void AssertInvokeError( JsonObject reply, string expectedCode )
	{
		Assert.False( reply[ "result" ]![ "ok" ]!.GetValue<bool>() );
		Assert.Equal( expectedCode, reply[ "result" ]![ "error" ]![ "code" ]!.GetValue<string>() );
	}

	public static async Task AssertPongAsync( AutomationPipeClient client )
		=> Assert.True( ( await client.RequestAsync( "ping" ) )[ "result" ]![ "pong" ]!.GetValue<bool>() );
}
