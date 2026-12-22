using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;

using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

using Windows.Foundation.Collections;
using Windows.System;
using Windows.UI;

using WinUI.TableView;

using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace HackPDM.Controls;

/// <summary>
/// <see cref="TableView"/> subclass with deterministic, visual-tree-based row selection and custom row highlights
/// on Uno Skia and WinUI 3 (bypassing WinUI.TableView's stale-coordinate drag selection).
/// </summary>
public sealed partial class EntryTableView : TableView
{
	private sealed class RowHighlightHost
	{
		public readonly Border AlternateStripe = new()
		{
			IsHitTestVisible = false,
			HorizontalAlignment = HorizontalAlignment.Stretch,
			VerticalAlignment = VerticalAlignment.Stretch,
			Visibility = Visibility.Collapsed,
		};

		public readonly Rectangle Indicator = new()
		{
			IsHitTestVisible = false,
			Width = 3,
			Height = 14,
			RadiusX = 1.5,
			RadiusY = 1.5,
			HorizontalAlignment = HorizontalAlignment.Left,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new( 2, 0, 0, 0 ),
			Visibility = Visibility.Collapsed,
		};

		public readonly Border Overlay;
		public bool IsAttached;
		public TableViewRowPresenter? AttachedPresenter;
		public Grid? AttachedGrid;
		public RoutedEventHandler? PresenterUnloadedHandler;
		public bool DeferredHooked;
		public int DeferredGeneration;
		public int DeferredRetries;
		public RoutedEventHandler? LoadedHandler;
		public SizeChangedEventHandler? SizeChangedHandler;
		public EventHandler<object>? LayoutHandler;
		public object? PendingItem;
		public int PendingItemIndex = -1;
		public bool? AppliedSelected;
		public bool? AppliedHovered;
		public bool? AppliedAlternate;
		public HighlightPalette? AppliedPalette;

		public RowHighlightHost() => Overlay = new() {
			IsHitTestVisible = false,
			CornerRadius = new( 3 ),
			Margin = new( 2, 1, 2, 1 ),
			HorizontalAlignment = HorizontalAlignment.Stretch,
			VerticalAlignment = VerticalAlignment.Stretch,
			Visibility = Visibility.Collapsed,
			Child = Indicator,
		};
	}

	private sealed record HighlightPalette(
		SolidColorBrush Alternate,
		SolidColorBrush Hover,
		SolidColorBrush Selected,
		SolidColorBrush SelectedHover,
		SolidColorBrush Indicator );

	public static readonly DependencyProperty UseAlternatingRowColorsProperty = DependencyProperty.Register(
		nameof( UseAlternatingRowColors ),
		typeof( bool ),
		typeof( EntryTableView ),
		new PropertyMetadata( false, static ( d, _ ) => ( (EntryTableView)d ).RefreshAllRowHighlights() ) );

	private static bool s_highlightCacheDirty = true;
	private static bool s_staticThemeSubscribed;
	private static bool s_cachedDark;
	private static Color s_cachedAccent;
	private static Color s_cachedAlternate;
	private static HighlightPalette? s_cachedPalette;
#if WINDOWS
	private static SolidColorBrush? s_transparentBrush;
#endif

	private const int MaxDeferredAttachRetries = 16;

	private readonly ConditionalWeakTable<TableViewRow, RowHighlightHost> _rowHosts = new();
	private readonly HashSet<TableViewRow> _realizedRows = [];
	private readonly HashSet<object> _justAddedByTableView = [];
	private TableViewRow? _hoveredRow;
	private object? _lastHoverSource;
	private bool _isTableLoaded;
	private bool _themeSubscribed;
	private int _anchorIndex = -1;
	private bool _isUpdatingSelection;
	private bool _clearJustAddedScheduled;
	private bool _alternateRefreshScheduled;
	private List<object>? _expectedSelectionAfterRelease;
	private uint? _expectedSelectionPointerId;
	private const long CellRepairFrameBudgetMs = 4;
	private const int ImmediateRepairRowThreshold = 25;
	private const int MaxCellRepairRetries = 12;
	private readonly Queue<TableViewRow> _pendingCellRepairs = new();
	private readonly HashSet<TableViewRow> _pendingCellRepairSet = [];
	private readonly Dictionary<TableViewRow, RoutedEventHandler> _repairLoadedHandlers = [];
	private readonly Dictionary<TableViewRow, int> _repairRetryCounts = [];
	private bool _cellRepairScheduled;
	private long _visibilityCallbackToken;
#if WINDOWS
	private IObservableVector<object>? _subscribedCollectionGroups;
	private VectorChangedEventHandler<object>? _tableViewGroupVectorChanged;
	private bool _collectionGroupsRefreshQueued;
#else
	private EventHandler<object>? _headerShadowLayoutHandler;
	private bool _headerShadowsDropped;
#endif

	/// <summary>When true, odd rows receive a subtle theme-derived background tint.</summary>
	public bool UseAlternatingRowColors {
		get => ( bool )GetValue( UseAlternatingRowColorsProperty );
		set => SetValue( UseAlternatingRowColorsProperty, value );
	}

	/// <summary>True while a batched programmatic or pointer selection change is mutating <see cref="ListViewBase.SelectedItems"/>.</summary>
	public bool IsUpdatingSelection => _isUpdatingSelection;

	/// <summary>Raised once after a batched selection update completes so listeners can sync once instead of once per row.</summary>
	public event EventHandler? SelectionBatchCompleted;

	public EntryTableView()
	{
		this.ForceRowOrCellSelectionOnContextRequested = false;
#if WINDOWS
		this.InstallSafeCollectionGroupsRefresh();
#endif
		this.AddHandler( PointerPressedEvent, new PointerEventHandler( this.OnRowPointerPressed ), handledEventsToo: true );
		this.AddHandler( PointerReleasedEvent, new PointerEventHandler( this.OnRowPointerReleased ), handledEventsToo: true );
		this.AddHandler( PointerMovedEvent, new PointerEventHandler( this.OnRowPointerMoved ), handledEventsToo: true );
		this.AddHandler( PointerExitedEvent, new PointerEventHandler( this.OnTablePointerExited ), handledEventsToo: true );
		this.AddHandler( KeyDownEvent, new KeyEventHandler( this.OnTableKeyDown ), handledEventsToo: true );
		this.LostFocus += this.OnTableLostFocus;
		this.SelectionChanged += this.OnTableSelectionChanged;
		this.ContainerContentChanging += this.OnRowContainerContentChanging;
		this.Items.VectorChanged += this.OnItemsVectorChanged;
		this.Loaded += this.OnEntryTableLoaded;
		this.Unloaded += this.OnEntryTableUnloaded;
		this.ApplyLeanTemplates();
		this.Columns.CollectionChanged += ( _, _ ) => this.RepairAllRowCellsSoon();
	}

	/// <summary>Clears cached row highlight brushes so they rebuild against the active theme palette on next render.</summary>
	public static void InvalidateHighlightBrushes() => s_highlightCacheDirty = true;

	/// <summary>Returns the cached subtle alternate-row tint brush matching the active theme.</summary>
	internal static SolidColorBrush GetAlternateRowBrush( FrameworkElement? fallback = null )
		=> EnsureHighlightPalette( fallback ).Alternate;

	/// <summary>Invokes <paramref name="visitor"/> for every currently realized row and its normalized data item.</summary>
	internal void ForEachRealizedRow( Action<TableViewRow, object?> visitor )
	{
		ArgumentNullException.ThrowIfNull( visitor );
		if( this._realizedRows.Count == 0 ) {
			return;
		}
		TableViewRow[] snapshot = [ .. this._realizedRows ];
		foreach( TableViewRow row in snapshot ) {
			if( this._realizedRows.Contains( row ) ) {
				visitor( row, NormalizeItem( row.Content ) );
			}
		}
	}

	/// <summary>Wires selection sync across both single-item and batched selection events.</summary>
	public void WireSelection( Action sync )
	{
		SelectionChanged += ( _, _ ) => {
			if( !IsUpdatingSelection )
				sync();
		};
		SelectionBatchCompleted += ( _, _ ) => sync();
	}

