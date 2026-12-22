using System;
using System.Collections.Generic;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Storage;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

using WinUI.TableView;

namespace HackPDM.Infrastructure;

/// <summary>Applies and persists Accessibility and Typography settings (typeface, presets, sliders, contrast) live.</summary>
public static class AccessibilityService
{
	private const int SaveDebounceMs = 250;

	private static readonly string[] FontFamilyKeys =
	[
		"ContentControlThemeFontFamily",
		"DisplayLargeFontFamily", "DisplayMediumFontFamily", "DisplaySmallFontFamily",
		"HeadlineLargeFontFamily", "HeadlineMediumFontFamily", "HeadlineSmallFontFamily",
		"TitleLargeFontFamily", "TitleMediumFontFamily", "TitleSmallFontFamily",
		"BodyLargeFontFamily", "BodyMediumFontFamily", "BodySmallFontFamily",
		"LabelLargeFontFamily", "LabelMediumFontFamily", "LabelSmallFontFamily", "LabelExtraSmallFontFamily",
		"CaptionLargeFontFamily", "CaptionMediumFontFamily", "CaptionSmallFontFamily",
	];

	private static readonly DependencyProperty BaseChromeFontSizeProperty = DependencyProperty.RegisterAttached(
		"BaseChromeFontSize", typeof( double ), typeof( AccessibilityService ), new PropertyMetadata( double.NaN ) );

	private static readonly List<WeakReference<FrameworkElement>> Roots = [];
	private static (UiFontFamily Choice, FontFamily Value)? _cachedFont;
	private static DispatcherQueueTimer? _saveTimer;

	public static AccessibilitySettings Settings => UIStorage.GlobalData.Accessibility;
	public static TextSize TextSize => Settings.TextSize;
	public static UiFontFamily FontFamily => Settings.FontFamily;
	public static bool ComfortableRowSpacing => Settings.ComfortableRowSpacing;
	public static bool HighContrastText => Settings.HighContrastText;
	public static FontFamily CurrentFontFamily => GetFontFamily( Settings.FontFamily );

	public static string FontUriFor( UiFontFamily family ) =>
#if WINDOWS
		family switch
		{
			UiFontFamily.Barlow      => "ms-appx:///Assets/Fonts/Barlow-Regular.ttf#Barlow",
			UiFontFamily.OpenSans    => "ms-appx:///Assets/Fonts/OpenSans-Regular.ttf#Open Sans",
			UiFontFamily.SegoeUi     => "Segoe UI",
			UiFontFamily.IbmPlexSans => "ms-appx:///Assets/Fonts/IBMPlexSans-Regular.ttf#IBM Plex Sans",
			_                        => "ms-appx:///Assets/Fonts/Inter-Regular.ttf#Inter",
		};
#else
		family switch
		{
			UiFontFamily.Barlow      => "ms-appx:///Assets/Fonts/Barlow.ttf#Barlow",
			UiFontFamily.OpenSans    => "ms-appx:///Assets/Fonts/OpenSans.ttf#Open Sans",
			UiFontFamily.SegoeUi     => "Segoe UI, ms-appx:///Assets/Fonts/Inter.ttf#Inter",
			UiFontFamily.IbmPlexSans => "ms-appx:///Assets/Fonts/IBMPlexSans.ttf#IBM Plex Sans",
			_                        => "ms-appx:///Assets/Fonts/Inter.ttf#Inter",
		};
#endif

	public static FontFamily GetFontFamily( UiFontFamily family )
		=> _cachedFont is { } c && c.Choice == family ? c.Value : ( _cachedFont = (family, new FontFamily( FontUriFor( family ) )) ).Value.Value;

	public static void ApplyStartupResources( ResourceDictionary resources, AccessibilitySettings saved )
	{
		ApplyResources( resources, saved );
#if !WINDOWS
		Uno.UI.FeatureConfiguration.Font.DefaultTextFontFamily = FontUriFor( saved.FontFamily );
		Uno.UI.FeatureConfiguration.Font.TextScaleFactor = null;
#endif
	}

	public static void Attach( Window window )
	{
		if( window.Content is not FrameworkElement root )
			return;
		Roots.RemoveAll( r => !r.TryGetTarget( out FrameworkElement? existing ) || ReferenceEquals( existing, root ) );
		Roots.Add( new( root ) );
		ApplyToSubtree( root, Settings );
	}

