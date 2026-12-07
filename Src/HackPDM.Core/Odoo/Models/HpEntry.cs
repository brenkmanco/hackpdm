using HackPDM.Core.Pdm;

namespace HackPDM.Core.Odoo.Models;

public sealed class HpEntry : HpRecord<HpEntry>, IOdooModel<HpEntry>
{
	public static string ModelName => "hp.entry";
	public static OdooFieldMap<HpEntry> FieldMap { get; } = new(
		OdooField<HpEntry>.String( nameof( name ), static ( r, v ) => r.name = v, static r => r.name ),
		OdooField<HpEntry>.String( nameof( windows_complete_name ), static ( r, v ) => r.windows_complete_name = v, static r => r.windows_complete_name ),
		OdooField<HpEntry>.DateTime( nameof( checkout_date ), static ( r, v ) => r.checkout_date = v, static r => r.checkout_date ),
		OdooField<HpEntry>.Bool( nameof( deleted ), static ( r, v ) => r.deleted = v, static r => r.deleted ),
		OdooField<HpEntry>.Bool( nameof( is_checked_out ), static ( r, v ) => r.is_checked_out = v, static r => r.is_checked_out ),
		OdooField<HpEntry>.Many2One( nameof( latest_version_id ), static ( r, v ) => r.latest_version_id = v, static r => r.latest_version_id ),
		OdooField<HpEntry>.Many2One( nameof( dir_id ), static ( r, v ) => r.dir_id = v, static r => r.dir_id ),
		OdooField<HpEntry>.Many2One( nameof( type_id ), static ( r, v ) => r.type_id = v, static r => r.type_id ),
		OdooField<HpEntry>.Many2One( nameof( checkout_user ), static ( r, v ) => r.checkout_user = v, static r => r.checkout_user ),
		OdooField<HpEntry>.Many2One( nameof( checkout_node ), static ( r, v ) => r.checkout_node = v, static r => r.checkout_node ),
		OdooField<HpEntry>.Many2One( nameof( cat_id ), static ( r, v ) => r.cat_id = v, static r => r.cat_id ) );

	public EntryReturnType returnType { get; set; }

	public HackFile? LocalFile
	{
		get => field ??= GetLocalFile();
		set;
	}

	private HpType? TypeStore
		=> field ??= LocalFile?.TypeExt is { } ext
			&& OdooDefaults.Instance.ExtToType.TryGetValue( ext, out HpType? found )
				? found
				: null;

	private string? _name;
	private string? _windowsCompleteName;

	public string? name
	{
		get => _name ??= LocalFile?.Name;
		set => _name = value;
	}

	public string? windows_complete_name
	{
		get => _windowsCompleteName ??= LocalFile is { } local ? CommitOperations.ServerWindowsName( local ) : null;
		set => _windowsCompleteName = value;
	}

	public DateTime? checkout_date { get; set; }
	public bool? deleted { get; set; }
	public bool? is_checked_out { get; set; }
	public Many2One? latest_version_id { get; set; }
	public Many2One? dir_id { get; set; }

	public Many2One? type_id
	{
		get => field ??= TypeStore?.id;
		set;
	}

	public Many2One? checkout_user { get; set; }
	public Many2One? checkout_node { get; set; }

	public Many2One? cat_id
	{
		get => field ??= TypeStore?.cat_id;
		set;
	}

	public HackFile? GetLocalFile()
	{
		if( !string.IsNullOrEmpty( _windowsCompleteName ) )
			return HackFile.GetFromPath( PwaPaths.ToAbsolute( _windowsCompleteName ), computeChecksum: false );
		if( dir_id?.name is { Length: > 0 } dir && !string.IsNullOrEmpty( _name ) && PwaPaths.ToAbsolute( dir ) is { } absDir )
			return HackFile.GetFromPath( Path.Combine( absDir, _name ), computeChecksum: false );
		return null;
	}

	public bool CanCheckOut() => ( checkout_user?.id is null or 0 ) && deleted is not true;

	public bool CanUnCheckOut( int? userId = null )
		=> checkout_user is not null && checkout_user == ( userId ?? OdooDefaults.Instance.OdooId );

	public override string ToString() => name ?? "";
}
