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
