using HackPDM.Core.Graph;
using HackPDM.Core.Services;

namespace HackPDM.Core.Pdm;

/// <summary>
/// Pure stateless action-eligibility rules for entries, directories, history versions,
/// search results, and dependency graph nodes across all <see cref="FileStatus"/> values and lock states.
/// </summary>
public static class EntryActionRules
{
	private static readonly char[] PathSeparators = [ '\\', '/' ];

	public static bool HasLocalCopy( EntryRow entry )
	{
		ArgumentNullException.ThrowIfNull( entry );
		if( entry.Status is FileStatus.Ro or FileStatus.Ds ) {
			return false;
		}
		if( entry.ReprType is { } repr ) {
			return repr is EntryReprType.Local or EntryReprType.Both;
		}
		return entry.Status is FileStatus.Lo or FileStatus.If or FileStatus.Ft or FileStatus.Ok or FileStatus.Nv or FileStatus.Lm;
	}

	public static bool IsOpenEligible( EntryRow entry )
	{
		ArgumentNullException.ThrowIfNull( entry );
		return entry.Status switch {
			FileStatus.Lo or FileStatus.If or FileStatus.Ft => HasLocalCopy( entry ),
			FileStatus.Ok or FileStatus.Lm or FileStatus.Cm or FileStatus.Co => HasLocalCopy( entry ),
			FileStatus.Ro or FileStatus.Nv => entry.Id is > 0,
			_ => false,
		};
	}

	public static bool IsOpenLatestRemoteEligible( EntryRow entry )
	{
		ArgumentNullException.ThrowIfNull( entry );
		return entry.Id is > 0
			&& entry.Status is FileStatus.Ro or FileStatus.Ok or FileStatus.Nv or FileStatus.Lm or FileStatus.Cm or FileStatus.Co;
	}

	public static bool IsOpenLatestLocalEligible( EntryRow entry )
	{
		ArgumentNullException.ThrowIfNull( entry );
		return entry.Status is FileStatus.Lo or FileStatus.If or FileStatus.Ft or FileStatus.Ok or FileStatus.Nv or FileStatus.Lm or FileStatus.Cm or FileStatus.Co
			&& HasLocalCopy( entry );
	}

	public static bool IsOpenContainingFolderEligible( EntryRow entry )
	{
		ArgumentNullException.ThrowIfNull( entry );
		return entry.Status != FileStatus.Ds && HasLocalCopy( entry );
	}

	public static bool IsDownloadEligible( EntryRow entry )
	{
		ArgumentNullException.ThrowIfNull( entry );
		return entry.Id is > 0
			&& entry.Status is FileStatus.Ro or FileStatus.Ok or FileStatus.Nv or FileStatus.Lm or FileStatus.Cm or FileStatus.Co or FileStatus.Unknown;
	}

	public static bool IsCheckoutEligible( EntryRow entry )
	{
		ArgumentNullException.ThrowIfNull( entry );
		if( entry.Id is not > 0 || entry.Checkout is not null ) {
			return false;
		}
		return entry.Status is FileStatus.Ro or FileStatus.Ok or FileStatus.Nv or FileStatus.Lm
			|| ( entry.Status == FileStatus.Unknown && entry.LatestId is > 0 );
	}

	public static bool IsUndoCheckoutEligible( EntryRow entry, int? currentUserId = null )
	{
		ArgumentNullException.ThrowIfNull( entry );
		return entry.Id is > 0
			&& entry.Status == FileStatus.Cm
			&& IsOwnedByUser( entry.Checkout?.id, currentUserId );
	}

	public static bool IsCommitEligible( EntryRow entry, int? currentUserId = null )
	{
		ArgumentNullException.ThrowIfNull( entry );
		return entry.Status switch {
			FileStatus.Lo => HasLocalCopy( entry ),
			FileStatus.Cm => entry.Id is > 0 && HasLocalCopy( entry ) && IsOwnedByUser( entry.Checkout?.id, currentUserId ),
			_ => false,
		};
	}

