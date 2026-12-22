using HackPDM.Core.Automation;

namespace HackPDM.Tests.Operations;

public sealed class AutomationLifecycleFixTests
{
	[Fact]
	public async Task Start_And_DisposeAsync_ConcurrentStress_NeverThrowsUnexpectedlyOrLeaksDiscoveryFile()
	{
		const int iterations = 40;
		for( int i = 0; i < iterations; i++ ) {
			using TempDir discoveryDir = new( $"auto-race-{i}" );
			AutomationRegistry registry = CreateRegistry();
			AutomationOptions options = AutomationPipeClient.CreateOptions( $"race{i}" );
			AutomationBridgeServer server = new( registry, options, discoveryDir.Path );

			using ManualResetEventSlim go = new( false );
			using CountdownEvent ready = new( 2 );

			Task<Exception?> startTask = Task.Run( () => {
				ready.Signal();
				go.Wait();
				try {
					server.Start();
					return (Exception?)null;
				} catch( ObjectDisposedException ) {
					return null;
				} catch( Exception ex ) {
					return ex;
				}
			} );

			Task<Exception?> disposeTask = Task.Run( async () => {
				ready.Signal();
				go.Wait();
				try {
					await server.DisposeAsync();
					return (Exception?)null;
				} catch( Exception ex ) {
					return ex;
				}
			} );

			Assert.True( ready.Wait( TimeSpan.FromSeconds( 5 ) ) );
			go.Set();

			Exception?[] results = await Task.WhenAll( startTask, disposeTask );
			Assert.Null( results[ 0 ] );
			Assert.Null( results[ 1 ] );
			Assert.False( File.Exists( server.DiscoveryFile ) );
			Assert.False( File.Exists( server.DiscoveryFile + ".tmp" ) );
			Assert.Equal( 0, server.ActiveConnections );
			Assert.Throws<ObjectDisposedException>( server.Start );
			await server.DisposeAsync();
		}
	}

	[Fact]
	public async Task DisposeAsync_BeforeStart_IsIdempotent_AndSubsequentStartThrowsObjectDisposed()
	{
		using TempDir discoveryDir = new( "auto-pre-dispose" );
		AutomationRegistry registry = CreateRegistry();
		AutomationOptions options = AutomationPipeClient.CreateOptions( "predisp" );
		AutomationBridgeServer server = new( registry, options, discoveryDir.Path );

		await server.DisposeAsync();
		await server.DisposeAsync();

		Assert.Throws<ObjectDisposedException>( server.Start );
		Assert.False( File.Exists( server.DiscoveryFile ) );
		Assert.Equal( 0, server.ActiveConnections );
	}

	[Fact]
	public async Task Start_CalledConcurrently_IsIdempotent_AndAcceptsAuthenticatedClients()
	{
		using TempDir discoveryDir = new( "auto-conc-start" );
		AutomationRegistry registry = CreateRegistry();
		AutomationOptions options = AutomationPipeClient.CreateOptions( "cstart" );
		AutomationBridgeServer server = new( registry, options, discoveryDir.Path );

		try {
			const int callers = 4;
			using ManualResetEventSlim go = new( false );
			using CountdownEvent ready = new( callers );
			Task[] starts = new Task[ callers ];
			for( int i = 0; i < callers; i++ ) {
				starts[ i ] = Task.Run( () => {
					ready.Signal();
					go.Wait();
					server.Start();
				} );
			}

			Assert.True( ready.Wait( TimeSpan.FromSeconds( 5 ) ) );
			go.Set();
			await Task.WhenAll( starts );

			Assert.True( File.Exists( server.DiscoveryFile ) );
			await using AutomationPipeClient client = await AutomationPipeClient.ConnectAsync( options.PipeName );
			JsonObject initReply = await client.InitializeAsync( options.Token, "concurrent-start-client" );
			Assert.Equal( AutomationBridgeServer.ProtocolVersion, initReply[ "result" ]![ "protocolVersion" ]!.GetValue<string>() );
			await AutomationTestKit.AssertPongAsync( client );
		} finally {
			await server.DisposeAsync();
		}

		Assert.False( File.Exists( server.DiscoveryFile ) );
		Assert.Equal( 0, server.ActiveConnections );
	}

