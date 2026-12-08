using HackPDM.FileManager;
using HackPDM.Tests.Characterization;

namespace HackPDM.Tests.Client;

public sealed class M4_2FileManagerPolicyTests
{
	[Fact]
	public void WorkspaceLayoutPolicy_ClampsAndAppliesDropZones()
	{
		WorkspaceLayoutSettings layout = new();

		Assert.Equal( LayoutRules.MinFoldersWidth, LayoutRules.ApplyFoldersSplitterDelta( layout, 200, -500 ) );
		Assert.Equal( LayoutRules.MaxFoldersWidth, LayoutRules.ApplyFoldersSplitterDelta( layout, 200, 900 ) );

		layout.DetailsDock = DetailsDockPosition.Bottom;
		Assert.Equal( LayoutRules.MaxDetailsHeight, LayoutRules.ApplyInspectorSplitterDelta( layout, 240, -500 ) );

		layout.DetailsDock = DetailsDockPosition.Right;
		Assert.Equal( LayoutRules.MinDetailsRightWidth, LayoutRules.ApplyInspectorSplitterDelta( layout, 300, 500 ) );

		Assert.True( LayoutRules.ApplyPaneDrop( layout, "Folders", nameof( FolderDockSide.Right ) ) );
		Assert.Equal( FolderDockSide.Right, layout.FoldersDock );

		Assert.True( LayoutRules.ApplyPaneDrop( layout, "Details", nameof( DetailsDockPosition.Bottom ) ) );
		Assert.Equal( DetailsDockPosition.Bottom, layout.DetailsDock );

		var beforePlacement = layout.PreviewPlacement;
		Assert.True( LayoutRules.ApplyPaneDrop( layout, "Preview", "SwapPreview" ) );
		Assert.NotEqual( beforePlacement, layout.PreviewPlacement );
		Assert.False( LayoutRules.ApplyPaneDrop( layout, "Unknown", "Left" ) );
	}

	[Fact]
	public void EntryColumnLayoutPolicy_ResolvesDateWidthAndSavesStarAndFixedColumns()
	{
		var dateSpec = ColumnRules.ResolveColumn( nameof( EntryRow.RemoteDate ), savedEntry: null, defaultEntry: null );
		Assert.False( dateSpec.AutoSize );
		Assert.Equal( 155, dateSpec.Width );

		OdooEntryColumnID starSaved = new()
		{
			BindingPath = nameof( EntryRow.Name ),
			Column = new OdooEntryColumn { Header = "File Name", AutoSize = true, Width = 0, DisplayIndex = 0 },
		};
		var starSpec = ColumnRules.ResolveColumn( nameof( EntryRow.Name ), starSaved, defaultEntry: null );
		Assert.True( starSpec.AutoSize );
		Assert.Equal( 180, starSpec.MinWidth );

		Dictionary<string, OdooEntryColumnID?> map = new();
		ColumnRules.SaveColumnState(
			map, nameof( EntryRow.Size ), "Size",
			fallbackIndex: 2, order: 1, isStar: false, isAbsolute: true,
			widthValue: 112.4, actualWidth: 112.4, minWidth: null,
			toNormalWidth: w => w * 0.5 );

		Assert.True( map.TryGetValue( nameof( EntryRow.Size ), out var saved ) );
		Assert.NotNull( saved );
		Assert.Equal( 1, saved!.Column.DisplayIndex );
		Assert.False( saved.Column.AutoSize );
		Assert.Equal( 56, saved.Column.Width );
	}

