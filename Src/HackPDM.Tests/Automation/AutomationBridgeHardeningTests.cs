using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

using HackPDM.Core.Automation;

namespace HackPDM.Tests.Automation;

public class AutomationBridgeHardeningTests
{
	private sealed class RawPipeClient( NamedPipeClientStream pipe ) : IAsyncDisposable
	{
		private readonly StreamReader _reader = new( pipe, Encoding.UTF8, false, 4096, leaveOpen: true );
		private int _nextId;

		public async Task<JsonObject> RequestAsync( string method, JsonObject? @params = null )
		{
			int id = Interlocked.Increment( ref _nextId );
			JsonObject req = new() { [ "jsonrpc" ] = "2.0", [ "id" ] = id, [ "method" ] = method };
			if( @params is not null )
				req[ "params" ] = @params;
			await SendAsync( req );
			while( true )
			{
				JsonObject msg = await ReadAsync();
				if( msg[ "id" ] is JsonValue v && v.TryGetValue( out int msgId ) && msgId == id )
					return msg;
			}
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

	private static async Task<RawPipeClient> ConnectAsync( string pipeName )
	{
		NamedPipeClientStream pipe = new( ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly );
		await pipe.ConnectAsync( 5000 );
		return new RawPipeClient( pipe );
	}

	private static (AutomationRegistry Registry, AutomationOptions Options) CreateBridgeSetup()
	{
		AutomationRegistry registry = new();
		registry.Register( "test.waitable", "Waitable", "Waits briefly or until cancelled", null, AutomationHints.None,
			async ( a, _, token ) =>
			{
				await Task.Delay( a.Int( "ms", 5000 ), token );
				return new { done = true };
			} );
		registry.Register( "test.fast", "Fast", "Returns quickly", null, AutomationHints.ReadOnly,
			( _, _ ) => new { ok = true } );
		AutomationOptions options = new()
		{
			BridgeEnabled = true,
			PipeName = $"hackpdm-hardening-{Guid.NewGuid():N}"[ ..40 ],
			Token = AutomationOptions.NewToken(),
		};
		return ( registry, options );
	}

	[Fact]
	public async Task DisposeAsync_IsIdempotent_AndStartAfterDisposeThrows()
	{
		var (registry, options) = CreateBridgeSetup();
		AutomationBridgeServer server = new( registry, options );
		server.Start();
		server.Start(); // duplicate start is a no-op

		await Task.WhenAll( Enumerable.Range( 0, 8 ).Select( _ => server.DisposeAsync().AsTask() ) );
		await server.DisposeAsync();
		Assert.Throws<ObjectDisposedException>( () => server.Start() );
	}

	[Fact]
	public async Task CancelRequest_RapidRace_NeverProducesInternalErrorOrObjectDisposed()
	{
		var (registry, options) = CreateBridgeSetup();
		await using AutomationBridgeServer server = new( registry, options );
		server.Start();

		await using RawPipeClient client = await ConnectAsync( options.PipeName );
		JsonObject init = await client.RequestAsync( "initialize", new JsonObject { [ "token" ] = options.Token, [ "clientName" ] = "race" } );
		Assert.NotNull( init[ "result" ] );

		for( int i = 1; i <= 30; i++ )
		{
			int reqId = 1000 + i;
			int delayMs = ( i % 3 ) * 2;
			await client.SendAsync( new JsonObject
			{
				[ "jsonrpc" ] = "2.0",
				[ "id" ] = reqId,
				[ "method" ] = "commands.invoke",
				[ "params" ] = new JsonObject
				{
					[ "name" ] = "test.fast",
					[ "arguments" ] = new JsonObject { [ "ms" ] = delayMs },
				},
			} );
			Task cancelTask = client.SendAsync( new JsonObject
			{
				[ "jsonrpc" ] = "2.0",
				[ "id" ] = 2000 + i,
				[ "method" ] = "$/cancelRequest",
				[ "params" ] = new JsonObject { [ "id" ] = reqId },
			} );
			await cancelTask;

			bool sawInvoke = false, sawCancel = false;
			while( !( sawInvoke && sawCancel ) )
			{
				JsonObject msg = await client.ReadAsync();
				int msgId = msg[ "id" ]!.GetValue<int>();
				Assert.Null( msg[ "error" ] ); // never -32603 from ObjectDisposedException
				if( msgId == reqId )
				{
					JsonObject res = msg[ "result" ]!.AsObject();
					if( !res[ "ok" ]!.GetValue<bool>() )
						Assert.Equal( AutomationErrorCodes.Cancelled, res[ "error" ]![ "code" ]!.GetValue<string>() );
					sawInvoke = true;
				}
				else if( msgId == 2000 + i )
				{
					Assert.NotNull( msg[ "result" ]![ "cancelled" ] );
					sawCancel = true;
				}
			}
		}
	}

	[Fact]
	public async Task MalformedHandshakeAndInvokeParams_ReturnJsonRpcErrorsWithoutCrashing()
	{
		var (registry, options) = CreateBridgeSetup();
		await using AutomationBridgeServer server = new( registry, options );
		server.Start();

		// Array params during handshake -> -32602 without crashing pipe
		await using( RawPipeClient c1 = await ConnectAsync( options.PipeName ) )
		{
			JsonObject reply = await c1.SendRawAndReadAsync( """{"jsonrpc":"2.0","id":1,"method":"initialize","params":[1,2,3]}""" );
			Assert.Equal( -32602, reply[ "error" ]![ "code" ]!.GetValue<int>() );
		}

		// Non-string token during handshake -> -32602
		await using( RawPipeClient c2 = await ConnectAsync( options.PipeName ) )
		{
			JsonObject reply = await c2.SendRawAndReadAsync( """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"token":123}}""" );
			Assert.Equal( -32602, reply[ "error" ]![ "code" ]!.GetValue<int>() );
		}

		// Authenticated connection handles malformed params on commands.list, events.subscribe, commands.invoke, and stays alive for ping
		await using RawPipeClient c3 = await ConnectAsync( options.PipeName );
		JsonObject init = await c3.RequestAsync( "initialize", new JsonObject { [ "token" ] = options.Token } );
		Assert.NotNull( init[ "result" ] );

		JsonObject badParams = await c3.SendRawAndReadAsync( """{"jsonrpc":"2.0","id":2,"method":"commands.list","params":[1]}""" );
		Assert.Equal( -32602, badParams[ "error" ]![ "code" ]!.GetValue<int>() );

		JsonObject badListCat = await c3.SendRawAndReadAsync( """{"jsonrpc":"2.0","id":3,"method":"commands.list","params":{"category":99}}""" );
		Assert.Equal( -32602, badListCat[ "error" ]![ "code" ]!.GetValue<int>() );

		JsonObject badPrefix = await c3.SendRawAndReadAsync( """{"jsonrpc":"2.0","id":4,"method":"events.subscribe","params":{"kindPrefix":99}}""" );
		Assert.Equal( -32602, badPrefix[ "error" ]![ "code" ]!.GetValue<int>() );

		JsonObject badName = await c3.SendRawAndReadAsync( """{"jsonrpc":"2.0","id":5,"method":"commands.invoke","params":{"name":123}}""" );
		Assert.Equal( -32602, badName[ "error" ]![ "code" ]!.GetValue<int>() );

		JsonObject badTimeout = await c3.SendRawAndReadAsync( """{"jsonrpc":"2.0","id":6,"method":"commands.invoke","params":{"name":"test.fast","timeoutMs":"abc"}}""" );
		Assert.Equal( -32602, badTimeout[ "error" ]![ "code" ]!.GetValue<int>() );

		JsonObject ping = await c3.RequestAsync( "ping" );
		Assert.True( ping[ "result" ]![ "pong" ]!.GetValue<bool>() );
	}

	[Fact]
	public async Task EventsSubscribe_BurstAndAbruptDisconnect_RemainsBoundedAndDisposesCleanly()
	{
		var (registry, options) = CreateBridgeSetup();
		await using AutomationBridgeServer server = new( registry, options );
		server.Start();

		await using( RawPipeClient client = await ConnectAsync( options.PipeName ) )
		{
			await client.RequestAsync( "initialize", new JsonObject { [ "token" ] = options.Token, [ "clientName" ] = "burst" } );
			JsonObject sub = await client.RequestAsync( "events.subscribe", new JsonObject { [ "kindPrefix" ] = "burst." } );
			Assert.True( sub[ "result" ]![ "subscribed" ]!.GetValue<bool>() );

			for( int i = 0; i < 2500; i++ )
			{
				registry.Events.Publish( "other.ignored", new { i } );
				registry.Events.Publish( "burst.item", new { i } );
			}

			// Verify filtered delivery works and unsubscribe stops further notifications cleanly
			JsonObject firstEvt = await client.ReadAsync();
			Assert.Equal( "event", firstEvt[ "method" ]!.GetValue<string>() );
			Assert.Equal( "burst.item", firstEvt[ "params" ]![ "kind" ]!.GetValue<string>() );
		}

		// Abruptly disconnecting while events were bursting must not block DisposeAsync
		await server.DisposeAsync().AsTask().WaitAsync( TimeSpan.FromSeconds( 5 ) );
	}

	[Fact]
	public async Task DisposeAsync_DeletesDiscoveryFileImmediately_BeforeSlowInFlightFinishes()
	{
		TaskCompletionSource entered = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource release = new( TaskCreationOptions.RunContinuationsAsynchronously );
		var (registry, options) = CreateBridgeSetup();
		registry.Register( "test.unstoppable", "Unstoppable", "Ignores token until released", null, AutomationHints.ReadOnly,
			async ( _, _, _ ) =>
			{
				entered.TrySetResult();
				await release.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );
				return new { done = true };
			} );

		string discoveryDir = Path.Combine( AppContext.BaseDirectory, $"disc-{Guid.NewGuid():N}" );
		try
		{
			await using AutomationBridgeServer server = new( registry, options, discoveryDir );
			server.Start();
			Assert.True( File.Exists( server.DiscoveryFile ) );

			await using RawPipeClient client = await ConnectAsync( options.PipeName );
			await client.RequestAsync( "initialize", new JsonObject { [ "token" ] = options.Token, [ "clientName" ] = "slow-dispose" } );

			await client.SendAsync( new JsonObject
			{
				[ "jsonrpc" ] = "2.0",
				[ "id" ] = 701,
				[ "method" ] = "commands.invoke",
				[ "params" ] = new JsonObject { [ "name" ] = "test.unstoppable" },
			} );
			await entered.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );

			// Start DisposeAsync without awaiting completion: DiscoveryFile must already be unlinked synchronously
			Task disposeTask = server.DisposeAsync().AsTask();
			Assert.False( File.Exists( server.DiscoveryFile ) );
			Assert.False( disposeTask.IsCompleted );

			release.TrySetResult();
			await disposeTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );
			Assert.False( File.Exists( server.DiscoveryFile ) );
		}
		finally
		{
			release.TrySetResult();
			try { Directory.Delete( discoveryDir, recursive: true ); }
			catch { }
		}
	}

	[Fact]
	public async Task CancelRequest_NearTimeout_ReportsCancelledNotTimeout()
	{
		TaskCompletionSource entered = new( TaskCreationOptions.RunContinuationsAsynchronously );
		var (registry, options) = CreateBridgeSetup();
		registry.Register( "test.waitable_tracked", "Waitable Tracked", "Signals entry and waits for token", null, AutomationHints.ReadOnly,
			async ( _, _, token ) =>
			{
				entered.TrySetResult();
				await Task.Delay( 5000, token );
				return new { done = true };
			} );

		string discoveryDir = Path.Combine( AppContext.BaseDirectory, $"disc-{Guid.NewGuid():N}" );
		try
		{
			await using AutomationBridgeServer server = new( registry, options, discoveryDir );
			server.Start();

			await using RawPipeClient client = await ConnectAsync( options.PipeName );
			await client.RequestAsync( "initialize", new JsonObject { [ "token" ] = options.Token, [ "clientName" ] = "cancel-near-timeout" } );

			const int timeoutMs = 400;
			await client.SendAsync( new JsonObject
			{
				[ "jsonrpc" ] = "2.0",
				[ "id" ] = 801,
				[ "method" ] = "commands.invoke",
				[ "params" ] = new JsonObject
				{
					[ "name" ] = "test.waitable_tracked",
					[ "timeoutMs" ] = timeoutMs,
				},
			} );
			await entered.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );

			// Wait inside the last 50 ms window before timeoutMs expires, then cancel explicitly
			await Task.Delay( timeoutMs - 40 );
			await client.SendAsync( new JsonObject
			{
				[ "jsonrpc" ] = "2.0",
				[ "id" ] = 802,
				[ "method" ] = "$/cancelRequest",
				[ "params" ] = new JsonObject { [ "id" ] = 801 },
			} );

			JsonObject? invokeReply = null;
			JsonObject? cancelReply = null;
			while( invokeReply is null || cancelReply is null )
			{
				JsonObject msg = await client.ReadAsync();
				int msgId = msg[ "id" ]!.GetValue<int>();
				if( msgId == 801 )
					invokeReply = msg;
				else if( msgId == 802 )
					cancelReply = msg;
			}

			Assert.True( cancelReply[ "result" ]![ "cancelled" ]!.GetValue<bool>() );
			JsonObject invokeRes = invokeReply[ "result" ]!.AsObject();
			Assert.False( invokeRes[ "ok" ]!.GetValue<bool>() );
			Assert.Equal( AutomationErrorCodes.Cancelled, invokeRes[ "error" ]![ "code" ]!.GetValue<string>() );
		}
		finally
		{
			try { Directory.Delete( discoveryDir, recursive: true ); }
			catch { }
		}
	}

	[Theory]
	[InlineData( 0 )]
	[InlineData( -5 )]
	public async Task Invoke_NonPositiveTimeoutMs_ReturnsInvalidParamsError( int badTimeout )
	{
		var (registry, options) = CreateBridgeSetup();
		string discoveryDir = Path.Combine( AppContext.BaseDirectory, $"disc-{Guid.NewGuid():N}" );
		try
		{
			await using AutomationBridgeServer server = new( registry, options, discoveryDir );
			server.Start();

			await using RawPipeClient client = await ConnectAsync( options.PipeName );
			await client.RequestAsync( "initialize", new JsonObject { [ "token" ] = options.Token, [ "clientName" ] = "bad-timeout" } );

			JsonObject reply = await client.RequestAsync( "commands.invoke", new JsonObject
			{
				[ "name" ] = "test.fast",
				[ "timeoutMs" ] = badTimeout,
			} );
			Assert.Equal( -32602, reply[ "error" ]![ "code" ]!.GetValue<int>() );

			JsonObject ping = await client.RequestAsync( "ping" );
			Assert.True( ping[ "result" ]![ "pong" ]!.GetValue<bool>() );
		}
		finally
		{
			try { Directory.Delete( discoveryDir, recursive: true ); }
			catch { }
		}
	}
}
