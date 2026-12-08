using System;
using System.Collections.Generic;

namespace HackPDM.Controls;

/// <summary>
/// Pure-C# row selection planning and equality helpers for <see cref="EntryTableView"/>.
/// </summary>
internal static class EntrySelectionRules
{
	public static (List<object> Target, int NextAnchor) ComputeExtendedSelection(
		IList<object> items,
		IList<object> currentSelected,
		int anchorIndex,
		int clickedIndex,
		object clickedItem,
		bool ctrl,
		bool shift,
		ISet<object>? justAddedByControl = null )
	{
		if( shift )
		{
			int anchor = anchorIndex >= 0 && anchorIndex < items.Count ? anchorIndex : clickedIndex;
			int start = Math.Min( anchor, clickedIndex );
			int end = Math.Max( anchor, clickedIndex );

			List<object> target = [];
			HashSet<object> seen = [];
			if( ctrl )
			{
				for( int i = 0; i < currentSelected.Count; i++ )
				{
					object existing = currentSelected[ i ];
					if( seen.Add( existing ) )
						target.Add( existing );
				}
			}
			for( int i = Math.Max( 0, start ); i <= end && i < items.Count; i++ )
			{
				if( items[ i ] is { } rowItem && seen.Add( rowItem ) )
					target.Add( rowItem );
			}
			return (target, anchor);
		}

		if( ctrl )
		{
			var (toggled, _, _) = ComputeToggleSelection( currentSelected, clickedItem, justAddedByControl?.Contains( clickedItem ) == true );
			return (toggled, clickedIndex);
		}

		return ([ clickedItem ], clickedIndex);
	}

	public static (List<object> Target, bool Changed, bool WasSelectedBeforePress) ComputeToggleSelection(
		IList<object> currentSelected,
		object item,
		bool wasJustAddedByControl = false )
	{
		bool currentlySelected = false;
		for( int i = 0; i < currentSelected.Count; i++ )
		{
			if( ReferenceEquals( currentSelected[ i ], item ) || Equals( currentSelected[ i ], item ) )
			{
				currentlySelected = true;
				break;
			}
		}

		bool wasSelectedBeforePress = currentlySelected && !wasJustAddedByControl;
		List<object> target = new( currentSelected.Count + 1 );
		bool changed = false;

		if( wasSelectedBeforePress )
		{
			for( int i = 0; i < currentSelected.Count; i++ )
			{
				object existing = currentSelected[ i ];
				if( ReferenceEquals( existing, item ) || Equals( existing, item ) )
				{
					changed = true;
					continue;
				}
				target.Add( existing );
			}
		}
		else
		{
			for( int i = 0; i < currentSelected.Count; i++ )
				target.Add( currentSelected[ i ] );
			if( !currentlySelected )
			{
				target.Add( item );
				changed = true;
			}
		}

		return (target, changed, wasSelectedBeforePress);
	}

	public static bool SelectionMatches( IList<object> currentSelected, IList<object> expected )
	{
		if( currentSelected.Count != expected.Count )
			return false;
		if( expected.Count == 0 )
			return true;
		if( expected.Count == 1 )
			return ReferenceEquals( currentSelected[ 0 ], expected[ 0 ] ) || Equals( currentSelected[ 0 ], expected[ 0 ] );

		int nullCount = 0;
		Dictionary<object, int> counts = new( currentSelected.Count );
		for( int i = 0; i < currentSelected.Count; i++ )
		{
			object? item = currentSelected[ i ];
			if( item is null )
			{
				nullCount++;
				continue;
			}
			counts[ item ] = counts.TryGetValue( item, out int count ) ? count + 1 : 1;
		}
		for( int i = 0; i < expected.Count; i++ )
		{
			object? item = expected[ i ];
			if( item is null )
			{
				if( --nullCount < 0 )
					return false;
				continue;
			}
			if( !counts.TryGetValue( item, out int remaining ) || remaining == 0 )
				return false;
			if( remaining == 1 )
				counts.Remove( item );
			else
				counts[ item ] = remaining - 1;
		}
		return true;
	}
}