	[Fact]
	public void SelectionRangePlanner_ComputesContiguousRangesAndReconciles()
	{
		Assert.Equal(
			[ new IndexRange( 1, 3 ), new IndexRange( 7, 1 ), new IndexRange( 10, 2 ) ],
			SelectionRules.ComputeContiguousRanges( [ 1, 2, 3, 7, 10, 11 ] ) );

		EntryRow oldA = new() { Name = "a.sldprt" };
		EntryRow newA = new() { Name = "a.sldprt", Size = 42 };
		EntryRow keptB = new() { Name = "b.slddrw" };
		EntryRow removedC = new() { Name = "c.sldasm" };

		HashSet<EntryRow> current = [ newA, keptB ];
		Dictionary<EntryRow, EntryRow?> replacements = new() { [ oldA ] = newA, [ removedC ] = null };
		Assert.Equal( [ newA, keptB ], SelectionRules.ReconcileSelection( [ oldA, keptB, removedC ], current, replacements ) );

		var toExpand = SelectionRules.FindGroupIndicesToExpand(
			[ (true, [ newA ]), (false, [ keptB ]), (false, [ removedC ]) ],
			new HashSet<EntryRow> { keptB } );
		Assert.Equal( [ 1 ], toExpand );
	}

	[Fact]
	public void FolderBadgePolicy_RateLimitsBurstAndResolvesVisibleCollapsedAncestor()
	{
		long windowStart = 0;
		int count = 0;
		Assert.True( FolderBadgeRules.ShouldShowBadge( 1000, null, LocalChangeKind.Created, ref windowStart, ref count ) );
		Assert.False( FolderBadgeRules.ShouldShowBadge( 1020, (1000, LocalChangeKind.Created), LocalChangeKind.Updated, ref windowStart, ref count ) );
		Assert.False( FolderBadgeRules.ShouldShowBadge( 1100, (1000, LocalChangeKind.Created), LocalChangeKind.Created, ref windowStart, ref count ) );
		Assert.True( FolderBadgeRules.ShouldShowBadge( 1060, (1000, LocalChangeKind.Created), LocalChangeKind.Updated, ref windowStart, ref count ) );

		DirectoryNode leaf = new( "Sub", 3 );
		DirectoryNode collapsedMid = new( "Mid", 2 );
		collapsedMid.Children.Add( leaf );
		DirectoryNode root = new( "Root", 1 );
		root.Children.Add( collapsedMid );

		HashSet<DirectoryNode> expanded = [ root ];
		var resolved = FolderBadgeRules.ResolveVisibleNode(
			root, [ "Mid", "Sub" ],
			expanded.Contains, n => n.Children, n => n.Name );
		Assert.Same( collapsedMid, resolved );
	}

	[Fact]
	public void DirectoryTreePlan_ComputesContinuationsFilterAndNearestAncestor()
	{
		DirectoryNode root = new( "Root", 1 ) { ExistsLocally = true };
		DirectoryNode alpha = new( "Alpha", 2 ) { ExistsLocally = true };
		DirectoryNode beta = new( "Beta", 3 ) { ExistsLocally = false };
		DirectoryNode target = new( "Bracket", 4 ) { ExistsLocally = true };
		alpha.Children.Add( target );
		root.Children.Add( alpha );
		root.Children.Add( beta );

		var plan = TreeRules.BuildPlan( root, new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { "Root", @"Root\Alpha" } );
		Assert.Equal( PlannedFolderOrigin.Synced, plan.Origin );
		Assert.Equal( 2, plan.Children.Count );
		Assert.False( plan.Children[ 0 ].IsLastSibling );
		Assert.True( plan.Children[ 1 ].IsLastSibling );
		Assert.Equal( PlannedFolderOrigin.RemoteOnly, plan.Children[ 1 ].Origin );
		Assert.Equal( [ true ], plan.Children[ 0 ].Children[ 0 ].AncestorContinuations );

		var (filtered, shownCount, totalCount) = TreeRules.FilterAndBuildPlan( root, "Brack" );
		Assert.NotNull( filtered );
		Assert.Equal( 4, totalCount );
		Assert.Equal( 3, shownCount );
		Assert.Equal( @"Root\Alpha", TreeRules.FindNearestAncestorPath( @"Root\Alpha\MissingChild", plan ) );
	}

