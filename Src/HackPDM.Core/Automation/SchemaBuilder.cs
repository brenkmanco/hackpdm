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
		JsonObject p = new() { [ "type" ] = "string", [ "description" ] = description };
		if( @default is not null )
			p[ "default" ] = @default;
		if( @enum is not null )
			p[ "enum" ] = new JsonArray( [ .. @enum.Select( v => (JsonNode)v ) ] );
		return Add( name, p, required );
	}

	public SchemaBuilder Integer( string name, string description, bool required = false, int? @default = null, int? minimum = null, int? maximum = null )
	{
		JsonObject p = new() { [ "type" ] = "integer", [ "description" ] = description };
		if( @default is not null )
			p[ "default" ] = @default;
		if( minimum is not null )
			p[ "minimum" ] = minimum;
		if( maximum is not null )
			p[ "maximum" ] = maximum;
		return Add( name, p, required );
	}

	public SchemaBuilder Number( string name, string description, bool required = false, double? @default = null )
	{
		JsonObject p = new() { [ "type" ] = "number", [ "description" ] = description };
		if( @default is not null )
			p[ "default" ] = @default;
		return Add( name, p, required );
	}

	public SchemaBuilder Boolean( string name, string description, bool required = false, bool? @default = null )
	{
		JsonObject p = new() { [ "type" ] = "boolean", [ "description" ] = description };
		if( @default is not null )
			p[ "default" ] = @default;
		return Add( name, p, required );
	}

	public SchemaBuilder IntegerArray( string name, string description, bool required = false, int? minItems = null )
	{
		JsonObject p = new() { [ "type" ] = "array", [ "items" ] = new JsonObject { [ "type" ] = "integer" }, [ "description" ] = description };
		if( minItems is not null )
			p[ "minItems" ] = minItems;
		return Add( name, p, required );
	}

	public SchemaBuilder StringArray( string name, string description, bool required = false, int? minItems = null )
	{
		JsonObject p = new() { [ "type" ] = "array", [ "items" ] = new JsonObject { [ "type" ] = "string" }, [ "description" ] = description };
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
