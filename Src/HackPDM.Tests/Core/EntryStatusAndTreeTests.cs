namespace HackPDM.Tests.Core;

public class EntryStatusResolverTests
{
	private static readonly DateTime Older = new( 2024, 1, 1 );
	private static readonly DateTime Newer = new( 2025, 1, 1 );

	public static TheoryData<bool?, int?, object?, string?, DateTime?, DateTime?, FileStatus> RemoteCases => new()
	{
		{ true, 7, "abc", "abc", Newer, Older, FileStatus.Dt },
		{ null, null, "abc", "abc", Newer, Older, FileStatus.Dt },
		{ false, 7, "abc", "zzz", Newer, Older, FileStatus.Cm },
		{ false, 8, "abc", "zzz", Newer, Older, FileStatus.Co },
		{ false, null, false, null, null, null, FileStatus.NoVersions },
		{ false, null, "abc", null, Newer, null, FileStatus.Ro },
		{ false, 0, "abc", "abc", Newer, Older, FileStatus.Ok },
		{ false, null, "abc", "old", Newer, Older, FileStatus.Nv },
		{ false, null, "abc", "edited", Older, Newer, FileStatus.Lm },
		{ false, null, 42, "abc", Newer, Older, FileStatus.Unknown },
	};

	[Theory]
	[MemberData( nameof( RemoteCases ) )]
	public void ResolveRemote_HandlesAllStatusRules(
		bool? deleted, int? checkoutUser, object? latestChecksum, string? localChecksum,
		DateTime? remoteDate, DateTime? localModified, FileStatus expected )
		=> Assert.Equal(
			expected,
			EntryStatusResolver.ResolveRemote( deleted, checkoutUser, 7, latestChecksum, localChecksum, remoteDate, localModified ) );

	[Theory]
	[InlineData( false, false, false, false, FileStatus.Lo )]
	[InlineData( false, true, false, false, FileStatus.Ft )]
	[InlineData( true, false, false, false, FileStatus.Ft )]
	[InlineData( true, false, true, false, FileStatus.Lo )]
	[InlineData( true, false, true, true, FileStatus.If )]
	[InlineData( false, true, false, true, FileStatus.Ft )]
	public void LocalOnlyFiles( bool restrict, bool filtered, bool known, bool ignored, FileStatus expected )
		=> Assert.Equal( expected, EntryStatusResolver.ResolveLocal( restrict, filtered, known, ignored ) );
}

public class DirectoryTreeMergerTests
{
	private static DirectoryNode TreeWith( params string[] localPaths )
	{
		DirectoryNode root = new( "root", 1 );
		DirectoryTreeMerger.AddLocalDirectories( root, localPaths );
		return root;
	}

	private static DirectoryNode SampleTree()
		=> TreeWith( @"root\Library", @"root\Projects\Assembly", @"root\Projects\Parts" );

	[Fact]
	public void AddsMissingLocalFoldersUnderTheRightParent()
	{
		DirectoryNode remote = TestKit.Dir( "parts", 2 );
		DirectoryNode root = TestKit.Dir( "root", 1, children: remote );

		DirectoryTreeMerger.AddLocalDirectories( root, [ @"root\parts", @"root\parts\new", @"root\local\deep\er" ] );
		Assert.True( remote.ExistsLocally );
		DirectoryNode added = Assert.Single( remote.Children );
		Assert.Equal( "new", added.Name );
		Assert.False( added.IsRemote );
		Assert.Equal( "er", root.FindChild( "local" )!.FindChild( "deep" )!.FindChild( "er" )!.Name );
	}

	[Fact]
	public void AcceptsForwardSlashPaths()
		=> Assert.NotNull( TreeWith( "root/a/b" ).FindChild( "a" )?.FindChild( "b" ) );

	[Fact]
	public void DoesNotDuplicateExistingFolders()
		=> Assert.Single( Assert.Single( TreeWith( @"root\a", @"root\a", @"root\a\b" ).Children ).Children );

	[Fact]
	public void SortsChildrenCaseInsensitively()
	{
		DirectoryNode root = TreeWith( @"root\b", @"root\A", @"root\c" );
		root.SortRecursive();
		Assert.Equal( [ "A", "b", "c" ], root.Children.Select( c => c.Name ) );
	}

	[Fact]
	public void CountsAllFoldersRecursively() => Assert.Equal( 5, SampleTree().CountRecursive() );

