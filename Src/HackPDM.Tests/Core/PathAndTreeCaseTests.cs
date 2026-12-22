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
		Assert.Equal( existingFile,
			LocalFileWriter.LocalTargetPath( new() { Name = "part.txt", DirectoryName = @"Projects\Parts" } ) );
		Assert.Equal( Path.Combine( existingDir, "NewPart.txt" ), PwaPaths.ToAbsolute( @"root\Projects\Parts\NewPart.txt" ) );
	}

	[Fact]
	public async Task DirectoryTreeService_AndEntryListService_MergeCaseMismatchedFoldersAndFiles()
	{
		byte[] fileBytes = "case-test-payload"u8.ToArray();
		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "get_children_directories_by_id", OdooRows.DirNode( 1, "root", new()
			{
				[ "Projects" ] = OdooRows.DirNode( 2, "Projects", new() { [ "Parts" ] = OdooRows.DirNode( 3, "Parts" ) } ),
			} ) )
			.On( HpDirectory.ModelName, "get_entries", new Dictionary<string, object?>
			{
				[ "part.txt" ] = OdooRows.GetEntriesItem( 10, "txt", "root / Projects / Parts / part.txt",
					fileBytes.Length, 100, TestKit.Sha1Hex( fileBytes ) ),
			} )
			.Host()
			.WithRootDir();

		host.WriteVaultBytes( "projects/parts/Part.txt", fileBytes );
		Directory.CreateDirectory( Path.Combine( host.Vault, "projects", "parts", "LocalSub" ) );

		DirectoryNode? tree = await new QueryTree().LoadAsync();
		Assert.NotNull( tree );
		Assert.True( tree!.ChildrenLoaded );
		Assert.True( tree.HasChildrenHint );
		DirectoryNode projects = Assert.Single( tree.Children );
		Assert.Equal( "Projects", projects.Name );
		Assert.True( projects.ExistsLocally );
		Assert.True( projects.ChildrenLoaded );
		Assert.True( projects.HasChildrenHint );
		DirectoryNode parts = Assert.Single( projects.Children );
		Assert.Equal( "Parts", parts.Name );
		Assert.True( parts.ExistsLocally );
		Assert.True( parts.ChildrenLoaded );
		Assert.True( parts.HasChildrenHint );
		DirectoryNode localSub = Assert.Single( parts.Children );
		Assert.Equal( "LocalSub", localSub.Name );
		Assert.False( localSub.IsRemote );
		Assert.True( localSub.ChildrenLoaded );
		Assert.False( localSub.HasChildrenHint );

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

	[Fact]
	public async Task QueryTree_LoadRootLayerAsync_LoadsOnlyDirectChildren_WithAccurateHasChildrenHint()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "get_children_directories_by_id",
				_ => throw new InvalidOperationException( "LoadRootLayerAsync must not call recursive get_children_directories_by_id" ) )
			.On( HpDirectory.ModelName, "search_read", call =>
			{
				if( call.FieldsJson.Contains( "\"name\"", StringComparison.Ordinal ) ) {
					Assert.Contains( "[\"parent_id\",\"=\",1]", call.DomainJson, StringComparison.Ordinal );
					return new object[]
					{
						new { id = 2, name = "Projects" },
						new { id = 3, name = "EmptyRemote" },
					};
				}
				// Batched grandchild check for childIds [2, 3]: only Projects (2) has a remote subfolder.
				Assert.Contains( "\"in\"", call.DomainJson, StringComparison.Ordinal );
				return new object[]
				{
					new { id = 4, parent_id = OdooRows.M2O( 2, "Projects" ) },
				};
			} )
			.Host()
			.WithRootDir( 1, "root" );

		Directory.CreateDirectory( Path.Combine( host.Vault, "projects" ) );
		Directory.CreateDirectory( Path.Combine( host.Vault, "EmptyRemote", "LocalGrandchild" ) );
		Directory.CreateDirectory( Path.Combine( host.Vault, "LocalWithSub", "Child" ) );
		Directory.CreateDirectory( Path.Combine( host.Vault, "LocalLeaf" ) );

		DirectoryNode? root = await new QueryTree().LoadRootLayerAsync();

		Assert.NotNull( root );
		Assert.True( root!.ChildrenLoaded );
		Assert.True( root.HasChildrenHint );
		Assert.True( root.ExistsLocally );
		Assert.Equal( [ "EmptyRemote", "LocalLeaf", "LocalWithSub", "Projects" ], root.Children.Select( static c => c.Name ) );

		// Strictly single-layer: no child layer is eagerly materialized.
		Assert.All( root.Children, static child =>
		{
			Assert.False( child.ChildrenLoaded );
			Assert.Empty( child.Children );
		} );

		DirectoryNode projects = root.FindChild( "Projects" )!;
		Assert.Equal( 2, projects.DirectoryId );
		Assert.True( projects.ExistsLocally );
		Assert.True( projects.HasChildrenHint );
		Assert.True( projects.HasSubfolders );

		DirectoryNode emptyRemote = root.FindChild( "EmptyRemote" )!;
		Assert.Equal( 3, emptyRemote.DirectoryId );
		Assert.True( emptyRemote.ExistsLocally );
		Assert.True( emptyRemote.HasChildrenHint );

		DirectoryNode localWithSub = root.FindChild( "LocalWithSub" )!;
		Assert.False( localWithSub.IsRemote );
		Assert.True( localWithSub.ExistsLocally );
		Assert.True( localWithSub.HasChildrenHint );

		DirectoryNode localLeaf = root.FindChild( "LocalLeaf" )!;
		Assert.False( localLeaf.IsRemote );
		Assert.True( localLeaf.ExistsLocally );
		Assert.False( localLeaf.HasChildrenHint );
		Assert.False( localLeaf.HasSubfolders );

		Assert.Equal( 2, host.Calls.Count( static c => c.Is( HpDirectory.ModelName, "search_read" ) ) );
		Assert.DoesNotContain( host.Calls, static c => c.Is( HpDirectory.ModelName, "get_children_directories_by_id" ) );
	}

	[Fact]
	public async Task QueryTree_LoadChildrenLayerAsync_UsesCacheUnlessForceRemote_AndPreservesLoadedSubtrees()
	{
		bool includeNewSibling = false;
		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "search_read", call =>
			{
				bool isChildQuery = call.FieldsJson.Contains( "\"name\"", StringComparison.Ordinal );
				if( isChildQuery ) {
					if( call.DomainJson.Contains( "[\"parent_id\",\"=\",1]", StringComparison.Ordinal ) ) {
						return new object[] { new { id = 2, name = "Projects" } };
					}
					if( call.DomainJson.Contains( "[\"parent_id\",\"=\",2]", StringComparison.Ordinal ) ) {
						return includeNewSibling
							? new object[] { new { id = 4, name = "Parts" }, new { id = 6, name = "NewSibling" } }
							: new object[] { new { id = 4, name = "Parts" } };
					}
					if( call.DomainJson.Contains( "[\"parent_id\",\"=\",4]", StringComparison.Ordinal ) ) {
						return new object[] { new { id = 5, name = "Sub" } };
					}
					return Array.Empty<object>();
				}

				if( call.DomainJson.Contains( "[2]", StringComparison.Ordinal ) ) {
					return new object[] { new { id = 4, parent_id = OdooRows.M2O( 2, "Projects" ) } };
				}
				if( call.DomainJson.Contains( "[4", StringComparison.Ordinal ) ) {
					return new object[] { new { id = 5, parent_id = OdooRows.M2O( 4, "Parts" ) } };
				}
				return Array.Empty<object>();
			} )
			.Host()
			.WithRootDir( 1, "root" );

		QueryTree query = new();
		DirectoryNode? root = await query.LoadRootLayerAsync();
		Assert.NotNull( root );
		DirectoryNode projects = root!.FindChild( "Projects" )!;

		Assert.True( await query.LoadChildrenLayerAsync( projects, @"root\Projects" ) );
		DirectoryNode parts = projects.FindChild( "Parts" )!;
		Assert.True( await query.LoadChildrenLayerAsync( parts, @"root\Projects\Parts" ) );
		DirectoryNode sub = Assert.Single( parts.Children );
		Assert.Equal( "Sub", sub.Name );

		// Cache hit: forceRemote == false must issue zero RPCs.
		host.ClearCalls();
		Assert.True( await query.LoadChildrenLayerAsync( projects, @"root\Projects", forceRemote: false ) );
		Assert.Empty( host.Calls );

		// forceRemote == true refreshes Projects layer while preserving Parts' already-loaded subtree.
		includeNewSibling = true;
		Assert.True( await query.LoadChildrenLayerAsync( projects, @"root\Projects", forceRemote: true ) );
		Assert.NotEmpty( host.Calls );
		Assert.Equal( [ "NewSibling", "Parts" ], projects.Children.Select( static c => c.Name ) );
		DirectoryNode preservedParts = projects.FindChild( "Parts" )!;
		Assert.Same( parts, preservedParts );
		Assert.True( preservedParts.ChildrenLoaded );
		Assert.Same( sub, Assert.Single( preservedParts.Children ) );
	}

	[Fact]
	public async Task QueryTree_EnsurePathLoadedAsync_LoadsOnlyLayersAlongTargetPath()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "search_read", call =>
			{
				bool isChildQuery = call.FieldsJson.Contains( "\"name\"", StringComparison.Ordinal );
				if( isChildQuery ) {
					if( call.DomainJson.Contains( "[\"parent_id\",\"=\",1]", StringComparison.Ordinal ) ) {
						return new object[]
						{
							new { id = 2, name = "Projects" },
							new { id = 7, name = "Archive" },
						};
					}
					if( call.DomainJson.Contains( "[\"parent_id\",\"=\",2]", StringComparison.Ordinal ) ) {
						return new object[]
						{
							new { id = 4, name = "Parts" },
							new { id = 8, name = "Docs" },
						};
					}
					if( call.DomainJson.Contains( "[\"parent_id\",\"=\",4]", StringComparison.Ordinal ) ) {
						return new object[] { new { id = 5, name = "Brackets" } };
					}
					return Array.Empty<object>();
				}

				if( call.DomainJson.Contains( "[2,7]", StringComparison.Ordinal ) ) {
					return new object[]
					{
						new { id = 4, parent_id = OdooRows.M2O( 2, "Projects" ) },
						new { id = 9, parent_id = OdooRows.M2O( 7, "Archive" ) },
					};
				}
				if( call.DomainJson.Contains( "[4,8]", StringComparison.Ordinal ) ) {
					return new object[] { new { id = 5, parent_id = OdooRows.M2O( 4, "Parts" ) } };
				}
				return Array.Empty<object>();
			} )
			.Host()
			.WithRootDir( 1, "root" );

		QueryTree query = new();
		DirectoryNode? root = await query.LoadRootLayerAsync();
		Assert.NotNull( root );
		host.ClearCalls();

		Lock treeLock = new();
		DirectoryNode? target = await query.EnsurePathLoadedAsync( root!, [ "Projects", "Parts", "Brackets" ], treeLock: treeLock );
		Assert.NotNull( target );
		Assert.Equal( 5, target!.DirectoryId );
		Assert.Equal( "Brackets", target.Name );

		DirectoryNode projects = root!.FindChild( "Projects" )!;
		DirectoryNode archive = root.FindChild( "Archive" )!;
		DirectoryNode parts = projects.FindChild( "Parts" )!;
		DirectoryNode docs = projects.FindChild( "Docs" )!;

		Assert.True( projects.ChildrenLoaded );
		Assert.True( parts.ChildrenLoaded );
		Assert.False( archive.ChildrenLoaded );
		Assert.False( docs.ChildrenLoaded );
		Assert.False( target.ChildrenLoaded );

		Assert.Null( await query.EnsurePathLoadedAsync( root, [ "Projects", "DoesNotExist" ] ) );
	}

	[Fact]
	public async Task HpDirectory_GetDirectSubdirectoriesAsync_DetectsGrandchildren_AcrossMany2OneAndIntParentIds()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "search_read", call =>
			{
				if( call.FieldsJson.Contains( "\"name\"", StringComparison.Ordinal ) ) {
					Assert.Contains( "[\"parent_id\",\"=\",1]", call.DomainJson, StringComparison.Ordinal );
					return new object[]
					{
						new { id = 2, name = "Catalog" },
						new { id = 3, name = "Designed" },
						new { id = 4, name = "temp" },
					};
				}
				return new object[]
				{
					new { id = 20, parent_id = OdooRows.M2O( 2, "root / Catalog" ) },
					new { id = 30, parent_id = 3 },
				};
			} )
			.Host()
			.WithRootDir( 1, "root" );

		Result<IReadOnlyList<DirectSubdirectoryDto>> result = await HpDirectory.GetDirectSubdirectoriesAsync( 1 );
		Assert.True( result.Ok );
		IReadOnlyList<DirectSubdirectoryDto> dirs = result.Value!;
		Assert.Equal( 3, dirs.Count );

		DirectSubdirectoryDto catalog = Assert.Single( dirs, static d => d.Id == 2 );
		Assert.Equal( "Catalog", catalog.Name );
		Assert.True( catalog.HasChildren );

		DirectSubdirectoryDto designed = Assert.Single( dirs, static d => d.Id == 3 );
		Assert.Equal( "Designed", designed.Name );
		Assert.True( designed.HasChildren );

		DirectSubdirectoryDto temp = Assert.Single( dirs, static d => d.Id == 4 );
		Assert.Equal( "temp", temp.Name );
		Assert.False( temp.HasChildren );
	}

	[Fact]
	public async Task QueryTree_LoadChildrenLayerAsync_ResolvesUnrealizedSubfolders_AndClearsStaleHintWhenEmpty()
	{
		bool catalogStillHasChild = true;
		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "search_read", call =>
			{
				bool isChildQuery = call.FieldsJson.Contains( "\"name\"", StringComparison.Ordinal );
				if( isChildQuery ) {
					if( call.DomainJson.Contains( "[\"parent_id\",\"=\",1]", StringComparison.Ordinal ) ) {
						return new object[]
						{
							new { id = 2, name = "Catalog" },
							new { id = 3, name = "Designed" },
						};
					}
					if( call.DomainJson.Contains( "[\"parent_id\",\"=\",2]", StringComparison.Ordinal ) ) {
						return catalogStillHasChild
							? new object[] { new { id = 20, name = "Fasteners" } }
							: Array.Empty<object>();
					}
					if( call.DomainJson.Contains( "[\"parent_id\",\"=\",3]", StringComparison.Ordinal ) ) {
						return new object[] { new { id = 30, name = "Assemblies" } };
					}
					return Array.Empty<object>();
				}

				if( call.DomainJson.Contains( "[2,3]", StringComparison.Ordinal ) ) {
					return new object[]
					{
						new { id = 20, parent_id = OdooRows.M2O( 2, "Catalog" ) },
						new { id = 30, parent_id = OdooRows.M2O( 3, "Designed" ) },
					};
				}
				if( call.DomainJson.Contains( "[30]", StringComparison.Ordinal ) ) {
					return new object[]
					{
						new { id = 31, parent_id = OdooRows.M2O( 30, "Assemblies" ) },
					};
				}
				return Array.Empty<object>();
			} )
			.Host()
			.WithRootDir( 1, "root" );

		QueryTree query = new();
		DirectoryNode? root = await query.LoadRootLayerAsync();
		Assert.NotNull( root );

		DirectoryNode catalog = root!.FindChild( "Catalog" )!;
		DirectoryNode designed = root.FindChild( "Designed" )!;
		Assert.False( catalog.ChildrenLoaded );
		Assert.True( catalog.HasChildrenHint );
		Assert.True( catalog.HasSubfolders );
		Assert.False( designed.ChildrenLoaded );
		Assert.True( designed.HasChildrenHint );
		Assert.True( designed.HasSubfolders );

		// Expanding Designed realizes Assemblies and carries its own grandchild HasChildrenHint.
		Assert.True( await query.LoadChildrenLayerAsync( designed, @"root\Designed" ) );
		Assert.True( designed.ChildrenLoaded );
		DirectoryNode assemblies = Assert.Single( designed.Children );
		Assert.Equal( "Assemblies", assemblies.Name );
		Assert.False( assemblies.ChildrenLoaded );
		Assert.True( assemblies.HasChildrenHint );
		Assert.True( assemblies.HasSubfolders );

		// Expanding Catalog after its only remote subfolder was removed clears HasSubfolders cleanly.
		catalogStillHasChild = false;
		Assert.True( await query.LoadChildrenLayerAsync( catalog, @"root\Catalog" ) );
		Assert.True( catalog.ChildrenLoaded );
		Assert.Empty( catalog.Children );
		Assert.False( catalog.HasChildrenHint );
		Assert.False( catalog.HasSubfolders );
	}
}