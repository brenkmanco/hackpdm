using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Windows.Input;

namespace HackPDM.Core.Automation;

/// <summary>
/// Turns arbitrary .NET objects (DTOs, row models, view-model state, anonymous objects) into JSON for automation callers.
/// </summary>
/// <remarks>
/// A reflection walker rather than <see cref="JsonSerializer"/>: view models and row models hold cycles, UI objects,
/// lazily-evaluated file-system properties and large collections that would make the serializer throw or hang.
/// The walker caps depth and collection sizes, catches getter exceptions and skips delegates, commands, UI and
/// reflection types, so it always produces something.
/// </remarks>
public static class AutomationJson
{
	public const string RedactedValue = "[REDACTED]";

	public static JsonSerializerOptions Options { get; } = CreateOptions();

	/// <summary>Limits for <see cref="ToNode(object?, SnapshotLimits?)"/>.</summary>
	public sealed record SnapshotLimits( int MaxDepth = 6, int MaxItems = 500, int MaxStringLength = 64 * 1024, int MaxBytes = 0 )
	{
		public static SnapshotLimits Default { get; } = new();
		public static SnapshotLimits Shallow { get; } = new( MaxDepth: 2, MaxItems: 50, MaxStringLength: 4096 );
	}

	private static readonly ConcurrentDictionary<Type, PropertyInfo[]> PropertyCache = new();
	private static readonly JsonNode NotScalar = JsonValue.Create( 0 )!;
	private static readonly HashSet<Type> ScalarTypes =
	[
		typeof( string ), typeof( decimal ), typeof( DateTime ), typeof( DateTimeOffset ),
		typeof( TimeSpan ), typeof( Guid ), typeof( Uri ), typeof( Version ),
	];
	private static readonly Type[] OpaqueBaseTypes =
	[
		typeof( Delegate ), typeof( ICommand ), typeof( MemberInfo ), typeof( Stream ),
		typeof( Task ), typeof( CancellationTokenSource ), typeof( WaitHandle ),
		typeof( CancellationToken ), typeof( IntPtr ), typeof( Assembly ),
	];
	private static readonly string[] OpaqueNamespacePrefixes =
	[
		"Microsoft.UI", "Windows.", "Uno.", "SkiaSharp",
		"System.Threading", "System.Reflection", "System.Text.RegularExpressions",
	];
	private static readonly HashSet<string> s_sensitiveTokens = new( StringComparer.OrdinalIgnoreCase )
	{
		"pass",
		"password",
		"passwd",
		"pwd",
		"passphrase",
		"secret",
		"token",
		"apikey",
		"swdocmgrkey",
		"licensekey",
		"privatekey",
		"secretkey",
		"accesskey",
		"authkey",
		"signingkey",
		"encryptionkey",
		"masterkey",
		"sessionkey",
		"authorization",
		"cookie",
		"odoopass",
		"adminpasswd",
	};
	private static readonly HashSet<string> s_sensitiveKeyPrefixes = new( StringComparer.OrdinalIgnoreCase )
	{
		"api",
		"license",
		"sw",
		"doc",
		"mgr",
		"docmgr",
		"swdocmgr",
		"private",
		"secret",
		"access",
		"auth",
		"signing",
		"encrypt",
		"encryption",
		"master",
		"session",
		"client",
		"bearer",
		"token",
		"pass",
		"password",
		"credential",
		"odoo",
	};

	private static JsonSerializerOptions CreateOptions()
	{
		JsonSerializerOptions options = new( JsonSerializerDefaults.Web )
		{
			WriteIndented = false,
			ReferenceHandler = ReferenceHandler.IgnoreCycles,
			DefaultIgnoreCondition = JsonIgnoreCondition.Never,
			NumberHandling = JsonNumberHandling.AllowReadingFromString,
			MaxDepth = 64,
		};
		options.Converters.Add( new JsonStringEnumConverter() );
		options.MakeReadOnly( populateMissingResolver: true );
		return options;
	}

	/// <summary>Serializes <paramref name="value"/> to a JSON node; never throws for unusual object graphs.</summary>
	public static JsonNode? ToNode( object? value, SnapshotLimits? limits = null )
		=> Walk( value, 0, limits ?? SnapshotLimits.Default, new( ReferenceEqualityComparer.Instance ) );

	public static string Serialize( object? value, SnapshotLimits? limits = null )
		=> ToNode( value, limits )?.ToJsonString( Options ) ?? "null";

	internal static JsonArray ToJsonArray( IEnumerable<JsonNode?> nodes ) => [ .. nodes ];
	internal static JsonArray ToValueArray<T>( IEnumerable<T> values )
		=> [ .. values.Select( static v => (JsonNode?)JsonValue.Create( v ) ) ];

	/// <summary>Whether a value of <paramref name="type"/> is written as a JSON scalar.</summary>
	public static bool IsScalar( Type type )
	{
		type = Nullable.GetUnderlyingType( type ) ?? type;
		return type.IsPrimitive || type.IsEnum || ScalarTypes.Contains( type );
	}