	[Fact]
	public void FilterPreservesAncestorsAndMatchingBranches()
	{
		DirectoryNode root = SampleTree();
		root.SortRecursive();

		DirectoryNode? filtered = root.Filter( "part" );
		Assert.NotNull( filtered );
		Assert.Equal( 3, filtered!.CountRecursive() );
		Assert.Null( filtered.FindChild( "Library" ) );
		DirectoryNode? projects = filtered.FindChild( "Projects" );
		Assert.NotNull( projects );
		Assert.Null( projects!.FindChild( "Assembly" ) );
		Assert.NotNull( projects.FindChild( "Parts" ) );
	}

	[Fact]
	public void FilterIncludesSubtreeWhenParentMatches()
	{
		DirectoryNode? filtered = SampleTree().Filter( "projects" );
		Assert.NotNull( filtered );
		Assert.Equal( 2, filtered!.FindChild( "Projects" )!.Children.Count );
		Assert.Null( filtered.FindChild( "Library" ) );
	}

	[Fact]
	public void FilterReturnsNullWhenNothingMatches()
	{
		DirectoryNode root = SampleTree();
		Assert.Null( root.Filter( "nonexistent" ) );
		Assert.Same( root, root.Filter( "   " ) );
	}

	[Fact]
	public void MergeChildrenLayer_PreservesLoadedSubtrees_UpdatesFlags_AndSortsCaseInsensitively()
	{
		DirectoryNode parts = new( "Parts", 3 ) { ExistsLocally = true, ChildrenLoaded = true };
		DirectoryNode projects = new( "Projects", 2 ) { ExistsLocally = false, ChildrenLoaded = true, HasChildrenHint = true };
		projects.Children.Add( parts );
		DirectoryNode obsolete = new( "Obsolete", 99 );
		DirectoryNode localRemoved = new( "LocalRemoved" ) { ExistsLocally = true };

		DirectoryNode root = new( "root", 1 );
		root.Children.Add( obsolete );
		root.Children.Add( projects );
		root.Children.Add( localRemoved );

		DirectoryNode[] freshLayer =
		[
			new DirectoryNode( "zeta", 5 ) { ExistsLocally = false, HasChildrenHint = false },
			new DirectoryNode( "Projects", 2 ) { ExistsLocally = true, HasChildrenHint = true },
			new DirectoryNode( "Alpha", 4 ) { ExistsLocally = false, HasChildrenHint = true },
		];

		bool changed = root.MergeChildrenLayer( freshLayer );

		Assert.True( changed );
		Assert.True( root.ChildrenLoaded );
		Assert.True( root.HasChildrenHint );
		Assert.Equal( [ "Alpha", "Projects", "zeta" ], root.Children.Select( static c => c.Name ) );

		DirectoryNode? mergedProjects = root.FindChild( "Projects" );
		Assert.Same( projects, mergedProjects );
		Assert.True( mergedProjects!.ExistsLocally );
		Assert.True( mergedProjects.ChildrenLoaded );
		Assert.Same( parts, Assert.Single( mergedProjects.Children ) );

		DirectoryNode alpha = root.FindChild( "Alpha" )!;
		Assert.False( alpha.ChildrenLoaded );
		Assert.True( alpha.HasChildrenHint );
		Assert.True( alpha.HasSubfolders );

		DirectoryNode zeta = root.FindChild( "zeta" )!;
		Assert.False( zeta.HasChildrenHint );
		Assert.False( zeta.HasSubfolders );
	}

	[Fact]
	public void MergeChildrenLayer_PromotesLocalFolderToRemote_PreservingLoadedSubtree()
	{
		DirectoryNode sub = new( "Sub" ) { ExistsLocally = true };
		DirectoryNode localParts = new( "parts" ) { ExistsLocally = true, ChildrenLoaded = true, HasChildrenHint = true };
		localParts.Children.Add( sub );

		DirectoryNode root = new( "root", 1 ) { ChildrenLoaded = true };
		root.Children.Add( localParts );

		DirectoryNode freshRemote = new( "Parts", 12 ) { ExistsLocally = true, HasChildrenHint = true };
		bool changed = root.MergeChildrenLayer( [ freshRemote ] );

		Assert.True( changed );
		DirectoryNode promoted = Assert.Single( root.Children );
		Assert.Equal( "Parts", promoted.Name );
		Assert.Equal( 12, promoted.DirectoryId );
		Assert.True( promoted.ExistsLocally );
		Assert.True( promoted.ChildrenLoaded );
		Assert.True( promoted.HasChildrenHint );
		Assert.Same( sub, Assert.Single( promoted.Children ) );
	}

