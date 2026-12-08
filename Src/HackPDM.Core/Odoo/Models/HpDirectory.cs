using HackPDM.Core.Pdm;

namespace HackPDM.Core.Odoo.Models;

public sealed class HpDirectory : HpRecord<HpDirectory>, IOdooModel<HpDirectory>
{
	public static string ModelName => "hp.directory";
	public static OdooFieldMap<HpDirectory> FieldMap { get; } = new(
		OdooField<HpDirectory>.String( nameof( name ), static ( r, v ) => r.name = v, static r => r.name ),
		OdooField<HpDirectory>.String( nameof( parent_path ), static ( r, v ) => r.parent_path = v, static r => r.parent_path ),
		OdooField<HpDirectory>.Many2One( nameof( parent_id ), static ( r, v ) => r.parent_id = v, static r => r.parent_id ),
		OdooField<HpDirectory>.Many2One( nameof( default_cat ), static ( r, v ) => r.default_cat = v, static r => r.default_cat ),
		OdooField<HpDirectory>.Bool( nameof( deleted ), static ( r, v ) => r.deleted = v, static r => r.deleted ),
		OdooField<HpDirectory>.Bool( nameof( sandboxed ), static ( r, v ) => r.sandboxed = v, static r => r.sandboxed ) );

	public string? name { get; set; }
	public string? parent_path { get; set; }
	public Many2One? parent_id { get; set; }
	public Many2One? default_cat { get; set; }
	public bool? deleted { get; set; }
	public bool? sandboxed { get; set; }

	public static async Task<Result<LastAvailableDirectory>> LastAvailableDirectory( IReadOnlyList<string> paths, CancellationToken token = default )
	{
		Result<OdooRow> last = await OdooRpc.ExecuteAsync<OdooRow>( ModelName, "last_available_directory", [ paths ], OdooRpc.LongTimeout, token ).ConfigureAwait( false );
		return last.Map( row => new LastAvailableDirectory( row?.Int( "index" ) ?? 0, row?.Int( "dir_id" ) ?? 1 ) );
	}

	public static async Task<HpDirectory[]?> CreateNew( IEnumerable<string> paths, CancellationToken token = default )
	{
		List<string> path = [ PwaPaths.Root, .. paths ];
		LastAvailableDirectory last = ( await LastAvailableDirectory( path, token ).ConfigureAwait( false ) ).Unwrap();
		int nextIndex = last.Index + 1;
		if( nextIndex >= path.Count )
			return await GetRecordByIdAsync( last.DirectoryId, token: token ).ConfigureAwait( false ) is { } existing ? [ existing ] : null;

		Many2One? defaultCategory = OdooDefaults.Instance.Lookups.HpCategories?.Any( c => c.id == 1 ) is true ? 1 : null;
		HpDirectory[] directories = new HpDirectory[ path.Count - nextIndex ];
		int lastParentId = last.DirectoryId;

		for( int i = nextIndex; i < path.Count; i++ )
		{
			token.ThrowIfCancellationRequested();
			HpDirectory newDirectory = new()
			{
				name = path[ i ],
				parent_id = lastParentId,
				sandboxed = false,
				deleted = false,
				default_cat = defaultCategory,
			};
			if( await newDirectory.CreateAsync( false, token: token ).ConfigureAwait( false ) == 0 )
				throw new InvalidOperationException( $"directory '{path[ i ]}' not created: {newDirectory.LastError}" );

			directories[ i - nextIndex ] = newDirectory;
			lastParentId = newDirectory.id ?? 0;
		}
		return directories;
	}

	public async Task<Result<SubdirectoryDto>> GetSubdirectoriesAsync(
		bool withEntries = true,
		CancellationToken token = default )
	{
		if( !IsRecord || id is not int directoryId )
			return Result<SubdirectoryDto>.Fail( "not a directory read from the server" );
		Result<OdooRow> tree = await OdooRpc.ExecuteAsync<OdooRow>(
			ModelName,
			"get_children_directories_by_id",
			[ directoryId, withEntries ],
			OdooRpc.LongTimeout,
			token ).ConfigureAwait( false );
		return tree.Map( static row => SubdirectoryDto.FromRow( row ?? [] ) );
	}

	public static async Task<Result<IReadOnlyList<RemoteEntryDto>>> GetEntriesAsync(
		int directoryId,
		bool showInActive = false,
		CancellationToken token = default )
	{
		Result<OdooRow> entries = await OdooRpc.ExecuteAsync<OdooRow>(
			ModelName,
			"get_entries",
			[ new object?[] { directoryId, showInActive } ],
			OdooRpc.LongTimeout,
			token ).ConfigureAwait( false );
		return entries.Map( RemoteEntryDto.ListFrom );
	}

	public static Task<Result<IReadOnlyList<int>>> GetDirectoryEntryIDsAsync(
		int directoryId, bool withSubEntries = false, bool withDeleted = false, CancellationToken token = default )
		=> directoryId != 0
			? OdooRpc.ExecuteAsync<IReadOnlyList<int>>( ModelName, "get_all_entry_ids", [ directoryId, withDeleted, withSubEntries ], 60_000, token )
			: Task.FromResult( Result<IReadOnlyList<int>>.Fail( "no directory" ) );
}
