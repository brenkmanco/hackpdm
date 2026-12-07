using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

using HackPDM.Core.Configuration;

namespace HackPDM.Core.Automation;

/// <summary>What automation callers may do. Set once by the host (see <see cref="AutomationOptions"/>).</summary>
public sealed record AutomationPolicy
{
	/// <summary>Only commands with <see cref="AutomationHints.ReadOnly"/> may run.</summary>
	public bool ReadOnly { get; init; }

	/// <summary>Commands with <see cref="AutomationHints.Destructive"/> may run.</summary>
	public bool AllowDestructive { get; init; } = true;

	/// <summary>Command names or <c>category.*</c> patterns that are refused even when otherwise allowed.</summary>
	public IReadOnlySet<string> Denied { get; init; } = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

	public static AutomationPolicy Default { get; } = new();

	public string? Refusal( AutomationCommandInfo info )
	{
		if( IsDenied( info.Name ) )
			return $"'{info.Name}' is disabled by the automation policy";
		if( ReadOnly && !info.IsReadOnly )
			return $"'{info.Name}' changes state and automation is in read-only mode";
		if( !AllowDestructive && info.IsDestructive )
			return $"'{info.Name}' is destructive and destructive commands are disabled";
		return null;
	}

	private bool IsDenied( string name )
	{
		if( Denied is null || Denied.Count == 0 )
			return false;
		if( Denied.Contains( name ) )
			return true;
		foreach( string pattern in Denied )
		{
			if( pattern.EndsWith( ".*", StringComparison.Ordinal ) )
			{
				if( name.StartsWith( pattern[ ..^1 ], StringComparison.OrdinalIgnoreCase ) )
					return true;
			}
			else if( string.Equals( pattern, name, StringComparison.OrdinalIgnoreCase ) )
			{
				return true;
			}
		}
		return false;
	}
}

/// <summary>
/// The single catalog of everything an external agent can do in the client. Commands are registered by the core
/// (<see cref="CoreAutomationCommands"/>) and by the desktop app (UI commands), then listed/invoked by a transport
/// such as <see cref="AutomationBridgeServer"/> or an in-process plugin.
/// </summary>
/// <remarks>
/// Thread-safe. <see cref="InvokeAsync(string, AutomationArgs, string, CancellationToken)"/> never throws for command
/// failures; it returns an <see cref="AutomationResult"/> with an error code instead.
/// </remarks>
public sealed class AutomationRegistry
{
	private static readonly Lazy<AutomationRegistry> SharedInstance = new( static () => new AutomationRegistry(), LazyThreadSafetyMode.ExecutionAndPublication );
	private readonly Lock _gate = new();
	private readonly Dictionary<string, IAutomationCommand> _commands = new( StringComparer.OrdinalIgnoreCase );
	private volatile AutomationPolicy _policy = AutomationPolicy.Default;
	private volatile Func<bool> _isLoggedIn = static () => Odoo.OdooDefaults.Instance.OdooId > 0;
	private volatile Func<bool> _isUiAvailable = static () => false;

	public AutomationRegistry( AutomationEventHub? events = null )
	{
		Events = events ?? new AutomationEventHub();
		RegisterBuiltIns();
	}

	/// <summary>The process-wide registry the desktop app fills at startup.</summary>
	public static AutomationRegistry Shared => SharedInstance.Value;

	public AutomationEventHub Events { get; }

	public AutomationPolicy Policy
	{
		get => _policy;
		set => _policy = value ?? AutomationPolicy.Default;
	}

	/// <summary>Reports whether a signed-in Odoo session exists; checked before <see cref="AutomationHints.RequiresLogin"/> commands.</summary>
	public Func<bool> IsLoggedIn
	{
		get => _isLoggedIn;
		set => _isLoggedIn = value ?? ( static () => false );
	}

	/// <summary>Reports whether the desktop UI is up; checked before <see cref="AutomationHints.RequiresUi"/> commands.</summary>
	public Func<bool> IsUiAvailable
	{
		get => _isUiAvailable;
		set => _isUiAvailable = value ?? ( static () => false );
	}

