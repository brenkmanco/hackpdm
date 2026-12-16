using System;
using System.Collections.Generic;
#if !WINDOWS
using System.IO;
#endif
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.Input;

using HackPDM.Core.Configuration;
using HackPDM.Core.Services;
using HackPDM.Core.Theming;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
#if !WINDOWS

using SkiaSharp;
#endif

using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
#if WINDOWS
using Windows.Storage.Streams;
#endif
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace HackPDM.Infrastructure;

/// <summary>Navigation rail destination button with 56×32 indicator pill and label underneath.</summary>
public sealed partial class NavRailItem : Button
{
	public static readonly DependencyProperty GlyphProperty = Register<string>( nameof( Glyph ), string.Empty );
	public static readonly DependencyProperty LabelProperty = Register<string>( nameof( Label ), string.Empty );
	public static readonly DependencyProperty IsSelectedProperty = Register(
		nameof( IsSelected ), false, ( d, _ ) => ( (NavRailItem)d ).UpdateSelectionState( true ) );
	public static readonly DependencyProperty IconForegroundProperty = Register<Brush?>(
		nameof( IconForeground ), null, ( d, _ ) => ( (NavRailItem)d ).ApplyIconForeground() );
	public static readonly DependencyProperty SelectedIconForegroundProperty = Register<Brush?>(
		nameof( SelectedIconForeground ), null, ( d, _ ) => ( (NavRailItem)d ).ApplyIconForeground() );

	private FontIcon? _icon;

	public string Glyph
	{
		get => (string)GetValue( GlyphProperty );
		set => SetValue( GlyphProperty, value );
	}

	public string Label
	{
		get => (string)GetValue( LabelProperty );
		set => SetValue( LabelProperty, value );
	}

	public bool IsSelected
	{
		get => (bool)GetValue( IsSelectedProperty );
		set => SetValue( IsSelectedProperty, value );
	}

	public Brush? IconForeground
	{
		get => (Brush?)GetValue( IconForegroundProperty );
		set => SetValue( IconForegroundProperty, value );
	}

	public Brush? SelectedIconForeground
	{
		get => (Brush?)GetValue( SelectedIconForegroundProperty );
		set => SetValue( SelectedIconForegroundProperty, value );
	}

	protected override void OnApplyTemplate()
	{
		base.OnApplyTemplate();
		_icon = GetTemplateChild( "Icon" ) as FontIcon;
		UpdateSelectionState( false );
	}

	private void UpdateSelectionState( bool useTransitions )
	{
		VisualStateManager.GoToState( this, IsSelected ? "Selected" : "Unselected", useTransitions );
		ApplyIconForeground();
	}

	private void ApplyIconForeground()
	{
		if( _icon is null )
			return;
		Brush? target = IsSelected ? ( SelectedIconForeground ?? IconForeground ) : IconForeground;
		if( target is not null )
		{
			_icon.Foreground = target;
			return;
		}
		if( IsSelected
			&& Application.Current.Resources.TryGetValue( "OnSecondaryContainerBrush", out object? fallback )
			&& fallback is Brush brush )
		{
			_icon.Foreground = brush;
			return;
		}
		_icon.ClearValue( IconElement.ForegroundProperty );
	}

	private static DependencyProperty Register<T>( string name, T defaultValue, PropertyChangedCallback? cb = null )
		=> DependencyProperty.Register( name, typeof( T ), typeof( NavRailItem ), new PropertyMetadata( defaultValue, cb ) );
}

/// <summary>Common contract implemented by dockable/detachable tool panels (Status Log, Search Vault).</summary>
public interface IDockablePanel
{
	Window? HostWindow { get; set; }
	void SetHostMode( bool isDocked );
	void SetMinimalMode( bool minimal );
}

/// <summary>Zero-LINQ typed selection extractors for WinUI list/table controls.</summary>
public static class SelectionExtensions
{
	public static List<T> ExtractSelected<T>( this IList<object> items ) where T : class
	{
		if( items.Count == 0 )
			return [];
		List<T> selected = new( items.Count );
		for( int i = 0; i < items.Count; i++ )
		{
			if( items[ i ] is T match )
				selected.Add( match );
		}
		return selected;
	}

	public static T? FirstSelected<T>( this IList<object> items ) where T : class
	{
		for( int i = 0; i < items.Count; i++ )
		{
			if( items[ i ] is T match )
				return match;
		}
		return null;
	}
}