	public static void ApplyToElement( FrameworkElement? element )
	{
		if( element is null )
			return;
		if( element.IsLoaded )
		{
			ApplyToSubtree( element, Settings );
			return;
		}
		RoutedEventHandler? onLoaded = null;
		onLoaded = ( sender, _ ) => { ( (FrameworkElement)sender ).Loaded -= onLoaded; ApplyToSubtree( (FrameworkElement)sender, Settings ); };
		element.Loaded += onLoaded;
	}

	public static void SetFontFamily( UiFontFamily family )
	{
		if( Settings.FontFamily == family )
			return;
		Settings.FontFamily = family;
		UIStorage.SaveSafe();
		RefreshAll();
	}

	public static void SetTextSize( TextSize size )
	{
		if( Settings.TextSize == size && !Settings.HasCustomOverrides )
			return;
		Settings.ApplyPreset( size );
		UIStorage.SaveSafe();
		RefreshAll();
	}

	public static void SetComfortableRowSpacing( bool on )
	{
		if( Settings.ComfortableRowSpacing == on )
			return;
		Settings.ComfortableRowSpacing = on;
		UIStorage.SaveSafe();
		RefreshAll();
	}

	public static void SetHighContrastText( bool on ) => AppComposition.Theme.SetHighContrastText( on );

	public static void UpdateTuning( Action<AccessibilitySettings> mutate )
	{
		mutate( Settings );
		RefreshAll();
		if( DispatcherQueue.GetForCurrentThread() is not { } queue )
		{
			UIStorage.SaveSafe();
			return;
		}
		if( _saveTimer is null )
		{
			_saveTimer = queue.CreateTimer();
			_saveTimer.Interval = TimeSpan.FromMilliseconds( SaveDebounceMs );
			_saveTimer.IsRepeating = false;
			_saveTimer.Tick += static ( _, _ ) => UIStorage.SaveSafe();
		}
		_saveTimer.Stop();
		_saveTimer.Start();
	}

	public static void RefreshAll()
	{
		AccessibilitySettings settings = Settings;
		if( Application.Current?.Resources is { } resources )
			ApplyResources( resources, settings );
#if !WINDOWS
		Uno.UI.FeatureConfiguration.Font.DefaultTextFontFamily = FontUriFor( settings.FontFamily );
#endif
		Roots.RemoveAll( static r => !r.TryGetTarget( out _ ) );
		foreach( WeakReference<FrameworkElement> weak in Roots )
		{
			if( weak.TryGetTarget( out FrameworkElement? root ) )
				ApplyToSubtree( root, settings );
		}
		RowSizing.RefreshAll();
	}

	internal static bool IsIconFont( FontFamily? ff )
		=> ff?.Source is { Length: > 0 } s
		&& ( s.Contains( "Icon", StringComparison.OrdinalIgnoreCase )
			|| s.Contains( "Symbol", StringComparison.OrdinalIgnoreCase )
			|| s.Contains( "MDL2", StringComparison.OrdinalIgnoreCase )
			|| s.Contains( "fluentui-assets", StringComparison.OrdinalIgnoreCase ) );

	internal static void WalkVisualTree( DependencyObject node, Func<DependencyObject, bool> visit )
	{
		if( !visit( node ) )
			return;
		int count = VisualTreeHelper.GetChildrenCount( node );
		for( int i = 0; i < count; i++ )
			WalkVisualTree( VisualTreeHelper.GetChild( node, i ), visit );
	}

	private static void ApplyResources( ResourceDictionary resources, AccessibilitySettings settings )
	{
		FontFamily font = GetFontFamily( settings.FontFamily );
		foreach( string key in FontFamilyKeys )
			ThemeResources.Set( resources, key, font );

		double chrome = settings.EffectiveChromeFontSize;
		ThemeResources.Set( resources, "TreeViewItemMinHeight", settings.EffectiveTreeHeight() );
		ThemeResources.Set( resources, "TabViewItemHeaderFontSize", chrome );
		ThemeResources.Set( resources, "TabViewItemMinHeight", Math.Clamp( Math.Round( chrome + 22 ), 32, 54 ) );
	}

	private static void ApplyToSubtree( DependencyObject root, AccessibilitySettings settings )
	{
		FontFamily font = GetFontFamily( settings.FontFamily );
		int spacing = settings.CharacterSpacing;
		double chromeFont = settings.EffectiveChromeFontSize;
		double chromeDelta = chromeFont - AccessibilitySettings.DefaultChromeFont;
		(bool ancestorChromeScaled, bool inTabViewItem) = GetAncestorChromeState( root );
		WalkChromeSubtree( root, font, spacing, chromeFont, chromeDelta, ancestorChromeScaled, inTabViewItem );
	}

