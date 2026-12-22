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

using Microsoft.UI.Dispatching;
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
	private const int GroupedInitialSeedCount = 16;
	private const int GroupedSliceSize = 24;
	private const int GroupedSliceBudgetMs = 4;
	private const int GroupedImmediateReplaceThreshold = 200;
	private const int SelectionDetailsDebounceMs = 50;

	private readonly RangeObservableCollection<object> _groupedItems = [];
	private readonly HashSet<string> _collapsedGroupKeys = new( StringComparer.Ordinal );
	private readonly HashSet<string> _expandedGroupKeys = new( StringComparer.Ordinal );
	private readonly List<(TableViewColumn Column, long Token)> _columnWidthCallbacks = [];
	private readonly HashSet<Control> _realizedGroupedContainers = [];
	private HashSet<EntryRow> _alternateGroupedRows = new( ReferenceEqualityComparer.Instance );
	private List<EntryGroupHeader> _groups = [];
	private bool? _groupDefaultCollapsed;
	private bool _syncingGroupedSelection;
	private readonly SuppressionCounter _suppressEntrySelectionSync = new();
	private bool _pendingHeaderToggle;
	private bool _applyingColumns;
	private bool _columnTrackingAttached;
	private bool _groupByFlyoutHooksAttached;
	private int _groupedUserSelectionVersion;
	private CancellationTokenSource? _groupingCts;
	private DispatcherQueueTimer? _selectionDetailsTimer;
	private EntryRow? _pendingDetailEntry;
	private bool _hasPendingDetailEntry;
#if !WINDOWS
	private bool _groupedListWired;
	private Task? _groupingTask;
	private Task? _flatSyncTask;
#endif

	private bool IsUsingGroupedList => GroupedEntryContainer?.Visibility == Visibility.Visible;

	private Task? CurrentGroupingTask {
		get {
#if !WINDOWS
			return _groupingTask;
#else
			return null;
#endif
		}
	}

	private static EntryRow? SingleOrNull( IReadOnlyList<EntryRow> rows ) => rows.Count == 1 ? rows[ 0 ] : null;

#if !WINDOWS
	private bool EnsureGroupedListLoaded()
	{
		ViewModel.IsGroupedListLoaded = true;
		EnsureFound( GroupedEntryContainer, nameof( GroupedEntryContainer ) );
		if( GroupedEntryContainer is null || GroupedEntryList is null )
			return false;
		if( _groupedListWired )
			return true;
		_groupedListWired = true;
		GroupedEntryList.ItemsSource = _groupedItems;
		GroupedEntryList.SelectionChanged += ( _, e ) => HandleGroupedSelectionChanged( e );
		GroupedEntryList.ItemClick += ( _, e ) => HandleGroupedItemClick( e );
		GroupedEntryList.DoubleTapped += ( _, e ) => HandleGroupedDoubleTapped( e );
		GroupedEntryList.RightTapped += ( _, e ) => HandleGroupedRightTapped( e );
		GroupedEntryList.ContainerContentChanging += GroupedEntryList_ContainerContentChanging;
		if( GroupByToolbarFlyout is { } toolbarFlyout )
			toolbarFlyout.Opening += OnGroupByFlyoutOpening;
		return true;
	}
