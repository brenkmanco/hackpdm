using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;

using HackPDM.Infrastructure;

using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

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
		public readonly Border Indicator = new()
		{
			IsHitTestVisible = false,
			Width = 3,
			Height = 14,
			CornerRadius = new( 1.5 ),
			HorizontalAlignment = HorizontalAlignment.Left,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new( 2, 0, 0, 0 ),
			Visibility = Visibility.Collapsed,
		};

		public readonly Border Overlay;
		public bool IsAttached;
		public bool DeferredHooked;
		public int DeferredGeneration;
		public RoutedEventHandler? LoadedHandler;
		public object? PendingItem;
		public bool? AppliedSelected;
		public bool? AppliedHovered;
		public HighlightPalette? AppliedPalette;

		public RowHighlightHost() => Overlay = new()
		{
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
		SolidColorBrush Hover,
		SolidColorBrush Selected,
		SolidColorBrush SelectedHover,
		SolidColorBrush Indicator );

	private static bool s_highlightCacheDirty = true;
	private static bool s_cachedDark;
	private static Color s_cachedAccent;
	private static HighlightPalette? s_cachedPalette;
#if WINDOWS
	private static SolidColorBrush? s_transparentBrush;
#endif

	private readonly ConditionalWeakTable<TableViewRow, RowHighlightHost> _rowHosts = new();
	private readonly HashSet<TableViewRow> _realizedRows = [];
	private readonly HashSet<object> _justAddedByTableView = [];
	private TableViewRow? _hoveredRow;
	private bool _themeSubscribed;
	private int _anchorIndex = -1;
	private bool _isUpdatingSelection;
	private bool _clearJustAddedScheduled;
	private List<object>? _expectedSelectionAfterRelease;
#if !WINDOWS
	private const long CellRepairFrameBudgetMs = 4;
	private const int ImmediateRepairRowThreshold = 25;
	private const int MaxCellRepairRetries = 12;
	private readonly Queue<TableViewRow> _pendingCellRepairs = new();
	private readonly HashSet<TableViewRow> _pendingCellRepairSet = [];
	private readonly HashSet<TableViewRow> _repairLoadedHooked = [];
	private readonly Dictionary<TableViewRow, int> _repairRetryCounts = [];
	private bool _cellRepairScheduled;
	private long _visibilityCallbackToken;
	private EventHandler<object>? _headerShadowLayoutHandler;
	private bool _headerShadowsDropped;