	[Fact]
	public void WatcherBatchPolicy_RespectsPlatformPathComparerAndReconcilesDeletes()
	{
		Dictionary<string, LocalFileChange> queue = new( PwaPaths.PathComparer );
		string filePath = Path.Combine( PwaPaths.Vault, "Asm", "part.sldprt" );
		WatcherRules.MergeQueuedChange( queue, new LocalFileChange( filePath, LocalChangeKind.Created, false ) );
		WatcherRules.MergeQueuedChange( queue, new LocalFileChange( filePath, LocalChangeKind.Deleted, false ) );
		Assert.Empty( queue );

		var index = WatcherRules.BuildNameIndex( [ new EntryRow { Name = "Part.sldprt" } ] );
		Assert.Equal( OperatingSystem.IsWindows(), index.ContainsKey( "part.sldprt" ) );
		Assert.True( index.ContainsKey( "Part.sldprt" ) );

		using PwaScope pwa = new( create: false );
		DirectoryNode root = new( "root", 1 ) { ExistsLocally = true };
		root.Children.Add( new DirectoryNode( "Sub", 0 ) { ExistsLocally = true } );

		var batch = WatcherRules.ClassifyChanges(
			[ new LocalFileChange( Path.Combine( pwa.Absolute, "Sub" ), LocalChangeKind.Deleted, IsDirectory: false ) ],
			listed: @"root\Sub",
			activeFolder: @"root\Sub",
			treeSnapshot: root,
			treeLock: new Lock(),
			entriesLoading: false,
			directoryExists: _ => false );

		Assert.True( batch.TreeChanged );
		Assert.True( batch.ReloadCurrentEntries );
		Assert.Equal( "root", batch.FallbackSelectedPath );
	}

	[Fact]
	public void EntryListPresentationLogic_PartitionsBucketsSortsAndMatchesSelection()
	{
		List<EntryRow> rows =
		[
			new() { Name = "b.sldprt", Status = FileStatus.Lm, Size = 200 },
			new() { Name = "a.sldprt", Status = FileStatus.Lo, Size = 50 },
			new() { Name = "c.sldprt", Status = FileStatus.Nv, Size = 100 },
			new() { Name = "d.sldprt", Status = FileStatus.Ok, Size = 300 },
		];
		EntryListResult result = new( rows, RemoteCount: 3, LocalOnlyCount: 1, LocalAndRemoteCount: 2 );
		var prepared = EntryListRules.PreparePresentation( result, ( nameof( EntryRow.Name ), Descending: false ) );

		Assert.Equal( [ "a.sldprt", "b.sldprt", "c.sldprt", "d.sldprt" ], prepared.Rows.Select( r => r.Name ) );
		Assert.Equal( 2, prepared.LocalPending.Count );
		Assert.Single( prepared.RemotePending );
		Assert.Equal( 1, prepared.ModifiedCount );

		var labels = EntryListRules.FormatLabels( result, prepared.LocalPending.Count, prepared.RemotePending.Count, prepared.ModifiedCount );
		Assert.Equal( "Entries: 4", labels.EntriesLabel );
		Assert.Equal( "Local Only: 1", labels.EntriesLabelLocal );
		Assert.Equal( "Remote Only: 1", labels.EntriesLabelRemote );
		Assert.Equal( "Modified / Checked Out: 1", labels.EntriesLabelModified );
		Assert.Equal( "Changes (3)", labels.ChangesTabHeader );

		var restored = EntryListRules.MatchSelectionToRestore( [ "b.sldprt" ], @"Root\Asm", @"root\asm", prepared.Rows );
		Assert.Equal( "b.sldprt", Assert.Single( restored ).Name );
	}