	/// <summary>Raised after every invocation (for auditing).</summary>
	public event Action<AutomationCommandInfo, AutomationContext, AutomationResult>? Invoked;

	public int Count
	{
		get { lock( _gate ) return _commands.Count; }
	}

	public void Register( IAutomationCommand command )
	{
		ValidateName( command.Info.Name );
		lock( _gate )
			_commands[ command.Info.Name ] = command;
	}

	public IAutomationCommand Register(
		string name,
		string title,
		string description,
		Action<SchemaBuilder>? schema,
		AutomationHints hints,
		Func<AutomationArgs, AutomationContext, CancellationToken, Task<object?>> handler )
	{
		SchemaBuilder builder = new();
		schema?.Invoke( builder );
		string category = name.Contains( '.' ) ? name[ ..name.IndexOf( '.' ) ] : "general";
		DelegateAutomationCommand command = new( new( name, title, description, category, builder.Build(), hints ), handler );
		Register( command );
		return command;
	}

	/// <summary>Async overload for handlers returning a concrete type.</summary>
	public IAutomationCommand Register<T>(
		string name,
		string title,
		string description,
		Action<SchemaBuilder>? schema,
		AutomationHints hints,
		Func<AutomationArgs, AutomationContext, CancellationToken, Task<T>> handler )
		=> Register( name, title, description, schema, hints, async ( a, c, t ) => (object?)await handler( a, c, t ).ConfigureAwait( false ) );

	/// <summary>Synchronous-handler overload.</summary>
	public IAutomationCommand Register(
		string name,
		string title,
		string description,
		Action<SchemaBuilder>? schema,
		AutomationHints hints,
		Func<AutomationArgs, AutomationContext, object?> handler )
		=> Register( name, title, description, schema, hints, ( a, c, _ ) => Task.FromResult( handler( a, c ) ) );

	public bool Unregister( string name )
	{
		lock( _gate )
			return _commands.Remove( name );
	}

	public bool TryGet( string name, out IAutomationCommand command )
	{
		lock( _gate )
			return _commands.TryGetValue( name, out command! );
	}

	public IReadOnlyList<AutomationCommandInfo> List( string? category = null, string? search = null )
	{
		IAutomationCommand[] all;
		lock( _gate )
			all = [ .. _commands.Values ];
		return all
			.Select( c => c.Info )
			.Where( i => category is null || string.Equals( i.Category, category, StringComparison.OrdinalIgnoreCase ) )
			.Where( i => search is null
				|| i.Name.Contains( search, StringComparison.OrdinalIgnoreCase )
				|| i.Title.Contains( search, StringComparison.OrdinalIgnoreCase )
				|| i.Description.Contains( search, StringComparison.OrdinalIgnoreCase ) )
			.OrderBy( i => i.Name, StringComparer.Ordinal )
			.ToList();
	}

	public Task<AutomationResult> InvokeAsync( string name, string? argumentsJson, string caller = "in-process", CancellationToken token = default )
	{
		AutomationArgs args;
		try { args = AutomationArgs.Parse( argumentsJson ); }
		catch( Exception e ) when( e is JsonException or AutomationException )
		{
			return Task.FromResult( AutomationResult.Failure( AutomationErrorCodes.InvalidArguments, $"arguments are not a JSON object: {e.Message}", null, 0 ) );
		}
		return InvokeAsync( name, args, caller, token );
	}

