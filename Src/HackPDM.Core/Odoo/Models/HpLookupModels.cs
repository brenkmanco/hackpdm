namespace HackPDM.Core.Odoo.Models;

public sealed class HpCategory : HpRecord<HpCategory>, IOdooModel<HpCategory>
{
	public static string ModelName => "hp.category";
	public static OdooFieldMap<HpCategory> FieldMap { get; } = new(
		OdooField<HpCategory>.String( nameof( name ), static ( r, v ) => r.name = v, static r => r.name ),
		OdooField<HpCategory>.String( nameof( cat_description ), static ( r, v ) => r.cat_description = v, static r => r.cat_description ),
		OdooField<HpCategory>.Bool( nameof( track_version ), static ( r, v ) => r.track_version = v, static r => r.track_version ),
		OdooField<HpCategory>.Bool( nameof( track_depends ), static ( r, v ) => r.track_depends = v, static r => r.track_depends ) );

	public string? name { get; set; }
	public string? cat_description { get; set; }
	public bool? track_version { get; set; }
	public bool? track_depends { get; set; }

	public override string ToString() => name ?? "";
}

public sealed class HpEntryNameFilter : HpRecord<HpEntryNameFilter>, IOdooModel<HpEntryNameFilter>
{
	public static string ModelName => "hp.entry.name.filter";
	public static OdooFieldMap<HpEntryNameFilter> FieldMap { get; } = new(
		OdooField<HpEntryNameFilter>.String( nameof( name_proto ), static ( r, v ) => r.name_proto = v, static r => r.name_proto ),
		OdooField<HpEntryNameFilter>.String( nameof( name_regex ), static ( r, v ) => r.name_regex = v, static r => r.name_regex ),
		OdooField<HpEntryNameFilter>.String( nameof( description ), static ( r, v ) => r.description = v, static r => r.description ) );

	public string? name_proto { get; set; }
	public string? name_regex { get; set; }
	public string? description { get; set; }
}

public sealed class HpNode : HpRecord<HpNode>, IOdooModel<HpNode>
{
	public static string ModelName => "hp.node";
	public static OdooFieldMap<HpNode> FieldMap { get; } = new(
		OdooField<HpNode>.String( nameof( name ), static ( r, v ) => r.name = v, static r => r.name ) );

	public string? name { get; set; }
}

public sealed class HpProperty : HpRecord<HpProperty>, IOdooModel<HpProperty>
{
	public static string ModelName => "hp.property";
	public static OdooFieldMap<HpProperty> FieldMap { get; } = new(
		OdooField<HpProperty>.String( nameof( name ), static ( r, v ) => r.name = v, static r => r.name ),
		OdooField<HpProperty>.String( nameof( prop_type ), static ( r, v ) => r.prop_type = v, static r => r.prop_type ),
		OdooField<HpProperty>.Bool( nameof( active ), static ( r, v ) => r.active = v, static r => r.active ) );

	public string? name { get; set; }
	public string? prop_type { get; set; }
	public bool? active { get; set; }
}

public sealed class HpRecordStaged : HpRecord<HpRecordStaged>, IOdooModel<HpRecordStaged>
{
	public static string ModelName => "hp.record.staged";
	public static OdooFieldMap<HpRecordStaged> FieldMap { get; } = new(
		OdooField<HpRecordStaged>.String( nameof( target_model ), static ( r, v ) => r.target_model = v, static r => r.target_model ),
		OdooField<HpRecordStaged>.Int( nameof( target_id ), static ( r, v ) => r.target_id = v, static r => r.target_id ),
		OdooField<HpRecordStaged>.JsonObject( nameof( payload ), static ( r, v ) => r.payload = v, static r => r.payload ),
		OdooField<HpRecordStaged>.Many2One( nameof( committing_id ), static ( r, v ) => r.committing_id = v, static r => r.committing_id ) );

	public string? target_model { get; set; }
	public int? target_id { get; set; }
	public Dictionary<string, object?>? payload { get; set; }
	public Many2One? committing_id { get; set; }
}

public sealed class HpSetting : HpRecord<HpSetting>, IOdooModel<HpSetting>
{
	public static string ModelName => "hp.settings";
	public static OdooFieldMap<HpSetting> FieldMap { get; } = new(
		OdooField<HpSetting>.String( nameof( name ), static ( r, v ) => r.name = v, static r => r.name ),
		OdooField<HpSetting>.String( nameof( description ), static ( r, v ) => r.description = v, static r => r.description ),
		OdooField<HpSetting>.String( nameof( type ), static ( r, v ) => r.type = v, static r => r.type ),
		OdooField<HpSetting>.Bool( nameof( bool_value ), static ( r, v ) => r.bool_value = v, static r => r.bool_value ),
		OdooField<HpSetting>.Int( nameof( int_value ), static ( r, v ) => r.int_value = v, static r => r.int_value ),
		OdooField<HpSetting>.String( nameof( char_value ), static ( r, v ) => r.char_value = v, static r => r.char_value ),
		OdooField<HpSetting>.Float( nameof( float_value ), static ( r, v ) => r.float_value = v, static r => r.float_value ),
		OdooField<HpSetting>.DateTime( nameof( date_value ), static ( r, v ) => r.date_value = v, static r => r.date_value ) );

