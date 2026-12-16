using HackPDM.Core.Automation;

namespace HackPDM.Tests.Operations;

public sealed class AutomationBridgeSmokeTests
{
	private const int RpcMethodNotFound = -32601;
	private const int RpcUnauthorized = -32001;
	private const int RpcNotInitialized = -32002;

	[Fact]
	public async Task UnauthenticatedCommand_BeforeInitialize_IsRejectedAndClosesConnection()
	{
		AutomationRegistry registry = CreateRegistry();
		await using ServerHost host = StartServer( registry, "unauth" );
		await using AutomationPipeClient client = await AutomationPipeClient.ConnectAsync( host.Options.PipeName );

		JsonObject reply = await client.RequestAsync( "ping" );

		AutomationTestKit.AssertRpcError( reply, RpcNotInitialized );
		Assert.Contains( "initialize", reply[ "error" ]![ "message" ]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase );
		await Assert.ThrowsAnyAsync<IOException>( () => client.ReadAsync( timeoutMs: 2000 ) );
	}

	[Fact]
	public async Task Initialize_WithWrongToken_IsRejectedAndClosesConnection()
	{
		AutomationRegistry registry = CreateRegistry();
		await using ServerHost host = StartServer( registry, "badtok" );

		await using( AutomationPipeClient badClient = await AutomationPipeClient.ConnectAsync( host.Options.PipeName ) ) {
			JsonObject reply = await badClient.InitializeAsync( "wrong-token-0000", "bad-client" );

			AutomationTestKit.AssertRpcError( reply, RpcUnauthorized );
			Assert.Contains( "invalid token", reply[ "error" ]![ "message" ]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase );
			await Assert.ThrowsAnyAsync<IOException>( () => badClient.ReadAsync( timeoutMs: 2000 ) );
		}

		await using AutomationPipeClient goodClient = await AutomationPipeClient.ConnectAsync( host.Options.PipeName );
		JsonObject okInit = await goodClient.InitializeAsync( host.Options.Token, "good-client" );
		Assert.Equal( AutomationBridgeServer.ProtocolVersion, okInit[ "result" ]![ "protocolVersion" ]!.GetValue<string>() );
		await AutomationTestKit.AssertPongAsync( goodClient );
	}

	[Fact]
	public async Task ValidInitialize_ReturnsProtocolVersion_AndPingListAndDescribeSucceed()
	{
		AutomationRegistry registry = CreateRegistry();
		await using BridgeSession session = await AutomationPipeClient.StartSessionAsync(
			registry, "valid", "smoke-client", useTempDiscoveryDir: true );

		JsonObject initResult = session.InitResponse[ "result" ]!.AsObject();
		Assert.Equal( AutomationBridgeServer.ProtocolVersion, initResult[ "protocolVersion" ]!.GetValue<string>() );
		Assert.Equal( "HackPDM", initResult[ "product" ]!.GetValue<string>() );
		Assert.Equal( Environment.ProcessId, initResult[ "pid" ]!.GetValue<int>() );
		Assert.Equal( registry.Count, initResult[ "commandCount" ]!.GetValue<int>() );

		JsonObject pingReply = await session.Client.RequestAsync( "ping" );
		JsonObject pingResult = pingReply[ "result" ]!.AsObject();
		Assert.True( pingResult[ "pong" ]!.GetValue<bool>() );
		Assert.True( DateTimeOffset.TryParse( pingResult[ "time" ]!.GetValue<string>(), out DateTimeOffset _ ) );

		JsonObject listReply = await session.Client.RequestAsync(
			"commands.list", new JsonObject { [ "category" ] = "automation" } );
		JsonArray commands = listReply[ "result" ]![ "commands" ]!.AsArray();
		Assert.Contains( commands, static c => c?[ "name" ]?.GetValue<string>() == "automation.describe" );
		Assert.Contains( commands, static c => c?[ "name" ]?.GetValue<string>() == "automation.list" );

		// AutomationBridgeServer routes ping and commands.list directly; client summary is invoked via automation.describe.
		JsonObject describeReply = await session.Client.InvokeAsync( "automation.describe" );
		JsonObject describeResult = describeReply[ "result" ]!.AsObject();
		Assert.True( describeResult[ "ok" ]!.GetValue<bool>() );

		JsonObject describeValue = describeResult[ "value" ]!.AsObject();
		Assert.Equal( "HackPDM", describeValue[ "product" ]!.GetValue<string>() );
		Assert.Equal( AutomationBridgeServer.ProtocolVersion, describeValue[ "protocolVersion" ]!.GetValue<string>() );
		Assert.Equal( Environment.ProcessId, describeValue[ "processId" ]!.GetValue<int>() );
		Assert.Equal( registry.Count, describeValue[ "commandCount" ]!.GetValue<int>() );
	}