#endif

	/// <summary>True while a batched programmatic or pointer selection change is mutating <see cref="ListViewBase.SelectedItems"/>.</summary>
	public bool IsUpdatingSelection => _isUpdatingSelection;

	/// <summary>Raised once after a batched selection update completes so listeners can sync once instead of once per row.</summary>
	public event EventHandler? SelectionBatchCompleted;

	public EntryTableView()
	{
		AddHandler( PointerPressedEvent, new PointerEventHandler( OnRowPointerPressed ), handledEventsToo: true );
		AddHandler( PointerReleasedEvent, new PointerEventHandler( OnRowPointerReleased ), handledEventsToo: true );
		AddHandler( PointerMovedEvent, new PointerEventHandler( OnRowPointerMoved ), handledEventsToo: true );
		AddHandler( PointerExitedEvent, new PointerEventHandler( OnTablePointerExited ), handledEventsToo: true );
		SelectionChanged += OnTableSelectionChanged;
		ContainerContentChanging += OnRowContainerContentChanging;
		Loaded += OnEntryTableLoaded;
		Unloaded += OnEntryTableUnloaded;
		ApplyLeanTemplates();
#if !WINDOWS
		Columns.CollectionChanged += ( _, _ ) => RepairAllRowCellsSoon();
#endif
	}

	/// <summary>Clears cached row highlight brushes so they rebuild against the active theme palette on next render.</summary>
	public static void InvalidateHighlightBrushes() => s_highlightCacheDirty = true;

	/// <summary>Wires selection sync across both single-item and batched selection events.</summary>
	public void WireSelection( Action sync )
	{
		SelectionChanged += ( _, _ ) =>
		{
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
		=> table.DoubleTapped += ( _, e ) =>
		{
			if( ( e.OriginalSource as DependencyObject ).FindAncestor<TableViewRow>( table ) is not null )
				action();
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
		if( Application.Current?.Resources is not { } resources )
			return;
		if( resources.TryGetValue( "LeanTableViewRowStyle", out object? row ) && row is Style rowStyle )
			ItemContainerStyle = rowStyle;
		if( resources.TryGetValue( "LeanTableViewCellStyle", out object? cell ) && cell is Style cellStyle )
			Resources[ typeof( TableViewCell ) ] = CellStyle = cellStyle;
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
		SetThemeSubscription( true );
#if !WINDOWS
		if( _visibilityCallbackToken == 0 )
			_visibilityCallbackToken = RegisterPropertyChangedCallback( VisibilityProperty, OnVisibilityPropertyChanged );
		RepairAllRowCellsSoon();
#endif
		RefreshAllRowHighlights();
		DropHeaderShadows();
	}

	private void OnEntryTableUnloaded( object sender, RoutedEventArgs e )
	{
		SetThemeSubscription( false );
		SetHoveredRow( null );
#if !WINDOWS
		if( _visibilityCallbackToken != 0 )
		{
			UnregisterPropertyChangedCallback( VisibilityProperty, _visibilityCallbackToken );
			_visibilityCallbackToken = 0;
		}
		if( _headerShadowLayoutHandler is { } handler )
		{
			LayoutUpdated -= handler;
			_headerShadowLayoutHandler = null;
		}
		_pendingCellRepairs.Clear();
		_pendingCellRepairSet.Clear();
		_repairLoadedHooked.Clear();
		_repairRetryCounts.Clear();
		_cellRepairScheduled = false;
#endif
	}

	private void OnAppThemeChanged()
	{
		InvalidateHighlightBrushes();
		RefreshAllRowHighlights();
	}

	private void OnTableSelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		if( _isUpdatingSelection )
			return;
		if( e.AddedItems is { Count: > 0 } )
		{
			foreach( object added in e.AddedItems )
				_justAddedByTableView.Add( added );
			ScheduleClearJustAdded();
			int idx = Items.IndexOf( e.AddedItems[ e.AddedItems.Count - 1 ] );
			if( idx >= 0 )
				_anchorIndex = idx;
		}
		RefreshAllRowHighlights();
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
		if( SelectionMode == ListViewSelectionMode.None || FindAncestorRow( e.OriginalSource as DependencyObject ) is not { } row )
			return;
		int index = IndexFromContainer( row );
		object? item = ItemFromContainer( row );
		if( index < 0 || item is null )
			return;

		PointerPointProperties props = e.GetCurrentPoint( this ).Properties;
		if( props.IsRightButtonPressed )
		{
			if( !SelectedItems.Contains( item ) )
			{
				_hoveredRow = row;
				_realizedRows.Add( row );
				ApplySelection( [ item ], index, reconcileOnRelease: false, refreshIfUnchanged: true );
			}
			else
			{
				SetHoveredRow( row );
			}
			return;
		}
		if( !props.IsLeftButtonPressed )
			return;

		// Cancel drag-selection & pointer capture that TableViewCell.OnPointerPressed may have started.
		base.OnPointerReleased( e );

		bool ctrl = IsKeyDown( e, VirtualKeyModifiers.Control, VirtualKey.Control );
		bool shift = IsKeyDown( e, VirtualKeyModifiers.Shift, VirtualKey.Shift );
		TableViewRow? previousHover = _hoveredRow;
		_hoveredRow = row;
		_realizedRows.Add( row );

		bool refreshedAll = SelectionMode switch
		{
			ListViewSelectionMode.Single => ApplySelection( [ item ], index, reconcileOnRelease: true, refreshIfUnchanged: false ),
			ListViewSelectionMode.Multiple => ToggleItemSelection( item, index ),
			ListViewSelectionMode.Extended => ApplyExtendedSelection( item, index, ctrl, shift ),
			_ => false,
		};
		if( !refreshedAll )
		{
			if( previousHover is not null && !ReferenceEquals( previousHover, row ) && _realizedRows.Contains( previousHover ) )
				UpdateRowHighlight( previousHover, previousHover.Content );
			UpdateRowHighlight( row, item );
		}

		_justAddedByTableView.Clear();
		row.Focus( FocusState.Pointer );
		e.Handled = true;
	}

	private void OnRowPointerMoved( object sender, PointerRoutedEventArgs e )
		=> SetHoveredRow( SelectionMode == ListViewSelectionMode.None ? null : FindAncestorRow( e.OriginalSource as DependencyObject ) );

	private void OnTablePointerExited( object sender, PointerRoutedEventArgs e ) => SetHoveredRow( null );

	private void OnRowPointerReleased( object sender, PointerRoutedEventArgs e )
	{
		if( _expectedSelectionAfterRelease is not { } expected )
			return;
		_expectedSelectionAfterRelease = null;
		if( !EntrySelectionRules.SelectionMatches( SelectedItems, expected ) )
			ApplySelection( expected, _anchorIndex, reconcileOnRelease: false );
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
		_expectedSelectionAfterRelease = null;
		SetHoveredRow( null );
		base.OnPointerReleased( e );
	}

	protected override void PrepareContainerForItemOverride( DependencyObject element, object item )
	{
		base.PrepareContainerForItemOverride( element, item );
		if( element is TableViewRow row )
			AttachRealizedRow( row, item, applyStyle: true );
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
			AttachRealizedRow( row, args.Item, applyStyle: false );
	}

	private void AttachRealizedRow( TableViewRow row, object? item, bool applyStyle )
	{
		_realizedRows.Add( row );
		UpdateRowHighlight( row, item );
#if !WINDOWS
		if( row.TableView is null )
		{
			try
			{
				SetRowTableView( row, this );
			}
			catch( Exception ex ) when( ex is MissingMethodException or MissingFieldException ) { }
		}
		if( applyStyle && ItemContainerStyle is { } style && !ReferenceEquals( row.Style, style ) )
			row.Style = style;
		_repairRetryCounts.Remove( row );
		EnsureRowCellsSoon( row );
#else
		_ = applyStyle;
#endif
	}

	private void DetachRealizedRow( TableViewRow row )
	{
		_realizedRows.Remove( row );
#if !WINDOWS
		_repairRetryCounts.Remove( row );
#endif
		if( ReferenceEquals( _hoveredRow, row ) )
			_hoveredRow = null;
		ResetRowHighlight( row );
	}

	private bool ApplyExtendedSelection( object item, int index, bool ctrl, bool shift )
	{
		if( !shift && ctrl )
			return ToggleItemSelection( item, index );
		var (target, nextAnchor) = EntrySelectionRules.ComputeExtendedSelection(
			Items, SelectedItems, _anchorIndex, index, item, ctrl, shift, _justAddedByTableView );
		return ApplySelection( target, nextAnchor, reconcileOnRelease: true, refreshIfUnchanged: false );
	}

	private bool ToggleItemSelection( object item, int index )
	{
		var (_, _, wasSelectedBeforePress) = EntrySelectionRules.ComputeToggleSelection(
			SelectedItems, item, _justAddedByTableView.Contains( item ) );
		_anchorIndex = index;

		if( SelectionMode == ListViewSelectionMode.Single )
			return ApplySelection( wasSelectedBeforePress ? [] : [ item ], index, reconcileOnRelease: true, refreshIfUnchanged: false );

		bool changed = false;
		MutateSelectionBatch( () =>
		{
			if( wasSelectedBeforePress )
				changed = SelectedItems.Remove( item );
			else if( !SelectedItems.Contains( item ) )
			{
				SelectedItems.Add( item );
				changed = true;
			}
			_expectedSelectionAfterRelease = [ .. SelectedItems ];
		}, notify: () => changed );
		return changed;
	}

	private bool ApplySelection( List<object> target, int anchorIndex, bool reconcileOnRelease, bool refreshIfUnchanged = true )
	{
		_anchorIndex = anchorIndex;
		_expectedSelectionAfterRelease = reconcileOnRelease ? target : null;

		if( EntrySelectionRules.SelectionMatches( SelectedItems, target ) )
		{
			if( refreshIfUnchanged )
				RefreshAllRowHighlights();
			return refreshIfUnchanged;
		}

		MutateSelectionBatch( () =>
		{
			if( SelectionMode == ListViewSelectionMode.Single )
			{
				SelectedItem = target.Count > 0 ? target[ 0 ] : null;
				return;
			}
			SelectedItems.Clear();
			if( target.Count == 1 )
				SelectedItem = target[ 0 ];
			else
			{
				for( int i = 0; i < target.Count; i++ )
					SelectedItems.Add( target[ i ] );
			}
		} );
		return true;
	}

	private void MutateSelectionBatch( Action mutate, Func<bool>? notify = null )
	{
		UiGuards.RunSuppressed( ref _isUpdatingSelection, mutate );

		if( notify is null || notify() )
		{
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
			UpdateRowHighlight( previous, previous.Content );
		if( next is not null )
		{
			_realizedRows.Add( next );
			UpdateRowHighlight( next, next.Content );
		}
	}

	private void RefreshAllRowHighlights()
	{
		if( _realizedRows.Count == 0 )
			return;
		HashSet<object>? selectedSet = SelectionMode != ListViewSelectionMode.None && SelectedItems.Count > 1
			? [ .. SelectedItems ]
			: null;
		HighlightPalette palette = EnsureHighlightPalette( this );
		foreach( TableViewRow row in _realizedRows )
			UpdateRowHighlightCore( row, NormalizeItem( row.Content ), selectedSet, palette );
	}

	private void UpdateRowHighlight( TableViewRow row, object? item )
		=> UpdateRowHighlightCore(
			row,
			NormalizeItem( item ) ?? NormalizeItem( row.Content ),
			selectedSet: null,
			EnsureHighlightPalette( row ) );

	private void UpdateRowHighlightCore( TableViewRow row, object? item, HashSet<object>? selectedSet, HighlightPalette palette )
	{
		RowHighlightHost host = _rowHosts.GetOrCreateValue( row );
		host.PendingItem = item;

		if( ( !host.IsAttached && !row.IsLoaded && VisualTreeHelper.GetChildrenCount( row ) == 0 )
			|| !TryEnsureHostAttached( row, host ) )
		{
			ScheduleDeferredHighlightAttach( row, host );
			return;
		}
		ApplyRowVisuals( row, host, item, selectedSet, palette );
	}

	private void ApplyRowVisuals(
		TableViewRow row,
		RowHighlightHost host,
		object? item,
		HashSet<object>? selectedSet,
		HighlightPalette palette )
		=> ApplyOverlayVisuals(
			host,
			IsRowSelected( row, item, selectedSet ),
			ReferenceEquals( _hoveredRow, row ) && SelectionMode != ListViewSelectionMode.None,
			palette );

	private void ResetRowHighlight( TableViewRow row )
	{
		if( !_rowHosts.TryGetValue( row, out RowHighlightHost? host ) )
			return;
		host.PendingItem = null;
		host.DeferredGeneration++;
		host.DeferredHooked = false;
		if( host.LoadedHandler is { } handler )
		{
			row.Loaded -= handler;
			host.LoadedHandler = null;
		}
		ApplyOverlayVisuals( host, selected: false, hovered: false, palette: null );
	}

	private static void ApplyOverlayVisuals( RowHighlightHost host, bool selected, bool hovered, HighlightPalette? palette )
	{
		if( host.AppliedSelected == selected && host.AppliedHovered == hovered && ReferenceEquals( host.AppliedPalette, palette ) )
			return;
		host.AppliedSelected = selected;
		host.AppliedHovered = hovered;
		host.AppliedPalette = palette;

		if( ( selected || hovered ) && palette is not null )
		{
			host.Overlay.Background = selected ? ( hovered ? palette.SelectedHover : palette.Selected ) : palette.Hover;
			host.Overlay.Visibility = Visibility.Visible;
			if( selected )
				host.Indicator.Background = palette.Indicator;
			host.Indicator.Visibility = selected.ToVisibility();
			return;
		}

		host.Indicator.Visibility = Visibility.Collapsed;
		host.Overlay.Background = null;
		host.Overlay.Visibility = Visibility.Collapsed;
	}

	private void ScheduleDeferredHighlightAttach( TableViewRow row, RowHighlightHost host )
	{
		if( host.DeferredHooked )
			return;
		host.DeferredHooked = true;
		int generation = ++host.DeferredGeneration;

		bool TryReapply()
		{
			if( generation != host.DeferredGeneration )
				return true;
			host.DeferredHooked = false;
			if( !_realizedRows.Contains( row ) )
				return true;
			if( !TryEnsureHostAttached( row, host ) )
				return false;
			object? targetItem = NormalizeItem( host.PendingItem ) ?? NormalizeItem( row.Content );
			ApplyRowVisuals( row, host, targetItem, selectedSet: null, EnsureHighlightPalette( row ) );
			return true;
		}

		if( !row.IsLoaded )
		{
			RoutedEventHandler? handler = null;
			handler = ( _, _ ) =>
			{
				row.Loaded -= handler;
				if( ReferenceEquals( host.LoadedHandler, handler ) )
					host.LoadedHandler = null;
				if( !TryReapply() && DispatcherQueue is { } q )
					host.DeferredHooked = q.TryEnqueue( DispatcherQueuePriority.Low, () => _ = TryReapply() );
			};
			host.LoadedHandler = handler;
			row.Loaded += handler;
		}
		else if( DispatcherQueue is not { } queue || !queue.TryEnqueue( DispatcherQueuePriority.Low, () => _ = TryReapply() ) )
		{
			host.DeferredHooked = false;
		}
	}

	private static bool TryEnsureHostAttached( TableViewRow row, RowHighlightHost host )
	{
		if( host.IsAttached )
		{
			if( host.Overlay.Parent is not null )
				return true;
			host.IsAttached = false;
			host.AppliedSelected = host.AppliedHovered = null;
			host.AppliedPalette = null;
		}

		if( VisualTreeHelper.GetChildrenCount( row ) == 0 )
			row.ApplyTemplate();

		TableViewRowPresenter? rowPresenter = TryGetLeanRowPresenter( row ) ?? FindRowPresenterAndHideChrome( row );
		if( rowPresenter is null )
			return false;

		if( VisualTreeHelper.GetChildrenCount( rowPresenter ) == 0 )
			rowPresenter.ApplyTemplate();
		if( VisualTreeHelper.GetChildrenCount( rowPresenter ) == 0 || VisualTreeHelper.GetChild( rowPresenter, 0 ) is not Grid rootGrid )
			return false;

		if( host.Overlay.Parent is Panel oldParent && !ReferenceEquals( oldParent, rootGrid ) )
			oldParent.Children.Remove( host.Overlay );
		if( !rootGrid.Children.Contains( host.Overlay ) )
		{
			Grid.SetRow( host.Overlay, 0 );
			rootGrid.Children.Insert( 0, host.Overlay );
		}
		return host.IsAttached = true;
	}

	private static TableViewRowPresenter? TryGetLeanRowPresenter( TableViewRow row )
		=> VisualTreeHelper.GetChildrenCount( row ) == 1
			&& VisualTreeHelper.GetChild( row, 0 ) is Grid leanGrid
			&& VisualTreeHelper.GetChildrenCount( leanGrid ) == 1
			&& VisualTreeHelper.GetChild( leanGrid, 0 ) is TableViewRowPresenter leanPresenter
			? leanPresenter
			: null;

	private static TableViewRowPresenter? FindRowPresenterAndHideChrome( TableViewRow row )
	{
		TableViewRowPresenter? rowPresenter = null;
		WalkVisualTree( row, current =>
		{
			if( current is TableViewRowPresenter presenter )
			{
				rowPresenter ??= presenter;
				return false;
			}
#if WINDOWS
			if( current is ListViewItemPresenter chrome )
			{
				Brush transparent = s_transparentBrush ??= new SolidColorBrush( Color.FromArgb( 0, 0, 0, 0 ) );
				chrome.PointerOverBackground = chrome.SelectedBackground = chrome.SelectedPointerOverBackground
					= chrome.PressedBackground = chrome.SelectedPressedBackground = transparent;
				chrome.SelectionIndicatorVisualEnabled = false;
			}
#else
			if( current is Border { Name: "SelectionBackground" or "SelectionIndicator" } border )
				border.Visibility = Visibility.Collapsed;
#endif
			return true;
		} );
		return rowPresenter;
	}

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
		return SelectedItems.Count switch
		{
			0 => false,
			1 => ReferenceEquals( SelectedItems[ 0 ], item ) || Equals( SelectedItems[ 0 ], item ),
			_ => SelectedItems.Contains( item ),
		};
	}

	private static object? NormalizeItem( object? item )
		=> ReferenceEquals( item, DependencyProperty.UnsetValue ) ? null : item;

	private static HighlightPalette EnsureHighlightPalette( FrameworkElement? fallback )
	{
		bool isDark = Application.Current is not null
			? AppComposition.Theme.IsDarkActive
			: fallback?.ActualTheme == ElementTheme.Dark;
		SolidColorBrush? accentBrush = Application.Current is not null
			? ThemeResources.TryGetBrush<SolidColorBrush>( "AccentFillColorDefaultBrush" )
			: null;
		Color accent = accentBrush?.Color
			?? ( isDark ? Color.FromArgb( 0xFF, 0x60, 0xCD, 0xFF ) : Color.FromArgb( 0xFF, 0x00, 0x5F, 0xB8 ) );

		if( s_highlightCacheDirty || s_cachedDark != isDark || s_cachedAccent != accent || s_cachedPalette is null )
		{
			s_cachedDark = isDark;
			s_cachedAccent = accent;
			s_highlightCacheDirty = false;
			Color hoverColor = isDark
				? Color.FromArgb( 0x24, 0xFF, 0xFF, 0xFF )
				: Color.FromArgb( 0x16, 0x00, 0x00, 0x00 );
			s_cachedPalette = new HighlightPalette(
				Hover: new SolidColorBrush( hoverColor ),
				Selected: new SolidColorBrush( Color.FromArgb( isDark ? (byte)0x3D : (byte)0x2E, accent.R, accent.G, accent.B ) ),
				SelectedHover: new SolidColorBrush( Color.FromArgb( isDark ? (byte)0x54 : (byte)0x40, accent.R, accent.G, accent.B ) ),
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
			current = VisualTreeHelper.GetParent( current ) )
		{
			if( current is TableViewRow row )
				return row;
			if( current is TableViewHeaderRow or TableViewColumnHeader or ScrollBar or ButtonBase )
				return null;
		}
		return null;
	}

	private static void WalkVisualTree( DependencyObject root, Func<DependencyObject, bool> visitAndDescend )
	{
		Queue<DependencyObject> queue = new();
		queue.Enqueue( root );
		while( queue.Count > 0 )
		{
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
		if( _headerShadowsDropped || _headerShadowLayoutHandler is not null )
			return;
		void TryDropOrWatch()
		{
			if( _headerShadowsDropped || _headerShadowLayoutHandler is not null )
				return;
			if( Visibility == Visibility.Visible && TryDropHeaderShadows() )
			{
				_headerShadowsDropped = true;
				return;
			}
			int attempts = 0;
			void OnLayoutUpdated( object? sender, object e )
			{
				if( Visibility != Visibility.Visible || ( !TryDropHeaderShadows() && ++attempts < 10 ) )
					return;
				_headerShadowsDropped = true;
				LayoutUpdated -= OnLayoutUpdated;
				_headerShadowLayoutHandler = null;
			}
			_headerShadowLayoutHandler = OnLayoutUpdated;
			LayoutUpdated += OnLayoutUpdated;
		}
		if( DispatcherQueue is not { } dq || !dq.TryEnqueue( DispatcherQueuePriority.Low, TryDropOrWatch ) )
			TryDropOrWatch();
#endif
	}

#if !WINDOWS
	private void OnVisibilityPropertyChanged( DependencyObject sender, DependencyProperty dp )
	{
		if( Visibility == Visibility.Visible )
		{
			RepairAllRowCellsSoon();
			DropHeaderShadows();
		}
	}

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

	private bool EnqueueCellRepair( TableViewRow row )
	{
		if( !_pendingCellRepairSet.Add( row ) )
			return false;
		_pendingCellRepairs.Enqueue( row );
		return true;
	}

	private void EnsureRowCellsSoon( TableViewRow row )
	{
		if( row.IsLoaded && _realizedRows.Count <= ImmediateRepairRowThreshold && RepairRowCells( row ) )
		{
			_repairRetryCounts.Remove( row );
			return;
		}
		if( EnqueueCellRepair( row ) )
			ScheduleCellRepairDrain();
	}

	private void RepairAllRowCellsSoon()
	{
		bool added = false;
		foreach( TableViewRow row in _realizedRows )
			added |= EnqueueCellRepair( row );
		if( added )
			ScheduleCellRepairDrain();
	}

	private void ScheduleCellRepairDrain( bool forceLowPriority = false )
	{
		if( _cellRepairScheduled || DispatcherQueue is not { } dq )
			return;
		_cellRepairScheduled = true;
		DispatcherQueuePriority priority = !forceLowPriority && _pendingCellRepairs.Count <= ImmediateRepairRowThreshold
			? DispatcherQueuePriority.Normal
			: DispatcherQueuePriority.Low;
		if( !dq.TryEnqueue( priority, DrainCellRepairs ) )
			_cellRepairScheduled = false;
	}

	private void DrainCellRepairs()
	{
		_cellRepairScheduled = false;
		if( _pendingCellRepairs.Count == 0 || Visibility != Visibility.Visible )
			return;

		Stopwatch sw = Stopwatch.StartNew();
		int processed = 0;
		List<TableViewRow>? retryRows = null;

		while( _pendingCellRepairs.Count > 0 )
		{
			if( processed > 0 && sw.ElapsedMilliseconds >= CellRepairFrameBudgetMs )
			{
				RequeueRetries( retryRows, forceLow: retryRows is { Count: > 0 } );
				return;
			}
			TableViewRow row = _pendingCellRepairs.Dequeue();
			_pendingCellRepairSet.Remove( row );
			if( !_realizedRows.Contains( row ) )
				continue;
			if( !row.IsLoaded )
			{
				HookRowLoadedForRepair( row );
				continue;
			}
			if( RepairRowCells( row ) )
			{
				_repairRetryCounts.Remove( row );
				processed++;
			}
			else if( ( _repairRetryCounts[ row ] = _repairRetryCounts.GetValueOrDefault( row ) + 1 ) <= MaxCellRepairRetries )
			{
				( retryRows ??= [] ).Add( row );
			}
		}

		if( retryRows is { Count: > 0 } )
			RequeueRetries( retryRows, forceLow: true );
	}

	private void RequeueRetries( List<TableViewRow>? retryRows, bool forceLow )
	{
		if( retryRows is not null )
		{
			foreach( TableViewRow row in retryRows )
				_ = EnqueueCellRepair( row );
		}
		ScheduleCellRepairDrain( forceLowPriority: forceLow );
	}

	private void HookRowLoadedForRepair( TableViewRow row )
	{
		if( !_repairLoadedHooked.Add( row ) )
			return;
		void OnRowLoaded( object sender, RoutedEventArgs e )
		{
			row.Loaded -= OnRowLoaded;
			_repairLoadedHooked.Remove( row );
			if( _realizedRows.Contains( row ) )
				EnsureRowCellsSoon( row );
		}
		row.Loaded += OnRowLoaded;
	}

	private bool RepairRowCells( TableViewRow row )
	{
		try
		{
			if( row.TableView is null )
				SetRowTableView( row, this );
			if( row.TableView is null )
				return false;

			if( row.RowPresenter is null )
			{
				if( ItemContainerStyle is { } style && !ReferenceEquals( row.Style, style ) )
					row.Style = style;
				row.ApplyTemplate();
			}
			if( row.RowPresenter is not { } presenter )
				return false;

			Panel? scrollablePanel = GetScrollableCellsPanel( presenter );
			if( scrollablePanel is null )
			{
				presenter.ApplyTemplate();
				scrollablePanel = GetScrollableCellsPanel( presenter );
			}
			if( scrollablePanel is null )
				return false;

			if( !ReferenceEquals( presenter.TableViewRow, row ) || !ReferenceEquals( presenter.TableView, this ) )
			{
				SetPresenterTableViewRow( presenter, row );
				SetPresenterTableView( presenter, this );
			}
			if( presenter.TableView is null )
				return false;

			int visibleColumns = 0, visibleScrollable = 0;
			foreach( TableViewColumn column in Columns )
			{
				if( column.Visibility != Visibility.Visible )
					continue;
				visibleColumns++;
				if( !column.IsFrozen )
					visibleScrollable++;
			}
			if( visibleColumns == 0 )
				return true;

			if( row.Cells.Count < visibleColumns || ( visibleScrollable > 0 && scrollablePanel.Children.Count < visibleScrollable ) )
			{
				EnsureCellsFlag( row ) = true;
				CallEnsureCells( row );
				presenter.InvalidateMeasure();
				row.InvalidateMeasure();
			}
			return row.Cells.Count >= visibleColumns && ( visibleScrollable == 0 || scrollablePanel.Children.Count >= visibleScrollable );
		}
		catch( Exception ex ) when( ex is MissingMethodException or MissingFieldException )
		{
			return true;
		}
	}

	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "EnsureCells" )]
	private static extern void CallEnsureCells( TableViewRow row );
	[UnsafeAccessor( UnsafeAccessorKind.Field, Name = "_ensureCells" )]
	private static extern ref bool EnsureCellsFlag( TableViewRow row );
	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "set_TableView" )]
	private static extern void SetRowTableView( TableViewRow row, TableView? tableView );
	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "set_TableView" )]
	private static extern void SetPresenterTableView( TableViewRowPresenter presenter, TableView? tableView );
	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "set_TableViewRow" )]
	private static extern void SetPresenterTableViewRow( TableViewRowPresenter presenter, TableViewRow? row );
	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "get_ScrollableCellsPanel" )]
	private static extern Panel? GetScrollableCellsPanel( TableViewRowPresenter presenter );
#endif
}