#endif

	private void DisposeEntryList()
	{
		DetachColumns();
		_realizedGroupedContainers.Clear();
		_alternateGroupedRows.Clear();
		CtsHelper.CancelAndDispose( ref _groupingCts );
		CancelPendingSelectionDetails();
	}

	private void ScheduleSelectionDetails( EntryRow? entry )
	{
		if( _left )
			return;
		_pendingDetailEntry = entry;
		_hasPendingDetailEntry = true;
		if( DispatcherQueue is not { } queue ) {
			_hasPendingDetailEntry = false;
			_ = ViewModel.ShowEntryDetailsAsync( entry );
			return;
		}
		if( _selectionDetailsTimer is null ) {
			_selectionDetailsTimer = queue.CreateTimer();
			_selectionDetailsTimer.Interval = TimeSpan.FromMilliseconds( SelectionDetailsDebounceMs );
			_selectionDetailsTimer.IsRepeating = false;
			_selectionDetailsTimer.Tick += OnSelectionDetailsTimerTick;
		}
		_selectionDetailsTimer.Start();
	}

	private void OnSelectionDetailsTimerTick( DispatcherQueueTimer sender, object args )
	{
		if( _left || !_hasPendingDetailEntry )
			return;
		_hasPendingDetailEntry = false;
		EntryRow? entry = _pendingDetailEntry;
		_pendingDetailEntry = null;
		_ = ViewModel.ShowEntryDetailsAsync( entry );
	}

	private void CancelPendingSelectionDetails()
	{
		_hasPendingDetailEntry = false;
		_pendingDetailEntry = null;
		if( _selectionDetailsTimer is { } timer ) {
			timer.Stop();
			timer.Tick -= OnSelectionDetailsTimerTick;
			_selectionDetailsTimer = null;
		}
	}

	private void AttachColumns()
	{
		ApplyColumnSettings();
		SetGroupByFlyoutHooks( attach: true );
	}

	private void ApplyColumnSettings()
	{
		if( this.OdooEntryList is not { } table )
			return;
		if( this._columnWidthCallbacks.Count > 0 ) {
			foreach( (TableViewColumn col, long token) in this._columnWidthCallbacks )
				col.UnregisterPropertyChangedCallback( TableViewColumn.WidthProperty, token );
			this._columnWidthCallbacks.Clear();
		}

		OdooEntryColumns info = UIStorage.ColumnsInfo;
		RowSizing.SetBaseFontSize( table, Math.Clamp( info.FontSize, AccessibilitySettings.MinListFont, AccessibilitySettings.MaxListFont ) );
		RowSizing.SetBaseHeight( table, Math.Clamp( info.RowHeight, AccessibilitySettings.MinRowHeight, AccessibilitySettings.MaxRowHeight ) );
		table.RowDetailsVisibilityMode = TableViewRowDetailsVisibilityMode.Collapsed;
		table.CanFilterColumns = false;
#if WINDOWS
		table.CanGroupColumns = false;
		table.DefaultGroupState = info.GroupCollapsed ? TableViewGroupState.Collapsed : TableViewGroupState.Expanded;
#endif

		bool migratedLegacyColumns = ColumnRules.MigrateLegacyColumns( UIStorage.Columns );

		UiGuards.RunSuppressed( ref _applyingColumns, () => {
			Dictionary<string, OdooEntryColumnID?> defaults = new OdooEntryColumns().Columns;
			bool anyAuto = UIStorage.Columns.Values.Any( static c => c?.Column.AutoSize == true );
			foreach( TableViewColumn column in table.Columns ) {
				if( column.SortMemberPath is not { } property )
					continue;

				ResolvedColumnSpec spec = ColumnRules.ResolveColumn(
					property,
					UIStorage.Columns.GetValueOrDefault( property ),
					defaults.GetValueOrDefault( property ) );
				bool autoSize = spec.AutoSize || ( !anyAuto && property == nameof( EntryRow.Name ) );

				column.Header = spec.Header;
				if( spec.DisplayIndex >= 0 )
					column.Order = spec.DisplayIndex;
				if( autoSize ) {
					column.MinWidth = Math.Max( 180, spec.MinWidth );
					column.Width = new GridLength( 1, GridUnitType.Star );
				} else {
					RowSizing.SetColumnWidth( column, spec.Width );
				}

				long token = column.RegisterPropertyChangedCallback( TableViewColumn.WidthProperty, OnColumnWidthChanged );
				_columnWidthCallbacks.Add( (column, token) );
			}

			if( !_columnTrackingAttached ) {
				table.ColumnReordered += OnColumnsReordered;
				_columnTrackingAttached = true;
			}
		} );

		if( migratedLegacyColumns )
			ViewModel.ScheduleSettingsSave();
	}

	private void SaveColumnSettings()
	{
		if( _applyingColumns || OdooEntryList is not { } table )
			return;

		Dictionary<string, OdooEntryColumnID?> map = UIStorage.Columns;
		for( int i = 0; i < table.Columns.Count; i++ ) {
			TableViewColumn col = table.Columns[ i ];
			if( col.SortMemberPath is { Length: > 0 } property ) {
				ColumnRules.SaveColumnState(
					map, property, col.Header?.ToString(), i, col.Order,
					col.Width.IsStar, col.Width.IsAbsolute, col.Width.Value, col.ActualWidth, col.MinWidth,
					RowSizing.NormalWidth );
			}
		}
	}

	private void DetachColumns()
	{
		if( OdooEntryList is { } table && _columnTrackingAttached ) {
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
		if( OdooEntryList?.ContextFlyout is MenuFlyout contextFlyout ) {
			if( attach )
				contextFlyout.Opening += OnGroupByFlyoutOpening;
			else
				contextFlyout.Opening -= OnGroupByFlyoutOpening;
		}
		if( !attach && GroupByToolbarFlyout is { } toolbarFlyout )
			toolbarFlyout.Opening -= OnGroupByFlyoutOpening;
	}

	private void OnGroupByFlyoutOpening( object? sender, object e )
	{
		bool isToolbar = ReferenceEquals( sender, GroupByToolbarFlyout );
		IList<MenuFlyoutItemBase>? items = isToolbar
			? GroupByToolbarFlyout?.Items
			: EntryGroupBy?.Items;
		if( items is { Count: 0 } ) {
			foreach( string field in EntryRowKeys.Names ) {
				items.Add( new MenuFlyoutItem {
					Text = EntryListRules.FormatGroupFieldLabel( field ),
					Command = this.ViewModel.GroupByCommand,
					CommandParameter = field,
				} );
			}
		}
		if( !isToolbar ) {
			if( !IsUsingGroupedList && OdooEntryList is not null )
				SyncEntryListSelection();
			ViewModel.RefreshEntryContextMenuState();
			UpdateEntryCopyPathTooltips();
			SyncMenuFlyoutEnabledStates( sender as MenuFlyout ?? EntryContextFlyout ?? OdooEntryList?.ContextFlyout as MenuFlyout );
		} else {
			SyncMenuFlyoutEnabledStates( GroupByToolbarFlyout );
		}
	}

	private void UpdateEntryCopyPathTooltips()
	{
		if( EntryCopyRelativePath is null || EntryCopyAbsolutePath is null )
			return;
		IReadOnlyList<EntryRow> selected = ViewModel.SelectedEntries;
		if( selected is [ EntryRow single ] ) {
			IEnumerable<string?> breadcrumbNames = BreadcrumbPath.Select( static item => item.Name );
			ToolTipService.SetToolTip(
				EntryCopyRelativePath,
				PathCopyRules.ResolveEntryRelativePath( single, ViewModel.LastSelectedNodePath, breadcrumbNames ) );
			ToolTipService.SetToolTip(
				EntryCopyAbsolutePath,
				PathCopyRules.ResolveEntryAbsolutePath( single, ViewModel.LastSelectedNodePath, breadcrumbNames ) );
			return;
		}
		int count = selected.Count;
		ToolTipService.SetToolTip(
			EntryCopyRelativePath,
			count > 1 ? $"Copy relative paths for {count} selected entries" : null );
		ToolTipService.SetToolTip(
			EntryCopyAbsolutePath,
			count > 1 ? $"Copy absolute paths for {count} selected entries" : null );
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
		if( args.ItemContainer is not Control container ) {
			return;
		}
		ApplyTableRowStatusBrush( container, args.InRecycleQueue ? null : args.Item as EntryRow );
	}

	private static void ApplyTableRowStatusBrush( Control container, EntryRow? entry )
	{
		if( entry is not null && StatusBrushes.ForTableRow( entry.Status ) is { } brush ) {
			if( !ReferenceEquals( container.Background, brush ) ) {
				container.Background = brush;
			}
		} else if( container.ReadLocalValue( Control.BackgroundProperty ) != DependencyProperty.UnsetValue ) {
			container.ClearValue( Control.BackgroundProperty );
		}
	}

	private void RefreshEntryRowStatusBrushes()
	{
		static void RefreshTable( EntryTableView? table )
		{
			table?.ForEachRealizedRow( static ( row, item ) => ApplyTableRowStatusBrush( row, item as EntryRow ) );
		}

		RefreshTable( this.OdooEntryList );
		RefreshTable( this.HackChangesList );
		RefreshTable( this.OdooChangesList );
	}

	private void GroupedEntryList_ContainerContentChanging( ListViewBase sender, ContainerContentChangingEventArgs args )
	{
		if( args.ItemContainer is not Control container ) {
			return;
		}
		if( args.InRecycleQueue ) {
			this._realizedGroupedContainers.Remove( container );
			if( container.ReadLocalValue( Control.BackgroundProperty ) != DependencyProperty.UnsetValue ) {
				container.ClearValue( Control.BackgroundProperty );
			}
			return;
		}
		this._realizedGroupedContainers.Add( container );
		if( container is ListViewItem listItem ) {
			RowSizing.RefreshListItemIfStale( listItem );
		}
		this.ApplyGroupedRowBackground( container, args.Item as EntryRow, EntryTableView.GetAlternateRowBrush( container ) );
	}

	private void RefreshGroupedAlternateRows()
	{
		if( GroupedEntryList is null || _realizedGroupedContainers.Count == 0 )
			return;
		SolidColorBrush alternateBrush = EntryTableView.GetAlternateRowBrush( GroupedEntryList );
		foreach( Control container in _realizedGroupedContainers )
			ApplyGroupedRowBackground( container, GroupedEntryList.ItemFromContainer( container ) as EntryRow, alternateBrush );
	}

	private void ApplyGroupedRowBackground( Control container, EntryRow? row, SolidColorBrush alternateBrush )
	{
		if( row is not null && _alternateGroupedRows.Contains( row ) ) {
			if( !ReferenceEquals( container.Background, alternateBrush ) )
				container.Background = alternateBrush;
		} else if( container.ReadLocalValue( Control.BackgroundProperty ) != DependencyProperty.UnsetValue ) {
			container.ClearValue( Control.BackgroundProperty );
		}
	}

	private void OnLiveBatchApplying( bool applying )
	{
		if( applying ) {
			this._suppressEntrySelectionSync.Begin();
		} else {
			this._suppressEntrySelectionSync.End();
		}
	}

	private void OnGroupingChanged()
	{
#if WINDOWS
		EntryListGrouping.Apply(
			this.OdooEntryList,
			this.ViewModel.Entries,
			this.ViewModel.ActiveGroupKey,
			this.ViewModel.ActiveGroupFieldName );
		this.RestoreSortArrow();
#else
		bool showGrouped = this.ViewModel.ActiveGroupKey is not null;
		if( showGrouped && !this.EnsureGroupedListLoaded() )
			return;
		if( this.OdooEntryList.IsHitTestVisible == showGrouped )
			this.OdooEntryList.IsHitTestVisible = !showGrouped;
		Visibility flatVisibility = ( !showGrouped ).ToVisibility();
		if( this.OdooEntryList.Visibility != flatVisibility )
			this.OdooEntryList.Visibility = flatVisibility;
		if( this.GroupedEntryContainer is not null ) {
			Visibility groupedVisibility = showGrouped.ToVisibility();
			if( this.GroupedEntryContainer.Visibility != groupedVisibility )
				this.GroupedEntryContainer.Visibility = groupedVisibility;
		}
		if( showGrouped ) {
			this.ViewModel.ClearFlatEntries();
			this.RestoreSortArrow();
			this._groupingTask = this.RebuildGroupedListAsync();
		} else {
			if( this._groupingCts is not null )
				CtsHelper.CancelAndDispose( ref this._groupingCts );
			if( this._groups.Count > 0 )
				this._groups.Clear();
			if( this._alternateGroupedRows.Count > 0 )
				this._alternateGroupedRows.Clear();
			if( this._realizedGroupedContainers.Count > 0 )
				this._realizedGroupedContainers.Clear();
			this._groupedItems.ClearIfNonEmpty();
			this.RestoreSortArrow();
			if( this.ViewModel.FlatEntries.Count != this.ViewModel.Entries.Count ) {
				this._flatSyncTask = this.SyncFlatViewAndSelectionAsync();
			} else if( this.ViewModel.SelectedEntries.Count > 0 || this.OdooEntryList.SelectedItems.Count > 0 ) {
				using IDisposable suppression = this._suppressEntrySelectionSync.Enter();
				this.OdooEntryList.SetSelectionBatch( this.ViewModel.SelectedEntries );
			}
		}
#endif
	}

#if !WINDOWS
	private async Task SyncFlatViewAndSelectionAsync()
	{
		IReadOnlyList<EntryRow> selectedSnapshot = this.ViewModel.SelectedEntries;
		using IDisposable suppression = this._suppressEntrySelectionSync.Enter();
		bool completed = await this.ViewModel.SyncFlatEntriesSlicedAsync();
		if( completed && !this._left && this.ViewModel.ActiveGroupKey is null
			&& ( selectedSnapshot.Count > 0 || this.OdooEntryList.SelectedItems.Count > 0 ) ) {
			this.OdooEntryList.SetSelectionBatch( selectedSnapshot );
		}
	}
#endif

	private async Task RebuildGroupedListAsync()
	{
		if( this._left )
			return;
		if( this.ViewModel.ActiveGroupKey is not { } groupKey ) {
			CtsHelper.CancelAndDispose( ref this._groupingCts );
			this._groups.Clear();
			this._alternateGroupedRows.Clear();
			this._realizedGroupedContainers.Clear();
			this._groupedItems.ClearIfNonEmpty();
			return;
		}

		(CancellationTokenSource _, CancellationTokenSource? linked, CancellationToken token) = CtsHelper.BeginLinked(
			ref this._groupingCts,
			this._leaveCts );
		using CancellationTokenSource? linkedGuard = linked;
		if( token.IsCancellationRequested )
			return;

		if( this.ViewModel.Entries.Count == 0 ) {
			this._groups = [];
			this._alternateGroupedRows = new( ReferenceEqualityComparer.Instance );
			HashSet<EntryRow> emptyPrevSelection = [ .. this.ViewModel.SelectedEntries ];
			this.WithSyncingGroupedSelection( () => this._groupedItems.ClearIfNonEmpty() );
			this.RestoreGroupedSelectionAndDetails( emptyPrevSelection );
			return;
		}

		List<EntryRow> entriesSnapshot = [ .. this.ViewModel.Entries ];
		HashSet<string> collapsedSnapshot = [ .. this._collapsedGroupKeys ];
		HashSet<string> expandedSnapshot = [ .. this._expandedGroupKeys ];
		string activeGroupField = this.ViewModel.ActiveGroupFieldName;
		bool defaultCollapsed = this._groupDefaultCollapsed ?? UIStorage.ColumnsInfo.GroupCollapsed;

		try {
			(List<EntryGroupHeader> Groups, List<object> Flat, HashSet<EntryRow> AlternateRows)? builtResult = await Task.Run( () => {
				if( token.IsCancellationRequested )
					return ((List<EntryGroupHeader> Groups, List<object> Flat, HashSet<EntryRow> AlternateRows)?)null;
				List<EntryGroupHeader> built = EntryListGrouping.BuildGroups(
					entriesSnapshot, groupKey, collapsedSnapshot, defaultCollapsed, expandedSnapshot, activeGroupField );
				if( token.IsCancellationRequested )
					return null;
				return (built, EntryListGrouping.FlattenVisible( built ), EntryListGrouping.CollectAlternateRows( built ));
			}, token );

			if( builtResult is not (List<EntryGroupHeader> groups, List<object> flat, HashSet<EntryRow> alternateRows )
				|| this._left
				|| token.IsCancellationRequested
				|| !ReferenceEquals( this.ViewModel.ActiveGroupKey, groupKey ) ) {
				return;
			}

			this._groups = groups;
			this._alternateGroupedRows = alternateRows;
			int selectionVersionAtStart = this._groupedUserSelectionVersion;
			HashSet<EntryRow> previousSelection = [ .. this.ViewModel.SelectedEntries ];

			bool completed;
			if( flat.Count <= GroupedImmediateReplaceThreshold ) {
				this.WithSyncingGroupedSelection( () => this._groupedItems.ReplaceAll( flat ) );
				completed = !this._left && !token.IsCancellationRequested && this.ViewModel.ActiveGroupKey is not null;
			} else {
				completed = await this._groupedItems.ReplaceSlicedAsync(
					flat, GroupedInitialSeedCount, GroupedSliceSize, GroupedSliceBudgetMs,
					shouldContinue: () => !this._left && this.ViewModel.ActiveGroupKey is not null,
					setUpdateGuard: guard => this._syncingGroupedSelection = guard,
					token: token );
			}

			if( !completed || this._left || token.IsCancellationRequested )
				return;
			if( this._groupedUserSelectionVersion != selectionVersionAtStart )
				previousSelection = [ .. this.ViewModel.SelectedEntries ];
			this.RestoreGroupedSelectionAndDetails( previousSelection );
		} catch( OperationCanceledException ) {
		} catch( ObjectDisposedException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"Grouping entries failed: {ex.Message}", ex );
		}
	}

	private void RefreshGroupedFlatList( IReadOnlyCollection<EntryRow>? selectionToKeep = null )
	{
		CtsHelper.CancelAndDispose( ref this._groupingCts );
		HashSet<EntryRow> previousSelection = [ .. ( selectionToKeep ?? this.ViewModel.SelectedEntries ) ];
		this.WithSyncingGroupedSelection( () => this._groupedItems.ReplaceAll( EntryListGrouping.FlattenVisible( this._groups ) ) );
		this.RestoreGroupedSelectionAndDetails( previousSelection );
	}

	private void RestoreGroupedSelectionAndDetails( HashSet<EntryRow> previousSelection )
	{
		List<EntryRow> restored = [];
		this.WithSyncingGroupedSelection( () => {
			this.ApplyGroupedSelectionIndices( previousSelection, restored );
			if( !EntryListRules.AreSameSelection( this.ViewModel.SelectedEntries, restored ) )
				this.ViewModel.SelectedEntries = restored;
		} );

		if( previousSelection.Count != restored.Count || !previousSelection.SetEquals( restored ) )
			this.ScheduleSelectionDetails( SingleOrNull( restored ) );
	}

	private void CommitGroupedSelection( IReadOnlyList<EntryRow> rows, bool showDetails = true )
	{
		_groupedUserSelectionVersion++;
		ViewModel.SelectedEntries = rows;
		if( showDetails )
			ScheduleSelectionDetails( SingleOrNull( rows ) );
	}

	private void WithSyncingGroupedSelection( Action action )
		=> UiGuards.RunSuppressed( ref _syncingGroupedSelection, action );

	private void ApplyGroupedSelectionIndices( HashSet<EntryRow> targetSet, List<EntryRow> selectedOut )
	{
		if( this.GroupedEntryList is null ) {
			return;
		}
		this.GroupedEntryList.SelectedItems.Clear();
		if( targetSet.Count == 0 ) {
			return;
		}

		for( int i = 0; i < this._groupedItems.Count; i++ ) {
			if( this._groupedItems[ i ] is EntryRow row && targetSet.Contains( row ) ) {
				selectedOut.Add( row );
			}
		}
		if( selectedOut.Count == 0 ) {
			return;
		}

		for( int i = 0; i < selectedOut.Count; i++ ) {
			this.GroupedEntryList.SelectedItems.Add( selectedOut[ i ] );
		}
	}

	private void SetGroupKeyState( EntryGroupHeader header, bool expanded )
	{
		header.IsExpanded = expanded;
		( expanded ? _collapsedGroupKeys : _expandedGroupKeys ).Remove( header.DisplayKey );
		( expanded ? _expandedGroupKeys : _collapsedGroupKeys ).Add( header.DisplayKey );
	}

	internal async Task SelectEntriesForAutomationAsync( IReadOnlyList<EntryRow> rows )
	{
		CancelPendingSelectionDetails();
		if( OdooEntryList is null || ( IsUsingGroupedList && GroupedEntryList is null ) ) {
			ViewModel.SelectedEntries = rows;
			await ViewModel.ShowEntryDetailsAsync( SingleOrNull( rows ) );
			return;
		}

		if( IsUsingGroupedList ) {
#if !WINDOWS
			if( _groupingTask is { IsCompleted: false } pending )
				await pending;
#endif
			HashSet<EntryRow> targetSet = [ .. rows ];
			List<EntryRow> selected = new( rows.Count );
			WithSyncingGroupedSelection( () => {
				ApplyGroupedSelectionIndices( targetSet, selected );
				CommitGroupedSelection( selected.Count > 0 ? selected : rows, showDetails: false );
			} );
		} else {
#if !WINDOWS
			if( _flatSyncTask is { IsCompleted: false } pendingFlat )
				await pendingFlat;
#else
			this.ExpandWinUiGroupsForRows( rows );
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
		if( IsUsingGroupedList ) {
			if( CurrentGroupingTask is { IsCompleted: false } ) {
				CommitGroupedSelection( rows );
				return;
			}

			HashSet<EntryRow> targetSet = [ .. rows ];
			List<(bool IsExpanded, IReadOnlyList<EntryRow> Items)> descriptors = [ .. _groups.Select( static g => (g.IsExpanded, g.Items) ) ];
			List<int> toExpand = SelectionRules.FindGroupIndicesToExpand( descriptors, targetSet );
			for( int i = 0; i < toExpand.Count; i++ )
				SetGroupKeyState( _groups[ toExpand[ i ] ], expanded: true );

			if( toExpand.Count > 0 ) {
				RefreshGroupedFlatList( rows );
			} else {
				List<EntryRow> selected = new( rows.Count );
				WithSyncingGroupedSelection( () => ApplyGroupedSelectionIndices( targetSet, selected ) );
				CommitGroupedSelection( selected, showDetails: false );
			}

			if( ViewModel.SelectedEntries is [ EntryRow single ] )
				ScheduleSelectionDetails( single );
			else if( toExpand.Count == 0 )
				ScheduleSelectionDetails( null );
			FocusAndScroll( GroupedEntryList, rows[ 0 ], focus, scroll );
			return;
		}

#if WINDOWS
		this.ExpandWinUiGroupsForRows( rows );
#endif
		this.OdooEntryList.SetSelectionBatch( rows );
		FocusAndScroll( this.OdooEntryList, rows[ 0 ], focus, scroll );
	}

#if WINDOWS
	private void ExpandWinUiGroupsForRows( IReadOnlyList<EntryRow> rows )
	{
		if( rows.Count == 0 || this.OdooEntryList is null || !this.OdooEntryList.IsGrouped
			|| this.ViewModel.ActiveGroupKey is not { } groupKey ) {
			return;
		}

		string activeGroupField = this.ViewModel.ActiveGroupFieldName;
		HashSet<string> pendingKeys = new( StringComparer.Ordinal );
		for( int i = 0; i < rows.Count; i++ ) {
			pendingKeys.Add( EntryListGrouping.FormatGroupKey( groupKey( rows[ i ] ), activeGroupField ) );
		}

		// Expanding a TableViewGroupInfo rebuilds CollectionGroups, so re-read after each expand.
		int guard = pendingKeys.Count;
		while( pendingKeys.Count > 0 && guard-- > 0 ) {
			if( this.OdooEntryList.CollectionView?.CollectionGroups is not { Count: > 0 } groups ) {
				break;
			}
			TableViewGroupInfo? toExpand = null;
			string? matchedKey = null;
			for( int i = 0; i < groups.Count; i++ ) {
				if( groups[ i ] is ICollectionViewGroup { Group: TableViewGroupInfo info }
					&& info.Key is string key
					&& pendingKeys.Contains( key ) ) {
					matchedKey = key;
					if( !info.IsExpanded ) {
						toExpand = info;
						break;
					}
				}
			}
			if( toExpand is null ) {
				break;
			}
			pendingKeys.Remove( matchedKey! );
			toExpand.IsExpanded = true;
		}
	}
#endif

	private static void FocusAndScroll( ListViewBase list, object item, bool focus, bool scroll )
	{
		if( focus )
			list.Focus( FocusState.Programmatic );
		if( scroll )
			list.ScrollIntoView( item );
	}

	private void HandleFlatSelectionChanged()
	{
		if( !OdooEntryList.IsUpdatingSelection && !this._suppressEntrySelectionSync.IsSuppressed )
			SyncEntryListSelection();
	}

	private void SyncEntryListSelection()
	{
		if( this._suppressEntrySelectionSync.IsSuppressed )
			return;
		List<EntryRow> selected = this.OdooEntryList.SelectedItems.ExtractSelected<EntryRow>();
		IReadOnlyList<EntryRow> previous = this.ViewModel.SelectedEntries;
		if( EntryListRules.AreSameSelection( previous, selected ) )
			return;
		bool sameSingle = selected.Count == 1 && previous is [ { } prev ] && ReferenceEquals( selected[ 0 ], prev );
		bool bothEmpty = selected.Count == 0 && previous.Count == 0;
		this.ViewModel.SelectedEntries = selected;
		if( !sameSingle && !bothEmpty )
			this.ScheduleSelectionDetails( SingleOrNull( selected ) );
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

		foreach( TableViewColumn column in this.OdooEntryList.Columns ) {
			if( column != e.Column && column.SortDirection is not null )
				column.SortDirection = null;
		}
		bool descending = e.Column.SortDirection is SortDirection.Ascending;
		e.Column.SortDirection = descending ? SortDirection.Descending : SortDirection.Ascending;
		_ = this.ViewModel.SortEntriesAsync( field, descending );
	}

	private void GroupedSortColumn_Click( object sender, RoutedEventArgs e )
	{
		if( sender is not FrameworkElement { Tag: string field } )
			return;
		bool descending = this.ViewModel.EntrySort is (string currentField, bool currentDesc)
			&& string.Equals( currentField, field, StringComparison.Ordinal )
			&& !currentDesc;
		_ = this.ViewModel.SortEntriesAsync( field, descending );
		this.RestoreSortArrow();
	}

	private void RestoreSortArrow()
	{
		(string Field, bool Descending)? sort = this.ViewModel.EntrySort;
		if( sort is (string field, bool descending ) ) {
			SortDirection targetDirection = descending ? SortDirection.Descending : SortDirection.Ascending;
			foreach( TableViewColumn column in this.OdooEntryList.Columns ) {
				SortDirection? desired = string.Equals( column.SortMemberPath, field, StringComparison.Ordinal )
					? targetDirection
					: null;
				if( column.SortDirection != desired )
					column.SortDirection = desired;
			}
		}
		if( this.GroupedSortHeaderGrid is null )
			return;
		foreach( UIElement child in this.GroupedSortHeaderGrid.Children ) {
			if( child is not Button { Tag: string colField } btn )
				continue;
			string label = EntryListRules.FormatGroupFieldLabel( colField );
			bool active = sort is (string activeField, _) && string.Equals( activeField, colField, StringComparison.Ordinal );
			string desiredContent = active ? $"{label} {( sort!.Value.Descending ? "▼" : "▲" )}" : label;
			Windows.UI.Text.FontWeight desiredWeight = active
				? Microsoft.UI.Text.FontWeights.SemiBold
				: Microsoft.UI.Text.FontWeights.Medium;
			if( !string.Equals( btn.Content as string, desiredContent, StringComparison.Ordinal ) )
				btn.Content = desiredContent;
			if( btn.FontWeight.Weight != desiredWeight.Weight )
				btn.FontWeight = desiredWeight;
		}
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
		if( hasAddedHeader || selectedHeaders.Count > 0 ) {
			WithSyncingGroupedSelection( () => {
				foreach( EntryGroupHeader header in selectedHeaders )
					GroupedEntryList.SelectedItems.Remove( header );
				if( hasAddedHeader ) {
					foreach( object removed in e.RemovedItems ) {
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
			&& !GroupedEntryList.SelectedItems.Contains( row ) ) {
			WithSyncingGroupedSelection( () => {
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
		IReadOnlyList<EntryRow> selected = this.ViewModel.SelectedEntries;
		if( selected is not { Count: > 0 } )
			return;

		HashSet<EntryRow> currentEntries = [ .. this.ViewModel.Entries ];
		List<EntryRow> target = SelectionRules.ReconcileSelection( selected, currentEntries, replacements );
		bool detailsChanged = target.Count != selected.Count
			|| ( target.Count == 1 && !EntryListRules.AreRowEquivalent( selected[ 0 ], target[ 0 ] ) );

		if( this.IsUsingGroupedList ) {
			this.CommitGroupedSelection( target, showDetails: target.Count == 0 || detailsChanged );
			return;
		}

		if( !EntryListRules.AreSameSelection( selected, target ) )
			this.ViewModel.SelectedEntries = target;

		using( this._suppressEntrySelectionSync.Enter() ) {
			if( target.Count == 0 )
				this.OdooEntryList.SetSelectionBatch( [] );
			else
				this.SelectEntryRows( target, scroll: false );
		}

		if( target.Count == 0 )
			this.ScheduleSelectionDetails( null );
		else if( detailsChanged )
			this.ScheduleSelectionDetails( SingleOrNull( target ) );
	}

	private EntryRow? FindGroupedEntryRow( DependencyObject? source )
	{
		for( DependencyObject? current = source;
			current is not null && !ReferenceEquals( current, GroupedEntryList );
			current = VisualTreeHelper.GetParent( current ) ) {
			if( current is ListViewItem container )
				return GroupedEntryList.ItemFromContainer( container ) as EntryRow;
			if( current is FrameworkElement { DataContext: EntryRow row } )
				return row;
		}
		return null;
	}
}