	[Fact]
	public async Task ConcurrentDisposeAsync_CallsShareSingleTeardown_AndWaitForInFlightHandlerShutdown()
	{
		using TempDir discoveryDir = new( "auto-conc-dispose" );
		AutomationRegistry registry = CreateRegistry();
		TaskCompletionSource entered = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource cancellationObserved = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource allowExit = new( TaskCreationOptions.RunContinuationsAsynchronously );

		registry.Register(
			"test.hold",
			"Test hold",
			"Holds until cancelled and released by the test.",
			null,
			AutomationHints.ReadOnly,
			async ( AutomationArgs _, AutomationContext _, CancellationToken token ) => {
				entered.TrySetResult();
				using CancellationTokenRegistration reg = token.Register( static state => {
					( (TaskCompletionSource)state! ).TrySetResult();
				}, cancellationObserved );
				await allowExit.Task.ConfigureAwait( false );
				token.ThrowIfCancellationRequested();
				return ( object? )true;
			} );

		AutomationOptions options = AutomationPipeClient.CreateOptions( "cdisp" );
		AutomationBridgeServer server = new( registry, options, discoveryDir.Path );
		server.Start();

		await using AutomationPipeClient client = await AutomationPipeClient.ConnectAsync( options.PipeName );
		_ = await client.InitializeAsync( options.Token, "dispose-wait-client" );
		await client.SendInvokeAsync( 1, "test.hold" );

		await entered.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );

		Task dispose1 = server.DisposeAsync().AsTask();
		Task dispose2 = server.DisposeAsync().AsTask();

		await cancellationObserved.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		Assert.False( dispose1.IsCompleted );
		Assert.False( dispose2.IsCompleted );

		allowExit.TrySetResult();
		await Task.WhenAll( dispose1, dispose2 ).WaitAsync( TimeSpan.FromSeconds( 5 ) );

		Assert.False( File.Exists( server.DiscoveryFile ) );
		Assert.Equal( 0, server.ActiveConnections );
		Assert.Throws<ObjectDisposedException>( server.Start );
	}

	[Fact]
	public async Task DisposeAsync_WhenActiveConnectionExists_ClosesConnectionAndRemovesDiscoveryFile()
	{
		using TempDir discoveryDir = new( "auto-active-dispose" );
		AutomationRegistry registry = CreateRegistry();
		AutomationOptions options = AutomationPipeClient.CreateOptions( "actdisp" );
		AutomationBridgeServer server = new( registry, options, discoveryDir.Path );
		server.Start();

		await using AutomationPipeClient client = await AutomationPipeClient.ConnectAsync( options.PipeName );
		_ = await client.InitializeAsync( options.Token, "active-client" );
		await AutomationTestKit.AssertPongAsync( client );
		Assert.True( File.Exists( server.DiscoveryFile ) );

		await server.DisposeAsync();

		Assert.False( File.Exists( server.DiscoveryFile ) );
		Assert.Equal( 0, server.ActiveConnections );
		await Assert.ThrowsAnyAsync<IOException>( () => client.ReadAsync( timeoutMs: 2000 ) );
	}

	[Fact]
	public void SingleInstanceGuard_ReleaseBeforeInstallerLaunch_AllowsNextInstanceAndAbortReacquires()
	{
		using TempDir dataDir = new( "update-guard" );
		SingleInstanceGuard? initial = SingleInstanceGuard.TryAcquire( dataDir.Path );
		Assert.NotNull( initial );
		Assert.Null( SingleInstanceGuard.TryAcquire( dataDir.Path ) );

		// Simulates HackApp.PrepareForUpdateExitAsync releasing the guard before launching installer.
		initial.Dispose();

		// Simulates HackApp.AbortUpdateExit re-acquiring the guard if installer launch fails.
		using SingleInstanceGuard? reacquired = SingleInstanceGuard.TryAcquire( dataDir.Path );
		Assert.NotNull( reacquired );
		Assert.Null( SingleInstanceGuard.TryAcquire( dataDir.Path ) );
	}

	private static AutomationRegistry CreateRegistry()
	{
		AutomationRegistry registry = new()
		{
			Policy = new AutomationPolicy { AllowDestructive = true },
			IsUiAvailable = static () => true,
			IsLoggedIn = static () => true,
		};
		return registry;
	}
}