	public string? name { get; set; }
	public string? description { get; set; }
	public string? type { get; set; }
	public bool? bool_value { get; set; }
	public int? int_value { get; set; }
	public string? char_value { get; set; }
	public float? float_value { get; set; }
	public DateTime? date_value { get; set; }
}

public sealed class HpType : HpRecord<HpType>, IOdooModel<HpType>
{
	public static string ModelName => "hp.type";
	public static OdooFieldMap<HpType> FieldMap { get; } = new(
		OdooField<HpType>.String( nameof( description ), static ( r, v ) => r.description = v, static r => r.description ),
		OdooField<HpType>.String( nameof( file_ext ), static ( r, v ) => r.file_ext = v, static r => r.file_ext ),
		OdooField<HpType>.String( nameof( type_regex ), static ( r, v ) => r.type_regex = v, static r => r.type_regex ),
		OdooField<HpType>.Bytes( nameof( icon ), static ( r, v ) => r.icon = v, static r => r.icon ),
		OdooField<HpType>.Many2One( nameof( cat_id ), static ( r, v ) => r.cat_id = v, static r => r.cat_id ) );

	public string? description { get; set; }
	public string? file_ext { get; set; }
	public string? type_regex { get; set; }
	public byte[]? icon { get; set; }
	public Many2One? cat_id { get; set; }
}

public sealed class HpUser : HpRecord<HpUser>, IOdooModel<HpUser>
{
	public static string ModelName => "res.users";
	public static OdooFieldMap<HpUser> FieldMap { get; } = new(
		[ nameof( name ), nameof( active ) ],
		OdooField<HpUser>.String( nameof( name ), static ( r, v ) => r.name = v, static r => r.name ),
		OdooField<HpUser>.String( nameof( login ), static ( r, v ) => r.login = v, static r => r.login ),
		OdooField<HpUser>.String( nameof( email ), static ( r, v ) => r.email = v, static r => r.email ),
		OdooField<HpUser>.String( nameof( signature ), static ( r, v ) => r.signature = v, static r => r.signature ),
		OdooField<HpUser>.DateTime( nameof( login_date ), static ( r, v ) => r.login_date = v, static r => r.login_date ),
		OdooField<HpUser>.Bool( nameof( active ), static ( r, v ) => r.active = v, static r => r.active ),
		OdooField<HpUser>.Many2One( nameof( company_id ), static ( r, v ) => r.company_id = v, static r => r.company_id ) );

	public string? name { get; set; }
	public string? login { get; set; }
	public string? email { get; set; }
	public string? signature { get; set; }
	public DateTime? login_date { get; set; }
	public bool? active { get; set; }
	public Many2One? company_id { get; set; }

	public override string ToString() => name ?? id?.ToString() ?? "";
}

public sealed class HpVersionRelationship : HpRecord<HpVersionRelationship>, IOdooModel<HpVersionRelationship>
{
	public static string ModelName => "hp.version.relationship";
	public static OdooFieldMap<HpVersionRelationship> FieldMap { get; } = new(
		OdooField<HpVersionRelationship>.Many2One( nameof( parent_id ), static ( r, v ) => r.parent_id = v, static r => r.parent_id ),
		OdooField<HpVersionRelationship>.Many2One( nameof( child_id ), static ( r, v ) => r.child_id = v, static r => r.child_id ) );

	public Many2One? parent_id { get; set; }
	public Many2One? child_id { get; set; }
}

public sealed class IrAttachment : HpRecord<IrAttachment>, IOdooModel<IrAttachment>
{
	public static string ModelName => "ir.attachment";
	public static OdooFieldMap<IrAttachment> FieldMap { get; } = new(
		OdooField<IrAttachment>.String( nameof( name ), static ( r, v ) => r.name = v, static r => r.name ),
		OdooField<IrAttachment>.String( nameof( res_model ), static ( r, v ) => r.res_model = v, static r => r.res_model ),
		OdooField<IrAttachment>.String( nameof( checksum ), static ( r, v ) => r.checksum = v, static r => r.checksum ),
		OdooField<IrAttachment>.String( nameof( mimetype ), static ( r, v ) => r.mimetype = v, static r => r.mimetype ),
		OdooField<IrAttachment>.String( nameof( type ), static ( r, v ) => r.type = v, static r => r.type ),
		OdooField<IrAttachment>.Long( nameof( file_size ), static ( r, v ) => r.file_size = v, static r => r.file_size ),
		OdooField<IrAttachment>.Many2One( nameof( res_id ), static ( r, v ) => r.res_id = v, static r => r.res_id ) );

	public string? name { get; set; }
	public string? res_model { get; set; }
	public string? checksum { get; set; }
	public string? mimetype { get; set; }
	public string? type { get; set; }
	public long? file_size { get; set; }
	public Many2One? res_id { get; set; }
}