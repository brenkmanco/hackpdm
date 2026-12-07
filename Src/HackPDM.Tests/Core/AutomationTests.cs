using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using HackPDM.Core.Automation;

namespace HackPDM.Tests.Core;

public class AutomationRegistryTests
{
	private static AutomationRegistry NewRegistry()
	{
		AutomationRegistry r = new();
		r.Register(
			"test.echo",
			"Echo",
			"Returns its input",
			s => s.String( "text", "Text", required: true ).Integer( "times", "Repeat", @default: 1 ),
			AutomationHints.ReadOnly,
			( a, _ ) => new { text = string.Concat( Enumerable.Repeat( a.RequiredString( "text" ), a.Int( "times", 1 ) ) ) } );
		r.Register( "test.write", "Write", "Changes state", null, AutomationHints.None, ( _, _ ) => "written" );
		r.Register( "test.nuke", "Nuke", "Destroys", null, AutomationHints.Destructive, ( _, _ ) => "gone" );
		r.Register( "test.ui", "Ui", "Needs UI", null, AutomationHints.RequiresUi, ( _, _ ) => "ui" );
		r.Register( "test.login", "Login", "Needs login", null, AutomationHints.RequiresLogin, ( _, _ ) => "in" );
		r.Register( "test.throws", "Throws", "Fails", null, AutomationHints.None, ( _, _ ) => throw new InvalidOperationException( "boom" ) );
		r.Register( "test.expected", "Expected", "Fails cleanly", null, AutomationHints.None, ( _, _ ) => throw new AutomationException( AutomationErrorCodes.NotFound, "nope" ) );
		r.Register(
			"test.slow",
			"Slow",
			"Waits",
			null,
			AutomationHints.None,
			async ( _, _, token ) =>
			{
				await Task.Delay( 10_000, token );
				return "late";
			} );
		r.IsLoggedIn = () => false;
		r.IsUiAvailable = () => false;
		return r;
	}

	[Fact]
	public async Task Invoke_ReturnsSerializedValue()
	{
		AutomationResult result = await NewRegistry().InvokeAsync( "test.echo", """{"text":"ab","times":3}""" );
		Assert.True( result.Ok, result.ErrorMessage );
		Assert.Equal( "ababab", result.Value!["text"]!.GetValue<string>() );
	}

	[Fact]
	public async Task Invoke_MissingRequiredArgument_IsInvalidArguments()
	{
		AutomationResult result = await NewRegistry().InvokeAsync( "test.echo", "{}" );
		Assert.False( result.Ok );
		Assert.Equal( AutomationErrorCodes.InvalidArguments, result.ErrorCode );
		Assert.Contains( "text", result.ErrorMessage );
	}

	[Fact]
	public async Task Invoke_WrongArgumentType_IsInvalidArguments()
	{
		AutomationResult result = await NewRegistry().InvokeAsync( "test.echo", """{"text":"a","times":"lots"}""" );
		Assert.Equal( AutomationErrorCodes.InvalidArguments, result.ErrorCode );
	}

	[Fact]
	public async Task Invoke_ArgumentsNotAnObject_IsInvalidArguments()
	{
		AutomationResult result = await NewRegistry().InvokeAsync( "test.echo", "[1,2]" );
		Assert.Equal( AutomationErrorCodes.InvalidArguments, result.ErrorCode );
	}

	[Fact]
	public async Task Invoke_UnknownCommand_SuggestsSimilar()
	{
		AutomationResult result = await NewRegistry().InvokeAsync( "echo", "{}" );
		Assert.Equal( AutomationErrorCodes.UnknownCommand, result.ErrorCode );
		Assert.Contains( "test.echo", result.ErrorMessage );
	}

