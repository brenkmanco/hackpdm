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

	[Fact]
	public void AddsMissingLocalFoldersUnderTheRightParent()
	{
		DirectoryNode root = new( "root", 1 );
		DirectoryNode remote = new( "parts", 2 );
		root.Children.Add( remote );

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
	{
		DirectoryNode root = TreeWith( @"root\a", @"root\a", @"root\a\b" );
		Assert.Single( Assert.Single( root.Children ).Children );
	}

	[Fact]
	public void SortsChildrenCaseInsensitively()
	{
		DirectoryNode root = TreeWith( @"root\b", @"root\A", @"root\c" );
		root.SortRecursive();
		Assert.Equal( [ "A", "b", "c" ], root.Children.Select( c => c.Name ) );
	}

	[Fact]
	public void CountsAllFoldersRecursively()
		=> Assert.Equal( 5, TreeWith( @"root\Library", @"root\Projects\Assembly", @"root\Projects\Parts" ).CountRecursive() );

	[Fact]
	public void FilterPreservesAncestorsAndMatchingBranches()
	{
		DirectoryNode root = TreeWith( @"root\Library", @"root\Projects\Assembly", @"root\Projects\Parts" );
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
		DirectoryNode root = TreeWith( @"root\Library", @"root\Projects\Assembly", @"root\Projects\Parts" );
		DirectoryNode? filtered = root.Filter( "projects" );
		Assert.NotNull( filtered );
		Assert.Equal( 2, filtered!.FindChild( "Projects" )!.Children.Count );
		Assert.Null( filtered.FindChild( "Library" ) );
	}

	[Fact]
	public void FilterReturnsNullWhenNothingMatches()
	{
		DirectoryNode root = TreeWith( @"root\Library", @"root\Projects\Parts" );
		Assert.Null( root.Filter( "nonexistent" ) );
		Assert.Same( root, root.Filter( "   " ) );
	}
}
