using HackPDM.Core.Graph;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.Tests.Core;

public sealed class EntryActionRulesTests
{
	private static EntryRow MakeRow(
		FileStatus status,
		int? id = null,
		EntryReprType? repr = null,
		int? checkoutUserId = null,
		int? latestId = null )
	{
		return new EntryRow {
			Id = id,
			Name = $"{status}.sldprt",
			Status = status,
			ReprType = repr,
			Checkout = checkoutUserId is int uid ? new HpUser { id = uid, name = $"User{uid}" } : null,
			LatestId = latestId,
		};
	}

	public sealed record StatusExpectation(
		EntryRow Row,
		bool Open,
		bool LatestRemote,
		bool LatestLocal,
		bool OpenFolder,
		bool Download,
		bool Checkout,
		bool UndoCheckout,
		bool Commit,
		bool LocalDelete,
		bool LogicalDelete,
		bool PermanentDelete,
		bool ShowInGraph,
		bool UploadPreview );

	public static TheoryData<StatusExpectation> AllStatusMatrix => new()
	{
		new( MakeRow( FileStatus.Lo, id: null, repr: EntryReprType.Local ),
			Open: true, LatestRemote: false, LatestLocal: true, OpenFolder: true,
			Download: false, Checkout: false, UndoCheckout: false, Commit: true,
			LocalDelete: true, LogicalDelete: false, PermanentDelete: false, ShowInGraph: false, UploadPreview: false ),
		new( MakeRow( FileStatus.If, id: null, repr: EntryReprType.Local ),
			Open: true, LatestRemote: false, LatestLocal: true, OpenFolder: true,
			Download: false, Checkout: false, UndoCheckout: false, Commit: false,
			LocalDelete: true, LogicalDelete: false, PermanentDelete: false, ShowInGraph: false, UploadPreview: false ),
		new( MakeRow( FileStatus.Ft, id: null, repr: EntryReprType.Local ),
			Open: true, LatestRemote: false, LatestLocal: true, OpenFolder: true,
			Download: false, Checkout: false, UndoCheckout: false, Commit: false,
			LocalDelete: true, LogicalDelete: false, PermanentDelete: false, ShowInGraph: false, UploadPreview: false ),
		new( MakeRow( FileStatus.Ro, id: 10, repr: EntryReprType.Remote, latestId: 100 ),
			Open: true, LatestRemote: true, LatestLocal: false, OpenFolder: false,
			Download: true, Checkout: true, UndoCheckout: false, Commit: false,
			LocalDelete: false, LogicalDelete: true, PermanentDelete: true, ShowInGraph: true, UploadPreview: true ),
		new( MakeRow( FileStatus.Ok, id: 11, repr: EntryReprType.Both, latestId: 101 ),
			Open: true, LatestRemote: true, LatestLocal: true, OpenFolder: true,
			Download: true, Checkout: true, UndoCheckout: false, Commit: false,
			LocalDelete: true, LogicalDelete: true, PermanentDelete: true, ShowInGraph: true, UploadPreview: true ),
		new( MakeRow( FileStatus.Nv, id: 12, repr: EntryReprType.Both, latestId: 102 ),
			Open: true, LatestRemote: true, LatestLocal: true, OpenFolder: true,
			Download: true, Checkout: true, UndoCheckout: false, Commit: false,
			LocalDelete: true, LogicalDelete: true, PermanentDelete: true, ShowInGraph: true, UploadPreview: true ),
		new( MakeRow( FileStatus.Lm, id: 13, repr: EntryReprType.Both, latestId: 103 ),
			Open: true, LatestRemote: true, LatestLocal: true, OpenFolder: true,
			Download: true, Checkout: true, UndoCheckout: false, Commit: false,
			LocalDelete: true, LogicalDelete: true, PermanentDelete: true, ShowInGraph: true, UploadPreview: true ),
		new( MakeRow( FileStatus.Cm, id: 14, repr: EntryReprType.Both, checkoutUserId: 7, latestId: 104 ),
			Open: true, LatestRemote: true, LatestLocal: true, OpenFolder: true,
			Download: true, Checkout: false, UndoCheckout: true, Commit: true,
			LocalDelete: true, LogicalDelete: true, PermanentDelete: true, ShowInGraph: true, UploadPreview: true ),
		new( MakeRow( FileStatus.Cm, id: 15, repr: EntryReprType.Remote, checkoutUserId: 7, latestId: 105 ),
			Open: false, LatestRemote: true, LatestLocal: false, OpenFolder: false,
			Download: true, Checkout: false, UndoCheckout: true, Commit: false,
			LocalDelete: false, LogicalDelete: true, PermanentDelete: true, ShowInGraph: true, UploadPreview: true ),
		new( MakeRow( FileStatus.Co, id: 16, repr: EntryReprType.Both, checkoutUserId: 8, latestId: 106 ),
			Open: true, LatestRemote: true, LatestLocal: true, OpenFolder: true,
			Download: true, Checkout: false, UndoCheckout: false, Commit: false,
			LocalDelete: true, LogicalDelete: true, PermanentDelete: true, ShowInGraph: true, UploadPreview: true ),
		new( MakeRow( FileStatus.Co, id: 17, repr: EntryReprType.Remote, checkoutUserId: 8, latestId: 107 ),
			Open: false, LatestRemote: true, LatestLocal: false, OpenFolder: false,
			Download: true, Checkout: false, UndoCheckout: false, Commit: false,
			LocalDelete: false, LogicalDelete: true, PermanentDelete: true, ShowInGraph: true, UploadPreview: true ),
		new( MakeRow( FileStatus.Dt, id: 18, repr: EntryReprType.Remote, latestId: 108 ),
			Open: false, LatestRemote: false, LatestLocal: false, OpenFolder: false,
			Download: false, Checkout: false, UndoCheckout: false, Commit: false,
			LocalDelete: false, LogicalDelete: false, PermanentDelete: true, ShowInGraph: true, UploadPreview: false ),
		new( MakeRow( FileStatus.Dt, id: 19, repr: EntryReprType.Both, latestId: 109 ),
			Open: false, LatestRemote: false, LatestLocal: false, OpenFolder: true,
			Download: false, Checkout: false, UndoCheckout: false, Commit: false,
			LocalDelete: true, LogicalDelete: false, PermanentDelete: true, ShowInGraph: true, UploadPreview: false ),
		new( MakeRow( FileStatus.Ds, id: 20, repr: EntryReprType.Remote, latestId: 110 ),
			Open: false, LatestRemote: false, LatestLocal: false, OpenFolder: false,
			Download: false, Checkout: false, UndoCheckout: false, Commit: false,
			LocalDelete: false, LogicalDelete: false, PermanentDelete: false, ShowInGraph: false, UploadPreview: false ),
		new( MakeRow( FileStatus.Ds, id: 21, repr: EntryReprType.Both, latestId: 111 ),
			Open: false, LatestRemote: false, LatestLocal: false, OpenFolder: false,
			Download: false, Checkout: false, UndoCheckout: false, Commit: false,
			LocalDelete: false, LogicalDelete: false, PermanentDelete: false, ShowInGraph: false, UploadPreview: false ),
		new( MakeRow( FileStatus.NoVersions, id: 22, repr: EntryReprType.Remote, latestId: null ),
			Open: false, LatestRemote: false, LatestLocal: false, OpenFolder: false,
			Download: false, Checkout: false, UndoCheckout: false, Commit: false,
			LocalDelete: false, LogicalDelete: true, PermanentDelete: true, ShowInGraph: false, UploadPreview: false ),
		new( MakeRow( FileStatus.NoVersions, id: 23, repr: EntryReprType.Both, latestId: null ),
			Open: false, LatestRemote: false, LatestLocal: false, OpenFolder: true,
			Download: false, Checkout: false, UndoCheckout: false, Commit: false,
			LocalDelete: true, LogicalDelete: true, PermanentDelete: true, ShowInGraph: false, UploadPreview: false ),
		new( MakeRow( FileStatus.Unknown, id: 24, repr: EntryReprType.Remote, latestId: 112 ),
			Open: false, LatestRemote: false, LatestLocal: false, OpenFolder: false,
			Download: true, Checkout: true, UndoCheckout: false, Commit: false,
			LocalDelete: false, LogicalDelete: true, PermanentDelete: true, ShowInGraph: true, UploadPreview: true ),
		new( MakeRow( FileStatus.Unknown, id: 25, repr: EntryReprType.Both, latestId: null ),
			Open: false, LatestRemote: false, LatestLocal: false, OpenFolder: true,
			Download: true, Checkout: false, UndoCheckout: false, Commit: false,
			LocalDelete: true, LogicalDelete: true, PermanentDelete: true, ShowInGraph: true, UploadPreview: false ),
	};