	[Fact]
	public async Task Invoke_Guards_UiAndLogin()
	{
		AutomationRegistry r = NewRegistry();
		Assert.Equal( AutomationErrorCodes.UiUnavailable, ( await r.InvokeAsync( "test.ui", "{}" ) ).ErrorCode );
		Assert.Equal( AutomationErrorCodes.NotLoggedIn, ( await r.InvokeAsync( "test.login", "{}" ) ).ErrorCode );
		r.IsLoggedIn = () => true;
		r.IsUiAvailable = () => true;
		Assert.True( ( await r.InvokeAsync( "test.ui", "{}" ) ).Ok );
		Assert.True( ( await r.InvokeAsync( "test.login", "{}" ) ).Ok );
	}

	[Fact]
	public async Task Invoke_UnexpectedException_IsInternalError_ExpectedOneKeepsCode()
	{
		AutomationRegistry r = NewRegistry();
		AutomationResult internalError = await r.InvokeAsync( "test.throws", "{}" );
		Assert.Equal( AutomationErrorCodes.Internal, internalError.ErrorCode );
		Assert.Contains( "boom", internalError.ErrorMessage );
		Assert.Equal( AutomationErrorCodes.NotFound, ( await r.InvokeAsync( "test.expected", "{}" ) ).ErrorCode );
	}

	[Fact]
	public async Task Invoke_Cancelled_IsCancelled()
	{
		using CancellationTokenSource cts = new( 50 );
		AutomationResult result = await NewRegistry().InvokeAsync( "test.slow", "{}", token: cts.Token );
		Assert.Equal( AutomationErrorCodes.Cancelled, result.ErrorCode );
	}

	[Fact]
	public async Task Policy_ReadOnly_And_NoDestructive_And_Deny()
	{
		AutomationRegistry r = NewRegistry();
		r.Policy = new AutomationPolicy { ReadOnly = true };
		Assert.True( ( await r.InvokeAsync( "test.echo", """{"text":"x"}""" ) ).Ok );
		Assert.Equal( AutomationErrorCodes.Disabled, ( await r.InvokeAsync( "test.write", "{}" ) ).ErrorCode );

		r.Policy = new AutomationPolicy { AllowDestructive = false };
		Assert.True( ( await r.InvokeAsync( "test.write", "{}" ) ).Ok );
		Assert.Equal( AutomationErrorCodes.Disabled, ( await r.InvokeAsync( "test.nuke", "{}" ) ).ErrorCode );

		r.Policy = new AutomationPolicy { Denied = new HashSet<string>( [ "test.*" ], StringComparer.OrdinalIgnoreCase ) };
		Assert.Equal( AutomationErrorCodes.Disabled, ( await r.InvokeAsync( "test.echo", """{"text":"x"}""" ) ).ErrorCode );
		Assert.True( ( await r.InvokeAsync( "automation.describe", "{}" ) ).Ok );
	}

	[Fact]
	public async Task BuiltIns_ListAndDescribe()
	{
		AutomationRegistry r = NewRegistry();
		AutomationResult list = await r.InvokeAsync( "automation.list", """{"category":"test"}""" );
		Assert.True( list.Ok );
		JsonArray items = list.Value!.AsArray();
		Assert.Equal( 8, items.Count );
		JsonObject echo = items.Single( i => i!["name"]!.GetValue<string>() == "test.echo" )!.AsObject();
		Assert.Equal( "object", echo["inputSchema"]!["type"]!.GetValue<string>() );
		Assert.Equal( "text", echo["inputSchema"]!["required"]![0]!.GetValue<string>() );
		Assert.True( echo["annotations"]!["readOnlyHint"]!.GetValue<bool>() );

		AutomationResult describe = await r.InvokeAsync( "automation.describe", "{}" );
		Assert.True( describe.Ok );
		Assert.Equal( 8L, describe.Value!["categories"]!["test"]!.GetValue<long>() );
	}

