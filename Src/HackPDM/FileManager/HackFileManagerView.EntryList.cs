using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Storage;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using WinUI.TableView;

namespace HackPDM.FileManager;

public sealed partial class HackFileManagerView
{
	private const int GroupedInitialSeedCount = 3;
	private const int GroupedSliceSize = 3;
	private const int GroupedSliceBudgetMs = 3;

	private readonly RangeObservableCollection<object> _groupedItems = [];
	private readonly HashSet<string> _collapsedGroupKeys = new( StringComparer.Ordinal );
	private readonly HashSet<string> _expandedGroupKeys = new( StringComparer.Ordinal );
	private readonly List<(TableViewColumn Column, long Token)> _columnWidthCallbacks = [];
	private List<EntryGroupHeader> _groups = [];
	private bool? _groupDefaultCollapsed;
	private bool _syncingGroupedSelection;
	private bool _suppressEntrySelectionSync;
	private bool _pendingHeaderToggle;
	private bool _applyingColumns;
	private bool _columnTrackingAttached;
	private bool _groupByFlyoutsPopulated;
	private bool _groupByFlyoutHooksAttached;
	private int _groupedUserSelectionVersion;
	private CancellationTokenSource? _groupingCts;
#if !WINDOWS
	private Task? _groupingTask;
	private Task? _flatSyncTask;
#endif

	private bool IsUsingGroupedList => GroupedEntryContainer?.Visibility == Visibility.Visible;

	private Task? CurrentGroupingTask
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

	private static EntryRow? SingleOrNull( IReadOnlyList<EntryRow> rows ) => rows.Count == 1 ? rows[ 0 ] : null;

	private void InitializeEntryList()
	{
		GroupedEntryList.ItemsSource = _groupedItems;
#if !WINDOWS
		OdooEntryList.ItemsSource = ViewModel.FlatEntries;
#endif
	}

	private void DisposeEntryList()
	{
		DetachColumns();
		CtsHelper.CancelAndDispose( ref _groupingCts );
	}

	private void AttachColumns()
	{
		ApplyColumnSettings();
		SetGroupByFlyoutHooks( attach: true );
	}

	private void ApplyColumnSettings()
	{
		if( OdooEntryList is not { } table )
			return;

		OdooEntryColumns info = UIStorage.ColumnsInfo;
		RowSizing.SetBaseFontSize( table, Math.Clamp( info.FontSize, 10, 14 ) );
		RowSizing.SetBaseHeight( table, Math.Clamp( info.RowHeight, 24, 48 ) );
		table.RowDetailsVisibilityMode = info.GroupCollapsed
			? TableViewRowDetailsVisibilityMode.VisibleWhenSelected
			: TableViewRowDetailsVisibilityMode.Collapsed;
#if WINDOWS
		table.DefaultGroupState = info.GroupCollapsed ? TableViewGroupState.Collapsed : TableViewGroupState.Expanded;
#endif

		_applyingColumns = true;
		try
		{
			Dictionary<string, OdooEntryColumnID?> defaults = new OdooEntryColumns().Columns;
			foreach( TableViewColumn column in table.Columns )
			{
				if( column.SortMemberPath is not { } property )
					continue;

				ResolvedColumnSpec spec = ColumnRules.ResolveColumn(
					property,
					UIStorage.Columns.GetValueOrDefault( property ),
					defaults.GetValueOrDefault( property ) );

				column.Header = spec.Header;
				if( spec.DisplayIndex >= 0 )
					column.Order = spec.DisplayIndex;
				if( spec.AutoSize )
				{
					column.MinWidth = spec.MinWidth;
					column.Width = new GridLength( 1, GridUnitType.Star );
				}
				else
				{
					RowSizing.SetColumnWidth( column, spec.Width );
				}

				long token = column.RegisterPropertyChangedCallback( TableViewColumn.WidthProperty, OnColumnWidthChanged );
				_columnWidthCallbacks.Add( (column, token) );
			}

			if( !_columnTrackingAttached )
			{
				table.ColumnReordered += OnColumnsReordered;
				_columnTrackingAttached = true;
			}
		}
		finally
		{
			_applyingColumns = false;
		}
	}

