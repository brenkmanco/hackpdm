using System.Collections.Generic;

using HackPDM.Core.Services;

namespace HackPDM.FileManager;

internal readonly record struct IndexRange( int Start, int Length );

/// <summary>
/// Pure-C# contiguous index-range computation, selection replacement reconciliation,
/// and collapsed-group expansion helpers for grouped and flat entry lists.
/// </summary>
internal static class SelectionRangePlanner
{
	public static List<IndexRange> ComputeContiguousRanges( IReadOnlyList<int> sortedIndices )
	{
		List<IndexRange> ranges = [];
		if( sortedIndices.Count == 0 )
			return ranges;

		int start = sortedIndices[ 0 ];
		int length = 1;
		for( int i = 1; i < sortedIndices.Count; i++ )
		{
			int idx = sortedIndices[ i ];
			if( idx == start + length )
			{
				length++;
			}
			else if( idx > start + length - 1 )
			{
				ranges.Add( new IndexRange( start, length ) );
				start = idx;
				length = 1;
			}
		}
		ranges.Add( new IndexRange( start, length ) );
		return ranges;
	}

	public static List<EntryRow> ReconcileSelection(
		IReadOnlyList<EntryRow> previousSelection,
		IReadOnlySet<EntryRow> currentEntries,
		IReadOnlyDictionary<EntryRow, EntryRow?> replacements )
	{
		if( previousSelection.Count == 0 )
			return [];

		List<EntryRow> target = new( previousSelection.Count );
		for( int i = 0; i < previousSelection.Count; i++ )
		{
			EntryRow candidate = previousSelection[ i ];
			if( replacements.TryGetValue( candidate, out EntryRow? next ) )
			{
				if( next is not null && currentEntries.Contains( next ) )
					target.Add( next );
			}
			else if( currentEntries.Contains( candidate ) )
			{
				target.Add( candidate );
			}
		}
		return target;
	}

	public static List<int> FindGroupIndicesToExpand(
		IReadOnlyList<(bool IsExpanded, IReadOnlyList<EntryRow> Items)> groups,
		IReadOnlySet<EntryRow> targets )
	{
		List<int> toExpand = [];
		if( targets.Count == 0 )
			return toExpand;

		for( int g = 0; g < groups.Count; g++ )
		{
			var (isExpanded, items) = groups[ g ];
			if( isExpanded )
				continue;
			for( int i = 0; i < items.Count; i++ )
			{
				if( targets.Contains( items[ i ] ) )
				{
					toExpand.Add( g );
					break;
				}
			}
		}
		return toExpand;
	}
}