	[Fact]
	public async Task Events_PollAndWait()
	{
		AutomationRegistry r = NewRegistry();
		r.Events.Publish( "status.log", new { message = "one" } );
		r.Events.Publish( "dialog.opened", new { id = 1 } );

		AutomationResult poll = await r.InvokeAsync( "events.poll", """{"after":0,"kind_prefix":"dialog."}""" );
		JsonArray events = poll.Value!["events"]!.AsArray();
		Assert.Single( events );
		Assert.Equal( "dialog.opened", events[0]!["kind"]!.GetValue<string>() );

		Task<AutomationResult> waiting = r.InvokeAsync( "events.wait", """{"kind_prefix":"operation.completed","timeout_ms":5000}""" );
		await Task.Delay( 50 );
		r.Events.Publish( "operation.completed", new { ok = true } );
		AutomationResult waited = await waiting;
		Assert.True( waited.Value!["found"]!.GetValue<bool>() );

		AutomationResult timedOut = await r.InvokeAsync( "events.wait", """{"kind_prefix":"never","timeout_ms":50}""" );
		Assert.False( timedOut.Value!["found"]!.GetValue<bool>() );
	}

	[Fact]
	public void Register_RejectsBadNames()
	{
		AutomationRegistry r = new();
		Assert.Throws<ArgumentException>( () => r.Register( "bad name", "t", "d", null, AutomationHints.None, ( _, _ ) => null ) );
	}
}

public class AutomationJsonTests
{
	private sealed class Node
	{
		public string Name { get; set; } = "n";
		public Node? Next { get; set; }
		public Action? Callback { get; set; } = () => { };
		public int Throws => throw new InvalidOperationException( "getter failed" );
		public FileInfo File { get; set; } = new( "/tmp/x.txt" );
		public byte[] Blob { get; set; } = [ 1, 2, 3 ];
	}

	[Fact]
	public void ToNode_HandlesCyclesGetterErrorsAndOpaqueTypes()
	{
		Node a = new() { Name = "a" };
		a.Next = a;
		JsonNode? json = AutomationJson.ToNode( a );
		Assert.Equal( "a", json!["Name"]!.GetValue<string>() );
		Assert.Equal( "<cycle>", json["Next"]!.GetValue<string>() );
		Assert.Null( json["Callback"] );
		Assert.Contains( "getter failed", json["Throws"]!.GetValue<string>() );
		Assert.EndsWith( "x.txt", json["File"]!.GetValue<string>() );
		Assert.Equal( "<3 bytes>", json["Blob"]!.GetValue<string>() );
	}

	[Fact]
	public void ToNode_CapsCollections()
	{
		JsonNode? json = AutomationJson.ToNode( Enumerable.Range( 0, 1000 ).ToList(), new AutomationJson.SnapshotLimits( MaxItems: 10 ) );
		JsonArray array = json!.AsArray();
		Assert.Equal( 11, array.Count );
		Assert.Contains( "990 more", array[10]!.GetValue<string>() );
	}

	[Fact]
	public void ToNode_ScalarsAndAnonymousObjects()
	{
		JsonNode? json = AutomationJson.ToNode( new { i = 5, l = long.MaxValue, d = 1.5, e = StatusMessage.ERROR, t = new DateTime( 2026, 1, 2, 3, 4, 5, DateTimeKind.Utc ), n = (string?)null } );
		Assert.Equal( 5, json!["i"]!.GetValue<long>() );
		Assert.Equal( long.MaxValue, json["l"]!.GetValue<long>() );
		Assert.Equal( "ERROR", json["e"]!.GetValue<string>() );
		Assert.StartsWith( "2026-01-02T03:04:05", json["t"]!.GetValue<string>() );
		Assert.Null( json["n"] );
	}
}

public class AutomationArgsTests
{
	[Fact]
	public void Lists_AcceptSingleValueOrArray()
	{
		AutomationArgs a = AutomationArgs.Parse( """{"ids":[1,2],"one":7,"names":"x","many":["a","b"]}""" );
		Assert.Equal( [ 1, 2 ], a.IntList( "ids" ) );
		Assert.Equal( [ 7 ], a.IntList( "one" ) );
		Assert.Equal( [ "x" ], a.StringList( "names" ) );
		Assert.Equal( [ "a", "b" ], a.StringList( "many" ) );
		Assert.Empty( a.IntList( "absent" ) );
		Assert.Throws<AutomationException>( () => a.IntList( "absent", required: true ) );
		Assert.Throws<AutomationException>( () => a.IntList( "many" ) );
	}

