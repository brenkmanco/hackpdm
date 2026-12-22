using System.IO.Pipes;

using HackPDM.Core.Automation;

namespace HackPDM.Tests.Operations;

public sealed class AutomationBridgeSmokeTests
{
	private const int RpcParseError = -32700;
	private const int RpcInvalidRequest = -32600;
	private const int RpcMethodNotFound = -32601;
	private const int RpcUnauthorized = -32001;
	private const int RpcNotInitialized = -32002;
	private const int RpcTooManyRequests = -32003;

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

	[Fact]
	public async Task CancelRequest_ViaSendCancelAsync_CancelsInFlightRequestAndReplies()
	{
		FakeWorkflowService workflow = new( waitOnGate: true );
		AutomationRegistry registry = AutomationTestKit.CreateCoreRegistry(
			new CoreAutomationServices { Workflow = () => workflow } );
		await using BridgeSession session = await AutomationPipeClient.StartSessionAsync(
			registry, "cancelreq", useTempDiscoveryDir: true );

		await session.Client.SendInvokeAsync(
			10,
			"pdm.get_latest",
			new JsonObject { [ "entry_ids" ] = new JsonArray( 1 ) } );
		await workflow.Entered.Task.Wait5s();

		await session.Client.SendCancelAsync( 10, cancelId: 11 );
		Dictionary<int, JsonObject> replies = await session.Client.ReadRepliesAsync( 10, 11 );

		Assert.True( replies[ 11 ][ "result" ]![ "cancelled" ]!.GetValue<bool>() );
		AutomationTestKit.AssertInvokeError( replies[ 10 ], AutomationErrorCodes.Cancelled );

		await session.Client.SendCancelAsync( 999, cancelId: 12 );
		Dictionary<int, JsonObject> miss = await session.Client.ReadRepliesAsync( 12 );
		Assert.False( miss[ 12 ][ "result" ]![ "cancelled" ]!.GetValue<bool>() );
		await AutomationTestKit.AssertPongAsync( session.Client );
	}

	[Fact]
	public async Task CancelRequest_ViaNotificationFrame_CancelsInFlightRequest()
	{
		FakeWorkflowService workflow = new( waitOnGate: true );
		AutomationRegistry registry = AutomationTestKit.CreateCoreRegistry(
			new CoreAutomationServices { Workflow = () => workflow } );
		await using BridgeSession session = await AutomationPipeClient.StartSessionAsync(
			registry, "cancelnotif", useTempDiscoveryDir: true );

		await session.Client.SendInvokeAsync(
			20,
			"pdm.get_latest",
			new JsonObject { [ "entry_ids" ] = new JsonArray( 1 ) } );
		await workflow.Entered.Task.Wait5s();

		await session.Client.SendCancelAsync( 20 );
		Dictionary<int, JsonObject> replies = await session.Client.ReadRepliesAsync( 20 );
		AutomationTestKit.AssertInvokeError( replies[ 20 ], AutomationErrorCodes.Cancelled );
		await AutomationTestKit.AssertPongAsync( session.Client );
	}