	public async Task<AutomationResult> InvokeAsync( string name, AutomationArgs args, string caller = "in-process", CancellationToken token = default )
	{
		Stopwatch sw = Stopwatch.StartNew();
		if( !TryGet( name, out IAutomationCommand command ) )
		{
			string? hint = List().Select( i => i.Name ).FirstOrDefault( n => n.EndsWith( name, StringComparison.OrdinalIgnoreCase ) );
			return AutomationResult.Failure(
				AutomationErrorCodes.UnknownCommand,
				$"unknown command '{name}'{( hint is null ? "" : $" (did you mean '{hint}'?)" )}; call automation.list for the catalog",
				null,
				sw.ElapsedMilliseconds );
		}

		AutomationCommandInfo info = command.Info;
		AutomationContext context = new() { Registry = this, Caller = caller };
		AutomationResult result;
		if( Policy.Refusal( info ) is { } refusal )
			result = AutomationResult.Failure( AutomationErrorCodes.Disabled, refusal, null, sw.ElapsedMilliseconds );
		else if( info.RequiresUi && !SafeCheck( IsUiAvailable ) )
			result = AutomationResult.Failure( AutomationErrorCodes.UiUnavailable, "the desktop UI is not running in this process", null, sw.ElapsedMilliseconds );
		else if( info.RequiresLogin && !SafeCheck( IsLoggedIn ) )
			result = AutomationResult.Failure( AutomationErrorCodes.NotLoggedIn, "not signed in to Odoo; call session.login first (or session.status to see why)", null, sw.ElapsedMilliseconds );
		else
			result = await RunAsync( command, args, context, sw, token ).ConfigureAwait( false );

		if( result.Ok )
			HackLogger.Debug( "Automation", $"[{context.CallId}] {caller} -> {info.Name} ok in {result.ElapsedMs} ms" );
		else
			HackLogger.Info( "Automation", $"[{context.CallId}] {caller} -> {info.Name} failed ({result.ErrorCode}): {result.ErrorMessage}" );

		try { Invoked?.Invoke( info, context, result ); }
		catch { }
		return result;
	}

	private static async Task<AutomationResult> RunAsync( IAutomationCommand command, AutomationArgs args, AutomationContext context, Stopwatch sw, CancellationToken token )
	{
		try
		{
			object? value = await command.ExecuteAsync( args, context, token ).ConfigureAwait( false );
			return AutomationResult.Success( AutomationJson.ToNode( value ), sw.ElapsedMilliseconds );
		}
		catch( AutomationException e )
		{
			return AutomationResult.Failure( e.Code, e.Message, AutomationJson.ToNode( e.Details ), sw.ElapsedMilliseconds );
		}
		catch( OperationCanceledException ) when( token.IsCancellationRequested )
		{
			return AutomationResult.Failure( AutomationErrorCodes.Cancelled, "the call was cancelled", null, sw.ElapsedMilliseconds );
		}
		catch( OperationCanceledException e )
		{
			return AutomationResult.Failure(
				AutomationErrorCodes.Cancelled,
				string.IsNullOrWhiteSpace( e.Message ) ? "the operation was cancelled" : e.Message,
				null,
				sw.ElapsedMilliseconds );
		}
		catch( TimeoutException e )
		{
			return AutomationResult.Failure( AutomationErrorCodes.Timeout, e.Message, null, sw.ElapsedMilliseconds );
		}
		catch( Services.PdmOperationInProgressException e )
		{
			return AutomationResult.Failure( AutomationErrorCodes.Busy, e.Message, null, sw.ElapsedMilliseconds );
		}
		catch( Odoo.OdooException e )
		{
			return AutomationResult.Failure( AutomationErrorCodes.ServerError, e.Message, null, sw.ElapsedMilliseconds );
		}
		catch( Exception e )
		{
			HackLogger.Error( "Automation", $"[{context.CallId}] {command.Info.Name} threw: {e.Message}", e );
			return AutomationResult.Failure( AutomationErrorCodes.Internal, $"{e.GetType().Name}: {e.Message}", null, sw.ElapsedMilliseconds );
		}
	}

	private static bool SafeCheck( Func<bool> check )
	{
		try { return check(); }
		catch { return false; }
	}

	private static void ValidateName( string name )
	{
		if( string.IsNullOrWhiteSpace( name ) || name.Any( c => !( char.IsAsciiLetterOrDigit( c ) || c is '.' or '_' or '-' ) ) )
			throw new ArgumentException( $"automation command names may only use letters, digits, '.', '_' and '-': '{name}'", nameof( name ) );
	}

