using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;
using HackPDM.Storage;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Windowing;

public sealed record WindowPreset(
	string Title,
	int Width,
	int Height,
	AppWindowPresenterKind Kind = AppWindowPresenterKind.Overlapped,
	int X = 0,
	int Y = 0,
	bool HasSavedPosition = false,
	bool HasSavedSize = false,
	bool IsMaximized = false,
	int MinWidth = 400,
	int MinHeight = 280 );

/// <summary>Window creation, preset resolution, DPI scaling, work-area clamping, and tracking APIs.</summary>
public static partial class WindowHelper
{
	public static class Presets
	{
		public const string MainWindow = WindowPresetKeys.MainWindow;
		public const string ProfileManager = WindowPresetKeys.ProfileManager;
		public const string HackFileManager = WindowPresetKeys.HackFileManager;
		public const string DependencyGraph = WindowPresetKeys.DependencyGraph;
		public const string ConfigSettings = WindowPresetKeys.ConfigSettings;
		public const string AppSettings = WindowPresetKeys.AppSettings;
		public const string NotLoggedIn = WindowPresetKeys.NotLoggedIn;
		public const string MessageBox = WindowPresetKeys.MessageBox;
		public const string StatusDialogView = WindowPresetKeys.StatusDialogView;
		public const string StatusDialogViewMinimal = WindowPresetKeys.StatusDialogViewMinimal;
		public const string SearchOdooView = WindowPresetKeys.SearchOdooView;
		public const string SearchOdooViewMinimal = WindowPresetKeys.SearchOdooViewMinimal;
		public const string OdooFileTypeManagerView = WindowPresetKeys.OdooFileTypeManagerView;
		public const string PipWindow = WindowPresetKeys.PipWindow;
	}

	private const string DefaultWindowPreset = "TemplateWindow";

	internal static readonly WindowSettingsData Defaults = new();
	private static readonly ConditionalWeakTable<Page, Window> PageWindows = new();
	private static readonly string? AppIconPath = ResolveAppIconPath();

	internal static IntPtr MainWindowHandle { get; private set; }

	private static string? ResolveAppIconPath()
	{
		string path = Path.Combine( AppContext.BaseDirectory, "Assets", "hackpdm-icon.ico" );
		if( File.Exists( path ) ) {
			return path;
		}
		string? processDir = Path.GetDirectoryName( Environment.ProcessPath );
		if( !string.IsNullOrEmpty( processDir ) ) {
			string siblingPath = Path.Combine( processDir, "Assets", "hackpdm-icon.ico" );
			if( File.Exists( siblingPath ) ) {
				return siblingPath;
			}
		}
		return null;
	}

	public static WindowPreset Preset( string name )
	{
		WindowConfigData? saved = UIStorage.GlobalData.Win.PresetWindowConfig.GetValueOrDefault( name );
		WindowConfigData? fallback = Defaults.PresetWindowConfig.GetValueOrDefault( name );
		ResolvedPresetSpec s = WindowPresetRules.BuildPreset(
			name, saved, fallback, WindowPresetRules.SupportsUnconstrainedPopups );
		AppWindowPresenterKind kind = s.Kind switch
		{
			WindowKind.CompactOverlay => AppWindowPresenterKind.CompactOverlay,
			WindowKind.FullScreen => AppWindowPresenterKind.FullScreen,
			WindowKind.Default => AppWindowPresenterKind.Default,
			_ => AppWindowPresenterKind.Overlapped,
		};
		return new(
			s.Title, s.Width, s.Height, kind, s.X, s.Y,
			s.HasSavedPosition, s.HasSavedSize, s.IsMaximized, s.MinWidth, s.MinHeight );
	}

	public static Window? WindowOf( Page page ) => PageWindows.TryGetValue( page, out Window? w ) ? w : null;
	public static void RegisterPageWindow( Page page, Window window ) => PageWindows.AddOrUpdate( page, window );
	public static void UnregisterPageWindow( Page page ) => PageWindows.Remove( page );

	public static void ApplyAppIcon( Window window )
	{
		if( AppIconPath is null )
			return;
		try {
			window.AppWindow?.SetIcon( AppIconPath );
		} catch { }
	}

