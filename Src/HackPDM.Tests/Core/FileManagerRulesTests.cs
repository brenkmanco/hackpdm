using HackPDM.FileManager;

namespace HackPDM.Tests.Core;

public sealed class FileManagerRulesTests
{
	[Fact]
	public void ColumnRules_MigratesLegacyFullName_ResolvesWidths_AndSavesState()
	{
		Dictionary<string, OdooEntryColumnID?> saved = new()
		{
			[ nameof( EntryRow.FullName ) ] = new OdooEntryColumnID
			{
				BindingPath = nameof( EntryRow.FullName ),
				Column = new OdooEntryColumn { Header = "Full Name", DisplayIndex = 0, AutoSize = true, Width = 240 },
			},
			[ nameof( EntryRow.Name ) ] = new OdooEntryColumnID
			{
				BindingPath = nameof( EntryRow.Name ),
				Column = new OdooEntryColumn { Header = "Name", DisplayIndex = 3, AutoSize = false, Width = 120 },
			},
			[ nameof( EntryRow.Size ) ] = new OdooEntryColumnID
			{
				BindingPath = nameof( EntryRow.Size ),
				Column = new OdooEntryColumn { Header = "Size", DisplayIndex = 1, AutoSize = false, Width = 60 },
			},
		};

		Assert.True( ColumnRules.MigrateLegacyColumns( saved ) );
		Assert.False( ColumnRules.MigrateLegacyColumns( saved ) );
		Assert.False( saved.ContainsKey( nameof( EntryRow.FullName ) ) );
		Assert.True( saved[ nameof( EntryRow.Name ) ]!.Column.AutoSize );
		Assert.Equal( 0, saved[ nameof( EntryRow.Size ) ]!.Column.DisplayIndex );
		Assert.Equal( 1, saved[ nameof( EntryRow.Name ) ]!.Column.DisplayIndex );

		ResolvedColumnSpec sizeSpec = ColumnRules.ResolveColumn( nameof( EntryRow.Size ), saved[ nameof( EntryRow.Size ) ], null );
		Assert.False( sizeSpec.AutoSize );
		Assert.Equal( 90, sizeSpec.Width );

		ResolvedColumnSpec nameSpec = ColumnRules.ResolveColumn( nameof( EntryRow.Name ), saved[ nameof( EntryRow.Name ) ], null );
		Assert.True( nameSpec.AutoSize );
		Assert.Equal( 120, nameSpec.Width );

		OdooEntryColumnID smallAuto = new()
		{
			BindingPath = nameof( EntryRow.Name ),
			Column = new OdooEntryColumn { Header = "Name", DisplayIndex = 0, AutoSize = true, Width = 20 },
		};
		ResolvedColumnSpec fallbackAutoSpec = ColumnRules.ResolveColumn( nameof( EntryRow.Name ), smallAuto, null );
		Assert.True( fallbackAutoSpec.AutoSize );
		Assert.Equal( 180, fallbackAutoSpec.Width );

		ColumnRules.SaveColumnState(
			saved,
			nameof( EntryRow.Checkout ),
			header: "Checkout",
			fallbackIndex: 2,
			order: 4,
			isStar: false,
			isAbsolute: true,
			widthValue: 135.4,
			actualWidth: 100,
			minWidth: null,
			toNormalWidth: static w => w );
		Assert.Equal( 4, saved[ nameof( EntryRow.Checkout ) ]!.Column.DisplayIndex );
		Assert.Equal( 135, saved[ nameof( EntryRow.Checkout ) ]!.Column.Width );
	}