	/// <summary>Wires typed selection extraction once per realized <see cref="EntryTableView"/> instance.</summary>
	public static bool WireSelection<TRow>(
		EntryTableView? table,
		ref EntryTableView? wiredSlot,
		Action<IReadOnlyList<TRow>> applySelection )
		where TRow : class
	{
		if( table is null || ReferenceEquals( wiredSlot, table ) )
			return false;
		wiredSlot = table;
		table.WireSelection( () => applySelection( table.SelectedItems.ExtractSelected<TRow>() ) );
		return true;
	}

	/// <summary>Invokes <paramref name="action"/> when a data row (not a header/scrollbar) is double-tapped.</summary>
	public static void OnRowDoubleTapped( TableView table, Action action )
		=> table.DoubleTapped += ( _, e ) => {
			if( TryFindAncestor<TableViewRow>( e.OriginalSource as DependencyObject, table ) is not null ) {
				action();
			}
		};

	/// <summary>
	/// Replaces <see cref="ListViewBase.SelectedItems"/> in a single guarded batch, firing <see cref="SelectionBatchCompleted"/> once.
	/// </summary>
	public void SetSelectionBatch( IReadOnlyList<object> items )
		=> ApplySelection(
			items is List<object> list ? list : [ .. items ],
			_anchorIndex,
			reconcileOnRelease: false,
			refreshIfUnchanged: false );

	private void ApplyLeanTemplates()
	{
#if !WINDOWS
		if( Application.Current?.Resources is not { } resources ) {
			return;
		}
		if( resources.TryGetValue( "LeanTableViewRowStyle", out object? row ) && row is Style rowStyle ) {
			this.ItemContainerStyle = rowStyle;
		}
		if( resources.TryGetValue( "LeanTableViewCellStyle", out object? cell ) && cell is Style cellStyle ) {
			this.CellStyle = cellStyle;
			ThemeResources.Set( this.Resources, typeof( TableViewCell ), cellStyle );
		}
#endif
	}

	private void SetThemeSubscription( bool subscribe )
	{
		if( _themeSubscribed == subscribe || Application.Current is null )
			return;
		_themeSubscribed = subscribe;
		if( subscribe )
			AppComposition.Theme.ThemeChanged += OnAppThemeChanged;
		else
			AppComposition.Theme.ThemeChanged -= OnAppThemeChanged;
	}

	private void OnEntryTableLoaded( object sender, RoutedEventArgs e )
	{
		this._isTableLoaded = true;
		this.SetThemeSubscription( true );
		if( this._visibilityCallbackToken == 0 )
			this._visibilityCallbackToken = this.RegisterPropertyChangedCallback( VisibilityProperty, this.OnVisibilityPropertyChanged );
		this.RepairAllRowCellsSoon();
		this.RefreshAllRowHighlights();
		this.DropHeaderShadows();
	}

	private void OnEntryTableUnloaded( object sender, RoutedEventArgs e )
	{
		this._isTableLoaded = false;
		this.ClearExpectedSelectionAfterRelease();
		this._lastHoverSource = null;
		this.SetThemeSubscription( false );
		this.SetHoveredRow( null );
		if( this._realizedRows.Count > 0 ) {
			TableViewRow[] snapshot = [ .. this._realizedRows ];
			foreach( TableViewRow row in snapshot ) {
				if( this._rowHosts.TryGetValue( row, out RowHighlightHost? host ) ) {
					host.DeferredGeneration++;
					ClearDeferredHooks( row, host );
				}
			}
		}
		if( this._visibilityCallbackToken != 0 ) {
			this.UnregisterPropertyChangedCallback( VisibilityProperty, this._visibilityCallbackToken );
			this._visibilityCallbackToken = 0;
		}
#if !WINDOWS
		if( this._headerShadowLayoutHandler is { } handler ) {
			this.LayoutUpdated -= handler;
			this._headerShadowLayoutHandler = null;
		}
#endif
		this._pendingCellRepairs.Clear();
		this._pendingCellRepairSet.Clear();
		foreach( KeyValuePair<TableViewRow, RoutedEventHandler> pair in this._repairLoadedHandlers ) {
			pair.Key.Loaded -= pair.Value;
		}
		this._repairLoadedHandlers.Clear();
		this._repairRetryCounts.Clear();
		this._cellRepairScheduled = false;
	}

	private void OnAppThemeChanged()
	{
		InvalidateHighlightBrushes();
		RefreshAllRowHighlights();
	}

	private void OnItemsVectorChanged( IObservableVector<object> sender, IVectorChangedEventArgs e )
	{
		this.ClearExpectedSelectionAfterRelease();
		if( e.CollectionChange is CollectionChange.Reset or CollectionChange.ItemRemoved
			|| this._anchorIndex >= this.Items.Count ) {
			this._anchorIndex = -1;
		}
		if( !this.UseAlternatingRowColors || this._realizedRows.Count == 0 || e.CollectionChange == CollectionChange.ItemChanged
			|| ( e.CollectionChange == CollectionChange.ItemInserted && e.Index >= ( uint )Math.Max( 0, this.Items.Count - 1 ) ) ) {
			return;
		}
		this.ScheduleAlternateRowRefresh();
	}

	private void ScheduleAlternateRowRefresh()
	{
		if( _alternateRefreshScheduled )
			return;
		_alternateRefreshScheduled = true;
		void Refresh()
		{
			_alternateRefreshScheduled = false;
			if( UseAlternatingRowColors && _realizedRows.Count > 0 )
				RefreshAllRowHighlights();
		}
		if( DispatcherQueue is not { } queue || !queue.TryEnqueue( DispatcherQueuePriority.Low, Refresh ) )
			Refresh();
	}