	private void SaveColumnSettings()
	{
		if( _applyingColumns || OdooEntryList is not { } table )
			return;

		Dictionary<string, OdooEntryColumnID?> map = UIStorage.Columns;
		for( int i = 0; i < table.Columns.Count; i++ )
		{
			TableViewColumn col = table.Columns[ i ];
			if( col.SortMemberPath is { Length: > 0 } property )
			{
				ColumnRules.SaveColumnState(
					map, property, col.Header?.ToString(), i, col.Order,
					col.Width.IsStar, col.Width.IsAbsolute, col.Width.Value, col.ActualWidth, col.MinWidth,
					RowSizing.NormalWidth );
			}
		}
	}

	private void DetachColumns()
	{
		if( OdooEntryList is { } table && _columnTrackingAttached )
		{
			table.ColumnReordered -= OnColumnsReordered;
			_columnTrackingAttached = false;
		}
		SetGroupByFlyoutHooks( attach: false );
		foreach( (TableViewColumn col, long token) in _columnWidthCallbacks )
			col.UnregisterPropertyChangedCallback( TableViewColumn.WidthProperty, token );
		_columnWidthCallbacks.Clear();
	}

	private void SetGroupByFlyoutHooks( bool attach )
	{
		if( _groupByFlyoutHooksAttached == attach )
			return;
		_groupByFlyoutHooksAttached = attach;
		if( OdooEntryList?.ContextFlyout is MenuFlyout contextFlyout )
		{
			if( attach )
				contextFlyout.Opening += OnGroupByFlyoutOpening;
			else
				contextFlyout.Opening -= OnGroupByFlyoutOpening;
		}
		if( GroupByToolbarFlyout is { } toolbarFlyout )
		{
			if( attach )
				toolbarFlyout.Opening += OnGroupByFlyoutOpening;
			else
				toolbarFlyout.Opening -= OnGroupByFlyoutOpening;
		}
	}

	private void OnGroupByFlyoutOpening( object? sender, object e )
	{
		if( _groupByFlyoutsPopulated || EntryGroupBy is null || GroupByToolbarFlyout is null )
			return;
		_groupByFlyoutsPopulated = true;
		foreach( string field in EntryRowKeys.Names )
		{
			EntryGroupBy.Items.Add( new MenuFlyoutItem { Text = field, Command = ViewModel.GroupByCommand, CommandParameter = field } );
			GroupByToolbarFlyout.Items.Add( new MenuFlyoutItem { Text = field, Command = ViewModel.GroupByCommand, CommandParameter = field } );
		}
	}

	private void OnColumnWidthChanged( DependencyObject sender, DependencyProperty dp ) => PersistColumnChanges();
	private void OnColumnsReordered( object? sender, TableViewColumnReorderedEventArgs e ) => PersistColumnChanges();

	private void PersistColumnChanges()
	{
		if( _applyingColumns || _left )
			return;
		SaveColumnSettings();
		ViewModel.ScheduleSettingsSave();
	}

	private void EntryTable_ContainerContentChanging( ListViewBase sender, ContainerContentChangingEventArgs args )
	{
		if( args.ItemContainer is not Control container )
			return;
		if( !args.InRecycleQueue && args.Item is EntryRow entry && StatusBrushes.ForTableRow( entry.Status ) is { } brush )
			container.Background = brush;
		else
			container.ClearValue( Control.BackgroundProperty );
	}

	private void OnLiveBatchApplying( bool applying ) => _suppressEntrySelectionSync = applying;