	public static T CreateWindow<T>(
		string? presetName = null,
		bool activated = true,
		bool withFrame = true,
		bool persistBounds = true,
		string? title = null ) where T : Window, new()
	{
		T window = new();
		WindowPreset preset = InitializeWindowCore(
			window, presetName ?? DefaultWindowPreset, withFrame, page: null, persistBounds, title );
		FinalizeWindow( window, preset, activated, page: null );
		return window;
	}

	public static void CreateWindowAndPage<T>(
		out T page,
		out Window window,
		bool activated = true,
		string? presetName = null,
		bool persistBounds = true ) where T : Page, new()
	{
		page = new T();
		window = CreateWindowForExistingPage( page, activated, presetName, persistBounds );
	}

	public static async Task<(T Page, Window Window)?> TryCreateWindowAndPageAsync<T>(
		string? presetName = null,
		bool persistBounds = true,
		CancellationToken ct = default ) where T : Page, new()
	{
		T page = new();
		if( !await UiDispatcher.TryYieldSliceAsync( ct ) )
			return null;

		Window window = new();
		bool completed = false;
		try {
			WindowPreset preset = InitializeWindowCore(
				window, presetName ?? PresetKeyFor( page ), withFrame: true, page: null, persistBounds );

			if( !await UiDispatcher.TryYieldSliceAsync( ct ) )
				return null;
			if( window.Content is Frame frame )
				frame.Content = page;
			PageWindows.AddOrUpdate( page, window );
			UiLockCoordinator.RefreshWindow( window );
			Automation.AutomationWindows.Track( window );

			if( !await UiDispatcher.TryYieldSliceAsync( ct ) )
				return null;
			window.Activate();
			if( !await UiDispatcher.TryYieldSliceAsync( ct ) )
				return null;
			FinishActivation( window, preset );
			if( ct.IsCancellationRequested )
				return null;
			completed = true;
			return (page, window);
		} finally {
			if( !completed ) {
				if( window.Content is Frame f )
					try { f.Content = null; } catch { }
				UnregisterPageWindow( page );
				try { window.Close(); } catch { }
			}
		}
	}

	public static Window CreateWindowForExistingPage(
		Page page,
		bool activated = true,
		string? presetName = null,
		bool persistBounds = true )
	{
		Window window = new();
		WindowPreset preset = InitializeWindowCore(
			window, presetName ?? PresetKeyFor( page ), withFrame: true, page, persistBounds );
		FinalizeWindow( window, preset, activated, page );
		return window;
	}

	public static void ResizeWindow( Window window, int widthDip, int heightDip )
	{
		if( window.AppWindow is not { } appWindow || IsWindowMaximized( appWindow ) )
			return;
		Windows.Graphics.PointInt32 pos = appWindow.Position;
		ResolvedWindowBounds bounds = FitAndTrack(
			window, appWindow, Math.Max( 200, widthDip ), Math.Max( 150, heightDip ), pos.X, pos.Y, false );
		ApplyBounds( window, appWindow, bounds, pos );
	}

	public static bool EnsureMinimumSize( Window window, int minWidthDip, int minHeightDip )
	{
		if( window.AppWindow is not { } appWindow
			|| IsWindowMaximized( appWindow )
			|| ( minWidthDip <= 0 && minHeightDip <= 0 ) )
			return false;

		(int curW, int curH) = GetClientDipSize( window, appWindow );
		int targetW = minWidthDip > 0 ? Math.Max( curW, minWidthDip ) : curW;
		int targetH = minHeightDip > 0 ? Math.Max( curH, minHeightDip ) : curH;
		if( targetW <= curW && targetH <= curH )
			return false;
		ResizeWindow( window, targetW, targetH );
		return true;
	}

	public static Windows.Graphics.SizeInt32? ApplyPreset(
		Window window,
		WindowPreset preset,
		bool forceRestoreIfMaximized = false )
	{
		window.Title = preset.Title;
		if( window.AppWindow?.Presenter?.Kind != preset.Kind )
			window.SetWindowType( preset.Kind );
		if( window.AppWindow is not { } appWindow )
			return null;

#if WINDOWS
		ApplyPreferredMinimumSize( window, appWindow, preset.MinWidth, preset.MinHeight );
#endif
		WindowStateTracker.BeginProgrammaticChange( window, (preset.Width, preset.Height) );
		if( IsWindowMaximized( appWindow ) ) {
			if( !forceRestoreIfMaximized )
				return null;
			TrySetMaximized( appWindow, maximize: false );
		}

		Windows.Graphics.PointInt32 pos = appWindow.Position;
		ResolvedWindowBounds bounds = FitAndTrack(
			window, appWindow, preset.Width, preset.Height, preset.X, preset.Y, preset.HasSavedPosition );

		if( !preset.IsMaximized || !TrySetMaximized( appWindow, maximize: true ) )
			ApplyBounds( window, appWindow, bounds, pos );
		return new Windows.Graphics.SizeInt32 { Width = bounds.Width, Height = bounds.Height };
	}

