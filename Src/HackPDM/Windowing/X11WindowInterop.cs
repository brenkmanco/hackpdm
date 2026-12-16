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

/// <summary>X11 interop on Linux where window managers ignore post-map frame resizes or Uno's render child lags.</summary>
internal static partial class X11WindowInterop
{
#if WINDOWS || !HAS_UNO
	public static bool TryResize( Window window, int width, int height ) => false;
	public static Windows.Graphics.SizeInt32 ClientSize( Window window, Windows.Graphics.SizeInt32 fallback ) => fallback;
	public static bool SyncRenderChild( Window window ) => false;
	public static void KeepRenderChildInSync( Window window ) { }
	public static void CloseDisplay() { }
	public static bool TryGetScreenSize( out int width, out int height )
	{
		width = 0;
		height = 0;
		return false;
	}
#else
	private sealed class RenderChildWatchState
	{
		public CancellationTokenSource? Cts;
		public WindowSizeChangedEventHandler? SizeChangedHandler;
		public TypedEventHandler<object, WindowEventArgs>? ClosedHandler;
		public bool Closed;
	}

	private static readonly Lock Gate = new();
	private static readonly ConditionalWeakTable<Window, RenderChildWatchState> RenderChildWatched = new();
	private static IntPtr _display;
	private static bool _unavailable;
	private static bool s_processExiting;
	private static bool s_processExitHooked;
	private static int s_x11ErrorOccurred;

	public static bool TryResize( Window window, int width, int height )
		=> width > 0 && height > 0 && WithWindow( window, false, ( display, id ) =>
		{
			_ = XResizeWindow( display, id, (uint)width, (uint)height );
			return SyncAndSucceeded( display );
		} );

	public static Windows.Graphics.SizeInt32 ClientSize( Window window, Windows.Graphics.SizeInt32 fallback )
		=> WithWindow( window, fallback, ( display, id ) =>
			TryGetGeometry( display, id, out _, out _, out uint w, out uint h ) && w > 0 && h > 0
				? new Windows.Graphics.SizeInt32 { Width = (int)w, Height = (int)h }
				: fallback );

	public static bool SyncRenderChild( Window window )
		=> WithWindow( window, false, static ( display, id ) =>
		{
			if( !TryGetGeometry( display, id, out _, out _, out uint w, out uint h ) || w == 0 || h == 0 ) {
				return false;
			}
			if( XQueryTree( display, id, out _, out _, out IntPtr children, out uint count ) == 0 ) {
				return false;
			}

			bool resized = false;
			try {
				for( int i = 0; i < count; i++ ) {
					IntPtr child = Marshal.ReadIntPtr( children, i * IntPtr.Size );
					if( !TryGetGeometry( display, child, out int x, out int y, out uint cw, out uint ch ) ) {
						continue;
					}
					if( x != 0 || y != 0 || ( cw == w && ch == h ) ) {
						continue;
					}
					_ = XResizeWindow( display, child, w, h );
					resized = true;
				}
			} finally {
				if( children != IntPtr.Zero ) {
					_ = XFree( children );
				}
			}
			return resized;
		} );

	public static void KeepRenderChildInSync( Window window )
	{
		if( !OperatingSystem.IsLinux() ) {
			return;
		}
		RenderChildWatchState state = new();
		if( !RenderChildWatched.TryAdd( window, state ) ) {
			return;
		}

		state.SizeChangedHandler = ( _, _ ) =>
		{
			if( !state.Closed ) {
				_ = SyncAfterResizeAsync( window, state, CtsHelper.Replace( ref state.Cts ).Token );
			}
		};
		state.ClosedHandler = ( _, _ ) =>
		{
			state.Closed = true;
			CtsHelper.CancelAndDispose( ref state.Cts );
			if( state.SizeChangedHandler is { } onSize ) {
				window.SizeChanged -= onSize;
			}
			if( state.ClosedHandler is { } onClosed ) {
				window.Closed -= onClosed;
			}
			_ = RenderChildWatched.Remove( window );
		};
		window.SizeChanged += state.SizeChangedHandler;
		window.Closed += state.ClosedHandler;
	}

	public static bool TryGetScreenSize( out int width, out int height )
	{
		(width, height) = WithDisplay( ( 0, 0 ), static display =>
		{
			int screen = XDefaultScreen( display );
			return ( XDisplayWidth( display, screen ), XDisplayHeight( display, screen ) );
		}, syncAfter: false );
		return width > 0 && height > 0;
	}