	[Fact]
	public async Task DiscoveryMetadata_CreatedWhileRunning_AndCleanedUpOnDispose()
	{
		AutomationRegistry registry = CreateRegistry();
		using TempDir discoveryDir = new( "disc" );
		AutomationOptions options = AutomationPipeClient.CreateOptions( "disc" );
		AutomationBridgeServer server = new( registry, options, discoveryDir.Path );

		string expectedFileName = $"bridge-{Environment.ProcessId}.json";
		Assert.Equal( Path.Combine( discoveryDir.Path, expectedFileName ), server.DiscoveryFile );
		Assert.False( File.Exists( server.DiscoveryFile ) );

		server.Start();
		try {
			Assert.True( File.Exists( server.DiscoveryFile ) );
			string json = await File.ReadAllTextAsync( server.DiscoveryFile );
			JsonObject metadata = JsonNode.Parse( json )!.AsObject();

			Assert.Equal( "hackpdm-automation", metadata[ "protocol" ]!.GetValue<string>() );
			Assert.Equal( AutomationBridgeServer.ProtocolVersion, metadata[ "protocolVersion" ]!.GetValue<string>() );
			Assert.Equal( Environment.ProcessId, metadata[ "pid" ]!.GetValue<int>() );
			Assert.Equal( options.PipeName, metadata[ "pipeName" ]!.GetValue<string>() );
			Assert.Equal( options.Token, metadata[ "token" ]!.GetValue<string>() );
			Assert.Equal( "ndjson", metadata[ "framing" ]!.GetValue<string>() );

			if( OperatingSystem.IsWindows() ) {
				Assert.Equal( $@"\\.\pipe\{options.PipeName}", metadata[ "windowsPipePath" ]!.GetValue<string>() );
				Assert.Null( metadata[ "unixSocketPath" ] );
			} else {
				string expectedSocket = Path.Combine( Path.GetTempPath(), $"CoreFxPipe_{options.PipeName}" );
				Assert.Equal( expectedSocket, metadata[ "unixSocketPath" ]!.GetValue<string>() );
				Assert.Null( metadata[ "windowsPipePath" ] );
			}

			await using AutomationPipeClient client = await AutomationPipeClient.ConnectAsync(
				metadata[ "pipeName" ]!.GetValue<string>() );
			JsonObject initReply = await client.InitializeAsync( metadata[ "token" ]!.GetValue<string>(), "discovery-client" );
			Assert.Equal( AutomationBridgeServer.ProtocolVersion, initReply[ "result" ]![ "protocolVersion" ]!.GetValue<string>() );
			await AutomationTestKit.AssertPongAsync( client );
		} finally {
			await server.DisposeAsync();
		}

		Assert.True( Directory.Exists( discoveryDir.Path ) );
		Assert.False( File.Exists( server.DiscoveryFile ) );
	}

	[Fact]
	public async Task Policy_ReadOnly_AllowsReadOnlyAndDeniesMutatingAndDestructive()
	{
		PolicyCounters counters = new();
		AutomationPolicy policy = new() { ReadOnly = true, AllowDestructive = true };
		AutomationRegistry registry = CreatePolicyRegistry( policy, counters );
		await using BridgeSession session = await AutomationPipeClient.StartSessionAsync(
			registry, "ro", useTempDiscoveryDir: true );

		JsonObject readReply = await session.Client.InvokeAsync( "test.read" );
		AssertInvokeOk( readReply, "read-ok" );
		Assert.Equal( 1, counters.Read );

		JsonObject mutateReply = await session.Client.InvokeAsync( "test.mutate" );
		AutomationTestKit.AssertInvokeError( mutateReply, AutomationErrorCodes.Disabled );
		Assert.Equal( 0, counters.Mutate );

		JsonObject destroyReply = await session.Client.InvokeAsync( "test.destroy" );
		AutomationTestKit.AssertInvokeError( destroyReply, AutomationErrorCodes.Disabled );
		Assert.Equal( 0, counters.Destroy );
	}