	private void RegisterBuiltIns()
	{
		Register(
			"automation.list",
			"List commands",
			"Lists every automation command with its JSON input schema and behavior hints. Use it to discover what the client can do. "
				+ "Filter by category (odoo, pdm, entries, search, graph, session, settings, logs, ui, nav, dialogs, vm, events, automation) or a free-text search.",
			s => s.String( "category", "Only this category" ).String( "search", "Substring of name/title/description" ).Boolean( "schemas", "Include input schemas (default true)", @default: true ),
			AutomationHints.ReadOnly | AutomationHints.Idempotent,
			( a, _ ) =>
			{
				bool schemas = a.Bool( "schemas", true );
				JsonArray list = [];
				foreach( AutomationCommandInfo info in List( a.String( "category" ), a.String( "search" ) ) )
				{
					JsonObject json = info.ToJson();
					if( !schemas )
						json.Remove( "inputSchema" );
					list.Add( json );
				}
				return list;
			} );

		Register(
			"automation.describe",
			"Describe the client",
			"Summary of this client and its automation surface: version, process, policy, UI availability, login state, categories with counts.",
			null,
			AutomationHints.ReadOnly | AutomationHints.Idempotent,
			( _, _ ) =>
			{
				IReadOnlyList<AutomationCommandInfo> all = List();
				return new
				{
					product = "HackPDM",
					clientVersion = Pdm.ClientUpdate.CurrentText,
					protocolVersion = AutomationBridgeServer.ProtocolVersion,
					processId = Environment.ProcessId,
					os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
					uiAvailable = SafeCheck( IsUiAvailable ),
					loggedIn = SafeCheck( IsLoggedIn ),
					policy = new { Policy.ReadOnly, Policy.AllowDestructive, denied = Policy.Denied.ToArray() },
					commandCount = all.Count,
					categories = all.GroupBy( i => i.Category ).OrderBy( g => g.Key ).ToDictionary( g => g.Key, g => g.Count() ),
					lastEventSequence = Events.LastSequence,
				};
			} );

		Register(
			"events.poll",
			"Poll events",
			"Returns client events (status log lines, navigation, dialogs opening/closing, operations starting/finishing, session changes) "
				+ "with a sequence number greater than 'after'. Pass the largest 'seq' you have seen to get only new ones.",
			s => s.Integer( "after", "Return events after this sequence number (0 = oldest kept)", @default: 0 )
				.Integer( "max", "Maximum events to return", @default: 200, minimum: 1, maximum: 2000 )
				.String( "kind_prefix", "Only kinds starting with this, e.g. 'dialog.' or 'status.'" ),
			AutomationHints.ReadOnly,
			( a, _ ) =>
			{
				IReadOnlyList<AutomationEvent> events = Events.Since( a.Int( "after", 0 ), a.Int( "max", 200 ), a.String( "kind_prefix" ) );
				return new { lastSequence = Events.LastSequence, events = events.Select( e => e.ToJson() ).ToList() };
			} );

		Register(
			"events.wait",
			"Wait for an event",
			"Blocks until an event whose kind starts with 'kind_prefix' (and whose payload text contains 'contains', if given) arrives after sequence 'after', "
				+ "or the timeout passes. Returns the event or null. Useful to wait for 'operation.completed', 'dialog.opened' or 'ui.navigated'.",
			s => s.String( "kind_prefix", "Event kind prefix to wait for", required: true )
				.Integer( "after", "Only events after this sequence (default: now)" )
				.String( "contains", "Substring that must appear in the event payload JSON" )
				.Integer( "timeout_ms", "How long to wait", @default: 30_000, minimum: 0, maximum: 600_000 ),
			AutomationHints.ReadOnly,
			async ( a, _, token ) =>
			{
				string prefix = a.RequiredString( "kind_prefix" );
				string? contains = a.String( "contains" );
				long after = a.Int( "after" ) ?? Events.LastSequence;
				AutomationEvent? evt = await Events.WaitForAsync(
					after,
					e => e.Kind.StartsWith( prefix, StringComparison.OrdinalIgnoreCase )
						&& ( contains is null || ( e.Payload?.ToJsonString() ?? "" ).Contains( contains, StringComparison.OrdinalIgnoreCase ) ),
					TimeSpan.FromMilliseconds( a.Int( "timeout_ms", 30_000 ) ),
					token ).ConfigureAwait( false );
				return new { found = evt is not null, @event = evt?.ToJson(), lastSequence = Events.LastSequence };
			} );
	}
}
