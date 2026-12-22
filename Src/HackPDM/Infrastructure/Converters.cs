using System;
using System.Collections.Generic;
using System.Globalization;

using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Theming;
using HackPDM.FileManager;
using HackPDM.Storage;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

using Windows.Foundation;
using Windows.UI;

namespace HackPDM.Infrastructure;

public abstract class OneWayConverter : IValueConverter
{
	public abstract object? Convert( object? value, Type targetType, object? parameter, string language );

	public object ConvertBack( object? value, Type targetType, object? parameter, string language )
		=> throw new NotSupportedException();
}

public sealed partial class ValueTextConverter : OneWayConverter
{
	public override object? Convert( object? value, Type targetType, object? parameter, string language )
		=> value?.ToString() ?? string.Empty;
}

public sealed partial class FileSizeConverter : OneWayConverter
{
	public override object? Convert( object? value, Type targetType, object? parameter, string language ) => value switch {
		long bytes => EntryListRules.FormatFileSize( bytes ),
		int bytes => EntryListRules.FormatFileSize( bytes ),
		null => string.Empty,
		_ => value,
	};
}

public sealed partial class LocalDateTimeConverter : OneWayConverter
{
	public override object? Convert( object? value, Type targetType, object? parameter, string language )
		=> value is DateTime dt ? EntryListRules.FormatLocalDate( dt, CultureInfo.CurrentCulture ) : string.Empty;
}

public sealed partial class EntryTypeConverter : OneWayConverter
{
	public override object? Convert( object? value, Type targetType, object? parameter, string language )
		=> EntryListRules.FormatType( value as string );
}

public sealed partial class EntryStatusConverter : OneWayConverter
{
	public override object? Convert( object? value, Type targetType, object? parameter, string language )
		=> value is FileStatus status ? EntryListRules.FormatStatusCode( status ) : string.Empty;
}

public sealed partial class OperatorConverter : OneWayConverter
{
	public override object? Convert( object? value, Type targetType, object? parameter, string language )
		=> value is Operators op ? OperatorNames.ToOdoo( op ) : string.Empty;
}

/// <summary>"#AARRGGBB" or "#RRGGBB" to a cached SolidColorBrush.</summary>
public sealed partial class HexToBrushConverter : OneWayConverter
{
	private const int MaxCacheEntries = 256;
	private static readonly Dictionary<uint, SolidColorBrush> BrushCache = new();

	public override object? Convert( object? value, Type targetType, object? parameter, string language )
	{
		Color c = ToColor( value as string );
		uint key = ( (uint)c.A << 24 ) | ( (uint)c.R << 16 ) | ( (uint)c.G << 8 ) | c.B;
		if( BrushCache.TryGetValue( key, out SolidColorBrush? cached ) )
			return cached;
		SolidColorBrush brush = new( c );
		if( BrushCache.Count < MaxCacheEntries )
			BrushCache[ key ] = brush;
		return brush;
	}

	public static Color ToColor( string? hex )
		=> ArgbColor.TryParse( hex, out ArgbColor c ) ? c.ToUiColor() : default;
}

/// <summary>true -> Visible; pass "Invert" as ConverterParameter for the opposite.</summary>
public sealed partial class BoolToVisibilityConverter : OneWayConverter
{
	public override object? Convert( object? value, Type targetType, object? parameter, string language )
		=> ( ( value is true ) ^ ( parameter as string == "Invert" ) ).ToVisibility();
}

/// <summary>Cached status row tint and foreground brushes adapting to theme and saved color settings.</summary>
public static class StatusBrushes
{
	private const int StatusCount = (int)FileStatus.Unknown + 1;
	private const uint NvGradientColor = 0xFF7A5AD6;

	private static readonly Brush?[] TableRowCache = new Brush?[ StatusCount ];
	private static readonly Brush?[] GroupedRowCache = new Brush?[ StatusCount ];
	private static readonly SolidColorBrush?[] TextCache = new SolidColorBrush?[ StatusCount ];
	private static SolidColorBrush? s_fallbackDarkText;
	private static SolidColorBrush? s_fallbackLightText;
	private static bool _cachedDark;
	private static bool _themeSubscribed;

	public static void InvalidateCache()
	{
		Array.Clear( TableRowCache );
		Array.Clear( GroupedRowCache );
		Array.Clear( TextCache );
	}

	public static Brush? ForTableRow( FileStatus status ) => GetRowGradient( status, doublePainted: true );
	public static Brush? ForGroupedRow( FileStatus status ) => GetRowGradient( status, doublePainted: false );