	[Fact]
	public async Task Policy_Denied_BlocksExactAndWildcardCommands()
	{
		PolicyCounters counters = new();
		AutomationPolicy policy = new()
		{
			ReadOnly = false,
			AllowDestructive = true,
			Denied = new HashSet<string>( [ "test.mutate", "secret.*" ], StringComparer.OrdinalIgnoreCase ),
		};
		AutomationRegistry registry = CreatePolicyRegistry( policy, counters );
		await using BridgeSession session = await AutomationPipeClient.StartSessionAsync(
			registry, "deny", useTempDiscoveryDir: true );

		JsonObject readReply = await session.Client.InvokeAsync( "test.read" );
		AssertInvokeOk( readReply, "read-ok" );
		Assert.Equal( 1, counters.Read );

		JsonObject blockedExact = await session.Client.InvokeAsync( "test.mutate" );
		AutomationTestKit.AssertInvokeError( blockedExact, AutomationErrorCodes.Disabled );
		Assert.Equal( 0, counters.Mutate );

		JsonObject blockedWildcard = await session.Client.InvokeAsync( "secret.inspect" );
		AutomationTestKit.AssertInvokeError( blockedWildcard, AutomationErrorCodes.Disabled );
		Assert.Equal( 0, counters.Secret );
	}

	[Fact]
	public async Task Policy_AllowDestructive_GatesDestructiveCommandsCleanly()
	{
		PolicyCounters disabledCounters = new();
		AutomationPolicy disallowPolicy = new() { ReadOnly = false, AllowDestructive = false };
		AutomationRegistry disallowRegistry = CreatePolicyRegistry( disallowPolicy, disabledCounters );
		await using( BridgeSession blockedSession = await AutomationPipeClient.StartSessionAsync(
			disallowRegistry, "nodest", useTempDiscoveryDir: true ) ) {
			AssertInvokeOk( await blockedSession.Client.InvokeAsync( "test.read" ), "read-ok" );
			AssertInvokeOk( await blockedSession.Client.InvokeAsync( "test.mutate" ), "mutate-ok" );

			JsonObject blockedDestroy = await blockedSession.Client.InvokeAsync( "test.destroy" );
			AutomationTestKit.AssertInvokeError( blockedDestroy, AutomationErrorCodes.Disabled );
			Assert.Equal( 0, disabledCounters.Destroy );
		}

		PolicyCounters allowedCounters = new();
		AutomationPolicy allowPolicy = new() { ReadOnly = false, AllowDestructive = true };
		AutomationRegistry allowRegistry = CreatePolicyRegistry( allowPolicy, allowedCounters );
		await using BridgeSession allowedSession = await AutomationPipeClient.StartSessionAsync(
			allowRegistry, "allowdest", useTempDiscoveryDir: true );

		JsonObject allowedDestroy = await allowedSession.Client.InvokeAsync( "test.destroy" );
		AssertInvokeOk( allowedDestroy, "destroy-ok" );
		Assert.Equal( 1, allowedCounters.Destroy );
	}

	[Fact]
	public async Task UnknownCommand_ReturnsMethodNotFound_WithoutBreakingSubsequentRequests()
	{
		AutomationRegistry registry = CreateRegistry();
		await using BridgeSession session = await AutomationPipeClient.StartSessionAsync(
			registry, "unknown", useTempDiscoveryDir: true );

		JsonObject rpcReply = await session.Client.RequestAsync( "commands.does_not_exist" );
		AutomationTestKit.AssertRpcError( rpcReply, RpcMethodNotFound );
		Assert.Contains( "method not found", rpcReply[ "error" ]![ "message" ]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase );

		JsonObject invokeReply = await session.Client.InvokeAsync( "unknown.command" );
		AutomationTestKit.AssertInvokeError( invokeReply, AutomationErrorCodes.UnknownCommand );

		await AutomationTestKit.AssertPongAsync( session.Client );

		JsonObject listReply = await session.Client.RequestAsync( "commands.list" );
		Assert.True( listReply[ "result" ]![ "commands" ]!.AsArray().Count > 0 );
	}

