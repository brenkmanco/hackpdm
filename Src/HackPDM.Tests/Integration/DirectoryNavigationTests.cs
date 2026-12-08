namespace HackPDM.Tests.Integration;

/// <summary>Verifies file-manager server RPC shapes against seeded Odoo smoke data (Odoo/ci/seed_smoke_data.py).</summary>
[Collection( OdooCollection.Name )]
public class DirectoryNavigationTests
{
	private static readonly string[] SeededEntries = [ "bracket.txt", "plate.txt", "readme.txt" ];
	public DirectoryNavigationTests() => OdooTestServer.ConfigureClient();

	private static async Task<HpDirectory> RootAsync()
	{
		await OdooTestServer.LoginAsync();
		var root = await HpDirectory.GetRecordByIdAsync( 1 );
		Assert.True( root is not null, "hp.directory 1 not found (seed with Odoo/ci/seed_smoke_data.py)" );
		return root!;
	}

	private static async Task<SubdirectoryDto> TreeAsync()
	{
		Result<SubdirectoryDto> tree = await ( await RootAsync() ).GetSubdirectoriesAsync( false );
		Assert.True( tree.Ok, $"get_children_directories_by_id failed: {tree.Error}" );
		return tree.Value!;
	}

	private static SubdirectoryDto Child( SubdirectoryDto directory, string name )
	{
		SubdirectoryDto? child = directory.Directories.FirstOrDefault( d => d.Name == name );
		Assert.True( child is not null,
			$"'{directory.Name}' has no child '{name}'; children: {string.Join( ", ", directory.Directories.Select( d => d.Name ) )}" );
		return child!;
	}

	private static async Task<IReadOnlyList<RemoteEntryDto>> EntriesAsync( int directoryId )
	{
		var entries = await HpDirectory.GetEntriesAsync( directoryId );
		Assert.True( entries.Ok, $"get_entries({directoryId}) failed: {entries.Error}" );
		return entries.Value!;
	}

	private static async Task<int> PartsDirectoryIdAsync() => Child( Child( await TreeAsync(), "Projects" ), "Parts" ).Id;

	private static async Task<int> LatestVersionIdAsync( string entryName )
		=> ( await EntriesAsync( await PartsDirectoryIdAsync() ) ).Single( e => e.Name == entryName ).LatestVersionId ?? 0;

	[OdooFact]
	public async Task RootDirectory_LoadsAsRecord()
	{
		var root = await RootAsync();
		Assert.Equal( "root", root.name );
		Assert.True( root.IsRecord );
	}

	[OdooFact]
	public async Task DirectoryTree_ContainsSeededHierarchy()
	{
		var tree = await TreeAsync();
		Assert.Equal( "root", tree.Name );
		Assert.Equal( 1, tree.Id );
		Child( tree, "Library" );
		Assert.Empty( Child( Child( tree, "Projects" ), "Parts" ).Directories );
	}

	[OdooFact]
	public async Task DirectoryEntries_ListSeededFiles()
	{
		var entries = await EntriesAsync( await PartsDirectoryIdAsync() );
		Assert.Equal( SeededEntries, entries.Select( e => e.Name ).Order().ToArray() );
		foreach( RemoteEntryDto entry in entries )
		{
			Assert.True( entry.Id > 0 );
			Assert.True( entry.LatestVersionId > 0, $"{entry.Name} has no latest version" );
			Assert.Equal( "txt", entry.Type );
			Assert.EndsWith( $"Parts / {entry.Name}", entry.FullName );
		}
	}

	[OdooFact]
	public async Task DirectoryEntries_EmptyDirectory_ReturnsNoEntries()
		=> Assert.Empty( await EntriesAsync( Child( await TreeAsync(), "Library" ).Id ) );

	[OdooFact]
	public async Task DownloadContents_DecodesBase64FileContents()
	{
		var version = ( await HpVersion.GetRecordByIdAsync(
			await LatestVersionIdAsync( "bracket.txt" ), excludedFields: [ "file_contents", "preview_image" ] ) )!;
		byte[]? contents = await version.DownloadContentsAsync();
		Assert.NotNull( contents );
		Assert.Equal( "hackpdm smoke test file bracket.txt\n", Encoding.UTF8.GetString( contents! ) );
	}

	[OdooFact]
	public async Task EntryVersions_AreReadable()
	{
		int latest = await LatestVersionIdAsync( "bracket.txt" );
		var version = await HpVersion.GetRecordByIdAsync( latest );
		Assert.True( version is not null, $"hp.version {latest} not readable" );
		Assert.Equal( "bracket.txt", version!.name );
		Assert.True( version.file_size > 0 );
	}
}