	public static WindowPreset ApplyMainWindowStartupState( Window window, string initialPagePresetKey )
	{
#if WINDOWS
		IntPtr hwnd = TryGetHandle( window );
		if( hwnd != IntPtr.Zero ) {
			MainWindowHandle = hwnd;
		}
#endif
		WindowPreset preset = Preset( initialPagePresetKey );
		WindowStateTracker.TrackWindow( window, initialPagePresetKey );
		ApplyPreset( window, preset );
		return preset;
	}

	public static void FinishActivation( Window window, WindowPreset preset )
	{
		if( window.AppWindow is not { } appWindow )
			return;
		if( preset.IsMaximized ) {
			WindowStateTracker.BeginProgrammaticChange( window, (preset.Width, preset.Height) );
			TrySetMaximized( appWindow, maximize: true );
			return;
		}

		ResolvedWindowBounds bounds = FitAndTrack(
			window, appWindow, preset.Width, preset.Height, preset.X, preset.Y, preset.HasSavedPosition );
		Windows.Graphics.SizeInt32 actual = X11WindowInterop.ClientSize( window, appWindow.Size );
		if( actual.Width != bounds.Width || actual.Height != bounds.Height ) {
#if WINDOWS
			appWindow.MoveAndResize( new Windows.Graphics.RectInt32( bounds.X, bounds.Y, bounds.Width, bounds.Height ) );
#else
			X11WindowInterop.TryResize( window, bounds.Width, bounds.Height );
#endif
		}
	}

	public static bool SwitchMainWindowPage(
		Window window,
		string pagePresetKey,
		int minWidthDip = 0,
		int minHeightDip = 0 )
	{
		WindowPreset pagePreset = Preset( pagePresetKey );
		window.Title = pagePreset.Title;
		if( window.AppWindow is not { } appWindow )
			return false;

		bool sizeChanging = false;
		if( !string.Equals( WindowStateTracker.GetPresetKey( window ), pagePresetKey, StringComparison.Ordinal ) ) {
			WindowStateTracker.RetargetTrackedWindow( window, pagePresetKey );
			UIStorage.SaveSafe();
			pagePreset = Preset( pagePresetKey );

			bool maximizedNow = IsWindowMaximized( appWindow );
			if( !( maximizedNow && pagePreset.IsMaximized ) ) {
				Windows.Graphics.SizeInt32 before = X11WindowInterop.ClientSize( window, appWindow.Size );
				WindowPreset target = pagePreset with { HasSavedPosition = false };
				Windows.Graphics.SizeInt32? requested = ApplyPreset( window, target, forceRestoreIfMaximized: true );
				FinishActivation( window, target );
				sizeChanging = maximizedNow || target.IsMaximized
					|| requested is { } r && ( r.Width != before.Width || r.Height != before.Height );
			}
		}

		if( IsWindowMaximized( appWindow ) )
			return sizeChanging;
		int reqW = Math.Max( pagePreset.MinWidth, minWidthDip );
		int reqH = Math.Max( pagePreset.MinHeight, minHeightDip );
		return EnsureMinimumSize( window, reqW, reqH ) || sizeChanging;
	}

	internal static (int Width, int Height) GetClientDipSize( Window window, AppWindow appWindow )
	{
		double scale = GetDpiScale( window );
		Windows.Graphics.SizeInt32 px = X11WindowInterop.ClientSize( window, appWindow.Size );
		return (
			px.Width > 0 ? WindowPresetRules.PhysicalToDip( px.Width, scale ) : 0,
			px.Height > 0 ? WindowPresetRules.PhysicalToDip( px.Height, scale ) : 0);
	}