	public static Brush DefaultTextBrush()
	{
		bool dark = AppComposition.Theme.IsDarkActive;
		SolidColorBrush fallback = dark
			? ( s_fallbackDarkText ??= new SolidColorBrush( Color.FromArgb( 0xFF, 0xE6, 0xE6, 0xEA ) ) )
			: ( s_fallbackLightText ??= new SolidColorBrush( Color.FromArgb( 0xFF, 0x1A, 0x1B, 0x21 ) ) );
		return ThemeResources.GetBrush(
			"OnSurfaceBrush",
			fallback,
			"TextFillColorPrimaryBrush" );
	}

	public static SolidColorBrush? TextBrush( FileStatus status )
	{
		if( !TryStatusIndex( status, out int idx ) )
			return null;
		if( TextCache[ idx ] is { } cached )
			return cached;

		(uint dark, uint light)? pair = status switch
		{
			FileStatus.Lo => ( 0xFFF5B971u, 0xFFB85D00u ),
			FileStatus.Ro => ( 0xFF79C8E8u, 0xFF0B67A3u ),
			FileStatus.Dt or FileStatus.Ds => ( 0xFFF47B7Bu, 0xFFB81D1Du ),
			FileStatus.Cm => ( 0xFF7CD67Cu, 0xFF247424u ),
			FileStatus.Co => ( 0xFFA4D16Fu, 0xFF4A6B1Bu ),
			FileStatus.Lm => ( 0xFFE8C85Au, 0xFF996D00u ),
			FileStatus.Nv => ( 0xFFB49AF7u, 0xFF5B3DB8u ),
			_ => null,
		};
		return pair is var (d, l)
			? TextCache[ idx ] = new SolidColorBrush( UiColors.ToUiColor( _cachedDark ? d : l ) )
			: null;
	}

	private static bool TryStatusIndex( FileStatus status, out int idx )
	{
		if( !_themeSubscribed ) {
			_themeSubscribed = true;
			AppComposition.Theme.ThemeChanged += InvalidateCache;
		}
		bool dark = AppComposition.Theme.IsDarkActive;
		if( dark != _cachedDark ) {
			_cachedDark = dark;
			InvalidateCache();
		}
		idx = ( int )status;
		return ( uint )idx < StatusCount;
	}

	private static Brush? GetRowGradient( FileStatus status, bool doublePainted )
	{
		if( !TryStatusIndex( status, out int idx ) )
			return null;
		Brush?[] cache = doublePainted ? TableRowCache : GroupedRowCache;
		if( cache[ idx ] is { } cached )
			return cached;

		var colors = UIStorage.ColorData;
		(Color Base, byte Start, byte Mid)? spec = status switch
		{
			FileStatus.Lo => ( colors.OrangeEntry.ToUiColor(), Pick( 28, 52 ), Pick( 8, 14 ) ),
			FileStatus.Ro => ( colors.BlueEntry.ToUiColor(), Pick( 28, 52 ), Pick( 8, 14 ) ),
			FileStatus.Dt or FileStatus.Ds => ( colors.DarkRed.ToUiColor(), Pick( 42, 76 ), Pick( 12, 22 ) ),
			FileStatus.Cm or FileStatus.Co => ( colors.DarkOliveGreen.ToUiColor(), Pick( 38, 68 ), Pick( 10, 18 ) ),
			FileStatus.Lm => ( colors.MustardYellow.ToUiColor(), Pick( 26, 46 ), Pick( 7, 12 ) ),
			FileStatus.Nv => ( UiColors.ToUiColor( NvGradientColor ), Pick( 26, 46 ), Pick( 7, 12 ) ),
			_ => null,
		};
		if( spec is not var (c, startAlpha, midAlpha) )
			return null;

		LinearGradientBrush brush = new() { StartPoint = new Point( 0, 0.5 ), EndPoint = new Point( 1, 0.5 ) };
		foreach( (byte alpha, double offset) in ( (byte, double)[] )[ (startAlpha, 0.0), (midAlpha, 0.55), (0, 1.0) ] )
			brush.GradientStops.Add( new GradientStop { Color = Color.FromArgb( alpha, c.R, c.G, c.B ), Offset = offset } );
		return cache[ idx ] = brush;

		byte Pick( byte tableAlpha, byte groupedAlpha ) => doublePainted ? tableAlpha : groupedAlpha;
	}
}

public sealed partial class StatusRowBackgroundConverter : OneWayConverter
{
	public override object? Convert( object? value, Type targetType, object? parameter, string language )
		=> value is FileStatus status ? StatusBrushes.ForGroupedRow( status ) : null;
}

public sealed partial class StatusTextBrushConverter : OneWayConverter
{
	public override object? Convert( object? value, Type targetType, object? parameter, string language )
		=> value is FileStatus status && StatusBrushes.TextBrush( status ) is { } brush
			? brush
			: StatusBrushes.DefaultTextBrush();
}