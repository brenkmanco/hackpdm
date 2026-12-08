using System.Globalization;

using HackPDM.Core.Pdm;

namespace HackPDM.Core.Odoo.Models;

public sealed class HpVersionProperty : HpRecord<HpVersionProperty>, IOdooModel<HpVersionProperty>
{
	public static string ModelName => "hp.version.property";
	public static OdooFieldMap<HpVersionProperty> FieldMap { get; } = new(
		OdooField<HpVersionProperty>.String( nameof( prop_name ), static ( r, v ) => r.prop_name = v, static r => r.prop_name ),
		OdooField<HpVersionProperty>.String( nameof( sw_config_name ), static ( r, v ) => r.sw_config_name = v, static r => r.sw_config_name ),
		OdooField<HpVersionProperty>.String( nameof( text_value ), static ( r, v ) => r.text_value = v, static r => r.text_value ),
		OdooField<HpVersionProperty>.Float( nameof( number_value ), static ( r, v ) => r.number_value = v, static r => r.number_value ),
		OdooField<HpVersionProperty>.Bool( nameof( yesno_value ), static ( r, v ) => r.yesno_value = v, static r => r.yesno_value ),
		OdooField<HpVersionProperty>.DateTime( nameof( date_value ), static ( r, v ) => r.date_value = v, static r => r.date_value ),
		OdooField<HpVersionProperty>.Many2One( nameof( version_id ), static ( r, v ) => r.version_id = v, static r => r.version_id ),
		OdooField<HpVersionProperty>.Many2One( nameof( prop_id ), static ( r, v ) => r.prop_id = v, static r => r.prop_id ),
		OdooField<HpVersionProperty>.Many2One( nameof( entry_id ), static ( r, v ) => r.entry_id = v, static r => r.entry_id ) );

	public string? prop_name { get; set; }
	public string? sw_config_name { get; set; }
	public string? text_value { get; set; }
	public float? number_value { get; set; }
	public bool? yesno_value { get; set; }
	public DateTime? date_value { get; set; }
	public Many2One? version_id { get; set; }
	public Many2One? prop_id { get; set; }
	public Many2One? entry_id { get; set; }

	public PropertyType GetValueType()
	{
		if( prop_id?.id is int propId
			&& OdooDefaults.Instance?.Lookups.IdToProp.TryGetValue( propId, out HpProperty? prop ) is true )
		{
			PropertyType? declared = prop.prop_type switch
			{
				"text" => PropertyType.Text,
				"number" => PropertyType.Number,
				"yesno" => PropertyType.Yesno,
				"date" => PropertyType.Date,
				_ => null,
			};
			if( declared is { } matched )
				return matched;
		}

		if( !string.IsNullOrEmpty( text_value ) && text_value != "False" )
			return PropertyType.Text;
		if( date_value is not null )
			return PropertyType.Date;
		if( number_value is not null and not 0f )
			return PropertyType.Number;
		if( yesno_value is true )
			return PropertyType.Yesno;
		if( number_value is not null && yesno_value is null && text_value is null )
			return PropertyType.Number;
		if( yesno_value is not null && number_value is null && text_value is null )
			return PropertyType.Yesno;
		return PropertyType.None;
	}

	public static HpVersionProperty? FromSwProperty(
		string config,
		string name,
		string type,
		object? value,
		int versionId,
		Many2One? commitId )
	{
		OdooLookupCache lookups = OdooDefaults.Instance.Lookups;
		HpProperty? known = null;
		bool isKnown = lookups.ExtToProp?.TryGetValue( name, out known ) ?? false;
		if( !isKnown && lookups.RestrictProperties is not false )
			return null;

		HpVersionProperty property = new()
		{
			sw_config_name = config == "" ? null : config,
			version_id = versionId,
			commit_id = commitId,
		};
		if( known is not null )
			property.prop_id = known.id ?? 0;
		else
			property.prop_name = name;

		switch( type )
		{
			case "text":
				property.text_value = value as string ?? value?.ToString();
				break;
			case "date":
				if( value is DateTime dt )
					property.date_value = dt;
				else if( value is string ds && DateTime.TryParse( ds, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsedDate ) )
					property.date_value = parsedDate;
				break;
			case "yesno":
				if( value is bool b )
					property.yesno_value = b;
				else if( value is string bs && bool.TryParse( bs, out bool parsedBool ) )
					property.yesno_value = parsedBool;
				break;
			case "number":
				if( value is float f )
					property.number_value = f;
				else if( value is IConvertible )
				{
					try { property.number_value = Convert.ToSingle( value, CultureInfo.InvariantCulture ); }
					catch( Exception e ) when( e is FormatException or OverflowException or InvalidCastException ) { }
				}
				break;
		}
		return property;
	}
}