	/// <summary>Types the walker never descends into (UI, reflection, threading, streams, delegates, commands).</summary>
	public static bool IsOpaque( Type type )
		=> Array.Exists( OpaqueBaseTypes, b => b.IsAssignableFrom( type ) )
			|| ( type.Namespace is { } ns
				&& Array.Exists( OpaqueNamespacePrefixes, p => ns.StartsWith( p, StringComparison.Ordinal ) ) );

	private static JsonNode? Walk( object? value, int depth, SnapshotLimits limits, HashSet<object> visiting )
	{
		if( value is null )
			return null;
		JsonNode? known = TryWalkKnown( value, limits );
		if( !ReferenceEquals( known, NotScalar ) )
			return known;

		Type type = value.GetType();
		if( IsOpaque( type ) )
			return $"<{type.Name}>";
		if( depth >= limits.MaxDepth )
			return value is IEnumerable and not IDictionary ? "<…>" : SafeToString( value );
		if( !type.IsValueType && !visiting.Add( value ) )
			return "<cycle>";

		try
		{
			return value switch
			{
				IDictionary dict => WalkDictionary( dict, depth + 1, limits, visiting ),
				IEnumerable items => WalkSequence( items, depth + 1, limits, visiting ),
				_ when type.IsValueType && type.FullName?.StartsWith( "System.ValueTuple", StringComparison.Ordinal ) == true
					=> WalkValueTuple( value, type, depth + 1, limits, visiting ),
				_ => WalkObject( value, type, depth + 1, limits, visiting ),
			};
		}
		finally
		{
			if( !type.IsValueType )
				visiting.Remove( value );
		}
	}

	private static JsonNode? TryWalkKnown( object value, SnapshotLimits limits ) => value switch
	{
		JsonNode node => node.DeepClone(),
		JsonElement element => element.ValueKind is JsonValueKind.Undefined ? null : JsonNode.Parse( element.GetRawText() ),
		JsonDocument doc => JsonNode.Parse( doc.RootElement.GetRawText() ),
		string s => s.Length > limits.MaxStringLength ? $"{s[ ..limits.MaxStringLength ]}… ({s.Length} chars)" : s,
		bool b => b,
		char or Enum or Guid or Uri or Version => value.ToString(),
		ulong ul => JsonValue.Create( (decimal)ul ),
		int or long or short or byte or sbyte or uint or ushort => JsonValue.Create( Convert.ToInt64( value, CultureInfo.InvariantCulture ) ),
		float f => float.IsFinite( f ) ? JsonValue.Create( f ) : f.ToString( CultureInfo.InvariantCulture ),
		double dbl => double.IsFinite( dbl ) ? JsonValue.Create( dbl ) : dbl.ToString( CultureInfo.InvariantCulture ),
		decimal dec => dec,
		DateTime dt => dt.ToString( "O", CultureInfo.InvariantCulture ),
		DateTimeOffset dto => dto.ToString( "O", CultureInfo.InvariantCulture ),
		TimeSpan ts => ts.ToString( "c", CultureInfo.InvariantCulture ),
		FileSystemInfo fsi => fsi.FullName,
		byte[] bytes => limits.MaxBytes > 0 && bytes.Length <= limits.MaxBytes
			? Convert.ToBase64String( bytes )
			: $"<{bytes.Length} bytes>",
		Type t => t.FullName ?? t.Name,
		Exception ex => new JsonObject { [ "type" ] = ex.GetType().Name, [ "message" ] = ex.Message },
		_ => NotScalar,
	};

	private static JsonObject WalkDictionary( IDictionary dict, int nextDepth, SnapshotLimits limits, HashSet<object> visiting )
	{
		JsonObject obj = [];
		int n = 0;
		foreach( DictionaryEntry entry in dict )
		{
			if( n++ >= limits.MaxItems )
			{
				obj[ "…" ] = $"{dict.Count - limits.MaxItems} more";
				break;
			}
			string key = Convert.ToString( entry.Key, CultureInfo.InvariantCulture ) ?? "";
			obj[ key ] = Walk( entry.Value, nextDepth, limits, visiting );
		}
		return obj;
	}

	private static JsonArray WalkSequence( IEnumerable items, int nextDepth, SnapshotLimits limits, HashSet<object> visiting )
	{
		JsonArray array = [];
		int n = 0;
		int? total = items is ICollection col ? col.Count : null;
		foreach( object? item in items )
		{
			if( n++ >= limits.MaxItems )
			{
				array.Add( total is int t ? $"… {t - limits.MaxItems} more" : "… more" );
				break;
			}
			array.Add( Walk( item, nextDepth, limits, visiting ) );
		}
		return array;
	}

	private static JsonObject WalkValueTuple( object value, Type type, int nextDepth, SnapshotLimits limits, HashSet<object> visiting )
	{
		JsonObject tuple = [];
		foreach( FieldInfo field in type.GetFields( BindingFlags.Public | BindingFlags.Instance ) )
			tuple[ field.Name ] = Walk( field.GetValue( value ), nextDepth, limits, visiting );
		return tuple;
	}

