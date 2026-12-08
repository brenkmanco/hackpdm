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
			await session.Client.SendInvokeAsync( reqId, "test.fast", new JsonObject { [ "ms" ] = ( i % 3 ) * 2 } );
			await session.Client.SendCancelAsync( reqId, cancelId );

			var replies = await session.Client.ReadRepliesAsync( reqId, cancelId );
			JsonObject invokeMsg = replies[ reqId ];
			Assert.Null( invokeMsg[ "error" ] );
			if( !invokeMsg[ "result" ]![ "ok" ]!.GetValue<bool>() )
				AutomationTestKit.AssertInvokeError( invokeMsg, AutomationErrorCodes.Cancelled );
			Assert.Null( replies[ cancelId ][ "error" ] );
			Assert.NotNull( replies[ cancelId ][ "result" ]![ "cancelled" ] );
		}
	}

	[Fact]
	public async Task MalformedHandshakeAndInvokeParams_ReturnJsonRpcErrorsWithoutCrashing()
	{
		AutomationOptions options = AutomationPipeClient.CreateOptions( "hardening" );
		await using AutomationBridgeServer server = new( CreateRegistry(), options );
		server.Start();

		foreach( string payload in new[]
		{
			"""{"jsonrpc":"2.0","id":1,"method":"initialize","params":[1,2,3]}""",
			"""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"token":123}}""",
		} )
		{
			await using AutomationPipeClient client = await AutomationPipeClient.ConnectAsync( options.PipeName );
			AutomationTestKit.AssertRpcError( await client.SendRawAndReadAsync( payload ), -32602 );
		}

		await using AutomationPipeClient authed = await AutomationPipeClient.ConnectAsync( options.PipeName );
		Assert.NotNull( ( await authed.InitializeAsync( options.Token ) )[ "result" ] );

		foreach( string payload in new[]
		{
			"""{"jsonrpc":"2.0","id":2,"method":"commands.list","params":[1]}""",
			"""{"jsonrpc":"2.0","id":3,"method":"commands.list","params":{"category":99}}""",
			"""{"jsonrpc":"2.0","id":4,"method":"events.subscribe","params":{"kindPrefix":99}}""",
			"""{"jsonrpc":"2.0","id":5,"method":"commands.invoke","params":{"name":123}}""",
			"""{"jsonrpc":"2.0","id":6,"method":"commands.invoke","params":{"name":"test.fast","timeoutMs":"abc"}}""",
		} )
			AutomationTestKit.AssertRpcError( await authed.SendRawAndReadAsync( payload ), -32602 );

		await AutomationTestKit.AssertPongAsync( authed );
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

		await server.DisposeAsync().Wait5s();
	}

	[Fact]
	public async Task DisposeAsync_DeletesDiscoveryFileImmediately_BeforeSlowInFlightFinishes()
	{
		TaskCompletionSource entered = TestKit.Tcs();
		TaskCompletionSource release = TestKit.Tcs();
		AutomationRegistry registry = CreateRegistry();
		registry.Register( "test.unstoppable", "Unstoppable", "Ignores token until released", null, AutomationHints.ReadOnly,
			async ( _, _, _ ) =>
			{
				entered.TrySetResult();
				await release.Task.Wait5s();
				return new { done = true };
			} );

		try
		{
			await using BridgeSession session = await AutomationPipeClient.StartSessionAsync(
				registry, "hardening", "slow-dispose", useTempDiscoveryDir: true );
			Assert.True( File.Exists( session.Server.DiscoveryFile ) );

			await session.Client.SendInvokeAsync( 701, "test.unstoppable" );
			await entered.Task.Wait5s();

			Task disposeTask = session.Server.DisposeAsync().AsTask();
			Assert.False( File.Exists( session.Server.DiscoveryFile ) );
			Assert.False( disposeTask.IsCompleted );

			release.TrySetResult();
			await disposeTask.Wait5s();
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
		TaskCompletionSource entered = TestKit.Tcs();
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
		await session.Client.SendInvokeAsync( 801, "test.waitable_tracked", timeoutMs: timeoutMs );
		await entered.Task.Wait5s();

		await Task.Delay( timeoutMs - 40 );
		await session.Client.SendCancelAsync( 801, cancelId: 802 );

		var replies = await session.Client.ReadRepliesAsync( 801, 802 );
		Assert.True( replies[ 802 ][ "result" ]![ "cancelled" ]!.GetValue<bool>() );
		AutomationTestKit.AssertInvokeError( replies[ 801 ], AutomationErrorCodes.Cancelled );
	}

	[Theory]
	[InlineData( 0 )]
	[InlineData( -5 )]
	public async Task Invoke_NonPositiveTimeoutMs_ReturnsInvalidParamsError( int badTimeout )
	{
		await using BridgeSession session = await AutomationPipeClient.StartSessionAsync(
			CreateRegistry(), "hardening", "bad-timeout", useTempDiscoveryDir: true );

		AutomationTestKit.AssertRpcError( await session.Client.InvokeAsync( "test.fast", timeoutMs: badTimeout ), -32602 );
		await AutomationTestKit.AssertPongAsync( session.Client );
	}
}