	[Fact]
	public void EntryListRules_SortsPartitionsChangesFormatsLabelsAndTracksReplacements()
	{
		EntryRow lo = new() { Id = 1, Name = "alpha.txt", Size = 1024, Status = FileStatus.Lo };
		EntryRow cm = new() { Id = 2, Name = "beta.txt", Size = 2048, Status = FileStatus.Cm };
		EntryRow ro = new() { Id = 3, Name = "gamma.txt", Size = 512, Status = FileStatus.Ro };
		EntryRow ok = new() { Id = 4, Name = "delta.txt", Size = 256, Status = FileStatus.Ok };
		EntryListResult result = new( [ lo, cm, ro, ok ], RemoteCount: 3, LocalOnlyCount: 1, LocalAndRemoteCount: 2 );

		PreparedEntriesPresentation presentation = EntryListRules.PreparePresentation( result, ( nameof( EntryRow.Name ), true ) );
		Assert.Equal( [ "gamma.txt", "delta.txt", "beta.txt", "alpha.txt" ], presentation.Rows.Select( static r => r.Name ) );
		Assert.Equal( 2, presentation.LocalPending.Count );
		Assert.Single( presentation.RemotePending );
		Assert.Equal( 1, presentation.ModifiedCount );

		EntryLabelsSnapshot labels = EntryListRules.FormatLabels(
			result, presentation.LocalPending.Count, presentation.RemotePending.Count, presentation.ModifiedCount );
		Assert.Equal( "Entries: 4", labels.EntriesLabel );
		Assert.Equal( "Local Only: 1", labels.EntriesLabelLocal );
		Assert.Equal( "Remote Only: 1", labels.EntriesLabelRemote );
		Assert.Equal( "Modified / Checked Out: 1", labels.EntriesLabelModified );
		Assert.Equal( "Changes (3)", labels.ChangesTabHeader );

		Assert.Equal( string.Empty, EntryListRules.FormatSelectionLabel( [] ) );
		Assert.Contains( "alpha.txt", EntryListRules.FormatSelectionLabel( [ lo ] ) );
		Assert.StartsWith( "2 selected", EntryListRules.FormatSelectionLabel( [ lo, cm ] ) );

		EntryRow cmCopy = new() { Id = 2, Name = "beta.txt", Size = 2048, Status = FileStatus.Cm };
		Assert.True( EntryListRules.AreRowsEquivalent( [ cm ], [ cmCopy ] ) );
		Dictionary<EntryRow, EntryRow?> replacements = EntryListRules.BuildRowReplacementMap( [ lo, cm ], [ cmCopy ] );
		Assert.Null( replacements[ lo ] );
		Assert.Same( cmCopy, replacements[ cm ] );
	}

	[Fact]
	public void SafeComparableComparer_HandlesNullsAndMixedTypes()
	{
		SafeComparableComparer cmp = SafeComparableComparer.Instance;
		Assert.Equal( 0, cmp.Compare( null, null ) );
		Assert.True( cmp.Compare( null, "a" ) < 0 );
		Assert.True( cmp.Compare( "a", null ) > 0 );
		Assert.True( cmp.Compare( 1, 2 ) < 0 );
		Assert.Equal( string.CompareOrdinal( "10", "abc" ), cmp.Compare( 10, "abc" ) );
	}

	[Fact]
	public void FolderBadgeRules_RateLimitsAndFindsDeepestExpandedNode()
	{
		long windowStart = 1000;
		int badgesInWindow = 0;

		Assert.True( FolderBadgeRules.ShouldShowBadge( 1000, null, LocalChangeKind.Created, ref windowStart, ref badgesInWindow ) );
		Assert.False( FolderBadgeRules.ShouldShowBadge( 1020, (1000, LocalChangeKind.Updated), LocalChangeKind.Updated, ref windowStart, ref badgesInWindow ) );
		Assert.False( FolderBadgeRules.ShouldShowBadge( 1100, (1000, LocalChangeKind.Created), LocalChangeKind.Created, ref windowStart, ref badgesInWindow ) );
		Assert.True( FolderBadgeRules.ShouldShowBadge( 1100, (1000, LocalChangeKind.Created), LocalChangeKind.Updated, ref windowStart, ref badgesInWindow ) );

		DirectoryNode leaf = new( "Leaf" );
		DirectoryNode sub = new( "Sub" );
		sub.Children.Add( leaf );
		DirectoryNode root = new( "root" );
		root.Children.Add( sub );

		HashSet<DirectoryNode> expanded = [ root ];
		DirectoryNode? resolved = FolderBadgeRules.ResolveVisibleNode(
			root,
			[ "sub", "leaf" ],
			n => expanded.Contains( n ),
			static n => n.Children,
			static n => n.Name );
		Assert.Same( sub, resolved );

		expanded.Add( sub );
		DirectoryNode? resolvedExpanded = FolderBadgeRules.ResolveVisibleNode(
			root,
			[ "sub", "leaf" ],
			n => expanded.Contains( n ),
			static n => n.Children,
			static n => n.Name );
		Assert.Same( leaf, resolvedExpanded );
	}

