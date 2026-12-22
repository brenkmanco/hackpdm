using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using CommunityToolkit.Mvvm.ComponentModel;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;
using HackPDM.Storage;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

using WinUI.TableView;

namespace HackPDM.Controls;

/// <summary>Shared scaled column widths for the grouped entry list so rows do not attach per-row <c>Loaded</c> handlers.</summary>
[Bindable]
public sealed partial class GroupedEntryColumnWidths : ObservableObject
{
	private double _scale = UIStorage.GlobalData.Accessibility.ColumnScale;
	private double _padX = UIStorage.GlobalData.Accessibility.EffectiveCellPadX;
	private double _tracking = UIStorage.GlobalData.Accessibility.EffectiveTracking;
	private double _iconWidth = RowSizing.ComputeGroupedIconColumnWidth( UIStorage.GlobalData.Accessibility );

	public GroupedEntryColumnWidths() => RowSizing.RegisterGroupedColumns( this );

	public GridLength Icon => new( _iconWidth );
	public GridLength Type => Scale( 74 );
	public GridLength Size => Scale( 90 );
	public GridLength Status => Scale( 80 );
	public GridLength Checkout => Scale( 106 );
	public GridLength LocalDate => Scale( 180 );
	public GridLength RemoteDate => Scale( 180 );

	private GridLength Scale( double baseWidth ) => new( RowSizing.ScaledColumnWidth( baseWidth ) );

	internal void UpdateScale( double scale, double iconWidth )
	{
		AccessibilitySettings s = UIStorage.GlobalData.Accessibility;
		if( Math.Abs( _scale - scale ) < 1e-6
			&& Math.Abs( _iconWidth - iconWidth ) < 1e-6
			&& Math.Abs( _padX - s.EffectiveCellPadX ) < 1e-6
			&& Math.Abs( _tracking - s.EffectiveTracking ) < 1e-6 )
			return;
		_scale = scale;
		_padX = s.EffectiveCellPadX;
		_tracking = s.EffectiveTracking;
		_iconWidth = iconWidth;
		OnPropertyChanged( string.Empty );
	}
}

/// <summary>
/// Scales row heights, tree heights, font sizes, cell padding, tracking, icons, and fixed-width columns
/// for Settings → Accessibility.
/// </summary>
public static class RowSizing
{
	private const double TableMinGap = 4;
	private const double MinFontSize = 9;
	private const double IconVerticalPadTotal = 4.0;
	private const double FolderIconVerticalPadTotal = 10.0;
	private const double GroupedEntryBaseHeight = AccessibilitySettings.DefaultRowHeight;
	private const double IconBaseRatio = 29.0 / 24.0;
	private const double ColumnChromeOverhead = 16.0;
	private const double DefaultNonTextWidth = ColumnChromeOverhead + 12.0;
	private const int PruneInterval = 256;

	private sealed class AppliedStyleState
	{
		public int Revision;
		public double RowHeight = double.NaN;
		public int CellCount = -1;
	}

	private static readonly List<WeakReference<FrameworkElement>> Rows = [];
	private static readonly List<WeakReference<GroupedEntryColumnWidths>> GroupedColumnSets = [];
	private static readonly ConditionalWeakTable<DependencyObject, AppliedStyleState> StyledContainers = new();
	private static int _settingsRevision = 1;
	private static int _registrationsSincePrune;

	public static readonly DependencyProperty BaseHeightProperty = DependencyProperty.RegisterAttached(
		"BaseHeight", typeof( double ), typeof( RowSizing ), new PropertyMetadata( double.NaN, OnBaseChanged ) );

	public static readonly DependencyProperty BaseFontSizeProperty = DependencyProperty.RegisterAttached(
		"BaseFontSize", typeof( double ), typeof( RowSizing ), new PropertyMetadata( double.NaN, OnBaseChanged ) );

	public static readonly DependencyProperty ScalesColumnsProperty = DependencyProperty.RegisterAttached(
		"ScalesColumns", typeof( bool ), typeof( RowSizing ), new PropertyMetadata( false, OnBaseChanged ) );

	public static readonly DependencyProperty ScalesIconProperty = DependencyProperty.RegisterAttached(
		"ScalesIcon", typeof( bool ), typeof( RowSizing ), new PropertyMetadata( false, OnBaseChanged ) );

