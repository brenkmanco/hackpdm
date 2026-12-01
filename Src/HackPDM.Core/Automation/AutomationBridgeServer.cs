using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using HackPDM.Core.Configuration;

namespace HackPDM.Core.Automation;

/// <summary>
/// Local, opt-in transport that lets another process (e.g. a separate MCP server) drive the client through the
/// <see cref="AutomationRegistry"/>. This is deliberately NOT an MCP server: it is a thin JSON-RPC 2.0 pipe that an
/// MCP adapter maps onto MCP tools/notifications.
/// </summary>
/// <remarks>
/// <para><b>Transport.</b> A named pipe (<see cref="NamedPipeServerStream"/>; a Unix domain socket on Linux/macOS),
/// created with <see cref="PipeOptions.CurrentUserOnly"/> so only the same OS user can connect. Messages are UTF-8
/// JSON objects, one per line (<c>\n</c>-delimited), like MCP's stdio framing.</para>
/// <para><b>Discovery.</b> While running, the server writes <c>&lt;data&gt;/automation/bridge-&lt;pid&gt;.json</c>
/// (<see cref="AutomationOptions.DiscoveryDirectory"/>) with the pipe name, the token, the protocol version and the pid.
/// It is removed on shutdown.</para>
/// <para><b>Handshake.</b> The first request on a connection must be <c>initialize</c> with <c>{"token": "…"}</c>;
/// anything else is refused and the connection closed.</para>
/// <para><b>Methods.</b>
/// <c>initialize</c>, <c>ping</c>,
/// <c>commands.list</c> <c>{category?, search?}</c>,
/// <c>commands.invoke</c> <c>{name, arguments?, timeoutMs?}</c> → <see cref="AutomationResult.ToJson"/>,
/// <c>events.subscribe</c> <c>{kindPrefix?}</c> (server then sends <c>{"jsonrpc":"2.0","method":"event","params":…}</c> notifications),
/// <c>events.unsubscribe</c>,
/// <c>$/cancelRequest</c> <c>{id}</c> (cancels an in-flight <c>commands.invoke</c>).</para>
/// <para>Requests on one connection run concurrently; responses carry the request id.</para>
/// </remarks>
public sealed class AutomationBridgeServer : IAsyncDisposable
{
	/// <summary>Bumped when the wire protocol changes incompatibly.</summary>
	public const string ProtocolVersion = "1.0";

	private const int MaxLineBytes = 32 * 1024 * 1024;
	private const int MaxConnections = 8;

	private readonly AutomationRegistry _registry;
	private readonly AutomationOptions _options;
	private readonly CancellationTokenSource _shutdown = new();
	private readonly ConcurrentDictionary<int, Task> _connections = new();
	private Task? _acceptLoop;
	private int _connectionIds;

	public AutomationBridgeServer( AutomationRegistry registry, AutomationOptions options )
	{
		_registry = registry;
		_options = options;
	}

	public string PipeName => _options.PipeName;

	/// <summary>Path of this run's discovery file.</summary>
	public string DiscoveryFile { get; } = Path.Combine( AutomationOptions.DiscoveryDirectory, $"bridge-{Environment.ProcessId}.json" );

	public int ActiveConnections => _connections.Count;

	/// <summary>Starts accepting connections in the background and writes the discovery file.</summary>
	public void Start()
	{
		if( _acceptLoop is not null )
			return;
		CleanStaleDiscoveryFiles();
		WriteDiscoveryFile();
		_acceptLoop = Task.Run( () => AcceptLoopAsync( _shutdown.Token ) );
		HackLogger.Info( "Automation", $"Automation bridge listening on pipe '{PipeName}' (discovery: {DiscoveryFile})" );
		_registry.Events.Publish( "bridge.started", new { pipe = PipeName, protocolVersion = ProtocolVersion } );
	}

	private async Task AcceptLoopAsync( CancellationToken token )
	{
		while( !token.IsCancellationRequested )
		{
			NamedPipeServerStream? pipe = null;
			try
			{
				pipe = new NamedPipeServerStream(
					PipeName,
					PipeDirection.InOut,
					MaxConnections,
					PipeTransmissionMode.Byte,
					PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly );
				await pipe.WaitForConnectionAsync( token ).ConfigureAwait( false );
				int id = Interlocked.Increment( ref _connectionIds );
				NamedPipeServerStream connected = pipe;
				pipe = null;
				_connections[ id ] = Task.Run( async () =>
				{
					try { await new Connection( this, connected, id ).RunAsync( token ).ConfigureAwait( false ); }
					finally { _connections.TryRemove( id, out _ ); }
				}, CancellationToken.None );
			}
			catch( OperationCanceledException ) when( token.IsCancellationRequested )
			{
				break;
			}
			catch( IOException e )
			{
				// all instances busy or a transient pipe error: back off and retry
				HackLogger.Debug( "Automation", $"Bridge accept error: {e.Message}" );
				await Task.Delay( 500, token ).ConfigureAwait( false );
			}
			catch( Exception e )
			{
				HackLogger.Warn( "Automation", $"Bridge accept loop error: {e.Message}", e );
				await Task.Delay( 1000, token ).ConfigureAwait( false );
			}
			finally
			{
				if( pipe is not null )
					await pipe.DisposeAsync().ConfigureAwait( false );
			}
		}
	}