	private static WindowPreset InitializeWindowCore(
		Window window,
		string resolvedKey,
		bool withFrame,
		Page? page,
		bool persistBounds,
		string? titleOverride = null )
	{
		ApplyAppIcon( window );
		X11WindowInterop.KeepRenderChildInSync( window );
		if( withFrame )
			window.Content = page is not null ? new Frame { Content = page } : new Frame();
		WindowPreset preset = Preset( resolvedKey );
		if( !string.IsNullOrWhiteSpace( titleOverride ) )
			preset = preset with { Title = titleOverride };
		if( persistBounds )
			WindowStateTracker.TrackWindow( window, resolvedKey );
		ApplyPreset( window, preset );
		AppComposition.Theme.Attach( window );
		UiLockCoordinator.TrackWindow( window, resolvedKey );
		return preset;
	}

	private static void FinalizeWindow( Window window, WindowPreset preset, bool activated, Page? page )
	{
		if( activated ) {
			window.Activate();
			FinishActivation( window, preset );
		}
		if( page is not null )
			PageWindows.AddOrUpdate( page, window );
		Automation.AutomationWindows.Track( window );
	}

	private static string PresetKeyFor( Page page ) => page switch {
		HackPDM.Status.StatusDialogView => Presets.StatusDialogView,
		HackPDM.Search.SearchOdooView => Presets.SearchOdooView,
		HackPDM.Settings.OdooFileTypeManagerView => Presets.OdooFileTypeManagerView,
		HackPDM.Settings.ApplicationSettingsView => Presets.AppSettings,
		HackPDM.FileManager.HackFileManagerView => Presets.HackFileManager,
		HackPDM.Graph.DependencyGraphView => Presets.DependencyGraph,
		HackPDM.Login.ProfileManagerView => Presets.ProfileManager,
		HackPDM.Settings.ConfigurationView => Presets.ConfigSettings,
		HackPDM.Shell.NotLoggedInView => Presets.NotLoggedIn,
		HackPDM.Dialogs.MessageBox => Presets.MessageBox,
		_ => DefaultWindowPreset,
	};

#if WINDOWS
	private const int GwlpHwndParent = -8;

	[LibraryImport( "user32.dll" )]
	private static partial uint GetDpiForWindow( IntPtr hWnd );

	[LibraryImport( "user32.dll" )]
	private static partial uint GetDpiForSystem();

	[LibraryImport( "user32.dll", EntryPoint = "GetActiveWindow" )]
	private static partial IntPtr GetWin32ActiveWindow();

	[LibraryImport( "user32.dll", EntryPoint = "GetForegroundWindow" )]
	private static partial IntPtr GetWin32ForegroundWindow();

	[LibraryImport( "user32.dll" )]
	[return: MarshalAs( UnmanagedType.Bool )]
	private static partial bool EnableWindow( IntPtr hWnd, [MarshalAs( UnmanagedType.Bool )] bool bEnable );