	public static bool IsLocalDeleteEligible( EntryRow entry )
	{
		ArgumentNullException.ThrowIfNull( entry );
		return entry.Status != FileStatus.Ds && HasLocalCopy( entry );
	}

	public static bool IsLogicalDeleteEligible( EntryRow entry )
	{
		ArgumentNullException.ThrowIfNull( entry );
		return entry.Id is > 0
			&& entry.Status is not ( FileStatus.Lo or FileStatus.If or FileStatus.Ft or FileStatus.Dt or FileStatus.Ds );
	}

	public static bool IsPermanentDeleteEligible( EntryRow entry )
	{
		ArgumentNullException.ThrowIfNull( entry );
		return entry.Id is > 0
			&& entry.Status is not ( FileStatus.Lo or FileStatus.If or FileStatus.Ft or FileStatus.Ds );
	}

	public static bool IsShowInGraphEligible( EntryRow entry )
	{
		ArgumentNullException.ThrowIfNull( entry );
		return entry.Id is > 0
			&& entry.Status is not ( FileStatus.Lo or FileStatus.If or FileStatus.Ft or FileStatus.Ds or FileStatus.NoVersions );
	}

	public static bool IsUploadPreviewEligible( EntryRow entry, int? selectedHistoryVersionId = null )
	{
		ArgumentNullException.ThrowIfNull( entry );
		return entry.Status is not ( FileStatus.Lo or FileStatus.If or FileStatus.Ft or FileStatus.Dt or FileStatus.Ds )
			&& ( entry.LatestId is > 0 || selectedHistoryVersionId is > 0 );
	}