	public async ValueTask DisposeAsync()
	{
		if( _shutdown.IsCancellationRequested )
			return;
		_shutdown.Cancel();
		try
		{
			if( _acceptLoop is not null )
				await _acceptLoop.WaitAsync( TimeSpan.FromSeconds( 2 ) ).ConfigureAwait( false );
			await Task.WhenAll( _connections.Values ).WaitAsync( TimeSpan.FromSeconds( 2 ) ).ConfigureAwait( false );
		}
		catch { }
		try { File.Delete( DiscoveryFile ); }
		catch { }
		_shutdown.Dispose();
	}

	private void WriteDiscoveryFile()
	{
		try
		{
			Directory.CreateDirectory( AutomationOptions.DiscoveryDirectory );
			JsonObject info = new()
			{
				[ "protocol" ] = "hackpdm-automation",
				[ "protocolVersion" ] = ProtocolVersion,
				[ "clientVersion" ] = Pdm.ClientUpdate.CurrentText,
				[ "pid" ] = Environment.ProcessId,
				[ "pipeName" ] = PipeName,
				[ "unixSocketPath" ] = OperatingSystem.IsWindows() ? null : Path.Combine( Path.GetTempPath(), $"CoreFxPipe_{PipeName}" ),
				[ "windowsPipePath" ] = OperatingSystem.IsWindows() ? $@"\\.\pipe\{PipeName}" : null,
				[ "token" ] = _options.Token,
				[ "framing" ] = "ndjson",
				[ "startedAt" ] = DateTimeOffset.Now.ToString( "O" ),
				[ "policy" ] = new JsonObject
				{
					[ "readOnly" ] = _options.Policy.ReadOnly,
					[ "allowDestructive" ] = _options.Policy.AllowDestructive,
				},
			};
			string tmp = DiscoveryFile + ".tmp";
			File.WriteAllText( tmp, info.ToJsonString( new JsonSerializerOptions { WriteIndented = true } ) );
			if( !OperatingSystem.IsWindows() )
				File.SetUnixFileMode( tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite );
			File.Move( tmp, DiscoveryFile, overwrite: true );
		}
		catch( Exception e )
		{
			HackLogger.Warn( "Automation", $"Could not write the automation discovery file '{DiscoveryFile}': {e.Message}", e );
		}
	}

	/// <summary>Removes discovery files whose process is gone (left behind by a crash).</summary>
	private static void CleanStaleDiscoveryFiles()
	{
		try
		{
			if( !Directory.Exists( AutomationOptions.DiscoveryDirectory ) )
				return;
			foreach( string file in Directory.EnumerateFiles( AutomationOptions.DiscoveryDirectory, "bridge-*.json" ) )
			{
				string stem = Path.GetFileNameWithoutExtension( file )[ "bridge-".Length.. ];
				if( !int.TryParse( stem, out int pid ) || pid == Environment.ProcessId )
					continue;
				bool alive;
				try { using System.Diagnostics.Process p = System.Diagnostics.Process.GetProcessById( pid ); alive = !p.HasExited; }
				catch { alive = false; }
				if( !alive )
					File.Delete( file );
			}
		}
		catch { }
	}

	private sealed class Connection( AutomationBridgeServer server, NamedPipeServerStream pipe, int id )
	{
		private readonly SemaphoreSlim _writeLock = new( 1, 1 );
		private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlight = new();
		private IDisposable? _subscription;
		private bool _authenticated;
		private string _clientName = $"bridge#{id}";