	private void OnTableSelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		if( this._isUpdatingSelection ) {
			return;
		}
		if( e.AddedItems is { Count: > 0 } ) {
			foreach( object added in e.AddedItems ) {
				if( NormalizeItem( added ) is { } validAdded ) {
					this._justAddedByTableView.Add( validAdded );
				}
			}
			this.ScheduleClearJustAdded();
			if( NormalizeItem( e.AddedItems[ e.AddedItems.Count - 1 ] ) is { } lastAdded ) {
				int idx = this.Items.IndexOf( lastAdded );
				if( idx >= 0 ) {
					this._anchorIndex = idx;
				}
			}
		}
		this.RefreshAllRowHighlights();
	}

	private void ScheduleClearJustAdded()
	{
		if( _clearJustAddedScheduled )
			return;
		_clearJustAddedScheduled = true;
		void Clear()
		{
			_clearJustAddedScheduled = false;
			_justAddedByTableView.Clear();
		}
		if( DispatcherQueue is not { } queue || !queue.TryEnqueue( Clear ) )
			Clear();
	}

	private void OnRowPointerPressed( object sender, PointerRoutedEventArgs e )
	{
		this.ClearExpectedSelectionAfterRelease();
		if( this.SelectionMode == ListViewSelectionMode.None || this.FindAncestorRow( e.OriginalSource as DependencyObject ) is not { } row ) {
			return;
		}
		int index = this.IndexFromContainer( row );
		object? item = NormalizeItem( this.ItemFromContainer( row ) );
		if( index < 0 || index >= this.Items.Count || item is null || !ItemEquals( this.Items[ index ], item ) ) {
			return;
		}

		if( !this.TryGetPointerProperties( e, out PointerPointProperties? props ) ) {
			return;
		}
		if( props.IsRightButtonPressed ) {
			if( !this.SelectedItems.Contains( item ) ) {
				this.SetHoveredRow( row );
				this.ApplySelection( [ item ], index, reconcileOnRelease: false, refreshIfUnchanged: true );
			} else {
				this.SetHoveredRow( row );
			}
			return;
		}
		if( !props.IsLeftButtonPressed )
			return;

		// Release any pointer capture that TableViewCell.OnPointerPressed may have started without
		// feeding a PointerPressed event arg into base.OnPointerReleased.
		this.ReleasePointerCaptures();
		if( e.OriginalSource is UIElement sourceElement ) {
			sourceElement.ReleasePointerCaptures();
		}

		uint pointerId = e.Pointer.PointerId;
		bool ctrl = IsKeyDown( e, VirtualKeyModifiers.Control, VirtualKey.Control );
		bool shift = IsKeyDown( e, VirtualKeyModifiers.Shift, VirtualKey.Shift );
		TableViewRow? previousHover = this._hoveredRow;
		this._hoveredRow = row;
		this._realizedRows.Add( row );

		bool refreshedAll = this.SelectionMode switch
		{
			ListViewSelectionMode.Single => this.ApplySelection( [ item ], index, reconcileOnRelease: true, refreshIfUnchanged: false, pointerId ),
			ListViewSelectionMode.Multiple => this.ToggleItemSelection( item, index, pointerId ),
			ListViewSelectionMode.Extended => this.ApplyExtendedSelection( item, index, ctrl, shift, pointerId ),
			_ => false,
		};
		if( !refreshedAll ) {
			if( previousHover is not null && !ReferenceEquals( previousHover, row ) && _realizedRows.Contains( previousHover ) )
				UpdateRowHighlight( previousHover, previousHover.Content );
			UpdateRowHighlight( row, item );
		}

		_justAddedByTableView.Clear();
		row.Focus( FocusState.Pointer );
		e.Handled = true;
	}

	private void OnRowPointerMoved( object sender, PointerRoutedEventArgs e )
	{
		if( this._expectedSelectionPointerId is uint expectedPointerId
			&& e.Pointer.PointerId == expectedPointerId
			&& this.TryGetPointerProperties( e, out PointerPointProperties? props )
			&& !props.IsLeftButtonPressed ) {
			this.ClearExpectedSelectionAfterRelease();
		}
		if( this.SelectionMode == ListViewSelectionMode.None ) {
			this._lastHoverSource = null;
			this.SetHoveredRow( null );
			return;
		}
		if( ReferenceEquals( e.OriginalSource, this._lastHoverSource ) ) {
			return;
		}
		this._lastHoverSource = e.OriginalSource;
		this.SetHoveredRow( this.FindAncestorRow( e.OriginalSource as DependencyObject ) );
	}

	private void OnTablePointerExited( object sender, PointerRoutedEventArgs e )
	{
		this._lastHoverSource = null;
		this.SetHoveredRow( null );
	}

	private void OnRowPointerReleased( object sender, PointerRoutedEventArgs e )
	{
		if( this._expectedSelectionAfterRelease is not { } expected ) {
			return;
		}
		if( this._expectedSelectionPointerId is uint expectedPointerId && e.Pointer.PointerId != expectedPointerId ) {
			return;
		}
		this.ClearExpectedSelectionAfterRelease();
		if( !EntrySelectionRules.SelectionMatches( this.SelectedItems, expected ) ) {
			this.ApplySelection( expected, this._anchorIndex, reconcileOnRelease: false );
		}
	}

	protected override void OnPointerMoved( PointerRoutedEventArgs e )
	{
		if( ShowDragRectangle )
			base.OnPointerMoved( e );
	}

	protected override void OnPointerCaptureLost( PointerRoutedEventArgs e )
	{
		ResetPointerInteraction( e );
		base.OnPointerCaptureLost( e );
	}

	protected override void OnPointerCanceled( PointerRoutedEventArgs e )
	{
		ResetPointerInteraction( e );
		base.OnPointerCanceled( e );
	}

	private void ResetPointerInteraction( PointerRoutedEventArgs e )
	{
		this.ClearExpectedSelectionAfterRelease();
		this.SetHoveredRow( null );
		this.ReleasePointerCaptures();
	}

	private void ClearExpectedSelectionAfterRelease()
	{
		this._expectedSelectionAfterRelease = null;
		this._expectedSelectionPointerId = null;
	}

	private void OnTableKeyDown( object sender, KeyRoutedEventArgs e )
	{
		if( this._expectedSelectionAfterRelease is null ) {
			return;
		}
		if( e.Key is VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl
			or VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift
			or VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu ) {
			return;
		}
		this.ClearExpectedSelectionAfterRelease();
	}

	private void OnTableLostFocus( object sender, RoutedEventArgs e )
	{
		if( this._expectedSelectionAfterRelease is null ) {
			return;
		}
		if( this.XamlRoot is { } xamlRoot
			&& FocusManager.GetFocusedElement( xamlRoot ) is DependencyObject focused
			&& ( ReferenceEquals( focused, this ) || ReferenceEquals( TryFindAncestor<EntryTableView>( focused, stopAt: null ), this ) ) ) {
			return;
		}
		this.ClearExpectedSelectionAfterRelease();
	}

	protected override void PrepareContainerForItemOverride( DependencyObject element, object item )
	{
		// TableView clears row.TableView on recycle and defers re-attaching it via DispatcherQueue.TryEnqueue,
		// after base.PrepareContainerForItemOverride runs OnContentChanged / OnApplyTemplate — restore it early
		// so EnsureCells() does not bail out and leave the placeholder TextBlock.
		if( element is TableViewRow earlyRow && earlyRow.TableView is null ) {
			try {
				SetRowTableView( earlyRow, this );
			} catch( Exception ex ) when( ex is MissingMethodException or MissingFieldException ) { }
		}
		base.PrepareContainerForItemOverride( element, item );
		if( element is TableViewRow row )
			this.AttachRealizedRow( row, item, applyStyle: true, itemIndex: -1 );
	}

	protected override void ClearContainerForItemOverride( DependencyObject element, object item )
	{
		if( element is TableViewRow row )
			DetachRealizedRow( row );
		base.ClearContainerForItemOverride( element, item );
	}

	private void OnRowContainerContentChanging( ListViewBase sender, ContainerContentChangingEventArgs args )
	{
		if( args.ItemContainer is not TableViewRow row )
			return;
		if( args.InRecycleQueue )
			DetachRealizedRow( row );
		else
			AttachRealizedRow( row, args.Item, applyStyle: false, itemIndex: args.ItemIndex );
	}

	private void AttachRealizedRow( TableViewRow row, object? item, bool applyStyle, int itemIndex )
	{
		this._realizedRows.Add( row );
		if( row.TableView is null ) {
			try {
				SetRowTableView( row, this );
			} catch( Exception ex ) when( ex is MissingMethodException or MissingFieldException ) { }
		}
#if !WINDOWS
		if( applyStyle && this.ItemContainerStyle is { } style && !ReferenceEquals( row.Style, style ) )
			row.Style = style;
#endif
		this._repairRetryCounts.Remove( row );
		this.EnsureRowCellsSoon( row );
		if( this._rowHosts.TryGetValue( row, out RowHighlightHost? existing ) )
			existing.DeferredRetries = 0;
		this.UpdateRowHighlight( row, item, itemIndex );
		if( this.UseAlternatingRowColors && itemIndex < 0 && !( applyStyle && this.ItemsPanelRoot is ItemsStackPanel ) && this.IndexFromContainer( row ) < 0 )
			this.ScheduleAlternateRowRefresh();
	}

	private void DetachRealizedRow( TableViewRow row )
	{
		this._realizedRows.Remove( row );
		this._repairRetryCounts.Remove( row );
		if( this._repairLoadedHandlers.Remove( row, out RoutedEventHandler? loadedHandler ) ) {
			row.Loaded -= loadedHandler;
		}
		if( ReferenceEquals( this._hoveredRow, row ) ) {
			this._hoveredRow = null;
			this._lastHoverSource = null;
		}
		this.ResetRowHighlight( row );
	}

	private bool ApplyExtendedSelection( object item, int index, bool ctrl, bool shift, uint pointerId )
	{
		if( !shift && ctrl ) {
			return this.ToggleItemSelection( item, index, pointerId );
		}
		(List<object> target, int nextAnchor) = EntrySelectionRules.ComputeExtendedSelection(
			this.Items, this.SelectedItems, this._anchorIndex, index, item, ctrl, shift, this._justAddedByTableView );
		return this.ApplySelection( target, nextAnchor, reconcileOnRelease: true, refreshIfUnchanged: false, pointerId );
	}

	private bool ToggleItemSelection( object item, int index, uint pointerId )
	{
		(List<object> _, bool _, bool wasSelectedBeforePress) = EntrySelectionRules.ComputeToggleSelection(
			this.SelectedItems, item, this._justAddedByTableView.Contains( item ) );
		this._anchorIndex = index;

		if( this.SelectionMode == ListViewSelectionMode.Single ) {
			return this.ApplySelection(
				wasSelectedBeforePress ? [] : [ item ],
				index,
				reconcileOnRelease: true,
				refreshIfUnchanged: false,
				pointerId );
		}

		bool changed = false;
		this.MutateSelectionBatch( () => {
			if( wasSelectedBeforePress ) {
				changed = this.SelectedItems.Remove( item );
			} else if( !this.SelectedItems.Contains( item ) ) {
				this.SelectedItems.Add( item );
				changed = true;
			}
			this._expectedSelectionAfterRelease = [ .. this.SelectedItems ];
			this._expectedSelectionPointerId = pointerId;
		}, notify: () => changed );
		return changed;
	}

	private bool ApplySelection(
		List<object> target,
		int anchorIndex,
		bool reconcileOnRelease,
		bool refreshIfUnchanged = true,
		uint? pointerId = null )
	{
		this._anchorIndex = anchorIndex;
		this._expectedSelectionAfterRelease = reconcileOnRelease ? target : null;
		this._expectedSelectionPointerId = reconcileOnRelease ? pointerId : null;

		if( EntrySelectionRules.SelectionMatches( SelectedItems, target ) ) {
			if( refreshIfUnchanged )
				RefreshAllRowHighlights();
			return refreshIfUnchanged;
		}

		MutateSelectionBatch( () => {
			if( SelectionMode == ListViewSelectionMode.Single ) {
				SelectedItem = target.Count > 0 ? NormalizeItem( target[ 0 ] ) : null;
				return;
			}
			SelectedItems.Clear();
			if( target.Count == 1 ) {
				if( NormalizeItem( target[ 0 ] ) is { } singleItem ) {
					SelectedItem = singleItem;
				}
			} else {
				for( int i = 0; i < target.Count; i++ ) {
					if( NormalizeItem( target[ i ] ) is { } validItem ) {
						SelectedItems.Add( validItem );
					}
				}
			}
		} );
		return true;
	}

	private void MutateSelectionBatch( Action mutate, Func<bool>? notify = null )
	{
		UiGuards.RunSuppressed( ref _isUpdatingSelection, mutate );

		if( notify is null || notify() ) {
			RefreshAllRowHighlights();
			SelectionBatchCompleted?.Invoke( this, EventArgs.Empty );
		}
	}

	private void SetHoveredRow( TableViewRow? next )
	{
		if( ReferenceEquals( _hoveredRow, next ) )
			return;
		TableViewRow? previous = _hoveredRow;
		_hoveredRow = next;

		if( previous is not null && _realizedRows.Contains( previous ) )
			UpdateHoveredRowHighlight( previous, hovered: false );
		if( next is not null ) {
			_realizedRows.Add( next );
			UpdateHoveredRowHighlight( next, hovered: true );
		}
	}

	private void UpdateHoveredRowHighlight( TableViewRow row, bool hovered )
	{
		HighlightPalette palette = EnsureHighlightPalette( row );
		if( _rowHosts.TryGetValue( row, out RowHighlightHost? host )
			&& IsHostAttachedToRow( row, host )
			&& host.AppliedSelected is bool selected
			&& host.AppliedAlternate is bool alternate
			&& ReferenceEquals( host.AppliedPalette, palette ) ) {
			ApplyOverlayVisuals( host, selected, hovered && SelectionMode != ListViewSelectionMode.None, alternate, palette );
			return;
		}
		UpdateRowHighlightCore( row, NormalizeItem( row.Content ), selectedSet: null, palette );
	}

	private void RefreshAllRowHighlights()
	{
		if( this._realizedRows.Count == 0 ) {
			return;
		}
		HashSet<object>? selectedSet = this.SelectionMode != ListViewSelectionMode.None && this.SelectedItems.Count > 1
			? [ .. this.SelectedItems ]
			: null;
		HighlightPalette palette = EnsureHighlightPalette( this );
		TableViewRow[] snapshot = [ .. this._realizedRows ];
		foreach( TableViewRow row in snapshot ) {
			if( this._realizedRows.Contains( row ) ) {
				this.UpdateRowHighlightCore( row, NormalizeItem( row.Content ), selectedSet, palette );
			}
		}
	}

	private void UpdateRowHighlight( TableViewRow row, object? item, int itemIndex = -1 )
		=> UpdateRowHighlightCore(
			row,
			NormalizeItem( item ) ?? NormalizeItem( row.Content ),
			selectedSet: null,
			EnsureHighlightPalette( row ),
			itemIndex );

	private void UpdateRowHighlightCore(
		TableViewRow row,
		object? item,
		HashSet<object>? selectedSet,
		HighlightPalette palette,
		int itemIndex = -1 )
	{
		RowHighlightHost host = _rowHosts.GetOrCreateValue( row );
		host.PendingItem = item;
		if( itemIndex >= 0 )
			host.PendingItemIndex = itemIndex;

		if( !TryEnsureHostAttached( row, host ) ) {
			ScheduleDeferredHighlightAttach( row, host );
			return;
		}
		if( host.DeferredHooked ) {
			host.DeferredGeneration++;
			ClearDeferredHooks( row, host );
		}
		ApplyRowVisuals( row, host, item, selectedSet, palette, itemIndex );
	}

	private void ApplyRowVisuals(
		TableViewRow row,
		RowHighlightHost host,
		object? item,
		HashSet<object>? selectedSet,
		HighlightPalette palette,
		int itemIndex = -1 )
	{
		int resolvedIndex = UseAlternatingRowColors
			? ( itemIndex >= 0 ? itemIndex : IndexFromContainer( row ) )
			: -1;
		ApplyOverlayVisuals(
			host,
			IsRowSelected( row, item, selectedSet ),
			ReferenceEquals( _hoveredRow, row ) && SelectionMode != ListViewSelectionMode.None,
			resolvedIndex >= 0 && ( resolvedIndex & 1 ) == 1,
			palette );
	}

	private void ResetRowHighlight( TableViewRow row )
	{
		if( !_rowHosts.TryGetValue( row, out RowHighlightHost? host ) )
			return;
		host.PendingItem = null;
		host.PendingItemIndex = -1;
		host.DeferredGeneration++;
		host.DeferredRetries = 0;
		ClearDeferredHooks( row, host );
		// Keep AlternateStripe and Overlay attached to the recycled container's Grid to avoid visual-tree
		// Children.Remove/Insert layout churn on every scrolled row; only hide them until reuse.
		ApplyOverlayVisuals( host, selected: false, hovered: false, alternate: false, palette: null );
	}

	private static void ClearDeferredHooks( TableViewRow row, RowHighlightHost host )
	{
		host.DeferredHooked = false;
		if( host.LoadedHandler is { } loadedHandler ) {
			row.Loaded -= loadedHandler;
			host.LoadedHandler = null;
		}
		if( host.SizeChangedHandler is { } sizeChangedHandler ) {
			row.SizeChanged -= sizeChangedHandler;
			host.SizeChangedHandler = null;
		}
		if( host.LayoutHandler is { } layoutHandler ) {
			row.LayoutUpdated -= layoutHandler;
			host.LayoutHandler = null;
		}
	}

	private static void DetachHostElements( RowHighlightHost host )
	{
		if( host.PresenterUnloadedHandler is { } unloadedHandler && host.AttachedPresenter is { } prevPresenter )
			prevPresenter.Unloaded -= unloadedHandler;
		host.PresenterUnloadedHandler = null;
		if( host.AlternateStripe.Parent is Panel stripeParent )
			stripeParent.Children.Remove( host.AlternateStripe );
		if( host.Overlay.Parent is Panel overlayParent )
			overlayParent.Children.Remove( host.Overlay );
		host.IsAttached = false;
		host.AttachedPresenter = null;
		host.AttachedGrid = null;
		host.AppliedSelected = host.AppliedHovered = host.AppliedAlternate = null;
		host.AppliedPalette = null;
	}

	private static void ApplyOverlayVisuals(
		RowHighlightHost host,
		bool selected,
		bool hovered,
		bool alternate,
		HighlightPalette? palette )
	{
		if( host.AppliedSelected == selected
			&& host.AppliedHovered == hovered
			&& host.AppliedAlternate == alternate
			&& ReferenceEquals( host.AppliedPalette, palette ) ) {
			return;
		}
		host.AppliedSelected = selected;
		host.AppliedHovered = hovered;
		host.AppliedAlternate = alternate;
		host.AppliedPalette = palette;

		if( alternate && palette is not null ) {
			host.AlternateStripe.Background = palette.Alternate;
			host.AlternateStripe.Visibility = Visibility.Visible;
		} else {
			host.AlternateStripe.Background = null;
			host.AlternateStripe.Visibility = Visibility.Collapsed;
		}

		if( ( selected || hovered ) && palette is not null ) {
			host.Overlay.Background = selected ? ( hovered ? palette.SelectedHover : palette.Selected ) : palette.Hover;
			host.Overlay.Visibility = Visibility.Visible;
			if( selected )
				host.Indicator.Fill = palette.Indicator;
			host.Indicator.Visibility = selected.ToVisibility();
			return;
		}

		host.Indicator.Visibility = Visibility.Collapsed;
		host.Overlay.Background = null;
		host.Overlay.Visibility = Visibility.Collapsed;
	}

	private void ScheduleDeferredHighlightAttach( TableViewRow row, RowHighlightHost host )
	{
		if( host.DeferredHooked ) {
			if( !row.IsLoaded || host.LayoutHandler is not null )
				return;
			ClearDeferredHooks( row, host );
		}
		host.DeferredHooked = true;
		int generation = ++host.DeferredGeneration;

		bool TryReapply()
		{
			if( generation != host.DeferredGeneration )
				return true;
			if( !_realizedRows.Contains( row ) ) {
				ClearDeferredHooks( row, host );
				return true;
			}
			if( !TryEnsureHostAttached( row, host ) )
				return false;
			int resolvedIndex = IndexFromContainer( row );
			if( resolvedIndex < 0 )
				resolvedIndex = host.PendingItemIndex;
			ClearDeferredHooks( row, host );
			object? targetItem = NormalizeItem( host.PendingItem ) ?? NormalizeItem( row.Content );
			ApplyRowVisuals( row, host, targetItem, selectedSet: null, EnsureHighlightPalette( row ), resolvedIndex );
			if( UseAlternatingRowColors && resolvedIndex < 0 )
				ScheduleAlternateRowRefresh();
			return true;
		}

		void ScheduleLowRetry()
		{
			if( DispatcherQueue is not { } queue )
				return;
			queue.TryEnqueue( DispatcherQueuePriority.Low, () => {
				if( generation != host.DeferredGeneration || !_realizedRows.Contains( row ) )
					return;
				if( TryReapply() )
					return;
				if( ++host.DeferredRetries >= MaxDeferredAttachRetries )
					ClearDeferredHooks( row, host );
				else if( row.TableView is null )
					ScheduleLowRetry();
			} );
		}

		void HookLayoutAndRetry()
		{
			if( generation != host.DeferredGeneration || !_realizedRows.Contains( row ) )
				return;
			if( host.SizeChangedHandler is null ) {
				SizeChangedEventHandler? onSizeChanged = null;
				onSizeChanged = ( _, _ ) => {
					if( TryReapply() )
						ClearDeferredHooks( row, host );
				};
				host.SizeChangedHandler = onSizeChanged;
				row.SizeChanged += onSizeChanged;
			}
			if( host.LayoutHandler is null ) {
				EventHandler<object>? onLayout = null;
				onLayout = ( _, _ ) => {
					if( this.Visibility != Visibility.Visible || !this._realizedRows.Contains( row ) ) {
						ClearDeferredHooks( row, host );
						return;
					}
					if( row.TableView is null || row.ActualHeight <= 0 ) {
						if( ++host.DeferredRetries >= MaxDeferredAttachRetries ) {
							ClearDeferredHooks( row, host );
						}
						return;
					}
					if( TryReapply() || ++host.DeferredRetries >= MaxDeferredAttachRetries ) {
						ClearDeferredHooks( row, host );
					}
				};
				host.LayoutHandler = onLayout;
				row.LayoutUpdated += onLayout;
			}
			ScheduleLowRetry();
		}

		if( !row.IsLoaded ) {
			RoutedEventHandler? handler = null;
			handler = ( _, _ ) => {
				row.Loaded -= handler;
				if( ReferenceEquals( host.LoadedHandler, handler ) )
					host.LoadedHandler = null;
				if( !TryReapply() )
					HookLayoutAndRetry();
			};
			host.LoadedHandler = handler;
			row.Loaded += handler;
		} else {
			HookLayoutAndRetry();
		}
	}

	private static bool IsHostAttachedToRow( TableViewRow row, RowHighlightHost host )
		=> host.IsAttached
			&& host.AttachedPresenter is { } attachedPresenter
			&& host.AttachedGrid is { } attachedGrid
			&& ReferenceEquals( host.Overlay.Parent, attachedGrid )
			&& ReferenceEquals( host.AlternateStripe.Parent, attachedGrid )
			&& ( row.RowPresenter is { } currentPresenter
				? ReferenceEquals( currentPresenter, attachedPresenter )
				: IsDescendantOf( attachedGrid, row ) );

	private bool TryEnsureHostAttached( TableViewRow row, RowHighlightHost host )
	{
		if( row.TableView is null || VisualTreeHelper.GetChildrenCount( row ) == 0 )
			return false;

		if( host.IsAttached ) {
			if( IsHostAttachedToRow( row, host ) )
				return true;
			DetachHostElements( host );
		}

		TableViewRowPresenter? rowPresenter = TryGetLeanRowPresenter( row ) ?? FindRowPresenterAndHideChrome( row );
		if( rowPresenter is null )
			return false;

		if( VisualTreeHelper.GetChildrenCount( rowPresenter ) == 0
			|| VisualTreeHelper.GetChild( rowPresenter, 0 ) is not Grid rootGrid ) {
			return false;
		}

		RepairStaleRowPresenter( row, rowPresenter );
		if( this.Columns.Count > 0 && row.Cells.Count == 0 )
			this.EnsureRowCellsSoon( row );

		if( host.AlternateStripe.Parent is Panel oldStripeParent && !ReferenceEquals( oldStripeParent, rootGrid ) )
			oldStripeParent.Children.Remove( host.AlternateStripe );
		if( host.Overlay.Parent is Panel oldParent && !ReferenceEquals( oldParent, rootGrid ) )
			oldParent.Children.Remove( host.Overlay );
		if( !rootGrid.Children.Contains( host.AlternateStripe ) ) {
			Grid.SetRow( host.AlternateStripe, 0 );
			rootGrid.Children.Insert( 0, host.AlternateStripe );
		}
		if( !rootGrid.Children.Contains( host.Overlay ) ) {
			Grid.SetRow( host.Overlay, 0 );
			rootGrid.Children.Insert( rootGrid.Children.IndexOf( host.AlternateStripe ) + 1, host.Overlay );
		}
		host.AttachedPresenter = rowPresenter;
		host.AttachedGrid = rootGrid;
		host.IsAttached = true;

		RoutedEventHandler? onPresenterUnloaded = null;
		onPresenterUnloaded = ( _, _ ) => {
			rowPresenter.Unloaded -= onPresenterUnloaded;
			if( ReferenceEquals( host.PresenterUnloadedHandler, onPresenterUnloaded ) )
				host.PresenterUnloadedHandler = null;
			if( !ReferenceEquals( host.AttachedPresenter, rowPresenter ) )
				return;
			DetachHostElements( host );
			if( _isTableLoaded && _realizedRows.Contains( row ) )
				ScheduleDeferredHighlightAttach( row, host );
		};
		host.PresenterUnloadedHandler = onPresenterUnloaded;
		rowPresenter.Unloaded += onPresenterUnloaded;
		return true;
	}

	private static void RepairStaleRowPresenter( TableViewRow row, TableViewRowPresenter presenter )
	{
		if( row.TableView is not { } owner || ReferenceEquals( presenter.TableView, owner ) )
			return;
		try {
			if( !ReferenceEquals( presenter.TableViewRow, row ) )
				SetPresenterTableViewRow( presenter, row );
			SetPresenterTableView( presenter, owner );
			CallSetRowHeaderVisibility( presenter );
			CallSetRowDetailsVisibility( presenter );
			CallSetGroupIndent( presenter );
		} catch( Exception ex ) when( ex is MissingMethodException or MissingFieldException ) { }
	}

	private static bool IsDescendantOf( DependencyObject child, DependencyObject ancestor )
	{
		for( DependencyObject? current = TryGetVisualParent( child );
			current is not null;
			current = TryGetVisualParent( current ) ) {
			if( ReferenceEquals( current, ancestor ) ) {
				return true;
			}
		}
		return false;
	}

	private static DependencyObject? TryGetVisualParent( DependencyObject child )
	{
		try {
			return VisualTreeHelper.GetParent( child );
		} catch( Exception ex ) when( ex is ArgumentException or COMException ) {
			return null;
		}
	}

	private static T? TryFindAncestor<T>( DependencyObject? start, DependencyObject? stopAt )
		where T : DependencyObject
	{
		for( DependencyObject? current = start;
			current is not null && !ReferenceEquals( current, stopAt );
			current = TryGetVisualParent( current ) ) {
			if( current is T match ) {
				return match;
			}
		}
		return default;
	}

	private bool TryGetPointerProperties(
		PointerRoutedEventArgs e,
		[System.Diagnostics.CodeAnalysis.NotNullWhen( true )] out PointerPointProperties? properties )
	{
		try {
			properties = e.GetCurrentPoint( this ).Properties;
			return true;
		} catch( Exception ex ) when( ex is ArgumentException or COMException ) {
			properties = null;
			return false;
		}
	}

	private static bool ItemEquals( object? left, object? right )
		=> ReferenceEquals( left, right ) || Equals( left, right );

	private static TableViewRowPresenter? TryGetLeanRowPresenter( TableViewRow row )
		=> VisualTreeHelper.GetChildrenCount( row ) == 1
			&& VisualTreeHelper.GetChild( row, 0 ) is Grid leanGrid
			&& VisualTreeHelper.GetChildrenCount( leanGrid ) == 1
			&& VisualTreeHelper.GetChild( leanGrid, 0 ) is TableViewRowPresenter leanPresenter
			? leanPresenter
			: null;

	private static TableViewRowPresenter? FindRowPresenterAndHideChrome( TableViewRow row )
	{
#if WINDOWS
		if( row.RowPresenter is { } directPresenter ) {
			MuteWinUiRowChromeAncestors( directPresenter, row );
			return directPresenter;
		}
#endif
		TableViewRowPresenter? rowPresenter = null;
		WalkVisualTree( row, current => {
			if( current is TableViewRowPresenter presenter ) {
				rowPresenter ??= presenter;
				return false;
			}
#if WINDOWS
			if( current is ListViewItemPresenter chrome ) {
				MuteWinUiRowChrome( chrome );
			}
#else
			if( current is Border { Name: "SelectionBackground" or "SelectionIndicator" } border ) {
				border.Visibility = Visibility.Collapsed;
			}
#endif
			return true;
		} );
		return rowPresenter;
	}

