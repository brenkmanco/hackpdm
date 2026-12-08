using System;
using System.Collections.Generic;

namespace HackPDM.Controls;

/// <summary>Pure-C# row selection planning and equality helpers for <see cref="EntryTableView"/>.</summary>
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
			int start = Math.Max( 0, Math.Min( anchor, clickedIndex ) );
			int end = Math.Min( items.Count - 1, Math.Max( anchor, clickedIndex ) );

			List<object> target = [];
			HashSet<object> seen = [];
			if( ctrl )
			{
				for( int i = 0; i < currentSelected.Count; i++ )
				{
					if( seen.Add( currentSelected[ i ] ) )
						target.Add( currentSelected[ i ] );
				}
			}
			for( int i = start; i <= end; i++ )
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
			if( ItemEquals( currentSelected[ i ], item ) )
			{
				currentlySelected = true;
				break;
			}
		}

		bool wasSelectedBeforePress = currentlySelected && !wasJustAddedByControl;
		List<object> target = new( currentSelected.Count + 1 );
		bool changed = false;

		for( int i = 0; i < currentSelected.Count; i++ )
		{
			object existing = currentSelected[ i ];
			if( wasSelectedBeforePress && ItemEquals( existing, item ) )
				changed = true;
			else
				target.Add( existing );
		}

		if( !wasSelectedBeforePress && !currentlySelected )
		{
			target.Add( item );
			changed = true;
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
			return ItemEquals( currentSelected[ 0 ], expected[ 0 ] );

		int nullCount = 0;
		Dictionary<object, int> counts = new( currentSelected.Count );
		for( int i = 0; i < currentSelected.Count; i++ )
		{
			if( currentSelected[ i ] is not { } item )
				nullCount++;
			else
				counts[ item ] = counts.TryGetValue( item, out int count ) ? count + 1 : 1;
		}
		for( int i = 0; i < expected.Count; i++ )
		{
			if( expected[ i ] is not { } item )
			{
				if( --nullCount < 0 )
					return false;
				continue;
			}
			if( !counts.TryGetValue( item, out int remaining ) || remaining == 0 )
				return false;
			counts[ item ] = remaining - 1;
		}
		return true;
	}

	private static bool ItemEquals( object? left, object? right )
		=> ReferenceEquals( left, right ) || Equals( left, right );
}