	[Fact]
	public void MergeChildrenLayer_ReturnsFalse_WhenAlreadyLoadedLayerIsUnchanged()
	{
		DirectoryNode root = new( "root", 1 );
		DirectoryNode[] initial =
		[
			new DirectoryNode( "Alpha", 2 ) { ExistsLocally = true, HasChildrenHint = true },
			new DirectoryNode( "Beta", 3 ) { ExistsLocally = false, HasChildrenHint = false },
		];
		Assert.True( root.MergeChildrenLayer( initial ) );

		DirectoryNode[] identical =
		[
			new DirectoryNode( "Beta", 3 ) { ExistsLocally = false, HasChildrenHint = false },
			new DirectoryNode( "Alpha", 2 ) { ExistsLocally = true, HasChildrenHint = true },
		];
		Assert.False( root.MergeChildrenLayer( identical ) );
	}

	[Fact]
	public void Filter_PreservesChildrenLoadedAndHasChildrenHint()
	{
		DirectoryNode leaf = new( "Bracket", 3 ) { ExistsLocally = true, ChildrenLoaded = false, HasChildrenHint = true };
		DirectoryNode parent = new( "Projects", 2 ) { ExistsLocally = true, ChildrenLoaded = true, HasChildrenHint = true };
		parent.Children.Add( leaf );
		DirectoryNode root = new( "root", 1 ) { ExistsLocally = true, ChildrenLoaded = true, HasChildrenHint = true };
		root.Children.Add( parent );

		DirectoryNode? filtered = root.Filter( "bracket" );
		Assert.NotNull( filtered );
		Assert.True( filtered!.ChildrenLoaded );
		DirectoryNode? filteredLeaf = filtered.FindChild( "Projects" )?.FindChild( "Bracket" );
		Assert.NotNull( filteredLeaf );
		Assert.False( filteredLeaf!.ChildrenLoaded );
		Assert.True( filteredLeaf.HasChildrenHint );
		Assert.True( filteredLeaf.HasSubfolders );
	}

	[Fact]
	public void MarkLocalDeleted_UpdatesHasChildrenHint_ForLocalAndRemoteParents()
	{
		DirectoryNode localParent = new( "LocalParent" ) { ExistsLocally = true, ChildrenLoaded = false, HasChildrenHint = true };
		localParent.Children.Add( new DirectoryNode( "OnlyChild" ) { ExistsLocally = true } );

		DirectoryNode remoteParent = new( "RemoteParent", 10 ) { ExistsLocally = true, ChildrenLoaded = false, HasChildrenHint = true };
		remoteParent.Children.Add( new DirectoryNode( "LocalTemp" ) { ExistsLocally = true } );

		DirectoryNode root = new( "root", 1 ) { ExistsLocally = true, ChildrenLoaded = true, HasChildrenHint = true };
		root.Children.Add( localParent );
		root.Children.Add( remoteParent );

		Assert.True( root.MarkLocalDeleted( [ "LocalParent", "OnlyChild" ] ) );
		Assert.Empty( localParent.Children );
		Assert.False( localParent.HasChildrenHint );
		Assert.False( localParent.HasSubfolders );

		Assert.True( root.MarkLocalDeleted( [ "RemoteParent", "LocalTemp" ] ) );
		Assert.Empty( remoteParent.Children );
		Assert.True( remoteParent.HasChildrenHint );
		Assert.True( remoteParent.HasSubfolders );
	}
}

public class FileManagerStateCacheTests
{
	private static EntryListResult MakeEntries( int rowCount, string prefix = "file" )
	{
		List<EntryRow> rows = new( rowCount );
		for( int i = 0; i < rowCount; i++ ) {
			rows.Add( new EntryRow { Id = i + 1, Name = $"{prefix}_{i}.sldprt" } );
		}
		return new EntryListResult( rows, rowCount, 0, rowCount );
	}

	[Fact]
	public void MultiFolderCache_StoresDistinctFoldersAndIncludeDeletedModes()
	{
		FileManagerState state = new();
		EntryListResult folderAActive = MakeEntries( 2, "a_active" );
		EntryListResult folderAAll = MakeEntries( 3, "a_all" );
		EntryListResult folderB = MakeEntries( 4, "b_active" );

		state.RememberEntries( @"root\Projects\A", includeDeleted: false, folderAActive );
		state.RememberEntries( @"root\Projects\A", includeDeleted: true, folderAAll );
		state.RememberEntries( @"root\Projects\B", includeDeleted: false, folderB );

		Assert.True( state.TryGetEntries( "root/projects/a", includeDeleted: false, out EntryListResult? gotAActive ) );
		Assert.Same( folderAActive, gotAActive );

		Assert.True( state.TryGetEntries( "root / PROJECTS / A", includeDeleted: true, out EntryListResult? gotAAll ) );
		Assert.Same( folderAAll, gotAAll );

		Assert.True( state.TryGetCachedEntries( @"root\Projects\B", includeDeleted: false, out EntryListResult? gotB, out bool bStale ) );
		Assert.Same( folderB, gotB );
		Assert.False( bStale );
	}

