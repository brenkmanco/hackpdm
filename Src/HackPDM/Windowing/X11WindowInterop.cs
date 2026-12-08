using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;

using Microsoft.UI.Xaml;

using Windows.Foundation;

namespace HackPDM.Windowing;

/// <summary>X11 window interop on Linux where window managers ignore post-map frame resizes or Uno's render child lags behind.</summary>
internal static partial class X11WindowInterop
{
#if HAS_UNO
	private sealed class RenderChildWatchState
	{
		public CancellationTokenSource? Cts;
		public WindowSizeChangedEventHandler? SizeChangedHandler;
		public TypedEventHandler<object, WindowEventArgs>? ClosedHandler;
		public bool Closed;
	}

	private static readonly Lock Gate = new();
	private static IntPtr _display;
	private static bool _unavailable;
	private static readonly ConditionalWeakTable<Window, RenderChildWatchState> RenderChildWatched = new();
#endif

	public static bool TryResize( Window window, int width, int height )
	{
#if HAS_UNO
		if( !OperatingSystem.IsLinux() || width <= 0 || height <= 0 )
			return false;
		if( Uno.UI.Xaml.WindowHelper.GetNativeWindow( window ) is not Uno.UI.NativeElementHosting.X11NativeWindow { WindowId: var id } || id == IntPtr.Zero )
			return false;
		lock( Gate )
		{
			try
			{
				if( !EnsureDisplayLocked() )
					return false;
				_ = XResizeWindow( _display, id, (uint)width, (uint)height );
				_ = XFlush( _display );
				return true;
			}
			catch( Exception e ) when( e is DllNotFoundException or EntryPointNotFoundException )
			{
				_unavailable = true;
				return false;
			}
		}
#else
		_ = ( window, width, height );
		return false;
#endif
	}

	/// <summary>
	/// The window's client size on Linux X11, else <paramref name="fallback"/>. Uno's <c>AppWindow.Size</c> there
	/// includes the window manager's frame (borders and title bar), while <see cref="TryResize"/> sets the client
	/// size; saving the frame size and restoring it as the client size made windows grow by a frame on every launch.
	/// </summary>
	public static Windows.Graphics.SizeInt32 ClientSize( Window window, Windows.Graphics.SizeInt32 fallback )
	{
#if HAS_UNO
		if( !OperatingSystem.IsLinux() )
			return fallback;
		if( Uno.UI.Xaml.WindowHelper.GetNativeWindow( window ) is not Uno.UI.NativeElementHosting.X11NativeWindow { WindowId: var id } || id == IntPtr.Zero )
			return fallback;
		lock( Gate )
		{
			try
			{
				if( !EnsureDisplayLocked() )
					return fallback;
				if( XGetGeometry( _display, id, out _, out _, out _, out uint w, out uint h, out _, out _ ) == 0 || w == 0 || h == 0 )
					return fallback;
				return new Windows.Graphics.SizeInt32 { Width = (int)w, Height = (int)h };
			}
			catch( Exception e ) when( e is DllNotFoundException or EntryPointNotFoundException )
			{
				_unavailable = true;
				return fallback;
			}
		}
#else
		_ = window;
		return fallback;
#endif
	}

	/// <summary>
	/// Resizes Uno's render window to match the window after a resize, if it didn't follow. Uno (6.7) draws into a
	/// child of the top-level window and resizes that child when the top-level changes size, but about one resize in
	/// four the child kept the old size: every frame was then stretched into the old size until the next resize.
	/// </summary>
	/// <returns>Whether a child was resized.</returns>
	public static bool SyncRenderChild( Window window )
	{
#if HAS_UNO
		if( !OperatingSystem.IsLinux() )
			return false;
		if( Uno.UI.Xaml.WindowHelper.GetNativeWindow( window ) is not Uno.UI.NativeElementHosting.X11NativeWindow { WindowId: var id } || id == IntPtr.Zero )
			return false;
		lock( Gate )
		{
			try
			{
				if( !EnsureDisplayLocked() )
					return false;
				if( XGetGeometry( _display, id, out _, out _, out _, out uint w, out uint h, out _, out _ ) == 0 || w == 0 || h == 0 )
					return false;
				if( XQueryTree( _display, id, out _, out _, out IntPtr children, out uint count ) == 0 )
					return false;
				bool resized = false;
				try
				{
					for( int i = 0; i < count; i++ )
					{
						IntPtr child = Marshal.ReadIntPtr( children, i * IntPtr.Size );
						if( XGetGeometry( _display, child, out _, out int x, out int y, out uint cw, out uint ch, out _, out _ ) == 0 )
							continue;
						// Only Uno's render window: it sits at the origin and normally has the window's size.
						if( x != 0 || y != 0 || ( cw == w && ch == h ) )
							continue;
						_ = XResizeWindow( _display, child, w, h );
						resized = true;
					}
				}
				finally
				{
					if( children != IntPtr.Zero )
						_ = XFree( children );
				}
				if( resized )
					_ = XFlush( _display );
				return resized;
			}
			catch( Exception e ) when( e is DllNotFoundException or EntryPointNotFoundException )
			{
				_unavailable = true;
				return false;
			}
		}
#else
		_ = window;
		return false;
#endif
	}

