using System.Text.Json.Nodes;

namespace HackPDM.Core.Automation;

/// <summary>Fluent builder for the JSON Schema of a command's <c>arguments</c> object.</summary>
/// <example><code>
/// s => s.Integer( "entry_id", "Entry id (hp.entry)", required: true ).Boolean( "recursive", "Include subfolders", @default: false )
/// </code></example>
public sealed class SchemaBuilder
{
	private readonly JsonObject _properties = [];
	private readonly JsonArray _required = [];
	private bool _additionalProperties;

	public SchemaBuilder String( string name, string description, bool required = false, string? @default = null, IEnumerable<string>? @enum = null )
	{
		JsonObject p = Prop( "string", description, @default is null ? null : JsonValue.Create( @default ) );
		if( @enum is not null )
			p[ "enum" ] = new JsonArray( [ .. @enum.Select( v => (JsonNode)v ) ] );
		return Add( name, p, required );
	}

	public SchemaBuilder Integer( string name, string description, bool required = false, int? @default = null, int? minimum = null, int? maximum = null )
	{
		JsonObject p = Prop( "integer", description, @default is { } d ? JsonValue.Create( d ) : null );
		if( minimum is not null )
			p[ "minimum" ] = minimum;
		if( maximum is not null )
			p[ "maximum" ] = maximum;
		return Add( name, p, required );
	}

	public SchemaBuilder Number( string name, string description, bool required = false, double? @default = null )
		=> Add( name, Prop( "number", description, @default is { } d ? JsonValue.Create( d ) : null ), required );

	public SchemaBuilder Boolean( string name, string description, bool required = false, bool? @default = null )
		=> Add( name, Prop( "boolean", description, @default is { } d ? JsonValue.Create( d ) : null ), required );

	public SchemaBuilder IntegerArray( string name, string description, bool required = false, int? minItems = null )
		=> TypedArray( name, "integer", description, required, minItems );

	public SchemaBuilder StringArray( string name, string description, bool required = false, int? minItems = null )
		=> TypedArray( name, "string", description, required, minItems );

	private static JsonObject Prop( string type, string description, JsonNode? @default )
	{
		JsonObject p = new() { [ "type" ] = type };
		if( !string.IsNullOrEmpty( description ) )
			p[ "description" ] = description;
		if( @default is not null )
			p[ "default" ] = @default;
		return p;
	}

	internal SchemaBuilder ObjectArray( string name, string description, Action<SchemaBuilder> itemSchema, bool required = false )
	{
		SchemaBuilder items = new();
		itemSchema( items );
		return Add( name, new JsonObject
		{
			[ "type" ] = "array",
			[ "description" ] = description,
			[ "items" ] = items.Build(),
		}, required );
	}

	private SchemaBuilder TypedArray( string name, string itemType, string description, bool required, int? minItems )
	{
		JsonObject p = new()
		{
			[ "type" ] = "array",
			[ "items" ] = new JsonObject { [ "type" ] = itemType },
			[ "description" ] = description,
		};
		if( minItems is not null )
			p[ "minItems" ] = minItems;
		return Add( name, p, required );
	}

	/// <summary>An arbitrary JSON array (e.g. an Odoo domain or positional RPC arguments).</summary>
	public SchemaBuilder Array( string name, string description, bool required = false )
		=> Add( name, new JsonObject { [ "type" ] = "array", [ "description" ] = description }, required );

	/// <summary>An arbitrary JSON object (e.g. Odoo field values or keyword arguments).</summary>
	public SchemaBuilder Object( string name, string description, bool required = false )
		=> Add( name, new JsonObject { [ "type" ] = "object", [ "description" ] = description, [ "additionalProperties" ] = true }, required );

	/// <summary>Any JSON value.</summary>
	public SchemaBuilder Any( string name, string description, bool required = false )
		=> Add( name, new JsonObject { [ "description" ] = description }, required );

	/// <summary>Allows keys not declared in the schema.</summary>
	public SchemaBuilder AllowAdditional()
	{
		_additionalProperties = true;
		return this;
	}

	public SchemaBuilder Add( string name, JsonObject propertySchema, bool required = false )
	{
		_properties[ name ] = propertySchema;
		if( required )
			_required.Add( name );
		return this;
	}

	public JsonObject Build()
	{
		JsonObject schema = new()
		{
			[ "type" ] = "object",
			[ "properties" ] = _properties.DeepClone(),
			[ "additionalProperties" ] = _additionalProperties,
		};
		if( _required.Count > 0 )
			schema[ "required" ] = _required.DeepClone();
		return schema;
	}

	public static JsonObject Empty() => new SchemaBuilder().Build();
}