	[Fact]
	public void Policy_InnerTarget_ReadOnly_RefusesMutatingAndSavePath_AllowsReadOnly()
	{
		AutomationPolicy policy = new() { ReadOnly = true, AllowDestructive = true };

		Assert.Null( policy.Refusal( "ui.screenshot", isReadOnly: true ) );
		Assert.NotNull( policy.Refusal( "ui.screenshot.save_path", isReadOnly: false ) );
		Assert.NotNull( policy.RefusalForVmMember( "vm.invoke", "HackFileManagerViewModel", "GetLatestSelected" ) );

		AutomationException ex = Assert.Throws<AutomationException>( () =>
			policy.ThrowIfRefused( "ui.screenshot.save_path", isReadOnly: false, isDestructive: false, "ui.screenshot" ) );
		Assert.Equal( AutomationErrorCodes.Disabled, ex.Code );
	}

	[Theory]
	[InlineData( "PermanentDeleteSelected", true )]
	[InlineData( "LogicalDeleteSelected", true )]
	[InlineData( "LogicalDeleteDirectory", true )]
	[InlineData( "LocalDeleteSelected", true )]
	[InlineData( "LocalDeleteDirectory", true )]
	[InlineData( "UndoCheckoutSelected", true )]
	[InlineData( "UndoCheckoutDirectory", true )]
	[InlineData( "DownloadHistoryOverwrite", true )]
	[InlineData( "OpenHistoryOverwrite", true )]
	[InlineData( "ClearSavedDownload", true )]
	[InlineData( "DeleteProperties", true )]
	[InlineData( "RevertLocalChanges", true )]
	[InlineData( "ResetAll", true )]
	[InlineData( "Destroy", true )]
	[InlineData( "InstallUpdate", true )]
	[InlineData( "Logout", true )]
	[InlineData( "Sign Out", true )]
	[InlineData( "UploadPreviewImage", true )]
	[InlineData( "MoveHistoryToWorking", true )]
	[InlineData( "GetLatestSelected", false )]
	[InlineData( "CheckoutSelected", false )]
	[InlineData( "CommitSelected", false )]
	[InlineData( "RestoreDirectory", false )]
	[InlineData( "SortEntriesAsync", false )]
	[InlineData( "Deleted on Server", false )]
	[InlineData( "Show deleted/inactive files", false )]
	public void Policy_InnerTarget_AllowDestructiveFalse_ClassifiesAndRefusesDestructiveTargets(
		string member, bool expectedDestructive )
	{
		Assert.Equal( expectedDestructive, AutomationPolicy.IsDestructiveTarget( member ) );

		AutomationPolicy policy = new() { ReadOnly = false, AllowDestructive = false };
		string? refusal = policy.RefusalForVmMember( "file_manager.action", "HackFileManager", member );
		if( expectedDestructive ) {
			Assert.NotNull( refusal );
			AutomationException ex = Assert.Throws<AutomationException>( () =>
				policy.ThrowIfVmMemberRefused( "vm.invoke", "HackFileManagerViewModel#2", member ) );
			Assert.Equal( AutomationErrorCodes.Disabled, ex.Code );
		} else {
			Assert.Null( refusal );
		}
	}

	[Fact]
	public void Policy_InnerTarget_AutoAcceptDialogs_RefusedWhenDisallowedOrDenied()
	{
		Assert.True( AutomationPolicy.IsAutoAcceptDialogs( AutomationArgs.From( new { dialogs = "auto_accept" } ) ) );
		Assert.True( AutomationPolicy.IsAutoAcceptDialogs( AutomationArgs.From( new { dialogs = "AUTO_ACCEPT" } ) ) );
		Assert.False( AutomationPolicy.IsAutoAcceptDialogs( AutomationArgs.From( new { dialogs = "auto_ok" } ) ) );
		Assert.False( AutomationPolicy.IsAutoAcceptDialogs( AutomationArgs.Empty ) );

		AutomationPolicy noDestructive = new() { ReadOnly = false, AllowDestructive = false };
		Assert.NotNull( noDestructive.RefusalForVmMember(
			"file_manager.action", "HackFileManagerViewModel", "GetLatestSelected", isAutoAccept: true ) );
		Assert.NotNull( noDestructive.Refusal( "ui.act.invoke", isReadOnly: false, isDestructive: true, "dialogs.auto_accept" ) );

		AutomationPolicy deniedDialogMode = new()
		{
			ReadOnly = false,
			AllowDestructive = true,
			Denied = new HashSet<string>( [ "dialogs.auto_accept" ], StringComparer.OrdinalIgnoreCase ),
		};
		Assert.NotNull( deniedDialogMode.RefusalForVmMember(
			"vm.invoke", "HackFileManagerViewModel", "GetLatestSelected", isAutoAccept: true ) );
		Assert.Null( deniedDialogMode.RefusalForVmMember(
			"vm.invoke", "HackFileManagerViewModel", "GetLatestSelected", isAutoAccept: false ) );
	}

