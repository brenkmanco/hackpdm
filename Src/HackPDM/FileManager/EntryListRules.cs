using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.FileManager;

internal sealed record EntryLabelsSnapshot(
	string EntriesLabel,
	string EntriesLabelLocal,
	string EntriesLabelRemote,
	string EntriesLabelModified,
	string LocalChangesHeader,
	string RemoteChangesHeader,
	string ChangesTabHeader );

internal sealed record PreparedEntriesPresentation(
	List<EntryRow> Rows,
	List<EntryRow> LocalPending,
	List<EntryRow> RemotePending,
	int ModifiedCount );

/// <summary>Pure-C# sorting, change-bucket partitioning, label formatting, and selection-restoration rules.</summary>
internal static class EntryListRules
{
	public static PreparedEntriesPresentation PreparePresentation( EntryListResult result, (string Field, bool Descending)? sort )
	{
		ArgumentNullException.ThrowIfNull( result );
		List<EntryRow> rows = sort is (string field, bool descending)
			&& EntryRowKeys.TryGetSortKey( field, out Func<EntryRow, IComparable?>? sortKey )
			? SortRows( result.Rows, sortKey!, descending )
			: result.Rows;

		(List<EntryRow> localPending, List<EntryRow> remotePending, int modifiedCount) = CollectChangeBuckets( rows );
		return new PreparedEntriesPresentation( rows, localPending, remotePending, modifiedCount );
	}

	public static (List<EntryRow> LocalPending, List<EntryRow> RemotePending, int ModifiedCount) CollectChangeBuckets(
		IReadOnlyList<EntryRow> rows )
	{
		List<EntryRow> localPending = [];
		List<EntryRow> remotePending = [];
		int modifiedCount = 0;

		for( int i = 0; i < rows.Count; i++ )
		{
			EntryRow r = rows[ i ];
			switch( r.Status )
			{
				case FileStatus.Lo:
					localPending.Add( r );
					break;
				case FileStatus.Lm or FileStatus.Cm:
					localPending.Add( r );
					modifiedCount++;
					break;
				case FileStatus.Ro or FileStatus.Nv or FileStatus.Co or FileStatus.Dt:
					remotePending.Add( r );
					break;
			}
		}
		return (localPending, remotePending, modifiedCount);
	}

	public static List<EntryRow> SortRows( IEnumerable<EntryRow> rows, Func<EntryRow, IComparable?> keySelector, bool descending )
		=> descending
			? [ .. rows.OrderByDescending( keySelector, SafeComparableComparer.Instance ) ]
			: [ .. rows.OrderBy( keySelector, SafeComparableComparer.Instance ) ];

	public static EntryLabelsSnapshot FormatLabels(
		EntryListResult result,
		int localPendingCount,
		int remotePendingCount,
		int modifiedCount )
	{
		int total = result.RemoteCount + result.LocalOnlyCount;
		int remoteOnly = Math.Max( 0, result.RemoteCount - result.LocalAndRemoteCount );
		int pendingCount = localPendingCount + remotePendingCount;

		return new EntryLabelsSnapshot(
			EntriesLabel: $"Entries: {total}",
			EntriesLabelLocal: $"Local Only: {result.LocalOnlyCount}",
			EntriesLabelRemote: $"Remote Only: {remoteOnly}",
			EntriesLabelModified: $"Modified / Checked Out: {modifiedCount}",
			LocalChangesHeader: $"Local Changes ({localPendingCount})",
			RemoteChangesHeader: $"Server Updates ({remotePendingCount})",
			ChangesTabHeader: pendingCount > 0 ? $"Changes ({pendingCount})" : "Changes" );
	}

	public static string FormatSelectionLabel( IReadOnlyList<EntryRow> selected )
	{
		if( selected.Count == 0 )
			return string.Empty;
		long totalBytes = 0;
		for( int i = 0; i < selected.Count; i++ )
			totalBytes += selected[ i ].Size ?? 0L;
		string sizeText = totalBytes > 0 ? $" ({ByteSize.Format( totalBytes, " " )})" : string.Empty;
		return selected.Count == 1
			? $"1 selected · {selected[ 0 ].Name}{sizeText}"
			: $"{selected.Count} selected{sizeText}";
	}

	public static IReadOnlyList<EntryRow> MatchSelectionToRestore(
		IReadOnlyList<string> names,
		string? selectionFolder,
		string? currentFolder,
		IReadOnlyList<EntryRow> entries )
	{
		if( names.Count == 0 || !PwaPaths.SameTreePath( currentFolder, selectionFolder ) )
			return [];
		HashSet<string> nameSet = new( names, PwaPaths.PathComparer );
		return [ .. entries.Where( e => e.Name is { } name && nameSet.Contains( name ) ) ];
	}