	[Fact]
	public async Task EventHub_PublishBoundedSinceSubscribeAndWait_BehaveCleanly()
	{
		AutomationEventHub hub = new( capacity: 3 );
		List<long> seen = [];
		using IDisposable throwingSub = hub.Subscribe( static _ => throw new InvalidOperationException( "boom" ) );
		using IDisposable sub = hub.Subscribe( e => seen.Add( e.Sequence ) );

		for( int i = 1; i <= 5; i++ ) {
			hub.Publish( i % 2 == 0 ? "status.log" : "dialog.opened", new { index = i }, callId: $"c{i}" );
		}

		Assert.Equal( 5, hub.LastSequence );
		Assert.Equal( [ 1, 2, 3, 4, 5 ], seen );

		IReadOnlyList<AutomationEvent> recent = hub.Since( 0, max: 10 );
		Assert.Equal( [ 3, 4, 5 ], recent.Select( static e => e.Sequence ).ToArray() );

		IReadOnlyList<AutomationEvent> statusOnly = hub.Since( 2, max: 1, kindPrefix: "STATUS." );
		Assert.Single( statusOnly );
		Assert.Equal( 4, statusOnly[ 0 ].Sequence );

		JsonObject eventJson = statusOnly[ 0 ].ToJson();
		Assert.Equal( 4, eventJson[ "seq" ]!.GetValue<long>() );
		Assert.Equal( "status.log", eventJson[ "kind" ]!.GetValue<string>() );
		Assert.Equal( "c4", eventJson[ "callId" ]!.GetValue<string>() );

		sub.Dispose();
		throwingSub.Dispose();

		AutomationEvent? existing = await hub.WaitForAsync(
			2, static e => e.Kind == "dialog.opened", TimeSpan.FromSeconds( 1 ) );
		Assert.NotNull( existing );
		Assert.Equal( 3, existing.Sequence );

		Task<AutomationEvent?> waiter = hub.WaitForAsync(
			5, static e => e.Kind == "operation.completed", TimeSpan.FromSeconds( 2 ) );
		AutomationEvent sixth = hub.Publish( "operation.completed", new { ok = true } );
		AutomationEvent? awaited = await waiter.Wait5s();
		Assert.NotNull( awaited );
		Assert.Equal( sixth.Sequence, awaited.Sequence );
		Assert.Equal( [ 1, 2, 3, 4, 5 ], seen );

		AutomationEvent? timedOut = await hub.WaitForAsync(
			hub.LastSequence, static _ => true, TimeSpan.FromMilliseconds( 30 ) );
		Assert.Null( timedOut );

		using CancellationTokenSource cts = new();
		cts.Cancel();
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () =>
			hub.WaitForAsync( hub.LastSequence, static _ => true, TimeSpan.FromSeconds( 5 ), cts.Token ) );
	}

	[Fact]
	public async Task DialogScope_NestedAsyncFlowAndAutoAnswerModes_BehaveCorrectly()
	{
		Assert.Null( AutomationDialogScope.ActiveMode );
		Assert.True( AutomationDialogScope.TryParseMode( "auto_accept", out AutomationDialogMode parsedAccept ) );
		Assert.Equal( AutomationDialogMode.AutoAccept, parsedAccept );
		Assert.False( AutomationDialogScope.TryParseMode( "unknown_mode", out _ ) );

		List<CapturedDialog> outerCaptured = [];
		using( AutomationDialogScope.Begin( AutomationDialogMode.AutoOk, outerCaptured ) ) {
			Assert.Equal( AutomationDialogMode.AutoOk, AutomationDialogScope.ActiveMode );
			await Task.Run( () => {
				Assert.True( AutomationDialogScope.TryAutoAnswer( "Saved", "Notice", MessageBoxButtons.OK, out DialogResult okAnswer ) );
				Assert.Equal( DialogResult.OK, okAnswer );
				Assert.False( AutomationDialogScope.TryAutoAnswer( "Continue?", "Confirm", MessageBoxButtons.YesNo, out DialogResult noAuto ) );
				Assert.Equal( DialogResult.None, noAuto );
			} );

			List<CapturedDialog> innerCaptured = [];
			using( AutomationDialogScope.Begin( AutomationDialogMode.AutoAccept, innerCaptured ) ) {
				Assert.Equal( AutomationDialogMode.AutoAccept, AutomationDialogScope.ActiveMode );
				Assert.True( AutomationDialogScope.TryAutoAnswer( "Delete?", "Confirm", MessageBoxButtons.YesNoCancel, out DialogResult yes ) );
				Assert.Equal( DialogResult.Yes, yes );
				Assert.True( AutomationDialogScope.TryAutoAnswer( "Retry?", "Retry", MessageBoxButtons.AbortRetryIgnore, out DialogResult retry ) );
				Assert.Equal( DialogResult.Retry, retry );
				Assert.True( AutomationDialogScope.TryAutoAnswer( "Proceed?", "Warn", MessageBoxButtons.CancelTryContinue, out DialogResult cont ) );
				Assert.Equal( DialogResult.Continue, cont );
			}
			Assert.Equal( 3, innerCaptured.Count );
			Assert.Equal( AutomationDialogMode.AutoOk, AutomationDialogScope.ActiveMode );

			List<CapturedDialog> declineCaptured = [];
			using( AutomationDialogScope.Begin( AutomationDialogMode.AutoDecline, declineCaptured ) ) {
				Assert.True( AutomationDialogScope.TryAutoAnswer( "Sure?", "Confirm", MessageBoxButtons.YesNo, out DialogResult no ) );
				Assert.Equal( DialogResult.No, no );
				Assert.True( AutomationDialogScope.TryAutoAnswer( "Abort?", "Error", MessageBoxButtons.AbortRetryIgnore, out DialogResult abort ) );
				Assert.Equal( DialogResult.Abort, abort );
				Assert.True( AutomationDialogScope.TryAutoAnswer( "Cancel?", "Retry", MessageBoxButtons.RetryCancel, out DialogResult cancel ) );
				Assert.Equal( DialogResult.Cancel, cancel );
			}
			Assert.Equal( 3, declineCaptured.Count );

			List<CapturedDialog> showCaptured = [];
			using( AutomationDialogScope.Begin( AutomationDialogMode.Show, showCaptured ) ) {
				Assert.False( AutomationDialogScope.TryAutoAnswer( "Info", "Notice", MessageBoxButtons.OK, out _ ) );
			}
			Assert.Single( showCaptured );
			Assert.Null( showCaptured[ 0 ].AutoAnswer );
		}

		Assert.Null( AutomationDialogScope.ActiveMode );
		Assert.Equal( 2, outerCaptured.Count );
		Assert.Equal( DialogResult.OK, outerCaptured[ 0 ].AutoAnswer );
		Assert.Null( outerCaptured[ 1 ].AutoAnswer );
	}

	[Fact]
	public async Task Framing_ExceedingMaxLineBytesWithoutNewline_RejectsAndClosesConnection()
	{
		AutomationRegistry registry = CreateRegistry();
		AutomationOptions options = AutomationPipeClient.CreateOptions( "maxline" );
		using TempDir discoveryDir = new( "disc" );
		await using AutomationBridgeServer server = new(
			registry, options, discoveryDir.Path, maxLineBytes: 256 );
		server.Start();

		await using NamedPipeClientStream rawPipe = new(
			".", options.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly );
		await rawPipe.ConnectAsync( 5000 );

		byte[] initBytes = Encoding.UTF8.GetBytes(
			new JsonObject
			{
				[ "jsonrpc" ] = "2.0",
				[ "id" ] = 1,
				[ "method" ] = "initialize",
				[ "params" ] = new JsonObject { [ "token" ] = options.Token },
			}.ToJsonString() + "\n" );
		await rawPipe.WriteAsync( initBytes );
		await rawPipe.FlushAsync();

		using StreamReader reader = new( rawPipe, Encoding.UTF8, false, 1024, leaveOpen: true );
		string? initLine = await reader.ReadLineAsync().Wait5s();
		Assert.NotNull( initLine );
		Assert.NotNull( JsonNode.Parse( initLine )![ "result" ] );

		byte[] oversizedWithoutNewline = new byte[ 400 ];
		Array.Fill( oversizedWithoutNewline, (byte)'a' );
		await rawPipe.WriteAsync( oversizedWithoutNewline );
		await rawPipe.FlushAsync();

		string? errorLine = await reader.ReadLineAsync().Wait5s();
		Assert.NotNull( errorLine );
		JsonObject errorReply = JsonNode.Parse( errorLine )!.AsObject();
		AutomationTestKit.AssertRpcError( errorReply, RpcInvalidRequest );
		Assert.Contains( "too large", errorReply[ "error" ]![ "message" ]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase );

		string? eof = await reader.ReadLineAsync().Wait5s();
		Assert.Null( eof );
	}

	[Fact]
	public async Task Unauthenticated_InvalidFrames_ReturnErrorAndCloseConnection()
	{
		AutomationRegistry registry = CreateRegistry();
		await using ServerHost host = StartServer( registry, "badframe" );

		await using( AutomationPipeClient parseFail = await AutomationPipeClient.ConnectAsync( host.Options.PipeName ) ) {
			JsonObject reply = await parseFail.SendRawAndReadAsync( "{not valid json" );
			AutomationTestKit.AssertRpcError( reply, RpcParseError );
			await Assert.ThrowsAnyAsync<IOException>( () => parseFail.ReadAsync( timeoutMs: 2000 ) );
		}

		await using( AutomationPipeClient nonObject = await AutomationPipeClient.ConnectAsync( host.Options.PipeName ) ) {
			JsonObject reply = await nonObject.SendRawAndReadAsync( "[1, 2, 3]" );
			AutomationTestKit.AssertRpcError( reply, RpcInvalidRequest );
			await Assert.ThrowsAnyAsync<IOException>( () => nonObject.ReadAsync( timeoutMs: 2000 ) );
		}

		await using AutomationPipeClient healthy = await AutomationPipeClient.ConnectAsync( host.Options.PipeName );
		await healthy.InitializeAsync( host.Options.Token, "healthy" );
		await AutomationTestKit.AssertPongAsync( healthy );
	}

	[Fact]
	public async Task Unauthenticated_HandshakeTimeout_ClosesIdleConnection()
	{
		AutomationRegistry registry = CreateRegistry();
		AutomationOptions options = AutomationPipeClient.CreateOptions( "hstimeout" );
		using TempDir discoveryDir = new( "disc" );
		await using AutomationBridgeServer server = new(
			registry, options, discoveryDir.Path, handshakeTimeout: TimeSpan.FromMilliseconds( 150 ) );
		server.Start();

		await using( AutomationPipeClient idle = await AutomationPipeClient.ConnectAsync( options.PipeName ) ) {
			JsonObject timeoutError = await idle.ReadAsync( timeoutMs: 3000 );
			AutomationTestKit.AssertRpcError( timeoutError, RpcUnauthorized );
			Assert.Contains( "timed out", timeoutError[ "error" ]![ "message" ]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase );
			await Assert.ThrowsAnyAsync<IOException>( () => idle.ReadAsync( timeoutMs: 2000 ) );
		}

		await TestKit.WaitUntilAsync( () => server.ActiveConnections == 0 );

		await using AutomationPipeClient authClient = await AutomationPipeClient.ConnectAsync( options.PipeName );
		await authClient.InitializeAsync( options.Token, "timely" );
		await Task.Delay( 250 );
		await AutomationTestKit.AssertPongAsync( authClient );
	}

	[Fact]
	public async Task Concurrency_ActiveConnectionsAndRequestHandlers_AreCleanlyCapped()
	{
		TaskCompletionSource gate = TestKit.Tcs();
		int entered = 0;
		TaskCompletionSource twoEntered = TestKit.Tcs();

		AutomationRegistry registry = CreateRegistry();
		registry.Register(
			"test.slow", "Slow command", "Waits on test gate.", null, AutomationHints.ReadOnly,
			async ( _, _, ct ) => {
				if( Interlocked.Increment( ref entered ) == 2 ) {
					twoEntered.TrySetResult();
				}
				await gate.Task.WaitAsync( ct );
				return new { status = "slow-ok" };
			} );

		AutomationOptions options = AutomationPipeClient.CreateOptions( "caps" );
		using TempDir discoveryDir = new( "disc" );
		await using AutomationBridgeServer server = new(
			registry, options, discoveryDir.Path, maxConnections: 2, maxConcurrentRequests: 2 );
		server.Start();

		await using AutomationPipeClient client1 = await AutomationPipeClient.ConnectAsync( options.PipeName );
		await client1.InitializeAsync( options.Token, "c1" );

		AutomationPipeClient client2 = await AutomationPipeClient.ConnectAsync( options.PipeName );
		await client2.InitializeAsync( options.Token, "c2" );
		await TestKit.WaitUntilAsync( () => server.ActiveConnections == 2 );

		if( OperatingSystem.IsWindows() ) {
			await Assert.ThrowsAnyAsync<TimeoutException>( () =>
				AutomationPipeClient.ConnectAsync( options.PipeName, timeoutMs: 150 ) );
		} else {
			// On Unix, .NET NamedPipeServerStream shares a listening UDS whose kernel backlog accepts queued connects,
			// so verify the server still caps ActiveConnections at 2 and never runs the 3rd client's handshake while full.
			await using AutomationPipeClient queued = await AutomationPipeClient.ConnectAsync( options.PipeName, timeoutMs: 500 );
			Assert.Equal( 2, server.ActiveConnections );
			await queued.SendRequestAsync( 99, "initialize", new JsonObject { [ "token" ] = options.Token, [ "clientName" ] = "c-queued" } );
			await Assert.ThrowsAnyAsync<TimeoutException>( () => queued.ReadAsync( timeoutMs: 150 ) );
			Assert.Equal( 2, server.ActiveConnections );
		}

		await client1.SendInvokeAsync( 1, "test.slow" );
		await client1.SendInvokeAsync( 2, "test.slow" );
		await twoEntered.Task.Wait5s();

		await client1.SendInvokeAsync( 3, "test.slow" );
		Dictionary<int, JsonObject> rejected = await client1.ReadRepliesAsync( 3 );
		AutomationTestKit.AssertRpcError( rejected[ 3 ], RpcTooManyRequests );

		await client1.SendCancelAsync( 1, cancelId: 4 );
		Dictionary<int, JsonObject> cancelReplies = await client1.ReadRepliesAsync( 1, 4 );
		Assert.True( cancelReplies[ 4 ][ "result" ]![ "cancelled" ]!.GetValue<bool>() );
		AutomationTestKit.AssertInvokeError( cancelReplies[ 1 ], AutomationErrorCodes.Cancelled );

		await AutomationTestKit.AssertPongAsync( client1 );

		gate.TrySetResult();
		Dictionary<int, JsonObject> secondReply = await client1.ReadRepliesAsync( 2 );
		AssertInvokeOk( secondReply[ 2 ], "slow-ok" );

		await client2.DisposeAsync();
		await TestKit.WaitUntilAsync( () => server.ActiveConnections == 1 );

		await using AutomationPipeClient client3 = await AutomationPipeClient.ConnectAsync( options.PipeName );
		await client3.InitializeAsync( options.Token, "c3" );
		await AutomationTestKit.AssertPongAsync( client3 );
	}

	[Fact]
	public async Task PdmUndoCheckout_RevertLocalChanges_EnforcesAllowDestructivePolicy()
	{
		AutomationRegistry restricted = AutomationTestKit.CreateCoreRegistry( allowDestructive: false );
		JsonNode safeResult = await restricted.InvokeOkAsync(
			"pdm.undo_checkout",
			"""{"entry_ids":[1],"revert_local_changes":false}""" );
		Assert.True( safeResult[ "completedWithoutErrors" ]!.GetValue<bool>() );

		await restricted.InvokeErrorAsync(
			"pdm.undo_checkout",
			"""{"entry_ids":[1],"revert_local_changes":true}""",
			AutomationErrorCodes.Disabled );

		AutomationRegistry allowed = AutomationTestKit.CreateCoreRegistry( allowDestructive: true );
		JsonNode allowedResult = await allowed.InvokeOkAsync(
			"pdm.undo_checkout",
			"""{"entry_ids":[1],"revert_local_changes":true}""" );
		Assert.True( allowedResult[ "completedWithoutErrors" ]!.GetValue<bool>() );
	}

	[Fact]
	public void DefaultPipeName_IncludesPidAndUnpredictableRandomSuffix()
	{
		string expectedPrefix = $"hackpdm-automation-{Environment.ProcessId}-";
		string first = AutomationOptions.DefaultPipeName();
		string second = AutomationOptions.DefaultPipeName();

		Assert.StartsWith( expectedPrefix, first, StringComparison.Ordinal );
		Assert.StartsWith( expectedPrefix, second, StringComparison.Ordinal );
		Assert.NotEqual( first, second );

		string suffix = first[ expectedPrefix.Length.. ];
		Assert.True( suffix.Length >= 12 );
		Assert.All( suffix, static c => Assert.True( Uri.IsHexDigit( c ) ) );

		AutomationOptions optA = new();
		AutomationOptions optB = new();
		Assert.NotEqual( optA.PipeName, optB.PipeName );
	}

	[Fact]
	public async Task Unauthenticated_OversizedPreAuthLine_IsRejectedAndClosesConnection()
	{
		AutomationRegistry registry = CreateRegistry();
		await using ServerHost host = StartServer( registry, "preauthcap" );

		using NamedPipeClientStream rawPipe = new( ".", host.Options.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous );
		await rawPipe.ConnectAsync().Wait5s();
		using StreamReader reader = new( rawPipe );

		byte[] oversized = new byte[ AutomationBridgeServer.MaxPreAuthLineBytes + 1 ];
		Array.Fill( oversized, (byte)'a' );
		await rawPipe.WriteAsync( oversized );
		await rawPipe.FlushAsync();

		string? errorLine = await reader.ReadLineAsync().Wait5s();
		Assert.NotNull( errorLine );
		JsonObject errorReply = JsonNode.Parse( errorLine )!.AsObject();
		AutomationTestKit.AssertRpcError( errorReply, RpcInvalidRequest );
		Assert.Contains( "too large", errorReply[ "error" ]![ "message" ]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase );
		Assert.Null( await reader.ReadLineAsync().Wait5s() );
	}

	[Fact]
	public async Task Concurrency_GlobalInvokeCap_RejectsExcessAcrossConnections()
	{
		TaskCompletionSource gate = TestKit.Tcs();
		int entered = 0;
		TaskCompletionSource twoEntered = TestKit.Tcs();

		AutomationRegistry registry = CreateRegistry();
		registry.Register(
			"test.slow_global", "Slow command", "Waits on test gate.", null, AutomationHints.ReadOnly,
			async ( _, _, ct ) => {
				if( Interlocked.Increment( ref entered ) == 2 ) {
					twoEntered.TrySetResult();
				}
				await gate.Task.WaitAsync( ct );
				return new { status = "slow-ok" };
			} );

		AutomationOptions options = AutomationPipeClient.CreateOptions( "globalcap" );
		using TempDir discoveryDir = new( "disc" );
		await using AutomationBridgeServer server = new(
			registry, options, discoveryDir.Path, maxConnections: 3, maxConcurrentRequests: 2, maxGlobalConcurrentRequests: 2 );
		server.Start();

		await using AutomationPipeClient c1 = await AutomationPipeClient.ConnectAsync( options.PipeName );
		await c1.InitializeAsync( options.Token, "c1" );
		await using AutomationPipeClient c2 = await AutomationPipeClient.ConnectAsync( options.PipeName );
		await c2.InitializeAsync( options.Token, "c2" );

		await c1.SendInvokeAsync( 1, "test.slow_global" );
		await c2.SendInvokeAsync( 2, "test.slow_global" );
		await twoEntered.Task.Wait5s();

		await c2.SendInvokeAsync( 3, "test.slow_global" );
		Dictionary<int, JsonObject> rejected = await c2.ReadRepliesAsync( 3 );
		AutomationTestKit.AssertRpcError( rejected[ 3 ], RpcTooManyRequests );

		await c1.SendCancelAsync( 1, cancelId: 4 );
		Dictionary<int, JsonObject> cancelReplies = await c1.ReadRepliesAsync( 1, 4 );
		Assert.True( cancelReplies[ 4 ][ "result" ]![ "cancelled" ]!.GetValue<bool>() );
		AutomationTestKit.AssertInvokeError( cancelReplies[ 1 ], AutomationErrorCodes.Cancelled );

		gate.TrySetResult();
		Dictionary<int, JsonObject> okReply = await c2.ReadRepliesAsync( 2 );
		AssertInvokeOk( okReply[ 2 ], "slow-ok" );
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

[Collection( SharedStateCollection.Name )]
public sealed class AutomationVaultBoundaryTests
{
	[Fact]
	public async Task FilesOpenAndOpenFolder_RejectPathsOutsideVault_AndAllowVaultPaths()
	{
		using SymlinkVaultScope scope = new( "auto-vault" );
		string insideFolder = Path.Combine( scope.Vault, "sub" );
		Directory.CreateDirectory( insideFolder );
		string insideFile = scope.WriteVault( "sub/part.sldprt", "solid" );
		string outsideFile = scope.WriteOutside( "secret.txt", "secret" );
		string traversalToOutside = Path.Combine( scope.Vault, "sub", "..", "..", "outside", "secret.txt" );

		RecordingEntryFileService entryFiles = new();
		AutomationRegistry registry = AutomationTestKit.CreateCoreRegistry(
			new CoreAutomationServices
			{
				Workflow = static () => new FakeWorkflowService(),
				EntryFiles = entryFiles,
			} );

		await registry.InvokeErrorAsync(
			"files.open",
			JsonSerializer.Serialize( new { path = outsideFile } ),
			AutomationErrorCodes.InvalidArguments );
		await registry.InvokeErrorAsync(
			"files.open",
			JsonSerializer.Serialize( new { path = traversalToOutside } ),
			AutomationErrorCodes.InvalidArguments );
		await registry.InvokeErrorAsync(
			"files.open",
			"""{"path":"relative.txt"}""",
			AutomationErrorCodes.InvalidArguments );

		await registry.InvokeErrorAsync(
			"files.open_folder",
			JsonSerializer.Serialize( new { path = scope.Outside } ),
			AutomationErrorCodes.InvalidArguments );
		await registry.InvokeErrorAsync(
			"files.open_folder",
			JsonSerializer.Serialize( new { path = Path.Combine( scope.Vault, "..", "outside" ) } ),
			AutomationErrorCodes.InvalidArguments );
		await registry.InvokeErrorAsync(
			"files.open_folder",
			"""{"path":"relative_dir"}""",
			AutomationErrorCodes.InvalidArguments );

		Assert.Empty( entryFiles.OpenedFiles );
		Assert.Empty( entryFiles.OpenedFolders );

		JsonNode fileResult = await registry.InvokeOkAsync(
			"files.open",
			JsonSerializer.Serialize( new { path = insideFile } ) );
		Assert.True( fileResult[ "opened" ]!.GetValue<bool>() );
		Assert.Equal( [ Path.GetFullPath( insideFile ) ], entryFiles.OpenedFiles );

		JsonNode folderResult = await registry.InvokeOkAsync(
			"files.open_folder",
			JsonSerializer.Serialize( new { path = insideFolder } ) );
		Assert.True( folderResult[ "opened" ]!.GetValue<bool>() );
		Assert.Equal( [ Path.GetFullPath( insideFolder ) ], entryFiles.OpenedFolders );
	}

	[SymlinkFact]
	public async Task FilesOpenAndOpenFolder_RejectSymlinkEscapes()
	{
		using SymlinkVaultScope scope = new( "auto-vault-sym" );
		string outsideFile = scope.WriteOutside( "secret.txt", "secret" );
		scope.RequireLinkFile( "link_secret.txt", outsideFile );
		scope.RequireLinkDir( "link_outside_dir", scope.Outside );

		RecordingEntryFileService entryFiles = new();
		AutomationRegistry registry = AutomationTestKit.CreateCoreRegistry(
			new CoreAutomationServices
			{
				Workflow = static () => new FakeWorkflowService(),
				EntryFiles = entryFiles,
			} );

		await registry.InvokeErrorAsync(
			"files.open",
			JsonSerializer.Serialize( new { path = Path.Combine( scope.Vault, "link_secret.txt" ) } ),
			AutomationErrorCodes.InvalidArguments );
		await registry.InvokeErrorAsync(
			"files.open_folder",
			JsonSerializer.Serialize( new { path = Path.Combine( scope.Vault, "link_outside_dir" ) } ),
			AutomationErrorCodes.InvalidArguments );

		Assert.Empty( entryFiles.OpenedFiles );
		Assert.Empty( entryFiles.OpenedFolders );
	}

	[Fact]
	public async Task EntriesPreview_FilesListLocal_CommitPreview_AndDestructiveHints_AreHardened()
	{
		using SymlinkVaultScope scope = new( "auto-hardening" );
		string outsidePart = scope.WriteOutside( "outside.sldprt", "cad" );
		scope.WriteVault( "part.sldprt", "cad" );

		AutomationRegistry loggedOut = AutomationTestKit.CreateCoreRegistry( isLoggedIn: false );
		Assert.True( loggedOut.TryGet( "pdm.commit", out IAutomationCommand commitCmd ) );
		Assert.True( commitCmd.Info.IsDestructive );
		Assert.True( loggedOut.TryGet( "pdm.clear_resumable_download", out IAutomationCommand clearCmd ) );
		Assert.True( clearCmd.Info.IsDestructive );
		Assert.True( loggedOut.TryGet( "files.open_folder", out IAutomationCommand openFolderCmd ) );
		Assert.True( openFolderCmd.Info.IsDestructive );

		await loggedOut.InvokeErrorAsync(
			"entries.preview",
			JsonSerializer.Serialize( new { local_path = outsidePart } ),
			AutomationErrorCodes.InvalidArguments );
		await loggedOut.InvokeErrorAsync(
			"entries.preview",
			"""{"version_id":1}""",
			AutomationErrorCodes.NotLoggedIn );
		await loggedOut.InvokeErrorAsync(
			"files.open",
			"""{"entry_id":1}""",
			AutomationErrorCodes.NotLoggedIn );

		JsonNode listed = await loggedOut.InvokeOkAsync( "files.list_local", """{"limit":999999}""" );
		Assert.Contains( listed.AsArray(), static n => n?[ "name" ]?.GetValue<string>() == "part.sldprt" );

		AutomationRegistry loggedIn = AutomationTestKit.CreateCoreRegistry( isLoggedIn: true );
		await loggedIn.InvokeErrorAsync(
			"pdm.commit_preview",
			JsonSerializer.Serialize( new { paths = new[] { Path.Combine( scope.Vault, "..", "outside", "outside.sldprt" ) } } ),
			AutomationErrorCodes.InvalidArguments );
		await loggedIn.InvokeErrorAsync(
			"pdm.commit_preview",
			"""{"paths":["relative.sldprt"]}""",
			AutomationErrorCodes.InvalidArguments );
	}

	private sealed class RecordingEntryFileService : IEntryFileService
	{
		public List<string> OpenedFiles { get; } = [];
		public List<string> OpenedFolders { get; } = [];

		public string? ResolveLocalDirectory( string? nodePath ) => PwaPaths.ToAbsolute( nodePath );
		public Task<IReadOnlyList<string>> OpenEntriesAsync(
			IEnumerable<EntryRow> entries, EntryOpenMode mode, CancellationToken token = default )
			=> Task.FromResult<IReadOnlyList<string>>( [] );
		public IReadOnlyList<string> OpenContainingFolders( IEnumerable<EntryRow> entries ) => [];
		public bool OpenFolder( string path )
		{
			this.OpenedFolders.Add( path );
			return true;
		}
		public bool OpenFile( string path )
		{
			this.OpenedFiles.Add( path );
			return true;
		}
		public Task<Result<bool>> OpenLatestRemoteAsync( int entryId, CancellationToken token = default )
			=> Task.FromResult( Result<bool>.Success( true ) );
		public List<FileInfo> FindLocalFiles( string directory, IEnumerable<EntryRow> entries ) => [];
		public void DeleteFiles( IEnumerable<FileInfo> files ) { }
		public int? CountFiles( string directory ) => 0;
		public void DeleteDirectory( string directory ) { }
		public Task<HpVersion?> GetVersionAsync( int versionId ) => Task.FromResult<HpVersion?>( null );
		public bool HasConflictingLocalCopy( HpVersion version ) => false;
		public Task<Result<string>> DownloadVersionAsync( HpVersion version, bool toTemp, CancellationToken token = default )
			=> Task.FromResult( Result<string>.Fail( "stub" ) );
		public Result<VersionMovePlan> PlanMove( HpVersion version, bool toTemp )
			=> Result<VersionMovePlan>.Fail( "stub" );
		public Task<Result<bool>> ExecuteMoveAsync( HpVersion version, VersionMovePlan plan, CancellationToken token = default )
			=> Task.FromResult( Result<bool>.Success( true ) );
	}
}