	private static readonly DependencyProperty BaseWidthProperty = DependencyProperty.RegisterAttached(
		"BaseWidth", typeof( double ), typeof( RowSizing ), new PropertyMetadata( double.NaN ) );

	private static readonly DependencyProperty AppliedWidthProperty = DependencyProperty.RegisterAttached(
		"AppliedWidth", typeof( double ), typeof( RowSizing ), new PropertyMetadata( double.NaN ) );

	private static readonly DependencyProperty RegisteredProperty = DependencyProperty.RegisterAttached(
		"Registered", typeof( bool ), typeof( RowSizing ), new PropertyMetadata( false ) );

	public static double GetBaseHeight( DependencyObject element ) => ( double )element.GetValue( BaseHeightProperty );
	public static void SetBaseHeight( DependencyObject element, double value ) => element.SetValue( BaseHeightProperty, value );

	public static double GetBaseFontSize( DependencyObject element ) => ( double )element.GetValue( BaseFontSizeProperty );
	public static void SetBaseFontSize( DependencyObject element, double value ) => element.SetValue( BaseFontSizeProperty, value );

	public static bool GetScalesColumns( DependencyObject element ) => ( bool )element.GetValue( ScalesColumnsProperty );
	public static void SetScalesColumns( DependencyObject element, bool value ) => element.SetValue( ScalesColumnsProperty, value );

	public static bool GetScalesIcon( DependencyObject element ) => ( bool )element.GetValue( ScalesIconProperty );
	public static void SetScalesIcon( DependencyObject element, bool value ) => element.SetValue( ScalesIconProperty, value );

	private static AccessibilitySettings Settings => UIStorage.GlobalData.Accessibility;
	private static double ColumnScale => Settings.ColumnScale;
	private static double FontTrackScale
		=> ( Settings.EffectiveListFontSize / AccessibilitySettings.DefaultListFont )
		* ( 1.0 + Math.Max( 0, Settings.EffectiveTracking * 2.5 ) );

	internal static double ScaledColumnWidth( double normalWidth )
	{
		double textPart = Math.Max( 10, normalWidth - DefaultNonTextWidth );
		return Math.Max( 26, Math.Round( textPart * FontTrackScale + ColumnChromeOverhead + 2 * Settings.EffectiveCellPadX ) );
	}

	/// <summary>Sets a column to <paramref name="normalWidth"/> (its width at Medium text), scaled to font, tracking, and cell padding.</summary>
	public static void SetColumnWidth( TableViewColumn column, double normalWidth )
	{
		column.SetValue( BaseWidthProperty, normalWidth );
		double width = ScaledColumnWidth( normalWidth );
		column.SetValue( AppliedWidthProperty, width );
		column.Width = new GridLength( width );
	}

	/// <summary>A width shown on screen, converted back to its size at Medium text (for saving).</summary>
	public static double NormalWidth( double shownWidth )
		=> Math.Max( 26, ( shownWidth - ColumnChromeOverhead - 2 * Settings.EffectiveCellPadX ) / FontTrackScale + DefaultNonTextWidth );

	/// <summary>Scales a table's fixed-width columns to the text size; a column the user resized keeps its new size.</summary>
	public static void ScaleColumns( TableView table )
	{
		AccessibilitySettings settings = Settings;
		foreach( TableViewColumn column in table.Columns ) {
			if( !column.Width.IsAbsolute )
				continue;
			if( column is TableViewTemplateColumn && column.SortMemberPath is null && !column.CanSort ) {
				double rowH = table.RowHeight > 0 ? table.RowHeight : settings.RowHeight( AccessibilitySettings.DefaultRowHeight );
				double iconH = ComputeIconHeight( rowH );
				double iconColW = Math.Ceiling( Math.Round( iconH * IconBaseRatio ) + 2 + settings.EffectiveCellPadX * 2 );
				column.SetValue( BaseWidthProperty, iconColW / ColumnScale );
				column.SetValue( AppliedWidthProperty, iconColW );
				column.Width = new GridLength( iconColW );
				continue;
			}
			double shown = column.Width.Value;
			double baseWidth = (double)column.GetValue( BaseWidthProperty );
			double applied = (double)column.GetValue( AppliedWidthProperty );
			if( double.IsNaN( baseWidth ) )
				baseWidth = shown;
			else if( !double.IsNaN( applied ) && Math.Abs( applied - shown ) > 0.5 )
				baseWidth = NormalWidth( shown );
			SetColumnWidth( column, baseWidth );
		}
	}