	private static void WalkChromeSubtree(
		DependencyObject node,
		FontFamily font,
		int spacing,
		double chromeFont,
		double chromeDelta,
		bool ancestorChromeScaled,
		bool inTabViewItem )
	{
		bool nextAncestorScaled = ancestorChromeScaled;
		bool nextInTabViewItem = inTabViewItem;

		if( node is TabViewItem tabItem ) {
			if( !IsIconFont( tabItem.FontFamily ) ) {
				tabItem.FontFamily = font;
#if WINDOWS
				tabItem.CharacterSpacing = spacing;
#endif
				if( Math.Abs( tabItem.FontSize - chromeFont ) >= 0.05 ) {
					tabItem.FontSize = chromeFont;
				}
			}
			nextAncestorScaled = true;
			nextInTabViewItem = true;
		} else {
			if( node is FontIcon or SymbolIcon or TableViewRow or TreeViewItem or ListViewItem
				|| ( node is TableView or ListView && !double.IsNaN( RowSizing.GetBaseFontSize( node ) ) ) ) {
				return;
			}

			if( inTabViewItem && node is ContentPresenter presenter ) {
				if( Math.Abs( presenter.FontSize - chromeFont ) >= 0.05 ) {
					presenter.FontSize = chromeFont;
				}
			} else if( node is Control ctrl && !IsIconFont( ctrl.FontFamily ) ) {
				ctrl.FontFamily = font;
#if WINDOWS
				ctrl.CharacterSpacing = spacing;
#endif
				if( IsChromeControl( ctrl ) ) {
					if( !ancestorChromeScaled || HasOwnOrTrackedFontSize( ctrl, Control.FontSizeProperty ) ) {
						ApplyChromeSize( ctrl, chromeDelta );
					}
					nextAncestorScaled = true;
				}
			} else if( node is TextBlock tb && !IsIconFont( tb.FontFamily ) ) {
				tb.FontFamily = font;
				tb.CharacterSpacing = spacing;
				if( !ancestorChromeScaled || HasOwnOrTrackedFontSize( tb, TextBlock.FontSizeProperty ) ) {
					ApplyChromeSize( tb, chromeDelta );
				}
			}
		}

		int count = VisualTreeHelper.GetChildrenCount( node );
		for( int i = 0; i < count; i++ ) {
			WalkChromeSubtree(
				VisualTreeHelper.GetChild( node, i ),
				font,
				spacing,
				chromeFont,
				chromeDelta,
				nextAncestorScaled,
				nextInTabViewItem );
		}
	}

	private static (bool AncestorChromeScaled, bool InTabViewItem) GetAncestorChromeState( DependencyObject node )
	{
		bool ancestorChromeScaled = false;
		bool inTabViewItem = false;
		DependencyObject? parent = VisualTreeHelper.GetParent( node );
		while( parent is not null ) {
			if( parent is TabViewItem ) {
				return ( true, true );
			}
			if( parent is Control ctrl && IsChromeControl( ctrl ) ) {
				ancestorChromeScaled = true;
			}
			parent = VisualTreeHelper.GetParent( parent );
		}
		return ( ancestorChromeScaled, inTabViewItem );
	}

	private static bool IsChromeControl( Control ctrl )
		=> ctrl is ButtonBase or ComboBox or TextBox or BreadcrumbBar;

	private static bool HasOwnOrTrackedFontSize( DependencyObject element, DependencyProperty fontSizeProperty )
	{
		return !double.IsNaN( (double)element.GetValue( BaseChromeFontSizeProperty ) )
			|| !ReferenceEquals( element.ReadLocalValue( fontSizeProperty ), DependencyProperty.UnsetValue );
	}

	private static void ApplyChromeSize( FrameworkElement element, double delta )
	{
		double current = element switch
		{
			Control ctrl => ctrl.FontSize,
			TextBlock tb => tb.FontSize,
			_ => double.NaN,
		};
		if( double.IsNaN( current ) || current <= 0 ) {
			return;
		}
		double baseSize = (double)element.GetValue( BaseChromeFontSizeProperty );
		if( double.IsNaN( baseSize ) ) {
			baseSize = current;
			element.SetValue( BaseChromeFontSizeProperty, baseSize );
		}
		double next = Math.Clamp( baseSize + delta, 9, 28 );
		if( Math.Abs( current - next ) < 0.05 ) {
			return;
		}
		if( element is Control targetCtrl ) {
			targetCtrl.FontSize = next;
		} else if( element is TextBlock targetTb ) {
			targetTb.FontSize = next;
		}
	}
}