	public static bool CanOpen( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, IsOpenEligible );
	}

	public static bool CanOpenLatestRemote( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, IsOpenLatestRemoteEligible );
	}

	public static bool CanOpenLatestLocal( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, IsOpenLatestLocalEligible );
	}

	public static bool CanOpenContainingFolders( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, IsOpenContainingFolderEligible );
	}

	public static bool CanOpenOptionsSubmenu( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return CanOpenLatestRemote( selected, isOperationBusy )
			|| CanOpenLatestLocal( selected, isOperationBusy )
			|| CanOpenContainingFolders( selected, isOperationBusy );
	}

	public static bool CanGetLatest( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, IsDownloadEligible );
	}

	public static bool CanCheckout( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, IsCheckoutEligible );
	}

	public static bool CanUndoCheckout(
		IReadOnlyList<EntryRow> selected,
		int? currentUserId = null,
		bool isOperationBusy = false )
	{
		ArgumentNullException.ThrowIfNull( selected );
		if( isOperationBusy ) {
			return false;
		}
		for( int i = 0; i < selected.Count; i++ ) {
			if( IsUndoCheckoutEligible( selected[ i ], currentUserId ) ) {
				return true;
			}
		}
		return false;
	}

	public static bool CanCommit(
		IReadOnlyList<EntryRow> selected,
		int? currentUserId = null,
		bool isOperationBusy = false )
	{
		ArgumentNullException.ThrowIfNull( selected );
		if( isOperationBusy ) {
			return false;
		}
		for( int i = 0; i < selected.Count; i++ ) {
			if( IsCommitEligible( selected[ i ], currentUserId ) ) {
				return true;
			}
		}
		return false;
	}

	public static bool CanLocalDelete( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, IsLocalDeleteEligible );
	}

	public static bool CanLogicalDelete( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, IsLogicalDeleteEligible );
	}

	public static bool CanPermanentDelete( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, IsPermanentDeleteEligible );
	}

	public static bool CanDeleteOptionsSubmenu( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return CanLocalDelete( selected, isOperationBusy )
			|| CanLogicalDelete( selected, isOperationBusy )
			|| CanPermanentDelete( selected, isOperationBusy );
	}

	public static bool CanShowInGraph( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, IsShowInGraphEligible );
	}

	public static bool CanUploadPreview(
		IReadOnlyList<EntryRow> selected,
		int? selectedHistoryVersionId = null,
		bool isOperationBusy = false )
	{
		ArgumentNullException.ThrowIfNull( selected );
		return !isOperationBusy
			&& selected.Count == 1
			&& IsUploadPreviewEligible( selected[ 0 ], selectedHistoryVersionId );
	}

	public static bool CanRunRemoteDirectoryOp( DirectoryRef? dir, bool isOperationBusy = false )
	{
		return !isOperationBusy && dir is { DirectoryId: > 0 };
	}

	public static bool CanRunLocalDirectoryOp( DirectoryRef? dir, bool isOperationBusy = false )
	{
		return !isOperationBusy && dir is { IsRemoteOnly: false };
	}

	public static bool CanDeleteDirectorySubmenu( DirectoryRef? dir, bool isOperationBusy = false )
	{
		return CanRunLocalDirectoryOp( dir, isOperationBusy ) || CanRunRemoteDirectoryOp( dir, isOperationBusy );
	}

	public static bool CanRunHistoryAction( HistoryRow? selectedHistory, bool isOperationBusy = false )
	{
		return !isOperationBusy && selectedHistory is { Version: > 0 };
	}

	public static bool CanLocateSearchResult( IReadOnlyList<SearchRow> selected, bool isOperationBusy = false )
	{
		ArgumentNullException.ThrowIfNull( selected );
		return !isOperationBusy && selected.Count == 1 && selected[ 0 ] is not null;
	}

	public static bool IsSearchCheckoutEligible(
		SearchRow row,
		bool resultsAreLocalOnly,
		bool resultsAreDeletedRemotely,
		bool resultsAreCheckedOutMe )
	{
		ArgumentNullException.ThrowIfNull( row );
		return !resultsAreLocalOnly && !resultsAreDeletedRemotely && !resultsAreCheckedOutMe && row.Id is > 0;
	}

	public static bool IsSearchUndoCheckoutEligible(
		SearchRow row,
		bool resultsAreLocalOnly,
		bool resultsAreDeletedRemotely )
	{
		ArgumentNullException.ThrowIfNull( row );
		return !resultsAreLocalOnly && !resultsAreDeletedRemotely && row.Id is > 0;
	}

	public static bool IsSearchOpenEligible( SearchRow row, bool resultsAreDeletedRemotely )
	{
		ArgumentNullException.ThrowIfNull( row );
		return row.Id is > 0 ? !resultsAreDeletedRemotely : !string.IsNullOrWhiteSpace( row.Directory );
	}

	public static bool CanSearchCheckout(
		IReadOnlyList<SearchRow> selected,
		bool resultsAreLocalOnly,
		bool resultsAreDeletedRemotely,
		bool resultsAreCheckedOutMe,
		bool isOperationBusy = false )
	{
		ArgumentNullException.ThrowIfNull( selected );
		if( isOperationBusy ) {
			return false;
		}
		for( int i = 0; i < selected.Count; i++ ) {
			if( IsSearchCheckoutEligible( selected[ i ], resultsAreLocalOnly, resultsAreDeletedRemotely, resultsAreCheckedOutMe ) ) {
				return true;
			}
		}
		return false;
	}

	public static bool CanSearchUndoCheckout(
		IReadOnlyList<SearchRow> selected,
		bool resultsAreLocalOnly,
		bool resultsAreDeletedRemotely,
		bool isOperationBusy = false )
	{
		ArgumentNullException.ThrowIfNull( selected );
		if( isOperationBusy ) {
			return false;
		}
		for( int i = 0; i < selected.Count; i++ ) {
			if( IsSearchUndoCheckoutEligible( selected[ i ], resultsAreLocalOnly, resultsAreDeletedRemotely ) ) {
				return true;
			}
		}
		return false;
	}

	public static bool CanSearchOpen(
		IReadOnlyList<SearchRow> selected,
		bool resultsAreDeletedRemotely,
		bool isOperationBusy = false )
	{
		ArgumentNullException.ThrowIfNull( selected );
		if( isOperationBusy ) {
			return false;
		}
		for( int i = 0; i < selected.Count; i++ ) {
			if( IsSearchOpenEligible( selected[ i ], resultsAreDeletedRemotely ) ) {
				return true;
			}
		}
		return false;
	}

	public static bool CanSearchCheckoutSubmenu(
		IReadOnlyList<SearchRow> selected,
		bool resultsAreLocalOnly,
		bool resultsAreDeletedRemotely,
		bool resultsAreCheckedOutMe,
		bool isOperationBusy = false )
	{
		return CanSearchCheckout( selected, resultsAreLocalOnly, resultsAreDeletedRemotely, resultsAreCheckedOutMe, isOperationBusy );
	}

	public static bool CanLocateGraphNode( GraphNode? node, bool isOperationBusy = false )
	{
		return !isOperationBusy
			&& node is { Id: > 0, Deleted: false }
			&& CountNonEmptySegments( node.Path ) >= 2;
	}

	public static bool CanFocusGraphNode(
		GraphNode? node,
		IReadOnlyList<int>? currentRoots = null,
		bool isOperationBusy = false )
	{
		return !isOperationBusy
			&& node is { Id: > 0 }
			&& !( currentRoots is { Count: 1 } && currentRoots[ 0 ] == node.Id );
	}

	public static bool CanShowPathsToGraphNode(
		GraphNode? node,
		IReadOnlyList<int>? currentPathTargets = null,
		bool isOperationBusy = false )
	{
		return !isOperationBusy
			&& node is { Id: > 0 }
			&& !( currentPathTargets is { Count: 1 } && currentPathTargets[ 0 ] == node.Id );
	}

	public static bool CanShowPathsToGraphSelection(
		IReadOnlyList<int> selectedIds,
		IReadOnlyList<int>? currentPathTargets = null,
		bool isOperationBusy = false )
	{
		ArgumentNullException.ThrowIfNull( selectedIds );
		if( isOperationBusy ) {
			return false;
		}
		bool anyValid = false;
		for( int i = 0; i < selectedIds.Count; i++ ) {
			if( selectedIds[ i ] > 0 ) {
				anyValid = true;
				break;
			}
		}
		return anyValid && !SameDistinctPositiveIds( selectedIds, currentPathTargets );
	}

	public static bool CanShowFullGraph( bool isPathFocused, bool isOperationBusy = false )
	{
		return !isOperationBusy && isPathFocused;
	}

	private static bool IsOwnedByUser( int? ownerId, int? currentUserId )
	{
		return currentUserId is null or <= 0 || ownerId is null or <= 0 || ownerId == currentUserId;
	}

	private static bool AnyIdle( IReadOnlyList<EntryRow> rows, bool isOperationBusy, Func<EntryRow, bool> predicate )
	{
		ArgumentNullException.ThrowIfNull( rows );
		if( isOperationBusy ) {
			return false;
		}
		for( int i = 0; i < rows.Count; i++ ) {
			if( predicate( rows[ i ] ) ) {
				return true;
			}
		}
		return false;
	}

	private static int CountNonEmptySegments( string? path )
	{
		return string.IsNullOrWhiteSpace( path )
			? 0
			: path.Split( PathSeparators, StringSplitOptions.RemoveEmptyEntries ).Length;
	}

	private static bool SameDistinctPositiveIds( IReadOnlyList<int> left, IReadOnlyList<int>? right )
	{
		if( right is null || right.Count == 0 ) {
			return false;
		}
		HashSet<int> leftSet = [];
		for( int i = 0; i < left.Count; i++ ) {
			if( left[ i ] > 0 ) {
				leftSet.Add( left[ i ] );
			}
		}
		HashSet<int> rightSet = [];
		for( int i = 0; i < right.Count; i++ ) {
			if( right[ i ] > 0 ) {
				rightSet.Add( right[ i ] );
			}
		}
		return leftSet.Count > 0 && leftSet.SetEquals( rightSet );
	}
}