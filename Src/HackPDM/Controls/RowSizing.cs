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
	private double _scale = AccessibilitySettings.RowScaleFor( UIStorage.GlobalData.Accessibility.TextSize );

	public GroupedEntryColumnWidths() => RowSizing.RegisterGroupedColumns( this );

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
/// Scales row heights, font sizes, and fixed-width columns for Settings → Accessibility (Text size and Comfortable row spacing).
/// </summary>
public static class RowSizing
{
	private const double TableMinGap = 4;
	private const double MinFontSize = 9;
	private const int PruneInterval = 256;

	private static readonly List<WeakReference<FrameworkElement>> Rows = [];
	private static readonly List<WeakReference<GroupedEntryColumnWidths>> GroupedColumnSets = [];
	private static int _registrationsSincePrune;

	public static readonly DependencyProperty BaseHeightProperty = DependencyProperty.RegisterAttached(
		"BaseHeight", typeof( double ), typeof( RowSizing ), new PropertyMetadata( double.NaN, OnBaseChanged ) );

	public static readonly DependencyProperty BaseFontSizeProperty = DependencyProperty.RegisterAttached(
		"BaseFontSize", typeof( double ), typeof( RowSizing ), new PropertyMetadata( double.NaN, OnBaseChanged ) );

	public static readonly DependencyProperty ScalesColumnsProperty = DependencyProperty.RegisterAttached(
		"ScalesColumns", typeof( bool ), typeof( RowSizing ), new PropertyMetadata( false, OnBaseChanged ) );

	private static readonly DependencyProperty BaseWidthProperty = DependencyProperty.RegisterAttached(
		"BaseWidth", typeof( double ), typeof( RowSizing ), new PropertyMetadata( double.NaN ) );

	private static readonly DependencyProperty AppliedWidthProperty = DependencyProperty.RegisterAttached(
		"AppliedWidth", typeof( double ), typeof( RowSizing ), new PropertyMetadata( double.NaN ) );

	private static readonly DependencyProperty RegisteredProperty = DependencyProperty.RegisterAttached(
		"Registered", typeof( bool ), typeof( RowSizing ), new PropertyMetadata( false ) );

	public static double GetBaseHeight( DependencyObject element ) => (double)element.GetValue( BaseHeightProperty );
	public static void SetBaseHeight( DependencyObject element, double value ) => element.SetValue( BaseHeightProperty, value );

	public static double GetBaseFontSize( DependencyObject element ) => (double)element.GetValue( BaseFontSizeProperty );
	public static void SetBaseFontSize( DependencyObject element, double value ) => element.SetValue( BaseFontSizeProperty, value );

	public static bool GetScalesColumns( DependencyObject element ) => (bool)element.GetValue( ScalesColumnsProperty );
	public static void SetScalesColumns( DependencyObject element, bool value ) => element.SetValue( ScalesColumnsProperty, value );

	private static AccessibilitySettings Settings => UIStorage.GlobalData.Accessibility;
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
		foreach( TableViewColumn column in table.Columns )
		{
			if( !column.Width.IsAbsolute )
				continue;
			double shown = column.Width.Value;
			double baseWidth = (double)column.GetValue( BaseWidthProperty );
			double applied = (double)column.GetValue( AppliedWidthProperty );
			if( double.IsNaN( baseWidth ) )
				baseWidth = shown;
			else if( !double.IsNaN( applied ) && Math.Abs( applied - shown ) > 0.5 )
				baseWidth = shown / ( applied / baseWidth );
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
		ForEachAlive( GroupedColumnSets, widths => widths.UpdateScale( scale ) );
		ForEachAlive( Rows, Apply );
	}

	private static void ForEachAlive<T>( List<WeakReference<T>> list, Action<T> action ) where T : class
	{
		list.RemoveAll( static r => !r.TryGetTarget( out _ ) );
		foreach( WeakReference<T> entry in list )
		{
			if( entry.TryGetTarget( out T? target ) )
				action( target );
		}
	}

	private static void OnBaseChanged( DependencyObject d, DependencyPropertyChangedEventArgs e )
	{
		if( d is not FrameworkElement element )
			return;
		if( !(bool)element.GetValue( RegisteredProperty ) )
		{
			element.SetValue( RegisteredProperty, true );
			Rows.Add( new( element ) );
			if( ++_registrationsSincePrune >= PruneInterval )
			{
				_registrationsSincePrune = 0;
				Rows.RemoveAll( static r => !r.TryGetTarget( out _ ) );
			}

			if( element is TableView table )
				table.Loaded += static ( sender, _ ) => ScaleColumns( (TableView)sender );
			else if( element is Grid grid )
				grid.Loaded += static ( sender, _ ) =>
				{
					if( GetScalesColumns( (Grid)sender ) )
						ScaleGridColumns( (Grid)sender );
				};
		}
		Apply( element );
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
			control.FontSize = Math.Max( MinFontSize, baseFont + settings.ListFontDelta );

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