	internal static double ComputeIconHeight( double containerRowHeight )
		=> Math.Max( 12, Math.Round( containerRowHeight - IconVerticalPadTotal ) );

	internal static double ComputeGroupedIconColumnWidth( AccessibilitySettings settings )
	{
		double rowH = Math.Max( AccessibilitySettings.MinRowHeight, settings.RowHeight( GroupedEntryBaseHeight ) );
		double iconH = ComputeIconHeight( rowH );
		return Math.Ceiling( Math.Round( iconH * IconBaseRatio ) + 6 );
	}

	internal static void RegisterGroupedColumns( GroupedEntryColumnWidths widths )
	{
		GroupedColumnSets.RemoveAll( static r => !r.TryGetTarget( out _ ) );
		GroupedColumnSets.Add( new( widths ) );
	}

	/// <summary>Resizes every list, tree, icon, and table row on screen to the current settings.</summary>
	public static void RefreshAll()
	{
		_settingsRevision++;
		AccessibilitySettings settings = Settings;
		double scale = ColumnScale;
		double groupedIconWidth = ComputeGroupedIconColumnWidth( settings );
		double entryRowH = settings.RowHeight( Math.Clamp( UIStorage.ColumnsInfo.RowHeight, AccessibilitySettings.MinRowHeight, AccessibilitySettings.MaxRowHeight ) );
		EntryIcons.UpdateTargetDipSize( ComputeIconHeight( entryRowH ) );
		ForEachAlive( GroupedColumnSets, widths => widths.UpdateScale( scale, groupedIconWidth ) );
		HashSet<TreeView> treesToRefresh = [];
		ForEachAlive( Rows, element => Apply( element, treesToRefresh ) );
		foreach( TreeView tree in treesToRefresh )
			TreeBranchGuides.RefreshTree( tree );
	}

	private static void ForEachAlive<T>( List<WeakReference<T>> list, Action<T> action ) where T : class
	{
		list.RemoveAll( static r => !r.TryGetTarget( out _ ) );
		foreach( WeakReference<T> entry in list ) {
			if( entry.TryGetTarget( out T? target ) )
				action( target );
		}
	}

	private static void OnBaseChanged( DependencyObject d, DependencyPropertyChangedEventArgs e )
	{
		if( d is not FrameworkElement element )
			return;
		if( !( bool )element.GetValue( RegisteredProperty ) ) {
			element.SetValue( RegisteredProperty, true );
			Rows.Add( new( element ) );
			if( ++_registrationsSincePrune >= PruneInterval ) {
				_registrationsSincePrune = 0;
				Rows.RemoveAll( static r => !r.TryGetTarget( out _ ) );
			}

			if( element is TableView table ) {
				table.Loaded += static ( sender, _ ) => {
					TableView tv = (TableView)sender;
					ScaleColumns( tv );
					double? rowH = tv.RowHeight > 0 ? tv.RowHeight : null;
					ApplySubtreeVisuals( tv, Settings, includeHeaders: true, rowH );
					tv.DispatcherQueue?.TryEnqueue( () => ApplySubtreeVisuals( tv, Settings, includeHeaders: true, tv.RowHeight > 0 ? tv.RowHeight : null ) );
				};
				table.ContainerContentChanging += static ( sender, args ) => {
					if( args.InRecycleQueue || args.ItemContainer is not FrameworkElement container )
						return;
					TableView? tv = sender as TableView;
					if( !( bool )container.GetValue( RegisteredProperty ) ) {
						container.SetValue( RegisteredProperty, true );
						container.Loaded += ( s, _ ) => ApplyTableRowIfStale( ( FrameworkElement )s, tv );
					}
					if( container.IsLoaded )
						ApplyTableRowIfStale( container, tv );
				};
			} else if( element is TreeViewItem item )
				item.Loaded += static ( sender, _ ) => ApplyTreeItemVisualsIfStale( ( TreeViewItem )sender, Settings );
			else if( element is ListViewItem listItem )
				listItem.Loaded += static ( sender, _ ) => ApplyListItemVisualsIfStale( ( ListViewItem )sender, Settings );
			else if( element is Grid grid )
				grid.Loaded += static ( sender, _ ) => { if( GetScalesColumns( ( Grid )sender ) ) ScaleGridColumns( ( Grid )sender ); };
		}
		Apply( element, treesToRefresh: null );
	}

