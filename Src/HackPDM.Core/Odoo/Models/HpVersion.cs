using HackPDM.Core.Pdm;

namespace HackPDM.Core.Odoo.Models;

public sealed class HpVersion : HpRecord<HpVersion>, IOdooModel<HpVersion>
{
	public static string ModelName => "hp.version";
	public static OdooFieldMap<HpVersion> FieldMap { get; } = new(
		OdooField<HpVersion>.String( nameof( name ), static ( r, v ) => r.name = v, static r => r.name ),
		OdooField<HpVersion>.String( nameof( file_ext ), static ( r, v ) => r.file_ext = v, static r => r.file_ext ),
		OdooField<HpVersion>.String( nameof( checksum ), static ( r, v ) => r.checksum = v, static r => r.checksum ),
		OdooField<HpVersion>.String( nameof( windows_complete_name ), static ( r, v ) => r.windows_complete_name = v, static r => r.windows_complete_name ),
		OdooField<HpVersion>.Many2One( nameof( entry_id ), static ( r, v ) => r.entry_id = v, static r => r.entry_id ),
		OdooField<HpVersion>.Many2One( nameof( node_id ), static ( r, v ) => r.node_id = v, static r => r.node_id ),
		OdooField<HpVersion>.Many2One( nameof( dir_id ), static ( r, v ) => r.dir_id = v, static r => r.dir_id ),
		OdooField<HpVersion>.Many2One( nameof( checkout_user ), static ( r, v ) => r.checkout_user = v, static r => r.checkout_user ),
		OdooField<HpVersion>.Many2One( nameof( attachment_id ), static ( r, v ) => r.attachment_id = v, static r => r.attachment_id ),
		OdooField<HpVersion>.Many2Many( nameof( parent_ids ), static ( r, v ) => r.parent_ids = v, static r => r.parent_ids ),
		OdooField<HpVersion>.Many2Many( nameof( child_ids ), static ( r, v ) => r.child_ids = v, static r => r.child_ids ),
		OdooField<HpVersion>.DateTime( nameof( file_modify_stamp ), static ( r, v ) => r.file_modify_stamp = v, static r => r.file_modify_stamp ),
		OdooField<HpVersion>.Long( nameof( file_size ), static ( r, v ) => r.file_size = v, static r => r.file_size ),
		OdooField<HpVersion>.Bytes( nameof( preview_image ), static ( r, v ) => r.preview_image = v, static r => r.preview_image ),
		OdooField<HpVersion>.Bytes( nameof( file_contents ), static ( r, v ) => r.file_contents = v, static r => r.file_contents ) );

	public new static string[] UsualExcludedFields { get; } = [ nameof( preview_image ), nameof( file_contents ) ];

	public string? name { get; set; }
	public string? file_ext { get; set; }
	public string? checksum { get; set; }
	public string? windows_complete_name { get; set; }
	public Many2One? entry_id { get; set; }
	public Many2One? node_id { get; set; }
	public Many2One? dir_id { get; set; }
	public Many2One? checkout_user { get; set; }
	public Many2One? attachment_id { get; set; }
	public Many2Many? parent_ids { get; set; }
	public Many2Many? child_ids { get; set; }
	public DateTime? file_modify_stamp { get; set; }
	public long? file_size { get; set; }
	public byte[]? preview_image { get; set; }
	public byte[]? file_contents { get; set; }
	internal bool? IsEntryCheckedOutToCurrentUser { get; set; }

	public string? WinPathway
	{
		get => field ??= windows_complete_name is null ? null : PwaPaths.FolderOf( windows_complete_name );
		set;
	}

	public override void CompleteConstruction()
	{
		if( dir_id?.name is { Length: > 0 } directory )
			WinPathway = PwaPaths.ToRelative( directory );
		else if( HashedValues.GetValueOrDefault( "directory_complete_name" ) is string completeName )
			WinPathway = PwaPaths.ToRelative( completeName );
		base.CompleteConstruction();
	}

	public override string ToString() => name ?? "";
}