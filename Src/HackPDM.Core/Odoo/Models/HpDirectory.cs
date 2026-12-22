using System.Text.Json;

using HackPDM.Core.Pdm;

namespace HackPDM.Core.Odoo.Models;

/// <summary>One direct active child directory with a hint indicating whether it contains active subfolders.</summary>
public sealed record DirectSubdirectoryDto( int Id, string Name, bool HasChildren );

/// <summary>Result returned by server directory logical or permanent delete RPCs.</summary>
public sealed record DirectoryDeleteResult(
	IReadOnlyList<int> DeletedDirectoryIds,
	IReadOnlyList<int> DeletedEntryIds )
{
	public static DirectoryDeleteResult Empty { get; } = new( [], [] );
}

public sealed class HpDirectory : HpRecord<HpDirectory>, IOdooModel<HpDirectory>
{
	private static readonly string[] s_directChildFields = [ nameof( id ), nameof( name ) ];
	private static readonly string[] s_grandchildParentFields = [ nameof( parent_id ) ];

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

	/// <summary>
	/// Fetches only direct active subdirectories of <paramref name="parentDirectoryId"/> plus one batched
	/// grandchild check so each child carries an accurate <see cref="DirectSubdirectoryDto.HasChildren"/> flag.
	/// </summary>
	public static async Task<Result<IReadOnlyList<DirectSubdirectoryDto>>> GetDirectSubdirectoriesAsync(
		int parentDirectoryId,
		CancellationToken token = default )
	{
		if( parentDirectoryId <= 0 ) {
			return Result<IReadOnlyList<DirectSubdirectoryDto>>.Fail( "no parent directory specified" );
		}

		OdooDomain childDomain = OdooDomain
			.Where( nameof( parent_id ), parentDirectoryId )
			.And( nameof( deleted ), false );
		Result<IReadOnlyList<OdooRow>> childRowsResult = await OdooRpc.SearchReadAsync(
			ModelName,
			childDomain,
			s_directChildFields,
			timeoutMs: OdooRpc.LongTimeout,
			token: token ).ConfigureAwait( false );
		if( !childRowsResult.Ok ) {
			return Result<IReadOnlyList<DirectSubdirectoryDto>>.Fail( childRowsResult.Error );
		}

		IReadOnlyList<OdooRow> childRows = childRowsResult.Value ?? [];
		List<(int Id, string Name)> children = ParseDirectChildren( childRows );
		if( children.Count == 0 ) {
			return Result<IReadOnlyList<DirectSubdirectoryDto>>.Success( [] );
		}

		int[] childIds = new int[ children.Count ];
		for( int i = 0; i < children.Count; i++ ) {
			childIds[ i ] = children[ i ].Id;
		}

		OdooDomain grandchildDomain = OdooDomain
			.Where( nameof( parent_id ), "in", childIds )
			.And( nameof( deleted ), false );
		Result<IReadOnlyList<OdooRow>> grandchildRowsResult = await OdooRpc.SearchReadAsync(
			ModelName,
			grandchildDomain,
			s_grandchildParentFields,
			timeoutMs: OdooRpc.LongTimeout,
			token: token ).ConfigureAwait( false );
		if( !grandchildRowsResult.Ok ) {
			return Result<IReadOnlyList<DirectSubdirectoryDto>>.Fail( grandchildRowsResult.Error );
		}

		HashSet<int> parentsWithChildren = CollectParentIds( grandchildRowsResult.Value ?? [] );
		DirectSubdirectoryDto[] result = new DirectSubdirectoryDto[ children.Count ];
		for( int i = 0; i < children.Count; i++ ) {
			(int childId, string childName) = children[ i ];
			result[ i ] = new DirectSubdirectoryDto( childId, childName, parentsWithChildren.Contains( childId ) );
		}
		return Result<IReadOnlyList<DirectSubdirectoryDto>>.Success( result );
	}

	private static List<(int Id, string Name)> ParseDirectChildren( IReadOnlyList<OdooRow> rows )
	{
		List<(int Id, string Name)> children = new( rows.Count );
		for( int i = 0; i < rows.Count; i++ ) {
			OdooRow row = rows[ i ];
			int childId = row.Id;
			string? childName = row.Text( nameof( name ) );
			if( childId > 0 && !string.IsNullOrEmpty( childName ) ) {
				children.Add( ( childId, childName ) );
			}
		}
		return children;
	}