	[Theory]
	[MemberData( nameof( AllStatusMatrix ) )]
	public void EntryActions_MatchAuthoritativeStatusMatrix( StatusExpectation expected )
	{
		const int currentUserId = 7;
		EntryRow[] selected = [ expected.Row ];

		Assert.Equal( expected.Open, EntryActionRules.CanOpen( selected ) );
		Assert.Equal( expected.LatestRemote, EntryActionRules.CanOpenLatestRemote( selected ) );
		Assert.Equal( expected.LatestLocal, EntryActionRules.CanOpenLatestLocal( selected ) );
		Assert.Equal( expected.OpenFolder, EntryActionRules.CanOpenContainingFolders( selected ) );
		Assert.Equal( expected.LatestRemote || expected.LatestLocal || expected.OpenFolder, EntryActionRules.CanOpenOptionsSubmenu( selected ) );
		Assert.Equal( expected.Download, EntryActionRules.CanGetLatest( selected ) );
		Assert.Equal( expected.Checkout, EntryActionRules.CanCheckout( selected ) );
		Assert.Equal( expected.UndoCheckout, EntryActionRules.CanUndoCheckout( selected, currentUserId ) );
		Assert.Equal( expected.Commit, EntryActionRules.CanCommit( selected, currentUserId ) );
		Assert.Equal( expected.LocalDelete, EntryActionRules.CanLocalDelete( selected ) );
		Assert.Equal( expected.LogicalDelete, EntryActionRules.CanLogicalDelete( selected ) );
		Assert.Equal( expected.PermanentDelete, EntryActionRules.CanPermanentDelete( selected ) );
		Assert.Equal( expected.LocalDelete || expected.LogicalDelete || expected.PermanentDelete, EntryActionRules.CanDeleteOptionsSubmenu( selected ) );
		Assert.Equal( expected.ShowInGraph, EntryActionRules.CanShowInGraph( selected ) );
		Assert.Equal( expected.UploadPreview, EntryActionRules.CanUploadPreview( selected ) );
	}