	private void OnGroupingChanged()
	{
#if WINDOWS
		EntryListGrouping.Apply( OdooEntryList, ViewModel.Entries, ViewModel.ActiveGroupKey );
#else
		bool showGrouped = ViewModel.ActiveGroupKey is not null;
		OdooEntryList.IsHitTestVisible = !showGrouped;
		OdooEntryList.Visibility = ( !showGrouped ).ToVisibility();
		GroupedEntryContainer.Visibility = showGrouped.ToVisibility();
		if( showGrouped )
		{
			ViewModel.ClearFlatEntries();
			_groupingTask = RebuildGroupedListAsync();
		}
		else
		{
			CtsHelper.CancelAndDispose( ref _groupingCts );
			_groups.Clear();
			_groupedItems.ClearIfNonEmpty();
			RestoreSortArrow();
			if( ViewModel.FlatEntries.Count != ViewModel.Entries.Count )
				_flatSyncTask = SyncFlatViewAndSelectionAsync();
			else if( ViewModel.SelectedEntries.Count > 0 || OdooEntryList.SelectedItems.Count > 0 )
				OdooEntryList.SetSelectionBatch( ViewModel.SelectedEntries );
		}
#endif
	}

#if !WINDOWS
	private async Task SyncFlatViewAndSelectionAsync()
	{
		IReadOnlyList<EntryRow> selectedSnapshot = ViewModel.SelectedEntries;
		_suppressEntrySelectionSync = true;
		try
		{
			await ViewModel.SyncFlatEntriesSlicedAsync();
			if( !_left && ViewModel.ActiveGroupKey is null
				&& ( selectedSnapshot.Count > 0 || OdooEntryList.SelectedItems.Count > 0 ) )
			{
				OdooEntryList.SetSelectionBatch( selectedSnapshot );
			}
		}
		finally
		{
			_suppressEntrySelectionSync = false;
		}
	}
#endif

	private async Task RebuildGroupedListAsync()
	{
		if( _left )
			return;
		if( ViewModel.ActiveGroupKey is not { } groupKey )
		{
			CtsHelper.CancelAndDispose( ref _groupingCts );
			_groups.Clear();
			_groupedItems.ClearIfNonEmpty();
			return;
		}

		var (_, linked, token) = CtsHelper.BeginLinked( ref _groupingCts, _leaveCts );
		using CancellationTokenSource? linkedGuard = linked;
		if( token.IsCancellationRequested )
			return;

		List<EntryRow> entriesSnapshot = [ .. ViewModel.Entries ];
		HashSet<string> collapsedSnapshot = [ .. _collapsedGroupKeys ];
		HashSet<string> expandedSnapshot = [ .. _expandedGroupKeys ];
		bool defaultCollapsed = _groupDefaultCollapsed ?? UIStorage.ColumnsInfo.GroupCollapsed;

		try
		{
			(List<EntryGroupHeader> groups, List<object> flat) = await Task.Run( () =>
			{
				token.ThrowIfCancellationRequested();
				List<EntryGroupHeader> built = EntryListGrouping.BuildGroups(
					entriesSnapshot, groupKey, collapsedSnapshot, defaultCollapsed, expandedSnapshot );
				token.ThrowIfCancellationRequested();
				return (built, EntryListGrouping.FlattenVisible( built ));
			}, token );

			if( _left || token.IsCancellationRequested || !ReferenceEquals( ViewModel.ActiveGroupKey, groupKey ) )
				return;

			_groups = groups;
			int selectionVersionAtStart = _groupedUserSelectionVersion;
			HashSet<EntryRow> previousSelection = [ .. ViewModel.SelectedEntries ];

			bool completed = await _groupedItems.ReplaceSlicedAsync(
				flat, GroupedInitialSeedCount, GroupedSliceSize, GroupedSliceBudgetMs,
				shouldContinue: () => !_left && ViewModel.ActiveGroupKey is not null,
				setUpdateGuard: guard => _syncingGroupedSelection = guard,
				token: token );

			if( !completed || _left || token.IsCancellationRequested )
				return;
			if( _groupedUserSelectionVersion != selectionVersionAtStart )
				previousSelection = [ .. ViewModel.SelectedEntries ];
			RestoreGroupedSelectionAndDetails( previousSelection );
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( "FileManager", $"Grouping entries failed: {ex.Message}", ex );
		}
	}

	private void RefreshGroupedFlatList( IReadOnlyCollection<EntryRow>? selectionToKeep = null )
	{
		HashSet<EntryRow> previousSelection = [ .. ( selectionToKeep ?? ViewModel.SelectedEntries ) ];
		WithSyncingGroupedSelection( () => _groupedItems.ReplaceAll( EntryListGrouping.FlattenVisible( _groups ) ) );
		RestoreGroupedSelectionAndDetails( previousSelection );
	}

	private void RestoreGroupedSelectionAndDetails( HashSet<EntryRow> previousSelection )
	{
		List<EntryRow> restored = [];
		WithSyncingGroupedSelection( () =>
		{
			ApplyGroupedSelectionIndices( previousSelection, restored );
			ViewModel.SelectedEntries = restored;
		} );

		if( previousSelection.Count != restored.Count || !previousSelection.SetEquals( restored ) )
			_ = ViewModel.ShowEntryDetailsAsync( SingleOrNull( restored ) );
	}

