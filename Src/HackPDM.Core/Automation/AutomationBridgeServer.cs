using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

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
	private readonly string _discoveryDirectory;
	private readonly CancellationTokenSource _shutdown = new();
	private readonly ConcurrentDictionary<int, Task> _connections = new();
	private readonly Lock _discoveryGate = new();
	private Task? _acceptLoop;
	private int _connectionIds;
	private int _started;
	private int _disposed;

	public AutomationBridgeServer( AutomationRegistry registry, AutomationOptions options )
		: this( registry, options, AutomationOptions.DiscoveryDirectory )
	{
	}

	internal AutomationBridgeServer( AutomationRegistry registry, AutomationOptions options, string discoveryDirectory )
	{
		_registry = registry;
		_options = options;
		_discoveryDirectory = discoveryDirectory;
		DiscoveryFile = Path.Combine( discoveryDirectory, $"bridge-{Environment.ProcessId}.json" );
	}

	public string PipeName => _options.PipeName;

	/// <summary>Path of this run's discovery file.</summary>
	public string DiscoveryFile { get; }

	public int ActiveConnections => _connections.Count;

	/// <summary>Starts accepting connections in the background and writes the discovery file.</summary>
	public void Start()
	{
		ObjectDisposedException.ThrowIf( Volatile.Read( ref _disposed ) != 0, this );
		if( Interlocked.Exchange( ref _started, 1 ) != 0 )
			return;
		CleanStaleDiscoveryFiles( _discoveryDirectory );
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
				TaskCompletionSource gate = new( TaskCreationOptions.RunContinuationsAsynchronously );
				Task connTask = Task.Run( async () =>
				{
					await gate.Task.ConfigureAwait( false );
					try { await new Connection( this, connected, id ).RunAsync( token ).ConfigureAwait( false ); }
					finally { _connections.TryRemove( id, out _ ); }
				}, CancellationToken.None );
				_connections[ id ] = connTask;
				gate.SetResult();
			}
			catch( OperationCanceledException ) when( token.IsCancellationRequested )
			{
				break;
			}
			catch( IOException e )
			{
				// all instances busy or a transient pipe error: back off and retry
				HackLogger.Debug( "Automation", $"Bridge accept error: {e.Message}" );
				try { await Task.Delay( 500, token ).ConfigureAwait( false ); }
				catch( OperationCanceledException ) when( token.IsCancellationRequested ) { break; }
			}
			catch( Exception e )
			{
				HackLogger.Warn( "Automation", $"Bridge accept loop error: {e.Message}", e );
				try { await Task.Delay( 1000, token ).ConfigureAwait( false ); }
				catch( OperationCanceledException ) when( token.IsCancellationRequested ) { break; }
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
		if( Interlocked.Exchange( ref _disposed, 1 ) != 0 )
			return;
		DeleteDiscoveryFile();
		try { _shutdown.Cancel(); }
		catch( ObjectDisposedException ) { }
		try
		{
			if( _acceptLoop is not null )
				await _acceptLoop.WaitAsync( TimeSpan.FromSeconds( 2 ) ).ConfigureAwait( false );
			await Task.WhenAll( _connections.Values ).WaitAsync( TimeSpan.FromSeconds( 2 ) ).ConfigureAwait( false );
		}
		catch { }
		DeleteDiscoveryFile();
		_shutdown.Dispose();
	}

	internal void CleanupDiscoveryFile() => DeleteDiscoveryFile();

	private void DeleteDiscoveryFile()
	{
		lock( _discoveryGate )
		{
			try { File.Delete( DiscoveryFile ); }
			catch { }
			try { File.Delete( DiscoveryFile + ".tmp" ); }
			catch { }
		}
	}

	private void WriteDiscoveryFile()
	{
		lock( _discoveryGate )
		{
			if( Volatile.Read( ref _disposed ) != 0 )
				return;
			try
			{
				Directory.CreateDirectory( _discoveryDirectory );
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
						[ "denied" ] = new JsonArray( [ .. _options.Policy.Denied.Select( d => (JsonNode)d ) ] ),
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
	}

	/// <summary>Removes discovery files whose process is gone (left behind by a crash).</summary>
	private static void CleanStaleDiscoveryFiles( string discoveryDirectory )
	{
		try
		{
			if( !Directory.Exists( discoveryDirectory ) )
				return;
			foreach( string file in Directory.EnumerateFiles( discoveryDirectory, "bridge-*.json" ) )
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
		private readonly ConcurrentDictionary<string, InFlightRequest> _inFlight = new();
		private readonly Lock _subGate = new();
		private CancellationTokenSource? _connCts;
		private EventSubscriptionPump? _subscription;
		private bool _closed;
		private bool _authenticated;
		private string _clientName = $"bridge#{id}";

		public async Task RunAsync( CancellationToken token )
		{
			HackLogger.Info( "Automation", $"Bridge connection #{id} opened" );
			CancellationTokenSource connCts = CancellationTokenSource.CreateLinkedTokenSource( token );
			_connCts = connCts;
			CancellationToken connToken = connCts.Token;
			List<Task> pending = [];
			try
			{
				using StreamReader reader = new( pipe, new UTF8Encoding( false ), detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024, leaveOpen: true );
				while( !connToken.IsCancellationRequested && pipe.IsConnected )
				{
					string? line = await reader.ReadLineAsync( connToken ).ConfigureAwait( false );
					if( line is null )
						break;
					if( line.Length == 0 )
						continue;
					if( line.Length > MaxLineBytes )
					{
						await SendErrorAsync( null, -32600, "message too large", connToken ).ConfigureAwait( false );
						continue;
					}

					JsonObject? request;
					try { request = JsonNode.Parse( line ) as JsonObject; }
					catch( JsonException e )
					{
						await SendErrorAsync( null, -32700, $"parse error: {e.Message}", connToken ).ConfigureAwait( false );
						continue;
					}
					if( request is null )
					{
						await SendErrorAsync( null, -32600, "request must be a JSON object", connToken ).ConfigureAwait( false );
						continue;
					}

					if( !_authenticated )
					{
						// the handshake runs inline so nothing else can slip in before it
						if( !await HandshakeAsync( request, connToken ).ConfigureAwait( false ) )
							break;
						continue;
					}

					pending.RemoveAll( t => t.IsCompleted );
					pending.Add( HandleAsync( request, connToken ) );
				}
			}
			catch( OperationCanceledException ) when( connToken.IsCancellationRequested ) { }
			catch( IOException ) { }
			catch( Exception e )
			{
				HackLogger.Warn( "Automation", $"Bridge connection #{id} failed: {e.Message}", e );
			}
			finally
			{
				try { connCts.Cancel(); }
				catch( ObjectDisposedException ) { }

				foreach( InFlightRequest req in _inFlight.Values )
					req.TryCancel();

				EventSubscriptionPump? sub;
				lock( _subGate )
				{
					_closed = true;
					sub = _subscription;
					_subscription = null;
				}
				if( sub is not null )
					await sub.DisposeAsync().ConfigureAwait( false );

				if( pending.Count > 0 )
				{
					try { await Task.WhenAll( pending ).WaitAsync( TimeSpan.FromSeconds( 1 ) ).ConfigureAwait( false ); }
					catch { }
				}

				await pipe.DisposeAsync().ConfigureAwait( false );
				_writeLock.Dispose();
				connCts.Dispose();
				HackLogger.Info( "Automation", $"Bridge connection #{id} ({_clientName}) closed" );
			}
		}

		private async Task<bool> HandshakeAsync( JsonObject request, CancellationToken token )
		{
			JsonNode? reqId = request[ "id" ]?.DeepClone();
			if( !TryGetOptionalString( request, "method", out string? method ) || method != "initialize" )
			{
				await SendErrorAsync( reqId, -32002, "the first request must be 'initialize' with the token from the discovery file", token ).ConfigureAwait( false );
				return false;
			}
			if( !TryGetParamsObject( request, out JsonObject? parameters ) )
			{
				await SendErrorAsync( reqId, -32602, "'params' must be a JSON object", token ).ConfigureAwait( false );
				return false;
			}
			if( !TryGetOptionalString( parameters!, "token", out string? supplied ) )
			{
				await SendErrorAsync( reqId, -32602, "'token' must be a string", token ).ConfigureAwait( false );
				return false;
			}
			if( supplied is null || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
				Encoding.UTF8.GetBytes( supplied ), Encoding.UTF8.GetBytes( server._options.Token ) ) )
			{
				HackLogger.Warn( "Automation", $"Bridge connection #{id} sent a wrong token; closing" );
				await SendErrorAsync( reqId, -32001, "invalid token", token ).ConfigureAwait( false );
				return false;
			}
			if( !TryGetOptionalString( parameters!, "clientName", out string? clientName ) )
			{
				await SendErrorAsync( reqId, -32602, "'clientName' must be a string", token ).ConfigureAwait( false );
				return false;
			}
			_authenticated = true;
			if( clientName is { Length: > 0 } name )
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
			if( !TryGetOptionalString( request, "method", out string? method ) )
			{
				await SendErrorAsync( reqId, -32600, "'method' must be a string", token ).ConfigureAwait( false );
				return;
			}
			if( !TryGetParamsObject( request, out JsonObject? parameters ) )
			{
				await SendErrorAsync( reqId, -32602, "'params' must be a JSON object", token ).ConfigureAwait( false );
				return;
			}
			try
			{
				switch( method )
				{
					case "ping":
						await SendResultAsync( reqId, new JsonObject { [ "pong" ] = true, [ "time" ] = DateTimeOffset.Now.ToString( "O" ) }, token ).ConfigureAwait( false );
						break;

					case "commands.list":
					{
						if( !TryGetOptionalString( parameters!, "category", out string? category ) || !TryGetOptionalString( parameters!, "search", out string? search ) )
						{
							await SendErrorAsync( reqId, -32602, "'category' and 'search' must be strings", token ).ConfigureAwait( false );
							break;
						}
						JsonArray list = [ .. server._registry.List( category, search ).Select( i => (JsonNode)i.ToJson() ) ];
						await SendResultAsync( reqId, new JsonObject { [ "commands" ] = list }, token ).ConfigureAwait( false );
						break;
					}

					case "commands.invoke":
						await InvokeAsync( reqId, parameters!, token ).ConfigureAwait( false );
						break;

					case "events.subscribe":
					{
						if( !TryGetOptionalString( parameters!, "kindPrefix", out string? prefix ) )
						{
							await SendErrorAsync( reqId, -32602, "'kindPrefix' must be a string", token ).ConfigureAwait( false );
							break;
						}
						CancellationToken subToken = _connCts?.Token ?? token;
						EventSubscriptionPump next = new( this, server._registry.Events, prefix, subToken );
						EventSubscriptionPump? previous;
						bool closed;
						lock( _subGate )
						{
							closed = _closed;
							if( closed )
							{
								previous = null;
							}
							else
							{
								previous = _subscription;
								_subscription = next;
							}
						}
						if( closed )
						{
							await next.DisposeAsync().ConfigureAwait( false );
							break;
						}
						if( previous is not null )
							await previous.DisposeAsync().ConfigureAwait( false );
						await SendResultAsync( reqId, new JsonObject { [ "subscribed" ] = true, [ "lastSequence" ] = server._registry.Events.LastSequence }, token ).ConfigureAwait( false );
						break;
					}

					case "events.unsubscribe":
					{
						EventSubscriptionPump? previous;
						lock( _subGate )
						{
							previous = _subscription;
							_subscription = null;
						}
						if( previous is not null )
							await previous.DisposeAsync().ConfigureAwait( false );
						await SendResultAsync( reqId, new JsonObject { [ "subscribed" ] = false }, token ).ConfigureAwait( false );
						break;
					}

					case "$/cancelRequest":
					{
						string? key = parameters![ "id" ]?.ToJsonString();
						bool found = key is not null && _inFlight.TryGetValue( key, out InFlightRequest? req ) && req.TryCancel( byRequest: true );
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
			if( !TryGetOptionalString( parameters, "name", out string? name ) || string.IsNullOrEmpty( name ) )
			{
				await SendErrorAsync( reqId, -32602, "'name' is required and must be a string", token ).ConfigureAwait( false );
				return;
			}
			int? timeoutMs = null;
			if( parameters.TryGetPropertyValue( "timeoutMs", out JsonNode? rawTimeout ) && rawTimeout is not null )
			{
				if( rawTimeout is not JsonValue t || !t.TryGetValue( out int ms ) )
				{
					await SendErrorAsync( reqId, -32602, "'timeoutMs' must be an integer", token ).ConfigureAwait( false );
					return;
				}
				if( ms <= 0 )
				{
					await SendErrorAsync( reqId, -32602, "'timeoutMs' must be a positive integer", token ).ConfigureAwait( false );
					return;
				}
				timeoutMs = ms;
			}
			string argsJson = parameters[ "arguments" ]?.ToJsonString() ?? "{}";

			InFlightRequest inFlight = new( token, timeoutMs );
			string? key = reqId?.ToJsonString();
			if( key is not null && !_inFlight.TryAdd( key, inFlight ) )
			{
				inFlight.Dispose();
				await SendErrorAsync( reqId, -32600, $"duplicate request id {key}", token ).ConfigureAwait( false );
				return;
			}
			AutomationResult result;
			try
			{
				result = await server._registry.InvokeAsync( name, argsJson, _clientName, inFlight.Token ).ConfigureAwait( false );
				if( !result.Ok && result.ErrorCode == AutomationErrorCodes.Cancelled && timeoutMs is > 0 && !token.IsCancellationRequested
					&& inFlight.Token.IsCancellationRequested && !inFlight.WasCancelledByRequest && result.ElapsedMs >= timeoutMs.Value - 50 )
					result = result with { ErrorCode = AutomationErrorCodes.Timeout, ErrorMessage = $"timed out after {timeoutMs} ms" };
			}
			finally
			{
				if( key is not null )
					_inFlight.TryRemove( key, out _ );
				inFlight.Dispose();
			}
			await SendResultAsync( reqId, result.ToJson(), token ).ConfigureAwait( false );
		}

		private static bool TryGetOptionalString( JsonObject obj, string property, out string? value )
		{
			if( !obj.TryGetPropertyValue( property, out JsonNode? node ) || node is null )
			{
				value = null;
				return true;
			}
			if( node is JsonValue jv && jv.TryGetValue( out string? s ) )
			{
				value = s;
				return true;
			}
			value = null;
			return false;
		}

		private static bool TryGetParamsObject( JsonObject request, out JsonObject? parameters )
		{
			if( !request.TryGetPropertyValue( "params", out JsonNode? raw ) || raw is null )
			{
				parameters = [];
				return true;
			}
			if( raw is JsonObject obj )
			{
				parameters = obj;
				return true;
			}
			parameters = null;
			return false;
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
			bool entered = false;
			try
			{
				await _writeLock.WaitAsync( token ).ConfigureAwait( false );
				entered = true;
				if( !pipe.IsConnected )
					return;
				await pipe.WriteAsync( bytes, token ).ConfigureAwait( false );
				await pipe.FlushAsync( token ).ConfigureAwait( false );
			}
			catch( IOException ) { }
			catch( ObjectDisposedException ) { }
			catch( OperationCanceledException ) when( token.IsCancellationRequested ) { }
			finally
			{
				if( entered )
				{
					try { _writeLock.Release(); }
					catch( ObjectDisposedException ) { }
				}
			}
		}

		private sealed class InFlightRequest( CancellationToken token, int? timeoutMs ) : IDisposable
		{
			private readonly Lock _gate = new();
			private readonly CancellationTokenSource _cts = CreateCts( token, timeoutMs );
			private bool _completed;
			private bool _cancelledByRequest;

			public CancellationToken Token => _cts.Token;

			public bool WasCancelledByRequest
			{
				get
				{
					lock( _gate )
						return _cancelledByRequest;
				}
			}

			public bool TryCancel( bool byRequest = false )
			{
				lock( _gate )
				{
					if( _completed || _cts.IsCancellationRequested )
						return false;
					if( byRequest )
						_cancelledByRequest = true;
					try { _cts.Cancel(); }
					catch( ObjectDisposedException )
					{
						_cancelledByRequest = false;
						return false;
					}
					return true;
				}
			}

			public void Dispose()
			{
				lock( _gate )
				{
					if( _completed )
						return;
					_completed = true;
					_cts.Dispose();
				}
			}

			private static CancellationTokenSource CreateCts( CancellationToken token, int? timeoutMs )
			{
				CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource( token );
				if( timeoutMs is > 0 )
					cts.CancelAfter( timeoutMs.Value );
				return cts;
			}
		}

		private sealed class EventSubscriptionPump : IAsyncDisposable
		{
			private const int ChannelCapacity = 2000;
			private readonly Channel<AutomationEvent> _channel;
			private readonly IDisposable _subscription;
			private readonly Task _pumpTask;
			private int _disposed;

			public EventSubscriptionPump( Connection conn, AutomationEventHub hub, string? prefix, CancellationToken token )
			{
				_channel = Channel.CreateBounded<AutomationEvent>( new BoundedChannelOptions( ChannelCapacity )
				{
					FullMode = BoundedChannelFullMode.DropOldest,
					SingleReader = true,
					SingleWriter = false,
				} );
				_subscription = hub.Subscribe( e =>
				{
					if( Volatile.Read( ref _disposed ) == 0 && ( prefix is null || e.Kind.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) ) )
						_channel.Writer.TryWrite( e );
				} );
				_pumpTask = Task.Run( () => PumpAsync( conn, token ), CancellationToken.None );
			}

			private async Task PumpAsync( Connection conn, CancellationToken token )
			{
				try
				{
					await foreach( AutomationEvent e in _channel.Reader.ReadAllAsync( token ).ConfigureAwait( false ) )
						await conn.SendNotificationAsync( "event", e.ToJson(), token ).ConfigureAwait( false );
				}
				catch( OperationCanceledException ) when( token.IsCancellationRequested ) { }
				catch( Exception ex )
				{
					HackLogger.Debug( "Automation", $"Bridge event pump stopped: {ex.Message}" );
				}
			}

			public async ValueTask DisposeAsync()
			{
				if( Interlocked.Exchange( ref _disposed, 1 ) != 0 )
					return;
				_subscription.Dispose();
				_channel.Writer.TryComplete();
				try { await _pumpTask.WaitAsync( TimeSpan.FromSeconds( 1 ) ).ConfigureAwait( false ); }
				catch { }
			}
		}
	}
}