#if WINDOWS
	private static void MuteWinUiRowChromeAncestors( DependencyObject start, TableViewRow stopAt )
	{
		for( DependencyObject? current = TryGetVisualParent( start );
			current is not null && !ReferenceEquals( current, stopAt );
			current = TryGetVisualParent( current ) ) {
			if( current is ListViewItemPresenter chrome ) {
				MuteWinUiRowChrome( chrome );
			}
		}
	}

	private static void MuteWinUiRowChrome( ListViewItemPresenter chrome )
	{
		Brush transparent = s_transparentBrush ??= new SolidColorBrush( Color.FromArgb( 0, 0, 0, 0 ) );
		chrome.PointerOverBackground = chrome.SelectedBackground = chrome.SelectedPointerOverBackground
			= chrome.PressedBackground = chrome.SelectedPressedBackground = transparent;
		chrome.SelectionIndicatorVisualEnabled = false;
	}
#endif

	private bool IsRowSelected( TableViewRow row, object? item, HashSet<object>? selectedSet )
	{
		if( SelectionMode == ListViewSelectionMode.None )
			return false;
		item = NormalizeItem( item );
		if( selectedSet is not null )
			return item is not null ? selectedSet.Contains( item ) : row.IsSelected;
		if( item is null )
			return row.IsSelected;
		if( SelectionMode == ListViewSelectionMode.Single )
			return SelectedItem is { } single && ( ReferenceEquals( single, item ) || Equals( single, item ) );
		return SelectedItems.Count switch {
			0 => false,
			1 => ReferenceEquals( SelectedItems[ 0 ], item ) || Equals( SelectedItems[ 0 ], item ),
			_ => SelectedItems.Contains( item ),
		};
	}

	private static object? NormalizeItem( object? item )
		=> ReferenceEquals( item, DependencyProperty.UnsetValue ) ? null : item;

	private static HighlightPalette EnsureHighlightPalette( FrameworkElement? fallback )
	{
		if( Application.Current is not null ) {
			if( !s_staticThemeSubscribed ) {
				s_staticThemeSubscribed = true;
				AppComposition.Theme.ThemeChanged += InvalidateHighlightBrushes;
			}
			if( !s_highlightCacheDirty && s_cachedPalette is not null )
				return s_cachedPalette;
		}

		bool isDark = Application.Current is not null
			? AppComposition.Theme.IsDarkActive
			: fallback?.ActualTheme == ElementTheme.Dark;
		SolidColorBrush? accentBrush = Application.Current is not null
			? ThemeResources.TryGetBrush<SolidColorBrush>( "AccentFillColorDefaultBrush" )
			: null;
		Color accent = accentBrush?.Color
			?? ( isDark ? Color.FromArgb( 0xFF, 0x60, 0xCD, 0xFF ) : Color.FromArgb( 0xFF, 0x00, 0x5F, 0xB8 ) );
		Color alternate = Application.Current is not null
			? AppComposition.Theme.AlternateRowColor.ToUiColor()
			: isDark
				? Color.FromArgb( 0x0B, 0xE2, 0xE2, 0xE9 )
				: Color.FromArgb( 0x09, 0x1A, 0x1B, 0x21 );

		if( s_highlightCacheDirty || s_cachedDark != isDark || s_cachedAccent != accent || s_cachedAlternate != alternate || s_cachedPalette is null ) {
			s_cachedDark = isDark;
			s_cachedAccent = accent;
			s_cachedAlternate = alternate;
			s_highlightCacheDirty = false;
			Color hoverColor = isDark
				? Color.FromArgb( 0x24, 0xFF, 0xFF, 0xFF )
				: Color.FromArgb( 0x16, 0x00, 0x00, 0x00 );
			s_cachedPalette = new HighlightPalette(
				Alternate: new SolidColorBrush( alternate ),
				Hover: new SolidColorBrush( hoverColor ),
				Selected: new SolidColorBrush( Color.FromArgb( isDark ? ( byte )0x3D : ( byte )0x2E, accent.R, accent.G, accent.B ) ),
				SelectedHover: new SolidColorBrush( Color.FromArgb( isDark ? ( byte )0x54 : ( byte )0x40, accent.R, accent.G, accent.B ) ),
				Indicator: new SolidColorBrush( Color.FromArgb( 0xFF, accent.R, accent.G, accent.B ) ) );
		}
		return s_cachedPalette;
	}

	private static bool IsKeyDown( PointerRoutedEventArgs e, VirtualKeyModifiers modifierFlag, VirtualKey key )
		=> ( e.KeyModifiers & modifierFlag ) != 0 || KeyboardHelper.IsDown( key );

	private TableViewRow? FindAncestorRow( DependencyObject? source )
	{
		for( DependencyObject? current = source;
			current is not null && !ReferenceEquals( current, this );
			current = TryGetVisualParent( current ) ) {
			if( current is TableViewRow row ) {
				return row;
			}
#if WINDOWS
			if( current is TableViewGroupHeaderRow ) {
				return null;
			}
#endif
			if( current is TableViewHeaderRow or TableViewColumnHeader or ScrollBar or ButtonBase ) {
				return null;
			}
		}
		return null;
	}

	private static void WalkVisualTree( DependencyObject root, Func<DependencyObject, bool> visitAndDescend )
	{
		Queue<DependencyObject> queue = new();
		queue.Enqueue( root );
		while( queue.Count > 0 ) {
			DependencyObject current = queue.Dequeue();
			if( !visitAndDescend( current ) )
				continue;
			int count = VisualTreeHelper.GetChildrenCount( current );
			for( int i = 0; i < count; i++ )
				queue.Enqueue( VisualTreeHelper.GetChild( current, i ) );
		}
	}

	private void DropHeaderShadows()
	{
#if !WINDOWS
		if( !this._isTableLoaded || this._headerShadowsDropped || this._headerShadowLayoutHandler is not null ) {
			return;
		}
		void TryDropOrWatch()
		{
			if( !this._isTableLoaded || this._headerShadowsDropped || this._headerShadowLayoutHandler is not null ) {
				return;
			}
			if( this.Visibility == Visibility.Visible && this.TryDropHeaderShadows() ) {
				this._headerShadowsDropped = true;
				return;
			}
			int attempts = 0;
			void OnLayoutUpdated( object? sender, object e )
			{
				if( !this._isTableLoaded ) {
					this.LayoutUpdated -= OnLayoutUpdated;
					this._headerShadowLayoutHandler = null;
					return;
				}
				if( this.Visibility != Visibility.Visible || ( !this.TryDropHeaderShadows() && ++attempts < 10 ) ) {
					return;
				}
				this._headerShadowsDropped = true;
				this.LayoutUpdated -= OnLayoutUpdated;
				this._headerShadowLayoutHandler = null;
			}
			this._headerShadowLayoutHandler = OnLayoutUpdated;
			this.LayoutUpdated += OnLayoutUpdated;
		}
		if( this.DispatcherQueue is not { } dq || !dq.TryEnqueue( DispatcherQueuePriority.Low, TryDropOrWatch ) ) {
			TryDropOrWatch();
		}
#endif
	}

	private void OnVisibilityPropertyChanged( DependencyObject sender, DependencyProperty dp )
	{
		if( this.Visibility == Visibility.Visible ) {
			this.RepairAllRowCellsSoon();
			this.RefreshAllRowHighlights();
			this.DropHeaderShadows();
			return;
		}
		if( this._realizedRows.Count > 0 ) {
			TableViewRow[] snapshot = [ .. this._realizedRows ];
			foreach( TableViewRow row in snapshot ) {
				if( this._rowHosts.TryGetValue( row, out RowHighlightHost? host ) && host.DeferredHooked ) {
					host.DeferredGeneration++;
					ClearDeferredHooks( row, host );
				}
			}
		}
	}