	public static bool AreRowsEquivalent( IReadOnlyList<EntryRow> current, IReadOnlyList<EntryRow> updated )
	{
		ArgumentNullException.ThrowIfNull( current );
		ArgumentNullException.ThrowIfNull( updated );
		if( ReferenceEquals( current, updated ) )
			return true;
		if( current.Count != updated.Count )
			return false;
		for( int i = 0; i < current.Count; i++ ) {
			if( !AreRowEquivalent( current[ i ], updated[ i ] ) )
				return false;
		}
		return true;
	}

	public static bool AreRowEquivalent( EntryRow left, EntryRow right )
	{
		ArgumentNullException.ThrowIfNull( left );
		ArgumentNullException.ThrowIfNull( right );
		if( ReferenceEquals( left, right ) )
			return true;
		return left.Id == right.Id
			&& left.Status == right.Status
			&& left.Size == right.Size
			&& left.LatestId == right.LatestId
			&& left.LatestReleaseId == right.LatestReleaseId
			&& left.ReprType == right.ReprType
			&& left.LocalDate == right.LocalDate
			&& left.RemoteDate == right.RemoteDate
			&& left.Checkout?.id == right.Checkout?.id
			&& left.Category?.id == right.Category?.id
			&& string.Equals( left.Name, right.Name, StringComparison.Ordinal )
			&& string.Equals( left.Type, right.Type, StringComparison.Ordinal )
			&& string.Equals( left.FullName, right.FullName, StringComparison.Ordinal )
			&& string.Equals( left.Checkout?.name, right.Checkout?.name, StringComparison.Ordinal )
			&& string.Equals( left.Category?.name, right.Category?.name, StringComparison.Ordinal );
	}

	public static Dictionary<EntryRow, EntryRow?> BuildRowReplacementMap(
		IReadOnlyList<EntryRow> previousSelection,
		IReadOnlyList<EntryRow> updatedRows )
	{
		ArgumentNullException.ThrowIfNull( previousSelection );
		ArgumentNullException.ThrowIfNull( updatedRows );
		Dictionary<EntryRow, EntryRow?> replacements = new( previousSelection.Count );
		if( previousSelection.Count == 0 )
			return replacements;

		Dictionary<int, EntryRow> byId = new( updatedRows.Count );
		Dictionary<string, EntryRow> byName = new( updatedRows.Count, PwaPaths.PathComparer );
		for( int i = 0; i < updatedRows.Count; i++ ) {
			EntryRow row = updatedRows[ i ];
			if( row.Id is int id and > 0 )
				byId.TryAdd( id, row );
			if( row.Name is { Length: > 0 } name )
				byName.TryAdd( name, row );
		}

		for( int i = 0; i < previousSelection.Count; i++ ) {
			EntryRow previous = previousSelection[ i ];
			EntryRow? match = null;
			if( previous.Id is int prevId and > 0 )
				byId.TryGetValue( prevId, out match );
			if( match is null && previous.Name is { Length: > 0 } prevName )
				byName.TryGetValue( prevName, out match );
			replacements[ previous ] = match;
		}
		return replacements;
	}

	public static bool AreSameSelection( IReadOnlyList<EntryRow> left, IReadOnlyList<EntryRow> right )
	{
		ArgumentNullException.ThrowIfNull( left );
		ArgumentNullException.ThrowIfNull( right );
		if( ReferenceEquals( left, right ) )
			return true;
		if( left.Count != right.Count )
			return false;
		for( int i = 0; i < left.Count; i++ ) {
			if( !ReferenceEquals( left[ i ], right[ i ] ) )
				return false;
		}
		return true;
	}
}

/// <summary>Null-safe, heterogeneous-type-safe comparer shared by sorting and grouping.</summary>
internal sealed class SafeComparableComparer : IComparer, IComparer<IComparable?>
{
	public static readonly SafeComparableComparer Instance = new();

	public int Compare( object? x, object? y )
	{
		if( ReferenceEquals( x, y ) )
			return 0;
		if( x is null )
			return -1;
		if( y is null )
			return 1;
		return x.GetType() == y.GetType() && x is IComparable cx
			? cx.CompareTo( y )
			: string.CompareOrdinal( x.ToString(), y.ToString() );
	}

	public int Compare( IComparable? x, IComparable? y ) => Compare( (object?)x, (object?)y );
}