	[Fact]
	public void EveryFileStatusEnumValue_IsExplicitlyHandled()
	{
		FileStatus[] all = Enum.GetValues<FileStatus>();
		Assert.Equal( 13, all.Length );

		foreach( FileStatus status in all ) {
			EntryRow row = MakeRow( status, id: status is FileStatus.Lo or FileStatus.If or FileStatus.Ft ? null : 1 );
			_ = EntryActionRules.CanOpen( [ row ] );
			_ = EntryActionRules.CanGetLatest( [ row ] );
			_ = EntryActionRules.CanCheckout( [ row ] );
			_ = EntryActionRules.CanUndoCheckout( [ row ], currentUserId: 1 );
			_ = EntryActionRules.CanCommit( [ row ], currentUserId: 1 );
			_ = EntryActionRules.CanLocalDelete( [ row ] );
			_ = EntryActionRules.CanLogicalDelete( [ row ] );
			_ = EntryActionRules.CanPermanentDelete( [ row ] );
			_ = EntryActionRules.CanShowInGraph( [ row ] );
		}
	}

	[Fact]
	public void UndoCheckoutAndCommit_RespectCheckoutOwnership()
	{
		EntryRow checkedOutToMe = MakeRow( FileStatus.Cm, id: 30, repr: EntryReprType.Both, checkoutUserId: 7, latestId: 200 );
		EntryRow checkedOutToOther = MakeRow( FileStatus.Co, id: 31, repr: EntryReprType.Both, checkoutUserId: 9, latestId: 201 );

		Assert.True( EntryActionRules.CanUndoCheckout( [ checkedOutToMe ], currentUserId: 7 ) );
		Assert.False( EntryActionRules.CanUndoCheckout( [ checkedOutToMe ], currentUserId: 99 ) );
		Assert.True( EntryActionRules.CanUndoCheckout( [ checkedOutToMe ], currentUserId: null ) );
		Assert.False( EntryActionRules.CanUndoCheckout( [ checkedOutToOther ], currentUserId: 9 ) );

		Assert.True( EntryActionRules.CanCommit( [ checkedOutToMe ], currentUserId: 7 ) );
		Assert.False( EntryActionRules.CanCommit( [ checkedOutToMe ], currentUserId: 99 ) );
		Assert.False( EntryActionRules.CanCommit( [ checkedOutToOther ], currentUserId: 9 ) );
	}