	[Fact]
	public void Enum_IsCaseInsensitive_AndValidated()
	{
		AutomationArgs a = AutomationArgs.Parse( """{"page":"hackfilemanager","bad":"nowhere"}""" );
		Assert.Equal( NavigatePageMenu.HackFileManager, a.Enum<NavigatePageMenu>( "page" ) );
		AutomationException e = Assert.Throws<AutomationException>( () => a.Enum<NavigatePageMenu>( "bad" ) );
		Assert.Contains( "ProfileManager", e.Message );
	}

	[Fact]
	public void NullCountsAsAbsent()
	{
		AutomationArgs a = AutomationArgs.Parse( """{"x":null}""" );
		Assert.False( a.Has( "x" ) );
		Assert.Equal( 3, a.Int( "x", 3 ) );
	}
}

public class AutomationDialogScopeTests
{
	[Fact]
	public void NoScope_NothingAnswered()
	{
		Assert.False( AutomationDialogScope.TryAutoAnswer( "m", "c", MessageBoxButtons.OK, out _ ) );
	}

	[Fact]
	public async Task AutoOk_AnswersNoticesOnly_AndFlowsAcrossAwaits()
	{
		List<CapturedDialog> seen = [];
		using( AutomationDialogScope.Begin( AutomationDialogMode.AutoOk, seen ) )
		{
			await Task.Run( () =>
			{
				Assert.True( AutomationDialogScope.TryAutoAnswer( "Completed!", "Status", MessageBoxButtons.OK, out DialogResult ok ) );
				Assert.Equal( DialogResult.OK, ok );
				Assert.False( AutomationDialogScope.TryAutoAnswer( "Overwrite?", "Confirm", MessageBoxButtons.YesNo, out _ ) );
			} );
		}
		Assert.Equal( 2, seen.Count );
		Assert.Equal( DialogResult.OK, seen[0].AutoAnswer );
		Assert.Null( seen[1].AutoAnswer );
		Assert.False( AutomationDialogScope.TryAutoAnswer( "after", "c", MessageBoxButtons.OK, out _ ) );
	}

	[Theory]
	[InlineData( AutomationDialogMode.AutoAccept, MessageBoxButtons.YesNoCancel, DialogResult.Yes )]
	[InlineData( AutomationDialogMode.AutoAccept, MessageBoxButtons.OKCancel, DialogResult.OK )]
	[InlineData( AutomationDialogMode.AutoDecline, MessageBoxButtons.YesNo, DialogResult.No )]
	[InlineData( AutomationDialogMode.AutoDecline, MessageBoxButtons.YesNoCancel, DialogResult.Cancel )]
	public void AcceptAndDecline( AutomationDialogMode mode, MessageBoxButtons buttons, DialogResult expected )
	{
		using IDisposable _ = AutomationDialogScope.Begin( mode );
		Assert.True( AutomationDialogScope.TryAutoAnswer( "q", "c", buttons, out DialogResult answer ) );
		Assert.Equal( expected, answer );
	}

	[Theory]
	[InlineData( "auto_ok", AutomationDialogMode.AutoOk )]
	[InlineData( "AUTO_ACCEPT", AutomationDialogMode.AutoAccept )]
	[InlineData( "show", AutomationDialogMode.Show )]
	public void ParseMode( string text, AutomationDialogMode expected )
	{
		Assert.True( AutomationDialogScope.TryParseMode( text, out AutomationDialogMode mode ) );
		Assert.Equal( expected, mode );
	}
}

public class AutomationBridgeTests
{
	private sealed class Client( NamedPipeClientStream pipe ) : IAsyncDisposable
	{
		private readonly StreamReader _reader = new( pipe, Encoding.UTF8, false, 4096, leaveOpen: true );
		private int _id;

