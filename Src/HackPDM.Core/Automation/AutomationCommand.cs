using System.Text.Json;
using System.Text.Json.Nodes;

namespace HackPDM.Core.Automation;

/// <summary>Marks a property as sensitive so automation never reads or serializes its value.</summary>
[AttributeUsage( AttributeTargets.Property )]
public sealed class AutomationSensitiveAttribute : Attribute { }

/// <summary>
/// Behavior hints for an automation command. They mirror the MCP tool annotations
/// (readOnlyHint / destructiveHint / idempotentHint / openWorldHint) so an MCP adapter can copy them 1:1.
/// </summary>
[Flags]
public enum AutomationHints
{
	None = 0,
	/// <summary>Only reads state; never changes the server, the vault, settings, or the UI.</summary>
	ReadOnly = 1 << 0,
	/// <summary>May delete or overwrite data (server records, local files) in a way that is hard to undo.</summary>
	Destructive = 1 << 1,
	/// <summary>Calling it again with the same arguments has no additional effect.</summary>
	Idempotent = 1 << 2,
	/// <summary>Talks to the Odoo server or other systems outside this process.</summary>
	OpenWorld = 1 << 3,
	/// <summary>Needs a signed-in Odoo session.</summary>
	RequiresLogin = 1 << 4,
	/// <summary>Needs the desktop UI (runs on the UI thread, fails in a headless host).</summary>
	RequiresUi = 1 << 5,
	/// <summary>Changes what the user sees (navigation, panels, selection) without changing data.</summary>
	ChangesUi = 1 << 6,
}

/// <summary>Static description of a command: what an MCP adapter turns into a tool definition.</summary>
/// <param name="Name">Stable, dotted, snake_case name (e.g. <c>odoo.search_read</c>). Never reuse a name for a different behavior.</param>
/// <param name="Title">Short human title.</param>
/// <param name="Description">What it does, when to use it, and what it returns. Written for an LLM agent.</param>
/// <param name="Category">Grouping (odoo, pdm, ui, session, …).</param>
/// <param name="InputSchema">JSON Schema (draft 2020-12 subset) of the <c>arguments</c> object.</param>
/// <param name="Hints">Behavior hints.</param>
public sealed record AutomationCommandInfo(
	string Name, string Title, string Description, string Category, JsonObject InputSchema, AutomationHints Hints )
{
	public bool IsReadOnly => Hints.HasFlag( AutomationHints.ReadOnly );
	public bool IsDestructive => Hints.HasFlag( AutomationHints.Destructive );
	public bool RequiresUi => Hints.HasFlag( AutomationHints.RequiresUi );
	public bool RequiresLogin => Hints.HasFlag( AutomationHints.RequiresLogin );

	/// <summary>JSON form used by <c>automation.describe</c> and the bridge.</summary>
	public JsonObject ToJson() => new()
	{
		[ "name" ] = Name,
		[ "title" ] = Title,
		[ "description" ] = Description,
		[ "category" ] = Category,
		[ "inputSchema" ] = InputSchema.DeepClone(),
		[ "annotations" ] = new JsonObject
		{
			[ "readOnlyHint" ] = IsReadOnly,
			[ "destructiveHint" ] = IsDestructive,
			[ "idempotentHint" ] = Hints.HasFlag( AutomationHints.Idempotent ),
			[ "openWorldHint" ] = Hints.HasFlag( AutomationHints.OpenWorld ),
			[ "requiresLogin" ] = RequiresLogin,
			[ "requiresUi" ] = RequiresUi,
			[ "changesUi" ] = Hints.HasFlag( AutomationHints.ChangesUi ),
		},
	};
}

/// <summary>A callable automation command.</summary>
public interface IAutomationCommand
{
	AutomationCommandInfo Info { get; }

	/// <summary>Runs the command. The returned value is serialized with <see cref="AutomationJson.ToNode"/>.</summary>
	Task<object?> ExecuteAsync( AutomationArgs args, AutomationContext context, CancellationToken token );
}