	[Fact]
	public void MixedMultiSelection_EnablesIfAnySelectedRowIsEligible_AndDisablesUploadPreview()
	{
		EntryRow localOnly = MakeRow( FileStatus.Lo, id: null, repr: EntryReprType.Local );
		EntryRow destroyed = MakeRow( FileStatus.Ds, id: 40, repr: EntryReprType.Remote );
		EntryRow remoteOnly = MakeRow( FileStatus.Ro, id: 41, repr: EntryReprType.Remote, latestId: 300 );
		EntryRow deletedRemote = MakeRow( FileStatus.Dt, id: 42, repr: EntryReprType.Remote, latestId: 301 );
		EntryRow mine = MakeRow( FileStatus.Cm, id: 43, repr: EntryReprType.Both, checkoutUserId: 7, latestId: 302 );

		EntryRow[] mixed = [ destroyed, localOnly, remoteOnly, deletedRemote ];

		Assert.True( EntryActionRules.CanOpen( mixed ) );
		Assert.True( EntryActionRules.CanOpenLatestRemote( mixed ) );
		Assert.True( EntryActionRules.CanOpenLatestLocal( mixed ) );
		Assert.True( EntryActionRules.CanOpenContainingFolders( mixed ) );
		Assert.True( EntryActionRules.CanOpenOptionsSubmenu( mixed ) );
		Assert.True( EntryActionRules.CanGetLatest( mixed ) );
		Assert.True( EntryActionRules.CanCheckout( mixed ) );
		Assert.False( EntryActionRules.CanUndoCheckout( mixed, currentUserId: 7 ) );
		Assert.True( EntryActionRules.CanUndoCheckout( [ .. mixed, mine ], currentUserId: 7 ) );
		Assert.True( EntryActionRules.CanCommit( mixed, currentUserId: 7 ) );
		Assert.True( EntryActionRules.CanLocalDelete( mixed ) );
		Assert.True( EntryActionRules.CanLogicalDelete( mixed ) );
		Assert.True( EntryActionRules.CanPermanentDelete( mixed ) );
		Assert.True( EntryActionRules.CanDeleteOptionsSubmenu( mixed ) );
		Assert.True( EntryActionRules.CanShowInGraph( mixed ) );
		Assert.False( EntryActionRules.CanUploadPreview( mixed ) );
		Assert.False( EntryActionRules.CanUploadPreview( [ remoteOnly, mine ], selectedHistoryVersionId: 500 ) );
		Assert.False( EntryActionRules.CanOpenOptionsSubmenu( [ destroyed, deletedRemote ] ) );
		Assert.False( EntryActionRules.CanDeleteOptionsSubmenu( [ destroyed ] ) );
		Assert.False( EntryActionRules.CanOpen( Array.Empty<EntryRow>() ) );
	}

