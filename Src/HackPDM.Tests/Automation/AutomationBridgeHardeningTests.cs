using System.Text.Json.Nodes;

using HackPDM.Core.Automation;

namespace HackPDM.Tests.Automation;

public class AutomationBridgeHardeningTests
{
	private static AutomationRegistry CreateRegistry()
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
		return registry;
	}

	[Fact]
	public async Task DisposeAsync_IsIdempotent_AndStartAfterDisposeThrows()
	{
		AutomationBridgeServer server = new( CreateRegistry(), AutomationPipeClient.CreateOptions( "hardening" ) );
		server.Start();
		server.Start();

		await Task.WhenAll( Enumerable.Range( 0, 8 ).Select( _ => server.DisposeAsync().AsTask() ) );
		await server.DisposeAsync();
		Assert.Throws<ObjectDisposedException>( () => server.Start() );
	}

	[Fact]
	public async Task CancelRequest_RapidRace_NeverProducesInternalErrorOrObjectDisposed()
	{
		await using BridgeSession session = await AutomationPipeClient.StartSessionAsync( CreateRegistry(), "hardening", "race" );
		Assert.NotNull( session.InitResponse[ "result" ] );

		for( int i = 1; i <= 30; i++ )
		{
			int reqId = 1000 + i;
			int cancelId = 2000 + i;
			await session.Client.SendRequestAsync( reqId, "commands.invoke", new JsonObject
			{
				[ "name" ] = "test.fast",
				[ "arguments" ] = new JsonObject { [ "ms" ] = ( i % 3 ) * 2 },
			} );
			await session.Client.SendRequestAsync( cancelId, "$/cancelRequest", new JsonObject { [ "id" ] = reqId } );

			bool sawInvoke = false, sawCancel = false;
			while( !( sawInvoke && sawCancel ) )
			{
				JsonObject msg = await session.Client.ReadAsync();
				int msgId = msg[ "id" ]!.GetValue<int>();
				Assert.Null( msg[ "error" ] );
				if( msgId == reqId )
				{
					JsonObject res = msg[ "result" ]!.AsObject();
					if( !res[ "ok" ]!.GetValue<bool>() )
						Assert.Equal( AutomationErrorCodes.Cancelled, res[ "error" ]![ "code" ]!.GetValue<string>() );
					sawInvoke = true;
				}
				else if( msgId == cancelId )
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
		AutomationOptions options = AutomationPipeClient.CreateOptions( "hardening" );
		await using AutomationBridgeServer server = new( CreateRegistry(), options );
		server.Start();

		string[] badHandshakes =
		[
			"""{"jsonrpc":"2.0","id":1,"method":"initialize","params":[1,2,3]}""",
			"""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"token":123}}""",
		];
		foreach( string payload in badHandshakes )
		{
			await using AutomationPipeClient client = await AutomationPipeClient.ConnectAsync( options.PipeName );
			Assert.Equal( -32602, ( await client.SendRawAndReadAsync( payload ) )[ "error" ]![ "code" ]!.GetValue<int>() );
		}

		await using AutomationPipeClient authed = await AutomationPipeClient.ConnectAsync( options.PipeName );
		Assert.NotNull( ( await authed.InitializeAsync( options.Token ) )[ "result" ] );

		string[] badRequests =
		[
			"""{"jsonrpc":"2.0","id":2,"method":"commands.list","params":[1]}""",
			"""{"jsonrpc":"2.0","id":3,"method":"commands.list","params":{"category":99}}""",
			"""{"jsonrpc":"2.0","id":4,"method":"events.subscribe","params":{"kindPrefix":99}}""",
			"""{"jsonrpc":"2.0","id":5,"method":"commands.invoke","params":{"name":123}}""",
			"""{"jsonrpc":"2.0","id":6,"method":"commands.invoke","params":{"name":"test.fast","timeoutMs":"abc"}}""",
		];
		foreach( string payload in badRequests )
			Assert.Equal( -32602, ( await authed.SendRawAndReadAsync( payload ) )[ "error" ]![ "code" ]!.GetValue<int>() );

		Assert.True( ( await authed.RequestAsync( "ping" ) )[ "result" ]![ "pong" ]!.GetValue<bool>() );
	}

	[Fact]
	public async Task EventsSubscribe_BurstAndAbruptDisconnect_RemainsBoundedAndDisposesCleanly()
	{
		AutomationRegistry registry = CreateRegistry();
		AutomationOptions options = AutomationPipeClient.CreateOptions( "hardening" );
		await using AutomationBridgeServer server = new( registry, options );
		server.Start();

		await using( AutomationPipeClient client = await AutomationPipeClient.ConnectAsync( options.PipeName ) )
		{
			await client.InitializeAsync( options.Token, "burst" );
			JsonObject sub = await client.RequestAsync( "events.subscribe", new JsonObject { [ "kindPrefix" ] = "burst." } );
			Assert.True( sub[ "result" ]![ "subscribed" ]!.GetValue<bool>() );

			for( int i = 0; i < 2500; i++ )
			{
				registry.Events.Publish( "other.ignored", new { i } );
				registry.Events.Publish( "burst.item", new { i } );
			}

			JsonObject firstEvt = await client.ReadAsync();
			Assert.Equal( "event", firstEvt[ "method" ]!.GetValue<string>() );
			Assert.Equal( "burst.item", firstEvt[ "params" ]![ "kind" ]!.GetValue<string>() );
		}

		await server.DisposeAsync().AsTask().WaitAsync( TimeSpan.FromSeconds( 5 ) );
	}

	[Fact]
	public async Task DisposeAsync_DeletesDiscoveryFileImmediately_BeforeSlowInFlightFinishes()
	{
		TaskCompletionSource entered = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource release = new( TaskCreationOptions.RunContinuationsAsynchronously );
		AutomationRegistry registry = CreateRegistry();
		registry.Register( "test.unstoppable", "Unstoppable", "Ignores token until released", null, AutomationHints.ReadOnly,
			async ( _, _, _ ) =>
			{
				entered.TrySetResult();
				await release.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );
				return new { done = true };
			} );

		try
		{
			await using BridgeSession session = await AutomationPipeClient.StartSessionAsync(
				registry, "hardening", "slow-dispose", useTempDiscoveryDir: true );
			Assert.True( File.Exists( session.Server.DiscoveryFile ) );

			await session.Client.SendRequestAsync( 701, "commands.invoke", new JsonObject { [ "name" ] = "test.unstoppable" } );
			await entered.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );

			Task disposeTask = session.Server.DisposeAsync().AsTask();
			Assert.False( File.Exists( session.Server.DiscoveryFile ) );
			Assert.False( disposeTask.IsCompleted );

			release.TrySetResult();
			await disposeTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );
			Assert.False( File.Exists( session.Server.DiscoveryFile ) );
		}
		finally
		{
			release.TrySetResult();
		}
	}

	[Fact]
	public async Task CancelRequest_NearTimeout_ReportsCancelledNotTimeout()
	{
		TaskCompletionSource entered = new( TaskCreationOptions.RunContinuationsAsynchronously );
		AutomationRegistry registry = CreateRegistry();
		registry.Register(
			"test.waitable_tracked", "Waitable Tracked", "Signals entry and waits for token", null, AutomationHints.ReadOnly,
			async ( _, _, token ) =>
			{
				entered.TrySetResult();
				await Task.Delay( 5000, token );
				return new { done = true };
			} );

		await using BridgeSession session = await AutomationPipeClient.StartSessionAsync(
			registry, "hardening", "cancel-near-timeout", useTempDiscoveryDir: true );

		const int timeoutMs = 400;
		await session.Client.SendRequestAsync( 801, "commands.invoke", new JsonObject
		{
			[ "name" ] = "test.waitable_tracked",
			[ "timeoutMs" ] = timeoutMs,
		} );
		await entered.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );

		await Task.Delay( timeoutMs - 40 );
		await session.Client.SendRequestAsync( 802, "$/cancelRequest", new JsonObject { [ "id" ] = 801 } );

		JsonObject? invokeReply = null, cancelReply = null;
		while( invokeReply is null || cancelReply is null )
		{
			JsonObject msg = await session.Client.ReadAsync();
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

	[Theory]
	[InlineData( 0 )]
	[InlineData( -5 )]
	public async Task Invoke_NonPositiveTimeoutMs_ReturnsInvalidParamsError( int badTimeout )
	{
		await using BridgeSession session = await AutomationPipeClient.StartSessionAsync(
			CreateRegistry(), "hardening", "bad-timeout", useTempDiscoveryDir: true );

		JsonObject reply = await session.Client.RequestAsync( "commands.invoke", new JsonObject
		{
			[ "name" ] = "test.fast",
			[ "timeoutMs" ] = badTimeout,
		} );
		Assert.Equal( -32602, reply[ "error" ]![ "code" ]!.GetValue<int>() );
		Assert.True( ( await session.Client.RequestAsync( "ping" ) )[ "result" ]![ "pong" ]!.GetValue<bool>() );
	}
}