	private static HashSet<int> CollectParentIds( IReadOnlyList<OdooRow> rows )
	{
		HashSet<int> parentIds = [];
		for( int i = 0; i < rows.Count; i++ ) {
			if( rows[ i ].RefId( nameof( parent_id ) ) is int pid and > 0 ) {
				parentIds.Add( pid );
			}
		}
		return parentIds;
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

	/// <summary>Soft-deletes directories and all active subtree directories and entries in one server transaction.</summary>
	public static async Task<Result<DirectoryDeleteResult>> LogicalDeleteAsync(
		IReadOnlyList<int>? dirIds,
		CancellationToken token = default )
	{
		if( dirIds is null ) {
			return Result<DirectoryDeleteResult>.Fail( "no directories specified" );
		}
		int[] validIds = [ .. dirIds.Where( static id => id > 0 ).Distinct() ];
		if( validIds.Length == 0 ) {
			return Result<DirectoryDeleteResult>.Success( DirectoryDeleteResult.Empty );
		}

		return await OdooRpc.ExecuteAndParseAsync(
			ModelName,
			"logical_delete",
			[ validIds ],
			json => Result<DirectoryDeleteResult>.Success( ParseDirectoryDeleteResult( json, validIds ) ),
			OdooRpc.BulkTimeout,
			token ).ConfigureAwait( false );
	}

	/// <summary>Permanently deletes directories and all subtree entries/versions/releases (admin only).</summary>
	public static async Task<Result<DirectoryDeleteResult>> PermanentDeleteAsync(
		IReadOnlyList<int>? dirIds,
		bool forceReleased = false,
		CancellationToken token = default )
	{
		if( dirIds is null ) {
			return Result<DirectoryDeleteResult>.Fail( "no directories specified" );
		}
		int[] validIds = [ .. dirIds.Where( static id => id > 0 ).Distinct() ];
		if( validIds.Length == 0 ) {
			return Result<DirectoryDeleteResult>.Success( DirectoryDeleteResult.Empty );
		}

		return await OdooRpc.ExecuteAndParseAsync(
			ModelName,
			"permanent_delete",
			[ validIds, forceReleased ],
			json => Result<DirectoryDeleteResult>.Success( ParseDirectoryDeleteResult( json, validIds ) ),
			OdooRpc.BulkTimeout,
			token ).ConfigureAwait( false );
	}

	/// <summary>Restores deleted directories (and optionally deleted descendant directories).</summary>
	public static async Task<Result<IReadOnlyList<int>>> RestoreAsync(
		IReadOnlyList<int>? dirIds,
		bool recursive = true,
		CancellationToken token = default )
	{
		if( dirIds is null ) {
			return Result<IReadOnlyList<int>>.Fail( "no directories specified" );
		}
		int[] validIds = [ .. dirIds.Where( static id => id > 0 ).Distinct() ];
		if( validIds.Length == 0 ) {
			return Result<IReadOnlyList<int>>.Success( [] );
		}

		return await OdooRpc.ExecuteAndParseAsync(
			ModelName,
			"restore",
			[ validIds, recursive ],
			json => Result<IReadOnlyList<int>>.Success( ParseRestoredDirectoryIds( json, validIds ) ),
			OdooRpc.BulkTimeout,
			token ).ConfigureAwait( false );
	}

	private static DirectoryDeleteResult ParseDirectoryDeleteResult( JsonElement json, IReadOnlyList<int> requestedIds )
	{
		if( json.ValueKind == JsonValueKind.Object ) {
			IReadOnlyList<int> deletedDirs = json.TryGetProperty( "deleted_dir_ids", out JsonElement dirIdsEl )
				&& dirIdsEl.ValueKind == JsonValueKind.Array
				? ParseIntArray( dirIdsEl )
				: [];
			IReadOnlyList<int> deletedEntries = json.TryGetProperty( "deleted_entry_ids", out JsonElement entryIdsEl )
				&& entryIdsEl.ValueKind == JsonValueKind.Array
				? ParseIntArray( entryIdsEl )
				: [];
			return new DirectoryDeleteResult( deletedDirs, deletedEntries );
		}
		if( json.ValueKind == JsonValueKind.True ) {
			return new DirectoryDeleteResult( requestedIds, [] );
		}
		return DirectoryDeleteResult.Empty;
	}

	private static IReadOnlyList<int> ParseRestoredDirectoryIds( JsonElement json, IReadOnlyList<int> requestedIds )
	{
		if( json.ValueKind == JsonValueKind.Object ) {
			if( json.TryGetProperty( "restored_dir_ids", out JsonElement dirIdsEl ) && dirIdsEl.ValueKind == JsonValueKind.Array ) {
				return ParseIntArray( dirIdsEl );
			}
			if( json.TryGetProperty( "restored_ids", out JsonElement altIdsEl ) && altIdsEl.ValueKind == JsonValueKind.Array ) {
				return ParseIntArray( altIdsEl );
			}
			return [];
		}
		if( json.ValueKind == JsonValueKind.Array ) {
			return ParseIntArray( json );
		}
		if( json.ValueKind == JsonValueKind.True ) {
			return requestedIds;
		}
		return [];
	}

	private static List<int> ParseIntArray( JsonElement array )
	{
		List<int> ids = new( array.GetArrayLength() );
		foreach( JsonElement item in array.EnumerateArray() ) {
			if( item.ValueKind == JsonValueKind.Number && item.TryGetInt32( out int id ) && id > 0 ) {
				ids.Add( id );
			}
		}
		return ids;
	}
}