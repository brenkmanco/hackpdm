using System;
using System.Collections;
using System.Collections.Generic;

using CommunityToolkit.Mvvm.ComponentModel;

using HackPDM.Core.Services;
using HackPDM.FileManager;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;

using WinUI.TableView;

namespace HackPDM.Controls;

[Bindable]
public sealed partial class EntryGroupHeader : ObservableObject
{
	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ChevronGlyph ) )]
	public partial bool IsExpanded { get; set; }

	public EntryGroupHeader( object? key, string displayKey, IReadOnlyList<EntryRow> items, bool isExpanded )
	{
		Key = key;
		DisplayKey = displayKey;
		Items = items;
		IsExpanded = isExpanded;
	}

	public object? Key { get; }
	public string DisplayKey { get; }
	public IReadOnlyList<EntryRow> Items { get; }
	public int Count => Items.Count;
	public string CountText => Count == 1 ? "1 item" : $"{Count} items";
	public string ChevronGlyph => IsExpanded ? "\uE70D" : "\uE76C";
}

[Bindable]
public sealed partial class EntryGroupTemplateSelector : DataTemplateSelector
{
	public DataTemplate? GroupHeaderTemplate { get; set; }
	public DataTemplate? EntryRowTemplate { get; set; }

	protected override DataTemplate? SelectTemplateCore( object item )
		=> item is EntryGroupHeader ? GroupHeaderTemplate : EntryRowTemplate;

	protected override DataTemplate? SelectTemplateCore( object item, DependencyObject container )
		=> SelectTemplateCore( item );
}

/// <summary>Applies TableView grouping on Windows and builds flattened group lists on non-Windows Uno Desktop.</summary>
internal static class EntryListGrouping
{
	public static void Apply( TableView grid, IList rows, Func<EntryRow, IComparable?>? groupKey, string? groupField = null )
	{
		bool sourceChanged = !ReferenceEquals( grid.ItemsSource, rows );
		if( sourceChanged ) {
			grid.ItemsSource = rows;
		}
#if WINDOWS
		if( groupKey is null ) {
			if( grid.GroupDescriptions.Count > 0 ) {
				grid.GroupDescriptions.Clear();
			}
			return;
		}
		if( grid.GroupDescriptions is [ SelectorGroupDescription current ]
			&& ReferenceEquals( current.Selector, groupKey )
			&& string.Equals( current.GroupField, groupField, StringComparison.Ordinal ) ) {
			// TableView's CollectionView already re-groups automatically on ItemsSource Reset/collection updates;
			// skip redundant RefreshGrouping() teardown/rebuilds unless the ItemsSource itself changed.
			if( sourceChanged ) {
				grid.RefreshGrouping();
			}
			return;
		}

		SelectorGroupDescription nextDescription = new(
			groupKey,
			groupField,
			item => item is EntryRow row ? FormatGroupKey( groupKey( row ), groupField ) : EntryListRules.EmptyGroupLabel );
		if( grid.GroupDescriptions.Count == 1 ) {
			// Replace in-place so WinUI.TableView.CollectionView raises CollectionGroups changed once
			// instead of twice back-to-back (Clear + Add triggers overlapping async void rebinds).
			grid.GroupDescriptions[ 0 ] = nextDescription;
			return;
		}
		while( grid.GroupDescriptions.Count > 1 ) {
			grid.GroupDescriptions.RemoveAt( grid.GroupDescriptions.Count - 1 );
		}
		if( grid.GroupDescriptions.Count == 1 ) {
			grid.GroupDescriptions[ 0 ] = nextDescription;
		} else {
			grid.GroupDescriptions.Add( nextDescription );
		}
#endif
	}

	public static List<EntryGroupHeader> BuildGroups(
		IEnumerable<EntryRow> rows,
		Func<EntryRow, IComparable?> groupKey,
		IReadOnlySet<string>? collapsedKeys = null,
		bool defaultCollapsed = false,
		IReadOnlySet<string>? expandedKeys = null,
		string? groupField = null )
	{
		List<(object? Key, string DisplayKey, List<EntryRow> Items)> buckets = [];
		Dictionary<string, int> byDisplay = new( StringComparer.Ordinal );

		foreach( EntryRow row in rows ) {
			object? raw = groupKey( row );
			string display = FormatGroupKey( raw, groupField );
			if( !byDisplay.TryGetValue( display, out int index ) ) {
				index = buckets.Count;
				byDisplay[ display ] = index;
				buckets.Add( (raw, display, []) );
			}
			buckets[ index ].Items.Add( row );
		}

		buckets.Sort( static ( a, b ) => SafeComparableComparer.Instance.Compare( a.Key, b.Key ) );

		List<EntryGroupHeader> result = new( buckets.Count );
		foreach( (object? key, string display, List<EntryRow> items) in buckets ) {
			bool collapsed = collapsedKeys?.Contains( display ) == true
				|| ( expandedKeys?.Contains( display ) != true && defaultCollapsed );
			result.Add( new EntryGroupHeader( key, display, items, isExpanded: !collapsed ) );
		}
		return result;
	}

	public static List<object> FlattenVisible( IReadOnlyList<EntryGroupHeader> groups )
	{
		int total = groups.Count;
		for( int i = 0; i < groups.Count; i++ ) {
			if( groups[ i ].IsExpanded ) {
				total += groups[ i ].Items.Count;
			}
		}

		List<object> flat = new( total );
		for( int i = 0; i < groups.Count; i++ ) {
			EntryGroupHeader group = groups[ i ];
			flat.Add( group );
			if( group.IsExpanded ) {
				flat.AddRange( group.Items );
			}
		}
		return flat;
	}

	/// <summary>Collects the odd-indexed rows within each group so alternating stripes reset cleanly beneath every group header.</summary>
	public static HashSet<EntryRow> CollectAlternateRows( IReadOnlyList<EntryGroupHeader> groups )
	{
		HashSet<EntryRow> alternate = new( ReferenceEqualityComparer.Instance );
		for( int g = 0; g < groups.Count; g++ ) {
			IReadOnlyList<EntryRow> items = groups[ g ].Items;
			for( int i = 1; i < items.Count; i += 2 ) {
				alternate.Add( items[ i ] );
			}
		}
		return alternate;
	}

	public static string FormatGroupKey( object? value, string? groupField = null )
	{
		return EntryListRules.FormatGroupKey( value, groupField );
	}

#if WINDOWS
	private sealed class SelectorGroupDescription( object selector, string? groupField, Func<object?, object?> valueDelegate )
		: GroupDescription( null, SortDirection.Ascending, SafeComparableComparer.Instance, valueDelegate )
	{
		public object Selector { get; } = selector;
		public string? GroupField { get; } = groupField;
	}
#endif
}