		public async Task RunAsync( CancellationToken token )
		{
			HackLogger.Info( "Automation", $"Bridge connection #{id} opened" );
			try
			{
				using StreamReader reader = new( pipe, new UTF8Encoding( false ), detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024, leaveOpen: true );
				List<Task> pending = [];
				while( !token.IsCancellationRequested && pipe.IsConnected )
				{
					string? line = await reader.ReadLineAsync( token ).ConfigureAwait( false );
					if( line is null )
						break;
					if( line.Length == 0 )
						continue;
					if( line.Length > MaxLineBytes )
					{
						await SendErrorAsync( null, -32600, "message too large", token ).ConfigureAwait( false );
						continue;
					}

					JsonObject? request;
					try { request = JsonNode.Parse( line ) as JsonObject; }
					catch( JsonException e )
					{
						await SendErrorAsync( null, -32700, $"parse error: {e.Message}", token ).ConfigureAwait( false );
						continue;
					}
					if( request is null )
					{
						await SendErrorAsync( null, -32600, "request must be a JSON object", token ).ConfigureAwait( false );
						continue;
					}

					if( !_authenticated )
					{
						// the handshake runs inline so nothing else can slip in before it
						if( !await HandshakeAsync( request, token ).ConfigureAwait( false ) )
							break;
						continue;
					}

					pending.RemoveAll( t => t.IsCompleted );
					pending.Add( HandleAsync( request, token ) );
				}
				await Task.WhenAll( pending ).ConfigureAwait( false );
			}
			catch( OperationCanceledException ) when( token.IsCancellationRequested ) { }
			catch( IOException ) { }
			catch( Exception e )
			{
				HackLogger.Warn( "Automation", $"Bridge connection #{id} failed: {e.Message}", e );
			}
			finally
			{
				_subscription?.Dispose();
				foreach( CancellationTokenSource cts in _inFlight.Values )
				{
					try { cts.Cancel(); }
					catch { }
				}
				await pipe.DisposeAsync().ConfigureAwait( false );
				HackLogger.Info( "Automation", $"Bridge connection #{id} ({_clientName}) closed" );
			}
		}

		private async Task<bool> HandshakeAsync( JsonObject request, CancellationToken token )
		{
			JsonNode? reqId = request[ "id" ]?.DeepClone();
			string? method = request[ "method" ]?.GetValue<string>();
			string? supplied = request[ "params" ]?[ "token" ]?.GetValue<string>();
			if( method != "initialize" )
			{
				await SendErrorAsync( reqId, -32002, "the first request must be 'initialize' with the token from the discovery file", token ).ConfigureAwait( false );
				return false;
			}
			if( supplied is null || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
				Encoding.UTF8.GetBytes( supplied ), Encoding.UTF8.GetBytes( server._options.Token ) ) )
			{
				HackLogger.Warn( "Automation", $"Bridge connection #{id} sent a wrong token; closing" );
				await SendErrorAsync( reqId, -32001, "invalid token", token ).ConfigureAwait( false );
				return false;
			}
			_authenticated = true;
			if( request[ "params" ]?[ "clientName" ]?.GetValue<string>() is { Length: > 0 } name )
				_clientName = $"bridge:{name}#{id}";
			server._registry.Events.Publish( "bridge.connected", new { client = _clientName } );
			await SendResultAsync( reqId, new JsonObject
			{
				[ "protocolVersion" ] = ProtocolVersion,
				[ "product" ] = "HackPDM",
				[ "clientVersion" ] = Pdm.ClientUpdate.CurrentText,
				[ "pid" ] = Environment.ProcessId,
				[ "commandCount" ] = server._registry.Count,
			}, token ).ConfigureAwait( false );
			return true;
		}