	private void CommitGroupedSelection( IReadOnlyList<EntryRow> rows, bool showDetails = true )
	{
		_groupedUserSelectionVersion++;
		ViewModel.SelectedEntries = rows;
		if( showDetails )
			_ = ViewModel.ShowEntryDetailsAsync( SingleOrNull( rows ) );
	}

	private void WithSyncingGroupedSelection( Action action )
	{
		_syncingGroupedSelection = true;
		try
		{
			action();
		}
		finally
		{
			_syncingGroupedSelection = false;
		}
	}

	private void ApplyGroupedSelectionIndices( HashSet<EntryRow> targetSet, List<EntryRow> selectedOut )
	{
		GroupedEntryList.SelectedItems.Clear();
		if( targetSet.Count == 0 )
			return;

#if WINDOWS
		List<int> matchedIndices = new( Math.Min( targetSet.Count, _groupedItems.Count ) );
#endif
		for( int i = 0; i < _groupedItems.Count; i++ )
		{
			if( _groupedItems[ i ] is EntryRow row && targetSet.Contains( row ) )
			{
#if WINDOWS
				matchedIndices.Add( i );
#endif
				selectedOut.Add( row );
			}
		}
		if( selectedOut.Count == 0 )
			return;

#if WINDOWS
		foreach( IndexRange range in SelectionRules.ComputeContiguousRanges( matchedIndices ) )
		{
			if( range.Length > 1 )
				GroupedEntryList.SelectRange( new ItemIndexRange( range.Start, (uint)range.Length ) );
			else
				GroupedEntryList.SelectedItems.Add( _groupedItems[ range.Start ] );
		}
#else
		for( int i = 0; i < selectedOut.Count; i++ )
			GroupedEntryList.SelectedItems.Add( selectedOut[ i ] );
#endif
	}

	private void SetGroupKeyState( EntryGroupHeader header, bool expanded )
	{
		header.IsExpanded = expanded;
		( expanded ? _collapsedGroupKeys : _expandedGroupKeys ).Remove( header.DisplayKey );
		( expanded ? _expandedGroupKeys : _collapsedGroupKeys ).Add( header.DisplayKey );
	}

	internal async Task SelectEntriesForAutomationAsync( IReadOnlyList<EntryRow> rows )
	{
		if( OdooEntryList is null || GroupedEntryList is null )
		{
			ViewModel.SelectedEntries = rows;
			await ViewModel.ShowEntryDetailsAsync( SingleOrNull( rows ) );
			return;
		}

		if( ViewModel.IsGroupingEnabled )
		{
#if !WINDOWS
			if( _groupingTask is { IsCompleted: false } pending )
				await pending;
#endif
			HashSet<EntryRow> targetSet = [ .. rows ];
			List<EntryRow> selected = new( rows.Count );
			WithSyncingGroupedSelection( () =>
			{
				ApplyGroupedSelectionIndices( targetSet, selected );
				CommitGroupedSelection( selected.Count > 0 ? selected : rows, showDetails: false );
			} );
		}
		else
		{
#if !WINDOWS
			if( _flatSyncTask is { IsCompleted: false } pendingFlat )
				await pendingFlat;
#endif
			OdooEntryList.SetSelectionBatch( rows );
			if( ViewModel.SelectedEntries.Count != rows.Count )
				ViewModel.SelectedEntries = rows;
		}
		await ViewModel.ShowEntryDetailsAsync( SingleOrNull( ViewModel.SelectedEntries ) );
	}