/// <summary>Converts between platform-neutral <see cref="ArgbColor"/>/packed ARGB and <see cref="Color"/>.</summary>
public static class UiColors
{
	public static Color ToUiColor( this ArgbColor c ) => Color.FromArgb( c.A, c.R, c.G, c.B );

	public static Color ToUiColor( uint argb )
		=> Color.FromArgb( (byte)( argb >> 24 ), (byte)( argb >> 16 ), (byte)( argb >> 8 ), (byte)argb );

	public static ArgbColor ToArgbColor( this Color c ) => new( c.A, c.R, c.G, c.B );
}

/// <summary>Lifecycle helpers for replacing or cancelling a nullable <see cref="CancellationTokenSource"/>.</summary>
public static class CtsHelper
{
	public static CancellationTokenSource Replace( ref CancellationTokenSource? slot )
	{
		CancellationTokenSource next = new();
		CancelAndDisposeInternal( Interlocked.Exchange( ref slot, next ) );
		return next;
	}

	public static CancellationTokenSource? TryLink( CancellationToken token, CancellationTokenSource lifetime )
	{
		try
		{
			return CancellationTokenSource.CreateLinkedTokenSource( token, lifetime.Token );
		}
		catch( ObjectDisposedException )
		{
			return null;
		}
	}

	public static (CancellationTokenSource OpCts, CancellationTokenSource? LinkedCts, CancellationToken Token) BeginLinked(
		ref CancellationTokenSource? slot,
		CancellationTokenSource lifetime )
	{
		CancellationTokenSource opCts = Replace( ref slot );
		CancellationTokenSource? linked = TryLink( opCts.Token, lifetime );
		return (opCts, linked, linked?.Token ?? new CancellationToken( canceled: true ));
	}

	public static void CancelAndDispose( ref CancellationTokenSource? slot )
		=> CancelAndDisposeInternal( Interlocked.Exchange( ref slot, null ) );

	public static void CancelAndDispose( CancellationTokenSource? cts )
		=> CancelAndDisposeInternal( cts );

	/// <summary>
	/// Waits for <paramref name="milliseconds"/> without throwing <see cref="TaskCanceledException"/>
	/// when <paramref name="token"/> is canceled; returns <see langword="false"/> if canceled.
	/// </summary>
	public static Task<bool> DelayAsync( int milliseconds, CancellationToken token )
		=> AsyncDelay.WaitAsync( milliseconds, token );

	private static void CancelAndDisposeInternal( CancellationTokenSource? cts )
	{
		if( cts is null )
			return;
		try
		{
			cts.Cancel();
		}
		catch( ObjectDisposedException ) { }
		finally
		{
			cts.Dispose();
		}
	}
}

public static class VisibilityExtensions
{
	public static Visibility ToVisibility( this bool visible ) => visible ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>Typed lookups against <see cref="Application.Resources"/> with optional fallback keys.</summary>
public static class ThemeResources
{
	public static TBrush? TryGetBrush<TBrush>( string key ) where TBrush : Brush
		=> Application.Current.Resources.TryGetValue( key, out object? value ) ? value as TBrush : null;

	public static Brush GetBrush( string primaryKey, Brush fallback, string? secondaryKey = null )
		=> TryGetBrush<Brush>( primaryKey )
			?? ( secondaryKey is not null ? TryGetBrush<Brush>( secondaryKey ) : null )
			?? fallback;

	/// <summary>Replaces a resource entry safely on WinUI 3, where overwriting an existing XBF key via indexer can throw E_FAIL.</summary>
	public static void Set( ResourceDictionary dict, object key, object value )
	{
		ArgumentNullException.ThrowIfNull( dict );
		ArgumentNullException.ThrowIfNull( key );
		if( dict.ContainsKey( key ) )
			dict.Remove( key );
		dict[ key ] = value;
	}
}

public static class ClipboardHelper
{
	public static bool TrySetText( string text, string logCategory = "Clipboard" )
	{
		try
		{
			DataPackage package = new();
			package.SetText( text );
			Clipboard.SetContent( package );
			return true;
		}
		catch( Exception ex )
		{
			HackLogger.Warn( logCategory, $"Failed to copy text to clipboard: {ex.Message}", ex );
			return false;
		}
	}
}

public static class KeyboardHelper
{
	public static bool IsDown( VirtualKey key )
		=> ( InputKeyboardSource.GetKeyStateForCurrentThread( key ) & CoreVirtualKeyStates.Down )
			== CoreVirtualKeyStates.Down;
}

public static class BitmapImageLoader
{
#if WINDOWS
	public static async Task LoadFromBytesAsync( BitmapImage image, byte[] bytes, int decodePixelWidth = 0 )
	{
		if( decodePixelWidth > 0 && image.DecodePixelWidth == 0 )
			image.DecodePixelWidth = decodePixelWidth;
		using InMemoryRandomAccessStream stream = new();
		await stream.WriteAsync( bytes.AsBuffer() );
		stream.Seek( 0 );
		await image.SetSourceAsync( stream );
	}
#else
	internal readonly record struct DecodedBgraBitmap( int Width, int Height, byte[] Pixels );