	[Fact]
	public void LayoutRules_ClampsAppliesDeltasAndHandlesDropZones()
	{
		Assert.Equal( LayoutRules.MinFoldersWidth, LayoutRules.ClampFoldersWidth( double.NaN ) );
		Assert.Equal( LayoutRules.MaxDetailsHeight, LayoutRules.ClampDetailsHeight( 9999 ) );

		WorkspaceLayoutSettings layout = new()
		{
			FoldersDock = FolderDockSide.Left,
			DetailsDock = DetailsDockPosition.Bottom,
			PreviewPlacement = PreviewDockPlacement.AfterDetails,
		};

		Assert.Equal( 300, LayoutRules.ApplyFoldersSplitterDelta( layout, 250, 50 ) );
		Assert.True( LayoutRules.ApplyPaneDrop( layout, "Folders", nameof( FolderDockSide.Right ) ) );
		Assert.Equal( FolderDockSide.Right, layout.FoldersDock );
		Assert.Equal( 250, LayoutRules.ApplyFoldersSplitterDelta( layout, 300, 50 ) );

		Assert.Equal( 260, LayoutRules.ApplyInspectorSplitterDelta( layout, 200, -60 ) );
		Assert.True( LayoutRules.ApplyPaneDrop( layout, "Details", nameof( DetailsDockPosition.Right ) ) );
		Assert.Equal( DetailsDockPosition.Right, layout.DetailsDock );

		Assert.Equal( 230, LayoutRules.ApplyDetailsPreviewSplitterDelta( layout, 200, -30 ) );
		Assert.True( LayoutRules.ApplyPaneDrop( layout, "Preview", "SwapPreview" ) );
		Assert.Equal( PreviewDockPlacement.BeforeDetails, layout.PreviewPlacement );
		Assert.False( LayoutRules.ApplyPaneDrop( layout, "Unknown", "Zone" ) );
	}

	[Fact]
	public void SelectionRules_ComputesRangesReconcilesAndFindsCollapsedGroups()
	{
		List<IndexRange> ranges = SelectionRules.ComputeContiguousRanges( [ 1, 2, 3, 5, 8, 9 ] );
		Assert.Equal( [ new IndexRange( 1, 3 ), new IndexRange( 5, 1 ), new IndexRange( 8, 2 ) ], ranges );
		Assert.Empty( SelectionRules.ComputeContiguousRanges( [] ) );

		EntryRow a1 = new() { Id = 1, Name = "a" };
		EntryRow b1 = new() { Id = 2, Name = "b" };
		EntryRow a2 = new() { Id = 1, Name = "a" };
		List<EntryRow> reconciled = SelectionRules.ReconcileSelection(
			[ a1, b1 ],
			new HashSet<EntryRow> { a2 },
			new Dictionary<EntryRow, EntryRow?> { [ a1 ] = a2, [ b1 ] = null } );
		Assert.Equal( [ a2 ], reconciled );

		List<int> expandIndices = SelectionRules.FindGroupIndicesToExpand(
			[ (true, [ a2 ]), (false, [ b1 ]), (false, [ a2 ]) ],
			new HashSet<EntryRow> { a2 } );
		Assert.Equal( [ 2 ], expandIndices );
	}

	[Fact]
	public void TreeRules_BuildsPlansFiltersAndFindsNearestAncestor()
	{
		DirectoryNode root = new( "root", 1 ) { ExistsLocally = true, ChildrenLoaded = true };
		DirectoryNode cad = new( "CAD", 2 ) { ExistsLocally = true, ChildrenLoaded = true };
		DirectoryNode parts = new( "Parts", 0 ) { ExistsLocally = true, ChildrenLoaded = true };
		DirectoryNode drawings = new( "Drawings", 3 ) { ExistsLocally = false, ChildrenLoaded = false, HasChildrenHint = true };
		cad.Children.Add( parts );
		root.Children.Add( cad );
		root.Children.Add( drawings );

		TreePlanNode plan = TreeRules.BuildPlan( root, new HashSet<string> { "root", @"root\CAD" } );
		Assert.Equal( PlannedFolderOrigin.Synced, plan.Origin );
		Assert.True( plan.IsExpanded );
		Assert.Equal( 2, plan.Children.Count );
		Assert.Equal( PlannedFolderOrigin.LocalOnly, plan.Children[ 0 ].Children[ 0 ].Origin );
		Assert.Equal( PlannedFolderOrigin.RemoteOnly, plan.Children[ 1 ].Origin );
		Assert.True( plan.Children[ 1 ].HasSubfolders );
		Assert.False( plan.Children[ 1 ].IsExpanded );

		(TreePlanNode? filtered, int shown, int total) = TreeRules.FilterAndBuildPlan( root, "parts" );
		Assert.NotNull( filtered );
		Assert.Equal( 3, shown );
		Assert.Equal( 4, total );
		Assert.Equal( @"root\CAD\Parts", TreeRules.FindNearestAncestorPath( @"root\CAD\Parts\Missing", plan ) );
		Assert.Null( TreeRules.TryBuildPlan( root, token: TestKit.Canceled ) );
	}