	private static void ScaleGridColumns( Grid grid )
	{
		double scale = ColumnScale;
		foreach( ColumnDefinition column in grid.ColumnDefinitions ) {
			if( !column.Width.IsAbsolute )
				continue;
			double baseWidth = (double)column.GetValue( BaseWidthProperty );
			if( double.IsNaN( baseWidth ) )
				column.SetValue( BaseWidthProperty, baseWidth = column.Width.Value );
			column.Width = new GridLength( Math.Round( baseWidth * scale ) );
		}
	}

	private static void Apply( FrameworkElement element, HashSet<TreeView>? treesToRefresh )
	{
		AccessibilitySettings settings = Settings;
		if( GetScalesIcon( element ) ) {
			ApplyIconScale( element, settings );
			return;
		}
		if( element is Grid grid && GetScalesColumns( grid ) )
			ScaleGridColumns( grid );

		double baseFont = GetBaseFontSize( element );
		if( !double.IsNaN( baseFont ) && element is Control control ) {
			double targetFont = Math.Max( MinFontSize, settings.EffectiveListFontSize );
			FontFamily targetFamily = AccessibilityService.CurrentFontFamily;
			if( Math.Abs( control.FontSize - targetFont ) > 0.05 )
				control.FontSize = targetFont;
			if( !ReferenceEquals( control.FontFamily, targetFamily ) )
				control.FontFamily = targetFamily;
#if WINDOWS
			int spacing = settings.CharacterSpacing;
			if( control.CharacterSpacing != spacing )
				control.CharacterSpacing = spacing;
#endif
		}

		double baseHeight = GetBaseHeight( element );
		if( double.IsNaN( baseHeight ) )
			return;

		if( element is TableView table ) {
			double height = settings.RowHeight( baseHeight );
			double minHeight = Math.Max( 0, height - TableMinGap );
			if( Math.Abs( table.RowMinHeight - minHeight ) > 0.05 )
				table.RowMinHeight = minHeight;
			if( Math.Abs( table.RowHeight - height ) > 0.05 )
				table.RowHeight = height;
			EntryIcons.UpdateTargetDipSize( ComputeIconHeight( height ) );
			double headerH = Math.Clamp( Math.Round( settings.EffectiveChromeFontSize + 14 ), 22, 46 );
			double headerMinH = Math.Max( 0, headerH - TableMinGap );
			if( Math.Abs( table.HeaderRowHeight - headerH ) > 0.05 )
				table.HeaderRowHeight = headerH;
			if( Math.Abs( table.HeaderRowMinHeight - headerMinH ) > 0.05 )
				table.HeaderRowMinHeight = headerMinH;
			if( table.IsLoaded ) {
				ScaleColumns( table );
				ApplySubtreeVisuals( table, settings, includeHeaders: true, height );
			}
		} else if( element is TreeViewItem treeItem ) {
			double treeH = settings.EffectiveTreeHeight();
			if( Math.Abs( treeItem.MinHeight - treeH ) > 0.05 )
				treeItem.MinHeight = treeH;
			if( treeItem.IsLoaded ) {
				ApplyTreeItemVisualsIfStale( treeItem, settings );
				if( treesToRefresh is not null && treeItem.FindAncestor<TreeView>() is { } tree )
					treesToRefresh.Add( tree );
			}
		} else {
			double height = Math.Max( AccessibilitySettings.MinRowHeight, settings.RowHeight( baseHeight ) );
			if( Math.Abs( element.MinHeight - height ) > 0.05 )
				element.MinHeight = height;
			if( element.IsLoaded ) {
				AppliedStyleState state = StyledContainers.GetOrCreateValue( element );
				if( state.Revision != _settingsRevision || Math.Abs( state.RowHeight - height ) > 0.05 ) {
					ApplySubtreeVisuals( element, settings, includeHeaders: false, height );
					state.Revision = _settingsRevision;
					state.RowHeight = height;
				}
			}
		}
	}