	[Fact]
	public void Policy_InnerTarget_DeniedWildcards_MatchVmAndActionPatterns()
	{
		AutomationPolicy vmWildcard = new()
		{
			Denied = new HashSet<string>( [ "HackFileManagerViewModel.*", "ui.screenshot.*" ], StringComparer.OrdinalIgnoreCase ),
		};
		Assert.NotNull( vmWildcard.RefusalForVmMember( "vm.invoke", "HackFileManager", "GetLatestSelected" ) );
		Assert.NotNull( vmWildcard.RefusalForVmMember( "vm.invoke", "HackFileManagerViewModel#2", "CheckoutSelected" ) );
		Assert.NotNull( vmWildcard.RefusalForVmMember( "file_manager.action", "HackFileManagerViewModel", "GetLatestSelected" ) );
		Assert.Null( vmWildcard.RefusalForVmMember( "vm.invoke", "SearchOdooViewModel", "SearchCommand" ) );
		Assert.NotNull( vmWildcard.Refusal( "ui.screenshot.save_path", isReadOnly: false, isDestructive: false, "ui.screenshot" ) );

		AutomationPolicy memberWildcard = new()
		{
			Denied = new HashSet<string>( [ "HackFileManagerViewModel.*Delete*", "file_manager.action.GetLatestSelected" ], StringComparer.OrdinalIgnoreCase ),
		};
		Assert.NotNull( memberWildcard.RefusalForVmMember( "vm.invoke", "HackFileManager", "PermanentDeleteSelectedCommand" ) );
		Assert.NotNull( memberWildcard.RefusalForVmMember( "file_manager.action", "HackFileManagerViewModel", "GetLatestSelected" ) );
		Assert.Null( memberWildcard.RefusalForVmMember( "vm.invoke", "HackFileManagerViewModel", "GetLatestSelected" ) );
	}

	[Fact]
	public void Policy_InnerTarget_InvalidArguments_ThrowFailFast()
	{
		AutomationPolicy policy = AutomationPolicy.Default;
		Assert.Throws<ArgumentNullException>( () => policy.Refusal( ( AutomationCommandInfo )null! ) );
		Assert.Throws<ArgumentNullException>( () => AutomationPolicy.IsAutoAcceptDialogs( null! ) );
		Assert.Throws<ArgumentException>( () => policy.Refusal( "" ) );
		Assert.Throws<ArgumentException>( () => policy.RefusalForVmMember( "", "vm", "cmd" ) );
		Assert.Throws<ArgumentException>( () => policy.RefusalForVmMember( "vm.invoke", "", "cmd" ) );
		Assert.Throws<ArgumentException>( () => policy.RefusalForVmMember( "vm.invoke", "vm", " " ) );
	}

	[Fact]
	public async Task Policy_InnerTarget_BridgeSession_BlocksDestructiveAndWildcardSubTargets()
	{
		AutomationPolicy policy = new()
		{
			ReadOnly = false,
			AllowDestructive = false,
			Denied = new HashSet<string>( [ "SearchOdooViewModel.*Reset*" ], StringComparer.OrdinalIgnoreCase ),
		};
		AutomationRegistry registry = new() { Policy = policy };
		registry.Register(
			"dispatch.vm", "Dispatch VM member", "Simulates vm.invoke inner-target policy enforcement.", null,
			AutomationHints.None,
			( a, ctx ) => {
				string vm = a.RequiredString( "vm" );
				string member = a.RequiredString( "member" );
				ctx.Registry.Policy.ThrowIfVmMemberRefused(
					"vm.invoke", vm, member, AutomationPolicy.IsAutoAcceptDialogs( a ) );
				return new { status = $"{vm}.{member}" };
			} );

		await using BridgeSession session = await AutomationPipeClient.StartSessionAsync(
			registry, "inner", useTempDiscoveryDir: true );

		JsonObject allowed = await session.Client.InvokeAsync(
			"dispatch.vm", new JsonObject { [ "vm" ] = "HackFileManager", [ "member" ] = "GetLatestSelected" } );
		AssertInvokeOk( allowed, "HackFileManager.GetLatestSelected" );

		JsonObject blockedDelete = await session.Client.InvokeAsync(
			"dispatch.vm", new JsonObject { [ "vm" ] = "HackFileManager", [ "member" ] = "PermanentDeleteSelected" } );
		AutomationTestKit.AssertInvokeError( blockedDelete, AutomationErrorCodes.Disabled );

		JsonObject blockedOverwrite = await session.Client.InvokeAsync(
			"dispatch.vm", new JsonObject { [ "vm" ] = "HackFileManager", [ "member" ] = "DownloadHistoryOverwrite" } );
		AutomationTestKit.AssertInvokeError( blockedOverwrite, AutomationErrorCodes.Disabled );

		JsonObject blockedAutoAccept = await session.Client.InvokeAsync(
			"dispatch.vm",
			new JsonObject { [ "vm" ] = "HackFileManager", [ "member" ] = "GetLatestSelected", [ "dialogs" ] = "auto_accept" } );
		AutomationTestKit.AssertInvokeError( blockedAutoAccept, AutomationErrorCodes.Disabled );

		JsonObject blockedWildcard = await session.Client.InvokeAsync(
			"dispatch.vm", new JsonObject { [ "vm" ] = "SearchOdoo", [ "member" ] = "ResetProperties" } );
		AutomationTestKit.AssertInvokeError( blockedWildcard, AutomationErrorCodes.Disabled );
	}