	private void SelectEntryRows( IReadOnlyList<EntryRow> rows, bool focus = false, bool scroll = true )
	{
		if( rows.Count == 0 )
			return;
		if( IsUsingGroupedList )
		{
			if( CurrentGroupingTask is { IsCompleted: false } )
			{
				CommitGroupedSelection( rows );
				return;
			}

			HashSet<EntryRow> targetSet = [ .. rows ];
			List<(bool IsExpanded, IReadOnlyList<EntryRow> Items)> descriptors = [ .. _groups.Select( static g => (g.IsExpanded, g.Items) ) ];
			List<int> toExpand = SelectionRules.FindGroupIndicesToExpand( descriptors, targetSet );
			for( int i = 0; i < toExpand.Count; i++ )
				SetGroupKeyState( _groups[ toExpand[ i ] ], expanded: true );

			if( toExpand.Count > 0 )
			{
				RefreshGroupedFlatList( rows );
			}
			else
			{
				List<EntryRow> selected = new( rows.Count );
				WithSyncingGroupedSelection( () => ApplyGroupedSelectionIndices( targetSet, selected ) );
				CommitGroupedSelection( selected, showDetails: false );
			}

			if( ViewModel.SelectedEntries is [ EntryRow single ] )
				_ = ViewModel.ShowEntryDetailsAsync( single );
			else if( toExpand.Count == 0 )
				_ = ViewModel.ShowEntryDetailsAsync( null );
			FocusAndScroll( GroupedEntryList, rows[ 0 ], focus, scroll );
			return;
		}

		OdooEntryList.SetSelectionBatch( rows );
		FocusAndScroll( OdooEntryList, rows[ 0 ], focus, scroll );
	}

	private static void FocusAndScroll( ListViewBase list, object item, bool focus, bool scroll )
	{
		if( focus )
			list.Focus( FocusState.Programmatic );
		if( scroll )
			list.ScrollIntoView( item );
	}

	private void HandleFlatSelectionChanged()
	{
		if( !OdooEntryList.IsUpdatingSelection && !_suppressEntrySelectionSync )
			SyncEntryListSelection();
	}

	private void SyncEntryListSelection()
	{
		if( _suppressEntrySelectionSync )
			return;
		List<EntryRow> selected = OdooEntryList.SelectedItems.ExtractSelected<EntryRow>();
		IReadOnlyList<EntryRow> previous = ViewModel.SelectedEntries;
		bool sameSingle = selected.Count == 1 && previous is [ { } prev ] && ReferenceEquals( selected[ 0 ], prev );
		bool bothEmpty = selected.Count == 0 && previous.Count == 0;
		ViewModel.SelectedEntries = selected;
		if( !sameSingle && !bothEmpty )
			_ = ViewModel.ShowEntryDetailsAsync( SingleOrNull( selected ) );
	}

	private void HandleEntrySorting( TableViewSortingEventArgs e )
	{
		e.Handled = true;
		if( !e.Column.CanSort )
			return;
		string? field = e.Column.SortMemberPath
			?? ( e.Column as TableViewBoundColumn )?.Binding?.Path?.Path
			?? e.Column.Header?.ToString();
		if( !EntryRowKeys.TryGetSortKey( field, out _ ) )
			return;

		foreach( TableViewColumn column in OdooEntryList.Columns )
		{
			if( column != e.Column )
				column.SortDirection = null;
		}
		bool descending = e.Column.SortDirection is SortDirection.Ascending;
		e.Column.SortDirection = descending ? SortDirection.Descending : SortDirection.Ascending;
		_ = ViewModel.SortEntriesAsync( field, descending );
	}

	private void GroupedSortColumn_Click( object sender, RoutedEventArgs e )
	{
		if( sender is not FrameworkElement { Tag: string field } )
			return;
		bool descending = ViewModel.EntrySort is var (currentField, currentDesc)
			&& string.Equals( currentField, field, StringComparison.Ordinal )
			&& !currentDesc;
		_ = ViewModel.SortEntriesAsync( field, descending );
	}

	private void RestoreSortArrow()
	{
		if( ViewModel.EntrySort is not var (field, descending) )
			return;
		foreach( TableViewColumn column in OdooEntryList.Columns )
			column.SortDirection = column.SortMemberPath == field
				? ( descending ? SortDirection.Descending : SortDirection.Ascending )
				: null;
	}

	private void HandleGroupedItemClick( ItemClickEventArgs e )
	{
		if( e.ClickedItem is not EntryGroupHeader header )
			return;

		List<EntryRow> keptSelection = [ .. ViewModel.SelectedEntries ];
		_pendingHeaderToggle = true;
		void ApplyToggle()
		{
			_pendingHeaderToggle = false;
			if( _left )
				return;
			SetGroupKeyState( header, !header.IsExpanded );
			RefreshGroupedFlatList( keptSelection );
		}

		if( DispatcherQueue is { } queue )
			queue.TryEnqueue( ApplyToggle );
		else
			ApplyToggle();
	}