	[Fact]
	public void ActionRules_BuildsPromptsAndChecksRemainingFiles()
	{
		CheckoutPlan plan = new(
			SelectedEntryIds: [ 1 ],
			DependencyEntryIds: [ 2, 3 ],
			ModifiedLocalPaths: [ @"C:\vault\a.sldprt", @"C:\vault\b.sldasm" ] );

		PromptSpec? depPrompt = ActionRules.BuildDependencyPrompt( plan, checkout: true );
		Assert.NotNull( depPrompt );
		Assert.Contains( "2 additional dependency", depPrompt.Message );

		PromptSpec? revertPrompt = ActionRules.BuildUncheckoutRevertPrompt( plan );
		Assert.NotNull( revertPrompt );
		Assert.Contains( "a.sldprt", revertPrompt.Message );

		Assert.Equal( "Completed!", ActionRules.BuildOperationOutcomeMessage( false, false ) );
		Assert.Null( ActionRules.BuildOperationOutcomeMessage( true, false ) );
		Assert.NotNull( ActionRules.BuildPermanentDeleteErrorMessage( false, false ) );
		Assert.Equal( [ @"C:\keep.txt" ], ActionRules.FindRemainingFiles( [ @"C:\keep.txt", @"C:\gone.txt", "" ], p => p == @"C:\keep.txt" ) );
	}
}

[Collection( SharedStateCollection.Name )]
public sealed class FileManagerWatcherRulesTests
{
	[Fact]
	public void WatcherRules_MergesAndClassifiesHerePendingElsewhereAndTreeUpdates()
	{
		using PwaScope scope = new( create: true );
		Dictionary<string, LocalFileChange> queue = new( PwaPaths.PathComparer );
		string filePath = Path.Combine( scope.Absolute, "Sub", "part.txt" );
		WatcherRules.MergeQueuedChange( queue, new LocalFileChange( filePath, LocalChangeKind.Created ) );
		WatcherRules.MergeQueuedChange( queue, new LocalFileChange( filePath, LocalChangeKind.Deleted ) );
		Assert.Empty( queue );

		WatcherRules.MergeQueuedChange( queue, new LocalFileChange( filePath, LocalChangeKind.Created ) );
		WatcherRules.MergeQueuedChange( queue, new LocalFileChange( filePath, LocalChangeKind.Updated ) );
		Assert.Equal( LocalChangeKind.Created, queue[ filePath ].Kind );

		DirectoryNode tree = new( "root", 1 ) { ExistsLocally = true, ChildrenLoaded = true };
		tree.Children.Add( new DirectoryNode( "Active", 0 ) { ExistsLocally = true, ChildrenLoaded = true } );

		string newDir = Path.Combine( scope.Absolute, "NewDir" );
		string activeDeletedDir = Path.Combine( scope.Absolute, "Active" );
		string hereFile = Path.Combine( scope.Absolute, "Listed", "a.txt" );
		string pendingFile = Path.Combine( scope.Absolute, "Active", "b.txt" );
		string elsewhereFile = Path.Combine( scope.Absolute, "Other", "c.txt" );

		ClassifiedWatcherBatch batch = WatcherRules.ClassifyChanges(
			[
				new LocalFileChange( newDir, LocalChangeKind.Created, IsDirectory: true ),
				new LocalFileChange( activeDeletedDir, LocalChangeKind.Deleted, IsDirectory: true ),
				new LocalFileChange( hereFile, LocalChangeKind.Updated ),
				new LocalFileChange( pendingFile, LocalChangeKind.Created ),
				new LocalFileChange( elsewhereFile, LocalChangeKind.Created ),
			],
			listed: @"root\Listed",
			activeFolder: @"root\Active",
			treeSnapshot: tree,
			treeLock: new Lock(),
			entriesLoading: true,
			directoryExists: p => string.Equals( p, newDir, StringComparison.OrdinalIgnoreCase ) );

		Assert.Single( batch.Here );
		Assert.Single( batch.Pending );
		Assert.True( batch.Elsewhere.ContainsKey( @"root\Other" ) );
		Assert.True( batch.TreeChanged );
		Assert.True( batch.ReloadCurrentEntries );
		Assert.Equal( "root", batch.FallbackSelectedPath );
	}
}