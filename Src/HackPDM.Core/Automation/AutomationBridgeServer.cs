using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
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

	internal const int MaxPreAuthLineBytes = 64 * 1024;
	internal const int MaxLineBytes = 32 * 1024 * 1024;
	internal const int MaxGlobalConcurrentRequests = 64;
	private const int DefaultMaxLineBytes = MaxLineBytes;
	private const int DefaultMaxConnections = 8;
	private const int DefaultMaxConcurrentRequests = 16;
	private static readonly TimeSpan DefaultHandshakeTimeout = TimeSpan.FromSeconds( 10 );
	private const int ErrParse = -32700;
	private const int ErrInvalidRequest = -32600;
	private const int ErrMethodNotFound = -32601;
	private const int ErrInvalidParams = -32602;
	private const int ErrInternal = -32603;
	private const int ErrUnauthorized = -32001;
	private const int ErrNotInitialized = -32002;
	private const int ErrTooManyRequests = -32003;
	private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

	private readonly AutomationRegistry _registry;
	private readonly AutomationOptions _options;
	private readonly string _discoveryDirectory;
	private readonly int _maxLineBytes;
	private readonly int _maxConnections;
	private readonly int _maxConcurrentRequests;
	private readonly TimeSpan _handshakeTimeout;
	private readonly CancellationTokenSource _shutdown = new();
	private readonly SemaphoreSlim _connectionSlots;
	private readonly SemaphoreSlim _globalInvokeSlots;
	private readonly ConcurrentDictionary<int, Task> _connections = new();
	private readonly Lock _lifecycleGate = new();
	private readonly Lock _discoveryGate = new();
	private Task? _acceptLoop;
	private Task? _disposeTask;
	private Task? _deferredResourceCleanup;
	private int _connectionIds;
	private bool _started;
	private int _disposed;

	public AutomationBridgeServer( AutomationRegistry registry, AutomationOptions options )
		: this( registry, options, AutomationOptions.DiscoveryDirectory )
	{
	}

	internal AutomationBridgeServer(
		AutomationRegistry registry,
		AutomationOptions options,
		string discoveryDirectory,
		int maxLineBytes = DefaultMaxLineBytes,
		int maxConnections = DefaultMaxConnections,
		int maxConcurrentRequests = DefaultMaxConcurrentRequests,
		TimeSpan? handshakeTimeout = null,
		int maxGlobalConcurrentRequests = MaxGlobalConcurrentRequests )
	{
		ArgumentNullException.ThrowIfNull( registry );
		ArgumentNullException.ThrowIfNull( options );
		ArgumentException.ThrowIfNullOrWhiteSpace( discoveryDirectory );
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero( maxLineBytes );
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero( maxConnections );
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero( maxConcurrentRequests );
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero( maxGlobalConcurrentRequests );
		TimeSpan effectiveHandshakeTimeout = handshakeTimeout ?? DefaultHandshakeTimeout;
		ArgumentOutOfRangeException.ThrowIfLessThanOrEqual( effectiveHandshakeTimeout, TimeSpan.Zero );

		this._registry = registry;
		this._options = options;
		this._discoveryDirectory = discoveryDirectory;
		this._maxLineBytes = maxLineBytes;
		this._maxConnections = maxConnections;
		this._maxConcurrentRequests = maxConcurrentRequests;
		this._handshakeTimeout = effectiveHandshakeTimeout;
		this._connectionSlots = new SemaphoreSlim( maxConnections, maxConnections );
		this._globalInvokeSlots = new SemaphoreSlim( maxGlobalConcurrentRequests, maxGlobalConcurrentRequests );
		this.DiscoveryFile = Path.Combine( discoveryDirectory, $"bridge-{Environment.ProcessId}.json" );
	}

	public string PipeName => _options.PipeName;

	/// <summary>Path of this run's discovery file.</summary>
	public string DiscoveryFile { get; }

	public int ActiveConnections => _connections.Count;

	/// <summary>Starts accepting connections in the background and writes the discovery file.</summary>
	public void Start()
	{
		lock( this._lifecycleGate ) {
			ObjectDisposedException.ThrowIf( Volatile.Read( ref this._disposed ) != 0, this );
			if( this._started ) {
				return;
			}
			this._started = true;
			CancellationToken shutdownToken = this._shutdown.Token;
			this._acceptLoop = Task.Run( () => this.AcceptLoopAsync( shutdownToken ) );
		}

		if( Volatile.Read( ref this._disposed ) != 0 ) {
			this.DeleteDiscoveryFile();
			return;
		}

		CleanStaleDiscoveryFiles( this._discoveryDirectory );
		this.WriteDiscoveryFile();

		if( Volatile.Read( ref this._disposed ) != 0 ) {
			this.DeleteDiscoveryFile();
			return;
		}

		HackLogger.Info( "Automation", $"Automation bridge listening on pipe '{this.PipeName}' (discovery: {this.DiscoveryFile})" );
		this._registry.Events.Publish( "bridge.started", new { pipe = this.PipeName, protocolVersion = ProtocolVersion } );
	}

	private async Task AcceptLoopAsync( CancellationToken token )
	{
		while( !token.IsCancellationRequested )
		{
			NamedPipeServerStream? pipe = null;
			bool slotAcquired = false;
			bool slotHandedOff = false;
			try
			{
				await this._connectionSlots.WaitAsync( token ).ConfigureAwait( false );
				slotAcquired = true;
				pipe = new NamedPipeServerStream(
					this.PipeName, PipeDirection.InOut, this._maxConnections, PipeTransmissionMode.Byte,
					PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly );
				await pipe.WaitForConnectionAsync( token ).ConfigureAwait( false );
				int id = Interlocked.Increment( ref this._connectionIds );
				NamedPipeServerStream connected = pipe;
				pipe = null;
				TaskCompletionSource gate = new( TaskCreationOptions.RunContinuationsAsynchronously );
				this._connections[ id ] = Task.Run( async () =>
				{
					await gate.Task.ConfigureAwait( false );
					try
					{
						await new Connection( this, connected, id ).RunAsync( token ).ConfigureAwait( false );
					}
					finally
					{
						this._connections.TryRemove( id, out _ );
						AutomationSafe.RunQuiet( () => this._connectionSlots.Release() );
					}
				}, CancellationToken.None );
				slotHandedOff = true;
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
				if( slotAcquired && !slotHandedOff )
					AutomationSafe.RunQuiet( () => this._connectionSlots.Release() );
			}
		}
	}

	public ValueTask DisposeAsync()
	{
		Task? existingDisposeTask;
		Task? acceptLoop = null;
		TaskCompletionSource? disposeTcs = null;
		lock( this._lifecycleGate ) {
			if( this._disposeTask is not null ) {
				existingDisposeTask = this._disposeTask;
			} else {
				Volatile.Write( ref this._disposed, 1 );
				acceptLoop = this._acceptLoop;
				disposeTcs = new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
				this._disposeTask = disposeTcs.Task;
				existingDisposeTask = null;
			}
		}

		if( existingDisposeTask is not null ) {
			return new ValueTask( existingDisposeTask );
		}

		return new ValueTask( this.DisposeCoreAsync( acceptLoop, disposeTcs! ) );
	}

	private async Task DisposeCoreAsync( Task? acceptLoop, TaskCompletionSource disposeTcs )
	{
		try {
			this.DeleteDiscoveryFile();
			AutomationSafe.RunQuiet( this._shutdown.Cancel );
			await AutomationSafe.WaitQuietAsync( acceptLoop, 2 ).ConfigureAwait( false );
			Task connectionsTask = Task.WhenAll( this._connections.Values );
			await AutomationSafe.WaitQuietAsync( connectionsTask, 2 ).ConfigureAwait( false );
			this.DeleteDiscoveryFile();
			if( ( acceptLoop is null || acceptLoop.IsCompleted ) && connectionsTask.IsCompleted ) {
				this._connectionSlots.Dispose();
				this._globalInvokeSlots.Dispose();
				this._shutdown.Dispose();
			} else {
				Task drainTask = acceptLoop is null
					? connectionsTask
					: Task.WhenAll( acceptLoop, connectionsTask );
				this._deferredResourceCleanup = drainTask.ContinueWith(
					static ( _, state ) => {
						AutomationBridgeServer self = (AutomationBridgeServer)state!;
						AutomationSafe.RunQuiet( self._connectionSlots.Dispose );
						AutomationSafe.RunQuiet( self._globalInvokeSlots.Dispose );
						AutomationSafe.RunQuiet( self._shutdown.Dispose );
					},
					this,
					CancellationToken.None,
					TaskContinuationOptions.ExecuteSynchronously,
					TaskScheduler.Default );
			}
		} finally {
			disposeTcs.TrySetResult();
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
				bool isWin = OperatingSystem.IsWindows();
				if( !isWin && !Directory.Exists( this._discoveryDirectory ) )
					Directory.CreateDirectory( this._discoveryDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute );
				string? unixSocketPath = isWin
					? null
					: Path.IsPathRooted( this.PipeName )
						? this.PipeName
						: Path.Combine( Path.GetTempPath(), $"CoreFxPipe_{this.PipeName}" );
				JsonObject info = new()
				{
					[ "protocol" ] = "hackpdm-automation",
					[ "protocolVersion" ] = ProtocolVersion,
					[ "clientVersion" ] = Pdm.ClientUpdate.CurrentText,
					[ "pid" ] = Environment.ProcessId,
					[ "pipeName" ] = PipeName,
					[ "unixSocketPath" ] = unixSocketPath,
					[ "windowsPipePath" ] = isWin ? $@"\\.\pipe\{PipeName}" : null,
					[ "token" ] = _options.Token,
					[ "framing" ] = "ndjson",
					[ "startedAt" ] = DateTimeOffset.Now.ToString( "O" ),
					[ "policy" ] = new JsonObject
					{
						[ "readOnly" ] = _options.Policy.ReadOnly,
						[ "allowDestructive" ] = _options.Policy.AllowDestructive,
						[ "denied" ] = AutomationJson.ToValueArray( _options.Policy.Denied ),
					},
				};
				UnixFileMode? unixMode = isWin ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite;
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
		=> AutomationSafe.RunQuiet( () =>
		{
			if( !Directory.Exists( discoveryDirectory ) )
				return;
			foreach( string file in Directory.EnumerateFiles( discoveryDirectory, "bridge-*.json" ) )
			{
				string stem = Path.GetFileNameWithoutExtension( file )[ "bridge-".Length.. ];
				if( int.TryParse( stem, out int pid ) && pid != Environment.ProcessId && !IsProcessAlive( pid ) )
					AtomicFileStore.TryDelete( file );
			}
		} );

	private static bool IsProcessAlive( int pid )
		=> AutomationSafe.TryGet( () =>
		{
			using Process p = Process.GetProcessById( pid );
			return !p.HasExited;
		} );

	private sealed class RpcErrorException( int code, string message ) : Exception( message )
	{
		public int Code { get; } = code;
	}

	private sealed class FrameTooLargeException( int maxBytes )
		: Exception( $"message too large (limit {maxBytes} bytes)" );

	private sealed class Connection( AutomationBridgeServer server, NamedPipeServerStream pipe, int id )
	{
		private readonly SemaphoreSlim _writeLock = new( 1, 1 );
		private readonly SemaphoreSlim _requestSlots = new( server._maxConcurrentRequests, server._maxConcurrentRequests );
		private readonly SemaphoreSlim _unsubscribeSlot = new( 1, 1 );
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
			this._connCts = connCts;
			CancellationToken connToken = connCts.Token;
			CancellationTokenSource? handshakeCts = CancellationTokenSource.CreateLinkedTokenSource( connToken );
			handshakeCts.CancelAfter( server._handshakeTimeout );
			List<Task> pending = [];
			try
			{
				BoundedLineReader reader = new( pipe, server._maxLineBytes );
				while( !connToken.IsCancellationRequested && pipe.IsConnected )
				{
					CancellationToken readToken = this._authenticated ? connToken : handshakeCts!.Token;
					int lineLimit = this._authenticated ? server._maxLineBytes : Math.Min( server._maxLineBytes, MaxPreAuthLineBytes );
					string? line;
					try
					{
						line = await reader.ReadLineAsync( lineLimit, readToken ).ConfigureAwait( false );
					}
					catch( OperationCanceledException ) when( !this._authenticated && handshakeCts is { IsCancellationRequested: true } && !connToken.IsCancellationRequested )
					{
						HackLogger.Warn( "Automation", $"Bridge connection #{id} timed out waiting for initialize; closing" );
						await this.SendErrorAsync( null, ErrUnauthorized, "handshake timed out", connToken ).ConfigureAwait( false );
						break;
					}
					catch( FrameTooLargeException e )
					{
						await this.SendErrorAsync( null, ErrInvalidRequest, e.Message, connToken ).ConfigureAwait( false );
						break;
					}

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
						await this.SendErrorAsync( null, e.Code, e.Message, connToken ).ConfigureAwait( false );
						if( !this._authenticated )
							break;
						continue;
					}

					if( !this._authenticated )
					{
						// the handshake runs inline so nothing else can slip in before it
						if( !await this.HandshakeAsync( request, handshakeCts!.Token ).ConfigureAwait( false ) )
							break;
						handshakeCts!.Dispose();
						handshakeCts = null;
						continue;
					}

					pending.RemoveAll( static t => t.IsCompleted );
					string? method = request[ "method" ] is JsonValue mv && mv.TryGetValue( out string? m ) ? m : null;
					if( string.Equals( method, "$/cancelRequest", StringComparison.Ordinal ) )
					{
						JsonNode? reqId = request[ "id" ]?.DeepClone();
						JsonObject cancelParams;
						try
						{
							cancelParams = ParamsObject( request );
						}
						catch( RpcErrorException e )
						{
							await this.SendErrorAsync( reqId, e.Code, e.Message, connToken ).ConfigureAwait( false );
							continue;
						}
						bool cancelled = cancelParams[ "id" ]?.ToJsonString() is { } key
							&& this._inFlight.TryGetValue( key, out InFlightRequest? req )
							&& req.TryCancel( byRequest: true );
						await this.SendResultAsync( reqId, new JsonObject { [ "cancelled" ] = cancelled }, connToken ).ConfigureAwait( false );
						continue;
					}

					if( string.Equals( method, "events.unsubscribe", StringComparison.Ordinal ) )
					{
						JsonNode? reqId = request[ "id" ]?.DeepClone();
						try
						{
							_ = ParamsObject( request );
						}
						catch( RpcErrorException e )
						{
							await this.SendErrorAsync( reqId, e.Code, e.Message, connToken ).ConfigureAwait( false );
							continue;
						}
						if( !this._unsubscribeSlot.Wait( 0 ) )
						{
							await this.SendErrorAsync( reqId, ErrTooManyRequests, "unsubscribe already in progress", connToken ).ConfigureAwait( false );
							continue;
						}
						pending.Add( this.RunUnsubscribeAsync( reqId, connToken ) );
						continue;
					}

					if( !this._requestSlots.Wait( 0 ) )
					{
						JsonNode? reqId = request[ "id" ]?.DeepClone();
						await this.SendErrorAsync( reqId, ErrTooManyRequests, "too many concurrent requests", connToken ).ConfigureAwait( false );
						continue;
					}
					if( !server._globalInvokeSlots.Wait( 0 ) )
					{
						ReleaseSlot( this._requestSlots );
						JsonNode? reqId = request[ "id" ]?.DeepClone();
						await this.SendErrorAsync( reqId, ErrTooManyRequests, "too many concurrent requests", connToken ).ConfigureAwait( false );
						continue;
					}

					pending.Add( this.HandleAsync( request, connToken, releaseSlot: true ) );
				}
			}
			catch( Exception e ) when(
				e is IOException
				|| ( e is OperationCanceledException && ( connToken.IsCancellationRequested || ( !this._authenticated && handshakeCts is { IsCancellationRequested: true } ) ) ) )
			{
			}
			catch( Exception e )
			{
				HackLogger.Warn( "Automation", $"Bridge connection #{id} failed: {e.Message}", e );
			}
			finally
			{
				handshakeCts?.Dispose();
				AutomationSafe.RunQuiet( connCts.Cancel );
				foreach( InFlightRequest req in this._inFlight.Values )
					req.TryCancel();
				await this.SwapSubscriptionAsync( null, close: true ).ConfigureAwait( false );
				if( pending.Count > 0 )
					await AutomationSafe.WaitQuietAsync( Task.WhenAll( pending ), 1 ).ConfigureAwait( false );
				await pipe.DisposeAsync().ConfigureAwait( false );
				if( pending.All( static t => t.IsCompleted ) )
				{
					this._unsubscribeSlot.Dispose();
					this._requestSlots.Dispose();
					this._writeLock.Dispose();
					connCts.Dispose();
				}
				HackLogger.Info( "Automation", $"Bridge connection #{id} ({this._clientName}) closed" );
			}
		}

		private static void ReleaseSlot( SemaphoreSlim semaphore )
		{
			try
			{
				semaphore.Release();
			}
			catch( ObjectDisposedException )
			{
			}
		}

		private async Task RunUnsubscribeAsync( JsonNode? reqId, CancellationToken token )
		{
			try
			{
				await this.SwapSubscriptionAsync( null ).ConfigureAwait( false );
				await this.SendResultAsync( reqId, new JsonObject { [ "subscribed" ] = false }, token ).ConfigureAwait( false );
			}
			catch( OperationCanceledException ) when( token.IsCancellationRequested )
			{
			}
			catch( Exception e )
			{
				HackLogger.Warn( "Automation", $"Bridge request 'events.unsubscribe' failed: {e.Message}", e );
				await this.SendErrorAsync( reqId, ErrInternal, e.Message, token ).ConfigureAwait( false );
			}
			finally
			{
				ReleaseSlot( this._unsubscribeSlot );
			}
		}

		private static JsonObject ParseRequestLine( string line )
		{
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
				if( supplied is null || !CryptographicOperations.FixedTimeEquals(
					Encoding.UTF8.GetBytes( supplied ), Encoding.UTF8.GetBytes( server._options.Token ) ) )
				{
					HackLogger.Warn( "Automation", $"Bridge connection #{id} sent a wrong token; closing" );
					throw new RpcErrorException( ErrUnauthorized, "invalid token" );
				}
				_authenticated = true;
				if( OptionalString( parameters, "clientName" ) is { Length: > 0 } name )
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

		private async Task HandleAsync( JsonObject request, CancellationToken token, bool releaseSlot )
		{
			JsonNode? reqId = request[ "id" ]?.DeepClone();
			string? method = null;
			try
			{
				method = OptionalString( request, "method", ErrInvalidRequest );
				JsonNode? result = await this.DispatchAsync( method, reqId, ParamsObject( request ), token ).ConfigureAwait( false );
				if( result is not null )
					await this.SendResultAsync( reqId, result, token ).ConfigureAwait( false );
			}
			catch( RpcErrorException e )
			{
				await this.SendErrorAsync( reqId, e.Code, e.Message, token ).ConfigureAwait( false );
			}
			catch( OperationCanceledException ) when( token.IsCancellationRequested )
			{
			}
			catch( Exception e )
			{
				HackLogger.Warn( "Automation", $"Bridge request '{method}' failed: {e.Message}", e );
				await this.SendErrorAsync( reqId, ErrInternal, e.Message, token ).ConfigureAwait( false );
			}
			finally
			{
				if( releaseSlot )
				{
					ReleaseSlot( server._globalInvokeSlots );
					ReleaseSlot( this._requestSlots );
				}
			}
		}

		private async Task<JsonNode?> DispatchAsync( string? method, JsonNode? reqId, JsonObject parameters, CancellationToken token )
			=> method switch
			{
				"ping" => new JsonObject { [ "pong" ] = true, [ "time" ] = DateTimeOffset.Now.ToString( "O" ) },
				"commands.list" => new JsonObject
				{
					[ "commands" ] = AutomationJson.ToJsonArray( server._registry
						.List( OptionalString( parameters, "category" ), OptionalString( parameters, "search" ) )
						.Select( static i => (JsonNode)i.ToJson() ) ),
				},
				"commands.invoke" => await InvokeAsync( reqId, parameters, token ).ConfigureAwait( false ),
				"events.subscribe" => await SubscribeAsync( parameters, token ).ConfigureAwait( false ),
				"events.unsubscribe" => await UnsubscribeAsync().ConfigureAwait( false ),
				"$/cancelRequest" => new JsonObject
				{
					[ "cancelled" ] = parameters[ "id" ]?.ToJsonString() is { } key
						&& _inFlight.TryGetValue( key, out InFlightRequest? req )
						&& req.TryCancel( byRequest: true ),
				},
				"initialize" => throw new RpcErrorException( ErrInvalidRequest, "already initialized" ),
				_ => throw new RpcErrorException( ErrMethodNotFound, $"method not found: {method}" ),
			};

		private async Task<JsonNode> UnsubscribeAsync()
		{
			await SwapSubscriptionAsync( null ).ConfigureAwait( false );
			return new JsonObject { [ "subscribed" ] = false };
		}

		private async Task<JsonNode?> SubscribeAsync( JsonObject parameters, CancellationToken token )
		{
			EventSubscriptionPump next = new(
				this, server._registry.Events, OptionalString( parameters, "kindPrefix" ), _connCts?.Token ?? token );
			return await SwapSubscriptionAsync( next ).ConfigureAwait( false )
				? new JsonObject { [ "subscribed" ] = true, [ "lastSequence" ] = server._registry.Events.LastSequence }
				: null;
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
				{
					result = result with { ErrorCode = AutomationErrorCodes.Timeout, ErrorMessage = $"timed out after {timeoutMs} ms" };
				}
				return result.ToJson();
			}
			finally
			{
				if( key is not null )
					_inFlight.TryRemove( key, out _ );
				inFlight.Dispose();
			}
		}

		private async Task<bool> SwapSubscriptionAsync( EventSubscriptionPump? next, bool close = false )
		{
			EventSubscriptionPump? toDispose;
			bool accepted;
			lock( _subGate )
			{
				if( close )
					_closed = true;
				accepted = !( _closed && next is not null );
				toDispose = accepted ? _subscription : next;
				if( accepted )
					_subscription = next;
			}
			if( toDispose is not null )
				await toDispose.DisposeAsync().ConfigureAwait( false );
			return accepted;
		}

		private static bool TryProp( JsonObject obj, string property, out JsonNode node )
		{
			if( obj.TryGetPropertyValue( property, out JsonNode? raw ) && raw is not null )
			{
				node = raw;
				return true;
			}
			node = null!;
			return false;
		}

		private static string? OptionalString(
			JsonObject obj, string property, int errorCode = ErrInvalidParams, string? errorMessage = null )
			=> !TryProp( obj, property, out JsonNode node ) ? null
				: node is JsonValue jv && jv.TryGetValue( out string? s ) ? s
				: throw new RpcErrorException( errorCode, errorMessage ?? $"'{property}' must be a string" );

		private static int? OptionalPositiveInt( JsonObject obj, string property )
		{
			if( !TryProp( obj, property, out JsonNode raw ) )
				return null;
			if( raw is not JsonValue v || !v.TryGetValue( out int ms ) )
				throw new RpcErrorException( ErrInvalidParams, $"'{property}' must be an integer" );
			return ms > 0 ? ms : throw new RpcErrorException( ErrInvalidParams, $"'{property}' must be a positive integer" );
		}

		private static JsonObject ParamsObject( JsonObject request )
			=> !TryProp( request, "params", out JsonNode raw ) ? []
				: raw as JsonObject ?? throw new RpcErrorException( ErrInvalidParams, "'params' must be a JSON object" );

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
			catch( Exception e ) when( e is IOException or ObjectDisposedException
				|| ( e is OperationCanceledException && token.IsCancellationRequested ) )
			{
			}
			finally
			{
				if( entered )
					AutomationSafe.RunQuiet( () => _writeLock.Release() );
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
					_cts.Cancel();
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
					if( Volatile.Read( ref _disposed ) == 0
						&& ( prefix is null || e.Kind.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) ) )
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
				catch( OperationCanceledException ) when( token.IsCancellationRequested )
				{
				}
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
				await AutomationSafe.WaitQuietAsync( _pumpTask, 1 ).ConfigureAwait( false );
			}
		}
	}

	private sealed class BoundedLineReader( Stream stream, int maxLineBytes )
	{
		private readonly byte[] _buffer = new byte[ Math.Min( 64 * 1024, Math.Max( 1024, maxLineBytes + 1 ) ) ];
		private int _pos;
		private int _len;

		public async ValueTask<string?> ReadLineAsync( int maxBytes, CancellationToken token )
		{
			MemoryStream? overflow = null;
			try
			{
				while( true )
				{
					if( this._pos < this._len )
					{
						ReadOnlySpan<byte> available = this._buffer.AsSpan( this._pos, this._len - this._pos );
						int nlIndex = available.IndexOf( (byte)'\n' );
						if( nlIndex >= 0 )
						{
							long totalBytes = ( overflow?.Length ?? 0 ) + nlIndex;
							if( totalBytes > maxBytes )
								throw new FrameTooLargeException( maxBytes );

							if( overflow is null )
							{
								ReadOnlySpan<byte> lineBytes = available[ ..nlIndex ];
								if( lineBytes.Length > 0 && lineBytes[ ^1 ] == (byte)'\r' )
									lineBytes = lineBytes[ ..^1 ];
								this._pos += nlIndex + 1;
								return Encoding.UTF8.GetString( lineBytes );
							}

							if( nlIndex > 0 )
								overflow.Write( available[ ..nlIndex ] );
							this._pos += nlIndex + 1;
							return DecodeAndTrimCr( overflow );
						}

						long newTotal = ( overflow?.Length ?? 0 ) + available.Length;
						if( newTotal > maxBytes )
							throw new FrameTooLargeException( maxBytes );

						overflow ??= new MemoryStream( Math.Min( Math.Max( 256, available.Length * 2 ), maxBytes ) );
						overflow.Write( available );
						this._pos = 0;
						this._len = 0;
					}

					this._pos = 0;
					this._len = await stream.ReadAsync( this._buffer.AsMemory(), token ).ConfigureAwait( false );
					if( this._len == 0 )
						return overflow is null || overflow.Length == 0 ? null : DecodeAndTrimCr( overflow );
				}
			}
			finally
			{
				overflow?.Dispose();
			}
		}

		private static string DecodeAndTrimCr( MemoryStream overflow )
		{
			if( overflow.TryGetBuffer( out ArraySegment<byte> seg ) )
			{
				ReadOnlySpan<byte> span = seg.AsSpan();
				if( span.Length > 0 && span[ ^1 ] == (byte)'\r' )
					span = span[ ..^1 ];
				return Encoding.UTF8.GetString( span );
			}

			byte[] arr = overflow.ToArray();
			int len = arr.Length > 0 && arr[ ^1 ] == (byte)'\r' ? arr.Length - 1 : arr.Length;
			return Encoding.UTF8.GetString( arr, 0, len );
		}
	}
}