	public static Task LoadFromBytesAsync( BitmapImage image, byte[] bytes, int decodePixelWidth = 0 )
	{
		TrySetSourceSync( image, bytes, decodePixelWidth );
		return Task.CompletedTask;
	}

	// Uno's BitmapSource.SetSourceAsync calls ForceLoad, which Subscribes (Open #1) and immediately
	// calls InvalidateSource (Open #2), canceling Open #1 and throwing TaskCanceledException in both
	// CoreLib and Uno.UI. Using SetSource avoids ForceLoad, and probing SKCodec first prevents NRE
	// inside Uno's UpdatePixelWidthAndHeightPartial on corrupt bytes.
	internal static bool TrySetSourceSync( BitmapImage image, byte[] bytes, int decodePixelWidth = 0 )
	{
		if( bytes.Length == 0 )
			return false;
		if( decodePixelWidth > 0 && image.DecodePixelWidth == 0 )
			image.DecodePixelWidth = decodePixelWidth;
		using SKData data = SKData.CreateCopy( bytes );
		using SKCodec? codec = SKCodec.Create( data );
		if( codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0 )
			return false;

		using MemoryStream ms = new( bytes, writable: false );
		image.SetSource( ms );
		return true;
	}

	internal static DecodedBgraBitmap? TryDecodeBgra( byte[] bytes, int maxWidth = 0 )
	{
		if( bytes.Length == 0 )
			return null;
		try
		{
			using SKData data = SKData.CreateCopy( bytes );
			using SKCodec? codec = SKCodec.Create( data );
			if( codec is null )
				return null;

			SKImageInfo srcInfo = codec.Info;
			if( srcInfo.Width <= 0 || srcInfo.Height <= 0 )
				return null;

			SKImageInfo decodeInfo = new( srcInfo.Width, srcInfo.Height, SKColorType.Bgra8888, SKAlphaType.Premul );
			using SKBitmap decoded = new( decodeInfo );
			SKCodecResult result = codec.GetPixels( decodeInfo, decoded.GetPixels() );
			if( result is not ( SKCodecResult.Success or SKCodecResult.IncompleteInput ) )
				return null;

			int targetWidth = srcInfo.Width;
			int targetHeight = srcInfo.Height;
			if( maxWidth > 0 && srcInfo.Width > maxWidth )
			{
				targetWidth = maxWidth;
				targetHeight = Math.Max( 1, (int)Math.Round( srcInfo.Height * ( (double)maxWidth / srcInfo.Width ) ) );
			}

			if( targetWidth == srcInfo.Width && targetHeight == srcInfo.Height )
				return new DecodedBgraBitmap( targetWidth, targetHeight, decoded.GetPixelSpan().ToArray() );

			using SKBitmap resized = new( new SKImageInfo( targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Premul ) );
			using( SKCanvas canvas = new( resized ) )
			{
				canvas.Clear( SKColors.Transparent );
				using SKImage img = SKImage.FromBitmap( decoded );
				canvas.DrawImage(
					img,
					new SKRect( 0, 0, targetWidth, targetHeight ),
					new SKSamplingOptions( SKFilterMode.Linear, SKMipmapMode.Linear ) );
			}
			return new DecodedBgraBitmap( targetWidth, targetHeight, resized.GetPixelSpan().ToArray() );
		}
		catch( Exception ex )
		{
			HackLogger.Debug( nameof( BitmapImageLoader ), $"Bitmap failed to decode: {ex.Message}", ex );
			return null;
		}
	}

	internal static WriteableBitmap CreateWriteableBitmap( in DecodedBgraBitmap decoded )
	{
		WriteableBitmap bitmap = new( decoded.Width, decoded.Height );
		using( Stream pixels = bitmap.PixelBuffer.AsStream() )
			pixels.Write( decoded.Pixels, 0, decoded.Pixels.Length );
		bitmap.Invalidate();
		return bitmap;
	}