	/// <summary>Calls <see cref="SyncRenderChild"/> shortly after each size change of <paramref name="window"/>.</summary>
	public static void KeepRenderChildInSync( Window window )
	{
#if HAS_UNO
		if( !OperatingSystem.IsLinux() )
			return;
		RenderChildWatchState state = new();
		if( !RenderChildWatched.TryAdd( window, state ) )
			return;

		state.SizeChangedHandler = ( _, _ ) =>
		{
			if( state.Closed )
				return;
			CancellationToken token = CtsHelper.Replace( ref state.Cts ).Token;
			_ = SyncAfterResizeAsync( window, state, token );
		};
		state.ClosedHandler = ( _, _ ) =>
		{
			state.Closed = true;
			CtsHelper.CancelAndDispose( ref state.Cts );
			if( state.SizeChangedHandler is { } onSizeChanged )
				window.SizeChanged -= onSizeChanged;
			if( state.ClosedHandler is { } onClosed )
				window.Closed -= onClosed;
		};
		window.SizeChanged += state.SizeChangedHandler;
		window.Closed += state.ClosedHandler;
#else
		_ = window;
#endif
	}

#if HAS_UNO
	private static async Task SyncAfterResizeAsync( Window window, RenderChildWatchState state, CancellationToken token )
	{
		try
		{
			// Uno resizes its child a moment after the size change; check after that, and once more for a late one.
			foreach( int delayMs in (int[])[ 120, 400 ] )
			{
				await Task.Delay( delayMs, token );
				if( state.Closed || token.IsCancellationRequested )
					return;
				SyncRenderChild( window );
			}
		}
		catch( OperationCanceledException )
		{
		}
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( X11WindowInterop ), $"Failed to sync X11 render child after resize: {ex.Message}", ex );
		}
	}
#endif

	public static bool TryGetScreenSize( out int width, out int height )
	{
		width = 0;
		height = 0;
#if HAS_UNO
		if( !OperatingSystem.IsLinux() )
			return false;
		lock( Gate )
		{
			try
			{
				if( !EnsureDisplayLocked() )
					return false;
				int screen = XDefaultScreen( _display );
				width = XDisplayWidth( _display, screen );
				height = XDisplayHeight( _display, screen );
				return width > 0 && height > 0;
			}
			catch( Exception e ) when( e is DllNotFoundException or EntryPointNotFoundException )
			{
				_unavailable = true;
				return false;
			}
		}
#else
		return false;
#endif
	}

#if HAS_UNO
	private static bool EnsureDisplayLocked()
	{
		if( _unavailable )
			return false;
		if( _display != IntPtr.Zero )
			return true;
		_display = XOpenDisplay( null );
		if( _display == IntPtr.Zero )
		{
			_unavailable = true;
			return false;
		}
		return true;
	}

	[LibraryImport( "libX11.so.6", StringMarshalling = StringMarshalling.Utf8 )]
	private static partial IntPtr XOpenDisplay( string? name );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XResizeWindow( IntPtr display, IntPtr window, uint width, uint height );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XFlush( IntPtr display );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XGetGeometry( IntPtr display, IntPtr drawable, out IntPtr root, out int x, out int y,
		out uint width, out uint height, out uint borderWidth, out uint depth );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XQueryTree( IntPtr display, IntPtr window, out IntPtr root, out IntPtr parent,
		out IntPtr children, out uint childCount );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XFree( IntPtr data );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XDefaultScreen( IntPtr display );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XDisplayWidth( IntPtr display, int screenNumber );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XDisplayHeight( IntPtr display, int screenNumber );
#endif
}