	private static JsonNode WalkObject( object value, Type type, int nextDepth, SnapshotLimits limits, HashSet<object> visiting )
	{
		JsonObject result = [];
		foreach( PropertyInfo prop in PropertiesOf( type ) )
		{
			if( IsOpaque( prop.PropertyType ) )
				continue;
			if( IsSensitive( prop ) )
			{
				result[ prop.Name ] = RedactedValue;
				continue;
			}
			object? propValue;
			try
			{
				propValue = prop.GetValue( value );
			}
			catch( Exception ex )
			{
				result[ prop.Name ] = $"<error: {( ex.InnerException ?? ex ).Message}>";
				continue;
			}
			result[ prop.Name ] = Walk( propValue, nextDepth, limits, visiting );
		}
		return result.Count == 0 ? SafeToString( value ) : result;
	}

	/// <summary>Whether <paramref name="prop"/> is sensitive and must never have its value read or exposed by automation.</summary>
	public static bool IsSensitive( PropertyInfo prop )
	{
		ArgumentNullException.ThrowIfNull( prop );
		if( prop.IsDefined( typeof( AutomationSensitiveAttribute ), inherit: true )
			|| prop.GetCustomAttribute<JsonIgnoreAttribute>( inherit: true ) is { Condition: JsonIgnoreCondition.Always } )
			return true;
		Type underlying = Nullable.GetUnderlyingType( prop.PropertyType ) ?? prop.PropertyType;
		return underlying != typeof( bool ) && IsSensitivePropertyName( prop.Name );
	}

	/// <summary>Whether a property name contains sensitive secret/credential tokens.</summary>
	public static bool IsSensitivePropertyName( string? propertyName )
	{
		if( string.IsNullOrWhiteSpace( propertyName ) )
			return false;

		HashSet<string>.AlternateLookup<ReadOnlySpan<char>> tokenLookup =
			s_sensitiveTokens.GetAlternateLookup<ReadOnlySpan<char>>();
		HashSet<string>.AlternateLookup<ReadOnlySpan<char>> keyPrefixLookup =
			s_sensitiveKeyPrefixes.GetAlternateLookup<ReadOnlySpan<char>>();
		ReadOnlySpan<char> span = propertyName.AsSpan();
		ReadOnlySpan<char> prev = default;
		int index = 0;

		while( index < span.Length )
		{
			while( index < span.Length && !char.IsLetterOrDigit( span[ index ] ) )
				index++;
			if( index >= span.Length )
				break;

			int start = index++;
			while( index < span.Length && char.IsLetterOrDigit( span[ index ] ) && !IsTokenBoundary( span, index ) )
				index++;

			ReadOnlySpan<char> token = span[ start..index ];
			if( tokenLookup.Contains( token ) )
				return true;
			if( token.Equals( "key", StringComparison.OrdinalIgnoreCase )
				&& !prev.IsEmpty
				&& keyPrefixLookup.Contains( prev ) )
				return true;

			prev = token;
		}
		return false;
	}

	private static bool IsTokenBoundary( ReadOnlySpan<char> text, int index )
	{
		char prev = text[ index - 1 ];
		char curr = text[ index ];
		if( ( char.IsLower( prev ) && char.IsUpper( curr ) )
			|| ( char.IsDigit( prev ) && char.IsLetter( curr ) )
			|| ( char.IsLetter( prev ) && char.IsDigit( curr ) ) )
			return true;
		return char.IsUpper( prev )
			&& char.IsUpper( curr )
			&& index + 1 < text.Length
			&& char.IsLower( text[ index + 1 ] );
	}

	/// <summary>Public, readable, non-indexer instance properties, honoring <see cref="JsonIgnoreAttribute"/>.</summary>
	public static PropertyInfo[] PropertiesOf( Type type )
		=> PropertyCache.GetOrAdd( type, static t => t
			.GetProperties( BindingFlags.Public | BindingFlags.Instance )
			.Where( static p => p.CanRead
				&& p.GetIndexParameters().Length == 0
				&& p.GetMethod is { IsPublic: true }
				&& p.GetCustomAttribute<JsonIgnoreAttribute>() is not { Condition: JsonIgnoreCondition.Always } )
			.OrderBy( static p => p.Name, StringComparer.Ordinal )
			.ToArray() );

	private static string SafeToString( object value )
		=> AutomationSafe.TryGet( () => value.ToString() ) ?? value.GetType().Name;

	/// <summary>Converts a JSON value to an instance of <paramref name="target"/> (for property setters and command parameters).</summary>
	public static object? ConvertTo( JsonElement value, Type target )
	{
		Type underlying = Nullable.GetUnderlyingType( target ) ?? target;
		if( value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined )
			return target.IsValueType && Nullable.GetUnderlyingType( target ) is null ? Activator.CreateInstance( target ) : null;
		if( underlying.IsEnum )
		{
			return value.ValueKind == JsonValueKind.Number
				? Enum.ToObject( underlying, value.GetInt64() )
				: Enum.Parse( underlying, value.GetString() ?? "", ignoreCase: true );
		}
		if( underlying == typeof( object ) )
			return Odoo.OdooValues.FromJson( value );
		if( underlying == typeof( string ) && value.ValueKind != JsonValueKind.String )
			return value.GetRawText();
		return value.Deserialize( target, Options );
	}
}