	[Fact]
	public void FileManagerActionPolicy_EnforcesS3FixesAndCommandEnablement()
	{
		Assert.False( ActionRules.GetLatestDirectoryWithDeleted() );
		Assert.Equal( FileManagerRefresh.All, ActionRules.RefreshScopeForSelectionAction() );
		Assert.Null( ActionRules.BuildOperationOutcomeMessage( wasCancelled: true, hasErrors: false ) );
		Assert.Equal( "Completed!", ActionRules.BuildOperationOutcomeMessage( wasCancelled: false, hasErrors: false ) );

		CheckoutPlan emptyPlan = new( [ 1 ], [], [] );
		Assert.Null( ActionRules.BuildDependencyPrompt( emptyPlan, checkout: true ) );
		Assert.Null( ActionRules.BuildUncheckoutRevertPrompt( emptyPlan ) );

		CheckoutPlan planWithDepsAndEdits = new( [ 1 ], [ 2, 3 ], [ "/vault/a.sldprt" ] );
		Assert.Contains( "2 additional dependency", ActionRules.BuildDependencyPrompt( planWithDepsAndEdits, checkout: true )!.Message );
		Assert.Contains( "a.sldprt", ActionRules.BuildUncheckoutRevertPrompt( planWithDepsAndEdits )!.Message );

		var remaining = ActionRules.FindRemainingFiles( [ "/v/a.sldprt", "/v/b.sldprt" ], p => p.EndsWith( "b.sldprt", StringComparison.Ordinal ) );
		Assert.Equal( [ "/v/b.sldprt" ], remaining );

		EntryRow checkedOutByOther = new() { Id = 10, Status = FileStatus.Ok, Checkout = new HpUser { id = 99 } };
		EntryRow checkedOutByMe = new() { Id = 11, Status = FileStatus.Cm, Checkout = new HpUser { id = 5 } };
		EntryRow remoteCheckedOut = new() { Id = 12, Status = FileStatus.Co, Checkout = new HpUser { id = 5 } };
		Assert.False( ActionRules.CanUndoCheckoutSelected( [ checkedOutByOther ], currentUserId: 5 ) );
		Assert.False( ActionRules.CanUndoCheckoutSelected( [ remoteCheckedOut ], currentUserId: 5 ) );
		Assert.True( ActionRules.CanUndoCheckoutSelected( [ checkedOutByMe ], currentUserId: 5 ) );
		Assert.False( ActionRules.CanCommitSelected( [ checkedOutByMe ], isOperationBusy: true ) );
	}

	[Fact]
	public void FileManagerActionPolicy_LocksAllMutatingAndOpenActions_WhileAllowingGraphInspection()
	{
		DirectoryRef syncedDir = new( "Asm", 10, @"root\Asm", IsRemoteOnly: false );
		EntryRow availableRemote = new()
		{
			Id = 1, LatestId = 100, Name = "a.sldprt", ReprType = EntryReprType.Both, Status = FileStatus.Ok,
		};
		EntryRow checkedOutByMe = new()
		{
			Id = 2, LatestId = 101, Name = "b.sldprt", ReprType = EntryReprType.Both,
			Status = FileStatus.Cm, Checkout = new HpUser { id = 5 },
		};
		EntryRow[] selection = [ availableRemote, checkedOutByMe ];

		Func<bool, bool>[] busyGatedActions =
		[
			busy => ActionRules.CanRunRemoteDirectoryOp( syncedDir, isOperationBusy: busy ),
			busy => ActionRules.CanCommitDirectory( syncedDir, isOperationBusy: busy ),
			busy => ActionRules.CanOpenDirectory( syncedDir, isOperationBusy: busy ),
			busy => ActionRules.CanLocalDeleteDirectory( syncedDir, isOperationBusy: busy ),
			busy => ActionRules.CanGetLatestSelected( selection, isOperationBusy: busy ),
			busy => ActionRules.CanCheckoutSelected( selection, isOperationBusy: busy ),
			busy => ActionRules.CanUndoCheckoutSelected( selection, currentUserId: 5, isOperationBusy: busy ),
			busy => ActionRules.CanCommitSelected( selection, isOperationBusy: busy ),
			busy => ActionRules.CanLogicalDeleteSelected( selection, isOperationBusy: busy ),
			busy => ActionRules.CanPermanentDeleteSelected( selection, isOperationBusy: busy ),
			busy => ActionRules.CanLocalDeleteSelected( selection, isOperationBusy: busy ),
			busy => ActionRules.CanOpenSelected( selection, isOperationBusy: busy ),
			busy => ActionRules.CanOpenSelectedLatestLocal( selection, isOperationBusy: busy ),
			busy => ActionRules.CanOpenSelectedLatestRemote( selection, isOperationBusy: busy ),
			busy => ActionRules.CanOpenSelectedFolders( selection, isOperationBusy: busy ),
			busy => ActionRules.CanUploadPreview( [ availableRemote ], selectedHistoryVersionId: 100, isOperationBusy: busy ),
			busy => ActionRules.CanRunHistoryAction( isOperationBusy: busy ),
			busy => ActionRules.CanResumeSavedDownload( hasResumableDownload: true, isOperationBusy: busy ),
			busy => ActionRules.CanClearSavedDownload( hasResumableDownload: true, isOperationBusy: busy ),
		];

		foreach( Func<bool, bool> check in busyGatedActions )
		{
			Assert.True( check( false ) );
			Assert.False( check( true ) );
		}

		// Read-only graph inspection remains allowed regardless of operation lock.
		Assert.True( ActionRules.CanShowInGraph( selection ) );
	}

