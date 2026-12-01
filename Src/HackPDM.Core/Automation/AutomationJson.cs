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
	public static JsonSerializerOptions Options { get; } = CreateOptions();

	/// <summary>Limits for <see cref="ToNode(object?, SnapshotLimits?)"/>.</summary>
	public sealed record SnapshotLimits( int MaxDepth = 6, int MaxItems = 500, int MaxStringLength = 64 * 1024, int MaxBytes = 0 )
	{
		public static SnapshotLimits Default { get; } = new();
		public static SnapshotLimits Shallow { get; } = new( MaxDepth: 2, MaxItems: 50, MaxStringLength: 4096 );
	}

	private static readonly ConcurrentDictionary<Type, PropertyInfo[]> PropertyCache = new();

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
	{
		limits ??= SnapshotLimits.Default;
		HashSet<object> visiting = new( ReferenceEqualityComparer.Instance );
		return Walk( value, 0, limits, visiting );
	}

	public static string Serialize( object? value, SnapshotLimits? limits = null )
		=> ToNode( value, limits )?.ToJsonString( Options ) ?? "null";

	/// <summary>Whether a value of <paramref name="type"/> is written as a JSON scalar.</summary>
	public static bool IsScalar( Type type )
	{
		type = Nullable.GetUnderlyingType( type ) ?? type;
		return type.IsPrimitive
			|| type.IsEnum
			|| type == typeof( string )
			|| type == typeof( decimal )
			|| type == typeof( DateTime )
			|| type == typeof( DateTimeOffset )
			|| type == typeof( TimeSpan )
			|| type == typeof( Guid )
			|| type == typeof( Uri )
			|| type == typeof( Version );
	}

	/// <summary>Types the walker never descends into (UI, reflection, threading, streams, delegates, commands).</summary>
	public static bool IsOpaque( Type type )
	{
		if( typeof( Delegate ).IsAssignableFrom( type )
			|| typeof( ICommand ).IsAssignableFrom( type )
			|| typeof( MemberInfo ).IsAssignableFrom( type )
			|| typeof( Stream ).IsAssignableFrom( type )
			|| typeof( Task ).IsAssignableFrom( type )
			|| typeof( CancellationTokenSource ).IsAssignableFrom( type )
			|| typeof( WaitHandle ).IsAssignableFrom( type )
			|| type == typeof( CancellationToken )
			|| type == typeof( IntPtr )
			|| type == typeof( Assembly ) )
			return true;
		string? ns = type.Namespace;
		return ns is not null
			&& ( ns.StartsWith( "Microsoft.UI", StringComparison.Ordinal )
				|| ns.StartsWith( "Windows.", StringComparison.Ordinal )
				|| ns.StartsWith( "Uno.", StringComparison.Ordinal )
				|| ns.StartsWith( "SkiaSharp", StringComparison.Ordinal )
				|| ns.StartsWith( "System.Threading", StringComparison.Ordinal )
				|| ns.StartsWith( "System.Reflection", StringComparison.Ordinal )
				|| ns.StartsWith( "System.Text.RegularExpressions", StringComparison.Ordinal ) );
	}

	private static JsonNode? Walk( object? value, int depth, SnapshotLimits limits, HashSet<object> visiting )
	{
		switch( value )
		{
			case null:
				return null;
			case JsonNode node:
				return node.DeepClone();
			case JsonElement element:
				return element.ValueKind is JsonValueKind.Undefined ? null : JsonNode.Parse( element.GetRawText() );
			case JsonDocument doc:
				return JsonNode.Parse( doc.RootElement.GetRawText() );
			case string s:
				return s.Length > limits.MaxStringLength ? $"{s[ ..limits.MaxStringLength ]}… ({s.Length} chars)" : s;
			case bool b:
				return b;
			case char c:
				return c.ToString();
			case Enum e:
				return e.ToString();
			case ulong ul:
				return JsonValue.Create( (decimal)ul );
			case int or long or short or byte or sbyte or uint or ushort:
				return JsonValue.Create( Convert.ToInt64( value, CultureInfo.InvariantCulture ) );
			case float f:
				return float.IsFinite( f ) ? JsonValue.Create( f ) : f.ToString( CultureInfo.InvariantCulture );
			case double dbl:
				return double.IsFinite( dbl ) ? JsonValue.Create( dbl ) : dbl.ToString( CultureInfo.InvariantCulture );
			case decimal dec:
				return dec;
			case DateTime dt:
				return dt.ToString( "O", CultureInfo.InvariantCulture );
			case DateTimeOffset dto:
				return dto.ToString( "O", CultureInfo.InvariantCulture );
			case TimeSpan ts:
				return ts.ToString( "c", CultureInfo.InvariantCulture );
			case Guid g:
				return g.ToString();
			case Uri u:
				return u.ToString();
			case Version v:
				return v.ToString();
			case FileSystemInfo fsi:
				return fsi.FullName;
			case byte[] bytes:
				return limits.MaxBytes > 0 && bytes.Length <= limits.MaxBytes
					? Convert.ToBase64String( bytes )
					: $"<{bytes.Length} bytes>";
			case Type t:
				return t.FullName ?? t.Name;
			case Exception ex:
				return new JsonObject { [ "type" ] = ex.GetType().Name, [ "message" ] = ex.Message };
		}

		Type type = value.GetType();
		if( IsOpaque( type ) )
			return $"<{type.Name}>";
		if( depth >= limits.MaxDepth )
			return value is IEnumerable and not IDictionary ? "<…>" : SafeToString( value );
		if( !type.IsValueType && !visiting.Add( value ) )
			return "<cycle>";

		try
		{
			if( value is IDictionary dict )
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
					obj[ key ] = Walk( entry.Value, depth + 1, limits, visiting );
				}
				return obj;
			}

			if( value is IEnumerable items )
			{
				JsonArray array = [];
				int n = 0;
				int? total = value is ICollection col ? col.Count : null;
				foreach( object? item in items )
				{
					if( n++ >= limits.MaxItems )
					{
						array.Add( total is int t2 ? $"… {t2 - limits.MaxItems} more" : "… more" );
						break;
					}
					array.Add( Walk( item, depth + 1, limits, visiting ) );
				}
				return array;
			}

			// value tuples
			if( type.IsValueType && type.FullName?.StartsWith( "System.ValueTuple", StringComparison.Ordinal ) == true )
			{
				JsonObject tuple = [];
				foreach( FieldInfo field in type.GetFields( BindingFlags.Public | BindingFlags.Instance ) )
					tuple[ field.Name ] = Walk( field.GetValue( value ), depth + 1, limits, visiting );
				return tuple;
			}

			JsonObject result = [];
			foreach( PropertyInfo prop in PropertiesOf( type ) )
			{
				if( IsOpaque( prop.PropertyType ) )
					continue;
				object? propValue;
				try { propValue = prop.GetValue( value ); }
				catch( Exception ex ) { result[ prop.Name ] = $"<error: {( ex.InnerException ?? ex ).Message}>"; continue; }
				result[ prop.Name ] = Walk( propValue, depth + 1, limits, visiting );
			}
			return result.Count == 0 ? SafeToString( value ) : result;
		}
		finally
		{
			if( !type.IsValueType )
				visiting.Remove( value );
		}
	}

	/// <summary>Public, readable, non-indexer instance properties, honoring <see cref="JsonIgnoreAttribute"/>.</summary>
	public static PropertyInfo[] PropertiesOf( Type type )
		=> PropertyCache.GetOrAdd( type, static t => t
			.GetProperties( BindingFlags.Public | BindingFlags.Instance )
			.Where( p => p.CanRead
				&& p.GetIndexParameters().Length == 0
				&& p.GetMethod is { IsPublic: true }
				&& p.GetCustomAttribute<JsonIgnoreAttribute>() is not { Condition: JsonIgnoreCondition.Always } )
			.OrderBy( p => p.Name, StringComparer.Ordinal )
			.ToArray() );

	private static string SafeToString( object value )
	{
		try { return value.ToString() ?? value.GetType().Name; }
		catch { return value.GetType().Name; }
	}

	/// <summary>Converts a JSON value to an instance of <paramref name="target"/> (for property setters and command parameters).</summary>
	public static object? ConvertTo( JsonElement value, Type target )
	{
		Type underlying = Nullable.GetUnderlyingType( target ) ?? target;
		if( value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined )
			return target.IsValueType && Nullable.GetUnderlyingType( target ) is null ? Activator.CreateInstance( target ) : null;
		if( underlying.IsEnum )
		{
			if( value.ValueKind == JsonValueKind.Number )
				return Enum.ToObject( underlying, value.GetInt64() );
			return Enum.Parse( underlying, value.GetString() ?? "", ignoreCase: true );
		}
		if( underlying == typeof( object ) )
			return Odoo.OdooValues.FromJson( value );
		if( underlying == typeof( string ) && value.ValueKind != JsonValueKind.String )
			return value.GetRawText();
		return value.Deserialize( target, Options );
	}
}
