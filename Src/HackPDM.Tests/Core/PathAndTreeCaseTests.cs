using HackPDM.Tests.Characterization;
using HackPDM.Tests.Operations;

namespace HackPDM.Tests.Core;

[Collection( SharedStateCollection.Name )]
public sealed class PathAndTreeCaseTests
{
	[Fact]
	public void PwaPathsAndLocalFileWriter_ResolveExistingCaseVariantSegments_WithoutDuplicates()
	{
		using PwaScope pwa = new( create: true );
		string existingDir = Directory.CreateDirectory( Path.Combine( pwa.Absolute, "projects", "parts" ) ).FullName;
		string existingFile = Path.Combine( existingDir, "Part.txt" );
		File.WriteAllText( existingFile, "existing" );

		Assert.Equal( existingFile, PwaPaths.ToAbsolute( @"root\Projects\Parts\part.txt" ) );
		Assert.Equal( existingDir, PwaPaths.ToAbsolute( @"root\Projects\Parts" ) );
		HackFile target = new() { Name = "part.txt", DirectoryName = @"Projects\Parts" };
		Assert.Equal( existingFile, LocalFileWriter.LocalTargetPath( target ) );
		Assert.Equal( Path.Combine( existingDir, "NewPart.txt" ), PwaPaths.ToAbsolute( @"root\Projects\Parts\NewPart.txt" ) );
	}

	[Fact]
	public async Task DirectoryTreeService_AndEntryListService_MergeCaseMismatchedFoldersAndFiles()
	{
		byte[] fileBytes = "case-test-payload"u8.ToArray();
		string sha1 = TestKit.Sha1Hex( fileBytes );

		await using MockOdooServer server = new( call =>
		{
			if( call.Is( HpDirectory.ModelName, "get_children_directories_by_id" ) )
				return OdooRows.DirNode( 1, "root", new()
				{
					[ "Projects" ] = OdooRows.DirNode( 2, "Projects", new() { [ "Parts" ] = OdooRows.DirNode( 3, "Parts" ) } ),
				} );
			if( call.Is( HpDirectory.ModelName, "get_entries" ) )
				return new Dictionary<string, object?>
				{
					[ "part.txt" ] = OdooRows.GetEntriesItem( 10, "txt", "root / Projects / Parts / part.txt", fileBytes.Length, 100, sha1 ),
				};
			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
		OdooDefaults.Instance.Lookups = new OdooLookupCache { HpDirectoryRoot = new HpDirectory { id = 1, name = "root", IsRecord = true } };
		env.WriteVaultBytes( "projects/parts/Part.txt", fileBytes );
		Directory.CreateDirectory( Path.Combine( env.Vault, "projects", "parts", "LocalSub" ) );

		DirectoryNode? tree = await new QueryTree().LoadAsync();
		Assert.NotNull( tree );
		DirectoryNode projects = Assert.Single( tree!.Children );
		Assert.Equal( "Projects", projects.Name );
		Assert.True( projects.ExistsLocally );
		DirectoryNode parts = Assert.Single( projects.Children );
		Assert.Equal( "Parts", parts.Name );
		Assert.True( parts.ExistsLocally );
		DirectoryNode localSub = Assert.Single( parts.Children );
		Assert.Equal( "LocalSub", localSub.Name );
		Assert.False( localSub.IsRemote );

		EntryListResult list = await new QueryEntryList().LoadAsync( 3, @"root\Projects\Parts", false, false, CancellationToken.None );
		EntryRow row = Assert.Single( list.Rows );
		Assert.Equal( 10, row.Id );
		Assert.Equal( FileStatus.Ok, row.Status );
		Assert.Equal( 0, list.LocalOnlyCount );
		Assert.Equal( 1, list.LocalAndRemoteCount );
	}

	[Fact]
	public async Task EntryListService_PreservesDistinctLocalCaseDuplicatesOnLinux()
	{
		if( OperatingSystem.IsWindows() )
			return;

		using PwaScope pwa = new( create: true );
		File.WriteAllText( Path.Combine( pwa.Absolute, "dup.txt" ), "lower" );
		File.WriteAllText( Path.Combine( pwa.Absolute, "Dup.txt" ), "upper" );

		EntryListResult list = await new QueryEntryList().LoadAsync( null, "root", false, false, CancellationToken.None );
		Assert.Equal( 2, list.LocalOnlyCount );
		Assert.Equal( [ "Dup.txt", "dup.txt" ], list.Rows.Select( r => r.Name! ).Order( StringComparer.Ordinal ).ToArray() );
	}

	[Theory]
	[InlineData( null, new string[ 0 ] )]
	[InlineData( "", new string[ 0 ] )]
	[InlineData( "   ", new string[ 0 ] )]
	[InlineData( "root", new string[ 0 ] )]
	[InlineData( "root / Projects", new[] { "Projects" } )]
	[InlineData( "root / Projects / Bracket", new[] { "Projects", "Bracket" } )]
	[InlineData( "MyVault / Sub / Folder With Spaces", new[] { "Sub", "Folder With Spaces" } )]
	[InlineData( @"root\Projects\Bracket", new[] { "Projects", "Bracket" } )]
	public void PwaPaths_SegmentsBelowRoot_SplitsServerDirectoryWithoutWhitespaceArtifacts( string? completeName, string[] expected )
		=> Assert.Equal( expected, PwaPaths.SegmentsBelowRoot( completeName ) );
}
