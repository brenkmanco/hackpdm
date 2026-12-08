using System.IO;
using System.Threading;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo.Models;
using HackPDM.FileManager;

namespace HackPDM.Tests.Client;

public sealed class M4_2FileManagerPolicyTests
{
	[Fact]
	public void WorkspaceLayoutPolicy_ClampsAndAppliesDropZones()
	{
		var layout = new WorkspaceLayoutSettings();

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

		var starSaved = new OdooEntryColumnID
		{
			BindingPath = nameof( EntryRow.Name ),
			Column = new OdooEntryColumn { Header = "File Name", AutoSize = true, Width = 0, DisplayIndex = 0 },
		};
		var starSpec = ColumnRules.ResolveColumn( nameof( EntryRow.Name ), starSaved, defaultEntry: null );
		Assert.True( starSpec.AutoSize );
		Assert.Equal( 180, starSpec.MinWidth );

		var map = new Dictionary<string, OdooEntryColumnID?>();
		ColumnRules.SaveColumnState(
			map,
			nameof( EntryRow.Size ),
			"Size",
			fallbackIndex: 2,
			order: 1,
			isStar: false,
			isAbsolute: true,
			widthValue: 112.4,
			actualWidth: 112.4,
			minWidth: null,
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
		var ranges = SelectionRules.ComputeContiguousRanges( [ 1, 2, 3, 7, 10, 11 ] );
		Assert.Equal(
			[ new IndexRange( 1, 3 ), new IndexRange( 7, 1 ), new IndexRange( 10, 2 ) ],
			ranges );

		var oldA = new EntryRow { Name = "a.sldprt" };
		var newA = new EntryRow { Name = "a.sldprt", Size = 42 };
		var keptB = new EntryRow { Name = "b.slddrw" };
		var removedC = new EntryRow { Name = "c.sldasm" };

		var current = new HashSet<EntryRow> { newA, keptB };
		var replacements = new Dictionary<EntryRow, EntryRow?> { [ oldA ] = newA, [ removedC ] = null };
		var restored = SelectionRules.ReconcileSelection( [ oldA, keptB, removedC ], current, replacements );
		Assert.Equal( [ newA, keptB ], restored );

		var toExpand = SelectionRules.FindGroupIndicesToExpand(
			[
				(true, [ newA ]),
				(false, [ keptB ]),
				(false, [ removedC ]),
			],
			new HashSet<EntryRow> { keptB } );
		Assert.Equal( [ 1 ], toExpand );
	}

	[Fact]
	public void FolderBadgePolicy_RateLimitsBurstAndResolvesVisibleCollapsedAncestor()
	{
		long windowStart = 0;
		int count = 0;
		Assert.True( FolderBadgeRules.ShouldShowBadge( 1000, null, LocalChangeKind.Created, ref windowStart, ref count ) );
		// Within BadgeMinIntervalMs (<50ms)
		Assert.False( FolderBadgeRules.ShouldShowBadge( 1020, (1000, LocalChangeKind.Created), LocalChangeKind.Updated, ref windowStart, ref count ) );
		// Same kind within BadgeCooldownMs (<150ms)
		Assert.False( FolderBadgeRules.ShouldShowBadge( 1100, (1000, LocalChangeKind.Created), LocalChangeKind.Created, ref windowStart, ref count ) );
		// Different kind after BadgeMinIntervalMs
		Assert.True( FolderBadgeRules.ShouldShowBadge( 1060, (1000, LocalChangeKind.Created), LocalChangeKind.Updated, ref windowStart, ref count ) );

		var leaf = new DirectoryNode( "Sub", 3 );
		var collapsedMid = new DirectoryNode( "Mid", 2 );
		collapsedMid.Children.Add( leaf );
		var root = new DirectoryNode( "Root", 1 );
		root.Children.Add( collapsedMid );

		var expanded = new HashSet<DirectoryNode> { root };
		var resolved = FolderBadgeRules.ResolveVisibleNode(
			root,
			[ "Mid", "Sub" ],
			n => expanded.Contains( n ),
			n => n.Children,
			n => n.Name );
		Assert.Same( collapsedMid, resolved );
	}

	[Fact]
	public void DirectoryTreePlan_ComputesContinuationsFilterAndNearestAncestor()
	{
		var root = new DirectoryNode( "Root", 1 ) { ExistsLocally = true };
		var alpha = new DirectoryNode( "Alpha", 2 ) { ExistsLocally = true };
		var beta = new DirectoryNode( "Beta", 3 ) { ExistsLocally = false };
		var target = new DirectoryNode( "Bracket", 4 ) { ExistsLocally = true };
		alpha.Children.Add( target );
		root.Children.Add( alpha );
		root.Children.Add( beta );

		var plan = TreeRules.BuildPlan( root, new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { "Root", @"Root\Alpha" } );
		Assert.Equal( PlannedFolderOrigin.Synced, plan.Origin );
		Assert.Equal( 2, plan.Children.Count );
		Assert.False( plan.Children[ 0 ].IsLastSibling );
		Assert.True( plan.Children[ 1 ].IsLastSibling );
		Assert.Equal( PlannedFolderOrigin.RemoteOnly, plan.Children[ 1 ].Origin );
		// Bracket is child of non-last Alpha at depth 1, so AncestorContinuations[0] should be true
		Assert.Equal( [ true ], plan.Children[ 0 ].Children[ 0 ].AncestorContinuations );

		var (filtered, shownCount, totalCount) = TreeRules.FilterAndBuildPlan( root, "Brack" );
		Assert.NotNull( filtered );
		Assert.Equal( 4, totalCount );
		Assert.Equal( 3, shownCount ); // Root -> Alpha -> Bracket
		Assert.Equal( @"Root\Alpha", TreeRules.FindNearestAncestorPath( @"Root\Alpha\MissingChild", plan ) );
	}

	[Fact]
	public void WatcherBatchPolicy_RespectsPlatformPathComparerAndReconcilesDeletes()
	{
		var queue = new Dictionary<string, LocalFileChange>( PwaPaths.PathComparer );
		string filePath = Path.Combine( PwaPaths.Vault, "Asm", "part.sldprt" );
		WatcherRules.MergeQueuedChange( queue, new LocalFileChange( filePath, LocalChangeKind.Created, false ) );
		WatcherRules.MergeQueuedChange( queue, new LocalFileChange( filePath, LocalChangeKind.Deleted, false ) );
		Assert.Empty( queue ); // Create + Delete cancels out

		var index = WatcherRules.BuildNameIndex(
		[
			new EntryRow { Name = "Part.sldprt" },
		] );
		Assert.Equal( OperatingSystem.IsWindows(), index.ContainsKey( "part.sldprt" ) );
		Assert.True( index.ContainsKey( "Part.sldprt" ) );

		// Directory delete classification under lock falls back to nearest surviving ancestor
		string prevVault = HackDefaults.Instance.PwaPathAbsolute;
		try
		{
			string testVault = Path.Combine( Path.GetFullPath( "." ), "m4_2_test_vault" );
			HackDefaults.Instance.PwaPathAbsolute = testVault;

			var root = new DirectoryNode( "root", 1 ) { ExistsLocally = true };
			var sub = new DirectoryNode( "Sub", 0 ) { ExistsLocally = true }; // local-only folder
			root.Children.Add( sub );
			var treeLock = new Lock();
			string deletedDir = Path.Combine( testVault, "Sub" );
			var batch = WatcherRules.ClassifyChanges(
				[ new LocalFileChange( deletedDir, LocalChangeKind.Deleted, IsDirectory: false ) ],
				listed: "root\\Sub",
				activeFolder: "root\\Sub",
				treeSnapshot: root,
				treeLock: treeLock,
				entriesLoading: false,
				directoryExists: _ => false );

			Assert.True( batch.TreeChanged );
			Assert.True( batch.ReloadCurrentEntries );
			Assert.Equal( "root", batch.FallbackSelectedPath );
		}
		finally
		{
			HackDefaults.Instance.PwaPathAbsolute = prevVault;
		}
	}

	[Fact]
	public void EntryListPresentationLogic_PartitionsBucketsSortsAndMatchesSelection()
	{
		var rows = new List<EntryRow>
		{
			new() { Name = "b.sldprt", Status = FileStatus.Lm, Size = 200 },
			new() { Name = "a.sldprt", Status = FileStatus.Lo, Size = 50 },
			new() { Name = "c.sldprt", Status = FileStatus.Nv, Size = 100 },
			new() { Name = "d.sldprt", Status = FileStatus.Ok, Size = 300 },
		};
		var result = new EntryListResult( rows, RemoteCount: 3, LocalOnlyCount: 1, LocalAndRemoteCount: 2 );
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
		Assert.Single( restored );
		Assert.Equal( "b.sldprt", restored[ 0 ].Name );
	}

	[Fact]
	public void FileManagerActionPolicy_EnforcesS3FixesAndCommandEnablement()
	{
		Assert.False( ActionRules.GetLatestDirectoryWithDeleted() ); // S3-16
		Assert.Equal( FileManagerRefresh.All, ActionRules.RefreshScopeForSelectionAction() ); // S3-05
		Assert.Null( ActionRules.BuildOperationOutcomeMessage( wasCancelled: true, hasErrors: false ) ); // S3-07
		Assert.Equal( "Completed!", ActionRules.BuildOperationOutcomeMessage( wasCancelled: false, hasErrors: false ) );

		var emptyPlan = new CheckoutPlan( [ 1 ], [], [] );
		Assert.Null( ActionRules.BuildDependencyPrompt( emptyPlan, checkout: true ) );
		Assert.Null( ActionRules.BuildUncheckoutRevertPrompt( emptyPlan ) );

		var planWithDepsAndEdits = new CheckoutPlan( [ 1 ], [ 2, 3 ], [ "/vault/a.sldprt" ] );
		Assert.Contains( "2 additional dependency", ActionRules.BuildDependencyPrompt( planWithDepsAndEdits, checkout: true )!.Message );
		Assert.Contains( "a.sldprt", ActionRules.BuildUncheckoutRevertPrompt( planWithDepsAndEdits )!.Message );

		var remaining = ActionRules.FindRemainingFiles( [ "/v/a.sldprt", "/v/b.sldprt" ], p => p.EndsWith( "b.sldprt", StringComparison.Ordinal ) );
		Assert.Equal( [ "/v/b.sldprt" ], remaining ); // S3-13

		var checkedOutByOther = new EntryRow { Id = 10, Status = FileStatus.Ok, Checkout = new HpUser { id = 99 } };
		var checkedOutByMe = new EntryRow { Id = 11, Status = FileStatus.Cm, Checkout = new HpUser { id = 5 } };
		var remoteCheckedOut = new EntryRow { Id = 12, Status = FileStatus.Co, Checkout = new HpUser { id = 5 } };
		Assert.False( ActionRules.CanUndoCheckoutSelected( [ checkedOutByOther ], currentUserId: 5 ) );
		Assert.False( ActionRules.CanUndoCheckoutSelected( [ remoteCheckedOut ], currentUserId: 5 ) );
		Assert.True( ActionRules.CanUndoCheckoutSelected( [ checkedOutByMe ], currentUserId: 5 ) );
		Assert.False( ActionRules.CanCommitSelected( [ checkedOutByMe ], isOperationBusy: true ) ); // S3-20 busy lock
	}

	[Fact]
	public void FileManagerActionPolicy_LocksAllMutatingAndOpenActions_WhileAllowingGraphInspection()
	{
		DirectoryRef syncedDir = new( "Asm", 10, @"root\Asm", IsRemoteOnly: false );
		EntryRow availableRemote = new() { Id = 1, LatestId = 100, Name = "a.sldprt", ReprType = EntryReprType.Both, Status = FileStatus.Ok };
		EntryRow checkedOutByMe = new() { Id = 2, LatestId = 101, Name = "b.sldprt", ReprType = EntryReprType.Both, Status = FileStatus.Cm, Checkout = new HpUser { id = 5 } };
		EntryRow[] selection = [ availableRemote, checkedOutByMe ];

		// Idle: all valid actions are enabled.
		Assert.True( ActionRules.CanRunRemoteDirectoryOp( syncedDir, isOperationBusy: false ) );
		Assert.True( ActionRules.CanCommitDirectory( syncedDir, isOperationBusy: false ) );
		Assert.True( ActionRules.CanOpenDirectory( syncedDir, isOperationBusy: false ) );
		Assert.True( ActionRules.CanLocalDeleteDirectory( syncedDir, isOperationBusy: false ) );
		Assert.True( ActionRules.CanGetLatestSelected( selection, isOperationBusy: false ) );
		Assert.True( ActionRules.CanCheckoutSelected( selection, isOperationBusy: false ) );
		Assert.True( ActionRules.CanUndoCheckoutSelected( selection, currentUserId: 5, isOperationBusy: false ) );
		Assert.True( ActionRules.CanCommitSelected( selection, isOperationBusy: false ) );
		Assert.True( ActionRules.CanLogicalDeleteSelected( selection, isOperationBusy: false ) );
		Assert.True( ActionRules.CanPermanentDeleteSelected( selection, isOperationBusy: false ) );
		Assert.True( ActionRules.CanLocalDeleteSelected( selection, isOperationBusy: false ) );
		Assert.True( ActionRules.CanOpenSelected( selection, isOperationBusy: false ) );
		Assert.True( ActionRules.CanOpenSelectedLatestLocal( selection, isOperationBusy: false ) );
		Assert.True( ActionRules.CanOpenSelectedLatestRemote( selection, isOperationBusy: false ) );
		Assert.True( ActionRules.CanOpenSelectedFolders( selection, isOperationBusy: false ) );
		Assert.True( ActionRules.CanUploadPreview( [ availableRemote ], selectedHistoryVersionId: 100, isOperationBusy: false ) );
		Assert.True( ActionRules.CanRunHistoryAction( isOperationBusy: false ) );
		Assert.True( ActionRules.CanResumeSavedDownload( hasResumableDownload: true, isOperationBusy: false ) );
		Assert.True( ActionRules.CanClearSavedDownload( hasResumableDownload: true, isOperationBusy: false ) );
		Assert.True( ActionRules.CanShowInGraph( selection ) );

		// Locked: every PDM mutation, open, preview-latest, upload-preview, history download/move, and resume/clear is disabled.
		Assert.False( ActionRules.CanRunRemoteDirectoryOp( syncedDir, isOperationBusy: true ) );
		Assert.False( ActionRules.CanCommitDirectory( syncedDir, isOperationBusy: true ) );
		Assert.False( ActionRules.CanOpenDirectory( syncedDir, isOperationBusy: true ) );
		Assert.False( ActionRules.CanLocalDeleteDirectory( syncedDir, isOperationBusy: true ) );
		Assert.False( ActionRules.CanGetLatestSelected( selection, isOperationBusy: true ) );
		Assert.False( ActionRules.CanCheckoutSelected( selection, isOperationBusy: true ) );
		Assert.False( ActionRules.CanUndoCheckoutSelected( selection, currentUserId: 5, isOperationBusy: true ) );
		Assert.False( ActionRules.CanCommitSelected( selection, isOperationBusy: true ) );
		Assert.False( ActionRules.CanLogicalDeleteSelected( selection, isOperationBusy: true ) );
		Assert.False( ActionRules.CanPermanentDeleteSelected( selection, isOperationBusy: true ) );
		Assert.False( ActionRules.CanLocalDeleteSelected( selection, isOperationBusy: true ) );
		Assert.False( ActionRules.CanOpenSelected( selection, isOperationBusy: true ) );
		Assert.False( ActionRules.CanOpenSelectedLatestLocal( selection, isOperationBusy: true ) );
		Assert.False( ActionRules.CanOpenSelectedLatestRemote( selection, isOperationBusy: true ) );
		Assert.False( ActionRules.CanOpenSelectedFolders( selection, isOperationBusy: true ) );
		Assert.False( ActionRules.CanUploadPreview( [ availableRemote ], selectedHistoryVersionId: 100, isOperationBusy: true ) );
		Assert.False( ActionRules.CanRunHistoryAction( isOperationBusy: true ) );
		Assert.False( ActionRules.CanResumeSavedDownload( hasResumableDownload: true, isOperationBusy: true ) );
		Assert.False( ActionRules.CanClearSavedDownload( hasResumableDownload: true, isOperationBusy: true ) );

		// Read-only graph inspection remains allowed while locked.
		Assert.True( ActionRules.CanShowInGraph( selection ) );
	}

	[Fact]
	public void WorkspaceLayoutPolicy_SanitizesNonFiniteInputsAndSplitterDeltas()
	{
		double[] nonFiniteValues = [ double.NaN, double.PositiveInfinity, double.NegativeInfinity ];
		foreach( double bad in nonFiniteValues )
		{
			Assert.InRange( LayoutRules.ClampFoldersWidth( bad ), LayoutRules.MinFoldersWidth, LayoutRules.MaxFoldersWidth );
			Assert.InRange( LayoutRules.ClampDetailsHeight( bad ), LayoutRules.MinDetailsHeight, LayoutRules.MaxDetailsHeight );
			Assert.InRange( LayoutRules.ClampDetailsRightWidth( bad ), LayoutRules.MinDetailsRightWidth, LayoutRules.MaxDetailsRightWidth );
			Assert.InRange( LayoutRules.ClampPreviewBottomWidth( bad ), LayoutRules.MinPreviewBottomWidth, LayoutRules.MaxPreviewBottomWidth );
			Assert.InRange( LayoutRules.ClampPreviewRightHeight( bad ), LayoutRules.MinPreviewRightHeight, LayoutRules.MaxPreviewRightHeight );
		}

		var layout = new WorkspaceLayoutSettings();
		double nextFolders = LayoutRules.ApplyFoldersSplitterDelta( layout, 250, double.NaN );
		Assert.True( double.IsFinite( nextFolders ) );
		Assert.Equal( 250, nextFolders );
		Assert.Equal( 250, layout.FoldersPaneWidth );

		layout.FoldersPaneWidth = double.NaN;
		double sanitizedFolders = LayoutRules.ApplyFoldersSplitterDelta( layout, double.NaN, double.PositiveInfinity );
		Assert.True( double.IsFinite( sanitizedFolders ) );
		Assert.Equal( LayoutRules.MinFoldersWidth, layout.FoldersPaneWidth );

		layout.DetailsDock = DetailsDockPosition.Bottom;
		double nextDetailsHeight = LayoutRules.ApplyInspectorSplitterDelta( layout, 240, double.NaN );
		Assert.Equal( 240, nextDetailsHeight );
		Assert.Equal( 240, layout.DetailsPaneHeight );

		layout.DetailsDock = DetailsDockPosition.Right;
		double nextDetailsWidth = LayoutRules.ApplyInspectorSplitterDelta( layout, double.NaN, double.NegativeInfinity );
		Assert.True( double.IsFinite( nextDetailsWidth ) );
		Assert.Equal( layout.DetailsRightWidth, nextDetailsWidth );

		layout.DetailsDock = DetailsDockPosition.Bottom;
		double nextPreviewBottom = LayoutRules.ApplyDetailsPreviewSplitterDelta( layout, 260, double.NaN );
		Assert.Equal( 260, nextPreviewBottom );
		Assert.Equal( 260, layout.PreviewPaneSize );

		layout.DetailsDock = DetailsDockPosition.Right;
		layout.PreviewPaneSize = double.NaN;
		double nextPreviewRight = LayoutRules.ApplyDetailsPreviewSplitterDelta( layout, double.NaN, double.NaN );
		Assert.True( double.IsFinite( nextPreviewRight ) );
		Assert.Equal( LayoutRules.MinPreviewRightHeight, layout.PreviewPaneSize );
	}
}