#if !WINDOWS
	private bool TryDropHeaderShadows()
	{
		bool foundHeader = false;
		WalkVisualTree( this, current =>
		{
			if( current is TableViewRow or ItemsPresenter )
				return false;
			if( current is TableViewHeaderRow )
				foundHeader = true;
			if( current is UIElement { Shadow: not null } shadowed )
			{
				shadowed.Shadow = null;
				shadowed.Translation = default;
			}
			return true;
		} );
		return foundHeader;
	}
#endif

	private bool EnqueueCellRepair( TableViewRow row )
	{
		if( !this._pendingCellRepairSet.Add( row ) )
			return false;
		this._pendingCellRepairs.Enqueue( row );
		return true;
	}

	private (int VisibleColumns, int VisibleScrollable) CountVisibleColumns()
	{
		int visibleColumns = 0, visibleScrollable = 0;
		foreach( TableViewColumn column in this.Columns ) {
			if( column.Visibility != Visibility.Visible )
				continue;
			visibleColumns++;
			if( !column.IsFrozen )
				visibleScrollable++;
		}
		return (visibleColumns, visibleScrollable);
	}

	private bool HasHealthyCells( TableViewRow row, int visibleColumns, int visibleScrollable )
	{
		if( visibleColumns == 0 )
			return true;
		if( !ReferenceEquals( row.TableView, this ) || row.RowPresenter is not { } presenter )
			return false;
		if( !ReferenceEquals( presenter.TableViewRow, row ) || !ReferenceEquals( presenter.TableView, this ) )
			return false;
		if( row.Cells.Count < visibleColumns )
			return false;
		if( visibleScrollable == 0 )
			return true;
		try {
			return GetScrollableCellsPanel( presenter ) is { } scrollablePanel
				&& scrollablePanel.Children.Count >= visibleScrollable
				&& scrollablePanel.Children[ 0 ] is TableViewCell;
		} catch( Exception ex ) when( ex is MissingMethodException or MissingFieldException ) {
			return true;
		}
	}

	private void EnsureRowCellsSoon( TableViewRow row )
	{
		(int visibleColumns, int visibleScrollable) = this.CountVisibleColumns();
		if( this.HasHealthyCells( row, visibleColumns, visibleScrollable ) ) {
			this._repairRetryCounts.Remove( row );
			return;
		}

		if( row.IsLoaded && this._realizedRows.Count <= ImmediateRepairRowThreshold ) {
			if( this.RepairRowCells( row, visibleColumns, visibleScrollable ) ) {
				this._repairRetryCounts.Remove( row );
				this.UpdateRowHighlight( row, row.Content );
				return;
			}
		}
		if( this.EnqueueCellRepair( row ) )
			this.ScheduleCellRepairDrain();
	}

	private void RepairAllRowCellsSoon()
	{
		if( this._realizedRows.Count == 0 ) {
			return;
		}
		bool added = false;
		TableViewRow[] snapshot = [ .. this._realizedRows ];
		foreach( TableViewRow row in snapshot ) {
			if( this._realizedRows.Contains( row ) ) {
				added |= this.EnqueueCellRepair( row );
			}
		}
		if( added ) {
			this.ScheduleCellRepairDrain();
		}
	}

	private void ScheduleCellRepairDrain( bool forceLowPriority = false )
	{
		if( this._cellRepairScheduled || this.DispatcherQueue is not { } dq )
			return;
		this._cellRepairScheduled = true;
		DispatcherQueuePriority priority = !forceLowPriority && this._pendingCellRepairs.Count <= ImmediateRepairRowThreshold
			? DispatcherQueuePriority.Normal
			: DispatcherQueuePriority.Low;
		if( !dq.TryEnqueue( priority, this.DrainCellRepairs ) )
			this._cellRepairScheduled = false;
	}

	private void DrainCellRepairs()
	{
		this._cellRepairScheduled = false;
		if( this._pendingCellRepairs.Count == 0 )
			return;
		if( this.Visibility != Visibility.Visible ) {
			this._pendingCellRepairs.Clear();
			this._pendingCellRepairSet.Clear();
			return;
		}

		(int visibleColumns, int visibleScrollable) = this.CountVisibleColumns();
		if( visibleColumns == 0 ) {
			this._pendingCellRepairs.Clear();
			this._pendingCellRepairSet.Clear();
			return;
		}

		Stopwatch sw = Stopwatch.StartNew();
		int processed = 0;
		List<TableViewRow>? retryRows = null;

		while( this._pendingCellRepairs.Count > 0 ) {
			if( processed > 0 && sw.ElapsedMilliseconds >= CellRepairFrameBudgetMs ) {
				this.RequeueRetries( retryRows, forceLow: retryRows is { Count: > 0 } );
				return;
			}
			TableViewRow row = this._pendingCellRepairs.Dequeue();
			this._pendingCellRepairSet.Remove( row );
			if( !this._realizedRows.Contains( row ) )
				continue;
			if( !row.IsLoaded ) {
				this.HookRowLoadedForRepair( row );
				continue;
			}
			if( this.RepairRowCells( row, visibleColumns, visibleScrollable ) ) {
				this._repairRetryCounts.Remove( row );
				this.UpdateRowHighlight( row, row.Content );
				processed++;
			} else if( ( this._repairRetryCounts[ row ] = this._repairRetryCounts.GetValueOrDefault( row ) + 1 ) <= MaxCellRepairRetries ) {
				( retryRows ??= [] ).Add( row );
			}
		}

		if( retryRows is { Count: > 0 } )
			this.RequeueRetries( retryRows, forceLow: true );
	}

	private void RequeueRetries( List<TableViewRow>? retryRows, bool forceLow )
	{
		if( retryRows is not null ) {
			foreach( TableViewRow row in retryRows )
				_ = this.EnqueueCellRepair( row );
		}
		this.ScheduleCellRepairDrain( forceLowPriority: forceLow );
	}

	private void HookRowLoadedForRepair( TableViewRow row )
	{
		if( this._repairLoadedHandlers.ContainsKey( row ) ) {
			return;
		}
		RoutedEventHandler? onRowLoaded = null;
		onRowLoaded = ( sender, e ) => {
			row.Loaded -= onRowLoaded;
			this._repairLoadedHandlers.Remove( row );
			if( this._realizedRows.Contains( row ) ) {
				this.EnsureRowCellsSoon( row );
			}
		};
		this._repairLoadedHandlers[ row ] = onRowLoaded;
		row.Loaded += onRowLoaded;
	}

	private bool RepairRowCells( TableViewRow row, int visibleColumns, int visibleScrollable )
	{
		if( visibleColumns == 0 )
			return true;
		try {
			if( row.TableView is null )
				SetRowTableView( row, this );
			if( row.TableView is null )
				return false;

			if( row.RowPresenter is null ) {
#if !WINDOWS
				if( this.ItemContainerStyle is { } style && !ReferenceEquals( row.Style, style ) )
					row.Style = style;
#endif
				row.ApplyTemplate();
			}
			if( row.RowPresenter is not { } presenter )
				return false;

			Panel? scrollablePanel = GetScrollableCellsPanel( presenter );
			if( scrollablePanel is null ) {
				presenter.ApplyTemplate();
				scrollablePanel = GetScrollableCellsPanel( presenter );
			}
			if( scrollablePanel is null )
				return false;

			if( !ReferenceEquals( presenter.TableViewRow, row ) || !ReferenceEquals( presenter.TableView, this ) ) {
				SetPresenterTableViewRow( presenter, row );
				SetPresenterTableView( presenter, this );
				CallSetRowHeaderVisibility( presenter );
				CallSetRowDetailsVisibility( presenter );
				CallSetGroupIndent( presenter );
			}
			if( presenter.TableView is null )
				return false;

			bool needsCells = row.Cells.Count < visibleColumns
				|| ( visibleScrollable > 0
					&& ( scrollablePanel.Children.Count < visibleScrollable || scrollablePanel.Children[ 0 ] is not TableViewCell ) );
			if( needsCells ) {
				EnsureCellsFlag( row ) = true;
				CallEnsureCells( row );
				presenter.InvalidateMeasure();
				row.InvalidateMeasure();
			}
			return row.Cells.Count >= visibleColumns
				&& ( visibleScrollable == 0
					|| ( scrollablePanel.Children.Count >= visibleScrollable && scrollablePanel.Children[ 0 ] is TableViewCell ) );
		} catch( Exception ex ) when( ex is MissingMethodException or MissingFieldException ) {
			return true;
		}
	}

	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "EnsureCells" )]
	private static extern void CallEnsureCells( TableViewRow row );
	[UnsafeAccessor( UnsafeAccessorKind.Field, Name = "_ensureCells" )]
	private static extern ref bool EnsureCellsFlag( TableViewRow row );
	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "set_TableView" )]
	private static extern void SetRowTableView( TableViewRow row, TableView? tableView );
	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "get_ScrollableCellsPanel" )]
	private static extern Panel? GetScrollableCellsPanel( TableViewRowPresenter presenter );

	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "set_TableView" )]
	private static extern void SetPresenterTableView( TableViewRowPresenter presenter, TableView? tableView );
	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "set_TableViewRow" )]
	private static extern void SetPresenterTableViewRow( TableViewRowPresenter presenter, TableViewRow? row );
	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "SetRowHeaderVisibility" )]
	private static extern void CallSetRowHeaderVisibility( TableViewRowPresenter presenter );
	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "SetRowDetailsVisibility" )]
	private static extern void CallSetRowDetailsVisibility( TableViewRowPresenter presenter );
	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "SetGroupIndent" )]
	private static extern void CallSetGroupIndent( TableViewRowPresenter presenter );