		private async Task HandleAsync( JsonObject request, CancellationToken token )
		{
			JsonNode? reqId = request[ "id" ]?.DeepClone();
			string? method = request[ "method" ] is JsonValue m && m.TryGetValue( out string? s ) ? s : null;
			JsonObject parameters = request[ "params" ] as JsonObject ?? [];
			try
			{
				switch( method )
				{
					case "ping":
						await SendResultAsync( reqId, new JsonObject { [ "pong" ] = true, [ "time" ] = DateTimeOffset.Now.ToString( "O" ) }, token ).ConfigureAwait( false );
						break;

					case "commands.list":
					{
						string? category = parameters[ "category" ]?.GetValue<string>();
						string? search = parameters[ "search" ]?.GetValue<string>();
						JsonArray list = [ .. server._registry.List( category, search ).Select( i => (JsonNode)i.ToJson() ) ];
						await SendResultAsync( reqId, new JsonObject { [ "commands" ] = list }, token ).ConfigureAwait( false );
						break;
					}

					case "commands.invoke":
						await InvokeAsync( reqId, parameters, token ).ConfigureAwait( false );
						break;

					case "events.subscribe":
					{
						string? prefix = parameters[ "kindPrefix" ]?.GetValue<string>();
						_subscription?.Dispose();
						_subscription = server._registry.Events.Subscribe( e =>
						{
							if( prefix is null || e.Kind.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) )
								_ = SendNotificationAsync( "event", e.ToJson(), CancellationToken.None );
						} );
						await SendResultAsync( reqId, new JsonObject { [ "subscribed" ] = true, [ "lastSequence" ] = server._registry.Events.LastSequence }, token ).ConfigureAwait( false );
						break;
					}

					case "events.unsubscribe":
						_subscription?.Dispose();
						_subscription = null;
						await SendResultAsync( reqId, new JsonObject { [ "subscribed" ] = false }, token ).ConfigureAwait( false );
						break;

					case "$/cancelRequest":
					{
						string key = parameters[ "id" ]?.ToJsonString() ?? "";
						bool found = _inFlight.TryGetValue( key, out CancellationTokenSource? cts );
						if( found )
							cts!.Cancel();
						if( reqId is not null )
							await SendResultAsync( reqId, new JsonObject { [ "cancelled" ] = found }, token ).ConfigureAwait( false );
						break;
					}

					case "initialize":
						await SendErrorAsync( reqId, -32600, "already initialized", token ).ConfigureAwait( false );
						break;

					default:
						await SendErrorAsync( reqId, -32601, $"method not found: {method}", token ).ConfigureAwait( false );
						break;
				}
			}
			catch( OperationCanceledException ) when( token.IsCancellationRequested ) { }
			catch( Exception e )
			{
				HackLogger.Warn( "Automation", $"Bridge request '{method}' failed: {e.Message}", e );
				await SendErrorAsync( reqId, -32603, e.Message, token ).ConfigureAwait( false );
			}
		}

		private async Task InvokeAsync( JsonNode? reqId, JsonObject parameters, CancellationToken token )
		{
			string? name = parameters[ "name" ]?.GetValue<string>();
			if( string.IsNullOrEmpty( name ) )
			{
				await SendErrorAsync( reqId, -32602, "'name' is required", token ).ConfigureAwait( false );
				return;
			}
			string argsJson = parameters[ "arguments" ]?.ToJsonString() ?? "{}";
			int? timeoutMs = parameters[ "timeoutMs" ] is JsonValue t && t.TryGetValue( out int ms ) ? ms : null;

			using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource( token );
			if( timeoutMs is > 0 )
				cts.CancelAfter( timeoutMs.Value );
			string key = reqId?.ToJsonString() ?? Guid.NewGuid().ToString();
			_inFlight[ key ] = cts;
			AutomationResult result;
			try
			{
				result = await server._registry.InvokeAsync( name, argsJson, _clientName, cts.Token ).ConfigureAwait( false );
				if( !result.Ok && result.ErrorCode == AutomationErrorCodes.Cancelled && timeoutMs is > 0 && !token.IsCancellationRequested
					&& result.ElapsedMs >= timeoutMs.Value - 50 )
					result = result with { ErrorCode = AutomationErrorCodes.Timeout, ErrorMessage = $"timed out after {timeoutMs} ms" };
			}
			finally
			{
				_inFlight.TryRemove( key, out _ );
			}
			await SendResultAsync( reqId, result.ToJson(), token ).ConfigureAwait( false );
		}

		private Task SendResultAsync( JsonNode? reqId, JsonNode result, CancellationToken token )
			=> reqId is null
				? Task.CompletedTask
				: WriteAsync( new JsonObject { [ "jsonrpc" ] = "2.0", [ "id" ] = reqId.DeepClone(), [ "result" ] = result }, token );

		private Task SendErrorAsync( JsonNode? reqId, int code, string message, CancellationToken token )
			=> WriteAsync( new JsonObject
			{
				[ "jsonrpc" ] = "2.0",
				[ "id" ] = reqId?.DeepClone(),
				[ "error" ] = new JsonObject { [ "code" ] = code, [ "message" ] = message },
			}, token );

		private Task SendNotificationAsync( string method, JsonNode @params, CancellationToken token )
			=> WriteAsync( new JsonObject { [ "jsonrpc" ] = "2.0", [ "method" ] = method, [ "params" ] = @params }, token );

		private async Task WriteAsync( JsonObject message, CancellationToken token )
		{
			byte[] bytes = Encoding.UTF8.GetBytes( message.ToJsonString( AutomationJson.Options ) + "\n" );
			await _writeLock.WaitAsync( token ).ConfigureAwait( false );
			try
			{
				if( !pipe.IsConnected )
					return;
				await pipe.WriteAsync( bytes, token ).ConfigureAwait( false );
				await pipe.FlushAsync( token ).ConfigureAwait( false );
			}
			catch( IOException ) { }
			catch( ObjectDisposedException ) { }
			finally
			{
				_writeLock.Release();
			}
		}
	}
}