	private static void ApplyIconScale( FrameworkElement element, AccessibilitySettings settings, double? containerRowHeight = null )
	{
		double rowH = containerRowHeight ?? ResolveIconContainerRowHeight( element, settings );
		double h = ComputeIconHeight( rowH );
		double w = Math.Round( h * IconBaseRatio );
		if( Math.Abs( element.Height - h ) > 0.05 )
			element.Height = h;
		if( Math.Abs( element.Width - w ) > 0.05 )
			element.Width = w;
	}

	private static double ResolveIconContainerRowHeight( FrameworkElement element, AccessibilitySettings settings )
	{
		if( element.FindAncestor<TableView>() is { } table ) {
			if( table.RowHeight > 0 )
				return table.RowHeight;
			double bh = GetBaseHeight( table );
			return settings.RowHeight( double.IsNaN( bh ) ? AccessibilitySettings.DefaultRowHeight : bh );
		}
		if( element.FindAncestor<ListViewItem>() is { } item ) {
			double bh = GetBaseHeight( item );
			if( !double.IsNaN( bh ) )
				return Math.Max( AccessibilitySettings.MinRowHeight, settings.RowHeight( bh ) );
		}
		return settings.RowHeight( AccessibilitySettings.DefaultRowHeight );
	}

	internal static void RefreshListItemIfStale( ListViewItem item )
	{
		if( item.IsLoaded ) {
			ApplyListItemVisualsIfStale( item, Settings );
		}
	}

	private static void ApplyListItemVisualsIfStale( ListViewItem item, AccessibilitySettings settings )
	{
		double baseHeight = GetBaseHeight( item );
		if( double.IsNaN( baseHeight ) ) {
			return;
		}
		double height = Math.Max( AccessibilitySettings.MinRowHeight, settings.RowHeight( baseHeight ) );
		if( Math.Abs( item.MinHeight - height ) > 0.05 ) {
			item.MinHeight = height;
		}
		AppliedStyleState state = StyledContainers.GetOrCreateValue( item );
		if( state.Revision == _settingsRevision && Math.Abs( state.RowHeight - height ) < 0.05 ) {
			return;
		}
		ApplySubtreeVisuals( item, settings, includeHeaders: false, height );
		state.Revision = _settingsRevision;
		state.RowHeight = height;
	}

	private static void ApplyTableRowIfStale( FrameworkElement row, TableView? table )
	{
		AccessibilitySettings settings = Settings;
		double rowH = table is { RowHeight: > 0 }
			? table.RowHeight
			: settings.RowHeight( AccessibilitySettings.DefaultRowHeight );
		int cellCount = row is TableViewRow tableRow ? tableRow.Cells.Count : -1;

		AppliedStyleState state = StyledContainers.GetOrCreateValue( row );
		if( state.Revision == _settingsRevision
			&& Math.Abs( state.RowHeight - rowH ) < 0.05
			&& ( cellCount < 0 || ( cellCount > 0 && state.CellCount == cellCount ) ) ) {
			return;
		}

		ApplySubtreeVisuals( row, settings, includeHeaders: false, rowH );
		state.Revision = _settingsRevision;
		state.RowHeight = rowH;
		state.CellCount = cellCount;

		// Only enqueue a single follow-up when a brand-new row hasn't materialized its cells yet.
		if( cellCount == 0 )
			row.DispatcherQueue?.TryEnqueue( () => ApplyTableRowIfStale( row, table ) );
	}