	[Fact]
	public void WorkspaceLayoutPolicy_SanitizesNonFiniteInputsAndSplitterDeltas()
	{
		foreach( double bad in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity } )
		{
			Assert.InRange( LayoutRules.ClampFoldersWidth( bad ), LayoutRules.MinFoldersWidth, LayoutRules.MaxFoldersWidth );
			Assert.InRange( LayoutRules.ClampDetailsHeight( bad ), LayoutRules.MinDetailsHeight, LayoutRules.MaxDetailsHeight );
			Assert.InRange( LayoutRules.ClampDetailsRightWidth( bad ), LayoutRules.MinDetailsRightWidth, LayoutRules.MaxDetailsRightWidth );
			Assert.InRange( LayoutRules.ClampPreviewBottomWidth( bad ), LayoutRules.MinPreviewBottomWidth, LayoutRules.MaxPreviewBottomWidth );
			Assert.InRange( LayoutRules.ClampPreviewRightHeight( bad ), LayoutRules.MinPreviewRightHeight, LayoutRules.MaxPreviewRightHeight );
		}

		WorkspaceLayoutSettings layout = new();
		double nextFolders = LayoutRules.ApplyFoldersSplitterDelta( layout, 250, double.NaN );
		Assert.True( double.IsFinite( nextFolders ) );
		Assert.Equal( 250, nextFolders );
		Assert.Equal( 250, layout.FoldersPaneWidth );

		layout.FoldersPaneWidth = double.NaN;
		Assert.True( double.IsFinite( LayoutRules.ApplyFoldersSplitterDelta( layout, double.NaN, double.PositiveInfinity ) ) );
		Assert.Equal( LayoutRules.MinFoldersWidth, layout.FoldersPaneWidth );

		layout.DetailsDock = DetailsDockPosition.Bottom;
		Assert.Equal( 240, LayoutRules.ApplyInspectorSplitterDelta( layout, 240, double.NaN ) );
		Assert.Equal( 240, layout.DetailsPaneHeight );

		layout.DetailsDock = DetailsDockPosition.Right;
		double nextDetailsWidth = LayoutRules.ApplyInspectorSplitterDelta( layout, double.NaN, double.NegativeInfinity );
		Assert.True( double.IsFinite( nextDetailsWidth ) );
		Assert.Equal( layout.DetailsRightWidth, nextDetailsWidth );

		layout.DetailsDock = DetailsDockPosition.Bottom;
		Assert.Equal( 260, LayoutRules.ApplyDetailsPreviewSplitterDelta( layout, 260, double.NaN ) );
		Assert.Equal( 260, layout.PreviewPaneSize );

		layout.DetailsDock = DetailsDockPosition.Right;
		layout.PreviewPaneSize = double.NaN;
		Assert.True( double.IsFinite( LayoutRules.ApplyDetailsPreviewSplitterDelta( layout, double.NaN, double.NaN ) ) );
		Assert.Equal( LayoutRules.MinPreviewRightHeight, layout.PreviewPaneSize );
	}
}