/// <summary>Delegate-backed command; what <see cref="AutomationRegistry.Register(string,string,string,Action{SchemaBuilder},AutomationHints,Func{AutomationArgs,AutomationContext,CancellationToken,Task{object?}})"/> creates.</summary>
public sealed class DelegateAutomationCommand(
	AutomationCommandInfo info,
	Func<AutomationArgs, AutomationContext, CancellationToken, Task<object?>> handler ) : IAutomationCommand
{
	public AutomationCommandInfo Info { get; } = info;
	public Task<object?> ExecuteAsync( AutomationArgs args, AutomationContext context, CancellationToken token )
		=> handler( args, context, token );
}

/// <summary>Per-call context handed to a command.</summary>
public sealed class AutomationContext
{
	public required AutomationRegistry Registry { get; init; }

	/// <summary>Who is calling (e.g. "bridge:client-name", "in-process", "test"). For logging only.</summary>
	public string Caller { get; init; } = "in-process";

	/// <summary>Correlates the call with log lines and events.</summary>
	public string CallId { get; init; } = Guid.NewGuid().ToString( "N" )[ ..12 ];

	/// <summary>Publishes an event to subscribers (the bridge forwards them as notifications).</summary>
	public void Emit( string kind, object? payload = null ) => Registry.Events.Publish( kind, payload, CallId );
}

/// <summary>Raised by a command for an expected failure; its <see cref="Code"/> is passed to the caller unchanged.</summary>
public sealed class AutomationException( string code, string message, object? data = null ) : Exception( message )
{
	/// <summary>Machine-readable error code (see <see cref="AutomationErrorCodes"/>).</summary>
	public string Code { get; } = code;
	public object? Details { get; } = data;

	internal static AutomationException NotFound( string message ) => new( AutomationErrorCodes.NotFound, message );
	internal static AutomationException Invalid( string message ) => new( AutomationErrorCodes.InvalidArguments, message );
	internal static AutomationException Busy( string message ) => new( AutomationErrorCodes.Busy, message );
	internal static AutomationException UiUnavailable( string message ) => new( AutomationErrorCodes.UiUnavailable, message );
	internal static AutomationException NotLoggedIn( string message ) => new( AutomationErrorCodes.NotLoggedIn, message );
	internal static AutomationException ServerError( string message ) => new( AutomationErrorCodes.ServerError, message );
	internal static AutomationException Timeout( string message ) => new( AutomationErrorCodes.Timeout, message );
}

/// <summary>Error codes returned by <see cref="AutomationRegistry.InvokeAsync"/> and the bridge.</summary>
public static class AutomationErrorCodes
{
	public const string UnknownCommand = "unknown_command";
	public const string InvalidArguments = "invalid_arguments";
	public const string NotLoggedIn = "not_logged_in";
	public const string UiUnavailable = "ui_unavailable";
	public const string NotFound = "not_found";
	public const string Busy = "busy";
	public const string Disabled = "disabled";
	public const string ServerError = "server_error";
	public const string Cancelled = "cancelled";
	public const string Timeout = "timeout";
	public const string Internal = "internal_error";
}

/// <summary>Outcome of <see cref="AutomationRegistry.InvokeAsync"/>.</summary>
public sealed record AutomationResult(
	bool Ok, JsonNode? Value, string? ErrorCode, string? ErrorMessage, JsonNode? ErrorData, long ElapsedMs )
{
	public static AutomationResult Success( JsonNode? value, long elapsedMs )
		=> new( true, value, null, null, null, elapsedMs );

	public static AutomationResult Failure( string code, string message, JsonNode? data, long elapsedMs )
		=> new( false, null, code, message, data, elapsedMs );

	public JsonObject ToJson() => Ok
		? new JsonObject { [ "ok" ] = true, [ "value" ] = Value?.DeepClone(), [ "elapsedMs" ] = ElapsedMs }
		: new JsonObject
		{
			[ "ok" ] = false,
			[ "error" ] = new JsonObject
			{
				[ "code" ] = ErrorCode, [ "message" ] = ErrorMessage, [ "data" ] = ErrorData?.DeepClone(),
			},
			[ "elapsedMs" ] = ElapsedMs,
		};

	public override string ToString() => ToJson().ToJsonString( AutomationJson.Options );
}

