using System;
using System.Collections.Generic;

using HackPDM.Core.Configuration;
using HackPDM.Storage;

using CommunityToolkit.Mvvm.ComponentModel;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;

using WinUI.TableView;

namespace HackPDM.Controls;

/// <summary>Shared scaled column widths for the grouped entry list so rows do not attach per-row <c>Loaded</c> handlers.</summary>
[Bindable]
public sealed partial class GroupedEntryColumnWidths : ObservableObject
{
	private double _scale;

	public GroupedEntryColumnWidths()
	{
		_scale = AccessibilitySettings.RowScaleFor( UIStorage.GlobalData.Accessibility.TextSize );
		RowSizing.RegisterGroupedColumns( this );
	}

	public GridLength Icon => Scale( 36 );
	public GridLength Type => Scale( 75 );
	public GridLength Size => Scale( 75 );
	public GridLength Status => Scale( 105 );
	public GridLength Checkout => Scale( 95 );
	public GridLength LocalDate => Scale( 140 );
	public GridLength RemoteDate => Scale( 140 );

	private GridLength Scale( double baseWidth ) => new( Math.Round( baseWidth * _scale ) );

	internal void UpdateScale( double scale )
	{
		if( Math.Abs( _scale - scale ) < 1e-6 )
			return;
		_scale = scale;
		OnPropertyChanged( string.Empty );
	}
}

/// <summary>
/// Row sizes for Settings → Accessibility (Text size and Comfortable row spacing). A list, tree or table row declares
/// its normal height with <c>common:RowSizing.BaseHeight</c> (in a style setter or on the element), and optionally
/// its normal font size with <c>common:RowSizing.BaseFontSize</c>; it then gets the size
/// <see cref="AccessibilitySettings"/> asks for, and follows the settings live while it is open.
/// On a <see cref="TableView"/> the height sets <see cref="TableView.RowHeight"/> (cells bind to it); on anything else
/// it sets <see cref="FrameworkElement.MinHeight"/>, so content taller than the row still fits.
/// A table's fixed-width columns are widened or narrowed with the text too (<see cref="ColumnWidth"/>), so larger
/// text doesn't run into the next column; widths the app saves stay at their normal size (<see cref="NormalWidth"/>).
/// </summary>
public static class RowSizing
{
	/// <summary>How much shorter a table's minimum row is than its row height (32 and 36).</summary>
	private const double TableMinGap = 4;

	private static readonly List<WeakReference<FrameworkElement>> Rows = [];
	private static readonly List<WeakReference<GroupedEntryColumnWidths>> GroupedColumnSets = [];
	private static int _registrationsSincePrune;

	public static readonly DependencyProperty BaseHeightProperty = DependencyProperty.RegisterAttached(
		"BaseHeight", typeof( double ), typeof( RowSizing ), new PropertyMetadata( double.NaN, OnBaseChanged ) );

	public static readonly DependencyProperty BaseFontSizeProperty = DependencyProperty.RegisterAttached(
		"BaseFontSize", typeof( double ), typeof( RowSizing ), new PropertyMetadata( double.NaN, OnBaseChanged ) );

	/// <summary>
	/// On a <see cref="Grid"/> laid out as table columns (the grouped entry list's header and rows): its fixed-width
	/// columns follow the text size like a table's.
	/// </summary>
	public static readonly DependencyProperty ScalesColumnsProperty = DependencyProperty.RegisterAttached(
		"ScalesColumns", typeof( bool ), typeof( RowSizing ), new PropertyMetadata( false, OnBaseChanged ) );

	public static bool GetScalesColumns( DependencyObject element ) => (bool)element.GetValue( ScalesColumnsProperty );
	public static void SetScalesColumns( DependencyObject element, bool value ) => element.SetValue( ScalesColumnsProperty, value );

	/// <summary>A column's width at Medium text; NaN until first seen.</summary>
	private static readonly DependencyProperty BaseWidthProperty = DependencyProperty.RegisterAttached(
		"BaseWidth", typeof( double ), typeof( RowSizing ), new PropertyMetadata( double.NaN ) );

	/// <summary>The width last set from <see cref="BaseWidthProperty"/>, to tell a user's resize from our own.</summary>
	private static readonly DependencyProperty AppliedWidthProperty = DependencyProperty.RegisterAttached(
		"AppliedWidth", typeof( double ), typeof( RowSizing ), new PropertyMetadata( double.NaN ) );

	private static readonly DependencyProperty RegisteredProperty = DependencyProperty.RegisterAttached(
		"Registered", typeof( bool ), typeof( RowSizing ), new PropertyMetadata( false ) );

	public static double GetBaseHeight( DependencyObject element ) => (double)element.GetValue( BaseHeightProperty );
	public static void SetBaseHeight( DependencyObject element, double value ) => element.SetValue( BaseHeightProperty, value );

	public static double GetBaseFontSize( DependencyObject element ) => (double)element.GetValue( BaseFontSizeProperty );
	public static void SetBaseFontSize( DependencyObject element, double value ) => element.SetValue( BaseFontSizeProperty, value );

	private static AccessibilitySettings Settings => UIStorage.GlobalData.Accessibility;