	private void HandleGroupedSelectionChanged( SelectionChangedEventArgs e )
	{
		if( _syncingGroupedSelection || _pendingHeaderToggle )
			return;

		bool hasAddedHeader = e.AddedItems.Any( static i => i is EntryGroupHeader );
		List<EntryGroupHeader> selectedHeaders = GroupedEntryList.SelectedItems.ExtractSelected<EntryGroupHeader>();
		if( hasAddedHeader || selectedHeaders.Count > 0 )
		{
			WithSyncingGroupedSelection( () =>
			{
				foreach( EntryGroupHeader header in selectedHeaders )
					GroupedEntryList.SelectedItems.Remove( header );
				if( hasAddedHeader )
				{
					foreach( object removed in e.RemovedItems )
					{
						if( removed is EntryRow removedRow && !GroupedEntryList.SelectedItems.Contains( removedRow ) )
							GroupedEntryList.SelectedItems.Add( removedRow );
					}
				}
			} );
			if( hasAddedHeader )
				return;
		}

		CommitGroupedSelection( GroupedEntryList.SelectedItems.ExtractSelected<EntryRow>() );
	}

	private void HandleGroupedRightTapped( RightTappedRoutedEventArgs e )
	{
		if( FindGroupedEntryRow( e.OriginalSource as DependencyObject ) is { } row
			&& !GroupedEntryList.SelectedItems.Contains( row ) )
		{
			WithSyncingGroupedSelection( () =>
			{
				GroupedEntryList.SelectedItems.Clear();
				GroupedEntryList.SelectedItems.Add( row );
			} );
			CommitGroupedSelection( [ row ] );
		}
		OdooEntryList.ContextFlyout?.ShowAt( GroupedEntryList, new FlyoutShowOptions { Position = e.GetPosition( GroupedEntryList ) } );
	}

	private void HandleGroupedDoubleTapped( DoubleTappedRoutedEventArgs e )
	{
		if( FindGroupedEntryRow( e.OriginalSource as DependencyObject ) is not null )
			OpenSelectedEntries();
	}

	private void ExpandAllGroups_Click( object sender, RoutedEventArgs e ) => SetAllGroupsExpanded( true );
	private void CollapseAllGroups_Click( object sender, RoutedEventArgs e ) => SetAllGroupsExpanded( false );

	private void SetAllGroupsExpanded( bool expanded )
	{
		_groupDefaultCollapsed = !expanded;
		_collapsedGroupKeys.Clear();
		_expandedGroupKeys.Clear();
		foreach( EntryGroupHeader group in _groups )
			group.IsExpanded = expanded;
		RefreshGroupedFlatList();
	}

	private void OnRowsReplaced( IReadOnlyDictionary<EntryRow, EntryRow?> replacements )
	{
		IReadOnlyList<EntryRow> selected = ViewModel.SelectedEntries;
		if( selected is not { Count: > 0 } )
			return;

		HashSet<EntryRow> currentEntries = [ .. ViewModel.Entries ];
		List<EntryRow> target = SelectionRules.ReconcileSelection( selected, currentEntries, replacements );
		bool changed = target.Count != selected.Count
			|| ( target.Count == 1 && !ReferenceEquals( target[ 0 ], selected[ 0 ] ) );

		if( IsUsingGroupedList )
		{
			CommitGroupedSelection( target, showDetails: target.Count == 0 || changed );
			return;
		}

		ViewModel.SelectedEntries = target;
		if( target.Count == 0 )
		{
			OdooEntryList.SetSelectionBatch( [] );
			_ = ViewModel.ShowEntryDetailsAsync( null );
			return;
		}
		SelectEntryRows( target, scroll: false );
		if( changed )
			_ = ViewModel.ShowEntryDetailsAsync( SingleOrNull( target ) );
	}

	private EntryRow? FindGroupedEntryRow( DependencyObject? source )
	{
		for( DependencyObject? current = source;
			current is not null && !ReferenceEquals( current, GroupedEntryList );
			current = VisualTreeHelper.GetParent( current ) )
		{
			if( current is ListViewItem container )
				return GroupedEntryList.ItemFromContainer( container ) as EntryRow;
			if( current is FrameworkElement { DataContext: EntryRow row } )
				return row;
		}
		return null;
	}
}