/// <summary>Typed, validated access to a command's JSON arguments.</summary>
public sealed class AutomationArgs
{
	private readonly JsonElement _root;

	public AutomationArgs( JsonElement root )
	{
		if( root.ValueKind is not ( JsonValueKind.Object or JsonValueKind.Undefined or JsonValueKind.Null ) )
			throw AutomationException.Invalid( "arguments must be a JSON object" );
		_root = root.ValueKind == JsonValueKind.Object ? root.Clone() : default;
	}

	public static AutomationArgs Empty { get; } = new( default );

	public static AutomationArgs Parse( string? json )
	{
		if( string.IsNullOrWhiteSpace( json ) )
			return Empty;
		using JsonDocument doc = JsonDocument.Parse( json );
		return new( doc.RootElement );
	}

	public static AutomationArgs From( object? value )
		=> value is null ? Empty : new( JsonSerializer.SerializeToElement( value, AutomationJson.Options ) );

	public JsonElement Raw => _root;
	public bool Has( string name ) => TryGet( name, out _ );

	public bool TryGet( string name, out JsonElement value )
	{
		if( _root.ValueKind == JsonValueKind.Object
			&& _root.TryGetProperty( name, out value )
			&& value.ValueKind is not ( JsonValueKind.Null or JsonValueKind.Undefined ) )
			return true;
		value = default;
		return false;
	}

	public JsonElement Required( string name ) => TryGet( name, out JsonElement v ) ? v : throw Missing( name );
	internal JsonElement OptionalJson( string name ) => TryGet( name, out JsonElement v ) ? v : default;
	public string? String( string name, string? fallback = null )
		=> TryGet( name, out JsonElement v ) ? ElementToString( v ) : fallback;
	internal string? NonEmpty( string name ) => String( name ) is { Length: > 0 } s ? s : null;
	public string RequiredString( string name ) => NonEmpty( name ) ?? throw Missing( name );

	internal string[] PathSegments( string name = "path" )
		=> NonEmpty( name ) is { } p ? p.Split( [ '/', '\\' ], StringSplitOptions.RemoveEmptyEntries ) : [];

	public int? Int( string name )
	{
		if( !TryGet( name, out JsonElement v ) )
			return null;
		if( v.ValueKind == JsonValueKind.Number && v.TryGetInt32( out int i ) )
			return i;
		if( v.ValueKind == JsonValueKind.String && int.TryParse( v.GetString(), out int s ) )
			return s;
		throw Invalid( name, "an integer" );
	}

	public int Int( string name, int fallback ) => this.Int( name ) ?? fallback;
	public int RequiredInt( string name ) => this.Int( name ) ?? throw Missing( name );
	internal TimeSpan TimeSpanMs( string name, int fallback ) => TimeSpan.FromMilliseconds( this.Int( name, fallback ) );

	internal TimeSpan BoundedTimeSpanMs( string name, int fallback, int minMs, int maxMs )
	{
		int ms = this.Int( name, fallback );
		if( ms < minMs || ms > maxMs ) {
			throw Invalid( name, $"an integer between {minMs} and {maxMs}" );
		}
		return TimeSpan.FromMilliseconds( ms );
	}

	public bool? Bool( string name ) => !TryGet( name, out JsonElement v )
		? null
		: v.ValueKind switch
		{
			JsonValueKind.True => true,
			JsonValueKind.False => false,
			JsonValueKind.String when bool.TryParse( v.GetString(), out bool b ) => b,
			_ => throw Invalid( name, "a boolean" ),
		};

