using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Common;
using HackPDM.Core.Configuration;
using HackPDM.Core.Services;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using WinUI.TableView;

namespace HackPDM.FileManager;

/// <summary>
/// Controls both the flat <see cref="EntryTableView"/> selection/sorting and the grouped <see cref="ListView"/>
/// projection, batched selection sync, and group expand/collapse state.
/// </summary>
internal sealed class GroupedEntryListController(
	HackFileManagerViewModel viewModel,
	EntryTableView flatTable,
	ListView groupedList,
	Grid groupedContainer,
	CancellationTokenSource leaveCts,
	Func<bool> isLeft,
	Action openSelectedEntries ) : IDisposable
{
	private const int GroupedInitialSeedCount = 3;
	private const int GroupedSliceSize = 3;
	private const long GroupedSliceBudgetMs = 3;

	private readonly RangeObservableCollection<object> _groupedItems = [];
	private List<EntryGroupHeader> _groups = [];
	private readonly HashSet<string> _collapsedGroupKeys = new( StringComparer.Ordinal );
	private readonly HashSet<string> _expandedGroupKeys = new( StringComparer.Ordinal );
	private bool? _groupDefaultCollapsed;
	private bool _syncingGroupedSelection;
	private bool _suppressEntrySelectionSync;
	private bool _pendingHeaderToggle;
	private int _groupedUserSelectionVersion;
	private CancellationTokenSource? _groupingCts;
#if !WINDOWS
	private Task? _groupingTask;
	private Task? _flatSyncTask;
#endif

	public bool IsUsingGroupedList => groupedContainer.Visibility == Visibility.Visible;
	public RangeObservableCollection<object> GroupedItems => _groupedItems;

	public void Initialize()
	{
		groupedList.ItemsSource = _groupedItems;
#if !WINDOWS
		flatTable.ItemsSource = viewModel.FlatEntries;
#endif
	}

	public Task? CurrentGroupingTask
	{
		get
		{
#if !WINDOWS
			return _groupingTask;
#else
			return null;
#endif
		}
	}

	public void OnLiveBatchApplying( bool applying ) => _suppressEntrySelectionSync = applying;

	public void OnGroupingChanged()
	{
#if WINDOWS
		EntryListGrouping.Apply( flatTable, viewModel.Entries, viewModel.ActiveGroupKey );
#else
		bool showGrouped = viewModel.ActiveGroupKey is not null;
		flatTable.IsHitTestVisible = !showGrouped;
		flatTable.Visibility = showGrouped ? Visibility.Collapsed : Visibility.Visible;
		groupedContainer.Visibility = showGrouped.ToVisibility();
		if( showGrouped )
		{
			viewModel.ClearFlatEntries();
			_groupingTask = RebuildGroupedListAsync();
		}
		else
		{
			CtsHelper.CancelAndDispose( ref _groupingCts );
			_groups.Clear();
			_groupedItems.ClearIfNonEmpty();
			RestoreSortArrow();
			if( viewModel.FlatEntries.Count != viewModel.Entries.Count )
				_flatSyncTask = SyncFlatViewAndSelectionAsync();
			else if( viewModel.SelectedEntries.Count > 0 || flatTable.SelectedItems.Count > 0 )
				flatTable.SetSelectionBatch( viewModel.SelectedEntries );
		}
#endif
	}

#if !WINDOWS
	private async Task SyncFlatViewAndSelectionAsync()
	{
		IReadOnlyList<EntryRow> selectedSnapshot = viewModel.SelectedEntries;
		_suppressEntrySelectionSync = true;
		try
		{
			await viewModel.SyncFlatEntriesSlicedAsync();
			if( isLeft() || viewModel.ActiveGroupKey is not null )
				return;
			if( selectedSnapshot.Count > 0 || flatTable.SelectedItems.Count > 0 )
				flatTable.SetSelectionBatch( selectedSnapshot );
		}
		finally
		{
			_suppressEntrySelectionSync = false;
		}
	}
#endif

	public async Task RebuildGroupedListAsync()
	{
		if( isLeft() )
			return;
		if( viewModel.ActiveGroupKey is not { } groupKey )
		{
			CtsHelper.CancelAndDispose( ref _groupingCts );
			_groups.Clear();
			_groupedItems.ClearIfNonEmpty();
			return;
		}

		CancellationTokenSource opCts = CtsHelper.Replace( ref _groupingCts );
		CancellationTokenSource? linked = CtsHelper.TryLink( opCts.Token, leaveCts );
		if( linked is null )
			return;
		using CancellationTokenSource linkedGuard = linked;
		CancellationToken token = linked.Token;

		List<EntryRow> entriesSnapshot = [ .. viewModel.Entries ];
		HashSet<string> collapsedSnapshot = [ .. _collapsedGroupKeys ];
		HashSet<string> expandedSnapshot = [ .. _expandedGroupKeys ];
		bool defaultCollapsed = _groupDefaultCollapsed ?? UIStorage.ColumnsInfo.GroupCollapsed;

		try
		{
			var (groups, flat) = await Task.Run( () =>
			{
				token.ThrowIfCancellationRequested();
				List<EntryGroupHeader> built = EntryListGrouping.BuildGroups(
					entriesSnapshot,
					groupKey,
					collapsedSnapshot,
					defaultCollapsed,
					expandedSnapshot );
				token.ThrowIfCancellationRequested();
				List<object> flattened = EntryListGrouping.FlattenVisible( built );
				return (built, flattened);
			}, token );

			if( isLeft() || token.IsCancellationRequested || !ReferenceEquals( viewModel.ActiveGroupKey, groupKey ) )
				return;

			_groups = groups;
			await ApplyGroupedFlatListAsync( flat, token: token );
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( "FileManager", $"Grouping entries failed: {ex.Message}", ex );
		}
	}

	public void RefreshGroupedFlatList( IReadOnlyCollection<EntryRow>? selectionToKeep = null )
		=> ApplyGroupedFlatList( EntryListGrouping.FlattenVisible( _groups ), selectionToKeep );

	private async Task ApplyGroupedFlatListAsync(
		IReadOnlyList<object> flatItems,
		IReadOnlyCollection<EntryRow>? selectionToKeep = null,
		CancellationToken token = default )
	{
		int selectionVersionAtStart = _groupedUserSelectionVersion;
		HashSet<EntryRow> previousSelection = [ .. ( selectionToKeep ?? viewModel.SelectedEntries ) ];
		List<EntryRow> restored = [];

		if( flatItems.Count <= GroupedInitialSeedCount )
		{
			_syncingGroupedSelection = true;
			try
			{
				_groupedItems.ReplaceAll( flatItems );
			}
			finally
			{
				_syncingGroupedSelection = false;
			}
		}
		else
		{
			_syncingGroupedSelection = true;
			try
			{
				List<object> seed = new( GroupedInitialSeedCount );
				for( int i = 0; i < GroupedInitialSeedCount; i++ )
					seed.Add( flatItems[ i ] );
				_groupedItems.ReplaceAll( seed );
			}
			finally
			{
				_syncingGroupedSelection = false;
			}

			await UiDispatcher.YieldSliceAsync( token );
			for( int offset = GroupedInitialSeedCount; offset < flatItems.Count; )
			{
				token.ThrowIfCancellationRequested();
				if( isLeft() || viewModel.ActiveGroupKey is null )
					return;
				Stopwatch sw = Stopwatch.StartNew();
				int added = 0;
				_syncingGroupedSelection = true;
				try
				{
					while( offset < flatItems.Count && added < GroupedSliceSize )
					{
						_groupedItems.Add( flatItems[ offset++ ] );
						added++;
						if( sw.ElapsedMilliseconds >= GroupedSliceBudgetMs )
							break;
					}
				}
				finally
				{
					_syncingGroupedSelection = false;
				}
				if( offset < flatItems.Count )
					await UiDispatcher.YieldSliceAsync( token );
			}
		}

		if( isLeft() || token.IsCancellationRequested )
			return;

		// Preserve selection made by the user (or explicit selection call) while slices were still appending.
		if( selectionToKeep is null && _groupedUserSelectionVersion != selectionVersionAtStart )
			previousSelection = [ .. viewModel.SelectedEntries ];

		_syncingGroupedSelection = true;
		try
		{
			ApplyGroupedSelectionIndices( previousSelection, restored );
			viewModel.SelectedEntries = restored;
		}
		finally
		{
			_syncingGroupedSelection = false;
		}

		bool selectionChanged = previousSelection.Count != restored.Count || !previousSelection.SetEquals( restored );
		if( selectionChanged )
			_ = viewModel.ShowEntryDetailsAsync( restored.Count == 1 ? restored[ 0 ] : null );
	}

	private void ApplyGroupedFlatList( IReadOnlyList<object> flatItems, IReadOnlyCollection<EntryRow>? selectionToKeep = null )
	{
		HashSet<EntryRow> previousSelection = [ .. ( selectionToKeep ?? viewModel.SelectedEntries ) ];
		_syncingGroupedSelection = true;
		List<EntryRow> restored = [];
		try
		{
			_groupedItems.ReplaceAll( flatItems );
			ApplyGroupedSelectionIndices( previousSelection, restored );
			viewModel.SelectedEntries = restored;
		}
		finally
		{
			_syncingGroupedSelection = false;
		}

		bool selectionChanged = previousSelection.Count != restored.Count || !previousSelection.SetEquals( restored );
		if( restored.Count != 1 )
		{
			if( selectionChanged )
				_ = viewModel.ShowEntryDetailsAsync( null );
		}
		else if( selectionChanged )
		{
			_ = viewModel.ShowEntryDetailsAsync( restored[ 0 ] );
		}
	}

	private void ApplyGroupedSelectionIndices( HashSet<EntryRow> targetSet, List<EntryRow> selectedOut )
	{
		groupedList.SelectedItems.Clear();
		if( targetSet.Count == 0 )
			return;

		List<int> matchedIndices = new( Math.Min( targetSet.Count, _groupedItems.Count ) );
		for( int i = 0; i < _groupedItems.Count; i++ )
		{
			if( _groupedItems[ i ] is EntryRow row && targetSet.Contains( row ) )
			{
				matchedIndices.Add( i );
				selectedOut.Add( row );
			}
		}

		if( matchedIndices.Count == 0 )
			return;

#if WINDOWS
		foreach( IndexRange range in SelectionRangePlanner.ComputeContiguousRanges( matchedIndices ) )
		{
			if( range.Length > 1 )
				groupedList.SelectRange( new ItemIndexRange( range.Start, (uint)range.Length ) );
			else
				groupedList.SelectedItems.Add( _groupedItems[ range.Start ] );
		}
#else
		for( int i = 0; i < selectedOut.Count; i++ )
			groupedList.SelectedItems.Add( selectedOut[ i ] );
#endif
	}

	public async Task SelectEntriesForAutomationAsync( IReadOnlyList<EntryRow> rows )
	{
		if( viewModel.IsGroupingEnabled )
		{
#if !WINDOWS
			if( _groupingTask is { IsCompleted: false } pending )
				await pending;
#endif
			HashSet<EntryRow> targetSet = [ .. rows ];
			_syncingGroupedSelection = true;
			List<EntryRow> selected = new( rows.Count );
			try
			{
				ApplyGroupedSelectionIndices( targetSet, selected );
				_groupedUserSelectionVersion++;
				viewModel.SelectedEntries = selected.Count > 0 ? selected : rows;
			}
			finally
			{
				_syncingGroupedSelection = false;
			}
		}
		else
		{
#if !WINDOWS
			if( _flatSyncTask is { IsCompleted: false } pendingFlat )
				await pendingFlat;
#endif
			flatTable.SetSelectionBatch( rows );
			if( viewModel.SelectedEntries.Count != rows.Count )
				viewModel.SelectedEntries = rows;
		}
		await viewModel.ShowEntryDetailsAsync( viewModel.SelectedEntries.Count == 1 ? viewModel.SelectedEntries[ 0 ] : null );
	}

	public void SelectEntryRows( IReadOnlyList<EntryRow> rows, bool focus = false, bool scroll = true )
	{
		if( rows.Count == 0 )
			return;
		if( IsUsingGroupedList )
		{
			if( CurrentGroupingTask is { IsCompleted: false } )
			{
				_groupedUserSelectionVersion++;
				viewModel.SelectedEntries = rows;
				if( rows.Count == 1 )
					_ = viewModel.ShowEntryDetailsAsync( rows[ 0 ] );
				else
					_ = viewModel.ShowEntryDetailsAsync( null );
				return;
			}
			HashSet<EntryRow> targetSet = [ .. rows ];
			List<(bool IsExpanded, IReadOnlyList<EntryRow> Items)> groupDescriptors = new( _groups.Count );
			for( int g = 0; g < _groups.Count; g++ )
				groupDescriptors.Add( (_groups[ g ].IsExpanded, _groups[ g ].Items) );

			List<int> toExpand = SelectionRangePlanner.FindGroupIndicesToExpand( groupDescriptors, targetSet );
			for( int i = 0; i < toExpand.Count; i++ )
			{
				EntryGroupHeader group = _groups[ toExpand[ i ] ];
				group.IsExpanded = true;
				_collapsedGroupKeys.Remove( group.DisplayKey );
				_expandedGroupKeys.Add( group.DisplayKey );
			}

			bool expandedAny = toExpand.Count > 0;
			if( expandedAny )
			{
				RefreshGroupedFlatList( rows );
			}
			else
			{
				_syncingGroupedSelection = true;
				List<EntryRow> selected = new( rows.Count );
				try
				{
					ApplyGroupedSelectionIndices( targetSet, selected );
				}
				finally
				{
					_syncingGroupedSelection = false;
				}
				_groupedUserSelectionVersion++;
				viewModel.SelectedEntries = selected;
			}

			if( viewModel.SelectedEntries is [ var single ] )
				_ = viewModel.ShowEntryDetailsAsync( single );
			else if( !expandedAny )
				_ = viewModel.ShowEntryDetailsAsync( null );
			if( focus )
				groupedList.Focus( FocusState.Programmatic );
			if( scroll )
				groupedList.ScrollIntoView( rows[ 0 ] );
			return;
		}

		flatTable.SetSelectionBatch( rows );
		if( focus )
			flatTable.Focus( FocusState.Programmatic );
		if( scroll )
			flatTable.ScrollIntoView( rows[ 0 ] );
	}

	public void HandleFlatSelectionChanged()
	{
		if( flatTable.IsUpdatingSelection || _suppressEntrySelectionSync )
			return;
		SyncEntryListSelection();
	}

	public void SyncEntryListSelection()
	{
		if( _suppressEntrySelectionSync )
			return;
		List<EntryRow> selected = flatTable.SelectedItems.ExtractSelected<EntryRow>();
		IReadOnlyList<EntryRow> previous = viewModel.SelectedEntries;
		bool sameSingle = selected.Count == 1 && previous is [ { } prev ] && ReferenceEquals( selected[ 0 ], prev );
		bool bothEmpty = selected.Count == 0 && previous.Count == 0;
		viewModel.SelectedEntries = selected;
		if( !sameSingle && !bothEmpty )
			_ = viewModel.ShowEntryDetailsAsync( selected.Count == 1 ? selected[ 0 ] : null );
	}

	public void HandleSorting( TableViewSortingEventArgs e )
	{
		e.Handled = true;
		if( !e.Column.CanSort )
			return;
		string? field = e.Column.SortMemberPath
			?? ( e.Column as TableViewBoundColumn )?.Binding?.Path?.Path
			?? e.Column.Header?.ToString();
		if( !EntryRowKeys.TryGetSortKey( field, out _ ) )
			return;

		foreach( TableViewColumn column in flatTable.Columns.Where( c => c != e.Column ) )
			column.SortDirection = null;

		bool descending = e.Column.SortDirection is SortDirection.Ascending;
		e.Column.SortDirection = descending ? SortDirection.Descending : SortDirection.Ascending;

		_ = viewModel.SortEntriesAsync( field, descending );
	}

	public void HandleGroupedSortColumnClick( object sender )
	{
		if( sender is not FrameworkElement { Tag: string field } )
			return;
		bool descending = viewModel.EntrySort is var (currentField, currentDesc)
			&& string.Equals( currentField, field, StringComparison.Ordinal )
			&& !currentDesc;
		_ = viewModel.SortEntriesAsync( field, descending );
	}

	public void RestoreSortArrow()
	{
		if( viewModel.EntrySort is not var (field, descending) )
			return;
		foreach( TableViewColumn column in flatTable.Columns )
			column.SortDirection = column.SortMemberPath == field
				? descending ? SortDirection.Descending : SortDirection.Ascending
				: null;
	}

	public void HandleGroupedItemClick( ItemClickEventArgs e, DispatcherQueue? dispatcherQueue )
	{
		if( e.ClickedItem is not EntryGroupHeader header )
			return;

		List<EntryRow> keptSelection = [ .. viewModel.SelectedEntries ];
		_pendingHeaderToggle = true;
		void ApplyToggle()
		{
			_pendingHeaderToggle = false;
			if( isLeft() )
				return;
			header.IsExpanded = !header.IsExpanded;
			if( header.IsExpanded )
			{
				_collapsedGroupKeys.Remove( header.DisplayKey );
				_expandedGroupKeys.Add( header.DisplayKey );
			}
			else
			{
				_expandedGroupKeys.Remove( header.DisplayKey );
				_collapsedGroupKeys.Add( header.DisplayKey );
			}
			RefreshGroupedFlatList( keptSelection );
		}

		if( dispatcherQueue is { } queue )
			queue.TryEnqueue( ApplyToggle );
		else
			ApplyToggle();
	}

	public void HandleGroupedSelectionChanged( SelectionChangedEventArgs e )
	{
		if( _syncingGroupedSelection || _pendingHeaderToggle )
			return;

		bool hasAddedHeader = false;
		for( int i = 0; i < e.AddedItems.Count; i++ )
		{
			if( e.AddedItems[ i ] is EntryGroupHeader )
			{
				hasAddedHeader = true;
				break;
			}
		}
		if( hasAddedHeader )
		{
			_syncingGroupedSelection = true;
			try
			{
				List<EntryGroupHeader> headers = groupedList.SelectedItems.ExtractSelected<EntryGroupHeader>();
				foreach( EntryGroupHeader header in headers )
					groupedList.SelectedItems.Remove( header );
				for( int i = 0; i < e.RemovedItems.Count; i++ )
				{
					if( e.RemovedItems[ i ] is EntryRow removedRow && !groupedList.SelectedItems.Contains( removedRow ) )
						groupedList.SelectedItems.Add( removedRow );
				}
			}
			finally
			{
				_syncingGroupedSelection = false;
			}
			return;
		}

		List<EntryGroupHeader> selectedHeaders = groupedList.SelectedItems.ExtractSelected<EntryGroupHeader>();
		if( selectedHeaders.Count > 0 )
		{
			_syncingGroupedSelection = true;
			try
			{
				foreach( EntryGroupHeader header in selectedHeaders )
					groupedList.SelectedItems.Remove( header );
			}
			finally
			{
				_syncingGroupedSelection = false;
			}
		}
		List<EntryRow> selectedRows = groupedList.SelectedItems.ExtractSelected<EntryRow>();
		_groupedUserSelectionVersion++;
		viewModel.SelectedEntries = selectedRows;
		_ = viewModel.ShowEntryDetailsAsync( selectedRows.Count == 1 ? selectedRows[ 0 ] : null );
	}

	public void HandleGroupedRightTapped( RightTappedRoutedEventArgs e )
	{
		if( FindGroupedEntryRow( e.OriginalSource as DependencyObject ) is { } row
			&& !groupedList.SelectedItems.Contains( row ) )
		{
			_syncingGroupedSelection = true;
			try
			{
				groupedList.SelectedItems.Clear();
				groupedList.SelectedItems.Add( row );
			}
			finally
			{
				_syncingGroupedSelection = false;
			}
			_groupedUserSelectionVersion++;
			viewModel.SelectedEntries = new[] { row };
			_ = viewModel.ShowEntryDetailsAsync( row );
		}
		flatTable.ContextFlyout?.ShowAt( groupedList, new FlyoutShowOptions
		{
			Position = e.GetPosition( groupedList ),
		} );
	}

	public void HandleGroupedDoubleTapped( DoubleTappedRoutedEventArgs e )
	{
		if( FindGroupedEntryRow( e.OriginalSource as DependencyObject ) is not null )
			openSelectedEntries();
	}

	public void ExpandAllGroups()
	{
		_groupDefaultCollapsed = false;
		_collapsedGroupKeys.Clear();
		_expandedGroupKeys.Clear();
		foreach( EntryGroupHeader group in _groups )
			group.IsExpanded = true;
		RefreshGroupedFlatList();
	}

	public void CollapseAllGroups()
	{
		_groupDefaultCollapsed = true;
		_collapsedGroupKeys.Clear();
		_expandedGroupKeys.Clear();
		foreach( EntryGroupHeader group in _groups )
			group.IsExpanded = false;
		RefreshGroupedFlatList();
	}

	public void OnRowsReplaced( IReadOnlyDictionary<EntryRow, EntryRow?> replacements )
	{
		IReadOnlyList<EntryRow> selected = viewModel.SelectedEntries;
		if( selected is not { Count: > 0 } )
			return;

		HashSet<EntryRow> currentEntries = [ .. viewModel.Entries ];
		List<EntryRow> target = SelectionRangePlanner.ReconcileSelection( selected, currentEntries, replacements );
		bool changed = target.Count != selected.Count
			|| ( target.Count == 1 && !ReferenceEquals( target[ 0 ], selected[ 0 ] ) );

		if( IsUsingGroupedList )
		{
			_groupedUserSelectionVersion++;
			viewModel.SelectedEntries = target;
			if( target.Count == 0 )
				_ = viewModel.ShowEntryDetailsAsync( null );
			else if( changed )
				_ = viewModel.ShowEntryDetailsAsync( target.Count == 1 ? target[ 0 ] : null );
			return;
		}

		// Sync SelectedEntries directly so callers suppressing SyncEntryListSelection (live watcher batches,
		// sorting) do not retain stale EntryRow references and wipe selection on the subsequent OnGroupingChanged.
		viewModel.SelectedEntries = target;
		if( target.Count == 0 )
		{
			flatTable.SetSelectionBatch( [] );
			_ = viewModel.ShowEntryDetailsAsync( null );
			return;
		}
		SelectEntryRows( target, scroll: false );
		if( changed )
			_ = viewModel.ShowEntryDetailsAsync( target.Count == 1 ? target[ 0 ] : null );
	}

	public void Dispose()
	{
		CtsHelper.CancelAndDispose( ref _groupingCts );
	}

	private EntryRow? FindGroupedEntryRow( DependencyObject? source )
	{
		DependencyObject? current = source;
		while( current is not null && !ReferenceEquals( current, groupedList ) )
		{
			if( current is ListViewItem container )
				return groupedList.ItemFromContainer( container ) as EntryRow;
			if( current is FrameworkElement { DataContext: EntryRow row } )
				return row;
			current = VisualTreeHelper.GetParent( current );
		}
		return null;
	}
}