		public async Task<JsonObject> RequestAsync( string method, JsonObject? @params = null )
		{
			int id = ++_id;
			JsonObject request = new() { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = @params ?? [] };
			await SendAsync( request );
			while( true )
			{
				JsonObject message = await ReadAsync();
				if( message["id"] is JsonValue v && v.GetValue<int>() == id )
					return message;
			}
		}

		public async Task SendAsync( JsonObject message )
		{
			byte[] bytes = Encoding.UTF8.GetBytes( message.ToJsonString() + "\n" );
			await pipe.WriteAsync( bytes );
			await pipe.FlushAsync();
		}

		public async Task<JsonObject> ReadAsync()
		{
			string? line = await _reader.ReadLineAsync().WaitAsync( TimeSpan.FromSeconds( 10 ) );
			return (JsonObject)JsonNode.Parse( line ?? throw new EndOfStreamException() )!;
		}

		public async ValueTask DisposeAsync()
		{
			_reader.Dispose();
			await pipe.DisposeAsync();
		}
	}

	private static async Task<Client> ConnectAsync( string pipeName )
	{
		NamedPipeClientStream pipe = new( ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly );
		await pipe.ConnectAsync( 5000 );
		return new Client( pipe );
	}

	private static (AutomationRegistry Registry, AutomationOptions Options) Setup()
	{
		AutomationRegistry registry = new();
		registry.Register( "test.add", "Add", "Adds", s => s.Integer( "a", "a", required: true ).Integer( "b", "b", required: true ), AutomationHints.ReadOnly,
			( a, _ ) => new { sum = a.RequiredInt( "a" ) + a.RequiredInt( "b" ) } );
		registry.Register( "test.forever", "Forever", "Never ends", null, AutomationHints.None,
			async ( _, _, token ) => { await Task.Delay( Timeout.Infinite, token ); return 0; } );
		registry.Register( "test.emit", "Emit", "Raises an event", null, AutomationHints.None,
			( _, ctx ) => { ctx.Emit( "test.event", new { hello = "world" } ); return true; } );
		AutomationOptions options = new() { BridgeEnabled = true, PipeName = $"hackpdm-test-{Guid.NewGuid():N}"[ ..40 ], Token = AutomationOptions.NewToken() };
		return ( registry, options );
	}

	[Fact]
	public async Task Bridge_HandshakeListInvokeEventsAndCancel()
	{
		var (registry, options) = Setup();
		await using AutomationBridgeServer server = new( registry, options );
		server.Start();

		await using Client client = await ConnectAsync( options.PipeName );
		JsonObject init = await client.RequestAsync( "initialize", new JsonObject { ["token"] = options.Token, ["clientName"] = "tests" } );
		Assert.Equal( AutomationBridgeServer.ProtocolVersion, init["result"]!["protocolVersion"]!.GetValue<string>() );

		JsonObject list = await client.RequestAsync( "commands.list", new JsonObject { ["category"] = "test" } );
		Assert.Equal( 3, list["result"]!["commands"]!.AsArray().Count );

		JsonObject invoke = await client.RequestAsync( "commands.invoke", new JsonObject { ["name"] = "test.add", ["arguments"] = new JsonObject { ["a"] = 2, ["b"] = 40 } } );
		Assert.True( invoke["result"]!["ok"]!.GetValue<bool>() );
		Assert.Equal( 42, invoke["result"]!["value"]!["sum"]!.GetValue<int>() );

		JsonObject bad = await client.RequestAsync( "commands.invoke", new JsonObject { ["name"] = "test.add", ["arguments"] = new JsonObject { ["a"] = 2 } } );
		Assert.False( bad["result"]!["ok"]!.GetValue<bool>() );
		Assert.Equal( AutomationErrorCodes.InvalidArguments, bad["result"]!["error"]!["code"]!.GetValue<string>() );

		// events are pushed as notifications after subscribing
		await client.RequestAsync( "events.subscribe", new JsonObject { ["kindPrefix"] = "test." } );
		await client.SendAsync( new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 900, ["method"] = "commands.invoke", ["params"] = new JsonObject { ["name"] = "test.emit" } } );
		bool sawEvent = false, sawResponse = false;
		while( !( sawEvent && sawResponse ) )
		{
			JsonObject message = await client.ReadAsync();
			if( message["method"]?.GetValue<string>() == "event" )
			{
				Assert.Equal( "test.event", message["params"]!["kind"]!.GetValue<string>() );
				sawEvent = true;
			}
			else if( message["id"]?.GetValue<int>() == 900 )
			{
				sawResponse = true;
			}
		}