	[LibraryImport( "user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true )]
	private static partial IntPtr SetWindowLongPtrW( IntPtr hWnd, int nIndex, IntPtr dwNewLong );

	[LibraryImport( "user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true )]
	private static partial int SetWindowLongW( IntPtr hWnd, int nIndex, int dwNewLong );

	internal static bool TrySetOwner( IntPtr childHwnd, IntPtr ownerHwnd )
	{
		if( childHwnd == IntPtr.Zero || ownerHwnd == IntPtr.Zero || childHwnd == ownerHwnd ) {
			return false;
		}
		try {
			if( IntPtr.Size == 8 ) {
				_ = SetWindowLongPtrW( childHwnd, GwlpHwndParent, ownerHwnd );
			} else {
				_ = SetWindowLongW( childHwnd, GwlpHwndParent, ownerHwnd.ToInt32() );
			}
			return true;
		} catch {
			return false;
		}
	}

	internal static void EnsureWindowEnabled( Window? window )
	{
		IntPtr hwnd = TryGetHandle( window );
		if( hwnd == IntPtr.Zero ) {
			return;
		}
		try {
			_ = EnableWindow( hwnd, true );
		} catch {
		}
	}

	private static void ApplyPreferredMinimumSize( Window window, AppWindow appWindow, int minWidthDip, int minHeightDip )
	{
		if( appWindow.Presenter is not OverlappedPresenter overlapped ) {
			return;
		}
		try {
			double scale = GetDpiScale( window );
			overlapped.PreferredMinimumWidth = minWidthDip > 0 ? WindowPresetRules.DipToPhysical( minWidthDip, scale ) : null;
			overlapped.PreferredMinimumHeight = minHeightDip > 0 ? WindowPresetRules.DipToPhysical( minHeightDip, scale ) : null;
		} catch {
		}
	}

	internal static Microsoft.UI.WindowId GetActiveWindowId()
		=> ( GetActiveWindow() ?? HackApp.Window )?.AppWindow?.Id ?? default;

	internal static void CenterOverWindow( Window window, Window? owner, int widthDip, int heightDip )
	{
		if( window.AppWindow is not { } appWindow ) {
			return;
		}
		double scale = GetDpiScale( owner ?? window );
		int physW = WindowPresetRules.DipToPhysical( Math.Max( 200, widthDip ), scale );
		int physH = WindowPresetRules.DipToPhysical( Math.Max( 150, heightDip ), scale );
		int desiredX = appWindow.Position.X;
		int desiredY = appWindow.Position.Y;
		bool hasPos = false;
		if( owner?.AppWindow is { } ownerApp ) {
			Windows.Graphics.PointInt32 ownerPos = ownerApp.Position;
			Windows.Graphics.SizeInt32 ownerSize = ownerApp.Size;
			if( ownerSize.Width > 0 && ownerSize.Height > 0 ) {
				desiredX = ownerPos.X + ( ownerSize.Width - physW ) / 2;
				desiredY = ownerPos.Y + ( ownerSize.Height - physH ) / 2;
				hasPos = true;
			}
		}
		ResolvedWindowBounds bounds = ClampPhysicalBounds( appWindow, physW, physH, desiredX, desiredY, hasPos );
		appWindow.MoveAndResize( new Windows.Graphics.RectInt32( bounds.X, bounds.Y, bounds.Width, bounds.Height ) );
	}
#else
	internal static void EnsureWindowEnabled( Window? window ) => _ = window;
#endif

	internal static IntPtr TryGetHandle( Window? window )
	{
#if WINDOWS
		if( window is not null ) {
			try {
				return window.IntPtrHandle;
			} catch {
			}
		}
#else
		_ = window;
#endif
		return IntPtr.Zero;
	}

	internal static Window? GetActiveWindow()
	{
#if WINDOWS
		IntPtr hwnd = GetWin32ActiveWindow();
		if( hwnd == IntPtr.Zero ) {
			hwnd = GetWin32ForegroundWindow();
		}
		if( hwnd != IntPtr.Zero ) {
			foreach( (int _, Window candidate) in Automation.AutomationWindows.All ) {
				if( TryGetHandle( candidate ) == hwnd ) {
					return candidate;
				}
			}
		}
#endif
		return HackApp.Window;
	}

	internal static double GetCurrentDpiScale()
		=> HackApp.Window is { } window ? GetDpiScale( window ) : 1.0;

	private static double GetDpiScale( Window window )
	{
#if WINDOWS
		try {
			IntPtr hwnd = TryGetHandle( window );
			uint dpi = hwnd != IntPtr.Zero ? GetDpiForWindow( hwnd ) : 0;
			if( dpi == 0 ) {
				dpi = GetDpiForSystem();
			}
			if( dpi > 0 ) {
				return Math.Clamp( dpi / 96.0, 1.0, 4.0 );
			}
		} catch {
		}
#else
		_ = window;
#endif
		return 1.0;
	}

	private static bool IsWindowMaximized( AppWindow appWindow )
	{
		try {
			return appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
		} catch {
			return false;
		}
	}

	private static bool TrySetMaximized( AppWindow appWindow, bool maximize )
	{
		if( appWindow.Presenter is not OverlappedPresenter presenter || ( maximize && !presenter.IsMaximizable ) ) {
			return false;
		}
		try {
			if( maximize && presenter.State != OverlappedPresenterState.Maximized ) {
				presenter.Maximize();
			} else if( !maximize && presenter.State == OverlappedPresenterState.Maximized ) {
				presenter.Restore();
			}
			return true;
		} catch {
			return false;
		}
	}

	private static ResolvedWindowBounds FitAndTrack(
		Window window,
		AppWindow appWindow,
		int dipW,
		int dipH,
		int desiredX,
		int desiredY,
		bool hasSavedPos )
	{
		double scale = GetDpiScale( window );
		int physW = WindowPresetRules.DipToPhysical( dipW, scale );
		int physH = WindowPresetRules.DipToPhysical( dipH, scale );
		ResolvedWindowBounds bounds = ClampPhysicalBounds( appWindow, physW, physH, desiredX, desiredY, hasSavedPos );
		WindowStateTracker.BeginProgrammaticChange( window, (
			WindowPresetRules.PhysicalToDip( bounds.Width, scale ),
			WindowPresetRules.PhysicalToDip( bounds.Height, scale )) );
		return bounds;
	}

	private static ResolvedWindowBounds ClampPhysicalBounds(
		AppWindow appWindow,
		int physW,
		int physH,
		int desiredX,
		int desiredY,
		bool hasSavedPos )
	{
		(int workX, int workY, int workW, int workH) = GetWorkArea( appWindow, desiredX, desiredY, hasSavedPos, physW, physH );
		Windows.Graphics.PointInt32 current = appWindow.Position;
		return WindowPresetRules.ClampToWorkArea(
			current.X, current.Y, desiredX, desiredY, hasSavedPos,
			physW, physH, workX, workY, workW, workH );
	}

	private static (int X, int Y, int W, int H) GetWorkArea(
		AppWindow appWindow,
		int desiredX,
		int desiredY,
		bool hasSavedPos,
		int physW,
		int physH )
	{
		try {
#if WINDOWS
			DisplayArea? area = hasSavedPos
				? DisplayArea.GetFromRect(
					new Windows.Graphics.RectInt32(
						desiredX, desiredY, Math.Max( 200, physW ), Math.Max( 150, physH ) ),
					DisplayAreaFallback.Primary )
				: DisplayArea.GetFromWindowId( appWindow.Id, DisplayAreaFallback.Primary );
			if( area is { WorkArea: { Width: > 0, Height: > 0 } w } )
				return (w.X, w.Y, w.Width, w.Height);
#else
			_ = ( appWindow, desiredX, desiredY, hasSavedPos, physW, physH );
			if( X11WindowInterop.TryGetScreenSize( out int screenW, out int screenH ) )
				return ( 0, 0, screenW, screenH );
#endif
		} catch { }
		return (0, 0, 0, 0);
	}

	private static void ApplyBounds(
		Window window,
		AppWindow appWindow,
		ResolvedWindowBounds bounds,
		Windows.Graphics.PointInt32 current )
	{
#if WINDOWS
		if( bounds.X != current.X || bounds.Y != current.Y )
			appWindow.MoveAndResize( new Windows.Graphics.RectInt32( bounds.X, bounds.Y, bounds.Width, bounds.Height ) );
		else
			appWindow.Resize( new Windows.Graphics.SizeInt32 { Width = bounds.Width, Height = bounds.Height } );
#else
		if( bounds.X != current.X || bounds.Y != current.Y )
			appWindow.Move( new Windows.Graphics.PointInt32 { X = bounds.X, Y = bounds.Y } );
		appWindow.Resize( new Windows.Graphics.SizeInt32 { Width = bounds.Width, Height = bounds.Height } );
		X11WindowInterop.TryResize( window, bounds.Width, bounds.Height );
#endif
	}
}

public static class WindowExtensions
{
	extension( Window window )
	{
		public bool SetWindowType( AppWindowPresenterKind kind )
		{
			try {
				window.AppWindow.SetPresenter( kind );
				return true;
			} catch {
				return false;
			}
		}

#if WINDOWS
		public IntPtr IntPtrHandle => WinRT.Interop.WindowNative.GetWindowHandle( window );
#else
		public IntPtr IntPtrHandle => IntPtr.Zero;
#endif
	}

	extension<T>( T page ) where T : Page
	{
		public Window? Window => WindowHelper.WindowOf( page );
	}

	public static void SetGrid(
		this FrameworkElement element,
		int row,
		int column,
		int rowspan = 1,
		int columnspan = 1 )
	{
		Grid.SetRow( element, row );
		Grid.SetColumn( element, column );
		Grid.SetRowSpan( element, rowspan );
		Grid.SetColumnSpan( element, columnspan );
	}

	public static void SetGridTracks( this Grid grid, ReadOnlySpan<GridLength> rows, ReadOnlySpan<GridLength> cols )
	{
		grid.RowDefinitions.Clear();
		grid.ColumnDefinitions.Clear();
		foreach( GridLength h in rows )
			grid.RowDefinitions.Add( new RowDefinition { Height = h } );
		foreach( GridLength w in cols )
			grid.ColumnDefinitions.Add( new ColumnDefinition { Width = w } );
	}
}