	private static AutomationRegistry CreateRegistry()
	{
		return new() {
			IsLoggedIn = static () => false,
		};
	}

	private static AutomationRegistry CreatePolicyRegistry( AutomationPolicy policy, PolicyCounters counters )
	{
		AutomationRegistry registry = new() { Policy = policy };
		registry.Register(
			"test.read", "Test read", "Read-only test command.", null,
			AutomationHints.ReadOnly | AutomationHints.Idempotent,
			( _, _ ) => new { status = "read-ok", count = counters.RecordRead() } );
		registry.Register(
			"test.mutate", "Test mutate", "Mutating non-destructive test command.", null,
			AutomationHints.None,
			( _, _ ) => new { status = "mutate-ok", count = counters.RecordMutate() } );
		registry.Register(
			"test.destroy", "Test destroy", "Destructive test command.", null,
			AutomationHints.Destructive,
			( _, _ ) => new { status = "destroy-ok", count = counters.RecordDestroy() } );
		registry.Register(
			"secret.inspect", "Secret inspect", "Wildcard-denied test command.", null,
			AutomationHints.ReadOnly,
			( _, _ ) => new { status = "secret-ok", count = counters.RecordSecret() } );
		return registry;
	}

	private static ServerHost StartServer( AutomationRegistry registry, string prefix )
	{
		AutomationOptions options = AutomationPipeClient.CreateOptions( prefix );
		TempDir discoveryDir = new( "disc" );
		AutomationBridgeServer server = new( registry, options, discoveryDir.Path );
		server.Start();
		return new ServerHost( server, options, discoveryDir );
	}

	private static void AssertInvokeOk( JsonObject reply, string expectedStatus )
	{
		JsonObject result = reply[ "result" ]!.AsObject();
		Assert.True( result[ "ok" ]!.GetValue<bool>() );
		Assert.Equal( expectedStatus, result[ "value" ]![ "status" ]!.GetValue<string>() );
	}

	private sealed class ServerHost(
		AutomationBridgeServer server, AutomationOptions options, TempDir discoveryDir ) : IAsyncDisposable
	{
		public AutomationOptions Options { get; } = options;
		private readonly AutomationBridgeServer _server = server;
		private readonly TempDir _discoveryDir = discoveryDir;

		public async ValueTask DisposeAsync()
		{
			await this._server.DisposeAsync();
			this._discoveryDir.Dispose();
		}
	}

	private sealed class PolicyCounters
	{
		private int _read;
		private int _mutate;
		private int _destroy;
		private int _secret;

		public int Read => Volatile.Read( ref this._read );
		public int Mutate => Volatile.Read( ref this._mutate );
		public int Destroy => Volatile.Read( ref this._destroy );
		public int Secret => Volatile.Read( ref this._secret );

		public int RecordRead()
		{
			return Interlocked.Increment( ref this._read );
		}

		public int RecordMutate()
		{
			return Interlocked.Increment( ref this._mutate );
		}

		public int RecordDestroy()
		{
			return Interlocked.Increment( ref this._destroy );
		}

		public int RecordSecret()
		{
			return Interlocked.Increment( ref this._secret );
		}
	}
}