		// timeouts end a long call
		JsonObject timedOut = await client.RequestAsync( "commands.invoke", new JsonObject { ["name"] = "test.forever", ["timeoutMs"] = 200 } );
		Assert.Equal( AutomationErrorCodes.Timeout, timedOut["result"]!["error"]!["code"]!.GetValue<string>() );

		// $/cancelRequest cancels an in-flight call
		await client.SendAsync( new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 77, ["method"] = "commands.invoke", ["params"] = new JsonObject { ["name"] = "test.forever" } } );
		await Task.Delay( 100 );
		await client.SendAsync( new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "$/cancelRequest", ["params"] = new JsonObject { ["id"] = 77 } } );
		JsonObject cancelled;
		do { cancelled = await client.ReadAsync(); } while( cancelled["id"]?.GetValue<int>() != 77 );
		Assert.Equal( AutomationErrorCodes.Cancelled, cancelled["result"]!["error"]!["code"]!.GetValue<string>() );

		JsonObject unknown = await client.RequestAsync( "nope" );
		Assert.Equal( -32601, unknown["error"]!["code"]!.GetValue<int>() );
	}

	[Fact]
	public async Task Bridge_RejectsWrongTokenAndMissingHandshake()
	{
		var (registry, options) = Setup();
		await using AutomationBridgeServer server = new( registry, options );
		server.Start();

		await using( Client wrong = await ConnectAsync( options.PipeName ) )
		{
			JsonObject reply = await wrong.RequestAsync( "initialize", new JsonObject { ["token"] = "not-the-token" } );
			Assert.Equal( -32001, reply["error"]!["code"]!.GetValue<int>() );
		}

		await using Client skip = await ConnectAsync( options.PipeName );
		JsonObject refused = await skip.RequestAsync( "commands.list" );
		Assert.Equal( -32002, refused["error"]!["code"]!.GetValue<int>() );
	}

	[Fact]
	public async Task Bridge_WritesAndRemovesDiscoveryFile()
	{
		var (registry, options) = Setup();
		string dataDir = Path.Combine( Path.GetTempPath(), $"hackpdm-automation-test-{Guid.NewGuid():N}" );
		string? previous = Environment.GetEnvironmentVariable( AppDataPaths.DataDirVariable );
		Environment.SetEnvironmentVariable( AppDataPaths.DataDirVariable, dataDir );
		try
		{
			AutomationBridgeServer server = new( registry, options );
			server.Start();
			Assert.True( File.Exists( server.DiscoveryFile ) );
			JsonNode info = JsonNode.Parse( await File.ReadAllTextAsync( server.DiscoveryFile ) )!;
			Assert.Equal( options.PipeName, info["pipeName"]!.GetValue<string>() );
			Assert.Equal( options.Token, info["token"]!.GetValue<string>() );
			if( !OperatingSystem.IsWindows() )
				Assert.Equal( UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode( server.DiscoveryFile ) );
			await server.DisposeAsync();
			Assert.False( File.Exists( server.DiscoveryFile ) );
		}
		finally
		{
			Environment.SetEnvironmentVariable( AppDataPaths.DataDirVariable, previous );
			try { Directory.Delete( dataDir, true ); } catch { }
		}
	}
}