	/// <summary>How much fixed column widths grow or shrink with the text size (same as row heights).</summary>
	private static double ColumnScale => AccessibilitySettings.RowScaleFor( Settings.TextSize );

	/// <summary>Sets a column to <paramref name="normalWidth"/> (its width at Medium text), scaled to the text size.</summary>
	public static void SetColumnWidth( TableViewColumn column, double normalWidth )
	{
		column.SetValue( BaseWidthProperty, normalWidth );
		double width = Math.Round( normalWidth * ColumnScale );
		column.SetValue( AppliedWidthProperty, width );
		column.Width = new GridLength( width );
	}

	/// <summary>A width shown on screen, converted back to its size at Medium text (for saving).</summary>
	public static double NormalWidth( double shownWidth ) => shownWidth / ColumnScale;

	/// <summary>Scales a table's fixed-width columns to the text size; a column the user resized keeps its new size.</summary>
	public static void ScaleColumns( TableView table )
	{
		double scale = ColumnScale;
		foreach( TableViewColumn column in table.Columns )
		{
			if( !column.Width.IsAbsolute )
				continue;
			double shown = column.Width.Value;
			double baseWidth = (double)column.GetValue( BaseWidthProperty );
			double applied = (double)column.GetValue( AppliedWidthProperty );
			if( double.IsNaN( baseWidth ) )
				baseWidth = shown; // first time: the width from the page is the Medium width
			else if( !double.IsNaN( applied ) && Math.Abs( applied - shown ) > 0.5 )
				baseWidth = shown / ( applied / baseWidth ); // resized by the user since: keep it, at the scale it was made in
			SetColumnWidth( column, baseWidth );
		}
	}

	internal static void RegisterGroupedColumns( GroupedEntryColumnWidths widths )
	{
		GroupedColumnSets.RemoveAll( static r => !r.TryGetTarget( out _ ) );
		GroupedColumnSets.Add( new( widths ) );
	}

	/// <summary>Resizes every list, tree and table row on screen to the current settings.</summary>
	public static void RefreshAll()
	{
		double scale = ColumnScale;
		GroupedColumnSets.RemoveAll( static r => !r.TryGetTarget( out _ ) );
		foreach( var entry in GroupedColumnSets )
		{
			if( entry.TryGetTarget( out var widths ) )
				widths.UpdateScale( scale );
		}
		Rows.RemoveAll( static r => !r.TryGetTarget( out _ ) );
		foreach( var row in Rows )
		{
			if( row.TryGetTarget( out var element ) )
				Apply( element );
		}
	}

	private static void OnBaseChanged( DependencyObject d, DependencyPropertyChangedEventArgs e )
	{
		if( d is not FrameworkElement element )
			return;
		if( !(bool)element.GetValue( RegisteredProperty ) )
		{
			element.SetValue( RegisteredProperty, true );
			Register( element );
			// a table's columns come from its page after the style sets the row size
			if( element is TableView table )
				table.Loaded += static ( sender, _ ) => ScaleColumns( (TableView)sender );
			// a grid's column definitions are parsed after this attribute is set
			else if( element is Grid grid )
				grid.Loaded += static ( sender, _ ) =>
				{
					if( GetScalesColumns( (Grid)sender ) )
						ScaleGridColumns( (Grid)sender );
				};
		}
		Apply( element );
	}

	private static void Register( FrameworkElement element )
	{
		Rows.Add( new( element ) );
		// tree and list containers come and go as folders open; drop the collected ones now and then
		if( ++_registrationsSincePrune >= 256 )
		{
			_registrationsSincePrune = 0;
			Rows.RemoveAll( static r => !r.TryGetTarget( out _ ) );
		}
	}

	private static void ScaleGridColumns( Grid grid )
	{
		double scale = ColumnScale;
		foreach( ColumnDefinition column in grid.ColumnDefinitions )
		{
			if( !column.Width.IsAbsolute )
				continue;
			double baseWidth = (double)column.GetValue( BaseWidthProperty );
			if( double.IsNaN( baseWidth ) )
			{
				baseWidth = column.Width.Value;
				column.SetValue( BaseWidthProperty, baseWidth );
			}
			column.Width = new GridLength( Math.Round( baseWidth * scale ) );
		}
	}

	private static void Apply( FrameworkElement element )
	{
		AccessibilitySettings settings = Settings;
		if( element is Grid grid && GetScalesColumns( grid ) )
			ScaleGridColumns( grid );
		double baseFont = GetBaseFontSize( element );
		if( !double.IsNaN( baseFont ) && element is Control control )
			control.FontSize = Math.Max( 9, baseFont + settings.ListFontDelta );

		double baseHeight = GetBaseHeight( element );
		if( double.IsNaN( baseHeight ) )
			return;
		double height = settings.RowHeight( baseHeight );
		if( element is TableView table )
		{
			table.RowMinHeight = Math.Max( 0, height - TableMinGap );
			table.RowHeight = height;
			if( table.IsLoaded )
				ScaleColumns( table );
		}
		else
		{
			element.MinHeight = height;
		}
	}
}
