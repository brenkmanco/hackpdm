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
	internal const byte XErrorBadWindow = 3;
	internal const byte XErrorBadMatch = 8;
	internal const byte XErrorBadDrawable = 9;

	internal static bool IsBenignWindowError( byte errorCode )
		=> errorCode is XErrorBadWindow or XErrorBadMatch or XErrorBadDrawable;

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
	[StructLayout( LayoutKind.Sequential )]
	private struct XErrorEvent
	{
		public int Type;
		public IntPtr Display;
		public nuint ResourceId;
		public nuint Serial;
		public byte ErrorCode;
		public byte RequestCode;
		public byte MinorCode;
	}

	private sealed class RenderChildWatchState
	{
		public CancellationTokenSource? Cts;
		public WindowSizeChangedEventHandler? SizeChangedHandler;
		public TypedEventHandler<object, WindowEventArgs>? ClosedHandler;
		public volatile bool Closed;
	}

	private static readonly Lock Gate = new();
	private static readonly ConditionalWeakTable<Window, RenderChildWatchState> RenderChildWatched = new();
	private static IntPtr _display;
	private static bool _unavailable;
	private static bool s_processExiting;
	private static bool s_processExitHooked;
	private static IntPtr _prevErrorHandler;
	private static IntPtr _activeDisplay;
	private static byte _lastErrorCode;
	private static byte _lastRequestCode;

	public static bool TryResize( Window window, int width, int height )
	{
		if( !OperatingSystem.IsLinux() || width <= 0 || height <= 0 ) {
			return false;
		}
		IntPtr id = GetNativeWindowId( window );
		if( id == IntPtr.Zero ) {
			return false;
		}
		byte err = 0;
		byte req = 0;
		bool ok = WithDisplay( false, display => {
			EnterErrorGuardLocked( display );
			try {
				_ = XResizeWindow( display, id, (uint)width, (uint)height );
			} finally {
				ExitErrorGuardLocked( display, syncAfter: true );
			}
			err = Volatile.Read( ref _lastErrorCode );
			req = Volatile.Read( ref _lastRequestCode );
			return err == 0;
		} );
		if( err != 0 ) {
			LogXError( nameof( TryResize ), err, req );
		}
		return ok;
	}

	public static Windows.Graphics.SizeInt32 ClientSize( Window window, Windows.Graphics.SizeInt32 fallback )
	{
		if( !OperatingSystem.IsLinux() ) {
			return fallback;
		}
		IntPtr id = GetNativeWindowId( window );
		if( id == IntPtr.Zero ) {
			return fallback;
		}
		byte err = 0;
		byte req = 0;
		int status = 0;
		uint w = 0;
		uint h = 0;
		bool queried = WithDisplay( false, display => {
			EnterErrorGuardLocked( display );
			try {
				status = XGetGeometry( display, id, out _, out _, out _, out w, out h, out _, out _ );
			} finally {
				ExitErrorGuardLocked( display, syncAfter: false );
			}
			err = Volatile.Read( ref _lastErrorCode );
			req = Volatile.Read( ref _lastRequestCode );
			return true;
		} );
		if( !queried ) {
			return fallback;
		}
		if( err != 0 ) {
			LogXError( nameof( ClientSize ), err, req );
			return fallback;
		}
		return status != 0 && w > 0 && h > 0 && w <= int.MaxValue && h <= int.MaxValue
			? new Windows.Graphics.SizeInt32 { Width = (int)w, Height = (int)h }
			: fallback;
	}

	public static bool SyncRenderChild( Window window )
	{
		if( !OperatingSystem.IsLinux() ) {
			return false;
		}
		IntPtr id = GetNativeWindowId( window );
		return id != IntPtr.Zero && SyncRenderChildById( id );
	}

	private static bool SyncRenderChildById( IntPtr id )
	{
		System.Collections.Generic.List<(byte Error, byte Request, string Step)>? errors = null;
		bool resized = WithDisplay( false, display => {
			EnterErrorGuardLocked( display );
			bool pendingSync = false;
			bool anyResized = false;
			try {
				if( !TryGetGeometry( display, id, out _, out _, out uint w, out uint h )
					|| RecordErrorLocked( ref errors, "XGetGeometry(parent)" )
					|| w == 0
					|| h == 0 ) {
					return false;
				}
				IntPtr children = IntPtr.Zero;
				uint count = 0;
				if( XQueryTree( display, id, out _, out _, out children, out count ) == 0
					|| RecordErrorLocked( ref errors, "XQueryTree" ) ) {
					if( children != IntPtr.Zero ) {
						_ = XFree( children );
					}
					return false;
				}
				try {
					if( children == IntPtr.Zero || count == 0 || count > int.MaxValue ) {
						return false;
					}
					int childCount = (int)count;
					for( int i = 0; i < childCount; i++ ) {
						IntPtr child = Marshal.ReadIntPtr( children, i * IntPtr.Size );
						if( child == IntPtr.Zero ) {
							continue;
						}
						Volatile.Write( ref _lastErrorCode, 0 );
						Volatile.Write( ref _lastRequestCode, 0 );
						if( !TryGetGeometry( display, child, out int x, out int y, out uint cw, out uint ch )
							|| RecordErrorLocked( ref errors, "XGetGeometry(child)" ) ) {
							continue;
						}
						if( x != 0 || y != 0 || ( cw == w && ch == h ) ) {
							continue;
						}
						Volatile.Write( ref _lastErrorCode, 0 );
						Volatile.Write( ref _lastRequestCode, 0 );
						pendingSync = true;
						_ = XResizeWindow( display, child, w, h );
						_ = XSync( display, 0 );
						pendingSync = false;
						if( !RecordErrorLocked( ref errors, "XResizeWindow(child)" ) ) {
							anyResized = true;
						}
					}
				} finally {
					if( children != IntPtr.Zero ) {
						_ = XFree( children );
					}
				}
				return anyResized;
			} finally {
				ExitErrorGuardLocked( display, syncAfter: pendingSync );
			}
		} );
		if( errors is not null ) {
			foreach( (byte err, byte req, string step) in errors ) {
				LogXError( step, err, req );
			}
		}
		return resized;
	}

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
			if( state.Closed ) {
				return;
			}
			// Capture the native X11 WindowId on the UI thread; never call GetNativeWindow off-thread.
			IntPtr windowId = GetNativeWindowId( window );
			if( windowId == IntPtr.Zero ) {
				return;
			}
			_ = SyncAfterResizeAsync( windowId, state, CtsHelper.Replace( ref state.Cts ).Token );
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
			EnterErrorGuardLocked( display );
			try {
				int screen = XDefaultScreen( display );
				return ( XDisplayWidth( display, screen ), XDisplayHeight( display, screen ) );
			} finally {
				ExitErrorGuardLocked( display, syncAfter: false );
			}
		} );
		return width > 0 && height > 0;
	}

	public static void CloseDisplay()
	{
		lock( Gate ) {
			CloseDisplayLocked();
		}
	}

	private static void CloseDisplayLocked()
	{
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

	private static void OnProcessExit( object? sender, EventArgs e )
	{
		lock( Gate ) {
			s_processExiting = true;
			CloseDisplayLocked();
		}
	}

	private static IntPtr GetNativeWindowId( Window window )
		=> Uno.UI.Xaml.WindowHelper.GetNativeWindow( window ) is Uno.UI.NativeElementHosting.X11NativeWindow { WindowId: IntPtr id }
			? id
			: IntPtr.Zero;

	private static bool TryGetGeometry(
		IntPtr display,
		IntPtr drawable,
		out int x,
		out int y,
		out uint w,
		out uint h )
		=> XGetGeometry( display, drawable, out _, out x, out y, out w, out h, out _, out _ ) != 0;

	private static T WithDisplay<T>( T fallback, Func<IntPtr, T> work )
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
				return work( _display );
			} catch( Exception e ) when( e is DllNotFoundException or EntryPointNotFoundException ) {
				_unavailable = true;
				return fallback;
			}
		}
	}

	private static unsafe void EnterErrorGuardLocked( IntPtr display )
	{
		Volatile.Write( ref _lastErrorCode, 0 );
		Volatile.Write( ref _lastRequestCode, 0 );
		Volatile.Write( ref _activeDisplay, display );
		try {
			delegate* unmanaged[Cdecl]<IntPtr, XErrorEvent*, int> self = &OnX11Error;
			IntPtr prev = XSetErrorHandler( self );
			if( prev != (IntPtr)self ) {
				Volatile.Write( ref _prevErrorHandler, prev );
			}
		} catch {
			Volatile.Write( ref _activeDisplay, IntPtr.Zero );
			throw;
		}
	}

	private static unsafe void ExitErrorGuardLocked( IntPtr display, bool syncAfter )
	{
		try {
			if( syncAfter && display != IntPtr.Zero ) {
				_ = XSync( display, 0 );
			}
		} finally {
			// Residual caveat: Xlib's error handler pointer is process-global, so concurrent XSetErrorHandler
			// calls from unrelated native threads can interleave out of order with this scoped restore.
			IntPtr prev = Volatile.Read( ref _prevErrorHandler );
			_ = XSetErrorHandler( (delegate* unmanaged[Cdecl]<IntPtr, XErrorEvent*, int>)prev );
			Volatile.Write( ref _activeDisplay, IntPtr.Zero );
		}
	}

	private static bool RecordErrorLocked(
		ref System.Collections.Generic.List<(byte Error, byte Request, string Step)>? errors,
		string step )
	{
		byte err = Volatile.Read( ref _lastErrorCode );
		if( err == 0 ) {
			return false;
		}
		byte req = Volatile.Read( ref _lastRequestCode );
		( errors ??= [] ).Add( ( err, req, step ) );
		Volatile.Write( ref _lastErrorCode, 0 );
		Volatile.Write( ref _lastRequestCode, 0 );
		return true;
	}

	private static void LogXError( string operation, byte errorCode, byte requestCode )
	{
		if( IsBenignWindowError( errorCode ) ) {
			HackLogger.Debug( nameof( X11WindowInterop ), $"Ignored benign X11 error {errorCode} (request {requestCode}) during {operation}" );
		} else {
			HackLogger.Warn( nameof( X11WindowInterop ), $"X11 error {errorCode} (request {requestCode}) during {operation}" );
		}
	}

	[UnmanagedCallersOnly( CallConvs = [ typeof( CallConvCdecl ) ] )]
	private static unsafe int OnX11Error( IntPtr display, XErrorEvent* error )
	{
		if( error != null && display == Volatile.Read( ref _activeDisplay ) ) {
			Volatile.Write( ref _lastErrorCode, error->ErrorCode );
			Volatile.Write( ref _lastRequestCode, error->RequestCode );
			return 0;
		}
		IntPtr prev = Volatile.Read( ref _prevErrorHandler );
		if( prev != IntPtr.Zero ) {
			return ( (delegate* unmanaged[Cdecl]<IntPtr, XErrorEvent*, int>)prev )( display, error );
		}
		return 0;
	}

	private static async Task SyncAfterResizeAsync( IntPtr windowId, RenderChildWatchState state, CancellationToken token )
	{
		try {
			foreach( int delayMs in (int[])[ 120, 400 ] ) {
				if( !await CtsHelper.DelayAsync( delayMs, token ) || state.Closed || token.IsCancellationRequested ) {
					return;
				}
				SyncRenderChildById( windowId );
			}
		} catch( OperationCanceledException ) {
		} catch( ObjectDisposedException ) when( state.Closed ) {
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
	private static unsafe partial IntPtr XSetErrorHandler( delegate* unmanaged[Cdecl]<IntPtr, XErrorEvent*, int> handler );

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