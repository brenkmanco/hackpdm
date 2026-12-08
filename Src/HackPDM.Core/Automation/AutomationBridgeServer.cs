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
	private const int ErrParse = -32700;
	private const int ErrInvalidRequest = -32600;
	private const int ErrMethodNotFound = -32601;
	private const int ErrInvalidParams = -32602;
	private const int ErrInternal = -32603;
	private const int ErrUnauthorized = -32001;
	private const int ErrNotInitialized = -32002;
	private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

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
			catch( Exception e )
			{
				if( e is IOException )
					HackLogger.Debug( "Automation", $"Bridge accept error: {e.Message}" );
				else
					HackLogger.Warn( "Automation", $"Bridge accept loop error: {e.Message}", e );
				try
				{
					await Task.Delay( e is IOException ? 500 : 1000, token ).ConfigureAwait( false );
				}
				catch( OperationCanceledException ) when( token.IsCancellationRequested )
				{
					break;
				}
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
		SafeCancel( _shutdown );
		await SafeWaitAsync( _acceptLoop, 2 ).ConfigureAwait( false );
		await SafeWaitAsync( Task.WhenAll( _connections.Values ), 2 ).ConfigureAwait( false );
		DeleteDiscoveryFile();
		_shutdown.Dispose();
	}

	private static void SafeCancel( CancellationTokenSource cts )
	{
		try
		{
			cts.Cancel();
		}
		catch( ObjectDisposedException )
		{
		}
	}

	private static async Task SafeWaitAsync( Task? task, int seconds )
	{
		if( task is null )
			return;
		try
		{
			await task.WaitAsync( TimeSpan.FromSeconds( seconds ) ).ConfigureAwait( false );
		}
		catch
		{
		}
	}

	internal void CleanupDiscoveryFile() => DeleteDiscoveryFile();

	private void DeleteDiscoveryFile()
	{
		lock( _discoveryGate )
		{
			AtomicFileStore.TryDelete( DiscoveryFile );
			AtomicFileStore.TryDelete( DiscoveryFile + ".tmp" );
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
				UnixFileMode? unixMode = OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite;
				AtomicFileStore.WriteAtomic( DiscoveryFile, info.ToJsonString( IndentedJson ), Encoding.UTF8, unixMode: unixMode );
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
				if( int.TryParse( stem, out int pid ) && pid != Environment.ProcessId && !IsProcessAlive( pid ) )
					AtomicFileStore.TryDelete( file );
			}
		}
		catch
		{
		}
	}

	private static bool IsProcessAlive( int pid )
	{
		try
		{
			using System.Diagnostics.Process p = System.Diagnostics.Process.GetProcessById( pid );
			return !p.HasExited;
		}
		catch
		{
			return false;
		}
	}

	private sealed class RpcErrorException( int code, string message ) : Exception( message )
	{
		public int Code { get; } = code;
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

					JsonObject request;
					try
					{
						request = ParseRequestLine( line );
					}
					catch( RpcErrorException e )
					{
						await SendErrorAsync( null, e.Code, e.Message, connToken ).ConfigureAwait( false );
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
				SafeCancel( connCts );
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
					await SafeWaitAsync( Task.WhenAll( pending ), 1 ).ConfigureAwait( false );

				await pipe.DisposeAsync().ConfigureAwait( false );
				_writeLock.Dispose();
				connCts.Dispose();
				HackLogger.Info( "Automation", $"Bridge connection #{id} ({_clientName}) closed" );
			}
		}

		private static JsonObject ParseRequestLine( string line )
		{
			if( line.Length > MaxLineBytes )
				throw new RpcErrorException( ErrInvalidRequest, "message too large" );
			try
			{
				return JsonNode.Parse( line ) as JsonObject
					?? throw new RpcErrorException( ErrInvalidRequest, "request must be a JSON object" );
			}
			catch( JsonException e )
			{
				throw new RpcErrorException( ErrParse, $"parse error: {e.Message}" );
			}
		}

		private async Task<bool> HandshakeAsync( JsonObject request, CancellationToken token )
		{
			JsonNode? reqId = request[ "id" ]?.DeepClone();
			try
			{
				const string InitRequired = "the first request must be 'initialize' with the token from the discovery file";
				if( OptionalString( request, "method", ErrNotInitialized, InitRequired ) != "initialize" )
					throw new RpcErrorException( ErrNotInitialized, InitRequired );
				JsonObject parameters = ParamsObject( request );
				string? supplied = OptionalString( parameters, "token" );
				if( supplied is null || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
					Encoding.UTF8.GetBytes( supplied ), Encoding.UTF8.GetBytes( server._options.Token ) ) )
				{
					HackLogger.Warn( "Automation", $"Bridge connection #{id} sent a wrong token; closing" );
					throw new RpcErrorException( ErrUnauthorized, "invalid token" );
				}
				string? clientName = OptionalString( parameters, "clientName" );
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
			catch( RpcErrorException e )
			{
				await SendErrorAsync( reqId, e.Code, e.Message, token ).ConfigureAwait( false );
				return false;
			}
		}

		private async Task HandleAsync( JsonObject request, CancellationToken token )
		{
			JsonNode? reqId = request[ "id" ]?.DeepClone();
			string? method = null;
			try
			{
				method = OptionalString( request, "method", ErrInvalidRequest );
				JsonObject parameters = ParamsObject( request );
				JsonNode? result = await DispatchAsync( method, reqId, parameters, token ).ConfigureAwait( false );
				if( result is not null )
					await SendResultAsync( reqId, result, token ).ConfigureAwait( false );
			}
			catch( RpcErrorException e )
			{
				await SendErrorAsync( reqId, e.Code, e.Message, token ).ConfigureAwait( false );
			}
			catch( OperationCanceledException ) when( token.IsCancellationRequested )
			{
			}
			catch( Exception e )
			{
				HackLogger.Warn( "Automation", $"Bridge request '{method}' failed: {e.Message}", e );
				await SendErrorAsync( reqId, ErrInternal, e.Message, token ).ConfigureAwait( false );
			}
		}

		private async Task<JsonNode?> DispatchAsync( string? method, JsonNode? reqId, JsonObject parameters, CancellationToken token )
		{
			switch( method )
			{
				case "ping":
					return new JsonObject { [ "pong" ] = true, [ "time" ] = DateTimeOffset.Now.ToString( "O" ) };

				case "commands.list":
				{
					string? category = OptionalString( parameters, "category" );
					string? search = OptionalString( parameters, "search" );
					JsonArray list = [ .. server._registry.List( category, search ).Select( i => (JsonNode)i.ToJson() ) ];
					return new JsonObject { [ "commands" ] = list };
				}

				case "commands.invoke":
					return await InvokeAsync( reqId, parameters, token ).ConfigureAwait( false );

				case "events.subscribe":
				{
					string? prefix = OptionalString( parameters, "kindPrefix" );
					EventSubscriptionPump next = new( this, server._registry.Events, prefix, _connCts?.Token ?? token );
					return await SwapSubscriptionAsync( next ).ConfigureAwait( false )
						? new JsonObject { [ "subscribed" ] = true, [ "lastSequence" ] = server._registry.Events.LastSequence }
						: null;
				}

				case "events.unsubscribe":
					await SwapSubscriptionAsync( null ).ConfigureAwait( false );
					return new JsonObject { [ "subscribed" ] = false };

				case "$/cancelRequest":
				{
					string? key = parameters[ "id" ]?.ToJsonString();
					bool found = key is not null
						&& _inFlight.TryGetValue( key, out InFlightRequest? req )
						&& req.TryCancel( byRequest: true );
					return new JsonObject { [ "cancelled" ] = found };
				}

				case "initialize":
					throw new RpcErrorException( ErrInvalidRequest, "already initialized" );

				default:
					throw new RpcErrorException( ErrMethodNotFound, $"method not found: {method}" );
			}
		}

		private async Task<JsonNode> InvokeAsync( JsonNode? reqId, JsonObject parameters, CancellationToken token )
		{
			string? name = OptionalString( parameters, "name", ErrInvalidParams, "'name' is required and must be a string" );
			if( string.IsNullOrEmpty( name ) )
				throw new RpcErrorException( ErrInvalidParams, "'name' is required and must be a string" );
			int? timeoutMs = OptionalPositiveInt( parameters, "timeoutMs" );
			string argsJson = parameters[ "arguments" ]?.ToJsonString() ?? "{}";

			InFlightRequest inFlight = new( token, timeoutMs );
			string? key = reqId?.ToJsonString();
			if( key is not null && !_inFlight.TryAdd( key, inFlight ) )
			{
				inFlight.Dispose();
				throw new RpcErrorException( ErrInvalidRequest, $"duplicate request id {key}" );
			}
			try
			{
				AutomationResult result = await server._registry
					.InvokeAsync( name, argsJson, _clientName, inFlight.Token )
					.ConfigureAwait( false );
				if( !result.Ok
					&& result.ErrorCode == AutomationErrorCodes.Cancelled
					&& timeoutMs is > 0
					&& !token.IsCancellationRequested
					&& inFlight.Token.IsCancellationRequested
					&& !inFlight.WasCancelledByRequest
					&& result.ElapsedMs >= timeoutMs.Value - 50 )
					result = result with { ErrorCode = AutomationErrorCodes.Timeout, ErrorMessage = $"timed out after {timeoutMs} ms" };
				return result.ToJson();
			}
			finally
			{
				if( key is not null )
					_inFlight.TryRemove( key, out _ );
				inFlight.Dispose();
			}
		}

		private async Task<bool> SwapSubscriptionAsync( EventSubscriptionPump? next )
		{
			EventSubscriptionPump? toDispose;
			bool accepted;
			lock( _subGate )
			{
				accepted = !( _closed && next is not null );
				toDispose = accepted ? _subscription : next;
				if( accepted )
					_subscription = next;
			}
			if( toDispose is not null )
				await toDispose.DisposeAsync().ConfigureAwait( false );
			return accepted;
		}

		private static string? OptionalString(
			JsonObject obj, string property, int errorCode = ErrInvalidParams, string? errorMessage = null )
		{
			if( !obj.TryGetPropertyValue( property, out JsonNode? node ) || node is null )
				return null;
			if( node is JsonValue jv && jv.TryGetValue( out string? s ) )
				return s;
			throw new RpcErrorException( errorCode, errorMessage ?? $"'{property}' must be a string" );
		}

		private static int? OptionalPositiveInt( JsonObject obj, string property )
		{
			if( !obj.TryGetPropertyValue( property, out JsonNode? raw ) || raw is null )
				return null;
			if( raw is not JsonValue v || !v.TryGetValue( out int ms ) )
				throw new RpcErrorException( ErrInvalidParams, $"'{property}' must be an integer" );
			if( ms <= 0 )
				throw new RpcErrorException( ErrInvalidParams, $"'{property}' must be a positive integer" );
			return ms;
		}

		private static JsonObject ParamsObject( JsonObject request )
		{
			if( !request.TryGetPropertyValue( "params", out JsonNode? raw ) || raw is null )
				return [];
			return raw as JsonObject ?? throw new RpcErrorException( ErrInvalidParams, "'params' must be a JSON object" );
		}

		private Task SendResultAsync( JsonNode? reqId, JsonNode result, CancellationToken token )
			=> reqId is null ? Task.CompletedTask : WriteAsync( Rpc( reqId, "result", result ), token );

		private Task SendErrorAsync( JsonNode? reqId, int code, string message, CancellationToken token )
			=> WriteAsync( Rpc( reqId, "error", new JsonObject { [ "code" ] = code, [ "message" ] = message } ), token );

		private Task SendNotificationAsync( string method, JsonNode @params, CancellationToken token )
			=> WriteAsync( new JsonObject { [ "jsonrpc" ] = "2.0", [ "method" ] = method, [ "params" ] = @params }, token );

		private static JsonObject Rpc( JsonNode? reqId, string key, JsonNode value )
			=> new() { [ "jsonrpc" ] = "2.0", [ "id" ] = reqId?.DeepClone(), [ key ] = value };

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

		private sealed class InFlightRequest : IDisposable
		{
			private readonly Lock _gate = new();
			private readonly CancellationTokenSource _cts;
			private bool _completed;
			private bool _cancelledByRequest;

			public InFlightRequest( CancellationToken token, int? timeoutMs )
			{
				_cts = CancellationTokenSource.CreateLinkedTokenSource( token );
				if( timeoutMs is > 0 )
					_cts.CancelAfter( timeoutMs.Value );
			}

			public CancellationToken Token => _cts.Token;
			public bool WasCancelledByRequest => Volatile.Read( ref _cancelledByRequest );

			public bool TryCancel( bool byRequest = false )
			{
				lock( _gate )
				{
					if( _completed || _cts.IsCancellationRequested )
						return false;
					if( byRequest )
						Volatile.Write( ref _cancelledByRequest, true );
					try
					{
						_cts.Cancel();
						return true;
					}
					catch( ObjectDisposedException )
					{
						Volatile.Write( ref _cancelledByRequest, false );
						return false;
					}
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
				await SafeWaitAsync( _pumpTask, 1 ).ConfigureAwait( false );
			}
		}
	}
}