	public bool Bool( string name, bool fallback ) => Bool( name ) ?? fallback;

	public IReadOnlyList<int> IntList( string name, bool required = false )
		=> ReadList( name, required, JsonValueKind.Number, "an array of integers",
			static e => e.ValueKind == JsonValueKind.Number && e.TryGetInt32( out int id ) ? (true, id) : (false, 0) );

	public IReadOnlyList<string> StringList( string name, bool required = false )
		=> ReadList( name, required, JsonValueKind.String, "an array of strings",
			static e => e.ValueKind == JsonValueKind.String ? (true, e.GetString()!) : (false, "") );

	private IReadOnlyList<T> ReadList<T>(
		string name, bool required, JsonValueKind singleKind, string expected, Func<JsonElement, (bool Ok, T Value)> tryRead )
	{
		if( !TryGet( name, out JsonElement v ) )
			return required ? throw Missing( name ) : [];
		T ParseItem( JsonElement el ) => tryRead( el ) is (true, var item) ? item : throw Invalid( name, expected );
		if( v.ValueKind == singleKind )
			return [ ParseItem( v ) ];
		if( v.ValueKind != JsonValueKind.Array )
			throw Invalid( name, expected );
		List<T> items = [ .. v.EnumerateArray().Select( ParseItem ) ];
		return required && items.Count == 0
			? throw AutomationException.Invalid( $"'{name}' must not be empty" )
			: items;
	}

	public TEnum? Enum<TEnum>( string name ) where TEnum : struct, Enum
		=> NonEmpty( name ) is not { } text
			? null
			: System.Enum.TryParse( text, ignoreCase: true, out TEnum value )
				? value
				: throw Invalid( name, $"one of: {string.Join( ", ", System.Enum.GetNames<TEnum>() )}" );

	internal TEnum RequiredEnum<TEnum>( string name ) where TEnum : struct, Enum
		=> Enum<TEnum>( name ) ?? throw Missing( name );

	internal TNode RequiredNode<TNode>( string name, JsonValueKind kind, string expected ) where TNode : JsonNode
		=> Required( name ) is { } el && el.ValueKind == kind
			? (TNode)JsonNode.Parse( el.GetRawText() )!
			: throw Invalid( name, expected );

	internal TNode? OptionalNode<TNode>( string name, JsonValueKind kind ) where TNode : JsonNode
		=> TryGet( name, out JsonElement el ) && el.ValueKind == kind
			? (TNode)JsonNode.Parse( el.GetRawText() )!
			: null;

	/// <summary>Converts the argument to plain .NET values (Dictionary / List / string / int / long / double / bool / null).</summary>
	public object? Plain( string name ) => TryGet( name, out JsonElement v ) ? Odoo.OdooValues.FromJson( v ) : null;
	public T? Deserialize<T>( string name )
		=> TryGet( name, out JsonElement v ) ? v.Deserialize<T>( AutomationJson.Options ) : default;

	internal static string? ElementToString( JsonElement v )
		=> v.ValueKind == JsonValueKind.String ? v.GetString()
			: v.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null
			: v.GetRawText();

	public static AutomationException Missing( string name )
		=> AutomationException.Invalid( $"missing required argument '{name}'" );

	public static AutomationException Invalid( string name, string expected )
		=> AutomationException.Invalid( $"argument '{name}' must be {expected}" );

	public override string ToString() => _root.ValueKind == JsonValueKind.Object ? _root.GetRawText() : "{}";
}

/// <summary>Best-effort exception-isolating helpers shared across core and UI automation.</summary>
internal static class AutomationSafe
{
	public static void RunQuiet( Action? action )
	{
		if( action is null )
			return;
		try
		{
			action();
		}
		catch
		{
		}
	}

	public static T? TryGet<T>( Func<T> getter )
	{
		try
		{
			return getter();
		}
		catch
		{
			return default;
		}
	}

	public static async Task WaitQuietAsync( Task? task, int seconds )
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
}