	[Fact]
	public void UploadPreview_SupportsHistoryVersionFallbackOnlyForValidSingleEntry()
	{
		EntryRow noVersions = MakeRow( FileStatus.NoVersions, id: 50, repr: EntryReprType.Remote, latestId: null );
		EntryRow deleted = MakeRow( FileStatus.Dt, id: 51, repr: EntryReprType.Remote, latestId: 400 );
		EntryRow localOnly = MakeRow( FileStatus.Lo, id: null, repr: EntryReprType.Local );

		Assert.False( EntryActionRules.CanUploadPreview( [ noVersions ] ) );
		Assert.True( EntryActionRules.CanUploadPreview( [ noVersions ], selectedHistoryVersionId: 12 ) );
		Assert.False( EntryActionRules.CanUploadPreview( [ deleted ], selectedHistoryVersionId: 12 ) );
		Assert.False( EntryActionRules.CanUploadPreview( [ localOnly ], selectedHistoryVersionId: 12 ) );
	}

	[Fact]
	public void BusyLock_DisablesAllEntryDirectoryHistorySearchAndGraphActions()
	{
		EntryRow[] entries = [ MakeRow( FileStatus.Cm, id: 60, repr: EntryReprType.Both, checkoutUserId: 7, latestId: 500 ) ];
		DirectoryRef syncedDir = new( "Parts", 5, @"root\Parts", IsRemoteOnly: false );
		HistoryRow history = new() { Version = 42 };
		SearchRow[] searchRows = [ new SearchRow { Id = 60, Name = "Part.sldprt", Directory = @"root\Parts" } ];
		GraphNode node = new( 60, "Part.sldprt", "sldprt", 100, "CAD", 500, Deleted: false, CheckedOut: false, @"root\Parts\Part.sldprt" );

		Assert.False( EntryActionRules.CanOpen( entries, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanOpenLatestRemote( entries, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanOpenLatestLocal( entries, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanOpenContainingFolders( entries, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanOpenOptionsSubmenu( entries, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanGetLatest( entries, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanCheckout( [ MakeRow( FileStatus.Ro, id: 61, repr: EntryReprType.Remote, latestId: 501 ) ], isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanUndoCheckout( entries, currentUserId: 7, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanCommit( entries, currentUserId: 7, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanLocalDelete( entries, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanLogicalDelete( entries, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanPermanentDelete( entries, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanDeleteOptionsSubmenu( entries, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanShowInGraph( entries, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanUploadPreview( entries, selectedHistoryVersionId: 500, isOperationBusy: true ) );

		Assert.False( EntryActionRules.CanRunRemoteDirectoryOp( syncedDir, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanRunLocalDirectoryOp( syncedDir, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanDeleteDirectorySubmenu( syncedDir, isOperationBusy: true ) );

		Assert.False( EntryActionRules.CanRunHistoryAction( history, isOperationBusy: true ) );

		Assert.False( EntryActionRules.CanLocateSearchResult( searchRows, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanSearchCheckout( searchRows, resultsAreLocalOnly: false, resultsAreDeletedRemotely: false, resultsAreCheckedOutMe: false, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanSearchCheckoutSubmenu( searchRows, resultsAreLocalOnly: false, resultsAreDeletedRemotely: false, resultsAreCheckedOutMe: false, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanSearchUndoCheckout( searchRows, resultsAreLocalOnly: false, resultsAreDeletedRemotely: false, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanSearchOpen( searchRows, resultsAreDeletedRemotely: false, isOperationBusy: true ) );

		Assert.False( EntryActionRules.CanLocateGraphNode( node, isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanFocusGraphNode( node, currentRoots: [ 99 ], isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanShowPathsToGraphNode( node, currentPathTargets: [], isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanShowPathsToGraphSelection( [ 60, 61 ], currentPathTargets: [], isOperationBusy: true ) );
		Assert.False( EntryActionRules.CanShowFullGraph( isPathFocused: true, isOperationBusy: true ) );
	}

	[Fact]
	public void DirectoryStates_GateRemoteLocalAndDeleteSubmenu()
	{
		DirectoryRef localOnly = new( "LocalFolder", 0, @"root\LocalFolder", IsRemoteOnly: false );
		DirectoryRef remoteOnly = new( "RemoteFolder", 12, @"root\RemoteFolder", IsRemoteOnly: true );
		DirectoryRef synced = new( "SyncedFolder", 13, @"root\SyncedFolder", IsRemoteOnly: false );

		Assert.False( EntryActionRules.CanRunRemoteDirectoryOp( null ) );
		Assert.False( EntryActionRules.CanRunLocalDirectoryOp( null ) );
		Assert.False( EntryActionRules.CanDeleteDirectorySubmenu( null ) );

		Assert.False( EntryActionRules.CanRunRemoteDirectoryOp( localOnly ) );
		Assert.True( EntryActionRules.CanRunLocalDirectoryOp( localOnly ) );
		Assert.True( EntryActionRules.CanDeleteDirectorySubmenu( localOnly ) );

		Assert.True( EntryActionRules.CanRunRemoteDirectoryOp( remoteOnly ) );
		Assert.False( EntryActionRules.CanRunLocalDirectoryOp( remoteOnly ) );
		Assert.True( EntryActionRules.CanDeleteDirectorySubmenu( remoteOnly ) );

		Assert.True( EntryActionRules.CanRunRemoteDirectoryOp( synced ) );
		Assert.True( EntryActionRules.CanRunLocalDirectoryOp( synced ) );
		Assert.True( EntryActionRules.CanDeleteDirectorySubmenu( synced ) );
	}

	[Fact]
	public void HistoryRows_RequirePositiveVersion()
	{
		Assert.False( EntryActionRules.CanRunHistoryAction( null ) );
		Assert.False( EntryActionRules.CanRunHistoryAction( new HistoryRow { Version = 0 } ) );
		Assert.False( EntryActionRules.CanRunHistoryAction( new HistoryRow { Version = -1 } ) );
		Assert.True( EntryActionRules.CanRunHistoryAction( new HistoryRow { Version = 1 } ) );
	}

	[Fact]
	public void SearchRules_HandleRemoteLocalDeletedCheckedOutAndMixedRows()
	{
		SearchRow remote = new() { Id = 10, Name = "A.sldprt", Directory = @"root\A" };
		SearchRow local = new() { Id = null, Name = "B.sldprt", Directory = @"C:\Vault\B" };
		SearchRow localEmptyDir = new() { Id = null, Name = "C.sldprt", Directory = "" };

		Assert.False( EntryActionRules.CanLocateSearchResult( Array.Empty<SearchRow>() ) );
		Assert.True( EntryActionRules.CanLocateSearchResult( [ remote ] ) );
		Assert.False( EntryActionRules.CanLocateSearchResult( [ remote, local ] ) );

		// Normal remote search
		Assert.True( EntryActionRules.CanSearchCheckout( [ remote ], resultsAreLocalOnly: false, resultsAreDeletedRemotely: false, resultsAreCheckedOutMe: false ) );
		Assert.True( EntryActionRules.CanSearchCheckoutSubmenu( [ remote ], resultsAreLocalOnly: false, resultsAreDeletedRemotely: false, resultsAreCheckedOutMe: false ) );
		Assert.True( EntryActionRules.CanSearchUndoCheckout( [ remote ], resultsAreLocalOnly: false, resultsAreDeletedRemotely: false ) );
		Assert.True( EntryActionRules.CanSearchOpen( [ remote ], resultsAreDeletedRemotely: false ) );

		// CheckedOutMe disables Checkout submenu, keeps UndoCheckout & Open enabled
		Assert.False( EntryActionRules.CanSearchCheckout( [ remote ], resultsAreLocalOnly: false, resultsAreDeletedRemotely: false, resultsAreCheckedOutMe: true ) );
		Assert.False( EntryActionRules.CanSearchCheckoutSubmenu( [ remote ], resultsAreLocalOnly: false, resultsAreDeletedRemotely: false, resultsAreCheckedOutMe: true ) );
		Assert.True( EntryActionRules.CanSearchUndoCheckout( [ remote ], resultsAreLocalOnly: false, resultsAreDeletedRemotely: false ) );

		// DeletedRemotely disables Checkout, UndoCheckout, and remote Open
		Assert.False( EntryActionRules.CanSearchCheckout( [ remote ], resultsAreLocalOnly: false, resultsAreDeletedRemotely: true, resultsAreCheckedOutMe: false ) );
		Assert.False( EntryActionRules.CanSearchUndoCheckout( [ remote ], resultsAreLocalOnly: false, resultsAreDeletedRemotely: true ) );
		Assert.False( EntryActionRules.CanSearchOpen( [ remote ], resultsAreDeletedRemotely: true ) );

		// Local-only disables Checkout & UndoCheckout, enables Open when directory is present
		Assert.False( EntryActionRules.CanSearchCheckout( [ local ], resultsAreLocalOnly: true, resultsAreDeletedRemotely: false, resultsAreCheckedOutMe: false ) );
		Assert.False( EntryActionRules.CanSearchUndoCheckout( [ local ], resultsAreLocalOnly: true, resultsAreDeletedRemotely: false ) );
		Assert.True( EntryActionRules.CanSearchOpen( [ local ], resultsAreDeletedRemotely: false ) );
		Assert.False( EntryActionRules.CanSearchOpen( [ localEmptyDir ], resultsAreDeletedRemotely: false ) );

		// Mixed remote + local
		Assert.True( EntryActionRules.CanSearchCheckout( [ local, remote ], resultsAreLocalOnly: false, resultsAreDeletedRemotely: false, resultsAreCheckedOutMe: false ) );
	}

	[Fact]
	public void GraphNodeRules_RespectDeletedPathAndFocusState()
	{
		GraphNode activeNode = new( 5, "Asm.sldasm", "sldasm", 200, "CAD", 50, Deleted: false, CheckedOut: false, @"root\Asm.sldasm" );
		GraphNode deletedNode = activeNode with { Deleted = true };
		GraphNode rootPathNode = activeNode with { Path = "Asm.sldasm" };

		Assert.True( EntryActionRules.CanLocateGraphNode( activeNode ) );
		Assert.False( EntryActionRules.CanLocateGraphNode( deletedNode ) );
		Assert.False( EntryActionRules.CanLocateGraphNode( rootPathNode ) );
		Assert.False( EntryActionRules.CanLocateGraphNode( null ) );

		Assert.True( EntryActionRules.CanFocusGraphNode( activeNode, currentRoots: [ 6 ] ) );
		Assert.False( EntryActionRules.CanFocusGraphNode( activeNode, currentRoots: [ 5 ] ) );
		Assert.True( EntryActionRules.CanFocusGraphNode( activeNode, currentRoots: [ 5, 6 ] ) );

		Assert.True( EntryActionRules.CanShowPathsToGraphNode( activeNode, currentPathTargets: [] ) );
		Assert.False( EntryActionRules.CanShowPathsToGraphNode( activeNode, currentPathTargets: [ 5 ] ) );
		Assert.True( EntryActionRules.CanShowPathsToGraphSelection( [ 5, 6 ], currentPathTargets: [ 5 ] ) );
		Assert.False( EntryActionRules.CanShowPathsToGraphSelection( [ 5, 6 ], currentPathTargets: [ 6, 5 ] ) );
		Assert.True( EntryActionRules.CanShowFullGraph( isPathFocused: true ) );
		Assert.False( EntryActionRules.CanShowFullGraph( isPathFocused: false ) );
	}
}