	private static void ApplySubtreeVisuals( DependencyObject root, AccessibilitySettings settings, bool includeHeaders, double? containerRowHeight = null )
	{
		FontFamily font = AccessibilityService.CurrentFontFamily;
		int spacing = settings.CharacterSpacing;
		double listFont = settings.EffectiveListFontSize;
		double headerFont = Math.Max( MinFontSize, settings.EffectiveChromeFontSize - 1.5 );
		Thickness cellPad = new( settings.EffectiveCellPadX, 0, settings.EffectiveCellPadX, 0 );

		AccessibilityService.WalkVisualTree( root, node => {
			switch( node ) {
				case TableViewColumnHeader header when includeHeaders:
				if( !ReferenceEquals( header.FontFamily, font ) ) {
					header.FontFamily = font;
				}
				if( Math.Abs( header.FontSize - headerFont ) > 0.05 ) {
					header.FontSize = headerFont;
				}
#if WINDOWS
				if( header.CharacterSpacing != spacing ) {
					header.CharacterSpacing = spacing;
				}
#endif
				if( header.Padding != cellPad ) {
					header.Padding = cellPad;
				}
				return true;
#if WINDOWS
				case TableViewGroupHeaderRow groupHeader:
				if( !ReferenceEquals( groupHeader.FontFamily, font ) ) {
					groupHeader.FontFamily = font;
				}
				if( Math.Abs( groupHeader.FontSize - headerFont ) > 0.05 ) {
					groupHeader.FontSize = headerFont;
				}
				if( groupHeader.CharacterSpacing != spacing ) {
					groupHeader.CharacterSpacing = spacing;
				}
				return false;
#endif
				case TableViewRow row:
				if( !ReferenceEquals( row.FontFamily, font ) )
					row.FontFamily = font;
				if( Math.Abs( row.FontSize - listFont ) > 0.05 )
					row.FontSize = listFont;
				return true;
				case TableViewCell cell:
				if( cell.Padding != cellPad )
					cell.Padding = cellPad;
				if( Math.Abs( cell.FontSize - listFont ) > 0.05 )
					cell.FontSize = listFont;
				return true;
				case TextBlock tb when !AccessibilityService.IsIconFont( tb.FontFamily ):
				if( !ReferenceEquals( tb.FontFamily, font ) )
					tb.FontFamily = font;
				if( tb.CharacterSpacing != spacing )
					tb.CharacterSpacing = spacing;
				double targetSize = ResolveTextBlockFontSize( tb, includeHeaders, headerFont, listFont );
				if( Math.Abs( tb.FontSize - targetSize ) > 0.05 )
					tb.FontSize = targetSize;
				return true;
				case FrameworkElement fe when GetScalesIcon( fe ):
				ApplyIconScale( fe, settings, containerRowHeight );
				return false;
				default:
				return true;
			}
		} );
	}

	private static void ApplyTreeItemVisualsIfStale( TreeViewItem item, AccessibilitySettings settings )
	{
		double treeH = settings.EffectiveTreeHeight();
		AppliedStyleState state = StyledContainers.GetOrCreateValue( item );
		if( state.Revision == _settingsRevision && Math.Abs( state.RowHeight - treeH ) < 0.05 )
			return;

		double listFont = settings.EffectiveListFontSize;
		double badgeFont = Math.Max( 8.5, listFont - 2.5 );
		double iconSize = Math.Max( 12, Math.Round( treeH - FolderIconVerticalPadTotal ) );
		FontFamily font = AccessibilityService.CurrentFontFamily;
		int spacing = settings.CharacterSpacing;

		AccessibilityService.WalkVisualTree( item, node => {
			if( !ReferenceEquals( node, item ) && node is TreeViewItem )
				return false;
			switch( node ) {
				case FrameworkElement fe when fe is ListViewItemPresenter || fe.Name is "ContentPresenterGrid" or "ContentPresenter":
				if( Math.Abs( fe.MinHeight - treeH ) > 0.05 )
					fe.MinHeight = treeH;
				return true;
				case FolderIcon icon:
				if( Math.Abs( icon.IconSize - iconSize ) > 0.05 )
					icon.IconSize = iconSize;
				return false;
				case TextBlock tb when !AccessibilityService.IsIconFont( tb.FontFamily ):
				if( !ReferenceEquals( tb.FontFamily, font ) )
					tb.FontFamily = font;
				if( tb.CharacterSpacing != spacing )
					tb.CharacterSpacing = spacing;
				double targetFont = tb.Parent is Border ? badgeFont : listFont;
				if( Math.Abs( tb.FontSize - targetFont ) > 0.05 )
					tb.FontSize = targetFont;
				return true;
				default:
				return true;
			}
		} );

		state.Revision = _settingsRevision;
		state.RowHeight = treeH;
	}

	private static double ResolveTextBlockFontSize( TextBlock tb, bool includeHeaders, double headerFont, double listFont )
	{
		if( includeHeaders && tb.FindAncestor<TableViewColumnHeader>() is not null ) {
			return headerFont;
		}
		if( tb.Parent is Border && tb.FindAncestor<ListViewItem>()?.Content is EntryGroupHeader ) {
			return Math.Max( MinFontSize, listFont - 3.0 );
		}
		return listFont;
	}
}