#if WINDOWS
	/// <summary>
	/// Replaces WinUI.TableView 1.5.1's unserialized <c>async void OnCollectionViewPropertyChanged</c> handler
	/// with a coalescing dispatcher-queued rebind so overlapping <c>CollectionGroups</c> updates cannot crash
	/// in <c>OnBaseItemsSourceChanged</c> with "Setting this property directly is not allowed."
	/// </summary>
	private void InstallSafeCollectionGroupsRefresh()
	{
		if( this.CollectionView is not INotifyPropertyChanged collectionView ) {
			return;
		}
		const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
		MethodInfo? propChangedMethod = typeof( TableView ).GetMethod( "OnCollectionViewPropertyChanged", flags );
		MethodInfo? groupVectorMethod = typeof( TableView ).GetMethod( "OnCollectionViewGroupDescriptionsChanged", flags );
		if( propChangedMethod is null || groupVectorMethod is null ) {
			HackLogger.Warn( nameof( EntryTableView ), "WinUI.TableView CollectionGroups internal handlers not found; keeping default behavior." );
			return;
		}

		try {
			PropertyChangedEventHandler baseHandler = propChangedMethod.CreateDelegate<PropertyChangedEventHandler>( this );
			this._tableViewGroupVectorChanged = groupVectorMethod.CreateDelegate<VectorChangedEventHandler<object>>( this );
			collectionView.PropertyChanged -= baseHandler;
			collectionView.PropertyChanged += this.OnSafeCollectionViewPropertyChanged;
		} catch( Exception ex ) {
			HackLogger.Warn( nameof( EntryTableView ), $"Failed to install safe CollectionGroups refresh handler: {ex.Message}", ex );
		}
	}

	private void OnSafeCollectionViewPropertyChanged( object? sender, PropertyChangedEventArgs e )
	{
		if( !string.Equals( e.PropertyName, "CollectionGroups", StringComparison.Ordinal )
			|| this.CollectionView is not { } collectionView ) {
			return;
		}

		if( this._tableViewGroupVectorChanged is { } vectorHandler ) {
			if( this._subscribedCollectionGroups is { } previous ) {
				previous.VectorChanged -= vectorHandler;
			}
			this._subscribedCollectionGroups = collectionView.CollectionGroups;
			if( this._subscribedCollectionGroups is { } current ) {
				current.VectorChanged -= vectorHandler;
				current.VectorChanged += vectorHandler;
			}
		}

		try {
			BaseItemsSourceThrowFlag( this ) = false;
			( (ItemsControl)this ).ItemsSource = null;
		} catch( Exception ex ) when( ex is MissingFieldException or MissingMethodException ) {
			HackLogger.Warn( nameof( EntryTableView ), $"TableView base ItemsSource guard field missing: {ex.Message}", ex );
			return;
		}

		if( this._collectionGroupsRefreshQueued ) {
			return;
		}
		this._collectionGroupsRefreshQueued = true;
		if( this.DispatcherQueue is not { } queue
			|| !queue.TryEnqueue( DispatcherQueuePriority.Normal, this.CompleteCollectionGroupsRefresh ) ) {
			this.CompleteCollectionGroupsRefresh();
		}
	}

	private void CompleteCollectionGroupsRefresh()
	{
		this._collectionGroupsRefreshQueued = false;
		try {
			BaseItemsSourceThrowFlag( this ) = false;
			if( this.CollectionView is { } collectionView ) {
				( (ItemsControl)this ).ItemsSource = collectionView;
			}
		} catch( Exception ex ) {
			HackLogger.Error( nameof( EntryTableView ), $"Rebinding TableView CollectionView after CollectionGroups change failed: {ex.Message}", ex );
		} finally {
			try {
				BaseItemsSourceThrowFlag( this ) = true;
			} catch( Exception ex ) when( ex is MissingFieldException or MissingMethodException ) { }
		}
	}

	[UnsafeAccessor( UnsafeAccessorKind.Field, Name = "_shouldThrowBaseProeprtyChangedException" )]
	private static extern ref bool BaseItemsSourceThrowFlag( TableView table );
#endif
}