	[Fact]
	public void InvalidateEntries_MarksOnlyTargetFolderStale_WithoutEvictingOrAffectingSiblings()
	{
		FileManagerState state = new();
		EntryListResult folderAActive = MakeEntries( 2, "a" );
		EntryListResult folderADeleted = MakeEntries( 3, "a_del" );
		EntryListResult folderB = MakeEntries( 4, "b" );

		state.RememberEntries( @"root\A", includeDeleted: false, folderAActive );
		state.RememberEntries( @"root\A", includeDeleted: true, folderADeleted );
		state.RememberEntries( @"root\B", includeDeleted: false, folderB );

		state.InvalidateEntries( "root/a" );

		Assert.False( state.TryGetEntries( @"root\A", includeDeleted: false, out _ ) );
		Assert.True( state.TryGetCachedEntries( @"root\A", includeDeleted: false, out EntryListResult? cachedAActive, out bool staleAActive ) );
		Assert.Same( folderAActive, cachedAActive );
		Assert.True( staleAActive );

		Assert.True( state.TryGetCachedEntries( @"root\A", includeDeleted: true, out EntryListResult? cachedADeleted, out bool staleADeleted ) );
		Assert.Same( folderADeleted, cachedADeleted );
		Assert.True( staleADeleted );

		Assert.True( state.TryGetEntries( @"root\B", includeDeleted: false, out EntryListResult? gotB ) );
		Assert.Same( folderB, gotB );
		Assert.True( state.TryGetCachedEntries( @"root\B", includeDeleted: false, out EntryListResult? cachedB, out bool staleB ) );
		Assert.Same( folderB, cachedB );
		Assert.False( staleB );
	}

	[Fact]
	public void MarkStaleEntries_MarksAllCachedFoldersStale_PreservingCachedRowsForStaleWhileRevalidate()
	{
		FileManagerState state = new();
		EntryListResult folderA = MakeEntries( 2, "a" );
		EntryListResult folderB = MakeEntries( 3, "b" );

		state.RememberEntries( @"root\A", includeDeleted: false, folderA );
		state.RememberEntries( @"root\B", includeDeleted: false, folderB );
		state.MarkStale( FileManagerRefresh.Entries );

		Assert.False( state.TryGetEntries( @"root\A", includeDeleted: false, out _ ) );
		Assert.False( state.TryGetEntries( @"root\B", includeDeleted: false, out _ ) );

		Assert.True( state.TryGetCachedEntries( @"root\A", includeDeleted: false, out EntryListResult? staleA, out bool isStaleA ) );
		Assert.Same( folderA, staleA );
		Assert.True( isStaleA );

		Assert.True( state.TryGetCachedEntries( @"root\B", includeDeleted: false, out EntryListResult? staleB, out bool isStaleB ) );
		Assert.Same( folderB, staleB );
		Assert.True( isStaleB );

		EntryListResult freshA = MakeEntries( 5, "a_fresh" );
		state.RememberEntries( @"root\A", includeDeleted: false, freshA );

		Assert.True( state.TryGetEntries( @"root\A", includeDeleted: false, out EntryListResult? gotA ) );
		Assert.Same( freshA, gotA );
		Assert.False( state.TryGetEntries( @"root\B", includeDeleted: false, out _ ) );
		Assert.True( state.TryGetCachedEntries( @"root\B", includeDeleted: false, out _, out bool stillStaleB ) );
		Assert.True( stillStaleB );
	}

	[Fact]
	public void LruEviction_RespectsMaxCachedFolders_AndKeepsRecentlyAccessedFolder()
	{
		FileManagerState state = new();
		for( int i = 0; i < FileManagerState.MaxCachedFolders; i++ ) {
			state.RememberEntries( $@"root\Folder_{i:D2}", includeDeleted: false, MakeEntries( 1, $"f{i}" ) );
		}

		// Touch Folder_00 so Folder_01 becomes the least recently used entry.
		Assert.True( state.TryGetCachedEntries( @"root\Folder_00", includeDeleted: false, out _, out bool stale0 ) );
		Assert.False( stale0 );

		state.RememberEntries( @"root\Folder_New", includeDeleted: false, MakeEntries( 1, "new" ) );

		Assert.True( state.TryGetCachedEntries( @"root\Folder_00", includeDeleted: false, out _, out _ ) );
		Assert.False( state.TryGetCachedEntries( @"root\Folder_01", includeDeleted: false, out _, out _ ) );
		Assert.True( state.TryGetCachedEntries( @"root\Folder_New", includeDeleted: false, out _, out _ ) );
	}