	internal static WriteableBitmap? TryCreateWriteableBitmap( byte[] bytes, int maxWidth = 0 )
		=> TryDecodeBgra( bytes, maxWidth ) is { } decoded ? CreateWriteableBitmap( decoded ) : null;

	internal static WriteableBitmap? TryCreateWriteableBitmapFromFile( string filePath, int maxWidth = 0 )
	{
		try
		{
			return File.Exists( filePath ) ? TryCreateWriteableBitmap( File.ReadAllBytes( filePath ), maxWidth ) : null;
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException )
		{
			HackLogger.Debug( nameof( BitmapImageLoader ), $"Failed to read image '{filePath}': {ex.Message}", ex );
			return null;
		}
	}
#endif
}

public static class VisualTreeExtensions
{
	public static T? FindAncestor<T>( this DependencyObject? start, DependencyObject? stopAt = null )
		where T : DependencyObject
	{
		DependencyObject? current = start;
		while( current is not null && !ReferenceEquals( current, stopAt ) )
		{
			if( current is T match )
				return match;
			current = VisualTreeHelper.GetParent( current );
		}
		return default;
	}
}

/// <summary>Computes anchored popup/overlay positions clamped inside a host viewport.</summary>
internal static class PopupPositioner
{
	public static (double X, double Y) ComputeAnchoredOffset(
		Point anchorInHost,
		double anchorTopInViewport,
		double anchorHeight,
		double popupWidth,
		double popupHeight,
		double viewportWidth,
		double rightMargin,
		double gapY )
	{
		double x = Math.Clamp( anchorInHost.X, 8, Math.Max( 8, viewportWidth - popupWidth - rightMargin ) );
		double y = anchorTopInViewport >= popupHeight + 14
			? anchorInHost.Y - popupHeight - gapY
			: anchorInHost.Y + anchorHeight + gapY;
		return ( x, y );
	}
}

/// <summary>Re-entrancy guard and shared phased-load / input helpers for pages.</summary>
public static class UiGuards
{
	public static void RunSuppressed( ref bool flag, Action action )
	{
		flag = true;
		try
		{
			action();
		}
		finally
		{
			flag = false;
		}
	}
}

/// <summary>Shared page lifecycle helpers: phased loading, boolean DPs, and Enter-key command execution.</summary>
public static class PageHelpers
{
	public static DependencyProperty RegisterBoolDp<TOwner>( string name, bool defaultValue = false )
		=> DependencyProperty.Register( name, typeof( bool ), typeof( TOwner ), new PropertyMetadata( defaultValue ) );

	public static async Task<bool> RunPhasedLoadAsync(
		CancellationToken token,
		Func<bool> isCancelled,
		Action[] stages )
	{
		foreach( Action stage in stages )
		{
			if( !await UiDispatcher.TryYieldSliceAsync( token ) || isCancelled() )
				return false;
			stage();
		}
		return true;
	}

	public static async Task RunPhasedLoadAsync(
		FrameworkElement host,
		CancellationToken token,
		string logCategory,
		string actionLabel,
		Func<CancellationToken, Task> work,
		DispatcherQueuePriority priority = DispatcherQueuePriority.Low )
	{
		try
		{
			if( !await UiDispatcher.TryYieldAsync( priority, token ) || !host.IsLoaded || token.IsCancellationRequested )
				return;
			await work( token );
		}
		catch( OperationCanceledException )
		{
		}
		catch( Exception ex )
		{
			HackLogger.Warn( logCategory, $"{actionLabel} failed: {ex.Message}", ex );
		}
	}

	public static async Task<bool> WaitPhaseAsync(
		FrameworkElement host,
		int delayMs,
		CancellationToken token,
		DispatcherQueuePriority priority = DispatcherQueuePriority.Low )
	{
		if( delayMs > 0 && !await CtsHelper.DelayAsync( delayMs, token ) )
			return false;
		if( !await UiDispatcher.TryYieldAsync( priority, token ) )
			return false;
		return host.IsLoaded && !token.IsCancellationRequested;
	}

	public static async Task ExecuteOnEnterAsync(
		KeyRoutedEventArgs e,
		IAsyncRelayCommand command,
		string logCategory,
		string actionName )
	{
		if( e.Key != VirtualKey.Enter || !command.CanExecute( null ) )
			return;
		e.Handled = true;
		try
		{
			await command.ExecuteAsync( null );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( logCategory, $"{actionName} failed: {ex.Message}", ex );
		}
	}
}