	public static void CloseDisplay()
	{
		lock( Gate ) {
			if( _display == IntPtr.Zero ) {
				return;
			}
			IntPtr display = _display;
			_display = IntPtr.Zero;
			try {
				_ = XCloseDisplay( display );
			} catch( Exception e ) when( e is DllNotFoundException or EntryPointNotFoundException ) {
			}
		}
	}

	private static void OnProcessExit( object? sender, EventArgs e )
	{
		s_processExiting = true;
		CloseDisplay();
	}

	private static bool TryGetGeometry(
		IntPtr display,
		IntPtr drawable,
		out int x,
		out int y,
		out uint w,
		out uint h )
		=> XGetGeometry( display, drawable, out _, out x, out y, out w, out h, out _, out _ ) != 0;

	private static bool SyncAndSucceeded( IntPtr display )
	{
		_ = XSync( display, 0 );
		return Volatile.Read( ref s_x11ErrorOccurred ) == 0;
	}

	private static T WithWindow<T>( Window window, T fallback, Func<IntPtr, IntPtr, T> work )
	{
		if( !OperatingSystem.IsLinux() ) {
			return fallback;
		}
		object? native = Uno.UI.Xaml.WindowHelper.GetNativeWindow( window );
		if( native is not Uno.UI.NativeElementHosting.X11NativeWindow { WindowId: IntPtr id } || id == IntPtr.Zero ) {
			return fallback;
		}
		return WithDisplay( fallback, display => work( display, id ), syncAfter: true );
	}

	private static T WithDisplay<T>( T fallback, Func<IntPtr, T> work, bool syncAfter )
	{
		if( !OperatingSystem.IsLinux() ) {
			return fallback;
		}
		lock( Gate ) {
			try {
				if( _unavailable || s_processExiting ) {
					return fallback;
				}
				if( !s_processExitHooked ) {
					s_processExitHooked = true;
					AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
				}
				if( _display == IntPtr.Zero && ( _display = XOpenDisplay( null ) ) == IntPtr.Zero ) {
					_unavailable = true;
					return fallback;
				}
				return InvokeWithNonFatalErrorHandler( _display, work, syncAfter );
			} catch( Exception e ) when( e is DllNotFoundException or EntryPointNotFoundException ) {
				_unavailable = true;
				return fallback;
			}
		}
	}

	private static T InvokeWithNonFatalErrorHandler<T>( IntPtr display, Func<IntPtr, T> work, bool syncAfter )
	{
		Volatile.Write( ref s_x11ErrorOccurred, 0 );
		IntPtr previousHandler = InstallNonFatalErrorHandler();
		try {
			T result = work( display );
			if( syncAfter ) {
				_ = XSync( display, 0 );
			}
			return result;
		} finally {
			_ = XSetErrorHandler( previousHandler );
		}
	}

	private static unsafe IntPtr InstallNonFatalErrorHandler()
	{
		delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int> handler = &OnX11Error;
		return XSetErrorHandler( (IntPtr)handler );
	}

	[UnmanagedCallersOnly( CallConvs = [ typeof( CallConvCdecl ) ] )]
	private static int OnX11Error( IntPtr display, IntPtr errorEvent )
	{
		Volatile.Write( ref s_x11ErrorOccurred, 1 );
		return 0;
	}

	private static async Task SyncAfterResizeAsync( Window window, RenderChildWatchState state, CancellationToken token )
	{
		try {
			foreach( int delayMs in (int[])[ 120, 400 ] ) {
				if( !await CtsHelper.DelayAsync( delayMs, token ) || state.Closed ) {
					return;
				}
				SyncRenderChild( window );
			}
		} catch( Exception ex ) {
			HackLogger.Warn( nameof( X11WindowInterop ), $"Failed to sync X11 render child: {ex.Message}", ex );
		}
	}

	[LibraryImport( "libX11.so.6", StringMarshalling = StringMarshalling.Utf8 )]
	private static partial IntPtr XOpenDisplay( string? name );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XCloseDisplay( IntPtr display );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XResizeWindow( IntPtr display, IntPtr window, uint width, uint height );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XSync( IntPtr display, int discard );

	[LibraryImport( "libX11.so.6" )]
	private static partial IntPtr XSetErrorHandler( IntPtr handler );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XGetGeometry(
		IntPtr display, IntPtr drawable, out IntPtr root, out int x, out int y,
		out uint width, out uint height, out uint borderWidth, out uint depth );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XQueryTree(
		IntPtr display, IntPtr window, out IntPtr root, out IntPtr parent,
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