	[Fact]
	public void LruEviction_RespectsMaxTotalCachedEntriesBudget()
	{
		FileManagerState state = new();
		// 7 folders x 4000 rows = 28,000 > MaxTotalCachedEntries (25,000), so oldest must be evicted.
		for( int i = 0; i < 7; i++ ) {
			state.RememberEntries( $@"root\Bulk_{i}", includeDeleted: false, MakeEntries( 4000, $"b{i}" ) );
		}

		Assert.False( state.TryGetCachedEntries( @"root\Bulk_0", includeDeleted: false, out _, out _ ) );
		Assert.True( state.TryGetCachedEntries( @"root\Bulk_6", includeDeleted: false, out EntryListResult? newest, out bool stale ) );
		Assert.Equal( 4000, newest!.Rows.Count );
		Assert.False( stale );
	}

	[Fact]
	public void RememberEntries_OversizedFolder_IsNotCached_AndRemovesPreviousSlot()
	{
		FileManagerState state = new();
		state.RememberEntries( @"root\Big", includeDeleted: false, MakeEntries( 5, "small" ) );
		Assert.True( state.TryGetCachedEntries( @"root\Big", includeDeleted: false, out _, out _ ) );

		state.RememberEntries( @"root\Big", includeDeleted: false, MakeEntries( FileManagerState.MaxCachedEntries + 1, "huge" ) );
		Assert.False( state.TryGetCachedEntries( @"root\Big", includeDeleted: false, out _, out _ ) );
	}

	[Fact]
	public void InvalidateTreeLayer_ResetsOnlyTargetNodeChildrenLoaded_WithoutWipingTree()
	{
		DirectoryNode parts = new( "Parts", 3 ) { ChildrenLoaded = true };
		DirectoryNode projects = new( "Projects", 2 ) { ChildrenLoaded = true, HasChildrenHint = true };
		projects.Children.Add( parts );
		DirectoryNode library = new( "Library", 4 ) { ChildrenLoaded = true };
		DirectoryNode root = new( "root", 1 ) { ChildrenLoaded = true, HasChildrenHint = true };
		root.Children.Add( projects );
		root.Children.Add( library );

		FileManagerState state = new();
		state.TreeRefreshed( root );

		state.InvalidateTreeLayer( @"root\Projects" );

		Assert.Same( root, state.Tree );
		Assert.True( root.ChildrenLoaded );
		Assert.False( projects.ChildrenLoaded );
		Assert.True( parts.ChildrenLoaded );
		Assert.True( library.ChildrenLoaded );

		state.InvalidateTreeLayer( "root" );
		Assert.False( root.ChildrenLoaded );
	}

	[Fact]
	public void InvalidateEntries_WithIncludeDescendants_MarksFolderAndDescendantsStaleOnly()
	{
		FileManagerState state = new();
		state.RememberEntries( @"root\Projects", includeDeleted: false, MakeEntries( 1, "p" ) );
		state.RememberEntries( @"root\Projects\Parts", includeDeleted: false, MakeEntries( 2, "parts" ) );
		state.RememberEntries( @"root\Projects\Parts\Sub", includeDeleted: true, MakeEntries( 1, "sub" ) );
		state.RememberEntries( @"root\Projects2", includeDeleted: false, MakeEntries( 1, "p2" ) );

		state.InvalidateEntries( @"root\Projects", includeDescendants: true );

		Assert.True( state.TryGetCachedEntries( @"root\Projects", includeDeleted: false, out _, out bool pStale ) );
		Assert.True( pStale );
		Assert.True( state.TryGetCachedEntries( @"root\Projects\Parts", includeDeleted: false, out _, out bool partsStale ) );
		Assert.True( partsStale );
		Assert.True( state.TryGetCachedEntries( @"root\Projects\Parts\Sub", includeDeleted: true, out _, out bool subStale ) );
		Assert.True( subStale );

		// Sibling sharing a string prefix must remain fresh.
		Assert.True( state.TryGetCachedEntries( @"root\Projects2", includeDeleted: false, out _, out bool p2Stale ) );
		Assert.False( p2Stale );
	}
}